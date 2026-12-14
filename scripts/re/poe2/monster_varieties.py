"""Writes data/poe2/monster-varieties.json: the PoE2 monster varieties the area captures place, with the components the
client deserializes for them (PORTING-POE2.md, wave 20).

    python scripts/re/poe2/monster_varieties.py ["G:/SteamLibrary/steamapps/common/Path of Exile 2/Bundles2"]

- The varieties: every `Metadata/Monsters/...` type in data/walkability/*.objects.json (scripts/walkmaps/poe2_walkmap.py),
  every member of the MonsterPacks rows and every Bosses variety of each Act 1 area (ACT1) and captured area, that is an Id of Data/Balance/MonsterVarieties.datc64 (row size 1030: Id +0, BaseMonsterTypeIndex +72, both
  strings). The client registers "<Id>@<level>" (S->C 0x21) and builds the object from the base type's .ot.
- The components: ot_components.py's merge of the .ot chain (Positioned first, then the sections parent-first, a name
  keeping its first place; client blocks are not deserialized), checked live on CourtGuardZombie (14 components).
- The StateMachine's shared states: define_shared_state and PoE2's define_shared_checkpoint_state, in .ot order.
- The variety's combat columns (dat.py): Name, LifeMultiplier, DamageMultiplier, ExperienceMultiplier (percent),
  AttackSpeed (ms), Minimum/MaximumAttackDistance, MovementSpeed, ObjectSize (wave 22), MaxAgroRange, ModelSizeMultiplier
  (the actor scale the melee range and swing offsets scale by: Poe2AnimationClock.MeleeRange) and its
  MonsterTypes DamageSpread (wave 23).
- Its attack (wave 23): the first GrantedEffects entry, with its GrantedEffectsPerLevel and
  GrantedEffectStatSetsPerLevel rows by level ([level, GEPL row, GESSPL row]; the monster takes the highest level
  not above its own).
- contactMs: when its swing reaches the target, in ms from the start of the attack: the middle of the melee trail
  (MeleeTrailEventType, time to end_time) of the clips its .act gives the Melee key, averaged over them and its .ao
  files (the client picks one clip per swing). PoE2's rigs carry no "contact" event; the trail is the swing. Left out
  when the files say nothing.
- ranged (wave 45): its first monster projectile skill (ActiveSkills monster_projectile_*) whose projectile resolves
  (the stat set's monster_projectile_variation -> MonsterProjectileAttack / MonsterProjectileSpell -> Projectiles):
  {"effect", "levels" (as attackLevels), "projectile" (Projectiles Id), "speed" (ProjectileSpeed, units/s), "radius"
  (CollisionRadius), "useTarget" (UseTargetLocation: it flies to its target point, else its whole range),
  "actionDistance" (spell_maximum_action_distance_+%), "minion" (a MinionType), "releaseMs" (the
  "contact" event of the clips its .act gives the effect's Animation key)}. attackMinion: the melee effect has a
  MinionType.

It also writes data/poe2/default-monster-stats.json: DefaultMonsterStats by level (row = level - 1), the base life,
damage, experience, accuracy, evasion and armour the variety's multipliers scale.

Files come from the Steam bundles through scripts/re/poe2/steamdump and are cached in Tools/re/out/poe2.
"""
import glob
import re
import json
import os
import struct
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))
sys.path.insert(0, os.path.dirname(HERE))
import ot_components  # noqa: E402  (parse and merge of .ot files)
import dat  # noqa: E402  (.datc64 tables with the community schema)
import extractor  # noqa: E402

