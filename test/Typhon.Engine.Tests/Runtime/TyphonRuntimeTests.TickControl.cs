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

    /// <summary>AC 1.5: from Paused, Step(n) runs exactly n ticks back-to-back; the task completes at the boundary after the n-th, and the state is Paused.</summary>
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
            var task = runtime.Step(n);
            Assert.That(task.Wait(StepTimeoutMs), Is.True, "the step completed");
            var result = task.Result;

            Assert.Multiple(() =>
            {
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
    public void AHold_HoldsNoEpochNoUnitOfWorkAndNoTransaction()
    {
        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 1000 });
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
            Assert.That(dbe.RuntimeTicking, Is.True, "a hold must not disarm the off-tick guard");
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
}
