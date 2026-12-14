using GameServer.Core.Accounts;
using System.Buffers.Binary;
using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

/// <summary>
/// One PoE2 client on the instance connection, after the area message (PORTING-POE2.md, waves 9–13): turns the
/// client's decrypted messages into the server's answers. The Gateway does the I/O and ends a server frame
/// (<see cref="InstanceProtocolPoe2.FrameEnd"/>) every <see cref="FrameMs"/> once <see cref="InWorld"/> is set.
/// </summary>
public sealed partial class InstanceSessionPoe2
{
    public const uint DefaultPlayerId = 0x1000;
    public const string DefaultObjectType = "Metadata/Characters/Int/IntFour";
    public const byte FrameMs = 33;

    /// <summary>The middle of Clearfell Encampment (G1_town): the walkable cell farthest from any blocked one in the
    /// client's walk map (43 cells, captured 2026-11-03), like PoE1's town spawns. The server has no PoE2 area
    /// layouts to read a start point from yet.</summary>
    public static readonly (int X, int Y) G1TownSpawn = (296, 262);

    /// <summary>Whether the PoE2 player walks on a cell of a walk map (1 byte per cell, row by row): on any value from 1.
    /// PoE1's player needs 2 (its size 1 + 1); live 2026-11-03 the PoE2 player stood on 1s (56 of 230 samples) and
    /// never on a 0, and a held walk stopped where the 1s end.</summary>
    public static Func<int, int, bool> Walkable(byte[] cells, int width, int height) =>
        (x, y) => x >= 0 && y >= 0 && x < width && y < height && cells[y * width + x] >= 1;

    // C→S messages of a fixed length (id included), from live captures (2026-11-03). 0x63 is parsed; any other id stops
    // the split, as the stream has no length prefix.
    static readonly Dictionary<ushort, int> FixedLengths = new()
    {
        [0x1c] = 7, [0x5c] = 8, [InstanceCombatPoe2.ResurrectId] = 4, [InstanceProtocolPoe2.AreaGeneratedId] = 11, [0xbc] = 5, [0x13d] = 3,
        [InstanceNpcsPoe2.ChooseTalkId] = 4, [InstanceNpcsPoe2.CloseTalkId] = 3, [InstanceWaypointsPoe2.TravelId] = InstanceWaypointsPoe2.TravelLength,
        [InstancePassivesPoe2.AllocateId] = InstancePassivesPoe2.AllocateLength, [InstancePassivesPoe2.RefundId] = InstancePassivesPoe2.RefundLength,
        [InstancePassivesPoe2.RefundAllId] = InstancePassivesPoe2.RefundAllLength, [InstancePassivesPoe2.ChooseId] = InstancePassivesPoe2.ChooseLength,
        [InstancePassivesPoe2.ChooseAltId] = InstancePassivesPoe2.ChooseLength, [InstancePassivesPoe2.ConfirmId] = InstancePassivesPoe2.ConfirmLength,
        [InstancePassivesPoe2.ConfirmAltId] = InstancePassivesPoe2.ConfirmLength, [0x137] = 4,
        [InstancePassivesPoe2.AscendancyChoiceId] = InstancePassivesPoe2.AscendancyChoiceLength,
        [InstanceGemsPoe2.CutGemId] = InstanceGemsPoe2.CutGemLength, [InstanceGemsPoe2.CutGemIntoSlotId] = InstanceGemsPoe2.CutGemIntoSlotLength,
        [InstanceItemsPoe2.PickUpId] = InstanceItemsPoe2.PickUpLength, [InstanceItemsPoe2.PlaceId] = InstanceItemsPoe2.PlaceLength,
        [InstanceItemsPoe2.UseOnId] = InstanceItemsPoe2.UseOnLength,
        [InstanceEquipmentPoe2.SwapWeaponSetId] = InstanceEquipmentPoe2.SwapWeaponSetLength,
        [InstanceFlasksPoe2.UseFlaskId] = InstanceFlasksPoe2.UseFlaskLength,
        [InstanceFlasksPoe2.UseFlaskSlotId] = InstanceFlasksPoe2.UseFlaskSlotLength,
        [InstanceItemsPoe2.GridPickUpId] = InstanceItemsPoe2.GridPickUpLength,
        [InstanceItemsPoe2.GridStackPickUpId] = InstanceItemsPoe2.GridStackPickUpLength,
        [InstanceItemsPoe2.GridPlaceId] = InstanceItemsPoe2.GridPlaceLength, [InstanceSkillsPoe2.AimId] = InstanceSkillsPoe2.AimLength,
        [0x173] = 3, [0x17a] = 3, [0x1ac] = 3, [Poe2Travel.CaravanStopId] = Poe2Travel.CaravanStopLength,
        [InstanceHeldPoe2.AimAbsoluteId] = InstanceHeldPoe2.AimAbsoluteLength, [InstanceHeldPoe2.AimObjectId] = InstanceHeldPoe2.AimObjectLength,
        [InstanceHeldPoe2.HeldAimId] = InstanceHeldPoe2.HeldAimLength, [InstanceHeldPoe2.HeldTargetId] = InstanceHeldPoe2.HeldTargetLength,
        [InstanceMysteryBoxesPoe2.OpenId] = InstanceMysteryBoxesPoe2.OpenLength,
        [0x221] = 3, [0x23d] = 4, [InstanceShopPoe2.BalanceRequestId] = InstanceShopPoe2.BalanceRequestLength,
        [InstanceShopPoe2.ListsRequestId] = InstanceShopPoe2.ListsRequestLength, [InstanceShopPoe2.PickCosmeticId] = InstanceShopPoe2.PickCosmeticLength, [InstanceProtocolPoe2.PauseRequestId] = 4, [0x2e6] = 4, [0x357] = 3,
        [InstanceNpcsPoe2.CtrlBuyId] = InstanceNpcsPoe2.CtrlBuyLength, [ReleaseSkillId] = ReleaseSkillLength,
        [InstanceNpcsPoe2.ShopOtherId] = InstanceNpcsPoe2.ShopOtherLength,
        [InstanceNpcsPoe2.SellHeldId] = InstanceNpcsPoe2.SellHeldLength,
        [InstanceStashPoe2.RequestTabId] = InstanceStashPoe2.RequestTabLength, [InstanceStashPoe2.MoveTabId] = InstanceStashPoe2.MoveTabLength,
        [InstanceStashTabsPoe2.ColourTabId] = InstanceStashTabsPoe2.ColourTabLength,
        [InstanceStashPoe2.QuickDepositId] = InstanceStashPoe2.QuickDepositLength, [InstanceStashPoe2.QuickWithdrawId] = InstanceStashPoe2.QuickWithdrawLength,
        [InstanceNpcsPoe2.TradeAnswerId] = InstanceNpcsPoe2.TradeAnswerLength, [InstanceNpcsPoe2.TradeOfferId] = InstanceNpcsPoe2.TradeOfferLength,
        [InstanceNpcsPoe2.TradeMoveId] = InstanceNpcsPoe2.TradeMoveLength, [InstanceNpcsPoe2.TradeMoveAllId] = InstanceNpcsPoe2.TradeMoveLength,
        [InstanceNpcsPoe2.TradeAcceptId] = InstanceNpcsPoe2.TradeAcceptLength, [InstanceNpcsPoe2.TradeUnacceptId] = InstanceNpcsPoe2.TradeUnacceptLength,
        // The Salvage Bench (wave 106): salvage 0x7a and the window closed, code 0x36e (wire 0x371).
        [InstanceBenchesPoe2.SalvageId] = InstanceBenchesPoe2.SalvageLength, [InstanceBenchesPoe2.CloseUiId] = InstanceBenchesPoe2.CloseUiLength,
    };

    /// <summary>How near (in cells) the walk estimate must come to an exit to take it. The client's click on an exit
    /// is not mapped yet (the exits are not targetable), so walking into the gate takes it.</summary>
    public const int ExitReach = 6;

    private PlayerObjectPoe2 _player;
    private readonly string _objectType;
    private readonly IReadOnlyList<AreaTransitionObjectPoe2> _exits;
    private readonly IReadOnlyList<Poe2Monster> _monsters;
    private readonly int[] _monsterLife;
    private readonly Random _random;