BUNDLES = sys.argv[1] if len(sys.argv) > 1 else dat.BUNDLES
CACHE = dat.CACHE
OUT = os.path.join(REPO, "data", "poe2", "monster-varieties.json")
LEVELS_OUT = os.path.join(REPO, "data", "poe2", "default-monster-stats.json")
PACKS_OUT = os.path.join(REPO, "data", "poe2", "monster-packs.json")
LATER_OUT = os.path.join(REPO, "data", "poe2", "monster-varieties-later.json")
LATER_PACKS_OUT = os.path.join(REPO, "data", "poe2", "monster-packs-later.json")
# The minions the player's skills summon: Unearth's Bone Crawler (GrantedEffects UnearthPlayer, MinionType
# SkeletalConstruct), and those of the other minion skills (Poe2MinionSkills.cs: Raise Zombie, the eight Skeletal
# gems, Summon Infernal Hound, Raging Spirits).
MINIONS = ["Metadata/Monsters/SkeletalConstruct/BoneConstructPlayerSummoned",
           "Metadata/Monsters/Zombies/PlayerSummoned/PlayerSummonedZombie_",
           "Metadata/Monsters/Skeletons/PlayerSummoned/SkeletonWarriorPlayerSummoned",
           "Metadata/Monsters/Skeletons/PlayerSummoned/SkeletonReaverPlayerSummoned",
           "Metadata/Monsters/Skeletons/PlayerSummoned/SkeletonBrutePlayerSummoned_",
           "Metadata/Monsters/Skeletons/PlayerSummoned/SkeletonArcherPlayerSummoned",
           "Metadata/Monsters/Skeletons/PlayerSummoned/SkeletonFrostMagePlayerSummoned",
           "Metadata/Monsters/Skeletons/PlayerSummoned/SkeletonStormMagePlayerSummoned_",
           "Metadata/Monsters/Skeletons/PlayerSummoned/SkeletonArsonistPlayerSummoned",
           "Metadata/Monsters/Skeletons/PlayerSummoned/SkeletonClericPlayerSummoned_",
           "Metadata/Monsters/Hellhound/HellhoundPlayerSummoned",
           "Metadata/Monsters/RagingSpirit/RagingSpiritPlayerSummoned"]
COMBAT = ["Name", "LifeMultiplier", "DamageMultiplier", "ExperienceMultiplier", "AttackSpeed", "MinimumAttackDistance",
          "MaximumAttackDistance", "MovementSpeed", "ObjectSize", "MaxAgroRange", "ModelSizeMultiplier"]
LEVEL_FIELDS = {"MonsterLife": "life", "Damage": "damage", "Experience": "experience", "Accuracy": "accuracy",
                "Evasion": "evasion", "Armour": "armour"}
VARIETIES = "Data/Balance/MonsterVarieties.datc64"
ROW_SIZE, ID, BASE_TYPE = 1046, 0, 72  # 1.0.0: a 16-byte column at the end (0.5.5h: 1030)


def cached(path):
    return os.path.join(CACHE, path.replace("/", "_"))


def fetch(paths):
    todo = [p for p in paths if not os.path.exists(cached(p)) and not os.path.exists(cached(p) + ".missing")]
    if not todo:
        return
    os.makedirs(CACHE, exist_ok=True)
    for line in extractor.dump(BUNDLES, CACHE, todo):
        if line.endswith(": not found"):
            open(cached(line[:-len(": not found")]) + ".missing", "w").close()


def varieties():
    """MonsterVarieties Id -> (row, base type)."""
    fetch([VARIETIES])
    d = open(cached(VARIETIES), "rb").read()
    n = struct.unpack_from("<I", d, 0)[0]
    var = d.index(b"\xbb" * 8)
    if (var - 4) != n * ROW_SIZE:
        raise SystemExit(f"{VARIETIES}: {n} rows of {(var - 4) / max(n, 1)} bytes, expected {ROW_SIZE}")

    def text(row, field):
        p = var + struct.unpack_from("<Q", d, 4 + row * ROW_SIZE + field)[0]
        e = p
        while d[e:e + 2] != b"\0\0":
            e += 2
        return d[p:e].decode("utf-16le")

    return {text(i, ID): (i, text(i, BASE_TYPE)) for i in range(n)}


def load(types):
    """Parsed .ot files of the types and their extends chains."""
    files, frontier = {}, sorted(set(types))
    while frontier:
        fetch([p + ".ot" for p in frontier])
        nxt = []
        for p in frontier:
            f = cached(p + ".ot")
            if not os.path.exists(f):
                continue
            b = open(f, "rb").read()
            files[p] = ot_components.parse(b.decode("utf-16") if b[:2] in (b"\xff\xfe", b"\xfe\xff") else b.decode("utf-8"))
            nxt += [e for e in files[p]["extends"] if e != "nothing" and e not in files]
        frontier = sorted(set(nxt))
    return files


