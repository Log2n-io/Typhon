using JetBrains.Annotations;
using System;
using System.Diagnostics;
using System.Threading;

namespace Typhon.Engine.Internals;

/// <summary>
/// Abstract base class for high-resolution periodic timers using a three-phase hybrid wait strategy (Sleep → Yield → Spin) on a dedicated background thread.
/// Self-calibrates across Windows, Linux, and macOS.
/// </summary>
/// <remarks>
/// Extends <see cref="ResourceNode"/> to participate in the resource tree (under the <c>Timer</c> root node). Implements <see cref="IMetricSource"/> to
/// expose timing metrics (tick count, timing error, missed ticks) to the resource graph.
/// <para/>
/// Derived classes provide the scheduling policy via two abstract methods:
/// <see cref="GetNextTick"/> determines when to wake, and
/// <see cref="ExecuteCallbacks"/> determines what to run.
/// The base class owns the wait loop, thread lifecycle, calibration, and timing metrics.
/// </remarks>
[PublicAPI]
public abstract class HighResolutionTimerServiceBase : ResourceNode, IMetricSource
{
    // ═══════════════════════════════════════════════════════════════
    // Calibration thresholds
    // ═══════════════════════════════════════════════════════════════

    private readonly long _sleepThreshold;
    private readonly long _spinThreshold;

    // ═══════════════════════════════════════════════════════════════
    // Thread lifecycle
    // ═══════════════════════════════════════════════════════════════

    private Thread _thread;
    private volatile bool _shutdown;
    private readonly object _lifecycleLock = new();

    // The idle wait's wake-up: set by StopTimerThread, so a stop does not wait out the idle period (an aborted runtime's timer idles until it is stopped), and
    // by WakeIdle, so a derived class whose GetNextTick stops idling can say so at once (#1695 D3: a control action used to wait up to the idle period).
    // Spin count 0: it is waited on with a 1 ms or infinite timeout, never for a wake that is microseconds away.
    private readonly ManualResetEventSlim _idleWake = new(false, 0);

    // ═══════════════════════════════════════════════════════════════
    // Timing metrics
    // ═══════════════════════════════════════════════════════════════

    private double _lastTimingErrorUs;

    // ═══════════════════════════════════════════════════════════════
    // Abstract methods — scheduling policy
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Returns the <see cref="Stopwatch"/> timestamp of the next tick to wait for. Called by the timer loop after each callback execution to determine the
    /// next wake-up time.
    /// </summary>
    /// <remarks>
    /// Returning a timestamp in the past causes the wait loop to exit immediately and call <see cref="ExecuteCallbacks"/> without delay (catch-up behavior).
    /// Derived classes should use metronome-style advancement (nextTick += interval) rather than computing from current time, to prevent drift accumulation.
    /// </remarks>
    /// <returns>
    /// The <see cref="Stopwatch.GetTimestamp"/> value at which the next tick should fire. Return <see cref="long.MaxValue"/> to idle indefinitely
    /// (e.g., no registrations).
    /// </returns>
    protected abstract long GetNextTick();

    /// <summary>
    /// Execute the callback(s) due at this tick. Called by the timer loop immediately after the three-phase wait completes.
    /// </summary>
    /// <param name="scheduledTick">
    /// The <see cref="Stopwatch"/> timestamp that was targeted (as returned by <see cref="GetNextTick"/>).
    /// </param>
    /// <param name="actualTick">
    /// The <see cref="Stopwatch"/> timestamp when the wait actually completed.
    /// The difference <c>abs(actualTick - scheduledTick)</c> is the timing error for this tick.
    /// </param>
    protected abstract void ExecuteCallbacks(long scheduledTick, long actualTick);

    /// <summary>Thread name set by derived classes for diagnostics.</summary>
    protected abstract string ThreadName { get; }

