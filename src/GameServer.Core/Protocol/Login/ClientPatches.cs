using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace GameServer.Core.Protocol.Login;

/// <summary>
/// The optional patches of the PoE2 1.0.0 client copy, the ones of scripts/re/poe2/patch_position.py (smooth movement in
/// lockstep) and patch_names.py (the viewers' names over the heads), which explain each place. Here so that setting a copy
/// up needs no Python. Every place is found by its code, never by its address (a build moves them all, and the address of
/// one getter becomes another's): on a build they do not know nothing is written.
/// Seen on Steam builds 27347227, 27353744 and 27379638.
/// </summary>
public static class ClientPatches
{
    private static readonly (string Name, string Before, string Jump, string After, string Replacement)[] Movement =
    [
        ("position", "488b87a001000080b88c06000002", "741e", "488b8788010000488b4808488b8198000000488b884c040000", "9090"),
        ("echo", "ff90f801000083f801", "0f8551010000", "488b4608488b8898000000418b56282b914c040000", "909090909090"),
        ("action-lockstep", "ff90f801000083f802", "752c", "4c8b4b08498b8998000000", "eb2c"),
        ("action-distance", "ff90f801000083f801", "0f858e000000", "4c8b4b08498b8198000000", "909090909090"),
    ];

    public static void PatchMovement(byte[] image)
    {
        var writes = new List<(int At, byte[] Bytes)>();
        foreach (var (name, before, jump, after, replacement) in Movement)
        {
            byte[] lead = Hex(before), code = [.. lead, .. Hex(jump), .. Hex(after)];
            int at = image.AsSpan().IndexOf(code);
            if (at < 0 || image.AsSpan(at + 1).IndexOf(code) >= 0)
                throw new FormatException($"the {name} code is not in this client exactly once");
            writes.Add((at + lead.Length, Hex(replacement)));
        }
        foreach (var (at, bytes) in writes) bytes.CopyTo(image, at);
    }

    // patch_names.py's CODE assembled, and its calls and jumps out of itself: where each rel32 is and what it goes to.
    private const string NamesCode =
        "534883ec204889cbe8f3dde9fc4885c074254883b8f000000000741b4889d9e82ce0e9fc4885c0740e83b8e0010000000f9ec0fec0eb0231c0" +
        "4883c4205bc34889f9e8b9ffffff3c010f84fdc5cbfd4889f14889fa4438a1b2050000e937c5cbfd51524883ec284889d1e891ffffff4883c4" +
        "285a5984c074032401c348895c2408e9cf84cbfd488d96600100004d85f6744a4983bef0000000007440498d96e00000004d8b86f0000000c6" +
        "4424300141bc7ae86bff498b87980000006683b8e001000001751641bc5e6bffff4183be4401000003750641bc3da6ffffe9753bccfd";

    private const int MagicCall = 9, LifeCall = 32, ClassifyYes = 75, ClassifyBack = 93, FilterBack = 130, TextBack = 221;

    // The three places the code is entered from and the "yes" of the first; ?? is a byte that moves with the build (a jump,
    // a call). Each has to be in .text exactly once.
    private const string Classify = "4438a1b2050000 0f84???????? 488bca e8???????? 4885c0 0f84???????? 488b4f08",
        Yes = "b801000000 e9???????? 488b81a0030000 4885c0 742a 488b8870220000",
        Filter = "48895c2408 48896c2420 565741564883ec20440fb6f1488bea488b4a08",
        Text = "488d9660010000 488d45a0 483bc2 7413 48837a1807 7603 488b12";

    // A component's getter, up to the address of its name.
    private const string Getter = "48895c2418574883ec20488bf9488b49084885c97405e8????????488b47084c8d442430488d542438488b5828488d05";

