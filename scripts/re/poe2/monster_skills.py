"""Writes data/poe2/monster-skills.json: every regular PoE2 monster's skill set and AI hints (PORTING-POE2.md, wave 96).

    python scripts/re/poe2/monster_skills.py

- The monsters: every variety of data/poe2/monster-varieties.json that is not a boss of data/poe2/bosses.json.
- Per monster:
  - "immobile": the .ot chain's server `Pathfinding { immobile = true }` (the Mud Burrow's ranged larvae);
  - "mobileState": {"state", "value"}: the shared state value whose create/on script calls `SetImmobile( false )` (the larva's multistage 2);
  - "tags": the MonsterVarieties Tags that steer the AI (ranged, caster, melee, monster_barely_moves, immobile,
    monster_has_on_death_mechanic, monster_summons_adds, raises_dead, flying);
  - "skills": each GrantedEffects entry in order, as bosses.py writes a boss skill (effect, id, active, castMs, levels,
    animation, cooldownMs, multiplier, stats, flags, minion, skillId, artVariation, hitEffect), and:
    - "role": "move" (the monster starts it: its action names it), "part" (triggered by a move: no Animation key and
      not a melee, charge or dash) or "death" (its Id says OnDeath / DeathExplode: the monster AI file (.ais) that triggers it is not
      in the client's bundles, so the name is the only hint);
    - "parts": a move's triggered skills (the parts sharing the most words of their Ids with it);
    - "types": the ActiveSkillTypes Ids (the action's kind and the projectile count's type flags, Poe2ProjectileCount);
    - "projectile": {"id", "speed", "radius", "useTarget"} through monster_projectile_variation (as monster_varieties.py's
      ranged; "useTarget": the Projectiles row's UseTargetLocation: it flies to its fan point, else its whole range);
      a mortar's ("monster_mortar", "monster_mortar_attack") through its skill_behaviour_variation, the MonsterMortar
      row's Id (+ "mortar": that Id; the Flesh Larva's 1000, Metadata/Projectiles/HuhuGrubLarvaeMortar, 750 units/s;
      + "single": the row's byte +0x38, a volley of one shell).
      The client draws these projectiles itself from the monster's 0x1c8 (Projectile.ot: BaseEvents no_serialise);
    - "spell": {"be", "inc", "min", "max"}: the main stat set's BaseEffectiveness, DamageIncrementalEffectiveness and
      the float spell damage factors summed over the damage types (Poe2BossesLate's monster spell formula reads them);
    - "summon": {"variety", "count"}: alternate_minion's SummonedSpecificMonsters variety and
      number_of_monsters_to_summon;
    - "released": {"misc", "ao", "contactMs", "lengthMs", "artRadius"}: a delayed blast's effect, which the server
      places at the target when the cast reaches its contact and which detonates later (PORTING-POE2.md, "Hit timing
      from animation data", released effects). The skill's art variation is GrantedEffects +0x9f (the client copies it
      into skill_art_variation, stat 0x153, at 0x141e9696a); the DelayedBlast class's resource list 0x1413e7120 maps it
      to a MiscAnimated HASH32 (DELAYED_BLAST_ART below). Its .ao's default clip "animate" gives the detonation (its
      `contact`) and the length; MiscAnimated column 4 the radius the art is drawn for (world units);
    - "trigger" (geometry_trigger), "spawn" (spawn_object), "beam" (trigger_beam): the skill's GeometryTrigger,
      SpawnObject and TriggerBeam rows as spawned_objects.py decodes them (the objects the server creates);
    - "geometry" (geometry_attack, geometry_spell, geometry_spell_channelled): the skill's GeometryAttack row as
      geometry_attacks.py decodes it (the shape the client collects its targets in; the server's hit test).


The MonsterVarieties AISFile names the monster's AI script (.ais); those files are not in the bundles (wave 45), so use
rates, kiting and fleeing are the server's (Poe2MonsterSkills.cs documents each rule).
"""
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.dirname(HERE))   # ot_components.py (scripts/re), for spawned_objects
import dat  # noqa: E402
import spawned_objects  # noqa: E402
import geometry_attacks  # noqa: E402
from bosses import record_variations  # noqa: E402

OUT = os.environ.get("POE2_MONSTER_SKILLS_OUT") or os.path.join(REPO, "data", "poe2", "monster-skills.json")
AI_TAGS = {"ranged", "caster", "melee", "monster_barely_moves", "immobile", "monster_has_on_death_mechanic",
           "monster_summons_adds", "raises_dead", "flying"}
