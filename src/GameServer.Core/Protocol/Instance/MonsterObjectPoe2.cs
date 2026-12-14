namespace GameServer.Core.Protocol.Instance;

/// <summary>
/// A PoE2 monster (PORTING-POE2.md, wave 20): a 0x2f7 object whose type is a MonsterVarieties row registered at a level
/// by S→C 0x21 (<see cref="InstanceProtocolPoe2.MonsterTypes"/>), "&lt;variety Id&gt;@&lt;level&gt;" as in PoE1. The
/// components come from the variety's .ot chain (Positioned first, then the sections parent-first; `Metadata/Monsters/
/// Monster`: Stats, ObjectMagicProperties, BaseEvents, Pathfinding, Buffs, Life, Animated, Inventories, Actor, Monster,
/// Functions, then what the type adds).
/// </summary>
/// <param name="Components">The type's components in deserialize order.</param>
/// <param name="TransitionState">Transitionable's state, 1..num_states (PoE1: state 0 crashes the client).</param>
/// <param name="SharedStates">The StateMachine's shared states in .ot order (define_shared_state and
/// define_shared_checkpoint_state); the client throws unless the count matches the type.</param>
/// <param name="Skills">The Actor's skills (its attack, wave 23), as the player's.</param>
public sealed record MonsterObjectPoe2(int GridX, int GridY, uint Life, IReadOnlyList<string> Components, float Rotation = 0,
    string? Model = null, ushort Team = 1, byte TransitionState = 1, IReadOnlyList<string>? SharedStates = null,
    IReadOnlyList<GrantedSkillPoe2>? Skills = null)
{
    public static readonly string[] BaseComponents =
        ["Positioned", "Stats", "ObjectMagicProperties", "BaseEvents", "Pathfinding", "Buffs", "Life", "Animated",
         "Inventories", "Actor", "Monster", "Functions"];

    /// <summary>The rarity, the affixes (the explicit list) and a rare's name (Words HASH32 keys, prefix then suffix) of
    /// ObjectMagicProperties (wave 49, <see cref="WriteMagicProperties"/>); a normal monster sends none.</summary>
    public MonsterRarity Rarity { get; init; }
    public IReadOnlyList<ItemMod> Mods { get; init; } = [];
    public IReadOnlyList<uint> NameWords { get; init; } = [];

    /// <summary>A name of its own (ObjectMagicProperties flag bit 7), which wins over the rare's words: a viewer's.</summary>
    public string? CustomName { get; init; }

    /// <summary>Stats sent after the life and the attack's (a magic or rare monster's movement_velocity_+permyriad).</summary>
    public IReadOnlyList<(uint Key, int Value)> ExtraStats { get; init; } = [];

    /// <summary>Components a type may add after the base list that this blob can write.</summary>
    static readonly HashSet<string> Extras = ["Transitionable", "StateMachine", "DiesAfterTime"];

    /// <summary>
    /// Components without creation data that boss types add (wave 75), written as nothing:
    /// <list type="bullet">
    /// <item>Preload: both of its .ot type vtables on build 26744644 (<c>0x1433b99a0</c>, <c>0x1433b9a88</c>; name getter
    /// <c>0x141701650</c>) have <c>ret 0</c> (<c>0x14010c9b0</c>) as slot 19, the component builder: the client builds no
    /// Preload component, so it has no place in the creation data or in the component indexes
    /// (<see cref="ComponentIndex"/>).</item>
    /// <item>ControlZone: built (slot 19 <c>0x141702c90</c>), its vtable <c>0x1433cea10</c> reads nothing (wave 27,
    /// <see cref="ServerObjectPoe2"/>).</item>
    /// </list>
    /// Only accepted while <see cref="AllowNoDataExtras"/> is set (the boss framework's switch,
    /// <c>Game_POE2_BOSSES=1</c>): not seen live.
    /// </summary>
    static readonly HashSet<string> NoDataExtras = ["Preload", "ControlZone"];

    /// <summary>Components the client does not build at all (no data, no index).</summary>
    static readonly HashSet<string> NotBuilt = ["Preload"];

    /// <summary>Accept <see cref="NoDataExtras"/> (set by the Gateway from <c>Game_POE2_BOSSES=1</c>).</summary>
    public static bool AllowNoDataExtras { get; set; } = World.Poe2Bosses.Enabled;

    /// <summary>The registered type path of a variety at a level (1..100).</summary>
    public static string TypePath(string varietyId, byte level) => $"{varietyId}@{level}";

    public static bool CanSerialize(IReadOnlyList<string> components) =>
        components.Count >= BaseComponents.Length && components.Take(BaseComponents.Length).SequenceEqual(BaseComponents) &&
        components.Skip(BaseComponents.Length).All(c => Extras.Contains(c) || AllowNoDataExtras && NoDataExtras.Contains(c));

    /// <summary>The StateMachine's shared state values (in <see cref="SharedStates"/> order; missing ones are 0), as the
    /// creation blob and <see cref="StateMachineData"/> send them (wave 75: a boss's <c>introsequence</c>).</summary>
    public IReadOnlyList<int>? StateValues { get; init; }

    /// <summary>The states the server set (<see cref="WithState"/>), the only ones sent with flag 0x02. Any other goes
    /// with flag 0, for which the StateMachine reader (0x141e3f4a0) takes the type's .ot default: BossBase's
    /// <c>arena_sector_id = 1</c>, <c>am_final_boss_in_fight = 1</c>, <c>bb_visible = 1</c> ... (they were all sent as a
    /// set 0 once any state was set).</summary>
    public IReadOnlySet<int> ServerSet { get; init; } = new HashSet<int>();

    /// <summary>A shared state's value by its .ot name (0 when not set), or null when the type has no such state.</summary>
    public int? State(string name)
    {
        int i = SharedStates?.ToList().IndexOf(name) ?? -1;
        if (i < 0) return null;
        return StateValues is { } v && i < v.Count ? v[i] : 0;
    }

    /// <summary>The object with one shared state set; unchanged when the type has no such state.</summary>
    public MonsterObjectPoe2 WithState(string name, int value)
    {
        int i = SharedStates?.ToList().IndexOf(name) ?? -1;
        if (i < 0) return this;
        var values = new int[SharedStates!.Count];
        for (int k = 0; k < values.Length; k++) values[k] = StateValues is { } v && k < v.Count ? v[k] : 0;
        values[i] = value;
        return this with { StateValues = values, ServerSet = new HashSet<int>(ServerSet) { i } };
    }

    /// <summary>The index of a component in the client's list (the component update 0x2f9 names it): its place among
    /// the type's components, the ones the client does not build (<see cref="NotBuilt"/>) not counted; -1 without it.</summary>
    public int ComponentIndex(string component)
    {
        int index = 0;
        foreach (string c in Components)
        {
            if (c == component) return index;
            if (!NotBuilt.Contains(c)) index++;
        }
        return -1;
    }

    /// <summary>The StateMachine's data as the creation blob writes it (also the update's: PoE1's 0x2ba reader takes the
    /// same layout, Agents/docs/protocol/12-quests.md §6; the checkpoints send it so, wave 38+).</summary>
    public byte[] StateMachineData()
    {
        var w = new BlobWriter();
        WriteStateMachine(w);
        return w.ToArray();
    }

    void WriteStateMachine(BlobWriter w)
    {
        w.U8((byte)(SharedStates?.Count ?? 0)).U8(0);
        for (int k = 0; k < (SharedStates?.Count ?? 0); k++)
        {
            int v = StateValues is { } values && k < values.Count ? values[k] : 0;
            // 0x02 keeps the sent value (ServerObjectPoe2) of a state the server set; 0 leaves the type's default.
            w.CompactI(v).U8((byte)(ServerSet.Contains(k) ? 0x02 : 0));
        }
    }

    public byte[] Blob()
    {
        if (!CanSerialize(Components)) throw new ArgumentException($"unsupported components: {string.Join(", ", Components)}");
        var w = new BlobWriter();
        w.U8(0x02);         // object flags: bit 1, in the wake zone (outside it the object is neither drawn nor updated)
        w.U8(0);            // base data entry count
        foreach (string c in Components)
        {
            switch (c)
            {
                case "Positioned": w.I32(GridX).I32(GridY).F32(Rotation).U16(Team).U8(0).U8(0).U8(0); break;
                // The life bar's maximum: maximum_life, as the player's (Poe2CharacterStats); then the attack's numbers, as
                // the player's main hand's.
                case "Stats":
                    w.Stats([(Poe2CharacterStats.MaximumLife, (int)Life), .. Skills?.FirstOrDefault()?.Stats ?? [], .. ExtraStats])
                        .U32(0).U8(0).U8(0);
                    break;
                case "ObjectMagicProperties": WriteMagicProperties(w); break;
                case "Buffs": w.U16(0); break;
                case "Life":
                    Pool(w, Life); w.Zeros(14);
                    Pool(w, 0); w.Zeros(14);
                    Pool(w, 0);
                    w.Zeros(Poe2Build.LifeExtra).Zeros(3 * 6).Zeros(6).U8(0);
                    break;
                case "Animated": if (Model is null) w.U8(0); else w.U8(1).WStr32(Model); break;
                case "Inventories": w.U8(0).U8(0); break;
                // As the player's: three empty entries, the flags byte, the skill list, 14 bytes (40 with no skills).
                case "Actor": w.Zeros(18).U8(0); ActorSkillsPoe2.WriteList(w, Skills ?? []); w.Zeros(14); break;
                case "Transitionable": w.U8((byte)(TransitionState & 0x7f)); break;
                // 0x141dfa4a0 (as PoE1): u8 shared-state count, u8 shared-timer count, then per shared state a compact
                // value and a u8 (0x02 keeps the sent value), per timer a u32 and a u8. Every state starts at 0.
                case "StateMachine": WriteStateMachine(w); break;
                // BaseEvents, Pathfinding, Monster, Functions, DiesAfterTime: no data (DiesAfterTime as PoE1's, whose
                // reader is a bare ret; a summoned minion has it).
            }
        }
        w.U8(0);            // tasks
        return w.ToArray();
    }

    /// <summary>
    /// ObjectMagicProperties (component reader 0x141dd5850 on build 26744644): the base magic properties at the
    /// component's +0xc8 (0x1423d3830, <see cref="MagicProperties"/> with poe2: true), then a u8 of flags (bit 0 →
    /// +0x2d0; bit 1 → a u16 FlavourText row, not sent). Every monster is identified (bit 3; the name and the explicit
    /// list are read only then): a clear bit draws "Unidentified" under its life bar (0x1403e1960,
    /// <see cref="MagicProperties.WriteObjectPoe2"/>), so a normal monster is 08 00 00 00. Its rarity in bits 0–2, its
    /// affixes in the explicit list (bit 5: u8 n, per mod u16 HASH16, u8, a compact per stat), a rare's name as Words keys
    /// (bit 8: u8 n × u32; resolved by 0x142413e40 in Data/Balance/Words.dat's key index).
    /// </summary>
    public void WriteMagicProperties(BlobWriter w) => MagicProperties.WriteObjectPoe2(w, (byte)Rarity, Mods, NameWords, CustomName);

    private static void Pool(BlobWriter w, uint current) => w.U32(current).U32(0).U16(0).U32(0).U32(0);
}

