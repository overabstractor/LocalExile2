using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

/// <summary>
/// The player's minions (PORTING-POE2.md, wave 51): Unearth (GrantedEffects UnearthPlayer, MinionType SkeletalConstruct)
/// raises a Bone Crawler (Metadata/Monsters/SkeletalConstruct/BoneConstructPlayerSummoned) from each corpse in a cone in
/// front of the player. A minion is a monster object on the player's team (Positioned team 0; the area's monsters are 1)
/// that the server runs: it goes for the monsters after the player first, else the nearest in its aggro range, else
/// follows the player, and dies after the skill's duration or when the monsters' hits take its life. Its level, and so
/// its life and damage, come from the gem's level (MinionGemLevelScaling), as do the limit (the MinionType's LimitStat)
/// and the duration (base_skill_effect_duration); the cone and the follow distances are ours. The monsters go for the
/// nearest of the player and its minions, or for whoever hit them last.
/// </summary>
public sealed partial class InstanceSessionPoe2
{
    /// <summary>Unearth's raise: this long after the cast starts (its 950 ms cast; ours), over corpses up to
    /// <see cref="UnearthRange"/> cells away within <see cref="UnearthHalfAngle"/> degrees of the aim.</summary>
    public const double UnearthDelay = 0.5, UnearthRange = 50, UnearthHalfAngle = 45, UnearthAimRadius = 12, UnearthFeetRadius = 8;

    /// <summary>The most minions at once (the oldest dies for a new one) and how long one lives (seconds), for a skill
    /// whose gem gives neither (gems.json "minionLimit" and "durationMs"; Unearth's gem gives 8 at level 1 and 15 s).</summary>
    public const int MinionLimit = 5;
    public const double MinionSeconds = 15;

    /// <summary>A minion without a target starts following the player once farther than this from it, and stops once
    /// within <see cref="MinionFollow"/>.</summary>
    public const double MinionLeash = 10, MinionFollow = 5;

    /// <summary>How far a minion looks for a monster, and how far from the player it will chase one (cells).</summary>
    public const double MinionAggro = 40, MinionChase = 50;

    /// <summary>How often a minion decides (seconds); every 0.25 s, as the monsters, it was slow to turn on an attacker
    /// (live 2026-11-29). A monster waking up or swinging at the player also has the idle minions decide at once.</summary>
    public const double MinionDecisionSeconds = 0.1;

    /// <summary>How near a minion goes before it swings (cells): the Bone Crawler's MaximumAttackDistance (12) let it
    /// swing from where its hit then mostly missed a moving target (live 2026-11-29); and the leeway its hit allows for
    /// the target's move during the swing.</summary>
    public const int MinionSwingReach = 6, MinionHitLeeway = 6;

    /// <summary>A monster this near the player, or awake, is a minion's choice before the others (cells).</summary>
    public const double MinionGuard = 20;

    /// <summary>A raised minion stands this long before it acts (seconds; ours).</summary>
    public const double MinionRiseSeconds = 0.3;

    /// <summary>A monster goes for whoever hit it for this long (seconds), then for the nearest again; and it keeps its
    /// target unless another is this many cells nearer (ours).</summary>
    public const double GrudgeSeconds = 4, RetargetCells = 3;

    private sealed class Minion
    {
        public uint Id;
        public required Poe2Monster Monster;
        public required MonsterWalk Walk;
        public double Expires, FreeAt, NextDecision;
        public double? Hit;
        public int HitTarget = -1, Target = -1, Life;
        public bool Following;
        // The skill that summoned it (its limit counts per skill), and the wave 64 kinds (InstanceSessionPoe2.MinionSkills.cs):
        // a persistent minion comes back after its resummon time; a ranged one (a Skeletal Sniper or mage) attacks from
        // its MaximumAttackDistance; monsters do not go for an untargetable one (Raging Spirits); its hits' elements.
        public uint SkillId;
        public bool Persistent, Ranged, Untargetable, Healer;
        public Poe2SkillKinds.Element Elements = Poe2SkillKinds.Element.Physical;
        // Commanded at a monster until FocusUntil (a use of its persistent skill).
        public int Focus = -1;
        public double FocusUntil;
        public int MaximumLife => (int)Math.Max(1, Monster.Object.Life);
    }

