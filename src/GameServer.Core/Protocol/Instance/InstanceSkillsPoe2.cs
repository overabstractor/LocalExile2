using System.Buffers.Binary;
using GameServer.Core.Protocol.Login;

namespace GameServer.Core.Protocol.Instance;

/// <summary>A skill use the client asks for (C→S <see cref="InstanceSkillsPoe2.UseSkillId"/>). X, Y are the target cell:
/// absolute when the use names a target object, else relative to the player (the client subtracts its own cell).</summary>
public sealed record UseSkillPoe2(uint SkillId, ushort Flags, byte Sequence, byte Options, uint? TargetId, int X, int Y);

/// <summary>PoE2 skill use and its echo (PORTING-POE2.md, wave 21).</summary>
public static class InstanceSkillsPoe2
{
    public const ushort UseSkillId = 0x1a5, ActionStartedId = 0x1c8;

    public const ushort WeaponRecordsId = 0x324;

    /// <summary>The hand type of an empty hand: no ItemClasses row (0x141e862c0 refuses it for a weapon requirement).</summary>
    public const byte NoWeaponType = 0x77;

    /// <summary>The hand type of a bare hand: ItemClasses row 36 "Unarmed" + 1, what the client puts in the player's
    /// records after its creation blob.</summary>
    public const byte UnarmedType = 37;

    /// <summary>
    /// S→C 0x324 (world group, vtable 0x14350c450, reader 0x141f6b3a0; the Actor's handler 0x1421497c0, case at
    /// 0x14214b15e): the Actor's three weapon records again, PoE2's "weapons changed". Object header, u8 (passed to the
    /// Actor's vtable +0x3d0 after the copy), then three records of u8 main hand type, u8 off hand type (ItemClasses row
    /// + 1, <see cref="NoWeaponType"/> for none) and a wstr (u16 BE unit count + UTF-16), copied to the Actor's +0x2c8,
    /// +0x2f0 and +0x318 (stride 0x28). The skills' weapon requirements (0x141e859c0) read the first record's types
    /// (or, with weapon sets, the set's); the client resets them to Unarmed / none after the creation blob
    /// (live 2026-11-04, Frida: 37 and 0x77 whatever the blob held), so the server sends this after the skills.
    /// </summary>
    public static byte[] WeaponRecords(uint objectId, byte mainType, byte offType = NoWeaponType, bool flag = false) =>
        WeaponRecords(objectId, (mainType, offType), (mainType, offType), (NoWeaponType, NoWeaponType), flag);

    /// <summary>The three records as given: the hands in use (record 0, what a skill with source byte 0x40 reads), weapon
    /// set I's and weapon set II's (wave 48: which of records 1 and 2 the client reads for what is not traced; the server
    /// keeps every skill on record 0 and puts the active set's hands there).</summary>
    public static byte[] WeaponRecords(uint objectId, (byte Main, byte Off) current, (byte Main, byte Off) setOne,
        (byte Main, byte Off) setTwo, bool flag = false)
    {
        var w = new LoginWriter().U16(WeaponRecordsId).U32(objectId).U32(0).U8(0).U16(0).U8((byte)(flag ? 1 : 0));
        foreach (var (main, off) in new[] { current, setOne, setTwo }) w.U8(main).U8(off).U16(0);
        return w.ToArray();
    }

    public const ushort TriggeredActionId = 0x1f9;

