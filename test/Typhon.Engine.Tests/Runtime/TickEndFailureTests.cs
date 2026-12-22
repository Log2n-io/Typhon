using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests.Runtime;

/// <summary>
/// A tick whose flush fails, or that throws outside any system (#1819). The throw used to escape to the tick driver's safety net, which latched nothing: a
/// step completed "normally" with zero ticks for one whose systems had run and committed, and a host retrying on that zero applied its input twice.
/// </summary>
[TestFixture]
internal sealed class TickEndFailureTests : TestBase<TickEndFailureTests>
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    private GatedWalFileIO _wal;

    protected override IWalFileIO CreateWalFileIO() => _wal = new GatedWalFileIO();

    protected override void ConfigureEngineOptions(DatabaseEngineOptions o)
    {
        base.ConfigureEngineOptions(o);
        o.Wal.UseFUA = true;
        o.Resources.CheckpointIntervalMs = int.MaxValue;
        o.Resources.CheckpointDirtyPageThresholdPercent = 0;
    }

    private DatabaseEngine SetupEngine()
    {
        var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        return dbe;
    }

    private static void SpawnOne(Transaction tx)
    {
        var a = new CompA(1);
        tx.Spawn<CompAArch>(CompAArch.A.Set(in a));
    }

    /// <summary>
    /// Holds the WAL writer inside a write of an earlier batch, so a tick can append while nothing becomes durable. Releasing it with
    /// <see cref="GatedWalFileIO.FailFlush"/> set kills the writer on its next explicit flush, with the tick's records still not durable.
    /// </summary>
    private void HoldWriter(DatabaseEngine dbe)
    {
        _wal.Hold();
        using (var uow = dbe.CreateUnitOfWork(DurabilityMode.Deferred))
        using (var tx = uow.CreateTransaction())
        {
            SpawnOne(tx);
            tx.Commit();
        }

        Assert.That(_wal.WriterHeld.Wait(Bound), Is.True, "premise: the writer is held");
    }

    private void KillWriter(DatabaseEngine dbe)
    {
        _wal.FailFlush = true;
        dbe.WalManager.RequestFlush();
        _wal.Release();
    }

    private static Exception FaultOf(Task task)
    {
        Assert.That(((IAsyncResult)task).AsyncWaitHandle.WaitOne(Bound), Is.True, "the task never completed");
        Assert.That(task.Status, Is.EqualTo(TaskStatus.Faulted), "the task must fault");
        return task.Exception!.InnerException;
    }

    /// <summary>The control and the injected case of #1819, on both tick paths and on a step made from a hold and from a running engine.</summary>
    [Test]
    [CancelAfter(30_000)]
    [VerifiesRule("TC-03")]
    public void AStepWhoseFlushFails_Faults_AndTheRuntimeIsTerminal([Values] bool fail, [Values(1, 2)] int workers, [Values] bool fromRunning)
    {
        using var dbe = SetupEngine();
        var calls = 0;
        var aborts = 0;
        TickOutcome aborted = default;
        using var appended = new ManualResetEventSlim();
        using var rt = TyphonRuntime.Create(dbe, s => s.PublicTrack.DeclareDag("Test").CallbackSystem("Edit", ctx =>
        {
            SpawnOne(ctx.Transaction);
            Interlocked.Increment(ref calls);
        }), new RuntimeOptions { StartPaused = !fromRunning, WorkerCount = workers, BaseTickRate = 200 });
        rt.OnTickAborted += (_, o) =>
        {
            aborted = o;
            Interlocked.Increment(ref aborts);
        };
        try
        {
            HoldWriter(dbe);
            dbe.CommitAfterAppendProbe = appended.Set;
            // More than one tick: the failing one must be the last to run. Before Start, so the running case cannot have a tick in flight that waits on the
            // held writer before the step's first one: without StartPaused the step's hold is a running step's.
            var step = rt.Step(3);
            rt.Start();
            Assert.That(appended.Wait(Bound), Is.True, "premise: the tick appended");
            if (fail)
            {
                var pending = rt.WriteInTick((_, _) => { }, DurabilityMode.Deferred);
                KillWriter(dbe);
                Assert.That(FaultOf(step).InnerException, Is.InstanceOf<WalWriteException>());
                Assert.That(() => FaultOf(pending), Throws.Nothing, "in-tick work no tick will serve is failed, not left waiting");
                Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref aborts) != 0, Bound), Is.True, "the host is told");
                Assert.Multiple(() =>
                {
                    Assert.That(calls, Is.EqualTo(1), "no tick runs after the failing one");
                    Assert.That(aborts, Is.EqualTo(1));
                    Assert.That(aborted.Reason, Is.EqualTo(TickOutcomeReason.FlushFailure));
                    Assert.That(aborted.FailedSystemName, Is.EqualTo("<tick flush>"));
                    Assert.That(rt.LastTickOutcome.Reason, Is.EqualTo(TickOutcomeReason.FlushFailure));
                    Assert.That(rt.RunState, Is.EqualTo(RunState.Faulted));
                    Assert.That(rt.Resume(), Is.False);
                    Assert.That(rt.Step().IsFaulted, Is.True);
                });
            }
            else
            {
                _wal.Release();
                Assert.That(step.Wait(Bound), Is.True);
                Assert.Multiple(() =>
                {
                    Assert.That(step.Result.Executed, Is.EqualTo(3));
                    Assert.That(aborts, Is.Zero);
                    Assert.That(rt.RunState, Is.EqualTo(RunState.Paused));
                });
            }
        }
        finally
        {
            dbe.CommitAfterAppendProbe = null;
            _wal.Release();
            rt.FatalStop();
        }
    }

    /// <summary>
    /// A system abort and a dead WAL on one tick. The flush's throw skipped the terminal notification while the abort latch stopped every boundary from
    /// completing the step: the caller waited for good.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    [VerifiesRule("TC-03")]
    public void AnAbortWhoseFlushAlsoFails_StillFaultsTheStep_AndNamesTheSystem()
    {
        using var dbe = SetupEngine();
        var aborts = 0;
        using var threw = new ManualResetEventSlim();
        using var rt = TyphonRuntime.Create(dbe, s => s.PublicTrack.DeclareDag("Test").CallbackSystem("Thrower", _ =>
        {
            threw.Set();
            throw new InvalidOperationException("boom");
        }), new RuntimeOptions { StartPaused = true, WorkerCount = 1, SystemExceptionPolicy = SystemExceptionPolicy.AbortTickAndStop });
        rt.OnTickAborted += (_, _) => Interlocked.Increment(ref aborts);
        rt.Start();
        try
        {
            HoldWriter(dbe);   // its records are published and not durable, so the tick's flush waits on them
            var step = rt.Step();
            Assert.That(threw.Wait(Bound), Is.True);
            KillWriter(dbe);
            Assert.That(FaultOf(step).InnerException!.Message, Is.EqualTo("boom"));
            Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref aborts) == 1, Bound), Is.True, "OnTickAborted fires");
            Assert.That(rt.LastTickOutcome.Reason, Is.EqualTo(TickOutcomeReason.SystemException), "the failure that came first");
        }
        finally
        {
            _wal.Release();
            rt.FatalStop();
        }
    }

    /// <summary>A flush whose deadline expires on a healthy WAL is reported and counted, and the runtime keeps going.</summary>
    [Test]
    [CancelAfter(30_000)]
    [NonParallelizable]   // swaps the process-wide timeout options
    public void AFlushThatTimesOut_CountsTheTick_AndIsNotTerminal()
    {
        using var dbe = SetupEngine();
        var calls = 0;
        using var rt = TyphonRuntime.Create(dbe, s => s.PublicTrack.DeclareDag("Test").CallbackSystem("Edit", ctx =>
        {
            SpawnOne(ctx.Transaction);
            Interlocked.Increment(ref calls);
        }), new RuntimeOptions { StartPaused = true, WorkerCount = 1 });
        Exception reported = null;
        rt.Scheduler.UnhandledExceptionCallback = (_, _, ex) => reported = ex;
        rt.Start();
        var saved = TimeoutOptions.Current.DefaultUowTimeout;
        try
        {
            HoldWriter(dbe);
            TimeoutOptions.Current.DefaultUowTimeout = TimeSpan.FromMilliseconds(100);
            var step = rt.Step();
            Assert.That(step.Wait(Bound), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(step.Result, Is.EqualTo(new StepResult(0, 0, 1, false)), "the tick ran and counts");
                Assert.That(rt.LastTickOutcome.Reason, Is.EqualTo(TickOutcomeReason.FlushFailure));
                Assert.That(reported, Is.InstanceOf<TyphonTimeoutException>());
                Assert.That(rt.RunState, Is.EqualTo(RunState.Paused));
            });

            TimeoutOptions.Current.DefaultUowTimeout = saved;
            _wal.Release();
            Assert.That(rt.Step().Wait(Bound), Is.True);
            Assert.That(rt.LastTickOutcome.Succeeded, Is.True, "the next flush covers both ticks");
            Assert.That(calls, Is.EqualTo(2));
        }
        finally
        {
            TimeoutOptions.Current.DefaultUowTimeout = saved;
            _wal.Release();
            rt.Shutdown();
        }
    }

    /// <summary>
    /// A throw on the tick driver before any system ran: the step faults with it and the runtime holds, resumable. The tick ends as any other, so what
    /// in-tick work wrote is fenced, its unit of work is released and its number is never run twice.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public void AThrowingOnFirstTick_FaultsTheStep_AndTheRuntimeHolds([Values(1, 2)] int workers, [Values] bool startPaused)
    {
        using var dbe = SetupEngine();
        var calls = 0;
        using var rt = TyphonRuntime.Create(dbe, s =>
            s.PublicTrack.DeclareDag("Test").CallbackSystem("Count", _ => Interlocked.Increment(ref calls)),
            new RuntimeOptions { StartPaused = startPaused, WorkerCount = workers, BaseTickRate = 200 });
        rt.OnFirstTick += _ => throw new InvalidOperationException("first");
        var uows = dbe.UowRegistry.ActiveCount;
        var step = rt.Step(3);   // before Start: with StartPaused false this is a running step
        rt.Start();
        Assert.That(FaultOf(step).InnerException!.Message, Is.EqualTo("first"));
        Assert.Multiple(() =>
        {
            Assert.That(rt.RunState, Is.EqualTo(RunState.Paused), "the step's hold is reached before its task completes");
            Assert.That(rt.LastTickOutcome.Reason, Is.EqualTo(TickOutcomeReason.TickStartFailure));
            Assert.That(calls, Is.Zero, "no system of that tick ran, and no tick after it");
            Assert.That(dbe.UowRegistry.ActiveCount, Is.EqualTo(uows), "the tick's unit of work was released");
        });

        var again = rt.Step(2);
        Assert.That(again.Wait(Bound), Is.True);
        Assert.That(again.Result, Is.EqualTo(new StepResult(1, 2, 2, false)));
        Assert.That(calls, Is.EqualTo(2));
        rt.Shutdown();
    }

    /// <summary>Two steps whose sum passes int.MaxValue: the budget wrapped negative, no tick ran and neither task completed.</summary>
    [Test]
    [CancelAfter(30_000)]
    public void StepsThatAddPastIntMaxValue_StillRun()
    {
        using var dbe = SetupEngine();
        using var rt = TyphonRuntime.Create(dbe, s => s.PublicTrack.DeclareDag("Test").CallbackSystem("Idle", _ => { }),
            new RuntimeOptions { StartPaused = true, WorkerCount = 1 });
        var a = rt.Step(int.MaxValue);
        var b = rt.Step(int.MaxValue);
        rt.Start();
        Assert.That(SpinWait.SpinUntil(() => rt.CurrentTickNumber > 2, Bound), Is.True, "the stepped ticks run");
        Assert.That(rt.Pause(Bound), Is.EqualTo(PauseOutcome.Held));
        Assert.That(Task.WaitAll([a, b], Bound), Is.True);
        Assert.That(a.Result.Preempted && b.Result.Preempted, Is.True);
        rt.Shutdown();
    }

    /// <summary>
    /// Deferred commands that cannot be applied (a duplicate unique key) lose themselves and nothing else: the tick is fenced, flushed and counted. The throw
    /// used to skip the fence of a tick whose systems had committed and run the same tick number again.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    [VerifiesRule("TP-01a")]
    public void DeferredCommandsThatFail_DoNotCostTheTickItsFenceOrItsNumber([Values(1, 2)] int workers, [Values] bool parallelFence)
    {
        using var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        dbe.RegisterComponentFromAccessor<TickEndKey>();
        dbe.InitializeArchetypes();
        using (var tx = dbe.CreateQuickTransaction())
        {
            tx.Spawn<TickEndKeyed>(TickEndKeyed.Key.Set(new TickEndKey { Id = 7 }));
            tx.Commit();
        }

        var ticks = new System.Collections.Concurrent.ConcurrentQueue<long>();
        using var rt = TyphonRuntime.Create(dbe, s => s.PublicTrack.DeclareDag("Test").CallbackSystem("Collide", ctx =>
        {
            ticks.Enqueue(ctx.TickNumber);
            ctx.Commands.Spawn<TickEndKeyed>(TickEndKeyed.Key.Set(new TickEndKey { Id = 7 }));
        }), new RuntimeOptions { StartPaused = true, WorkerCount = workers, EnableParallelFence = parallelFence });
        Exception reported = null;
        rt.Scheduler.UnhandledExceptionCallback = (_, _, ex) => reported = ex;
        var journals = 0;
        rt.SubscriptionsJournalObserver = _ => journals++;   // the last statement of a tick's end
        rt.Start();
        var step = rt.Step(2);
        Assert.That(step.Wait(Bound), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(step.Result, Is.EqualTo(new StepResult(0, 1, 2, false)));
            Assert.That(ticks, Is.EqualTo(new long[] { 0, 1 }), "no tick number runs twice");
            Assert.That(journals, Is.EqualTo(2), "both ticks reached their end, past the fence and the flush");
            Assert.That(rt.LastTickOutcome.Reason, Is.EqualTo(TickOutcomeReason.EntityCommandFailure));
            Assert.That(reported, Is.Not.Null, "the host is told");
        });
        rt.Shutdown();
    }

    /// <summary>Steps made and preempted before Start complete: Start used to enter Paused with them still pending.</summary>
    [Test]
    [CancelAfter(30_000)]
    public void AStepPausedBeforeStart_CompletesPreempted([Values] bool startPaused)
    {
        using var dbe = SetupEngine();
        using var rt = TyphonRuntime.Create(dbe, s => s.PublicTrack.DeclareDag("Test").CallbackSystem("Idle", _ => { }),
            new RuntimeOptions { StartPaused = startPaused, WorkerCount = 1 });
        var step = rt.Step(2);
        rt.RequestPause();
        rt.Start();
        Assert.That(step.Wait(Bound), Is.True, "the step never completed");
        Assert.That(step.Result, Is.EqualTo(new StepResult(0, -1, 0, true)));
        Assert.That(rt.RunState, Is.EqualTo(RunState.Paused));
        rt.Shutdown();
    }

    /// <summary>The application's overload handler runs once the tick is over: its throw reaches the host and costs neither the tick's count nor the step.</summary>
    [Test]
    [CancelAfter(30_000)]
    public void AThrowingOverloadHandler_DoesNotCostTheTick()
    {
        using var dbe = SetupEngine();
        var calls = 0;
        using var rt = TyphonRuntime.Create(dbe, s => s.PublicTrack.DeclareDag("Test").CallbackSystem("Idle", _ => Interlocked.Increment(ref calls)),
            new RuntimeOptions { StartPaused = true, WorkerCount = 1, BaseTickRate = 1_000_000, Overload = new OverloadOptions { EscalationTicks = 1 } });
        var threw = 0;
        rt.OnCriticalOverload += _ =>
        {
            threw++;
            throw new InvalidOperationException("overload");
        };
        rt.Start();
        var step = rt.Step(200);   // every tick overruns 1 us
        Assert.That(step.Wait(Bound), Is.True);
        Assert.That(threw, Is.GreaterThan(0), "premise: the handler ran");
        Assert.That(step.Result, Is.EqualTo(new StepResult(0, 199, 200, false)));
        Assert.That(calls, Is.EqualTo(200), "no tick ran twice");
        rt.Shutdown();
    }

    /// <summary>A throwing OnShutdown still stops the scheduler, and the pending step is canceled before the handler runs, so the handler may wait on it.</summary>
    [Test]
    [CancelAfter(30_000)]
    public void AThrowingOnShutdown_StillStops_AndThePendingStepIsCanceledFirst()
    {
        using var dbe = SetupEngine();
        using var rt = TyphonRuntime.Create(dbe, s => s.PublicTrack.DeclareDag("Test").CallbackSystem("Idle", _ => { }), new RuntimeOptions { WorkerCount = 1 });
        rt.Start();
        var step = rt.Step(int.MaxValue);
        var canceledInHandler = false;
        rt.OnShutdown += _ =>
        {
            canceledInHandler = SpinWait.SpinUntil(() => step.IsCanceled, Bound);
            throw new InvalidOperationException("shutdown");
        };
        var stopped = 0;
        rt.OnRunStateChanged += (_, c) => stopped += c.Current == RunState.Stopped ? 1 : 0;
        Assert.That(rt.Shutdown, Throws.InvalidOperationException.With.Message.EqualTo("shutdown"));
        Assert.That(canceledInHandler, Is.True);
        Assert.That(stopped, Is.EqualTo(1), "the scheduler was shut down");
    }

    /// <summary>
    /// A step made right after a stepped tick took its budget counts from the next tick. Stamped apart from that decision, it claimed the tick in flight and
    /// reported four ticks for three.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public void AStepLandingAtATicksEntry_DoesNotClaimThatTick()
    {
        using var dbe = SetupEngine();
        using var rt = TyphonRuntime.Create(dbe, s => s.PublicTrack.DeclareDag("Test").CallbackSystem("Idle", _ => { }),
            new RuntimeOptions { StartPaused = true, WorkerCount = 1 });
        Task<StepResult> second = null;
        rt.Scheduler.SteppedTickProbe = () =>
        {
            rt.Scheduler.SteppedTickProbe = null;
            second = rt.Step(3);
        };
        rt.Start();
        var first = rt.Step();
        Assert.That(first.Wait(Bound) && second.Wait(Bound), Is.True);
        Assert.That(second.Result, Is.EqualTo(new StepResult(1, 3, 3, false)));
        Assert.That(rt.CurrentTickNumber, Is.EqualTo(4));
        rt.Shutdown();
    }

    /// <summary>A pause during a step's last tick preempts nothing: every tick asked for ran.</summary>
    [Test]
    [CancelAfter(30_000)]
    public void APauseDuringAStepsLastTick_DoesNotReportItPreempted()
    {
        using var dbe = SetupEngine();
        TyphonRuntime runtime = null;
        using var rt = TyphonRuntime.Create(dbe, s => s.PublicTrack.DeclareDag("Test").CallbackSystem("Pauser", ctx =>
        {
            if (ctx.TickNumber == 1)
            {
                runtime.RequestPause();
            }
        }), new RuntimeOptions { StartPaused = true, WorkerCount = 1 });
        runtime = rt;
        rt.Start();
        var step = rt.Step(2);
        Assert.That(step.Wait(Bound), Is.True);
        Assert.That(step.Result, Is.EqualTo(new StepResult(0, 1, 2, false)));
        rt.Shutdown();
    }

    /// <summary>
    /// A tick that cannot get its unit of work wrote nothing: it is dropped whole, its number runs again, and a Resume reports the tick that really comes next.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    [VerifiesRule("TC-03")]
    public void ATickDroppedBeforeItsUnitOfWork_DoesNotCount_AndResumeReportsTheNextTick()
    {
        using var dbe = SetupEngine();
        using var rt = TyphonRuntime.Create(dbe, s => s.PublicTrack.DeclareDag("Test").CallbackSystem("Idle", _ => { }),
            new RuntimeOptions { StartPaused = true, WorkerCount = 1 });
        rt.TickPublishStateObserver = _ => throw new InvalidOperationException("early");   // the start hook, before the unit of work
        rt.Start();
        Assert.That(FaultOf(rt.Step()).InnerException!.Message, Is.EqualTo("early"));
        Assert.That(rt.CurrentTickNumber, Is.Zero, "nothing ran, so nothing counts");
        Assert.That(rt.LastTickOutcome.Reason, Is.EqualTo(TickOutcomeReason.TickStartFailure));

        rt.TickPublishStateObserver = null;
        RunStateChange resumed = default;
        rt.OnRunStateChanged += (_, c) => resumed = c.Current == RunState.Running ? c : resumed;
        rt.Resume();
        Assert.That(resumed.TickNumber, Is.Zero, "the resume names the next tick to run");
        rt.Shutdown();
    }
}

[Component("Typhon.Test.TickEndKey", 1)]
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
public struct TickEndKey
{
    [Index]
    public int Id;
    public int Pad;
}

[Archetype]
public sealed partial class TickEndKeyed : Archetype<TickEndKeyed>
{
    public static readonly Comp<TickEndKey> Key = Register<TickEndKey>();
}
