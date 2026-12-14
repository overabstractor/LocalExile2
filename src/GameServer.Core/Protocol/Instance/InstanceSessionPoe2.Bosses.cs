using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

/// <summary>
/// The boss framework (PORTING-POE2.md, wave 75; <c>bosses/B0-framework.md</c>): every monster of the area that is a boss of
/// <see cref="BossTable"/> (data/poe2/bosses.json) fights by its <see cref="BossScriptPoe2"/> (the registry's, else
/// <see cref="BossScriptPoe2.FromData"/>) instead of the generic swing: the start (its trigger, intro action and the big
/// life bar, BossBase.ot's <c>boss_life_bar</c> shared state), its phases by life, a weighted pick of its moves with
/// cooldowns and ranges, the moves' hits after their telegraph time, its adds (pre-placed dormant monsters woken), the
/// arena's reset, and its death (the kill quest flags, <c>dead</c>, the boss drop). The Gateway gives a session the table
/// only with <c>Game_POE2_BOSSES=1</c>.
/// </summary>
public sealed partial class InstanceSessionPoe2
{
    // ---- The registry ------------------------------------------------------------------------------------------------

    /// <summary>The boss scripts, built once from each agent's partial method (B1 Act 1, B2 Acts 2â€“3, B3 Act 4,
    /// the interludes, the trials and the endgame).</summary>
    public static BossRegistryPoe2 BossScripts { get; } = BuildBossScripts();

    static BossRegistryPoe2 BuildBossScripts()
    {
        var registry = new BossRegistryPoe2();
        RegisterAct1Bosses(registry);
        RegisterAct2And3Bosses(registry);
        RegisterLateBosses(registry);
        return registry;
    }

    static partial void RegisterAct1Bosses(BossRegistryPoe2 registry);       // B1
    static partial void RegisterAct2And3Bosses(BossRegistryPoe2 registry);   // B2
    static partial void RegisterLateBosses(BossRegistryPoe2 registry);       // B3

    // Per-session scripts that win over the registry's (tests, live experiments).
    private readonly Dictionary<string, BossScriptPoe2> _bossOverrides = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gives this session a script for a variety, in place of the registry's (tests, live experiments). Set
    /// before the player enters the world.</summary>
    public void OverrideBoss(string varietyId, BossScriptPoe2 script) { lock (_lock) _bossOverrides[varietyId] = script; }

    /// <summary>The bosses the session knows (data/poe2/bosses.json); <see cref="Poe2Bosses.Empty"/>: no boss framework,
    /// every monster fights generically.</summary>
    public Poe2Bosses BossTable { get; init; } = Poe2Bosses.Empty;

    /// <summary>Called (under the session's lock) with a boss's variety Id when it dies (the Gateway remembers the kill for
    /// the instance).</summary>
    public Action<string>? OnBossKilled { get; init; }

    /// <summary>The script a variety fights with: the session's override, the registry's, else its data's; null when it
    /// is no boss of <see cref="BossTable"/>.</summary>
    public BossScriptPoe2? ScriptFor(string varietyId) =>
        _bossOverrides.TryGetValue(varietyId, out var own) ? own
        : BossScripts.Find(varietyId) ?? (BossTable.Find(varietyId) is { } b ? BossScriptPoe2.FromData(b) : null);

    // ---- State -------------------------------------------------------------------------------------------------------

    private sealed class BossState
    {
        public required BossScriptPoe2 Script;
        public required Poe2Bosses.Boss? Data;
        public required (int X, int Y) Spawn;
        public MonsterObjectPoe2 Object = null!;
        // The object as the client created it (its start states): a reset sets every shared state back to it.
        public MonsterObjectPoe2 Initial = null!;
        public bool Fighting, Dead;
        public int Phase;
        public int? PendingPhase;
        public double UntargetableUntil = double.NegativeInfinity, OutSince = double.NaN;
        public readonly Dictionary<BossMovePoe2, double> Ready = [];
        public BossMoveCastPoe2? Current;
        // Bumped by a reset: a hit or a script step scheduled in an earlier attempt finds it changed and does nothing.
        public int Attempt;
        // The monsters this fight woke (summons, a hand-over): a reset puts the living ones back (dormant, removed).
        public readonly List<int> Woken = [];
        // The fight left the stance the variety is created in (its intro stance change was sent).
        public bool LeftCreationStance;
    }

    private readonly Dictionary<int, BossState> _bosses = [];
    private bool[] _dormant = [];

    /// <summary>Whether the i-th monster is a boss the framework runs.</summary>
    public bool IsBoss(int i) { lock (_lock) return _bosses.ContainsKey(i); }

    /// <summary>The i-th boss's phase (0-based), or -1.</summary>
    public int BossPhase(int i) { lock (_lock) return _bosses.TryGetValue(i, out var b) ? b.Phase : -1; }

    /// <summary>Whether the i-th boss's fight has started.</summary>
    public bool BossFighting(int i) { lock (_lock) return _bosses.TryGetValue(i, out var b) && b.Fighting; }

    /// <summary>A shared state of the i-th boss as the server has it, or null.</summary>
    public int? BossStateValue(int i, string state) { lock (_lock) return _bosses.TryGetValue(i, out var b) ? b.Object.State(state) : null; }

    /// <summary>Whether the i-th monster is kept back (a boss's add or second stage not woken yet).</summary>
    public bool IsDormant(int i) { lock (_lock) return _dormant[i]; }

    // The dormant monsters count as dead everywhere (no target, no AI) and as used corpses (nothing raises them), and
    // the bosses get their state; from the constructor, after InitMonsters.
    private void InitBosses()
    {
        _dormant = [.. _monsters.Select(m => m.Dormant)];
        for (int i = 0; i < _monsters.Count; i++)
        {
            if (_dormant[i]) { _monsterLife[i] = 0; _usedCorpses.Add(i); }
        }
    }

    // On entering the world (BossTable and the overrides are set by then): each boss's state, its start states.
    private void ArriveBosses()
    {
        _bosses.Clear();
        _addObjects.Clear();
        if (BossTable.Count == 0 && _bossOverrides.Count == 0) return;
        for (int i = 0; i < _monsters.Count; i++)
        {
            if (ScriptFor(_monsters[i].VarietyId) is not { } script) continue;
            var o = _monsters[i].Object;
            foreach (var (state, value) in script.Intro?.StartStates ?? []) o = o.WithState(state, value);
            _bosses[i] = new BossState { Script = script, Data = BossTable.Find(_monsters[i].VarietyId), Spawn = (o.GridX, o.GridY), Object = o, Initial = o };
        }
    }

    // The creation blob of the i-th monster: a boss's with its current states.
    private MonsterObjectPoe2 CurrentObject(int i) =>
        _bosses.TryGetValue(i, out var b) ? b.Object : _addObjects.TryGetValue(i, out var add) ? add : _monsters[i].Object;

    // ---- The fight ---------------------------------------------------------------------------------------------------

    /// <summary>The cells round a boss within which the player starts its fight when the script says none (and the
    /// variety has no MaxAgroRange).</summary>
    public const double BossTriggerCells = 50;

