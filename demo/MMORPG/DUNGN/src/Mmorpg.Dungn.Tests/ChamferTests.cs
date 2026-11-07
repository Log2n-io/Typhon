using Mmorpg.Dungn.Graph;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Params;
using Mmorpg.Dungn.Raster;
using Mmorpg.Dungn.Tiles;
using Mmorpg.Dungn.Walk;
using NUnit.Framework;

namespace Mmorpg.Dungn.Tests;

/// <summary>Chamfered room corners: a 45° diagonal wall across an outer corner cell, pillars at its 135° joints.</summary>
public class ChamferTests
{
    private const int R = WalkGrid.Resolution;

    private static (LevelGrid[] Grids, DungeonLayout Layout) Raster(ulong seed, double chamfers)
    {
        MissionGraph g = GraphGenerator.Generate(seed, GraphPreset.Medium);
        DungeonLayout layout = LayoutGenerator.Generate(seed, g).Layout;
        return (Rasterizer.Rasterize(layout, seed, chamfers), layout);
    }

    private static IEnumerable<(LevelGrid G, int I, int J, byte Corner)> Chamfered(LevelGrid[] grids)
    {
        foreach (LevelGrid g in grids)
        {
            for (int j = 0; j < g.Depth; j++)
            {
                for (int i = 0; i < g.Width; i++)
                {
                    if (g.ChamferAt(i, j) != 0)
                    {
                        yield return (g, i, j, g.ChamferAt(i, j));
                    }
                }
            }
        }
    }

    [Test]
    public void ChamferedCorner_OuterEdgesOpen_CutCornerAndWallBandNotWalkable_RoomSideWalkable()
    {
        int seen = 0;
        for (ulong seed = 1; seed <= 5; seed++)
        {
            (LevelGrid[] grids, DungeonLayout layout) = Raster(seed, 1.0);
            WalkGrid walk = WalkGridBuilder.Build(grids, layout.Stairs, 0.05, layout.Pillars);
            foreach ((LevelGrid g, int i, int j, byte corner) in Chamfered(grids))
            {
                seen++;
                Assert.That(Dirs.Count(corner), Is.EqualTo(2));
                foreach (Dir d in Dirs.All)
                {
                    EdgeKind e = g.EdgeAt(LevelGrid.EdgeOfCell(i, j, d));
                    bool outer = (corner & Dirs.Bit(d)) != 0;
                    Assert.That(e, Is.EqualTo(EdgeKind.None), $"({i}, {j}) {d}: {(outer ? "outer edge loses its wall" : "inner edge stays open")}");
                }

                Assert.That(g.RoomAt(i, j), Is.Not.Zero);
                WalkLevel w = walk.Levels[g.Level];
                bool east = (corner & Dirs.Bit(Dir.E)) != 0, south = (corner & Dirs.Bit(Dir.S)) != 0;
                int cutX = east ? R - 1 : 0, cutZ = south ? R - 1 : 0, farX = R - 1 - cutX, farZ = R - 1 - cutZ;
                Assert.That(w.Flags[(j * R + cutZ) * w.Width + i * R + cutX] & WalkFlags.Walkable, Is.EqualTo(WalkFlags.None), "the cut corner");
                Assert.That(w.Flags[(j * R + R / 2) * w.Width + i * R + R / 2] & WalkFlags.Walkable, Is.EqualTo(WalkFlags.None), "the cell centre is under the wall");
                Assert.That(w.Flags[(j * R + farZ) * w.Width + i * R + farX] & WalkFlags.Walkable, Is.EqualTo(WalkFlags.Walkable), "the room side");
            }
        }

        Assert.That(seen, Is.GreaterThan(5), "chamfers appear at chance 1");
    }

    [Test]
    public void Chamfers_OnlyOnRealRoomsAtLeast3x3_NeverNextToAnOpeningOrAnotherRoom()
    {
        for (ulong seed = 1; seed <= 10; seed++)
        {
            (LevelGrid[] grids, DungeonLayout layout) = Raster(seed, 1.0);
            foreach ((LevelGrid g, int i, int j, byte corner) in Chamfered(grids))
            {
                Room room = layout.Rooms.First(r => r.Id == g.RoomAt(i, j));
                Assert.That(room.Role, Is.Not.EqualTo(RoomRole.Corridor).And.Not.EqualTo(RoomRole.Stair).And.Not.EqualTo(RoomRole.Secret));
                Assert.That(room.Cells.Max(c => c.I) - room.Cells.Min(c => c.I), Is.GreaterThanOrEqualTo(2));
                Assert.That(room.Cells.Max(c => c.J) - room.Cells.Min(c => c.J), Is.GreaterThanOrEqualTo(2));
                foreach (Dir d in Dirs.All.Where(d => (corner & Dirs.Bit(d)) != 0))
                {
                    (int di, int dj) = Dirs.Step(d);
                    Assert.That(g.RoomAt(i + di, j + dj), Is.Zero, $"seed {seed}: nothing beyond the outer {d} edge");
                    Assert.That(layout.Doors.Any(o => o.Level == g.Level && LevelGrid.EdgeOfCell(o.I, o.J, o.Side) == LevelGrid.EdgeOfCell(i, j, d)), Is.False);
                }
            }
        }
    }

    [Test]
    public void ChanceZero_NoChamfer_SameGridAsBefore()
    {
        (LevelGrid[] grids, _) = Raster(3, 0);
        Assert.That(Chamfered(grids), Is.Empty);
    }

    [TestCase("keep")]
    [TestCase("mine")]
    [TestCase("quarters")]
    public void Dungeons_WithEveryCornerChamfered_PassEveryCheck(string theme)
    {
        int diagonals = 0;
        for (ulong seed = 1; seed <= 10; seed++)
        {
            GenerationResult r = DungeonGenerator.Generate(seed, new DungeonParams { Preset = "medium", Theme = theme, Chamfers = 1 }, new PlaceholderTileSource());
            Assert.That(r.Issues, Is.Empty, $"seed {seed}: {string.Join("; ", r.Issues.Select(i => $"{i.Code} {i.Detail}"))}");
            diagonals += r.Manifest.Assets.Any(a => a.Id == "ph.wall_diagonal") ? 1 : 0;
        }

        Assert.That(diagonals, Is.GreaterThan(5), "dungeons with diagonal walls");
    }

    [Test]
    public void ThemeWithoutDiagonalPiece_ChamfersNothing()
    {
        GenerationResult r = DungeonGenerator.Generate(4, new DungeonParams { Preset = "medium", Chamfers = 1 }, new NoDiagonal(new PlaceholderTileSource()));
        Assert.That(r.Manifest.Assets.Any(a => a.Id == "ph.wall_diagonal"), Is.False);
        Assert.That(r.Issues, Is.Empty);
    }

    private sealed class NoDiagonal(ITileSource inner) : ITileSource
    {
        public int CatalogueVersion => inner.CatalogueVersion;

        public IReadOnlyList<TileChoice> Query(in TileQuery q) => q is { Slot: SlotKind.Cell, Edge: EdgeKind.Wall } ? [] : inner.Query(q);
    }
}
