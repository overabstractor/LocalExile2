using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using GameServer.Core.Accounts;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;

// The instance server for the PoE2 client (Game_CLIENT=poe2; PORTING-POE2.md, wave 13). It needs none of the PoE1
// client, data or saves: it reads PoE2's opening, sends the area, then lets InstanceSessionPoe2 answer the client
// (the player after its 0x9a, echoes of its direction moves) and ends a server frame every 33 ms, without which the
// lockstep client neither runs nor draws its world.
partial class Program
{
    // Clearfell Encampment (WorldAreas G1_town, HASH16), for a ticket Auth does not know (a local test login through
    // the harness has none).
    const ushort Poe2FallbackArea = 0x3f70;

    // What the Gateway enters a PoE2 client with: Auth's area and character for the ticket, with the character's quest
    // flags (QuestFlags Ids) and activated waypoints (WorldAreas Ids).
    sealed record Poe2Ticket(ushort Area, uint Seed, ulong Instance, string Character, CharacterClass Class, int Level,
        IReadOnlyList<string> QuestFlags, IReadOnlyList<string> Waypoints, IReadOnlyList<int> Passives, uint Experience = 0, uint Gold = 0,
        IReadOnlyList<int>? Gems = null, IReadOnlyList<SavedItem>? Items = null,
        IReadOnlyList<int>? SkillSlots = null, byte WeaponSet = 0, IReadOnlyList<SavedItem>? Stash = null,
        IReadOnlyList<SavedStashFolder>? StashFolders = null, uint ShopPoints = 0, IReadOnlyList<uint>? Microtransactions = null,
        IReadOnlyList<SavedCosmeticPoe2>? Cosmetics = null, IReadOnlyList<SavedStashTab>? StashTabs = null,
        IReadOnlyList<uint>? MysteryBoxes = null, int CharacterSlots = 0, int CharacterSlotBase = 0,
        IReadOnlyList<SavedCheckpointsPoe2>? Checkpoints = null)
    {
        /// <summary>The character's account, its guild (null: none) and the guild stash's items (wave 60).</summary>
        public string? Account { get; init; }
        public SavedGuild? Guild { get; init; }
        public IReadOnlyList<SavedItem>? GuildStash { get; init; }
        /// <summary>The character's endgame Atlas (wave 105; null: none saved).</summary>
        public SavedAtlasPoe2? Atlas { get; init; }
    }

    // Game_POE2_TRACE=1 logs every decrypted client chunk (its first 48 bytes), to map new C→S messages.
    static readonly bool Poe2Trace = Environment.GetEnvironmentVariable("Game_POE2_TRACE") == "1";

    // The client build's message ids, as shifts from the code's (Poe2WireIds): 0.5.5f's unless Game_POE2_ID_SHIFTS
    // gives others ("2f1:3": hex first id, shift; "0:0" for none, a 0.5.5e client), to find the ids of a new build.
    static readonly Poe2WireIds Poe2Ids = Environment.GetEnvironmentVariable("Game_POE2_ID_SHIFTS") is { Length: > 0 } shifts
        ? Poe2WireIds.Parse(shifts) : GameServer.Core.Protocol.Poe2Build.Is100 ? Poe2WireIds.Client100 : Poe2WireIds.Client055f;

    static bool IsPoe2Client =>
        string.Equals(Environment.GetEnvironmentVariable("Game_CLIENT"), "poe2", StringComparison.OrdinalIgnoreCase);

