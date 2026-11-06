using Mmorpg.Terra.Bake;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using Mmorpg.Terra.Props;
using NUnit.Framework;

namespace Mmorpg.Terra.Tests;

/// <summary>
/// Layer 8b acceptance: every POI is dressed, every item stands on its flat pad inside the margin, clear of roads, with no
/// overlapping footprints, and each item is emitted by exactly one chunk (the one owning its centre). 16 km plan, placeholder
/// props (one box per role, so every role resolves).
/// </summary>
public sealed class DressingTests
{
    private static readonly WorldParams World16 = new() { SizeM = 16384, SpacingM = 4, CellsPerChunk = 64 };
    private WorldPlan _plan;

    [OneTimeSetUp]
    public void Plan() => _plan = WorldGenerator.Plan(1, World16);

    [Test]
    public void EveryPoi_IsDressed_TownsWithManyBuildings()
    {
        int dens = 0, camps = 0;
        foreach (Poi q in _plan.Pois)
        {
            Dressing.Item[] items = Dressing.Layout(_plan, q);
            int buildings = items.Count(i => i.IsBuilding);
            if (q.Type == PoiType.Lair)
            {
                camps += items.Any(i => i.Role == "building:tent") ? 1 : 0;
                dens += items.Any(i => i.Role == "lair_rock") ? 1 : 0;
            }

            switch (q.Type)
            {
                case PoiType.Town:
                    Assert.That(buildings, Is.GreaterThanOrEqualTo(25), $"town {q.Id}");
                    Assert.That(items.Count(i => i.Role == "street"), Is.GreaterThan(5), $"town {q.Id} clutter");
                    break;
                case PoiType.Fortress:
                    Assert.That(items.Count(i => i.Role == "building:castle"), Is.EqualTo(1), $"fortress {q.Id}");
                    Assert.That(items.Count(i => i.Role == "building:tower"), Is.GreaterThanOrEqualTo(4), $"fortress {q.Id} towers");
                    break;
                case PoiType.Lair:
                    bool den = items.Any(i => i.Role == "lair_rock"), camp = items.Any(i => i.Role == "building:tent");
                    Assert.That(den ^ camp, Is.True, $"lair {q.Id}: a den or a camp");
                    break;
                default:
                    Assert.That(items.Count(i => i.Role is "ruin_wall" or "ruin_pillar"), Is.GreaterThanOrEqualTo(6), $"ruin {q.Id}");
                    break;
            }
        }

        TestContext.Out.WriteLine($"lairs: {dens} dens, {camps} camps");
        Assert.That(dens, Is.GreaterThan(0), "dens occur");
        Assert.That(camps, Is.GreaterThan(0), "camps occur (the camp branch is alive)");
    }

    [Test]
    public void Items_StayOnThePad_ClearOfRoads_AndNeverOverlap()
    {
        double half = _plan.Params.Road.WidthM / 2;
        long roadChecks = 0;
        foreach (Poi q in _plan.Pois)
        {
            Dressing.Item[] items = Dressing.Layout(_plan, q);
            for (int a = 0; a < items.Length; a++)
            {
                Dressing.Item it = items[a];
                double d = Math.Sqrt((it.X - q.X) * (it.X - q.X) + (it.Z - q.Z) * (it.Z - q.Z));
                Assert.That(d + it.Fp, Is.LessThanOrEqualTo(q.RadiusM - 6 + 1e-9), $"{it.Role} of POI {q.Id} leaves the pad margin");
                // Brute force over every road segment, NOT the plan's index: an index query beyond its reach finds nothing, so
                // asserting through it could never catch a reach that is too short (review 2026-11-07).
                double dist = RoadDistance(it.X, it.Z);
                if (dist < half + 30)
                {
                    roadChecks++;
                }

                Assert.That(dist, Is.GreaterThanOrEqualTo(half + Dressing.RoadGap + it.Fp - 1e-9), $"{it.Role} of POI {q.Id} on a road");

                // Every post under the footprint disc (+ one spacing) is dry and at the pad height, as OnDryPad requires.
                foreach ((int i, int j) in PostsUnder(it.X, it.Z, it.Fp))
                {
                    ChunkBaker.PostSample ps = ChunkBaker.SamplePost(_plan, i, j);
                    Assert.That(ps.InWater, Is.False, $"{it.Role} of POI {q.Id} over water");
                    Assert.That(ps.Ground, Is.EqualTo((float)q.PadHeightM).Within(1e-3), $"{it.Role} of POI {q.Id} off the flat pad");
                }

                for (int b = a + 1; b < items.Length; b++)
                {
                    Dressing.Item o = items[b];
                    double lim = it.Fp + o.Fp;
                    Assert.That(Math.Sqrt((it.X - o.X) * (it.X - o.X) + (it.Z - o.Z) * (it.Z - o.Z)), Is.GreaterThanOrEqualTo(lim - 1e-9),
                        $"{it.Role} overlaps {o.Role} in POI {q.Id}");
                }
            }
        }

        Assert.That(roadChecks, Is.GreaterThan(0), "roads must pass near some dressing for the clearance check to bite");
    }

