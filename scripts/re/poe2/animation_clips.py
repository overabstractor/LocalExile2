"""Writes data/poe2/animation-clips.json: the animation clips the client plays for the server's monsters, with what the
server needs to land their hits when the client's animations do (PORTING-POE2.md, "Hit timing from animation data").

    python scripts/re/poe2/animation_clips.py ["<install>/Bundles2"]      (or set POE2_BUNDLES)

Inputs: data/poe2/monster-varieties.json (monster_varieties.py; also -later.json when present), the Steam bundles
through steamdump (cached in Tools/re/out/poe2, as dat.py and monster_varieties.py do).

For every variety:
- its MonsterVarieties AOFiles (the client builds the object with one of them) and ACTFiles;
- slow_animations_go_to_idle: the .ot chain's `Actor { slow_animations_go_to_idle = ... }` (Actor resource +0x102,
  field registration 0x141e4ab50), first value child-first;
- action_attack_or_cast_time_uses_animation_length: the .ot chain's Stats (Monster.ot sets it to 1);
- "stance": MonsterVarieties `Stance`, when set: the ACT stance the client creates the monster in (the Mud Burrow's
  ranged Flesh Larva: "stance2", the only stance its SpellProjectile, static_spell_projectile_01, exists in);
- "acts": the ACT's top-level keys, with the keys of the variety's stance block over them (other stance blocks are
  skipped), as pools of entries {"clip", options...}. The options are the
  ACT modifiers the client's ACT parser 0x142934d90 reads: weight, speed, attack_time, min_speed, max_speed,
  min_duration, max_duration, max_slow_time, variation. A key written as `A then B` keeps its parts in "then"; `@Key` is
  resolved to that key's pool; a parent ACT's keys are inherited.

For every .ao a variety uses ("rigs"): its rig (.amd: the AnimationController metadata of the .ao chain) and, for each clip
an ACT pool names, its length (ms) and:
- "events": every named event in ms, the .amd's (unless an .ao sets exclude_metadata_events) and the .ao chain's
  AnimationController StandardEventType events (child first: a child's clip replaces its parent's);
- "trail": the MeleeTrailEventType [time, end_time] in ms (the visual swing trail);
- "slow": [slow_begin, slow_end] ms when the clip has both (SlowAnimationHandler 0x141b8d600 finds them);
- "patterns": the .ao chain's Melee section damage patterns of the clip (parser 0x141d47f60), as the client stores them:
  shape (Cone, Rectangle, Circle, Hourglass, Crescent), direction (Forward, Left, Right), rotation and angle (radians),
  length, width, x_axis_scale, offset, local_offset (world units), key_frames [[clip fraction, sweep progress], ...],
  increment_damage_stage.

"animations": Animation.dat by Id: [row, the row's second bool] (the Actor's slow clamp skips categories with it set:
0x141e6642f reads the row's +9).
"fallbacks": Animation.dat by Id: the key the client plays instead when the variety's ACT lacks it (the row's +0xa;
the ACT lookup 0x141e63680 follows it recursively: MeleeCombo and MeleeFire -> Melee, OffFrenzy -> Frenzy,
SpellAreaOfEffectFire -> SpellProjectileFire -> SpellProjectile -> SpellAreaOfEffect).
"actMovementSpeed" (per variety): the ACT's `movement_speed` in the variety's stance (world units per second), for the
walk-speed audit.

Views: an .ao's AnimationController names clips cut from another (`view_of = "run_01" view_name = "x" view_begin = 220
view_end = 999`, ms; or the JSON "view": {"of", "begin", "end"}, seconds); both are read.

A clip the data cannot resolve is listed in "gaps" with the reason; nothing is guessed.
"""
import json
import os
import re
import struct
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.dirname(HERE))
import dat  # noqa: E402

BUNDLES = sys.argv[1] if len(sys.argv) > 1 else dat.BUNDLES
dat.BUNDLES = BUNDLES
CACHE = dat.CACHE
OUT = os.environ.get("POE2_CLIPS_OUT", os.path.join(REPO, "data", "poe2", "animation-clips.json"))
VARIETY_FILES = [os.path.join(REPO, "data", "poe2", "monster-varieties.json"),
                 os.path.join(REPO, "data", "poe2", "monster-varieties-later.json")]