MELEE = re.compile(r'\bMelee\s*=\s*"([^"]+)"')
ANIMATIONS = re.compile(r"\banimations\s*=\s*'(.*?)'", re.S)


def read_text(path):
    """A cached file as text: UTF-16 with or without a byte order mark (.ao, .act), else UTF-8."""
    f = cached(path)
    if not os.path.exists(f):
        return None
    b = open(f, "rb").read()
    if b[:2] in (b"\xff\xfe", b"\xfe\xff"):
        return b.decode("utf-16")
    return b.decode("utf-16-le") if len(b) > 3 and b[1] == 0 and b[3] == 0 else b.decode("utf-8", "replace")


def melee_trails(ao):
    """{clip: (start ms, end ms)} of the melee trails the .ao chain sets, the child's first."""
    return {clip: (e["time"] * 1000, e["end_time"] * 1000) for clip, e in clip_events(ao, "MeleeTrailEventType").items()
            if "end_time" in e}


def contacts(ao):
    """{clip: ms} of the first "contact" event (StandardEventType) of each clip the .ao chain sets, the child's first:
    where a projectile leaves (the Vile Imp's projectile_01: 896 ms)."""
    return {clip: e["time"] * 1000 for clip, e in clip_events(ao, "StandardEventType", "contact").items()}


def clip_events(ao, kind, name=None):
    """{clip: the first event of that type (and name)} of the clips the .ao chain sets, the child's first."""
    trails, seen, todo = {}, set(), [ao]
    while todo:
        path = todo.pop(0)
        if not path or path in seen:
            continue
        seen.add(path)
        fetch([path])
        text = read_text(path)
        if text is None:
            continue
        if (m := ANIMATIONS.search(text)):
            try:
                for clip in json.loads(m.group(1)):
                    for e in clip.get("events") or []:
                        if e.get("type") == kind and (name is None or e.get("name") == name) and "time" in e:
                            trails.setdefault(clip["name"], e)
                            break
            except (ValueError, TypeError, KeyError, AttributeError):
                print(f"warning: {path}: unreadable animations list", file=sys.stderr)
        todo += [p if p.endswith(".ao") else p + ".ao" for p in ot_components.extends_of(text)]
    return trails


def act_clips(variety, key):
    """The clips the variety's .act files give an animation key (its first, top-level assignment: a stance's own
    comes later)."""
    clips, pattern = [], re.compile(r"\b" + re.escape(key) + r'\s*=\s*"([^"]+)"')
    for act in variety["ACTFiles"] or []:
        fetch([act])
        if (m := pattern.search(read_text(act) or "")):
            clips += [c.strip() for c in m.group(1).split(",") if c.strip()]
    return clips


def contact_ms(variety):
    """The middle of the Melee clips' trails (ms), averaged, or None."""
    clips = act_clips(variety, "Melee")
    middles = [(start + end) / 2 for ao in variety["AOFiles"] or [] for clip, (start, end) in melee_trails(ao).items()
               if clip in clips]
    return round(sum(middles) / len(middles)) if middles else None


def release_ms(variety, key):
    """When a projectile skill's shot leaves (ms): the "contact" event of the clips the .act gives the skill's animation
    key (GrantedEffects Animation: the Vile Imp's sling is Snipe = projectile_01, contact at 896 ms), averaged, or
    None."""
    clips = act_clips(variety, key)
    times = [t for ao in variety["AOFiles"] or [] for clip, t in contacts(ao).items() if clip in clips]
    return round(sum(times) / len(times)) if times else None