    /// <summary>
    /// Hook invoked on the timer thread immediately after the three-phase wait completes, before
    /// <see cref="ExecuteCallbacks"/>. Default implementation is a no-op so subclasses opt in.
    /// </summary>
    /// <param name="scheduledTimestamp">The <see cref="Stopwatch"/> timestamp the wait was targeting (return of <see cref="GetNextTick"/>).</param>
    /// <param name="startTimestamp">When this wait window opened — i.e. the moment <see cref="GetNextTick"/> returned.</param>
    /// <param name="endTimestamp">When the wait actually completed (same value passed to <see cref="ExecuteCallbacks"/> as <c>actualTick</c>).</param>
    /// <param name="phaseFlags">Bit field — 0x1 = Sleep was entered at least once, 0x2 = Yield, 0x4 = Spin.</param>
    /// <remarks>
    /// Used by <see cref="DagScheduler"/> (issue #289 follow-up) to emit a <c>Scheduler.Metronome.Wait</c> span
    /// covering the timer thread's idle gap. The TimerLoop's three-phase wait is otherwise invisible to the
    /// profiler — without this hook, slow ticks look like dead time on the trace because the metronome's
    /// kernel sleeps emit no events.
    /// </remarks>
    protected virtual void OnWaitComplete(long scheduledTimestamp, long startTimestamp, long endTimestamp, byte phaseFlags) { }

    /// <summary>
    /// Asked by the timer loop on every iteration of the Sleep and the Yield phases of a wait, and once more before the idle wait: <c>true</c> abandons the
    /// wait and asks <see cref="GetNextTick"/> again. Default <c>false</c>. Called on the timer thread; keep it to a volatile read or two (#1695).
    /// </summary>
    /// <remarks>
    /// <para>Without it the target <see cref="GetNextTick"/> returned is final: a derived class whose schedule changes — a rate change, a hold, a resume —
    /// waits out the old target, and the Yield phase alone lasts up to the calibrated sleep threshold (15 ms or more at the default timer resolution).</para>
    /// <para><b>The idle recheck.</b> Before the idle wait the loop Resets the wake event, issues a full fence, and asks this method: a waker that writes
    /// its state and then calls <see cref="WakeIdle"/> is either seen here or its Set lands after the Reset and ends the wait. So a derived class that
    /// calls <see cref="WakeIdle"/> must make this method report every change it signals, or a wake that lands between <see cref="GetNextTick"/> and the
    /// Reset is lost until <see cref="IdleWaitMs"/> runs out.</para>
    /// </remarks>
    protected virtual bool ShouldAbandonWait() => false;

    /// <summary>
    /// How long one idle wait (<see cref="GetNextTick"/> returned <see cref="long.MaxValue"/>) lasts before the loop asks again, in milliseconds. Default
    /// 100. <see cref="Timeout.Infinite"/> for a derived class every reason to leave idle of which calls <see cref="WakeIdle"/> — a stop always does.
    /// </summary>
    protected virtual int IdleWaitMs => 100;

    /// <summary>
    /// Ends the timer thread's idle wait now, instead of at the end of <see cref="IdleWaitMs"/>. Call it after writing the state that makes
    /// <see cref="GetNextTick"/> stop idling — see <see cref="ShouldAbandonWait"/> for the ordering it relies on. Any thread; never blocks.
    /// </summary>
    protected void WakeIdle() => _idleWake.Set();

    /// <summary>Tests only: how many idle waits the timer thread has entered.</summary>
    internal long IdleWaitCount => Interlocked.Read(ref _idleWaitCount);

    private long _idleWaitCount;

    /// <summary>Tests only: how many 1 ms waits the Sleep phase has made, and how many of them a wake cut short.</summary>
    internal long SleepWaitCount => Volatile.Read(ref _sleepWaits);

    /// <summary>Tests only: how many Sleep-phase waits a wake cut short (each followed by a Reset).</summary>
    internal long SleepWakeResetCount => Volatile.Read(ref _sleepWakeResets);

    private long _sleepWaits;
    private long _sleepWakeResets;

    // ═══════════════════════════════════════════════════════════════
    // Public properties
    // ═══════════════════════════════════════════════════════════════

    /// <summary>Total number of ticks executed since the timer started.</summary>
    public long TickCount { get; private set; }