    // A boss's decision (from MonsterTick, at its decision time, when not frozen or dead): start the fight, reset it, or
    // pick a move; else chase.
    private IEnumerable<byte[]> BossDecide(int i, BossState b, Poe2Monsters.Variety variety, (int X, int Y) player, double now)
    {
        var s = _monsterStates[i];
        var at = MonsterCell(i, now);
        double d = Distance(at, player);
        if (!b.Fighting)
        {
            double trigger = b.Script.Intro?.TriggerCells is > 0 and var t ? t : variety.MaxAgroRange > 0 ? variety.MaxAgroRange : BossTriggerCells;
            if (!s.Aggro && d > trigger) yield break;
            foreach (var m in StartFight(i, b, at, player, now)) yield return m;
            yield break;
        }
        // The arena: a player out of it for long resets the fight.
        if (b.Script.Arena is { } arena)
        {
            if (Distance(b.Spawn, player) > arena.RadiusCells)
            {
                if (double.IsNaN(b.OutSince)) b.OutSince = now;
                else if (now - b.OutSince >= arena.ResetAfterSeconds) { foreach (var m in ResetBoss(i, b, now)) yield return m; yield break; }
            }
            else b.OutSince = double.NaN;
        }
        if (now < s.FreeAt) yield break;
        if (b.PendingPhase is int next)
        {
            foreach (var m in EnterPhase(i, b, next, at, player, now)) yield return m;
            yield break;
        }
        var move = PickMove(i, b, d, now);
        if (move is not null)
        {
            foreach (var m in StartMove(i, b, move, at, player, now)) yield return m;
            yield break;
        }
        // No move fits: on towards the player (round the walls with the walk map).
        double stopAt = Math.Max(1, MonsterReach(i) - 1);
        (int X, int Y) target;
        if (_walkable is { } walkable) target = GridPath.Next(walkable, at, player, stopAt, body: BodyRadius(variety));
        else
        {
            double share = d <= 0 ? 0 : Math.Max(0, (d - stopAt) / d);
            target = ((int)Math.Round(at.X + (player.X - at.X) * share), (int)Math.Round(at.Y + (player.Y - at.Y) * share));
        }
        s.Walk.Speed = Math.Max(1, variety.MovementSpeed) * MonsterSpeedScale * (1 - MonsterChillSlow(i, now)) * MonsterActionSpeed(i, now);
        if (s.Walk.Go(target, now, MonsterCorrectionSeconds) is { } order) yield return SendWalk(MonsterId(i), s.Walk, order, now);
    }

    private BossContextPoe2 Context(int i) => new(this, i);

    private IEnumerable<byte[]> StartFight(int i, BossState b, (int X, int Y) at, (int X, int Y) player, double now)
    {
        var s = _monsterStates[i];
        b.Fighting = true;
        s.Aggro = true;
        var ctx = Context(i);
        if (s.Walk.Stop(now) is { } stop) yield return SendWalk(MonsterId(i), s.Walk, stop, now);
        // BossBase.ot's introsequence: a boss created in a stance of its own (MonsterVarieties Stance: Beira's "stance2",
        // whose ACT block holds only her pre-emerge Idle) "does change to stance1 when a proximity trigger is
        // triggered": the ChangeToStance1 basic action its .ot declares (HagBoss.ot).
        foreach (var m in BossIntroStanceChange(i, b, now)) yield return m;
        // A script's own intro action (Count Geonor's CTS1BossFightStart, whose on_effect_start plays his intro line), only
        // when the boss has that skill (an unknown effect would name its first skill, the melee). BossBase's stance change
        // aims at the boss's own cell, as BossIntroStanceChange's; any other intro at the player.
        if (b.Script.Intro is { Effect: { } intro } start && b.Data?.SkillId(intro) is not null)
        {
            foreach (var m in ctx.Action(intro, intro == IntroStanceEffect ? at : player, now, start.Seconds)) yield return m;
            foreach (var (state, _) in start.StartStates) foreach (var m in ctx.SetState(state, 0)) yield return m;
        }
        // BossBase.ot: boss_life_bar 1 shows the bar (on_state_boss_life_bar_1); a reset hid it with disable_life_bar 1
        // (on_state_disable_life_bar_1), which 0 undoes (on_state_disable_life_bar_0 shows it again).
        if (b.Object.State("disable_life_bar") == 1) foreach (var m in ctx.SetState("disable_life_bar", 0)) yield return m;
        if (b.Script.ShowBar) foreach (var m in ctx.SetState("boss_life_bar", 1)) yield return m;
        foreach (var m in ctx.SetState("first_aggro", 1)) yield return m;
        // A viewer's boss is no part of the story: it moves no quest (here and at its death).
        bool story = !_monsters[i].ViewerSlot;
        if (story) foreach (var m in BossSeenFlags(b.Data?.KillFlag is { } k ? [k, .. b.Script.KillFlags] : b.Script.KillFlags)) yield return m;   // wave 97
        if (story && LaterBossSeenFlags(i).ToList() is { Count: > 0 } laterSeen) foreach (var m in SetQuestFlags(laterSeen)) yield return m;   // wave 103
        if (b.Script.Arena is { DoorType: > 0 } arena) foreach (var m in ctx.SetState("door_type", arena.DoorType)) yield return m;
        if (b.Script.OnAggro is { } onAggro) foreach (var m in onAggro(ctx, now)) yield return m;
        if (b.Phase == 0 && b.Script.Phases.Count > 0)
            foreach (var (state, value) in b.Script.Phases[0].States) foreach (var m in ctx.SetState(state, value)) yield return m;
        foreach (var m in AlertMinions(i, now)) yield return m;
    }

    private BossMovePoe2? PickMove(int i, BossState b, double distance, double now)
    {
        if (b.Phase >= b.Script.Phases.Count) return null;
        var choices = new List<BossMovePoe2>();
        foreach (var move in b.Script.Phases[b.Phase].Moves)
        {
            if (move.Weight <= 0 || (b.Ready.TryGetValue(move, out double ready) && now < ready)) continue;
            double max = move.Shape == BossShape.Melee && double.IsPositiveInfinity(move.MaxCells) ? MonsterReach(i) : move.MaxCells;
            if (distance < move.MinCells || distance > max) continue;
            // A summon (or a triggered move that wakes monsters) with none of its variety left kept back.
            if (move.Variety is not null && DormantOf(move.Variety).Count == 0) continue;
            choices.Add(move);
        }
        if (choices.Count == 0) return null;
        int roll = _random.Next(choices.Sum(m => m.Weight));
        foreach (var m in choices)
        {
            if (roll < m.Weight) return m;
            roll -= m.Weight;
        }
        return choices[^1];
    }

    // The damage range of one of the boss's hits: its melee's (level Damage Ã— DamageMultiplier Ã— the rarity, wave 23 / 66)
    // times the move's multiplier (by default 1 + the skill's BaseMultiplier / 10000).
    private (int Min, int Max) BossDamage(int i, BossState b, BossMovePoe2 move)
    {
        var attack = _monsters[i].Attack ?? _monsters[i].Ranged;
        if (attack is null) return (1, 1);
        double more = (move.DamageMore ?? 1 + (SkillOf(b, move)?.Multiplier ?? 0) / 10_000.0) * Poe2Bosses.HitRescale;
        int min = Math.Max(1, (int)Math.Round(attack.MinimumDamage * more));
        return (min, Math.Max(min, (int)Math.Round(attack.MaximumDamage * more)));
    }

    private static Poe2Bosses.Skill? SkillOf(BossState b, BossMovePoe2 move) =>
        move.Effect is { } e ? b.Data?.Skills.FirstOrDefault(s => s.Id == e) : null;

