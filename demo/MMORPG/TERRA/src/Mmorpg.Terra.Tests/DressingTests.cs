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
[Category("Slow")]
public sealed class DressingTests() : DressingChecks(16384);

/// <summary>The same checks on an 8 km plan (seed 1: 2 towns and a road): T1 since R7 (2026-11-08). Checks that need
/// 16 km features carry their own Slow category.</summary>
public sealed class DressingSmokeTests() : DressingChecks(8192);

public abstract class DressingChecks(int sizeM)
{
    private WorldParams World16 => new() { SizeM = sizeM, SpacingM = 4, CellsPerChunk = 64 }; // 16 km (Slow) or 8 km (smoke)
    private WorldPlan _plan;

    [OneTimeSetUp]
    public void Plan() => _plan = WorldGenerator.Plan(1, World16);

    [Test]

    [Category("Slow")] // needs a 16 km feature (R7 split)
    public void EveryPoi_IsDressed_TownsWithManyBuildings()
    {
        Assume.That(sizeM, Is.EqualTo(16384), "a 16 km feature: the 8 km smoke plan does not hold it");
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
                    string size = Dressing.Full(_plan, q).SizeClass;
                    int floor = size switch { "hamlet" => 8, "village" => 18, _ => 25 };
                    Assert.That(buildings, Is.GreaterThanOrEqualTo(floor), $"{size} {q.Id}");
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

                // Every post under the footprint disc (+ one spacing) is at the pad height; none within a further 4 m (the bank
                // setback) is wet, as OnDryPad requires.
                foreach ((int i, int j) in PostsUnder(it.X, it.Z, it.Fp + 4))
                {
                    ChunkBaker.PostSample ps = ChunkBaker.SamplePost(_plan, i, j);
                    Assert.That(ps.InWater, Is.False, $"{it.Role} of POI {q.Id} within the bank setback");
                }

                foreach ((int i, int j) in PostsUnder(it.X, it.Z, it.Fp))
                {
                    Assert.That(ChunkBaker.SamplePost(_plan, i, j).Ground, Is.EqualTo((float)q.PadHeightM).Within(1e-3), $"{it.Role} of POI {q.Id} off the flat pad");
                }

                // Clear of the town's side lanes (the main streets are roads, checked above).
                foreach (Dressing.Street st in Dressing.Full(_plan, q).Streets.Where(x => !x.Main))
                {
                    Assert.That(st.Distance(it.X, it.Z), Is.GreaterThanOrEqualTo(st.Half + Dressing.RoadGap + it.Fp - 1e-9), $"{it.Role} of POI {q.Id} on a lane");
                }

                for (int b = a + 1; b < items.Length; b++)
                {
                    Dressing.Item o = items[b];
                    if (it.Role is "fence" or "fence_post" or "gate" && o.Role is "fence" or "fence_post" or "gate")
                    {
                        continue; // a fence line: panels touch by design (a disc over-states a 4 m × 0.5 m panel)
                    }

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
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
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
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void Layout_IsAPureFunctionOfThePlan()
    {
        WorldPlan fresh = WorldGenerator.Plan(1, World16);
        foreach (Poi q in _plan.Pois)
        {
            Assert.That(Dressing.Layout(fresh, fresh.Pois.First(p => p.Id == q.Id)), Is.EqualTo(Dressing.Layout(_plan, q)));
        }
    }

    [Test]
    public void EveryDressingItem_HasAPlausibleRenderedHeight()
    {
        double[] heights = [.. _plan.AssetInfo().Select(a => a.HeightM)];
        int checkedN = 0;
        foreach (Poi q in _plan.Pois)
        {
            foreach (Dressing.Item it in Dressing.Layout(_plan, q))
            {
                (double min, double max) = DressingRoles.HeightRange(it.Role);
                double h = heights[it.Asset] * it.Scale; // asset height × instance scale = what is drawn
                Assert.That(h, Is.InRange(min - 1e-9, max * Dressing.MaxScale + 1e-9), $"{it.Role} drawn {h:F2} m tall");
                if (!it.IsBuilding && it.Role is "street" or "lantern" or "bench" or "camp")
                {
                    Assert.That(h, Is.InRange(min - 1e-9, max + 1e-9), $"{it.Role} drawn {h:F2} m tall");
                    checkedN++;
                }
            }
        }

        Assert.That(checkedN, Is.GreaterThan(50), "town clutter exists for the check to bite");
    }

    [Test]
    public void Towns_ComeInSizeClasses_WithSignpostsAndGardens()
    {
        var classes = _plan.Pois.Where(p => p.Type == PoiType.Town).Select(q => Dressing.Full(_plan, q)).ToArray();
        TestContext.Out.WriteLine(string.Join(", ", classes.Select(l => $"{l.SizeClass}: {l.Items.Count(i => i.IsBuilding)} buildings")));
        Assert.That(classes.Select(l => l.SizeClass).Distinct().Count(), Is.GreaterThanOrEqualTo(2), "more than one size class");
        Assert.That(classes.Sum(l => l.Items.Count(i => i.Role == "signpost")), Is.GreaterThan(0), "signposts at the street entries");
        Assert.That(classes.Sum(l => l.Items.Count(i => i.Role == "fence")), Is.GreaterThan(10), "fenced gardens");
        Assert.That(classes.Sum(l => l.Items.Count(i => i.Role == "gate")), Is.GreaterThan(0), "garden gates");
    }

    [Test]
    public void EveryLane_EndsAtALot()
    {
        int lanes = 0;
        foreach (Poi q in _plan.Pois.Where(p => p.Type == PoiType.Town))
        {
            Dressing.PoiLayout l = Dressing.Full(_plan, q);
            foreach (Dressing.Street st in l.Streets.Where(s => !s.Main))
            {
                lanes++;
                (double ex, double ez, _, _) = st.At(st.Length);
                bool lot = l.Items.Any(b => b.IsBuilding && Math.Sqrt((b.X - ex) * (b.X - ex) + (b.Z - ez) * (b.Z - ez)) <= b.Fp + st.Half + 8);
                Assert.That(lot, Is.True, $"a lane of town {q.Id} ends at ({ex:F0}, {ez:F0}) with no lot near its end");
            }
        }

        Assert.That(lanes, Is.GreaterThan(5));
    }

    [Test]
    public void TownLots_FaceAStreet_OrThePlaza()
    {
        int lots = 0, civic = 0;
        foreach (Poi q in _plan.Pois.Where(p => p.Type == PoiType.Town))
        {
            Dressing.PoiLayout l = Dressing.Full(_plan, q);
            Assert.That(l.Streets.Count(s => s.Main), Is.GreaterThan(0), $"town {q.Id}: roads enter it");
            Assert.That(l.Streets.Count(s => !s.Main), Is.GreaterThan(0), $"town {q.Id}: side lanes");
            foreach (Dressing.Item b in l.Items.Where(i => i.IsBuilding && i.Role is not ("building:well" or "building:tower")))
            {
                // The door side (+Z after the yaw) points at a street, 0.5 m past the setback, or at the plaza (civic ring).
                (double fs, double fc) = Mmorpg.Terra.Core.DetMath.SinCos(b.Yaw);
                double fx = b.X + fs * (b.Fp + 2), fz = b.Z + fc * (b.Fp + 2);
                bool street = l.Streets.Any(st => st.Distance(fx, fz) <= st.Half + 1.0);
                bool plaza = Math.Sqrt((fx - q.X) * (fx - q.X) + (fz - q.Z) * (fz - q.Z)) < Math.Sqrt((b.X - q.X) * (b.X - q.X) + (b.Z - q.Z) * (b.Z - q.Z))
                    && Math.Sqrt((b.X - q.X) * (b.X - q.X) + (b.Z - q.Z) * (b.Z - q.Z)) < 0.14 * q.RadiusM + 9 + b.Fp + 3;
                Assert.That(street || plaza, Is.True, $"{b.Role} at ({b.X:F1}, {b.Z:F1}) of town {q.Id} faces neither a street nor the plaza");
                lots += street ? 1 : 0;
                civic += street ? 0 : 1;
            }
        }

        TestContext.Out.WriteLine($"town buildings fronting a street: {lots}, the plaza: {civic}");
        Assert.That(lots, Is.GreaterThan(civic * 3), "most buildings front a street");
    }

    [Test]
    public void TownPads_AreDirtOnStreetsAndPlaza_GrassBetween()
    {
        foreach (Poi q in _plan.Pois.Where(p => p.Type == PoiType.Town))
        {
            Assert.That(Dressing.IsDirt(_plan, q, q.X + 1, q.Z + 1), Is.True, $"town {q.Id}: the plaza is dirt");
            Dressing.PoiLayout l = Dressing.Full(_plan, q);
            int dirt = l.Dirt.Count(d => d), inside = 0;
            WorldGrid g = _plan.Grid;
            for (int j = 0; j < l.DirtSide; j++)
            {
                for (int i = 0; i < l.DirtSide; i++)
                {
                    double x = g.PostCoord(l.DirtI0 + i) + g.SpacingM / 2, z = g.PostCoord(l.DirtJ0 + j) + g.SpacingM / 2;
                    inside += (x - q.X) * (x - q.X) + (z - q.Z) * (z - q.Z) < q.RadiusM * q.RadiusM ? 1 : 0;
                }
            }

            TestContext.Out.WriteLine($"town {q.Id}: {dirt} dirt of {inside} pad cells");
            Assert.That(dirt, Is.GreaterThan(inside / 25), $"town {q.Id}: streets, plaza and yards are dirt (a hamlet builds on ~30 % of its pad)");
            Assert.That(dirt, Is.LessThan(inside * 4 / 5), $"town {q.Id}: grass between lots, not a bare pad");
        }
    }

    [Test]
    [Category("Slow")] // needs a 16 km feature (R7 split)
    public void EveryRoadRiverCrossing_HasBridgesSpanningIt()
    {
        Assume.That(sizeM, Is.EqualTo(16384), "a 16 km feature: the 8 km smoke plan does not hold it");
        (Dressing.Item Item, double Y)[] bridges = Dressing.Bridges(_plan);
        int wet = 0;
        foreach (Road road in _plan.Roads.Roads)
        {
            // Every metre of every road: a point on water must lie under a piece (within half a span along it, the deck
            // half width + margin across).
            for (int k = 0; k + 1 < road.X.Length; k++)
            {
                double dx = road.X[k + 1] - road.X[k], dz = road.Z[k + 1] - road.Z[k], len = Math.Sqrt(dx * dx + dz * dz);
                for (double t = 0; t < len; t += 1)
                {
                    double x = road.X[k] + dx * t / len, z = road.Z[k] + dz * t / len;
                    if (!Dressing.RoadPointWet(_plan, x, z))
                    {
                        continue;
                    }

                    wet++;
                    bool covered = bridges.Any(b =>
                    {
                        (double s, double c) = Mmorpg.Terra.Core.DetMath.SinCos(b.Item.Yaw); // span direction (sin, cos)
                        double ex = x - b.Item.X, ez = z - b.Item.Z;
                        return Math.Abs(ex * s + ez * c) <= Dressing.BridgeSpanM / 2 + 1.5 && Math.Abs(ex * c - ez * s) <= 4;
                    });
                    Assert.That(covered, Is.True, $"road point ({x:F1}, {z:F1}) on water has no bridge over it");
                }
            }
        }

        TestContext.Out.WriteLine($"wet road metres: {wet}, bridge pieces: {bridges.Length}");
        Assert.That(wet, Is.GreaterThan(0), "the 16 km world has river crossings: the check must bite");
    }
}
