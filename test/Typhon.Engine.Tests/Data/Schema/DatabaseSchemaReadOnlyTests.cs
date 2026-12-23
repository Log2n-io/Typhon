using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Typhon.Engine.Internals;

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

/// <summary>
/// <see cref="DatabaseSchema"/> writes nothing to the bundle it reads (#1820): it used to boot an engine, which created a missing data file, started a WAL
/// segment, cleared the clean-shutdown flag and flushed the data file. On a disk-backed WAL, or the bundle would have no log to disturb.
/// </summary>
[TestFixture]
[NonParallelizable]
class DatabaseSchemaReadOnlyTests : TestBase<DatabaseSchemaReadOnlyTests>
{
    private const string OpsComp = "Typhon.Schema.UnitTest.OpsComp";
    private const int EntityCount = 50;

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

            if (row.ComponentSPI != 0)
            {
                var segment = dbe.MMF.GetOrLoadChunkBasedSegment(row.ComponentSPI, row.CompSize + row.CompOverhead);
                Assert.That(component.EntityCount, Is.EqualTo(Math.Max(0, segment.AllocatedChunkCount - 1)), component.Name);
            }
        }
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
