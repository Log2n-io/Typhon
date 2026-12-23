using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;

namespace Typhon.Engine.Tests;

/// <summary>
/// End-to-end tests for the offline integrity scanner: it must call a healthy database sound, and it must find damage that
/// the engine's own load path either cannot see or can only respond to by refusing to open.
/// </summary>
/// <remarks>
/// Every test here builds a <b>real</b> database through the normal engine path, closes it, and then reads the bytes back
/// with no engine at all. That separation is the point of the feature and therefore the point of the fixture: a test that
/// scanned through a live engine would be testing something else.
/// </remarks>
[TestFixture]
internal sealed class IntegrityScannerTests
{
    private string _root;
    private ServiceProvider _serviceProvider;

    private static string CurrentDatabaseName
    {
        get
        {
            var name = TestContext.CurrentContext.Test.Name;
            foreach (var c in new[] { '(', ')', ',', ' ', '"' })
            {
                name = name.Replace(c, '_');
            }

            const int max = 63;
            const string prefix = "Tint_";
            if (prefix.Length + name.Length > max)
            {
                name = name[^(max - prefix.Length)..];
            }

            return prefix + name;
        }
    }

    private string DbDir => Path.Combine(_root, "db");

    private string BundlePath => Path.Combine(DbDir, $"{CurrentDatabaseName}.typhon");

    [SetUp]
    public void Setup()
    {
        _root = Path.Combine(TestStorage.Root, nameof(IntegrityScannerTests), CurrentDatabaseName);
        Directory.CreateDirectory(DbDir);
        Directory.CreateDirectory(Path.Combine(_root, "wal"));

        var services = new ServiceCollection();
        services
            .AddLogging(b => b.SetMinimumLevel(LogLevel.Error))
            .AddResourceRegistry()
            .AddMemoryAllocator()
            .AddEpochManager()
            .AddHighResolutionSharedTimer()
            .AddDeadlineWatchdog()
            .AddScopedManagedPagedMemoryMappedFile(opts =>
            {
                opts.DatabaseName = CurrentDatabaseName;
                opts.DatabaseDirectory = DbDir;
                opts.DatabaseCacheSize = (ulong)PagedMMF.MinimumCacheSize * 4;
            })
            .AddScopedDatabaseEngine(opts =>
            {
                opts.Wal = new WalWriterOptions
                {
                    WalDirectory = Path.Combine(_root, "wal"),
                    GroupCommitIntervalMs = 5,
                    UseFUA = false,
                    SegmentSize = 4 * 1024 * 1024,
                    PreAllocateSegments = 1
                };
            });

        _serviceProvider = services.BuildServiceProvider();
        _serviceProvider.EnsureFileDeleted<ManagedPagedMMFOptions>();
    }

