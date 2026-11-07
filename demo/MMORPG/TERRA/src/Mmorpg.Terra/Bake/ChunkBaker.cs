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
                // The section exists whenever any post stores a water value other than its ground (lake shores included), so a
                // shore post on a chunk edge holds the same value in both neighbours (D7 seams cover water too).
                anyWater |= s.InWater || BitConverter.SingleToInt32Bits(s.Water) != BitConverter.SingleToInt32Bits(s.Ground);
            }
        }

        byte[] wet = anyWater ? new byte[c.DiagonalBits.Length] : null;
        var cells = new CellInfo[n * n];
        for (int j = 0; j < n; j++)
        {
            for (int i = 0; i < n; i++)
            {
                int cell = j * n + i;
                int k00 = j * pps + i, k10 = k00 + 1, k01 = k00 + pps, k11 = k01 + 1;
                float h00 = c.Heights[k00], h10 = c.Heights[k10], h01 = c.Heights[k01], h11 = c.Heights[k11];
                bool cellWet = inWater[k00] || inWater[k10] || inWater[k01] || inWater[k11];
                if (cellWet)
                {
                    ChunkData.SetBit(wet, cell, true);
                }

                // One classification for the bake AND for the scatter's view of neighbour cells (Scatter.Cell): same inputs,
                // same function, so a cell decides identically whichever chunk asks (layer 7, README §3.1).
                double x = g.PostCoord(gx0 + i) + g.SpacingM / 2, z = g.PostCoord(gz0 + j) + g.SpacingM / 2;
                CellInfo ci = Zones.Classify(plan, x, z, h00, h10, h01, h11, cellWet) with
                {
                    W00 = water[k00], W10 = water[k10], W01 = water[k01], W11 = water[k11],
                };
                cells[cell] = ci;
                ChunkData.SetBit(c.DiagonalBits, cell, ci.Flip);
                c.Surface[cell] = ci.Surface;
            }
        }

        if (anyWater)
        {
            c.Water = water;
            c.WetBits = wet;
        }

        Dictionary<(int, int), CellInfo> halo = GroundColours(plan, c, gx0, gz0, cells);
        var contacts = new List<TerrainLight.Contact>();
        c.Instances = [.. Scatter.Bake(plan, gx0, gz0, n, cells, halo, contacts), .. Dressing.Bake(plan, gx0, gz0, n)];
        Dressing.Contacts(plan, gx0, gz0, n, contacts);
        TerrainLight.Bake(plan, c, gx0, gz0, contacts);
        c.Assets = [.. c.Instances.Select(q => q.Asset).Distinct().Order()];
        return c;
    }

    /// <summary>A fine post: ground height, water surface (= ground when dry) and whether it is in a lake or river.</summary>
    internal readonly record struct PostSample(float Ground, float Water, bool InWater);

    /// <summary>
    /// Everything about global post <c>(gx, gz)</c>, computed in double and rounded to float once (D4). Depends only on the
    /// plan and the global index, which is what makes border posts — ground AND water — bit-identical between chunks (D7).
    /// </summary>
    /// <summary>The terrain before pads, roads and water (coarse cubic + detail noise): what a far horizon sample needs.</summary>
    internal static double BaseHeight(WorldPlan plan, double x, double z)
    {
        double h = plan.Water.Height.SampleCubic(x, z);
        ContinentParams cp = plan.Params.Continent;
        if (cp.Enabled && cp.DetailAmplitudeM > 0)
        {
            double land = Shape.Clamp01((h + 2) / 12);
            double wl = cp.DetailWavelengthM;
            h += cp.DetailAmplitudeM * land * Noise.Fbm(plan.Keys.Detail, x / wl, z / wl, 3);
        }

        return h;
    }

    internal static PostSample SamplePost(WorldPlan plan, int gx, int gz) => Sample(plan, gx, gz, plan.Overlay);

    private static PostSample Sample(WorldPlan plan, int gx, int gz, ITerrainOverlay overlay)
    {
        WorldGrid g = plan.Grid;
        double x = g.PostCoord(gx), z = g.PostCoord(gz);
        double h = BaseHeight(plan, x, z);
        double h0 = h;

        // Layer 5: POI pads, flattened to their pad height with a blend ring. Candidates come in ascending id order.
        bool inPad = false;
        double blend = plan.Params.Poi.PadBlend;
        foreach (int id in plan.PadIndex.Candidates(x, z))
        {
            Poi q = plan.Pois[id];
            double dx = x - q.X, dz = z - q.Z;
            double d = Math.Sqrt(dx * dx + dz * dz);
            double outer = q.RadiusM * (1 + blend);
            if (d < outer)
            {
                h = Shape.Lerp(q.PadHeightM, h, Shape.SmoothStep(q.RadiusM, outer, d));
                inPad |= d < q.RadiusM;
            }
        }

        // Layer 6: road bed — cut/fill to the road profile across its width, shoulders blended. Pads win; on a bridge the
        // river keeps its channel (the bridge itself is M4 dressing).
        RoadParams rp = plan.Params.Road;
        bool onRoadBed = false;
        double roadDist = double.PositiveInfinity;
        if (!inPad && rp.Enabled && plan.Roads.Roads.Length > 0
            && plan.Roads.Index.Nearest(x, z, out int line, out int seg, out double t, out double rd))
        {
            Road road = plan.Roads.Roads[line];
            double half = rp.WidthM / 2;
            roadDist = rd;
            if (rd < half + rp.ShoulderM && !(road.Bridge[seg] || road.Bridge[seg + 1]))
            {
                double hr = road.H[seg] + (road.H[seg + 1] - road.H[seg]) * t;
                h = rd < half ? hr : Shape.Lerp(hr, h, Shape.SmoothStep(half, half + rp.ShoulderM, rd));
                onRoadBed = rd < half;
            }
        }

        WaterParams wp = plan.Params.Water;
        double waterLevel = double.NegativeInfinity;
        double nearLake = double.NegativeInfinity;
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

            nearLake = level;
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
            double lakeWater = waterLevel;
            plan.Water.Index.Carve(x, z, wp.BankWidthM, ref h, ref waterLevel);

            // A river never stands above the sea over ground under sea level: the coarse coastline can call a cell land where
            // the fine ground is already under the sea, and the river's profile then hung ~5 m above the sea plane at its mouth
            // (seed 1, 2026-11-07). There the river surface is the sea's; lakes keep their level (a basin under sea level can
            // hold a lake above it).
            if (waterLevel > lakeWater && h < WaterStage.SeaLevel)
            {
                waterLevel = Math.Max(lakeWater, WaterStage.SeaLevel);
            }
        }

        // DYNTR's overlay (ask A): after pads, roads and water, on dry posts only; water stays the base terrain's (see
        // ITerrainOverlay). A changed post is reverted when it is a corner of a wet cell, and never goes below the water it borders.
        if (overlay != null && !(waterLevel > h))
        {
            double level = Math.Max(waterLevel, nearLake);
            double ho = overlay.Height(x, z, h, new PostContext(h0, inPad, onRoadBed, roadDist, level));
            if (!double.IsFinite(ho))
            {
                throw new InvalidOperationException($"overlay height at ({x}, {z}) is {ho}");
            }

            if (BitConverter.DoubleToInt64Bits(ho) != BitConverter.DoubleToInt64Bits(h) && !TouchesWetCell(plan, gx, gz))
            {
                h = Math.Max(ho, level);
            }
        }

        float ground = (float)h; // the one rounding (D4)
        bool inWater = waterLevel > h;
        // Dry posts store their ground, EXCEPT beside a lake, where they store the lake level: the renderer then draws one
        // flat lake surface that runs under the shore and the terrain's depth test cuts the shoreline along the facets
        // (M2 visual note 1). Collision is unaffected: the wet bit, not the water value, says where water is.
        float water = inWater ? (float)waterLevel : !double.IsNegativeInfinity(nearLake) ? (float)nearLake : ground;
        return new PostSample(ground, water, inWater);
    }

    /// <summary>Whether any of the 8 posts around global post <c>(gx, gz)</c> is in water on the BASE terrain (the overlay's wet-cell rule).</summary>
    private static bool TouchesWetCell(WorldPlan plan, int gx, int gz)
    {
        int max = plan.Grid.CellsPerSide;
        for (int dj = -1; dj <= 1; dj++)
        {
            for (int di = -1; di <= 1; di++)
            {
                int i = gx + di, j = gz + dj;
                if ((di != 0 || dj != 0) && i >= 0 && j >= 0 && i <= max && j <= max && Sample(plan, i, j, null).InWater)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Kept for tests and the M1 seam/frame suites: ground height only.</summary>
    internal static float HeightAt(WorldPlan plan, int gx, int gz) => SamplePost(plan, gx, gz).Ground;

    /// <summary>
    /// The cell's surface: lake/river bed when wet, else its biome from the coarse climate at the cell centre, jittered by
    /// SMOOTH noise (not white noise) so biome borders wander organically without salt-and-pepper single cells.
    /// </summary>
    internal static byte CellSurface(WorldPlan plan, BiomeParams bp, double x, double z, double meanHeight, bool wet)
    {
        if (wet)
        {
            return meanHeight < 0 ? Surfaces.Seabed : IsLake(plan, x, z) ? Surfaces.LakeBed : Surfaces.RiverBed;
        }

        // DYNTR's overlay may paint dry cells (ask A); wet cells keep the base terrain's bed, above.
        if (plan.Overlay != null && plan.Overlay.TryGetSurface(x, z, out byte painted))
        {
            if (painted >= Surfaces.Table.Length)
            {
                throw new InvalidOperationException($"overlay surface {painted} at ({x}, {z}) is not a Surfaces.Table id");
            }

            return painted;
        }

        // Roads keep the biome surface underneath: the editor draws them as ribbons from world.json (a 5 m road on 4 m
        // cells would read as a diamond chain). Surfaces.Road stays reserved for a later collision material.
        foreach (int id in plan.PadIndex.Candidates(x, z))
        {
            Poi q = plan.Pois[id];
            if (q.Type == PoiType.Town && (x - q.X) * (x - q.X) + (z - q.Z) * (z - q.Z) < q.RadiusM * q.RadiusM && Dressing.IsDirt(plan, q, x, z))
            {
                return Surfaces.TownGround; // streets, plaza, yards; the rest of the pad keeps its biome ground
            }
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

    /// <summary>Kernel reach in cells around a post: cells whose centre lies within <see cref="GroundRadiusCells"/> contribute.</summary>
    private const int GroundRing = 2;

    private const double GroundRadiusCells = 2.2;

    /// <summary>
    /// The per-post ground colour (schema 2): a radial-weighted mean of the surface colours of the cells around each post
    /// (centres within 2.2 cells), times a gentle brightness noise (±6 %, ~36 m). Cells outside the chunk are classified
    /// from global posts (<see cref="Scatter.HaloCell"/>, proven equal to the owning chunk's bake), so a border post gets the
    /// same colour from both chunks. A continuous field: zone and biome transitions become gradients over ~10 m instead of
    /// cell-aligned blocks (mmo-main look notes, 2026-11-06).
    /// </summary>
    /// <returns>The halo cells it classified, keyed by global cell: the scatter reuses them instead of classifying again.</returns>
    private static Dictionary<(int, int), CellInfo> GroundColours(WorldPlan plan, ChunkData c, int gx0, int gz0, CellInfo[] cells)
    {
        int n = c.CellsPerChunk, pps = n + 1, ring = GroundRing, side = n + 2 * ring;
        var surf = new byte[side * side];
        var halo = new Dictionary<(int, int), CellInfo>((n + 2 * ring) * 4 * ring);
        int cellsPerSide = plan.Grid.CellsPerSide;
        for (int j = -ring; j < n + ring; j++)
        {
            for (int i = -ring; i < n + ring; i++)
            {
                byte sv;
                if (i >= 0 && j >= 0 && i < n && j < n)
                {
                    sv = cells[j * n + i].Surface;
                }
                else
                {
                    int gi = Math.Clamp(gx0 + i, 0, cellsPerSide - 1), gj = Math.Clamp(gz0 + j, 0, cellsPerSide - 1);
                    if (!halo.TryGetValue((gi, gj), out CellInfo hc))
                    {
                        hc = Scatter.HaloCell(plan, gi, gj);
                        halo[(gi, gj)] = hc;
                    }

                    sv = hc.Surface;
                }

                surf[(j + ring) * side + i + ring] = sv;
            }
        }

        double[] rgb = SurfaceRgb;
        WorldGrid g = plan.Grid;
        for (int pj = 0; pj <= n; pj++)
        {
            for (int pi = 0; pi <= n; pi++)
            {
                double r = 0, gr = 0, b = 0, wsum = 0;
                for (int dj = -ring; dj < ring; dj++)
                {
                    for (int di = -ring; di < ring; di++)
                    {
                        double ex = di + 0.5, ez = dj + 0.5, w = GroundRadiusCells - Math.Sqrt(ex * ex + ez * ez);
                        if (w <= 0)
                        {
                            continue;
                        }

                        int sv = surf[(pj + dj + ring) * side + pi + di + ring];
                        r += w * rgb[sv * 3];
                        gr += w * rgb[sv * 3 + 1];
                        b += w * rgb[sv * 3 + 2];
                        wsum += w;
                    }
                }

                double x = g.PostCoord(gx0 + pi), z = g.PostCoord(gz0 + pj);
                double tone = 1 + 0.06 * Noise.Fbm(plan.Keys.Palette ^ 0x6A09E667UL, x / 36, z / 36, 2);
                r = Math.Clamp(r / wsum * tone, 0, 1);
                gr = Math.Clamp(gr / wsum * tone, 0, 1);
                b = Math.Clamp(b / wsum * tone, 0, 1);
                c.Ground[pj * pps + pi] = (ushort)((int)Math.Round(r * 31) << 11 | (int)Math.Round(gr * 63) << 5 | (int)Math.Round(b * 31));
            }
        }

        return halo;
    }

    /// <summary>Surface colours as linear 0..1 RGB triples, parsed once from <see cref="Surfaces.Table"/>.</summary>
    private static readonly double[] SurfaceRgb = BuildSurfaceRgb();

    private static double[] BuildSurfaceRgb()
    {
        System.Collections.Immutable.ImmutableArray<SurfaceInfo> table = Surfaces.Table;
        var rgb = new double[table.Length * 3];
        for (int k = 0; k < table.Length; k++)
        {
            int v = Convert.ToInt32(table[k].Color[1..], 16);
            rgb[k * 3] = (v >> 16 & 255) / 255.0;
            rgb[k * 3 + 1] = (v >> 8 & 255) / 255.0;
            rgb[k * 3 + 2] = (v & 255) / 255.0;
        }

        return rgb;
    }
}
