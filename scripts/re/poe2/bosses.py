"""Writes data/poe2/bosses.json: every PoE2 boss the server can fight (PORTING-POE2.md, wave 75), from the game data.

    python scripts/re/poe2/bosses.py

- The bosses: the MonsterVarieties rows of WorldAreas Bosses_MonsterVarietiesKeys in every area that is not a map
  (the acts, the interludes, the trials, the pinnacle and league arenas: 69 areas on build 26744644), plus
  EXTRA_VARIETIES (the varieties a fight hands over to: Count Geonor's wolf form, Jamanra's second stage ...).
- Per boss: Id, row, Name, the areas (WorldAreas Id, AreaLevel), "killFlag" (MonsterVarieties Questflag's QuestFlags
  Id: the flag its death sets), "bar" (MonsterVarieties BossHealthBar), the multipliers, and its skills.
- Per skill (each GrantedEffects entry): the GrantedEffects row and Id, its ActiveSkills Id ("melee",
  "geometry_attack", "monster_projectile_spell" ...), CastTime, the Animation key, its rows by level as
  monster_varieties.py writes them ([level, GrantedEffectsPerLevel row, GrantedEffectStatSetsPerLevel row, one GESSPL
  row per AdditionalStatSets entry]), the first level's Cooldown, BaseMultiplier, the main stat set's constant stats
  and implicit flags, "minion" when it has a MinionType, and "skillId" / "artVariation" / "hitEffect" (GrantedEffects
  +0x9b / +0x9f / +0xa3, which become skill_behaviour_variation / skill_art_variation / damage_hit_effect_index) when
  not 0.
- A geometry_trigger skill's "trigger" (its GeometryTrigger row) and a spawn_object skill's "spawn" (its SpawnObject
  row and the objects it creates), decoded as the client reads them, and a move_daemon skill's "daemon" (its MoveDaemon
  row's monster): spawned_objects.py.
- A geometry_attack / geometry_spell skill's "geometry" (its GeometryAttack row: the shape the client collects its
  targets in), decoded as the client reads it: geometry_attacks.py.
- POE2_BOSSES_OUT writes elsewhere (to compare with the file in use).

The session gives a boss every skill in this order (its Actor skill ids 0x102 + k), so a boss action can name any of
them. Files come from the Steam bundles (dat.py's POE2_BUNDLES) and are cached in Tools/re/out/poe2.
"""
import json
import re
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))
sys.path.insert(0, HERE)
import dat  # noqa: E402
import spawned_objects  # noqa: E402
import geometry_attacks  # noqa: E402

OUT = os.environ.get("POE2_BOSSES_OUT") or os.path.join(REPO, "data", "poe2", "bosses.json")


def record_variations(e):
    """The GrantedEffects columns the client's skill stat builder (0x141e96660) turns into stats when they are not 0:
    +0x9b SkillID → skill_behaviour_variation (0x141e9699f; a mortar's shell, a SpawnObject / GeometryTrigger row),
    +0x9f → skill_art_variation (0x141e9696a), +0xa3 → damage_hit_effect_index (0x141e969c3). The server puts them in
    the skill's record (Poe2SkillRecordStats), as the client takes a skill's stats from its record only."""
    out = {}
    for name, column in (("skillId", "SkillID"), ("artVariation", "_22"), ("hitEffect", "_23")):
        if e.get(column):
            out[name] = e[column]
    return out

# Varieties a fight continues with (a second stage that is its own monster), with the area of the first.
EXTRA_VARIETIES = {
    "Metadata/Monsters/Baron/BaronBossCorruptedWolfForm": "G1_15",
    "Metadata/Monsters/KaruiChieftain/KaruiCaptainBoss_2": "G4_11_2",
    "Metadata/Monsters/KaruiChieftain/KaruiCaptainBoss_3": "G4_11_2",
    "Metadata/Monsters/VoodooKing/VoodooKingBoss2": "G1_12",
    "Metadata/Monsters/VoodooKing/VoodooKingBoss3": "G1_12",
}


def ot_text(path):
    """An .ot file's text from the bundles (cached), or None."""
    dat.fetch([path])
    f = dat.cached(path)
    if not os.path.exists(f):
        return None
    b = open(f, "rb").read()
    if b[:2] in (b"\xff\xfe", b"\xfe\xff"):
        return b.decode("utf-16")
    if len(b) > 3 and b[1] == 0 and b[3] == 0:
        return b.decode("utf-16-le")
    return b.decode("utf-8", "replace")


def starting_effects(type_path):
    """The GrantedEffects Ids the type's .ot chain grants through its server Actor's `leveled_starting_effects`
    (BossBase.ot: "CTS1BossFightStart", the ChangeToStance1BossFightStart effect its introsequence uses, "added through
    the actor component in here"), child first, each once; the client blocks are not read."""
    out, todo, seen = [], [type_path], set()
    while todo:
        p = todo.pop(0)
        if p in seen:
            continue
        seen.add(p)
        text = ot_text(p + ".ot")
        if text is None:
            continue
        server = re.split(r"(?m)^\s*client\s*$", text)[0]
        for m in re.finditer(r'leveled_starting_effects\s*=\s*"([^"]*)"', server):
            for e in re.split(r"[;,\s]+", m.group(1)):
                if e and e not in out:
                    out.append(e)
        todo += [n for line in re.findall(r'(?m)^\s*extends\s+(.+)$', text) for n in re.findall(r'"([^"]+)"', line)
                 if n != "nothing"]
    return out


