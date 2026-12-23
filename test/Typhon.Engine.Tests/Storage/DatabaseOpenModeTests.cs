using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Typhon.Engine.Tests;

/// <summary>
/// #1821 — what an open may do to a database that is missing, present, damaged or another one: <see cref="DatabaseOpenMode"/> and
/// <see cref="PagedMMFOptions.ExpectedDatabaseId"/>, over real bundles on disk.
/// </summary>
[NonParallelizable]
class DatabaseOpenModeTests
{
    private string _dir;

    private string Bundle => Path.Combine(_dir, "world.typhon");
    private string Data => Path.Combine(Bundle, "data");
    private string Wal => Path.Combine(Bundle, "wal");

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(TestStorage.Root, nameof(DatabaseOpenModeTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort: a lingering handle must not fail the test.
        }
    }

    // ── OpenExisting ─────────────────────────────────────────────────────────────────────────────────────────────

    [Test]
    [VerifiesRule("OPEN-02")]
    public void OpenExisting_WithNoDatabase_IsRefused_AndWritesNothing()
    {
        AssertRefusedUntouched(TyphonErrorCode.DatabaseNotFound, o => o.OpenExisting());
        Assert.That(Directory.Exists(Bundle), Is.False, "not even the bundle directory");

        Directory.CreateDirectory(Bundle);
        File.WriteAllText(Path.Combine(Bundle, "notes.txt"), "not a database");
        var written = Directory.GetLastWriteTimeUtc(Bundle);
        AssertRefusedUntouched(TyphonErrorCode.DatabaseNotFound, o => o.OpenExisting());
        Assert.That(Directory.GetLastWriteTimeUtc(Bundle), Is.EqualTo(written), "not even a lock file, taken and released");
    }

    /// <summary>The answer comes before the page cache is allocated: a cache the host cannot grant must not hide it.</summary>
    [Test]
    public void OpenExisting_WithNoDatabase_IsNotFound_WhateverTheCacheSize() =>
        AssertRefusedUntouched(TyphonErrorCode.DatabaseNotFound, o => o.OpenExisting().PageCacheSize(1UL << 43));

    /// <summary>An exact open reproduces a database as written. It used to leave a data file with no schema, which the next open took for a database.</summary>
    [Test]
    public void AnExactOpen_CreatesNothing() =>
        AssertRefusedUntouched(TyphonErrorCode.DatabaseNotFound, o => o.ConfigureEngine(e => e.SchemaMatch = SchemaMatch.Exact));

    [Test]
    public void OpenExisting_WithNoParentDirectory_IsNotFound()
    {
        var ex = Assert.Throws<StorageException>(() => DatabaseEngine.Open(Path.Combine(_dir, "unplugged", "world.typhon"), o => o.OpenExisting()));
        Assert.That(ex.ErrorCode, Is.EqualTo(TyphonErrorCode.DatabaseNotFound));
        Assert.That(Directory.Exists(Path.Combine(_dir, "unplugged")), Is.False);
    }

    [Test]
    public void OpenExisting_OpensWhatIsThere_WithOrWithoutItsId()
    {
        var (id, entity) = Create();

        using (var dbe = Open(o => o.OpenExisting()))
        {
            Assert.That(dbe.DatabaseId, Is.EqualTo(id));
            Assert.That(dbe.IsNewlyCreated, Is.False);
        }

        using (var dbe = Open(o => o.OpenExisting(id)))
        {
            using var tx = dbe.CreateQuickTransaction();
            Assert.That(tx.Open(entity).Read(CompAArch.A).A, Is.EqualTo(42));
        }
    }

