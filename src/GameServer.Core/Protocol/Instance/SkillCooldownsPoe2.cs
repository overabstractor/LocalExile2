using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

/// <summary>
/// A skill's cooldown as the client and the server both work it out (PORTING-POE2.md, wave 83): the base time of one
/// use (<paramref name="BaseMs"/>), how many uses it stores (<paramref name="Uses"/>), and the recovery percentage that
/// sets how fast a spent use comes back (<paramref name="RecoveryPercent"/>: the rate is (100 + it) / 100, as the
/// client's 0x141e9c070 stores it). <see cref="None"/> for a skill without a cooldown.
/// </summary>
public readonly record struct SkillCooldownPoe2(int BaseMs, int Uses, int RecoveryPercent)
{
    public static SkillCooldownPoe2 None => default;

    /// <summary>Whether the skill has a cooldown at all (a base time above 0).</summary>
    public bool HasCooldown => BaseMs > 0;

    /// <summary>The base time of one use in seconds.</summary>
    public double BaseSeconds => BaseMs / 1000.0;

    /// <summary>Base seconds recovered per second: (100 + recovery %) / 100; at or below −100 % a spent use stalls
    /// (the client's rate is 0 too).</summary>
    public double Rate => Math.Max(0, (100 + RecoveryPercent) / 100.0);

    /// <summary>Stats key of <c>base_cooldown_count</c> (Stats row 17276 + 1, build 26744644).</summary>
    public const uint BaseCooldownCountStat = 0x4251;

    /// <summary>Stats key of <c>virtual_total_cooldown_count</c> (row 17277 + 1). The client keeps a cooldown record for a
    /// skill only when its stats have it above 0 (0x141e98f40, 0x141e99040: the stat is read first, then the records at
    /// manager +0x160 are searched).</summary>
    public const uint TotalCooldownCountStat = 0x4252;

    /// <summary>Stats key of <c>virtual_cooldown_speed_+%</c> (row 3225 + 1): the recovery percentage the client's
    /// consume-a-use 0x141e98600 passes to 0x141e9c070 (unless the skill has skill_cooldown_is_4_seconds or
    /// skill_cooldown_time_override_ms).</summary>
    public const uint CooldownSpeedStat = 0xc7c;

    /// <summary>Stats key of <c>base_cooldown_speed_+%</c> (row 3224 + 1): the player's own recovery (passives, items),
    /// which reaches the Stats component through the sheet's extra stats.</summary>
    public const uint BaseCooldownSpeedStat = 0xc7b;

    // The supports' (and the skill's own) stats the cooldown reads: the flat added time (0x171f base_cooldown_modifier_ms,
    // the client's 0x171e virtual one in 0x141e9bf30), the extra uses (base_added_cooldown_count), the fixed 4 s and the
    // override (0x141e94d90: skill_cooldown_is_4_seconds → 4000, else skill_cooldown_time_override_ms, else skill +0xe8).
    const string AddedMs = "base_cooldown_modifier_ms", AddedUses = "base_added_cooldown_count",
        FourSeconds = "skill_cooldown_is_4_seconds", Override = "skill_cooldown_time_override_ms";

    /// <summary>
    /// The cooldown of a gem level (<paramref name="combat"/>: GEPL Cooldown and StoredUses) with its supports
    /// (<paramref name="supports"/>: recovery increases and "more", Hourglass's own cooldown, added time and uses) and
    /// the player's own recovery percentage (<paramref name="playerRecoveryPercent"/>, base_cooldown_speed_+%).
    /// A skill without a GEPL cooldown gets the supports' (Hourglass: 10 s). Increases add up; "more" multiplies the
    /// rate, and the result is sent and kept as one percentage, as the client takes it.
    /// </summary>
    public static SkillCooldownPoe2 Of(Poe2Gems.Combat? combat, SkillModifiers? supports = null, int playerRecoveryPercent = 0,
        IReadOnlyDictionary<string, int>? skillStats = null)
    {
        supports ??= new SkillModifiers();
        int Stat(string name) => supports.Stat(name) + (skillStats?.GetValueOrDefault(name) ?? 0);
        int baseMs = Stat(FourSeconds) != 0 ? 4000
            : Stat(Override) is > 0 and var o ? o
            : combat?.CooldownMs ?? 0;
        if (baseMs <= 0) baseMs = supports.AddedCooldownMs;
        if (baseMs <= 0) return None;
        baseMs = Math.Max(0, baseMs + Stat(AddedMs));
        if (baseMs <= 0) return None;
        int uses = Math.Max(1, (combat?.Uses ?? 0) + Stat(AddedUses));
        double rate = Math.Max(0, 1 + (supports.CooldownRecoveryIncrease + playerRecoveryPercent) / 100.0) * supports.CooldownRecoveryMore;
        // The client's percentage is an integer (EDX in 0x141e98600 → 0x141e9c070); bounded so 100 + it cannot overflow.
        int percent = (int)Math.Clamp(Math.Round((rate - 1) * 100, MidpointRounding.AwayFromZero), -100, 1_000_000);
        return new(baseMs, uses, percent);
    }

    /// <summary>A gem level's own stats of its main stat set: the effect's constant stats plus the level's (the
    /// cooldown's fixed 4 s, override, added time and uses can be either).</summary>
    public static IReadOnlyDictionary<string, int> SkillStats(Poe2Gems.Gem gem, int level)
    {
        var d = new Dictionary<string, int>();
        if (gem.Effect.Sets is [var main, ..]) foreach (var (k, v) in main.Stats) d[k] = v;
        if (gem.At(level)?.Combat?.Sets?.FirstOrDefault(s => s.Set == 0) is { } set)
            foreach (var (k, v) in set.Stats) d[k] = d.GetValueOrDefault(k) + v;
        return d;
    }

    /// <summary>
    /// The stats a skill record carries so that the client keeps and shows this cooldown: base_cooldown_count and
    /// virtual_total_cooldown_count (the uses; without the latter the client keeps no record and the bar never sweeps)
    /// and virtual_cooldown_speed_+% when it is not 0. The base time goes in the record's third u32 (skill +0xe8,
    /// <see cref="GrantedSkillPoe2.CooldownMs"/>). Empty without a cooldown.
    /// </summary>
    public IReadOnlyList<(uint Key, int Value)> RecordStats() => !HasCooldown ? [] :
    [
        (BaseCooldownCountStat, Uses), (TotalCooldownCountStat, Uses),
        .. RecoveryPercent != 0 ? new[] { (CooldownSpeedStat, RecoveryPercent) } : [],
    ];
}

