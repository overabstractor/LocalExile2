namespace GameServer.Core.World;

/// <summary>
/// The PoE2 client's animation clock, read from PathOfExileSteam.exe (Steam build 26744644; PORTING-POE2.md, "Hit timing
/// from animation data"). Every rule here is the client's own; the data comes from data/poe2/animation-clips.json
/// (scripts/re/poe2/animation_clips.py).
/// </summary>
public static class Poe2AnimationClock
{
    /// <summary>
    /// The ACT pool entry the client plays: the selector 0x141e64460 (with a requested duration) / 0x141e63e00 (without)
    /// seeds the generator with the animation request's +8 (the action's u16 sequence, action+0x122, plus its use counter
    /// action+0x398, 0x141994d71), or the Actor's own counter +0x2b2 when that is 0, then walks the pool in ACT order:
    /// an entry is skipped by its min/max_duration (flags 4 / 8, +0x20 / +0x24: skipped when min &gt; duration or duration
    /// &gt;= max) and min/max_speed (flags 1 / 2, +0x18 / +0x1c: skipped when min &gt; speed or speed &gt;= max, speed =
    /// clip length / duration), a weight of 0 is skipped, and the rest is the reservoir: total += weight, the entry is
    /// taken when Uniform(total) &lt; weight (0x1404eec00; a total that wraps to 0 draws a raw word, 0x1404eeb30).
    /// Returns -1 when no entry passes.
    /// </summary>
    public static int Select(uint seed, IReadOnlyList<(uint Weight, bool Allowed)> entries)
    {
        var random = new Random(seed);
        uint total = 0;
        int selected = -1;
        for (int i = 0; i < entries.Count; i++)
        {
            var (weight, allowed) = entries[i];
            if (!allowed || weight == 0) continue;
            total = unchecked(total + weight);
            uint draw = total == 0 ? random.NextUInt() : random.Uniform(total);
            if (draw < weight) selected = i;
        }
        return selected;
    }

    /// <summary>
    /// The client's animation-choice generator: seeded by 0x1421b71f0 (state [seed, 0x8f7011ee, 0xfc78ff1f, 0x3793fdff],
    /// seven init steps with 0x6c078965, then eight transitions), drawn by 0x1404eeb30 (a raw word) and 0x1404eec00 (a
    /// bounded draw that rejects the top remainder and does not advance for a bound of 1). The same algorithm as PoE1's
    /// 0x141e9fa80 family (src/GameServer.Gateway/AnimationVariantSelector.cs), checked instruction by instruction.
    /// </summary>
    public struct Random
    {
        const uint Mat1 = 0x8f7011ee, Mat2 = 0xfc78ff1f, Tmat = 0x3793fdff;
        uint _s0, _s1, _s2, _s3;

        public Random(uint seed)
        {
            Span<uint> state = [seed, Mat1, Mat2, Tmat];
            for (uint i = 1; i < 8; i++)
                state[(int)(i & 3)] ^= unchecked(i + 0x6c078965 * (state[(int)((i - 1) & 3)] ^ (state[(int)((i - 1) & 3)] >> 30)));
            (_s0, _s1, _s2, _s3) = (state[0], state[1], state[2], state[3]);
            for (int i = 0; i < 8; i++) Next();
        }

        void Next()
        {
            uint x = (_s0 & 0x7fffffff) ^ _s1 ^ _s2;
            uint y = _s3 ^ (_s3 << 1);
            uint z = x ^ (x >> 1) ^ y;
            bool odd = (z & 1) != 0;
            (_s0, _s1, _s2, _s3) = (_s1, _s2 ^ (odd ? Mat1 : 0), y ^ (z << 10) ^ (odd ? Mat2 : 0), z);
        }

        public uint NextUInt()
        {
            Next();
            uint t = unchecked(_s0 + (_s2 >> 8));
            return _s3 ^ t ^ ((t & 1) != 0 ? Tmat : 0);
        }

        public uint Uniform(uint bound)
        {
            if (bound <= 1) return 0;
            uint quotient = uint.MaxValue / bound, remainder = uint.MaxValue % bound;
            while (true)
            {
                uint value = NextUInt();
                if (value / bound < quotient || remainder == bound - 1) return value % bound;
            }
        }
    }

