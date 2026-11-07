using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Core;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using Mmorpg.Terra.Props;

namespace Mmorpg.Terra.Bake;

/// <summary>
/// Layer 8a — scatter that ignores chunk borders (README §3.2). Per class, a jittered grid in GLOBAL coordinates; every
/// decision about a candidate is a pure function of (plan, class, grid cell), so a chunk baked alone emits exactly the
/// instances the full bake gives it, and an instance near a border is decided identically by both neighbours.
/// <list type="number">
/// <item>One candidate per grid cell, within ±jitter/2 of the cell centre: two candidates of a class are ≥ (1 − jitter) × cell
/// apart by construction, so no same-class neighbour test is needed (a deliberate simplification of §3.2 step 3).</item>
/// <item>Kept if: density test (hash &lt; density(zone) for the class); masks (zone, not wet, not on a POI pad, clear of
/// roads, triangle slope ≤ class limit); farther than the larger footprint from every KEPT candidate of a higher-priority
/// class (tree &gt; rock &gt; bush &gt; grass), recomputed from global cells.</item>
/// <item>Ground contact: y = the collision triangle (the cell's diagonal bit) interpolated at (x, z), never a coarse height.</item>
/// </list>
/// Keep rank = the density hash as a quantile of the density, so the client's multiplier m draws exactly the instances a
/// density × m bake would keep (README §3.2, density sweep without regeneration).
/// </summary>
internal sealed class Scatter
{
    private readonly WorldPlan _plan;
    private readonly int _gx0, _gz0, _n;
    private readonly CellInfo[] _inChunk;
    private readonly Dictionary<(int, int), CellInfo> _halo;
    private readonly Dictionary<(int, int, int), Cand> _memo = [];
    private readonly ScatterClassParams[] _classes;
    private readonly PropTable _props;
    private readonly double _origin, _spacing;
    private readonly int _cellsPerSide;

    private readonly record struct Cand(bool Kept, double X, double Z, double Fp, ushort Asset, byte Rank, ushort Yaw, float Scale);

    private Scatter(WorldPlan plan, int gx0, int gz0, int n, CellInfo[] inChunk, Dictionary<(int, int), CellInfo> halo)
    {
        _halo = halo ?? [];
        _plan = plan;
        _gx0 = gx0;
        _gz0 = gz0;
        _n = n;
        _inChunk = inChunk;
        ScatterParams sp = plan.Params.Scatter;
        // Index = ScatterClass value; priority is ScatterClasses.Rank.
        _classes = [.. sp.ByClass().Select(c => c.Params)];
        _props = plan.Props;
        _origin = plan.Grid.OriginM;
        _spacing = plan.Grid.SpacingM;
        _cellsPerSide = plan.Grid.CellsPerSide;
    }

    /// <summary>
    /// The chunk's instances (chunk-local positions), sorted by class then grid cell. <paramref name="halo"/>: cells of other
    /// chunks already classified by the caller (the ground colour ring), reused and extended here; null starts empty.
    /// </summary>
    public static PropInstance[] Bake(WorldPlan plan, int gx0, int gz0, int n, CellInfo[] inChunk, Dictionary<(int, int), CellInfo> halo = null,
        List<TerrainLight.Contact> contacts = null)
    {
        if (!plan.Params.Scatter.Enabled || plan.Props.AssetIds.Length == 0)
        {
            return [];
        }

        var s = new Scatter(plan, gx0, gz0, n, inChunk, halo);
        return s.Emit(contacts);
    }

    /// <summary>Contact darkening strength per scatter class (0 = none): the large, grounded props only.</summary>
    private static double ContactStrength(ScatterClass c) => c switch
    {
        ScatterClass.Tree or ScatterClass.TreeAncient => 0.35,
        ScatterClass.Rock => 0.3,
        ScatterClass.Bush => 0.2,
        ScatterClass.Log => 0.15,
        _ => 0,
    };

