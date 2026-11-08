using System.Collections.Concurrent;
using System.Security.Cryptography;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using NUnit.Framework;

namespace Mmorpg.Terra.Tests;

/// <summary>
/// The chunk invariants of README §2/§3: seams bit-identical (D7), bakes deterministic, a chunk baked alone equal to the same
/// chunk from a full bake. T1 runs them on 2 km worlds; the 16 km runs are T2 (<c>Slow</c>).
/// </summary>
public class BakeInvariantTests
{
    private static readonly WorldParams Small = new() { SizeM = 1024, SpacingM = 4, CellsPerChunk = 64 }; // T1: Debug budget
    private static readonly WorldParams Small2k = new() { SizeM = 2048, SpacingM = 4, CellsPerChunk = 64 };
    private static readonly WorldParams Full = new() { SizeM = 16384, SpacingM = 4, CellsPerChunk = 64 };

    [Test]
    public void Seams_AreBitIdentical_Small() => AssertSeams(WorldGenerator.Plan(11, Small));

    [Test]
    [Category("Slow")]
    public void Seams_AreBitIdentical_16km() => AssertSeams(WorldGenerator.Plan(11, Full));

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void Bake_IsDeterministic_SerialVsParallel_AndAcrossPlans_Small() => AssertDeterministic(7, Small);

    [Test]
    [Category("Slow")]
    public void Bake_IsDeterministic_SerialVsParallel_AndAcrossPlans_16km() => AssertDeterministic(7, Full);

    /// <summary>T1 (R7, 2026-11-08): 512 m, 32-cell chunks — 16 chunks with every border kind, ~3 ms per chunk in Release.</summary>
    internal static readonly WorldParams Tiny = new() { SizeM = 512, SpacingM = 4, CellsPerChunk = 32 };

    [Test]
    public void Bake_IsDeterministic_SerialVsParallel_AndAcrossPlans_Tiny() => AssertDeterministic(3, Tiny);

    [Test]
    public void ChunkBakedAlone_EqualsChunkFromFullBake_Tiny()
    {
        Dictionary<(int, int), byte[]> full = BakeAll(WorldGenerator.Plan(3, Tiny), parallel: true);
        WorldPlan fresh = WorldGenerator.Plan(3, Tiny); // a second plan, as a host serving one chunk would build
        foreach ((int cx, int cz) in new[] { (0, 0), (3, 3), (1, 2) })
        {
            Assert.That(ChunkCodec.Encode(WorldGenerator.BakeChunk(fresh, cx, cz)), Is.EqualTo(full[(cx, cz)]), $"chunk ({cx}, {cz})");
        }
    }

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void ChunkBakedAlone_EqualsChunkFromFullBake()
    {
        WorldPlan a = WorldGenerator.Plan(3, Small);
        Dictionary<(int, int), byte[]> full = BakeAll(a, parallel: true);
        WorldPlan fresh = WorldGenerator.Plan(3, Small); // a second plan, as a host serving one chunk would build
        foreach ((int cx, int cz) in new[] { (0, 0), (3, 3), (1, 2), (3, 0) })
        {
            Assert.That(ChunkCodec.Encode(WorldGenerator.BakeChunk(fresh, cx, cz)), Is.EqualTo(full[(cx, cz)]), $"chunk ({cx}, {cz})");
        }
    }

    [Test]
    public void Frame_NorthEastPeak_IsAtPositiveXNegativeZ_AndTopRightOfTheMap()
    {
        // Flat land with one authored peak placed north-east (D16: East = +X, North = −Z). Asymmetric on purpose.
        var p = Small2k with
        {
            Continent = new ContinentParams { Enabled = false, FlatHeightM = 10, Peaks = [new PeakSpec(600, -300, 200, 250)] },
        };
        WorldPlan plan = WorldGenerator.Plan(1, p);

        // Map raster: row 0 = north, column 0 = west. The highest post must be in the top-right quadrant.
        CoarseGrid h = plan.Continent.Height;
        int best = 0;
        for (int k = 1; k < h.Values.Length; k++)
        {
            if (h.Values[k] > h.Values[best])
            {
                best = k;
            }
        }

        int row = best / h.Posts, col = best % h.Posts;
        Assert.That(col, Is.GreaterThan(h.Posts / 2), "peak column should be east of centre");
        Assert.That(row, Is.LessThan(h.Posts / 2), "peak row should be north of centre (row 0 = north)");

        // Fine bake: the chunk holding (600, −300) is higher than its mirror (−600, 300).
        int side = plan.Grid.ChunksPerSide;
        int Chunk(double v) => (int)((v - plan.Grid.OriginM) / plan.Grid.ChunkSizeM);
        float peak = WorldGenerator.BakeChunk(plan, Chunk(600), Chunk(-300)).Heights.Max();
        float mirror = WorldGenerator.BakeChunk(plan, Chunk(-600), Chunk(300)).Heights.Max();
        Assert.That(peak, Is.GreaterThan(150f));
        Assert.That(mirror, Is.EqualTo(10f));
        Assert.That(side, Is.EqualTo(8));
    }

