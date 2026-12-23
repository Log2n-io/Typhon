using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Typhon.Engine.Internals;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests;

[Component("Typhon.Schema.UnitTest.WalSvMigration", 3, StorageMode = StorageMode.SingleVersion, DefaultDiscipline = CommitDiscipline.Commit)]
[StructLayout(LayoutKind.Sequential)]
struct WalSvMigrationConvertedV3
{
    public float A;
    public int B;
}

[Archetype]
class WalSvMigrationConvertedArch : Archetype<WalSvMigrationConvertedArch>
{
    public static readonly Comp<WalSvMigrationConvertedV3> Value = Register<WalSvMigrationConvertedV3>();
}

// The WalMigration component re-declared SingleVersion together with a field add: a migration that would also change the storage mode.
[Component("Typhon.Schema.UnitTest.WalMigration", 6, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential)]
struct WalMigrationSingleVersionV6
{
    public long C;
    public int A;
    public int B;
}

[Component("Typhon.Schema.UnitTest.WalPeer", 1)]
[StructLayout(LayoutKind.Sequential)]
struct WalPeer
{
    public int P;
    public int Q;
}

// Two components, one of which migrates.
[Archetype]
class WalMigrationWithPeerArch : Archetype<WalMigrationWithPeerArch>
{
    public static readonly Comp<WalMigrationV1> Value = Register<WalMigrationV1>();
    public static readonly Comp<WalPeer> Peer = Register<WalPeer>();
}

/// <summary>
/// A schema migration commits atomically (SCHEMA-09): an open that stops anywhere before the commit leaves the pre-migration image — catalog, segments and WAL
/// window — for the next open to migrate again, and one that stops after it leaves the migrated image (#1469, #1473).
/// </summary>
[TestFixture]
[NonParallelizable]
class SchemaMigrationAtomicityTests : TestBase<SchemaMigrationAtomicityTests>
{
    protected override IWalFileIO CreateWalFileIO() => new WalFileIO();

    protected override void ConfigureEngineOptions(DatabaseEngineOptions o)
    {
        base.ConfigureEngineOptions(o);
        o.Resources.CheckpointIntervalMs = int.MaxValue;
        o.Wal.WalDirectory = null;
    }

    private sealed class InjectedFault : Exception
    {
        public InjectedFault(string message) : base(message)
        {
        }
    }

    // #1473: the migrating open of a cleanly closed database is followed by a hard crash, with no write in between. Before SCHEMA-09 nothing had checkpointed
    // by then and the entity was gone at the next open; now the open's own commit checkpoint is that first checkpoint. The crash BEFORE the commit is
    // CommitInterruptedAtAnyStage_LeavesExactlyOneImage(Staged, False).
    [TestCase(StorageMode.Versioned)]
    [TestCase(StorageMode.SingleVersion)]
    [VerifiesRule("SCHEMA-09")]
    public void CleanMigratingOpen_CrashingRightAfterTheOpen_KeepsTheEntity(StorageMode mode)
    {
        var id = SpawnV1(mode, crash: false, updateAfterCheckpoint: false);

        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            RegisterV2(dbe, mode);

            // The commit relies on it: nothing written in the new layout reaches the WAL before the catalog flips, or a crash before the flip would leave
            // new-layout records over the old catalog.
            var lsnAtRegistration = dbe.WalManager.LastPublishedLsn;
            var lsnAtStage = -1L;
            dbe.SchemaCommitProbe = s =>
            {
                if (s == SchemaCommitStage.Staged)
                {
                    lsnAtStage = dbe.WalManager.LastPublishedLsn;
                }
            };

            dbe.InitializeArchetypes();
            Assert.That(lsnAtStage, Is.EqualTo(lsnAtRegistration), "the migrating open appended WAL records before its commit");
            dbe.SimulateHardCrash();
        }

