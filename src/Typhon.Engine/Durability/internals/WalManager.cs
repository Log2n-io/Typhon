using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using System;

namespace Typhon.Engine.Internals;

/// <summary>
/// Top-level orchestrator for the Write-Ahead Log subsystem. Owns the <see cref="WalCommitBuffer"/>, <see cref="WalWriter"/>, and
/// <see cref="WalSegmentManager"/> as a single cohesive unit.
/// </summary>
/// <remarks>
/// <para>
/// Lifecycle: <see cref="Initialize"/> creates the WAL directory and opens the first segment, then <see cref="Start"/> launches the writer thread.
/// <see cref="Dispose"/> stops the writer and releases all resources.
/// </para>
/// <para>
/// The manager delegates producer-facing APIs (<see cref="DurableLsn"/>, <see cref="WaitForDurable"/>) to the underlying <see cref="WalWriter"/>.
/// The <see cref="CommitBuffer"/> is exposed for transaction threads to claim and publish WAL records.
/// </para>
/// </remarks>
[PublicAPI]
internal sealed class WalManager : ResourceNode
{
    private readonly WalWriterOptions _options;
    private readonly IMemoryAllocator _allocator;
    private readonly IWalFileIO _fileIO;

    private WalWriter _writer;

    private bool _initialized;
    private bool _disposed;

