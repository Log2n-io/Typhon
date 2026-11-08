using Mmorpg.Terra.Bake;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using NUnit.Framework;
using P = Mmorpg.Terra.Props;

namespace Mmorpg.Terra.Tests;

/// <summary>
/// M4 scatter acceptance (README §7): masks, cross-class footprints, ground contact, asset lists, the keep-rank density
/// sweep, and no duplicate / missing instance across chunk borders. One 16 km plan (placeholder props); three 3×3 chunk
/// blocks: around a town (pads, farmland, roads), along a road, and the densest forest block found.
/// </summary>
[Category("Slow")]
public sealed class ScatterTests() : ScatterChecks(16384);

/// <summary>The same checks on an 8 km plan (seed 1: 2 towns and a road): T1 since R7 (2026-11-08). Checks that need
/// 16 km features carry their own Slow category.</summary>
public sealed class ScatterSmokeTests() : ScatterChecks(8192);

public abstract class ScatterChecks(int sizeM)
{
    private WorldParams World16 => new() { SizeM = sizeM, SpacingM = 4, CellsPerChunk = 64 }; // 16 km (Slow) or 8 km (smoke)
    private WorldPlan _plan;
    private List<(int Cx, int Cz, ChunkData C)> _chunks;

    [OneTimeSetUp]
    public void Bake()
    {
        _plan = WorldGenerator.Plan(1, World16);
        WorldGrid g = _plan.Grid;
        int ChunkOf(double v) => Math.Clamp((int)Math.Floor((v - g.OriginM) / (g.CellsPerChunk * g.SpacingM)), 1, g.ChunksPerSide - 2);
        Poi town = _plan.Pois.First(q => q.Type == PoiType.Town);
        Road road = _plan.Roads.Roads.OrderByDescending(r => r.X.Length).First();
        int mid = road.X.Length / 2;
        var centres = new List<(int, int)> { (ChunkOf(town.X), ChunkOf(town.Z)), (ChunkOf(road.X[mid]), ChunkOf(road.Z[mid])) };

        // Densest forest: probe one chunk in 64 for its tree count.
        (int, int) best = (0, 0);
        int bestTrees = -1;
        for (int cz = 2; cz < g.ChunksPerSide - 2; cz += 8)
        {
            for (int cx = 2; cx < g.ChunksPerSide - 2; cx += 8)
            {
                int trees = WorldGenerator.BakeChunk(_plan, cx, cz).Instances.Count(i => i.Flags == 0);
                if (trees > bestTrees)
                {
                    bestTrees = trees;
                    best = (cx, cz);
                }
            }
        }

        centres.Add(best);
        var set = new HashSet<(int, int)>();
        foreach ((int x, int z) in centres)
        {
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    set.Add((x + dx, z + dz));
                }
            }
        }

        _chunks = [.. set.AsParallel().Select(k => (k.Item1, k.Item2, WorldGenerator.BakeChunk(_plan, k.Item1, k.Item2)))];
    }

    private IEnumerable<(ChunkData C, PropInstance I, double X, double Z)> All()
    {
        foreach ((_, _, ChunkData c) in _chunks)
        {
            foreach (PropInstance i in c.Instances)
            {
                if ((i.Flags & 15) < P.ScatterClasses.Count) // dressing (layer 8b) stands on pads by design: DressingTests
                {
                    yield return (c, i, c.OriginX + i.X, c.OriginZ + i.Z);
                }
            }
        }
    }

    private double[] _footprints;

    private double Footprint(PropInstance i) => (_footprints ??= [.. _plan.AssetInfo().Select(a => a.FootprintM)])[i.Asset] * i.Scale / ChunkCodec.ScaleOne;

    [Test]

    [Category("Slow")] // needs a 16 km feature (R7 split)
    public void EveryClassIsPresent_AndInstancesAreMany()
    {
        Assume.That(sizeM, Is.EqualTo(16384), "a 16 km feature: the 8 km smoke plan does not hold it");
        int[] perClass = new int[P.ScatterClasses.Count];
        foreach ((_, PropInstance i, _, _) in All())
        {
            perClass[i.Flags & 15]++;
        }

        TestContext.Out.WriteLine("instances per class (tree, rock, log, bush, water plant, flower, mushroom, grass, ancient, sapling, pebbles) "
            + $"over {_chunks.Count} chunks: "
            + string.Join(", ", perClass));
        foreach (int k in new[] { 0, 1, 2, 3, 5, 6, 7, 9, 10 })
        {
            Assert.That(perClass[k], Is.GreaterThan(20), $"class {k}");
        }

        // Giants are rare by design (one candidate per 28 m cell, deep forest only): present, and far fewer than trees.
        Assert.That(perClass[8], Is.GreaterThan(0), "ancient trees");
        Assert.That(perClass[8], Is.LessThan(perClass[0] / 10), "ancient trees stay rare");
    }

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void NoInstance_OnWater_Roads_OrPads()
    {
        RoadParams rp = _plan.Params.Road;
        int checkedN = 0, waterPlants = 0;
        foreach ((ChunkData c, PropInstance i, double x, double z) in All())
        {
            double fp = Footprint(i);
            int n = c.CellsPerChunk, ci = Math.Min(n - 1, (int)(i.X / c.SpacingM)), cj = Math.Min(n - 1, (int)(i.Z / c.SpacingM));
            bool wetCell = c.WetBits != null && ChunkData.GetBit(c.WetBits, cj * n + ci);
            if ((i.Flags & 15) == 4)
            {
                // Water plants: in a wet cell, standing on the water surface (bilinear over the water posts), in shallow water.
                Assert.That(wetCell, Is.True, $"water plant on dry ground at ({x}, {z})");
                int pps = n + 1;
                double u = i.X / c.SpacingM - ci, v = i.Z / c.SpacingM - cj;
                float[] w = c.Water;
                double ws = (w[cj * pps + ci] * (1 - u) + w[cj * pps + ci + 1] * u) * (1 - v)
                    + (w[(cj + 1) * pps + ci] * (1 - u) + w[(cj + 1) * pps + ci + 1] * u) * v;
                Assert.That(i.Y, Is.EqualTo(ws).Within(0.001), $"water plant off the water surface at ({x}, {z})");
                waterPlants++;
            }
            else
            {
                Assert.That(wetCell, Is.False, $"instance on a wet cell at ({x}, {z})");
            }

            foreach (Poi q in _plan.Pois)
            {
                Assert.That(Math.Sqrt((x - q.X) * (x - q.X) + (z - q.Z) * (z - q.Z)), Is.GreaterThanOrEqualTo(q.RadiusM + fp - 1e-6),
                    $"instance on the pad of POI {q.Id}");
            }

            if (_plan.Roads.Index.Nearest(x, z, out _, out _, out _, out double dist))
            {
                double clear = rp.WidthM / 2 + _plan.Params.Scatter.RoadClearanceM + fp;
                Assert.That(dist, Is.GreaterThanOrEqualTo(clear - 1e-6), $"instance on a road at ({x}, {z})");
            }

            checkedN++;
        }

        Assert.That(checkedN, Is.GreaterThan(1000));
        TestContext.Out.WriteLine($"water plants checked: {waterPlants}");
    }

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void NoOverlap_AcrossClasses_IncludingAcrossChunkBorders()
    {
        var list = All().Select(a => (a.I, a.X, a.Z, Fp: Footprint(a.I))).ToList();
        // Bucket by 8 m so the pair test stays linear.
        var grid = new Dictionary<(int, int), List<int>>();
        for (int k = 0; k < list.Count; k++)
        {
            (int, int) key = ((int)Math.Floor(list[k].X / 8), (int)Math.Floor(list[k].Z / 8));
            if (!grid.TryGetValue(key, out List<int> b))
            {
                grid[key] = b = [];
            }

            b.Add(k);
        }

        int pairs = 0;
        for (int k = 0; k < list.Count; k++)
        {
            var a = list[k];
            int bx = (int)Math.Floor(a.X / 8), bz = (int)Math.Floor(a.Z / 8);
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (!grid.TryGetValue((bx + dx, bz + dz), out List<int> b))
                    {
                        continue;
                    }

                    foreach (int m in b)
                    {
                        var o = list[m];
                        if (m <= k || (o.I.Flags & 15) == (a.I.Flags & 15))
                        {
                            continue;
                        }

                        pairs++;
                        double lim = Math.Max(a.Fp, o.Fp);
                        double d = Math.Sqrt((a.X - o.X) * (a.X - o.X) + (a.Z - o.Z) * (a.Z - o.Z));
                        Assert.That(d, Is.GreaterThanOrEqualTo(lim - 1e-4), $"class {a.I.Flags} at ({a.X}, {a.Z}) overlaps class {o.I.Flags}");
                    }
                }
            }
        }

        Assert.That(pairs, Is.GreaterThan(100));
    }

    [Test]
    public void SameClass_KeepsTheJitterSpacing_AndNoInstanceIsDuplicatedAtSeams()
    {
        ScatterParams sp = _plan.Params.Scatter;
        ScatterClassParams[] cls = [.. sp.ByClass().Select(c => c.Params)];
        var seen = new HashSet<(int, long, long)>();
        foreach ((_, PropInstance i, double x, double z) in All())
        {
            Assert.That(seen.Add((i.Flags & 15, (long)Math.Round(x * 1000), (long)Math.Round(z * 1000))), Is.True, $"duplicate instance at ({x}, {z})");
        }

        foreach (IGrouping<int, (ChunkData C, PropInstance I, double X, double Z)> g in All().GroupBy(a => a.I.Flags & 15))
        {
            double min = (1 - cls[g.Key].Jitter) * cls[g.Key].CellM;
            var pts = g.Select(a => (a.X, a.Z)).ToList();
            var buckets = pts.Select((p, k) => (p, k)).ToLookup(t => ((int)Math.Floor(t.p.X / min), (int)Math.Floor(t.p.Z / min)));
            foreach (((double X, double Z) p, int k) in pts.Select((p, k) => (p, k)))
            {
                int bx = (int)Math.Floor(p.X / min), bz = (int)Math.Floor(p.Z / min);
                for (int dz = -1; dz <= 1; dz++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        foreach (((double X, double Z) q, int m) in buckets[(bx + dx, bz + dz)])
                        {
                            if (m != k)
                            {
                                double d = Math.Sqrt((p.X - q.X) * (p.X - q.X) + (p.Z - q.Z) * (p.Z - q.Z));
                                Assert.That(d, Is.GreaterThanOrEqualTo(min - 1e-6));
                            }
                        }
                    }
                }
            }
        }
    }

    [Test]
    public void GroundContact_IsTheCollisionTriangle_Within1mm()
    {
        double worst = 0;
        foreach ((ChunkData c, PropInstance i, _, _) in All())
        {
            if ((i.Flags & 15) == 4)
            {
                continue; // water plants stand on the water surface (checked in NoInstance_OnWater_Roads_OrPads)
            }

            int n = c.CellsPerChunk, pps = n + 1;
            double gx = i.X / c.SpacingM, gz = i.Z / c.SpacingM;
            int ci = Math.Min(n - 1, (int)Math.Floor(gx)), cj = Math.Min(n - 1, (int)Math.Floor(gz));
            double u = gx - ci, v = gz - cj;
            double h00 = c.Heights[cj * pps + ci], h10 = c.Heights[cj * pps + ci + 1];
            double h01 = c.Heights[(cj + 1) * pps + ci], h11 = c.Heights[(cj + 1) * pps + ci + 1];
            bool flip = ChunkData.GetBit(c.DiagonalBits, cj * n + ci);
            // The collision sampler, written independently of Scatter (same convention as web/src/render/cell-triangles.ts).
            double h = !flip
                ? (v >= u ? h00 + (h11 - h01) * u + (h01 - h00) * v : h00 + (h10 - h00) * u + (h11 - h10) * v)
                : (u + v <= 1 ? h00 + (h10 - h00) * u + (h01 - h00) * v : h11 + (h01 - h11) * (1 - u) + (h10 - h11) * (1 - v));
            worst = Math.Max(worst, Math.Abs(i.Y - h));
        }

        TestContext.Out.WriteLine($"worst |instance y − surface| = {worst * 1000:F4} mm");
        Assert.That(worst, Is.LessThanOrEqualTo(0.001));
    }

    [Test]
    public void AssetList_IsExactlyTheAssetsItsInstancesUse()
    {
        foreach ((_, _, ChunkData c) in _chunks)
        {
            Assert.That(c.Assets, Is.EqualTo(c.Instances.Select(i => i.Asset).Distinct().Order().ToArray()));
            Assert.That(c.Assets.All(a => a < _plan.AssetIds.Count), Is.True);
        }
    }

    [Test]
    public void KeepRank_IsUniform_SoTheDensityMultiplierScalesTheCount()
    {
        var ranks = All().Select(a => (int)a.I.KeepRank).ToList();
        foreach (double m in new[] { 0.25, 0.5, 0.75 })
        {
            double frac = ranks.Count(r => r < m * 256) / (double)ranks.Count;
            Assert.That(frac, Is.EqualTo(m).Within(0.03), $"multiplier {m} keeps {frac:P1}");
        }
    }

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void ChunkBakedAlone_EqualsTheSameChunkFromAFreshPlan_Instances()
    {
        WorldPlan fresh = WorldGenerator.Plan(1, World16);
        foreach ((int cx, int cz, ChunkData c) in _chunks.Take(4))
        {
            Assert.That(WorldGenerator.BakeChunk(fresh, cx, cz).Instances, Is.EqualTo(c.Instances));
        }
    }

    [Test]
    public void HaloClassification_EqualsTheOwnerChunk_ForEveryBorderCell()
    {
        // Scatter.Cell classifies a neighbour's cell from SamplePost; it must give what the owning chunk baked, or a ghost
        // higher-priority candidate could suppress (or fail to suppress) an instance across the border (review 2026-11-06).
        int checkedN = 0;
        foreach ((int cx, int cz, ChunkData c) in _chunks.Take(9))
        {
            int n = c.CellsPerChunk, gx0 = cx * n, gz0 = cz * n;
            for (int j = 0; j < n; j++)
            {
                for (int i = 0; i < n; i++)
                {
                    if (i != 0 && j != 0 && i != n - 1 && j != n - 1)
                    {
                        continue;
                    }

                    int gi = gx0 + i, gj = gz0 + j;
                    CellInfo halo = Scatter.HaloCell(_plan, gi, gj);
                    int cell = j * n + i;
                    Assert.That(halo.Surface, Is.EqualTo(c.Surface[cell]), $"surface of cell ({gi}, {gj})");
                    Assert.That(halo.Flip, Is.EqualTo(ChunkData.GetBit(c.DiagonalBits, cell)), $"diagonal of cell ({gi}, {gj})");
                    Assert.That(halo.Wet, Is.EqualTo(c.WetBits != null && ChunkData.GetBit(c.WetBits, cell)), $"wet of cell ({gi}, {gj})");
                    checkedN++;
                }
            }
        }

        Assert.That(checkedN, Is.GreaterThan(2000));
    }
}

