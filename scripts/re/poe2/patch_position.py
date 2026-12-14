"""Optional client patch for smooth movement in lockstep (PORTING-POE2.md, "A later client"): a few bytes, on a copy of
the client. Run it on the output of `GameServer.Auth patch`, never on the install's exe.

    python scripts/re/poe2/patch_position.py data/poe2/PathOfExileSteam.patched.exe [--check]

1. position: the C->S 0x63 sender fills x, y only outside lockstep, and the server, which then has to estimate where the
   player walked, puts the client back where its estimate says: the player is pulled back at walls and objects. Without
   that jump the client always sends its cell, which the Gateway already takes (InstanceSessionPoe2: a move with a cell
   restarts the walk there).
2. echo: the S->C 0x64 handler puts a lockstep client on the echoed cell, which is the client's own a moment ago: a
   small pull back at each turn. Without its mode test it does what it does outside lockstep: under 46 cells away it
   keeps its place and only bends its direction to the server's line.
3. action: an actor that starts an action (S->C 0x1c8) is put on the action's start cell at once in lockstep
   (0x141e50048 compares it with the actor's cell): a monster whose path the server estimated, or the player after an
   approach the client walked, jumped there. With two jumps changed the rule outside lockstep applies in every mode:
   only from 46 cells away (0x844 squared). The lockstep test always skips to that rule, and the rule's own "only
   outside lockstep" test is gone.

Made for Steam builds 26744644 and 27347227 (1.0.0); the code around each jump has to match exactly once, or nothing is written.
"""
import argparse
import os
import shutil
import sys

NOP = b"\x90"

# (name, code before, the jump, code after, its replacement or None for NOPs).
SITES = [
    # mov rax,[rdi+1a0h]; cmp byte [rax+669h],2; | je | ; mov rax,[rdi+188h]; mov rcx,[rax+8]; mov rax,[rcx+98h];
    # mov rcx,[rax+444h] (the player's cell)
    ("position", bytes.fromhex("488b87a001000080b86906000002"), bytes.fromhex("741e"),
     bytes.fromhex("488b8788010000488b4808488b8198000000488b8844040000"), None),
    # call [rax+1d8h] (the network mode); cmp eax,1; | jne <place> | ; the squared distance to the echoed cell
    ("echo", bytes.fromhex("ff90d801000083f801"), bytes.fromhex("0f8551010000"),
     bytes.fromhex("498b4608488b8898000000418b57282b9144040000"), None),
    # call [rax+1d8h] (mode); cmp eax,2; | jne +2b -> jmp +2b | ; mov r9,[rbx+8]; mov r8d,[rdi]  (lockstep: place at once)
    ("action-lockstep", bytes.fromhex("ff90d801000083f802"), bytes.fromhex("752b"),
     bytes.fromhex("4c8b4b08448b07"), bytes.fromhex("eb2b")),
    # call [rax+1d8h] (mode); cmp eax,1; | jne <skip> | ; mov r9,[rbx+8]; mov r8d,[rdi]; mov rax,[r9+98h]
    ("action-distance", bytes.fromhex("ff90d801000083f801"), bytes.fromhex("0f8581000000"),
     bytes.fromhex("4c8b4b08448b07498b8198000000"), None),
]

# The same four places in the 1.0.0 client (Steam build 27347227).
SITES_100 = [
    ("position", bytes.fromhex("488b87a001000080b88c06000002"), bytes.fromhex("741e"),
     bytes.fromhex("488b8788010000488b4808488b8198000000488b884c040000"), None),
    ("echo", bytes.fromhex("ff90f801000083f801"), bytes.fromhex("0f8551010000"),
     bytes.fromhex("488b4608488b8898000000418b56282b914c040000"), None),
    ("action-lockstep", bytes.fromhex("ff90f801000083f802"), bytes.fromhex("752c"),
     bytes.fromhex("4c8b4b08498b8998000000"), bytes.fromhex("eb2c")),
    ("action-distance", bytes.fromhex("ff90f801000083f801"), bytes.fromhex("0f858e000000"),
     bytes.fromhex("4c8b4b08498b8198000000"), None),
]


def locate(data):
    """[(name, offset of the jump, its replacement, already patched)], or exits unless every site is there exactly once."""
    found = []
    old = SITES[0]
    known = any(data.count(old[1] + jump + old[3]) == 1 for jump in (old[2], NOP * 2))
    for name, before, jump, after, replacement in SITES if known else SITES_100:
        new = replacement or NOP * len(jump)
        counts = data.count(before + jump + after), data.count(before + new + after)
        if counts not in ((1, 0), (0, 1)):
            sys.exit(f"the {name} code was not found exactly once (unpatched, patched: {counts}): "
                     "not a build this patch knows")
        done = counts == (0, 1)
        found.append((name, data.index(before + (new if done else jump) + after) + len(before), new, done))
    return found


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("exe", help="the key-patched client copy to change in place")
    ap.add_argument("--check", action="store_true", help="only say which places are patched")
    args = ap.parse_args()
    if os.path.basename(args.exe).lower() == "pathofexilesteam.exe":
        sys.exit("refusing the install's own exe: give the patched copy")
    data = open(args.exe, "rb").read()

    sites = locate(data)
    for name, at, _, done in sites:
        print(f"{name}: {'patched' if done else 'unpatched'} at file offset 0x{at:x}")
    todo = [(at, new) for _, at, new, done in sites if not done]
    if args.check or not todo:
        return

    # The copy as it was before the first patch.
    backup = args.exe + ".before-position"
    if len(todo) == len(sites):
        shutil.copyfile(args.exe, backup)
    expected = bytearray(data)
    for at, new in todo:
        expected[at:at + len(new)] = new
    with open(args.exe, "r+b") as f:
        for at, new in todo:
            f.seek(at)
            f.write(new)
    if open(args.exe, "rb").read() != bytes(expected):
        with open(args.exe, "wb") as f:
            f.write(data)
        sys.exit("the file did not change as expected; restored")
    print(f"patched {len(todo)} place(s); the copy without them is {backup}")


if __name__ == "__main__":
    main()
