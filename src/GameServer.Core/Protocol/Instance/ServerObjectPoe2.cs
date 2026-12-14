using System.Text.RegularExpressions;

namespace GameServer.Core.Protocol.Instance;

/// <summary>
/// A PoE2 server object other than an exit or a monster (PORTING-POE2.md, wave 27): an NPC, the waypoint, the stash, a
/// healing well or a townsperson, created with 0x2f7 under its type's path. Its components are the type's .ot chain
/// (data/poe2/server-objects.json, scripts/re/poe2/server_objects.py), written in that order:
/// <list type="bullet">
/// <item>Positioned: the player's 17 bytes (i32 x, i32 y, f32 rotation, u16 team, three u8), and with a fixed height
/// (<see cref="Height"/>) flags0 bit 2 and 8 more bytes (below);</item>
/// <item>Animated: u8 bit 0, then the `WStr32` .ao the room places;</item>
/// <item>InteractionAction: u8 0; MinimapIcon: u8, bit 1 shown (as the exits');</item>
/// <item>NPC: two bytes, u8 1 and u8 0xff (below);</item>
/// <item>Stats: an empty table (7 bytes, as the exits'); Transitionable: u8 state;</item>
/// <item>StateMachine: u8 shared-state count, u8 shared-timer count, per state a compact value and u8 0x02 (the client
/// keeps the server's value: the states follow the player's quest flags, <see cref="ForFlags"/>), per define_shared_timer
/// a u32 0 and a u8 0 (reader 0x141e3ee40, as <see cref="StateMachineData"/>; the client throws unless both counts are
/// the type's: the Tree of Souls' summoned Una has one, stabthetree);</item>
/// <item>BaseEvents, Pathfinding, Functions: no data. Preload: the client builds none (PORTING-POE2.md wave 75: its .ot
/// type vtables have <c>ret 0</c> as the component builder), so no bytes and no component index. HideoutDoodad: no data outside a hideout (PoE1's reader reads
/// its u32 + u8 + u8 only for hideout objects).</item>
/// <item>ControlZone: no data, written for checkpoints only (<see cref="ControlZoneTypes"/>). Its .ot section is empty
/// (CheckpointBase.ot: <c>ControlZone { }</c>); PoE1's reader is a bare ret (Agents/docs/re/components.md); in build
/// 26744644 the .ot type's vtable `0x1433b7bc8` (name getter `0x1416f4a40` → "ControlZone") builds the component
/// with slot 19 `0x141702c90`, whose vtable `0x1433cea10` has `ret 0` (`0x14010c9b0`) in every slot from 12 to 23,
/// the creation and update readers included. Not yet seen live.</item>
/// </list>
/// Then the tasks byte. The flags byte 0x02 puts the object in the wake zone (wave 20).
/// <para>NPC's second byte is the component's <c>+0x21</c>, which the NPC type data's <c>marker_enabled</c> (default 1)
/// seeds (component builder <c>0x141da3930</c>, key parser <c>0x141da3a80</c>); the reader <c>0x141da3f80</c> (slot 22 of
/// the component vtable <c>0x1434df430</c>) passes a different value to the component's vtable <c>+0xd0</c>. The 0xff the
/// NPCs have been sent since wave 27 (PoE1's reading, "no component must be alive") is a non-zero marker value, live
/// with every NPC; the type's own value would be 1. The "component that must be alive" is the type data's <c>+0x21</c>:
/// the index of the type's Life component (<c>0x141da3a20</c>), not sent.</para>
/// <para>A monster-shaped NPC (<see cref="Monster"/>: Lachlann in the Cemetery, Delwyn in the Hunting Grounds) is created
/// as the monsters are, under <c>"&lt;MonsterVarieties Id&gt;@&lt;level&gt;"</c> (<see cref="CreationPath"/>; S→C 0x21
/// registers it), with the monster components' layouts (<see cref="MonsterObjectPoe2"/>) and the NPC's.</para>
/// </summary>
public sealed record ServerObjectPoe2(string TypePath, int GridX, int GridY, IReadOnlyList<string> Components, float Rotation = 0,
    string? Model = null, IReadOnlyList<int>? SharedStates = null, byte TransitionState = 1)
{
    static readonly HashSet<string> Supported =
        ["Positioned", "BaseEvents", "Animated", "InteractionAction", "NPC", "MinimapIcon", "Stats", "Pathfinding",
         "Transitionable", "StateMachine", "Functions", "HideoutDoodad", "Preload"];

    /// <summary>
    /// The components a monster-shaped NPC adds to <see cref="Supported"/>: the monster's (written as
    /// <see cref="MonsterObjectPoe2.Blob"/> writes them) and three without creation data, each checked on build 26744644
    /// by its component vtable's slot 22, the creation reader (ObjectMagicProperties' <c>0x1434e7bb8</c> has its reader
    /// <c>0x141dd5850</c> there, MinimapIcon's <c>0x1434e0440</c> its <c>0x141d9e920</c>):
    /// <list type="bullet">
    /// <item>SectorEvents: built by its type data's slot 1 (<c>0x141df8770</c>, a 0x28-byte component, vtable
    /// <c>0x1434e8610</c>), whose slot 22 is <c>ret 0</c> (<c>0x14010c9b0</c>): it takes a component index and no
    /// bytes.</item>
    /// <item>ControlZone: no data (wave 27; its component vtable <c>0x1434e6f80</c> has <c>ret 0</c> at slot 22 too).</item>
    /// <item>Preload: the client builds none (wave 75): no bytes, no index (<see cref="ComponentIndex"/>).</item>
    /// </list>
    /// </summary>
    static readonly HashSet<string> MonsterSupported =
        ["Positioned", "Stats", "ObjectMagicProperties", "BaseEvents", "Pathfinding", "Buffs", "Life", "Animated", "Inventories",
         "Actor", "Monster", "Functions", "Transitionable", "StateMachine", "NPC", "MinimapIcon", "InteractionAction",
         "ControlZone", "SectorEvents", "Preload"];

    /// <summary>Components the client does not build (MonsterObjectPoe2's NotBuilt): no bytes, no index.</summary>
    static readonly HashSet<string> NotBuilt = ["Preload"];

    /// <summary>
    /// The room line's fixed height (world z, negative is up; the .arm line's "has fixed height" field, RoomDoodad
    /// FixedHeight), or null to stand on the terrain. The Grelwood's Hooded One in the Tree of Souls is the line
    /// <c>73 56 … 0 1 1 -192 1 "…/hoodedmentor.ao" "…/HoodedMentorOldForestInTree"</c> of
    /// <c>1_4/Rooms/tree_of_souls.arm</c>: bound 192 units up the trunk, where his idle_tree_01 pose belongs; without
    /// it he stood on the ground by the waypoint (live 2026-12-01).
    /// <para>Positioned's creation reader on build 26744644 (<c>0x141de6120</c>): x (+0x444), y (+0x448), rotation
    /// (+0x44c), u16 (+0x1e0), three flag bytes; then flags0 bit 5's three i32, flags1 bit 2's four i32, and flags0
    /// bit 2's i32 (+0x440) and f32 (+0x48c). <c>0x141df2d40</c> takes +0x48c as the object's z when +0x440 is not
    /// 0x7fffffff (the constructor's "none"). The i32 is −z / 7.8125 and the f32 z, the live server's convention for a
    /// fixed height (Agents/docs/protocol/17-npcs.md "Height", PoE1's town NPCs on their piers).</para>
    /// </summary>
    public float? Height { get; init; }

    /// <summary>The parts (shared states by name, or <see cref="World.Poe2QuestTriggers.Transition"/>) whose quest flag
    /// change is sent to the object in place (S→C 0x2f9 to its StateMachine and Transitionable) instead of creating it
    /// again, so the client plays its on_transition / on_state_* events
    /// (<see cref="World.Poe2QuestTriggers.PlayedInPlace"/>: the Tree of Souls' release).</summary>
    public IReadOnlyList<string> InPlaceParts { get; init; } = [];

    /// <summary>The flags of the object's own dialogue options whose script sends the NPC's change in place
    /// (<see cref="World.Poe2QuestTriggers.DirtyScript"/>: DirtyStateMachine() / DirtyTransition()).</summary>
    public IReadOnlySet<string> DirtyFlags { get; init; } = new HashSet<string>();

    /// <summary>Whether the change from this object to <paramref name="after"/>, made by the flags
    /// <paramref name="added"/>, is sent in place: one of the flags is a <see cref="DirtyFlags"/> one, or a changed
    /// part is one of <see cref="InPlaceParts"/>.</summary>
    public bool UpdatesInPlace(ServerObjectPoe2 after, IEnumerable<string> added)
    {
        if (added.Any(DirtyFlags.Contains)) return true;
        if (InPlaceParts.Count == 0) return false;
        if (after.TransitionState != TransitionState && InPlaceParts.Contains(World.Poe2QuestTriggers.Transition)) return true;
        for (int i = 0; i < StateDefaults.Count; i++)
            if (InPlaceParts.Contains(StateDefaults[i].Name) && after.State(StateDefaults[i].Name) != State(StateDefaults[i].Name)) return true;
        return false;
    }

    /// <summary>The monster part of a monster-shaped NPC, or null for any other object.</summary>
    public NpcMonsterPoe2? Monster { get; init; }

    /// <summary>The path whose hash the 0x2f7 names: the type's own, or for a monster-shaped NPC its type registered by
    /// S→C 0x21 (<see cref="MonsterObjectPoe2.TypePath"/>; the NPCs Id and the MonsterVarieties Id of these NPCs are the
    /// same string: <c>Metadata/Monsters/NPC/BitterGuy</c> is NPCs row 299 and MonsterVarieties row 198).</summary>
    public string CreationPath => Monster is { } m ? MonsterObjectPoe2.TypePath(TypePath, m.Level) : TypePath;

    /// <summary>Whether <see cref="Blob"/> can write a monster-shaped NPC with these components: the monster's base list
    /// first (as <see cref="MonsterObjectPoe2.CanSerialize"/> wants it), the rest from <see cref="MonsterSupported"/>.</summary>
    public static bool CanSerializeMonster(IReadOnlyList<string> components) =>
        components.Count >= MonsterObjectPoe2.BaseComponents.Length &&
        components.Take(MonsterObjectPoe2.BaseComponents.Length).SequenceEqual(MonsterObjectPoe2.BaseComponents) &&
        components.All(MonsterSupported.Contains);

    /// <summary>The checkpoint type (CheckpointBase.ot), which the level places 5 times in Clearfell and 6 in the Grelwood.</summary>
    public const string CheckpointPath = "Metadata/MiscellaneousObjects/Checkpoint";

    /// <summary>The types whose ControlZone is written (no data): the checkpoints (seen live in Clearfell) and RenlyIntro,
    /// the blacksmith the camp shows first (left out, the camp had no blacksmith for "talk to the blacksmith", live
    /// 2026-11-29).</summary>
    public const string RenlyIntroPath = "Metadata/NPC/Four_Act1/RenlyIntro";

    public static readonly IReadOnlySet<string> ControlZoneTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        CheckpointPath, RenlyIntroPath,
        // Wave 102's quest objects (Game_POE2_QUEST_OBJECTS=1): the Red Vale's obelisks and the Grim Tangle's summon point.
        World.Poe2QuestObjects.Obelisk, World.Poe2QuestObjects.SummonAllyGrimTangle,
    };

    /// <summary>Whether <see cref="Blob"/> can write a type with these components (ControlZone not included).</summary>
    public static bool CanSerialize(IReadOnlyList<string> components) => components.Count > 0 &&
        components[0] == "Positioned" && components.All(Supported.Contains);

    /// <summary>Whether <see cref="Blob"/> can write this type: <see cref="CanSerialize(IReadOnlyList{string})"/>, and a
    /// ControlZone for the <see cref="ControlZoneTypes"/>.</summary>
    public static bool CanSerialize(string typePath, IReadOnlyList<string> components) => components.Count > 0 &&
        components[0] == "Positioned" && components.All(c => Supported.Contains(c) || c == "ControlZone"
            && (ControlZoneTypes.Contains(typePath) || LaterControlZoneTypes.ContainsKey(typePath)));

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> LaterControlZoneTypes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Lets a later-act type's ControlZone be written (wave 99, Poe2ServerObjects.WithLater, only with
    /// Game_POE2_LATER_ACTS=1): its .ot merge lists it, and it carries no data.</summary>
    public static void AllowControlZone(string typePath) => LaterControlZoneTypes[typePath] = 0;

    /// <summary>Whether the type talks (has the NPC component).</summary>
    public bool IsNpc => Components.Contains("NPC");

    /// <summary>Whether the type is a waypoint (opens the World panel).</summary>
    // Waypoint.ot and its variants (the Grelwood's Waypoint_LongActivationRadius: missed by the exact name, it was never
    // activated nor saved, live 2026-11-29).
    public bool IsWaypoint => TypePath[(TypePath.LastIndexOf('/') + 1)..] is var name
        && (name == "Waypoint" || name.StartsWith("Waypoint_", StringComparison.Ordinal));

    /// <summary>The personal stash's type (Stash.ot).</summary>
    public const string StashPath = "Metadata/MiscellaneousObjects/Stash";

    /// <summary>Whether the type is the personal stash (<see cref="StashPath"/>): a click opens the stash panel.</summary>
    public bool IsStash => string.Equals(TypePath, StashPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>The guild stash's type (GuildStash.ot), placed in the camp beside the stash (wave 60).</summary>
    public const string GuildStashPath = "Metadata/MiscellaneousObjects/GuildStash";

    /// <summary>Whether the type is the guild stash: with guilds on, a click opens the guild stash panel.</summary>
    public bool IsGuildStash => string.Equals(TypePath, GuildStashPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>The healing well's type (HealingWell.ot: Positioned, BaseEvents server_only, InteractionAction, Animated,
    /// MinimapIcon "HealingWell", StateMachine; the camp has one at (349, 237)).</summary>
    public const string HealingWellPath = "Metadata/MiscellaneousObjects/HealingWell";

    /// <summary>Whether the type is a healing well (<see cref="HealingWellPath"/>): a click walks up and uses it.</summary>
    public bool IsHealingWell => string.Equals(TypePath, HealingWellPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the type is a checkpoint (<see cref="CheckpointPath"/>).</summary>
    public bool IsCheckpoint => string.Equals(TypePath, CheckpointPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>The index of a component in the object's component list (the .ot order the blob is written in), the
    /// index a component update (S→C 0x2f9) names, the ones the client does not build (Preload) not counted; -1 without
    /// it.</summary>
    public int ComponentIndex(string component)
    {
        if (NotBuilt.Contains(component)) return -1;
        int index = 0;
        foreach (string c in Components)
        {
            if (c == component) return index;
            if (!NotBuilt.Contains(c)) index++;
        }
        return -1;
    }

    /// <summary>The object with one shared state set (by its .ot name); unchanged without that state.</summary>
    public ServerObjectPoe2 WithState(string name, int value)
    {
        int i = StateDefaults.ToList().FindIndex(s => s.Name == name);
        if (i < 0 || SharedStates is null || i >= SharedStates.Count) return this;
        var values = SharedStates.ToArray();
        values[i] = value;
        return this with { SharedStates = values };
    }

    /// <summary>A shared state's value by its .ot name, or null.</summary>
    public int? State(string name)
    {
        int i = StateDefaults.ToList().FindIndex(s => s.Name == name);
        return i >= 0 && SharedStates is not null && i < SharedStates.Count ? SharedStates[i] : null;
    }

    /// <summary>The StateMachine's data, as in the creation blob: u8 state count, u8 timer count 0, per state a compact
    /// value and u8 0x02. PoE1's update reader (0x2ba, Agents/docs/protocol/12-quests.md §6) reads the same layout; a
    /// changed value runs the state's on_state_* events.</summary>
    public byte[] StateMachineData()
    {
        var w = new BlobWriter();
        WriteStateMachine(w);
        return w.ToArray();
    }

    void WriteStateMachine(BlobWriter w)
    {
        w.U8((byte)(SharedStates?.Count ?? 0)).U8((byte)SharedTimers);
        foreach (int v in SharedStates ?? []) w.CompactI(v).U8(0x02);
        for (int i = 0; i < SharedTimers; i++) w.U32(0).U8(0);
    }

    /// <summary>The type's define_shared_timer count (quest-objects.json "sharedTimers").</summary>
    public int SharedTimers { get; init; }

    /// <summary>The quest flag that brings the object, or null (always there): an ally the server summons (the Tree of
    /// Souls' Una, UnaSummonAllySummoned) is not created for a character without it, and is created when the flag is set
    /// (<see cref="World.Poe2QuestObjects.AppearFlags"/>).</summary>
    public string? AppearFlag { get; init; }

    /// <summary>Whether the object exists for a character with these flags: its <see cref="AppearFlag"/> (if any) is set,
    /// none of its <see cref="GoneFlags"/> is, and it is not waiting for a summon point's click
    /// (<see cref="AwaitsSummon"/>).</summary>
    public bool Present(IReadOnlySet<string> questFlags) =>
        !AwaitsSummon && (AppearFlag is null || questFlags.Contains(AppearFlag)) && !GoneFlags.Any(questFlags.Contains);

    /// <summary>The flags after which the object is no longer created (Finn in the Hunting Grounds once he has said his
    /// piece and left: the finish flags of his two options, whose SetStateTo(depart, 1) sends him through his portal;
    /// <see cref="World.Poe2QuestObjects.GoneFlags"/>).</summary>
    public IReadOnlyList<string> GoneFlags { get; init; } = [];

    /// <summary>An ally a summon point brings (<see cref="World.Poe2QuestObjects.Summons"/>: Finn at the "Summon Finn"
    /// points) that has not been summoned yet in this instance: not created until the point's click.</summary>
    public bool AwaitsSummon { get; init; }

    /// <summary>The StateMachine's shared states with their .ot defaults, in .ot order.</summary>
    public IReadOnlyList<(string Name, int Default)> StateDefaults { get; init; } = [];

    /// <summary>The type's per_player_quest_flag_state_&lt;state&gt;_&lt;value&gt; rules, in .ot order: the state takes the
    /// value when the player has the flag.</summary>
    public IReadOnlyList<(string State, int Value, string Flag)> StateRules { get; init; } = [];

    /// <summary>The NPC's dialogue options by index (what C→S 0xa1 sends).</summary>
    public IReadOnlyDictionary<int, NpcTalk> Talks { get; init; } = new Dictionary<int, NpcTalk>();

    /// <summary>The NPC's NPCs.datc64 row (Una 283), or null: the sale (0xd9) names it, and the client opens the vendor's
    /// sell panel only for an NPC row it knows (without one it showed the disenchant panel, live 2026-11-29).</summary>
    public int? NpcRow { get; init; }

    /// <summary>The object with its shared states for a player with these quest flags: each state a rule names starts
    /// from its default, then every rule whose flag the player has, in .ot order (a later rule wins). A state no rule
    /// names keeps the value the server gave it (a summon point's activated 1 after its click, an option's
    /// SetStateTo): only quest flag rules move states here.</summary>
    public ServerObjectPoe2 ForFlags(IReadOnlySet<string> questFlags)
    {
        var values = StateDefaults.Select((s, i) =>
            SharedStates is not null && i < SharedStates.Count && !StateRules.Any(r => r.State == s.Name) ? SharedStates[i] : s.Default).ToArray();
        foreach (var (state, value, flag) in StateRules)
        {
            int i = StateDefaults.ToList().FindIndex(s => s.Name == state);
            if (i >= 0 && questFlags.Contains(flag)) values[i] = value;
        }
        return TransitionFlag is { } transition
            ? this with { SharedStates = values, TransitionState = (byte)(questFlags.Contains(transition) ? 2 : 1) }
            : this with { SharedStates = values };
    }

    /// <summary>The quest flag that creates the object transitioned (Transitionable 2; without it 1), or null to keep
    /// <see cref="TransitionState"/> (Poe2QuestTriggers.TransitionFlags: Renly at the forge with Met-Renly; wave 97).</summary>
    public string? TransitionFlag { get; init; }

    /// <summary>Positioned's quest-flag blocking (<see cref="World.Poe2QuestBlocking"/>: the Grim Tangle's roots, the
    /// Cemetery's memorial gate blockers and arena exit door), or null.</summary>
    public World.Poe2QuestBlocking.Keys? Blocking { get; init; }

    /// <summary>Whether quest flags can change the object (a state rule or a transition flag).</summary>
    public bool FollowsQuestFlags => StateRules.Count > 0 || TransitionFlag is not null;

    public byte[] Blob()
    {
        if (Monster is null ? !CanSerialize(TypePath, Components) : !CanSerializeMonster(Components))
            throw new ArgumentException($"unsupported components: {string.Join(", ", Components)}");
        var w = new BlobWriter();
        w.U8(0x02);         // object flags: in the wake zone
        w.U8(0);            // base data entry count
        foreach (string c in Components)
        {
            if (Monster is { } m && WriteMonsterPart(w, c, m.Life)) continue;
            switch (c)
            {
                // Team 0, the player's: NPCMonsterBase.ot and TormentNPC.ot set team = 1, Character.ot's team, where
                // Monster.ot has 0 (the Gateway sends the player 0 and the monsters 1).
                case "Positioned":
                    w.I32(GridX).I32(GridY).F32(Rotation).U16(0).U8((byte)(Height is null ? 0 : 0x04)).U8(0).U8(0);
                    if (Height is float z) w.I32((int)MathF.Round(-z / 7.8125f)).F32(z);
                    break;
                case "Animated": if (Model is null) w.U8(0); else w.U8(1).WStr32(Model); break;
                case "InteractionAction": w.U8(0); break;
                case "NPC": w.U8(1).U8(0xff); break;
                case "MinimapIcon": w.U8(0x02); break;
                case "Stats": w.Stats(null).U32(0).U8(0).U8(0); break;
                case "Transitionable": w.U8((byte)(TransitionState & 0x7f)); break;
                case "StateMachine": WriteStateMachine(w); break;
                // BaseEvents, Pathfinding, Functions, ControlZone, SectorEvents, HideoutDoodad (outside a hideout): no
                // data; Preload: not built.
            }
        }
        w.U8(0);            // tasks
        return w.ToArray();
    }

    /// <summary>A monster component of a monster-shaped NPC, in <see cref="MonsterObjectPoe2.Blob"/>'s layout for a
    /// normal monster without skills; false for the components the NPC writes as any server object does.</summary>
    static bool WriteMonsterPart(BlobWriter w, string component, uint life)
    {
        switch (component)
        {
            // The life bar's maximum, as a monster's.
            case "Stats": w.Stats([(Poe2CharacterStats.MaximumLife, (int)life)]).U32(0).U8(0).U8(0); return true;
            case "ObjectMagicProperties": MagicProperties.WriteObjectPoe2(w); return true;   // normal, identified
            case "Buffs": w.U16(0); return true;
            case "Life":
                Pool(w, life); w.Zeros(14);
                Pool(w, 0); w.Zeros(14);
                Pool(w, 0);
                w.Zeros(Poe2Build.LifeExtra).Zeros(3 * 6).Zeros(6).U8(0);
                return true;
            case "Inventories": w.U8(0).U8(0); return true;
            case "Actor": w.Zeros(18).U8(0); ActorSkillsPoe2.WriteList(w, []); w.Zeros(14); return true;
            case "Monster": return true;
            default: return false;
        }
    }

    private static void Pool(BlobWriter w, uint current) => w.U32(current).U32(0).U16(0).U32(0).U32(0);
}

/// <summary>
/// The monster part of a monster-shaped NPC (<see cref="ServerObjectPoe2.Monster"/>): its MonsterVarieties row and the
/// level its type is registered at (S→C 0x21, <c>"&lt;Id&gt;@&lt;level&gt;"</c>), and its life (the level's
/// DefaultMonsterStats life × the variety's LifeMultiplier, as <see cref="World.Poe2Monsters.Life"/>). The NPC types set
/// <c>set_cannot_die</c> (NPCMonsterBase.ot, TormentNPC.ot); the NPC type data names the Life component as the one that
/// must be alive to talk (<c>0x141da3a20</c>), so the life is sent full.
/// </summary>
public sealed record NpcMonsterPoe2(ushort Row, byte Level, uint Life);

/// <summary>
/// An NPC's dialogue option, an NPCTalk row (data/poe2/server-objects.json "talk"; PORTING-POE2.md, wave 27). The
/// client offers it when the player has all of <paramref name="Requires"/> and none of <paramref name="Excludes"/>
/// (NPCTalk's columns _3 and _4, PoE1's QuestFlag1 and QuestFlag2), and sends its <paramref name="Index"/> (C→S 0xa1).
/// </summary>
/// <param name="Category">The NPCTalkCategory Id: Gossip, Quests, QuestReward, BuyItems, SellItems, Music ...</param>
/// <param name="Start">The flags set when the option is picked (QuestFlags1, PoE1's QuestFlag4).</param>
/// <param name="Finish">The flag set once its talk has been heard (Continue; QuestFlag2, PoE1's QuestFlag5), or null.</param>
/// <param name="Script">The row's Script: <c>SetQuestFlag(...)</c> sets a flag (its delay is ignored),
/// <c>triggerer.FinishNPCChat()</c> ends the dialogue: at once, or after the talk when it is voiced
/// (<see cref="TalksBeforeFinishing"/>).</param>
/// <param name="Offer">A QuestReward option's QuestRewardOffers Id (NPCTalk QuestRewardOffersKey: Una's "UnaLute", the
/// Book of Specialisation; wave 50), or null.</param>
/// <param name="Sets">The other flags the option sets (NPCTalk column _5 beyond the start and finish columns): Finn in the
/// Hunting Grounds' "Ominous Altars" (row 208) gives the quest, CanopyQuestReceived; a story glyph its Read* flag.</param>
/// <param name="Voiced">The row has NPCTextAudio: its talk plays in the window.</param>
public sealed record NpcTalk(int Index, string Category, string[]? Requires = null, string[]? Excludes = null,
    string[]? Start = null, string? Finish = null, string? Script = null, string? Offer = null, string[]? Sets = null,
    bool Voiced = false)
{
    /// <summary>The flags set once the talk has been heard: the finish flag and <see cref="Sets"/>. A QuestReward
    /// option's _5 extras (A Crown of Stone Reward's EyeOfTheTitanUsed: the item handed in) are left to the reward
    /// paths, which hand items over themselves.</summary>
    public IReadOnlyList<string> FinishFlags =>
        [.. new[] { Finish }.OfType<string>().Concat(Category == "QuestReward" ? [] : Sets ?? []).Where(f => f != NeverSet).Distinct()];

    /// <summary>Whether the option's talk plays before its FinishNPCChat() ends the chat: a voiced Quests or Gossip row
    /// (64 NPCTalk rows have both NPCTextAudio and FinishNPCChat: Finn's "Ominous Altars" 208/209 with
    /// NPCTextAudio 7638/7639, Una's "Gather the Runes" 152). Ended at the choice, their lines were never heard. Music
    /// (the songs, live with the chat ended at once: the client's Script2 plays them) keeps that.</summary>
    public bool TalksBeforeFinishing => FinishesChat && Voiced && Category is "Quests" or "Gossip";

    /// <summary>Whether the client offers the option to a player with these flags.</summary>
    public bool Available(IReadOnlySet<string> questFlags) =>
        (Requires ?? []).All(questFlags.Contains) && !(Excludes ?? []).Any(questFlags.Contains);

    /// <summary>The flags the Script sets with SetQuestFlag(flag).</summary>
    public IReadOnlyList<string> ScriptFlags =>
        [.. Regex.Matches(Script ?? "", @"SetQuestFlag\(\s*([\w\-]+)\s*\)").Select(m => m.Groups[1].Value)];

    /// <summary>The shared states the Script sets on the NPC itself, in order: <c>SetStateTo( state, value )</c> with no
    /// object or with <c>this.</c> (Finn in the Hunting Grounds: <c>SetStateTo(depart, 1)</c>, whose client
    /// <c>on_state_depart_1</c> plays his FinnWildLeavingHuntingGrounds line and leaves through his portal). Calls on
    /// other objects (<c>globals.x.SetStateTo</c>, inside <c>.Do({ … })</c>) are not the NPC's.</summary>
    public IReadOnlyList<(string State, int Value)> OwnStates =>
        [.. Regex.Matches(Regex.Replace(Script ?? "", @"\.Do\(\s*\{[^}]*\}\s*\)", ""),
                @"(?<prefix>[\w.]*)SetStateTo\(\s*(?<state>\w+)\s*,\s*(?<value>-?\d+)\s*\)")
            .Where(m => m.Groups["prefix"].Value is "" or "this.")
            .Select(m => (m.Groups["state"].Value, int.Parse(m.Groups["value"].Value)))];

    /// <summary>Whether the Script ends the dialogue at once (triggerer.FinishNPCChat()).</summary>
    public bool FinishesChat => (Script ?? "").Contains("FinishNPCChat(", StringComparison.Ordinal);

    /// <summary>Every flag picking the option sets: <see cref="Start"/> and the Script's. NEVER_SET is the table's "no
    /// flag" (the story glyphs' QuestFlags1, as in the finish column) and is never set: options that require it stay
    /// hidden.</summary>
    public IEnumerable<string> StartFlags => (Start ?? []).Concat(ScriptFlags).Where(f => f != NeverSet);

    /// <summary>QuestFlags' sentinel row for "no flag".</summary>
    public const string NeverSet = "NEVER_SET";

    /// <summary>Whether the Script identifies the player's items (<c>triggerer.IdentifyItems()</c>: the Hooded One's
    /// "Identify Items", NPCTalkCategory IdentifyItems).</summary>
    public bool IdentifiesItems => (Script ?? "").Contains("IdentifyItems(", StringComparison.Ordinal);
}
