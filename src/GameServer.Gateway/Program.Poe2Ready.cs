using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using GameServer.Core.World;

// What a PoE2 Gateway does ahead of the player, so that nothing is loaded for the first time while he waits or fights.
partial class Program
{
    /// <summary>The game takes every core it can get: the server's frames go before it (its own work is a few percent of one
    /// core) and the collector does not stop them for a full collection. Levels made ahead run behind everything
    /// (ServerLevelsPoe2.Prepare). Game_POE2_PRIORITY=0 leaves the process as it was started.</summary>
    static void Poe2RunFirst()
    {
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("Game_POE2_PRIORITY") == "0") return;
        try
        {
            using var own = Process.GetCurrentProcess();
            own.PriorityClass = ProcessPriorityClass.AboveNormal;
        }
        catch (System.ComponentModel.Win32Exception e) { Console.WriteLine($"[gateway] priority not raised: {e.Message}"); }
    }

    /// <summary>Loads the tables an entering client needs and the level it starts in, in the background while the game
    /// itself is still starting.</summary>
    static void Poe2GetReady()
    {
        _ = Task.Run(() =>
        {
            var clock = Stopwatch.StartNew();
            Action[] tables =
            [
                () => _ = Poe2Varieties.Value, () => _ = Poe2MonsterLevels.Value, () => _ = Poe2ItemTypes.Value, () => _ = Poe2Packs.Value,
                () => _ = Poe2ObjectTypes.Value, () => _ = Poe2MonsterSkillTable.Value, () => _ = Poe2MonsterMods.Value, () => _ = Poe2QuestTables.Value,
                () => _ = Poe2PassiveNodes.Value, () => _ = Poe2PassiveTreeTable.Value, () => _ = Poe2GemTable.Value, () => _ = Poe2BuffTable.Value,
                () => _ = Poe2ModTable.Value, () => _ = Poe2StashLayoutTable.Value, () => _ = Poe2MtxTable.Value, () => _ = Poe2BundleTable.Value,
                () => _ = Poe2MysteryBoxTable.Value, () => _ = Poe2ChestTable.Value, () => _ = Poe2Emerges.Value, () => _ = Poe2Uniques.Current,
                () => { if (Poe2Bosses.Enabled) _ = Poe2BossTable.Value; },
                () => { if (Poe2AnimationClips.Enabled) _ = Poe2AnimationClips.Shared; },
                () => _ = Poe2PlayerClips.Shared,
            ];
            foreach (var load in tables)
                try { load(); }
                catch (Exception e) { Console.WriteLine($"[gateway] a table did not load ahead: {e.GetType().Name}: {e.Message}"); }
            Console.WriteLine($"[gateway] PoE2 tables ready in {clock.ElapsedMilliseconds} ms");
        });
        string start = ushort.TryParse(Environment.GetEnvironmentVariable("Game_POE2_START_AREA"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort hash)
            && Poe2Areas.ByHash(hash) is { } area ? area.Id : "G1_town";
        ServerLevelsPoe2.Shared.Prepare(new[] { start, "G1_town" }.Distinct());
    }

    /// <summary>The player is in <paramref name="area"/>: the levels its exits lead to are made before he gets
    /// there.</summary>
    static void Poe2PrepareNext(ushort area)
    {
        if (Poe2Areas.ByHash(area) is { } here) ServerLevelsPoe2.Shared.Prepare(here.Connections.Distinct());
    }
}