    private PropInstance[] Emit(List<TerrainLight.Contact> contacts)
    {
        double x0 = _plan.Grid.PostCoord(_gx0), z0 = _plan.Grid.PostCoord(_gz0), size = _n * _spacing;
        var result = new List<PropInstance>();
        for (int k = 0; k < _classes.Length; k++)
        {
            double c = _classes[k].CellM, strength = contacts == null ? 0 : ContactStrength((ScatterClass)k);
            // Contact darkening reaches posts beyond the chunk: candidates within the margin of the chunk contribute (decided
            // by the same pure Eval, so a border post sees the same contacts from both chunks).
            double m = strength > 0 ? _plan.ContactMarginM : 0;
            // Jitter ≤ 0.8 keeps every candidate inside its own grid cell, so only cells overlapping the chunk can hold one of
            // its instances (the former ±1 ring was always discarded, review 2026-11-06).
            int a0 = (int)Math.Floor((x0 - m - _origin) / c), a1 = (int)Math.Floor((x0 + size + m - _origin) / c);
            int b0 = (int)Math.Floor((z0 - m - _origin) / c), b1 = (int)Math.Floor((z0 + size + m - _origin) / c);
            for (int b = b0; b <= b1; b++)
            {
                for (int a = a0; a <= a1; a++)
                {
                    Cand q = Eval(k, a, b);
                    if (!q.Kept)
                    {
                        continue;
                    }

                    if (strength > 0 && q.X >= x0 - m && q.X < x0 + size + m && q.Z >= z0 - m && q.Z < z0 + size + m)
                    {
                        contacts.Add(TerrainLight.Contact.Disc(q.X, q.Z, q.Fp, strength, false));
                    }

                    if (q.X < x0 || q.X >= x0 + size || q.Z < z0 || q.Z >= z0 + size)
                    {
                        continue;
                    }

                    float y = (float)(k == (int)ScatterClass.WaterPlant ? WaterAt(q.X, q.Z) : Ground(q.X, q.Z));
                    result.Add(PropInstances.Local(q.Asset, q.Rank, (byte)k, q.X, y, q.Z, x0, z0, size, q.Yaw, q.Scale));
                }
            }
        }

        return [.. result];
    }

    private Cand Eval(int k, int a, int b)
    {
        if (_memo.TryGetValue((k, a, b), out Cand hit))
        {
            return hit;
        }

        Cand r = Decide(k, a, b);
        _memo[(k, a, b)] = r;
        return r;
    }

