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
        // Every torch and candle emits; light shafts (colour 2) come from broken ceilings, never more than one per room.
        Assert.That(r.Manifest.Lights.Count(l => l.Colour != 2), Is.EqualTo(torches + free.Count(p => r.Manifest.Assets[p.Asset].Id == "ph.candle_triple")));
        Assert.That(r.Manifest.Lights.Count(l => l.Colour == 2), Is.LessThanOrEqualTo(r.Manifest.Rooms.Count));
        Assert.That(free, Has.Count.EqualTo(r.FreeCount));
    }

    [Test]
    public void TorchLights_StandOffTheWall_InFrontOfTheirFlame()
    {
        GenerationResult r = Gen(5, "medium");
        (_, _, _, List<FreePiece> free) = TilesCodec.Decode(r.TilesBin);

        int checkedTorches = 0;
        foreach (FreePiece t in free.Where(p => r.Manifest.Assets[p.Asset].Id == "ph.torch_mounted"))
        {
            // Local +Z (front, into the room) in world: (sin, cos) of rot·90°.
            double fx = t.Rot switch { 1 => 1, 3 => -1, _ => 0 };
            double fz = t.Rot switch { 0 => 1, 2 => -1, _ => 0 };
            LightInfo light = r.Manifest.Lights.Where(l => l.Colour == 0)
                .MinBy(l => Math.Pow(l.Position[0] - t.X, 2) + Math.Pow(l.Position[2] - t.Z, 2));
            double ahead = (light.Position[0] - t.X) * fx + (light.Position[2] - t.Z) * fz;
            // The placeholder flame is 0.4 m in front of the mount; the light a further standoff out.
            Assert.That(ahead, Is.EqualTo(0.4 + Dresser.MountLightStandoffM).Within(1e-4), $"torch at ({t.X}, {t.Z}) rot {t.Rot}");
            checkedTorches++;
        }

        Assert.That(checkedTorches, Is.GreaterThan(0));
    }

    [Test]
    public void Tableware_SitsOnItsTable_AndEveryWallHasATorchNearby()
    {
        int onTop = 0;
        for (ulong seed = 1; seed <= 4; seed++)
        {
            GenerationResult r = Gen(seed, "large");
            Assert.That(r.Issues, Is.Empty);
            (_, _, _, List<FreePiece> free) = TilesCodec.Decode(r.TilesBin);
            FreePiece[] tables = [.. free.Where(p => r.Manifest.Assets[p.Asset].Id is "ph.table_medium" or "ph.table_long")];
            foreach (FreePiece w in free.Where(p => (p.Flags & (byte)FreeFlags.OnTop) != 0))
            {
                // On a table of its room: within its (rotation-agnostic) half extent, at its top (1 m).
                Assert.That(tables.Any(t => t.Room == w.Room && Math.Abs(t.X - w.X) <= 2.0 && Math.Abs(t.Z - w.Z) <= 2.0
                    && Math.Abs(w.Y - (t.Y + 1.0)) < 1e-3), Is.True, $"seed {seed}: tableware at ({w.X}, {w.Z}) has no table under it");
                onTop++;
            }

            // Every wall edge has a torch within TorchCoverM (the torch stands 0.5 m in front of the edge's midpoint).
            MissionGraph graph = GraphGenerator.Generate(seed, GraphPreset.Medium);
            DungeonLayout layout = LayoutGenerator.Generate(seed, graph).Layout;
            LevelGrid[] grids = Rasterizer.Rasterize(layout);
            WalkGrid walk = WalkGridBuilder.Build(grids, layout.Stairs, 0.05);
            var assets = new AssetTable();
            DressResult d = Dresser.Dress(seed, "keep", layout, grids, walk, new PlaceholderTileSource(), assets, 0.05);
            var torches = d.Pieces.Where(p => assets.Entries[p.Asset].Id == "ph.torch_mounted").ToList();
            int walls = 0;
            var holes = layout.Stairs.SelectMany(s => new[] { s.TopRoom, s.BottomRoom }).ToHashSet(); // stair rooms: undressed by design
            foreach (Room room in layout.Rooms.Where(r => !holes.Contains(r.Id)))
            {
                foreach ((int i, int j) in room.Cells)
                {
                    foreach (Dir side in Dirs.All)
                    {
                        if (grids[room.Level].EdgeAt(LevelGrid.EdgeOfCell(i, j, side)) != EdgeKind.Wall)
                        {
                            continue;
                        }

                        (int ex, int ez) = Dirs.Step(side);
                        double mx = (i + 0.5) * 4 + ex * 2, mz = (j + 0.5) * 4 + ez * 2;
                        walls++;
                        Assert.That(torches.Any(t => t.Room == room.Id && Math.Sqrt((t.X - mx) * (t.X - mx) + (t.Z - mz) * (t.Z - mz)) < Recipes.TorchCoverM + 0.6),
                            Is.True, $"seed {seed}: room {room.Id} wall ({i}, {j}) {side} has no torch within {Recipes.TorchCoverM} m");
                    }
                }
            }

            Assert.That(walls, Is.GreaterThan(0));
        }

        Assert.That(onTop, Is.GreaterThan(0), "tables carry tableware");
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