        AssertMigratedEntityReadsBack(mode, id);
    }

    // The genuineness proof: with the component rows written ahead of the flip — the pre-SCHEMA-09 order — an open stopped before the flip leaves a catalog
    // that names the new component segments over archetype rows that still name the old cluster, and the verifier must see it.
    [Test]
    [RuleMutant("SCHEMA-09")]
    public void Mutant_ComponentRowsWrittenAheadOfTheFlip_AreDetected()
    {
        var id = SpawnV1(StorageMode.Versioned, crash: false, updateAfterCheckpoint: false);

        Assert.Throws<InjectedFault>(() =>
        {
            using var scope = ServiceProvider.CreateScope();
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            dbe.RegisterComponentFromAccessor<WalMigrationV2>();
            dbe.WriteComponentRowsBeforeTheFlipForTest = true;
            dbe.SchemaCommitProbe = s =>
            {
                if (s == SchemaCommitStage.Staged)
                {
                    throw new InjectedFault("stopped before the flip");
                }
            };
            dbe.InitializeArchetypes();
        });

        RuleMutants.AssertDetects("SCHEMA-09", "SCHEMA-09", () => AssertMigratedEntityReadsBack(StorageMode.Versioned, id));
    }

    // #1469: a migrating crash-open that fails during the replay — here a user function that chokes on the WAL value only — used to leave the new catalog
    // over the old-layout window, so the next open copied the window in raw, silently.
    [Test]
    [VerifiesRule("SCHEMA-09")]
    public void MigratingCrashOpen_FailingDuringTheReplay_LeavesTheWindowForTheRetry()
    {
        var id = SpawnV1(StorageMode.Versioned, crash: true, updateAfterCheckpoint: true);

        Assert.Throws<InvalidOperationException>(() =>
        {
            using var scope = ServiceProvider.CreateScope();
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            dbe.RegisterMigration<WalMigrationV1, WalMigrationConvertedV5>((ref WalMigrationV1 old, out WalMigrationConvertedV5 value) =>
            {
                if (old.A == 1111)
                {
                    throw new InvalidOperationException("a bug in the user's migration that only the WAL value reaches");
                }
                value = new WalMigrationConvertedV5 { A = old.A, B = old.B };
            });
            dbe.RegisterComponentFromAccessor<WalMigrationConvertedV5>();
            dbe.InitializeArchetypes();
        });

        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            dbe.RegisterMigration<WalMigrationV1, WalMigrationConvertedV5>((ref WalMigrationV1 old, out WalMigrationConvertedV5 value) =>
            {
                value = new WalMigrationConvertedV5 { A = old.A, B = old.B };
            });
            dbe.RegisterComponentFromAccessor<WalMigrationConvertedV5>();
            Assert.That(dbe.HasComponentMigrations, Is.True, "the failed open committed nothing, so this one migrates again");
            dbe.InitializeArchetypes();

            using var tx = dbe.CreateQuickTransaction();
            var value = tx.Open(id).Read(WalMigrationConvertedArch.Value);
            Assert.That((value.A, value.B), Is.EqualTo((1111f, 2222)), "the window converted through the function, not copied in raw");
        }
    }

    // An open stopped at each stage of the commit, on both paths. Before the flip the next open migrates again; after it the migration is done, the next open
    // writes whatever rows were left, and the key is gone either way.
    [Test]
    [VerifiesRule("SCHEMA-09")]
    public void CommitInterruptedAtAnyStage_LeavesExactlyOneImage(
        [Values(SchemaCommitStage.Staged, SchemaCommitStage.Committed, SchemaCommitStage.Applied)] SchemaCommitStage stage,
        [Values(false, true)] bool crashOpen)
    {
        var id = SpawnV1(StorageMode.Versioned, crash: crashOpen, updateAfterCheckpoint: crashOpen);

        Assert.Throws<InjectedFault>(() =>
        {
            using var scope = ServiceProvider.CreateScope();
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            dbe.RegisterComponentFromAccessor<WalMigrationV2>();
            dbe.SchemaCommitProbe = s =>
            {
                if (s == stage)
                {
                    throw new InjectedFault($"stopped at {s}");
                }
            };
            dbe.InitializeArchetypes();
        });

        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            Assert.That(dbe.MMF.Bootstrap.ContainsKey(DatabaseEngine.BK_SchemaCommit), Is.False,
                "a committed migration's rows are written before anything reads them");
            dbe.RegisterComponentFromAccessor<WalMigrationV2>();
            Assert.That(dbe.HasComponentMigrations, Is.EqualTo(stage == SchemaCommitStage.Staged),
                stage == SchemaCommitStage.Staged ? "not committed: the migration runs again" : "committed: nothing left to migrate");
            dbe.InitializeArchetypes();

            using var tx = dbe.CreateQuickTransaction();
            var value = tx.Open(id).Read(WalMigrationV2Arch.Value);
            Assert.That((value.A, value.B, value.C), Is.EqualTo((1111, 2222, 0L)));
        }
    }

    // The checkpoint that would commit fails for good: the open fails, and the database is still the one before it.
    [Test]
    [VerifiesRule("SCHEMA-09")]
    public void CommitCheckpointThatNeverCompletes_FailsTheOpen_AndTheNextOneMigratesAgain()
    {
        var id = SpawnV1(StorageMode.Versioned, crash: false, updateAfterCheckpoint: false);

        var failure = Assert.Throws<InvalidOperationException>(() =>
        {
            using var scope = ServiceProvider.CreateScope();
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            dbe.RegisterComponentFromAccessor<WalMigrationV2>();
            dbe.CheckpointManager.CycleFaultInjector = () => throw new InvalidOperationException("injected fatal checkpoint failure");
            dbe.InitializeArchetypes();
        });
        Assert.That(failure.Message, Does.Contain("could not be committed"));

        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            dbe.RegisterComponentFromAccessor<WalMigrationV2>();
            Assert.That(dbe.HasComponentMigrations, Is.True);
            dbe.InitializeArchetypes();

            using var tx = dbe.CreateQuickTransaction();
            var value = tx.Open(id).Read(WalMigrationV2Arch.Value);
            Assert.That((value.A, value.B, value.C), Is.EqualTo((1111, 2222, 0L)));
        }
    }

    // A cycle that takes the staged commit and then fails hands it to the next cycle, which commits it.
    [Test]
    [VerifiesRule("SCHEMA-09")]
    public void CommitCycleFailingAfterTakingTheCommit_HandsItToTheNextCycle()
    {
        var id = SpawnV1(StorageMode.Versioned, crash: false, updateAfterCheckpoint: false);

        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            dbe.RegisterComponentFromAccessor<WalMigrationV2>();
            var failed = false;
            dbe.SchemaCommitProbe = s =>
            {
                if (s == SchemaCommitStage.Staged)
                {
                    dbe.CheckpointManager.BeforeSettleProbe = () =>
                    {
                        if (!failed)
                        {
                            failed = true;
                            throw new TyphonTimeoutException(TyphonErrorCode.TransactionTimeout, "injected transient checkpoint failure", TimeSpan.Zero);
                        }
                    };
                }
            };
            dbe.InitializeArchetypes();
            Assert.That(failed, Is.True, "precondition: the first commit cycle failed after taking the commit");
            Assert.That(dbe.HasPendingSchemaCommit, Is.False);
        }

        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            dbe.RegisterComponentFromAccessor<WalMigrationV2>();
            Assert.That(dbe.HasComponentMigrations, Is.False, "the migration committed in the session's second cycle");
            dbe.InitializeArchetypes();

            using var tx = dbe.CreateQuickTransaction();
            Assert.That(tx.Open(id).Read(WalMigrationV2Arch.Value).A, Is.EqualTo(1111));
        }
    }

    // Before this change a SingleVersion component's cluster bytes were copied verbatim when its migration ran a user function — the function was skipped.
    [Test]
    public void SingleVersionBreakingMigration_RunsTheUserFunctionOverTheCluster()
    {
        var id = SpawnV1(StorageMode.SingleVersion, crash: false, updateAfterCheckpoint: false);

        using var scope = ServiceProvider.CreateScope();
        using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
        dbe.RegisterMigration<WalSvMigrationV1, WalSvMigrationConvertedV3>((ref WalSvMigrationV1 old, out WalSvMigrationConvertedV3 value) =>
        {
            value = new WalSvMigrationConvertedV3 { A = old.A / 8f, B = old.B + 1 };
        });
        dbe.RegisterComponentFromAccessor<WalSvMigrationConvertedV3>();
        dbe.InitializeArchetypes();

        using var tx = dbe.CreateQuickTransaction();
        var value = tx.Open(id).Read(WalSvMigrationConvertedArch.Value);
        Assert.That((value.A, value.B), Is.EqualTo((1111f / 8f, 2223)));
    }

    [Test]
    public void WalValueOfAnotherSize_IsRefusedRatherThanReinterpreted()
    {
        var migration = new MigrationResult { OldCompSize = 8, FieldMap = [] };
        var ex = Assert.Throws<InvalidDataException>(() => SchemaEvolutionEngine.MigrateWalPayload(in migration, new byte[16], 16, "Probe"));
        Assert.That(ex!.Message, Does.Contain("16 bytes").And.Contain("8-byte"));
    }

    // The seal's cycle takes the commit, then is held; the open stops waiting and withdraws it. Released, the cycle must neither flip the commit nor advance
    // CheckpointLSN: the window it would consume was replayed into segments the catalog does not name.
    [Test]
    [VerifiesRule("SCHEMA-09")]
    public void CommitWithdrawnWhileItsCycleStillRuns_LeavesCheckpointLsnWhereItWas()
    {
        var id = SpawnV1(StorageMode.Versioned, crash: true, updateAfterCheckpoint: true);

        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Exception failure = null;
        long lsnAtOpen;
        long lsnAfter;
        var scope = ServiceProvider.CreateScope();
        var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
        try
        {
            dbe.RegisterComponentFromAccessor<WalMigrationV2>();
            lsnAtOpen = DurabilityWatermarks.ReadCheckpointLsn(dbe.MMF);
            dbe.SchemaCommitWaitStepForTest = TimeSpan.FromMilliseconds(200);
            dbe.SchemaCommitProbe = s =>
            {
                if (s == SchemaCommitStage.Staged)
                {
                    dbe.CheckpointManager.BeforeSettleProbe = () =>
                    {
                        if (!held.IsSet)
                        {
                            held.Set();
                            release.Wait(TimeSpan.FromSeconds(10));
                        }
                    };
                }
            };

            try
            {
                dbe.InitializeArchetypes();
            }
            catch (InvalidOperationException e)
            {
                failure = e;
            }

            Assert.That(held.IsSet, Is.True, "precondition: the cycle carrying the commit was held after it took the commit");
            release.Set();

            // The held cycle runs to its end before the next one: cycles are serialized.
            dbe.CheckpointManager.ForceCheckpointAndWait(TimeSpan.FromMilliseconds(500));
            lsnAfter = DurabilityWatermarks.ReadCheckpointLsn(dbe.MMF);
        }
        finally
        {
            release.Set();
            dbe.Dispose();
            scope.Dispose();
        }

        Assert.That(failure?.Message, Does.Contain("could not be committed"));
        Assert.That(lsnAfter, Is.EqualTo(lsnAtOpen), "the withdrawn commit's cycle advanced CheckpointLSN past the window");

        using (var reopen = ServiceProvider.CreateScope())
        {
            using var next = reopen.ServiceProvider.GetRequiredService<DatabaseEngine>();
            next.RegisterComponentFromAccessor<WalMigrationV2>();
            Assert.That(next.HasComponentMigrations, Is.True, "nothing committed: the migration runs again");
            next.InitializeArchetypes();
            using var tx = next.CreateQuickTransaction();
            var value = tx.Open(id).Read(WalMigrationV2Arch.Value);
            Assert.That((value.A, value.B, value.C), Is.EqualTo((1111, 2222, 0L)), "the window replayed again, and converted");
        }
    }

    // The crash open's collection sweep runs before the commit, when no durable row names the migrated row's new field list yet. Swept, the list is freed
    // under the row the commit publishes; a read-back cannot see it (a freed chunk keeps its bytes), its allocation bit can.
    [Test]
    [VerifiesRule("SCHEMA-09")]
    public void CrashOpenSweep_KeepsTheFieldListOfTheRowItsMigrationCommits()
    {
        var id = SpawnV1(StorageMode.Versioned, crash: true, updateAfterCheckpoint: true);

        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            dbe.RegisterComponentFromAccessor<WalMigrationV2>();
            dbe.InitializeArchetypes();

            var fieldList = FieldListBufferOf(dbe, "Typhon.Schema.UnitTest.WalMigration");
            Assert.That(dbe.GetComponentCollectionSegment<FieldR1>().IsChunkAllocated(fieldList), Is.True,
                "the committed row names a field list the sweep freed");
        }

        Assert.That(ReadV2(StorageMode.Versioned, id), Is.EqualTo((1111, 2222, 0L)));
    }

    // #1820: an offline inspection of a committed-but-unapplied migration reports the migrated schema, which is what the next open will load, and leaves the
    // rows for that open to write.
    [Test]
    public void InspectOfACommittedButUnappliedMigration_ReportsTheMigratedSchema_AndWritesNothing()
    {
        SpawnV1(StorageMode.Versioned, crash: true, updateAfterCheckpoint: true);

        string bundle = null;
        Assert.Throws<InjectedFault>(() =>
        {
            using var scope = ServiceProvider.CreateScope();
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            bundle = dbe.MMF.BundleDirectory;
            dbe.RegisterComponentFromAccessor<WalMigrationV2>();
            dbe.SchemaCommitProbe = s =>
            {
                if (s == SchemaCommitStage.Committed)
                {
                    throw new InjectedFault("stopped after the flip");
                }
            };
            dbe.InitializeArchetypes();
        });

        using (var source = new OfflineBundlePageSource(bundle))
        {
            Assert.That(BootstrapReader.Read(source).TryGet(DatabaseEngine.BK_SchemaCommit, out _), Is.True, "premise: the migration's rows were not written");
        }

        var before = BundleSnapshot.Take(bundle);
        var report = DatabaseSchema.Inspect(bundle);
        var component = report.Components.Single(c => c.Name == "Typhon.Schema.UnitTest.WalMigration");
        Assert.That(component.Fields.Select(f => f.Name), Is.EquivalentTo(new[] { "A", "B", "C" }));
        var evolution = DatabaseSchema.ValidateEvolution(bundle, r => r.RegisterComponent<WalMigrationV2>());
        Assert.That((evolution.IsValid, evolution.Components[0].NeedsMigration), Is.EqualTo((true, false)), "the migration has committed");

        // The integrity scan reads the same catalog, and does not take what the migration has yet to free for a leak.
        var scan = ScanDeep(bundle);
        Assert.That(scan.Findings.Where(f => f.Code == BufferChecks.HandleTable), Is.Empty);
        Assert.That(BundleSnapshot.Take(bundle), Is.EqualTo(before));

        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            var row = dbe.PersistedComponents[component.Name].Comp;
            Assert.That((component.Revision, component.StorageSize, component.Overhead), Is.EqualTo((row.SchemaRevision, row.CompSize, row.CompOverhead)),
                "what the next open loads");
        }
    }

    private static IntegrityReport ScanDeep(string bundle)
    {
        using var source = new OfflineBundlePageSource(bundle);
        return IntegrityScanner.Scan(source, new IntegrityOptions { Depth = ScanDepth.Deep });
    }

    // Before the flip the migration is not the database's: an inspection reports the schema it replaces.
    [Test]
    public void InspectOfAStagedMigration_ReportsTheOldSchema()
    {
        SpawnV1(StorageMode.Versioned, crash: true, updateAfterCheckpoint: true);

        string bundle = null;
        Assert.Throws<InjectedFault>(() =>
        {
            using var scope = ServiceProvider.CreateScope();
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            bundle = dbe.MMF.BundleDirectory;
            dbe.RegisterComponentFromAccessor<WalMigrationV2>();
            dbe.SchemaCommitProbe = _ => throw new InjectedFault("stopped before the flip");
            dbe.InitializeArchetypes();
        });

        var component = DatabaseSchema.Inspect(bundle).Components.Single(c => c.Name == "Typhon.Schema.UnitTest.WalMigration");
        Assert.That(component.Fields.Select(f => f.Name), Is.EquivalentTo(new[] { "A", "B" }));
    }

    // The session's view of the catalog follows the migration it committed: it kept the old field list beside the new revision.
    [Test]
    public void AfterAMigration_TheEngineReportsTheNewFieldList()
    {
        SpawnV1(StorageMode.Versioned, crash: false, updateAfterCheckpoint: false);

        using var scope = ServiceProvider.CreateScope();
        using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
        dbe.RegisterComponentFromAccessor<WalMigrationV2>();
        dbe.InitializeArchetypes();

        Assert.That(dbe.PersistedFieldsByComponent["Typhon.Schema.UnitTest.WalMigration"].Select(f => f.Name.AsString),
            Is.EquivalentTo(new[] { "A", "B", "C" }));
    }

    [Test]
    public void ACorruptIntentEntry_IsRefusedAsCorrupt()
    {
        var entry = new byte[DatabaseEngine.SchemaIntentStride];
        Assert.Throws<System.IO.InvalidDataException>(() => DatabaseEngine.CatalogPatch.Parse(1, entry.AsSpan(0, 8)), "another segment's chunk");
        entry[14] = 0xFF;
        Assert.Throws<System.IO.InvalidDataException>(() => DatabaseEngine.CatalogPatch.Parse(1, entry), "a length past the entry");

        var patch = new DatabaseEngine.CatalogPatch(7, 64, 1, 60, new byte[8]);
        Assert.Throws<System.IO.InvalidDataException>(() => patch.ApplyTo(new byte[64]), "past the chunk");
        Assert.Throws<System.IO.InvalidDataException>(() => patch.ApplyTo(new byte[128]), "another stride");
    }

    // The open after a committed-but-unapplied migration writes the rows itself; stopped inside that, the open after it finishes the job.
    [TestCase(SchemaCommitStage.ComponentRowsAppliedAtOpen)]
    [TestCase(SchemaCommitStage.AppliedAtOpen)]
    [VerifiesRule("SCHEMA-09")]
    public void OpenStoppedWhileWritingACommittedMigrationsRows_IsFinishedByTheNext(SchemaCommitStage stage)
    {
        var id = SpawnV1(StorageMode.Versioned, crash: true, updateAfterCheckpoint: true);

        Assert.Throws<InjectedFault>(() =>
        {
            using var scope = ServiceProvider.CreateScope();
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            dbe.RegisterComponentFromAccessor<WalMigrationV2>();
            dbe.SchemaCommitProbe = s =>
            {
                if (s == SchemaCommitStage.Committed)
                {
                    throw new InjectedFault("stopped after the flip");
                }
            };
            dbe.InitializeArchetypes();
        });

        DatabaseEngine.SchemaCommitAtOpenProbeForTest = s =>
        {
            if (s == stage)
            {
                throw new InjectedFault($"stopped at {s}");
            }
        };
        try
        {
            var stopped = Assert.Catch(() =>
            {
                using var scope = ServiceProvider.CreateScope();
                using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            });
            Assert.That(stopped, Is.InstanceOf<InjectedFault>().Or.Property(nameof(Exception.InnerException)).InstanceOf<InjectedFault>());
        }
        finally
        {
            DatabaseEngine.SchemaCommitAtOpenProbeForTest = null;
        }

        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            Assert.That(dbe.MMF.Bootstrap.ContainsKey(DatabaseEngine.BK_SchemaCommit), Is.False);
            dbe.RegisterComponentFromAccessor<WalMigrationV2>();
            Assert.That(dbe.HasComponentMigrations, Is.False, "the migration had committed");
            dbe.InitializeArchetypes();
            using var tx = dbe.CreateQuickTransaction();
            var value = tx.Open(id).Read(WalMigrationV2Arch.Value);
            Assert.That((value.A, value.B, value.C), Is.EqualTo((1111, 2222, 0L)));
        }
    }

    // Of an archetype's two components only one migrates: the other's window values are replayed as they were, and both land.
    [Test]
    [VerifiesRule("SCHEMA-09")]
    public void CrashOpenMigratingOneComponentOfTwo_ReplaysBoth()
    {
        EntityId id;
        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            dbe.RegisterComponentFromAccessor<WalMigrationV1>();
            dbe.RegisterComponentFromAccessor<WalPeer>();
            dbe.InitializeArchetypes();
            using (var tx = dbe.CreateQuickTransaction(DurabilityMode.Immediate))
            {
                id = tx.Spawn<WalMigrationWithPeerArch>(
                    WalMigrationWithPeerArch.Value.Set(new WalMigrationV1 { A = 10, B = 20 }),
                    WalMigrationWithPeerArch.Peer.Set(new WalPeer { P = 30 }));
                tx.Commit();
            }
            Assert.That(dbe.CheckpointManager.ForceCheckpointAndWait(TimeSpan.FromSeconds(10)), Is.True);
            using (var tx = dbe.CreateQuickTransaction(DurabilityMode.Immediate))
            {
                var entity = tx.OpenMut(id);
                entity.Set(WalMigrationWithPeerArch.Value, new WalMigrationV1 { A = 1111, B = 2222 });
                entity.Set(WalMigrationWithPeerArch.Peer, new WalPeer { P = 3333 });
                tx.Commit();
            }
            dbe.SimulateHardCrash();
        }

        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            dbe.RegisterComponentFromAccessor<WalMigrationV2>();
            dbe.RegisterComponentFromAccessor<WalPeer>();
            dbe.InitializeArchetypes();
            using var tx = dbe.CreateQuickTransaction();
            var entity = tx.Open(id);
            var value = entity.Read(WalMigrationV2Arch.Value);
            Assert.That((value.A, value.B, value.C), Is.EqualTo((1111, 2222, 0L)));
            Assert.That(entity.Read(WalMigrationWithPeerArch.Peer).P, Is.EqualTo(3333));
        }
    }

    // A widening sign-extends: negative values tell it apart from a zero-extension.
    [Test]
    [VerifiesRule("SCHEMA-09")]
    public void CrashOpenWideningNegativeValues_SignExtendsThem()
    {
        EntityId id;
        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            dbe.RegisterComponentFromAccessor<WalMigrationV1>();
            dbe.InitializeArchetypes();
            using (var tx = dbe.CreateQuickTransaction(DurabilityMode.Immediate))
            {
                id = tx.Spawn<WalMigrationArch>(WalMigrationArch.Value.Set(new WalMigrationV1 { A = -5, B = -7 }));
                tx.Commit();
            }
            Assert.That(dbe.CheckpointManager.ForceCheckpointAndWait(TimeSpan.FromSeconds(10)), Is.True);
            using (var tx = dbe.CreateQuickTransaction(DurabilityMode.Immediate))
            {
                tx.OpenMut(id).Set(WalMigrationArch.Value, new WalMigrationV1 { A = -1111, B = -2222 });
                tx.Commit();
            }
            dbe.SimulateHardCrash();
        }

        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            dbe.RegisterComponentFromAccessor<WalMigrationWidenedV4>();
            dbe.InitializeArchetypes();
            using var tx = dbe.CreateQuickTransaction();
            var value = tx.Open(id).Read(WalMigrationWidenedArch.Value);
            Assert.That((value.A, value.B), Is.EqualTo((-1111L, -2222L)));
        }
    }

    [Test]
    public void MigrationChainWhoseSizesAreNotTheComponents_IsRefused()
    {
        SpawnV1(StorageMode.Versioned, crash: false, updateAfterCheckpoint: false);

        using var scope = ServiceProvider.CreateScope();
        using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
        dbe.RegisterByteMigration("Typhon.Schema.UnitTest.WalMigration", 1, 5, 12, 8, (_, _) => { });
        var ex = Assert.Throws<InvalidOperationException>(() => dbe.RegisterComponentFromAccessor<WalMigrationConvertedV5>());
        Assert.That(ex!.Message, Does.Contain("the chain's types are not the component's"));
    }

    [Test]
    public void MigrationThatAlsoChangesTheStorageMode_IsRefused()
    {
        SpawnV1(StorageMode.Versioned, crash: false, updateAfterCheckpoint: false);

        using var scope = ServiceProvider.CreateScope();
        using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
        var ex = Assert.Throws<InvalidOperationException>(() => dbe.RegisterComponentFromAccessor<WalMigrationSingleVersionV6>());
        Assert.That(ex!.Message, Does.Contain("cannot change the storage mode"));
    }

    [Test]
    public void CatalogRows_FitASchemaIntentEntry()
    {
        var room = DatabaseEngine.SchemaIntentStride - DatabaseEngine.SchemaIntentHeaderSize;
        Assert.That(Unsafe.SizeOf<ComponentR1>(), Is.LessThanOrEqualTo(room));
        Assert.That(Unsafe.SizeOf<ArchetypeR1>(), Is.LessThanOrEqualTo(room));
    }

    /// <summary>The field-list buffer the persisted catalog row of <paramref name="componentName"/> names.</summary>
    private static int FieldListBufferOf(DatabaseEngine dbe, string componentName)
    {
        var table = dbe.GetComponentTable<ComponentR1>();
        var segment = table.ComponentSegment;
        for (var chunkId = 1; chunkId < segment.ChunkCapacity; chunkId++)
        {
            if (segment.IsChunkAllocated(chunkId) && SystemCrud.Read(table, chunkId, out ComponentR1 row, dbe.EpochManager)
                && row.Name.AsString == componentName)
            {
                return row.Fields._bufferId;
            }
        }

        Assert.Fail($"no catalog row for {componentName}");
        return 0;
    }

    /// <summary>
    /// One V1 entity <c>(1111, 2222)</c>. <paramref name="updateAfterCheckpoint"/>: spawned as (10, 20) and checkpointed, then set to (1111, 2222) — so the
    /// value is only in the WAL window. <paramref name="crash"/>: the session ends in a hard crash rather than a clean close.
    /// </summary>
    private EntityId SpawnV1(StorageMode mode, bool crash, bool updateAfterCheckpoint)
    {
        using var scope = ServiceProvider.CreateScope();
        using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
        if (mode == StorageMode.Versioned)
        {
            dbe.RegisterComponentFromAccessor<WalMigrationV1>();
        }
        else
        {
            dbe.RegisterComponentFromAccessor<WalSvMigrationV1>();
        }
        dbe.InitializeArchetypes();

        EntityId id;
        using (var tx = dbe.CreateQuickTransaction(DurabilityMode.Immediate))
        {
            var (a, b) = updateAfterCheckpoint ? (10, 20) : (1111, 2222);
            id = mode == StorageMode.Versioned
                ? tx.Spawn<WalMigrationArch>(WalMigrationArch.Value.Set(new WalMigrationV1 { A = a, B = b }))
                : tx.Spawn<WalSvMigrationArch>(WalSvMigrationArch.Value.Set(new WalSvMigrationV1 { A = a, B = b }));
            tx.Commit();
        }

        if (updateAfterCheckpoint)
        {
            Assert.That(dbe.CheckpointManager.ForceCheckpointAndWait(TimeSpan.FromSeconds(10)), Is.True);
            using var tx = dbe.CreateQuickTransaction(DurabilityMode.Immediate);
            if (mode == StorageMode.Versioned)
            {
                tx.OpenMut(id).Set(WalMigrationArch.Value, new WalMigrationV1 { A = 1111, B = 2222 });
            }
            else
            {
                tx.OpenMut(id).Set(WalSvMigrationArch.Value, new WalSvMigrationV1 { A = 1111, B = 2222 });
            }
            tx.Commit();
        }

        if (crash)
        {
            dbe.SimulateHardCrash();
        }
        return id;
    }

    private static void RegisterV2(DatabaseEngine dbe, StorageMode mode)
    {
        if (mode == StorageMode.Versioned)
        {
            dbe.RegisterComponentFromAccessor<WalMigrationV2>();
        }
        else
        {
            dbe.RegisterComponentFromAccessor<WalSvMigrationV2>();
        }
    }

    /// <summary>The verifier: the migrated database reads the entity back as <c>(1111, 2222, 0)</c>.</summary>
    private void AssertMigratedEntityReadsBack(StorageMode mode, EntityId id)
    {
        (int A, int B, long C) value;
        try
        {
            value = ReadV2(mode, id);
        }
        catch (Exception e)
        {
            Assert.Fail($"SCHEMA-09: the migrated database does not read the entity back: {e.GetType().Name}: {e.Message}");
            return;
        }

        Assert.That(value, Is.EqualTo((1111, 2222, 0L)), "SCHEMA-09: the migrated database reads the entity back wrong");
    }

    private (int A, int B, long C) ReadV2(StorageMode mode, EntityId id)
    {
        using var scope = ServiceProvider.CreateScope();
        using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterV2(dbe, mode);
        dbe.InitializeArchetypes();
        using var tx = dbe.CreateQuickTransaction();
        if (mode == StorageMode.Versioned)
        {
            var v = tx.Open(id).Read(WalMigrationV2Arch.Value);
            return (v.A, v.B, v.C);
        }

        var sv = tx.Open(id).Read(WalSvMigrationV2Arch.Value);
        return (sv.A, sv.B, sv.C);
    }
}
