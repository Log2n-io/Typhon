using Mmorpg.Terra;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;

namespace Mmorpg.Dyntr.Tests;

/// <summary>Worlds shared by every fixture (a plan is immutable; its caches are concurrent): built once per test run.</summary>
internal static class TestWorlds
{
    private static readonly Lazy<WorldPlan> P8 = new(() => WorldGenerator.Plan(2, new WorldParams { SizeM = 8192, SpacingM = 4, CellsPerChunk = 64 }));

    /// <summary>8 km seed 2: 25 lakes, 3 rivers, 2 towns, a road — the smallest world with all of them (2 km has no POI, 4 km no town).</summary>
    public static WorldPlan Plan8 => P8.Value;
}