/// <summary>A monster to create in an area: its MonsterVarieties Id and row, its level and its object, and the variety's
/// and level's combat values when the server has them: its melee <paramref name="Attack"/> and its projectile skill's
/// <paramref name="Ranged"/> attack (wave 45).</summary>
public sealed record Poe2Monster(string VarietyId, ushort Row, byte Level, MonsterObjectPoe2 Object,
    World.Poe2Monsters.Variety? Variety = null, World.Poe2Monsters.LevelStats? LevelStats = null,
    World.Poe2Monsters.Attack? Attack = null, World.Poe2Monsters.Attack? Ranged = null)
{
    public string TypePath => MonsterObjectPoe2.TypePath(VarietyId, Level);

    /// <summary>A magic or rare monster's mods and what they sum to (World.Poe2MonsterRarity); null for a normal one.</summary>
    public World.Poe2MonsterRarity.Rolled? Rolled { get; init; }

    /// <summary>A monster kept back for a boss (wave 75: its adds, the variety a fight hands over to): its type is
    /// registered with the area's on entering, but the object is created only when the boss wakes it
    /// (<see cref="BossContextPoe2.Summon"/>); until then it neither acts nor counts as alive.</summary>
    public bool Dormant { get; init; }

    /// <summary>A dormant monster kept for the stream's viewers (InstanceSessionPoe2.Viewers.cs).</summary>
    public bool ViewerSlot { get; init; }
    public bool ViewerBoss { get; init; }

    /// <summary>It waits hidden until it emerges, or steps its Transitionable when it aggroes (wave 80,
    /// InstanceSessionPoe2.Emerge.cs); null for neither.</summary>
    public World.Poe2MonsterEmerge.Entry? Emerge { get; init; }

    /// <summary>Its skill set and AI hints (wave 96, InstanceSessionPoe2.MonsterSkills.cs); null: the generic AI.</summary>
    public World.MonsterKit? Kit { get; init; }
}
