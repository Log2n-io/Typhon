using NUnit.Framework;
using System;
using System.Diagnostics;
using System.Threading;

namespace Typhon.Engine.Tests.Runtime;

/// <summary>
/// Tick control against the terminal states and from inside a tick (#1695): a fault wins over every control call (TC-03), and no control call made inside
/// a tick blocks (TC-05).
/// </summary>
partial class StrictTickAbortRuntimeTests
{
    /// <summary>AC 1.12 / TC-03: after an abort, Resume is refused, Step faults, and no tick ever runs again.</summary>
    [Test]
    [VerifiesRule("TC-03")]
    public void AfterAnAbort_ResumeIsRefused_StepFaults_AndNoTickRunsAgain()
    {
        using var dbe = SetupEngine();
        var aborted = 0;
        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            schedule.PublicTrack.DeclareDag("Test").CallbackSystem("Thrower", ctx =>
            {
                if (ctx.TickNumber == 3)
                {
                    throw new InvalidOperationException("boom");
                }
            });
        }, Strict());
        RunStateChange faulted = default;
        runtime.OnRunStateChanged += (_, c) =>
        {
            if (c.Current == RunState.Faulted)
            {
                faulted = c;
            }
        };
        runtime.OnTickAborted += (_, _) => Interlocked.Increment(ref aborted);   // deliberately does NOT stop the runtime
        runtime.Start();
        Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref aborted) == 1, TimeSpan.FromSeconds(5)), Is.True, "precondition: the tick aborted");

        var tick = runtime.CurrentTickNumber;
        var step = runtime.Step(5);
        Assert.Multiple(() =>
        {
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Faulted));
            Assert.That(faulted.Current, Is.EqualTo(RunState.Faulted), "the transition was reported");
            Assert.That(runtime.Resume(), Is.False, "a faulted runtime does not resume");
            Assert.That(step.IsFaulted, Is.True, "a faulted runtime does not step");
            Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Terminal));
        });

        Thread.Sleep(100);   // the stimulus: a hundred intervals at 1 kHz in which no tick may run
        Assert.That(runtime.CurrentTickNumber, Is.EqualTo(tick), "a tick ran after the abort");

        runtime.FatalStop();
        Assert.That(runtime.RunState, Is.EqualTo(RunState.Faulted), "Faulted wins over Stopped");
    }

    /// <summary>
    /// AC 1.13 / TC-05: Pause from a system body and from an in-tick item returns Requested without blocking, and the next tick does not start; from
    /// OnTickAborted it returns at once too (Terminal: the runtime is already faulted there).
    /// </summary>
    [Test]
    [VerifiesRule("TC-05")]
    public void APauseFromInsideATick_NeverBlocks_AndTheNextTickDoesNotStart([Values(1, 2)] int workers)
    {
        using var dbe = SetupEngine();
        var outcome = (PauseOutcome)255;
        long pausedIn = -1;
        var armed = 0;
        double blockedMs = -1;
        TyphonRuntime rt = null;
        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            schedule.PublicTrack.DeclareDag("Test").CallbackSystem("Pauser", ctx =>
            {
                if (Interlocked.Exchange(ref armed, 0) == 1)
                {
                    var sw = Stopwatch.StartNew();
                    outcome = rt.Pause();
                    blockedMs = sw.Elapsed.TotalMilliseconds;
                    Interlocked.Exchange(ref pausedIn, ctx.TickNumber);
                }
            });
        }, new RuntimeOptions { WorkerCount = workers, BaseTickRate = 1000 });
        rt = runtime;
        runtime.Start();
        Assert.That(SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= 3, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");

        Volatile.Write(ref armed, 1);
        Assert.That(SpinWait.SpinUntil(() => runtime.RunState == RunState.Paused, TimeSpan.FromSeconds(5)), Is.True, "the pause took effect");
        var tick = Interlocked.Read(ref pausedIn);
        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(PauseOutcome.Requested), "from a system body");
            // Blocking here would wait for the caller's own tick — forever — so any bound proves it; a generous one survives a loaded CI box.
            Assert.That(blockedMs, Is.LessThan(2_000), "the call blocked");
            Assert.That(runtime.CurrentTickNumber, Is.EqualTo(tick + 1), "the tick it was called in finished, and no tick started after it");
        });

        // From an in-tick item, run by a step out of the hold.
        var fromItem = (PauseOutcome)255;
        var item = runtime.WriteInTick((_, _) => fromItem = runtime.Pause(), DurabilityMode.Deferred);
        Assert.That(runtime.Step(3).Wait(TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(item.Wait(TimeSpan.FromSeconds(10)), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(fromItem, Is.EqualTo(PauseOutcome.Requested), "from an in-tick item");
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
            Assert.That(runtime.CurrentTickNumber, Is.EqualTo(tick + 2), "the item's pause preempted the step: one tick ran, not three");
        });

        runtime.Shutdown();
    }

    /// <summary>TC-05: Pause from OnTickAborted returns at once — the runtime is already faulted there, so the answer is Terminal.</summary>
    [Test]
    [VerifiesRule("TC-05")]
    public void APauseFromOnTickAborted_ReturnsAtOnce()
    {
        using var dbe = SetupEngine();
        var outcome = (PauseOutcome)255;
        var done = new ManualResetEventSlim(false);
        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            schedule.PublicTrack.DeclareDag("Test").CallbackSystem("Thrower", _ => throw new InvalidOperationException("boom"));
        }, StrictSingleWorker());
        runtime.OnTickAborted += (r, _) =>
        {
            outcome = r.Pause();
            done.Set();
            r.FatalStop();
        };
        runtime.Start();
        Assert.That(done.Wait(TimeSpan.FromSeconds(5)), Is.True, "Pause from OnTickAborted returned");
        Assert.That(outcome, Is.EqualTo(PauseOutcome.Terminal));
    }

    /// <summary>
    /// Review 1, finding 2: a stepped tick that aborts reports Faulted and nothing after it — before, the step's boundary then reported Paused, a
    /// transition out of a terminal state. The pending step faults.
    /// </summary>
    [Test]
    [VerifiesRule("TC-03")]
    public void AStepThatAborts_EndsTheEventStreamAtFaulted()
    {
        using var dbe = SetupEngine();
        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            schedule.PublicTrack.DeclareDag("Test").CallbackSystem("Thrower", ctx =>
            {
                if (ctx.TickNumber == 1)
                {
                    throw new InvalidOperationException("boom");
                }
            });
        }, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000, SystemExceptionPolicy = SystemExceptionPolicy.AbortTickAndStop, StartPaused = true });
        var events = new System.Collections.Concurrent.ConcurrentQueue<RunStateChange>();
        runtime.OnRunStateChanged += (_, c) => events.Enqueue(c);
        runtime.Start();

        var step = runtime.Step(2);   // the aborting tick 1 is the last of the budget: its boundary is the one that reached Paused
        Assert.That(() => step.Wait(TimeSpan.FromSeconds(10)), Throws.InstanceOf<AggregateException>(), "the step faulted");
        Thread.Sleep(100);   // the stimulus: room for a late boundary event, which must not come
        var all = events.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(step.IsFaulted, Is.True);
            Assert.That(System.Array.ConvertAll(all, c => c.Current), Is.EqualTo(new[] { RunState.Paused, RunState.Stepping, RunState.Faulted }),
                "the event stream ends at Faulted");
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Faulted));
        });
        runtime.FatalStop();
    }
}