    /// <param name="walkable">The area's walkability (cells the client walks on), when the server has its walk map;
    /// without it the walk estimate goes through walls.</param>
    /// <param name="levelStarts">Each level's starting experience (ExperienceLevels, index = level − 1); without it the
    /// player stays level 1.</param>
    /// <param name="onLevel">Called with the new level when a kill levels the player up (under the session's lock).</param>
    /// <param name="itemTypes">The item types monsters drop (<see cref="Poe2Items"/>); without them nothing drops.</param>
    /// <param name="serverObjects">The area's NPCs, waypoint and other server objects (<see cref="World.Poe2ServerObjects"/>);
    /// their states are set for the character's quest flags.</param>
    /// <param name="questFlags">The character's quest flags (QuestFlags Ids) and <paramref name="waypoints"/> its activated
    /// waypoints (WorldAreas Ids), from its save; <paramref name="onQuestFlags"/> and <paramref name="onWaypoints"/> get
    /// each new whole list to save (under the session's lock).</param>
    /// <param name="quests">The quest tables (<see cref="Poe2Quests"/>); without them flags are kept but not sent and no
    /// waypoint is known.</param>
    /// <param name="area">The area the session serves: its entry flags are set and, in a town, its waypoint activated.</param>
    /// <param name="passives">The character's allocated passive nodes (<see cref="Poe2Passives.Encode"/>), from its save;
    /// <paramref name="onPassives"/> gets each new whole list to save; <paramref name="passiveNodes"/> gives their stats
    /// and the refund's cost, paid from <paramref name="gold"/>, the character's gold; <paramref name="onProgress"/> gets
    /// the total experience and the gold whenever either changes (a kill, a gold pile taken, a refund), to save.</param>
    /// <param name="gems">The character's socketed skill gems (<see cref="Poe2Gems.Encode"/>), from its save;
    /// <paramref name="onGems"/> gets each new whole list to save; <paramref name="gemTable"/> gives their skills;
    /// <paramref name="startingGem"/> sockets the class's starting gem for a character with no gem (as PoE2 does);
    /// <paramref name="startingUncutGem"/> puts an Uncut Skill Gem (Level 1) in its inventory as well (for tests).</param>
    /// <param name="items">The character's saved inventory (<see cref="SavedItem"/>); <paramref name="onItems"/> gets the
    /// whole inventory to save after each change (a pickup, a move, a gem cut). <paramref name="startingFlasks"/> gives a
    /// character without flasks the two a new PoE2 character has.</param>
    /// <param name="skillSlots">The character's saved skill bar (slot &lt;&lt; 24 | skill id), sent with the skill list on
    /// entering; <paramref name="onSkillSlots"/> gets the whole new bar after each change.</param>
    /// <param name="mods">The item mods currency rolls (<see cref="Poe2ModTable"/>); without them no orb changes an item.</param>
    /// <param name="minion">Unearth's minion at the player's level; <paramref name="minionAt"/> makes it at another level
    /// (a socketed minion gem's, MinionGemLevelScaling). Without either Unearth raises nothing.</param>
    public InstanceSessionPoe2(PlayerObjectPoe2 player, string objectType = DefaultObjectType, uint playerId = DefaultPlayerId,
        double walkSpeed = DirectionWalk.DefaultSpeed, Func<int, int, bool>? walkable = null,
        IReadOnlyList<AreaTransitionObjectPoe2>? exits = null, IReadOnlyList<Poe2Monster>? monsters = null,
        Random? random = null, IReadOnlyList<uint>? levelStarts = null, Action<int>? onLevel = null,
        IReadOnlyDictionary<string, Poe2Items.ItemType>? itemTypes = null, Poe2Items.ItemType? weapon = null,
        IReadOnlyList<ServerObjectPoe2>? serverObjects = null, IEnumerable<string>? questFlags = null,
        IEnumerable<string>? waypoints = null, Poe2Quests? quests = null, Poe2Areas.Area? area = null,
        Action<IReadOnlyCollection<string>>? onQuestFlags = null, Action<IReadOnlyCollection<string>>? onWaypoints = null,
        IEnumerable<int>? passives = null, Action<IReadOnlyCollection<int>>? onPassives = null, ushort questPassivePoints = 0,
        Poe2Passives? passiveNodes = null, uint gold = 0, Action<uint, uint>? onProgress = null,
        IEnumerable<int>? gems = null, Action<IReadOnlyCollection<int>>? onGems = null, Poe2Gems? gemTable = null, bool startingGem = false,
        bool startingUncutGem = false, IEnumerable<SavedItem>? items = null, Action<IReadOnlyList<SavedItem>>? onItems = null,
        bool startingFlasks = false, IEnumerable<int>? skillSlots = null, Action<IReadOnlyList<int>>? onSkillSlots = null,
        Poe2Monster? minion = null, Poe2ModTable? mods = null, IEnumerable<int>? checkpoints = null,
        Action<IReadOnlyList<int>>? onCheckpoints = null, Func<byte, Poe2Monster?>? minionAt = null, byte weaponSet = 0, Action<byte>? onWeaponSet = null,
        IEnumerable<SavedItem>? stash = null, Action<IReadOnlyList<SavedItem>, IReadOnlyList<SavedItem>>? onStashMove = null,
        IEnumerable<SavedStashFolder>? stashFolders = null, Action<IReadOnlyList<SavedStashFolder>>? onStashFolders = null,
        IEnumerable<SavedStashTab>? stashTabs = null, Action<IReadOnlyList<SavedStashTab>, uint?>? onStashTabs = null,
        IReadOnlyList<ChestObjectPoe2>? chests = null, IEnumerable<int>? openedChests = null, Action<IReadOnlyList<int>>? onChests = null,
        Poe2StashLayouts? stashLayouts = null)
    {
        _minionType = minion;
        _minionAt = minionAt;
        _onSkillSlots = onSkillSlots;
        foreach (int saved in skillSlots ?? [])
            if ((uint)saved >> 24 < InstanceProtocolPoe2.SkillBarSlots) _slots[(byte)((uint)saved >> 24)] = (uint)saved & 0xffffff;
        _onProgress = onProgress;
        (_player, _objectType, PlayerId, _exits, _monsters) = (player, objectType, playerId, exits ?? [], monsters ?? []);
        InitQuests(serverObjects, questFlags, waypoints, quests, area, onQuestFlags, onWaypoints);
        InitCheckpoints(checkpoints, onCheckpoints);
        InitPassives(passives, questPassivePoints, passiveNodes, onPassives, gold);
        Walk = new DirectionWalk(player.GridX, player.GridY, walkSpeed, WithQuestBlockers(WithCheckpointFootprints(walkable)));
        _walkSpeed = walkSpeed;
        _walkable = walkable;
        _monsterLife = [.. _monsters.Select(m => (int)m.Object.Life)];
        _random = random ?? Random.Shared;
        InitExperience(levelStarts, onLevel);
        InitChests(chests, openedChests, onChests);   // before the loot: dropped items' ids follow the chests'
        InitLoot(itemTypes, weapon);
        InitCurrency(mods);
        InitItems(items, onItems, weaponSet, onWeaponSet);
        InitStashTabs(stashTabs, onStashTabs, stashLayouts);
        InitStash(stash, onStashMove);
        InitStashFolders(stashFolders, onStashFolders);
        InitFlasks(startingFlasks);
        InitGems(gems, gemTable, onGems, startingGem, startingUncutGem);
        InitTestUniques();
        InitMonsters();
        InitBosses();
    }

    private readonly double _walkSpeed;

    // The area's walk map (monsters route round its walls), or null.
    private readonly Func<int, int, bool>? _walkable;

    public uint PlayerId { get; }
    public DirectionWalk Walk { get; }

    /// <summary>The exit the player took (the change area was sent), or null; null too when it travels by waypoint
    /// (<see cref="LeavingTo"/> is set either way).</summary>
    public AreaTransitionObjectPoe2? LeavingBy { get; private set; }

    /// <summary>Set when the client answered the change area with C→S <see cref="InstanceProtocolPoe2.LeavingId"/>:
    /// the server can send it to the destination.</summary>
    public bool LeaveAcknowledged { get; private set; }

    // Exits are taken only once the player has been out of reach of all of them (an arrival can be beside one).
    private bool _awayFromExits;
    private readonly object _lock = new();

    /// <summary>Set once the player is sent (after the client's 0x9a): from then on the server ends frames.</summary>
    public bool InWorld { get; private set; }

    /// <summary>The tile and doodad hashes of the client's own generation of the area (its 0x9a), once it has sent them.</summary>
    public (uint Tile, uint Doodad)? ClientAreaHashes { get; private set; }

    /// <summary>Sends the player to <paramref name="destinationHash16"/> as an exit would (the dev capture tour,
    /// Poe2Tour): the change area (0x2f1), with <see cref="LeavingTo"/> set; null before the player is in the world or
    /// once it is leaving.</summary>
    public byte[]? LeaveFor(ushort destinationHash16)
    {
        lock (_lock)
        {
            if (!InWorld || LeavingTo is not null) return null;
            (LeavingBy, LeavingTo) = (null, destinationHash16);
            return InstanceProtocolPoe2.ChangeArea(destinationHash16);
        }
    }

    /// <summary>The answers to one client message at <paramref name="now"/> (seconds, monotonic); empty for the
    /// messages the server does not answer.</summary>
    public IReadOnlyList<byte[]> Handle(ReadOnlySpan<byte> message, double now)
    {
        lock (_lock)
        {
            RollTick(now);   // the walk estimate along a dodge roll (InstanceSessionPoe2.Dodge.cs)
            observationTime = now;
            using var input = measure is not null && message.Length >= 2 && message[0] == 1 && message[1] is >= 0xa5 and <= 0xad
                ? measure.Enter(measure.Emit("input", now, PlayerId, null, new { bytes = Convert.ToHexString(message) }, action: true)) : null;
            var sprint = SprintInput(message, now);
            // What a use schedules is the player's (InstanceSessionPoe2.FrameSync.cs).
            bool outerWork = _playerWork;
            _playerWork = true;
            IReadOnlyList<byte[]> answers;
            try { answers = HandleLocked(message, now); }
            finally { _playerWork = outerWork; }
            _startsNow = false;
            NotePlayerActions(answers, now);
            if (measure is not null) MeasurePackets(answers, now);
            return sprint.Count == 0 ? answers : [.. sprint, .. answers];
        }
    }

