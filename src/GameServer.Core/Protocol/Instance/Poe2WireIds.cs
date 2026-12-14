using System.Buffers.Binary;
using System.Globalization;

namespace GameServer.Core.Protocol.Instance;

/// <summary>
/// The instance message ids of the client build in use, as shifts from the ids this code is written with: PoE2 0.5.5e's,
/// the ones in PORTING-POE2.md. A game update inserts message ids, which moves every id above them up while the
/// messages themselves keep their layouts (PORTING-POE2.md, wave 36). An entry (From, Delta) says that the ids from
/// <c>From</c> up, until the next entry, are <c>Delta</c> higher on the wire. Applied where bytes leave and arrive, so
/// the rest of the code keeps one numbering.
/// </summary>
public sealed class Poe2WireIds
{
    /// <summary>Wire ids are the code's ids (PoE2 0.5.5e).</summary>
    public static readonly Poe2WireIds Identity = new([]);

    /// <summary>PoE2 0.5.5f: three ids were inserted between 0x2e8 and 0x2f1, so the world group (change area 0x2f1,
    /// the frames 0x2f4 / 0x2f5, create object 0x2f7, ...) and everything above it are 3 higher. Seen live for 0x2f1,
    /// 0x2f4, 0x2f5, 0x2f7, 0x2f9, 0x324 and the client's 0x355 and 0x357; ids up to 0x2e8 did not move. Where exactly
    /// the three sit below 0x2f1 is not known: no id of 0x2e9–0x2f0 is used.</summary>
    public static readonly Poe2WireIds Client055f = new([(0x2f1, 3)]);

    /// <summary>PoE2 1.0.0 (Steam build 27347227): the readers' fingerprints (111 of 116 unchanged), the shape of the
    /// messages sent here (0x5a → 0x65, 0xe8 → 0xf6, 0x14a → 0x15c, 0x14e → 0x160, 0x2db → 0x2fc) and what the client
    /// sends on entering (0xbc, 0x13d, 0x14c, 0x17a, 0x23d, 0x357). Where a shift starts between two known ids is a guess (0xa3 is 13 higher, seen live):
    /// 0x10b, 0x230, 0x2bb and 0x340 are (logs/diag/comprobar.py runs the client's readers on the
    /// server's messages: all the ids sent consume their whole body). The buy 0xa9 came as 0xb8: two ids were added before
    /// it and the two after 0xaa, 0xab and 0xac, are gone (0xad is 13 higher again).</summary>
    public static readonly Poe2WireIds Client100 = new([(0x0e, 5), (0x55, 11), (0x96, 12), (0xa2, 13), (0xa9, 15), (0xab, 13), (0xe8, 14), (0x10b, 18),
        (0x1c9, 19), (0x1d8, 21), (0x1fc, 24), (0x1ff, 25), (0x221, 27), (0x230, 28), (0x26f, 32), (0x2bb, 33), (0x2f1, 36), (0x30e, 38),
        (0x316, 39), (0x318, 45), (0x340, 47)], removals: true);

    private readonly (ushort From, int Delta)[] _shifts;

    public Poe2WireIds(IEnumerable<(ushort From, int Delta)> shifts, bool removals = false)
    {
        _shifts = [.. shifts.OrderBy(s => s.From)];
        for (int i = 0; i < _shifts.Length; i++)
        {
            int previous = i == 0 ? 0 : _shifts[i - 1].Delta;
            if (_shifts[i].Delta < previous && !removals || (i > 0 && _shifts[i].From == _shifts[i - 1].From))
                throw new ArgumentException("id shifts must grow with the id: an update only inserts ids", nameof(shifts));
        }
    }

    /// <summary>Parses "9b:1,2f0:6": hexadecimal first id, decimal shift.</summary>
    public static Poe2WireIds Parse(string text) =>
        new(text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(part =>
        {
            string[] pair = part.Split(':');
            if (pair.Length != 2) throw new FormatException($"id shift '{part}' is not <hex id>:<shift>");
            return (ushort.Parse(pair[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                int.Parse(pair[1], CultureInfo.InvariantCulture));
        }));

    /// <summary>The id the client knows this message by.</summary>
    public ushort ToWire(ushort id)
    {
        int delta = 0;
        foreach (var (from, shift) in _shifts)
        {
            if (id < from) break;
            delta = shift;
        }
        return (ushort)(id + delta);
    }

    /// <summary>The code's id for a client id; false for an id the update added, which the code has no number for.</summary>
    public bool TryFromWire(ushort wire, out ushort id)
    {
        int from = 0, delta = 0;
        for (int i = 0; i <= _shifts.Length; i++)
        {
            int end = i < _shifts.Length ? _shifts[i].From : 0x10000;
            if (wire - delta >= from && wire - delta < end)
            {
                id = (ushort)(wire - delta);
                return true;
            }
            if (i < _shifts.Length) (from, delta) = _shifts[i];
        }
        id = 0;
        return false;
    }

    /// <summary>A copy of an outgoing buffer with its id as the client knows it. A buffer made of several messages of
    /// <paramref name="each"/> bytes gets every one's id rewritten.</summary>
    public byte[] ToWire(ReadOnlySpan<byte> message, int each = 0)
    {
        byte[] wire = message.ToArray();
        int step = each > 0 ? each : Math.Max(wire.Length, 2);
        for (int at = 0; at + 2 <= wire.Length; at += step)
            BinaryPrimitives.WriteUInt16BigEndian(wire.AsSpan(at), ToWire(BinaryPrimitives.ReadUInt16BigEndian(wire.AsSpan(at))));
        return wire;
    }
}