    // A raise once the cast is far enough: the minion type, limit and duration of the gem's level.
    private sealed record PendingRaise(double At, (int X, int Y) From, (int X, int Y) Aim, Poe2Monster Type, int Limit, double Seconds,
        uint SkillId = 0);

    private Poe2Monster? _minionType;
    private readonly Func<byte, Poe2Monster?>? _minionAt;
    private readonly Dictionary<int, Poe2Monster> _minionLevels = [];
    private readonly List<Minion> _minions = [];
    private readonly HashSet<int> _usedCorpses = [];
    private readonly List<PendingRaise> _raises = [];
    private readonly List<(double At, uint Id)> _removals = [];

    // The bodies of minions that died: corpses Unearth raises again (PoE2 raises from any corpse; the server's own list
    // left a dead Bone Crawler's body unusable, live 2026-11-29). The oldest goes away past MinionCorpseLimit.
    private readonly List<(uint Id, (int X, int Y) Cell)> _minionCorpses = [];

    public const int MinionCorpseLimit = 10;

    /// <summary>The player's live minions' object ids.</summary>
    public IReadOnlyList<uint> MinionIds { get { lock (_lock) return [.. _minions.Select(m => m.Id)]; } }

    /// <summary>A live minion's life (the server's), or null.</summary>
    public int? MinionLife(uint id) { lock (_lock) return FindMinion(id)?.Life; }

    /// <summary>A live minion's level (its type's), or null.</summary>
    public int? MinionLevel(uint id) { lock (_lock) return FindMinion(id)?.Monster.Level; }

    private Minion? FindMinion(uint id) => _minions.Find(m => m.Id == id);

    // The minion's types to register on entering: the player's level's and, with minionAt, one per level a socketed minion
    // gem raises it at (gems.json "minionLevel").
    private IReadOnlyList<Poe2Monster> MinionTypes()
    {
        if (_minionAt is { } make)
            foreach (var (gem, level) in _gems.Values)
                if (gem.Effect.Minion && Poe2SkillKinds.Of(gem.Effect.Id) is null
                    && gem.At(level)?.Combat is { MinionLevel: > 0 and <= 100 } c && !_minionLevels.ContainsKey(c.MinionLevel)
                    && make((byte)c.MinionLevel) is { } type)
                    _minionLevels[c.MinionLevel] = type;
        return [.. _minionType is { } own ? [own] : Array.Empty<Poe2Monster>(), .. _minionLevels.Values, .. SkillMinionTypes(), .. ViewerAllies];
    }

    // A minion skill used at the ground: its action, and the raise once the cast is far enough. The gem's level gives the
    // minion's level (a level not registered on entering, a gem cut since, raises the player's level's), limit and time.
    private byte[] UseMinionSkill(uint skillId, ushort flags, (int X, int Y) aim, double now)
    {
        CancelAttack(now);
        var (x, y) = Walk.Cell(now);
        var combat = GemCombat(skillId);
        var type = combat is { MinionLevel: > 0 } c && _minionLevels.TryGetValue(c.MinionLevel, out var leveled) ? leveled : _minionType;
        if (type is not null)
            _raises.Add(new(now + UnearthDelay, (x, y), aim, type, combat is { MinionLimit: > 0 } ? combat.MinionLimit : MinionLimit,
                combat is { DurationMs: > 0 } ? combat.DurationMs / 1000.0 : MinionSeconds, skillId));
        return InstanceSkillsPoe2.ActionStarted(PlayerId, x, y, x + aim.X, y + aim.Y, skillId, flags);
    }

    private static (int X, int Y) MinionCell(Minion m, double now) => m.Walk.Cell(now);

