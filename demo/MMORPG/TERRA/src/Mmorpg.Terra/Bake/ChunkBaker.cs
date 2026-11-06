using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Core;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;

namespace Mmorpg.Terra.Bake;

/// <summary>
/// The fine tier: every post, cell and instance of a chunk as a pure function of <c>(WorldPlan, global index)</c>.
/// No neighbour filter, no shared mutable state: chunks bake in any order, alone or in parallel, to the same bytes.
/// </summary>
internal static class ChunkBaker
{

    public static ChunkData Bake(WorldPlan plan, int cx, int cz)
    {
        WorldGrid g = plan.Grid;
        if (!g.ContainsChunk(cx, cz))
        {
            throw new ArgumentOutOfRangeException(nameof(cx), $"chunk ({cx}, {cz}) is outside a {g.ChunksPerSide}² world");
        }

        int n = g.CellsPerChunk;
        int gx0 = cx * n;
        int gz0 = cz * n;
        var c = new ChunkData(cx, cz, g.PostCoord(gx0), g.PostCoord(gz0), g.SpacingM, n);

        int pps = n + 1;
        var water = new float[pps * pps];
        var inWater = new bool[pps * pps];
        bool anyWater = false;
        for (int j = 0; j < pps; j++)
        {
            for (int i = 0; i < pps; i++)
            {
                PostSample s = SamplePost(plan, gx0 + i, gz0 + j);
                int k = j * pps + i;
                c.Heights[k] = s.Ground;
                water[k] = s.Water;
                inWater[k] = s.InWater;
                anyWater |= s.InWater;
            }
        }

        byte[] wet = anyWater ? new byte[c.DiagonalBits.Length] : null;
        BiomeParams bp = plan.Params.Biome;
        for (int j = 0; j < n; j++)
        {
            for (int i = 0; i < n; i++)
            {
                int cell = j * n + i;
                int k00 = j * pps + i, k10 = k00 + 1, k01 = k00 + pps, k11 = k01 + 1;
                float h00 = c.Heights[k00], h10 = c.Heights[k10], h01 = c.Heights[k01], h11 = c.Heights[k11];
                ChunkData.SetBit(c.DiagonalBits, cell, ChooseDiagonal(h00, h10, h01, h11));
                bool cellWet = inWater[k00] || inWater[k10] || inWater[k01] || inWater[k11];
                if (cellWet)
                {
                    ChunkData.SetBit(wet, cell, true);
                }

                double mean = ((double)h00 + h10 + h01 + h11) * 0.25;
                double x = g.PostCoord(gx0 + i) + g.SpacingM / 2, z = g.PostCoord(gz0 + j) + g.SpacingM / 2;
                c.Surface[cell] = CellSurface(plan, bp, x, z, mean, cellWet);
            }
        }

        if (anyWater)
        {
            c.Water = water;
            c.WetBits = wet;
        }

        return c;
    }

    /// <summary>A fine post: ground height, water surface (= ground when dry) and whether it is in a lake or river.</summary>
    internal readonly record struct PostSample(float Ground, float Water, bool InWater);

