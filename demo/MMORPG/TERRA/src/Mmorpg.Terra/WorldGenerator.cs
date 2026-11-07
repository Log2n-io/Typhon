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
}
