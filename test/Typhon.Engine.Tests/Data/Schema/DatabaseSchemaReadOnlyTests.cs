using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Typhon.Engine.Internals;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests;

/// <summary>Every file of a bundle with its content's hash, one line each: equal snapshots mean nothing was created, deleted or rewritten.</summary>
static class BundleSnapshot
{
    public static List<string> Take(string bundle)
    {
        var lines = new List<string>();
        foreach (var path in Directory.GetFiles(bundle, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            // Shared as a reader must share it, so a bundle an engine has open can be hashed too.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            lines.Add($"{Path.GetRelativePath(bundle, path)} {Convert.ToHexString(SHA256.HashData(stream))}");
        }

        return lines;
    }
}

[Component("Typhon.Schema.UnitTest.RoSv", 2, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential)]
struct RoSv
{
    public long V;
    public byte Tail;
    public byte P0, P1, P2, P3, P4, P5, P6;
}

/// <summary><see cref="RoSv"/> at an older revision.</summary>
[Component("Typhon.Schema.UnitTest.RoSv", 1, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential)]
struct RoSvOlder
{
    public long V;
    public byte Tail;
    public byte P0, P1, P2, P3, P4, P5, P6;
}

/// <summary><see cref="RoSv"/> with the same fields in another storage mode, at a new revision.</summary>
[Component("Typhon.Schema.UnitTest.RoSv", 3, StorageMode = StorageMode.Versioned)]
[StructLayout(LayoutKind.Sequential)]
struct RoSvAsVersioned
{
    public long V;
    public byte Tail;
    public byte P0, P1, P2, P3, P4, P5, P6;
}

#pragma warning disable TYPHON010   // the padding is the point
/// <summary><see cref="RoSv"/> with the same fields and 8 more bytes of padding.</summary>
[Component("Typhon.Schema.UnitTest.RoSv", 3, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential, Size = 24)]
struct RoSvPadded
{
    public long V;
    public byte Tail;
    public byte P0, P1, P2, P3, P4, P5, P6;
}
#pragma warning restore TYPHON010

/// <summary><see cref="RoSv"/> with <c>V</c> of another type: a breaking change.</summary>
[Component("Typhon.Schema.UnitTest.RoSv", 3, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential)]
struct RoSvBreaking
{
    public String64 V;
    public byte Tail;
    public byte P0, P1, P2, P3, P4, P5, P6;
}

[Archetype]
class RoSvArch : Archetype<RoSvArch>
{
    public static readonly Comp<RoSv> Sv = Register<RoSv>();
}

/// <summary>
/// <see cref="DatabaseSchema"/> writes nothing to the bundle it reads (#1820): it used to boot an engine, which created a missing data file, started a WAL
/// segment, cleared the clean-shutdown flag and flushed the data file. On a disk-backed WAL, or the bundle would have no log to disturb.
/// </summary>
[TestFixture]
[NonParallelizable]
class DatabaseSchemaReadOnlyTests : TestBase<DatabaseSchemaReadOnlyTests>
{
    private const string OpsComp = "Typhon.Schema.UnitTest.OpsComp";
    private const string Sv = "Typhon.Schema.UnitTest.RoSv";
    private const int EntityCount = 50;
    private const int SvCount = 30;

    protected override IWalFileIO CreateWalFileIO() => new WalFileIO();

    protected override void ConfigureEngineOptions(DatabaseEngineOptions o)
    {
        base.ConfigureEngineOptions(o);
        o.Resources.CheckpointIntervalMs = int.MaxValue;
        o.Wal.WalDirectory = null;
    }

    private static DatabaseEngine Open(IServiceScope scope)
    {
        var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
        dbe.RegisterComponentFromAccessor<OpsCompV1>();
        dbe.RegisterComponentFromAccessor<RoSv>();
        dbe.InitializeArchetypes();
        return dbe;
    }

