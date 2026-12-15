using LibGGPK3;
using LibGGPK3.Records;

namespace GameServer.Data.Ggpk;

/// <summary>
/// Read-only view over a standalone <c>Content.ggpk</c>: resolves files through
/// the bundle index and decompresses bundle chunks with managed Oodle (OozSharp).
/// No native Oodle library is required. <see cref="OpenBundles"/> reads a Steam install's loose
/// <c>Bundles2</c> folder instead (PoE2: no Content.ggpk; its index needs the Node ooz decoder).
/// </summary>
public sealed class GameFileSystem : IDisposable
{
    private const long BundleCacheBudgetBytes = 1L << 30; // 1 GiB

    private readonly GGPK? _ggpk;
    private readonly string? _installRoot;
    private readonly IOodleDecoder _oodle;
    private readonly Dictionary<int, byte[]> _bundleCache = new();
    private readonly LinkedList<int> _lru = new();
    private readonly Dictionary<int, LinkedListNode<int>> _lruNodes = new();
    private long _cacheBytes;

    // A loose install's bundles are read a chunk at a time, and the decompressed chunks kept: an area reads a thousand small
    // files out of some two hundred chunks (Clearfell: 12.6 s and 15.9 GB of copies before, live 2026-12-13).
    private const long ChunkCacheBudgetBytes = 128L << 20;
    private readonly record struct ChunkKey(int Bundle, int Chunk);
    private sealed record LooseBundle(int Size, int Granularity, int[] ChunkSizes, long[] ChunkOffsets);
    private readonly object _looseLock = new();
    private readonly Dictionary<int, LooseBundle> _loose = [];
    private readonly Dictionary<ChunkKey, LinkedListNode<(ChunkKey Key, byte[] Data)>> _chunks = [];
    private readonly LinkedList<(ChunkKey Key, byte[] Data)> _chunkOrder = new();
    private long _chunkBytes;

    public GameIndex Index { get; }

    private GameFileSystem(GGPK? ggpk, string? installRoot, GameIndex index, IOodleDecoder oodle)
    {
        _ggpk = ggpk;
        _installRoot = installRoot;
        Index = index;
        _oodle = oodle;
    }

    /// <summary>Opens a loose <c>Bundles2</c> folder (a Steam install): the index is <c>Bundles2/_.index.bin</c> and
    /// the bundle names it lists are relative to the install root, the folder's parent.</summary>
    public static GameFileSystem OpenBundles(string bundlesDir, IOodleDecoder oodle)
    {
        byte[] indexRaw = File.ReadAllBytes(Path.Combine(bundlesDir, "_.index.bin"));
        var index = GameIndex.Parse(BundleFile.DecompressWhole(indexRaw, oodle));
        string root = Path.GetDirectoryName(Path.GetFullPath(bundlesDir).TrimEnd(Path.DirectorySeparatorChar, '/'))
            ?? throw new ArgumentException($"no parent folder: {bundlesDir}", nameof(bundlesDir));
        return new GameFileSystem(null, root, index, oodle);
    }

    public static GameFileSystem Open(string ggpkPath, IOodleDecoder? oodle = null)
    {
        oodle ??= new ManagedOodleDecoder();
        // Read-only and shared, so the data can be read while the game client has the GGPK open.
        var ggpk = new GGPK(new FileStream(ggpkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), false);
        try
        {
            byte[] indexRaw = ReadGgpkFile(ggpk, "Bundles2/_.index.bin");
            byte[] indexContent = BundleFile.DecompressWhole(indexRaw, oodle);
            return new GameFileSystem(ggpk, null, GameIndex.Parse(indexContent), oodle);
        }
        catch
        {
            var stream = ggpk.UnsafeGetStream();
            ggpk.Dispose();
            stream.Dispose(); // LibGGPK3's Dispose returns early for a read-only stream.
            throw;
        }
    }

    public bool TryReadFile(string path, out byte[] data)
    {
        if (!Index.TryGetFile(path, out var loc))
        {
            data = Array.Empty<byte>();
            return false;
        }
        data = _ggpk is null ? ReadLoose(loc)
            : BundleFile.DecompressSlice(GetBundle(loc.BundleIndex), loc.Offset, loc.Size, _oodle);
        return true;
    }

    private byte[] ReadLoose(FileLocation at)
    {
        var data = new byte[at.Size];
        if (at.Size == 0) return data;
        lock (_looseLock)
        {
            if (!_loose.TryGetValue(at.BundleIndex, out var bundle))
                _loose[at.BundleIndex] = bundle = ReadHeader(Path.Combine(_installRoot!, at.BundleFile));
            if (at.Offset < 0 || (long)at.Offset + at.Size > bundle.Size)
                throw new GgpkFormatException($"{at.BundleFile}: {at.Size} bytes at {at.Offset} of {bundle.Size}");
            for (int done = 0; done < at.Size;)
            {
                int chunk = (at.Offset + done) / bundle.Granularity, from = (at.Offset + done) % bundle.Granularity;
                byte[] raw = Chunk(at, bundle, chunk);
                int n = Math.Min(raw.Length - from, at.Size - done);
                if (n <= 0) throw new GgpkFormatException($"{at.BundleFile}: chunk {chunk} produced {raw.Length} bytes");
                raw.AsSpan(from, n).CopyTo(data.AsSpan(done));
                done += n;
            }
        }
        return data;
    }

