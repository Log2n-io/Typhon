namespace Mmorpg.Motor;

/// <summary>
/// sin/cos with the same bits in C# and TS (twin: <c>ts/src/detmath.ts</c>): Cody–Waite reduction and a Taylor polynomial using
/// only + − × / and floor, as TERRA's <c>DetMath</c> (D4: never runtime <c>Math.Sin</c>). Used at load time only, to turn placement
/// yaws into unit vectors; pinned over all 65 536 u16 yaws by <c>golden/yaw.json</c>.
/// </summary>
public static class DetMath
{
    private const double PiOver2 = 1.57079632679489661923;
    private const double PiOver2Hi = 1.5707963267341256;
    private const double PiOver2Lo = 6.077100506506192e-11;

    public static void SinCos(double a, out double sin, out double cos)
    {
        double q = Math.Floor(a / PiOver2 + 0.5);
        double r = a - q * PiOver2Hi - q * PiOver2Lo;
        double r2 = r * r;
        double s = r * (1 + r2 * (-1.0 / 6 + r2 * (1.0 / 120 + r2 * (-1.0 / 5040 + r2 * (1.0 / 362880 + r2 * (-1.0 / 39916800
            + r2 * (1.0 / 6227020800 + r2 * (-1.0 / 1307674368000 + r2 * (1.0 / 355687428096000)))))))));
        double c = 1 + r2 * (-0.5 + r2 * (1.0 / 24 + r2 * (-1.0 / 720 + r2 * (1.0 / 40320 + r2 * (-1.0 / 3628800
            + r2 * (1.0 / 479001600 + r2 * (-1.0 / 87178291200 + r2 * (1.0 / 20922789888000))))))));
        long k = (long)q & 3;
        switch (k)
        {
            case 0:
                sin = s;
                cos = c;
                break;
            case 1:
                sin = c;
                cos = -s;
                break;
            case 2:
                sin = -s;
                cos = -c;
                break;
            default:
                sin = -c;
                cos = s;
                break;
        }
    }

    /// <summary>
    /// cos ψ, sin ψ of a TERRA instance yaw (u16, ψ = yaw · 2π / 65536, README §2). Quarter turns (0, 16384, 32768, 49152) are
    /// returned exactly.
    /// </summary>
    public static void YawU16(int yaw, out double cos, out double sin)
    {
        yaw &= 0xFFFF;
        if ((yaw & 0x3FFF) == 0)
        {
            QuarterTurn(yaw >> 14, out cos, out sin);
            return;
        }
        SinCos(yaw * (Math.PI / 32768), out sin, out cos);
    }

    /// <summary>cos, sin of q quarter turns (+90° about +Y each: +Z → +X), exact.</summary>
    public static void QuarterTurn(int q, out double cos, out double sin)
    {
        switch (q & 3)
        {
            case 0:
                cos = 1;
                sin = 0;
                break;
            case 1:
                cos = 0;
                sin = 1;
                break;
            case 2:
                cos = -1;
                sin = 0;
                break;
            default:
                cos = 0;
                sin = -1;
                break;
        }
    }
}
