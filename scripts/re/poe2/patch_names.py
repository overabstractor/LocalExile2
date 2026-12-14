"""Optional client patch (1.0.0, Steam build 27347227): the viewers' names over the heads of their monsters and allies.
A few bytes on the private copy of the client, never on the install's exe:

    python scripts/re/poe2/patch_names.py data/poe2/PathOfExileSteam.patched.exe [--check]

The client draws a label over NPCs, checkpoints, chests and portals (the world labels, manager method 0x140fe3ee0), and
none over monsters. Three places make it draw the same one over an object that has Life, is alive, and carries a name of
its own (ObjectMagicProperties flag 0x80, the std::wstring at +0xe0; only the viewers' objects do):
1. classify (0x140fe0c30: 0 no label, 1 always, 2 when highlighted): 1 for them;
2. filter (0x140fdcc30, asked again each update): yes while they live, so the label goes with the death;
3. text (0x140fe832f, in the generic label 0x140fe7f10): that name instead of the Render component's (the monster's kind),
   in red for an enemy (Positioned +0x1e0, team 1), orange for a unique (a boss), green for an ally.
The code sits in the padding after the last function of .text. Every original byte is checked before anything is written.
"""
import argparse
import os
import shutil
import sys

import pefile
from keystone import KS_ARCH_X86, KS_MODE_64, Ks

BASE, CAVE, ROOM = 0x140000000, 0x33246e0, 0x120
ENEMY, BOSS, ALLY = 0xFFFF6B5E, 0xFFFFA63D, 0xFF6BE87A

CODE = f"""
named:                              /* rcx entity -> al 1: alive, with a name of its own; 2: dead; 0: not one of these */
    push rbx
    sub rsp, 0x20
    mov rbx, rcx
    call 0x{BASE + 0x1c24e0:x}      /* ObjectMagicProperties */
    test rax, rax
    je no
    cmp qword ptr [rax + 0xf0], 0
    je no
    mov rcx, rbx
    call 0x{BASE + 0x1c2730:x}      /* Life */
    test rax, rax
    je no
    cmp dword ptr [rax + 0x1e0], 0
    setle al
    inc al
    jmp end
no: xor eax, eax
end:
    add rsp, 0x20
    pop rbx
    ret
classify:
    mov rcx, rdi
    call named
    cmp al, 1
    je 0x{BASE + 0xfe0d2c:x}
    mov rcx, rsi
    mov rdx, rdi
    cmp byte ptr [rcx + 0x5b2], r12b
    jmp 0x{BASE + 0xfe0c78:x}
filter:
    push rcx
    push rdx
    sub rsp, 0x28
    mov rcx, rdx
    call named
    add rsp, 0x28
    pop rdx
    pop rcx
    test al, al
    je usual
    and al, 1                       /* dead: no, or the label stays on the corpse */
    ret
usual:
    mov qword ptr [rsp + 8], rbx
    jmp 0x{BASE + 0xfdcc35:x}
text:
    lea rdx, [rsi + 0x160]
    test r14, r14
    je back
    cmp qword ptr [r14 + 0xf0], 0
    je back
    lea rdx, [r14 + 0xe0]
    mov r8, qword ptr [r14 + 0xf0]  /* its length (r8 had the kind's) */
    mov byte ptr [rsp + 0x30], 1
    mov r12d, 0x{ALLY:x}
    mov rax, qword ptr [r15 + 0x98]
    cmp word ptr [rax + 0x1e0], 1
    jne back
    mov r12d, 0x{ENEMY:x}
    cmp dword ptr [r14 + 0x144], 3
    jne back
    mov r12d, 0x{BOSS:x}
back:
    jmp 0x{BASE + 0xfe8336:x}
"""
# (place, its bytes, the label of the code above it jumps to)
SITES = [(0xfe0c71, "4438a1b2050000", "classify"), (0xfdcc30, "48895c2408", "filter"), (0xfe832f, "488d9660010000", "text")]


def assemble():
    ks = Ks(KS_ARCH_X86, KS_MODE_64)
    at = lambda label: len(ks.asm(_upto(label), BASE + CAVE)[0])
    body = bytes(ks.asm(CODE, BASE + CAVE)[0])
    return body, {label: at(label) for _, _, label in SITES}


def _upto(label):
    """The code before a label, with the later labels it jumps to left out of the way (forward jumps stay inside it)."""
    return CODE[:CODE.index(f"\n{label}:")]


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("exe")
    ap.add_argument("--check", action="store_true", help="only say whether it is patched")
    args = ap.parse_args()
    if os.path.basename(args.exe).lower() == "pathofexilesteam.exe":
        sys.exit("refusing the install's own exe: give the patched copy")
    data = bytearray(open(args.exe, "rb").read())
    off = pefile.PE(data=bytes(data), fast_load=True).get_offset_from_rva
    body, labels = assemble()
    if len(body) > ROOM:
        sys.exit(f"{len(body)} bytes of code, room for {ROOM}")
    patches = [(off(0x1000) + CAVE - 0x1000, bytes(len(body)), body)]
    for rva, old, label in SITES:
        old = bytes.fromhex(old)
        jump = b"\xe9" + (CAVE + labels[label] - rva - 5).to_bytes(4, "little", signed=True)
        patches.append((off(rva), old, jump + b"\x90" * (len(old) - 5)))
    done = [bytes(data[o:o + len(new)]) == new for o, _, new in patches]
    if args.check or all(done):
        print("names over the viewers' monsters:", "patched" if all(done) else "unpatched")
        return
    for o, old, new in patches:
        if bytes(data[o:o + len(old)]) != old:
            sys.exit(f"unexpected bytes at file offset 0x{o:x}: not the build this patch knows")
    shutil.copyfile(args.exe, args.exe + ".before-names")
    for o, _, new in patches:
        data[o:o + len(new)] = new
    with open(args.exe, "wb") as f:
        f.write(data)
    print(f"patched: {len(body)} bytes of code and {len(SITES)} jumps; the copy without them is {args.exe}.before-names")


if __name__ == "__main__":
    main()
