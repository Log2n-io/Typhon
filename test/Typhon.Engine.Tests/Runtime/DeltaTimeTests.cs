using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;

namespace Typhon.Engine.Tests.Runtime;

/// <summary>
/// The tick's time (#1695, rule TC-04): <see cref="TickContext.DeltaTime"/> is the fixed simulation step on every tick that runs, and the time scale
/// stretches the wall interval between ticks, never the step. The measurement is <see cref="TickContext.WallDeltaTime"/>.
/// </summary>
[TestFixture]
class DeltaTimeTests : TestBase<DeltaTimeTests>
{
    private DatabaseEngine SetupEngine()
    {
        var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        dbe.RegisterComponentFromAccessor<EcsPosition>();
        dbe.RegisterComponentFromAccessor<EcsVelocity>();
        dbe.InitializeArchetypes();
        return dbe;
    }

    private readonly record struct Sample(long Tick, float Dt, float WallDt, bool HeldBefore);

    private static TyphonRuntime Capturing(DatabaseEngine dbe, ConcurrentQueue<Sample> samples, RuntimeOptions options, Action<TickContext> body = null) =>
        TyphonRuntime.Create(dbe, schedule =>
        {
            schedule.PublicTrack.DeclareDag("Test").CallbackSystem("Capture", ctx =>
            {
                samples.Enqueue(new Sample(ctx.TickNumber, ctx.DeltaTime, ctx.WallDeltaTime, ctx.HeldBefore));
                body?.Invoke(ctx);
            });
        }, options);

    /// <summary>Was: "DeltaTime is 0 on the first tick, the measured interval after". Now the fixed step on every tick, tick 0 included (DEC-2, §11.2
    /// Q3).</summary>
    [Test]
    [VerifiesRule("TC-04")]
    public void DeltaTime_IsTheFixedStep_OnEveryTick_IncludingTheFirst()
    {
        using var dbe = SetupEngine();
        var samples = new ConcurrentQueue<Sample>();
        using var runtime = Capturing(dbe, samples, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 });

        runtime.Start();
        Assert.That(SpinWait.SpinUntil(() => samples.Count >= 5, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");
        runtime.Shutdown();

        var all = samples.ToArray();
        Assert.Multiple(() =>
        {
            foreach (var s in all)
            {
                Assert.That(s.Dt, Is.EqualTo(1f / 1000), $"tick {s.Tick}: DeltaTime is the fixed step, not a measurement");
            }
            Assert.That(all[0].Tick, Is.EqualTo(0));
            Assert.That(all[0].WallDt, Is.EqualTo(0f), "WallDeltaTime is 0 on the first tick");
            Assert.That(all.Skip(1).All(s => s.WallDt > 0f), Is.True, "WallDeltaTime measures the interval after the first tick");
        });
    }

    /// <summary>
    /// AC 1.8: slow motion stretches the wall interval and leaves the step alone — at 100 Hz and scale 0.5 the ticks are 20 ms apart and DeltaTime stays
    /// 10 ms. (The spec's 60 Hz x 200 ticks shortened to 100 Hz x 50 ticks: the metronome is absolute, so the mean over 49 intervals is as exact.)
    /// </summary>
    [Test]
    [Category("Sensitive")]
    [VerifiesRule("TC-04")]
    public void SlowMotion_StretchesTheWallInterval_NotTheStep()
    {
        using var dbe = SetupEngine();
        var samples = new ConcurrentQueue<Sample>();
        using var runtime = Capturing(dbe, samples, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 100 });
        runtime.TimeScale = 0.5;

        runtime.Start();
        Assert.That(SpinWait.SpinUntil(() => samples.Count >= 50, TimeSpan.FromSeconds(10)), Is.True, "precondition: it ticks");
        runtime.Shutdown();

        var all = samples.ToArray();
        var ring = runtime.Telemetry;
        var meanMs = Enumerable.Range(1, 49).Average(t => (double)ring.GetTick(t).WallDeltaMs);
        TestContext.Out.WriteLine($"scale 0.5 at 100 Hz: mean interval {meanMs:F3} ms over 49 intervals");
        Assert.Multiple(() =>
        {
            Assert.That(meanMs, Is.EqualTo(20.0).Within(2).Percent, "the wall interval is base / scale");
            foreach (var s in all)
            {
                Assert.That(s.Dt, Is.EqualTo(0.01f), $"tick {s.Tick}: the step is not scaled");
            }
            Assert.That(all.Skip(1).Average(s => s.WallDt), Is.EqualTo(0.020).Within(5).Percent, "WallDeltaTime measures the stretched interval");
            Assert.That(ring.GetTick(10).TimeScale, Is.EqualTo(0.5f), "the telemetry records the scale");
        });
    }

    /// <summary>
    /// AC 1.9: fast forward compresses the wall interval — scale 4 at 10 Hz is 25 ms — and unpaced runs ticks back-to-back; the overload level stays Normal
    /// throughout, because each tick is measured against the base budget, and DeltaTime stays the step.
    /// </summary>
    [Test]
    [Category("Sensitive")]
    [VerifiesRule("TC-04")]
    public void FastForward_CompressesTheWallInterval_AndUnpacedRunsBackToBack()
    {
        using var dbe = SetupEngine();
        var samples = new ConcurrentQueue<Sample>();
        using var runtime = Capturing(dbe, samples, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 10 });
        runtime.TimeScale = 4;