    // ── The expected identity ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The issue's second case: the bundle the host looked at is replaced by another database of the same name before the open.</summary>
    [TestCase(false)]
    [TestCase(true)]
    [VerifiesRule("OPEN-03")]
    public void AnotherDatabaseUnderTheSameName_IsRefused_BeforeAnythingChangesInIt(bool crashed)
    {
        var (expected, _) = Create();
        Directory.Move(Bundle, Path.Combine(_dir, "moved-aside"));
        var (other, entity) = Create(crashed);
        Assert.That(other, Is.Not.EqualTo(expected), "premise: two databases");

        var ex = AssertRefusedUntouched(TyphonErrorCode.DatabaseIdentityMismatch, o => o.OpenExisting(expected));
        Assert.That(ex.Message, Does.Contain(expected.ToString()).And.Contain(other.ToString()));

        // Refused, not damaged: a crashed one is still recovered by the open that wants it.
        using var dbe = Open(o => o.OpenExisting(other));
        using var tx = dbe.CreateQuickTransaction();
        Assert.That(tx.Open(entity).Read(CompAArch.A).A, Is.EqualTo(42));
    }

    /// <summary>A database of another name renamed into place also fails the verification and the name check: it must be told as what it is.</summary>
    [Test]
    public void ADatabaseOfAnotherName_RenamedIntoPlace_IsAnIdentityMismatch()
    {
        var (expected, _) = Create();
        Directory.Delete(Bundle, recursive: true);
        var elsewhere = Path.Combine(_dir, "another.typhon");
        DatabaseEngine.Open(elsewhere, o => Small(o).CreateNew()).Dispose();
        Directory.Move(elsewhere, Bundle);

        AssertRefusedUntouched(TyphonErrorCode.DatabaseIdentityMismatch, o => o.OpenExisting(expected));
        AssertRefusedUntouched(TyphonErrorCode.DatabaseIdentityMismatch,
            o => o.OpenExisting(expected).ConfigureStorage(s => s.VerifyOnOpen = OpenVerification.None));
    }

    [Test]
    public void ADatabaseThatRecordsNoId_IsRefused_WhenOneIsExpected()
    {
        using (var dbe = Open(o => o.CreateNew()))
        {
            dbe.MMF.MutateBootstrapAndPersist(() => dbe.MMF.Bootstrap.Set(DatabaseEngine.BK_DatabaseId, BootstrapDictionary.Value.FromInt4(0, 0, 0, 0)));
        }

        var ex = AssertRefusedUntouched(TyphonErrorCode.DatabaseIdentityMismatch, o => o.OpenExisting(Guid.NewGuid()));
        Assert.That(ex.Message, Does.Contain("records no id"));
    }

    // ── CreateNew ────────────────────────────────────────────────────────────────────────────────────────────────

    [Test]
    public void CreateNew_OnAnExistingDatabase_IsRefused_AndLeavesIt()
    {
        Create();
        AssertRefusedUntouched(TyphonErrorCode.DatabaseAlreadyExists, o => o.CreateNew());
    }

    [TestCase("chunk-summary")]
    [TestCase("notes.txt")]
    public void CreateNew_OverLeftovers_IsRefused_AndLeavesThem(string name)
    {
        Directory.CreateDirectory(Bundle);
        File.WriteAllText(Path.Combine(Bundle, name), "left over");
        var ex = AssertRefusedUntouched(TyphonErrorCode.InvalidDatabaseBundle, o => o.CreateNew());
        Assert.That(ex.Message, Does.Contain(name));
    }

    [Test]
    public void CreateNew_OverADeadProcessLock_Succeeds()
    {
        Directory.CreateDirectory(Bundle);
        File.WriteAllText(DatabaseLockFile.PathFor(Bundle), DatabaseLockFile.SerializeLock(0, DateTimeOffset.UtcNow, Environment.MachineName, false));

        using var dbe = Open(o => o.CreateNew());
        Assert.That(dbe.IsNewlyCreated, Is.True);
    }

    [Test]
    public void OtherLeftovers_DoNotStopTheDefaultMode()
    {
        Directory.CreateDirectory(Bundle);
        File.WriteAllText(Path.Combine(Bundle, "notes.txt"), "left over");
        using var dbe = Open(_ => { });
        Assert.That(dbe.IsNewlyCreated, Is.True);
    }

