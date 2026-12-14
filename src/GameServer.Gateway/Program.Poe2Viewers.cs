using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;
using ViewerCommand = GameServer.Core.Protocol.Instance.InstanceSessionPoe2.ViewerCommand;

// The stream viewers' port (Game_POE2_VIEWERS=1), loopback only: JSON messages ended by a NUL on
// 127.0.0.1:Game_POE2_VIEWER_PORT (58407).
//   {"id":1,"type":"ping"}                                             → {"id":1,"type":"pong"}
//   {"id":2,"type":"status"}                                           → {"id":2,"type":"status","game":{...}}
//   {"id":3,"type":"invoke","code":"poe2_spawn","parameters":["Death Knight","2","<viewer>"],"duration":null}
//                                                                      → {"id":3,"status":"success"}
// The viewer is the last parameter (or "viewer"), the duration is in ms in its own field. A request that cannot run yet
// (loading, paused, dead, too many monsters) waits in the session's queue and answers "success" at once.
partial class Program
{
    static readonly bool Poe2ViewersOn = Environment.GetEnvironmentVariable("Game_POE2_VIEWERS") == "1";

    static readonly object Poe2ViewerGate = new();

    /// <summary>The session in the world, the one the viewers' requests go to (a local server has one player), and the
    /// requests that arrive with nobody in the world.</summary>
    static InstanceSessionPoe2? Poe2ViewerSession;
    static readonly Queue<ViewerCommand> Poe2ViewerWaiting = new();

    // The monsters kept ready for the viewers, by variety Id: the ones that read well on a stream. Places of each kind.
    const int ViewerPlaces = 8;
    static readonly string[] ViewerMonsters =
    [
        "Knight/DeathKnight1", "BrambleHulk/BrambleHulk1", "Picts/PictBigMale", "Picts/PictMaleAxe", "Picts/PictFemaleBow",
        "FungusZombie/FungusZombieLarge", "GargoyleGolem/GargoyleGolemRed", "Ghouls/Ghoul", "Ghouls/GhoulCommander", "Wolves/RottenWolf1_",
        "Werewolves/WerewolfPack1", "Werewolves/WerewolfMoonClan1", "CorruptedEliteToothy", "CorruptedEliteBloater",
        "WraithSpookyCold", "WraithSpookyLightning", "ScarecrowBeast", "SkeletalKnight", "SkeletalReaper", "SkeletonGolemancer", "MeleeUrchin1",
        "QuillCrabBigPoison_", "BrambleMonkey1", "BloodCourtesan1", "TombStalker1", "LumberingDrownedDryOneHandAxe", "CoffinWretch1",
    ];

    /// <summary>The bosses a viewer can send, by the end of their variety Id (data/poe2/bosses.json has their fights).</summary>
    const int ViewerBossPlaces = 2;
    static readonly string[] ViewerBosses =
    [
        "SwollenMiller/SwollenMillerBoss", "Hags/UrchinHagBoss", "MudBurrower/MudBurrowerHeadBoss", "RustKing/TheRustKingBoss", "BitterGuy/BitterGuyBoss",
        "HusbandMonster/HusbandMonster", "WifeMonster/WifeMonster", "CrowBell/CrowBellBoss_", "GuillotineExecutioner/GuillotineExecutioner",
        "GargoyleBoss/ManorGargoyleBoss", "Baron/BaronBossHumanForm", "Baron/BaronBossCorruptedWolfForm", "BeehiveBehemoth/FungusBehemoth",
        "OldForest/CarnivorousPlantEaterOldForest_", "VoodooKing/VoodooKingBoss2", "HyenaMonster/RathbreakerBoss", "BlackJawSuperunique/BlackJaw",
    ];

    static readonly string[] ViewerAllyIds =
    [
        "Metadata/Monsters/Skeletons/PlayerSummoned/SkeletonWarriorPlayerSummoned",
        "Metadata/Monsters/Skeletons/PlayerSummoned/SkeletonReaverPlayerSummoned",
        "Metadata/Monsters/Skeletons/PlayerSummoned/SkeletonBrutePlayerSummoned_",
        "Metadata/Monsters/Skeletons/PlayerSummoned/SkeletonArcherPlayerSummoned",
        "Metadata/Monsters/Skeletons/PlayerSummoned/SkeletonArsonistPlayerSummoned",
        "Metadata/Monsters/Skeletons/PlayerSummoned/SkeletonFrostMagePlayerSummoned",
        "Metadata/Monsters/Skeletons/PlayerSummoned/SkeletonStormMagePlayerSummoned_",
        "Metadata/Monsters/Skeletons/PlayerSummoned/SkeletonClericPlayerSummoned_",
        "Metadata/Monsters/SkeletalConstruct/BoneConstructPlayerSummoned",
        "Metadata/Monsters/Hellhound/HellhoundPlayerSummoned",
        "Metadata/Monsters/RagingSpirit/RagingSpiritPlayerSummoned",
        "Metadata/Monsters/Zombies/PlayerSummoned/PlayerSummonedZombie_",
    ];

