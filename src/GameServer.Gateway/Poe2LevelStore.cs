using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameServer.Data.Terrain.Generation;

/// <summary>The levels the Gateway generated, kept on disk (data/levels-cache): the same (area, seed) of the same game files
/// with the same generator is always the same level, and reading it back takes milliseconds where generating it takes
/// seconds. Every area of the campaign has seed 1 (Auth's SeedFor), so each is generated once per install. The folder of
/// another game version or another generator is deleted.</summary>
sealed class Poe2LevelStore
{
    readonly string _folder;

    /// <param name="root">data/levels-cache.</param>
    /// <param name="version">What the levels depend on (<see cref="VersionOf"/>).</param>
    public Poe2LevelStore(string root, string version)
    {
        _folder = Path.Combine(root, version);
        try
        {
            Directory.CreateDirectory(_folder);
            foreach (var old in Directory.EnumerateDirectories(root).Where(d => !d.Equals(_folder, StringComparison.OrdinalIgnoreCase))) Directory.Delete(old, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The game files (the bundle index, rewritten by every update) and the generator's build.</summary>
    public static string VersionOf(string bundles)
    {
        var index = new FileInfo(Path.Combine(bundles, "_.index.bin"));
        string what = $"{(index.Exists ? index.Length : 0)}|{(index.Exists ? index.LastWriteTimeUtc.Ticks : 0)}|{typeof(Poe2Level).Assembly.ManifestModule.ModuleVersionId}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(what)))[..16];
    }

    string FileOf(string area, uint seed) => Path.Combine(_folder, $"{area}_{seed}.json.gz");

    public bool Has(string area, uint seed) => File.Exists(FileOf(area, seed));

    /// <summary>The stored level, or null when there is none or it cannot be read (it is then generated again).</summary>
    public Poe2Level? Read(string area, uint seed)
    {
        string file = FileOf(area, seed);
        if (!File.Exists(file)) return null;
        try
        {
            using var zip = new GZipStream(File.OpenRead(file), CompressionMode.Decompress);
            if (JsonSerializer.Deserialize<Poe2Level>(zip) is not { Walk: not null } level || level.Walk.Length != level.Width * level.Height) return null;
            // The rooms are looked up in any case, as in the generated level.
            return level with
            {
                Entrances = Any(level.Entrances), RoomTags = Any(level.RoomTags), EntranceSets = Any(level.EntranceSets),
            };
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or NotSupportedException) { return null; }

        static IReadOnlyDictionary<string, T> Any<T>(IReadOnlyDictionary<string, T> from) => new Dictionary<string, T>(from, StringComparer.OrdinalIgnoreCase);
    }

    public void Write(Poe2Level level)
    {
        string file = FileOf(level.Area, level.Seed), fresh = $"{file}.{Environment.CurrentManagedThreadId}.tmp";
        try
        {
            using (var zip = new GZipStream(File.Create(fresh), CompressionLevel.Fastest)) JsonSerializer.Serialize(zip, level);
            File.Move(fresh, file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