BUILD = "26744644"


def cached(path):
    return dat.cached(path)


def fetch(paths):
    """steamdump the files not cached yet; a file the bundles lack gets a .missing marker (monster_varieties.py's rule)."""
    todo = [p for p in sorted(set(paths)) if p and not os.path.exists(cached(p)) and not os.path.exists(cached(p) + ".missing")]
    import subprocess
    for i in range(0, len(todo), 300):
        cmd = ["dotnet", "run", "--project", os.path.join(HERE, "steamdump"), "-c", "Release", "--", BUNDLES, CACHE] + todo[i:i + 300]
        out = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace").stdout
        for line in out.splitlines():
            if line.endswith(": not found"):
                open(cached(line[:-len(": not found")]) + ".missing", "w").close()


def read_text(path):
    f = cached(path)
    if not os.path.exists(f):
        return None
    b = open(f, "rb").read()
    if b[:2] in (b"\xff\xfe", b"\xfe\xff"):
        return b.decode("utf-16")
    if len(b) > 3 and b[1] == 0 and b[3] == 0:
        return b.decode("utf-16-le")
    return b.decode("utf-8-sig", "replace")


def extends_of(text):
    names = []
    for m in re.finditer(r'^\s*extends\s+(.+)$', text or "", re.M):
        names += [n for n in re.findall(r'"([^"]+)"', m.group(1)) if n != "nothing"]
    return names


def block(text, name):
    """The body of the first top-level `name { ... }` block, quoted strings kept whole, or None."""
    m = re.search(r'^\s*' + re.escape(name) + r'\s*\{', text or "", re.M)
    if not m:
        return None
    i, depth, quote = m.end(), 1, None
    while i < len(text) and depth:
        c = text[i]
        if quote:
            if c == "\\":
                i += 1
            elif c == quote:
                quote = None
        elif text.startswith("//", i):
            i = text.find("\n", i)
            if i < 0:
                break
        elif c in "'\"":
            quote = c
        elif c == "{":
            depth += 1
        elif c == "}":
            depth -= 1
        i += 1
    return text[m.end():i - 1] if depth == 0 else None


def json_list(body):
    m = re.search(r"\banimations\s*=\s*'(.*?)'", body or "", re.S)
    if not m:
        return []
    try:
        v = json.loads(m.group(1))
        return v if isinstance(v, list) else []
    except ValueError:
        return None


# ---- .ot: slow_animations_go_to_idle and the stats -------------------------------------------------------------------

def ot_chain(path):
    """The .ot files of a type, child first, each extends chain walked depth first (the client loads parents first, so
    the first value found child-first is the one in force)."""
    out, todo, seen = [], [path], set()
    while todo:
        p = todo.pop(0)
        if p in seen:
            continue
        seen.add(p)
        fetch([p + ".ot"])
        t = read_text(p + ".ot")
        if t is None:
            continue
        out.append(t)
        todo = extends_of(t) + todo
    return out


def ot_bool(chain, section, key):
    for t in chain:
        body = block(t, section)
        if body and (m := re.search(r'\b' + re.escape(key) + r'\s*=\s*(\w+)', body)):
            return m.group(1).lower() in ("true", "1")
    return None


def ot_stat(chain, stat):
    for t in chain:
        body = block(t, "Stats")
        if body and (m := re.search(r'^\s*' + re.escape(stat) + r'\s*=\s*(-?\d+)', body, re.M)):
            return int(m.group(1))
    return None


# ---- .act -------------------------------------------------------------------------------------------------------------

TOKENS = re.compile(r'//[^\n]*|/\*.*?\*/|"(?:\\.|[^"\\])*"|[A-Za-z_@][A-Za-z_0-9:@]*|-?\d+(?:\.\d+)?|[^\s]', re.S)
NUMERIC = {"weight", "speed", "attack_time", "min_speed", "max_speed", "min_duration", "max_duration", "max_slow_time",
           "variation"}