    private IReadOnlyList<byte[]> HandleLocked(ReadOnlySpan<byte> message, double now)
    {
        if (LeavingTo is not null && message.Length >= 2 && BinaryPrimitives.ReadUInt16BigEndian(message) == InstanceProtocolPoe2.LeavingId)
        {
            LeaveAcknowledged = true;
            return [];
        }
        if (!InWorld && InstanceProtocolPoe2.ReadAreaGenerated(message) is { } generated)
        {
            InWorld = true;
            ClientAreaHashes = generated;
            ArriveMonsters(now);
            return EnterWorld();
        }
        if (InWorld && message.Length >= 2 && BinaryPrimitives.ReadUInt16BigEndian(message) == LoadedId) NoteClientReady(now);
        // Outside towns the client asks to pause while it loads the area, then to resume: answer with the state, as
        // PoE1's server answers 0x1d4 with 0x1d3.
        if (InstanceProtocolPoe2.ReadPauseRequest(message) is { } pause)
        {
            PauseMonsters(pause, now);
            return [InstanceProtocolPoe2.PauseState(pause)];
        }
        if (InWorld && _playerLife <= 0 && InstanceCombatPoe2.IsResurrect(message)) return Resurrect(now);
        // A dead player neither walks nor attacks (until resurrected).
        if (InWorld && _playerLife <= 0 && (InstanceMovementPoe2.ReadDirectionMove(message, out _) is not null ||
            InstanceSkillsPoe2.ReadUseSkill(message, out _) is not null)) return [];
        // A use on a monster tells where the client shows it (InstanceSessionPoe2.MonsterSync.cs, AnchorOnUse).
        if (InWorld && InstanceSkillsPoe2.ReadUseSkill(message, out _) is { TargetId: not null } seen) AnchorOnUse(seen, now);
        // A stunned player does not act until the stun ends (InstanceSessionPoe2.Stun.cs, Game_POE2_STUN). A held skill's
        // continuation starts nothing anyway: it still names the hold's next target (the cursor moved onto a monster, or
        // its target died), which the hold takes up after the stun.
        if (InWorld && PlayerStunBlocks(now) && InstanceSkillsPoe2.ReadUseSkill(message, out _) is { } stunnedUse)
            return UseDuringStun(stunnedUse, now);
        // A held skill's continuations, re-aims and key release (wave 84, InstanceSessionPoe2.HeldSkills.cs).
        if (InWorld && HandleHeld(message, now) is { } heldAnswer) return heldAnswer;
        // A use while the player's action plays starts now (cutting it) or waits for it, as the client's own queue
        // decides (InstanceSessionPoe2.ActionQueue.cs).
        // (Once per use: a noted use handled again, MergeAnswer, has passed it.)
        if (InWorld && _playerLife > 0 && !_noteDone && InstanceSkillsPoe2.ReadUseSkill(message, out _) is { } gated && GateUse(message, gated, now) is { } waiting)
            return waiting;
        // The dodge roll: in lockstep the client rolls only from the server's 0x1c8 (InstanceSessionPoe2.Dodge.cs).
        if (InWorld && InstanceSkillsPoe2.ReadUseSkill(message, out _) is { } rollUse && UseDodgeRoll(rollUse, now) is { } rolled) return rolled;
        // The messages wave 87 decoded (InstanceSessionPoe2.ClientMessages.cs): error reports, exit, settings. The held
        // re-aims it also frames (0x1aa, 0x1a9) are answered above by the hold.
        // The camp's Salvage Bench (wave 106, Game_POE2_BENCHES=1): salvage (0x7a) and the window closed (code 0x36e, wire 0x371).
        if (InWorld && HandleBench(message) is { } bench) return bench;
        if (InWorld && HandleTownPortal(message, now) is { } townPortal) return townPortal;   // C→S 0xd0, a Portal Scroll, a portal's click
        // Checkpoint travel: the destination list asked for (wire 0x354) and a node of the area map picked (wire 0x356).
        if (HandleCheckpointMessage(message, now) is { } checkpointAnswer) return checkpointAnswer;
        if (HandleClientMessage(message, now) is { } wave87) return wave87;
        if (InWorld && HandleTravel(message) is { } travelAnswer) return travelAnswer;   // wave 90: the caravan's 0x143
        if (InWorld && HandleEndgame(message) is { } endgame) return endgame;   // wave 105: /atlas, Game_POE2_ENDGAME
        if (InWorld && HandleGeal(message, now) is { } geal) return geal;      // /geal: a client Function (S→C 0x2ba)
        if (InWorld && InstanceMovementPoe2.ReadDirectionMove(message, out _) is { } move)
        {
            // The player's own action in progress and a direction the client does not let cancel it (Actor 0x141e5e000,
            // InstanceSessionPoe2.HeldSkills.cs): the action plays on, the hold with it, and the walk waits for its end.
            // Cutting it here started the held skill again at once: a second 0x1c8 within 1-32 ms of each move, whose
            // cast restarted and whose cell put the player back (live 2026-11-30).
            // A dodge roll is never cancelled by a direction (0x141e5e388, InstanceSessionPoe2.Dodge.cs).
            bool actionKept = RollKeepsMove(now) || MoveKeepsAction(move.Dx, move.Dy, now);
            if (!actionKept)
            {
                // A move ends the attack in progress (the client drops its action), but not a bolt being cast (Chaos
                // Bolt is cast while moving). An action the client stands for (the walk paused) that the move cancels
                // (against the facing, outside its lock window: MoveKeepsAction) is gone on the client before its
                // release, so its casts go too (the action queue, Game_POE2_ACTION_QUEUE).
                bool castCancelled = QueuePlayerActions && now < Walk.PausedUntil && _approach is null
                    && !(_attack is { } approaching && approaching.Stop != approaching.From && now < approaching.Arrive);
                CancelAttack(now, dropCasts: castCancelled);
                _approach = null;
                _clientActionEnds = Math.Min(_clientActionEnds, now);   // its later projectile hits name the clone
                EndPlayerAction(now);   // a use from now starts at once (the action queue)
                // The client cancelled its action and walks now; a stun or a freeze still holds it (HoldWalk).
                if (now < Walk.PausedUntil && !PlayerStunBlocks(now)) Walk.PauseUntil(now);
            }
            CancelPickup(now);
            CancelTalk(now);
            CancelChestAction(now);
            // A held spell goes on while the player walks (Chaos Bolt: can_perform_skill_while_moving; a WASD step ended
            // the hold, live 2026-11-29); a held melee attack ends, unless its swing goes on.
            if (actionKept) { }
            else if (_held is { } walking && _player.Skills?.FirstOrDefault(sk => sk.Id == walking.SkillId) is { } heldSkill
                && (AttackPoe2.Of(heldSkill) is { Projectile: true } || HeldWhileMoving(walking.SkillId))) { }
            else _held = null;
            // Outside lockstep (or with the patched sender) the client reports its own cell: start from it instead of
            // the estimate.
            if (move.X != 0 || move.Y != 0)
            {
                Walk.Place(move.X, move.Y, now);
                RebaseRoll(move.X, move.Y, now);
            }
            var (x, y) = Walk.Turn(move.Dx, move.Dy, now);
            return [InstanceMovementPoe2.DirectionMoveEcho(PlayerId, move.Dx, move.Dy, x, y, move.Flag != 0)];
        }
        if (InWorld && InstanceProtocolPoe2.ReadSetSkillSlot(message) is { } bind) return BindSlot(bind.Slot, bind.SkillId);
        if (InWorld && InstanceNpcsPoe2.ReadChooseTalk(message) is byte option) return ChooseTalk(option);
        if (InWorld && InstanceNpcsPoe2.IsCloseTalk(message)) return CloseTalk();
        if (InWorld && InstanceNpcsPoe2.ReadBuy(message) is { } buy) return ClaimReward(buy.ItemId, buy.InventoryId, buy.X, buy.Y) ?? BuyFromShop(buy.ItemId, buy.InventoryId, buy.X, buy.Y);
        if (InWorld && InstanceNpcsPoe2.ReadCtrlBuy(message) is uint ctrlClick) return ClaimReward(ctrlClick) ?? CtrlClickWithVendor(ctrlClick);
        // Guilds (wave 60): the Guild panel, /myguild, and the guild stash's Ctrl + clicks (before the personal stash's).
        if (InWorld && HandleGuild(message) is { } guild) return guild;
        // Ctrl + click with the stash open (wave 52): into the tab shown or the affinity tab, or out of a tab.
        // The kind byte's low bits name the list the tab index is of: the personal one, or the Merchant's tabs (kind 2).
        // 0x101's raw u64 (+0x20 of the builder's message) names a Map page shown (its sub-stash key).
        if (InWorld && InstanceStashPoe2.ReadQuickDeposit(message) is { } deposit)
            return QuickDeposit(deposit.ItemId, (byte)(message[9] & 0x3f), [deposit.Tab], BinaryPrimitives.ReadUInt64LittleEndian(message[12..]));
        if (InWorld && InstanceStashPoe2.ReadQuickDepositAffinity(message) is { } affinity) return QuickDeposit(affinity.ItemId, (byte)(message[7] & 0x3f), affinity.Tabs);
        if (InWorld && InstanceStashPoe2.ReadQuickWithdraw(message) is { } withdraw) return QuickWithdraw((byte)(message[9] & 0x7f), withdraw.Tab, withdraw.ItemId, withdraw.Bulk);
        if (InWorld && InstanceNpcsPoe2.IsSellHeld(message)) return SellHeld();
        // The sell window (InstanceSessionPoe2.Sale.cs): offer, take back, Accept (0xd7, or 0xd2 with an answer), Cancel.
        if (InWorld && InstanceNpcsPoe2.ReadTradeOffer(message) is { } offer) return OfferForSale(offer.InventoryId, offer.ItemId, offer.X, offer.Y);
        if (InWorld && InstanceNpcsPoe2.ReadTradeMove(message) is { } tradeMove) return MoveForSale(tradeMove.ItemId, tradeMove.InventoryId);
        if (InWorld && InstanceNpcsPoe2.ReadTradeAccept(message) is not null) return AcceptSale();
        if (InWorld && InstanceNpcsPoe2.IsTradeUnaccept(message)) return [];
        if (InWorld && _saleMine is not null && InstanceNpcsPoe2.ReadTradeAnswer(message) is { Other: 0 } answer)
            return answer.Answer != 0 ? AcceptSale() : [.. EndDialogue()];
        if (InWorld && InstanceWaypointsPoe2.ReadTravel(message) is { } travel) return Travel(travel);
        if (InWorld && InstancePassivesPoe2.ReadAllocate(message) is { } allocate) return AllocatePassive(allocate);
        if (InWorld && InstancePassivesPoe2.ReadRefund(message) is { } refund) return RefundPassive(refund.Node);
        if (InWorld && InstancePassivesPoe2.IsRefundAll(message)) return RefundAllPassives();
        if (InWorld && HandlePassiveExtras(message) is { } passiveExtra) return passiveExtra;   // wave 101
        if (InWorld && InstanceGemsPoe2.ReadCutGem(message) is { } cut) return CutGem(cut);
        if (InWorld && InstanceGemsPoe2.ReadSocketClick(message) is { } click && IsGemSocket(click)) return SocketGem(click);
        if (InWorld && InstanceItemsPoe2.ReadPickUp(message) is { } pickUp) return PickUpItem(pickUp);
        if (InWorld && InstanceItemsPoe2.ReadGridPickUp(message) is { } gridPickUp)
            return gridPickUp.InventoryId == _saleMine?.InventoryId ? [.. PickUpItem(gridPickUp), .. Quote()] : PickUpItem(gridPickUp);
        if (InWorld && InstanceItemsPoe2.ReadGridPlace(message) is { } gridPlace)
            return gridPlace.InventoryId == _saleMine?.InventoryId ? [.. PlaceItem(gridPlace), .. Quote()] : PlaceItem(gridPlace);
        if (InWorld && InstanceItemsPoe2.ReadPlace(message) is { } place) return PlaceItem(place);
        if (InWorld && InstanceItemsPoe2.ReadUseOn(message) is { } useOn) return UseItemOn(useOn);
        if (InWorld && message.Length == 4 && message[0] == 0x02 && message[1] == 0x3d) return TutorialDone(message[3]);
        // /merchant: the async trade stash with the Merchant's tabs (wave 57; the game's way is Ange's "Manage Shop").
        if (InWorld && InstanceShopPoe2.ReadChat(message) is { } chat && IsMerchantCommand(chat)) return OpenMerchantTabs();
        // The Merchant's tabs' prices (C→S 0x1bb, 0x1bc) and the local buyer (/merchant sell), wave 109.
        if (InWorld && InstanceShopPoe2.ReadChat(message) is { } sellChat && IsMerchantSellCommand(sellChat)) return MerchantSellNow();
        if (InWorld && InstanceAsyncTradePoe2.ReadSetPrice(message) is { } setPrice) return SetItemPrice(setPrice);
        if (InWorld && InstanceAsyncTradePoe2.ReadPriceAndMove(message) is { } priceAndMove) return PriceAndMoveItem(priceAndMove);
        // The microtransaction shop: its balance, owned lists and purchases, and the /points chat command (wave 56).
        if (InWorld && HandleShop(message) is { } shop) return shop;
        if (InWorld && InstanceStashPoe2.ReadRequestTab(message) is { } tabRequest) return RequestStashTab(tabRequest.Kind, tabRequest.Tab);
        if (InWorld && InstanceStashPoe2.ReadMoveTab(message) is { } moveTab) return MoveStashTab(moveTab.Kind, moveTab.Tab, moveTab.Folder);
        // The tab settings: a premium tab's (or a folder's) name, a premium tab's colour (wave 57).
        if (InWorld && InstanceStashTabsPoe2.ReadRenameTab(message) is { } rename) return RenameStashTab(rename.Kind, rename.Tab, rename.Name);
        if (InWorld && InstanceStashTabsPoe2.ReadColourTab(message) is { } colour) return ColourStashTab(colour.Kind, colour.Tab, colour.Colour);
        if (InWorld && InstanceEquipmentPoe2.ReadSwapWeaponSet(message) is byte weaponSet) return SwapWeaponSet(weaponSet);
        // 0x70 names the inventory: a right-click in the main inventory uses the item there (a quest item, wave 50).
        if (InWorld && InstanceFlasksPoe2.ReadUseFlask(message) is { } flask)
            return flask.InventoryId == _mainInventory.InventoryId ? UseItem(flask.ItemId) : UseFlask(flask, now);
        // The flask bar's slot (build 26744644): the flask whose cell is that slot.
        if (InWorld && InstanceFlasksPoe2.ReadUseFlaskSlot(message) is uint slot)
            return _flasks.Items.FirstOrDefault(e => e.X == slot) is { } inSlot
                ? UseFlask(new(_flasks.InventoryId, inSlot.Id), now) : [];
        // A chest or a breakable (wave 68): a click opens it, an attack breaks a breakable.
        if (InWorld && InstanceSkillsPoe2.ReadUseSkill(message, out _) is { } chestUse && UseOnChest(chestUse, now) is { } chest) return chest;
        if (InWorld && InstanceSkillsPoe2.ReadUseSkill(message, out _) is { TargetId: { } item } pick && _groundItems.ContainsKey(item))
            return BeginPickup(item, pick, now);
        if (InWorld && InstanceSkillsPoe2.ReadUseSkill(message, out _) is { TargetId: { } npc } talk && IsUsable(npc))
            return BeginTalk(npc, talk, now);
        // The wave 64 skills (minions beyond Unearth, curses, marks, offerings, persistent skills, warcries:
        // InstanceSessionPoe2.MinionSkills.cs, .Curses.cs, .Buffs.cs); any other use is noted there (its elements).
        if (InWorld && !_noteDone && HandleSkillKinds(message, now) is { } skillKind) return skillKind;
        // A skill with a behaviour answers its own use (the skill engine, InstanceSessionPoe2.SkillEngine.cs); the aim is
        // made relative to the player (a use on an object sends the object's absolute cell).
        if (InWorld && InstanceSkillsPoe2.ReadUseSkill(message, out _) is { } engineUse && BehaviourOf(engineUse.SkillId) is not null)
        {
            var engineFrom = Walk.Cell(now);
            var engineAimAt = engineUse.TargetId is null ? (engineUse.X, engineUse.Y) : (engineUse.X - engineFrom.X, engineUse.Y - engineFrom.Y);
            if (UseRegistered(engineUse.SkillId, engineUse.Flags, engineUse.TargetId, engineAimAt, now) is { } used) return used;
        }
        // A minion skill on an object (Unearth with the cursor on a corpse): a raise at that object's cell. Answered as an
        // attack on the object, it raised nothing (live 2026-11-29).
        if (InWorld && InstanceSkillsPoe2.ReadUseSkill(message, out _) is { TargetId: { } corpse } raiseAt &&
            _player.Skills?.FirstOrDefault(s => s.Id == raiseAt.SkillId) is { Minion: true })
        {
            if (!SpendMana(raiseAt.SkillId, out var spent)) return [];
            (int X, int Y) from = Walk.Cell(now);
            long i = (long)corpse - MonsterId(0);
            (int X, int Y) cell = i >= 0 && i < _monsters.Count ? MonsterCell((int)i, now) : (from.X + raiseAt.X, from.Y + raiseAt.Y);
            return [UseMinionSkill(raiseAt.SkillId, raiseAt.Flags, (cell.X - from.X, cell.Y - from.Y), now), .. spent];
        }
        if (InWorld && InstanceSkillsPoe2.ReadUseSkill(message, out _) is { TargetId: { } target } use &&
            _player.Skills?.FirstOrDefault(s => s.Id == use.SkillId) is { } skill)
        {
            // A gem attack the hand cannot use (InstanceSessionPoe2.Attacks.cs) gets nothing; on a monster it costs its mana.
            if (AttackRefused(use.SkillId)) return [];
            byte[][] spentOnTarget = [];
            if (MonsterIndex(target) is not null && AttackPoe2.Of(skill) is not null && !SpendMana(use.SkillId, out spentOnTarget)) return [];
            // An attack on an object waits for the server, as in PoE1: start it from where the player is; the action
            // walks into range itself.
            if (MonsterIndex(target) is not null && AttackPoe2.Of(skill) is not null) _held = new(use.SkillId, use.Flags, target, (use.X, use.Y));
            return [UseOnObject(skill, use.Flags, target, (use.X, use.Y), now), .. spentOnTarget];
        }
        // The button of a held use let go (C→S 0x1ac, 3 bytes; live 2026-11-29, also right after a plain click).
        if (message.Length >= 2 && BinaryPrimitives.ReadUInt16BigEndian(message) == ReleaseId)
        {
            ReleaseQueuedUse(null);
            _held = null;
            return ReleaseRegistered(now);
        }
        // An attack at the ground (x, y relative to the player) waits for the server too: unanswered, the client sent no
        // further use (live 2026-11-04). It hits the monsters in its area (InstanceSessionPoe2.Slams.cs). The dodge roll
        // is answered above (InstanceSessionPoe2.Dodge.cs); holding its key sprints (InstanceSessionPoe2.Sprint.cs).
        if (InWorld && _approach is not null) ApproachTick(now);
        if (InWorld && InstanceSkillsPoe2.ReadUseSkill(message, out _) is { TargetId: null } raise &&
            _player.Skills?.FirstOrDefault(s => s.Id == raise.SkillId) is { Minion: true })
            return SpendMana(raise.SkillId, out var spentOnRaise)
                ? [UseMinionSkill(raise.SkillId, raise.Flags, (raise.X, raise.Y), now), .. spentOnRaise] : [];
        if (InWorld && InstanceSkillsPoe2.ReadUseSkill(message, out _) is { TargetId: null } ground &&
            _player.Skills?.FirstOrDefault(s => s.Id == ground.SkillId) is { } groundSkill && AttackPoe2.Of(groundSkill) is { } groundAttack)
        {
            if (AttackRefused(ground.SkillId) || !SpendMana(ground.SkillId, out var spentOnGround)) return [];
            _held = new(ground.SkillId, ground.Flags, null, (ground.X, ground.Y));
            return [UseAtGround(ground.SkillId, ground.Flags, groundAttack, (ground.X, ground.Y), now), .. spentOnGround];
        }
        // The re-aims of an action in progress (C→S 0x1a8, sent when the aim changes) steer the hold and the approach to
        // the ground; they get no answer. A skill with a behaviour takes its own (InstanceSessionPoe2.HeldSkills.cs).
        if (InWorld && InstanceSkillsPoe2.ReadAim(message) is { } aim) return ReAimHeld(aim.SkillId, (aim.X, aim.Y), now);
        // Anything else gets no answer.
        return [];
    }