    /// <summary>A creation that fails can be tried again: what it wrote is removed, whichever step threw.</summary>
    [TestCase("seed")]
    [TestCase("engine")]
    public void ACreateNewThatThrows_LeavesNothing_AndCanBeRetried(string step)
    {
        if (step == "seed")
        {
            Assert.Throws<InvalidOperationException>(() => Open(o => o.CreateNew().Seed(1, _ => { }).Seed(2, _ => throw new InvalidOperationException("seed"))));
        }
        else
        {
            var notADirectory = Path.Combine(_dir, "file");
            File.WriteAllText(notADirectory, "");
            Assert.Catch(() => Open(o => o.CreateNew().ConfigureEngine(e => e.Wal.WalDirectory = notADirectory)));
        }

        Assert.That(Directory.GetFileSystemEntries(Bundle), Is.Empty);
        using var dbe = Open(o => o.CreateNew());
        Assert.That(dbe.IsNewlyCreated, Is.True);
    }

    /// <summary>The removal is CreateNew's alone, and only of the bundle: a segment outside it may be another database's.</summary>
    [Test]
    public void AFailedCreation_KeepsWhatMayNotBeItsOwn()
    {
        var elsewhere = Path.Combine(_dir, "log");
        Assert.Throws<InvalidOperationException>(() => Open(o => o.CreateNew().ConfigureEngine(e => e.Wal.WalDirectory = elsewhere)
            .Seed(1, _ => throw new InvalidOperationException("seed"))));
        Assert.That(File.Exists(Data), Is.True);
        Assert.That(Directory.GetFiles(elsewhere, "*.wal"), Is.Not.Empty);

        Directory.Delete(Bundle, recursive: true);
        Assert.Throws<InvalidOperationException>(() => Open(o => o.Seed(1, _ => throw new InvalidOperationException("seed"))));
        Assert.That(File.Exists(Data), Is.True, "the default mode keeps the database: the next open applies the seed");
    }

    /// <summary>Once the creation succeeded, a failed open of the same database removes nothing.</summary>
    [Test]
    public void ALaterFailedOpen_NeverRemovesTheDatabase()
    {
        Create();
        var before = Snapshot();
        Assert.Throws<StorageException>(() => Open(o => o.CreateNew()));
        AssertSame(before);
        Assert.Throws<InvalidOperationException>(() => Open(o => o.OpenExisting().Seed(1, _ => throw new InvalidOperationException("seed"))));
        Assert.That(File.Exists(Data), Is.True);
    }

    [Test]
    public void CreateNew_NeverAsksAYieldableHolderToLeave()
    {
        using var holder = Open(o => o.ConfigureStorage(s => s.YieldableLock = true));
        var ex = Assert.Throws<StorageException>(() => Open(o => o.CreateNew()));
        Assert.That(ex.ErrorCode, Is.EqualTo(TyphonErrorCode.DatabaseAlreadyExists));
        Assert.That(File.Exists(DatabaseLockFile.RequestPathFor(Bundle)), Is.False);
    }

    /// <summary>
    /// Creators of one fresh target, released together: one database is created, the losers are told why by a typed error, and the winner still holds its
    /// lock. Before #1821 the losers overwrote that lock, then deleted it as their own.
    /// </summary>
    [TestCase(DatabaseOpenMode.CreateNew, false)]
    [TestCase(DatabaseOpenMode.OpenOrCreate, false)]
    [TestCase(DatabaseOpenMode.OpenOrCreate, true, Description = "over a dead process's lock, which one of them takes over")]
    [CancelAfter(60_000)]
    public void ConcurrentCreators_AtMostOneSucceeds_AndKeepsItsLock(DatabaseOpenMode mode, bool deadLock)
    {
        const int rounds = 12;
        const int creators = 3;
        for (var round = 0; round < rounds; round++)
        {
            var path = Path.Combine(_dir, $"race{round}.typhon");
            if (deadLock)
            {
                Directory.CreateDirectory(path);
                File.WriteAllText(DatabaseLockFile.PathFor(path), DatabaseLockFile.SerializeLock(0, DateTimeOffset.UtcNow, Environment.MachineName, false));
            }

            using var start = new Barrier(creators);
            var opened = new DatabaseEngine[creators];
            var errors = new Exception[creators];
            var tasks = Enumerable.Range(0, creators).Select(i => Task.Factory.StartNew(() =>
            {
                start.SignalAndWait();
                try
                {
                    opened[i] = DatabaseEngine.Open(path, o => Small(o).ConfigureStorage(s => s.OpenMode = mode));
                }
                catch (Exception e)
                {
                    errors[i] = e;
                }
            }, TaskCreationOptions.LongRunning)).ToArray();
            Task.WaitAll(tasks);

            try
            {
                Assert.That(opened.Count(e => e != null), Is.EqualTo(1), $"round {round}: {string.Join(" | ", errors.Select(e => e?.Message))}");
                Assert.That(errors.Where(e => e != null), Is.All.InstanceOf<StorageException>());
                Assert.That(errors.Where(e => e != null).Select(e => ((StorageException)e).ErrorCode),
                    Is.All.AnyOf(TyphonErrorCode.DatabaseLocked, TyphonErrorCode.DatabaseAlreadyExists), $"round {round}");
                Assert.That(DatabaseLockFile.IsHeldByLiveProcess(path), Is.True, $"round {round}: the winner lost its lock file");
            }
            finally
            {
                foreach (var dbe in opened)
                {
                    dbe?.Dispose();
                }
            }

            Assert.That(DatabaseLockFile.Exists(path), Is.False, $"round {round}: the winner released its lock");
        }
    }

