namespace Mmorpg.Dyntr.Stamps;

/// <summary>How stamps meet water (Loïc 2026-11-07, rnd-dynamic-terrain.md §6.3).</summary>
public enum WaterMode : byte
{
    /// <summary>THE rule: inner never covers water cells; target ≥ water level + margin; the falloff stops at the water edge.</summary>
    Clamp = 0,

    /// <summary>The alternative: no water anywhere under the stamp's influence (inner or falloff).</summary>
    Forbidden = 1,
}

/// <summary>How stamps meet road beds (§2.3, mmo-main 2026-11-07).</summary>
public enum RoadMode : byte
{
    /// <summary>Default: road-bed posts keep their graded height under every stamp.</summary>
    RoadsWin = 0,

    /// <summary>A stamp flattens the road bed inside it like any other ground.</summary>
    Absorb = 1,
}

/// <summary>
/// Placement rules (§2.3: "all parameters"). BUILD will own the rules; DYNTR exposes them live so their values can be chosen
/// on screen.
/// </summary>
public sealed record StampRules
{
    /// <summary>Largest height change any post may get from one stamp, metres (§2.3, e.g. 6 m).</summary>
    public double MaxDeltaM { get; init; } = 6;

    /// <summary>Walkable slope limit, degrees: no facet a stamp changes may end steeper than this unless it already was.</summary>
    public double MaxSlopeDeg { get; init; } = 35;

    public int MaxStamps { get; init; } = 64;

    public WaterMode Water { get; init; } = WaterMode.Clamp;

    /// <summary>Clamp mode: the target height must be at least the bordering water level + this margin.</summary>
    public double WaterMarginM { get; init; } = 0.5;

    public RoadMode Roads { get; init; } = RoadMode.RoadsWin;

    public void Validate()
    {
        if (!(MaxDeltaM > 0) || !double.IsFinite(MaxDeltaM) || !(MaxSlopeDeg > 0 && MaxSlopeDeg < 90) || MaxStamps < 1
            || !(WaterMarginM >= 0) || !double.IsFinite(WaterMarginM) || !Enum.IsDefined(Water) || !Enum.IsDefined(Roads))
        {
            throw new ArgumentException(
                "stamp rules out of range (MaxDeltaM > 0, 0 < MaxSlopeDeg < 90, MaxStamps ≥ 1, WaterMarginM ≥ 0, known water and road modes)");
        }
    }
}
