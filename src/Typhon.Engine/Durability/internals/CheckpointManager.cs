using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using Typhon.Profiler;

namespace Typhon.Engine.Internals;

/// <summary>
/// Background thread that periodically writes dirty data pages to disk and advances <see cref="CheckpointLsn"/>, enabling WAL segment reclamation and
/// bounding crash-recovery replay time.
/// </summary>
/// <remarks>
/// <para>
/// The checkpoint pipeline per cycle:
/// <list type="number">
///   <item>Durability barrier: flush the WAL through <c>LastAppendedLsn</c>, then capture <c>barrierLsn = DurableLsn</c> (CK-01/CK-02)</item>
///   <item>Collect dirty memory page indices from the page cache</item>
///   <item>Write the owed pages to the data file, in batches (CK-15); DirtyCounter is never touched (PS-05)</item>
///   <item>Flush the WAL through the post-capture <c>LastAppendedLsn</c> (CK-02), then fsync the data file</item>
///   <item>Publish each written page's captured generation (<c>MarkCaptured</c>) after the fsync; a page re-dirtied since its capture stays owed (CP-04)</item>
///   <item>Transition UoW entries from WalDurable → Committed</item>
///   <item>Advance CheckpointLSN in the file header + fsync</item>
///   <item>Recycle WAL segments below CheckpointLSN</item>
/// </list>
/// </para>
/// <para>
/// Key invariant: <c>CheckpointLSN ≤ DurableLSN ≤ CurrentLSN</c>
/// </para>
/// <para>
/// Thread model follows <see cref="WalWriter"/>: dedicated <see cref="Thread"/>, <c>IsBackground=true</c>, <c>ThreadPriority.Normal</c>, named "Typhon-Checkpoint".
/// </para>
/// </remarks>
[PublicAPI]
internal sealed partial class CheckpointManager : ResourceNode, IMetricSource
{
    // ═══════════════════════════════════════════════════════════════
    // Dependencies
    // ═══════════════════════════════════════════════════════════════

    private readonly ManagedPagedMMF _mmf;
    private readonly UowRegistry _uowRegistry;
    private readonly WalManager _walManager;
    private readonly ResourceOptions _resourceOptions;
    private readonly EpochManager _epochManager;
    private readonly StagingBufferPool _stagingPool;
    private readonly Func<long> _lastTickFenceLsnProvider;

    // ═══════════════════════════════════════════════════════════════
    // Thread lifecycle
    // ═══════════════════════════════════════════════════════════════

    private Thread _thread;
    private volatile bool _shutdown;
    private readonly Lock _lifecycleLock = new();
    private readonly Lock _cycleLock = new();
    private readonly ManualResetEventSlim _wakeEvent = new(false);

    // ═══════════════════════════════════════════════════════════════
    // State
    // ═══════════════════════════════════════════════════════════════

    private long _checkpointLsn;

    // W1 (BKP-04): while an online backup copies its WAL tail, step 8 never reclaims a segment whose last LSN is at or above this floor. MaxValue
    // when no backup holds it.
    private long _reclaimFloor = long.MaxValue;

    // W1′ (BKP-10): the WAL archive's floor. Step 8 never reclaims a segment whose last LSN is at or above it, unless the bytes it alone holds exceed
    // _archiveBacklogLimit: then it is CASed to ArchiveFloorReleased and the cycle reclaims as if archiving were off. MaxValue = archiving off;
    // 0 = engaged, nothing archived yet (hold everything until the archiver speaks). Only the archiver raises it, and re-engages it after a release.
    private long _archiveFloor = long.MaxValue;
    private long _archiveBacklogLimit;
    private long _archiveReleases;
    private volatile Exception _fatalError;
    private volatile DurabilityHealth _health = DurabilityHealth.Ok;
    // 1 while a force request waits for the loop. Read-and-cleared in one exchange, so a request landing between the loop's wake and its read
    // survives to the next pass instead of being overwritten.
    private int _forceRequested;
    private volatile bool _crashStop;
    // Set when CheckpointLoop exits, however it exits: no cycle runs after it, so a forced waiter must stop waiting for one.
    private volatile bool _loopExited;
    private long _consecutiveGatedCycles;

    // Forced-wait accounting (CK-12). Cycles are numbered in the order they start. A waiter holds the number of the first cycle to start after its
    // request, and is released once that cycle or a later one has finished having written every page it collected. The two watermarks are
    // written under _cycleFinished, which waiters sleep on.
    private long _cyclesStarted;
    private long _lastFinishedCycle;
    private long _lastCoveredCycle;
    private readonly object _cycleFinished = new();

    /// <summary>Engine logger (wired by <see cref="DatabaseEngine"/>). Defaults to a no-op so direct unit construction
    /// (e.g. CheckpointManagerTests) never NREs in the <c>[LoggerMessage]</c> paths.</summary>
    private ILogger _logger = NullLogger.Instance;

    /// <summary>Test seam (A1.12): when set, invoked once at the start of every cycle so a fixture can inject a
    /// transient/fatal fault to exercise CK-06 classification. Null in production — a single null-check on the
    /// background checkpoint thread, off every hot path.</summary>
    internal Action CycleFaultInjector { get; set; }

    /// <summary>Test seam (CK-12): invoked by <see cref="ForceCheckpointAndWait"/> each time it posts a request (once per retry), before it waits,
    /// so a fixture can let the forced cycle finish first — the ordering the old force-then-wait pairing lost its own cycle to. Must tolerate being
    /// called more than once per call. Null in production.</summary>
    internal Action AfterForceRequested { get; set; }

    /// <summary>Test seam (#1412): invoked on the checkpoint thread once a batch's pages are written and before its flush2 and fsync, the window in
    /// which the data file holds pages whose records may not be durable yet (C1). Null in production: one null check per batch.</summary>
    internal Action BeforeSettleProbe { get; set; }

    /// <summary>Test seam: called right after a cycle's barrier, so a commit can be staged in the window the barrier does not cover.</summary>
    internal Action AfterBarrierProbe { get; set; }

    /// <summary>
    /// Test seam: every cycle behaves as one the coverage gate held back (CK-03) — it writes its pages, but CheckpointLSN does not advance, the flip persists
    /// nothing, no quarantined free is released and no WAL segment is recycled. False in production.
    /// </summary>
    internal bool GateCheckpointForTest { get; set; }

    /// <summary>
    /// Wired by <see cref="DatabaseEngine"/> to <c>PersistArchetypeState</c>. Invoked at the START of every checkpoint cycle (before the durability
    /// barrier) so the per-archetype segment pointers (EntityMap / cluster-segment SPIs in the <c>ArchetypeR1</c> table, plus NextEntityKey + EntityMap
    /// meta) are updated and ride THIS cycle's barrier + dirty-page flush. Without this a checkpoint consolidates a cluster/EntityMap's DATA pages into
    /// the data file but leaves the durable ArchetypeR1 still pointing at 0/stale — so a hard crash after the checkpoint reopens an orphaned
    /// (unreachable) base and loses the entities (#395). Null until the engine wires it (early/test cycles no-op).
    /// </summary>
    internal Action PersistDurableMetadataHook { get; set; }

    /// <summary>The commit waiting for the next cycle that advances CheckpointLSN (<see cref="StageMetaCommit"/>); null when none.</summary>
    private StagedMetaCommit _stagedMetaCommit;

    /// <summary>
    /// Stages <paramref name="commit"/> for the next cycle that advances CheckpointLSN: its mutation is written in that cycle's watermark flip, so the two
    /// become durable together or not at all (SCHEMA-09). One commit at a time.
    /// </summary>
    internal void StageMetaCommit(StagedMetaCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        if (Interlocked.CompareExchange(ref _stagedMetaCommit, commit, null) != null)
        {
            throw new InvalidOperationException("A meta commit is already staged for the next checkpoint cycle.");
        }
    }

    /// <summary>
    /// Withdraws <paramref name="commit"/>: no cycle will flip it from here on. False when a flip already made it durable — the caller must then treat it as
    /// committed.
    /// </summary>
    internal bool UnstageMetaCommit(StagedMetaCommit commit)
    {
        var cancelled = commit.Cancel();
        Interlocked.CompareExchange(ref _stagedMetaCommit, null, commit);
        return cancelled;
    }

    /// <summary>
    /// Wired by <see cref="DatabaseEngine"/> to <see cref="TransactionChain.LowestInFlightLsn"/>: the first LSN of any commit still between its WAL
    /// append and the end of its publish, <see cref="long.MaxValue"/> for none. The cycle keeps CheckpointLSN below it (CK-13): those
    /// records' page effects are not in memory yet, so no page the cycle writes can hold them. Null in fixtures with no transactions.
    /// </summary>
    internal Func<long> InFlightCommitFloor { get; set; }

    /// <summary>Max passes per cycle to retry pages skipped because a writer was active, before the coverage gate blocks the LSN advance (CK-03). Skip windows
    /// are accessor-scoped (~µs), so the second pass almost always clears them.</summary>
    private const int MaxCoveragePasses = 3;

    /// <summary>
    /// Consecutive cycles one page may be skipped before <see cref="Health"/> turns <see cref="DurabilityHealth.Stalled"/> and a warning names it. A live
    /// writer holds a page for microseconds and <see cref="MaxCoveragePasses"/> passes almost always get past it; one page refused on four cycles in a
    /// row — twelve passes, two minutes at the default interval — is held by a registration nobody will release, or by a writer that never lets go.
    /// </summary>
    internal const int StalledAfterCycles = 4;

    // ═══════════════════════════════════════════════════════════════
    // Metrics
    // ═══════════════════════════════════════════════════════════════

    private long _totalCheckpoints;
    private long _totalPressureCheckpoints;
    private long _totalWritesAheadOfTheHook;
    private long _totalPagesWritten;
    private long _totalSegmentsRecycled;
    private long _totalUowTransitioned;
    private long _lastDurationUs;
    private long _maxDurationUs;

