namespace Mmorpg.Dyntr.Wear;

/// <summary>Rendering state of a wear cell (rnd-dynamic-terrain.md §3.1): grass → trampled → bare earth → packed dirt.</summary>
public enum WearState : byte
{
    Grass = 0,
    Trampled = 1,
    Earth = 2,
    Packed = 3,
}

/// <summary>
/// Wear time constants, stated as what a player sees (Loïc 2026-11-07, rnd-dynamic-terrain.md §6.2) and turned into the
/// per-pass deposit and the per-second decay the field runs on (<see cref="Derive"/>).
/// <para>
/// Model, per 2 m cell, in u8 wear units (0…255): every walker pass adds <c>D</c>, decay removes <c>k</c> per second, both
/// linear. Under steady traffic of <see cref="RefPassesPerHour"/>, a grass cell reaches <see cref="EarthAt"/> after
/// <see cref="FormS"/>: <c>EarthAt / (R·D − k) = FormS</c>. Abandoned at 255, it falls below <see cref="TrampledAt"/> − band (back
/// to grass) after <see cref="FadeS"/>: <c>(255 − (TrampledAt − Band)) / k = FadeS</c>. Decay runs everywhere all the time, so a
/// path needs sustained traffic to exist at all (below <c>R·D = k</c> it never forms) — that is the hysteresis §3.1 asks for,
/// on top of the state bands.
/// </para>
/// </summary>
public sealed record WearProfile
{
    public string Name { get; init; } = "custom";

    /// <summary>Real seconds of steady traffic until a grass cell reaches <see cref="EarthAt"/> (the path is "formed").</summary>
    public double FormS { get; init; }

    /// <summary>Real seconds for an abandoned, fully packed cell to return to grass.</summary>
    public double FadeS { get; init; }

    /// <summary>The steady traffic <see cref="FormS"/> is stated for: walker passes per hour over one cell of the path.</summary>
    public double RefPassesPerHour { get; init; }

    /// <summary>Walking speed used to turn a per-pass deposit into a per-second one (a 2 m cell takes CellM / speed seconds).</summary>
    public double WalkSpeedMps { get; init; } = 1.4;

    /// <summary>Path width: the deposit kernel's full width (§3.1, ~1.5–2 m).</summary>
    public double PathWidthM { get; init; } = 1.75;

    /// <summary>Mount weight relative to a walker (§3.1: mounts weigh more).</summary>
    public double MountWeight { get; init; } = 2.5;

    /// <summary>State thresholds (rising edge), u8 units.</summary>
    public byte TrampledAt { get; init; } = 20;

    public byte EarthAt { get; init; } = 128;

    public byte PackedAt { get; init; } = 220;

    /// <summary>Hysteresis band: a state drops only once wear is <see cref="Band"/> below the threshold that raised it.</summary>
    public byte Band { get; init; } = 10;

    /// <summary>
    /// Demo (Loïc 2026-11-07): a path forms in 10–15 min with ~20 walkers and fades in 1–2 h. Twenty walkers on a loop pass a
    /// given cell about once a minute each way: ~60 passes/h.
    /// </summary>
    public static WearProfile Demo { get; } = new() { Name = "demo", FormS = 12.5 * 60, FadeS = 1.5 * 3600, RefPassesPerHour = 60 };

    /// <summary>
    /// Live (Loïc 2026-11-07): forms in 2–3 h of steady traffic, trampled visible at ~20 min, fades in 3–7 real days. Steady
    /// traffic = a pass every ~2 minutes (30/h).
    /// </summary>
    public static WearProfile Live { get; } = new() { Name = "live", FormS = 2.5 * 3600, FadeS = 5 * 86400, RefPassesPerHour = 30 };

    public static WearProfile ByName(string name) => name switch
    {
        "demo" => Demo,
        "live" => Live,
        _ => throw new ArgumentException($"unknown wear profile '{name}' (demo, live)"),
    };

    /// <summary>
    /// Radius of the deposit tent over cell centres: half the path width plus half a cell, so a walker anywhere inside a cell
    /// reaches that cell's centre, and a path of <see cref="PathWidthM"/> marks a band about that wide.
    /// </summary>
    public double KernelRadiusM(double cellM) => PathWidthM / 2 + cellM / 2;

    /// <summary>The field's working constants for a cell size.</summary>
    public WearRates Derive(double cellM)
    {
        Validate();
        double k = (255.0 - (TrampledAt - Band)) / FadeS;                      // u8 units per second
        double passesPerS = RefPassesPerHour / 3600;
        double perPass = (EarthAt / FormS + k) / passesPerS;                   // u8 units per pass over the centre cell
        // A pass along a cell's centre line integrates the tent kernel (1 − d/R) to R metres of full weight: R / speed seconds.
        double secondsPerPass = KernelRadiusM(cellM) / WalkSpeedMps;
        return new WearRates(perPass / secondsPerPass, k, perPass);
    }

    public void Validate()
    {
        if (!(FormS > 0) || !(FadeS > 0) || !(RefPassesPerHour > 0) || !(WalkSpeedMps > 0) || !(PathWidthM > 0) || !(MountWeight > 0))
        {
            throw new ArgumentException($"wear profile '{Name}': times, traffic, speed, width and mount weight must be > 0");
        }

        if (!(TrampledAt > Band && EarthAt > TrampledAt + Band && PackedAt > EarthAt + Band && PackedAt <= 255 - Band))
        {
            throw new ArgumentException($"wear profile '{Name}': thresholds must rise with at least one band between them");
        }
    }

    /// <summary>The state after <paramref name="previous"/> at wear <paramref name="wear"/>: rises at a threshold, falls a band below it.</summary>
    public WearState Next(WearState previous, double wear)
    {
        WearState s = previous;
        while (s < WearState.Packed && wear >= Threshold(s + 1))
        {
            s++;
        }

        while (s > WearState.Grass && wear < Threshold(s) - Band)
        {
            s--;
        }

        return s;
    }

    private byte Threshold(WearState s) => s switch
    {
        WearState.Trampled => TrampledAt,
        WearState.Earth => EarthAt,
        WearState.Packed => PackedAt,
        _ => 0,
    };
}

/// <summary>Working constants: deposit per walker-second on the centre cell, decay per second, deposit per pass (u8 units).</summary>
public readonly record struct WearRates(double DepositPerS, double DecayPerS, double PerPass);