    /// <summary>
    /// S→C 0x1f9, "instant / triggered action" (reader 0x141f78d50, class vtable 0x1434fe708; Actor handler case
    /// 0x142159f0e → 0x14215b000, whose failure logs "Instant/Triggered actionwas serialized to the client, but the client
    /// failed to execute the action." with skill_instance_id, action_id, object_id, target_id and flags): the server makes
    /// the actor run one of its skills at once, as a triggered part. Object header (0x141f5a300), u32 the Actor's skill
    /// id (+0x20, looked up in its skill list +0xb08), u16 the action's sequence (+0x24 → action +0x122), u16 flags
    /// (+0x3c → action +0x142); flags 0x20: a u32 target object (+0x28, else the location is the target, action +0x150);
    /// 0x2000: two compact ints (+0x34, a start position, action +0x158); 0x200: a structure 0x141a4fa40 reads (not
    /// decoded, never set here); then two compact ints, the target location (+0x2c). Bit 4 goes to +0x3e (the handler
    /// then skips the actor's "can start" check) and the reader clears 0x10, 0x20 and 0x200. The handler creates the
    /// action (0x141e97b30, or 0x141e97870 with bit 8), detaches it and starts it (0x141e5d780). Decoded statically on
    /// Steam build 26744644; not sent yet: the parts built so far (SpawnObject) are the server's to create
    /// (<see cref="SpawnObjectData"/>), so the client's action would draw nothing.
    /// </summary>
    public static byte[] TriggeredAction(uint objectId, uint skillId, ushort sequence, int x, int y, ushort flags = 0,
        uint? targetObjectId = null)
    {
        flags = (ushort)(flags & ~(0x20 | 0x200 | 0x2000));
        if (targetObjectId is not null) flags |= 0x20;
        var w = new LoginWriter().U16(TriggeredActionId).U32(objectId).U32(0).U8(0).U16(0).U32(skillId).U16(sequence).U16(flags);
        // 1.0.0 (reader 0x142462da0): a u32 (+0x28) before the target object; not known, 0 works.
        if (Poe2Build.Is100) w.U32(0);
        if (targetObjectId is { } t) w.U32(t);
        InstanceProtocol.CompactInt(w, x); InstanceProtocol.CompactInt(w, y);
        return w.ToArray();
    }

    public const ushort ActionHitId = 0x1cd;

    /// <summary>Action hit flags: a hit that dealt damage (0x4000, with bit 0), from the main hand (0x0200), a spell
    /// (0x0080), chaos damage (0x0010, a guess: bits 0-4 look like the damage types).</summary>
    public const ushort MeleeHitFlags = 0x4201, SpellChaosHitFlags = 0x4090;

    /// <summary>
    /// S→C 0x1cd "action hit", PoE1's 0x1af (reader 0x141f785e0 → 0x1419a3de0; Actor handler case 0x14215a7c3 →
    /// 0x141e56ae0 → the attacker's ProcessDamagePackageInternal, vtable +0x318 = 0x141e58fa0): the client plays the hit
    /// on the target (its flinch, and the hit's effects). Object header (the attacker), u16 flags, u8 kind (bit 0: apply
    /// now, else it waits for an action of that sequence; 0x10: a u16 action sequence follows; 0x20: a u8 detach index
    /// follows, <see cref="FirstDetachedClone"/>; 0x40: a u8 (its top 3 bits the skill part, 0x141980eb0); 0x80: a u32;
    /// 0x02: a miss byte, left out), the target as a compact uint, then u16 0, u8 hit angle (0..255 a full turn) and the four build-up bytes
    /// (heavy stun, freeze, electrocute, pin: <see cref="HitBuildupPoe2"/>, wave 92; sent 0, filled in place). With a
    /// sequence the hit is matched to the attacker's current action (0xffff, as the server's 0x1c8 sends), which runs the
    /// action's own hit events. Decoded statically on Steam build 26744644 (2026-11-29); 0x1fb, noted as the hit before,
    /// is "clone detached action". With <paramref name="applyNow"/> false (a sequence required) bit 0 is clear: the
    /// client keeps the hit in the attacker's Actor +0x288 (0x141e56ccb) and plays it when that action reaches its own
    /// hit (0x14197d780, from the contact event's 0x141a487a0 or the damage pattern's step 0x141a20110), else when the
    /// action ends (0x141e53890) or its detached clone goes (0x141e5a7c0).
    /// </summary>
    public static byte[] ActionHit(uint attacker, uint target, ushort flags, byte angle, ushort? sequence = 0xffff,
        byte detachedClone = 0, bool applyNow = true)
    {
        if (sequence is null && !applyNow) throw new ArgumentException("a queued hit names its action's sequence", nameof(applyNow));
        byte kind = (byte)((sequence is null ? 0x01 : detachedClone != 0 ? 0x31 : 0x11) & (applyNow ? 0xff : 0xfe));
        var w = new LoginWriter().U16(ActionHitId).U32(attacker).U32(0).U8(0).U16(0).U16(flags).U8(kind);
        if (sequence is { } s) w.U16(s);
        if ((kind & 0x20) != 0) w.U8(detachedClone);
        CompactUInt(w, target);
        return w.U16(0).U8(angle).U32(0).ToArray();
    }

