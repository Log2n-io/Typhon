using Mmorpg.Terra.Core;
using Mmorpg.Terra.Params;

namespace Mmorpg.Terra.Plan;

/// <summary>Output of layer 2 (coarse).</summary>
public sealed class ClimateResult
{
    /// <summary>°C, at the terrain surface.</summary>
    public required CoarseGrid Temperature { get; init; }

    /// <summary>0 (dry) .. 1 (wet).</summary>
    public required CoarseGrid Moisture { get; init; }
}

/// <summary>
/// Layer 2 (README §3.1): temperature = latitude gradient (north colder, D16) − lapse rate × height + low-frequency noise;
/// moisture = a wind march — each line along the prevailing wind picks moisture up over the sea and rains it out over
/// land, more where the ground rises, which leaves rain shadows behind ranges. Then a box blur.
/// </summary>
internal static class ClimateStage
{
    private const ulong StreamTemp = 0x30;

    public static ClimateResult Run(ulong seed, WorldParams p, CoarseGrid height)
    {
        ClimateParams c = p.Climate;
        int n = height.Posts;
        var temp = new CoarseGrid(n, height.CellM, height.OriginM);
        var moist = new CoarseGrid(n, height.CellM, height.OriginM);
        if (!c.Enabled)
        {
            Array.Fill(temp.Values, 15.0);
            Array.Fill(moist.Values, 0.5);
            return new ClimateResult { Temperature = temp, Moisture = moist };
        }

        double half = (n - 1) * height.CellM / 2;
        Parallel.For(0, n, j =>
        {
            double z = height.Coord(j);
            double lat = (z + half) / (2 * half); // 0 north .. 1 south
            for (int i = 0; i < n; i++)
            {
                double x = height.Coord(i);
                double h = Math.Max(0, height.Values[j * n + i]);
                double t = Shape.Lerp(c.NorthTempC, c.SouthTempC, lat) - c.LapseRateCPerKm * h / 1000;
                t += c.NoiseC * Noise.Fbm(Hash64.Of(seed, StreamTemp), x / c.NoiseWavelengthM, z / c.NoiseWavelengthM, 3);
                temp.Values[j * n + i] = t;
            }
        });

        // Wind march. Lines run along the wind; each line is independent, so lines run in parallel.
        double stepKm = height.CellM / 1000;
        var rain = new double[n * n];
        Parallel.For(0, n, line =>
        {
            double air = 1;
            double prevH = 0;
            for (int k = 0; k < n; k++)
            {
                int idx = Index(c.Wind, n, line, k);
                double h = height.Values[idx];
                if (h < 0) // same sea test as WaterStage
                {
                    air = Math.Min(1, air + c.SeaPickupPerKm * stepKm);
                    rain[idx] = air * c.RainPerKm; // sea: humid air, as if raining at the flat rate (feeds the coastal blur)
                    prevH = 0;
                    continue;
                }

                double uplift = Math.Max(0, h - prevH);
                double frac = Math.Min(0.9, c.RainPerKm * stepKm + c.UpliftRainPer100M * uplift / 100);
                double r = air * frac;
                air -= r;
                rain[idx] = r / stepKm; // rain per km of march
                prevH = h;
            }
        });

        // Moisture = blurred rain per km, squashed into 0..1: full air raining at the flat rate maps to 0.5.
        double[] blurred = BoxBlur(rain, n, c.MoistureBlurCells);
        for (int k = 0; k < blurred.Length; k++)
        {
            double v = blurred[k];
            moist.Values[k] = v / (v + c.RainPerKm);
        }

        return new ClimateResult { Temperature = temp, Moisture = moist };
    }

    /// <summary>Raster index of step <paramref name="k"/> along wind line <paramref name="line"/>, upwind first.</summary>
    private static int Index(WindFrom wind, int n, int line, int k) => wind switch
    {
        WindFrom.West => line * n + k,
        WindFrom.East => line * n + (n - 1 - k),
        WindFrom.North => k * n + line,
        _ => (n - 1 - k) * n + line,
    };

    /// <summary>Separable box blur, clamped edges, two passes (≈ tent filter). Deterministic: plain loops, fixed order.</summary>
    internal static double[] BoxBlur(double[] src, int n, int r)
    {
        if (r <= 0)
        {
            return (double[])src.Clone();
        }

        double[] a = (double[])src.Clone();
        double[] b = new double[a.Length];
        for (int pass = 0; pass < 2; pass++)
        {
            Blur1D(a, b, n, r, horizontal: true);
            Blur1D(b, a, n, r, horizontal: false);
        }

        return a;
    }

    private static void Blur1D(double[] src, double[] dst, int n, int r, bool horizontal)
    {
        Parallel.For(0, n, line =>
        {
            for (int k = 0; k < n; k++)
            {
                double sum = 0;
                for (int d = -r; d <= r; d++)
                {
                    int kk = Math.Clamp(k + d, 0, n - 1);
                    sum += horizontal ? src[line * n + kk] : src[kk * n + line];
                }

                if (horizontal)
                {
                    dst[line * n + k] = sum / (2 * r + 1);
                }
                else
                {
                    dst[k * n + line] = sum / (2 * r + 1);
                }
            }
        });
    }
}
