using GameServer.Core.Accounts;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;

namespace GameServer.Core.Tests;

/// <summary>PoE2 monster drops on the ground (PORTING-POE2.md, wave 25).</summary>
public class LootPoe2Tests
{
    static readonly byte[] AreaGenerated = Convert.FromHexString("009A003533F5D53A64F181");
    static readonly IReadOnlyList<GrantedSkillPoe2> WarriorSkills = Poe2StartingSkills.For(Poe2Classes.Of(CharacterClass.Warrior));
    static readonly byte[] PunchZombie = Convert.FromHexString("01A500000001020400FF08000010010000" + "00D2" + "000000C8");
    static readonly Poe2Items.ItemType Wisdom = new("Metadata/Items/Currency/CurrencyIdentification", 2, "Scroll of Wisdom",
        1351093167, 1, 1, 1, 2083, ["Base", "Usable", "Stack"], 40);

    static readonly Poe2Items.ItemType GoldCoin = new(Poe2Items.GoldCoin, 1943, "Gold", 3718305531, 1, 1, 1, 51072,
        ["Base", "Usable", "Stack"], 10000);

    // The zombie's kill with gold piles on the table too (wave 29).
    static InstanceSessionPoe2 InWorldWithGold(int seed, List<(uint Experience, uint Gold)> progress)
    {
        var zombie = new Poe2Monster("Metadata/Monsters/Zombies/CourtGuardZombieUnarmed", 1736, 2,
            new MonsterObjectPoe2(210, 200, 1, MonsterObjectPoe2.BaseComponents));
        var session = new InstanceSessionPoe2(new PlayerObjectPoe2(GridX: 200, GridY: 200, Life: 58, Skills: WarriorSkills),
            monsters: [zombie], random: new Random(seed), gold: 5, onProgress: (e, g) => progress.Add((e, g)),
            itemTypes: new Dictionary<string, Poe2Items.ItemType> { [Wisdom.Id] = Wisdom, [GoldCoin.Id] = GoldCoin });
        session.Handle(AreaGenerated, 0);
        return session;
    }

    [Fact]
    public void A_gold_pile_is_a_stack_of_coins_by_the_monsters_level()
    {
        var types = new Dictionary<string, Poe2Items.ItemType> { [GoldCoin.Id] = GoldCoin };
        var tables = new Poe2DropTables(types);
        var sizes = Enumerable.Range(0, 400).SelectMany(seed => Poe2Drops.Roll(tables, new Poe2DropContext(2), new Random(seed)))
            .Select(g => (int)g.StackSize).ToList();

        Assert.InRange(sizes.Count, 70, 130);                    // 25 % of the kills
        Assert.All(sizes, s => Assert.InRange(s, 2, 21));        // 3.25 × 0.75–1.25, × 5 as rare gold
        Assert.True(sizes.Count(s => s <= 4) > sizes.Count * 9 / 10);
        // A level 40 pile is bigger, and item rarity makes it bigger again.
        double Mean(int level, int rarity) => Enumerable.Range(0, 400).Average(seed => (int)Poe2Drops.RollGold(types, level, rarity, new Random(seed))!.StackSize);
        Assert.InRange(Mean(40, 0), 40, 65);
        Assert.InRange(Mean(40, 100) / Mean(40, 0), 1.9, 2.6);
        Assert.Null(Poe2Drops.RollGold(new Dictionary<string, Poe2Items.ItemType>(), 2, 0, new Random(1)));
    }

    [Fact]
    public void A_gold_pile_taken_goes_to_the_characters_gold_not_the_inventory()
    {
        var progress = new List<(uint Experience, uint Gold)>();
        InstanceSessionPoe2? session = null; uint id = 0; WorldItemObjectPoe2? pile = null;
        for (int seed = 0; seed < 40 && pile is null; seed++)
        {
            session = InWorldWithGold(seed, progress);
            session.Handle(PunchZombie, 0);
            session.Handle(InstanceCombatPoe2Tests.Release, 0);   // the client lets go at once
            session.Tick(1);
            foreach (var (i, g) in session.GroundItems)
                if (g.Item.TypeHash == GoldCoin.Hash) (id, pile) = (i, g);
        }
        Assert.NotNull(pile);
        progress.Clear();

        session!.Handle(Pick(id), 2);
        var taken = session.Tick(3);

        Assert.Equal([InstanceProtocolPoe2.RemoveObject(id), InstancePassivesPoe2.Gold(5u + pile!.Item.StackSize)], taken);
        Assert.Equal(5u + pile.Item.StackSize, session.Gold);
        Assert.DoesNotContain(id, session.GroundItems.Keys);
        Assert.Empty(session.MainInventory);
        Assert.Equal([(session.Experience, session.Gold)], progress);
    }