/// <summary>
/// The server's copy of the client's cooldown records (PORTING-POE2.md, wave 83). A use spends one of the skill's
/// stored uses: an entry of remaining base seconds and the rate the use had when it was spent (the client keeps each
/// entry's rate, 0x141e9c070: {remaining, total, (100 + %) / 100, flags}); only the oldest entry recovers, so the uses
/// come back one at a time. A skill is ready while fewer entries recover than it has uses. A pause moves the clock
/// on (<see cref="Shift"/>). Not thread-safe: the session's lock guards it.
/// </summary>
public sealed class SkillCooldownsPoe2
{
    /// <summary>How early a use is still taken (seconds): the client's own record ends a frame or a rounding earlier
    /// than the server's; refusing it would leave the client's action without the server's echo (ours).</summary>
    public const double Grace = 0.05;

    sealed class Entry(double remaining, double total, double rate)
    {
        public double Remaining = remaining;
        public readonly double Total = total;
        public readonly double Rate = rate;
    }

    sealed class Record
    {
        public readonly List<Entry> Entries = [];
        public double Clock;
    }

    readonly Dictionary<uint, Record> _records = [];

    // The oldest entry recovers from the record's clock to now; when it ends, the next starts with the time left over.
    static void Advance(Record r, double now)
    {
        double dt = now - r.Clock;
        r.Clock = Math.Max(r.Clock, now);
        while (dt > 0 && r.Entries.Count > 0)
        {
            var e = r.Entries[0];
            if (e.Rate <= 0) return;                              // a stalled use holds the others back too
            double needed = e.Remaining / e.Rate;
            if (needed > dt) { e.Remaining -= dt * e.Rate; return; }
            dt -= needed;
            r.Entries.RemoveAt(0);
        }
    }