    [Test]
    public void Continent_MeetsTheLandFraction()
    {
        WorldPlan plan = WorldGenerator.Plan(5, Small2k with { Continent = new ContinentParams { LandFraction = 0.4 } });
        double[] v = plan.Continent.Height.Values;
        double land = v.Count(h => h > 0) / (double)v.Length;
        Assert.That(land, Is.EqualTo(0.4).Within(0.03)); // threshold is exact on the coast field; the height ramp blurs it slightly
    }

    internal static void AssertSeams(WorldPlan plan)
    {
        Dictionary<(int, int), byte[]> all = BakeAll(plan, parallel: true);
        int side = plan.Grid.ChunksPerSide;
        int n = plan.Grid.CellsPerChunk, pps = n + 1;
        var decoded = all.ToDictionary(kv => kv.Key, kv => ChunkCodec.Decode(kv.Value).Heights);
        long compared = 0, mismatches = 0;
        for (int cz = 0; cz < side; cz++)
        {
            for (int cx = 0; cx < side; cx++)
            {
                float[] h = decoded[(cx, cz)];
                if (cx + 1 < side)
                {
                    float[] e = decoded[(cx + 1, cz)];
                    for (int j = 0; j < pps; j++, compared++)
                    {
                        if (BitConverter.SingleToInt32Bits(h[j * pps + n]) != BitConverter.SingleToInt32Bits(e[j * pps]))
                        {
                            mismatches++;
                        }
                    }
                }

                if (cz + 1 < side)
                {
                    float[] s = decoded[(cx, cz + 1)];
                    for (int i = 0; i < pps; i++, compared++)
                    {
                        if (BitConverter.SingleToInt32Bits(h[n * pps + i]) != BitConverter.SingleToInt32Bits(s[i]))
                        {
                            mismatches++;
                        }
                    }
                }
            }
        }

        // Non-vacuity: the border heights must actually vary, or matching them proves nothing.
        var borderValues = new HashSet<float>();
        foreach (float[] h in decoded.Values)
        {
            for (int t = 0; t < pps; t++)
            {
                borderValues.Add(h[t]);
            }
        }

        Assert.That(borderValues.Count, Is.GreaterThan(100), "border heights should vary");
        TestContext.Out.WriteLine($"seam posts compared: {compared}, mismatches: {mismatches}");
        Assert.That(compared, Is.EqualTo(2L * side * (side - 1) * pps));
        Assert.That(mismatches, Is.Zero);
        AssertGroundSeams(all, side, n);
        AssertLightSeams(all, side, n);
    }

