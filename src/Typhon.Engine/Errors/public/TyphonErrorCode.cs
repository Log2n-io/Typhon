namespace Typhon.Engine;

/// <summary>
/// Numeric error codes organized by subsystem range.
/// Only implemented codes are defined; reserved ranges are filled as later tiers are built out.
/// Codes within a range are assigned sequentially as needed; gaps are intentional
/// to allow insertion without renumbering.
/// </summary>
public enum TyphonErrorCode
{
    // 0 — Unspecified / generic

    /// <summary>No specific error code — a generic or unclassified engine failure.</summary>
    Unspecified                     = 0,

    // 1xxx — Transaction

    /// <summary>A transaction exceeded its overall deadline (see <see cref="TransactionTimeoutException"/>).</summary>
    TransactionTimeout              = 1002,

    /// <summary>
    /// A read was attempted at a snapshot whose revisions have already been reclaimed (see <see cref="SnapshotExpiredException"/>).
    /// </summary>
    SnapshotExpired                 = 1003,

    // 2xxx — Storage

    /// <summary>Structural data corruption or an integrity violation (see <see cref="CorruptionException"/>).</summary>
    DataCorruption                  = 2003,

    /// <summary>
    /// A storage capacity limit was exceeded: a commit that needs more of the page cache than it has (see <see cref="TransactionExceedsPageCacheException"/>).
    /// </summary>
    StorageCapacityExceeded         = 2004,

    /// <summary>A page failed CRC32C verification — torn or corrupted (see <see cref="PageCorruptionException"/>).</summary>
    PageChecksumMismatch            = 2005,

    /// <summary>Page cache allocation timed out waiting for dirty pages to flush (see <see cref="PageCacheBackpressureTimeoutException"/>).</summary>
    PageCacheBackpressureTimeout    = 2006,

    /// <summary>The database bundle is already locked by another process (see <see cref="DatabaseLockedException"/>).</summary>
    DatabaseLocked                  = 2007,

    /// <summary>
    /// The path does not hold a database that can be opened or created (raised as a <see cref="StorageException"/>): a file occupies the bundle path, which
    /// must be a directory; WAL segments or a restore marker remain without a data file; its creation was interrupted; or <see cref="DatabaseOpenMode.CreateNew"/> found other leftovers.
    /// </summary>
    InvalidDatabaseBundle           = 2008,

    /// <summary>
    /// The page cache could not be allocated at startup: <c>DatabaseCacheSize</c> is more than the host grants (raised as a
    /// <see cref="StorageException"/>).
    /// </summary>
    PageCacheAllocationFailed       = 2009,

    /// <summary><see cref="DatabaseOpenMode.OpenExisting"/> found no database at the path (raised as a <see cref="StorageException"/>).</summary>
    DatabaseNotFound                = 2010,

    /// <summary><see cref="DatabaseOpenMode.CreateNew"/> found a database already at the path (raised as a <see cref="StorageException"/>).</summary>
    DatabaseAlreadyExists           = 2011,

    /// <summary>
    /// The database is not the one <see cref="PagedMMFOptions.ExpectedDatabaseId"/> names, or records no identity (raised as a <see cref="StorageException"/>).
    /// </summary>
    DatabaseIdentityMismatch        = 2012,

    // 3xxx — Component

    /// <summary>
    /// A component's runtime schema is incompatible with the persisted schema, or the persisted revision is newer than the runtime
    /// (see <see cref="SchemaValidationException"/> and <see cref="SchemaDowngradeException"/>).
    /// </summary>
    SchemaValidation                = 3001,

    /// <summary>A user-supplied migration function failed for one or more entities (see <see cref="SchemaMigrationException"/>).</summary>
    SchemaMigration                 = 3002,

    /// <summary>
    /// An exact-schema open (<see cref="SchemaMatch.Exact"/>: a drill, a restore's settle) found the registered schema or its assemblies different
    /// from the database's (see <see cref="SchemaMismatchException"/>).
    /// </summary>
    SchemaMismatch                  = 3003,

    // 4xxx — Index

    /// <summary>An insert or update would create a duplicate key in a unique index (see <see cref="UniqueConstraintViolationException"/>).</summary>
    UniqueConstraintViolation       = 4001,

    /// <summary>A commit points a cascade foreign key at a destroyed or dying parent (see <see cref="ForeignKeyViolationException"/>).</summary>
    ForeignKeyViolation             = 4002,
    // 5xxx — Query (reserved)

    // 6xxx — Resource

    /// <summary>
    /// A resource limit was exhausted — registry slots, active transactions, or segment capacity (see <see cref="ResourceExhaustedException"/>).
    /// </summary>
    ResourceExhausted               = 6001,

    /// <summary>A shared or exclusive lock acquisition exceeded its deadline (see <see cref="LockTimeoutException"/>).</summary>
    LockTimeout                     = 6003,

    // 7xxx — Durability

    /// <summary>A WAL commit-buffer claim timed out waiting for buffer space (see <see cref="WalBackPressureTimeoutException"/>).</summary>
    WalBackPressureTimeout          = 7001,

    /// <summary>A single WAL claim exceeds the entire commit-buffer capacity (see <see cref="WalClaimTooLargeException"/>).</summary>
    WalClaimTooLarge                = 7002,

    /// <summary>A fatal WAL write I/O failure — the engine can no longer accept durable commits (see <see cref="WalWriteException"/>).</summary>
    WalWriteFailure                 = 7003,

    /// <summary>A WAL segment file operation (create, rotate, or header validation) failed (see <see cref="WalSegmentException"/>).</summary>
    WalSegmentError                 = 7004,

