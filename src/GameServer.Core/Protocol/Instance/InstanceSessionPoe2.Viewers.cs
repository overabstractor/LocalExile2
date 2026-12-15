using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

// What the stream's viewers do to the game (Game_POE2_VIEWERS=1; the Gateway's Program.Poe2Viewers.cs has the port and the
// list of codes). Requests wait in a queue while the client loads, is paused or the player is dead, and the next free
// frame runs them, so no gift is lost. The viewer's name is on the monster itself (ObjectMagicProperties' custom name) and
// on a chat line.
public sealed partial class InstanceSessionPoe2
{
    /// <summary>A viewer's request. <paramref name="Choice"/>: part of a monster's Id or name, or an item's; null for any.
    /// <paramref name="Amount"/>: how many, or a percentage; <paramref name="Seconds"/>: how long.</summary>
    public sealed record ViewerCommand(string Code, string Viewer, string? Choice = null, int Amount = 0, double Seconds = 0);

    private readonly List<ViewerCommand> _viewerQueue = [];

    /// <summary>The most requests kept waiting; more are refused (an hour of gifts at the rate they run).</summary>
    public const int ViewerQueueLimit = 2000;

    /// <summary>Seconds between two requests, so that each one is seen; with many waiting they come faster, down to the
    /// second one: a rain of gifts is over in a couple of seconds instead of lagging behind the stream.</summary>
    private const double ViewerPace = 0.35, ViewerRushPace = 0.08;

    /// <summary>The requests waiting from which the pace is the fastest.</summary>
    private const int ViewerRush = 10;

    private double ViewerGap => ViewerPace - (ViewerPace - ViewerRushPace) * Math.Min(1, _viewerQueue.Count / (double)ViewerRush);

    /// <summary>The viewers' monsters alive at once (Game_POE2_VIEWER_MAX); the rest wait in the queue for one to die.</summary>
    public int ViewerMonstersAtOnce { get; set; } = 12;

    /// <summary>Cells from the player at which a viewer's monster appears (nearest, farthest).</summary>
    private const int ViewerNear = 14, ViewerFar = 24;

    /// <summary>Seconds a viewer's dead monster stays before its place is used again.</summary>
    private const double ViewerCorpseSeconds = 6;

    private double _viewerNext, _viewerSpeedUntil = double.NegativeInfinity, _viewerFreezeUntil = double.NegativeInfinity;
    private int _viewerSpeedPercent;
    private readonly Dictionary<int, double> _viewerDied = [];

    /// <summary>Wait for the client's end of loading (C→S 0x221) before the monsters act and the viewers' requests run
    /// (set by the Gateway for 1.0.0, which sends it in every area); off in the tests.</summary>
    public bool WaitForClient { get; set; }

    /// <summary>The client has finished loading the area.</summary>
    public bool ClientReady { get; private set; }

    /// <summary>Seconds after the loading screen in which nothing attacks the player.</summary>
    private const double ArrivalGraceSeconds = 3;

    private double _clientReadyAt = double.PositiveInfinity, _enteredAt = double.NaN;

    /// <summary>C→S 0x221 (3 bytes): sent once the loading screen is gone.</summary>
    public const ushort LoadedId = 0x221;

    private void NoteClientReady(double now)
    {
        if (ClientReady) return;
        (ClientReady, _clientReadyAt) = (true, now);
    }

    // The monsters wait for the client, and a few seconds more; without its message, at most 90 s.
    private bool HoldMonsters(double now)
    {
        if (!WaitForClient) return false;
        if (double.IsNaN(_enteredAt)) _enteredAt = now;
        if (!ClientReady && now - _enteredAt > 90) NoteClientReady(now);
        return now < _clientReadyAt + ArrivalGraceSeconds;
    }

    /// <summary>Queues a viewer's request; false when the queue is full.</summary>
    public bool QueueViewer(ViewerCommand command)
    {
        lock (_lock)
        {
            if (_viewerQueue.Count >= ViewerQueueLimit) return false;
            _viewerQueue.Add(command);
            return true;
        }
    }