    /// <summary>
    /// The detach index of the first detached clone of an action: what a projectile's hit names (kind bit 0x20). A
    /// projectile skill's action, at its release, clones itself (vtable +0x7a0; the base copy constructor 0x14197a7b0
    /// copies the action id +0x120 and the sequence +0x122 and shares the counter at +0x188) and detaches the clone
    /// (0x141987cd0: +0x124 = the index, pushed on the owner Actor's list +0x270) with the index from the counter
    /// (0x14142b780 → 0x141987ee0: created at {1, 0}, it returns its byte + 1, so 2 for the first clone, then 3 …).
    /// The clone owns the projectiles and outlives the cast. A 0x1cd with kind 0x20 is matched against that list by
    /// (+0x122, +0x124) (handler 0x141e56b2d, ProcessDamagePackageInternal 0x141e59bb3), with 0x20 clear only against
    /// the current action +0x238. GGG's own server names index 2 on a bow shot's hit (PoE1 live capture 2026-10-29).
    /// </summary>
    public const byte FirstDetachedClone = 2;

    /// <summary>The sequence of an action the server started (0x1c8 with 0xffff, <see cref="ActionStarted"/>): the
    /// client keeps it at the action's +0x122 (live, poe2-hit-timing.js: the player's casts carry 65535).</summary>
    public const ushort ServerActionSequence = 0xffff;

    /// <summary>
    /// The action hit of a projectile (a spell's or an attack's): applied now, bound to the cast's first detached clone
    /// (<see cref="FirstDetachedClone"/>), the action that owns the client's projectiles, so the client plays the hit
    /// with that action (its skill's stats, the action's hit events and listeners) whether or not the cast is still
    /// the player's current action. Without the binding (kind 0x01, no sequence) the client plays it with no action at
    /// all (live: every player spell hit reached ProcessDamagePackageInternal with a null action).
    /// </summary>
    public static byte[] ProjectileHit(uint attacker, uint target, ushort flags, byte angle) =>
        ActionHit(attacker, target, flags, angle, ServerActionSequence, FirstDetachedClone);

    // The client's compact unsigned int (0x1408746f0): 7 bits in one byte, then 0x80 + 14 bits, 0xC0 + 21, 0xE0 + 28,
    // else 0xF0 and the four bytes.
    static void CompactUInt(LoginWriter w, uint v)
    {
        if (v < 0x80) w.U8((byte)v);
        else if (v < 0x4000) w.U8((byte)(0x80 | v >> 8)).U8((byte)v);
        else if (v < 0x200000) w.U8((byte)(0xC0 | v >> 16)).U8((byte)(v >> 8)).U8((byte)v);
        else if (v < 0x10000000) w.U8((byte)(0xE0 | v >> 24)).U8((byte)(v >> 16)).U8((byte)(v >> 8)).U8((byte)v);
        else w.U8(0xF0).U32(v);
    }

    /// <summary>The hit angle byte from the attacker towards the target: atan2(dx, −dy) as a share of a full turn.</summary>
    public static byte HitAngle(int dx, int dy) =>
        (byte)((int)Math.Round((Math.Atan2(dx, -dy) / Math.Tau * 256 % 256 + 256) % 256) & 0xff);

