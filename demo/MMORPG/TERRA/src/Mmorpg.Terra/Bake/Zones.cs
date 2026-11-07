using Mmorpg.Terra.Core;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;

namespace Mmorpg.Terra.Bake;

/// <summary>Layer 7 zones (README §3.1). Ids are bundle contract (world.json <c>zones[]</c>): append, never renumber.</summary>
public enum Zone : byte
{
    None = 0, // water beds, sea, beach, snow, town ground: no zone, no scatter
    Meadow = 1,
    Forest = 2,
    Farmland = 3,
    RockField = 4,
}

/// <summary>Everything the bake and the scatter need about one fine cell, from its four posts.</summary>
internal readonly record struct CellInfo(
    float H00,
    float H10,
    float H01,
    float H11,
    bool Flip,
    bool Wet,
    byte Biome,
    byte Surface,
    Zone Zone,
    float ForestMargin = -1)
{
    /// <summary>Water surface at the four posts (= ground when dry); filled by the bake and the halo path.</summary>
    public float W00 { get; init; } = H00;

    public float W10 { get; init; } = H10;

    public float W01 { get; init; } = H01;

    public float W11 { get; init; } = H11;

    /// <summary>The climate biome under a wet cell (its own surface is a bed); the biome itself when dry.</summary>
    public byte ClimateBiome { get; init; } = Biome;
}

internal static class Zones
{
    /// <summary>Catalogue biome key of a biome surface (ASSET tags <c>biome:</c>), or null where nothing grows.</summary>
    public static string CatalogueBiome(byte biome) => biome switch
    {
        Surfaces.Grassland or Surfaces.TemperateForest => "temperate",
        Surfaces.BorealForest or Surfaces.Tundra or Surfaces.Steppe => "boreal",
        Surfaces.Swamp => "swamp",
        Surfaces.Desert or Surfaces.Savanna => "arid",
        Surfaces.Alpine => "alpine",
        Surfaces.Beach => "shore", // catalogue 41: beach rocks, pebbles, driftwood
        _ => null,
    };

    /// <summary>
    /// The cell's final surface and zone. The biome surface comes first (beds, sea, town ground, Whittaker), then the zone
    /// rules in order: rock field (steep or alpine), farmland (flat ring around towns), forest (biome affinity + smooth noise),
    /// meadow. The zone picks the ground colour within the biome's family: dark under forest, open in meadows.
    /// </summary>
    public static CellInfo Classify(WorldPlan plan, double x, double z, float h00, float h10, float h01, float h11, bool wet)
    {
        bool flip = ChunkBaker.ChooseDiagonal(h00, h10, h01, h11);
        double mean = ((double)h00 + h10 + h01 + h11) * 0.25;
        byte biome = ChunkBaker.CellSurface(plan, plan.Params.Biome, x, z, mean, wet);
        ZoneParams zp = plan.Params.Zone;
        if (CatalogueBiome(biome) == null)
        {
            // Wet cells keep their bed surface and no zone; the climate biome underneath picks their water plants.
            byte climate = wet && mean >= 0 ? ChunkBaker.CellSurface(plan, plan.Params.Biome, x, z, mean, false) : biome;
            return new CellInfo(h00, h10, h01, h11, flip, wet, biome, biome, Zone.None) { ClimateBiome = climate };
        }

        if (!zp.Enabled)
        {
            return new CellInfo(h00, h10, h01, h11, flip, wet, biome, biome, Zone.Meadow);
        }

        double s = plan.Grid.SpacingM;
        double gx = ((double)h10 + h11 - h00 - h01) / (2 * s), gz = ((double)h01 + h11 - h00 - h10) / (2 * s);
        double slope = Math.Sqrt(gx * gx + gz * gz);
        if (slope > zp.RockSlope || biome == Surfaces.Alpine)
        {
            return new CellInfo(h00, h10, h01, h11, flip, wet, biome, biome, Zone.RockField);
        }

        if (biome is Surfaces.Grassland or Surfaces.Steppe or Surfaces.TemperateForest or Surfaces.Savanna && slope < zp.FarmMaxSlope
            && NearTownRing(plan, x, z, zp.FarmRadiusM))
        {
            return new CellInfo(h00, h10, h01, h11, flip, wet, biome, Surfaces.Farmland, Zone.Farmland);
        }

        double wl = zp.ForestWavelengthM;
        double f = ForestAffinity(biome) + zp.ForestNoiseAmplitude * Noise.Fbm(plan.Keys.Forest, x / wl, z / wl, 3);
        float margin = (float)(f - zp.ForestThreshold); // the scatter thins forest edges and seeds meadow edges from it
        return margin > 0
            ? new CellInfo(h00, h10, h01, h11, flip, wet, biome, ForestSurface(biome), Zone.Forest, margin)
            : new CellInfo(h00, h10, h01, h11, flip, wet, biome, OpenSurface(biome), Zone.Meadow, margin);
    }

    private static bool NearTownRing(WorldPlan plan, double x, double z, double farmRadiusM)
    {
        foreach (Poi q in plan.Pois)
        {
            if (q.Type != PoiType.Town)
            {
                continue;
            }

            // The pad's own grass takes the ring's ground too (mmo-main look notes, 2026-11-07: a green pad in a dry farm ring
            // read as a crop circle); the scatter keeps off pads anyway. The ring's outer edge wobbles ±25 % on a ~220 m noise,
            // so neither edge is a circle.
            double d2 = (x - q.X) * (x - q.X) + (z - q.Z) * (z - q.Z);
            double r = farmRadiusM * (1 + 0.25 * Noise.Fbm(plan.Keys.Forest ^ 0xFA51UL, x / 220, z / 220, 2));
            if (d2 < r * r)
            {
                return true;
            }
        }

        return false;
    }

    private static double ForestAffinity(byte biome) => biome switch
    {
        Surfaces.TemperateForest => 0.62,
        Surfaces.BorealForest => 0.66,
        Surfaces.Swamp => 0.42,
        Surfaces.Grassland => 0.22,
        Surfaces.Savanna => 0.18,
        Surfaces.Steppe => 0.1,
        Surfaces.Tundra => 0.08,
        _ => 0,
    };

    private static byte ForestSurface(byte biome) => biome switch
    {
        Surfaces.Grassland or Surfaces.TemperateForest => Surfaces.TemperateForest,
        Surfaces.Steppe or Surfaces.Tundra or Surfaces.BorealForest => Surfaces.BorealForest,
        Surfaces.Savanna => Surfaces.SavannaWoodland, // darker ground under savanna groves (look notes)
        _ => biome,
    };

    private static byte OpenSurface(byte biome) => biome switch
    {
        Surfaces.TemperateForest => Surfaces.Grassland,
        Surfaces.BorealForest => Surfaces.Tundra,
        _ => biome,
    };
}
