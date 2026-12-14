"""Writes data/poe2/quests.json: what the PoE2 server needs to keep and send a character's quest state
(PORTING-POE2.md, wave 27).

    python scripts/re/poe2/quests.py ["G:/SteamLibrary/steamapps/common/Path of Exile 2/Bundles2"]

- "flags": the QuestFlags Ids in row order. The client's quest flag set (the Player component's, sent again with 0x2f9)
  holds row indices; the server stores the Ids.
- "waypoints": the areas of the World panel's waypoint bitset (S->C 0x5a, 22 bytes), in bit order: the WorldAreas rows
  with HasWaypoint whose column _45 (the row's +0x1b4) is 1 (a town), 2 (an area) or 31, at most 175, as the client's
  0x141f68930 lists them. Each with its Id, HASH16, act and whether it is a town.
- "areas": per WorldAreas Id, "entered": the Ids of its FlagOnEntered flags (Visited-G1_2 ...), which the server sets when
  the character enters the area (the NPCs' gossip options need them), and "granted": the flags the game expects a
  character there to have, which the server grants on entry too, since Auth drops new characters straight into the
  camp: the area's RequiredFlags (MillerDefeated for the Act 1 areas) and, for a town, the FlagOnEntered of the act's
  first areas (those that connect to the town alone: Visited-G1_1). Live 2026-11-04 the World panel hid the camp's pin
  and the map's border without Visited-G1_1 (MapPins G1_town / G1_MapBorder_* QuestFlags1).
- "passiveRewards": per QuestFlags Id, the passive skill points, weapon set passive skill points and permanent stats
  the flag grants (QuestStaticRewards, see passive_rewards); the server adds the points to the level's in S->C 0x3a and
  the stats to the character's.
- "questItems": per quest item's BaseItemTypes Id, the flag held while carrying it and the flag using it sets (QuestItems,
  see quest_items).
- "rewardOffers": per QuestRewardOffers Id, the flag taking it sets, its gold and its items in RewardOrder (QuestRewards,
  see reward_offers).
- "npcMetFlags": per NPCs row, the flag a dialogue with that NPC sets (NPCs QuestFlags: Met-Renly; see met_flags).
- "areas" "granted" leaves out side areas far above their connections' level (see granted; wave 97).

Files come from the Steam bundles through scripts/re/poe2/steamdump and are cached in Tools/re/out/poe2 (dat.py).
"""
import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))
sys.path.insert(0, HERE)
import dat  # noqa: E402

OUT = os.path.join(REPO, "data", "poe2", "quests.json")
# WorldAreas +0x1b4 (column _45 of the 0.5.5e schema) values the bitset takes, and its size (0x141f68930: 0xaf entries).
WAYPOINT_KINDS = (1, 2, 31)
MAX_WAYPOINTS = 175
# How far above its nearest non-town connection an area's level may be and still grant its RequiredFlags on entry.
SIDE_AREA_LEVEL_GAP = 5


def main():
    flags = [r["Id"] for r in dat.table("QuestFlags")]
    areas = dat.table("WorldAreas")
    waypoints = [{"id": r["Id"], "hash": r["HASH16"], "act": r["Act"], "town": bool(r["IsTown"])}
                 for r in areas if r["HasWaypoint"] and r["_42"] in WAYPOINT_KINDS][:MAX_WAYPOINTS]
    def granted(row, r):
        # A side area reached long before its level (Root Hollow: level 15 off the level 4 Grelwood, RequiredFlags
        # IronCountKilled) grants nothing: walking in early completed The Mad Wolf of Ogham and hid the camp's NPCs
        # (wave 97). The main path's areas still grant their gate flags, since the server does not close those gates.
        levels = [areas[c]["AreaLevel"] for c in r["Connections"] or [] if not areas[c]["IsTown"]]
        if not r["IsTown"] and levels and r["AreaLevel"] > min(levels) + SIDE_AREA_LEVEL_GAP:
            return []
        given = [flags[f] for f in r["RequiredFlags"] or []]
        if r["IsTown"]:
            for first in areas:
                if first["Act"] == r["Act"] and first["Connections"] == [row]:
                    given += [flags[f] for f in first["FlagOnEntered"] or []]
        return given

    entered = {}
    for row, r in enumerate(areas):
        given = granted(row, r)
        if r["FlagOnEntered"] or given:
            entered[r["Id"]] = {"entered": [flags[f] for f in r["FlagOnEntered"] or []], "granted": given}
    for r in areas:
        if r["IsTown"] and r["Id"] in entered: print(f'{r["Id"]}: granted {entered[r["Id"]]["granted"]}', file=sys.stderr)
    rewards = passive_rewards(flags)
    items = quest_items(flags)
    offers = reward_offers(flags)
    met = met_flags(flags)

    def section(name, d):
        return (f',\n "{name}": {{\n' + ",\n".join(f"  {json.dumps(k)}:{json.dumps(v, separators=(',', ':'))}" for k, v in d.items())
                + "\n }")

    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    with open(OUT, "w", encoding="utf-8") as f:
        f.write('{\n "flags": ' + json.dumps(flags, separators=(",", ":")) + ',\n "waypoints": [\n'
                + ",\n".join("  " + json.dumps(w, separators=(",", ":")) for w in waypoints) + '\n ]'
                + section("areas", entered) + section("passiveRewards", rewards) + section("questItems", items)
                + section("rewardOffers", offers) + section("npcMetFlags", met) + "\n}\n")
    print(f"{len(flags)} flags, {len(waypoints)} waypoint areas, {len(entered)} areas with entry flags, "
          f"{len(rewards)} passive point rewards ({sum(r['points'] for r in rewards.values())} points, "
          f"{sum(r['weaponSet'] for r in rewards.values())} weapon set points), {len(items)} quest items, "
          f"{len(offers)} reward offers -> {OUT}", file=sys.stderr)


