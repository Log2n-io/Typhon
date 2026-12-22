using System;
using System.Threading.Tasks;
using Typhon.Engine.Internals;
using Typhon.Profiler;

namespace Typhon.Engine;

/// <summary>
/// Tick control (#1695, design Runtime/17): pause, resume, step and the run state. The mechanism lives on <see cref="DagScheduler"/>; this is the public
/// surface and the internal overloads a remote controller calls with its own <see cref="ControlSource"/>.
/// </summary>
public sealed partial class TyphonRuntime
{
    /// <summary>Where the tick loop is: running, held, stepping out of a hold, or stopped for good. The pull surface; see <see
    /// cref="OnRunStateChanged"/>.</summary>
    /// <remarks>
    /// <see cref="RunState.Stopped"/> and <see cref="RunState.Faulted"/> are derived from the engine's own latches, never stored, so no call can undo them;
    /// <see cref="RunState.Faulted"/> wins over <see cref="RunState.Stopped"/>. <see cref="RunState.Paused"/> means held at a fenced boundary: the last tick
    /// finished — systems, fence, flush, publish, telemetry — and none runs.
    /// </remarks>
    public RunState RunState => Scheduler.RunState;

    /// <summary>
    /// Raised after every run-state transition, in the order the transitions were decided — on whichever thread delivers it: the control thread that
    /// decided it, another control thread delivering a backlog, or the tick driver (a running <see cref="Step(int)"/> reaching its tick, a stepping budget
    /// running out, a pause completed at the end of the tick in flight). Never block in it, and never wait on a tick from it.
    /// </summary>
    /// <remarks>
    /// Because the delivering thread is not chosen by the handler, a <see cref="Pause(TimeSpan)"/> made in it may return
    /// <see cref="PauseOutcome.Requested"/> (on the tick driver) or block (on a control thread): handlers should call <see cref="RequestPause()"/>. A
    /// handler that throws is logged; the transition stands.
    /// </remarks>
    public event Action<TyphonRuntime, RunStateChange> OnRunStateChanged;

    /// <summary>
    /// Holds the runtime: no new tick starts, and — called off the tick — the call returns once the tick in flight, if any, has finished its systems, fence,
    /// flush, publish and telemetry. The engine is then quiescent: it holds no epoch, no unit of work and no transaction (rule TC-07).
    /// </summary>
    /// <param name="timeout">How long to wait for the tick in flight. <c>default</c> (and <see cref="System.Threading.Timeout.InfiniteTimeSpan"/>) waits
    /// as long as it takes.</param>
    /// <returns>
    /// <see cref="PauseOutcome.Held"/> once Paused is reached (immediately when already held, or before <see cref="Start"/>, which then comes up paused; a
    /// <see cref="Step(int)"/> queued while it waits runs first, and it returns after);
    /// <see cref="PauseOutcome.Requested"/> when called from inside a tick — a system, <see cref="OnFirstTick"/>, <see cref="OnTickAborted"/>, in-tick
    /// work, an <see cref="OnRunStateChanged"/> handler on the tick driver — or from an off-tick command handler, where it never blocks (rule TC-05) and
    /// the next tick simply does not start; and also when a <see cref="Resume()"/> preempted the hold before Paused was reached;
    /// <see cref="PauseOutcome.TimedOut"/> when the tick in flight outlasted <paramref name="timeout"/> (the hold stands);
    /// <see cref="PauseOutcome.Terminal"/> when the runtime is stopped or faulted.
    /// </returns>
    /// <remarks>
    /// <para>A pause while <see cref="RunState.Stepping"/> drops the remaining step budget; the pending <see cref="Step(int)"/> tasks complete
    /// <see cref="StepResult.Preempted"/> at the boundary. Checkpoints, the WAL, deadlines and epochs keep running on wall time while held.</para>
    /// <para><b>Edits while held</b> go through <see cref="WriteInTick"/> / <see cref="InTick{T}"/>, unchanged: they run on the next tick that runs — a
    /// <see cref="Step(int)"/> or after <see cref="Resume()"/> — at most <see cref="RuntimeOptions.InTickMaxItemsPerTick"/> per tick. Rule EW-02 still
    /// holds off the
    /// tick: SingleVersion, Transient and spatial writes throw there.</para>
    /// </remarks>
    public PauseOutcome Pause(TimeSpan timeout = default) => Pause(timeout, ControlSource.Application);

