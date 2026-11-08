using Mmorpg.Netwk;

namespace Mmorpg.Motor.Ecs;

/// <summary>
/// One MOTOR step on a <see cref="Mover"/> from a wire <see cref="MoveCmd"/>: the server half of the twin (the client steps
/// MOTOR TS on the same bytes). Thread-safe over a <see cref="MotorWorld"/> that is not mutated during the tick (MOTOR M5
/// threading contract), so a parallel system can call it per entity. dt is <see cref="MotorParams"/>' (1/30 s, D8).
/// </summary>
public sealed class MotorStep(MotorWorld world, MotorParams prm)
{
    private readonly MotorParams _prm = prm;

    public MotorWorld World { get; } = world;

    public static MoveInput Input(in MoveCmd c) => new() { Forward = c.Forward, Strafe = c.Strafe, Buttons = (MoveButtons)c.Buttons, Fx = c.Fx, Fz = c.Fz };

    /// <param name="doorsOpen">Per-realm open-door bitset (bit = door id); empty = every door closed.</param>
    public StepResult Step(ref Mover m, in MoveCmd cmd, ReadOnlySpan<uint> doorsOpen)
    {
        MoverState s = m.ToState();
        MoveInput input = Input(in cmd);
        StepResult r = Motor.Step(World, in _prm, ref s, in input, doorsOpen);
        m = Mover.From(in s);
        return r;
    }
}