def packs(areas):
    """{area: [{"id", "min", "max", "entries": [[variety id, weight], ...], "weight", "leader", "additional",
    "upgrade"}]}: the MonsterPacks rows of each captured area, which the real server spawns over the level (the level
    generation places none of them). Besides the members (MinCount-MaxCount, each an entry by weight; PORTING-POE2.md,
    wave 66):
    - weight: the row's weight in this area (+0x39, one i32 per WorldAreas entry, or one for all);
    - leader: {"chance" (BossMonsterSpawnChance, percent), "count" (BossCount), "varieties" (BossMonsters)}, or absent;
    - additional: [[AdditionalMonsters variety, AdditionalCounts count], ...], members every pack of the row has;
    - upgrade: the bool at +0xa6, false on the big single monsters, patrols and formations (Mud Golem, Bramble
      Burrower, the Two-Headed Titan, the Vaal guard patrols, the expedition elites): taken as "can be magic or rare"."""
    world = {r["Id"]: i for i, r in enumerate(dat.table("WorldAreas"))}
    columns = dat.table("MonsterVarieties")
    entries = {}
    for r in dat.table("MonsterPackEntries"):
        if r["MonsterPacksKey"] is not None and r["MonsterVarietiesKey"] is not None and r["Weight"] > 0:
            entries.setdefault(r["MonsterPacksKey"], []).append([columns[r["MonsterVarietiesKey"]]["Id"], r["Weight"]])
    out = {}
    for area in areas:
        if area not in world:
            continue
        rows = []
        for i, r in enumerate(dat.table("MonsterPacks")):
            where = r["WorldAreas"] or []
            if world[area] not in where:
                continue
            weights = r["_8"] or []
            row = {"id": r["Id"], "min": r["MinCount"], "max": r["MaxCount"], "entries": entries.get(i, []),
                   "weight": weights[where.index(world[area])] if len(weights) == len(where) else weights[0] if weights else 1,
                   "upgrade": bool(r["_18"])}
            if r["BossMonsters"] and r["BossMonsterSpawnChance"] > 0:
                row["leader"] = {"chance": r["BossMonsterSpawnChance"], "count": max(1, r["BossCount"]),
                                 "varieties": [columns[v]["Id"] for v in r["BossMonsters"]]}
            if r["AdditionalMonsters"]:
                row["additional"] = [[columns[v]["Id"], n] for v, n in zip(r["AdditionalMonsters"], r["AdditionalCounts"]) if n > 0]
            rows.append(row)
        rows = [r for r in rows if r["entries"] and r["max"] > 0]
        if rows:
            out[area] = rows
    return out


def members(row):
    """Every variety a pack row can place: its entries, its leaders and its additional members."""
    return [v for v, _ in row["entries"]] + row.get("leader", {}).get("varieties", []) + [v for v, _ in row.get("additional", [])]


# The areas the server serves (Poe2Areas.Act1): their packs and bosses come from the game data, so an area the server
# generates without a capture (wave 65/76) still gets its MonsterPacks (wave 66, extended 2026-11-29).
ACT1 = ["G1_town", "G1_1", "G1_2", "G1_3", "G1_4", "G1_5", "G1_6", "G1_7", "G1_8", "G1_9", "G1_10", "G1_11", "G1_12",
        "G1_13_1", "G1_13_2", "G1_14", "G1_15"]


def later_campaign_areas():
    """The campaign areas past Act 1 that GameServer.Data's Poe2Campaign.IsLaterCampaign serves: G2_… to G9_… and the
    interludes' P1_…, with topologies, not an act's world map, a map or a hideout (wave 90)."""
    import re
    return {r["Id"] for r in dat.table("WorldAreas") if re.match(r"^(G[2-9]|P\d+)_", r["Id"]) and "WorldMap" not in r["Id"]
            and r["Topologies"] and not r["IsMapArea"] and not r["IsHideout"]}


def bosses(areas):
    """The varieties of each area's WorldAreas Bosses column (its unique bosses, wave 66): written as varieties so the
    server can create them where the level or a boss script places them."""
    columns = dat.table("MonsterVarieties")
    out = set()
    for a in dat.table("WorldAreas"):
        if a["Id"] in areas:
            out |= {columns[v]["Id"] for v in a["Bosses_MonsterVarietiesKeys"] or []}
    return out


