namespace Typhon.Workbench.Dtos.Profiler;

/// <summary>
/// The live engine's control state (ADR-078), exactly as the engine last echoed it in a <c>ControlState</c> frame. The UI renders only this,
/// never an optimistic guess.
/// </summary>
/// <param name="RunState"><c>NotStarted</c>, <c>Running</c>, <c>Paused</c>, <c>Stepping</c>, <c>Stopped</c> or <c>Faulted</c>.</param>
/// <param name="Allowed">The engine accepts control on this connection.</param>
/// <param name="Controller">This Workbench presented a valid token, so its commands are executed.</param>
/// <param name="Terminal">The run state is terminal; no command can change it.</param>
/// <param name="TickNumber">The engine's current tick number.</param>
/// <param name="Scale">The requested time scale; 0 when <see cref="Unpaced"/>.</param>
/// <param name="Unpaced">The engine runs ticks back to back (scale +∞). Separate from <see cref="Scale"/> because JSON has no infinity.</param>
/// <param name="AchievedScale">The time scale the engine measured over its telemetry window; 0 when not finite.</param>
/// <param name="StepsPending">Steps still to execute.</param>
/// <param name="LeaseMs">The remote-hold lease: a hold this Workbench created resumes this long after it stops pinging.</param>
/// <param name="AckSeq">The sequence number of the last command this state answers; correlates a click with its result.</param>
/// <param name="Reason">Why control is not allowed, or why the acknowledged command was refused (<paramref name="Refused"/>), or empty.</param>
/// <param name="Refused">The command <paramref name="AckSeq"/> answers was refused by the engine; <paramref name="Reason"/> says why.</param>
/// <param name="RemoteHold">The engine is held by this Workbench's own, unchanged hold — the one its lease releases if the Workbench goes silent. False
/// for an application's pause: "disconnect resumes the engine" is true only when this is.</param>
/// <param name="ControlOff">Control is off by configuration (the engine's opt-in default, <c>AllowControl</c> unset): a plain live attach, not a fault
/// to report.</param>
/// <param name="HelloRefusal">Why the engine refused this Workbench's hello when it was not the token (an unknown protocol version), kept for the
/// connection; empty otherwise.</param>
/// <param name="MaxTimeScale">The engine's <c>RuntimeOptions.MaxTimeScale</c>: it accepts a time scale in [1/max, max], or unpaced.</param>
/// <param name="TokenRefused">The engine allows control and answered this Workbench's hello Refused: the control token is wrong, so the session is read-only.
/// False before the answer and when no token was available (no hello sent).</param>
public sealed record ControlStateDto(
    string RunState,
    bool Allowed,
    bool Controller,
    bool Terminal,
    long TickNumber,
    double Scale,
    bool Unpaced,
    double AchievedScale,
    long StepsPending,
    long LeaseMs,
    long AckSeq,
    string Reason,
    bool Refused = false,
    bool RemoteHold = false,
    bool TokenRefused = false,
    double MaxTimeScale = Typhon.Profiler.LiveControlProtocol.DefaultMaxTimeScale,
    bool ControlOff = false,
    string HelloRefusal = "");

/// <summary>Body of <c>POST /api/sessions/{id}/runtime/step</c>.</summary>
/// <param name="Count">Ticks to execute, 1 or more. Defaults to 1.</param>
public sealed record RuntimeStepRequest(int Count = 1);

/// <summary>Body of <c>POST /api/sessions/{id}/runtime/scale</c>.</summary>
/// <param name="Scale">The time scale, positive and finite. Ignored when <paramref name="Unpaced"/> is set.</param>
/// <param name="Unpaced">Run ticks back to back (the engine's <c>TimeScale = +∞</c>).</param>
public sealed record RuntimeScaleRequest(double Scale = 1.0, bool Unpaced = false);

/// <summary>Result of a runtime control command.</summary>
/// <param name="Seq">The sequence number the command was sent with.</param>
/// <param name="Acknowledged">The engine echoed a state answering it, and executed it, before the request returned. False when it was refused
/// (<see cref="ControlStateDto.Refused"/>) or not answered in time.</param>
/// <param name="State">The latest echoed state: the answer when <paramref name="Acknowledged"/>, otherwise the state before the command landed.</param>
public sealed record RuntimeCommandResultDto(long Seq, bool Acknowledged, ControlStateDto State);
