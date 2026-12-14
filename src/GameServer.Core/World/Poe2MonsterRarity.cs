using System.Text.Json;
using GameServer.Core.Protocol.Instance;

namespace GameServer.Core.World;

/// <summary>
/// Magic and rare PoE2 monsters (PORTING-POE2.md, wave 49), from data/poe2/monster-mods.json
/// (scripts/re/poe2/monster_mods.py: Mods.datc64, Words.datc64, MonsterVarieties.datc64).
/// <list type="bullet">
/// <item>Which packs are magic or rare follows the area's WorldAreas row (<see cref="AreaRules"/>, PORTING-POE2.md
/// wave 66; the columns are unnamed, their meaning is ours): each pack's chance to be magic or to have a rare, and the
/// least magic packs and rare monsters the area has. A magic pack is magic throughout (its members of one variety
/// share one roll), a rare pack has one rare member among normal ones. Without the area's row (or with
/// <c>Game_POE2_RARITY=ours</c>) the wave 49 rule: <see cref="MagicPackChance"/> and <see cref="RarePackChance"/>
/// percent of packs, at least one rare in an area of <see cref="PacksForARare"/> packs.</item>
/// <item>The area's bosses (WorldAreas Bosses_MonsterVarietiesKeys) are unique wherever they are placed.</item>
/// <item>Every monster of a rarity has the rarity's own mods (MonsterMagic1–14, MonsterRare1–16): data, applied by the
/// server only (PoE2's magic properties have no hidden list to send them in).</item>
/// <item>The affixes are the monster domain's (Domain 3) prefixes and suffixes, by their spawn weights against the
/// monster's tags (its MonsterVarieties Tags, "default", "magic" / "rare"); a family once. How many: the area's
/// weights of 1, 2, 3, ... affixes (<see cref="AreaRules.MagicMods"/>, <see cref="AreaRules.RareMods"/>), with no
/// prefix or suffix cap; an area without them: magic 1–2, at most one prefix and one suffix, rare 2–4, at most three
/// of each (poe2wiki: "up to 2 or 4 monster modifiers").</item>
/// <item>A rare monster's name is a Words list 3 (prefix) and a list 4 (suffix) word by the same tags.</item>
/// </list>
/// </summary>
public static class Poe2MonsterRarity
{
    public const string DefaultPath = "data/poe2/monster-mods.json";

    /// <summary>Percent of packs that are magic, and that have a rare member, where the area has no rules (ours; PoE1's
    /// server uses 12 and 6). <c>Game_POE2_MAGIC_PACKS</c> / <c>Game_POE2_RARE_PACKS</c> set them, and then also replace
    /// every area's own per-pack chance (<see cref="AreaRules.MagicChance"/>, <see cref="AreaRules.RareChance"/>).</summary>
    public static int MagicPackChance { get; set; } = EnvPercent("Game_POE2_MAGIC_PACKS", 15);
    public static int RarePackChance { get; set; } = EnvPercent("Game_POE2_RARE_PACKS", 8);

    /// <summary>Whether the percentages above were set (by the environment or a test): they then override the areas'.</summary>
    public static bool MagicChanceSet { get; set; } = Environment.GetEnvironmentVariable("Game_POE2_MAGIC_PACKS") is not null;
    public static bool RareChanceSet { get; set; } = Environment.GetEnvironmentVariable("Game_POE2_RARE_PACKS") is not null;

    /// <summary>Whether the areas' rules are followed (<c>Game_POE2_RARITY=ours</c>: the wave 49 rule everywhere).</summary>
    public static bool UseAreaRules { get; set; } = Environment.GetEnvironmentVariable("Game_POE2_RARITY") != "ours";

    /// <summary>Whether an area's bosses are unique (<c>Game_POE2_UNIQUE_BOSSES=0</c>: normal, as before).</summary>
    public static bool UniqueBosses { get; set; } = Environment.GetEnvironmentVariable("Game_POE2_UNIQUE_BOSSES") != "0";