    private static void Spawn(DatabaseEngine dbe, int count)
    {
        using var tx = dbe.CreateQuickTransaction(DurabilityMode.Immediate);
        for (var i = 0; i < count; i++)
        {
            tx.Spawn<OpsCompArch>(OpsCompArch.Comp.Set(new OpsCompV1(i, i)));
        }

        for (var i = 0; i < SvCount; i++)
        {
            tx.Spawn<RoSvArch>(RoSvArch.Sv.Set(new RoSv { V = i }));
        }

        tx.Commit();
    }

    /// <summary>A database of <see cref="EntityCount"/> entities, closed cleanly or by a crash. Returns its bundle.</summary>
    private string Create(bool crash)
    {
        using var scope = ServiceProvider.CreateScope();
        using var dbe = Open(scope);
        var bundle = dbe.MMF.BundleDirectory;
        Spawn(dbe, EntityCount);
        if (crash)
        {
            dbe.SimulateHardCrash();
        }

        return bundle;
    }

    private static EvolutionValidationResult ValidateV2(string path) => DatabaseSchema.ValidateEvolution(path, r => r.RegisterComponent<OpsCompV2>());

    private static readonly Action<string>[] Calls = [p => DatabaseSchema.Inspect(p), p => ValidateV2(p)];

    [Test]
    public void OnACleanBundle_NothingChanges_AndTheNextOpenIsStillClean([Values(0, 1)] int call)
    {
        var bundle = Create(crash: false);
        var before = BundleSnapshot.Take(bundle);
        Assert.That(before.Any(f => f.Contains(".wal")), Is.True, "premise: the bundle has a WAL segment to disturb");

        Calls[call](bundle);

        Assert.That(BundleSnapshot.Take(bundle), Is.EqualTo(before));
        using var scope = ServiceProvider.CreateScope();
        using var dbe = Open(scope);
        Assert.That(dbe.LastOpenRanCrashRecovery, Is.False, "the clean flag survived");
    }

    [Test]
    public void OnACrashedBundle_NothingChanges_AndTheNextOpenRecoversEveryCommit([Values(0, 1)] int call)
    {
        var bundle = Create(crash: true);
        var before = BundleSnapshot.Take(bundle);

        Calls[call](bundle);

        Assert.That(BundleSnapshot.Take(bundle), Is.EqualTo(before));
        using var scope = ServiceProvider.CreateScope();
        using var dbe = Open(scope);
        using var tx = dbe.CreateQuickTransaction();
        Assert.That(tx.Query<OpsCompArch>().Count(), Is.EqualTo(EntityCount));
    }

    [Test]
    public void WithNoDataFile_TheCallFails_AndTheRestOfTheBundleIsKept([Values(0, 1)] int call)
    {
        var bundle = Create(crash: false);
        File.Delete(Path.Combine(bundle, "data"));
        var before = BundleSnapshot.Take(bundle);

        Assert.Throws<FileNotFoundException>(() => Calls[call](bundle));

        Assert.That(BundleSnapshot.Take(bundle), Is.EqualTo(before));
    }

    [Test]
    public void WithNoBundle_TheCallFails_AndCreatesNone([Values(0, 1)] int call)
    {
        var bundle = Path.Combine(Path.GetTempPath(), $"absent-{Guid.NewGuid():N}.typhon");

        Assert.Throws<DirectoryNotFoundException>(() => Calls[call](bundle));

        Assert.That(Directory.Exists(bundle), Is.False);
    }

    [Test]
    public void WhileAnEngineHasTheDatabaseOpen_TheLastCheckpointIsReported_AndNothingChanges()
    {
        using var scope = ServiceProvider.CreateScope();
        using var dbe = Open(scope);
        Spawn(dbe, EntityCount);
        Assert.That(dbe.CheckpointManager.ForceCheckpointAndWait(TimeSpan.FromSeconds(10)), Is.True, "the checkpoint");
        var bundle = dbe.MMF.BundleDirectory;
        var before = BundleSnapshot.Take(bundle);

        var component = DatabaseSchema.Inspect(bundle).Components.Single(c => c.Name == OpsComp);

        Assert.That(component.EntityCount, Is.EqualTo(EntityCount));
        Assert.That(ValidateV2(bundle).IsValid, Is.True);
        Assert.That(BundleSnapshot.Take(bundle), Is.EqualTo(before));
    }

