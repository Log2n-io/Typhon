using Mmorpg.Terra.Bake;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using NUnit.Framework;

namespace Mmorpg.Terra.Tests;

/// <summary>M3 acceptance checks over all 10 seeds: T2.</summary>
[Category("Slow")]
public sealed class PoiRoadTests() : PoiRoadChecks(10);

/// <summary>The same checks on 1 seed: T1.</summary>
[Category("Slow")] // R7 (2026-11-08): plans a 16 km world in OneTimeSetUp (~1 s of fixture time); 8 km holds too few towns
public sealed class PoiRoadSmokeTests() : PoiRoadChecks(1);

/// <summary>M3 acceptance checks (README §7): POI spacing, road connectivity, grades, water, road beds across seams.</summary>
public abstract class PoiRoadChecks(int seedCount)
{
    private static readonly WorldParams World16 = new() { SizeM = 16384, SpacingM = 4, CellsPerChunk = 64 }; // 8 km holds only ~2 towns
    private Dictionary<ulong, WorldPlan> _plans;

    [OneTimeSetUp]
    public void BuildPlans()
    {
        var plans = new WorldPlan[seedCount];
        Parallel.For(0, seedCount, k => plans[k] = WorldGenerator.Plan((ulong)(k + 1), World16));
        _plans = Enumerable.Range(0, seedCount).ToDictionary(k => (ulong)(k + 1), k => plans[k]);
    }

    private IEnumerable<WorldPlan> Plans() => _plans.Values;

    [Test]
    public void Pois_RespectEverySpacingRule_AndStandOnLand()
    {
        int total = 0;
        foreach (WorldPlan plan in Plans())
        {
            PoiParams pp = plan.Params.Poi;
            IReadOnlyList<Poi> pois = plan.Pois;
            total += pois.Count;
            for (int a = 0; a < pois.Count; a++)
            {
                Poi p = pois[a];
                Assert.That(plan.Water.Height.SampleLinear(p.X, p.Z), Is.GreaterThan(0), $"seed {plan.Seed}: POI {p.Id} under water");
                for (int b = a + 1; b < pois.Count; b++)
                {
                    Poi q = pois[b];
                    double d = Math.Sqrt((p.X - q.X) * (p.X - q.X) + (p.Z - q.Z) * (p.Z - q.Z));
                    double need = p.Type == q.Type
                        ? Rules(pp, p.Type).MinSpacingM
                        : Math.Max(pp.CrossTypeSpacingM, (p.RadiusM + q.RadiusM) * (1 + pp.PadBlend) + 20);
                    Assert.That(d, Is.GreaterThanOrEqualTo(need - 1e-6), $"seed {plan.Seed}: {p.Type} {p.Id} and {q.Type} {q.Id} at {d:F0} m");
                }

                if (p.Type == PoiType.Lair)
                {
                    foreach (Poi t in pois.Where(t => t.Type == PoiType.Town))
                    {
                        Assert.That(Math.Sqrt((p.X - t.X) * (p.X - t.X) + (p.Z - t.Z) * (p.Z - t.Z)), Is.GreaterThanOrEqualTo(pp.LairFromTownM - 1e-6));
                    }
                }
            }

            Assert.That(pois.Count(q => q.Type == PoiType.Town), Is.GreaterThanOrEqualTo(2), $"seed {plan.Seed}: towns");
        }

        TestContext.Out.WriteLine($"POIs over {seedCount} seeds: {total}");
    }

    [Test]
    public void TownRoadGraph_IsConnected_WhereTheLandIs()
    {
        int roads = 0, failed = 0;
        foreach (WorldPlan plan in Plans())
        {
            Poi[] towns = [.. plan.Pois.Where(q => q.Type == PoiType.Town)];
            var parent = towns.ToDictionary(t => t.Id, t => t.Id);
            int Find(int v) => parent[v] == v ? v : parent[v] = Find(parent[v]);
            foreach (Road r in plan.Roads.Roads.Where(r => !r.Spur))
            {
                parent[Find(r.From)] = Find(r.To);
            }

            roads += plan.Roads.Roads.Length;
            failed += plan.Roads.Failed.Length;
            // Towns the graph could not link are only acceptable when A* found no passable path (another land mass, or
            // ground steeper than max grade everywhere between); such failures are listed, never silent.
            int components = towns.Select(t => Find(t.Id)).Distinct().Count();
            Assert.That(components, Is.EqualTo(1), $"seed {plan.Seed}: town road graph has {components} components");
        }

        TestContext.Out.WriteLine($"roads over {seedCount} seeds: {roads}, failed links: {failed}");
        Assert.That(failed, Is.Zero, "towns are placed in the road-reachable region, so every link should route");
    }