    /// <summary>The copy of <paramref name="image"/> with the viewers' names; its code goes in a section of its own at the end
    /// of the file, as the room left after .text changes with each build (none in 27379638).</summary>
    public static byte[] PatchNames(byte[] image)
    {
        using var stream = new MemoryStream(image, writable: false);
        var headers = new PEHeaders(stream);
        var text = headers.SectionHeaders.First(s => s.Name == ".text");
        var body = image.AsSpan(text.PointerToRawData, Math.Min(text.VirtualSize, text.SizeOfRawData));
        int Rva(int at) => at + text.VirtualAddress;
        int One(ReadOnlySpan<byte> code, string pattern, string what) => Find(code, pattern) is [var only] ? Rva(only)
            : throw new FormatException($"the {what} code is not in this client exactly once");

        int classify = One(body, Classify, "classify"), yes = One(body, Yes, "label"), filter = One(body, Filter, "filter"),
            label = One(body, Text, "text");
        int? magic = null, life = null;
        foreach (int at in Find(body, Getter))
        {
            int after = at + Getter.Length / 2;
            string name = NameAt(image, headers, Rva(after) + 4 + BinaryPrimitives.ReadInt32LittleEndian(body[after..]));
            if (name == "ObjectMagicProperties") magic = magic is null ? Rva(at) : throw new FormatException("two ObjectMagicProperties getters");
            if (name == "Life") life = life is null ? Rva(at) : throw new FormatException("two Life getters");
        }
        if (magic is null || life is null) throw new FormatException("the component getters are not in this client");

        byte[] code = Hex(NamesCode);
        var (patched, cave) = WithSection(image, headers, code.Length);
        foreach (var (at, target) in new[] { (MagicCall, magic.Value), (LifeCall, life.Value), (ClassifyYes, yes),
                     (ClassifyBack, classify + 7), (FilterBack, filter + 5), (TextBack, label + 7) })
            BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(at), target - (cave.Rva + at + 4));
        code.CopyTo(patched, cave.File);
        // (the place, how many of its bytes the code above does instead, where in it the place jumps to).
        foreach (var (rva, length, entry) in new[] { (classify, 7, 63), (filter, 5, 97), (label, 7, 134) })
        {
            var place = patched.AsSpan(rva - text.VirtualAddress + text.PointerToRawData, length);
            place.Fill(0x90);
            place[0] = 0xe9;
            BinaryPrimitives.WriteInt32LittleEndian(place[1..], cave.Rva + entry - (rva + 5));
        }
        return patched;
    }

    // A copy of the file with one more section of code, after the last one.
    private static (byte[] Image, (int Rva, int File) At) WithSection(byte[] image, PEHeaders headers, int length)
    {
        var pe = headers.PEHeader ?? throw new FormatException("not a program");
        int count = headers.SectionHeaders.Length, entry = headers.PEHeaderStartOffset + headers.CoffHeader.SizeOfOptionalHeader + count * 40;
        if (entry + 40 > pe.SizeOfHeaders || image.AsSpan(entry, 40).IndexOfAnyExcept((byte)0) >= 0) throw new FormatException("no room for another section");
        int Up(int n, int to) => (n + to - 1) / to * to;
        int file = Up(image.Length, pe.FileAlignment), raw = Up(length, pe.FileAlignment), rva = Up(pe.SizeOfImage, pe.SectionAlignment);
        byte[] copy = new byte[file + raw];
        image.CopyTo(copy, 0);
        void Write(int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(at), value);
        ".names"u8.CopyTo(copy.AsSpan(entry));
        Write(entry + 8, length);
        Write(entry + 12, rva);
        Write(entry + 16, raw);
        Write(entry + 20, file);
        Write(entry + 36, 0x60000020);                                                                // code, execute, read
        BinaryPrimitives.WriteInt16LittleEndian(copy.AsSpan(headers.CoffHeaderStartOffset + 2), (short)(count + 1));
        Write(headers.PEHeaderStartOffset + 56, Up(rva + length, pe.SectionAlignment));               // SizeOfImage
        return (copy, (rva, file));
    }

    private static string NameAt(byte[] image, PEHeaders headers, int rva)
    {
        int section = headers.GetContainingSectionIndex(rva);
        if (section < 0) return "";
        var s = headers.SectionHeaders[section];
        int at = rva - s.VirtualAddress;
        if (at >= s.SizeOfRawData) return "";
        var bytes = image.AsSpan(s.PointerToRawData + at, Math.Min(64, s.SizeOfRawData - at));
        int end = bytes.IndexOf((byte)0);
        return end <= 0 ? "" : System.Text.Encoding.ASCII.GetString(bytes[..end]);
    }

    // Where a pattern is ("??" any byte): by its longest run of known bytes, then the rest.
    private static List<int> Find(ReadOnlySpan<byte> code, string pattern)
    {
        pattern = pattern.Replace(" ", "", StringComparison.Ordinal);
        var bytes = new byte?[pattern.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
            if (pattern.AsSpan(i * 2, 2) is not "??") bytes[i] = Convert.ToByte(pattern.Substring(i * 2, 2), 16);
        int best = 0, length = 0;
        for (int i = 0, run = 0; i < bytes.Length; i++)
        {
            run = bytes[i] is null ? 0 : run + 1;
            if (run > length) (best, length) = (i + 1 - run, run);
        }
        byte[] known = [.. bytes.Skip(best).Take(length).Select(b => b!.Value)];
        var found = new List<int>();
        for (int from = 0; code[from..].IndexOf(known) is >= 0 and var hit; from += hit + 1)
        {
            int start = from + hit - best;
            if (start < 0 || start + bytes.Length > code.Length) continue;
            int n = 0;
            while (n < bytes.Length && (bytes[n] is not { } b || code[start + n] == b)) n++;
            if (n == bytes.Length) found.Add(start);
        }
        return found;
    }

    private static byte[] Hex(string text) => Convert.FromHexString(text);
}
