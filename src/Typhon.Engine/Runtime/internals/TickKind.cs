namespace Typhon.Engine.Internals;

/// <summary>
/// What kind of tick the scheduler is executing, decided at tick start (#1695, design Runtime/17 §4.2). Every behaviour that differs between a paced tick and
/// a stepped one switches on this value — the hold decision, the metronome-wait intent, the <c>PAUSED</c> frame flag, the stepped-tick bypass of degrade and
/// overload rate classes — rather than on a scattered "was this a step" boolean, so that a later kind (an apply-only tick that drains the in-tick queue,
/// fences and publishes without dispatching systems) is a new value, not a hunt for implicit assumptions.
/// </summary>
internal enum TickKind : byte
{
    /// <summary>A tick the metronome paced: running, at any time scale, including Unpaced and catch-up.</summary>
    Normal = 0,

    /// <summary>A tick run from the hold by <c>TyphonRuntime.Step</c>: unpaced, and the engine holds again once the step budget is spent.</summary>
    Stepped = 1,
}