    static IReadOnlyList<Poe2Monster> Poe2WithViewerMonsters(string remote, IReadOnlyList<Poe2Monster> monsters, int playerLevel)
    {
        if (!Poe2ViewersOn) return monsters;
        var known = Poe2Varieties.Value.Values;
        byte level = (byte)Math.Clamp(int.TryParse(Environment.GetEnvironmentVariable("Game_POE2_VIEWER_LEVEL"), out int l) && l > 0 ? l : playerLevel, 1, 100);
        var ready = new List<Poe2Monster>();
        var notes = new List<string>();
        foreach (string part in ViewerMonsters)
        {
            string id = known.FirstOrDefault(v => v.Id.EndsWith("/" + part, StringComparison.Ordinal) || v.Id.EndsWith(part.Split('/')[^1], StringComparison.Ordinal))?.Id ?? "";
            var kind = id.Length == 0 ? null : Poe2Monsters.InArea([new(id, null, null, 0, 0, 0)], Poe2Varieties.Value, level, Poe2MonsterLevels.Value, notes).FirstOrDefault();
            if (kind is null) { notes.Add($"{part}: not available"); continue; }
            ready.AddRange(Enumerable.Repeat(kind with { Dormant = true, ViewerSlot = true }, ViewerPlaces));
        }
        int kinds = ready.Count / ViewerPlaces;
        var bosses = Poe2ViewerBosses(level, notes);
        ready.AddRange(bosses.SelectMany(b => Enumerable.Repeat(b with { Dormant = true, ViewerSlot = true, ViewerBoss = true }, ViewerBossPlaces)));
        foreach (string note in notes) Console.WriteLine($"[gateway] {remote} viewers: {note}");
        Console.WriteLine($"[gateway] {remote} viewers: level {level}, {kinds} kinds: "
            + string.Join(", ", ready.Where(m => !m.ViewerBoss).Select(k => k.Variety?.Name).Distinct())
            + $"; {bosses.Count} bosses: " + string.Join(", ", bosses.Select(b => b.Variety?.Name)));
        return [.. monsters, .. ready];
    }

    // The bosses that the server can write and has the fight of (Game_POE2_VIEWER_BOSSES: another list).
    static IReadOnlyList<Poe2Monster> Poe2ViewerBosses(byte level, List<string> notes)
    {
        if (!Poe2Bosses.Enabled) return [];
        string[] wanted = Environment.GetEnvironmentVariable("Game_POE2_VIEWER_BOSSES") is { Length: > 0 } list
            ? list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : ViewerBosses;
        var ids = wanted.Select(w => Poe2Varieties.Value.Values.FirstOrDefault(v => v.Id.EndsWith(w, StringComparison.Ordinal))?.Id).OfType<string>();
        return Poe2Monsters.InArea([.. ids.Select(id => new Poe2Areas.PlacedObject(id, null, null, 0, 0, 0))], Poe2Varieties.Value, level,
            Poe2MonsterLevels.Value, notes);
    }

    static IReadOnlyList<Poe2Monster> Poe2ViewerAllies(string remote, int playerLevel) => !Poe2ViewersOn ? []
        : [.. ViewerAllyIds.Select(id => Poe2Minion(remote, (byte)Math.Clamp(playerLevel, 1, 100), id)).OfType<Poe2Monster>()];

    // The player is in an area: what waited (in the last area's session, or with nobody playing) goes on here.
    static void Poe2ViewerEnter(InstanceSessionPoe2 session)
    {
        if (!Poe2ViewersOn) return;
        lock (Poe2ViewerGate)
        {
            var waiting = new List<ViewerCommand>(Poe2ViewerSession is { } old && old != session ? old.TakeViewerQueue() : []);
            waiting.AddRange(Poe2ViewerWaiting);
            Poe2ViewerWaiting.Clear();
            Poe2ViewerSession = session;
            foreach (var c in waiting) session.QueueViewer(c);
        }
    }

    static void Poe2ViewerLeave(InstanceSessionPoe2 session)
    {
        if (!Poe2ViewersOn) return;
        lock (Poe2ViewerGate)
        {
            if (Poe2ViewerSession != session) return;
            Poe2ViewerSession = null;
            foreach (var c in session.TakeViewerQueue()) Poe2ViewerWaiting.Enqueue(c);
        }
    }

