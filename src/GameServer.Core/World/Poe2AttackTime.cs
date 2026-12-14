namespace GameServer.Core.World;

/// <summary>
/// The duration the PoE2 client asks an attack's animation for, and which hand the attack is timed by (Steam build
/// 26744644; PORTING-POE2.md, "Hit timing from animation data", "The player", *The attack duration*). The generic
/// action's request 0x141a48000 asks for d = base × vt+0x6f0 + vt+0x730 (× the channel factor, 1 for an attack):
/// <list type="bullet">
/// <item>the base 0x141a4e260 for an attack (the action's kind, vt+0x10, is 0; vt+0x740) is
/// main_hand_total_base_attack_duration_ms (0x1f7b) when the action's +0x395 says main hand, else
/// off_hand_total_base_attack_duration_ms (0x1f7c), both halved together when the action alternates hands (vt+0x748,
/// false for the Melee class) and both hands can use the skill; 0 there logs "Skill {} missing attack d…" and asks for
/// 1.0 s;</item>
/// <item>vt+0x6f0 (0x141a4e8e0) for an attack is 1 / max(0.01, (1 + hand_attack_speed_+% / 100) × vt+0x758), the hand's
/// stat main_hand_attack_speed_+% (0x11c) or off_hand_attack_speed_+% (0x11d) by the same +0x395 (both halved together
/// when alternating);</item>
/// <item>vt+0x758 (base 0x141a4f380) is max(0, the action's speed × (1 + action +0x3e0 / 100)): the action's speed
/// 0x141a4f260 is max(0, 1 + action +0x3d8 / 100), +0x3d8 being skill_consume_frenzy_charge_to_gain_skill_speed_+%_final
/// when a frenzy charge was consumed (0x141a4b501) and +0x3e0 support_measured_speed_attack_speed_+%_final_per_stack ×
/// the stacks (0x141a4a2e1); the Melee class (0x141a18860) multiplies 1 + support_crescendo_non_final_strike_attack_
/// speed_+%_final / 100 in (not on the final strike, 0x141a187a0). 1 for an attack without those supports;</item>
/// <item>vt+0x730 (0x141a4eb90) adds total_attack_time_+_ms (0x3f9a) / 1000 for an attack (and stat 0x45e1 / 1000
/// under a condition of its own, vt+0x4f8).</item>
/// </list>
/// The stats are the skill record's own (0x141980e30); the client computes none of the virtual ones (a spell's record
/// without virtual_base_spell_cast_time_ms asked for 1.0 s although its base_spell_cast_time_ms was there), so the
/// server sends main_hand_attack_speed_+% as the whole speed it times the attack with.
/// </summary>
public static class Poe2AttackTime
{
    /// <summary>main_hand_attack_speed_+% and off_hand_attack_speed_+% (Stats rows 283, 284 + 1, virtual).</summary>
    public const uint MainHandAttackSpeedStat = 0x11d, OffHandAttackSpeedStat = 0x11e;

    /// <summary>main_hand_total_base_attack_duration_ms and off_hand_total_base_attack_duration_ms (Stats rows 8058,
    /// 8059 + 1, virtual).</summary>
    public const uint MainHandTotalBaseAttackDurationStat = 0x1f15, OffHandTotalBaseAttackDurationStat = 0x1f16;

    /// <summary>off_hand_base_weapon_attack_duration_ms (Stats row 312 + 1).</summary>
    public const uint OffHandBaseWeaponAttackDurationStat = 0x139;

    /// <summary>off_hand_maximum_attack_distance (Stats row 1229 + 1, virtual).</summary>
    public const uint OffHandMaximumAttackDistanceStat = 0x4c2;

    /// <summary>What the client takes when the base is 0 ("Skill {} missing attack d…", 0x143425000): 1.0 s.</summary>
    public const double MissingBaseSeconds = 1.0;

    /// <summary>The hand an ACT key part names (its +0x224, set by the ACT value modifiers with_main_hand 1,
    /// with_off_hand 2, with_both_hands 3: the value parser 0x142936380 calls the part's vt+0x48 (0x141d35f50) with 0, 1,
    /// 2); 0 for a part that names none.</summary>
    public enum HandTag { None = 0, Main = 1, Off = 2, Both = 3 }

    /// <summary>
    /// The hands that can use the skill, as 0x141a4ecb0 returns them: 3 both, 1 the main hand only, 2 the off hand only,
    /// 0 neither (the weapon requirement test 0x141a4ed30 → 0x141e94880 for each hand's item class; 0x77, no item, never
    /// passes).
    /// </summary>
    public static int Hands(bool mainUsable, bool offUsable) => mainUsable ? offUsable ? 3 : 1 : offUsable ? 2 : 0;

    /// <summary>
    /// Whether the attack is timed by the main hand: the action's +0x395, set when the action starts (0x141a4a500 →
    /// 0x141a48200 → 0x141a4ef50). The clip key part the action plays (0x141e63160) decides when it names a hand
    /// (+0x224: off hand only for <see cref="HandTag.Off"/>); otherwise by the usable hands: the main hand when it alone can
    /// (or neither), the off hand when it alone can, and with both the parity of the action's sequence (+0x122) plus its
    /// hit counter (+0x141, 0 at the start), low byte: even is the main hand (`not bl; and bl, 1`). The player's own 0x1c8
    /// carries sequence 0xffff, so with both hands usable an untagged key is timed by the off hand.
    /// </summary>
    public static bool UsesMainHand(HandTag tag, bool mainUsable, bool offUsable, ushort sequence, byte hitCounter = 0)
    {
        if (tag != HandTag.None) return tag != HandTag.Off;
        return Hands(mainUsable, offUsable) switch
        {
            2 => false,
            3 => ((byte)(hitCounter + (byte)sequence) & 1) == 0,
            _ => true,
        };
    }

    /// <summary>
    /// The duration (seconds) the client asks the attack's animation for: <paramref name="baseMs"/> (the hand's total
    /// base attack duration; 0 is the client's 1.0 s) / 1000 / max(0.01, (1 + <paramref name="speedPercent"/> / 100) ×
    /// <paramref name="actionFactor"/>) + <paramref name="addedMs"/> (total_attack_time_+_ms) / 1000. The client computes
    /// in floats; the server's doubles differ by under a microsecond.
    /// </summary>
    public static double Seconds(int baseMs, int speedPercent, int addedMs = 0, double actionFactor = 1)
    {
        double b = baseMs == 0 ? MissingBaseSeconds : baseMs / 1000.0;
        double speed = Math.Max(0.01, (1 + speedPercent / 100.0) * actionFactor);
        return b / speed + addedMs / 1000.0;
    }

    /// <summary>A speed factor (1.25 for 25 % faster) as the one integer hand_attack_speed_+% the client reads: the
    /// nearest whole percent (the PoE1 server sends the "more" multipliers folded in the same way: 75 % increased and
    /// 10 % more as 93).</summary>
    public static int SpeedPercent(double factor) => (int)Math.Round((factor - 1) * 100, MidpointRounding.AwayFromZero);
}