    /// <summary>C→S 0x1ac: the button of a held skill let go.</summary>
    public const ushort ReleaseId = 0x1ac;

    // A held use: the client sends one 0x1a5 for it, re-aims (0x1a8) when the aim changes and 0x1ac when the button is let
    // go, and in lockstep waits for the server to swing again: a held attack swung once (live 2026-11-29). So the server
    // starts the next swing when one ends (HeldTick), at the monster while it lives, else at the latest aim.
    private sealed record HeldUse(uint SkillId, ushort Flags, uint? Target, (int X, int Y) Aim);

    private HeldUse? _held;

    // A use on an object (a monster, or anything else the client clicked with an attack): the echo, and the attack's
    // approach and hit on a live monster.
    private byte[] UseOnObject(GrantedSkillPoe2 skill, ushort flags, uint target, (int X, int Y) cell, double now)
    {
        // An attack on an object waits for the server, as in PoE1: start it from where the player is; the action walks
        // into range itself.
        CancelAttack(now);
        var (x, y) = Walk.Cell(now);
        // A gem's attack lands as its data says (InstanceSessionPoe2.Attacks.cs); any other attack hits the monster once.
        if (MonsterIndex(target) is int monster && AttackPoe2.Of(skill) is { } attack && !BeginSkillAttack(skill.Id, attack, monster, (0, 0), now))
            BeginAttack(monster, attack, now, skill.Id);
        return InstanceSkillsPoe2.ActionStarted(PlayerId, x, y, cell.X, cell.Y, skill.Id, flags, target);
    }