    // ── Orphaned WAL, in every mode ──────────────────────────────────────────────────────────────────────────────

    /// <summary>The issue's first case: a copy that left the data file out. No mode may put an empty database in its place, nor touch the log.</summary>
    [TestCase(DatabaseOpenMode.OpenOrCreate)]
    [TestCase(DatabaseOpenMode.OpenExisting)]
    [TestCase(DatabaseOpenMode.CreateNew)]
    [VerifiesRule("OPEN-01")]
    public void AWalWithoutItsDataFile_IsRefusedInEveryMode_AndKept(DatabaseOpenMode mode)
    {
        Create(crashed: true);
        File.Delete(Data);
        Assert.That(Directory.GetFiles(Wal, "*.wal"), Is.Not.Empty, "premise: the log remains");

        var ex = AssertRefusedUntouched(TyphonErrorCode.InvalidDatabaseBundle, o => o.ConfigureStorage(s => s.OpenMode = mode));
        Assert.That(ex.Message, Does.Contain("WAL remains"));
    }

    [TestCase(DatabaseOpenMode.OpenOrCreate)]
    [TestCase(DatabaseOpenMode.OpenExisting)]
    [TestCase(DatabaseOpenMode.CreateNew)]
    public void ARestoreMarkerWithoutItsDataFile_IsRefusedInEveryMode(DatabaseOpenMode mode)
    {
        Directory.CreateDirectory(Bundle);
        File.WriteAllText(Path.Combine(Bundle, RestoreMarker.FileName), "{}");
        var ex = AssertRefusedUntouched(TyphonErrorCode.InvalidDatabaseBundle, o => o.ConfigureStorage(s => s.OpenMode = mode));
        Assert.That(ex.Message, Does.Contain("restore marker"));
    }

    /// <summary>A host that injects the on-disk backend itself is protected as the default is.</summary>
    [Test]
    public void OrphanedSegments_AreFoundThroughAnInjectedBackend()
    {
        var elsewhere = Path.Combine(_dir, "log");
        Open(o => o.ConfigureEngine(e => e.Wal.WalDirectory = elsewhere)).Dispose();
        Directory.Delete(Bundle, recursive: true);

        using var walIo = new WalFileIO();
        using var provider = new ServiceCollection().AddSingleton<IWalFileIO>(walIo)
            .AddTyphon(o => Small(o.DatabaseFile(Bundle)).ConfigureEngine(e => e.Wal.WalDirectory = elsewhere)).BuildServiceProvider();
        var ex = Assert.Throws<StorageException>(() => provider.GetRequiredService<DatabaseEngine>());
        Assert.That(ex.ErrorCode, Is.EqualTo(TyphonErrorCode.InvalidDatabaseBundle));
        Assert.That(ex.Message, Does.Contain("another database"), "a shared directory's segments may not be this database's to delete");
    }

