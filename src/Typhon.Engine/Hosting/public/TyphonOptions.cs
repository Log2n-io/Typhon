using JetBrains.Annotations;
using System.Diagnostics.CodeAnalysis;
using System;
using System.Collections.Generic;
using System.IO;

namespace Typhon.Engine;

/// <summary>
/// Fluent configuration for the one-line Typhon setup surface — <see cref="ServiceCollectionExtensions.AddTyphon"/> and
/// <see cref="DatabaseEngine.Open(string,System.Action{TyphonOptions},Microsoft.Extensions.Logging.ILoggerFactory)"/>.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="TyphonOptions"/> is a thin façade: it accumulates configuration <b>delegates</b> that target the real option
/// types (<see cref="MemoryAllocatorOptions"/>, <see cref="ManagedPagedMMFOptions"/>, <see cref="DatabaseEngineOptions"/>).
/// It declares no duplicate settings of its own, so validation and defaults stay on those leaf types (see issue #148).
/// </para>
/// <para>
/// <see cref="Register{T}"/> is AOT-safe: it captures a <b>closed-generic</b> delegate to
/// <see cref="DatabaseEngine.RegisterComponentFromAccessor{T}"/> at configuration time, when its component type <c>T</c> is
/// statically known. No <see cref="Type"/>-keyed reflection (<c>MakeGenericType</c> / <c>MakeGenericMethod</c>) is used on
/// this path, so the trimmer preserves every instantiation.
/// </para>
/// </remarks>
[PublicAPI]
public sealed class TyphonOptions
{
    private readonly List<Action<MemoryAllocatorOptions>> _memoryAllocator = [];
    private readonly List<Action<ManagedPagedMMFOptions>> _storage = [];
    private readonly List<Action<DatabaseEngineOptions>> _engine = [];
    private readonly List<Action<DatabaseEngine>> _componentRegistrations = [];
    private SpatialGridConfig? _spatialGrid;
    private int? _maxRealms;
    private readonly List<(RealmId Id, RealmConfig Config)> _realms = [];
    private readonly List<(int Revision, Action<Transaction> Step)> _seedSteps = [];

    /// <summary>
    /// Sets the database file. The canonical extension is <c>.typhon</c>; any extension is stripped and the file stem
    /// becomes the database name, its directory the database directory. A bare name (no directory) resolves against the
    /// current working directory.
    /// </summary>
    /// <remarks>
    /// The <c>.typhon</c> extension is canonical now; the engine still materialises the on-disk file with its current
    /// convention until the <c>.typhon</c> bundle format lands (issue #450). This method is the single point that will
    /// swing to the bundle path, so callers should not encode the on-disk extension themselves.
    /// </remarks>
    /// <param name="path">The database path, e.g. <c>"game.typhon"</c> or <c>"data/game.typhon"</c>.</param>
    public TyphonOptions DatabaseFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        var name = Path.GetFileNameWithoutExtension(fullPath);

