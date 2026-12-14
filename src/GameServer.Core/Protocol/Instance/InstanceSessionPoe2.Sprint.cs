using System.Buffers.Binary;

namespace GameServer.Core.Protocol.Instance;

/// <summary>
/// Sprinting (PORTING-POE2.md, wave 43; static work on Steam build 26744644, not yet seen live). Holding the dodge roll's
/// key sprints once the roll reaches its sprint_start event. PoE2 has no sprint skill or message: the server gives the
/// player the invisible buff post_dodge_roll_sprint (BuffDefinitions row 2737), which grants the flag is_sprinting and
/// base_move_speed_+%_from_sprint (Character.ot sprint_movement_speed_+% = 50). The client takes both from the player's
/// Stats: it walks at movement_velocity_+permyriad (key 0xec, 0x141dda660), plays the Sprint animations, and its 0x63
/// carries is_sprinting as its last byte (sender 0x142123030). So the server sends the stats, and its walk estimate goes
/// as much faster. The sprint ends when the key is let go (C→S 0x1ad with the dodge roll's id, or 0x1ac while sprinting),
/// when the player stops, uses another skill or dies.
/// </summary>
public sealed partial class InstanceSessionPoe2
{
    /// <summary>Client stat keys (Stats.datc64 row + 1, build 26744644): is_sprinting (row 22341, read by the 0x63
    /// sender and the Actor), base_move_speed_+%_from_sprint (row 173, the buff's stat).</summary>
    public const uint IsSprintingStat = 0x564b, MoveSpeedFromSprintStat = 0xae;

    /// <summary>The sprint's movement speed increase in percent: Metadata/Characters/Character.ot
    /// sprint_movement_speed_+% = 50 (the buff's base_move_speed_+%_from_sprint).</summary>
    public const int SprintMovementPercent = 50;

    /// <summary>When the sprint starts after the dodge roll's use, in seconds: the roll's sprint_start event
    /// (Metadata/Characters/Timelines/base_dodge_roll/base_dodge_roll.atl, GP_dodge_roll_base_01, time 0.5).</summary>
    public const double SprintStartDelay = 0.5;

    /// <summary>C→S 0x1ad (8 bytes, built by 0x14211f3e0 from the input manager 0x14017f270 when a skill's key is let go):
    /// u8 route, u32 skill id, u8.</summary>
    public const ushort ReleaseSkillId = 0x1ad;
    public const int ReleaseSkillLength = 8;

    /// <summary>Reads a 0x1ad: the skill whose key was let go, else null.</summary>
    public static uint? ReadReleaseSkill(ReadOnlySpan<byte> m) =>
        m.Length >= ReleaseSkillLength && BinaryPrimitives.ReadUInt16BigEndian(m) == ReleaseSkillId
            ? BinaryPrimitives.ReadUInt32BigEndian(m[3..]) : null;

    /// <summary>The sprint tutorial's QuestFlagComplete (Tutorial.datc64 row 98, <see cref="TutorialFlags"/> 99).</summary>
    public const string SprintTutorialFlag = "CompletedSprintTutorial";

    /// <summary>C→S 0x2e6 (4 bytes: u16 id, u16 state): the dodge roll's key, 1 when pressed (just before the roll's
    /// 0x1a5) and 0 when let go (just after its 0x1ac), live 2026-11-30. Build 26744644 sends no 0x1ad for the roll, and
    /// its 0x1ac also follows plain clicks, so without this a tap shorter than the sprint's start left the roll "held":
    /// the next walk started a sprint nothing ended, and the client ran towards the cursor.</summary>
    public const ushort RollKeyId = 0x2e6;

    /// <summary>Reads a 0x2e6: whether the roll's key is down, else null.</summary>
    public static bool? ReadRollKey(ReadOnlySpan<byte> m) =>
        m.Length >= 4 && BinaryPrimitives.ReadUInt16BigEndian(m) == RollKeyId ? BinaryPrimitives.ReadUInt16BigEndian(m[2..]) != 0 : null;

    // When the dodge roll whose key is still held was used (null: let go, or no roll), and whether the player sprints.
    private double? _rollHeldSince;
    private bool _sprinting;

    /// <summary>Whether the player is sprinting (the server sent is_sprinting).</summary>
    public bool Sprinting { get { lock (_lock) return _sprinting; } }