    private IEnumerable<byte[]> MinionTick(double now)
    {
        for (int r = 0; r < _removals.Count; r++)
            if (now >= _removals[r].At) { yield return RemoveWorldObject(_removals[r].Id); _removals.RemoveAt(r--); }
        for (int r = 0; r < _raises.Count; r++)
        {
            if (now < _raises[r].At) continue;
            var raise = _raises[r];
            _raises.RemoveAt(r--);
            foreach (var m in Raise(raise, now)) yield return m;
        }
        var player = Walk.Cell(now);
        for (int k = 0; k < _minions.Count; k++)
        {
            var m = _minions[k];
            if (now >= m.Expires || _playerLife <= 0 || m.Life <= 0)
            {
                foreach (var msg in Unsummon(k--, now)) yield return msg;
                continue;
            }
            if (m.Monster.Attack is not { } attack) continue;
            var at = MinionCell(m, now);
            if (m.Hit is double hitAt && now >= hitAt)
            {
                m.Hit = null;
                int t = m.HitTarget;
                if (m.Healer) foreach (var msg in MinionHeal(m, attack)) yield return msg;
                else if (t >= 0 && _monsterLife[t] > 0 && Distance(at, MonsterCell(t, now)) <= SwingReach(m, attack) + MinionHitLeeway)
                {
                    var target = MonsterCell(t, now);
                    Provoke(t, m.Id);
                    yield return TrackHit(InstanceSkillsPoe2.ActionHit(m.Id, MonsterId(t), InstanceSkillsPoe2.MeleeHitFlags,
                        InstanceSkillsPoe2.HitAngle(target.X - at.X, target.Y - at.Y)), t, now);
                    foreach (var msg in MinionDamagesMonster(m, t, _random.Next(attack.MinimumDamage, attack.MaximumDamage + 1), now)) yield return msg;
                }
            }
            if (m.Walk.Tick(now) is { } arrived) yield return SendWalk(m.Id, m.Walk, arrived, now);
            if (now < m.NextDecision || now < m.FreeAt) continue;
            foreach (var msg in DecideMinion(m, player, now)) yield return msg;
        }
    }

    // A monster woke up or swings at the player: the minions without a live target decide now, that monster first (they
    // waited for their next decision, and turned late, live 2026-11-29).
    private IEnumerable<byte[]> AlertMinions(int monster, double now)
    {
        if (_minions.Count == 0) yield break;
        var player = Walk.Cell(now);
        for (int k = 0; k < _minions.Count; k++)
        {
            var m = _minions[k];
            if (now < m.FreeAt || (m.Target >= 0 && _monsterLife[m.Target] > 0)) continue;
            foreach (var msg in DecideMinion(m, player, now, prefer: monster)) yield return msg;
        }
    }

