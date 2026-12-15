using System.Collections.Concurrent;
using System.Text.Json;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;
using GameServer.Data.Ggpk;
using GameServer.Data.Terrain.Generation;
using GgDump;

/// <summary>Server-side level generation for the PoE2 client (Agents/docs/re/011-level-generation.md §7, PoE2;
/// PORTING-POE2.md, wave 65), the PoE2 counterpart of <see cref="ServerLevels"/>: the Gateway generates an area's walk
/// grid, server objects and exit rooms itself from PoE2's game files (the Steam install's Bundles2, env
/// Game_POE2_BUNDLES; Node and Tools/ooz for the Oodle blocks) instead of reading its walk-map capture
/// (data/walkability/&lt;area&gt;_seed&lt;seed&gt;.bin / .json / .objects.json, scripts/walkmaps/poe2_walkmap.py).
/// <list type="bullet">
/// <item>A capture, when present, wins (<see cref="Mode.Fallback"/>, the default); env Game_POE2_SERVER_LEVELS=1 prefers
/// the generator (<see cref="Mode.Prefer"/>, for testing), =0 turns it off.</item>
/// <item>Each (area, seed) is generated once, off the connection's thread, one at a time (the game file caches are not
/// thread-safe), and kept while among the last <see cref="Kept"/>; the time is logged.</item>
/// <item>An area with a capture and an exit no hand-written rule names (Poe2Areas.ExitRules) is generated too, for its
/// exit rooms' connection indexes.</item>
/// <item><see cref="CheckCaptures"/> (started with the PoE2 Gateway, env Game_POE2_LEVEL_CHECK=0 skips it) compares the
/// generation of every captured Act 1 (area, seed) with its capture and logs the result, so drift shows up.</item>
/// </list></summary>
sealed class ServerLevelsPoe2
{
    public enum Mode { Off, Fallback, Prefer }

    /// <summary>What an area is served from: <paramref name="Source"/> says which ("capture", "generated", "none"); the
    /// walk grid (null: walks go through walls), the objects (null: none placed) and the exit rooms' connection
    /// indexes (room path → K, for Poe2Areas.Exits).</summary>
    public sealed record AreaData(string Source, byte[]? Cells, int Width, int Height, IReadOnlyList<Poe2Areas.PlacedObject>? Objects,
        IReadOnlyDictionary<string, int> Entrances)
    {
        public Func<int, int, bool>? Walkable => Cells is null ? null : InstanceSessionPoe2.Walkable(Cells, Width, Height);

        /// <summary>The rooms' named points of the generated level (a boss room's "mapboss", wave 75); a capture has
        /// none of its own, the generation's are added when the boss framework asks (<see cref="WithPoints"/>).</summary>
        public IReadOnlyList<Poe2RoomPoint> Points { get; init; } = [];

        /// <summary>The generated level's rooms' "uniqueXN" tags (room path → "A1" …): Ogham Manor's stairs pair by letter
        /// into in-area ways (Poe2InAreaExits, wave 86). A capture takes its generation's, as for the entrances.</summary>
        public IReadOnlyDictionary<string, string> RoomTags { get; init; } = new Dictionary<string, string>();

        /// <summary>Room path → the area its several "entranceK" descriptions agree on (wave 88's entrance sets; wave 90,
        /// only with Game_POE2_LATER_ACTS=1, <see cref="Destinations"/>).</summary>
        public IReadOnlyDictionary<string, string> RoomDestinations { get; init; } = new Dictionary<string, string>();

        /// <summary>The Act 1 quest objects the generated level's tiles place (Poe2Level.QuestTiles, wave 102); a capture
        /// takes its generation's with the points (<see cref="WithPoints"/>).</summary>
        public IReadOnlyList<Poe2Areas.PlacedObject> QuestTiles { get; init; } = [];

        /// <summary>The NPCs the generated level's tiles place (Poe2Level.TileNpcs: the Act 1 story glyphs no room line
        /// places); a capture takes its generation's with the points (<see cref="WithPoints"/>).</summary>
        public IReadOnlyList<Poe2Areas.PlacedObject> TileNpcs { get; init; } = [];
    }

