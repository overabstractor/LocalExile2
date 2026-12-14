namespace GameServer.Core.Protocol;

/// <summary>
/// The PoE2 client build being served. Default: 0.5.5f to Steam build 26744644 (0.5.5h). Game_POE2_BUILD=1.0 serves
/// PoE2 1.0.0 (Steam build 27347227, exe sha256 27094115…), whose message ids moved: found by matching each message
/// reader's fingerprint between both builds (111 of 116 instance readers are unchanged).
/// </summary>
public static class Poe2Build
{
    public static readonly bool Is100 = Environment.GetEnvironmentVariable("Game_POE2_BUILD") == "1.0";

    /// <summary>1.0.0 inserted two login ids between 0x05 and 0x0b: every later id is 2 higher (0x13 → 0x15,
    /// 0x14 → 0x16, 0x1b → 0x1d; the client's character list request 0x18 came as 0x1a).</summary>
    private const ushort LoginFrom = 0x06, LoginShift = 2;

    /// <summary>1.0.0's Life component (reader 0x1421e4dd0) has a seventh pool, a short one (14 bytes) at +0x2e0, after
    /// rage; the two long ones after it moved to +0x330 and +0x380. Every object sends it empty.</summary>
    public static int LifeExtra => Is100 ? 14 : 0;

    /// <summary>1.0.0's shift of the plaintext opening (0x0e, 0x0f) and its answer 0x11, seen live: 5.</summary>
    public static ushort Opening(ushort id) => Is100 ? (ushort)(id + 5) : id;

    public static ushort LoginToWire(ushort id) => Is100 && id >= LoginFrom ? (ushort)(id + LoginShift) : id;

    public static ushort LoginFromWire(ushort wire) =>
        Is100 && wire >= LoginFrom + LoginShift ? (ushort)(wire - LoginShift) : wire;
}