    // The Actor skill id a move's action names: the effect's place among the boss's skills, else the first skill.
    private static uint SkillIdOf(BossState b, string? effect) =>
        effect is not null && b.Data?.SkillId(effect) is uint id ? id : ActorSkillsPoe2.FirstSkillId;

    private IEnumerable<byte[]> StartMove(int i, BossState b, BossMovePoe2 move, (int X, int Y) at, (int X, int Y) player, double now)
    {
        var s = _monsterStates[i];
        if (s.Walk.Stop(now) is { } stop) yield return SendWalk(MonsterId(i), s.Walk, stop, now);
        double slow = MonsterActionSpeed(i, now);
        var attack = _monsters[i].Attack ?? _monsters[i].Ranged;
        var skill = SkillOf(b, move);
        double seconds = (move.ActionSeconds ?? (skill is { CastMs: > 0 } k ? k.CastMs / 1000.0 : (attack?.AttackMs ?? Poe2Monsters.DefaultAttackMs) / 1000.0)) / slow;
        double delay = (move.DelaySeconds is double given && given > 0 ? given
            : move.Shape == BossShape.Melee && attack is { ContactMs: > 0 } a ? a.ContactMs / 1000.0
            : seconds * slow * 0.6) / slow;
        var aim = move.Aim switch
        {
            BossAim.Self => at,
            BossAim.Ahead => BossToward(at, player, move.RadiusCells),
            _ => player,
        };
        // A body move (a leap, a teleport): the client's action moves the boss; its 0x1c8 aims where the AI sends it.
        var body = PlanBodyMove(i, b, move, skill, at, player, slow);
        if (body is not null) aim = body.Aim;
        // A move without a telegraph read from its clips by hand: the animation clock of its skill's clip (its contact,
        // its melee sweep), which also gives its length when the move has none. The action's own sequence seeds the clip.
        s.SwingSequence = NextActionSequence(MonsterId(i));
        IReadOnlyList<double>? contacts = null;
        if (move.DelaySeconds is not > 0 && skill?.Animation is { } key
            && ClockedSwing(_monsters[i], key, at, aim, (int)Math.Round(seconds * slow * 1000), move.Shape == BossShape.Melee,
                s.SwingSequence) is { } clocked)
        {
            if (move.ActionSeconds is null) seconds = clocked.DurationSeconds / slow;
            delay = Math.Min(clocked.ContactSeconds / slow, seconds);
            if (move.HitPerContact) contacts = [.. clocked.ContactsSeconds.Select(c => now + Math.Min(c / slow, seconds))];
        }
        // The action lasts at least its clip on the client: Metadata/Monsters/Monster.ot sets
        // action_attack_or_cast_time_uses_animation_length = 1. A walk sent before the clip ends is not walked: with an
        // action current, a direction that does not turn back leaves the object where it is (Actor 0x141e5e000, the
        // dot-product test at 0x141e5e341) and the next stop clears it (live 2026-12-01: the Carnivorous Plant Eater
        // stood at (884, 1278) while the server walked it 30 cells, its 0x105 clip still playing).
        // (A skill whose GrantedEffects row names no Animation plays Melee, row 1: DefaultMeleeKey.)
        string? clipKey = skill?.Animation ?? (skill is not null && move.Shape == BossShape.Melee ? DefaultMeleeKey : null);
        double clip = ClipSecondsOf(i, clipKey, seconds * slow, s.SwingSequence) / slow;
        double busy = Math.Max(seconds, clip);
        uint skillId = SkillIdOf(b, move.Effect);
        // A leap's hit lands when it lands (hit_ground); a teleport's keeps the move's own time, at its target cell.
        if (body is { Kind: BossBodyMoveKind.DashToTarget }) delay = Math.Min(body.Land, busy);
        var hitTimes = contacts ?? [.. Enumerable.Range(0, Math.Max(1, move.Hits)).Select(h => now + delay + h * move.RepeatSeconds)];
        var cast = new BossMoveCastPoe2(move, skillId, at, aim, now, now + delay, seconds, BossDamage(i, b, move))
        {
            HitTimes = hitTimes, Sequence = s.SwingSequence,
            Shot = skill?.Flags?.Contains("base_is_projectile", StringComparer.Ordinal) == true,
            Body = body is null ? null : new BossBodyMoveState { Kind = body.Kind, From = at },
        };
        b.Current = cast;
        b.Ready[move] = now + move.CooldownSeconds;
        s.FreeAt = s.NextDecision = now + busy;
        (s.SwingFrom, s.Throw, s.AimAt, s.Hit) = (at, false, aim, null);
        // A teleport names no target object: it ends on the 0x1c8's target cell (0x141517c10).
        yield return InstanceSkillsPoe2.ActionStarted(MonsterId(i), at.X, at.Y, aim.X, aim.Y, skillId, MonsterActionFlags,
            move.Aim == BossAim.Target && body is not { Kind: BossBodyMoveKind.Teleport } ? PlayerId : null, s.SwingSequence);
        var ctx = Context(i);
        if (body is not null) StartBodyMove(i, b, cast, body, skill!, now);
        foreach (double hitAt in cast.HitTimes) ScheduleBossHit(i, b, cast, hitAt);
        BossMoveLeavesGround(i, b, cast);   // wave 81: a ground skill's ground (InstanceSessionPoe2.GroundEffects.cs)
        if (move.Shape == BossShape.Summon && move.Variety is { } variety)
        {
            // A skill that summons at each contact of its clip (GeometryTrigger → its triggered summon, one monster each):
            // one woken per contact, at that contact, handed to the move's OnSummoned.
            if (move.HitPerContact && contacts is { Count: > 0 })
                foreach (double contactAt in contacts.Take(Math.Max(1, move.Count)))
                    ctx.Schedule(contactAt, t => MonsterAlive(i) && b.Fighting
                        ? ctx.Summon(variety, 1, aim, 8, t, move.OnSummoned is { } woken ? (k, wt) => woken(ctx, cast, k, wt) : null)
                        : []);
            else foreach (var m in ctx.Summon(variety, move.Count, aim, 8, now,
                move.OnSummoned is { } woken ? (k, wt) => woken(ctx, cast, k, wt) : null)) yield return m;
        }
        if (move.Use is { } use) foreach (var m in use(ctx, cast)) yield return m;
    }

    private static (int X, int Y) BossToward((int X, int Y) from, (int X, int Y) to, double cells)
    {
        double dx = to.X - from.X, dy = to.Y - from.Y, length = Math.Sqrt(dx * dx + dy * dy);
        if (length == 0) return from;
        return ((int)Math.Round(from.X + dx / length * cells), (int)Math.Round(from.Y + dy / length * cells));
    }

