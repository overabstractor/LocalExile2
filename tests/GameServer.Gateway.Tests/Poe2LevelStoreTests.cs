using GameServer.Data.Terrain.Generation;

namespace GameServer.Gateway.Tests;

// The generated levels kept on disk (Poe2LevelStore): read back whole, generated once per install, thrown away with the game version.
public class Poe2LevelStoreTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("poe2store").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    const string Room = "Metadata/Terrain/Rooms/Entrance_1.arm";

    static Poe2Level Level(string area, uint seed) =>
        new(area, seed, 3, 2, [5, 5, 0, 1, 2, 0], [new("Metadata/Waypoint", "w.ao", null, 2, 1, 0.1f, -9.438f)], [new(Room, 1, 2, 3, 4, 5)],
            new Dictionary<string, Poe2Entrance> { [Room] = new(1, FromName: true) }, 7, 3, ["a note"])
        {
            Points = [new("mapboss", 4, 5, 1.5f, Room)], RoomTags = new Dictionary<string, string> { [Room] = "A1" },
            EntranceSets = new Dictionary<string, Poe2EntranceSet> { [Room] = new([1, 3], [2]) },
            QuestTiles = [new("Metadata/Quest", null, null, 1, 1, 0)], TileNpcs = [new("Metadata/Npc", "n.ao", null, 1, 0, 0)],
        };

    [Fact]
    public void A_level_is_read_back_as_it_was()
    {
        var store = new Poe2LevelStore(_root, "v1");
        var level = Level("G1_2", 1);
        store.Write(level);

        var read = new Poe2LevelStore(_root, "v1").Read("G1_2", 1)!;

        Assert.Equal(level.Walk, read.Walk);
        Assert.Equal(level.Objects, read.Objects);
        Assert.Equal(level.Rooms, read.Rooms);
        Assert.Equal((level.TileHash, level.Doodads, level.Width, level.Height), (read.TileHash, read.Doodads, read.Width, read.Height));
        Assert.Equal(level.Points, read.Points);
        Assert.Equal(level.QuestTiles, read.QuestTiles);
        Assert.Equal(level.TileNpcs, read.TileNpcs);
        Assert.Equal(new Poe2Entrance(1, true), read.Entrances[Room.ToUpperInvariant()]);
        Assert.Equal("A1", read.RoomTags[Room.ToLowerInvariant()]);
        Assert.Equal([1, 3], read.EntranceSets[Room].Enabled);
        Assert.Null(store.Read("G1_2", 2));
    }

    [Fact]
    public void Another_version_starts_again_and_a_broken_file_is_no_level()
    {
        new Poe2LevelStore(_root, "v1").Write(Level("G1_2", 1));
        var store = new Poe2LevelStore(_root, "v2");
        Assert.False(store.Has("G1_2", 1));
        Assert.Equal("v2", Path.GetFileName(Assert.Single(Directory.GetDirectories(_root))));

        store.Write(Level("G1_2", 1));
        File.WriteAllBytes(Directory.GetFiles(Path.Combine(_root, "v2")).Single(), [1, 2, 3]);
        Assert.Null(store.Read("G1_2", 1));
    }

    [Fact]
    public async Task A_stored_level_is_not_generated_again_and_the_next_ones_are_made_ahead()
    {
        var generated = new List<string>();
        ServerLevelsPoe2 Levels() => new(ServerLevelsPoe2.Mode.Fallback, _root, (a, s) => { lock (generated) generated.Add(a); return Level(a, s); },
            _ => { }, new(() => new Poe2LevelStore(Path.Combine(_root, "cache"), "v1")));

        var first = Levels();
        first.Prepare(["G1_4", "G1_2", "G1_4"]);
        var waited = await first.Load("G1_2", 1);
        Assert.Equal("generated", waited.Source);
        Assert.True(SpinWait.SpinUntil(() => new Poe2LevelStore(Path.Combine(_root, "cache"), "v1").Has("G1_4", 1), TimeSpan.FromSeconds(10)));

        var later = await Levels().Load("G1_4", 1);

        Assert.Equal([5, 5, 0, 1, 2, 0], later.Cells!);
        lock (generated) Assert.Equal(["G1_2", "G1_4"], generated.Order());
    }
}