    Record? Get(uint skillId, double now)
    {
        if (!_records.TryGetValue(skillId, out var r)) return null;
        Advance(r, now);
        return r;
    }

    /// <summary>How many of its uses the skill has at <paramref name="now"/> (all of them without a cooldown).</summary>
    public int UsesLeft(uint skillId, SkillCooldownPoe2 cooldown, double now) =>
        !cooldown.HasCooldown ? int.MaxValue : Math.Max(0, cooldown.Uses - (Get(skillId, now)?.Entries.Count ?? 0));

    /// <summary>Whether the skill can be used at <paramref name="now"/>: no cooldown, a use left, or the next one back
    /// within <see cref="Grace"/>.</summary>
    public bool Ready(uint skillId, SkillCooldownPoe2 cooldown, double now)
    {
        if (!cooldown.HasCooldown || Get(skillId, now) is not { } r || r.Entries.Count < cooldown.Uses) return true;
        // Uses can be fewer than the entries (a support taken out since): every entry beyond the uses must end first.
        if (r.Entries.Count > cooldown.Uses) return false;
        var e = r.Entries[0];
        return e.Rate > 0 && r.Clock + e.Remaining / e.Rate - now <= Grace;
    }

    /// <summary>Spends one use at <paramref name="now"/> (it comes back after the others in front of it); false, and
    /// nothing spent, when none is left. A skill without a cooldown always succeeds.</summary>
    public bool TrySpend(uint skillId, SkillCooldownPoe2 cooldown, double now)
    {
        if (!cooldown.HasCooldown) return true;
        if (!Ready(skillId, cooldown, now)) return false;
        if (!_records.TryGetValue(skillId, out var r)) _records[skillId] = r = new Record { Clock = now };
        Advance(r, now);
        if (r.Entries.Count >= cooldown.Uses) r.Entries.RemoveAt(0);   // the one back within the grace
        r.Entries.Add(new Entry(cooldown.BaseSeconds, cooldown.BaseSeconds, cooldown.Rate));
        return true;
    }

    /// <summary>Gives back the newest spent use (an action the server cancelled before it ran).</summary>
    public void Refund(uint skillId, double now)
    {
        if (Get(skillId, now) is { Entries.Count: > 0 } r) r.Entries.RemoveAt(r.Entries.Count - 1);
    }

    /// <summary>When the skill's next use is back, in the session's clock (null: one is free now).</summary>
    public double? NextReady(uint skillId, double now)
    {
        if (Get(skillId, now) is not { Entries.Count: > 0 } r) return null;
        var e = r.Entries[0];
        return e.Rate <= 0 ? double.PositiveInfinity : Math.Round(r.Clock + e.Remaining / e.Rate, 9);
    }

    /// <summary>The recovering uses at <paramref name="now"/>, oldest first: remaining and total base seconds, rate
    /// (as the client's entries hold them).</summary>
    public IReadOnlyList<(float Remaining, float Total, float Rate)> Entries(uint skillId, double now) =>
        Get(skillId, now) is { } r ? [.. r.Entries.Select(e => ((float)e.Remaining, (float)e.Total, (float)e.Rate))] : [];

    /// <summary>The skills with recovering uses.</summary>
    public IEnumerable<uint> Skills => _records.Where(r => r.Value.Entries.Count > 0).Select(r => r.Key);

    /// <summary>A pause of <paramref name="seconds"/>: no cooldown recovers during it.</summary>
    public void Shift(double seconds)
    {
        foreach (var r in _records.Values) r.Clock += seconds;
    }

    /// <summary>Every use back at once (a skill removed, a death's reset).</summary>
    public void Clear(uint? skillId = null)
    {
        if (skillId is uint id) _records.Remove(id); else _records.Clear();
    }
}