    /// <summary><see cref="Pause(TimeSpan)"/> on behalf of <paramref name="source"/> (the live-attach channel calls it as <see
    /// cref="ControlSource.Remote"/>).</summary>
    internal PauseOutcome Pause(TimeSpan timeout, ControlSource source) => Scheduler.Hold(timeout, source);

    /// <summary>
    /// Requests a hold and returns at once: no new tick starts after the one in flight. Any thread — a system, a tick hook, a command handler running off
    /// the tick. Watch <see cref="RunState"/> or <see cref="OnRunStateChanged"/> for <see cref="RunState.Paused"/>.
    /// </summary>
    public void RequestPause() => RequestPause(ControlSource.Application);

    /// <summary><see cref="RequestPause()"/> on behalf of <paramref name="source"/>.</summary>
    internal void RequestPause(ControlSource source) => Scheduler.RequestHold(source);

    /// <summary>
    /// <see cref="RequestPause()"/> on behalf of <paramref name="source"/>, returning the hold generation the hold was created under — captured under
    /// the same lock as the hold, so it is exactly the one <see cref="ReleaseRemoteLease"/> must be handed (rule TC-06). Reading
    /// <see cref="ControlGeneration"/> after the call instead races every other control call.
    /// </summary>
    internal PauseOutcome RequestPause(ControlSource source, out int generation) => Scheduler.RequestHold(source, out generation);

    /// <summary><see cref="Pause(TimeSpan)"/> on behalf of <paramref name="source"/>, returning the generation its hold was created under (see the
    /// RequestPause overload).</summary>
    internal PauseOutcome Pause(TimeSpan timeout, ControlSource source, out int generation) => Scheduler.Hold(timeout, source, out generation);

    /// <summary>
    /// Releases a hold: the next tick starts at once — no catch-up for the time held (rule TC-02) — and the runtime runs at its pace again. Pending
    /// <see cref="Step(int)"/> tasks complete <see cref="StepResult.Preempted"/>; a running step's hold is cancelled, even if it is reached in the same
    /// instant.
    /// </summary>
    /// <returns><c>false</c> when the runtime is stopped or faulted (rule TC-03); <c>true</c> otherwise, including when it was not held.</returns>
    public bool Resume() => Resume(ControlSource.Application);

    /// <summary><see cref="Resume()"/> on behalf of <paramref name="source"/>.</summary>
    internal bool Resume(ControlSource source) => Scheduler.Release(source);

    /// <summary>
    /// Runs exactly <paramref name="ticks"/> more ticks, then holds. From a hold (<see cref="RunState.Paused"/>) they run back-to-back, unpaced; while
    /// <see cref="RunState.Running"/> they are the next <paramref name="ticks"/> paced ticks that START after the call — the tick in flight does not count —
    /// and the last of them publishes its frame flagged <c>PAUSED</c>.
    /// </summary>
    /// <param name="ticks">At least 1.</param>
    /// <returns>A task completed at the fenced boundary after the last tick (on a thread-pool thread, never inline on the tick driver), with what ran.
    /// Faulted when the runtime is stopped or faulted, or faults before the ticks ran, or when a tick is dropped (the runtime then holds, and can step
    /// again); canceled when it is stopped.</returns>
    /// <remarks>
    /// <para><b>A faulted step is not a rollback.</b> The ticks before the failure ran, and the failing tick's commits stand and may be durable: retrying the
    /// same input can apply it twice.</para>
    /// <para>A step while stepping adds its ticks to the budget, and every pending task completes at the boundary that reaches
    /// <see cref="RunState.Paused"/>. <see cref="Pause(TimeSpan)"/> and <see cref="Resume()"/> preempt it.</para>
    /// <para>Each stepped tick drains at most <see cref="RuntimeOptions.InTickMaxItemsPerTick"/> in-tick items, exactly as a running tick does, so a step
    /// stays faithful to the running engine; <see cref="RuntimeStatsSnapshot.InTickQueueDepth"/> says how many are still waiting, for a tool that steps
    /// until the queue is drained.</para>
    /// <para>With <see cref="RuntimeOptions.StartPaused"/> this is a deterministic driver: exactly N ticks, no wall-clock wait.</para>
    /// </remarks>
    public Task<StepResult> Step(int ticks = 1) => Step(ticks, ControlSource.Application);

