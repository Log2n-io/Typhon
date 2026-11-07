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

/// <summary>Review #2 regressions: gate strip isolation, arch → door fallback, one-sided openings between rooms.</summary>
[TestFixture]
public class OpeningFallbackTests
{
    private const int R = 8;

    /// <summary>
    /// Every walk cell of a gate's edge strip (8 along, both sides) is behind the gate, not only the layout's 2 m centre:
    /// with the whole strip forced walkable and no key held, a room the gate guards stays unreached.
    /// </summary>
    [Test]
    public void Gate_WholeStripWalkable_StillHoldsWithoutTheKey()
    {
        int gates = 0;
        for (ulong seed = 1; seed <= 40 && gates < 5; seed++)
        {
            MissionGraph graph = GraphGenerator.Generate(seed, GraphPreset.Medium);
            DungeonLayout layout = LayoutGenerator.Generate(seed, graph).Layout;
            Door[] gateDoors = [.. layout.Doors.Where(d => d.Kind == EdgeKind.Gate)];
            if (gateDoors.Length == 0)
            {
                continue;
            }

            LevelGrid[] grids = Rasterizer.Rasterize(layout);
            WalkGrid walk = WalkGridBuilder.Build(grids, layout.Stairs, 0.05);
            var keyless = new MissionGraph([.. graph.Nodes.Select(n => n with { KeyId = 0 })], graph.Edges, graph.Levels);

            // Precondition: the gate guards a room at all. A one-way shortcut out of the locked region is a plain door in
            // geometry (README §5, gameplay enforces the direction), so on such seeds the flood walks around every gate.
            if (!WalkReachability.Run(keyless, layout, grids, walk).Any(i => i.Code == "walk-unreachable"))
            {
                continue;
            }

            gates++;
            foreach (Door d in gateDoors)
            {
                WidenStrip(walk.Levels[d.Level], d);
            }

            List<CheckIssue> keyed = WalkReachability.Run(graph, layout, grids, walk);
            Assert.That(keyed.Where(i => i.Code == "walk-unreachable"), Is.Empty, $"seed {seed}: widened strip broke the keyed walk");

            List<CheckIssue> locked = WalkReachability.Run(keyless, layout, grids, walk);
            Assert.That(locked.Any(i => i.Code == "walk-unreachable"), Is.True, $"seed {seed}: a gate's flank let the walk through");
        }

        Assert.That(gates, Is.GreaterThan(0));
    }

    /// <summary>A theme with no open arch turns every arch into a door: no arch record, no gap, no issue.</summary>
    [Test]
    public void ThemeWithoutArch_FallsBackToDoors()
    {
        int arches = 0;
        for (ulong seed = 1; seed <= 10; seed++)
        {
            var p = new DungeonParams { Preset = "medium" };
            arches += DungeonGenerator.Generate(seed, p, new PlaceholderTileSource()).Manifest.Doors.Count(d => d.Kind == "arch");
            GenerationResult r = DungeonGenerator.Generate(seed, p, new Filtered(new PlaceholderTileSource(), hideArch: true));
            Assert.That(r.Manifest.Doors.Any(d => d.Kind == "arch"), Is.False, $"seed {seed}");
            Assert.That(r.Gaps, Is.Empty, $"seed {seed}: {string.Join("; ", r.Gaps.Select(g => g.Reason))}");
            Assert.That(r.Issues, Is.Empty, $"seed {seed}: {string.Join("; ", r.Issues.Select(i => $"{i.Code} {i.Detail}"))}");
        }

        Assert.That(arches, Is.GreaterThan(0), "no seed had an arch to fall back from");
    }

    /// <summary>
    /// Between two rooms only an open arch may be one-sided (it reads the same from both sides); a one-sided door has an
    /// unfinished back, so it is refused there (a gap), never placed facing an arbitrary room.
    /// </summary>
    [Test]
    public void OneSidedOpening_BetweenRooms_OnlyForArches()
    {
        bool doorGap = false;
        for (ulong seed = 1; seed <= 10; seed++)
        {
            GenerationResult r = DungeonGenerator.Generate(
                seed,
                new DungeonParams { Preset = "medium" },
                new Filtered(new PlaceholderTileSource(), hideArch: false, oneSided: true));
            Assert.That(r.Gaps.Where(g => g.Reason.StartsWith("no Arch")), Is.Empty, $"seed {seed}");
            doorGap |= r.Gaps.Any(g => g.Reason.StartsWith("no Door"));
        }

        Assert.That(doorGap, Is.True, "a one-sided door between two rooms was placed");
    }

    private static void WidenStrip(WalkLevel w, Door d)
    {
        (int di, int dj) = Dirs.Step(d.Side);
        foreach ((int ci, int cj, Dir side) in new[] { (d.I, d.J, d.Side), (d.I + di, d.J + dj, Dirs.Opposite(d.Side)) })
        {
            short floor = w.HeightMm[(cj * R + R / 2 - w.J0) * w.Width + ci * R + R / 2 - w.I0];
            for (int t = 0; t < R; t++)
            {
                (int sx, int sz) = side switch { Dir.N => (t, 0), Dir.S => (t, R - 1), Dir.W => (0, t), _ => (R - 1, t) };
                int k = (cj * R + sz - w.J0) * w.Width + ci * R + sx - w.I0;
                w.Flags[k] |= WalkFlags.Walkable;
                w.HeightMm[k] = floor;
            }
        }
    }

    private sealed class Filtered(ITileSource inner, bool hideArch, bool oneSided = false) : ITileSource
    {
        public int CatalogueVersion => inner.CatalogueVersion;

        public IReadOnlyList<TileChoice> Query(in TileQuery q)
        {
            if (q.Slot != SlotKind.Edge || q.Edge is not (EdgeKind.Arch or EdgeKind.Door))
            {
                return inner.Query(q);
            }

            if (hideArch && q.Edge == EdgeKind.Arch)
            {
                return [];
            }

            return oneSided ? [.. inner.Query(q).Select(c => c with { Geometry = c.Geometry with { TwoSided = false } })] : inner.Query(q);
        }
    }
}