    public const ushort AimId = 0x1a8;
    public const int AimLength = 15;

    /// <summary>
    /// C→S 0x1a8 (15 bytes), sent every ~70 ms while the button of an action in progress is held (live 2026-11-05,
    /// Rolling Slam): u8 route, i32 BE x, i32 BE y (relative to the player, as 0x1a5's without a target), u32 BE the
    /// skill id. The client's re-aim of the action. Null for any other message.
    /// </summary>
    public static (uint SkillId, int X, int Y)? ReadAim(ReadOnlySpan<byte> m) =>
        m.Length == AimLength && BinaryPrimitives.ReadUInt16BigEndian(m) == AimId
            ? (BinaryPrimitives.ReadUInt32BigEndian(m[11..]), BinaryPrimitives.ReadInt32BigEndian(m[3..]), BinaryPrimitives.ReadInt32BigEndian(m[7..]))
            : null;

    /// <summary>The C→S 0x1a5 option bit for a target object id.</summary>
    public const byte TargetOption = 0x08;

    /// <summary>
    /// C→S 0x1a5 (class 0x1434e5ae8, built by 0x14210faa0): PoE1's 0x24/0x25 in one message. u8 route, u32 skill id
    /// (0 = the Melee action 0xb188's skill), u16 flags (0x0400 live, PoE1's +0x122), u8 sequence (0xff live), u8 options
    /// (bit 3: a u32 target object id follows; bit 2 outside lockstep), i32 x, i32 y; all big-endian. 19 bytes, 23 with a
    /// target. Live: Space (dodge roll) sends 0103 0400 ff 00 and a cell relative to the player; a left click on a
    /// monster with Punch bound sends 0102 0400 ff 08, the monster's id and its absolute cell.
    /// </summary>
    public static UseSkillPoe2? ReadUseSkill(ReadOnlySpan<byte> m, out int length)
    {
        length = 0;
        if (m.Length < 19 || BinaryPrimitives.ReadUInt16BigEndian(m) != UseSkillId) return null;
        byte options = m[10];
        int at = 11;
        uint? target = null;
        if ((options & TargetOption) != 0)
        {
            if (m.Length < 23) return null;
            target = BinaryPrimitives.ReadUInt32BigEndian(m[at..]);
            at += 4;
        }
        int x = BinaryPrimitives.ReadInt32BigEndian(m[at..]), y = BinaryPrimitives.ReadInt32BigEndian(m[(at + 4)..]);
        length = at + 8;
        return new(BinaryPrimitives.ReadUInt32BigEndian(m[3..]), BinaryPrimitives.ReadUInt16BigEndian(m[7..]), m[9], options,
            target, x, y);
    }

    /// <summary>
    /// S→C 0x1c8 (world group, read 0x141f69830): PoE1's action started 0x1ab. The object header (u32 object id, u32, u8,
    /// u16), u16 flags (bit 0x80: a u32 target object id follows), compact x, y of the actor when the action starts
    /// (+0x2c/+0x30), compact target x, y (+0x24/+0x28), u32 skill id, u16 sequence (0xffff: not a predicted action, the
    /// client starts it), u8 (+0x3c).
    /// </summary>
    public static byte[] ActionStarted(uint objectId, int posX, int posY, int targetX, int targetY, uint skillId,
        ushort flags, uint? targetObjectId = null, ushort sequence = 0xffff)
    {
        var w = new LoginWriter().U16(ActionStartedId).U32(objectId).U32(0).U8(0).U16(0)
            .U16((ushort)(targetObjectId is null ? flags & 0xff7f : flags | 0x80));
        if (targetObjectId is { } t) w.U32(t);
        InstanceProtocol.CompactInt(w, posX); InstanceProtocol.CompactInt(w, posY);
        InstanceProtocol.CompactInt(w, targetX); InstanceProtocol.CompactInt(w, targetY);
        return w.U32(skillId).U16(sequence).U8(0).ToArray();
    }
}
