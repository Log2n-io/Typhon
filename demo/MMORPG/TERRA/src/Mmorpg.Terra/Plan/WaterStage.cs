using Mmorpg.Terra.Core;
using Mmorpg.Terra.Params;

namespace Mmorpg.Terra.Plan;

/// <summary>A lake: one flat level (its spill height) over a set of coarse cells.</summary>
public sealed record Lake(int Id, double LevelM, int Cells, double MaxDepthM);

/// <summary>
/// A river as a smoothed polyline. Per point: <c>x, z</c>, water surface <c>S</c> (non-increasing downstream), width and
/// channel depth (non-decreasing downstream). Ends in the sea, a lake, another river or the map edge.
/// </summary>
public sealed record River(double[] X, double[] Z, double[] S, double[] Width, double[] Depth, RiverEnd End);

public enum RiverEnd
{
    Sea,
    Lake,
    Junction,
    Edge,
}

/// <summary>Output of layer 4 (coarse).</summary>
public sealed class WaterResult
{
    /// <summary>Terrain after shallow depressions are filled. The fine tier samples THIS, not the continent's raster.</summary>
    public required CoarseGrid Height { get; init; }

    /// <summary>Per coarse cell: 0 land, 1 sea, 2 lake, 3 river.</summary>
    public required byte[] Kind { get; init; }

    /// <summary>Per coarse cell: lake level for lake cells, NaN elsewhere.</summary>
    public required double[] LakeLevel { get; init; }

    /// <summary>Rain-weighted catchment, km², per coarse cell.</summary>
    public required double[] FlowKm2 { get; init; }

    /// <summary>Index of the downstream cell (−1 drains off the map).</summary>
    public required int[] Downstream { get; init; }

    public required Lake[] Lakes { get; init; }

    public required River[] Rivers { get; init; }

    public required RiverIndex Index { get; init; }

    /// <summary>Metres from each coarse cell to the nearest sea cell (4-connected BFS × cell size); 0 on the sea.</summary>
    public required CoarseGrid SeaDistance { get; init; }
}

/// <summary>
/// Layer 4 (README §3.1). Sea = below sea level and connected to the world edge. Priority-flood (Barnes 2014) from the edge
/// gives every cell its spill level and a downstream parent — a drainage tree with no flats to resolve. Depressions deeper
/// than <c>LakeMinDepthM</c> become lakes at their spill level; shallower ones are filled. Flow accumulates rain down the
/// tree; cells over the catchment threshold carry rivers, traced to the sea, a lake or a junction, then Chaikin-smoothed.
/// </summary>
internal static class WaterStage
{
    public const byte Land = 0, Sea = 1, LakeCell = 2, RiverCell = 3;
    internal const double SeaLevel = 0;

    private static ReadOnlySpan<int> Dx => [1, -1, 0, 0, 1, -1, 1, -1];

    private static ReadOnlySpan<int> Dz => [0, 0, 1, -1, 1, 1, -1, -1];