    /// <summary>The area's data with the generated level's room points (the boss framework, wave 75): a generated
    /// area has them already; a captured one gets those of its generation at the same seed, when the generation is on
    /// and matches the capture's walk grid size (else none).</summary>
    public async Task<AreaData> WithPoints(AreaData data, string area, uint seed)
    {
        if (data.Points.Count > 0 || data.Source != "capture" || Policy == Mode.Off) return data;
        if (await Generated(area, seed) is not { } level || level.Width != data.Width || level.Height != data.Height) return data;
        return data with { Points = level.Points, QuestTiles = [.. level.QuestTiles.Select(ToArea)], TileNpcs = [.. level.TileNpcs.Select(ToArea)] };
    }

    /// <summary>A captured area's objects with their room lines' fixed heights, from its generation at the same seed
    /// (Poe2Areas.WithHeights; a capture records none): the Grelwood's Hooded One hangs 192 units up the Tree of Souls
    /// (tree_of_souls.arm). Unchanged when the generation is off, fails or differs in size, or when the area is
    /// generated already (its objects carry their heights).</summary>
    public async Task<AreaData> WithHeights(AreaData data, string area, uint seed)
    {
        if (data.Source != "capture" || data.Objects is null || Policy == Mode.Off) return data;
        if (await Generated(area, seed) is not { } level || level.Width != data.Width || level.Height != data.Height) return data;
        return data with { Objects = Poe2Areas.WithHeights(data.Objects, [.. level.Objects.Select(ToArea)]) };
    }

    public const int Kept = 8;
    const string DefaultBundles = @"C:\Program Files (x86)\Steam\steamapps\common\Path of Exile 2\Bundles2";

    public Mode Policy { get; }
    readonly string _folder;
    readonly Func<string, uint, Poe2Level> _generate;
    readonly Action<string> _log;
    readonly ConcurrentDictionary<(string Area, uint Seed), Task<Poe2Level?>> _levels = new();
    readonly Queue<(string Area, uint Seed)> _order = new();
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly IReadOnlyDictionary<string, int> _none = new Dictionary<string, int>();
    readonly Lazy<Poe2LevelStore>? _store;

    // The thread that prepares a level nobody waits for yet: it goes behind the game until a player does.
    volatile Thread? _preparing;

    public ServerLevelsPoe2(Mode policy, string folder, Func<string, uint, Poe2Level> generate, Action<string>? log = null, Lazy<Poe2LevelStore>? store = null)
    {
        _store = store;
        Policy = policy;
        _folder = folder;
        _generate = generate;
        _log = log ?? (line => Console.WriteLine($"[gateway] poe2 levels: {line}"));
    }

    /// <summary>The Gateway's: data/walkability, Game_POE2_SERVER_LEVELS, PoE2's files opened on the first generation.</summary>
    public static ServerLevelsPoe2 Shared => SharedLevels.Value;

    static readonly Lazy<ServerLevelsPoe2> SharedLevels = new(() =>
        new(ModeOf(Environment.GetEnvironmentVariable("Game_POE2_SERVER_LEVELS")), "data/walkability", GenerateFromGameFiles,
            store: Environment.GetEnvironmentVariable("Game_POE2_LEVEL_CACHE") == "0" ? null
                : new(() => new Poe2LevelStore(Path.Combine("data", "levels-cache"), Poe2LevelStore.VersionOf(Bundles)))));

    internal static Mode ModeOf(string? value) => value switch { "1" => Mode.Prefer, "0" => Mode.Off, _ => Mode.Fallback };

    static string Bundles => Environment.GetEnvironmentVariable("Game_POE2_BUNDLES") is { Length: > 0 } b ? b : DefaultBundles;

    static readonly Lazy<(TerrainCache Files, Func<string, byte[]?> Read)> GameFiles = new(() =>
    {
        var oodle = new NodeOodleDecoder("node", Path.GetFullPath(Path.Combine("Tools", "ooz", "ooz_worker.mjs")));
        var fs = GameFileSystem.OpenBundles(Bundles, oodle);
        byte[]? Read(string path) => fs.TryReadFile(path, out var d) ? d : null;
        return (new TerrainCache(Read) { Poe2 = true }, Read);
    });