def tokens(text):
    return [m.group(0) for m in TOKENS.finditer(text or "") if not m.group(0).startswith(("//", "/*"))]


def pool_of(value):
    """The entries of an ACT animation string: "a:weight=2, b" -> [{"clip": "a", "weight": 2}, {"clip": "b"}]; unknown
    modifiers are kept as text under "other"."""
    entries = []
    for part in value.split(","):
        part = part.strip()
        if not part:
            continue
        name, *mods = [p.strip() for p in part.split(":")]
        e = {"clip": name}
        for mod in mods:
            key, _, v = [x.strip() for x in mod.partition("=")]
            if key in NUMERIC:
                try:
                    e[key] = float(v) if "." in v else int(v)
                except ValueError:
                    e.setdefault("other", []).append(mod)
            else:
                e.setdefault("other", []).append(mod)
        entries.append(e)
    return entries


def act_statement(toks, i, keys):
    """Reads the `Key = value;` statement at toks[i] into keys; returns the index after it."""
    t = toks[i]
    end = i + 2
    while end < len(toks) and toks[end] != ";":
        end += 1
    expr = toks[i + 2:end]
    entry = {}
    parts, cur = [], []
    for x in expr:
        if x == "then":
            parts.append(cur)
            cur = []
        else:
            cur.append(x)
    parts.append(cur)
    pools = []
    for p in parts:
        q = [x for x in p if x.startswith('"')]
        if q:
            v = q[0][1:-1]
            if v.startswith("@"):
                entry["ref"] = v[1:]
                pools.append([])
            elif v == "delete":
                pools.append(None)
            else:
                pools.append(pool_of(v))
        elif p and p[0].startswith("@"):
            entry["ref"] = p[0][1:]
            pools.append([])
    if pools and pools[0] is None:
        keys.pop(t, None)
    elif pools:
        entry["pool"] = pools[0]
        if len(pools) > 1:
            entry["then"] = [p for p in pools[1:] if p]
        keys[t] = entry
    return end + 1


def act_block(toks, i, keys, stance=None, stance_keys=None, meta=None, stance_meta=None):
    """Reads the statements of the block whose body starts at toks[i] (after its "{") into keys, up to its "}"; returns
    the index after it. A nested `stance Name ["wildcard"] { ... }` block is read into stance_keys when Name is the
    stance asked for (its keys apply in that stance only, over the ones outside it); any other nested block is skipped.
    A statement `then "pool";` after `Key = "pool";` is a further part of that key (the statement parser 0x142937c90
    reads `then` at 0x14293864f: Frog.act's `Melee = "attack1"; then "attack2";`), kept in its "then" as the inline
    form is. `movement_speed N` (the same parser, 0x142937fb7) goes into meta["movement_speed"]."""
    last = None
    while i < len(toks):
        t = toks[i]
        if t == "}":
            return i + 1
        if t == "{":
            j = i - 1
            if j >= 0 and toks[j].startswith('"'):
                j -= 1
            name = toks[j] if j >= 1 and toks[j - 1] == "stance" else None
            if stance is not None and stance_keys is not None and name == stance:
                i = act_block(toks, i + 1, stance_keys, meta=stance_meta)
                continue
            d = 1
            i += 1
            while i < len(toks) and d:
                d += (toks[i] == "{") - (toks[i] == "}")
                i += 1
            continue
        if t == "movement_speed" and i + 1 < len(toks) and re.fullmatch(r"-?\d+(?:\.\d+)?", toks[i + 1]):
            if meta is not None:
                meta["movement_speed"] = float(toks[i + 1])
            i += 2
            continue
        if t == "then" and last is not None and i + 1 < len(toks) and toks[i + 1].startswith('"'):
            v = toks[i + 1][1:-1]
            if last in keys and not v.startswith("@") and v != "delete":
                keys[last].setdefault("then", []).append(pool_of(v))
            i += 2
            continue
        if re.fullmatch(r"[A-Za-z_][A-Za-z_0-9:]*", t) and i + 1 < len(toks) and toks[i + 1] == "=":
            last = t
            i = act_statement(toks, i, keys)
            continue
        i += 1
    return i


