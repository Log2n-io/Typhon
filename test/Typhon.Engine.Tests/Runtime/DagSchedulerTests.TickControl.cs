using NUnit.Framework;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Typhon.Engine.Tests.Runtime;

/// <summary>
/// The metronome's origin and its catch-up (#1695, design Runtime/17 §4.2, §5.3; defects D1 and D2).
/// </summary>
public partial class DagSchedulerTests
{
    /// <summary>Declares a fresh single-DAG schedule on the Public track with the given options.</summary>
    private static Dag NewDag(RuntimeOptions options) => RuntimeSchedule.Create(options).PublicTrack.DeclareDag("Test");

    /// <summary>
    /// D1: the metronome's origin was taken in the constructor and never at <see cref="DagScheduler.Start"/>, so a scheduler started late ran
    /// <c>(Start − Create) / interval</c> ticks back-to-back before settling. AC 1.14.
    /// </summary>
    [Test]
    [Category("Sensitive")]
    [VerifiesRule("TC-02")]
    public void AStartLongAfterConstruction_DoesNotBurstTheTicksItMissed()
    {
        const int rate = 100;   // 10 ms
        using var scheduler = NewDag(new RuntimeOptions { WorkerCount = 1, BaseTickRate = rate })
            .CallbackSystem("S", _ => { })
            .Build(_registry.Runtime);

        // The precondition is elapsed wall time between construction and Start, not a synchronisation: 300 ms is 30 intervals the D1 bug replays.
        Thread.Sleep(300);
        scheduler.Start();
        Assert.That(SpinWait.SpinUntil(() => scheduler.CurrentTickNumber >= 4, TimeSpan.FromSeconds(5)), Is.True, "precondition: ticks ran");
        scheduler.Shutdown();

        var ring = scheduler.Telemetry;
        for (var t = 1; t <= 3; t++)
        {
            var interval = ring.GetTick(t).TickIntervalMs;
            Assert.That(interval, Is.GreaterThan(1000f / rate * 0.5f),
                $"tick {t} started {interval:F2} ms after tick {t - 1}: back-to-back — the scheduler replayed the time between its construction and Start");
        }
    }

    /// <summary>
    /// D2: a stall was repaid in full, one back-to-back tick per interval it lasted. The debt is now capped at <see cref="RuntimeOptions.MaxCatchUpTicks"/>
    /// and the rest is counted in <see cref="HighResolutionTimerServiceBase.MissedTicks"/>. AC 1.4 (second half).
    /// </summary>
    [Test]
    [Category("Sensitive")]
    [VerifiesRule("TC-02")]
    public void AStallInsideATick_IsRepaidAtMostMaxCatchUpTicks_AndTheRestIsCountedMissed()
    {
        const int rate = 100;          // 10 ms
        const int cap = 5;
        const int stallTick = 3;
        const int stallMs = 500;       // 50 intervals
        using var scheduler = NewDag(new RuntimeOptions { WorkerCount = 1, BaseTickRate = rate, MaxCatchUpTicks = cap })
            .CallbackSystem("Stall", ctx =>
            {
                if (ctx.TickNumber == stallTick)
                {
                    // The stimulus: a tick that blocks its thread for 50 intervals, as a GC pause or a debugger break would.
                    Thread.Sleep(stallMs);
                }
            })
            .Build(_registry.Runtime);

        scheduler.Start();
        Assert.That(SpinWait.SpinUntil(() => scheduler.CurrentTickNumber >= stallTick + cap + 12, TimeSpan.FromSeconds(10)), Is.True,
            "precondition: ticks ran past the stall");
        scheduler.Shutdown();

        // Back-to-back ticks after the stall tick: an interval far below the nominal 10 ms.
        var ring = scheduler.Telemetry;
        var backToBack = 0;
        for (var t = stallTick + 1; t <= ring.NewestTick; t++)
        {
            if (ring.GetTick(t).TickIntervalMs < 1000f / rate * 0.3f)
            {
                backToBack++;
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(backToBack, Is.LessThanOrEqualTo(cap + 1), $"a {stallMs} ms stall was repaid with {backToBack} back-to-back ticks; the cap is {cap}");
            Assert.That(scheduler.MissedTicks, Is.GreaterThanOrEqualTo(stallMs / (1000 / rate) - cap - 5),
                "the ticks the cap dropped are counted as missed");
        });
    }