    [TestCase(DatabaseOpenMode.OpenOrCreate)]
    [TestCase(DatabaseOpenMode.CreateNew)]
    public void OrphanedSegmentsInAConfiguredWalDirectory_AreFoundBeforeTheDataFileIsCreated(DatabaseOpenMode mode)
    {
        var elsewhere = Path.Combine(_dir, "log");
        using (Open(o => o.ConfigureEngine(e => e.Wal.WalDirectory = elsewhere)))
        {
        }

        Directory.Delete(Bundle, recursive: true);
        Assert.That(Directory.GetFiles(elsewhere, "*.wal"), Is.Not.Empty, "premise: the log remains");

        AssertRefusedUntouched(TyphonErrorCode.InvalidDatabaseBundle,
            o => o.ConfigureStorage(s => s.OpenMode = mode).ConfigureEngine(e => e.Wal.WalDirectory = elsewhere));
    }

    // ── An interrupted creation ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A creation killed before its last step leaves a data file with no system schema. It opened, took commits, and the next open found none of them.
    /// </summary>
    [TestCase(DatabaseOpenMode.OpenOrCreate)]
    [TestCase(DatabaseOpenMode.OpenExisting)]
    [VerifiesRule("OPEN-04")]
    public void ADatabaseWithNoSystemSchema_IsRefused_AndLeftAsItIs(DatabaseOpenMode mode)
    {
        InterruptCreation();
        var ex = AssertRefusedUntouched(TyphonErrorCode.InvalidDatabaseBundle, o => o.ConfigureStorage(s => s.OpenMode = mode));
        Assert.That(ex.Message, Does.Contain("creation was interrupted"));
    }

    /// <summary>Storage opened on its own is the state a creation killed right after the genesis leaves: a data file, and no engine ever on it.</summary>
    private void InterruptCreation()
    {
        using var provider = new ServiceCollection().AddTyphon(o => Small(o.DatabaseFile(Bundle))).BuildServiceProvider();
        Assert.That(provider.GetRequiredService<ManagedPagedMMF>().IsDatabaseFileCreating, Is.True);
    }

    // ── The lock ─────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>On Linux nothing but the lock keeps a second engine out: an open that cannot take it is refused, never let through.</summary>
    [Test]
    public void AnOpenThatCannotTakeTheLock_IsRefused()
    {
        Create();
        Directory.CreateDirectory(DatabaseLockFile.PathFor(Bundle));   // a name that can be neither created, read nor deleted as a file
        AssertRefusedUntouched(TyphonErrorCode.DatabaseLocked, o => o.OpenExisting().ConfigureStorage(s => s.LockContentionLimit = TimeSpan.FromMilliseconds(50)));
    }

    // ── Options ──────────────────────────────────────────────────────────────────────────────────────────────────

    [Test]
    public void AnEmptyExpectedId_IsRefused_NotReadAsNoCheck() =>
        Assert.Throws<ArgumentException>(() => new TyphonOptions().OpenExisting(Guid.Empty));

    [Test]
    public void TheLastModeWins_AndDropsTheExpectedId()
    {
        using var dbe = Open(o => o.OpenExisting(Guid.NewGuid()).CreateNew());
        Assert.That(dbe.IsNewlyCreated, Is.True);
    }

    [Test]
    public void AnExpectedIdInAnotherMode_IsAConfigurationError()
    {
        Assert.Throws<OptionsValidationException>(() => Open(o => o.ConfigureStorage(s => s.ExpectedDatabaseId = Guid.NewGuid())));
        Assert.That(Directory.Exists(Bundle), Is.False);
    }

    [Test]
    public void AnUnknownMode_IsAConfigurationError() =>
        Assert.Throws<OptionsValidationException>(() => Open(o => o.ConfigureStorage(s => s.OpenMode = (DatabaseOpenMode)7)));

    [Test]
    public void TheDiPath_HonoursTheMode()
    {
        using var provider = new ServiceCollection().AddTyphon(o => Small(o.DatabaseFile(Bundle)).OpenExisting()).BuildServiceProvider();
        var ex = Assert.Throws<StorageException>(() => provider.GetRequiredService<DatabaseEngine>());
        Assert.That(ex.ErrorCode, Is.EqualTo(TyphonErrorCode.DatabaseNotFound));
        Assert.That(Directory.Exists(Bundle), Is.False);
    }