    /// <summary>The Animation.dat rows the Actor clamps to natural speed whatever slow_animations_go_to_idle says: TakeHit
    /// (5) and TakeHitForward..Right (0xa5..0xa8 in 1.0.0), 0x141e66400.</summary>
    public static bool AlwaysClamped(int animationRow) => animationRow == 5 || animationRow is >= 0xa5 and <= 0xa8;

    /// <summary>
    /// When a clip event plays, in seconds after the clip starts, for a clip of <paramref name="lengthMs"/> requested to
    /// last <paramref name="periodSeconds"/> (the rate before the Actor's action speed, which multiplies progress apart:
    /// <see cref="ActionClock"/>). The Actor's setup 0x141e66040 plays the clip at length / period; below 1 it clamps to
    /// natural speed when <paramref name="clamped"/> (slow_animations_go_to_idle and the Animation row's second bool unset,
    /// or <see cref="AlwaysClamped"/>). The SlowAnimationHandler 0x141b8d9b0 (slow_begin / slow_end found by 0x141b8d600)
    /// with budget B (the ACT attack_time, else the length), span S and E = B·S/L: T &lt;= B plays linearly; otherwise the
    /// span plays over P = min(max_slow_time or 8·E, T − B + E) and the rest at (L − S) / (T − P), 1 when clamped.
    /// Null when the inputs cannot be timed.
    /// </summary>
    public static double? EventSeconds(int lengthMs, int eventMs, double periodSeconds, bool clamped,
        int? slowBeginMs = null, int? slowEndMs = null, double? budgetSeconds = null, double? maxSlowSeconds = null)
    {
        if (lengthMs <= 0 || !double.IsFinite(periodSeconds) || periodSeconds <= 0) return null;
        double length = lengthMs / 1000d, at = Math.Clamp(eventMs, 0, lengthMs) / 1000d;
        bool idle = clamped && periodSeconds > length;
        if (slowBeginMs is not { } b || slowEndMs is not { } e || e <= b || b < 0 || e > lengthMs)
            return idle ? at : at * periodSeconds / length;
        double budget = budgetSeconds is > 0 ? budgetSeconds.Value : length;
        if (periodSeconds <= budget) return at * periodSeconds / length;
        double begin = b / 1000d, span = (e - b) / 1000d, budgeted = budget * span / length;
        double played = Math.Min(maxSlowSeconds is > 0 ? maxSlowSeconds.Value : 8 * budgeted, periodSeconds - budget + budgeted);
        double inside = Math.Clamp(at - begin, 0, span), outside = at - inside;
        return inside * played / span + (idle ? outside : length > span ? outside * (periodSeconds - played) / (length - span) : 0);
    }

    /// <summary>The world units per grid cell the melee code converts with (0.092 = 1 / 10.87 at 0x141a2ede8).</summary>
    public const double CellsPerUnit = 0.092;

    /// <summary>The world units of one grid cell the other way (10.869565 at 0x14362334c: a cell's centre, 0x1421a3680,
    /// and the melee range, 0x141a18e60).</summary>
    public const double UnitsPerCell = 10.8695650100708;

    /// <summary>
    /// What the melee range R of a swing depends on besides its pattern (0x141a18e60, the Melee action's vtable +0x800):
    /// the actor's scale (Positioned data +0x74, which the Monster component sets to MonsterVarieties ModelSizeMultiplier /
    /// 100 at 0x141da101e, times Positioned +0x474, 1 unless the creation data's flag 0x20 sends a scale, which the server
    /// does not), the attacker's object size and the target's body (Poe2ClientReach.Body).
    /// </summary>
    public readonly record struct Reach(double ActorScale, int AttackerSize, Poe2ClientReach.Body Target)
    {
        /// <summary>A monster of scale 1 and size 0 swinging at the player.</summary>
        public static readonly Reach Default = new(1, 0, Poe2ClientReach.Player);
    }