    public static WaterResult Run(WorldParams p, CoarseGrid height, ClimateResult climate)
    {
        WaterParams w = p.Water;
        int n = height.Posts;
        int count = n * n;
        var h = (double[])height.Values.Clone();
        var kind = new byte[count];
        var lakeLevel = new double[count];
        Array.Fill(lakeLevel, double.NaN);
        var down = new int[count];
        Array.Fill(down, -1);
        var flow = new double[count];
        var filledGrid = new CoarseGrid(n, height.CellM, height.OriginM);

        // Sea: flood from the edge through cells under sea level (8-connected, like the priority-flood: a cell touching the sea diagonally is sea).
        var queue = new Queue<int>();
        for (int k = 0; k < n; k++)
        {
            foreach (int e in new[] { k, (n - 1) * n + k, k * n, k * n + n - 1 })
            {
                if (h[e] < SeaLevel && kind[e] != Sea)
                {
                    kind[e] = Sea;
                    queue.Enqueue(e);
                }
            }
        }

        while (queue.Count > 0)
        {
            int c = queue.Dequeue();
            int ci = c % n, cj = c / n;
            for (int d = 0; d < 8; d++)
            {
                int ni = ci + Dx[d], nj = cj + Dz[d];
                if ((uint)ni < (uint)n && (uint)nj < (uint)n)
                {
                    int nb = nj * n + ni;
                    if (kind[nb] != Sea && h[nb] < SeaLevel)
                    {
                        kind[nb] = Sea;
                        queue.Enqueue(nb);
                    }
                }
            }
        }

        CoarseGrid seaDist = SeaDistance(kind, n, height);
        if (!w.Enabled)
        {
            Array.Copy(h, filledGrid.Values, count);
            return new WaterResult
            {
                Height = filledGrid, Kind = kind, LakeLevel = lakeLevel, FlowKm2 = flow, Downstream = down, Lakes = [], Rivers = [],
                Index = RiverIndex.Build([], height.OriginM, (n - 1) * height.CellM, 0), SeaDistance = seaDist,
            };
        }

        // Priority-flood from the edge. Ties break on insertion order: deterministic.
        var filled = new double[count];
        var visited = new bool[count];
        var order = new int[count];
        int popped = 0;
        long seq = 0;
        var pq = new PriorityQueue<int, (double, long)>();
        for (int k = 0; k < count; k++)
        {
            int i = k % n, j = k / n;
            if (i == 0 || j == 0 || i == n - 1 || j == n - 1)
            {
                visited[k] = true;
                filled[k] = h[k];
                pq.Enqueue(k, (h[k], seq++));
            }
        }

        while (pq.TryDequeue(out int c, out _))
        {
            order[popped++] = c;
            int ci = c % n, cj = c / n;
            for (int d = 0; d < 8; d++)
            {
                int ni = ci + Dx[d], nj = cj + Dz[d];
                if ((uint)ni >= (uint)n || (uint)nj >= (uint)n)
                {
                    continue;
                }

                int nb = nj * n + ni;
                if (visited[nb])
                {
                    continue;
                }

                visited[nb] = true;
                filled[nb] = Math.Max(h[nb], filled[c]);
                down[nb] = c;
                pq.Enqueue(nb, (filled[nb], seq++));
            }
        }

        // Depressions: 8-connected components (same connectivity as the flood that defined them) of land cells under their spill level, sharing one level.
        var lakes = new List<Lake>();
        var comp = new int[count];
        Array.Fill(comp, -1);
        var cells = new List<int>();
        for (int k = 0; k < count; k++)
        {
            if (comp[k] >= 0 || kind[k] == Sea || filled[k] - h[k] <= 1e-9)
            {
                continue;
            }

            double level = filled[k];
            cells.Clear();
            comp[k] = k;
            queue.Enqueue(k);
            double maxDepth = 0;
            while (queue.Count > 0)
            {
                int c = queue.Dequeue();
                cells.Add(c);
                maxDepth = Math.Max(maxDepth, level - h[c]);
                int ci = c % n, cj = c / n;
                for (int d = 0; d < 8; d++)
                {
                    int ni = ci + Dx[d], nj = cj + Dz[d];
                    if ((uint)ni < (uint)n && (uint)nj < (uint)n)
                    {
                        int nb = nj * n + ni;
                        if (comp[nb] < 0 && kind[nb] != Sea && filled[nb] - h[nb] > 1e-9 && filled[nb] == level)
                        {
                            comp[nb] = k;
                            queue.Enqueue(nb);
                        }
                    }
                }
            }

            if (maxDepth >= w.LakeMinDepthM && cells.Count >= w.LakeMinCells)
            {
                int id = lakes.Count;
                lakes.Add(new Lake(id, level, cells.Count, maxDepth));
                foreach (int c in cells)
                {
                    kind[c] = LakeCell;
                    lakeLevel[c] = level;
                }
            }
            else
            {
                foreach (int c in cells)
                {
                    h[c] = level; // shallow pit: filled, so rivers never run uphill and walkers never meet a dimple
                }
            }
        }

        // Flow: rain-weighted cell area, accumulated down the tree in reverse pop order (upstream first).
        double cellKm2 = height.CellM * height.CellM / 1e6;
        for (int k = 0; k < count; k++)
        {
            flow[k] = kind[k] == Sea ? 0 : cellKm2 * (0.3 + 0.7 * climate.Moisture.Values[k]);
        }

        for (int r = popped - 1; r >= 0; r--)
        {
            int c = order[r];
            if (down[c] >= 0)
            {
                flow[down[c]] += flow[c];
            }
        }

        // Rivers.
        var isRiver = new bool[count];
        var hasRiverUpstream = new bool[count];
        for (int k = 0; k < count; k++)
        {
            isRiver[k] = kind[k] == Land && flow[k] >= w.RiverMinAreaKm2;
        }

        for (int k = 0; k < count; k++)
        {
            if (isRiver[k] && down[k] >= 0)
            {
                hasRiverUpstream[down[k]] = true;
            }
        }

        var traced = new bool[count];
        var rivers = new List<River>();
        var pts = new List<int>();
        for (int k = 0; k < count; k++)
        {
            if (!isRiver[k] || hasRiverUpstream[k])
            {
                continue;
            }

            pts.Clear();
            int c = k;
            RiverEnd end = RiverEnd.Edge;
            while (true)
            {
                pts.Add(c);
                if (kind[c] == Sea)
                {
                    end = RiverEnd.Sea;
                    break;
                }

                if (kind[c] == LakeCell)
                {
                    end = RiverEnd.Lake;
                    break;
                }

                if (traced[c])
                {
                    end = RiverEnd.Junction;
                    break;
                }

                if (down[c] < 0)
                {
                    end = RiverEnd.Edge;
                    break;
                }

                c = down[c];
            }

            // Mark cells only for a river that is kept: a dropped 2-point stub must not leave RiverCell marks without a
            // polyline, nor become a phantom junction for later tributaries (review A4).
            if (pts.Count >= 3)
            {
                rivers.Add(MakeRiver(pts, end, w, height, h, lakeLevel, kind, flow));
                int marked = end == RiverEnd.Edge ? pts.Count : pts.Count - 1;
                for (int q = 0; q < marked; q++)
                {
                    traced[pts[q]] = true;
                    kind[pts[q]] = RiverCell;
                }
            }
        }

        SnapJunctions(rivers, height.CellM);
        Array.Copy(h, filledGrid.Values, count);
        double maxReach = w.RiverMaxWidthM / 2 + w.BankWidthM;
        return new WaterResult
        {
            Height = filledGrid,
            Kind = kind,
            LakeLevel = lakeLevel,
            FlowKm2 = flow,
            Downstream = down,
            Lakes = [.. lakes],
            Rivers = [.. rivers],
            Index = RiverIndex.Build(rivers, height.OriginM, (n - 1) * height.CellM, maxReach),
            SeaDistance = seaDist,
        };
    }