    // What a minion does next: the monster `prefer` (one that just turned on the player), then those after the player,
    // then those after a minion or near the player, then any in its aggro range (the nearest of each; its own target
    // counts RetargetCells nearer, so that it does not swap between two). It swings in reach, else walks up; without a
    // target it follows the player.
    private IEnumerable<byte[]> DecideMinion(Minion m, (int X, int Y) player, double now, int prefer = -1)
    {
        if (m.Monster.Attack is not { } attack) yield break;
        m.NextDecision = now + MinionDecisionSeconds;
        var at = MinionCell(m, now);
        // A Skeletal Cleric tends the minions (InstanceSessionPoe2.MinionSkills.cs) and never engages.
        if (m.Healer)
        {
            foreach (var msg in DecideHealer(m, attack, at, player, now)) yield return msg;
            yield break;
        }
        // Commanded (a use of its persistent skill): that monster while it lives.
        if (m.Focus >= 0 && (now > m.FocusUntil || _monsterLife[m.Focus] <= 0)) m.Focus = -1;
        if (m.Focus >= 0) prefer = m.Focus;
        int best = -1, bestTier = -1;
        double bestRank = double.MaxValue;
        for (int i = 0; i < _monsters.Count; i++)
        {
            if (_monsterLife[i] <= 0) continue;
            var c = MonsterCell(i, now);
            double d = Distance(at, c), fromPlayer = Distance(player, c);
            if (fromPlayer > MinionChase && i != prefer) continue;
            var s = _monsterStates[i];
            int tier = i == prefer ? 4 : s.Aggro && s.Target is null ? 2 : s.Aggro || fromPlayer <= MinionGuard ? 1 : d <= MinionAggro ? 0 : -1;
            if (tier < 0) continue;
            double rank = i == m.Target ? d - RetargetCells : d;
            if (tier > bestTier || (tier == bestTier && rank < bestRank)) (best, bestRank, bestTier) = (i, rank, tier);
        }
        m.Target = best;
        (int X, int Y) goal;
        double stopAt;
        if (best >= 0)
        {
            m.Following = false;
            var c = MonsterCell(best, now);
            // A ranged minion also needs a clear line (its shot stops at a wall).
            if (Distance(at, c) <= SwingReach(m, attack) && (!m.Ranged || ShotLineClear(at, c)))
            {
                if (m.Walk.Stop(now) is { } stop) yield return SendWalk(m.Id, m.Walk, stop, now);
                // Pain Offering's attack and cast speed shortens the attack (InstanceSessionPoe2.MinionSkills.cs).
                double more = MinionSpeedMore(m, now), seconds = attack.AttackMs / 1000.0 / more;
                double contact = attack.ContactMs > 0 ? attack.ContactMs / 1000.0 / more : seconds * ContactPoint;
                // The animation clock: the minion's clip (its variety's melee or shot key, chosen by the action's own
                // sequence) lands at its contact.
                ushort sequence = NextActionSequence(m.Id);
                if (m.Monster.Variety is { } mv && ClockedAction(m.Monster,
                        AnimationKeyOf(m.Monster, m.Ranged && mv.Ranged is { } r ? r.Effect : mv.AttackEffect), at, c, attack.AttackMs,
                        melee: !m.Ranged, sequence) is { } clocked)
                    (contact, seconds) = (clocked.Contact / more, clocked.Duration / more);
                m.Hit = now + contact + (m.Ranged ? Distance(at, c) / MinionShotCellsPerSecond : 0);
                m.HitTarget = best;
                m.FreeAt = now + seconds;
                yield return InstanceSkillsPoe2.ActionStarted(m.Id, at.X, at.Y, c.X, c.Y, ActorSkillsPoe2.FirstSkillId,
                    MonsterActionFlags, MonsterId(best), sequence);
                yield break;
            }
            (goal, stopAt) = (c, Math.Max(1, SwingReach(m, attack) - 1));
        }
        else
        {
            // Following: from past the leash until within MinionFollow, the route planned again at each decision (the
            // walk turns with the player instead of standing until the player is out of the leash again).
            double fromPlayer = Distance(at, player);
            if (fromPlayer > MinionLeash) m.Following = true;
            if (!m.Following || fromPlayer <= MinionFollow)
            {
                m.Following = false;
                if (m.Walk.Walking && m.Walk.Stop(now) is { } stop) yield return SendWalk(m.Id, m.Walk, stop, now);
                yield break;
            }
            (goal, stopAt) = (player, MinionFollow - 1);
        }
        foreach (var msg in WalkMinion(m, at, goal, stopAt, now)) yield return msg;
    }

    private static int SwingReach(Poe2Monsters.Attack attack) => Math.Min(attack.Reach, MinionSwingReach) + ReachSlack;

    // A ranged minion attacks from its MaximumAttackDistance, at most MinionRangedReach; a melee one as above.
    private static int SwingReach(Minion m, Poe2Monsters.Attack attack) =>
        m.Ranged ? Math.Min(attack.Reach, MinionRangedReach) : SwingReach(attack);

    private IEnumerable<byte[]> WalkMinion(Minion m, (int X, int Y) at, (int X, int Y) goal, double stopAt, double now)
    {
        (int X, int Y) next;
        if (_walkable is { } walkable) next = GridPath.Next(walkable, at, goal, stopAt, body: BodyRadius(m.Monster.Variety));
        else
        {
            double d = Distance(at, goal), share = d <= stopAt ? 0 : (d - stopAt) / d;
            next = ((int)Math.Round(at.X + (goal.X - at.X) * share), (int)Math.Round(at.Y + (goal.Y - at.Y) * share));
        }
        m.Walk.Speed = Math.Max(1, m.Monster.Variety?.MovementSpeed ?? 30) * MonsterSpeedScale;
        if (m.Walk.Go(next, now, MonsterCorrectionSeconds) is { } order) yield return SendWalk(m.Id, m.Walk, order, now);
    }