    /// <summary>
    /// The melee range R (cells) of a monster's swing whose damage pattern has <paramref name="patternLength"/> world units,
    /// 0x141a18e60 as the swing driver 0x141a1ade0 calls it (r8b 1). Monster.ot's Stats set use_melee_pattern_range,
    /// scale_melee_range_to_actor_scale and melee_swing_not_scaled_by_area_modifiers for every monster, so:
    /// <list type="number">
    /// <item>use_melee_pattern_range (stat key 0x2355): the pattern's length (+0x24) / 10.87 plus
    /// virtual_main_hand_total_attack_distance_+ (0x2361 for the main hand, action +0x395 set; 0x2360 the off hand). That
    /// virtual stat (0x1423255c0) sums only conditional range stats (melee_range_+, the weapon-type and the
    /// killed-recently / fortified / frenzy / dual-wield / shield / nearby-enemies range stats); no Act 1 variety's mods and no
    /// monster kit skill of the data carries one, so it is 0 here;</item>
    /// <item>melee_swing_not_scaled_by_area_modifiers (0x4356): no area scaling;</item>
    /// <item>plus the attacker's object size (Positioned +0x1f8), unless its MonsterVarieties row's byte +0x2cd is set
    /// (0x141a18eb7, through the Monster component +0x18 → +0x10): it is for every Act 1 variety, so nothing is added;</item>
    /// <item>scale_melee_range_to_actor_scale (0x2356): times the actor's scale;</item>
    /// <item>with a Monster component and a target whose body (the larger of its two sizes) is larger than its targeting
    /// size (the player: 4 against 3), at least body + the attacker's larger size − targeting size + 2 (0x141a19050).</item>
    /// </list>
    /// </summary>
    public static double MeleeRange(double patternLength, Reach reach)
    {
        double range = (float)(patternLength / UnitsPerCell) * reach.ActorScale;
        var t = reach.Target;
        if (t.Size > t.TargetingSize) range = Math.Max(range, t.Size + reach.AttackerSize - t.TargetingSize + 2);
        return range;
    }

    /// <summary>
    /// The facing a monster's swing sweeps from (the swing state's +0x18/+0x1c, action +0x438, set by 0x141a15a20): the
    /// 0x1c8's target cell minus the attacker's cell, scaled to the attacker's melee maximum distance (vtable +0x808,
    /// 0x141a18c20: main_hand_maximum_attack_distance + melee_strike_bonus_attack_distance; the object size is not added
    /// when the MonsterVarieties byte +0x2cd is set) over its length, each axis floor(x·k + 0.5) (0x14016cb70). The
    /// hand's maximum distance is taken as the variety's MaximumAttackDistance, as Poe2ClientReach does.
    /// </summary>
    public static (double X, double Y) SwingFacing((int X, int Y) toTarget, int maximumAttackDistance)
    {
        double length = Math.Sqrt((double)toTarget.X * toTarget.X + (double)toTarget.Y * toTarget.Y);
        if (length <= 0 || maximumAttackDistance <= 0) return toTarget;
        float k = (float)(maximumAttackDistance / length);
        return (Math.Floor(toTarget.X * k + 0.5f), Math.Floor(toTarget.Y * k + 0.5f));
    }

    /// <summary>
    /// Why the server cannot time a damage pattern, or null when <see cref="SweepProgress"/> ports it. The swing driver
    /// 0x141a1ade0 dispatches on the pattern's shape (+0): 2 Circle → 0x141a1c290 → PushSwingCircle 0x141a2eaa0, 0 Cone and
    /// 3 Hourglass → 0x141a1b490 → 0x141a1b5d0 (geometry 0x141a19ad0), 1 Rectangle → 0x141a1bbb0, 4 Crescent → 0x141a1c350;
    /// the direction is pattern +0xb0 (1 Left, 2 Right, else Forward).
    /// </summary>
    public static string? Unported(Poe2AnimationClips.Pattern p) => p switch
    {
        { Angle: <= 0, Shape: "Circle" or "Cone" } => $"{p.Shape} with no angle",
        { Shape: "Circle", Direction: "Left" or "Right" } => null,
        // 0x141a19ad0: m = min(width·0.092, R·sin(angle/2) − 1), R' = R / (1 − m / (R·sin(angle/2))), the apex moved back by
        // R' − R, R the melee range (MeleeRange).
        { Shape: "Cone", Direction: "Left" or "Right" } => null,
        // 0x141a1bbb0: a segment pushed forward from the actor's cell by R·p, tested against the target's square (RectangleProgress).
        { Shape: "Rectangle", Direction: "Forward" } => null,
        // Forward: a Cone covers its whole sector from its first call (0x141a1b6db), a Circle grows its ring to R·p
        // (0x141a2f018, the ring test not read).
        { Direction: "Forward" } => $"{p.Shape}/Forward (its ring or sector test is not read)",
        { Shape: "Rectangle" } => $"Rectangle/{p.Direction} (its lateral line, 0x141a1be01, is not ported)",
        _ => $"{p.Shape}/{p.Direction} is not ported",
    };

