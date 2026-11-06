namespace Mmorpg.Terra.Params;

/// <summary>An authored peak added on top of the generated landform (and the frame test's single NE mountain).</summary>
public sealed record PeakSpec(double X, double Z, double HeightM, double RadiusM);

/// <summary>Layer 1 — continental shape + elevation (README §3.1). Property order is part of the bundle id: append only.</summary>
public sealed record ContinentParams
{
    /// <summary>Off ⇒ the world is flat land at <see cref="FlatHeightM"/>.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Fraction of the world above sea level, exact: the coast threshold is the matching quantile.</summary>
    public double LandFraction { get; init; } = 0.45;

    /// <summary>Wavelength of the coastline noise.</summary>
    public double CoastWavelengthM { get; init; } = 5000;

    /// <summary>How far the coastline noise is domain-warped.</summary>
    public double CoastWarpM { get; init; } = 1500;

    /// <summary>Radius fraction (0..1 of the half size) from which land is pushed under the sea, keeping the world an island.</summary>
    public double FalloffStart { get; init; } = 0.55;

    public int Ranges { get; init; } = 3;

    public double RangeLengthM { get; init; } = 6000;

    public double RangeWidthM { get; init; } = 1800;

    public double MountainHeightM { get; init; } = 650;

    public double HillsHeightM { get; init; } = 70;

    public double HillsWavelengthM { get; init; } = 2500;

    public double SeaDepthM { get; init; } = 40;

    /// <summary>Fine-tier detail: this amplitude and wavelength are what make facets read as rock or hill (README §3.1).</summary>
    public double DetailAmplitudeM { get; init; } = 3;

    public double DetailWavelengthM { get; init; } = 40;

    public double FlatHeightM { get; init; } = 10;

    public PeakSpec[] Peaks { get; init; } = [];

    /// <summary>Weight of the radial falloff. Lower = the coast noise dominates (bays, peninsulas); higher = a round island.</summary>
    public double FalloffStrength { get; init; } = 0.75;

    /// <summary>Amplitude of a low-frequency term added to the coast field: whole land masses, gulfs and capes.</summary>
    public double ShapeAmplitude { get; init; } = 0.75;

    public double ShapeWavelengthM { get; init; } = 10000;

    /// <summary>Fraction of the half size (square, Chebyshev) from which land is forced under the sea: the world edge is ocean.</summary>
    public double EdgeOceanStart { get; init; } = 0.86;
}
