using Mmorpg.Dungn.Bundle;
using Mmorpg.Dungn.Graph;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Params;
using Mmorpg.Dungn.Tiles;
using Mmorpg.Dungn.Walk;
using NUnit.Framework;

namespace Mmorpg.Dungn.Tests;

/// <summary>
/// Pits (mmo-main 2026-11-07, option (a)): a 2 × 2 hole, a pit room one level down under it, an open stair back up — no player
/// who falls in is stuck, and the flood proves it.
/// </summary>
public class PitTests
{
    private const int R = WalkGrid.Resolution;

    private static DungeonLayout PlannedLayout(ulong seed, double chance)
    {
        MissionGraph g = GraphGenerator.Generate(seed, GraphPreset.Large);
        return PitPlanner.Plan(LayoutGenerator.Generate(seed, g).Layout, seed, chance);
    }

    [Test]
    public void Planner_MakesA2x2HoleAPitRoomBelowAndAnOpenStairBackUp()
    {
        int pits = 0;
        for (ulong seed = 1; seed <= 10; seed++)
        {
            DungeonLayout l = PlannedLayout(seed, 1.0);
            foreach (StairLink s in l.Stairs.Where(s => s.Open))
            {
                pits++;
                Room pitRoom = l.Rooms[s.BottomRoom - 1], top = l.Rooms[s.TopRoom - 1];
                Assert.That(pitRoom.Role, Is.EqualTo(RoomRole.Pit));
                Assert.That(pitRoom.Level, Is.EqualTo(s.LevelTop + 1));
                Assert.That(pitRoom.Cells, Has.Count.EqualTo(16), "the 4 × 4 block");
                Assert.That(top.Cells, Is.EqualTo(new[] { (s.I, s.J) }));
                // The three other pit cells belong to the room above and surround the stair top as a 2 × 2 hole.
                var hole = l.Pits.Where(p => p.Level == s.LevelTop && Math.Abs(p.I - s.I) <= 1 && Math.Abs(p.J - s.J) <= 1).ToList();
                Assert.That(hole, Has.Count.EqualTo(3));
                // The landing (in front of the stair, one cell beyond the hole) is a cell of the room above.
                (int di, int dj) = Dirs.Step(s.Rise);
                Room above = l.Rooms.First(r => r.Level == s.LevelTop && r.Cells.Contains((s.I + di, s.J + dj)));
                Assert.That(above.Role, Is.Not.EqualTo(RoomRole.Pit).And.Not.EqualTo(RoomRole.Stair));
                Assert.That(hole.All(p => above.Cells.Contains((p.I, p.J))), Is.True);
            }
        }

        Assert.That(pits, Is.GreaterThan(3), "pits at chance 1 over 10 large layouts");
    }

    [TestCase("keep")]
    [TestCase("mine")]
    [TestCase("quarters")]
    public void DungeonsWithPits_PassEveryCheck_AndEveryCellUnderTheHoleLeadsBackUp(string theme)
    {
        int withPits = 0;
        for (ulong seed = 1; seed <= 10; seed++)
        {
            GenerationResult r = DungeonGenerator.Generate(seed, new DungeonParams { Preset = "large", Theme = theme, Pits = 1 }, new PlaceholderTileSource());
            // The flood (with keys) reaches every room, the pit rooms included, through their open stair (option (a)).
            Assert.That(r.Issues, Is.Empty, $"seed {seed}: {string.Join("; ", r.Issues.Select(i => $"{i.Code} {i.Detail}"))}");
            StairInfo[] open = [.. r.Manifest.Stairs.Where(s => r.Manifest.Rooms[s.BottomRoom - 1].Role == "pit")];
            if (open.Length == 0)
            {
                continue;
            }

            withPits++;
            WalkGrid walk = WalkCodec.Decode(r.WalkBin);
            foreach (StairInfo s in open)
            {
                WalkLevel below = walk.Levels[s.LevelTop + 1];
                // Under the four hole cells (the stair cell is the ramp): every walk cell is walkable, i.e. whoever falls lands
                // on the pit room's floor — which the flood reached, so there is a way out.
                (int bi, int bj) = HoleOrigin(r.Manifest, s);
                for (int j = bj; j < bj + 2; j++)
                {
                    for (int i = bi; i < bi + 2; i++)
                    {
                        for (int k = 0; k < R * R; k++)
                        {
                            int x = i * R + k % R - below.I0, z = j * R + k / R - below.J0;
                            Assert.That(below.Flags[z * below.Width + x] & WalkFlags.Walkable, Is.EqualTo(WalkFlags.Walkable),
                                $"seed {seed}: cell ({i}, {j}) under the hole, walk cell {k}");
                        }
                    }
                }
            }
        }

        Assert.That(withPits, Is.GreaterThan(2));
    }