    /// <summary>
    /// The sweep progress (0..1) at which a Circle or Cone damage pattern swinging Left or Right reaches a target, or null
    /// when its sweep never covers the target's bearing or the pattern is <see cref="Unported"/>. Both measure angles as
    /// π − atan2(dx, dy) (0x142c54b08 is atan2f) of the actor's facing (the swing state's +0x18/+0x1c); the centre angle is
    /// c = rotation (+0xc4) + that facing angle b. Each call sweeps [c − h + 2h·p0, c − h + 2h·p1] Left and
    /// [c + h − 2h·p1, c + h − 2h·p0] Right, h = angle (+0x28) / 2 (0x141a2ed64 / 0x141a2eda2, 0x141a1b7ba / 0x141a1b7fa),
    /// so the target is reached at the progress p where its bearing enters the swept arc. The hit test (0x141a33ca0 for
    /// the plain arc, 0x141a3d470 for the x_axis_scale ellipse) keeps an entity whose integer offset d from the centre has
    /// min(d·n1, d·n2) ≥ 0, n1, n2 the arc's edge normals (max for an arc over π): a bearing test, the radius only gating.
    /// The centre (R(θ) the rotation x' = x cos θ − y sin θ, y' = x sin θ + y cos θ, 0x140225680 sin, 0x140225670 cos):
    /// - Circle (0x141a2eaa0): the actor's cell + trunc(0.092 × (R(c)·offset + R(b)·local_offset) × scale) per axis
    ///   (0x141a2ede0: offset +0xbc rotated by c, local_offset +0xb4 by b, 0.092 at 0x143622a04).
    /// - Cone (0x141a19ad0, width 0): the apex P = the actor's cell + R(c)·(0.092·scale·offset) + R(b)·(0.092·scale·
    ///   local_offset), rounded per axis as floor(x + 0.5) (0x1405258b0) for the test's centre (0x141a1b953).
    /// A mirrored actor (+0x1e4 &amp; 0x10) uses 2π − rotation, negates the offsets' x and swaps the directions; the
    /// server's monsters are not mirrored. The scale is the action's +0x588 (0x141a18e21).
    /// </summary>
    public static double? SweepProgress(Poe2AnimationClips.Pattern p, (double X, double Y) facing, (double X, double Y) target,
        double scale = 1, Reach? reach = null)
    {
        if (Unported(p) is not null) return null;
        if (facing.X == 0 && facing.Y == 0) facing = target;
        var r = reach ?? Reach.Default;
        if (p.Shape == "Rectangle")
            return RectangleProgress(p, facing, target, MeleeRange(p.Length, r), scale, r.Target.TargetingSize);
        double baseAngle = Math.PI - Math.Atan2(facing.X, facing.Y), centre = p.Rotation + baseAngle;
        var (ox, oy) = Rotate(p.Offset[0] * scale, p.Offset[1] * scale, centre);
        var (lx, ly) = Rotate(p.LocalOffset[0] * scale, p.LocalOffset[1] * scale, baseAngle);
        double cx, cy;
        if (p.Shape == "Circle")
            (cx, cy) = (Math.Truncate((ox + lx) * CellsPerUnit), Math.Truncate((oy + ly) * CellsPerUnit));
        else
        {
            // 0x141a19ad0: a cone with a width has its apex moved back along the centre line, by R' − R with
            // m = min(width·0.092, R·sin h − 1) and R' = R / (1 − m / (R·sin h)) (the cone's sides then pass the width's
            // ends at the range). With width 0, m = 0 and the apex stays.
            double ax = (ox + lx) * CellsPerUnit, ay = (oy + ly) * CellsPerUnit;
            if (p.Width > 0)
            {
                double range = MeleeRange(p.Length, r), side = range * Math.Sin(p.Angle / 2);
                double m = Math.Min(p.Width * CellsPerUnit, side - 1);
                double back = range / (1 - m / side) - range;
                var (bx, by) = Rotate(0, -back, centre + Math.PI);
                (ax, ay) = (ax + bx, ay + by);
            }
            (cx, cy) = (Math.Floor(ax + 0.5), Math.Floor(ay + 0.5));
        }
        double tx = target.X - cx, ty = target.Y - cy;
        if (tx == 0 && ty == 0) return 0;
        double bearing = Math.PI - Math.Atan2(tx, ty), half = p.Angle / 2;
        double from = p.Direction == "Left" ? Wrap(bearing - (centre - half)) : Wrap(centre + half - bearing);
        double progress = from / p.Angle;
        return progress <= 1 ? progress : null;
    }

