namespace GameServer.Core.Protocol.Instance;

/// <summary>
/// PoE2's light stun, heavy stun and "primed for stun" (PORTING-POE2.md, wave 82), for monsters hit by the player and the
/// player hit by monsters. The numbers come from the game data where it has them:
/// <list type="bullet">
/// <item><c>Metadata/Monsters/Monster.ot</c> Stats: <c>base_heavy_stun_duration_ms = 2000</c>,
/// <c>stun_base_duration_override_ms = 500</c> (a light stun), <c>poise_decay_delay_ms = 8000</c>,
/// <c>poise_decay_%_per_second = 5</c>, and the monsters' own hits <c>physical_hit_damage_stun_multiplier_+%_final_from_ot
/// = 100</c> and <c>melee_hit_damage_stun_multiplier_+%_final_from_ot = 33</c>.</item>
/// <item>poe2db's Stun page: a hit of 100 % of the threshold has a 100 % light stun chance, scaling down linearly, and a
/// chance under 15 % counts as none; the player's physical and melee damage each have 50 % more light stun chance and
/// heavy stun build-up; normal, magic, rare and unique monsters are primed for stun at 40, 50, 60 and 70 % build-up.</item>
/// </list>
/// Ours (no source): the threshold is the target's maximum life for monsters and players alike (the client's
/// poise_threshold is a virtual stat from base_poise_threshold that the server does not compute); the player uses the
/// monsters' durations and decay; a heavy-hitting blow (stun multiplier ≥ <see cref="CrushingStunPercent"/>) on a primed
/// target heavy-stuns it at once (the crushing blow).
/// </summary>
public static class StunPoe2
{
    public const double LightStunSeconds = 0.5, HeavyStunSeconds = 2, DecayDelaySeconds = 8, DecaySharePerSecond = 0.05;

    /// <summary>A light stun chance under this share of 1 is no chance.</summary>
    public const double MinimumLightStunChance = 0.15;

    /// <summary>The player's hits: physical damage and melee hits each build up 50 % more.</summary>
    public const double PlayerPhysicalMore = 1.5, PlayerMeleeMore = 1.5;

    /// <summary>The monsters' hits (Monster.ot): physical 100 % more, melee 33 % more.</summary>
    public const double MonsterPhysicalMore = 2, MonsterMeleeMore = 1.33;

    /// <summary>A hit with at least this stun multiplier (%) on a primed target heavy-stuns it (ours).</summary>
    public const int CrushingStunPercent = 100;

    /// <summary>Animation.datc64 rows (1.0.0, build 27347227; HeavyStun was 231 before) the client plays for S→C 0x1fc: TakeHit (a light stun) and
    /// HeavyStun.</summary>
    public const ushort TakeHitAnimation = 5, HeavyStunAnimation = 250;

    /// <summary>Client stat keys (Stats.datc64 row + 1, build 26744644): is_light_stunned (row 18050), is_heavy_stunned
    /// (18051), poise_threshold (17374, virtual: the stun bar's denominator).</summary>
    public const uint IsLightStunnedKey = 0x4551, IsHeavyStunnedKey = 0x4552, PoiseThresholdKey = 0x42b0;

    /// <summary>The share of the threshold at which a monster of this rarity is primed for stun.</summary>
    public static double PrimedShare(MonsterRarity rarity) => rarity switch
    {
        MonsterRarity.Magic => 0.5,
        MonsterRarity.Rare => 0.6,
        MonsterRarity.Unique => 0.7,
        _ => 0.4,
    };

    /// <summary>A hit's stun damage: its damage at the hit's stun multiplier, times the attacker's physical and melee more.</summary>
    public static double StunDamage(int damage, int stunPercent, bool physical, bool melee, bool byPlayer)
    {
        double d = AttacksPoe2.StunBuildup(damage, stunPercent);
        if (physical) d *= byPlayer ? PlayerPhysicalMore : MonsterPhysicalMore;
        if (melee) d *= byPlayer ? PlayerMeleeMore : MonsterMeleeMore;
        return d;
    }

    /// <summary>The light stun chance (0–1) of a hit of <paramref name="stunDamage"/> against <paramref name="threshold"/>.</summary>
    public static double LightStunChance(double stunDamage, double threshold)
    {
        if (threshold <= 0 || stunDamage <= 0) return 0;
        double chance = stunDamage / threshold;
        return chance < MinimumLightStunChance ? 0 : Math.Min(1, chance);
    }

