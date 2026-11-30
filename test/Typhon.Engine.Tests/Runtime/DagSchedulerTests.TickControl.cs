using NUnit.Framework;
using System;
using System.Threading;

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
}
