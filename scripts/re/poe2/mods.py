"""Writes data/poe2/mods.json: the PoE2 item modifiers (PORTING-POE2.md, waves 39, 42 and 69).

    python scripts/re/poe2/mods.py

The Mods.datc64 rows an item can get, each tagged with its source:
- "regular": the prefixes and suffixes (GenerationType 1 / 2) of the equipment (Domain 1), flask and charm (2) and jewel
  (11) domains that can spawn (a positive spawn weight) and are not essence-only: what drops, orbs and the regular
  crafting roll. BaseItemTypes.ModDomain says which domain an item draws from;
- "desecrated": Domain 28's prefixes and suffixes that can spawn on items (the Abyss "of Amanamu" / "Kurgal's" ...
  mods a desecrated item reveals; the "Map..." rows of that domain are waystone mods and left out);
- "corrupted": the Vaal Orb's corrupted implicits (GenerationType 5, Domains 1 and 11);
- "corruption_upgrade": GenerationType 3 rows of Domain 1 with spawn weights (the CorruptionUpgrade... implicits);
- "essence": rows that never spawn (weight 0 or essence-only) but that an essence grants (EssenceMods.datc64).

Per mod:
- id, hash: the row's Id and HASH16 (the item data names the mod by it, mod reader 0x1426b69e0);
- name: the affix text ("Apprentice's", "of the Brute"); kind: "prefix", "suffix" or "corrupted" (an implicit);
- source, domain (Mods.Domain), level (the item level it needs), type (ModType row), families (ModFamily Ids: an item
  has at most one mod of a family);
- stats: per stat, Stat1..Stat8 up to the first empty one (the client counts the values the same way, 0x1426b6fb0):
  [Stats Id, minimum, maximum];
- spawnWeights: [Tags Id, weight] in the row's order; the first tag the item has decides (0 = never), as in PoE1.
  A third element "guess" marks a weight poe2db does not know (see below);
- modTags: Mods.ImplicitTags, the mod's own tags ("attribute", "life", "attack", "unveiled_mod" ...: what an omen or a
  "modifier of a type" filters on); addsTags: Mods.Tags, the tags the mod gives the item it is on (the wands' fire spell
  damage prefix adds no_cold_spell_mods ... so that a wand gets one element of spell damage);
- essences: [BaseItemTypes Id of the essence, [ItemClasses Ids it applies to]] when an essence grants this row
  (EssenceMods: Essence, TargetItemCategory (EssenceTargetItemCategories.ItemClasses), Mod);
- gold: its GoldModPrices row [Value, BasePricePercent] (the vendor price, Poe2Shops.ItemValue).

The weights. The client's SpawnWeight_Values are all 0 or 1 on build 26744644 (GGG keeps the real ones on the server).
poe2db.tw shows them per item class: scripts/re/poe2/poe2db_mods.py saves them in scripts/re/poe2/poe2db-mods.json
(committed, community data). A page's weight belongs to the first of the mod's spawn tags that the page's base has,
so it lands on that (mod, tag). Where poe2db shows 0 or 1 (its "not known": the flasks, charms, corrupted and
desecrated tables) or no page has the pair, the weight is a guess: the median of the mod's known weights on other tags,
else of its families' known weights, else 1000 for a regular mod (the most common known weight) and 1 for the others
(equal chances inside a pool that is unknown as a whole).

dat.py reads Mods with its StatNValue columns as min/max pairs (see dat.OVERRIDES).

It also writes data/poe2/words.json, the rare item names (wave 42): the Words.datc64 rows of word lists 1 (the name's
first word) and 2 (its second), each {hash: HASH32 (the magic properties' bit 8 sends it, reader 0x1423d3830), text,
list, spawnWeights: [Tags Id, weight]}, drawn by the item's tags as the mods are.
"""
import collections
import json
import os
import statistics
import sys

import dat

OUT = os.path.join(dat.REPO, "data", "poe2", "mods.json")
WORDS_OUT = os.path.join(dat.REPO, "data", "poe2", "words.json")
POE2DB = os.path.join(os.path.dirname(os.path.abspath(__file__)), "poe2db-mods.json")
RARE_WORD_LISTS = (1, 2)
KINDS = {1: "prefix", 2: "suffix", 3: "corrupted", 5: "corrupted"}
REGULAR_DOMAINS = (1, 2, 11)  # equipment, flasks and charms, jewels (BaseItemTypes.ModDomain)
DESECRATED_DOMAIN = 28
CORRUPTED_DOMAINS = (1, 11)
# poe2db's sections by our source.
SECTIONS = {"regular": ("normal",), "corrupted": ("corrupted",), "desecrated": ("desecrated",),
            "corruption_upgrade": ("corruption_upgrade",)}
DEFAULT_WEIGHT = {"regular": 1000}


def source_of(m, spawns):
    d, g = m["Domain"], m["GenerationType"]
    if spawns and g in (1, 2) and d in REGULAR_DOMAINS and not m["IsUnscalable"]:
        return "regular"
    if spawns and g in (1, 2) and d == DESECRATED_DOMAIN and not m["Id"].startswith("Map"):
        return "desecrated"
    if spawns and g == 5 and d in CORRUPTED_DOMAINS:
        return "corrupted"
    if spawns and g == 3 and d == 1:
        return "corruption_upgrade"
    return None


def load_poe2db():
    return json.load(open(POE2DB, encoding="utf-8")) if os.path.exists(POE2DB) else []