TYPES = ["physical", "fire", "cold", "lightning", "chaos"]
# Kinds a monster starts itself without an Animation key (the melee plays the .act's Melee clip; the charges and dashes
# their own). Any other effect without an Animation key is triggered by a move (a "part": the crab's spike burst
# fired by its empty action, the scarecrow's slam after its leap).
SELF_STARTED = {"melee", "blade_flurry", "shield_charge", "table_charge", "dash_to_target", "dash_attack_to_target",
                "leap_slam", "despair", "temporal_chains", "enfeeble", "vulnerability"}
# The ActiveSkills kinds of the client's MonsterMortar action class (ActionTypes "MonsterMortar", id 0x8af4, registered
# at 0x141448d25 with its factory 0x14144a770 and resource list 0x141538b40).
MORTARS = {"monster_mortar", "monster_mortar_attack"}
# Word prefixes of effect Ids (the kind abbreviations) that say nothing about which move a part belongs to.
PREFIXES = {"EAA", "EAS", "GA", "GS", "DTT", "MPW", "MPS", "MPA", "SO", "CGE", "TB", "GPS", "GPA", "MAAS", "MAS", "MD",
            "EDS", "EDA", "SSM", "EG", "Empty", "Action", "Attack", "Spell", "Monster", "Triggered", "Trigger", "Impact"}


# The client's DelayedBlast resource list (0x1413e7120, preload 0x1413e72f0, registered under the ActiveSkills class name
# "DelayedBlast" by 0x1413e94e0): a jump table on skill_art_variation − 1 (0..9, cases at 0x1413e7193, …72, …51, …b4,
# …d5, …f6, 0x1413e7217, …35, …53, …71), each loading one MiscAnimated row by HASH32 (0x1423f5da0); any other variation
# the default 0x015d070d (DelayedBlastEffect). No other code names these hashes: the server spawns the effect.
DELAYED_BLAST_ART = {1: 0x11bc9a57, 2: 0x4c1eaf67, 3: 0x4c1eaf67, 4: 0xe3f96772, 5: 0x0bfd75e0, 6: 0x19c5ff6a,
                     7: 0xb93618ae, 8: 0xbb34e503, 9: 0xc79c517a, 10: 0xab846421}
DELAYED_BLAST_DEFAULT = 0x015d070d


def released_effect(art_variation, misc_by_hash):
    """A delayed blast's effect (its MiscAnimated, .ao, detonation and length), or None when its .ao has no contact."""
    import animation_clips
    row = misc_by_hash.get(DELAYED_BLAST_ART.get(art_variation, DELAYED_BLAST_DEFAULT))
    if row is None:
        return None
    clips, _, _ = animation_clips.rig(row["AOFile"])
    chain = animation_clips.ao_chain(row["AOFile"])
    default = None
    for _, t in chain:
        body = animation_clips.block(t, "AnimationController") or ""
        if m := re.search(r'\bdefault_animation\s*=\s*"([^"]+)"', body):
            default = m.group(1)
            break
    clip = (clips or {}).get(default or "")
    contact = (clip or {}).get("events", {}).get("contact")
    if not clip or not contact:
        return None
    return {"misc": row["Id"], "ao": row["AOFile"], "contactMs": contact[0], "lengthMs": clip["length"],
            "artRadius": row["_4"]}


def words(effect_id):
    return {w for w in re.findall(r"[A-Z]+(?![a-z])|[A-Z][a-z]+|[a-z]+|\d+", effect_id) if w not in PREFIXES}


def ot_text(path):
    f = dat.cached(path)
    if not os.path.exists(f):
        return None
    b = open(f, "rb").read()
    t = b.decode("utf-16") if b[:2] in (b"\xff\xfe", b"\xfe\xff") else b.decode("utf-8", "replace")
    return re.split(r"\n\s*client\s*\n", t)[0]   # the server part


def ot_chain(base):
    """The server parts of the .ot extends chain, the child's first."""
    out, todo, seen = [], [base], set()
    while todo:
        p = todo.pop(0)
        if p in seen or p == "nothing":
            continue
        seen.add(p)
        dat.fetch([p + ".ot"])
        t = ot_text(p + ".ot")
        if t is None:
            continue
        out.append(t)
        todo += re.findall(r'^\s*extends\s+"([^"]+)"', t, re.M)
    return out