    /// <summary>
    /// Number of ticks where the actual wake-up time exceeded the scheduled time by more than one expected interval (indicating the timer fell behind).
    /// </summary>
    public long MissedTicks { get; private set; }

    /// <summary>
    /// Exponential moving average of <c>abs(actualTick - scheduledTick)</c>, expressed in microseconds. Uses EMA with alpha = 0.01 (~100-sample window).
    /// </summary>
    public double MeanTimingErrorUs { get; private set; }

    /// <summary>
    /// Maximum observed timing error in microseconds since the timer started.
    /// </summary>
    public double MaxTimingErrorUs { get; private set; }

    /// <summary>Calibrated <c>Thread.Sleep(1)</c> worst-case duration, measured at startup.</summary>
    public TimeSpan CalibratedSleepResolution => TimeSpan.FromSeconds(_sleepThreshold / 1.5 / Stopwatch.Frequency);

    /// <summary>Whether the timer thread is currently running.</summary>
    public bool IsRunning => _thread != null && _thread.IsAlive;

    /// <summary>Whether the calling thread is this service's timer thread: a wait for the tick in flight from there would wait on itself.</summary>
    protected bool IsOnTimerThread => _thread != null && Thread.CurrentThread == _thread;

    // ═══════════════════════════════════════════════════════════════
    // Constructor
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Initializes the base class and registers in the resource tree.
    /// </summary>
    /// <param name="id">Resource node ID (e.g., "SharedTimer", "DeadlineWatchdog").</param>
    /// <param name="parent">
    /// Parent resource node. For shared timer: <c>registry.Timer</c>. For dedicated timers: <c>registry.TimerDedicated</c>.
    /// </param>
    protected HighResolutionTimerServiceBase(string id, IResource parent) : base(id, ResourceType.Service, parent)
    {
        _sleepThreshold = CalibrateSleepResolution();
        _spinThreshold = (long)(Stopwatch.Frequency * 0.000_050); // 50µs
    }

    // ═══════════════════════════════════════════════════════════════
    // IMetricSource
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Writes timing metrics for resource graph snapshots.
    /// </summary>
    public void ReadMetrics(IMetricWriter writer)
    {
        writer.WriteThroughput("TickCount", TickCount);
        writer.WriteThroughput("MissedTicks", MissedTicks);
        writer.WriteDuration("TimingError", (long)_lastTimingErrorUs, (long)MeanTimingErrorUs, (long)MaxTimingErrorUs);
    }

    /// <inheritdoc />
    public void ResetPeaks() => MaxTimingErrorUs = MeanTimingErrorUs;

    // ═══════════════════════════════════════════════════════════════
    // Lifecycle
    // ═══════════════════════════════════════════════════════════════

    /// <summary>Whether this timer has been disposed.</summary>
    public bool IsDisposed { get; private set; }

    /// <summary>
    /// Start the timer thread. Idempotent — does nothing if already running. For dedicated timers, call this after construction. For the shared timer,
    /// <see cref="HighResolutionSharedTimerService.Register"/> calls this automatically.
    /// </summary>
    public void Start()
    {
        if (_thread != null && _thread.IsAlive)
        {
            return;
        }

        lock (_lifecycleLock)
        {
            if (_thread != null && _thread.IsAlive)
            {
                return;
            }

            _shutdown = false;
            _idleWake.Reset();
            _thread = new Thread(TimerLoop)
            {
                IsBackground = true,
                Name = ThreadName
            };
            _thread.Start();
        }
    }

