using Mmorpg.Terra.Core;
using Mmorpg.Terra.Params;

namespace Mmorpg.Terra.Plan;

/// <summary>
/// A road polyline (double world x, z), its bed height profile <c>H</c> and a bridge flag per point (river crossings:
/// the river keeps its channel there). <c>From</c>/<c>To</c> are POI ids; a spur ends on another road (<c>To = −1</c>).
/// </summary>
public sealed record Road(double[] X, double[] Z, double[] H, bool[] Bridge, int From, int To, bool Spur);

/// <summary>Output of layer 6.</summary>
public sealed class RoadResult
{
    public required Road[] Roads { get; init; }

    /// <summary>Town pairs that were linked by the graph but found no passable path (steep or water-locked).</summary>
    public required (int From, int To)[] Failed { get; init; }

    public required PolylineIndex Index { get; init; }
}

/// <summary>
/// Layer 6 (README §3.1). Candidate links = the Gabriel graph over towns, pruned to its MST plus the shortest fraction of
/// the remaining edges (loops). Links are routed in a TOTAL order (MST edges by ascending length, then extras, ties by a
/// hash of the endpoint ids) because each route lowers the cost of cells already carrying a road — the result depends on
/// order, so the order is fixed (review change 4). Each link: A* on a <c>GridM</c> grid inside a window around the link,
/// cost = length × (1 + penalty × (grade / max)²), impassable above <c>MaxGrade</c> and on sea/lake cells, a bridge cost
/// on river cells. Paths become smoothed polylines with a smoothed bed profile; inside a town pad the bed is the pad.
/// </summary>
internal static class RoadStage
{
    private static ReadOnlySpan<int> Dx => [1, -1, 0, 0, 1, -1, 1, -1];

    private static ReadOnlySpan<int> Dz => [0, 0, 1, -1, 1, 1, -1, -1];

    public static RoadResult Run(ulong seed, WorldParams p, WorldGrid world, WaterResult water, List<Poi> pois)
    {
        RoadParams rp = p.Road;
        double reach = rp.WidthM / 2 + rp.ShoulderM;
        var roads = new List<Road>();
        var failed = new List<(int, int)>();
        Poi[] towns = [.. pois.Where(q => q.Type == PoiType.Town)];
        var grid = new RoadGrid(world, water, rp.GridM);
        if (rp.Enabled && towns.Length >= 2)
        {
            foreach ((int a, int b) in LinkOrder(seed, towns, rp.ExtraEdgeFraction))
            {
                Road r = Route(grid, rp, towns[a], towns[b].X, towns[b].Z, towns[b], spur: false);
                if (r is null)
                {
                    failed.Add((towns[a].Id, towns[b].Id));
                }
                else
                {
                    roads.Add(r);
                }
            }
        }

        return Finish(roads, failed, world, reach);
    }

    /// <summary>Spurs from each fortress to the nearest point of an existing road (after fortresses are placed).</summary>
    public static RoadResult AddSpurs(WorldParams p, WorldGrid world, WaterResult water, List<Poi> pois, RoadResult result)
    {
        RoadParams rp = p.Road;
        if (!rp.Enabled || result.Roads.Length == 0)
        {
            return result;
        }

        var roads = result.Roads.ToList();
        var failed = result.Failed.ToList();
        var grid = new RoadGrid(world, water, rp.GridM);
        foreach (Road r in roads)
        {
            grid.MarkRoad(r);
        }

        foreach (Poi f in pois.Where(q => q.Type == PoiType.Fortress))
        {
            if (!result.Index.Nearest(f.X, f.Z, out int line, out int seg, out double t, out _))
            {
                continue;
            }

            Road target = result.Roads[line];
            double tx = target.X[seg] + (target.X[seg + 1] - target.X[seg]) * t;
            double tz = target.Z[seg] + (target.Z[seg + 1] - target.Z[seg]) * t;
            Road spur = Route(grid, rp, f, tx, tz, null, spur: true);
            if (spur is null)
            {
                failed.Add((f.Id, -1));
            }
            else
            {
                roads.Add(spur);
            }
        }

        return Finish(roads, failed, world, rp.WidthM / 2 + rp.ShoulderM);
    }

