namespace GameServer.Data.Terrain.Generation;

/// <summary>PoE2's game data for the generator (Steam build 26744644, 0.5.5f tables). The terrain files' formats are
/// PoE1 3.29.3b's (graph version 25, the same .tsi / .arm / .tdt / .et / .gt / .gft / .tst / .rs readers); the tables
/// differ: they sit under <c>Data/Balance/</c> and their rows are laid out otherwise. Offsets below are the community
/// schema's (data/schema/schema.min.json, validFor 2), each checked against the Act 1 rows. The PoE2 client's RNG seeding
/// (0x141faad90, from the entry 0x14200d7c0) turns randomness off for row +0x12a or area type 0x29.</summary>
public static class Poe2Data
{
    /// <summary>The default topology variant: every Act 1 PoE2 topology without its own variant has 57 (PoE1: 60);
    /// Clearfell's base graphs have 1 and its league graphs 54.</summary>
    public const int DefaultVariant = 58;   // 1.0.0 (0.5.5h: 57)

    /// <summary>"Data/X.datc64" (the PoE1 port's table paths) → PoE2's "Data/Balance/X.datc64"; any other path as is.</summary>
    public static string Path(string path) =>
        path.StartsWith("Data/", StringComparison.OrdinalIgnoreCase) && path.IndexOf('/', 5) < 0
            && path.EndsWith(".datc64", StringComparison.OrdinalIgnoreCase)
            ? "Data/Balance/" + path[5..]
            : path;

    // WorldAreas (row 0x2e0): +0 Id, +0x14 IsTown, +0x2a HASH16, +0x60 Topologies (foreign rows), +0xdc IsMapArea,
    // +0x12a IsHideout (PoE1's +0x14e), +0x1b4 the area type (PoE1's +0x1e4, just before EnvironmentsKey in both: towns 1,
    // campaign areas 2, hideouts 3, Sanctum 0x1d, G_login 0x20, world maps 0x21, atlas hideouts 0x29), +0x20e
    // LeagueChances (PoE1 +0x22a). No TSIFile
    // string (PoE2's only strings are Id, Name and the description +0x286) and no Labyrinth flags.
    const int AreaIsTown = 0x14, AreaHash16 = 0x2a, AreaTopologies = 0x60, AreaIsMap = 0xdc, AreaIsHideout = 0x12a,
        AreaType = 0x1b4, AreaLeagueChances = 0x20e;

    // Topologies (row 0x44): +0 Id, +8 graph, +0x10..+0x18 three i32, +0x1c an i32 list new in PoE2 (side codes of the
    // graph's exits: felling_N_E_S → [2, 1, 0], N 2 E 1 S 0 W 3), +0x2c the orientations (PoE1 +0x1c), +0x3c i32 (85),
    // +0x40 the variant (PoE1 +0x2c).
    const int TopologyGraph = 8, TopologyOrientations = 0x2c, TopologyVariant = 0x40;

    /// <summary>The area's row as <see cref="AreaInfo.Load"/> reads PoE1's. <paramref name="read"/> takes PoE1-style
    /// "Data/X.datc64" paths (<see cref="Path"/> is applied here too). League chances, CoreLeagues and Hideouts are not
    /// read: their PoE2 layouts differ from the byte offsets <see cref="ExtraTerrainFeatures"/> quotes, so the area
    /// rolls no feature until those rolls are mapped in the PoE2 client.</summary>
    public static AreaInfo LoadArea(Func<string, byte[]?> read, string areaId, int level)
    {
        RawDat Dat(string name) => new(read(Path($"Data/{name}.datc64")) ?? throw new FileNotFoundException($"Data/Balance/{name}.datc64"));
        var areas = Dat("WorldAreas");
        var topologies = Dat("Topologies");
        int row = areas.Find(r => areas.String(r, 0) == areaId);
        if (row < 0) throw new ArgumentException($"no WorldAreas row {areaId}");
        List<TopologyInfo> Tops(int r) => areas.RefList(r, AreaTopologies)
            .Select(t => new TopologyInfo(topologies.String(t, TopologyGraph), topologies.I32List(t, TopologyOrientations),
                topologies.I32(t, TopologyVariant))).ToList();
        return new AreaInfo(areaId, areas.Bool(row, AreaIsTown), Tops(row), areas.Bool(row, AreaIsHideout) || areas.I32(row, AreaType) == 0x29, areas.U16(row, AreaHash16),
            areas.Bool(row, AreaIsMap), areas.I32(row, AreaType), level,
            SubArea: id => areas.Find(r => areas.String(r, 0) == id) is var r and >= 0 ? Tops(r) : null,
            SubAreaRow: r => r < areas.Count ? Tops(r) : null)
        { DefaultVariant = DefaultVariant };
    }

    /// <summary>The area's WorldAreaLeagueChances row (+0x20e), -1 for none; for the feature-roll port.</summary>
    public static int LeagueChancesRow(Func<string, byte[]?> read, string areaId)
    {
        var areas = new RawDat(read(Path("Data/WorldAreas.datc64")) ?? throw new FileNotFoundException("Data/Balance/WorldAreas.datc64"));
        int row = areas.Find(r => areas.String(r, 0) == areaId);
        return row < 0 ? -1 : areas.Ref(row, AreaLeagueChances);
    }
}