        runtime.Start();
        Assert.That(SpinWait.SpinUntil(() => samples.Count >= 41, TimeSpan.FromSeconds(10)), Is.True, "precondition: it ticks");
        var ring = runtime.Telemetry;
        var meanMs = Enumerable.Range(1, 40).Sum(t => ring.GetTick(t).WallDeltaMs) / 40.0;

        runtime.TimeScale = double.PositiveInfinity;
        var from = runtime.CurrentTickNumber + 2;
        Assert.That(SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= from + 200, TimeSpan.FromSeconds(10)), Is.True, "precondition: it ticks unpaced");
        runtime.Pause();
        var unpacedMs = Enumerable.Range(0, 200).Sum(i => ring.GetTick(from + i).WallDeltaMs) / 200.0;
        var level = runtime.CurrentOverloadLevel;
        runtime.Shutdown();

        TestContext.Out.WriteLine($"scale 4 at 10 Hz: mean interval {meanMs:F3} ms; unpaced: {unpacedMs:F4} ms");
        Assert.Multiple(() =>
        {
            Assert.That(meanMs, Is.EqualTo(25.0).Within(2).Percent, "scale 4: the wall interval is base / 4");
            Assert.That(unpacedMs, Is.LessThan(5.0), "unpaced: back-to-back, far below the 100 ms base interval");
            Assert.That(level, Is.EqualTo(OverloadLevel.Normal), "fast forward is not overload");
            Assert.That(samples.All(s => s.Dt == 0.1f), Is.True, "the step is 1 / BaseTickRate at every scale");
        });
    }

    /// <summary>The first tick after a hold reports HeldBefore, and its WallDeltaTime includes the time held.</summary>
    [Test]
    public void TheFirstTickAfterAHold_IsHeldBefore_AndItsWallDeltaIncludesTheHold()
    {
        using var dbe = SetupEngine();
        var samples = new ConcurrentQueue<Sample>();
        using var runtime = Capturing(dbe, samples, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 });
        runtime.Start();
        Assert.That(SpinWait.SpinUntil(() => samples.Count >= 3, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");
        Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Held));
        var resumeAt = runtime.CurrentTickNumber;
        Thread.Sleep(100);   // the stimulus: 100 ms held
        Assert.That(runtime.Resume(), Is.True);
        Assert.That(SpinWait.SpinUntil(() => runtime.CurrentTickNumber > resumeAt + 2, TimeSpan.FromSeconds(5)), Is.True);
        runtime.Shutdown();

        var after = samples.Where(s => s.Tick >= resumeAt).OrderBy(s => s.Tick).ToArray();
        var telemetry = runtime.Telemetry.GetTick(resumeAt);
        Assert.Multiple(() =>
        {
            Assert.That(after[0].HeldBefore, Is.True, "the first tick after the hold");
            Assert.That(after[0].WallDt, Is.GreaterThanOrEqualTo(0.1f), "its wall delta includes the 100 ms held");
            Assert.That(after[0].Dt, Is.EqualTo(0.001f), "the step does not");
            Assert.That(after[1].HeldBefore, Is.False, "only the first");
            Assert.That(telemetry.HeldBefore, Is.True);
            Assert.That(telemetry.WallDeltaMs, Is.GreaterThanOrEqualTo(100f));
        });
    }

    /// <summary>The setter refuses what is not a time scale: zero (one way to hold — Pause), negative, NaN, above MaxTimeScale; +∞ is unpaced.</summary>
    [Test]
    public void TimeScale_RefusesZeroNegativeNaNAndAboveTheMaximum()
    {
        using var dbe = SetupEngine();
        var samples = new ConcurrentQueue<Sample>();
        using var runtime = Capturing(dbe, samples, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 60, MaxTimeScale = 16 });
        Assert.Multiple(() =>
        {
            Assert.That(() => runtime.TimeScale = 0, Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(() => runtime.TimeScale = -1, Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(() => runtime.TimeScale = double.NaN, Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(() => runtime.TimeScale = 16.5, Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(() => runtime.TimeScale = double.NegativeInfinity, Throws.InstanceOf<ArgumentOutOfRangeException>());
            // Symmetric (review 1, finding 8): below 1 / MaxTimeScale the interval would grow without bound — at ~1e-14 it overflowed and ticks ran
            // back to back.
            Assert.That(() => runtime.TimeScale = 1.0 / 16.5, Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(() => runtime.TimeScale = 1e-15, Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(() => runtime.TimeScale = double.Epsilon, Throws.InstanceOf<ArgumentOutOfRangeException>());
        });
        runtime.TimeScale = 1.0 / 16;
        Assert.That(runtime.TimeScale, Is.EqualTo(1.0 / 16));
        runtime.TimeScale = 16;
        Assert.That(runtime.TimeScale, Is.EqualTo(16));
        runtime.TimeScale = double.PositiveInfinity;
        Assert.That(runtime.TimeScale, Is.EqualTo(double.PositiveInfinity));
        runtime.TimeScale = 0.25;
        Assert.That(runtime.TimeScale, Is.EqualTo(0.25));
    }
}
