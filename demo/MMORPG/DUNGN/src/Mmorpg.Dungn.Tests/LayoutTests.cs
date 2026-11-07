using System.Security.Cryptography;
using Mmorpg.Dungn.Checks;
using Mmorpg.Dungn.Graph;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Params;
using Mmorpg.Dungn.Raster;
using Mmorpg.Dungn.Tiles;
using Mmorpg.Dungn.Walk;
using NUnit.Framework;

namespace Mmorpg.Dungn.Tests;

public class LayoutTests
{
    private static readonly string[] Presets = ["small", "medium", "large"];

    private static GenerationResult Gen(ulong seed, string preset) =>
        DungeonGenerator.Generate(seed, new DungeonParams { Preset = preset }, new PlaceholderTileSource());

    /// <summary>T2: every check of the whole pipeline on 20 seeds per preset (T1 coverage: DressTests).</summary>
    [TestCaseSource(nameof(Presets))]
    [Category("Slow")]
    public void TwentySeeds_FullPipeline_PassEveryCheck(string preset)
    {
        for (ulong seed = 1; seed <= 20; seed++)
        {
            GenerationResult r = Gen(seed, preset);
            Assert.That(r.Layout.Success, Is.True, $"{preset} seed {seed}");
            Assert.That(r.Issues, Is.Empty, $"{preset} seed {seed}: {string.Join("; ", r.Issues.Select(i => $"{i.Code} {i.Detail}"))}");
            Assert.That(r.Gaps, Is.Empty, $"{preset} seed {seed}");
        }
    }

    /// <summary>M2 acceptance (T2): 100 seeds × presets, every check, loops dropped ≤ 10 %.</summary>
    [Test]
    [Category("Slow")]
    public void HundredSeeds_FullPipeline_Acceptance()
    {
        foreach ((string preset, string theme) in new[] { ("small", "keep"), ("medium", "keep"), ("large", "keep"), ("small", "mine"), ("medium", "mine"), ("large", "mine"), ("small", "quarters"), ("medium", "quarters"), ("large", "quarters") })
        {
            int closed = 0;
            int dropped = 0;
            for (ulong seed = 1; seed <= 100; seed++)
            {
                GenerationResult r = DungeonGenerator.Generate(seed, new DungeonParams { Preset = preset, Theme = theme }, new PlaceholderTileSource());
                Assert.That(r.Layout.Success && r.Issues.Count == 0 && r.Gaps.Count == 0, Is.True, $"{preset}/{theme} seed {seed}");
                closed += r.Layout.LoopsClosed;
                dropped += r.Layout.LoopsDropped;
            }

            Assert.That(dropped, Is.LessThanOrEqualTo((closed + dropped) / 10), $"{preset}: {dropped} of {closed + dropped} loops dropped");
        }
    }

    [Test]
    public void Layout_IsDeterministic()
    {
        GenerationResult a = Gen(77, "large");
        GenerationResult b = Gen(77, "large");
        Assert.That(Sha(a), Is.EqualTo(Sha(b)));
        Assert.That(Sha(Gen(78, "large")), Is.Not.EqualTo(Sha(a)));
    }

    [Test]
    public void GraphRooms_KeepTheirIds_AndLevels()
    {
        MissionGraph g = GraphGenerator.Generate(9, GraphPreset.Large);
        LayoutResult r = LayoutGenerator.Generate(9, g);
        Assert.That(r.Success, Is.True);
        foreach (GraphNode n in g.Nodes)
        {
            Room room = r.Layout.Rooms[n.Id - 1];
            Assert.That(room.Id, Is.EqualTo(n.Id));
            Assert.That(room.Role, Is.EqualTo(n.Role));
            Assert.That(room.Level, Is.EqualTo(n.Level));
        }
    }

    [Test]
    public void EveryStairEdge_GetsAStair_WithHoleAboveAndRampBelow()
    {
        for (ulong seed = 1; seed <= 20; seed++)
        {
            MissionGraph g = GraphGenerator.Generate(seed, GraphPreset.Large);
            LayoutResult r = LayoutGenerator.Generate(seed, g);
            Assert.That(r.Layout.Stairs, Has.Count.EqualTo(g.Edges.Count(e => e.Stair)), $"seed {seed}");
            LevelGrid[] grids = Rasterizer.Rasterize(r.Layout);
            foreach (StairLink s in r.Layout.Stairs)
            {
                Assert.That(grids[s.LevelTop].CellKindAt(s.I, s.J), Is.EqualTo(CellKind.StairTop));
                Assert.That(grids[s.LevelTop + 1].CellKindAt(s.I, s.J), Is.EqualTo(CellKind.StairBottom));
                // The upper door is on the rise side, the lower door on the opposite side.
                Assert.That(EdgeKinds.IsPassage(grids[s.LevelTop].EdgeAt(LevelGrid.EdgeOfCell(s.I, s.J, s.Rise))), Is.True);
                // The foot opens onto the stair room's landing (internal edge); the landing's far edge is the door.
                Dir foot = Dirs.Opposite(s.Rise);
                (int fi, int fj) = Dirs.Step(foot);
                Assert.That(grids[s.LevelTop + 1].EdgeAt(LevelGrid.EdgeOfCell(s.I, s.J, foot)), Is.EqualTo(EdgeKind.None));
                Assert.That(EdgeKinds.IsPassage(grids[s.LevelTop + 1].EdgeAt(LevelGrid.EdgeOfCell(s.I + fi, s.J + fj, foot))), Is.True);
                Assert.That(grids[s.LevelTop + 1].EdgeAt(LevelGrid.EdgeOfCell(s.I, s.J, s.Rise)), Is.EqualTo(EdgeKind.Wall));
            }
        }
    }