    /// <summary>Metadata/Characters/Character.ot, the player's own numbers: base_heavy_stun_duration_ms = 3000,
    /// stun_base_duration_override_ms = 500 (a light stun), poise_decay_delay_ms = 2000, poise_decay_%_per_second = 50,
    /// and light_stun_threshold_+%_final_per_number_of_times_stunned_in_past_duration_from_ot = 50 over
    /// x_ms_for_number_of_times_stunned_in_past_duration_from_ot = 4000.</summary>
    public const double PlayerHeavyStunSeconds = 3, PlayerLightStunSeconds = 0.5, PlayerDecayDelaySeconds = 2,
        PlayerDecaySharePerSecond = 0.5, PlayerLightThresholdMorePerStun = 0.5, PlayerRecentStunSeconds = 4;

    /// <summary>Client stat keys (Stats.datc64 row + 1, build 26744644) of the player's heavy stun immunity (0x141e578b5):
    /// base_heavy_stun_duration_ms, player_is_not_inherently_immune_to_heavy_stun, all_hits_stun_you, must_sprint,
    /// cannot_be_heavy_stunned, is_player_minion, self_hits_apply_heavy_stun.</summary>
    public const uint BaseHeavyStunDurationKey = 0x41fe, PlayerNotInherentlyImmuneKey = 0x65dd, AllHitsStunYouKey = 0x59e2,
        MustSprintKey = 0x56a1, CannotBeHeavyStunnedKey = 0x478e, IsPlayerMinionKey = 0x476, SelfHitsApplyHeavyStunKey = 0x69b7;

    /// <summary>
    /// The client's heavy stun immunity of a player (0x141e575c0; the flag is computed at 0x141e5787e–0x141e5793a and kept
    /// at [rsp+0x22] for the heavy stun bar's lambda 0x141e58090). Any Actor is protected by a heavy stun in progress (Actor
    /// +0x2a3 bit 0; the server's <see cref="Poise"/> keeps that), cannot_be_heavy_stunned (0x48b6) and is_player_minion
    /// (0x482). An Actor whose type has a Player component (ActorType +0xe8, the "Player" index set at 0x141e4ae4d; -1 for a
    /// monster, 0x141e5763f) is then immune unless one of these lifts it, in the client's order:
    /// <list type="number">
    /// <item>player_is_not_inherently_immune_to_heavy_stun (0x6667): no mod or passive grants it, only the buff
    /// runic_fortress (BuffDefinitions row 3142, with passive_block_does_not_prevent_heavy_stun_build_up) and Queen's
    /// Procession's stat set (GrantedEffectStatSets row 8281, with self_hits_apply_heavy_stun);</item>
    /// <item><paramref name="actionWindow"/>: Actor +0x2a1 bit 0x40, set and cleared by the action helper of vtable
    /// 0x143414810 (slots 20 / 21: 0x1419eadc0 / 0x1419eadf0) that the actions Raise Shield, Kinetic Bash, Parry,
    /// Shield Charge, Resonating Shield and Runic Reprieve own (<see cref="WindowOf"/>);</item>
    /// <item><paramref name="mounted"/>: Actor +0x2a2 bit 8 with a mount at +0x4a0 (Actor vtable +0x210 = 0x141e5ef30, the
    /// Rhoa mount's ride: its type has is_a_mount);</item>
    /// <item>all_hits_stun_you (0x5ada) without must_sprint (0x579a): only the server's buffs sprint_heavy_stunnable and
    /// minimum_sprint_period (BuffDefinitions rows 2853, 2758) grant them, for a sprint (Character.ot has
    /// dodge_roll_sprint_minimum_time_ms = 100 and sprint_end_stun_linger_duration_ms = 200);</item>
    /// <item><paramref name="ownHit"/> (the attacker is the target) with self_hits_apply_heavy_stun (0x69c2).</item>
    /// </list>
    /// Immune, the lambda returns before the gain, so the hit neither builds up nor heavy-stuns, a full byte included.
    /// </summary>
    public static bool PlayerHeavyStunnable(IEnumerable<(uint Key, int Value)> stats, bool actionWindow = false,
        bool mounted = false, bool ownHit = false)
    {
        int Of(uint key) => stats.Where(s => s.Key == key).Select(s => s.Value).FirstOrDefault();
        if (Of(CannotBeHeavyStunnedKey) != 0 || Of(IsPlayerMinionKey) != 0) return false;
        return Of(PlayerNotInherentlyImmuneKey) != 0 || actionWindow || mounted
            || Of(AllHitsStunYouKey) != 0 && Of(MustSprintKey) == 0
            || ownHit && Of(SelfHitsApplyHeavyStunKey) != 0;
    }

