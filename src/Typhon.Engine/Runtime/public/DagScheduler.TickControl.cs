using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Typhon.Engine.Internals;

namespace Typhon.Engine;

/// <summary>
/// Tick control (#1695, design Runtime/17 §4): a reversible hold on the drain gate <see cref="StopTicksAndDrain"/> already uses, stepping out of it, and a
/// running step that holds after N ticks.
/// </summary>
/// <remarks>
/// <para><b>The gate.</b> A tick starts in <see cref="ExecuteCallbacks"/> by writing <c>_tickExecuting = 1</c> with a full fence and then reading the hold;
/// the control side writes the hold with a full fence and then reads <c>_tickExecuting</c> (Dekker, exactly as <c>_ticksStopped</c>). So a tick either sees
/// the hold at its entry and does not run, or the control side sees it in flight and leaves the transition to its end. <c>_held</c> is separate from
/// <c>_ticksStopped</c>, so a terminal stop can never be undone by a resume (TC-03).</para>
/// <para><b>The lock.</b> <c>_holdLock</c> serialises the control side and guards the step waiters. The timer thread takes it only when a hold is in play —
/// a tick that ends a hold, a stepped tick, the first tick after a <c>Step</c> call — never on a running tick with nothing to decide: there the cost is two
/// volatile reads at the tick's end. Nothing blocks while holding it, events and task completions run after it is released, and it is never held across
/// a drain. It is what makes "a resume mid-tick wins" exact: the hold a running step reaches is decided under it, against the current <c>_holdAtTick</c>,
/// which a resume clears under it — a read of <c>_controlGen</c> followed by a CAS would leave a window between the two.</para>
/// <para><b>Ordering (x64 and arm64).</b> Every control-side write of the hold state is an <c>Interlocked</c> operation or a volatile store made before the
/// <c>Interlocked.Increment</c> of <c>_controlGen</c>; the timer thread samples <c>_controlGen</c> with an acquire load before it reads that state
/// (<see cref="GetNextTick"/>) and compares it on every wait iteration (<see cref="ShouldAbandonWait"/>), so a change made after the sample abandons the
/// wait and one made before it is seen. Every generation bump lands the next <see cref="GetNextTick"/> on a branch that does not advance the metronome —
/// held, rebased, or unpaced — so a re-asked target is never advanced twice.</para>
/// </remarks>
public sealed partial class DagScheduler
{
    // ═══════════════════════════════════════════════════════════════
    // State
    // ═══════════════════════════════════════════════════════════════

    private readonly Lock _holdLock = new();

    // 1 while held: no Normal tick starts. Written by the control side (Interlocked, under _holdLock) and by the timer thread at a running step's boundary
    // (Interlocked, under _holdLock); read lock-free by the timer thread at tick entry and in GetNextTick.
    private int _held;

    // Bumped (Interlocked) by every control action, after its state writes. The timer thread samples it in GetNextTick and abandons a wait when it moves.
    private int _controlGen;

    // The hold generation (TC-06): bumped, under _holdLock, by every call that creates, changes the ownership of, or releases a hold or a pending running
    // step's hold — RequestHold, Release (the lease's included), StepTicks (both branches), the StartPaused hold — and by nothing else: NOT by a scale
    // change (which moves _controlGen, to abandon waits, but leaves every hold as it was), and NOT by the boundary that applies a running step's hold
    // (which must keep the generation StepTicks returned). A lease compares against it, so the generation it recorded stays valid exactly as long as the
    // hold it names is the one in place. Written under the lock with a release store; read off it with an acquire load.
    private int _holdGen;

    // Set (under _holdLock) after every change of _held or _runState, so a Pause waiting for Paused sleeps on it instead of polling with Sleep(1).
    // Spin count 0: a waiter is woken at most once per transition.
    private readonly ManualResetEventSlim _holdSignal = new(false, 0);

    // The number of the last tick that DECIDED to run (written at its entry, after its step was consumed), -1 before any. Unlike _tickExecuting, a tick
    // that bails out at its entry never sets it; unlike a running flag cleared at the tick's end, it has no window where the counter is already
    // incremented and the tick still reads as in flight (review 4). Timer thread writes; Release reads it under _holdLock.
    private long _lastRunTick = -1;

    /// <summary>Test seam (review 4): on the timer thread right after a tick incremented the tick counter, before its end. Null outside tests.</summary>
    internal Action TickCountedProbe;

    /// <summary>
    /// Called under <c>_holdLock</c> with the hold as just decided (held, stepping, or released), so a consumer that must act on the decision itself — the
    /// ingress refusing <see cref="CommandWhileHeld.Reject"/> commands — does not wait for the asynchronous event delivery. Must only publish (a
    /// volatile store): it runs under the lock. Set by the runtime.
    /// </summary>
    internal Action<bool> HoldDecidedCallback;

    /// <summary>Test seams (review 3): around each poll of a Pause waiting for Paused, and on the timer thread right after a stepped tick consumed its
    /// step. Null outside tests.</summary>
    internal Action HoldPollProbe;

    /// <inheritdoc cref="HoldPollProbe"/>
    internal Action HoldEvaluatedProbe;

    /// <inheritdoc cref="HoldPollProbe"/>
    internal Action SteppedTickProbe;

    /// <summary>TC-01's mutant: the Hold loop completes the transition itself, as before review 3. Tests only.</summary>
    internal bool MutantHoldCompletesTransitionForTest;

    /// <summary>TC-02's mutant: a re-asked GetNextTick advances again. Tests only.</summary>
    internal bool MutantReAskAdvancesForTest;

    /// <summary>Publishes a hold decision: wakes a waiting Pause and tells <see cref="HoldDecidedCallback"/>. Under <c>_holdLock</c>; never blocks.</summary>
    private void SignalHoldLocked()
    {
        _holdSignal.Set();
        HoldDecidedCallback?.Invoke(Volatile.Read(ref _held) != 0);
    }

