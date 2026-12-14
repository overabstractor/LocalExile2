using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

/// <summary>The area's monsters fighting back (PORTING-POE2.md, wave 23): they chase the player (or one of its minions,
/// wave 51) within their aggro range and attack in reach; their hits take the player's life, and at 0 the player dies.</summary>
public sealed partial class InstanceSessionPoe2
{
    /// <summary>The 0x1c8 flags of the server's monster actions (PoE1's 0x0408). A chase is not one: PoE1's Move action
    /// (0x1c8 with skill 0x2909) left PoE2's monsters standing (live 2026-11-04). They chase with direction moves (0x64, as
    /// the player walks): the client walks them with its walk animation (live 2026-11-29); MoveTo (0x1e0) only glides.</summary>
    public const ushort MonsterActionFlags = 0x0408;

    /// <summary>How often a monster decides (seconds), and the cells its target must move before it re-orders a chase.</summary>
    public const double DecisionSeconds = 0.25;
    public const int RechaseCells = 3;

    /// <summary>Cells added to a monster's attack distance for its reach (the bodies' sizes), and to that again before a
    /// swing in progress misses a player who walked off.</summary>
    public const int ReachSlack = 2, DodgeSlack = 3;

    // Each monster's estimate (MonsterWalk: what the client walks from the server's moves) and fight state.
    private sealed class MonsterState
    {
        public required MonsterWalk Walk;
        public bool Aggro;
        public double NextDecision, FreeAt;
        // Who it goes for, who its swing in progress is at, and who hit it last (and when): a minion's id, null (or the
        // player's id for Grudge) for the player (InstanceSessionPoe2.Minions.cs).
        public uint? Target, SwingTarget, Grudge;
        public double GrudgeAt;
        public double? Hit;
        public (int X, int Y) SwingFrom;
        // The action in progress is a throw (its ranged attack) aimed at AimAt, not a swing.
        public bool Throw;
        public (int X, int Y) AimAt;
        // The swing on the animation clock (InstanceSessionPoe2.AnimationClock.cs): its clip's contact and length in
        // action time; Hit and FreeAt follow the clock's rate.
        public ActionClock? Clock;
        public double ClockContact, ClockDuration;
        // The action sequence of the swing or throw in progress (its 0x1c8's; its melee hit 0x1cd carries it).
        public ushort SwingSequence = NoActionSequence;
        public CombatMeasurementPoe2.Link? Trace;
        // The swing's hit on the player goes queued, two frames before its contact (MonsterHitSync).
        public bool HitQueued;
    }

    /// <summary>A factor on every monster's and minion's MovementSpeed (cells/s) for the server's estimate, to match the
    /// client's walk once measured (scripts/re/poe2/track_monsters.py); 1 = MovementSpeed as is.</summary>
    public double MonsterSpeedScale { get; set; } = 1;

    /// <summary>How often a walking monster's or minion's move is sent again as a correction (seconds; infinity: only
    /// on a turn, as before <see cref="MonsterWalk"/>).</summary>
    public double MonsterCorrectionSeconds { get; set; } = MonsterWalk.CorrectionSeconds;

    /// <summary>Called (under the session's lock) with a line for each move sent to a monster or minion and the estimate it
    /// starts: "move &lt;object id&gt; &lt;dx&gt;,&lt;dy&gt; at &lt;x&gt;,&lt;y&gt; pos &lt;x&gt;,&lt;y&gt; to &lt;x&gt;,&lt;y&gt; speed &lt;cells/s&gt; in &lt;seconds&gt;"
    /// (the Gateway logs it with Game_POE2_TRACE=1, for track_monsters.py's compare).</summary>
    public Action<string>? MonsterTrace { get; set; }

    // The 0x64 for an order of a monster's or minion's walk, traced.
    private byte[] SendWalk(uint id, MonsterWalk walk, MonsterWalk.Order order, double now)
    {
        if (MonsterTrace is { } trace)
        {
            var (px, py) = walk.Position(now);
            trace(FormattableString.Invariant(
                $"move {id} {order.Dx},{order.Dy} at {order.X},{order.Y} pos {px:0.##},{py:0.##} to {walk.To.X},{walk.To.Y} speed {walk.Speed:0.##} in {Math.Max(0, walk.Arrive - now):0.###}"));
        }
        return InstanceMovementPoe2.DirectionMoveEcho(id, order.Dx, order.Dy, order.X, order.Y);
    }

    // The body radius (cells) a route keeps clear beside it: half the variety's ObjectSize, at most 2 (a whole size kept
    // monsters out of the narrow ways they walk through).
    private static double BodyRadius(Poe2Monsters.Variety? v) => Math.Min(2, (v?.ObjectSize ?? 0) / 2.0);

    /// <summary>Seconds after the player enters the area before the monsters act (the client is still loading).</summary>
    public const double ArrivalSeconds = 2;

    private MonsterState[] _monsterStates = [];
    private int _playerLife, _playerEnergyShield;
    private double? _pausedAt;

    /// <summary>The player's current energy shield (the server's).</summary>
    public int PlayerEnergyShield { get { lock (_lock) return _playerEnergyShield; } }

    /// <summary>The energy shield's recharge: it starts this long after the last damage, then gains this share of the
    /// maximum per second: GameConstants BaseShieldRegenCooldownTimeMs 4000 and Character.ot
    /// energy_shield_recharge_rate_per_minute_% 750 (wave 104; the delay was 2 s, PoE1's). With Game_POE2_COMBAT_RULES
    /// energy_shield_delay_-% and energy_shield_recharge_rate_+% apply.</summary>
    public const double EnergyShieldRechargeDelay = Poe2CombatRules.EnergyShieldRechargeDelaySeconds,
        EnergyShieldRechargePerSecond = Poe2CombatRules.EnergyShieldRechargePerSecond;

