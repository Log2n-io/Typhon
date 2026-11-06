using Mmorpg.Terra.Bake;
using Mmorpg.Terra.Params;

namespace Mmorpg.Terra.Plan;

/// <summary>Layer 3 at coarse resolution (README §3.1), for the 2D map. The fine tier classifies each cell itself, dithered.</summary>
internal static class BiomeStage
{
    public static CoarseGrid Map(WorldParams p, WaterResult water, ClimateResult climate)
    {
        CoarseGrid h = water.Height;
        var map = new CoarseGrid(h.Posts, h.CellM, h.OriginM);
        for (int k = 0; k < map.Values.Length; k++)
        {
            map.Values[k] = water.Kind[k] switch
            {
                WaterStage.Sea => Surfaces.Seabed,
                WaterStage.LakeCell => Surfaces.LakeBed,
                WaterStage.RiverCell => Surfaces.RiverBed,
                _ => p.Biome.Enabled
                    ? Surfaces.Biome(climate.Temperature.Values[k], climate.Moisture.Values[k], h.Values[k], water.SeaDistance.Values[k], p.Biome)
                    : Surfaces.Grassland,
            };
        }

        return map;
    }
}
