using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests.Runtime;

/// <summary>
/// A hold uses the drain <see cref="TyphonRuntime.Shutdown"/> uses (#1695, rule TC-01): it never splits a tick, and a shutdown of a held runtime has nothing
/// to wait for.
/// </summary>
partial class ShutdownDrainTests
{
    private DatabaseEngine SpatialEngine(out EntityId mover)
    {
        var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        dbe.RegisterComponentFromAccessor<ShutdownDrainPos>();
        dbe.ConfigureSpatialGrid(SpatialGridConfig.Flat(new Vector2(0, 0), new Vector2(World, World), 100f));
        dbe.InitializeArchetypes();

        using (var tx = dbe.CreateQuickTransaction())
        {
            var start = new ShutdownDrainPos { Bounds = new AABB2F { MinX = 10f, MinY = 10f, MaxX = 11f, MaxY = 11f } };
            mover = tx.Spawn<ShutdownDrainUnit>(ShutdownDrainUnit.Pos.Set(in start));
            tx.Commit();
        }

        dbe.WriteTickFence(1);
        return dbe;
    }

    /// <summary>
    /// AC 1.1: a Pause landing while a system is blocked does not return until that tick has finished — its fence included, so the entity the system moved
    /// answers where it went. Staged: the system holds its tick open until the pause has been requested.
    /// </summary>
    [Test]
    [VerifiesRule("TC-01")]
    public void APauseDuringATick_ReturnsOnlyOnceThatTickIsFenced()
    {
        var dbe = SpatialEngine(out var mover);
        using var moved = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var moves = 0;
        long movedTick = -1;
        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            schedule.PublicTrack.DeclareDag("Test").CallbackSystem("Mover", ctx =>
            {
                if (Interlocked.Increment(ref moves) != 1)
                {
                    return;
                }

                var target = ctx.Transaction.OpenMut(mover);
                var pos = target.Read(ShutdownDrainUnit.Pos);
                pos.Bounds = new AABB2F { MinX = 900f, MinY = 900f, MaxX = 901f, MaxY = 901f };
                target.Set(ShutdownDrainUnit.Pos, pos);
                Interlocked.Exchange(ref movedTick, ctx.TickNumber);
                moved.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            });
        }, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 200, CostBasedChunking = false });
        runtime.Start();

        Assert.That(moved.Wait(TimeSpan.FromSeconds(10)), Is.True, "precondition: the system ran");
        var gen = runtime.ControlGeneration;
        var pause = Task.Run(() => runtime.Pause());
        Assert.That(SpinWait.SpinUntil(() => runtime.ControlGeneration != gen, TimeSpan.FromSeconds(10)), Is.True, "precondition: the pause was requested");
        Assert.That(pause.Wait(50), Is.False, "Pause returned while the tick it must wait for was still in flight");
        release.Set();
        Assert.That(pause.Wait(TimeSpan.FromSeconds(20)), Is.True, "the pause returned");

        var tick = Interlocked.Read(ref movedTick);
        Assert.Multiple(() =>
        {
            Assert.That(pause.Result, Is.EqualTo(PauseOutcome.Held));
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
            Assert.That(runtime.LastTickOutcome.TickNumber, Is.EqualTo(tick), "the last tick to finish is the one that was in flight");
            Assert.That(runtime.CurrentTickNumber, Is.EqualTo(tick + 1), "no tick started after it");
            Assert.That(Near(dbe, 900f), Does.Contain(mover), "the moved entity answers where it went: its tick was fenced");
            Assert.That(Near(dbe, 10f), Does.Not.Contain(mover), "and no longer where it was");
        });

        runtime.Shutdown();
    }

    /// <summary>AC 1.11: a Shutdown of a held runtime has no tick to wait for — it returns at once and runs OnShutdown; a pending step is cancelled.</summary>
    [Test]
    [Category("Sensitive")]   // the 50 ms bound is wall clock
    public void AShutdownWhileHeld_ReturnsAtOnce_RunsOnShutdown_AndCancelsAPendingStep()
    {
        var dbe = SpatialEngine(out _);
        var shutdownRan = 0;
        using (var runtime = TyphonRuntime.Create(dbe, schedule => schedule.PublicTrack.DeclareDag("Test").CallbackSystem("Noop", _ => { }),
                   new RuntimeOptions { WorkerCount = 2, BaseTickRate = 200 }))
        {
            runtime.OnShutdown += _ => Interlocked.Increment(ref shutdownRan);
            runtime.Start();
            Assert.That(SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= 3, TimeSpan.FromSeconds(5)), Is.True, "precondition: it ticks");
            Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Held));

            var sw = Stopwatch.StartNew();
            runtime.Shutdown();
            sw.Stop();
            TestContext.Out.WriteLine($"Shutdown of a held runtime: {sw.Elapsed.TotalMilliseconds:F2} ms");
            Assert.Multiple(() =>
            {
                Assert.That(sw.Elapsed.TotalMilliseconds, Is.LessThan(50), "a held runtime has no tick to wait for");
                Assert.That(Volatile.Read(ref shutdownRan), Is.EqualTo(1), "OnShutdown ran");
                Assert.That(runtime.RunState, Is.EqualTo(RunState.Stopped));
            });
        }

        // A step pending at the stop: a budget far larger than the ticks the stop leaves it.
        var dbe2 = dbe;
        using var stepping = TyphonRuntime.Create(dbe2, schedule => schedule.PublicTrack.DeclareDag("Test2").CallbackSystem("Slow", _ => Thread.SpinWait(2000)),
            new RuntimeOptions { WorkerCount = 2, BaseTickRate = 200, StartPaused = true });
        stepping.Start();
        var pending = stepping.Step(1_000_000);
        Assert.That(SpinWait.SpinUntil(() => stepping.CurrentTickNumber >= 3, TimeSpan.FromSeconds(5)), Is.True, "precondition: it steps");
        stepping.Shutdown();
        Assert.Multiple(() =>
        {
            Assert.That(() => pending.Wait(TimeSpan.FromSeconds(5)), Throws.InstanceOf<AggregateException>());
            Assert.That(pending.IsCanceled, Is.True, "a step pending at the stop is cancelled");
        });
    }
}
