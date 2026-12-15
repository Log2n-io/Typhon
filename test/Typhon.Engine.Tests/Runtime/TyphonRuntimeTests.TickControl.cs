using NUnit.Framework;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Typhon.Engine.Internals;

namespace Typhon.Engine.Tests.Runtime;

/// <summary>
/// Tick control on a real runtime (#1695, design Runtime/17 §4): a hold that runs nothing and holds nothing, steps that run exactly N ticks, StartPaused,
/// and the terminal states.
/// </summary>
partial class TyphonRuntimeTests
{
    private const int StepTimeoutMs = 10_000;

    /// <summary>A runtime with one counting system; <paramref name="runs"/> counts its runs.</summary>
    private static TyphonRuntime CountingRuntime(DatabaseEngine dbe, StrongBox<int> runs, RuntimeOptions options, Action<TickContext> body = null) =>
        TyphonRuntime.Create(dbe, schedule =>
        {
            schedule.PublicTrack.DeclareDag("Test").CallbackSystem("Count", ctx =>
            {
                Interlocked.Increment(ref runs.Value);
                body?.Invoke(ctx);
            });
        }, options);

    private sealed class StrongBox<T>
    {
        public T Value;
    }

    /// <summary>AC 1.2 / TC-01: held for 500 ms, no tick runs and the tick driver is parked on its idle event — no polling.</summary>
    [Test]
    [VerifiesRule("TC-01")]
    public void AHeldRuntime_RunsNoTick_AndItsTickDriverIsParked()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 1000 });
        runtime.Start();
        Assert.That(SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= 5, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");

        var idle = runtime.Scheduler.IdleWaitCount;
        Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Held));
        Assert.That(SpinWait.SpinUntil(() => runtime.Scheduler.IdleWaitCount > idle, TimeSpan.FromSeconds(5)), Is.True, "precondition: parked");

        var tick = runtime.CurrentTickNumber;
        var ran = Volatile.Read(ref runs.Value);
        var newest = runtime.Telemetry.NewestTick;
        var parks = runtime.Scheduler.IdleWaitCount;
        Thread.Sleep(500);   // the stimulus: half a second held

        Assert.Multiple(() =>
        {
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
            Assert.That(runtime.CurrentTickNumber, Is.EqualTo(tick), "the tick number moved while held");
            Assert.That(Volatile.Read(ref runs.Value), Is.EqualTo(ran), "a system ran while held");
            Assert.That(runtime.Telemetry.NewestTick, Is.EqualTo(newest), "a tick was recorded while held");
            Assert.That(runtime.Scheduler.IdleWaitCount, Is.EqualTo(parks), "the tick driver left its idle wait while held: it polls");
        });

        Assert.That(runtime.Resume(), Is.True);
        Assert.That(SpinWait.SpinUntil(() => runtime.CurrentTickNumber > tick + 2, TimeSpan.FromSeconds(5)), Is.True, "it ticks again after the resume");
        runtime.Shutdown();
    }

    /// <summary>AC 1.5: from Paused, Step(n) runs exactly n ticks back-to-back; the task completes at the boundary after the n-th, and the state is
    /// Paused.</summary>
    [TestCase(1)]
    [TestCase(7)]
    [TestCase(100)]
    public void StepFromPaused_RunsExactlyNTicks(int n)
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 50, StartPaused = true });
        runtime.Start();
        Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));

        for (var round = 0; round < 2; round++)
        {
            var before = runtime.CurrentTickNumber;
            // #1802: sample at publication, before the caller can finish registering a late waiter. The timer can consume the budget without the lock.
            var stampPending = false;
            runtime.Scheduler.StepBudgetPublishedProbe = pending => stampPending = pending;
            var task = runtime.Step(n);
            Assert.That(task.Wait(StepTimeoutMs), Is.True, "the step completed");
            var result = task.Result;

            Assert.Multiple(() =>
            {
                Assert.That(stampPending, Is.True, "the timer could consume the first step and skip stamping its waiter");
                Assert.That(runtime.CurrentTickNumber, Is.EqualTo(before + n), "exactly n ticks");
                Assert.That(Volatile.Read(ref runs.Value), Is.EqualTo((round + 1) * n), "the system ran once per tick");
                Assert.That(result, Is.EqualTo(new StepResult(before, before + n - 1, n, false)));
                // Completed after tick n's publish: the outcome is published before the frames, the tick number moves after the telemetry.
                Assert.That(runtime.LastTickOutcome.TickNumber, Is.EqualTo(before + n - 1));
                Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
            });
        }

        runtime.Shutdown();
    }

    /// <summary>
    /// AC 1.6: Step(n) while Running runs the n paced ticks that START after the call — the tick in flight is not one of them — then holds, and the n-th
    /// tick's published state carries HoldsAfter (the frame flag PAUSED). Staged: the call is made while a tick is held open.
    /// </summary>
    [TestCase(1)]
    [TestCase(3)]
    public void StepWhileRunning_RunsTheNTicksThatStartAfterTheCall_ThenHolds(int n)
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var inTick = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        long blockedTick = -1;
        var armed = 0;
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 200 }, ctx =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                Interlocked.Exchange(ref blockedTick, ctx.TickNumber);
                inTick.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });
        var published = new ConcurrentDictionary<long, TickPublishState>();
        runtime.TickPublishStateObserver = state => published[state.TickNumber] = state;
        runtime.Start();
        Assert.That(SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= 3, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");

        Volatile.Write(ref armed, 1);
        Assert.That(inTick.Wait(TimeSpan.FromSeconds(5)), Is.True, "precondition: a tick is in flight");
        var t = Interlocked.Read(ref blockedTick);
        var task = runtime.Step(n);
        release.Set();
        Assert.That(task.Wait(StepTimeoutMs), Is.True, "the step completed");

        Assert.Multiple(() =>
        {
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
            Assert.That(runtime.CurrentTickNumber, Is.EqualTo(t + 1 + n), "the tick in flight, then exactly n more");
            Assert.That(task.Result, Is.EqualTo(new StepResult(t + 1, t + n, n, false)));
            for (var k = t; k <= t + n; k++)
            {
                Assert.That(published.TryGetValue(k, out var s), Is.True, $"tick {k} published its state");
                Assert.That(s.HoldsAfter, Is.EqualTo(k == t + n), $"tick {k}: HoldsAfter (PAUSED) only on the n-th tick");
                Assert.That(s.Kind, Is.EqualTo(TickKind.Normal), $"tick {k}: a running step's ticks are paced, Normal ticks");
            }
        });

        runtime.Shutdown();
    }

    /// <summary>AC 1.7: StartPaused runs no tick until a step, and OnFirstTick fires on the first stepped tick.</summary>
    [Test]
    public void StartPaused_RunsNoTickUntilAStep_AndOnFirstTickFiresOnTheFirstSteppedTick()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 1000, StartPaused = true });
        var firstTicks = new ConcurrentQueue<long>();
        runtime.OnFirstTick += ctx => firstTicks.Enqueue(ctx.TickNumber);
        var changes = new ConcurrentQueue<RunStateChange>();
        runtime.OnRunStateChanged += (_, c) => changes.Enqueue(c);

        runtime.Start();
        var parked = SpinWait.SpinUntil(() => runtime.Scheduler.IdleWaitCount > 0, TimeSpan.FromSeconds(5));
        Thread.Sleep(100);   // the stimulus: a hundred intervals at 1 kHz in which nothing may tick

        Assert.Multiple(() =>
        {
            Assert.That(parked, Is.True, "the tick driver parked before tick 0");
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
            Assert.That(runtime.CurrentTickNumber, Is.EqualTo(0));
            Assert.That(Volatile.Read(ref runs.Value), Is.EqualTo(0));
            Assert.That(firstTicks, Is.Empty, "OnFirstTick fired before any tick ran");
        });

        Assert.That(runtime.Step().Wait(StepTimeoutMs), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(firstTicks, Is.EqualTo(new[] { 0L }), "OnFirstTick, once, on the first stepped tick");
            Assert.That(runtime.CurrentTickNumber, Is.EqualTo(1));
            Assert.That(changes, Is.EqualTo(new[]
            {
                new RunStateChange(RunState.NotStarted, RunState.Paused, 0, ControlSource.Application),
                new RunStateChange(RunState.Paused, RunState.Stepping, 0, ControlSource.Application),
                new RunStateChange(RunState.Stepping, RunState.Paused, 1, ControlSource.Engine),
            }));
        });

        runtime.Shutdown();
    }

    /// <summary>
    /// AC 1.18 / TC-07: a hold holds nothing — no epoch pin (the minimum active epoch follows the global one), no unit of work, no transaction — and the
    /// off-tick guard stays armed.
    /// </summary>
    [Test]
    [VerifiesRule("TC-07")]
    public void AHold_HoldsNoEpochNoUnitOfWorkAndNoTransaction() => AssertAHoldHoldsNothing(mutant: false);

    /// <summary>TC-07's mutant: a hold that disarms the off-tick guard (UnnoteTicking on Paused) must turn the verifier red.</summary>
    [Test]
    [RuleMutant("TC-07")]
    public void AHoldThatDisarmsTheOffTickGuard_IsDetected() =>
        RuleMutants.AssertDetects("TC-07", HoldGuardMarker, () => AssertAHoldHoldsNothing(mutant: true));

    private const string HoldGuardMarker = "a hold must not disarm the off-tick guard";

    private void AssertAHoldHoldsNothing(bool mutant)
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 1000 });
        runtime.MutantUnnoteTickingWhileHeldForTest = mutant;
        runtime.Start();
        Assert.That(SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= 5, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");
        Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Held));

        var epochs = dbe.EpochManager;
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(500);
        var samples = 0;
        while (DateTime.UtcNow < deadline)
        {
            var global = epochs.BumpEpochForRetire();
            Assert.Multiple(() =>
            {
                Assert.That(epochs.MinActiveEpoch, Is.EqualTo(global), "an epoch is pinned while held");
                Assert.That(dbe.UowRegistry.ActiveCount, Is.EqualTo(0), "a unit of work is open while held");
                Assert.That(dbe.TransactionChain.ActiveCount, Is.EqualTo(0), "a transaction is open while held");
            });
            samples++;
            Thread.Sleep(20);
        }

        Assert.Multiple(() =>
        {
            Assert.That(samples, Is.GreaterThan(5));
            Assert.That(dbe.RuntimeTicking, Is.True, HoldGuardMarker);
            // Public WriteTickFence keeps refusing while held: no host may fence a runtime's world between two of its ticks.
            Assert.That(() => dbe.WriteTickFence(long.MaxValue / 2), Throws.InvalidOperationException, HoldGuardMarker + " (WriteTickFence)");
        });
        runtime.Shutdown();
    }

    /// <summary>
    /// AC 1.19 / TC-03: FatalStop while Paused leaves the runtime Stopped for good (Resume refused, Step faulted), and FatalStop with a step pending cancels
    /// it.
    /// </summary>
    [Test]
    [VerifiesRule("TC-03")]
    public void FatalStop_WhilePaused_IsTerminal_AndCancelsAPendingStep()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var inTick = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var block = 0;
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000, StartPaused = true }, _ =>
        {
            if (Volatile.Read(ref block) == 1)
            {
                inTick.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });
        runtime.Start();
        Assert.That(runtime.Step(2).Wait(StepTimeoutMs), Is.True, "precondition: it steps");

        // A step whose first tick is held open: pending when the stop lands.
        Volatile.Write(ref block, 1);
        var pending = runtime.Step(5);
        Assert.That(inTick.Wait(TimeSpan.FromSeconds(5)), Is.True, "precondition: a stepped tick is in flight");

        runtime.FatalStop();
        release.Set();

        Assert.Multiple(() =>
        {
            Assert.That(() => pending.Wait(StepTimeoutMs), Throws.InstanceOf<AggregateException>(), "the pending step ended");
            Assert.That(pending.IsCanceled, Is.True, "the pending step was cancelled by the stop");
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Stopped));
            Assert.That(runtime.Resume(), Is.False, "a stopped runtime does not resume");
            Assert.That(runtime.Step().IsFaulted, Is.True, "a stopped runtime does not step");
            Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Terminal));
        });
    }

    /// <summary>
    /// Pause and Resume while stepping: the remaining budget is dropped and the pending task completes Preempted; a Pause before Start makes Start come up
    /// Paused; steps while stepping add their budgets.
    /// </summary>
    [Test]
    public void Preemption_BudgetsAdd_AndAPauseBeforeStart()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var inTick = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var block = 0;
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 }, _ =>
        {
            if (Interlocked.Exchange(ref block, 0) == 1)
            {
                inTick.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });

        Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Held), "a pause before Start");
        runtime.Start();
        Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused), "Start came up paused");

        // Budgets add: a step queued while the first stepped tick is held open joins its budget, and both tasks complete at the boundary.
        Volatile.Write(ref block, 1);
        var first = runtime.Step(2);
        Assert.That(inTick.Wait(TimeSpan.FromSeconds(5)), Is.True, "precondition: a stepped tick is in flight");
        var second = runtime.Step(3);
        release.Set();
        Assert.That(Task.WaitAll([first, second], StepTimeoutMs), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(runtime.CurrentTickNumber, Is.EqualTo(5), "2 + 3 ticks");
            Assert.That(first.Result, Is.EqualTo(new StepResult(0, 4, 5, false)), "the first step ran until the shared boundary");
            Assert.That(second.Result, Is.EqualTo(new StepResult(1, 4, 4, false)), "the second counted from the tick after the one in flight");
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
        });

        // Pause while stepping: the remaining budget is dropped, the task completes Preempted at the boundary after the tick in flight.
        inTick.Reset();
        release.Reset();
        Volatile.Write(ref block, 1);
        var preempted = runtime.Step(1000);
        Assert.That(inTick.Wait(TimeSpan.FromSeconds(5)), Is.True, "precondition: a stepped tick is in flight");
        var pause = Task.Run(() => runtime.Pause());
        Assert.That(SpinWait.SpinUntil(() => pause.IsCompleted, 50), Is.False, "Pause returned with a tick in flight");
        release.Set();
        Assert.That(pause.Wait(StepTimeoutMs), Is.True);
        Assert.That(preempted.Wait(StepTimeoutMs), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(pause.Result, Is.EqualTo(PauseOutcome.Held));
            Assert.That(preempted.Result.Preempted, Is.True);
            Assert.That(preempted.Result.Executed, Is.EqualTo(1), "only the tick in flight ran");
            Assert.That(runtime.CurrentTickNumber, Is.EqualTo(6));
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
        });

        // Resume while stepping: Running at once, the task Preempted.
        inTick.Reset();
        release.Reset();
        Volatile.Write(ref block, 1);
        var resumed = runtime.Step(1000);
        Assert.That(inTick.Wait(TimeSpan.FromSeconds(5)), Is.True, "precondition: a stepped tick is in flight");
        Assert.That(runtime.Resume(), Is.True);
        release.Set();
        Assert.That(resumed.Wait(StepTimeoutMs), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(resumed.Result.Preempted, Is.True);
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Running));
        });

        runtime.Shutdown();
    }

    /// <summary>
    /// Review 1, finding 1: run-state events arrive in the order the transitions were decided — every event's Previous is the last event's Current —
    /// whatever thread decided them. Before ordered delivery, a Step's wake could let the stepped tick's Paused overtake the caller's Stepping.
    /// </summary>
    [Test]
    public void RunStateEvents_AreDeliveredInTheOrderTheyWereDecided()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 1000, StartPaused = true });
        var events = new ConcurrentQueue<RunStateChange>();
        runtime.OnRunStateChanged += (_, c) => events.Enqueue(c);
        runtime.Start();

        for (var i = 0; i < 200; i++)
        {
            Assert.That(runtime.Step().Wait(StepTimeoutMs), Is.True);
            if (i % 50 == 25)
            {
                // A resume and a pause decided on two threads, racing the driver's own transitions.
                Assert.That(runtime.Resume(), Is.True);
                var pause = Task.Run(() => runtime.Pause());
                Assert.That(pause.Wait(StepTimeoutMs), Is.True);
            }
        }
        runtime.Shutdown();

        var all = events.ToArray();
        Assert.That(all[0].Previous, Is.EqualTo(RunState.NotStarted));
        for (var i = 1; i < all.Length; i++)
        {
            Assert.That(all[i].Previous, Is.EqualTo(all[i - 1].Current),
                $"event {i} ({all[i].Previous} -> {all[i].Current}) does not follow event {i - 1} ({all[i - 1].Previous} -> {all[i - 1].Current})");
        }
        Assert.That(all[^1].Current, Is.EqualTo(RunState.Stopped));
    }

    /// <summary>Review 1, finding 5: a Step before Start under StartPaused steps out of the start hold instead of hanging.</summary>
    [Test]
    public void AStepBeforeStart_UnderStartPaused_RunsItsTicks()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 1000, StartPaused = true });
        var step = runtime.Step(3);
        runtime.Start();

        Assert.That(step.Wait(StepTimeoutMs), Is.True, "the step taken before Start never completed");
        Assert.Multiple(() =>
        {
            Assert.That(step.Result, Is.EqualTo(new StepResult(0, 2, 3, false)));
            Assert.That(runtime.CurrentTickNumber, Is.EqualTo(3));
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
        });
        runtime.Shutdown();
    }

    /// <summary>
    /// A Step before Start without StartPaused is a running step (§4.4): nothing is held, so the first tick that starts after the call — tick 0 — is the
    /// first of its <c>n</c>, and the runtime holds after tick <c>n - 1</c>. SWG's measured run relies on this exact stop (#1710).
    /// </summary>
    [Test]
    public void AStepBeforeStart_WithoutStartPaused_RunsTicksZeroToNMinusOne_ThenHolds()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 1000 });
        var step = runtime.Step(3);
        Assert.That(runtime.RunState, Is.EqualTo(RunState.NotStarted), "a step before Start does not start the runtime");
        runtime.Start();

        Assert.That(step.Wait(StepTimeoutMs), Is.True, "the step taken before Start never completed");
        Assert.Multiple(() =>
        {
            Assert.That(step.Result, Is.EqualTo(new StepResult(0, 2, 3, false)));
            Assert.That(runs.Value, Is.EqualTo(3), "exactly n ticks ran");
            Assert.That(runtime.CurrentTickNumber, Is.EqualTo(3));
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
        });
        runtime.Shutdown();
    }

    /// <summary>
    /// Review 1, finding 6: a Step while a pause is still Requested (the tick in flight not finished) makes the engine Stepping — it is held throughout —
    /// and a Pause() waiting meanwhile returns Held once the stepped ticks have run and Paused is reached, never Requested off the tick.
    /// </summary>
    [Test]
    public void AStepWhileAPauseIsRequested_IsStepping_AndThePauseReturnsHeld()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var inTick = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        long blockedTick = -1;
        var armed = 0;
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 200 }, ctx =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                Interlocked.Exchange(ref blockedTick, ctx.TickNumber);
                inTick.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });
        runtime.Start();
        Assert.That(SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= 3, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");

        Volatile.Write(ref armed, 1);
        Assert.That(inTick.Wait(TimeSpan.FromSeconds(5)), Is.True, "precondition: a tick is in flight");
        var t = Interlocked.Read(ref blockedTick);
        runtime.RequestPause();
        // The waiting Pause's own request must land BEFORE the Step: a pause decided after a step preempts it (the latest intent wins).
        var gen = runtime.ControlGeneration;
        var pause = Task.Run(() => runtime.Pause());
        Assert.That(SpinWait.SpinUntil(() => runtime.ControlGeneration != gen, TimeSpan.FromSeconds(5)), Is.True, "precondition: the Pause requested its hold");
        var step = runtime.Step(2);
        var during = runtime.RunState;
        release.Set();

        Assert.That(step.Wait(StepTimeoutMs), Is.True);
        Assert.That(pause.Wait(StepTimeoutMs), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(during, Is.EqualTo(RunState.Stepping), "held with a step budget is Stepping, not Running");
            Assert.That(pause.Result, Is.EqualTo(PauseOutcome.Held), "the waiting Pause returned before Paused was reached");
            Assert.That(runtime.CurrentTickNumber, Is.EqualTo(t + 3), "the tick in flight, then the two stepped ticks");
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
        });
        runtime.Shutdown();
    }

    /// <summary>TC-05 (review 1, finding 9): Pause() from an off-tick command handler returns Requested at once instead of draining on the receive
    /// thread.</summary>
    [Test]
    [VerifiesRule("TC-05")]
    public void APauseFromAnOffTickHandler_NeverBlocks()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var inTick = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var armed = 0;
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 200 }, _ =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                inTick.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });
        runtime.Start();
        Assert.That(SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= 3, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");
        Volatile.Write(ref armed, 1);
        Assert.That(inTick.Wait(TimeSpan.FromSeconds(5)), Is.True, "precondition: a tick is in flight");

        PauseOutcome outcome;
        OffTickHandlerScope.Enter();   // what the receive thread does around an off-tick handler
        try
        {
            outcome = runtime.Pause();
        }
        finally
        {
            OffTickHandlerScope.Exit();
        }
        release.Set();

        Assert.That(outcome, Is.EqualTo(PauseOutcome.Requested), "Pause drained on the receive thread instead of returning");
        Assert.That(SpinWait.SpinUntil(() => runtime.RunState == RunState.Paused, TimeSpan.FromSeconds(5)), Is.True, "the requested hold took effect");
        runtime.Shutdown();
    }

    /// <summary>
    /// TC-06 support (review 1, finding 10): the generation a remote hold was created under is returned with it, atomically, so a lease releases exactly
    /// that hold — and not one an application call has since replaced.
    /// </summary>
    [Test]
    public void ARemoteHoldReturnsItsGeneration_AndTheLeaseReleasesOnlyThatHold()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 1000 });
        runtime.Start();
        Assert.That(SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= 3, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");

        Assert.That(runtime.Pause(TimeSpan.FromSeconds(5), ControlSource.Remote, out var generation), Is.EqualTo(PauseOutcome.Held));
        Assert.That(runtime.ReleaseRemoteLease(generation), Is.True, "the lease releases the hold it was handed the generation of");
        Assert.That(runtime.RunState, Is.EqualTo(RunState.Running));

        Assert.That(runtime.RequestPause(ControlSource.Remote, out var second), Is.AnyOf(PauseOutcome.Held, PauseOutcome.Requested));
        Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Held), "an application pause replaces the remote one");
        Assert.Multiple(() =>
        {
            Assert.That(runtime.ReleaseRemoteLease(second), Is.False, "a lease must not release an application's pause");
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
        });
        runtime.Shutdown();
    }

    /// <summary>
    /// Review 1, finding 7: the initial transition is delivered after Start has returned, outside the runtime's lifecycle lock — so a handler that hands
    /// work to the tick gets it queued for a tick (not run inline as if the runtime had not started), and a handler that pauses does not deadlock.
    /// </summary>
    [Test]
    public void TheInitialTransition_IsDeliveredToAStartedRuntime()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 1000 });
        Task<long> queued = null;
        var paused = (PauseOutcome)255;
        runtime.OnRunStateChanged += (rt, c) =>
        {
            if (c.Previous == RunState.NotStarted)
            {
                queued = rt.WriteInTick((_, _) => { }, DurabilityMode.Deferred);
                paused = rt.Pause();
            }
        };

        var start = Task.Run(runtime.Start);
        Assert.That(start.Wait(StepTimeoutMs), Is.True, "Start deadlocked against a handler that paused");
        Assert.That(queued, Is.Not.Null, "the initial transition was delivered");
        Assert.That(runtime.Step().Wait(StepTimeoutMs), Is.True);
        Assert.That(queued.Wait(StepTimeoutMs), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(queued.Result, Is.GreaterThanOrEqualTo(0), "the handler's WriteInTick ran inline (tick -1): the runtime was not yet started");
            Assert.That(paused, Is.EqualTo(PauseOutcome.Held));
        });
        runtime.Shutdown();
    }

    /// <summary>
    /// Review 1, finding 1, case (c), staged: the Step's caller is held between waking the timer thread and delivering its Stepping, until the stepped
    /// tick has run and reached Paused. Delivered as decided, Stepping still comes first; raised by whichever thread got there first, Paused overtook it.
    /// </summary>
    [Test]
    [VerifiesRule("TC-01")]
    public void AStepsSteppingIsDeliveredBeforeItsPaused_EvenWhenTheTickWinsTheRace()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000, StartPaused = true });
        var events = new ConcurrentQueue<RunStateChange>();
        runtime.OnRunStateChanged += (_, c) => events.Enqueue(c);
        runtime.Start();
        runtime.Scheduler.StepWakeProbe = () =>
            SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= 1 && runtime.RunState == RunState.Paused, TimeSpan.FromSeconds(5));

        Assert.That(runtime.Step().Wait(StepTimeoutMs), Is.True);
        runtime.Scheduler.StepWakeProbe = null;
        Assert.That(SpinWait.SpinUntil(() => events.Count >= 3, TimeSpan.FromSeconds(5)), Is.True);
        Assert.That(System.Linq.Enumerable.Select(events, c => c.Current), Is.EqualTo(new[] { RunState.Paused, RunState.Stepping, RunState.Paused }),
            "the stepped tick's Paused overtook the Stepping that preceded it");
        runtime.Shutdown();
    }

    /// <summary>
    /// Review 2, finding 1: an OnRunStateChanged handler that waits on a Step does not hang. The handler runs on a non-timer drainer (the Start caller,
    /// delivering the initial transition); when step completions rode the ordered queue, the timer thread queued the completion behind the busy drainer
    /// and the handler waited on itself.
    /// </summary>
    [Test]
    public void AHandlerWaitingOnAStep_DoesNotHang()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000, StartPaused = true });
        var completed = (bool?)null;
        runtime.OnRunStateChanged += (rt, c) =>
        {
            if (c.Previous == RunState.NotStarted)
            {
                completed = rt.Step().Wait(TimeSpan.FromSeconds(5));
            }
        };

        var start = Task.Run(runtime.Start);
        Assert.That(start.Wait(TimeSpan.FromSeconds(10)), Is.True, "Start never returned");
        Assert.Multiple(() =>
        {
            Assert.That(completed, Is.True, "the handler's Step never completed: it waited on a completion queued behind its own delivery");
            Assert.That(runtime.CurrentTickNumber, Is.EqualTo(1));
        });
        runtime.Shutdown();
    }

    /// <summary>
    /// Review 2, finding 2: a Resume while a stepped tick is still in flight counts that tick — the preempted step's LastTick is the tick in flight and
    /// the Running transition names the tick after it — instead of reporting the counter, which advances only at the tick's end.
    /// </summary>
    [Test]
    public void AResumeDuringASteppedTick_CountsTheTickInFlight()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var inTick = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var block = 0;
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000, StartPaused = true }, _ =>
        {
            if (Interlocked.Exchange(ref block, 0) == 1)
            {
                inTick.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });
        var events = new ConcurrentQueue<RunStateChange>();
        runtime.OnRunStateChanged += (_, c) => events.Enqueue(c);
        runtime.Start();

        Volatile.Write(ref block, 1);
        var step = runtime.Step(5);
        Assert.That(inTick.Wait(TimeSpan.FromSeconds(5)), Is.True, "precondition: stepped tick 0 is in flight");
        Assert.That(runtime.Resume(), Is.True);
        release.Set();

        Assert.That(step.Wait(StepTimeoutMs), Is.True);
        Assert.That(SpinWait.SpinUntil(() => System.Linq.Enumerable.Any(events, c => c.Current == RunState.Running), TimeSpan.FromSeconds(5)), Is.True);
        var running = System.Linq.Enumerable.First(events, c => c.Current == RunState.Running);
        Assert.Multiple(() =>
        {
            Assert.That(step.Result, Is.EqualTo(new StepResult(0, 0, 1, true)), "the tick in flight is the last the preempted step ran");
            Assert.That(running.TickNumber, Is.EqualTo(1), "the Running transition names the tick after the one in flight");
        });
        runtime.Shutdown();
    }

    /// <summary>Review 2, finding 4: RuntimeOptions.MaxTimeScale must be finite and at least 1, or the scale range is empty or inverted.</summary>
    [Test]
    public void AMaxTimeScaleBelowOneOrNotFinite_IsRefusedAtCreate()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        Assert.Multiple(() =>
        {
            foreach (var max in new[] { 0.5, 0, -4, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            {
                Assert.That(() => CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 1, MaxTimeScale = max }),
                    Throws.InstanceOf<ArgumentOutOfRangeException>().With.Message.Contains("MaxTimeScale"), $"MaxTimeScale = {max}");
            }
        });
        using var accepted = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 1, MaxTimeScale = 1 });
        accepted.TimeScale = 1;
        Assert.That(accepted.TimeScale, Is.EqualTo(1));
    }

    /// <summary>A started runtime at 1 kHz, ticking, for the lease cases below.</summary>
    private TyphonRuntime RunningRuntime(DatabaseEngine dbe, StrongBox<int> runs)
    {
        var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 1000 });
        runtime.Start();
        Assert.That(SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= 3, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");
        return runtime;
    }

    /// <summary>
    /// TC-06, review 2 (Workbench HIGH): a lease expiring while a remote Step from running is still running cancels that step's pending hold — the engine
    /// keeps running and the step completes Preempted — instead of refusing (the engine was not yet held) and letting the step reach a remote hold no lease
    /// would ever release.
    /// </summary>
    [Test]
    public void ALeaseExpiringMidRemoteStep_CancelsTheStepsHold()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = RunningRuntime(dbe, runs);

        var step = runtime.Step(100_000, ControlSource.Remote, out var generation);   // 100 s of paced ticks: the lease lands mid-step
        Assert.That(runtime.ReleaseRemoteLease(generation), Is.True, "the lease cancels the remote's pending step");
        Assert.That(step.Wait(StepTimeoutMs), Is.True);
        var after = runtime.CurrentTickNumber;
        Assert.That(SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= after + 5, TimeSpan.FromSeconds(5)), Is.True, "the engine keeps running");
        Assert.Multiple(() =>
        {
            Assert.That(step.Result.Preempted, Is.True);
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Running));
        });
        runtime.Shutdown();
    }

    /// <summary>
    /// TC-06, the hold generation: reaching a running step's hold does not move it, so the lease releases the hold the remote step reached; a scale change
    /// (the application's, here) does not move it either.
    /// </summary>
    [Test]
    public void ARemoteRunningStepsHold_IsReleasedByItsLease_AScaleChangeNotwithstanding()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = RunningRuntime(dbe, runs);

        var step = runtime.Step(3, ControlSource.Remote, out var generation);
        Assert.That(step.Wait(StepTimeoutMs), Is.True);
        Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused), "precondition: the running step reached its hold");
        runtime.TimeScale = 2;
        Assert.That(runtime.HoldGeneration, Is.EqualTo(generation), "neither the step's boundary nor a scale change moves the hold generation");
        Assert.That(runtime.ReleaseRemoteLease(generation), Is.True);
        Assert.That(runtime.RunState, Is.EqualTo(RunState.Running));

        // An application scale change BEFORE the boundary: the pending step is still the remote's, and the lease cancels it.
        var pending = runtime.Step(100_000, ControlSource.Remote, out var pendingGeneration);
        runtime.TimeScale = 1;
        Assert.That(runtime.ReleaseRemoteLease(pendingGeneration), Is.True, "an application scale change must not strand the remote's step");
        Assert.That(pending.Wait(StepTimeoutMs), Is.True);
        Assert.That(runtime.RunState, Is.EqualTo(RunState.Running));
        runtime.Shutdown();
    }

    /// <summary>TC-06: remote Pause, then an application scale change: the lease still releases the remote's hold (the scale never moves the hold
    /// generation).</summary>
    [Test]
    public void ARemotePause_ThenAnApplicationScaleChange_IsStillReleasedByTheLease()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = RunningRuntime(dbe, runs);

        Assert.That(runtime.Pause(TimeSpan.FromSeconds(5), ControlSource.Remote, out var generation), Is.EqualTo(PauseOutcome.Held));
        var control = runtime.ControlGeneration;
        runtime.TimeScale = 0.5;
        runtime.SetTimeScale(0.25, ControlSource.Remote);
        Assert.Multiple(() =>
        {
            Assert.That(runtime.ControlGeneration, Is.Not.EqualTo(control), "a scale change moves the control generation (waits are abandoned)");
            Assert.That(runtime.HoldGeneration, Is.EqualTo(generation), "and never the hold generation");
            Assert.That(() => runtime.SetTimeScale(1e-9, ControlSource.Remote), Throws.InstanceOf<ArgumentOutOfRangeException>(),
                "the source overload validates");
        });
        Assert.That(runtime.ReleaseRemoteLease(generation), Is.True);
        Assert.That(runtime.RunState, Is.EqualTo(RunState.Running));
        runtime.Shutdown();
    }

    /// <summary>
    /// TC-06 ownership: an application's hold stays the application's. An application Pause then a remote Pause (whose generation is current) is not
    /// released by the lease; nor is a pending application running step a remote Pause landed on; and an application Step out of a remote pause takes it.
    /// </summary>
    [Test]
    public void AnApplicationsHold_IsNeverReleasedByALease()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = RunningRuntime(dbe, runs);

        // app Pause -> remote Pause: the remote's generation is current, the hold is still the application's.
        Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Held));
        runtime.RequestPause(ControlSource.Remote, out var overApp);
        Assert.Multiple(() =>
        {
            Assert.That(runtime.HoldGeneration, Is.EqualTo(overApp), "precondition: the remote's generation is the current one");
            Assert.That(runtime.ReleaseRemoteLease(overApp), Is.False, "a remote pause converted the application's hold into the remote's");
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
        });
        Assert.That(runtime.Resume(), Is.True);

        // remote Pause -> app Step: the application stepped out of the remote's pause and took the hold.
        Assert.That(runtime.Pause(TimeSpan.FromSeconds(5), ControlSource.Remote, out var remote), Is.EqualTo(PauseOutcome.Held));
        Assert.That(runtime.Step(1).Wait(StepTimeoutMs), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(runtime.ReleaseRemoteLease(remote), Is.False, "the lease released a hold the application had taken");
            Assert.That(runtime.ReleaseRemoteLease(runtime.HoldGeneration), Is.False, "even with the current generation: the hold is the application's");
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
        });
        Assert.That(runtime.Resume(), Is.True);

        // pending app running Step -> remote Pause: the pending step's hold was the application's, and stays so under the pause.
        var appStep = runtime.Step(100_000);
        runtime.RequestPause(ControlSource.Remote, out var onAppStep);
        Assert.Multiple(() =>
        {
            Assert.That(runtime.HoldGeneration, Is.EqualTo(onAppStep), "precondition: the remote's generation is the current one");
            Assert.That(runtime.ReleaseRemoteLease(onAppStep), Is.False, "a remote pause took a pending application step's hold");
        });
        Assert.That(appStep.Wait(StepTimeoutMs), Is.True);
        Assert.That(SpinWait.SpinUntil(() => runtime.RunState == RunState.Paused, TimeSpan.FromSeconds(5)), Is.True);
        runtime.Shutdown();
    }

    /// <summary>
    /// TC-06 (review 3): the StartPaused hold is the application's, whatever came before Start — a remote pause made before Start used to leave it
    /// Remote-owned, and a lease could then release the application's StartPaused hold.
    /// </summary>
    [Test]
    [VerifiesRule("TC-06")]
    public void TheStartPausedHold_IsApplicationOwned_EvenAfterARemotePauseBeforeStart()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 1000, StartPaused = true });
        runtime.RequestPause(ControlSource.Remote, out var beforeStart);
        runtime.Start();

        Assert.Multiple(() =>
        {
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
            Assert.That(runtime.HoldGeneration, Is.Not.EqualTo(beforeStart), "Start's StartPaused hold is a new hold");
            Assert.That(runtime.ReleaseRemoteLease(beforeStart), Is.False, "a lease released the StartPaused hold");
            Assert.That(runtime.ReleaseRemoteLease(runtime.HoldGeneration), Is.False, "even with the current generation: the hold is the application's");
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
        });
        runtime.Shutdown();
    }

    /// <summary>
    /// #1745: OnFirstTick belongs to tick 0. Subscribing after tick 0 ran without a handler throws, and the handler is never invoked — before, it
    /// was accepted and fired on the next tick.
    /// </summary>
    [Test]
    public void OnFirstTick_SubscribedAfterTheFirstTick_Throws_AndNeverFires()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 50, StartPaused = true });
        runtime.Start();
        Assert.That(runtime.Step(3).Wait(StepTimeoutMs), Is.True, "precondition: ticks 0-2 ran with no subscriber");

        var observed = new ConcurrentQueue<long>();
        var ex = Assert.Throws<InvalidOperationException>(() => runtime.OnFirstTick += ctx => observed.Enqueue(ctx.TickNumber));
        Assert.That(ex.Message, Does.Contain("Subscribe before Start"));
        Assert.That(runtime.Step(2).Wait(StepTimeoutMs), Is.True, "the step completed");

        Assert.That(observed, Is.Empty, "a late subscriber was handed a first tick");
        runtime.Shutdown();
    }

    /// <summary>#1745 control: a handler attached before Start sees exactly tick 0, once.</summary>
    [Test]
    public void OnFirstTick_AttachedBeforeStart_FiresOnTickZeroOnly()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 50, StartPaused = true });
        var observed = new ConcurrentQueue<long>();
        runtime.OnFirstTick += ctx => observed.Enqueue(ctx.TickNumber);
        runtime.Start();
        Assert.That(runtime.Step(5).Wait(StepTimeoutMs), Is.True, "the step completed");

        Assert.That(observed, Is.EqualTo(new long[] { 0 }));
        runtime.Shutdown();
    }
}