    private Cand Decide(int k, int a, int b)
    {
        ScatterClassParams cp = _classes[k];
        ulong h = Hash64.Of(_plan.Keys.Scatter, (ulong)k, a, b);
        double c = cp.CellM, j = cp.Jitter;
        double x = _origin + (a + 0.5 + j * (Hash64.ToUnit(Hash64.Mix(h ^ 1)) - 0.5)) * c;
        double z = _origin + (b + 0.5 + j * (Hash64.ToUnit(Hash64.Mix(h ^ 2)) - 0.5)) * c;
        int gi = (int)Math.Floor((x - _origin) / _spacing), gj = (int)Math.Floor((z - _origin) / _spacing);
        if (gi < 0 || gj < 0 || gi >= _cellsPerSide || gj >= _cellsPerSide)
        {
            return default;
        }

        CellInfo ci = Cell(gi, gj);
        double density;
        if (ci.Wet)
        {
            // Water plants only, in the shallow margin: 0.05–1.2 m of water over the bed at the candidate.
            double depth = WaterAt(x, z) - Ground(x, z);
            if (cp.WaterDensity <= 0 || depth < 0.05 || depth > 1.2)
            {
                return default;
            }

            density = cp.WaterDensity;
        }
        else
        {
            if (ci.Zone == Zone.None)
            {
                return default;
            }

            density = ci.Zone switch
            {
                Zone.Forest => cp.ForestDensity,
                Zone.Meadow => cp.MeadowDensity,
                Zone.Farmland => cp.FarmlandDensity,
                _ => cp.RockFieldDensity,
            };
        }

        // Capped at 1: above it every candidate is kept and the rank (rnd / density) would no longer be uniform, so the
        // client's multiplier m keeps exactly the candidates a density × m bake keeps (review 2026-11-06).
        density = Math.Min(1, Natural(k, density, ci, x, z));
        double rnd = Hash64.ToUnit(Hash64.Mix(h ^ 3));
        if (!(rnd < density))
        {
            return default;
        }

        string biome = Zones.CatalogueBiome(ci.ClimateBiome);
        PropModel[] models = _props.Models((ScatterClass)k, biome);
        if (models.Length == 0)
        {
            return default;
        }

        // Flowers come in colour patches: the model (flax colours are separate models) follows a ~14 m noise, not the hash.
        double pickU = (ScatterClass)k == ScatterClass.Flower
            ? Math.Clamp(0.5 + 1.1 * Noise.Fbm(_plan.Keys.Palette ^ 0xF10E5UL, x / 14, z / 14, 2), 0, 0.999999)
            : Hash64.ToUnit(Hash64.Mix(h ^ 4));
        PropModel m = Pick(models, pickU);
        float scale = (float)(m.ScaleMin + (m.ScaleMax - m.ScaleMin) * Hash64.ToUnit(Hash64.Mix(h ^ 6)));
        double fp = m.FootprintM * scale;

        // Triangle slope under the candidate (the facet it stands on, not the cell average); water plants float.
        if (!ci.Wet && TriangleSlope(ci, x, z, gi, gj) > cp.MaxSlope)
        {
            return default;
        }

        foreach (int id in _plan.ScatterPadIndex.Candidates(x, z))
        {
            Poi q = _plan.Pois[id];
            double rr = q.RadiusM + fp;
            if ((x - q.X) * (x - q.X) + (z - q.Z) * (z - q.Z) < rr * rr)
            {
                return default;
            }
        }

        RoadParams rp = _plan.Params.Road;
        if (_plan.Roads.Roads.Length > 0 && _plan.ScatterRoadIndex.Nearest(x, z, out _, out _, out _, out double dist)
            && dist < rp.WidthM / 2 + _plan.Params.Scatter.RoadClearanceM + fp)
        {
            return default;
        }

        if (_plan.Overlay != null && _plan.Overlay.ClearsScatter(x, z))
        {
            return default; // DYNTR's overlay (ask A), a mask like pads and roads
        }

        // Higher-priority classes: farther than the larger footprint from each of their kept candidates.
        int priority = ScatterClasses.Rank[k];
        for (int hk = 0; hk < _classes.Length; hk++)
        {
            if (ScatterClasses.Rank[hk] >= priority)
            {
                continue;
            }

            double reach = fp + _props.ClassFootprintM[hk];
            double hc = _classes[hk].CellM;
            int ha0 = (int)Math.Floor((x - reach - _origin) / hc), ha1 = (int)Math.Floor((x + reach - _origin) / hc);
            int hb0 = (int)Math.Floor((z - reach - _origin) / hc), hb1 = (int)Math.Floor((z + reach - _origin) / hc);
            for (int hb = hb0; hb <= hb1; hb++)
            {
                for (int ha = ha0; ha <= ha1; ha++)
                {
                    Cand o = Eval(hk, ha, hb);
                    if (!o.Kept)
                    {
                        continue;
                    }

                    double lim = Math.Max(fp, o.Fp);
                    if ((x - o.X) * (x - o.X) + (z - o.Z) * (z - o.Z) < lim * lim)
                    {
                        return default;
                    }
                }
            }
        }

        // Colour: the grove's dominant tone from a ~250 m noise, an accent per instance at the biome's rate.
        double grove = Shape.Clamp01(0.5 + 0.8 * Noise.Fbm(_plan.Keys.Palette, x / 250, z / 250, 2));
        // Accents clump (a ~40 m noise scales the per-instance draw), so autumn or lime reads as patches, not confetti.
        double clump = Shape.Clamp01(0.5 + 1.2 * Noise.Fbm(_plan.Keys.Palette ^ 0xA5A5UL, x / 40, z / 40, 2));
        double accentU = Hash64.ToUnit(Hash64.Mix(h ^ 7)) / Math.Max(0.05, 2 * clump * clump);
        ushort asset = PropTable.Variant(m, (ScatterClass)k, biome, Math.Min(grove, 0.999999), accentU, Hash64.ToUnit(Hash64.Mix(h ^ 8)));
        byte rank = (byte)Math.Min(255, (int)(rnd / density * 256));
        ushort yaw = (ushort)(Hash64.Mix(h ^ 5) >> 48);
        return new Cand(true, x, z, fp, asset, rank, yaw, scale);
    }

