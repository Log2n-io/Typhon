using NUnit.Framework;
using System;
using System.Diagnostics;
using System.Threading;

namespace Typhon.Engine.Tests;

/// <summary>
/// The wait loop's two hooks for a schedule that changes under it (#1695, design Runtime/17 §4.2, defect D3): <c>WakeIdle</c> ends the idle wait at once,
/// and <c>ShouldAbandonWait</c> abandons a Sleep or a Yield phase whose target went stale.
/// </summary>
public partial class HighResolutionTimerServiceBaseTests
{
    /// <summary>
    /// A timer whose schedule the test writes: each <see cref="GetNextTick"/> hands out the pending target once (then idles), and a change of
    /// <see cref="Gen"/> since that ask abandons the wait.
    /// </summary>
    private sealed class ProbeTimer : HighResolutionTimerServiceBase
    {
        private long _target = long.MaxValue;
        private long _lastTarget;
        private int _gen;
        private int _seenGen;
        private long _asks;
        private long _executedAt;
        private long _abandonBelowTicks;
        private long _abandonedByRemaining;
        private readonly int _idleMs;

        public ProbeTimer(IResource parent, int idleMs) : base("ProbeTimer", parent) => _idleMs = idleMs;

        public readonly ManualResetEventSlim Executed = new(false);

        public long Asks => Interlocked.Read(ref _asks);
        public long ExecutedAt => Interlocked.Read(ref _executedAt);
        public long AbandonedByRemaining => Interlocked.Read(ref _abandonedByRemaining);

        /// <summary>The calibrated threshold below which the loop stops sleeping and yields, in Stopwatch ticks.</summary>
        public long SleepThresholdTicks => (long)(CalibratedSleepResolution.TotalSeconds * 1.5 * Stopwatch.Frequency);

        /// <summary>Abandon any wait whose remaining time is at or below this many Stopwatch ticks (0 = never on that ground).</summary>
        public void AbandonWhenRemainingAtMost(long ticks) => Interlocked.Exchange(ref _abandonBelowTicks, ticks);

        /// <summary>The waker's protocol: write the state, bump the generation, then wake.</summary>
        public void Schedule(long target)
        {
            Interlocked.Exchange(ref _target, target);
            Interlocked.Increment(ref _gen);
            WakeIdle();
        }

        public void Stop() => StopTimerThread();

        /// <summary>A wake whose change the loop already acted on, landing late: the event is set, nothing for this wait changed.</summary>
        public void StaleWake() => WakeIdle();

        protected override string ThreadName => "ProbeTimer";

        protected override int IdleWaitMs => _idleMs;

        protected override long GetNextTick()
        {
            _seenGen = Volatile.Read(ref _gen);
            Interlocked.Increment(ref _asks);
            var target = Interlocked.Exchange(ref _target, long.MaxValue);
            _lastTarget = target;
            return target;
        }

        protected override bool ShouldAbandonWait()
        {
            if (Volatile.Read(ref _gen) != _seenGen)
            {
                return true;
            }

            var below = Interlocked.Read(ref _abandonBelowTicks);
            if (below > 0 && _lastTarget - Stopwatch.GetTimestamp() <= below)
            {
                Interlocked.Increment(ref _abandonedByRemaining);
                return true;
            }

            return false;
        }

        protected override void ExecuteCallbacks(long scheduledTick, long actualTick)
        {
            Interlocked.Exchange(ref _executedAt, Stopwatch.GetTimestamp());
            Executed.Set();
        }
    }

    /// <summary>Waits until the timer has entered its idle wait <paramref name="count"/> times.</summary>
    private static void AwaitIdle(ProbeTimer timer, long count) =>
        Assert.That(SpinWait.SpinUntil(() => timer.IdleWaitCount >= count, TimeSpan.FromSeconds(5)), Is.True, $"precondition: idle wait #{count} entered");

    /// <summary>D3: only a stop ended the idle wait, so anything else that made the timer due waited up to the idle period (100 ms).</summary>
    [Test]
    [Category("Sensitive")]
    public void WakeIdle_EndsTheIdleWaitAtOnce()
    {
        // Infinite: a lost wake hangs the round instead of arriving 100 ms late, so the assertion below cannot be satisfied by the backstop.
        using var timer = new ProbeTimer(_registry.TimerDedicated, Timeout.Infinite);
        timer.Start();
        AwaitIdle(timer, 1);

        const int rounds = 50;
        var latenciesMs = new double[rounds];
        for (var i = 0; i < rounds; i++)
        {
            timer.Executed.Reset();
            var t0 = Stopwatch.GetTimestamp();
            timer.Schedule(t0);
            Assert.That(timer.Executed.Wait(TimeSpan.FromSeconds(2)), Is.True, $"round {i}: the wake was lost");
            latenciesMs[i] = (timer.ExecutedAt - t0) * 1000.0 / Stopwatch.Frequency;
            AwaitIdle(timer, i + 2);
        }

        Array.Sort(latenciesMs);
        TestContext.Out.WriteLine($"wake-to-execute: p50 {latenciesMs[rounds / 2]:F3} ms, max {latenciesMs[rounds - 1]:F3} ms");
        Assert.Multiple(() =>
        {
            Assert.That(latenciesMs[rounds / 2], Is.LessThan(1.0), "median wake latency");
            Assert.That(latenciesMs[rounds - 1], Is.LessThan(50.0), "worst wake latency — far below the 100 ms idle period it replaces");
        });
        timer.Stop();
    }

