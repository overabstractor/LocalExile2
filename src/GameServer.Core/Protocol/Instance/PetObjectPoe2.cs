namespace GameServer.Core.Protocol.Instance;

/// <summary>
/// A worn pet (PORTING-POE2.md, wave 94): a 0x2f7 object of its Pet.dat type (e.g. Metadata/Pet/OtterPet/WhiteOtter),
/// owned by the player. Metadata/Pet/Pet.ot gives every pet Positioned, Stats, Pathfinding, Buffs, Life, Animated,
/// Actor, PetAi and Functions (436 of the 490 shop pets have exactly these); some add StateMachine, BaseEvents,
/// InteractionAction (the otters) or Preload. Written as a monster's (<see cref="MonsterObjectPoe2"/>) for the shared
/// components, then:
/// <list type="bullet">
/// <item>PetAi: the component's reader on build 26744644 is <c>0x141ddc120</c> (the PetAi .ot type vtable
/// <c>0x1434e8a80</c>: name getter <c>0x141dcb4c0</c> "PetAi" at +0x70, create +0x98 <c>0x1416efd20</c> jumps to +0xb0):
/// u32 the owner's object id (→ +0x34; non-zero is resolved to the entity, 0x141e80670, and set as the owner,
/// 0x141ddbb80), then a u32 (→ +0x70; its writer 0x141ddc0c0 writes the same pair). Sent: the player's id and 0.</item>
/// <item>StateMachine: the shared states (u8 count, u8 timer count 0, per state a compact value and u8 0x02), as the
/// server objects'.</item>
/// <item>InteractionAction: u8 0, as the server objects'. Functions, BaseEvents, Pathfinding: no data. Preload: not
/// built by the client (no data, no index).</item>
/// </list>
/// Team 0, as the minions' (Pet.ot's team 1 is the monsters' on this server). Not seen live.
/// </summary>
public sealed record PetObjectPoe2(int GridX, int GridY, uint Owner, IReadOnlyList<string> Components, string? Model = null,
    IReadOnlyList<int>? SharedStates = null, float Rotation = 0)
{
    /// <summary>The life of a pet (Pet.ot's base_maximum_life; base_cannot_be_damaged keeps it).</summary>
    public const uint Life = 100;

    /// <summary>
    /// The speed (cells/s) the client walks a pet at, which the server's estimate of it must keep: Positioned's speed
    /// <c>0x141dda660</c> (build 26744644) is the type's Pathfinding base_speed (<c>+0x550</c>, key parser
    /// <c>0x141dd8b50</c>) × (1 + the object's own stat 0xec movement_velocity_+permyriad / 10000) × (1 + stat 0xc39 / 100)
    /// × the scale <c>+0x55c</c> (1). A pet's Stats carry only its maximum life (<see cref="Blob"/>), so it is the base:
    /// Metadata/Pet/Pet.ot's <c>Pathfinding { base_speed = 37 }</c>, which every shop pet inherits. Not the owner's speed:
    /// nothing in PetAi (<c>0x141ddc120</c>, <c>0x141ddbb80</c>) feeds the owner's stats into the pet's speed.
    /// </summary>
    public const double Speed = 37;

    static readonly HashSet<string> Supported =
        ["Positioned", "Stats", "Pathfinding", "Buffs", "Life", "Animated", "Actor", "PetAi", "Functions",
         "StateMachine", "BaseEvents", "InteractionAction", "Preload"];

    /// <summary>Whether <see cref="Blob"/> can write a pet type with these components and shared timers (none).</summary>
    public static bool CanSerialize(IReadOnlyList<string> components, int sharedTimers = 0) =>
        sharedTimers == 0 && components.Count > 0 && components[0] == "Positioned" && components.Contains("PetAi")
        && components.All(Supported.Contains);

    public byte[] Blob()
    {
        if (!CanSerialize(Components)) throw new ArgumentException($"unsupported pet components: {string.Join(", ", Components)}");
        var w = new BlobWriter();
        w.U8(0x02);         // object flags: in the wake zone
        w.U8(0);            // base data entry count
        foreach (string c in Components)
        {
            switch (c)
            {
                case "Positioned": w.I32(GridX).I32(GridY).F32(Rotation).U16(0).U8(0).U8(0).U8(0); break;
                case "Stats": w.Stats([(Poe2CharacterStats.MaximumLife, (int)Life)]).U32(0).U8(0).U8(0); break;
                case "Buffs": w.U16(0); break;
                case "Life":
                    Pool(w, Life); w.Zeros(14);
                    Pool(w, 0); w.Zeros(14);
                    Pool(w, 0);
                    w.Zeros(Poe2Build.LifeExtra).Zeros(3 * 6).Zeros(6).U8(0);
                    break;
                case "Animated": if (Model is null) w.U8(0); else w.U8(1).WStr32(Model); break;
                case "Actor": w.Zeros(18).U8(0); ActorSkillsPoe2.WriteList(w, []); w.Zeros(14); break;
                case "PetAi": w.U32(Owner).U32(0); break;
                case "StateMachine":
                    w.U8((byte)(SharedStates?.Count ?? 0)).U8(0);
                    foreach (int v in SharedStates ?? []) w.CompactI(v).U8(0x02);
                    break;
                case "InteractionAction": w.U8(0); break;
                // Pathfinding, Functions, BaseEvents, Preload: no data.
            }
        }
        w.U8(0);            // tasks
        return w.ToArray();
    }

    private static void Pool(BlobWriter w, uint current) => w.U32(current).U32(0).U16(0).U32(0).U32(0);
}