    /// <summary>
    /// <c>Game_POE2_MONSTER_MODS=1</c> (wave 98; off by default until seen live): the mods the server now plays beyond
    /// their stats roll too (<see cref="Poe2MonsterModEffects.Supported"/>: the allied auras, the grounds on death and
    /// the trails), and what the client is sent changes: a rare's <c>actor_scale_+%</c> in its Stats, the rarity's glow
    /// buff and the auras' buffs (S→C 0x1eb, InstanceSessionPoe2.MonsterMods.cs).
    /// </summary>
    public static bool ModsOn { get; set; } = Environment.GetEnvironmentVariable("Game_POE2_MONSTER_MODS") == "1";

    /// <summary>
    /// What a WorldAreas row says of its monsters' rarity (scripts/re/poe2/monster_mods.py "areas"). The columns are
    /// unnamed in the community schema; the reading is ours (PORTING-POE2.md, wave 66):
    /// <list type="bullet">
    /// <item><see cref="MagicPacks"/> (+0x1f6 ÷ 1000) and <see cref="RareMonsters"/> (+0x1fa ÷ 1000): the least magic
    /// packs and rare monsters in the area, a fraction the chance of one more (maps 5 and 5, Utzaal 10 and 22, the
    /// Riverbank 0 and 0);</item>
    /// <item><see cref="MagicChance"/> (+0x297) and <see cref="RareChance"/> (+0x29b): each pack's chance in 1/10000 to
    /// be magic or to have a rare (0 in Clearfell, 400 and 0 in the Grelwood, 600 and 400 from act 2 and in maps; the
    /// unclaimed hideout's 5000 magic matches 0.1.1's "substantially more Magic Monsters");</item>
    /// <item><see cref="MagicMods"/> (+0x262) and <see cref="RareMods"/> (+0x252): weights of 1, 2, 3, ... affixes
    /// (Clearfell's rares [0, 70, 30]: two 70 %, three 30 %; maps' magic [100, 25, 8, 2]); empty: not set;</item>
    /// <item><see cref="Bosses"/>: Bosses_MonsterVarietiesKeys, unique.</item>
    /// </list>
    /// </summary>
    public sealed record AreaRules(double MagicPacks, double RareMonsters, int MagicChance, int RareChance,
        IReadOnlyList<int> MagicMods, IReadOnlyList<int> RareMods, IReadOnlySet<string> Bosses)
    {
        public static readonly AreaRules None = new(0, 0, 0, 0, [], [], new HashSet<string>());
    }

    /// <summary>An area with this many packs or more has at least one with a rare (ours).</summary>
    public const int PacksForARare = 4;

    /// <summary>Stats that need a system the server lacks (a ghost after death, an invulnerability pulse, damage moved to
    /// the pack): a mod with one does not roll. Every other stat mod rolls; the client shows it, and the server applies
    /// the stats of <see cref="Effects"/>.</summary>
    public static readonly IReadOnlySet<string> NeedsSystem = new HashSet<string>
    {
        "retaliation_godmode_ghost_duration_ms", "corpse_cannot_be_destroyed", "cannot_be_dominated",
        "monster_allies_cannot_take_damage_pulse_owner", "damage_removed_from_pack_minions_before_life_or_es_%",
        "ignore_cannot_be_damaged_by_enemies",
    };

    public sealed record Mod(string Id, ushort Hash, string Name, bool Prefix, int Level, IReadOnlyList<string> Families,
        IReadOnlyList<(string Stat, int Min, int Max)> Stats, IReadOnlyList<(string Tag, int Weight)> SpawnWeights,
        bool NeedsMore)
    {
        /// <summary>The first spawn tag the monster has decides (0 = never), as in PoE1.</summary>
        public int WeightFor(IReadOnlySet<string> tags) => SpawnWeights.FirstOrDefault(w => tags.Contains(w.Tag)).Weight;

        /// <summary>Its aura (monster_mods.py <c>aura</c>, wave 98: BuffTemplates' BuffDefinition Id, AuraRadius and
        /// side); null without one or in a data file older than wave 98.</summary>
        public string? AuraBuff { get; init; }
        public int AuraRadius { get; init; }
        public bool AuraAllies { get; init; } = true;

        /// <summary>The daemon the official server spawns for it (Mods MonsterMetadata; wave 98), or null.</summary>
        public string? Monster { get; init; }
    }