    static Poe2Level GenerateFromGameFiles(string area, uint seed) => Poe2Level.Generate(GameFiles.Value.Files, GameFiles.Value.Read, area, seed);

    /// <summary>The generated level of (area, seed), or null when the generation is off or fails (logged once).</summary>
    public Task<Poe2Level?> Generated(string area, uint seed)
    {
        if (Policy == Mode.Off) return Task.FromResult<Poe2Level?>(null);
        lock (_order)
        {
            if (_levels.TryGetValue((area, seed), out var known)) return known;
            var task = Task.Run(() => Generate(area, seed));
            _levels[(area, seed)] = task;
            _order.Enqueue((area, seed));
            while (_order.Count > Kept) _levels.TryRemove(_order.Dequeue(), out _);
            return task;
        }
    }

    /// <summary>Generates and stores, one after the other and behind everything else, the levels of <paramref name="areas"/>
    /// (seed 1) that are not stored yet: the next door opens on a level that is ready.</summary>
    public void Prepare(IEnumerable<string> areas)
    {
        if (Policy == Mode.Off || _store is null) return;
        string[] list = [.. areas];
        new Thread(() =>
        {
            foreach (string area in list)
            {
                if (_store.Value.Has(area, 1) || File.Exists(Path.Combine(_folder, $"{area}_seed1.bin"))) continue;
                _gate.Wait();
                _preparing = Thread.CurrentThread;
                Thread.CurrentThread.Priority = ThreadPriority.Lowest;
                try { if (!_store.Value.Has(area, 1)) Make(area, 1); }
                finally
                {
                    _preparing = null;
                    _gate.Release();
                }
            }
        }) { IsBackground = true, Name = "levels ahead" }.Start();
    }

    async Task<Poe2Level?> Generate(string area, uint seed)
    {
        if (_store?.Value.Read(area, seed) is { } stored) return stored;
        // Somebody waits now: what is being prepared has to finish first, at full speed.
        try { if (_preparing is { } ahead) ahead.Priority = ThreadPriority.Normal; }
        catch (ThreadStateException) { }
        await _gate.WaitAsync();
        try { return _store?.Value.Read(area, seed) ?? Make(area, seed); }
        finally { _gate.Release(); }
    }

    // The caller holds the gate.
    Poe2Level? Make(string area, uint seed)
    {
        try
        {
            var level = _generate(area, seed);
            _store?.Value.Write(level);
            _log($"generated {area} seed {seed} in {level.Milliseconds} ms: {level.Width}x{level.Height} cells, " +
                 $"{level.Objects.Count} objects, {level.Doodads} doodads, tile hash {level.TileHash}");
            foreach (var note in level.Notes.Where(n => n.StartsWith("doodad stage stops", StringComparison.Ordinal))) _log($"{area} seed {seed}: {note}");
            return level;
        }
        catch (Exception e)
        {
            _log($"{area} seed {seed} not generated ({e.GetType().Name}: {e.Message.Split('\n')[0]})");
            return null;
        }
    }

    /// <summary>What (area, seed) is served from (see the class summary).</summary>
    public async Task<AreaData> Load(string area, uint seed)
    {
        byte[]? cells = LoadCells(_folder, area, seed, out int w, out int h);
        var objects = Poe2Areas.LoadObjects(area, seed, _folder);
        bool captured = cells is not null || objects is not null;
        if (Policy == Mode.Prefer || (Policy == Mode.Fallback && !captured))
        {
            if (await Generated(area, seed) is { } level) return From(level);
            // The generation failed: the capture, if any, still serves.
        }
        var entrances = _none;
        IReadOnlyDictionary<string, string> roomTags = new Dictionary<string, string>();
        IReadOnlyDictionary<string, string> roomDestinations = new Dictionary<string, string>();
        if (Policy != Mode.Off && objects is not null && Poe2Areas.ById(area) is { } known && !Poe2Areas.ExitsRuled(known, objects)
            && await Generated(area, seed) is { } forExits)
        {
            (entrances, roomTags) = (Entrances(forExits), forExits.RoomTags);
            roomDestinations = Destinations(forExits);
        }
        return new AreaData(captured ? "capture" : "none", cells, w, h, objects, entrances) { RoomTags = roomTags, RoomDestinations = roomDestinations };
    }