    static readonly Poe2Items.ItemType Club = new("Metadata/Items/Weapons/OneHandWeapons/OneHandMaces/FourOneHandMace1", 2040, "Wooden Club",
        0x2a2a2a2a, 1, 3, 1, 4001, ["Base", "Mods", "Weapon", "Sockets"], Weapon: new(6, 10, 1450, 11, 500), ClassName: "One Hand Mace");
    static readonly Poe2Items.ItemType Cuirass = new("Metadata/Items/Armours/BodyArmours/FourBodyStr1", 2259, "Rusted Cuirass",
        0x2b2b2b2b, 2, 3, 1, 4002, ["Base", "Mods", "Armour", "Sockets"], Armour: new(32, 0, 0), ClassName: "Body Armour");
    static readonly Poe2Items.ItemType Hammer = new("Metadata/Items/Weapons/OneHandWeapons/OneHandMaces/FourOneHandMace2", 2041, "Smithing Hammer",
        0x2c2c2c2c, 1, 3, 4, 4003, ["Base", "Mods", "Weapon", "Sockets"], Weapon: new(10, 16, 1450, 11, 500), ClassName: "One Hand Mace");
    static readonly Poe2Items.ItemType Keyblade = new("Metadata/Items/Weapons/TwoHandWeapons/TwoHandSwords/TwoHandSwordDev", 368, "Keyblade",
        0x2d2d2d2d, 2, 4, 1, 4004, ["Base", "Mods", "Weapon", "Sockets"], Weapon: new(1, 1, 833, 16, 500), ClassName: "Two Hand Sword");
    static readonly IReadOnlyDictionary<string, Poe2Items.ItemType> Gear = new Dictionary<string, Poe2Items.ItemType>
        { [Club.Id] = Club, [Cuirass.Id] = Cuirass, [Hammer.Id] = Hammer, [Keyblade.Id] = Keyblade, [Wisdom.Id] = Wisdom };

    [Fact]
    public void A_piece_of_equipment_is_a_poe2_base_the_monsters_level_reaches()
    {
        var drops = Enumerable.Range(0, 300).Select(seed => Poe2Drops.RollGear(Gear, 2, 0, new Random(seed))).ToList();

        Assert.All(drops, d => Assert.Contains(d!.TypeHash, new[] { Club.Hash, Cuirass.Hash }));   // not the level 4 hammer, not the dev blade
        Assert.All(drops, d => Assert.Equal(2, d!.ItemLevel));
        Assert.InRange(drops.Count(d => d!.TypeHash == Cuirass.Hash), 110, 190);                   // each base as likely
        Assert.Contains(Enumerable.Range(0, 300).Select(seed => Poe2Drops.RollGear(Gear, 5, 0, new Random(seed))), d => d?.TypeHash == Hammer.Hash);
        Assert.False(Poe2Items.IsGearBase(Keyblade));
        Assert.False(Poe2Items.IsGearBase(Wisdom));
        // PoE2's unreleased weapon classes (no unique of them in UniqueStashTypes) and the unsellable bases do not drop.
        Assert.False(Poe2Items.IsGearBase(Club with { Id = Club.Id + "Sword", ClassName = "One Hand Sword" }));
        Assert.False(Poe2Items.IsGearBase(Club with { Unsellable = true }));
    }