    // ── The verifiers can fail ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>With the log gone too there is nothing to refuse: the open creates an empty database, which the verifier must reject.</summary>
    [Test]
    [RuleMutant("OPEN-01")]
    public void Mutant_AnEmptyDatabaseCreatedInPlaceOfALostOne_IsReported() =>
        RuleMutants.AssertDetects("OPEN-01", NotRefused, () => AssertRefusedUntouched(TyphonErrorCode.InvalidDatabaseBundle, _ => { }));

    [Test]
    [RuleMutant("OPEN-02")]
    public void Mutant_AnOpenThatCreates_IsReported() =>
        RuleMutants.AssertDetects("OPEN-02", NotRefused, () => AssertRefusedUntouched(TyphonErrorCode.DatabaseNotFound, _ => { }));

    [Test]
    [RuleMutant("OPEN-03")]
    public void Mutant_AnotherDatabaseOpened_IsReported()
    {
        Create();
        RuleMutants.AssertDetects("OPEN-03", NotRefused, () => AssertRefusedUntouched(TyphonErrorCode.DatabaseIdentityMismatch, o => o.OpenExisting()));
    }

    [Test]
    [RuleMutant("OPEN-04")]
    public void Mutant_ACompleteDatabase_IsNotTakenForAnInterruptedOne()
    {
        Create();
        RuleMutants.AssertDetects("OPEN-04", NotRefused, () => AssertRefusedUntouched(TyphonErrorCode.InvalidDatabaseBundle, o => o.OpenExisting()));
    }

    [Test]
    [RuleMutant("OPEN-03")]
    public void Mutant_ARefusalThatTouchesTheBundle_IsReported()
    {
        Create();
        RuleMutants.AssertDetects("OPEN-03", "changed by the refused open", () =>
        {
            var before = Snapshot();
            File.AppendAllText(Data, "x");
            AssertSame(before);
        });
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────────────────────────

    private static TyphonOptions Small(TyphonOptions o) => o.PageCacheSize(PagedMMFOptions.MinimumCacheSizeBytes).ConfigureEngine(e => e.Wal.UseFUA = false);

    private DatabaseEngine Open(Action<TyphonOptions> mode) => DatabaseEngine.Open(Bundle, o =>
    {
        Small(o).Register<CompA>();
        mode(o);
    });

    private (Guid Id, EntityId Entity) Create(bool crashed = false)
    {
        using var dbe = Open(o => o.CreateNew());
        using var tx = dbe.CreateQuickTransaction(DurabilityMode.Immediate);
        var a = new CompA(42);
        var entity = tx.Spawn<CompAArch>(CompAArch.A.Set(in a));
        tx.Commit();
        dbe.SimulateUncleanShutdownForTest = crashed;
        return (dbe.DatabaseId, entity);
    }

    private const string NotRefused = "the open was not refused";

    private StorageException AssertRefusedUntouched(TyphonErrorCode code, Action<TyphonOptions> mode)
    {
        var before = Snapshot();
        var ex = Assert.Throws<StorageException>(() => Open(mode).Dispose(), NotRefused);
        Assert.That(ex.ErrorCode, Is.EqualTo(code), ex.Message);
        AssertSame(before);
        return ex;
    }

    private void AssertSame(SortedDictionary<string, string> before) =>
        Assert.That(Snapshot(), Is.EqualTo(before), "changed by the refused open");

    /// <summary>Every directory and file under the test's root, with each file's content hash and write time.</summary>
    private SortedDictionary<string, string> Snapshot()
    {
        var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var directory in Directory.GetDirectories(_dir, "*", SearchOption.AllDirectories))
        {
            entries[directory] = "directory";
        }

        foreach (var file in Directory.GetFiles(_dir, "*", SearchOption.AllDirectories))
        {
            entries[file] = $"{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))} {File.GetLastWriteTimeUtc(file):O}";
        }

        return entries;
    }
}