    // The next swing of a held use, once the last one has ended.
    private IEnumerable<byte[]> HeldTick(double now)
    {
        // A stunned or frozen player starts nothing; the hold waits and goes on when it ends (InstanceSessionPoe2.Stun.cs).
        // Nor during a dodge roll: the next action of the hold starts when the roll ends (InstanceSessionPoe2.Dodge.cs).
        if (_held is not { } held || now < _attackFreeAt || PlayerStunBlocks(now) || RollKeepsMove(now)) yield break;
        now = HeldStartTime(now);   // from the last action's end, to keep the rate (wave 84)
        if (_playerLife > 0 && HeldRegistered(held, now) is { } next)
        {
            foreach (var m in next) yield return m;
            yield break;
        }
        if (_playerLife <= 0 || _player.Skills?.FirstOrDefault(s => s.Id == held.SkillId) is not { } skill ||
            AttackPoe2.Of(skill) is not { } attack) { _held = null; yield break; }
        // Each swing of a held gem attack costs its mana; without it the hold ends. A hand that no longer takes it too.
        if (AttackRefused(held.SkillId) || !SpendMana(held.SkillId, out var paid)) { _held = null; yield break; }
        foreach (var m in paid) yield return m;
        if (held.Target is uint target)
        {
            if (MonsterIndex(target) is not int monster)
            {
                // Dead: the client still holds the button (a held Chaos Bolt in a pack stopped there, live 2026-11-29), so
                // the hold goes on at the ground where the monster fell, steered by the re-aims from now on.
                long i = (long)target - MonsterId(0);
                var player = Walk.Cell(now);
                (int X, int Y) fell = i >= 0 && i < _monsters.Count ? MonsterCell((int)i, now) : (player.X + held.Aim.X, player.Y + held.Aim.Y);
                _held = held with { Target = null, Aim = (fell.X - player.X, fell.Y - player.Y) };
                yield return UseAtGround(held.SkillId, held.Flags, attack, _held.Aim, now);
                yield break;
            }
            yield return UseOnObject(skill, held.Flags, target, MonsterCell(monster, now), now);
        }
        else yield return UseAtGround(held.SkillId, held.Flags, attack, held.Aim, now);
    }

    // A use at the ground from the player's cell towards aim (relative): the swing's hits, and the echo.
    private byte[] UseAtGround(uint skillId, ushort flags, AttackPoe2 attack, (int X, int Y) aim, double now)
    {
        CancelAttack(now);
        var (x, y) = Walk.Cell(now);
        // A gem's attack lands as its data says (InstanceSessionPoe2.Attacks.cs).
        if (BeginSkillAttack(skillId, attack, null, aim, now)) { }
        // A projectile (a wand's Chaos Bolt) hits the first monster on its way, else the monsters in the area.
        else if (!attack.Projectile && GemCombat(skillId) is not null)
            BeginAreaAttack(skillId, attack, (x, y), aim, now);
        else if (!attack.Projectile)
        {
            // A basic attack out of reach of the aimed cell: the client walks there first (live 2026-11-29: a held
            // punch at the ground took the player 50 cells while the server's cell stayed put); the swing starts on
            // arrival. A gem's skill (Rolling Slam) keeps its own reach and roll (wave 30).
            var (stop, arrive) = Approach((x, y), (x + aim.X, y + aim.Y), attack, now);
            BeginAreaAttack(skillId, attack, stop, (x + aim.X - stop.X, y + aim.Y - stop.Y), arrive);
        }
        else
        {
            // A bolt at the ground: what it strikes is decided when it leaves, along its flight (ReleaseBolts). Chosen at
            // the click, a monster that walked into its way during the cast was flown through (live 2026-11-29).
            double swing = Math.Max(now, _attackFreeAt), seconds = attack.AttackMs / 1000.0;
            _groundBolts.Add(new(attack, aim, swing + PlayerContact(PlayerEffectId(skillId), skillId, seconds, SpellReleasePoint)));
            _attackFreeAt = swing + seconds;
            NoteActionTiming(skillId, swing, seconds);
        }
        return InstanceSkillsPoe2.ActionStarted(PlayerId, x, y, x + aim.X, y + aim.Y, skillId, flags);
    }

    // The client walking the player into reach of a cell it attacks at the ground: from From (at Start) to Stop (at
    // Arrive). The walk estimate follows it every frame; a move from the client ends it.
    private sealed record GroundApproach((int X, int Y) From, (int X, int Y) Stop, double Start, double Arrive);

    private GroundApproach? _approach;

    // Starts the approach from `from` to the reach of `target`, and returns where and when it ends.
    private ((int X, int Y) Stop, double Arrive) Approach((int X, int Y) from, (int X, int Y) target, AttackPoe2 attack, double now)
    {
        double dx = target.X - from.X, dy = target.Y - from.Y, distance = Math.Sqrt(dx * dx + dy * dy);
        double walk = Math.Max(0, distance - (attack.Range / UnitsPerCell + ReachSlack));
        var stop = walk <= 0 ? from : ((int)Math.Round(from.X + dx * walk / distance), (int)Math.Round(from.Y + dy * walk / distance));
        double arrive = now + walk / _walkSpeed;
        _approach = walk <= 0 ? null : new(from, stop, now, arrive);
        return (stop, arrive);
    }

    private (int X, int Y) ApproachCell(double now)
    {
        if (_approach is not { } a) return Walk.Cell(now);
        double t = a.Arrive <= a.Start ? 1 : Math.Clamp((now - a.Start) / (a.Arrive - a.Start), 0, 1);
        return ((int)Math.Round(a.From.X + (a.Stop.X - a.From.X) * t), (int)Math.Round(a.From.Y + (a.Stop.Y - a.From.Y) * t));
    }

    // Moves the walk estimate along the approach; ends it on arrival.
    private void ApproachTick(double now)
    {
        if (_approach is not { } a) return;
        var (x, y) = ApproachCell(now);
        Walk.Place(x, y, now);
        if (now >= a.Arrive) _approach = null;
    }

    /// <summary>The share of the attack time at which a melee hit lands (its contact point).</summary>
    public const double ContactPoint = 0.5;

    /// <summary>How fast a weapon's spell projectile flies, in cells per second, and how near its line a monster must be to
    /// be struck (cells, for the estimates' error and the bodies). Chaos Bolt's projectile
    /// (Projectiles "Metadata/Projectiles/WandProjectileChaosbolt") flies 3800 units/s, about 350 cells/s; 80 landed its
    /// hits a quarter second after the bolt (live 2026-11-29).</summary>
    public const double ProjectileCellsPerSecond = 3800 / UnitsPerCell, ProjectileWidth = 4;   // 3 still let bolts pass through (live 2026-11-29)

    /// <summary>The share of the cast at which a spell's projectile leaves: Chaos Bolt's timeline
    /// (Metadata/Characters/Timelines/spell_projectile/chaos_bolt.atl) has "contact" at 0.5 s of its 0.75 s clip.</summary>
    public const double SpellReleasePoint = 0.5 / 0.75;

    // The attack in progress on a monster: the player walks from From (at Start) to Stop (at Arrive), and the hit lands
    // at Hit. A projectile leaves at Released: from then a move no longer takes the hit back.
    private sealed record PendingAttack(int Monster, AttackPoe2 Attack, (int X, int Y) From, (int X, int Y) Stop,
        double Start, double Arrive, double Hit, double Released, uint SkillId = 0, CombatMeasurementPoe2.Link? Trace = null);