def act_movement_speed(text, stance=None):
    """The ACT's `movement_speed` in force for a stance: the stance block's, else the animated_object's (inside its block
    or after it, as Frog.act writes it), else None. The value is in world units per second (Pathfinding speeds are in
    those units; a cell is 250/23 units, 0x1421a3680)."""
    toks = tokens(text)
    top, inner = None, {}
    depth, i, current = 0, 0, None
    while i < len(toks):
        t = toks[i]
        if t == "{":
            j = i - 1
            if j >= 0 and toks[j].startswith('"'):
                j -= 1
            current = toks[j] if depth == 1 and j >= 1 and toks[j - 1] == "stance" else current
            depth += 1
        elif t == "}":
            depth -= 1
            if depth <= 1:
                current = None
        elif t == "movement_speed" and i + 1 < len(toks) and re.fullmatch(r"-?\d+(?:\.\d+)?", toks[i + 1]):
            if depth <= 1:
                top = float(toks[i + 1])
            elif current is not None:
                inner.setdefault(current, float(toks[i + 1]))
            i += 1
        i += 1
    return inner.get(stance, top) if stance else top


def act_keys(path, seen=None, stance=None):
    """{key: {"pool": [...], "then": [[...], ...] (optional), "ref": "@Key" (optional)}} of an ACT's top-level
    statements, with its parent ACT's keys under it. With a stance (MonsterVarieties `Stance`, the one the client creates
    the monster in: the Flesh Larva's "stance2"), the keys of that `stance` block replace the top-level ones of the same
    name; other stance blocks are skipped. The ACT grammar (a stance block inherits the keys outside it) is the client's
    parser's (0x142937c90; PORTING-POE2.md "Hit timing from animation data", the player's ACTs)."""
    seen = seen or set()
    if path in seen:
        return {}
    seen.add(path)
    fetch([path])
    text = read_text(path)
    if text is None:
        return {}
    keys = {}
    if (m := re.search(r'^\s*parent\s+"([^"]+)"', text, re.M)):
        keys.update(act_keys(m.group(1), seen, stance))
    return act_keys_of_text(text, keys, stance)


def act_keys_of_text(text, keys=None, stance=None):
    """act_keys on an ACT's text, over the parent's keys given in keys."""
    keys = {} if keys is None else keys
    toks = tokens(text)
    # The animated_object's body: the first { after animated_object.
    try:
        start = toks.index("{")
    except ValueError:
        return keys
    stance_keys = {}
    act_block(toks, start + 1, keys, stance, stance_keys)
    keys.update(stance_keys)
    # @Key references, resolved against the same ACT (in a stance, against its keys over the others).
    for k, e in list(keys.items()):
        ref, hops = e.get("ref"), 0
        while ref and hops < 8:
            target = keys.get(ref)
            if not target:
                break
            e["pool"] = target.get("pool", [])
            if "then" in target:
                e["then"] = target["then"]
            ref = target.get("ref")
            hops += 1
    return keys


# ---- .ao / .amd ---------------------------------------------------------------------------------------------------------

def ao_chain(ao):
    """The .ao texts of the chain, child first (an .ao names its parents without the extension)."""
    out, todo, seen = [], [ao], set()
    while todo:
        p = todo.pop(0)
        if p in seen:
            continue
        seen.add(p)
        fetch([p])
        t = read_text(p)
        if t is None:
            continue
        out.append((p, t))
        todo = [e if e.endswith(".ao") else e + ".ao" for e in extends_of(t)] + todo
    return out