    // Who the i-th monster goes for (its Target: a minion's id, null for the player) and where that is: whoever hit it in
    // the last GrudgeSeconds while alive, else the nearest of the player and the minions.
    private (int X, int Y) MonsterTarget(int i, (int X, int Y) at, (int X, int Y) player, double now)
    {
        var s = _monsterStates[i];
        if (s.Grudge is uint by)
        {
            if (double.IsNaN(s.GrudgeAt)) s.GrudgeAt = now;     // Provoke has no time: the hit's decision stamps it
            if (now - s.GrudgeAt > GrudgeSeconds) s.Grudge = null;
            else if (by == PlayerId) { s.Target = null; return player; }
            else if (FindMinion(by) is { } hitter) { s.Target = by; return MinionCell(hitter, now); }
            else s.Grudge = null;
        }
        (uint? Id, (int X, int Y) Cell, double Rank) best = (null, player, Distance(at, player) - (s.Target is null ? RetargetCells : 0));
        foreach (var m in _minions)
        {
            if (m.Untargetable) continue;      // Raging Spirits: enemies do not engage them
            var c = MinionCell(m, now);
            double rank = Distance(at, c) - (s.Target == m.Id ? RetargetCells : 0);
            if (rank < best.Rank) best = (m.Id, c, rank);
        }
        s.Target = best.Id;
        return best.Cell;
    }

    // A monster's swing at a minion lands if the minion is still in reach: the damage roll off its life (0x1cf on the
    // minion); at 0 it dies as at the end of its time.
    private IEnumerable<byte[]> MonsterHitMinion(int i, Poe2Monsters.Attack attack, uint id, double now)
    {
        int k = _minions.FindIndex(m => m.Id == id);
        if (k < 0 || Distance(_monsterStates[i].SwingFrom, MinionCell(_minions[k], now)) > MonsterReach(i) + DodgeSlack) yield break;
        var m = _minions[k];
        // Enfeeble on the monster, Bone Offering on the minion (InstanceSessionPoe2.Curses.cs / .MinionSkills.cs).
        int damage = (int)Math.Round(_random.Next(attack.MinimumDamage, attack.MaximumDamage + 1) * MonsterDamageMore(i, now)
            * MinionTakenMore(m, now), MidpointRounding.AwayFromZero);
        int before = m.Life;
        m.Life = Math.Max(0, m.Life - damage);
        measure?.Emit("pool", now, MonsterId(i), m.Id, new { pool = "life", cause = "damage", before, after = m.Life, maximum = m.MaximumLife, rolled = damage, owner = PlayerId });
        if (m.Life > 0)
        {
            yield return InstanceCombatPoe2.LifeUpdate(m.Id, m.Life);
            yield break;
        }
        foreach (var msg in Unsummon(k, now)) yield return msg;
    }

    // The client was paused: the minions' timers move on by the pause too.
    private void ShiftMinions(double seconds)
    {
        foreach (var m in _minions)
        {
            m.Walk.Shift(seconds);
            (m.Expires, m.FreeAt, m.NextDecision) = (m.Expires + seconds, m.FreeAt + seconds, m.NextDecision + seconds);
            if (m.Hit is double hit) m.Hit = hit + seconds;
        }
        for (int r = 0; r < _raises.Count; r++) _raises[r] = _raises[r] with { At = _raises[r].At + seconds };
        ShiftSkillKinds(seconds);
    }

    // Unearth's raise: a minion from each unused corpse in the cone (at most the limit), the corpse taken away; past the
    // limit the oldest minion dies.
    private IEnumerable<byte[]> Raise(PendingRaise raise, double now)
    {
        var (from, aim, type) = (raise.From, raise.Aim, raise.Type);
        double aimLength = Math.Sqrt((double)aim.X * aim.X + (double)aim.Y * aim.Y);
        var corpses = Enumerable.Range(0, _monsters.Count)
            .Where(i => _monsterLife[i] <= 0 && !_usedCorpses.Contains(i))
            .Select(i => (Index: i, Id: MonsterId(i), Cell: MonsterCell(i, now)))
            .Concat(_minionCorpses.Select(c => (Index: -1, c.Id, c.Cell)))
            .Where(c => InCone(from, aim, aimLength, c.Cell))
            .OrderBy(c => Distance(from, c.Cell))
            .Take(raise.Limit)
            .ToList();
        foreach (var (index, corpseId, cell) in corpses)
        {
            if (index >= 0) _usedCorpses.Add(index);
            else _minionCorpses.RemoveAll(c => c.Id == corpseId);
            yield return RemoveWorldObject(corpseId);
            foreach (var msg in SpawnMinion(type, cell, raise.Seconds, raise.SkillId, raise.Limit, now)) yield return msg;
        }
    }

