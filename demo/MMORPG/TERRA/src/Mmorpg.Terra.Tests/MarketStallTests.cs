using Mmorpg.Terra.Bake;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using NUnit.Framework;

namespace Mmorpg.Terra.Tests;

/// <summary>Town markets (catalogue 62 stalls, role <c>stall</c>): a ring on the plaza, fronts facing the centre.</summary>
public sealed class MarketStallTests
{
    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void Towns_HaveMarketStalls_FacingThePlaza_16km()
    {
        WorldPlan plan = WorldGenerator.Plan(1, new WorldParams { SizeM = 16384, SpacingM = 4, CellsPerChunk = 64 });
        int towns = 0, withStalls = 0, stalls = 0;
        foreach (Poi q in plan.Pois)
        {
            if (q.Type != PoiType.Town)
            {
                continue;
            }

            towns++;
            int here = 0;
            foreach (Dressing.Item it in Dressing.Layout(plan, q))
            {
                if (it.Role != "stall")
                {
                    continue;
                }

                here++;
                // Front (+z after the yaw) points at the plaza centre.
                (double sin, double cos) = Core.DetMath.SinCos(it.Yaw);
                double tx = q.X - it.X, tz = q.Z - it.Z, len = Math.Sqrt((tx * tx) + (tz * tz));
                Assert.That(((sin * tx) + (cos * tz)) / len, Is.GreaterThan(0.99), $"stall at ({it.X:F0}, {it.Z:F0}) faces away");
            }

            stalls += here;
            if (here > 0)
            {
                withStalls++;
            }
        }

        TestContext.Out.WriteLine($"{towns} towns, {withStalls} with stalls, {stalls} stalls");
        Assert.That(towns, Is.GreaterThan(0));
        Assert.That(withStalls, Is.EqualTo(towns), $"{stalls} stalls over {withStalls} / {towns} towns");
    }
}