    // What a client message does to the sprint, before the message's own answer: a dodge roll holds the key (a roll while
    // sprinting goes on sprinting); a release, a stop, another skill or death ends it.
    private List<byte[]> SprintInput(ReadOnlySpan<byte> message, double now)
    {
        var sent = new List<byte[]>();
        if (!InWorld) return sent;
        if (InstanceSkillsPoe2.ReadUseSkill(message, out _) is { } use)
        {
            if (use.SkillId == Poe2StartingSkills.DodgeRollId && _playerLife > 0) _rollHeldSince = now;
            else { _rollHeldSince = null; sent.AddRange(EndSprint(now)); }
        }
        else if (ReadReleaseSkill(message) is uint released && released == Poe2StartingSkills.DodgeRollId
                 || ReadRollKey(message) == false)
        {
            _rollHeldSince = null;
            // The option "sprint continues with move input" (C→S 0x2e8, wave 87) keeps a sprint while the player walks.
            if (!SprintKeepsOnRelease) sent.AddRange(EndSprint(now));
        }
        // 0x1ac (a held use let go) also follows a plain click (live 2026-11-29), so it ends a sprint under way but does
        // not take back a roll's hold before the sprint starts.
        else if (_sprinting && message.Length >= 2 && BinaryPrimitives.ReadUInt16BigEndian(message) == ReleaseId)
        {
            _rollHeldSince = null;
            if (!SprintKeepsOnRelease) sent.AddRange(EndSprint(now));
        }
        else if (InstanceMovementPoe2.ReadDirectionMove(message, out _) is { IsStop: true })
        {
            _rollHeldSince = null;
            sent.AddRange(EndSprint(now));
        }
        return sent;
    }

    // The sprint starts at the roll's sprint_start while the key is held and the player walks; it ends at death.
    private IEnumerable<byte[]> SprintTick(double now)
    {
        if (_playerLife <= 0)
        {
            _rollHeldSince = null;
            return EndSprint(now);
        }
        if (_sprinting || _rollHeldSince is not double since || now < since + SprintStartDelay || !Walk.Walking) return [];
        _sprinting = true;
        EndRollForSprint(now);   // the roll's own movement ends at its sprint_start (InstanceSessionPoe2.Dodge.cs)
        Walk.SetSpeed(SprintSpeed(), now);
        // The sprint tutorial is done once the player sprints: the client never sent its 0x23d 0x63 (live 2026-11-30), so
        // without its flag the hint came back on every load and after each sprint.
        return [.. InstanceCombatPoe2.PlayerStatsUpdate(PlayerId, SprintStats(true)),
            .. _questFlags.Contains(SprintTutorialFlag) ? [] : SetQuestFlags([SprintTutorialFlag])];
    }

    private IEnumerable<byte[]> EndSprint(double now)
    {
        if (!_sprinting) return [];
        _sprinting = false;
        Walk.SetSpeed(_walkSpeed, now);
        return [.. InstanceCombatPoe2.PlayerStatsUpdate(PlayerId, SprintStats(false))];
    }

    // The final movement_velocity_+permyriad the player has without the sprint (its stat list's, as last sent).
    private int MovementPermyriad =>
        (_player.Stats ?? []).Where(s => s.Key == Poe2CharacterStats.MovementVelocityPermyriad).Select(s => s.Value).FirstOrDefault();

    // The walk speed while sprinting: the sprint's increase added to the player's own (movement speed increases add up).
    private double SprintSpeed() =>
        _walkSpeed * (10000 + MovementPermyriad + SprintMovementPercent * 100) / Math.Max(1000, 10000 + MovementPermyriad);

    // The player's whole stat list (the update replaces the list, as for the equipment) with the sprint's stats on or off:
    // the final movement_velocity_+permyriad with or without the sprint's increase.
    private IReadOnlyList<(uint Key, int Value)> SprintStats(bool on)
    {
        int permyriad = MovementPermyriad + (on ? SprintMovementPercent * 100 : 0);
        uint[] keys = [IsSprintingStat, MoveSpeedFromSprintStat, Poe2CharacterStats.MovementVelocityPermyriad];
        return
        [
            .. (_player.Stats ?? []).Where(s => !keys.Contains(s.Key)),
            (IsSprintingStat, on ? 1 : 0),
            (MoveSpeedFromSprintStat, on ? SprintMovementPercent : 0),
            (Poe2CharacterStats.MovementVelocityPermyriad, permyriad),
        ];
    }
}