    private PendingAttack? _attack;
    private double _attackFreeAt;

    // Projectiles already on their way when the next use started (a held Chaos Bolt casts again before the last bolt
    // lands): they still hit.
    private readonly List<PendingAttack> _flying = [];

    // Bolts cast at the ground, not yet released: the aim (relative to the player) and when they leave the wand.
    private sealed record GroundBolt(AttackPoe2 Attack, (int X, int Y) Aim, double Release);

    private readonly List<GroundBolt> _groundBolts = [];

    /// <summary>The step (cells) at which a bolt's flight is checked against the monsters.</summary>
    public const double FlightStep = 0.5;

    // The earlier touch: a monster within ProjectileWidth of the point (ProjectileGeometry off).
    private static bool WithinProjectileWidth((double X, double Y) m, double bx, double by) =>
        (m.X - bx) * (m.X - bx) + (m.Y - by) * (m.Y - by) <= ProjectileWidth * ProjectileWidth;

    // The bolts that have left by now: each flies from where the player stood at its release towards its aim, and
    // strikes the first live monster it passes within ProjectileWidth, where that monster is when the bolt gets there.
    private void ReleaseBolts(double now)
    {
        for (int b = 0; b < _groundBolts.Count; b++)
        {
            var bolt = _groundBolts[b];
            if (now < bolt.Release) continue;
            _groundBolts.RemoveAt(b--);
            var from = Walk.Cell(bolt.Release);
            double length = Math.Sqrt((double)bolt.Aim.X * bolt.Aim.X + (double)bolt.Aim.Y * bolt.Aim.Y);
            if (length == 0) continue;
            double ux = bolt.Aim.X / length, uy = bolt.Aim.Y / length;
            for (double along = 0; along <= bolt.Attack.Range; along += FlightStep)
            {
                double t = bolt.Release + along / ProjectileCellsPerSecond, bx = from.X + ux * along, by = from.Y + uy * along;
                int? struck = null;
                for (int i = 0; i < _monsters.Count && struck is null; i++)
                {
                    if (_monsterLife[i] <= 0) continue;
                    if (ProjectileGeometry ? ProjectileTouches(i, ((int)Math.Round(bx), (int)Math.Round(by)), Poe2Spells.BaseProjectileCollisionRadius, t)
                        : WithinProjectileWidth(MonsterPosition(i, t), bx, by)) struck = i;
                }
                if (struck is not int hit) continue;
                Provoke(hit);
                _flying.Add(new(hit, bolt.Attack, from, from, bolt.Release, bolt.Release, t, bolt.Release));
                break;
            }
        }
    }

    /// <summary>The current life of the area's i-th monster (0 once dead).</summary>
    public int MonsterLife(int i) => _monsterLife[i];

    private int? MonsterIndex(uint objectId)
    {
        long i = (long)objectId - MonsterId(0);
        return i >= 0 && i < _monsters.Count && _monsterLife[i] > 0 ? (int)i : null;
    }

    // The player walks into reach of the monster (the client's action does it), then swings; a swing starts once the
    // previous one has ended.
    private void BeginAttack(int monster, AttackPoe2 attack, double now, uint skillId = 0)
    {
        Provoke(monster);
        var from = Walk.Cell(now);
        var m = MonsterCell(monster, now);
        double dx = m.X - from.X, dy = m.Y - from.Y, distance = Math.Sqrt(dx * dx + dy * dy);
        // A melee reach is in world units (Punch 8, under a cell): the client walks up to the monster's body. A
        // projectile is cast from where the player stands: the client does not walk (live 2026-11-29, a Chaos Bolt at a
        // far monster put the server's player 60 cells short of it, and the next action moved the client there, into
        // a pile of logs).
        // A melee one walks until the client's range test holds (InstanceSessionPoe2.PlayerAttackTime.cs).
        var combat = GemCombat(skillId);
        double reach = attack.Projectile ? double.PositiveInfinity : PlayerMeleeReach(skillId, attack, combat, monster);
        var (stop, arrive, _) = WalkUp(from, m, reach, now);
        double swing = Math.Max(arrive, _attackFreeAt);
        // The time the client asks the animation for: a melee attack's by its hand and speed (PlayerAttackClock); a
        // weapon's spell (the wand's Chaos Bolt) its cast time, with the supports' speed.
        var clock = attack.Projectile && !attack.Ranged ? null : PlayerAttackClock(skillId, attack, combat);
        double seconds = clock?.Seconds ?? attack.AttackMs * (combat?.ActionTimeMultiplier ?? 1) / 1000.0;
        // The contact of the clip the client plays (InstanceSessionPoe2.PlayerClock.cs), else the earlier share.
        double released = swing + PlayerContact(PlayerEffectId(skillId), skillId, seconds, attack.Projectile ? SpellReleasePoint : ContactPoint,
            clock?.ByHand);
        // A projectile then flies to the monster.
        double flight = attack.Projectile ? Math.Max(0, Math.Min(distance, attack.Range)) / ProjectileCellsPerSecond : 0;
        _attack = new(monster, attack, from, stop, now, arrive, released + flight, released, skillId,
            measure?.Emit("attack", now, PlayerId, MonsterId(monster), new { swing, release_due = released, impact_due = released + flight,
                weapon = MainHand?.Id, attack.MinimumDamage, attack.MaximumDamage }, skillId, action: true));
        _attackFreeAt = swing + seconds;
        NoteActionTiming(skillId, swing, seconds);
    }

    // Drops the attack in progress, the walk estimate where the approach has brought the player by now.
    private void CancelAttack(double now, bool dropCasts = true)
    {
        if (_startsNow) InterruptPlayerAction(now);   // a use the action queue let through (.ActionQueue.cs)
        CancelSkillHits(now, dropCasts);
        ReleaseBolts(now);
        // Not left yet: a new use drops the cast (the client does too); a walk does not (a spell cast while moving).
        if (dropCasts) { _groundBolts.Clear(); CancelScheduled(now); }
        if (_attack is not { } a || now >= a.Hit) return;
        if (a.Attack.Projectile && now >= a.Released)
        {
            _flying.Add(a);
            _attack = null;
            return;
        }
        double t = a.Arrive <= a.Start ? 1 : Math.Clamp((now - a.Start) / (a.Arrive - a.Start), 0, 1);
        if (a.Stop != a.From)
            Walk.Place((int)Math.Round(a.From.X + (a.Stop.X - a.From.X) * t), (int)Math.Round(a.From.Y + (a.Stop.Y - a.From.Y) * t), now);
        _attack = null;
        _attackFreeAt = Math.Min(_attackFreeAt, now);
    }

    // The hit of the attack in progress once it lands: a damage roll off the monster's life (S→C 0x1cf; at 0 the client
    // runs the monster's death).
    private IEnumerable<byte[]> AttackTick(double now)
    {
        ReleaseBolts(now);
        for (int i = 0; i < _flying.Count; i++)
        {
            if (now < _flying[i].Hit) continue;
            var bolt = _flying[i];
            _flying.RemoveAt(i--);
            foreach (var m in Land(bolt, now)) yield return m;
        }
        if (_attack is not { } a || now < a.Hit) yield break;
        _attack = null;
        if (a.Stop != a.From) Walk.Place(a.Stop.X, a.Stop.Y, now);
        foreach (var m in Land(a, now)) yield return m;
    }

    // The hit: the action hit (0x1cd: the hit's effects on the client) then the damage. A melee swing is still the
    // player's current action and goes with its sequence; a bolt belongs to the cast's detached clone, which owns the
    // client's projectile and outlives the cast (InstanceSkillsPoe2.ProjectileHit).
    private IEnumerable<byte[]> Land(PendingAttack a, double now)
    {
        if (_monsterLife[a.Monster] <= 0) yield break;
        var from = Walk.Cell(now);
        var to = MonsterCell(a.Monster, now);
        byte angle = InstanceSkillsPoe2.HitAngle(to.X - from.X, to.Y - from.Y);
        int damage = _random.Next(a.Attack.MinimumDamage, a.Attack.MaximumDamage + 1);
        // Wave 104 (Game_POE2_COMBAT_RULES): an attack (not a spell's bolt) may miss, crit, and meets the monster's armour.
        bool attack = !a.Attack.Projectile || a.Attack.Ranged;
        using var ancestry = measure?.Enter(a.Trace);
        using var hit = measure?.Enter(measure.Emit("hit", now, PlayerId, MonsterId(a.Monster),
            new { rolled = damage, minimum = a.Attack.MinimumDamage, maximum = a.Attack.MaximumDamage, weapon = MainHand?.Id }, a.SkillId));
        if (CombatRules && attack && !PlayerAttackRoll(a.Monster, a.SkillId, from, now, ref damage)) yield break;
        ushort shotFlags = a.Attack.Ranged ? InstanceSkillsPoe2.MeleeHitFlags : InstanceSkillsPoe2.SpellChaosHitFlags;
        yield return TrackHit(a.Attack.Projectile
            ? ProjectileHitAction
                ? PlayerProjectileHit(a.SkillId, MonsterId(a.Monster), shotFlags, angle, now)
                : InstanceSkillsPoe2.ActionHit(PlayerId, MonsterId(a.Monster), shotFlags, angle, sequence: null)
            : InstanceSkillsPoe2.ActionHit(PlayerId, MonsterId(a.Monster), InstanceSkillsPoe2.MeleeHitFlags, angle), a.Monster, now);
        foreach (var m in DamageMonsterWith(a.SkillId, a.Monster, damage, now)) yield return m;
    }

