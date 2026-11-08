using Mmorpg.Terra.Bake;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using NUnit.Framework;

namespace Mmorpg.Terra.Tests;

/// <summary>M2 acceptance checks over all 10 seeds: T2 (README §6, R7).</summary>
[Category("Slow")]
public sealed class WaterInvariantTests() : WaterInvariantChecks(10);

/// <summary>The same checks on 2 seeds. Slow since R7 (2026-11-08): its OneTimeSetUp plans two 8 km worlds (seconds of
/// fixture time outside the per-test durations); T1 keeps the water seams on a tiny lake (TinyWorldTests).</summary>
[Category("Slow")]
public sealed class WaterInvariantSmokeTests() : WaterInvariantChecks(2);

/// <summary>M2 acceptance checks (README §7): rivers, lakes, biome borders, water seams, fine-tier water.</summary>
public abstract class WaterInvariantChecks(int seedCount)
{
    private static readonly WorldParams World8 = new() { SizeM = 8192, SpacingM = 4, CellsPerChunk = 64 };

    // Plans built once per fixture (instance state, not a static: R5). Re-planning 10 worlds per test broke the T1 budget.
    private Dictionary<ulong, WorldPlan> _plans;

    [OneTimeSetUp]
    public void BuildPlans()
    {
        var plans = new WorldPlan[seedCount];
        Parallel.For(0, seedCount, k => plans[k] = WorldGenerator.Plan((ulong)(k + 1), World8));
        _plans = Enumerable.Range(0, seedCount).ToDictionary(k => (ulong)(k + 1), k => plans[k]);
    }

    private IEnumerable<ulong> Seeds() => Enumerable.Range(1, seedCount).Select(s => (ulong)s);

    private WorldPlan Plan(ulong seed) => _plans[seed];

    [Test]
    public void EveryRiverCell_DrainsToSeaOrLake()
    {
        int rivers = 0;
        foreach (ulong seed in Seeds())
        {
            WaterResult w = Plan(seed).Water;
            rivers += w.Rivers.Length;
            for (int k = 0; k < w.Kind.Length; k++)
            {
                if (w.Kind[k] != WaterStage.RiverCell)
                {
                    continue;
                }

                int c = k, guard = 0;
                while (w.Kind[c] is WaterStage.RiverCell or WaterStage.Land && w.Downstream[c] >= 0 && guard++ < w.Kind.Length)
                {
                    c = w.Downstream[c];
                }

                Assert.That(w.Kind[c], Is.AnyOf(WaterStage.Sea, WaterStage.LakeCell), $"seed {seed}: river cell {k} ends on kind {w.Kind[c]}");
            }
        }

        TestContext.Out.WriteLine($"rivers over 10 seeds: {rivers}");
        Assert.That(rivers, Is.GreaterThan(seedCount), "the default parameters should make rivers");
    }

    [Test]
    public void RiverSurfaceAndBed_NeverRiseDownstream()
    {
        foreach (ulong seed in Seeds())
        {
            foreach (River r in Plan(seed).Water.Rivers)
            {
                for (int k = 1; k < r.S.Length; k++)
                {
                    Assert.That(r.S[k], Is.LessThanOrEqualTo(r.S[k - 1] + 1e-9), $"seed {seed}: surface rises at {k}");
                    Assert.That(r.S[k] - r.Depth[k], Is.LessThanOrEqualTo(r.S[k - 1] - r.Depth[k - 1] + 1e-9), $"seed {seed}: bed rises at {k}");
                }
            }
        }
    }