def boss_varieties():
    """The bosses of every area that is not a map (WorldAreas Bosses_MonsterVarietiesKeys) and the varieties their
    fights hand over to (bosses.py's EXTRA_VARIETIES), so the boss framework can create them (wave 75). A type the
    server cannot write is still listed here; the Gateway leaves it out with a note."""
    import bosses
    columns = dat.table("MonsterVarieties")
    out = {columns[b]["Id"] for a in dat.table("WorldAreas") if not a["IsMapArea"] for b in a["Bosses_MonsterVarietiesKeys"] or []}
    return sorted(out | set(bosses.EXTRA_VARIETIES))


def boss_adds():
    """The monsters the bosses summon or hand over to, so the Gateway can place them dormant with their boss (wave 75;
    live 2026-12-01: "RottenWolfHagSummonedDead not in data/poe2/monster-varieties.json: Beira of the Rotten Pack cannot
    summon it", and no Act 1 boss had any add): each boss skill's alternate_minion (SummonedSpecificMonsters Id ->
    MonsterVarietiesKey; Beira's SSMCarrionCroneRaiseWolves 1051 -> RottenWolfHagSummonedDead) from bosses.json
    (every non-map and map boss), and every MonsterVarieties Id the boss scripts name (src/.../Instance/Bosses/*.cs: their Adds and
    second stages; a summon the .ais drives, such as the Rust King's soldiers, has no data link)."""
    columns = dat.table("MonsterVarieties")
    by_ssm = {r["Id"]: r for r in dat.table("SummonedSpecificMonsters")}
    out = set()
    for name in ("bosses.json",):
        path = os.path.join(REPO, "data", "poe2", name)
        if not os.path.exists(path):
            continue
        for boss in json.load(open(path, encoding="utf-8")).get("bosses", []):
            for s in boss.get("skills", []):
                ssm = by_ssm.get((s.get("stats") or {}).get("alternate_minion"))
                if ssm and ssm["MonsterVarietiesKey"] is not None:
                    out.add(columns[ssm["MonsterVarietiesKey"]]["Id"])
                # A move_daemon skill's daemon (its MoveDaemon row's monster: Beira's MDCarrionCroneWave), which the
                # server creates and moves.
                if (s.get("daemon") or {}).get("variety"):
                    out.add(s["daemon"]["variety"])
    return out | boss_script_monsters()


def boss_script_monsters():
    """The MonsterVarieties Ids the boss scripts name. An installed server has no sources: empaquetar.ps1 leaves the list
    next to this file."""
    scripts = os.path.join(REPO, "src", "GameServer.Core", "Protocol", "Instance", "Bosses")
    if not os.path.isdir(scripts):
        return set(json.load(open(os.path.join(HERE, "boss-script-monsters.json"), encoding="utf-8")))
    return {m for f in glob.glob(os.path.join(scripts, "*.cs"))
            for m in re.findall(r'"(Metadata/Monsters/[^"]+)"', open(f, encoding="utf-8").read())}