    [Test]
    public void Roads_NeverExceedMaxGrade_AndNeverRunOnStandingWaterExceptBridges()
    {
        long segments = 0, bridgePoints = 0;
        foreach (WorldPlan plan in Plans())
        {
            double max = plan.Params.Road.MaxGrade;
            CoarseGrid cg = plan.Water.Height;
            foreach (Road r in plan.Roads.Roads)
            {
                for (int k = 0; k + 1 < r.X.Length; k++)
                {
                    double len = Math.Sqrt((r.X[k + 1] - r.X[k]) * (r.X[k + 1] - r.X[k]) + (r.Z[k + 1] - r.Z[k]) * (r.Z[k + 1] - r.Z[k]));
                    if (len < 0.5)
                    {
                        continue;
                    }

                    segments++;
                    Assert.That(Math.Abs(r.H[k + 1] - r.H[k]) / len, Is.LessThanOrEqualTo(max * (1 + 1e-9)), $"seed {plan.Seed}: grade at road point {k}");
                }

                for (int k = 0; k < r.X.Length; k++)
                {
                    int ci = Math.Clamp((int)Math.Round((r.X[k] - cg.OriginM) / cg.CellM), 0, cg.Posts - 1);
                    int cj = Math.Clamp((int)Math.Round((r.Z[k] - cg.OriginM) / cg.CellM), 0, cg.Posts - 1);
                    byte kind = plan.Water.Kind[cj * cg.Posts + ci];
                    if (r.Bridge[k])
                    {
                        bridgePoints++;
                    }
                    else
                    {
                        Assert.That(kind, Is.Not.AnyOf(WaterStage.Sea, WaterStage.LakeCell), $"seed {plan.Seed}: road point on water");
                    }
                }
            }
        }

        TestContext.Out.WriteLine($"road segments checked: {segments}, bridge points: {bridgePoints}");
        Assert.That(segments, Is.GreaterThan(0));
    }

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void RoadBeds_AreSeamIdentical_AndCrossChunkBorders()
    {
        WorldPlan plan = Plans().First();
        int full = plan.Grid.ChunksPerSide, n = plan.Grid.CellsPerChunk, pps = n + 1;
        // T1: a window of chunks centred on the middle of the first road (so it crosses a road); T2: the whole world.
        int side = seedCount >= 10 ? full : Math.Min(full, 8);
        Road first = plan.Roads.Roads[0];
        int mid = first.X.Length / 2;
        int ccx = (int)((first.X[mid] - plan.Grid.OriginM) / plan.Grid.ChunkSizeM), ccz = (int)((first.Z[mid] - plan.Grid.OriginM) / plan.Grid.ChunkSizeM);
        int offX = side == full ? 0 : Math.Clamp(ccx - side / 2, 0, full - side), offZ = side == full ? 0 : Math.Clamp(ccz - side / 2, 0, full - side);
        var chunks = new ChunkData[side, side];
        Parallel.For(0, side * side, k => chunks[k % side, k / side] = WorldGenerator.BakeChunk(plan, offX + k % side, offZ + k / side));
        long roadEdgeCells = 0;
        for (int cz = 0; cz < side; cz++)
        {
            for (int cx = 0; cx + 1 < side; cx++)
            {
                ChunkData a = chunks[cx, cz], b = chunks[cx + 1, cz];
                for (int j = 0; j < pps; j++)
                {
                    Assert.That(BitConverter.SingleToInt32Bits(a.Heights[j * pps + n]), Is.EqualTo(BitConverter.SingleToInt32Bits(b.Heights[j * pps])));
                }

                for (int j = 0; j < n; j++)
                {
                    if (OnRoad(plan, a, n, j * pps + n))
                    {
                        roadEdgeCells++;
                    }
                }
            }
        }

        for (int cz = 0; cz + 1 < side; cz++)
        {
            for (int cx = 0; cx < side; cx++)
            {
                ChunkData a = chunks[cx, cz], b = chunks[cx, cz + 1];
                for (int i = 0; i < n; i++)
                {
                    if (OnRoad(plan, a, n, n * pps + i))
                    {
                        roadEdgeCells++;
                    }
                }
            }
        }

        TestContext.Out.WriteLine($"road posts on chunk edges: {roadEdgeCells}");
        Assert.That(roadEdgeCells, Is.GreaterThan(0), "the check must cross some road to mean anything");
    }