    /// <summary><see cref="Step(int)"/> on behalf of <paramref name="source"/>.</summary>
    internal Task<StepResult> Step(int ticks, ControlSource source) => Scheduler.StepTicks(ticks, source);

    /// <summary>
    /// <see cref="Step(int)"/> on behalf of <paramref name="source"/>, returning the hold generation the step was set up under — captured under the
    /// same lock, so a remote controller's lease can hand it to <see cref="ReleaseRemoteLease"/> once the step's hold is reached (rule TC-06). Reading
    /// <see cref="ControlGeneration"/> after the call instead races every other control call.
    /// </summary>
    internal Task<StepResult> Step(int ticks, ControlSource source, out int generation) => Scheduler.StepTicks(ticks, source, out generation);

    /// <summary>
    /// How fast simulation time runs against wall time (#1695): <c>1</c> at the configured pace, below 1 slow motion, above 1 fast forward,
    /// <see cref="double.PositiveInfinity"/> unpaced (ticks back-to-back). It stretches the WALL interval between ticks — <c>base × overload multiplier /
    /// scale</c> — and never the simulation step: <see cref="TickContext.DeltaTime"/> stays <c>1 / BaseTickRate</c>, so tick-count logic and
    /// <c>dt</c>-based logic slow down or speed up together (rule TC-04).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Zero, negative, NaN, a finite value above <see cref="RuntimeOptions.MaxTimeScale"/>, or below its
    /// inverse (the range is symmetric: 64 allows ×64 fast forward and 1/64 slow motion). Zero is refused rather than read as a pause: there is one way to
    /// hold, <see cref="Pause(TimeSpan)"/>.</exception>
    /// <remarks>
    /// <para>Effective at the next tick: the wait for the old interval is abandoned and the schedule is rebased keeping its phase, so a change carries no
    /// debt. Set while paused, it is stored and applies on <see cref="Resume()"/>. Accepted and inert once the runtime is stopped or faulted.</para>
    /// <para>Fast forward never escalates the overload response: each tick is still measured against the base budget, <c>1 / BaseTickRate ×
    /// multiplier</c>, and only a tick longer than that is overload. When the CPU cannot sustain the requested scale the ticks run back-to-back with the
    /// catch-up capped (<see cref="RuntimeOptions.MaxCatchUpTicks"/>), and <see cref="AchievedTimeScale"/> reports what was achieved.</para>
    /// </remarks>
    public double TimeScale
    {
        get => Scheduler.TimeScale;
        set => SetTimeScale(value, ControlSource.Application);
    }

    /// <summary>
    /// Sets <see cref="TimeScale"/> on behalf of <paramref name="source"/>, which the change's trace record and log carry. Validates exactly as the
    /// property does. A scale change never moves the hold generation (rule TC-06): a lease keeps the generation its hold was created with.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Outside [1/<see cref="RuntimeOptions.MaxTimeScale"/>, <see cref="RuntimeOptions.MaxTimeScale"/>]
    /// and not +∞, or zero, negative or NaN.</exception>
    internal void SetTimeScale(double scale, ControlSource source)
    {
        var max = Options.MaxTimeScale;
        if (double.IsNaN(scale) || scale <= 0 || (!double.IsPositiveInfinity(scale) && (scale > max || scale < 1 / max)))
        {
            throw new ArgumentOutOfRangeException(nameof(scale), scale,
                $"A time scale is in [1/{max}, {max}] (RuntimeOptions.MaxTimeScale), or double.PositiveInfinity for unpaced. To hold the runtime, " +
                "call Pause.");
        }
        Scheduler.SetTimeScale(scale, source);
    }