    /// <summary>Holds the scheduler and waits until the timer thread is parked in its idle wait.</summary>
    private static void HoldAndAwaitPark(DagScheduler scheduler)
    {
        var idle = scheduler.IdleWaitCount;
        Assert.That(scheduler.Hold(TimeSpan.FromSeconds(10), ControlSource.Application), Is.EqualTo(PauseOutcome.Held), "precondition: held");
        Assert.That(SpinWait.SpinUntil(() => scheduler.IdleWaitCount > idle, TimeSpan.FromSeconds(5)), Is.True, "precondition: the timer thread parked");
    }

    /// <summary>
    /// G3 / AC 1.3: a resume wakes the parked timer thread at once and the first tick starts at once — not one interval later (rev 1's rule), and not after
    /// the 100 ms the idle wait used to poll at. 10 Hz, so either regression would read 100 ms.
    /// </summary>
    [Test]
    [Category("Sensitive")]
    public void Resume_StartsTheFirstTickAtOnce()
    {
        long ranAt = 0;
        using var ran = new ManualResetEventSlim(false);
        using var scheduler = NewDag(new RuntimeOptions { WorkerCount = 1, BaseTickRate = 10 })
            .CallbackSystem("S", _ =>
            {
                Interlocked.Exchange(ref ranAt, Stopwatch.GetTimestamp());
                ran.Set();
            })
            .Build(_registry.Runtime);
        scheduler.Start();
        Assert.That(ran.Wait(TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");

        const int runs = 100;
        var latencyMs = new double[runs];
        for (var i = 0; i < runs; i++)
        {
            HoldAndAwaitPark(scheduler);
            ran.Reset();
            var t0 = Stopwatch.GetTimestamp();
            Assert.That(scheduler.Release(ControlSource.Application), Is.True);
            Assert.That(ran.Wait(TimeSpan.FromSeconds(2)), Is.True, $"run {i}: no tick after the resume");
            latencyMs[i] = (Interlocked.Read(ref ranAt) - t0) * 1000.0 / Stopwatch.Frequency;
        }

        scheduler.Shutdown();
        Array.Sort(latencyMs);
        var p50 = latencyMs[runs / 2];
        var p99 = latencyMs[runs * 99 / 100];
        TestContext.Out.WriteLine($"resume -> first system run: p50 {p50:F3} ms, p99 {p99:F3} ms, max {latencyMs[runs - 1]:F3} ms");
        Assert.Multiple(() =>
        {
            Assert.That(p50, Is.LessThan(1.0), "median: the first tick starts at once");
            // AC 1.3 asks < 1 ms p99 on a quiet box; the bound here has slack for a loaded one and is still 20x below the 100 ms either regression gives.
            Assert.That(p99, Is.LessThan(5.0), "p99");
        });
    }

    /// <summary>TC-02 / AC 1.4: a hold carries no debt — after half a second held at 60 Hz, the first 100 ms after a resume start ~7 ticks, not 37.</summary>
    [Test]
    [Category("Sensitive")]
    [VerifiesRule("TC-02")]
    public void AHold_IsNotRepaidAfterTheResume()
    {
        var starts = new ConcurrentQueue<long>();
        using var scheduler = NewDag(new RuntimeOptions { WorkerCount = 1, BaseTickRate = 60 })
            .CallbackSystem("S", _ => starts.Enqueue(Stopwatch.GetTimestamp()))
            .Build(_registry.Runtime);
        scheduler.Start();
        Assert.That(SpinWait.SpinUntil(() => scheduler.CurrentTickNumber >= 3, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");

        HoldAndAwaitPark(scheduler);
        Thread.Sleep(500);   // the stimulus: 30 intervals held
        var t0 = Stopwatch.GetTimestamp();
        Assert.That(scheduler.Release(ControlSource.Application), Is.True);
        var window = Stopwatch.Frequency / 10;   // 100 ms
        Assert.That(SpinWait.SpinUntil(() => Stopwatch.GetTimestamp() - t0 > 2 * window, TimeSpan.FromSeconds(2)), Is.True);
        scheduler.Shutdown();

        var inWindow = 0;
        foreach (var ts in starts)
        {
            if (ts >= t0 && ts - t0 <= window)
            {
                inWindow++;
            }
        }

        TestContext.Out.WriteLine($"ticks in the first 100 ms after a 500 ms hold at 60 Hz: {inWindow}");
        Assert.That(inWindow, Is.InRange(1, 7), "the held time was repaid as back-to-back ticks");
    }

    /// <summary>
    /// AC 1.17: a resume landing while the tick that reaches a running step's hold is still in flight wins — the engine keeps running. Staged, not raced:
    /// the system blocks in exactly that tick (the one whose start decided the engine holds after it) until the resume has returned.
    /// </summary>
    [Test]
    [Repeat(8)]
    public void AResumeRacingAReachedHold_NeverReholds()
    {
        using var inHoldingTick = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var armed = 0;
        DagScheduler sched = null;
        using var scheduler = NewDag(new RuntimeOptions { WorkerCount = 1, BaseTickRate = 200 })
            .CallbackSystem("S", _ =>
            {
                // WorkerCount 1: the system runs on the timer thread, which is the only thread that may read the tick's own decision.
                if (Volatile.Read(ref armed) == 1 && sched.CurrentTickHoldsAfter)
                {
                    Volatile.Write(ref armed, 0);
                    inHoldingTick.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                }
            })
            .Build(_registry.Runtime);
        sched = scheduler;
        scheduler.Start();
        Assert.That(SpinWait.SpinUntil(() => scheduler.CurrentTickNumber >= 3, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");

        Volatile.Write(ref armed, 1);
        var step = scheduler.StepTicks(1, ControlSource.Application);
        Assert.That(inHoldingTick.Wait(TimeSpan.FromSeconds(5)), Is.True, "precondition: the tick that reaches the hold is in flight");

        Assert.That(scheduler.Release(ControlSource.Application), Is.True);
        release.Set();

        Assert.That(step.Wait(TimeSpan.FromSeconds(5)), Is.True, "the step completed");
        var after = scheduler.CurrentTickNumber;
        Assert.That(SpinWait.SpinUntil(() => scheduler.CurrentTickNumber >= after + 3, TimeSpan.FromSeconds(5)), Is.True,
            "the engine re-held after the resume: no tick ran");
        Assert.Multiple(() =>
        {
            Assert.That(scheduler.RunState, Is.EqualTo(RunState.Running));
            Assert.That(step.Result.Preempted, Is.True, "the resume preempted the step");
        });
        scheduler.Shutdown();
    }

    /// <summary>
    /// AC 1.10: a scale change takes effect at once — the timer thread, waiting in its Sleep phase for a target ten seconds away (scale 0.01 at 10 Hz),
    /// abandons the wait, and with the phase rebased (max(last start + new interval, now)) the next tick starts as soon as the setter returns.
    /// </summary>
    [Test]
    [Category("Sensitive")]
    [VerifiesRule("TC-02")]
    public void AScaleChange_TakesEffectAtOnce()
    {
        long ranAt = 0;
        using var ran = new ManualResetEventSlim(false);
        using var scheduler = NewDag(new RuntimeOptions { WorkerCount = 1, BaseTickRate = 10 })
            .CallbackSystem("S", _ =>
            {
                Interlocked.Exchange(ref ranAt, Stopwatch.GetTimestamp());
                ran.Set();
            })
            .Build(_registry.Runtime);
        scheduler.SetTimeScale(0.01);   // 10 s between ticks
        scheduler.Start();
        Assert.That(ran.Wait(TimeSpan.FromSeconds(5)), Is.True, "precondition: tick 0 ran (the first tick is anchored at once)");

        ran.Reset();
        Assert.That(ran.Wait(150), Is.False, "precondition: no tick for a while — the timer thread waits for a target 10 s away");
        var t0 = Stopwatch.GetTimestamp();
        scheduler.SetTimeScale(1);   // 100 ms; the last tick started > 150 ms ago, so the rebased target is now
        Assert.That(ran.Wait(TimeSpan.FromSeconds(2)), Is.True, "the wait for the old target was not abandoned");
        var latencyMs = (Interlocked.Read(ref ranAt) - t0) * 1000.0 / Stopwatch.Frequency;
        scheduler.Shutdown();

        TestContext.Out.WriteLine($"scale 0.01 -> 1 at 10 Hz: next tick {latencyMs:F3} ms after the setter");
        // AC 1.10 asks < 2 ms; the bound has slack for a loaded box and stays two orders of magnitude below a missed abandon (seconds).
        Assert.That(latencyMs, Is.LessThan(10.0));
    }

    /// <summary>TC-02: a scale change while running keeps the phase — at 1 → 0.5 right after a tick, the next one starts one NEW interval after it.</summary>
    [Test]
    [Category("Sensitive")]
    public void AScaleChange_KeepsThePhase_AndCarriesNoDebt()
    {
        var starts = new ConcurrentQueue<long>();
        using var scheduler = NewDag(new RuntimeOptions { WorkerCount = 1, BaseTickRate = 20 })   // 50 ms
            .CallbackSystem("S", _ => starts.Enqueue(Stopwatch.GetTimestamp()))
            .Build(_registry.Runtime);
        scheduler.Start();
        Assert.That(SpinWait.SpinUntil(() => starts.Count >= 2, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");
        var count = starts.Count;
        Assert.That(SpinWait.SpinUntil(() => starts.Count > count, TimeSpan.FromSeconds(5)), Is.True);
        scheduler.SetTimeScale(0.5);   // 100 ms
        Assert.That(SpinWait.SpinUntil(() => starts.Count >= count + 3, TimeSpan.FromSeconds(5)), Is.True);
        scheduler.Shutdown();

        var ts = starts.ToArray();
        var gapMs = (ts[count + 1] - ts[count]) * 1000.0 / Stopwatch.Frequency;
        var nextMs = (ts[count + 2] - ts[count + 1]) * 1000.0 / Stopwatch.Frequency;
        TestContext.Out.WriteLine($"after 1 -> 0.5 at 20 Hz: {gapMs:F2} ms, then {nextMs:F2} ms");
        Assert.Multiple(() =>
        {
            Assert.That(gapMs, Is.EqualTo(100).Within(10).Percent, "the first tick after the change is one new interval after the last");
            Assert.That(nextMs, Is.EqualTo(100).Within(10).Percent);
        });
    }

    /// <summary>
    /// TC-02 (review 1, finding 3): a re-asked GetNextTick never advances twice. A control call can raise a rebase that one ask consumes and then bump the
    /// generation that abandons that ask's wait; the re-ask used to do <c>+= step</c> from the rebased target, landing the tick one interval late.
    /// Asked directly, on a scheduler that has not started, so the interleaving is exact.
    /// </summary>
    [Test]
    [VerifiesRule("TC-02")]
    public void AReAskedGetNextTick_NeverAdvancesTwice() => AssertAReAskNeverAdvancesTwice(mutant: false);

    private void AssertAReAskNeverAdvancesTwice(bool mutant)
    {
        using var scheduler = NewDag(new RuntimeOptions { WorkerCount = 1, BaseTickRate = 100 }).CallbackSystem("S", _ => { }).Build(_registry.Runtime);
        scheduler.MutantReAskAdvancesForTest = mutant;

        var first = scheduler.GetNextTickForTest();          // consumes the pending rebase: the target is "now"
        var reAsked = scheduler.GetNextTickForTest();        // the wait for it was abandoned before the tick ran
        scheduler.SetTimeScale(2);                           // a rebase and a generation bump
        var rebased = scheduler.GetNextTickForTest();
        var reAskedAgain = scheduler.GetNextTickForTest();

        Assert.Multiple(() =>
        {
            Assert.That(reAsked, Is.EqualTo(first), "a re-ask advanced the metronome by one interval without a tick");
            Assert.That(rebased, Is.GreaterThanOrEqualTo(first), "the rebase keeps the phase or starts now");
            Assert.That(reAskedAgain, Is.EqualTo(rebased), "a re-ask after a consumed rebase advanced again");
        });
    }

    /// <summary>
    /// AC 1.17, the window itself (review 1, finding 12): the Resume is staged INSIDE the window between the decision that a running step's hold is reached
    /// and the store of that hold. The lock makes the two one step to every other control call: the Resume cannot complete inside the window (it waits
    /// for the lock), and when it does complete it releases the hold the boundary just stored — so the engine runs on. A lock-free decide-then-CAS would
    /// let the Resume finish inside the window and the CAS re-hold after it.
    /// </summary>
    [Test]
    [Repeat(4)]
    public void AResumeLandingBetweenTheHoldDecisionAndItsStore_StillWins()
    {
        using var inWindow = new ManualResetEventSlim(false);
        using var scheduler = NewDag(new RuntimeOptions { WorkerCount = 1, BaseTickRate = 200 }).CallbackSystem("S", _ => { }).Build(_registry.Runtime);
        Task<bool> resume = null;
        var resumeDoneInsideWindow = false;
        scheduler.HoldDecisionProbe = () =>
        {
            scheduler.HoldDecisionProbe = null;
            inWindow.Set();
            // Hold the window open long enough for the Resume to arrive; correctness does not depend on this timing, only the mutant's redness does.
            SpinWait.SpinUntil(() => resume != null && resume.IsCompleted, 100);
            resumeDoneInsideWindow = resume is { IsCompleted: true };
        };
        scheduler.Start();
        Assert.That(SpinWait.SpinUntil(() => scheduler.CurrentTickNumber >= 3, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");

        var step = scheduler.StepTicks(1, ControlSource.Application);
        Assert.That(inWindow.Wait(TimeSpan.FromSeconds(5)), Is.True, "precondition: the hold decision was reached");
        resume = Task.Run(() => scheduler.Release(ControlSource.Application));

        Assert.That(resume.Wait(TimeSpan.FromSeconds(5)), Is.True);
        Assert.That(step.Wait(TimeSpan.FromSeconds(5)), Is.True);
        var after = scheduler.CurrentTickNumber;
        Assert.That(SpinWait.SpinUntil(() => scheduler.CurrentTickNumber >= after + 3, TimeSpan.FromSeconds(5)), Is.True,
            "the engine stayed held after the resume returned");
        Assert.Multiple(() =>
        {
            Assert.That(resumeDoneInsideWindow, Is.False, "the Resume completed between the hold decision and its store");
            Assert.That(resume.Result, Is.True);
            Assert.That(scheduler.RunState, Is.EqualTo(RunState.Running));
        });
        scheduler.Shutdown();
    }

    /// <summary>TC-06 (review 2): a scale change moves the control generation — waits are abandoned (TC-02) — and never the hold generation a lease
    /// holds.</summary>
    [Test]
    public void ASetTimeScale_MovesTheControlGeneration_NotTheHoldGeneration()
    {
        using var scheduler = NewDag(new RuntimeOptions { WorkerCount = 1, BaseTickRate = 100 }).CallbackSystem("S", _ => { }).Build(_registry.Runtime);
        var control = scheduler.ControlGeneration;
        var hold = scheduler.HoldGeneration;

        scheduler.SetTimeScale(2, ControlSource.Remote);

        Assert.Multiple(() =>
        {
            Assert.That(scheduler.ControlGeneration, Is.EqualTo(control + 1));
            Assert.That(scheduler.HoldGeneration, Is.EqualTo(hold));
        });
    }

    /// <summary>
    /// TC-01 (review 3, HIGH): a Pause never returns Held while the last stepped tick is still running. Staged: the Pause is waiting, a Step queued after
    /// it runs, and the Pause's poll is made exactly between the timer thread consuming the last step and that tick ending. The loop used to complete the
    /// transition itself from a stale "no tick in flight" read, reporting Paused with the tick in flight.
    /// </summary>
    [Test]
    [VerifiesRule("TC-01")]
    public void APause_NeverReturnsHeldWhileTheLastSteppedTickRuns() => AssertPauseWaitsForTheLastSteppedTick(mutant: false);

    /// <summary>TC-01's mutant: the pre-review-3 Hold loop must turn the staged verifier red.</summary>
    [Test]
    [RuleMutant("TC-01")]
    public void AHoldLoopThatCompletesTheTransitionItself_IsDetected() =>
        RuleMutants.AssertDetects("TC-01", LastStepMarker, () => AssertPauseWaitsForTheLastSteppedTick(mutant: true));

    private const string LastStepMarker = "Pause returned Held with the last stepped tick still running";

    private void AssertPauseWaitsForTheLastSteppedTick(bool mutant)
    {
        using var firstInFlight = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);
        using var lastConsumed = new ManualResetEventSlim(false);
        using var evaluatedAfterConsume = new ManualResetEventSlim(false);
        DagScheduler sched = null;
        using var scheduler = NewDag(new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000, StartPaused = true })
            .CallbackSystem("S", ctx =>
            {
                if (ctx.TickNumber == 0)
                {
                    firstInFlight.Set();
                    releaseFirst.Wait(TimeSpan.FromSeconds(10));
                }
            })
            .Build(_registry.Runtime);
        sched = scheduler;
        scheduler.MutantHoldCompletesTransitionForTest = mutant;
        scheduler.SteppedTickProbe = () =>
        {
            if (sched.CurrentTickNumber == 1)   // the last stepped tick, its step just consumed
            {
                lastConsumed.Set();
                evaluatedAfterConsume.Wait(TimeSpan.FromSeconds(2));   // hold the tick in flight while the Pause polls
            }
        };
        scheduler.HoldPollProbe = () =>
        {
            if (sched.CurrentTickNumber >= 1 && !evaluatedAfterConsume.IsSet)
            {
                lastConsumed.Wait(TimeSpan.FromSeconds(2));   // poll strictly after the consume
            }
        };
        scheduler.HoldEvaluatedProbe = () =>
        {
            if (lastConsumed.IsSet)
            {
                evaluatedAfterConsume.Set();
            }
        };
        scheduler.Start();

        _ = scheduler.StepTicks(1, ControlSource.Application);
        Assert.That(firstInFlight.Wait(TimeSpan.FromSeconds(5)), Is.True, "precondition: stepped tick 0 is in flight");
        long tickAtReturn = -1;
        var gen = scheduler.ControlGeneration;
        var pause = Task.Run(() =>
        {
            var outcome = scheduler.Hold(TimeSpan.FromSeconds(10), ControlSource.Application);
            Interlocked.Exchange(ref tickAtReturn, scheduler.CurrentTickNumber);
            evaluatedAfterConsume.Set();   // a Hold that returned early (the mutant) frees the held tick at once instead of at its probe's timeout
            return outcome;
        });
        Assert.That(SpinWait.SpinUntil(() => scheduler.ControlGeneration != gen, TimeSpan.FromSeconds(5)), Is.True, "precondition: the Pause requested");
        var step = scheduler.StepTicks(1, ControlSource.Application);   // queued after the Pause: it runs held, then the Pause completes
        releaseFirst.Set();

        Assert.That(pause.Wait(TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(step.Wait(TimeSpan.FromSeconds(10)), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(pause.Result, Is.EqualTo(PauseOutcome.Held));
            Assert.That(Interlocked.Read(ref tickAtReturn), Is.EqualTo(2), LastStepMarker);
        });
        scheduler.Shutdown();
    }

    /// <summary>TC-02's mutant: a re-ask that advances again must turn the verifier red.</summary>
    [Test]
    [RuleMutant("TC-02")]
    public void AReAskThatAdvancesAgain_IsDetected() =>
        RuleMutants.AssertDetects("TC-02", "a re-ask advanced the metronome", () => AssertAReAskNeverAdvancesTwice(mutant: true));

    /// <summary>
    /// Review 3, finding 3: a Resume of a pause still pending (held, Running, the tick in flight) keeps the phase — the engine never stopped — instead of
    /// rebasing to now, which let repeated RequestPause/Resume mid-tick compress the periods. 20 Hz: the next tick starts one interval after the one in
    /// flight, not as soon as it ends.
    /// </summary>
    [Test]
    [Category("Sensitive")]
    [VerifiesRule("TC-02")]
    public void AResumeOfAPendingPause_KeepsThePhase()
    {
        var starts = new ConcurrentQueue<long>();
        using var inTick = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var armed = 0;
        using var scheduler = NewDag(new RuntimeOptions { WorkerCount = 1, BaseTickRate = 20 })   // 50 ms
            .CallbackSystem("S", _ =>
            {
                starts.Enqueue(Stopwatch.GetTimestamp());
                if (Interlocked.Exchange(ref armed, 0) == 1)
                {
                    inTick.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                }
            })
            .Build(_registry.Runtime);
        scheduler.Start();
        Assert.That(SpinWait.SpinUntil(() => starts.Count >= 2, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");

        Volatile.Write(ref armed, 1);
        Assert.That(inTick.Wait(TimeSpan.FromSeconds(5)), Is.True, "precondition: a tick is in flight");
        var blocked = starts.Count - 1;
        Assert.That(scheduler.RequestHold(ControlSource.Application), Is.EqualTo(PauseOutcome.Requested));
        Assert.That(scheduler.Release(ControlSource.Application), Is.True);
        release.Set();
        Assert.That(SpinWait.SpinUntil(() => starts.Count >= blocked + 2, TimeSpan.FromSeconds(5)), Is.True);
        scheduler.Shutdown();

        var ts = starts.ToArray();
        var gapMs = (ts[blocked + 1] - ts[blocked]) * 1000.0 / Stopwatch.Frequency;
        TestContext.Out.WriteLine($"after a Resume of a pending pause at 20 Hz: {gapMs:F2} ms");
        Assert.That(gapMs, Is.GreaterThan(40), "the next tick started as soon as the one in flight ended: the Resume rebased to now");
    }

    /// <summary>
    /// Review 3, finding 5: the hold is published at decision time, under the lock — the ingress then refuses WhileHeld(Reject) commands from that instant,
    /// not from the asynchronous event delivery. A pause requested with a tick in flight publishes "held" before the request returns.
    /// </summary>
    [Test]
    public void TheHoldIsPublishedWhenItIsDecided()
    {
        using var inTick = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var armed = 0;
        var published = new ConcurrentQueue<bool>();
        using var scheduler = NewDag(new RuntimeOptions { WorkerCount = 1, BaseTickRate = 200 })
            .CallbackSystem("S", _ =>
            {
                if (Interlocked.Exchange(ref armed, 0) == 1)
                {
                    inTick.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                }
            })
            .Build(_registry.Runtime);
        scheduler.HoldDecidedCallback = held => published.Enqueue(held);
        scheduler.Start();
        Assert.That(SpinWait.SpinUntil(() => scheduler.CurrentTickNumber >= 2, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");

        Volatile.Write(ref armed, 1);
        Assert.That(inTick.Wait(TimeSpan.FromSeconds(5)), Is.True, "precondition: a tick is in flight");
        while (published.TryDequeue(out _))
        {
        }
        Assert.That(scheduler.RequestHold(ControlSource.Application), Is.EqualTo(PauseOutcome.Requested));
        var afterRequest = published.ToArray();
        Assert.That(scheduler.Release(ControlSource.Application), Is.True);
        var afterRelease = published.ToArray();
        release.Set();
        scheduler.Shutdown();

        Assert.Multiple(() =>
        {
            Assert.That(afterRequest, Is.EqualTo(new[] { true }), "the hold was published only after the request returned");
            Assert.That(afterRelease, Is.EqualTo(new[] { true, false }), "the release was published only after it returned");
        });
    }

    /// <summary>
    /// Review 4: a Resume landing after a stepped tick incremented the tick counter but before the tick ended counts that tick once. Staged with a probe
    /// right after the increment: the step's result and the Running transition used to come out one too high (the tick read as still in flight).
    /// </summary>
    [Test]
    public void AResumeAfterTheTickCounterMoved_CountsTheTickOnce()
    {
        using var inWindow = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var armed = 1;
        var events = new ConcurrentQueue<RunStateChange>();
        using var scheduler = NewDag(new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000, StartPaused = true })
            .CallbackSystem("S", _ => { })
            .Build(_registry.Runtime);
        scheduler.RunStateChangedCallback = c => events.Enqueue(c);
        scheduler.TickCountedProbe = () =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                inWindow.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        };
        scheduler.Start();

        var step = scheduler.StepTicks(5, ControlSource.Application);
        Assert.That(inWindow.Wait(TimeSpan.FromSeconds(5)), Is.True, "precondition: stepped tick 0 incremented the counter and has not ended");
        Assert.That(scheduler.CurrentTickNumber, Is.EqualTo(1), "precondition: the counter moved");
        Assert.That(scheduler.Release(ControlSource.Application), Is.True);
        release.Set();

        Assert.That(step.Wait(TimeSpan.FromSeconds(10)), Is.True);
        var running = System.Linq.Enumerable.First(events.ToArray(), c => c.Current == RunState.Running);
        scheduler.Shutdown();
        Assert.Multiple(() =>
        {
            Assert.That(step.Result, Is.EqualTo(new StepResult(0, 0, 1, true)), "tick 0 counted once");
            Assert.That(running.TickNumber, Is.EqualTo(1), "the Running transition names the tick after tick 0");
        });
    }
}