    [Fact]
    public void A_dropped_armour_takes_its_cells_in_the_inventory_when_picked_up()
    {
        var zombie = new Poe2Monster("Metadata/Monsters/Zombies/CourtGuardZombieUnarmed", 1736, 2,
            new MonsterObjectPoe2(210, 200, 1, MonsterObjectPoe2.BaseComponents));
        InstanceSessionPoe2? session = null; uint id = 0; WorldItemObjectPoe2? ground = null;
        for (int seed = 0; seed < 200 && ground is null; seed++)
        {
            session = new InstanceSessionPoe2(new PlayerObjectPoe2(GridX: 200, GridY: 200, Life: 58, Skills: WarriorSkills),
                monsters: [zombie], random: new Random(seed), itemTypes: new Dictionary<string, Poe2Items.ItemType> { [Cuirass.Id] = Cuirass });
            session.Handle(AreaGenerated, 0);
            session.Handle(PunchZombie, 0);
            session.Handle(InstanceCombatPoe2Tests.Release, 0);   // the client lets go at once
            session.Tick(1);
            foreach (var (i, g) in session.GroundItems)
                if (g.Item.TypeHash == Cuirass.Hash) (id, ground) = (i, g);
        }
        Assert.NotNull(ground);

        session!.Handle(Pick(id), 2);
        session.Tick(3);

        var entry = Assert.Single(session.MainInventory);
        Assert.Equal((Cuirass.Hash, (byte)2, (byte)3), (entry.Item.TypeHash, entry.Width, entry.Height));
        Assert.Equal(2, entry.Item.ItemLevel);
    }

    // One zombie (life 1, level 2) at (210, 200) that does not fight back; Scroll of Wisdom is the only drop.
    static InstanceSessionPoe2 InWorld(int seed)
    {
        var zombie = new Poe2Monster("Metadata/Monsters/Zombies/CourtGuardZombieUnarmed", 1736, 2,
            new MonsterObjectPoe2(210, 200, 1, MonsterObjectPoe2.BaseComponents));
        var session = new InstanceSessionPoe2(new PlayerObjectPoe2(GridX: 200, GridY: 200, Life: 58, Skills: WarriorSkills),
            monsters: [zombie], random: new Random(seed), itemTypes: new Dictionary<string, Poe2Items.ItemType> { [Wisdom.Id] = Wisdom });
        session.Handle(AreaGenerated, 0);
        return session;
    }

    [Fact]
    public void A_currency_item_is_its_hash_base_and_stack()
    {
        var item = Poe2Items.Create(Wisdom, 3);

        Assert.Equal("AF0B8850" + "0000" + "2308" + "00" + "00" + "0000" + "00" + "0300", Convert.ToHexString(item.Payload()));
    }

    [Fact]
    public void The_ground_item_has_the_poe2_positioned_and_the_item()
    {
        var blob = new WorldItemObjectPoe2(210, 200, Poe2Items.Create(Wisdom)).Blob();

        Assert.Equal("02" + "00" + "D2000000" + "C8000000" + "00000000" + "0000" + "000000" + "00" + "00000000" + "00" + "00000000"
            + "AF0B8850" + "0000" + "2308" + "00000000" + "00" + "0100" + "00" + "00", Convert.ToHexString(blob));
    }

    [Fact]
    public void A_usable_quest_item_on_the_ground_carries_the_stack_the_client_reads()
    {
        // Beira's head (CroneDrop, HASH32 0x02489F61, visual 60849): its QuestItems row has a Script (skill_book), so the
        // client builds it from AbstractUsableQuestItem (Base, Quest, Usable, Stack; QuestItems pass 0x1426de0e0). As
        // Base, Quest (item-types.json before the fix) the WorldItem blob was 44 bytes, the 62-byte 0x2f7 of the kill:
        // the item reader took the Stack's u16 out of InteractionAction's byte and the task count, and InteractionAction
        // (0x141d8eb30) threw BufferUnderflow at offset 0x2c of 0x2c (live 2026-12-01, client-beira-kill.dmp).
        var crashed = new Item(0x02489F61, ["Base", "Quest"], 60849) { Poe2 = true };
        Assert.Equal(44, new WorldItemObjectPoe2(1142, 1037, crashed).Blob().Length);

        var head = Poe2Items.Create(new Poe2Items.ItemType("Metadata/Items/QuestItems/Gallows/Act1/CroneDrop", 3650,
            "Head of the Winter Wolf", 38313825, 2, 2, 1, 60849, ["Base", "Quest", "Usable", "Stack"], 1));
        Assert.Equal("619F4802" + "0000" + "B1ED" + "00" + "00" + "0000" + "00" + "0100", Convert.ToHexString(head.Payload()));
        var blob = new WorldItemObjectPoe2(1142, 1037, head).Blob();
        Assert.Equal(46, blob.Length);                                       // as every currency drop's (64-byte 0x2f7)
        Assert.Equal("0100" + "00" + "00", Convert.ToHexString(blob[^4..])); // the stack, then InteractionAction and the tasks
    }