    // Ticks a Step out of a hold still has to run. Added and zeroed under _holdLock; decremented lock-free by the timer thread with a CAS at tick entry.
    private int _stepBudget;

    // The tick a running Step holds before (0 = none): ticks numbered below it run, then the engine holds. Written under _holdLock; read volatile.
    private long _holdAtTick;

    // The stored, non-terminal RunState (NotStarted, Running, Paused, Stepping); Stopped and Faulted are derived, never stored. Written under _holdLock.
    private int _runState;

    // 1 while a step waiter has not been stamped with the first tick that started after its call. Set under _holdLock; the timer thread reads it at every
    // tick entry and, when set, stamps the waiters and folds a running Step's ticks into _holdAtTick, under _holdLock.
    private int _unstampedWaiters;

    // 1 once the engine reached Paused since the last tick started: the next tick is HeldBefore. Set under _holdLock; consumed by the timer thread.
    private int _pausedSinceLastTick;

    // A Pause the control side could not complete because a tick was in flight: whoever reaches Paused reports this source. Under _holdLock.
    private bool _pauseRequested;
    private ControlSource _pauseRequestSource;

    // Who created the hold now in place (lease release, TC-06). Under _holdLock.
    private ControlSource _holdSource;

    // Who asked for the running step whose hold _holdAtTick describes. Under _holdLock.
    private ControlSource _holdAtSource;

    private readonly List<StepWaiter> _stepWaiters = [];

    // The wall interval between ticks at the current time scale, in Stopwatch ticks, before the overload multiplier: base / scale, or 0 for unpaced.
    // Written under _holdLock (volatile, before the generation bump); read volatile by GetNextTick.
    private long _scaledIntervalTicks;

    // The requested time scale, as the bits of a double (volatile-readable from any thread). 1.0 until set.
    private long _timeScaleBits = BitConverter.DoubleToInt64Bits(1.0);

    private int _stoppedNotified;

    // Timer thread only.
    private int _waitGen;
    private TickKind _tickKind;
    private bool _tickHoldsAfter;
    private bool _tickHeldBefore;
    private long _tickWallDeltaTicks;
    private long _lastTickStartTimestamp;

    /// <summary>A pending <c>Step</c> call.</summary>
    private sealed class StepWaiter
    {
        public readonly TaskCompletionSource<StepResult> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // The first tick that started after the call; -1 until the timer thread stamps it.
        public long FirstTick = -1;

        // A Step while Running: its ticks, not yet folded into _holdAtTick (that happens when the waiter is stamped). 0 for a Step out of a hold.
        public int RunTicks;

        public bool Preempted;

        // How many ticks the call asked for: a step a pause caught during its last tick ran them all and holds as it promised, so it was not preempted.
        public int Requested;

        // A resume took the step's hold away: preempted even when every tick ran, since the engine runs on.
        public bool Released;

        // What dropped a tick this step was waiting for (#1819): the step faults with it at the boundary.
        public Exception Dropped;
    }

    /// <summary>Raised after every run-state transition, on the thread that completed it — possibly the timer thread. Set by the runtime.</summary>
    internal Action<RunStateChange> RunStateChangedCallback;

    // ═══════════════════════════════════════════════════════════════
    // Reads
    // ═══════════════════════════════════════════════════════════════

    /// <summary>The run state. Faulted wins over Stopped; both are derived from the latches, never stored.</summary>
    internal RunState RunState
    {
        get
        {
            if (IsTickAborted || IsFenceFailed)
            {
                return RunState.Faulted;
            }
            if (Volatile.Read(ref _ticksStopped) != 0 || Volatile.Read(ref _workerShutdown) != 0)
            {
                return RunState.Stopped;
            }
            return (RunState)Volatile.Read(ref _runState);
        }
    }

    /// <summary>Stopped (graceful or fatal: <c>FatalStop</c> sets only <c>_workerShutdown</c>) or faulted: no tick runs again, whatever is asked
    /// (TC-03).</summary>
    private bool IsTerminalState =>
        IsTickAborted || IsFenceFailed || Volatile.Read(ref _ticksStopped) != 0 || Volatile.Read(ref _workerShutdown) != 0;

    /// <summary>Whether the calling thread is inside a tick — the timer thread, a system, a serial point — where waiting for the tick would wait on
    /// itself.</summary>
    internal bool IsInTick => IsOnTimerThread || DagThread.InDag;

    /// <summary>The requested time scale: (0, MaxTimeScale], or <see cref="double.PositiveInfinity"/> for unpaced.</summary>
    internal double TimeScale => BitConverter.Int64BitsToDouble(Volatile.Read(ref _timeScaleBits));

    /// <summary>Ticks a step still has to run: the budget out of a hold, or the ticks before a running step's hold. Racy by design (telemetry).</summary>
    internal int StepsPending
    {
        get
        {
            var budget = Volatile.Read(ref _stepBudget);
            if (budget > 0)
            {
                return budget;
            }
            var holdAt = Volatile.Read(ref _holdAtTick);
            return holdAt == 0 ? 0 : (int)Math.Clamp(holdAt - Volatile.Read(ref _currentTickNumber), 0, int.MaxValue);
        }
    }

    /// <summary>Raised after every time-scale change, on the calling thread, with the new scale. Set by the runtime (telemetry).</summary>
    internal Action<double, ControlSource> TimeScaleChangedCallback;

    /// <summary>Whether ticks run back-to-back (time scale +∞).</summary>
    internal bool IsUnpaced => Volatile.Read(ref _scaledIntervalTicks) == 0;

    /// <summary>The control generation: every control call moves it, a scale change included; it abandons waits (TC-02). A lease compares the
    /// <see cref="HoldGeneration"/> instead (TC-06).</summary>
    internal int ControlGeneration => Volatile.Read(ref _controlGen);