def main():
    captures = glob.glob(os.path.join(REPO, "data", "walkability", "*.objects.json"))
    placed = {o["type"] for f in captures for o in json.load(open(f, encoding="utf-8")) if o["type"].startswith("Metadata/Monsters/")}
    # Every Act 1 area, with or without a capture, and any other captured area.
    areas = sorted(set(ACT1) | {os.path.basename(f).rsplit("_seed", 1)[0] for f in captures})
    # POE2_LATER_ACTS=1 (wave 90, opt-in: the default output is unchanged) adds every campaign area past Act 1 the Gateway
    # serves with Game_POE2_LATER_ACTS=1 (Poe2Campaign.IsLaterCampaign), for their packs and bosses.
    # Wave 99: the result then goes to monster-varieties-later.json and monster-packs-later.json (a superset of the Act 1
    # files, read by the Gateway only with Game_POE2_LATER_ACTS=1), and default-monster-stats.json is not rewritten.
    later = os.environ.get("POE2_LATER_ACTS") == "1"
    out_path, packs_path = (LATER_OUT, LATER_PACKS_OUT) if later else (OUT, PACKS_OUT)
    if later:
        areas = sorted(set(areas) | later_campaign_areas())
    area_packs = packs(areas)
    placed = sorted(placed | {variety for rows in area_packs.values() for r in rows for variety in members(r)}
                    | bosses(areas) | set(MINIONS) | set(boss_varieties()) | boss_adds())
    table = varieties()
    wanted = [t for t in placed if t in table]
    files = load([table[t][1] for t in wanted])
    columns = dat.table("MonsterVarieties")
    types = dat.table("MonsterTypes")
    effects, per_level, stat_sets = dat.table("GrantedEffects"), {}, {}
    for i, r in enumerate(dat.table("GrantedEffectsPerLevel")):
        per_level.setdefault(r["GrantedEffect"], []).append((r["Level"], i))
    for i, r in enumerate(dat.table("GrantedEffectStatSetsPerLevel")):
        stat_sets.setdefault(r["StatSet"], {})[r["GemLevel"]] = i

    active = dat.table("ActiveSkills")
    stat_ids = [r["Id"] for r in dat.table("Stats")]
    set_rows = dat.table("GrantedEffectStatSets")
    projectile_rows = dat.table("Projectiles")
    animations = [r["Id"] for r in dat.table("Animation")]
    # A monster projectile skill's projectile: its stat set's constant monster_projectile_variation is the Id of a
    # MonsterProjectileAttack row (ActiveSkills monster_projectile_weapon*) or MonsterProjectileSpell row
    # (monster_projectile_spell), whose Projectile is the Projectiles row (the Vile Imp's UrchinSlingProjectile: 1001 ->
    # MonsterProjectileAttack 157 -> Projectiles 1086 SlingUrchinProjectile). It resolves for 584 of the 585 such skills.
    variations = {"attack": {r["Id"]: r["Projectile"] for r in dat.table("MonsterProjectileAttack")},
                  "spell": {r["Id"]: r["Projectile"] for r in dat.table("MonsterProjectileSpell")}}

    def skill_of(effect):
        a = effects[effect]["ActiveSkill"]
        return active[a]["Id"] if a is not None else ""

    def constant(effect, stat):
        s = effects[effect]["StatSet"]
        if s is None:
            return None
        names = [stat_ids[k] for k in set_rows[s]["ConstantStats"] or []]
        return set_rows[s]["ConstantStatsValues"][names.index(stat)] if stat in names else None

    def row_of(stat_set, level):
        sets = stat_sets.get(stat_set, {})
        return sets.get(level, sets.get(min(sets), -1) if sets else -1)

    def levels_of(effect):
        # [level, GEPL row, GESSPL row, then one GESSPL row per AdditionalStatSets entry]: the Actor's skill record
        # carries a stat-set reference and a stats list for each; the Vile Imp's combo melee has five, and its record
        # without them stopped the client on entering Clearfell (live 2026-11-29).
        extra = effects[effect]["AdditionalStatSets"] or []
        return [[level, gepl, row_of(effects[effect]["StatSet"], level), *[row_of(s, level) for s in extra]]
                for level, gepl in sorted(per_level.get(effect, []))]

    def projectile_of(effect):
        kind = "spell" if skill_of(effect) == "monster_projectile_spell" else "attack"
        variation = constant(effect, "monster_projectile_variation")
        p = variations[kind].get(variation) if variation is not None else None
        return projectile_rows[p] if p is not None else None

    def attack(row):
        granted = columns[row]["GrantedEffects"]
        if not granted:
            return {}
        # The melee attack (ActiveSkills "melee"), not the first effect: a Vile Imp's first is its sling projectile, a
        # Fungal Zombie's its death effect, which the server then swung from 10 cells away (live 2026-11-29).
        melee = [e for e in granted if skill_of(e) == "melee"]
        # The ranged attack (wave 45): the first monster projectile skill whose projectile resolves. Its record is
        # built as the melee's (the stat sets, the minion list); the server throws it from range. A monster with no
        # melee then has only that one.
        shots = [e for e in granted if skill_of(e).startswith("monster_projectile") and projectile_of(e)]
        out = {}
        if melee or not shots:
            effect = (melee or granted)[0]
            # attackMinion: the effect has a MinionType, so its record carries the minion list (as Unearth's).
            out = {"attackEffect": effect, "attackLevels": levels_of(effect),
                   **({"attackMinion": True} if effects[effect]["MinionType"] is not None else {})}
        for e in shots[:1]:
            p = projectile_of(e)
            key = animations[effects[e]["Animation"]] if effects[e]["Animation"] is not None else None
            ranged = {"effect": e, "levels": levels_of(e), "projectile": p["Id"], "speed": p["ProjectileSpeed"],
                      "radius": p["CollisionRadius"], "useTarget": bool(p["UseTargetLocation"]),
                      "actionDistance": constant(e, "spell_maximum_action_distance_+%") or 0}
            if effects[e]["MinionType"] is not None:
                ranged["minion"] = True
            if key and (release := release_ms(columns[row], key)) is not None:
                ranged["releaseMs"] = release
            out["ranged"] = ranged
        return out

    rows = []
    for t in wanted:
        row, base = table[t]
        m = ot_components.merge(base, files, {})
        if m["missing"]:
            print(f"{t}: .ot missing for {', '.join(m['missing'])}", file=sys.stderr)
            continue
        if m["shared_timers"]:
            print(f"{t}: shared timers {m['shared_timers']} not written", file=sys.stderr)
            continue
        rows.append({"id": t, "row": row, "components": m["components"][:m["read"]],
                     "sharedStates": [name for name, _ in m["shared_states"]],
                     **{k[0].lower() + k[1:]: columns[row][k] for k in COMBAT},
                     "damageSpread": types[columns[row]["MonsterType"]]["DamageSpread"], **attack(row)})
        if (contact := contact_ms(columns[row])) is not None:
            rows[-1]["contactMs"] = contact
        print(f"{t} (row {row}, {base}): {len(rows[-1]['components'])} components", file=sys.stderr)
    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    with open(out_path, "w", encoding="utf-8") as f:
        f.write("[\n" + ",\n".join(" " + json.dumps(r, separators=(",", ":")) for r in rows) + "\n]\n")
    print(f"{len(rows)} varieties -> {out_path}", file=sys.stderr)
    if not later:
        levels = [{"level": i + 1, **{v: r[k] for k, v in LEVEL_FIELDS.items()}} for i, r in enumerate(dat.table("DefaultMonsterStats"))]
        with open(LEVELS_OUT, "w", encoding="utf-8") as f:
            f.write("[\n" + ",\n".join(" " + json.dumps(r, separators=(",", ":")) for r in levels) + "\n]\n")
        print(f"{len(levels)} levels -> {LEVELS_OUT}", file=sys.stderr)
    written = {r["id"] for r in rows}
    for rows_of in area_packs.values():
        for r in rows_of:
            r["entries"] = [e for e in r["entries"] if e[0] in written]
            if "leader" in r:
                r["leader"]["varieties"] = [v for v in r["leader"]["varieties"] if v in written]
                if not r["leader"]["varieties"]:
                    del r["leader"]
            if "additional" in r:
                r["additional"] = [a for a in r["additional"] if a[0] in written]
    left_out = sorted({v for rs in area_packs.values() for r in rs for v in members(r)} - written)
    for v in left_out:
        print(f"{v}: left out of the packs (no written variety: see the lines above)", file=sys.stderr)
    area_packs = {a: [r for r in rs if r["entries"]] for a, rs in area_packs.items()}
    with open(packs_path, "w", encoding="utf-8") as f:
        json.dump({a: rs for a, rs in area_packs.items() if rs}, f, indent=1)
    print(f"{sum(len(rs) for rs in area_packs.values())} packs in {len(area_packs)} areas -> {packs_path}", file=sys.stderr)
    for area in areas:
        print(f"  {area}: {len(area_packs.get(area, []))} packs", file=sys.stderr)


if __name__ == "__main__":
    main()