def text_views(body):
    """The AnimationController's statement views: `view_of = "clip"` starts one, `view_name = "name"`, `view_begin = ms`,
    `view_end = ms` complete it (the .ao reader 0x141d4d660 reads view_of / view_name, 0x141d50900 the rest: view_begin
    must not pass the source's length and leaves length − begin, view_end ≥ begin leaves end − begin; whole ms, as the
    .amd's lengths). {name: {"of", "begin" (ms), "end" (ms, optional)}}; the JSON form ("view": {"of", "begin", "end"}
    in seconds) is read by rig() itself. WerewolfProwler.ao's howl_01b (its Frenzy) and SkeletonBasic.ao's
    spellcast_unarmed_01_fire / attack_bow_lightning_01 are such views."""
    head = (body or "").split("animations", 1)[0]
    out, cur = {}, None
    for m in re.finditer(r'\b(view_of|view_name|view_begin|view_end)\s*=\s*("([^"]*)"|-?\d+)', head):
        key, raw, text = m.group(1), m.group(2), m.group(3)
        if key == "view_of":
            cur = {"of": text}
        elif cur is None:
            continue
        elif key == "view_name":
            out.setdefault(text, cur)
        elif key == "view_begin":
            cur["begin"] = int(raw)
        else:
            cur["end"] = int(raw)
    return out


def amd_of(chain):
    for _, t in chain:
        body = block(t, "AnimationController")
        if body and (m := re.search(r'\bmetadata\s*=\s*"([^"]+)"', body)):
            return m.group(1)
    return None


def amd_clips(amd):
    """{clip: (length ms, [(event, ms), ...])} of a rig .amd (version 5 text: a count line, then per clip "<name>" /
    once|loop|loopnoint / <length ms> / <event count> / per event "<name>" / <ms> / "<x y z>", then two lines)."""
    fetch([amd])
    text = read_text(amd)
    if text is None:
        return None
    lines = [l.strip() for l in text.replace("\r", "").split("\n")]
    out, i = {}, 0
    while i < len(lines):
        m = re.fullmatch(r'"([^"]+)"', lines[i])
        if m and i + 3 < len(lines) and lines[i + 1] in ("once", "loop", "loopnoint") and lines[i + 2].isdigit() \
                and lines[i + 3].isdigit():
            events, j = [], i + 4
            for _ in range(int(lines[i + 3])):
                if j + 2 >= len(lines):
                    break
                if lines[j + 1].lstrip("-").isdigit():
                    events.append((lines[j].strip('"'), int(lines[j + 1])))
                j += 3
            out[m.group(1)] = (int(lines[i + 2]), events)
            i = j
        else:
            i += 1
    if len(lines) < 2 or not lines[1].isdigit() or int(lines[1]) != len(out):
        return None
    return out