    // A move's hit at its time, by its shape; dropped when the boss died, was reset or (for a melee) was stunned off it.
    private void ScheduleBossHit(int i, BossState b, BossMoveCastPoe2 cast, double at)
    {
        var ctx = Context(i);
        var move = cast.Move;
        // Through the context: dropped when the fight was reset since the move started; and only while the boss lives
        // and fights.
        // An area, cone or line move whose skill is a geometry skill hits in the client's shape (Poe2GeometryAttack),
        // whatever radius its script gave it; the boss must live and fight at the contact.
        if (move.Shape is BossShape.Circle or BossShape.Cone or BossShape.Line && SkillOf(b, move) is { GeometryShape: not null } geometry
            && Poe2GeometryAttack.HitsEnabled)
        {
            ctx.Schedule(at, t =>
            {
                if (MonsterAlive(i) && b.Fighting) ctx.HitGeometry(geometry, cast.From, cast.At, cast.Damage, t, cast.Shot ? cast.Sequence : null);
                return [];
            });
            return;
        }
        switch (move.Shape)
        {
            case BossShape.Melee:
                ctx.Schedule(at, t => b.Current == cast && MonsterAlive(i) && !IsMonsterFrozen(i, t)
                    ? BossHitPlayer(i, p => Distance(cast.From, p) <= MonsterReach(i) + DodgeSlack, cast.Damage, t)
                    : []);
                break;
            case BossShape.Circle:
                // A body move's circle is where the boss lands (a leap's landing is known once it leaves the ground).
                ctx.Schedule(at, t => MonsterAlive(i) && b.Fighting
                    ? ctx.HitCircle(cast.Body?.Landing ?? cast.At, move.RadiusCells, cast.Damage, t) : []);
                break;
            case BossShape.Cone:
                ctx.Schedule(at, t => MonsterAlive(i) && b.Fighting
                    ? ctx.HitCone(cast.From, (cast.At.X - cast.From.X, cast.At.Y - cast.From.Y), move.RadiusCells, move.AngleDegrees, cast.Damage, t,
                        cast.Shot ? cast.Sequence : null) : []);
                break;
            case BossShape.Line:
                // A body move's line is its course, from where it left to the cell it dashed at (it lands short of it,
                // its cut reaching on: Draven's dash_cleave after hit_ground).
                ctx.Schedule(at, t => MonsterAlive(i) && b.Fighting
                    ? cast.Body is { Landing: { } landing } course
                        ? ctx.HitLine(course.From, course.Target ?? landing, move.WidthCells, cast.Damage, t)
                        : ctx.HitLine(cast.From, BossToward(cast.From, cast.At, move.RadiusCells), move.WidthCells, cast.Damage, t)
                    : []);
                break;
            case BossShape.Projectile:
                ctx.Schedule(at, t =>
                {
                    if (MonsterAlive(i) && b.Fighting) ctx.Shoot(move.Effect ?? move.Name, cast.At, move.SpeedCells, move.WidthCells, move.RadiusCells, cast.Damage, t);
                    return [];
                });
                break;
        }
    }

    // Whether a step scheduled in attempt `attempt` of the i-th boss's fight still applies: the fight not reset since.
    internal bool BossAttemptLive(int i, int attempt) => !_bosses.TryGetValue(i, out var b) || b.Attempt == attempt;

    internal int BossAttempt(int i) => _bosses.TryGetValue(i, out var b) ? b.Attempt : 0;

    // A monster a boss's fight woke (a summon, a hand-over): a reset puts it back.
    internal void NoteWoken(int boss, int k)
    {
        if (_bosses.TryGetValue(boss, out var b) && !b.Woken.Contains(k)) b.Woken.Add(k);
    }

    // Damage on a boss before it lands (from DamageMonster): none while it is untargetable or dormant, and not past the
    // next phase's threshold before that phase is entered.
    private int BossAdjustDamage(int i, int damage, double now)
    {
        // A boss's daemon takes none (InvisibleFire.ot: base_cannot_be_damaged = 1).
        if (_daemons.Contains(i)) return 0;
        if (!_bosses.TryGetValue(i, out var b) || b.Dead) return damage;
        if (now < b.UntargetableUntil) return 0;
        int max = (int)Math.Max(1, b.Object.Life);
        int next = b.PendingPhase ?? b.Phase + 1;
        if (next < b.Script.Phases.Count)
        {
            var phase = b.Script.Phases[next];
            int floor = (int)Math.Ceiling(phase.EnterBelow * max);
            if (_monsterLife[i] - damage <= floor)
            {
                b.PendingPhase = next;
                if (phase.HoldAtThreshold) damage = Math.Max(0, _monsterLife[i] - Math.Max(1, floor));
            }
        }
        return damage;
    }

    private IEnumerable<byte[]> EnterPhase(int i, BossState b, int next, (int X, int Y) at, (int X, int Y) player, double now)
    {
        b.Phase = next;
        b.PendingPhase = null;
        var phase = b.Script.Phases[next];
        var ctx = Context(i);
        if (phase.UntargetableSeconds > 0) b.UntargetableUntil = now + phase.UntargetableSeconds;
        foreach (var (state, value) in phase.States) foreach (var m in ctx.SetState(state, value)) yield return m;
        foreach (var m in BossPhaseBasicAction(i, phase, next, now)) yield return m;
        if (phase.EnterEffect is { } effect) foreach (var m in ctx.Action(effect, player, now, phase.EnterSeconds)) yield return m;
        if (phase.OnEnter is { } onEnter) foreach (var m in onEnter(ctx, now)) yield return m;
    }

    // After a hit on a monster (from DamageMonster): a boss's death.
    private IEnumerable<byte[]> BossAfterDamage(int i, double now)
    {
        if (!_bosses.TryGetValue(i, out var b) || b.Dead || _monsterLife[i] > 0) yield break;
        b.Dead = true;
        b.Current = null;
        var ctx = Context(i);
        foreach (var m in ctx.SetState("dead", 1)) yield return m;
        var flags = new List<string>(b.Script.KillFlags);
        if (b.Data?.KillFlag is { } kill) flags.Insert(0, kill);
        flags.AddRange(LaterBossKillFlags(i));   // wave 103: the Act 2/3 quests' kill flags
        if (_monsters[i].ViewerSlot) flags.Clear();
        if (flags.Count > 0) foreach (var m in SetQuestFlags(flags)) yield return m;
        if (!_monsters[i].ViewerSlot) OnBossKilled?.Invoke(_monsters[i].VarietyId);
        if (b.Script.OnDeath is { } onDeath) foreach (var m in onDeath(ctx, now)) yield return m;
        if (b.Script.NextVariety is { } nextVariety) foreach (var m in ctx.HandOver(now, nextVariety)) yield return m;
    }

    // The fight starts again: back to the spawn, full life, phase 1, the bar and the start states as at the creation.
    private IEnumerable<byte[]> ResetBoss(int i, BossState b, double now)
    {
        var s = _monsterStates[i];
        var ctx = Context(i);
        int phaseBefore = b.Phase;
        bool leftStance = b.LeftCreationStance;
        (b.Fighting, b.Phase, b.PendingPhase, b.OutSince, b.Current) = (false, 0, null, double.NaN, null);
        (b.UntargetableUntil, b.LeftCreationStance) = (double.NegativeInfinity, false);
        b.Attempt++;   // what the attempt scheduled (hits, telegraphs, script steps) is dropped
        b.Ready.Clear();
        (s.Aggro, s.Hit, s.FreeAt, s.Target, s.SwingTarget, s.Grudge, s.Clock) = (false, null, now, null, null, null, null);
        // The monsters the fight woke go back (removed, dormant again: the next attempt summons them afresh).
        foreach (var m in PutBackWoken(b, now)) yield return m;
        if (_monsterLife[i] > 0)
        {
            if (s.Walk.Stop(now) is { } stop) yield return SendWalk(MonsterId(i), s.Walk, stop, now);
            s.Walk.Place(b.Spawn, now);
            yield return InstanceMovementPoe2.Teleport(MonsterId(i), b.Spawn.X, b.Spawn.Y);
            int full = (int)b.Object.Life;
            if (_monsterLife[i] != full) { _monsterLife[i] = full; yield return InstanceCombatPoe2.LifeUpdate(MonsterId(i), full); }
            foreach (var m in BossResetBasicAction(i, phaseBefore, leftStance, now)) yield return m;
        }
        // The big bar goes: BossBase.ot has no handler for boss_life_bar 0 (the client keeps the bar it showed: live
        // 2026-12-01, Beira's bar stayed after the player's death); disable_life_bar 1 runs
        // SetStaticLifeBarVisibilty( False ). Every other shared state goes back to its value at the creation (the
        // phases' states, first_aggro, door_type, the intro states); the checkpoint state "dead" stays as it is.
        foreach (var m in RestoreBossStates(i, b)) yield return m;
    }

