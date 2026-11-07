using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using NUnit.Framework;

namespace Mmorpg.Terra.Tests;

/// <summary>Item 5 (mmo-main 2026-11-07: grid-straight creeks are a world-quality bug): river courses meander.</summary>
public sealed class RiverCourseTests
{
    private const double MaxAxisRunM = 60;

    /// <summary>
    /// The longest stretch of a polyline that stays within 1 m of one line parallel to the x or z axis, metres.
    /// </summary>
    internal static double LongestAxisRun(double[] x, double[] z)
    {
        double best = 0;
        for (int i = 0; i < x.Length; i++)
        {
            for (int axis = 0; axis < 2; axis++)
            {
                double c = axis == 0 ? z[i] : x[i];
                double lo = c, hi = c;
                for (int j = i + 1; j < x.Length; j++)
                {
                    double v = axis == 0 ? z[j] : x[j];
                    lo = Math.Min(lo, v);
                    hi = Math.Max(hi, v);
                    if (hi - lo > 2)
                    {
                        break;
                    }

                    best = Math.Max(best, Math.Abs(axis == 0 ? x[j] - x[i] : z[j] - z[i]));
                }
            }
        }

        return best;
    }

    [Test]
    public void LongestAxisRun_MeasuresStraightAxisStretches()
    {
        Assert.That(LongestAxisRun([0, 50, 100, 150], [0, 0.2, -0.3, 0]), Is.EqualTo(150).Within(1e-9));
        Assert.That(LongestAxisRun([0, 10, 20, 30], [0, 10, 20, 30]), Is.LessThan(5)); // a diagonal is not an axis run
    }

    [Test]
    public void NoRiver_RunsStraightAlongAGridAxis_ForMoreThan60m_16km()
    {
        WorldPlan plan = WorldGenerator.Plan(1, new WorldParams { SizeM = 16384, SpacingM = 4, CellsPerChunk = 64 });
        double worst = 0;
        int rivers = 0;
        foreach (River r in plan.Water.Rivers)
        {
            rivers++;
            worst = Math.Max(worst, LongestAxisRun(r.X, r.Z));
        }

        Assert.That(rivers, Is.GreaterThan(0));
        Assert.That(worst, Is.LessThanOrEqualTo(MaxAxisRunM), $"longest straight grid-axis run {worst:F0} m over {rivers} rivers");
    }

    [Test]
    public void Meander_KeepsTheSurfaceNonIncreasing_AndTheEndsInPlace()
    {
        double[] x = [0, 100, 200, 300, 400], z = [0, 0, 0, 0, 0], s = [10, 9, 9, 7, 5], w = [6, 6, 6, 6, 6], d = [1, 1, 1, 1, 1];
        var (mx, mz, ms, _, _) = WaterStage.Meander(x, z, s, w, d, 12345, 32);
        Assert.That(mx[0], Is.EqualTo(0).Within(1e-9));
        Assert.That(mz[0], Is.EqualTo(0).Within(1e-9));
        Assert.That(mx[^1], Is.EqualTo(400).Within(1e-9));
        Assert.That(mz[^1], Is.EqualTo(0).Within(1e-9));
        for (int k = 1; k < ms.Length; k++)
        {
            Assert.That(ms[k], Is.LessThanOrEqualTo(ms[k - 1] + 1e-12));
        }

        Assert.That(mz.Max(v => Math.Abs(v)), Is.GreaterThan(3).And.LessThanOrEqualTo(0.45 * 32 + 1e-9));
    }
}
