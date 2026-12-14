namespace GameServer.Core.Protocol.Instance;

/// <summary>
/// The dodge roll (PORTING-POE2.md, "Dodge roll"; static RE of Steam build 26744644). In lockstep the client starts no
/// action by itself: the roll plays only from the server's S→C 0x1c8 for the roll's skill (Actor handler 0x142159130 →
/// StartAction 0x141e4d4d0), so the server answers the roll's 0x1a5 with it: the player's cell as the from-cell, the
/// cell the client aimed at (its use's cell, relative to the player) as the target.
/// <list type="bullet">
/// <item>The roll's action (DodgeRoll, vtable 0x14343d450, OnStartAction 0x141ab5b40) takes its length from
/// dodge_roll_travel_distance × √(1 + movement_velocity_+permyriad / 10000) (0x141ab6890, the action's stats through
/// 0x141980e30: the skill record's stats over the player's). Without a travel distance the movement controller logs
/// "Trying to do pathfinding action movement with base travel distance &lt;= 0" and does not move (0x141b9abc4), so the
/// skill record now carries it (<see cref="Poe2StartingSkills"/>).</item>
/// <item>The direction (0x141b9a610): the Actor's direction walk (+0x400/+0x404, the 0x64 echo's) when there is one,
/// else from the player's cell towards the 0x1c8's target cell (action +0x150). The end cell (0x141b9ba60) is the
/// from-cell plus max(distance, 10) cells that way, then the pathfinder's last node (0x141edeb10).</item>
/// <item>The speed (0x141b9bfe0): the distance left over the clip's time left; every roll clip (dodge_*_01,
/// BaseDodgeRoll OneRig.amd) is 1000 ms with 500 units (46 cells) of root motion.</item>
/// <item>Re-aims (0x1a8 while Space is held) change nothing: the action's vtable +0x128 is the no-op 0x14010c9b0.</item>
/// <item>A direction move never cancels it (0x141e5e388) and a Move is refused while it plays (0x141e4d5e7).</item>
/// </list>
/// The walk estimate follows the roll in a straight line and holds the stored direction until its end, so the next
/// action's from-cell and the next 0x64 echo are where the client is.
/// </summary>
public sealed partial class InstanceSessionPoe2
{
    /// <summary>Stats keys (Stats.datc64 row + 1): dodge_roll_base_travel_distance (row 17788) and
    /// dodge_roll_travel_distance (row 22521), which the client's stat calculator sums from the base, the
    /// "if (not) dodge rolled recently" parts and the "while surrounded" part (0x1423c0870).</summary>
    public const uint DodgeRollBaseTravelDistanceStat = 0x444b, DodgeRollTravelDistanceStat = 0x56ff;

    /// <summary>The roll's base travel distance in grid cells: GrantedEffectStatSets 1634 DodgeRollPlayer, ConstantStats
    /// dodge_roll_base_travel_distance = 46 (the clips' 500 units of root motion).</summary>
    public const int DodgeRollBaseTravelDistance = 46;

    /// <summary>The shortest roll in cells (0x141b9ba60 takes max(distance, 10.0)).</summary>
    public const double DodgeRollMinimumDistance = 10;

    /// <summary>How long the roll moves, in seconds: the clip's length (every dodge_*_01 clip is 1000 ms; GrantedEffects
    /// 25 has action_attack_or_cast_time_uses_animation_length).</summary>
    public const double DodgeRollSeconds = 1.0;

    /// <summary>How long a roll's 0x1c8 may wait in the Actor's queued slot (+0x248) behind the action in progress before
    /// the client drops it: the roll's action_allowed_queue_time_override_ms = 100 (DodgeRollPlayer ConstantStats; read
    /// at 0x141e4efc5).</summary>
    public const double DodgeRollQueueSeconds = 0.1;

    /// <summary>The roll's stats in its skill record: its base and final travel distance.</summary>
    public static IReadOnlyList<(uint Key, int Value)> DodgeRollRecordStats { get; } =
        [(DodgeRollBaseTravelDistanceStat, DodgeRollBaseTravelDistance), (DodgeRollTravelDistanceStat, DodgeRollBaseTravelDistance)];

    // The roll in progress: from From (at Start) to To (at End), in a straight line.
    private sealed record DodgeRollMove((int X, int Y) From, (int X, int Y) To, double Start, double End);

    private DodgeRollMove? _roll;

    // A roll pressed in the last 100 ms of the roll in progress: it starts where and when that one ends.
    private DodgeRollMove? _nextRoll;

    /// <summary>Whether the player is rolling at <paramref name="now"/>.</summary>
    public bool Rolling(double now) { lock (_lock) return _roll is { } r && now < r.End; }

    /// <summary>Where the roll in progress ends, null when none.</summary>
    public (int X, int Y)? RollEnd { get { lock (_lock) return _roll?.To; } }

    // The client's distance (0x141ab6890): the travel distance × √(1 + movement_velocity_+permyriad / 10000), cut to an
    // int (cvttss2si), with the sprint's increase when the server sent it; at least 10 cells (0x141b9ba60).
    private double RollDistance()
    {
        int permyriad = MovementPermyriad + (_sprinting ? SprintMovementPercent * 100 : 0);
        int distance = (int)(float)(DodgeRollBaseTravelDistance * Math.Sqrt(Math.Max(0, 1 + permyriad / 10000.0)));
        return Math.Max(distance, DodgeRollMinimumDistance);
    }