    private double _lastHitAt = double.NegativeInfinity, _rechargeFrom;

    // The energy shield's recharge since the last tick: S→C 0x1cf on the shield pool, in whole points.
    private IEnumerable<byte[]> EnergyShieldTick(double now)
    {
        double start = _lastHitAt + RechargeDelay(now);
        if (_playerLife <= 0 || _playerEnergyShield >= _maximumEnergyShield || now < start) { _rechargeFrom = now; yield break; }
        double from = Math.Max(_rechargeFrom, start), rate = _maximumEnergyShield * EnergyShieldRechargePerSecond * RechargeFactor(now);
        if (rate <= 0) yield break;
        int gain = (int)((now - from) * rate);
        if (gain <= 0) yield break;
        _rechargeFrom = from + gain / rate;
        int before = _playerEnergyShield;
        _playerEnergyShield = Math.Min(_maximumEnergyShield, before + gain);
        measure?.Emit("pool", now, null, PlayerId, new { pool = "es", cause = "recharge", before, after = _playerEnergyShield,
            maximum = _maximumEnergyShield, rate, eligible = double.IsFinite(start) ? (double?)start : null, integrated_from = from,
            interruption = interruption?.Id });
        yield return InstanceCombatPoe2.LifeUpdate(PlayerId, _playerEnergyShield, InstanceCombatPoe2.EnergyShieldPool);
    }

    /// <summary>The player's current life (the server's).</summary>
    public int PlayerLife { get { lock (_lock) return _playerLife; } }

    private void InitMonsters()
    {
        _playerLife = _maximumLife;
        _playerEnergyShield = _maximumEnergyShield;
        _monsterStates = [.. _monsters.Select(m => new MonsterState
        {
            Walk = new MonsterWalk(m.Object.GridX, m.Object.GridY, Math.Max(1, m.Variety?.MovementSpeed ?? 1)),
        })];
    }

    // Monsters of a pack start deciding a little apart, so that they do not all swing on the same frame.
    private static double Stagger(int i) => i % 4 * DecisionSeconds;

    private void ArriveMonsters(double now)
    {
        for (int i = 0; i < _monsterStates.Length; i++) _monsterStates[i].NextDecision = now + ArrivalSeconds + Stagger(i);
        ArriveBosses();
        ArriveEmerge();     // after the bosses: they keep their own intro (InstanceSessionPoe2.Emerge.cs)
    }

    // While the client has the game paused (loading, the Esc menu) the monsters wait; on resume their timers move on by
    // the pause.
    private void PauseMonsters(bool paused, double now)
    {
        if (paused) { _pausedAt ??= now; return; }
        if (_pausedAt is not double at) return;
        _pausedAt = null;
        double d = now - at;
        foreach (var s in _monsterStates)
        {
            s.Walk.Shift(d);
            (s.NextDecision, s.FreeAt) = (s.NextDecision + d, s.FreeAt + d);
            if (s.Hit is double hit) s.Hit = hit + d;
            s.Clock?.Shift(d);
        }
        foreach (var shot in _monsterShots) shot.Release += d;
        ShiftMinions(d);
        ShiftSkillEngine(d);
    }

    /// <summary>Where the server estimates the i-th monster is at <paramref name="now"/>.</summary>
    public (int X, int Y) MonsterCell(int i, double now) => _monsterStates[i].Walk.Cell(now);

    /// <summary>The i-th monster's walk estimate (tests walk a monster without its AI).</summary>
    internal MonsterWalk MonsterWalkOf(int i) => _monsterStates[i].Walk;

    /// <summary>The same in fractional cells (a projectile's line is checked against it).</summary>
    public (double X, double Y) MonsterPosition(int i, double now) => _monsterStates[i].Walk.Position(now);

