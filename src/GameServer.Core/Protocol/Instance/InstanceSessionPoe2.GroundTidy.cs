using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

// What lies on the ground does not stay in the way: gold goes to the player that walks near it, as in the game (PoE2's
// client sends nothing for it, so without this each pile had to be clicked), orbs, gems and runes go to the inventory the
// same way (ours: they may be a viewer's gift, so they are not just removed), and what is left goes away after a while.
// The viewers' monsters are rare ones and drop a lot: the labels covered the screen. Both are off unless set (the tests).
public sealed partial class InstanceSessionPoe2
{
    /// <summary>Cells from the player within which gold, orbs, gems and runes are taken without a click; 0: only with a click.</summary>
    public int GoldReach { get; set; }

    /// <summary>Seconds that normal, magic and rare equipment and flasks, and the gold and orbs out of reach or without
    /// room in the inventory, stay on the ground; 0: for ever. Uniques, quest items and what the player dropped stay.</summary>
    public double GroundSeconds { get; set; }

    /// <summary>Seconds that gold lies there before it is taken: it is seen to fall.</summary>
    private const double GoldSeenSeconds = 0.8;

    /// <summary>The same for an orb, longer: its name is read, it may be a viewer's gift.</summary>
    private const double OrbSeenSeconds = 4;

    private static readonly string[] Pocketed =
        ["Metadata/Items/Currency/", "Metadata/Items/Gems/", "Metadata/Items/Gem/", "Metadata/Items/SoulCores/",
            "Metadata/Items/Jewels/", "Metadata/Items/Maps/", "Metadata/Items/Relics/", "Metadata/Items/TowerAugment/"];

    private static readonly string[] PlainGear =
    [
        "Metadata/Items/Weapons/", "Metadata/Items/Armours/", "Metadata/Items/Rings/", "Metadata/Items/Amulets/",
        "Metadata/Items/Belts/", "Metadata/Items/Quivers/", "Metadata/Items/Flasks/",
    ];

    private readonly Dictionary<uint, double> _groundSince = [];
    private readonly HashSet<uint> _droppedByPlayer = [];

    private IEnumerable<byte[]> GroundTidyTick(double now)
    {
        if (GoldReach <= 0 && GroundSeconds <= 0 || _groundItems.Count == 0 && _groundSince.Count == 0 || _pausedAt is not null) yield break;
        foreach (uint gone in _groundSince.Keys.Where(id => !_groundItems.ContainsKey(id)).ToList())
        {
            _groundSince.Remove(gone);
            _droppedByPlayer.Remove(gone);
        }
        var player = Walk.Cell(now);
        bool taken = false, pocketed = false;
        foreach (var (id, ground) in _groundItems.ToList())
        {
            _groundSince.TryAdd(id, now);
            double lying = now - _groundSince[id];
            var type = _itemTypesByHash.GetValueOrDefault(ground.Item.TypeHash);
            bool gold = type?.Id == Poe2Items.GoldCoin;
            if (gold && GoldReach > 0 && lying >= GoldSeenSeconds && _playerLife > 0 && Distance((ground.GridX, ground.GridY), player) <= GoldReach)
            {
                _gold = (uint)Math.Min(uint.MaxValue, (ulong)_gold + ground.Item.StackSize);
                taken = true;
            }
            else if (!gold && GoldReach > 0 && lying >= OrbSeenSeconds && _playerLife > 0 && _pickup?.Item != id && !_droppedByPlayer.Contains(id)
                && IsPocketed(ground.Item, type) && Distance((ground.GridX, ground.GridY), player) <= GoldReach
                && _mainInventory.Add(ground.Item, type!.Width, type.Height, type.MaxStack) is { } change)
            {
                pocketed = true;
                yield return change;
            }
            else if (GroundSeconds <= 0 || lying < GroundSeconds || _pickup?.Item == id || _droppedByPlayer.Contains(id)
                || !gold && !GoesAway(ground.Item, type)) continue;
            _groundItems.Remove(id);
            yield return InstanceProtocolPoe2.RemoveObject(id);
        }
        if (pocketed) ItemsChanged();
        if (!taken) yield break;
        yield return GoldMessage();
        ProgressChanged();
    }

    // A rare monster leaves four or five piles: they fall as one with the same gold, so one label instead of five.
    private void OnePileOfGold(List<Item> drops)
    {
        if (!_itemTypes.TryGetValue(Poe2Items.GoldCoin, out var coin)) return;
        var piles = drops.Where(d => d.TypeHash == coin.Hash).ToList();
        if (piles.Count < 2 || piles.Sum(p => p.StackSize) is var all && all > Math.Max(1, coin.MaxStack)) return;
        drops.RemoveAll(d => d.TypeHash == coin.Hash);
        drops.Add(piles[0] with { StackSize = (ushort)all });
    }

    private bool GoesAway(Item item, Poe2Items.ItemType? type) =>
        IsPocketed(item, type) || type is not null && item.Rarity != ItemRarity.Unique && _quests.QuestItemOf(type.Id) is null
        && PlainGear.Any(p => type.Id.StartsWith(p, StringComparison.Ordinal));

    private bool IsPocketed(Item item, Poe2Items.ItemType? type) =>
        type is not null && item.Rarity != ItemRarity.Unique && _quests.QuestItemOf(type.Id) is null
        && Pocketed.Any(p => type.Id.StartsWith(p, StringComparison.Ordinal));
}
