using Mmorpg.Dungn.Bundle;
using Mmorpg.Dungn.Checks;
using Mmorpg.Dungn.Dress;
using Mmorpg.Dungn.Graph;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Params;
using Mmorpg.Dungn.Raster;
using Mmorpg.Dungn.Tiles;
using Mmorpg.Dungn.Walk;
using NUnit.Framework;

namespace Mmorpg.Dungn.Tests;

public class DressTests
{
    private static GenerationResult Gen(ulong seed, string preset, string theme = "keep", double compactness = 0) =>
        DungeonGenerator.Generate(seed, new DungeonParams { Preset = preset, Theme = theme, Compactness = compactness }, new PlaceholderTileSource());

    private static readonly object[] Cases =
    [
        new object[] { "small", "keep", 0.0 }, new object[] { "medium", "mine", 0.0 }, new object[] { "large", "quarters", 0.0 },
        new object[] { "large", "keep", 1.0 },
    ];

    /// <summary>T1 slice of the M4 acceptance run: every check, dressed, over themes and compactness.</summary>
    [TestCaseSource(nameof(Cases))]
    public void TenSeeds_Dressed_PassEveryCheck(string preset, string theme, double compactness)
    {
        for (ulong seed = 1; seed <= 10; seed++)
        {
            GenerationResult r = Gen(seed, preset, theme, compactness);
            Assert.That(r.Layout.Success, Is.True, $"{preset}/{theme}/{compactness} seed {seed}: layout");
            Assert.That(r.Gaps, Is.Empty, $"{preset}/{theme}/{compactness} seed {seed}: gaps");
            Assert.That(r.Issues, Is.Empty, $"{preset}/{theme}/{compactness} seed {seed}: {string.Join("; ", r.Issues.Select(i => $"{i.Code} {i.Detail}"))}");
            Assert.That(r.FreeCount, Is.GreaterThan(0));
        }
    }

    [Test]
    public void ThemeSwitch_ChangesPieces_NotLayout()
    {
        GenerationResult keep = Gen(12, "medium", "keep");
        GenerationResult mine = Gen(12, "medium", "mine");
        Assert.That(System.Text.Json.JsonSerializer.Serialize(mine.Manifest.Rooms), Is.EqualTo(System.Text.Json.JsonSerializer.Serialize(keep.Manifest.Rooms)));
        Assert.That(System.Text.Json.JsonSerializer.Serialize(mine.Manifest.Doors), Is.EqualTo(System.Text.Json.JsonSerializer.Serialize(keep.Manifest.Doors)));
        var keepIds = keep.Manifest.Assets.Select(a => a.Id).ToHashSet();
        var mineIds = mine.Manifest.Assets.Select(a => a.Id).ToHashSet();
        Assert.That(mineIds, Does.Contain("ph.floor_dirt"));
        Assert.That(keepIds, Does.Not.Contain("ph.floor_dirt"));
    }

    [Test]
    public void Compactness_Packs_SameSeeds_Denser()
    {
        double loose = 0;
        double tight = 0;
        for (ulong seed = 1; seed <= 10; seed++)
        {
            loose += Gen(seed, "medium").Layout.Density;
            tight += Gen(seed, "medium", compactness: 1).Layout.Density;
        }

        Assert.That(tight, Is.GreaterThan(loose * 1.4), $"density loose {loose / 10:F3}, tight {tight / 10:F3}");
    }

    [Test]
    public void Markers_EveryRoleGetsItsMarkers_TiersFollowTheGraph()
    {
        for (ulong seed = 1; seed <= 10; seed++)
        {
            GenerationResult r = Gen(seed, "large");
            DungeonManifest m = r.Manifest;
            Assert.That(m.Markers.Count(x => x.Type == "entrance"), Is.EqualTo(1));
            Assert.That(m.Markers.Count(x => x.Type == "exit"), Is.EqualTo(1));
            Assert.That(m.Markers.Count(x => x.Type == "boss"), Is.EqualTo(1), $"seed {seed}");
            Assert.That(m.Markers.Count(x => x.Type == "key"), Is.EqualTo(m.Graph.Nodes.Count(n => n.KeyId != 0)));
            Assert.That(m.Markers.Count(x => x.Type == "lock"), Is.EqualTo(m.Graph.Edges.Count(e => e.Kind == "lock")));
            Assert.That(m.Markers.Count(x => x.Type == "loot"), Is.GreaterThan(0));

            foreach (RoomInfo room in m.Rooms.Where(x => x.Role is "guard" or "boss"))
            {
                int cells = room.Rows.Sum(row => row[2] - row[1] + 1);
                int expected = MarkerPlacer.SpawnCount(Enum.Parse<RoomRole>(room.Role, true), cells);
                int got = m.Markers.Count(x => x.Room == room.Id && x.Type is "spawn" or "boss");
                Assert.That(got, Is.InRange(1, expected), $"seed {seed} room {room.Id} {room.Role}");
            }

            foreach (MarkerInfo loot in m.Markers.Where(x => x.Type == "loot"))
            {
                GraphNodeInfo node = m.Graph.Nodes.Single(n => n.Id == loot.Room);
                Assert.That(loot.Tier, Is.EqualTo(node.Tier + (node.Role == "secret" ? 1 : 0)));
            }

            List<MarkerInfo> encounters = m.Markers.Where(x => x.Type == "encounter").ToList();
            Assert.That(encounters, Is.Not.Empty, $"seed {seed}: large always has guard and boss rooms");
            Assert.That(encounters.All(x => x.Extent is { Length: 3 }), Is.True);
        }
    }