    // A hit of `damage` on the i-th monster: its new life (0x1cf) and, at 0, its death's experience, drop and flask charges;
    // alive, the stun it builds up at the hit's stun multiplier (InstanceSessionPoe2.Attacks.cs).
    private IEnumerable<byte[]> DamageMonster(int i, int damage, double now, int stun = 0)
    {
        // A shocked monster takes more (InstanceSessionPoe2.SpellAilments.cs).
        int before = _monsterLife[i], input = damage;
        damage = (int)Math.Round(damage * MonsterShockFactor(i, now), MidpointRounding.AwayFromZero);
        int afterShock = damage;
        // Its curses and a warcry's empowerment (InstanceSessionPoe2.Buffs.cs); a kill's overkill feeds Herald of Ash.
        damage = AdjustHit(i, damage, now);
        // A boss untargetable, or held at its next phase's threshold (InstanceSessionPoe2.Bosses.cs, wave 75).
        int afterModifiers = damage;
        damage = BossAdjustDamage(i, damage, now);
        int overkill = damage - _monsterLife[i];
        _monsterLife[i] = Math.Max(0, _monsterLife[i] - damage);
        measure?.Emit("pool", now, _hitBy?.Id, MonsterId(i), new { pool = "life", cause = "damage", before, after = _monsterLife[i],
            maximum = _monsters[i].Object.Life, input, afterShock, afterModifiers, afterBoss = damage, owner = _hitBy is null ? (uint?)null : PlayerId,
            elements_used_by_adjust_hit = (_hitSourceSet ? _hitElements : _playerHitElements).ToString() });
        if (_monsterLife[i] == 0 && overkill < damage) OnMonsterKilled(i, overkill, now);
        // At 0 the client stops refreshing the mini life bar (as PoE1): hide it.
        if (_monsterLife[i] == 0)
            yield return InstanceCombatPoe2.StatsUpdate(MonsterId(i), [(InstanceCombatPoe2.HideMiniLifeBar, 1)]);
        yield return InstanceCombatPoe2.LifeUpdate(MonsterId(i), _monsterLife[i]);
        // Alive: the stun it builds up (InstanceSessionPoe2.Stun.cs), after its life.
        foreach (var m in StunMonster(i, damage, stun, now)) yield return m;
        if (_monsterLife[i] == 0)
            foreach (var m in GainExperience(i).Concat(DropLoot(i, now)).Concat(KillRewards(i, now)).Concat(MapObjectiveKill(i))) yield return m;   // wave 95, 105
        foreach (var m in BossAfterDamage(i, now)) yield return m;
        foreach (var m in KitAfterDamage(i, now)) yield return m;   // wave 96: on-death skills
    }

    // Skill bar: slot → skill id, as the client set it (C→S 0x5c), saved with the character: each change of area is a
    // new session.
    private readonly Dictionary<byte, uint> _slots = [];
    private readonly Action<IReadOnlyList<int>>? _onSkillSlots;

    /// <summary>The slots holding each skill, as the skill list's mask.</summary>
    private ulong SlotMask(uint skillId) =>
        _slots.Where(s => s.Value == skillId).Aggregate(0UL, (mask, s) => mask | 1UL << s.Key);

    private IReadOnlyList<byte[]> BindSlot(byte slot, uint skillId)
    {
        if (slot >= InstanceProtocolPoe2.SkillBarSlots) return [];
        var changed = new List<uint>();
        if (_slots.TryGetValue(slot, out uint old)) { _slots.Remove(slot); changed.Add(old); }
        if (skillId != 0 && SkillIds.Contains(skillId)) { _slots[slot] = skillId; changed.Add(skillId); }
        if (changed.Count > 0) _onSkillSlots?.Invoke([.. _slots.Select(s => (int)((uint)s.Key << 24 | s.Value)).Order()]);
        return changed.Count == 0 ? [] : [SkillListUpdate(changed)];
    }

    // The ids the client's skill list (S→C 0x66) holds: the last full list's, and the ids added since. On build 26744644
    // the local player's 0x66 case (0x142116218) sends a merge (merge byte != 0) to 0x142148430, which binary-searches
    // each entry by id in the list at +0x140 and only overwrites the one it finds: an id the list lacks is copied to the
    // vector's end without growing it, so it is lost. A full list (merge 0) goes to 0x142148000, which clears the list and
    // inserts every entry in id order; both then refresh the skill bar (0x1421246e0). A skill learned in the session
    // (a gem cut, a weapon's skill) therefore needs a full list: with a merge it stayed out of the skill bar and the
    // picker until the next area's full list (live 2026-11-30: Rolling Slam cut at 19:17:23, bound only after the change
    // of area at 19:19:12).
    private readonly HashSet<uint> _skillListIds = [];

    /// <summary>The skill list's entries for <paramref name="changed"/> skills with their slot masks: a merge when the
    /// client's list has them all, else the full list with them added (the ones it had stay, as a merge leaves them).</summary>
    private byte[] SkillListUpdate(IEnumerable<uint> changed)
    {
        var ids = changed.Distinct().ToList();
        return ids.All(_skillListIds.Contains)
            ? InstanceProtocolPoe2.SkillList([.. ids.Select(id => (id, SlotMask(id)))], merge: true)
            : FullSkillList(_skillListIds.Union(ids));
    }

    /// <summary>The full skill list (0x66, merge 0) of <paramref name="ids"/>, which the client's list then holds.</summary>
    private byte[] FullSkillList(IEnumerable<uint> ids)
    {
        var list = ids.Distinct().Order().ToList();
        _skillListIds.Clear();
        _skillListIds.UnionWith(list);
        return InstanceProtocolPoe2.SkillList([.. list.Select(id => (id, SlotMask(id)))]);
    }

    private IEnumerable<uint> SkillIds => (_player.Skills ?? []).Select(s => s.Id);

    /// <summary>The server's per-frame work at <paramref name="now"/>: the hit of an attack when it lands (0x1cf, and the
    /// kill's experience 0x2f9 and drop 0x2f7), the monsters' chases, attacks and hits (0x1c8, 0x1cf on the player), and the change area (0x2f1) when the walk reaches
    /// an exit. Empty otherwise, and after the player has left.</summary>
    public IReadOnlyList<byte[]> Tick(double now)
    {
        lock (_lock)
        {
            observationTime = now;
            if (!InWorld || LeavingTo is not null) return [];
            RollTick(now);
            ApproachTick(now);
            var sent = AsPlayer(() => QueueTick(now));   // a use that waited for the action in progress (.ActionQueue.cs)
            sent.AddRange(AsPlayer(() => HeldTick(now)));
            sent.AddRange(ManaTick(now));
            sent.AddRange(CombatRulesTick(now));   // wave 104: life regeneration, leech (Game_POE2_COMBAT_RULES)
            sent.AddRange(MinionTick(now));
            sent.AddRange(PetTick(now));   // wave 94: the worn pets follow the player
            sent.AddRange(SkillKindsTick(now));
            sent.AddRange(EnergyShieldTick(now));
            sent.AddRange(AsPlayer(() => AttackTick(now)));
            sent.AddRange(ScheduledTick(now));
            sent.AddRange(AsPlayer(() => AreaHitTick(now)));
            sent.AddRange(AsPlayer(() => SkillAttackTick(now)));
            sent.AddRange(PickupTick(now));
            sent.AddRange(GroundTidyTick(now));   // gold near the player, old equipment away
            sent.AddRange(TalkTick(now));
            sent.AddRange(WaypointTick(now));
            sent.AddRange(CheckpointTick(now));
            sent.AddRange(ChestTick(now));
            sent.AddRange(TownPortalTick(now));   // the town portal: its cast, lists and the walk to it
            sent.AddRange(QuestTriggerTick(now));   // wave 102
            sent.AddRange(SummonTick(now));         // a summoned ally out of its portal
            sent.AddRange(BarkTick(now));   // the server's NPC barks (S→C 0x1f2)
            sent.AddRange(MerchantSalesTick());   // wave 109: the local buyer's offline sales
            sent.AddRange(ViewerTick(now));   // the stream viewers' monsters (Game_POE2_VIEWERS=1)
            sent.AddRange(MonsterTick(now));
            sent.AddRange(StunTick(now));
        sent.AddRange(MonsterModsTick(now));
            sent.AddRange(FlaskTick(now));
            sent.AddRange(SprintTick(now));
            if (ExitTick(now) is { } change) sent.Add(change);
            NotePlayerActions(sent, now);
            if (measure is not null) MeasurePackets(sent, now);
            return sent;
        }
    }

    // Where each exit is taken: its own cell, or, when that cell is not walkable (a cave mouth set into a cliff, such as
    // Clearfell's way into the Mud Burrow at (655, 1406), 10 cells from the nearest walkable one, live 2026-11-29: the
    // player could never come within ExitReach), the walkable cell nearest to it (up to MaxExitTriggerShift cells away).
    private (int X, int Y)[]? _exitTriggers;

    public const int MaxExitTriggerShift = 30;

