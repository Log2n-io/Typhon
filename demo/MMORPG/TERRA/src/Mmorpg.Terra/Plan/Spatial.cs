using Mmorpg.Terra.Core;

namespace Mmorpg.Terra.Plan;

/// <summary>
/// Bucket grid over polylines (roads) for the fine tier: the nearest segment to a point within a reach. Immutable once
/// built; ties keep the lowest (polyline, segment) id, so the answer is a pure function of the point.
/// </summary>
public sealed class PolylineIndex
{
    private const double Bucket = 128;
    private readonly int _side;
    private readonly double _origin;
    private readonly int[][] _buckets;
    private readonly (int Line, int Seg)[] _segs;
    private readonly double[] _box;
    private readonly IReadOnlyList<double[]> _xs;
    private readonly IReadOnlyList<double[]> _zs;

    private PolylineIndex(int side, double origin, int[][] buckets, (int, int)[] segs, double[] box, IReadOnlyList<double[]> xs, IReadOnlyList<double[]> zs)
    {
        _side = side;
        _origin = origin;
        _buckets = buckets;
        _segs = segs;
        _box = box;
        _xs = xs;
        _zs = zs;
    }

    public static PolylineIndex Build(IReadOnlyList<double[]> xs, IReadOnlyList<double[]> zs, double origin, double size, double reach)
    {
        int side = Math.Max(1, (int)Math.Ceiling(size / Bucket));
        var lists = new List<int>[side * side];
        var segs = new List<(int, int)>();
        var box = new List<double>();
        for (int l = 0; l < xs.Count; l++)
        {
            double[] x = xs[l], z = zs[l];
            for (int k = 0; k + 1 < x.Length; k++)
            {
                int id = segs.Count;
                segs.Add((l, k));
                double x0 = Math.Min(x[k], x[k + 1]) - reach, x1 = Math.Max(x[k], x[k + 1]) + reach;
                double z0 = Math.Min(z[k], z[k + 1]) - reach, z1 = Math.Max(z[k], z[k + 1]) + reach;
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

        return new PolylineIndex(side, origin, buckets, [.. segs], [.. box], xs, zs);
    }

    /// <summary>Nearest segment within the build reach: polyline, segment, parameter t ∈ [0, 1] and distance.</summary>
    public bool Nearest(double x, double z, out int line, out int seg, out double t, out double dist)
    {
        line = seg = -1;
        t = dist = 0;
        int bi = Math.Clamp((int)Math.Floor((x - _origin) / Bucket), 0, _side - 1);
        int bj = Math.Clamp((int)Math.Floor((z - _origin) / Bucket), 0, _side - 1);
        double best = double.PositiveInfinity;
        foreach (int id in _buckets[bj * _side + bi])
        {
            int bo = id * 4;
            if (x < _box[bo] || z < _box[bo + 1] || x > _box[bo + 2] || z > _box[bo + 3])
            {
                continue;
            }

            (int l, int k) = _segs[id];
            double[] xs = _xs[l], zs = _zs[l];
            double ax = xs[k], az = zs[k], vx = xs[k + 1] - ax, vz = zs[k + 1] - az;
            double len2 = vx * vx + vz * vz;
            double tt = len2 > 0 ? Shape.Clamp01(((x - ax) * vx + (z - az) * vz) / len2) : 0;
            double ex = ax + tt * vx - x, ez = az + tt * vz - z;
            double d2 = ex * ex + ez * ez;
            if (d2 < best)
            {
                best = d2;
                line = l;
                seg = k;
                t = tt;
            }
        }

        if (line < 0)
        {
            return false;
        }

        dist = Math.Sqrt(best);
        return true;
    }
}

/// <summary>Bucket grid over discs (POI pads with their blend ring). Immutable once built.</summary>
public sealed class DiscIndex
{
    private const double Bucket = 256;
    private readonly int _side;
    private readonly double _origin;
    private readonly int[][] _buckets;

    private DiscIndex(int side, double origin, int[][] buckets)
    {
        _side = side;
        _origin = origin;
        _buckets = buckets;
    }

    public static DiscIndex Build(IReadOnlyList<(double X, double Z, double Reach)> discs, double origin, double size)
    {
        int side = Math.Max(1, (int)Math.Ceiling(size / Bucket));
        var lists = new List<int>[side * side];
        for (int d = 0; d < discs.Count; d++)
        {
            (double x, double z, double r) = discs[d];
            int bi0 = Math.Clamp((int)Math.Floor((x - r - origin) / Bucket), 0, side - 1);
            int bi1 = Math.Clamp((int)Math.Floor((x + r - origin) / Bucket), 0, side - 1);
            int bj0 = Math.Clamp((int)Math.Floor((z - r - origin) / Bucket), 0, side - 1);
            int bj1 = Math.Clamp((int)Math.Floor((z + r - origin) / Bucket), 0, side - 1);
            for (int bj = bj0; bj <= bj1; bj++)
            {
                for (int bi = bi0; bi <= bi1; bi++)
                {
                    (lists[bj * side + bi] ??= []).Add(d);
                }
            }
        }

        var buckets = new int[side * side][];
        for (int b = 0; b < buckets.Length; b++)
        {
            buckets[b] = lists[b] is null ? [] : [.. lists[b]];
        }

        return new DiscIndex(side, origin, buckets);
    }

    /// <summary>Disc ids whose reach may cover (x, z), in ascending id order.</summary>
    public ReadOnlySpan<int> Candidates(double x, double z)
    {
        int bi = Math.Clamp((int)Math.Floor((x - _origin) / Bucket), 0, _side - 1);
        int bj = Math.Clamp((int)Math.Floor((z - _origin) / Bucket), 0, _side - 1);
        return _buckets[bj * _side + bi];
    }
}