    // A new minion of `type` at `cell` for `seconds` (infinity: persistent), summoned by skillId; past `limit` minions of
    // that skill the oldest dies first. The creation (0x2f7) and the Actor's hands (0x324), as a monster's.
    private IEnumerable<byte[]> SpawnMinion(Poe2Monster type, (int X, int Y) cell, double seconds, uint skillId, int limit,
        double now, Action<Minion>? setup = null)
    {
        var sent = new List<byte[]>();
        while (limit > 0 && _minions.Count(m => m.SkillId == skillId) >= limit)
            sent.AddRange(Unsummon(_minions.FindIndex(m => m.SkillId == skillId), now));
        var minion = new Minion
        {
            Id = _nextItemId++, Monster = type, Walk = new MonsterWalk(cell.X, cell.Y, Math.Max(1, type.Variety?.MovementSpeed ?? 30)),
            Expires = now + seconds, FreeAt = now + MinionRiseSeconds, Life = (int)Math.Max(1, type.Object.Life), SkillId = skillId,
            Ranged = (type.Variety?.MaximumAttackDistance ?? 0) >= RangedMinionDistance,
            Healer = Poe2SkillKinds.IsHealer(type.VarietyId),
        };
        setup?.Invoke(minion);
        _minions.Add(minion);
        measure?.Emit("minion_spawn", now, PlayerId, minion.Id, new { type = type.VarietyId, maximum = minion.MaximumLife,
            expires = double.IsFinite(minion.Expires) ? (double?)minion.Expires : null }, skillId);
        var obj = type.Object with { GridX = cell.X, GridY = cell.Y, Team = 0 };
        sent.Add(InstanceProtocolPoe2.CreateObject(minion.Id, InstanceEntities.ObjectTypeHash(type.TypePath), obj.Blob()));
        if (obj.Skills is { Count: > 0 }) sent.Add(InstanceSkillsPoe2.WeaponRecords(minion.Id, InstanceSkillsPoe2.UnarmedType));
        return sent;
    }

    /// <summary>A minion whose variety attacks from this far or farther (MaximumAttackDistance, cells) is ranged: the
    /// Skeletal Sniper, Arsonist and mages (80); it attacks from up to <see cref="MinionRangedReach"/> with a clear line,
    /// and its hit lands after the shot's flight at <see cref="MinionShotCellsPerSecond"/> (ours).</summary>
    public const int RangedMinionDistance = 30, MinionRangedReach = 40;
    public const double MinionShotCellsPerSecond = 80;

    private static bool InCone((int X, int Y) from, (int X, int Y) aim, double aimLength, (int X, int Y) cell)
    {
        double dx = cell.X - from.X, dy = cell.Y - from.Y, d = Math.Sqrt(dx * dx + dy * dy);
        if (d > UnearthRange) return false;
        // At the player's feet: 8 cells, as the server's cell of the player can be a few off the client's (a corpse right
        // under the player was not raised with 3, live 2026-11-29).
        if (d <= UnearthFeetRadius || aimLength == 0) return true;
        // Near where the player aimed (the cone alone still left corpses by the cursor, live 2026-11-29).
        double ax = cell.X - from.X - aim.X, ay = cell.Y - from.Y - aim.Y;
        if (ax * ax + ay * ay <= UnearthAimRadius * UnearthAimRadius) return true;
        double cos = (dx * aim.X + dy * aim.Y) / (d * aimLength);
        return cos >= Math.Cos(UnearthHalfAngle * Math.PI / 180);
    }

    // The k-th minion dies (life 0 plays its death); its body stays as a corpse to raise again.
    private IEnumerable<byte[]> Unsummon(int k, double now)
    {
        var m = _minions[k];
        _minions.RemoveAt(k);
        yield return InstanceCombatPoe2.LifeUpdate(m.Id, 0);
        // A persistent minion comes back after its resummon time (InstanceSessionPoe2.MinionSkills.cs).
        MinionDied(m, now);
        _minionCorpses.Add((m.Id, MinionCell(m, now)));
        while (_minionCorpses.Count > MinionCorpseLimit)
        {
            yield return RemoveWorldObject(_minionCorpses[0].Id);
            _minionCorpses.RemoveAt(0);
        }
    }
}