    [TearDown]
    public void TearDown()
    {
        _serviceProvider?.Dispose();
        _serviceProvider = null;

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // best-effort cleanup
        }
    }

    /// <summary>Builds a small, fully-committed database and closes it cleanly.</summary>
    private void BuildHealthyDatabase(int entityCount = 64)
    {
        using var scope = _serviceProvider.CreateScope();
        var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
        dbe.RegisterComponentFromAccessor<CompA>();
        dbe.InitializeArchetypes();

        using (var uow = dbe.CreateUnitOfWork(DurabilityMode.Immediate))
        {
            for (var i = 0; i < entityCount; i++)
            {
                using var tx = uow.CreateTransaction();
                var comp = new CompA(i + 1, i, i);
                tx.Spawn<CompAArch>(CompAArch.A.Set(in comp));
                tx.Commit();
            }

            uow.Flush();
        }

        dbe.ForceCheckpoint();
    }

    private IntegrityReport Scan(ScanDepth depth = ScanDepth.Standard)
    {
        using var source = new OfflineBundlePageSource(BundlePath);
        return IntegrityScanner.Scan(source, new IntegrityOptions { Depth = depth });
    }

    private static void DamagePage(string bundlePath, int filePageIndex, Action<byte[]> mutate)
    {
        var dataPath = Path.Combine(bundlePath, IntegrityConstants.DataFileName);
        var page = new byte[IntegrityConstants.PageSize];
        using var fs = new FileStream(dataPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        fs.Seek(filePageIndex * (long)IntegrityConstants.PageSize, SeekOrigin.Begin);
        fs.ReadExactly(page);
        mutate(page);
        fs.Seek(filePageIndex * (long)IntegrityConstants.PageSize, SeekOrigin.Begin);
        fs.Write(page);
    }

    // ── The baseline: a healthy database must be called sound ────────────────────────────────────────────────────────
    // This is the test that matters most. A checker that reports findings on a healthy database is worse than no checker,
    // because every real finding then arrives inside a haystack of noise nobody trusts.

    [Test]
    [CancelAfter(30_000)]
    public void HealthyDatabase_ScansSound()
    {
        BuildHealthyDatabase();
        _serviceProvider.Dispose();
        _serviceProvider = null;

        var report = Scan();

        Assert.That(report.Verdict, Is.EqualTo(IntegrityVerdict.Sound),
            "A cleanly-closed database must scan clean.\n" + IntegrityReportText.Render(report));
        Assert.That(report.Identity.Name, Is.EqualTo(CurrentDatabaseName), "the scanner must read the database name from page 0");
        Assert.That(report.Identity.MetaSlot, Is.AnyOf(0, 1), "one of the two meta slots must have been selected");
        Assert.That(report.Totals.SegmentsWalked, Is.GreaterThan(0), "a real database has segments; walking none means discovery failed");
        Assert.That(report.Totals.PagesScanned, Is.GreaterThan(0));
    }

    [Test]
    [CancelAfter(30_000)]
    public void HealthyDatabase_DeepScanIsAlsoSound()
    {
        BuildHealthyDatabase();
        _serviceProvider.Dispose();
        _serviceProvider = null;

        var report = Scan(ScanDepth.Deep);

        Assert.That(report.Verdict, Is.EqualTo(IntegrityVerdict.Sound),
            "Deep depth adds the occupancy cross-check, which must agree on a healthy database.\n" + IntegrityReportText.Render(report));
    }

    /// <summary>
    /// The limits block is not optional and not suppressible, including on a green report. A report that says "Sound"
    /// without stating what it could not have seen is telling the operator something materially untrue.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public void GreenReport_StillCarriesTheLimitsBlock()
    {
        BuildHealthyDatabase();
        _serviceProvider.Dispose();
        _serviceProvider = null;

        var report = Scan();
        var text = IntegrityReportText.Render(report);

        Assert.That(report.Verdict, Is.EqualTo(IntegrityVerdict.Sound));
        Assert.That(text, Does.Contain("LIMITS OF THIS SCAN"));
        Assert.That(text, Does.Contain("INTERNALLY CONSISTENT"), "the structural blind spot must be stated verbatim");
    }

    // ── Damage the scanner must find ─────────────────────────────────────────────────────────────────────────────────

    [Test]
    [CancelAfter(30_000)]
    public void TornDataPage_IsReportedWithItsChecksums()
    {
        BuildHealthyDatabase();
        _serviceProvider.Dispose();
        _serviceProvider = null;

        // Pick an allocated, non-reserved page from the healthy scan so the damage lands somewhere that matters.
        var baseline = Scan();
        Assert.That(baseline.Verdict, Is.EqualTo(IntegrityVerdict.Sound), "precondition: the database starts healthy");

        var target = baseline.Identity.PageCount - 1;
        DamagePage(BundlePath, target, page => page[IntegrityConstants.PageHeaderSize + 16] ^= 0xFF);

        var report = Scan();

        Assert.That(report.Verdict, Is.Not.EqualTo(IntegrityVerdict.Sound), "a flipped byte inside a page must not scan clean");
        Assert.That(report.Findings.Any(f => f.Code == "CHK-PHY-01"), Is.True,
            "the checksum check must fire.\n" + IntegrityReportText.Render(report));
    }

    /// <summary>
    /// The scenario that most justifies offline-first: both meta slots damaged. The engine refuses to open at all, so an
    /// engine-hosted checker is unavailable in exactly the case where someone most wants one. The offline scanner turns a
    /// total loss into a diagnosis.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public void BothMetaSlotsCorrupt_IsDiagnosedRatherThanUnopenable()
    {
        BuildHealthyDatabase();
        _serviceProvider.Dispose();
        _serviceProvider = null;

        DamagePage(BundlePath, 0, page => page.AsSpan(200, 64).Fill(0xAB));
        DamagePage(BundlePath, 1, page => page.AsSpan(200, 64).Fill(0xCD));

        var report = Scan();

        Assert.That(report.Verdict, Is.EqualTo(IntegrityVerdict.Unopenable));
        var finding = report.Findings.FirstOrDefault(f => f.Code == "CHK-BOO-03");
        Assert.That(finding, Is.Not.Null, "the meta-pair check must fire.\n" + IntegrityReportText.Render(report));
        Assert.That(finding.Detail, Does.Contain("Slot 0"), "the report must say what was wrong with EACH slot, not just that it failed");
        Assert.That(finding.Detail, Does.Contain("Slot 1"));
    }

    /// <summary>
    /// One damaged meta slot is survivable by design — that is what the A/B pair is for — so the scan must still succeed
    /// and pick the good slot, while saying out loud that the database is now running without a fallback.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public void OneMetaSlotCorrupt_StillReadsTheOther()
    {
        BuildHealthyDatabase();
        _serviceProvider.Dispose();
        _serviceProvider = null;

        var baseline = Scan();
        var goodSlot = baseline.Identity.MetaSlot;
        var badSlot = 1 - goodSlot;

        DamagePage(BundlePath, badSlot, page => page.AsSpan(200, 64).Fill(0xAB));

        var report = Scan();

        Assert.That(report.Identity.MetaSlot, Is.EqualTo(goodSlot), "the surviving slot must still be selected");
        Assert.That(report.Identity.Name, Is.EqualTo(CurrentDatabaseName), "identity must still be readable from the good slot");
        Assert.That(report.Verdict, Is.Not.EqualTo(IntegrityVerdict.Unopenable), "one bad slot is not fatal");
        Assert.That(report.Findings.Any(f => f.Code == "CHK-BOO-03"), Is.True, "but it must be reported");
    }

    [Test]
    [CancelAfter(30_000)]
    public void NotATyphonDatabase_IsRejectedWithoutCrashing()
    {
        BuildHealthyDatabase();
        _serviceProvider.Dispose();
        _serviceProvider = null;

        // Overwrite the signature in both slots but keep each page's checksum valid, so the scanner reaches the identity
        // check rather than stopping at the pair check.
        for (var slot = 0; slot <= 1; slot++)
        {
            DamagePage(BundlePath, slot, page =>
            {
                page.AsSpan(PagedMMF.PageBaseHeaderSize, 32).Clear();
                System.Text.Encoding.UTF8.GetBytes("NotTyphon").CopyTo(page.AsSpan(PagedMMF.PageBaseHeaderSize));
                var crc = Crc32CUtil.ComputeSkipping(page, PageBaseHeader.PageChecksumOffset, PageBaseHeader.PageChecksumSize);
                BitConverter.GetBytes(crc).CopyTo(page.AsSpan(PageBaseHeader.PageChecksumOffset));
            });
        }

        var report = Scan();

        Assert.That(report.Verdict, Is.EqualTo(IntegrityVerdict.Unopenable));
        Assert.That(report.Findings.Any(f => f.Code == "CHK-BOO-02"), Is.True,
            "the identity check must fire.\n" + IntegrityReportText.Render(report));
    }

    /// <summary>
    /// A checker that crashes on the input it exists to diagnose is worse than useless, so garbage must produce a
    /// <i>report</i>, never an exception. This is the traversal-safety requirement stated as a test.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public void TotalGarbage_ProducesAReportRatherThanAnException()
    {
        BuildHealthyDatabase();
        _serviceProvider.Dispose();
        _serviceProvider = null;

        var dataPath = Path.Combine(BundlePath, IntegrityConstants.DataFileName);
        var length = new FileInfo(dataPath).Length;
        var random = new Random(20260809);
        var noise = new byte[length];
        random.NextBytes(noise);
        File.WriteAllBytes(dataPath, noise);

        IntegrityReport report = null;
        Assert.DoesNotThrow(() => report = Scan(ScanDepth.Deep), "a scan of pure noise must not throw");
        Assert.That(report, Is.Not.Null);
        Assert.That(report.Verdict, Is.EqualTo(IntegrityVerdict.Unopenable));
    }

    [Test]
    [CancelAfter(30_000)]
    public void TruncatedFile_IsReported()
    {
        BuildHealthyDatabase();
        _serviceProvider.Dispose();
        _serviceProvider = null;

        var dataPath = Path.Combine(BundlePath, IntegrityConstants.DataFileName);
        using (var fs = new FileStream(dataPath, FileMode.Open, FileAccess.Write))
        {
            fs.SetLength(fs.Length - 1024);
        }

        var report = Scan();

        Assert.That(report.Findings.Any(f => f.Code == "CHK-BOO-01"), Is.True,
            "a file truncated mid-page must be reported.\n" + IntegrityReportText.Render(report));
    }

    // ── Report shape ─────────────────────────────────────────────────────────────────────────────────────────────────

    [Test]
    [CancelAfter(30_000)]
    public void Report_RendersAsValidJson()
    {
        BuildHealthyDatabase();
        _serviceProvider.Dispose();
        _serviceProvider = null;

        var report = Scan();
        var json = IntegrityReportJson.Render(report);

        Assert.DoesNotThrow(() => System.Text.Json.JsonDocument.Parse(json), "the report's JSON form must parse:\n" + json);

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.That(doc.RootElement.GetProperty("verdict").GetString(), Is.EqualTo("Sound"));
        Assert.That(doc.RootElement.GetProperty("reportVersion").GetInt32(), Is.EqualTo(IntegrityReport.ReportVersion));
        Assert.That(doc.RootElement.GetProperty("limits").GetProperty("structural").GetString(), Is.Not.Empty,
            "the limits block must survive into the machine-readable form too");
    }

    [Test]
    [CancelAfter(30_000)]
    public void ExitCodes_DistinguishDivergenceFromDataLoss()
    {
        BuildHealthyDatabase();
        _serviceProvider.Dispose();
        _serviceProvider = null;

        var sound = Scan();
        Assert.That(sound.ExitCode, Is.EqualTo(0), "sound must be 0 so a CI gate passes");

        DamagePage(BundlePath, 0, page => page.AsSpan(200, 64).Fill(0xAB));
        DamagePage(BundlePath, 1, page => page.AsSpan(200, 64).Fill(0xCD));

        Assert.That(Scan().ExitCode, Is.EqualTo(4), "unopenable must be distinguishable from every lesser verdict");
    }

    // ── Verify on open ───────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The clean-shutdown flag records that the last process closed properly, not that the bytes survived. A database
    /// damaged while it was closed must be refused rather than served — that is the whole decision behind verify-on-open.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public void DatabaseDamagedWhileClosed_IsRefusedOnOpen()
    {
        BuildHealthyDatabase();
        _serviceProvider.Dispose();
        _serviceProvider = null;

        DamagePage(BundlePath, 0, page => page.AsSpan(200, 64).Fill(0xAB));
        DamagePage(BundlePath, 1, page => page.AsSpan(200, 64).Fill(0xCD));

        using var reopened = BuildProviderWithoutDeleting();
        var ex = Assert.Catch<Exception>(() =>
        {
            using var scope = reopened.CreateScope();
            scope.ServiceProvider.GetRequiredService<ManagedPagedMMF>();
        });

        var integrity = FindIntegrityException(ex);
        Assert.That(integrity, Is.Not.Null, "the open must fail with the integrity report attached, not a bare error");
        Assert.That(integrity.Report.Verdict, Is.EqualTo(IntegrityVerdict.Unopenable));
        Assert.That(integrity.Message, Does.Contain("typhon check"), "and must tell the operator what to run next");
    }

    /// <summary>
    /// A database with a merely degraded structure still opens. Refusing it would be the cure being worse than the
    /// disease — the point of the tier is to catch what makes opening actively harmful, not to be maximally strict.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public void NonFatalFindings_DoNotBlockTheOpen()
    {
        BuildHealthyDatabase();
        _serviceProvider.Dispose();
        _serviceProvider = null;

        var baseline = Scan();
        DamagePage(BundlePath, 1 - baseline.Identity.MetaSlot, page => page.AsSpan(300, 128).Fill(0xAB));

        Assert.That(Scan().Findings.Any(f => f.Severity == IntegritySeverity.Divergence), Is.True, "precondition: a non-fatal finding exists");

        using var reopened = BuildProviderWithoutDeleting();
        Assert.DoesNotThrow(() =>
        {
            using var scope = reopened.CreateScope();
            scope.ServiceProvider.GetRequiredService<ManagedPagedMMF>();
        }, "one degraded meta slot must not stop the database opening from the other");
    }

    [Test]
    [CancelAfter(30_000)]
    public void VerificationCanBeTurnedOff()
    {
        BuildHealthyDatabase();
        _serviceProvider.Dispose();
        _serviceProvider = null;

        DamagePage(BundlePath, 0, page => page.AsSpan(200, 64).Fill(0xAB));
        DamagePage(BundlePath, 1, page => page.AsSpan(200, 64).Fill(0xCD));

        var services = new ServiceCollection();
        services
            .AddLogging(b => b.SetMinimumLevel(LogLevel.Critical))
            .AddResourceRegistry()
            .AddMemoryAllocator()
            .AddEpochManager()
            .AddScopedManagedPagedMemoryMappedFile(opts =>
            {
                opts.DatabaseName = CurrentDatabaseName;
                opts.DatabaseDirectory = DbDir;
                opts.VerifyOnOpen = OpenVerification.None;
            });

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // With verification off the open still fails — but through the engine's own meta-pair selection, not the checker.
        // The escape hatch removes the instrument, not the underlying protection.
        var ex = Assert.Catch<Exception>(() => scope.ServiceProvider.GetRequiredService<ManagedPagedMMF>());
        Assert.That(FindIntegrityException(ex), Is.Null, "with verification off, the checker must not be what refuses the open");
    }

    /// <summary>
    /// Builds a provider over the SAME on-disk database without deleting it first. <see cref="Setup"/> deliberately wipes
    /// the file so each test starts clean; a reopen test must not, or it would be opening a database it just recreated.
    /// </summary>
    private ServiceProvider BuildProviderWithoutDeleting()
    {
        var services = new ServiceCollection();
        services
            .AddLogging(b => b.SetMinimumLevel(LogLevel.Critical))
            .AddResourceRegistry()
            .AddMemoryAllocator()
            .AddEpochManager()
            .AddScopedManagedPagedMemoryMappedFile(opts =>
            {
                opts.DatabaseName = CurrentDatabaseName;
                opts.DatabaseDirectory = DbDir;
                opts.DatabaseCacheSize = (ulong)PagedMMF.MinimumCacheSize * 4;
            });

        return services.BuildServiceProvider();
    }

    private static DatabaseIntegrityException FindIntegrityException(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is DatabaseIntegrityException integrity)
            {
                return integrity;
            }
        }

        return null;
    }

    /// <summary>
    /// The spine tier runs on <b>every open</b>, so its cost must be bounded by the number of segments, not by the size
    /// of the database. This asserts the I/O it actually performs.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The first version of this test asserted <c>Totals.PagesScanned == 0</c> and passed — while the implementation was
    /// reading every page in the file on every open. That counter is only incremented by the <i>later</i> checksum sweep,
    /// so it measured a different thing than the one that mattered and turned a serious performance defect into a green
    /// test. The lesson is specific: when the claim is about cost, assert at the boundary where the cost is incurred.
    /// </para>
    /// <para>
    /// The bound is expressed against page count rather than as a wall-clock number so it cannot be flaky, and it is
    /// deliberately generous — the point is to catch O(database), not to police a constant.
    /// </para>
    /// </remarks>
    [Test]
    [CancelAfter(30_000)]
    public void SpineTier_ReadsSegmentsNotTheWholeFile()
    {
        BuildHealthyDatabase(512);
        _serviceProvider.Dispose();
        _serviceProvider = null;

        using var source = new OfflineBundlePageSource(BundlePath);
        var report = IntegrityScanner.VerifySpine(source);

        Assert.That(report.Verdict, Is.EqualTo(IntegrityVerdict.Sound), IntegrityReportText.Render(report));
        Assert.That(report.Totals.SegmentsWalked, Is.GreaterThan(0), "it must still resolve the segments the bootstrap names");
        Assert.That(report.Limits.ChecksSkipped, Is.Not.Empty, "and say which checks it skipped");

        Assert.That(source.PagesRead, Is.LessThan(source.PageCount),
            $"the spine tier read {source.PagesRead} pages of a {source.PageCount}-page database — it must not sweep the file. "
            + "This tier is on by default at every open, so O(database) here is a tax on every open of every database.");

        // A few pages per segment plus the meta pair. Generous, but O(segments) rather than O(pages) is the property.
        var budget = (report.Totals.SegmentsWalked * 8L) + 16;
        Assert.That(source.PagesRead, Is.LessThanOrEqualTo(budget),
            $"read {source.PagesRead} pages for {report.Totals.SegmentsWalked} segments; the tier is meant to cost a few "
            + "pages per segment.");
    }

    /// <summary>
    /// The same bound, restated where it bites: growing the database must not grow what an open costs.
    /// </summary>
    [Test]
    [CancelAfter(60_000)]
    public void SpineTierCost_DoesNotGrowWithTheDatabase()
    {
        BuildHealthyDatabase(64);
        _serviceProvider.Dispose();
        _serviceProvider = null;

        long smallReads;
        int smallPages;
        using (var small = new OfflineBundlePageSource(BundlePath))
        {
            IntegrityScanner.VerifySpine(small);
            smallReads = small.PagesRead;
            smallPages = small.PageCount;
        }

        Directory.Delete(_root, recursive: true);   // the WAL lies outside the bundle: left behind, it forbids a new database (OPEN-01)
        Setup();
        BuildHealthyDatabase(30_000);
        _serviceProvider.Dispose();
        _serviceProvider = null;

        using var big = new OfflineBundlePageSource(BundlePath);
        IntegrityScanner.VerifySpine(big);

        Assert.That(big.PageCount, Is.GreaterThan(smallPages * 4), "precondition: the second database is materially larger");
        Assert.That(big.PagesRead, Is.LessThan(smallReads * 4),
            $"spine read {smallReads} pages on a {smallPages}-page database and {big.PagesRead} on a {big.PageCount}-page one. "
            + "The cost must track segment count, not file size.");
    }

    // ── Forward chains and the chunk summary (#1143): checked at Quick, never by the tier every open runs ─────────────────────────────────────────

    /// <summary>
    /// A database built in one transaction, checkpointed, and closed — cleanly, or as a crash. The chain tests need segments a few pages long, not one
    /// commit per entity.
    /// </summary>
    private void BuildBulkDatabase(int entityCount, bool uncleanClose = false)
    {
        using (var scope = _serviceProvider.CreateScope())
        {
            var dbe = scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
            dbe.RegisterComponentFromAccessor<CompA>();
            dbe.InitializeArchetypes();
            using (var tx = dbe.CreateQuickTransaction(DurabilityMode.Immediate))
            {
                for (var i = 0; i < entityCount; i++)
                {
                    var comp = new CompA(i + 1, i, i);
                    tx.Spawn<CompAArch>(CompAArch.A.Set(in comp));
                }

                tx.Commit();
            }

            dbe.ForceCheckpoint();
            dbe.SimulateUncleanShutdownForTest = uncleanClose;
        }

        _serviceProvider.Dispose();
        _serviceProvider = null;
    }

    /// <summary>A provider over the existing bundle that verifies at <paramref name="verify"/> when the storage opens.</summary>
    private ServiceProvider BuildVerifyingProvider(OpenVerification verify)
    {
        var services = new ServiceCollection();
        services
            .AddLogging(b => b.SetMinimumLevel(LogLevel.Critical))
            .AddResourceRegistry()
            .AddMemoryAllocator()
            .AddEpochManager()
            .AddHighResolutionSharedTimer()
            .AddDeadlineWatchdog()
            .AddScopedManagedPagedMemoryMappedFile(opts =>
            {
                opts.DatabaseName = CurrentDatabaseName;
                opts.DatabaseDirectory = DbDir;
                opts.DatabaseCacheSize = (ulong)PagedMMF.MinimumCacheSize * 4;
                opts.VerifyOnOpen = verify;
            });

        return services.BuildServiceProvider();
    }

    /// <summary>Counting a forward chain reads every data page, so Spine leaves it to Quick — and says so.</summary>
    [Test]
    [CancelAfter(30_000)]
    public void SpineTier_LeavesTheForwardChainsToQuick_AndSaysSo()
    {
        BuildBulkDatabase(512);

        var report = Scan(ScanDepth.Spine);

        Assert.That(report.Limits.ChecksSkipped, Has.Some.Contains(Internals.SegmentChecks.DirectoryChain));
    }

    /// <summary>
    /// A chain that stops a page short of its directory is found at Quick, from the forward pointers the sweep records, and not at Spine. It refuses an
    /// open — through open-time verification, not just in principle — unless the crash path will replace the segment: after an unclean close, and only
    /// for the kinds it replaces with a fresh one. What WAL replay then refills is only what followed the last checkpoint (#1180).
    /// </summary>
    [TestCase(StorageSegmentKind.Cluster, false, true, TestName = "AShortenedClusterChain_AfterACleanClose_RefusesTheOpen")]
    [TestCase(StorageSegmentKind.Cluster, true, false, TestName = "AShortenedClusterChain_AfterACrash_OpensForRecoveryToRebuild")]
    [TestCase(StorageSegmentKind.Revision, true, true, TestName = "AShortenedRevisionChain_AfterACrash_RefusesTheOpen")]
    [CancelAfter(30_000)]
    [VerifiesRule("CS-08")]
    public void AShortenedChain_IsFoundAtQuick_AndRefusesTheOpenUnlessRecoveryRebuildsIt(StorageSegmentKind kind, bool uncleanClose, bool refused)
    {
        BuildBulkDatabase(3000, uncleanClose);
        var damage = Integrity.DamageKit.ShortenForwardChain(BundlePath, out var root, kind);

        Assert.That(Scan(ScanDepth.Spine).Findings.Any(f => f.Code == Internals.SegmentChecks.DirectoryChain), Is.False, "Spine does not read chains");
        var report = Scan(ScanDepth.Quick);
        if (!uncleanClose)
        {
            Integrity.DamageKit.AssertDetectedExactly(report, damage);
        }

        // After an unclean close this fixture's WAL, kept outside the bundle, also reads as missing (CHK-BOO-06): DataLoss, never refusing.
        Assert.That(report.Findings.Single(f => f.Code == Internals.SegmentChecks.DirectoryChain).Locus.SegmentRootPage, Is.EqualTo(root));

        using var reopened = BuildVerifyingProvider(OpenVerification.Quick);
        Exception thrown = null;
        try
        {
            using var scope = reopened.CreateScope();
            scope.ServiceProvider.GetRequiredService<ManagedPagedMMF>();
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        if (refused)
        {
            Assert.That(FindIntegrityException(thrown), Is.Not.Null, "the open must be refused, with the report attached");
        }
        else
        {
            Assert.That(thrown, Is.Null, "after an unclean close the crash path replaces this kind of segment: the finding is reported, the open proceeds");
        }
    }

    /// <summary>
    /// A chain that never ends is fatal, found from the recorded pointers by a constant-memory cycle test rather than a visited set of every page.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public void QuickTier_ReportsAChainThatLoopsBackOnItself_AsFatal()
    {
        BuildBulkDatabase(3000);
        var damage = Integrity.DamageKit.LoopForwardChain(BundlePath, out _);

        var report = Scan(ScanDepth.Quick);

        Integrity.DamageKit.AssertDetectedExactly(report, damage);
        Assert.That(report.Findings.Single(f => f.Code == Internals.SegmentChecks.DirectoryTraversal).Severity, Is.EqualTo(IntegritySeverity.Fatal));
    }
}
