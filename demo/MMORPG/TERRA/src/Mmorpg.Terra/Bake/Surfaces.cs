using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Params;

namespace Mmorpg.Terra.Bake;

/// <summary>
/// Surface ids written per cell (README §4.2): the biome (M2), later refined by zones (M4). Ids are part of the bundle
/// contract: append, never renumber. The slope-driven rock look is per TRIANGLE in the renderer, not a surface id, so
/// facets — not grid cells — carry the rock/grass boundary.
/// </summary>
public static class Surfaces
{
    public const byte None = 0, Seabed = 1, Beach = 2, Grassland = 3, Steppe = 4, Alpine = 5, Snow = 6, TemperateForest = 7,
        BorealForest = 8, Swamp = 9, Savanna = 10, Desert = 11, Tundra = 12, RiverBed = 13, LakeBed = 14, Road = 15, TownGround = 16,
        Farmland = 17, SavannaWoodland = 18;

    /// <summary>Immutable (R5): a public static array could be mutated by any caller and would alias into every manifest.</summary>
    public static readonly System.Collections.Immutable.ImmutableArray<SurfaceInfo> Table =
    [
        new(None, "none", "#ff00ff"),
        new(Seabed, "seabed", "#b9a77a"),
        new(Beach, "beach", "#e3d59b"),
        new(Grassland, "grassland", "#86b35a"),
        new(Steppe, "steppe", "#a3a865"),
        new(Alpine, "alpine", "#8c8378"),
        new(Snow, "snow", "#f2f4f6"),
        new(TemperateForest, "temperate_forest", "#5f9445"),
        new(BorealForest, "boreal_forest", "#4f7a4a"),
        new(Swamp, "swamp", "#6b7f48"),
        new(Savanna, "savanna", "#c2b562"),
        new(Desert, "desert", "#dcc48a"),
        new(Tundra, "tundra", "#9da58c"),
        new(RiverBed, "riverbed", "#8f8a6e"),
        new(LakeBed, "lakebed", "#8a8a70"),
        new(Road, "road", "#a8916a"),
        new(TownGround, "town_ground", "#9c8f6c"),
        new(Farmland, "farmland", "#b3a65e"),
        new(SavannaWoodland, "savanna_woodland", "#8f9150"),
    ];

    /// <summary>
    /// Whittaker-style lookup (README §3.1, layer 3): temperature (°C) × moisture (0..1), overridden by height (beach,
    /// alpine) and by the swamp height limit. A table in code for the prototype; CODEX later.
    /// </summary>
    public static byte Biome(double tempC, double moisture, double heightM, double seaDistanceM, BiomeParams b)
    {
        if (heightM < 0)
        {
            return Seabed;
        }

        if (heightM < b.BeachHeightM && seaDistanceM < b.BeachWidthM)
        {
            return Beach;
        }

        if (tempC <= -3)
        {
            return Snow;
        }

        if (heightM > b.AlpineHeightM && tempC < 6)
        {
            return Alpine;
        }

        if (tempC < 3)
        {
            return Tundra;
        }

        if (tempC < 10)
        {
            return moisture < 0.3 ? Steppe : BorealForest;
        }

        if (tempC < 18)
        {
            if (moisture < 0.25)
            {
                return Grassland;
            }

            return moisture > 0.72 && heightM < b.SwampMaxHeightM ? Swamp : TemperateForest;
        }

        if (moisture < 0.2)
        {
            return Desert;
        }

        if (moisture < 0.45)
        {
            return Savanna;
        }

        return moisture > 0.75 && heightM < b.SwampMaxHeightM ? Swamp : TemperateForest;
    }
}