/// <summary>PropTable over a multi-model, multi-variant source: grouping, palette variants and fallback, footprints.</summary>
public sealed class PropTableTests
{
    private sealed class TwoModels : P.IPropSource
    {
        public string Identity => "test-2";

        public IReadOnlyList<P.PropChoice> Query(in P.PropQuery q) => q.Class == P.ScatterClass.Tree
            ?
            [
                new("t.a.color1", "t.a", "color1", 1, 2.0, 5, 0.8, 1.2, "green", "mid"),
                new("t.a.color2", "t.a", "color2", 1, 2.5, 5, 0.8, 1.2, "emerald", "mid"),
                new("t.b.color3", "t.b", "color3", 1, 1.0, 4, 1.0, 1.0, "yellow_green", "light"),
            ]
            : [];
    }

    [Test]
    public void Groups_Variants_ByModel_PicksThePaletteVariant_AndFallsBack()
    {
        var t = new P.PropTable(new TwoModels());
        Assert.That(t.AssetIds, Is.EqualTo(new[] { "t.a.color1", "t.a.color2", "t.b.color3" }), "ordinal, deterministic indices");
        P.PropModel[] m = t.Models(P.ScatterClass.Tree, "temperate");
        Assert.That(m.Select(x => x.Model), Is.EqualTo(new[] { "t.a", "t.b" }));
        Assert.That(m[0].FootprintM, Is.EqualTo(2.5), "a model's footprint is its widest variant");
        // temperate: dominant hues [green, emerald, green] by grove noise; accent when accentU < 0.14 (first accent: yellow_green).
        Assert.That(P.PropTable.Variant(m[0], P.ScatterClass.Tree, "temperate", 0.1, 0.9, 0), Is.EqualTo((ushort)0), "grove → green");
        Assert.That(P.PropTable.Variant(m[0], P.ScatterClass.Tree, "temperate", 0.5, 0.9, 0), Is.EqualTo((ushort)1), "grove → emerald");
        Assert.That(P.PropTable.Variant(m[0], P.ScatterClass.Tree, "temperate", 0.5, 0.1, 0), Is.EqualTo((ushort)0), "accent missing on t.a → fallback");
        Assert.That(P.PropTable.Variant(m[1], P.ScatterClass.Tree, "temperate", 0.1, 0.1, 0), Is.EqualTo((ushort)2), "t.b: only yellow_green → the accent");
        Assert.That(P.PropTable.Variant(m[1], P.ScatterClass.Tree, "temperate", 0.1, 0.9, 0), Is.EqualTo((ushort)2), "t.b: green missing → fallback");
        Assert.That(t.MaxFootprintM, Is.EqualTo(2.5 * 1.2).Within(1e-12));
        Assert.That(t.ClassFootprintM[(int)P.ScatterClass.Tree], Is.EqualTo(2.5 * 1.2).Within(1e-12));
        Assert.That(t.ClassFootprintM[(int)P.ScatterClass.Grass], Is.EqualTo(0));
        Assert.That(t.Models(P.ScatterClass.Tree, null), Is.Empty);
    }

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void RoadMask_Holds_EvenWhenTheRoadShoulderIsNarrowerThanTheClearance()
    {
        // Shoulder 0.5 m: the shared road index reaches 3 m, but clearance + footprint is ~5.4 m (placeholder tree 1.9 × 1.2).
        var p = new WorldParams { SizeM = 16384, Road = new RoadParams { ShoulderM = 0.5 } };
        WorldPlan plan = WorldGenerator.Plan(1, p);
        Road road = plan.Roads.Roads.OrderByDescending(r => r.X.Length).First();
        WorldGrid g = plan.Grid;
        int mid = road.X.Length / 2, size = g.CellsPerChunk;
        int cx = (int)Math.Floor((road.X[mid] - g.OriginM) / (size * g.SpacingM)), cz = (int)Math.Floor((road.Z[mid] - g.OriginM) / (size * g.SpacingM));
        double[] fps = [.. plan.AssetInfo().Select(a => a.FootprintM)];
        int near = 0;
        for (int dz = -1; dz <= 1; dz++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                ChunkData c = WorldGenerator.BakeChunk(plan, cx + dx, cz + dz);
                foreach (PropInstance i in c.Instances.Where(i => (i.Flags & 15) < P.ScatterClasses.Count)) // dressing: DressingTests (bridges stand on roads)
                {
                    double x = c.OriginX + i.X, z = c.OriginZ + i.Z, fp = fps[i.Asset] * i.Scale / ChunkCodec.ScaleOne;
                    double clear = p.Road.WidthM / 2 + p.Scatter.RoadClearanceM + fp;
                    if (plan.ScatterRoadIndex.Nearest(x, z, out _, out _, out _, out double dist))
                    {
                        near++;
                        Assert.That(dist, Is.GreaterThanOrEqualTo(clear - 1e-6), $"instance on the road clearance at ({x}, {z})");
                    }
                }
            }
        }

