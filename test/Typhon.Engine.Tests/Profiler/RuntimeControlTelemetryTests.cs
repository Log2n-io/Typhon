using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Typhon.Engine.Profiler;
using Typhon.Profiler;
using Typhon.Profiler.Events;

namespace Typhon.Engine.Tests.Profiler;

/// <summary>
/// Tick control's telemetry (#1695, design Runtime/17 §8): one <see cref="TraceEventKind.RuntimeControl"/> record per transition and per scale change,
/// steps never classified as catch-up, the first tick after a hold excluded from the interval, and the run state on the stats snapshot.
/// </summary>
[TestFixture]
[NonParallelizable] // drives the process-global profiler pipeline
internal sealed class RuntimeControlTelemetryTests : TestBase<RuntimeControlTelemetryTests>
{
    // A scale no other test sets: every record of this test's runtime carries it, which tells them apart from records other fixtures left buffered in their
    // thread slots (the profiler drains every slot).
    private const double MarkerScale = 3.25;

    [TearDown]
    public void TearDownProfiler()
    {
        try { TyphonProfiler.Stop(); } catch { /* a case that never started one, or already stopped it */ }
        TyphonProfiler.ResetForTests();
    }

    private static ProfilerSessionMetadata TraceMetadata() => new(
        systems: [], archetypes: [], componentTypes: [], workerCount: 0, baseTickRate: 1000f,
        startTimestamp: Stopwatch.GetTimestamp(), stopwatchFrequency: Stopwatch.Frequency, startedUtc: DateTime.UtcNow);

    private DatabaseEngine SetupEngine()
    {
        var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        dbe.RegisterComponentFromAccessor<EcsPosition>();
        dbe.InitializeArchetypes();
        return dbe;
    }