    private static RoadResult Finish(List<Road> roads, List<(int, int)> failed, WorldGrid world, double reach) => new()
    {
        Roads = [.. roads],
        Failed = [.. failed],
        Index = PolylineIndex.Build([.. roads.Select(r => r.X)], [.. roads.Select(r => r.Z)], world.OriginM, world.SizeM, reach),
    };

    /// <summary>Gabriel graph → MST (Kruskal) + the shortest fraction of the remaining edges, in a total order.</summary>
    internal static List<(int A, int B)> LinkOrder(ulong seed, Poi[] t, double extraFraction)
    {
        int n = t.Length;
        var edges = new List<(double Len, ulong Tie, int A, int B)>();
        for (int a = 0; a < n; a++)
        {
            for (int b = a + 1; b < n; b++)
            {
                double mx = (t[a].X + t[b].X) / 2, mz = (t[a].Z + t[b].Z) / 2;
                double r2 = ((t[a].X - t[b].X) * (t[a].X - t[b].X) + (t[a].Z - t[b].Z) * (t[a].Z - t[b].Z)) / 4;
                bool gabriel = true;
                for (int k = 0; k < n && gabriel; k++)
                {
                    if (k != a && k != b && (t[k].X - mx) * (t[k].X - mx) + (t[k].Z - mz) * (t[k].Z - mz) < r2)
                    {
                        gabriel = false;
                    }
                }

                if (gabriel)
                {
                    edges.Add((Math.Sqrt(r2) * 2, Hash64.Of(seed, 0x60, t[a].Id, t[b].Id), a, b));
                }
            }
        }

        edges.Sort((x, y) => x.Len != y.Len ? x.Len.CompareTo(y.Len) : x.Tie.CompareTo(y.Tie));
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int v) => parent[v] == v ? v : parent[v] = Find(parent[v]);
        var mst = new List<(int, int)>();
        var rest = new List<(int, int)>();
        foreach ((double _, ulong _, int a, int b) in edges)
        {
            int ra = Find(a), rb = Find(b);
            if (ra != rb)
            {
                parent[ra] = rb;
                mst.Add((a, b));
            }
            else
            {
                rest.Add((a, b));
            }
        }

