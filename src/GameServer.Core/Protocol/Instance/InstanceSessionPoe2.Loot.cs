using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

// Monster drops: items on the ground and their pickup into the main inventory (PORTING-POE2.md, wave 25).
public sealed partial class InstanceSessionPoe2
{
    /// <summary>How near (cells) the player walks to an item before it is picked up: the client's interaction distance of
    /// a WorldItem target, 20 (0x14198e180: a target with the WorldItem component gets 0x14, 0x14198e1fb; WorldItem.ot's
    /// InteractionAction sets no interaction_distance_override, which would raise it, 0x14198e233-0x14198e255). Live the
    /// client picked items up from where it stood up to 17.9 cells away and stopped 19.4-19.9 cells short of farther
    /// ones (PORTING-POE2.md, "The player's from-cell"); with 2 the server's estimate walked on to the item.</summary>
    public const int PickupReach = 20;

    /// <summary>The main inventory's Inventories row (12 × 5).</summary>
    public const byte MainInventoryRow = 0;

    /// <summary>The main hand's Inventories row (Weapon1, 2 × 4; row 1 is the body armour).</summary>
    public const byte Weapon1Row = 2;

    private IReadOnlyDictionary<string, Poe2Items.ItemType> _itemTypes = new Dictionary<string, Poe2Items.ItemType>();
    private Dictionary<uint, Poe2Items.ItemType> _itemTypesByHash = [];
    private readonly Dictionary<uint, WorldItemObjectPoe2> _groundItems = [];
    private uint _nextItemId;
    private readonly Poe2Inventory _mainInventory = new(InstanceInventoriesPoe2.InventoryId(MainInventoryRow),
        InstanceInventoriesPoe2.PlayerDefaults[MainInventoryRow].Width, InstanceInventoriesPoe2.PlayerDefaults[MainInventoryRow].Height);

    // The pickup in progress: the player walks from From (at Start) to Stop (at Arrive), then takes the item.
    private sealed record PendingPickup(uint Item, (int X, int Y) From, (int X, int Y) Stop, double Start, double Arrive);

    private PendingPickup? _pickup;

    private readonly Poe2Inventory _weapon1 = new(InstanceInventoriesPoe2.InventoryId(Weapon1Row),
        InstanceInventoriesPoe2.PlayerDefaults[Weapon1Row].Width, InstanceInventoriesPoe2.PlayerDefaults[Weapon1Row].Height);

    /// <summary>The items lying in the area, by entity id.</summary>
    public IReadOnlyDictionary<uint, WorldItemObjectPoe2> GroundItems { get { lock (_lock) return new Dictionary<uint, WorldItemObjectPoe2>(_groundItems); } }

    /// <summary>The main inventory's items.</summary>
    public IReadOnlyList<Poe2Inventory.Entry> MainInventory { get { lock (_lock) return [.. _mainInventory.Items]; } }

    /// <summary>The main hand's items.</summary>
    public IReadOnlyList<Poe2Inventory.Entry> Weapon1 { get { lock (_lock) return [.. _weapon1.Items]; } }

    // The starting weapon goes to the main hand after the saved items (InitEquipment), unless the save has equipment of
    // its own.
    private void InitLoot(IReadOnlyDictionary<string, Poe2Items.ItemType>? itemTypes, Poe2Items.ItemType? weapon)
    {
        _itemTypes = itemTypes ?? _itemTypes;
        _itemTypesByHash = _itemTypes.Values.GroupBy(t => t.Hash).ToDictionary(g => g.Key, g => g.First());
        // The starting weapon's type is known even without the item types (the Gateway always has it).
        if (weapon is not null) _itemTypesByHash.TryAdd(weapon.Hash, weapon);
        _nextItemId = ChestId(_chests.Length);
        _startingWeapon = weapon;
    }

    // A kill's drops where the monster fell, each a WorldItem object (S→C 0x2f7), rolled on the session's generator by
    // Poe2Drops (wave 67): the monster's level, its rarity's item quantity, rarity and higher-level gear (wave 49).
    private IEnumerable<byte[]> DropLoot(int monster, double now)
    {
        var m = _monsters[monster];
        var context = Poe2Drops.ForMonster(m.Level, m.Rolled?.Rarity ?? (m.ViewerSlot ? CurrentObject(monster) : m.Object).Rarity, m.Rolled, varietyId: m.VarietyId);
        // A waystone's map (wave 105): its mods' item quantity and rarity on every drop.
        if (MapRun is { } run) context = context with { ItemQuantity = context.ItemQuantity + run.ItemQuantity, ItemRarity = context.ItemRarity + run.ItemRarity };
        var drops = Poe2Drops.Roll(new Poe2DropTables(_itemTypes, _gemTable, _modTable, Uniques), context, _random).ToList();
        // An Act 1 boss's quest item (wave 71), once: not while the character carries one or after using it.
        if (!m.ViewerSlot && (Poe2Drops.BossQuestItem(_itemTypes, m.VarietyId, HadQuestItem) ?? LaterBossQuestItem(m.VarietyId)) is { } quest) drops.Add(quest);   // wave 103: Act 2/3's
        if (drops.Count == 0) yield break;
        if (GoldReach > 0) OnePileOfGold(drops);
        var at = MonsterCell(monster, now);
        foreach (var drop in drops)
        {
            var ground = new WorldItemObjectPoe2(at.X, at.Y, drop);
            uint id = _nextItemId++;
            _groundItems[id] = ground;
            yield return InstanceProtocolPoe2.CreateObject(id, InstanceEntities.ObjectTypeHash(WorldItemObjectPoe2.MetadataPath), ground.Blob());
        }
    }