    // A reset's states: the creation's (the server's start states; every other one back to the type's .ot default), with
    // disable_life_bar 1 and the checkpoint state "dead" as it is; one StateMachine update.
    private IEnumerable<byte[]> RestoreBossStates(int i, BossState b)
    {
        var restored = b.Initial with { GridX = b.Object.GridX, GridY = b.Object.GridY };
        if (b.Object.State("dead") is int dead && dead != 0) restored = restored.WithState("dead", dead);
        restored = restored.WithState("disable_life_bar", 1);
        b.Object = restored;
        int component = restored.ComponentIndex("StateMachine");
        if (component < 0 || _dormant[i] || restored.SharedStates is not { Count: > 0 }) yield break;
        yield return InstanceProgressionPoe2.ComponentUpdate(MonsterId(i), (byte)component, restored.StateMachineData());
    }

    // A reset's woken monsters: the living ones are removed (0x2fa) and kept back again; a woken boss's own fight is
    // cleared with them (Count Geonor's wolf form goes back, and Geonor fights again).
    private IEnumerable<byte[]> PutBackWoken(BossState b, double now)
    {
        foreach (int k in b.Woken)
        {
            if (_dormant[k] || _monsterLife[k] <= 0) continue;
            if (_bosses.TryGetValue(k, out var own))
            {
                foreach (var m in PutBackWoken(own, now)) yield return m;
                (own.Fighting, own.Phase, own.PendingPhase, own.Current, own.LeftCreationStance) = (false, 0, null, null, false);
                own.Attempt++;
                own.Ready.Clear();
                own.Woken.Clear();
            }
            _dormant[k] = true;
            _monsterLife[k] = 0;
            _usedCorpses.Add(k);
            _addObjects.Remove(k);   // the next attempt creates it with its type's states again
            var s = _monsterStates[k];
            (s.Aggro, s.Hit, s.Target, s.SwingTarget, s.Grudge, s.Clock) = (false, null, null, null, null, null);
            if (_daemons.Remove(k)) (s.NextDecision, s.FreeAt) = (now, now);
            s.Walk.Stop(now);
            yield return InstanceProtocolPoe2.RemoveObject(MonsterId(k));
        }
        b.Woken.Clear();
    }

    // Resurrect at Checkpoint resets every live boss's fight (a kept-back one's is cleared by its waker's reset).
    private IEnumerable<byte[]> ResetBosses(double now)
    {
        foreach (var (i, b) in _bosses.ToList())
            if (!b.Dead && b.Fighting && !_dormant[i]) foreach (var m in ResetBoss(i, b, now)) yield return m;
    }

    // ---- What the context does -----------------------------------------------------------------------------------------

    internal List<int> DormantOf(string? variety) =>
        variety is null ? [] : [.. Enumerable.Range(0, _monsters.Count).Where(k => _dormant[k] && string.Equals(_monsters[k].VarietyId, variety, StringComparison.OrdinalIgnoreCase))];

    // Wakes the k-th dormant monster at a cell: alive at full life, created (0x2f7, its hands), aggro; its own boss state
    // when it is a boss; its Emerge unless the caller plays its entrance itself (emerge false).
    internal IEnumerable<byte[]> WakeDormant(int k, (int X, int Y) cell, double now, bool emerge = true)
    {
        if (k < 0 || k >= _monsters.Count || !_dormant[k]) yield break;
        _dormant[k] = false;
        _usedCorpses.Remove(k);
        var o = CurrentObject(k) with { GridX = cell.X, GridY = cell.Y };
        if (_bosses.TryGetValue(k, out var own)) { own.Object = o; own.Initial = o; own.Spawn = cell; }
        else if (ScriptFor(_monsters[k].VarietyId) is { } script)
            _bosses[k] = new BossState { Script = script, Data = BossTable.Find(_monsters[k].VarietyId), Spawn = cell, Object = o, Initial = o };
        _monsterLife[k] = (int)o.Life;
        var s = _monsterStates[k];
        s.Walk.Place(cell, now);
        (s.Aggro, s.NextDecision, s.FreeAt) = (true, now + DecisionSeconds, now);
        yield return InstanceProtocolPoe2.CreateObject(MonsterId(k), InstanceEntities.ObjectTypeHash(_monsters[k].TypePath), o.Blob());
        if (o.Skills is { Count: > 0 }) yield return InstanceSkillsPoe2.WeaponRecords(MonsterId(k), InstanceSkillsPoe2.UnarmedType);
        if (emerge) foreach (var m in WakeBasicAction(k, now)) yield return m;
    }

    internal IEnumerable<byte[]> SetBossState(int i, string state, int value)
    {
        if (!_bosses.TryGetValue(i, out var b) || b.Object.State(state) is not int old || old == value && b.Object.StateValues is not null) yield break;
        b.Object = b.Object.WithState(state, value);
        int component = b.Object.ComponentIndex("StateMachine");
        if (component < 0 || _dormant[i]) yield break;
        yield return InstanceProgressionPoe2.ComponentUpdate(MonsterId(i), (byte)component, b.Object.StateMachineData());
    }

    internal void MakeUntargetable(int i, double seconds, double now)
    {
        if (_bosses.TryGetValue(i, out var b)) b.UntargetableUntil = Math.Max(b.UntargetableUntil, now + seconds);
    }

    internal IEnumerable<byte[]> BossQuestFlags(IEnumerable<string> flags) => SetQuestFlags(flags);

    /// <summary>The flags of a boss's triggered part (S→C 0x1f9): the server's action flags and 0x10, which the reader
    /// moves to +0x3e so the Actor handler (0x14215b000) skips its "can start" check: the part runs while the boss's own
    /// action is current, as the client's GeometryTrigger action uses its part.</summary>
    public const ushort TriggeredPartFlags = MonsterActionFlags | 0x10;

    // The i-th boss runs one of its skills as a triggered part at a point (S→C 0x1f9 with a sequence of its own).
    internal byte[] BossTriggeredPart(int i, string effect, (int X, int Y) at) =>
        InstanceSkillsPoe2.TriggeredAction(MonsterId(i), BossSkillId(i, effect), NextActionSequence(MonsterId(i)), at.X, at.Y,
            TriggeredPartFlags);