    private static double Distance((int X, int Y) a, (int X, int Y) b) =>
        Math.Sqrt((double)(a.X - b.X) * (a.X - b.X) + (double)(a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>A hit on the monster wakes it up (whatever its aggro range) and turns it on the hitter (the player, or the
    /// minion <paramref name="by"/>) for a while (<see cref="GrudgeSeconds"/>; the time is taken at its next decision).</summary>
    private void Provoke(int i, uint? by = null) =>
        (_monsterStates[i].Aggro, _monsterStates[i].Grudge, _monsterStates[i].GrudgeAt) = (true, by ?? PlayerId, double.NaN);

    private IEnumerable<byte[]> MonsterTick(double now)
    {
        if (_pausedAt is not null || HoldMonsters(now)) yield break;
        var player = Walk.Cell(now);
        foreach (var m in MonsterShotsTick(player, now)) yield return m;
        foreach (var m in EmergeTick(player, now)) yield return m;
        for (int i = 0; i < _monsters.Count; i++)
        {
            if (_monsterLife[i] <= 0 || WaitingToEmerge(i) || _monsters[i] is not { Variety: { } variety } monster) continue;
            // A monster with a kit throws its projectiles through it (InstanceSessionPoe2.MonsterSkills.cs, wave 96).
            var kit = KitOf(i);
            var (attack, ranged) = (monster.Attack, kit is null ? monster.Ranged : null);
            if (attack is null && ranged is null && kit is null) continue;
            var s = _monsterStates[i];
            RetimeSwing(i, now);
            // Frozen (InstanceSessionPoe2.SpellAilments.cs): it stands until it thaws.
            if (IsMonsterFrozen(i, now))
            {
                if (s.Walk.Stop(now) is { } frozen) yield return SendWalk(MonsterId(i), s.Walk, frozen, now);
                continue;
            }
            // A queued hit is decided and sent two frames before its contact (InstanceSessionPoe2.AnimationClock.cs).
            if (s.Hit is double hitAt && now >= hitAt - (s.HitQueued ? QueuedHitLeadSeconds : 0))
            {
                using var ancestry = measure?.Enter(s.Trace);
                s.Hit = null;
                if (s.Throw && ranged is not null) Throw(i, ranged, hitAt);
                else if (attack is not null)
                    foreach (var m in s.SwingTarget is uint minion ? MonsterHitMinion(i, attack, minion, now) : MonsterHit(i, attack, player, now, hitAt))
                        yield return m;
            }
            if (s.Walk.Tick(now) is { } arrived)
            {
                yield return SendWalk(MonsterId(i), s.Walk, arrived, now);
                foreach (var m in ResyncIfDrifted(i, now)) yield return m;
            }
            if (now < s.NextDecision || _playerLife <= 0) continue;
            s.NextDecision = now + DecisionSeconds;
            // A boss decides by its script (InstanceSessionPoe2.Bosses.cs, wave 75).
            if (_bosses.TryGetValue(i, out var boss))
            {
                foreach (var m in BossDecide(i, boss, variety, player, now)) yield return m;
                continue;
            }
            var at = MonsterCell(i, now);
            // The player or a minion (the nearest, or the one that hit it: InstanceSessionPoe2.Minions.cs); a ranged
            // monster's throw stays at the player.
            var foe = MonsterTarget(i, at, player, now);
            double d = Distance(at, foe), toPlayer = Distance(at, player);
            if (!s.Aggro && d > variety.MaxAgroRange) continue;
            if (!s.Aggro) foreach (var m in AlertMinions(i, now)) yield return m;
            s.Aggro = true;
            if (now < s.FreeAt) continue;                       // mid-swing
            if (kit is not null)
            {
                var (acted, kitSent) = KitDecide(i, kit, at, foe, player, now);
                foreach (var m in kitSent) yield return m;
                if (acted) continue;
            }
            if (attack is not null && MonsterSwingInRange(i, at, foe, s.Target, now))
            {
                if (s.Walk.Stop(now) is { } stop) yield return SendWalk(MonsterId(i), s.Walk, stop, now);
                foreach (var m in ResyncIfDrifted(i, now)) yield return m;
                (s.SwingFrom, s.Throw) = (at, false);
                s.SwingTarget = s.Target;
                // At the swing's contact (its melee trail; live 2026-11-29 the half-way point was ~0.6 s late), else half-way.
                // Temporal Chains slows its actions (InstanceSessionPoe2.Curses.cs).
                double slow = MonsterActionSpeed(i, now);
                s.SwingSequence = NextActionSequence(MonsterId(i));
                s.Trace = measure?.Emit("monster_action", now, MonsterId(i), s.Target ?? PlayerId,
                    new { sequence = s.SwingSequence }, attack.SkillId, action: true);
                s.HitQueued = false;
                if (ClockedHit(monster, AnimationKeyOf(monster, variety.AttackEffect), at, foe, attack.AttackMs, melee: true,
                        s.SwingSequence) is { } clocked)
                {
                    // The clip the client plays: its contact and its length, at the monster's action speed.
                    (s.Clock, s.ClockContact, s.ClockDuration) = (new ActionClock(now, slow), clocked.Contact, clocked.Duration);
                    s.Hit = s.Clock.Deadline(clocked.Contact);
                    s.FreeAt = s.NextDecision = s.Clock.Deadline(clocked.Duration);
                    s.HitQueued = QueuesHit(i, clocked.Queueable, s.Target);
                }
                else
                {
                    // A gap of the clock (logged once): the averaged contactMs of monster_varieties.py, else half-way.
                    s.Clock = null;
                    s.Hit = now + (attack.ContactMs > 0 ? attack.ContactMs / 1000.0 : attack.AttackMs / 1000.0 * ContactPoint) / slow;
                    s.FreeAt = s.NextDecision = now + attack.AttackMs / 1000.0 / slow;
                }
                yield return InstanceSkillsPoe2.ActionStarted(MonsterId(i), at.X, at.Y, foe.X, foe.Y,
                    attack.SkillId, MonsterActionFlags, s.Target ?? PlayerId, s.SwingSequence);
                if (s.Target is null) foreach (var m in AlertMinions(i, now)) yield return m;
                continue;
            }
            // In range of its projectile with a clear line: it stops where it is and throws at the player's cell (a
            // ranged monster keeps its distance; only a player in melee reach gets its melee).
            if (ranged is not null && toPlayer <= ranged.Reach && ShotLineClear(at, player))
            {
                if (s.Walk.Stop(now) is { } stop) yield return SendWalk(MonsterId(i), s.Walk, stop, now);
                foreach (var m in ResyncIfDrifted(i, now)) yield return m;
                (s.SwingFrom, s.AimAt, s.Throw, s.HitQueued) = (at, player, true, false);
                // The shot leaves at the throw's contact (the clip's "contact" event), else half-way.
                double slowThrow = MonsterActionSpeed(i, now);
                s.SwingSequence = NextActionSequence(MonsterId(i));
                s.Trace = measure?.Emit("monster_action", now, MonsterId(i), PlayerId,
                    new { sequence = s.SwingSequence }, ranged.SkillId, action: true);
                if (variety.Ranged is { } shot
                    && ClockedAction(monster, AnimationKeyOf(monster, shot.Effect), at, player, ranged.AttackMs, melee: false,
                        s.SwingSequence) is { } clocked)
                {
                    (s.Clock, s.ClockContact, s.ClockDuration) = (new ActionClock(now, slowThrow), clocked.Contact, clocked.Duration);
                    s.Hit = s.Clock.Deadline(clocked.Contact);
                    s.FreeAt = s.NextDecision = s.Clock.Deadline(clocked.Duration);
                }
                else
                {
                    s.Clock = null;
                    s.Hit = now + (ranged.ContactMs > 0 ? ranged.ContactMs / 1000.0 : ranged.AttackMs / 1000.0 * ContactPoint) / slowThrow;
                    s.FreeAt = s.NextDecision = now + ranged.AttackMs / 1000.0 / slowThrow;
                }
                yield return InstanceSkillsPoe2.ActionStarted(MonsterId(i), at.X, at.Y, player.X, player.Y,
                    ranged.SkillId, MonsterActionFlags, RangedTargetsPlayer ? PlayerId : null, s.SwingSequence);
                continue;
            }
            // Chase: with the walk map, the next leg of a route round the walls (GridPath, keeping the body clear of them),
            // planned again at every decision; without it, to the edge of its reach on the line to the player. The goal
            // is moved round the player off the other monsters' (the server's AI; the client does not keep them apart). A
            // ranged monster out of range walks only into it (ShotApproach of its range); in range with the line blocked, on
            // towards the player.
            bool intoRange = ranged is not null && toPlayer > ranged.Reach;
            double stopAt = intoRange ? ranged!.Reach * ShotApproach : attack is null ? 1 : MonsterReach(i, s.Target) - 1;
            var chased = intoRange ? player : foe;
            var goal = intoRange ? player : ChaseGoal(i, at, foe, now);
            double dc = Distance(at, chased);
            (int X, int Y) target;
            if (_walkable is { } walkable)
                target = ChaseStep(i, walkable, at, goal, goal == chased ? stopAt : 0);
            else
            {
                double share = goal == chased ? (dc - stopAt) / dc : 1;
                target = ((int)Math.Round(at.X + (goal.X - at.X) * share), (int)Math.Round(at.Y + (goal.Y - at.Y) * share));
            }
            // Chill (K1) and Temporal Chains (K3) both slow the walk.
            s.Walk.Speed = Math.Max(1, variety.MovementSpeed) * MonsterSpeedScale * (1 - MonsterChillSlow(i, now)) * MonsterActionSpeed(i, now);
            if (s.Walk.Go(target, now, MonsterCorrectionSeconds) is { } order) yield return SendWalk(MonsterId(i), s.Walk, order, now);
        }
        foreach (var m in AggroStepTick()) yield return m;
    }

    // Where the i-th monster heads for: the player, or, when another live monster's goal already lies where this one
    // would stop (their bodies overlapping), a point at the same distance turned round the player, the nearest free one.
    // This spread is the server's own AI (the official one is not in the client); the client itself lets monsters
    // overlap (PORTING-POE2.md, "Monster bodies on the client").
    private (int X, int Y) ChaseGoal(int i, (int X, int Y) at, (int X, int Y) player, double now)
    {
        double d = Distance(at, player), reach = MonsterReach(i) - 1;
        if (d <= 0 || d > reach + SpreadCells) return player;
        int size = _monsters[i].Variety?.ObjectSize ?? 0;
        double ax = (at.X - player.X) / d, ay = (at.Y - player.Y) / d;
        foreach (int degrees in (int[])[0, 30, -30, 60, -60, 90, -90])
        {
            double r = degrees * Math.PI / 180, cx = ax * Math.Cos(r) - ay * Math.Sin(r), cy = ax * Math.Sin(r) + ay * Math.Cos(r);
            var stop = ((int)Math.Round(player.X + cx * reach), (int)Math.Round(player.Y + cy * reach));
            if (_walkable is { } walkable && !walkable(stop.Item1, stop.Item2)) continue;
            bool free = true;
            for (int j = 0; j < _monsters.Count && free; j++)
            {
                if (j == i || _monsterLife[j] <= 0 || !_monsterStates[j].Aggro) continue;
                double apart = (size + (_monsters[j].Variety?.ObjectSize ?? 0)) / 2.0 + 1;
                free = Distance(stop, _monsterStates[j].Walk.To) >= apart && Distance(stop, MonsterCell(j, now)) >= apart;
            }
            if (free) return degrees == 0 ? player : stop;
        }
        return player;
    }

    /// <summary>Within this many cells beyond its reach a monster picks a free place round the player (ChaseGoal).</summary>
    public const double SpreadCells = 8;

    // Resurrect at Checkpoint, as PoE1's server: the death screen hidden, back to full life beside the checkpoint
    // activated or passed last (RespawnCell), else where the player entered the area (life from 0 runs the client's
    // revive, then the teleport), and the monsters calm down and heal (PoE keeps the instance).
    private IReadOnlyList<byte[]> Resurrect(double now)
    {
        _playerLife = _maximumLife;
        _playerEnergyShield = _maximumEnergyShield;
        var (rx, ry) = RespawnCell();
        Walk.Place(rx, ry, now);
        var sent = new List<byte[]>
        {
            InstanceCombatPoe2.DeathScreen(InstanceCombatPoe2.HideDeathScreen),
            InstanceCombatPoe2.LifeUpdate(PlayerId, _playerLife),
            InstanceMovementPoe2.Teleport(PlayerId, rx, ry),
        };
        if (_maximumEnergyShield > 0) sent.Insert(2, InstanceCombatPoe2.LifeUpdate(PlayerId, _playerEnergyShield, InstanceCombatPoe2.EnergyShieldPool));
        int manaBefore = _playerMana;
        sent.AddRange(RefillFlasks());
        // Wave 107: the mana refilled above reaches the client too (it was set on the server only).
        if (_playerMana != manaBefore) sent.Add(InstanceCombatPoe2.LifeUpdate(PlayerId, _playerMana, InstanceCombatPoe2.ManaPool));
        ClearPlayerAilments();
        _monsterShots.Clear();
        // A few seconds of peace, as on entering an area: the pack that killed the player is still round the checkpoint.
        if (WaitForClient) _clientReadyAt = now + 1;
        // The bosses' fights start again (back to their spawn, the bar hidden: InstanceSessionPoe2.Bosses.cs).
        sent.AddRange(ResetBosses(now));
        for (int i = 0; i < _monsters.Count; i++)
        {
            var s = _monsterStates[i];
            (s.Aggro, s.Hit, s.FreeAt, s.Throw, s.Target, s.SwingTarget, s.Grudge, s.Clock) = (false, null, now, false, null, null, null, null);
            if (s.Walk.Stop(now) is { } stop) sent.Add(SendWalk(MonsterId(i), s.Walk, stop, now));
            s.NextDecision = now + ArrivalSeconds + Stagger(i);
            int full = (int)_monsters[i].Object.Life;
            if (_monsterLife[i] <= 0 || _monsterLife[i] == full) continue;
            _monsterLife[i] = full;
            sent.Add(InstanceCombatPoe2.LifeUpdate(MonsterId(i), full));
        }
        return sent;
    }

    // The swing lands if the player is still in reach: the damage roll off the player's life (S→C 0x1cf on the player).
    private IEnumerable<byte[]> MonsterHit(int i, World.Poe2Monsters.Attack attack, (int X, int Y) player, double now, double strikeAt)
    {
        if (_playerLife <= 0 || Distance(_monsterStates[i].SwingFrom, player) > MonsterReach(i) + DodgeSlack) return [];
        return MeleeHitOnPlayer(i, _monsterStates[i].SwingFrom, player, DamagePlayer(Weakened(i, attack, now), now, i),
            queued: _monsterStates[i].HitQueued, strikeAt: strikeAt);
    }

    /// <summary>Whether a monster's melee hit on the player also sends the action hit (S→C 0x1cd from the monster), which
    /// plays the hit's sound and flinch on the player, as the monsters' shots do (env Game_POE2_MONSTER_HIT_EVENT=0 turns
    /// it off). Without it only the life update (0x1cf) told the client.</summary>
    public static bool MonsterHitEvent { get; set; } = Environment.GetEnvironmentVariable("Game_POE2_MONSTER_HIT_EVENT") != "0";

    // The action hit before the damage, when the hit landed (not evaded or blocked: DamagePlayer then sends nothing).
    // Queued (MonsterHitSync), the client holds it for the swing's own contact frame, and the damage's messages wait for
    // the server's strike (`strikeAt`, DeferredDamage).
    private IEnumerable<byte[]> MeleeHitOnPlayer(int i, (int X, int Y) from, (int X, int Y) player, IEnumerable<byte[]> damage,
        bool queued = false, double? strikeAt = null)
    {
        var sent = DamageCarryingStun(damage);
        if (MonsterHitEvent && sent.Count > 0)
        {
            // The hit carries the stun the damage put on the player (InstanceSessionPoe2.Stun.cs) and the swing's own
            // action sequence (real monster sequences, Game_POE2_ACTION_SEQUENCES).
            var sequence = MeleeHitSequence(i);
            bool held = queued && sequence is not null;
            var hit = CarryPlayerStun(InstanceSkillsPoe2.ActionHit(MonsterId(i), PlayerId, InstanceSkillsPoe2.MeleeHitFlags,
                InstanceSkillsPoe2.HitAngle(player.X - from.X, player.Y - from.Y), sequence: sequence,
                applyNow: !held)).ToList();
            if (held && DeferredDamage && strikeAt is double strike)
            {
                var later = sent;
                Schedule(strike - DeferredDamageLeadSeconds, _ => RefreshPlayerPools(later));
                return hit;
            }
            sent.InsertRange(0, hit);
        }
        return sent;
    }

    /// <summary>
    /// Whether the damage of a queued monster hit (the player's life and energy shield updates, the ailments, the death
    /// screen) waits for the strike instead of going with the hit two frames before it (env
    /// Game_POE2_MONSTER_HIT_DAMAGE_AT_STRIKE=0: with the hit, as before). The life update cannot ride in the hit: the
    /// 0x1cd carries no amount (reader 0x1419a3de0: flags, kind, sequence, index, part, miss, target, build-ups), and the
    /// 0x1cf handler (0x141d9c120 → 0x141d965e0) sets the pool when it is read, whatever hits are queued. So the life
    /// update sent with a queued hit dropped the life two frames before the strike. It now goes
    /// <see cref="DeferredDamageLeadSeconds"/> before the server's strike. A swing the client first walked into range
    /// still strikes later than that: the server cannot see the walk (PORTING-POE2.md, "Monster hits on the client's
    /// contact frame").
    /// </summary>
    public static bool DeferredDamage { get; set; } = Environment.GetEnvironmentVariable("Game_POE2_MONSTER_HIT_DAMAGE_AT_STRIKE") != "0";

    /// <summary>How long before the server's strike a queued hit's damage goes (seconds): one server frame. The client's
    /// clip runs ahead of the server's count from the 0x1c8 by up to a client frame (it already advances in the frame that
    /// reads the 0x1c8, and an event fires in the frame whose advance crosses it: live 2026-12-01 contact events 0–28 ms
    /// before their clip time), so the server frame before the strike's is read in the client's strike frame.
    /// scripts/re/poe2/monster_hit_sync_check.py on logs/combat-client-20261201b.log, swings started at once: the life read
    /// 0–18 ms after the client's contact or sweep (n 6; hit-timing-session3 −3 to −2 ms, n 2), where the strike's own
    /// frame was 31–51 ms after it and the hit's, two frames ahead, 15–35 ms before.</summary>
    public const double DeferredDamageLeadSeconds = FrameMs / 1000.0;

    // The deferred damage messages with the player's life and energy shield updates taken at the time they go out (a
    // later hit may have changed them since the damage was decided).
    internal IEnumerable<byte[]> RefreshPlayerPools(List<byte[]> messages)
    {
        var life = InstanceCombatPoe2.LifeUpdate(PlayerId, 0);
        var shield = InstanceCombatPoe2.LifeUpdate(PlayerId, 0, InstanceCombatPoe2.EnergyShieldPool);
        foreach (var m in messages)
            yield return SamePoolUpdate(m, life) ? InstanceCombatPoe2.LifeUpdate(PlayerId, _playerLife)
                : SamePoolUpdate(m, shield) ? InstanceCombatPoe2.LifeUpdate(PlayerId, _playerEnergyShield, InstanceCombatPoe2.EnergyShieldPool)
                : m;
    }

    // Whether `m` is a 0x1cf of the same object and pool as `template` (the bytes before the value: id, object, header,
    // flags and pool, reason).
    private static bool SamePoolUpdate(byte[] m, byte[] template) =>
        m.Length >= LifeUpdateHeader && template.Length >= LifeUpdateHeader && m.AsSpan(0, LifeUpdateHeader).SequenceEqual(template.AsSpan(0, LifeUpdateHeader));

    // InstanceCombatPoe2.LifeUpdate's bytes before the compact value: u16 id, u32 object, u32, u8, u16, u8 flags | pool, u8 reason.
    private const int LifeUpdateHeader = 2 + 4 + 4 + 1 + 2 + 1 + 1;

    /// <summary>A ranged monster out of its range walks until the player is this share of its range away.</summary>
    public const double ShotApproach = 0.8;

    /// <summary>Cells a monster's shot flies past its range before it is dropped (it does not stop at the aimed cell).</summary>
    public const double ShotOvershootCells = 10;

    /// <summary>The 0x1cd flags of a monster's projectile hit: a hit that dealt damage, from the main hand (PoE1's Sand
    /// Spitter hits were 0x4201 on the official servers, ranged-monster-actions-port.md).</summary>
    public const ushort MonsterShotHitFlags = InstanceSkillsPoe2.MeleeHitFlags;

    /// <summary>Whether a monster's throw names the player as its target object (0x1c8 flag 0x80). Off by default: the
    /// throw goes at the player's cell when it starts, the line the server checks, so a player who walks off it is
    /// missed. Env Game_POE2_RANGED_TARGET=1 turns it on, to compare live in case the client then aims the shot at the
    /// player's place at its release instead.</summary>
    public static bool RangedTargetsPlayer { get; set; } = Environment.GetEnvironmentVariable("Game_POE2_RANGED_TARGET") == "1";

    // A monster's projectile on its way: it left (X, Y) at Release along (Ux, Uy) and is checked up to Flown cells.
    // Sequence: the 0x1c8 sequence of the action that fired it, which its hit names (MonsterProjectileHit).
    private sealed class MonsterShot
    {
        public required int Monster;
        public required World.Poe2Monsters.Attack Attack;
        public required double X, Y, Ux, Uy, Length;
        public double Release, Flown;
        public ushort Sequence = NoActionSequence;
        public CombatMeasurementPoe2.Link? Trace;
        // The client's flight (Poe2MonsterVolley): the cells it steps into, each at Release + its time, the next to test,
        // its row's CollisionRadius and its detached clone (2 + its place in the volley). Null: the earlier line.
        public World.Poe2MonsterVolley.Flight? Flight;
        public int NextCell, CollisionRadius;
    }

    /// <summary>The flights the last monster volley released (tests, logs).</summary>
    internal IReadOnlyList<World.Poe2MonsterVolley.Flight> LastMonsterVolley { get; private set; } = [];

    /// <summary>
    /// A monster's volley at its release (the contact of its action, <paramref name="release"/>): each projectile of the
    /// client's volley (<see cref="World.Poe2MonsterVolley.Fly"/>) becomes a shot that steps its cells and strikes the
    /// player if it touches the player's cell when it gets there. False when the projectile has no volley (a boss script's
    /// own shot) or the flight is off: the caller flies the earlier line.
    /// </summary>
    private bool LaunchVolley(int i, World.Poe2Monsters.Attack attack, (int X, int Y) from, (int X, int Y) aim, double release,
        ushort sequence, CombatMeasurementPoe2.Link? trace = null)
    {
        if (!World.Poe2MonsterVolley.Enabled || attack.Projectile?.Volley is not { } volley) return false;
        if (volley.NeedsContact)
            World.Poe2AnimationClips.NoteGap($"monster {_monsters[i].VarietyId} {attack.Projectile.Id} contact position",
                "the monster clips carry no contact position: the projectiles start 30 units ahead of the monster's cell (Poe2MonsterVolley)");
        var flights = volley.Fly(from, aim);
        LastMonsterVolley = flights;
        foreach (var f in flights)
            _monsterShots.Add(new MonsterShot
            {
                Monster = i, Attack = attack, X = from.X, Y = from.Y, Ux = 0, Uy = 0, Length = 0, Release = release,
                Sequence = sequence, Trace = trace, Flight = f, CollisionRadius = volley.CollisionRadius,
            });
        return true;
    }

    // A client-flown shot since the last tick: each cell it has reached by now, in order, unless a wall (the walk map
    // standing in for the projectile layer) stops it before it enters; a cell whose touch test holds against the player's
    // cell at that moment strikes the player (Poe2Projectiles.Touches with the player's body). Done at a hit, a wall or
    // its last cell; `hitAt` the moment it struck.
    private (bool Done, double? HitAt) StepShot(MonsterShot shot, double now)
    {
        var f = shot.Flight!;
        for (; shot.NextCell < f.Cells.Count; shot.NextCell++)
        {
            double t = shot.Release + f.Times[shot.NextCell];
            if (t > now) return (false, null);
            var cell = f.Cells[shot.NextCell];
            if (_walkable is { } walkable && !walkable(cell.X, cell.Y)) return (true, null);
            if (Poe2Projectiles.Touches(cell, shot.CollisionRadius, Walk.Cell(t), World.Poe2MonsterVolley.PlayerSize)) return (true, t);
        }
        return (true, null);
    }

    /// <summary>
    /// The action hit (0x1cd) of a monster's projectile on the player: bound to the projectile's owner on the client, the
    /// first detached clone (<see cref="InstanceSkillsPoe2.FirstDetachedClone"/>) of the action that fired it, by that
    /// action's 0x1c8 sequence (kind 0x31). The client's projectile action (ProjectileAction OnContact 0x141b190f0, reached
    /// through the contact event 0x141a48fd0 → vtable +0x7b8) clones itself at the release and detaches the clone, which
    /// owns the client-drawn projectile (Metadata/Projectiles/Projectile.ot: BaseEvents no_serialise, never sent by a
    /// server); a hit naming it plays with that action (its stats, hit events, the projectile's impact), one without a
    /// sequence with no action at all. GGG's server did the same for a monster's projectile: PoE1 live 2026-10-30, every
    /// Sand Spitter mortar hit was kind 3 with skill index 2 and the sequence of the spit that fired it
    /// (Agents/docs/dev/ranged-monster-actions-port.md). Without a sequence of its own (0xffff, Game_POE2_ACTION_SEQUENCES=0)
    /// or with <see cref="ProjectileHitAction"/> off, the plain kind 0x01 hit as before.
    /// </summary>
    /// <remarks>A volley's k-th projectile is the k-th clone (<paramref name="clone"/> = 2 + k, 0x141b2ba50 from the cast's
    /// counter 0x14142b780), so its hit names that clone.</remarks>
    private byte[] MonsterProjectileHit(int monster, ushort sequence, byte angle, byte clone = InstanceSkillsPoe2.FirstDetachedClone) =>
        ProjectileHitAction && sequence != NoActionSequence
            ? InstanceSkillsPoe2.ActionHit(MonsterId(monster), PlayerId, MonsterShotHitFlags, angle, sequence, clone)
            : InstanceSkillsPoe2.ActionHit(MonsterId(monster), PlayerId, MonsterShotHitFlags, angle, sequence: null);

    private readonly List<MonsterShot> _monsterShots = [];

    // The throw's release: the shot leaves the monster's cell towards the cell it was aimed at, as far as the range and a
    // little more.
    private void Throw(int i, World.Poe2Monsters.Attack ranged, double release)
    {
        var s = _monsterStates[i];
        var trace = measure?.Emit("release", release, MonsterId(i), PlayerId, new { s.AimAt, ranged.EffectsPerLevelRow });
        // The client's flight (Poe2MonsterVolley), from the cell the throw started at towards the cell it aimed at.
        if (LaunchVolley(i, ranged, s.SwingFrom, s.AimAt, release, s.SwingSequence, trace)) return;
        double dx = s.AimAt.X - s.SwingFrom.X, dy = s.AimAt.Y - s.SwingFrom.Y, length = Math.Sqrt(dx * dx + dy * dy);
        if (length == 0) (dx, dy, length) = (0, 1, 1);
        _monsterShots.Add(new MonsterShot
        {
            Monster = i, Attack = ranged, X = s.SwingFrom.X, Y = s.SwingFrom.Y, Ux = dx / length, Uy = dy / length,
            Length = ranged.Reach + ShotOvershootCells, Release = release, Sequence = s.SwingSequence,
            Trace = trace,
        });
    }

    // The shots' flight since the last tick: each strikes the player when its path passes within its width of the
    // player's cell, stops at a wall (an unwalkable cell), and is dropped past its length. A hit is the action hit from
    // the monster (0x1cd, applied at once: the throw's action may be over) and the damage.
    private IEnumerable<byte[]> MonsterShotsTick((int X, int Y) player, double now)
    {
        if (_playerLife <= 0) { _monsterShots.Clear(); yield break; }
        for (int k = 0; k < _monsterShots.Count; k++)
        {
            var shot = _monsterShots[k];
            if (shot.Flight is { } flight)
            {
                // The client's flight: the damage when (and only if) the projectile reaches the player.
                var (finished, hitAt) = StepShot(shot, now);
                if (!finished) continue;
                _monsterShots.RemoveAt(k--);
                if (hitAt is not double at) continue;
                using var flown = measure?.Enter(shot.Trace);
                var p = Walk.Cell(at);
                byte facing = InstanceSkillsPoe2.HitAngle(p.X - flight.Start.X, p.Y - flight.Start.Y);
                foreach (var m in HitOnPlayer(MonsterProjectileHit(shot.Monster, shot.Sequence, facing, flight.CloneIndex),
                    DamagePlayer(Weakened(shot.Monster, shot.Attack, now), now, shot.Monster))) yield return m;
                if (_playerLife <= 0) { _monsterShots.Clear(); yield break; }
                continue;
            }
            var projectile = shot.Attack.Projectile!;
            double reach = Math.Min(shot.Length, (now - shot.Release) * projectile.CellsPerSecond);
            bool done = reach >= shot.Length, struck = false;
            for (double along = shot.Flown; along <= reach; along = along >= reach ? double.PositiveInfinity : Math.Min(reach, along + FlightStep))
            {
                double bx = shot.X + shot.Ux * along, by = shot.Y + shot.Uy * along;
                if (along >= 1 && _walkable is { } walkable && !walkable((int)Math.Round(bx), (int)Math.Round(by))) { done = true; break; }
                if ((player.X - bx) * (player.X - bx) + (player.Y - by) * (player.Y - by) <= projectile.Width * projectile.Width)
                {
                    (done, struck) = (true, true);
                    break;
                }
            }
            shot.Flown = reach;
            if (!done) continue;
            _monsterShots.RemoveAt(k--);
            if (!struck) continue;
            using var shotSource = measure?.Enter(shot.Trace);
            byte angle = InstanceSkillsPoe2.HitAngle((int)Math.Round(player.X - shot.X), (int)Math.Round(player.Y - shot.Y));
            foreach (var m in HitOnPlayer(MonsterProjectileHit(shot.Monster, shot.Sequence, angle),
                DamagePlayer(Weakened(shot.Monster, shot.Attack, now), now, shot.Monster))) yield return m;
            if (_playerLife <= 0) { _monsterShots.Clear(); yield break; }
        }
    }

    // Whether a shot from `from` reaches `to` without crossing an unwalkable cell (true without a walk map).
    private bool ShotLineClear((int X, int Y) from, (int X, int Y) to)
    {
        if (_walkable is not { } walkable) return true;
        double d = Distance(from, to);
        for (double along = 1; along < d; along += FlightStep)
            if (!walkable((int)Math.Round(from.X + (to.X - from.X) * along / d), (int)Math.Round(from.Y + (to.Y - from.Y) * along / d)))
                return false;
        return true;
    }

    // A monster's hit on the player: the damage roll off the energy shield, then life (S→C 0x1cf on the player), and the
    // death screen at 0. With the i-th monster as the attacker (`monster`), the hit has its types and ailments
    // (InstanceSessionPoe2.PlayerAilments.cs, Game_POE2_PLAYER_AILMENTS).
    private IEnumerable<byte[]> DamagePlayer(World.Poe2Monsters.Attack attack, double now, int monster = -1)
    {
        int rolled = _random.Next(attack.MinimumDamage, attack.MaximumDamage + 1);
        // Wave 104 (Game_POE2_COMBAT_RULES): an evaded or blocked hit deals nothing.
        uint? actor = monster < 0 ? null : MonsterId(monster);
        using var hit = measure?.Enter(measure.Emit("hit", now, actor, PlayerId, new { rolled, minimum = attack.MinimumDamage,
            maximum = attack.MaximumDamage, attack.EffectsPerLevelRow }, attack.SkillId));
        LastDefence = CombatRules ? AvoidHit(monster, now) : DefenceOutcome.Hit;
        measure?.Emit("defence_outcome", now, actor, PlayerId, new { outcome = LastDefence.ToString() });
        if (LastDefence != DefenceOutcome.Hit) yield break;
        // The energy shield takes the hit first, the rest goes to life.
        int damage = PlayerHitTaken(monster, attack, rolled, now);
        measure?.Emit("mitigation", now, actor, PlayerId, new { damage,
            raw = _playerHitRaw.Select(p => new { type = p.Type.ToString(), p.Amount }).ToArray(),
            mitigated = _playerHitParts.Select(p => new { type = p.Type.ToString(), p.Amount }).ToArray() });
        if (measure?.Detail(actor, PlayerId, measure.Current?.Skill) == true && CombatRules)
            measure.Emit("defences", now, actor, PlayerId, new { armour = PlayerArmour(now), evasion = PlayerEvasion(now),
                block = PlayerBlockChance(now), resistances = Enum.GetValues<Poe2DamageType>().ToDictionary(t => t.ToString(), t => PlayerResistanceLocked(t, now)),
                player_buffs = BuffsOn(PlayerId), stats = new Dictionary<string, int>(CombatStatsLocked(now)) });
        int shield = Math.Min(damage, _playerEnergyShield);
        _lastHitAt = now;
        interruption = measure?.Emit("recharge_reset", now, null, PlayerId, new { shield_before = _playerEnergyShield });
        if (shield > 0)
        {
            _playerEnergyShield -= shield;
            measure?.Emit("pool", now, null, PlayerId, new { pool = "es", cause = "damage", before = _playerEnergyShield + shield, after = _playerEnergyShield, maximum = _maximumEnergyShield });
            yield return InstanceCombatPoe2.LifeUpdate(PlayerId, _playerEnergyShield, InstanceCombatPoe2.EnergyShieldPool);
        }
        if (damage == shield)
        {
            foreach (var m in AilmentsOnPlayer(now)) yield return m;
            yield break;
        }
        int before = _playerLife;
        _playerLife = Math.Max(0, _playerLife - (damage - shield));
        measure?.Emit("pool", now, null, PlayerId, new { pool = "life", cause = "damage", before, after = _playerLife, maximum = _maximumLife });
        yield return InstanceCombatPoe2.LifeUpdate(PlayerId, _playerLife);
        if (_playerLife > 0)
        {
            // A big hit stuns the player (InstanceSessionPoe2.Stun.cs, Game_POE2_STUN), its types inflict their ailments.
            foreach (var m in StunPlayer(damage, attack, now)) yield return m;
            foreach (var m in AilmentsOnPlayer(now)) yield return m;
            yield break;
        }
        _attack = null;
        yield return InstanceCombatPoe2.DeathScreen();
    }
}