    private static CoarseGrid SeaDistance(byte[] kind, int n, CoarseGrid like)
    {
        var g = new CoarseGrid(n, like.CellM, like.OriginM);
        var steps = new int[n * n];
        Array.Fill(steps, int.MaxValue);
        var q = new Queue<int>();
        for (int k = 0; k < kind.Length; k++)
        {
            if (kind[k] == Sea)
            {
                steps[k] = 0;
                q.Enqueue(k);
            }
        }

        while (q.Count > 0)
        {
            int c = q.Dequeue();
            int ci = c % n, cj = c / n;
            for (int d = 0; d < 4; d++)
            {
                int ni = ci + Dx[d], nj = cj + Dz[d];
                if ((uint)ni < (uint)n && (uint)nj < (uint)n && steps[nj * n + ni] == int.MaxValue)
                {
                    steps[nj * n + ni] = steps[c] + 1;
                    q.Enqueue(nj * n + ni);
                }
            }
        }

        for (int k = 0; k < steps.Length; k++)
        {
            g.Values[k] = steps[k] == int.MaxValue ? 1e9 : steps[k] * like.CellM;
        }

        return g;
    }

    private static River MakeRiver(List<int> pts, RiverEnd end, WaterParams w, CoarseGrid g, double[] h, double[] lakeLevel, byte[] kind, double[] flow)
    {
        int m = pts.Count;
        var x = new double[m];
        var z = new double[m];
        var s = new double[m];
        var wd = new double[m];
        var dp = new double[m];
        int n = g.Posts;
        double last = double.PositiveInfinity;
        double lastW = 0, lastD = 0, lastA = 0;
        for (int k = 0; k < m; k++)
        {
            int c = pts[k];
            x[k] = g.Coord(c % n);
            z[k] = g.Coord(c / n);
            double surface = kind[c] == LakeCell ? lakeLevel[c] : kind[c] == Sea ? SeaLevel : h[c];
            surface = Math.Max(surface, SeaLevel);
            last = Math.Min(last, surface); // enforce non-increasing downstream, whatever the raster says
            s[k] = last;
            // The mouth (a sea or lake cell) carries no flow of its own: it keeps the width of the reach above it.
            double a = kind[c] is Land or RiverCell ? Math.Sqrt(flow[c]) : lastA;
            lastA = a;
            lastW = Math.Max(lastW, Math.Min(w.RiverMaxWidthM, w.RiverWidthBaseM + w.RiverWidthPerSqrtKm2M * a));
            lastD = Math.Max(lastD, w.RiverDepthBaseM + w.RiverDepthPerSqrtKm2M * a);
            wd[k] = lastW;
            dp[k] = lastD;
        }

        // Chaikin, twice, endpoints kept: averaging preserves monotone sequences.
        for (int it = 0; it < 2; it++)
        {
            (x, z, s, wd, dp) = (Chaikin(x), Chaikin(z), Chaikin(s), Chaikin(wd), Chaikin(dp));
        }

        (x, z, s, wd, dp) = Meander(x, z, s, wd, dp, pts[0], g.CellM);
        (x, z, s, wd, dp) = (Chaikin(x), Chaikin(z), Chaikin(s), Chaikin(wd), Chaikin(dp));
        return new River(x, z, s, wd, dp, end);
    }