    /// <summary>
    /// Creates a new WAL manager. Call <see cref="Initialize"/> then <see cref="Start"/> to activate.
    /// </summary>
    /// <param name="options">Writer and segment configuration.</param>
    /// <param name="allocator">Memory allocator for buffer and staging allocations.</param>
    /// <param name="fileIO">Platform I/O abstraction.</param>
    /// <param name="parent">Parent resource node (typically <c>registry.Durability</c>).</param>
    /// <param name="commitBufferCapacity">Capacity of each commit buffer half in bytes. Default: 2 MB.</param>
    public WalManager(WalWriterOptions options, IMemoryAllocator allocator, IWalFileIO fileIO, IResource parent, int commitBufferCapacity = 2 * 1024 * 1024)
        : base("WalManager", ResourceType.WAL, ValidatedParent(parent, () =>
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(allocator);
            ArgumentNullException.ThrowIfNull(fileIO);
        }))
    {
        _options = options;
        _allocator = allocator;
        _fileIO = fileIO;

        CommitBuffer = new WalCommitBuffer(allocator, this, commitBufferCapacity);
    }

    // ═══════════════════════════════════════════════════════════════
    // Public properties
    // ═══════════════════════════════════════════════════════════════

    /// <summary>The commit buffer for producer threads to claim and publish WAL records.</summary>
    public WalCommitBuffer CommitBuffer { get; private set; }

    /// <summary>The file I/O backend the segments live on; an online backup reads its tail through it.</summary>
    internal IWalFileIO FileIO => _fileIO;

    /// <summary>The segment manager for WAL file lifecycle operations. Used by <see cref="CheckpointManager"/> for segment reclamation.</summary>
    internal WalSegmentManager SegmentManager { get; private set; }

    /// <summary>The highest LSN durably written to stable media.</summary>
    public long DurableLsn => _writer?.DurableLsn ?? 0;

    /// <summary>Highest LSN claimed so far (mirrors <see cref="DurabilityLog.LastAppendedLsn"/>). Used by the checkpoint
    /// barrier (CK-02) to flush the WAL through everything appended before capturing dirty pages.</summary>
    public long LastAppendedLsn => (CommitBuffer?.NextLsn ?? 1) - 1;

    /// <summary>
    /// #937 — highest LSN a WAL frame was actually PUBLISHED with, and the only sound target for a durability wait that means
    /// "everything the WAL holds as of now". <see cref="LastAppendedLsn"/> is the ALLOCATION frontier and names LSNs no frame owns
    /// whenever a claim is abandoned or its producer times out over the buffer boundary; on an idle engine a wait for one of those
    /// can only end at its deadline. Ordering: <c>CheckpointLSN ≤ DurableLsn ≤ LastPublishedLsn ≤ LastAppendedLsn</c> (WP-01).
    /// </summary>
    public long LastPublishedLsn => FlushTargetProbe?.Invoke() ?? CommitBuffer?.LastPublishedLsn ?? 0;

    /// <summary>
    /// Test seam (WP-16): substitutes the flush target every waiter reads, so the rule's mutant can drive the pre-#937 behaviour —
    /// a wait on the allocation frontier — and show that the verifier rejects it. Null in production.
    /// </summary>
    /// <remarks>
    /// One null check per UoW flush and per checkpoint wait; neither is the per-commit publish path, and it is the same seam shape
    /// <c>DurabilityLog.AfterFloorProbe</c> already uses on the per-append path for CK-13. A rule whose mutant needs a seam is
    /// better served by the seam than by an unfalsifiable verifier: #937's own byte-frontier prototype shipped an ordering bug that
    /// nothing but a rule mutant caught.
    /// </remarks>
    internal Func<long> FlushTargetProbe { get; set; }

    /// <summary>Whether the WAL writer thread is running.</summary>
    public bool IsRunning => _writer?.IsRunning ?? false;

    /// <summary>Whether a fatal I/O error has occurred.</summary>
    public bool HasFatalError => _writer?.HasFatalError ?? false;

    /// <summary>Optional logger, propagated to the WAL writer thread for diagnostics.</summary>
    internal ILogger Logger
    {
        set => _writer?.Logger = value;
    }

    // ═══════════════════════════════════════════════════════════════
    // Lifecycle
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Initializes the WAL subsystem: creates directories, opens the first segment, and prepares the writer. Must be called before <see cref="Start"/>.
    /// </summary>
    /// <param name="lastSegmentId">Last known segment ID for continuity (0 for fresh start).</param>
    /// <param name="firstLSN">First LSN for the initial segment.</param>
    /// <param name="checkpointLsn">Checkpoint frontier passed to the segment manager's reopen reconcile — segments with
    /// records below it are reclaimed, segments with records ≥ it are retained for recovery. See WR-01.</param>
    /// <param name="reclaimFloorAtOpen">The WAL archive's floor at open: 0 when archiving is configured (nothing is reclaimed before the archive
    /// spoke, BKP-10), <see cref="long.MaxValue"/> when off.</param>
    /// <param name="firstDroppedSegmentId">The first segment recovery left out, set aside by the reconcile (WR-01); 0 for none.</param>
    public void Initialize(long lastSegmentId = 0, long firstLSN = 1, long checkpointLsn = 0, long reclaimFloorAtOpen = long.MaxValue, long firstDroppedSegmentId = 0)
    {
        if (_initialized)
        {
            ThrowHelper.ThrowInvalidOp("WalManager is already initialized.");
        }

        SegmentManager = new WalSegmentManager(_fileIO, _options.WalDirectory, _options.SegmentSize, _options.PreAllocateSegments, _options.UseFUA,
            _options.InitialSegmentSize);
        SegmentManager.Initialize(lastSegmentId, firstLSN, checkpointLsn, reclaimFloorAtOpen, firstDroppedSegmentId);
        // Continue the LSN sequence from the active segment's first-record LSN. The commit buffer's counter is constructed at 1; on a reopen (firstLSN > 1) it must be
        // advanced to match, or record LSNs restart at 1 below the segment header AND below a prior session's CheckpointLSN — the latter makes recovery drop the whole
        // post-reopen window (LOG-08). Monotonic + pre-Start, so a fresh writer (firstLSN == 1) is a no-op.
        CommitBuffer.SeedNextLsn(firstLSN);
        _writer = new WalWriter(CommitBuffer, SegmentManager, _fileIO, _options, _allocator, this);
        _initialized = true;
    }

    /// <summary>
    /// Starts the WAL writer thread. <see cref="Initialize"/> must be called first.
    /// </summary>
    public void Start()
    {
        if (!_initialized)
        {
            ThrowHelper.ThrowInvalidOp("WalManager must be initialized before starting.");
        }

        _writer.Start();
    }

    /// <summary>
    /// Blocks the caller until the specified LSN has been durably written.
    /// Delegates to <see cref="WalWriter.WaitForDurable"/>.
    /// </summary>
    public void WaitForDurable(long lsn, ref WaitContext ctx) => _writer.WaitForDurable(lsn, ref ctx);

    /// <summary>
    /// Requests an explicit flush of buffered WAL data.
    /// Used by <see cref="DurabilityMode.Deferred"/> callers.
    /// </summary>
    public void RequestFlush() => _writer?.RequestFlush();

    /// <summary>Asks the writer to seal the active segment (W2, <see cref="WalWriter.RequestSegmentSwitch"/>). Returns the ticket, 0 with no writer.</summary>
    internal long RequestSegmentSwitch() => _writer?.RequestSegmentSwitch() ?? 0;

    /// <summary>The highest segment-switch ticket the writer has served.</summary>
    internal long SwitchesServed => _writer?.SwitchesServed ?? 0;

    /// <summary>Seeds the durable watermark to a frontier already durable on disk (crash-recovery seal — see <see cref="WalWriter.SeedDurableLsn"/>).</summary>
    public void SeedDurableLsn(long lsn) => _writer?.SeedDurableLsn(lsn);

    /// <summary>
    /// Raises the LSN floor to a frontier that only became known AFTER <see cref="Initialize"/> ran — the window a crash recovery replays (#712). LOG-08
    /// requires the allocator to continue strictly above the durability frontier, but on the crash path the only frontier available in the constructor is
    /// the persisted CheckpointLSN, which is 0 precisely when the previous session crashed without checkpointing. The authoritative frontier is the one WAL
    /// v2 recovery replays, and that runs later, inside <c>InitializeArchetypes</c>.
    /// <para>
    /// Legal only before the engine has accepted a single write. <see cref="Initialize"/>'s seed is pre-<see cref="Start"/> and therefore single-threaded;
    /// this one runs with the writer thread alive, so it asserts the equivalent quiescence — nothing claimed means no producer exists and
    /// <c>PerformSwap</c> (the writer's only writer of the LSN base) cannot have run. Rebasing after records were claimed would strand them below the new
    /// floor, still colliding, which is a worse outcome than refusing to open.
    /// </para>
    /// Seeds the durable watermark to the same frontier, exactly as the reopen path does — those LSNs were durable in the prior session.
    /// </summary>
    /// <param name="frontier">The highest LSN the just-completed recovery replayed (or the persisted checkpoint frontier, whichever is higher).</param>
    public void SeedRecoveryFrontier(long frontier)
    {
        if (frontier <= 0)
        {
            return;
        }

        if (!CommitBuffer.NothingClaimedYet)
        {
            ThrowHelper.ThrowInvalidOp(
                $"WAL recovery frontier {frontier} arrived after this session had already claimed an LSN. Those records were allocated below the frontier and "
                + "would be discarded by the next recovery as already-consolidated (LOG-08). The frontier must be seeded before the first append.");
        }

        CommitBuffer.SeedNextLsn(frontier + 1);
        _writer?.SeedDurableLsn(frontier);
    }

    // ═══════════════════════════════════════════════════════════════
    // Dispose
    // ═══════════════════════════════════════════════════════════════

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            _writer?.Dispose();
            _writer = null;

            SegmentManager?.Dispose();
            SegmentManager = null;

            CommitBuffer?.Dispose();
            CommitBuffer = null;
        }

        base.Dispose(disposing);
        _disposed = true;
    }
}