    /// <summary>A bulk-load session is already open — only one is allowed per engine (see <see cref="BulkSessionAlreadyActiveException"/>).</summary>
    BulkSessionAlreadyActive        = 7005,

    /// <summary>
    /// An operation was attempted on a bulk-load session that was already completed or disposed (see <see cref="BulkSessionClosedException"/>).
    /// </summary>
    BulkSessionClosed               = 7006,

    /// <summary>
    /// The synchronous checkpoint at bulk-load completion did not finish within its timeout (see <see cref="BulkLoadCheckpointTimeoutException"/>).
    /// </summary>
    BulkLoadCheckpointTimeout       = 7007,

    /// <summary>
    /// A published transaction's durability wait did not confirm its records reached stable storage (see <see cref="CommitDurabilityUncertainException"/>).
    /// </summary>
    CommitDurabilityUncertain       = 7008,

    /// <summary>
    /// A transaction's records were appended but its publish did not complete; the engine stopped committing
    /// (see <see cref="CommitPublishIncompleteException"/>).
    /// </summary>
    CommitPublishIncomplete         = 7009,

    /// <summary>
    /// A commit was refused because the engine stopped committing after an incomplete publish (see <see cref="DatabaseEngine.CommitPipelineFailure"/>).
    /// </summary>
    CommitPipelineStopped           = 7010,

    /// <summary>
    /// A crash open failed: its checkpointer hit a fatal failure before the recovery was sealed, so the recovered state could not be consolidated. The
    /// data file holds what the crash left and what the recovery wrote, every write covered by the log; the next open recovers again (CK-08).
    /// </summary>
    RecoveryCheckpointFailed        = 7011,

    /// <summary>
    /// A crash open's WAL window holds records of an archetype the opening process does not register. The open fails before applying any record;
    /// registering the archetype and opening again recovers them.
    /// </summary>
    RecoveryArchetypeNotRegistered  = 7012,

    /// <summary>
    /// A crash open's WAL window holds records of an archetype the opening engine registers but left unopened under
    /// <see cref="ArchetypeSetMigrationPolicy.Refuse"/>: its stored component set or revision differs from the build's (#1394). The open fails before
    /// applying any record; opening under <see cref="ArchetypeSetMigrationPolicy.Apply"/> migrates the archetype and recovers them. Not a missing schema.
    /// </summary>
    RecoveryArchetypeSetChangeRefused = 7013,

    /// <summary>
    /// An open's index rebuild read back a temp-file block that failed its checks (see <see cref="IndexRebuildTempCorruptException"/>): the disk or the
    /// OS returned bytes other than those written. The open fails; the next open rebuilds the indexes from the cluster data again.
    /// </summary>
    IndexRebuildTempCorrupt         = 7014,

    // 71xx — Backup (7101-7106: the store and restore, #1413; 7107-7108: online capture, #1412; 7109: lifecycle, #1415; 7110: ops, #1416;
    // 7111-7112: WAL archiving, #1418)

    /// <summary>Another writer holds the backup store's lock (see <see cref="BackupStoreLockedException"/>). Transient.</summary>
    BackupStoreLocked               = 7101,

    /// <summary>The backup store belongs to another database (see <see cref="BackupStoreMismatchException"/>).</summary>
    BackupStoreMismatch             = 7102,

    /// <summary>A backup pack failed one of its checks: a CRC, a bound, a frame (see <see cref="BackupPackCorruptException"/>).</summary>
    BackupPackCorrupt               = 7103,

    /// <summary>A backup point's chain misses a pack, or its links disagree (see <see cref="BackupChainBrokenException"/>).</summary>
    BackupChainBroken               = 7104,

    /// <summary>A backup store or pack was written by a newer format this build cannot read (see <see cref="BackupFormatUnsupportedException"/>).</summary>
    BackupFormatUnsupported         = 7105,

    /// <summary>A restore refused to write its target (see <see cref="RestoreRefusedException"/>).</summary>
    RestoreRefused                  = 7106,

    /// <summary>
    /// An online backup capture was abandoned: it could not keep up with the engine's writes, the store failed, or the engine was stopping. Nothing was
    /// published, and the next backup still covers every page this one would have.
    /// </summary>
    BackupAborted                   = 7107,

    /// <summary>A backup was requested while another one was running on the same engine.</summary>
    BackupInProgress                = 7108,

    /// <summary>
    /// An operation was approved on a plan that no longer holds: what it would do now differs from what was reviewed (see
    /// <see cref="BackupPlanChangedException"/>). Nothing was written.
    /// </summary>
    BackupPlanChanged               = 7109,

    /// <summary>
    /// The engine's backups are not configured the way the call needs: no <see cref="BackupOptions"/> for a point into the configured store, a store other
    /// than the configured one, or a <c>backup.request</c> to an engine that is not running, has backup off, or refuses requests.
    /// </summary>
    BackupNotConfigured             = 7110,

    /// <summary>
    /// A restore to an LSN or a time cannot reach its target: no base point, a gap in the archived WAL, a target past or before the archive (see
    /// <see cref="RestoreTargetUnreachableException"/>). Nothing was written.
    /// </summary>
    RestoreTargetUnreachable        = 7111,

    /// <summary>The WAL archive of a timeline holds another history than this database's (see <see cref="BackupArchiveDivergedException"/>).</summary>
    BackupArchiveDiverged           = 7112,

    // 8xxx — Runtime / Scheduler

    /// <summary>A system accessed a component or event queue it did not declare in its access set (rule DV-01, see <see cref="InvalidAccessException"/>).</summary>
    InvalidSystemAccess             = 8001,

    /// <summary>The runtime's in-tick queue is full (see <see cref="TickQueueFullException"/>).</summary>
    TickQueueFull                   = 8002,
}
