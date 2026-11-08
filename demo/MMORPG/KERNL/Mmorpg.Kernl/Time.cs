namespace Mmorpg.Kernl;

/// <summary>Simulation time as a parameter (R9): rules take ticks or a <see cref="SimTime"/>, never read a wall clock.</summary>
public readonly record struct SimTime(long Tick, double TickSeconds)
{
    public double Seconds => Tick * TickSeconds;

    public SimTime Next() => this with { Tick = Tick + 1 };
}

/// <summary>Injected clock (R5, R9). Hosts own the only real implementation; tests advance a fake.</summary>
public interface ISimClock
{
    SimTime Now { get; }
}

/// <summary>Test and replay clock: advanced explicitly.</summary>
public sealed class ManualClock(double tickSeconds) : ISimClock
{
    public SimTime Now { get; private set; } = new(0, tickSeconds);

    public void Advance(long ticks = 1) => Now = Now with { Tick = Now.Tick + ticks };
}
