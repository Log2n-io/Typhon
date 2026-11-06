namespace Mmorpg.Terra.Core;

/// <summary>
/// Trigonometry with the same bits on every platform. <see cref="Math.Sin(double)"/>, <c>Cos</c> and <c>Atan2</c> forward to
/// the platform libm (MSVC CRT, glibc; x64, arm64), which is not required to round correctly. One ulp of difference flips
/// an accept/reject decision in a layout, so a whole town could differ between a Windows and a Linux host (review
/// 2026-11-07). Only <c>+ − × /</c>, <see cref="Math.Floor(double)"/> and <see cref="Math.Sqrt(double)"/> (IEEE: correctly
/// rounded everywhere) are used. Accuracy ~1e−15 absolute: far beyond what a layout needs; determinism is the point.
/// </summary>
public static class DetMath
{
    private const double PiOver2 = 1.57079632679489661923;
    private const double PiOver2Hi = 1.5707963267341256; // Cody–Waite split of π/2: hi has trailing zero bits
    private const double PiOver2Lo = 6.077100506506192e-11;

    /// <summary>sin and cos of <paramref name="a"/> radians.</summary>
    public static (double Sin, double Cos) SinCos(double a)
    {
        double q = Math.Floor(a / PiOver2 + 0.5);
        double r = a - q * PiOver2Hi - q * PiOver2Lo; // r ∈ [−π/4, π/4] (to rounding)
        double r2 = r * r;
        // Taylor to r^17 / r^16: the truncation error at |r| = π/4 is < 1e−17.
        double s = r * (1 + r2 * (-1.0 / 6 + r2 * (1.0 / 120 + r2 * (-1.0 / 5040 + r2 * (1.0 / 362880 + r2 * (-1.0 / 39916800
            + r2 * (1.0 / 6227020800 + r2 * (-1.0 / 1307674368000 + r2 * (1.0 / 355687428096000)))))))));
        double c = 1 + r2 * (-0.5 + r2 * (1.0 / 24 + r2 * (-1.0 / 720 + r2 * (1.0 / 40320 + r2 * (-1.0 / 3628800
            + r2 * (1.0 / 479001600 + r2 * (-1.0 / 87178291200 + r2 * (1.0 / 20922789888000))))))));
        long k = (long)q & 3;
        return k switch
        {
            0 => (s, c),
            1 => (c, -s),
            2 => (-s, -c),
            _ => (-c, s),
        };
    }

    public static double Sin(double a) => SinCos(a).Sin;

    public static double Cos(double a) => SinCos(a).Cos;

    /// <summary>atan2(y, x) in (−π, π], as <see cref="Math.Atan2(double, double)"/>; 0 for (0, 0).</summary>
    public static double Atan2(double y, double x)
    {
        if (x == 0 && y == 0)
        {
            return 0;
        }

        double ax = Math.Abs(x), ay = Math.Abs(y);
        bool swap = ay > ax;
        double t = swap ? ax / ay : ay / ax; // t ∈ [0, 1]
        double a = Atan01(t);
        if (swap)
        {
            a = PiOver2 - a;
        }

        if (x < 0)
        {
            a = 2 * PiOver2 - a;
        }

        return y < 0 ? -a : a;
    }

    /// <summary>atan(t) for t ∈ [0, 1]: two half-angle reductions (|t| ≤ tan(π/16) ≈ 0.199), then the series.</summary>
    private static double Atan01(double t)
    {
        t /= 1 + Math.Sqrt(1 + t * t);
        t /= 1 + Math.Sqrt(1 + t * t);
        double t2 = t * t, sum = 0, term = t;
        for (int n = 0; n < 12; n++) // 0.199^25 / 25 < 1e−18
        {
            sum += term / (2 * n + 1);
            term *= -t2;
        }

        return 4 * sum;
    }
}