    /// <summary>
    /// What makes a forest read natural rather than planted (Loïc, 2026-11-06: "low-poly, but not ugly"):
    /// <list type="bullet">
    /// <item>clustering: density × a smooth per-class noise (trees 70 m, rocks 40 m, bushes 28 m, grass 14 m), mean ≈ 1,
    /// so the same density reads as groves, clumps and glades instead of an even sprinkle;</item>
    /// <item>soft forest edges from the forest field margin: trees thin out over the last stretch inside a forest and a
    /// few strays stand in the meadow beside it; bushes gather along the edge on both sides (an ecotone).</item>
    /// </list>
    /// A pure function of (class, cell info, position), so neighbouring chunks agree.
    /// </summary>
    private double Natural(int k, double density, CellInfo ci, double x, double z)
    {
        var cls = (ScatterClass)k;
        if (cls == ScatterClass.WaterPlant)
        {
            return density * Math.Clamp(1 + 1.6 * Cluster(k, x, z, 20), 0.1, 2.4); // reed beds and lily pads in patches
        }

        // Trees: groves and glades. The grove field is shaped (smoothstep), so a glade is a glade and a grove is dense, not an
        // even sprinkle (mmo-main look notes, 2026-11-06); isolated trees come from the low tail only.
        if (cls == ScatterClass.TreeAncient && ci.Zone != Zone.Forest)
        {
            return 0; // giants stand deep in forests only, whatever the zone densities say (review 2026-11-07)
        }

        if (ci.ClimateBiome == Surfaces.Beach)
        {
            // Shores: beach rocks, pebbles and driftwood (the only classes with shore assets), in clusters along the sand.
            return cls is ScatterClass.Rock or ScatterClass.Pebbles or ScatterClass.Log
                ? density * 3 * Math.Clamp(1 + 1.8 * Cluster(k, x, z, 30), 0.1, 2.4)
                : 0;
        }

        double grove = Cluster(0, x, z, 160);
        double groveShape = Shape.SmoothStep(-0.22, 0.12, grove);
        double groveEdge = Math.Max(0, 1 - Math.Abs(grove + 0.05) / 0.12); // the band around a grove's outline
        density *= cls switch
        {
            ScatterClass.Tree => 0.1 + 1.6 * groveShape,
            // Giants stand inside groves, a few per grove (the class cell + density set the rarity).
            ScatterClass.TreeAncient => groveShape * groveShape,
            // Regrowth: grove edges and the open meadow beside them, in small clumps; never under a dense canopy.
            ScatterClass.Sapling => Math.Clamp(0.5 + 2 * Cluster(k, x, z, 22), 0, 2.5) * (0.35 + 2.2 * groveEdge) * (1 - 0.7 * groveShape),
            ScatterClass.Bush => Math.Clamp(1 + 1.4 * Cluster(k, x, z, 28), 0.1, 2.4) * (1 + 2.2 * groveEdge), // thickets on grove edges
            ScatterClass.Log => 0.2 + 1.8 * groveShape, // logs lie where trees fall
            ScatterClass.Mushroom => Math.Clamp(1 + 2.2 * Cluster(k, x, z, 9), 0, 3) * (0.2 + 1.8 * groveShape),
            ScatterClass.Flower => Math.Clamp(0.6 + 2.6 * Cluster(k, x, z, 16), 0, 3) * (1 - 0.8 * groveShape), // patches in the open
            ScatterClass.Rock => Math.Clamp(1 + 1.8 * Cluster(k, x, z, 40), 0.1, 2.4),
            ScatterClass.Pebbles => Math.Clamp(1 + 1.8 * Cluster(1, x, z, 40), 0.1, 2.4), // near the rocks (rock clusters)
            _ => Math.Clamp(1 + 1.8 * Cluster(k, x, z, 14), 0.1, 2.4),
        };
        if (ci.Zone is not (Zone.Forest or Zone.Meadow))
        {
            return density;
        }

        // Soft forest edges from the forest field margin: trees thin over the last stretch inside a forest, a few strays stand
        // in the meadow beside it, bushes gather along it (ecotone).
        double m = ci.ForestMargin, edge = 1 - Shape.SmoothStep(0, 0.12, Math.Abs(m));
        return cls switch
        {
            ScatterClass.Tree when ci.Zone == Zone.Forest => density * (0.3 + 0.7 * Shape.SmoothStep(0, 0.1, m)),
            ScatterClass.Tree => density + 0.12 * edge,
            ScatterClass.Bush => density * (1 + 1.6 * edge),
            ScatterClass.Sapling => density * (1 + 2 * edge),
            ScatterClass.TreeAncient => density * Shape.SmoothStep(0.05, 0.2, m), // deep inside only
            _ => density,
        };
    }

    /// <summary>A smooth per-class noise in about [−0.7, 0.7] at wavelength <paramref name="wl"/> metres.</summary>
    private double Cluster(int k, double x, double z, double wl)
        => Noise.Fbm(_plan.Keys.Scatter ^ (0x9E3779B97F4A7C15UL * (ulong)(k + 1)), x / wl, z / wl, 2);