def rig(ao):
    """The clips of an .ao as the client ends up with them: {clip: {"length", "events", "trail", "slow", "patterns"}},
    the rig .amd, and notes."""
    chain = ao_chain(ao)
    amd = amd_of(chain)
    notes = []
    if not amd:
        return None, None, ["no AnimationController metadata in the .ao chain"]
    base = amd_clips(amd)
    if base is None:
        return None, amd, [f"{amd}: unreadable or missing"]
    exclude = any(re.search(r'\bexclude_metadata_events\s*=\s*true\b', block(t, "AnimationController") or "") for _, t in chain)
    controller, melee, views = {}, {}, {}
    for path, t in chain:
        for name, v in text_views(block(t, "AnimationController")).items():
            # Statement views are in ms; the JSON form's are seconds.
            views.setdefault(name, {"of": v["of"], "begin": v.get("begin", 0) / 1000,
                                    **({"end": v["end"] / 1000} if "end" in v else {})})
        listed = json_list(block(t, "AnimationController"))
        if listed is None:
            notes.append(f"{path}: unreadable AnimationController animations")
            listed = []
        for c in listed:
            if isinstance(c, dict) and c.get("name"):
                controller.setdefault(c["name"], c)
                if isinstance(c.get("view"), dict):
                    views.setdefault(c["name"], c["view"])
        mlist = json_list(block(t, "Melee"))
        for c in mlist or []:
            if isinstance(c, dict) and c.get("name"):
                melee.setdefault(c["name"], c.get("melee_data") or {})
    clips = {}
    for name in set(base) | set(views):
        if name in views:
            v = views[name]
            src = v.get("of")
            if src not in base:
                notes.append(f"view {name} of unknown clip {src}")
                continue
            length = base[src][0]
            begin = int(round(float(v.get("begin", 0)) * 1000))
            end = int(round(float(v["end"]) * 1000)) if "end" in v else length
            clip_len, amd_events = end - begin, [(e, t - begin) for e, t in base[src][1] if begin <= t < end]
        else:
            clip_len, amd_events = base[name]
        events = {} if exclude else {}
        if not exclude:
            for e, t in amd_events:
                events.setdefault(e, []).append(t)
        trail, slow = None, None
        for e in (controller.get(name) or {}).get("events") or []:
            if not isinstance(e, dict) or not isinstance(e.get("time"), (int, float)):
                continue
            ms = int(round(e["time"] * 1000))
            if e.get("type") == "StandardEventType" and e.get("name"):
                events.setdefault(e["name"], []).append(ms)
            elif e.get("type") == "MeleeTrailEventType" and trail is None and isinstance(e.get("end_time"), (int, float)):
                trail = [ms, int(round(e["end_time"] * 1000))]
        for k in events:
            events[k].sort()
        if "slow_begin" in events and "slow_end" in events:
            slow = [events["slow_begin"][0], events["slow_end"][0]]
        patterns = []
        for p in (melee.get(name) or {}).get("damage_patterns") or []:
            keys = [[float(a), float(b)] for a, b in (p.get("key_frames") or []) if isinstance(a, (int, float))]
            patterns.append({
                "shape": p.get("shape"), "direction": p.get("direction", "Forward"),
                "rotation": float(p.get("rotation", 0)), "angle": float(p.get("angle", 0)),
                "length": float(p.get("length", 0)), "width": float(p.get("width", 0)),
                "xScale": float(p.get("x_axis_scale", 1)),
                "offset": [float(x) for x in p.get("offset", [0, 0])],
                "localOffset": [float(x) for x in p.get("local_offset", [0, 0])],
                "keys": keys, **({"stage": True} if p.get("increment_damage_stage") else {})})
        clips[name] = {"length": clip_len, **({"events": events} if events else {}), **({"trail": trail} if trail else {}),
                       **({"slow": slow} if slow else {}), **({"patterns": patterns} if patterns else {})}
    return clips, amd, notes


# ---- Animation.dat ----------------------------------------------------------------------------------------------------

def fallbacks(animation):
    """{Id: fallback Id} of Animation.dat: the row column at +0xa (the shared schema calls it Mainhand_AnimationKey). The
    ACT lookup 0x141e63680 binary-searches the actor's stance entries for the asked row; when the ACT lacks it, it reads
    the row's +0xa (0x141e63905), turns the reference into a row index (0x14261af40: (ptr − base) / 0x6a) and looks that
    up instead, recursively; with no fallback nothing plays (PlayAnimation 0x141e66040 returns at 0x141e66237). Live
    (logs/hit-timing-session3.log, poe2-hit-timing.js on PlayAnimation): MeleeUrchin1's and SlingUrchin1's MeleeCombo
    (row 749) played row 1 Melee, Fungus zombies' DeathWhileMoving played Death."""
    return {r["Id"]: animation[r["Mainhand_AnimationKey"]]["Id"] for r in animation
            if r["Mainhand_AnimationKey"] is not None}