    /// <summary>
    /// A player action's heavy stun window: when, after the action starts, the client sets Actor +0x2a1 bit 0x40 and when
    /// it clears it. <paramref name="ActionType"/> is the ActionTypes Id of the action class (registered by name through
    /// 0x14198dcd0; the class's base constructor gets the name's 16-bit hash). <paramref name="OpenSeconds"/> and
    /// <paramref name="CloseSeconds"/> are the gameplay timeline's event times (seconds into the clip at speed 1; null: the
    /// window lasts to the action's end); the window also ends with the action (its end, vtable +0x168, or the helper's
    /// destructor 0x1419eaba0 when the action object goes). <paramref name="ClosesAtContact"/>: the action also clears it
    /// on its contact event (action vtable +0x7b8, called by the base event handler 0x141a48fd0 on hash 0x9b8d), which
    /// the server does not see for these actions (the shield bash's contact, 0.27 s into GP_shield_bash_base_01).
    /// </summary>
    public sealed record HeavyStunWindow(string ActionType, double OpenSeconds, double? CloseSeconds, bool ClosesAtContact);

    /// <summary>
    /// The heavy stun window of a skill's action, by its ActiveSkills Id (ActiveSkills.ActionType, build 26744644), or null:
    /// the action lifts no immunity. The action classes that build the window helper (the factory 0x1419efaf0 kept at
    /// 0x1445f1db8, read by these five constructors only) and where they set and clear it:
    /// <list type="bullet">
    /// <item>ShieldBlock (constructor 0x141576ec0; ActiveSkills shield_block "Raise Shield" row 747, hazardous_holdout
    /// "Kinetic Bash" row 748): set at the action's start (vtable +0x1a0 = 0x141c7a130), cleared at its contact (+0x7b8 =
    /// 0x141c7a230). The factory 0x1414842d0 builds a mine, trap or totem action instead for a skill with is_remote_mine,
    /// is_trap or is_totem (no window there).</item>
    /// <item>Parry (0x1415a1f70; parry row 941): set at the start (0x141a25790), cleared on the event end_parry (hash
    /// 0xc8e6, +0x200 = 0x141a258e0; 0.3 s into GP_buckler_parry_base_01) or at the action's end (+0x168 = 0x141a25920).</item>
    /// <item>ChannelShieldCharge (0x141c1e470; channel_shield_charge "Shield Charge" row 6): set on the event begin_block
    /// (0xc354; 0.416 s into GP_shield_charge_start_base_01), cleared on end_block (0xaab9, in the end clip) through
    /// +0x888 / +0x890 (0x141c20c10 / 0x141c20c30) from its event handler 0x141c1ec70, and when the action finishes
    /// (+0x30 = 0x141c1ec10, +0x2c0 = 0x141c1ebc0).</item>
    /// <item>ShieldDrum (0x141486950; resonating_shield "Resonating Shield" row 749): set at the start (0x141c7e9a0),
    /// cleared at the end (0x141c7ec00).</item>
    /// <item>RuneWard (0x141410940; runic_reprieve "Runic Reprieve" row 1138): set at the start (0x1419c3310), cleared at
    /// its contact (0x1419c33f0).</item>
    /// </list>
    /// </summary>
    public static HeavyStunWindow? WindowOf(string? activeSkill) => activeSkill switch
    {
        "shield_block" or "hazardous_holdout" => new("ShieldBlock", 0, null, ClosesAtContact: true),
        "parry" => new("Parry", 0, 0.3, ClosesAtContact: false),
        "channel_shield_charge" => new("ChannelShieldCharge", 0.416, null, ClosesAtContact: false),
        "resonating_shield" => new("ShieldDrum", 0, null, ClosesAtContact: false),
        "runic_reprieve" => new("RuneWard", 0, null, ClosesAtContact: true),
        _ => null,
    };

    /// <summary>The skill stat-set flag and stat (main set) of an action during which the heavy stun bar does not decay
    /// (the Actor's decay 0x141e50ec0 skips it while the current action has the flag, 0x141e52ff2, key 0x478e) and the
    /// delay after it (written into the Actor's decay timer +0x4bc when the action ends, 0x141e538fa, key 0x478f). All six
    /// window skills have both, the delay 2000 ms.</summary>
    public const string NoDecayDuringActionFlag = "active_skill_does_not_decay_heavy_stun_during_action",
        DecayAfterActionDelayStat = "active_skill_heavy_stun_decay_after_action_delay_ms";