    [Fact]
    public void A_kill_drops_the_item_where_the_monster_fell_or_nothing()
    {
        // The punch's damage roll comes first; the drop roll follows it on the same generator.
        int dropped = 0;
        for (int seed = 0; seed < 200; seed++)
        {
            var session = InWorld(seed);
            session.Handle(PunchZombie, 0);
            session.Handle(InstanceCombatPoe2Tests.Release, 0);   // the client lets go at once
            var kill = session.Tick(1);
            if (session.GroundItems.Count == 0) continue;
            dropped++;
            var (id, ground) = session.GroundItems.Single();
            Assert.Equal(session.MonsterId(1), id);
            Assert.Equal((210, 200), (ground.GridX, ground.GridY));
            Assert.Equal(InstanceProtocolPoe2.CreateObject(id, InstanceEntities.ObjectTypeHash(WorldItemObjectPoe2.MetadataPath),
                ground.Blob()), kill[^1]);
        }
        Assert.InRange(dropped, 8, 35);     // 10 % of 200
    }

    // A session whose kill dropped the scroll: the first seed that drops.
    static (InstanceSessionPoe2 Session, uint Id, WorldItemObjectPoe2 Ground) Dropped()
    {
        for (int seed = 0; ; seed++)
        {
            var session = InWorld(seed);
            session.Handle(PunchZombie, 0);
            session.Handle(InstanceCombatPoe2Tests.Release, 0);   // the client lets go at once
            session.Tick(1);
            if (session.GroundItems.Count == 1) { var (id, ground) = session.GroundItems.Single(); return (session, id, ground); }
        }
    }

    static byte[] Pick(uint id) => Convert.FromHexString("01A5" + "00" + "2000C266" + "0400" + "FF" + "08" + id.ToString("X8") + "000000D2" + "000000C8");

    [Fact]
    public void A_click_on_the_item_walks_to_it_then_puts_it_in_the_main_inventory()
    {
        var (session, id, ground) = Dropped();
        var start = session.Walk.Cell(2);

        var echo = session.Handle(Pick(id), 2);
        session.Handle(InstanceCombatPoe2Tests.Release, 2);   // the client lets go at once
        // 3 cells from the item (the punch brought the player there): inside the client's interaction distance, so taken
        // at once without a step (live 2026-11-29 a first click beside an item took nothing).
        var taken = session.Tick(2.01);

        Assert.Equal(InstanceSkillsPoe2.ActionStarted(InstanceSessionPoe2.DefaultPlayerId, start.X, start.Y, 210, 200, 0x2000C266, 0x0400, id),
            echo.Single());
        var entry = session.MainInventory.Single();
        Assert.Equal((0, 0), (entry.X, entry.Y));
        Assert.Equal([InstanceProtocolPoe2.RemoveObject(id),
            InstanceInventoriesPoe2.InventoryChange(1, 1, [], [new InventoryItem(entry.Id, 0, 0, ground.Item)])], taken);
        Assert.Equal("02FA" + id.ToString("X8") + "00000000" + "00" + "0000", Convert.ToHexString(taken[0]));
        Assert.Empty(session.GroundItems);
    }

    // A C→S 0x63 of the patched client: the direction and the client's own cell.
    static byte[] Move(int dx, int dy, int x, int y)
    {
        var w = new GameServer.Core.Protocol.Login.LoginWriter().U16(0x63).U8(0);
        foreach (int v in new[] { dx, dy, x, y }) InstanceProtocol.CompactInt(w, v);
        return w.U8(0).ToArray();
    }