    /// <summary>The hold generation a lease compares against (TC-06); see <c>_holdGen</c>.</summary>
    internal int HoldGeneration => Volatile.Read(ref _holdGen);

    /// <summary>Bumps the hold generation and returns it. Under <c>_holdLock</c>.</summary>
    private int BumpHoldGenerationLocked()
    {
        var g = _holdGen + 1;
        Volatile.Write(ref _holdGen, g);
        return g;
    }

    /// <summary>Whether a running step's hold is pending: placed (<c>_holdAtTick</c>) or not yet stamped. Under <c>_holdLock</c>.</summary>
    private bool RunStepPendingLocked()
    {
        if (Volatile.Read(ref _holdAtTick) != 0)
        {
            return true;
        }
        foreach (var w in _stepWaiters)
        {
            if (w.RunTicks > 0)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Who owns the hold in place, or the pending running step's hold; null when there is neither. Under <c>_holdLock</c>. Ownership is sticky for the
    /// application: an Application Pause or Step takes it, a Remote one never takes it from the application (TC-06).
    /// </summary>
    private ControlSource? HoldOwnerLocked() =>
        Volatile.Read(ref _held) != 0 ? _holdSource : RunStepPendingLocked() ? _holdAtSource : null;

    /// <summary>
    /// Whether the hold in place, or the pending running step's hold, is owned by <paramref name="source"/> under <paramref name="generation"/> — exactly
    /// the condition <see cref="ReleaseIfHoldUnchanged"/> releases on (TC-06), read without acting on it. Takes <c>_holdLock</c>.
    /// </summary>
    internal bool IsHoldOwnedBy(ControlSource source, int generation)
    {
        lock (_holdLock)
        {
            return HoldOwnerLocked() == source && _holdGen == generation;
        }
    }

    /// <summary>The kind of the tick in flight. Timer thread only, inside a tick.</summary>
    internal TickKind CurrentTickKind => _tickKind;

    /// <summary>Whether the engine holds after the tick in flight, as decided at its start. Timer thread only, inside a tick.</summary>
    internal bool CurrentTickHoldsAfter => _tickHoldsAfter;

    /// <summary>Whether the engine was Paused between the previous tick and the one in flight. Timer thread only, inside a tick.</summary>
    internal bool CurrentTickHeldBefore => _tickHeldBefore;

    /// <summary>Stopwatch ticks from the previous tick's start to this one's, held span included; 0 on the first tick. Timer thread only, inside a
    /// tick.</summary>
    internal long CurrentTickWallDeltaTicks => _tickWallDeltaTicks;

    // ═══════════════════════════════════════════════════════════════
    // Timer-loop hooks
    // ═══════════════════════════════════════════════════════════════

    /// <inheritdoc />
    /// <remarks>A control action bumped the generation since the target was taken: abandon the wait and ask again. One volatile read.</remarks>
    protected override bool ShouldAbandonWait() => Volatile.Read(ref _controlGen) != _waitGen;

    /// <inheritdoc />
    /// <remarks>
    /// Infinite: every way out of the idle wait wakes it — a control action calls <see cref="HighResolutionTimerServiceBase.WakeIdle"/>, a stop sets the
    /// event — so a held engine parks instead of polling every 100 ms. Terminal states never leave idle but through the stop.
    /// </remarks>
    protected override int IdleWaitMs => Timeout.Infinite;

    // ═══════════════════════════════════════════════════════════════
    // Control side
    // ═══════════════════════════════════════════════════════════════

    /// <summary>Requests a hold without waiting for the tick in flight. Never blocks; any thread.</summary>
    /// <returns><see cref="PauseOutcome.Held"/> when no tick is in flight (or before Start), <see cref="PauseOutcome.Requested"/> when one is,
    /// <see cref="PauseOutcome.Terminal"/> when stopped or faulted.</returns>
    internal PauseOutcome RequestHold(ControlSource source) => RequestHold(source, out _);

    /// <summary>
    /// <see cref="RequestHold(ControlSource)"/>, also returning the hold generation the hold was created under — captured under the same lock, so a
    /// lease that records it cannot confuse its own hold with a later control call (TC-06).
    /// </summary>
    internal PauseOutcome RequestHold(ControlSource source, out int generation)
    {
        PauseOutcome outcome;
        StepCompletion done = default;
        lock (_holdLock)
        {
            if (IsTerminalState)
            {
                generation = Volatile.Read(ref _holdGen);
                return PauseOutcome.Terminal;
            }

            // Ownership before anything is cleared: a Remote pause never converts the application's hold, nor its pending running step, into a remote one.
            var owner = source != ControlSource.Application && HoldOwnerLocked() == ControlSource.Application ? ControlSource.Application : source;

            // The hold first, with a full fence, then the read of _tickExecuting below: the Dekker pair with ExecuteCallbacks' entry.
            Interlocked.Exchange(ref _held, 1);
            Interlocked.Exchange(ref _stepBudget, 0);
            Volatile.Write(ref _holdAtTick, 0);
            foreach (var w in _stepWaiters)
            {
                w.Preempted = true;
                w.RunTicks = 0;
            }
            _holdSource = owner;
            _pauseRequested = true;
            _pauseRequestSource = source;
            Interlocked.Increment(ref _controlGen);
            generation = BumpHoldGenerationLocked();

            if ((RunState)_runState != RunState.NotStarted && Volatile.Read(ref _tickExecuting) == 0)
            {
                TryReachPausedLocked(ref done);
            }
            else if ((RunState)_runState == RunState.NotStarted && _stepWaiters.Count > 0)
            {
                // Steps made before Start, preempted before Start: no tick is coming for them and Start enters Paused directly, so they complete here.
                done = new StepCompletion(new List<StepWaiter>(_stepWaiters), Volatile.Read(ref _currentTickNumber) - 1);
                _stepWaiters.Clear();
                Volatile.Write(ref _unstampedWaiters, 0);
            }

            var state = (RunState)_runState;
            outcome = state is RunState.NotStarted or RunState.Paused ? PauseOutcome.Held : PauseOutcome.Requested;
            SignalHoldLocked();
        }

        WakeIdle();
        DrainEvents();
        done.Complete();
        return outcome;
    }

    /// <summary>Holds and, off the tick, waits until the engine reaches Paused. See <see cref="TyphonRuntime.Pause(TimeSpan)"/>.</summary>
    internal PauseOutcome Hold(TimeSpan timeout, ControlSource source) => Hold(timeout, source, out _);

    /// <summary><see cref="Hold(TimeSpan, ControlSource)"/>, also returning the generation the hold was created under (see the RequestHold overload).</summary>
    internal PauseOutcome Hold(TimeSpan timeout, ControlSource source, out int generation)
    {
        var outcome = RequestHold(source, out generation);
        if (outcome != PauseOutcome.Requested)
        {
            return outcome;
        }

        // TC-05: inside a tick the wait would be for the caller's own tick; in an off-tick handler it would stall the receive thread for a tick.
        if (IsInTick || OffTickHandlerScope.Active)
        {
            return PauseOutcome.Requested;
        }

        // Wait until Paused is reached. With the hold set no Normal tick starts after the one in flight; a Step queued meanwhile runs its stepped ticks
        // first (the engine is held throughout, Stepping) and the hold completes after them. A Resume preempts the wait.
        //
        // This loop only OBSERVES. It never completes the transition itself (review 3): it would decide from a _tickExecuting read made before it took the
        // lock, while the timer thread — which consumes a step without the lock — could meanwhile start the last stepped tick, and Paused would be reported
        // with that tick in flight (TC-01, TC-07). The transition is always completed by someone who knows: RequestHold when its Dekker read found no tick
        // in flight, or the timer thread at the end of the tick it saw the hold in.
        var infinite = timeout == default || timeout == Timeout.InfiniteTimeSpan;
        var deadline = infinite ? long.MaxValue : Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            HoldPollProbe?.Invoke();
            lock (_holdLock)
            {
                if (IsTerminalState)
                {
                    outcome = PauseOutcome.Terminal;   // the drained tick may have been the one that aborted, or a stop raced the wait
                    break;
                }
                if (MutantHoldCompletesTransitionForTest)
                {
                    StepCompletion ignored = default;
                    TryReachPausedLocked(ref ignored);   // TC-01's mutant: the pre-review-3 loop, deciding from a stale read
                }
                if ((RunState)_runState == RunState.Paused)
                {
                    outcome = PauseOutcome.Held;
                    break;
                }
                if (Volatile.Read(ref _held) == 0)
                {
                    outcome = PauseOutcome.Requested;   // a Resume preempted the hold before it was reached
                    break;
                }
                _holdSignal.Reset();   // under the lock: any change after this sets it again, so the wait below cannot miss one
            }
            HoldEvaluatedProbe?.Invoke();

            var remaining = deadline == long.MaxValue ? long.MaxValue : deadline - Stopwatch.GetTimestamp();
            if (remaining <= 0)
            {
                outcome = PauseOutcome.TimedOut;
                break;
            }
            // Capped: a stop or a fault becomes terminal outside the lock, without a signal; the cap bounds how late the wait notices it.
            var waitMs = (int)Math.Min(10, Math.Max(1, remaining * 1000 / Stopwatch.Frequency));
            _holdSignal.Wait(waitMs);
        }

        DrainEvents();
        return outcome;
    }

    /// <summary>Releases the hold. See <see cref="TyphonRuntime.Resume()"/>.</summary>
    /// <returns><c>false</c> when stopped or faulted.</returns>
    internal bool Release(ControlSource source) => Release(source, null, 0);

    /// <summary>Releases the hold; with <paramref name="requireHeldBy"/>, only when the hold in place was created by that source under
    /// <paramref name="requireGeneration"/> — checked under the same lock as the release, so nothing can slip between the two.</summary>
    private bool Release(ControlSource source, ControlSource? requireHeldBy, int requireGeneration)
    {
        StepCompletion done = default;
        lock (_holdLock)
        {
            if (IsTerminalState)
            {
                return false;
            }

            // The lease's condition (TC-06): the hold in place — or, while running, the pending running step's hold, which the lease must be able to
            // cancel before it lands (it would otherwise be reached later and never released) — is owned by requireHeldBy, under the generation it was
            // created with. Release below then clears both.
            if (requireHeldBy is { } heldBy && (HoldOwnerLocked() != heldBy || _holdGen != requireGeneration))
            {
                return false;
            }

            var wasHeld = Interlocked.Exchange(ref _held, 0) != 0;
            Volatile.Write(ref _holdAtTick, 0);
            Interlocked.Exchange(ref _stepBudget, 0);
            _pauseRequested = false;

            // The last tick a preempted step ran is the last tick that decided to run — a stepped tick still in flight finishes and counts. Read from
            // the number recorded at its entry, not from the counter, which the tick increments before it ends (review 4); a tick that bails out at its
            // entry (held, no step left) records nothing. Bound: a tick that decides to run right after this read still runs, uncounted in the preempted
            // steps' results.
            var last = Volatile.Read(ref _lastRunTick);
            if (_stepWaiters.Count > 0)
            {
                foreach (var w in _stepWaiters)
                {
                    w.Released = true;
                }
                done = new StepCompletion(new List<StepWaiter>(_stepWaiters), last);
                _stepWaiters.Clear();
            }
            Volatile.Write(ref _unstampedWaiters, 0);

            // The bump below must land GetNextTick on a branch that does not advance. Out of a REACHED hold (Paused, Stepping) the first tick starts now
            // (G3); out of a pause still pending (held, Running, the tick in flight) the engine never stopped, so the phase is kept — rebasing to now there
            // let repeated RequestPause/Resume mid-tick compress the periods.
            var cur = (RunState)_runState;
            RaiseRebase(wasHeld && cur is RunState.Paused or RunState.Stepping ? RebaseToNow : RebaseKeepPhase);
            Interlocked.Increment(ref _controlGen);
            BumpHoldGenerationLocked();

            if (cur is RunState.Paused or RunState.Stepping)
            {
                Volatile.Write(ref _runState, (int)RunState.Running);
                EnqueueChangeLocked(new RunStateChange(cur, RunState.Running, last + 1, source));
            }
            SignalHoldLocked();
        }

        WakeIdle();
        DrainEvents();
        done.Complete();
        return true;
    }

    /// <summary>Test seam under <c>_holdLock</c>: could a timer thread consuming the new budget immediately see a waiter to stamp?</summary>
    internal Action<bool> StepBudgetPublishedProbe;

    private void PublishStepBudgetLocked(int ticks)
    {
        // Saturating: two steps whose sum passes int.MaxValue wrapped to a negative budget, which runs no tick and never reaches Paused. The timer thread
        // decrements without the lock, hence the CAS.
        int budget;
        do
        {
            budget = Volatile.Read(ref _stepBudget);
        }
        while (Interlocked.CompareExchange(ref _stepBudget, (int)Math.Min((long)budget + ticks, int.MaxValue), budget) != budget);
        StepBudgetPublishedProbe?.Invoke(Volatile.Read(ref _unstampedWaiters) != 0);
    }

    /// <summary>Runs <paramref name="ticks"/> ticks, then holds. See <see cref="TyphonRuntime.Step(int)"/>.</summary>
    internal Task<StepResult> StepTicks(int ticks, ControlSource source) => StepTicks(ticks, source, out _);

    /// <summary>
    /// <see cref="StepTicks(int, ControlSource)"/>, also returning the hold generation the step was set up under — captured in the same critical
    /// section, so a lease recording it after a remote Step while running holds exactly the generation the resulting hold will carry (the boundary that
    /// applies the hold does not bump it), and no other control call can slip between the two (TC-06).
    /// </summary>
    internal Task<StepResult> StepTicks(int ticks, ControlSource source, out int generation)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ticks, 1);