def class_defaults(animation, effects):
    """A function effect -> the Animation Id the client asks for a GrantedEffects row that names no Animation, for the
    action classes whose default was read; None for any other.

    The action start 0x141a4a500 (reached by these classes' own starts) takes the row from 0x141a4df00 (attacks through
    0x141a48200 -> 0x141a4ef50, which then picks the hand): the skill's Animation when set, else the class's vtable
    +0x720, else Channel / SpellAreaOfEffect / Melee / Idle by the skill's kind. The classes (ActionTypes Id, registered
    by name through 0x14198dcd0 with their factory):
    - Melee (factory 0x1413d40d0, vtable 0x14321e7c0): +0x720 is 0x140108820, row 1 Melee;
    - MonsterProjectileWeapon (factory 0x141465970, vtable 0x14348b038, start 0x141bfab70 -> 0x141b17400 -> 0x141a4a500):
      +0x720 is 0x141bfae90: SpectralThrow (row 119) when the skill's animation_effect_variation (stat 0x514) is 1, else
      Throw (row 56);
    - MonsterProjectileSpell (factory 0x14144a3a0, vtable 0x143486888, start 0x141becbc0 -> 0x141b17400): the constructor
      keeps the MonsterProjectileSpell.dat row whose Id is the skill's monster_projectile_variation (stat 0x329;
      0x14144a53d) at +0x6a0, and +0x720 (0x141becdb0) is that row's Animation (+0x14).
    ShieldCharge (vtable 0x1434addf8) and TableCharge return 0 from +0x720 and play their own rows (live: PaleFrog1's
    charge asked ChargeEnd, row 11, on arrival); the curse classes (TemporalChains, Enfeeble, ChaosWeakness: +0x720 is
    0x1413e4520, SpellBuff) start through 0x141a4a500 only when their +0x480 is set (0x141b0cb60), so neither is listed."""
    import dat as _dat
    active = _dat.table("ActiveSkills")
    action_types = _dat.table("ActionTypes")
    stat_ids = [r["Id"] for r in _dat.table("Stats")]
    set_rows = _dat.table("GrantedEffectStatSets")
    spell_rows = {r["Id"]: r for r in _dat.table("MonsterProjectileSpell")}
    ids = {r["Id"]: i for i, r in enumerate(animation)}

    def constant(effect, stat):
        s = effects[effect]["StatSet"]
        if s is None:
            return None
        names = [stat_ids[k] for k in set_rows[s]["ConstantStats"] or []]
        return set_rows[s]["ConstantStatsValues"][names.index(stat)] if stat in names else None

    def default(effect):
        a = effects[effect]["ActiveSkill"]
        if a is None or active[a]["ActionType"] is None:
            return None
        cls = action_types[active[a]["ActionType"]]["Id"]
        if cls == "Melee":
            return animation[1]["Id"]
        if cls == "MonsterProjectileWeapon":
            return "SpectralThrow" if constant(effect, "animation_effect_variation") == 1 else "Throw"
        if cls == "MonsterProjectileSpell":
            row = spell_rows.get(constant(effect, "monster_projectile_variation"))
            return animation[row["Animation"]]["Id"] if row and row.get("Animation") is not None else None
        return None
    assert "Throw" in ids and "SpectralThrow" in ids and animation[1]["Id"] == "Melee"
    return default


# ---- main -------------------------------------------------------------------------------------------------------------

def prefetch(roots, children):
    """Fetches a tree of files level by level, one steamdump run per level (a run per file took ~5 s)."""
    level, seen = set(roots), set()
    while level:
        fetch(level)
        seen |= level
        nxt = set()
        for p in level:
            if (t := read_text(p)) is not None:
                nxt |= set(children(p, t))
        level = nxt - seen


