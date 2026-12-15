using System.Buffers.Binary;
using System.Text;
using GameServer.Data.Ggpk;

namespace GameServer.Data.Tests;

// A Steam install's loose Bundles2 folder: each file is cut out of the chunks that hold it, and a chunk is decompressed once.
public class LooseBundlesTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("bundles").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // "Compressed" here is each byte plus one.
    sealed class Plus : IOodleDecoder
    {
        public readonly List<int> Chunks = [];
        public byte[] Decompress(ReadOnlyMemory<byte> compressed, int uncompressedSize)
        {
            Assert.Equal(uncompressedSize, compressed.Length);
            lock (Chunks) Chunks.Add(compressed.Length);
            return [.. compressed.ToArray().Select(b => (byte)(b - 1))];
        }
    }

    static byte[] Bundle(byte[] data, int granularity)
    {
        int count = (data.Length + granularity - 1) / granularity;
        var head = new byte[60 + count * 4];
        BinaryPrimitives.WriteInt32LittleEndian(head, data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(36), count);
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(40), granularity);
        for (int i = 0; i < count; i++) BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(60 + i * 4), Math.Min(granularity, data.Length - i * granularity));
        return [.. head, .. data.Select(b => (byte)(b + 1))];
    }

    static byte[] I32(params int[] values) => [.. values.SelectMany(v => BitConverter.GetBytes(v))];

    [Fact]
    public void Files_are_read_from_the_chunks_that_hold_them_once()
    {
        byte[] data = [.. Enumerable.Range(0, 1000).Select(i => (byte)(i * 7))];
        (string Path, int Offset, int Size)[] files = [("art/One.dds", 0, 10), ("art/two.dds", 95, 210), ("art/last.dds", 990, 10), ("art/empty.dds", 5, 0)];
        byte[] name = Encoding.UTF8.GetBytes("Folder/a");
        byte[] index =
        [
            .. I32(1, name.Length), .. name, .. I32(data.Length), .. I32(files.Length),
            .. files.SelectMany(f => (byte[])[.. BitConverter.GetBytes(MurmurHash64A.Hash(Encoding.UTF8.GetBytes(f.Path.ToLowerInvariant()))), .. I32(0, f.Offset, f.Size)]),
            .. I32(0),
        ];
        Directory.CreateDirectory(Path.Combine(_root, "Bundles2", "Folder"));
        File.WriteAllBytes(Path.Combine(_root, "Bundles2", "_.index.bin"), Bundle(index, 64));
        File.WriteAllBytes(Path.Combine(_root, "Bundles2", "Folder", "a.bundle.bin"), Bundle(data, 100));
        var oodle = new Plus();
        using var game = GameFileSystem.OpenBundles(Path.Combine(_root, "Bundles2"), oodle);
        oodle.Chunks.Clear();

        foreach (var (path, offset, size) in files.Concat(files))
            Assert.Equal(data.AsSpan(offset, size).ToArray(), game.ReadFile(path.ToUpperInvariant()));

        Assert.Equal(5, oodle.Chunks.Count);   // 0 to 3 and the last, once each
        Assert.False(game.TryReadFile("art/three.dds", out _));
        game.ClearBundleCache();
        Assert.Equal(data[..10], game.ReadFile("art/one.dds"));
        Assert.Equal(6, oodle.Chunks.Count);
    }
}