    /// <summary>
    /// The time scale actually achieved over the most recent second's worth of ticks: simulation time advanced ÷ wall time elapsed, the time held excluded.
    /// Below <see cref="TimeScale"/> when fast forward is CPU-bound, and below 1 at scale 1 while the overload response dilates time. <c>0</c> while held
    /// or before the first ticks.
    /// </summary>
    /// <remarks>Reads the telemetry ring off the tick driver: like <see cref="ReadStats"/>, a sample read while the driver writes it may be torn, which
    /// perturbs one interval of the window. Not for the tick path.</remarks>
    public double AchievedTimeScale
    {
        get
        {
            if (RunState is not (RunState.Running or RunState.Stepping))
            {
                return 0;
            }

            var ring = Telemetry;
            var window = Math.Max(2, Options.BaseTickRate);
            if (!ring.TryGetRange(ring.NewestTick - window + 1, out var first, out var last))
            {
                return 0;
            }

            double wallMs = 0;
            var samples = 0;
            for (var t = first; t <= last; t++)
            {
                if (ring.TryGetTick(t, out var tick) && !tick.HeldBefore && tick.WallDeltaMs > 0)
                {
                    wallMs += tick.WallDeltaMs;
                    samples++;
                }
            }

            return samples == 0 || wallMs <= 0 ? 0 : samples * (1000.0 / Options.BaseTickRate) / wallMs;
        }
    }

    /// <summary>The control generation: every control call moves it (scale changes included). Wait abandonment only; a lease uses
    /// <see cref="HoldGeneration"/>.</summary>
    internal int ControlGeneration => Scheduler.ControlGeneration;

    /// <summary>
    /// The hold generation (rule TC-06): moved by every Pause, Resume, Step and lease release — never by a scale change, nor by a running step's hold
    /// being reached. The <c>out generation</c> overloads return it, captured with the call; a lease may read this to ask whether the generation it
    /// recorded is still current (never to choose what to release).
    /// </summary>
    internal int HoldGeneration => Scheduler.HoldGeneration;

    /// <summary>
    /// A remote lease expired: releases only the hold the remote owns, and only if nothing changed it since <paramref name="generation"/> (rule TC-06) —
    /// the hold in place, or, while a remote step from running is still running, that step's pending hold (cancelled: the engine keeps running and the
    /// step completes Preempted). An application's pause or step is never released by a lease: ownership is sticky for the application.
    /// </summary>
    internal bool ReleaseRemoteLease(int generation) => Scheduler.ReleaseIfHoldUnchanged(ControlSource.Remote, generation);

    /// <summary>
    /// Whether <see cref="ReleaseRemoteLease"/> would release now: the hold (or pending running step's hold) is Remote-owned under
    /// <paramref name="generation"/>. Advisory — what a Workbench shows as "disconnecting resumes"; the release re-checks under the lock.
    /// </summary>
    internal bool IsRemoteLeaseHold(int generation) => Scheduler.IsHoldOwnedBy(ControlSource.Remote, generation);