    /// <summary>The 0x1cd hit flag of a stun the hit carries (0x400: reader 0x1419a3fa5 then reads a u16 BE, the stun in
    /// milliseconds, into the hit's +0x50), as PoE1's 0x1af.</summary>
    public const ushort HitStunFlag = 0x400;

    /// <summary>Where the u16 flags sit in an action hit (<see cref="InstanceSkillsPoe2.ActionHit"/>): after the id and
    /// the object header.</summary>
    public const int ActionHitFlagsAt = 2 + 4 + 4 + 1 + 2;

    /// <summary>
    /// The action hit (S→C 0x1cd) carrying a light stun of <paramref name="milliseconds"/>: flag 0x400 and the u16 BE
    /// milliseconds after the four build-up bytes (reader 0x1419a3fa5). The client plays it in ProcessDamagePackageInternal
    /// (0x141e58fa0, 0x141e59ac7): with the flag and no heavy stun it calls the target Actor's vtable +0xe0 (0x141e60970),
    /// which picks TakeHitForward / Backward / Left / Right (Animation rows 146–149) from the hit's angle byte against the
    /// target's facing and calls vtable +0x100 (0x141e601a0, InterruptActionsForDuration) with (ms / 1000, row, mode 3):
    /// the actions are interrupted and the flinch plays for the duration. 0x141e57f1d drops the flag when the target is
    /// heavy-stunned, electrocuted, in an action that cannot be interrupted, or has virtual_cannot_be_light_stunned /
    /// keystone_unwavering_stance.
    /// </summary>
    public static byte[] WithLightStun(byte[] actionHit, ushort milliseconds)
    {
        var hit = new byte[actionHit.Length + 2];
        actionHit.CopyTo(hit, 0);
        hit[ActionHitFlagsAt] |= HitStunFlag >> 8;
        hit[^2] = (byte)(milliseconds >> 8);
        hit[^1] = (byte)milliseconds;
        return hit;
    }

    /// <summary>
    /// The action hit (S→C 0x1cd) carrying a heavy stun: its heavy stun build-up byte <see cref="HitBuildupPoe2.Full"/>.
    /// The bar's lambda (0x141e58090) takes the full byte as a heavy stun whatever the bar holds (0x141e5831c), unless the
    /// target is immune (<see cref="PlayerHeavyStunnable"/>): it resets the bar, marks the hit heavy (+0x55 bit 0), sets
    /// its +0x50 to the target's base_heavy_stun_duration_ms (1000 ms when the stat is 0, 0x141e58467) and drops flag
    /// 0x400. The target's vtable +0xe0 then plays HeavyStunForward when the hit's angle byte − the facing + 180°
    /// is within 90–270° or the target sprints (is_sprinting) or has all_hits_stun_you, else HeavyStunBack, HeavyStun if the Actor lacks it, the directional TakeHit last (0x141e60a18–0x141e60ae7), through
    /// vtable +0x100 with mode 1 (Actor +0x2a3 bit 0: heavy-stunned, no new heavy or light stun meanwhile).
    /// </summary>
    public static byte[] WithHeavyStun(byte[] actionHit)
    {
        var hit = (byte[])actionHit.Clone();
        hit[hit.Length - 4 + HitBuildupPoe2.HeavyStun] = HitBuildupPoe2.Full;
        return hit;
    }

    public const ushort ActorAnimationId = 0x1fc;

    /// <summary>
    /// S→C 0x1fc (world group, vtable 0x1434fe658, reader 0x141f796c0; the Actor handler 0x142159130 case 0x1fc): PoE1's
    /// actor animation 0x1d1 (the TakeHit recovery seen live on PoE1) with a u16 row and no bool. Object header, u32 BE
    /// float bits (the duration in seconds, +0x20), u16 BE Animation row (+0x24). The handler calls the Actor's vtable
    /// +0x100 (0x141e601a0) with (duration, row, 0): it drops the queued actions, cancels the current one and plays the
    /// row's animation for the duration, blocking action starts until then. It looks the row up in the Actor's own animations
    /// (0x141e63680) and only logs when it lacks it: "InterruptActionsForDuration attempting to interrupt object that doesn't
    /// have the animation" (Client.txt, live 2026-11-30: Metadata/Characters/Int/IntFour, anim 231 and 5, 61 times; two
    /// FungusZombie varieties, 231). The player's Character.act has no TakeHit (only TakeHitForward … Right) and HeavyStun
    /// only inside weapon stance blocks; the client's own stun path (<see cref="WithLightStun"/>, <see cref="WithHeavyStun"/>) picks
    /// rows the Actor has. So 0x1fc is the monsters' stun here, never the player's.
    /// </summary>
    public static byte[] ActorAnimation(uint objectId, float seconds, ushort animation) =>
        new Login.LoginWriter().U16(ActorAnimationId).U32(objectId).U32(0).U8(0).U16(0)
            .U32(BitConverter.SingleToUInt32Bits(seconds)).U16(animation).Bytes(new byte[Poe2Build.Is100 ? 1 : 0]).ToArray();   // 1.0.0 (wire 0x214, reader 0x142463a90): one more byte