    /// <summary>
    /// The sweep progress (0..1) at which a Forward Rectangle pattern first touches a target (cells from the actor's cell),
    /// or null when it never does. 0x141a1bbb0 (not mirrored, direction Forward): b = π − atan2(facing), c = rotation + b,
    /// f = the unit of R(c)·(0, −L) with L = R × 10.87 world units (R the melee range, <see cref="MeleeRange"/>); the actor's
    /// cell centre O = (cell + 0.5) × 10.87 (0x1421a3680); S = R(c)·offset·scale + R(b)·local_offset·scale. A call with the
    /// progress range [p0, p1] tests the segment from O + S + f·L·p0 to O + S + f·L·p1 with the pattern's width (+0x20)
    /// (0x141a2e480, everything × 0.092 into cells): a quad of the segment ± n·width/2 (n = (−u.y, u.x), u the segment's
    /// unit; none when it is shorter than 1e-4), whose bounding box picks the candidates (0x14016cd20), each kept by a
    /// separating-axis test (0x141a2e860) against the square of half side T (the target's targeting size, Positioned
    /// +0x1fa) round its cell (+0x444, not its centre) on the x, y, u and n axes (0x141535550 projects the corners;
    /// touching counts). The calls' ranges follow each other, so the first one that touches the target is the one whose
    /// sweep from 0 first reaches it.
    /// </summary>
    public static double? RectangleProgress(Poe2AnimationClips.Pattern p, (double X, double Y) facing, (double X, double Y) target,
        double range, double scale, int targetSize)
    {
        double baseAngle = Math.PI - Math.Atan2(facing.X, facing.Y), centre = p.Rotation + baseAngle;
        double length = range * UnitsPerCell;
        var (vx, vy) = Rotate(0, -length, centre);
        double norm = Math.Sqrt(vx * vx + vy * vy);
        if (norm <= 0) return null;
        (double X, double Y) f = (vx / norm, vy / norm);
        var (ox, oy) = Rotate(p.Offset[0] * scale, p.Offset[1] * scale, centre);
        var (lx, ly) = Rotate(p.LocalOffset[0] * scale, p.LocalOffset[1] * scale, baseAngle);
        double sx = 0.5 * UnitsPerCell + ox + lx, sy = 0.5 * UnitsPerCell + oy + ly;
        double half = p.Width * CellsPerUnit / 2;
        bool Touches(double progress)
        {
            (double X, double Y) a = (sx * CellsPerUnit, sy * CellsPerUnit);
            (double X, double Y) b = ((sx + f.X * length * progress) * CellsPerUnit, (sy + f.Y * length * progress) * CellsPerUnit);
            double dx = b.X - a.X, dy = b.Y - a.Y, d = Math.Sqrt(dx * dx + dy * dy);
            if (d <= 1e-4) return false;
            (double X, double Y) u = (dx / d, dy / d), n = (-u.Y, u.X);
            (double X, double Y)[] quad = [(a.X + n.X * half, a.Y + n.Y * half), (a.X - n.X * half, a.Y - n.Y * half),
                (b.X - n.X * half, b.Y - n.Y * half), (b.X + n.X * half, b.Y + n.Y * half)];
            (double X, double Y)[] square = [(target.X + targetSize, target.Y + targetSize), (target.X - targetSize, target.Y + targetSize),
                (target.X - targetSize, target.Y - targetSize), (target.X + targetSize, target.Y - targetSize)];
            foreach (var axis in ((double X, double Y)[])[(1, 0), (0, 1), u, n])
            {
                var (qMin, qMax) = Project(quad, axis);
                var (tMin, tMax) = Project(square, axis);
                if (qMax < tMin || tMax < qMin) return false;
            }
            return true;
        }
        if (!Touches(1)) return null;
        double lo = 0, hi = 1;
        for (int i = 0; i < 40; i++)
        {
            double mid = (lo + hi) / 2;
            if (Touches(mid)) hi = mid; else lo = mid;
        }
        return hi;
    }