        Assert.That(near, Is.GreaterThan(0), "some instances must lie within the scatter index reach for the check to bite");
    }
}

/// <summary>The class tables agree with each other, and dressing assets never widen the scatter reaches (review 2026-11-07).</summary>
public sealed class ClassTableTests
{
    private sealed class TreeAndBuilding : P.IPropSource
    {
        public string Identity => "test-dress";

        public IReadOnlyList<P.PropChoice> Query(in P.PropQuery q)
            => q.Class == P.ScatterClass.Tree ? [new("t.a", "t.a", "", 1, 2.0, 5, 1, 1)] : [];

        public IReadOnlyList<P.PropChoice> Dressing(string role)
            => role == "building:home" ? [new("b.home.blue", "b.home", "blue", 1, 10.0, 9, 1, 1)] : [];
    }

    [Test]
    public void DressingAssets_JoinTheTable_AsBuildings_ButNotTheScatterReaches()
    {
        var t = new P.PropTable(new TreeAndBuilding());
        int b = Array.IndexOf(t.AssetIds, "b.home.blue");
        Assert.That(b, Is.GreaterThanOrEqualTo(0));
        Assert.That(t.AssetClasses[b], Is.EqualTo(P.ScatterClass.Building));
        Assert.That(t.MaxFootprintM, Is.EqualTo(2.0), "a 10 m building must not widen every scatter search");
        Assert.That(t.ClassFootprintM.Max(), Is.EqualTo(2.0));
        Assert.That(t.DressingFootprintM, Is.EqualTo(10.0));
        Assert.That(t.DressingModels("building:home").Single().Variants["blue"], Is.EqualTo((ushort)b));
    }

