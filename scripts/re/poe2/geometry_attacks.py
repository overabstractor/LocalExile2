"""The GeometryAttack row of a skill, decoded the way the PoE2 client reads it (Steam build 26744644; PORTING-POE2.md,
"GeometryAttack and GeometrySpell: the record and the shape"). bosses.py and monster_skills.py write it into
data/poe2/bosses.json and monster-skills.json as a geometry_attack / geometry_spell / geometry_spell_channelled skill's
"geometry"; the server's hit test (Poe2GeometryAttack.cs) uses the same fields.

    python scripts/re/poe2/geometry_attacks.py GAForsakenSonDoubleSlam BitterGuySwipe   (prints them)

The client's Geometry action class (creator 0x14147e330 for "GeometryAttack" / "GeometrySpell", constructor 0x141998e60,
vtable 0x14336a2f0) looks the row up by the action's skill_behaviour_variation (stat 0x1733, 0x141999054; the table's
first column, GrantedEffects SkillID, not the row index) and keeps it at +0x548. GrantedEffects with SkillID 0 read the
row whose Id is 0, as the client does with no stat. Byte offsets (338-byte rows; the shared schema has no names here):
  +0x28 shape (0x14199c890's switch): 1 a circle, 2 a sector, 3 a rectangle, 4 a ring sector, 5 (one row, not built).
  +0x2c origin, +0x3d / +0x39 the direction's two points (direction = point(+0x39) - point(+0x3d)): one enum for all three
    (0x14199faf0 / 0x14199eef0 / 0x14199f490): 2 the caster's cell (the action's start for +0x3d), 3 the contact event's
    locator on the caster (0x141df3bb0), 4 the action's target location (+0x474), 5 the target object's cell, 6 the
    caster's cell plus its facing x +0x41 cells (0x14016d170), 10 another locator (0x141d49530), 11 the parent action's
    target, 12 the action's start position (else the caster's cell); 1, 7, 8, 9 assert; 13 none (no direction: the
    caster's facing, 0x14199ed4b).
  +0x30 radius / length (grid cells; 0: the distance from the action's start to its target, 0x1419a0410 / 0x1419a0320),
  +0x34 width (rectangle, 0x1419a0170) / inner radius (ring, 0x1419a0270),
  +0x45 the area +% scales the radius, the width and the inner radius, +0xa3 it scales the length (0x1419a0410);
    the factor is (100 + total_skill_area_of_effect_radius_+%_including_final) / 100 (0x14197cec0),
  +0xec the actor's scale scales them too (Positioned data +0x74 x Positioned +0x474: ModelSizeMultiplier / 100),
  +0x71 the arc (degrees, plus the stat geometry_attack_arc_angle, 0x1419a0090; 0: a full turn),
  +0xf4 the direction's turn (degrees, 0x14199ee03), +0xf8 / +0xfc an offset of the origin turned by the caster's
    facing (0x14199ecb2),
  +0x24 the expansion (ms; with +0x111 a speed in cells per second: radius / speed, 0x14199a1b0), +0x7a its step (ms):
    0 collects every target at once at the contact (0x14199a9d5), else the shape grows over the expansion (0x14199a910),
  +0xf3 the expansion follows the action's speed (0x14199a150),
  +0x9f the expansion's sweep (0x14199ce85): 1 outwards, 2 inwards, 3 round the arc, 4 round it the other way.
"""
import json
import os
import struct
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import dat  # noqa: E402

# The ActiveSkills kinds whose action is the Geometry class: ActiveSkills ActionType 241 "GeometryAttack" or 242
# "GeometrySpell" (the creator 0x14147e330 registered for both names at 0x1414782c4 / 0x1414782de); the channelled kinds
# have the same ActionTypes.
KINDS = {"geometry_attack", "geometry_spell", "geometry_spell_channelled", "geometry_attack_channelled"}

GA_PATH = "Data/Balance/GeometryAttack.datc64"
GA_SIZE = 342   # 338 before 1.0.0 (a column added at the end)

_rows = None


def _load():
    global _rows
    if _rows is None:
        dat.fetch([GA_PATH])
        b = open(dat.cached(GA_PATH), "rb").read()
        n = struct.unpack_from("<I", b, 0)[0]
        rows = [b[4 + r * GA_SIZE: 4 + (r + 1) * GA_SIZE] for r in range(n)]
        _rows = {struct.unpack_from("<i", x, 0)[0]: (r, x) for r, x in enumerate(rows)}
    return _rows


def geometry_attack(skill_id):
    """The GeometryAttack row whose first column is skill_id (GrantedEffects SkillID; 0 the row with Id 0), decoded
    (module docstring), or None."""
    rows = _load()
    if (skill_id or 0) not in rows:
        return None
    row, x = rows[skill_id or 0]
    i = lambda k: struct.unpack_from("<i", x, k)[0]
    b = lambda k: bool(x[k])
    return {
        "row": row, "shape": i(0x28), "origin": i(0x2c), "from": i(0x3d), "to": i(0x39), "ahead": i(0x41),
        "radius": i(0x30), "width": i(0x34), "arc": i(0x71), "areaScales": b(0x45), "lengthScales": b(0xa3),
        "sizeScales": b(0xec), "turn": i(0xf4), "offset": [i(0xf8), i(0xfc)], "expandMs": i(0x24), "stepMs": i(0x7a),
        "expandIsSpeed": b(0x111), "followsSpeed": b(0xf3), "sweep": i(0x9f),
    }


def main():
    effects = {r["Id"]: r for r in dat.table("GrantedEffects")}
    for name in sys.argv[1:]:
        e = effects.get(name)
        print(name, json.dumps(geometry_attack(e["SkillID"] if e else int(name))))


if __name__ == "__main__":
    main()
