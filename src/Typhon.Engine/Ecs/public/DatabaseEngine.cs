using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Runtime.InteropServices;
using System.Threading;
using System.Reflection;
using System.Linq.Expressions;
using Typhon.Engine.internals;
using Typhon.Schema.Definition;

namespace Typhon.Engine;

/// <summary>
/// Persisted schema descriptor for a single field of a component (revision-1 layout). Stored inside the owning component's
/// <see cref="ComponentR1.Fields"/> collection to make the database self-describing.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
[PublicAPI]
public struct FieldR1
{
    /// <summary>Fully-qualified schema name of this field-descriptor record ("Typhon.Schema.Field").</summary>
    public const string SchemaName = "Typhon.Schema.Field";

    /// <summary>Field name as declared on the component POCO.</summary>
    public String64 Name;

    /// <summary>Stable numeric id of the field within its component.</summary>
    public int FieldId;

    /// <summary>Logical field type.</summary>
    public FieldType Type;

    /// <summary>For an enum field, the primitive type backing the enum; equal to <see cref="Type"/> for non-enum fields.</summary>
    public FieldType UnderlyingType;

    /// <summary>Root page index (SPI) of this field's dedicated index segment; 0 when the field has no such segment.</summary>
    public uint IndexSPI;

    /// <summary><c>true</c> when the field is declared static — not stored per entity, and excluded from <see cref="ComponentR1.FieldCount"/>.</summary>
    public bool IsStatic;

    /// <summary><c>true</c> when the field is indexed.</summary>
    public bool HasIndex;

    /// <summary><c>true</c> when the field's index permits multiple entries per key (multi-value index).</summary>
    public bool IndexAllowMultiple;

    /// <summary>True when the field is its component's <c>[RealmKey]</c> (Realms C2). Persisted so removing or moving the key is a breaking schema change:
    /// the realm is what places every entity, and losing it silently would merge every realm's clusters into realm 0. Occupies what was padding.</summary>
    public bool IsRealmKey;

    /// <summary><c>true</c> when the field's index skips key 0, "no data" (<c>[Index(Sparse = true)]</c>, IX-09). Persisted so turning it on or off
    /// rebuilds the index: a tree built dense holds key-0 entries a sparse one never removes, and one built sparse is missing the entities a dense one
    /// must find.</summary>
    public bool IndexSparse;

    /// <summary>Element count when the field is a fixed-length array; 0 for scalar fields (see <see cref="IsArray"/>).</summary>
    public int ArrayLength;

    /// <summary>Byte offset of the field within the component's per-entity storage.</summary>
    public int OffsetInComponentStorage;

    /// <summary>Byte size of the field within the component's per-entity storage.</summary>
    public int SizeInComponentStorage;

    /// <summary><c>true</c> when <see cref="ArrayLength"/> &gt; 0, i.e. the field is a fixed-length array.</summary>
    public bool IsArray => ArrayLength > 0;
}

/// <summary>
/// Persisted schema descriptor for a registered component (revision-1 layout). One row per component; makes the database self-describing and
/// enables load-time schema validation against the runtime component definitions.
/// </summary>
// TYPHON013 suppressed, and this is the diagnostic's own documented escape hatch rather than a workaround. A catalog row is never passed to Spawn: it is
// written through the component table directly (_componentsTable, see RegisterSchemaComponents), so the 112-byte inline payload a ComponentValue carries does not apply. Splitting it would
// split one logical record for no reader's benefit, and both halves are already on disk.
#pragma warning disable TYPHON013
[Component(SchemaName, 1)]
[StructLayout(LayoutKind.Sequential)]
[PublicAPI]
public struct ComponentR1
{
    /// <summary>Fully-qualified schema name of this record ("Typhon.Schema.Component").</summary>
    public const string SchemaName = "Typhon.Schema.Component";

    /// <summary>Registered component schema name.</summary>
    public String64 Name;

    /// <summary>Full CLR type name of the POCO backing this component.</summary>
    public String64 POCOType;

    /// <summary>Size in bytes of the component's per-entity data (pure struct, excluding overhead).</summary>
    public int CompSize;

    /// <summary>Per-entity storage overhead in bytes for this component's layout; 0 when the layout carries no overhead.</summary>
    public int CompOverhead;

    /// <summary>Root page index (SPI) of the component data segment.</summary>
    public int ComponentSPI;

    /// <summary>Root page index (SPI) of the component's revision-table segment; 0 when the component has no revision chain (non-Versioned).</summary>
    public int VersionSPI;

    /// <summary>Field descriptors for this component in declaration order, stored inline as a variable-size collection.</summary>
    public ComponentCollection<FieldR1> Fields;

    /// <summary>Schema revision of the component definition, from its <c>[Component(..., revision)]</c> attribute.</summary>
    public int SchemaRevision;

    /// <summary>Number of non-static fields (static fields are not counted).</summary>
    public int FieldCount;

    /// <summary>The component's <see cref="Typhon.Schema.Definition.StorageMode"/>, persisted as its underlying byte value.</summary>
    public byte StorageMode;

    /// <summary>AssemblyR1 row id (chunkId) of the assembly that declares this component. 0 = core engine assembly (implicit, never in the manifest).</summary>
    public ushort AssemblyId;
}
#pragma warning restore TYPHON013

/// <summary>
/// Persisted archetype schema. One entity per registered archetype.
/// Enables load-time validation: mismatch between persisted and runtime archetype definitions → hard error.
/// </summary>
/// <remarks>
/// Revision 2 (#661) appends <see cref="ClusterIndexSPI"/> / <see cref="ClusterString64IndexSPI"/>. Both are appended, so every pre-existing field keeps its
/// id, and an added field is <c>CompatibilityLevel.Compatible</c> — <c>SchemaEvolutionEngine</c> zero-fills it with no migration function, and zero is already
/// the "not persisted, rebuild" sentinel the other SPIs use.
/// </remarks>
// Pack = 4: the natural layout rounds the fields' 108 bytes up to 112 for NextEntityKey's 8-byte alignment, and a component column is strided by sizeof(T), so
// those 4 bytes would be stored, logged and checkpointed per archetype without carrying a field (#816, TYPHON010). Capping alignment at 4 removes the rounding
// and — verified field by field — moves no offset, so the stride stays the 108 this component has always had and no BK_SystemSchemaRevision bump is due
// (SCHEMA-05). Pack rather than Size because it follows the fields: add one and the layout adjusts, where a pinned Size would silently rot.
[Component(SchemaName, 2)]
[StructLayout(LayoutKind.Sequential, Pack = 4)]
[PublicAPI]
public struct ArchetypeR1
{
    /// <summary>Fully-qualified schema name of this record ("Typhon.Schema.Archetype").</summary>
    public const string SchemaName = "Typhon.Schema.Archetype";

    /// <summary>Archetype CLR type name (e.g., "Building").</summary>
    public String64 Name;

    /// <summary>Per-process catalog id (from <c>[Archetype]</c> today; generator-assigned after Phase 5). Identity re-match on reopen is by
    /// <see cref="Name"/>, not this value — it is not stable across processes once the generator owns numbering.</summary>
    public ushort ArchetypeId;

    /// <summary>Per-DB, engine-assigned archetype routing id — the value embedded in every <see cref="EntityId"/> of this archetype. Assigned monotonically
    /// (dense) on first registration into this database, persisted here, and restored by <see cref="Name"/> match on reopen so existing EntityIds keep
    /// resolving. This is the durable per-DB archetype identity used for EntityId routing.</summary>
    public ushort RoutingId;

    /// <summary>Parent archetype ID (0xFFFF = no parent).</summary>
    public ushort ParentArchetypeId;

    /// <summary>Total component count (own + inherited).</summary>
    public byte ComponentCount;

    /// <summary>Reserved padding to preserve field alignment; unused.</summary>
    public byte _pad0;

    /// <summary>Schema revision from [Archetype(Revision)].</summary>
    public int Revision;

    /// <summary>Component schema names in slot order, stored in VSBS.</summary>
    public ComponentCollection<String64> ComponentNames;

    /// <summary>Root page index of the EntityMap segment (0 = not persisted, rebuild from PK indexes).</summary>
    public int EntityMapSPI;

    /// <summary>Root page index of the ClusterSegment (0 = no cluster storage).</summary>
    public int ClusterSegmentSPI;

    /// <summary>Resume entity key counter on reopen (avoids scanning PK indexes).</summary>
    public long NextEntityKey;

    /// <summary>AssemblyR1 row id (chunkId) of the assembly that declares this archetype. 0 = core engine assembly (implicit, never in the manifest).</summary>
    public ushort AssemblyId;

    /// <summary>
    /// Root page index of this archetype's per-archetype secondary-index segment (default 256-byte node stride); 0 = not persisted, rebuild from cluster data.
    /// </summary>
    /// <remarks>
    /// The archetype's index-segment root. Lived in the bootstrap dictionary under <c>clusterindex.{ArchetypeId}</c> until
    /// #661 — a key built from a value this very struct documents as not stable across processes (see <see cref="ArchetypeId"/>), outside CK-10's coverage,
    /// and consuming ~22 B of a fixed 8016 B bootstrap page for every archetype.
    /// </remarks>
    public int ClusterIndexSPI;

    /// <summary>Root page index of this archetype's String64 index segment (wider node stride, #658); 0 = absent or not persisted.</summary>
    /// <remarks>The archetype's String64 index-segment root. Allocated only when the archetype indexes a String64 field.</remarks>
    public int ClusterString64IndexSPI;

    /// <summary>Sentinel <see cref="ParentArchetypeId"/> value meaning "no parent" (a root archetype).</summary>
    public const ushort NoParent = 0xFFFF;
}

/// <summary>
/// Persisted identity of a .NET assembly that declares one or more components/archetypes stored in this database — the self-describing schema manifest.
/// One entity per assembly. Stores identity (simple name + version + public-key-token), never a filename/path: the Workbench resolves the assembly by simple
/// name at open time. The core engine assembly (Typhon.Engine) is intentionally excluded — it is always loaded — so it never gets a row.
/// </summary>
[Component(SchemaName, 1)]
[StructLayout(LayoutKind.Sequential)]
[PublicAPI]
public struct AssemblyR1
{
    /// <summary>Fully-qualified schema name of this record ("Typhon.Schema.Assembly").</summary>
    public const string SchemaName = "Typhon.Schema.Assembly";

    /// <summary>Assembly simple name (e.g. "AntHill.Core") — the resolution key.</summary>
    public String64 SimpleName;

    /// <summary>Assembly version, major component.</summary>
    public int VerMajor;

    /// <summary>Assembly version, minor component.</summary>
    public int VerMinor;

    /// <summary>Assembly version, build component.</summary>
    public int VerBuild;

    /// <summary>Assembly version, revision component.</summary>
    public int VerRevision;

    /// <summary>Public-key-token packed little-endian into a u64; 0 = unsigned assembly.</summary>
    public ulong PublicKeyToken;
}

/// <summary>
/// Describes the kind of schema change recorded in the audit trail.
/// </summary>
[PublicAPI]
public enum SchemaChangeKind
{
    /// <summary>Backward-compatible change with no breaking edits; existing data is read as-is, no migration ran.</summary>
    Compatible,

    /// <summary>Breaking change that required migrating existing entities to the new layout.</summary>
    Migration,

    /// <summary>Change originating from an engine/system-component upgrade.</summary>
    SystemUpgrade,

    /// <summary>
    /// A component or archetype was renamed. <see cref="SchemaHistoryR1.PreviousName"/> holds the former name and <see cref="SchemaHistoryR1.ComponentName"/>
    /// the current one; <see cref="SchemaHistoryR1.Target"/> says which kind of object moved.
    /// </summary>
    /// <remarks>
    /// Recorded at the single moment the rename is carried forward on disk — the only point at which the mapping still exists. The
    /// <c>[Component(PreviousName=…)]</c> / <c>[Archetype(PreviousName=…)]</c> attribute that supplies it is explicitly intended to be deleted once the row has
    /// been re-keyed, after which nothing in the source, the database or an old capture maps the two names to each other. See #615 and design D-4 / §5.6.
    /// </remarks>
    Rename,
}

/// <summary>
/// What kind of schema object a <see cref="SchemaHistoryR1"/> row refers to.
/// </summary>
/// <remarks>
/// A discriminator is required rather than optional: a component and an archetype may legitimately carry the same name, so
/// <see cref="SchemaHistoryR1.ComponentName"/> alone cannot identify what changed.
/// </remarks>
[PublicAPI]
public enum SchemaObjectKind
{
    /// <summary>The row describes a component schema.</summary>
    Component,

    /// <summary>The row describes an archetype.</summary>
    Archetype,
}

/// <summary>
/// Audit trail entry for schema changes. One entity is created for each component schema change (add/remove/widen fields, migration function execution, etc.).
/// </summary>
// Pack = 4 — see ArchetypeR1 above for why (#816, SCHEMA-05). 176 → 172, no offset moves.
// TYPHON013 suppressed, and this is the diagnostic's own documented escape hatch rather than a workaround. A catalog row is never passed to Spawn: it is
// written through the component table directly (_schemaHistoryTable, see RegisterSchemaComponents), so the 112-byte inline payload a ComponentValue carries does not apply. Splitting it would
// split one logical record for no reader's benefit, and both halves are already on disk.
#pragma warning disable TYPHON013
[Component(SchemaName, 1)]
[StructLayout(LayoutKind.Sequential, Pack = 4)]
[PublicAPI]
public struct SchemaHistoryR1
{
    /// <summary>Fully-qualified schema name of this record ("Typhon.Schema.History").</summary>
    public const string SchemaName = "Typhon.Schema.History";

    /// <summary>When the change was recorded, as <see cref="System.DateTime.UtcNow"/> ticks.</summary>
    public long Timestamp;

    /// <summary>Schema name of the component whose definition changed.
    /// For a <see cref="SchemaChangeKind.Rename"/> row this is the name <i>after</i> the rename.</summary>
    public String64 ComponentName;

    /// <summary>Component schema revision before the change.</summary>
    public int FromRevision;

    /// <summary>Component schema revision after the change.</summary>
    public int ToRevision;

    /// <summary>Number of fields added by the change.</summary>
    public int FieldsAdded;

    /// <summary>Number of fields removed by the change.</summary>
    public int FieldsRemoved;

    /// <summary>Number of fields whose type changed or widened.</summary>
    public int FieldsTypeChanged;

    /// <summary>Number of entities migrated to the new layout; 0 when no migration ran.</summary>
    public int EntitiesMigrated;

    /// <summary>Wall-clock duration of the migration in milliseconds; 0 when no migration ran.</summary>
    public int ElapsedMilliseconds;

    /// <summary>Classification of the change (see <see cref="SchemaChangeKind"/>).</summary>
    public SchemaChangeKind Kind;

    /// <summary>
    /// The name this object carried <i>before</i> the change. Populated only when <see cref="Kind"/> is <see cref="SchemaChangeKind.Rename"/>; empty for every
    /// other row. Together with <see cref="ComponentName"/> this is the old-name → new-name edge, and repeated renames leave a chain of rows that a reader
    /// walks forward to resolve a long-dead name to the current one.
    /// </summary>
    /// <remarks>
    /// The revision at which the rename happened is <see cref="FromRevision"/> → <see cref="ToRevision"/>, which also captures the case where the rename
    /// coincided with a field change.
    /// </remarks>
    public String64 PreviousName;

    /// <summary>Whether this row describes a component or an archetype. See <see cref="SchemaObjectKind"/> for why the discriminator is necessary.</summary>
    public SchemaObjectKind Target;
}
#pragma warning restore TYPHON013

/// <summary>
/// Configuration options for <see cref="DatabaseEngine"/>.
/// </summary>
[PublicAPI]
public class DatabaseEngineOptions
{
    /// <summary>
    /// Resource knobs for the engine subsystems: max concurrent transactions, WAL ring-buffer size, checkpoint cadence, and page-CRC policy.
    /// </summary>
    /// <remarks>
    /// Range-validated at DI resolution by the engine's options validator — no separate pre-flight call is required. Page-cache sizing lives on
    /// <see cref="PagedMMFOptions.DatabaseCacheSize"/>, not here.
    /// </remarks>
    public ResourceOptions Resources { get; set; } = new();

    /// <summary>
    /// Repair only (<c>typhon repair</c>, <c>DerivedStructureRegeneration</c>): open on the crash path even after a clean close, so the rebuild net
    /// regenerates every derived structure, and ignore the chunk summary. Before #1143 every reopen of a database with WAL segments on disk took the
    /// crash path, and repair-by-reopen relied on it; a clean open now rebuilds nothing (CS-06).
    /// </summary>
    internal bool ForceCrashRecoveryAtOpen { get; set; }

    /// <summary>
    /// Lock acquisition timeout configuration for all engine subsystems.
    /// </summary>
    public TimeoutOptions Timeouts { get; set; } = new();

    /// <summary>
    /// Deferred cleanup subsystem configuration for MVCC revision management.
    /// </summary>
    public DeferredCleanupOptions DeferredCleanup { get; set; } = new();

    /// <summary>
    /// WAL writer configuration. WAL + checkpoint are mandatory: this always resolves to a non-null configuration. To run without disk I/O (tests,
    /// benchmarks, throwaway sessions), register an in-memory <see cref="IWalFileIO"/> in DI rather than disabling the WAL.
    /// </summary>
    public WalWriterOptions Wal { get; set; } = new();

    /// <summary>
    /// Transient storage configuration (heap-backed pages for <see cref="StorageMode.Transient"/> components).
    /// </summary>
    public TransientOptions Transient { get; set; } = new();

    /// <summary>
    /// Background statistics rebuild configuration (MCV, Histogram).
    /// Null disables the background statistics worker (statistics can still be rebuilt manually).
    /// </summary>
    public StatisticsOptions Statistics { get; set; }

    /// <summary>
    /// Spatial broadphase tuning — where a cell switches between a linear scan and a per-cell R-Tree.
    /// </summary>
    public SpatialOptions Spatial { get; set; } = new();

    /// <summary>How an open rebuilds the secondary indexes it cannot trust or load: a sorted bulk build in a fixed memory budget (#1588).</summary>
    public IndexRebuildOptions IndexRebuild { get; set; } = new();

    /// <summary>
    /// The engine's own backups (#1416): store, schedule, retention, requests, archiving. Null: off — no schedule, no status file, and
    /// <see cref="DatabaseEngine.Backup"/> takes points only into a store the caller names.
    /// </summary>
    public BackupOptions Backup { get; set; }

    /// <summary>
    /// What an open does with an archetype whose persisted component set differs from this build's (#1394): migrate it (the default), or skip it and leave
    /// the file untouched (<see cref="ArchetypeSetMigrationPolicy.Refuse"/>, for inspectors).
    /// </summary>
    public ArchetypeSetMigrationPolicy ArchetypeSetMigration { get; set; } = ArchetypeSetMigrationPolicy.Apply;

    /// <summary>
    /// How the open reconciles the registered schema with the database's (#1485): <see cref="SchemaMatch.Migrate"/> (default), or
    /// <see cref="SchemaMatch.Exact"/>, which refuses any difference — what drills and restore settles open with.
    /// </summary>
    public SchemaMatch SchemaMatch { get; set; }
}

/// <summary>
/// The main database engine class providing transaction-based access to component data.
/// </summary>
/// <remarks>
/// <para>
/// DatabaseEngine registers itself under the <see cref="ResourceSubsystem.DataEngine"/> subsystem in the resource tree. ComponentTables are registered
/// as children of this engine.
/// </para>
/// </remarks>
[PublicAPI]
public partial class DatabaseEngine : ResourceNode, IMetricSource, IDebugPropertiesProvider
{
    private readonly DatabaseEngineOptions      _options;

    private readonly IResource                  _durabilityNode;
    private WalRecoveryResult                   _lastRecoveryResult;
    internal TransientOptions                   TransientOptions => _options.Transient;
    internal string                             WalDirectory => _options.Wal?.WalDirectory;
    internal WalRecoveryResult                  LastRecoveryResult => _lastRecoveryResult;

    // ReSharper disable once ConvertToAutoProperty MUST KEEP _logger for SourceGen to generate the log properly
    internal ILogger<DatabaseEngine> Logger => _logger;

    internal IMemoryAllocator                   MemoryAllocator { get; }

    /// <summary>
    /// Shared WAL staging buffer pool — exposed to the profiler's gauge emitter. Present for the engine's lifetime and cleared to null on disposal;
    /// do not keep references across engine lifecycle boundaries.
    /// </summary>
    internal StagingBufferPool StagingBufferPool { get; private set; }

    // Bootstrap dictionary keys (engine layer)
    // ReSharper disable InconsistentNaming
    internal const string BK_SystemSchemaRevision   = "SystemSchemaRevision";
    internal const string BK_SysComponentR1         = "sys.ComponentR1";
    internal const string BK_SysSchemaHistory       = "sys.SchemaHistory";
    internal const string BK_SysAssemblyR1          = "sys.AssemblyR1";
    internal const string BK_SpatialGridConfig      = "spatial.GridConfig";
    internal const string BK_SysRealmR1             = "sys.RealmR1";

    /// <summary>
    /// Values in the persisted <see cref="SpatialGridConfig"/> record: <c>WorldMin.xyz</c>, <c>WorldMax.xyz</c> and the cell size as doubles (two int slots
    /// each), the f32 hysteresis ratio, and one reserved slot.
    /// </summary>
    /// <remarks>
    /// Six before #872 step 8 gave the grid a Z axis, eight until #914 made the world frame f64. The eight-value shape is still READ — see
    /// <see cref="TryLoadSpatialGridConfig"/>, where widening f32 to f64 reconstructs the identical world — and is rewritten in this shape on first open.
    /// A record of any OTHER width is from another format and is rejected, never reinterpreted.
    /// </remarks>
    internal const int SpatialGridConfigIntCount = 16;

    /// <summary>The pre-#914 all-f32 record width, still accepted on read. See <see cref="SpatialGridConfigIntCount"/>.</summary>
    internal const int LegacyF32SpatialGridConfigIntCount = 8;
    internal const string BK_NextFreeTSN            = "NextFreeTSN";
    internal const string BK_UowRegistrySPI         = "UowRegistrySPI";
    internal const string BK_CollectionFieldR1      = "collection.FieldR1";
    internal const string BK_CollectionCount        = "collection.count";
    internal const string BK_UserSchemaVersion      = "UserSchemaVersion";
    internal const string BK_LastTickFenceLSN       = "LastTickFenceLSN";
    internal const string BK_CleanShutdown          = "CleanShutdown";
    internal const string BK_SeedRevision           = "SeedRevision";
    internal const string BK_DatabaseId             = "DatabaseId";
    internal const string BK_TimelineId             = "TimelineId";
    // ReSharper restore InconsistentNaming

    /// <summary>
    /// Layout revision of the engine's own (system) components — <see cref="ComponentR1"/>, <see cref="SchemaHistoryR1"/>, <see cref="ArchetypeR1"/>,
    /// <see cref="AssemblyR1"/>. Stored per database in <see cref="BK_SystemSchemaRevision"/> and checked on every open.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why this gate exists.</b> System components do not go through schema evolution: <see cref="LoadSystemSchemaR1"/> rebuilds their tables directly from
    /// the CLR types, bypassing the <c>SchemaDiff</c> / migration machinery that user components get on registration. Their chunk stride is also fixed when the
    /// table is created. So changing a system component's layout would reinterpret existing rows under a new stride <i>with no error at all</i> — a silent
    /// wrong answer. This constant makes that break loud instead.
    /// </para>
    /// <para>
    /// <b>Revision log.</b> 1 — original. 2 (2026-07-31, #615) — <see cref="SchemaHistoryR1"/> gained <see cref="SchemaHistoryR1.PreviousName"/> and
    /// <see cref="SchemaHistoryR1.Target"/> so renames are journalled while the evidence still exists (design D-4).
    /// </para>
    /// <para>Bumping this requires no migration code, but it does require every existing database to be recreated. Pre-alpha, that is the accepted trade.</para>
    /// </remarks>
    internal const int CurrentSystemSchemaRevision = 2;

    /// <summary>
    /// Durable identity of this database — minted once when the database is created and never rewritten, so it survives reopen, move, rename and restore. A
    /// bundle copied on disk keeps the same id: the value identifies a database *lineage*, not a file, which is exactly what pairing a profiling capture to
    /// its database needs (see claude/design/Apps/Workbench/10-database-and-profiles.md, D-2).
    /// </summary>
    /// <remarks>
    /// Persisted as <see cref="BK_DatabaseId"/> in the bootstrap dictionary, packed as four <c>int</c>s (a <see cref="Guid"/> is exactly 16 bytes). Databases
    /// created before this key existed adopt an id on their first open by a build that knows about it — see <see cref="EnsureDatabaseIdentity"/>.
    /// </remarks>
    public Guid DatabaseId { get; private set; }

    /// <summary>
    /// Identity of this database's WAL history: LSNs are unique within a timeline. Minted with <see cref="DatabaseId"/> at creation and kept across
    /// reopens and crashes; a database restored from a backup point starts a new one (<see cref="AdoptTimeline"/>), because its WAL reuses LSNs the
    /// original already wrote. Persisted as <see cref="BK_TimelineId"/>, in the same packed shape as <see cref="DatabaseId"/>. Read from the published
    /// <see cref="Timelines"/>: a fork changes it at runtime, and a 16-byte field read while it is written could tear.
    /// </summary>
    internal Guid TimelineId => Timelines.Current.TimelineId;

    /// <summary>
    /// The next transaction number this database will hand out — its position in a globally monotonic, restart-durable sequence.
    /// </summary>
    /// <remarks>
    /// Public because it is the right-hand side of the drift measure: a profiling capture records the transaction window it covered (#614), and comparing its
    /// upper bound against this says how far behind the database a capture has fallen — "this profile is 845,331 transactions behind" rather than a vague
    /// "this is old". Cheap: a field read, no lock.
    /// </remarks>
    public long CurrentTsn => TransactionChain.NextFreeId;

    /// <summary>Packs a <see cref="Guid"/> into the four-<c>int</c> bootstrap value shape. Round-trips exactly with <see cref="UnpackDatabaseId"/>.</summary>
    private static BootstrapDictionary.Value PackDatabaseId(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        var ints = MemoryMarshal.Cast<byte, int>(bytes);
        return BootstrapDictionary.Value.FromInt4(ints[0], ints[1], ints[2], ints[3]);
    }

    /// <summary>Reverses <see cref="PackDatabaseId"/>.</summary>
    private static Guid UnpackDatabaseId(BootstrapDictionary.Value value)
    {
        Span<byte> bytes = stackalloc byte[16];
        var ints = MemoryMarshal.Cast<byte, int>(bytes);
        ints[0] = value.GetInt(0);
        ints[1] = value.GetInt(1);
        ints[2] = value.GetInt(2);
        ints[3] = value.GetInt(3);
        return new Guid(bytes);
    }

    // Transaction counters for observability
    private long _transactionsCreated;
    private long _transactionsCommitted;
    private long _transactionsRolledBack;
    private long _transactionConflicts;

    // Commit duration tracking
    private long _commitLastUs;
    private long _commitSumUs;
    private long _commitCount;
    private long _commitMaxUs;

    private ComponentTable _componentsTable;
    private ComponentTable _schemaHistoryTable;
    private ComponentTable _assembliesTable;

    // The persisted realm catalog (Realms D-1): every NAMED realm's identity. Null until a realm other than 0 is first registered on this database.
    private ComponentTable _realmsTable;
    private Dictionary<ushort, (int ChunkId, RealmR1 Row)> _persistedRealms;

    // Realm generations, by id, published for readers that are not the tick.
    //
    // <b>A second copy of one number, and it exists because the first copy is a Dictionary.</b> _persistedRealms is written at run time — a registration
    // inserts, a retirement removes — under _realmLifecycleLock, and Dictionary.TryGetValue concurrent with an insert that resizes is undefined: a wrong
    // value, an IndexOutOfRangeException, or a spin. The generation is read from OUTSIDE the tick (an operator's stats call, an application's realm
    // directory: RealmRegistry.GenerationOf), which cannot take that lock without letting a stats read stall a fence. So the one field those readers want is
    // published on its own, in an array, with the ordering that makes a lock-free read correct.
    //
    // It is written only where a generation can change, which is a registration — every other catalog write preserves it — and cleared at retirement, which
    // happens at open before any concurrent reader exists.
    private int[] _realmGenerations;

    /// <summary>
    /// Realm <paramref name="id"/>'s generation, or 0 when it names no catalogued realm. Any thread.
    /// </summary>
    /// <remarks>
    /// Two acquire loads and a bounds check: the array reference, then the slot. Growing the array replaces the reference rather than mutating it, so a reader
    /// either sees the old array — which is complete for every id it covers — or the new one, never a half-copied one.
    /// </remarks>
    internal int RealmGenerationOf(ushort id)
    {
        var generations = Volatile.Read(ref _realmGenerations);
        return generations != null && id < generations.Length ? Volatile.Read(ref generations[id]) : 0;
    }

    /// <summary>Publishes realm <paramref name="id"/>'s generation for <see cref="RealmGenerationOf"/>. Callers hold the realm lifecycle lock.</summary>
    private void PublishRealmGeneration(ushort id, int generation)
    {
        var generations = _realmGenerations;
        if (generations == null || id >= generations.Length)
        {
            var grown = new int[Math.Max(id + 1, Math.Max(8, (generations?.Length ?? 0) * 2))];
            generations?.CopyTo(grown, 0);

            // The copy is filled before the reference is published, so a reader never sees a grown array missing the entries the old one had.
            Volatile.Write(ref _realmGenerations, grown);
            generations = grown;
        }

        Volatile.Write(ref generations[id], generation);
    }
    private ConcurrentDictionary<Type, ComponentTable> _componentTableByType;

    // ─── ArchetypeRegistry lifecycle tracking ───────────────────────────────────────────────────────────
    //
    // Every CLR archetype + component <see cref="Type"/> this engine causes to be inserted into the global <c>ArchetypeRegistry</c> is recorded here.
    // On <see cref="Dispose"/> these sets are passed to <c>ArchetypeRegistry.UnregisterEngineUse</c>, which decrements per-Type refcounts and removes the
    // registry entry when the count reaches zero. That release-on-zero is what lets the owning AssemblyLoadContext be GC'd between Workbench sessions — without
    // it, the registry pinned the first ALC's Types for the lifetime of the process and any later session loading the same DLL into a fresh collectible ALC
    // saw stale state.
    private AssemblyLoadContext _archetypeContext = AssemblyLoadContext.GetLoadContext(typeof(DatabaseEngine).Assembly);
    private ArchetypeMetadata[] _ownArchetypes;
    private readonly HashSet<Type> _registeredArchetypeTypes = [];
    private readonly HashSet<Type> _registeredComponentTypes = [];
    private readonly HashSet<Type> _useCountedComponentTypes = [];
    private bool _unregisteredFromRegistry;

    /// <summary>
    /// Guards <c>ArchetypeRegistry.RegisterEngineUse</c> against a repeat <see cref="InitializeArchetypes"/> call. The per-Type refcounts tolerate an extra
    /// increment (the release-on-zero simply happens later), but the registry's live-ENGINE count does not: paired with the one-shot
    /// <see cref="_unregisteredFromRegistry"/> on the way out, a double increment would never be undone and would leave the process permanently reporting a
    /// phantom second engine — flagging every subsequent capture as multi-engine and withholding its routing ids (#614 D-9).
    /// </summary>
    private bool _registeredWithRegistry;

    /// <summary>Component schema names that underwent migration during this engine session. Used to invalidate stale EntityMaps.</summary>
    private Dictionary<string, MigrationResult> _migratedComponents;

    /// <summary>
    /// The pre-migration state of one migrating archetype, as its persisted catalog records it (design 07 §5.3): the cluster segment as it stood BEFORE this
    /// open's schema migration, the geometry it was written at, and the EntityMap record size of the persisted Versioned slot count.
    /// </summary>
    /// <remarks>
    /// A migration changes component sizes, which changes <c>ClusterSize</c>, which moves every offset in the cluster — so the old bytes can only be read
    /// through the old layout. The layout is rebuilt from the catalog (<see cref="BuildPersistedLayout"/>), never from the runtime slot list, so it is exact
    /// whatever the open changes — index set included (§4.2). It is still validated, not trusted: <see cref="RebuildClusterFromChains"/> checks every occupied
    /// slot's entity id before the first claim (§6.4).
    /// </remarks>
    private sealed class PreMigrationCluster
    {
        /// <summary>The persisted cluster segment, loaded at <see cref="Layout"/>'s stride; null when the archetype persisted no cluster.</summary>
        public ChunkBasedSegment<PersistentStore> Segment;

        /// <summary>The geometry the persisted cluster was written at.</summary>
        public ArchetypeClusterInfo Layout;

        /// <summary>The persisted root page of <see cref="Segment"/>, for the refusal message.</summary>
        public int SegmentSpi;

        /// <summary>The EntityMap record size of the persisted Versioned slot count (<c>19 + 4·V</c>).</summary>
        public int RecordSize;

        /// <summary>
        /// For each runtime slot, the persisted slot it reads from; null is the identity map, the only one a field-only migration has (old names are the
        /// runtime names). A component-set migration supplies its name map (<see cref="ArchetypeSetDiff.NewToOld"/>), with
        /// <see cref="ArchetypeSetDiff.NoSlot"/> for an added slot.
        /// </summary>
        public byte[] NewToOld;

        /// <summary>The persisted slot runtime slot <paramref name="slot"/> reads from, or <see cref="ArchetypeSetDiff.NoSlot"/> when it has none.</summary>
        public int OldSlotOf(int slot) => NewToOld == null ? slot : NewToOld[slot];
    }

    /// <summary>
    /// Per migrating archetype, its pre-migration cluster (<see cref="PreMigrationCluster"/>). Captured before the fresh cluster is allocated and consumed by
    /// <see cref="RebuildClusterFromChains"/>, which is the only thing that can still reach <c>SingleVersion</c> data — it has no revision chain, so the
    /// cluster slot is its only copy (#671) — and whose old (chunk, slot) order is the placement order of every migration (SCHEMA-12).
    /// </summary>
    private Dictionary<ushort, PreMigrationCluster> _preMigrationClusters;

    /// <summary>One entity's pre-migration EntityMap record, as far as a migration reads it: its enabled bits and the cluster position it records.</summary>
    /// <param name="EnabledBits">The record's enabled bits, in PERSISTED slot numbering.</param>
    /// <param name="ClusterChunkId">The pre-migration cluster the record places the entity in.</param>
    /// <param name="SlotIndex">The slot of that cluster.</param>
    /// <param name="Live">False when the record carries a death stamp.</param>
    private readonly record struct PreMigrationRecord(ushort EnabledBits, int ClusterChunkId, byte SlotIndex, bool Live);

    /// <summary>
    /// A migrating archetype's pre-migration EntityMap records, indexed by the position each records — <c>chunk · N + slot</c> of the pre-migration cluster
    /// geometry — rather than hashed by key: the re-placement reads every record AT the old (chunk, slot) it walks, so the lookup is one array index and the
    /// snapshot one flat array of 8 bytes per slot, allocated once (a dictionary grown by doubling cost ~100 B per entity at 1M entities, measured). A slot
    /// packs a LIVE record: its 48-bit entity key above its 16 enabled bits; 0 is an empty slot.
    /// </summary>
    /// <remarks>
    /// A dead record (a death stamp the cleanup had not removed yet), a record whose position is out of the geometry or collides with a record already
    /// there (a corrupt map), and every record when there is no cluster geometry, goes to a key-indexed overflow instead. A lookup by key (a chain-only
    /// entity, which has no slot in the old cluster; a walked entity whose record names another slot or is dead) builds that index over the whole snapshot
    /// on first use — rare by construction, and never on the common path.
    /// </remarks>
    private sealed class PreMigrationRecords
    {
        private readonly ulong[] _slots;
        private readonly int _clusterSize;
        private Dictionary<long, PreMigrationRecord> _byKey;
        private bool _byKeyComplete;

        /// <summary>The live records (no death stamp), wherever they are stored.</summary>
        public int LiveCount { get; private set; }

        /// <param name="chunkCapacity">The pre-migration cluster segment's chunk capacity; 0 when there is no cluster geometry.</param>
        /// <param name="clusterSize">Its cluster size.</param>
        public PreMigrationRecords(int chunkCapacity, int clusterSize)
        {
            _clusterSize = clusterSize;
            _slots = chunkCapacity > 0 && clusterSize > 0 ? new ulong[(long)chunkCapacity * clusterSize] : null;
            _byKeyComplete = _slots == null;
        }

        private static ulong Pack(long key, ushort enabledBits) => ((ulong)key << 16) | enabledBits;

        public void Add(long key, ushort enabledBits, int chunk, int slot, bool live)
        {
            LiveCount += live ? 1 : 0;
            if (live && _slots != null && key > 0 && key < 1L << 48 && chunk >= 0 && (uint)slot < (uint)_clusterSize)
            {
                var index = (long)chunk * _clusterSize + slot;
                if (index < _slots.Length && _slots[index] == 0)
                {
                    _slots[index] = Pack(key, enabledBits);
                    return;
                }
            }

            (_byKey ??= [])[key] = new PreMigrationRecord(enabledBits, chunk, (byte)slot, live);
        }

        /// <summary>The record at (<paramref name="chunk"/>, <paramref name="slot"/>) when it is <paramref name="key"/>'s; false otherwise.</summary>
        public bool TryGetAt(int chunk, int slot, long key, out PreMigrationRecord record)
        {
            if (_slots != null && chunk >= 0 && (uint)slot < (uint)_clusterSize)
            {
                var index = (long)chunk * _clusterSize + slot;
                if (index < _slots.Length && _slots[index] != 0 && (long)(_slots[index] >> 16) == key)
                {
                    record = new PreMigrationRecord((ushort)_slots[index], chunk, (byte)slot, true);
                    return true;
                }
            }

            record = default;
            return false;
        }

        /// <summary><paramref name="key"/>'s record wherever it is stored. Builds the key index over the whole snapshot on first use.</summary>
        public bool TryGetByKey(long key, out PreMigrationRecord record)
        {
            if (!_byKeyComplete)
            {
                _byKey ??= [];
                for (long i = 0; i < _slots.Length; i++)
                {
                    var s = _slots[i];
                    if (s != 0)
                    {
                        _byKey[(long)(s >> 16)] = new PreMigrationRecord((ushort)s, (int)(i / _clusterSize), (byte)(i % _clusterSize), true);
                    }
                }

                _byKeyComplete = true;
            }

            record = default;
            return _byKey != null && _byKey.TryGetValue(key, out record);
        }

        /// <summary>The record of <paramref name="key"/>, walked at (<paramref name="chunk"/>, <paramref name="slot"/>): the slot's own when it names the
        /// entity, otherwise wherever the record is.</summary>
        public bool TryGet(int chunk, int slot, long key, out PreMigrationRecord record)
            => TryGetAt(chunk, slot, key, out record) || TryGetByKey(key, out record);
    }

    /// <summary>
    /// Per archetype, every entity's record in the EntityMap as it stood before this open's schema migration (<see cref="PreMigrationRecords"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The migration replaces the EntityMap with a fresh one, and the record is the only authority for enabled state — a chain head proves a Versioned
    /// component is present, never that it is enabled (#846, STAGE-02). The old map is read at the record size of the persisted Versioned slot count
    /// (<see cref="PreMigrationCluster.RecordSize"/>), which the catalog records whatever the open changes. Consumed by
    /// <see cref="RebuildClusterFromChains"/>, dropped with the old segments.
    /// </para>
    /// <para>
    /// The recorded cluster position is the strongest check of the reconstructed geometry there is (design 07 §6.4): on a clean open the map and the cluster
    /// are the same checkpoint's image, so every occupied slot the walk reads must be the slot its entity's record names.
    /// </para>
    /// </remarks>
    private Dictionary<ushort, PreMigrationRecords> _preMigrationRecords;

    /// <summary>
    /// Per realm-keyed spatial archetype a migration re-placed, the realm hint of each new cluster, indexed by cluster chunk id (SCHEMA-12, design 07 §6.3).
    /// </summary>
    /// <remarks>
    /// Kept past the migration's own spatial rebuild so the crash open's recovery rebuild takes the same hints (D12,
    /// <see cref="RebuildSpatialLayerAfterRecovery"/>). Keyed by CATALOG id. Cleared at the end of <see cref="InitializeArchetypes"/>.
    /// </remarks>
    private Dictionary<ushort, ClusterHomeHint[]> _migrationRealmHints;

    /// <summary>
    /// Test seam (AC-13): per archetype the last open's migration re-placed (catalog id), each new cluster chunk id and the old cluster chunk ids its
    /// entities came from, in placement order. A cluster of chain-only entities (§6.2) lists <c>-1</c>. Null when no archetype migrated, and always null
    /// unless <see cref="RecordRebuildPlacementForTest"/> is set.
    /// </summary>
    internal Dictionary<ushort, Dictionary<int, List<int>>> LastOpenRebuildPlacementMap;

    /// <summary>
    /// Entities the last open's migration found only through a Versioned chain head, with no slot in the pre-migration cluster (design 07 §6.2). Placed after
    /// every old cluster, never dropped. Zero on every clean open; a non-zero count there is corruption and is logged.
    /// </summary>
    internal int LastOpenMigrationOrphanChainEntities;

    /// <summary>
    /// Test hook (§6.4, R11): adjusts the component sizes <see cref="BuildPersistedLayout"/> read from the catalog, by archetype name, so a test can stage a
    /// reconstruction that does not match what the cluster was written at. Null in production.
    /// </summary>
    internal Action<string, int[]> AdjustPersistedLayoutSizesForTest;

    /// <summary>
    /// Test hook (R11): a migrating archetype's pre-migration EntityMap reads as unloadable, as a segment whose page directory cannot be resolved does, so a
    /// test can stage the refusal <see cref="CapturePreMigrationEnabledBits"/> raises where no torn page is possible. False in production.
    /// </summary>
    internal bool FailPreMigrationEntityMapLoadForTest;

    /// <summary>
    /// Test hook (AC-13): <see cref="RebuildClusterFromChains"/> records <see cref="LastOpenRebuildPlacementMap"/>. Off in production, where nothing reads
    /// it: the map holds an entry per new cluster for the engine's lifetime.
    /// </summary>
    internal bool RecordRebuildPlacementForTest;

    /// <summary>
    /// Every segment this open decided to ABANDON because a schema migration invalidated it, as <c>(root page index, the stride it was written at)</c>. Freed
    /// by <see cref="ReleaseAbandonedMigrationSegments"/> once the migration rebuild has finished reading them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A migration changes component sizes, which changes the cluster geometry, which invalidates the cluster AND the EntityMap laid out over it; a component
    /// that gains an index invalidates the index segment's tree directory. Each of those is replaced by a freshly allocated segment and the old one used to be
    /// left behind — occupancy bits still set, no segment claiming them, so the NEXT open reported them as
    /// <see cref="StorageIntegrityIssueKind.PopcountOrphan"/> and the pages never came back. Measured at 52 leaked pages for a one-field migration of two
    /// archetypes (review M9).
    /// </para>
    /// <para>
    /// Orthogonal to <see cref="_preMigrationClusters"/> on purpose. That dictionary answers "which old cluster still holds bytes I need to copy"; this list
    /// answers "which pages must go back". A cluster is in both; an EntityMap only in this one.
    /// </para>
    /// </remarks>
    private List<(int RootPageIndex, int Stride)> _abandonedMigrationSegments;

    /// <summary>
    /// Components that gained a secondary index this session, so the archetypes holding them must repopulate their per-archetype trees from existing data.
    /// </summary>
    /// <remarks>
    /// Replaces <c>ComponentTable.PopulateNewIndexes</c>, which backfilled the shared per-ComponentTable tree that no longer exists (#629). The per-archetype
    /// equivalent is a full <see cref="SortedIndexRebuild.Run"/> scan: adding an index is rare, the scan is the same one crash recovery
    /// already runs, and it cannot disagree with the write path the way a second bespoke backfill could.
    /// </remarks>
    private HashSet<string> _componentsWithNewIndexes;
    private ConcurrentDictionary<ushort, ComponentTable> _componentTableByWalTypeId;
    private long _lastTickFenceLSN;
    internal long LastTickFenceLSN => _lastTickFenceLSN;

    // ─── Clean-shutdown HEAD marker (open-time fast path) ─────────────────────────────────────────────────────────
    // Versioned HEAD values live in-place in the persisted cluster slot (07-versioned-overlay.md §Write-Path step 4),
    // so on a graceful close the on-disk slots are already current and RebuildVersionedHeadFromChain — ~49% of a large
    // DB's open cost — is pure waste. A graceful Dispose sets a clean-shutdown FLAG (BK_CleanShutdown = 1) via
    // MarkCleanShutdown (a separate fsync strictly after the data flush). On open we trust the persisted HEADs iff that
    // flag was set and no component migrated this session, then clear the flag before any mutation so a crash this
    // session forces a rebuild on the next open. The flag is deliberately NOT keyed on CheckpointLSN: a bulk-generated DB
    // closes cleanly with CheckpointLSN == 0 (its data went straight to the .bin, nothing checkpointed through the WAL),
    // and its HEADs are still current — gating trust on a non-zero LSN wrongly forced a full rebuild for exactly those
    // DBs. CheckpointLSN is kept only for the diagnostic log line. See rules/durability.md (CS-01..CS-03).
    private bool _cleanShutdownAtOpen;
    private long _checkpointLsnAtOpen;

    /// <summary>
    /// The world tick this session's tick 0 is (#1495): one past the last tick an earlier session completed, as the database persisted it — 0 for a database
    /// no session ever ticked. A persistent world stamps deadlines in world ticks (<see cref="TickContext.WorldTick"/>), which keep counting across a reopen,
    /// where <see cref="TickContext.TickNumber"/> starts again at 0 every session.
    /// </summary>
    /// <remarks>
    /// <b>Exact after a clean close; after a crash, the clock of the last durable write.</b> Every WAL commit and fence record carries the world clock of
    /// its append (TICK-01), and recovery resumes the clock at the highest it replays — so every deadline a crash kept is judged against the clock it was
    /// stamped by, never late and never early. What a crash loses is only ticks that wrote nothing durable, and nothing was stamped in those. The checkpoint
    /// persists the highest clock any append had written before its barrier flush (records the WAL may then recycle), and never less than this base — a
    /// crash-open's recovered clock lives in the WAL its own seal checkpoint recycles — the clean close the exact clock; both only raise the persisted value.
    /// A restore replays its WAL the same way: the clock of the last write it restores.
    /// </remarks>
    public long WorldTickBase
    {
        get => Volatile.Read(ref _worldTickBase);
        private set => Volatile.Write(ref _worldTickBase, value);
    }

    // Read by the checkpoint thread (the floor of what it persists), written by the open.
    private long _worldTickBase;

    /// <summary>The session's world clock: one past the last world tick completed. Read by every WAL append (TICK-01).</summary>
    internal WorldClock WorldClock { get; } = new(0);

    /// <summary>One past the last tick completed this session, as a world tick (<see cref="WorldTickBase"/> before the first).</summary>
    public long NextWorldTick => WorldClock.Next;

    /// <summary>
    /// Records that world tick <paramref name="worldTick"/> completed (#1495): the runtime calls it at every tick end, and <see cref="WriteTickFence(long, ChangeSet)"/> for a
    /// host that drives the fence itself. Never lowers the clock.
    /// </summary>
    internal void NoteTickCompleted(long worldTick) => WorldClock.Raise(worldTick + 1);
    private bool _headsTrusted;

    /// <summary>Diagnostic + test oracle: the number of archetypes whose Versioned HEADs were rebuilt during the last
    /// <see cref="InitializeArchetypes"/>. 0 on a trusted (clean) reopen; &gt;0 after a crash or on a legacy database.</summary>
    internal int LastOpenVersionedHeadRebuildCount;

    /// <summary>
    /// Diagnostic + test oracle: the (entity, Versioned slot) pairs the last open's HEAD rebuild could NOT resolve, summed across archetypes. Expected 0.
    /// </summary>
    /// <remarks>
    /// Non-zero means a reopened database is serving at least one Versioned component from a cluster slot the rebuild never filled — zero on a fresh reopen —
    /// with nothing else to say so: <c>IsValid</c> passes and <see cref="LastOpenVersionedHeadRebuildCount"/> is non-zero, so every other signal reads healthy.
    /// That is #688. This does not repair those pairs; it makes them countable, and a warning is logged when the count is non-zero.
    /// </remarks>
    internal VersionedHeadRebuildSkips LastOpenVersionedHeadRebuildSkips;

    /// <summary>Diagnostic + test oracle: the number of archetypes whose per-archetype B+Tree indexes were rebuilt from a cluster scan during the last
    /// <see cref="InitializeArchetypes"/> instead of being loaded from the persisted chunk-0 directory. 0 when every index segment reloaded. Lets a test
    /// assert it is exercising the LOAD path (<c>FindInDirectory</c>) and not the create-and-rebuild path, which resolves keys differently (#657).</summary>
    internal int LastOpenClusterIndexRebuildCount;

    /// <summary>Diagnostic + test oracle: what the last open's sorted index rebuilds did, summed over archetypes (#1588); null when none ran.</summary>
    internal IndexRebuildStats LastOpenIndexRebuild;

    /// <summary>True when the previous session did not close cleanly and left WAL segment files: a crash left a recovery window. WAL files alone are not
    /// enough — they survive a clean close, and treating them as a crash ran the whole recovery pipeline on every open (#1143). Captured ONCE in the
    /// constructor, before any ComponentTable loads. Gates the crash-path secondary-index clear+rebuild (RB-01): the load ctors read it to clear+recreate
    /// indexes fresh (torn-safe),
    /// and <see cref="RunWalV2Recovery"/> reads the SAME flag to fire the Phase-5 rebuild — so clear and rebuild always agree (clearing without rebuilding would
    /// leave indexes empty). Distinct from <see cref="_headsTrusted"/>, which can be false on a clean migration reopen with no WAL window (indexes load normally).</summary>
    internal bool CrashRecoveryAtOpen { get; private set; }

    /// <summary>Gates the checkpoint-time <c>PersistArchetypeState</c> hook (#395 / CK-10). False while segments are still being opened or rebuilt;
    /// set true on the crash path just before the recovery seal, so the seal records the SPIs of the base it consolidates (#715), and at the end of
    /// <c>InitializeArchetypes</c> otherwise, so every steady-state checkpoint records them.</summary>
    private volatile bool _archetypeSpiPersistArmed;

    /// <summary>Test seam (NEW-CK-1): invoked by every <see cref="Transaction"/> commit right after its WAL append and before any publish, so a
    /// fixture can hold a commit in that window while a checkpoint runs. Null in production: one null check per commit.</summary>
    internal Action CommitAfterAppendProbe { get; set; }

    /// <summary>Test hook: a first supply found its (entity, component) claimed by another commit and is about to wait for it (QENABLE-01).</summary>
    internal Action FirstSupplyWaitProbe { get; set; }

    /// <summary>Test hook: a commit is about to release the first-supply claims it holds; the roots must be published by then (QENABLE-01).</summary>
    internal Action FirstSupplyReleaseProbe { get; set; }

    /// <summary>Test hook: a commit took the first-supply claim of (entity key, component type) — in the order it takes them all.</summary>
    internal Action<long, int> FirstSupplyClaimedProbe { get; set; }

    /// <summary>
    /// Test hook: a losing first supply added its revision to the winner's chain and is about to move its bytes there; a throw fails its commit.
    /// </summary>
    internal Action FirstSupplyJoinProbe { get; set; }

    /// <summary>Test seam (VIS-03): invoked by every writing <see cref="Transaction"/> commit once its commit card is reserved, before its PREPARE takes
    /// any lock, so a fixture can hold a reserving committer there. Null in production: one null check per commit.</summary>
    internal Action CommitAfterReserveProbe { get; set; }

    /// <summary>Test seam: runs at the end of PREPARE — every spawn placed (VIS-08) — just before the commit's append. A throw here is an abort before it.</summary>
    internal Action CommitBeforeAppendProbe { get; set; }

    /// <summary>Test seam: runs in PREPARE right after a spawn's slot is claimed, before its data is copied (VIS-08). Null in production.</summary>
    internal Action SpawnClaimedProbe { get; set; }

    /// <summary>
    /// Test seam: runs in PUBLISH once a spawn's record is stamped and its slot published, before its B+Tree entries and element-id tails are written
    /// (VIS-08). Null in production.
    /// </summary>
    internal Action<EntityId> SpawnBeforeIndexesProbe { get; set; }

    /// <summary>
    /// Test seam: runs in PUBLISH once every revision of the commit is published, before its destroys remove their entities' B+Tree entries (VIS-09).
    /// Null in production.
    /// </summary>
    internal Action DestroysBeforeIndexRemovalProbe { get; set; }

    /// <summary>
    /// Test seam: runs when a destroy's index removal is about to take the lock of a chain it did not tombstone (VIS-09), before it waits. Null in production.
    /// </summary>
    internal Action DestroyChainLockProbe { get; set; }

    /// <summary>
    /// Test seam: runs in a destroy's index removal once no spawn holds the slot's index lock, before it takes its chain and slot locks (VIS-09). Null in
    /// production.
    /// </summary>
    internal Action DestroyAfterSpawnWaitProbe { get; set; }

    /// <summary>Test seam: keep the crash open's identity → commit stamp map in <see cref="LastWalV2RecoveryResult"/> (dropped otherwise: one entry per
    /// committed transaction of the window, for the engine's lifetime). Set before <see cref="InitializeArchetypes"/>.</summary>
    internal bool RetainRecoveryCommitStampsForTest { get; set; }

    /// <summary>Test seam (CK-13): invoked by every <see cref="Transaction"/> commit just before it publishes its Commit-discipline staged writes,
    /// its last page effect, so a fixture can show the checkpoint still stays below the commit's records there. Null in production.</summary>
    internal Action CommitBeforeStagedPublishProbe { get; set; }

    /// <summary>Test-only: when set, <see cref="Dispose"/> skips <c>MarkCleanShutdown</c>, reproducing an unclean shutdown
    /// (a real crash also never writes the marker). Unit tests cannot abort the process — same convention as the
    /// <c>BulkLoadRecoveryTests</c> incomplete-bulk path.</summary>
    internal bool SimulateUncleanShutdownForTest;

    private bool _simulateHardCrash;

    /// <summary>
    /// Test-only "power cut": tears the engine down WITHOUT any final persistence — no shutdown checkpoint cycle, no <c>PersistArchetypeState</c>, no
    /// <c>PersistEngineState</c>, no clean-shutdown marker. The managed page cache (dirty, uncheckpointed pages) is discarded by <see cref="PagedMMF.Dispose"/>
    /// exactly as volatile RAM is lost on power loss, so only data already on stable media survives: prior checkpoints and fsynced WAL records (Immediate commits).
    /// The next open of the same directory must therefore recover committed data via WAL replay. This is the in-process equivalent of killing the process at a
    /// moment of true data loss (which <c>TerminateProcess</c> cannot reproduce — the OS flushes its caches). See <c>claude/design/Durability/crash-recovery-testing.md</c> §1.
    /// </summary>
    internal void SimulateHardCrash()
    {
        if (IsDisposed)
        {
            return;
        }

        _simulateHardCrash = true;
        CheckpointManager?.PrepareCrashStop();
        Dispose();
    }

    /// <summary>
    /// Tick-scoped state shared across the four fence phases. Reset by <c>TyphonRuntime.RunParallelFence</c>
    /// at fence entry; populated progressively by each phase's <c>Prepare</c>.
    /// </summary>
    internal FenceContext FenceContext { get; } = new();

    /// <summary>
    /// Lock-free atomic-max update of <see cref="_lastTickFenceLSN"/>. Used by the parallel fence path (<c>TyphonRuntime.OnTickEndInternal</c>) to publish the
    /// highest LSN observed across all fence chunks once they all complete. Equivalent in effect to the legacy serial path's <c>Interlocked.Exchange</c>, but
    /// tolerates the possibility that a future change layers concurrent publishers — atomic-max is the right primitive here.
    /// </summary>
    internal void UpdateLastTickFenceLSNAtomic(long candidate)
    {
        while (true)
        {
            var current = _lastTickFenceLSN;
            if (candidate <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _lastTickFenceLSN, candidate, current) == current)
            {
                return;
            }
        }
    }
    internal Dictionary<string, (int ChunkId, ComponentR1 Comp)> _persistedComponents;
    /// <summary>Persisted archetype rows, keyed by archetype <see cref="ArchetypeR1.Name"/>. Reopen re-match is by durable name via
    /// <see cref="TryGetPersistedArchetype"/> — <see cref="ArchetypeMetadata.Name"/> first, then <see cref="ArchetypeMetadata.PreviousName"/> for the #514 D4
    /// rename hatch — see claude/design/Ecs/SourceGeneratedRegistry/04-solution-design.md §7.1.</summary>
    internal Dictionary<string, (int ChunkId, ArchetypeR1 Arch)> _persistedArchetypes;

    /// <summary>Persisted schema-assembly manifest, keyed by AssemblyId (= AssemblyR1 row chunkId). Loaded eagerly on open so it is readable schemaless.</summary>
    internal Dictionary<ushort, (int ChunkId, AssemblyR1 Asm)> _persistedAssemblies;

    /// <summary>Dedup index: assembly simple name → AssemblyId. Seeded from <see cref="_persistedAssemblies"/> on open; appended as new assemblies are persisted.</summary>
    private Dictionary<string, ushort> _assemblyIdByName;

    /// <summary>Per-engine archetype runtime state, indexed by per-process catalog id (<see cref="ArchetypeMetadata.ArchetypeId"/>). Separates per-engine
    /// mutable data from shared schema metadata. Reached from an <see cref="EntityId"/> via <see cref="GetMetaByRouting"/> then the meta's catalog id.</summary>
    internal ArchetypeEngineState[] _archetypeStates;

    /// <summary>Per-catalog-id membership registries, allocated once per engine so they survive a repeat <c>InitializeArchetypes</c> (#790).</summary>
    private ArchetypeMembershipRegistry[] _membershipByCatalog;

    private ViewBufferReclaimer _viewBufferReclaimer;

    /// <summary>
    /// Defers the free of a disposed view's pinned delta buffer until no commit can still be publishing into it (#864).
    /// </summary>
    /// <remarks>
    /// Interlocked, not <c>??=</c>. Views are constructed and disposed from user threads, so a plain read-test-write races: two threads each
    /// allocate a reclaimer and one store wins, leaving the loser's retired blocks on a list nothing will ever drain — a permanent leak — and
    /// leaving a test that reads this property looking at a different instance from the one the view captured.
    /// </remarks>
    internal ViewBufferReclaimer ViewBufferReclaimer
    {
        get
        {
            var existing = Volatile.Read(ref _viewBufferReclaimer);
            if (existing != null)
            {
                return existing;
            }
            var created = new ViewBufferReclaimer(EpochManager);
            return Interlocked.CompareExchange(ref _viewBufferReclaimer, created, null) ?? created;
        }
    }

    // ── Per-DB archetype routing (claude/design/Ecs/SourceGeneratedRegistry/04-solution-design.md §2/§6) ───────────
    // The EntityId carries a per-DB routing id (low 16 bits), NOT the per-process catalog id. These two per-engine tables translate between the two id spaces:
    //   _metaByRouting[routingId]        → ArchetypeMetadata   (resolve an EntityId to its archetype)
    //   _routingByCatalog[catalogId]     → routingId           (compose an EntityId for a known archetype)
    // Both are fixed-size (RoutingTableSize) so a concurrent registration in another engine can never overflow them — this removes Face A's IndexOutOfRange
    // sizing coupling (the definitive race closure lands with the Phase 3 registration lock + own-archetype scoping).

    /// <summary>Fixed size for the per-DB routing tables. Matches the per-process catalog cap (12-bit legacy id space); routing ids stay dense below it.</summary>
    private const int RoutingTableSize = 4096;

    /// <summary>Sentinel for "no routing id assigned to this catalog id in this DB".</summary>
    internal const ushort NoRoutingId = 0xFFFF;

    /// <summary>routingId → archetype metadata (per-DB). Populated in <see cref="InitializeArchetypes"/>.</summary>
    internal ArchetypeMetadata[] _metaByRouting;

    /// <summary>routingId → per-engine state (same objects as <see cref="_archetypeStates"/>, routing-indexed). Keeps the hot EntityId→state path single-hop.</summary>
    internal ArchetypeEngineState[] _stateByRouting;

    /// <summary>catalog id (<see cref="ArchetypeMetadata.ArchetypeId"/>) → per-DB routing id; <see cref="NoRoutingId"/> when this DB has no such archetype.</summary>
    internal ushort[] _routingByCatalog;

    /// <summary>Monotonic per-DB routing-id high-water mark; resumes above the max persisted routing id on reopen.</summary>
    private ushort _nextRoutingId;

    /// <summary>Resolve an <see cref="EntityId"/>'s routing id to its archetype metadata. O(1). Returns null for an unknown routing id.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ArchetypeMetadata GetMetaByRouting(ushort routingId) => routingId < (uint)_metaByRouting.Length ? _metaByRouting[routingId] : null;

    /// <summary>The per-DB routing id for a known archetype (for composing an <see cref="EntityId"/>). O(1).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ushort RoutingIdOf(ArchetypeMetadata meta) => _routingByCatalog[meta.ArchetypeId];

    /// <summary>The per-DB routing id for a catalog archetype id — for tooling (Workbench) that holds catalog ids from the schema and needs the routing id
    /// that routing-based APIs (e.g. <see cref="Transaction.EnumerateArchetypeEntities"/>) expect. Returns <see cref="NoRoutingId"/> if unmapped.</summary>
    internal ushort RoutingIdForCatalog(ushort catalogId) => catalogId < (uint)_routingByCatalog.Length ? _routingByCatalog[catalogId] : NoRoutingId;

    /// <summary>
    /// What <see cref="EntityId.ArchetypeId"/> carries for <typeparamref name="TArch"/> in THIS database, so an application can tell which archetype an
    /// entity id names. <see cref="NoRoutingId"/> when this database has no such archetype.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="EntityId.ArchetypeId"/> is public and, until this method existed, there was nothing to compare it against: the catalog-to-routing map is
    /// internal, so an application holding an id of unknown provenance — one a client named, one read out of a spatial query over a union, one stored in a
    /// component — could not discover which archetype it belonged to without opening it and guessing from a component read.
    /// </para>
    /// <para>
    /// <b>Routing ids are per database and assigned in registration order</b> (resumed above the persisted high-water mark on reopen), so the value is stable
    /// for the life of a database and must not be persisted by an application as if it were the schema's own id — that is
    /// <see cref="ArchetypeMetadata.ArchetypeId"/>, the catalog id.
    /// </para>
    /// </remarks>
    /// <typeparam name="TArch">The archetype.</typeparam>
    public ushort ArchetypeIdOf<TArch>() where TArch : Archetype<TArch> => RoutingIdForCatalog(Archetype<TArch>.CatalogId);
    private Dictionary<string, FieldR1[]> _persistedFieldsByComponent;
    private ConcurrentDictionary<int, ChunkBasedSegment<PersistentStore>> _componentCollectionSegmentByStride;
    private readonly object _componentCollectionSegmentCreation = new();   // one creation at a time: each saves the bootstrap's map (#1283)
    private ConcurrentDictionary<Type, VariableSizedBufferSegmentBase<PersistentStore>> _componentCollectionVSBSByType;
    private MigrationRegistry _migrationRegistry;

    // ══════════════════════════════════════════════════════════════════════════════
    // Spatial grid (issue #229 — Phase 1+2). One global grid shared by every spatial archetype.
    // Configured once via ConfigureSpatialGrid before InitializeArchetypes.
    // ══════════════════════════════════════════════════════════════════════════════
    // The engine's realms (Realms SP-1). Null until InitializeArchetypes builds it; with a single-world configuration it holds realm 0 only.
    private RealmTable _realms;
    private SpatialGridConfig? _pendingGridConfig;
    private int _maxRealms = 1;
    private bool _maxRealmsConfigured;
    private RealmRegistry _realmRegistry;

    /// <summary>
    /// CPU-to-span ratio of the previous fence's migration phases (Migrate + IndexMassUpdate + EntityMapUpdate). <c>1</c> until the parallel runtime
    /// publishes a value, which is also the truth for the serial fence. See <see cref="LastFenceMigrationParallelism"/>.
    /// </summary>
    private double _lastFenceMigrationParallelism = 1d;

    /// <summary>Published by <c>TyphonRuntime</c> after each parallel fence, unclamped. See <see cref="LastFenceMigrationParallelism"/>.</summary>
    /// <remarks>
    /// <b>Stored as measured, including below 1.</b> The clamp that used to live here made the one reading worth having unrepresentable — a phase whose span
    /// exceeded its own summed CPU is dispatch overhead swallowing the work, and it reported as a flat <c>1.00x</c> indistinguishable from a healthy serial
    /// tick. The consumer that needs a floor applies its own: <c>ArchetypeClusterState.ObserveMigrationCost</c> divides the repair budget's cost sample by
    /// <c>max(parallelism, 1)</c>, so guarding here as well only cost the telemetry surface its information.
    /// </remarks>
    internal void SetLastFenceMigrationParallelism(double parallelism) => _lastFenceMigrationParallelism = parallelism;

    /// <summary>
    /// How many workers' worth of CPU one unit of span bought in the previous tick's migration phases — summed CPU over elapsed span across Migrate,
    /// IndexMassUpdate and EntityMapUpdate.
    /// </summary>
    /// <remarks>
    /// <para><b>This is the number that makes the summed-CPU members readable, and it is why they must never be presented without it.</b>
    /// <see cref="SpatialMigrationTelemetry.MigrationTotalMs"/> and its siblings are CPU-milliseconds summed across workers: W workers each busy for one
    /// millisecond report W. Raising the worker count therefore RAISES them on unchanged work, and read alone that looks like contention. It is contention
    /// only where the summed CPU rises FASTER than this ratio does; where the two rise together, the work was merely spread and the wall cost did not move.
    /// Dividing a summed-CPU figure by this yields the elapsed cost — the thing a frame budget is actually spent in.</para>
    /// <para><b>Divide only a numerator this ratio's denominator covers.</b> It spans three phases, so the matching numerator is
    /// <see cref="SpatialMigrationTelemetry.MigrationTotalMs"/> — the whole migration. <see cref="SpatialMigrationTelemetry.MigrationExecuteMs"/> brackets
    /// the migrant loop alone, roughly half a migration since the index and EntityMap applies moved into their own phases, and dividing it by this ratio
    /// produces the elapsed time of nothing at all.</para>
    /// <para><b>A LEVEL, and the one member that is deliberately STALE rather than reset.</b> A tick whose migration phases did no work leaves the previous
    /// value standing rather than reporting zero, because a zero here would read as "infinitely parallel" wherever it is used as a divisor. That is the one
    /// documented exception to the surface's zero-means-zero discipline, and it means this member alone can describe a tick other than the last one.</para>
    /// <para><b>Below 1 is a real reading, not a fault.</b> It means the phases' elapsed span exceeded the CPU they spent — dispatch and barrier overhead
    /// larger than the work, which is what a parallel fence looks like on a population too small to be worth splitting.</para>
    /// <para><c>1</c> exactly on a host driving <see cref="WriteTickFence(long, ChangeSet)"/> itself: one thread, so summed CPU IS elapsed.</para>
    /// </remarks>
    [PublicAPI]
    public double LastFenceMigrationParallelism => _lastFenceMigrationParallelism;

    /// <summary>Stopwatch ticks of the previous fence's span, pushed by <c>TyphonRuntime</c>. Zero until it publishes one.</summary>
    private long _lastFenceSpanTicks;

    /// <summary>Published by <c>TyphonRuntime</c> after each parallel fence, from <c>LastFenceWallTicks</c>. See <see cref="LastFenceSpanMs"/>.</summary>
    internal void SetLastFenceSpanTicks(long spanTicks) => _lastFenceSpanTicks = spanTicks > 0 ? spanTicks : 0;

    /// <summary>Stopwatch ticks of the previous fence's whole host stall, pushed by <c>TyphonRuntime</c>. Zero until it publishes one.</summary>
    private long _lastFenceStallTicks;

    /// <summary>Published by <c>TyphonRuntime</c> around the whole fence call, serial prep included. See <see cref="LastFenceStallMs"/>.</summary>
    internal void SetLastFenceStallTicks(long stallTicks) => _lastFenceStallTicks = stallTicks > 0 ? stallTicks : 0;

    /// <summary>
    /// Sets the spatial grid configuration for this engine. Must be called before <see cref="InitializeArchetypes"/>. Only required when at least one
    /// cluster-eligible archetype has a spatial component — non-spatial engines never need this call.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown if called after <see cref="InitializeArchetypes"/>.</exception>
    [PublicAPI]
    public void ConfigureSpatialGrid(SpatialGridConfig config)
    {
        if (_realms != null)
        {
            throw new InvalidOperationException("ConfigureSpatialGrid must be called before InitializeArchetypes. The spatial grid has already been constructed.");
        }
        if (_pendingGridConfig.HasValue)
        {
            throw new InvalidOperationException("ConfigureSpatialGrid was already called. Configuration cannot be changed after the first call.");
        }
        if (_realmRegistry != null && _realmRegistry.Pending.ContainsKey(RealmId.Default.Value))
        {
            throw new InvalidOperationException("Realm 0 was already registered through Realms.Register; ConfigureSpatialGrid would configure it twice.");
        }
        _pendingGridConfig = config;
    }

    /// <summary>
    /// Sizes the engine's realm table: realm ids are <c>[0, maxRealms)</c>. Must be called before <see cref="InitializeArchetypes"/> and before any
    /// <see cref="RealmRegistry.Register"/> of a realm other than 0. Without it the engine hosts one realm — the single-world form.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxRealms"/> is not in <c>[1, 65 535]</c> (0xFFFF is <see
    /// cref="RealmId.None"/>).</exception>
    [PublicAPI]
    public void ConfigureRealms(int maxRealms)
    {
        if (_realms != null)
        {
            throw new InvalidOperationException("ConfigureRealms must be called before InitializeArchetypes. The realm table has already been built.");
        }
        if (_maxRealmsConfigured)
        {
            throw new InvalidOperationException("ConfigureRealms was already called.");
        }
        if (maxRealms < 1 || maxRealms > RealmId.MaxCount)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRealms), maxRealms,
                $"The realm count must be between 1 and {RealmId.MaxCount} ({RealmId.NoneValue} is reserved for RealmId.None). No value is clamped.");
        }

        _maxRealms = maxRealms;
        _maxRealmsConfigured = true;
    }

    /// <summary>The engine's realms: <see cref="RealmRegistry.Register"/> before <see cref="InitializeArchetypes"/>, and what is registered.</summary>
    [PublicAPI]
    public RealmRegistry Realms => _realmRegistry ??= new RealmRegistry(this);

    /// <summary>
    /// Merges the application's realm registrations with the persisted catalog (Realms D-1), at <see cref="InitializeArchetypes"/>. Returns the
    /// registrations to build the realm table from; <paramref name="toPersist"/> receives the named realms the catalog does not hold yet.
    /// </summary>
    /// <remarks>
    /// <para><b>A catalog realm the application did not register is registered from the catalog</b>, simulated always: a generic opener (Workbench,
    /// <c>typhon check</c>) or an application that does not name every realm still rebuilds every realm's spatial layer — the data is in it.</para>
    /// <para><b>A registration whose identity differs from the catalog's is refused</b>: bounds, cell size or hysteresis decide which cell every entity
    /// of the realm is filed in, so accepting it would silently misfile the realm (the C13 failure, per realm).</para>
    /// <para><b>The realm count is the application's, never clamped</b> (RLM-02): below the catalog's highest id it is refused. An application that
    /// never called <see cref="ConfigureRealms"/> is a generic opener, and gets exactly what the file needs — the count is the file's, not a guess.</para>
    /// </remarks>
    private Dictionary<ushort, RealmConfig> MergeRealmCatalog(IReadOnlyDictionary<ushort, RealmConfig> registered, out List<ushort> toPersist)
    {
        toPersist = null;
        var merged = registered != null ? new Dictionary<ushort, RealmConfig>(registered) : null;
        if (_persistedRealms is { Count: > 0 })
        {
            var needed = 0;
            foreach (var id in _persistedRealms.Keys)
            {
                needed = Math.Max(needed, id + 1);
            }

            if (needed > _maxRealms)
            {
                if (_maxRealmsConfigured)
                {
                    throw new InvalidOperationException(
                        $"ConfigureRealms({_maxRealms}) is below what this database holds: its realm catalog names realm {needed - 1}. Configure at least "
                        + $"{needed} realms. The count is never clamped.");
                }

                _maxRealms = needed;
            }

            merged ??= [];
            foreach (var (id, (_, row)) in _persistedRealms)
            {
                var persisted = GridConfigOf(in row);
                if (merged.TryGetValue(id, out var app))
                {
                    if (!SameRealmIdentity(in persisted, app.Grid))
                    {
                        throw new InvalidOperationException(
                            $"Realm {id} is registered with a grid that differs from the one this database was written with (bounds "
                            + $"{app.Grid.WorldMin}..{app.Grid.WorldMax}, cell {app.Grid.CellSize}, hysteresis {app.Grid.MigrationHysteresisRatio}; "
                            + $"the catalog holds {persisted.WorldMin}..{persisted.WorldMax}, cell {persisted.CellSize}, "
                            + $"hysteresis {persisted.MigrationHysteresisRatio}). "
                            + "A realm's identity decides which cell every entity of it is filed in, so it cannot change under existing data.");
                    }
                }
                else
                {
                    merged[id] = RealmConfig.SimulatedAlways(persisted);
                }
            }
        }

        if (registered != null)
        {
            foreach (var id in registered.Keys)
            {
                if (id != RealmId.Default.Value && (_persistedRealms == null || !_persistedRealms.ContainsKey(id)))
                {
                    (toPersist ??= []).Add(id);
                }
            }
        }

        return merged;
    }

    /// <summary>
    /// Writes the catalog entries of newly registered named realms, synchronously: the spatial rebuild at the next open runs before the WAL is
    /// replayed, so a realm known only to the WAL would be unknown exactly when its clusters are filed (02-runtime-lifecycle §3, "ordering trap").
    /// Creates the catalog table on first use.
    /// </summary>
    private void PersistRealmCatalogEntries(List<ushort> ids)
    {
        var rows = new List<(ushort, SpatialGridConfig)>(ids.Count);
        foreach (var id in ids)
        {
            rows.Add((id, _realms.Get(id).GridConfig));
        }

        PersistRealmCatalogRows(rows);
    }

    /// <summary>The body of <see cref="PersistRealmCatalogEntries"/>, from identities directly — a run-time registration persists before it publishes.</summary>
    private void PersistRealmCatalogRows(List<(ushort Id, SpatialGridConfig Grid)> rowsToWrite)
    {
        // #1485: an exact open adds no realm the database does not hold.
        if (ExactSchema && rowsToWrite.Count > 0)
        {
            throw new SchemaMismatchException("The realms", [$"{rowsToWrite.Count} realm(s) this open registers are not in the database"]);
        }

        var cs = MMF.CreateChangeSet();
        if (_realmsTable == null)
        {
            RegisterComponentFromAccessor<RealmR1>(cs);
            _realmsTable = GetComponentTable<RealmR1>();
            MMF.Bootstrap.Set(BK_SysRealmR1, BootstrapDictionary.Value.FromInt2(
                _realmsTable.ComponentSegment.RootPageIndex,
                _realmsTable.CompRevTableSegment.RootPageIndex));
        }

        _persistedRealms ??= [];
        foreach (var (id, gridConfig) in rowsToWrite)
        {
            var row = RowOf(id, in gridConfig);
            int chunkId;
            if (_retiredRealmRows != null && _retiredRealmRows.Remove(id, out var retired))
            {
                // A retired id registered again (Realms D5): its row, next incarnation.
                row.Generation = retired.Row.Generation + 1;
                chunkId = retired.ChunkId;
                SystemCrud.Update(_realmsTable, chunkId, ref row, EpochManager, cs);
            }
            else
            {
                chunkId = SystemCrud.Create(_realmsTable, ref row, EpochManager, cs);
            }

            _persistedRealms[id] = (chunkId, row);
            PublishRealmGeneration(id, row.Generation);
        }

        // The pages first, the bootstrap key last: SaveBootstrap fsyncs the meta slot at once, so saving it first would leave, across a crash, a key that
        // points at a table never written. The meta flip is the commit point.
        cs.SaveChanges();
        MMF.SaveBootstrap();
    }

    /// <summary>The catalog row of realm <paramref name="id"/>: its identity fields.</summary>
    private static RealmR1 RowOf(ushort id, in SpatialGridConfig grid) => new()
    {
        Id = id,
        Generation = 0,
        WorldMinX = grid.WorldMin.X,
        WorldMinY = grid.WorldMin.Y,
        WorldMinZ = grid.WorldMin.Z,
        WorldMaxX = grid.WorldMax.X,
        WorldMaxY = grid.WorldMax.Y,
        WorldMaxZ = grid.WorldMax.Z,
        CellSize = grid.CellSize,
        MigrationHysteresisRatio = grid.MigrationHysteresisRatio,
    };

    /// <summary>The grid a catalog row describes: its identity, every tuning knob at its default (they move no entity).</summary>
    private static SpatialGridConfig GridConfigOf(in RealmR1 row) =>
        new(new Vector3D(row.WorldMinX, row.WorldMinY, row.WorldMinZ), new Vector3D(row.WorldMaxX, row.WorldMaxY, row.WorldMaxZ), row.CellSize,
            row.MigrationHysteresisRatio);

    /// <summary>True when two grids file every position in the same cell: same bounds, cell size and hysteresis band.</summary>
    private static bool SameRealmIdentity(in SpatialGridConfig a, in SpatialGridConfig b) =>
        a.WorldMin == b.WorldMin && a.WorldMax == b.WorldMax && a.CellSize == b.CellSize && a.MigrationHysteresisRatio == b.MigrationHysteresisRatio;

    /// <summary>Test hook: the catalog's persisted rows (null when the database has none).</summary>
    internal IReadOnlyDictionary<ushort, (int ChunkId, RealmR1 Row)> PersistedRealmCatalog => _persistedRealms;

    /// <summary>
    /// Test hook: rewrites catalog entry <paramref name="id"/> to claim id <paramref name="newId"/> instead — the shape of a catalog that lost an
    /// entry, which a reopen must refuse rather than open with that realm's clusters unfiled (RLM-01).
    /// </summary>
    internal void RenumberRealmCatalogEntryForTest(ushort id, ushort newId)
    {
        var (chunkId, row) = _persistedRealms[id];
        row.Id = newId;
        var cs = MMF.CreateChangeSet();
        SystemCrud.Update(_realmsTable, chunkId, ref row, EpochManager, cs);
        cs.SaveChanges();
    }

    /// <summary>True when one of the archetype's components carries a <c>[RealmKey]</c> field.</summary>
    private static bool ArchetypeHasRealmKey(ComponentTable[] slotToTable)
    {
        foreach (var table in slotToTable)
        {
            if (table?.Definition.RealmKeyField != null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The grid of realm <paramref name="realm"/> for an entity of archetype <paramref name="archetypeId"/> entering it. Throws when the realm is not
    /// registered or cannot hold the archetype — at the call, in application code (decision D-2: validated paths throw, the fence never does).
    /// </summary>
    internal SpatialGrid RealmGridForEntry(ushort realm, int archetypeId, string archetypeName)
    {
        var r = _realms?.TryGet(realm);
        if (r == null)
        {
            throw new InvalidOperationException(
                $"Realm {realm} is not registered: an entity of '{archetypeName}' cannot be placed in it. Register the realm (Realms.Register) first.");
        }

        if (r.Closing)
        {
            throw new InvalidOperationException($"Realm {realm} is closing (unregistered): an entity of '{archetypeName}' cannot be placed in it.");
        }

        if (!r.IsCompatible(archetypeId))
        {
            throw new InvalidOperationException($"Realm {realm} cannot hold '{archetypeName}': {r.IncompatibilityOf(archetypeId)}");
        }

        return r.Grid;
    }

    /// <summary>
    /// The same three conditions as <see cref="RealmGridForEntry"/>, answered rather than thrown (#1099). For the deferred command path, which runs
    /// inside a parallel chunk where a throw becomes a system failure and can cancel the rest of the tick.
    /// </summary>
    /// <remarks>
    /// Deliberately a sibling of the throwing method and not a refactor of it: the three messages are that method's entire value, and a shared
    /// classifier returning a reason code so both could build them would be more moving parts than the condition deserves. The pair is short enough to
    /// read side by side, which is the property that keeps them from drifting. D-2 — validated paths throw, the fence never does — is why both exist.
    /// </remarks>
    internal bool CanEnterRealm(ushort realm, int archetypeId)
    {
        var r = _realms?.TryGet(realm);
        return r != null && !r.Closing && r.IsCompatible(archetypeId);
    }

    /// <summary>
    /// Whether a deferred spawn of <paramref name="meta"/> carrying <paramref name="values"/> can be queued, and the routing id it would carry (#1099).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The write-side half of decision D-2. <c>Transaction.Spawn</c> throws at the call for an unregistered archetype or an impossible realm, which is
    /// right there and wrong here: <c>ctx.Commands.Spawn</c> is called from a parallel chunk. So the same two questions are asked at the same moment — at
    /// the call that caused the problem, not at the drain — and answered with a refusal plus an exact counter instead of an exception.
    /// </para>
    /// <para>
    /// Both checks are resolvable without a transaction, which is what makes this possible at all: registration is <c>_archetypeStates[id].EntityMap</c>,
    /// and the realm key is readable straight out of the supplied <see cref="ComponentValue"/> span.
    /// </para>
    /// </remarks>
    internal bool CanSpawnDeferred(ArchetypeMetadata meta, scoped ReadOnlySpan<ComponentValue> values, out ushort routingId,
        out EntityCommandRefusal refusal)
    {
        routingId = 0;
        refusal = EntityCommandRefusal.ArchetypeNotRegistered;
        if (meta == null || (uint)meta.ArchetypeId >= (uint)_archetypeStates.Length)
        {
            return false;
        }

        var state = _archetypeStates[meta.ArchetypeId];
        if (state?.EntityMap == null)
        {
            return false;
        }

        if (state.ClusterState is { SpatialSlot.HasRealmKey: true } keyed && !CanEnterRealm(DeferredSpawnRealm(meta, keyed, values), meta.ArchetypeId))
        {
            refusal = EntityCommandRefusal.RealmRefused;
            return false;
        }

        // Every value must name a component this archetype HAS. Checked here because the apply cannot refuse: it is past the point where a caller could be
        // told, so an unknown component id there is a throw on the tick driver that loses the whole tick's spawns. One wrong Comp<T>.Set is an ordinary
        // mistake and belongs in the rejected count, not in a dead tick.
        for (var v = 0; v < values.Length; v++)
        {
            if (!meta.TryGetSlot(values[v].ComponentTypeId, out _))
            {
                refusal = EntityCommandRefusal.BadArguments;
                return false;
            }
        }

        routingId = RoutingIdOf(meta);
        return true;
    }

    /// <summary>
    /// The realm a deferred spawn's values name, or 0 when they name none — the read half of <see cref="CanSpawnDeferred"/>, mirroring
    /// <c>Transaction.ValidateSpawnRealm</c> without its throws.
    /// </summary>
    /// <remarks>
    /// A realm-key value too short to hold the key reads as realm 0 rather than refusing. The throwing path treats that as an application error, and it
    /// is — but here the realm check that follows is what decides, and a malformed value that names an impossible realm is refused by it with the right
    /// counter. Refusing twice for one problem would make the two counters disagree about one command.
    /// </remarks>
    private static ushort DeferredSpawnRealm(ArchetypeMetadata meta, ArchetypeClusterState clusterState, ReadOnlySpan<ComponentValue> values)
    {
        ref readonly var ss = ref clusterState.SpatialSlot;
        for (var v = 0; v < values.Length; v++)
        {
            if (!meta.TryGetSlot(values[v].ComponentTypeId, out var slot) || slot != ss.RealmKeySlot)
            {
                continue;
            }

            // A span over the value, not a pointer: the values can be backed by a managed array. The payload starts 12 bytes into a ComponentValue.
            var payload = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref Unsafe.As<ComponentValue, byte>(ref Unsafe.AsRef(in values[v])), 12),
                values[v].DataSize);
            return payload.Length < ss.RealmKeyOffset + sizeof(ushort) ? (ushort)0 : MemoryMarshal.Read<ushort>(payload.Slice(ss.RealmKeyOffset));
        }

        return 0;
    }

    /// <summary>
    /// The grid a spatial query in realm <paramref name="realm"/> walks. Throws when the realm is not registered: a query naming a realm that does not
    /// exist is an application error, never an empty answer. An archetype with no cluster in a registered realm answers empty.
    /// </summary>
    /// <summary>
    /// Refuses a realm that is not registered, for a per-realm cluster walk: naming a realm that does not exist is an application error, never an empty
    /// answer. With no realm table (no spatial grid, no realm), realm 0 alone exists.
    /// </summary>
    internal void CheckRealmRegistered(RealmId realm)
    {
        var known = _realms == null ? realm == RealmId.Default : !realm.IsNone && _realms.TryGet(realm.Value) != null;
        if (!known)
        {
            throw new InvalidOperationException($"Realm {realm.Value} is not registered: a per-realm walk must name a registered realm.");
        }
    }

    internal SpatialGrid RealmGridForQuery(RealmId realm)
    {
        var r = realm.IsNone ? null : _realms?.TryGet(realm.Value);
        if (r == null)
        {
            throw new InvalidOperationException(
                $"Realm {realm.Value} is not registered: a spatial query must name a registered realm (realm 0 unless ConfigureSpatialGrid or "
                + "Realms.Register created it).");
        }

        return r.Grid;
    }

    /// <summary>The realm count <see cref="ConfigureRealms"/> set (1 when it was never called).</summary>
    internal int ConfiguredMaxRealms => _maxRealms;

    /// <summary>True while <see cref="ConfigureSpatialGrid"/>'s realm-0 configuration waits for <see cref="InitializeArchetypes"/>.</summary>
    internal bool HasPendingRealm0Grid => _pendingGridConfig.HasValue;

    /// <summary>
    /// Realm 0's grid, named as such: the engine sites that are single-realm today say so here, and each is on the Realms plan's list of what the
    /// multi-realm steps replace (SP-5 fence and open paths, RT-3 dispatch, F1 replication).
    /// </summary>
    internal SpatialGrid Realm0Grid => _realms?.Default?.Grid;

    /// <summary>
    /// The primary realm's grid (<see cref="RealmTable.Primary"/>) — the one whose configuration carries archetype-level spatial knobs (budgets, cost
    /// model, repair). Not a substitute for a cluster's own realm: per-cluster work resolves <c>SpatialOfCluster</c>.
    /// </summary>
    internal SpatialGrid PrimaryGrid => _realms?.Primary?.Grid;

    /// <summary>The engine's realm table, or <c>null</c> before <see cref="InitializeArchetypes"/> or when no realm was configured.</summary>
    internal RealmTable RealmTable => _realms;

    /// <summary>
    /// Mark a single entity slot as dirty in the cluster dirty bitmap. Call from game systems that use the direct
    /// cluster iteration path (<see cref="ClusterRef{TArch}.GetSpan{T}"/>) and need migration detection or WAL
    /// tracking. The <paramref name="chunkId"/> comes from <see cref="ClusterRef{TArch}.ChunkId"/>.
    /// Thread-safe (uses <see cref="System.Threading.Interlocked.Or(ref int, int)"/> internally via <c>SetDirty</c>).
    /// </summary>
    [PublicAPI]
    public void MarkClusterSlotDirty(int archetypeId, int chunkId, int slotIndex)
    {
        if (archetypeId >= 0 && archetypeId < _archetypeStates.Length)
        {
            var state = _archetypeStates[archetypeId]?.ClusterState;
            if (state != null)
            {
                state.SetDirty(chunkId, slotIndex);
                // The page too, not only the entity: the span wrote it in place through a clean mapping (PS-10), as ClusterRef.MarkDirty records it.
                state.NoteClusterPageModified(chunkId);
            }
        }
    }

    /// <summary>
    /// Declare that <typeparamref name="TArch"/> uses <c>ClusterRef.WriteSpatial</c> as the exclusive writer of its spatial component. Skips the fence-time
    /// legacy scan for this archetype — both <c>DetectClusterMigrations</c>'s dirtyBits sweep and <c>RecomputeDirtyClusterAabbs</c>'s <c>ActiveClusterIds</c>
    /// iteration are replaced with sparse iteration over <see cref="ArchetypeClusterState.ClusterProcessBitmap"/>.
    /// <para>
    /// Only set when every spatial-field write on this archetype goes through <c>WriteSpatial</c>, an <c>EntityRefMut.Set</c> (or <c>Enable</c> with a
    /// value) of the spatial component, or <c>Teleport</c>: a <c>Set</c> does the barrier's bookkeeping itself, and <c>Teleport</c> flags its slot. A
    /// mutation via a raw <c>GetSpan</c> is invisible to the engine's spatial maintenance after this is enabled. The <c>TYPHON009</c> analyzer flags
    /// non-WriteSpatial mutation sites. <c>WriteSpatial</c> stays the writer for a system moving many entities: it resolves the cluster's cell frame once
    /// per cluster, where a <c>Set</c> resolves it per write.
    /// </para>
    /// </summary>
    [PublicAPI]
    public void SetSpatialBarrierOnly<TArch>(bool value = true) where TArch : Archetype<TArch>
    {
        var meta = Archetype<TArch>.Metadata;
        if (meta == null)
        {
            throw new InvalidOperationException($"Archetype {typeof(TArch).Name} not registered. Call after InitializeArchetypes.");
        }

        var state = _archetypeStates[meta.ArchetypeId]?.ClusterState ?? throw NotAClusterArchetype(typeof(TArch), meta.ArchetypeId);
        if (!state.SpatialSlot.HasSpatialIndex)
        {
            throw new InvalidOperationException($"Archetype {typeof(TArch).Name} has no spatial-indexed component.");
        }

        state.SpatialBarrierOnly = value;
    }

    /// <summary>Why <see cref="InitializeArchetypes"/> skipped an archetype.</summary>
    private enum ArchetypeSkipReason : byte
    {
        /// <summary>One of its slots resolves to no registered component (#1071). <see cref="SkippedArchetype.Slot"/> names it.</summary>
        UnresolvedSlot,

        /// <summary>
        /// Another archetype of the load context shares its durable name at a higher revision (D3, SCHEMA-10). <see cref="SkippedArchetype.SupersededBy"/>
        /// is the winner's catalog id.
        /// </summary>
        Superseded,

        /// <summary>
        /// Its persisted component set or revision differs from this build's, and the engine runs under <see cref="ArchetypeSetMigrationPolicy.Refuse"/>
        /// (D4): the archetype is left as stored, listed in <see cref="RefusedArchetypeSetChanges"/>.
        /// </summary>
        ArchetypeSetChange,

        /// <summary>
        /// This build's declaration of it is refused (R1, R3-R6) and the engine runs under <see cref="ArchetypeSetMigrationPolicy.Refuse"/> (D4): the
        /// archetype is left as stored, listed in <see cref="RefusedArchetypeSetChanges"/> with the refusal; the rest of the database opens.
        /// </summary>
        SchemaRefused,
    }

    /// <summary>One skipped archetype: the reason and the detail its message needs. The text is built only when one is read.</summary>
    private readonly record struct SkippedArchetype(ArchetypeSkipReason Reason, int Slot, ushort SupersededBy);

    /// <summary>
    /// Every archetype <see cref="InitializeArchetypes"/> skipped, and why, by archetype (catalog) id (#1071). Null until one is.
    /// </summary>
    private Dictionary<ushort, SkippedArchetype> _skippedArchetypes;

    /// <summary>
    /// Why <see cref="InitializeArchetypes"/> gave archetype <paramref name="archetypeId"/> no storage, as a clause ("its component X is not registered…"),
    /// or null when it did not skip it.
    /// </summary>
    internal string SkippedArchetypeReason(ushort archetypeId)
    {
        if (_skippedArchetypes == null || !_skippedArchetypes.TryGetValue(archetypeId, out var skipped))
        {
            return null;
        }

        var meta = ArchetypeRegistry.GetMetadata(archetypeId);
        if (skipped.Reason == ArchetypeSkipReason.Superseded)
        {
            var winner = ArchetypeRegistry.GetMetadata(skipped.SupersededBy);
            return $"it is superseded by '{winner?.ArchetypeType?.Name}' (revision {winner?.Revision}), which shares its name '{meta?.Name}'";
        }

        if (skipped.Reason == ArchetypeSkipReason.SchemaRefused)
        {
            string refusal = null;
            foreach (var r in _refusedArchetypeSetChanges ?? [])
            {
                if (r.ArchetypeName == meta?.Name && r.Kind == ArchetypeSetChangeKind.Refused)
                {
                    refusal = r.Changes;
                }
            }

            return $"this build's declaration of it is refused, and this engine skips such an archetype "
                   + $"(DatabaseEngineOptions.ArchetypeSetMigration = {nameof(ArchetypeSetMigrationPolicy.Refuse)}): {refusal}";
        }

        if (skipped.Reason == ArchetypeSkipReason.ArchetypeSetChange)
        {
            return $"its stored component set or revision differs from this build's, and this engine does not migrate archetype sets "
                   + $"(DatabaseEngineOptions.ArchetypeSetMigration = {nameof(ArchetypeSetMigrationPolicy.Refuse)})";
        }

        var component = meta?._slotToComponentType?[skipped.Slot];
        return component == null
            ? $"its slot {skipped.Slot} has no component type"
            : $"its component {component.Name} is not registered with this engine (RegisterComponentFromAccessor<{component.Name}>())";
    }

    /// <summary>
    /// The complete refusal for any use of an archetype skipped because a higher revision of its durable name superseded it (D3, design 07 §8), or null when
    /// <paramref name="archetypeId"/> was not superseded.
    /// </summary>
    internal string SupersededArchetypeMessage(ushort archetypeId)
    {
        if (_skippedArchetypes == null || !_skippedArchetypes.TryGetValue(archetypeId, out var skipped) || skipped.Reason != ArchetypeSkipReason.Superseded)
        {
            return null;
        }

        var loser = ArchetypeRegistry.GetMetadata(archetypeId);
        var winner = ArchetypeRegistry.GetMetadata(skipped.SupersededBy);
        return $"Archetype '{loser?.ArchetypeType?.Name}' is not open in this engine: it is superseded by '{winner?.ArchetypeType?.Name}' (revision "
               + $"{winner?.Revision}), which shares its name '{loser?.Name}'.";
    }

    /// <summary>
    /// The refusal for a call that needs <paramref name="archetype"/>'s cluster state and finds none: the reason it was skipped at initialisation when it
    /// was, which is nearly always a component never registered — "not a cluster archetype" described a state no archetype has entered since #666.
    /// </summary>
    private InvalidOperationException NotAClusterArchetype(Type archetype, ushort archetypeId)
    {
        var superseded = SupersededArchetypeMessage(archetypeId);
        if (superseded != null)
        {
            return new InvalidOperationException(superseded);
        }

        var reason = SkippedArchetypeReason(archetypeId);
        return new InvalidOperationException(reason != null
            ? $"Archetype {archetype.Name} has no storage in this engine: InitializeArchetypes skipped it because {reason}."
            : $"Archetype {archetype.Name} is not a cluster archetype.");
    }

    /// <summary>
    /// Enables cluster dormancy for <typeparamref name="TArch"/>: a cluster with no entity written for <paramref name="thresholdTicks"/> consecutive
    /// ticks is put to sleep, and a sleeping cluster is skipped by system dispatch and by the replication projection pass.
    /// </summary>
    /// <typeparam name="TArch">The cluster archetype.</typeparam>
    /// <param name="thresholdTicks">Consecutive clean ticks before sleeping. <c>0</c> disables dormancy, which is the default.</param>
    /// <param name="heartbeatTicks">When &gt; 0, a sleeping cluster is woken on a staggered schedule every this many ticks. <c>0</c> for none.</param>
    /// <exception cref="InvalidOperationException">The archetype is not registered, or is not a cluster archetype.</exception>
    /// <remarks>
    /// <para>
    /// The mechanism itself is older than this entry point (issue #233) and had no public way to turn it on, which is the likeliest reason nothing used
    /// it. What it buys is the same thing Unreal's net dormancy buys: work proportional to what MOVES rather than to what EXISTS, on every consumer that
    /// honours it.
    /// </para>
    /// <para>
    /// <b>Cost when unused: nothing measurable.</b> Every consumer gates on <c>SleepingClusterCount &gt; 0</c>, which stays zero while the threshold is
    /// zero, so the check folds to one predictable-not-taken branch.
    /// </para>
    /// </remarks>
    [PublicAPI]
    public void SetClusterDormancy<TArch>(int thresholdTicks, int heartbeatTicks = 0) where TArch : Archetype<TArch>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(thresholdTicks);
        ArgumentOutOfRangeException.ThrowIfNegative(heartbeatTicks);

        var meta = Archetype<TArch>.Metadata;
        if (meta == null)
        {
            throw new InvalidOperationException($"Archetype {typeof(TArch).Name} not registered. Call after InitializeArchetypes.");
        }

        var state = _archetypeStates[meta.ArchetypeId]?.ClusterState ?? throw NotAClusterArchetype(typeof(TArch), meta.ArchetypeId);

        // The same check SetSpatialBarrierOnly makes, and for a sharper reason here: the dormancy arrays are allocated only inside InitializeSpatial's
        // spatial branch, so on a non-spatial archetype this would set a threshold that nothing can ever act on and report success.
        if (!state.SpatialSlot.HasSpatialIndex)
        {
            throw new InvalidOperationException(
                $"Archetype {typeof(TArch).Name} has no spatial-indexed component, so it has no dormancy state to configure.");
        }

        state.SleepThresholdTicks = thresholdTicks;
        state.HeartbeatIntervalTicks = heartbeatTicks;
    }

    /// <summary>Raised during schema migration to report progress to subscribers.</summary>
    [PublicAPI]
    public event EventHandler<MigrationProgressEventArgs> OnMigrationProgress;

    internal void RaiseMigrationProgress(MigrationProgressEventArgs args) => OnMigrationProgress?.Invoke(this, args);

    /// <summary>Exposes persisted component metadata for operational tooling (Inspect, tsh commands).</summary>
    internal IReadOnlyDictionary<string, (int ChunkId, ComponentR1 Comp)> PersistedComponents => _persistedComponents;

    /// <summary>Exposes persisted field definitions per component for operational tooling.</summary>
    internal IReadOnlyDictionary<string, FieldR1[]> PersistedFieldsByComponent => _persistedFieldsByComponent;

    /// <summary>Exposes the migration registry for dry-run validation.</summary>
    internal MigrationRegistry MigrationRegistry => _migrationRegistry;

    /// <summary>Registry of the component and archetype schema definitions registered on this engine instance.</summary>
    public DatabaseDefinitions DBD { get; }

    /// <summary>
    /// Test hook: invoked by <c>InitializeArchetypes</c> right after an archetype's cluster layout is computed and published to its process-wide
    /// <see cref="ArchetypeMetadata"/>. Lets a test stand in for another engine publishing a different layout at that moment. Per engine; null in
    /// production.
    /// </summary>
    internal Action<ArchetypeMetadata> AfterClusterLayoutPublishedForTest;

    /// <summary>
    /// Test hook, SCHEMA-11's mutant: <see cref="ClassifyArchetypeSchema"/> matches slots by count alone, as the pre-#1394 check did, so a same-count
    /// reorder or swap reads as identical. Per engine; false in production.
    /// </summary>
    internal bool SkipArchetypeSlotNameMatchForTest;

    /// <summary>
    /// Test hook, SCHEMA-13's mutant: <see cref="GuardUnopenedHoldersOfMigratedComponents"/> lets a component migrate under a persisted archetype this open
    /// does not consume. Per engine; false in production.
    /// </summary>
    internal bool SkipUnopenedHolderGuardForTest;

    /// <summary>Backing paged memory-mapped file store holding all persisted segments of this database.</summary>
    public ManagedPagedMMF MMF { get; }

    /// <summary>
    /// How the page cache keeps up with the work (#1382): <see cref="StorageHealthState.Healthy"/> while allocations find a slot at once, then
    /// Pressured, Overloaded and Starved as back-pressure lasts and pages stop being served. The engine slows the work rather than failing it; this is
    /// where an application sees that the cache or the disk it gave the engine is too small for its load — also in the log on every change, the
    /// profiler's gauges and the resource tree.
    /// </summary>
    public StorageHealthState StorageHealth => MMF?.StorageHealth ?? StorageHealthState.Healthy;

    /// <summary>
    /// How the checkpoint keeps up (CK-06): <see cref="Typhon.Engine.DurabilityHealth.Degraded"/> after a transient cycle failure,
    /// <see cref="Typhon.Engine.DurabilityHealth.Stalled"/> while a page the checkpoint keeps refusing holds CheckpointLSN back and no WAL segment is
    /// recycled (CP-13, #1538), <see cref="Typhon.Engine.DurabilityHealth.Fatal"/> once checkpointing has stopped. Poll it: a stall corrupts nothing
    /// and slows nothing, and the WAL growing on disk is otherwise its only symptom.
    /// </summary>
    public DurabilityHealth DurabilityHealth => CheckpointManager?.Health ?? DurabilityHealth.Ok;

    /// <summary>
    /// Raised on every change of <see cref="StorageHealth"/>, on the engine thread that saw it — an allocation's, or the checkpoint's. A handler must
    /// return quickly and must not block or call back into the engine; one that throws is ignored.
    /// </summary>
    public event EventHandler<StorageHealthChangedEventArgs> StorageHealthChanged;

    /// <summary>
    /// <see langword="true"/> when this open <b>created</b> the database bundle (it did not exist before); <see langword="false"/>
    /// when it reopened an existing one. Use it to gate one-time bootstrap work (initial data, first-run migrations). Note the
    /// engine already offers a crash-safe, declarative alternative via <see cref="TyphonOptions.Seed"/>; prefer that for
    /// seeding, and this flag for cheaper conditional logic. It reflects file existence at open, so after a crash mid-initialisation
    /// it reads <see langword="false"/> — it is not, by itself, a "seeding completed" signal.
    /// </summary>
    public bool IsNewlyCreated => MMF.IsDatabaseFileCreating;

    /// <summary>Epoch manager coordinating safe, lock-free memory reclamation across concurrent readers and writers.</summary>
    public EpochManager EpochManager { get; private set; }
    internal DeadlineWatchdog Watchdog { get; }

    internal TransactionChain TransactionChain { get; }

    /// <summary>The commit cards (VIS-03): a committer's reservation, then its registration and stamp at the commit point.</summary>
    internal CommitCardTable CommitCards { get; }

    /// <summary>
    /// The unique-index keys in-flight commits have validated and not yet published (#1390): what the tree cannot say yet, so a uniqueness race is refused
    /// before the append rather than discovered in a publish that can only stop the engine.
    /// </summary>
    internal UniqueKeyClaims UniqueKeys { get; } = new();

    /// <summary>
    /// The first supplies being committed (QENABLE-01): one per (entity, component type), claimed before PREPARE and released once the commit's publish set the
    /// record's chain root, or on any exit of the commit. A second supply of the same component waits for the claim, then finds the root
    /// (<c>Transaction.PrepareFirstSupply</c>).
    /// </summary>
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<(long Pk, int ComponentTypeId), long> FirstSupplyClaims = new();
    internal DeferredCleanupManager DeferredCleanupManager { get; }

    /// <summary>Engine-level MVCC exception dictionary for ECS EnabledBits.</summary>
    internal EnabledBitsOverrides EnabledBitsOverrides { get; private set; }

    // ── ECS Deferred Cleanup ──

    internal struct EcsCleanupEntry
    {
        public EntityId Id;
        public ArchetypeMetadata Meta;
        public long DiedTSN;
    }

    private readonly List<EcsCleanupEntry> _ecsCleanupQueue = [];
    private readonly Lock _ecsCleanupLock = new();
    private int _ecsCleanupCount;
    private readonly ILogger<DatabaseEngine> _logger;

    /// <summary>
    /// Number of entities awaiting ECS cleanup. A gate for the drain, readable without taking <c>_ecsCleanupLock</c>.
    /// </summary>
    /// <remarks>
    /// Mutated only under the lock, published with a release store and read with an acquire load, so the drain site on <see cref="Transaction.Dispose"/> — the
    /// hottest path in the engine — pays a plain load rather than a lock acquisition on every transaction. A stale read is benign in both directions: too low
    /// merely defers the drain to the next transaction, and too high costs one empty <see cref="ProcessEcsCleanups"/> pass.
    /// </remarks>
    internal int EcsCleanupQueueSize => Volatile.Read(ref _ecsCleanupCount);

    /// <summary>
    /// Whether a tail transaction's retirement has ECS cleanup to do: a destroyed entity queued, or an enabled-bits override the floor could age out. The
    /// overrides are asked on their own — gated on the destroy queue alone, a workload that destroys nothing never pruned them (#1747) — and only when a
    /// prune could remove something: the floor a tail computes is at most the next TSN, so a lowest prunable stamp above it is nothing to do, and the dispose
    /// skips the chain lock and the floor computation. Fence-free: a stale answer delays a prune or costs one empty floor computation.
    /// </summary>
    internal bool HasEcsCleanupWork => EcsCleanupQueueSize != 0 || EnabledBitsOverrides.PruneMayRemove(TransactionChain.NextFreeId + 1);

    /// <summary>Enqueue an ECS entity for deferred cleanup (LinearHash removal + chunk freeing).</summary>
    internal void EnqueueEcsCleanup(EntityId id, ArchetypeMetadata meta, long diedTSN)
    {
        lock (_ecsCleanupLock)
        {
            _ecsCleanupQueue.Add(new EcsCleanupEntry { Id = id, Meta = meta, DiedTSN = diedTSN });
            Volatile.Write(ref _ecsCleanupCount, _ecsCleanupQueue.Count);
        }
    }

    /// <summary>
    /// Process ECS deferred cleanups: remove LinearHash entries and free component chunks for entities whose DiedTSN is below minTSN (no active transaction can
    /// see them).
    /// </summary>
    /// <param name="minTSN">Cutoff: an entity is cleaned only once no live transaction can still observe it.</param>
    /// <param name="changeSet">
    /// Owner of the dirty marks for the EntityMap pages this method writes. <b>Required</b> — see remarks.
    /// </param>
    /// <remarks>
    /// <para>
    /// The ChangeSet is not optional and the parameter is deliberately not defaulted. This method removes records from a PERSISTENT LinearHash, and dirty
    /// tracking rides on the accessor: <c>ChunkAccessor.MarkSlotDirty</c> raises ActiveChunkWriters unconditionally but reaches <c>IncrementDirty</c> — the call
    /// that also records the modification — only through a non-null ChangeSet. An accessor created without one therefore leaves the page with no writeback debt
    /// at all, so once ACW falls to zero the clock sweep may evict it and the removal is silently undone on reload. That is PS-10 (<c>rules/durability.md</c>):
    /// "every path that modifies a page's bytes records it", whose <c>on_violation</c> is exactly "an unrecorded modification is never written and is lost at
    /// eviction".
    /// </para>
    /// <para>
    /// This mattered only in theory while the sole callers were two tests (#681); it became load-bearing the moment the method was put on the production
    /// destroy path, which is why the signature changed in the same commit that wired it up rather than being left for the caller to remember.
    /// </para>
    /// </remarks>
    internal unsafe int ProcessEcsCleanups(long minTSN, ChangeSet changeSet)
    {
        ArgumentNullException.ThrowIfNull(changeSet);

        List<EcsCleanupEntry> toProcess;
        lock (_ecsCleanupLock)
        {
            toProcess = _ecsCleanupQueue.FindAll(e => e.DiedTSN < minTSN);
            _ecsCleanupQueue.RemoveAll(e => e.DiedTSN < minTSN);
            Volatile.Write(ref _ecsCleanupCount, _ecsCleanupQueue.Count);
        }

        if (toProcess.Count == 0)
        {
            // The overrides age with the snapshot floor, not with the destroys: returning before the prune left them for ever in a workload that destroys
            // nothing, and every enabled-bits resolution off the zero-override fast path (#1747).
            EnabledBitsOverrides.Prune(minTSN);
            return 0;
        }

        using var guard = EpochGuard.Enter(EpochManager);

        // Hoist stackalloc out of loop — max record size is 78B (14B header + 16 components × 4B)
        var readBuf = stackalloc byte[ClusterEntityRecordAccessor.MaxRecordSize];
        List<DeferredCleanupManager.DeferredChunkFreeEntry> frees = null;
        List<EcsCleanupEntry> putOff = null;

        // An entity that throws midway — a back-pressure timeout on its record or a chain — drops what it collected: its record still names the chains, and
        // it goes back in the queue with the entities after it, for the next drain to release them. A throw inside the record's own update may leave chains
        // that no record names: FreesLost asks the close for the next open's orphan sweep (#1268). What the entities before it released is queued.
        var processed = 0;
        var faulted = true;
        var epochYield = new DeferredCleanupManager.EpochYield(EpochManager);   // between entries: the tail's drain must not age its pin (#1230)
        try
        {
            for (; processed < toProcess.Count; processed++)
            {
                epochYield.BetweenEntries(changeSet);   // each entry disposes its accessors: its marks can go with the epoch (#1382)
                var freesBefore = frees?.Count ?? 0;
                try
                {
                    ProcessEcsCleanupEntry(toProcess[processed], readBuf, changeSet, ref frees, ref putOff);
                }
                catch
                {
                    frees?.RemoveRange(freesBefore, frees.Count - freesBefore);
                    DeferredCleanupManager.FreesLost = true;
                    throw;
                }
            }

            faulted = false;
        }
        finally
        {
            // The released chains' chunks and the content chunks they named: freed once every transaction alive now has gone — one that resolved an entity
            // before its destroy committed can still walk its chain until it finishes.
            if (frees is { Count: > 0 })
            {
                try
                {
                    DeferredCleanupManager.EnqueueChunkFrees(TransactionChain.NextFreeId, frees);
                }
                catch
                {
                    DeferredCleanupManager.FreesLost = true;
                    if (!faulted)
                    {
                        throw;
                    }
                }
            }

            // Entities whose chains were not quiescent yet go back in the queue, for the next drain — and, after a throw, the one that threw and those
            // not reached.
            if (putOff != null || (faulted && processed < toProcess.Count))
            {
                lock (_ecsCleanupLock)
                {
                    if (putOff != null)
                    {
                        _ecsCleanupQueue.AddRange(putOff);
                    }

                    if (faulted && processed < toProcess.Count)
                    {
                        _ecsCleanupQueue.AddRange(toProcess.GetRange(processed, toProcess.Count - processed));
                    }

                    Volatile.Write(ref _ecsCleanupCount, _ecsCleanupQueue.Count);
                }
            }
        }

        // Also prune EnabledBits overrides
        EnabledBitsOverrides.Prune(minTSN);

        return toProcess.Count;
    }

    /// <summary>Invoked as each destroyed entity of <see cref="ProcessEcsCleanups"/> is processed. Test seam: a throw stages a failing cleanup.</summary>
    internal Action<EntityId> EcsCleanupProbeForTest { get; set; }

    /// <summary>
    /// One destroyed entity of <see cref="ProcessEcsCleanups"/>: each Versioned chain released into <paramref name="frees"/> and the record removed — or,
    /// a chain not quiescent yet, the record kept and the entity put off.
    /// </summary>
    private unsafe void ProcessEcsCleanupEntry(EcsCleanupEntry entry, byte* readBuf, ChangeSet changeSet,
        ref List<DeferredCleanupManager.DeferredChunkFreeEntry> frees, ref List<EcsCleanupEntry> putOff)
    {
        EcsCleanupProbeForTest?.Invoke(entry.Id);
        var meta = entry.Meta;
        var engineState = _archetypeStates[meta.ArchetypeId];
        if (engineState?.EntityMap == null)
        {
            return;
        }
        var accessor = engineState.EntityMap.Segment.CreateChunkAccessor(changeSet);
        try
        {
            var found = engineState.EntityMap.TryGet(entry.Id.EntityKey, readBuf, ref accessor);

            if (found)
            {
                // Free each Versioned slot's revision chain root.
                //
                // This used to read the record with EntityRecordAccessor.GetLocation, which resolves to *(int*)(rec + 14 + slot*4). In a
                // ClusterEntityRecord byte 14 is ClusterChunkId — and since #629 every archetype is cluster-backed, so EVERY record is that shape and the
                // read was unconditionally wrong rather than occasionally wrong. It then handed the resulting integer to ComponentSegment.FreeChunk, freeing
                // an arbitrary component CONTENT chunk belonging to some other live entity (review M7). Two errors compounding: the wrong accessor, and then
                // the wrong segment.
                //
                // A non-Versioned slot is skipped rather than missed: SingleVersion and Transient bytes live in the cluster slot itself, which ReleaseSlot
                // reclaims on destroy, so there is no chain to free here.
                // SlotToVersionedIndex is null when the archetype has NO Versioned component at all (documented on ArchetypeClusterInfo: "Null if no Versioned
                // components"), so indexing it unguarded is an unconditional NullReferenceException for every all-SingleVersion or all-Transient archetype.
                // The guard is the same one ArchetypeAccessor.ResolveClusterVersionedSlots already uses. It went unnoticed because this method's only callers
                // were two tests, both on a Versioned archetype — the population that never takes this branch (#681).
                //
                // Each chain is released whole, by ReleaseDestroyedEntityChain — its one owner (REAP-02): the revision GC trims a destroyed entity's chain
                // to its tombstone and leaves the rest to this cleanup. Freeing only the root used to leak the rest, and the GC freed the same root too —
                // twice freed, a chunk a concurrent spawn had just taken was freed under it. A chain not yet quiescent puts the whole entity off to a later
                // pass, its record kept; a chain already released is detached from the record first, so the retry never releases it twice.
                var deferred = false;
                var detached = false;
                var layout = meta.ClusterLayout;
                if (layout.SlotToVersionedIndex != null && engineState.SlotToComponentTable != null)
                {
                    for (var slot = 0; slot < meta.ComponentCount; slot++)
                    {
                        var vi = layout.SlotToVersionedIndex[slot];
                        if (vi < 0)
                        {
                            continue;
                        }

                        var chainRoot = ClusterEntityRecordAccessor.GetCompRevFirstChunkId(readBuf, vi);
                        if (chainRoot == 0)
                        {
                            continue;
                        }

                        frees ??= [];
                        var release = DeferredCleanupManager.ReleaseDestroyedEntityChain(engineState.SlotToComponentTable[slot], chainRoot,
                            (long)entry.Id.RawValue, changeSet, frees);
                        if (release == DeferredCleanupManager.ChainRelease.Deferred)
                        {
                            deferred = true;
                        }
                        else
                        {
                            ClusterEntityRecordAccessor.SetCompRevFirstChunkId(readBuf, vi, 0);
                            detached = true;
                        }
                    }
                }

                if (deferred)
                {
                    if (detached)
                    {
                        engineState.EntityMap.Upsert(entry.Id.EntityKey, readBuf, ref accessor, changeSet);
                    }

                    (putOff ??= []).Add(entry);
                }
                else
                {
                    // A destroy of a Versioned archetype hid its slot rather than release it (VIS-09): released now, no snapshot seeing the entity alive.
                    ReleaseHiddenDestroySlot(meta, engineState, readBuf, entry.Id, changeSet);

                    // Remove from LinearHash. The ChangeSet is threaded through even though Remove does not currently read it — the accessor above carries
                    // the dirty marks — so the call does not read as though this write is exempt from ownership.
                    engineState.EntityMap.Remove(entry.Id.EntityKey, ref accessor, changeSet);
                }
            }
        }
        finally
        {
            accessor.Dispose();
        }
    }

    /// <summary>
    /// The cleanup's release of a destroyed entity's hidden slot (VIS-09), named by its record: only in an archetype whose destroys hide (a Versioned
    /// component), and only while the slot is claimed, unoccupied and still holds <paramref name="destroyed"/>.
    /// </summary>
    /// <remarks>
    /// A SingleVersion or Transient archetype released the slot at the destroy's publish, so a spawn may have claimed it since — claimed and unoccupied too,
    /// until its own publish. Releasing on "claimed and unoccupied" alone wiped that spawn's id and enabled bits and freed its claim: the live entity vanished
    /// from queries, and a second claim of the slot inside one spawn batch spun its <c>LockSlotIndexes</c> forever (#1247).
    /// </remarks>
    private unsafe void ReleaseHiddenDestroySlot(ArchetypeMetadata meta, ArchetypeEngineState engineState, byte* record, EntityId destroyed, ChangeSet changeSet)
    {
        if (!meta.IsClusterEligible || meta.VersionedSlotMask == 0 || engineState.ClusterState is not { ClusterSegment: not null } clusterState)
        {
            return;
        }

        var clusterChunkId = ClusterEntityRecordAccessor.GetClusterChunkId(record);
        int slotIndex = ClusterEntityRecordAccessor.GetSlotIndex(record);
        var clusterAccessor = clusterState.ClusterSegment.CreateChunkAccessor(changeSet);
        try
        {
            var clusterBase = clusterAccessor.GetChunkAddress(clusterChunkId, true);
            if (clusterState.IsHidden(clusterBase, clusterChunkId, slotIndex)
                && *(long*)(clusterBase + clusterState.Layout.EntityIdsOffset + slotIndex * 8) == (long)destroyed.RawValue)
            {
                clusterState.ReleaseHiddenSlot(clusterBase, clusterChunkId, slotIndex, changeSet, clusterState.SpatialOfCluster(clusterChunkId).Grid);
            }
        }
        finally
        {
            clusterAccessor.Dispose();
        }
    }

    /// <summary>
    /// Process all pending deferred cleanups. Intended for test/diagnostic use.
    /// Creates its own ChangeSet and processes ALL queued entries regardless of blockingTSN.
    /// </summary>
    /// <param name="nextMinTSN">Cutoff TSN for revision cleanup. 0 = use TransactionChain.NextFreeId + 1 (clean everything eligible).</param>
    /// <returns>Number of entities cleaned up.</returns>
    internal int FlushDeferredCleanups(long nextMinTSN = 0)
    {
        if (nextMinTSN == 0)
        {
            nextMinTSN = TransactionChain.NextFreeId + 1;
        }

        var changeSet = new ChangeSet(MMF);
        var result = DeferredCleanupManager.ProcessDeferredCleanups(long.MaxValue, nextMinTSN, this, changeSet);

        // The ECS entity queue drains here too. It is a separate queue with a separate producer (every destroy, any storage mode) and a test that flushed only
        // the revision GC would report "cleaned" while every EntityMap tombstone it was asked to reclaim was still there — which is how #681 stayed invisible
        // to the suite.
        result += ProcessEcsCleanups(nextMinTSN, changeSet);

        // SaveChanges releases this set's marks itself (ChangeSet.cs:226) before handing the pages to SavePages, so the locally-created set PS-05 requires us
        // to release is already discharged here.
        changeSet.SaveChanges();
        return result;
    }

    internal UowRegistry UowRegistry { get; private set; }

    /// <summary>
    /// WAL manager driving durability. WAL is mandatory, so this is present for the engine's lifetime; it is cleared to null only on disposal.
    /// </summary>
    internal WalManager WalManager { get; private set; }

    /// <summary>
    /// The WAL v2 durability seam (01 §3) — the single path every emitter appends records through. Composes <see cref="WalManager"/>.
    /// </summary>
    internal IDurabilityLog DurabilityLog { get; private set; }

    /// <summary>
    /// Checkpoint manager. WAL is mandatory, so this is present for the engine's lifetime (cleared to null only on disposal). Periodically flushes dirty
    /// data pages and advances CheckpointLSN to enable WAL segment recycling.
    /// </summary>
    internal CheckpointManager CheckpointManager { get; private set; }

    /// <summary>Runs this engine's online backups (#1412) and owns the session's backup lineage. Null once disposed.</summary>
    internal BackupCoordinator BackupCoordinator { get; private set; }

    private IBackupService _backup;

    /// <summary>Online backup of this running database: <c>await engine.Backup.CreateAsync(storePath)</c>.</summary>
    public IBackupService Backup => _backup ??= new BackupService(this);

    /// <summary>
    /// Why this engine cannot take a consistent backup point right now, or null when it can: its open has not completed, it is recovering, its commit
    /// pipeline or checkpointer has stopped, or it is closing.
    /// </summary>
    internal string BackupRefusal()
    {
        if (IsDisposed || _disposeStarted)
        {
            return "the engine is closing.";
        }

        if (OpenIncomplete)
        {
            return "the database's open has not completed (InitializeArchetypes).";
        }

        if (CheckpointManager == null || CheckpointManager.RecoveryInProgress)
        {
            return "crash recovery is in progress.";
        }

        if (CommitPipelineFailure != null)
        {
            return "the commit pipeline has stopped; the next open recovers.";
        }

        if (CheckpointManager.HasFatalError)
        {
            return "the checkpointer has stopped on a fatal error.";
        }

        return null;
    }

    /// <summary>Set by the first <see cref="InitializeArchetypes"/> that completes: the database's open is done.</summary>
    private bool _openCompleted;

    /// <summary>
    /// Whether the database's open has not completed: <see cref="InitializeArchetypes"/> never ran, or its last run (or a component registration) threw.
    /// <see cref="DisposeCore"/> then closes as a crash (CS-04).
    /// </summary>
    /// <remarks>
    /// "Never ran" counts because crash recovery runs in <see cref="InitializeArchetypes"/>: an engine constructed over a crashed database and disposed
    /// without it has replayed nothing, and a clean flag written by its close would make the next open skip the WAL, losing every commit past the last
    /// checkpoint (#1820).
    /// </remarks>
    private bool OpenIncomplete => !_openCompleted || _archetypeInitIncomplete;

    /// <summary>The backup-state file read at open (null when none was usable), until <see cref="AdoptBackupState"/> decides.</summary>
    private BackupStateContents _backupStateAtOpen;

    /// <summary>The data file's length in pages when this session opened it, before any write of its own.</summary>
    private int _dataFilePagesAtOpen;

    /// <summary>Diagnostic + test oracle: how the open's read of the backup-state ended; <c>NotConsulted</c> after an unclean close.</summary>
    internal BackupStateReadResult LastOpenBackupStateResult = BackupStateReadResult.NotConsulted;

    /// <summary>
    /// BKP-06 at open: the session starts with a trusted change map only when the last close was clean and its backup-state is intact, carries the nonce
    /// that close recorded, and describes this database, on this timeline, at this length. The map it holds is merged into the live one, which has been
    /// recording since the data file opened; anything else leaves the lineage untrusted, and the next backup full.
    /// </summary>
    private void AdoptBackupState()
    {
        var state = _backupStateAtOpen;
        _backupStateAtOpen = null;
        LastOpenBackupStateResult = DecideBackupStateAdoption(state, LastOpenBackupStateResult, DataFileWriteTracking.MapEnabled, DatabaseId, TimelineId,
            _dataFilePagesAtOpen);
        if (LastOpenBackupStateResult != BackupStateReadResult.Loaded)
        {
            return;
        }

        MMF.ChangeMap.OrDense(state.Map);
        var lineage = BackupCoordinator.Lineage;
        lineage.StoreId = state.StoreId;
        lineage.ChainId = state.ChainId;
        lineage.LastBackupId = state.LastBackupId;
        lineage.LastPointLsn = state.LastPointLsn;
        lineage.Trusted = true;
    }

    /// <summary>
    /// BKP-06's verdict on the backup-state the open read (<paramref name="read"/> is how the read ended): <see cref="BackupStateReadResult.Loaded"/>
    /// only when the session adopts it, which takes write tracking on and the file describing this database, on this timeline, at this length.
    /// </summary>
    internal static BackupStateReadResult DecideBackupStateAdoption(BackupStateContents state, BackupStateReadResult read, bool mapEnabled, Guid databaseId,
        Guid timelineId, int dataFilePagesAtOpen)
    {
        if (state == null)
        {
            return read;
        }

        if (!mapEnabled)
        {
            return BackupStateReadResult.TrackingOff;
        }

        return state.DatabaseId == databaseId && state.TimelineId == timelineId && state.DataFilePages == dataFilePagesAtOpen
            ? BackupStateReadResult.Loaded
            : BackupStateReadResult.Invalid;
    }

    /// <summary>
    /// Writes the backup-state for the next session and returns its nonce (C13: only for a trusted lineage), or deletes any existing file and returns 0.
    /// Never fails the close: an error costs the next backup a full point.
    /// </summary>
    private ulong WriteBackupState()
    {
        var path = BackupStateFile.PathIn(MMF.BundleDirectory);
        var coordinator = BackupCoordinator;
        var lineage = coordinator != null ? coordinator.Lineage.Snapshot() : default;   // one consistent read (M7)
        if (!lineage.Trusted || !DataFileWriteTracking.MapEnabled)
        {
            BackupStateFile.Delete(path);
            return 0;
        }

        try
        {
            var pages = (int)(new FileInfo(MMF.DataFilePath).Length / PagedMMF.PageSize);
            var nonce = (ulong)Random.Shared.NextInt64(1, long.MaxValue);
            BackupStateFile.Write(path, new BackupStateContents
            {
                Nonce = nonce,
                DatabaseId = DatabaseId,
                TimelineId = TimelineId,
                StoreId = lineage.StoreId,
                ChainId = lineage.ChainId,
                LastBackupId = lineage.LastBackupId,
                DataFilePages = pages,
                LastPointLsn = lineage.LastPointLsn,
                Map = MMF.ChangeMap.ToDense(pages),
            }, flushToDisk: !MMF.IsTestMode);
            return nonce;
        }
        catch (Exception e)
        {
            LogBackupStateWriteFailed(e, path);
            BackupStateFile.Delete(path);
            return 0;
        }
    }

    [LoggerMessage(LogLevel.Warning,
        "Open: data-file write tracking is switched off (change map {MapEnabled}, write gate {GateEnabled}): every backup point will be full, and with the "
        + "gate off online backup is refused (TYPHON_DATAFILE_TRACKING / TYPHON_DATAFILE_GATE)")]
    private partial void LogDataFileTrackingSwitchedOff(bool mapEnabled, bool gateEnabled);

    [LoggerMessage(LogLevel.Error, "A first write of {component} could not give back the revision it built: chunk {chunkId} or its references are leaked")]
    internal partial void LogPreparedRevisionLeaked(Exception exception, string component, int chunkId);

    [LoggerMessage(LogLevel.Warning, "Close: the backup-state could not be written ({path}); the next backup will be full")]
    private partial void LogBackupStateWriteFailed(Exception exception, string path);

    /// <summary>Set at the start of <see cref="DisposeCore"/>.</summary>
    private volatile bool _disposeStarted;
    internal StatisticsWorker StatisticsWorker { get; private set; }

    /// <summary>
    /// Creates a new Unit of Work — the durability boundary for user operations. All transactions must be created through a UoW.
    /// </summary>
    /// <param name="durabilityMode">Controls when WAL records become crash-safe. Default is <see cref="DurabilityMode.Deferred"/>.</param>
    /// <param name="timeout">Lifetime timeout for this UoW. Default uses <see cref="TimeoutOptions.DefaultUowTimeout"/>.</param>
    /// <returns>A new <see cref="UnitOfWork"/> in <see cref="UnitOfWorkState.Pending"/> state.</returns>
    /// <exception cref="ResourceExhaustedException">All UoW registry slots are in use and the deadline expired.</exception>
    [return: TransfersOwnership]
    public UnitOfWork CreateUnitOfWork(DurabilityMode durabilityMode = DurabilityMode.Deferred, TimeSpan timeout = default)
    {
        LogUowLifecycle("CreateUnitOfWork enter");
        var effectiveTimeout = timeout == TimeSpan.Zero ? TimeoutOptions.Current.DefaultUowTimeout : timeout;
        var wc = WaitContext.FromTimeout(effectiveTimeout);

        // S4 (#1382): while the page cache cannot keep up, new work waits here, before it holds anything (PS-23); bounded by its own deadline.
        MMF.Admit(ref wc);
        ChangeSet changeSet = null;
        try
        {
            // For Deferred/GroupCommit: create the ChangeSet early so AllocateUowId can track
            // the registry page mutation in it (avoiding a synchronous SaveChanges).
            changeSet = durabilityMode != DurabilityMode.Immediate ? MMF.CreateChangeSet(drainedByCheckpoint: true) : null;
            LogUowLifecycle("ChangeSet created");

            // Back-pressure: if registry is full, wait for a slot to be freed.
            // The admission check is a fast-path optimization — AllocateUowId's CAS provides the real atomicity (TOCTOU by design).
            var uowId = UowRegistry.AllocateUowId(ref wc, changeSet);
            LogUowIdAllocated(uowId);

            return new UnitOfWork(this, durabilityMode, uowId, effectiveTimeout, changeSet) { Admitted = true };
        }
        catch
        {
            changeSet?.ReleaseDirtyMarks();
            MMF.ReleaseAdmission(Environment.CurrentManagedThreadId);
            throw;
        }
    }

    /// <summary>Records that a transaction was created (for observability counters).</summary>
    internal void RecordTransactionCreated() => Interlocked.Increment(ref _transactionsCreated);

    /// <summary>
    /// Triggers an immediate checkpoint cycle. Flushes all dirty data pages, advances CheckpointLSN, and recycles WAL segments.
    /// No-op if WAL/checkpoint is not configured.
    /// </summary>
    public void ForceCheckpoint() => CheckpointManager?.ForceCheckpoint();

    // Optional WAL file-IO backend supplied by the host (DI). Null = the engine owns a production WalFileIO. Tests register an InMemoryWalFileIO to run
    // the full WAL pipeline with zero disk I/O. When injected, the engine does NOT own/dispose it here — the DI scope's lifetime governs it.
    private readonly IWalFileIO _injectedWalIo;

    internal DatabaseEngine(IResourceRegistry resourceRegistry, EpochManager epochManager, DeadlineWatchdog watchdog, ManagedPagedMMF mmf,
        IMemoryAllocator memoryAllocator, DatabaseEngineOptions options, ILogger<DatabaseEngine> log, string name = null, IWalFileIO injectedWalIo = null)
        : base(name ?? $"DatabaseEngine_{Guid.NewGuid():N}", ResourceType.Engine, resourceRegistry.DataEngine)
    {
        // Engine initialization
        MMF = mmf;
        if (mmf != null)
        {
            mmf.StorageHealthChanged = (from, to) => StorageHealthChanged?.Invoke(this, new StorageHealthChangedEventArgs(from, to));
        }
        EpochManager = epochManager;
        Watchdog = watchdog;
        _logger = log;
        // Register a process-wide sink for the always-on spatial DFS-overflow warning (#422, Tier-0). First non-null wins;
        // the counter records regardless, so this only enables the human-readable warning.
        SpatialRTreeDiagnostics.DiagnosticsLogger ??= log;
        _options = options;
        _injectedWalIo = injectedWalIo;
        MemoryAllocator = memoryAllocator;

        // Seeded here rather than read at the point of use: AttachCellTreeFactory copies it onto every ArchetypeClusterState during InitializeArchetypes,
        // and a per-archetype copy of a value that could still change would make two archetypes of one database disagree about where their cells promote.
        ClusterCellTreePromoteThreshold = _options.Spatial?.CellTreePromoteThreshold ?? SpatialOptions.DefaultCellTreePromoteThreshold;
        ClusterCellTreePromoteTightness = _options.Spatial?.CellTreePromoteTightness ?? SpatialOptions.DefaultCellTreePromoteTightness;

        // Resolve the WAL directory to {bundle}/wal when the caller left it null (the bundle-format default). This MUST run HERE — before
        // InitializeUowRegistry() below — because the reopen path reads _options.Wal.WalDirectory to decide whether WAL segments are present and recovery must
        // run (CrashRecoveryAtOpen). Deriving it later (in InitializeWalManager) would leave that read seeing null, silently skipping crash recovery under
        // the default config. Keeps each database's WAL private to its .typhon bundle; an explicit WalDirectory is honored as-is. (This writes back into
        // _options.Wal — safe because every DI path resolves ONE engine per DatabaseEngineOptions instance, and two databases each get their own
        // provider/options; sharing one options across two engines is not a supported path.)
        _options.Wal?.WalDirectory ??= Path.Combine(MMF.BundleDirectory, "wal");

        // WAL archiving (BKP-10) is decided here, once: its floor must hold from the first instant, the open's reclaim and the recovery seal included.
        ValidateArchiveConfiguration();

        _durabilityNode = resourceRegistry.Durability;
        TimeoutOptions.Current = _options.Timeouts;
        _componentCollectionSegmentByStride = new ConcurrentDictionary<int, ChunkBasedSegment<PersistentStore>>();
        _componentCollectionVSBSByType = new ConcurrentDictionary<Type, VariableSizedBufferSegmentBase<PersistentStore>>();
        TransactionChain = new TransactionChain(_options.Resources.MaxActiveTransactions, this);
        CommitCards = new CommitCardTable(TransactionChain, MemoryAllocator, this);
        DeferredCleanupManager = new DeferredCleanupManager(_options.DeferredCleanup, Logger);
        EnabledBitsOverrides = new EnabledBitsOverrides(Logger);

        DBD = new DatabaseDefinitions();
        ConstructComponentStore();

        // A bundle a restore wrote: refused here, before InitializeUowRegistry scans the WAL, when its marker cannot be trusted or the WAL directory is not
        // its own (DC-4). Late enough that a refused open disposes like any other.
        CheckRestoreMarkerAtOpen();
        InitializeUowRegistry();

        if (MMF.IsDatabaseFileCreating)
        {
            // #1485: an exact open reproduces a database as written — a drill's, a settle's — and so creates none (no catalog, no row).
            if (ExactSchema)
            {
                throw new SchemaMismatchException("The database", ["it does not exist: an exact open reproduces a database as written, it creates none"]);
            }

            CreateSystemSchemaR1();
        }
        else
        {
            LoadSystemSchemaR1();

            // The restored bundle's new timeline, before the WAL manager writes a segment (BKP-05). After the gate, so a refused database is not written.
            AdoptRestoredTimeline();

            // Before the first registration can allocate: every page the file's segments name, claimed (#1296) — the components' from their persisted
            // pointers, the archetypes' from their catalog. The catalog is read here, not in InitializeArchetypesCore: a component registered before
            // InitializeArchetypes allocates, and an archetype's pages are named only by its catalog row, so a stale occupancy page handed them to that
            // component and the archetype loaded over its segments (#1163). Reading the catalog registers ArchetypeR1, which can allocate (its collection
            // segment), so the components' pages are claimed before it and the archetypes' after; a claim only sets bits.
            if (CrashRecoveryAtOpen)
            {
                ClaimPersistedPagesAtCrashOpen();
                RegisterComponentFromAccessor<ArchetypeR1>();
                ApplyCommittedSchemaIntentToArchetypes();
                _persistedArchetypes ??= new Dictionary<string, (int, ArchetypeR1)>();
                LoadPersistedArchetypes();
                ClaimPersistedPagesAtCrashOpen();
            }
        }

        InitializeWalManager();
        InitializeCheckpointManager();
        BackupCoordinator = new BackupCoordinator(this, _durabilityNode, Logger);
        ConfigureBackup();
        AdoptBackupState();
        if (!DataFileWriteTracking.MapEnabled || !DataFileWriteTracking.GateEnabled)
        {
            LogDataFileTrackingSwitchedOff(DataFileWriteTracking.MapEnabled, DataFileWriteTracking.GateEnabled);
        }
        InitializeStatisticsWorker();

        _constructed = true;

        // Machine-local discoverability index (#622, D-7). Deliberately the last statement: every path into this engine — DI, DatabaseEngine.Open, the
        // Workbench's EngineLifecycle — funnels through this constructor, so one call covers all of them, and an open that threw (the #615 system-schema gate
        // refuses one from above) never reaches here and so is never recorded as a database this machine has. Silent and best-effort by contract.
        DatabaseRegistry.TryRecordOpen(Logger, MMF.BundleDirectory, MMF.DatabaseName, DatabaseId);
    }

    /// <summary>
    /// Set on the last line of the constructor. Guards the final-persistence steps in <see cref="DisposeCore"/>: a construction that threw leaves an engine
    /// whose subsystems are half-built, and DI still disposes it. Attempting to persist from there faults on the incomplete state and replaces the real
    /// exception with a confusing teardown error.
    /// </summary>
    /// <remarks>
    /// A failed open has nothing worth persisting by definition — no transaction ran — so skipping is also the correct behaviour, not just the safe one. This
    /// path became reachable by design with the system-schema revision gate (#615), which refuses an incompatible database from inside the constructor.
    /// </remarks>
    private readonly bool _constructed;

    /// <summary><c>true</c> once the engine has been disposed; further operations on it are invalid.</summary>
    public bool IsDisposed { get; private set; }

    // Test-only seam: when set, DisposeCore throws at the very start of teardown (simulates a failing step, e.g. a full
    // disk during the final checkpoint) so tests can prove Dispose()'s finally still releases the owned provider. §11 / #147.
    internal bool ThrowInDisposeCoreForTest { get; set; }

    /// <summary>
    /// Releases engine resources following the standard dispose pattern. Idempotent — a no-op once <see cref="IsDisposed"/> is set. Runs the core teardown
    /// inside a try/finally so an owned service provider is still released even if a teardown step throws.
    /// </summary>
    /// <param name="disposing"><c>true</c> when called from <see cref="System.IDisposable.Dispose"/>; <c>false</c> when called from the finalizer.</param>
    protected override void Dispose(bool disposing)
    {
        if (IsDisposed)
        {
            return;
        }

        try
        {
            DisposeCore(disposing);
        }
        finally
        {
            // Set BEFORE the owned-provider disposal so the provider's re-entrant disposal of this same singleton
            // short-circuits at the IsDisposed guard above.
            IsDisposed = true;

            // Open() path only: dispose the private container this engine owns (null on the DI path — the host owns it
            // there). In a FINALLY so a throw from a teardown step in DisposeCore (e.g. PersistEngineState on a full disk)
            // still releases the container — otherwise the owned provider's threads (watchdog, timer) + native memory would
            // leak. The provider also disposes the rest of the engine-graph singletons (ResourceRegistry, EpochManager,
            // MMF, ...); MMF was already disposed in DisposeCore and its Dispose is idempotent. Guarded so a dispose-time
            // provider fault can't mask an in-flight teardown exception.
            if (disposing)
            {
                var ownedProvider = _ownedProvider;
                _ownedProvider = null;
                try
                {
                    ownedProvider?.Dispose();
                }
                catch
                {
                    // ignored — a teardown exception (if any) is the diagnostic one; cleanup must not mask it.
                }
            }
        }
    }

    [LoggerMessage(LogLevel.Warning, "Close: the cleanup drain failed; what it did not free stays allocated")]
    private partial void LogCloseDrainFailed(Exception exception);

    /// <summary>
    /// A clean close runs the cleanups still queued: revision GC entries, destroyed entities, and the chunk frees deferred past the transactions alive
    /// when they were queued. All of it is due, and none of it may outlive the close: what is left allocated in no chain stays so until a sweep finds it
    /// (REAP-02). A destroyed entity's chain still allocated no longer reads back as a live entity — a loaded map is not rebuilt (#1231).
    /// </summary>
    /// <remarks>
    /// The pages it changes keep their writeback debt for the final checkpoint, which follows: no page is written here. A transaction still alive does not
    /// hold it off: none outlives the engine's disposal, and skipped, the chunks a trim had unlinked were left in no chain for good, which only a crash
    /// recovery's sweep found again (#1268). Returns false when chunk frees or destroyed entities are left queued — an entity put off by a chain that a
    /// transaction still writes: only an orphan sweep can find them.
    /// </remarks>
    private bool DrainCleanupsAtClose()
    {
        if (DeferredCleanupManager == null)
        {
            return true;
        }

        var active = TransactionChain.ActiveCount;
        if (active != 0)
        {
            LogCloseWithLiveTransactions(active);
        }

        var changeSet = MMF.CreateChangeSet();
        try
        {
            // Each pass can queue work the next one finishes: an entity's cleanup defers its chunk frees, and puts off an entity whose chain a revision
            // cleanup still names. The cutoff is past every TSN issued, so everything queued is mature.
            var cutoff = TransactionChain.NextFreeId + 1;
            for (var pass = 0; pass < 4; pass++)
            {
                var revisions = Volatile.Read(ref DeferredCleanupManager.QueueSize);
                var frees = Volatile.Read(ref DeferredCleanupManager.ChunkFreeQueueSize);
                if (revisions == 0 && frees == 0 && EcsCleanupQueueSize == 0)
                {
                    break;
                }

                DeferredCleanupManager.ProcessDeferredCleanups(long.MaxValue, cutoff, this, changeSet);
                ProcessEcsCleanups(cutoff, changeSet);
            }

            DeferredCleanupManager.FlushChunkFrees(EpochManager);
        }
        finally
        {
            changeSet.ReleaseDirtyMarks();
        }

        return Volatile.Read(ref DeferredCleanupManager.ChunkFreeQueueSize) == 0 && EcsCleanupQueueSize == 0;
    }

    [LoggerMessage(LogLevel.Warning, "Close: {active} transactions still alive; their snapshots end with the engine, and the queued cleanups run")]
    private partial void LogCloseWithLiveTransactions(int active);

    /// <summary>
    /// The close's marker when chunks are left in no chain (#1268, CK-17): no clean flag, so the next open recovers and its orphan sweep frees them, and the
    /// failed-open marker, so that open loads its segments strictly (CS-04) — the data file was flushed whole, and the WAL holds nothing to refill a segment
    /// that fails to load. Written where the clean marker would have been, after PersistEngineState's fsync.
    /// </summary>
    private void MarkSweepOwed()
    {
        DurabilityWatermarks.MarkSweepOwed(MMF);
        LogSweepOwedAtClose();
    }

    [LoggerMessage(LogLevel.Warning, "Close: chunks left in no chain; the next open runs crash recovery, with strict segment loads, to sweep them")]
    private partial void LogSweepOwedAtClose();

    // Engine teardown, split out so Dispose() can guarantee owned-provider disposal in a finally (see there). A throw from
    // any step here propagates out of Dispose() after the finally has released the owned container.
    private void DisposeCore(bool disposing)
    {
        if (disposing)
        {
            if (ThrowInDisposeCoreForTest)
            {
                throw new InvalidOperationException("Simulated teardown-step failure (ThrowInDisposeCoreForTest).");
            }

            // An environment-driven page trace is written first, while every segment is registered (its page types) and before the close's own requests.
            WriteEnvironmentPageTrace();

            // Warm spatial-query windows pin this engine's pages on every thread that queried it. Unpin them while this page cache is still alive, and
            // before the final checkpoint and persistence steps need pages.
            SpatialQueryAccessorCache.Release(MMF);

            // Statistics worker must stop before checkpoint (it holds epoch guards during scans)
            StatisticsWorker?.Dispose();
            StatisticsWorker = null;

            // A running backup is abandoned before anything else: its failure path merges its page set back into the live change map, releases the WAL
            // reclaim floor and removes its copy-before-write hook, so the final cycle and the close below see an engine with no capture (BKP-07).
            _disposeStarted = true;
            StopBackupScheduler();
            BackupCoordinator?.StopAndJoin();

            Logger?.LogInformation("Engine disposing: CheckpointManager");
            // An open that did not complete closes as a crash (CS-04): no final cycle either. It would flush the half-built session's pages and, with the
            // SPI hook armed, persist its half-built archetype table — #1147 again, through the checkpoint.
            if (OpenIncomplete && _constructed)
            {
                CheckpointManager?.PrepareCrashStop();
            }

            // Before the final cycle, so what the drain changes is written with everything else.
            var freesLostAtClose = false;
            if (!_simulateHardCrash && !SimulateUncleanShutdownForTest && _constructed && !OpenIncomplete)
            {
                // A drain that fails is never the close itself undone: the final checkpoint follows. What it did not free is in no chain, so the close marks
                // the sweep owed instead of a clean shutdown (#1268): marked clean, it stayed allocated in the file for good.
                try
                {
                    freesLostAtClose = !DrainCleanupsAtClose();
                }
                catch (Exception e)
                {
                    LogCloseDrainFailed(e);
                    freesLostAtClose = true;
                }

                freesLostAtClose |= DeferredCleanupManager?.FreesLost == true;

                // The clusters emptied since the last fence — the close drain above records more — reclaimed before the free quarantine ends and the final
                // cycle runs (#582, CLUSTERWALK-03), so the close records a summary with no empty cluster listed. Left pending, the next open would scan.
                try
                {
                    DrainAllPendingClusterFinalizations();
                }
                catch (Exception e)
                {
                    // Chunks left allocated and named by nothing: the close marks the sweep owed rather than a clean shutdown, as the drain above does.
                    LogCloseDrainFailed(e);
                    freesLostAtClose = true;
                }
            }

            // The held frees (CK-17), freed before the final cycle so it writes them freed — on this thread, as the checkpoint thread still writes what their pages
            // need. A close the engine treats as a crash frees nothing: only the release worker stops. A release that fails leaves the frees held, allocated
            // and named by nothing: the close then marks the sweep owed, so the next open recovers, with strict segment loads, and its sweep frees them —
            // marked clean, they stayed allocated in the file for good (review of CK-17).
            var freesHeldAtClose = false;
            try
            {
                MMF.EndFreeQuarantine(release: !_simulateHardCrash && !SimulateUncleanShutdownForTest && _constructed && !OpenIncomplete
                                               && CommitPipelineFailure == null);
            }
            catch (Exception e)
            {
                LogCloseDrainFailed(e);
                freesHeldAtClose = true;
            }

            // The WAL archive's final pass (WA-23): after the drains, so it archives what they appended; before the final cycle, which then sees the raised
            // floor. A close treated as a crash makes no pass, as a crash would not.
            StopWalArchiverAtClose(_simulateHardCrash || SimulateUncleanShutdownForTest || !_constructed || OpenIncomplete);

            // Checkpoint must dispose first: runs final cycle, writes pages + advances LSN before WAL shuts down
            CheckpointManager?.Dispose();
            CheckpointManager = null;

            // Dispose staging pool after checkpoint manager (checkpoint may use it during final cycle)
            StagingBufferPool?.Dispose();
            StagingBufferPool = null;

            // Hard-crash simulation (power cut): skip EVERY final-persistence step. PersistEngineState would flush uncheckpointed dirty pages to the data file and
            // PersistArchetypeState would persist EntityMap state — both would smuggle committed data onto disk that a real crash would have lost, masking the
            // dependency on WAL replay. The clean-shutdown marker is likewise never written. Only what is already fsynced (prior checkpoints + WAL) survives.
            // `_constructed` short-circuits a failed open (see the field docs): there is nothing to persist, and trying would bury the construction exception
            // under a teardown fault. `OpenIncomplete` does the same for an open that failed after the constructor, or never ran InitializeArchetypes: it
            // closes as a crash, because persisting a half-built archetype table orphans data and flags it clean (#1147).
            // A stopped commit pipeline (AP-03) closes as a crash too: memory holds a partial publish, and the next open must replay its records — persisting
            // the pages and the clean flag would make that open trust them instead.
            if (!_simulateHardCrash && _constructed && !OpenIncomplete && CommitPipelineFailure == null)
            {
                Logger?.LogInformation("Engine disposing: PersistArchetypeState");
                // Persist EntityMap SPIs and NextEntityKey counters so reopen can load EntityMaps directly
                PersistArchetypeState();

                Logger?.LogInformation("Engine disposing: PersistEngineState");
                // Persist final TSN counter and flush all dirty pages to disk. This ensures:
                // 1. TSN counter survives restart (MVCC visibility)
                // 2. All committed transaction data is on disk even without WAL/checkpoint
                PersistEngineState();

                // Clean-shutdown HEAD marker: STRICTLY AFTER PersistEngineState's data fsync (own separate fsync, never
                // bundled), so a torn close can never leave the marker durable ahead of the cluster pages it vouches for.
                // Skipped by SimulateUncleanShutdownForTest to reproduce a crash (which also never writes the marker).
                if (!SimulateUncleanShutdownForTest && (freesHeldAtClose || freesLostAtClose))
                {
                    BackupStateFile.Delete(BackupStateFile.PathIn(MMF.BundleDirectory));
                    MarkSweepOwed();
                }
                else if (!SimulateUncleanShutdownForTest)
                {
                    // The chunk summary and the backup-state first, then the flag that vouches for both (CS-01, BKP-06): they describe the data file as
                    // PersistEngineState just flushed it, and the flag and their nonces flip together.
                    MarkCleanShutdown(WriteChunkSummary(), WriteBackupState());
                }
            }

            DisposeBackupScheduler();
            BackupCoordinator?.Dispose();
            BackupCoordinator = null;

            Logger?.LogInformation("Engine disposing: WalManager");
            WalManager?.Dispose();
            WalManager = null;
            Logger?.LogInformation("Engine disposing: TransactionChain + cleanup");
            TransactionChain.Dispose();
            CommitCards.Dispose();
            UowRegistry?.Dispose();
            MMF.Dispose();

            // ─── Release the global ArchetypeRegistry's references to this engine's Types ──────────────
            // Done last so the disposal pipeline above (PersistArchetypeState, PersistEngineState, etc.) still has access to the registry while it needs to
            // read archetype metadata. After this call returns, the registry no longer holds Type references on behalf of THIS engine — and once the GC
            // reclaims this engine instance, the collectible AssemblyLoadContext (Workbench) can also be reclaimed. Guarded by `_unregisteredFromRegistry` so
            // a double-dispose doesn't double-decrement (the underlying API is idempotent anyway, but the flag is cheaper).
            if (!_unregisteredFromRegistry)
            {
                ArchetypeRegistry.UnregisterEngineUse(_registeredArchetypeTypes, _registeredComponentTypes);
                _unregisteredFromRegistry = true;

                // A disposed engine kept alive by a stray reference must not keep its schema's context reachable.
                _ownArchetypes = [];
                _archetypeContext = AssemblyLoadContext.Default;

                // Paired one-for-one with the RegisterLiveEngine in InitializeArchetypes (#614 D-9). Conditional on having actually registered: an engine that
                // was constructed and disposed without ever initializing its archetypes must not decrement a count it never incremented, or a *different*
                // engine's presence would be cancelled out and its capture would write routing ids it should have withheld.
                if (_registeredWithRegistry)
                {
                    ArchetypeRegistry.UnregisterLiveEngine();
                    _registeredWithRegistry = false;
                }
            }
        }
        base.Dispose(disposing);
    }

    private void InitializeWalManager()
    {
        BeforeWalManagerProbe?.Invoke(this);
        var walOptions = _options.Wal;
        if (walOptions == null)
        {
            throw new InvalidOperationException(
                "WAL is mandatory: DatabaseEngineOptions.Wal must not be null. For no-disk-I/O scenarios (tests, benchmarks), register an in-memory IWalFileIO instead.");
        }

        // WalDirectory was already resolved to {bundle}/wal (when left null) early in the constructor — it MUST be done
        // before InitializeUowRegistry() reads it for the reopen-recovery decision, so it is not re-derived here.

        // Use the host-injected WAL file-IO when supplied (tests register an InMemoryWalFileIO to exercise the full WAL pipeline with no disk I/O);
        // otherwise construct the production file-based implementation. WalManager does NOT dispose this backend: production WalFileIO is stateless
        // (no-op Dispose; segment handles are owned by WalSegmentManager), and an injected backend's lifetime is governed by the DI scope (see _injectedWalIo).
        IWalFileIO walFileIO = _injectedWalIo ?? new WalFileIO();

        var commitBufferCapacity = _options.Resources.WalRingBufferSizeBytes / 2;
        WalManager = new WalManager(walOptions, MemoryAllocator, walFileIO, _durabilityNode, commitBufferCapacity);
        DurabilityLog = new DurabilityLog(WalManager) { Clock = WorldClock };

        // Determine continuation point from recovery or fresh start
        var lastLSN = _lastRecoveryResult.LastValidLSN;
        var lastSegmentId = 0L; // Floor only — WalSegmentManager.Initialize scans the on-disk directory and continues past the highest existing id.
        // Checkpoint frontier for the reopen reconcile: WAL segments whose records are all below this are already in the
        // data file and get reclaimed; segments with records ≥ this are retained for crash recovery (REC-04 / WR-01).
        var checkpointLsn = DurabilityWatermarks.ReadCheckpointLsn(MMF);
        // LSN must stay globally monotonic across sessions. Continue strictly above the durability frontier — the higher of the recovered WAL frontier (crash path) and
        // the persisted CheckpointLSN (clean-reopen path, where NO WAL recovery ran so lastLSN is 0). Using lastLSN alone restarts the reopened writer at LSN 1, below a
        // prior session's CheckpointLSN; RecoveryDriver then skips the entire post-reopen window as already-consolidated (LOG-08 — silent loss of durably-acked commits).
        var frontierLsn = Math.Max(lastLSN, checkpointLsn);
        // With archiving configured the open reclaims nothing (WA-3): a close with the store unreachable left segments only the archive floor kept.
        WalManager.Initialize(lastSegmentId, frontierLsn > 0 ? frontierLsn + 1 : 1, checkpointLsn, ArchiveConfiguration != null ? 0 : long.MaxValue,
            CrashRecoveryAtOpen ? _lastRecoveryResult.FirstDroppedSegmentId : 0);
        if (!CrashRecoveryAtOpen)
        {
            WalManager.SegmentManager.RetireSetAsideSegments();
        }

        // Seed the durable watermark to the reopen frontier so it MATCHES LastAppendedLsn (= NextLsn-1 = frontierLsn). Initialize advances NextLsn to
        // frontierLsn+1 (LOG-08, LSN monotonic across sessions); without a matching durable seed, DurableLsn stays 0 while LastAppendedLsn=frontierLsn, so
        // the very first checkpoint barrier (CK-02 waits DurableLsn ≥ LastAppendedLsn) blocks for an LSN no frame will ever publish on an idle reopened
        // engine — a 30 s WalBackPressureTimeout per dispose. These LSNs were durable in the prior session (recovered from disk), so seeding is correct.
        // The crash-recovery path also seeds DurableLsn to its replayed frontier; AdvanceDurable is a monotonic max, so the two are idempotent.
        if (frontierLsn > 0)
        {
            WalManager.SeedDurableLsn(frontierLsn);
        }
        WalManager.Logger = Logger;
        WalManager.Start();
    }

    private void InitializeCheckpointManager()
    {
        // WAL is mandatory, so WalManager is always present and the checkpoint manager is always created.

        // Read initial CheckpointLSN from file header
        long initialCheckpointLsn;
        using (EpochGuard.Enter(EpochManager))
        {
            initialCheckpointLsn = DurabilityWatermarks.ReadCheckpointLsn(MMF);
        }

        StagingBufferPool = new StagingBufferPool(MemoryAllocator, _durabilityNode);

        // CRC verification mode. CLEAN reopen → activate the configured mode (OnLoad) now; the in-ctor WalRecovery is done and on-load corruption detection is
        // wanted. CRASH path → stay in RecoveryOnly through the v2 recovery: the ComponentTable index clear (at registration) and RunWalV2Recovery's
        // apply/scrub/rebuild load persisted pages, and a torn index/occupancy page must NOT throw before the rebuild net replaces it (RB-01/CK-09) — FPI has been
        // retired (increment D), so there is no on-load repair fallback. InitializeArchetypes restores the configured mode after RunWalV2Recovery completes.
        MMF.SetPageChecksumVerification(CrashRecoveryAtOpen ? PageChecksumVerification.RecoverySuspect : _options.Resources.PageChecksumVerification);

        CheckpointManager = new CheckpointManager(MMF, UowRegistry, WalManager, _options.Resources, EpochManager, StagingBufferPool, _durabilityNode,
            initialCheckpointLsn, () => _lastTickFenceLSN);
        CheckpointManager.Logger = Logger;
        // TICK-01: the highest clock an append carried, and never below the session's base — after a crash-open the base is the clock the replayed WAL held,
        // which the recovery seal's checkpoint is about to recycle.
        CheckpointManager.NextWorldTick = () => Math.Max(WorldTickBase, DurabilityLog.MaxAppendedWorldTick);
        // Persist per-archetype segment SPIs at every checkpoint so a consolidated cluster/EntityMap base is reachable on reopen after a hard crash
        // (#395). Idempotent and skip-unchanged, so a steady-state cycle is nearly free. Runs at cycle start (before the barrier) so its WAL records +
        // dirty pages ride the same cycle. Armed at the end of InitializeArchetypes, or on the crash path just before the recovery seal, so the seal
        // records the SPIs of the base it consolidates (#715, CK-10); never earlier, while segments are still being rebuilt. #395.
        CheckpointManager.PersistDurableMetadataHook = () =>
        {
            if (_archetypeSpiPersistArmed)
            {
                PersistArchetypeState();
            }
        };
        // CK-13: the cycle keeps CheckpointLSN below any commit still between its WAL append and its publish — and below one whose publish failed, for
        // good (AP-03).
        CheckpointManager.InFlightCommitFloor = () => Math.Min(TransactionChain.LowestInFlightLsn(), PinnedCommitFloor);

        // CK-08: until the recovery's seal, every cycle is flush-only — the passes write past the cache, and a full cycle among them would advance
        // CheckpointLSN over a half-recovered file.
        CheckpointManager.RecoveryInProgress = CrashRecoveryAtOpen;

        // BKP-10: before the first cycle (the recovery seal's included), so no cycle ever reclaims a segment the archive has not copied.
        if (ArchiveConfiguration != null)
        {
            CheckpointManager.EngageArchiveFloor(ArchiveConfiguration.BacklogLimitBytes);
        }

        CheckpointManager.Start();

        // Wire demand-driven flush: when page cache backpressure fires, immediately wake
        // the checkpoint thread instead of waiting for the 30s timer interval.
        MMF.OnBackpressure = () =>
        {
            // Warm spatial-query windows keep this cache's clean pages pinned between queries; under back-pressure they must become evictable again.
            SpatialQueryAccessorCache.Release(MMF);
            CheckpointManager?.ForceCheckpoint();
        };
    }

    private void InitializeStatisticsWorker()
    {
        var opts = _options.Statistics;
        if (opts == null || !opts.Enabled)
        {
            return;
        }

        StatisticsWorker = new StatisticsWorker(this, opts, EpochManager, this);
        StatisticsWorker.Start();
    }

    /// <summary>
    /// Returns all registered ComponentTables. Used by <see cref="StatisticsWorker"/> to iterate tables, and by external tooling (e.g., the Workbench
    /// Schema Inspector) to enumerate the schema. <see cref="ConcurrentDictionary{TKey,TValue}.Values"/> returns a stable snapshot, so concurrent
    /// registration is safe.
    /// </summary>
    public IEnumerable<ComponentTable> GetAllComponentTables() => _componentTableByType.Values;

    /// <summary>
    /// Current entity count for the given archetype in this engine. Returns 0 if the archetype has no state in this engine (not registered or not yet
    /// initialized). Used by external tooling (Workbench Schema Inspector) to populate the Archetype panel — intentionally a scalar accessor so the
    /// internal <see cref="ArchetypeEngineState"/> type does not need to leak into the public surface.
    /// </summary>
    public long GetArchetypeEntityCount(ushort archetypeId)
    {
        var states = _archetypeStates;
        if (states == null || archetypeId >= states.Length)
        {
            return 0;
        }

        var state = states[archetypeId];
        return state?.EntityMap.EntryCount ?? 0;
    }

    /// <summary>
    /// Number of active cluster chunks for the given archetype in this engine. Returns 0 for legacy archetypes (non-cluster storage) or if the archetype has
    /// no cluster state yet. Paired with <see cref="GetArchetypeEntityCount"/> the caller can derive occupancy for cluster archetypes:
    /// <c>entityCount / (chunkCount * ArchetypeClusterInfo.ClusterSize)</c>.
    /// </summary>
    public int GetArchetypeClusterChunkCount(ushort archetypeId)
    {
        var states = _archetypeStates;
        if (states == null || archetypeId >= states.Length)
        {
            return 0;
        }

        var state = states[archetypeId];
        return state?.ClusterState?.ActiveClusterCount ?? 0;
    }

    /// <summary>
    /// Sum of pinned-heap bytes currently held by every live <see cref="TransientStore"/> in this engine. Transient storage is distributed across several
    /// per-table and per-cluster stores (each <see cref="ComponentTable"/> with <see cref="StorageMode.Transient"/> owns three stores — component +
    /// default-index + string64-index — and each cluster-eligible <see cref="ArchetypeClusterState"/> owns one cluster store). This accessor walks every
    /// registered ComponentTable and every archetype's cluster state, reads the live <c>PageCount</c> off each segment's own store copy, and returns the total
    /// in bytes.
    /// </summary>
    /// <remarks>
    /// Consumed by <see cref="GaugeSnapshotEmitter"/> once per scheduler tick; cost is O(ComponentTables + Archetypes).
    /// Reads are non-synchronized — the returned value is best-effort and can lag by a tick's worth of allocations. That's
    /// acceptable for an observability gauge but unsafe to use for allocation decisions.
    /// </remarks>
    internal long GetTransientBytesTotal()
    {
        long pageCount = 0;

        if (_componentTableByType != null)
        {
            foreach (var table in _componentTableByType.Values)
            {
                if (table.StorageMode != StorageMode.Transient)
                {
                    continue;
                }
                if (table.TransientComponentSegment != null)
                {
                    pageCount += table.TransientComponentSegment.Store.PageCount;
                }
                if (table.TransientDefaultIndexSegment != null)
                {
                    pageCount += table.TransientDefaultIndexSegment.Store.PageCount;
                }
                if (table.TransientString64IndexSegment != null)
                {
                    pageCount += table.TransientString64IndexSegment.Store.PageCount;
                }
            }
        }

        if (_archetypeStates != null)
        {
            for (var i = 0; i < _archetypeStates.Length; i++)
            {
                var state = _archetypeStates[i];
                var clusterState = state?.ClusterState;
                if (clusterState?.TransientSegment != null)
                {
                    pageCount += clusterState.TransientSegment.Store.PageCount;
                }
            }
        }

        return pageCount * PagedMMF.PageSize;
    }

    /// <summary>
    /// Persists the engine-wide <see cref="SpatialGridConfig"/> (world bounds, cell size, hysteresis — the 8 source floats; the rest is derived) so a generic
    /// opener that never calls <see cref="ConfigureSpatialGrid"/> can reconstruct the grid and fully initialize cluster-spatial archetypes. Floats are stored as
    /// their raw bit patterns in an Int8 bootstrap value.
    /// </summary>
    /// <remarks>
    /// Six floats before #872 step 8, when the grid gained a Z axis and outgrew <c>BootstrapDictionary.ValueType.Int6</c> — which is why <c>Int7</c> and
    /// <c>Int8</c> exist. The widening is a clean break, not a migration: a database written by an older build has a six-int value under this key and
    /// <see cref="TryLoadSpatialGridConfig"/> rejects it rather than guessing a Z extent.
    /// </remarks>
    private void SaveSpatialGridConfig(SpatialGridConfig config)
    {
        // Sixteen ints since #914, because the world frame is f64: six bounds and a cell size at two ints each, the f32 hysteresis, and one reserved slot
        // that pads to the Int16 value type rather than inventing an Int15 nobody else would use. Reading stays tolerant of the legacy 8-int f32 record —
        // see TryLoadSpatialGridConfig, and note that widening f32 to f64 is exact, so an old database reopens as the identical world.
        Span<int> bits = stackalloc int[SpatialGridConfigIntCount];
        WriteDouble(bits, 0, config.WorldMin.X);
        WriteDouble(bits, 2, config.WorldMin.Y);
        WriteDouble(bits, 4, config.WorldMin.Z);
        WriteDouble(bits, 6, config.WorldMax.X);
        WriteDouble(bits, 8, config.WorldMax.Y);
        WriteDouble(bits, 10, config.WorldMax.Z);
        WriteDouble(bits, 12, config.CellSize);
        bits[14] = BitConverter.SingleToInt32Bits(config.MigrationHysteresisRatio);
        bits[15] = 0;

        // #872's tuning knobs — step 10's ClusterTargetExtentRatio and ClusterDriftMarginRatio, and step 12's ClusterRepairExtentRatio,
        // ReclusterBudgetMs, RepairNsPerEntity and RepairWorstClustersPerUnit — are deliberately NOT in this record, and the reason is worth stating
        // because their absence looks like an oversight next to MigrationHysteresisRatio.
        //
        // What this record exists for is RECONSTRUCTION BY AN OPENER THAT NEVER CONFIGURED THE GRID — the Workbench, or `typhon check`. Everything in it
        // defines CELL IDENTITY: change a world bound or the cell size and a position maps to a different cell, which files clusters into cells the writer
        // never chose (the C13 misplacement the loud rejection below guards). The six omitted knobs decide only WHEN intra-cell relocation and repair
        // fire. They move no entity into a different cell and no query into a different answer, so a tool reading the database for introspection is correct
        // with the defaults.
        //
        // An application that sets them calls ConfigureSpatialGrid, and that path wins outright over the persisted record — the grid is built from the
        // pending config and this record is only rewritten, never read back. So a tuned ratio is never silently replaced by a default; the only consumer
        // of the stored values is the opener that supplied none.
        //
        // There is also no room: BootstrapDictionary caps an int-vector at 8 values and the eight above fill it, so adding them here needs a second
        // bootstrap key. That is worth doing the day one becomes part of the on-disk contract — step 11, if the adaptive re-clustering budget is persisted
        // with it — and not before.
        MMF.Bootstrap.Set(BK_SpatialGridConfig, BootstrapDictionary.Value.FromInts(bits));
        MMF.SaveBootstrap();
    }

    /// <summary>
    /// Realm 0's persisted grid, for a reader that has no realm table to ask.
    /// </summary>
    /// <remarks>
    /// <b>The realm table is built during <c>InitializeArchetypes</c>, and a generic opener does not always get there</b> — the Workbench opening a database
    /// whose schema assemblies are absent has the bootstrap records and no <c>_realms</c>. Realm 0's grid is in the bootstrap either way, because realm 0 keeps
    /// the single-world record rather than a catalog row, so this is the only route to it for such a reader.
    /// </remarks>
    internal bool TryReadPersistedRealm0Grid(out SpatialGridConfig config) => TryLoadSpatialGridConfig(out config);

    /// <summary>Reads the persisted <see cref="SpatialGridConfig"/> written by <see cref="SaveSpatialGridConfig"/>; <see langword="false"/> when none was persisted.</summary>
    private bool TryLoadSpatialGridConfig(out SpatialGridConfig config)
    {
        config = default;
        if (!MMF.Bootstrap.TryGet(BK_SpatialGridConfig, out var v))
        {
            return false;
        }

        // The LEGACY f32 record is read, not rejected — unlike the pre-#872 six-float one below. Widening f32 to f64 is exact, so the reconstructed world is
        // bit-for-bit the world that was written: there is no Z extent to invent and no cell to misplace, which is the whole reason C13's loud rejection
        // applies to one case and not the other. A database written before #914 therefore opens unchanged, and is rewritten in the f64 shape on the next save.
        if (v.IntCount == LegacyF32SpatialGridConfigIntCount)
        {
            config = new SpatialGridConfig(
                new Vector3(
                    BitConverter.Int32BitsToSingle(v.GetInt()),
                    BitConverter.Int32BitsToSingle(v.GetInt(1)),
                    BitConverter.Int32BitsToSingle(v.GetInt(2))),
                new Vector3(
                    BitConverter.Int32BitsToSingle(v.GetInt(3)),
                    BitConverter.Int32BitsToSingle(v.GetInt(4)),
                    BitConverter.Int32BitsToSingle(v.GetInt(5))),
                BitConverter.Int32BitsToSingle(v.GetInt(6)),
                BitConverter.Int32BitsToSingle(v.GetInt(7)));
            return true;
        }

        if (v.IntCount != SpatialGridConfigIntCount)
        {
            // A pre-#872 six-float record. Reconstructing it would mean inventing a Z extent, and the grid built from that invention would file every cluster
            // into a cell the writer never chose — a silent misplacement on reopen, which is exactly the failure C13 exists to prevent.
            throw new InvalidOperationException(
                $"The persisted spatial grid configuration holds {v.IntCount} values, not the {SpatialGridConfigIntCount} an f64 three-dimensional grid "
                + $"needs, nor the {LegacyF32SpatialGridConfigIntCount} of a pre-#914 f32 one. This database was written before the grid gained a Z axis "
                + "(#872 step 8) and cannot be opened by this build.");
        }

        config = new SpatialGridConfig(
            new Vector3D(ReadDouble(v, 0), ReadDouble(v, 2), ReadDouble(v, 4)),
            new Vector3D(ReadDouble(v, 6), ReadDouble(v, 8), ReadDouble(v, 10)),
            ReadDouble(v, 12),
            BitConverter.Int32BitsToSingle(v.GetInt(14)));
        return true;
    }

    /// <summary>Split one <see cref="double"/> across two consecutive int slots of a bootstrap int-vector (#914).</summary>
    private static void WriteDouble(Span<int> bits, int index, double value)
    {
        long raw = BitConverter.DoubleToInt64Bits(value);
        bits[index] = (int)raw;
        bits[index + 1] = (int)(raw >> 32);
    }

    /// <summary>Inverse of <see cref="WriteDouble"/>.</summary>
    private static double ReadDouble(BootstrapDictionary.Value value, int index)
    {
        long raw = (uint)value.GetInt(index) | ((long)value.GetInt(index + 1) << 32);
        return BitConverter.Int64BitsToDouble(raw);
    }

    private void ConstructComponentStore()
    {
        _componentTableByType = new ConcurrentDictionary<Type, ComponentTable>();
        _componentTableByWalTypeId = new ConcurrentDictionary<ushort, ComponentTable>();
    }

    private void InitializeUowRegistry()
    {
        using var guard = EpochGuard.Enter(EpochManager);
        var epoch = guard.Epoch;

        if (MMF.IsDatabaseFileCreating)
        {
            // Creating path: allocate the registry segment. AllocateSegment clamps to the 2-page minimum (directory-only
            // root, v4), so the root holds the page directory and the entries live on the data page(s) — 200 per page.
            var cs = MMF.CreateChangeSet();
            var segment = MMF.AllocateSegment(PageBlockType.None, 1, cs, StorageSegmentKind.System);

            // Clear the data pages so all entries start as Free (State = 0). With a directory-only root the registry entries
            // live on the data pages (segment page 1+), not the root — clear each of them.
            for (int sp = 1; sp < segment.Length; sp++)
            {
                var page = segment.GetPageExclusive(sp, epoch, out var memPageIdx);
                cs.AddByMemPageIndex(memPageIdx);
                page.RawData<byte>().Clear();
                MMF.UnlatchPageExclusive(memPageIdx);
            }

            // Write SPI to root header
            MMF.RequestPageEpoch(0, epoch, out _);
            MMF.Bootstrap.SetInt(BK_UowRegistrySPI, segment.RootPageIndex);
            MMF.SaveBootstrap(cs);

            cs.SaveChanges();

            UowRegistry = new UowRegistry(segment, MMF, EpochManager, MemoryAllocator, this);
            UowRegistry.Initialize();
        }
        else
        {
            // Loading path: read SPIs from bootstrap
            var spi = MMF.Bootstrap.GetInt(BK_UowRegistrySPI);
            var checkpointLSN = DurabilityWatermarks.ReadCheckpointLsn(MMF);
            // Clean-shutdown HEAD marker (see field docs): capture both LSNs now; InitializeArchetypes decides trust.
            _cleanShutdownAtOpen = DurabilityWatermarks.ReadCleanShutdown(MMF);
            _checkpointLsnAtOpen = checkpointLSN;
            WorldTickBase = DurabilityWatermarks.ReadNextWorldTick(MMF);
            WorldClock.Raise(WorldTickBase);

            _failedOpenAtOpen = DurabilityWatermarks.ReadFailedOpen(MMF);

            // #1143: before the first chunk-segment load (LoadSystemSchemaR1, next in the ctor), so every segment the open loads can rebuild its allocator
            // from what the last clean close recorded instead of reading all of its pages. After an unclean close the summary is never consulted.
            if (_cleanShutdownAtOpen && !ForcedCrashRecoveryAtOpen)
            {
                AdoptChunkSummary();
            }

            // BKP-06: the backup-state the last clean close wrote, read while its nonce is still in the meta page (the flip below clears it). Trusted or
            // not is decided once the database's identity is known (AdoptBackupState); the file's length is taken now, before this session writes.
            _dataFilePagesAtOpen = (int)(new FileInfo(MMF.DataFilePath).Length / PagedMMF.PageSize);
            if (_cleanShutdownAtOpen)
            {
                _backupStateAtOpen = BackupStateFile.TryRead(BackupStateFile.PathIn(MMF.BundleDirectory), DurabilityWatermarks.ReadBackupStateNonce(MMF),
                    out var backupStateResult);
                LastOpenBackupStateResult = backupStateResult;
            }

            // CS-02: durably clear the on-disk flag HERE, before returning from the ctor — i.e. before ANY mutation this session. Registration runs schema
            // migration and PersistSchemaChanges (see InitializeArchetypes), so clearing it later (as this used to, inside InitializeArchetypes) left a window
            // where a crash mid-registration kept the flag set: the next open then saw cleanShutdown=1 with no migration of its own, trusted the half-migrated
            // Versioned HEADs and skipped RebuildVersionedHeadFromChain — serving stale HEADs silently (#583). The trust decision is unaffected: it reads the
            // captured _cleanShutdownAtOpen above, not the disk.
            // The summary's nonce goes with the flag, in the same flip: it may not outlive the session that read it (CS-05). The same flip sets the
            // failed-open marker, which only a completed open clears: an open that dies before then, anywhere, leaves it set (CS-04).
            if (_cleanShutdownAtOpen || _failedOpenAtOpen)
            {
                DurabilityWatermarks.BeginOpenAfterCleanClose(MMF);
            }
            var segment = MMF.GetSegment(spi);
            UowRegistry = new UowRegistry(segment, MMF, EpochManager, MemoryAllocator, this);

            var walDir = _options.Wal?.WalDirectory;
            // #688: ask the WAL backend rather than the filesystem. A physical scan makes this flag FALSE for every engine using an injected in-memory
            // backend, whatever that backend actually holds — which quietly took every such fixture off the production crash-recovery path, including the
            // RB-01 index clear+rebuild and the EntityMap crash branch. A throwaway production IO is used only when nothing was injected, matching the
            // recovery call a few lines below.
            var discoveryIo = _injectedWalIo ?? new WalFileIO();
            var walSegmentsPresent = walDir != null && discoveryIo.EnumerateSegmentPaths(walDir).Count > 0;
            if (_injectedWalIo == null)
            {
                discoveryIo.Dispose();
            }

            // WAL segments on disk are NOT evidence of a crash: they survive a clean close. Only an unclean close leaves a window to recover (#1143) —
            // after a clean one the final checkpoint and data flush made the data file current before the flag was set (CS-01). Gate the crash-path
            // secondary-index clear+rebuild (RB-01) on this, captured HERE at open — before component registration builds the ComponentTables — so the
            // clear in BuildIndexedFieldInfo sees it. RunWalV2Recovery reads the same flag for the matching Phase-5 rebuild, so clear and rebuild always
            // agree. A forced open (a repair, a restore) takes the crash path with or without segments: nested in the scan's branch, a repair of a
            // bundle whose wal/ was removed rebuilt nothing and said it had (#1179, CS-06).
            _walSegmentsAtOpen = walSegmentsPresent;
            CrashRecoveryAtOpen = ForcedCrashRecoveryAtOpen || (walSegmentsPresent && !_cleanShutdownAtOpen);

            // A crash open completes a segment grow torn by the crash rather than refusing the segment (#1296) — where the WAL can refill what a page the
            // grow had not written held, as for the segments it replaces (TolerateTornSegmentsAtOpen); a clean open stays strict.
            MMF.RepairTornGrowsAtLoad = TolerateTornSegmentsAtOpen;

            if (walSegmentsPresent)
            {
                // The scan still runs on a clean open: it reads the log, not the data file, and gives InitializeWalManager the LSN frontier (LOG-08).

                // Two-phase WAL recovery: LoadFromDiskRaw preserves Pending entries for WAL cross-referencing
                UowRegistry.LoadFromDiskRaw();
                // Reuse the injected WAL IO when present (same backend that wrote the segments reads them back); otherwise a throwaway production IO.
                // Critical: when injected we must NOT dispose it here — InitializeWalManager (later in this ctor) reuses the same instance (R6).
                var recoveryFileIO = _injectedWalIo ?? new WalFileIO();
                try
                {
                    using var recovery = new WalRecovery(recoveryFileIO, walDir, MMF);
                    // Pass null for dbe: replay is deferred until component tables are registered (system schema auto-loading, #57)
                    // Open-time instrumentation (#diagnose-open): the WAL scan reads every retained segment, so its cost is
                    // O(accumulated WAL since last checkpoint) — a candidate contributor to a slow open. Time it.
                    var walStart = Stopwatch.GetTimestamp();
                    _lastRecoveryResult = recovery.Recover(UowRegistry, checkpointLSN, null);
                    var walMs = (Stopwatch.GetTimestamp() - walStart) * 1000.0 / Stopwatch.Frequency;
                    long walBytes = 0;
                    foreach (var f in Directory.GetFiles(walDir, "*.wal"))
                    {
                        walBytes += new FileInfo(f).Length;
                    }
                    LogWalRecoveryTiming(walMs, walBytes);
                }
                finally
                {
                    if (_injectedWalIo == null)
                    {
                        recoveryFileIO.Dispose();
                    }
                }
            }
            else
            {
                // No WAL segments — original path (voids all Pending entries)
                UowRegistry.LoadFromDisk();
            }
        }
    }

    private static int RoundToStandardStride(int size) =>
        size switch
        {
            <= 16 => 16,
            <= 32 => 32,
            <= 64 => 64,
            _ => (int)BitOperations.RoundUpToPowerOf2((uint)size)
        };

    private const int ComponentCollectionItemCountPerChunk      = 8;
    private const int ComponentCollectionSegmentStartingSize    = 8;

    // Type→typed-delegate dispatch table replacing MakeGenericType+Activator for ComponentCollection<T> backing stores (AOT blocker B2, #409 §1 / #514 Phase 6).
    // The generated [ModuleInitializer] registers each ComponentCollection<T> element type here — T is known at compile time, so the closed generic is
    // JIT/AOT-resolvable with no runtime code generation. Process-static (the delegate takes the engine as an argument, so it is engine-independent).
    // Read during ComponentTable build; reflection is used only as a fallback for non-registered element types.
    //
    // Weak-keyed (ConditionalWeakTable, not ConcurrentDictionary): the module-init registers eagerly at assembly load, so a collectible-ALC schema's element
    // types must NOT be pinned by this process-static (design §5.2 hard rule / AC5.4 — a strong Type key would leak the ALC). The entry lives exactly as long as
    // the element Type does; the factory delegate references T only as an ephemeron value, which does not keep the weak key alive.
    private static readonly ConditionalWeakTable<Type, Func<DatabaseEngine, ChangeSet, VariableSizedBufferSegmentBase<PersistentStore>>> CollectionVsbsFactories
        = new();

    /// <summary>
    /// Registers the AOT-safe backing-store factory for a <see cref="ComponentCollection{T}"/> element type. Called by source-generated component schema
    /// providers (feature #514) for each collection field — the element type is a compile-time generic argument, so no <c>MakeGenericType</c>/<c>Activator</c>
    /// is needed. Idempotent.
    /// </summary>
    /// <typeparam name="T">The collection's element type.</typeparam>
    public static void RegisterComponentCollectionFactory<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)] T>() where T : unmanaged
    {
        ComponentLayout.Register<T>();
        CollectionVsbsFactories.AddOrUpdate(typeof(T), static (engine, changeSet) => engine.GetComponentCollectionVSBS<T>(changeSet));
    }

    /// <summary>
    /// Finalizes an <c>[Archetype]</c> into the process-global catalog (feature #514 Phase 5). Called by the per-assembly generated <c>[ModuleInitializer]</c> for
    /// every archetype at assembly load — the barrier that replaces the manual <c>Archetype&lt;T&gt;.Touch()</c> startup calls. Runs the archetype's static ctor
    /// (declaring its <see cref="Comp{T}"/> components) then finalizes it and its parent chain. Idempotent — an already-finalized archetype is a no-op. Public
    /// because the generated registrar lives in the consumer's own assembly and cannot reach engine internals.
    /// </summary>
    /// <param name="archetypeType">The <c>[Archetype]</c> class type to finalize.</param>
    [RequiresUnreferencedCode(
        "Finalizes an archetype whose CLR type is known only at runtime; the trimmer cannot prove its static constructor survives (IL2059). Intended for "
        + "hosts that load schema assemblies dynamically. Compile-time-known archetypes — which is what the generated [ModuleInitializer] barrier emits — "
        + "use RegisterArchetype<TArchetype>() instead.")]
    public static void RegisterArchetype(Type archetypeType) => ArchetypeRegistry.EnsureFinalized(archetypeType, fromBarrier: true);

    /// <summary>
    /// Statically-typed archetype registration — the AOT-safe form emitted by the generated <c>[ModuleInitializer]</c> barrier. Identical semantics to
    /// <see cref="RegisterArchetype(Type)"/>, but because <typeparamref name="TArchetype"/> is known at compile time the trimmer and ILC can prove the
    /// archetype's static constructor (its <c>Comp&lt;T&gt;</c> declarations) is preserved. #409
    /// </summary>
    /// <typeparam name="TArchetype">The <c>[Archetype]</c> class type to finalize.</typeparam>
    public static void RegisterArchetype<TArchetype>() => ArchetypeRegistry.EnsureFinalized<TArchetype>(fromBarrier: true);

    /// <summary>
    /// Makes this engine consume the archetypes of <paramref name="context"/> rather than those of its own context: a host that loads a database's schema into a
    /// load context of its own says so before <see cref="InitializeArchetypes"/>. The registry is process-wide and holds one archetype per name per context, so
    /// what an engine consumes is what keeps two schemas that share archetype names apart (#554).
    /// </summary>
    /// <param name="context">The context holding this engine's schema.</param>
    /// <exception cref="InvalidOperationException">The engine has already initialized its archetypes.</exception>
    internal void UseArchetypesFrom(AssemblyLoadContext context)
    {
        if (_ownArchetypes != null)
        {
            ThrowHelper.ThrowInvalidOp("An engine's archetype context is chosen before InitializeArchetypes.");
        }

        _archetypeContext = context;
    }

    /// <summary>
    /// The archetypes this engine consumes, as of its last <see cref="InitializeArchetypes"/>. Whatever else the process-wide registry holds is another schema's,
    /// or came after and has no state here.
    /// </summary>
    internal ArchetypeMetadata[] OwnArchetypes() => _ownArchetypes ?? ArchetypeRegistry.GetArchetypesFor(_archetypeContext);

    internal VariableSizedBufferSegment<T, PersistentStore> GetComponentCollectionVSBS<T>() where T : unmanaged => GetComponentCollectionVSBS<T>(null);

    internal unsafe VariableSizedBufferSegment<T, PersistentStore> GetComponentCollectionVSBS<T>(ChangeSet changeSet) where T : unmanaged =>
        (VariableSizedBufferSegment<T, PersistentStore>)_componentCollectionVSBSByType.GetOrAdd(typeof(T),
            _ => new VariableSizedBufferSegment<T, PersistentStore>(GetComponentCollectionSegment(sizeof(T), changeSet)));

    internal VariableSizedBufferSegmentBase<PersistentStore> GetComponentCollectionVSBS(Type itemType, ChangeSet changeSet = null)
    {
        // Preferred path: a source-generated provider registered an AOT-safe factory for this element type (T known at compile time).
        if (CollectionVsbsFactories.TryGetValue(itemType, out var factory))
        {
            return factory!(this, changeSet);
        }

        // Fallback for component types without a source-generated schema provider — constructs the closed generic reflectively (not AOT-safe; see attribute).
        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            throw new NotSupportedException(
                $"Component type '{itemType.FullName}' declares a ComponentCollection field but has no source-generated schema provider, and this build "
                + "cannot construct one reflectively (Native AOT / dynamic code disabled). Ensure the component's assembly references the Typhon consumer "
                + "source generator so its [ModuleInitializer] registers an AOT-safe collection factory.");
        }

        return CreateComponentCollectionVsbsReflective(itemType, changeSet);
    }

    [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(
        "Constructs VariableSizedBufferSegment<T, PersistentStore> via MakeGenericType for a runtime element type. Only reached for component types without a "
        + "source-generated schema provider; generated components register an AOT-safe factory via RegisterComponentCollectionFactory<T>().")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2071:Target generic argument does not satisfy DynamicallyAccessedMembers",
        Justification = "Native AOT only uses registered factories. A JIT host loading schemas dynamically must keep the element types and their "
            + "constructors. The GetOrAdd lambda cannot carry that annotation (#409).")]
    private VariableSizedBufferSegmentBase<PersistentStore> CreateComponentCollectionVsbsReflective(Type itemType, ChangeSet changeSet) =>
        _componentCollectionVSBSByType.GetOrAdd(itemType,
            type =>
            {
                // Create the type for ComponentCollection<T>
                var ctType = typeof(VariableSizedBufferSegment<,>).MakeGenericType(type, typeof(PersistentStore));
                // Use the actual struct size (Marshal.SizeOf) to match sizeof(T) in the generic overload.
                // DatabaseSchemaExtensions.FromType() maps [Component]-attributed types to FieldType.Component (8 bytes),// which is the storage size of a
                // component *reference*, not the struct itself.
                var fieldSize = Marshal.SizeOf(type);
                var segment = GetComponentCollectionSegment(fieldSize, changeSet);
                return (VariableSizedBufferSegmentBase<PersistentStore>)Activator.CreateInstance(ctType, segment);
            });

    /// <summary>Buffer locks the crash open found held in the component-collection segments' data file and freed (PS-20). Diagnostic.</summary>
    internal int CollectionBufferLocksResetAtOpen { get; private set; }

    /// <summary>
    /// PS-20: a crash can leave a buffer's lock held in the data file, its holder gone. Freed as the segment loads, before anything of this open reads a
    /// collection. The index value buffers need none of it: a crash open recreates every index empty (RB-01).
    /// </summary>
    private unsafe void ResetCollectionBufferLocksAfterCrash(ChunkBasedSegment<PersistentStore> segment)
    {
        if (CrashRecoveryAtOpen)
        {
            CollectionBufferLocksResetAtOpen += VariableSizedBufferRecovery.ResetRootLocksAfterCrash(segment, this);
        }
    }

    unsafe internal ChunkBasedSegment<PersistentStore> GetComponentCollectionSegment<T>() where T : unmanaged =>
        GetComponentCollectionSegment(sizeof(T));

    /// <summary>
    /// The component-collection segment for items of <paramref name="itemSize"/> bytes, created on first use. A created segment is made durable at once,
    /// its pages first, then the bootstrap's stride → root map that the open finds it through (#1283). The map used to reach the disk only at a clean
    /// close: a crash in the session that created the segment left the reopen without it, and every collection of that stride read back empty — data a
    /// checkpoint had already made durable. <paramref name="changeSet"/> is not used: the creation is a structural write of its own.
    /// </summary>
    unsafe internal ChunkBasedSegment<PersistentStore> GetComponentCollectionSegment(int itemSize, ChangeSet changeSet = null)
    {
        var stride = RoundToStandardStride(Math.Max(itemSize * ComponentCollectionItemCountPerChunk, sizeof(VariableSizedBufferRootHeader)));
        if (_componentCollectionSegmentByStride.TryGetValue(stride, out var segment))
        {
            return segment;
        }

        lock (_componentCollectionSegmentCreation)
        {
            if (_componentCollectionSegmentByStride.TryGetValue(stride, out segment))
            {
                return segment;
            }

            var creation = MMF.CreateChangeSet();
            segment = MMF.AllocateChunkBasedSegment(PageBlockType.None, ComponentCollectionSegmentStartingSize, stride, creation,
                StorageSegmentKind.ComponentCollection);
            creation.SaveChanges();

            // The map, the new segment in it, durable before the segment is published: no collection data reaches it before the open can find it. Under
            // the meta lock, as every writer of the bootstrap must be: the checkpoint thread serializes the dictionary while it advances its LSN.
            var created = segment;
            MMF.MutateBootstrapAndPersist(() => WriteCollectionSegmentMap(stride, created));
            segment.QuarantineFrees(MMF);
            _componentCollectionSegmentByStride[stride] = segment;
            return segment;
        }
    }

    /// <summary>
    /// Pools a component-collection segment the open loaded. Its frees are held as a Versioned table's chunks are (CK-17, #1300): a buffer is named by
    /// content chunks the data file's chains name, and one freed at once was taken by a transaction while the disk could still name the revision that
    /// dropped it — a crash then left that revision on disk, and the scrub that dropped it released the buffer under its new owner.
    /// </summary>
    private void PoolLoadedCollectionSegment(int stride, ChunkBasedSegment<PersistentStore> segment)
    {
        ResetCollectionBufferLocksAfterCrash(segment);
        if (_componentCollectionSegmentByStride.TryAdd(stride, segment))
        {
            segment.QuarantineFrees(MMF);
        }
    }

    /// <summary>
    /// Writes the component-collection segments' stride → root-page map into the bootstrap — <paramref name="pendingSegment"/> too, a segment about to
    /// be published; the caller saves it.
    /// </summary>
    private void WriteCollectionSegmentMap(int pendingStride = 0, ChunkBasedSegment<PersistentStore> pendingSegment = null)
    {
        var collections = _componentCollectionSegmentByStride;
        MMF.Bootstrap.SetInt(BK_CollectionCount, collections.Count + (pendingSegment != null ? 1 : 0));
        var collectionIndex = 0;
        foreach (var kv in collections)
        {
            MMF.Bootstrap.Set($"collection.{collectionIndex}", BootstrapDictionary.Value.FromInt2(kv.Key, kv.Value.RootPageIndex));
            collectionIndex++;
        }

        if (pendingSegment != null)
        {
            MMF.Bootstrap.Set($"collection.{collectionIndex}", BootstrapDictionary.Value.FromInt2(pendingStride, pendingSegment.RootPageIndex));
        }
    }

    // Create the first revision of the system schema
    private unsafe void CreateSystemSchemaR1()
    {
        // Single ChangeSet tracks all structural pages (segments, BTree directories, occupancy bitmaps)
        // allocated during component registration. This replaces the old FlushAllCachedPages() nuclear approach.
        var cs = MMF.CreateChangeSet();

        // Register core system components first, then assign _componentsTable so that
        // subsequent registrations (ArchetypeR1) can persist their schema to the system table.
        RegisterComponentFromAccessor<ComponentR1>(cs);
        RegisterComponentFromAccessor<SchemaHistoryR1>(cs);
        _componentsTable = GetComponentTable<ComponentR1>();
        _schemaHistoryTable = GetComponentTable<SchemaHistoryR1>();

        // ArchetypeR1 registered AFTER _componentsTable is set — ensures its ComponentR1 row
        // is persisted to the system schema (needed for LoadPersistedArchetypes on reopen).
        RegisterComponentFromAccessor<ArchetypeR1>(cs);

        // AssemblyR1 — the schema-assembly manifest. Registered after _componentsTable so its own ComponentR1 row persists during registration. Its rows are
        // populated lazily as user components/archetypes are persisted (system components are core → AssemblyId 0, no rows).
        RegisterComponentFromAccessor<AssemblyR1>(cs);
        _assembliesTable = GetComponentTable<AssemblyR1>();

        using var guard = EpochGuard.Enter(EpochManager);
        var epoch = guard.Epoch;

        MMF.RequestPageEpoch(0, epoch, out var memPageIdx);
        var latched = MMF.TryLatchPageExclusive(memPageIdx);
        Debug.Assert(latched, "TryLatchPageExclusive failed on root page during schema save");
        MMF.GetPage(memPageIdx);

        // Save the entry points in the bootstrap dictionary
        cs.AddByMemPageIndex(memPageIdx);

        var bootstrap = MMF.Bootstrap;
        bootstrap.SetInt(BK_SystemSchemaRevision, CurrentSystemSchemaRevision);
        // Two roots per system table, not four. The third and fourth used to be the per-ComponentTable index segments, which no longer exist (#629) — every
        // archetype indexes on itself. Pre-alpha, so this is a clean cutover with no migration owed.
        bootstrap.Set(BK_SysComponentR1, BootstrapDictionary.Value.FromInt2(
            _componentsTable.ComponentSegment.RootPageIndex,
            _componentsTable.CompRevTableSegment.RootPageIndex));
        bootstrap.Set(BK_SysSchemaHistory, BootstrapDictionary.Value.FromInt2(
            _schemaHistoryTable.ComponentSegment.RootPageIndex,
            _schemaHistoryTable.CompRevTableSegment.RootPageIndex));
        bootstrap.Set(BK_SysAssemblyR1, BootstrapDictionary.Value.FromInt2(
            _assembliesTable.ComponentSegment.RootPageIndex,
            _assembliesTable.CompRevTableSegment.RootPageIndex));
        bootstrap.SetLong(BK_NextFreeTSN, TransactionChain.NextFreeId);

        // Durable database identity (D-2) — minted here, at creation, and never rewritten. This is the only place a *new* id is born on the create path.
        DatabaseId = Guid.NewGuid();
        bootstrap.Set(BK_DatabaseId, PackDatabaseId(DatabaseId));
        PublishOpenedTimeline(Guid.NewGuid());
        bootstrap.Set(BK_TimelineId, PackDatabaseId(TimelineId));

        MMF.UnlatchPageExclusive(memPageIdx);

        // Pre-allocate the FieldR1 ComponentCollection segment
        GetComponentCollectionSegment(sizeof(FieldR1), cs);

        // Save the system components schema in the database
        SaveInSystemSchema(_componentsTable);
        SaveInSystemSchema(_schemaHistoryTable);

        // Persist the FieldCollection SPI in bootstrap
        bootstrap.SetInt(BK_CollectionFieldR1, GetComponentCollectionSegment<FieldR1>().RootPageIndex);

        // Save bootstrap to page 0
        MMF.SaveBootstrap(cs);

        cs.SaveChanges();
        MMF.FlushToDisk();
    }

    private (int ChunkId, ComponentR1 Comp, FieldR1[] Fields) SaveInSystemSchema(ComponentTable table)
    {
        var definition = table.Definition;
        var cs = MMF.CreateChangeSet();

        var nonStaticCount = 0;
        foreach (var kvp in definition.FieldsByName)
        {
            if (!kvp.Value.IsStatic)
            {
                nonStaticCount++;
            }
        }

        var comp = new ComponentR1
        {
            Name                = (String64)definition.Name,
            POCOType            = (String64)definition.POCOType.FullName,
            CompSize             = definition.ComponentStorageSize,
            CompOverhead         = definition.ComponentStorageOverhead,
            ComponentSPI        = table.ComponentSegment?.RootPageIndex ?? 0,
            VersionSPI          = table.CompRevTableSegment?.RootPageIndex ?? 0,
            SchemaRevision      = definition.Revision,
            FieldCount          = nonStaticCount,
            StorageMode         = (byte)table.StorageMode,
            AssemblyId          = GetOrCreateAssemblyId(definition.POCOType.Assembly, cs),
        };

        var fieldList = new List<FieldR1>();
        {
            using var guard = EpochGuard.Enter(EpochManager);
            var vsbs = GetComponentCollectionVSBS<FieldR1>();
            using var a = new ComponentCollectionAccessor<FieldR1>(cs, vsbs, ref comp.Fields);

            foreach (var kvp in table.Definition.FieldsByName)
            {
                var field = kvp.Value;
                var f = new FieldR1
                {
                    Name = (String64)field.Name,
                    FieldId = field.FieldId,
                    Type = field.Type,
                    UnderlyingType = field.UnderlyingType,
                    ArrayLength = field.ArrayLength,
                    IsStatic = field.IsStatic,
                    HasIndex = field.HasIndex,
                    IndexAllowMultiple = field.IndexAllowMultiple,
                    IndexSparse = field.IndexSparse,
                    IsRealmKey = field.IsRealmKey,
                    OffsetInComponentStorage = field.OffsetInComponentStorage,
                    SizeInComponentStorage = field.SizeInComponentStorage,
                };

                a.Add(f);
                fieldList.Add(f);
            }
        }

        var chunkId = SystemCrud.Create(_componentsTable, ref comp, EpochManager, cs);
        cs.SaveChanges();
        return (chunkId, comp, fieldList.ToArray());
    }

    /// <summary>
    /// Returns the AssemblyR1 row id (chunkId) for <paramref name="asm"/>, creating the row on first use. The core engine assembly is excluded (returns 0) —
    /// it is always loaded by any host, so it never belongs in the manifest, and excluding it also avoids a system-component bootstrap self-reference. Dedups on
    /// simple name via <see cref="_assemblyIdByName"/> (seeded on open), so the same assembly is persisted once. Rides on the caller's <paramref name="cs"/>.
    /// </summary>
    private ushort GetOrCreateAssemblyId(Assembly asm, ChangeSet cs)
    {
        if (asm == null || asm == typeof(DatabaseEngine).Assembly)
        {
            return 0; // core / implicit — never recorded in the manifest
        }

        _assemblyIdByName ??= new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
        _persistedAssemblies ??= new Dictionary<ushort, (int, AssemblyR1)>();

        var an = asm.GetName();
        var name = an.Name ?? asm.FullName ?? "";
        if (_assemblyIdByName.TryGetValue(name, out var existing))
        {
            return existing;
        }

        if (_assembliesTable == null)
        {
            return 0; // pre-manifest database (file written before AssemblyR1 existed) — cannot record; degrade gracefully rather than fault
        }

        var v = an.Version ?? new Version(0, 0, 0, 0);
        var row = new AssemblyR1
        {
            SimpleName     = (String64)name,
            VerMajor       = v.Major,
            VerMinor       = v.Minor,
            VerBuild       = v.Build < 0 ? 0 : v.Build,
            VerRevision    = v.Revision < 0 ? 0 : v.Revision,
            PublicKeyToken = TokenToULong(an.GetPublicKeyToken()),
        };

        var chunkId = SystemCrud.Create(_assembliesTable, ref row, EpochManager, cs);
        var id = (ushort)chunkId;
        _assemblyIdByName[name] = id;
        _persistedAssemblies[id] = (chunkId, row);
        return id;
    }

    /// <summary>Packs an 8-byte public-key-token little-endian into a u64; 0 for an unsigned (empty/null) token.</summary>
    internal static ulong TokenToULong(byte[] token) =>
        token is { Length: 8 } ? System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(token) : 0UL;

    /// <summary>Unpacks a u64 public-key-token back into 8 little-endian bytes; empty array for 0 (unsigned).</summary>
    internal static byte[] ULongToToken(ulong token)
    {
        if (token == 0)
        {
            return [];
        }
        var b = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(b, token);
        return b;
    }

    /// <summary>
    /// Persists schema changes (renames, new fields, removed fields) for a component after the resolver detects that the runtime field layout differs from
    /// the persisted FieldR1 entries. When a migration has occurred, also updates the segment SPIs and component sizes.
    /// </summary>
    /// <param name="chunkId">Chunk ID of the existing ComponentR1 entity.</param>
    /// <param name="definition">The resolved component definition with updated field IDs and names.</param>
    /// <param name="migrationResult">Optional migration result containing new segment SPIs.</param>
    private void PersistSchemaChanges(int chunkId, DBComponentDefinition definition, MigrationResult? migrationResult = null)
    {
        var cs = MMF.CreateChangeSet();
        var comp = BuildPersistedComponentRow(chunkId, definition, migrationResult, cs);
        SystemCrud.Update(_componentsTable, chunkId, ref comp, EpochManager, cs);
        cs.SaveChanges();
    }

    /// <summary>
    /// Builds the <see cref="ComponentR1"/> row <paramref name="chunkId"/> takes for <paramref name="definition"/>, without writing it. Its Fields collection
    /// is a NEW buffer, written through <paramref name="cs"/>: the row in place still names the old one, so the catalog reads unchanged until the row itself is
    /// written — which a migration defers to its commit (SCHEMA-09).
    /// </summary>
    private ComponentR1 BuildPersistedComponentRow(int chunkId, DBComponentDefinition definition, MigrationResult? migrationResult, ChangeSet cs)
    {
        SystemCrud.Read(_componentsTable, chunkId, out ComponentR1 comp, EpochManager);

        // Reset the Fields collection — we rebuild it entirely with the resolved definitions.
        comp.Fields = default;

        var nonStaticCount = 0;
        foreach (var kvp in definition.FieldsByName)
        {
            if (!kvp.Value.IsStatic)
            {
                nonStaticCount++;
            }
        }

        comp.SchemaRevision = definition.Revision;
        comp.FieldCount = nonStaticCount;

        // Update SPIs and sizes if migration ran
        if (migrationResult.HasValue)
        {
            comp.ComponentSPI = migrationResult.Value.NewComponentSPI;
            comp.VersionSPI = migrationResult.Value.NewVersionSPI;
            comp.CompSize = definition.ComponentStorageSize;
            comp.CompOverhead = definition.ComponentStorageOverhead;
        }

        {
            using var guard = EpochGuard.Enter(EpochManager);
            var vsbs = GetComponentCollectionVSBS<FieldR1>();
            using var a = new ComponentCollectionAccessor<FieldR1>(cs, vsbs, ref comp.Fields);

            foreach (var kvp in definition.FieldsByName)
            {
                var field = kvp.Value;
                var f = new FieldR1
                {
                    Name = (String64)field.Name,
                    FieldId = field.FieldId,
                    Type = field.Type,
                    UnderlyingType = field.UnderlyingType,
                    ArrayLength = field.ArrayLength,
                    IsStatic = field.IsStatic,
                    HasIndex = field.HasIndex,
                    IndexAllowMultiple = field.IndexAllowMultiple,
                    IndexSparse = field.IndexSparse,
                    IsRealmKey = field.IsRealmKey,
                    OffsetInComponentStorage = field.OffsetInComponentStorage,
                    SizeInComponentStorage = field.SizeInComponentStorage,
                };

                a.Add(f);
            }
        }

        return comp;
    }

    /// <summary>
    /// Re-stamp a persisted component's <see cref="ComponentR1.Name"/> to <paramref name="newName"/> — the component rename carry-forward (#514 D4). Only the
    /// name changes; the Fields collection handle, segment SPIs, revision and sizes are preserved (read-modify-write of the single row).
    /// </summary>
    /// <param name="chunkId">Row to re-stamp.</param>
    /// <param name="newName">The component's new schema name.</param>
    /// <param name="changeSet">
    /// The caller's change set. Not saved here: the caller commits it together with the <see cref="SchemaChangeKind.Rename"/> journal entry, so a crash can
    /// never leave the row renamed on disk with no record of its former name (#615).
    /// </param>
    private void PersistComponentName(int chunkId, string newName, ChangeSet changeSet)
    {
        SystemCrud.Read(_componentsTable, chunkId, out ComponentR1 comp, EpochManager);
        comp.Name = (String64)newName;
        SystemCrud.Update(_componentsTable, chunkId, ref comp, EpochManager, changeSet);
    }

    /// <summary>
    /// Reads <see cref="DatabaseId"/> and <see cref="TimelineId"/> from the bootstrap on reopen, or mints and persists whichever is absent.
    /// </summary>
    /// <remarks>
    /// <para>
    /// In practice the <see cref="DatabaseId"/> mint branch does not fire: <see cref="BK_DatabaseId"/> is written by <see cref="CreateSystemSchemaR1"/>
    /// alongside <see cref="BK_SystemSchemaRevision"/>, and any database predating either is refused by the revision gate above. It is kept as a fallback
    /// because a live engine must never report <see cref="Guid.Empty"/> as its identity — a capture would then claim to belong to "no database". The
    /// <see cref="TimelineId"/> branch fires once for every database created before the key existed.
    /// </para>
    /// <para>
    /// Adoption is eager (written and flushed here, in one meta flip for both keys, not deferred to <see cref="PersistEngineState"/>) because the values'
    /// only job is to be stable: an id that a crash before clean shutdown could lose, and that the next open would regenerate, would silently break the
    /// pairing it exists to guarantee.
    /// </para>
    /// </remarks>
    private void EnsureDatabaseIdentity()
    {
        var bootstrap = MMF.Bootstrap;
        var minted = false;
        if (bootstrap.TryGet(BK_DatabaseId, out var existing))
        {
            DatabaseId = UnpackDatabaseId(existing);
        }
        else
        {
            DatabaseId = Guid.NewGuid();
            minted = true;
        }

        if (bootstrap.TryGet(BK_TimelineId, out var timeline))
        {
            PublishOpenedTimeline(UnpackDatabaseId(timeline));
        }
        else
        {
            PublishOpenedTimeline(Guid.NewGuid());
            minted = true;
        }

        if (minted)
        {
            MMF.MutateBootstrapAndPersist(() =>
            {
                bootstrap.Set(BK_DatabaseId, PackDatabaseId(DatabaseId));
                bootstrap.Set(BK_TimelineId, PackDatabaseId(TimelineId));
            });
        }
    }

    /// <summary>Refuses a database whose system components are laid out for another build: their rows would be read under the wrong stride (#615).</summary>
    internal static void CheckSystemSchemaRevision(int systemSchemaRevision)
    {
        if (systemSchemaRevision == CurrentSystemSchemaRevision)
        {
            return;
        }

        var remedy = systemSchemaRevision < CurrentSystemSchemaRevision ?
            "Recreate the database." : "This database was written by a newer build of Typhon — upgrade this one.";
        throw new InvalidDataException(
            $"This database uses system schema revision {systemSchemaRevision}, but this build works with {CurrentSystemSchemaRevision}. The engine's own "
            + $"components changed layout and there is no migration path for them, so the existing rows cannot be read. {remedy}");
    }

    /// <summary>
    /// Restores the system schema (FieldR1 and ComponentR1 tables) from persisted SPIs on database reopen.
    /// Populates <see cref="_persistedComponents"/> so that subsequent <see cref="RegisterComponentFromAccessor{T}"/>
    /// / <see cref="RegisterComponentByType"/> calls load existing segments instead of allocating fresh ones.
    /// </summary>
    private void LoadSystemSchemaR1()
    {
        using var guard = EpochGuard.Enter(EpochManager);
        var unused = guard.Epoch;

        // Read bootstrap dictionary (already loaded by MMF.OnFileLoading)
        var bootstrap = MMF.Bootstrap;

        // Restore the TSN counter so MVCC visibility works for entities from previous sessions
        var nextFreeTSN = bootstrap.GetLong(BK_NextFreeTSN);
        if (nextFreeTSN > 0)
        {
            TransactionChain.SetNextFreeId(nextFreeTSN);
        }

        _lastTickFenceLSN = bootstrap.GetLong(BK_LastTickFenceLSN);

        var systemSchemaRevision = bootstrap.GetInt(BK_SystemSchemaRevision);
        if (systemSchemaRevision == 0)
        {
            // No system schema written yet — a brand-new or deliberately schemaless database. Nothing to load and nothing to gate.
            return;
        }

        // Gate BEFORE the tables are constructed (#615). Everything below rebuilds them from the CLR types at the current layout; against a different on-disk
        // layout that silently reinterprets rows under the wrong stride rather than failing, so the check has to come first.
        //
        // Both directions are rejected, and for the same reason — a mismatch is a mismatch, and the harm does not depend on which side is newer. Only the
        // remedy differs, so only the remedy is branched on.
        CheckSystemSchemaRevision(systemSchemaRevision);

        // Strictly AFTER the gate: this can write to the database, and a database we are refusing to open must not be modified on the way out.
        EnsureDatabaseIdentity();

        // Register system type definitions in DBD
        DBD.CreateFromAccessor<ComponentR1>();
        DBD.CreateFromAccessor<SchemaHistoryR1>();

        var compDef    = DBD.GetComponent(ComponentR1.SchemaName, 1);
        var historyDef = DBD.GetComponent(SchemaHistoryR1.SchemaName, 1);

        // Load system tables using SPIs from bootstrap
        var compSPIs = bootstrap.Get(BK_SysComponentR1);
        var historySPIs = bootstrap.Get(BK_SysSchemaHistory);

        // Two roots each, not four — ints 2 and 3 were the per-ComponentTable index segments, removed in #629.
        _componentsTable = new ComponentTable(this, compDef, this, compSPIs.GetInt(), compSPIs.GetInt(1));
        _schemaHistoryTable = new ComponentTable(this, historyDef, this, historySPIs.GetInt(), historySPIs.GetInt(1));

        _componentTableByType.TryAdd(typeof(ComponentR1), _componentsTable);
        _componentTableByType.TryAdd(typeof(SchemaHistoryR1), _schemaHistoryTable);

        var compsWalTypeId = (ushort)_componentsTable.ComponentSegment.RootPageIndex;
        _componentsTable.WalTypeId = compsWalTypeId;
        _componentTableByWalTypeId.TryAdd(compsWalTypeId, _componentsTable);

        var historyWalTypeId = (ushort)_schemaHistoryTable.ComponentSegment.RootPageIndex;
        _schemaHistoryTable.WalTypeId = historyWalTypeId;
        _componentTableByWalTypeId.TryAdd(historyWalTypeId, _schemaHistoryTable);

        // AssemblyR1 — the schema-assembly manifest. Loaded eagerly here (like ComponentR1, unlike ArchetypeR1) so GetRequiredAssemblies works on a schemaless
        // open. Absent on databases written before the manifest existed — then the manifest stays empty and the open is simply schemaless.
        _persistedAssemblies = new Dictionary<ushort, (int, AssemblyR1)>();
        _assemblyIdByName = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
        if (bootstrap.ContainsKey(BK_SysAssemblyR1))
        {
            DBD.CreateFromAccessor<AssemblyR1>();
            var assemblyDef = DBD.GetComponent(AssemblyR1.SchemaName, 1);
            var asmSPIs = bootstrap.Get(BK_SysAssemblyR1);
            _assembliesTable = new ComponentTable(this, assemblyDef, this, asmSPIs.GetInt(), asmSPIs.GetInt(1));
            _componentTableByType.TryAdd(typeof(AssemblyR1), _assembliesTable);

            var asmWalTypeId = (ushort)_assembliesTable.ComponentSegment.RootPageIndex;
            _assembliesTable.WalTypeId = asmWalTypeId;
            _componentTableByWalTypeId.TryAdd(asmWalTypeId, _assembliesTable);

            var asmSeg = _assembliesTable.ComponentSegment;
            var asmCapacity = asmSeg.ChunkCapacity;
            for (var chunkId = 1; chunkId < asmCapacity; chunkId++)
            {
                if (!asmSeg.IsChunkAllocated(chunkId))
                {
                    continue;
                }
                // A row #1485 retired (no catalog row names it) is blank: skipped, as every reader of the manifest skips it.
                if (SystemCrud.Read(_assembliesTable, chunkId, out AssemblyR1 asm, EpochManager) && asm.SimpleName.AsString.Length > 0)
                {
                    var id = (ushort)chunkId;
                    _persistedAssemblies[id] = (chunkId, asm);
                    _assemblyIdByName[asm.SimpleName.AsString] = id;
                }
            }
        }

        // RealmR1 — the realm catalog (Realms D-1). Absent until a named realm was first registered; loaded eagerly so a generic opener rebuilds every
        // realm's spatial layer at InitializeArchetypes, before any entity is readable.
        if (bootstrap.ContainsKey(BK_SysRealmR1))
        {
            DBD.CreateFromAccessor<RealmR1>();
            var realmDef = DBD.GetComponent(RealmR1.SchemaName, 1);
            var realmSPIs = bootstrap.Get(BK_SysRealmR1);
            _realmsTable = new ComponentTable(this, realmDef, this, realmSPIs.GetInt(), realmSPIs.GetInt(1));
            _componentTableByType.TryAdd(typeof(RealmR1), _realmsTable);

            var realmWalTypeId = (ushort)_realmsTable.ComponentSegment.RootPageIndex;
            _realmsTable.WalTypeId = realmWalTypeId;
            _componentTableByWalTypeId.TryAdd(realmWalTypeId, _realmsTable);

            _persistedRealms = [];
            var realmSeg = _realmsTable.ComponentSegment;
            for (var chunkId = 1; chunkId < realmSeg.ChunkCapacity; chunkId++)
            {
                if (realmSeg.IsChunkAllocated(chunkId) && SystemCrud.Read(_realmsTable, chunkId, out RealmR1 realm, EpochManager))
                {
                    // A retired row names no realm (Realms D5): its id is free, and a later registration reuses the row.
                    if (realm.State == RealmR1.StateRetired && realm.Id > 0 && realm.Id < RealmId.MaxCount)
                    {
                        (_retiredRealmRows ??= [])[(ushort)realm.Id] = (chunkId, realm);
                        continue;
                    }

                    // Realm 0 keeps its own record, and None (0xFFFF) is no realm: an id outside [1, 65 535) or a duplicate is a corrupt catalog, which
                    // would otherwise silently give a realm another's identity.
                    if (realm.Id <= 0 || realm.Id >= RealmId.MaxCount || !_persistedRealms.TryAdd((ushort)realm.Id, (chunkId, realm)))
                    {
                        throw new InvalidOperationException(
                            $"The realm catalog is corrupt: row {chunkId} names realm {realm.Id}, which is out of range or already catalogued.");
                    }

                    PublishRealmGeneration((ushort)realm.Id, realm.Generation);

                    if (realm.State == RealmR1.StateClosing)
                    {
                        (_closingRealmsAtOpen ??= []).Add((ushort)realm.Id);
                    }
                }
            }
        }

        // Load the ComponentCollection segment for FieldR1
        var fieldCollectionSPI = bootstrap.GetInt(BK_CollectionFieldR1);
        if (fieldCollectionSPI != 0)
        {
            unsafe
            {
                var stride = RoundToStandardStride(
                    Math.Max(sizeof(FieldR1) * ComponentCollectionItemCountPerChunk, sizeof(VariableSizedBufferRootHeader)));
                PoolLoadedCollectionSegment(stride, MMF.LoadChunkBasedSegment(fieldCollectionSPI, stride));
            }
        }

        // Load every persisted component-collection segment into the pool (keyed by stride) so later accesses — ArchetypeR1.ComponentNames, user component
        // collections — reload the existing segment instead of allocating a fresh one (which would orphan the original). Runs before any collection is touched.
        var collectionCount = bootstrap.GetInt(BK_CollectionCount);
        for (var i = 0; i < collectionCount; i++)
        {
            if (!bootstrap.TryGet($"collection.{i}", out var cv))
            {
                continue;
            }
            var collectionStride = cv.GetInt();
            var collectionSPI = cv.GetInt(1);
            if (collectionSPI != 0 && !_componentCollectionSegmentByStride.ContainsKey(collectionStride))
            {
                PoolLoadedCollectionSegment(collectionStride, MMF.LoadChunkBasedSegment(collectionSPI, collectionStride));
            }
        }

        // The String1024 text segment, before any component table that names chunks in it is loaded (#1094).
        LoadTextSegment(bootstrap);

        // A migration an earlier session committed but did not finish writing: its component rows, before they are read (SCHEMA-09).
        ApplyCommittedSchemaIntentToComponents();

        // Read all ComponentR1 entries by scanning ComponentSegment allocated chunks
        _persistedComponents = new Dictionary<string, (int, ComponentR1)>();
        _persistedFieldsByComponent = new Dictionary<string, FieldR1[]>();
        {
            var segment = _componentsTable.ComponentSegment;
            var capacity = segment.ChunkCapacity;
            for (var chunkId = 1; chunkId < capacity; chunkId++)
            {
                if (!segment.IsChunkAllocated(chunkId))
                {
                    continue;
                }

                if (SystemCrud.Read(_componentsTable, chunkId, out ComponentR1 comp, EpochManager))
                {
                    var schemaName = comp.Name.AsString;
                    _persistedComponents[schemaName] = (chunkId, comp);
                }
            }

            // Read FieldR1 entries from each persisted component's Fields collection
            if (fieldCollectionSPI != 0)
            {
                var vsbs = GetComponentCollectionVSBS<FieldR1>();
                foreach (var kvp in _persistedComponents)
                {
                    var comp = kvp.Value.Comp;
                    if (comp.Fields._bufferId != 0)
                    {
                        var fields = new List<FieldR1>();
                        foreach (var f in vsbs.EnumerateBuffer(comp.Fields._bufferId))
                        {
                            fields.Add(f);
                        }
                        _persistedFieldsByComponent[kvp.Key] = fields.ToArray();
                    }
                }
            }
        }
    }

    /// <summary>
    /// Persists critical engine state to disk during Dispose:
    /// 1. Flushes any dirty pages left by unflushed Deferred UoWs (safety net)
    /// 2. Writes the current TSN counter to the root file header (MVCC visibility on reopen)
    /// 3. Flushes ALL changes to stable storage via SaveChanges + FlushToDisk
    /// </summary>
    private void PersistEngineState()
    {
        using var guard = EpochGuard.Enter(EpochManager);
        var epoch = guard.Epoch;

        var cs = MMF.CreateChangeSet();

        // Safety net: collect dirty pages left by unflushed Deferred UoWs and include
        // them in this ChangeSet so they are persisted during the final SaveChanges.
        var dirtyPages = MMF.CollectDirtyMemPageIndices();
        if (dirtyPages.Length > 0)
        {
            Logger?.LogWarning("Engine shutdown: flushing {Count} dirty page(s) to disk", dirtyPages.Length);
            foreach (var idx in dirtyPages)
            {
                cs.AddByMemPageIndex(idx);
            }
        }

        // Write TSN counter to root file header
        MMF.RequestPageEpoch(0, epoch, out var memPageIdx);
        var latched = MMF.TryLatchPageExclusive(memPageIdx);
        Debug.Assert(latched, "TryLatchPageExclusive failed on root page during engine state save");
        var unused = MMF.GetPage(memPageIdx);

        cs.AddByMemPageIndex(memPageIdx);

        // Update bootstrap with current TSN and tick fence LSN
        MMF.Bootstrap.SetLong(BK_NextFreeTSN, TransactionChain.NextFreeId);

        // Publish the same value to any in-flight profiling capture (#614 D-5). This is the engine's own "this is the final TSN" moment; the trace header is
        // patched later, from the storage DisposingEvent, by which time this engine is gone.
        ProfilerCaptureCounters.RecordEngineTsn(TransactionChain.NextFreeId);
        if (_lastTickFenceLSN > 0)
        {
            MMF.Bootstrap.SetLong(BK_LastTickFenceLSN, _lastTickFenceLSN);
        }

        // Persist every component-collection segment (stride → root page). Only FieldR1 had a dedicated key before; the rest (e.g. the String64 collection
        // backing ArchetypeR1.ComponentNames) were re-allocated fresh on reopen, orphaning the originals — a page leak that also left those pages Unknown in
        // storage introspection. Persisting the whole pool lets the reopen reload them in place. A segment's creation saves the map already (#1283); this
        // is the same map, rewritten with the rest of the state.
        WriteCollectionSegmentMap();

        MMF.SaveBootstrap(cs);

        MMF.UnlatchPageExclusive(memPageIdx);

        cs.SaveChanges();
        MMF.FlushToDisk();
    }

    /// <summary>
    /// The active-cluster list the last clean close recorded for <paramref name="segment"/>, or <c>null</c>. Only when the segment's own allocator
    /// entry was used: an entry the load refused says the file does not match the summary there, and the cluster list is no better (#1143).
    /// </summary>
    private ClusterListSummary TakeClusterSummaryFor(ChunkBasedSegment<PersistentStore> segment)
    {
        var summary = MMF.TakeClusterSummary(segment.RootPageIndex);
        return segment.LoadedFromSummary ? summary : null;
    }

    /// <summary>Diagnostic + test oracle: how the last open's read of the chunk summary ended (#1143); <c>NotConsulted</c> after an unclean close.</summary>
    internal ChunkSummaryReadResult LastOpenChunkSummaryResult = ChunkSummaryReadResult.NotConsulted;

    /// <summary>
    /// Reads the chunk summary the last clean close wrote and hands it to the data file's chunk-segment loads (#1143). Called only after a clean close.
    /// Any outcome but a verified file leaves the loads on their scan, so a missing, stale or damaged file costs time and nothing else.
    /// </summary>
    private void AdoptChunkSummary()
    {
        var path = MMF.ChunkSummaryPath;
        var contents = ChunkSummaryFile.TryRead(path, DurabilityWatermarks.ReadChunkSummaryNonce(MMF), out var result);
        LastOpenChunkSummaryResult = result;
        MMF.AdoptChunkSummary(contents);

        switch (result)
        {
            case ChunkSummaryReadResult.Loaded:
                break;
            case ChunkSummaryReadResult.Invalid:
            case ChunkSummaryReadResult.Unreadable:
                LogChunkSummaryRejected(result, path);
                break;
            default:
                LogChunkSummaryNotUsed(result, path);
                break;
        }
    }

    /// <summary>
    /// Writes the chunk summary for the next open and returns its nonce, or 0 when it could not be written — the next open then scans, which is slower and
    /// otherwise harmless, so a failure here must not fail the close.
    /// </summary>
    private ulong WriteChunkSummary()
    {
        var path = MMF.ChunkSummaryPath;
        var nonce = (ulong)Random.Shared.NextInt64(1, long.MaxValue);
        try
        {
            MMF.WriteChunkSummary(nonce, CaptureClusterSummaries());
            return nonce;
        }
        catch (Exception e)
        {
            // Any failure, not just I/O: the summary is optional and the close must reach the data flush, the WAL and the file handles (CS-05).
            LogChunkSummaryWriteFailed(e, path);
            return 0;
        }
    }

    /// <summary>
    /// Every archetype's active-cluster list, for the chunk summary. An archetype with none to record is left out and scans at the next open.
    /// </summary>
    private List<ClusterListSummary> CaptureClusterSummaries()
    {
        var list = new List<ClusterListSummary>();
        var states = _archetypeStates;
        if (states == null)
        {
            return list;
        }

        for (var i = 0; i < states.Length; i++)
        {
            var summary = states[i]?.ClusterState?.CaptureClusterSummary();
            if (summary != null)
            {
                list.Add(summary);
            }
        }

        return list;
    }

    [LoggerMessage(LogLevel.Information,
        "Open: chunk summary not used ({result}, {path}) — chunk segments rebuild their allocators by reading every page")]
    private partial void LogChunkSummaryNotUsed(ChunkSummaryReadResult result, string path);

    [LoggerMessage(LogLevel.Warning,
        "Open: chunk summary rejected ({result}, {path}) — the file is damaged or unreadable; chunk segments rebuild their allocators by reading every page")]
    private partial void LogChunkSummaryRejected(ChunkSummaryReadResult result, string path);

    [LoggerMessage(LogLevel.Warning,
        "Close: the chunk summary could not be written ({path}); the next open will read every chunk-segment page to rebuild its allocators")]
    private partial void LogChunkSummaryWriteFailed(Exception exception, string path);

    /// <summary>
    /// Records the clean-shutdown flag so the next open can trust the persisted Versioned-component HEAD values and skip
    /// the O(entities) <see cref="ArchetypeClusterState.RebuildVersionedHeadFromChain"/> walk. Sets
    /// <see cref="BK_CleanShutdown"/> = 1 and fsyncs it on its own. The flag is deliberately NOT keyed on the checkpoint LSN watermark
    /// (<see cref="DurabilityWatermarks.ReadCheckpointLsn"/>): a bulk-generated DB closes cleanly with CheckpointLSN == 0 yet its
    /// HEADs are current in the data file, so trust must not depend on the LSN value.
    /// </summary>
    /// <remarks>
    /// Called from <see cref="Dispose"/> STRICTLY AFTER <see cref="PersistEngineState"/> has flushed all dirty data pages,
    /// in its own <c>FlushToDisk</c> — never bundled with the data flush. This ordering is the safety contract: the flag
    /// is only durable once every cluster page whose HEADs it vouches for is already durable, so a torn close leaves the
    /// flag unwritten and the next open conservatively rebuilds. See rules/durability.md (CS-01).
    /// </remarks>
    private void MarkCleanShutdown(ulong chunkSummaryNonce, ulong backupStateNonce)
    {
        DurabilityWatermarks.MarkCleanShutdown(MMF, chunkSummaryNonce, backupStateNonce, NextWorldTick);
        var checkpointLsn = DurabilityWatermarks.ReadCheckpointLsn(MMF);
        LogCleanShutdownMarked(checkpointLsn);
        LogWalWatermarksSnapshot("close", checkpointLsn);
    }

    /// <summary>
    /// Diagnostic (issue: bulk-generated DBs leave a 640 MiB WAL that never recycles). Snapshots the WAL LSN watermarks
    /// and segment count so a single open/close pair reveals WHY: low currentLSN ⇒ empty pre-allocated segments (trim
    /// problem); high currentLSN with low checkpointLSN ⇒ records written but never made durable (reclaim-gate problem).
    /// Reads are cheap and WalManager is alive at both call sites (open: post-ctor; close: before WalManager.Dispose).
    /// </summary>
    private void LogWalWatermarksSnapshot(string phase, long checkpointLsn)
    {
        var wal = WalManager;
        if (wal?.SegmentManager == null)
        {
            return;
        }
        LogWalWatermarks(
            phase,
            wal.CommitBuffer?.NextLsn ?? 0,
            wal.DurableLsn,
            checkpointLsn,
            wal.SegmentManager.SealedSegmentCount,
            wal.SegmentManager.TotalWalBytes);
    }

    /// <summary>
    /// Persists EntityMap segment root page indexes and NextEntityKey counters for all archetypes.
    /// Called during engine dispose so that reopen can load EntityMaps directly (O(1)) instead of
    /// rebuilding from PK index scans.
    /// </summary>
    private void PersistArchetypeState()
    {
        var archetypesTable = GetComponentTable<ArchetypeR1>();
        if (archetypesTable == null || _archetypeStates == null || _persistedArchetypes == null)
        {
            return;
        }

        using var guard = EpochGuard.Enter(EpochManager);
        var cs = MMF.CreateChangeSet();
        // A throw before the save (a back-pressure round, or the checkpoint's deferral of this hook: CK-14, #1382) must not keep the marks: held, they
        // left the archetype table's pages unevictable for good. The pages updated so far keep their debt and their records; a later cycle writes them.
        var saved = false;
        try
        {
            if (PersistArchetypeStateInto(archetypesTable, cs))
            {
                cs.SaveChanges();
            }

            saved = true;
        }
        finally
        {
            if (!saved)
            {
                cs.ReleaseDirtyMarks();
            }
        }
    }

    /// <summary>The archetypes whose persisted state is stale, updated through <paramref name="cs"/>; true when any was.</summary>
    /// <param name="archetypesTable">The ArchetypeR1 table.</param>
    /// <param name="cs">The change set the updates go through.</param>
    /// <param name="commitRows">
    /// When set, a stale row is not written in place but added here, for a schema commit to write once its flip is durable (SCHEMA-09). Null otherwise.
    /// </param>
    private bool PersistArchetypeStateInto(ComponentTable archetypesTable, ChangeSet cs, List<CatalogPatch> commitRows = null)
    {
        var anyUpdated = false;

        foreach (var meta in OwnArchetypes())
        {
            if (meta.ArchetypeId >= _archetypeStates.Length)
            {
                continue;
            }

            var state = _archetypeStates[meta.ArchetypeId];
            if (state?.EntityMap == null)
            {
                continue;
            }

            if (!TryGetPersistedArchetype(meta, out var persisted))
            {
                continue;
            }

            var arch = persisted.Arch;
            var newEntityMapSpi = state.EntityMap.Segment.RootPageIndex;
            var newClusterSpi = state.ClusterState?.ClusterSegment?.RootPageIndex ?? 0;
            var newIndexSpi = state.ClusterState?.IndexSegment?.RootPageIndex ?? 0;
            var newString64IndexSpi = state.ClusterState?.IndexSegmentString64?.RootPageIndex ?? 0;
            var newNextKey = Interlocked.Read(ref state.NextEntityKey);

            // Skip archetypes whose persisted state is already current. The segment SPIs are stable once allocated, so a steady-state checkpoint with no
            // spawns persists nothing — this is what makes it cheap enough to run at EVERY checkpoint (#395), not just at clean shutdown.
            //
            // The two index SPIs are part of the comparison, not written after it (#661). They used to be a bootstrap-dictionary write placed BELOW this
            // guard, so they were persisted only on a cycle where something ELSE changed. Benign while the index segment is allocated in the same open as the
            // cluster segment — the consolidation makes every archetype depend on it, and a pointer whose persistence is conditional on an unrelated field is
            // not a pointer you can build on.
            // The EntityMap's entry count first, on every cycle: a despawn changes it and nothing compared below, so behind the skip a run of despawns
            // never reached the meta chunk. FlushMeta writes only when the count moved, so a quiet cycle still writes nothing. The bucket count is not
            // this call's — splits persist it, under the split lock (#1205).
            anyUpdated |= state.EntityMap.FlushMeta(cs);

            // An archetype whose set, revision or stored names this open changes rides the schema commit with its whole row rewritten (design 07 §5.5), even
            // when every SPI matches: a metadata-only change moves no segment. Only inside the commit — the checkpoint hook never rewrites a row's set.
            ArchetypeSetMigrationPlan set = null;
            var rewriteSet = commitRows != null && _archetypeSetMigrations != null && _archetypeSetMigrations.TryGetValue(meta.ArchetypeId, out set)
                             && set.NewComponentNamesBufferId == 0;

            if (!rewriteSet && arch.EntityMapSPI == newEntityMapSpi && arch.ClusterSegmentSPI == newClusterSpi && arch.ClusterIndexSPI == newIndexSpi
                && arch.ClusterString64IndexSPI == newString64IndexSpi && arch.NextEntityKey == newNextKey)
            {
                continue;
            }

            if (rewriteSet)
            {
                RewriteArchetypeRowForSetChange(ref arch, meta, state, set, cs);
            }

            arch.EntityMapSPI = newEntityMapSpi;
            arch.ClusterSegmentSPI = newClusterSpi;
            arch.ClusterIndexSPI = newIndexSpi;
            arch.ClusterString64IndexSPI = newString64IndexSpi;
            arch.NextEntityKey = newNextKey;

            // Issue #230 Phase 3 Option B: nothing about the per-cell cluster index is persisted. All cell-level state is transient per Phase 1 Q2/Q6 and
            // rebuilt from cluster data at startup by RebuildCellState + RebuildClusterAabbs.

            if (commitRows != null)
            {
                commitRows.Add(CatalogPatch.ForRow(archetypesTable, persisted.ChunkId, in arch));
            }
            else
            {
                SystemCrud.Update(archetypesTable, persisted.ChunkId, ref arch, EpochManager, cs);
            }
            // refresh the cache so the next checkpoint's skip-check sees the persisted values (keyed by the durable name — after a rename PersistNewArchetypes
            // has already re-keyed this entry from PreviousName to meta.Name, so this hits the same slot)
            _persistedArchetypes[meta.Name] = (persisted.ChunkId, arch);
            anyUpdated = true;
        }

        return anyUpdated;
    }

    /// <summary>
    /// Increments the UserSchemaVersion counter in the bootstrap dictionary.
    /// Called after any user component schema change is persisted.
    /// </summary>
    private void IncrementUserSchemaVersion()
    {
        var currentVersion = MMF.Bootstrap.GetInt(BK_UserSchemaVersion);
        MMF.Bootstrap.SetInt(BK_UserSchemaVersion, currentVersion + 1);
        MMF.SaveBootstrap();
    }

    /// <summary>
    /// Records a schema change in the <see cref="SchemaHistoryR1"/> audit trail.
    /// Called during <see cref="RegisterComponentFromAccessor{T}"/> / <see cref="RegisterComponentByType"/> after schema persistence.
    /// </summary>
    private void RecordSchemaHistory(string componentName, SchemaDiff diff, MigrationResult? migrationResult, int fromRevision, int toRevision)
    {
        if (_schemaHistoryTable == null)
        {
            return;
        }

        var entry = BuildSchemaHistoryEntry(componentName, diff, migrationResult, fromRevision, toRevision);
        var cs = MMF.CreateChangeSet();
        SystemCrud.Create(_schemaHistoryTable, ref entry, EpochManager, cs);
        cs.SaveChanges();
    }

    /// <summary>The <see cref="SchemaHistoryR1"/> row a schema change journals, built without writing it.</summary>
    private static SchemaHistoryR1 BuildSchemaHistoryEntry(string componentName, SchemaDiff diff, MigrationResult? migrationResult, int fromRevision,
        int toRevision)
    {
        var added = 0;
        var removed = 0;
        var typeChanged = 0;

        if (diff != null)
        {
            foreach (var fc in diff.FieldChanges)
            {
                switch (fc.Kind)
                {
                    case FieldChangeKind.Added:
                        added++;
                        break;
                    case FieldChangeKind.Removed:
                        removed++;
                        break;
                    case FieldChangeKind.TypeChanged:
                    case FieldChangeKind.TypeWidened:
                        typeChanged++;
                        break;
                }
            }
        }

        var kind = diff != null && diff.HasBreakingChanges ? SchemaChangeKind.Migration : SchemaChangeKind.Compatible;

        var entry = new SchemaHistoryR1
        {
            Timestamp = DateTime.UtcNow.Ticks,
            ComponentName = (String64)componentName,
            FromRevision = fromRevision,
            ToRevision = toRevision,
            FieldsAdded = added,
            FieldsRemoved = removed,
            FieldsTypeChanged = typeChanged,
            EntitiesMigrated = migrationResult?.EntitiesMigrated ?? 0,
            ElapsedMilliseconds = (int)(migrationResult?.ElapsedMs ?? 0),
            Kind = kind,
        };

        return entry;
    }

    /// <summary>
    /// Journals a rename into the <see cref="SchemaHistoryR1"/> audit trail (#615, design D-4).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Call this at the moment the rename is carried forward on disk, and nowhere else.</b> That is the only instant at which both names are known: the
    /// runtime supplies the old one through <c>[Component(PreviousName=…)]</c> / <c>[Archetype(PreviousName=…)]</c>, the row is re-keyed to the new one, and the
    /// attribute is then expected to be deleted from source in a later release. After that the old name exists nowhere — not in the source, not in the
    /// database — while six-month-old profiling captures still refer to it. Recording here is what keeps every name-based bridge able to follow the rename
    /// instead of silently failing to match (§5.6).
    /// </para>
    /// <para>
    /// Emitted as a row of its own rather than folded into a field-change row, so a rename that coincides with a schema change produces one row of each and
    /// neither <see cref="SchemaChangeKind"/> becomes ambiguous. Repeated renames leave a chain the reader walks forward.
    /// </para>
    /// </remarks>
    /// <param name="previousName">The name the object carried before this open.</param>
    /// <param name="currentName">The name it carries now.</param>
    /// <param name="target">Whether a component or an archetype was renamed.</param>
    /// <param name="fromRevision">Revision of the persisted definition.</param>
    /// <param name="toRevision">Revision the runtime declares.</param>
    /// <param name="changeSet">
    /// The caller's change set, so the journal entry lands in the <b>same</b> save as the re-key it describes. Callers must pass one: a rename persisted
    /// without its journal entry is precisely the loss this record exists to prevent, and two separate saves leave a window where a crash produces exactly
    /// that — a row renamed on disk with nothing anywhere recording what it used to be called.
    /// </param>
    private void RecordSchemaRename(string previousName, string currentName, SchemaObjectKind target, int fromRevision, int toRevision, ChangeSet changeSet)
    {
        if (_schemaHistoryTable == null)
        {
            return;
        }

        var entry = new SchemaHistoryR1
        {
            Timestamp = DateTime.UtcNow.Ticks,
            ComponentName = (String64)currentName,
            PreviousName = (String64)previousName,
            Target = target,
            FromRevision = fromRevision,
            ToRevision = toRevision,
            Kind = SchemaChangeKind.Rename,
            // Field counters stay 0: a rename moves no fields. When a rename and a field change land in the same open they are two separate rows, and the
            // field counts belong to the other one.
        };

        // No SaveChanges here — the caller owns the change set and saves once, so the journal entry and the re-key commit together.
        SystemCrud.Create(_schemaHistoryTable, ref entry, EpochManager, changeSet);
    }

    /// <summary>
    /// Returns all schema history entries from the audit trail, ordered by primary key (chronological).
    /// </summary>
    [PublicAPI]
    public IReadOnlyList<SchemaHistoryR1> GetSchemaHistory()
    {
        if (_schemaHistoryTable == null)
        {
            return [];
        }

        using var guard = EpochGuard.Enter(EpochManager);
        var segment = _schemaHistoryTable.ComponentSegment;
        var capacity = segment.ChunkCapacity;
        var result = new List<SchemaHistoryR1>();

        for (var chunkId = 1; chunkId < capacity; chunkId++)
        {
            if (!segment.IsChunkAllocated(chunkId))
            {
                continue;
            }

            if (SystemCrud.Read(_schemaHistoryTable, chunkId, out SchemaHistoryR1 entry, EpochManager))
            {
                result.Add(entry);
            }
        }

        return result;
    }

    /// <summary>
    /// Non-generic entry point for registering a component when the type is only known at runtime — e.g. types discovered via reflection from a plugin or
    /// user-supplied schema DLL, as the Workbench does when loading <c>*.schema.dll</c> into a collectible AssemblyLoadContext.
    /// </summary>
    /// <remarks>
    /// Internally invokes the generic <see cref="RegisterComponentFromAccessor{T}"/> via <see cref="MethodInfo.MakeGenericMethod"/>.
    /// Any <see cref="TargetInvocationException"/> raised by reflection is unwrapped with <see cref="System.Runtime.ExceptionServices.ExceptionDispatchInfo"/>
    /// so callers observe the real underlying exception — e.g. <c>SchemaValidationException</c>, <c>SchemaDowngradeException</c>,
    /// <c>SchemaMigrationException</c> — with its original stack trace preserved.
    /// </remarks>
    /// <param name="componentType">
    /// A closed unmanaged value type tagged with <c>[Component]</c>. The <see langword="unmanaged"/> constraint from the generic overload is verified at
    /// runtime by the CLR when the method is specialized; non-blittable or reference-type inputs will throw from deep inside <see cref="MethodInfo.MakeGenericMethod"/>.
    /// </param>
    /// <param name="changeSet">Optional transactional change set. See <see cref="RegisterComponentFromAccessor{T}"/>.</param>
    /// <param name="schemaValidation">Schema validation policy (default: <see cref="SchemaValidationMode.Enforce"/>).</param>
    /// <returns>Forwarded from <see cref="RegisterComponentFromAccessor{T}"/> — <see langword="true"/> on success.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="componentType"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="componentType"/> is not a closed value type.</exception>
    /// <seealso cref="RegisterComponentFromAccessor{T}"/>
    [RequiresUnreferencedCode("Use RegisterComponentFromAccessor<T> for statically known components.")]
    public bool RegisterComponentByType(Type componentType, ChangeSet changeSet = null, SchemaValidationMode schemaValidation = SchemaValidationMode.Enforce)
    {
        ArgumentNullException.ThrowIfNull(componentType);
        if (!componentType.IsValueType || componentType.IsGenericTypeDefinition)
        {
            throw new ArgumentException($"Component type must be a closed unmanaged value type: {componentType.FullName}", nameof(componentType));
        }

        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            throw new NotSupportedException("RegisterComponentByType requires dynamic code. Use RegisterComponentFromAccessor<T>.");
        }

        var method = typeof(DatabaseEngine).GetMethod(nameof(RegisterComponentFromAccessor), BindingFlags.Instance | BindingFlags.Public)
            ?? throw new InvalidOperationException($"{nameof(RegisterComponentFromAccessor)} not found on DatabaseEngine.");
        var generic = method.MakeGenericMethod(componentType);
        try
        {
            return (bool)generic.Invoke(this, [changeSet, schemaValidation])!;
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            // Re-throw the underlying exception with its original stack trace so callers see
            // SchemaValidationException / SchemaDowngradeException directly, not wrapped.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            throw; // unreachable
        }
    }

    /// <summary>
    /// Registers component type <typeparamref name="T"/> with the engine: builds its schema definition from the component accessor, validates it against any
    /// persisted schema for the same component name, and creates or loads the backing <see cref="ComponentTable"/>.
    /// </summary>
    /// <remarks>
    /// When a persisted schema exists for this component, <paramref name="schemaValidation"/> governs how differences are reconciled. A Transient component may
    /// not declare a <c>ComponentCollection</c> field — that combination is rejected at registration.
    /// </remarks>
    /// <typeparam name="T">A closed unmanaged value type tagged with <c>[Component]</c>.</typeparam>
    /// <param name="changeSet">Optional change set to enlist the registration writes in.</param>
    /// <param name="schemaValidation">How a persisted schema is reconciled with the runtime type; default <see cref="SchemaValidationMode.Enforce"/>.</param>
    /// <returns><see langword="true"/> on success; <see langword="false"/> when the component definition could not be built.</returns>
    /// <exception cref="InvalidOperationException">A Transient component declares a <c>ComponentCollection</c> field.</exception>
    public bool RegisterComponentFromAccessor<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)] T>(
        ChangeSet changeSet = null, SchemaValidationMode schemaValidation = SchemaValidationMode.Enforce)
        where T : unmanaged
    {
        try
        {
            ComponentRegistrationProbe?.Invoke(typeof(T));
            return RegisterComponentFromAccessorCore<T>(changeSet, schemaValidation);
        }
        catch
        {
            // CS-04: an open that throws while it registers its components did not complete either. Left unmarked, its dispose ran the full close on a
            // half-registered engine — drains, final cycle, the clean flag — as if it had opened: a crash open's recovery that timed out on back-pressure
            // in a component table's lock-word reset then closed with a NullReferenceException in its cleanup drain.
            _archetypeInitIncomplete = true;
            throw;
        }
    }

    /// <summary>Test seam: runs as each component's registration starts, so a test can make an open fail there (CS-04).</summary>
    internal Action<Type> ComponentRegistrationProbe { get; set; }

    /// <summary>Whether this engine's dispose will close it as a crash, its open not completed (CS-04; tests).</summary>
    internal bool OpenIncompleteForTests => OpenIncomplete;

    /// <summary>The body of <see cref="RegisterComponentFromAccessor{T}"/>.</summary>
    private bool RegisterComponentFromAccessorCore<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)] T>(
        ChangeSet changeSet, SchemaValidationMode schemaValidation) where T : unmanaged
    {
        // Track this component Type for the registry lifecycle pairing in Dispose. Adding even on early-return / failure branches below is safe:
        // UnregisterEngineUse is idempotent on Types it doesn't know about, and any Type the engine touched MAY have ended up in
        // `ArchetypeRegistry.ComponentTypeIds` via the static-constructor + `DeclareComponent` cascade before this method's body inspected anything.
        _registeredComponentTypes.Add(typeof(T));

        // Look up persisted fields for the resolver (keyed by component schema name)
        FieldIdResolver resolver = null;
        var componentAttr = typeof(T).GetCustomAttribute<ComponentAttribute>();
        var schemaName = componentAttr?.Name ?? typeof(T).Name;

        // Component rename hatch (#514 D4 — symmetric with the archetype hatch): when the current schema name isn't persisted but the declared
        // [Component(PreviousName=...)] is, the database was created under the old name. Match that row, load its data (segment SPIs and the (routingId, slot)
        // WAL wire are both name-independent), and carry the name forward below so the next reopen matches by Name directly.
        var previousName = componentAttr?.PreviousName;
        var persistedKey = schemaName;
        if (previousName != null && _persistedComponents != null
            && !_persistedComponents.ContainsKey(schemaName) && _persistedComponents.ContainsKey(previousName))
        {
            persistedKey = previousName;
        }

        FieldR1[] persistedFields = null;
        if (_persistedFieldsByComponent != null && _persistedFieldsByComponent.TryGetValue(persistedKey, out persistedFields))
        {
            resolver = new FieldIdResolver(persistedFields);
        }

        var definition = DBD.CreateFromAccessor<T>(resolver);
        if (definition == null)
        {
            return false;
        }

        // StorageMode is fixed by the [Component] attribute for a given (name, revision) — there is no per-registration override. Changing how a component is
        // stored requires a new [Component] revision. See rules/ecs.md; the reopen path below rejects a same-revision mode change.
        var storageMode = definition.StorageMode;

        // Transient ComponentCollection is not supported (out of scope; its buffers live in a persistent VSBS while the component is heap-volatile, which would
        // orphan them on restart). Fail fast at registration rather than leaking silently. Versioned and SingleVersion ComponentCollection are supported.
        if (storageMode == StorageMode.Transient)
        {
            foreach (var field in definition.FieldsByName.Values)
            {
                if (field.Type == FieldType.Collection)
                {
                    throw new InvalidOperationException(
                        $"Component '{definition.Name}' is Transient but declares a ComponentCollection field '{field.Name}'. " +
                        "ComponentCollection is only supported on Versioned and SingleVersion components.");
                }
            }
        }

        ComponentTable componentTable;

        if (_persistedComponents != null && _persistedComponents.TryGetValue(persistedKey, out var persisted))
        {
            // #1485: an exact open (a drill, a restore's settle) refuses any difference before the fork, the migration or a catalog write below. An
            // ordinary one keeps the manifest naming the build that writes the database, first, so a migration staged below reads its row as now.
            if (ExactSchema)
            {
                ThrowIfComponentNotExact(schemaName, persistedKey, persisted.Comp, persistedFields, resolver, definition);
            }
            else
            {
                var chunkId = persisted.ChunkId;
                NoteDeclaringAssembly(definition.POCOType.Assembly, persisted.Comp.AssemblyId, id => RepointComponentAssembly(persistedKey, chunkId, id));
            }

            // Schema validation: compare persisted vs runtime before loading data
            SchemaDiff diff = null;
            MigrationResult? migrationResult = null;
            HashSet<int> newIndexFieldIds = null;

            if (persistedFields != null)
            {
                // Guard: refuse to open a database written by a newer application version
                var targetRevision = componentAttr?.Revision ?? 1;
                var persistedRevision = persisted.Comp.SchemaRevision;
                if (persistedRevision > targetRevision)
                {
                    throw new SchemaDowngradeException(schemaName, persistedRevision, targetRevision);
                }

                diff = SchemaValidator.ComputeDiff(schemaName, persistedFields, persisted.Comp, definition,
                    resolver.Renames ?? (IReadOnlyList<(string, string, int)>)[]);

                // Q4 (impl/1418 §3.6): a layout change makes the records written from here on unreplayable onto an image from before it. The timeline
                // forks before the first byte of the change is written, so no restore replays across it.
                if (!diff.IsIdentical)
                {
                    ForkTimeline(TimelineReason.SchemaChange);
                }

                if (diff.HasBreakingChanges && schemaValidation != SchemaValidationMode.Skip)
                {

                    // Backward compat: databases created before schema migration have SchemaRevision=0.
                    // Try the persisted value first, then fall back to searching the registry.
                    var chain = _migrationRegistry?.GetChain(schemaName, persistedRevision, targetRevision);
                    if (chain == null && persistedRevision == 0 && _migrationRegistry != null)
                    {
                        // Legacy database: SchemaRevision was auto-incremented, not attribute-based.
                        // Scan for a viable chain by trying common starting revisions.
                        chain = _migrationRegistry.GetChain(schemaName, 1, targetRevision);
                    }

                    if (chain == null)
                    {
                        throw new SchemaValidationException(diff);
                    }

                    Logger?.LogInformation(
                        "Breaking schema change for '{Name}': {Summary}. Migration chain registered ({StepCount} step(s))",
                        schemaName, diff.Summary, chain.Value.StepCount);

                    // The chain's functions read and write raw component bytes: types whose sizes are not the stored and the declared layout's would run off
                    // the end of a slot, or of the replay's scratch, with no error.
                    ThrowIfMigrationChainDoesNotFit(schemaName, chain.Value, persisted.Comp.CompSize, definition.ComponentStorageSize);
                    ThrowIfMigrationChangesStorageMode(schemaName, (StorageMode)persisted.Comp.StorageMode, definition.StorageMode);

                    // A SingleVersion component's bytes live only in its archetype's cluster slots: its ComponentTable segments are empty and it has no
                    // revision segment to load, so there is nothing for the segment migration to move. The cluster pass runs the chain over every slot
                    // instead (CopyPreMigrationSlot), exactly as it replays a field map for a compatible change (#671).
                    var chainText = TextMigrationFor(definition);
                    migrationResult = definition.StorageMode == StorageMode.SingleVersion
                        ? new MigrationResult
                        {
                            NewComponentSPI = persisted.Comp.ComponentSPI,
                            NewVersionSPI = persisted.Comp.VersionSPI,
                            Chain = chain.Value,
                            OldCompSize = persisted.Comp.CompSize,
                            Text = chainText,
                        }
                        : SchemaEvolutionEngine.MigrateWithFunction(
                            MMF, EpochManager, diff, persistedFields, persisted.Comp, definition, chain.Value, Logger, RaiseMigrationProgress, chainText);
                }

                // A stride change that no field-level diff can see. `SchemaDiff` compares names, types, offsets and sizes; the per-instance STRIDE is none of
                // those, so a component whose padding changed — the whole of #816, where storage went from the field extent to sizeof(T) — reports Identical
                // and skips every branch below, including the stride-migration check inside them. The cluster segment is then reopened at the new geometry and
                // every row after the first is read at the wrong offset, silently. Refuse instead: pre-alpha, recreating the database is the accepted remedy,
                // and it is the same trade SCHEMA-05 already makes for the engine's own system components.
                // CompSize, not the total stride: the overhead term moves whenever the storage mode does (a SingleVersion component carries an inline entityPK
                // that a Versioned one does not), and that is a different change with its own, more specific error further down.
                if (diff.IsIdentical && persisted.Comp.CompSize != definition.ComponentStorageSize)
                {
                    throw new InvalidOperationException(
                        $"Component '{schemaName}' is stored at {persisted.Comp.CompSize} bytes per instance but this build lays it out at "
                      + $"{definition.ComponentStorageSize}, with no field-level change to migrate through. This is a padding-only layout change "
                      + $"(see #816 / rule SCHEMA-06): declare [StructLayout(LayoutKind.Sequential, Pack = 4)] on the struct to restore the stored stride, "
                      + $"or recreate the database.");
                }

                if (!diff.IsIdentical)
                {
                    switch (diff.Level)
                    {
                        case CompatibilityLevel.CompatibleWidening:
                            Logger?.LogWarning("Schema widening for '{Name}': {Summary}", schemaName, diff.Summary);
                            break;
                        case CompatibilityLevel.Breaking:
                            // Already handled above via migration function
                            break;
                        case >= CompatibilityLevel.Compatible:
                            Logger?.LogInformation("Schema evolution for '{Name}': {Summary}", schemaName, diff.Summary);
                            break;
                        case CompatibilityLevel.InformationOnly:
                            Logger?.LogInformation("Schema renames for '{Name}': {Summary}", schemaName, diff.Summary);
                            break;
                    }

                    // For compatible changes (non-breaking), use the field-map migration path
                    if (!diff.HasBreakingChanges)
                    {
                        var oldStride = persisted.Comp.CompSize + persisted.Comp.CompOverhead;
                        var newStride = definition.ComponentStorageTotalSize;

                        if (SchemaEvolutionEngine.NeedsMigration(diff, oldStride, newStride))
                        {
                            ThrowIfMigrationChangesStorageMode(schemaName, (StorageMode)persisted.Comp.StorageMode, definition.StorageMode);

                            // A SingleVersion component keeps its bytes ONLY in its archetype's cluster slot — its ComponentSegment is never populated, and
                            // every archetype is cluster-backed since #629. Running the ComponentTable migration would load that empty segment at the old
                            // stride and fail with a storage error that says nothing about the real problem. There is nothing for it to move, so skip it and
                            // publish just the remap: CapturePreMigrationCluster reads the old cluster at its own geometry and CopyPreMigrationSlot replays
                            // this field map slot by slot (#671). The component's own segments are untouched, so their SPIs carry over unchanged.
                            if (definition.StorageMode == StorageMode.SingleVersion)
                            {
                                migrationResult = new MigrationResult
                                {
                                    NewComponentSPI = persisted.Comp.ComponentSPI,
                                    NewVersionSPI = persisted.Comp.VersionSPI,
                                    FieldMap = SchemaEvolutionEngine.BuildFieldMap(persistedFields, definition),
                                    OldCompSize = persisted.Comp.CompSize,
                                    Text = TextMigrationFor(definition),
                                };
                            }
                            else
                            {
                                migrationResult = SchemaEvolutionEngine.Migrate(MMF, EpochManager, diff, persistedFields, persisted.Comp, definition, Logger,
                                    RaiseMigrationProgress, TextMigrationFor(definition));
                            }
                        }
                    }

                    newIndexFieldIds = SchemaEvolutionEngine.GetNewIndexFieldIds(diff);
                }
            }

            // Transient: data doesn't survive restart — create fresh empty table, skip schema evolution
            var persistedModeByte = persisted.Comp.StorageMode;
            if (persistedModeByte > (byte)StorageMode.Transient)
            {
                throw new InvalidOperationException(
                    $"Invalid StorageMode byte {persistedModeByte} for component '{schemaName}'. Expected 0 (Versioned), 1 (SingleVersion), or 2 (Transient).");
            }
            var persistedMode = (StorageMode)persistedModeByte;

            // StorageMode is fixed for a given (component name, revision). A same-revision mode change would silently reinterpret persisted data under a
            // different storage discipline (e.g. Versioned revision chains read as SingleVersion in-place) — reject it loudly. Changing how a component is
            // stored requires a new [Component] revision (which routes through the schema-evolution path above). See rules/ecs.md ARCH-01.
            if (definition.Revision == persisted.Comp.SchemaRevision && definition.StorageMode != persistedMode)
            {
                throw new InvalidOperationException(
                    $"Component '{schemaName}' revision {definition.Revision} is persisted as StorageMode.{persistedMode} but the code now declares "
                    + $"StorageMode.{definition.StorageMode}. StorageMode is fixed for a given (component, revision) — increase the [Component] revision "
                    + "to change how the component is stored.");
            }

            if (persistedMode == StorageMode.Transient)
            {
                componentTable = new ComponentTable(this, definition, this, StorageMode.Transient);
            }
            else
            {
                // Load path: use migration constructor if migration ran, otherwise standard load from persisted SPIs
                var migrationChangeSet = (migrationResult.HasValue || newIndexFieldIds != null) ? MMF.CreateChangeSet() : null;

                // The migration constructor adopts segments the migration just built, and is Versioned-only by construction. A SingleVersion migration builds
                // none — its bytes move cluster-to-cluster later (#671), so its result carries only the field map and the segments are the persisted ones.
                // Discriminate on the segment, not on HasValue, or SV takes a constructor that asserts its own storage mode away.
                if (migrationResult.HasValue && migrationResult.Value.NewComponentSegment != null)
                {
                    componentTable = new ComponentTable(this, definition, this, migrationResult.Value.NewComponentSegment, migrationResult.Value.NewRevisionSegment,
                        newIndexFieldIds: newIndexFieldIds, changeSet: migrationChangeSet, restoreCollectionInfo: true);
                }
                else
                {
                    componentTable = new ComponentTable(this, definition, this, persisted.Comp.ComponentSPI, persisted.Comp.VersionSPI,
                        storageMode: persistedMode, newIndexFieldIds: newIndexFieldIds,
                        changeSet: migrationChangeSet, restoreCollectionInfo: true);
                }

                // Spatial metadata is derived from the schema attribute, not reloaded: the segments a spatial component used to persist were the entity
                // R-Tree's, and it no longer exists (#872 step 13). The load constructor builds SpatialIndex the same way the create constructor does.
                if (definition.SpatialField != null)
                {
                    componentTable.BuildSpatialIndex();
                }

                // A newly declared index starts empty. The per-archetype trees are repopulated in InitializeArchetypes, which is the only place that knows
                // which archetypes hold this component and has their cluster data to scan.
                if (newIndexFieldIds != null)
                {
                    (_componentsWithNewIndexes ??= []).Add(schemaName);
                    migrationChangeSet?.SaveChanges();
                    MMF.FlushToDisk();
                }
            }

            // Track migrated components so InitializeArchetypes can invalidate stale EntityMaps
            if (migrationResult.HasValue)
            {
                _migratedComponents ??= [];
                _migratedComponents[schemaName] = migrationResult.Value;
            }

            // Persist schema changes if the resolver detected changes, migration ran, or an index was added or changed kind. The last is what an index-only
            // change is: no field moved, so neither of the first two fires, and the catalog kept the old flags — every later open saw the change again and
            // rebuilt the trees again, and the integrity check read the kind the trees no longer had (IX-09).
            if (migrationResult.HasValue)
            {
                // A layout change commits with the rest of the migration, in one meta flip (SCHEMA-09): until then the catalog must still describe the
                // pre-migration image, which is what the WAL window and the old segments are in.
                StageMigratedComponentRow(persisted.ChunkId, schemaName, definition, migrationResult.Value, diff, persisted.Comp.SchemaRevision);
            }
            else if ((resolver != null && resolver.HasChanges) || newIndexFieldIds != null)
            {
                PersistSchemaChanges(persisted.ChunkId, definition);
                IncrementUserSchemaVersion();

                // Record in schema history audit trail
                RecordSchemaHistory(schemaName, diff, null, persisted.Comp.SchemaRevision, definition.Revision);
            }

            // Carry the rename forward (#514 D4): the row was matched under the previous name — re-stamp ComponentR1.Name to the current name on disk and
            // re-key the caches, so the next reopen matches by Name directly and [Component(PreviousName=...)] can be dropped in a later release. Fields,
            // SPIs and data untouched.
            if (persistedKey != schemaName)
            {
                // The re-key and its journal entry share one change set and one save (#615): persisting the new name without the record of the old one is the
                // exact loss this feature exists to prevent, so the two must not be separately durable.
                var renameCs = MMF.CreateChangeSet();
                PersistComponentName(persisted.ChunkId, schemaName, renameCs);

                // This block runs exactly once per rename — the next reopen matches by Name and never reaches here — so the trail gets one row per hop with no
                // extra bookkeeping.
                RecordSchemaRename(persistedKey, schemaName, SchemaObjectKind.Component, persisted.Comp.SchemaRevision, definition.Revision, renameCs);
                renameCs.SaveChanges();

                if (_persistedComponents.Remove(persistedKey, out var movedComp))
                {
                    movedComp.Comp.Name = (String64)schemaName;
                    _persistedComponents[schemaName] = movedComp;
                }
                if (_persistedFieldsByComponent!.Remove(persistedKey, out var movedFields))
                {
                    _persistedFieldsByComponent[schemaName] = movedFields;
                }
            }
        }
        else
        {
            // Create path: use the provided ChangeSet, or create a new one for standalone registration. A component new to an existing database is a
            // schema change (Q4): the timeline forks before its table is written. An exact open refuses it instead (#1485).
            if (_componentsTable != null && !MMF.IsDatabaseFileCreating)
            {
                if (ExactSchema)
                {
                    throw new SchemaMismatchException($"Component '{schemaName}'", [definition.POCOType.Assembly == typeof(DatabaseEngine).Assembly
                        ? "the database holds no such engine catalog: this open would create it (a realm or setting the database does not have)"
                        : "the database holds no such component: this build adds it"]);
                }

                ForkTimeline(TimelineReason.SchemaChange);
            }

            var cs = changeSet ?? MMF.CreateChangeSet();
            componentTable = new ComponentTable(this, definition, this, storageMode, changeSet: cs);

            // Save metadata for future reload (skip during initial CreateSystemSchemaR1)
            if (_componentsTable != null)
            {
                var saved = SaveInSystemSchema(componentTable);

                cs.SaveChanges();
                MMF.FlushToDisk();

                // Populate persisted dictionaries so schema commands work on first-run databases
                _persistedComponents ??= new Dictionary<string, (int, ComponentR1)>();
                _persistedFieldsByComponent ??= new Dictionary<string, FieldR1[]>();
                _persistedComponents[schemaName] = (saved.ChunkId, saved.Comp);
                _persistedFieldsByComponent[schemaName] = saved.Fields;
            }
        }

        _componentTableByType.TryAdd(typeof(T), componentTable);

        // Assign a stable WAL type ID derived from the component segment's persistent root page index.
        // Transient components have no persistent segments and no WAL involvement.
        if (storageMode != StorageMode.Transient)
        {
            var walTypeId = (ushort)componentTable.ComponentSegment.RootPageIndex;
            componentTable.WalTypeId = walTypeId;
            _componentTableByWalTypeId.TryAdd(walTypeId, componentTable);
        }

        return true;
    }

    /// <summary>
    /// Registers a strongly-typed migration function that transforms component data from <typeparamref name="TOld"/> to <typeparamref name="TNew"/>.
    /// Both types must have [Component] attributes with the same Name but different Revisions.
    /// Must be called before <see cref="RegisterComponentFromAccessor{T}"/> / <see cref="RegisterComponentByType"/> for the target component.
    /// </summary>
    public void RegisterMigration<TOld, TNew>(MigrationFunc<TOld, TNew> func) where TOld : unmanaged where TNew : unmanaged
    {
        _migrationRegistry ??= new MigrationRegistry();
        _migrationRegistry.Register(func);
    }

    /// <summary>
    /// Registers a migration function that can read the old value's texts and set the new value's through its <see cref="MigrationContext"/>: what a new
    /// revision with a <c>String1024</c> field needs to give it a text (#1094). Otherwise as <see cref="RegisterMigration{TOld, TNew}(MigrationFunc{TOld,
    /// TNew})"/>.
    /// </summary>
    public void RegisterMigration<TOld, TNew>(ContextMigrationFunc<TOld, TNew> func) where TOld : unmanaged where TNew : unmanaged
    {
        _migrationRegistry ??= new MigrationRegistry();
        _migrationRegistry.Register(func);
    }

    /// <summary>
    /// Registers a byte-level migration function for scenarios where the old struct type is no longer available in code.
    /// Must be called before <see cref="RegisterComponentFromAccessor{T}"/> / <see cref="RegisterComponentByType"/> for the target component.
    /// </summary>
    public void RegisterByteMigration(string componentName, int fromRevision, int toRevision, int oldSize, int newSize, ByteMigrationFunc func)
    {
        _migrationRegistry ??= new MigrationRegistry();
        _migrationRegistry.RegisterByte(componentName, fromRevision, toRevision, oldSize, newSize, func);
    }

    /// <summary>Returns the <see cref="ComponentTable"/> registered for <typeparamref name="T"/>, or <see langword="null"/> if none is registered.</summary>
    /// <typeparam name="T">The registered unmanaged component type.</typeparam>
    public ComponentTable GetComponentTable<T>() where T : unmanaged => GetComponentTable(typeof(T));

    /// <summary>Returns the <see cref="ComponentTable"/> registered for <paramref name="type"/>, or <see langword="null"/> if it is not registered.</summary>
    /// <param name="type">The registered component type.</param>
    public ComponentTable GetComponentTable(Type type) => _componentTableByType.GetValueOrDefault(type);

    /// <summary>
    /// Looks up a <see cref="ComponentTable"/> by its WAL type ID (derived from <see cref="LogicalSegment{PersistentStore}.RootPageIndex"/>).
    /// Returns null if the type ID is unknown.
    /// </summary>
    internal ComponentTable GetComponentTableByWalTypeId(ushort id) => _componentTableByWalTypeId.GetValueOrDefault(id);

    /// <summary>
    /// Converts a WAL value of <paramref name="table"/>'s component from the layout this open migrated from to the table's (#1469). The WAL window is in the
    /// committed catalog's revision (SCHEMA-09), and the catalog changes only at the migration's commit, so "migrated this open" is exactly "the window holds
    /// the old layout".
    /// </summary>
    internal byte[] MigrateWalPayload(ComponentTable table, byte[] payload)
        => _migratedComponents != null && _migratedComponents.TryGetValue(table.Definition.Name, out var migration)
            ? SchemaEvolutionEngine.MigrateWalPayload(migration, payload, table.Definition.ComponentStorageSize, table.Definition.Name)
            : payload;

    /// <summary>Whether this open migrated <paramref name="table"/>'s component, i.e. its WAL values are in the pre-migration layout.</summary>
    internal bool IsMigratedThisOpen(ComponentTable table)
        => table != null && _migratedComponents != null && _migratedComponents.ContainsKey(table.Definition.Name);

    internal bool HasComponentMigrations => _migratedComponents is { Count: > 0 };

    /// <summary>
    /// Find a ComponentTable by the component's schema name (from [Component] attribute).
    /// Used as a fallback when the CLR type doesn't match (schema evolution: V1 type → V2 table).
    /// </summary>
    internal ComponentTable FindComponentTableBySchemaName(Type compType)
    {
        var attr = compType.GetCustomAttribute<ComponentAttribute>();
        if (attr == null)
        {
            return null;
        }
        foreach (var ct in _componentTableByType.Values)
        {
            if (ct.Definition.Name == attr.Name)
            {
                return ct;
            }
        }
        return null;
    }

    /// <summary>
    /// Initialize ECS archetype storage. For each registered archetype, allocates a per-archetype RawValueHashMap and connects component slots to their
    /// ComponentTables. Must be called after all components are registered.
    /// </summary>
    public void InitializeArchetypes()
    {
        // Cleared only by a run that returns: one that throws leaves the engine half-built, and DisposeCore then closes it as a crash (#1147).
        _archetypeInitIncomplete = true;

        // A repeat call (#790) rebuilds _archetypeStates from scratch: until it completes, a checkpoint must not persist the half-built table's segment
        // pointers. The crash path re-arms before its seal and the end of the core arms it for steady state.
        _archetypeSpiPersistArmed = false;
        try
        {
            InitializeArchetypesCore();
            EndOpenPhases();
        }
        finally
        {
            // The summary describes the file only as the last close left it: nothing after this open may use it, whether the open completed or not.
            MMF.ReleaseChunkSummary();
            _crashChainHeads = null;    // the reservation drops it; an open that never reached it must not keep every root
            _crashRecordRoots = null;
        }

        _archetypeInitIncomplete = false;

        // #1485: the manifest takes the build this open registered only now that nothing refused it (a refused open leaves it, and the timeline, as found).
        ApplyPendingDeclaringAssemblies();
        _openCompleted = true;
        StartBackupScheduler();
        try
        {
            StartEnvironmentPageTrace();
        }
        catch (Exception e)
        {
            LogPageTraceStartFailed(e);   // a diagnostic must not fail the open
        }

        // A crash open that sealed cleared it; one that did not recover (nothing in the window) clears it here (CK-08).
        if (CheckpointManager != null)
        {
            CheckpointManager.RecoveryInProgress = false;
        }

        // From here a freed revision or content chunk waits for a checkpoint before reuse (#1251) — a crash open turned it on at its replay.
        EnableFreeQuarantine();

        // The open the marker guards has completed: from here a crash is an ordinary one, whose recovery may replace a torn segment (CS-04). Set at the
        // start of the open (BeginOpenAfterCleanClose) and cleared only now, so an open that dies before this point leaves it for the next one.
        if ((_cleanShutdownAtOpen || _failedOpenAtOpen) && !_failedOpenCleared)
        {
            DurabilityWatermarks.ClearFailedOpen(MMF);
            _failedOpenCleared = true;
        }
    }

    /// <summary>Whether this session cleared the failed-open marker its open set (once, at the first completed <see cref="InitializeArchetypes"/>).</summary>
    private bool _failedOpenCleared;

    /// <summary>
    /// Whether this open's segment loads may replace a segment that fails to load with a fresh one for WAL replay to refill (RB-01, #395): only after an
    /// unclean close, and not when the last session was an open that failed after a clean close (#1147). After a clean close the WAL holds nothing to
    /// refill it from — which is also true of a repair's forced recovery open (<see cref="DatabaseEngineOptions.ForceCrashRecoveryAtOpen"/>): it takes
    /// the crash path to rebuild derived structures, and must not empty a damaged segment on the way.
    /// </summary>
    internal bool TolerateTornSegmentsAtOpen => CrashRecoveryAtOpen && !_cleanShutdownAtOpen && !_failedOpenAtOpen && _walSegmentsAtOpen;

    // Whether the open found WAL segments: a damaged segment is replaced only where a log can refill it. Forced open over a bundle with no wal/, a
    // replaced segment had nothing to refill it, and a no-op repair became data loss (#1179).
    private bool _walSegmentsAtOpen;

    /// <summary>
    /// Whether the last session was an open after a clean close that never completed (<see cref="DurabilityWatermarks.BeginOpenAfterCleanClose"/>).
    /// </summary>
    private bool _failedOpenAtOpen;

    /// <summary>Test read of the clean-shutdown flag this open found (the on-disk flag is cleared in the constructor, before a test could read it).</summary>
    internal bool CleanShutdownAtOpenForTest => _cleanShutdownAtOpen;

    /// <summary>
    /// Set while <see cref="InitializeArchetypes"/> runs and left set when it throws. <see cref="DisposeCore"/> then skips every final-persistence step, as
    /// a crash would (#1147).
    /// </summary>
    /// <remarks>
    /// A failed open is disposed by its host (<c>TyphonBuilderExtensions</c>, <c>DatabaseEngine.Open</c>), and a full close from there persisted the
    /// archetype table as far as the open had built it: an archetype whose cluster state was never built was written with no cluster segment, orphaning
    /// every entity it held, and the clean flag then told the next open to trust that. Skipping the persistence leaves the flag cleared (CS-02 cleared it
    /// at open), so the next open recovers from the log instead.
    /// </remarks>
    private bool _archetypeInitIncomplete;

    /// <summary>
    /// Test seam (#1147): invoked by <see cref="InitializeArchetypes"/> for each archetype after its entity map is set up and before its cluster state is
    /// built, so a fixture can fail an open at the point that leaves an archetype half-built. Null in production: one null check per archetype per open.
    /// </summary>
    internal Action<ushort> ArchetypeClusterInitProbe { get; set; }

    private void InitializeArchetypesCore()
    {
        ArchetypeRegistry.Freeze(_archetypeContext);
        _ownArchetypes = ArchetypeRegistry.GetArchetypesFor(_archetypeContext);

        // CK-08: a crash open's passes start here — the entity-map and HEAD rebuilds before the replay. The manager's creation set it for the first call;
        // a repeat InitializeArchetypes (#790) recovers again and sets it again.
        if (CrashRecoveryAtOpen && CheckpointManager != null)
        {
            CheckpointManager.RecoveryInProgress = true;
        }

        // Open-time latency instrumentation (#diagnose-open): the three reopen rebuilds below are O(entities) and run on
        // EVERY open (their state is intentionally not persisted — ADR-045). Accumulate per-phase elapsed across the
        // per-archetype loop and log one summary at the end, so a slow open shows exactly where the time went. The
        // Stopwatch.GetTimestamp() reads are ~nanoseconds — negligible against the work they bracket.
        var initStart = Stopwatch.GetTimestamp();
        BeginOpenPhases("Archetypes");
        long cellStateTicks = 0;
        long clusterAabbTicks = 0;
        long versionedHeadTicks = 0;

        // Clean-shutdown HEAD fast path (see _headsTrusted field docs): trust the persisted cluster-slot HEADs — and so
        // skip the O(entities) RebuildVersionedHeadFromChain below — iff the last close set the clean-shutdown flag AND no
        // component migrated this session (a migration changes cluster layout, so those HEADs must be rebuilt). The flag
        // is independent of CheckpointLSN, so a bulk-generated DB (CheckpointLSN == 0) is trusted too. The on-disk flag was
        // already cleared in the ctor, before registration could mutate anything (CS-02, #583); this reads the value captured there.
        LastOpenVersionedHeadRebuildCount = 0;
        LastOpenVersionedHeadRebuildSkips = default;
        LastOpenClusterIndexRebuildCount = 0;
        LastOpenIndexRebuild = null;
        LastOpenRebuildPlacementMap = null;
        LastOpenMigrationOrphanChainEntities = 0;
        _lastOpenArchetypeSetMigrations = null;
        _refusedArchetypeSetChanges = null;
        // A forced open trusts nothing it is asked to rebuild: a repair that skipped the HEADs said it had rebuilt every derived structure (#1179, CS-03).
        _headsTrusted = _cleanShutdownAtOpen && !ForcedCrashRecoveryAtOpen
            && (_migratedComponents == null || _migratedComponents.Count == 0);
        LogVersionedHeadReopenDecision(_headsTrusted, _cleanShutdownAtOpen, _checkpointLsnAtOpen);
        LogWalWatermarksSnapshot("open", _checkpointLsnAtOpen);

        // Construct the engine-wide spatial grid. A grid is only required when at least one cluster-eligible archetype has a spatial component (checked
        // per-archetype below). The config is persisted so a generic opener (e.g. the Workbench) that never calls ConfigureSpatialGrid can still reconstruct
        // the grid and fully initialize the cluster-spatial archetypes — otherwise their cluster / entity-map segments stay unattributed in introspection.
        // Realms (C1): realm 0 comes from ConfigureSpatialGrid, from a Realms.Register(0, …), or — for a generic opener — from the persisted realm-0
        // record; every other realm from its registration. The table is sized by ConfigureRealms (one realm without it).
        // A fresh table on every call: a repeat InitializeArchetypes (#790) rebuilds realms from the registry and the catalog, as it rebuilt the grid.
        _realms = null;
        var pendingRealms = MergeRealmCatalog(_realmRegistry?.Pending, out var realmsToPersist);
        RealmConfig realm0 = null;
        if (_pendingGridConfig.HasValue)
        {
            realm0 = RealmConfig.SimulatedAlways(_pendingGridConfig.Value);
        }
        else if (pendingRealms != null && pendingRealms.TryGetValue(RealmId.Default.Value, out var registered0))
        {
            realm0 = registered0;
        }

        if (realm0 != null || pendingRealms is { Count: > 0 })
        {
            _realms = new RealmTable(_maxRealms);
            foreach (var (id, config) in pendingRealms ?? new Dictionary<ushort, RealmConfig>())
            {
                if (id != RealmId.Default.Value)
                {
                    _realms.Register(new RealmId(id), new SpatialGrid(config.Grid), config);
                }
            }
        }

        if (realm0 != null)
        {
            var gridConfig = realm0.Grid;
            _realms.Register(RealmId.Default, new SpatialGrid(gridConfig), realm0);
            _pendingGridConfig = null;

            // Rewrite whenever the stored record is absent OR the wrong width. A pre-#872 database holds a six-value record; an app that calls
            // ConfigureSpatialGrid itself opens fine either way, so a plain ContainsKey check would leave that record in place forever and let the loud
            // rejection in TryLoadSpatialGridConfig land later on some OTHER tool — the Workbench, or `typhon check` — which did nothing wrong. The break
            // belongs at the first open by a build that understands the new shape.
            if (!MMF.Bootstrap.TryGet(BK_SpatialGridConfig, out var stored) || stored.IntCount != SpatialGridConfigIntCount)
            {
                // #1485: an exact open writes no setting the database does not hold.
                if (ExactSchema)
                {
                    throw new SchemaMismatchException("The spatial grid",
                        ["the database holds no grid configuration this open could match: it would write one"]);
                }

                SaveSpatialGridConfig(gridConfig);
            }
            else if (ExactSchema && TryLoadSpatialGridConfig(out var storedGrid) && !storedGrid.Equals(gridConfig))
            {
                throw new SchemaMismatchException("The spatial grid", ["the configuration this open declares is not the one the database holds"]);
            }
        }
        else if (TryLoadSpatialGridConfig(out var persistedGridConfig))
        {
            _realms ??= new RealmTable(_maxRealms);
            _realms.Register(RealmId.Default, new SpatialGrid(persistedGridConfig), RealmConfig.SimulatedAlways(persistedGridConfig));
        }

        // Ensure ArchetypeR1 is registered in this session. On a new database CreateSystemSchemaR1 already registered it; on reopen LoadSystemSchemaR1 stops
        // after ComponentR1 + SchemaHistoryR1 (ArchetypeR1 is treated as a regular user-visible system component), so we pick it up here via the standard
        // registration path — which reuses the persisted SPIs via _persistedComponents.
        if (GetComponentTable<ArchetypeR1>() == null)
        {
            RegisterComponentFromAccessor<ArchetypeR1>();
        }

        // The archetype rows of a committed migration an earlier session did not finish writing (SCHEMA-09), before anything reads them.
        ApplyCommittedSchemaIntentToArchetypes();

        // Load persisted archetype schemas for validation (keyed by name — reopen re-match is by name)
        _persistedArchetypes ??= new Dictionary<string, (int, ArchetypeR1)>();
        LoadPersistedArchetypes();
        AfterPersistedArchetypesLoadedForTest?.Invoke();

        // Allocate per-engine state array indexed by per-process catalog id, plus the per-DB routing tables. Fixed sizing (RoutingTableSize) so a concurrent
        // registration in a peer engine can never overflow these — removes Face A's IndexOutOfRange sizing coupling.
        _archetypeStates = new ArchetypeEngineState[RoutingTableSize];
        // Allocated ONCE per engine and deliberately not reallocated here: membership registries must outlive a repeat InitializeArchetypes, or
        // every view already subscribed keeps a reference to an orphan whose structural epoch stops moving and silently reports "nothing changed"
        // for the rest of its life (#790).
        _membershipByCatalog ??= new ArchetypeMembershipRegistry[RoutingTableSize];
        _metaByRouting = new ArchetypeMetadata[RoutingTableSize];
        _stateByRouting = new ArchetypeEngineState[RoutingTableSize];
        _routingByCatalog = new ushort[RoutingTableSize];
        Array.Fill(_routingByCatalog, NoRoutingId);

        // Resume the routing-id counter above the max already persisted, so archetypes new since the last open get fresh, non-colliding ids while existing
        // ones keep the routing id embedded in their on-disk EntityIds. Routing id 0 is RESERVED (mirrors the legacy author-set ArchetypeId invariant): an
        // all-zero EntityId must remain uniquely EntityId.Null, and engine code uses `entityId.ArchetypeId == 0` as a null/invalid sentinel. So ids start at 1.
        _nextRoutingId = 1;
        foreach (var kv in _persistedArchetypes)
        {
            if (kv.Value.Arch.RoutingId >= _nextRoutingId)
            {
                _nextRoutingId = (ushort)(kv.Value.Arch.RoutingId + 1);
            }
        }

        DropLegacyClusterIndexBootstrapKeys();

        // Recorded afresh by every initialisation, so a reason never outlives the pass that found it.
        _skippedArchetypes?.Clear();

        // Slot resolution for every archetype first, then the identity guards that need the whole consumed set, all before any routing id is read or
        // assigned and before any byte moves (#1394, design 07 §5.1): one archetype per durable name (D3), then no component migrating under a persisted
        // archetype this open leaves unopened (D10).
        var resolvedSlots = ResolveArchetypeSlots();
        ResolveDurableNameDuplicates(resolvedSlots);
        var renameMap = _persistedArchetypes.Count > 0 ? BuildComponentRenameMap() : null;
        // Every archetype is classified before the first is built, so every refusal precedes the first fresh segment (both policies). Under the Refuse
        // policy (D4), an archetype that would migrate is skipped before the guard, so a component migrating under it still refuses (R10).
        var classifiedSlots = ClassifyArchetypesBeforeBuild(resolvedSlots, renameMap);
        GuardUnopenedHoldersOfMigratedComponents(resolvedSlots, renameMap);

        // #1485: an exact open refuses an archetype that is not the catalog's — what the passes above would skip, migrate or rewrite, or one they keep
        // that the catalog lacks — before anything of the archetypes is built, written, forked or replayed.
        if (ExactSchema)
        {
            ThrowIfArchetypesNotExact(resolvedSlots);
        }

        foreach (var meta in OwnArchetypes())
        {
            // Skipped by the passes above: a slot with no registered component (the reason is recorded), or superseded by a higher revision of its name.
            if (!resolvedSlots.TryGetValue(meta.ArchetypeId, out var slotToTable))
            {
                continue;
            }

            // Schema validation: match the runtime archetype against its persisted row, slot by slot, by component name (SCHEMA-11).
            // The persisted names, resolved, are what a migration rebuilds the old geometry from (design 07 §5.3). A set change, a revision-only bump or
            // stale stored names rewrite the row in the schema commit; only a set change moves data (§5.5).
            string[] persistedNames;
            ArchetypeSetMigrationPlan setMigration;
            if (classifiedSlots != null && classifiedSlots.TryGetValue(meta.ArchetypeId, out var classified))
            {
                (persistedNames, setMigration) = classified;
            }
            else
            {
                ClassifyArchetypeSchema(meta, slotToTable, renameMap, out persistedNames, out setMigration);
            }

            if (setMigration != null)
            {
                StageArchetypeSetChange(meta, setMigration);
            }

            // ═══════════════════════════════════════════════════════════════════════
            // Cluster storage: EVERY archetype is cluster-backed, unconditionally — see the constant below.
            // Versioned stores HEAD in cluster slot, chain separate. Transient stores component data in a parallel CBS<TransientStore> segment (zero page cache).
            // Storage mode therefore decides PLACEMENT inside the cluster, never whether the archetype is clustered at all.
            // ═══════════════════════════════════════════════════════════════════════
            // An indexed Transient field no longer disqualifies its archetype (#655). Both documented reasons for that exclusion were wrong: the
            // BTree<TransientStore> / BTree<PersistentStore> split constrains tree INSTANCES rather than archetype placement, and the "cluster Write<T>
            // returns a ref so there is no hook" claim was false — EntityRefMut's Transient write branch already runs the shadow capture before returning the
            // ref. Deferred-fence indexing never needs a post-mutation hook: capture the old key before the write, read the new value at the fence.
            var hasClusterIndexableFields = false;  // Any indexed field, in either index home (for per-archetype B+Trees)
            var hasSpatialField = false;
            var hasSvSlot = false;
            ushort versionedSlotMask = 0;
            ushort transientSlotMask = 0;
            ushort collectionSlotMask = 0;
            for (var slot = 0; slot < meta.ComponentCount; slot++)
            {
                var table = slotToTable[slot];
                if (table.HasOutOfLineData)
                {
                    collectionSlotMask |= (ushort)(1 << slot);
                }
                if (table.StorageMode == StorageMode.Versioned)
                {
                    versionedSlotMask |= (ushort)(1 << slot);
                }
                else if (table.StorageMode == StorageMode.SingleVersion)
                {
                    hasSvSlot = true;
                }
                else if (table.StorageMode == StorageMode.Transient)
                {
                    transientSlotMask |= (ushort)(1 << slot);
                }
                if (table.SpatialIndex != null)
                {
                    hasSpatialField = true;
                }
                if (table.IndexedFieldInfos != null && table.IndexedFieldInfos.Length > 0)
                {
                    hasClusterIndexableFields = true;
                }
            }

            // EVERY archetype is cluster-backed (#666). The last disqualifier — pure-Versioned — is gone: a cluster stores the Versioned HEAD in the slot and
            // keeps the chain separate, which is exactly what a mixed SV+Versioned archetype has done since Phase 5, so the machinery was never the obstacle.
            // The exclusion was a cost/benefit DEFAULT ("enable clusters for pure-Versioned only if iteration is the bottleneck",
            // design/Ecs/EntityClusters/07-versioned-overlay.md:150), and defaulting it off is what left a second index home alive for every consumer to
            // branch on. Making it unconditional is what makes ADR-045 §2/§5 literally true.
            const bool isClusterEligible = true;

            meta.IsClusterEligible = isClusterEligible;
            meta.HasClusterIndexes = isClusterEligible && hasClusterIndexableFields;
            meta.HasClusterSpatial = isClusterEligible && hasSpatialField;
            meta.VersionedSlotMask = isClusterEligible ? versionedSlotMask : (ushort)0;
            meta.VersionedSlotCount = isClusterEligible ? (byte)BitOperations.PopCount(versionedSlotMask) : (byte)0;
            meta.TransientSlotMask = isClusterEligible ? transientSlotMask : (ushort)0;
            meta.TransientSlotCount = isClusterEligible ? (byte)BitOperations.PopCount(transientSlotMask) : (byte)0;
            meta.CollectionSlotMask = collectionSlotMask;

            ArchetypeClusterInfo clusterLayout = default;

            if (isClusterEligible)
            {
                // Compute component data sizes (pure struct size, no overhead)
                var componentSizes = new int[meta.ComponentCount];
                var multipleIndexedFieldCount = 0;
                for (var slot = 0; slot < meta.ComponentCount; slot++)
                {
                    var table = slotToTable[slot];
                    componentSizes[slot] = table.Definition.ComponentStorageSize;
                    // Count AllowMultiple indexed fields for the cluster tail elementId storage. EVERY indexed slot participates, Transient included (#655) —
                    // the tail lives in the primary chunk and is addressed by MultiFieldIndex, which InitializeIndexes assigns across both homes from one
                    // counter. Sizing it over a subset of the slots that get index fields misroutes every AllowMultiple element id.
                    if (table.IndexedFieldInfos != null)
                    {
                        for (var fi = 0; fi < table.IndexedFieldInfos.Length; fi++)
                        {
                            if (table.IndexedFieldInfos[fi].AllowMultiple)
                            {
                                multipleIndexedFieldCount++;
                            }
                        }
                    }
                }
                try
                {
                    clusterLayout = ArchetypeClusterInfo.Compute(meta.ComponentCount, componentSizes, multipleIndexedFieldCount, versionedSlotMask,
                        transientSlotMask);
                }
                catch (InvalidOperationException e)
                {
                    throw new InvalidOperationException(DescribeClusterOverflow(meta, slotToTable), e);
                }

                // Published for the readers that take it from the metadata, and never read back from there below. ArchetypeMetadata is ONE object
                // per archetype for the whole process and every engine's InitializeArchetypes writes it: an engine opening another schema version of
                // the same archetype in between (SchemaEvolutionMatrixTests beside SchemaEvolutionStorageModeTests) left this one building its cluster
                // segment and state from THAT version's layout — each SingleVersion value stored at the wrong offset, read back as zeros on reopen.
                meta.ClusterLayout = clusterLayout;
                AfterClusterLayoutPublishedForTest?.Invoke(meta);

                // Override entity record size: base 19 bytes + 4 bytes per Versioned component slot
                meta._entityRecordSize = ClusterEntityRecordAccessor.RecordSize(meta.VersionedSlotCount);
            }

            // Allocate or reload per-archetype entity storage (RawValueHashMap) on THIS engine's MMF
            var stride = RawValuePagedHashMap<long, PersistentStore>.RecommendedStride(meta._entityRecordSize);

            // Skip the O(1) EntityMap reopen when this open re-places the archetype: a component of it migrated (new component sizes, new cluster geometry)
            // or its component set changed (new slots, new header, new record size). Both are one path from here: the persisted map and cluster describe the
            // old geometry, so fresh ones are allocated and RebuildClusterFromChains re-places every entity (SCHEMA-12).
            var migrating = IsMigratingArchetype(meta, slotToTable);

            // Reopen re-match by name (claude/design/Ecs/SourceGeneratedRegistry/04-solution-design.md §7.1):
            // restore this archetype's persisted routing id, or assign a fresh one for a newly-added archetype.
            var hasPersisted = TryGetPersistedArchetype(meta, out var persisted);

            // A new archetype on an existing database (Q4): records name (routingId, slot), and an image predating it may hand the id to another
            // archetype at its open. The timeline forks before the id is used.
            if (!hasPersisted && !MMF.IsDatabaseFileCreating)
            {
                ForkTimeline(TimelineReason.SchemaChange);
            }

            var routingId = hasPersisted ? persisted.Arch.RoutingId : _nextRoutingId++;
            // #1485: the manifest names the build that writes the database (an exact open verified it already).
            if (hasPersisted)
            {
                var declared = meta;
                NoteDeclaringAssembly(meta.ArchetypeType?.Assembly, persisted.Arch.AssemblyId, id =>
                {
                    if (TryGetPersistedArchetype(declared, out var row))
                    {
                        RepointArchetypeAssembly(declared, row, id);
                    }
                });
            }

            // A migration invalidates the cluster (new component sizes => new geometry), so the fresh one is allocated below and the old bytes would be
            // orphaned. Capture the old segment at its OWN layout first, as the persisted catalog records it: for a SingleVersion slot those bytes are the
            // ONLY copy of the data (#671), and for every archetype its (chunk, slot) order is the placement order (SCHEMA-12). Anything this cannot load
            // still fails loudly rather than opening with silently zeroed components.
            PreMigrationCluster preMigration = null;
            if (migrating && hasPersisted)
            {
                preMigration = CapturePreMigrationCluster(meta, persistedNames, persisted, setMigration);
            }
            _metaByRouting[routingId] = meta;
            _routingByCatalog[meta.ArchetypeId] = routingId;

            // The WAL addresses (routing id, slot) in the committed slot numbering (SCHEMA-09, LOG-06): a crash open's replay translates through this.
            if (setMigration is { MovesData: true })
            {
                (_setMigrationByRouting ??= new ArchetypeSetMigrationPlan[RoutingTableSize])[routingId] = setMigration;
            }

            bool isFreshAllocation;
            if (!migrating && hasPersisted && persisted.Arch.EntityMapSPI > 0
                && MMF.TryLoadChunkBasedSegment(persisted.Arch.EntityMapSPI, stride, out var loadedSegment, TolerateTornSegmentsAtOpen))
            {
                // Reload existing EntityMap from persisted segment (O(1) reopen). An unusable meta opens as an empty map exactly when this open is about
                // to discard and re-derive the map — a crash reopen, or a repair's forced recovery open after a clean close — by the same predicate the
                // rebuild gate uses, so the two cannot disagree. Anywhere else the map is the only record of where the entities are, and opening it
                // empty would lose them silently: it throws instead.
                var em = RawValuePagedHashMap<long, PersistentStore>.Open(loadedSegment, EntityMapInitialBuckets, meta._entityRecordSize,
                    tolerateDamage: WillRebuildEntityMapOnCrash(meta, slotToTable));
                _archetypeStates[meta.ArchetypeId] = new ArchetypeEngineState
                {
                    SlotToComponentTable = slotToTable,
                    EntityMap = em,
                    NextEntityKey = persisted.Arch.NextEntityKey,
                    EntityMapLoaded = true,
                };
                isFreshAllocation = false;
            }
            else
            {
                // A migration invalidated the persisted EntityMap (the branch above is skipped when migrating), so the fresh allocation below REPLACES it
                // and nothing will reference the old segment again. Record it for release — otherwise its pages stay bit-set in the occupancy map with no
                // claimant forever, which is the largest of the three leaks review M9 describes (it never even named this one: 21 of the 26 pages per
                // archetype). Deliberately not recorded when the load merely FAILED: a segment whose page directory could not be read must not have its page
                // list trusted for a free — that is RB-01's rebuild path, not segment lifetime.
                if (preMigration != null && persisted.Arch.EntityMapSPI > 0)
                {
                    // The OLD map's stride: its record holds one root per PERSISTED Versioned slot.
                    var oldStride = RawValuePagedHashMap<long, PersistentStore>.RecommendedStride(preMigration.RecordSize);
                    (_abandonedMigrationSegments ??= []).Add((persisted.Arch.EntityMapSPI, oldStride));
                    CapturePreMigrationEnabledBits(meta, preMigration, persisted.Arch.EntityMapSPI, preMigration.RecordSize, oldStride);
                }

                // Fresh allocation (new archetype or legacy database without SPI)
                // n0=256 avoids excessive linear hash splits during bulk entity insertion
                // (256 buckets × ~9 entries/bucket × 0.75 load = ~1728 entities before first split)
                var segment = MMF.AllocateChunkBasedSegment(PageBlockType.None, 20, stride, null, StorageSegmentKind.EntityMap);
                _archetypeStates[meta.ArchetypeId] = new ArchetypeEngineState
                {
                    SlotToComponentTable = slotToTable,
                    EntityMap = RawValuePagedHashMap<long, PersistentStore>.Create(segment, EntityMapInitialBuckets, meta._entityRecordSize),
                    // A re-placed archetype resumes its persisted key counter: the rebuild raises it to the highest live key, but a destroyed entity's key
                    // above that was handed out too, and an EntityLink elsewhere may still name it (AC-9).
                    NextEntityKey = preMigration != null ? persisted.Arch.NextEntityKey : 0,
                };
                isFreshAllocation = true;
            }

            // Routing-indexed view of the same state object (populated for both reload and fresh paths).
            _stateByRouting[routingId] = _archetypeStates[meta.ArchetypeId];

            // Re-attach the surviving membership registry (or create it on first sight of this archetype).
            _archetypeStates[meta.ArchetypeId].MembershipViews =
                _membershipByCatalog[meta.ArchetypeId] ??= new ArchetypeMembershipRegistry();

            // Between the entity map and the cluster state: an open that fails here leaves the archetype half-built, the shape #1147 persisted.
            ArchetypeClusterInitProbe?.Invoke(meta.ArchetypeId);

            // Create or reload ClusterState for cluster-eligible archetypes.
            if (isClusterEligible)
            {
                var isPureTransient = transientSlotMask != 0 && !hasSvSlot && versionedSlotMask == 0;

                if (isFreshAllocation)
                {
                    // PersistentStore segment for SV+V components (null for pure-Transient)
                    ChunkBasedSegment<PersistentStore> clusterSegment = null;
                    if (!isPureTransient)
                    {
                        clusterSegment = MMF.AllocateChunkBasedSegment(PageBlockType.None, 4, clusterLayout.ClusterStride, null, 
                            StorageSegmentKind.Cluster);
                        if (clusterSegment == null)
                        {
                            throw new InvalidOperationException(
                                $"Failed to allocate cluster segment for archetype {meta.ArchetypeType?.Name} (Id={meta.ArchetypeId}, Stride={clusterLayout.ClusterStride})");
                        }
                    }

                    // TransientStore segment for Transient components (null if no Transient)
                    ChunkBasedSegment<TransientStore> transientClusterSegment = null;
                    TransientStore? transientClusterStore = null;
                    if (transientSlotMask != 0)
                    {
                        CreateTransientClusterSegment(clusterLayout.ClusterStride, out transientClusterStore, out transientClusterSegment);
                    }

                    _archetypeStates[meta.ArchetypeId].ClusterState =
                        AttachCellTreeFactory(ArchetypeClusterState.Create(clusterLayout, clusterSegment, transientClusterSegment, transientClusterStore));
                }
                else if (TryGetPersistedArchetype(meta, out var clusterPersisted) && clusterPersisted.Arch.ClusterSegmentSPI > 0)
                {
                    ChunkBasedSegment<PersistentStore> loadedCluster = null;

                    // A migrated component invalidates this cluster wholesale. Its geometry is derived from the component sizes — perEntitySize sets ClusterSize
                    // and every offset inside the chunk — so loading the persisted segment at the NEW stride reinterprets bytes written under the old one, which
                    // is worse than starting empty because it looks like data. Fall through to a fresh allocation; RebuildClusterFromChains re-places the
                    // entities and RebuildVersionedHeadFromChain refills the slots (#671).
                    var loaded = !isPureTransient && !migrating && MMF.TryLoadChunkBasedSegment(
                        clusterPersisted.Arch.ClusterSegmentSPI, clusterLayout.ClusterStride, out loadedCluster, TolerateTornSegmentsAtOpen);

                    // TransientStore segment always created fresh on reopen (Transient data doesn't survive restart)
                    ChunkBasedSegment<TransientStore> transientClusterSegment = default;
                    TransientStore? transientClusterStore = null;
                    if (transientSlotMask != 0)
                    {
                        CreateTransientClusterSegment(clusterLayout.ClusterStride, out transientClusterStore, out transientClusterSegment);
                    }

                    if (loaded)
                    {
                        using var clusterEpoch = EpochGuard.Enter(EpochManager);
                        var clusterState = AttachCellTreeFactory(ArchetypeClusterState.CreateFromExisting(clusterLayout, loadedCluster,
                            transientClusterSegment, transientClusterStore, TakeClusterSummaryFor(loadedCluster)));
                        _archetypeStates[meta.ArchetypeId].ClusterState = clusterState;

                        // Sync TransientSegment chunk IDs with PersistentStore's active clusters
                        if (transientSlotMask != 0 && clusterState.ActiveClusterCount > 0)
                        {
                            SyncTransientSegmentToActive(clusterState);
                        }
                    }
                    else if (!isPureTransient)
                    {
                        var fallbackSegment = MMF.AllocateChunkBasedSegment(PageBlockType.None, 20, clusterLayout.ClusterStride, null, 
                            StorageSegmentKind.Cluster);
                        _archetypeStates[meta.ArchetypeId].ClusterState =
                            AttachCellTreeFactory(ArchetypeClusterState.Create(clusterLayout, fallbackSegment, transientClusterSegment, transientClusterStore));
                    }
                    else
                    {
                        // Pure-Transient reopen: no persisted data, create fresh
                        _archetypeStates[meta.ArchetypeId].ClusterState =
                            AttachCellTreeFactory(ArchetypeClusterState.Create(clusterLayout, null, transientClusterSegment, transientClusterStore));
                    }
                }

                // Build the SV ComponentCollection descriptor so destroy can release CC buffers held in cluster slots (SV CC has no revision chain — the slot
                // is the sole owner). No-op for archetypes without an SV CC field.
                _archetypeStates[meta.ArchetypeId].ClusterState?.InitializeCollections(slotToTable);
                _archetypeStates[meta.ArchetypeId].ClusterState?.InitializeTexts(slotToTable);
                _archetypeStates[meta.ArchetypeId].ClusterState?.InitializeWriteMasks(slotToTable);

                // Initialize per-archetype B+Tree indexes for cluster archetypes with indexed fields.
                if (meta.HasClusterIndexes)
                {
                    var clusterState = _archetypeStates[meta.ArchetypeId].ClusterState;
                    var changeSet = MMF.CreateChangeSet();
                    try
                    {
                        // Try to load persisted per-archetype index segments from this archetype's ArchetypeR1 row (#661). The row is matched by NAME, which
                        // is the durable identity; the previous home was a bootstrap key built from the per-process catalog id, which is not. Absent row or
                        // zero SPI ⇒ allocate fresh and rebuild, exactly as EntityMapSPI/ClusterSegmentSPI behave.
                        var persistedIndexSPI = 0;
                        var persistedS64SPI = 0;
                        if (TryGetPersistedArchetype(meta, out var indexPersisted))
                        {
                            persistedIndexSPI = indexPersisted.Arch.ClusterIndexSPI;
                            persistedS64SPI = indexPersisted.Arch.ClusterString64IndexSPI;
                        }

                        // isFreshAllocation is about the ENTITY MAP — it is set when a schema migration forced a new one. The index segments are read
                        // separately from it because "we are not reusing this" and "nobody owes these pages back" are different statements: the SPIs below
                        // stay zero so the load decision is byte-identical to before, while the `persisted*` pair keeps the address the release pass needs.
                        // Without that split the migrating open could not even see the segment it was abandoning (review M9).
                        var indexSPI = isFreshAllocation ? 0 : persistedIndexSPI;
                        var s64SPI = isFreshAllocation ? 0 : persistedS64SPI;

                        // RB-01, crash path (#656): a persisted secondary index is DERIVED and is never trusted after a crash. The segment is still loaded —
                        // tolerating a torn page, as the cluster and EntityMap loads do — so its pages are reclaimed rather than leaked, but the trees are
                        // cleared below and recreated empty. The repopulation is NOT here: it is Phase 5, after apply + scrub, because RB-02 requires indexes
                        // built from FINAL head data and this block runs BEFORE RunWalV2Recovery. Rebuilding here would index pre-apply state — an index that
                        // is confidently wrong rather than merely stale. Mirrors ComponentTable.BuildIndexedFieldInfo / RebuildSecondaryIndexes for the
                        // per-ComponentTable home.
                        var crashPath = CrashRecoveryAtOpen;
                        var loadIndexes = false;
                        ChunkBasedSegment<PersistentStore> indexSegment;
                        // A component that GAINED an index cannot have its TREES loaded: BuildIndexSlot passes one `load` flag for every indexed field of the
                        // component, and a field indexed for the first time has no entry in the persisted B+Tree directory — FindInDirectory throws rather
                        // than creating it. The deleted ComponentTable.BuildIndexedFieldInfo had per-field granularity (`useLoad = load &&
                        // !newIndexFieldIds.Contains(...)`); this home does not, so every tree is rebuilt from cluster data instead. That is also the only
                        // correct choice: the rebuild (SortedIndexRebuild) fills empty trees with no clear, so running it over loaded trees would double-insert
                        // every existing key and overwrite the AllowMultiple element-id tail, orphaning the original entries (#629).
                        //
                        // The SEGMENT is a different question, and conflating the two used to leak it: `hasNewIndex` sat in the load condition below, so the
                        // persisted segment was never even registered and a fresh one was allocated beside it — occupancy bits set, no claimant, gone for
                        // good (review M9). It belongs on `loadIndexes` instead. Loading and clearing reaches the identical end state as a fresh allocation
                        // (ClearSharedSegment frees every node chunk and zeroes the directory header) while recycling the pages, and it is exactly what the
                        // crash path below already does.
                        var hasNewIndex = false;
                        if (_componentsWithNewIndexes != null)
                        {
                            for (var s2 = 0; s2 < meta.ComponentCount && !hasNewIndex; s2++)
                            {
                                hasNewIndex = _componentsWithNewIndexes.Contains(slotToTable[s2].Definition.Name);
                            }
                        }

                        if (indexSPI > 0 && MMF.TryLoadChunkBasedSegment(indexSPI, 256 /* sizeof(Index64Chunk) */, 
                                out var loadedIdx, TolerateTornSegmentsAtOpen))
                        {
                            indexSegment = loadedIdx;
                            // A clean open's rebuild may flush half-built trees through its batch points' cycles (#1588). An open that dies then leaves
                            // an unclean close with the WAL's segments in place (they survive every close), so the next open is a crash open, which
                            // rebuilds. The failed-open marker cannot stand in for that: an open that never reached InitializeArchetypes sets it too.
                            loadIndexes = !crashPath && !hasNewIndex;
                        }
                        else
                        {
                            // Recorded only when the load was never ATTEMPTED (indexSPI == 0, i.e. a migration reallocated around it). An attempt that failed
                            // means a torn directory, and a page list read out of one of those must not drive a free — same rule as the EntityMap.
                            if (persistedIndexSPI > 0 && indexSPI == 0)
                            {
                                (_abandonedMigrationSegments ??= []).Add((persistedIndexSPI, 256 /* sizeof(Index64Chunk) */));
                            }

                            indexSegment = MMF.AllocateChunkBasedSegment(PageBlockType.None, 20, 256 /* sizeof(Index64Chunk) */, null,
                                StorageSegmentKind.Index);
                        }

                        // A String64 index node is wider than the 256-byte chunk the segment above is striped for, and every B+Tree variant asserts its
                        // segment's stride. Give String64 fields their own segment, allocated only when needed, so archetypes without a String64 index pay
                        // nothing (#658).
                        ChunkBasedSegment<PersistentStore> string64IndexSegment = null;
                        if (ArchetypeHasIndexedString64Field(slotToTable))
                        {
                            if (s64SPI > 0 && MMF.TryLoadChunkBasedSegment(s64SPI, Unsafe.SizeOf<IndexString64Chunk>(), out var loadedS64,
                                    TolerateTornSegmentsAtOpen))
                            {
                                string64IndexSegment = loadedS64;
                            }
                            else
                            {
                                if (persistedS64SPI > 0 && s64SPI == 0)
                                {
                                    (_abandonedMigrationSegments ??= []).Add((persistedS64SPI, Unsafe.SizeOf<IndexString64Chunk>()));
                                }

                                string64IndexSegment = MMF.AllocateChunkBasedSegment(PageBlockType.None, 20, Unsafe.SizeOf<IndexString64Chunk>(), null,
                                    StorageSegmentKind.Index);
                                // A half-loaded pair would rebuild one segment's trees and trust the other's. Rebuild both together.
                                loadIndexes = false;
                            }
                        }

                        // Re-registering trees into a directory that already has entries would double-register every key. That silently appended shadowing
                        // entries before #657 and now throws, so clear first — the same thing ComponentTable.BuildIndexedFieldInfo does on its crash path.
                        // Also reclaims the stale node chunks the rebuild is about to orphan. No-op on a segment we just allocated.
                        if (!loadIndexes)
                        {
                            BTreeBase<PersistentStore>.ClearSharedSegment(indexSegment, changeSet);
                            BTreeBase<PersistentStore>.ClearSharedSegment(string64IndexSegment, changeSet);
                        }

                        // Transient trees get their own heap-backed segments, created fresh every open and never given an SPI (#655). A Transient tree in a
                        // persisted segment would be reloaded next open pointing at data that no longer exists — Transient data does not survive the
                        // process, so the correct post-reopen state is an empty tree, not a restored one.
                        ChunkBasedSegment<TransientStore> transientIndexSegment = null;
                        ChunkBasedSegment<TransientStore> transientString64IndexSegment = null;
                        if (ArchetypeHasIndexedTransientField(slotToTable))
                        {
                            CreateTransientClusterSegment(256 /* sizeof(Index64Chunk) */, out var tIdxStore, out transientIndexSegment);
                            clusterState.TransientIndexStore = tIdxStore;
                            if (ArchetypeHasIndexedTransientString64Field(slotToTable))
                            {
                                CreateTransientClusterSegment(Unsafe.SizeOf<IndexString64Chunk>(), out var tS64Store, out transientString64IndexSegment);
                                clusterState.TransientIndexStoreString64 = tS64Store;
                            }
                        }

                        clusterState.InitializeIndexes(slotToTable, indexSegment, string64IndexSegment, transientIndexSegment,
                            transientString64IndexSegment, loadIndexes, changeSet);

                        // Trees created empty are filled later, once, by RebuildPendingClusterIndexes (RB-02, #1588): not here, where the cluster data is not
                        // final yet — a crash open has its replay to apply, a clean one its HEAD rebuild and a migration its placement.
                        clusterState.IndexRebuildPending = !loadIndexes;
                    }
                    finally
                    {
                        changeSet.SaveChanges();
                    }
                }

                // A realm key names the frame of the archetype's spatial field: without one, it would be a ushort nothing reads (Realms).
                if (!meta.HasClusterSpatial && ArchetypeHasRealmKey(slotToTable))
                {
                    throw new InvalidOperationException(
                        $"Archetype '{meta.ArchetypeType?.Name}' carries a [RealmKey] but no [SpatialIndex] component: the realm key names the frame of the "
                        + "archetype's spatial field.");
                }

                // Initialize per-archetype spatial state for cluster archetypes with spatial fields.
                if (meta.HasClusterSpatial)
                {
                    // Issue #230 Phase 3 Option B: ConfigureSpatialGrid() is REQUIRED for cluster spatial archetypes. The pre-Option-B fallback to the legacy
                    // per-entity R-Tree is gone; the per-cell cluster index is the single source of truth. Surface misconfiguration at engine startup rather
                    // than at the first spawn, when the user can still do something about it.
                    // Realms: an archetype WITHOUT a realm key lives in realm 0, which must therefore exist; a realm-keyed one needs realms, not realm 0.
                    var realmKeyed = ArchetypeHasRealmKey(slotToTable);
                    if (realmKeyed ? _realms == null : Realm0Grid == null)
                    {
                        throw new InvalidOperationException(
                            $"Archetype '{meta.ArchetypeType?.Name ?? meta.ArchetypeId.ToString()}' declares a [SpatialIndex] field and is cluster-eligible, " +
                            $"but no SpatialGrid was configured. After issue #230 Phase 3 Option B, cluster spatial archetypes require ConfigureSpatialGrid() " +
                            $"to be called during DatabaseEngine startup (before InitializeArchetypes). Call it during startup, or remove the [SpatialIndex] " +
                            $"attribute from the archetype field.");
                    }
                    {
                        for (var slot = 0; slot < meta.ComponentCount; slot++)
                        {
                            var spatialTable = slotToTable[slot];
                            if (spatialTable.SpatialIndex != null)
                            {
                                var archName = meta.ArchetypeType?.Name ?? meta.ArchetypeId.ToString();
                                SpatialGrid.ValidateSupportedFieldType(spatialTable.SpatialIndex.FieldInfo.FieldType, archName);

                                // #919 AC-9. Separate from the type check above because it asks a different question: not "can the grid decode this
                                // field?" but "can this field's own precision address the world the game configured?". It runs HERE rather than in
                                // ConfigureSpatialGrid because it needs both halves — the grid is configured before any archetype is known.
                                if (!realmKeyed)
                                {
                                    SpatialGrid.ValidateWorldExtentForFieldType(spatialTable.SpatialIndex.FieldInfo.FieldType, in Realm0Grid.Config, archName);
                                }
                                else
                                {
                                    // A realm-keyed archetype need not fit EVERY realm (f32 creatures never enter the f64 galaxy): the check is per realm, and
                                    // an incompatible realm refuses the archetype's entities at entry (spawn, teleport) with this same message.
                                    var keyFieldType = spatialTable.SpatialIndex.FieldInfo.FieldType;
                                    foreach (var realm in _realms.Registered)
                                    {
                                        // No exception on the common path: only a realm the field cannot address runs the throwing check, for its message.
                                        if (SpatialGrid.IsWorldExtentAddressable(keyFieldType, in realm.GridConfig))
                                        {
                                            continue;
                                        }

                                        try
                                        {
                                            SpatialGrid.ValidateWorldExtentForFieldType(keyFieldType, in realm.GridConfig, archName);
                                        }
                                        catch (InvalidOperationException e)
                                        {
                                            realm.MarkIncompatible(meta.ArchetypeId, e.Message);
                                        }
                                    }
                                }
                            }
                        }

                        // Issue #229 Q10: the pre-Q10 "at most one spatial archetype per configured grid" gate has been removed. Each cluster-spatial
                        // archetype now owns its own per-cell CellClusterPool (allocated inside InitializeSpatial below), so N archetypes can share the
                        // same grid without colliding on cluster chunk IDs.
                    }

                    var clusterState = _archetypeStates[meta.ArchetypeId].ClusterState;
                    var changeSet = MMF.CreateChangeSet();
                    try
                    {
                        // Issue #230 Phase 3 Option B: no per-archetype R-Tree + back-pointer CBS segments to allocate or load. The per-cell cluster index
                        // is transient and is rebuilt from cluster data at startup by RebuildCellState + RebuildClusterAabbs below.
                        // Issue #229 Q10: InitializeSpatial now also allocates this archetype's own CellClusterPool sized to the grid's cell count.
                        clusterState.InitializeSpatial(slotToTable, _realms, meta.ArchetypeId);
                        meta.RealmKeySlotMask = clusterState.SpatialSlot.HasRealmKey ? (ushort)(1 << clusterState.SpatialSlot.RealmKeySlot) : (ushort)0;
                        meta.SpatialSlotMask = 0;   // the metadata is process-wide: another engine's spatial slot must not leak in
                        // ClusterRef.Set stores neither: a position goes through WriteSpatial, a realm key through OpenMut (#1187).
                        if (clusterState.SpatialSlot.HasSpatialIndex)
                        {
                            clusterState.SetRefusedSlotMask |= (ushort)((1 << clusterState.SpatialSlot.Slot) | meta.RealmKeySlotMask);
                            clusterState.HandOutRefusedSlotMask |= meta.RealmKeySlotMask;
                            meta.SpatialSlotMask = (ushort)(1 << clusterState.SpatialSlot.Slot);
                            if ((meta.VersionedSlotMask & meta.SpatialSlotMask) == 0)
                            {
                                clusterState.WriteSpatialSlot = clusterState.SpatialSlot.Slot;
                            }
                        }

                        // Register with the per-table spatial state, which the trigger system reads
                        for (var slot = 0; slot < meta.ComponentCount; slot++)
                        {
                            var table = slotToTable[slot];
                            if (table.SpatialIndex != null)
                            {
                                // Register cluster archetype on SpatialIndexState — the trigger system reads this list dynamically (it may not
                                // exist yet at init time).
                                table.SpatialIndex.RegisterClusterArchetype(clusterState);
                                break;
                            }
                        }

                        // Issue #229 Phase 1+2: rebuild cluster→cell mapping from persisted entity positions. All cell state is transient — nothing about
                        // the grid is persisted, so every reopen reconstructs it from the data. No-op on a fresh database.
                        // Issue #230 Phase 3 Option B: the legacy `RebuildSpatialFromData` call that used to re-insert every entity into the per-archetype
                        // R-Tree has been removed. RebuildCellState + RebuildClusterAabbs below are the single source of truth for per-cell index
                        // reconstruction on reopen. SpatialGrid is guaranteed non-null here (the grid-required gate runs before this block).
                        if (clusterState.ActiveClusterCount > 0)
                        {
                            using var cellEpoch = EpochGuard.Enter(EpochManager);

                            // One walk for both halves (#872 step 2). The cluster→cell map and the per-cluster AABBs used to be two back-to-back passes over
                            // the same clusters, with an ordering constraint between them (the AABB pass read the map the cell pass populated) — a constraint
                            // that simply dissolves when they are the same loop. The O(entities) half fans out across workers; the fold into the grid, the
                            // pool and the per-cell index stays serial and ordered, because the index assigns slots by append order.
                            //
                            // Both timers still exist and are still reported separately, but they now split one walk rather than two passes: cellStateTicks is
                            // zero and the whole cost lands in clusterAabbTicks. Kept as two fields rather than collapsed to one so the open-time log line and
                            // the step-1 telemetry accessors keep their shape.
                            MarkOpenPhase("Archetypes.Spatial");
                            var rebuildStart = Stopwatch.GetTimestamp();
                            clusterState.RebuildSpatialStateFromData(Realm0Grid, EpochManager);
                            clusterAabbTicks += Stopwatch.GetTimestamp() - rebuildStart;
                            MarkOpenPhase("Archetypes");
                        }
                    }
                    finally
                    {
                        changeSet.SaveChanges();
                    }
                }

                // Rebuild Versioned HEAD values in cluster slots from revision chains on reopen.
                // Crash between commit (chain WAL'd) and tick fence (cluster slot WAL'd) can leave stale HEADs — so the
                // rebuild repairs them. On a graceful reopen (_headsTrusted), the persisted cluster slots are already
                // current and this O(entities) walk is pure waste, so it is skipped. See _headsTrusted field docs.
                if (!isFreshAllocation && meta.VersionedSlotMask != 0 && !_headsTrusted)
                {
                    var clusterState = _archetypeStates[meta.ArchetypeId].ClusterState;
                    if (clusterState != null && clusterState.ActiveClusterCount > 0)
                    {
                        // ORDERING (RB-01): RebuildVersionedHeadFromChain reads engineState.EntityMap to resolve each occupied entity's chain root. On the crash
                        // path the loaded EntityMap is NOT yet trusted — RebuildEntityMapsFromPersistedData discards and re-derives it further down — so running
                        // the walk here would dereference a possibly-torn map's garbage chunk-id pointers and take the process down (a hard AV, before any
                        // RB-04 loud-fail can fire). Defer it past that rebuild instead, so it always reads a freshly-derived map. Previously unreachable because
                        // only cluster archetypes take this branch and no cluster archetype was also EntityMap-rebuildable-on-crash; making the common archetype
                        // cluster-eligible (#629) exposed it.
                        if (WillRebuildEntityMapOnCrash(meta))
                        {
                            (_deferredVersionedHeadRebuilds ??= []).Add(meta);
                        }
                        else
                        {
                            var changeSet = MMF.CreateChangeSet();
                            try
                            {
                                using var vEpoch = EpochGuard.Enter(EpochManager);
                                var vStart = Stopwatch.GetTimestamp();
                                // Reached only when WillRebuildEntityMapOnCrash is false, i.e. the loaded EntityMap is trusted — so are its enabled bits.
                                clusterState.RebuildVersionedHeadFromChain(meta, _archetypeStates[meta.ArchetypeId], changeSet, true, out var headSkips);
                                NoteVersionedHeadRebuildSkips(meta, in headSkips);
                                versionedHeadTicks += Stopwatch.GetTimestamp() - vStart;
                                LastOpenVersionedHeadRebuildCount++;
                            }
                            finally
                            {
                                changeSet.SaveChanges();
                            }
                        }
                    }
                }
            }
        }

        // Cascade-delete graph is built + validated once, under the registration lock, inside ArchetypeRegistry.Freeze() (called above) — NOT per-engine.
        // The old per-engine rebuild here double-added CascadeTargets on the shared metadata under parallel init (Face B of the flaky race). #514 Phase 3.

        // Rebuild entity maps from persisted ComponentTable data (entities from prior database sessions). On a clean
        // reopen this is the O(1) persisted-EntityMap fast path; it only walks entities for legacy / migrated DBs.
        var entityMapStart = Stopwatch.GetTimestamp();
        MarkOpenPhase("EntityMap");
        LastOpenEntityMapBuildPartitions = LastOpenEntityMapRangesHalved = ChainHeadScansReusedAtOpen = RecordRootsReusedAtOpen = 0;
        RebuildEntityMapsFromPersistedData();
        CompactCrashChainHeadsForReservation();
        var entityMapTicks = Stopwatch.GetTimestamp() - entityMapStart;

        // Drain the cluster head rebuilds deferred above — the EntityMap they read is now freshly derived, not the untrusted loaded one.
        MarkOpenPhase("VersionedHeads");
        versionedHeadTicks += DrainDeferredVersionedHeadRebuilds();
        MarkOpenPhase("Archetypes.Finish");

        // A clean open's index rebuild (RB-02): the trees the init block created empty, filled now that the migration's placement and every HEAD rebuild are
        // done. A crash open's waits for Phase 5, after the replay. Nothing between the init block and here reads a cluster tree.
        if (!CrashRecoveryAtOpen)
        {
            RebuildPendingClusterIndexes();
        }

        // Give back the pages of every segment a schema migration replaced. Last legal moment: the rebuild above is the only reader of a pre-migration cluster
        // (review M9). Not while a migration is uncommitted: the persisted catalog still names these segments, and an open that fails before the commit must
        // find them intact (SCHEMA-09) — the commit frees them.
        if (_pendingSchemaCommit == null)
        {
            ReleaseAbandonedMigrationSegments();
        }
        else
        {
            _preMigrationClusters = null;
            _preMigrationRecords = null;
        }

        // Persist any new archetypes not yet in the database
        PersistNewArchetypes();

        // Open-time breakdown — emitted at Information so a slow open is visible in the Workbench log without a debug
        // build. Each figure is summed across all archetypes; the WAL-recovery cost is logged separately at its own
        // call site (it runs in the engine ctor, before this method).
        var toMs = 1000.0 / Stopwatch.Frequency;

        // #872 step 1: the two spatial rebuild costs were locals consumed only by the log line below, so nothing could read them back from a running engine —
        // and they are precisely what decides whether the transient cell layer stays affordable at target entity counts (Q1 of the VDB partitioning design) or
        // has to be persisted. Assign rather than accumulate: the names say "open-time cost", and a repeat InitializeArchetypes reallocates _archetypeStates
        // anyway, so every per-archetype counter restarts with it — a lifetime sum here would be the one figure that did not.
        _openCellStateRebuildMs = cellStateTicks * toMs;
        _openClusterAabbRebuildMs = clusterAabbTicks * toMs;

        LogInitArchetypesTiming(
            (Stopwatch.GetTimestamp() - initStart) * toMs,
            versionedHeadTicks * toMs,
            clusterAabbTicks * toMs,
            cellStateTicks * toMs,
            entityMapTicks * toMs);

        // ─── Register this engine's use of every archetype Type it consumes ──────────────
        // Snapshot AFTER all archetypes are registered (Touch() / DeclareComponent / EnsureFinalized cascade) so we hold a reference to every Type this engine
        // is now consuming. The matching `Dispose` decrements the same set; the registry releases the Type on refcount=0, which is what lets the owning ALC be
        // GC'd between sessions. Each Type once: a repeat InitializeArchetypes (#790) counting them again would leave them counted after that one decrement.
        _ownArchetypes = ArchetypeRegistry.GetArchetypesFor(_archetypeContext);
        var newArchetypes = new List<Type>();
        foreach (var meta in _ownArchetypes)
        {
            if (_registeredArchetypeTypes.Add(meta.ArchetypeType))
            {
                newArchetypes.Add(meta.ArchetypeType);
            }
        }

        var newComponents = new List<Type>();
        foreach (var type in _registeredComponentTypes)
        {
            if (_useCountedComponentTypes.Add(type))
            {
                newComponents.Add(type);
            }
        }

        ArchetypeRegistry.RegisterEngineUse(newArchetypes, newComponents);

        // Separately, count this engine as live (#614 D-9). One-shot, mirroring the `_unregisteredFromRegistry` guard on the dispose side — see the field docs
        // for why the live-engine count, unlike the Type refcounts above, cannot tolerate an unpaired call in either direction.
        if (!_registeredWithRegistry)
        {
            ArchetypeRegistry.RegisterLiveEngine();
            _registeredWithRegistry = true;
        }

        // The realm catalog's new entries, once every archetype has been validated against the realms (Realms D-1): an open that throws above leaves no
        // identity behind to refuse the corrected configuration next time. Before the WAL replay, which names no realm registered this session.
        if (realmsToPersist != null)
        {
            PersistRealmCatalogEntries(realmsToPersist);
        }

        // WAL v2 crash recovery (P1.2): replay committed records that postdate the last checkpoint, now that archetypes,
        // EntityMaps, and the page cache are online — the correct place, unlike the never-wired in-ctor WalRecovery(dbe:null)
        // that runs before component metadata exists (TXW-1). No-op on a clean reopen (the WAL window is empty).
        MarkOpenPhase("Archetypes.Finish");
        RunWalV2Recovery();

        // The clusters the replay's destroys emptied, and the empty ones the open's scan found allocated — a drain pending when the engine stopped — are only
        // recorded (#582, CLUSTERWALK-03): reclaimed here, with the open still single-threaded, so the engine starts with no empty cluster listed. HERE and
        // not inside the replay, which returns early when the WAL window is empty, the case a scan's empty clusters come from.
        DrainAllPendingClusterFinalizations();

        // Realms D5: a realm closing when the engine last stopped is retired now when nothing names it, live again otherwise (RLM-06). Then the
        // primary realm is fixed for the session: a run-time registration of a lower id must not move the archetype-level knobs.
        ResolveClosingRealmsAtOpen(_realmRegistry?.Pending);
        _realms?.PinPrimary();

        // Recovery is now complete — restore the configured CRC verification mode (deferred to RecoveryOnly at open on the crash path, see
        // InitializeCheckpointManager) so normal operation gets on-load corruption detection again.
        if (CrashRecoveryAtOpen)
        {
            MMF.SetPageChecksumVerification(_options.Resources.PageChecksumVerification);
            MMF.RepairTornGrowsAtLoad = false;
        }

        // Zone maps last (IXS-08, #1151): the load, the schema-migration rebuild and the WAL replay above all fill clusters without widening a zone map, so
        // only now is every cluster that holds values its maps never saw known.
        MarkZoneMapsUnknownAfterOpen();

        // Arm the checkpoint-time SPI persistence (#395 / CK-10) for the paths that did NOT go through recovery — a clean reopen, or a fresh database. From
        // here every steady-state checkpoint records the per-archetype segment SPIs so a consolidated cluster/EntityMap base is reachable on reopen after a
        // hard crash. The crash path arms it earlier, before its seal, because the seal advances CheckpointLSN and reclaims the WAL and so must persist the
        // SPIs in the same cycle (#715); this assignment is then a no-op for it.
        //
        // A clean open's migration commits first (SCHEMA-09): its archetype rows ride the commit, and the hook would write them in place ahead of the flip. A
        // crash open's has already committed, at its seal.
        if (_pendingSchemaCommit != null)
        {
            CommitPendingSchemaAtCleanOpen();
        }

        // The migration's realm hints outlive its own spatial rebuild only for the crash open's recovery rebuild, which has run by now (D12).
        _migrationRealmHints = null;

        _archetypeSpiPersistArmed = true;
    }

    /// <summary>Marks every archetype's populated clusters Unknown in its zone maps (<see cref="ArchetypeClusterState.MarkActiveClustersZoneMapsUnknown"/>).</summary>
    private void MarkZoneMapsUnknownAfterOpen()
    {
        var states = _archetypeStates;
        for (var i = 0; i < (states?.Length ?? 0); i++)
        {
            states[i]?.ClusterState?.MarkActiveClustersZoneMapsUnknown();
        }
    }

    /// <summary>
    /// Runs <see cref="RecoveryDriver"/> over the retained WAL segments after archetype initialization. Applies every committed
    /// record past the persisted CheckpointLSN through the engine's own write primitives (P1.2). Guarded on <see cref="CrashRecoveryAtOpen"/>,
    /// so a clean reopen skips it entirely, WAL files on disk or not (#1143).
    /// </summary>
    private void RunWalV2Recovery()
    {
        var walDir = _options.Wal?.WalDirectory;
        if (!CrashRecoveryAtOpen)
        {
            return;
        }


        LastOpenRanCrashRecovery = true;
        long checkpointLsn;
        using (EpochGuard.Enter(EpochManager))
        {
            checkpointLsn = DurabilityWatermarks.ReadCheckpointLsn(MMF);
        }

        // Before the replay allocates anything: every chunk the on-disk chains name is taken, so the replay never hands one out again (#1251).
        MarkOpenPhase("Reserve.LiveRoots");
        ReserveChainChunksAfterCrash();
        MarkOpenPhase("Reserve.Text");

        // Likewise every text chunk a handle in the file names, the content chunks the line above took included (#1094, TXT-03).
        ReserveTextChunksAfterCrash();

        // Recovery's own frees — the replay's, the scrub's, the sweep's — wait for a checkpoint like any other (CK-17): freed at once, the transactions
        // after the open reused them while the disk's pages as of before the scrub still named them, and a second crash recovered #1251 again. A seal
        // that does not complete leaves them held. Past the budget they ask for no cycle: one in the middle of the scrub would write a half-scrubbed
        // file (review) — the seal's cycle is the recovery's, and the end of the open wires the trigger.
        EnableFreeQuarantine(askCheckpoints: false);

        // Read with a throwaway IO when no backend is injected; the WAL writer's handles coexist (segments open with sharing).
        var walIO = _injectedWalIo ?? new WalFileIO();
        RecoveryDriver.Result result;
        MarkOpenPhase("Replay");
        try
        {
            result = new RecoveryDriver().Run(walIO, walDir, this, checkpointLsn);
        }
        finally
        {
            if (_injectedWalIo == null)
            {
                walIO.Dispose();
            }
        }

        // The driver reads what the open's scan left: a break that scan stopped at, it set aside (WR-01), and the driver sees a log with no hole in it.
        if (result.StoppedAtCorruption || _lastRecoveryResult.Break != WalRecoveryBreak.None)
        {
            result.StoppedAtCorruption = true;
            LogWalRecoveryStoppedAtCorruption(result.SegmentsScanned, result.MaxLsn, _lastRecoveryResult.Break, _lastRecoveryResult.FirstDroppedSegmentId);
        }

        LastWalV2RecoveryResult = result;
        LastWalV2RecoveryCheckpointLsn = checkpointLsn;

        // TICK-01: the clock of the last durable write the WAL replayed, when it is past what the last flip persisted. Before any tick or runtime exists.
        if (result.MaxWorldTick > WorldTickBase)
        {
            WorldTickBase = result.MaxWorldTick;
            WorldClock.Raise(WorldTickBase);
        }

        // LOG-08 across a RECOVERY, not only across a clean reopen (#712). InitializeWalManager has to choose the LSN floor in the constructor, where the
        // only frontier that exists is the persisted CheckpointLSN — and that is 0 exactly when the previous session crashed without checkpointing. The
        // authoritative frontier is the window this recovery just replayed, which is knowable only here. Raise the floor now, before InitializeArchetypes
        // returns and the engine can accept its first transaction; otherwise the reopened writer allocates from 1 again, every commit it durably
        // acknowledges lands at an LSN the previous session already used, and the next recovery discards the whole post-recovery window as
        // already-consolidated. The seal below then persists CheckpointLSN from this same frontier, so the two agree by construction.
        SeedWalFrontierAfterRecovery(Math.Max(result.MaxLsn, checkpointLsn));

        // #715 / CK-10. Arm the checkpoint-time SPI persistence BEFORE the seal, so the seal's own forced checkpoint records the per-archetype segment SPIs
        // alongside the data it is consolidating. Arming it after (its original position, at the end of InitializeArchetypes) left a window in which the seal
        // had already advanced CheckpointLSN — and therefore reclaimed every WAL segment below it — while the metadata needed to NAVIGATE to the consolidated
        // base was still unpersisted. "The first steady-state checkpoint then records them" assumes there is one: crash again before it and the WAL no longer
        // holds the data while the data file cannot be reached, losing the entire recovered database with zero writes in between. That window opens at the
        // moment a database is most likely to crash again — immediately after recovering from a crash.
        //
        // Safe here: the seal runs after apply, scrub, index rebuild and suspect resolution, so the segments are final when the hook fires at cycle start.
        //
        // Not when this open migrated (SCHEMA-09): the archetype rows then ride the migration's commit, which the seal's flip carries, and are written only
        // once it is durable. Written in place by the hook, they would reach the file ahead of the flip and name the new segments over the old catalog.
        _archetypeSpiPersistArmed = _pendingSchemaCommit == null;

        // Phase 4 — SCRUB (03-recovery.md §6, D1): now that the WAL window is applied, collapse every Versioned revision chain
        // to its HEAD so the consolidated base carries no pre-crash MVCC history. Runs before the seal so its mutations are
        // consolidated into the data file by the same checkpoint.
        MarkOpenPhase("Scrub");
        ScrubVersionedChains();

        // Phase 4b — the component-collection segments' orphans (#1307, REAP-02): a buffer named by nothing once the chains are their heads — one whose free a
        // checkpoint had not written, one a swept orphan named — is freed. After the scrub, which releases what dropped revisions named.
        MarkOpenPhase("Sweep.Collections");
        SweepCollectionOrphans();

        // Phase 4b' — the text segment's orphans (#1094, TXT-03): the chunk a replayed row held before the replay gave it a fresh one, a dropped revision's.
        MarkOpenPhase("Sweep.Text");
        SweepTextOrphans();

        // Phase 4c — the slots hidden when the process died (VIS-09, RB-08): free on disk with their entity ids in place, their claims and cleanups lost.
        // Before
        // the seal, so the same checkpoint writes them.
        MarkOpenPhase("ClearFreeSlots");
        ClearFreeSlotsAfterCrash();

        // Phase 5 — REBUILD (03-recovery.md §7, RB-01): repopulate every archetype's secondary indexes from the now-final chain HEADs. The indexes were emptied
        // at open on the crash path; this rebuild replaces FPI repair of torn checkpointed index pages. Before the seal so the same checkpoint consolidates the
        // rebuilt index pages.
        MarkOpenPhase("IndexRebuild");
        //
        // The per-ComponentTable half of this walk is gone (#629). Every archetype is cluster-backed, so that home receives no entries and nothing reads it —
        // rebuilding it meant enumerating every Versioned chain head in the database on every crash reopen to populate a tree no query consults. RB-01 is still
        // satisfied, by the per-archetype rebuild below, which is now the only home there is.
        // they were loaded from disk at open and never rebuilt, which left RB-04's "a derived page was discarded and rebuilt" premise false for this home —
        // a torn cluster-index node page was neither loud-failed nor rebuilt, but silently served.
        RebuildPendingClusterIndexes();

        // Phase 5b — SPATIAL (RB-01, #1054). The cell layer is derived exactly like the indexes, and the only rebuild so far — InitializeArchetypes' — saw
        // the clusters as they were BEFORE this window was applied. Replayed spawns claim cell-agnostic slots (RecoveryApplier), often into clusters that
        // rebuild never saw at all (a crash before the first checkpoint leaves the cluster segment empty at open), so the reopened database answered every
        // spatial query with nothing. Rebuilt from scratch now that cluster data is final; its per-slot check files any mixed-cell cluster's strays for
        // the first fence (Realms P0.2).
        MarkOpenPhase("Spatial.Recovery");
        RebuildSpatialLayerAfterRecovery();
        MarkOpenPhase("Suspects");

        // Phase 6 — SUSPECT RESOLUTION (03-recovery.md §9, RB-04): now that derived structures are rebuilt and chains scrubbed, classify every page that failed
        // CRC during recovery (RecoverySuspect mode). Derived/orphaned suspects are already healed (rebuilt / freed by scrub); a suspect page still holding a live
        // primary chunk is unhealable torn data → fail the open loudly. Before the seal so a loud failure aborts before the data file is rewritten.
        ResolveSuspectPrimaryPages();

        // A migration commits in the seal's flip (SCHEMA-09): the window it consumes is in the pre-migration layout, so the catalog may change only in the same
        // instant CheckpointLSN moves past it.
        if (_pendingSchemaCommit != null)
        {
            PrepareSchemaCommit();
        }

        MarkOpenPhase("Seal");
        SealRecovery(result.MaxLsn, checkpointLsn);

        if (_pendingSchemaCommit != null)
        {
            // The seal's own wait is soft and fixed; the commit's is neither — it waits for as long as the checkpoint progresses, then fails the open.
            WaitForSchemaCommit();
            CompleteSchemaCommit();
            _archetypeSpiPersistArmed = true;
        }

        // The LSNs of what was dropped are reused from here, and the archive may hold those segments: a restore must not replay them over this log. Forked before
        // they leave the log: a failure between the two finds the break again on the next open.
        if (_lastRecoveryResult.FirstDroppedSegmentId != 0)
        {
            ForkTimeline(TimelineReason.LogBreak);
        }

        WalManager.SegmentManager.RetireSetAsideSegments();

        // BKP-10's torn-tail seal, once the seal's cycle consolidated what this recovery applied and before the session's first commit: the sentinel hides
        // the torn frame's valid fence chunks, which only a CheckpointLSN past them makes safe to hide (the seal's timeout is soft and leans on re-replay).
        if (result.StoppedAtCorruption)
        {
            SealTornTail(walDir);
        }

        // Phase 6b — OCCUPANCY RE-DERIVE (03-recovery.md §7, rule CK-09): the occupancy bitmap is a DERIVED structure — post-crash it is never trusted but rebuilt
        // wholesale from the authoritative page ownership. Replaces FPI repair of a torn checkpointed occupancy page and reclaims pages a torn checkpoint leaked. Runs
        // AFTER the seal because the seal checkpoint can still grow segments (e.g. EntityMap bucket pages allocated as it flushes deferred work), so page ownership is
        // final only afterwards. The corrected bitmap is held dirty (DC > 0, so it can't be evicted stale) and consolidated by the next checkpoint / clean shutdown;
        // if this session crashes again first, recovery simply re-derives (idempotent).
        MarkOpenPhase("Occupancy");
        RederiveOccupancyOnCrash();
        MarkOpenPhase("Finish");
    }

    /// <summary>
    /// Recovery's spatial phase: drop the whole cell layer and rebuild it from the recovered cluster data, for every cluster-spatial archetype. The same
    /// fresh-grid, fresh-pool precondition <see cref="ArchetypeClusterState.RebuildSpatialStateFromData"/> documents; every realm's grid is shared by
    /// the archetypes in it, so each is reset once and every archetype refilled. An archetype this open migrated is refilled with the realm hints its
    /// migration computed (<see cref="_migrationRealmHints"/>, D12).
    /// </summary>
    private void RebuildSpatialLayerAfterRecovery()
    {
        if (_realms == null)
        {
            return;
        }

        var start = Stopwatch.GetTimestamp();
        using var guard = EpochGuard.Enter(EpochManager);
        foreach (var realm in _realms.Registered)
        {
            realm.Grid.ResetCellState();
        }

        for (var archetypeId = 0; archetypeId < _archetypeStates.Length; archetypeId++)
        {
            var clusterState = _archetypeStates[archetypeId]?.ClusterState;
            if (clusterState == null || !clusterState.SpatialSlot.HasSpatialIndex)
            {
                continue;
            }

            clusterState.ResetRealmCellPools();
            // Realm 0's grid for an unkeyed archetype; a realm-keyed one files each cluster in the realm its first entity names (Realms C1d), or in the realm
            // hint a migration of this open gave it (D12): the clusters it carved out of an old one keep that one's realm, whatever entity comes first. A
            // cluster beyond the hints — one the replay allocated — takes the first-valid-key rule; a replayed spawn may be a stray either way (D6, #1557).
            // Every cluster takes its AABB-centre cell (D11).
            ClusterHomeHint[] hints = null;
            _migrationRealmHints?.TryGetValue((ushort)archetypeId, out hints);
            clusterState.RebuildSpatialStateFromData(Realm0Grid, EpochManager, homeHints: hints);
        }

        _openClusterAabbRebuildMs += (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
    }

    /// <summary>
    /// Continues the global LSN sequence above the frontier a crash recovery just replayed (#712 / LOG-08). Separated from
    /// <see cref="RunWalV2Recovery"/> so the ordering constraint has a name: this MUST run after the recovery frontier is known and before the engine
    /// accepts its first transaction, and there is exactly one point in the open sequence that satisfies both.
    /// </summary>
    private void SeedWalFrontierAfterRecovery(long frontier)
    {
        if (frontier <= 0 || WalManager == null)
        {
            return;
        }

        WalManager.SeedRecoveryFrontier(frontier);
        LogWalFrontierSeededAfterRecovery(frontier);
    }

    /// <summary>
    /// Phase 6b — OCCUPANCY RE-DERIVE (03-recovery.md §7, rule CK-09). Rebuilds the occupancy bitmap from the authoritative page ownership
    /// (<see cref="BuildOwnedPageBitmap"/>) and adopts it wholesale via <see cref="ManagedPagedMMF.RederiveOccupancy"/>. The occupancy bitmap is derived, so a
    /// CRC-torn occupancy page is healed by replacement (the FPI substitute) and any page a torn checkpoint leaked (bit set, no claimant) is reclaimed. Builds the
    /// owned set first (it takes its own short-lived epoch scope for the directory-map walk), then performs the overwrite under a fresh epoch guard so the page writes
    /// see a stable epoch. Crash-path only; runs after the seal (see call site) so it sees the final page ownership, and the dirtied bitmap pages are held dirty until
    /// the next checkpoint / clean shutdown consolidates them.
    /// </summary>
    internal void RederiveOccupancyOnCrash()
    {
        if (DisableOccupancyRederiveForTest)
        {
            return;
        }

        // Crash path only: the caller runs under CrashRecoveryAtOpen, which is false after a clean close — the bitmap was consolidated on the way out and
        // the persisted copy is authoritative. #771 guarded this method by reading the on-disk clean flag here, but CS-02 has already cleared that flag by
        // now, so the guard never fired and every open with WAL files on disk re-derived. The gate now sits at the source, for every recovery step (#1143).
        var owned = BuildOwnedPageBitmap(out _, out var unresolvedPersistedSpis);

        // CK-09 adopts this bitmap WHOLESALE — a full replacement, not a read-then-diff — so every page it fails to attribute is written as free. That is only
        // sound when the reconstruction is total. If a persisted segment pointer could not be read, "I found no claimant" and "there is no claimant" are
        // different statements and only the second licenses the write, so refuse loudly rather than free pages that may hold live data (#771).
        if (unresolvedPersistedSpis > 0)
        {
            ThrowHelper.ThrowInvalidOp(
                $"Occupancy re-derive refused: {unresolvedPersistedSpis} persisted archetype segment pointer(s) could not be read, so the reconstructed "
                + "ownership bitmap is partial. Adopting it wholesale would mark live pages free and the next allocation could hand one to a second owner "
                + "(rule CK-09). The database is left exactly as it was on disk; run `typhon check` to see what is unreadable.");
        }

        using var guard = EpochGuard.Enter(EpochManager);
        var changeSet = MMF.CreateChangeSet();
        try
        {
            LastOpenOccupancyRederiveWordsChanged = MMF.RederiveOccupancy(owned, changeSet);
        }
        finally
        {
            changeSet.SaveChanges();
        }
    }

    /// <summary>
    /// Phase 6 — SUSPECT RESOLUTION (03-recovery.md §9, RB-04). Drains the pages that failed CRC during recovery (recorded by <see cref="PagedMMF"/> in
    /// <see cref="PageChecksumVerification.RecoverySuspect"/> mode) and decides each one's fate from the POST-apply/scrub/rebuild state:
    /// <list type="bullet">
    /// <item><b>derived</b> (Index/Spatial/Occupancy) → healed: rebuilt unconditionally (RB-01), so a torn one was discarded.</item>
    /// <item><b>orphaned primary</b> → healed: the entity was re-created in-window and scrub freed the old (torn) chunk, so the page holds no live chunk.</item>
    /// <item><b>live primary</b> → a torn page still backing an allocated chunk is unhealable lost data → <b>fail the open loudly</b> with a diagnostic bundle
    /// (RB-04); never a silent open.</item>
    /// </list>
    /// "Live primary page" is computed forward: every file page that backs an allocated chunk of a primary <see cref="ChunkBasedSegment{TStore}"/> — the same
    /// chunk→page map the rebuild uses. EntityMap pages fall out naturally (their bucket chunks are allocated ⇒ live ⇒ loud-fail; rebuild is deferred).
    /// </summary>
    private void ResolveSuspectPrimaryPages()
    {
        var suspects = MMF.DrainSuspectPages();
        if (suspects.Length == 0)
        {
            return;
        }

        var suspectSet = new HashSet<int>(suspects);
        using var guard = EpochGuard.Enter(EpochManager);

        foreach (var seg in MMF.RegisteredSegments)
        {
            if (IsDerivedSegmentKind(seg.Kind) || seg is not ChunkBasedSegment<PersistentStore> cbs)
            {
                continue; // derived → rebuilt; non-chunk segments carry no live primary chunk addressable this way
            }

            // A rebuilt EntityMap segment (crash path, RebuildEntityMapOnCrash) was discarded by ClearForRebuild and re-derived from authoritative cluster /
            // chain data, so a CRC-torn page on it is already healed — it must not trip the RB-04 loud-fail. (A non-rebuildable EntityMap — a non-cluster
            // archetype with an SV slot — is NOT in this set, so it still loud-fails: never silent-heal to a lossy map.)
            if (seg.Kind == StorageSegmentKind.EntityMap && _crashRebuiltEntityMapSegments.Contains(cbs.RootPageIndex))
            {
                continue;
            }

            var capacity = cbs.ChunkCapacity;
            for (var chunkId = 0; chunkId < capacity; chunkId++)
            {
                if (!cbs.IsChunkLive(chunkId))
                {
                    continue;
                }

                var (segPage, _) = cbs.GetChunkLocation(chunkId);
                var filePage = cbs.Pages[segPage];
                if (suspectSet.Contains(filePage))
                {
                    // RB-04: a CRC-failing primary page still backs a live chunk — its content is genuinely lost (not covered/replaced by the recovery window).
                    ThrowHelper.ThrowCorruption(
                        $"{seg.Kind}Segment",
                        filePage,
                        $"suspect {seg.Kind} page {filePage} still backs live chunk {chunkId} — unhealable torn primary data, not covered by the recovery window; "
                        + "failing the open rather than serving corrupt data (RB-04)");
                }
            }
        }

        // Any suspect not matched above is derived (rebuilt) or an orphaned primary page (in-window-replaced, scrub-freed) → healed.
    }

    /// <summary>Page classes whose CRC-failing pages are HEALED by unconditional rebuild during recovery (RB-01) rather than repaired/feared: secondary indexes,
    /// spatial indexes, and the occupancy bitmap. Everything else (component/revision content, EntityMap, collections, cluster, string table, system) is primary —
    /// a CRC failure there is heal-or-loud-fail (RB-04). Post-FPI (increment D) this predicate is the ONLY thing standing between a torn page and silent corruption,
    /// so its boundary is asserted directly by <c>SuspectPageClassification_PartitionsDerivedVsPrimary</c>. Internal for that test.</summary>
    /// <summary>
    /// True when a slot whose storage mode is (or is not, per <paramref name="transient"/>) <see cref="StorageMode.Transient"/> indexes a field matching
    /// <paramref name="ofType"/> — or any field at all when <paramref name="ofType"/> is <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// Mirrors the slot/field walk in <c>ArchetypeClusterState.InitializeIndexes</c>. The two must agree exactly: this decides which segments get allocated,
    /// that decides which segment each tree is handed, and a divergence means a field is given a segment whose stride its B+Tree asserts against (#658), or —
    /// since #655 — a Transient tree with no segment to live in at all.
    /// </remarks>
    private static bool ArchetypeIndexesField(ComponentTable[] slotToTable, bool transient, FieldType? ofType)
    {
        for (var slot = 0; slot < slotToTable.Length; slot++)
        {
            var table = slotToTable[slot];
            if ((table.StorageMode == StorageMode.Transient) != transient)
            {
                continue;
            }

            var definition = table.Definition;
            for (var i = 0; i < definition.MaxFieldId; i++)
            {
                var field = definition[i];
                if (field != null && field.HasIndex && (ofType == null || field.Type == ofType.Value))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Any non-Transient indexed <see cref="String64"/> field ⇒ the archetype needs the wider-stride persisted index segment (#658).</summary>
    private static bool ArchetypeHasIndexedString64Field(ComponentTable[] slotToTable)
        => ArchetypeIndexesField(slotToTable, false, FieldType.String64);

    /// <summary>Any indexed field on a Transient slot ⇒ the archetype needs its heap-backed index segment (#655).</summary>
    private static bool ArchetypeHasIndexedTransientField(ComponentTable[] slotToTable)
        => ArchetypeIndexesField(slotToTable, true, null);

    /// <summary>Any indexed <see cref="String64"/> field on a Transient slot ⇒ it also needs the wider-stride heap-backed segment.</summary>
    private static bool ArchetypeHasIndexedTransientString64Field(ComponentTable[] slotToTable)
        => ArchetypeIndexesField(slotToTable, true, FieldType.String64);

    internal static bool IsDerivedSegmentKind(StorageSegmentKind kind)
        => kind is StorageSegmentKind.Index or StorageSegmentKind.Spatial or StorageSegmentKind.Occupancy;

    /// <summary>
    /// The open's one index rebuild pass (RB-01 / RB-02, #656, #1588): fills, from the cluster SoA, every archetype's B+Trees the init block created empty
    /// (<see cref="ArchetypeClusterState.IndexRebuildPending"/>), and clears the flag, so no tree is filled twice in one open.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Runs once per open, where the cluster data is final: in Phase 5 of a crash open, after the replay and the scrub; on a clean open after
    /// <see cref="DrainDeferredVersionedHeadRebuilds"/>, once a migration has placed its entities and every Versioned HEAD is rebuilt. A crash open that
    /// also migrated used to fill the migrating archetype's trees in the placement and again here, over trees nothing had cleared: every unique key a
    /// conflict, every multi-value location twice.
    /// </para>
    /// <para>
    /// Rebuilding from the cluster SoA rather than from chain heads is what makes this correct for a cluster archetype whatever its slots' storage modes: the
    /// cluster slot IS the head for SingleVersion, and holds the published head for Versioned (D1). <c>ActiveClusterCount == 0</c> — an archetype whose
    /// entities were all in the lost window — leaves the empty trees alone, which is the right answer, not a skipped rebuild.
    /// </para>
    /// <para>
    /// Batch points on every open, clean ones included (CK-08): the scan holds one epoch scope, and without them every page it touches stays epoch-held, so a
    /// rebuild over more clusters than the cache stalls on back-pressure (#1183).
    /// </para>
    /// </remarks>
    private void RebuildPendingClusterIndexes()
    {
        // No scope check here: RebuildWorkers.Run refuses a coordinator that holds one, and only when an archetype has work for the workers. An open with
        // nothing pending must not fail because a transaction a closed engine left alive still holds its scope on this thread (#1268's test does that).
        // A directory of this database's own (inside the bundle, or named after it): the bundle lock makes every file in it this database's, and no rebuild
        // of this open has started, so whatever a previous process left there goes (RB-10).
        var tempDirectory = SortedIndexRebuild.TempDirectoryOf(_options.IndexRebuild, MMF.BundleDirectory);
        RebuildTempFile.Sweep(tempDirectory);
        _indexRebuildNode ??= new ResourceNode("IndexRebuild", ResourceType.Node, this);

        // The workers own their scopes and ChangeSets, saved when each phase ends and released when it fails (CK-08, RB-09); this thread holds no scope
        // while they run, or every page they touch would stay held.
        var environment = new RebuildEnvironment
        {
            Epochs = EpochManager,
            CreateChangeSet = () => MMF.CreateChangeSet(),
            BatchPoint = RecoveryBatchPoint,
            OtherFailure = ex => LogIndexRebuildWorkerFailure(ex),
            Workers = IndexRebuildWorkers(_options.IndexRebuild, MMF.CacheSlotCount),
        };
        try
        {
            foreach (var meta in OwnArchetypes())
            {
                if (!meta.HasClusterIndexes || meta.ArchetypeId >= _archetypeStates.Length)
                {
                    continue;
                }

                var clusterState = _archetypeStates[meta.ArchetypeId]?.ClusterState;
                if (clusterState is not { IndexRebuildPending: true })
                {
                    continue;
                }

                clusterState.IndexRebuildPending = false;
                if (clusterState.IndexSlots == null || clusterState.ActiveClusterCount == 0)
                {
                    continue;
                }

                var context = new SortedIndexRebuild.Context
                {
                    State = clusterState,
                    Options = _options.IndexRebuild,
                    Owner = new BufferOwner(MemoryAllocator, _indexRebuildNode),
                    TempDirectory = tempDirectory,
                    TempFileName = $"{RebuildTempFile.FilePrefix}{meta.ArchetypeId}{RebuildTempFile.Extension}",
                    Environment = environment,
                    Stats = LastOpenIndexRebuild ??= new IndexRebuildStats(),
                    Logger = _logger,
                    ArchetypeName = meta.ArchetypeType?.Name ?? meta.ArchetypeId.ToString(),
                    ArchetypeId = (ushort)Math.Min(meta.ArchetypeId, ushort.MaxValue),
                    DataFilePagesRead = () => MMF.DataFilePagesRead,
                    DataFilePagesWritten = () => MMF.DataFilePagesWritten,
                };
                NoteUniqueIndexRebuildConflicts(meta, SortedIndexRebuild.Run(context));
                LastOpenClusterIndexRebuildCount++;
            }
        }
        finally
        {
            TryRemoveEmptyDirectory(tempDirectory);
        }
    }

    /// <summary>
    /// The index rebuild's worker threads (design §D8): <see cref="IndexRebuildOptions.Workers"/>, or <c>min(ProcessorCount, 8)</c> when 0, and never more
    /// than one per 256 cache pages, so the pages all workers hold in flight stay a small part of the cache; at least one.
    /// </summary>
    internal static int IndexRebuildWorkers(IndexRebuildOptions options, int cachePages)
    {
        var wanted = options.Workers > 0 ? options.Workers : Math.Min(Environment.ProcessorCount, 8);
        return Math.Max(1, Math.Min(wanted, cachePages / 256));
    }

    /// <summary>The resource node the index rebuild's native buffers are children of, created at the first rebuild pass (#1588).</summary>
    private ResourceNode _indexRebuildNode;

    private static void TryRemoveEmptyDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).GetEnumerator().MoveNext())
            {
                Directory.Delete(directory);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Phase 4c of a crash open (VIS-09, RB-08): the slots a hidden destroy left free with their entity ids in place have those ids cleared, in every
    /// archetype's persisted clusters.
    /// </summary>
    private void ClearFreeSlotsAfterCrash()
    {
        using var guard = EpochGuard.Enter(EpochManager);
        var changeSet = MMF.CreateChangeSet();
        try
        {
            foreach (var meta in OwnArchetypes())
            {
                if (meta.ArchetypeId < _archetypeStates.Length && _archetypeStates[meta.ArchetypeId]?.ClusterState is { ClusterSegment: not null } clusterState)
                {
                    LastOpenFreeSlotsCleared += clusterState.ClearFreeSlotsAfterCrash(changeSet, () => RecoveryBatchPoint(changeSet, RecoveryPass.Scrub));
                }
            }
        }
        finally
        {
            changeSet.SaveChanges();
        }
    }

    /// <summary>The slots <see cref="ClearFreeSlotsAfterCrash"/> cleared on the last crash open. Test seam.</summary>
    internal int LastOpenFreeSlotsCleared { get; private set; }

    /// <summary>
    /// Phase 6 — SEAL (03-recovery.md §9). After the recovery window has been applied (its pages are dirty in the cache), run one
    /// checkpoint that consolidates them into the data file and advances CheckpointLSN past the window. The cycle's target LSN is
    /// the WAL's <see cref="WalManager.DurableLsn"/>, which is 0 on a freshly-opened writer — so first seed it to the replayed
    /// frontier (which IS durable on disk). The advance lets the now-redundant WAL segments recycle (CK-04), and makes the
    /// recovered state survive a SECOND crash without re-replaying. No-op when nothing past the checkpoint was replayed.
    /// </summary>
    private void SealRecovery(long frontierLsn, long checkpointLsn)
    {
        if (CheckpointManager == null)
        {
            return;
        }

        // Every pass has run: the seal's cycle is the recovery's one full cycle (CK-08).
        CheckpointManager.RecoveryInProgress = false;

        // A migration's commit rides this cycle and waits on with its own step (SCHEMA-09); 30 s in production either way.
        var sealWait = _pendingSchemaCommit != null ? SchemaCommitWaitStepForTest : RecoverySealWaitForTest;

        if (frontierLsn <= checkpointLsn)
        {
            // Nothing replayed, but the scrub and the sweep may have freed: held (CK-17) until a checkpoint writes the pages that stopped naming them. A
            // migration's commit needs the cycle too, whatever was replayed (SCHEMA-09).
            if ((MMF.QuarantinedBytes > 0 || _pendingSchemaCommit != null) && CheckpointManager.ForceCheckpointAndWait(sealWait))
            {
                MMF.DrainReleases();

                // The cycle consolidated the scrub: its TSN watermark with it, as below (#673).
                PersistNextFreeTsn();
            }

            ThrowIfRecoveryCheckpointerFailed();
            return;
        }

        // Persist the TSN watermark WITH the data the seal is consolidating. The seal's whole contract is that the data file stands on its own afterwards, and
        // the recovered revisions carry their ORIGINAL TSNs — RecoveryDriver advanced TransactionChain.NextFreeId past them (and ScrubVersionedChains raises it
        // again for anything a previous consolidating checkpoint left behind, RB-05), but that only ever reached disk on a clean shutdown. Crash here and the
        // next open reads the stale bootstrap value, snapshots BELOW the consolidated revisions, and MVCC hides every one of them: the entity is alive and its
        // components read as zeros. Data loss with no error (#673).
        WalManager.SeedDurableLsn(frontierLsn);
        // A timeout here is non-fatal: the recovered state is already correct in the page cache for this session's reads — it just
        // isn't consolidated to the data file yet, so it falls back to being re-replayed on the next open (soft recovery).
        // Recovery's frees, sealed by this cycle, freed once it covered: the open hands the transactions an allocator that reuses them (CK-17).
        if (CheckpointManager.ForceCheckpointAndWait(sealWait))
        {
            MMF.DrainReleases();
        }

        // A timeout is soft, a fatal failure is not: latched before the seal or by its own cycle, the open fails.
        ThrowIfRecoveryCheckpointerFailed();

        // Persist the TSN watermark AFTER the checkpoint, never before. The recovered revisions carry their ORIGINAL TSNs — RecoveryDriver advanced
        // TransactionChain.NextFreeId past them, and ScrubVersionedChains raises it again for anything a previous consolidating checkpoint left behind (RB-05)
        // — but that value only ever reached disk on a clean shutdown. Crash here and the next open reads the stale bootstrap value, snapshots BELOW the
        // consolidated revisions, and MVCC hides every one of them: entities alive, components reading as zeros, no error (#673).
        //
        // Ordering is not cosmetic. Writing it BEFORE ForceCheckpointAndWait takes the page-0 exclusive latch while the checkpoint thread is mid-cycle, and the
        // process dies. Every other bootstrap write in the engine happens at creation or clean shutdown, when nothing else is running.
        PersistNextFreeTsn();
    }

    /// <summary>
    /// Persists <see cref="TransactionChain.NextFreeId"/> so a later WAL-less open snapshots ABOVE every revision this seal consolidated.
    /// </summary>
    /// <remarks>
    /// Goes through <c>MutateBootstrapAndPersist</c> — the same meta-locked, atomically-flipped path the checkpoint watermarks use (CK-05). The obvious
    /// alternative, mirroring the clean-shutdown state save, is wrong here: that path takes the page-0 EXCLUSIVE latch, which is safe at shutdown when nothing
    /// else runs but races the live checkpoint thread during recovery and takes the process down. Verified by bisect — the suite crashed with the hand-rolled
    /// version and completes with this one.
    /// </remarks>
    private void PersistNextFreeTsn() => MMF.MutateBootstrapAndPersist(() => MMF.Bootstrap.SetLong(BK_NextFreeTSN, TransactionChain.NextFreeId));

    /// <summary>
    /// Rebuild per-archetype entity maps and NextEntityKey counters from persisted ComponentTable data.
    /// After a database reopen, the entity maps are empty (allocated fresh). This method scans each
    /// Versioned slot's CompRevTableSegment to discover chain heads via their EntityPK field,
    /// completely bypassing the PK B+Tree (which is no longer populated for archetype entities).
    /// </summary>
    /// <remarks>
    /// Algorithm (two-pass per slot):
    ///   Pass 1: Collect overflow chunk IDs (NextChunkId != 0) into a set.
    ///   Pass 2: Allocated chunks NOT in the overflow set are chain heads.
    ///           Read EntityPK from the header, filter by archetype, store compRevFirstChunkId.
    /// Then merge all slot maps to build EntityRecords and insert into EntityMap.
    ///
    /// SV limitation: SingleVersion components don't have CompRevTableSegment. SV slot locations
    /// can't be recovered by this scan. EntityMap persistence (the primary path) covers SV.
    /// </remarks>
    private void RebuildEntityMapsFromPersistedData()
    {
        using var guard = EpochGuard.Enter(EpochManager);

        foreach (var meta in OwnArchetypes())
        {
            var state = _archetypeStates[meta.ArchetypeId];
            if (state?.SlotToComponentTable == null)
            {
                continue;
            }

            // Crash path (03-recovery.md §7): the EntityMap is a derived-on-crash structure. The persisted EntityMap is NOT trusted on a crash — it may be
            // CRC-torn, or stale relative to this session's post-shutdown checkpoints (RebuildEntityMapsFromPersistedData's clean-reopen skip would otherwise
            // keep a stale loaded map and silently drop those entities). Discard it and re-derive every entry from the authoritative source: the cluster
            // occupancy walk for cluster archetypes, the Versioned chain heads for flat archetypes. A NON-rebuildable archetype (a non-cluster archetype that
            // still owns an SV slot) falls through to the clean/legacy path below and keeps the RB-04 loud-fail on a torn EntityMap page (never silent-heal to
            // a lossy map). This runs before WAL apply (RunWalV2Recovery), so every downstream consumer sees a freshly-derived map. (Mixed cluster archetypes:
            // RebuildVersionedHeadFromChain in InitializeArchetypes runs earlier and reads the not-yet-rebuilt EntityMap — harmless on the common
            // no-prior-shutdown crash, where the map is fresh and that pass no-ops; a prior-shutdown mixed-cluster ordering refinement is a documented residual.)
            // ...EXCEPT when this open migrated a schema. A migration allocates a FRESH EntityMap and a FRESH cluster, so there is nothing stale to discard —
            // and the crash rebuild derives its entries from cluster occupancy, which on that fresh cluster is empty. It would "rebuild" the map to nothing and
            // `continue` past RebuildClusterFromChains below, the only pass that re-places the entities. Every entity of the archetype would be gone.
            //
            // This used to be reached on every reopen after a schema change on a disk-backed WAL, i.e. every production one: the gate meant "*.wal files
            // exist", and they survive a CLEAN shutdown. It stayed invisible because TestBase defaults to InMemoryWalFileIO, which leaves the WAL directory
            // empty and the whole branch unentered (regression test: MigratingReopen_OnDiskWal_PreservesEntities). The gate now requires an unclean close
            // (#1143); the migration exclusion stays, because a crash can still precede a migrating open.
            if (WillRebuildEntityMapOnCrash(meta) && !IsMigratingArchetype(meta, state.SlotToComponentTable))
            {
                RebuildEntityMapOnCrash(meta, state);
                continue;
            }

            // Clean / legacy reopen: skip archetypes whose EntityMap was loaded from its persisted segment (O(1) reopen path), empty or not. The rebuild below
            // is for a map this open allocated: a migration's, a legacy database's, or one whose segment would not load. It used to be told apart by the
            // map being empty, which a map emptied by destroys is too — and every chain still allocated then reopened as a live entity (#1231).
            if (state.EntityMapLoaded)
            {
                // The crash rebuild above establishes the visibility summary as it walks the clusters; a clean open walks nothing, so it establishes the
                // summary here, or every snapshot scan of this session probes each entity (#1574, CLUSTERVIS-03). The restored TSN counter bounds every
                // birth on disk only after a CLEAN close, the one that persists it: an unclean close with no WAL to replay is not a crash open, and its
                // checkpointed pages can hold births above the stale counter. Nor a forced recovery open, whose replay has yet to run.
                if (_cleanShutdownAtOpen && !ForcedCrashRecoveryAtOpen)
                {
                    state.ClusterState?.EstablishVisibilityAfterCleanOpen(TransactionChain.NextFreeId);
                }
                continue;
            }

            var mapCs = MMF.CreateChangeSet();

            // A cluster-backed archetype needs CLUSTER records. Building flat ones here wrote every per-slot chain root through EntityRecordAccessor, whose
            // Location[0] sits at byte 14 — where a cluster record keeps ClusterChunkId. The roots landed on top of the cluster position and the real root
            // field stayed zero, so after a schema migration every Versioned component read back as a zeroed struct (#671). Same defect class as the
            // QueryRead one in #629: one accessor, two record shapes.
            if (meta.IsClusterEligible && state.ClusterState != null)
            {
                var setMigration = DataMovingSetMigrationOf(meta);
                var start = Stopwatch.GetTimestamp();
                var placed = RebuildClusterFromChains(meta, state, mapCs, setMigration);
                if (setMigration != null)
                {
                    NoteArchetypeSetMigrated(setMigration, placed, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }

                continue;
            }

            // Flat (legacy / non-cluster) chain-head rebuild, shared with the crash-path rebuild (RebuildEntityMapOnCrash) so the two never drift — the only
            // difference is the insert primitive (plain Insert here vs InsertDuringRebuild after a ClearForRebuild on the crash path).
            BuildFlatEntityMapEntries(meta, state, mapCs, false);
        }
    }

    /// <summary>
    /// Copies one entity's <see cref="StorageMode.SingleVersion"/> component bytes out of the pre-migration cluster into its newly claimed slot, applying the
    /// migration's field map when that component's layout changed and a straight copy when it did not.
    /// </summary>
    /// <remarks>
    /// Only SingleVersion is copied. A Versioned slot is refilled by <c>RebuildVersionedHeadFromChain</c> from the authoritative chain, and a Transient slot has
    /// no persisted bytes in either cluster. Fields dropped by the migration are simply not copied, and fields added land on the zeroed new slot — the same
    /// add/remove semantics <c>SchemaEvolutionEngine</c> gives the ComponentTable path. Each runtime slot reads the persisted slot
    /// <see cref="PreMigrationCluster.OldSlotOf"/> names, at the persisted geometry; a slot with none keeps the fresh chunk's zeros.
    /// </remarks>
    private unsafe void CopyPreMigrationSlot(ArchetypeMetadata meta, ArchetypeEngineState state, PreMigrationCluster old, byte* oldChunkBase, int oldSlotIndex,
        ArchetypeClusterInfo newLayout, byte* newClusterBase, int newSlotIndex)
    {
        var oldLayout = old.Layout;
        for (var slot = 0; slot < meta.ComponentCount; slot++)
        {
            var table = state.SlotToComponentTable[slot];
            if (table?.StorageMode != StorageMode.SingleVersion)
            {
                continue;
            }

            var o = old.OldSlotOf(slot);
            if (o == ArchetypeSetDiff.NoSlot)
            {
                continue;
            }

            var src = oldChunkBase + oldLayout.ComponentOffset(o) + oldSlotIndex * oldLayout.ComponentSize(o);
            var dst = newClusterBase + newLayout.ComponentOffset(slot) + newSlotIndex * newLayout.ComponentSize(slot);

            if (_migratedComponents == null || !_migratedComponents.TryGetValue(table.Definition.Name, out var mr))
            {
                // Untouched by this migration: same layout on both sides, so the bytes move verbatim. The sizes can still differ if a DIFFERENT component
                // resized the cluster, but this component's own size did not change — copy the smaller of the two to stay in bounds either way.
                var n = Math.Min(oldLayout.ComponentSize(o), newLayout.ComponentSize(slot));
                Buffer.MemoryCopy(src, dst, n, n);
                continue;
            }

            // A user migration chain carries no field map: its functions do the remap, here exactly as in the segment migration.
            SchemaEvolutionEngine.ConvertValue(in mr, src, oldLayout.ComponentSize(o), dst, newLayout.ComponentSize(slot), materialize: true);
        }
    }

    /// <summary>
    /// Reads the enabled state of every entity out of the EntityMap this open's migration is about to replace, for <see cref="RebuildClusterFromChains"/>
    /// (#846). One scan of the old map, and a dictionary entry per entity that lives only until the rebuild is done.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every entry is kept, all-enabled ones included, so that an entity MISSING from the snapshot means "unknown", never "all enabled". The difference
    /// matters on a migrating open after a crash: the old map is loaded tolerating a torn page wherever one is possible
    /// (<see cref="TolerateTornSegmentsAtOpen"/>), and read best-effort — a torn page loses its entries, and a lost entry must fall back to the weaker
    /// sources, not silently
    /// re-enable whatever that entity had disabled. Where no torn page is possible an unusable meta is refused instead (#1227).
    /// </para>
    /// <para>
    /// The old records are read at <paramref name="oldRecordSize"/>, the record size of the PERSISTED Versioned slot count, which the catalog records whatever
    /// this open changes (design 07 §5.3), and the snapshot keeps the persisted slot numbering. Before #1394 they were read at the current size, so no
    /// snapshot was taken whenever the Versioned count could have changed.
    /// </para>
    /// <para>
    /// A map that cannot be loaded is tolerated only where a torn page is possible (<see cref="TolerateTornSegmentsAtOpen"/>): nothing is snapshotted and
    /// the rebuild falls back to the pre-migration cluster's bits, without the §6.4 cross-check. Anywhere else it refuses the open (R11): the map is then
    /// the one image the cluster walk is validated against, and opening without it would carry entities across on their routing bits alone, silently.
    /// </para>
    /// </remarks>
    /// <exception cref="ArchetypeSchemaException">R11: the map cannot be loaded on an open where no torn page is possible.</exception>
    private void CapturePreMigrationEnabledBits(ArchetypeMetadata meta, PreMigrationCluster old, int entityMapSpi, int oldRecordSize, int oldStride)
    {
        if (FailPreMigrationEntityMapLoadForTest || !TryLoadPreMigrationSegment(entityMapSpi, oldStride, out var oldSegment))
        {
            if (TolerateTornSegmentsAtOpen)
            {
                return;
            }

            throw new ArchetypeSchemaException(meta.Name, ArchetypeSchemaErrorKind.OldClusterUnreadable,
                $"Archetype '{meta.Name}': its pre-migration entity map (SPI {entityMapSpi}, stride {oldStride}) could not be loaded, so the pre-migration "
                + "cluster cannot be validated against it nor its enabled bits carried across. Refusing to open rather than lose or zero them. Nothing of "
                + "this archetype was modified.");
        }

        using var guard = EpochGuard.Enter(EpochManager);

        // An unusable meta is tolerated only where a torn page is possible — the predicate the segment load above uses (#1227). Not CrashRecoveryAtOpen:
        // a refused clean open leaves the failed-open marker, so the next open takes the crash path with no torn page possible, and a forced repair open
        // after a clean close does too. Anywhere else it is a map this engine cannot read — an earlier format or hash — and reading it as empty would take
        // the snapshot from nothing, silently; the ordinary reopen refuses the same map.
        RawValuePagedHashMap<long, PersistentStore> oldMap;
        try
        {
            oldMap = RawValuePagedHashMap<long, PersistentStore>.Open(oldSegment, EntityMapInitialBuckets, oldRecordSize,
                tolerateDamage: TolerateTornSegmentsAtOpen);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(
                $"Schema migration of archetype '{meta.Name}' refused: its pre-migration entity map cannot be read, so its enabled bits cannot be carried "
                + "over. " + ex.Message, ex);
        }

        // Read and released (EP-02), as SnapshotEnabledBits does: the map can be larger than the cache. Indexed by the position each record names, in the
        // geometry of the pre-migration cluster (see PreMigrationRecords).
        var records = new PreMigrationRecords(ChunksInUse(old.Segment), old.Layout.ClusterSize);
        var accessor = oldMap.Segment.CreateScanAccessor();
        var action = new PreMigrationRecordSnapshotAction { Records = records };
        oldMap.ForEachEntryQuiescent(ref accessor, ref action, MMF.IsSuspectPage);
        accessor.Dispose();
        (_preMigrationRecords ??= [])[meta.ArchetypeId] = records;
    }

    /// <summary>One past the highest allocated chunk of <paramref name="segment"/> (0 for none): a segment's capacity grows by doubling, so sizing a
    /// per-slot array by it would cost up to twice the slots in use.</summary>
    private static int ChunksInUse(ChunkBasedSegment<PersistentStore> segment)
    {
        if (segment == null)
        {
            return 0;
        }

        for (var chunkId = segment.ChunkCapacity - 1; chunkId > 0; chunkId--)
        {
            if (segment.IsChunkAllocated(chunkId))
            {
                return chunkId + 1;
            }
        }

        return 0;
    }

    private struct PreMigrationRecordSnapshotAction : RawValuePagedHashMap<long, PersistentStore>.IEntryAction<long>
    {
        public PreMigrationRecords Records;

        public unsafe bool Process(long key, byte* value)
        {
            ref var header = ref ClusterEntityRecordAccessor.GetHeader(value);
            Records.Add(key, header.EnabledBits, ClusterEntityRecordAccessor.GetClusterChunkId(value), ClusterEntityRecordAccessor.GetSlotIndex(value),
                header.DiedTSN == 0);
            return true;
        }
    }

    /// <summary>
    /// Builds a migrating archetype's <see cref="PreMigrationCluster"/> from its persisted row and the persisted catalog, and loads the persisted cluster at
    /// that geometry when there is one (SCHEMA-12, design 07 §5.3).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The cluster is ALWAYS loaded when the row names one and the persisted set is not pure Transient (D7): its occupancy, in (chunk, slot) order, is the
    /// order every entity is re-placed in, and its SingleVersion bytes have no other copy. Before #1394 it was loaded only for an archetype with a
    /// SingleVersion slot, and its geometry was rebuilt from the RUNTIME slot list — the migrated components at their old size, the AllowMultiple count from
    /// the RUNTIME index set — so a migration that also added an index could not be read and was refused (#671). The catalog keeps the pre-open sizes, modes
    /// and index flags of every component until the commit (§4.2), so the refusal is gone.
    /// </para>
    /// <para>
    /// The segment is queued for release before it loads: the fresh cluster replaces it whatever happens (review M9). A load failure refuses the open (R11)
    /// rather than opening with the entities lost.
    /// </para>
    /// </remarks>
    /// <exception cref="ArchetypeSchemaException">R6: a persisted component has no catalog row. R11: the persisted cluster cannot be loaded.</exception>
    private PreMigrationCluster CapturePreMigrationCluster(ArchetypeMetadata meta, string[] persistedNames, (int ChunkId, ArchetypeR1 Arch) persisted,
        ArchetypeSetMigrationPlan set)
    {
        // A set change carries the geometry its classification already rebuilt from the same catalog; the field-only path rebuilds it here.
        ArchetypeClusterInfo layout;
        StorageMode[] modes;
        ushort versionedMask;
        if (set is { MovesData: true })
        {
            layout = set.OldLayout;
            modes = set.OldStorageModes;
            versionedMask = set.OldVersionedSlotMask;
        }
        else
        {
            layout = BuildPersistedLayout(persistedNames, meta.Name, out modes, out versionedMask, out _);
        }

        var old = new PreMigrationCluster
        {
            Layout = layout,
            SegmentSpi = persisted.Arch.ClusterSegmentSPI,
            RecordSize = ClusterEntityRecordAccessor.RecordSize(BitOperations.PopCount(versionedMask)),
            // Each runtime slot reads the persisted slot its component NAME held (SCHEMA-11). The field-only path has the identity: its persisted names ARE
            // the runtime names, since ClassifyArchetypeSchema opens nothing else without a set change.
            NewToOld = set is { MovesData: true } ? set.Diff.NewToOld : null,
        };
        (_preMigrationClusters ??= [])[meta.ArchetypeId] = old;

        // A pure-Transient archetype persists no cluster: nothing survived the close.
        var pureTransient = modes.Length > 0;
        for (var o = 0; o < modes.Length && pureTransient; o++)
        {
            pureTransient = modes[o] == StorageMode.Transient;
        }

        if (old.SegmentSpi <= 0 || pureTransient)
        {
            return old;
        }

        (_abandonedMigrationSegments ??= []).Add((old.SegmentSpi, layout.ClusterStride));
        if (!TryLoadPreMigrationSegment(old.SegmentSpi, layout.ClusterStride, out var segment))
        {
            throw OldClusterUnreadable(meta.Name, old, "could not be loaded");
        }

        old.Segment = segment;
        return old;
    }

    /// <summary>
    /// Loads a migrating archetype's pre-migration segment (its cluster or its EntityMap), or takes the one a previous, interrupted pass of this open
    /// loaded: a repeat <see cref="InitializeArchetypes"/> (#790) after one that stopped mid-build finds it registered, and a second registration is
    /// refused. Nothing of an abandoned segment is written before the release, so the registered one still holds the persisted image.
    /// </summary>
    private bool TryLoadPreMigrationSegment(int rootPageIndex, int stride, out ChunkBasedSegment<PersistentStore> segment)
        => MMF.TryGetLoadedChunkBasedSegment(rootPageIndex, out segment) || MMF.TryLoadChunkBasedSegment(rootPageIndex, stride, out segment,
            TolerateTornSegmentsAtOpen);

    /// <summary>
    /// The cluster geometry an archetype was persisted at, rebuilt from the persisted catalog (design 07 §5.3, D8): per persisted slot, the component's
    /// <see cref="ComponentR1.CompSize"/> and <see cref="ComponentR1.StorageMode"/>, and its <c>HasIndex &amp;&amp; IndexAllowMultiple</c> fields in
    /// <see cref="FieldR1"/> for the element-id tail.
    /// </summary>
    /// <remarks>
    /// Exact during an open: the catalog keeps the PRE-open row of every migrated component (a migrated row is staged and applied only by the commit), and an
    /// AllowMultiple index change always comes with a migration, since it moves the component's stride (§4.2). The integrity scanner derives the same
    /// layout from the same rows (<c>ClusterLayoutReader</c>). For the field-only path the names are the runtime names, and the sizes reproduce the old
    /// <c>OldCompSize</c> substitution.
    /// </remarks>
    /// <exception cref="ArchetypeSchemaException">R6: a name has no catalog row.</exception>
    internal ArchetypeClusterInfo BuildPersistedLayout(string[] oldNames, string archetypeName, out StorageMode[] modes, out ushort versionedMask,
        out ushort transientMask)
    {
        var sizes = new int[oldNames.Length];
        modes = new StorageMode[oldNames.Length];
        versionedMask = 0;
        transientMask = 0;
        var multipleIndexedFieldCount = 0;
        for (var o = 0; o < oldNames.Length; o++)
        {
            if (_persistedComponents == null || !_persistedComponents.TryGetValue(oldNames[o], out var row))
            {
                throw new ArchetypeSchemaException(archetypeName, ArchetypeSchemaErrorKind.CatalogRowMissing,
                    $"Archetype '{archetypeName}' stores component '{oldNames[o]}' in slot {o}, but the catalog holds no row for it, so the stored cluster "
                    + "layout cannot be reconstructed. Nothing of this archetype was modified.");
            }

            sizes[o] = row.Comp.CompSize;
            modes[o] = (StorageMode)row.Comp.StorageMode;
            if (modes[o] == StorageMode.Versioned)
            {
                versionedMask |= (ushort)(1 << o);
            }
            else if (modes[o] == StorageMode.Transient)
            {
                transientMask |= (ushort)(1 << o);
            }

            if (_persistedFieldsByComponent != null && _persistedFieldsByComponent.TryGetValue(oldNames[o], out var fields))
            {
                for (var f = 0; f < fields.Length; f++)
                {
                    if (fields[f].HasIndex && fields[f].IndexAllowMultiple)
                    {
                        multipleIndexedFieldCount++;
                    }
                }
            }
        }

        AdjustPersistedLayoutSizesForTest?.Invoke(archetypeName, sizes);
        return ArchetypeClusterInfo.Compute(oldNames.Length, sizes, multipleIndexedFieldCount, versionedMask, transientMask);
    }

    /// <summary>R11 (design 07 §8): the pre-migration cluster cannot be loaded, or fails the §6.4 validation.</summary>
    private static ArchetypeSchemaException OldClusterUnreadable(string archetypeName, PreMigrationCluster old, string reason)
        => new(archetypeName, ArchetypeSchemaErrorKind.OldClusterUnreadable,
            $"Archetype '{archetypeName}': its pre-migration cluster (SPI {old.SegmentSpi}, stride {old.Layout.ClusterStride}) {reason}, so its entities "
            + "cannot be carried across. Refusing to open rather than lose or zero them. Nothing of this archetype was modified.");
    /// <summary>
    /// Frees every segment this open abandoned to a schema migration, once the migration rebuild has finished reading them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Runs after <see cref="RebuildClusterFromChains"/> has consumed the pre-migration clusters and before the archetype rows are re-persisted. Uses
    /// <c>ManagedPagedMMF.DeleteSegment</c> rather than a raw page free because the CK-05 directory twins and the map-extension pages are bit-set in the
    /// occupancy map but live in no segment's <c>Pages</c> list — freeing only <c>Pages</c> would leave them set forever, which is the very leak this method
    /// exists to close. Its "no concurrent reader" precondition holds by construction: this is the single-threaded open path.
    /// </para>
    /// <para>
    /// A pre-migration cluster is already registered (<see cref="CapturePreMigrationCluster"/> loads it for every migrating archetype, SCHEMA-12), and so is
    /// an EntityMap whose records were snapshotted (<see cref="CapturePreMigrationEnabledBits"/>); both delete directly. Everything else — an EntityMap that
    /// could not be snapshotted, an index segment a migration reallocated around — was never loaded, so it is loaded here first, purely to obtain its page
    /// list. That load is best-effort and every failure is swallowed: reclaiming pages must never be able to fail an open that would otherwise succeed. The
    /// cost of giving up is the orphan we already had.
    /// </para>
    /// <para>
    /// <b>Crash window, accepted deliberately.</b> The replacement SPI does not reach <c>ArchetypeR1</c> until the first checkpoint
    /// (<see cref="PersistArchetypeState"/>, armed at the end of this open), so a crash between here and there leaves the persisted row naming pages that are
    /// now free. This is the same window <c>SchemaEvolutionEngine.cs:418</c> already accepts when it deletes the old component and revision segments
    /// ("best-effort cleanup"); closing it is migration atomicity, a larger problem than segment lifetime.
    /// </para>
    /// </remarks>
    private void ReleaseAbandonedMigrationSegments()
    {
        var abandoned = _abandonedMigrationSegments;
        _abandonedMigrationSegments = null;
        _preMigrationClusters = null; // the rebuild is done with them; the loop below frees the segments themselves
        _preMigrationRecords = null;

        if (abandoned == null)
        {
            return;
        }

        var cs = MMF.CreateChangeSet();
        // A repeat InitializeArchetypes (#790) after an interrupted pass records a segment twice: release it once, never free a page list a second time.
        var released = new HashSet<int>();
        try
        {
            for (var i = 0; i < abandoned.Count; i++)
            {
                var (rootPageIndex, stride) = abandoned[i];
                if (!released.Add(rootPageIndex))
                {
                    continue;
                }

                if (MMF.DeleteSegment(rootPageIndex, cs))
                {
                    continue;
                }

                try
                {
                    // tolerateTorn: true unconditionally, not gated on CrashRecoveryAtOpen like every other load in this file. Those loads gate on it because
                    // they go on to READ the segment and a torn one must not be trusted; this one wants nothing but the page list, and a segment we are about
                    // to delete has no content left to be wrong about.
                    if (MMF.TryLoadChunkBasedSegment(rootPageIndex, stride, out _, true))
                    {
                        MMF.DeleteSegment(rootPageIndex, cs);
                    }
                }
                catch (Exception ex)
                {
                    // Broad on purpose, and the one place in this file where that is right: the only thing lost is a page reclaim, and the alternative is an
                    // engine that refuses to open a perfectly readable database because it could not tidy up after itself. The pages stay orphaned, which is
                    // exactly the state this method was written to improve on — never a state it can make worse.
                    LogAbandonedSegmentReleaseFailed(rootPageIndex, stride, ex.GetType().Name, ex.Message);
                }
            }
        }
        finally
        {
            cs.SaveChanges();
        }
    }

    /// <summary>One non-empty old cluster, in ascending chunk order, and its home (design 07 §6.3). Its entities are its occupied slots, re-read by the
    /// placement.</summary>
    private struct RebuildGroup
    {
        public int OldChunk;
        public RebuildHomeKey Home;
        public bool HasRealmHint;
        public ushort Realm;
    }

    /// <summary>
    /// The home of an old cluster (design 07 §6.3): its realm and the cell holding the centre of the box of its in-realm entity centres. Two consecutive old
    /// clusters may share new clusters iff their keys are equal. <see cref="Unique"/> is the group's own index when no shareable home could be read — the
    /// spatial field has no bytes in the old cluster, or no centre is finite — so that group closes on both sides (the strict form); -1 otherwise.
    /// </summary>
    private readonly record struct RebuildHomeKey(int Unique, ushort Realm, int CellX, int CellY, int CellZ);

    /// <summary>Everything one migrating archetype's placement reads, built once per archetype.</summary>
    private sealed class MigrationRebuildSources
    {
        public PreMigrationCluster Old;
        public Dictionary<long, int>[] ChainHeads;
        public int[] HeadHits;
        public PreMigrationRecords Records;
    }

    /// <summary>
    /// How <see cref="RebuildClusterFromChains"/> reads a spatial archetype's home keys out of its pre-migration cluster (design 07 §6.3): the spatial field
    /// and the realm key at the persisted geometry, through the migration's conversion when their component changed layout in this open.
    /// </summary>
    private sealed class OldSpatialReader
    {
        public ArchetypeClusterState State;
        public PreMigrationCluster Old;
        public SpatialGrid Realm0Grid;
        public bool Keyed;
        public bool CellFromBytes;
        public bool RealmFromBytes;
        public int SpatialSlot;
        public int SpatialOldSlot;
        public int SpatialNewSize;
        public int FieldOffset;
        public SpatialFieldType FieldType;
        public bool SpatialMigrated;
        public MigrationResult SpatialMigration;
        public int RealmSlot;
        public int RealmOldSlot;
        public int RealmNewSize;
        public int RealmOffset;
        public bool RealmMigrated;
        public MigrationResult RealmMigration;

        /// <summary>The scratch each conversion needs: zero when neither component changed layout.</summary>
        public int ScratchSize => (SpatialMigrated ? SpatialNewSize : 0) + (RealmMigrated ? RealmNewSize : 0);

        /// <summary>
        /// The home key of the old cluster at <paramref name="chunkBase"/>: the realm of its first valid key in slot order, and the AABB-centre cell of its
        /// in-realm finite centres in that realm's grid. <paramref name="scratch"/> holds <see cref="ScratchSize"/> bytes.
        /// </summary>
        public unsafe RebuildHomeKey HomeOf(byte* chunkBase, ulong occupancy, int group, byte* scratch, out bool hasRealmHint, out ushort realm)
        {
            hasRealmHint = false;
            realm = 0;
            var spatialScratch = scratch;
            var realmScratch = scratch + (SpatialMigrated ? SpatialNewSize : 0);
            SpatialGrid grid;
            if (Keyed)
            {
                if (!RealmFromBytes)
                {
                    return new RebuildHomeKey(group, 0, 0, 0, 0);
                }

                for (var rest = occupancy; rest != 0 && !hasRealmHint; rest &= rest - 1)
                {
                    var key = RealmKeyAt(chunkBase, BitOperations.TrailingZeroCount(rest), realmScratch);
                    if (State.IsValidRealmForEntity(key))
                    {
                        realm = key;
                        hasRealmHint = true;
                    }
                }

                if (!hasRealmHint)
                {
                    return new RebuildHomeKey(group, 0, 0, 0, 0);   // no valid key: the rebuild refuses the cluster, naming its realm (RLM-01)
                }

                grid = State.GridOfRealm(realm);
            }
            else
            {
                grid = Realm0Grid;
                realm = grid.Realm.Value;
            }

            if (!CellFromBytes)
            {
                return new RebuildHomeKey(group, realm, 0, 0, 0);
            }

            var box = SpatialCentreBox.Empty;
            for (var rest = occupancy; rest != 0; rest &= rest - 1)
            {
                var slot = BitOperations.TrailingZeroCount(rest);
                if (Keyed && RealmKeyAt(chunkBase, slot, realmScratch) != realm)
                {
                    continue;
                }

                var field = ComponentAt(chunkBase, slot, SpatialSlot, SpatialOldSlot, SpatialNewSize, SpatialMigrated, in SpatialMigration, spatialScratch)
                            + FieldOffset;
                SpatialGrid.ReadSpatialCenter3D(field, FieldType, out var x, out var y, out var z);
                box.Add(x, y, z);
            }

            return box.TryGetCell(grid, out var cellX, out var cellY, out var cellZ)
                ? new RebuildHomeKey(-1, realm, cellX, cellY, cellZ)
                : new RebuildHomeKey(group, realm, 0, 0, 0);
        }

        private unsafe ushort RealmKeyAt(byte* chunkBase, int slot, byte* scratch) =>
            *(ushort*)(ComponentAt(chunkBase, slot, RealmSlot, RealmOldSlot, RealmNewSize, RealmMigrated, in RealmMigration, scratch) + RealmOffset);

        /// <summary>The bytes of one old slot's component in its RUNTIME layout: in place when its layout did not change, converted into scratch
        /// otherwise.</summary>
        private unsafe byte* ComponentAt(byte* chunkBase, int entitySlot, int slot, int oldSlot, int newSize, bool migrated, in MigrationResult migration,
            byte* scratch)
        {
            var src = chunkBase + Old.Layout.ComponentOffset(oldSlot) + entitySlot * Old.Layout.ComponentSize(oldSlot);
            if (!migrated)
            {
                return src;
            }

            new Span<byte>(scratch, newSize).Clear();
            SchemaEvolutionEngine.ConvertValue(in migration, src, Old.Layout.ComponentSize(oldSlot), scratch, newSize, materialize: false);
            return scratch;
        }
    }

    /// <summary>
    /// Re-places every live entity of a migrating cluster-backed archetype into its fresh cluster, in OLD (chunk, slot) order, and writes the matching
    /// EntityMap records (SCHEMA-12, design 07 §6.1).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Runs when the persisted EntityMap could not be reused — after a schema migration, which invalidates both the map and the cluster laid out for the old
    /// component sizes. Membership is the pre-migration cluster's occupancy, plus any Versioned chain head it does not hold; the chains carry every
    /// Versioned value and the old cluster every SingleVersion value, which has no other copy (#671).
    /// </para>
    /// <para>
    /// <b>Placement (D7).</b> Phase 1 walks the old cluster in ascending (chunk, slot) order into one array, validating every occupied slot's entity id —
    /// non-zero, carrying this archetype's routing id — before anything is claimed (§6.4): a mis-strided read yields words that almost never carry the
    /// right routing id, and the refusal (R11) leaves the fresh segments unused and the file the pre-migration image. Phase 2 claims in that order through
    /// <see cref="ArchetypeClusterState.ClaimSlotForRebuild"/>, which fills a cluster ascending: a non-spatial archetype is packed densely; a spatial one
    /// closes the current cluster at an old-cluster boundary iff the home key (realm, AABB-centre cell) changes, so no new cluster mixes two homes and the
    /// rebuild, which maps every cluster to its AABB-centre cell (D11), files no stray. Phase 3 appends the entities found only through a chain head
    /// (§6.2). Before #1394 the claim ran in HashSet order, cell-agnostic: a migrated spatial world had cells mixed in every cluster, and the first tick
    /// fence migrated most of it.
    /// </para>
    /// <para>
    /// Only positions, chain roots, enabled bits and SingleVersion bytes are written here. The HEAD bytes of each Versioned slot are filled by
    /// <see cref="ArchetypeClusterState.RebuildVersionedHeadFromChain"/>, then the spatial layer with each new cluster's realm hint, the per-archetype
    /// B+Trees later, once, by <see cref="RebuildPendingClusterIndexes"/> (#1588) — each over the previous one's
    /// output.
    /// </para>
    /// </remarks>
    /// <param name="meta">The archetype.</param>
    /// <param name="state">Its engine state, with the fresh EntityMap and cluster.</param>
    /// <param name="cs">The change set the placement goes through.</param>
    /// <param name="set">Its component-set migration (SCHEMA-11), or null: a field migration, or the legacy rebuild of a map that could not be loaded.</param>
    /// <returns>The entities placed.</returns>
    /// <exception cref="ArchetypeSchemaException">R11: an occupied slot of the pre-migration cluster fails the §6.4 validation. R9: an added Versioned slot
    /// already has chain heads for this routing id whose entity is placed. R7: an added component's unique dense index on more than one entity. R12: an
    /// added component carrying the spatial field or the realm key of a populated archetype. R7 and R12 count the chain-only entities too. All before the
    /// first claim.</exception>
    private unsafe int RebuildClusterFromChains(ArchetypeMetadata meta, ArchetypeEngineState state, ChangeSet cs, ArchetypeSetMigrationPlan set)
    {
        var clusterState = state.ClusterState;
        var layout = clusterState.Layout;
        var slotToVi = layout.SlotToVersionedIndex;
        if (clusterState.ClusterSegment == null)
        {
            return 0;
        }

        PreMigrationCluster old = null;
        _preMigrationClusters?.TryGetValue(meta.ArchetypeId, out old);
        var oldSegment = old?.Segment;
        if (oldSegment == null && (meta.VersionedSlotMask == 0 || slotToVi == null))
        {
            return 0;
        }

        var routingId = RoutingIdOf(meta);
        var sources = new MigrationRebuildSources
        {
            Old = old,
            ChainHeads = CollectMigrationChainHeads(meta, state, slotToVi, routingId),
            HeadHits = new int[meta.ComponentCount],
        };
        _preMigrationRecords?.TryGetValue(meta.ArchetypeId, out sources.Records);

        var spatial = meta.HasClusterSpatial && _realms != null && clusterState.SpatialSlot.HasSpatialIndex
            ? CreateOldSpatialReader(state, old)
            : null;

        var recordBuf = stackalloc byte[ClusterEntityRecordAccessor.RecordSize(meta.VersionedSlotCount)];
        var clusterAccessor = clusterState.ClusterSegment.CreateChunkAccessor(cs);
        var mapAccessor = state.EntityMap.Segment.CreateChunkAccessor(cs);
        // One accessor over the old cluster for the whole pass, both phases.
        var oldAccessor = oldSegment != null ? oldSegment.CreateChunkAccessor(cs) : default;
        var placement = RecordRebuildPlacementForTest ? new Dictionary<int, List<int>>() : null;
        List<(int ChunkId, ushort Realm)> realmHints = null;
        long maxEntityKey = 0;
        var placedCount = 0;

        try
        {
            // ─── Phase 1 (and 1b): old order and home keys, the whole old cluster validated before the first claim ───
            // One group per non-empty old cluster, no per-entity array: Phase 2 re-reads each old cluster's occupancy and entity ids in the same order, from
            // the chunk it reads the SingleVersion bytes out of anyway (an array of the walked entities cost 16 B per entity plus its doubling, measured).
            var groups = new List<RebuildGroup>(oldSegment?.AllocatedChunkCount ?? 0);
            var walked = 0;
            if (oldSegment != null)
            {
                var scratchSize = spatial?.ScratchSize ?? 0;
                var scratch = stackalloc byte[Math.Max(scratchSize, 1)];
                // The recorded positions check the walk wherever the map and the cluster are one image: everywhere but an open after an unclean close,
                // where a checkpoint is not page-consistent across segments (§6.2). Not CrashRecoveryAtOpen: the open after a refused one takes the crash
                // path too (the failed-open marker), with the file as the last clean close left it, and gating on it made R11 single-shot.
                walked = CollectPreMigrationOrder(meta, old, routingId, TolerateTornSegmentsAtOpen ? null : sources.Records, spatial, scratch,
                    ref oldAccessor, groups);
            }

            // The refusals that need the entity count or the placed set, still before the first claim. Each counts every entity this placement places,
            // the chain-only ones included (§6.2): R7 and R12 because a chain-only entity is absent in the added component too, R9 because it counts only
            // the stale chains of placed entities. So when one of them can fire, the chain-only set is collected now rather than after Phase 2. The walked
            // entities' ids, which both need as a set, are gathered only then.
            List<long> orphans = null;
            HashSet<long> walkedIds = null;
            var orphansCollected = false;
            if (set != null)
            {
                var staleChains = AddedSlotHasChainHeads(set, sources.ChainHeads);
                // On a crash open R7 and R12 wait for the WAL window, which can spawn and destroy entities of the archetype: only its end says the population
                // (ThrowIfSetMigrationPopulationsRefused, called by the replay before any record is applied).
                var checkPopulation = !CrashRecoveryAtOpen && AddsPopulationSensitiveComponent(state, set);
                if (staleChains || checkPopulation)
                {
                    if (HasChainOnlyCandidates(sources, set, exhaustive: true))
                    {
                        walkedIds = WalkedEntityIds(old, groups, ref oldAccessor, walked);
                        orphans = CollectChainOnlyEntities(state, sources, walkedIds, set);
                    }

                    orphansCollected = true;
                }

                if (checkPopulation)
                {
                    var population = walked + (orphans?.Count ?? 0);
                    ThrowIfAddedUniqueDenseIndex(meta, state, set, population, 0, crashOpen: false);
                    ThrowIfAddedComponentCarriesPlacement(meta, state, set, population, 0, crashOpen: false);
                }

                if (staleChains)
                {
                    // The walked ids plus the chain-only ones (CollectChainOnlyEntities added those to the set): every entity the placement places.
                    walkedIds ??= WalkedEntityIds(old, groups, ref oldAccessor, walked);
                    ThrowIfAddedVersionedSlotHasChains(meta, state, set, sources.ChainHeads, walkedIds, routingId);
                }
            }

            // ─── Phase 2: place group by group, in old order ───
            var entityIdsOffset = old?.Layout.EntityIdsOffset ?? 0;
            var lastHintedChunk = -1;
            for (var g = 0; g < groups.Count; g++)
            {
                var group = groups[g];
                // A spatial archetype closes the current cluster where the home key changes; a non-spatial one never closes, so it packs densely.
                var start = spatial != null && (g == 0 || group.Home != groups[g - 1].Home);
                for (var rest = *(ulong*)oldAccessor.GetChunkAddress(group.OldChunk); rest != 0; rest &= rest - 1)
                {
                    var slot = BitOperations.TrailingZeroCount(rest);
                    var oldChunkBase = oldAccessor.GetChunkAddress(group.OldChunk);
                    var entityPK = *(long*)(oldChunkBase + entityIdsOffset + slot * 8);
                    var chunkId = PlaceRebuiltEntity(meta, state, cs, ref clusterAccessor, ref mapAccessor, recordBuf, sources, entityPK, oldChunkBase,
                        group.OldChunk, slot, start);
                    start = false;
                    if (placement != null)
                    {
                        NotePlacement(placement, chunkId, group.OldChunk);
                    }

                    // One hint per new cluster: a run of entities lands in one cluster, and the hints are indexed by cluster.
                    if (group.HasRealmHint && spatial is { Keyed: true } && chunkId != lastHintedChunk)
                    {
                        (realmHints ??= []).Add((chunkId, group.Realm));
                        lastHintedChunk = chunkId;
                    }

                    maxEntityKey = Math.Max(maxEntityKey, EntityId.FromRaw(entityPK).EntityKey);
                    placedCount++;
                }
            }

            // ─── Phase 3: entities found only through a chain head, after every old cluster ───
            if (!orphansCollected && HasChainOnlyCandidates(sources, set, exhaustive: false))
            {
                walkedIds ??= WalkedEntityIds(old, groups, ref oldAccessor, walked);
                orphans = CollectChainOnlyEntities(state, sources, walkedIds, set);
            }

            if (orphans != null)
            {
                var start = true;
                for (var i = 0; i < orphans.Count; i++)
                {
                    var chunkId = PlaceRebuiltEntity(meta, state, cs, ref clusterAccessor, ref mapAccessor, recordBuf, sources, orphans[i], null, -1, -1,
                        start);
                    start = false;
                    if (placement != null)
                    {
                        NotePlacement(placement, chunkId, -1);
                    }

                    maxEntityKey = Math.Max(maxEntityKey, EntityId.FromRaw(orphans[i]).EntityKey);
                    placedCount++;
                }

                // Counted for a migration only. Without a pre-migration descriptor this is the legacy rebuild of a map the open could not load, whose cluster
                // was not kept either: every entity is chain-only there by construction, as it always was.
                if (old != null)
                {
                    LastOpenMigrationOrphanChainEntities += orphans.Count;
                    // An open after an unclean close can hold them legitimately: a checkpoint is not page-consistent across segments (§6.2, D6). An open
                    // over one image cannot, the crash-path open after a refused one included.
                    if (!TolerateTornSegmentsAtOpen)
                    {
                        LogMigrationChainOnlyEntities(meta.Name, orphans.Count);
                    }
                }
            }
        }
        finally
        {
            if (oldSegment != null)
            {
                oldAccessor.Dispose();
            }

            mapAccessor.Dispose();
            clusterAccessor.Dispose();
        }

        if (maxEntityKey >= state.NextEntityKey)
        {
            state.NextEntityKey = maxEntityKey;
        }

        if (old != null && placement != null)
        {
            (LastOpenRebuildPlacementMap ??= [])[meta.ArchetypeId] = placement;
        }

        // Order matters. The placement established WHERE each entity lives; the Versioned slots themselves are still zeroed, because their bytes live in the
        // revision chains. Fill the HEADs from those chains first, then build the indexes over real values — indexing first yields one entry per zeroed
        // slot. Untrusted, and here the reason is circularity rather than durability: the placement SET each Versioned slot's enabled bit only where the
        // entity had a chain head, so the bit carries no information independent of the root being classified. A slot the set migration added has no root
        // on any entity by design (D5), and is classified as such rather than warned about.
        clusterState.RebuildVersionedHeadFromChain(meta, state, cs, false, out var headSkips, addedSlotMask: set?.Diff.AddedMask ?? 0);
        NoteVersionedHeadRebuildSkips(meta, in headSkips);

        // No index rebuild here. Every entity just moved to a new (clusterChunkId, slotIndex), and a per-archetype index entry IS a cluster position, but this
        // open allocated the archetype fresh segments, so its trees were created empty and are pending: RebuildPendingClusterIndexes fills them once, after
        // this HEAD rebuild on a clean open and after the replay on a crash one. Rebuilt here too, a crash open indexed every entity twice (#1588).
        Debug.Assert(clusterState.IndexSlots == null || clusterState.IndexRebuildPending, "a re-placed archetype's trees are pending a rebuild");

        // Spatial state is the third derived structure over cluster data, and its normal rebuild runs inside InitializeArchetypes — before this method has
        // placed anything, so it would have seen an empty cluster. Redo it here or the archetype reopens with entities present and every spatial query empty.
        // Each new cluster carries its old clusters' realm, so a cluster carved from an old one never flips realm on a realm stray (§4.6); the hints are kept
        // for the crash open's recovery rebuild (D12).
        if (spatial != null && clusterState.ActiveClusterCount > 0)
        {
            var hints = BuildRealmHints(realmHints);
            if (hints != null)
            {
                (_migrationRealmHints ??= [])[meta.ArchetypeId] = hints;
            }

            clusterState.RebuildSpatialStateFromData(Realm0Grid, EpochManager, homeHints: hints);
        }

        cs.SaveChanges();
        return placedCount;
    }

    /// <summary>
    /// Phase 1 of <see cref="RebuildClusterFromChains"/>: the pre-migration cluster in ascending (chunk, slot) order, one group per non-empty old cluster with
    /// its home key when the archetype is spatial, every occupied slot validated (design 07 §6.4).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two checks per occupied slot, both before the first claim. Its entity id must be non-zero and carry this archetype's routing id. And, when
    /// <paramref name="records"/> is given (any open where no torn page is possible — a clean open, and the crash-path open after a refused or a forced one —
    /// where the pre-migration EntityMap and cluster are one checkpoint's image), the entity's record
    /// must name this very (chunk, slot), and every live record must be met by the walk.
    /// </para>
    /// <para>
    /// The second check is what makes the validation sound. The entity-id tail sits at <c>8 + 8·C</c>, whatever the component sizes, and a cluster that
    /// fills a page starts at the page's first byte, so a reconstruction with the wrong stride can still read every id it visits correctly — while
    /// visiting the wrong chunks (measured: a stride grown from five clusters a page to one walked chunks 0, 5, 10 … as 0, 1, 2 …, every id valid, four
    /// clusters in five skipped, their entities left to the chain-only pass with their SingleVersion bytes zeroed).
    /// </para>
    /// </remarks>
    /// <returns>The entities walked: the occupied slots of every group.</returns>
    /// <exception cref="ArchetypeSchemaException">R11: an occupied slot beyond the cluster size, a zero entity id, another archetype's routing id, a slot its
    /// record does not name, or a live record the walk never met.</exception>
    private unsafe int CollectPreMigrationOrder(ArchetypeMetadata meta, PreMigrationCluster old, ushort routingId, PreMigrationRecords records,
        OldSpatialReader spatial, byte* scratch, ref ChunkAccessor<PersistentStore> oldAccessor, List<RebuildGroup> groups)
    {
        var walked = 0;
        var liveRecordsMet = 0;
        var segment = old.Segment;
        var entityIdsOffset = old.Layout.EntityIdsOffset;
        var fullMask = old.Layout.FullMask;
        // Chunk 0 is the segment's reserved chunk, never a cluster (ScanActiveChunks skips it too).
        for (var chunkId = 1; chunkId < segment.ChunkCapacity; chunkId++)
        {
            if (!segment.IsChunkAllocated(chunkId))
            {
                continue;
            }

            var chunkBase = oldAccessor.GetChunkAddress(chunkId);
            var occupancy = *(ulong*)chunkBase;
            if (occupancy == 0)
            {
                continue;
            }

            // A cluster never holds a bit past its size: one here means the occupancy word was read through the wrong geometry.
            if ((occupancy & ~fullMask) != 0)
            {
                throw OldClusterUnreadable(meta.Name, old,
                    $"has chunk {chunkId} occupied beyond its cluster size of {old.Layout.ClusterSize} (occupancy 0x{occupancy:X16}); the geometry rebuilt "
                    + "from the catalog does not match what the cluster was written at");
            }

            var group = new RebuildGroup { OldChunk = chunkId };
            for (var rest = occupancy; rest != 0; rest &= rest - 1)
            {
                var slot = BitOperations.TrailingZeroCount(rest);
                var entityPK = *(long*)(chunkBase + entityIdsOffset + slot * 8);

                // A live slot ALWAYS carries its entity id — spawn and the rebuild both write the tail — and that id carries the archetype's routing id. A
                // word failing either test means the geometry this cluster is read through is WRONG. Skipping was the dangerous choice (every SingleVersion
                // component silently zeroed); refusing converts the whole class into a loud error and validates the reconstruction instead of predicting
                // what can invalidate it — TryLoadChunkBasedSegment takes the stride from its caller and never checks it.
                if (entityPK == 0 || (ushort)entityPK != routingId)
                {
                    throw OldClusterUnreadable(meta.Name, old,
                        $"has chunk {chunkId} slot {slot} occupied by entity id 0x{entityPK:X16}, which "
                        + (entityPK == 0 ? "is zero" : $"carries routing id {(ushort)entityPK}, not this archetype's {routingId}")
                        + "; the geometry rebuilt from the catalog does not match what the cluster was written at");
                }

                if (records != null)
                {
                    var entityKey = EntityId.FromRaw(entityPK).EntityKey;
                    if (!records.TryGet(chunkId, slot, entityKey, out var record))
                    {
                        throw OldClusterUnreadable(meta.Name, old,
                            $"has chunk {chunkId} slot {slot} occupied by entity id 0x{entityPK:X16}, which has no pre-migration record; the geometry rebuilt "
                            + "from the catalog does not match what the cluster was written at");
                    }

                    if (record.ClusterChunkId != chunkId || record.SlotIndex != slot)
                    {
                        throw OldClusterUnreadable(meta.Name, old,
                            $"has chunk {chunkId} slot {slot} occupied by entity id 0x{entityPK:X16}, whose pre-migration record places it at chunk "
                            + $"{record.ClusterChunkId} slot {record.SlotIndex}; the geometry rebuilt from the catalog does not match what the cluster was "
                            + "written at");
                    }

                    liveRecordsMet += record.Live ? 1 : 0;
                }

                walked++;
            }

            if (spatial != null)
            {
                group.Home = spatial.HomeOf(chunkBase, occupancy, groups.Count, scratch, out group.HasRealmHint, out group.Realm);
            }

            groups.Add(group);
        }

        if (records != null && liveRecordsMet != records.LiveCount)
        {
            throw OldClusterUnreadable(meta.Name, old,
                $"holds {liveRecordsMet} of the {records.LiveCount} live entities its pre-migration entity map records; the geometry rebuilt from the catalog "
                + "does not match what the cluster was written at");
        }

        return walked;
    }

    /// <summary>
    /// The ids of every entity <see cref="CollectPreMigrationOrder"/> walked, re-read from the old clusters: the set R9 and the chain-only pass need, built
    /// only when one of them runs (rare: a stale chain, a chain-only entity, an added component R7 or R12 counts).
    /// </summary>
    private static unsafe HashSet<long> WalkedEntityIds(PreMigrationCluster old, List<RebuildGroup> groups, ref ChunkAccessor<PersistentStore> oldAccessor,
        int walked)
    {
        var ids = new HashSet<long>(walked);
        for (var g = 0; g < groups.Count; g++)
        {
            var chunkBase = oldAccessor.GetChunkAddress(groups[g].OldChunk);
            for (var rest = *(ulong*)chunkBase; rest != 0; rest &= rest - 1)
            {
                ids.Add(*(long*)(chunkBase + old.Layout.EntityIdsOffset + BitOperations.TrailingZeroCount(rest) * 8));
            }
        }

        return ids;
    }

    /// <summary>
    /// Places one entity at the next rebuild claim (<see cref="ArchetypeClusterState.ClaimSlotForRebuild"/>) and writes its entity-id tail, its EntityMap
    /// record (chain roots, enabled bits) and its SingleVersion bytes. Returns the cluster it landed in.
    /// </summary>
    /// <remarks>
    /// Every slot's enabled bit comes from the entity's PRE-MIGRATION RECORD, the one authority for enabled state (#846), read at the persisted slot
    /// <see cref="PreMigrationCluster.OldSlotOf"/> names. Only when the snapshot has no entry for it — none was taken, or its page was torn — do weaker
    /// sources apply: the pre-migration cluster's own bit, else ENABLED for a chain-only entity, which leaves the chain head as a Versioned slot's only
    /// signal. A chain head proves a Versioned component PRESENT, never ENABLED: no head is absent, bit clear, whatever the record said (STAGE-02).
    /// </remarks>
    private unsafe int PlaceRebuiltEntity(ArchetypeMetadata meta, ArchetypeEngineState state, ChangeSet cs, ref ChunkAccessor<PersistentStore> clusterAccessor,
        ref ChunkAccessor<PersistentStore> mapAccessor, byte* recordBuf, MigrationRebuildSources sources, long entityPK, byte* oldChunkBase, int oldChunk,
        int oldSlotIndex, bool startNewCluster)
    {
        var clusterState = state.ClusterState;
        var layout = clusterState.Layout;
        var slotToVi = layout.SlotToVersionedIndex;
        var old = sources.Old;
        var entityKey = EntityId.FromRaw(entityPK).EntityKey;

        var (clusterChunkId, slotIndex) = clusterState.ClaimSlotForRebuild(ref clusterAccessor, cs, startNewCluster);
        var clusterBase = clusterAccessor.GetChunkAddress(clusterChunkId, true);
        clusterState.PublishClaimedSlot(clusterBase, slotIndex);

        // The entity-id tail is what every cluster scan resolves a slot back to an entity through; without it the rebuilt cluster is anonymous.
        *(long*)(clusterBase + layout.EntityIdsOffset + slotIndex * 8) = entityPK;

        ClusterEntityRecordAccessor.InitializeRecord(recordBuf, meta.VersionedSlotCount);
        ref var header = ref ClusterEntityRecordAccessor.GetHeader(recordBuf);
        header.BornTSN = 0;   // committed before this open → visible at every snapshot
        header.DiedTSN = 0;   // live
        clusterState.NoteClusterBorn(clusterChunkId, 0);   // establishes a freshly allocated cluster as all-genesis (FreshClusterStaysUnknown)

        // At the slot the entity was walked at (one array index); a chain-only entity, or one whose record names another slot, by key.
        PreMigrationRecord record = default;
        var hasRecord = sources.Records != null && sources.Records.TryGet(oldChunk, oldSlotIndex, entityKey, out record);
        var recordBits = record.EnabledBits;

        ushort enabledMask = 0;
        for (var slot = 0; slot < meta.ComponentCount; slot++)
        {
            var o = old?.OldSlotOf(slot) ?? slot;
            bool wasEnabled;
            if (o == ArchetypeSetDiff.NoSlot)
            {
                wasEnabled = false;   // a slot the persisted set did not hold: absent (STAGE-02)
            }
            else if (hasRecord)
            {
                wasEnabled = (recordBits & (1 << o)) != 0;
            }
            else
            {
                wasEnabled = oldChunkBase == null || (*(ulong*)(oldChunkBase + old.Layout.EnabledBitsOffset(o)) & (1UL << oldSlotIndex)) != 0;
            }

            var vi = slotToVi == null ? -1 : slotToVi[slot];
            if (vi >= 0)
            {
                var head = 0;
                if (sources.ChainHeads[slot] != null && sources.ChainHeads[slot].TryGetValue(entityPK, out head))
                {
                    sources.HeadHits[slot]++;
                }

                ClusterEntityRecordAccessor.SetCompRevFirstChunkId(recordBuf, vi, head);
                wasEnabled &= head != 0;
            }

            if (wasEnabled)
            {
                enabledMask |= (ushort)(1 << slot);
                *(ulong*)(clusterBase + layout.EnabledBitsOffset(slot)) |= 1UL << slotIndex;
            }
        }

        // SingleVersion bytes have no other home: carry them over from the old cluster, remapped field by field when the component's layout changed.
        if (oldChunkBase != null)
        {
            CopyPreMigrationSlot(meta, state, old, oldChunkBase, oldSlotIndex, layout, clusterBase, slotIndex);
        }

        header.EnabledBits = enabledMask;
        ClusterEntityRecordAccessor.SetClusterChunkId(recordBuf, clusterChunkId);
        ClusterEntityRecordAccessor.SetSlotIndex(recordBuf, (byte)slotIndex);
        state.EntityMap.Insert(entityKey, recordBuf, ref mapAccessor, cs);
        return clusterChunkId;
    }

    /// <summary>
    /// The Versioned chain heads of a migrating archetype, per slot (EntityPK → compRevFirstChunkId; null for a slot with none). Same source the flat and
    /// crash rebuilds use.
    /// </summary>
    private Dictionary<long, int>[] CollectMigrationChainHeads(ArchetypeMetadata meta, ArchetypeEngineState state, sbyte[] slotToVi, ushort routingId)
    {
        var chainHeads = new Dictionary<long, int>[meta.ComponentCount];
        for (var slot = 0; slot < meta.ComponentCount && slotToVi != null; slot++)
        {
            if (slotToVi[slot] < 0)
            {
                continue;
            }

            var table = state.SlotToComponentTable[slot];
            if (table?.CompRevTableSegment == null || table.StorageMode != StorageMode.Versioned
                || table.CompRevTableSegment.ChunkCapacity == 0 || table.CompRevTableSegment.AllocatedChunkCount == 0)
            {
                continue;
            }

            // A destroyed entity's chain is not a live entity (#1231). Not on a crash open that migrated: its chains are read before the scrub repairs them,
            // as in BuildFlatEntityMapEntries.
            var heads = ComponentRevisionManager.EnumerateVersionedChainHeads(table, routingId);
            if (!CrashRecoveryAtOpen)
            {
                ComponentRevisionManager.DropTombstonedHeads(table, heads);
            }

            chainHeads[slot] = heads;
        }

        return chainHeads;
    }

    /// <summary>
    /// The entities a chain head names that the pre-migration cluster does not hold (design 07 §6.2), in ascending EntityPK order; null when there are none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called only when <see cref="HasChainOnlyCandidates"/> says a head can name one, with the walked entities' ids, to which the chain-only ones are added.
    /// </para>
    /// <para>
    /// Two kinds of head name no entity of the archetype. A slot the set migration ADDS: its chains are stale (R9), and an entity found only there is not one
    /// the archetype holds. And, on a crash open, a chain whose newest revision is a tombstone: a destroyed entity whose cleanup had not released the chain
    /// when the checkpoint wrote it (a clean open's heads have them dropped already). Its slot is free in the old cluster, and placing it would resurrect it
    /// — the window's replay does not destroy it again, since its destroy lies below the checkpoint.
    /// </para>
    /// </remarks>
    private List<long> CollectChainOnlyEntities(ArchetypeEngineState state, MigrationRebuildSources sources, HashSet<long> seen, ArchetypeSetMigrationPlan set)
    {
        var added = set?.Diff.AddedMask ?? 0;
        var orphans = new List<long>();
        for (var slot = 0; slot < sources.ChainHeads.Length; slot++)
        {
            var heads = sources.ChainHeads[slot];
            if (heads == null || (added & (1 << slot)) != 0)
            {
                continue;
            }

            Dictionary<long, int> candidates = null;
            foreach (var (entityPK, root) in heads)
            {
                if (!seen.Contains(entityPK))
                {
                    (candidates ??= [])[entityPK] = root;
                }
            }

            if (candidates == null)
            {
                continue;
            }

            if (CrashRecoveryAtOpen)
            {
                ComponentRevisionManager.DropTombstonedHeads(state.SlotToComponentTable[slot], candidates);
            }

            foreach (var entityPK in candidates.Keys)
            {
                if (seen.Add(entityPK))
                {
                    orphans.Add(entityPK);
                }
            }
        }

        if (orphans.Count == 0)
        {
            return null;
        }

        orphans.Sort();
        return orphans;
    }

    /// <summary>
    /// Whether a Versioned chain head can name an entity the old cluster does not hold (design 07 §6.2). Free on the common path: Phase 2 counted, per slot,
    /// the heads its entities matched, and every head matched means no chain-only entity. <paramref name="exhaustive"/> skips that shortcut, for a call
    /// before Phase 2 has counted anything (R7, R9, R12). A slot the set migration adds names none (its chains are stale).
    /// </summary>
    private static bool HasChainOnlyCandidates(MigrationRebuildSources sources, ArchetypeSetMigrationPlan set, bool exhaustive)
    {
        var added = set?.Diff.AddedMask ?? 0;
        for (var slot = 0; slot < sources.ChainHeads.Length; slot++)
        {
            var heads = sources.ChainHeads[slot];
            if (heads != null && (added & (1 << slot)) == 0 && (exhaustive ? heads.Count > 0 : sources.HeadHits[slot] != heads.Count))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Records that new cluster <paramref name="newChunk"/> received an entity of old cluster <paramref name="oldChunk"/> (-1: a chain-only
    /// one).</summary>
    private static void NotePlacement(Dictionary<int, List<int>> placement, int newChunk, int oldChunk)
    {
        if (!placement.TryGetValue(newChunk, out var sourcesOfChunk))
        {
            placement[newChunk] = sourcesOfChunk = [];
        }

        if (sourcesOfChunk.Count == 0 || sourcesOfChunk[^1] != oldChunk)
        {
            sourcesOfChunk.Add(oldChunk);
        }
    }

    /// <summary>The realm hints of a migration's new clusters, indexed by chunk id, or null when it has none.</summary>
    private static ClusterHomeHint[] BuildRealmHints(List<(int ChunkId, ushort Realm)> realmHints)
    {
        if (realmHints == null || realmHints.Count == 0)
        {
            return null;
        }

        var maxChunk = 0;
        for (var i = 0; i < realmHints.Count; i++)
        {
            maxChunk = Math.Max(maxChunk, realmHints[i].ChunkId);
        }

        var hints = new ClusterHomeHint[maxChunk + 1];
        for (var i = 0; i < realmHints.Count; i++)
        {
            hints[realmHints[i].ChunkId] = new ClusterHomeHint(true, realmHints[i].Realm);
        }

        return hints;
    }

    /// <summary>
    /// The reader of a spatial archetype's home keys in its pre-migration cluster (design 07 §6.3). The cell is read from the old bytes only when the spatial
    /// component is SingleVersion: a Versioned one's cluster copy is a HEAD the chain supersedes, and a Transient one persists nothing, so its groups take
    /// the strict form (every old-cluster boundary closes). The realm key is SingleVersion by construction (Realms refuses it on a Versioned component).
    /// </summary>
    private OldSpatialReader CreateOldSpatialReader(ArchetypeEngineState state, PreMigrationCluster old)
    {
        var clusterState = state.ClusterState;
        ref readonly var ss = ref clusterState.SpatialSlot;
        var reader = new OldSpatialReader
        {
            State = clusterState,
            Old = old,
            Realm0Grid = Realm0Grid,
            Keyed = ss.HasRealmKey,
            SpatialSlot = ss.Slot,
            SpatialOldSlot = old?.OldSlotOf(ss.Slot) ?? ArchetypeSetDiff.NoSlot,
            SpatialNewSize = clusterState.Layout.ComponentSize(ss.Slot),
            FieldOffset = ss.FieldOffset,
            FieldType = ss.FieldInfo.FieldType,
        };

        var spatialTable = state.SlotToComponentTable[ss.Slot];
        reader.CellFromBytes = old?.Segment != null && reader.SpatialOldSlot != ArchetypeSetDiff.NoSlot
                               && spatialTable.StorageMode == StorageMode.SingleVersion;
        if (_migratedComponents != null && _migratedComponents.TryGetValue(spatialTable.Definition.Name, out var spatialMigration))
        {
            reader.SpatialMigrated = true;
            reader.SpatialMigration = spatialMigration;
        }

        if (reader.Keyed)
        {
            var realmTable = state.SlotToComponentTable[ss.RealmKeySlot];
            reader.RealmSlot = ss.RealmKeySlot;
            reader.RealmOldSlot = old?.OldSlotOf(ss.RealmKeySlot) ?? ArchetypeSetDiff.NoSlot;
            reader.RealmNewSize = clusterState.Layout.ComponentSize(ss.RealmKeySlot);
            reader.RealmOffset = ss.RealmKeyOffset;
            reader.RealmFromBytes = old?.Segment != null && reader.RealmOldSlot != ArchetypeSetDiff.NoSlot
                                    && realmTable.StorageMode == StorageMode.SingleVersion;
            if (_migratedComponents != null && _migratedComponents.TryGetValue(realmTable.Definition.Name, out var realmMigration))
            {
                reader.RealmMigrated = true;
                reader.RealmMigration = realmMigration;
            }
        }

        // Converting a component the cell is never read from would only cost: keep the flag to what HomeOf reads.
        reader.SpatialMigrated &= reader.CellFromBytes;
        reader.RealmMigrated &= reader.RealmFromBytes;
        return reader;
    }

    [LoggerMessage(LogLevel.Warning,
        "Schema migration of archetype '{archetype}': {count} entities have a Versioned revision chain but no slot in the pre-migration cluster. A clean open "
        + "cannot hold such an entity (every live entity is in the cluster the last checkpoint wrote), so the file is inconsistent. They were placed after "
        + "every other entity and nothing was dropped (design 07 §6.2).")]
    private partial void LogMigrationChainOnlyEntities(string archetype, int count);
    /// <summary>
    /// Scan this archetype's Versioned revision chains
    /// (<see cref="ComponentRevisionManager.EnumerateVersionedChainHeads(ComponentTable, ushort?, bool, HashSet{int})"/>) and insert one EntityRecord per
    /// chain head into the EntityMap, keyed by entity key with the chain root as each Versioned slot's location. SV / non-Versioned slots get location 0 (no
    /// chain to recover from). Shared by the clean/legacy reopen path (<see cref="RebuildEntityMapsFromPersistedData"/>, <paramref name="duringRebuild"/> =
    /// false) and the crash-recovery rebuild (<see cref="RebuildEntityMapOnCrash"/>, <paramref name="duringRebuild"/> = true, where the map was just emptied
    /// by <c>ClearForRebuild</c> so the faster split-aware <c>InsertDuringRebuild</c> is used).
    /// </summary>
    private unsafe void BuildFlatEntityMapEntries(ArchetypeMetadata meta, ArchetypeEngineState state, ChangeSet mapCs, bool duringRebuild)
    {
        var recordBuf = stackalloc byte[ClusterEntityRecordAccessor.MaxRecordSize];

        // Phase 1: Scan each Versioned slot's CompRevTableSegment to find chain heads. slotMaps[slot] = { EntityPK → compRevFirstChunkId }.
        var slotMaps = new Dictionary<long, int>[meta.ComponentCount];
        var anySlotPopulated = false;

        for (var slot = 0; slot < meta.ComponentCount; slot++)
        {
            var table = state.SlotToComponentTable[slot];
            if (table?.CompRevTableSegment == null || table.StorageMode != StorageMode.Versioned)
            {
                slotMaps[slot] = null;
                continue;
            }

            var segment = table.CompRevTableSegment;
            if (segment.ChunkCapacity == 0 || segment.AllocatedChunkCount == 0)
            {
                slotMaps[slot] = null;
                continue;
            }

            // Shared two-pass chain-head scan (overflow set → heads), reused by recovery scrub (03-recovery.md §6) so the two never drift. Returns
            // EntityPK → root-chunk-id for this archetype's chains in this Versioned slot.
            slotMaps[slot] = ComponentRevisionManager.EnumerateVersionedChainHeads(table, RoutingIdOf(meta));
            // A destroyed entity's chain is not a live entity (#1231). The clean path only: a crash open reads its chains before the scrub has repaired them,
            // and the WAL replay that follows re-applies every logged destroy.
            if (!duringRebuild)
            {
                ComponentRevisionManager.DropTombstonedHeads(table, slotMaps[slot]);
            }

            if (slotMaps[slot].Count > 0)
            {
                anySlotPopulated = true;
            }
        }

        if (!anySlotPopulated)
        {
            return;
        }

        // Phase 2: Union all entity PKs across slots, then build + insert one record each.
        var allEntityPKs = new HashSet<long>();
        for (var slot = 0; slot < meta.ComponentCount; slot++)
        {
            if (slotMaps[slot] != null)
            {
                foreach (var pk in slotMaps[slot].Keys)
                {
                    allEntityPKs.Add(pk);
                }
            }
        }

        long maxEntityKey = 0;
        foreach (var pk in allEntityPKs)
        {
            var entityKey = EntityId.FromRaw(pk).EntityKey;

            var allSlotsPresent = true;
            for (var slot = 0; slot < meta.ComponentCount; slot++)
            {
                if (slotMaps[slot] == null)
                {
                    EntityRecordAccessor.SetLocation(recordBuf, slot, 0); // SV / non-Versioned slot — no chain location to recover
                    continue;
                }

                if (!slotMaps[slot].TryGetValue(pk, out var compRevFirstChunkId))
                {
                    allSlotsPresent = false;
                    break;
                }

                EntityRecordAccessor.SetLocation(recordBuf, slot, compRevFirstChunkId);
            }

            if (!allSlotsPresent)
            {
                continue; // Entity missing from a Versioned slot — inconsistent, skip
            }

            ref var header = ref EntityRecordAccessor.GetHeader(recordBuf);
            header.BornTSN = 0; // Always visible (committed before checkpoint)
            header.DiedTSN = 0; // Live entity
            // All enabled: a flat record has no other copy of its bits (legacy / migrated databases; every archetype is cluster-backed now, RB-01).
            header.EnabledBits = (ushort)((1 << meta.ComponentCount) - 1);

            var mapAccessor = state.EntityMap.Segment.CreateChunkAccessor(mapCs);
            if (duringRebuild)
            {
                state.EntityMap.InsertDuringRebuild(entityKey, recordBuf, ref mapAccessor, mapCs);
            }
            else
            {
                state.EntityMap.Insert(entityKey, recordBuf, ref mapAccessor, mapCs);
            }
            mapAccessor.Dispose();

            if (entityKey > maxEntityKey)
            {
                maxEntityKey = entityKey;
            }
        }

        // A max, never an assignment: the persisted counter may be above every occupied key — the top-key entity destroyed — and keys are never
        // recycled (RB-06). Assigned, the next spawn was handed the dead entity's key (#1164).
        if (maxEntityKey > state.NextEntityKey)
        {
            state.NextEntityKey = maxEntityKey;
        }
    }

    /// <summary>
    /// Root page indexes of EntityMap segments rebuilt from authoritative data during this crash recovery (<see cref="RebuildEntityMapOnCrash"/>). A suspect
    /// (CRC-torn) page on one of these segments is healed — it was discarded by <c>ClearForRebuild</c> and re-derived — so <see cref="ResolveSuspectPrimaryPages"/>
    /// must not loud-fail it (RB-04). Keyed by <see cref="LogicalSegment{TStore}.RootPageIndex"/> (stable across reload) rather than instance identity, since the
    /// segment iterated at resolution may be a different wrapper than the one rebuilt. Populated only on the crash path, read once at suspect resolution.
    /// </summary>
    private readonly HashSet<int> _crashRebuiltEntityMapSegments = new();

    /// <summary>Diagnostic: number of archetypes whose EntityMap was rebuilt on the crash path during the last open. Test-observable genuineness signal.</summary>
    internal int LastOpenCrashEntityMapRebuildCount;

    /// <summary>Diagnostic: number of occupancy L0 words the crash-path re-derive (<see cref="RederiveOccupancyOnCrash"/>) corrected on the last open. Test-observable
    /// genuineness signal — &gt; 0 with FPI disabled proves the re-derive (not FPI) healed the torn / stale occupancy bitmap (CK-09).</summary>
    internal int LastOpenOccupancyRederiveWordsChanged;

    /// <summary>Diagnostic: the <see cref="RecoveryDriver.Result"/> of the last crash-path WAL v2 recovery (design 03 §1: every result field is test-asserted — a
    /// RecordsScanned-only assertion hides a recovery that never applies). Default when no crash recovery ran this open.</summary>
    internal RecoveryDriver.Result LastWalV2RecoveryResult;

    /// <summary>Diagnostic + test oracle: whether the last open ran the crash-recovery pipeline (replay, scrub, index and spatial rebuild, seal, occupancy
    /// re-derive). False after a clean close even when WAL files are on disk (#1143).</summary>
    internal bool LastOpenRanCrashRecovery;

    /// <summary>Diagnostic: the checkpoint-LSN threshold used by the last WAL v2 recovery (records at/below it are skipped as already-consolidated). Test-observable so a
    /// regression can assert the recovery window's record LSNs sit ABOVE it (the post-reopen-window-loss class: a reopened session whose record LSNs fall below a prior
    /// session's persisted CheckpointLSN is silently dropped).</summary>
    internal long LastWalV2RecoveryCheckpointLsn;

    /// <summary>Test-only kill switch for the crash-path EntityMap rebuild (genuineness probe): when set, recovery falls back to trusting the persisted EntityMap so a
    /// proof-gate test can confirm the rebuild — not FPI or the loaded map — is what recovers a torn EntityMap.</summary>
    internal static bool DisableEntityMapRebuildForTest;


    /// <summary>Test-only kill switch for the crash-path occupancy re-derive (genuineness probe): when set, recovery trusts the persisted occupancy bitmap so a
    /// proof-gate test can confirm the re-derive — not FPI — is what heals a torn occupancy page (<see cref="RederiveOccupancyOnCrash"/>).</summary>
    internal static bool DisableOccupancyRederiveForTest;

    /// <summary>Frees reused at once, as before #1251's quarantine: the A/B switch of its measurements, and the reproduction of what it prevents.</summary>
    internal static bool DisableFreeQuarantineForTest;

    // A crash open, before it allocates: the occupancy bitmap on disk may predate a segment's grow, and an allocation took the grow's pages for a second
    // segment before CK-09's re-derive (#1296). The ownership the re-derive adopts, claimed now — bits set, never cleared.
    private void ClaimPersistedPagesAtCrashOpen() => MMF.ClaimOwnedPagesAtOpen(BuildOwnedPageBitmap(out _, out _));

    // A freed revision or content chunk of a Versioned table waits for a checkpoint before reuse (CK-17); past the budget, held frees ask for one when
    // askCheckpoints. Idempotent.
    private void EnableFreeQuarantine(bool askCheckpoints = true)
    {
        if (!DisableFreeQuarantineForTest)
        {
            if (askCheckpoints)
            {
                MMF.FreeQuarantineFull = CheckpointManager.ForceCheckpoint;
            }

            MMF.EnableFreeQuarantine();
        }
    }

    /// <summary>
    /// Frees every chunk the quarantine holds, as a covered checkpoint cycle frees those sealed at its start (CK-17): for a test that counts allocated
    /// chunks after a free.
    /// </summary>
    internal void ReleaseHeldFreesForTest() => MMF.ReleaseHeldFreesNow();

    /// <summary>
    /// Test hook: runs in <c>Transaction.PublishComponent</c> on the committing thread, after the WAL append and before the publication acts, with the
    /// component table and the entity's revision-chain root — the window in which another thread's cleanup can compact the chain (#1158). Per engine, so a
    /// fixture using it stays parallel-safe. Null in production.
    /// </summary>
    internal Action<ComponentTable, int> PublishComponentProbe { get; set; }

    /// <summary>
    /// Test hook: runs in <c>Transaction.PrepareComponent</c> on the committing thread right after a conflict-handler commit takes the chain's lock it
    /// retains to the publish — a throw from it is a throw under that lock (#1278). Per engine. Null in production.
    /// </summary>
    internal Action PrepareRetainedLockProbe { get; set; }

    /// <summary>
    /// The failure that stopped this engine's commits: a commit whose records were appended threw before its publish completed (AP-03), so memory holds a
    /// partial publish. Null while the engine commits. Once set, every commit that would write is refused, the checkpoint stays below that commit's
    /// records, and the engine closes as a crash, so the next open replays them. Only reopening clears it.
    /// </summary>
    public Exception CommitPipelineFailure => Volatile.Read(ref _commitPipelineFailure);

    private Exception _commitPipelineFailure;

    /// <summary>
    /// The first LSN of the commit that stopped the pipeline (<see cref="CommitPipelineFailure"/>), or <see cref="long.MaxValue"/>: the checkpoint's floor
    /// once that transaction has left the chain and taken its own (CK-13). Its records must be replayed after a restart, since memory holds only part of
    /// them, so no checkpoint passes them until the engine is reopened.
    /// </summary>
    internal long PinnedCommitFloor => Volatile.Read(ref _pinnedCommitFloor);

    private long _pinnedCommitFloor = long.MaxValue;

    /// <summary>
    /// Stops this engine's commits after a commit whose records were appended failed before its publish completed (AP-03): pins its records below the
    /// checkpoint and records the failure. The first failure wins; later ones only lower the pin.
    /// </summary>
    /// <param name="firstLsn">The failed commit's first appended LSN; 0 when it appended nothing (nothing to pin).</param>
    /// <param name="failure">What interrupted the publish.</param>
    /// <remarks>Nothing here can throw: the caller latches before it marks the transaction Committed, and logs (<see cref="LogCommitPipelineStopped"/>)
    /// after.</remarks>
    internal void LatchCommitPipelineFailure(long firstLsn, Exception failure)
    {
        if (firstLsn > 0)
        {
            var seen = Volatile.Read(ref _pinnedCommitFloor);
            while (firstLsn < seen)
            {
                var prior = Interlocked.CompareExchange(ref _pinnedCommitFloor, firstLsn, seen);
                if (prior == seen)
                {
                    break;
                }

                seen = prior;
            }
        }

        Interlocked.CompareExchange(ref _commitPipelineFailure, failure, null);
        (DurabilityLog as DurabilityLog)?.Stop(failure);

        // Nothing more reaches the data file either (#1271): writes the WAL no longer logs — a SingleVersion write under the tick fence lands in place, and
        // no fence logs it once stopped — would otherwise be persisted by the next cycle, and the reopen would read them beside the log's pre-stop state.
        // Nothing durable is lost: the checkpoint was held below this commit's records, and the replay starts there.
        CheckpointManager?.PrepareCrashStop();
    }

    [LoggerMessage(LogLevel.Critical,
        "Commit TSN {tsn} failed after appending its records (first LSN {firstLsn}), before its publish completed: the engine stops committing, keeps its "
        + "checkpoint below those records and will close as a crash. Reopen the database to recover the transaction from the log.")]
    internal partial void LogCommitPipelineStopped(long tsn, long firstLsn, Exception failure);

    [LoggerMessage(LogLevel.Warning, "Transaction sequence numbers are running out: {next} drawn of {limit}. Transactions will be refused at {limit}, "
        + "before the 48-bit stored TSN can wrap (#1208).")]
    internal partial void LogTsnHeadroomLow(long next, long limit);

    /// <summary>Logs the TSN headroom warning (#1208) and counts it.</summary>
    internal void WarnTsnHeadroomLow(long next, long limit)
    {
        Interlocked.Increment(ref _tsnHeadroomWarnings);
        LogTsnHeadroomLow(next, limit);
    }

    /// <summary>How many TSN headroom warnings this engine logged (#1208): one at most.</summary>
    internal int TsnHeadroomWarnings => Volatile.Read(ref _tsnHeadroomWarnings);

    private int _tsnHeadroomWarnings;

    [LoggerMessage(LogLevel.Error, "Transaction TSN {tsn}: the rollback of a commit that failed before its append threw; Dispose retries it.")]
    internal partial void LogRollbackAfterFailedCommitFailed(long tsn, Exception failure);

    [LoggerMessage(LogLevel.Critical, "Tick fence {tick}: nothing logged, nor in any fence after it — the engine stopped committing after an incomplete "
        + "publish. Reopen the database.")]
    private partial void LogTickFenceSkippedOnStoppedEngine(long tick);

    private int _tickFenceSkipLogged;

    /// <summary>
    /// AP-03: whether a fence must log nothing — the engine stopped committing over a partial publish. Logged once. Both fence paths call it before they
    /// append: the serial <see cref="WriteTickFence(long, ChangeSet)"/>, and the runtime's parallel fence, whose table and archetype appends never pass through it. A tick
    /// path must not throw, so the fence returns instead of meeting <see cref="DurabilityLog"/>'s refusal.
    /// </summary>
    private bool FenceMustNotAppend(long tickNumber)
    {
        if (CommitPipelineFailure == null)
        {
            return false;
        }

        if (Interlocked.Exchange(ref _tickFenceSkipLogged, 1) == 0)
        {
            LogTickFenceSkippedOnStoppedEngine(tickNumber);
        }

        return true;
    }

    /// <summary>How long a rollback's void waits for its chain's lock between two reports of the lock's holder (#1273). A test shortens it.</summary>
    internal TimeSpan RollbackVoidReportInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The reports a rollback's void made while it waited for its chain's lock (#1273). Diagnostic.</summary>
    internal int RollbackVoidWaitReports => Volatile.Read(ref _rollbackVoidWaitReports);

    private int _rollbackVoidWaitReports;

    /// <summary>A rollback's void has waited <paramref name="waited"/> for the lock of the chain rooted at <paramref name="firstChunkId"/> (#1273).</summary>
    internal void NoteRollbackVoidWaiting(int holderThreadId, TimeSpan waited, int firstChunkId)
    {
        Interlocked.Increment(ref _rollbackVoidWaitReports);
        LogRollbackVoidWaiting(holderThreadId, waited.TotalSeconds, firstChunkId);
    }

    [LoggerMessage(LogLevel.Critical,
        "A rollback has waited {waitedSeconds:F0} s for the lock of revision chain {firstChunkId}, held by thread {holderThreadId}. A conflict handler that "
        + "waits on another transaction of the same entity while its commit holds that lock never releases it")]
    private partial void LogRollbackVoidWaiting(int holderThreadId, double waitedSeconds, int firstChunkId);

    /// <summary>
    /// Test hook (#1233): runs where a transaction voids its own revision entry — a rollback, and a last-writer-wins conflict's orphan — before the void, with
    /// the component table and the entity's revision-chain root: the window in which another thread's cleanup can compact the chain. Per engine. Null in
    /// production.
    /// </summary>
    internal Action<ComponentTable, int> ChainVoidProbe { get; set; }

    /// <summary>
    /// Test hook (#1308): runs at each entry a revision compaction visits, with the chain's root, before the entry is handled — where a page fault can throw
    /// midway through the walk. Per engine. Null in production.
    /// </summary>
    internal Action<int> CompactionStepProbe { get; set; }

    /// <summary>
    /// Test-only mutant switch (CHAIN-01): when set, a rollback voids the entry at the index its transaction recorded, without the chain's lock and without
    /// checking it is still its own, and drops the chain's item count whatever entry it was — what CHAIN-01 forbids — so the rule's mutant can show the
    /// verifier rejects it. Per engine. Never set in production.
    /// </summary>
    internal bool RollbackVoidsRecordedIndexForTest { get; set; }

    /// <summary>
    /// Test-only switch (REAP-02, #1231): when set, a commit keeps the storage of the entities it spawned and destroyed, as it did before #1229 — chains
    /// allocated in no record — so a test can show a clean reopen does not rebuild them into live entities. Per engine. Never set in production.
    /// </summary>
    internal bool KeepSpawnDestroyedStorageForTest { get; set; }

    /// <summary>The handshake between a commit destroying a cascade parent and one pointing a child at it (CASC-02).</summary>
    internal CascadeReferrerGate CascadeGate { get; } = new();

    /// <summary>Test hook: runs after a commit's referential check passed and before it stages anything — a child counted, not yet published (CASC-02).</summary>
    internal Action CascadeAfterReferrerCheckProbe;

    /// <summary>Test hook: runs as a commit is about to wait for the referrers of a parent it marked dying (CASC-02).</summary>
    internal Action CascadeBeforeReferrerWaitProbe;

    /// <summary>Test hook: runs once a commit's walk has marked every parent dying and looked up its children, holding the marks (CASC-02).</summary>
    internal Action CascadeAfterDyingMarkedProbe;

    /// <summary>The CASC-02 mutant, for its [RuleMutant] test: a destroyer that does not wait for the referrers counted before its mark.</summary>
    internal bool CascadeSkipsReferrerWaitForTest { get; set; }

    /// <summary>The CASC-01 mutant, for its [RuleMutant] test: a cascade child judged alive at the destroyer's snapshot, not at HEAD.</summary>
    internal bool CascadeJudgesChildAtSnapshotForTest { get; set; }

    /// <summary>
    /// Test-only mutant switch (CHAIN-02): when set, a first write marks its cache entry written before its revision is appended — what CHAIN-02 forbids —
    /// so the rule's mutant can show the verifier rejects it. Per engine. Never set in production.
    /// </summary>
    internal bool FirstWriteClaimsBeforeAppendForTest { get; set; }

    /// <summary>Called while a first write builds its revision (CHAIN-02): with 0 before the copy, then with the collection fields done. Test seam.</summary>
    internal Action<int> FirstWriteBuildProbe { get; set; }

    /// <summary>
    /// Test-only mutant switch (AP-03): when set, a commit's publish gives up on page-cache back-pressure after the ordinary allocation timeout, as any
    /// allocation does, instead of waiting it out — what AP-03 forbids — so the rule's mutant can show the verifier rejects it. Per engine. Never set in
    /// production.
    /// </summary>
    internal bool PublishGivesUpOnBackpressureForTest { get; set; }

    /// <summary>
    /// Test-only mutant switch (AP-07): when set, a Versioned commit reconciles its indexes and views in PREPARE, as it did before #1262, instead of in its
    /// publish — what AP-07 forbids — so the rule's mutant can show the verifier rejects it. Per engine. Never set in production.
    /// </summary>
    internal bool PrepareReconcilesIndexesForTest { get; set; }

    /// <summary>
    /// Test hook (view ring, step 1.5): runs in a Versioned commit's publish after its index and view deltas (Phase A), before its value reaches the
    /// cluster slot (Phase B) — the window in which a view's full re-scan reads the old value while the delta is already in the ring, or dropped. Per
    /// engine. Null in production.
    /// </summary>
    internal Action PublishAfterIndexesProbe { get; set; }

    /// <summary>Test seam (AP-03): invoked inside a component's publish, under its chain lock, after the stamp and before Phase B. Null in production.</summary>
    internal Action PublishUnderLockProbe { get; set; }

    /// <summary>
    /// Test-only mutant switch (AP-05): when set, the publish stamps the coordinates PREPARE recorded without checking they still name its entry — the
    /// pre-#1158 behaviour, under the lock — so the rule's mutant can show the verifier rejects it. Per engine. Never set in production.
    /// </summary>
    internal bool PublishTrustsPrepareCoordinatesForTest { get; set; }

    /// <summary>The impossible branch of AP-05, logged rather than published through: see <c>Transaction.PublishComponent</c>.</summary>
    [LoggerMessage(LogLevel.Error,
        "Commit TSN {tsn}: the {component} revision it prepared is no longer in its chain (root chunk {firstChunkId}); the revision was not published")]
    internal partial void LogPublishEntryNotFound(string component, int firstChunkId, long tsn);

    /// <summary>
    /// Whether this archetype's EntityMap can be fully re-derived from persisted data on a crash. True for cluster archetypes (the cluster slots persist
    /// EntityKeys[N] + EnabledBits[C] + the live OccupancyBits — fully self-describing) and for non-cluster archetypes whose non-Transient slots are all
    /// Versioned (chain heads carry every location). False only for the rare non-cluster archetype that still owns a SingleVersion slot (reachable via a
    /// Transient-*indexed* slot, see InitializeArchetypes cluster-eligibility): its SV slot location has no persisted source, so a torn EntityMap page there
    /// must loud-fail (RB-04) rather than silent-heal to a lossy map. (03-recovery.md §7.)
    /// </summary>
    /// <summary>
    /// Cluster archetypes whose <c>RebuildVersionedHeadFromChain</c> pass was deferred out of the archetype-init loop because their EntityMap was still the
    /// untrusted loaded one at that point. Drained by <see cref="DrainDeferredVersionedHeadRebuilds"/> immediately after the crash-path rebuild re-derives it.
    /// Null when nothing was deferred (the clean-reopen path allocates nothing).
    /// </summary>
    private List<ArchetypeMetadata> _deferredVersionedHeadRebuilds;

    /// <summary>
    /// Runs the cluster head rebuilds deferred by the archetype-init loop, now that <see cref="RebuildEntityMapsFromPersistedData"/> has re-derived the
    /// EntityMaps they read. Returns the ticks spent so the caller can fold them into the open-time breakdown.
    /// </summary>
    private long DrainDeferredVersionedHeadRebuilds()
    {
        if (_deferredVersionedHeadRebuilds == null)
        {
            return 0;
        }

        var start = Stopwatch.GetTimestamp();
        foreach (var meta in _deferredVersionedHeadRebuilds)
        {
            var state = _archetypeStates[meta.ArchetypeId];
            var clusterState = state?.ClusterState;
            if (clusterState == null || clusterState.ActiveClusterCount == 0)
            {
                continue;
            }

            var changeSet = MMF.CreateChangeSet();
            try
            {
                using var vEpoch = EpochGuard.Enter(EpochManager);
                // Deferred precisely BECAUSE the EntityMap was re-derived — RebuildEntityMapsFromPersistedData rebuilt its EnabledBits from the cluster SoA,
                // so a clear bit here cannot be told from one that was never persisted (#398). Absence is unclassifiable on this path.
                clusterState.RebuildVersionedHeadFromChain(meta, state, changeSet, false, out var headSkips,
                    () => RecoveryBatchPoint(changeSet, RecoveryPass.VersionedHeads));
                NoteVersionedHeadRebuildSkips(meta, in headSkips);
                LastOpenVersionedHeadRebuildCount++;
            }
            finally
            {
                changeSet.SaveChanges();
            }
        }

        _deferredVersionedHeadRebuilds = null;
        return Stopwatch.GetTimestamp() - start;
    }

    /// <summary>The bucket count every archetype's EntityMap is created with and opened against (its N0), which the integrity check reads too.</summary>
    internal const int EntityMapInitialBuckets = 256;

    /// <summary>
    /// True when this open will DISCARD the persisted EntityMap for <paramref name="meta"/> and re-derive it (the crash path of
    /// <see cref="RebuildEntityMapsFromPersistedData"/>). Until that rebuild has run, the loaded EntityMap is untrusted — it may be CRC-torn, and its
    /// chunk-id pointers are garbage — so nothing may read it. Single predicate shared by the rebuild gate and the deferral it drives, so the two
    /// can never disagree about which archetypes have an untrusted map.
    /// </summary>
    private bool WillRebuildEntityMapOnCrash(ArchetypeMetadata meta)
        => WillRebuildEntityMapOnCrash(meta, _archetypeStates[meta.ArchetypeId]?.SlotToComponentTable);

    /// <summary><see cref="WillRebuildEntityMapOnCrash(ArchetypeMetadata)"/> for slot tables not yet installed on the archetype's state (the load).</summary>
    private bool WillRebuildEntityMapOnCrash(ArchetypeMetadata meta, ComponentTable[] slotToComponentTable)
        => CrashRecoveryAtOpen && IsEntityMapRebuildable(meta, slotToComponentTable) && !DisableEntityMapRebuildForTest;

    internal bool IsEntityMapRebuildable(ArchetypeMetadata meta) => IsEntityMapRebuildable(meta, _archetypeStates[meta.ArchetypeId]?.SlotToComponentTable);

    /// <summary><see cref="IsEntityMapRebuildable(ArchetypeMetadata)"/> for slot tables not yet installed on the archetype's state.</summary>
    private static bool IsEntityMapRebuildable(ArchetypeMetadata meta, ComponentTable[] slotToComponentTable)
    {
        if (meta.IsClusterEligible)
        {
            return true;
        }

        if (slotToComponentTable == null)
        {
            return false;
        }

        for (var slot = 0; slot < meta.ComponentCount; slot++)
        {
            var table = slotToComponentTable[slot];
            if (table != null && table.StorageMode == StorageMode.SingleVersion)
            {
                return false; // non-cluster SV slot — unrecoverable location
            }
        }

        return true;
    }

    /// <summary>
    /// Crash-path EntityMap rebuild (03-recovery.md §7): discard the persisted (possibly CRC-torn, FPI-only-protected) EntityMap and re-derive it from the
    /// authoritative source — the cluster occupancy walk for cluster archetypes, the Versioned chain heads for flat archetypes. The EntityMap analogue of the
    /// Phase 2 index clear+rebuild, making the EntityMap a derived-on-crash structure. Runs from <see cref="RebuildEntityMapsFromPersistedData"/> (over every
    /// archetype) before WAL apply, so the applier sees a clean map. Only called for rebuildable archetypes
    /// (<see cref="IsEntityMapRebuildable(ArchetypeMetadata)"/>).
    /// </summary>
    private void RebuildEntityMapOnCrash(ArchetypeMetadata meta, ArchetypeEngineState state)
    {
        LastOpenCrashEntityMapRebuildCount++;
        var cs = MMF.CreateChangeSet();
        try
        {
            using var guard = EpochGuard.Enter(EpochManager);

            // Discard the persisted EntityMap (a torn page is reclaimed by bitmap, never parsed) and re-derive every entry from authoritative data. The
            // enabled bits included: every commit keeps the cluster's EnabledBits[C] equal to the record and dirties the cluster page (ENABLE-01), so the
            // cluster holds them. They used to be snapshotted from the map first, as the one value the rebuild could not derive: a walk of the whole map
            // and a dictionary of every entity, which could only agree with the cluster or be wrong — a tear handed it garbage bits, and a crash during this
            // pass left a partial map for the next open to snapshot (#398, #1306).
            if (meta.IsClusterEligible && state.ClusterState?.ClusterSegment != null)
            {
                // Emptied at its final size and filled in bucket order (#1665).
                RebuildClusterEntityMapEntries(meta, state, cs);
                MarkOpenPhase("EntityMap");
            }
            else
            {
                MarkOpenPhase("EntityMap.Clear");
                state.EntityMap.ClearForRebuild(cs);

                // A pure-Transient cluster archetype has no persistent data to rebuild from: its map stays empty.
                if (!meta.IsClusterEligible)
                {
                    BuildFlatEntityMapEntries(meta, state, cs, true);
                }
            }

            _crashRebuiltEntityMapSegments.Add(state.EntityMap.Segment.RootPageIndex);
        }
        finally
        {
            cs.SaveChanges();
        }
    }

    /// <summary>
    /// Collects <c>EnabledBits</c> per EntityKey from every entry of <paramref name="map"/> it can reach. The map is one an open is about to replace and may be
    /// torn, so the walk is the damage-tolerant one: the optimistic walk retried a torn bucket forever (#1143 exposed it).
    /// </summary>
    /// <remarks>
    /// A torn page is skipped outright rather than read for whatever it still holds. A tear can leave a bucket's keys intact and its values garbage, and a real
    /// key with garbage bits is the one case the fallback cannot catch: the rebuild prefers a snapshotted value to the cluster's own. Which bucket a tear lands
    /// on is luck — a test that tore the highest allocated chunk's page passed while that page held overflow chunks and failed once it held buckets (#1205).
    /// </remarks>
    private Dictionary<long, ushort> SnapshotEnabledBits(RawValuePagedHashMap<long, PersistentStore> map)
    {
        var snapshot = new Dictionary<long, ushort>();

        // Read and released (EP-02): the map can be larger than the cache, and an epoch-tagged walk of it pinned all of it before the first batch point
        // (review of #1183). Each entry's address is used before the accessor's next read.
        var accessor = map.Segment.CreateScanAccessor();
        var action = new EnabledBitsSnapshotAction { Snapshot = snapshot };
        map.ForEachEntryQuiescent(ref accessor, ref action, MMF.IsSuspectPage);
        accessor.Dispose();
        return snapshot;
    }

    private struct EnabledBitsSnapshotAction : RawValuePagedHashMap<long, PersistentStore>.IEntryAction<long>
    {
        public Dictionary<long, ushort> Snapshot;

        public unsafe bool Process(long key, byte* value)
        {
            Snapshot[key] = EntityRecordAccessor.GetHeader(value).EnabledBits;
            return true;
        }
    }

    /// <summary>Recovery, before the log replay: marks allocated every chunk a Versioned chain names (#1251; see the per-table method).</summary>
    private void ReserveChainChunksAfterCrash()
    {
        using var guard = EpochGuard.Enter(EpochManager);
        _reservedContentChunks = [];
        ChainChunksReservedAtOpen = 0;

        // The chains the live records name — a named root among them, adopted by its entity — and every chain the scan finds, named roots included. The
        // records alone were not enough, nor with the unnamed chunks: the replay then handed out chunks a chain it grows names (market, 10 cycles each: 4 and
        // 5 in 10 failed against 1 with every chain, one on a chain that ended early; not explained yet, review of #1251). A chunk whose header is none is
        // skipped by the walk, which takes no lock.
        ChainsCollapsedAtOpen = 0;
        var changeSet = MMF.CreateChangeSet();
        try
        {
            foreach (var (table, roots) in CollectLiveChainRoots(takeRecordRoots: true))
            {
                // Before the union: only the chains the records name (a flat archetype's, as its scan finds them) — a named chunk the scan accepts can be a
                // live overflow chunk.
                MarkOpenPhase("Reserve.Collapse");
                var collapsed = ComponentRevisionManager.CollapseTornChainsBeforeReplay(table, roots, changeSet);
                ChainsCollapsedAtOpen += collapsed;
                var reserved = _reservedContentChunks[table] = [];
                MarkOpenPhase("Reserve.ChainHeads");
                roots.UnionWith(ChainHeadsForReservation(table, collapsed > 0));
                MarkOpenPhase("Reserve.Walk");
                ChainChunksReservedAtOpen += ComponentRevisionManager.ReserveChainChunksAfterCrash(table, roots, reserved);
                MarkOpenPhase("Reserve.LiveRoots");
            }
        }
        finally
        {
            changeSet.SaveChanges();
            _crashChainHeads = null;
            _crashRecordRoots = null;
        }
    }

    /// <summary>
    /// Between bounded batches of a crash open's pass, or of the index rebuild on any open (#1183, CK-08): the batch's <paramref name="changeSet"/>, if
    /// any, has its marks released — its pages stay owed (PS-10), unevictable until written — the pages the batch touched stop being epoch-held (the
    /// thread's pin moves to a new epoch), and once the owed pages pass the dirty-page threshold a flush-only cycle writes them. Released, not saved
    /// (#1588): saved, every batch of 1,024 entities wrote the pages it dirtied, and the index rebuild's random inserts re-dirtied the same B+Tree pages
    /// batch after batch — a 7 GB world's crash open at 512 MiB wrote more than 91 GB in 5.5 min without finishing; released, it recovered in 95 s writing
    /// 15.3 GB. A pass calls it only where it holds no page address across the call: the refresh moves the pin of every scope on this thread. Samples the
    /// epoch-held pages first.
    /// </summary>
    internal void RecoveryBatchPoint(ChangeSet changeSet, RecoveryPass pass)
    {
        Debug.Assert(EpochManager.IsCurrentThreadInScope, "a recovery pass makes its batch points inside its epoch scope");
        if (!EpochManager.IsCurrentThreadInScope)
        {
            return;
        }

        // Counted first, so the number the probe sees is this batch point's own when several threads make them at once (the sorted index rebuild's
        // workers, #1588); the probe is serialised, so a test's counting closure stays exact.
        var made = Interlocked.Increment(ref _recoveryBatchPoints) - 1;
        var probe = RecoveryBatchPointProbe;
        if (probe != null)
        {
            lock (RecoveryBatchPointProbeLock)
            {
                probe(pass, made);
            }
        }

        ThrowIfRecoveryCheckpointerFailed();

        // Sampled: the census reads every slot, and a large database with a large cache makes tens of thousands of batch points (review).
        if ((made & (RecoveryEpochHeldSampleEvery - 1)) == 0)
        {
            var held = MMF.CountEpochProtectedPages();
            var peak = Volatile.Read(ref _peakRecoveryEpochHeldPages);
            while (held > peak)
            {
                var seen = Interlocked.CompareExchange(ref _peakRecoveryEpochHeldPages, held, peak);
                if (seen == peak)
                {
                    break;
                }

                peak = seen;
            }
        }

        changeSet?.ReleaseDirtyMarks();
        EpochManager.RefreshScope();
        var threshold = _options.Resources.CheckpointDirtyPageThresholdPercent;
        var limit = RecoveryFlushThresholdPercentForTest >= 0 ? RecoveryFlushThresholdPercentForTest
            : threshold > 0 ? Math.Min(threshold, RecoveryFlushMaxThresholdPercent) : RecoveryFlushMaxThresholdPercent;
        if (CheckpointManager != null && MMF.WritebackDebtPercent() >= limit)
        {
            // The debt is read again under the cycle lock: index rebuild workers queued behind one flush find it paid and run no empty cycle.
            CheckpointManager.RunFlushOnlyCycle(() => MMF.WritebackDebtPercent() >= limit);
            ThrowIfRecoveryCheckpointerFailed();
        }
    }

    /// <summary>
    /// A crash open fails once its checkpointer has latched a fatal failure (CK-06, CK-08): it could neither write what the recovery owes — a recovery
    /// larger than the cache would stall on back-pressure — nor seal it, and an open that succeeded unsealed handed the application an engine that never
    /// checkpoints again. Nothing is lost: the failed open closes as a crash, and the next open recovers again — CheckpointLSN has not moved, or, a
    /// fatal failure after the seal's own advance (recycling the WAL), moved only over data the cycle had fsynced.
    /// </summary>
    private void ThrowIfRecoveryCheckpointerFailed()
    {
        var fatal = CheckpointManager?.FatalError;
        if (fatal != null)
        {
            throw new DurabilityException(TyphonErrorCode.RecoveryCheckpointFailed,
                $"The open failed: the checkpointer hit a fatal failure before the open's recovery or index rebuild completed ({fatal.Message})", fatal);
        }
    }

    // The highest writeback debt, in percent of the cache, a crash open's pass lets build before it writes: the dirty-page trigger's, capped so that
    // disabling the trigger cannot disable this. Owed pages cannot be evicted, nor the batch's held ones: a quarter leaves the batch room (review).
    private const int RecoveryFlushMaxThresholdPercent = 25;

    // Every how many batch points the epoch-held census is taken (a power of two).
    private const int RecoveryEpochHeldSampleEvery = 16;

    /// <summary>The most pages an epoch scope held at this engine's open batch points, sampled every 16th (<see cref="RecoveryBatchPoint"/>).
    /// Diagnostic.</summary>
    internal int PeakRecoveryEpochHeldPages => Volatile.Read(ref _peakRecoveryEpochHeldPages);

    private int _peakRecoveryEpochHeldPages;

    /// <summary>Batch points this engine's open passes made, the index rebuild's on a clean open included. Diagnostic.</summary>
    internal int RecoveryBatchPoints => Volatile.Read(ref _recoveryBatchPoints);

    private int _recoveryBatchPoints;

    private static readonly Lock RecoveryBatchPointProbeLock = new();

    /// <summary>Entities, records or chains a recovery pass handles between two batch points. A test lowers it, [NonParallelizable], and restores it.</summary>
    internal static int RecoveryBatchSize { get; set; } = DefaultRecoveryBatchSize;

    /// <summary>The writeback debt, in percent of the cache, past which a batch point runs a flush-only cycle; -1 for the default. A test sets 0, so
    /// every batch point flushes, [NonParallelizable], and restores it.</summary>
    internal static int RecoveryFlushThresholdPercentForTest { get; set; } = -1;

    /// <summary>The default <see cref="RecoveryBatchSize"/>.</summary>
    internal const int DefaultRecoveryBatchSize = 1024;

    /// <summary>The crash-open passes that make batch points (<see cref="RecoveryBatchPoint"/>).</summary>
    internal enum RecoveryPass
    {
        EntityMap,
        VersionedHeads,
        Replay,
        Scrub,

        /// <summary>The index rebuild's stage: the cluster walk that copies the keys out (#1588).</summary>
        IndexStage,

        /// <summary>The index rebuild's build: the merge of each tree's runs and its bottom-up build.</summary>
        IndexBuild,

        /// <summary>The index rebuild's write-back of the multi-value element ids to the cluster tails.</summary>
        IndexWriteBack,
    }

    /// <summary>
    /// Called at each batch point with the pass and the batch points made so far, before the batch is saved: a test throws from it to stop a crash open
    /// in the middle of a pass, as a crash would, and reopens (#1183, AP-12). Test seam. Invoked under one static lock, so a probe must never wait on
    /// another thread that makes batch points: that thread would block on the lock the probe holds.
    /// </summary>
    internal static Action<RecoveryPass, int> RecoveryBatchPointProbe { get; set; }

    /// <summary>Live chains whose links ended before their length, collapsed by the last crash open before its replay (#1297). Diagnostic.</summary>
    internal int ChainsCollapsedAtOpen { get; private set; }

    // The content chunks the reservation took, per table: free on disk, so their bytes predate the chunk's allocation and their collection-buffer ids are
    // stale — the scrub frees them without releasing those (#1251). Recovery only, single-threaded.
    private Dictionary<ComponentTable, HashSet<int>> _reservedContentChunks;

    /// <summary>
    /// Chunks named by an on-disk chain and free in its segment's bitmap, reserved by the last crash open before its replay (#1251). Diagnostic.
    /// </summary>
    internal int ChainChunksReservedAtOpen { get; private set; }

    /// <summary>
    /// The chain roots the live entities' records name, per Versioned table — every table of every archetype, empty when no live entity holds it. Before the
    /// replay, the chains it walks and grows; after it, those the scrub keeps. A table is shared by the archetypes that hold its component, so its roots are
    /// the union of theirs. The records, not the chain-head scan: the scan keeps one root per entity, and an entity whose spawn the replay re-applied has two
    /// — the scrub kept the old and swept the one its record names; a destroyed entity's chain has no record, so it is no root and the sweep frees it
    /// (#1251). Before the replay (<paramref name="takeRecordRoots"/>), a cluster archetype whose map this open re-derived takes the roots its rebuild wrote
    /// into the records (#1665): nothing rewrites a record between the two, and those roots are what the walk would read back.
    /// </summary>
    private Dictionary<ComponentTable, HashSet<int>> CollectLiveChainRoots(bool takeRecordRoots = false)
    {
        var byTable = new Dictionary<ComponentTable, HashSet<int>>();
        foreach (var meta in OwnArchetypes())
        {
            var state = _archetypeStates[meta.ArchetypeId];
            if (state?.SlotToComponentTable == null)
            {
                continue;
            }

            var any = false;
            for (var slot = 0; slot < meta.ComponentCount; slot++)
            {
                var table = state.SlotToComponentTable[slot];
                if (table?.StorageMode == StorageMode.Versioned && table.CompRevTableSegment != null)
                {
                    byTable.TryAdd(table, []);
                    any = true;
                }
            }

            if (!any)
            {
                continue;
            }

            var clusterState = state.ClusterState;
            var slotToVi = clusterState?.Layout.SlotToVersionedIndex;
            if (takeRecordRoots && _crashRecordRoots != null && _crashRecordRoots.Remove(meta.ArchetypeId, out var recorded))
            {
                for (var slot = 0; slot < meta.ComponentCount; slot++)
                {
                    var table = state.SlotToComponentTable[slot];
                    if (recorded[slot] != null && table != null && byTable.TryGetValue(table, out var taken))
                    {
                        taken.EnsureCapacity(taken.Count + recorded[slot].Count);
                        taken.UnionWith(recorded[slot]);
                    }
                }

                if (VerifyRecordRootsForTest)
                {
                    VerifyRecordRoots(meta, state, recorded);
                }

                RecordRootsReusedAtOpen++;
                continue;
            }

            if (clusterState?.ClusterSegment == null || slotToVi == null)
            {
                // A flat archetype: its records hold no cluster to walk — its chains are found by the scan, as its map rebuild finds them.
                for (var slot = 0; slot < meta.ComponentCount; slot++)
                {
                    var table = state.SlotToComponentTable[slot];
                    if (table != null && byTable.TryGetValue(table, out var flat))
                    {
                        flat.UnionWith(ComponentRevisionManager.EnumerateVersionedChainHeads(table, RoutingIdOf(meta)).Values);
                    }
                }

                continue;
            }

            AddWalkedLiveRoots(meta, state, byTable);
        }

        // The chains of archetypes the file holds and this open did not load — a tool opening with part of the schema — have no record here: taken as the
        // scan finds them, with a root's header, not swept with the table's orphans. Those archetypes only: an unnamed chunk can be one no chain links, with
        // any bytes as its EntityPK — taken as a root for not being loaded, its length sized the scrub's spans (review of #1251).
        var unloaded = new HashSet<ushort>();
        if (_persistedArchetypes != null)
        {
            foreach (var (_, arch) in _persistedArchetypes.Values)
            {
                var routing = arch.RoutingId;
                if (routing != 0 && routing != NoRoutingId && (routing >= _stateByRouting.Length || _stateByRouting[routing]?.SlotToComponentTable == null))
                {
                    unloaded.Add(routing);
                }
            }
        }

        if (unloaded.Count > 0)
        {
            foreach (var (table, roots) in byTable)
            {
                var candidates = new List<int>();
                foreach (var (pk, chunkId) in ComponentRevisionManager.EnumerateVersionedChainHeads(table))
                {
                    if (unloaded.Contains(EntityId.FromRaw(pk).ArchetypeId))
                    {
                        candidates.Add(chunkId);
                    }
                }

                roots.UnionWith(ComponentRevisionManager.FilterChainRoots(table.CompRevTableSegment, candidates));
            }
        }

        return byTable;
    }

    /// <summary>The chain roots the records of a cluster archetype's live entities name, added to their tables' sets: a cluster walk and a map lookup per
    /// entity.</summary>
    private unsafe void AddWalkedLiveRoots(ArchetypeMetadata meta, ArchetypeEngineState state, Dictionary<ComponentTable, HashSet<int>> byTable)
    {
        var record = stackalloc byte[ClusterEntityRecordAccessor.MaxRecordSize];
        var clusterState = state.ClusterState;
        var layout = clusterState.Layout;
        var slotToVi = layout.SlotToVersionedIndex;
        var clusterAccessor = clusterState.ClusterSegment.CreateScanAccessor();
        var mapAccessor = state.EntityMap.Segment.CreateScanAccessor();
        try
        {
            for (var c = 0; c < clusterState.ActiveClusterCount; c++)
            {
                var clusterChunkId = clusterState.ActiveClusterIds[c];
                var clusterBase = clusterAccessor.GetChunkAddress(clusterChunkId);
                var occupancy = *(ulong*)clusterBase;
                while (occupancy != 0)
                {
                    var slotIndex = BitOperations.TrailingZeroCount(occupancy);
                    occupancy &= occupancy - 1;
                    var entityPk = *(long*)(clusterBase + layout.EntityIdsOffset + slotIndex * 8);
                    if (!state.EntityMap.TryGet(EntityId.FromRaw(entityPk).EntityKey, record, ref mapAccessor))
                    {
                        continue;
                    }

                    for (var slot = 0; slot < meta.ComponentCount; slot++)
                    {
                        var vi = slotToVi[slot];
                        var table = state.SlotToComponentTable[slot];
                        var chainRoot = vi >= 0 ? ClusterEntityRecordAccessor.GetCompRevFirstChunkId(record, vi) : 0;
                        if (chainRoot != 0 && table != null && byTable.TryGetValue(table, out var roots))
                        {
                            roots.Add(chainRoot);
                        }
                    }

                    // The record buffer is reused: the scan accessor may have moved since, so the cluster's base is re-read.
                    clusterBase = clusterAccessor.GetChunkAddress(clusterChunkId);
                }
            }
        }
        finally
        {
            clusterAccessor.Dispose();
            mapAccessor.Dispose();
        }
    }

    /// <summary>
    /// When set, a crash open's reservation also walks each archetype whose roots it takes from the EntityMap rebuild, and throws when the two differ. Test
    /// seam.
    /// </summary>
    internal static bool VerifyRecordRootsForTest { get; set; }

    private void VerifyRecordRoots(ArchetypeMetadata meta, ArchetypeEngineState state, List<int>[] recorded)
    {
        var walked = new Dictionary<ComponentTable, HashSet<int>>();
        var expected = new Dictionary<ComponentTable, HashSet<int>>();
        for (var slot = 0; slot < meta.ComponentCount; slot++)
        {
            var table = state.SlotToComponentTable[slot];
            if (table?.StorageMode == StorageMode.Versioned && table.CompRevTableSegment != null)
            {
                walked.TryAdd(table, []);
                expected.TryAdd(table, []);
                if (recorded[slot] != null)
                {
                    expected[table].UnionWith(recorded[slot]);
                }
            }
        }

        AddWalkedLiveRoots(meta, state, walked);
        foreach (var (table, roots) in walked)
        {
            if (!roots.SetEquals(expected[table]))
            {
                ThrowHelper.ThrowInvalidOp(
                    $"{meta.Name}: the rebuild's record roots of {table} differ from the walk's ({expected[table].Count} vs {roots.Count}).");
            }
        }
    }

    /// <summary>
    /// Recovery Phase-4 SCRUB (03-recovery.md §6, D1): after the WAL window has been applied, collapse every Versioned revision chain to its HEAD — the
    /// highest-TSN committed element — freeing all older revisions' content chunks and the chain's overflow table chunks. The history horizon resets at
    /// crash (D1): post-recovery there are no readers of pre-crash snapshots, so no MVCC history is retained. Chain roots (the first chunks the EntityMap
    /// references) are preserved in place, so the EntityMap stays valid and locations are unchanged. Cluster HEAD values are unaffected — scrub keeps the
    /// head's content chunk, so the values written by <see cref="ArchetypeClusterState.RebuildVersionedHeadFromChain"/> + the WAL apply remain correct.
    /// Invoked only on the crash path (CrashRecoveryAtOpen: an unclean close with WAL segments, or a forced open); a clean reopen keeps its chains for lazy
    /// cleanup.
    /// Per table, over the roots the live records name (<see cref="CollectLiveChainRoots"/>): a sweep per archetype freed the chains of the other
    /// archetypes sharing the table (#1251).
    /// </summary>
    private void ScrubVersionedChains()
    {
        using var guard = EpochGuard.Enter(EpochManager);
        var changeSet = MMF.CreateChangeSet();

        // RB-05: a consolidating checkpoint can advance committed revision TSNs into the data file WITHOUT leaving them in the WAL window (which then recovers
        // empty). The persisted BK_NextFreeTSN is only refreshed on a clean shutdown, so on a hard crash NextFreeTSN can land BELOW the newest consolidated
        // revision — every post-recovery reader then snapshots before it and MVCC hides the latest value. The scrub already visits every committed chain head,
        // so track the max surviving TSN here and advance the allocator past it.
        long maxRecoveredTsn = 0;
        try
        {
            MarkOpenPhase("Scrub.LiveRoots");
            foreach (var (table, roots) in CollectLiveChainRoots())
            {
                MarkOpenPhase("Scrub.Chains");
                var revAccessor = table.CompRevTableSegment.CreateChunkAccessor(changeSet);
                var contentAccessor = table.ComponentSegment.CreateChunkAccessor(changeSet);
                Action batchPoint = () => RecoveryBatchPoint(changeSet, RecoveryPass.Scrub);
                try
                {
                    var dropped = new List<int>();
                    var stale = new HashSet<int>();
                    var sinceBatchPoint = 0;
                    foreach (var firstChunkId in roots)
                    {
                        // Between chains, every RecoveryBatchSize of them: the accessors' writes committed, the scrubbed pages saved and unpinned (#1183,
                        // CK-08). A chain's scrub keeps no address past its own call.
                        if (++sinceBatchPoint > RecoveryBatchSize)
                        {
                            revAccessor.CommitChanges();
                            contentAccessor.CommitChanges();
                            batchPoint();
                            sinceBatchPoint = 1;
                        }

                        ComponentRevisionManager.ScrubChainToHead(table, firstChunkId, ref revAccessor, ref contentAccessor, dropped, stale, out var headTsn,
                            roots);
                        if (headTsn > maxRecoveredTsn)
                        {
                            maxRecoveredTsn = headTsn;
                        }
                    }

                    // The dropped content, freed once every head of the table is known: a torn element may name a chunk another head holds (#1251).
                    if (_reservedContentChunks != null && _reservedContentChunks.TryGetValue(table, out var reserved))
                    {
                        stale.UnionWith(reserved);
                    }

                    MarkOpenPhase("Scrub.FreeDropped");
                    ComponentRevisionManager.FreeDroppedContent(table, roots, dropped, stale, ref revAccessor, ref contentAccessor, batchPoint);

                    // Orphan sweep (§6): every chain is now collapsed to its root, so reclaim any chunk leaked by an interrupted pre-crash op — allocated but
                    // unreachable from a chain root or a surviving head's content. A chain no live record names is no root: the replay's destroys, the old
                    // roots of the spawns it re-applied.
                    MarkOpenPhase("Scrub.Sweep");
                    ComponentRevisionManager.SweepTableOrphans(table, roots, ref revAccessor, ref contentAccessor, batchPoint);
                }
                finally
                {
                    revAccessor.Dispose();
                    contentAccessor.Dispose();
                }
            }

            MarkOpenPhase("Scrub.Finish");
            _reservedContentChunks = null;

            // Advance the TSN allocator past the newest committed revision found in the persisted chains, so post-recovery readers can see a consolidated
            // revision whose WAL window recovered empty (it would otherwise be MVCC-invisible at a too-low snapshot — RB-05).
            if (maxRecoveredTsn > TransactionChain.NextFreeId)
            {
                TransactionChain.SetNextFreeId(maxRecoveredTsn);
            }
        }
        finally
        {
            changeSet.SaveChanges();
        }
    }

    /// <summary>Component-collection chunks the crash open's sweep freed: owned by no buffer that live data names (#1307). Diagnostic.</summary>
    internal int CollectionChunksSweptAtOpen { get; private set; }

    /// <summary>
    /// The crash open's sweep of the component-collection segments (#1307, REAP-02). Every buffer that live data names is reachable — its root, the chain
    /// from it, and its free chain — and every other allocated chunk is freed. Live data is every allocated content chunk of every table with a collection
    /// field (a Versioned table's chain heads, the scrub having freed the rest; the system catalogs' rows; a flat archetype's components) and every slot of
    /// every cluster of an archetype with a SingleVersion collection. Both are supersets of what is live: a handle read from a chunk that is no live row only
    /// keeps a buffer, and its walk is bounded and checked, so a stray id frees nothing that is named.
    /// </summary>
    /// <remarks>
    /// Stands down when a handle could be where this process does not look: a persisted component with a collection field and no table loaded, or a
    /// persisted archetype with no state — its buffers would read as named by nothing and be freed under data a later open loads. Leaked, they cost space.
    /// </remarks>
    private unsafe void SweepCollectionOrphans()
    {
        if (_componentCollectionSegmentByStride.IsEmpty)
        {
            return;
        }

        var unloaded = FirstUnloadedCollectionHandleSource();
        if (unloaded != null)
        {
            LogCollectionSweepStoodDown(unloaded);
            return;
        }

        using var guard = EpochGuard.Enter(EpochManager);
        var changeSet = MMF.CreateChangeSet();
        try
        {
            var named = new Dictionary<ChunkBasedSegment<PersistentStore>, HashSet<int>>();

            // The segments a handle source this sweep reads points into; only those are swept. The schema catalog's table reopens without its collection
            // info (#387), so its field lists — and the archetypes' component names — are noted from the rows the open read: through the table, the sweep
            // had no handle into the field lists' segment and freed it whole (review).
            var swept = new HashSet<ChunkBasedSegment<PersistentStore>>();
            var fieldListSegment = GetComponentCollectionSegment<FieldR1>();
            swept.Add(fieldListSegment);
            foreach (var (_, (_, comp)) in _persistedComponents ?? [])
            {
                NoteNamedBuffer(named, fieldListSegment, comp.Fields._bufferId);
            }

            // A migration's new rows are named by no durable row until its commit, which comes after this sweep (SCHEMA-09): swept, their field lists
            // would be freed under a row the commit is about to publish.
            NotePendingSchemaCommitBuffers(named, fieldListSegment);

            var componentNamesSegment = GetComponentCollectionSegment<String64>();
            swept.Add(componentNamesSegment);
            foreach (var (_, (_, arch)) in _persistedArchetypes ?? [])
            {
                NoteNamedBuffer(named, componentNamesSegment, arch.ComponentNames._bufferId);
            }

            foreach (var table in GetAllComponentTables())
            {
                if (!table.HasCollections || table.ComponentSegment == null)
                {
                    continue;
                }

                foreach (var f in table.CollectionFields)
                {
                    swept.Add(f.Vsbs.Segment);
                }

                var scan = table.ComponentSegment.CreateScanAccessor();
                try
                {
                    foreach (var chunkId in table.ComponentSegment.AllocatedChunks())
                    {
                        var data = scan.GetChunkAddress(chunkId) + table.ComponentOverhead;
                        foreach (var f in table.CollectionFields)
                        {
                            NoteNamedBuffer(named, f.Vsbs.Segment, *(int*)(data + f.OffsetInComponentStorage));
                        }
                    }
                }
                finally
                {
                    scan.Dispose();
                }
            }

            foreach (var meta in OwnArchetypes())
            {
                var cs = _archetypeStates[meta.ArchetypeId]?.ClusterState;
                if (cs?.CollectionSlots == null || cs.ClusterSegment == null)
                {
                    continue;
                }

                var layout = cs.Layout;
                var scan = cs.ClusterSegment.CreateScanAccessor();
                try
                {
                    foreach (var clusterChunkId in cs.ClusterSegment.AllocatedChunks())
                    {
                        var clusterBase = scan.GetChunkAddress(clusterChunkId);
                        foreach (var slot in cs.CollectionSlots)
                        {
                            for (var i = 0; i < layout.ClusterSize; i++)
                            {
                                var compBase = clusterBase + layout.ComponentOffset(slot.Slot) + i * layout.ComponentSize(slot.Slot);
                                foreach (var f in slot.Fields)
                                {
                                    NoteNamedBuffer(named, f.Vsbs.Segment, *(int*)(compBase + f.OffsetInComponentStorage));
                                }
                            }
                        }
                    }
                }
                finally
                {
                    scan.Dispose();
                }
            }

            var sinceBatchPoint = 0;
            foreach (var segment in _componentCollectionSegmentByStride.Values)
            {
                // A segment no handle source this sweep reads points into is left as it is: what names its buffers is not known here.
                if (!swept.Contains(segment))
                {
                    continue;
                }

                var owned = new HashSet<int>();
                if (named.TryGetValue(segment, out var roots))
                {
                    var scan = segment.CreateScanAccessor();
                    try
                    {
                        foreach (var root in roots)
                        {
                            CollectBufferChunks(segment, ref scan, root, owned);
                        }
                    }
                    finally
                    {
                        scan.Dispose();
                    }
                }

                foreach (var chunkId in segment.AllocatedChunks())
                {
                    // A held chunk is a free already made (the scrub's, the replay's releases): freed again, it counts as a double free (REAP-02).
                    if (owned.Contains(chunkId) || segment.IsChunkHeld(chunkId))
                    {
                        continue;
                    }

                    if (++sinceBatchPoint > RecoveryBatchSize)
                    {
                        RecoveryBatchPoint(changeSet, RecoveryPass.Scrub);
                        sinceBatchPoint = 1;
                    }

                    segment.FreeChunk(chunkId);
                    CollectionChunksSweptAtOpen++;
                }
            }
        }
        finally
        {
            changeSet.SaveChanges();
        }
    }

    // A handle read from content: noted when it addresses an allocated chunk of its segment. A stray id that does only keeps chunks.
    private static void NoteNamedBuffer(Dictionary<ChunkBasedSegment<PersistentStore>, HashSet<int>> named, ChunkBasedSegment<PersistentStore> segment,
        int bufferId)
    {
        if (bufferId <= 0 || bufferId >= segment.ChunkCapacity || !segment.IsChunkAllocatedUnpinned(bufferId))
        {
            return;
        }

        if (!named.TryGetValue(segment, out var roots))
        {
            named[segment] = roots = [];
        }

        roots.Add(bufferId);
    }

    // The chunks a buffer owns: its root, the chain from it, and its free chain (as VariableSizedBufferSegmentBase frees them). Each step checked and the walk
    // bounded; one that reaches a chunk already owned stops, as that chunk's own walk covers the rest.
    private static unsafe void CollectBufferChunks(ChunkBasedSegment<PersistentStore> segment, ref ChunkAccessor<PersistentStore> scan, int root,
        HashSet<int> owned)
    {
        if (!owned.Add(root))
        {
            return;
        }

        var firstFree = scan.GetChunk<VariableSizedBufferRootHeader>(root).FirstFreeChunkId;
        for (var pass = 0; pass < 2; pass++)
        {
            var next = pass == 0 ? *(int*)scan.GetChunkAddress(root) : firstFree;
            for (var steps = 0; steps < segment.AllocatedChunkCount; steps++)
            {
                if (next <= 0 || next >= segment.ChunkCapacity || !segment.IsChunkAllocatedUnpinned(next) || !owned.Add(next))
                {
                    break;
                }

                next = *(int*)scan.GetChunkAddress(next);
            }
        }
    }

    // A source of collection handles this process does not load, or null: a persisted component with a collection field and no table, a persisted archetype
    // with no state.
    private string FirstUnloadedCollectionHandleSource()
    {
        var loadedComponents = new HashSet<string>();
        foreach (var table in GetAllComponentTables())
        {
            loadedComponents.Add(table.Definition.Name);

            // A loaded table whose schema declares a collection field it has no info for: its handles would read as none. The catalog's own table is the
            // one expected (#387), its handles noted from its rows.
            if (!table.HasCollections && !ReferenceEquals(table, _componentsTable))
            {
                foreach (var field in table.Definition.FieldsByName.Values)
                {
                    if (field.Type == FieldType.Collection)
                    {
                        return $"component '{table.Definition.Name}' (its collection info not restored)";
                    }
                }
            }
        }

        if (_persistedFieldsByComponent != null)
        {
            foreach (var (name, fields) in _persistedFieldsByComponent)
            {
                if (loadedComponents.Contains(name))
                {
                    continue;
                }

                foreach (var field in fields)
                {
                    if (field.Type == FieldType.Collection)
                    {
                        return $"component '{name}'";
                    }
                }
            }
        }

        if (_persistedArchetypes != null)
        {
            var loadedArchetypes = new HashSet<string>();
            foreach (var meta in OwnArchetypes())
            {
                if (_archetypeStates[meta.ArchetypeId] != null)
                {
                    loadedArchetypes.Add(meta.Name);
                }
            }

            foreach (var name in _persistedArchetypes.Keys)
            {
                if (!loadedArchetypes.Contains(name))
                {
                    return $"archetype '{name}'";
                }
            }
        }

        return null;
    }

    [LoggerMessage(LogLevel.Warning,
        "Crash open: the component-collection sweep stood down — {source} is in the data file and not loaded, so a buffer it names would read as named by "
        + "nothing. Orphaned buffers stay allocated")]
    private partial void LogCollectionSweepStoodDown(string source);

    /// <summary>
    /// Resolve the persisted <see cref="ArchetypeR1"/> row for a runtime archetype on reopen, matching by durable <see cref="ArchetypeMetadata.Name"/> first,
    /// then by <see cref="ArchetypeMetadata.PreviousName"/> (#514 D4 rename hatch) so a renamed archetype keeps its routing id and data. Returns <c>false</c>
    /// for a genuinely new archetype. <see cref="PersistNewArchetypes"/> carries the name forward on disk after a <see cref="ArchetypeMetadata.PreviousName"/>
    /// match, so the fallback only fires on the first reopen following a rename.
    /// </summary>
    private bool TryGetPersistedArchetype(ArchetypeMetadata meta, out (int ChunkId, ArchetypeR1 Arch) persisted)
    {
        if (_persistedArchetypes.TryGetValue(meta.Name, out persisted))
        {
            return true;
        }
        if (meta.PreviousName != null && _persistedArchetypes.TryGetValue(meta.PreviousName, out persisted))
        {
            return true;
        }
        persisted = default;
        return false;
    }

    /// <summary>
    /// Removes every pre-#661 bootstrap entry that carried a per-archetype index segment root, so a database reopened by this build sheds them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Retiring the key means deleting it, not merely ceasing to read it. Every surviving entry costs ~22 B of a fixed 8016 B bootstrap page
    /// (<c>ManagedPagedMMF</c>), and overflow throws from inside <c>PersistMetaNow</c> — under <c>_metaLock</c>, mid-checkpoint — surfacing as a CK-06 cycle
    /// failure rather than at the point of fault. Leaving dead keys behind would keep that ceiling in place for exactly the databases the move was meant to
    /// relieve.
    /// </para>
    /// <para>
    /// Swept by PREFIX rather than per archetype, because the id in the key is precisely what could not be trusted: on a database whose catalog numbering has
    /// shifted since it was written, removing the key the CURRENT id names would leave the one it was actually stored under orphaned forever — the ceiling
    /// preserved by the very instability the move was made to escape. The prefix is dead key space, so taking all of it is both correct and complete.
    /// </para>
    /// </remarks>
    private void DropLegacyClusterIndexBootstrapKeys()
    {
        List<string> stale = null;
        foreach (var key in MMF.Bootstrap.Keys)
        {
            if (key.StartsWith("clusterindex.", StringComparison.Ordinal) || key.StartsWith("clusterindexs64.", StringComparison.Ordinal))
            {
                (stale ??= []).Add(key);
            }
        }

        if (stale == null)
        {
            return;
        }

        // Snapshot first: Keys is a live view over the dictionary being mutated.
        for (var i = 0; i < stale.Count; i++)
        {
            MMF.Bootstrap.Remove(stale[i]);
        }
    }

    private void LoadPersistedArchetypes()
    {
        var archetypesTable = GetComponentTable<ArchetypeR1>();
        if (archetypesTable == null)
        {
            return;
        }

        using var guard = EpochGuard.Enter(EpochManager);
        var segment = archetypesTable.ComponentSegment;
        var capacity = segment.ChunkCapacity;

        for (var chunkId = 1; chunkId < capacity; chunkId++)
        {
            if (!segment.IsChunkAllocated(chunkId))
            {
                continue;
            }

            if (SystemCrud.Read(archetypesTable, chunkId, out ArchetypeR1 arch, EpochManager))
            {
                _persistedArchetypes[arch.Name.AsString] = (chunkId, arch);
            }
        }
    }

    /// <summary>What <see cref="ClassifyArchetypeSchema"/> found when it matched a runtime archetype against its persisted row (design 07 §5.2).</summary>
    internal enum ArchetypeSchemaVerdict : byte
    {
        /// <summary>No persisted row: a new archetype.</summary>
        New,

        /// <summary>Same component names in the same order, same revision.</summary>
        Identical,

        /// <summary>The set is identical once the rename journal resolves the stored names, but the stored names are stale. Opens as is.</summary>
        NamesRefreshed,

        /// <summary>Identical set, higher revision: a metadata-only change.</summary>
        RevisionOnly,

        /// <summary>The set or its order changed, with an effective revision increase and no removal: a component-set migration.</summary>
        SetChange,
    }

    /// <summary>
    /// The resolution of every archetype's slots to this engine's <see cref="ComponentTable"/>s, by catalog id, for each archetype whose slots all resolve.
    /// An archetype with a slot no registered component answers is recorded in <see cref="_skippedArchetypes"/> instead.
    /// </summary>
    private Dictionary<ushort, ComponentTable[]> ResolveArchetypeSlots()
    {
        var resolved = new Dictionary<ushort, ComponentTable[]>();
        foreach (var meta in OwnArchetypes())
        {
            // Connect slots to ComponentTables — skip archetypes with unregistered component types
            if (meta._slotToComponentType == null || meta.ComponentCount == 0 || HideArchetypeForTest?.Invoke(meta) == true)
            {
                continue;
            }

            var slotToTable = new ComponentTable[meta.ComponentCount];
            var skippedSlot = -1;
            for (var slot = 0; slot < meta.ComponentCount; slot++)
            {
                var compType = meta._slotToComponentType[slot];
                if (compType == null)
                {
                    skippedSlot = slot;
                    break;
                }

                // Schema evolution fallback: the CLR type may be from an older version (V1)
                // while the registered ComponentTable uses the newer version (V2).
                // Fall back to schema-name matching since both versions share the same name.
                var table = GetComponentTable(compType) ?? FindComponentTableBySchemaName(compType);
                if (table == null)
                {
                    skippedSlot = slot;
                    break;
                }
                slotToTable[slot] = table;
            }

            // The registry is process-wide, so an archetype another part of the process declared is skipped here as a matter of course and cannot be refused.
            // What is recorded is why, so the first call that reaches the archetype can say it instead of describing a state it is not in (#1071). The slot
            // only: the message is built when one is read, not for every foreign archetype on every open.
            if (skippedSlot >= 0)
            {
                (_skippedArchetypes ??= [])[meta.ArchetypeId] = new SkippedArchetype(ArchetypeSkipReason.UnresolvedSlot, skippedSlot, 0);
                continue;
            }

            resolved[meta.ArchetypeId] = slotToTable;
        }

        return resolved;
    }

    /// <summary>
    /// D3 (SCHEMA-10): among the archetypes this open consumes, one per durable name. The highest <c>[Archetype(Revision)]</c> is consumed; every lower one is
    /// removed from <paramref name="resolved"/>, recorded in <see cref="_skippedArchetypes"/> as <see cref="ArchetypeSkipReason.Superseded"/> and logged once.
    /// Two at one revision refuse the open (R8).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Runs before any routing id is read or assigned: before it, two classes of one name both reached the per-archetype pass and were matched to ONE
    /// persisted row, each reading the other's cluster under its own layout.
    /// </para>
    /// <para>
    /// Grouped by the persisted row an archetype matches when it matches one (its <see cref="ArchetypeMetadata.Name"/>, else its
    /// <see cref="ArchetypeMetadata.PreviousName"/>), by its name otherwise — so a class carrying a rename hint and a class still declaring the old name are
    /// one durable identity, as the row they would share says. Only archetypes whose slots all resolve compete: a revision whose components this engine
    /// does not register is skipped for that reason already, and never displaces the one it can open.
    /// </para>
    /// </remarks>
    private void ResolveDurableNameDuplicates(Dictionary<ushort, ComponentTable[]> resolved, bool log = true)
    {
        Dictionary<string, ArchetypeMetadata> first = null;
        Dictionary<string, List<ArchetypeMetadata>> groups = null;
        foreach (var meta in OwnArchetypes())
        {
            if (!resolved.ContainsKey(meta.ArchetypeId))
            {
                continue;
            }

            var key = TryGetPersistedArchetype(meta, out var persisted) ? persisted.Arch.Name.AsString : meta.Name;
            first ??= new Dictionary<string, ArchetypeMetadata>(StringComparer.Ordinal);
            if (first.TryAdd(key, meta))
            {
                continue;
            }

            groups ??= new Dictionary<string, List<ArchetypeMetadata>>(StringComparer.Ordinal);
            if (!groups.TryGetValue(key, out var group))
            {
                groups[key] = group = [first[key]];
            }
            group.Add(meta);
        }

        if (groups == null)
        {
            return;
        }

        foreach (var (name, group) in groups)
        {
            var winner = group[0];
            for (var i = 1; i < group.Count; i++)
            {
                if (group[i].Revision > winner.Revision)
                {
                    winner = group[i];
                }
            }

            // Any two at one revision refuse, not only a tie at the top: the revision is the only thing that orders two declarations of one name.
            for (var i = 0; i < group.Count; i++)
            {
                for (var j = i + 1; j < group.Count; j++)
                {
                    if (group[i].Revision == group[j].Revision)
                    {
                        throw new ArchetypeSchemaException(name, ArchetypeSchemaErrorKind.DuplicateName,
                            $"Archetype name '{name}' is declared by two classes in one load context, '{group[i].ArchetypeType.Name}' and "
                            + $"'{group[j].ArchetypeType.Name}', both at revision {group[i].Revision}. A load context holds one archetype per name: give the "
                            + "newer declaration a higher revision, or remove one.");
                    }
                }
            }

            for (var i = 0; i < group.Count; i++)
            {
                var loser = group[i];
                if (ReferenceEquals(loser, winner))
                {
                    continue;
                }

                resolved.Remove(loser.ArchetypeId);
                (_skippedArchetypes ??= [])[loser.ArchetypeId] = new SkippedArchetype(ArchetypeSkipReason.Superseded, -1, winner.ArchetypeId);
                if (log)
                {
                    LogArchetypeRevisionSuperseded(name, loser.ArchetypeType.Name, loser.Revision, winner.ArchetypeType.Name, winner.Revision);
                }
            }
        }
    }

    [LoggerMessage(LogLevel.Warning,
        "Archetype '{name}': '{loserType}' (revision {loserRevision}) is superseded by '{winnerType}' (revision {winnerRevision}) in this load context and is "
        + "not opened.")]
    private partial void LogArchetypeRevisionSuperseded(string name, string loserType, int loserRevision, string winnerType, int winnerRevision);

    /// <summary>
    /// The component rename journal (SCHEMA-04) as a map from every former name to the name its component carries now, chains collapsed, or null when the
    /// journal records no component rename (design 07 §4.4).
    /// </summary>
    /// <remarks>
    /// Nothing rewrites <see cref="ArchetypeR1.ComponentNames"/> when a component is renamed, so an archetype persisted before a rename keeps the old name
    /// forever; matched without the journal, a rename reads as a removal plus an addition. This open's own renames are already in the table: the
    /// carry-forward saves its journal row at registration.
    /// </remarks>
    private Dictionary<string, string> BuildComponentRenameMap()
    {
        Dictionary<string, string> map = null;
        List<string> redirect = null;
        var history = GetSchemaHistory();
        for (var i = 0; i < history.Count; i++)
        {
            var entry = history[i];
            if (entry.Kind != SchemaChangeKind.Rename || entry.Target != SchemaObjectKind.Component)
            {
                continue;
            }

            var previous = entry.PreviousName.AsString;
            var current = entry.ComponentName.AsString;
            if (string.Equals(previous, current, StringComparison.Ordinal))
            {
                continue;
            }

            map ??= new Dictionary<string, string>(StringComparer.Ordinal);

            // Oldest first, so every name that led to `previous` now leads on to `current`.
            redirect?.Clear();
            foreach (var (from, to) in map)
            {
                if (string.Equals(to, previous, StringComparison.Ordinal))
                {
                    (redirect ??= []).Add(from);
                }
            }
            if (redirect != null)
            {
                foreach (var from in redirect)
                {
                    map[from] = current;
                }
            }
            map[previous] = current;
        }

        return map;
    }

    /// <summary>
    /// A persisted component name as this catalog knows it: the name itself while the catalog holds a row for it, else the journal's current name for it.
    /// </summary>
    /// <remarks>
    /// The catalog is checked first because a former name can be taken again by a new component after its rename: a list written after that names the new
    /// component, and the catalog row is the evidence. A list written before it and still naming the old component is indistinguishable from it; that
    /// ambiguity predates this code and is not created by it.
    /// </remarks>
    private string ResolvePersistedComponentName(string persistedName, Dictionary<string, string> renameMap)
        => renameMap != null
           && (_persistedComponents == null || !_persistedComponents.ContainsKey(persistedName))
           && renameMap.TryGetValue(persistedName, out var current)
            ? current
            : persistedName;

    /// <summary>A name as the catalog stores it: <see cref="String64"/> truncates, so a runtime name compares with a stored one only through it.</summary>
    private static string DurableComponentName(string name) => ((String64)name).AsString;

    /// <summary>
    /// The component schema names an <see cref="ArchetypeR1"/> row stores, in persisted slot order (design 07 §4.1).
    /// </summary>
    /// <exception cref="ArchetypeSchemaException">R5: the row records more components than an archetype can hold, the buffer is absent on a row with
    /// components or is not an allocated buffer, cannot be read, or holds a different number of names.</exception>
    /// <remarks>
    /// Read through a shared, timed lock: a lock word left held would fail the read loudly, never return stale names, and a crash open has already reset
    /// every collection-buffer lock as its segments loaded, before <see cref="InitializeArchetypes"/> (PS-20, <c>ResetCollectionBufferLocksAfterCrash</c>).
    /// </remarks>
    internal string[] ReadPersistedComponentNames(in ArchetypeR1 row, string archetypeName)
    {
        if (row.ComponentCount == 0)
        {
            return [];
        }

        // A count no archetype can have is a corrupt row: refused here, before anything builds a slot map from it (ArchetypeSetDiff.Compute would throw a
        // bare ArgumentException).
        if (row.ComponentCount > ArchetypeSetDiff.MaxSlots)
        {
            throw NamesUnreadable(archetypeName,
                $"belongs to a row of {row.ComponentCount} components, more than an archetype can hold ({ArchetypeSetDiff.MaxSlots})");
        }

        var bufferId = row.ComponentNames._bufferId;
        if (bufferId == 0)
        {
            throw NamesUnreadable(archetypeName, $"is missing (buffer id 0 on a row of {row.ComponentCount} components)");
        }

        var names = new string[row.ComponentCount];
        var count = 0;
        using (EpochGuard.Enter(EpochManager))
        {
            // A buffer id that names no allocated chunk of the names segment is corrupt too; read, it would fail inside the buffer segment with a message
            // naming no archetype, or read another buffer's chunk.
            var segment = GetComponentCollectionSegment<String64>();
            if (bufferId < 0 || bufferId >= segment.ChunkCapacity || !segment.IsChunkAllocated(bufferId))
            {
                throw NamesUnreadable(archetypeName, $"names buffer {bufferId}, which is not an allocated buffer of the component-name segment");
            }

            var vsbs = GetComponentCollectionVSBS<String64>();
            try
            {
                foreach (ref readonly var name in vsbs.EnumerateBuffer(bufferId))
                {
                    if (count == names.Length)
                    {
                        throw NamesUnreadable(archetypeName, $"holds more names than the row's {row.ComponentCount} components");
                    }
                    names[count++] = name.AsString;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException and not ArchetypeSchemaException or InvalidDataException or IndexOutOfRangeException
                                           or ArgumentException or TimeoutException)
            {
                throw NamesUnreadable(archetypeName, $"cannot be read from buffer {bufferId} ({ex.GetType().Name}: {ex.Message})");
            }
        }

        if (count != names.Length)
        {
            throw NamesUnreadable(archetypeName, $"holds {count} names for the row's {row.ComponentCount} components");
        }

        return names;
    }

    private static ArchetypeSchemaException NamesUnreadable(string archetypeName, string reason)
        => new(archetypeName, ArchetypeSchemaErrorKind.NamesUnreadable,
            $"Archetype '{archetypeName}': its stored component list (ArchetypeR1.ComponentNames) {reason}, so its slots cannot be matched to this build's "
            + "components. Nothing of this archetype was modified.");

    /// <summary>
    /// Matches a runtime archetype against its persisted row slot by slot, by component schema name resolved through the rename journal (SCHEMA-11), and
    /// returns what it found or refuses the open (design 07 §5.2, §8). Replaces the count-and-revision check that let a same-count reorder or swap open
    /// silently, reinterpreted. Hands back the persisted component names, rename-resolved, in persisted slot order (null for a new archetype): what a
    /// migration rebuilds the persisted cluster geometry from (<see cref="BuildPersistedLayout"/>).
    /// </summary>
    /// <exception cref="ArchetypeSchemaException">R1, R3, R4, R5, R6.</exception>
    /// <remarks>
    /// <para>
    /// Order: a downgrade (R3) is refused before the names are read, whatever they say. Then a change of set or order without an effective revision increase
    /// (R1) — a same-count swap is a removal plus an addition, so it lands here rather than as a removal. Then a removal (R4). R7 and R9 need the entities and
    /// the chains, and are checked by the re-placement before its first claim.
    /// </para>
    /// <para>
    /// Every verdict but <see cref="ArchetypeSchemaVerdict.New"/> and <see cref="ArchetypeSchemaVerdict.Identical"/> hands back an
    /// <see cref="ArchetypeSetMigrationPlan"/> in <paramref name="set"/>, which the caller stages for the schema commit (SCHEMA-09).
    /// <see cref="ArchetypeSchemaVerdict.SetChange"/> carries the persisted geometry (<see cref="BuildPersistedLayout"/>, R6 when a name has no catalog row)
    /// and re-places every entity; <see cref="ArchetypeSchemaVerdict.RevisionOnly"/> and <see cref="ArchetypeSchemaVerdict.NamesRefreshed"/> rewrite the row
    /// alone — count, revision and a names buffer that names every component by its current name.
    /// </para>
    /// </remarks>
    private ArchetypeSchemaVerdict ClassifyArchetypeSchema(ArchetypeMetadata meta, ComponentTable[] slotToTable, Dictionary<string, string> renameMap,
        out string[] persistedNames, out ArchetypeSetMigrationPlan set)
    {
        persistedNames = null;
        set = null;
        if (!TryGetPersistedArchetype(meta, out var persisted))
        {
            return ArchetypeSchemaVerdict.New;
        }

        var arch = persisted.Arch;
        var storedRevision = arch.Revision;
        var revision = meta.Revision;

        // Named by the DURABLE name rather than the CLR type: identity is `[Archetype(Name = ...)]` and defaults to the type's simple name, so a stack that
        // set one was told about a type whose name appears nowhere in its own schema.
        if (revision < storedRevision)
        {
            throw DowngradeRefusal(meta.Name, storedRevision, revision);
        }

        var stored = ReadPersistedComponentNames(arch, meta.Name);
        var resolved = new string[stored.Length];
        var renamed = false;
        for (var o = 0; o < stored.Length; o++)
        {
            resolved[o] = ResolvePersistedComponentName(stored[o], renameMap);
            renamed |= !string.Equals(resolved[o], stored[o], StringComparison.Ordinal);
        }

        var duplicate = ArchetypeSetDiff.FindDuplicate(resolved);
        if (duplicate >= 0)
        {
            throw NamesUnreadable(meta.Name, $"holds component '{resolved[duplicate]}' twice");
        }

        var runtime = new string[slotToTable.Length];
        for (var s = 0; s < runtime.Length; s++)
        {
            runtime[s] = DurableComponentName(slotToTable[s].Definition.Name);
        }

        if (SkipArchetypeSlotNameMatchForTest && resolved.Length == runtime.Length)
        {
            resolved = runtime;
        }

        persistedNames = resolved;

        // Every open of an unchanged archetype lands here: settle it without building the diff. Stale stored names (a component renamed since the row was
        // written) rewrite the row in the commit, so the integrity scanner and the next open read current names.
        if (revision == storedRevision && resolved.AsSpan().SequenceEqual(runtime))
        {
            if (renamed && !SkipArchetypeNamesRefreshForTest)
            {
                set = MetadataOnlySetChange(meta, ArchetypeSchemaVerdict.NamesRefreshed, resolved, runtime, storedRevision);
            }

            return renamed ? ArchetypeSchemaVerdict.NamesRefreshed : ArchetypeSchemaVerdict.Identical;
        }

        var diff = ArchetypeSetDiff.Compute(resolved, runtime);
        if (diff.IsIdentical)
        {
            // Same set, same order, higher revision (a lower one was refused above): a metadata-only commit.
            set = MetadataOnlySetChange(meta, ArchetypeSchemaVerdict.RevisionOnly, resolved, runtime, storedRevision);
            return ArchetypeSchemaVerdict.RevisionOnly;
        }

        if (revision == storedRevision && !AncestorRevisionIncreased(meta, renameMap, resolved, runtime))
        {
            throw RevisionNotBumpedRefusal(meta.Name, diff, storedRevision);
        }

        if (diff.HasRemovals)
        {
            throw ComponentRemovedRefusal(meta.Name, diff, storedRevision, revision);
        }

        // A set change: the persisted geometry is rebuilt from the catalog now (R6 before anything is built), and carried to the re-placement.
        var oldLayout = BuildPersistedLayout(resolved, meta.Name, out var oldModes, out var oldVersionedMask, out _);
        set = new ArchetypeSetMigrationPlan(meta.Name, ArchetypeSchemaVerdict.SetChange, diff, storedRevision, revision, oldLayout, oldModes, oldVersionedMask);
        return ArchetypeSchemaVerdict.SetChange;
    }

    /// <summary>The <see cref="ArchetypeSetMigrationPlan"/> of a row change that moves no data: the row's count, revision and names alone.</summary>
    private static ArchetypeSetMigrationPlan MetadataOnlySetChange(ArchetypeMetadata meta, ArchetypeSchemaVerdict verdict, string[] resolved, string[] runtime,
        int storedRevision)
        => new(meta.Name, verdict, ArchetypeSetDiff.Compute(resolved, runtime), storedRevision, meta.Revision, default, null, 0);

    /// <summary>
    /// Whether <paramref name="meta"/>'s set change (<paramref name="stored"/>, rename-resolved, against <paramref name="declared"/>) carries an effective
    /// revision increase through an ancestor (D1): an ancestor whose own component set changes in this open with its revision raised, or a parent that
    /// migrated its set in an EARLIER open — its committed row already names its declared set — while this archetype was not opened, when every difference
    /// of this archetype's set lies in the parent's part.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The ancestor must be the one whose set changed (its stored names differ from its declared ones), not any ancestor: a revision-only bump of a parent
    /// says nothing about a child that reordered its own components, and accepting it let that reorder through with the child's revision unmoved, which is
    /// the case R1 exists for. An ancestor whose names cannot be read, or whose components this engine cannot name, is no witness.
    /// </para>
    /// <para>
    /// The earlier-open case: a parent's set change commits in an open that does not consume the child (a component of the child unregistered), so the
    /// child's row keeps the parent's old part. The parent's row then carries the bump — a committed set change always came with one, R1 refused it
    /// otherwise — but no longer exceeds it, and without this the child was refused forever, with a message pointing at a revision nobody can raise. It
    /// migrates when its own components are in the stored list in their declared order and only the parent's part differs; a change of its own still needs
    /// its own revision.
    /// </para>
    /// </remarks>
    private bool AncestorRevisionIncreased(ArchetypeMetadata meta, Dictionary<string, string> renameMap, string[] stored, string[] declared)
    {
        var parentId = meta.ParentArchetypeId;
        var nearest = true;
        while (parentId != ArchetypeMetadata.NoParent)
        {
            var parent = ArchetypeRegistry.GetMetadata(parentId);
            if (parent == null)
            {
                return false;
            }

            if (TryGetPersistedArchetype(parent, out var parentRow))
            {
                var parentChanged = DeclaredSetDiffersFromStored(parent, parentRow.Arch, renameMap);
                if (parentChanged && parent.Revision > parentRow.Arch.Revision)
                {
                    return true;
                }

                if (nearest && !parentChanged && ChangeConfinedToParentPart(parent, stored, declared))
                {
                    return true;
                }
            }

            nearest = false;
            parentId = parent.ParentArchetypeId;
        }
        return false;
    }

    /// <summary>
    /// Whether every difference between a child's <paramref name="stored"/> and <paramref name="declared"/> component lists lies in its parent's part: the
    /// child's own components (declared after the parent's) appear in the stored list, all of them, in their declared order, and the rest of the stored
    /// list is not the parent's declared list.
    /// </summary>
    private bool ChangeConfinedToParentPart(ArchetypeMetadata parent, string[] stored, string[] declared)
    {
        var parentDeclared = DeclaredComponentNames(parent);
        if (stored == null || declared == null || parentDeclared == null || declared.Length < parentDeclared.Length
            || !declared.AsSpan(0, parentDeclared.Length).SequenceEqual(parentDeclared))
        {
            return false;
        }

        var own = declared.AsSpan(parentDeclared.Length);
        var ownCount = 0;
        var rest = new List<string>(stored.Length);
        foreach (var name in stored)
        {
            if (own.IndexOf(name) < 0)
            {
                rest.Add(name);
                continue;
            }

            if (ownCount >= own.Length || !string.Equals(own[ownCount], name, StringComparison.Ordinal))
            {
                return false;
            }

            ownCount++;
        }

        return ownCount == own.Length && !rest.ToArray().AsSpan().SequenceEqual(parentDeclared);
    }

    /// <summary>
    /// Whether <paramref name="meta"/>'s declared component names, in slot order, differ from those its persisted row stores (rename-resolved). False when
    /// either side cannot be read: a slot this engine cannot name, or a stored list that is unreadable (the open that consumes that archetype refuses it, R5).
    /// </summary>
    private bool DeclaredSetDiffersFromStored(ArchetypeMetadata meta, in ArchetypeR1 row, Dictionary<string, string> renameMap)
    {
        var declared = DeclaredComponentNames(meta);
        if (declared == null)
        {
            return false;
        }

        string[] stored;
        try
        {
            stored = ReadPersistedComponentNames(row, meta.Name);
        }
        catch (ArchetypeSchemaException)
        {
            return false;
        }

        if (stored.Length != declared.Length)
        {
            return true;
        }

        for (var o = 0; o < stored.Length; o++)
        {
            if (!string.Equals(ResolvePersistedComponentName(stored[o], renameMap), declared[o], StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The durable names of <paramref name="meta"/>'s declared components, in slot order, through this engine's registered tables (the schema-name fallback
    /// included) or else the component attribute; null when a slot has no name this engine can give.
    /// </summary>
    private string[] DeclaredComponentNames(ArchetypeMetadata meta)
    {
        if (meta._slotToComponentType == null)
        {
            return null;
        }

        var names = new string[meta.ComponentCount];
        for (var s = 0; s < names.Length; s++)
        {
            var type = meta._slotToComponentType[s];
            var table = type == null ? null : GetComponentTable(type) ?? FindComponentTableBySchemaName(type);
            var name = table?.Definition.Name ?? type?.GetCustomAttribute<ComponentAttribute>()?.Name;
            if (name == null)
            {
                return null;
            }

            names[s] = DurableComponentName(name);
        }

        return names;
    }

    /// <summary>R3 (design 07 §8): the runtime revision is below the stored one.</summary>
    private static ArchetypeSchemaException DowngradeRefusal(string archetypeName, int storedRevision, int revision)
        => new(archetypeName, ArchetypeSchemaErrorKind.Downgrade,
            $"Archetype '{archetypeName}' is stored at revision {storedRevision} and this build declares revision {revision}: the database was written by a "
            + "newer build. Open it with that build. Nothing of this archetype was modified.");

    /// <summary>R1 (design 07 §8): the set or its order changed with no effective revision increase.</summary>
    private static ArchetypeSchemaException RevisionNotBumpedRefusal(string archetypeName, ArchetypeSetDiff diff, int storedRevision)
        => new(archetypeName, ArchetypeSchemaErrorKind.RevisionNotBumped,
            $"Archetype '{archetypeName}' changed its component set ({diff.Describe()}) but is still at revision {storedRevision}. A component-set "
            + $"change is a schema change: increase [Archetype(Revision)] (or the revision of the ancestor whose set changed) above {storedRevision} "
            + "and open again. Nothing of this archetype was modified.");

    /// <summary>R4 (design 07 §8): a stored component is no longer declared.</summary>
    private static ArchetypeSchemaException ComponentRemovedRefusal(string archetypeName, ArchetypeSetDiff diff, int storedRevision, int revision)
    {
        var removed = new List<string>();
        for (var o = 0; o < diff.OldToNew.Length; o++)
        {
            if (diff.OldToNew[o] == ArchetypeSetDiff.NoSlot)
            {
                removed.Add($"'{diff.PersistedNames[o]}'");
            }
        }

        return new ArchetypeSchemaException(archetypeName, ArchetypeSchemaErrorKind.ComponentRemoved,
            $"Archetype '{archetypeName}' revision {revision} no longer declares {string.Join(", ", removed)}, which revision {storedRevision} stored. "
            + "Removing a component deletes its data and is not supported yet (#1561). Declare the component again, or recreate the database. Nothing "
            + "of this archetype was modified.");
    }

    /// <summary>
    /// D10 (SCHEMA-13, R10): a component whose layout migrates in this open must have every persisted archetype holding it consumed by this open.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A component's layout migrates once, catalog-wide, but only the archetypes this open consumes have their clusters re-laid. A persisted archetype it
    /// skips — a component of it unregistered, or its class absent from the process — keeps its cluster at the old size while the commit re-lays the
    /// component's catalog row; the next open that consumes it sees no migration pending, loads the cluster at the new stride and reads zeros or garbage
    /// with no error (measured: <c>ArchetypeSchemaValidationTests.FieldMigrationWithAnUnopenedHolder_IsRefused</c>).
    /// </para>
    /// <para>
    /// Runs before any archetype is built, so a refusal leaves the pre-migration image: the component rows are only staged until the open commits
    /// (SCHEMA-09). Free when no component migrates.
    /// </para>
    /// </remarks>
    private void GuardUnopenedHoldersOfMigratedComponents(Dictionary<ushort, ComponentTable[]> resolved, Dictionary<string, string> renameMap)
    {
        if (_migratedComponents == null || _migratedComponents.Count == 0 || _persistedArchetypes.Count == 0 || SkipUnopenedHolderGuardForTest)
        {
            return;
        }

        var migrated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in _migratedComponents.Keys)
        {
            migrated.Add(DurableComponentName(name));
        }

        // The rows this open consumes, and for the others the archetype of this context that would have opened them, for the message.
        var consumed = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, ArchetypeMetadata> skippedByRow = null;
        foreach (var meta in OwnArchetypes())
        {
            if (!TryGetPersistedArchetype(meta, out var row))
            {
                continue;
            }

            var rowName = row.Arch.Name.AsString;
            if (resolved.ContainsKey(meta.ArchetypeId))
            {
                consumed.Add(rowName);
            }
            else if (_skippedArchetypes != null && _skippedArchetypes.TryGetValue(meta.ArchetypeId, out var skip))
            {
                // Several classes can name one row (D3). A superseded one says less than the reason its winner was skipped, so it never hides that reason.
                skippedByRow ??= new Dictionary<string, ArchetypeMetadata>(StringComparer.Ordinal);
                if (!skippedByRow.TryGetValue(rowName, out var known)
                    || (_skippedArchetypes[known.ArchetypeId].Reason == ArchetypeSkipReason.Superseded && skip.Reason != ArchetypeSkipReason.Superseded))
                {
                    skippedByRow[rowName] = meta;
                }
            }
        }

        foreach (var (rowName, row) in _persistedArchetypes)
        {
            if (consumed.Contains(rowName))
            {
                continue;
            }

            var names = ReadPersistedComponentNames(row.Arch, rowName);
            for (var o = 0; o < names.Length; o++)
            {
                var component = ResolvePersistedComponentName(names[o], renameMap);
                if (!migrated.Contains(component))
                {
                    continue;
                }

                var why = skippedByRow != null && skippedByRow.TryGetValue(rowName, out var holder)
                    ? SkippedArchetypeReason(holder.ArchetypeId)
                    : "no archetype class of this load context declares it";
                throw new ArchetypeSchemaException(rowName, ArchetypeSchemaErrorKind.UnopenedHolder,
                    $"Component '{component}' changes layout in this open, but archetype '{rowName}' stores it and is not opened by this process ({why}). "
                    + $"Its cluster would be left in the old layout under the new catalog. Register every component of '{rowName}' (or declare its archetype "
                    + "class) and open again. Nothing was modified.");
            }
        }
    }

    private void PersistNewArchetypes()
    {
        var archetypesTable = GetComponentTable<ArchetypeR1>();
        if (archetypesTable == null)
        {
            return;
        }

        var cs = MMF.CreateChangeSet();
        var anyNew = false;

        foreach (var meta in OwnArchetypes())
        {
            var engineState = _archetypeStates[meta.ArchetypeId];
            if (engineState?.SlotToComponentTable == null)
            {
                continue;
            }

            // Already persisted under the current durable name — nothing to do.
            if (_persistedArchetypes.ContainsKey(meta.Name))
            {
                continue;
            }

            // Renamed archetype (#514 D4): the runtime declares [Archetype(PreviousName=...)] and the persisted row is still keyed by that former name. Carry
            // the durable name forward on disk and re-key the in-memory cache, so the rename becomes permanent — after this one reopen the PreviousName hint
            // can be dropped in a later release. The routing id (the durable EntityId anchor) was already restored by TryGetPersistedArchetype in the routing
            // pass; only the match key changes here, so existing EntityIds keep resolving. Update mirrors PersistArchetypeState's ComponentNames-preserving
            // row rewrite.
            if (meta.PreviousName != null && _persistedArchetypes.TryGetValue(meta.PreviousName, out var renamed))
            {
                var renamedArch = renamed.Arch;
                var previousRevision = renamedArch.Revision;
                renamedArch.Name = meta.Name;
                SystemCrud.Update(archetypesTable, renamed.ChunkId, ref renamedArch, EpochManager, cs);
                _persistedArchetypes.Remove(meta.PreviousName);
                _persistedArchetypes[meta.Name] = (renamed.ChunkId, renamedArch);

                // Journal the rename before the evidence disappears (#615) — symmetric with the component hatch. Like that one, this block runs exactly once
                // per rename: the next reopen finds the row under meta.Name and returns above. Shares this method's change set, so the re-keyed archetype row
                // and the journal entry that explains it become durable together.
                RecordSchemaRename(meta.PreviousName, meta.Name, SchemaObjectKind.Archetype, previousRevision, meta.Revision, cs);

                anyNew = true;
                continue;
            }

            // Build and persist the ArchetypeR1 entity
            var arch = BuildArchetypeR1(meta);
            arch.AssemblyId = GetOrCreateAssemblyId(meta.ArchetypeType.Assembly, cs);
            arch.RoutingId = RoutingIdOf(meta); // per-DB routing id assigned in InitializeArchetypes

            // Populate ComponentNames collection via VSBS
            var names = GetArchetypeComponentNames(meta);
            using (EpochGuard.Enter(EpochManager))
            {
                var vsbs = GetComponentCollectionVSBS<String64>();
                using var cca = new ComponentCollectionAccessor<String64>(cs, vsbs, ref arch.ComponentNames);
                foreach (var name in names)
                {
                    cca.Add(name);
                }
            }

            var chunkId = SystemCrud.Create(archetypesTable, ref arch, EpochManager, cs);
            _persistedArchetypes[meta.Name] = (chunkId, arch);
            anyNew = true;
        }

        if (anyNew)
        {
            cs.SaveChanges();
        }
    }

    /// <summary>Build an ArchetypeR1 header from runtime metadata. ComponentNames must be populated separately via VSBS.</summary>
    internal static ArchetypeR1 BuildArchetypeR1(ArchetypeMetadata meta) => new()
    {
        Name = meta.Name, // durable schema name (#514 D4): [Archetype(Name=...)] override, or the CLR type's simple name by default
        ArchetypeId = meta.ArchetypeId,
        ParentArchetypeId = meta.ParentArchetypeId,
        ComponentCount = meta.ComponentCount,
        Revision = meta.Revision,
        EntityMapSPI = 0,
        NextEntityKey = 0,
    };

    /// <summary>Get the component schema names for an archetype's slots (for validation/persistence).</summary>
    internal static String64[] GetArchetypeComponentNames(ArchetypeMetadata meta)
    {
        var names = new String64[meta.ComponentCount];
        for (var slot = 0; slot < meta.ComponentCount; slot++)
        {
            var compType = meta._slotToComponentType[slot];
            var compAttr = compType.GetCustomAttribute<ComponentAttribute>();
            names[slot] = compAttr != null ? compAttr.Name : compType.Name;
        }
        return names;
    }

    /// <summary>
    /// Returns an <see cref="IndexRef"/> for the primary key index of component <typeparamref name="T"/>.
    /// Resolve once (cold path), reuse many times at zero cost (hot path).
    /// </summary>
    public IndexRef GetPKIndexRef<T>() where T : unmanaged
    {
        var ct = GetComponentTable<T>() ?? throw new InvalidOperationException($"Component '{typeof(T).Name}' is not registered.");
        return new IndexRef(-1, ct, ct.IndexLayoutVersion);
    }

    /// <summary>
    /// Returns an <see cref="IndexRef"/> for a secondary indexed field of component <typeparamref name="T"/>.
    /// Resolve once (cold path), reuse many times at zero cost (hot path).
    /// </summary>
    public IndexRef GetIndexRef<T, TKey>(Expression<Func<T, TKey>> keySelector) where T : unmanaged
    {
        var ct = GetComponentTable<T>() ?? throw new InvalidOperationException($"Component '{typeof(T).Name}' is not registered.");
        var fieldName = ExpressionParser.ExtractFieldName(keySelector);
        if (!ct.Definition.FieldsByName.TryGetValue(fieldName, out var field))
        {
            throw new InvalidOperationException($"Field '{fieldName}' not found on '{ct.Definition.Name}'.");
        }

        if (!field.HasIndex)
        {
            throw new InvalidOperationException($"Field '{fieldName}' is not indexed.");
        }

        var fieldIndex = QueryResolverHelper.FindFieldIndex(ct.Definition, field);
        return new IndexRef(fieldIndex, ct, ct.IndexLayoutVersion);
    }

    #region Instrumentation Methods

    internal void RecordCommitDuration(long durationUs)
    {
        _commitLastUs = durationUs;

        if (durationUs > _commitMaxUs)
        {
            _commitMaxUs = durationUs;
        }

        Interlocked.Add(ref _commitSumUs, durationUs);
        Interlocked.Increment(ref _commitCount);
        Interlocked.Increment(ref _transactionsCommitted);
    }

    internal void RecordRollback() => Interlocked.Increment(ref _transactionsRolledBack);

    internal void RecordConflict() => Interlocked.Increment(ref _transactionConflicts);

    // Open-time latency breakdown (#diagnose-open). Information level so it surfaces on a normal open without a Debug
    // build — these run on every reopen and are the prime suspects for a slow large-DB open.
    [LoggerMessage(LogLevel.Information,
        "Open: InitializeArchetypes {totalMs:F0} ms — versionedHeadRebuild {versionedHeadMs:F0} ms, clusterAabbRebuild {clusterAabbMs:F0} ms, cellStateRebuild {cellStateMs:F0} ms, entityMapRebuild {entityMapMs:F0} ms")]
    internal partial void LogInitArchetypesTiming(double totalMs, double versionedHeadMs, double clusterAabbMs, double cellStateMs, double entityMapMs);

    [LoggerMessage(LogLevel.Information, "Open: WAL recovery {walMs:F0} ms over {walBytes} WAL bytes")]
    internal partial void LogWalRecoveryTiming(double walMs, long walBytes);

    // Review M9. Warning, not Error: the open succeeds and the data is intact — what was lost is a page reclaim, so the file keeps a block of pages that no
    // segment will ever claim. Visible so a database that accumulates them across migrations can be recognised as such rather than as mysterious growth.
    [LoggerMessage(LogLevel.Warning,
        "Open: could not reclaim a segment replaced by a schema migration (root page {rootPageIndex}, stride {stride}); its pages stay allocated and will "
        + "report as PopcountOrphan — {exceptionType}: {message}")]
    private partial void LogAbandonedSegmentReleaseFailed(int rootPageIndex, int stride, string exceptionType, string message);

    // LOG-03 / REC-01. Warning, not Information: the scan ending early is indistinguishable from a clean end in every other
    // counter, and the difference is whether the log was cut short by corruption. Everything after the boundary was discarded.
    [LoggerMessage(LogLevel.Warning,
        "Open: WAL recovery STOPPED at a corruption boundary after {segmentsScanned} segment(s) — records beyond it were NOT applied (frontier LSN {maxLsn}) [{kind}; first segment set aside: {firstDroppedSegment}]")]
    internal partial void LogWalRecoveryStoppedAtCorruption(int segmentsScanned, long maxLsn, WalRecoveryBreak kind, long firstDroppedSegment);

    // LOG-08 on the crash path (#712). Information, not Debug: this is the moment the reopened writer's LSN sequence is rebased onto the recovered window,
    // and a crash-recovery investigation that cannot see the floor it continued from cannot tell a lost commit from one that was never appended.
    [LoggerMessage(LogLevel.Information,
        "Open: WAL LSN allocator continued above the recovered frontier {frontier} — the next appended record gets LSN {frontier}+1 (LOG-08)")]
    internal partial void LogWalFrontierSeededAfterRecovery(long frontier);

    // #710. Warning, not Information: the index this open produced does not describe the data, and every query planned against it will under-report until
    // the affected entities are rewritten. The archetype is named because the operator's next question is always "which one", and the count because one
    // dropped entry is a schema question while thousands mean a whole tick of SingleVersion values was lost to a crash.
    [LoggerMessage(LogLevel.Warning,
        "Open: archetype {archetype} — {conflicts} index entr(ies) dropped rebuilding a UNIQUE index: the recovered data holds duplicate keys, which a "
        + "hard crash under TickFence produces when it loses the SingleVersion values the keys came from. The entities are intact and reachable by scan; "
        + "the unique index is incomplete until they are rewritten (#710)")]
    internal partial void LogUniqueIndexRebuildConflicts(string archetype, int conflicts);

    /// <summary>
    /// Reports index entries a rebuild had to drop because the recovered data violates a UNIQUE constraint (#710), and counts them for tests.
    /// </summary>
    /// <remarks>
    /// Kept as one call rather than inlined at each rebuild site so that "the rebuild dropped something" cannot be discarded silently by the next site
    /// somebody adds — the ignorable <c>int</c> return of <see cref="SortedIndexRebuild.Run"/> makes that easy to do by accident.
    /// </remarks>
    private void NoteUniqueIndexRebuildConflicts(ArchetypeMetadata meta, int conflicts)
    {
        if (conflicts <= 0)
        {
            return;
        }

        LastOpenUniqueIndexRebuildConflicts += conflicts;
        LogUniqueIndexRebuildConflicts(meta?.ArchetypeType?.Name ?? meta?.ArchetypeId.ToString() ?? "<unknown>", conflicts);
    }

    /// <summary>
    /// Index entries dropped during this open's rebuilds because the recovered data could not satisfy a UNIQUE constraint (#710). Zero on a healthy open.
    /// </summary>
    internal int LastOpenUniqueIndexRebuildConflicts { get; private set; }

    /// <summary>Accumulate one archetype's un-rebuilt HEAD pairs and log them, so the silent case in #688 leaves a trace (see the field's remarks).</summary>
    private void NoteVersionedHeadRebuildSkips(ArchetypeMetadata meta, in VersionedHeadRebuildSkips skips)
    {
        // Accumulate unconditionally — AbsentByDesign is excluded from Total, and gating the accumulation on Total would make it permanently unobservable.
        LastOpenVersionedHeadRebuildSkips.Add(in skips);

        if (skips.Total <= 0)
        {
            return;
        }

        LogVersionedHeadRebuildSkips(meta?.ArchetypeType?.Name ?? meta?.ArchetypeId.ToString() ?? "<unknown>",
            skips.Total, skips.EntityNotInMap, skips.ChainRootLost, skips.ChainWalkFailed, skips.RootlessUnclassifiable);
    }

    [LoggerMessage(LogLevel.Warning,
        "Open: archetype {archetype} — {total} Versioned HEAD slot(s) left un-rebuilt (entityNotInMap {entityNotInMap}, chainRootLost {chainRootLost}, "
        + "chainWalkFailed {chainWalkFailed}, rootlessUnclassifiable {rootlessUnclassifiable}). Those slots serve whatever they already held, which on a fresh "
        + "reopen is zero. Components never supplied at spawn are absent by design and are NOT counted here; rootlessUnclassifiable is the same shape on a pass "
        + "where the enabled bit could not be trusted to tell the two apart.")]
    private partial void LogVersionedHeadRebuildSkips(string archetype, int total, int entityNotInMap, int chainRootLost, int chainWalkFailed,
        int rootlessUnclassifiable);

    [LoggerMessage(LogLevel.Information,
        "Open: total {totalMs:F0} ms — engineConstruct {engineConstructMs:F0} ms (incl. WAL recovery + system-schema load), schemaDllLoad {schemaDllMs:F0} ms, initializeArchetypes {initArchetypesMs:F0} ms")]
    internal partial void LogOpenTiming(double totalMs, double engineConstructMs, double schemaDllMs, double initArchetypesMs);

    [LoggerMessage(LogLevel.Information,
        "Open: Versioned-HEAD reopen {decision} — cleanShutdownFlag {cleanFlag}, checkpointLSN {checkpointLsn} ({detail})")]
    private partial void LogVersionedHeadReopenDecisionCore(string decision, bool cleanFlag, long checkpointLsn, string detail);

    private void LogVersionedHeadReopenDecision(bool trusted, bool cleanFlag, long checkpointLsn)
        => LogVersionedHeadReopenDecisionCore(
            trusted ? "TRUSTED (rebuild skipped)" : "REBUILD",
            cleanFlag,
            checkpointLsn,
            trusted ? "persisted cluster-slot HEADs are current" : "no clean-shutdown flag or migration this session");

    [LoggerMessage(LogLevel.Information, "Close: clean-shutdown HEAD marker written at checkpointLSN {checkpointLsn}")]
    internal partial void LogCleanShutdownMarked(long checkpointLsn);

    [LoggerMessage(LogLevel.Information,
        "WAL watermarks @{phase}: currentLSN {currentLsn}, durableLSN {durableLsn}, checkpointLSN {checkpointLsn}, sealedSegments {sealedSegments}, totalWalBytes {totalWalBytes}")]
    internal partial void LogWalWatermarks(string phase, long currentLsn, long durableLsn, long checkpointLsn, int sealedSegments, long totalWalBytes);

    [LoggerMessage(LogLevel.Debug, "UoW #{uowId} ({mode}) flush: waiting for WAL durable LSN {targetLsn}")]
    internal partial void LogUowFlushStart(ushort uowId, DurabilityMode mode, long targetLsn);

    [LoggerMessage(LogLevel.Debug, "UoW #{uowId} flush complete")]
    internal partial void LogUowFlushComplete(ushort uowId);

    [LoggerMessage(LogLevel.Debug, "Tx #{tsn} commit start: {count} component types")]
    internal partial void LogCommitStart(long tsn, int count);

    [LoggerMessage(LogLevel.Debug, "Tx #{tsn} commit: {phase}")]
    internal partial void LogCommitPhase(long tsn, string phase);

    [LoggerMessage(LogLevel.Debug, "Tx #{tsn} dispose: {phase}")]
    internal partial void LogTxDispose(long tsn, string phase);

    [LoggerMessage(LogLevel.Debug, "UoW: {phase}")]
    internal partial void LogUowLifecycle(string phase);

    [LoggerMessage(LogLevel.Debug, "UoW: UowId allocated: {uowId}")]
    internal partial void LogUowIdAllocated(ushort uowId);

    [LoggerMessage(LogLevel.Debug, "Tx.Init #{tsn}: {phase}")]
    internal partial void LogTxInitPhase(long tsn, string phase);

    [LoggerMessage(LogLevel.Debug, "CreateQuickTransaction: Tx #{tsn} created")]
    internal partial void LogQuickTxCreated(long tsn);

    [LoggerMessage(LogLevel.Information,
        "Tx #{tsn} escalated to Commit discipline by component '{componentName}' (DefaultDiscipline=Commit) — all writes in this " +
        "transaction are now commit-durable (CM-02)")]
    internal partial void LogDisciplineEscalated(long tsn, string componentName);

    [LoggerMessage(LogLevel.Debug, "Tx #{tsn} commit: CreateComponent<{componentName}> pk={pk}: {step}")]
    internal partial void LogCommitCreateComponent(long tsn, string componentName, long pk, string step);

    [LoggerMessage(LogLevel.Debug, "Tx #{tsn} commit: CommitComponent {componentName} ({entryCount} entries)")]
    internal partial void LogCommitComponentEntries(long tsn, string componentName, int entryCount);

    [LoggerMessage(LogLevel.Debug, "Tx #{tsn} commit: CommitComponent {componentName} done")]
    internal partial void LogCommitComponentDone(long tsn, string componentName);

    [LoggerMessage(LogLevel.Debug, "Cascade delete: following FK on child archetype {childArchetype} slot {slotIndex} from parent {parentId}")]
    internal partial void LogCascadeStep(string childArchetype, int slotIndex, EntityId parentId);

    [LoggerMessage(LogLevel.Information, "Cascade delete complete: root {rootId}, total destroyed {totalDestroyed}")]
    internal partial void LogCascadeSummary(EntityId rootId, int totalDestroyed);

    #endregion

    #region IMetricSource Implementation

    /// <inheritdoc />
    public void ReadMetrics(IMetricWriter writer)
    {
        // Capacity: active transactions
        long activeCount = TransactionChain.ActiveCount;
        long maxCount = _options?.Resources?.MaxActiveTransactions ?? 1000;
        writer.WriteCapacity(activeCount, maxCount);

        // Throughput: transaction lifecycle
        writer.WriteThroughput("Created", _transactionsCreated);
        writer.WriteThroughput("Committed", _transactionsCommitted);
        writer.WriteThroughput("RolledBack", _transactionsRolledBack);
        writer.WriteThroughput("Conflicts", _transactionConflicts);

        // Duration: commit timing
        var avgUs = _commitCount > 0 ? _commitSumUs / _commitCount : 0;
        writer.WriteDuration("Commit", _commitLastUs, avgUs, _commitMaxUs);

        // Deferred cleanup throughput
        writer.WriteThroughput("Cleanup.Enqueued", DeferredCleanupManager.EnqueuedTotal);
        writer.WriteThroughput("Cleanup.Processed", DeferredCleanupManager.ProcessedTotal);
    }

    /// <inheritdoc />
    public void ResetPeaks()
    {
        _commitMaxUs = 0;
        _commitSumUs = 0;
        _commitCount = 0;
    }

    #endregion

    #region IDebugPropertiesProvider Implementation

    /// <inheritdoc />
    public IReadOnlyDictionary<string, object> GetDebugProperties() =>
        new Dictionary<string, object>
        {
            ["TransactionChain.ActiveCount"] = TransactionChain.ActiveCount,
            ["TransactionChain.MinTSN"] = TransactionChain.MinTSN,
            ["TransactionChain.CurrentTSN"] = TransactionChain.NextFreeId,
            ["ComponentTables.Count"] = _componentTableByType?.Count ?? 0,
            ["Schema.ComponentCount"] = DBD.ComponentCount,
            ["Schema.Components"] = string.Join(", ", DBD.ComponentNames),
            ["Transactions.Created"] = _transactionsCreated,
            ["Transactions.Committed"] = _transactionsCommitted,
            ["Transactions.RolledBack"] = _transactionsRolledBack,
            ["Transactions.Conflicts"] = _transactionConflicts,
            ["Commit.LastUs"] = _commitLastUs,
            ["Commit.MaxUs"] = _commitMaxUs,
            ["Commit.Count"] = _commitCount,
            ["DeferredCleanup.QueueSize"] = DeferredCleanupManager.QueueSize,
            ["DeferredCleanup.EnqueuedTotal"] = DeferredCleanupManager.EnqueuedTotal,
            ["DeferredCleanup.ProcessedTotal"] = DeferredCleanupManager.ProcessedTotal,
        };

    #endregion
}