    /// <summary>A timer whose every reason to leave idle wakes it need not poll: an infinite idle wait is entered once and stays entered.</summary>
    [Test]
    public void AnInfiniteIdleWait_DoesNotPoll()
    {
        using var timer = new ProbeTimer(_registry.TimerDedicated, Timeout.Infinite);
        timer.Start();
        AwaitIdle(timer, 1);
        var asks = timer.Asks;

        Assert.That(timer.Executed.Wait(300), Is.False, "nothing was scheduled");
        Assert.Multiple(() =>
        {
            Assert.That(timer.IdleWaitCount, Is.EqualTo(1), "the idle wait was re-entered without a wake");
            Assert.That(timer.Asks, Is.EqualTo(asks), "GetNextTick was asked again without a wake");
        });
        timer.Stop();
    }

    /// <summary>A target one second away is abandoned from the Sleep phase as soon as the schedule changes.</summary>
    [Test]
    [Category("Sensitive")]   // a wall-clock bound
    public void ShouldAbandonWait_AbandonsTheSleepPhase()
    {
        using var timer = new ProbeTimer(_registry.TimerDedicated, Timeout.Infinite);
        timer.Start();
        AwaitIdle(timer, 1);

        var asks = timer.Asks;
        timer.Schedule(Stopwatch.GetTimestamp() + Stopwatch.Frequency);   // 1 s: the Sleep phase
        Assert.That(SpinWait.SpinUntil(() => timer.Asks > asks, TimeSpan.FromSeconds(2)), Is.True, "precondition: the target was taken");

        var t0 = Stopwatch.GetTimestamp();
        timer.Schedule(t0);
        Assert.That(timer.Executed.Wait(TimeSpan.FromMilliseconds(500)), Is.True, "the 1 s wait was not abandoned");
        Assert.That((timer.ExecutedAt - t0) * 1000.0 / Stopwatch.Frequency, Is.LessThan(100.0), "abandoned within a few Sleep(1)s, not at the old target");
        timer.Stop();
    }

    /// <summary>
    /// The Yield phase asks too. A target inside the sleep threshold is waited for by yielding only; the probe abandons any wait that close to its target,
    /// so a loop that asks only while sleeping would run the callback, and one that asks while yielding re-asks and idles instead.
    /// </summary>
    [Test]
    public void ShouldAbandonWait_AbandonsTheYieldPhase()
    {
        using var timer = new ProbeTimer(_registry.TimerDedicated, Timeout.Infinite);
        timer.Start();
        AwaitIdle(timer, 1);

        var threshold = timer.SleepThresholdTicks;
        timer.AbandonWhenRemainingAtMost(threshold);
        timer.Schedule(Stopwatch.GetTimestamp() + threshold * 8 / 10);   // inside the threshold: no Sleep at all, straight to Yield

        AwaitIdle(timer, 2);
        Assert.Multiple(() =>
        {
            Assert.That(timer.Executed.IsSet, Is.False, "the Yield phase ran to its target without asking");
            Assert.That(timer.AbandonedByRemaining, Is.GreaterThanOrEqualTo(1), "the Yield phase asked ShouldAbandonWait");
        });
        timer.Stop();
    }

    /// <summary>
    /// Review 1, finding 4: a stale wake left the event set, so every 1 ms wait of the Sleep phase after it returned at once — a busy spin until the
    /// target (~44 ms burned after a change to ×0.25 at 60 Hz). A wake that abandons nothing is now reset, and the phase sleeps again.
    /// </summary>
    [Test]
    public void AStaleWake_DoesNotTurnTheSleepPhaseIntoASpin()
    {
        using var timer = new ProbeTimer(_registry.TimerDedicated, Timeout.Infinite);
        timer.Start();
        AwaitIdle(timer, 1);

        var asks = timer.Asks;
        timer.Schedule(Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3 / 10);   // 300 ms: the Sleep phase
        Assert.That(SpinWait.SpinUntil(() => timer.Asks > asks, TimeSpan.FromSeconds(2)), Is.True, "precondition: the target was taken");
        var before = timer.SleepWaitCount;
        timer.StaleWake();

        Assert.That(timer.Executed.Wait(TimeSpan.FromSeconds(2)), Is.True, "the target was reached");
        var waits = timer.SleepWaitCount - before;
        TestContext.Out.WriteLine($"Sleep-phase waits over ~300 ms after a stale wake: {waits} (resets: {timer.SleepWakeResetCount})");
        Assert.That(waits, Is.LessThan(1_000), "the Sleep phase spun: its waits returned at once after the stale wake");
        timer.Stop();
    }
}