    /// <summary>
    /// Everything about global post <c>(gx, gz)</c>, computed in double and rounded to float once (D4). Depends only on the
    /// plan and the global index, which is what makes border posts — ground AND water — bit-identical between chunks (D7).
    /// </summary>
    internal static PostSample SamplePost(WorldPlan plan, int gx, int gz)
    {
        WorldGrid g = plan.Grid;
        double x = g.PostCoord(gx), z = g.PostCoord(gz);
        double h = plan.Water.Height.SampleCubic(x, z);
        ContinentParams cp = plan.Params.Continent;
        if (cp.Enabled && cp.DetailAmplitudeM > 0)
        {
            double land = Shape.Clamp01((h + 2) / 12);
            double wl = cp.DetailWavelengthM;
            h += cp.DetailAmplitudeM * land * Noise.Fbm(plan.Keys.Detail, x / wl, z / wl, 3);
        }

        WaterParams wp = plan.Params.Water;
        double waterLevel = double.NegativeInfinity;
        if (wp.Enabled)
        {
            // Lakes: bilinear lake mask over the coarse cells; level = the highest lake level among the four corners.
            CoarseGrid cg = plan.Water.Height;
            double gxc = (x - cg.OriginM) / cg.CellM, gzc = (z - cg.OriginM) / cg.CellM;
            int ci = Math.Clamp((int)Math.Floor(gxc), 0, cg.Posts - 2), cj = Math.Clamp((int)Math.Floor(gzc), 0, cg.Posts - 2);
            double tx = Shape.Clamp01(gxc - ci), tz = Shape.Clamp01(gzc - cj);
            double mask = 0, level = double.NegativeInfinity;
            for (int q = 0; q < 4; q++)
            {
                int ii = ci + (q & 1), jj = cj + (q >> 1);
                double lv = plan.Water.LakeLevel[jj * cg.Posts + ii];
                if (!double.IsNaN(lv))
                {
                    mask += ((q & 1) == 1 ? tx : 1 - tx) * ((q >> 1) == 1 ? tz : 1 - tz);
                    level = Math.Max(level, lv);
                }
            }

            if (mask > 0.5)
            {
                waterLevel = level;
                h = Math.Min(h, level - wp.LakeShoreDepthM * (mask - 0.5) * 4);
            }
            else if (!double.IsNegativeInfinity(level) && h < level) // any corner is a lake (mask can be 0 on a cell edge)
            {
                // Near a lake, ground the cubic dips under the lake level is wet too: no dry trench beside standing water
                // (review A2). Ground is left as is; only the water surface is set.
                waterLevel = level;
            }

            // Rivers: every channel within reach carves (min) and wets (max), order-independent.
            plan.Water.Index.Carve(x, z, wp.BankWidthM, ref h, ref waterLevel);
        }

        float ground = (float)h; // the one rounding (D4)
        bool inWater = waterLevel > h;
        float water = inWater ? (float)waterLevel : ground;
        return new PostSample(ground, water, inWater);
    }

    /// <summary>Kept for tests and the M1 seam/frame suites: ground height only.</summary>
    internal static float HeightAt(WorldPlan plan, int gx, int gz) => SamplePost(plan, gx, gz).Ground;

    /// <summary>
    /// The cell's surface: lake/river bed when wet, else its biome from the coarse climate at the cell centre, jittered by
    /// SMOOTH noise (not white noise) so biome borders wander organically without salt-and-pepper single cells.
    /// </summary>
    private static byte CellSurface(WorldPlan plan, BiomeParams bp, double x, double z, double meanHeight, bool wet)
    {
        if (wet)
        {
            return meanHeight < 0 ? Surfaces.Seabed : IsLake(plan, x, z) ? Surfaces.LakeBed : Surfaces.RiverBed;
        }

        if (!bp.Enabled)
        {
            return meanHeight < 0 ? Surfaces.Seabed : Surfaces.Grassland;
        }

        double t = plan.Climate.Temperature.SampleLinear(x, z);
        double m = plan.Climate.Moisture.SampleLinear(x, z);
        double wl = bp.DitherWavelengthM;
        t += bp.DitherTempC * Noise.Fbm(plan.Keys.DitherT, x / wl, z / wl, 2);
        m += bp.DitherMoisture * Noise.Fbm(plan.Keys.DitherM, x / wl, z / wl, 2);
        // Beach width wobbles with the same smooth dither, so the sand line is not a contour of the coarse BFS.
        double sea = plan.Water.SeaDistance.SampleLinear(x, z) + bp.BeachWidthM * 0.5 * Noise.Fbm(plan.Keys.Beach, x / wl, z / wl, 2);
        return Surfaces.Biome(t, m, meanHeight, sea, bp);
    }

    private static bool IsLake(WorldPlan plan, double x, double z)
    {
        CoarseGrid cg = plan.Water.Height;
        int i = Math.Clamp((int)Math.Round((x - cg.OriginM) / cg.CellM), 0, cg.Posts - 1);
        int j = Math.Clamp((int)Math.Round((z - cg.OriginM) / cg.CellM), 0, cg.Posts - 1);
        return plan.Water.Kind[j * cg.Posts + i] == WaterStage.LakeCell;
    }

    /// <summary>
    /// <see langword="true"/> ⇒ split along (1,0)-(0,1). Picks the diagonal joining the pair of opposite posts with the smaller
    /// height difference, which keeps ridges and valleys sharp. Ties keep (0,0)-(1,1).
    /// </summary>
    internal static bool ChooseDiagonal(float h00, float h10, float h01, float h11)
        => Math.Abs((double)h10 - h01) < Math.Abs((double)h00 - h11);
}