    static void StartPoe2Viewers(CancellationToken stop)
    {
        if (!Poe2ViewersOn) return;
        int port = int.TryParse(Environment.GetEnvironmentVariable("Game_POE2_VIEWER_PORT"), out int p) ? p : 58407;
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        Console.WriteLine($"[gateway] viewers: listening on 127.0.0.1:{port}");
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try { _ = ServePoe2Viewer(await listener.AcceptTcpClientAsync(stop), stop); }
                catch (OperationCanceledException) { return; }
                catch (SocketException e) { Console.WriteLine($"[gateway] viewers: accept failed: {e.Message}"); }
            }
        }, stop);
    }

    static async Task ServePoe2Viewer(TcpClient client, CancellationToken stop)
    {
        using var _ = client;
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            var pending = new List<byte>();
            var buffer = new byte[4096];
            while (true)
            {
                int n = await stream.ReadAsync(buffer, stop);
                if (n == 0) return;
                pending.AddRange(buffer.AsSpan(0, n));
                if (pending.Count > 64 * 1024) return;
                for (int end; (end = pending.IndexOf(0)) >= 0;)
                {
                    string text = Encoding.UTF8.GetString([.. pending.Take(end)]);
                    pending.RemoveRange(0, end + 1);
                    if (text.Length == 0) continue;
                    byte[] answer = JsonSerializer.SerializeToUtf8Bytes(Poe2ViewerAnswer(text));
                    await stream.WriteAsync((byte[])[.. answer, 0], stop);
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    static Dictionary<string, object?> Poe2ViewerAnswer(string text)
    {
        int id = 0;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.TryGetProperty("id", out var i) && i.TryGetInt32(out int number)) id = number;
            string type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "invoke" : "invoke";
            if (type == "ping") return new() { ["id"] = id, ["type"] = "pong" };
            if (type == "status")
            {
                lock (Poe2ViewerGate)
                    return new() { ["id"] = id, ["type"] = "status", ["game"] = Poe2ViewerSession?.ViewerStatus(), ["waiting"] = Poe2ViewerWaiting.Count };
            }
            var (command, error) = ReadPoe2Viewer(root);
            if (command is null) return Refused(error!);
            lock (Poe2ViewerGate)
            {
                if (Poe2ViewerSession is { } session)
                {
                    if (!session.QueueViewer(command)) return Refused("queue full");
                }
                else if (Poe2ViewerWaiting.Count >= InstanceSessionPoe2.ViewerQueueLimit) return Refused("queue full");
                else Poe2ViewerWaiting.Enqueue(command);
            }
            Console.WriteLine($"[gateway] viewers: {command.Code} {command.Choice} {command.Amount} {command.Seconds:0.#}s");
            return new() { ["id"] = id, ["status"] = "success" };
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return Refused(e.Message); }

        Dictionary<string, object?> Refused(string reason)
        {
            Console.WriteLine($"[gateway] viewers: refused: {reason}");
            return new() { ["id"] = id, ["status"] = "error", ["reason"] = reason };
        }
    }

    // Codes whose first parameter names something (a monster, an ally, an item).
    static readonly HashSet<string> ViewerChoices = ["spawn", "spawn_boss", "spawn_ally", "item"];

    static (ViewerCommand? Command, string? Error) ReadPoe2Viewer(JsonElement root)
    {
        string code = root.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
        if (code.StartsWith("poe2_", StringComparison.Ordinal)) code = code[5..];
        // One code per monster ("spawn_death_knight", "boss_the_devourer", "ally_skeletal_reaver"): its name is in the code.
        string? named = null;
        if (!InstanceSessionPoe2.ViewerCodes.Contains(code))
            foreach (var (prefix, to) in new[] { ("spawn_", "spawn"), ("boss_", "spawn_boss"), ("ally_", "spawn_ally"), ("item_", "item") })
                if (code.StartsWith(prefix, StringComparison.Ordinal)) { (named, code) = (code[prefix.Length..].Replace('_', ' '), to); break; }
        if (!InstanceSessionPoe2.ViewerCodes.Contains(code)) return (null, $"unknown command {code}");
        var values = root.TryGetProperty("parameters", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()).ToList() : [];
        string viewer = values.Count > 0 ? values[^1].Trim() : "";
        if (values.Count > 0) values.RemoveAt(values.Count - 1);
        if (viewer.Length == 0 && root.TryGetProperty("viewer", out var v2)) viewer = v2.GetString()?.Trim() ?? "";
        // The client draws the name on one line of the life bar: control characters out, at most 28 characters.
        viewer = new string([.. viewer.Where(ch => !char.IsControl(ch) && ch is not ('<' or '>' or '{' or '}'))]).Trim();
        if (viewer.Length > 28) viewer = viewer[..27] + "…";
        if (viewer.Length == 0) viewer = "Viewer";
        string? choice = named;
        if (named is null && ViewerChoices.Contains(code) && values.Count > 0)
        {
            choice = values[0].Trim();
            values.RemoveAt(0);
            if (choice.Length == 0 || choice.Equals("random", StringComparison.OrdinalIgnoreCase)) choice = null;
        }
        int amount = values.Count > 0 && double.TryParse(values[0], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double a) ? (int)Math.Clamp(a, 0, 1_000_000) : 0;
        double seconds = root.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() / 1000 : 0;
        return (new ViewerCommand(code, viewer, choice, amount, seconds), null);
    }
}
