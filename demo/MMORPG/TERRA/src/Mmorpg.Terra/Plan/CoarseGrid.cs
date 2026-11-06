namespace Mmorpg.Terra.Plan;

/// <summary>
/// A square raster of the coarse tier: <c>Posts²</c> doubles, row-major z outer, row 0 = north (z = −size/2, D16), post 0
/// at the world origin corner. Read-only once its stage has written it.
/// </summary>
public sealed class CoarseGrid
{
    public CoarseGrid(int posts, double cellM, double originM)
    {
        Posts = posts;
        CellM = cellM;
        OriginM = originM;
        Values = new double[checked(posts * posts)];
    }

    public int Posts { get; }

    public double CellM { get; }

    public double OriginM { get; }

    public double[] Values { get; }

    public double this[int i, int j] => Values[Math.Clamp(j, 0, Posts - 1) * Posts + Math.Clamp(i, 0, Posts - 1)];

    public double Coord(int i) => OriginM + i * CellM;

    /// <summary>
    /// Catmull-Rom bicubic sample at world <c>(x, z)</c>. Reads a 4 × 4 neighbourhood of the finished raster, so a fine post
    /// sampled from any chunk gets the same value: a pure function of the plan and the position (README §3).
    /// </summary>
    public double SampleCubic(double x, double z)
    {
        double gx = (x - OriginM) / CellM, gz = (z - OriginM) / CellM;
        double fx = Math.Floor(gx), fz = Math.Floor(gz);
        int ix = (int)fx, iz = (int)fz;
        double tx = gx - fx, tz = gz - fz;
        if (ix >= 1 && iz >= 1 && ix + 2 < Posts && iz + 2 < Posts)
        {
            // Interior: no clamping (identical values, 32 fewer Math.Clamp calls per post).
            double[] v = Values;
            int b = (iz - 1) * Posts + ix - 1, n = Posts;
            double q0 = CatmullRom(v[b], v[b + 1], v[b + 2], v[b + 3], tx);
            double q1 = CatmullRom(v[b + n], v[b + n + 1], v[b + n + 2], v[b + n + 3], tx);
            double q2 = CatmullRom(v[b + 2 * n], v[b + 2 * n + 1], v[b + 2 * n + 2], v[b + 2 * n + 3], tx);
            double q3 = CatmullRom(v[b + 3 * n], v[b + 3 * n + 1], v[b + 3 * n + 2], v[b + 3 * n + 3], tx);
            return CatmullRom(q0, q1, q2, q3, tz);
        }

        double r0 = CatmullRom(this[ix - 1, iz - 1], this[ix, iz - 1], this[ix + 1, iz - 1], this[ix + 2, iz - 1], tx);
        double r1 = CatmullRom(this[ix - 1, iz], this[ix, iz], this[ix + 1, iz], this[ix + 2, iz], tx);
        double r2 = CatmullRom(this[ix - 1, iz + 1], this[ix, iz + 1], this[ix + 1, iz + 1], this[ix + 2, iz + 1], tx);
        double r3 = CatmullRom(this[ix - 1, iz + 2], this[ix, iz + 2], this[ix + 1, iz + 2], this[ix + 2, iz + 2], tx);
        return CatmullRom(r0, r1, r2, r3, tz);
    }

    /// <summary>Bilinear sample: for masks and fields where overshoot is wrong.</summary>
    public double SampleLinear(double x, double z)
    {
        double gx = (x - OriginM) / CellM, gz = (z - OriginM) / CellM;
        double fx = Math.Floor(gx), fz = Math.Floor(gz);
        int ix = (int)fx, iz = (int)fz;
        double tx = gx - fx, tz = gz - fz;
        double a = this[ix, iz] + (this[ix + 1, iz] - this[ix, iz]) * tx;
        double b = this[ix, iz + 1] + (this[ix + 1, iz + 1] - this[ix, iz + 1]) * tx;
        return a + (b - a) * tz;
    }

    private static double CatmullRom(double p0, double p1, double p2, double p3, double t)
        => p1 + 0.5 * t * (p2 - p0 + t * (2 * p0 - 5 * p1 + 4 * p2 - p3 + t * (3 * (p1 - p2) + p3 - p0)));
}