    internal static AreaData From(Poe2Level level) =>
        new("generated", level.Walk, level.Width, level.Height, [.. level.Objects.Select(ToArea)], Entrances(level))
        {
            Points = level.Points, RoomTags = level.RoomTags, RoomDestinations = Destinations(level), QuestTiles = [.. level.QuestTiles.Select(ToArea)],
            TileNpcs = [.. level.TileNpcs.Select(ToArea)],
        };

    /// <summary>The rooms of <paramref name="level"/> whose entrance sets name one area (Poe2Exits.Destination over the
    /// area's connections), by room path; none unless Game_POE2_LATER_ACTS=1 (Act 1 keeps its rules, wave 90).</summary>
    internal static IReadOnlyDictionary<string, string> Destinations(Poe2Level level)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!GameServer.Core.World.Poe2Travel.Enabled || Poe2Areas.ById(level.Area) is not { } area) return found;
        foreach (var (room, set) in level.EntranceSets)
            if (Poe2Exits.Destination(set, area.Connections) is { } to) found[room] = to;
        return found;
    }

    /// <summary>A file of PoE2's game files (opened on first use), for the tables wave 90 reads (Poe2Campaign).</summary>
    internal static byte[]? ReadGameFile(string path) => GameFiles.Value.Read(path);

    internal static Poe2Areas.PlacedObject ToArea(Poe2PlacedObject o) => new(o.Type, o.Model, o.Room, o.X, o.Y, o.Rotation, o.Height);

    static Poe2PlacedObject ToData(Poe2Areas.PlacedObject o) => new(o.Type, o.Model, o.Room, o.X, o.Y, o.Rotation);

    internal static IReadOnlyDictionary<string, int> Entrances(Poe2Level level) =>
        level.Entrances.ToDictionary(e => e.Key, e => e.Value.Index, StringComparer.OrdinalIgnoreCase);

    /// <summary>Generates (area, seed) and compares it with its capture; the line logged, or null without a capture.</summary>
    public async Task<string?> Check(string area, uint seed)
    {
        if (LoadCells(_folder, area, seed, out int w, out int h) is not { } cells) return null;
        var objects = Poe2Areas.LoadObjects(area, seed, _folder);
        string line;
        if (await Generated(area, seed) is not { } level) line = $"self-check {area} seed {seed}: not generated, the capture serves";
        else
        {
            var (same, report) = level.Check(cells, w, h, objects?.Select(ToData).ToList());
            line = $"self-check {area} seed {seed}: generation {(same ? "matches" : "DIFFERS FROM")} the capture: {report}";
        }
        _log(line);
        return line;
    }

    /// <summary><see cref="Check"/> for every captured (area, seed) of Act 1 in the folder, one after the other.</summary>
    public async Task<IReadOnlyList<string>> CheckCaptures()
    {
        var lines = new List<string>();
        if (Policy == Mode.Off || !Directory.Exists(_folder)) return lines;
        foreach (var area in Poe2Areas.Act1)
            foreach (var bin in Directory.EnumerateFiles(_folder, $"{area.Id}_seed*.bin").Order(StringComparer.Ordinal))
                if (uint.TryParse(Path.GetFileNameWithoutExtension(bin)[(area.Id.Length + "_seed".Length)..], out uint seed)
                    && await Check(area.Id, seed) is { } line)
                    lines.Add(line);
        return lines;
    }

    /// <summary>A capture's walk grid (&lt;area&gt;_seed&lt;seed&gt;.bin of the .json's w × h), or null.</summary>
    internal static byte[]? LoadCells(string folder, string area, uint seed, out int w, out int h)
    {
        (w, h) = (0, 0);
        string bin = Path.Combine(folder, $"{area}_seed{seed}.bin"), meta = Path.ChangeExtension(bin, ".json");
        if (!File.Exists(bin) || !File.Exists(meta)) return null;
        try
        {
            var m = JsonDocument.Parse(File.ReadAllText(meta)).RootElement;
            (w, h) = (m.GetProperty("w").GetInt32(), m.GetProperty("h").GetInt32());
            byte[] cells = File.ReadAllBytes(bin);
            return cells.Length == w * h ? cells : null;
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }
}