    static async Task<int> RunPoe2Gateway(int port, InstanceKeyring keyring)
    {
        var bind = IPAddress.Parse(Environment.GetEnvironmentVariable("Game_BIND") ?? "127.0.0.1");
        var listener = new TcpListener(bind, port);
        listener.Start();
        Console.WriteLine($"[gateway] PoE2 client: listening on {bind}:{port}");
        // The server's own level generation against every captured Act 1 area (in the background; drift shows in the log).
        var levels = ServerLevelsPoe2.Shared;
        Console.WriteLine($"[gateway] poe2 levels: {levels.Policy} (Game_POE2_SERVER_LEVELS: 1 prefers the generator, 0 turns it off)");
        if (Environment.GetEnvironmentVariable("Game_POE2_LEVEL_CHECK") != "0") _ = levels.CheckCaptures();
        Poe2RunFirst();
        StartPoe2LaterActs();   // wave 90, Game_POE2_LATER_ACTS=1
        StartPoe2Endgame();     // wave 105, Game_POE2_ENDGAME=1
        using var cts = new CancellationTokenSource();
        StartPoe2Viewers(cts.Token);
        Poe2GetReady();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        // Windows timers tick every 15.6 ms unless a process asks for finer: the 33 ms frames then came 31 or 46 ms
        // apart, and the lockstep client, which moves a frame at a time, hitched (measured 2026-11-29).
        bool fineTimer = OperatingSystem.IsWindows() && timeBeginPeriod(1) == 0;
        try
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(cts.Token); }
                catch (OperationCanceledException) { break; }
                catch (SocketException e)
                {
                    // A connection reset before it was accepted: the listener goes on.
                    Console.WriteLine($"[gateway] accept failed: {e.Message}");
                    continue;
                }
                _ = HandlePoe2Async(client, keyring, cts.Token);
            }
        }
        finally
        {
            listener.Stop();
            if (fineTimer) _ = timeEndPeriod(1);
        }
        Console.WriteLine("[gateway] stopped");
        return 0;
    }

    [DllImport("winmm.dll")]
    static extern uint timeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll")]
    static extern uint timeEndPeriod(uint milliseconds);

    // A client that has not sent its opening by then is dropped; unread client bytes above the cap close the connection.
    static readonly TimeSpan Poe2OpeningTimeout = TimeSpan.FromSeconds(10);
    const int Poe2UnreadCap = 64 * 1024;

    static async Task HandlePoe2Async(TcpClient client, InstanceKeyring keyring, CancellationToken stop)
    {
        string remote = "?";
        string reason = "closed by the client";
        Action? leaveInstance = null;   // wave 107
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            using (client)
            {
                remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
                client.NoDelay = true;
                Console.WriteLine($"[gateway] CONNECT {remote} (PoE2)");
                using var stream = client.GetStream();
                var buffer = new byte[8192];
                var pending = new List<byte>();
                InstanceOpeningPoe2? opening = null;
                using (var openingTime = CancellationTokenSource.CreateLinkedTokenSource(closed.Token))
                {
                    openingTime.CancelAfter(Poe2OpeningTimeout);
                    while (opening is null)
                    {
                        int n = await stream.ReadAsync(buffer, openingTime.Token);
                        if (n == 0) return;
                        pending.AddRange(buffer.AsSpan(0, n));
                        opening = InstanceOpeningPoe2.TryRead([.. pending]);
                    }
                }
                Console.WriteLine($"[gateway] {remote} PoE2 opening: ticket=0x{opening.Ticket:x8} address=0x{opening.Address:x8} " +
                    $"digest={Convert.ToHexString(opening.Digest)} time={opening.Time} flag={opening.Flag}");
                var ticket = await ResolvePoe2Ticket(remote, opening.Ticket);
                var (area, seed, instance) = (ticket.Area, ticket.Seed, ticket.Instance);
                // The area's walk grid and objects: its capture, or the server's own generation (ServerLevelsPoe2), started
                // now so it runs while the client loads the area.
                var areaData = ServerLevelsPoe2.Shared.Load(Poe2AreaId(area), seed);

                var ciphers = keyring.Ciphers(opening.Ticket);
                var gate = new SemaphoreSlim(1, 1);
                // The id as the client's build numbers it, encrypted in wire order (the caller holds the gate); the
                // entry's inventories are one buffer of messages.
                byte[] Seal(byte[] message, string? log)
                {
                    bool inventories = message.Length > 2 && (message[0] << 8 | message[1]) == InstanceInventoriesPoe2.AddInventoryId;
                    message = Poe2Ids.ToWire(message, inventories ? InstanceInventoriesPoe2.AddInventoryLength : 0);
                    if (log is not null) Console.WriteLine($"[gateway] {remote} => {log}");
                    ciphers.Send.Process(message);
                    return message;
                }
                async Task Send(byte[] message, string? log)
                {
                    await gate.WaitAsync(closed.Token);
                    try { await stream.WriteAsync(Seal(message, log), closed.Token); }
                    finally { gate.Release(); }
                }
                // Messages that must reach the client together (a frame's work and its end, an answer framed by
                // Poe2FrameClock.Flush): built under the gate, so the frame lengths are worked out in wire order, and
                // written in one go.
                var frames = new Poe2Frames();
                async Task SendBatch(Func<IEnumerable<(byte[] Message, string? Log)>> build)
                {
                    await gate.WaitAsync(closed.Token);
                    try
                    {
                        var wire = new List<byte>();
                        foreach (var (message, log) in build()) wire.AddRange(Seal(message, log));
                        if (wire.Count > 0) await stream.WriteAsync(wire.ToArray(), closed.Token);
                    }
                    finally { gate.Release(); }
                }

                // 0x11 goes in plaintext; everything after it is encrypted, the client's bytes after its opening too.
                await stream.WriteAsync(InstanceProtocolPoe2.StartEncryption(), closed.Token);
                await Send(new AreaInstancePoe2(InstanceId: (uint)instance, AreaHash: area, Seed: seed, Level: 0).Encode(),
                    $"0x1e area 0x{area:x4} seed {seed} instance {instance}");

                var row = Poe2Classes.Of(ticket.Class);
                // The client derives no life or mana from the attributes: the final values go in the Stats, full pools.
                // The quest flags' permanent stats (QuestStaticRewards: a Spirit Draught's spirit ...) count as the passives' do.
                var sheet = Poe2CharacterStats.For(row, ticket.Level, [.. Poe2PassiveNodes.Value.ModifiersOf(ticket.Passives, ticket.WeaponSet),
                    .. Poe2QuestTables.Value.RewardStats(ticket.QuestFlags),
                    .. Poe2MoveSpeedPercent != 0 ? new[] { ("base_movement_velocity_+%", 0xadu, Poe2MoveSpeedPercent) } : []]);
                if (Poe2PassiveNodes.Value.Count == 0)
                    Console.WriteLine($"[gateway] {remote} no {Poe2Passives.DefaultPath}: passives grant nothing (scripts/re/poe2/passives.py)");
                Console.WriteLine($"[gateway] {remote} {ticket.Character}: level {ticket.Level} {ticket.Class} ({row.ObjectType}), "
                    + $"life {sheet.MaximumLife}, mana {sheet.MaximumMana}");
                // The level start (ExperienceLevels: PoE2 0.5.5e's matches PoE1's) needs data/tables/ExperienceLevels.json;
                // without it the experience is 0, the client shows level 1 and kills level nobody up.
                var tour = Poe2TourState.Value;
                if (AreaLayouts.Recording || tour is not null) Poe2Announce(area, seed);
                var layout = await areaData;
                // The boss framework (wave 75, Game_POE2_BOSSES=1) places bosses at their rooms' "mapboss" points.
                if (Poe2Bosses.Enabled || Poe2QuestObjectsOn || Poe2QuestKillsOn || Poe2TileNpcsOn) layout = await ServerLevelsPoe2.Shared.WithPoints(layout, Poe2AreaId(area), seed);   // wave 102: quest chests, tiles, boss spots
                // A capture records no fixed heights: the room lines' come from the generation (the Tree of Souls' Hooded One).
                layout = await ServerLevelsPoe2.Shared.WithHeights(layout, Poe2AreaId(area), seed);
                var walkable = Poe2Walkability(remote, area, seed, layout);
                var (exits, objects) = Poe2Layout(remote, area, seed, layout);
                exits = Poe2CaravanExits(remote, opening.Ticket, ticket.Character, area, objects, exits, ticket.QuestFlags);   // wave 90, 99
                var spawn = Poe2Spawn(remote, opening.Ticket, area, exits, objects, walkable);
                // Wave 105 (Game_POE2_ENDGAME=1): the character's Atlas, and the waystone run of the map it entered.
                var mapRun = Poe2EndgameRun(remote, ticket.Character, ticket.Atlas, area, instance);
                // The tour only waits for the client's capture: no monsters on the way.
                // Wave 107: with Game_POE2_PROGRESSION_RULES=1 the instance keeps its monsters (the killed ones stay dead).
                var (monsters, monsterVisit) = tour is null
                    ? Poe2InstanceMonstersFor(remote, Poe2ChestKey(area, instance), () =>
                        Poe2AreaMonsters(remote, area, seed, objects, layout, [spawn, .. exits.Select(e => (e.GridX, e.GridY))], Poe2ChestKey(area, instance), mapRun))
                    : ([], null);
                monsters = Poe2WithViewerMonsters(remote, monsters, ticket.Level);
                var questFlagSet = new HashSet<string>(ticket.QuestFlags, StringComparer.Ordinal);
                var serverObjects = Poe2AreaServerObjects(remote, area,
                    Poe2WithTileNpcs(remote, area, Poe2WithQuestObjects(remote, area, objects, layout, questFlagSet), layout));   // wave 102; the tiles' glyphs
                // Chests and breakables (wave 68), only with Game_POE2_CHESTS=1: the level's (a capture's or a generated
                // level's placed objects) and the area's pool scattered.
                var chests = tour is null
                    ? Poe2AreaChests(remote, area, seed, instance, objects, walkable, [spawn, .. exits.Select(e => (e.GridX, e.GridY))],
                        [.. monsters.Select(m => (m.Object.GridX, m.Object.GridY)), .. serverObjects.Select(o => (o.GridX, o.GridY))])
                    : [];
                if (tour is null) chests = [.. chests, .. Poe2QuestChests(remote, area, layout, questFlagSet)];   // wave 102
                // The quest tables (data/poe2/quests.json): without them the flags are kept but never reach the client,
                // and the World panel knows no waypoint.
                if (Poe2QuestTables.Value.FlagCount == 0)
                    Console.WriteLine($"[gateway] {remote} no {Poe2Quests.DefaultPath}: quest flags not sent, no waypoint travel (scripts/re/poe2/quests.py)");
                Console.WriteLine($"[gateway] {remote} {ticket.Character}: {ticket.QuestFlags.Count} quest flags, waypoints " +
                    (ticket.Waypoints.Count == 0 ? "none" : string.Join(", ", ticket.Waypoints)));
                // The class's starting weapon in the main hand (data/poe2/item-types.json), swung with Default
                // Attack, and the dodge roll; the main hand's stats go in the player's stats too. The session gives the
                // weapon only to a save without equipment and without the weapon, and makes the player again for
                // saved equipment (InstanceSessionPoe2.Equipment.cs, wave 39).
                var weapon = Poe2Items.StartingWeapon(Poe2ItemTypes.Value, row.Index);
                var session = new InstanceSessionPoe2(new PlayerObjectPoe2(spawn.X, spawn.Y,
                    Life: (uint)sheet.MaximumLife, Mana: (uint)sheet.MaximumMana, EnergyShield: (uint)sheet.MaximumEnergyShield,
                    Stats: [.. sheet.Stats, .. Poe2StartingSkills.MainHandStats(row, weapon)],
                    Name: ticket.Character, ClassRow: row.Index, Experience: Math.Max(CharacterStats.ExperienceFor(ticket.Level), ticket.Experience),
                    Skills: [.. Poe2StartingSkills.For(row, weapon),
                        .. InstanceGemsPoe2.Skills(Poe2GemTable.Value, ticket.Gems ?? [], InstanceGemsPoe2.HandOf(Poe2StartingSkills.For(row, weapon)))],
                    Visible: weapon is null ? null : [Poe2Items.Visible(weapon)]),
                    objectType: row.ObjectType, walkable: walkable,
                    walkSpeed: DirectionWalk.DefaultSpeed * (100 + sheet.MovementPercent) / 100.0, exits: exits, monsters: monsters,
                    minion: Poe2Minion(remote, (byte)Math.Clamp(ticket.Level, 1, 100)), minionAt: level => Poe2Minion(remote, level),
                    levelStarts: CharacterStats.LevelStarts, onLevel: level => _ = SavePoe2Level(remote, opening.Ticket, level),
                    itemTypes: Poe2ItemTypes.Value, weapon: weapon, serverObjects: serverObjects,
                    questFlags: [.. ticket.QuestFlags ?? [], .. Poe2ExtraQuestFlags], waypoints: ticket.Waypoints, quests: Poe2QuestTables.Value, area: Poe2Areas.ByHash(area),
                    onQuestFlags: flags => _ = SavePoe2List(remote, opening.Ticket, "set_quest_flags", flags),
                    onWaypoints: list => _ = SavePoe2List(remote, opening.Ticket, "set_waypoints", list),
                    passives: ticket.Passives, onPassives: nodes => _ = SavePoe2Passives(remote, opening.Ticket, nodes),
                    questPassivePoints: Poe2QuestPassivePoints, passiveNodes: Poe2PassiveNodes.Value,
                    gold: ticket.Gold == 0 ? Poe2StartingGold : ticket.Gold,
                    onProgress: (experience, gold) => _ = SavePoe2Progress(remote, opening.Ticket, experience, gold),
                    gems: Poe2GemsOn ? ticket.Gems : null, onGems: gems => _ = SavePoe2Gems(remote, opening.Ticket, gems), gemTable: Poe2GemTable.Value,
                    startingGem: Poe2GemsOn, startingUncutGem: Poe2UncutGem, items: ticket.Items, onItems: items => _ = SavePoe2Items(remote, opening.Ticket, items),
                    startingFlasks: Poe2FlasksOn,
                    skillSlots: ticket.SkillSlots, onSkillSlots: slots => _ = SavePoe2SkillSlots(remote, opening.Ticket, slots),
                    weaponSet: ticket.WeaponSet, onWeaponSet: set => _ = SavePoe2WeaponSet(remote, opening.Ticket, set),
                    mods: Poe2ModTable.Value,
                    // Lit checkpoints are the character's: this Gateway's copy, else the saved ones (set_checkpoints).
                    checkpoints: Poe2Checkpoints.GetValueOrDefault(Poe2CheckpointKey(ticket.Character, area, instance))
                        ?? ticket.Checkpoints?.FirstOrDefault(c => c.Area == area)?.Lit,
                    onCheckpoints: list =>
                    {
                        Poe2Checkpoints[Poe2CheckpointKey(ticket.Character, area, instance)] = [.. list];
                        Console.WriteLine(Poe2CheckpointLine(remote, area, list));
                        _ = SavePoe2Checkpoints(remote, opening.Ticket, area, list);
                    },
                    stash: ticket.Stash, onStashMove: (items, stash) => _ = SavePoe2ItemsAndStash(remote, opening.Ticket, items, stash),
                    stashFolders: ticket.StashFolders, onStashFolders: folders => _ = SavePoe2StashFolders(remote, opening.Ticket, folders),
                    stashTabs: ticket.StashTabs, onStashTabs: (tabs, points) => _ = SavePoe2StashTabs(remote, opening.Ticket, tabs, points),
                    chests: chests, openedChests: Poe2OpenedChests.GetValueOrDefault(Poe2ChestKey(area, instance)),
                    onChests: list =>
                    {
                        Poe2OpenedChests[Poe2ChestKey(area, instance)] = [.. list];
                        Console.WriteLine($"[gateway] {remote} area 0x{area:x4}: chests open {string.Join(", ", list)}");
                    },
                    // The stash tab types (data/poe2/stash-layouts.json): the saved bought tabs take their sizes from it.
                    stashLayouts: Poe2StashLayoutTable.Value)
                {
                    StashLayouts = Poe2StashLayoutTable.Value,
                    // The walk values for the client's monster path search (Poe2Pathfinder; Game_POE2_MONSTER_CLIENT_PATH).
                    WalkArea = layout.Cells is { } walkCells ? Poe2Pathfinder.Area.FromGrid(walkCells, layout.Width, layout.Height) : null,
                    RecreateCheckpoints = Poe2CheckpointRecreate,
                    SendCurrentCheckpoint = Poe2CheckpointCurrent, CheckpointTravel = Poe2CheckpointTravel,   // wave 86
                    LaterActsTravel = Poe2LaterActsOn,   // wave 90: the caravan's stops, the towns' connections
                    // Wave 105: the hub, the waystone runs and the map objectives (Game_POE2_ENDGAME=1).
                    EndgameOn = Poe2Endgame.Enabled, EndgameCharacter = ticket.Character, MapRun = mapRun,
                    OnAtlas = atlas => _ = SavePoe2Atlas(remote, opening.Ticket, atlas),
                    SendEquipmentLook = Environment.GetEnvironmentVariable("Game_POE2_EQUIP_LOOK") != "0",
                    SendHandLooks = Environment.GetEnvironmentVariable("Game_POE2_HAND_LOOK") != "0",   // on: works since the component indexes were fixed (live 2026-11-29)
                    // The wave 64 minion skills' minions (Raise Zombie, the skeletons, the hound, Raging Spirits), and
                    // Game_POE2_SPIRIT: Spirit added to the pool, to try the persistent skills before the Spirit Draught.
                    MinionOf = (variety, level) => Poe2Minion(remote, level, variety),
                    BonusSpirit = int.TryParse(Environment.GetEnvironmentVariable("Game_POE2_SPIRIT"), out int bonusSpirit) ? bonusSpirit : 0,
                    // The buff definitions the skill engine's buff messages need (data/poe2/buffs.json, scripts/re/poe2/buffs.py).
                    Buffs = Poe2BuffTable.Value,
                    // Contagion's debuff with its implementation data (off: the server keeps it unseen; the empty list
                    // crashed the client, PORTING-POE2.md "Contagion crash").
                    ContagionDebuffVisual = Environment.GetEnvironmentVariable("Game_POE2_CONTAGION_DEBUFF") == "1",
                    // The boss framework (wave 75): only with Game_POE2_BOSSES=1; the kills are kept per area instance.
                    BossTable = Poe2Bosses.Enabled ? Poe2BossTable.Value : Poe2Bosses.Empty,
                    OnBossKilled = variety => Poe2BossDied(remote, Poe2ChestKey(area, instance), variety),
                    // Wave 97: the Hooded One's "Travel East" (AreaTransitionTo G2_1) sends the player to Act 2.
                    QuestTravel = Environment.GetEnvironmentVariable("Game_POE2_QUEST_TRAVEL") == "1",
                    Benches = Poe2Benches.Enabled,   // wave 106: the Salvage Bench, Game_POE2_BENCHES=1
                    // Wave 102: the quest objects' triggers, the reward window, SendOpenScreen.
                    QuestObjectsOn = Poe2QuestObjectsOn, QuestTriggers = Poe2QuestTriggers(remote, area, objects, layout),
                    RewardWindow = Poe2RewardWindowOn, OpenScreens = Poe2OpenScreensOn,
                    // The server's NPC barks (S→C 0x1f2, Poe2Barks): on unless Game_POE2_BARKS=0.
                    Barks = Environment.GetEnvironmentVariable("Game_POE2_BARKS") != "0",
                    // The town portal (Program.Poe2TownPortal.cs): C→S 0xd0, Portal Scrolls, the portal back in town.
                    TownPortalOn = Poe2TownPortalOn, TownPortalCast = Poe2TownPortalCast, TownPortalType = Poe2TownPortalType,
                    TownPortalCostsScroll = Poe2TownPortalCost, PortalCharacter = ticket.Character, PortalInstance = instance,
                    TownPortalSpot = Poe2TownPortals.Spot(objects),
                    // The character's vendor stocks, kept across its area visits (a level up's refresh is seen on return).
                    VendorStocks = Poe2VendorStockStore.GetOrAdd(ticket.Character, _ => new Poe2VendorStocks()),
                    // Wave 109: the Merchant's tabs' local buyer (on unless Game_POE2_MERCHANT_SALES=0) and the Sales History,
                    // kept for the character across its area visits.
                    MerchantSales = Environment.GetEnvironmentVariable("Game_POE2_MERCHANT_SALES") != "0",
                    MerchantLedger = Poe2MerchantLedgerStore.GetOrAdd(ticket.Character, _ => new Poe2MerchantLedger()),
                };
                session.PortalLog = line => Console.WriteLine($"[gateway] {remote} portal: {line}");
                // 1.0.0 says when the loading screen is gone (C→S 0x221): nothing attacks before.
                session.WaitForClient = GameServer.Core.Protocol.Poe2Build.Is100;
                session.ViewerAllies = Poe2ViewerAllies(remote, ticket.Level);
                if (int.TryParse(Environment.GetEnvironmentVariable("Game_POE2_VIEWER_MAX"), out int atOnce) && atOnce > 0) session.ViewerMonstersAtOnce = atOnce;
                // With viewers the ground fills up: gold is taken by walking near it, plain equipment goes away.
                if (Poe2ViewersOn)
                {
                    session.GoldReach = int.TryParse(Environment.GetEnvironmentVariable("Game_POE2_GOLD_REACH"), out int reach) ? reach : 45;
                    session.GroundSeconds = int.TryParse(Environment.GetEnvironmentVariable("Game_POE2_GROUND_SECONDS"), out int stay) ? stay : 45;
                }
                leaveInstance = () => { Poe2ViewerLeave(session); Poe2LeaveInstance(monsterVisit, session); };   // wave 107
                // The monsters' estimate for scripts/re/poe2/track_monsters.py: the spawns, then each move sent, with the
                // wall clock (Unix ms) to line them up with the client's positions; Game_POE2_MONSTER_SPEED (percent)
                // scales the estimate's speed, Game_POE2_MONSTER_CORRECT (seconds, 0 = only on turns) sets how often a
                // walking monster's move is sent again.
                if (Environment.GetEnvironmentVariable("Game_POE2_MONSTER_SPEED") is { } monsterSpeed
                    && double.TryParse(monsterSpeed, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double speedPercent) && speedPercent > 0)
                    session.MonsterSpeedScale = speedPercent / 100;
                if (Environment.GetEnvironmentVariable("Game_POE2_MONSTER_CORRECT") is { } monsterCorrect
                    && double.TryParse(monsterCorrect, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out double correctSeconds) && correctSeconds >= 0)
                    session.MonsterCorrectionSeconds = correctSeconds == 0 ? double.PositiveInfinity : correctSeconds;
                // The microtransaction shop (wave 56): the account's points and owned microtransactions, saved by Auth at
                // each change; purchases grant from data/poe2/mtx.json (scripts/re/poe2/mtx.py).
                // The unique items (wave 70, data/poe2/uniques.json): the drops' pool (wave 71) and the Orb of Chance (wave 72).
                session.Uniques = Poe2Uniques.Current.DropPool(Poe2ItemTypes.Value);
                session.UniqueRoller = (type, random) => Poe2Uniques.Current.ChanceUnique(type, Poe2ItemTypes.Value, random, 1);
                session.SetUpShop(ticket.ShopPoints, ticket.Microtransactions, Poe2MtxTable.Value,
                    (points, owned) => _ = SavePoe2Shop(remote, opening.Ticket, points, owned));
                // What the character wears (0x22c → 0x226), saved with the character ("set_cosmetics"). Game_POE2_MTX_LISTS=0
                // turns the owned lists and the worn table off again (the shop then works without them, no Equip).
                session.SetUpCosmetics(ticket.Cosmetics, worn => _ = SavePoe2Cosmetics(remote, opening.Ticket, worn));
                session.SendOwnedLists = Environment.GetEnvironmentVariable("Game_POE2_MTX_LISTS") != "0";
                // Wave 94: the worn cosmetics drawn (skins, weapon effects, attachments, pets, stats), off unless
                // Game_POE2_MTX_DRAW=1 (data/poe2/mtx-looks.json, scripts/re/poe2/mtx_looks.py).
                if (Poe2CosmeticLooks.Enabled) session.CosmeticLooks = Poe2CosmeticLooks.Current;
                session.CosmeticLog = line => Console.WriteLine($"[gateway] {remote} cosmetics: {line}");
                session.ShopLog = line => Console.WriteLine($"[gateway] {remote} shop: {line}");
                // Bundles grant their parts (data/poe2/mtx-bundles.json, from the client's cached catalogue by mtx.py).
                session.SetUpShopBundles(Poe2BundleTable.Value);
                // Mystery boxes (wave 58): the unopened ones saved by Auth, the prizes from data/poe2/mystery-boxes.json
                // (scripts/re/poe2/mystery_boxes.py).
                session.SetUpMysteryBoxes(ticket.MysteryBoxes, Poe2MysteryBoxTable.Value,
                    boxes => _ = SavePoe2MysteryBoxes(remote, opening.Ticket, boxes));
                SetUpPoe2ShopServices(session, remote, opening.Ticket, ticket);
                // Guilds (wave 60), off unless Game_POE2_GUILDS=1: the account's one guild and its guild stash, saved by
                // Auth ("set_guild"; the guild stash with the inventory in "set_items").
                session.SetUpGuild(Poe2GuildsOn, ticket.Account ?? ticket.Character, ticket.Guild, ticket.GuildStash,
                    guild => _ = SavePoe2Guild(remote, opening.Ticket, guild),
                    (items, stash, guildStash) => _ = SavePoe2ItemsAndGuildStash(remote, opening.Ticket, items, stash, guildStash),
                    Poe2GuildLeaderType);
                session.GuildLog = line => Console.WriteLine($"[gateway] {remote} guild: {line}");
                // Wave 101, each off unless set to 1: Game_POE2_PASSIVE_RULES (weapon set nodes, the client's point
                // rules, the tree's connections), Game_POE2_ASCENDANCY (the choice, its points and nodes),
                // Game_POE2_PASSIVE_DAMAGE (the passives' increased damage in hits); data/poe2/passive-tree.json
                // (scripts/re/poe2/passive_tree.py).
                session.SetUpPassiveRules(Poe2PassiveTreeTable.Value, Poe2PassiveRulesOn, Poe2AscendancyOn, Poe2PassiveDamageOn);
                session.PassiveLog = line => Console.WriteLine($"[gateway] {remote} passives: {line}");
                if ((Poe2PassiveRulesOn || Poe2AscendancyOn) && Poe2PassiveTreeTable.Value.Count == 0)
                    Console.WriteLine($"[gateway] {remote} no {Poe2PassiveTree.DefaultPath}: no tree connections or ascendancies (scripts/re/poe2/passive_tree.py)");
                session.EndgameLog = line => Console.WriteLine($"[gateway] {remote} endgame: {line}");
                session.CheckpointLog = line => Console.WriteLine($"[gateway] {remote} {line}");
                // Wave 87: the client's own error reports (C→S 0x31e; "Buffer Underflow" = a server message read short).
                session.ClientErrorLog = text => Console.WriteLine($"[gateway] {remote} client error report: {text}");
                if (Poe2MtxTable.Value.Count == 0)
                    Console.WriteLine($"[gateway] {remote} no {Poe2Microtransactions.DefaultPath}: shop purchases are refused (scripts/re/poe2/mtx.py)");
                if (Poe2Trace)
                {
                    for (int i = 0; i < monsters.Count; i++)
                        Console.WriteLine($"[gateway] {remote} monster-trace {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} spawn " +
                            $"{session.MonsterId(i)} {monsters[i].Object.GridX},{monsters[i].Object.GridY} {monsters[i].Variety?.Id}");
                    session.MonsterTrace = line =>
                        Console.WriteLine($"[gateway] {remote} monster-trace {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} {line}");
                }
                if (Poe2GemTable.Value.Count == 0)
                    Console.WriteLine($"[gateway] {remote} no {Poe2Gems.DefaultPath}: no gem skills, no uncut gems (scripts/re/poe2/gems.py)");
                if (Poe2ModTable.Value.Count == 0)
                    Console.WriteLine($"[gateway] {remote} no {GameServer.Core.World.Poe2ModTable.DefaultPath}: currency changes no item (scripts/re/poe2/mods.py)");
                var clock = Stopwatch.StartNew();
                using var combatRecorder = Environment.GetEnvironmentVariable("Game_POE2_MEASURE_DIR") is { Length: > 0 } folder
                    ? new CombatMeasurementPoe2(folder, Environment.GetEnvironmentVariable("Game_POE2_MEASURE_RUN") ?? CombatMeasurementPoe2.ProcessRun,
                        "gateway", new { target_build = 26744644, area = Poe2AreaId(area), seed, revision = typeof(InstanceSessionPoe2).Assembly
                            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().SingleOrDefault()?.InformationalVersion },
                        uint.TryParse(Environment.GetEnvironmentVariable("Game_POE2_MEASURE_ENTITY"), out var entity) ? entity : null,
                        uint.TryParse(Environment.GetEnvironmentVariable("Game_POE2_MEASURE_SKILL"), out var skillFocus) ? skillFocus : null,
                        Environment.GetEnvironmentVariable("Game_POE2_MEASURE_VERBOSE") == "1" ||
                        Environment.GetEnvironmentVariable("Game_POE2_MEASURE_AREA") == Poe2AreaId(area)) : null;
                if (combatRecorder is not null) session.AttachMeasurement(combatRecorder);
                double? leavingSince = null;
                bool transferred = false;
                uint tourSeed = 0;
                byte[] unread = [.. pending.Skip(InstanceOpeningPoe2.Length)];
                ciphers.Receive.Process(unread);
                while (true)
                {
                    var messages = InstanceSessionPoe2.Split(unread, out int rest, Poe2Ids);
                    foreach (var message in messages)
                    {
                        bool wasInWorld = session.InWorld;
                        // One bad message must cost that message only: a session bug used to take the whole
                        // connection down (and with it the client) mid-session. A dead socket still ends the read loop.
                        try
                        {
                            var answers = session.Handle(message, clock.Elapsed.TotalSeconds);
                            // With the frames running, the answers go in a frame of their own that ends at once
                            // (Poe2FrameClock.Flush): the client reads them on arrival instead of at the next beat.
                            if (frames.Clock is { } frameClock && answers.Count > 0)
                                await SendBatch(() => frameClock.Flush(clock.Elapsed.TotalSeconds, answers).Select(Poe2FrameLog));
                            else
                                foreach (var answer in answers) await Send(answer, DescribePoe2(answer));
                            frames.Poke();   // a use may have made player work due before the next beat
                        }
                        catch (Exception e) when (e is not (IOException or ObjectDisposedException or OperationCanceledException or SocketException))
                        {
                            Console.WriteLine($"[gateway] {remote} C→S {Convert.ToHexString(message.AsSpan(0, Math.Min(2, message.Length)))}: {e.GetType().Name}: {e.Message}");
                        }
                        if (!wasInWorld && session.InWorld)
                        {
                            Poe2ViewerEnter(session);
                            Poe2PrepareNext(area);
                            _ = InstanceSessionPoe2.PreciseFramesDefault
                                ? RunPoe2PreciseFrames(SendBatch, session, clock, frames, closed.Token)
                                : RunPoe2Frames(Send, () => session.Tick(clock.Elapsed.TotalSeconds), closed.Token);
                            if (tour is not null)
                                _ = RunPoe2TourStop(remote, tour, area, seed, session, Send, s => tourSeed = s, closed.Token);
                            // wave 90: an area past Act 1 the server could not generate sends the player back to a town.
                            if ((Poe2LaterRescue(remote, area, layout) ?? Poe2EndgameRescue(remote, area, layout)) is ushort rescue
                                && session.LeaveFor(rescue) is { } change)
                                await Send(change, $"0x2f1 {Poe2AreaId(area)} not generated: to {Poe2AreaId(rescue)}");
                        }
                    }
                    // Exit to Character Selection (C→S 0x173, wave 87): closing the connection is the answer, as PoE1's 0x153.
                    if (session.ExitRequested) { reason = "exit to character selection (0x173)"; break; }
                    if (session.LeavingTo is not null && leavingSince is null) leavingSince = clock.Elapsed.TotalSeconds;
                    if (leavingSince is { } since && !transferred
                        && (session.LeaveAcknowledged || clock.Elapsed.TotalSeconds - since >= Poe2LeaveTimeout.TotalSeconds))
                    {
                        transferred = true;
                        // Through a map's portal (wave 105): its own instance, made with the map's seed the first time.
                        var entering = session.EnteringMap;
                        var byPortal = session.LeavingByPortal;   // a town portal: its instance and arrival
                        await TransferPoe2(remote, opening.Ticket, area, session.LeavingTo!.Value, session.LeavingAtWaypoint, keyring, Send,
                            seed: entering is { Instance: 0 } ? entering.Seed : tourSeed, instance: entering?.Instance ?? byPortal?.Instance ?? 0,
                            portal: byPortal);
                    }
                    unread = unread[rest..];
                    if (unread.Length >= 2 && !(Poe2Ids.TryFromWire((ushort)(unread[0] << 8 | unread[1]), out ushort framed)
                        && InstanceSessionPoe2.CanFrame(framed)))
                    {
                        // No length for this id: drop the rest of the read (the client writes one message per chunk).
                        Console.WriteLine($"[gateway] {remote} C→S 0x{unread[0] << 8 | unread[1]:x4} not framed, {unread.Length} B dropped: {Convert.ToHexString(unread.AsSpan(0, Math.Min(unread.Length, 40)))}");
                        unread = [];
                    }
                    int got = await stream.ReadAsync(buffer, closed.Token);
                    if (got == 0) break;
                    byte[] chunk = buffer[..got];
                    ciphers.Receive.Process(chunk);
                    if (Poe2Trace) Console.WriteLine($"[gateway] {remote} C→S chunk {Convert.ToHexString(chunk, 0, Math.Min(got, 48))}");
                    unread = [.. unread, .. chunk];
                    if (unread.Length > Poe2UnreadCap) { reason = $"{unread.Length} B of client data not framed"; break; }
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or SocketException)
        {
            reason = e is OperationCanceledException && !stop.IsCancellationRequested ? "no opening in time" : e.GetType().Name;
        }
        catch (Exception e)
        {
            // A bad opening (InvalidDataException) or a bug: logged here, as nothing awaits this task.
            reason = $"{e.GetType().Name}: {e.Message}";
        }
        finally
        {
            closed.Cancel();
            leaveInstance?.Invoke();
            Console.WriteLine($"[gateway] DISCONNECT {remote} (PoE2): {reason}");
        }
    }

    // Auth's area, seed, instance and character for the ticket, or a level 1 Witch named Exile in Clearfell
    // Encampment for a ticket it does not know.
    static async Task<Poe2Ticket> ResolvePoe2Ticket(string remote, uint ticket)
    {
        var resolved = await InstanceControl.CallAsync(new ControlRequest { Op = "resolve", Ticket = ticket });
        if (resolved.Ok && resolved.Area != 0)
            return new(resolved.Area, resolved.Seed == 0 ? 1 : resolved.Seed, resolved.Instance,
                string.IsNullOrEmpty(resolved.Character) ? "Exile" : resolved.Character,
                Enum.IsDefined((CharacterClass)resolved.Class) ? (CharacterClass)resolved.Class : CharacterClass.Witch,
                Math.Clamp(resolved.Level, 1, 100), resolved.QuestFlags ?? [], resolved.Waypoints ?? [], resolved.Passives ?? [],
                resolved.Experience, resolved.Gold, resolved.Gems ?? [], resolved.Items ?? [], resolved.SkillSlots ?? [],
                (byte)Math.Clamp(resolved.WeaponSet, 0, 1), resolved.Stash ?? [], resolved.StashFolders ?? [],
                resolved.ShopPoints, resolved.Microtransactions ?? [], resolved.Cosmetics ?? [], resolved.StashTabs ?? [],
                resolved.MysteryBoxes ?? [], resolved.CharacterSlots, resolved.CharacterSlotBase, resolved.Checkpoints ?? [])
            { Account = resolved.Account, Guild = resolved.Guild, GuildStash = resolved.GuildStash ?? [], Atlas = resolved.Atlas };
        Console.WriteLine($"[gateway] {remote} ticket 0x{ticket:x8} not resolved ({resolved.Error ?? "unknown area"}); " +
                          "Clearfell Encampment, seed 1, instance 1");
        return new(Poe2FallbackArea, 1, 1, "Exile", CharacterClass.Witch, 1, [], [], []);
    }

    // The character's whole quest flag list ("set_quest_flags") or waypoint list ("set_waypoints") goes to Auth's account
    // store as soon as it changes (PORTING-POE2.md, wave 27).
    static async Task SavePoe2List(string remote, uint ticket, string op, IReadOnlyCollection<string> list)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = op, Ticket = ticket, Flags = [.. list] });
        string what = op == "set_quest_flags" ? "quest flags" : "waypoints";
        Console.WriteLine(saved.Ok ? $"[gateway] {remote} {list.Count} {what} saved"
            : $"[gateway] {remote} {what} not saved: {saved.Error ?? "no answer"}");
    }

    // A test aid, not a game rule: env Game_POE2_MOVE_SPEED (percent, e.g. 100) adds that much
    // base_movement_velocity_+% to the character, as a passive would.
    static readonly int Poe2MoveSpeedPercent =
        int.TryParse(Environment.GetEnvironmentVariable("Game_POE2_MOVE_SPEED"), out int move) && move > -90 ? move : 0;

    static readonly Lazy<Poe2Quests> Poe2QuestTables = new(() => Poe2Quests.Load());

    // A test aid, not a game rule: env Game_POE2_QUEST_FLAGS (QuestFlags Ids, comma-separated) gives every entering
    // character those flags, as if their quest steps were done (UnaLuteQuestDeliveredLute offers Una's QuestReward, the
    // Book of Specialisation; wave 50). They are saved with the next flag change.
    static readonly string[] Poe2ExtraQuestFlags =
        (Environment.GetEnvironmentVariable("Game_POE2_QUEST_FLAGS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // Passive points beside the levels' and the quest flags' (QuestStaticRewards, data/poe2/quests.json passiveRewards):
    // env Game_POE2_PASSIVE_POINTS, for tests.
    static readonly Lazy<Poe2Passives> Poe2PassiveNodes = new(() => Poe2Passives.Load());

    // Wave 101: the tree's shape and point rules, and its switches (all off by default).
    static readonly Lazy<Poe2PassiveTree> Poe2PassiveTreeTable = new(() => Poe2PassiveTree.Load());
    static readonly bool Poe2PassiveRulesOn = Environment.GetEnvironmentVariable("Game_POE2_PASSIVE_RULES") == "1";
    static readonly bool Poe2AscendancyOn = Environment.GetEnvironmentVariable("Game_POE2_ASCENDANCY") == "1";
    static readonly bool Poe2PassiveDamageOn = Environment.GetEnvironmentVariable("Game_POE2_PASSIVE_DAMAGE") == "1";

    static readonly Lazy<Poe2Gems> Poe2GemTable = new(() => Poe2Gems.Load());

    // Without data/poe2/buffs.json (scripts/re/poe2/buffs.py) the skill engine keeps buffs on the server but sends none.
    // A file older than the "list" field sends none either (each row's implementation data need is unknown).
    static readonly Lazy<Poe2Buffs> Poe2BuffTable = new(() =>
    {
        var table = Poe2Buffs.Load();
        if (table.Count > 0 && table.FindRow(0) is { List: null })
            Console.WriteLine("[gateway] data/poe2/buffs.json has no \"list\" field: no buff is sent; run scripts/re/poe2/buffs.py");
        return table;
    });

    // Without data/poe2/mods.json (scripts/re/poe2/mods.py) no currency orb changes an item (wave 39).
    static readonly Lazy<Poe2ModTable> Poe2ModTable = new(() => GameServer.Core.World.Poe2ModTable.Load());

    // Game_POE2_UNCUT_GEM=1 puts an Uncut Skill Gem (Level 1) in the inventory at each entry without one (to test the gem window).
    static readonly bool Poe2UncutGem = Environment.GetEnvironmentVariable("Game_POE2_UNCUT_GEM") == "1";

    // Game_POE2_GEMS=0 leaves the socketed gems out (saved and starting) and Game_POE2_FLASKS=0 the starting flasks: to
    // bisect a client crash on an item's data (waves 30 and 32 are not verified live).
    static readonly bool Poe2GemsOn = Environment.GetEnvironmentVariable("Game_POE2_GEMS") != "0";
    static readonly bool Poe2FlasksOn = Environment.GetEnvironmentVariable("Game_POE2_FLASKS") != "0";

    // Game_POE2_CHECKPOINT_RECREATE=1 sends a checkpoint's activation as the object removed and created again instead
    // of a StateMachine update (0x2f9), should the client refuse the update (PORTING-POE2.md, "Checkpoints").
    static readonly bool Poe2CheckpointRecreate = Environment.GetEnvironmentVariable("Game_POE2_CHECKPOINT_RECREATE") == "1";

    // The activated checkpoints of each character's area instance (character, area, instance → their order among the
    // area's checkpoints, in activation order), kept while the Gateway runs: a return to the same instance finds them
    // lit, and Resurrect at Checkpoint revives at the last. Also saved with the character (set_checkpoints).
    static readonly ConcurrentDictionary<string, int[]> Poe2Checkpoints = new();

    static string Poe2CheckpointKey(string character, ushort area, ulong instance) => $"{character}|{area:x4}|{instance}";

    // Each character's vendor stocks (NPCShop row → the lines rolled for it, at which level), kept while the Gateway runs:
    // the stock outlives the area visit, so a vendor shows the same lines on a return to town, part of them rerolled per
    // level gained (Poe2Shops.RefreshTo). Not saved with the character: a Gateway restart rolls them anew.
    static readonly ConcurrentDictionary<string, Poe2VendorStocks> Poe2VendorStockStore = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, Poe2MerchantLedger> Poe2MerchantLedgerStore = new(StringComparer.Ordinal);

    // The whole skill bar goes to Auth ("set_skill_slots") after each change: the next area's session starts from it.
    static async Task SavePoe2SkillSlots(string remote, uint ticket, IReadOnlyList<int> slots)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = "set_skill_slots", Ticket = ticket, Values = [.. slots] });
        if (!saved.Ok) Console.WriteLine($"[gateway] {remote} skill bar not saved: {saved.Error ?? "no answer"}");
    }

    // The active weapon set goes to Auth ("set_weapon_set") after each swap (wave 48).
    static async Task SavePoe2WeaponSet(string remote, uint ticket, byte set)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = "set_weapon_set", Ticket = ticket, WeaponSet = set });
        if (!saved.Ok) Console.WriteLine($"[gateway] {remote} weapon set not saved: {saved.Error ?? "no answer"}");
    }

    // The whole inventory goes to Auth ("set_items") after each change (wave 31).
    static async Task SavePoe2Items(string remote, uint ticket, IReadOnlyList<SavedItem> items)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = "set_items", Ticket = ticket, Items = [.. items] });
        if (!saved.Ok) Console.WriteLine($"[gateway] {remote} {items.Count} items not saved: {saved.Error ?? "no answer"}");
    }

    // A move into or out of the stash: the inventory and the account's stash go to Auth in one "set_items", which saves
    // both in one transaction (wave 47).
    static async Task SavePoe2ItemsAndStash(string remote, uint ticket, IReadOnlyList<SavedItem> items, IReadOnlyList<SavedItem> stash)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = "set_items", Ticket = ticket, Items = [.. items], Stash = [.. stash] });
        Console.WriteLine(saved.Ok ? $"[gateway] {remote} {items.Count} items and {stash.Count} stash items saved"
            : $"[gateway] {remote} {items.Count} items and {stash.Count} stash items not saved: {saved.Error ?? "no answer"}");
    }

    // The account's whole list of stash folders goes to Auth ("set_stash_folders") at each change (wave 53).
    static async Task SavePoe2StashFolders(string remote, uint ticket, IReadOnlyList<SavedStashFolder> folders)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = "set_stash_folders", Ticket = ticket, StashFolders = [.. folders] });
        Console.WriteLine(saved.Ok ? $"[gateway] {remote} {folders.Count} stash folders saved"
            : $"[gateway] {remote} stash folders not saved: {saved.Error ?? "no answer"}");
    }

    // The stash tabs bought in the shop go to Auth ("set_stash_tabs") at each change, with the points a purchase left
    // (one write: the tabs and their price; wave 57).
    static async Task SavePoe2StashTabs(string remote, uint ticket, IReadOnlyList<SavedStashTab> tabs, uint? points)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = "set_stash_tabs", Ticket = ticket, StashTabs = [.. tabs], StashTabPoints = points });
        Console.WriteLine(saved.Ok ? $"[gateway] {remote} {tabs.Count} bought stash tabs saved" + (points is { } p ? $", shop points {p}" : "")
            : $"[gateway] {remote} bought stash tabs not saved: {saved.Error ?? "no answer"}");
    }

    // The stash tab types (data/poe2/stash-layouts.json, scripts/re/poe2/stash_layouts.py): the shop's tabs
    // (ShopItemToStashId), the sizes, the slotted tabs' slots, what the special tabs hold. Without the shop list (no file,
    // or one written before 2026-12-01) no tab can be bought: say so once.
    static readonly Lazy<Poe2StashLayouts> Poe2StashLayoutTable = new(() =>
    {
        var layouts = Poe2StashLayouts.Load();
        // The Map and Unique tabs' sub-stashes (Game_POE2_STASH_SUBSTASHES=0: they take nothing) and the slotted tabs'
        // CurrencyTab_StackSize stacks with their split on the way out (Game_POE2_TAB_STACKS=0: the item's own size).
        layouts.SubStashesOn = Environment.GetEnvironmentVariable("Game_POE2_STASH_SUBSTASHES") != "0";
        layouts.TabStacksOn = Environment.GetEnvironmentVariable("Game_POE2_TAB_STACKS") != "0";
        if (layouts.ShopTabs.Count > 0 && (layouts.MapTiers.Count == 0 || layouts.UniqueTypes.Count == 0))
            Console.WriteLine($"[gateway] {Poe2StashLayouts.DefaultPath}: no map tiers or unique categories (written before the " +
                "sub-stashes): Map and Unique tabs take nothing and slots keep the items' own stacks; run python scripts/re/poe2/stash_layouts.py");
        if (layouts.ShopTabs.Count == 0)
            Console.WriteLine($"[gateway] {Poe2StashLayouts.DefaultPath}: no shop stash tabs (missing or old): stash tab purchases are " +
                "refused; run python scripts/re/poe2/stash_layouts.py");
        return layouts;
    });

    // Guilds (wave 60): Game_POE2_GUILDS=1 turns them on (S→C 0x168 on entering is not verified live yet);
    // Game_POE2_GUILD_LEADER_TYPE overrides the member type sent for the leader (InstanceGuildPoe2.LeaderType).
    static readonly bool Poe2GuildsOn = Environment.GetEnvironmentVariable("Game_POE2_GUILDS") == "1";
    static readonly byte Poe2GuildLeaderType =
        byte.TryParse(Environment.GetEnvironmentVariable("Game_POE2_GUILD_LEADER_TYPE"), out var leaderType) ? leaderType : InstanceGuildPoe2.LeaderType;

    // The account's whole guild (null: left) goes to Auth ("set_guild") at each change.
    static async Task SavePoe2Guild(string remote, uint ticket, SavedGuild? guild)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = "set_guild", Ticket = ticket, Guild = guild });
        Console.WriteLine(saved.Ok ? $"[gateway] {remote} guild {(guild is null ? "removed" : $"{guild.Name} <{guild.Tag}>, {guild.Points} points")} saved"
            : $"[gateway] {remote} guild not saved: {saved.Error ?? "no answer"}");
    }

    // A move into or out of the guild stash: the inventory, the guild stash (and the personal stash when it changed too)
    // in one "set_items".
    static async Task SavePoe2ItemsAndGuildStash(string remote, uint ticket, IReadOnlyList<SavedItem> items,
        IReadOnlyList<SavedItem>? stash, IReadOnlyList<SavedItem> guildStash)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest
        {
            Op = "set_items", Ticket = ticket, Items = [.. items], Stash = stash is null ? null : [.. stash], GuildStash = [.. guildStash],
        });
        Console.WriteLine(saved.Ok ? $"[gateway] {remote} {items.Count} items and {guildStash.Count} guild stash items saved"
            : $"[gateway] {remote} {items.Count} items and {guildStash.Count} guild stash items not saved: {saved.Error ?? "no answer"}");
    }

    static readonly Lazy<Poe2Microtransactions> Poe2MtxTable = new(() => Poe2Microtransactions.Load());
    static readonly Lazy<Poe2ShopBundles> Poe2BundleTable = new(() => Poe2ShopBundles.Load());
    static readonly Lazy<Poe2MysteryBoxes> Poe2MysteryBoxTable = new(() => Poe2MysteryBoxes.Load());

    // The account's unopened mystery boxes go to Auth ("set_mystery_boxes") after each purchase or opening (wave 58).
    static async Task SavePoe2MysteryBoxes(string remote, uint ticket, IReadOnlyList<uint> boxes)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = "set_mystery_boxes", Ticket = ticket, MysteryBoxes = [.. boxes] });
        Console.WriteLine(saved.Ok ? $"[gateway] {remote} {boxes.Count} unopened mystery boxes saved"
            : $"[gateway] {remote} mystery boxes not saved: {saved.Error ?? "no answer"}");
    }

    // The account's shop points and owned microtransactions go to Auth ("set_shop") after each purchase or /points
    // (wave 56).
    static async Task SavePoe2Shop(string remote, uint ticket, uint points, IReadOnlyList<uint> owned)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = "set_shop", Ticket = ticket, ShopPoints = points, Microtransactions = [.. owned] });
        Console.WriteLine(saved.Ok ? $"[gateway] {remote} shop points {points} and {owned.Count} microtransactions saved"
            : $"[gateway] {remote} shop points {points} not saved: {saved.Error ?? "no answer"}");
    }

    // An area's lit checkpoints go to Auth ("set_checkpoints") at each activation: they stay lit between sessions.
    static async Task SavePoe2Checkpoints(string remote, uint ticket, ushort area, IReadOnlyList<int> lit)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = "set_checkpoints", Ticket = ticket, Area = area, Values = [.. lit] });
        if (!saved.Ok) Console.WriteLine($"[gateway] {remote} checkpoints not saved: {saved.Error ?? "no answer"}");
    }

    // The character's worn cosmetics go to Auth ("set_cosmetics") after each Equip / Unequip (wave 56).
    static async Task SavePoe2Cosmetics(string remote, uint ticket, IReadOnlyList<SavedCosmeticPoe2> worn)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = "set_cosmetics", Ticket = ticket, Cosmetics = [.. worn] });
        Console.WriteLine(saved.Ok ? $"[gateway] {remote} {worn.Count} worn cosmetics saved"
            : $"[gateway] {remote} worn cosmetics not saved: {saved.Error ?? "no answer"}");
    }

    // The character's whole list of socketed gems goes to Auth ("set_gems") at each cut (wave 30).
    static async Task SavePoe2Gems(string remote, uint ticket, IReadOnlyCollection<int> gems)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = "set_gems", Ticket = ticket, Values = [.. gems] });
        Console.WriteLine(saved.Ok ? $"[gateway] {remote} {gems.Count} gems saved" : $"[gateway] {remote} gems not saved: {saved.Error ?? "no answer"}");
    }

    static readonly ushort Poe2QuestPassivePoints =
        ushort.TryParse(Environment.GetEnvironmentVariable("Game_POE2_PASSIVE_POINTS"), out var points) ? points : (ushort)0;

    // The gold a character without any starts with (env Game_POE2_GOLD, for tests; PoE2 starts at 0): monsters drop
    // gold piles and a passive refund costs GoldRespecPrices' gold at the level; the gold is saved with the experience.
    static readonly uint Poe2StartingGold =
        uint.TryParse(Environment.GetEnvironmentVariable("Game_POE2_GOLD"), out var gold) ? gold : 0;

    // The character's whole list of allocated passive nodes goes to Auth ("set_passives") at each change (wave 28).
    static async Task SavePoe2Passives(string remote, uint ticket, IReadOnlyCollection<int> nodes)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = "set_passives", Ticket = ticket, Values = [.. nodes] });
        Console.WriteLine(saved.Ok ? $"[gateway] {remote} {nodes.Count} passives saved" : $"[gateway] {remote} passives not saved: {saved.Error ?? "no answer"}");
    }

    // The total experience and the gold go to Auth's account store at each change ("set_progress"; wave 29): the
    // character comes back with both.
    static async Task SavePoe2Progress(string remote, uint ticket, uint experience, uint gold)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = "set_progress", Ticket = ticket, Experience = experience, Gold = gold });
        if (!saved.Ok) Console.WriteLine($"[gateway] {remote} experience {experience} and gold {gold} not saved: {saved.Error ?? "no answer"}");
    }

    // A kill's new level goes to Auth's account store (and the next tickets): the character comes back at that level
    // (its experience into it from "set_progress").
    static async Task SavePoe2Level(string remote, uint ticket, int level)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = "set_level", Ticket = ticket, Level = level });
        Console.WriteLine(saved.Ok ? $"[gateway] {remote} level {level} saved"
            : $"[gateway] {remote} level {level} not saved: {saved.Error ?? "no answer"}");
    }

    static string Poe2AreaId(ushort area) =>
        Poe2Areas.ByHash(area)?.Id ?? Poe2QuestTables.Value.WaypointOf(area)?.Id ?? Poe2TourAreaIds.GetValueOrDefault(area) ?? $"0x{area:x4}";

    // The capture tour (Poe2Tour; dev, off by default): Game_POE2_TOUR names its list of "<area id> <seed> [hash]" lines.
    // Game_POE2_CLIENT_LOG (the client's logs/Client.txt) lets it notice a seed the client cannot generate.
    static readonly Lazy<Poe2Tour?> Poe2TourState = new(() =>
    {
        if (Environment.GetEnvironmentVariable("Game_POE2_TOUR") is not { Length: > 0 } list) return null;
        var tour = new Poe2Tour(list, Poe2AreaHash, clientLog: Environment.GetEnvironmentVariable("Game_POE2_CLIENT_LOG") is { Length: > 0 } log ? log : null);
        try { Console.WriteLine($"[gateway] {tour.Load()}"); }
        catch (IOException e)
        {
            Console.WriteLine($"[gateway] Game_POE2_TOUR: {e.Message}; no tour");
            return null;
        }
        return tour;
    });

    // Area ids the tour's list names, for the areas neither Act 1 nor the waypoint table knows (file names, logs).
    static readonly System.Collections.Concurrent.ConcurrentDictionary<ushort, string> Poe2TourAreaIds = new();

    static ushort? Poe2AreaHash(string id) =>
        Poe2Areas.ById(id)?.Hash ?? Poe2QuestTables.Value.Waypoints.FirstOrDefault(w => w.Id == id)?.Hash;

    // data/walkability/current.json: which area and seed the next walk map belongs to (poe2_walkmap.py --follow), as the
    // PoE1 Gateway writes it for scripts/walkmaps (AreaLayouts.Announce).
    static void Poe2Announce(ushort area, uint seed)
    {
        try
        {
            Directory.CreateDirectory("data/walkability");
            GameServer.Core.Saves.SaveFiles.Write("data/walkability/current.json", System.Text.Json.JsonSerializer.Serialize(new
            {
                id = Poe2AreaId(area), seed, hash = area, written = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), nonce = Guid.NewGuid().ToString("N"),
            }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // One stop of the capture tour, once the client is in the world: the stop it arrived at waits for the recorder's
    // files and is recorded; then (or at the first arrival anywhere) the next stop's change area goes out. The transfer
    // that follows asks Auth for a new instance with the stop's seed (setSeed).
    static async Task RunPoe2TourStop(string remote, Poe2Tour tour, ushort area, uint seed, InstanceSessionPoe2 session,
        Func<byte[], string?, Task> send, Action<uint> setSeed, CancellationToken closed)
    {
        try
        {
            if (tour.IsCurrent(area, seed) && tour.Current is { } here)
            {
                tour.MarkArrived();
                bool ok = await tour.WaitForCapture(here, closed);
                tour.Record(here, ok ? "captured" : "not captured", session.ClientAreaHashes);
                Console.WriteLine($"[gateway] {remote} tour: {here.Area} seed {seed} " +
                    (ok ? "captured" : $"NOT captured in {tour.Timeout.TotalSeconds:0} s (is scripts/walkmaps/poe2_walkmap.py --follow running?)") +
                    $"; {tour.Summary()}");
            }
            // An area the tour did not send the player to, while a stop is under way: left alone.
            else if (!tour.Waiting) return;
            if (tour.Next() is not { } next)
            {
                Console.WriteLine($"[gateway] {remote} tour finished: {tour.Summary()}");
                return;
            }
            Poe2TourAreaIds[next.Hash] = next.Area;
            if (session.LeaveFor(next.Hash) is not { } change)
            {
                Console.WriteLine($"[gateway] {remote} tour: the player is already leaving; {next.Area} seed {next.Seed} waits for the next arrival");
                return;
            }
            setSeed(next.Seed);
            await send(change, $"0x2f1 tour: {next.Area} (0x{next.Hash:x4}) seed {next.Seed}; {tour.Summary()}");
        }
        catch (OperationCanceledException) { return; }
        // A seed the client cannot generate: it logs the failure and hangs; the next arrival (after a client restart) goes on.
        var stop = tour.Current;
        for (var until = DateTime.UtcNow.AddMinutes(10); stop is not null && DateTime.UtcNow < until && tour.Current == stop; await Task.Delay(2000))
            if (tour.Failed(stop) is { } failure)
            {
                Console.WriteLine($"[gateway] {remote} tour: {stop.Area} seed {stop.Seed} failed in the client ({failure}); restart the client, the tour goes on at the next arrival");
                return;
            }
    }

    // The area's walk map: its capture (data/walkability/<id>_seed<seed>.bin, scripts/walkmaps/poe2_walkmap.py) or the
    // server's generation of it (ServerLevelsPoe2), or null: the walk estimate then goes through walls.
    static Func<int, int, bool>? Poe2Walkability(string remote, ushort area, uint seed, ServerLevelsPoe2.AreaData layout)
    {
        string id = Poe2AreaId(area);
        if (layout.Walkable is { } walkable)
        {
            Console.WriteLine($"[gateway] {remote} walk map {id}_seed{seed} ({layout.Width}x{layout.Height}, {layout.Source})");
            return walkable;
        }
        Console.WriteLine($"[gateway] {remote} no walk map data/walkability/{id}_seed{seed}.bin and none generated: walks go through walls " +
                          "(capture it with scripts/walkmaps/poe2_walkmap.py)");
        return null;
    }

    // The area's exits and other server objects, from its capture (data/walkability/<id>_seed<seed>.objects.json,
    // scripts/walkmaps/poe2_walkmap.py) or the server's generation; none without either.
    internal static (IReadOnlyList<AreaTransitionObjectPoe2> Exits, IReadOnlyList<Poe2Areas.PlacedObject> Objects) Poe2Layout(
        string remote, ushort hash, uint seed, ServerLevelsPoe2.AreaData layout)
    {
        string id = Poe2AreaId(hash);
        if (Poe2Areas.ByHash(hash) is not { } area || layout.Objects is not { } objects)
        {
            Console.WriteLine($"[gateway] {remote} no objects for {id}_seed{seed}: no exits (capture them with scripts/walkmaps/poe2_walkmap.py)");
            return ([], []);
        }
        var notes = new List<string>();
        var exits = Poe2Areas.Exits(area, objects, notes, layout.Entrances, Poe2InAreaTags(layout), layout.RoomDestinations,
            Poe2LaterEntrancePoints(area, layout));
        foreach (var note in notes) Console.WriteLine($"[gateway] {remote} {id}: {note}");
        Console.WriteLine($"[gateway] {remote} {id}_seed{seed}: {objects.Count} objects ({layout.Source}), exits " +
            string.Join(", ", exits.Select(e => $"({e.GridX}, {e.GridY}) → " +
                (e.InAreaTarget is { } to ? $"({to.X}, {to.Y}) in the area" : Poe2AreaId(e.DestinationHash16)))));
        return (exits, objects);
    }

    static readonly Lazy<IReadOnlyDictionary<string, Poe2Monsters.Variety>> Poe2Varieties = new(() =>
    {
        Poe2AnimationClockReport();
        return Poe2LaterVarieties(Poe2Monsters.Load());
    });

    // The animation clock's data (data/poe2/animation-clips.json, scripts/re/poe2/animation_clips.py) and its startup line:
    // how many varieties' melee swings it times by their contact event or sweep, and the gaps by reason. Each gap met in
    // play is logged once (PORTING-POE2.md, "Hit timing from animation data").
    static void Poe2AnimationClockReport()
    {
        Poe2AnimationClips.Log = line => Console.WriteLine($"[gateway] {line}");
        if (!Poe2AnimationClips.Enabled) { Console.WriteLine("[gateway] PoE2 animation clock: off (Game_POE2_ANIMATION_CLOCK=0)"); return; }
        var clips = Poe2AnimationClips.Shared;
        if (clips.VarietyCount == 0)
        {
            Console.WriteLine($"[gateway] PoE2 animation clock: no {Poe2AnimationClips.DefaultPath} (scripts/re/poe2/animation_clips.py): " +
                              "every hit keeps the earlier timing (a gap)");
            return;
        }
        var (n, sweep, contact, gaps) = clips.MeleeCoverage();
        Console.WriteLine($"[gateway] PoE2 animation clock: {clips.VarietyCount} varieties; melee of {n}: {contact} by contact event, " +
                          $"{sweep} by sweep, {n - contact - sweep} gaps (" +
                          string.Join("; ", gaps.OrderByDescending(g => g.Value).Select(g => $"{g.Value} {g.Key}")) + ")");
        // The keys an ACT lacks play their Animation.dat fallback (Game_POE2_ANIMATION_FALLBACK); an older file has none.
        if (Poe2AnimationClips.FallbacksEnabled && clips.FallbackCount == 0)
            Console.WriteLine($"[gateway] PoE2 animation clock: {Poe2AnimationClips.DefaultPath} has no Animation.dat fallbacks: " +
                              "rerun scripts/re/poe2/animation_clips.py (a MeleeCombo or MeleeFire swing whose ACT has only Melee stays a gap)");
    }
    static readonly Lazy<IReadOnlyList<Poe2Monsters.LevelStats>> Poe2MonsterLevels = new(() => Poe2Monsters.LoadLevels());
    // Without data/poe2/item-types.json (scripts/re/poe2/item_types.py) monsters drop nothing.
    static readonly Lazy<IReadOnlyDictionary<string, Poe2Items.ItemType>> Poe2ItemTypes = new(() =>
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("Game_POE2_DROP_CHANCE"), out int chance)) Poe2Items.DropChance = chance;
        if (int.TryParse(Environment.GetEnvironmentVariable("Game_POE2_GOLD_CHANCE"), out int gold)) Poe2Drops.GoldChance = gold;
        // The uniques (wave 70; data/poe2/uniques.json, scripts/re/poe2/uniques.py): what a saved or worn unique is.
        Poe2Uniques.Current = Poe2Uniques.Load();
        // Game_POE2_UNIQUE="The Wicked Quill|Bramblejack" hands those uniques out at each entry (a test aid).
        InstanceSessionPoe2.TestUniques = Environment.GetEnvironmentVariable("Game_POE2_UNIQUE");
        Console.WriteLine($"[gateway] PoE2 uniques: {Poe2Uniques.Current.Count}");
        return Poe2Items.Load();
    });

    // Unearth's Bone Crawler at a level (data/poe2/monster-varieties.json): the player's, or a socketed Unearth gem's
    // (gems.json "minionLevel"); null: Unearth then raises nothing.
    static Poe2Monster? Poe2Minion(string remote, byte level, string variety = Poe2Monsters.UnearthMinion)
    {
        var notes = new List<string>();
        var minion = Poe2Monsters.InArea([new(variety, null, null, 0, 0, 0)], Poe2Varieties.Value, level,
            Poe2MonsterLevels.Value, notes).FirstOrDefault();
        foreach (var note in notes) Console.WriteLine($"[gateway] {remote} minion: {note}");
        if (minion is null) Console.WriteLine($"[gateway] {remote} no {variety} in {Poe2Monsters.DefaultPath}: its skill summons nothing (scripts/re/poe2/monster_varieties.py)");
        return minion;
    }

    static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyList<Poe2MonsterPacks.Pack>>> Poe2Packs = new(() => Poe2LaterPacks(Poe2MonsterPacks.Load()));

    // The monsters the area's capture (or generation) places, and the packs the server spreads over its walk map (data/poe2/monster-packs.json),
    // of the varieties in data/poe2/monster-varieties.json.
    static IReadOnlyList<Poe2Monster> Poe2AreaMonsters(string remote, ushort hash, uint seed, IReadOnlyList<Poe2Areas.PlacedObject> objects,
        ServerLevelsPoe2.AreaData layout, IReadOnlyList<(int X, int Y)> clear, string? instanceKey = null, Poe2Waystones.MapRun? run = null)
    {
        var walkable = layout.Walkable;
        string id = Poe2AreaId(hash);
        if (Poe2Varieties.Value.Count == 0)
        {
            Console.WriteLine($"[gateway] {remote} no {Poe2Monsters.DefaultPath}: no monsters");
            return [];
        }
        var notes = new List<string>();
        // A waystone's map (wave 105) is at its tier's area level (MapTiers).
        byte level = run is { } mapRun ? (byte)Math.Clamp(mapRun.AreaLevel, 1, 100) : Poe2Areas.ByHash(hash)?.Level ?? 1;
        var random = new Random();
        var packOf = new List<int>();
        var packCells = new Dictionary<(int X, int Y), int>();
        // Each pack's MonsterPacks row (by pack index): its rarity numbers and leaders (wave 66); captured and generated
        // areas take the same path.
        var packRows = new List<Poe2MonsterPacks.Pack>();
        // Game_POE2_PACKS=0 leaves the packs out (only the capture's monsters).
        if (walkable is not null && Environment.GetEnvironmentVariable("Game_POE2_PACKS") != "0" &&
            Poe2Packs.Value.TryGetValue(id, out var packs) && layout.Cells is { } cells)
        {
            // A waystone's pack size spreads that many more pack monsters (wave 105).
            int walkCells = cells.Count(c => c >= 1);
            var placed = Poe2MonsterPacks.Place(packs, walkable, layout.Width, layout.Height, run?.PackCells(walkCells) ?? walkCells, clear, random, packOf, packRows);
            Console.WriteLine($"[gateway] {remote} {id}: {placed.Count} pack monsters from {packs.Count} packs");
            for (int i = 0; i < placed.Count; i++) packCells[(placed[i].X, placed[i].Y)] = packOf[i];
            objects = [.. objects, .. placed];
        }
        else if (!Poe2Packs.Value.ContainsKey(id))
            Console.WriteLine($"[gateway] {remote} {id}: no packs in {Poe2MonsterPacks.DefaultPath} (scripts/re/poe2/monster_varieties.py)");
        // The area's bosses at their rooms' "mapboss" points (wave 75, Game_POE2_BOSSES=1).
        objects = Poe2BossObjects(remote, id, instanceKey ?? $"{hash:x4}", objects, layout.Points);
        var monsters = Poe2Monsters.InArea(objects, Poe2Varieties.Value, level, Poe2MonsterLevels.Value, notes);
        monsters = Poe2RarityMonsters(remote, id, monsters, packCells, packOf.Count == 0 ? 0 : packOf.Max() + 1, random, packRows,
            run is null ? null : run.Adjust);
        monsters = Poe2BossMonsters(remote, id, monsters, level, random);
        monsters = Poe2SkilledMonsters(remote, id, monsters);   // wave 96, Game_POE2_MONSTER_SKILLS=1
        monsters = Poe2EmergeMonsters(remote, id, monsters);
        foreach (var note in notes) Console.WriteLine($"[gateway] {remote} {id}: {note}");
        Console.WriteLine($"[gateway] {remote} {id}: {monsters.Count} monsters " +
            string.Join(", ", monsters.Select(m => $"{m.VarietyId.Split('/')[^1]} ({m.Object.GridX}, {m.Object.GridY}) life {m.Object.Life}")));
        return monsters;
    }

    static readonly Lazy<IReadOnlyDictionary<string, Poe2ServerObjects.ObjectType>> Poe2ObjectTypes = new(() => Poe2LaterObjectTypes(Poe2Act1ObjectTypes()));

    // A file written before server_objects.py named each NPC's option source ("talkFrom") misses the NPCs placed under an
    // Id without an .ot of its own (the Tree of Souls' kneeling Una) and keeps the old variant rule: say so.
    static IReadOnlyDictionary<string, Poe2ServerObjects.ObjectType> Poe2Act1ObjectTypes()
    {
        var types = Poe2ServerObjects.Load();
        if (types.Count > 0 && !Poe2ServerObjects.HasTalkSources([.. types.Values]))
            Console.WriteLine($"[gateway] {Poe2ServerObjects.DefaultPath} has no \"talkFrom\": rerun python scripts/re/poe2/server_objects.py " +
                              "(NPCs placed under an Id without an .ot, the variants' options by NPCs column _10)");
        return types;
    }

    // The NPCs, waypoint and other server objects the area's capture places, of the types in
    // data/poe2/server-objects.json (the session sets their states for the player's quest flags).
    static IReadOnlyList<ServerObjectPoe2> Poe2AreaServerObjects(string remote, ushort hash, IReadOnlyList<Poe2Areas.PlacedObject> objects)
    {
        string id = Poe2AreaId(hash);
        IReadOnlyDictionary<string, Poe2ServerObjects.ObjectType> types;
        // Wave 102: the Act 1 quest objects, only with Game_POE2_QUEST_OBJECTS=1 (Poe2QuestObjects; the Merge leaves out
        // the camp's bench, which Poe2Benches owns). Wave 106: the camp's crafting stations, only with Game_POE2_BENCHES=1.
        try
        {
            types = Poe2QuestObjectsOn ? Poe2QuestObjects.Merge(Poe2ObjectTypes.Value, Poe2QuestObjectTypes.Value) : Poe2ObjectTypes.Value;
            if (Poe2Benches.Enabled) types = Poe2Benches.With(types);
            types = Poe2WithControllerType(types);
        }
        catch (System.Text.Json.JsonException e)
        {
            // An older file (wave 27 changed its talk entries): the area goes without NPCs rather than without a player.
            Console.WriteLine($"[gateway] {remote} {Poe2ServerObjects.DefaultPath} not readable ({e.Message}); no NPCs. " +
                              "Rerun scripts/re/poe2/server_objects.py");
            return [];
        }
        if (types.Count == 0)
        {
            Console.WriteLine($"[gateway] {remote} no {Poe2ServerObjects.DefaultPath}: no NPCs");
            return [];
        }
        var notes = new List<string>();
        // A monster-shaped NPC (Lachlann, Delwyn) is registered at the area's monster level, as the area's monsters are.
        byte level = Poe2Areas.ByHash(hash)?.Level ?? 1;
        // 2026-12-04: the fallen Hooded One's controller by him; the quest blockers only when they are on and this server
        // can open them (Program.Poe2QuestObjects.cs).
        if (Poe2MentorController.Enabled && types.ContainsKey(Poe2MentorController.Controller)) objects = Poe2MentorController.WithController(objects);
        objects = Poe2ServedBlockers(remote, id, objects);
        var placed = Poe2ServerObjects.InArea(objects, types, notes, level, Poe2MonsterLevels.Value);
        if (Poe2Benches.Enabled) placed = Poe2Benches.WithTransitions(placed);
        foreach (var note in notes) Console.WriteLine($"[gateway] {remote} {id}: {note}");
        Console.WriteLine($"[gateway] {remote} {id}: {placed.Count} server objects " +
            string.Join(", ", placed.Select(o => $"{o.TypePath.Split('/')[^1]} ({o.GridX}, {o.GridY}{(o.Height is float z ? $", z {z}" : "")})")));
        return placed;
    }

    // Where the player appears: by the area's waypoint after a waypoint travel, by the exit back to the area the ticket's
    // transfer left, else by the exit to the area's first connection (its entrance1: the way in), else the middle of
    // Clearfell Encampment.
    internal static (int X, int Y) Poe2Spawn(string remote, uint ticket, ushort hash, IReadOnlyList<AreaTransitionObjectPoe2> exits,
        IReadOnlyList<Poe2Areas.PlacedObject> objects, Func<int, int, bool>? walkable)
    {
        bool transferred = Poe2Areas.CameFrom.TryRemove(ticket, out var came);
        ushort from = came?.From ?? 0;
        if (Poe2ArrivalOverride is { } test && Poe2AreaId(hash) == test.Area)
        {
            Console.WriteLine($"[gateway] {remote} arrives at ({test.X}, {test.Y}) (Game_POE2_ARRIVE)");
            return (test.X, test.Y);
        }
        if (!transferred && Poe2SpawnOverride is { } at)
        {
            Console.WriteLine($"[gateway] {remote} logs in at ({at.X}, {at.Y}) (Game_POE2_SPAWN)");
            return at;
        }
        if (came is { ByPortal: true } && Poe2PortalArrival(remote, came, objects, walkable) is { } byPortal) return byPortal;
        if (came is { ByWaypoint: true } && Poe2Areas.WaypointArrival(objects, walkable) is { } byWaypoint)
        {
            Console.WriteLine($"[gateway] {remote} arrives at ({byWaypoint.X}, {byWaypoint.Y}), by the waypoint");
            return byWaypoint;
        }
        if (!transferred && Poe2Areas.ByHash(hash) is { Town: false, Connections: [var first, ..] } && Poe2Areas.ById(first) is { } way)
            from = way.Hash;
        if (from != 0 && Poe2Areas.Arrival(from, exits, objects, walkable) is { } arrival)
        {
            Console.WriteLine($"[gateway] {remote} arrives at ({arrival.X}, {arrival.Y}), by the exit to {Poe2AreaId(from)}");
            return arrival;
        }
        return Poe2LaterArrival(remote, hash, exits, objects, walkable) ?? InstanceSessionPoe2.G1TownSpawn;
    }

    // Every entry into one area, logins and transfers alike, at a cell from env Game_POE2_ARRIVE ("G1_2:1138,1306": next
    // to Clearfell's Rotting Guards), to test a fight without the walk there. A test aid, not a game rule.
    static readonly (string Area, int X, int Y)? Poe2ArrivalOverride =
        Environment.GetEnvironmentVariable("Game_POE2_ARRIVE")?.Split(':', ',') is [var area, var ax, var ay]
            && int.TryParse(ax, out int arriveX) && int.TryParse(ay, out int arriveY) ? (area, arriveX, arriveY) : null;

    // A login's cell from env Game_POE2_SPAWN ("x,y"), for testing far from an area's entrance; transfers still arrive
    // by their exit.
    static readonly (int X, int Y)? Poe2SpawnOverride =
        Environment.GetEnvironmentVariable("Game_POE2_SPAWN")?.Split(',') is [var sx, var sy]
            && int.TryParse(sx, out int x) && int.TryParse(sy, out int y) ? (x, y) : null;

    // How long the Gateway waits for the client's C→S 0x355 after a change area before it transfers anyway.
    static readonly TimeSpan Poe2LeaveTimeout = TimeSpan.FromSeconds(2);

    // Auth moves the character to the destination and issues its ticket; 0x29 sends the client there (it reconnects
    // to this Gateway with that ticket).
    // A seed (the capture tour) asks for a new instance with that seed: the destination's 0x1e carries it.
    static async Task TransferPoe2(string remote, uint ticket, ushort from, ushort area, bool byWaypoint, InstanceKeyring keyring,
        Func<byte[], string?, Task> send, uint seed = 0, ulong instance = 0, InstanceSessionPoe2.PortalTravel? portal = null)
    {
        var r = await InstanceControl.CallAsync(new ControlRequest { Op = "transfer", Ticket = ticket, Area = area, New = seed != 0 && instance == 0,
            Seed = instance == 0 ? seed : 0, Instance = instance });
        // Back through a town portal whose instance is gone (6 min after its last player left): a new one of the area.
        if (!r.Ok && portal is not null && instance != 0)
        {
            Console.WriteLine($"[gateway] {remote} portal's instance {instance} of 0x{area:x4} is gone ({r.Error}): a new one");
            (r, portal) = (await InstanceControl.CallAsync(new ControlRequest { Op = "transfer", Ticket = ticket, Area = area }), portal with { ArriveAt = null });
        }
        if (!r.Ok)
        {
            Console.WriteLine($"[gateway] {remote} transfer to 0x{area:x4} failed: {r.Error}");
            return;
        }
        Poe2Areas.CameFrom[r.Ticket] = new(from, byWaypoint, ByPortal: portal is not null, At: portal?.ArriveAt);
        string host = Environment.GetEnvironmentVariable("Game_GATEWAY_HOST") ?? "127.0.0.1";
        ushort port = ushort.TryParse(Environment.GetEnvironmentVariable("Game_GATEWAY_PORT"), out var gp) ? gp : (ushort)6112;
        await send(InstanceProtocolPoe2.ConnectInstance(host, port, r.Ticket, r.Area, keyring.Key(r.Ticket)),
            $"0x29 connect to instance {r.Instance} of area 0x{r.Area:x4} (seed {r.Seed}) at {host}:{port}, ticket 0x{r.Ticket:x8}");
    }

    // Ends a server frame every 33 ms until the connection closes (the length went with the player, 0x2f5), after the
    // session's work for that frame.
    static async Task RunPoe2Frames(Func<byte[], string?, Task> send, Func<IReadOnlyList<byte[]>> tick, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(InstanceSessionPoe2.FrameMs));
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
            {
                // A session bug in one frame must not stop the frames: the client would freeze with no close and
                // nothing in the log. Log it and keep ticking; a dead socket still ends the loop below.
                try
                {
                    foreach (var message in tick()) await send(message, DescribePoe2(message));
                    await send(InstanceProtocolPoe2.FrameEnd(), null);
                }
                catch (Exception e) when (e is not (IOException or ObjectDisposedException or OperationCanceledException or SocketException))
                {
                    Console.WriteLine($"[gateway] frame tick: {e.GetType().Name}: {e.Message}");
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or SocketException) { }
    }

    static string DescribePoe2(byte[] message) => (message[0] << 8 | message[1]) switch
    {
        InstanceProtocolPoe2.LocalPlayerId => "0x24 local player",
        InstanceProtocolPoe2.CreateObjectId => $"0x2f7 object 0x{message[2] << 24 | message[3] << 16 | message[4] << 8 | message[5]:x} ({message.Length} B)",
        InstanceInventoriesPoe2.AddInventoryId => $"0xdf × {message.Length / InstanceInventoriesPoe2.AddInventoryLength} inventories",
        InstanceProtocolPoe2.EnterAreaId => "0x23 enter area",
        InstanceProtocolPoe2.ChangeAreaId => $"0x2f1 change area to 0x{message[3] << 8 | message[4]:x4}",
        InstanceProtocolPoe2.FrameLengthId => $"0x2f5 frame length {message[2]} ms, then 0x2f4 every frame",
        InstanceMovementPoe2.DirectionMoveEchoId => $"0x64 move echo {Convert.ToHexString(message, 13, message.Length - 13)}" +
            $" object 0x{message[2] << 24 | message[3] << 16 | message[4] << 8 | message[5]:x}",
        InstanceSkillsPoe2.ActionStartedId => $"0x1c8 action 0x{message[2] << 24 | message[3] << 16 | message[4] << 8 | message[5]:x} " +
            Convert.ToHexString(message, 13, message.Length - 13),
        // The object and the cell it is put in: scripts/re/poe2/position_drift.py follows the player's teleports.
        InstanceMovementPoe2.TeleportId when message.Length >= 21 =>
            $"0x1dd teleport 0x{message[2] << 24 | message[3] << 16 | message[4] << 8 | message[5]:x} " +
            $"{System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(message.AsSpan(13))},{System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(message.AsSpan(17))}",
        // The attacker and the hit's body (flags, kind, sequence, target): scripts/re/poe2/hit_timing_report.py.
        InstanceSkillsPoe2.ActionHitId => $"0x1cd hit 0x{message[2] << 24 | message[3] << 16 | message[4] << 8 | message[5]:x} " +
            Convert.ToHexString(message, 13, message.Length - 13),
        InstanceProtocolPoe2.RemoveObjectId => $"0x2fa remove object 0x{message[2] << 24 | message[3] << 16 | message[4] << 8 | message[5]:x}",
        // The buff messages' bodies (instance, row, source, flags, fields, the implementation list): PORTING-POE2.md
        // "Contagion crash".
        InstanceBuffsPoe2.AddBuffId => $"0x1eb buff 0x{message[2] << 24 | message[3] << 16 | message[4] << 8 | message[5]:x} " +
            Convert.ToHexString(message, 13, message.Length - 13),
        InstanceBuffsPoe2.RemoveBuffId => $"0x1ec buff off 0x{message[2] << 24 | message[3] << 16 | message[4] << 8 | message[5]:x} " +
            Convert.ToHexString(message, 13, message.Length - 13),
        InstanceProgressionPoe2.ComponentUpdateId => $"0x2f9 component update ({message.Length} B) {Convert.ToHexString(message.AsSpan(13, Math.Min(message.Length - 13, 120)))}",
        InstanceNpcsPoe2.TalkId => $"0xa3 npc 0x{message[2] << 24 | message[3] << 16 | message[4] << 8 | message[5]:x} mode 0x{message[13]:x2}",
        InstanceNpcsPoe2.ShopWindowId => $"0xaf buy window ({message.Length} B)",
        InstanceCheckpointsPoe2.ListId => $"0x352 checkpoint list (wire 0x355) {Convert.ToHexString(message, 3, message.Length - 3)}",
        InstanceWaypointsPoe2.WaypointsId =>$"0x5a waypoints {Convert.ToHexString(message, 7, InstanceWaypointsPoe2.BitsetLength)}",
        InstanceWaypointsPoe2.OpenUiId => $"0x98 open ui kind {message[3]}" + (message[3] == InstanceStashPoe2.OpenStashUi ? " (stash)"
            : message[3] == InstanceGuildPoe2.OpenGuildStashUi ? " (guild stash)"
            : message[3] == InstanceCheckpointsPoe2.OpenMapUi ? " (area map, checkpoint travel)" : ""),
        InstanceStashPoe2.TabListId => $"0x14e stash tab list kind {message[3]}, {message[4] << 8 | message[5]} tabs",
        InstancePassivesPoe2.CharacterPassivesId => $"0x3a passive tree level {message[9]} class {message[10]} ({message.Length} B)",
        InstanceShopPoe2.BalanceId => $"0x14a shop points {(uint)(message[3] << 24 | message[4] << 16 | message[5] << 8 | message[6])}",
        InstanceShopPoe2.PurchaseResultId => $"0x141 purchase result {message[3] << 8 | message[4]}",
        InstanceShopPoe2.OwnedId => $"0x227 owned list {message[^1]}: {(uint)(message[3] << 24 | message[4] << 16 | message[5] << 8 | message[6])} records",
        InstanceShopPoe2.HideoutsId => "0x228 hideouts (none)",
        InstanceShopPoe2.HideoutUnlocksId => "0x229 hideout unlocks (none)",
        InstanceShopPoe2.WornId => $"0x226 worn cosmetics: {message[3]} records",
        InstanceShopPoe2.ChatLineId => "0x18 chat line",
        InstanceGuildPoe2.JoinedId => $"0x168 guild ({message.Length} B)",
        InstanceGuildPoe2.LeftId => "0x169 left the guild",
        InstanceGuildPoe2.DetailsId => $"0x16c guild details ({message.Length} B)",
        var id => $"0x{id:x}",
    };
}
