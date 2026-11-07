using System.Diagnostics;
using Mmorpg.Terra.Bake;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using Mmorpg.Terra.Props;

namespace Mmorpg.Terra;

/// <summary>Entry point: <see cref="Plan"/> runs the global passes, <see cref="BakeChunk"/> the per-chunk fine pass.</summary>
public static class WorldGenerator
{
    public static WorldPlan Plan(ulong seed, WorldParams p, IPropSource props = null)
    {
        props ??= PlaceholderPropSource.Instance;
        var grid = new WorldGrid(p);
        var timings = new List<(string, double)>();

        // Stages 1–7 (README §3.1) in order, each timed and toggleable through its own params.
        long t0 = Stopwatch.GetTimestamp();
        ContinentResult continent = ContinentStage.Run(seed, p, grid);
        timings.Add(("continent", Stopwatch.GetElapsedTime(t0).TotalMilliseconds));

        t0 = Stopwatch.GetTimestamp();
        ClimateResult climate = ClimateStage.Run(seed, p, continent.Height);
        timings.Add(("climate", Stopwatch.GetElapsedTime(t0).TotalMilliseconds));

        t0 = Stopwatch.GetTimestamp();
        WaterResult water = WaterStage.Run(p, continent.Height, climate);
        timings.Add(("water", Stopwatch.GetElapsedTime(t0).TotalMilliseconds));

        t0 = Stopwatch.GetTimestamp();
        CoarseGrid biomes = BiomeStage.Map(p, water, climate);
        timings.Add(("biomes", Stopwatch.GetElapsedTime(t0).TotalMilliseconds));

        t0 = Stopwatch.GetTimestamp();
        List<Poi> pois = PoiStage.PlaceTownsLairsRuins(seed, p, water, climate, biomes);
        timings.Add(("pois", Stopwatch.GetElapsedTime(t0).TotalMilliseconds));

        t0 = Stopwatch.GetTimestamp();
        RoadResult roads = RoadStage.Run(seed, p, grid, water, pois);
        PoiStage.PlaceFortresses(seed, p, water, pois, roads.Roads.Length > 0 ? roads.Index : null);
        roads = RoadStage.AddSpurs(p, grid, water, pois, roads);
        timings.Add(("roads", Stopwatch.GetElapsedTime(t0).TotalMilliseconds));

        t0 = Stopwatch.GetTimestamp();
        var table = new PropTable(props, [.. p.Scatter.ByClass().Select(c => c.Params.MaxModels)]);
        timings.Add(("props", Stopwatch.GetElapsedTime(t0).TotalMilliseconds));

        return new WorldPlan(seed, p, grid, WorldPlan.ComputeBundleId(seed, p, props.Identity), continent, climate, water, biomes, pois, roads, timings,
            table);
    }

    /// <summary>The bundle id a plan of these inputs gets, without running the plan.</summary>
    public static string BundleId(ulong seed, WorldParams p, IPropSource props = null)
        => WorldPlan.ComputeBundleId(seed, p, (props ?? PlaceholderPropSource.Instance).Identity);

    public static ChunkData BakeChunk(WorldPlan plan, int cx, int cz) => ChunkBaker.Bake(plan, cx, cz);

    /// <summary>
    /// A chunk with <paramref name="overlay"/> folded in (ask A; null bakes today's bytes). Convenience for one chunk: it builds
    /// a <see cref="WorldPlan.WithOverlay"/> view per call, so bake many chunks of one overlay from one view instead.
    /// </summary>
    public static ChunkData BakeChunk(WorldPlan plan, int cx, int cz, ITerrainOverlay overlay) => ChunkBaker.Bake(plan.WithOverlay(overlay), cx, cz);

    /// <summary>
    /// The chunks whose bytes an overlay change inside the world rectangle [minX, maxX] × [minZ, maxZ] can alter: the rectangle
    /// grown by <see cref="WorldPlan.OverlayReachM"/>, plus every chunk of a POI whose dressing reads posts in it (a town's
    /// layout checks its pad posts, so a stamp anywhere on the pad can re-lay the whole town). Sorted (cz, then cx).
    /// </summary>
    public static IReadOnlyList<(int Cx, int Cz)> OverlayDirtyChunks(WorldPlan plan, double minX, double minZ, double maxX, double maxZ)
    {
        ArgumentNullException.ThrowIfNull(plan);
        WorldGrid g = plan.Grid;
        var dirty = new SortedSet<(int Cz, int Cx)>();
        void AddRect(double x0, double z0, double x1, double z1)
        {
            int last = g.ChunksPerSide - 1;
            int Chunk(double v) => (int)Math.Floor((v - g.OriginM) / g.ChunkSizeM);
            int cx0 = Math.Max(0, Chunk(x0)), cx1 = Math.Min(last, Chunk(x1));
            int cz0 = Math.Max(0, Chunk(z0)), cz1 = Math.Min(last, Chunk(z1));
            for (int cz = cz0; cz <= cz1; cz++)
            {
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    dirty.Add((cz, cx));
                }
            }
        }

        double r = plan.OverlayReachM;
        AddRect(minX - r, minZ - r, maxX + r, maxZ + r);
        double dressReach = plan.Props.DressingFootprintM * Dressing.MaxScale;
        foreach (Poi q in plan.Pois)
        {
            // Posts a layout reads: under items (inside the radius) out to footprint + one spacing + the bank setback.
            double read = q.RadiusM + dressReach + g.SpacingM + Dressing.BankSetback;
            double nx = Math.Clamp(q.X, minX, maxX), nz = Math.Clamp(q.Z, minZ, maxZ);
            if ((nx - q.X) * (nx - q.X) + (nz - q.Z) * (nz - q.Z) <= read * read)
            {
                double d = q.RadiusM + dressReach + plan.ContactMarginM;
                AddRect(q.X - d, q.Z - d, q.X + d, q.Z + d);
            }
        }

        return [.. dirty.Select(c => (c.Cx, c.Cz))];
    }
}