    /// <summary>The requests waiting, taken out to go on in the next area's session.</summary>
    public IReadOnlyList<ViewerCommand> TakeViewerQueue()
    {
        lock (_lock)
        {
            var all = _viewerQueue.ToArray();
            _viewerQueue.Clear();
            return all;
        }
    }

    /// <summary>What <c>status</c> answers: whether the player is in the world, its life, the area, the queue.</summary>
    public object ViewerStatus()
    {
        lock (_lock)
            return new
            {
                inWorld = InWorld && ClientReady, area = _area?.Id, town = _area?.Town ?? false, level = _level, life = _playerLife,
                maximumLife = _maximumLife, mana = _playerMana, maximumMana = _maximumMana, gold = _gold,
                cell = CellText(), speedPercent = _viewerSpeedPercent, frozen = !double.IsInfinity(_viewerFreezeUntil),
                queued = _viewerQueue.Count, monsters = ViewerMonstersAlive(), allies = _minions.Count,
            };
    }

    private string CellText()
    {
        var cell = Walk.Cell(_viewerTickAt);
        return $"{cell.X},{cell.Y}";
    }

    private double _viewerTickAt;

    private int ViewerMonstersAlive() =>
        Enumerable.Range(0, _monsters.Count).Count(i => _monsters[i].ViewerSlot && !_dormant[i] && _monsterLife[i] > 0 && !LeftBehind(i));

    /// <summary>Cells from the player past which a viewer's monster no longer counts: its place can be used again.</summary>
    private const int ViewerFarAway = 170;

    private bool LeftBehind(int i) => Distance(MonsterCell(i, _viewerTickAt), Walk.Cell(_viewerTickAt)) > ViewerFarAway;

    private IEnumerable<byte[]> ViewerTick(double now)
    {
        _viewerTickAt = now;
        foreach (var m in ViewerEffectsTick(now)) yield return m;
        if (_viewerQueue.Count == 0 || now < _viewerNext || _pausedAt is not null || _playerLife <= 0
            || LeavingTo is not null || WaitForClient && !ClientReady) yield break;
        // Monsters wait for a free place, in order; the rest of the effects go past them. In a town the player cannot
        // attack: they wait for him to leave it.
        bool full = _area is { Town: true } || ViewerMonstersAlive() >= ViewerMonstersAtOnce;
        int at = full ? _viewerQueue.FindIndex(c => !IsViewerSpawn(c.Code) || c.Code == "spawn_ally") : 0;
        if (at < 0) yield break;
        var next = _viewerQueue[at];
        _viewerQueue.RemoveAt(at);
        _viewerNext = now + ViewerGap;
        List<byte[]> sent;
        string? said;
        try { (sent, said) = RunViewer(next, now); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            (sent, said) = ([], null);
            Console.WriteLine($"[viewers] {next.Code}: {e.GetType().Name}: {e.Message}");
        }
        foreach (var m in sent) yield return m;
        if (said is not null) yield return InstanceShopPoe2.ChatLine($"{next.Viewer}: {said}");
    }

    private static bool IsViewerSpawn(string code) => code is "spawn" or "spawn_boss" or "horde" or "spawn_ally";