    // A click on a ground item (C→S 0x1a5 with the interaction 0x2000c266 and the item as the target): echoed at once, as
    // PoE1's server does, so that the client walks to it; the item is taken on arrival. The client walks only when the
    // item is farther than its interaction distance, and only up to it: so does the estimate.
    private IReadOnlyList<byte[]> BeginPickup(uint id, UseSkillPoe2 use, double now)
    {
        CancelAttack(now);
        var ground = _groundItems[id];
        var from = Walk.Cell(now);
        double dx = ground.GridX - from.X, dy = ground.GridY - from.Y, distance = Math.Sqrt(dx * dx + dy * dy);
        double walk = Math.Max(0, distance - PickupReach);
        var stop = walk <= 0 ? from : ((int)Math.Round(from.X + dx * walk / distance), (int)Math.Round(from.Y + dy * walk / distance));
        _pickup = new(id, from, stop, now, now + walk / _walkSpeed);
        return [InstanceSkillsPoe2.ActionStarted(PlayerId, from.X, from.Y, ground.GridX, ground.GridY, use.SkillId, use.Flags, id)];
    }

    // A move drops the pickup, the walk estimate where the approach has brought the player by now.
    private void CancelPickup(double now)
    {
        if (_pickup is not { } p || now >= p.Arrive) return;
        double t = p.Arrive <= p.Start ? 1 : Math.Clamp((now - p.Start) / (p.Arrive - p.Start), 0, 1);
        if (p.Stop != p.From)
            Walk.Place((int)Math.Round(p.From.X + (p.Stop.X - p.From.X) * t), (int)Math.Round(p.From.Y + (p.Stop.Y - p.From.Y) * t), now);
        _pickup = null;
    }

    // On arrival the item leaves the ground (S→C 0x2fa) for the main inventory (0xde); with no room it stays. A gold
    // pile goes to the character's gold instead (0x2db; wave 29).
    private IEnumerable<byte[]> PickupTick(double now)
    {
        if (_pickup is not { } p || now < p.Arrive) yield break;
        _pickup = null;
        if (p.Stop != p.From) Walk.Place(p.Stop.X, p.Stop.Y, now);
        if (!_groundItems.TryGetValue(p.Item, out var ground)) yield break;
        var type = _itemTypesByHash.GetValueOrDefault(ground.Item.TypeHash);
        if (type?.Id == Poe2Items.GoldCoin)
        {
            _gold = (uint)Math.Min(uint.MaxValue, (ulong)_gold + ground.Item.StackSize);
            _groundItems.Remove(p.Item);
            yield return InstanceProtocolPoe2.RemoveObject(p.Item);
            yield return GoldMessage();
            ProgressChanged();
            yield break;
        }
        if (_mainInventory.Add(ground.Item, type?.Width ?? 1, type?.Height ?? 1, type?.MaxStack ?? 1) is not { } change) yield break;
        _groundItems.Remove(p.Item);
        yield return InstanceProtocolPoe2.RemoveObject(p.Item);
        yield return change;
        ItemsChanged();
        // A quest item picked up sets its held flag (QuestItems' TriggeredQuestFlag, wave 50), as a reward given does.
        if (type is not null && _quests.QuestItemOf(type.Id) is { } quest && !_questFlags.Contains(quest.Held))
            foreach (var m in SetQuestFlags([quest.Held])) yield return m;
    }

    /// <summary>The unique items monster drops can give (wave 71; null: none). The unique tables set it.</summary>
    public Poe2UniquePool? Uniques { get; set; }

    // Whether the character has had a boss's quest item: it carries it (its held flag, or one in the main inventory or
    // on the ground here), or has used it (its used flag).
    private bool HadQuestItem(string typeId)
    {
        if (_quests.QuestItemOf(typeId) is { } quest
            && (_questFlags.Contains(quest.Held) || (quest.Used is { } used && _questFlags.Contains(used)))) return true;
        if (!_itemTypes.TryGetValue(typeId, out var type)) return false;
        return _mainInventory.Items.Any(e => e.Item.TypeHash == type.Hash) || _groundItems.Values.Any(g => g.Item.TypeHash == type.Hash);
    }
}