# QuestItems (Data/Balance; PORTING-POE2.md, wave 50): per quest item (its BaseItemTypes Id), the flag the character
# has while holding it (column TriggeredQuestFlag: UnaSkillBookHeld) and the flag using it sets (the column the shared
# schema calls QuestComplete: UnaSkillBookUsed, the QuestStaticRewards flag that grants the points), with the row's
# Script ("skill_book" for the Books of Specialisation and Candlemass' Essence, "consume_quest_item_create_item" for the
# Gembloom Skull). Items without a "used" flag (keys, lutes, the atlas books) are kept for their "held" flag.
def quest_items(flags):
    bases = dat.table("BaseItemTypes")
    out = {}
    for r in dat.table("QuestItems"):
        if r["BaseItemType"] is None or r["TriggeredQuestFlag"] is None:
            continue
        used = r["QuestComplete"]
        out[bases[r["BaseItemType"]]["Id"]] = {"held": flags[r["TriggeredQuestFlag"]],
                                                "used": flags[used] if used is not None else None, "script": r["Script"] or ""}
    return out


# QuestRewardOffers and QuestRewards (wave 50): per offer Id (an NPCTalk QuestReward option's QuestRewardOffersKey,
# server-objects.json "offer"), the flag taking the reward sets (the offer's QuestFlag: MillerRewardTaken; null for
# UnaLute, whose option excludes UnaLuteQuestRewardTaken instead) and its rewards (BaseItemTypes Id, level, stack).
# Offers whose column _6 is set (UnaLute, TreeOfSouls, FindTheSuicideNote ...) have a single quest item: "direct".
def reward_offers(flags):
    bases = dat.table("BaseItemTypes")
    offers = dat.table("QuestRewardOffers")
    # Column _14 is the offer's gold (MudBurrower 100, CaravanRescue 200, the Act 2 offers 400; poe2db lists
    # Treacherous Ground's reward as "100 Gold, Uncut Support Gem (iLv4)"; wave 97).
    out = {o["Id"]: {"taken": flags[o["QuestFlag"]] if o["QuestFlag"] is not None else None, "direct": bool(o["_6"]),
                     "gold": o["_14"] or 0, "rewards": []} for o in offers}
    for r in dat.table("QuestRewards"):
        if r["RewardOffer"] is None or r["Reward"] is None:
            continue
        out[offers[r["RewardOffer"]]["Id"]]["rewards"].append(
            {"item": bases[r["Reward"]]["Id"], "level": r["RewardLevel"], "stack": max(1, r["RewardStack"] or 1),
             "order": r["RewardOrder"] or 0})
    for v in out.values():
        v["rewards"].sort(key=lambda r: r["order"])
        for r in v["rewards"]:
            del r["order"]
    return {k: v for k, v in out.items() if v["rewards"] or v["gold"]}


# NPCs (wave 97): per NPCs row, the "met" flag its QuestFlags column names (Renly's Met-Renly, the Hooded One's
# Met-HoodedOne). The server sets it when a dialogue with the NPC ends; gossip options need it (Finn's "Met-Renly"), and
# Renly's .ot moves him from the camp gate (RenlyIntro) to the forge with it.
def met_flags(flags):
    return {str(i): flags[r["QuestFlags"]] for i, r in enumerate(dat.table("NPCs")) if r["QuestFlags"] is not None}


# QuestStaticRewards (Data/Balance, 131 rows on 0.5.5e): per quest flag, the passive skill points (column _1, the
# row's +0x10) and the weapon set passive skill points (column _7, +0x5c) the flag grants. Read from the table's
# values: the twelve "...SkillBookUsed" / "SacrificialHeartDestroyed" / "A4Tattoo4Used" rows give 2 and 2 (12 x 2 = 24,
# PoE2's quest passive points), G5_6_7_FishCaught 1 and 0, LogbookQuestRune1Used 1 and 1, and the two test rows
# SplitPointsTestFlag / SplitPassiveTestFlagOne only weapon set points (30, 6), which leaves _7 the weapon set column.
# With them the row's permanent stats (RewardStats / RewardStatsValues: +20 life for ManorGargoyleUsed, +30 spirit for
# the Spirit Draughts, +10 % resistances ...) as [Stats Id, client key (Stats row + 1), value], like passives.json's.
# Rows granting nothing are left out, and the Split* test flags; the "_5" byte (2 on the four first rows) is not
# understood.
def passive_rewards(flags):
    stats = [r["Id"] for r in dat.table("Stats")]
    rewards = {}
    for r in dat.table("QuestStaticRewards"):
        points, weapon_set = r["_1"], r["_7"]
        given = [[stats[s], s + 1, v] for s, v in zip(r["RewardStats"] or [], r["RewardStatsValues"] or [])]
        if r["QuestFlag"] is None or flags[r["QuestFlag"]].startswith("Split") or not (points or weapon_set or given):
            continue
        rewards[flags[r["QuestFlag"]]] = {"points": points, "weaponSet": weapon_set, "stats": given}
    return rewards


if __name__ == "__main__":
    main()
