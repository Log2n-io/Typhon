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
}
