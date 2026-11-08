using Mmorpg.Terra.Bake;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using NUnit.Framework;

namespace Mmorpg.Terra.Tests;

/// <summary>
/// T1 ports of Slow invariants (R7, 2026-11-08) on tiny worlds: the same assertions, on the few chunks that exercise them.
/// The full-world versions stay in the Slow category.
/// </summary>
public sealed class TinyWorldTests
{
    /// <summary>1024 m, 32-cell chunks, seed 5: one lake over ~19 of the 64 chunks (the smallest seeded world with water).</summary>
    private static readonly WorldParams TinyWet = new() { SizeM = 1024, SpacingM = 4, CellsPerChunk = 32 };

    [Test]
    public void WaterPosts_AreBitIdenticalAcrossChunkEdges_AroundALake()
    {
        WorldPlan plan = WorldGenerator.Plan(5, TinyWet);
        Assert.That(plan.Water.Lakes, Is.Not.Empty, "the fixture must hold a lake");

        // The chunk window covering every lake cell, one chunk of margin: the edges where water posts meet.
        CoarseGrid g = plan.Water.Height;
        double minX = double.MaxValue, minZ = double.MaxValue, maxX = double.MinValue, maxZ = double.MinValue;
        for (int k = 0; k < plan.Water.Kind.Length; k++)
        {
            if (plan.Water.Kind[k] != WaterStage.LakeCell)
            {
                continue;
            }

            double x = g.OriginM + (k % g.Posts) * g.CellM, z = g.OriginM + (k / g.Posts) * g.CellM;
            minX = Math.Min(minX, x);
            maxX = Math.Max(maxX, x);
            minZ = Math.Min(minZ, z);
            maxZ = Math.Max(maxZ, z);
        }

        int side = plan.Grid.ChunksPerSide, n = plan.Grid.CellsPerChunk, pps = n + 1;
        int C(double v) => Math.Clamp((int)Math.Floor((v - plan.Grid.OriginM) / plan.Grid.ChunkSizeM), 0, side - 1);
        int x0 = Math.Max(0, C(minX) - 1), x1 = Math.Min(side - 1, C(maxX) + 1);
        int z0 = Math.Max(0, C(minZ) - 1), z1 = Math.Min(side - 1, C(maxZ) + 1);
        int w = x1 - x0 + 1, h = z1 - z0 + 1;
        var chunks = new ChunkData[w, h];
        Parallel.For(0, w * h, k => chunks[k % w, k / w] = ChunkCodec.Decode(ChunkCodec.Encode(WorldGenerator.BakeChunk(plan, x0 + k % w, z0 + k / w))));

        float W(ChunkData c, int k) => c.Water is null ? c.Heights[k] : c.Water[k];
        long wet = 0;
        for (int cz = 0; cz < h; cz++)
        {
            for (int cx = 0; cx < w; cx++)
            {
                ChunkData a = chunks[cx, cz];
                for (int t = 0; t < pps; t++)
                {
                    if (cx + 1 < w)
                    {
                        float wa = W(a, t * pps + n), wb = W(chunks[cx + 1, cz], t * pps);
                        Assert.That(BitConverter.SingleToInt32Bits(wa), Is.EqualTo(BitConverter.SingleToInt32Bits(wb)), $"x-edge ({cx},{cz}) post {t}");
                        wet += wa > a.Heights[t * pps + n] ? 1 : 0;
                    }

                    if (cz + 1 < h)
                    {
                        float wa = W(a, n * pps + t), wb = W(chunks[cx, cz + 1], t);
                        Assert.That(BitConverter.SingleToInt32Bits(wa), Is.EqualTo(BitConverter.SingleToInt32Bits(wb)), $"z-edge ({cx},{cz}) post {t}");
                        wet += wa > a.Heights[n * pps + t] ? 1 : 0;
                    }
                }
            }
        }

        Assert.That(wet, Is.GreaterThan(0), "no wet post on any chunk edge: the check proved nothing");
    }
}