    [Test]
    public void ClassTables_HaveOneEntryPerScatterClass_AndRankIsAPermutation()
    {
        Assert.That(new Mmorpg.Terra.Params.ScatterParams().ByClass().Length, Is.EqualTo(P.ScatterClasses.Count));
        Assert.That(P.ScatterClasses.Rank.Order(), Is.EqualTo(Enumerable.Range(0, P.ScatterClasses.Count)));
        Assert.That(Enum.GetValues<P.ScatterClass>().Length, Is.EqualTo(P.ScatterClasses.AllCount));
        Assert.That(P.ScatterClasses.AllCount, Is.LessThanOrEqualTo(16), "the class lives in flags bits 0-3");
        Assert.That(
            () => P.PlaceholderPropSource.Instance.Query(new P.PropQuery(P.ScatterClass.Building, "temperate")),
            Throws.TypeOf<ArgumentOutOfRangeException>(), "dressing classes are not scatter queries");
    }

    [Test]
    public void DetMath_MatchesTheLibrary_WithinRounding()
    {
        double worst = 0;
        for (int k = -20000; k <= 20000; k++)
        {
            double a = k * 0.001234567;
            (double s, double c) = Mmorpg.Terra.Core.DetMath.SinCos(a);
            worst = Math.Max(worst, Math.Max(Math.Abs(s - Math.Sin(a)), Math.Abs(c - Math.Cos(a))));
            double y = Math.Sin(k * 0.7) * k, x = Math.Cos(k * 1.3) * (k - 3);
            worst = Math.Max(worst, Math.Abs(Mmorpg.Terra.Core.DetMath.Atan2(y, x) - Math.Atan2(y, x)));
        }

        Assert.That(worst, Is.LessThan(1e-13), "agrees with libm to rounding: same geometry, only the bits are now ours");
        Assert.That(Mmorpg.Terra.Core.DetMath.Atan2(0, 0), Is.EqualTo(0));
        Assert.That(Mmorpg.Terra.Core.DetMath.Atan2(0, -1), Is.EqualTo(Math.PI).Within(1e-15));
    }

    private sealed class OversizedClutter : P.IPropSource
    {
        public string Identity => "test-scale";

        public IReadOnlyList<P.PropChoice> Query(in P.PropQuery q) => [];

        // The shape of the catalogue-43 Hex bug: a prop curated at building scale (a 9.46 m cart) next to a sane barrel.
        public IReadOnlyList<P.PropChoice> Dressing(string role) => role == "street"
            ? [new("hex.cart", "hex.cart", "", 1, 6.2, 9.46, 1, 1), new("hex.barrel", "hex.barrel", "", 1, 0.5, 1.0, 1, 1)]
            : [];
    }

    [Test]
    public void DressingRoles_DropImplausibleSizes()
    {
        var t = new P.PropTable(new OversizedClutter());
        P.PropModel[] street = t.DressingModels("street");
        Assert.That(street.Select(m => m.Model), Is.EqualTo(new[] { "hex.barrel" }), "a 9.46 m cart is not street clutter (the permanent guard)");
        Assert.That(P.DressingRoles.HeightRange("street").Max, Is.LessThan(3.5), "street clutter stays near door height (a canopy cart is 3.3 m)");
    }
}