def main():
    varieties = []
    for f in VARIETY_FILES:
        if os.path.exists(f):
            varieties += [v["id"] for v in json.load(open(f, encoding="utf-8"))]
    varieties = sorted(set(varieties))
    table = {r["Id"]: r for r in dat.table("MonsterVarieties")}
    rows = [table[v] for v in varieties if v in table]
    prefetch({r["BaseMonsterTypeIndex"] + ".ot" for r in rows}, lambda p, t: [e + ".ot" for e in extends_of(t)])
    prefetch({a for r in rows for a in r["ACTFiles"] or []},
             lambda p, t: re.findall(r'^\s*parent\s+"([^"]+)"', t, re.M))

    def ao_children(p, t):
        out = [e if e.endswith(".ao") else e + ".ao" for e in extends_of(t)]
        body = block(t, "AnimationController")
        if body and (m := re.search(r'\bmetadata\s*=\s*"([^"]+)"', body)):
            out.append(m.group(1))
        return out if p.endswith(".ao") else []
    prefetch({a for r in rows for a in r["AOFiles"] or []}, ao_children)
    animation = dat.table("Animation")
    effects = dat.table("GrantedEffects")
    class_default = class_defaults(animation, effects)
    out = {"build": BUILD, "animations": {r["Id"]: [i, bool(r["_2"])] for i, r in enumerate(animation)},
           "fallbacks": fallbacks(animation), "rigs": {}, "varieties": {}, "gaps": []}
    rigs = {}
    for vid in varieties:
        row = table.get(vid)
        if row is None:
            out["gaps"].append({"variety": vid, "reason": "not a MonsterVarieties Id"})
            continue
        base = row["BaseMonsterTypeIndex"]
        chain = ot_chain(base)
        acts = {}
        stance = row.get("Stance") or None
        act_speed = None
        for act in row["ACTFiles"] or []:
            for k, e in act_keys(act, stance=stance).items():
                acts.setdefault(k, e)
            if act_speed is None and (text := read_text(act)) is not None:
                act_speed = act_movement_speed(text, stance)
        aos = list(row["AOFiles"] or [])
        wanted = {x["clip"] for e in acts.values() for p in [e.get("pool", [])] + e.get("then", []) for x in p}
        for ao in aos:
            if ao not in rigs:
                clips, amd, notes = rig(ao)
                rigs[ao] = {"amd": amd, "clips": clips or {}, "notes": notes, "wanted": set()}
            rigs[ao]["wanted"] |= wanted
        # The ACT key each GrantedEffects entry of the variety asks for (its Animation row's Id, else its action class's
        # default: class_default): the server's 0x1c8 names the skill, the client plays the key's pool (PORTING-POE2.md
        # wave 45: UrchinSlingProjectile -> Snipe). A key the ACT lacks falls back through "fallbacks".
        skills = {}
        for e in row["GrantedEffects"] or []:
            if effects[e]["Animation"] is not None:
                skills[str(e)] = animation[effects[e]["Animation"]]["Id"]
            elif (k := class_default(e)) is not None:
                skills[str(e)] = k
        out["varieties"][vid] = {
            "aos": aos,
            **({"stance": stance} if stance else {}),
            "skills": skills,
            "slowToIdle": ot_bool(chain, "Actor", "slow_animations_go_to_idle"),
            "usesAnimationLength": ot_stat(chain, "action_attack_or_cast_time_uses_animation_length") == 1,
            **({"actMovementSpeed": act_speed} if act_speed is not None else {}),
            "acts": acts,
        }
        print(f"{vid}: {len(acts)} keys, {len(aos)} ao", file=sys.stderr)
    for ao, r in rigs.items():
        keep = {k: v for k, v in r["clips"].items() if k in r["wanted"]}
        missing = sorted(r["wanted"] - set(r["clips"]))
        out["rigs"][ao] = {"amd": r["amd"], "clips": keep, **({"missing": missing} if missing else {}),
                           **({"notes": r["notes"]} if r["notes"] else {})}
    # Coverage of the melee key.
    melee_total = melee_pattern = melee_contact = 0
    for vid, v in out["varieties"].items():
        pool = (v["acts"].get("Melee") or {}).get("pool") or []
        if not pool:
            continue
        melee_total += 1
        ok_p = ok_c = True
        for ao in v["aos"]:
            clips = out["rigs"].get(ao, {}).get("clips", {})
            for e in pool:
                c = clips.get(e["clip"]) or {}
                ok_p &= any(p.get("shape") == "Circle" and p.get("direction") in ("Left", "Right") for p in c.get("patterns", []))
                ok_c &= bool((c.get("events") or {}).get("contact"))
        melee_pattern += ok_p
        melee_contact += ok_c
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(OUT, "w", encoding="utf-8") as f:
        json.dump(out, f, separators=(",", ":"))
    clips = sum(len(r["clips"]) for r in out["rigs"].values())
    print(f"{len(out['varieties'])} varieties, {len(out['rigs'])} rigs, {clips} clips -> {OUT}", file=sys.stderr)
    print(f"Melee: {melee_total} varieties; every clip a Circle Left/Right sweep: {melee_pattern}; every clip a contact "
          f"event: {melee_contact}", file=sys.stderr)


if __name__ == "__main__":
    main()