    /// <summary>Resample step of the meander, metres.</summary>
    internal const double MeanderStepM = 10;

    /// <summary>Length over which the meander fades in and out at a river's ends, metres (under the 60 m straight-run limit).</summary>
    internal const double TaperM = 40;

    /// <summary>
    /// Item 5 (mmo-main: grid-straight creeks are a world-quality bug): D8 on the coarse grid makes long runs along one axis
    /// (300 m dead straight by town 1) that Chaikin only rounds at the corners. The smoothed course is resampled every
    /// <see cref="MeanderStepM"/> and displaced sideways by three incommensurate sines with per-river phases: amplitude 0.6 × width + 4 m,
    /// capped at 0.45 coarse cell (the river stays inside its D8 cell corridor), wavelength 10 × width in [90, 200] m,
    /// tapered to zero over <see cref="TaperM"/> at both ends (mouths, lake inlets and junction ends stay put). Surface, width and
    /// depth are interpolated along the path, so the surface stays non-increasing downstream.
    /// </summary>
    internal static (double[] X, double[] Z, double[] S, double[] W, double[] D) Meander(double[] x, double[] z, double[] s, double[] wd, double[] dp,
        int seed, double cellM)
    {
        int m = x.Length;
        if (m < 2)
        {
            return (x, z, s, wd, dp);
        }

        var cum = new double[m];
        for (int k = 1; k < m; k++)
        {
            cum[k] = cum[k - 1] + Math.Sqrt(((x[k] - x[k - 1]) * (x[k] - x[k - 1])) + ((z[k] - z[k - 1]) * (z[k] - z[k - 1])));
        }

        double len = cum[^1];
        int count = Math.Max(2, (int)Math.Ceiling(len / MeanderStepM) + 1);
        var rx = new double[count];
        var rz = new double[count];
        var rs = new double[count];
        var rw = new double[count];
        var rd = new double[count];
        int seg = 0;
        for (int i = 0; i < count; i++)
        {
            double t = len * i / (count - 1);
            while (seg < m - 2 && cum[seg + 1] < t)
            {
                seg++;
            }

            double span = cum[seg + 1] - cum[seg];
            double f = span > 0 ? Math.Clamp((t - cum[seg]) / span, 0, 1) : 0;
            rx[i] = x[seg] + ((x[seg + 1] - x[seg]) * f);
            rz[i] = z[seg] + ((z[seg + 1] - z[seg]) * f);
            rs[i] = s[seg] + ((s[seg + 1] - s[seg]) * f);
            rw[i] = wd[seg] + ((wd[seg + 1] - wd[seg]) * f);
            rd[i] = dp[seg] + ((dp[seg + 1] - dp[seg]) * f);
        }

        uint h = (uint)seed * 2654435761u;
        double phi1 = (h & 0xFFFF) / 65536.0 * 2 * Math.PI;
        double phi2 = ((h >> 16) & 0xFFFF) / 65536.0 * 2 * Math.PI;
        var ox = new double[count];
        var oz = new double[count];
        for (int i = 0; i < count; i++)
        {
            int a = Math.Max(0, i - 1), b = Math.Min(count - 1, i + 1);
            double tx = rx[b] - rx[a], tz = rz[b] - rz[a];
            double tl = Math.Sqrt((tx * tx) + (tz * tz));
            if (tl <= 0)
            {
                ox[i] = rx[i];
                oz[i] = rz[i];
                continue;
            }

            double t = len * i / (count - 1);
            double lambda = Math.Clamp(10 * rw[i], 90, 200);
            double amp = Math.Min((0.6 * rw[i]) + 4, 0.45 * cellM);
            double taper = Math.Clamp(Math.Min(t, len - t) / TaperM, 0, 1);
            // Weights sum to 1: the peak offset never exceeds amp, so the 0.45-cell cap holds (review 2026-11-07: 1.1 broke it).
            double n = (0.6 * Math.Sin((2 * Math.PI * t / lambda) + phi1)) + (0.2 * Math.Sin((2 * Math.PI * t / (0.43 * lambda)) + phi2))
                + (0.2 * Math.Sin((2 * Math.PI * t / (1.73 * lambda)) + phi1 + phi2));
            double off = amp * taper * n;
            ox[i] = rx[i] - (tz / tl * off);
            oz[i] = rz[i] + (tx / tl * off);
        }

        return (ox, oz, rs, rw, rd);
    }

