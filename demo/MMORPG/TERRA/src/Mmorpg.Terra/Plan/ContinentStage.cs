using Mmorpg.Terra.Core;
using Mmorpg.Terra.Params;

namespace Mmorpg.Terra.Plan;

/// <summary>A mountain range: a seeded polyline the ridged term is weighted along.</summary>
public sealed record RangeLine(double[] Points);

/// <summary>Output of layer 1's coarse tier.</summary>
public sealed class ContinentResult
{
    public required CoarseGrid Height { get; init; }

    /// <summary>The coast-noise value at which the land fraction is met (diagnostic).</summary>
    public required double CoastThreshold { get; init; }

    public required RangeLine[] Ranges { get; init; }
}

/// <summary>
/// Layer 1, coarse tier (README §3.1): domain-warped coast noise minus a radial falloff, thresholded at the exact land
/// fraction; ranges = ridged noise weighted along seeded polylines; hills; authored peaks.
/// </summary>
internal static class ContinentStage
{
    private const ulong StreamWarpX = 0x10, StreamWarpZ = 0x11, StreamCoast = 0x12, StreamHills = 0x13, StreamRidge = 0x14,
        StreamRanges = 0x15, StreamShape = 0x16;

    public static ContinentResult Run(ulong seed, WorldParams p, WorldGrid world)
    {
        ContinentParams c = p.Continent;
        int posts = (int)(world.SizeM / p.CoarseCellM) + 1;
        var height = new CoarseGrid(posts, p.CoarseCellM, world.OriginM);
        if (!c.Enabled)
        {
            Array.Fill(height.Values, c.FlatHeightM);
            AddPeaks(height, c);
            return new ContinentResult { Height = height, CoastThreshold = double.NaN, Ranges = [] };
        }

        double half = world.SizeM / 2;

        // 1. Coast field s over the raster (parallel over rows: every post is independent, so order cannot change a bit).
        var coast = new double[posts * posts];
        Parallel.For(0, posts, j =>
        {
            double z = height.Coord(j);
            for (int i = 0; i < posts; i++)
            {
                double x = height.Coord(i);
                double wl = c.CoastWavelengthM;
                double wx = x + c.CoastWarpM * Noise.Fbm(Hash64.Of(seed, StreamWarpX), x / wl, z / wl, 3);
                double wz = z + c.CoastWarpM * Noise.Fbm(Hash64.Of(seed, StreamWarpZ), x / wl, z / wl, 3);
                double n = Noise.Fbm(Hash64.Of(seed, StreamCoast), wx / wl, wz / wl, 5);
                double r = Math.Sqrt(x * x + z * z) / half;
                double shape = c.ShapeAmplitude * Noise.Fbm(Hash64.Of(seed, StreamShape), x / c.ShapeWavelengthM, z / c.ShapeWavelengthM, 2);
                // Two jobs, two terms: the radial falloff shapes the continent (weak = ragged), the square border guarantees
                // ocean at the world edge whatever the shape (a ragged coast must never run off the map).
                double edge = Math.Max(Math.Abs(x), Math.Abs(z)) / half;
                coast[j * posts + i] = n + shape - c.FalloffStrength * Shape.SmoothStep(c.FalloffStart, 1.0, r)
                    - 3 * Shape.SmoothStep(c.EdgeOceanStart, 1.0, edge);
            }
        });

        // 2. Exact land fraction: the threshold is the (1 − fraction) quantile of s. Sorting a copy is deterministic.
        bool allLand = c.LandFraction >= 1;
        double tau = allLand ? double.NegativeInfinity
            : Select((double[])coast.Clone(), Math.Clamp((int)((1 - c.LandFraction) * coast.Length), 0, coast.Length - 1));
        const double band = 0.035; // coast transition, in units of s

        // 3. Range polylines, seeded inside the land.
        RangeLine[] ranges = SeedRanges(seed, c, height, coast, tau, half);

        // 4. Height.
        Parallel.For(0, posts, j =>
        {
            double z = height.Coord(j);
            for (int i = 0; i < posts; i++)
            {
                double x = height.Coord(i);
                double s = coast[j * posts + i];
                double land = allLand ? 1 : Shape.SmoothStep(tau - band, tau + band, s);
                double hills = c.HillsHeightM * (0.5 + 0.5 * Noise.Fbm(Hash64.Of(seed, StreamHills), x / c.HillsWavelengthM, z / c.HillsWavelengthM, 4));
                double mountains = 0;
                if (ranges.Length > 0)
                {
                    double d = DistanceToRanges(ranges, x, z);
                    double w = Shape.SmoothStep(c.RangeWidthM, 0, d);
                    if (w > 0)
                    {
                        double rw = c.RangeWidthM;
                        mountains = c.MountainHeightM * w * Noise.Ridged(Hash64.Of(seed, StreamRidge), x / rw, z / rw, 4);
                    }
                }

                // Inland grows with distance from the coast so mountains never stand in the surf.
                double inland = allLand ? 1 : Shape.SmoothStep(tau, tau + 0.25, s);
                double onLand = 2 + hills * (0.3 + 0.7 * inland) + mountains * inland;
                height.Values[j * posts + i] = Shape.Lerp(-c.SeaDepthM, onLand, land);
            }
        });

        AddPeaks(height, c);
        return new ContinentResult { Height = height, CoastThreshold = tau, Ranges = ranges };
    }