    [Fact]
    public void A_click_on_an_item_farther_than_the_interaction_distance_walks_only_up_to_it()
    {
        // The client's interaction distance of a WorldItem is 20 cells (0x14198e1fb): from 30 cells away it walks 10 and
        // takes the item there (live: it stopped 19.4-19.9 cells short), so the estimate ends 20 cells from the item.
        var (session, id, _) = Dropped();
        session.Handle(Move(0, 0, 240, 200), 2);   // the client reports it stands at (240, 200)

        var echo = session.Handle(Pick(id), 2);
        session.Handle(InstanceCombatPoe2Tests.Release, 2);

        Assert.Equal(InstanceSkillsPoe2.ActionStarted(InstanceSessionPoe2.DefaultPlayerId, 240, 200, 210, 200, 0x2000C266, 0x0400, id),
            echo.Single());
        Assert.Empty(session.Tick(2.2));                     // 10 cells at 37 cells/s: on the way
        var taken = session.Tick(2.3);
        Assert.Equal(InstanceProtocolPoe2.RemoveObject(id), taken[0]);
        Assert.Equal((230, 200), session.Walk.Cell(2.3));
    }

    [Fact]
    public void A_click_on_an_item_within_the_interaction_distance_takes_it_where_the_player_stands()
    {
        // 15 cells: the client does not walk (live: items taken from up to 17.9 cells, the next report in the same cell),
        // so the next action's from-cell stays the client's (before: the estimate walked to 2 cells from the item).
        var (session, id, _) = Dropped();
        session.Handle(Move(0, 0, 225, 200), 2);

        session.Handle(Pick(id), 2);
        session.Handle(InstanceCombatPoe2Tests.Release, 2);
        var taken = session.Tick(2.01);

        Assert.Equal(InstanceProtocolPoe2.RemoveObject(id), taken[0]);
        Assert.Equal((225, 200), session.Walk.Cell(3));
    }

    [Fact]
    public void An_inventory_change_is_poe1s_with_the_route_byte()
    {
        var item = Poe2Items.Create(Wisdom, 2);

        Assert.Equal("00DE" + "00" + "00" + "00000001" + "00000003" + "00000001" + "00000007" + "00000001"
            + "00000009" + "04" + "01" + "000F" + Convert.ToHexString(item.Payload()) + "00",
            Convert.ToHexString(InstanceInventoriesPoe2.InventoryChange(1, 3, [7], [new InventoryItem(9, 4, 1, item)])));
    }

    [Fact]
    public void Stacks_grow_before_a_new_cell_is_taken()
    {
        var inventory = new Poe2Inventory(1, 2, 1);
        inventory.Add(Poe2Items.Create(Wisdom, 39), 1, 1, 40);

        var change = inventory.Add(Poe2Items.Create(Wisdom, 3), 1, 1, 40);

        Assert.Equal(InstanceInventoriesPoe2.InventoryChange(1, 2, [1],
            [new InventoryItem(2, 0, 0, Poe2Items.Create(Wisdom, 40)), new InventoryItem(3, 1, 0, Poe2Items.Create(Wisdom, 2))]), change);
        Assert.Null(inventory.Add(Poe2Items.Create(Wisdom, 39), 1, 1, 40));    // full: nothing changes
        Assert.Equal(2, inventory.Items.Count);
    }
    // Wave 71: an Act 1 boss (here Beira's variety on a life-1 monster) drops its quest item; picking it up sets the held
    // flag (QuestItems' TriggeredQuestFlag), and a second kill with the item carried drops no second one.
    [Fact]
    public void A_boss_drops_its_quest_item_and_the_pickup_sets_its_held_flag()
    {
        const string headId = "Metadata/Items/QuestItems/Gallows/Act1/CroneDrop";
        var head = new Poe2Items.ItemType(headId, 3650, "Head of the Winter Wolf", 0x7a7a7a7a, 1, 1, 1, 44600, ["Base", "Quest"]);
        var quests = new Poe2Quests(["CroneDropHeld", "CroneDropUsed"], [], new Dictionary<string, string[]>(),
            questItems: new Dictionary<string, Poe2Quests.QuestItem> { [headId] = new("CroneDropHeld", "CroneDropUsed", "") });
        InstanceSessionPoe2 Fight(params string[] flags)
        {
            var beira = new Poe2Monster("Metadata/Monsters/Hags/UrchinHagBoss", 237, 3, new MonsterObjectPoe2(210, 200, 1, MonsterObjectPoe2.BaseComponents));
            var session = new InstanceSessionPoe2(new PlayerObjectPoe2(GridX: 200, GridY: 200, Life: 58, Skills: WarriorSkills),
                monsters: [beira], random: new Random(1), itemTypes: new Dictionary<string, Poe2Items.ItemType> { [headId] = head },
                quests: quests, questFlags: flags);
            session.Handle(AreaGenerated, 0);
            session.Handle(PunchZombie, 0);
            session.Handle(InstanceCombatPoe2Tests.Release, 0);
            session.Tick(1);
            return session;
        }

        var session = Fight();
        var (id, ground) = Assert.Single(session.GroundItems);
        Assert.Equal(head.Hash, ground.Item.TypeHash);
        session.Handle(Pick(id), 2);
        session.Tick(3);
        Assert.Equal(head.Hash, Assert.Single(session.MainInventory).Item.TypeHash);
        Assert.Contains("CroneDropHeld", session.QuestFlags);

        Assert.Empty(Fight("CroneDropUsed").GroundItems);   // used already: not again
    }

