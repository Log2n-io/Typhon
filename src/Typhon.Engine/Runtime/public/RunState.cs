using JetBrains.Annotations;
using System;

namespace Typhon.Engine;

/// <summary>
/// Where the tick loop is (#1695): running, held, stepping out of a hold, or stopped for good. <see cref="TyphonRuntime.RunState"/> is the pull surface,
/// <see cref="TyphonRuntime.OnRunStateChanged"/> the push.
/// </summary>
/// <remarks>The numeric values are pinned: the Workbench's live-attach control frame carries them on the wire.</remarks>
[PublicAPI]
public enum RunState : byte
{
    /// <summary>Built, not started. A <see cref="TyphonRuntime.Pause(TimeSpan)"/> here makes <see cref="TyphonRuntime.Start"/> come up <see
    /// cref="Paused"/>.</summary>
    NotStarted = 0,

    /// <summary>Ticking at its pace (any <c>TimeScale</c>, Unpaced included), possibly towards a hold a running <c>Step</c> set.</summary>
    Running = 1,

    /// <summary>Held at a fenced boundary: no tick runs, and the last one finished — systems, fence, flush, publish, telemetry.</summary>
    Paused = 2,

    /// <summary>Running the ticks a <see cref="TyphonRuntime.Step(int)"/> asked for out of a hold, back-to-back; <see cref="Paused"/> again once they
    /// ran.</summary>
    Stepping = 3,

    /// <summary>Shut down (<see cref="TyphonRuntime.Shutdown"/>, <see cref="TyphonRuntime.FatalStop"/>, disposal). Terminal.</summary>
    Stopped = 4,

    /// <summary>A tick aborted, or a fence failed: no tick runs again. Terminal, and it wins over <see cref="Stopped"/>.</summary>
    Faulted = 5,
}

/// <summary>What <see cref="TyphonRuntime.Pause(TimeSpan)"/> found.</summary>
[PublicAPI]
public enum PauseOutcome : byte
{
    /// <summary>The runtime is held at a fenced boundary: the tick in flight, if any, finished.</summary>
    Held,

    /// <summary>
    /// The hold was requested but not waited for: the call was made from inside a tick or from an off-tick command handler (where waiting would block
    /// the tick or the receive thread), so no new tick starts but the one in flight may still run; or a <see cref="TyphonRuntime.Resume()"/> preempted
    /// the hold before Paused was reached, so the engine is running again.
    /// </summary>
    Requested,

    /// <summary>The tick in flight did not finish within the timeout. The hold stands: no new tick will start.</summary>
    TimedOut,

    /// <summary>The runtime is stopped or faulted; there is nothing to hold.</summary>
    Terminal,
}

/// <summary>Who asked for a run-state change.</summary>
[PublicAPI]
public enum ControlSource : byte
{
    /// <summary>The application, through the public API.</summary>
    Application,

    /// <summary>A remote controller: the Workbench's live-attach channel.</summary>
    Remote,

    /// <summary>A remote controller's lease expired and released the hold it created.</summary>
    Lease,

    /// <summary>The engine itself: a running <c>Step</c> reaching its tick, a stepping budget running out, a fault.</summary>
    Engine,
}

/// <summary>A run-state transition, as <see cref="TyphonRuntime.OnRunStateChanged"/> reports it.</summary>
/// <param name="Previous">The state before.</param>
/// <param name="Current">The state after.</param>
/// <param name="TickNumber">The number the next tick to run carries (<see cref="TyphonRuntime.CurrentTickNumber"/> at the transition).</param>
/// <param name="Source">Who caused it.</param>
[PublicAPI]
public readonly record struct RunStateChange(RunState Previous, RunState Current, long TickNumber, ControlSource Source);

/// <summary>What a <see cref="TyphonRuntime.Step(int)"/> ran.</summary>
/// <param name="FirstTick">The first tick that started after the call, or <c>LastTick + 1</c> when none did.</param>
/// <param name="LastTick">The last tick that ran before the boundary that completed the step.</param>
/// <param name="Executed">How many ticks ran between the call and that boundary: <c>LastTick - FirstTick + 1</c>. More than asked when a later
/// <c>Step</c> added its ticks to this one's (budgets add).</param>
/// <param name="Preempted">A <see cref="TyphonRuntime.Pause(TimeSpan)"/> ended the step before all the ticks it asked for ran, or a
/// <see cref="TyphonRuntime.Resume()"/> took away the hold it ends in — even during its last tick: the engine runs on.</param>
[PublicAPI]
public readonly record struct StepResult(long FirstTick, long LastTick, int Executed, bool Preempted);