    // A boss hit on the player when it stands in the area at time t: the action hit (0x1cd from the boss) and the damage
    // (energy shield, life, the death screen). With shotSequence (a projectile skill's hit) the 0x1cd names that action's
    // first detached clone (MonsterProjectileHit), else no action (kind 0x01).
    internal IEnumerable<byte[]> BossHitPlayer(int i, Func<(int X, int Y), bool> inside, (int Min, int Max) damage, double now,
        ushort? shotSequence = null)
    {
        if (_playerLife <= 0 || !MonsterAlive(i)) yield break;
        var player = Walk.Cell(now);
        if (!inside(player)) yield break;
        var from = MonsterCell(i, now);
        var attack = (_monsters[i].Attack ?? _monsters[i].Ranged ?? new Poe2Monsters.Attack(1, 1, 1000, 1, 0, 0)) with
        {
            MinimumDamage = damage.Min, MaximumDamage = Math.Max(damage.Min, damage.Max),
        };
        byte angle = InstanceSkillsPoe2.HitAngle(player.X - from.X, player.Y - from.Y);
        var hit = shotSequence is ushort sequence
            ? MonsterProjectileHit(i, sequence, angle)
            : InstanceSkillsPoe2.ActionHit(MonsterId(i), PlayerId, MonsterShotHitFlags, angle, sequence: null);
        foreach (var m in HitOnPlayer(hit, DamagePlayer(Weakened(i, attack, now), now, i))) yield return m;
    }

    // ---- Monsters a fight woke that are no boss (a summon's adds): their states and basic actions ----------------------

    // The creation object of a woken add whose states the fight set (Beira's wolves' "raising"); a boss keeps its own.
    private readonly Dictionary<int, MonsterObjectPoe2> _addObjects = [];

    /// <summary>Sets a StateMachine shared state of the k-th monster (a boss's through <see cref="SetBossState"/>): kept for
    /// its creation blob while it is dormant, sent as a component update (0x2f9) once it is in the world. Nothing when its
    /// type lacks the state or the value is unchanged. Eager: the state is set when called.</summary>
    internal List<byte[]> SetMonsterState(int k, string state, int value)
    {
        if (_bosses.ContainsKey(k)) return [.. SetBossState(k, state, value)];
        var o = _addObjects.TryGetValue(k, out var own) ? own : _monsters[k].Object;
        if (o.State(state) is not int old || old == value && o.ServerSet.Contains(o.SharedStates!.ToList().IndexOf(state))) return [];
        o = o.WithState(state, value);
        _addObjects[k] = o;
        int component = o.ComponentIndex("StateMachine");
        if (component < 0 || _dormant[k]) return [];
        return [InstanceProgressionPoe2.ComponentUpdate(MonsterId(k), (byte)component, o.StateMachineData())];
    }

    internal void BossShoot(int i, string projectile, (int X, int Y) to, double speedCells, double widthCells, double rangeCells,
        (int Min, int Max) damage, double now, ushort? sequence = null)
    {
        var from = MonsterCell(i, now);
        double dx = to.X - from.X, dy = to.Y - from.Y, length = Math.Sqrt(dx * dx + dy * dy);
        if (length == 0) (dx, dy, length) = (0, 1, 1);
        // No speed of its own: the variety's projectile (its monster_projectile_variation's Projectiles row: Beira's
        // CarrionCroneIceSpear, 2100 units/s, CollisionRadius 2).
        Poe2MonsterVolley? volley = null;
        if (speedCells <= 0 && _monsters[i].Ranged?.Projectile is { } own)
            (projectile, speedCells, widthCells, volley) = (own.Id, own.CellsPerSecond, own.Width, own.Volley);
        var attack = new Poe2Monsters.Attack(damage.Min, Math.Max(damage.Min, damage.Max), 1000, (int)rangeCells, 0, 0,
            Projectile: new Poe2Monsters.ShotProjectile(projectile, Math.Max(1, speedCells), Math.Max(0.5, widthCells), volley));
        // The variety's own projectile flies as the client's (Poe2MonsterVolley: its row's range, steps and touch); a
        // script's own speed and width keep the earlier line.
        if (LaunchVolley(i, attack, from, to, now, _monsterStates[i].SwingSequence)) return;
        _monsterShots.Add(new MonsterShot
        {
            Monster = i, Attack = attack, X = from.X, Y = from.Y, Ux = dx / length, Uy = dy / length, Length = rangeCells, Release = now,
            // The boss's action in progress fired it (released at its telegraph's end): its hit names that action's clone;
            // a shot of a triggered action of its own (0x1f9) names that action's.
            Sequence = sequence ?? _monsterStates[i].SwingSequence,
        });
    }

    internal double BossLifeOf(int i) => _monsterLife[i];
    internal double BossMaxLifeOf(int i) => _bosses.TryGetValue(i, out var b) ? b.Object.Life : _monsters[i].Object.Life;
    internal int BossPhaseOf(int i) => _bosses.TryGetValue(i, out var b) ? b.Phase : -1;
    internal Random BossRandom => _random;
    internal (int X, int Y) PlayerCellAt(double now) => Walk.Cell(now);
    internal Poe2Monster MonsterAt(int i) => _monsters[i];
    internal (int X, int Y) BossSpawnOf(int i) => _bosses.TryGetValue(i, out var b) ? b.Spawn : MonsterCell(i, 0);
    internal uint BossSkillId(int i, string? effect) => _bosses.TryGetValue(i, out var b) ? SkillIdOf(b, effect) : ActorSkillsPoe2.FirstSkillId;
    internal bool WalkableCell(int x, int y) => _walkable?.Invoke(x, y) ?? true;
    internal bool MonsterAliveInWorld(int k) => k >= 0 && k < _monsters.Count && !_dormant[k] && MonsterAlive(k);

    // The named event's times (ms) in the clip the i-th boss plays for one of its skills (bosses.json Animation key).
    internal int[]? BossSkillEventMs(int i, string effect, string eventName) =>
        _bosses.TryGetValue(i, out var b) && b.Data?.Skills.FirstOrDefault(s => s.Id == effect)?.Animation is { } key
            ? AnimationClips.KeyEventMs(_monsters[i].VarietyId, key, eventName) : null;
    // One of the i-th boss's skills (bosses.json), by GrantedEffects Id or row.
    internal World.Poe2Bosses.Skill? BossSkillData(int i, string effect) =>
        _bosses.TryGetValue(i, out var b) ? b.Data?.Skills.FirstOrDefault(s => s.Id == effect) : null;
    internal World.Poe2Bosses.Skill? BossSkillData(int i, int effectRow) =>
        _bosses.TryGetValue(i, out var b) ? b.Data?.Skills.FirstOrDefault(s => s.Effect == effectRow) : null;
    internal void BossBusy(int i, double until)
    {
        var s = _monsterStates[i];
        s.FreeAt = Math.Max(s.FreeAt, until);
        s.NextDecision = Math.Max(s.NextDecision, until);
    }
}

/// <summary>
/// What a boss script works with (<c>bosses/B0-framework.md</c>): the boss (index <see cref="Index"/>, object
/// <see cref="Id"/>), its place, life and phase, and the actions, hits, summons and states the framework sends. Hit
/// helpers schedule the hit and return nothing; the others return the messages to send now.
/// </summary>
public sealed class BossContextPoe2
{
    readonly InstanceSessionPoe2 _session;

    internal BossContextPoe2(InstanceSessionPoe2 session, int index) => (_session, Index) = (session, index);

    /// <summary>The session (helpers of other files: the grounds, BossGroundPoe2).</summary>
    internal InstanceSessionPoe2 Session => _session;