    [Test]
    public void SpawnMarkers_StandOnFreeWalkCells()
    {
        GenerationResult r = Gen(5, "large");
        WalkGrid walk = WalkCodec.Decode(r.WalkBin);
        foreach (MarkerInfo m in r.Manifest.Markers.Where(x => x.Type is "spawn" or "boss" or "entrance" or "exit" or "key"))
        {
            WalkLevel w = walk.Levels[m.Level];
            int x = (int)Math.Floor(m.Position[0] / 0.5);
            int z = (int)Math.Floor(m.Position[2] / 0.5);
            Assert.That(w.Flags[z * w.Width + x].HasFlag(WalkFlags.Walkable), Is.True, $"{m.Type} room {m.Room}");
        }
    }

    [Test]
    public void Torches_HaveLights_AndFreePieces_RoundTrip()
    {
        GenerationResult r = Gen(5, "medium");
        (_, _, _, List<FreePiece> free) = TilesCodec.Decode(r.TilesBin);
        int torches = free.Count(p => r.Manifest.Assets[p.Asset].Id == "ph.torch_mounted");
        Assert.That(torches, Is.GreaterThan(0));
        Assert.That(r.Manifest.Lights, Has.Count.EqualTo(torches + free.Count(p => r.Manifest.Assets[p.Asset].Id == "ph.candle_triple")));
        Assert.That(free, Has.Count.EqualTo(r.FreeCount));
    }

    // Non-vacuous: each dressing check fires on a piece moved to violate it.

    private static (DungeonLayout Layout, WalkGrid Walk, AssetTable Assets, List<FreePiece> Pieces) Dressed(ulong seed)
    {
        MissionGraph g = GraphGenerator.Generate(seed, GraphPreset.Medium);
        DungeonLayout layout = LayoutGenerator.Generate(seed, g).Layout;
        LevelGrid[] grids = Rasterizer.Rasterize(layout);
        WalkGrid walk = WalkGridBuilder.Build(grids, layout.Stairs, 0.05);
        var assets = new AssetTable();
        DressResult d = Dresser.Dress(seed, "keep", layout, grids, walk, new PlaceholderTileSource(), assets, 0.05);
        return (layout, walk, assets, d.Pieces);
    }

    [Test]
    public void DressingChecks_FlagOverlap_Wall_AndDoorZone()
    {
        (DungeonLayout layout, WalkGrid walk, AssetTable assets, List<FreePiece> pieces) = Dressed(6);
        Assert.That(DressingChecks.Run(layout, walk, pieces, assets), Is.Empty);

        List<FreePiece> props = pieces.Where(p => (p.Flags & (byte)FreeFlags.Mount) == 0).ToList();
        FreePiece a = props[0];
        Assert.That(DressingChecks.Run(layout, walk, [.. pieces, a], assets).Select(i => i.Code), Has.Member("prop-overlap"));

        // Into the void: far outside any room.
        Assert.That(DressingChecks.Run(layout, walk, [a with { X = 1f, Z = 1f }], assets).Select(i => i.Code), Has.Member("prop-in-wall"));

        // Onto a door: centre of the first door's opening, on its own side.
        Door d = layout.Doors[0];
        (int di, int dj) = Dirs.Step(d.Side);
        float x = (float)((d.I + 0.5) * 4 + di * 1.5);
        float z = (float)((d.J + 0.5) * 4 + dj * 1.5);
        Assert.That(DressingChecks.Run(layout, walk, [a with { X = x, Y = (float)(-d.Level * 4 + 0.05), Z = z }], assets).Select(i => i.Code), Has.Member("door-clearance"));
    }
}