        _storage.Add(o =>
        {
            o.DatabaseName = name;
            if (!string.IsNullOrEmpty(directory))
            {
                o.DatabaseDirectory = directory;
            }
        });
        return this;
    }

    /// <summary>
    /// Opens an existing database and never creates one: a missing database is refused with <see cref="TyphonErrorCode.DatabaseNotFound"/>, and nothing is
    /// written. The last of <see cref="OpenExisting()"/>, <see cref="OpenExisting(Guid)"/> and <see cref="CreateNew"/> wins; with none, a missing database
    /// is created.
    /// </summary>
    public TyphonOptions OpenExisting() => SetOpenMode(DatabaseOpenMode.OpenExisting, Guid.Empty);

    /// <summary>
    /// <see cref="OpenExisting()"/>, and refuses any database but the one with this <see cref="DatabaseEngine.DatabaseId"/>
    /// (<see cref="TyphonErrorCode.DatabaseIdentityMismatch"/>) before recovery and before its data file or WAL changes. See
    /// <see cref="PagedMMFOptions.ExpectedDatabaseId"/>.
    /// </summary>
    /// <param name="expectedDatabaseId">The expected id. <see cref="Guid.Empty"/> is refused: it is an id that was never read, not a request for no check.</param>
    public TyphonOptions OpenExisting(Guid expectedDatabaseId)
    {
        if (expectedDatabaseId == Guid.Empty)
        {
            throw new ArgumentException("The expected database id is empty. Call OpenExisting() to open without checking the identity.",
                nameof(expectedDatabaseId));
        }

        return SetOpenMode(DatabaseOpenMode.OpenExisting, expectedDatabaseId);
    }

    /// <summary>
    /// Creates a database and never opens one: an existing database is refused with <see cref="TyphonErrorCode.DatabaseAlreadyExists"/>, leftover content
    /// with <see cref="TyphonErrorCode.InvalidDatabaseBundle"/>. If the open throws, what it created is removed and it can be tried again; a process killed
    /// during it leaves a partial bundle, which the next <see cref="CreateNew"/> refuses: deleting that one is the host's decision.
    /// </summary>
    public TyphonOptions CreateNew() => SetOpenMode(DatabaseOpenMode.CreateNew, Guid.Empty);

    private TyphonOptions SetOpenMode(DatabaseOpenMode mode, Guid expectedDatabaseId)
    {
        _storage.Add(o =>
        {
            o.OpenMode = mode;
            o.ExpectedDatabaseId = expectedDatabaseId;
        });
        return this;
    }

    /// <summary>
    /// Registers a component type for the engine. AOT-safe: captures a closed-generic call to
    /// <see cref="DatabaseEngine.RegisterComponentFromAccessor{T}"/>, applied once the engine is built.
    /// </summary>
    /// <typeparam name="T">The blittable component type.</typeparam>
    public TyphonOptions Register<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)] T>()
        where T : unmanaged
    {
        _componentRegistrations.Add(static engine => engine.RegisterComponentFromAccessor<T>());
        return this;
    }

    /// <summary>Advanced: adjust the <see cref="MemoryAllocatorOptions"/> directly.</summary>
    public TyphonOptions ConfigureMemoryAllocator(Action<MemoryAllocatorOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _memoryAllocator.Add(configure);
        return this;
    }

    /// <summary>Advanced: adjust the storage <see cref="ManagedPagedMMFOptions"/> directly (page-cache size, etc.).</summary>
    public TyphonOptions ConfigureStorage(Action<ManagedPagedMMFOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _storage.Add(configure);
        return this;
    }

    /// <summary>
    /// Sets the page-cache size in bytes — the discoverable front for <see cref="PagedMMFOptions.DatabaseCacheSize"/>.
    /// The default is 256 MiB; size it for your workload's transaction working set (a cache too small for it hits
    /// <see cref="PageCacheBackpressureTimeoutException"/>). Must be a multiple of the 8 KiB page size and at least 8 MiB; no configured maximum beyond 2³¹ − 1 pages — a size the host cannot grant is refused at startup (<see cref="TyphonErrorCode.PageCacheAllocationFailed"/>).
    /// </summary>
    /// <param name="bytes">Cache size in bytes, e.g. <c>512UL * 1024 * 1024</c> for 512 MiB.</param>
    public TyphonOptions PageCacheSize(ulong bytes)
    {
        _storage.Add(o => o.DatabaseCacheSize = bytes);
        return this;
    }

    /// <summary>Advanced: adjust the <see cref="DatabaseEngineOptions"/> directly (WAL, resources, timeouts, etc.).</summary>
    public TyphonOptions ConfigureEngine(Action<DatabaseEngineOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _engine.Add(configure);
        return this;
    }

    /// <summary>
    /// The engine's own backups (#1416): <see cref="DatabaseEngineOptions.Backup"/>. An instance rather than a delegate, so its required members (the store,
    /// the interval, the retention policy) are stated where it is built.
    /// </summary>
    /// <param name="options">The backup configuration.</param>
    public TyphonOptions Backup(BackupOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _engine.Add(o => o.Backup = options);
        return this;
    }

    /// <summary>
    /// Configures the engine-wide spatial grid — required when a registered archetype has a <c>[SpatialIndex]</c> field.
    /// The one-line setup applies this in the narrow window after archetypes are touched and before
    /// <see cref="DatabaseEngine.InitializeArchetypes"/> (which <see cref="ServiceCollectionExtensions.AddTyphon"/> /
    /// <see cref="DatabaseEngine.Open(string,Action{TyphonOptions},Microsoft.Extensions.Logging.ILoggerFactory)"/> run for
    /// you), so you don't have to reach for the manual <c>Add*</c> chain just to call
    /// <see cref="DatabaseEngine.ConfigureSpatialGrid"/>. Only the first create of a spatial database needs this — the grid
    /// config is persisted, so a later reopen reconstructs it without this call.
    /// </summary>
    public TyphonOptions ConfigureSpatialGrid(SpatialGridConfig config)
    {
        _spatialGrid = config;
        return this;
    }

    /// <summary>
    /// Sizes the realm table (<see cref="DatabaseEngine.ConfigureRealms"/>): realm ids are <c>[0, maxRealms)</c>. Required before registering a realm
    /// other than 0; never clamped.
    /// </summary>
    public TyphonOptions ConfigureRealms(int maxRealms)
    {
        _maxRealms = maxRealms;
        return this;
    }

    /// <summary>
    /// Registers a realm at open (<see cref="RealmRegistry.Register"/>). Its identity is written to the database's realm catalog the first time, and
    /// checked against it on every later open; a realm the catalog holds but the application does not register is reconstructed from it.
    /// </summary>
    public TyphonOptions RegisterRealm(RealmId id, RealmConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _realms.Add((id, config));
        return this;
    }

    /// <summary>
    /// Registers a data-seeding step tagged with a monotonic <paramref name="revision"/>. On every open the engine applies each
    /// registered step whose revision is greater than the database's committed seed revision, in <b>ascending revision order</b>,
    /// each inside its own durable transaction — bringing the instance up to date. Call it once per revision as your app evolves:
    /// <code>
    /// o.Seed(1, tx => { /* initial data */ })
    ///  .Seed(2, tx => { /* data introduced in revision 2 */ });
    /// </code>
    /// A fresh database runs every step; an existing one runs only the steps it has not applied yet. A step's data commits
    /// atomically, so a crash inside a step leaves none of it and the step re-runs on the next open. The committed revision is
    /// recorded <i>after</i> the step commits, in a separate bootstrap write: a crash in the window between the two re-runs that
    /// one step on the next open, so a step that must not duplicate its data on such a re-run should check for it first. Write your data through the
    /// supplied <see cref="Transaction"/> (<c>tx.Spawn</c>/<c>tx.OpenMut</c>); the engine commits each step for you.
    /// </summary>
    /// <param name="revision">The step's revision. Must be &gt;= 1 and unique across all <see cref="Seed"/> calls on these options.</param>
    /// <param name="step">The seeding action for this revision, given its open transaction. Do all of the step's work in that one
    /// transaction so it commits (and, on failure, rolls back) atomically.</param>
    public TyphonOptions Seed(int revision, Action<Transaction> step)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (revision < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(revision), revision, "Seed revision must be >= 1.");
        }
        foreach (var existing in _seedSteps)
        {
            if (existing.Revision == revision)
            {
                throw new ArgumentException($"A seed step for revision {revision} is already registered.", nameof(revision));
            }
        }

        _seedSteps.Add((revision, step));
        return this;
    }

    // ── Internal bridge to the existing Add* extension methods ──
    // Each configurator folds the accumulated delegates into one Action (or null when none were added, so the underlying
    // Add* method applies its defaults untouched).

    internal Action<MemoryAllocatorOptions> MemoryAllocatorConfigurator => Fold(_memoryAllocator);

    internal Action<ManagedPagedMMFOptions> StorageConfigurator => Fold(_storage);

    internal Action<DatabaseEngineOptions> EngineConfigurator => Fold(_engine);

    /// <summary>The registered <see cref="Seed"/> steps, sorted ascending by revision (empty when none). Applied once at first resolve.</summary>
    internal (int Revision, Action<Transaction> Step)[] SeedSteps
    {
        get
        {
            var steps = _seedSteps.ToArray();
            Array.Sort(steps, static (a, b) => a.Revision.CompareTo(b.Revision));
            return steps;
        }
    }

    /// <summary>Applies every captured <see cref="Register{T}"/> to a fully-constructed engine. Called once, at first resolve.</summary>
    internal void ApplyComponentRegistrations(DatabaseEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        foreach (var register in _componentRegistrations)
        {
            register(engine);
        }
    }

    /// <summary>Applies the captured spatial-grid config (if any). Must run AFTER the archetypes are touched and BEFORE
    /// <c>InitializeArchetypes</c> — the engine builds the grid + per-archetype spatial state during that call.</summary>
    internal void ApplySpatialGridConfig(DatabaseEngine engine)
    {
        if (_maxRealms.HasValue)
        {
            engine.ConfigureRealms(_maxRealms.Value);   // refuses an out-of-range count, 0 included (RLM-02)
        }

        if (_spatialGrid.HasValue)
        {
            engine.ConfigureSpatialGrid(_spatialGrid.Value);
        }

        foreach (var (id, config) in _realms)
        {
            engine.Realms.Register(id, config);
        }
    }

    private static Action<T> Fold<T>(List<Action<T>> actions)
    {
        if (actions.Count == 0)
        {
            return null;
        }

        return target =>
        {
            foreach (var action in actions)
            {
                action(target);
            }
        };
    }
}