    private double RoadDistance(double x, double z)
    {
        double best = double.PositiveInfinity;
        foreach (Road r in _plan.Roads.Roads)
        {
            for (int k = 0; k + 1 < r.X.Length; k++)
            {
                double ax = r.X[k], az = r.Z[k], dx = r.X[k + 1] - ax, dz = r.Z[k + 1] - az, len2 = dx * dx + dz * dz;
                double t = len2 > 0 ? Math.Clamp(((x - ax) * dx + (z - az) * dz) / len2, 0, 1) : 0;
                double ex = ax + t * dx - x, ez = az + t * dz - z;
                best = Math.Min(best, Math.Sqrt(ex * ex + ez * ez));
            }
        }

        return best;
    }

    private IEnumerable<(int I, int J)> PostsUnder(double x, double z, double fp)
    {
        WorldGrid g = _plan.Grid;
        double s = g.SpacingM, reach = fp + s;
        for (int j = (int)Math.Floor((z - reach - g.OriginM) / s); j <= (int)Math.Ceiling((z + reach - g.OriginM) / s); j++)
        {
            for (int i = (int)Math.Floor((x - reach - g.OriginM) / s); i <= (int)Math.Ceiling((x + reach - g.OriginM) / s); i++)
            {
                double px = g.PostCoord(i) - x, pz = g.PostCoord(j) - z;
                if (i >= 0 && j >= 0 && i <= g.CellsPerSide && j <= g.CellsPerSide && px * px + pz * pz <= reach * reach)
                {
                    yield return (i, j);
                }
            }
        }
    }

    [Test]
    public void EachItem_IsEmittedByExactlyOneChunk_AtPadHeight_OnTheGround()
    {
        WorldGrid g = _plan.Grid;
        double chunkM = g.CellsPerChunk * g.SpacingM;
        // One POI of each type, plus the first lair that is a camp: every recipe crosses the ownership rule.
        IEnumerable<Poi> sample = _plan.Pois.GroupBy(p => p.Type).Select(g => g.First())
            .Concat(_plan.Pois.Where(p => p.Type == PoiType.Lair && Dressing.Layout(_plan, p).Any(i => i.Role == "building:tent")).Take(1));
        foreach (Poi q in sample)
        {
            Dressing.Item[] items = Dressing.Layout(_plan, q);
            int c0 = (int)Math.Floor((q.X - q.RadiusM - g.OriginM) / chunkM), c1 = (int)Math.Floor((q.X + q.RadiusM - g.OriginM) / chunkM);
            int r0 = (int)Math.Floor((q.Z - q.RadiusM - g.OriginM) / chunkM), r1 = (int)Math.Floor((q.Z + q.RadiusM - g.OriginM) / chunkM);
            var emitted = new List<(double X, double Z)>();
            for (int cz = r0; cz <= r1; cz++)
            {
                for (int cx = c0; cx <= c1; cx++)
                {
                    ChunkData c = WorldGenerator.BakeChunk(_plan, cx, cz);
                    int pps = c.CellsPerChunk + 1;
                    foreach (PropInstance i in c.Instances.Where(i => (i.Flags & 15) >= ScatterClasses.Count))
                    {
                        double x = c.OriginX + i.X, z = c.OriginZ + i.Z;
                        if ((x - q.X) * (x - q.X) + (z - q.Z) * (z - q.Z) > q.RadiusM * q.RadiusM)
                        {
                            continue; // another POI's item
                        }

                        emitted.Add((x, z));
                        Assert.That(i.Y, Is.EqualTo((float)q.PadHeightM), "pad height");
                        // The pad is flat: every post of the cell under the item stores the pad height.
                        int ci = Math.Min((int)(i.X / c.SpacingM), c.CellsPerChunk - 1), cj = Math.Min((int)(i.Z / c.SpacingM), c.CellsPerChunk - 1);
                        foreach (int k in new[] { cj * pps + ci, cj * pps + ci + 1, (cj + 1) * pps + ci, (cj + 1) * pps + ci + 1 })
                        {
                            Assert.That(c.Heights[k], Is.EqualTo(i.Y).Within(1e-3), $"item off the flat pad: POI {q.Id} {q.Type}, class {i.Flags}");
                        }
                    }
                }
            }

            Assert.That(emitted.Count, Is.EqualTo(items.Length), $"POI {q.Id}: every item emitted exactly once");
        }
    }

    [Test]
    public void Layout_IsAPureFunctionOfThePlan()
    {
        WorldPlan fresh = WorldGenerator.Plan(1, World16);
        foreach (Poi q in _plan.Pois)
        {
            Assert.That(Dressing.Layout(fresh, fresh.Pois.First(p => p.Id == q.Id)), Is.EqualTo(Dressing.Layout(_plan, q)));
        }
    }
}