    /// <summary>Water surface at (x, z): bilinear over the cell's water posts (lakes are flat, rivers slope).</summary>
    private double WaterAt(double x, double z)
    {
        int gi = (int)Math.Floor((x - _origin) / _spacing), gj = (int)Math.Floor((z - _origin) / _spacing);
        CellInfo ci = Cell(gi, gj);
        double u = (x - _plan.Grid.PostCoord(gi)) / _spacing, v = (z - _plan.Grid.PostCoord(gj)) / _spacing;
        return (ci.W00 * (1 - u) + ci.W10 * u) * (1 - v) + (ci.W01 * (1 - u) + ci.W11 * u) * v;
    }

    private static PropModel Pick(PropModel[] models, double u)
    {
        double total = 0;
        foreach (PropModel m in models)
        {
            total += m.Weight;
        }

        double t = u * total;
        foreach (PropModel m in models)
        {
            t -= m.Weight;
            if (t < 0)
            {
                return m;
            }
        }

        return models[^1];
    }

    private CellInfo Cell(int gi, int gj)
    {
        int li = gi - _gx0, lj = gj - _gz0;
        if (li >= 0 && lj >= 0 && li < _n && lj < _n)
        {
            return _inChunk[lj * _n + li];
        }

        if (_halo.TryGetValue((gi, gj), out CellInfo hit))
        {
            return hit;
        }

        CellInfo ci = HaloCell(_plan, gi, gj);
        _halo[(gi, gj)] = ci;
        return ci;
    }

    /// <summary>
    /// A cell of ANOTHER chunk, from the global posts: same posts, same wet rule, same classification as ChunkBaker for the
    /// chunk that owns it (tested cell for cell against baked chunks, ScatterTests).
    /// </summary>
    internal static CellInfo HaloCell(WorldPlan plan, int gi, int gj)
    {
        ChunkBaker.PostSample p00 = ChunkBaker.SamplePost(plan, gi, gj), p10 = ChunkBaker.SamplePost(plan, gi + 1, gj);
        ChunkBaker.PostSample p01 = ChunkBaker.SamplePost(plan, gi, gj + 1), p11 = ChunkBaker.SamplePost(plan, gi + 1, gj + 1);
        bool wet = p00.InWater || p10.InWater || p01.InWater || p11.InWater;
        double s = plan.Grid.SpacingM;
        double cx = plan.Grid.PostCoord(gi) + s / 2, cz = plan.Grid.PostCoord(gj) + s / 2;
        return Zones.Classify(plan, cx, cz, p00.Ground, p10.Ground, p01.Ground, p11.Ground, wet) with
        {
            W00 = p00.Water, W10 = p10.Water, W01 = p01.Water, W11 = p11.Water,
        };
    }

    /// <summary>Collision height at world (x, z): the cell's triangle by its diagonal bit (D7), interpolated in double.</summary>
    private double Ground(double x, double z)
    {
        int gi = (int)Math.Floor((x - _origin) / _spacing), gj = (int)Math.Floor((z - _origin) / _spacing);
        CellInfo ci = Cell(gi, gj);
        double u = (x - _plan.Grid.PostCoord(gi)) / _spacing, v = (z - _plan.Grid.PostCoord(gj)) / _spacing;
        return CellHeight(ci, u, v);
    }

    /// <summary>The cell-triangle convention of web/src/render/cell-triangles.ts (cellHeight), in C#.</summary>
    internal static double CellHeight(CellInfo ci, double u, double v)
    {
        double h00 = ci.H00, h10 = ci.H10, h01 = ci.H01, h11 = ci.H11;
        if (!ci.Flip)
        {
            return v >= u ? h00 + (h11 - h01) * u + (h01 - h00) * v : h00 + (h10 - h00) * u + (h11 - h10) * v;
        }

        return u + v <= 1 ? h00 + (h10 - h00) * u + (h01 - h00) * v : h11 + (h01 - h11) * (1 - u) + (h10 - h11) * (1 - v);
    }

    private double TriangleSlope(CellInfo ci, double x, double z, int gi, int gj)
    {
        double u = (x - _plan.Grid.PostCoord(gi)) / _spacing, v = (z - _plan.Grid.PostCoord(gj)) / _spacing;
        double h00 = ci.H00, h10 = ci.H10, h01 = ci.H01, h11 = ci.H11, du, dv;
        if (!ci.Flip)
        {
            (du, dv) = v >= u ? (h11 - h01, h01 - h00) : (h10 - h00, h11 - h10);
        }
        else
        {
            (du, dv) = u + v <= 1 ? (h10 - h00, h01 - h00) : (h11 - h01, h11 - h10);
        }

        return Math.Sqrt(du * du + dv * dv) / _spacing;
    }
}
