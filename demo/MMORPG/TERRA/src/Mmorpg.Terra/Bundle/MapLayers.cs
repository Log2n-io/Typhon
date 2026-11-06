using Mmorpg.Terra.Plan;

namespace Mmorpg.Terra.Bundle;

/// <summary>The coarse rasters a bundle publishes under <c>map/&lt;name&gt;.bin</c> (README §4) for the 2D map overlays.</summary>
public static class MapLayers
{
    public static readonly System.Collections.Immutable.ImmutableArray<string> Names = ["elevation", "temperature", "moisture", "biome", "water", "flow"];

    public static CoarseGrid Get(WorldPlan plan, string name)
    {
        switch (name)
        {
            case "elevation": return plan.Water.Height;
            case "temperature": return plan.Climate.Temperature;
            case "moisture": return plan.Climate.Moisture;
            case "biome": return plan.BiomeMap;
            case "water":
            case "flow":
            {
                CoarseGrid h = plan.Water.Height;
                var g = new CoarseGrid(h.Posts, h.CellM, h.OriginM);
                for (int k = 0; k < g.Values.Length; k++)
                {
                    g.Values[k] = name == "water" ? plan.Water.Kind[k] : Math.Log10(1 + plan.Water.FlowKm2[k]);
                }

                return g;
            }

            default: return null;
        }
    }
}
