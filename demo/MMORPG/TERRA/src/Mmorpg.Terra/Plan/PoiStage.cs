using Mmorpg.Terra.Bake;
using Mmorpg.Terra.Core;
using Mmorpg.Terra.Params;

namespace Mmorpg.Terra.Plan;

public enum PoiType
{
    Town,
    Fortress,
    Lair,
    Ruin,
}

/// <summary>A point of interest: a flattened pad at <see cref="PadHeightM"/> of <see cref="RadiusM"/>.</summary>
public sealed record Poi(int Id, PoiType Type, double X, double Z, double RadiusM, double PadHeightM);

/// <summary>
/// Layer 5 (README §3.1). Per type a suitability score on the coarse raster; greedy placement in descending score
/// (deterministic tie-break on the cell index, variety from a hashed jitter in the score), with minimum spacing per type
/// and across types. Towns: flat, near a river or the coast, temperate. Lairs: forest/mountain, far from towns. Ruins:
/// moderate ground anywhere. Fortresses are placed after the roads (<see cref="PlaceFortresses"/>): high ground that
/// overlooks a road.
/// </summary>
internal static class PoiStage
{
    private const ulong StreamJitter = 0x50;

    public static List<Poi> PlaceTownsLairsRuins(ulong seed, WorldParams p, WaterResult water, ClimateResult climate, CoarseGrid biomes)
    {
        var pois = new List<Poi>();
        PoiParams pp = p.Poi;
        if (!pp.Enabled)
        {
            return pois;
        }

        CoarseGrid h = water.Height;
        int n = h.Posts;
        double areaScale = (p.SizeM / 16384) * (p.SizeM / 16384);
        double[] slope = Slope(h);
        double[] riverDist = RiverDistanceCells(water.Kind, n, 24);
        bool[] reachable = MainRoadRegion(h, water.Kind, p.Road.MaxGrade);

        Place(seed, p, h, water.Kind, pois, PoiType.Town, pp.Town, areaScale, k =>
        {
            // Towns only where roads can reach them: inside the largest region connected by road-legal grades (a town on a
            // plateau ringed by cliffs would be an island no road may join).
            if (!reachable[k] || slope[k] > pp.TownMaxSlope || h.Values[k] < 3 || h.Values[k] > 300)
            {
                return 0;
            }

            double flat = 1 - slope[k] / pp.TownMaxSlope;
            double coast = Shape.SmoothStep(900, 150, water.SeaDistance.Values[k]);
            double river = 1 - riverDist[k] / 24;
            double temperate = Shape.Clamp01(1 - Math.Abs(climate.Temperature.Values[k] - 15) / 12);
            return flat * (0.35 + 0.65 * Math.Max(coast, river)) * (0.3 + 0.7 * temperate);
        });

        Place(seed, p, h, water.Kind, pois, PoiType.Lair, pp.Lair, areaScale, k =>
        {
            if (slope[k] > 0.5 || h.Values[k] < 3 || TooClose(pois, PoiType.Town, h.Coord(k % n), h.Coord(k / n), pp.LairFromTownM))
            {
                return 0;
            }

            byte b = (byte)biomes.Values[k];
            bool wild = b is Surfaces.TemperateForest or Surfaces.BorealForest or Surfaces.Alpine or Surfaces.Swamp or Surfaces.Tundra;
            return wild ? 1 : 0.25;
        });

        Place(seed, p, h, water.Kind, pois, PoiType.Ruin, pp.Ruin, areaScale, k => slope[k] > 0.35 || h.Values[k] < 3 ? 0 : 1 - slope[k] / 0.35);
        return pois;
    }

    /// <summary>Fortresses: prominent cells within <c>FortressFromRoadM</c> of a road.</summary>
    public static void PlaceFortresses(ulong seed, WorldParams p, WaterResult water, List<Poi> pois, PolylineIndex roads)
    {
        PoiParams pp = p.Poi;
        if (!pp.Enabled || roads is null)
        {
            return;
        }

        CoarseGrid h = water.Height;
        int n = h.Posts;
        double areaScale = (p.SizeM / 16384) * (p.SizeM / 16384);
        double[] prominence = Prominence(h, 6);
        Place(seed, p, h, water.Kind, pois, PoiType.Fortress, pp.Fortress, areaScale, k =>
        {
            if (h.Values[k] < 3 || prominence[k] <= 2)
            {
                return 0;
            }

            if (!roads.Nearest(h.Coord(k % n), h.Coord(k / n), out _, out _, out _, out double d) || d > pp.FortressFromRoadM || d < 120)
            {
                return 0;
            }

            return Math.Min(1, prominence[k] / 60) * (1 - d / pp.FortressFromRoadM);
        });
    }