    /// <summary>
    /// A junction river ends on its target's RAW course; after both meander, the end is moved onto the nearest point of any
    /// other river's final polyline (within one coarse cell), so tributaries still join.
    /// </summary>
    internal static void SnapJunctions(List<River> rivers, double reachM)
    {
        for (int r = 0; r < rivers.Count; r++)
        {
            River t = rivers[r];
            if (t.End != RiverEnd.Junction)
            {
                continue;
            }

            double ex = t.X[^1], ez = t.Z[^1];
            double best = reachM * reachM, bx = ex, bz = ez, bs = t.S[^1];
            for (int o = 0; o < rivers.Count; o++)
            {
                if (o == r)
                {
                    continue;
                }

                River q = rivers[o];
                for (int k = 0; k + 1 < q.X.Length; k++)
                {
                    double vx = q.X[k + 1] - q.X[k], vz = q.Z[k + 1] - q.Z[k], l2 = (vx * vx) + (vz * vz);
                    double f = l2 > 0 ? Math.Clamp((((ex - q.X[k]) * vx) + ((ez - q.Z[k]) * vz)) / l2, 0, 1) : 0;
                    double px = q.X[k] + (vx * f), pz = q.Z[k] + (vz * f);
                    double d2 = ((px - ex) * (px - ex)) + ((pz - ez) * (pz - ez));
                    if (d2 < best)
                    {
                        best = d2;
                        bx = px;
                        bz = pz;
                        bs = q.S[k] + ((q.S[k + 1] - q.S[k]) * f);
                    }
                }
            }

            t.X[^1] = bx;
            t.Z[^1] = bz;
            // The end meets the target's surface there (never above it: still non-increasing downstream; review 2026-11-07).
            t.S[^1] = Math.Min(t.S[^1], bs);
        }
    }

    private static double[] Chaikin(double[] a)
    {
        if (a.Length < 3)
        {
            return a;
        }

        var r = new double[(a.Length - 1) * 2];
        r[0] = a[0];
        int o = 1;
        for (int k = 0; k + 1 < a.Length; k++)
        {
            if (k > 0)
            {
                r[o++] = 0.75 * a[k] + 0.25 * a[k + 1];
            }

            if (k + 2 < a.Length)
            {
                r[o++] = 0.25 * a[k] + 0.75 * a[k + 1];
            }
        }

        r[o++] = a[^1];
        return r[..o];
    }
}

/// <summary>
/// Bucket grid over river segments for the fine tier: a post asks for the nearest segment within reach. Immutable; built
/// once per plan.
/// </summary>
public sealed class RiverIndex
{
    private const double Bucket = 128;
    private readonly int _side;
    private readonly double _origin;
    private readonly int[][] _buckets;
    private readonly (int River, int Seg)[] _segs;
    private readonly double[] _box; // per segment: minX, minZ, maxX, maxZ, expanded by the reach
    private readonly double _reach;

    private RiverIndex(int side, double origin, int[][] buckets, (int, int)[] segs, double[] box, double reach, IReadOnlyList<River> rivers)
    {
        _side = side;
        _origin = origin;
        _buckets = buckets;
        _segs = segs;
        _box = box;
        _reach = reach;
        Rivers = rivers;
    }

    public IReadOnlyList<River> Rivers { get; }