    /// <summary>The boss's index among the area's monsters.</summary>
    public int Index { get; }
    public uint Id => _session.MonsterId(Index);
    public (int X, int Y) Cell(double now) => _session.MonsterCell(Index, now);
    public (int X, int Y) PlayerCell(double now) => _session.PlayerCellAt(now);
    public (int X, int Y) Spawn => _session.BossSpawnOf(Index);
    public double Life => _session.BossLifeOf(Index);
    public double MaxLife => _session.BossMaxLifeOf(Index);
    public double LifeFraction => MaxLife <= 0 ? 0 : Life / MaxLife;
    public int Phase => _session.BossPhaseOf(Index);
    public Random Random => _session.BossRandom;
    public Poe2Monster Monster => _session.MonsterAt(Index);
    public int Level => Monster.Level;
    /// <summary>One plain hit of the boss (its melee's damage range) at the boss damage scale
    /// (<see cref="Poe2Bosses.HitRescale"/>).</summary>
    public (int Min, int Max) Hit => Monster.Attack is { } a
        ? (Math.Max(1, (int)Math.Round(a.MinimumDamage * Poe2Bosses.HitRescale)), Math.Max(1, (int)Math.Round(a.MaximumDamage * Poe2Bosses.HitRescale)))
        : (1, 1);
    public bool Walkable(int x, int y) => _session.WalkableCell(x, y);

    /// <summary>The boss's action (0x1c8) with one of its skills (GrantedEffects Id) at a cell; it is busy for
    /// <paramref name="seconds"/>.</summary>
    public IEnumerable<byte[]> Action(string effect, (int X, int Y) at, double now, double seconds)
    {
        var from = Cell(now);
        _session.BossBusy(Index, now + seconds);
        yield return InstanceSkillsPoe2.ActionStarted(Id, from.X, from.Y, at.X, at.Y, _session.BossSkillId(Index, effect),
            InstanceSessionPoe2.MonsterActionFlags);
    }

    /// <summary>At <paramref name="at"/>: the player takes a roll of <paramref name="damage"/> when within
    /// <paramref name="radiusCells"/> of <paramref name="centre"/>.</summary>
    public IEnumerable<byte[]> HitCircle((int X, int Y) centre, double radiusCells, (int Min, int Max) damage, double at) =>
        _session.BossHitPlayer(Index, p => Dist(p, centre) <= radiusCells + InstanceSessionPoe2.AreaSlack, damage, at);

    /// <summary>The same in a cone from <paramref name="from"/> along <paramref name="direction"/>.</summary>
    /// <paramref name="shotSequence"/>: the cone is a projectile skill's volley (<see cref="BossMoveCastPoe2.Shot"/>), whose
    /// hit names that action's detached clone.
    public IEnumerable<byte[]> HitCone((int X, int Y) from, (double X, double Y) direction, double rangeCells, double halfAngle,
        (int Min, int Max) damage, double at, ushort? shotSequence = null)
    {
        double cos = Math.Cos(halfAngle * Math.PI / 180), length = Math.Sqrt(direction.X * direction.X + direction.Y * direction.Y);
        return _session.BossHitPlayer(Index, p =>
        {
            double dx = p.X - from.X, dy = p.Y - from.Y, d = Math.Sqrt(dx * dx + dy * dy);
            if (d > rangeCells + InstanceSessionPoe2.AreaSlack) return false;
            return d <= InstanceSessionPoe2.AreaSlack || length == 0 || (dx * direction.X + dy * direction.Y) / (d * length) >= cos;
        }, damage, at, shotSequence);
    }

    /// <summary>The same on the segment <paramref name="from"/> â†’ <paramref name="to"/>, <paramref name="widthCells"/> either side.</summary>
    public IEnumerable<byte[]> HitLine((int X, int Y) from, (int X, int Y) to, double widthCells, (int Min, int Max) damage, double at) =>
        _session.BossHitPlayer(Index, p =>
        {
            double sx = to.X - from.X, sy = to.Y - from.Y, l2 = sx * sx + sy * sy;
            double t = l2 == 0 ? 0 : Math.Clamp(((p.X - from.X) * sx + (p.Y - from.Y) * sy) / l2, 0, 1);
            double cx = from.X + sx * t - p.X, cy = from.Y + sy * t - p.Y;
            return cx * cx + cy * cy <= widthCells * widthCells;
        }, damage, at);

    /// <summary>
    /// A geometry skill's hit in the client's shape (<see cref="Poe2GeometryAttack"/>; PORTING-POE2.md, "GeometryAttack
    /// and GeometrySpell: the record and the shape"): placed at the contact <paramref name="contact"/> from the boss at
    /// <paramref name="from"/> facing <paramref name="to"/>, the player taken once at the first collection (the contact or
    /// a step of the expansion) whose shape holds the player's cell with its targeting size. False (nothing scheduled) when
    /// the skill has no shape the server tests: the caller keeps its own.
    /// </summary>
    public bool HitGeometry(Poe2Bosses.Skill? skill, (int X, int Y) from, (int X, int Y) to, (int Min, int Max) damage, double contact,
        ushort? shotSequence = null)
    {
        if (!Poe2GeometryAttack.HitsEnabled || skill?.GeometryShape is not { } geometry) return false;
        double scale = Monster.Variety is { ModelSizeMultiplier: > 0 } v ? v.ModelSizeMultiplier / 100.0 : 1;
        if (geometry.Place(from, to, scale) is not { } cast) return false;
        bool done = false;
        foreach (var (seconds, band) in Poe2GeometryAttack.Steps(cast, _session.MonsterActionSpeed(Index, contact)))
            Schedule(contact + seconds, t =>
            {
                if (done || !Poe2GeometryAttack.Contains(cast, PlayerCell(t), Poe2ClientReach.Player.TargetingSize, band)) return [];
                done = true;
                return _session.BossHitPlayer(Index, _ => true, damage, t, shotSequence).ToList();
            });
        return true;
    }

    /// <summary>A straight shot from the boss towards <paramref name="to"/>, as a monster's (wave 45): it strikes the
    /// player within its width, stops at a wall.</summary>
    public void Shoot(string projectile, (int X, int Y) to, double speedCells, double widthCells, double rangeCells,
        (int Min, int Max) damage, double now, ushort? sequence = null) =>
        _session.BossShoot(Index, projectile, to, speedCells, widthCells, rangeCells, damage, now, sequence);

    /// <summary>The boss runs one of its skills (GrantedEffects Id) as a triggered action of its own (S→C 0x1f9) at
    /// <paramref name="at"/>, at the player as its target object when <paramref name="atPlayer"/>; the message to send
    /// now and the action's sequence (what a shot of it names).</summary>
    public (byte[] Message, ushort Sequence) TriggeredAction(string effect, (int X, int Y) at, bool atPlayer) =>
        _session.BossTriggeredAction(Index, effect, at, atPlayer);

    /// <summary>Wakes a dormant monster of <paramref name="variety"/> at <paramref name="cell"/> as the boss's daemon (no AI,
    /// no damage taken, no Emerge): its index and the messages, or null when none is left.</summary>
    public (int K, List<byte[]> Sent)? WakeDaemon(string variety, (int X, int Y) cell, double now) =>
        _session.WakeDaemon(Index, variety, cell, now);

    /// <summary>How many monsters of <paramref name="variety"/> are kept back dormant (pre-placed adds not yet woken).</summary>
    public int DormantCount(string variety) => _session.DormantOf(variety).Count;