        StepWaiter waiter;
        lock (_holdLock)
        {
            if (IsTerminalState)
            {
                generation = Volatile.Read(ref _holdGen);
                return Task.FromException<StepResult>(new InvalidOperationException(
                    "The runtime is stopped or faulted: it runs no more ticks, so it cannot step."));
            }

            waiter = new StepWaiter { Requested = ticks };
            var cur = (RunState)_runState;

            // StartPaused is a hold from the outset: a Step before Start steps out of it, it does not set a running step's hold (which Start's own hold
            // would then strand).
            if (cur == RunState.NotStarted && _options.StartPaused)
            {
                Interlocked.Exchange(ref _held, 1);
                _holdSource = ControlSource.Application;
            }

            var held = Volatile.Read(ref _held) != 0;
            if (held)
            {
                // Out of a hold: unpaced, back-to-back (DEC-5). Budgets add. Paused, or Running with a pause still pending (the hold set, the tick in
                // flight not yet finished), becomes Stepping: the stepped ticks run held. An application step takes the hold (out of a remote pause
                // too); a remote step leaves its owner as it was.
                if (source == ControlSource.Application)
                {
                    _holdSource = ControlSource.Application;
                }
                if (cur is RunState.Paused or RunState.Running)
                {
                    Volatile.Write(ref _runState, (int)RunState.Stepping);
                    _pauseRequested = false;   // a pending pause is now a step: its Paused is the step's boundary (HoldReached)
                    EnqueueChangeLocked(new RunStateChange(cur, RunState.Stepping, Volatile.Read(ref _currentTickNumber), source));
                }
            }
            else
            {
                // While running: N paced ticks that START after this call, then hold. Which tick is the first is decided by the timer thread at that tick's
                // entry (StampWaiters), so the tick in flight, already past its entry, is never counted.
                // Budgets add, and so does ownership: an application step takes the pending step's hold, a remote one never takes it from the
                // application.
                if (source == ControlSource.Application || !RunStepPendingLocked() || _holdAtSource != ControlSource.Application)
                {
                    _holdAtSource = source;
                }
                waiter.RunTicks = ticks;
                RaiseRebase(RebaseKeepPhase);   // the bump below must not land GetNextTick on its advancing branch
            }

            _stepWaiters.Add(waiter);
            Volatile.Write(ref _unstampedWaiters, 1);
            if (held)
            {
                // The timer can consume the budget and check _unstampedWaiters without taking _holdLock. Publish the waiter first so even
                // an immediate tick enters StampWaiters and counts towards this step (#1802).
                PublishStepBudgetLocked(ticks);
            }
            Interlocked.Increment(ref _controlGen);
            generation = BumpHoldGenerationLocked();
            SignalHoldLocked();
        }

