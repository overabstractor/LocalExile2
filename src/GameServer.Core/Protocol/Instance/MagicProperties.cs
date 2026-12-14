namespace GameServer.Core.Protocol.Instance;

/// <summary>
/// The base magic properties both items (their Mods component) and monsters (their ObjectMagicProperties component)
/// carry, read by 0x142201d70: u16 flags (bits 0-2 rarity, bit 3 identified, one bit per mod list, bit 7 a custom name,
/// bit 8 Words.dat name parts), u8 (+0x7a), then the lists in the reader's order: bit 4 (implicit), 6 (enchant),
/// 10 (scourge), 11 (hidden), and only when identified the name (bit 7: u32 length + UTF-16; else bit 8: u8 n × u32
/// Words.dat HASH32) and bit 5 (explicit). A list is u8 count + mods; a mod (0x142430380) is its u16 Mods.dat HASH16
/// and a signed compact value per stat of the row (Agents/docs/protocol/13-items.md §2a).
/// PoE2 (build 26744644, reader 0x1423d3830; PORTING-POE2.md, wave 39) reads the same flags and lists in the same order,
/// but a mod (0x1426b69e0) has a u8 after its HASH16 (stored at the mod's +0x38, meaning not known; 0 is sent), and bit 11
/// is a u32 (+0x1f0), not a list: PoE2 objects send no <see cref="ModSection.Hidden"/> mods.
/// </summary>
public static class MagicProperties
{
    public const ushort Identified = 0x08, CustomName = 0x80, NameWords = 0x100;

    static readonly ModSection[] Order = [ModSection.Implicit, ModSection.Enchant, ModSection.Scourge, ModSection.Hidden];

    /// <summary>Writes the base magic properties. Unidentified objects send no explicit list and no name;
    /// <paramref name="customName"/> wins over <paramref name="nameWords"/> (the reader takes bit 7 first).</summary>
    public static void Write(BlobWriter w, byte rarity, bool identified, IReadOnlyList<ItemMod> mods,
        IReadOnlyList<uint>? nameWords = null, string? customName = null, byte u7a = 0, bool poe2 = false)
    {
        var sections = mods.Where(m => (identified || m.Section != ModSection.Explicit) && !(poe2 && m.Section == ModSection.Hidden)).GroupBy(m => m.Section)
            .ToDictionary(g => g.Key, g => g.ToList());
        bool custom = identified && customName is not null;
        bool words = identified && !custom && nameWords is { Count: > 0 };
        ushort flags = (ushort)(rarity & 7 | (identified ? Identified : 0) | (custom ? CustomName : 0) | (words ? NameWords : 0));
        foreach (var s in sections.Keys) flags |= (ushort)(1 << (byte)s);
        w.U16(flags).U8(u7a);
        foreach (var s in Order) List(w, sections, s, poe2);
        // The name comes between the lists read for every object and the identified-only explicit list.
        if (custom) w.WStr32(customName!);
        else if (words)
        {
            w.U8((byte)Math.Min(nameWords!.Count, 255));
            foreach (uint word in nameWords.Take(255)) w.U32(word);
        }
        List(w, sections, ModSection.Explicit, poe2);
    }

    /// <summary>
    /// A PoE2 object's whole ObjectMagicProperties component (reader 0x141dd5850): the base magic properties, always
    /// identified, then the component's u8 flags (0: no +0x2d0, no FlavourText). Every object kind that carries the
    /// component writes it through here: monsters, monster-shaped server objects, chests, area transitions.
    /// <para>Why identified: the target panel's mod text (0x1403e1960, called by 0x1403e87f0 for the targeted entity,
    /// and by 0x14029ad20 and 0x1403a8350) looks up the entity's ObjectMagicProperties (0x1401539f0, the
    /// component name at 0x1434e8f88) and, when the identified byte (+0xc8 + 0x78, set from flags bit 3 by 0x1423d3830)
    /// is 0, writes "&lt;unmet&gt;{" + ClientStrings id 0x14c (row 331, ItemPopupUnidentified, "Unidentified") under the
    /// life bar. Identified, it lists the object's mods instead, which is nothing for a normal object without mods. So
    /// a normal monster is u16 0x0008, never 0x0000 (which drew "Unidentified" under every normal monster, live
    /// 2026-12-01).</para>
    /// </summary>
    public static void WriteObjectPoe2(BlobWriter w, byte rarity = 0, IReadOnlyList<ItemMod>? mods = null,
        IReadOnlyList<uint>? nameWords = null, string? customName = null)
    {
        Write(w, rarity, identified: true, mods ?? [], nameWords, customName, poe2: true);
        w.U8(0);
    }

    static void List(BlobWriter w, Dictionary<ModSection, List<ItemMod>> sections, ModSection s, bool poe2)
    {
        if (!sections.TryGetValue(s, out var mods)) return;
        w.U8((byte)Math.Min(mods.Count, 255));
        foreach (var m in mods.Take(255))
        {
            w.U16(m.Hash);
            if (poe2) w.U8(0);
            foreach (int v in m.Values) w.CompactI(v);
        }
    }
}