    private static RangeLine[] SeedRanges(ulong seed, ContinentParams c, CoarseGrid g, double[] coast, double tau, double half)
    {
        var result = new List<RangeLine>();
        const int segments = 8;
        for (int r = 0; r < c.Ranges; r++)
        {
            ulong rs = Hash64.Of(seed, StreamRanges, r, 0);

            // Start: first hashed candidate well inside the land (bounded search; a world with no such land gets no range).
            double sx = 0, sz = 0;
            bool found = false;
            for (int k = 0; k < 256 && !found; k++)
            {
                ulong h = Hash64.Of(rs, (ulong)k);
                sx = (Hash64.ToUnit(h) * 2 - 1) * half * 0.8;
                sz = (Hash64.ToUnit(Hash64.Mix(h)) * 2 - 1) * half * 0.8;
                found = g.SampleLinearOf(coast, sx, sz) > tau + 0.15;
            }

            if (!found)
            {
                continue;
            }

            // Direction: a random unit vector by rejection, no trig.
            double dx, dz, len2;
            ulong dh = Hash64.Of(rs, 0xD1);
            do
            {
                dh = Hash64.Mix(dh);
                dx = Hash64.ToUnit(dh) * 2 - 1;
                dz = Hash64.ToUnit(Hash64.Mix(dh ^ 0x55)) * 2 - 1;
                len2 = dx * dx + dz * dz;
            }
            while (len2 < 1e-4 || len2 > 1);

            double inv = 1 / Math.Sqrt(len2);
            dx *= inv;
            dz *= inv;

            // Centre the line on the start point; wander a little at each segment.
            double step = c.RangeLengthM / segments;
            double px = sx - dx * c.RangeLengthM / 2, pz = sz - dz * c.RangeLengthM / 2;
            var pts = new double[(segments + 1) * 2];
            pts[0] = px;
            pts[1] = pz;
            for (int k = 1; k <= segments; k++)
            {
                ulong th = Hash64.Of(rs, 0x7A, k, 0);
                double turn = (Hash64.ToUnit(th) * 2 - 1) * 0.45;
                double nx = dx - dz * turn, nz = dz + dx * turn; // add a perpendicular component, renormalise
                double nl = 1 / Math.Sqrt(nx * nx + nz * nz);
                dx = nx * nl;
                dz = nz * nl;
                px += dx * step;
                pz += dz * step;
                pts[k * 2] = px;
                pts[k * 2 + 1] = pz;
            }

            result.Add(new RangeLine(pts));
        }

        return [.. result];
    }

