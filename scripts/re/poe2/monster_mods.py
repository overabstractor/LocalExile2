"""Writes data/poe2/monster-mods.json: what magic and rare monsters are made of (PORTING-POE2.md, wave 49).

    python scripts/re/poe2/monster_mods.py

Run it after monster_varieties.py (it reads data/poe2/monster-varieties.json for the varieties' tags). From Mods.datc64,
Words.datc64 and MonsterVarieties.datc64:
- innate: per rarity ("magic", "rare", "unique") the rarity's own mods, MonsterMagicN / MonsterRareN / MonsterUniqueN
  (Domain 3, GenerationType 3), every monster of the rarity has them: [Stats Id, value] each (their life, experience,
  drop quantity and rarity, speed). The client is not sent them (PoE2's magic properties have no hidden list);
- affixes: the monster domain's (Domain 3) prefixes (GenerationType 1) and suffixes (2) that can spawn: id, hash
  (HASH16, what ObjectMagicProperties names), name, kind, level, families, stats ([Stats Id, min, max], to the first
  empty one, as mods.py), spawnWeights ([Tags Id, weight]; the first tag the monster has decides), and whether it needs
  a system beyond its stats: buff (a BuffTemplate: an aura), skill (GrantedEffectsPerLevel), onDeath (MonsterOnDeath);
  since wave 98 also monster (MonsterMetadata: the daemon the official server spawns for it, the grounds on death and
  trails, beacons, volatile plants ...) and aura ({buff: BuffDefinitions Id, radius: AuraRadius, allies}, from the
  BuffTemplate, or null);
- words: the rare monster name parts, Words lists 3 (prefix) and 4 (suffix): [HASH32, text, spawnWeights];
- tags: per variety in monster-varieties.json its MonsterVarieties Tags (Tags Ids);
- areas: per WorldAreas row the fields that set its monsters' rarity (PORTING-POE2.md, wave 66; the columns are
  unnamed in the community schema, the meanings are ours and documented there): magicPacks (+0x1f6 / 1000) and
  rareMonsters (+0x1fa / 1000), the least magic packs and rare monsters in the area (a fraction is the chance of one
  more); magicChance (+0x297) and rareChance (+0x29b), each pack's chance in 1/10000 to be magic or to have a rare;
  magicMods (+0x262) and rareMods (+0x252), weights of 1, 2, 3, ... affixes ([0] = not set, left empty); bosses, the
  area's Bosses_MonsterVarietiesKeys (unique). Rows that set none of them are left out.
"""
import json
import os
import sys

import dat

OUT = os.path.join(dat.REPO, "data", "poe2", "monster-mods.json")
VARIETIES = os.path.join(dat.REPO, "data", "poe2", "monster-varieties.json")
MONSTER_DOMAIN = 3
KINDS = {1: "prefix", 2: "suffix"}
INNATE = {"magic": "MonsterMagic", "rare": "MonsterRare", "unique": "MonsterUnique"}


def stats_of(m, names):
    out = []
    for i in range(1, 9):
        key = m[f"Stat{i}"]
        if key is None:
            break
        lo, hi = m[f"Stat{i}Value"]
        out.append([names[key], min(lo, hi), max(lo, hi)])
    return out


def main():
    tags = [r["Id"] for r in dat.table("Tags")]
    stats = [r["Id"] for r in dat.table("Stats")]
    families = [r["Id"] for r in dat.table("ModFamily")]
    mods = dat.table("Mods")
    by_id = {m["Id"]: m for m in mods}
    innate = {}
    for rarity, prefix in INNATE.items():
        rows, i = [], 1
        while (m := by_id.get(f"{prefix}{i}")) is not None:
            rows.append({"id": m["Id"], "hash": m["HASH16"], "stats": [[s, lo] for s, lo, _ in stats_of(m, stats)]})
            i += 1
        innate[rarity] = rows
    templates = dat.table("BuffTemplates")
    buffs = [r["Id"] for r in dat.table("BuffDefinitions")]

    def aura_of(m):
        # Wave 98: BuffTemplates' BuffDefinition, AuraRadius (game units) and _4, read as the side it affects
        # ([1, 2]: allies, [3] / [3, 5]: enemies, PORTING-POE2.md wave 98).
        t = m["BuffTemplate"]
        if t is None or templates[t]["BuffDefinition"] is None or not templates[t]["AuraRadius"]:
            return None
        r = templates[t]
        return {"buff": buffs[r["BuffDefinition"]], "radius": r["AuraRadius"], "allies": 3 not in (r["_4"] or [])}

    affixes = []
    for m in mods:
        if m["Domain"] != MONSTER_DOMAIN or m["GenerationType"] not in KINDS:
            continue
        weights = [[tags[t], w] for t, w in zip(m["SpawnWeight_Tags"], m["SpawnWeight_Values"])]
        if not any(w > 0 for _, w in weights):
            continue
        affixes.append({"id": m["Id"], "hash": m["HASH16"], "name": m["Name"], "kind": KINDS[m["GenerationType"]],
                        "level": m["Level"], "families": [families[f] for f in m["Families"]],
                        "stats": stats_of(m, stats), "spawnWeights": weights,
                        "buff": m["BuffTemplate"] is not None or bool(m["BuffTemplate2"]),
                        "skill": bool(m["GrantedEffectsPerLevel"]), "onDeath": bool(m["MonsterOnDeath"]),
                        "monster": m["MonsterMetadata"] or None, "aura": aura_of(m)})
    words = {"prefix": [], "suffix": []}
    for w in dat.table("Words"):
        kind = {3: "prefix", 4: "suffix"}.get(w["Wordlist"])
        if kind:
            words[kind].append([w["HASH32"], w["Text"],
                                [[tags[t], v] for t, v in zip(w["SpawnWeight_Tags"], w["SpawnWeight_Values"])]])
    varieties = dat.table("MonsterVarieties")
    row_of = {r["Id"]: i for i, r in enumerate(varieties)}
    wanted = [v["id"] for v in json.load(open(VARIETIES, encoding="utf-8"))] if os.path.exists(VARIETIES) else []
    variety_tags = {v: [tags[t] for t in varieties[row_of[v]]["Tags"]] for v in wanted if v in row_of}
    areas = {}
    for a in dat.table("WorldAreas"):
        rules = {"magicPacks": a["_51"] / 1000, "rareMonsters": a["_52"] / 1000, "magicChance": a["_70"],
                 "rareChance": a["_71"], "magicMods": a["_63"] if any(a["_63"]) else [],
                 "rareMods": a["_62"] if any(a["_62"]) else [],
                 "bosses": [varieties[v]["Id"] for v in a["Bosses_MonsterVarietiesKeys"] or []]}
        if any(rules.values()):
            areas[a["Id"]] = rules
    out = {"innate": innate, "affixes": affixes, "words": words, "tags": variety_tags, "areas": areas}
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(OUT, "w", encoding="utf-8") as f:
        json.dump(out, f, ensure_ascii=False, separators=(",", ":"))
        f.write("\n")
    print(f"{sum(len(r) for r in innate.values())} innate mods, {len(affixes)} affixes, "
          f"{len(words['prefix'])}+{len(words['suffix'])} name words, {len(variety_tags)} varieties, {len(areas)} areas -> {OUT}", file=sys.stderr)


if __name__ == "__main__":
    main()