    public sealed record Word(uint Hash, string Text, IReadOnlyList<(string Tag, int Weight)> SpawnWeights)
    {
        public int WeightFor(IReadOnlySet<string> tags) => SpawnWeights.FirstOrDefault(w => tags.Contains(w.Tag)).Weight;
    }

    /// <summary>The table: the rarities' own mods' stats, the affixes, the name words, the varieties' tags.</summary>
    public sealed record Table(IReadOnlyDictionary<MonsterRarity, IReadOnlyList<(string Stat, int Value)>> Innate,
        IReadOnlyList<Mod> Affixes, IReadOnlyList<Word> Prefixes, IReadOnlyList<Word> Suffixes,
        IReadOnlyDictionary<string, IReadOnlyList<string>> Tags, IReadOnlyDictionary<string, AreaRules>? Areas = null)
    {
        /// <summary>The area's rules, or null (the area has none, or <see cref="UseAreaRules"/> is off).</summary>
        public AreaRules? RulesFor(string area) =>
            UseAreaRules && Areas is not null && Areas.TryGetValue(area, out var r) ? r : null;

        public static readonly Table Empty = new(new Dictionary<MonsterRarity, IReadOnlyList<(string, int)>>(), [], [], [],
            new Dictionary<string, IReadOnlyList<string>>());

        public Mod? ByHash(ushort hash) => Affixes.FirstOrDefault(m => m.Hash == hash);
    }

    /// <summary>A monster's rarity, its affixes (the explicit list it is sent with), its name and what its mods sum to.</summary>
    public sealed record Rolled(MonsterRarity Rarity, IReadOnlyList<ItemMod> Mods, IReadOnlyList<uint> NameWords,
        IReadOnlyDictionary<string, int> Stats, string Name = "")
    {
        public int this[string stat] => Stats.GetValueOrDefault(stat);

        /// <summary>The affixes' Mods Ids (in <see cref="Mods"/> order; an unknown hash left out): what
        /// <see cref="Poe2MonsterModEffects"/> keys its auras and grounds by.</summary>
        public IReadOnlyList<string> ModIds { get; init; } = [];

        /// <summary>The affixes themselves (their aura data).</summary>
        public IReadOnlyList<Mod> Affixes { get; init; } = [];
    }