    // ═══════════════════════════════════════════════════════════════
    // Constructor
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Creates a new Checkpoint Manager. Call <see cref="Start"/> to begin the background thread.
    /// </summary>
    /// <param name="mmf">The managed paged memory-mapped file (data file storage).</param>
    /// <param name="uowRegistry">Unit of Work registry for state transitions.</param>
    /// <param name="walManager">WAL manager for reading DurableLsn and segment reclamation.</param>
    /// <param name="resourceOptions">Configuration (CheckpointIntervalMs, CheckpointBarrierTimeoutMs).</param>
    /// <param name="epochManager">Epoch manager for page access.</param>
    /// <param name="stagingPool">Pre-allocated staging buffer pool for snapshot-based checkpoint writes.</param>
    /// <param name="parent">Parent resource node.</param>
    /// <param name="initialCheckpointLsn">Initial checkpoint LSN from file header (0 for fresh database).</param>
    /// <param name="lastTickFenceLsnProvider">
    /// Optional callback returning the LSN of the most recently emitted TickFence chunk. The checkpoint reads it while draining so TickFence-discipline
    /// writes are accounted for; <see langword="null"/> when TickFence tracking is not wired, in which case the LSN is treated as 0.
    /// </param>
    internal CheckpointManager(ManagedPagedMMF mmf, UowRegistry uowRegistry, WalManager walManager, ResourceOptions resourceOptions, EpochManager epochManager,
        StagingBufferPool stagingPool, IResource parent, long initialCheckpointLsn = 0, Func<long> lastTickFenceLsnProvider = null) :
        base("CheckpointManager", ResourceType.WAL, ValidatedParent(parent, () =>
        {
            ArgumentNullException.ThrowIfNull(mmf);
            ArgumentNullException.ThrowIfNull(uowRegistry);
            ArgumentNullException.ThrowIfNull(walManager);
            ArgumentNullException.ThrowIfNull(resourceOptions);
            ArgumentNullException.ThrowIfNull(epochManager);
            ArgumentNullException.ThrowIfNull(stagingPool);
        }))
    {
        _mmf = mmf;
        _uowRegistry = uowRegistry;
        _walManager = walManager;
        _resourceOptions = resourceOptions;
        _epochManager = epochManager;
        _stagingPool = stagingPool;
        _lastTickFenceLsnProvider = lastTickFenceLsnProvider;
        _checkpointLsn = initialCheckpointLsn;
        _mmf.DirectSaveBarrier = FlushWalForDirectSave;
    }

    // ═══════════════════════════════════════════════════════════════
    // Public properties
    // ═══════════════════════════════════════════════════════════════

    /// <summary>The highest LSN that has been fully checkpointed (data pages on stable media).</summary>
    public long CheckpointLsn => Interlocked.Read(ref _checkpointLsn);

    /// <summary>
    /// Holds WAL reclaim below <paramref name="floorLsn"/>: until <see cref="ClearReclaimFloor"/>, no checkpoint deletes a segment whose last LSN is
    /// at or above it (BKP-04). Set by an online backup under its freeze, so a cycle whose meta write follows the freeze reads it at step 8.
    /// </summary>
    internal void SetReclaimFloor(long floorLsn) => Volatile.Write(ref _reclaimFloor, floorLsn);

    /// <summary>Releases the floor set by <see cref="SetReclaimFloor"/>.</summary>
    internal void ClearReclaimFloor() => Volatile.Write(ref _reclaimFloor, long.MaxValue);

    /// <summary>The reclaim floor, <see cref="long.MaxValue"/> when none is held.</summary>
    internal long ReclaimFloor => Volatile.Read(ref _reclaimFloor);

    /// <summary>The value of a WAL archive floor the backlog policy released: above every trim, so it holds nothing.</summary>
    internal const long ArchiveFloorReleased = long.MaxValue - 1;

    /// <summary>
    /// Engages the WAL archive's floor at 0 (BKP-10): from the first cycle on, no segment is reclaimed before the archiver raises the floor past it,
    /// unless the bytes held for it exceed <paramref name="backlogLimitBytes"/>. Called by the engine before <see cref="Start"/>, so no cycle ever runs
    /// without it — the recovery seal's included.
    /// </summary>
    internal void EngageArchiveFloor(long backlogLimitBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(backlogLimitBytes);
        if (_thread != null)
        {
            throw new InvalidOperationException("The WAL archive floor is engaged before the checkpoint starts: a cycle before it could reclaim un-archived WAL.");
        }

        _archiveBacklogLimit = backlogLimitBytes;
        Volatile.Write(ref _archiveFloor, 0);
    }

    /// <summary>
    /// The archiver, once a segment's archived copy is durable: no segment with a last LSN below <paramref name="floor"/> is held for the archive any more.
    /// Also re-engages a floor the backlog released. Only ever raised (the archive's end only grows); a cycle that read a lower value deletes less.
    /// </summary>
    internal void RaiseArchiveFloor(long floor) => Volatile.Write(ref _archiveFloor, floor);

    /// <summary>The WAL archive's floor: <see cref="long.MaxValue"/> when archiving is off, <see cref="ArchiveFloorReleased"/> when released.</summary>
    internal long ArchiveFloor => Volatile.Read(ref _archiveFloor);

    /// <summary>How many times the backlog policy released the archive floor: the archiver reports each as a gap and asks for a point.</summary>
    internal long ArchiveReleases => Interlocked.Read(ref _archiveReleases);

    /// <summary>Test seam: invoked at step 8 between the read of the archive floor and the release's CAS, only when the floor holds something. Null in
    /// production.</summary>
    internal Action ArchiveFloorProbe { get; set; }

    /// <summary>Whether the checkpoint thread is currently running.</summary>
    public bool IsRunning => _thread != null && _thread.IsAlive;

    /// <summary>Whether a fatal I/O error has occurred during checkpointing.</summary>
    public bool HasFatalError => _fatalError != null;

    /// <summary>The failure that latched <see cref="HasFatalError"/>, or null.</summary>
    internal Exception FatalError => _fatalError;

    /// <summary>Current durability health (CK-06). <see cref="DurabilityHealth.Degraded"/> means the last cycle hit a
    /// transient stall and will retry next tick; <see cref="DurabilityHealth.Stalled"/> that a page has been refused for
    /// <see cref="StalledAfterCycles"/> cycles in a row and CheckpointLSN does not advance (CP-13);
    /// <see cref="DurabilityHealth.Fatal"/> means periodic checkpointing has halted (the shutdown path still attempts one
    /// last-chance flush).</summary>
    public DurabilityHealth Health => _health;

    /// <summary>Sets the engine logger used by the CK-06 <c>[LoggerMessage]</c> paths. Null resets to a no-op logger.</summary>
    internal ILogger Logger { set => _logger = value ?? NullLogger.Instance; }

    /// <summary>Total number of checkpoint cycles completed.</summary>
    public long TotalCheckpoints => Interlocked.Read(ref _totalCheckpoints);

    /// <summary>
    /// Of those, how many ran because the page cache reached its writeback-debt threshold rather than because the timer
    /// elapsed or someone forced one (#830).
    /// </summary>
    /// <remarks>
    /// The number to watch when tuning: zero over a long run means the timer alone is keeping up, and a value climbing
    /// alongside back-pressure waits means the threshold is set too high to prevent the stall it exists to prevent.
    /// </remarks>
    public long TotalPressureCheckpoints => Interlocked.Read(ref _totalPressureCheckpoints);

    /// <summary>
    /// Cycles that wrote the owed pages before running <see cref="PersistDurableMetadataHook"/>, because the cache owed enough writeback that the hook
    /// might find no free slot (CK-14, #1184). Expected to climb under a write storm, alongside <see cref="TotalPressureCheckpoints"/>.
    /// </summary>
    public long TotalWritesAheadOfTheHook => Interlocked.Read(ref _totalWritesAheadOfTheHook);

    /// <summary>Total number of dirty pages written across all checkpoints.</summary>
    public long TotalPagesWritten => Interlocked.Read(ref _totalPagesWritten);

    /// <summary>Total number of WAL segments reclaimed across all checkpoints.</summary>
    public long TotalSegmentsRecycled => Interlocked.Read(ref _totalSegmentsRecycled);

    /// <summary>
    /// Number of consecutive cycles whose coverage gate blocked the CheckpointLSN advance because a collected dirty page could not be captured (active writer).
    /// Reset to 0 by any fully-covered cycle. A sustained nonzero value flags a pinned writer starving checkpoint progress (CK-03 telemetry).
    /// </summary>
    public long ConsecutiveGatedCycles => Interlocked.Read(ref _consecutiveGatedCycles);

    // ─── #817 skip diagnostics ───────────────────────────────────────────────────────────────────────────────────
    // Written on the checkpoint thread only; read by a diagnostic consumer. Volatile on publish so a reader on
    // another thread cannot observe a count that outruns the array contents.

    private int[] _prevSkipped = [];
    private int[] _lastSkipped = [];
    private int _lastSkippedCount;

    /// <summary>Pages the coverage gate skipped on the most recent cycle (#817).</summary>
    public ReadOnlySpan<int> LastSkippedPages => _lastSkipped.AsSpan(0, Volatile.Read(ref _lastSkippedCount));

    /// <summary>How many of the last cycle's skipped pages were ALSO skipped on the cycle before it (#817).</summary>
    public int RepeatSkippedPages { get; private set; }

    /// <summary>Largest number of consecutive cycles any single page has been skipped (#817).</summary>
    public int MaxConsecutiveSkipsForOnePage { get; private set; }

    private readonly Dictionary<int, int> _skipStreak = [];

    /// <summary>The longest run of consecutive cycles a page skipped on the last cycle has been skipped for; 0 after a covered cycle.</summary>
    private int _currentMaxSkipStreak;

    /// <summary>Skip causes, from the page cache (#817). A = live chunk writer, B = writer held &gt; 100 ms, C = stale odd counter.</summary>
    public (long Acw, long WriterHeld, long StaleCounter) SkipCauses =>
        (_mmf.CheckpointSkipAcw, _mmf.CheckpointSkipWriterHeld, _mmf.CheckpointSkipStaleCounter);

    /// <summary>Live ActiveChunkWriters for a page (#817). Non-zero while quiescent proves a leaked registration.</summary>
    public int ActiveChunkWritersOf(int memPageIndex) => _mmf.ActiveChunkWritersOf(memPageIndex);

    /// <summary>Pages still dirty, and the cache size. Read quiescent after a checkpoint, a high count is a leak.</summary>
    public (int Dirty, int Total, int FirstDirtyPage) CountDirtyPages() => _mmf.CountDirtyPages();

    private void CaptureSkipDiagnostics(int[] pending, int stillSkipped)
    {
        if (stillSkipped <= 0)
        {
            Volatile.Write(ref _lastSkippedCount, 0);
            RepeatSkippedPages = 0;
            _skipStreak.Clear();
            _currentMaxSkipStreak = 0;
            _prevSkipped = [];
            return;
        }

        var skipped = new int[stillSkipped];
        Array.Copy(pending, pending.Length - stillSkipped, skipped, 0, stillSkipped);
        Array.Sort(skipped);

        var repeat = 0;
        var currentMax = 0;
        foreach (var p in skipped)
        {
            if (Array.BinarySearch(_prevSkipped, p) >= 0)
            {
                repeat++;
            }
            var streak = _skipStreak.TryGetValue(p, out var s) ? s + 1 : 1;
            _skipStreak[p] = streak;
            currentMax = Math.Max(currentMax, streak);
            if (streak > MaxConsecutiveSkipsForOnePage)
            {
                MaxConsecutiveSkipsForOnePage = streak;
            }
        }

        // Drop pages that were NOT skipped this cycle, so a streak means CONSECUTIVE cycles rather than a lifetime
        // tally — a page skipped once every other cycle is a completely different diagnosis from a pinned one.
        if (_skipStreak.Count > skipped.Length)
        {
            foreach (var key in _skipStreak.Keys.Where(k => Array.BinarySearch(skipped, k) < 0).ToArray())
            {
                _skipStreak.Remove(key);
            }
        }

        RepeatSkippedPages = repeat;
        _currentMaxSkipStreak = currentMax;
        _prevSkipped = skipped;
        _lastSkipped = skipped;
        Volatile.Write(ref _lastSkippedCount, stillSkipped);
    }