    /// <summary>The reader decodes the catalog on its own, so it is held to what an engine loads from the same file.</summary>
    [Test]
    public void TheReportIsWhatAnEngineLoads()
    {
        var bundle = Create(crash: false);
        var report = DatabaseSchema.Inspect(bundle);

        using var scope = ServiceProvider.CreateScope();
        var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
        Assert.That(report.UserSchemaVersion, Is.EqualTo(dbe.MMF.Bootstrap.GetInt(DatabaseEngine.BK_UserSchemaVersion)));
        Assert.That(report.DatabaseName, Is.EqualTo(dbe.MMF.DatabaseName));
        Assert.That(report.Components.Select(c => c.Name), Is.EqualTo(dbe.PersistedComponents.Keys));
        foreach (var component in report.Components)
        {
            var row = dbe.PersistedComponents[component.Name].Comp;
            Assert.That((component.Revision, component.StorageSize, component.Overhead), Is.EqualTo((row.SchemaRevision, row.CompSize, row.CompOverhead)));

            var fields = dbe.PersistedFieldsByComponent[component.Name].Where(f => !f.IsStatic).ToList();
            Assert.That(component.Fields.Select(f => (f.Name, f.FieldId, f.Type, f.Offset, f.Size, f.HasIndex)),
                Is.EqualTo(fields.Select(f => (f.Name.AsString, f.FieldId, f.Type, f.OffsetInComponentStorage, f.SizeInComponentStorage, f.HasIndex))),
                component.Name);
        }

        Assert.That(report.Components.Single(c => c.Name == OpsComp).EntityCount, Is.EqualTo(EntityCount));
        Assert.That(report.Components.Single(c => c.Name == Sv).EntityCount, Is.EqualTo(SvCount), "a SingleVersion component's own segment is empty");
        Assert.That(report.Components.Where(c => c.Name.StartsWith("Typhon.Schema.") && !c.Name.Contains("UnitTest")).Select(c => c.EntityCount), Is.All.Zero,
            "the engine's catalogs hold no entities");
    }

    /// <summary>
    /// Several revisions of a component are one entity, and a destroyed entity none: the count used to be that of the component's stored revisions.
    /// </summary>
    [Test]
    public void EntityCount_CountsEntities_NotStoredRevisions([Values] bool crash)
    {
        string bundle;
        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = Open(scope);
            bundle = dbe.MMF.BundleDirectory;
            var ids = new List<EntityId>();
            using (var tx = dbe.CreateQuickTransaction(DurabilityMode.Immediate))
            {
                for (var i = 0; i < EntityCount; i++)
                {
                    ids.Add(tx.Spawn<OpsCompArch>(OpsCompArch.Comp.Set(new OpsCompV1(i, i))));
                }

                tx.Commit();
            }

            using (dbe.CreateQuickTransaction())   // keeps the older revisions, which the checkpoint then writes
            {
                using (var tx = dbe.CreateQuickTransaction(DurabilityMode.Immediate))
                {
                    foreach (var id in ids)
                    {
                        tx.OpenMut(id).Set(OpsCompArch.Comp, new OpsCompV1(-1, -1));
                    }

                    tx.Commit();
                }

                Assert.That(dbe.CheckpointManager.ForceCheckpointAndWait(TimeSpan.FromSeconds(10)), Is.True, "the checkpoint");
            }

            if (crash)
            {
                dbe.SimulateHardCrash();
            }
        }

        Assert.That(DatabaseSchema.Inspect(bundle).Components.Single(c => c.Name == OpsComp).EntityCount, Is.EqualTo(EntityCount));
    }

