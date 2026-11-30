namespace Typhon.Engine.Internals;

/// <summary>
/// What the runtime tells replication at a tick's start (#1695, design Runtime/17 §6.1). The seam between the tick loop and the subscription server: the
/// runtime fills it in <c>OnTickStartInternal</c>, <see cref="SubscriptionsRuntime.PublishTickState(in TickPublishState)"/> consumes it on the tick driver.
/// </summary>
/// <remarks>
/// Two periods that used to be one. The <see cref="WallPeriodUs"/> is the wall time a tick is expected to take — nominal × overload multiplier ÷ time
/// scale, or a measured average when unpaced — and drives everything that is wall time: the policy clock, bandwidth pacing, the period announced to clients.
/// The <see cref="SimPeriodUs"/> is the simulation step, always the nominal period (TiDi, design Runtime/17 §5.2), and drives motion and teleport tests.
/// </remarks>
internal readonly struct TickPublishState
{
    /// <summary>The tick about to run.</summary>
    public long TickNumber { get; init; }

    /// <summary>The tick's start, a <see cref="System.Diagnostics.Stopwatch"/> timestamp.</summary>
    public long OriginTimestamp { get; init; }

    /// <summary>The overload detector's tick multiplier (1 when not overloaded).</summary>
    public int Multiplier { get; init; }

    /// <summary>
    /// The wall period this tick runs at, in microseconds: nominal × multiplier ÷ scale, or the measured average when unpaced. It is the scheduled duration
    /// of the interval that ends at this tick's start, [N − 1, N] — what the frame of tick N announces in <c>PERIOD</c> (03 § 3).
    /// </summary>
    public long WallPeriodUs { get; init; }

    /// <summary>The simulation step in microseconds: always the nominal period.</summary>
    public long SimPeriodUs { get; init; }

    /// <summary>The wall time since the previous tick began, in microseconds, held span included; 0 on the first tick.</summary>
    public long WallDeltaUs { get; init; }

    /// <summary>True when the engine was held between the previous tick and this one.</summary>
    public bool HeldBefore { get; init; }

    /// <summary>True when the engine will hold after this tick: the frame this tick publishes carries <c>PAUSED</c>.</summary>
    public bool HoldsAfter { get; init; }

    /// <summary>The kind of tick.</summary>
    public TickKind Kind { get; init; }

    /// <summary>
    /// True when the engine runs unpaced and <see cref="WallPeriodUs"/> is a measured average: clients are told it only when it moved by 10 % or more since
    /// it was last announced (design Runtime/17 § 6.1), or every frame would re-anchor their tick → time maps.
    /// </summary>
    public bool Unpaced { get; init; }
}