    [Test]
    public void Lakes_AreFlat_AndNotAboveTheirRim()
    {
        int lakes = 0;
        foreach (ulong seed in Seeds())
        {
            WaterResult w = Plan(seed).Water;
            int n = w.Height.Posts;
            lakes += w.Lakes.Length;
            for (int k = 0; k < w.Kind.Length; k++)
            {
                if (w.Kind[k] != WaterStage.LakeCell)
                {
                    continue;
                }

                double level = w.LakeLevel[k];
                int i = k % n, j = k / n;
                foreach ((int di, int dj) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
                {
                    int ni = i + di, nj = j + dj;
                    if ((uint)ni >= (uint)n || (uint)nj >= (uint)n)
                    {
                        continue;
                    }

                    int nb = nj * n + ni;
                    if (w.Kind[nb] == WaterStage.LakeCell)
                    {
                        Assert.That(w.LakeLevel[nb], Is.EqualTo(level), $"seed {seed}: lake not flat at {k}");
                    }
                    else
                    {
                        Assert.That(w.Height.Values[nb], Is.GreaterThanOrEqualTo(level - 1e-9), $"seed {seed}: rim below level at {nb}");
                    }
                }
            }
        }

        TestContext.Out.WriteLine($"lakes over 10 seeds: {lakes}");
    }

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void BiomeBorders_HaveAlmostNoSingleCellIslands()
    {
        long cells = 0, islands = 0;
        foreach (ulong seed in Seeds())
        {
            WorldPlan plan = Plan(seed);
            int side = plan.Grid.ChunksPerSide;
            foreach ((int cx, int cz) in new[] { (side / 2, side / 2), (side / 3, side / 2), (side / 2, side / 3), (2 * side / 3, 2 * side / 3) })
            {
                ChunkData c = WorldGenerator.BakeChunk(plan, cx, cz);
                int n = c.CellsPerChunk;
                for (int j = 1; j < n - 1; j++)
                {
                    for (int i = 1; i < n - 1; i++)
                    {
                        byte s = c.Surface[j * n + i];
                        byte a = c.Surface[j * n + i - 1];
                        cells++;
                        if (a != s && c.Surface[j * n + i + 1] == a && c.Surface[(j - 1) * n + i] == a && c.Surface[(j + 1) * n + i] == a)
                        {
                            islands++;
                        }
                    }
                }
            }
        }

        double ratio = (double)islands / cells;
        TestContext.Out.WriteLine($"single-cell islands: {islands} / {cells} = {ratio:P3}");
        Assert.That(ratio, Is.LessThan(0.001));
    }

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void WaterPosts_AreBitIdenticalAcrossChunkEdges()
    {
        long wetEdges = 0, wetZEdges = 0;
        foreach (ulong seed in Seeds().Take(Math.Min(3, seedCount)))
        {
            WorldPlan plan = Plan(seed);
            // T1 checks a central window of chunks (Debug budget); T2 checks the whole world.
            int full = plan.Grid.ChunksPerSide, n = plan.Grid.CellsPerChunk, pps = n + 1;
            int side = seedCount >= 10 ? full : Math.Min(full, 12), off = (full - side) / 2;
            var chunks = new ChunkData[side, side];
            Parallel.For(0, side * side,
                k => chunks[k % side, k / side] = ChunkCodec.Decode(ChunkCodec.Encode(WorldGenerator.BakeChunk(plan, off + k % side, off + k / side))));
            float W(ChunkData c, int k) => c.Water is null ? c.Heights[k] : c.Water[k];
            for (int cz = 0; cz < side; cz++)
            {
                for (int cx = 0; cx + 1 < side; cx++)
                {
                    ChunkData a = chunks[cx, cz], b = chunks[cx + 1, cz];
                    for (int j = 0; j < pps; j++)
                    {
                        float wa = W(a, j * pps + n), wb = W(b, j * pps);
                        Assert.That(BitConverter.SingleToInt32Bits(wa), Is.EqualTo(BitConverter.SingleToInt32Bits(wb)),
                            $"seed {seed} x-edge ({cx},{cz}) post {j}");
                        if (wa > a.Heights[j * pps + n])
                        {
                            wetEdges++;
                        }
                    }
                }
            }

            for (int cz = 0; cz + 1 < side; cz++)
            {
                for (int cx = 0; cx < side; cx++)
                {
                    ChunkData a = chunks[cx, cz], b = chunks[cx, cz + 1];
                    for (int i = 0; i < pps; i++)
                    {
                        Assert.That(BitConverter.SingleToInt32Bits(W(a, n * pps + i)), Is.EqualTo(BitConverter.SingleToInt32Bits(W(b, i))),
                            $"seed {seed} z-edge ({cx},{cz}) post {i}");
                        if (W(a, n * pps + i) > a.Heights[n * pps + i])
                        {
                            wetZEdges++;
                        }
                    }
                }
            }
        }

        TestContext.Out.WriteLine($"wet edge posts checked: x-edges {wetEdges}, z-edges {wetZEdges}");
        Assert.That(wetEdges, Is.GreaterThan(0), "the check must cross some water on x-edges to mean anything");
        Assert.That(wetZEdges, Is.GreaterThan(0), "the check must cross some water on z-edges to mean anything");
    }

    [Test]
    public void FineTier_NoDryPostBelowAnAdjacentLakeLevel()
    {
        long checkedPosts = 0;
        foreach (ulong seed in Seeds().Take(Math.Min(4, seedCount)))
        {
            WorldPlan plan = Plan(seed);
            WaterResult w = plan.Water;
            CoarseGrid cg = w.Height;
            WorldGrid g = plan.Grid;
            double ratio = cg.CellM / g.SpacingM;
            for (int k = 0; k < w.Kind.Length; k += 7)
            {
                if (w.Kind[k] != WaterStage.LakeCell)
                {
                    continue;
                }

                // Every fine post in the 2×2 coarse cells around a lake cell.
                int ci = k % cg.Posts, cj = k / cg.Posts;
                int gx0 = (int)((ci - 1) * ratio), gz0 = (int)((cj - 1) * ratio);
                for (int gz = Math.Max(0, gz0); gz <= Math.Min(g.CellsPerSide, gz0 + 2 * (int)ratio); gz += 2)
                {
                    for (int gx = Math.Max(0, gx0); gx <= Math.Min(g.CellsPerSide, gx0 + 2 * (int)ratio); gx += 2)
                    {
                        ChunkBaker.PostSample s = ChunkBaker.SamplePost(plan, gx, gz);
                        if (s.Ground < w.LakeLevel[k] - 1e-3 && NearLake(w, cg, g.PostCoord(gx), g.PostCoord(gz)))
                        {
                            checkedPosts++;
                            Assert.That(s.InWater, Is.True, $"seed {seed}: dry post ({gx},{gz}) {s.Ground} below lake level {w.LakeLevel[k]}");
                        }
                    }
                }
            }
        }

        TestContext.Out.WriteLine($"posts below an adjacent lake level checked: {checkedPosts}");
        Assert.That(checkedPosts, Is.GreaterThan(0));
    }

    [Test]
    public void FineTier_EveryPostInsideAChannel_IsWet()
    {
        long checkedPosts = 0;
        foreach (ulong seed in Seeds().Take(Math.Min(4, seedCount)))
        {
            WorldPlan plan = Plan(seed);
            WorldGrid g = plan.Grid;
            foreach (River r in plan.Water.Rivers)
            {
                for (int k = 0; k + 1 < r.X.Length; k += 3)
                {
                    // A post well inside the channel (≤ 30 % of the half-width from the centreline), anywhere along the river.
                    double x = r.X[k], z = r.Z[k];
                    int gx = (int)Math.Round((x - g.OriginM) / g.SpacingM), gz = (int)Math.Round((z - g.OriginM) / g.SpacingM);
                    double px = g.PostCoord(gx), pz = g.PostCoord(gz);
                    if (Math.Sqrt((px - x) * (px - x) + (pz - z) * (pz - z)) > 0.3 * r.Width[k] / 2
                        || gx < 0 || gz < 0 || gx > g.CellsPerSide || gz > g.CellsPerSide)
                    {
                        continue;
                    }

                    ChunkBaker.PostSample s = ChunkBaker.SamplePost(plan, gx, gz);
                    if (s.Ground >= 0)
                    {
                        checkedPosts++;
                        Assert.That(s.InWater, Is.True, $"seed {seed}: dry post inside a channel at ({px}, {pz})");
                    }
                }
            }
        }

        TestContext.Out.WriteLine($"channel posts checked: {checkedPosts}");
        Assert.That(checkedPosts, Is.GreaterThan(0));
    }

    private static bool NearLake(WaterResult w, CoarseGrid cg, double x, double z)
    {
        int ci = Math.Clamp((int)Math.Floor((x - cg.OriginM) / cg.CellM), 0, cg.Posts - 2);
        int cj = Math.Clamp((int)Math.Floor((z - cg.OriginM) / cg.CellM), 0, cg.Posts - 2);
        for (int q = 0; q < 4; q++)
        {
            if (w.Kind[(cj + (q >> 1)) * cg.Posts + ci + (q & 1)] == WaterStage.LakeCell)
            {
                return true;
            }
        }

        return false;
    }
}