    public static RiverIndex Build(IReadOnlyList<River> rivers, double origin, double size, double reach)
    {
        int side = Math.Max(1, (int)Math.Ceiling(size / Bucket));
        var lists = new List<int>[side * side];
        var segs = new List<(int, int)>();
        var box = new List<double>();
        for (int r = 0; r < rivers.Count; r++)
        {
            River rv = rivers[r];
            for (int k = 0; k + 1 < rv.X.Length; k++)
            {
                int id = segs.Count;
                segs.Add((r, k));
                double x0 = Math.Min(rv.X[k], rv.X[k + 1]) - reach, x1 = Math.Max(rv.X[k], rv.X[k + 1]) + reach;
                double z0 = Math.Min(rv.Z[k], rv.Z[k + 1]) - reach, z1 = Math.Max(rv.Z[k], rv.Z[k + 1]) + reach;
                box.Add(x0);
                box.Add(z0);
                box.Add(x1);
                box.Add(z1);
                int bi0 = Math.Clamp((int)Math.Floor((x0 - origin) / Bucket), 0, side - 1);
                int bi1 = Math.Clamp((int)Math.Floor((x1 - origin) / Bucket), 0, side - 1);
                int bj0 = Math.Clamp((int)Math.Floor((z0 - origin) / Bucket), 0, side - 1);
                int bj1 = Math.Clamp((int)Math.Floor((z1 - origin) / Bucket), 0, side - 1);
                for (int bj = bj0; bj <= bj1; bj++)
                {
                    for (int bi = bi0; bi <= bi1; bi++)
                    {
                        (lists[bj * side + bi] ??= []).Add(id);
                    }
                }
            }
        }

        var buckets = new int[side * side][];
        for (int b = 0; b < buckets.Length; b++)
        {
            buckets[b] = lists[b] is null ? [] : [.. lists[b]];
        }

        return new RiverIndex(side, origin, buckets, [.. segs], [.. box], reach, [.. rivers]);
    }

    /// <summary>
    /// Applies every river channel within reach of (x, z) to a post: ground = min over segments of the carved channel or
    /// bank blend (each computed from the UNCARVED ground), water = max of the surfaces it lies inside. min and max are exact
    /// and order-independent, so the result is a pure function of the plan and the position (review A3: confluences carve
    /// fully instead of following only the nearest centreline).
    /// </summary>
    public void Carve(double x, double z, double bankWidthM, ref double ground, ref double waterLevel)
    {
        int bi = Math.Clamp((int)Math.Floor((x - _origin) / Bucket), 0, _side - 1); // clamp like Build (east/south edge posts)
        int bj = Math.Clamp((int)Math.Floor((z - _origin) / Bucket), 0, _side - 1);
        double h0 = ground;
        foreach (int id in _buckets[bj * _side + bi])
        {
            int bo = id * 4;
            if (x < _box[bo] || z < _box[bo + 1] || x > _box[bo + 2] || z > _box[bo + 3])
            {
                continue;
            }

            (int r, int k) = _segs[id];
            River rv = Rivers[r];
            double ax = rv.X[k], az = rv.Z[k], vx = rv.X[k + 1] - ax, vz = rv.Z[k + 1] - az;
            double len2 = vx * vx + vz * vz;
            double t = len2 > 0 ? Shape.Clamp01(((x - ax) * vx + (z - az) * vz) / len2) : 0;
            double ex = ax + t * vx - x, ez = az + t * vz - z;
            double d = Math.Sqrt(ex * ex + ez * ez);
            double halfW = (rv.Width[k] + (rv.Width[k + 1] - rv.Width[k]) * t) / 2;
            if (d >= halfW + bankWidthM)
            {
                continue;
            }

            // The surface never stands more than one channel depth above the uncarved ground (or the sea): the profile comes
            // from the coarse grid, and where the fine terrain dips under it — the fine coastline running inland of the coarse
            // one — the river hung metres above its own bed, 8 m at a seed 1 mouth (2026-11-07).
            double depth = rv.Depth[k] + (rv.Depth[k + 1] - rv.Depth[k]) * t;
            double s = Math.Min(rv.S[k] + (rv.S[k + 1] - rv.S[k]) * t, Math.Max(h0, WaterStage.SeaLevel) + depth);
            if (d < halfW)
            {
                double u = d / halfW;
                ground = Math.Min(ground, s - depth * (1 - u * u));
                waterLevel = Math.Max(waterLevel, s);
            }
            else
            {
                double bank = Shape.SmoothStep(halfW, halfW + bankWidthM, d);
                ground = Math.Min(ground, Shape.Lerp(s + 0.2, h0, bank));
            }
        }
    }

    /// <summary>Segment count (tests, diagnostics).</summary>
    public int SegmentCount => _segs.Length;

    /// <summary>The reach the buckets were built with: half the maximum width + the bank width.</summary>
    public double Reach => _reach;
}