    /// <summary>AC 1.16: one RuntimeControl record per transition and per scale change, carrying the action, the new state, the source and the scale.</summary>
    [Test]
    public void EveryTransition_EmitsOneRuntimeControlRecord_AndStepsAreNeverCatchUp()
    {
        var changes = new ConcurrentQueue<RunStateChange>();
        using var observer = new TraceRingObserver(ResourceRegistry.Profiler, captureRawBytes: true);
        long stepFrom, stepTo;
        try
        {
            TyphonProfiler.AttachExporter(observer);
            TyphonProfiler.Start(ResourceRegistry.Profiler, TraceMetadata());

            using var dbe = SetupEngine();
            using var runtime = TyphonRuntime.Create(dbe, schedule => schedule.PublicTrack.DeclareDag("Test").CallbackSystem("Noop", _ => { }),
                new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000, StartPaused = true });
            runtime.OnRunStateChanged += (_, c) => changes.Enqueue(c);
            runtime.TimeScale = MarkerScale;
            runtime.Start();
            stepFrom = Stopwatch.GetTimestamp();
            Assert.That(runtime.Step(5).Wait(TimeSpan.FromSeconds(10)), Is.True);
            stepTo = Stopwatch.GetTimestamp();
            Assert.That(runtime.Resume(), Is.True);
            Assert.That(SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= 10, TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Held));
            runtime.Shutdown();
        }
        finally
        {
            TyphonProfiler.Stop();
        }

        var records = new List<RuntimeControlEventDto>();
        var waits = new List<SchedulerMetronomeWaitData>();
        foreach (var (kind, bytes) in observer.GetRecords())
        {
            if (kind == TraceEventKind.RuntimeControl)
            {
                var dto = RuntimeControlEventDto.Decode(bytes, 0, 1);
                if (dto.Scale == MarkerScale)
                {
                    records.Add(dto);
                }
            }
            else if (kind == TraceEventKind.SchedulerMetronomeWait)
            {
                waits.Add(SchedulerMetronomeEventCodec.DecodeWait(bytes));
            }
        }

        records.Sort((a, b) => a.TimestampUs.CompareTo(b.TimestampUs));
        var actions = records.Select(r => (RuntimeControlAction)r.Action).ToArray();
        var expectedChanges = changes.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(expectedChanges.Select(c => c.Current), Is.EqualTo(new[]
            {
                RunState.Paused, RunState.Stepping, RunState.Paused, RunState.Running, RunState.Paused, RunState.Stopped,
            }), "precondition: the transitions the runtime reported");
            Assert.That(actions, Is.EqualTo(new[]
            {
                RuntimeControlAction.SetScale, RuntimeControlAction.Start, RuntimeControlAction.Step, RuntimeControlAction.HoldReached,
                RuntimeControlAction.Resume, RuntimeControlAction.Pause, RuntimeControlAction.Stop,
            }), "one record per transition, plus the scale change");
            Assert.That(records.Skip(1).Select(r => (RunState)r.NewState), Is.EqualTo(expectedChanges.Select(c => c.Current)), "each carries its new state");
            Assert.That(records.Skip(1).Select(r => (ControlSource)r.Source), Is.EqualTo(expectedChanges.Select(c => c.Source)), "and its source");
            Assert.That(records[2].Steps, Is.EqualTo(5), "the step record carries its budget");
        });

        // Steps are never CatchUp: the waits that preceded the stepped ticks are Unpaced (3). Only checkable where the metronome span is on.
        if (TelemetryConfig.SchedulerMetronomeWaitActive)
        {
            var stepWaits = waits.Where(w => w.StartTimestamp >= stepFrom && w.StartTimestamp <= stepTo).ToArray();
            Assert.That(stepWaits, Is.Not.Empty, "the stepped ticks' waits were recorded");
            Assert.That(stepWaits.All(w => w.IntentClass == 3), Is.True,
                $"a step's wait is Unpaced, never CatchUp: {string.Join(",", stepWaits.Select(w => w.IntentClass))}");
        }
        else
        {
            TestContext.Out.WriteLine(
                "SchedulerMetronomeWait is off in this configuration: the intent is covered by MetronomeWaitIntent_StepsAndUnpacedAreUnpaced");
        }
    }

    /// <summary>The metronome-wait intent: a step or an unpaced target is Unpaced (3), never CatchUp (0), whatever its timestamps say.</summary>
    [Test]
    public void MetronomeWaitIntent_StepsAndUnpacedAreUnpaced()
    {
        Assert.Multiple(() =>
        {
            // A step's target is "now": start >= scheduled, which the CatchUp test alone would misreport as debt.
            Assert.That(DagScheduler.ClassifyMetronomeWait(scheduledTimestamp: 100, startTimestamp: 100, multiplier: 1, unpaced: true), Is.EqualTo(3));
            Assert.That(DagScheduler.ClassifyMetronomeWait(100, 150, 4, unpaced: true), Is.EqualTo(3), "Unpaced wins over CatchUp and Throttled");
            Assert.That(DagScheduler.ClassifyMetronomeWait(100, 150, 1, unpaced: false), Is.EqualTo(0), "CatchUp");
            Assert.That(DagScheduler.ClassifyMetronomeWait(100, 50, 2, unpaced: false), Is.EqualTo(1), "Throttled");
            Assert.That(DagScheduler.ClassifyMetronomeWait(100, 50, 1, unpaced: false), Is.EqualTo(2), "Headroom");
        });
    }

    /// <summary>
    /// The first tick after a hold reports TickIntervalMs 0 with HeldBefore (the raw interval in WallDeltaMs), and the stats snapshot carries the run state,
    /// the scales and the missed ticks.
    /// </summary>
    [Test]
    public void TheTickAfterAHold_ReportsNoInterval_AndTheSnapshotCarriesTheRunState()
    {
        using var dbe = SetupEngine();
        using var runtime = TyphonRuntime.Create(dbe, schedule => schedule.PublicTrack.DeclareDag("Test").CallbackSystem("Noop", _ => { }),
            new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 });
        runtime.Start();
        Assert.That(SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= 520, TimeSpan.FromSeconds(5)), Is.True,
            "precondition: it ticks (more than the window below)");
        Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Held));
        var held = runtime.ReadStats();
        var first = runtime.CurrentTickNumber;
        Thread.Sleep(50);   // the stimulus: a hold
        runtime.TimeScale = 0.5;
        Assert.That(runtime.Resume(), Is.True);
        Assert.That(SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= first + 20, TimeSpan.FromSeconds(5)), Is.True);
        var running = runtime.ReadStats();
        runtime.Shutdown();

        var after = runtime.Telemetry.GetTick(first);
        var next = runtime.Telemetry.GetTick(first + 1);
        Assert.Multiple(() =>
        {
            Assert.That(after.HeldBefore, Is.True);
            Assert.That(after.TickIntervalMs, Is.EqualTo(0f), "the hold is not a slow tick");
            Assert.That(after.WallDeltaMs, Is.GreaterThanOrEqualTo(50f), "the raw interval, the hold included");
            Assert.That(next.HeldBefore, Is.False);
            Assert.That(next.TickIntervalMs, Is.GreaterThan(0f));
            Assert.That(next.TimeScale, Is.EqualTo(0.5f));

            Assert.That(held.RunState, Is.EqualTo(RunState.Paused));
            Assert.That(held.AchievedTimeScale, Is.EqualTo(0), "nothing advances while held");
            Assert.That(running.RunState, Is.EqualTo(RunState.Running));
            Assert.That(running.TimeScale, Is.EqualTo(0.5));
            Assert.That(running.AchievedTimeScale, Is.GreaterThan(0), "it advances");
            Assert.That(running.TicksInWindow, Is.EqualTo(500), "ReadStats(0) is one wall second at scale 0.5: 500 ticks, not 1 000");
            Assert.That(running.MissedTicks, Is.GreaterThanOrEqualTo(0L));
        });
    }
}