    private static void Place(ulong seed, WorldParams p, CoarseGrid h, byte[] kind, List<Poi> pois, PoiType type, PoiTypeParams tp, double areaScale, Func<int, double> score)
    {
        int want = (int)Math.Round(tp.CountPer16Km * areaScale);
        if (want <= 0)
        {
            return;
        }

        int n = h.Posts;
        int margin = (int)Math.Ceiling((tp.RadiusM + 64) / h.CellM);
        var cand = new List<(double Score, int K)>();
        for (int j = margin; j < n - margin; j++)
        {
            for (int i = margin; i < n - margin; i++)
            {
                int k = j * n + i;
                if (kind[k] == WaterStage.Land)
                {
                    double s = score(k);
                    if (s > 0)
                    {
                        // Hashed jitter: variety between seeds, still deterministic.
                        double jitter = Hash64.ToUnit(Hash64.Of(seed, StreamJitter + (ulong)type, i, j));
                        cand.Add((s * (0.8 + 0.4 * jitter), k));
                    }
                }
            }
        }

        cand.Sort((a, b) => a.Score != b.Score ? b.Score.CompareTo(a.Score) : a.K.CompareTo(b.K));
        int placed = 0;
        foreach ((double _, int k) in cand)
        {
            if (placed >= want)
            {
                break;
            }

            double x = h.Coord(k % n), z = h.Coord(k / n);
            if (!SpacingOk(pois, type, x, z, tp, p.Poi))
            {
                continue;
            }

            pois.Add(new Poi(pois.Count, type, x, z, tp.RadiusM, PadHeight(h, x, z, tp.RadiusM)));
            placed++;
        }
    }