    private static double DistanceToRanges(RangeLine[] ranges, double x, double z)
    {
        double best = double.PositiveInfinity;
        foreach (RangeLine r in ranges)
        {
            double[] p = r.Points;
            for (int k = 0; k + 3 < p.Length; k += 2)
            {
                double ax = p[k], az = p[k + 1], bx = p[k + 2], bz = p[k + 3];
                double vx = bx - ax, vz = bz - az;
                double t = Shape.Clamp01(((x - ax) * vx + (z - az) * vz) / (vx * vx + vz * vz));
                double ex = ax + t * vx - x, ez = az + t * vz - z;
                double d2 = ex * ex + ez * ez;
                if (d2 < best)
                {
                    best = d2;
                }
            }
        }

        return Math.Sqrt(best);
    }

    /// <summary>
    /// k-th smallest value (quickselect, Hoare partition, median-of-three on indices): O(n) instead of a full sort. Works in
    /// place on a scratch copy; deterministic because pivots depend only on indices and values.
    /// </summary>
    internal static double Select(double[] a, int k)
    {
        int lo = 0, hi = a.Length - 1;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            double x = a[lo], y = a[mid], z = a[hi];
            double pivot = x < y ? (y < z ? y : x < z ? z : x) : (x < z ? x : y < z ? z : y);
            int i = lo, j = hi;
            while (i <= j)
            {
                while (a[i] < pivot)
                {
                    i++;
                }

                while (a[j] > pivot)
                {
                    j--;
                }

                if (i <= j)
                {
                    (a[i], a[j]) = (a[j], a[i]);
                    i++;
                    j--;
                }
            }

            if (k <= j)
            {
                hi = j;
            }
            else if (k >= i)
            {
                lo = i;
            }
            else
            {
                return a[k];
            }
        }

        return a[k];
    }

    private static void AddPeaks(CoarseGrid g, ContinentParams c)
    {
        foreach (PeakSpec pk in c.Peaks)
        {
            // Only the posts the bump can reach (review: was a full-grid sweep per peak).
            int i0 = Math.Max(0, (int)Math.Floor((pk.X - pk.RadiusM - g.OriginM) / g.CellM));
            int i1 = Math.Min(g.Posts - 1, (int)Math.Ceiling((pk.X + pk.RadiusM - g.OriginM) / g.CellM));
            int j0 = Math.Max(0, (int)Math.Floor((pk.Z - pk.RadiusM - g.OriginM) / g.CellM));
            int j1 = Math.Min(g.Posts - 1, (int)Math.Ceiling((pk.Z + pk.RadiusM - g.OriginM) / g.CellM));
            for (int j = j0; j <= j1; j++)
            {
                double dz = g.Coord(j) - pk.Z;
                for (int i = i0; i <= i1; i++)
                {
                    double dx = g.Coord(i) - pk.X;
                    g.Values[j * g.Posts + i] += pk.HeightM * Shape.Bump(dx * dx + dz * dz, pk.RadiusM);
                }
            }
        }
    }
}

internal static class CoarseGridExtensions
{
    /// <summary>Bilinear sample of a raster that shares <paramref name="g"/>'s geometry but is not stored in it.</summary>
    public static double SampleLinearOf(this CoarseGrid g, double[] values, double x, double z)
    {
        double gx = (x - g.OriginM) / g.CellM, gz = (z - g.OriginM) / g.CellM;
        int ix = Math.Clamp((int)Math.Floor(gx), 0, g.Posts - 2), iz = Math.Clamp((int)Math.Floor(gz), 0, g.Posts - 2);
        double tx = Shape.Clamp01(gx - ix), tz = Shape.Clamp01(gz - iz);
        int n = g.Posts;
        double a = values[iz * n + ix] + (values[iz * n + ix + 1] - values[iz * n + ix]) * tx;
        double b = values[(iz + 1) * n + ix] + (values[(iz + 1) * n + ix + 1] - values[(iz + 1) * n + ix]) * tx;
        return a + (b - a) * tz;
    }
}
