using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace GameServer.Core.Protocol.Login;

/// <summary>
/// The optional patches of the PoE2 1.0.0 client copy, the ones of scripts/re/poe2/patch_position.py (smooth movement in
/// lockstep) and patch_names.py (the viewers' names over the heads), which explain each place. Here so that setting a copy
/// up needs no Python. Every original byte is checked: on a build they do not know nothing is written.
/// Seen on Steam builds 27347227 and 27353744.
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

    private static readonly (int At, int Target)[] NamesOut =
        [(9, 0x1c24e0), (32, 0x1c2730), (75, 0xfe0d2c), (93, 0xfe0c78), (130, 0xfdcc35), (221, 0xfe8336)];

    // (the place, its bytes, where in the code above it jumps to).
    private static readonly (int Rva, string Old, int Entry)[] NamesIn =
        [(0xfe0c71, "4438a1b2050000", 63), (0xfdcc30, "48895c2408", 97), (0xfe832f, "488d9660010000", 134)];

    public static void PatchNames(byte[] image)
    {
        using var stream = new MemoryStream(image, writable: false);
        var text = new PEHeaders(stream).SectionHeaders.First(s => s.Name == ".text");
        int File(int rva) => rva - text.VirtualAddress + text.PointerToRawData;

        // In the padding after the last function of .text, on a 16-byte line.
        int cave = (text.VirtualAddress + text.VirtualSize + 15) & ~15;
        byte[] code = Hex(NamesCode);
        if (cave - text.VirtualAddress + code.Length > text.SizeOfRawData) throw new FormatException("no room after .text for the names' code");
        if (image.AsSpan(File(cave), code.Length).IndexOfAnyExcept((byte)0) >= 0) throw new FormatException("the padding after .text is not empty");
        foreach (var (rva, old, _) in NamesIn)
            if (!image.AsSpan(File(rva)).StartsWith(Hex(old))) throw new FormatException($"unexpected code at 0x{rva:x}");
        if (!image.AsSpan(File(0x1c24e0), 23).SequenceEqual(image.AsSpan(File(0x1c2730), 23))) throw new FormatException("the component getters moved");

        foreach (var (at, target) in NamesOut) BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(at), target - (cave + at + 4));
        code.CopyTo(image, File(cave));
        foreach (var (rva, old, entry) in NamesIn)
        {
            var place = image.AsSpan(File(rva), old.Length / 2);
            place.Fill(0x90);
            place[0] = 0xe9;
            BinaryPrimitives.WriteInt32LittleEndian(place[1..], cave + entry - (rva + 5));
        }
    }

    private static byte[] Hex(string text) => Convert.FromHexString(text);
}