    // The roll's 0x1a5 (no target object; the cell is relative to the player): its 0x1c8, and the walk estimate follows
    // the roll. Null for any other use.
    private IReadOnlyList<byte[]>? UseDodgeRoll(UseSkillPoe2 use, double now)
    {
        if (use.SkillId != Poe2StartingSkills.DodgeRollId || use.TargetId is not null) return null;
        if (_player.Skills?.Any(s => s.Id == use.SkillId) != true) return null;
        double start = now;
        (int X, int Y) from;
        if (_roll is { } rolling && now < rolling.End)
        {
            // A roll pressed during a roll waits in the queued slot and is dropped after 100 ms: only one pressed in the
            // last 100 ms of the roll plays, from where the first one ends.
            if (now < rolling.End - DodgeRollQueueSeconds || _nextRoll is not null) return [];
            (start, from) = (rolling.End, rolling.To);
        }
        else from = Walk.Cell(now);
        // The roll replaces the action in progress (a new 0x1c8 restarts the Actor's action, StartAction 0x141e4d4d0).
        CancelAttack(now);
        _approach = null;
        _attackFreeAt = Math.Min(_attackFreeAt, now);
        (int X, int Y) target = (from.X + use.X, from.Y + use.Y);
        // The direction: the direction walk when the player walks one, else towards the aimed cell, else the facing.
        var walk = Walk.Direction;
        (double X, double Y) way = Walk.Walking ? walk
            : (use.X, use.Y) != (0, 0) ? (use.X, use.Y)
            : _actionFacing;
        double length = Math.Sqrt(way.X * way.X + way.Y * way.Y);
        var to = from;
        if (length > 0)
        {
            double distance = RollDistance();
            to = RollReach(from, (way.X / length, way.Y / length), distance);
            _actionFacing = ((int)Math.Round(way.X / length * 100), (int)Math.Round(way.Y / length * 100));
        }
        var roll = new DodgeRollMove(from, to, start, start + DodgeRollSeconds);
        if (start > now) _nextRoll = roll;
        else
        {
            _roll = roll;
            Walk.SetCell(from.X, from.Y, now);
        }
        Walk.PauseUntil(roll.End);
        return [InstanceSkillsPoe2.ActionStarted(PlayerId, from.X, from.Y, target.X, target.Y, use.SkillId, use.Flags)];
    }

    // The end of a roll of `distance` cells from `from` along `unit`: the cell rounded as the client does, and with the
    // area's walk map the last walkable cell on the straight way there (the client asks its pathfinder, 0x141edeb10).
    private (int X, int Y) RollReach((int X, int Y) from, (double X, double Y) unit, double distance)
    {
        (int X, int Y) end = (from.X + (int)Math.Round(unit.X * distance), from.Y + (int)Math.Round(unit.Y * distance));
        if (_walkable is not { } walkable || !walkable(from.X, from.Y)) return end;
        var last = from;
        const double step = 0.25;
        for (double d = step; d <= distance + 1e-9; d += step)
        {
            (int X, int Y) cell = ((int)Math.Floor(from.X + 0.5 + unit.X * d), (int)Math.Floor(from.Y + 0.5 + unit.Y * d));
            if (cell == last) continue;
            if (!walkable(cell.X, cell.Y)) return last;
            last = cell;
        }
        return end;
    }

    private (int X, int Y) RollCell(DodgeRollMove r, double now)
    {
        double t = r.End <= r.Start ? 1 : Math.Clamp((now - r.Start) / (r.End - r.Start), 0, 1);
        return ((int)Math.Round(r.From.X + (r.To.X - r.From.X) * t), (int)Math.Round(r.From.Y + (r.To.Y - r.From.Y) * t));
    }

    // Moves the walk estimate along the roll (first thing in each message and frame); at its end the player stands at its
    // end cell and walks on in the stored direction from then. A dead player's roll stops where it is.
    private void RollTick(double now)
    {
        while (_roll is { } r)
        {
            if (_playerLife <= 0)
            {
                var at = RollCell(r, now);
                Walk.SetCell(at.X, at.Y, now);
                Walk.PauseUntil(now);
                (_roll, _nextRoll) = (null, null);
                return;
            }
            if (now < r.End)
            {
                var cell = RollCell(r, now);
                Walk.SetCell(cell.X, cell.Y, now);
                Walk.PauseUntil(_nextRoll?.End ?? r.End);
                return;
            }
            Walk.SetCell(r.To.X, r.To.Y, r.End);
            (_roll, _nextRoll) = (_nextRoll, null);
        }
    }

    // A direction move while rolling: the client keeps the roll whatever the direction (0x141e5e388: no cancel for the
    // DodgeRoll action type 0xed4c) and walks the stored direction once it ends.
    private bool RollKeepsMove(double now) => _roll is { } r && now < r.End;

    // The client's own cell reported during the roll (the position patch): the rest of the roll goes from there.
    private void RebaseRoll(int x, int y, double now)
    {
        if (_roll is not { } r || now >= r.End || now < r.Start) return;
        _roll = r with { From = (x, y), Start = now };
        Walk.SetCell(x, y, now);
        Walk.PauseUntil(r.End);
    }

    // The sprint starting at the roll's sprint_start (InstanceSessionPoe2.Sprint.cs): the roll's movement ends there and
    // the walk goes on in the direction at the sprint's speed (our model, see PORTING-POE2.md "Dodge roll").
    private void EndRollForSprint(double now)
    {
        if (_roll is not { } r || now >= r.End) return;
        RollTick(now);
        (_roll, _nextRoll) = (null, null);
        Walk.PauseUntil(now);
    }
}