    /// <summary>The codes <see cref="RunViewer"/> knows.</summary>
    public static readonly IReadOnlySet<string> ViewerCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        "spawn", "spawn_boss", "horde", "spawn_ally", "ally_army", "kill_enemies", "freeze_enemies", "damage", "kill", "freeze", "slow", "speed",
        "drain_mana", "heal", "restore_mana", "gold", "loot", "item", "level_up", "teleport", "send_to_town",
    };

    private (List<byte[]> Sent, string? Said) RunViewer(ViewerCommand c, double now)
    {
        int amount = c.Amount;
        switch (c.Code)
        {
            case "spawn":
            case "spawn_boss":
                return SpawnViewerMonsters(c, Math.Clamp(amount <= 0 ? 1 : amount, 1, 500), boss: c.Code == "spawn_boss", now);
            case "horde":
                return SpawnViewerMonsters(c with { Choice = null }, Math.Clamp(amount <= 0 ? 8 : amount, 2, 500), boss: false, now);
            case "spawn_ally":
                return SpawnViewerAllies(c, Math.Clamp(amount <= 0 ? 1 : amount, 1, 8), c.Seconds <= 0 ? 60 : Math.Min(c.Seconds, 600), now);
            case "ally_army":
                return SpawnViewerAllies(c with { Choice = null }, Math.Clamp(amount <= 0 ? 6 : amount, 2, 12), c.Seconds <= 0 ? 60 : Math.Min(c.Seconds, 600), now, mixed: true);
            case "kill_enemies":
            {
                var sent = new List<byte[]>();
                int killed = 0;
                foreach (int i in NearMonsters(60, now))
                {
                    // A boss with phases only loses the one it is in.
                    sent.AddRange(DamageMonster(i, _monsterLife[i] * 2 + 10, now));
                    if (_monsterLife[i] <= 0) killed++;
                }
                return (sent, killed > 0 ? $"x{killed} KO" : sent.Count > 0 ? "BOSS HIT" : "no enemies near");
            }
            case "freeze_enemies":
            {
                double seconds = Math.Clamp(c.Seconds <= 0 ? 5 : c.Seconds, 1, 30);
                var sent = new List<byte[]>();
                foreach (int i in NearMonsters(60, now))
                {
                    SpellFreeze(i, now + seconds);
                    sent.AddRange(ApplyBuff(MonsterId(i), "frozen", seconds, now));
                }
                return (sent, $"FREEZE {seconds:0}s");
            }
            case "damage":
            {
                // A share of the maximum life; it leaves 1 life ("kill" is the one that kills).
                int share = Math.Clamp(amount <= 0 ? 25 : amount, 1, 99);
                int damage = Math.Min(Math.Max(1, _maximumLife * share / 100), _playerLife + _playerEnergyShield - 1);
                return ([.. GroundDamagePlayer(damage, now)], $"-{share}%");
            }
            case "kill":
                return ([.. GroundDamagePlayer(_playerLife + _playerEnergyShield, now)], "KO");
            case "freeze":
            {
                double seconds = Math.Clamp(c.Seconds <= 0 ? 3 : c.Seconds, 0.5, 15);
                (_attack, _queuedUse) = (null, null);
                CutPlayerAction(now);
                _playerFrozenUntil = Math.Max(_playerFrozenUntil, now + seconds);
                _viewerFreezeUntil = _playerFrozenUntil;
                HoldWalk(_playerFrozenUntil, now);
                // The client stands still by the interruption; its own frozen buff gives the ice.
                return ([.. ApplyBuff(PlayerId, "frozen", seconds, now)], $"FREEZE {seconds:0}s");
            }
            case "slow":
            case "speed":
            {
                double seconds = Math.Clamp(c.Seconds <= 0 ? 15 : c.Seconds, 1, 300);
                int percent = c.Code == "slow" ? -Math.Clamp(amount <= 0 ? 50 : amount, 5, 90) : Math.Clamp(amount <= 0 ? 60 : amount, 5, 300);
                (_viewerSpeedPercent, _viewerSpeedUntil) = (percent, now + seconds);
                return ([.. ViewerSpeed(now)], $"{(percent < 0 ? "SLOW" : "SPEED")} {percent:+0;-0}% {seconds:0}s");
            }
            case "drain_mana":
                _playerMana = Math.Max(0, _playerMana - _maximumMana * Math.Clamp(amount <= 0 ? 100 : amount, 1, 100) / 100);
                return ([InstanceCombatPoe2.LifeUpdate(PlayerId, _playerMana, InstanceCombatPoe2.ManaPool)], "-mana");
            case "heal":
                _playerLife = Math.Min(_maximumLife, _playerLife + Math.Max(1, _maximumLife * Math.Clamp(amount <= 0 ? 100 : amount, 1, 100) / 100));
                return ([InstanceCombatPoe2.LifeUpdate(PlayerId, _playerLife)], "+life");
            case "restore_mana":
                _playerMana = _maximumMana;
                return ([InstanceCombatPoe2.LifeUpdate(PlayerId, _playerMana, InstanceCombatPoe2.ManaPool), .. RefillFlasks()], "+mana");
            case "gold":
            {
                int gold = Math.Clamp(amount <= 0 ? 100 : amount, 1, 1_000_000);
                _gold = (uint)Math.Min(uint.MaxValue, (ulong)_gold + (ulong)gold);
                ProgressChanged();
                return ([GoldMessage()], $"+{gold} gold");
            }
            case "loot":
                return LootRain(Math.Clamp(amount <= 0 ? 10 : amount, 1, 60), now);
            case "item":
                return DropNamedItem(c.Choice, Math.Clamp(amount <= 0 ? 1 : amount, 1, 20), now);
            case "level_up":
                return GiveLevels(Math.Clamp(amount <= 0 ? 1 : amount, 1, 10));
            case "teleport":
            {
                if (RandomCell(60, 160, now) is not { } cell) return ([], "no room to teleport");
                (_attack, _queuedUse, _approach, _held) = (null, null, null, null);
                CancelPickup(now);
                Walk.Place(cell.X, cell.Y, now);
                return ([InstanceMovementPoe2.Teleport(PlayerId, cell.X, cell.Y)], "TELEPORT");
            }
            case "send_to_town":
            {
                if (_area is null or { Town: true }) return ([], "already in town");
                // What waits behind goes on in the town (the Gateway moves the queue to the next session).
                return LeaveFor(ViewerTown) is { } change ? ([change], "TOWN!") : ([], null);
            }
            default:
                return ([], null);
        }
    }

    /// <summary>Clearfell Encampment, where <c>send_to_town</c> sends the player.</summary>
    private const ushort ViewerTown = 0x3f70;

    // The live monsters within `cells` of the player.
    private List<int> NearMonsters(int cells, double now)
    {
        var player = Walk.Cell(now);
        return [.. Enumerable.Range(0, _monsters.Count).Where(i => !_dormant[i] && _monsterLife[i] > 0 && !WaitingToEmerge(i)
            && Distance(MonsterCell(i, now), player) <= cells)];
    }

    // A walkable cell between two distances from the player, with a clear line when there is one; null when none is found.
    private (int X, int Y)? RandomCell(int near, int far, double now, bool line = false)
    {
        var player = Walk.Cell(now);
        for (int n = 0; n < 60; n++)
        {
            double angle = _random.NextDouble() * Math.Tau, d = near + _random.NextDouble() * (far - near);
            var cell = ((int)Math.Round(player.X + d * Math.Cos(angle)), (int)Math.Round(player.Y + d * Math.Sin(angle)));
            if (_walkable is not { } walkable) return cell;
            if (walkable(cell.Item1, cell.Item2) && (!line || n > 40 || ShotLineClear(cell, player))) return cell;
        }
        return null;
    }

    private bool ViewerMatches(int i, string? choice) => ViewerMatches(_monsters[i], choice);

    // By its name or its Id, letters and digits only: "death_knight", "Death Knight" and "DeathKnight1" are the same.
    private static bool ViewerMatches(Poe2Monster m, string? choice) => Plain(choice) is not { Length: > 0 } wanted
        || Plain(m.Variety?.Name).Contains(wanted, StringComparison.Ordinal) || Plain(m.VarietyId).Contains(wanted, StringComparison.Ordinal);

    private static string Plain(string? text) => new([.. (text ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    // A place for a viewer's monster of the kind asked for: a dormant one, else a dead one's once its body has been seen.
    private int ViewerPlace(string? choice, bool boss, List<byte[]> sent, double now)
    {
        var fits = Enumerable.Range(0, _monsters.Count)
            .Where(i => _monsters[i].ViewerSlot && _monsters[i].ViewerBoss == boss && ViewerMatches(i, choice)).ToList();
        var free = fits.Where(i => _dormant[i]).ToList();
        if (free.Count > 0) return free[_random.Next(free.Count)];
        int old = fits.Where(i => _monsterLife[i] <= 0 && _viewerDied.TryGetValue(i, out double at) && now - at > ViewerCorpseSeconds)
            .DefaultIfEmpty(-1).First();
        if (old < 0) old = fits.Where(i => _monsterLife[i] > 0 && LeftBehind(i)).DefaultIfEmpty(-1).First();
        if (old < 0) return -1;
        sent.Add(InstanceProtocolPoe2.RemoveObject(MonsterId(old)));
        _viewerDied.Remove(old);
        _bosses.Remove(old);
        _dormant[old] = true;
        _usedCorpses.Add(old);
        return old;
    }

    private (List<byte[]> Sent, string? Said) SpawnViewerMonsters(ViewerCommand c, int count, bool boss, double now)
    {
        var sent = new List<byte[]>();
        var kinds = new List<string>();
        int room = boss ? count : Math.Min(count, ViewerMonstersAtOnce - ViewerMonstersAlive());
        for (int n = 0; n < room; n++)
        {
            int k = ViewerPlace(c.Choice, boss, sent, now);
            // No such kind, or all of its places taken: another one comes, no gift is lost.
            if (k < 0 && c.Choice is not null) k = ViewerPlace(null, boss, sent, now);
            if (k < 0 || RandomCell(ViewerNear, ViewerFar, now, line: true) is not { } cell) break;
            var named = _monsters[k].Object with { CustomName = c.Viewer, Rarity = boss ? MonsterRarity.Unique : MonsterRarity.Rare };
            // A boss's state was made on entering, from its nameless object: WakeDormant makes it again from this one.
            foreach (var (state, value) in ScriptFor(_monsters[k].VarietyId)?.Intro?.StartStates ?? []) named = named.WithState(state, value);
            _bosses.Remove(k);
            _addObjects[k] = named;
            sent.AddRange(WakeDormant(k, cell, now, emerge: false));
            kinds.Add(_monsters[k].Variety?.Name ?? _monsters[k].VarietyId.Split('/')[^1]);
        }
        // What did not fit now comes when there is room again.
        if (!_monsters.Any(m => m.ViewerSlot && m.ViewerBoss == boss)) return (sent, boss ? "no boss here" : "no monsters here");
        if (count > kinds.Count)
        {
            var rest = c with { Amount = count - kinds.Count };
            if (kinds.Count > 0) _viewerQueue.Insert(0, rest);
            else
            {
                // No place or no free cell right now: last in the queue, so the others go on.
                _viewerQueue.Add(rest);
                if (_viewerQueue.All(q => IsViewerSpawn(q.Code))) _viewerNext = now + 1;
                return (sent, null);
            }
        }
        var names = kinds.Distinct().ToList();
        return (sent, names.Count > 2 ? $"HORDE x{kinds.Count}" : string.Join(" + ", names) + (kinds.Count > 1 ? $" x{kinds.Count}" : ""));
    }

    private (List<byte[]> Sent, string? Said) SpawnViewerAllies(ViewerCommand c, int count, double seconds, double now, bool mixed = false)
    {
        var sent = new List<byte[]>();
        var kinds = ViewerAllies.Where(a => ViewerMatches(a, c.Choice)).ToList();
        if (kinds.Count == 0) kinds = [.. ViewerAllies];
        if (kinds.Count == 0) return ([], "no ally");
        var kind = kinds[_random.Next(kinds.Count)];
        for (int n = 0; n < count; n++)
        {
            if (RandomCell(4, 10, now) is not { } cell) break;
            if (mixed) kind = kinds[_random.Next(kinds.Count)];
            var named = kind with { Object = kind.Object with { CustomName = c.Viewer } };
            sent.AddRange(SpawnMinion(named, cell, seconds, ViewerAllySkill, 12, now));
        }
        return (sent, mixed ? $"ALLIES x{count}" : $"ally {kind.Variety?.Name ?? ""}{(count > 1 ? $" x{count}" : "")}");
    }

    /// <summary>The kinds of ally a viewer can send (the player's own minions), registered with the area's types.</summary>
    public IReadOnlyList<Poe2Monster> ViewerAllies { get; set; } = [];

    /// <summary>The skill id the viewers' allies count under (none of the player's).</summary>
    private const uint ViewerAllySkill = 0xfff0;

    // Items on the ground round the player, as a rare monster's drops.
    private (List<byte[]> Sent, string? Said) LootRain(int count, double now)
    {
        var drops = new List<Item>();
        var context = Poe2Drops.ForMonster(Math.Max(1, _level), MonsterRarity.Rare);
        for (int n = 0; n < 400 && drops.Count < count; n++)
            drops.AddRange(Poe2Drops.Roll(new Poe2DropTables(_itemTypes, _gemTable, _modTable, Uniques), context, _random).Take(count - drops.Count));
        return (DropRound(drops, now), drops.Count == 0 ? "no loot" : $"LOOT x{drops.Count}");
    }

    private (List<byte[]> Sent, string? Said) DropNamedItem(string? choice, int count, double now)
    {
        var types = _itemTypes.Values.Where(t => t.Id.Contains("/Currency/", StringComparison.Ordinal) && !string.IsNullOrEmpty(t.Name)).ToList();
        var type = types.FirstOrDefault(t => string.Equals(t.Name, choice, StringComparison.OrdinalIgnoreCase))
            ?? types.FirstOrDefault(t => choice is { Length: > 2 } && t.Name!.Contains(choice, StringComparison.OrdinalIgnoreCase));
        if (type is null) return ([], $"no item {choice}");
        int stack = Math.Max(1, type.MaxStack);
        var items = new List<Item>();
        for (int left = count; left > 0; left -= stack) items.Add(Poe2Items.Create(type, Math.Min(left, stack)));
        return (DropRound(items, now), $"{type.Name}{(count > 1 ? $" x{count}" : "")}");
    }

    private List<byte[]> DropRound(IReadOnlyList<Item> items, double now)
    {
        var sent = new List<byte[]>();
        foreach (var item in items)
        {
            var cell = RandomCell(3, 14, now) ?? Walk.Cell(now);
            var ground = new WorldItemObjectPoe2(cell.X, cell.Y, item);
            uint id = _nextItemId++;
            _groundItems[id] = ground;
            sent.Add(InstanceProtocolPoe2.CreateObject(id, InstanceEntities.ObjectTypeHash(WorldItemObjectPoe2.MetadataPath), ground.Blob()));
        }
        return sent;
    }

    private (List<byte[]> Sent, string? Said) GiveLevels(int count)
    {
        int target = Math.Min(_level + count, _levelStarts.Count);
        if (target <= _level) return ([], "top level");
        var sent = new List<byte[]>();
        _experience = _levelStarts[target - 1];
        sent.Add(InstanceProgressionPoe2.PlayerExperience(PlayerId, _experience));
        sent.AddRange(ReachLevel(target));
        return (sent, $"LEVEL {target}");
    }

    // The player's speed with the viewers' percentage, on the client and in the server's estimate of the walk.
    private IEnumerable<byte[]> ViewerSpeed(double now)
    {
        int own = CurrentSheet().MovementPercent;
        Walk.SetSpeed(_walkSpeed * (100 + _viewerSpeedPercent) / 100.0, now);
        int total = (int)Math.Round((100 + own) * (100 + _viewerSpeedPercent) / 100.0) - 100;
        return InstanceCombatPoe2.PlayerStatsUpdate(PlayerId, [(Poe2CharacterStats.MovementVelocityPermyriad, total * 100)]);
    }

    private IEnumerable<byte[]> ViewerEffectsTick(double now)
    {
        if (now >= _viewerSpeedUntil)
        {
            (_viewerSpeedUntil, _viewerSpeedPercent) = (double.PositiveInfinity, 0);
            if (_viewerSpeedStarted) foreach (var m in ViewerSpeed(now)) yield return m;
            _viewerSpeedStarted = false;
        }
        else if (!double.IsInfinity(_viewerSpeedUntil)) _viewerSpeedStarted = true;
        if (now >= _viewerFreezeUntil)
        {
            _viewerFreezeUntil = double.PositiveInfinity;
            foreach (var m in HideBuff(PlayerId, "frozen", now)) yield return m;
        }
        for (int i = 0; i < _monsters.Count; i++)
            if (_monsters[i].ViewerSlot && !_dormant[i] && _monsterLife[i] <= 0) _viewerDied.TryAdd(i, now);
    }

    private bool _viewerSpeedStarted;
}
