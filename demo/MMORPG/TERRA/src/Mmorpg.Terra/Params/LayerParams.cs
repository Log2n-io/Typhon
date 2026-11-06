namespace Mmorpg.Terra.Params;

/// <summary>Prevailing wind for the moisture march (README §3.1, layer 2).</summary>
public enum WindFrom
{
    West,
    East,
    North,
    South,
}

/// <summary>Layer 2 — climate (README §3.1). Property order is part of the bundle id: append only.</summary>
public sealed record ClimateParams
{
    public bool Enabled { get; init; } = true;

    /// <summary>Sea-level temperature at the north edge (z = −size/2, D16): north is colder.</summary>
    public double NorthTempC { get; init; } = -2;

    public double SouthTempC { get; init; } = 26;

    public double LapseRateCPerKm { get; init; } = 6.5;

    public double NoiseC { get; init; } = 2.5;

    public double NoiseWavelengthM { get; init; } = 3000;

    public WindFrom Wind { get; init; } = WindFrom.West;

    /// <summary>Moisture the air picks up per km over water (0..1 scale).</summary>
    public double SeaPickupPerKm { get; init; } = 0.25;

    /// <summary>Fraction of the carried moisture rained out per km over flat land.</summary>
    public double RainPerKm { get; init; } = 0.05;

    /// <summary>Extra rain-out per km per 100 m of uplift (orographic rain → rain shadows behind ranges).</summary>
    public double UpliftRainPer100M { get; init; } = 0.35;

    /// <summary>Box-blur radius applied to the moisture field, in coarse cells.</summary>
    public int MoistureBlurCells { get; init; } = 4;
}

/// <summary>Layer 3 — biomes (README §3.1).</summary>
public sealed record BiomeParams
{
    public bool Enabled { get; init; } = true;

    /// <summary>Smooth-noise jitter of temperature at biome borders (organic edges, no salt-and-pepper).</summary>
    public double DitherTempC { get; init; } = 1.5;

    public double DitherMoisture { get; init; } = 0.05;

    public double DitherWavelengthM { get; init; } = 160;

    public double AlpineHeightM { get; init; } = 380;

    public double BeachHeightM { get; init; } = 6;

    /// <summary>Beach only within this distance of the sea (coarse BFS distance): low inland plains stay grassland.</summary>
    public double BeachWidthM { get; init; } = 64;

    /// <summary>Swamps only below this height.</summary>
    public double SwampMaxHeightM { get; init; } = 25;
}

/// <summary>Layer 4 — water: sea, lakes, rivers (README §3.1).</summary>
public sealed record WaterParams
{
    public bool Enabled { get; init; } = true;

    /// <summary>A depression deeper than this (and at least <see cref="LakeMinCells"/> coarse cells) stays a lake; shallower ones are filled.</summary>
    public double LakeMinDepthM { get; init; } = 3;

    public int LakeMinCells { get; init; } = 12;

    /// <summary>Rain-weighted catchment (km²) from which a coarse cell carries a river.</summary>
    public double RiverMinAreaKm2 { get; init; } = 2.0;

    public double RiverWidthBaseM { get; init; } = 4;

    public double RiverWidthPerSqrtKm2M { get; init; } = 2.5;

    public double RiverMaxWidthM { get; init; } = 40;

    public double RiverDepthBaseM { get; init; } = 1.2;

    public double RiverDepthPerSqrtKm2M { get; init; } = 0.25;

    /// <summary>Width of the bank blend on each side of the channel.</summary>
    public double BankWidthM { get; init; } = 8;

    /// <summary>A lake's bed is kept at least this far under its level at the fine tier.</summary>
    public double LakeShoreDepthM { get; init; } = 0.4;
}

/// <summary>One POI type's placement rules (README §3.1, layer 5).</summary>
public sealed record PoiTypeParams
{
    /// <summary>How many per 16 × 16 km; scaled with the world's area.</summary>
    public int CountPer16Km { get; init; }

    public double MinSpacingM { get; init; }

    /// <summary>Pad radius: flattened at the fine tier; buildings/kits stand on it (M4).</summary>
    public double RadiusM { get; init; }
}

/// <summary>Layer 5 — points of interest (README §3.1).</summary>
public sealed record PoiParams
{
    public bool Enabled { get; init; } = true;

    public PoiTypeParams Town { get; init; } = new() { CountPer16Km = 8, MinSpacingM = 2200, RadiusM = 140 };

    public PoiTypeParams Fortress { get; init; } = new() { CountPer16Km = 4, MinSpacingM = 2600, RadiusM = 70 };

    public PoiTypeParams Lair { get; init; } = new() { CountPer16Km = 14, MinSpacingM = 900, RadiusM = 40 };

    public PoiTypeParams Ruin { get; init; } = new() { CountPer16Km = 10, MinSpacingM = 800, RadiusM = 32 };

    /// <summary>Minimum distance between any two POIs of different types (pad edge to pad edge is this minus both radii).</summary>
    public double CrossTypeSpacingM { get; init; } = 450;

    /// <summary>Lairs keep at least this far from towns.</summary>
    public double LairFromTownM { get; init; } = 1500;

    /// <summary>Fortresses stand within this distance of a road (they guard it).</summary>
    public double FortressFromRoadM { get; init; } = 700;

    /// <summary>Steepest coarse slope (rise/run) a town pad may sit on.</summary>
    public double TownMaxSlope { get; init; } = 0.08;

    /// <summary>Width of the blend ring around a pad, as a fraction of its radius.</summary>
    public double PadBlend { get; init; } = 0.6;
}

/// <summary>Layer 6 — roads (README §3.1).</summary>
public sealed record RoadParams
{
    public bool Enabled { get; init; } = true;

    /// <summary>A* grid cell. 16 m keeps the plan fast; Chaikin smoothing removes the grid look.</summary>
    public double GridM { get; init; } = 16;

    /// <summary>Steepest grade (rise/run) a road may take; steeper cells are impassable.</summary>
    public double MaxGrade { get; init; } = 0.12;

    /// <summary>Cost multiplier at max grade: cost = length × (1 + penalty × (grade / max)²).</summary>
    public double GradePenalty { get; init; } = 6;

    /// <summary>Extra cost (metres) for each river cell crossed: bridges are allowed, not free.</summary>
    public double BridgeCostM { get; init; } = 400;

    /// <summary>Cost multiplier on cells already carrying a road, so roads merge into trunks.</summary>
    public double ReuseFactor { get; init; } = 0.5;

    /// <summary>Fraction of the non-MST Gabriel edges also built (loops).</summary>
    public double ExtraEdgeFraction { get; init; } = 0.3;

    /// <summary>Search window margin around a link's bounding box.</summary>
    public double WindowMarginM { get; init; } = 1500;

    /// <summary>Road width (D15: sized against the KayKit figure and the 4 m grid).</summary>
    public double WidthM { get; init; } = 5;

    public double ShoulderM { get; init; } = 6;
}