def main():
    varieties = dat.table("MonsterVarieties")
    areas = dat.table("WorldAreas")
    effects = dat.table("GrantedEffects")
    active = dat.table("ActiveSkills")
    flags = dat.table("QuestFlags")
    stat_ids = [r["Id"] for r in dat.table("Stats")]
    set_rows = dat.table("GrantedEffectStatSets")
    animations = [r["Id"] for r in dat.table("Animation")]
    per_level, stat_sets = {}, {}
    gepl = dat.table("GrantedEffectsPerLevel")
    for i, r in enumerate(gepl):
        per_level.setdefault(r["GrantedEffect"], []).append((r["Level"], i))
    gesspl = dat.table("GrantedEffectStatSetsPerLevel")
    for i, r in enumerate(gesspl):
        stat_sets.setdefault(r["StatSet"], {})[r["GemLevel"]] = i
    by_id = {r["Id"]: r["_row"] for r in varieties}
    effect_rows = {r["Id"]: r["_row"] for r in effects}
    area_by_id = {a["Id"]: a for a in areas}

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
        constants, implicit = {}, []
        if s is not None:
            constants = {stat_ids[k]: v for k, v in zip(set_rows[s]["ConstantStats"] or [], set_rows[s]["ConstantStatsValues"] or [])}
            implicit = [stat_ids[k] for k in set_rows[s]["ImplicitStats"] or []]
        levels = levels_of(effect)
        first = gepl[levels[0][1]] if levels else None
        multiplier = gesspl[levels[0][2]]["BaseMultiplier"] if levels and levels[0][2] >= 0 else 0
        out = {"effect": effect, "id": e["Id"], "active": active[e["ActiveSkill"]]["Id"] if e["ActiveSkill"] is not None else "",
               "castMs": e["CastTime"], "levels": levels}
        if e["Animation"] is not None:
            out["animation"] = animations[e["Animation"]]
        if first and first["Cooldown"]:
            out["cooldownMs"] = first["Cooldown"]
        if multiplier:
            out["multiplier"] = multiplier
        if constants:
            out["stats"] = constants
        if implicit:
            out["flags"] = implicit
        if e["MinionType"] is not None:
            out["minion"] = True
        out.update(record_variations(e))
        # The GeometryTrigger / SpawnObject row of the skill as the client reads it (spawned_objects.py): where a
        # trigger skill fires its part, and what a spawn skill creates.
        if out["active"] == "geometry_trigger" and (t := spawned_objects.geometry_trigger(e["SkillID"])):
            out["trigger"] = t
        if out["active"] == "spawn_object" and (s := spawned_objects.spawn_object(e["SkillID"])):
            out["spawn"] = s
        # A move_daemon skill's MoveDaemon row: the monster the server creates and moves (spawned_objects.move_daemon).
        if out["active"] == "move_daemon" and (d := spawned_objects.move_daemon(e["SkillID"])):
            out["daemon"] = d
        # The shape the client's Geometry action collects its targets in (geometry_attacks.py): the server's hit test.
        if out["active"] in geometry_attacks.KINDS and (g := geometry_attacks.geometry_attack(e["SkillID"])) is not None:
            out["geometry"] = g
        return out

    # Map areas' bosses too (B3's map bosses look their moves up here; wave 78), unless POE2_BOSSES_MAPS=0.
    with_maps = os.environ.get("POE2_BOSSES_MAPS", "1") != "0"
    found = {}
    for a in areas:
        if a["IsMapArea"] and not with_maps:
            continue
        for b in a["Bosses_MonsterVarietiesKeys"] or []:
            found.setdefault(b, []).append({"area": a["Id"], "level": a["AreaLevel"]})
    for vid, area in EXTRA_VARIETIES.items():
        if vid in by_id and area in area_by_id:
            entry = {"area": area, "level": area_by_id[area]["AreaLevel"]}
            if entry not in found.setdefault(by_id[vid], []):
                found[by_id[vid]].append(entry)
    bosses = []
    for row in sorted(found):
        v = varieties[row]
        seen = []
        for a in found[row]:
            if a not in seen:
                seen.append(a)
        bosses.append({"id": v["Id"], "row": row, "name": v["Name"], "areas": seen,
                       "killFlag": flags[v["Questflag"]]["Id"] if v["Questflag"] is not None else None,
                       "bar": bool(v["BossHealthBar"]), "lifeMultiplier": v["LifeMultiplier"],
                       "damageMultiplier": v["DamageMultiplier"],
                       "skills": [skill(e) for e in v["GrantedEffects"] or []]
                       # The .ot's starting effects after the variety's own (ids 0x102 + k go on unchanged), unless
                       # MonsterVarieties already grants them.
                       + [dict(skill(effect_rows[s]), starting=True) for s in starting_effects(v["BaseMonsterTypeIndex"])
                          if s in effect_rows and effect_rows[s] not in (v["GrantedEffects"] or [])]})
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(OUT, "w", encoding="utf-8") as f:
        f.write("{\"bosses\": [\n" + ",\n".join(" " + json.dumps(b, separators=(",", ":"), ensure_ascii=False) for b in bosses) + "\n]}\n")
    print(f"{len(bosses)} bosses, {sum(len(b['skills']) for b in bosses)} skills -> {OUT}", file=sys.stderr)


if __name__ == "__main__":
    main()