    /// <summary>
    /// AO and horizon bytes (schema 3) obey the seam rule too: computed from global posts, a world-anchored far lattice and
    /// contacts sorted canonically, so a border post stores identical bytes in both chunks (a mismatch shows as a light step).
    /// </summary>
    private static void AssertLightSeams(Dictionary<(int, int), byte[]> all, int side, int n)
    {
        int pps = n + 1;
        var d = all.ToDictionary(kv => kv.Key, kv => ChunkCodec.Decode(kv.Value));
        long compared = 0, mismatches = 0;
        var aoValues = new HashSet<byte>();
        for (int cz = 0; cz < side; cz++)
        {
            for (int cx = 0; cx < side; cx++)
            {
                ChunkData a = d[(cx, cz)];
                foreach (byte v in a.Ao)
                {
                    aoValues.Add(v);
                }

                if (cx + 1 < side)
                {
                    ChunkData e = d[(cx + 1, cz)];
                    for (int j = 0; j < pps; j++, compared++)
                    {
                        int ka = j * pps + n, kb = j * pps;
                        mismatches += a.Ao[ka] != e.Ao[kb] || !a.Horizon.AsSpan(ka * 8, 8).SequenceEqual(e.Horizon.AsSpan(kb * 8, 8)) ? 1 : 0;
                    }
                }

                if (cz + 1 < side)
                {
                    ChunkData sch = d[(cx, cz + 1)];
                    for (int i = 0; i < pps; i++, compared++)
                    {
                        int ka = n * pps + i, kb = i;
                        mismatches += a.Ao[ka] != sch.Ao[kb] || !a.Horizon.AsSpan(ka * 8, 8).SequenceEqual(sch.Horizon.AsSpan(kb * 8, 8)) ? 1 : 0;
                    }
                }
            }
        }

        TestContext.Out.WriteLine($"light seam posts compared: {compared}, mismatches: {mismatches}, distinct AO values: {aoValues.Count}");
        Assert.That(aoValues.Count, Is.GreaterThan(20), "AO must vary for the seam check to bite");
        Assert.That(mismatches, Is.Zero);
    }

    /// <summary>
    /// Ground colour posts (schema 2) obey the same seam rule: a border post's kernel reads global cells (halo
    /// classification), so both chunks must store the same RGB565. A mismatch shows as a colour step along chunk edges.
    /// </summary>
    private static void AssertGroundSeams(Dictionary<(int, int), byte[]> all, int side, int n)
    {
        int pps = n + 1;
        var ground = all.ToDictionary(kv => kv.Key, kv => ChunkCodec.Decode(kv.Value).Ground);
        long compared = 0, mismatches = 0;
        var values = new HashSet<ushort>();
        for (int cz = 0; cz < side; cz++)
        {
            for (int cx = 0; cx < side; cx++)
            {
                ushort[] g = ground[(cx, cz)];
                for (int t = 0; t < pps; t++)
                {
                    values.Add(g[t * pps + n]);
                }

                if (cx + 1 < side)
                {
                    ushort[] e = ground[(cx + 1, cz)];
                    for (int j = 0; j < pps; j++, compared++)
                    {
                        mismatches += g[j * pps + n] != e[j * pps] ? 1 : 0;
                    }
                }

                if (cz + 1 < side)
                {
                    ushort[] s = ground[(cx, cz + 1)];
                    for (int i = 0; i < pps; i++, compared++)
                    {
                        mismatches += g[n * pps + i] != s[i] ? 1 : 0;
                    }
                }
            }
        }

        TestContext.Out.WriteLine($"ground seam posts compared: {compared}, mismatches: {mismatches}, distinct border colours: {values.Count}");
        Assert.That(values.Count, Is.GreaterThan(20), "border ground colours should vary");
        Assert.That(mismatches, Is.Zero);
    }

    private static void AssertDeterministic(ulong seed, WorldParams p)
    {
        Dictionary<(int, int), byte[]> a = BakeAll(WorldGenerator.Plan(seed, p), parallel: true);
        Dictionary<(int, int), byte[]> b = BakeAll(WorldGenerator.Plan(seed, p), parallel: false);
        Assert.That(a.Count, Is.EqualTo(b.Count));
        foreach (((int, int) key, byte[] bytes) in a)
        {
            Assert.That(SHA256.HashData(bytes), Is.EqualTo(SHA256.HashData(b[key])), $"chunk {key}");
        }
    }

    internal static Dictionary<(int, int), byte[]> BakeAll(WorldPlan plan, bool parallel)
    {
        int side = plan.Grid.ChunksPerSide;
        var result = new ConcurrentDictionary<(int, int), byte[]>();
        void One(int k) => result[(k % side, k / side)] = ChunkCodec.Encode(WorldGenerator.BakeChunk(plan, k % side, k / side));
        if (parallel)
        {
            Parallel.For(0, side * side, One);
        }
        else
        {
            for (int k = 0; k < side * side; k++)
            {
                One(k);
            }
        }

        return new Dictionary<(int, int), byte[]>(result);
    }
}