    private byte[] Chunk(FileLocation at, LooseBundle bundle, int chunk)
    {
        var key = new ChunkKey(at.BundleIndex, chunk);
        if (_chunks.TryGetValue(key, out var known))
        {
            _chunkOrder.Remove(known);
            _chunkOrder.AddFirst(known);
            return known.Value.Data;
        }
        var packed = new byte[bundle.ChunkSizes[chunk]];
        using (var file = OpenLoose(Path.Combine(_installRoot!, at.BundleFile))) ReadAt(file, packed, bundle.ChunkOffsets[chunk]);
        int size = chunk == bundle.ChunkSizes.Length - 1 ? bundle.Size - chunk * bundle.Granularity : bundle.Granularity;
        byte[] raw = _oodle.Decompress(packed, size);
        _chunks[key] = _chunkOrder.AddFirst((key, raw));
        _chunkBytes += raw.Length;
        while (_chunkBytes > ChunkCacheBudgetBytes && _chunkOrder.Count > 1)
        {
            var last = _chunkOrder.Last!.Value;
            _chunkOrder.RemoveLast();
            _chunks.Remove(last.Key);
            _chunkBytes -= last.Data.Length;
        }
        return raw;
    }

    private static LooseBundle ReadHeader(string path)
    {
        using var file = OpenLoose(path);
        Span<byte> head = stackalloc byte[BundleFile.HeaderLength];
        ReadAt(file, head, 0);
        var (size, count, granularity) = BundleFile.Header(head);
        if (count < 0 || granularity <= 0) throw new GgpkFormatException($"{path}: not a bundle");
        var table = new byte[count * 4];
        ReadAt(file, table, BundleFile.HeaderLength);
        var sizes = new int[count];
        var offsets = new long[count];
        long at = BundleFile.HeaderLength + table.Length;
        for (int i = 0; i < count; i++)
        {
            sizes[i] = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(table.AsSpan(i * 4));
            offsets[i] = at;
            at += sizes[i];
        }
        return new LooseBundle(size, granularity, sizes, offsets);
    }

    // Closed after each read and shared, so nothing of the install stays locked while the server runs.
    private static Microsoft.Win32.SafeHandles.SafeFileHandle OpenLoose(string path) =>
        File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static void ReadAt(Microsoft.Win32.SafeHandles.SafeFileHandle file, Span<byte> into, long at)
    {
        while (into.Length > 0)
        {
            int n = RandomAccess.Read(file, into, at);
            if (n == 0) throw new GgpkFormatException("bundle shorter than its header says");
            into = into[n..];
            at += n;
        }
    }

    /// <summary>Every file path in the bundle index (decompresses the path table once per call).</summary>
    public IEnumerable<string> EnumeratePaths() => Index.Paths(BundleFile.DecompressWhole(Index.PathTableBundle, _oodle));

    public byte[] ReadFile(string path)
    {
        if (!TryReadFile(path, out var data))
            throw new FileNotFoundException($"file not present in bundle index: {path}", path);
        return data;
    }

    public void ClearBundleCache()
    {
        _bundleCache.Clear();
        _lru.Clear();
        _lruNodes.Clear();
        _cacheBytes = 0;
        lock (_looseLock)
        {
            _loose.Clear();
            _chunks.Clear();
            _chunkOrder.Clear();
            _chunkBytes = 0;
        }
    }

    private byte[] GetBundle(int index)
    {
        if (_bundleCache.TryGetValue(index, out var cached))
        {
            Touch(index);
            return cached;
        }

        byte[] raw = ReadGgpkFile(_ggpk!, Index.BundleFiles[index]);
        _bundleCache[index] = raw;
        _lruNodes[index] = _lru.AddFirst(index);
        _cacheBytes += raw.Length;

        while (_cacheBytes > BundleCacheBudgetBytes && _lru.Last is { } last)
        {
            int evict = last.Value;
            _lru.RemoveLast();
            _lruNodes.Remove(evict);
            if (_bundleCache.Remove(evict, out var evicted))
                _cacheBytes -= evicted.Length;
        }

        return raw;
    }

    private void Touch(int index)
    {
        if (_lruNodes.TryGetValue(index, out var node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
        }
    }

    private static byte[] ReadGgpkFile(GGPK ggpk, string path)
    {
        if (ggpk.Root.TryFindNode(path, out var node) && node is FileRecord fr)
            return fr.Read();
        throw new FileNotFoundException($"file not found in GGPK: {path}", path);
    }

    /// <summary>Read a raw (undecoded) file straight from the GGPK container, bypassing bundles.</summary>
    public static byte[] ReadRawGgpkFile(string ggpkPath, string path)
    {
        using var ggpk = new GGPK(ggpkPath);
        return ReadGgpkFile(ggpk, path);
    }

    public void Dispose()
    {
        if (_ggpk is null) return;
        var stream = _ggpk.UnsafeGetStream();
        try { _ggpk.Dispose(); }
        finally { stream.Dispose(); }
    }
}