    private static bool SpacingOk(List<Poi> pois, PoiType type, double x, double z, PoiTypeParams tp, PoiParams pp)
    {
        foreach (Poi o in pois)
        {
            double dx = o.X - x, dz = o.Z - z;
            double need = o.Type == type ? tp.MinSpacingM : Math.Max(pp.CrossTypeSpacingM, (o.RadiusM + tp.RadiusM) * (1 + pp.PadBlend) + 20);
            if (dx * dx + dz * dz < need * need)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TooClose(List<Poi> pois, PoiType type, double x, double z, double d)
    {
        foreach (Poi o in pois)
        {
            if (o.Type == type && (o.X - x) * (o.X - x) + (o.Z - z) * (o.Z - z) < d * d)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Mean coarse height over the pad (at least its centre cell).</summary>
    private static double PadHeight(CoarseGrid h, double x, double z, double r)
    {
        int n = h.Posts;
        int i0 = Math.Max(0, (int)Math.Floor((x - r - h.OriginM) / h.CellM)), i1 = Math.Min(n - 1, (int)Math.Ceiling((x + r - h.OriginM) / h.CellM));
        int j0 = Math.Max(0, (int)Math.Floor((z - r - h.OriginM) / h.CellM)), j1 = Math.Min(n - 1, (int)Math.Ceiling((z + r - h.OriginM) / h.CellM));
        double sum = 0;
        int count = 0;
        for (int j = j0; j <= j1; j++)
        {
            for (int i = i0; i <= i1; i++)
            {
                double dx = h.Coord(i) - x, dz = h.Coord(j) - z;
                if (dx * dx + dz * dz <= r * r)
                {
                    sum += h.Values[j * n + i];
                    count++;
                }
            }
        }

        return count > 0 ? Math.Max(sum / count, 1.5) : h.SampleLinear(x, z);
    }

    /// <summary>
    /// The largest set of coarse land cells connected by steps a road may take (grade ≤ <paramref name="maxGrade"/>, or a
    /// river crossing), 8-connected. Ties between equal-size regions keep the one found first in raster order.
    /// </summary>
    internal static bool[] MainRoadRegion(CoarseGrid h, byte[] kind, double maxGrade)
    {
        int n = h.Posts;
        var comp = new int[n * n];
        Array.Fill(comp, -1);
        var sizes = new List<int>();
        var q = new Queue<int>();
        for (int k = 0; k < comp.Length; k++)
        {
            if (comp[k] >= 0 || kind[k] is WaterStage.Sea or WaterStage.LakeCell)
            {
                continue;
            }

            int id = sizes.Count, size = 0;
            comp[k] = id;
            q.Enqueue(k);
            while (q.Count > 0)
            {
                int c = q.Dequeue();
                size++;
                int ci = c % n, cj = c / n;
                for (int dj = -1; dj <= 1; dj++)
                {
                    for (int di = -1; di <= 1; di++)
                    {
                        int ni = ci + di, nj = cj + dj;
                        if ((di == 0 && dj == 0) || (uint)ni >= (uint)n || (uint)nj >= (uint)n)
                        {
                            continue;
                        }

                        int nb = nj * n + ni;
                        if (comp[nb] >= 0 || kind[nb] is WaterStage.Sea or WaterStage.LakeCell)
                        {
                            continue;
                        }

                        double len = (di != 0 && dj != 0 ? 1.41421356237309505 : 1) * h.CellM;
                        if (Math.Abs(h.Values[nb] - h.Values[c]) / len <= maxGrade || kind[nb] == WaterStage.RiverCell || kind[c] == WaterStage.RiverCell)
                        {
                            comp[nb] = id;
                            q.Enqueue(nb);
                        }
                    }
                }
            }

            sizes.Add(size);
        }

        int best = 0;
        for (int i = 1; i < sizes.Count; i++)
        {
            if (sizes[i] > sizes[best])
            {
                best = i;
            }
        }

        var main = new bool[n * n];
        for (int k = 0; k < main.Length; k++)
        {
            main[k] = sizes.Count > 0 && comp[k] == best;
        }

        return main;
    }

    /// <summary>Rise over run of the steepest 4-neighbour step, per coarse cell.</summary>
    internal static double[] Slope(CoarseGrid h)
    {
        int n = h.Posts;
        var s = new double[n * n];
        for (int j = 0; j < n; j++)
        {
            for (int i = 0; i < n; i++)
            {
                double c = h.Values[j * n + i], m = 0;
                if (i > 0) m = Math.Max(m, Math.Abs(c - h.Values[j * n + i - 1]));
                if (i < n - 1) m = Math.Max(m, Math.Abs(c - h.Values[j * n + i + 1]));
                if (j > 0) m = Math.Max(m, Math.Abs(c - h.Values[(j - 1) * n + i]));
                if (j < n - 1) m = Math.Max(m, Math.Abs(c - h.Values[(j + 1) * n + i]));
                s[j * n + i] = m / h.CellM;
            }
        }

        return s;
    }

    /// <summary>BFS distance in cells to the nearest river cell, capped at <paramref name="cap"/>.</summary>
    private static double[] RiverDistanceCells(byte[] kind, int n, int cap)
    {
        var d = new double[n * n];
        Array.Fill(d, cap);
        var q = new Queue<int>();
        for (int k = 0; k < kind.Length; k++)
        {
            if (kind[k] == WaterStage.RiverCell)
            {
                d[k] = 0;
                q.Enqueue(k);
            }
        }

        while (q.Count > 0)
        {
            int c = q.Dequeue();
            if (d[c] >= cap)
            {
                continue;
            }

            int ci = c % n, cj = c / n;
            foreach ((int di, int dj) in Neighbours4)
            {
                int ni = ci + di, nj = cj + dj;
                if ((uint)ni < (uint)n && (uint)nj < (uint)n && d[nj * n + ni] > d[c] + 1)
                {
                    d[nj * n + ni] = d[c] + 1;
                    q.Enqueue(nj * n + ni);
                }
            }
        }

        return d;
    }

    private static readonly (int, int)[] Neighbours4Arr = [(1, 0), (-1, 0), (0, 1), (0, -1)];

    private static ReadOnlySpan<(int, int)> Neighbours4 => Neighbours4Arr;

    /// <summary>Height above the mean of the surrounding (2r+1)² window: how much a cell overlooks its neighbourhood.</summary>
    private static double[] Prominence(CoarseGrid h, int r)
    {
        int n = h.Posts;
        var p = new double[n * n];
        Parallel.For(0, n, j =>
        {
            for (int i = 0; i < n; i++)
            {
                double sum = 0;
                int count = 0;
                for (int dj = -r; dj <= r; dj++)
                {
                    int jj = Math.Clamp(j + dj, 0, n - 1);
                    for (int di = -r; di <= r; di++)
                    {
                        sum += h.Values[jj * n + Math.Clamp(i + di, 0, n - 1)];
                        count++;
                    }
                }

                p[j * n + i] = h.Values[j * n + i] - sum / count;
            }
        });
        return p;
    }
}