        WakeIdle();
        StepWakeProbe?.Invoke();
        DrainEvents();
        return waiter.Completion.Task;
    }

    /// <summary>
    /// Sets the time scale (#1695, design Runtime/17 §5): the wall interval becomes <c>base × multiplier / scale</c>, effective at the next tick — the wait
    /// for the old target is abandoned and the metronome is rebased keeping its phase, so no debt crosses the change (TC-02). While held it is stored and
    /// applies on resume. Accepted and inert once terminal. The runtime validates the value; the interval is clamped here so no value can overflow it.
    /// </summary>
    internal void SetTimeScale(double scale) => SetTimeScale(scale, ControlSource.Application);

    /// <summary>
    /// <see cref="SetTimeScale(double)"/> on behalf of <paramref name="source"/>, which its trace record and log carry. It moves <c>_controlGen</c> (the
    /// wait for the old target is abandoned) and never the hold generation: a scale change leaves every hold as it was, so a lease needs no re-record.
    /// </summary>
    internal void SetTimeScale(double scale, ControlSource source)
    {
        var interval = double.IsPositiveInfinity(scale)
            ? 0L
            : (long)Math.Clamp(Math.Round(_tickIntervalTicks / scale), 1d, _tickIntervalTicks * MaxIntervalFactor);
        lock (_holdLock)
        {
            Volatile.Write(ref _scaledIntervalTicks, interval);
            Volatile.Write(ref _timeScaleBits, BitConverter.DoubleToInt64Bits(scale));
            RaiseRebase(RebaseKeepPhase);
            Interlocked.Increment(ref _controlGen);
            _events.Enqueue(new PendingEvent { Kind = PendingEventKind.Scale, Scale = scale, Source = source });
        }

        WakeIdle();
        DrainEvents();
    }

    // The largest wall interval, in base intervals, whatever scale an internal caller passes: keeps interval × multiplier far from long overflow.
    private const double MaxIntervalFactor = 1_000_000d;

    /// <summary>
    /// The lease's release (TC-06): resumes only when the hold in place was created by <paramref name="heldBy"/> and nothing has changed it since
    /// <paramref name="generation"/>. An application's pause is never released by a lease.
    /// </summary>
    internal bool ReleaseIfHoldUnchanged(ControlSource heldBy, int generation) => Release(ControlSource.Lease, heldBy, generation);

    /// <summary>Cancels every pending step: the runtime stopped (Shutdown, FatalStop, Dispose).</summary>
    internal void CancelStepWaiters()
    {
        List<StepWaiter> pending;
        lock (_holdLock)
        {
            if (_stepWaiters.Count == 0)
            {
                return;
            }
            pending = [.. _stepWaiters];
            _stepWaiters.Clear();
            Volatile.Write(ref _unstampedWaiters, 0);
        }

        foreach (var w in pending)
        {
            w.Completion.TrySetCanceled();
        }
    }

    /// <summary>Faults every pending step: a tick aborted or a fence failed, so the ticks they wait for will never run.</summary>
    internal void FaultStepWaiters(Exception reason)
    {
        List<StepWaiter> pending;
        lock (_holdLock)
        {
            if (_stepWaiters.Count == 0)
            {
                return;
            }
            pending = [.. _stepWaiters];
            _stepWaiters.Clear();
            Volatile.Write(ref _unstampedWaiters, 0);
        }

        var fault = new InvalidOperationException("A tick aborted or a fence failed: the runtime runs no more ticks, so this step cannot complete.", reason);
        foreach (var w in pending)
        {
            w.Completion.TrySetException(fault);
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // Ordered delivery
    // ═══════════════════════════════════════════════════════════════

    /// <summary>What the delivery queue carries: a transition or a time-scale change.</summary>
    /// <remarks>
    /// Step completions are NOT queued. Completed inside the drain, a step task waited on the current drainer — possibly a user thread inside a user
    /// handler, which a handler waiting on <c>Step(1).Wait()</c> deadlocked (the timer thread queued the completion, saw the drain busy and returned) — and
    /// every step's latency included the slowest handler. They complete on the thread that decided them, right after its own delivery attempt
    /// (<see cref="StepCompletion"/>): TrySetResult never blocks (RunContinuationsAsynchronously).
    /// </remarks>
    private enum PendingEventKind : byte
    {
        Change,
        Scale,
    }

    private struct PendingEvent
    {
        public PendingEventKind Kind;
        public RunStateChange Change;
        public double Scale;
        public ControlSource Source;
    }

    /// <summary>Step tasks a transition completed, carried by the deciding thread out of the lock and completed after its own delivery attempt.</summary>
    private readonly struct StepCompletion
    {
        private readonly List<StepWaiter> _done;
        private readonly long _last;

        public StepCompletion(List<StepWaiter> done, long last)
        {
            _done = done;
            _last = last;
        }

        public void Complete() => DagScheduler.Complete(_done, _last);
    }

    // Events are enqueued under _holdLock, so the queue's order IS the order the transitions were decided in; one thread at a time drains it outside the
    // lock, so they are delivered in that order too. Without it, two transitions decided A then B on two threads could be delivered B then A.
    private readonly Queue<PendingEvent> _events = new();
    private bool _draining;          // under _holdLock: a thread is delivering
    private bool _deliveryEnabled;   // under _holdLock: off until the owner can take events (the runtime, after Start returns)

    private void EnqueueChangeLocked(RunStateChange change) => _events.Enqueue(new PendingEvent { Kind = PendingEventKind.Change, Change = change });


    /// <summary>Lets queued events be delivered, and delivers them. The runtime calls it once it can take a handler's calls (after Start returns).</summary>
    internal void EnableEventDelivery()
    {
        lock (_holdLock)
        {
            _deliveryEnabled = true;
        }

        DrainEvents();
    }

    /// <summary>
    /// Delivers queued events in order, outside the lock. Single drainer: a thread that finds another one delivering returns at once, and that one
    /// delivers what was queued meanwhile — so a handler calling back into the control API never recurses and never reorders.
    /// </summary>
    private void DrainEvents()
    {
        PendingEvent e;
        lock (_holdLock)
        {
            if (_draining || !_deliveryEnabled || _events.Count == 0)
            {
                return;
            }
            _draining = true;
            e = _events.Dequeue();
        }

        while (true)
        {
            Deliver(in e);
            lock (_holdLock)
            {
                if (_events.Count == 0)
                {
                    _draining = false;
                    return;
                }
                e = _events.Dequeue();
            }
        }
    }

    private void Deliver(in PendingEvent e)
    {
        try
        {
            switch (e.Kind)
            {
                case PendingEventKind.Change:
                    RunStateChangedCallback?.Invoke(e.Change);
                    break;
                case PendingEventKind.Scale:
                    TimeScaleChangedCallback?.Invoke(e.Scale, e.Source);
                    break;
            }
        }
        catch (Exception ex)
        {
            // The owner's callback guards its own parts (the runtime separates replication from the application's handler); what reaches here is a delivery
            // the owner did not guard.
            LogRunStateDeliveryFailed(ex);
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // Timer-thread side
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// The entry of a tick with a hold or an unstamped step in play: decides its kind, stamps the waiters it is the first tick of and records it as the last
    /// tick that decided to run, in one step to every control call. Timer thread, after <c>_tickExecuting</c> is set.
    /// </summary>
    /// <returns>False when held with no step left: the tick does not run.</returns>
    private bool TryEnterControlledTick(long tick, out TickKind kind)
    {
        lock (_holdLock)
        {
            kind = Volatile.Read(ref _held) != 0 ? TickKind.Stepped : TickKind.Normal;
            if (kind == TickKind.Stepped && !TryConsumeStep())
            {
                return false;
            }

            if (Volatile.Read(ref _unstampedWaiters) != 0)
            {
                StampWaiters(tick);   // the first tick after a Step call: it counts from here, and a running step's hold is placed
            }

            Volatile.Write(ref _lastRunTick, tick);
            return true;
        }
    }

    /// <summary>Takes one step from the budget, or reports there is none. Timer thread, at tick entry.</summary>
    private bool TryConsumeStep()
    {
        while (true)
        {
            var budget = Volatile.Read(ref _stepBudget);
            if (budget <= 0)
            {
                return false;
            }
            if (Interlocked.CompareExchange(ref _stepBudget, budget - 1, budget) == budget)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Stamps every unstamped waiter with <paramref name="tick"/>, the first tick that started after its call, and folds a running Step's ticks into
    /// <c>_holdAtTick</c> (budgets add). Timer thread, at the entry of the first tick after a Step call.
    /// </summary>
    private void StampWaiters(long tick)
    {
        lock (_holdLock)
        {
            var run = 0L;
            foreach (var w in _stepWaiters)
            {
                if (w.FirstTick < 0)
                {
                    w.FirstTick = tick;
                    run += w.RunTicks;
                    w.RunTicks = 0;
                }
            }

            if (run > 0 && Volatile.Read(ref _held) == 0)
            {
                var holdAt = Volatile.Read(ref _holdAtTick);
                Volatile.Write(ref _holdAtTick, (holdAt != 0 ? holdAt : tick) + run);
            }

            Volatile.Write(ref _unstampedWaiters, 0);
        }
    }

    /// <summary>Test seam: called by <see cref="StepTicks(int, ControlSource)"/> after it has woken the timer thread and before it delivers its
    /// transition. Null outside
    /// tests.</summary>
    internal Action StepWakeProbe;

    /// <summary>Test seam: called under <c>_holdLock</c> on the timer thread when a running step's hold has been decided and is about to be stored.</summary>
    internal Action HoldDecisionProbe;

    /// <summary>
    /// The end of a tick while a hold is in play: a running step reaching its tick holds the engine, and a hold whose ticks have all run reaches Paused.
    /// Timer thread, after <c>_tickExecuting</c> is released.
    /// </summary>
    private void OnHoldBoundary()
    {
        StepCompletion done = default;
        lock (_holdLock)
        {
            // Decided against the CURRENT _holdAtTick and stored under the lock a Resume clears it under: the decision and the store are one step to every
            // other control call, so a resume racing this tick's end wins (AC 1.17) — it either cleared _holdAtTick before this, or it waits and releases.
            var holdAt = Volatile.Read(ref _holdAtTick);
            if (Volatile.Read(ref _held) == 0 && holdAt != 0 && Volatile.Read(ref _currentTickNumber) >= holdAt
                && Volatile.Read(ref _unstampedWaiters) == 0 && !IsTerminalState)
            {
                HoldDecisionProbe?.Invoke();
                Interlocked.Exchange(ref _held, 1);
                Volatile.Write(ref _holdAtTick, 0);
                _holdSource = _holdAtSource;
            }

            TryReachPausedLocked(ref done);
            SignalHoldLocked();
        }

        DrainEvents();
        done.Complete();
    }

    /// <summary>
    /// Moves Running or Stepping to Paused when the engine is held with no step left — called by whoever observes the boundary (the control side when no
    /// tick is in flight, the timer thread at a tick's end, a Pause while it drains). Idempotent: the first caller wins. Never once terminal: a stepped or
    /// pause-pending tick that aborted has reported Faulted, and nothing follows Faulted. Under <c>_holdLock</c>; the transition and the completed steps
    /// are handed to the caller, which completes them after its own delivery attempt.
    /// </summary>
    private void TryReachPausedLocked(ref StepCompletion done)
    {
        var cur = (RunState)_runState;
        if (IsTerminalState || Volatile.Read(ref _held) == 0 || Volatile.Read(ref _stepBudget) != 0 || cur is not (RunState.Running or RunState.Stepping))
        {
            return;
        }

        Volatile.Write(ref _runState, (int)RunState.Paused);
        Volatile.Write(ref _pausedSinceLastTick, 1);
        var last = Volatile.Read(ref _currentTickNumber) - 1;
        var source = _pauseRequested ? _pauseRequestSource : ControlSource.Engine;
        _pauseRequested = false;
        EnqueueChangeLocked(new RunStateChange(cur, RunState.Paused, last + 1, source));
        if (_stepWaiters.Count > 0)
        {
            done = new StepCompletion(new List<StepWaiter>(_stepWaiters), last);
            _stepWaiters.Clear();
        }
        Volatile.Write(ref _unstampedWaiters, 0);
    }

    /// <summary>Completes step waiters at a boundary whose last executed tick is <paramref name="last"/>. Outside the lock, on the deciding thread.</summary>
    private static void Complete(List<StepWaiter> done, long last)
    {
        if (done == null)
        {
            return;
        }

        foreach (var w in done)
        {
            if (w.Dropped != null)
            {
                w.Completion.TrySetException(new InvalidOperationException(
                    "A tick could not start: something threw on the tick driver before any system ran (see the inner exception). The step stopped there and "
                  + "the runtime holds. Work already committed, by this tick's start or by earlier ticks of the step, stands.", w.Dropped));
                continue;
            }

            var first = w.FirstTick < 0 ? last + 1 : w.FirstTick;
            var executed = (int)Math.Clamp(last - first + 1, 0, int.MaxValue);
            w.Completion.TrySetResult(new StepResult(first, last, executed, w.Released || (w.Preempted && executed < w.Requested)));
        }
    }

    /// <summary>Raises the strongest of the pending rebase and <paramref name="kind"/>.</summary>
    private void RaiseRebase(int kind)
    {
        while (true)
        {
            var cur = Volatile.Read(ref _rebasePending);
            if (cur >= kind || Interlocked.CompareExchange(ref _rebasePending, kind, cur) == cur)
            {
                return;
            }
        }
    }

    /// <summary>The initial state at Start: Running, or Paused under <see cref="RuntimeOptions.StartPaused"/> or a Pause made before Start. Queued.</summary>
    private void EnterInitialRunState()
    {
        lock (_holdLock)
        {
            // StartPaused is the application's hold, whatever came before Start: a remote pause made before Start must not leave it Remote-owned, or a
            // lease could release the application's StartPaused hold (TC-06).
            if (_options.StartPaused)
            {
                Interlocked.Exchange(ref _held, 1);
                _holdSource = ControlSource.Application;
                BumpHoldGenerationLocked();
            }

            RunState to;
            if (Volatile.Read(ref _held) != 0)
            {
                to = Volatile.Read(ref _stepBudget) > 0 ? RunState.Stepping : RunState.Paused;
                if (to == RunState.Paused)
                {
                    Volatile.Write(ref _pausedSinceLastTick, 1);
                }
            }
            else
            {
                to = RunState.Running;
            }

            _pauseRequested = false;
            Volatile.Write(ref _runState, (int)to);
            SignalHoldLocked();
            EnqueueChangeLocked(new RunStateChange(RunState.NotStarted, to, Volatile.Read(ref _currentTickNumber), ControlSource.Application));
        }
    }

    /// <summary>
    /// The tick's start threw (#1819), so its systems do not run and a pending step can no longer run "exactly N ticks". The step stops, faults at this tick's
    /// boundary, and the engine holds, as the step promised — a step called during this very tick included: its ticks had not started, and will not. With no
    /// step pending a running engine carries on. Timer thread, inside the tick.
    /// </summary>
    /// <param name="reason">What was thrown.</param>
    /// <param name="counted">Whether the tick still ends and counts; false when it is dropped whole and its number runs again.</param>
    private void NoteTickDropped(Exception reason, bool counted)
    {
        if (IsTerminalState)
        {
            FaultStepWaiters(reason);   // no boundary completes them any more (TryReachPausedLocked)
            return;
        }

        lock (_holdLock)
        {
            if (!counted)
            {
                Volatile.Write(ref _lastRunTick, _currentTickNumber - 1);   // it did not run: a Resume must not report it as the last tick that did
            }

            if (_stepWaiters.Count == 0)
            {
                return;
            }

            foreach (var w in _stepWaiters)
            {
                w.Dropped = reason;
                w.RunTicks = 0;
            }

            Interlocked.Exchange(ref _stepBudget, 0);
            Volatile.Write(ref _holdAtTick, 0);
            Volatile.Write(ref _unstampedWaiters, 0);
            if (Interlocked.Exchange(ref _held, 1) == 0)
            {
                _holdSource = _holdAtSource;   // a running step's hold, reached early: same owner, same generation as at its own boundary (TC-06)
            }
        }
    }

    /// <summary>
    /// A tick aborted or a fence failed (the runtime's tick end, once): pending steps fault — their ticks will never run — and the transition to
    /// <see cref="RunState.Faulted"/> is reported. Timer thread.
    /// </summary>
    internal void NoteFaulted(Exception reason)
    {
        FaultStepWaiters(reason);
        lock (_holdLock)
        {
            var prev = (RunState)Volatile.Read(ref _runState);
            EnqueueChangeLocked(new RunStateChange(prev, RunState.Faulted, Volatile.Read(ref _currentTickNumber), ControlSource.Engine));
        }

        _holdSignal.Set();   // a Pause waiting for Paused learns the engine is terminal at once
        DrainEvents();
    }

    /// <summary>Once: the workers were told to stop. Cancels the pending steps and reports Stopped, unless the engine is Faulted (which wins).</summary>
    private void NoteStopped()
    {
        if (Interlocked.Exchange(ref _stoppedNotified, 1) != 0)
        {
            return;
        }

        CancelStepWaiters();
        lock (_holdLock)
        {
            var prev = (RunState)Volatile.Read(ref _runState);
            if (prev != RunState.NotStarted && !IsTickAborted && !IsFenceFailed)
            {
                EnqueueChangeLocked(new RunStateChange(prev, RunState.Stopped, Volatile.Read(ref _currentTickNumber), ControlSource.Application));
            }
        }

        _holdSignal.Set();   // a Pause waiting for Paused learns the engine is terminal at once
        DrainEvents();
    }
}