    // ═══════════════════════════════════════════════════════════════
    // Public API
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Starts the checkpoint background thread. Idempotent — does nothing if already running.
    /// </summary>
    public void Start()
    {
        if (_thread != null && _thread.IsAlive)
        {
            return;
        }

        lock (_lifecycleLock)
        {
            if (_thread != null && _thread.IsAlive)
            {
                return;
            }

            _shutdown = false;
            _loopExited = false;
            _thread = new Thread(CheckpointLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.Normal,
                Name = "Typhon-Checkpoint"
            };
            _thread.Start();
        }
    }

    /// <summary>
    /// Requests an immediate checkpoint cycle and returns without waiting. Wakes the background thread if sleeping; a request that lands while a
    /// cycle is running is kept, and runs the next one.
    /// </summary>
    public void ForceCheckpoint() => RequestCycle();

    /// <summary>
    /// Requests a checkpoint cycle and blocks until one that started after this call has finished having written every page it collected, or
    /// <paramref name="timeout"/> elapses (CK-12).
    /// </summary>
    /// <remarks>
    /// <para>
    /// On <see langword="true"/>, every page the caller dirtied before the call is on the data file and fsynced, and <see cref="CheckpointLsn"/> has
    /// reached every LSN that was durable at the call, except the records of another thread's commit still between its append and its publish,
    /// which CK-13 keeps it below. This is the synchronous barrier behind <see cref="BulkLoadSession.CompleteBulkLoad"/> and the recovery seal.
    /// </para>
    /// <para>
    /// A cycle already running when the call arrives does not release the wait, since it may have collected before the caller's pages were dirty;
    /// nor does one the coverage gate stopped (CK-03), since the page it skipped reached no disk. After either, or after a cycle that failed, the
    /// wait gives a later cycle one retry pause to cover the request, then forces another, until its timeout. The cycle it forced cannot be
    /// missed: the wait keys on the number of the first cycle to start after the request, not on a counter read after the force, which an idle
    /// engine had already moved past by the time the caller got to it.
    /// </para>
    /// </remarks>
    /// <param name="timeout">Maximum wall-clock time to wait. <see cref="Timeout.InfiniteTimeSpan"/> waits indefinitely.</param>
    /// <param name="minCheckpointLsn">Also wait until <see cref="CheckpointLsn"/> has reached this LSN: a covering cycle that CK-13 held below it
    /// counts as not covering the request. 0 for no such requirement.</param>
    /// <param name="ct">Stops the wait early (the request stands: the cycle still runs). An online backup's capture passes its own, so a closing
    /// engine is not held behind it.</param>
    /// <returns><see langword="true"/> once a covering cycle has finished; <see langword="false"/> on timeout or cancellation, and at once when
    /// checkpointing has halted (a fatal error, a simulated hard crash, or the loop stopping).</returns>
    public bool ForceCheckpointAndWait(TimeSpan timeout, long minCheckpointLsn = 0, CancellationToken ct = default)
    {
        var ctx = WaitContext.FromTimeout(timeout, ct);
        using var wake = ct.CanBeCanceled ? ct.Register(PulseCycleFinished) : default;
        while (true)
        {
            var ticket = RequestCycle();
            AfterForceRequested?.Invoke();

            lock (_cycleFinished)
            {
                // Wait for the forced cycle, or a later one, to finish. If it did not cover the request (the gate stopped it, it failed, or CK-13
                // held CheckpointLSN below minCheckpointLsn), keep waiting one retry pause for a later cycle that does before forcing another: a page
                // the gate keeps skipping must not drive back-to-back cycles, each a WAL flush, until the timeout. CK-11 keeps the same floor between
                // pressure cycles for that reason.
                var retryAt = long.MaxValue;
                while (!Covers(ticket, minCheckpointLsn))
                {
                    if (CheckpointingHalted || ctx.ShouldStop)
                    {
                        return false;
                    }

                    if (retryAt == long.MaxValue && _lastFinishedCycle >= ticket)
                    {
                        retryAt = Stopwatch.GetTimestamp() + DirtyPagePollIntervalMs * Stopwatch.Frequency / 1000;
                    }
                    else if (Stopwatch.GetTimestamp() >= retryAt)
                    {
                        break;
                    }

                    Monitor.Wait(_cycleFinished, SleepMs(ctx, retryAt));
                }

                if (Covers(ticket, minCheckpointLsn))
                {
                    return true;
                }
            }
        }
    }

    /// <summary>Wakes the forced waiters to re-check their condition: a cancellation (<see cref="ForceCheckpointAndWait"/>).</summary>
    private void PulseCycleFinished()
    {
        lock (_cycleFinished)
        {
            Monitor.PulseAll(_cycleFinished);
        }
    }

    /// <summary>
    /// Whether cycle <paramref name="ticket"/> or a later one has written every page it collected, with <see cref="CheckpointLsn"/> at
    /// <paramref name="minCheckpointLsn"/> or past it. The caller holds <see cref="_cycleFinished"/>, which <see cref="PublishCycleEnd"/> takes after the
    /// cycle has written both.
    /// </summary>
    private bool Covers(long ticket, long minCheckpointLsn) => _lastCoveredCycle >= ticket && Interlocked.Read(ref _checkpointLsn) >= minCheckpointLsn;

    /// <summary>
    /// The number of the first cycle to start after this call, without requesting one: <see cref="HasCovered"/> answers once that cycle or a later one has
    /// written every page it collected (CK-12's ticket, for a caller that waits on the periodic cycle rather than forcing one).
    /// </summary>
    /// <remarks>The full fence pairs with the cycle's own numbering, as in <see cref="RequestCycle"/>: the cycle that takes this number collects after every
    /// write this thread made before the call.</remarks>
    internal long CoverageTicket()
    {
        Interlocked.MemoryBarrier();
        return Volatile.Read(ref _cyclesStarted) + 1;
    }

    /// <summary>
    /// Whether cycle <paramref name="ticket"/> (from <see cref="CoverageTicket"/>) or a later one has finished having written every page it collected, with
    /// <see cref="CheckpointLsn"/> at <paramref name="minCheckpointLsn"/> or past it. Any thread; never blocks on a cycle.
    /// </summary>
    internal bool HasCovered(long ticket, long minCheckpointLsn)
    {
        lock (_cycleFinished)
        {
            return Covers(ticket, minCheckpointLsn);
        }
    }