    static (double Min, double Max) Project((double X, double Y)[] corners, (double X, double Y) axis)
    {
        double min = double.MaxValue, max = double.MinValue;
        foreach (var c in corners)
        {
            double v = c.X * axis.X + c.Y * axis.Y;
            (min, max) = (Math.Min(min, v), Math.Max(max, v));
        }
        return (min, max);
    }

    static (double X, double Y) Rotate(double x, double y, double a) =>
        (x * Math.Cos(a) - y * Math.Sin(a), x * Math.Sin(a) + y * Math.Cos(a));

    static double Wrap(double a)
    {
        a %= Math.Tau;
        return a < 0 ? a + Math.Tau : a;
    }

    /// <summary>
    /// The clip fraction at which a pattern's sweep reaches <paramref name="progress"/>: its key_frames
    /// [[clip fraction, progress], ...] (their times reach 1.0 at most over the data: fractions of the clip), taken as
    /// linear between frames. The driver 0x141a1ade0 is handed the progress already interpolated; the interpolating caller
    /// (an interface slot, vtable 0x1431e9648 +8) was not located, so the linear rule is the data's, not the code's.
    /// </summary>
    public static double? FractionAt(IReadOnlyList<double[]> keys, double progress)
    {
        if (keys.Count == 0) return null;
        if (progress <= keys[0][1]) return keys[0][0];
        for (int k = 1; k < keys.Count; k++)
        {
            double t0 = keys[k - 1][0], p0 = keys[k - 1][1], t1 = keys[k][0], p1 = keys[k][1];
            if (progress <= p1)
                return p1 > p0 ? t0 + (progress - p0) / (p1 - p0) * (t1 - t0) : t1;
        }
        return null;
    }
}

/// <summary>
/// Elapsed action time at a piecewise constant rate (the Actor body's +0x1f8 progress factor from
/// virtual_action_speed_+%, PoE1 0x141ea3840; a ported copy of src/GameServer.Gateway's ActionTimeClock). Settle at each
/// rate change; a rate of 0 (a freeze) suspends progress.
/// </summary>
public sealed class ActionClock(double startedAt, double rate)
{
    double _settledAt = startedAt, _elapsed;
    public double Rate { get; private set; } = Math.Max(0, rate);

    public double Elapsed(double now) => _elapsed + Math.Max(0, now - _settledAt) * Rate;

    public void SetRate(double now, double rate)
    {
        rate = Math.Max(0, rate);
        if (rate == Rate) return;
        _elapsed = Elapsed(now);
        _settledAt = Math.Max(_settledAt, now);
        Rate = rate;
    }

    /// <summary>Moves the clock on by a pause: no progress is made during it.</summary>
    public void Shift(double seconds) => _settledAt += seconds;

    /// <summary>When the elapsed time reaches <paramref name="target"/> at the current rate (infinity while stopped).</summary>
    public double Deadline(double target) => target <= _elapsed ? _settledAt
        : Rate > 0 ? _settledAt + (target - _elapsed) / Rate : double.PositiveInfinity;
}