    /// <summary>The table, or <see cref="Table.Empty"/> without the file (every monster stays normal).</summary>
    public static Table Load(string path = DefaultPath)
    {
        if (!File.Exists(path)) return Table.Empty;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        static IReadOnlyList<(string, int)> Weights(JsonElement e) =>
            [.. e.EnumerateArray().Select(w => (w[0].GetString()!, w[1].GetInt32()))];
        var innate = new Dictionary<MonsterRarity, IReadOnlyList<(string, int)>>();
        foreach (var (name, rarity) in new[] { ("magic", MonsterRarity.Magic), ("rare", MonsterRarity.Rare), ("unique", MonsterRarity.Unique) })
            if (root.GetProperty("innate").TryGetProperty(name, out var rows))
                innate[rarity] = [.. rows.EnumerateArray().SelectMany(r => r.GetProperty("stats").EnumerateArray())
                    .Select(s => (s[0].GetString()!, s[1].GetInt32()))];
        var affixes = root.GetProperty("affixes").EnumerateArray().Select(m =>
        {
            IReadOnlyList<(string, int, int)> stats = [.. m.GetProperty("stats").EnumerateArray()
                .Select(s => (s[0].GetString()!, s[1].GetInt32(), s[2].GetInt32()))];
            bool more = m.GetProperty("buff").GetBoolean() || m.GetProperty("skill").GetBoolean() || m.GetProperty("onDeath").GetBoolean();
            // Since wave 98: a daemon (MonsterMetadata) also needs more than the stats, and an aura's buff and radius.
            string? monster = m.TryGetProperty("monster", out var mm) && mm.ValueKind == JsonValueKind.String ? mm.GetString() : null;
            var aura = m.TryGetProperty("aura", out var au) && au.ValueKind == JsonValueKind.Object ? au : (JsonElement?)null;
            return new Mod(m.GetProperty("id").GetString()!, m.GetProperty("hash").GetUInt16(), m.GetProperty("name").GetString() ?? "",
                m.GetProperty("kind").GetString() == "prefix", m.GetProperty("level").GetInt32(),
                [.. m.GetProperty("families").EnumerateArray().Select(f => f.GetString()!)], stats,
                Weights(m.GetProperty("spawnWeights")), more || !string.IsNullOrEmpty(monster))
            {
                Monster = string.IsNullOrEmpty(monster) ? null : monster,
                AuraBuff = aura?.GetProperty("buff").GetString(),
                AuraRadius = aura?.GetProperty("radius").GetInt32() ?? 0,
                AuraAllies = aura is not { } x || !x.TryGetProperty("allies", out var al) || al.GetBoolean(),
            };
        }).ToList();
        IReadOnlyList<Word> Words(string kind) => [.. root.GetProperty("words").GetProperty(kind).EnumerateArray()
            .Select(w => new Word(w[0].GetUInt32(), w[1].GetString() ?? "", Weights(w[2])))];
        var tags = root.GetProperty("tags").EnumerateObject().ToDictionary(p => p.Name,
            p => (IReadOnlyList<string>)[.. p.Value.EnumerateArray().Select(t => t.GetString()!)], StringComparer.OrdinalIgnoreCase);
        var areas = new Dictionary<string, AreaRules>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("areas", out var a))
            foreach (var p in a.EnumerateObject())
            {
                var r = p.Value;
                static IReadOnlyList<int> Ints(JsonElement e) => [.. e.EnumerateArray().Select(x => x.GetInt32())];
                areas[p.Name] = new(r.GetProperty("magicPacks").GetDouble(), r.GetProperty("rareMonsters").GetDouble(),
                    r.GetProperty("magicChance").GetInt32(), r.GetProperty("rareChance").GetInt32(),
                    Ints(r.GetProperty("magicMods")), Ints(r.GetProperty("rareMods")),
                    r.GetProperty("bosses").EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase));
            }
        return new(innate, affixes, Words("prefix"), Words("suffix"), tags, areas);
    }

    /// <summary>Whether an affix can roll: it has stats, needs no aura, skill or on-death monster, and none of its stats
    /// is one of <see cref="NeedsSystem"/>.</summary>
    public static bool CanRoll(Mod m) => m.Stats.Count > 0 && !m.NeedsMore && !m.Stats.Any(s => NeedsSystem.Contains(s.Stat));

    /// <summary>Whether an affix can roll, with <paramref name="full"/> (<see cref="ModsOn"/>) also the ones the server
    /// plays beyond their stats (<see cref="Poe2MonsterModEffects.Supported"/>).</summary>
    public static bool CanRoll(Mod m, bool full) => CanRoll(m) || full && Poe2MonsterModEffects.Supported(m)
        && !m.Stats.Any(s => NeedsSystem.Contains(s.Stat));

    /// <summary>The monster's tags for spawn weights.</summary>
    public static IReadOnlySet<string> TagsOf(Table table, string varietyId, MonsterRarity rarity)
    {
        var tags = new HashSet<string>(table.Tags.GetValueOrDefault(varietyId) ?? []) { "default" };
        if (rarity == MonsterRarity.Magic) tags.Add("magic");
        if (rarity == MonsterRarity.Rare) tags.Add("rare");
        return tags;
    }

    /// <summary>How many affixes: by the area's weights (index 0 = one affix) when it has them, else magic 1–2, rare
    /// 2–4.</summary>
    public static int AffixCount(MonsterRarity rarity, Random random, AreaRules? rules = null)
    {
        var weights = rarity switch
        {
            MonsterRarity.Magic => rules?.MagicMods,
            MonsterRarity.Rare => rules?.RareMods,
            _ => null,
        };
        if (weights is { Count: > 0 } && weights.Sum() > 0)
        {
            int roll = random.Next(weights.Sum());
            for (int i = 0; i < weights.Count; i++)
                if ((roll -= weights[i]) < 0) return i + 1;
        }
        return rarity switch
        {
            MonsterRarity.Magic => random.Next(1, 3),
            MonsterRarity.Rare => random.Next(2, 5),
            _ => 0,
        };
    }

    /// <summary>Whether the area's weights set the count, and with it no prefix or suffix cap.</summary>
    static bool AreaCounts(MonsterRarity rarity, AreaRules? rules) => rarity switch
    {
        MonsterRarity.Magic => rules?.MagicMods.Sum() > 0,
        MonsterRarity.Rare => rules?.RareMods.Sum() > 0,
        _ => false,
    };

    /// <summary>Rolls a monster of this rarity: its affixes (prefixes first, each value in its range), a rare's name,
    /// and the sum of its stats with the rarity's own.</summary>
    public static Rolled Roll(Table table, string varietyId, int level, MonsterRarity rarity, Random random, int? count = null,
        AreaRules? rules = null, bool? full = null)
    {
        if (rarity == MonsterRarity.Normal) return new(rarity, [], [], new Dictionary<string, int>());
        var tags = TagsOf(table, varietyId, rarity);
        bool all = full ?? ModsOn;
        var pool = table.Affixes.Where(m => CanRoll(m, all) && m.Level <= level).Select(m => (m, m.WeightFor(tags)))
            .Where(p => p.Item2 > 0).ToList();
        int want = count ?? AffixCount(rarity, random, rules);
        int max = AreaCounts(rarity, rules) ? want : rarity == MonsterRarity.Magic ? 1 : 3;
        var chosen = new List<Mod>();
        while (chosen.Count < want)
        {
            var allowed = pool.Where(p => chosen.Count(c => c.Prefix == p.m.Prefix) < max
                && !chosen.Any(c => c.Hash == p.m.Hash || c.Families.Intersect(p.m.Families).Any())).ToList();
            if (allowed.Count == 0) break;
            chosen.Add(Pick(allowed, random));
        }
        var mods = chosen.OrderBy(m => m.Prefix ? 0 : 1)
            .Select(m => new ItemMod(ModSection.Explicit, m.Hash, [.. m.Stats.Select(s => random.Next(s.Min, s.Max + 1))])).ToList();
        IReadOnlyList<uint> name = [];
        string text = "";
        if (rarity == MonsterRarity.Rare && Draw(table.Prefixes, tags, random) is { } a && Draw(table.Suffixes, tags, random) is { } b)
            (name, text) = ([a.Hash, b.Hash], a.Text + b.Text);
        return Create(table, rarity, mods, name) with { Name = text };
    }

    /// <summary>A set from known affixes: the stats of the rarity's own mods and of each affix's values.</summary>
    public static Rolled Create(Table table, MonsterRarity rarity, IReadOnlyList<ItemMod> mods, IReadOnlyList<uint> nameWords)
    {
        var stats = new Dictionary<string, int>();
        void Add(string stat, int value) => stats[stat] = stats.GetValueOrDefault(stat) + value;
        foreach (var (stat, value) in table.Innate.GetValueOrDefault(rarity) ?? []) Add(stat, value);
        var affixes = new List<Mod>();
        foreach (var m in mods)
            if (table.ByHash(m.Hash) is { } mod)
            {
                affixes.Add(mod);
                for (int i = 0; i < mod.Stats.Count && i < m.Values.Count; i++) Add(mod.Stats[i].Stat, m.Values[i]);
            }
        return new(rarity, mods, nameWords, stats) { Affixes = affixes, ModIds = [.. affixes.Select(a => a.Id)] };
    }

    /// <summary>The rarity of each pack (by index) by the wave 49 rule: magic, rare (one member) or normal, at least one
    /// with a rare once there are <see cref="PacksForARare"/>.</summary>
    public static MonsterRarity[] PackRarities(int packs, Random random)
    {
        var r = new MonsterRarity[packs];
        for (int i = 0; i < packs; i++)
        {
            int roll = random.Next(100);
            r[i] = roll < RarePackChance ? MonsterRarity.Rare : roll < RarePackChance + MagicPackChance ? MonsterRarity.Magic : MonsterRarity.Normal;
        }
        if (packs >= PacksForARare && !r.Contains(MonsterRarity.Rare)) r[random.Next(packs)] = MonsterRarity.Rare;
        return r;
    }

    /// <summary>
    /// The rarity of each pack (by index) by the area's rules: each pack that can be upgraded (<paramref name="upgrade"/>,
    /// the row's <see cref="Poe2MonsterPacks.Pack.Upgrade"/>) has a rare at <see cref="AreaRules.RareChance"/> / 10000,
    /// else is magic at <see cref="AreaRules.MagicChance"/> / 10000; then normal packs are made rare until the area has
    /// <see cref="AreaRules.RareMonsters"/>, and magic until it has <see cref="AreaRules.MagicPacks"/> (a fraction is
    /// the chance of one more). Packs that cannot be upgraded stay normal; there are never more than the packs.
    /// </summary>
    public static MonsterRarity[] PackRarities(IReadOnlyList<bool> upgrade, AreaRules rules, Random random)
    {
        int packs = upgrade.Count;
        var r = new MonsterRarity[packs];
        int rareChance = RareChanceSet ? RarePackChance * 100 : rules.RareChance;
        int magicChance = MagicChanceSet ? MagicPackChance * 100 : rules.MagicChance;
        for (int i = 0; i < packs; i++)
        {
            if (!upgrade[i]) continue;
            int roll = random.Next(10000);
            r[i] = roll < rareChance ? MonsterRarity.Rare : roll < rareChance + magicChance ? MonsterRarity.Magic : MonsterRarity.Normal;
        }
        TopUp(r, upgrade, MonsterRarity.Rare, Least(rules.RareMonsters, random), random);
        TopUp(r, upgrade, MonsterRarity.Magic, Least(rules.MagicPacks, random), random);
        return r;
    }

    // At least n packs of the rarity: normal, upgradable packs picked at random become it.
    static void TopUp(MonsterRarity[] r, IReadOnlyList<bool> upgrade, MonsterRarity rarity, int n, Random random)
    {
        var normal = Enumerable.Range(0, r.Length).Where(i => upgrade[i] && r[i] == MonsterRarity.Normal).ToList();
        for (int have = r.Count(x => x == rarity); have < n && normal.Count > 0; have++)
        {
            int k = random.Next(normal.Count);
            r[normal[k]] = rarity;
            normal.RemoveAt(k);
        }
    }

    /// <summary>A count with a fraction: 2.5 is 2, or 3 half the time.</summary>
    public static int Least(double count, Random random)
    {
        if (count <= 0) return 0;
        int whole = (int)Math.Floor(count);
        return whole + (random.NextDouble() < count - whole ? 1 : 0);
    }

    /// <summary>
    /// The monsters with their rarities: <paramref name="packOf"/> gives a monster's pack (null: a captured, scripted
    /// monster, which stays normal unless it is one of the area's bosses), <paramref name="rarities"/> each pack's.
    /// A rare pack has one rare member, picked at random among its members; a magic pack's members of one variety share
    /// one roll. With <paramref name="rules"/> the affix counts are the area's and its bosses are unique.
    /// </summary>
    public static List<Poe2Monster> Apply(Table table, IReadOnlyList<Poe2Monster> monsters, Func<Poe2Monster, int?> packOf,
        IReadOnlyList<MonsterRarity> rarities, Random random, AreaRules? rules = null, bool? full = null)
    {
        var packs = monsters.Select(m => packOf(m) is int p && p >= 0 && p < rarities.Count ? p : -1).ToList();
        var rare = new Dictionary<int, int>();
        foreach (var group in packs.Select((p, i) => (p, i)).Where(x => x.p >= 0 && rarities[x.p] == MonsterRarity.Rare).GroupBy(x => x.p))
        {
            var members = group.Select(x => x.i).ToList();
            rare[group.Key] = members[random.Next(members.Count)];
        }
        var shared = new Dictionary<(int Pack, string Variety), Rolled>();
        var result = new List<Poe2Monster>(monsters.Count);
        for (int i = 0; i < monsters.Count; i++)
        {
            var m = monsters[i];
            int p = packs[i];
            if (UniqueBosses && rules is not null && rules.Bosses.Contains(m.VarietyId))
            {
                result.Add(With(m, Roll(table, m.VarietyId, m.Level, MonsterRarity.Unique, random), full));
                continue;
            }
            var rarity = p < 0 ? MonsterRarity.Normal
                : rarities[p] == MonsterRarity.Rare ? (rare[p] == i ? MonsterRarity.Rare : MonsterRarity.Normal)
                : rarities[p];
            if (rarity == MonsterRarity.Normal) { result.Add(m); continue; }
            if (rarity == MonsterRarity.Magic)
            {
                if (!shared.TryGetValue((p, m.VarietyId), out var roll))
                    shared[(p, m.VarietyId)] = roll = Roll(table, m.VarietyId, m.Level, rarity, random, rules: rules, full: full);
                result.Add(With(m, roll, full));
                continue;
            }
            result.Add(With(m, Roll(table, m.VarietyId, m.Level, rarity, random, rules: rules, full: full), full));
        }
        return result;
    }

    /// <summary>
    /// The monster made of its rolled mods, with what the server honours:
    /// <list type="bullet">
    /// <item>life: × (1 + monster_life_+%_final_from_rarity) × (1 + maximum_life_+%): magic × 2.48, rare × 8;</item>
    /// <item>damage: × (1 + damage_+% + physical_damage_+%) × (1 + the four non_skill_base_all_damage_%_to_gain_as_*),
    /// the gains added as more of the hit (the server's hit has no damage types); monster_rarity_damage_+%_final is 0
    /// for magic and rare in the data;</item>
    /// <item>attack time: ÷ (1 + attack_and_cast_speed_+% + attack_speed_+%);</item>
    /// <item>walk: MovementSpeed × (1 + base_movement_velocity_+%), and the client is sent movement_velocity_+permyriad
    /// (0xec) in the Stats;</item>
    /// <item>experience: ExperienceMultiplier × (1 + monster_slain_experience_+%): magic × 3.5, rare × 5;</item>
    /// <item>drops: the item quantity, rarity and higher-level gear stats go into the drop (<see cref="Poe2Drops.ForMonster"/>).</item>
    /// </list>
    /// </summary>
    public static Poe2Monster With(Poe2Monster m, Rolled rolled, bool? visuals = null)
    {
        double life = (1 + rolled["monster_life_+%_final_from_rarity"] / 100.0) * (1 + rolled["maximum_life_+%"] / 100.0);
        double damage = (1 + (rolled["damage_+%"] + rolled["physical_damage_+%"]) / 100.0)
            * (1 + rolled["monster_rarity_damage_+%_final"] / 100.0)
            * (1 + (rolled["non_skill_base_all_damage_%_to_gain_as_fire"] + rolled["non_skill_base_all_damage_%_to_gain_as_cold"]
                + rolled["non_skill_base_all_damage_%_to_gain_as_lightning"] + rolled["non_skill_base_all_damage_%_to_gain_as_chaos"]) / 100.0);
        double speed = 1 + (rolled["attack_and_cast_speed_+%"] + rolled["attack_speed_+%"]) / 100.0;
        int movement = rolled["base_movement_velocity_+%"];
        var attack = m.Attack is { } a
            ? a with
            {
                MinimumDamage = Math.Max(1, (int)Math.Round(a.MinimumDamage * damage)),
                MaximumDamage = Math.Max(Math.Max(1, (int)Math.Round(a.MinimumDamage * damage)), (int)Math.Round(a.MaximumDamage * damage)),
                AttackMs = Math.Max(100, (int)Math.Round(a.AttackMs / Math.Max(0.1, speed))),
                ContactMs = (int)Math.Round(a.ContactMs / Math.Max(0.1, speed)),
            }
            : null;
        var skills = m.Object.Skills;
        // The first skill (the attack) carries the attack's numbers, as Poe2Monsters.InArea made it; the others stay.
        if (attack is not null && skills is { Count: > 0 } && skills[0].Stats is not null)
            skills = [skills[0] with { Stats = Poe2StartingSkills.WeaponStats(attack.MinimumDamage, attack.MaximumDamage, attack.AttackMs, attack.Reach) },
                .. skills.Skip(1)];
        var variety = m.Variety is { } v
            ? v with
            {
                MovementSpeed = v.MovementSpeed <= 0 ? v.MovementSpeed : Math.Max(1, (int)Math.Round(v.MovementSpeed * (1 + movement / 100.0))),
                ExperienceMultiplier = (int)Math.Round(v.ExperienceMultiplier * (1 + rolled["monster_slain_experience_+%"] / 100.0)),
            }
            : null;
        var o = m.Object with
        {
            Life = (uint)Math.Max(1, Math.Round(m.Object.Life * life)),
            Skills = skills,
            Rarity = rolled.Rarity,
            Mods = rolled.Mods,
            NameWords = rolled.NameWords,
            ExtraStats = ClientStats(rolled, visuals ?? ModsOn),
        };
        return m with { Object = o, Attack = attack, Variety = variety, Rolled = rolled };
    }

    /// <summary>The client stat key of <c>actor_scale_+%</c> (Stats.datc64 row 1913 + 1 on build 26744644): the size the
    /// client draws an actor at (PoE1's server sends a rare's in its Stats, Agents/docs/protocol/14-monster-packs.md).</summary>
    public const uint ActorScaleKey = 0x765;

    /// <summary>The stats a magic or rare monster's Stats component adds (after its life and attack): its walk speed
    /// (<c>movement_velocity_+permyriad</c>, wave 49) and, with <paramref name="visuals"/>
    /// (<c>Game_POE2_MONSTER_MODS=1</c>), its size: MonsterRare9's <c>base_actor_scale_+%</c> 10 as
    /// <c>actor_scale_+%</c>.</summary>
    public static IReadOnlyList<(uint Key, int Value)> ClientStats(Rolled rolled, bool visuals)
    {
        var stats = new List<(uint, int)>();
        int movement = rolled["base_movement_velocity_+%"];
        if (movement != 0) stats.Add((Poe2CharacterStats.MovementVelocityPermyriad, movement * 100));
        if (visuals && rolled["base_actor_scale_+%"] is int scale and not 0) stats.Add((ActorScaleKey, scale));
        return stats;
    }

    /// <summary>"rare Acidwhisper (MonsterIncreasedSpeed1, ...)" for the Gateway's log.</summary>
    public static string Describe(Table table, Rolled r) =>
        $"{r.Rarity.ToString().ToLowerInvariant()}{(r.Name.Length > 0 ? " " + r.Name : "")} " +
        $"({string.Join(", ", r.Mods.Select(x => table.ByHash(x.Hash)?.Id ?? $"0x{x.Hash:x4}"))})";

    static Word? Draw(IReadOnlyList<Word> words, IReadOnlySet<string> tags, Random random)
    {
        var choices = words.Select(w => (w, w.WeightFor(tags))).Where(p => p.Item2 > 0).ToList();
        return choices.Count == 0 ? null : Pick(choices, random);
    }

    static T Pick<T>(IReadOnlyList<(T Item, int Weight)> choices, Random random)
    {
        long roll = random.NextInt64(choices.Sum(c => (long)c.Weight));
        foreach (var (item, weight) in choices)
            if ((roll -= weight) < 0) return item;
        return choices[^1].Item;
    }

    static int EnvPercent(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out int v) && v >= 0 && v <= 100 ? v : fallback;
}
