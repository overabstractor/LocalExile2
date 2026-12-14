"""Writes data/poe2/buffs.json: PoE2's BuffDefinitions rows as the S->C 0x1eb add-buff message needs them (K0's skill
engine; InstanceBuffsPoe2, Poe2Buffs).

    python scripts/re/poe2/buffs.py

One entry per row: "id", "row" (what 0x1eb sends), "invisible", "visual" (BuffVisuals row), "values" (how many u32
values 0x1eb must carry: the GrantedStats count when the row's bool at +0x7c, the schema's IsRecovery, is set, else 0),
"extra" (the row's bool at +0xfe: 0x1eb then carries one more u16), "stats" (the row's Stats by Stats Id, what the
buff grants), "implementation" (BuffDefinitions.Implementation) and "list" (how many u32s of 0x1eb's trailing list the
client's object for that implementation reads, buff_impls.py against the client at POE2_EXE; 0 for an implementation the
client does not register). The reader 0x141f7a960 (build 26744644) reads exactly these. Files come from the Steam
bundles through steamdump, cached in Tools/re/out/poe2.
"""
import json
import os
import struct
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))
sys.path.insert(0, HERE)
import dat  # noqa: E402

OUT = os.path.join(REPO, "data", "poe2", "buffs.json")
# Implementation -> how many u32s its object reads, found by buff_impls.py in the client's code: kept here so that making
# buffs.json needs neither the exe nor a disassembler. --lists measures them again (after a client update).
LISTS = os.path.join(HERE, "buff-lists.json")


def main():
    rows = dat.table("BuffDefinitions")
    stat_ids = [s["Id"] for s in dat.table("Stats")]
    raw = open(dat.cached("Data/Balance/BuffDefinitions.datc64"), "rb").read()
    size = rows[0]["_size"] if rows else 0
    measure = "--lists" in sys.argv
    needs = {} if measure else json.load(open(LISTS, encoding="utf-8"))
    if measure:
        import buff_impls
        regs = buff_impls.registrations()
    out = []
    for r in rows:
        impl = r["Implementation"] or ""
        if impl not in needs:
            needs[impl] = (buff_impls.needs(impl, regs) or 0) if measure and impl else 0
        # The unnamed bool at +0xfe (the third of the four at +0xfc), read straight from the row.
        extra = raw[4 + r["_row"] * size + 0xfe] != 0
        out.append({"id": r["Id"], "row": r["_row"], "invisible": bool(r["Invisible"]), "visual": r["BuffVisual"],
                    "values": len(r["GrantedStats"] or []) if r["IsRecovery"] else 0, "extra": extra,
                    "stats": [stat_ids[k] for k in r["Stats"] or []], "implementation": impl, "list": needs[impl]})
    if measure:
        with open(LISTS, "w", encoding="utf-8") as f:
            json.dump({k: v for k, v in sorted(needs.items()) if v}, f, indent=1)
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(OUT, "w", encoding="utf-8") as f:
        f.write("[\n" + ",\n".join(" " + json.dumps(b, separators=(",", ":"), ensure_ascii=False) for b in out) + "\n]\n")
    print(f"{len(out)} buffs -> {OUT}", file=sys.stderr)


if __name__ == "__main__":
    main()