    /// <summary>
    /// A directory page is one of a pair (CK-05), and an open takes the other when a crash tore one. So does this, whichever slot is torn, for the catalog's
    /// segment and for the one that holds the field lists.
    /// </summary>
    [Test]
    [VerifiesRule("CK-05")]
    public void WithADirectorySlotTorn_TheReportIsTheSame([Values] bool fieldLists)
    {
        var bundle = Create(crash: false);
        var expected = DatabaseSchema.Inspect(bundle).Components.Select(c => (c.Name, c.Fields.Count, c.EntityCount)).ToList();
        int primary, twin;
        using (var source = new OfflineBundlePageSource(bundle))
        {
            var key = fieldLists ? DatabaseEngine.BK_CollectionFieldR1 : DatabaseEngine.BK_SysComponentR1;
            Assert.That(BootstrapReader.Read(source).TryGet(key, out var root), Is.True);
            primary = root.GetInt(0);
            twin = new SegmentWalker(source).WalkSegment(primary).TwinPages[0];
        }

        // Both slots made the same valid image first, so that either alone holds the directory.
        using (var file = new FileStream(Path.Combine(bundle, "data"), FileMode.Open, FileAccess.ReadWrite))
        {
            var image = new byte[IntegrityConstants.PageSize];
            using (var source = new OfflineBundlePageSource(bundle))
            {
                Assert.That(new SegmentWalker(source).TryResolveDirectoryPage(primary, image, out _), Is.True);
            }

            foreach (var page in new[] { primary, twin })
            {
                file.Position = page * (long)IntegrityConstants.PageSize;
                file.Write(image);
            }

            file.Position = (primary * (long)IntegrityConstants.PageSize) + 6000;
            file.WriteByte(0x5A);
        }

        Assert.That(DatabaseSchema.Inspect(bundle).Components.Select(c => (c.Name, c.Fields.Count, c.EntityCount)), Is.EqualTo(expected));
        using var scope = ServiceProvider.CreateScope();
        using var dbe = Open(scope);
        Assert.That(dbe.PersistedComponents.Count, Is.EqualTo(expected.Count), "and an open accepts the file");
    }

    /// <summary>A row whose field list is not all there: refused, where it was reported with the fields missing.</summary>
    [Test]
    public void AComponentWhoseFieldListIsShort_IsRefused()
    {
        var bundle = Create(crash: false);
        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = Open(scope);
            var table = dbe.GetComponentTable<ComponentR1>();
            var chunk = dbe.PersistedComponents[OpsComp].ChunkId;
            Assert.That(SystemCrud.Read(table, chunk, out ComponentR1 row, dbe.EpochManager), Is.True);
            row.FieldCount++;
            var cs = dbe.MMF.CreateChangeSet();
            SystemCrud.Update(table, chunk, ref row, dbe.EpochManager, cs);
            cs.SaveChanges();
        }

