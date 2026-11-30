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

    /// <summary>Stopped (graceful or fatal: <c>FatalStop</c> sets only <c>_workerShutdown</c>) or faulted: no tick runs again, whatever is asked (TC-03).</summary>
    private bool IsTerminalState =>
        IsTickAborted || IsFenceFailed || Volatile.Read(ref _ticksStopped) != 0 || Volatile.Read(ref _workerShutdown) != 0;

    /// <summary>Whether the calling thread is inside a tick — the timer thread, a system, a serial point — where waiting for the tick would wait on itself.</summary>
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
    internal Action<double> TimeScaleChangedCallback;

    /// <summary>Whether ticks run back-to-back (time scale +∞).</summary>
    internal bool IsUnpaced => Volatile.Read(ref _scaledIntervalTicks) == 0;

    /// <summary>The control generation; a lease compares it to the one its hold was created under (TC-06).</summary>
    internal int ControlGeneration => Volatile.Read(ref _controlGen);

    /// <summary>The kind of the tick in flight. Timer thread only, inside a tick.</summary>
    internal TickKind CurrentTickKind => _tickKind;

    /// <summary>Whether the engine holds after the tick in flight, as decided at its start. Timer thread only, inside a tick.</summary>
    internal bool CurrentTickHoldsAfter => _tickHoldsAfter;

    /// <summary>Whether the engine was Paused between the previous tick and the one in flight. Timer thread only, inside a tick.</summary>
    internal bool CurrentTickHeldBefore => _tickHeldBefore;

    /// <summary>Stopwatch ticks from the previous tick's start to this one's, held span included; 0 on the first tick. Timer thread only, inside a tick.</summary>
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
    internal PauseOutcome RequestHold(ControlSource source)
    {
        RunStateChange? change = null;
        List<StepWaiter> done = null;
        long last = 0;
        PauseOutcome outcome;
        lock (_holdLock)
        {
            if (IsTerminalState)
            {
                return PauseOutcome.Terminal;
            }

            // The hold first, with a full fence, then the read of _tickExecuting below: the Dekker pair with ExecuteCallbacks' entry.
            Interlocked.Exchange(ref _held, 1);
            Interlocked.Exchange(ref _stepBudget, 0);
            Volatile.Write(ref _holdAtTick, 0);
            foreach (var w in _stepWaiters)
            {
                w.Preempted = true;
                w.RunTicks = 0;
            }
            _holdSource = source;
            _pauseRequested = true;
            _pauseRequestSource = source;
            Interlocked.Increment(ref _controlGen);

            if ((RunState)_runState != RunState.NotStarted && Volatile.Read(ref _tickExecuting) == 0)
            {
                TryReachPausedLocked(ref change, ref done, ref last);
            }

            var state = (RunState)_runState;
            outcome = state is RunState.NotStarted or RunState.Paused ? PauseOutcome.Held : PauseOutcome.Requested;
        }

        WakeIdle();
        Complete(done, last);
        Raise(change);
        return outcome;
    }

    /// <summary>Holds and, off the tick, waits until no tick is in flight. See <see cref="TyphonRuntime.Pause(TimeSpan)"/>.</summary>
    internal PauseOutcome Hold(TimeSpan timeout, ControlSource source)
    {
        var outcome = RequestHold(source);
        if (outcome != PauseOutcome.Requested)
        {
            return outcome;
        }

        // TC-05: inside a tick the wait would be for the caller's own tick.
        if (IsInTick)
        {
            return PauseOutcome.Requested;
        }

        // The drain StopTicksAndDrain uses: with the hold set, no tick starts after the one in flight (or a stepped one already counted), so this ends.
        var infinite = timeout == default || timeout == Timeout.InfiniteTimeSpan;
        var deadline = infinite ? long.MaxValue : Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        var spin = new SpinWait();
        while (Volatile.Read(ref _tickExecuting) != 0)
        {
            if (Stopwatch.GetTimestamp() > deadline)
            {
                return PauseOutcome.TimedOut;
            }
            spin.SpinOnce();
        }

        RunStateChange? change = null;
        List<StepWaiter> done = null;
        long last = 0;
        lock (_holdLock)
        {
            // The drained tick may have been the one that aborted, or a stop may have raced the wait.
            if (IsTerminalState)
            {
                return PauseOutcome.Terminal;
            }
            TryReachPausedLocked(ref change, ref done, ref last);
            outcome = (RunState)_runState == RunState.Paused ? PauseOutcome.Held : PauseOutcome.Requested;
        }

        Complete(done, last);
        Raise(change);
        return outcome;
    }

    /// <summary>Releases the hold. See <see cref="TyphonRuntime.Resume()"/>.</summary>
    /// <returns><c>false</c> when stopped or faulted.</returns>
    internal bool Release(ControlSource source) => Release(source, null, 0);

    /// <summary>Releases the hold; with <paramref name="requireHeldBy"/>, only when the hold in place was created by that source under
    /// <paramref name="requireGeneration"/> — checked under the same lock as the release, so nothing can slip between the two.</summary>
    private bool Release(ControlSource source, ControlSource? requireHeldBy, int requireGeneration)
    {
        RunStateChange? change = null;
        List<StepWaiter> done = null;
        long last;
        lock (_holdLock)
        {
            if (IsTerminalState)
            {
                return false;
            }

            if (requireHeldBy is { } heldBy
                && (Volatile.Read(ref _held) == 0 || _holdSource != heldBy || Volatile.Read(ref _controlGen) != requireGeneration))
            {
                return false;
            }

            var wasHeld = Interlocked.Exchange(ref _held, 0) != 0;
            Volatile.Write(ref _holdAtTick, 0);
            Interlocked.Exchange(ref _stepBudget, 0);
            _pauseRequested = false;
            last = Volatile.Read(ref _currentTickNumber) - 1;
            if (_stepWaiters.Count > 0)
            {
                done = [.. _stepWaiters];
                _stepWaiters.Clear();
                foreach (var w in done)
                {
                    w.Preempted = true;
                }
            }
            Volatile.Write(ref _unstampedWaiters, 0);

            // The bump below must land GetNextTick on a branch that does not advance: out of a hold the first tick starts now (G3), otherwise the phase
            // is kept.
            RaiseRebase(wasHeld ? RebaseToNow : RebaseKeepPhase);
            Interlocked.Increment(ref _controlGen);

            var cur = (RunState)_runState;
            if (cur is RunState.Paused or RunState.Stepping)
            {
                Volatile.Write(ref _runState, (int)RunState.Running);
                change = new RunStateChange(cur, RunState.Running, last + 1, source);
            }
        }

        WakeIdle();
        Complete(done, last);
        Raise(change);
        return true;
    }

    /// <summary>Runs <paramref name="ticks"/> ticks, then holds. See <see cref="TyphonRuntime.Step(int)"/>.</summary>
    internal Task<StepResult> StepTicks(int ticks, ControlSource source)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ticks, 1);

        RunStateChange? change = null;
        StepWaiter waiter;
        lock (_holdLock)
        {
            if (IsTerminalState)
            {
                return Task.FromException<StepResult>(new InvalidOperationException(
                    "The runtime is stopped or faulted: it runs no more ticks, so it cannot step."));
            }

            waiter = new StepWaiter();
            var cur = (RunState)_runState;
            if (Volatile.Read(ref _held) != 0)
            {
                // Out of a hold: unpaced, back-to-back (DEC-5). Budgets add.
                Interlocked.Add(ref _stepBudget, ticks);
                if (cur == RunState.Paused)
                {
                    Volatile.Write(ref _runState, (int)RunState.Stepping);
                    _pauseRequested = false;
                    change = new RunStateChange(cur, RunState.Stepping, Volatile.Read(ref _currentTickNumber), source);
                }
            }
            else
            {
                // While running: N paced ticks that START after this call, then hold. Which tick is the first is decided by the timer thread at that tick's
                // entry (StampWaiters), so the tick in flight, already past its entry, is never counted.
                waiter.RunTicks = ticks;
                _holdAtSource = source;
                RaiseRebase(RebaseKeepPhase);   // the bump below must not land GetNextTick on its advancing branch
            }

            _stepWaiters.Add(waiter);
            Volatile.Write(ref _unstampedWaiters, 1);
            Interlocked.Increment(ref _controlGen);
        }

        WakeIdle();
        Raise(change);
        return waiter.Completion.Task;
    }

    /// <summary>
    /// Sets the time scale (#1695, design Runtime/17 §5): the wall interval becomes <c>base × multiplier / scale</c>, effective at the next tick — the wait
    /// for the old target is abandoned and the metronome is rebased keeping its phase, so no debt crosses the change (TC-02). While held it is stored and
    /// applies on resume. Accepted and inert once terminal. The caller validates the value.
    /// </summary>
    internal void SetTimeScale(double scale)
    {
        var interval = double.IsPositiveInfinity(scale) ? 0L : Math.Max(1L, (long)Math.Round(_tickIntervalTicks / scale));
        lock (_holdLock)
        {
            Volatile.Write(ref _scaledIntervalTicks, interval);
            Volatile.Write(ref _timeScaleBits, BitConverter.DoubleToInt64Bits(scale));
            RaiseRebase(RebaseKeepPhase);
            Interlocked.Increment(ref _controlGen);
        }

        WakeIdle();
        TimeScaleChangedCallback?.Invoke(scale);
    }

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
    // Timer-thread side
    // ═══════════════════════════════════════════════════════════════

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

    /// <summary>
    /// The end of a tick while a hold is in play: a running step reaching its tick holds the engine, and a hold whose ticks have all run reaches Paused.
    /// Timer thread, after <c>_tickExecuting</c> is released.
    /// </summary>
    private void OnHoldBoundary()
    {
        RunStateChange? change = null;
        List<StepWaiter> done = null;
        long last = 0;
        lock (_holdLock)
        {
            // Decided against the CURRENT _holdAtTick, under the lock a Resume clears it under: a resume racing this tick's end wins (AC 1.17).
            var holdAt = Volatile.Read(ref _holdAtTick);
            if (Volatile.Read(ref _held) == 0 && holdAt != 0 && Volatile.Read(ref _currentTickNumber) >= holdAt
                && Volatile.Read(ref _unstampedWaiters) == 0 && !IsTerminalState)
            {
                Interlocked.Exchange(ref _held, 1);
                Volatile.Write(ref _holdAtTick, 0);
                _holdSource = _holdAtSource;
            }

            TryReachPausedLocked(ref change, ref done, ref last);
        }

        Complete(done, last);
        Raise(change);
    }

    /// <summary>
    /// Moves Running or Stepping to Paused when the engine is held with no step left — called by whoever observes the boundary (the control side when no
    /// tick is in flight, the timer thread at a tick's end, a Pause after its drain). Idempotent: the first caller wins. Under <c>_holdLock</c>.
    /// </summary>
    private void TryReachPausedLocked(ref RunStateChange? change, ref List<StepWaiter> done, ref long last)
    {
        var cur = (RunState)_runState;
        if (Volatile.Read(ref _held) == 0 || Volatile.Read(ref _stepBudget) != 0 || cur is not (RunState.Running or RunState.Stepping))
        {
            return;
        }

        Volatile.Write(ref _runState, (int)RunState.Paused);
        Volatile.Write(ref _pausedSinceLastTick, 1);
        last = Volatile.Read(ref _currentTickNumber) - 1;
        var source = _pauseRequested ? _pauseRequestSource : ControlSource.Engine;
        _pauseRequested = false;
        change = new RunStateChange(cur, RunState.Paused, last + 1, source);
        if (_stepWaiters.Count > 0)
        {
            done = [.. _stepWaiters];
            _stepWaiters.Clear();
        }
        Volatile.Write(ref _unstampedWaiters, 0);
    }

    /// <summary>Completes step waiters at a boundary whose last executed tick is <paramref name="last"/>. Outside the lock.</summary>
    private static void Complete(List<StepWaiter> done, long last)
    {
        if (done == null)
        {
            return;
        }

        foreach (var w in done)
        {
            var first = w.FirstTick < 0 ? last + 1 : w.FirstTick;
            var executed = (int)Math.Clamp(last - first + 1, 0, int.MaxValue);
            w.Completion.TrySetResult(new StepResult(first, last, executed, w.Preempted));
        }
    }

    /// <summary>Raises a transition. Outside the lock; a throwing handler cannot reach the timer thread.</summary>
    private void Raise(RunStateChange? change)
    {
        if (change is not { } c)
        {
            return;
        }

        try
        {
            RunStateChangedCallback?.Invoke(c);
        }
        catch (Exception ex)
        {
            LogRunStateHandlerFailed(ex);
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

    /// <summary>The initial state at Start: Running, or Paused under <see cref="RuntimeOptions.StartPaused"/> or a Pause made before Start.</summary>
    private RunStateChange? EnterInitialRunState()
    {
        lock (_holdLock)
        {
            if (_options.StartPaused)
            {
                Interlocked.Exchange(ref _held, 1);
                _holdSource = ControlSource.Application;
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
            return new RunStateChange(RunState.NotStarted, to, Volatile.Read(ref _currentTickNumber), ControlSource.Application);
        }
    }

    /// <summary>
    /// A tick aborted or a fence failed (the runtime's tick end, once): pending steps fault — their ticks will never run — and the transition to
    /// <see cref="RunState.Faulted"/> is reported. Timer thread.
    /// </summary>
    internal void NoteFaulted(Exception reason)
    {
        FaultStepWaiters(reason);
        var prev = (RunState)Volatile.Read(ref _runState);
        Raise(new RunStateChange(prev, RunState.Faulted, Volatile.Read(ref _currentTickNumber), ControlSource.Engine));
    }

    /// <summary>Once: the workers were told to stop. Cancels the pending steps and reports Stopped, unless the engine is Faulted (which wins).</summary>
    private void NoteStopped()
    {
        if (Interlocked.Exchange(ref _stoppedNotified, 1) != 0)
        {
            return;
        }

        CancelStepWaiters();
        var prev = (RunState)Volatile.Read(ref _runState);
        if (prev != RunState.NotStarted && !IsTickAborted && !IsFenceFailed)
        {
            Raise(new RunStateChange(prev, RunState.Stopped, Volatile.Read(ref _currentTickNumber), ControlSource.Application));
        }
    }
}