    [Test]
    public void TownPads_AreFlat()
    {
        foreach (WorldPlan plan in Plans().Take(2))
        {
            foreach (Poi t in plan.Pois.Where(q => q.Type == PoiType.Town).Take(3))
            {
                // Posts well inside the pad, away from rivers: exactly the pad height (rounded once).
                double r = t.RadiusM * 0.5, q = r * 0.70710678118654752;
                foreach ((double ox, double oz) in new[] { (r, 0.0), (-r, 0.0), (0.0, r), (0.0, -r), (q, q), (-q, q), (q, -q), (-q, -q) })
                {
                    double x = t.X + ox, z = t.Z + oz;
                    int gx = (int)Math.Round((x - plan.Grid.OriginM) / plan.Grid.SpacingM), gz = (int)Math.Round((z - plan.Grid.OriginM) / plan.Grid.SpacingM);
                    ChunkBaker.PostSample s = ChunkBaker.SamplePost(plan, gx, gz);
                    // A river through a town legitimately cuts its channel and banks into the pad: skip those posts.
                    double probe = t.PadHeightM, wl = double.NegativeInfinity;
                    plan.Water.Index.Carve(plan.Grid.PostCoord(gx), plan.Grid.PostCoord(gz), plan.Params.Water.BankWidthM, ref probe, ref wl);
                    bool riverTouched = probe != t.PadHeightM;
                    if (!s.InWater && !riverTouched)
                    {
                        Assert.That(s.Ground, Is.EqualTo((float)t.PadHeightM).Within(1e-3), $"seed {plan.Seed}: town {t.Id} pad");
                    }
                }
            }
        }
    }

    /// <summary>Is post k of chunk c on a road bed (within half the width of a non-bridge road segment)?</summary>
    private static bool OnRoad(WorldPlan plan, ChunkData c, int n, int k)
    {
        int pps = n + 1;
        double x = c.OriginX + (k % pps) * c.SpacingM, z = c.OriginZ + (k / pps) * c.SpacingM;
        return plan.Roads.Index.Nearest(x, z, out int line, out int seg, out _, out double d) && d < plan.Params.Road.WidthM / 2
            && !(plan.Roads.Roads[line].Bridge[seg] || plan.Roads.Roads[line].Bridge[seg + 1]);
    }

    private static PoiTypeParams Rules(PoiParams pp, PoiType t) => t switch
    {
        PoiType.Town => pp.Town,
        PoiType.Fortress => pp.Fortress,
        PoiType.Lair => pp.Lair,
        _ => pp.Ruin,
    };

    [Test]
    public void DiagonalStep_AcrossADiagonalRiver_IsACrossing()
    {
        // A river traced along the diagonal: cells (i, i). The step (1, 0) → (0, 1) enters no river cell, yet crosses the
        // line between (0, 0) and (1, 1): the endpoint-only test missed exactly this (seed 1: 0 bridge flags).
        byte Kind(int i, int j) => i == j ? WaterStage.RiverCell : WaterStage.Land;
        Assert.That(Kind(1, 0) == WaterStage.RiverCell || Kind(0, 1) == WaterStage.RiverCell, Is.False, "neither endpoint is river");
        Assert.That(RoadStage.CrossesRiver(Kind, 1, 0, 0, 1), Is.True, "diagonal step over the river corner");
        Assert.That(RoadStage.CrossesRiver(Kind, 2, 0, 3, 1), Is.False, "a diagonal step beside the river, not across it");
        Assert.That(RoadStage.CrossesRiver(Kind, 1, 0, 1, 1), Is.True, "an orthogonal step into a river cell");
        Assert.That(RoadStage.CrossesRiver(Kind, 2, 0, 3, 0), Is.False, "an orthogonal step on land");
    }

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void EveryWetRoadPoint_LiesOnABridgeFlaggedSegment()
    {
        WorldPlan plan = WorldGenerator.Plan(1, new WorldParams { SizeM = 16384, SpacingM = 4, CellsPerChunk = 64 });
        int wet = 0, flagged = 0;
        foreach (Road r in plan.Roads.Roads)
        {
            for (int k = 0; k + 1 < r.X.Length; k++)
            {
                double dx = r.X[k + 1] - r.X[k], dz = r.Z[k + 1] - r.Z[k], len = Math.Sqrt(dx * dx + dz * dz);
                for (double t = 0; t < len; t += 1)
                {
                    if (!Mmorpg.Terra.Bake.Dressing.RoadPointWet(plan, r.X[k] + dx * t / len, r.Z[k] + dz * t / len))
                    {
                        continue;
                    }

                    wet++;
                    // The bed keeps the river channel only on flagged points: a wet stretch must touch one (±2 points: Chaikin
                    // spreads flags, and the fine river is wider than its coarse cells).
                    bool near = false;
                    for (int q = Math.Max(0, k - 2); q <= Math.Min(r.X.Length - 1, k + 3); q++)
                    {
                        near |= r.Bridge[q];
                    }

                    flagged += near ? 1 : 0;
                }
            }
        }

        TestContext.Out.WriteLine($"wet road metres: {wet}, on a bridge-flagged stretch: {flagged}");
        Assert.That(wet, Is.GreaterThan(0), "seed 1 has river crossings");
        Assert.That(flagged, Is.EqualTo(wet), "every wet road metre is on a flagged stretch");
    }
}