        Assert.That(Assert.Throws<InvalidDataException>(() => DatabaseSchema.Inspect(bundle)).Message, Does.Contain(OpsComp));
    }

    private static IEnumerable<TestCaseData> Refusals()
    {
        yield return new TestCaseData((Action<ISchemaRegistrar>)(r => r.RegisterComponent<RoSvOlder>()),
            (Action<DatabaseEngine>)(d => d.RegisterComponentFromAccessor<RoSvOlder>())).SetName("Refused_Downgrade");
        yield return new TestCaseData((Action<ISchemaRegistrar>)(r => r.RegisterComponent<RoSvAsVersioned>()),
            (Action<DatabaseEngine>)(d => d.RegisterComponentFromAccessor<RoSvAsVersioned>())).SetName("Refused_StorageModeInANewRevision");
        yield return new TestCaseData((Action<ISchemaRegistrar>)(r => r.RegisterComponent<RoSvPadded>()),
            (Action<DatabaseEngine>)(d => d.RegisterComponentFromAccessor<RoSvPadded>())).SetName("Refused_PaddingAlone");
        yield return new TestCaseData((Action<ISchemaRegistrar>)(r => r.RegisterComponent<RoSvBreaking>()),
            (Action<DatabaseEngine>)(d => d.RegisterComponentFromAccessor<RoSvBreaking>())).SetName("Refused_BreakingWithNoMigration");
        yield return new TestCaseData((Action<ISchemaRegistrar>)(r =>
            {
                r.RegisterByteMigration(Sv, 2, 3, 12, 8, (_, _) => { });
                r.RegisterComponent<RoSvBreaking>();
            }),
            (Action<DatabaseEngine>)(d =>
            {
                d.RegisterByteMigration(Sv, 2, 3, 12, 8, (_, _) => { });
                d.RegisterComponentFromAccessor<RoSvBreaking>();
            })).SetName("Refused_MigrationOfOtherSizes");
    }

    /// <summary>What an open refuses, the dry run reports as invalid; the open then leaves the database as it was.</summary>
    [TestCaseSource(nameof(Refusals))]
    [VerifiesRule("SCHEMA-01")]
    public void WhatAnOpenRefuses_ValidateEvolutionReports(Action<ISchemaRegistrar> dryRun, Action<DatabaseEngine> open)
    {
        var bundle = Create(crash: false);

        var result = DatabaseSchema.ValidateEvolution(bundle, dryRun);

        Assert.That(result.IsValid, Is.False);
        Assert.That(result.Errors, Has.Count.EqualTo(1));
        Assert.That(result.Errors[0], Does.Contain(Sv));
        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            Assert.Catch<Exception>(() => open(dbe));
        }

        using (var scope = ServiceProvider.CreateScope())
        {
            using var dbe = Open(scope);
            using var tx = dbe.CreateQuickTransaction();
            Assert.That(tx.Query<RoSvArch>().Count(), Is.EqualTo(SvCount));
        }
    }

    [Test]
    public void AComponentRegisteredTwice_IsReportedOnce()
    {
        var bundle = Create(crash: false);

        var result = DatabaseSchema.ValidateEvolution(bundle, r =>
        {
            r.RegisterComponent<OpsCompV2>();
            r.RegisterComponent<OpsCompV2>();
        });

        Assert.That(result.Components.Select(c => c.ComponentName), Is.EqualTo(new[] { OpsComp }));
        Assert.That(result.Components[0].Diff, Is.Not.Null);
    }

    /// <summary>A bundle named outright is the one read, even beside another with the same stem.</summary>
    [Test]
    public void ACopyOfABundleUnderAnotherExtension_IsReadItself()
    {
        var bundle = Create(crash: false);
        var copy = Path.ChangeExtension(bundle, ".bak");
        Directory.CreateDirectory(copy);
        File.WriteAllBytes(Path.Combine(copy, "data"), new byte[IntegrityConstants.PageSize * 4]);

        Assert.Throws<InvalidDataException>(() => DatabaseSchema.Inspect(copy));
        Assert.That(DatabaseSchema.Inspect(bundle).Components, Is.Not.Empty);
    }

    [Test]
    public void ADamagedCatalogPage_IsRefused_NotReportedAsASmallerSchema()
    {
        var bundle = Create(crash: false);
        int catalogPage;
        using (var source = new OfflineBundlePageSource(bundle))
        {
            Assert.That(BootstrapReader.Read(source).TryGet(DatabaseEngine.BK_SysComponentR1, out var roots), Is.True);
            catalogPage = new SegmentWalker(source).WalkSegment(roots.GetInt(0)).Pages[1];
        }

        using (var file = new FileStream(Path.Combine(bundle, "data"), FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = (catalogPage * (long)IntegrityConstants.PageSize) + 4000;
            var value = file.ReadByte();
            file.Position--;
            file.WriteByte((byte)(value ^ 0xFF));
        }

        var error = Assert.Throws<InvalidDataException>(() => DatabaseSchema.Inspect(bundle));
        Assert.That(error.Message, Does.Contain($"page {catalogPage}"));
    }

    [Test]
    public void AnyPathWithTheDatabasesStem_NamesItsBundle()
    {
        var bundle = Create(crash: false);
        var stem = Path.Combine(Path.GetDirectoryName(bundle)!, Path.GetFileNameWithoutExtension(bundle));

        foreach (var path in new[] { stem, stem + ".bin", bundle + Path.DirectorySeparatorChar, Path.Combine(bundle, "data") })
        {
            Assert.That(DatabaseSchema.Inspect(path).Components.Any(c => c.Name == OpsComp), Is.True, path);
        }
    }
}