def main():
    varieties = json.load(open(os.path.join(REPO, "data", "poe2", "monster-varieties.json"), encoding="utf-8"))
    bosses = {b["id"] for b in json.load(open(os.path.join(REPO, "data", "poe2", "bosses.json"), encoding="utf-8"))["bosses"]}
    mv = dat.table("MonsterVarieties")
    by_id = {r["Id"]: r for r in mv}
    tags = [r["Id"] for r in dat.table("Tags")]
    effects = dat.table("GrantedEffects")
    active = dat.table("ActiveSkills")
    stat_ids = [r["Id"] for r in dat.table("Stats")]
    set_rows = dat.table("GrantedEffectStatSets")
    animations = [r["Id"] for r in dat.table("Animation")]
    gepl = dat.table("GrantedEffectsPerLevel")
    gesspl = dat.table("GrantedEffectStatSetsPerLevel")
    projectiles = dat.table("Projectiles")
    variations = {"attack": {r["Id"]: r["Projectile"] for r in dat.table("MonsterProjectileAttack")},
                  "spell": {r["Id"]: r["Projectile"] for r in dat.table("MonsterProjectileSpell")}}
    mortar_rows = {r["Id"]: r for r in dat.table("MonsterMortar") if r["Projectile"] is not None}
    mortars = {k: r["Projectile"] for k, r in mortar_rows.items()}
    skill_types = [r["Id"] for r in dat.table("ActiveSkillType")]
    summoned = {r["Id"]: mv[r["MonsterVarietiesKey"]]["Id"] for r in dat.table("SummonedSpecificMonsters")
                if r["MonsterVarietiesKey"] is not None}
    misc_by_hash = {r["HASH32"]: r for r in dat.table("MiscAnimated")}
    per_level, stat_sets = {}, {}
    for i, r in enumerate(gepl):
        per_level.setdefault(r["GrantedEffect"], []).append((r["Level"], i))
    for i, r in enumerate(gesspl):
        stat_sets.setdefault(r["StatSet"], {})[r["GemLevel"]] = i

    def row_of(stat_set, level):
        sets = stat_sets.get(stat_set, {})
        return sets.get(level, sets.get(min(sets), -1) if sets else -1)

    def levels_of(effect):
        extra = effects[effect]["AdditionalStatSets"] or []
        return [[level, g, row_of(effects[effect]["StatSet"], level), *[row_of(s, level) for s in extra]]
                for level, g in sorted(per_level.get(effect, []))]

    def skill(effect):
        e = effects[effect]
        s = e["StatSet"]
        a = active[e["ActiveSkill"]]["Id"] if e["ActiveSkill"] is not None else ""
        constants, implicit = {}, []
        if s is not None:
            constants = {stat_ids[k]: v for k, v in zip(set_rows[s]["ConstantStats"] or [], set_rows[s]["ConstantStatsValues"] or [])}
            implicit = [stat_ids[k] for k in set_rows[s]["ImplicitStats"] or []]
        levels = levels_of(effect)
        first = gepl[levels[0][1]] if levels else None
        first_set = gesspl[levels[0][2]] if levels and levels[0][2] >= 0 else None
        out = {"effect": effect, "id": e["Id"], "active": a, "castMs": e["CastTime"], "levels": levels}
        # The skill's ActiveSkillTypes (its ActiveSkill's, with the effect's added and without its excluded ones): the
        # action's kind (vtable +0x10, 0x141988e30: Attack 0, Spell 1, else 2) and the type flag stats the projectile
        # count's calculators read (Poe2ProjectileCount).
        if e["ActiveSkill"] is not None:
            ts = [t for t in (active[e["ActiveSkill"]]["ActiveSkillTypes"] or []) + (e["AddedActiveSkillTypes"] or [])
                  if t not in (e["ExcludedActiveSkillTypes"] or [])]
            if ts:
                out["types"] = [skill_types[t] for t in sorted(set(ts))]
        if e["Animation"] is not None:
            out["animation"] = animations[e["Animation"]]
        if first and first["Cooldown"]:
            out["cooldownMs"] = first["Cooldown"]
        if first_set and first_set["BaseMultiplier"]:
            out["multiplier"] = first_set["BaseMultiplier"]
        if constants:
            out["stats"] = constants
        if implicit:
            out["flags"] = implicit
        if e["MinionType"] is not None:
            out["minion"] = True
        out.update(record_variations(e))
        if a.startswith("monster_projectile") and constants.get("monster_projectile_variation") is not None:
            kind = "spell" if a == "monster_projectile_spell" else "attack"
            p = variations[kind].get(constants["monster_projectile_variation"])
            if p is not None:
                out["projectile"] = {"id": projectiles[p]["Id"], "speed": projectiles[p]["ProjectileSpeed"],
                                     "radius": projectiles[p]["CollisionRadius"],
                                     "useTarget": bool(projectiles[p]["UseTargetLocation"])}
        if a in MORTARS:
            # The shell: the MonsterMortar row whose Id is the skill's skill_behaviour_variation (stat 0x1733: the skill stat
            # builder writes GrantedEffects +0x9b, schema SkillID, at 0x141e9699f; the MonsterMortar action reads it in
            # its resource list 0x141538b40 and its row lookup 0x141beb1b0, "MonsterMortar Variation not recognized").
            variation = constants.get("skill_behaviour_variation", e["SkillID"])
            p = mortars.get(variation)
            if p is not None:
                out["projectile"] = {"id": projectiles[p]["Id"], "speed": projectiles[p]["ProjectileSpeed"],
                                     "radius": projectiles[p]["CollisionRadius"], "mortar": variation,
                                     "useTarget": bool(projectiles[p]["UseTargetLocation"]),
                                     # MonsterMortar row byte +0x38 (schema _5): the volley is one shell (the
                                     # action's vtable +0x918, 0x141beae10).
                                     "single": bool(mortar_rows[variation]["_5"])}
        if first_set and s is not None:
            floats = dict(zip([stat_ids[k] for k in first_set["FloatStats"] or []], first_set["FloatStatsValues"] or []))
            lo = sum(floats.get(f"spell_minimum_base_{t}_damage", floats.get(f"spell_maximum_base_{t}_damage", 0)) for t in TYPES)
            hi = sum(floats.get(f"spell_maximum_base_{t}_damage", floats.get(f"spell_minimum_base_{t}_damage", 0)) for t in TYPES)
            if hi > 0:
                out["spell"] = {"be": round(set_rows[s]["BaseEffectiveness"], 4),
                                "inc": round(set_rows[s]["DamageIncrementalEffectiveness"], 5),
                                "min": round(lo, 4), "max": round(hi, 4)}
        if constants.get("alternate_minion") in summoned:
            out["summon"] = {"variety": summoned[constants["alternate_minion"]],
                             "count": max(1, constants.get("number_of_monsters_to_summon", 1))}
        if a == "delayed_blast" and (r := released_effect(e["_22"], misc_by_hash)) is not None:
            out["released"] = r
        # The server-spawned objects (PORTING-POE2.md, "Spawned objects of the regular monsters"): a GeometryTrigger's
        # row, a SpawnObject's row and types, a TriggerBeam's row, as bosses.py writes the bosses' (spawned_objects.py).
        if a == "geometry_trigger" and (t := spawned_objects.geometry_trigger(e["SkillID"])) is not None:
            out["trigger"] = t
        if a == "spawn_object" and (so := spawned_objects.spawn_object(e["SkillID"])) is not None:
            out["spawn"] = so
        if a == "trigger_beam" and (tb := spawned_objects.trigger_beam(e["SkillID"])) is not None:
            out["beam"] = tb
        # The shape the client's Geometry action collects its targets in (geometry_attacks.py): the server's hit test.
        if a in geometry_attacks.KINDS and (g := geometry_attacks.geometry_attack(e["SkillID"])) is not None:
            out["geometry"] = g
        if re.search(r"OnDeath|DeathExplode", e["Id"]):
            out["role"] = "death"
        elif "animation" not in out and a not in SELF_STARTED:
            out["role"] = "part"
        else:
            out["role"] = "move"
        return out

    rows = []
    for v in varieties:
        if v["id"] in bosses or v["id"] not in by_id:
            continue
        r = by_id[v["id"]]
        variety_tags = {tags[k] for k in r["Tags"] or []}
        skills = [skill(e) for e in r["GrantedEffects"] or []]
        moves = [s for s in skills if s["role"] == "move"]
        parts = [s for s in skills if s["role"] == "part"]
        # Each part goes to the move sharing the most words with it (none: unattached, unused).
        for p in parts:
            best = max(moves, key=lambda m: len(words(m["id"]) & words(p["id"])), default=None)
            if best is not None and words(best["id"]) & words(p["id"]):
                best.setdefault("parts", []).append(p["id"])
            elif "monster_has_on_death_mechanic" in variety_tags:
                p["role"] = "death"     # the Blood Carrier's burst and ground: no move fires them
        chain = ot_chain(r["BaseMonsterTypeIndex"])
        text = "\n".join(chain)
        entry = {"id": v["id"], "name": r["Name"]}
        if re.search(r"Pathfinding\s*\{[^}]*\bimmobile\s*=\s*true", text):
            entry["immobile"] = True
            m = re.search(r"(?:create|on)_state_(\w+?)_(\d+)\s*=\s*\{[^}]*SetImmobile\(\s*false\s*\)", text)
            if m:
                entry["mobileState"] = {"state": m.group(1), "value": int(m.group(2))}
        t = sorted(variety_tags & AI_TAGS)
        if t:
            entry["tags"] = t
        entry["skills"] = skills
        rows.append(entry)
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(OUT, "w", encoding="utf-8") as f:
        f.write("{\"monsters\": [\n" + ",\n".join(" " + json.dumps(m, separators=(",", ":"), ensure_ascii=False) for m in rows) + "\n]}\n")
    print(f"{len(rows)} monsters, {sum(len(m['skills']) for m in rows)} skills, "
          f"{sum(1 for m in rows if m.get('immobile'))} immobile -> {OUT}", file=sys.stderr)


if __name__ == "__main__":
    main()