def main():
    tags = [r["Id"] for r in dat.table("Tags")]
    stats = [r["Id"] for r in dat.table("Stats")]
    families = [r["Id"] for r in dat.table("ModFamily")]
    # GoldModPrices (vendor price, Poe2Shops.ItemValue): [Value, BasePricePercent] by Mods row.
    gold = {r["Mod"]: [r["Value"], r["BasePricePercent"]] for r in dat.table("GoldModPrices")}
    rows = dat.table("Mods")
    by_id = {m["Id"]: m for m in rows}
    pages = load_poe2db()

    def spawn_list(m):
        return [(tags[t], w) for t, w in zip(m["SpawnWeight_Tags"], m["SpawnWeight_Values"])]

    def matched(m, page_tags):
        for t, w in spawn_list(m):
            if t in page_tags:
                return t, w
        return None, 0

    # poe2db's weights by (mod, tag), and the essences by mod.
    known = collections.defaultdict(collections.Counter)
    essences = collections.defaultdict(set)
    for p in pages:
        page_tags = set(p.get("tags") or []) | {"default"}
        for source, sections in SECTIONS.items():
            for s in sections:
                for entry in p["mods"].get(s, []):
                    m = by_id.get(entry[0])
                    tag, w = matched(m, page_tags) if m else (None, 0)
                    if tag and w > 0 and entry[2] > 1:
                        known[(m["Id"], tag)][entry[2]] += 1
    # EssenceMods.datc64: per essence and item category (EssenceTargetItemCategories, a list of ItemClasses) the Mods row.
    bases = dat.table("BaseItemTypes")
    classes = [c["Id"] for c in dat.table("ItemClasses")]
    categories = dat.table("EssenceTargetItemCategories")
    essence_rows = dat.table("Essences")
    for e in dat.table("EssenceMods"):
        if e["Mod"] is None or e["Essence"] is None or e["TargetItemCategory"] is None:
            continue
        essence = bases[essence_rows[e["Essence"]]["BaseItemType"]]["Id"]
        cat = categories[e["TargetItemCategory"]]
        essences[rows[e["Mod"]]["Id"]].add((essence, tuple(classes[c] for c in cat["ItemClasses"])))
    weight_of = {k: c.most_common(1)[0][0] for k, c in known.items()}
    by_mod = collections.defaultdict(list)
    for (i, _), w in weight_of.items():
        by_mod[i].append(w)
    by_family = collections.defaultdict(list)
    for i, ws in by_mod.items():
        for f in by_id[i]["Families"]:
            by_family[f].extend(ws)

    out, guessed, exact = [], 0, 0
    for m in rows:
        spawns = any(w > 0 for _, w in spawn_list(m))
        source = source_of(m, spawns)
        if source is None:
            if m["Id"] in essences and m["GenerationType"] in (1, 2):
                source = "essence"
            else:
                continue
        weights = []
        for t, w in spawn_list(m):
            if w <= 0 or source == "essence":
                weights.append([t, 0 if source == "essence" else w])
            elif (m["Id"], t) in weight_of:
                weights.append([t, weight_of[(m["Id"], t)]])
                exact += 1
            else:
                pool = by_mod.get(m["Id"]) or [x for f in m["Families"] for x in by_family.get(f, [])]
                guess = statistics.median_low(pool) if pool else DEFAULT_WEIGHT.get(source, 1)
                weights.append([t, guess, "guess"])
                guessed += 1
        rolled = []
        for i in range(1, 9):
            key = m[f"Stat{i}"]
            if key is None:
                break
            lo, hi = m[f"Stat{i}Value"]
            rolled.append([stats[key], min(lo, hi), max(lo, hi)])
        row = {"id": m["Id"], "hash": m["HASH16"], "name": m["Name"], "kind": KINDS[m["GenerationType"]],
               "source": source, "domain": m["Domain"], "level": m["Level"], "type": m["ModType"],
               "families": [families[f] for f in m["Families"]], "stats": rolled, "spawnWeights": weights,
               "modTags": [tags[t] for t in m["ImplicitTags"]], "addsTags": [tags[t] for t in m["Tags"]]}
        if m["Id"] in essences:
            row["essences"] = sorted([[e, list(c)] for e, c in essences[m["Id"]]])
        if m["_row"] in gold:
            row["gold"] = gold[m["_row"]]
        out.append(row)
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(OUT, "w", encoding="utf-8") as f:
        f.write("[\n" + ",\n".join(" " + json.dumps(r, separators=(",", ":"), ensure_ascii=False) for r in out) + "\n]\n")
    counts = collections.Counter(r["source"] for r in out)
    print(f"{len(out)} mods ({dict(counts)}; weights: {exact} from poe2db, {guessed} guessed) -> {OUT}", file=sys.stderr)
    words = [{"hash": w["HASH32"], "text": w["Text"], "list": w["Wordlist"],
              "spawnWeights": [[tags[t], v] for t, v in zip(w["SpawnWeight_Tags"], w["SpawnWeight_Values"])]}
             for w in dat.table("Words") if w["Wordlist"] in RARE_WORD_LISTS]
    with open(WORDS_OUT, "w", encoding="utf-8") as f:
        f.write("[\n" + ",\n".join(" " + json.dumps(r, separators=(",", ":"), ensure_ascii=False) for r in words) + "\n]\n")
    print(f"{len(words)} rare name words -> {WORDS_OUT}", file=sys.stderr)


if __name__ == "__main__":
    main()