    /// <summary>
    /// Stops the timer loop thread <i>without</i> running <see cref="Dispose(bool)"/>. After this returns, the derived class is guaranteed that no
    /// further <see cref="ExecuteCallbacks"/> invocation will occur and the instance is still fully usable — callers can safely read managed fields,
    /// run a final drain pass, complete queues, etc. Must be followed by <see cref="IDisposable.Dispose"/> to release resource-tree membership.
    /// </summary>
    /// <remarks>
    /// Exists because the profiler's shutdown sequence needs a hard boundary between "timer has stopped" and "object has been disposed": the
    /// consumer's final drain touches the same <c>_mergeScratch</c> / <c>_offsets</c> fields the timer loop was using, so we must guarantee the
    /// timer thread is gone before the final drain runs, yet the consumer still needs a live object to drain with.
    /// </remarks>
    protected void StopTimerThread()
    {
        _shutdown = true;
        _idleWake.Set();
        _thread?.Join(TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// Stops the timer thread and disposes managed resources. Follows the standard <see cref="ResourceNode"/> disposal pattern. Idempotent with
    /// <see cref="StopTimerThread"/> — calling this after the timer has already been stopped just runs the managed-resource cleanup.
    /// </summary>
    protected override void Dispose(bool disposing)
    {
        if (IsDisposed)
        {
            return;
        }

        if (disposing)
        {
            StopTimerThread();
            // _idleWake is not disposed: a timer thread the 2 s join gave up on may still wait on it, and it holds no kernel handle until one is asked for.
        }

        base.Dispose(disposing);
        IsDisposed = true;
    }

    // ═══════════════════════════════════════════════════════════════
    // Protected helpers for derived classes
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Adds to the missed ticks counter. Called by derived classes when they detect the timer fell behind and had to skip forward.
    /// </summary>
    protected void AddMissedTicks(long count) => MissedTicks += count;

    // ═══════════════════════════════════════════════════════════════
    // Calibration
    // ═══════════════════════════════════════════════════════════════

    internal static long? CalibrationSleepThreshold;
    internal static void ResetCalibrationSleepThreshold() => CalibrationSleepThreshold = null;
    
    /// <summary>
    /// Measures actual Thread.Sleep(1) duration to calibrate phase thresholds. Called once during construction. Returns 1.5x the worst-case observed duration.
    /// </summary>
    private static long CalibrateSleepResolution()
    {
        const int warmupRounds = 3;
        const int measureRounds = 10;
        
        // Unit-test must not execute this method every time, the result is always the same, and we take a penalty of 20ms at least
        // So we cache the value
        if (CalibrationSleepThreshold.HasValue)
        {
            return CalibrationSleepThreshold.Value;
        }
        
        long worst = 0;

        // Warm up — let the OS scheduler settle
        for (var i = 0; i < warmupRounds; i++)
        {
            Thread.Sleep(1);
        }

        for (var i = 0; i < measureRounds; i++)
        {
            var before = Stopwatch.GetTimestamp();
            Thread.Sleep(1);
            var elapsed = Stopwatch.GetTimestamp() - before;

            if (elapsed > worst)
            {
                worst = elapsed;
            }
        }

        // 1.5x safety margin: ensures we never Sleep() when it would overshoot
        CalibrationSleepThreshold = (long)(worst * 1.5);
        return CalibrationSleepThreshold.Value;
    }

    // ═══════════════════════════════════════════════════════════════
    // Timer loop (core)
    // ═══════════════════════════════════════════════════════════════

    private void TimerLoop()
    {
        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
        long tickCount = 0;

        while (!_shutdown)
        {
            // Ask derived class: when is the next tick?
            var nextTick = GetNextTick();

            // long.MaxValue = idle signal (no registrations, a hold, a terminal state)
            if (nextTick == long.MaxValue)
            {
                // Reset -> full fence -> recheck. A waker writes its state, then Sets. Resetting BEFORE the recheck means a Set that lands after the Reset
                // ends the Wait, and one that landed before it was preceded by the state write the recheck now sees. The fence is not optional: without it
                // the Reset's store can sink below the recheck's loads on arm64, and a wake that falls between them is lost for the whole idle period.
                _idleWake.Reset();
                Interlocked.MemoryBarrier();
                if (!_shutdown && !ShouldAbandonWait())
                {
                    Interlocked.Increment(ref _idleWaitCount);
                    _idleWake.Wait(IdleWaitMs);   // a stop and WakeIdle end it at once
                }
                continue;
            }

            // Capture wait-window start for the OnWaitComplete hook (issue #289 follow-up).
            // The wait window opens here — the moment GetNextTick returned. phaseFlags accumulates
            // which of the three phases actually ran: 0x1 = Sleep entered, 0x2 = Yield, 0x4 = Spin.
            // A target already in the past short-circuits all three phases (phaseFlags == 0) — that
            // case maps to the "CatchUp" intent class on the consumer side.
            var waitStart = Stopwatch.GetTimestamp();
            byte phaseFlags = 0;

            // Both coarse phases ask ShouldAbandonWait on every iteration (#1695): a schedule change must not wait out a target it made stale, and the Yield
            // phase alone can last the whole sleep threshold.
            var abandoned = false;

            // The Sleep phase sleeps on the wake event rather than in Thread.Sleep(1): one Sleep(1) lasts up to the timer resolution — 15.6 ms at the
            // Windows default — and a wake that could only be noticed after it would arrive that late. A WakeIdle now ends the sleep at once. Reset ->
            // full fence -> recheck, exactly as before the idle wait: a waker writes its state, then Sets, so a Set before this Reset is seen by the first
            // ShouldAbandonWait below and one after it ends the Wait. A stop Sets too, and is checked here, so it no longer waits for the target either.
            _idleWake.Reset();
            Interlocked.MemoryBarrier();

            // ── Phase 1: Sleep (CPU-friendly, coarse) ────────────────
            while (true)
            {
                var remaining = nextTick - Stopwatch.GetTimestamp();
                if (remaining <= _sleepThreshold)
                {
                    break;
                }

                if (_shutdown || ShouldAbandonWait())
                {
                    abandoned = true;
                    break;
                }

                phaseFlags |= 0x1;
                if (_idleWake.Wait(1))
                {
                    // Woken. When the wake is for this wait, the recheck at the top abandons it. When it is not — a WakeIdle whose change this loop had
                    // already acted on, landing late — the event would stay set and every Wait(1) after it return at once: a busy spin for the rest of the
                    // phase. Reset -> full fence -> recheck, as before the phase, so a genuine wake landing now is still seen.
                    _idleWake.Reset();
                    Interlocked.MemoryBarrier();
                    _sleepWakeResets++;
                }
                _sleepWaits++;   // timer thread only: a plain increment, read by tests with an acquire load
            }

            // ── Phase 2: Yield (low CPU, medium precision) ───────────
            while (!abandoned)
            {
                var remaining = nextTick - Stopwatch.GetTimestamp();
                if (remaining <= _spinThreshold)
                {
                    break;
                }

                if (_shutdown || ShouldAbandonWait())
                {
                    abandoned = true;
                    break;
                }

                phaseFlags |= 0x2;
                Thread.Yield();
            }

            if (abandoned)
            {
                continue;   // ask GetNextTick again
            }

            // ── Phase 3: Spin (precise, burns CPU briefly) ───────────
            if (Stopwatch.GetTimestamp() < nextTick)
            {
                phaseFlags |= 0x4;
                while (Stopwatch.GetTimestamp() < nextTick)
                {
                    Thread.SpinWait(1);
                }
            }

            // Record timing error
            var actualTick = Stopwatch.GetTimestamp();
            tickCount++;

            // Notify derived classes that the wait completed. DagScheduler uses this to emit a
            // SchedulerMetronomeWait span so the inter-tick gap is visible in the profiler trace.
            OnWaitComplete(nextTick, waitStart, actualTick, phaseFlags);

            var errorTicks = Math.Abs(actualTick - nextTick);
            var errorUs = (double)errorTicks / Stopwatch.Frequency * 1_000_000.0;

            _lastTimingErrorUs = errorUs;

            // EMA with alpha = 0.01 (~100-sample smoothing window)
            MeanTimingErrorUs = MeanTimingErrorUs * 0.99 + errorUs * 0.01;

            if (errorUs > MaxTimingErrorUs)
            {
                MaxTimingErrorUs = errorUs;
            }

            TickCount = tickCount;

            // Execute callbacks (derived class policy)
            ExecuteCallbacks(nextTick, actualTick);
        }
    }
}