    /// <summary>The scheduler's transition: logged, traced (one <see cref="TraceEventKind.RuntimeControl"/> record), then forwarded to the
    /// application.</summary>
    private void OnSchedulerRunStateChanged(RunStateChange change)
    {
        if (change.Source == ControlSource.Lease)
        {
            LogLeaseReleased(change.Previous, change.Current, change.TickNumber);
        }
        else
        {
            LogRunStateChanged(change.Previous, change.Current, change.TickNumber, change.Source);
        }

        TyphonEvent.EmitRuntimeControl((byte)ActionOf(change), (byte)change.Current, (byte)change.Source, Scheduler.StepsPending, Scheduler.TimeScale);

        // Two failures, two meanings, and one must not cost the other: an engine fault telling replication is not the application's handler throwing,
        // and the handler still runs when replication failed.
        try
        {
            TellReplication(change);
        }
        catch (Exception ex)
        {
            LogReplicationNotifyFailed(change.Current, ex);
        }

        // TC-07 mutant (test only): a hold that disarms the off-tick guard.
        if (MutantUnnoteTickingWhileHeldForTest && change.Current == RunState.Paused)
        {
            UnnoteTicking();
        }

        try
        {
            OnRunStateChanged?.Invoke(this, change);
        }
        catch (Exception ex)
        {
            LogRunStateHandlerFailed(ex);
        }
    }

    /// <summary>TC-07's mutant: a hold that calls UnnoteTicking (disarming TickWriteGuard and public WriteTickFence's refusal). Tests only.</summary>
    internal bool MutantUnnoteTickingWhileHeldForTest { get; set; }

    /// <summary>
    /// The hold as just decided, under the scheduler's lock (review 3): the ingress refuses <see cref="CommandWhileHeld.Reject"/> commands from that
    /// instant, not from the asynchronous event delivery — a command arriving in between used to be queued, then refused PAUSED by a running engine after
    /// a Resume. One volatile store.
    /// </summary>
    private void OnHoldDecided(bool held)
    {
        var ingress = _subscriptionsRuntime?.Ingress;
        if (ingress != null)
        {
            ingress.Held = held;
        }
    }

    /// <summary>
    /// Tells replication's send pumps of a hold or a resume (#1695, design Runtime/17 §6.2). Raised after the held tick's frames are published, so a link's
    /// <c>PAUSED</c> keepalive never overtakes the tick it names; the pumps tell every link once per transition. (The ingress flag is set at decision
    /// time, by <see cref="OnHoldDecided"/>.)
    /// </summary>
    private void TellReplication(RunStateChange change)
    {
        var subscriptions = _subscriptionsRuntime;
        if (subscriptions == null)
        {
            return;
        }

        // Transitions are delivered in the order they were decided, but after it: a delivered Paused may already have been followed by a Resume that is
        // still queued. Replication follows the LIVE state — a transition the engine has since left is skipped, and the one that left it, delivered next,
        // settles it — so a link is never told "held" while the engine runs, nor the reverse.
        if (Scheduler.RunState != change.Current)
        {
            return;
        }

        switch (change.Current)
        {
            case RunState.Paused:
                // RunStateChange.TickNumber is the next tick to run: the held tick, the last one published, is one less.
                subscriptions.NotifyHoldChanged(true, change.TickNumber - 1);
                break;
            case RunState.Running:
                subscriptions.NotifyHoldChanged(false, change.TickNumber);
                break;
        }
    }

    /// <summary>A time-scale change: logged and traced.</summary>
    private void OnSchedulerTimeScaleChanged(double scale, ControlSource source)
    {
        var state = Scheduler.RunState;
        LogTimeScaleChanged(scale, state);
        TyphonEvent.EmitRuntimeControl((byte)RuntimeControlAction.SetScale, (byte)state, (byte)source, 0, scale);
    }

    /// <summary>What a transition was, for its trace record.</summary>
    internal static RuntimeControlAction ActionOf(RunStateChange change) => change.Current switch
    {
        _ when change.Previous == RunState.NotStarted => RuntimeControlAction.Start,
        RunState.Paused => change.Source == ControlSource.Engine ? RuntimeControlAction.HoldReached : RuntimeControlAction.Pause,
        RunState.Stepping => RuntimeControlAction.Step,
        RunState.Running => RuntimeControlAction.Resume,
        RunState.Stopped => RuntimeControlAction.Stop,
        RunState.Faulted => RuntimeControlAction.Fault,
        _ => RuntimeControlAction.Pause,
    };
}