    /// <summary>The 2 × 2 hole's north-west cell: the stair cell and its three pit neighbours.</summary>
    private static (int I, int J) HoleOrigin(DungeonManifest m, StairInfo s)
    {
        RoomInfo pit = m.Rooms[s.BottomRoom - 1];
        int i0 = pit.Rows.Min(row => row[1]), j0 = pit.Rows.Min(row => row[0]); // rows are [j, i0, i1]
        return (i0 + 1, j0 + 1);
    }

    [Test]
    public void PitEdgeCells_DropTheirPitSideStrip_TheLandingIsAFullFloor_BelowOnlyTheHoleIsOpen()
    {
        DungeonLayout l = PlannedLayout(3, 1.0);
        StairLink s = l.Stairs.First(t => t.Open);
        LevelGrid[] grids = Raster.Rasterizer.Rasterize(l);
        WalkGrid walk = WalkGridBuilder.Build(grids, l.Stairs, 0.05, l.Pillars);
        WalkLevel up = walk.Levels[s.LevelTop], down = walk.Levels[s.LevelTop + 1];
        bool Walk(WalkLevel w, int i, int j, int sx, int sz) => (w.Flags[(j * R + sz) * w.Width + i * R + sx] & WalkFlags.Walkable) != 0;

        (int di, int dj) = Dirs.Step(s.Rise);
        (int li, int lj) = (s.I + di, s.J + dj);
        for (int k = 0; k < R; k++)
        {
            // Landing: walkable right up to the stair's edge (the link's upper strip).
            (int sx, int sz) = s.Rise switch { Dir.N => (k, R - 1), Dir.S => (k, 0), Dir.W => (R - 1, k), _ => (0, k) };
            Assert.That(Walk(up, li, lj, sx, sz), Is.True, "landing row next to the stair");
        }

        // A pit-edge cell beside the landing (turn the rise direction a quarter): its row next to the pit is dropped above, open below.
        Dir side = Dirs.Rotate(s.Rise, 1);
        (int qi, int qj) = (s.I + Dirs.Step(side).Di, s.J + Dirs.Step(side).Dj);
        if (grids[s.LevelTop].CellKindAt(qi, qj) == CellKind.Pit)
        {
            (qi, qj) = (qi + di, qj + dj); // the hole is wider that way: its ring cell is one further, beside the landing
        }

        Assert.That(PitRing.Classify(grids[s.LevelTop], qi, qj, l.Stairs.Where(t => t.Open).Select(t => (t.LevelTop, t.I, t.J)).ToHashSet(),
            new HashSet<(int, int, int)> { (s.LevelTop, li, lj) }).Contact, Is.EqualTo(PitContact.Edge));
        Dir toPit = Dirs.All.First(d => PitRing.IsHole(grids[s.LevelTop], qi + Dirs.Step(d).Di, qj + Dirs.Step(d).Dj, new HashSet<(int, int, int)> { (s.LevelTop, s.I, s.J) }));
        (int ex, int ez) = toPit switch { Dir.N => (R / 2, 0), Dir.S => (R / 2, R - 1), Dir.W => (0, R / 2), _ => (R - 1, R / 2) };
        // 2.75 m from the pit (not the outermost row: on a room boundary that is the wall strip).
        (int fx, int fz) = toPit switch { Dir.N => (R / 2, 5), Dir.S => (R / 2, R - 1 - 5), Dir.W => (5, R / 2), _ => (R - 1 - 5, R / 2) };
        Assert.That(Walk(up, qi, qj, ex, ez), Is.False, "the strip next to the pit has no floor above");
        Assert.That(Walk(up, qi, qj, fx, fz), Is.True, "the far side of a pit-edge cell is floor");
        Assert.That(Walk(down, qi, qj, ex, ez), Is.True, "below the dropped strip: the pit room's floor");
        Assert.That(Walk(down, qi, qj, fx, fz), Is.False, "below the kept floor: solid rock");
    }

    [Test]
    public void ThemeWithoutPitEdgePieces_MakesNoPit()
    {
        GenerationResult r = DungeonGenerator.Generate(3, new DungeonParams { Preset = "large", Pits = 1 }, new NoPitEdge(new PlaceholderTileSource()));
        Assert.That(r.Manifest.Rooms.Any(room => room.Role == "pit"), Is.False);
        Assert.That(r.Issues, Is.Empty);
    }

    private sealed class NoPitEdge(ITileSource inner) : ITileSource
    {
        public int CatalogueVersion => inner.CatalogueVersion;

        public IReadOnlyList<TileChoice> Query(in TileQuery q) => q.Slot == SlotKind.PitEdge ? [] : inner.Query(q);
    }
}