    [Test]
    public void StairRamp_RisesTowardsItsUpperDoor_AndIsLinked()
    {
        MissionGraph g = GraphGenerator.Generate(3, GraphPreset.Large);
        LayoutResult r = LayoutGenerator.Generate(3, g);
        LevelGrid[] grids = Rasterizer.Rasterize(r.Layout);
        WalkGrid walk = WalkGridBuilder.Build(grids, r.Layout.Stairs, 0.05);
        StairLink s = r.Layout.Stairs[0];
        WalkLevel w = walk.Levels[s.LevelTop + 1];
        const int res = WalkGrid.Resolution;
        (int di, int dj) = Dirs.Step(s.Rise);
        // Walk the ramp's centre line from the bottom door towards the rise side: heights strictly increase.
        int cx = s.I * res + res / 2;
        int cz = s.J * res + res / 2;
        int prev = int.MinValue;
        for (int t = -(res / 2) + 1; t < res / 2 - 1; t++)
        {
            int k = (cz + dj * t) * w.Width + cx + di * t;
            Assert.That(w.Flags[k].HasFlag(WalkFlags.Stair), Is.True);
            Assert.That(w.HeightMm[k], Is.GreaterThan(prev));
            prev = w.HeightMm[k];
        }

        WalkLink link = walk.Links.Single(l => l.Id == s.Id);
        Assert.That(link.Cells.Select(c => c.Level).Distinct(), Is.EquivalentTo(new[] { s.LevelTop, s.LevelTop + 1 }));
    }

    [Test]
    public void WalkCheck_IsNotVacuous_RemovedKeyLeavesRoomsBehindTheGate()
    {
        // Medium always has ≥ 1 lock. Same layout, graph with the keys removed ⇒ rooms behind gates are unreachable.
        MissionGraph g = GraphGenerator.Generate(4, GraphPreset.Medium);
        LayoutResult r = LayoutGenerator.Generate(4, g);
        LevelGrid[] grids = Rasterizer.Rasterize(r.Layout);
        WalkGrid walk = WalkGridBuilder.Build(grids, r.Layout.Stairs, 0.05);
        Assert.That(WalkReachability.Run(g, r.Layout, grids, walk), Is.Empty);

        var keyless = new MissionGraph([.. g.Nodes.Select(n => n with { KeyId = 0 })], g.Edges, g.Levels);
        Assert.That(WalkReachability.Run(keyless, r.Layout, grids, walk).Select(i => i.Code), Has.Member("walk-unreachable"));
    }

    [Test]
    public void WalkCheck_IsNotVacuous_WalledDoorIsReported()
    {
        MissionGraph g = GraphGenerator.Generate(4, GraphPreset.Small);
        LayoutResult r = LayoutGenerator.Generate(4, g);
        Door exitDoor = r.Layout.Doors.Last(d => d.RoomB == g.Nodes.Single(n => n.Role == RoomRole.Exit).Id || d.RoomA == g.Nodes.Single(n => n.Role == RoomRole.Exit).Id);
        LevelGrid[] grids = Rasterizer.Rasterize(r.Layout);
        grids[exitDoor.Level].SetEdge(LevelGrid.EdgeOfCell(exitDoor.I, exitDoor.J, exitDoor.Side), EdgeKind.Wall);
        WalkGrid walk = WalkGridBuilder.Build(grids, r.Layout.Stairs, 0.05);
        Assert.That(WalkReachability.Run(g, r.Layout, grids, walk).Select(i => i.Code), Has.Member("walk-unreachable"));
    }

    [Test]
    public void CorridorRouter_GoesAroundAnObstacle()
    {
        // A at x = 0, B at x = 6, a wall of occupied cells at x = 3 for j ∈ [−2, 2]: the route must detour.
        var a = new List<(int, int)> { (0, 0) };
        var b = new List<(int, int)> { (6, 0) };
        var blocked = new HashSet<(int, int)> { (3, -2), (3, -1), (3, 0), (3, 1), (3, 2) };
        List<(int I, int J)> path = CorridorRouter.Route(a, b, c => !blocked.Contains(c) && c != (0, 0) && c != (6, 0), out _, out _, out _, out _);
        Assert.That(path, Is.Not.Null);
        Assert.That(path.Any(c => blocked.Contains(c)), Is.False);
        for (int k = 1; k < path.Count; k++)
        {
            Assert.That(Math.Abs(path[k].I - path[k - 1].I) + Math.Abs(path[k].J - path[k - 1].J), Is.EqualTo(1), "4-connected");
        }
    }

    private static string Sha(GenerationResult r) =>
        Convert.ToHexString(SHA256.HashData([.. r.ManifestBytes, .. r.TilesBin, .. r.WalkBin]));
}