    private (int X, int Y) ExitTrigger(AreaTransitionObjectPoe2 exit)
    {
        if (_walkable is not { } walkable || walkable(exit.GridX, exit.GridY)) return (exit.GridX, exit.GridY);
        for (int r = 1; r <= MaxExitTriggerShift; r++)
        {
            (int X, int Y)? best = null;
            double bestDistance = double.MaxValue;
            for (int dy = -r; dy <= r; dy++)
                for (int dx = -r; dx <= r; dx++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r || !walkable(exit.GridX + dx, exit.GridY + dy)) continue;
                    double d = dx * dx + dy * dy;
                    if (d < bestDistance) (best, bestDistance) = ((exit.GridX + dx, exit.GridY + dy), d);
                }
            if (best is { } found) return found;
        }
        return (exit.GridX, exit.GridY);
    }

    private byte[]? ExitTick(double now)
    {
        if (_exits.Count == 0) return null;
        var (x, y) = Walk.Cell(now);
        _exitTriggers ??= [.. _exits.Select(ExitTrigger)];
        var near = _exits.Where((e, i) => Math.Abs(_exitTriggers[i].X - x) <= ExitReach && Math.Abs(_exitTriggers[i].Y - y) <= ExitReach).FirstOrDefault();
        if (near is null) { _awayFromExits = true; return null; }
        if (!_awayFromExits) return null;
        if (near.InAreaTarget is { } inArea) return TakeInAreaTransition(inArea, now);   // wave 86: stairs within the area
        (LeavingBy, LeavingTo) = (near, near.DestinationHash16);
        return InstanceProtocolPoe2.ChangeArea(near.DestinationHash16);
    }

    /// <summary>The local player (0x24), the player object (0x2f7), its inventories (0xdf), the starting weapon in
    /// them and the socketed gems (0xde), enter area (0x23) and the
    /// frame length (0x2f5), in the order the client accepted live, and the skills the skill bar offers (0x66); then the
    /// passive tree (0x3a) and gold (0x2db), the area's exits, its monsters after their types (0x21), its NPCs and other
    /// server objects, and the character's quest flags (0x2f9) and waypoints (0x5a).</summary>
    public IReadOnlyList<byte[]> EnterWorld() =>
    [
        InstanceProtocolPoe2.SetLocalPlayer(PlayerId),
        InstanceProtocolPoe2.CreateObject(PlayerId, InstanceEntities.ObjectTypeHash(_objectType), PlayerBlob()),
        [.. InstanceInventoriesPoe2.PlayerDefaults.SelectMany(slot =>
            InstanceInventoriesPoe2.AddInventory(InstanceInventoriesPoe2.InventoryId(slot.Row), slot)), .. StashInventories().SelectMany(m => m)],
        .. EquipmentMessages(),
        .. ItemMessages(),
        .. FlaskMessages(),
        .. GemMessages(),
        .. StashMessages(),
        InstanceProtocolPoe2.EnterArea(StashTabs(), TradeStashTabs(), PlayerId),
        InstanceProtocolPoe2.FrameLength(FrameMs),
        FullSkillList(SkillIds),
        // With a weapon in hand, the Actor's weapon records again (0x324): the client resets them after the creation
        // blob, which greys the weapon's own attack (wave 28). The off hand's too (wave 39).
        .. EnterWeaponRecords(),
        PassivesMessage(),
        GoldMessage(),
        .. _exits.Select((exit, i) => InstanceProtocolPoe2.CreateObject(ExitId(i),
            InstanceEntities.ObjectTypeHash(AreaTransitionObjectPoe2.MetadataPath), exit.Blob())),
        .. MonsterMessages(),
        // A summoned ally (AppearFlag) only once the character has summoned it; its id stays reserved.
        .. _objects.Select((o, i) => (o, i)).Where(p => p.o.Present(_questFlags)).Select(p => InstanceProtocolPoe2.CreateObject(
            ServerObjectId(p.i), InstanceEntities.ObjectTypeHash(p.o.CreationPath), p.o.Blob())),
        // The fallen Hooded One and his controller linked (S→C 0x304; InstanceSessionPoe2.ObjectLinks.cs).
        .. ObjectLinkMessages(),
        .. ChestMessages(),
        .. QuestMessages(),
        .. CheckpointMessages(),
        .. CosmeticMessages(),
        .. GuildEnterMessages(),
    ];

    private IEnumerable<byte[]> MonsterMessages()
    {
        var minions = MinionTypes();
        // The monster-shaped NPCs' types (Lachlann, Delwyn: ServerObjectPoe2.Monster), created after the monsters.
        var npcMonsters = _objects.Select(o => o.Monster).OfType<NpcMonsterPoe2>().Select(m => (m.Row, m.Level)).ToList();
        if (_monsters.Count == 0 && minions.Count == 0 && npcMonsters.Count == 0) yield break;
        // The minion's types too (one per level the socketed gems raise it at): a type registered later is not known to
        // work, so they go with the area's.
        yield return InstanceProtocolPoe2.MonsterTypes([.. _monsters.Select(m => (m.Row, m.Level))
            .Concat(minions.Select(m => (m.Row, m.Level))).Concat(npcMonsters).Distinct()]);
        for (int i = 0; i < _monsters.Count; i++)
        {
            // A boss's add or second stage kept back (wave 75): its type is registered above, the object comes when woken.
            if (_dormant[i]) continue;
            yield return InstanceProtocolPoe2.CreateObject(MonsterId(i), InstanceEntities.ObjectTypeHash(_monsters[i].TypePath),
                CurrentObject(i).Blob());
            // The Actor's hands: left as the blob's empty records, no skill passes the client's weapon check, and the
            // client builds no action for the monster's swings (0x141e97870 refuses an unusable skill; live 2026-11-29).
            if (_monsters[i].Object.Skills is { Count: > 0 })
                yield return InstanceSkillsPoe2.WeaponRecords(MonsterId(i), InstanceSkillsPoe2.UnarmedType);
            foreach (var m in MonsterModCreated(i)) yield return m;     // the rarity's glow (wave 98)
        }
    }

    /// <summary>The entity id of the area's i-th exit.</summary>
    public uint ExitId(int i) => PlayerId + 1 + (uint)i;

    /// <summary>The entity id of the area's i-th monster, after the exits.</summary>
    public uint MonsterId(int i) => ExitId(_exits.Count) + (uint)i;

    /// <summary>The entity id of the area's i-th server object (NPC, waypoint, ...), after the monsters.</summary>
    public uint ServerObjectId(int i) => MonsterId(_monsters.Count) + (uint)i;

    /// <summary>The area's i-th server object as the client has it (its states for the character's flags).</summary>
    public ServerObjectPoe2 ServerObject(int i) { lock (_lock) return _objects[i]; }

    /// <summary>Whether <see cref="Split"/> knows the length of messages with this id.</summary>
    public static bool CanFrame(ushort id) =>
        FixedLengths.ContainsKey(id) || id == InstanceMovementPoe2.DirectionMoveId || id == InstanceSkillsPoe2.UseSkillId
        || id == InstanceNpcsPoe2.BuyId || id == InstanceStashPoe2.QuickDepositAffinityId
        || id == InstanceShopPoe2.PurchaseId || id == InstanceShopPoe2.ChatId || id == InstanceStashTabsPoe2.RenameTabId
        || InstanceGuildPoe2.IsFramed(id) || Poe2ClientMessages.CanFrame(id);

    /// <summary>
    /// Splits decrypted client bytes into messages: the fixed-length ids above and 0x63. Stops at the first other id
    /// or at a message cut off at the end; <paramref name="rest"/> is where it stopped (the length when all was split).
    /// </summary>
    public static IReadOnlyList<byte[]> Split(ReadOnlySpan<byte> wire, out int rest, Poe2WireIds? ids = null)
    {
        var messages = new List<byte[]>();
        // With the client's own numbering (ids), each message's id is put back to the code's before it is measured
        // and returned; an id the code has no number for stops the split like any id without a length.
        Span<byte> data = wire.ToArray();
        int at = 0;
        while (data.Length - at >= 2)
        {
            var tail = data[at..];
            ushort id = BinaryPrimitives.ReadUInt16BigEndian(tail);
            if (ids is not null)
            {
                if (!ids.TryFromWire(id, out id)) break;
                BinaryPrimitives.WriteUInt16BigEndian(tail, id);
            }
            int length;
            if (FixedLengths.TryGetValue(id, out int fixedLength)) length = fixedLength <= tail.Length ? fixedLength : 0;
            else if (id == InstanceMovementPoe2.DirectionMoveId) InstanceMovementPoe2.ReadDirectionMove(tail, out length);
            else if (id == InstanceSkillsPoe2.UseSkillId) InstanceSkillsPoe2.ReadUseSkill(tail, out length);
            else if (id == InstanceNpcsPoe2.BuyId) length = InstanceNpcsPoe2.BuyLength(tail) ?? 0;
            else if (id == InstanceStashPoe2.QuickDepositAffinityId)
                length = InstanceStashPoe2.QuickDepositAffinityLength(tail) is int n && n <= tail.Length ? n : 0;
            // Both carry wide strings (a purchase's item id, a chat line): measured by reading them (wave 56).
            else if (id == InstanceShopPoe2.PurchaseId) length = InstanceShopPoe2.PurchaseLength(tail) ?? 0;
            else if (id == InstanceShopPoe2.ChatId) length = InstanceShopPoe2.ChatLength(tail) ?? 0;
            else if (InstanceGuildPoe2.IsFramed(id)) length = InstanceGuildPoe2.Length(tail) ?? 0;   // wave 60
            else if (id == InstanceStashTabsPoe2.RenameTabId) length = InstanceStashTabsPoe2.RenameTabLength(tail) ?? 0;
            else if (id == InstanceAsyncTradePoe2.SetPriceId) length = InstanceAsyncTradePoe2.SetPriceLength(tail) ?? 0;   // wave 109
            else if (id == InstanceAsyncTradePoe2.PriceAndMoveId) length = InstanceAsyncTradePoe2.PriceAndMoveLength(tail) ?? 0;
            // The messages wave 87 decoded (Poe2ClientMessages): framed so the split goes on past them.
            else if (Poe2ClientMessages.Length(tail) is int known) length = known <= tail.Length ? known : 0;
            else length = 0;
            if (length == 0) break;
            messages.Add(tail[..length].ToArray());
            at += length;
        }
        rest = at;
        return messages;
    }
}