        int extra = (int)Math.Ceiling(rest.Count * extraFraction);
        return [.. mst, .. rest.Take(extra)];
    }

    /// <summary>
    /// A* from a POI to a target point, first inside a window around the link (margin = max(param, ¾ of the link length)),
    /// then — if the detour leaves that window — over the whole world. Null only when no road-legal path exists at all.
    /// </summary>
    private static Road Route(RoadGrid g, RoadParams rp, Poi from, double toX, double toZ, Poi toPoi, bool spur)
    {
        double len = Math.Sqrt((toX - from.X) * (toX - from.X) + (toZ - from.Z) * (toZ - from.Z));
        return RouteIn(g, rp, from, toX, toZ, toPoi, spur, Math.Max(rp.WindowMarginM, 0.75 * len))
            ?? RouteIn(g, rp, from, toX, toZ, toPoi, spur, double.PositiveInfinity);
    }

    private static Road RouteIn(RoadGrid g, RoadParams rp, Poi from, double toX, double toZ, Poi toPoi, bool spur, double marginM)
    {
        (int sx, int sz) = g.Cell(from.X, from.Z);
        (int gx, int gz) = g.Cell(toX, toZ);
        int m = double.IsPositiveInfinity(marginM) ? g.Side : (int)Math.Ceiling(marginM / g.CellM);
        int x0 = Math.Max(0, Math.Min(sx, gx) - m), x1 = Math.Min(g.Side - 1, Math.Max(sx, gx) + m);
        int z0 = Math.Max(0, Math.Min(sz, gz) - m), z1 = Math.Min(g.Side - 1, Math.Max(sz, gz) + m);
        int w = x1 - x0 + 1, hgt = z1 - z0 + 1;
        var cost = new double[w * hgt];
        Array.Fill(cost, double.PositiveInfinity);
        var prev = new int[w * hgt];
        var closed = new bool[w * hgt];
        var pq = new PriorityQueue<int, (double, long)>();
        long seq = 0;
        int start = (sz - z0) * w + (sx - x0), goal = (gz - z0) * w + (gx - x0);
        cost[start] = 0;
        prev[start] = -1;
        pq.Enqueue(start, (0, seq++));
        double hScale = rp.ReuseFactor; // admissible: the cheapest step costs length × reuse factor
        bool found = false;
        while (pq.TryDequeue(out int c, out _))
        {
            if (closed[c])
            {
                continue;
            }

            closed[c] = true;
            if (c == goal)
            {
                found = true;
                break;
            }

            int ci = c % w, cj = c / w;
            int wi = ci + x0, wj = cj + z0;
            double hc = g.Height(wi, wj);
            for (int d = 0; d < 8; d++)
            {
                int ni = ci + Dx[d], nj = cj + Dz[d];
                if ((uint)ni >= (uint)w || (uint)nj >= (uint)hgt)
                {
                    continue;
                }

                int nb = nj * w + ni;
                if (closed[nb])
                {
                    continue;
                }

                int nwi = ni + x0, nwj = nj + z0;
                byte kind = g.Kind(nwi, nwj);
                if (kind is WaterStage.Sea or WaterStage.LakeCell)
                {
                    continue;
                }

                double len = d < 4 ? g.CellM : g.CellM * 1.41421356237309505;
                double grade = Math.Abs(g.Height(nwi, nwj) - hc) / len;
                bool bridge = CrossesRiver(g.Kind, wi, wj, nwi, nwj);
                if (grade > rp.MaxGrade && !bridge)
                {
                    continue;
                }

                double gr = Math.Min(grade, rp.MaxGrade) / rp.MaxGrade;
                double step = len * (1 + rp.GradePenalty * gr * gr) * (g.IsRoad(nwi, nwj) ? rp.ReuseFactor : 1) + (bridge ? rp.BridgeCostM : 0);
                double nc = cost[c] + step;
                if (nc < cost[nb])
                {
                    cost[nb] = nc;
                    prev[nb] = c;
                    double dx = (nwi - gx) * g.CellM, dz = (nwj - gz) * g.CellM;
                    pq.Enqueue(nb, (nc + hScale * Math.Sqrt(dx * dx + dz * dz), seq++));
                }
            }
        }

        if (!found)
        {
            return null; // no MarkRoad happened: a failed window search leaves no trace for the retry
        }

        var cells = new List<int>();
        for (int c = goal; c >= 0; c = prev[c])
        {
            cells.Add(c);
        }

        cells.Reverse();
        int count = cells.Count;
        var x = new double[count];
        var z = new double[count];
        var h = new double[count];
        var br = new bool[count];
        for (int k = 0; k < count; k++)
        {
            int wi = cells[k] % w + x0, wj = cells[k] / w + z0;
            g.MarkRoad(wi, wj);
            (x[k], z[k]) = g.Center(wi, wj);
            h[k] = g.Height(wi, wj);
            br[k] = k == 0
                ? g.Kind(wi, wj) == WaterStage.RiverCell
                : CrossesRiver(g.Kind, cells[k - 1] % w + x0, cells[k - 1] / w + z0, wi, wj);
            if (br[k] && k > 0 && g.Kind(wi, wj) != WaterStage.RiverCell)
            {
                br[k - 1] = true; // a diagonal step over a river corner: the crossing lies between the two points
            }
        }

        x[0] = from.X;
        z[0] = from.Z;
        x[^1] = toX;
        z[^1] = toZ;
        // Profile: smoothed terrain heights; inside a town or fortress pad the bed is the pad itself.
        for (int it = 0; it < 3; it++)
        {
            h = MovingAverage(h, 3);
        }

        PinToPad(x, z, h, from);
        if (toPoi is not null)
        {
            PinToPad(x, z, h, toPoi);
        }

        for (int it = 0; it < 2; it++)
        {
            (x, z, h, br) = (Chaikin(x), Chaikin(z), Chaikin(h), ChaikinFlag(br));
        }

        // Fine water: a river's channel (width + banks) is wider than the coarse centre cells the planner sees, and a lake's
        // shore can wet a road skirting it. Any segment over fine water flags both its points (the bed then keeps the water,
        // and the dressing bridges it); measured every 2 m (seed 1 had wet road metres with no flag, 2026-11-07).
        for (int k = 0; k + 1 < x.Length; k++)
        {
            double dx = x[k + 1] - x[k], dz = z[k + 1] - z[k];
            int n = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(dx * dx + dz * dz) / 2));
            for (int q = 0; q <= n; q++)
            {
                if (g.OnFineWater(x[k] + dx * q / n, z[k] + dz * q / n))
                {
                    br[k] = br[k + 1] = true;
                    break;
                }
            }
        }

        LimitGrade(x, z, h, rp.MaxGrade);
        return new Road(x, z, h, br, from.Id, toPoi?.Id ?? -1, spur);
    }

    /// <summary>
    /// Enforces |Δh| ≤ maxGrade × length on every segment of the final profile (smoothing and pad pinning can locally push
    /// past it): a forward then a backward clamp pass. Deterministic, and the A* already kept the raw path legal, so the
    /// correction is small.
    /// </summary>
    internal static void LimitGrade(double[] x, double[] z, double[] h, double maxGrade)
    {
        for (int k = 1; k < h.Length; k++)
        {
            double d = maxGrade * Math.Sqrt((x[k] - x[k - 1]) * (x[k] - x[k - 1]) + (z[k] - z[k - 1]) * (z[k] - z[k - 1]));
            h[k] = Math.Clamp(h[k], h[k - 1] - d, h[k - 1] + d);
        }

        for (int k = h.Length - 2; k >= 0; k--)
        {
            double d = maxGrade * Math.Sqrt((x[k + 1] - x[k]) * (x[k + 1] - x[k]) + (z[k + 1] - z[k]) * (z[k + 1] - z[k]));
            h[k] = Math.Clamp(h[k], h[k + 1] - d, h[k + 1] + d);
        }
    }

    private static void PinToPad(double[] x, double[] z, double[] h, Poi pad)
    {
        double r = pad.RadiusM;
        for (int k = 0; k < x.Length; k++)
        {
            double d = Math.Sqrt((x[k] - pad.X) * (x[k] - pad.X) + (z[k] - pad.Z) * (z[k] - pad.Z));
            if (d < r * 1.6)
            {
                h[k] = Shape.Lerp(pad.PadHeightM, h[k], Shape.SmoothStep(r, r * 1.6, d));
            }
        }
    }

    private static double[] MovingAverage(double[] a, int r)
    {
        var o = new double[a.Length];
        for (int k = 0; k < a.Length; k++)
        {
            double s = 0;
            int c = 0;
            for (int d = -r; d <= r; d++)
            {
                int kk = k + d;
                if (kk >= 0 && kk < a.Length)
                {
                    s += a[kk];
                    c++;
                }
            }

            o[k] = s / c;
        }

        return o;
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

        r[o] = a[^1];
        return r;
    }

    /// <summary>
    /// Whether a step from cell a to its neighbour b crosses a river: b is a river cell, or the step is diagonal and cuts the
    /// corner of one (either orthogonal neighbour is a river cell). A river traced along a diagonal is a line of cells that
    /// touch only at corners; a diagonal step passes between two of them without entering either, so the endpoint test alone
    /// missed it: seed 1 had 0 bridge flags at visible crossings (2026-11-07).
    /// </summary>
    internal static bool CrossesRiver(Func<int, int, byte> kind, int ai, int aj, int bi, int bj)
    {
        if (kind(bi, bj) == WaterStage.RiverCell)
        {
            return true;
        }

        return ai != bi && aj != bj && (kind(bi, aj) == WaterStage.RiverCell || kind(ai, bj) == WaterStage.RiverCell);
    }

    /// <summary>Chaikin for a flag: a new point is a bridge if either source point was (keeps crossings covered).</summary>
    private static bool[] ChaikinFlag(bool[] a)
    {
        if (a.Length < 3)
        {
            return a;
        }

        var r = new bool[(a.Length - 1) * 2];
        r[0] = a[0];
        int o = 1;
        for (int k = 0; k + 1 < a.Length; k++)
        {
            if (k > 0)
            {
                r[o++] = a[k] || a[k + 1];
            }

            if (k + 2 < a.Length)
            {
                r[o++] = a[k] || a[k + 1];
            }
        }

        r[o] = a[^1];
        return r;
    }

    /// <summary>The global A* grid: heights sampled from the plan, coarse water kinds, and road occupancy for reuse.</summary>
    private sealed class RoadGrid
    {
        private readonly WorldGrid _world;
        private readonly WaterResult _water;
        private readonly bool[] _road;
        private readonly double[] _height;

        public RoadGrid(WorldGrid world, WaterResult water, double cellM)
        {
            _world = world;
            _water = water;
            CellM = cellM;
            Side = (int)Math.Ceiling(world.SizeM / cellM);
            _road = new bool[checked(Side * Side)];
            _height = new double[Side * Side];
            Array.Fill(_height, double.NaN); // sampled lazily: only the windows A* visits pay for it
        }

        public double CellM { get; }

        public int Side { get; }

        /// <summary>
        /// Fine water at (x, z) from the water stage alone (no road, no pad: no circularity): inside a river channel (its
        /// half width), or the lake mask's wet side (ChunkBaker's rule: mask > 0.5, or a lake corner with the ground under its
        /// level). Conservative where it approximates: a false positive costs a flag, a miss costs a road over open water.
        /// </summary>
        public bool OnFineWater(double x, double z)
        {
            double ground = double.MaxValue, level = double.NegativeInfinity;
            _water.Index.Carve(x, z, 0, ref ground, ref level);
            if (!double.IsNegativeInfinity(level))
            {
                return true;
            }

            CoarseGrid cg = _water.Height;
            double gx = (x - cg.OriginM) / cg.CellM, gz = (z - cg.OriginM) / cg.CellM;
            int ci = Math.Clamp((int)Math.Floor(gx), 0, cg.Posts - 2), cj = Math.Clamp((int)Math.Floor(gz), 0, cg.Posts - 2);
            double tx = Math.Clamp(gx - ci, 0, 1), tz = Math.Clamp(gz - cj, 0, 1), mask = 0, lake = double.NegativeInfinity;
            for (int q = 0; q < 4; q++)
            {
                int ii = ci + (q & 1), jj = cj + (q >> 1);
                double lv = _water.LakeLevel[jj * cg.Posts + ii];
                if (!double.IsNaN(lv))
                {
                    mask += ((q & 1) == 1 ? tx : 1 - tx) * ((q >> 1) == 1 ? tz : 1 - tz);
                    lake = Math.Max(lake, lv);
                }
            }

            return mask > 0.5 || (!double.IsNegativeInfinity(lake) && cg.SampleCubic(x, z) < lake + 0.5);
        }

        public (int, int) Cell(double x, double z) => (
            Math.Clamp((int)Math.Floor((x - _world.OriginM) / CellM), 0, Side - 1),
            Math.Clamp((int)Math.Floor((z - _world.OriginM) / CellM), 0, Side - 1));

        public (double, double) Center(int i, int j) => (_world.OriginM + (i + 0.5) * CellM, _world.OriginM + (j + 0.5) * CellM);

        public double Height(int i, int j)
        {
            int k = j * Side + i;
            double v = _height[k];
            if (double.IsNaN(v))
            {
                (double x, double z) = Center(i, j);
                v = _water.Height.SampleCubic(x, z);
                _height[k] = v;
            }

            return v;
        }

        public byte Kind(int i, int j)
        {
            (double x, double z) = Center(i, j);
            CoarseGrid cg = _water.Height;
            int ci = Math.Clamp((int)Math.Round((x - cg.OriginM) / cg.CellM), 0, cg.Posts - 1);
            int cj = Math.Clamp((int)Math.Round((z - cg.OriginM) / cg.CellM), 0, cg.Posts - 1);
            return _water.Kind[cj * cg.Posts + ci];
        }

        public bool IsRoad(int i, int j) => _road[j * Side + i];

        public void MarkRoad(int i, int j) => _road[j * Side + i] = true;

        public void MarkRoad(Road r)
        {
            foreach ((double x, double z) in r.X.Zip(r.Z))
            {
                (int i, int j) = Cell(x, z);
                MarkRoad(i, j);
            }
        }
    }
}