    /// <summary>The k-th daemon walks straight to <paramref name="to"/> at its variety's speed.</summary>
    public IEnumerable<byte[]> WalkDaemon(int k, (int X, int Y) to, double now) => _session.WalkDaemon(k, to, now).ToList();

    /// <summary>The k-th daemon is removed and kept back for the next use.</summary>
    public IEnumerable<byte[]> ReleaseDaemon(int k, double now) => _session.ReleaseDaemon(k, now).ToList();

    /// <summary>Where the k-th monster is at <paramref name="now"/> (the server's estimate).</summary>
    public (int X, int Y) MonsterCell(int k, double now) => _session.MonsterCell(k, now);

    /// <summary>Wakes up to <paramref name="count"/> dormant monsters of <paramref name="variety"/> (pre-placed by the
    /// Gateway from <see cref="BossScriptPoe2.Adds"/>) on walkable cells round <paramref name="around"/>. With
    /// <paramref name="onWoken"/> each woken monster (its index, the time) is handed to it in place of its Emerge.</summary>
    public IEnumerable<byte[]> Summon(string variety, int count, (int X, int Y) around, double radiusCells, double now,
        Func<int, double, IEnumerable<byte[]>>? onWoken = null)
    {
        var pool = _session.DormantOf(variety);
        var sent = new List<byte[]>();
        for (int n = 0; n < Math.Min(count, pool.Count); n++)
        {
            double angle = (n + Random.NextDouble() * 0.5) * 2 * Math.PI / Math.Max(1, count);
            var cell = around;
            for (double r = radiusCells; r >= 0; r -= 2)
            {
                var c = ((int)Math.Round(around.X + Math.Cos(angle) * r), (int)Math.Round(around.Y + Math.Sin(angle) * r));
                if (Walkable(c.Item1, c.Item2)) { cell = c; break; }
            }
            sent.AddRange(_session.WakeDormant(pool[n], cell, now, emerge: onWoken is null));
            _session.NoteWoken(Index, pool[n]);
            if (onWoken is not null) sent.AddRange(onWoken(pool[n], now));
        }
        return sent;
    }

    /// <summary>A shared state of the k-th monster (a woken add's; see <see cref="InstanceSessionPoe2.SetMonsterState"/>).</summary>
    public IEnumerable<byte[]> SetMonsterState(int k, string state, int value) => _session.SetMonsterState(k, state, value);

    /// <summary>A basic action (an .ot <c>basic_action</c>: a stance change) of the k-th monster, which is busy for
    /// <paramref name="seconds"/>; nothing when its variety does not declare it.</summary>
    public IEnumerable<byte[]> BasicAction(int k, string action, double now, double seconds) =>
        _session.PlayBasicAction(k, action, now, seconds).ToList();

    /// <summary>Keeps the k-th monster from deciding until <paramref name="until"/>.</summary>
    public void MonsterBusy(int k, double until) => _session.BossBusy(k, until);

    /// <summary>Whether the k-th monster is alive and in the world.</summary>
    public bool MonsterAlive(int k) => _session.MonsterAliveInWorld(k);

    /// <summary>The times (seconds after the action's start, at the clip's own rate) of a named event of the clip the boss
    /// plays for one of its skills (GrantedEffects Id), from data/poe2/animation-clips.json; null when the data has none.</summary>
    public IReadOnlyList<double>? SkillEventSeconds(string effect, string eventName) =>
        _session.BossSkillEventMs(Index, effect, eventName) is { } ms ? [.. ms.Select(t => t / 1000.0)] : null;

    /// <summary>One of the boss's skills (data/poe2/bosses.json), by GrantedEffects Id, or null.</summary>
    public World.Poe2Bosses.Skill? SkillData(string effect) => _session.BossSkillData(Index, effect);

    /// <summary>One of the boss's skills by GrantedEffects row (a trigger's part), or null.</summary>
    public World.Poe2Bosses.Skill? SkillData(int effectRow) => _session.BossSkillData(Index, effectRow);

    /// <summary>Creates a server object (0x2f7) of <paramref name="typePath"/> with its creation blob, removed (0x2fa)
    /// after <paramref name="seconds"/>; the message to send now.</summary>
    public byte[] CreateObject(string typePath, byte[] blob, double now, double seconds) =>
        _session.SpawnObject(typePath, blob, now, seconds).Create;

    /// <summary>The length (seconds) of a named clip of the k-th monster's variety (all its AOFiles agreeing), or null.</summary>
    public double? ClipSeconds(int k, string clip) =>
        _session.AnimationClips.ClipLengthMs(_session.MonsterAt(k).VarietyId, clip) is int ms ? ms / 1000.0 : null;

    /// <summary>The length (seconds) of the clip the k-th monster plays for an ACT key of its creation stance, or null.</summary>
    public double? KeySeconds(int k, string key) =>
        _session.AnimationClips.KeyLengthMs(_session.MonsterAt(k).VarietyId, key) is int ms ? ms / 1000.0 : null;

    /// <summary>Wakes the variety the fight continues with (<see cref="BossScriptPoe2.NextVariety"/>, or
    /// <paramref name="variety"/>) at the boss's cell.</summary>
    public IEnumerable<byte[]> HandOver(double now, string? variety = null)
    {
        var pool = _session.DormantOf(variety ?? Monster.VarietyId);
        if (pool.Count == 0) return [];
        var sent = _session.WakeDormant(pool[0], Cell(now), now).ToList();
        _session.NoteWoken(Index, pool[0]);
        return sent;
    }

    /// <summary>The boss runs one of its skills (GrantedEffects Id: a GeometryTrigger's part) as a triggered action at
    /// <paramref name="at"/> (S→C 0x1f9); the message to send now.</summary>
    public byte[] TriggeredPart(string effect, (int X, int Y) at) => _session.BossTriggeredPart(Index, effect, at);

    /// <summary>A StateMachine shared state of the boss (0x2f9 component update); nothing when its type lacks the state
    /// or the value is unchanged.</summary>
    public IEnumerable<byte[]> SetState(string state, int value) => _session.SetBossState(Index, state, value);

    /// <summary>Sets quest flags (saved, sent; the server objects they move are created again).</summary>
    public IEnumerable<byte[]> SetQuestFlags(params string[] flags) => _session.BossQuestFlags(flags);

    /// <summary>Runs <paramref name="run"/> at time <paramref name="at"/> (the session's scheduler), unless the fight was
    /// reset in between (a telegraph or a script step of an attempt the player's death ended does nothing).</summary>
    public void Schedule(double at, Func<double, IEnumerable<byte[]>> run)
    {
        int attempt = _session.BossAttempt(Index);
        _session.Schedule(at, t => _session.BossAttemptLive(Index, attempt) ? run(t) : []);
    }

    /// <summary>No damage taken for <paramref name="seconds"/>.</summary>
    public void Untargetable(double seconds, double now) => _session.MakeUntargetable(Index, seconds, now);

    /// <summary>Keeps the boss from deciding until <paramref name="until"/>.</summary>
    public void Busy(double until) => _session.BossBusy(Index, until);

    static double Dist((int X, int Y) a, (int X, int Y) b) => Math.Sqrt((double)(a.X - b.X) * (a.X - b.X) + (double)(a.Y - b.Y) * (a.Y - b.Y));
}