    public enum Outcome { None, Light, Heavy }

    /// <summary>One target's heavy stun build-up (its poise) and stun.</summary>
    public sealed class Poise
    {
        public double Buildup, LastHit = double.NegativeInfinity, StunnedUntil = double.NegativeInfinity;
        public bool Heavy;

        /// <summary>The decay's delay and share a second (the monsters' Monster.ot numbers by default; the player's are
        /// Character.ot's, <see cref="PlayerDecayDelaySeconds"/>).</summary>
        public double DecayDelay = DecayDelaySeconds, DecayShare = DecaySharePerSecond;

        /// <summary>No decay before this time: an action with <see cref="NoDecayDuringActionFlag"/> and the delay after
        /// it. Settle the decay (<see cref="Decay"/>) up to the action's start before setting it.</summary>
        public double NoDecayUntil = double.NegativeInfinity;

        /// <summary>The build-up decays <see cref="DecayShare"/> of the threshold per second, from <see cref="DecayDelay"/>
        /// after the last hit (as the client's poise decay, Actor +0x4d8), and not before <see cref="NoDecayUntil"/>.</summary>
        public void Decay(double threshold, double now)
        {
            double from = Math.Max(Math.Max(LastHit + DecayDelay, StunnedUntil), NoDecayUntil);
            if (Buildup <= 0 || now <= from) return;
            double since = now - Math.Max(from, _decayedTo);
            if (since > 0) Buildup = Math.Max(0, Buildup - threshold * DecayShare * since);
            _decayedTo = now;
        }

        private double _decayedTo = double.NegativeInfinity;

        public bool Stunned(double now) => now < StunnedUntil;

        public bool HeavyStunned(double now) => Heavy && now < StunnedUntil;

        public bool Primed(double threshold, MonsterRarity rarity) => threshold > 0 && Buildup >= threshold * PrimedShare(rarity);

        /// <summary>A hit: its stun damage builds up (none while heavy-stunned); a full build-up, or a crushing blow on a
        /// primed target, heavy-stuns and starts it again; else the light stun chance (rolled with <paramref name="roll"/>,
        /// called only for a chance strictly between 0 and 1) interrupts. A stun never shortens one in progress.
        /// <paramref name="canHeavyStun"/> false is a target immune to heavy stun (a player, <see cref="PlayerHeavyStunnable"/>):
        /// as the client's bar lambda it gains nothing and only the light stun is rolled. <paramref name="lightThreshold"/>
        /// (0: the threshold) is the light stun chance's own threshold (the player's grows with its recent stuns).</summary>
        public Outcome Hit(double stunDamage, double threshold, MonsterRarity rarity, int stunPercent, Func<double> roll, double now,
            bool canLightStun = true, double buildupScale = 1, bool canHeavyStun = true, double heavySeconds = HeavyStunSeconds,
            double lightSeconds = LightStunSeconds, double lightThreshold = 0)
        {
            if (threshold <= 0 || stunDamage <= 0) return Outcome.None;
            Decay(threshold, now);
            LastHit = now;
            if (HeavyStunned(now)) return Outcome.None;
            if (canHeavyStun)
            {
                bool primed = Primed(threshold, rarity);
                // The heavy stun bar gains the stun damage × buildupScale (wave 92: GameConstants HeavyStunDamageScale with
                // the client's bar); the light stun chance takes the stun damage itself.
                Buildup += stunDamage * buildupScale;
                if (Buildup >= threshold || primed && stunPercent >= CrushingStunPercent)
                {
                    Buildup = 0;
                    (StunnedUntil, Heavy) = (Math.Max(StunnedUntil, now + heavySeconds), true);
                    return Outcome.Heavy;
                }
            }
            double chance = canLightStun ? LightStunChance(stunDamage, lightThreshold > 0 ? lightThreshold : threshold) : 0;
            if (chance <= 0 || chance < 1 && roll() >= chance) return Outcome.None;
            if (now + lightSeconds <= StunnedUntil) return Outcome.None;
            (StunnedUntil, Heavy) = (now + lightSeconds, false);
            return Outcome.Light;
        }
    }
}