    // A session in which the kill left exactly one thing of this type on the ground.
    static (InstanceSessionPoe2 Session, uint Id) Fallen(Poe2Items.ItemType type, int goldReach, double seconds)
    {
        var zombie = new Poe2Monster("Metadata/Monsters/Zombies/CourtGuardZombieUnarmed", 1736, 2,
            new MonsterObjectPoe2(210, 200, 1, MonsterObjectPoe2.BaseComponents));
        for (int seed = 0; ; seed++)
        {
            var session = new InstanceSessionPoe2(new PlayerObjectPoe2(GridX: 200, GridY: 200, Life: 58, Skills: WarriorSkills), monsters: [zombie],
                random: new Random(seed), gold: 5, itemTypes: new Dictionary<string, Poe2Items.ItemType> { [type.Id] = type })
                { GoldReach = goldReach, GroundSeconds = seconds };
            session.Handle(AreaGenerated, 0);
            session.Handle(PunchZombie, 0);
            session.Handle(InstanceCombatPoe2Tests.Release, 0);
            session.Tick(1);
            if (session.GroundItems.Count == 1) return (session, session.GroundItems.Keys.Single());
        }
    }

    [Fact]
    public void Gold_near_the_player_is_taken_without_a_click_once_it_has_been_seen()
    {
        var (session, id) = Fallen(GoldCoin, goldReach: 30, seconds: 0);
        uint pile = session.GroundItems[id].Item.StackSize;
        session.Tick(1.5);
        Assert.Single(session.GroundItems);

        var sent = session.Tick(2);

        Assert.Empty(session.GroundItems);
        Assert.Equal(5u + pile, session.Gold);
        Assert.Contains(InstanceProtocolPoe2.RemoveObject(id), sent);
        Assert.Contains(InstancePassivesPoe2.Gold(5u + pile), sent);
    }

    [Fact]
    public void Plain_equipment_goes_away_after_its_seconds()
    {
        var (armour, _) = Fallen(Cuirass, goldReach: 30, seconds: 45);
        armour.Tick(40);
        Assert.Single(armour.GroundItems);
        armour.Tick(47);
        Assert.Empty(armour.GroundItems);
        Assert.Empty(armour.MainInventory);
    }

    [Fact]
    public void An_orb_near_the_player_goes_to_the_inventory_after_it_has_been_read()
    {
        var (session, id) = Fallen(Wisdom, goldReach: 30, seconds: 45);
        session.Tick(4);
        Assert.Single(session.GroundItems);

        var sent = session.Tick(6);

        Assert.Empty(session.GroundItems);
        Assert.Contains(InstanceProtocolPoe2.RemoveObject(id), sent);
        Assert.Equal(Wisdom.Hash, Assert.Single(session.MainInventory).Item.TypeHash);
    }

    [Fact]
    public void An_orb_out_of_reach_goes_away_after_its_seconds()
    {
        var (session, _) = Fallen(Wisdom, goldReach: 1, seconds: 45);
        session.Tick(40);
        Assert.Single(session.GroundItems);
        session.Tick(47);
        Assert.Empty(session.GroundItems);
        Assert.Empty(session.MainInventory);
    }
}