    /// <summary>
    /// Milliseconds a forced waiter may sleep: until the deadline or until <paramref name="until"/> (a Stopwatch timestamp,
    /// <see cref="long.MaxValue"/> for none), whichever comes first. The end of a cycle wakes it sooner.
    /// </summary>
    private static int SleepMs(in WaitContext ctx, long until)
    {
        var remaining = ctx.Remaining;
        var ms = remaining == Timeout.InfiniteTimeSpan ? long.MaxValue : (long)Math.Ceiling(remaining.TotalMilliseconds);
        if (until != long.MaxValue)
        {
            ms = Math.Min(ms, (until - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency + 1);
        }
        // Infinite only with no deadline and no retry point; a finite wait longer than int.MaxValue ms sleeps in slices and re-checks.
        return ms == long.MaxValue ? Timeout.Infinite : (int)Math.Clamp(ms, 1, int.MaxValue);
    }

    /// <summary>
    /// A forced waiter stops waiting: a fatal error has latched, a hard crash is being simulated, the manager is shutting down, or its loop has
    /// exited. A shutdown cycle may still cover the request, and a waiter that sees it finish returns true (coverage is tested first), but none
    /// waits for one.
    /// </summary>
    private bool CheckpointingHalted => _fatalError != null || _crashStop || _shutdown || _loopExited;

    /// <summary>Wakes every forced waiter so it re-reads the cycle watermarks and the halt flags (CK-12).</summary>
    private void WakeForcedWaiters()
    {
        lock (_cycleFinished)
        {
            Monitor.PulseAll(_cycleFinished);
        }
    }

    /// <summary>
    /// Posts a force request and returns the number of the first cycle to start after it (CK-12). The fence pairs with the full fence of the cycle's
    /// own numbering, so whichever cycle takes that number collects after every write this thread made before the call.
    /// </summary>
    private long RequestCycle()
    {
        Interlocked.MemoryBarrier();
        var ticket = Volatile.Read(ref _cyclesStarted) + 1;
        Volatile.Write(ref _forceRequested, 1);
        _wakeEvent.Set();
        return ticket;
    }

    // ═══════════════════════════════════════════════════════════════
    // IMetricSource
    // ═══════════════════════════════════════════════════════════════

    /// <inheritdoc />
    public void ReadMetrics(IMetricWriter writer)
    {
        writer.WriteThroughput("Checkpoints", _totalCheckpoints);
        writer.WriteThroughput("PressureCheckpoints", _totalPressureCheckpoints);
        writer.WriteThroughput("PagesWritten", _totalPagesWritten);
        writer.WriteThroughput("SegmentsRecycled", _totalSegmentsRecycled);
        writer.WriteThroughput("UowTransitioned", _totalUowTransitioned);
        writer.WriteDuration("CheckpointDuration", _lastDurationUs, 0, _maxDurationUs);
    }

    /// <inheritdoc />
    public void ResetPeaks() => _maxDurationUs = _lastDurationUs;

    // ═══════════════════════════════════════════════════════════════
    // Checkpoint loop (runs on dedicated thread)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// How often the loop re-examines page-cache pressure while the dirty-page trigger is armed, and therefore also the
    /// closest two pressure-triggered cycles can be spaced.
    /// </summary>
    /// <remarks>
    /// Not a knob. It is an implementation detail of "notice pressure promptly", not a tuning decision the user has any
    /// basis to make — and it doubles as the floor between pressure cycles, which is what stops a cache that cannot be
    /// drained (every page held by a live writer, say) from spinning barrier-fsync cycles back to back. 250 ms is far
    /// below any interval worth configuring and far above the cost of one scan.
    /// </remarks>
    private const int DirtyPagePollIntervalMs = 250;

    /// <summary>The configured interval as Stopwatch ticks.</summary>
    private long IntervalTicks() =>
        (long)(Math.Max(_resourceOptions.CheckpointIntervalMs, 0) / 1000.0 * Stopwatch.Frequency);

    /// <summary>Whether the dirty-page trigger is configured on. Off ⇒ the loop is byte-for-byte the pre-#830 one.</summary>
    private bool IsDirtyPageTriggerArmed => _resourceOptions.CheckpointDirtyPageThresholdPercent > 0;

    /// <summary>
    /// How long to block on the wake event: the poll interval when the dirty-page trigger is armed, the full checkpoint
    /// interval when it is disabled.
    /// </summary>
    private int WaitMs()
    {
        var interval = Math.Max(_resourceOptions.CheckpointIntervalMs, 0);
        return IsDirtyPageTriggerArmed ? Math.Min(interval, DirtyPagePollIntervalMs) : interval;
    }

    /// <summary>Whether the page cache owes enough writeback to justify a cycle ahead of the timer.</summary>
    private bool IsDirtyPagePressureReached() =>
        IsDirtyPageTriggerArmed && _mmf.WritebackDebtPercent() >= _resourceOptions.CheckpointDirtyPageThresholdPercent;

    private void CheckpointLoop()
    {
        try
        {
            // The timer's due-time is tracked explicitly rather than inferred from the wait returning, because with the
            // dirty-page trigger armed the wait is much shorter than the interval (#830). A poll that finds no pressure
            // must not be mistaken for a timer tick, or the durability cadence silently becomes the poll cadence.
            var nextTimerDue = Stopwatch.GetTimestamp() + IntervalTicks();

            while (!_shutdown)
            {
                // Phase 8: Durability:Checkpoint:Sleep span — covers the inter-cycle wait.
                // wakeReason: 0=timer, 1=force, 2=shutdown, 3=dirty-page pressure.
                var waitMs = WaitMs();
                var sleepScope = TyphonEvent.BeginDurabilityCheckpointSleep((uint)waitMs, 0);
                bool force, timerDue, pressure;
                try
                {
                    // Sleep until woken by: the wait elapsing, ForceCheckpoint, or shutdown
                    _wakeEvent.Wait(waitMs);
                    _wakeEvent.Reset();

                    // The storage health state steps down once the back-pressure is over even when no allocation comes to say so (#1382).
                    _mmf.EvaluateStorageHealth();

                    force = Interlocked.Exchange(ref _forceRequested, 0) != 0;

                    // When the trigger is disabled the wait above IS the checkpoint interval, so any wake is a tick and
                    // the due-time must not be consulted: the event wait and Stopwatch are different clocks, and a wake
                    // landing a few microseconds short of the due-time would skip the tick and silently double the
                    // effective interval. Armed, the explicit due-time is required precisely because the wait is now the
                    // poll interval and says nothing about the timer.
                    timerDue = !IsDirtyPageTriggerArmed || Stopwatch.GetTimestamp() >= nextTimerDue;

                    // Only pay for the page-cache scan when its answer can change what happens: a cycle is already going
                    // to run if the timer is due or someone forced one.
                    pressure = !_shutdown && !force && !timerDue && IsDirtyPagePressureReached();

                    sleepScope.WakeReason = _shutdown ? (byte)2 : force ? (byte)1 : pressure ? (byte)3 : (byte)0;
                }
                finally
                {
                    sleepScope.Dispose();
                }

                if (_shutdown)
                {
                    break;
                }

                // Skip if a previous cycle encountered a fatal error
                if (_fatalError != null)
                {
                    continue;
                }

                // A poll wake with nothing to do — the common case once the trigger is armed. Costs one scan and goes
                // straight back to sleep, leaving the timer's due-time untouched.
                if (!force && !timerDue && !pressure)
                {
                    continue;
                }

                // Check if we should run a checkpoint cycle
                var durableLsn = _walManager.DurableLsn;
                if (durableLsn <= Interlocked.Read(ref _checkpointLsn) && !force && !pressure)
                {
                    // No new durable WAL records since last checkpoint, and nothing else is asking. This WAS a timer
                    // tick, so re-arm it — otherwise the timer stays permanently overdue and every later poll reads as
                    // one, which would run the pressure scan for nothing and mislabel every cycle as Periodic.
                    nextTimerDue = Stopwatch.GetTimestamp() + IntervalTicks();
                    continue;
                }

                // Pressure deliberately bypasses the LSN gate above, on the same reasoning the shutdown flush does:
                // CreateOrGrow and the other structural-write paths dirty segment pages WITHOUT writing WAL records, so
                // a cache filled by structural work alone has durableLsn == checkpointLsn. Gating on the log there would
                // skip exactly the pages causing the pressure, and the pressure would never clear.
                var reason = force ? CheckpointReason.Forced
                    : timerDue ? CheckpointReason.Periodic
                    : CheckpointReason.DirtyPagePressure;

                // Any cycle does the timer's job, so re-arm from here rather than from the last timer tick.
                nextTimerDue = Stopwatch.GetTimestamp() + IntervalTicks();
                RunCheckpointCycle(durableLsn, reason);
            }

            // Shutdown: run one final checkpoint cycle to flush all dirty pages.
            //
            // UNCONDITIONAL by design: CreateOrGrow and other structural-write paths bump DirtyCounter on segment pages WITHOUT writing WAL records.
            // Guarding the final cycle on `finalLsn > _checkpointLsn` skips those dirty pages whenever the last structural write came after the last
            // transaction commit + last periodic checkpoint.
            // _crashStop suppresses the shutdown flush for hard-crash simulation: the engine is modelling a power cut, so no final cycle may push dirty pages to
            // the data file (the committed data must survive only via WAL replay).
            //
            // CK-06 / 04 §7: the shutdown flush is attempted even after a fatal latch — a last-chance cycle may still
            // get committed data to the data file. Only _crashStop (power-cut simulation) suppresses it. Best-effort:
            // RunCheckpointCycle classifies its own failures and never rethrows, so this can't escape the loop.
            if (!_crashStop)
            {
                var finalLsn = _walManager.DurableLsn;
                RunCheckpointCycle(finalLsn, CheckpointReason.Shutdown);
            }
        }
        catch (Exception ex)
        {
            ClassifyCycleFailure(ex);
        }
        finally
        {
            // However the loop ends, no cycle runs after this: release the forced waiters rather than let them sit out their timeouts (CK-12).
            _loopExited = true;
            WakeForcedWaiters();
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // Checkpoint pipeline
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Executes one full checkpoint cycle. Visible internally for testability. Cycles are serialized: a fixture that drives one directly waits for
    /// the loop's, so the cycle numbers, their watermarks and CheckpointLSN only ever move forward (CK-12, CK-13).
    /// </summary>
    internal void RunCheckpointCycle(long targetLsn, CheckpointReason reason = CheckpointReason.Periodic)
    {
        lock (_cycleLock)
        {
            // CK-08: during a crash open's recovery the only cycle is flush-only — the timer's, the pressure's and a back-pressured allocation's alike.
            if (RecoveryInProgress)
            {
                // Classified as a cycle's failure is (CK-06): escaping, it ended the loop for the session.
                try
                {
                    RunFlushOnlyCycleCore();
                }
                catch (Exception ex)
                {
                    ClassifyCycleFailure(ex);
                }

                return;
            }

            RunCheckpointCycleCore(targetLsn, reason);
        }
    }

    /// <summary>
    /// CK-14 (#1184): writes the owed pages before <see cref="PersistDurableMetadataHook"/> runs, when the cache owes enough writeback that the hook
    /// might find no free slot. The hook loads pages — the archetype table's, each entity map's meta chunk — and under a write storm the churn has evicted
    /// them while every remaining slot owes a write only this cycle would make. The hook then waited for a slot only the checkpoint could free, for the
    /// whole back-pressure timeout, and every writer behind it timed out too. Writing first frees those slots.
    /// </summary>
    /// <remarks>
    /// The pages written here keep CK-02's order (the WAL is durable through what the copies can reflect before they are written) and CP-03's (a page
    /// is settled only after that fsync), as in the cycle's own write. CheckpointLSN does not move: the hook's records must still precede the advance,
    /// which only the barrier and write after the hook make. The threshold is the dirty-page trigger's, capped at half the cache so that disabling the
    /// trigger cannot disable this.
    /// </remarks>
    private void WriteAheadOfTheHook(ref WaitContext ctx)
    {
        if (PersistDurableMetadataHook == null
            || _mmf.WritebackDebtPercent() < Math.Clamp(_resourceOptions.CheckpointDirtyPageThresholdPercent, 0, MaxWriteAheadThresholdPercent))
        {
            return;
        }

        var pending = _mmf.CollectDirtyMemPageIndices();
        if (pending.Length == 0)
        {
            return;
        }

        _barrierDeadline = ctx;
        var written = WriteDirtyPages(ref pending, out _);
        Interlocked.Add(ref _totalPagesWritten, written);
        Interlocked.Increment(ref _totalWritesAheadOfTheHook);
    }

    /// <summary>
    /// Set by a crash open for the length of its recovery, cleared before its seal (CK-08): a cycle then only writes. The recovery's passes dirty pages
    /// beyond the cache, and a full cycle among them would advance CheckpointLSN over a half-recovered file — a second crash would then replay nothing over
    /// it.
    /// </summary>
    internal bool RecoveryInProgress
    {
        get => Volatile.Read(ref _recoveryInProgress);
        set => Volatile.Write(ref _recoveryInProgress, value);
    }

    private bool _recoveryInProgress;
    private long _totalFlushOnlyCycles;

    /// <summary>
    /// The highest world clock any WAL append has written (#1495, TICK-01), read at the start of the cycle — BEFORE its barrier flush, so every record that
    /// carried it is durable once the barrier is — and persisted by the CheckpointLSN flip. Never ahead of the data a crash keeps. Set by the engine; null
    /// leaves the persisted value alone.
    /// </summary>
    internal Func<long> NextWorldTick { get; set; }

    /// <summary>
    /// The clock a cycle may persist (TICK-01): <paramref name="sampled"/>, the highest clock appended, read before <paramref name="frontier"/>, the
    /// allocation frontier — or 0, which raises nothing (the persisted value is never lowered), when the cycle's <paramref name="barrierLsn"/> does not
    /// cover the frontier: an append that carried the sampled clock may then be claimed but not yet durable.
    /// </summary>
    internal static long WorldTickToPersist(long sampled, long frontier, long barrierLsn) => barrierLsn >= frontier ? sampled : 0;

    /// <summary>Flush-only cycles run (<see cref="RunFlushOnlyCycle()"/>, and every cycle during recovery). Diagnostic.</summary>
    public long TotalFlushOnlyCycles => Interlocked.Read(ref _totalFlushOnlyCycles);

    /// <summary>
    /// A flush-only cycle (CK-08): captures and writes the owed pages, discharging their debt, and nothing else — no CheckpointLSN advance, no meta flip,
    /// no segment recycling, no metadata hook, no held free sealed or released. The write keeps CK-02's order (the WAL is flushed through what the copies
    /// can reflect before their writes) and CP-03's, as the cycle's own write does. A suspect page (its checksum failed at load) is left owed: written, its
    /// torn bytes were checksummed again and the next open served them, whatever the suspect resolution then decided (#1304). Serialized with the cycles.
    /// Returns the pages written.
    /// </summary>
    internal int RunFlushOnlyCycle() => RunFlushOnlyCycle(null);

    /// <summary>
    /// <see cref="RunFlushOnlyCycle()"/>, unless <paramref name="stillNeeded"/>, asked once the cycle lock is held, says the debt that called for it was
    /// paid by a cycle this one waited behind: several threads making batch points at once (the index rebuild's workers, #1588) then run one cycle, not one
    /// each.
    /// </summary>
    internal int RunFlushOnlyCycle(Func<bool> stillNeeded)
    {
        lock (_cycleLock)
        {
            if (stillNeeded != null && !stillNeeded())
            {
                return 0;
            }

            // Classified as a cycle's failure is (CK-06): a transient one is retried by the next call, a fatal one latches and the crash open fails at its
            // next check (DatabaseEngine.RecoveryBatchPoint).
            try
            {
                return RunFlushOnlyCycleCore();
            }
            catch (Exception ex)
            {
                ClassifyCycleFailure(ex);
                return 0;
            }
        }
    }

    private int RunFlushOnlyCycleCore()
    {
        // After a fatal cycle failure nothing writes, as for the full cycles (CK-06).
        if (_crashStop || _fatalError != null)
        {
            return 0;
        }

        CycleFaultInjector?.Invoke();

        var pending = _mmf.WithoutSuspectPages(_mmf.CollectDirtyMemPageIndices());
        if (pending.Length == 0)
        {
            return 0;
        }

        _barrierDeadline = WaitContext.FromTimeout(TimeSpan.FromMilliseconds(_resourceOptions.CheckpointBarrierTimeoutMs));
        var written = WriteDirtyPages(ref pending, out _);
        Interlocked.Add(ref _totalPagesWritten, written);
        Interlocked.Increment(ref _totalFlushOnlyCycles);
        return written;
    }

    /// <summary>
    /// Runs <see cref="PersistDurableMetadataHook"/> without letting it wait on back-pressure (CK-14, #1382), and returns false when it gave up. The
    /// hook loads pages — the archetype table's, each entity map's meta chunk — and under a write storm the churn has evicted them while every other
    /// slot owes a write only this cycle makes. Written ahead (<see cref="WriteAheadOfTheHook"/>), the freed slots went to the writers waiting for them
    /// first, so the hook still waited, for the whole back-pressure timeout, with writeback at zero, and every writer behind it timed out too: 3 of 3
    /// instrumented market failures.
    /// </summary>
    /// <remarks>
    /// Given up, the hook may have persisted some archetypes and not others. Each update is a record and a dirty page, as a full run's are, and a
    /// flush-only cycle writes such pages as the write ahead of the hook already did: the cycle that runs the hook to its end advances CheckpointLSN
    /// over them. Once the hook has not run for <see cref="HookDeferralWindow"/> it must run, waiting for its pages outside its epoch, bounded by the
    /// back-pressure timeout (<see cref="RunHookWaitingOutsideItsEpoch"/>), so CheckpointLSN cannot stall behind a hook that is never served — by time,
    /// not by a count of cycles: under a storm cycles run back to back, and three deferrals in a row were a second, after which every fourth cycle waited
    /// again. The shutdown cycle never defers: it is the last.
    /// </remarks>
    private bool RunHookOrDefer(CheckpointReason reason)
    {
        var hook = PersistDurableMetadataHook;
        if (hook == null)
        {
            return true;
        }

        if (reason == CheckpointReason.Shutdown || Stopwatch.GetElapsedTime(_hookRanAt) >= HookDeferralWindow)
        {
            // Served or timed out, the wait opens a new window: the next cycle defers again if it must.
            try
            {
                RunHookWaitingOutsideItsEpoch(hook);
                return true;
            }
            finally
            {
                _hookRanAt = Stopwatch.GetTimestamp();
            }
        }

        PagedMMF.NoBackpressureWaitDepth++;
        try
        {
            hook();
            _hookRanAt = Stopwatch.GetTimestamp();
            return true;
        }
        catch (BackpressureCheckpointDeferral)
        {
            Interlocked.Increment(ref _totalHookDeferrals);
            return false;
        }
        finally
        {
            PagedMMF.NoBackpressureWaitDepth--;
        }
    }

    /// <summary>
    /// The hook that must run, waiting for its pages without its epoch (#1382): it gives up at a lap's end as a deferral would, unwinding its epoch scope and
    /// its marks, waits for a page there, and runs again — idempotent, so a rerun redoes nothing it saved. Waiting inside its allocation, with its pin, the
    /// checkpoint thread was the oldest pin of a cache gone epoch-held (3,841 epochs behind, at 16 writers over 32 MiB). Its reruns go on while pages are
    /// served (S1); past that, the back-pressure timeout reports the stall, thrown between two runs: never a wait with its pin.
    /// </summary>
    private void RunHookWaitingOutsideItsEpoch(Action hook)
    {
        var mmf = _mmf;
        var budget = default(PagedMMF.OverloadBudget);
        while (true)
        {
            PagedMMF.NoBackpressureWaitDepth++;
            try
            {
                hook();
                return;
            }
            catch (BackpressureCheckpointDeferral)
            {
                Interlocked.Increment(ref _totalHookRestarts);
            }
            finally
            {
                PagedMMF.NoBackpressureWaitDepth--;
            }

            var timeouts = TimeoutOptions.Current;
            budget.Start(mmf.ServedUnderPressure);
            if (!budget.Allows(timeouts.PageCacheBackpressureTimeout, timeouts.PageCacheOverloadWaitCeiling, mmf.ServedUnderPressure, out _))
            {
                // The timeout reports the stall from here, outside the epoch: a last run that waited as before held the oldest pin for a whole
                // timeout, with the cache it waited on epoch-held behind it.
                mmf.ThrowBackpressureTimeout(budget.Waited);
            }

            mmf.AwaitPageAfterOpenRestart();
        }
    }

    private long _totalHookRestarts;

    /// <summary>
    /// Times the hook that had to run gave up its epoch to wait for a page, and ran again (<see cref="RunHookWaitingOutsideItsEpoch"/>). Diagnostic.
    /// </summary>
    internal long TotalHookRestarts => Interlocked.Read(ref _totalHookRestarts);

    /// <summary>How long after its last run the hook may still give up on back-pressure (<see cref="RunHookOrDefer"/>). Settable: tests shorten it.</summary>
    internal static TimeSpan HookDeferralWindow = TimeSpan.FromSeconds(10);

    private long _hookRanAt = Stopwatch.GetTimestamp();   // under _cycleLock
    private long _totalHookDeferrals;

    /// <summary>Cycles whose metadata hook gave up on back-pressure and only wrote (<see cref="RunHookOrDefer"/>, CK-14). Diagnostic.</summary>
    public long TotalHookDeferrals => Interlocked.Read(ref _totalHookDeferrals);

    /// <summary>The highest writeback debt, in percent of the cache, at which <see cref="WriteAheadOfTheHook"/> still lets the hook run first.</summary>
    private const int MaxWriteAheadThresholdPercent = 50;

    /// <summary>The most pages a write batch holds. A batch is settled — WAL flush, fsync, debt discharged — before the next one starts.</summary>
    private const int WriteBatchMaxPages = 8192;

    /// <summary>How long a batch may spend writing before it is settled: what bounds the wait of a writer the cache holds back, on any device.</summary>
    private static readonly long WriteBatchMaxTicks = Stopwatch.Frequency / 10;

    /// <summary>
    /// Pages handed to one <see cref="PagedMMF.WritePagesForCheckpoint"/> call: the unit a writer takes, and the granularity of the time budget.
    /// </summary>
    private const int WriteSubBatchPages = 1024;

    /// <summary>
    /// Sub-batches written at once, one by this thread and the others by <see cref="WaveWriters"/>. The data file is buffered and opened for overlapped I/O,
    /// so writes through its one handle proceed in parallel: measured 3.7 µs per 8 KiB page with four writers against 9.6 µs with one (sorted random
    /// offsets over a 9 GiB file). The fsync that follows does not change — at ~17 µs per scattered page it is what bounds the checkpoint once the writes
    /// are parallel.
    /// </summary>
    private const int WriteWorkers = 4;

    /// <summary>A smaller <see cref="WriteBatchMaxPages"/>, 0 for the default: lets a test see a pass settled batch by batch. Test seam.</summary>
    internal int WriteBatchMaxPagesForTest { get; set; }

    /// <summary>A smaller <see cref="WriteSubBatchPages"/>, 0 for the default: lets a test write parallel waves with few pages. Test seam.</summary>
    internal int WriteSubBatchPagesForTest { get; set; }

    /// <summary>Waves this manager has written with more than one sub-batch at once. Diagnostic: lets a test prove the parallel path ran.</summary>
    internal long ParallelWaveCount;

    /// <summary>Created on the first wave with more than one sub-batch, so that a manager whose passes stay small starts no thread.</summary>
    private WaveWriters _waveWriters;

    // The wave being written, read by every writer of the wave: published by WaveWriters.Run's release of the writers, read back after its wait.
    private int[] _wavePending;
    private long[] _waveCapturedGen;
    private readonly int[] _waveStarts = new int[WriteWorkers];
    private readonly int[] _waveCounts = new int[WriteWorkers];
    private readonly int[] _waveWritten = new int[WriteWorkers];
    private CheckpointWriteFilter _waveFilter;

    /// <summary>
    /// Captures and writes <paramref name="pending"/>, retrying for up to <see cref="MaxCoveragePasses"/> passes the pages a live writer held. On return
    /// <paramref name="pending"/> holds exactly the pages still owed after the last pass — <paramref name="stillSkipped"/> of them.
    /// </summary>
    /// <remarks>
    /// <para><b>In batches, each settled before the next is written.</b> A page's debt is discharged only after an fsync covering its write (CP-03), so a
    /// pass that settled only at its end freed nothing until it had written everything it collected — under a write storm, the whole cache: 8 GiB at
    /// ~22k pages/s while every writer waiting for a slot timed out after 5 s (MarketHardeningTests, 75M items). A batch ends at
    /// <see cref="WriteBatchMaxPages"/> pages or <see cref="WriteBatchMaxTicks"/> of writing, whichever comes first, its writers having flushed the WAL
    /// through what their copies can reflect before each run of writes (CK-02), then fsyncs and settles its pages: the cache frees pages every few hundred
    /// milliseconds, at the cost of one fsync per
    /// batch instead of one per pass.</para>
    /// <para><b>Ordered.</b> Protected directory pages first — their persist fsyncs the file, so ahead of every plain write of the pass it can only cover
    /// what an earlier batch already flushed the WAL for — then by file position (<see cref="PagedMMF.OrderForCheckpointWrite"/>). The protected pages
    /// are written by this thread, in order, and only protected pages; the rest in waves of up to <see cref="WriteWorkers"/> disjoint sub-batches written
    /// in parallel, and only plain pages. A page whose kind changed after the order was taken is left for the next pass, which orders it again — so no
    /// protected fsync ever runs after a plain write its batch has not settled.</para>
    /// </remarks>
    /// <returns>The pages written.</returns>
    private int WriteDirtyPages(ref int[] pending, out int stillSkipped)
    {
        var writtenTotal = 0;
        stillSkipped = 0;
        var maxPages = WriteBatchMaxPagesForTest > 0 ? WriteBatchMaxPagesForTest : WriteBatchMaxPages;
        var subPages = Math.Min(WriteSubBatchPagesForTest > 0 ? WriteSubBatchPagesForTest : WriteSubBatchPages, maxPages);
        var batch = new List<(int Start, int Count)>();
        for (int pass = 0; pass < MaxCoveragePasses; pass++)
        {
            var protectedCount = _mmf.OrderForCheckpointWrite(pending);
            LogCheckpointPass(pending.Length);

            // One slot per page this pass: the generation each page's snapshot covers, sampled under the ACW sentinel inside WritePagesForCheckpoint.
            // Publishing THESE values after the fsync is what discharges the pages' writeback debt — a page re-modified between its capture and now has a
            // higher generation and therefore stays owed, which is CP-04 falling out of the comparison. Rented: a pass under a storm is a million pages.
            var capturedGen = ArrayPool<long>.Shared.Rent(pending.Length);
            var skipped = new List<int>();
            try
            {
                var position = 0;
                while (position < pending.Length)
                {
                    var batchStart = Stopwatch.GetTimestamp();
                    var batchPlanned = 0;
                    var batchPages = 0;
                    batch.Clear();
                    while (position < pending.Length && batchPlanned < maxPages && Stopwatch.GetTimestamp() - batchStart < WriteBatchMaxTicks)
                    {
                        // A crash stop set mid-cycle stops it here, before the next wave captures a copy: a stopped engine's pages may hold writes the WAL
                        // never logged (#1271). The rest stay owed — skipped, so the cycle is not covered and CheckpointLSN stays — and what the waves
                        // before wrote is settled below.
                        if (_crashStop)
                        {
                            for (var i = position; i < pending.Length; i++)
                            {
                                skipped.Add(pending[i]);
                            }

                            position = pending.Length;
                            break;
                        }

                        // A wave of disjoint sub-batches, within what the batch has left. Each call partitions its own range: written pages to the front,
                        // skipped ones to the back. The protected pages that lead the pass are a wave of their own, on this thread.
                        var waveSize = 0;
                        var budget = maxPages - batchPlanned;
                        if (position < protectedCount)
                        {
                            _waveStarts[0] = position;
                            _waveCounts[0] = Math.Min(Math.Min(subPages, protectedCount - position), budget);
                            waveSize = 1;
                            _waveFilter = CheckpointWriteFilter.ProtectedOnly;
                        }
                        else
                        {
                            for (var start = position; waveSize < WriteWorkers && start < pending.Length && budget > 0; waveSize++)
                            {
                                var count = Math.Min(Math.Min(subPages, pending.Length - start), budget);
                                _waveStarts[waveSize] = start;
                                _waveCounts[waveSize] = count;
                                start += count;
                                budget -= count;
                            }

                            _waveFilter = CheckpointWriteFilter.PlainOnly;
                        }

                        WriteWave(pending, capturedGen, waveSize);

                        for (var j = 0; j < waveSize; j++)
                        {
                            var (start, count, written) = (_waveStarts[j], _waveCounts[j], _waveWritten[j]);
                            if (written > 0)
                            {
                                batch.Add((start, written));
                                batchPages += written;
                            }

                            for (var i = start + written; i < start + count; i++)
                            {
                                skipped.Add(pending[i]);
                            }

                            batchPlanned += count;
                            position = start + count;
                        }
                    }

                    if (batchPages > 0)
                    {
                        BeforeSettleProbe?.Invoke();
                        SettleBatch(pending, capturedGen, batch);
                        writtenTotal += batchPages;
                    }
                }
            }
            finally
            {
                ArrayPool<long>.Shared.Return(capturedGen);
            }

            stillSkipped = skipped.Count;
            if (stillSkipped > 0)
            {
                LogCheckpointPagesSkipped(stillSkipped);
            }

            // Retry exactly the skipped pages, not the whole dirty set — new commits dirtying other pages must not block this cycle. After the last pass
            // they are what the caller reads as the owed tail.
            pending = skipped.ToArray();
            if (stillSkipped == 0 || _crashStop)
            {
                break;
            }
        }

        return writtenTotal;
    }

    /// <summary>Writes the wave's <paramref name="size"/> sub-batches: in parallel, unless one sub-batch or a test intercepting page writes.</summary>
    private void WriteWave(int[] pending, long[] capturedGen, int size)
    {
        _wavePending = pending;
        _waveCapturedGen = capturedGen;
        try
        {
            if (size == 1 || _mmf.PageWriteInterceptor != null)
            {
                // One after the other when a test intercepts page writes: a simulated crash at write k must leave nothing written after it.
                for (var j = 0; j < size; j++)
                {
                    WriteSubBatch(j);
                }

                return;
            }

            _waveWriters ??= new WaveWriters(WriteWorkers - 1, WriteSubBatch);
            ParallelWaveCount++;
            _waveWriters.Run(size);
        }
        finally
        {
            _wavePending = null;
            _waveCapturedGen = null;
        }
    }

    /// <summary>Writes sub-batch <paramref name="j"/> of the current wave: its range of the pass's pages, on whichever thread runs it.</summary>
    private void WriteSubBatch(int j)
    {
        var (start, count) = (_waveStarts[j], _waveCounts[j]);
        _writeBarrier ??= FlushWalForCapturedPages;
        _mmf.WritePagesForCheckpoint(_wavePending.AsSpan(start, count), _stagingPool, out var written, _waveCapturedGen.AsSpan(start, count), _waveFilter,
            _writeBarrier);
        _waveWritten[j] = written;
    }

    private Func<bool> _writeBarrier;

    /// <summary>
    /// The WAL made durable through what the copies a writer holds can reflect: every record PUBLISHED by now, since AP-01 orders a commit's page effects
    /// strictly after
    /// its append returns (CK-02). Called between a run's copies and its writes, so the file holds no committed change whose record could still be lost.
    /// Runs on the
    /// wave's writers, and they share the flushes the group commit makes anyway: a writer finding the published frontier durable already pays one read.
    /// </summary>
    /// <returns>False after a crash stop: those copies may hold writes the WAL never logged (#1271), and stay owed.</returns>
    private bool FlushWalForCapturedPages()
    {
        if (_crashStop)
        {
            return false;
        }

        var published = _walManager.LastPublishedLsn;
        if (_walManager.DurableLsn >= published)
        {
            return true;
        }

        _walManager.RequestFlush();
        _walManager.WaitForDurable(published, ref _barrierDeadline);
        return !_crashStop;
    }

    /// <summary>The cycle's one deadline, which every run's WAL flush shares. Set before a pass's writers start.</summary>
    private WaitContext _barrierDeadline;

    /// <summary>
    /// <see cref="PagedMMF.DirectSaveBarrier"/>: a direct save writes the live pages, so what it writes is made durable first as a checkpoint copy is
    /// (CK-02). The
    /// caller may be a tick, so a flush that fails leaves the pages owed rather than throwing: the checkpoint writes them, behind its own barrier.
    /// </summary>
    private bool FlushWalForDirectSave()
    {
        if (_crashStop)
        {
            return false;
        }

        var published = _walManager.LastPublishedLsn;
        if (_walManager.DurableLsn >= published)
        {
            return true;
        }

        try
        {
            var ctx = WaitContext.FromTimeout(TimeSpan.FromMilliseconds(_resourceOptions.CheckpointBarrierTimeoutMs));
            _walManager.RequestFlush();
            _walManager.WaitForDurable(published, ref ctx);
            return !_crashStop;
        }
        catch (Exception ex)
        {
            LogDirectSaveBarrierFailed(ex);
            return false;
        }
    }

    /// <summary>
    /// The threads that write a wave's other sub-batches while the checkpoint thread writes the first (CK-15). Dedicated, never the thread pool's: the
    /// writers a full cache holds back may be pool threads, and the wave that frees them must not wait for the pool to grow.
    /// </summary>
    /// <remarks>
    /// <see cref="Run"/> publishes the wave by releasing each writer's semaphore and reads the results back after the countdown — both full fences, on x64 and
    /// arm64. A failure surfaces as itself, never wrapped: the cycle classifies what it catches (CK-06), and when several sub-batches fail the one rethrown
    /// is a fatal one if any is, so a transient fault can never mask it.
    /// </remarks>
    private sealed class WaveWriters : IDisposable
    {
        private readonly Action<int> _write;
        private readonly Thread[] _threads;
        private readonly SemaphoreSlim[] _go;
        private readonly CountdownEvent _done = new(1);
        private readonly Exception[] _errors;
        private readonly object _gate = new();
        private bool _stopping;

        public WaveWriters(int threads, Action<int> write)
        {
            _write = write;
            _threads = new Thread[threads];
            _go = new SemaphoreSlim[threads];
            _errors = new Exception[threads + 1];
            for (var i = 0; i < threads; i++)
            {
                var index = i + 1;
                _go[i] = new SemaphoreSlim(0);
                _threads[i] = new Thread(() => Loop(index)) { IsBackground = true, Name = $"Typhon-CheckpointWriter-{index}" };
                _threads[i].Start();
            }
        }

        /// <summary>Writes sub-batches 0 to <paramref name="size"/> − 1, the first on this thread, each other on its writer; returns once all have.</summary>
        public void Run(int size)
        {
            lock (_gate)
            {
                Array.Clear(_errors);
                if (_stopping)
                {
                    // Disposed under a cycle still running (a shutdown that timed out): finish on this thread rather than wait for writers that are gone.
                    for (var j = 0; j < size; j++)
                    {
                        Write(j);
                    }
                }
                else
                {
                    _done.Reset(size - 1);
                    for (var j = 1; j < size; j++)
                    {
                        _go[j - 1].Release();
                    }

                    Write(0);
                    _done.Wait();
                }

                RethrowFirstFailure();
            }
        }

        private void Write(int j)
        {
            try
            {
                _write(j);
            }
            catch (Exception e)
            {
                _errors[j] = e;
            }
        }

        private void Loop(int index)
        {
            while (true)
            {
                _go[index - 1].Wait();
                if (Volatile.Read(ref _stopping))
                {
                    return;
                }

                Write(index);
                _done.Signal();
            }
        }

        private void RethrowFirstFailure()
        {
            Exception first = null;
            foreach (var e in _errors)
            {
                if (e == null)
                {
                    continue;
                }

                if (e is not TyphonException { IsTransient: true })
                {
                    ExceptionDispatchInfo.Capture(e).Throw();
                }

                first ??= e;
            }

            if (first != null)
            {
                ExceptionDispatchInfo.Capture(first).Throw();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                Volatile.Write(ref _stopping, true);
            }

            foreach (var go in _go)
            {
                go.Release();
            }

            foreach (var thread in _threads)
            {
                thread.Join();
            }

            foreach (var go in _go)
            {
                go.Dispose();
            }

            _done.Dispose();
        }
    }

    /// <summary>
    /// Makes one batch durable and discharges it: the data fsync, then each page's captured generation published (CP-03). The WAL is already durable
    /// through what its
    /// copies reflect (<see cref="FlushWalForCapturedPages"/>).
    /// </summary>
    private void SettleBatch(int[] pending, long[] capturedGen, List<(int Start, int Count)> batch)
    {
        using (TyphonEvent.BeginCheckpointFsync())
        {
            _mmf.FlushToDisk();
        }

        foreach (var (start, count) in batch)
        {
            for (var i = start; i < start + count; i++)
            {
                _mmf.MarkCaptured(pending[i], capturedGen[i]);
            }
        }
    }

    private void RunCheckpointCycleCore(long targetLsn, CheckpointReason reason)
    {
        // Numbered before the cycle reads anything, with a full fence: a request that read the previous number is covered by this cycle (CK-12).
        var cycle = Interlocked.Increment(ref _cyclesStarted);
        var covered = false;
        var sw = Stopwatch.GetTimestamp();
        StagedMetaCommit stagedCommit = null;
        var advanced = true;

        // CheckpointCycle span wraps the full cycle. DirtyPageCount is set after collection (not known at span-begin time).
        var cycleScope = TyphonEvent.BeginCheckpointCycle(targetLsn, reason);
        try
        {
            // Hard-crash simulation: once _crashStop is set the engine is modelling a power cut — NO further data-file writes are permitted. Bail before any
            // WritePagesForCheckpoint / FlushToDisk / CheckpointLSN advance (even un-fsynced RandomAccess.Write would be visible to an in-process reopen). This
            // covers periodic/forced cycles that begin after the flag is set; the shutdown final cycle is guarded separately in CheckpointLoop.
            if (_crashStop)
            {
                return;
            }

            // Test seam (A1.12): lets CheckpointResilienceTests inject a transient/fatal fault to exercise CK-06
            // classification. Null in production — one negligible null-check on the background thread.
            CycleFaultInjector?.Invoke();

            // Taken before the hook and the dirty-page collection: every page dirtied before the commit was staged is one this cycle writes (SCHEMA-09).
            stagedCommit = Interlocked.Exchange(ref _stagedMetaCommit, null);

            // The frees made so far wait for this cycle: the pages that stopped naming them were dirtied before them, so this cycle collects and writes
            // them; only once it has written every page is reusing those chunks safe (#1251).
            _mmf.SealQuarantinedFrees();

            // The whole cycle shares one bounded deadline budget: the write ahead of the hook, the barrier and the write below.
            var ctx = WaitContext.FromTimeout(TimeSpan.FromMilliseconds(_resourceOptions.CheckpointBarrierTimeoutMs));
            _barrierDeadline = ctx;

            // CK-14: the hook loads pages, and under writeback pressure the cache may have no slot left that only this cycle's writes would not have to
            // free first.
            WriteAheadOfTheHook(ref ctx);

            // AP-03 stopped the engine since the cycle began (#1271): the write above stopped at its next wave, and the hook would save its pages to the data
            // file directly.
            if (_crashStop)
            {
                return;
            }

            // Persist per-archetype durable metadata (segment SPIs, NextEntityKey, EntityMap meta) into the ArchetypeR1 table BEFORE the barrier, so
            // its WAL records and dirty pages are flushed by THIS cycle. This makes the consolidated cluster/EntityMap base reachable on reopen after a
            // hard crash (CK-09 family / #395) — the checkpoint already writes the data pages; this records the pointers to them. Idempotent and cheap
            // (skips archetypes whose state is unchanged).
            // CK-14 (#1382): a hook that would wait for a slot gives up, and the cycle only writes: CheckpointLSN does not move, and the next cycle runs
            // the hook again.
            if (!RunHookOrDefer(reason))
            {
                RunFlushOnlyCycleCore();
                return;
            }

            // Step 1: Durability barrier (CK-01/CK-02). Flush the WAL through everything appended so far, then take the
            // post-flush DurableLsn as the cycle's authoritative high-water (barrierLsn). The checkpoint advances to
            // THIS — not the stale loop-sampled targetLsn — so any records appended since the loop's trigger are now
            // durable and safely covered. A timeout here throws WalBackPressureTimeoutException (transient → CK-06
            // retry).
            // TICK-01: the highest clock appended, then the allocation frontier. An append raises the max after its claim, with a full fence, so every append
            // that carried this value holds an LSN at or below the frontier read after it — and the value is persisted only if the barrier below covers
            // that frontier. A claim still unpublished, or a barrier the in-flight floor lowers (CK-13), leaves the persisted clock where it was this cycle:
            // never a clock no durable record carries.
            var worldTick = NextWorldTick?.Invoke() ?? 0;
            var worldTickFrontier = _walManager.CommitBuffer.NextLsn - 1;
            _walManager.RequestFlush();
            // #937: the allocation frontier can name LSNs no frame owns (an abandoned claim, a claim whose producer timed out over
            // the buffer boundary). Waiting for one of those stalls every cycle — the shutdown cycle included — for the full
            // CheckpointBarrierTimeoutMs until an unrelated later commit happens to drain past it.
            _walManager.WaitForDurable(_walManager.LastPublishedLsn, ref ctx);
            long barrierLsn = _walManager.DurableLsn;
            AfterBarrierProbe?.Invoke();

            // CK-13: never past a commit still between its append and its publish. Read after the barrier: a barrier that covers a record has drained
            // its frame, and the commit stored its floor before publishing that frame; a commit that has since withdrawn has already dirtied its
            // pages, which the collection below finds. Never below the current watermark either: that would ask recovery for recycled segments.
            var inFlightFloor = InFlightCommitFloor?.Invoke() ?? long.MaxValue;
            if (inFlightFloor <= barrierLsn)
            {
                barrierLsn = Math.Max(inFlightFloor - 1, Interlocked.Read(ref _checkpointLsn));
            }

            worldTick = WorldTickToPersist(worldTick, worldTickFrontier, barrierLsn);

            // Step 2: Collect dirty pages
            int[] dirtyPages;
            {
                using var collectScope = TyphonEvent.BeginCheckpointCollect();
                // Phase 5: Storage:PageCache:DirtyWalk span — inner span over the bitmap walk. rangeStart/rangeLen filled in after the walk.
                var dirtyWalkScope = TyphonEvent.BeginStoragePageCacheDirtyWalk(0, 0);
                try
                {
                    dirtyPages = _mmf.CollectDirtyMemPageIndices();
                    dirtyWalkScope.RangeLen = dirtyPages.Length;
                }
                finally
                {
                    dirtyWalkScope.Dispose();
                }
            }
            cycleScope.DirtyPageCount = dirtyPages.Length;

            // Step 3: Write dirty pages, retrying the skipped ones up to MaxCoveragePasses times. Each batch of a pass fsyncs its writes BEFORE discharging
            // their debt, so a written page is durable on the data file before it becomes evictable (CK-15). Each retry re-attempts exactly the pages an
            // active writer blocked last pass.
            int writtenTotal = 0;
            int stillSkipped = 0;
            if (dirtyPages.Length > 0)
            {
                var writeScope = TyphonEvent.BeginCheckpointWrite();
                // Phase 8: Durability:Checkpoint:WriteBatch span — covers the staging-buffered batch write.
                var writeBatchScope = TyphonEvent.BeginDurabilityCheckpointWriteBatch(dirtyPages.Length, _stagingPool.PoolCapacity);
                try
                {
                    var pending = dirtyPages;
                    writtenTotal = WriteDirtyPages(ref pending, out stillSkipped);

                    // #817 diagnostic: capture WHICH pages the gate is stuck on, not just how many. The retry loop
                    // partitions written to the front, so the survivors are the last `stillSkipped` entries. The
                    // question that decides the fix is identity, not count: the same page every cycle means a
                    // leaked ACW / stale seqlock counter (a bug — the gate is working as designed), whereas a
                    // churning set means the coverage gate genuinely has no liveness guarantee under load.
                    // Not for a crash-stopped cycle: every owed page is "skipped" there, none held by a writer.
                    if (!_crashStop)
                    {
                        CaptureSkipDiagnostics(pending, stillSkipped);
                    }

                    writeScope.WrittenCount = writtenTotal;
                    writeBatchScope.StagingAllocated = writtenTotal;
                }
                finally
                {
                    writeBatchScope.Dispose();
                    writeScope.Dispose();
                }
            }

            Interlocked.Add(ref _totalPagesWritten, writtenTotal);

            // Coverage gate (CK-03 / STO-1): advance the checkpoint watermark and recycle WAL segments ONLY when every page collected at cycle start was durably
            // written this cycle. If a page was skipped, its committed records may not have reached the data file — advancing CheckpointLSN past them and recycling
            // their WAL segment (CK-04) would lose that data permanently after a crash. A gated page stays dirty (DC > 0) and is retried next cycle.
            var gated = stillSkipped != 0 || GateCheckpointForTest;
            var endedGatedRun = 0L;
            if (!gated)
            {
                endedGatedRun = _consecutiveGatedCycles;
                _consecutiveGatedCycles = 0;
                if (dirtyPages.Length == 0)
                {
                    CaptureSkipDiagnostics(dirtyPages, 0);   // a cycle with nothing to write covered every page too: the streaks end here
                }

                // Step 6: Transition WalDurable → Committed
                {
                    var transitionScope = TyphonEvent.BeginCheckpointTransition();
                    var transitioned = _uowRegistry.TransitionWalDurableToCommitted();
                    transitionScope.TransitionedCount = transitioned;
                    transitionScope.Dispose();
                    Interlocked.Add(ref _totalUowTransitioned, transitioned);
                }

                // Step 7: Advance CheckpointLSN in the meta-pair watermark block + fsync — to barrierLsn (the post-flush durable high-water established at
                // step 1), NOT the stale loop-sampled targetLsn (CK-02/CK-03).
                // A staged commit rides this flip (SCHEMA-09): durable with the CheckpointLSN it belongs to, or not at all. One the stager withdrew stops
                // the cycle here instead: the window this advance would consume is in the layout of a catalog the commit was to replace, and the data the
                // replay wrote into the migration's segments is named by nothing once the commit is off — advanced, the window would be lost.
                if (stagedCommit != null)
                {
                    advanced = stagedCommit.TryCommit(() => DurabilityWatermarks.UpdateCheckpointLsn(_mmf, barrierLsn, stagedCommit.Mutate,
                        stagedCommit.Undo, worldTick));
                }
                else
                {
                    DurabilityWatermarks.UpdateCheckpointLsn(_mmf, barrierLsn, nextWorldTick: worldTick);
                }
            }

            if (!gated && advanced)
            {
                Interlocked.Exchange(ref _checkpointLsn, barrierLsn);

                // Every page collected at the start is on disk: the frees sealed then are safe to reuse (#1251).
                _mmf.ReleaseQuarantinedFrees();

                // Step 8: Recycle WAL segments
                var segmentManager = _walManager.SegmentManager;
                if (segmentManager != null)
                {
                    var recycleScope = TyphonEvent.BeginCheckpointRecycle();
                    try
                    {
                        var tickFenceLsn = _lastTickFenceLsnProvider?.Invoke() ?? 0;
                        var trimLsn = tickFenceLsn > 0 ? Math.Min(barrierLsn, tickFenceLsn) : barrierLsn;
                        trimLsn = Math.Min(trimLsn, Volatile.Read(ref _reclaimFloor));   // W1: an online backup copying its tail (BKP-04)

                        // W1′: the WAL archive (BKP-10). Off: one read. On: what the floor alone holds is capped by the backlog limit, enforced here,
                        // never by the archiver, which may sit in a store call for minutes (WA-4). A raise racing the CAS makes it fail: the cycle then
                        // honours the floor it read (lower: it deletes less), and the next cycle sees the raise.
                        var archiveFloor = Volatile.Read(ref _archiveFloor);
                        if (archiveFloor < trimLsn)
                        {
                            var held = segmentManager.BytesHeldBetween(archiveFloor, trimLsn);
                            ArchiveFloorProbe?.Invoke();
                            if (held > _archiveBacklogLimit
                                && Interlocked.CompareExchange(ref _archiveFloor, ArchiveFloorReleased, archiveFloor) == archiveFloor)
                            {
                                Interlocked.Increment(ref _archiveReleases);
                                WalArchiveLog.FloorReleased(_logger, held, _archiveBacklogLimit, archiveFloor, trimLsn);
                            }
                            else
                            {
                                trimLsn = archiveFloor;
                            }
                        }

                        var recycled = segmentManager.MarkReclaimable(trimLsn);
                        recycleScope.RecycledCount = recycled;
                        Interlocked.Add(ref _totalSegmentsRecycled, recycled);
                    }
                    finally
                    {
                        recycleScope.Dispose();
                    }
                }
            }
            else if (gated)
            {
                Interlocked.Increment(ref _consecutiveGatedCycles);
            }

            Interlocked.Increment(ref _totalCheckpoints);
            covered = !gated && advanced;
            if (reason == CheckpointReason.DirtyPagePressure)
            {
                // Counted HERE, beside the cycle counter, not at the call site: RunCheckpointCycle returns early under
                // _crashStop without counting, so a call-site increment would let TotalPressureCheckpoints exceed
                // TotalCheckpoints and make "of those" a lie in exactly the crash-simulation runs someone would be
                // reading it during.
                Interlocked.Increment(ref _totalPressureCheckpoints);
            }

            // A cycle that completed without throwing clears a prior Degraded state. A gated cycle (the coverage gate working as designed) is NOT an error
            // and lands here as Ok too — unless one page has now been refused for StalledAfterCycles cycles in a row: the gate will not open on its own,
            // and the WAL grows until the disk is full. Fatal is terminal — never downgraded.
            if (_health != DurabilityHealth.Fatal)
            {
                var was = _health;
                var stalled = gated && _currentMaxSkipStreak >= StalledAfterCycles;
                _health = stalled ? DurabilityHealth.Stalled : DurabilityHealth.Ok;
                if (stalled && was != DurabilityHealth.Stalled)
                {
                    ReportStall();
                }
                else if (!stalled && was == DurabilityHealth.Stalled && !gated)
                {
                    LogCheckpointResumed(endedGatedRun);
                }
            }
        }
        catch (Exception ex)
        {
            ClassifyCycleFailure(ex);
            return;
        }
        finally
        {
            // A cycle that stopped short of its flip hands the commit to the next one, unless the stager gave up or staged another meanwhile.
            if (stagedCommit is { IsOutstanding: true })
            {
                Interlocked.CompareExchange(ref _stagedMetaCommit, stagedCommit, null);
            }

            cycleScope.Dispose();
            PublishCycleEnd(cycle, covered);
        }

        // Record duration
        var elapsed = Stopwatch.GetTimestamp() - sw;
        var us = (long)((double)elapsed / Stopwatch.Frequency * 1_000_000.0);
        _lastDurationUs = us;
        if (us > _maxDurationUs)
        {
            _maxDurationUs = us;
        }
    }

    /// <summary>
    /// Records that <paramref name="cycle"/> finished, <paramref name="covered"/> when it wrote every page it collected, and wakes the forced
    /// waiters (CK-12). Every exit of <see cref="RunCheckpointCycle"/> comes through here, a failed or crash-stopped cycle included, so a waiter
    /// always learns its cycle is over and can ask for another.
    /// </summary>
    private void PublishCycleEnd(long cycle, bool covered)
    {
        lock (_cycleFinished)
        {
            // Plain assignment: cycles are serialized (RunCheckpointCycle), so each one ends after every lower-numbered one.
            _lastFinishedCycle = cycle;
            if (covered)
            {
                _lastCoveredCycle = cycle;
            }
            Monitor.PulseAll(_cycleFinished);
        }
    }

    /// <summary>
    /// Latches the crash flag so NO further checkpoint writes the data file: the shutdown final cycle is suppressed, any periodic or forced cycle that begins
    /// afterward bails at once (see <see cref="RunCheckpointCycle"/>), and a cycle in flight stops before its next write wave and before its metadata hook,
    /// its unwritten pages left owed. Its users: <c>DatabaseEngine.SimulateHardCrash</c> (a power cut, where only WAL-durable data survives), a failed open's
    /// teardown (CS-04), and the AP-03 stop (<c>DatabaseEngine.LatchCommitPipelineFailure</c>, #1271). Residual: the wave being written when the flag is set
    /// writes the copies it took.
    /// </summary>
    internal void PrepareCrashStop()
    {
        _crashStop = true;
        WakeForcedWaiters();
    }

    // ═══════════════════════════════════════════════════════════════
    // Failure classification (CK-06)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// CK-06 failure classification. A <b>transient</b> cycle exception — any <see cref="TyphonException"/> whose
    /// <see cref="TyphonException.IsTransient"/> is set (WAL / page-cache back-pressure, lock or IO timeout) — is
    /// logged and retried on the next cycle; it MUST NEVER latch the subsystem (the STO-12 anti-pattern). Anything
    /// else is <b>fatal</b>: latched into <see cref="HasFatalError"/> and surfaced via <see cref="Health"/>, halting
    /// periodic cycles — but the shutdown path still attempts one last-chance flush (04 §7).
    /// </summary>
    private void ClassifyCycleFailure(Exception ex)
    {
        if (ex is TyphonException { IsTransient: true })
        {
            _health = DurabilityHealth.Degraded;
            LogCheckpointTransient(ex);
        }
        else
        {
            _fatalError = ex;
            _health = DurabilityHealth.Fatal;
            LogCheckpointFatal(ex);
        }
    }

    /// <summary>
    /// Logs the stall once, on entering it, naming the pages refused for <see cref="StalledAfterCycles"/> cycles or more — the first eight, as cache slot
    /// and live <c>ActiveChunkWriters</c>. A count that stays above 0 on a quiet engine is a registration nobody released (CP-13); the #817 trace
    /// (<c>PagedMMF.AcwTracePage</c>) then names its call site.
    /// </summary>
    private void ReportStall()
    {
        var stuck = 0;
        var sample = new System.Text.StringBuilder();
        foreach (var (page, streak) in _skipStreak)
        {
            if (streak < StalledAfterCycles)
            {
                continue;
            }
            if (stuck++ < 8)
            {
                sample.Append(sample.Length == 0 ? "" : ", ").Append(page).Append(':').Append(_mmf.ActiveChunkWritersOf(page));
            }
        }
        LogCheckpointStalled(stuck, StalledAfterCycles, Interlocked.Read(ref _consecutiveGatedCycles), sample.ToString());
    }

    [LoggerMessage(LogLevel.Warning, "Checkpoint stalled (Health=Stalled): {StuckPages} pages refused on {Cycles} or more consecutive cycles ({GatedCycles} "
        + "gated in a row). CheckpointLSN does not advance and no WAL segment is recycled: the WAL grows until the disk is full. A ChunkAccessor that marked "
        + "them dirty was neither committed nor disposed (CP-13), or a writer holds them across cycles. First pages (cache slot:ActiveChunkWriters): {Sample}")]
    private partial void LogCheckpointStalled(int stuckPages, int cycles, long gatedCycles, string sample);

    [LoggerMessage(LogLevel.Information, "Checkpoint covered every page again after {GatedCycles} gated cycles (Health=Ok)")]
    private partial void LogCheckpointResumed(long gatedCycles);

    [LoggerMessage(LogLevel.Warning, "A direct page save could not flush the WAL first: its pages stay owed, for the checkpoint to write")]
    private partial void LogDirectSaveBarrierFailed(Exception exception);

    [LoggerMessage(LogLevel.Warning, "Checkpoint: the shutdown cycle still runs after {Seconds} s ({PagesWritten} pages written so far); the close waits")]
    private partial void LogCheckpointShutdownWaiting(int seconds, long pagesWritten);

    [LoggerMessage(LogLevel.Information, "Checkpoint: writing {PageCount} dirty pages")]
    private partial void LogCheckpointPass(int pageCount);

    [LoggerMessage(LogLevel.Information, "Checkpoint: skipped {SkippedCount} pages with active writers")]
    private partial void LogCheckpointPagesSkipped(int skippedCount);

    [LoggerMessage(LogLevel.Warning, "Checkpoint cycle hit a transient failure (Health=Degraded); retrying on the next cycle")]
    private partial void LogCheckpointTransient(Exception ex);

    [LoggerMessage(LogLevel.Error, "Checkpoint cycle hit a FATAL failure (Health=Fatal); periodic checkpointing halted (shutdown flush still attempted)")]
    private partial void LogCheckpointFatal(Exception ex);

    // ═══════════════════════════════════════════════════════════════
    // Dispose
    // ═══════════════════════════════════════════════════════════════

    private bool _disposed;

    /// <summary>Test seam: how long the close waits for the shutdown cycle before it says so, and waits again. 10 s in production.</summary>
    internal TimeSpan ShutdownWaitStepForTest { get; set; } = TimeSpan.FromSeconds(10);

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            _shutdown = true;
            WakeForcedWaiters(); // they stop waiting now, not when the shutdown cycle ends, which may be never if the thread was not started
            _wakeEvent.Set(); // Wake the thread so it sees _shutdown

            // However long the shutdown cycle takes: the caller frees next what the thread writes from and to (the staging buffers, the page cache). Given up
            // on after 10 s, a cycle that was only slow went on writing from freed memory, into a file the close then marked clean.
            var started = Stopwatch.GetTimestamp();
            while (_thread != null && !_thread.Join(ShutdownWaitStepForTest))
            {
                LogCheckpointShutdownWaiting((int)Stopwatch.GetElapsedTime(started).TotalSeconds, TotalPagesWritten);
            }

            _waveWriters?.Dispose();

            _wakeEvent.Dispose();
        }

        base.Dispose(disposing);
        _disposed = true;
    }
}
