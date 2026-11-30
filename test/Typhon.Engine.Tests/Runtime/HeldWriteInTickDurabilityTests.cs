using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System;
using System.Runtime.InteropServices;
using System.Threading;
using Typhon.Engine.Internals;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests.Runtime;

// Own archetype: ArchetypeRegistry is process-global and unsynchronised across parallel fixtures (#720).
[Component("Typhon.Test.HeldWriteInTick.Sv", 1, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential)]
struct HeldWriteInTickSv
{
    [Field]
    public int Value;

    [Field]
    public int Pad;
}

[Archetype]
partial class HeldWriteInTickUnit : Archetype<HeldWriteInTickUnit>
{
    public static readonly Comp<HeldWriteInTickSv> Data = Register<HeldWriteInTickSv>();
}

/// <summary>
/// AC 1.15 (#1695): the held-edit path is <see cref="TyphonRuntime.WriteInTick"/>, unchanged. A SingleVersion write handed to a held runtime waits for the
/// next tick that runs, is applied and fenced there, and survives a crash — the WAL holds it, so it is not AP-01's phantom (an in-place write a checkpoint
/// persisted with no record behind it).
/// </summary>
/// <remarks>
/// Its own fixture rather than a case of <c>OffTickWriteGuardTests</c>, whose engine has no real WAL to recover from. Periodic checkpoints are off, so after
/// the crash the data file still holds the value from before the write, and only the WAL can bring the write back: a recovered value proves the fence
/// logged it.
/// </remarks>
[TestFixture]
[NonParallelizable]
internal sealed class HeldWriteInTickDurabilityTests : TestBase<HeldWriteInTickDurabilityTests>
{
    protected override IWalFileIO CreateWalFileIO() => new WalFileIO();

    protected override void ConfigureEngineOptions(DatabaseEngineOptions o)
    {
        base.ConfigureEngineOptions(o);
        o.Resources.CheckpointIntervalMs = int.MaxValue;
    }

    private static DatabaseEngine Open(IServiceScope scope)
    {
        var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
        dbe.RegisterComponentFromAccessor<HeldWriteInTickSv>();
        dbe.InitializeArchetypes();
        return dbe;
    }

    [Test]
    [VerifiesRule("EW-02")]
    public void AWriteInTickQueuedWhileHeld_IsAppliedOnTheNextStep_Fenced_AndSurvivesACrash()
    {
        EntityId id;
        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = Open(scope);
            using (var tx = dbe.CreateQuickTransaction(DurabilityMode.Immediate))
            {
                id = tx.Spawn<HeldWriteInTickUnit>(HeldWriteInTickUnit.Data.Set(new HeldWriteInTickSv { Value = -1 }));
                Assert.That(tx.Commit(), Is.True);
            }
            Assert.That(dbe.CheckpointManager.ForceCheckpointAndWait(TimeSpan.FromSeconds(10)), Is.True, "precondition: the spawn is checkpointed");

            using (var runtime = TyphonRuntime.Create(dbe, schedule => schedule.PublicTrack.DeclareDag("Test").CallbackSystem("Noop", _ => { }),
                       new RuntimeOptions { WorkerCount = 2, BaseTickRate = 1000, StartPaused = true }))
            {
                runtime.Start();
                Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));

                // Off the tick an SV write is refused (EW-02, unchanged by the hold); handed to the tick it is legal.
                using (var offTick = dbe.CreateQuickTransaction())
                {
                    Assert.That(() => offTick.OpenMut(id).Set(HeldWriteInTickUnit.Data, new HeldWriteInTickSv { Value = 7 }),
                        Throws.InvalidOperationException.With.Message.Contains("EW-02"), "a hold widens nothing: off-tick SV writes still throw");
                }

                var write = runtime.WriteInTick((tx, _) => tx.OpenMut(id).Set(HeldWriteInTickUnit.Data, new HeldWriteInTickSv { Value = 42 }),
                    DurabilityMode.GroupCommit);
                Assert.Multiple(() =>
                {
                    Assert.That(write.Wait(100), Is.False, "a held runtime ran the write");
                    Assert.That(runtime.ReadStats().InTickQueueDepth, Is.EqualTo(1), "the write waits in the queue");
                });

                Assert.That(runtime.Step().Wait(TimeSpan.FromSeconds(10)), Is.True);
                Assert.That(write.Wait(TimeSpan.FromSeconds(10)), Is.True, "the step ran the write");
                Assert.That(write.Result, Is.EqualTo(0L), "on the stepped tick");
                Assert.That(runtime.ReadStats().InTickQueueDepth, Is.EqualTo(0));

                var read = runtime.InTick((tx, _) => tx.Open(id).Read(HeldWriteInTickUnit.Data).Value, DurabilityMode.Deferred);
                Assert.That(runtime.Step().Wait(TimeSpan.FromSeconds(10)), Is.True);
                Assert.That(read.Result, Is.EqualTo(42), "applied");
                runtime.Shutdown();
            }

            var wal = dbe.WalManager;
            wal.RequestFlush();
            var ctx = WaitContext.FromTimeout(TimeSpan.FromSeconds(10));
            wal.WaitForDurable(wal.LastPublishedLsn, ref ctx);
            dbe.SimulateHardCrash();
        }

        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = Open(scope);
            using var tx = dbe.CreateQuickTransaction();
            Assert.That(tx.Open(id).Read(HeldWriteInTickUnit.Data).Value, Is.EqualTo(42), "the write survived the crash: its tick's fence logged it");
        }
    }
}
