// CS1591: this file declares public-accessibility types that live in the internal namespace (Phase 2b entanglement, see
// claude/research/PublicVsInternalApiClassification.md). They are excluded from the published API reference, so consumer-facing
// doc coverage is not enforced here.
#pragma warning disable 1591

using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Typhon.Profiler;

namespace Typhon.Engine.Internals;

/// <summary>Which pages a <see cref="PagedMMF.WritePagesForCheckpoint"/> call may write (CK-16).</summary>
internal enum CheckpointWriteFilter
{
    /// <summary>Every page: protected directory pages are hoisted to the front of the call.</summary>
    All,

    /// <summary>Protected directory pages only: the wave that leads a checkpoint pass, written by the checkpoint thread alone.</summary>
    ProtectedOnly,

    /// <summary>Plain pages only: the parallel waves, which must never run a protected page's file-wide fsync beside an unsettled plain write.</summary>
    PlainOnly,
}

[PublicAPI]
public partial class PagedMMF : ResourceNode, IMemoryResource
{
    // The minimum page-cache size in PAGES (× PageSize = MinimumCacheSize, the 8 MiB floor). Internal: the public cache-sizing
    // surface is byte-based (PagedMMFOptions.DatabaseCacheSize / TyphonOptions.PageCacheSize) — see the public *Bytes constants.
    // Raised 256→1024 (2→8 MiB): the old 2 MiB floor forced pathological eviction pressure (the seqlock slot-reuse stall) and
    // is smaller than any real working set; 8 MiB is the smallest sane default. A test that must stress eviction with a truly
    // tiny cache sets an explicit size under TestMode, which bypasses this floor.
    internal const int MinimumMemPageCount = 1024;

    /// <summary>
    /// Test-only: fill every page cache with <c>0xA5</c> the moment it is allocated. Set once per process, before any engine exists
    /// (the test assembly's warm-up does it), and never changed afterwards.
    /// </summary>
    /// <remarks>
    /// The cache block is not zeroed (PS-14): a page the engine does not read from disk is cleared when its slot is assigned, so the
    /// block's initial content is undefined. A fresh multi-MiB allocation nevertheless reads zero on every supported platform, which
    /// would hide any code that still relies on it. Poisoning makes "undefined" non-zero in every test engine, so such a dependency
    /// fails instead of passing by accident.
    /// </remarks>
    internal static bool PoisonCacheForProcess;

    #region Events

    internal event EventHandler CreatingEvent;
    internal event EventHandler LoadingEvent;

    /// <summary>
    /// Raised once at the end of <see cref="Dispose(bool)"/> (explicit disposal only). Lets observers run teardown that
    /// must outlive the engine — the profiler bootstrap finalizes the trace here, since this MMF is disposed after the
    /// <see cref="DatabaseEngine"/> so the engine's shutdown events are still buffered and can be drained.
    /// </summary>
    internal event EventHandler DisposingEvent;

    #endregion

    #region Constants

    internal const int PageHeaderSize           = 192;                                  // Base Header + Metadata
    internal const int PageBaseHeaderSize       = 64;
    internal const int PageMetadataSize         = 128;
    internal const int PageSize                 = 8192;                                 // Base Header + Metadata + RawData
    internal const int PageRawDataSize          = PageSize - PageHeaderSize;
    internal const int PageSizePow2             = 13;                                   // 2^( PageSizePow2 = PageSize
    internal const int ChunkStartAlignment      = 64;                                   // Cache line — ceiling for chunk-start alignment (see ChunkBasedSegment)
    // v4 (CK-05 C2, directory-only root): every logical segment's root page now holds ONLY its page directory (the full
    // 8000-byte raw-data area = 2000 entries), carrying no segment data — so the CK-05 twin protects only the immutable
    // directory, never live data. The occupancy genesis therefore reserves one extra page (the occupancy bitmap's first
    // data page) and segments always span >= 2 pages. v3 (segment-directory twins, occupancy reserve = Int3) and earlier
    // are refused — no backward compat.
    //
    // v5 (#629): every archetype is cluster-backed, so the on-disk shape changed in three ways that a v4 file cannot
    // satisfy. Archetypes that were FLAT now carry a cluster segment; their EntityMap records changed shape (flat
    // header 14 + Location[slot]*4 vs cluster 19 = header 14 + ClusterChunkId 4 + SlotIndex 1, then chain roots indexed
    // by VERSIONED ordinal); and secondary-index leaf VALUES changed meaning, from a CompRev chain root to a packed
    // ClusterLocation (clusterChunkId*64 + slotIndex). The four per-ComponentTable index segments are gone and the
    // three system tables shrank from FromInt4 to FromInt2.
    //
    // The bump is what makes the break HONEST. None of the above is self-describing: a v4 EntityMap record read as a
    // cluster record finds ClusterChunkId where Location[0] lived, and a v4 index leaf read as a ClusterLocation
    // resolves to a plausible-looking but wrong cluster slot. Both silently serve corrupt data rather than failing.
    // Pre-alpha means no migration is owed — it does NOT mean a stale file may open and answer wrongly.
    // 6: per-sector page verification (PageSectorFooter). A page that declares sector geometry stores a CRC32C + currency
    //    stamp per 512 B sector in the free tail of its metadata region, and its PageChecksum field becomes a CRC over that
    //    footer rather than over the whole page. A revision-5 reader would compute a whole-page checksum and report every
    //    such page as corrupt, so the bump is what turns a confusing false alarm into a clean "incompatible format" refusal.
    //
    // 8 (#872 step 13): the entity-level spatial index is gone, and a v7 file carries structures this build will never
    //    account for. Every component with a [SpatialIndex] field used to allocate up to three persisted
    //    StorageSegmentKind.Spatial segments — an R-Tree, a back-pointer segment, and a Layer-1 occupancy hashmap — plus a
    //    `spatial.<component>` bootstrap entry naming their root pages. Nothing allocates, reads or frees any of them now.
    //    Opened by this build, a v7 file's Spatial pages are allocated and owned by nothing: the page classifier cannot
    //    name them, the integrity checker cannot reach them, and they are never reclaimed. That is what the bump refuses.
    //
    //    CORRECTED. The first version of this note claimed the LEAF LAYOUT was the dangerous half — the R-Tree leaf
    //    entry did lose its 4-byte ComponentChunkId column (R2Df32 15 -> 17, R3Df32 11 -> 13), and the note asserted that
    //    the per-cell CLUSTER trees share that layout and "ARE written", so a v7 leaf read with v8 offsets would serve
    //    wrong clusters. They are NOT written: CellClusterTree is SpatialRTree<TransientStore> over a segment built by
    //    CreateTransientClusterSegment — heap-backed, no file I/O. After this step NO persisted structure uses the leaf
    //    layout at all, so that scenario is unreachable. The bump is still correct; the reason above is the real one. A
    //    wrong reason on a format gate is worse than none, because the next person to weigh a layout change weighs it
    //    against a hazard that does not exist.
    internal const int DatabaseFormatRevision   = 8;
    internal const ulong MinimumCacheSize       = MinimumMemPageCount * PageSize;                   // 8 MiB — the hard floor (see Validate)
    internal const long MaximumMemPageCount     = int.MaxValue;                                     // ≈16 TiB: slot indices are int. No other ceiling (#945)
    internal const ulong DefaultDatabaseCacheSize   = 256UL * 1024 * 1024;                          // 256 MiB — the shipped production default
    internal const ulong RecommendedMinimumCacheSize = 64UL * 1024 * 1024;                          // 64 MiB — warn below this (unless TestMode)
    internal const int WriteCachePageSize       = 1024 * 1024;

    #endregion

    #region Profiler async-completion wiring

    // Per-call state passed to the ContinueWith static handlers as a boxed struct. Boxing is the only allocation per tracked completion on top
    // of what ContinueWith itself already costs (the generated Task + continuation closure). We capture the begin-side SpanId + StartTimestamp
    // so the completion event can correlate back to the kickoff span and compute the full async duration as (completionTs - beginTs).
    private readonly record struct PageCacheWriteCompletionState(ulong SpanId, long BeginTs, int FilePageIndex);

    // Static delegates — one per completion kind. Cached in readonly static fields so ContinueWith doesn't allocate a delegate per call site;
    // only the state box is per-call. The `static` lambda modifier forbids captures, enforcing the "no closure" guarantee at compile time.
    private static readonly Action<Task, object> SWriteCompletionHandler = static (task, stateObj) =>
    {
        var state = (PageCacheWriteCompletionState)stateObj;
        TyphonEvent.EmitPageCacheDiskWriteCompleted(state.SpanId, state.BeginTs, state.FilePageIndex, Stopwatch.GetTimestamp());
        task.GetAwaiter().GetResult();   // re-throws the write's fault, as the read handler does, so the wrapper does not report it landed
    };

    #endregion

    #region Debug Info


    [ExcludeFromCodeCoverage]
    private void GetMemPageExtraInfo(out Metrics.MemPageExtraInfo res)
    {
        int free = 0;
        int allocating = 0;
        int idleCount = 0;
        int exclusiveCount = 0;
        int dirtyCount = 0;
        int lockedByThreadCount = 0;
        int pendingIOReadCount = 0;
        int epochProtectedCount = 0;
        int slotRefPageCount = 0;
        int minClockSweepCounter = int.MaxValue;
        int maxClockSweepCounter = int.MinValue;

        var minActive = EpochManager?.MinActiveEpoch ?? long.MaxValue;

        for (var i = 0; i < MemPagesCount; i++)
        {
            var pi = Slot(i);
            switch (pi.PageState)
            {
                case PageState.Free:
                case PageState.Reserved:
                    free++;
                    break;
                case PageState.Allocating:
                    allocating++;
                    break;
                case PageState.Idle:
                    idleCount++;
                    break;
                case PageState.Exclusive:
                    exclusiveCount++;
                    break;
            }
            if (HasWritebackDebt(i))
            {
                dirtyCount++;
            }
            if (pi.PageExclusiveLatch.LockedByThreadId != 0)
            {
                lockedByThreadCount++;
            }
            if (IsReadInFlight(i, pi))
            {
                pendingIOReadCount++;
            }
            if (pi.AccessEpoch >= minActive)
            {
                epochProtectedCount++;
            }
            if (pi.SlotRefCount > 0)
            {
                slotRefPageCount++;
            }
            if (pi.ClockSweepCounter < minClockSweepCounter)
            {
                minClockSweepCounter = pi.ClockSweepCounter;
            }
            if (pi.ClockSweepCounter > maxClockSweepCounter)
            {
                maxClockSweepCounter = pi.ClockSweepCounter;
            }
        }

        res = new Metrics.MemPageExtraInfo
        {
            FreeMemPageCount = free,
            AllocatingMemPageCount = allocating,
            IdleMemPageCount = idleCount,
            ExclusiveMemPageCount = exclusiveCount,
            DirtyPageCount = dirtyCount,
            LockedByThreadCount = lockedByThreadCount,
            PendingIOReadCount = pendingIOReadCount,
            MinClockSweepCounter = minClockSweepCounter,
            MaxClockSweepCounter = maxClockSweepCounter,
            BackpressureWaitCount = _metrics.BackpressureWaitCount,
            EpochProtectedPageCount = epochProtectedCount,
            SlotRefPageCount = slotRefPageCount
        };
    }

    private Metrics _metrics;

    internal Metrics GetMetrics() => _metrics;

    /// <summary>
    /// Produce a mutually-exclusive bucket classification of the page cache for the profiler's per-tick gauge snapshot.
    /// Called from <c>DagScheduler</c>'s end-of-tick hook when <c>TelemetryConfig.ProfilerGaugesActive</c> is <c>true</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Visits at most <see cref="GaugeScanBudget"/> slots per call (#1127, R3). A cache that fits the budget — every cache up to 2 GiB at the
    /// default — is scanned whole on each call, exactly as before. A larger one is split into budget-sized blocks and one block is re-scanned
    /// per call, round-robin; the snapshot sums every block's last scan, so it lags by up to one rotation. Blocks not yet scanned count as
    /// Free, which keeps the buckets summing to the total from the first call.
    /// </para>
    /// <para>
    /// Uses plain (non-volatile) reads on purpose — snapshots have sampling semantics and microsecond-scale staleness on concurrent state transitions is
    /// acceptable for visualization. Invariant that matters: every page contributes to exactly one of the four buckets, so the stacked-area viewer never
    /// double-counts. The epoch/IO overlay counts are tracked separately and may add on top of the bucket totals.
    /// </para>
    /// <para>
    /// Not thread-safe once the cache is split into blocks: the rotation state is unsynchronised, so two concurrent callers could read a block
    /// half-written and break the bucket sum. It has one caller, the scheduler's end-of-tick hook; keep it that way.
    /// </para>
    /// </remarks>
    internal PageCacheGaugeSnapshot GetGaugeSnapshot()
    {
        // Null once the store is disposed: a sample arriving after that sees an empty cache.
        var slots = _slots;
        if (slots == null)
        {
            return default;
        }

        var minActive = EpochManager?.MinActiveEpoch ?? long.MaxValue;
        var n = slots.Count;
        var budget = Math.Max(1, GaugeScanBudget);
        GaugeBlockCounts total;
        if (n <= budget)
        {
            total = ScanGaugeBlock(slots, 0, n, minActive);
        }
        else
        {
            var blocks = _gaugeBlocks;
            if (blocks == null || _gaugeBlockSize != budget)
            {
                blocks = new GaugeBlockCounts[(int)(((long)n + budget - 1) / budget)];
                for (var b = 0; b < blocks.Length; b++)
                {
                    blocks[b].Free = Math.Min(budget, n - b * budget);
                }
                _gaugeBlocks = blocks;
                _gaugeBlockSize = budget;
                _gaugeCursor = 0;
            }

            var cursor = _gaugeCursor;
            var start = cursor * budget;
            blocks[cursor] = ScanGaugeBlock(slots, start, (int)Math.Min((long)start + budget, n), minActive);
            _gaugeCursor = cursor + 1 == blocks.Length ? 0 : cursor + 1;

            total = default;
            for (var b = 0; b < blocks.Length; b++)
            {
                total.Free += blocks[b].Free;
                total.CleanUsed += blocks[b].CleanUsed;
                total.DirtyUsed += blocks[b].DirtyUsed;
                total.Exclusive += blocks[b].Exclusive;
                total.EpochProtected += blocks[b].EpochProtected;
                total.PendingIoReads += blocks[b].PendingIoReads;
            }
        }

        return new PageCacheGaugeSnapshot(n, total.Free, total.CleanUsed, total.DirtyUsed, total.Exclusive, total.EpochProtected, total.PendingIoReads);
    }

    /// <summary>Most slots one <see cref="GetGaugeSnapshot"/> call visits: 2 GiB of cache. A test may lower it.</summary>
    internal const int DefaultGaugeScanBudget = 262_144;

    /// <inheritdoc cref="DefaultGaugeScanBudget"/>
    internal int GaugeScanBudget = DefaultGaugeScanBudget;

    /// <summary>Slots <see cref="GetGaugeSnapshot"/> has visited. Test seam: count, don't time.</summary>
    internal long GaugeSlotVisits;

    private GaugeBlockCounts[] _gaugeBlocks;
    private int _gaugeBlockSize;
    private int _gaugeCursor;

    private struct GaugeBlockCounts
    {
        public int Free;
        public int CleanUsed;
        public int DirtyUsed;
        public int Exclusive;
        public int EpochProtected;
        public int PendingIoReads;
    }

    private GaugeBlockCounts ScanGaugeBlock(PageSlotTable slots, int start, int end, long minActive)
    {
        GaugeBlockCounts c = default;
        for (var i = start; i < end; i++)
        {
            var pi = slots[i];
            // Mutually-exclusive bucket classification — first match wins.
            switch (pi.PageState)
            {
                case PageState.Free:
                case PageState.Reserved:
                    c.Free++;
                    break;
                case PageState.Idle:
                    if (HasDebt(pi))
                    {
                        c.DirtyUsed++;
                    }
                    else
                    {
                        c.CleanUsed++;
                    }
                    break;
                case PageState.Exclusive:
                case PageState.Allocating:
                    c.Exclusive++;
                    break;
            }

            // Overlay counts — independent of bucket, so a dirty page may also be epoch-protected.
            if (pi.AccessEpoch >= minActive)
            {
                c.EpochProtected++;
            }
            if (IsReadInFlight(i, pi))
            {
                c.PendingIoReads++;
            }
        }

        GaugeSlotVisits += end - start;
        return c;
    }

    #endregion

    internal enum PageState : ushort
    {
        Free         = 0,   // The page is free, yet to be allocated.
        Allocating   = 1,   // The page is being allocating by a call to AllocateMemoryPage.
        Idle         = 2,   // The page is allocated but idle. Protected from eviction by epoch tag and/or DirtyCounter > 0.
        Exclusive    = 4,   // The page is allocated and accessed exclusively by a given thread via PageExclusiveLatch.
        Reserved     = 8,   // Free, but kept for an allocation that would wait with its epoch pinned (PS-24): no sweep takes it.
    }

    protected readonly PagedMMFOptions Options;
    protected readonly ILogger<PagedMMF> Logger;

    /// <summary>The database bundle directory (<c>{name}.typhon</c>). The <c>data</c> file, <c>db.lock</c>, and <c>wal/</c> live inside it.</summary>
    internal string BundleDirectory => Options.BundleDirectory;

    /// <summary>The data file's full path, inside <see cref="BundleDirectory"/>.</summary>
    internal string DataFilePath => Options.BuildDatabasePathFileName();

    /// <summary>Whether this instance runs in test mode (no fsync; see <see cref="PagedMMFOptions.TestMode"/>).</summary>
    internal bool IsTestMode => Options.TestMode;

    /// <summary>The database's name — the bundle directory's stem, without the <c>.typhon</c> suffix. Recorded in profiling captures so a trace can say which
    /// database it ran against in terms a human recognises (#614, D-2).</summary>
    internal string DatabaseName => Options.DatabaseName;
    
    private protected readonly LargePinnedMemoryBlock MemPages;
    private unsafe byte* _memPagesAddr;

    // The cache as 1 GiB windows (PageCacheAddressing), for the two async I/O paths: their Memory<byte> cannot address past 2 GiB from one base.
    // Built once at open, immutable, nulled at dispose.
    private PageCacheWindow[] _windows;

    protected readonly int MemPagesCount;
    private CacheLinePaddedInt _clockSweepCurrentIndex;

    /// <summary>Every slot's state record. Null once disposed; the callers that may arrive after that check it (see <see cref="PageSlotTable"/>).</summary>
    private PageSlotTable _slots;

    /// <summary>
    /// Read tasks of slots whose disk read is in flight, or completed and not yet observed. Keyed by memory page index; sized by the reads in
    /// flight, not by the cache (#1127). <see cref="PageInfo.ReadPending"/> says whether a slot may have an entry, so a hit never looks here.
    /// </summary>
    private readonly ConcurrentDictionary<int, Task<int>> _readTasks = new();

    /// <summary>
    /// PS-16: one bit per slot, set whenever the slot owes a writeback. Writers set it after bumping the slot's generation; a discharge clears it
    /// and re-checks. A superset hint — a bit may outlive its debt for a while, never the reverse — so the checkpoint can enumerate dirty slots
    /// without visiting every slot.
    /// </summary>
    private long[] _debtBits;

    /// <summary>
    /// Number of set bits in <see cref="_debtBits"/>, moved only on transitions observed through Interlocked's returned word. Exact at quiescence;
    /// may dip below the true count, even below zero, for an instant while a writer and a discharge cross.
    /// </summary>
    private CacheLinePaddedInt _debtPageCount;

    /// <summary>The slot record of a memory page. Throws on an index outside the cache, and after dispose.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private PageInfo Slot(int memPageIndex) => _slots[memPageIndex];

    private SafeFileHandle _fileHandle;

    /// <summary>
    /// A second, synchronous, read-only handle on the data file, for the miss path's synchronous read (<see cref="ReadRecordedPage"/>). The main handle
    /// is overlapped: a synchronous read through it goes through RandomAccess.ReadSyncUsingAsyncHandle, an OS event created per call — 11.4-12.0 µs per
    /// 8 KiB read of an OS-cached page against 6.1 µs through this one (7 GB SWG file, 200k random reads, Windows). Same file, same system cache.
    /// </summary>
    private SafeFileHandle _readHandle;

    private SafeFileHandle OpenReadHandle(string filePathName)
        => File.OpenHandle(filePathName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.None);
    private long _fileSize;

    // BKP-01: created with the instance, so they exist before the constructor's first write (genesis writes from CreateFile). The map reference is
    // swapped and the hook installed only under the gate held exclusive; writers read both inside the gate held shared.
    private readonly DataFileWriteGate _writeGate = new();
    private PageChangeMap _changeMap = new();
    private IDataFileWriteHook _writeHook;

    /// <summary>The data-file write gate (BKP-01).</summary>
    internal DataFileWriteGate WriteGate => _writeGate;

    /// <summary>The live change map: every page written since this instance was created or since the last backup's freeze (BKP-01).</summary>
    internal PageChangeMap ChangeMap => Volatile.Read(ref _changeMap);

    /// <summary>Test hook: invoked with <c>(firstPage, count)</c> inside the write gate, after the change-map update, before each data-file write is
    /// issued. Null in production.</summary>
    internal Action<int, int> DataFileWriteProbe { get; set; }

    /// <summary>
    /// Takes the write gate exclusive: waits for the data-file writes in flight, holds new ones back. <c>false</c> after
    /// <paramref name="acquireTimeout"/>, the gate reopened. The caller must not hold the gate shared, nor any lock a writer may wait on.
    /// </summary>
    internal bool TryEnterWriteGateExclusive(TimeSpan acquireTimeout) => _writeGate.TryEnterExclusive(acquireTimeout);

    /// <summary>Releases the write gate taken by <see cref="TryEnterWriteGateExclusive"/>; everything stored before it is visible to later writers.</summary>
    internal void ExitWriteGateExclusive() => _writeGate.ExitExclusive();

    /// <summary>Replaces the live change map with <paramref name="fresh"/> and returns the one it replaces. Only under the write gate held exclusive.</summary>
    internal PageChangeMap SwapChangeMap(PageChangeMap fresh)
    {
        Debug.Assert(_writeGate.IsExclusiveHeldByCurrentThread, "the change map is swapped only under the exclusive write gate");
        var old = _changeMap;
        Volatile.Write(ref _changeMap, fresh);
        return old;
    }

    /// <summary>Installs (or, with null, removes) the copy-before-write hook. Only under the write gate held exclusive.</summary>
    internal void InstallWriteHook(IDataFileWriteHook hook)
    {
        Debug.Assert(_writeGate.IsExclusiveHeldByCurrentThread, "the write hook is installed only under the exclusive write gate");
        Volatile.Write(ref _writeHook, hook);
    }

    /// <summary>
    /// The data file's physical length. Read under the exclusive write gate it is stable and exact: no write is in flight, while the tracked
    /// <see cref="FileSize"/> lags an async batch until its fsync.
    /// </summary>
    internal long DataFileLengthUnderGate()
    {
        Debug.Assert(_writeGate.IsExclusiveHeldByCurrentThread, "the physical length is read under the exclusive write gate");
        return RandomAccess.GetLength(_fileHandle);
    }

    /// <summary>
    /// A second, synchronous, read-only handle on the data file, for a reader of its own (an online backup). This instance's handle is overlapped, and
    /// a synchronous read through it allocates on Windows. Reads through both see the same file: neither bypasses the system cache.
    /// </summary>
    internal SafeFileHandle OpenDataFileReader()
        => File.OpenHandle(DataFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.None);

    private string _lockFilePath;
    private readonly IPageCacheBackpressureStrategy _backpressureStrategy;

    /// <summary>
    /// Callback invoked when page cache backpressure is detected.
    /// Set by <see cref="DatabaseEngine"/> to trigger <see cref="CheckpointManager.ForceCheckpoint"/> so dirty pages are flushed immediately instead of
    /// waiting for the timer-based checkpoint cycle.
    /// </summary>
    internal Action OnBackpressure { get; set; }

    // ── Test-only crash-recovery fault injection (P1.5 crash sweep). Null in production → zero overhead (one predictable branch). ──
    // The interceptors RECORD (and may throw to abort mid-cycle); they do NOT replace the real I/O — reads and _fileSize stay real, so a
    // reopened engine recovers through the genuine path. ChaosPageIO wires these, then damages specific pages in the real file post-crash.

    /// <summary>Test hook: invoked with the file page index at the START of every physical page write (checkpoint / direct / async). May throw to simulate a
    /// crash mid-write; otherwise the real <c>RandomAccess.Write</c> proceeds. Null in production.</summary>
    internal Action<int> PageWriteInterceptor { get; set; }

    /// <summary>Test hook (PS-15): invoked on a cache miss with the file page index just before the claimed slot is published in the page directory.
    /// Null in production.</summary>
    internal Action<int> MissBeforePublishProbe { get; set; }

    /// <summary>Test hook (PS-15): invoked by a slot's owner right after publishing it, before preparing it. Null in production.</summary>
    internal Action<int> MissAfterPublishProbe { get; set; }

    /// <summary>Test hook (PS-15): invoked by a slot's owner right after starting the disk read, before handing it to the slot. Null in production.</summary>
    internal Action<int> MissBeforeReadProbe { get; set; }

    /// <summary>Test hook (PS-15): invoked when a requester starts waiting on a slot that is not ready yet. Null in production.</summary>
    internal Action<int> SlotNotReadyWaitProbe { get; set; }

    /// <summary>Test hook (PS-15, #1201): invoked with the memory page index when a reclaim's unlocked first pass has found the slot a candidate, before
    /// it takes the slot's lock — the window in which another thread can claim the slot. Null in production.</summary>
    internal Action<int> ReclaimBeforeLockProbe { get; set; }

    /// <summary>Test hook (PS-15, #1201): invoked with the memory page index when a reclaim, under the slot's lock, has withdrawn its "ready" and fenced,
    /// before it re-checks the slot's protections. Null in production.</summary>
    internal Action<int> ReclaimReadyWithdrawnProbe { get; set; }

    /// <summary>Whether a slot is marked ready (PS-15). Test seam.</summary>
    internal bool IsSlotReadyForTests(int memPageIndex) => Volatile.Read(ref Slot(memPageIndex).SlotReady);

    /// <summary>Test hook (#1127): replaces the task recorded for a slot's read, given the file page index — for instance with one that fails
    /// once the real read has landed. Null in production.</summary>
    internal Func<int, Task<int>, Task<int>> RecordedReadInterceptor { get; set; }

    /// <summary>Test hook (PS-16): invoked with the memory page index when a discharge has found a slot owing nothing and is about to clear its
    /// debt bit — the window a writer can race into. Null in production.</summary>
    internal Action<int> DebtSettleProbe { get; set; }

    /// <summary>Test hook (PS-16): invoked with the memory page index after a discharge has cleared a slot's debt bit and before it re-checks the
    /// generations. Null in production.</summary>
    internal Action<int> DebtReCheckProbe { get; set; }

    /// <summary>Test hook: invoked at each <see cref="FlushToDisk"/> fsync barrier (records the durability boundary for crash simulation). Null in production.</summary>
    internal Action FlushToDiskInterceptor { get; set; }

    /// <summary>
    /// Count of protected pages (CK-05) persisted by the CHECKPOINT write pass (<see cref="WritePagesForCheckpoint"/>) since process start.
    /// </summary>
    /// <remarks>
    /// Scoped to the checkpoint path on purpose. <see cref="SavePages"/> persists protected pages too and runs asynchronously, so a counter spanning both is
    /// unattributable — a background save overlapping a pass inflates it with persists the pass never performed. Only one checkpoint write pass runs at a time.
    /// </remarks>
    internal long CheckpointProtectedPagePersistCount;

    /// <summary>
    /// CK-02 violation counter: times a protected page was persisted AFTER a plain data page had already been written within the same checkpoint write pass.
    /// Must always be zero.
    /// </summary>
    /// <remarks>
    /// A protected persist ends in a FILE-WIDE fsync. Occurring after a plain write in the same pass, it makes that page durable while the cycle's flush2 barrier
    /// has not yet run — so a commit whose WAL record is still in the ring buffer can reach the data file (#585). The ordering is enforced by hoisting protected
    /// pages to the front of the batch; this counts any escape.
    /// <para>
    /// Recorded here rather than reconstructed by a test, because ordering cannot be observed from outside: <see cref="PageWriteInterceptor"/> fires on the
    /// direct and async structural write paths as well, so a concurrent <see cref="SavePages"/> is indistinguishable from this pass's own writes. Evaluating the
    /// invariant where both events are already in scope is both exact and immune to that interference — one predictable branch per page, against a page write.
    /// </para>
    /// </remarks>
    internal long CheckpointProtectedAfterPlainWriteCount;

    /// <summary>Stable identifier of the backing file path (hash of the path string), recorded on Storage:FileHandle events.</summary>
    private int _filePathId;

    /// <summary>
    /// Atomically advances <see cref="_fileSize"/> to at least <paramref name="newSize"/>.
    /// No-op if the tracked size is already &gt;= <paramref name="newSize"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void TrackFileGrowth(long newSize)
    {
        long oldSize;
        do
        {
            oldSize = _fileSize;
            if (newSize <= oldSize)
            {
                return;
            }
        } while (Interlocked.CompareExchange(ref _fileSize, newSize, oldSize) != oldSize);
    }

    /// <summary>
    /// Current backing-file size in bytes (last value tracked by <see cref="TrackFileGrowth"/>). Read by the per-tick gauge collector;
    /// no synchronization needed because <see cref="long"/> reads are atomic on x64.
    /// </summary>
    public long FileSize => _fileSize;

    // The page directory: file page -> slot (#1136, PS-17). Native, no managed node per page. Nulled at dispose; late diagnostics check it.
    private PageDirectory _directory;
    public EpochManager EpochManager { get; private set; }

    // CRC verification mode — defaults to RecoveryOnly to avoid on-load checks during recovery itself.
    // Set to OnLoad after recovery completes via SetPageChecksumVerification().
    private PageChecksumVerification _pageChecksumVerification = PageChecksumVerification.RecoveryOnly;

    /// <summary>
    /// Sets the page CRC verification mode. Called by <see cref="DatabaseEngine"/> after recovery completes
    /// to enable on-load verification during normal operation.
    /// </summary>
    internal void SetPageChecksumVerification(PageChecksumVerification mode) => _pageChecksumVerification = mode;

    /// <summary>File pages whose CRC failed while in <see cref="PageChecksumVerification.RecoverySuspect"/> mode — recorded instead of repaired/thrown so the
    /// engine's post-apply resolution can classify each (derived → rebuilt, orphaned primary → healed, live primary → loud-fail RB-04). Concurrent because page
    /// loads may run on the background checkpoint/IO threads during recovery.</summary>
    private readonly ConcurrentDictionary<int, byte> _suspectPages = new();

    /// <summary>
    /// Whether <paramref name="filePageIndex"/> failed its CRC when it was loaded in <see cref="PageChecksumVerification.RecoverySuspect"/> mode: its bytes are
    /// not to be trusted by anything that reads them before the suspects are resolved — the crash rebuild's snapshot of a structure it is about to discard
    /// included. A page counts once loaded, so ask after reading it.
    /// </summary>
    internal bool IsSuspectPage(int filePageIndex) => _suspectPages.ContainsKey(filePageIndex);

    /// <summary>Whether any page failed its checksum and awaits the suspect resolution (RB-04).</summary>
    internal bool HasSuspectPages => !_suspectPages.IsEmpty;

    private bool _suspectsResolved;

    /// <summary>
    /// <paramref name="memPageIndices"/> without the pages that failed their checksum and await the suspect resolution (RB-04) — until it ran
    /// (<see cref="DrainSuspectPages"/>); after it, every page as given.
    /// </summary>
    internal int[] WithoutSuspectPages(int[] memPageIndices)
    {
        if (Volatile.Read(ref _suspectsResolved) || _suspectPages.IsEmpty)
        {
            return memPageIndices;
        }

        var kept = 0;
        var copy = memPageIndices;
        for (var i = 0; i < memPageIndices.Length; i++)
        {
            if (IsSuspectPage(GetFilePageIndex(memPageIndices[i])))
            {
                if (ReferenceEquals(copy, memPageIndices))
                {
                    copy = (int[])memPageIndices.Clone();
                }

                continue;
            }

            copy[kept++] = memPageIndices[i];
        }

        return kept == memPageIndices.Length ? memPageIndices : copy[..kept];
    }

    /// <summary>A suspect page rewritten whole — a crash open's completion of a torn grow initialized it: nothing of its torn bytes is left to resolve.</summary>
    internal void ClearSuspectPage(int filePageIndex) => _suspectPages.TryRemove(filePageIndex, out _);

    /// <summary>Returns the recorded suspect file pages and clears the set. Called once by recovery after apply+scrub+rebuild to resolve them (heal or loud-fail).</summary>
    internal int[] DrainSuspectPages()
    {
        // From here no page is held back from a write as suspect: one recorded after the resolution is judged by no one, and held back for the
        // session it was skipped by the close's flush too — a clean marker over a page that never reached the disk (review of #1304).
        Volatile.Write(ref _suspectsResolved, true);
        if (_suspectPages.IsEmpty)
        {
            return Array.Empty<int>();
        }

        var keys = new int[_suspectPages.Count];
        _suspectPages.Keys.CopyTo(keys, 0);
        _suspectPages.Clear();
        return keys;
    }

    unsafe internal PagedMMF(IMemoryAllocator memoryAllocator, EpochManager epochManager, PagedMMFOptions options, IResource parent, string resourceName,
        ILogger<PagedMMF> logger) : base(resourceName, ResourceType.File, ValidatedParent(parent, () =>
        {
            if (!options.Validate(true, out var errors))
            {
                throw new ArgumentException("Invalid PagedMMF options", nameof(options), new AggregateException(errors));
            }

            // A Typhon database is a "{name}.typhon" DIRECTORY. If a FILE occupies that path it is a legacy or foreign artifact (the old 0-byte Workbench
            // marker, or a stray/pre-bundle file) — reject with a clear, typed error instead of letting the Directory.CreateDirectory (further down) throw an
            // opaque IOException. Checked before registering and before any resource (the pinned page cache, the lock file) is acquired, so the throw
            // leaks nothing (#1774) and propagates unwrapped (the try's catch below rewraps every exception). Removal/migration is the caller's call — we
            // never silently delete on the open path (the file may hold a real legacy database).
            if (File.Exists(options.BundleDirectory))
            {
                throw new StorageException(
                    TyphonErrorCode.InvalidDatabaseBundle,
                    $"Cannot open Typhon database: a file exists at the bundle path '{options.BundleDirectory}', but a Typhon " +
                    $"database must be a '{options.DatabaseName}.typhon' directory. This looks like a legacy or foreign artifact " +
                    "(e.g. a pre-bundle data file or the old Workbench marker) — remove or migrate it, then retry.");
            }

            // Here too, before the page cache is allocated, a yieldable holder is asked to leave or anything is written; decided for good under the lock.
            RefuseByOpenMode(options);
        }))
    {
        EpochManager = epochManager;
        Options = options;
        Logger = logger;

        // Create the cache of the page, pin it and keeps its address
        var cacheSize = Options.DatabaseCacheSize;

        // Guidance: a small page cache risks PageCacheBackpressureTimeout when a transaction's working set exceeds it. With a
        // 256 MiB default this only fires when a size was explicitly set below the recommended floor. Suppressed in TestMode
        // (unit tests deliberately run a minimal cache to stress eviction).
        if (!Options.TestMode && cacheSize < RecommendedMinimumCacheSize)
        {
            LogSmallPageCache(Logger, cacheSize / (1024UL * 1024UL), RecommendedMinimumCacheSize / (1024UL * 1024UL));
        }

        // Not zeroed (PS-14): a page that is not read from disk is cleared when its slot is assigned, so nothing depends on the
        // block's initial content, and a whole-block clear would make every page resident at startup.
        // The slot records: zeroed memory is a table of free slots (R4, #1127), nothing to initialise. The page directory chains through them
        // (#1136). The host's refusal of any of the three blocks is one named startup error giving the whole footprint (#945).
        MemPagesCount = (int)(cacheSize >> PageSizePow2);
        var pageCount = MemPagesCount;
        try
        {
            MemPages = AllocateCacheBlock(memoryAllocator, this, cacheSize);
            _slots = new PageSlotTable(memoryAllocator, this, pageCount);
            _directory = new PageDirectory(memoryAllocator, this, _slots);
            AllocateCaptureFence(memoryAllocator, pageCount);
        }
        catch (OutOfMemoryException e)
        {
            // Registered already: the half-built node and whichever blocks it did get go now, or they stay in the tree for good (#1774).
            Dispose();
            throw CacheAllocationFailed(cacheSize, e);
        }

        _memPagesAddr = MemPages.DataAsPointer;
        InitSlotReserve();
        if (PoisonCacheForProcess)
        {
            NativeMemory.Fill(_memPagesAddr, (nuint)cacheSize, 0xA5);
        }

        if (EvictionGuardDepthForProcess > 0)
        {
            _evictionGuard = new EvictionGuard(_memPagesAddr, pageCount, EvictionGuardDepthForProcess);
        }

        _windows = PageCacheWindow.Build(_memPagesAddr, pageCount);
        _debtBits = new long[(int)(((long)pageCount + 63) >> 6)];
        _clockSweepCurrentIndex.Value = 0;
        InitProbation(pageCount);

        _metrics = new Metrics (this, MemPagesCount);
        _backpressureStrategy = options.BackpressureStrategyFactory();

        try
        {
            // The database is a bundle directory ({name}.typhon) — ensure it exists before the lock + data files that live inside it. Idempotent: a no-op when
            // reopening an existing bundle.
            if (Options.OpenMode != DatabaseOpenMode.OpenExisting)
            {
                Directory.CreateDirectory(Options.BundleDirectory);
            }

            // Acquire advisory lock file before opening the database
            _lockFilePath = BuildLockFilePath();
            AcquireLockFile();

            // Init or load the file
            IsDatabaseFileCreating = RefuseByOpenMode(Options);
            if (IsDatabaseFileCreating)
            {
                CreateFile();
            }
            else
            {
                LoadFile();
            }
            Logger.LogInformation("Virtual Disk Manager service initialized successfully");
        }
        catch (DatabaseLockedException)
        {
            // Lock violation — propagate without wrapping for clear diagnostics. Disposed as every other failure here is: releasing the lock alone left the
            // node and its page cache in the tree, and a retry once the other holder closed registered beside it (#1774). Dispose releases the lock too.
            Dispose();
            throw;
        }
        catch (TyphonException e)
        {
            // Already says what went wrong, by code: wrapping it would leave a host nothing to switch on (#1821).
            LogOpenRefused(Logger, Options.BundleDirectory, e.Message);
            Dispose();
            throw;
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Virtual Disk Manager service initialization failed");
            Dispose();

            // Say what went wrong, not merely that something did. "Virtual Disk Manager initialization error, check
            // inner exception" named neither cause nor fix, and it referred the reader to an inner exception that every
            // caller then dropped: Spectre.Console prints `Error: {ex.Message}` and stops, the Workbench renders the
            // message into a toast, and the top-level shell handler only unwraps under #if DEBUG. So the one actionable
            // sentence — "Database name mismatch: expected 'broken', found 'world'" — reached nobody. It has misdirected
            // twice now (the other was a Win32Exception out of the liveness probe, #621), which is once more than a
            // wrapper that adds no information deserves. The inner exception is still attached for the stack trace.
            throw new Exception($"Cannot open the database at '{Options.BundleDirectory}': {e.Message}", e);
        }
    }

    /// <summary>
    /// Applies <see cref="PagedMMFOptions.OpenMode"/> to what is at the bundle path: returns whether the data file is to be created, or throws. Writes nothing.
    /// </summary>
    private static bool RefuseByOpenMode(PagedMMFOptions options)
    {
        var bundle = options.BundleDirectory;
        if (!File.Exists(options.BuildDatabasePathFileName()))
        {
            // Read before the data file is looked for again: a creator writes data first, so leftovers seen beside a data file are its own.
            var refusal = FindLeftoversRefusal(options);
            if (!File.Exists(options.BuildDatabasePathFileName()))
            {
                if (refusal != null)
                {
                    throw new StorageException(TyphonErrorCode.InvalidDatabaseBundle, refusal);
                }

                if (options.OpenMode == DatabaseOpenMode.OpenExisting)
                {
                    throw new StorageException(TyphonErrorCode.DatabaseNotFound, Directory.Exists(bundle)
                        ? $"'{bundle}' holds no data file: there is no database to open."
                        : $"There is no database at '{bundle}'.");
                }

                return true;
            }
        }

        if (options.OpenMode == DatabaseOpenMode.CreateNew)
        {
            throw DatabaseAlreadyExists(bundle);
        }

        return false;
    }

    private static StorageException DatabaseAlreadyExists(string bundle) =>
        new(TyphonErrorCode.DatabaseAlreadyExists, $"Cannot create a new database at '{bundle}': one is already there.");

    /// <summary>Why what lies in a bundle without a data file forbids creating one (OPEN-01); <c>null</c> when nothing does.</summary>
    private static string FindLeftoversRefusal(PagedMMFOptions options)
    {
        var bundle = options.BundleDirectory;

        // A restore that lost its image: an empty database in its place would be served under the restored name (BKP-05).
        if (File.Exists(Path.Combine(bundle, RestoreMarker.FileName)))
        {
            return $"'{bundle}' holds a restore marker but no data file: the restore that wrote it is incomplete. Restore the point again instead of creating "
                   + "an empty database here.";
        }

        // A creation writes the data file first, so a recovery log without one is a database that lost it. An empty one in its place would be served as the
        // database, and its log would be deleted or adopted.
        if (options.LogFiles.FindOrphanRefusal(bundle) is { } orphan)
        {
            return orphan;
        }

        if (options.OpenMode == DatabaseOpenMode.CreateNew && Directory.Exists(bundle))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(bundle))
            {
                if (!DatabaseLockFile.IsLockArtifact(Path.GetFileName(entry)))
                {
                    return $"Cannot create a new database at '{bundle}': it holds '{entry}' and no data file. Move or delete what is there first.";
                }
            }
        }

        return null;
    }

    /// <summary>Whether this instance created the data file under <see cref="DatabaseOpenMode.CreateNew"/> and its open has not succeeded yet.</summary>
    private bool _discardOnDispose;

    /// <summary>The open that created this database succeeded: from here on it is kept whatever happens.</summary>
    internal void KeepCreatedDatabase() => _discardOnDispose = false;

    /// <summary>
    /// A step after the engine's construction (a registration, a seed) failed: a database this instance created under <see cref="DatabaseOpenMode.CreateNew"/>
    /// is removed when it closes, so that the same <c>CreateNew</c> can be tried again. No effect on any other.
    /// </summary>
    internal void DiscardCreatedDatabase() => _discardOnDispose = IsDatabaseFileCreating && Options.OpenMode == DatabaseOpenMode.CreateNew;

    /// <summary>
    /// Removes what a failed <see cref="DatabaseOpenMode.CreateNew"/> wrote, under its lock: the bundle held nothing else when it started. The WAL directory
    /// goes first, in one rename, so a failure leaves the bundle whole. Segments in a WAL directory outside the bundle may be another database's: with any
    /// there, everything is kept.
    /// </summary>
    private void DiscardCreation()
    {
        var bundle = Options.BundleDirectory;
        try
        {
            if (Options.LogFiles.HasExternalSegments)
            {
                LogFailedCreationKept(Logger, bundle, "its WAL directory lies outside the bundle and holds segments");
                return;
            }

            var setAside = Options.LogFiles.SetAside(bundle);
            File.Delete(Options.BuildDatabasePathFileName());
            File.Delete(Path.Combine(bundle, ChunkSummaryFile.FileName));
            File.Delete(BackupStateFile.PathIn(bundle));
            if (Directory.Exists(setAside))
            {
                Directory.Delete(setAside, recursive: true);
            }

            LogFailedCreationDiscarded(Logger, bundle);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogFailedCreationKept(Logger, bundle, e.Message);
        }
    }

    public void DeleteDatabaseFile()
    {
        var fi = new FileInfo(Options.BuildDatabasePathFileName());
        if (fi.Exists)
        {
            fi.Delete();
        }
    }

    #region Lock File

    private string BuildLockFilePath() => DatabaseLockFile.PathFor(Options.BundleDirectory);

    /// <summary>What THIS instance wrote to the advisory lock file, or <c>null</c>. Gates <see cref="ReleaseLockFile"/> so a rejected open never deletes the
    /// lock belonging to the live holder that rejected it.</summary>
    private DatabaseLockFile.LockInfo? _ownedLock;

    /// <summary>How often to re-check while waiting for a yieldable holder to let go.</summary>
    private static readonly TimeSpan HandoffPollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Takes the advisory lock, waiting briefly for a <i>yieldable</i> incumbent to release it (#621).
    /// </summary>
    /// <remarks>
    /// <para>The file is created atomically (<see cref="DatabaseLockFile.TryAcquireForEngine"/>), so of two
    /// openers one holds it: written after an existence check, the loser overwrote the winner's lock and then deleted it as its own (#1821).</para>
    /// <para>Outcomes for an existing lock:</para>
    /// <list type="bullet">
    /// <item><b>Dead PID</b> — stale, removed, we proceed.</item>
    /// <item><b>Unreadable</b> — perhaps being written: waited on until it is older than <see cref="DatabaseLockFile.UnreadableLockGrace"/>, then corrupt
    /// and removed.</item>
    /// <item><b>Neither</b> (the file can be neither created nor read) — the open is refused; it never goes on without the lock.</item>
    /// <item><b>Live and not yieldable</b> — <see cref="DatabaseLockedException"/>, immediately. This is every ordinary
    /// application-versus-application collision, and it behaves exactly as it did before this protocol existed.</item>
    /// <item><b>Live and yieldable</b> — publish a claim and wait up to <see cref="PagedMMFOptions.LockHandoffTimeout"/>.</item>
    /// </list>
    /// <para>The claim is written once and deleted by <b>this</b> process after acquiring, never by the holder. That is
    /// what lets the request file mean "a claim is in flight": a holder that has released must not race back in during
    /// the window between its own release and the claimant's acquisition, and the request's presence is how it knows.</para>
    /// </remarks>
    private void AcquireLockFile()
    {
        var bundle = Options.BundleDirectory;
        var handoffDeadline = (DateTimeOffset?)null;
        var claimPublished = false;
        var profilerEndpoint = ResolveAdvertisedProfilerEndpoint();

        if (DatabaseLockFile.TryReadLock(bundle, out var previous) && !DatabaseLockFile.IsOwnerLive(previous))
        {
            LogStaleLock(Logger, previous.Pid, previous.StartedAt);
        }

        try
        {
            var unnamed = Stopwatch.StartNew();
            DatabaseLockFile.LockInfo info;
            while (!DatabaseLockFile.TryAcquireForEngine(bundle, Options.YieldableLock, profilerEndpoint, out info))
            {
                if (DatabaseLockFile.IsOwnerLive(info))
                {
                    WaitForYieldableHolderOrThrow(info, ref handoffDeadline, ref claimPublished);
                    unnamed.Restart();
                }
                else if (unnamed.Elapsed > Options.LockContentionLimit)
                {
                    // Never opened without it: on Linux nothing else keeps a second engine out (#1424).
                    throw new StorageException(TyphonErrorCode.DatabaseLocked,
                        $"Cannot open '{bundle}': its lock file '{_lockFilePath}' could be neither created nor read for {Options.LockContentionLimit.TotalSeconds:0.#} s. "
                        + "Check the access rights on the directory; if no process uses the database, delete the file.");
                }

                Thread.Sleep(HandoffPollInterval);
            }

            _ownedLock = info;
        }
        finally
        {
            if (claimPublished)
            {
                // Ours to retire, and only now: while it existed the holder knew not to re-acquire into the gap.
                DatabaseLockFile.DeleteRequest(bundle);
            }
        }
    }

    /// <summary>
    /// The lock has a live holder: returns when the caller should wait and try again, throws <see cref="DatabaseLockedException"/> when it never will be free.
    /// </summary>
    private void WaitForYieldableHolderOrThrow(in DatabaseLockFile.LockInfo info, ref DateTimeOffset? handoffDeadline, ref bool claimPublished)
    {
        var owner = Options.BuildDatabasePathFileName();

        // A remote holder's PID is unverifiable, so it is treated as live and — since we cannot ask it to yield either — never eligible for handoff.
        var isRemote = !string.Equals(info.MachineName, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
        if (isRemote || !info.Yieldable || Options.LockHandoffTimeout <= TimeSpan.Zero)
        {
            ThrowHelper.ThrowDatabaseLocked(owner, info.Pid, info.MachineName, info.StartedAt);
        }

        if (handoffDeadline is null)
        {
            handoffDeadline = DateTimeOffset.UtcNow + Options.LockHandoffTimeout;
            DatabaseLockFile.WriteRequest(Options.BundleDirectory);
            claimPublished = true;
            LogReleaseRequested(Logger, info.Pid, (int)Options.LockHandoffTimeout.TotalMilliseconds);
        }
        else if (DateTimeOffset.UtcNow > handoffDeadline)
        {
            // The holder advertised yieldable and did not deliver — hung, or an older build that writes the flag without
            // honouring it. Say so: "locked" alone would send the user hunting for a process that believes it cooperated.
            throw new DatabaseLockedException(owner, info.Pid, info.MachineName, info.StartedAt,
                new TimeoutException(
                    $"PID {info.Pid} advertised that it would yield the database but did not release it within "
                    + $"{(int)Options.LockHandoffTimeout.TotalMilliseconds} ms."));
        }
    }

    /// <summary>
    /// Deletes the advisory lock file — but ONLY the one this instance created.
    ///
    /// <para>The ownership check is load-bearing, not defensive tidiness. A rejected open (the database is held by a live
    /// process) reaches this through the <see cref="DatabaseLockedException"/> handler in the constructor, having never
    /// written a lock of its own — it found somebody else's. Deleting it there stripped the LIVE holder's advisory lock, so
    /// the very collision the lock exists to report destroyed the evidence of itself: subsequent openers saw an unlocked
    /// database and fell through to the OS sharing violation with no idea who held it.</para>
    /// </summary>
    /// <summary>
    /// The <c>host:port</c> this process's live profiler can be reached at, for the lock file to advertise, or
    /// <c>null</c> when no live port is configured.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Lets an observer that has the database — the Workbench opening a bundle its holder is using — discover where to
    /// watch it, without the user retyping an endpoint they never chose. Read from the resolved launch config, which
    /// <see cref="TelemetryConfig"/> settles at class load from <c>typhon.telemetry.json</c> plus environment.
    /// </para>
    /// <para>
    /// <b>Intent, not liveness.</b> The lock is written when the database opens, which can precede the TCP listener
    /// binding; a host that overrides the port in code after this point is also not reflected. Consumers treat a refused
    /// connect as "not watchable right now", so the failure mode of being early or wrong is a retry, not a lie that
    /// matters.
    /// </para>
    /// </remarks>
    private static string ResolveAdvertisedProfilerEndpoint()
    {
        var port = TelemetryConfig.ProfilerLaunch?.LivePort ?? -1;
        return port >= 0 ? $"localhost:{port}" : null;
    }

    private void ReleaseLockFile()
    {
        if (_ownedLock is not { } owned)
        {
            return;
        }

        if (!DatabaseLockFile.Release(Options.BundleDirectory, owned))
        {
            LogLockNotReleased(Logger, _lockFilePath);
            return;
        }

        _ownedLock = null;

        // Windows completes a delete when the last handle on the file closes; until then the name still exists and reads as nothing. One that reads is the
        // next holder's.
        var sw = Stopwatch.StartNew();
        while (File.Exists(_lockFilePath) && !DatabaseLockFile.TryReadLock(Options.BundleDirectory, out _) && sw.ElapsedMilliseconds < 500)
        {
            Thread.Sleep(1);
        }
    }

    #endregion

    // No access hint on the data file (I1 of the huge-scan assessment). FileOptions.RandomAccess is POSIX_FADV_RANDOM on Linux and FILE_FLAG_RANDOM_ACCESS on
    // Windows: both turn the OS read-ahead off, so every miss of a walk in storage order was its own blocking 8 KiB read. Measured cold on Linux (ext4,
    // 4M rows, 64 MiB cache): Count 7.1 -> 0.5 s, the PTA paged walk 8.3 -> 0.7 s, EnumerateIndex on a storage-ordered key 36.5 -> 3.7 s, foreach
    // 31.2 -> 9.3 s, with the engine's own disk reads unchanged. Random point reads did not get slower (21 -> 12 s): the kernel reads ahead only for a
    // sequential stream. SequentialScan measured the same as no hint, and a separate sequential handle lost most of the gain, since a walk interleaves
    // its map and cluster pages on one thread. Windows was not measured cold: purging its cache needs an administrator.
    private void CreateFile()
    {
        // Create the Files
        var filePathName = Options.BuildDatabasePathFileName();

        // CreateNew in every mode: a file that appeared since it was found missing is somebody's database, and Create would truncate it.
        try
        {
            _fileHandle = File.OpenHandle(filePathName, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);
        }
        catch (IOException) when (Options.OpenMode == DatabaseOpenMode.CreateNew && File.Exists(filePathName))
        {
            throw DatabaseAlreadyExists(Options.BundleDirectory);
        }

        _discardOnDispose = Options.OpenMode == DatabaseOpenMode.CreateNew;

        _readHandle = OpenReadHandle(filePathName);
        _fileSize = 0L;
        _filePathId = filePathName.GetHashCode(StringComparison.Ordinal);

        TyphonEvent.EmitStorageFileHandle(0, _filePathId, (byte)FileMode.CreateNew);

        Logger.LogInformation("Create Database '{DatabaseName}' in file '{FilePathName}'", Options.DatabaseName, filePathName);

        OnFileCreating();
    }

    protected virtual void OnFileCreating()
    {
        var handler = CreatingEvent;
        handler?.Invoke(this, null!);
    }

    private void LoadFile()
    {
        // Verify BEFORE taking a handle, so a structurally-broken database is never touched at all. The clean-shutdown
        // flag says the last process closed properly; it says nothing about whether the bytes are still correct, and
        // damage that happens while a database is closed is otherwise served silently.
        VerifyOnOpen();

        // Create the Files
        var filePathName = Options.BuildDatabasePathFileName();
        _fileHandle = File.OpenHandle(filePathName, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);
        _readHandle = OpenReadHandle(filePathName);
        {
            var fi = new FileInfo(filePathName);
            _fileSize = fi.Length;
        }
        _filePathId = filePathName.GetHashCode(StringComparison.Ordinal);

        TyphonEvent.EmitStorageFileHandle(0, _filePathId, (byte)FileMode.Open);

        OnFileLoading();
    }

    protected virtual void OnFileLoading()
    {
        var handler = LoadingEvent;
        handler?.Invoke(this, null!);
    }

    /// <summary>
    /// Runs the configured open-time verification, if this store has a structural spine to verify.
    /// </summary>
    /// <remarks>
    /// A no-op on the base paged file, which is a bare page container: it has no meta pair, no bootstrap dictionary and no
    /// occupancy segment, so every spine check would be asking about structures that were never supposed to exist. Only
    /// <see cref="ManagedPagedMMF"/> — the layer that owns those structures — overrides this. Getting that split wrong
    /// makes verification report a healthy raw file as unopenable, which is the worst possible failure mode for a feature
    /// whose entire value is that its findings can be trusted.
    /// </remarks>
    protected virtual void VerifyOnOpen()
    {
    }

    /// <summary>
    /// Verifies a bundle's structural spine before it is opened and refuses the open on a finding
    /// <see cref="DatabaseIntegrityException.RefusesOpen"/> names: every <see cref="IntegritySeverity.Fatal"/> one, and a segment whose directory and
    /// forward chain disagree when recovery will not rebuild it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A <c>Fatal</c> finding means the spine is broken — both meta slots invalid, an unparseable bootstrap, a segment
    /// pointer that does not resolve. Opening anyway is the most harmful possible response: the engine follows those
    /// pointers into garbage. Lesser findings do <b>not</b> block the open, because a database with a divergent index is
    /// still a working database and refusing it would be the cure being worse than the disease; they are logged so the
    /// operator learns about them. The one exception is the directory-vs-chain disagreement, which the open itself used to
    /// refuse and no longer checks (#1143).
    /// </para>
    /// <para>
    /// The scan is skipped when the bundle cannot be read, since there is then nothing to verify — verification must never
    /// be the thing that breaks an open it was meant to protect.
    /// </para>
    /// </remarks>
    protected void VerifyBundleSpineOnOpen()
    {
        var mode = Options.VerifyOnOpen;
        if (mode == OpenVerification.None)
        {
            LogOpenVerificationDisabled();
            return;
        }

        var depth = mode switch
        {
            OpenVerification.Quick => ScanDepth.Quick,
            OpenVerification.Standard => ScanDepth.Standard,
            _ => ScanDepth.Spine
        };

        IntegrityReport report;
        try
        {
            using var source = new OfflineBundlePageSource(Options.BundleDirectory, heldByCaller: true);
            report = IntegrityScanner.Scan(source, new IntegrityOptions { Depth = depth });
        }
        catch (Exception ex) when (ex is IOException or DirectoryNotFoundException or FileNotFoundException or UnauthorizedAccessException)
        {
            // Nothing to verify (a fresh or non-bundle store, or a file another process is exclusively holding). The
            // ordinary open path reports those far better than a checker would.
            return;
        }

        var refusing = 0;
        for (var i = 0; i < report.Findings.Count; i++)
        {
            if (DatabaseIntegrityException.RefusesOpen(report.Findings[i], report.Identity.CleanShutdown))
            {
                refusing++;
            }
        }

        if (refusing > 0)
        {
            throw new DatabaseIntegrityException(report);
        }

        if (report.Findings.Count > 0)
        {
            LogOpenVerificationFindings(report.Findings.Count, report.Verdict.ToString());
        }
    }
    
    public bool IsDatabaseFileCreating { get; }

    public bool IsDisposed { get; private set; }

    protected unsafe override void Dispose(bool disposing)
    {
        if (IsDisposed)
        {
            return;
        }

        if (disposing)
        {
            // Null-conditional Logger throughout: an early ctor throw (e.g. options.Validate at construction, before Logger
            // is assigned) still registers this node in the resource tree, so Dispose can run on a half-constructed instance.
            Logger?.LogInformation("Disposing Virtual Disk Manager");
            // The quarantine's release worker frees chunks in this cache: stopped before it goes (a close ends it earlier, EndFreeQuarantine).
            StopReleaseWorker();
            _releaseSignal.Dispose();
            var guard = _evictionGuard;
            _evictionGuard = null;
            guard?.ReleaseAll();   // the quarantined slots made accessible before the block is freed
            // A page trace started and never written: its buffer is native.
            StopPageTrace()?.Free();
            DisposeProbation();

            _readHandle?.Dispose();
            _readHandle = null;
            if (_fileHandle != null)
            {
                TyphonEvent.EmitStorageFileHandle(1, _filePathId, 0);
                _fileHandle.Dispose();
                _fileHandle = null;
            }

            if (_discardOnDispose)
            {
                DiscardCreation();
            }

            ReleaseLockFile();

            // The table itself is freed with the other child blocks below (base.Dispose); callers arriving later find null (PageSlotTable remarks).
            _slots = null;
            _directory = null;
            _captureFence = null;
            _locksHeldThroughCapture = null;
            _memPagesAddr = null;
            _windows = null;
            // Null-safe: an early ctor throw (e.g. the InvalidDatabaseBundle rejection above, raised before the strategy is
            // built) still registers this node in the resource tree, so Dispose can run on a half-constructed instance.
            _backpressureStrategy?.Dispose();

            Logger?.LogInformation("Virtual Disk Manager disposed");
        }
        IsDisposed = true;
        base.Dispose(disposing);

        // Signal observers AFTER the full storage + resource-node teardown. Explicit-disposal only — handlers touch
        // managed state, so this must not run on the finalizer path.
        if (disposing)
        {
            var handler = DisposingEvent;
            handler?.Invoke(this, null!);
        }
    }
    
    /// <summary>
    /// The epoch a fetched page is tagged with: <paramref name="currentEpoch"/>, or the calling thread's pin when that is later. Callers read the epoch
    /// before the fetch, and a back-pressure wait inside the fetch may move the thread's pin past it (a refreshable wait, #1230): tagged with the value
    /// read before, the page would be older than every pin and evictable while the caller uses it (PS-01) — the release worker's bitmap write did (#1382).
    /// Only a refreshable wait moves a pin inside a fetch, so outside one the hit path pays a single thread-static read.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long TagEpoch(long currentEpoch)
    {
        if (t_refreshableWaitDepth == 0)
        {
            return currentEpoch;
        }

        var pinned = EpochManager?.CurrentThreadPinnedEpoch ?? 0;
        return pinned > currentEpoch ? pinned : currentEpoch;
    }

    /// <summary>
    /// Request epoch-tagged shared access to a page. The page is protected from eviction
    /// by its AccessEpoch tag rather than by ref-counting. Caller must be inside an
    /// <see cref="EpochGuard"/> scope.
    /// </summary>
    internal bool RequestPageEpoch(int filePageIndex, long currentEpoch, out int memPageIndex)
    {
        // A walk step may have suspended the epoch scope of a transaction on this thread, and the operation reaching this page not resumed it (EP-03):
        // resumed here, the pin covers the page before it is read. The engine's entry points resume first; this is the net under them.
        if (EpochManager is { } epochs)
        {
            EntityAccessor.ResumeSuspendedBeforePageRead(epochs);
        }

        while (true)
        {
            if (!FetchPageToMemory(filePageIndex, out memPageIndex, PageTraceKind.Epoch))
            {
                return false;
            }

            var pi = Slot(memPageIndex);

            // PS-15: a slot found in the page directory may still be being prepared by the thread that claimed it. If it stops holding this page
            // while we wait (abandoned, or reclaimed), look the page up again.
            if (!Volatile.Read(ref pi.SlotReady) && !WaitForSlotReady(pi, filePageIndex))
            {
                continue;
            }

            // Tag the page with the current epoch (atomic max — never go backward)
            var tag = TagEpoch(currentEpoch);
            long existing;
            do
            {
                existing = Volatile.Read(ref pi.AccessEpoch);   // acquire: ordered before ValidateTaggedSlot's reads (PS-15)
                if (tag <= existing)
                {
                    break;
                }
            } while (Interlocked.CompareExchange(ref pi.AccessEpoch, tag, existing) != existing);

            // Race detection: the page may have been evicted, or be being reclaimed, between FetchPageToMemory and the epoch tag (PS-15). Also takes
            // a freshly prepared slot out of Allocating.
            if (!ValidateTaggedSlot(pi, filePageIndex))
            {
                continue;  // Retry
            }

            // Ensure data is ready (wait for pending I/O). Defensive: assert the disk read returned the full page;
            // a short read would leave stale/zero bytes in the cache slot and Load would see truncated content.
            if (Volatile.Read(ref pi.ReadPending))
            {
                CompletePendingRead(memPageIndex, pi, filePageIndex, checkShortRead: true);
            }

            NoteRequested(pi);   // PS-25: the clock's counter, or a probation page's promotion
            EnsurePageVerified(memPageIndex);
            return true;
        }
    }

    /// <summary>
    /// Like <see cref="RequestPageEpoch"/> but skips CRC verification. Used during segment growth where pages are immediately overwritten (cleared + header
    /// initialized), making CRC verification unnecessary. In WAL mode, evicted pages may have stale CRCs with no FPI available because the growth path does
    /// not write WAL records — skipping CRC avoids false corruption exceptions.
    /// </summary>
    internal bool RequestPageEpochUnchecked(int filePageIndex, long currentEpoch, out int memPageIndex)
    {
        // A walk step may have suspended the epoch scope of a transaction on this thread, and the operation reaching this page not resumed it (EP-03):
        // resumed here, the pin covers the page before it is read. The engine's entry points resume first; this is the net under them.
        if (EpochManager is { } epochs)
        {
            EntityAccessor.ResumeSuspendedBeforePageRead(epochs);
        }

        while (true)
        {
            if (!FetchPageToMemory(filePageIndex, out memPageIndex, PageTraceKind.EpochUnchecked))
            {
                return false;
            }

            var pi = Slot(memPageIndex);

            // PS-15: a slot found in the page directory may still be being prepared by the thread that claimed it. If it stops holding this page
            // while we wait (abandoned, or reclaimed), look the page up again.
            if (!Volatile.Read(ref pi.SlotReady) && !WaitForSlotReady(pi, filePageIndex))
            {
                continue;
            }

            var tag = TagEpoch(currentEpoch);
            long existing;
            do
            {
                existing = Volatile.Read(ref pi.AccessEpoch);   // acquire: ordered before ValidateTaggedSlot's reads (PS-15)
                if (tag <= existing)
                {
                    break;
                }
            } while (Interlocked.CompareExchange(ref pi.AccessEpoch, tag, existing) != existing);

            if (!ValidateTaggedSlot(pi, filePageIndex))
            {
                continue;
            }

            if (Volatile.Read(ref pi.ReadPending))
            {
                CompletePendingRead(memPageIndex, pi, filePageIndex, checkShortRead: false);
            }

            NoteRequested(pi);   // PS-25
            // Skip EnsurePageVerified — caller will overwrite the page content. Set the flag under the page-state lock (STO-10) so it stays consistent with the
            // locked check-and-set in EnsurePageVerified.
            pi.StateSyncRoot.EnterExclusiveAccess(ref WaitContext.Null);
            pi.CrcVerified = true;
            pi.StateSyncRoot.ExitExclusiveAccess();
            return true;
        }
    }

    /// <summary>
    /// Read-only access to a page, for a scan that visits a whole structure (EP-02, #1144). The page is pinned by <see cref="PageInfo.SlotRefCount"/>
    /// instead of being tagged with the caller's epoch, so <see cref="ReleasePageForRead"/> leaves it evictable at once: a scan of N pages holds one
    /// slot at a time, not N for the rest of its scope. No latch: the caller only reads, and releases the page before it reads the next.
    /// </summary>
    /// <param name="filePageIndex">The page to read.</param>
    /// <param name="memPageIndex">The cache slot holding it, pinned until <see cref="ReleasePageForRead"/>.</param>
    /// <param name="warm">Marks the page recently used, as <see cref="RequestPageEpoch"/> does. A one-off structural scan (a load, a rebuild) leaves it
    /// false and passes through the cache cold, without pushing out the working set; a query scan, which the application repeats, sets it so its pages
    /// age exactly as they would through the epoch path.</param>
    /// <remarks>
    /// The pin is taken under the slot's lock, after checking the slot still holds the page and is ready (PS-15). <see cref="TryAcquire"/> withdraws
    /// "ready", re-checks <see cref="PageInfo.SlotRefCount"/> and reclaims the slot under the same lock, so a pin either lands before that check, which
    /// then backs off, or sees the slot gone and looks the page up again. A pin taken outside the lock could land between the check and the reclaim.
    /// </remarks>
    internal bool AcquirePageForRead(int filePageIndex, out int memPageIndex, bool warm = false)
    {
        // No epoch net here, unlike the epoch-tagged requests: a read pin needs no scope, and the engine's own unpinned scans (a fence's, a structural one) run
        // on threads a suspended walk may share.
        while (true)
        {
            if (!FetchPageToMemory(filePageIndex, out memPageIndex, warm ? PageTraceKind.ReadPinWarm : PageTraceKind.ReadPinCold))
            {
                return false;
            }

            var pi = Slot(memPageIndex);
            if (!Volatile.Read(ref pi.SlotReady) && !WaitForSlotReady(pi, filePageIndex))
            {
                continue;
            }

            pi.StateSyncRoot.EnterExclusiveAccess(ref WaitContext.Null);
            if (pi.ReadFilePageIndexVolatile() != filePageIndex || !Volatile.Read(ref pi.SlotReady))
            {
                pi.StateSyncRoot.ExitExclusiveAccess();
                continue;
            }

            Interlocked.Increment(ref pi.SlotRefCount);
            // A freshly read slot leaves Allocating only now, pinned, as ValidateTaggedSlot does after its epoch tag.
            if (pi.PageState == PageState.Allocating)
            {
                pi.PageState = PageState.Idle;
                Interlocked.Increment(ref _metrics.FreeMemPageCount);
            }

            pi.StateSyncRoot.ExitExclusiveAccess();

            try
            {
                if (Volatile.Read(ref pi.ReadPending))
                {
                    CompletePendingRead(memPageIndex, pi, filePageIndex, checkShortRead: true);
                }

                EnsurePageVerified(memPageIndex);
            }
            catch
            {
                Interlocked.Decrement(ref pi.SlotRefCount);
                throw;
            }

            if (warm)
            {
                NoteRequested(pi);   // PS-25
            }

            return true;
        }
    }

    /// <summary>Releases a page taken by <see cref="AcquirePageForRead"/>; it is evictable again unless something else holds it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ReleasePageForRead(int memPageIndex)
    {
        var remaining = Interlocked.Decrement(ref Slot(memPageIndex).SlotRefCount);
        Debug.Assert(remaining >= 0, "a page released for read more often than it was acquired");
    }

    /// <summary>
    /// Like <see cref="RequestPageEpochUnchecked"/> but does <b>not</b> bump the page's clock-sweep counter and does <b>not</b> touch
    /// <see cref="PageInfo.CrcVerified"/>. This is the read-only introspection path consumed by the Database File Map's detail tier (Module 15, A2): faulting
    /// a page in purely to inspect it must not perturb the eviction heuristic that protects the live working set, and must leave a genuine CRC verification
    /// still pending. Caller must be inside an <see cref="EpochGuard"/> scope.
    /// </summary>
    internal bool RequestPageEpochNoSweep(int filePageIndex, long currentEpoch, out int memPageIndex)
    {
        // A walk step may have suspended the epoch scope of a transaction on this thread, and the operation reaching this page not resumed it (EP-03):
        // resumed here, the pin covers the page before it is read. The engine's entry points resume first; this is the net under them.
        if (EpochManager is { } epochs)
        {
            EntityAccessor.ResumeSuspendedBeforePageRead(epochs);
        }

        while (true)
        {
            if (!FetchPageToMemory(filePageIndex, out memPageIndex, PageTraceKind.NoSweep))
            {
                return false;
            }

            var pi = Slot(memPageIndex);

            // PS-15: a slot found in the page directory may still be being prepared by the thread that claimed it. If it stops holding this page
            // while we wait (abandoned, or reclaimed), look the page up again.
            if (!Volatile.Read(ref pi.SlotReady) && !WaitForSlotReady(pi, filePageIndex))
            {
                continue;
            }

            var tag = TagEpoch(currentEpoch);
            long existing;
            do
            {
                existing = Volatile.Read(ref pi.AccessEpoch);   // acquire: ordered before ValidateTaggedSlot's reads (PS-15)
                if (tag <= existing)
                {
                    break;
                }
            } while (Interlocked.CompareExchange(ref pi.AccessEpoch, tag, existing) != existing);

            if (!ValidateTaggedSlot(pi, filePageIndex))
            {
                continue;
            }

            if (Volatile.Read(ref pi.ReadPending))
            {
                CompletePendingRead(memPageIndex, pi, filePageIndex, checkShortRead: false);
            }

            // Deliberately omitted vs RequestPageEpoch / RequestPageEpochUnchecked: IncrementClockSweepCounter (the eviction heuristic must not see
            // introspection reads) and EnsurePageVerified / CrcVerified = true (the detail tier recomputes the CRC itself and must be able to read an
            // unverified or corrupt page).
            return true;
        }
    }

    /// <summary>
    /// Reports whether file page <paramref name="filePageIndex"/> is currently resident in the page cache and, if so, whether it is dirty
    /// (holds writeback debt: bytes not yet on the data file). Non-faulting — a directory lookup only, never triggers page I/O — so it reflects residency as it stands
    /// before any introspection read.
    /// </summary>
    internal bool TryGetPageResidency(int filePageIndex, out bool resident, out bool dirty)
    {
        // A diagnostic may arrive after dispose: the directory and the slot records are gone, and nothing is resident.
        var directory = _directory;
        if (directory != null && _slots != null && directory.TryGet(filePageIndex, out var memPageIndex))
        {
            var pi = Slot(memPageIndex);
            if (pi.FilePageIndex == filePageIndex && pi.PageState != PageState.Free)
            {
                resident = true;
                dirty = HasWritebackDebt(memPageIndex);
                return true;
            }
        }

        resident = false;
        dirty = false;
        return false;
    }

    /// <summary>
    /// Fetch the requested File Page to memory, allocating a Memory Page if needed.
    /// </summary>
    /// <param name="filePageIndex">Index of the File Page to fetch</param>
    /// <param name="memPageIndex"></param>
    /// <param name="traceKind">How the caller asks for the page, for a page trace (<see cref="PageTraceSession"/>); unused unless its flag is on.</param>
    /// <param name="timeout">The time (in tick) the method should wait to return successfully.</param>
    /// <param name="cancellationToken">An optional cancellation token for the user to cancel the call.</param>
    /// <returns><c>true</c> if the call succeeded, <paramref name="memPageIndex"/> will be valid. <c>false</c> if the operation was cancelled or time out
    /// <paramref name="memPageIndex"/> won't be valid.</returns>
    /// <remarks>
    /// This method will enter a wait cycle if the Memory Page is not allocated and there are no free Memory Pages available.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool FetchPageToMemory(int filePageIndex, out int memPageIndex, PageTraceKind traceKind, long timeout = Timeout.Infinite,
        CancellationToken cancellationToken = default)
    {
        // Hot path: cache hit. Kept EH-free + small so the JIT inlines this into RequestPageEpoch / RequestPageEpochUnchecked.
        // The cache-miss branch lives in FetchPageToMemoryOnMiss to keep its `using var` (try/finally) out of this method's IL —
        // see claude/scratch/jit-using.md for the EH-region-defeats-inlining mechanism.
        if (_directory.TryGet(filePageIndex, out memPageIndex))
        {
            // Cache-hit stat — PROFILER-GATED. This is the hottest increment in the engine (3-4× per point read, every
            // reader thread); as an always-on shared-field `++` it bounced one cache line across all cores and halved
            // concurrent-read throughput at 8+ threads. ProfilerActive is a JIT-folded static, so with the profiler off
            // this whole branch is eliminated — a hit-rate statistic must not tax the path it measures.
            if (TelemetryConfig.ProfilerActive)
            {
                ++_metrics.MemPageCacheHit;
            }

            // The page trace (I7), JIT-deleted unless its flag is on.
            if (TelemetryConfig.ProfilerPageTraceEnabled)
            {
                NotePageTrace(filePageIndex, traceKind, false);
            }

            return true;
        }

        if (TelemetryConfig.ProfilerPageTraceEnabled)
        {
            NotePageTrace(filePageIndex, traceKind, true);
        }

        return FetchPageToMemoryOnMiss(filePageIndex, out memPageIndex, timeout, cancellationToken);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool FetchPageToMemoryOnMiss(int filePageIndex, out int memPageIndex, long timeout, CancellationToken cancellationToken)
    {
        // Profiler-gated, paired with MemPageCacheHit so the derived hit-rate is both-counted or both-zero. This is the
        // cold path (a miss already does disk I/O), so the gate is for coherence, not perf.
        if (TelemetryConfig.ProfilerActive)
        {
            ++_metrics.MemPageCacheMiss;
        }

        using var fetchScope = TyphonEvent.BeginPageCacheFetch(filePageIndex);

        // Page is not cached, we assign an available Memory Page to it
        if (!AllocateMemoryPage(filePageIndex, out memPageIndex, out var owner, timeout, cancellationToken))
        {
            return false;
        }

        // PS-15: another thread published this file page first. Its slot is its to prepare; the caller waits for it to be ready.
        if (!owner)
        {
            return true;
        }

        // We own the slot, published but not ready: nobody else uses it until SlotReady is set below, and no other miss can bring this file page
        // into the cache meanwhile, so the read-or-clear decision below is not raced by one.
        var pi = Slot(memPageIndex);
        var prepared = false;
        TaskCompletionSource<int> pendingRead = null;
        var pageOffset = 0L;
        try
        {
            MissAfterPublishProbe?.Invoke(filePageIndex);

            // Reset CRC verification flag — page is freshly loaded, needs re-verification
            pi.CrcVerified = false;

            // Load the page from disk, if it's stored there already. (won't be the case for new pages)
            // The read is recorded in the read table for the slot's requesters to wait on, and made once the slot is ready (ReadRecordedPage).
            // MapReadOffset is identity for normal pages; for an A/B-paired page (CK-05 meta pair) it resolves the current slot.
            pageOffset = MapReadOffset(filePageIndex);
            var loadPage = (pageOffset + PageSize) <= _fileSize;
            if (loadPage)
            {
                ++_metrics.ReadFromDiskCount;
                OwnLoads++;
                MissBeforeReadProbe?.Invoke(filePageIndex);

                pendingRead = new TaskCompletionSource<int>();
                var recorded = pendingRead.Task;
                if (RecordedReadInterceptor != null)
                {
                    recorded = RecordedReadInterceptor(filePageIndex, recorded);
                }

                // The indexer overwrites a failed read a previous occupant may have left.
                _readTasks[memPageIndex] = recorded;

                // After the insert: a requester that sees the flag finds the task. SlotReady's release below publishes both.
                Volatile.Write(ref pi.ReadPending, true);

                // The read is recorded for the slot: from here on it is the slot's requesters' to observe, and only the trace scope's close is left.
                prepared = true;
            }
            else
            {
                // PS-14: a page that is not read from disk reads as zero. The slot holds whatever its previous occupant left, or a never-used slot's
                // undefined content. The seqlock counter goes to 0 with the rest, the value TryAcquire already gave it.
                unsafe
                {
                    NativeMemory.Clear(GetMemPageAddress(memPageIndex), PageSize);
                }

                // TryAcquire drops only a read task that completed successfully: a faulted one left by the previous occupant would otherwise be
                // rethrown to this new page's requesters.
                DropReadTask(memPageIndex, pi);
                prepared = true;
            }
        }
        catch when (!prepared)
        {
            // The slot was not prepared, so it goes back (PS-15). Nothing has read into it: the read comes after the slot is ready.
            AbandonUnpreparedSlot(filePageIndex, memPageIndex, pi);
            throw;
        }
        finally
        {
            // PS-15: ready. A release: whoever reads true sees the reset CRC flag, the read task or the cleared bytes. Also when only the trace
            // scope's close threw: the slot was prepared by then.
            if (prepared)
            {
                Volatile.Write(ref pi.SlotReady, true);
            }
        }

        if (pendingRead != null)
        {
            ReadRecordedPage(filePageIndex, memPageIndex, pageOffset, pendingRead);
        }

        return true;
    }

    /// <summary>
    /// The read of a miss, on the thread that missed. Every requester of a page blocks until it lands, so an asynchronous read and a blocking wait cost two pool
    /// threads per cold read, the second one needed to complete the first: a burst from pool threads made the pool inject threads until the epoch registry ran out,
    /// and a capped pool deadlocked (#1518, PS-15). This read needs no other thread to complete. A failure stays recorded, for every requester.
    /// </summary>
    private void ReadRecordedPage(int filePageIndex, int memPageIndex, long pageOffset, TaskCompletionSource<int> pendingRead)
    {
        try
        {
            using var diskReadScope = TyphonEvent.BeginPageCacheDiskRead(filePageIndex);
            var read = RandomAccess.Read(_readHandle ?? _fileHandle, PageCacheWindow.PageMemory(_windows, memPageIndex).Span, pageOffset);
            Interlocked.Increment(ref _dataFilePagesRead);
            pendingRead.SetResult(read);
            if (diskReadScope.Header.SpanId != 0 && !TyphonEvent.IsKindSuppressed(TraceEventKind.PageCacheDiskReadCompleted))
            {
                TyphonEvent.EmitPageCacheDiskReadCompleted(diskReadScope.Header.SpanId, diskReadScope.Header.StartTimestamp, filePageIndex, Stopwatch.GetTimestamp());
            }
        }
        catch (Exception ex)
        {
            pendingRead.TrySetException(ex);   // every requester is waiting on it: nothing leaves this method with the read unfinished
        }
    }

    /// <summary>
    /// PS-15: undoes a published slot whose owner failed before preparing it. It is unpublished first, so a requester waiting on it sees at once that
    /// the slot no longer holds this file page and looks the page up again. SlotReady is deliberately left false: once the slot is Free another thread may claim
    /// it, and a late "ready" would then mark that thread's unprepared slot ready.
    /// </summary>
    private void AbandonUnpreparedSlot(int filePageIndex, int memPageIndex, PageInfo pi)
    {
        UnplaceLoad(pi);
        _directory.TryRemove(filePageIndex, memPageIndex);
        pi.WriteFilePageIndexVolatile(-1);

        pi.StateSyncRoot.EnterExclusiveAccess(ref WaitContext.Null);
        pi.PageState = PageState.Free;
        // Unconditional: the insert can fail after linking its entry, and a previous occupant's faulted task may still be there.
        DropReadTask(memPageIndex, pi, force: true);
        pi.ResetClockSweepCounter();
        pi.StateSyncRoot.ExitExclusiveAccess();
        Interlocked.Increment(ref _metrics.FreeMemPageCount);
        _metrics.TotalMemPageAllocatedCount--;
    }

    // ─── Read table (#1127, R1) ──────────────────────────────────────────────────────────────────────────────────
    // A slot's disk read is recorded in _readTasks, not in the slot: the slot record holds no managed reference. ReadPending says whether to look.
    // Who may clear it is restricted (PageInfo.ReadPending): a thread that holds the slot against reuse, so a clear can never land on the next
    // occupant's read.

    /// <summary>
    /// A requester's wait for the slot's read, after it has tagged and validated the slot. Waits if the read is still in flight and rethrows a
    /// failed read — which stays recorded, so every requester gets the failure, as before. Once the read has succeeded its task is dropped, so
    /// the table holds only reads not yet observed and later hits skip it.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CompletePendingRead(int memPageIndex, PageInfo pi, int filePageIndex, bool checkShortRead)
    {
        ReadTableLookupsForTests++;
        if (!_readTasks.TryGetValue(memPageIndex, out var task))
        {
            return;   // Another requester observed it and dropped it.
        }

        // Waits if still in flight; rethrows a failed read. A read that completed before anyone looked is checked too, so the short-read check
        // does not depend on timing — and a short read stays recorded, so every requester gets the failure.
        var bytesRead = task.IsCompletedSuccessfully ? task.Result : task.GetAwaiter().GetResult();
        if (checkShortRead && bytesRead != PageSize)
        {
            CheckConfig.Require(CheckConfig.Enabled, false,
                $"Short disk read for filePageIndex={filePageIndex}: got {bytesRead}, expected {PageSize} (corrupt/truncated file)");
        }

        // By value: only this read's entry goes. Whoever removes it clears the flag.
        if (_readTasks.TryRemove(new KeyValuePair<int, Task<int>>(memPageIndex, task)))
        {
            Volatile.Write(ref pi.ReadPending, false);
        }
    }

    /// <summary>
    /// Waits for the slot's read without touching the record, for a writer that holds the slot by its debt rather than by an epoch tag
    /// (<see cref="WritePagesForCheckpoint"/>, <see cref="SavePages"/>): it must not clear a flag that could by then belong to another read.
    /// </summary>
    private void WaitForPendingRead(int memPageIndex, PageInfo pi)
    {
        if (Volatile.Read(ref pi.ReadPending) && _readTasks.TryGetValue(memPageIndex, out var task) && !task.IsCompletedSuccessfully)
        {
            task.GetAwaiter().GetResult();
        }
    }

    /// <summary>Whether the slot's read is still in flight. For the gauges: a lookup only when the flag is set, never the table's count.</summary>
    private bool IsReadInFlight(int memPageIndex, PageInfo pi) =>
        Volatile.Read(ref pi.ReadPending) && _readTasks.TryGetValue(memPageIndex, out var task) && !task.IsCompleted;

    /// <summary>
    /// Drops the slot's read task and clears <see cref="PageInfo.ReadPending"/>. Only for a thread that holds the slot against a new read: its
    /// owner, or <see cref="TryAcquire"/> under the slot's lock. <paramref name="force"/> looks even with the flag clear, for an owner whose insert
    /// may have linked its entry and then failed. A dropped failed read is observed, so it is not reported again as an unobserved task exception.
    /// </summary>
    private void DropReadTask(int memPageIndex, PageInfo pi, bool force = false)
    {
        if (!Volatile.Read(ref pi.ReadPending) && !force)
        {
            return;
        }

        if (_readTasks.TryRemove(memPageIndex, out var task) && task.IsFaulted)
        {
            _ = task.Exception;
        }
        Volatile.Write(ref pi.ReadPending, false);
    }

    /// <summary>Slot read tasks currently recorded. Test seam: the table holds only reads not yet observed.</summary>
    internal int ReadTaskCountForTests => _readTasks.Count;

    /// <summary>
    /// Test seam: evicts every page the cache may evict right now — Idle, no slot reference, no active writer, not dirty, no writeback debt, no live
    /// epoch tag (<see cref="TryAcquire"/>'s own rules) — and leaves the slots Free. The cache does this one page at a time under pressure; doing it all at
    /// once makes a write that was not recorded (PS-10) disappear deterministically instead of whenever an allocation happens to take its page.
    /// </summary>
    /// <returns>The number of pages evicted.</returns>
    internal int EvictEvictablePagesForTest()
    {
        var minActiveEpoch = EpochManager?.MinActiveEpoch ?? long.MaxValue;
        var evicted = 0;
        for (var i = 0; i < MemPagesCount; i++)
        {
            var pi = Slot(i);
            if (pi.PageState != PageState.Idle || !TryAcquire(i, minActiveEpoch, -1, out _, out _))
            {
                continue;
            }

            // TryAcquire left it Allocating for a new owner; there is none, so hand it back as Free, as the lost-race path of AllocateMemoryPageCore does.
            pi.StateSyncRoot.EnterExclusiveAccess(ref WaitContext.Null);
            pi.PageState = PageState.Free;
            pi.StateSyncRoot.ExitExclusiveAccess();
            Interlocked.Increment(ref _metrics.FreeMemPageCount);
            evicted++;
        }

        return evicted;
    }

    /// <summary>Read-table lookups a requester has made on this thread. Test seam: a hit on an observed read makes none. Per thread, so
    /// counting costs no shared write.</summary>
    [ThreadStatic]
    internal static int ReadTableLookupsForTests;

    /// <summary>Whether a slot's read flag is set. Test seam.</summary>
    internal bool IsReadPendingForTests(int memPageIndex) => Slot(memPageIndex).ReadPending;

    /// <summary>
    /// PS-15: waits until the slot a requester found in the page directory is ready (<c>true</c>), or no longer holds <paramref name="filePageIndex"/>
    /// (<c>false</c>: its owner abandoned it, or it was evicted and reclaimed — the caller looks the page up again). The owner's preparation is a few
    /// microseconds with no wait of its own, and an owner that fails unpublishes the slot before waiting on anything, so the bound only guards against
    /// a defect.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool WaitForSlotReady(PageInfo pi, int filePageIndex)
    {
        SlotNotReadyWaitProbe?.Invoke(filePageIndex);
        var wc = WaitContext.FromTimeout(TimeoutOptions.Current.PageCacheLockTimeout);
        var waiter = new AdaptiveWaiter();
        while (true)
        {
            if (pi.ReadFilePageIndexVolatile() != filePageIndex)
            {
                return false;
            }

            if (Volatile.Read(ref pi.SlotReady))
            {
                return true;
            }

            if (!waiter.Wait(ref wc))
            {
                ThrowHelper.ThrowLockTimeout("PageCache/SlotReady", TimeoutOptions.Current.PageCacheLockTimeout);
            }
        }
    }

    /// <summary>
    /// PS-15: re-validates a slot after the caller has tagged its epoch, then lets a freshly prepared slot leave Allocating. The tag (an epoch CAS, a
    /// full fence) and <see cref="TryAcquire"/>'s "withdraw ready, fence, re-check the epoch" make a Dekker pair: if the slot is being reclaimed, at
    /// least one side sees the other, so either TryAcquire backs off or this returns <c>false</c> and the caller looks the page up again. The
    /// Allocating → Idle flip happens under the slot's lock so the owner and a released waiter cannot both make it.
    /// </summary>
    private bool ValidateTaggedSlot(PageInfo pi, int filePageIndex)
    {
        if (pi.ReadFilePageIndexVolatile() != filePageIndex || !Volatile.Read(ref pi.SlotReady))
        {
            return false;
        }

        // Handle Allocating state from cache miss — transition to Idle. Only now: after the epoch tag, so the page is protected before it becomes
        // evictable, and after the slot is known ready, so nobody flips an owner's unprepared slot.
        if (pi.PageState == PageState.Allocating)
        {
            pi.StateSyncRoot.EnterExclusiveAccess(ref WaitContext.Null);
            if (pi.PageState == PageState.Allocating)
            {
                pi.PageState = PageState.Idle;
                Interlocked.Increment(ref _metrics.FreeMemPageCount);
            }
            pi.StateSyncRoot.ExitExclusiveAccess();
        }

        return true;
    }

    private int AdvanceClockHand()
    {
        var curValue = _clockSweepCurrentIndex.Value;
        var newValue = (curValue + 1) % MemPagesCount;
        while (Interlocked.CompareExchange(ref _clockSweepCurrentIndex.Value, newValue, curValue) != curValue)
        {
            curValue = _clockSweepCurrentIndex.Value;
            newValue = (curValue + 1) % MemPagesCount;
        }

        return curValue;
    }

    /// <summary>
    /// Allocate a Memory Page for the given File Page Index.
    /// </summary>
    /// <param name="filePageIndex">The file page index to mount to memory</param>
    /// <param name="memPageIndex">The index of the memory page for the requested file page if the call is successful.</param>
    /// <param name="owner">
    /// <c>true</c> when this call claimed and published the slot: the caller must prepare it and mark it ready (PS-15). <c>false</c> when another
    /// thread published the same file page first: <paramref name="memPageIndex"/> is that thread's slot, which the caller must not touch.
    /// </param>
    /// <param name="timeout">The time (in tick) the method should wait to return successfully.</param>
    /// <param name="cancellationToken">An optional cancellation token for the user to cancel the call.</param>
    /// <returns><c>true</c> if the call succeeded, <paramref name="memPageIndex"/> will be valid. <c>false</c> if the operation was cancelled or time out
    /// <paramref name="memPageIndex"/> won't be valid.</returns>
    /// <remarks>
    /// This method will enter a wait cycle if no Memory Page is available, it will wait and loop until it finds one.
    /// Use the clock-sweep algorithm to find a free Memory Page.
    /// </remarks>
    private bool AllocateMemoryPage(int filePageIndex, out int memPageIndex, out bool owner, long timeout = Timeout.Infinite,
        CancellationToken cancellationToken = default)
    {
        using var scope = TyphonEvent.BeginPageCacheAllocatePage(filePageIndex);
        return AllocateMemoryPageCore(filePageIndex, out memPageIndex, out owner, timeout, cancellationToken);
    }

    /// <summary>
    /// #1137: the fewest slots an allocation round may visit in each pass. A round visits at most the larger of this and a 32nd of the cache, so
    /// under back-pressure a round's work is bounded while pass 2 still covers the whole cache every 32 rounds or fewer. Twice today's
    /// largest cache, so up to 2 GiB a round is exactly what it was. Lowered by tests.
    /// </summary>
    internal int SweepBudgetFloor = DefaultSweepBudgetFloor;
    internal const int DefaultSweepBudgetFloor = 524_288;
    internal const int SweepRoundsPerLap = 32;

    /// <summary>Test seam: slots visited by the allocation rounds that found nothing, both passes.</summary>
    internal long FailedSweepVisitsForTests;

    /// <summary>Test seam: the buffer the async disk read of <paramref name="memPageIndex"/> goes through (its window's slice).</summary>
    internal Memory<byte> PageIOMemoryForTests(int memPageIndex) => PageCacheWindow.PageMemory(_windows, memPageIndex);

    /// <summary>Test seam: the clock hand, the next slot pass 1 visits. Set to stand in for other threads sweeping.</summary>
    internal int ClockHandForTests
    {
        get => _clockSweepCurrentIndex.Value;
        set => _clockSweepCurrentIndex.Value = value % MemPagesCount;
    }

    /// <summary>
    /// Non-zero on a thread while a commit publishes, past its WAL append (AP-03): the end of the append, a <see cref="Stopwatch"/> timestamp. Its page
    /// allocations wait back-pressure out instead of throwing after <see cref="TimeoutOptions.PageCacheBackpressureTimeout"/>, until
    /// <see cref="TimeoutOptions.CommitPublishBackpressureTimeout"/> after it — one bound for the whole publish, however many allocations it makes.
    /// A throw there could not roll the commit back, only stop the engine.
    /// </summary>
    internal static long PublishSince
    {
        get => t_publishSince;
        set => t_publishSince = value;
    }

    [ThreadStatic] private static long t_publishSince;

    /// <summary>
    /// The change set of the commit this thread is running, up to its WAL append; null otherwise (#831). A back-pressure wait reads it to tell a commit that
    /// holds the cache itself from one waiting on others: nothing can free a slot for the first (<see cref="ThrowIfTheCommitHoldsTheCache"/>).
    /// </summary>
    internal static ChangeSet CommitMarks
    {
        get => t_commitMarks;
        set => t_commitMarks = value;
    }

    [ThreadStatic] private static ChangeSet t_commitMarks;

    /// <summary>
    /// Non-zero on a thread inside a walk whose every page reference is a scan accessor's slot-reference pin (EP-02) — the entity-map walks and the SoA scan
    /// a query passes a yield point to (#1364). A back-pressure wait there moves the thread's epoch (#1230): pins hold its pages, the epoch holds none of
    /// them, and left at the minimum it protected every page every other thread tagged while it waited, until the whole cache was epoch-held and all of
    /// them timed out together. Never under a live index cursor, whose node only the epoch keeps.
    /// </summary>
    internal static int RefreshableWaitDepth
    {
        get => t_refreshableWaitDepth;
        set => t_refreshableWaitDepth = value;
    }

    [ThreadStatic] private static int t_refreshableWaitDepth;

    /// <summary>Back-pressure rounds waited while holding a B+Tree write latch (#1382): each one a wait no epoch refresh can lift. Diagnostic.</summary>
    internal static long LatchedBackpressureRounds;

    /// <summary>Back-pressure rounds waited in a commit's publish, past its append (AP-03). Diagnostic.</summary>
    internal static long PublishBackpressureRounds;

    /// <summary>
    /// Disk reads this thread's misses made, all caches: what an operation paid for the pages it found missing. Per thread, so counting costs no shared
    /// write, on the miss path only. Diagnostic (the huge-scan harness's foreground loads).
    /// </summary>
    [ThreadStatic]
    internal static long OwnLoads;

    /// <summary>Back-pressure rounds waited, all threads and caches. Diagnostic.</summary>
    internal static long TotalBackpressureRounds;

    private static void CountBackpressureRound()
    {
        Interlocked.Increment(ref TotalBackpressureRounds);
        if (OlcLatchHeld.Count > 0)
        {
            Interlocked.Increment(ref LatchedBackpressureRounds);
        }

        if (t_publishSince != 0)
        {
            Interlocked.Increment(ref PublishBackpressureRounds);
        }
    }

    /// <summary>How many back-pressure waits moved their thread's epoch (<see cref="RefreshableWaitDepth"/>).</summary>
    internal static long RefreshedWaits;

    /// <summary>
    /// Non-zero on a thread inside an entity open (<c>Transaction.ResolveEntity</c>), which keeps nothing it read until it returns, so it can be unwound to
    /// its start and run again (#1230). A back-pressure round there throws <see cref="BackpressureOpenRestart"/> instead of waiting: the open moves its
    /// epoch at its start, where a refresh is already safe (#1199), waits there for a page, and runs again. Waiting with its pin, a point reader protected
    /// every page the other threads tagged meanwhile: at 16 readers over 32 MiB the whole cache, nothing dirty, its pin 1,177 epochs behind.
    /// </summary>
    internal static int RestartableOpenDepth
    {
        get => t_restartableOpenDepth;
        set => t_restartableOpenDepth = value;
    }

    [ThreadStatic] private static int t_restartableOpenDepth;
    /// <summary>
    /// When the open now restarting met back-pressure first, a <see cref="Stopwatch"/> timestamp; 0 for none. Its restarts share one overload budget
    /// from there (<see cref="OverloadBudget"/>), which the open's end resets.
    /// </summary>
    internal static long OpenRestartSince => t_openBudget.Since;

    [ThreadStatic] private static OverloadBudget t_openBudget;

    [ThreadStatic] private static OverloadBudget t_lockBudget;

    /// <summary>Resets the restart budgets, page and lock alike, when the outermost restartable operation ends.</summary>
    internal static void ResetRestartBudgets()
    {
        t_openBudget = default;
        t_lockBudget = default;
    }

    /// <summary>
    /// Non-zero on the checkpoint thread while its cycle runs the durable-metadata hook (CK-14, #1382). A back-pressure round there throws
    /// <see cref="BackpressureCheckpointDeferral"/> instead of waiting: only the checkpoint turns owed slots into free ones, so a hook waiting for a
    /// slot waited for its own cycle, for the whole timeout, and every writer behind it timed out too. The cycle then only writes, and the next runs the
    /// hook again (<c>CheckpointManager.RunHookOrDefer</c>).
    /// </summary>
    internal static int NoBackpressureWaitDepth
    {
        get => t_noBackpressureWaitDepth;
        set => t_noBackpressureWaitDepth = value;
    }

    [ThreadStatic] private static int t_noBackpressureWaitDepth;

    /// <summary>How many back-pressure rounds unwound their entity open to move its epoch (<see cref="RestartableOpenDepth"/>).</summary>
    internal static long RestartedOpens;

    /// <summary>
    /// True on a thread inside a B+Tree write a commit's publish makes (AP-03), from the write's start until its first latch, chunk reservation or node
    /// allocation (#1382): a write that has taken none of them has changed nothing, so it can be unwound to its start and run again. A back-pressure
    /// round there throws <see cref="BackpressureIndexRestart"/> instead of waiting; the write's entry moves the thread's epoch, waits for a page and
    /// runs the write again (<see cref="AwaitPageAfterIndexRestart"/>). Waiting with its pin, a publish kept every page the other threads tagged
    /// meanwhile: at 32 MiB the publishes' were the oldest pins of the epoch-held cache, 4,599 of the 4,649 waits 2,000 epochs or more behind.
    /// </summary>
    [ThreadStatic] private static bool t_indexRestartArmed;

    /// <summary>True on a thread inside a restartable B+Tree write (<see cref="BeginRestartableIndexWrite"/>), whether or not it is still armed.</summary>
    [ThreadStatic] private static bool t_indexWriteOpen;

    /// <summary>
    /// The start of a B+Tree write: arms its restart (<see cref="t_indexRestartArmed"/>) when the thread publishes a commit and is not already inside
    /// one. Returns whether this call armed it, which the write passes to <see cref="EndRestartableIndexWrite"/> and which alone lets it catch the
    /// restart: a nested write's frames sit below the outer one's, which may keep an address the epoch alone protects.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool BeginRestartableIndexWrite()
    {
        if (t_publishSince == 0 || t_indexWriteOpen)
        {
            return false;
        }

        t_indexWriteOpen = true;
        t_indexRestartArmed = true;
        return true;
    }

    /// <summary>The end of a write <see cref="BeginRestartableIndexWrite"/> armed, however it ends.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void EndRestartableIndexWrite(bool began)
    {
        if (began)
        {
            t_indexWriteOpen = false;
            t_indexRestartArmed = false;
        }
    }

    /// <summary>
    /// The write took a latch, a chunk reservation or a node: from here a throw would leave its change half made, so its back-pressure rounds wait
    /// with its pin as before. One store, unconditional: it sits on every latch acquisition.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void DisarmIndexRestart() => t_indexRestartArmed = false;

    /// <summary>Whether the calling thread's B+Tree write is still restartable: a chunk allocation or free asserts it is not (Debug).</summary>
    internal static bool IndexRestartArmed => t_indexRestartArmed;

    /// <summary>How many back-pressure rounds unwound a publish's B+Tree write to move its epoch (<see cref="BeginRestartableIndexWrite"/>).</summary>
    internal static long RestartedIndexWrites;

    /// <summary>How many times a publish moved its epoch between its entries while the cache was under pressure (#1382).</summary>
    internal static long PublishStepRefreshes;

    /// <summary>
    /// A publish's B+Tree write between its restarts (<see cref="BeginRestartableIndexWrite"/>): moves the thread's epoch, with its warm accessors', at
    /// the write's entry, where its frames keep nothing it read, then waits for a page as an open's restart does.
    /// </summary>
    internal void AwaitPageAfterIndexRestart()
    {
        ChunkBasedSegment<PersistentStore>.RefreshWarmCacheEpoch(EpochManager.RefreshScope());
        AwaitPageAfterOpenRestart();
    }

    /// <summary>How many contended chain locks unwound their entity open or first write to move its epoch (#1382).</summary>
    internal static long LockRestartedOpens;

    /// <summary>
    /// Whether the calling thread may give up a wait and unwind its operation (<see cref="BackpressureOpenRestart"/>): inside an open or a first write
    /// before its claim, not under a live index cursor, not in a commit's publish.
    /// </summary>
    internal static bool OpenRestartAllowed => t_restartableOpenDepth > 0 && t_publishSince == 0 && EntityAccessor.LiveIndexCursors == 0;

    /// <summary>
    /// A contended chain lock inside a restartable operation (#1382): throws <see cref="BackpressureOpenRestart"/> unless the operation's restarts
    /// have used <paramref name="budget"/> since its first, in which case it returns and the caller throws its own timeout. Waiting with its pin, a
    /// thread queued behind a publish that waited on back-pressure while holding the chain kept every page anyone touched meanwhile, and the
    /// publish's page could never come: one such pin was 4,239 epochs behind when the market's 16 writers timed out together.
    /// </summary>
    internal static void RestartForLockWithin(TimeSpan budget)
    {
        // Its own clock, not the back-pressure restarts': shared, a lock met after seconds of page waits timed out after 5 ms of waiting on it. Not
        // extended on page progress: pages served say nothing about the lock's holder, and a stuck holder must still surface within the lock's timeout.
        t_lockBudget.Start(0);
        if (t_lockBudget.Waited < budget)
        {
            Interlocked.Increment(ref LockRestartedOpens);
            throw new BackpressureOpenRestart(lockWait: true);
        }
    }

    /// <summary>How long a restartable operation waits for a contended chain lock before it unwinds instead (#1382).</summary>
    internal static readonly TimeSpan LockWaitBeforeRestart = TimeSpan.FromMilliseconds(5);

    /// <summary>
    /// An open's wait between its restarts (<see cref="RestartableOpenDepth"/>), its epoch moved: the round's remedies, then one wait of the strategy, which
    /// a page made evictable ends early.
    /// </summary>
    internal void AwaitPageAfterOpenRestart()
    {
        OnBackpressure?.Invoke();
        var ctx = new BackpressureContext("Storage/PagedMMF/OpenRestart", TimeoutOptions.Current.PageCacheBackpressureTimeout);
        _backpressureStrategy.OnPressure(ref ctx, 0, 0);
    }

    /// <summary>How many times a publish's allocation outlasted <see cref="TimeoutOptions.PageCacheBackpressureTimeout"/> and went on waiting.</summary>
    internal long PublishBackpressureExtensions => Interlocked.Read(ref _publishBackpressureExtensions);

    private long _publishBackpressureExtensions;

    /// <summary>Test seam: while it returns true, every allocation round finds no slot, a whole lap's worth — back-pressure, on demand.</summary>
    internal Func<bool> ForceBackpressureForTest;

    /// <summary>
    /// The pressure flag, alone on its cache line: every transaction reads it every <see cref="EntityAccessor.PressuredEpochRefreshInterval"/> operations,
    /// and it is written only when the cache enters or leaves back-pressure.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct PaddedPressureFlag
    {
        [FieldOffset(64)] public int Value;

        /// <summary>The storage health state (<see cref="StorageHealthState"/>), on the same line: an allocation reads both.</summary>
        [FieldOffset(68)] public int Health;
    }

    private PaddedPressureFlag _underPressure;
    private long _pressureClearAt;

    /// <summary>How long the cache stays under pressure after its last back-pressure round: past it, the next allocation clears the flag.</summary>
    internal static TimeSpan PressureHold = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// True while an allocation waits on back-pressure, and for <see cref="PressureHold"/> after the last such round (EP-03, #1230). Transactions refresh
    /// their epoch every <see cref="EntityAccessor.PressuredEpochRefreshInterval"/> operations meanwhile instead of every
    /// <see cref="EntityAccessor.EpochRefreshInterval"/>: the pages every thread touched since the oldest pin are what the epoch keeps, so a shorter
    /// interval shrinks that set by the same factor. A hint: a plain read, a stale value only delays the cadence change by a few operations.
    /// </summary>
    internal bool UnderPressure => _underPressure.Value != 0;

    /// <summary>A back-pressure round: the cache is under pressure for at least <see cref="PressureHold"/> from now.</summary>
    private void NotePressure()
    {
        Volatile.Write(ref _pressureClearAt, Stopwatch.GetTimestamp() + (long)(PressureHold.TotalSeconds * Stopwatch.Frequency));
        if (_underPressure.Value == 0)
        {
            _underPressure.Value = 1;
        }

        EvaluateStorageHealth();
    }

    /// <summary>An allocation that found a slot: once the hold since the last back-pressure round has passed, the cache has recovered.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void NoteAllocated()
    {
        if (_underPressure.Value != 0)
        {
            _servedUnderPressure.Value++;   // the progress an overload wait and the health state look for (S1, S3)
            if (Stopwatch.GetTimestamp() >= Volatile.Read(ref _pressureClearAt))
            {
                _underPressure.Value = 0;
            }
        }

        if (_underPressure.Health != 0)
        {
            EvaluateStorageHealth();   // a degraded state steps down as the allocations that prove the recovery come in
        }
    }

    /// <summary>Test seam: a back-pressure round, as an allocation that found nothing makes one.</summary>
    internal void NotePressureForTests() => NotePressure();

    /// <summary>Test seam: an allocation that found a slot.</summary>
    internal void NoteAllocatedForTests() => NoteAllocated();

    private bool AllocateMemoryPageCore(int filePageIndex, out int memPageIndex, out bool owner, long timeout = Timeout.Infinite,
        CancellationToken cancellationToken = default)
    {
        var bpCtx = new BackpressureContext("Storage/PagedMMF/AllocateMemoryPage", TimeoutOptions.Current.PageCacheBackpressureTimeout);
        owner = false;

        // #1137: every round is bounded. Pass 1 (the clock) visits at most firstPassMax slots on the shared hand, pass 2 (any evictable slot)
        // at most secondPassMax. Up to half the floor (262 144 pages, every cache the old 2 GiB ceiling admitted) they are what they always
        // were: 2N and N.
        var pageCount = MemPagesCount;
        var budget = Math.Max(SweepBudgetFloor, ((long)pageCount + SweepRoundsPerLap - 1) / SweepRoundsPerLap);
        var firstPassMax = Math.Min(2L * pageCount, budget);
        var secondPassMax = Math.Min(pageCount, budget);

        // The back-pressure episode, from the first round that found nothing. Pass 2 walks a private cursor, so it covers every slot once per
        // lap whatever other threads do with the hand, and counts what it sees; a lap's counts are the census the log, the peak gauges and the
        // timeout report. Up to the floor's size in pages, a round is a lap.
        var cursor = -1;
        long lapVisits = 0;
        int lapDirty = 0, lapEpochHeld = 0, dirtyCount = 0, epochCount = 0;
        long backpressureSince = 0;
        var overload = default(OverloadBudget);
        long lapServed = -1;
        var lapsUnserved = 0;

        while (true)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                memPageIndex = -1;
                return false;
            }

            // A retry: another thread may have brought the page in meanwhile. Take its slot as a loser of the race would (PS-15), rather than
            // keep waiting for a slot that would only be thrown away.
            if (cursor >= 0 && _directory.TryGet(filePageIndex, out var published))
            {
                memPageIndex = published;
                return true;
            }

            // Refresh each iteration so committed transactions release their epoch protection
            var minActiveEpoch = EpochManager?.MinActiveEpoch ?? long.MaxValue;

            bool found = false;
            var drawn = false;
            PageInfo pi = default;
            memPageIndex = -1;
            int evictedFilePageIndex = -1;
            byte evictedTag = 0;

            var forced = ForceBackpressureForTest != null && ForceBackpressureForTest();
            if (forced)
            {
                cursor = Math.Max(cursor, 0);
                lapVisits = pageCount;
            }

            // If we already have a MemPage fetch for the FilePage just before the one we allocate, then we try to take the MemPage that follows
            // We request FilePage 123, there's a FilePage 122 allocated to MemPage 34, then we try to allocate 35 for 123, which will allow, if needed,
            //  one file write operation for both pages
            // Only a slot the clock would take itself (ADR-007): TryAcquire does not read the counter, so this took a page at counter 5 in no lap at all, and
            // every sequential walk went through the hot pages beside it.
            // PS-25: probation over its target gives up its oldest page first; the clock's pages are not touched for it.
            if (!forced && TryTakeFromProbation(minActiveEpoch, false, out memPageIndex, out evictedFilePageIndex, out evictedTag))
            {
                pi = Slot(memPageIndex);
                found = true;
            }

            // The adjacency path takes only a clock page at counter 0: a probation page is the probation queue's to take.
            if (!found && !forced && filePageIndex > 0 && _directory.TryGet(filePageIndex - 1, out var prevMemPageIndex)
                && ((prevMemPageIndex + 1) < MemPagesCount))
            {
                memPageIndex = prevMemPageIndex + 1;
                pi = Slot(memPageIndex);
                if (pi.ClockSweepCounter == 0 && pi.ProbationTag == 0 && TryAcquire(memPageIndex, minActiveEpoch, -1, out evictedFilePageIndex, out evictedTag))
                {
                    found = true;
                }
            }

            // Parse the PageInfo array following the clock-sweep algorithm
            // Basically it's a circular parsing that find the first entry with a counter equals to 0, if the entry is not, then it's decremented (until it reaches
            //  0). When a page is access, its counter is incremented but capped to PageInfo.ClockSweepMaxValue.
            // If we can't find a page fitting this conditions, we do one more loop finding the first available page
            if (found == false)
            {
                long attempts = 0;
                while (!forced && attempts < firstPassMax)
                {
                    memPageIndex = AdvanceClockHand();
                    pi = Slot(memPageIndex);

                    // PS-25: the clock passes over a probation page, neither taking nor ageing it: the probation queue decides it.
                    if (pi.ProbationTag != 0)
                    {
                        attempts++;
                        continue;
                    }

                    // If the counter is 0, the page is candidate for eviction, try to acquire it
                    if (pi.ClockSweepCounter == 0)
                    {
                        if (TryAcquire(memPageIndex, minActiveEpoch, -1, out evictedFilePageIndex, out evictedTag))
                        {
                            found = true;
                            break;
                        }
                    }

                    // Decrement the counter for this page and loop
                    pi.DecrementClockSweepCounter();
                    attempts++;
                }

                // PS-25: the clock served nothing — every page of it hot or held. Probation gives up its oldest page whatever its size.
                if (!found && !forced && TryTakeFromProbation(minActiveEpoch, true, out memPageIndex, out evictedFilePageIndex, out evictedTag))
                {
                    pi = Slot(memPageIndex);
                    found = true;
                }

                // Should almost never happen, right. ...right?
                // But if it is, loop one more time, same thing, but ignoring the ClockSweepCounter, take the first page available
                if (found == false && !forced)
                {
                    var visits = attempts;
                    if (cursor < 0)
                    {
                        cursor = _clockSweepCurrentIndex.Value;
                    }

                    // A lap is exactly N visits, so its census counts each slot once: the round that ends a lap may be shorter.
                    attempts = 0;
                    var passMax = Math.Min(secondPassMax, pageCount - lapVisits);
                    while (attempts < passMax)
                    {
                        memPageIndex = cursor;
                        cursor = cursor + 1 == pageCount ? 0 : cursor + 1;
                        pi = Slot(memPageIndex);

                        // Counted before the slot is tried: the lap's census.
                        if (pi.PageState != PageState.Free)
                        {
                            if (HasWritebackDebt(memPageIndex))
                            {
                                lapDirty++;
                            }

                            if (pi.AccessEpoch >= minActiveEpoch)
                            {
                                lapEpochHeld++;
                            }
                        }

                        if (TryAcquire(memPageIndex, minActiveEpoch, -1, out evictedFilePageIndex, out evictedTag))
                        {
                            found = true;
                            break;
                        }

                        // Decrement the counter for this page and loop — a clock page's: a probation page's counter is its reference state (PS-25), never aged.
                        if (pi.ProbationTag == 0)
                        {
                            pi.DecrementClockSweepCounter();
                        }

                        attempts++;
                    }

                    if (!found)
                    {
                        Interlocked.Add(ref FailedSweepVisitsForTests, visits + attempts);
                        lapVisits += attempts;
                    }
                }

                if (!found)
                {
                    var lapComplete = lapVisits >= pageCount;
                    if (lapComplete)
                    {
                        dirtyCount = lapDirty;
                        epochCount = lapEpochHeld;
                        lapVisits = 0;
                        lapDirty = 0;
                        lapEpochHeld = 0;
                    }

                    // Backpressure span wraps the strategy wait. Suppressed by default alongside the other PageCache.* kinds, so zero cost unless
                    // the user explicitly opts in for cache-pressure analysis.
                    var bpScope = TyphonEvent.BeginPageCacheBackpressure();
                    if (backpressureSince == 0)
                    {
                        backpressureSince = Stopwatch.GetTimestamp();
                        overload.Start(ServedUnderPressure);
                    }

                    NotePressure();   // EP-03: transactions refresh their epoch on the shorter cadence while it lasts (#1230)

                    try
                    {
                        bpScope.RetryCount = bpCtx.RetryCount;
                        bpScope.DirtyCount = dirtyCount;
                        bpScope.EpochCount = epochCount;

                        ++_metrics.BackpressureWaitCount;
                        CountBackpressureRound();
                        if (lapComplete)
                        {
                            // High-water marks, kept because this is the ONLY place the engine looks at the cache while it is
                            // actually under pressure. Every other gauge samples between units of work, when nothing holds an
                            // epoch and the numbers are uninformative by construction — which is exactly how a run can report
                            // zero epoch-held pages in its census for 57,000 ticks and then die naming 17,164 of them.
                            if (dirtyCount > PeakBackpressureDebt) { PeakBackpressureDebt = dirtyCount; }
                            if (epochCount > PeakBackpressureEpochHeld) { PeakBackpressureEpochHeld = epochCount; }

                            LogBackpressure(Logger, _metrics.BackpressureWaitCount, dirtyCount, epochCount, bpCtx.RetryCount,
                                bpCtx.WaitContext.Remaining.TotalMilliseconds);
                        }

                        // CK-14 (#1382): the checkpoint's hook does not wait for a slot only its own cycle frees; the cycle writes instead.
                        // At a lap's end: above the sweep floor a lap is several rounds, and evictable slots further along the clock serve the hook.
                        if (t_noBackpressureWaitDepth > 0 && lapComplete)
                        {
                            throw new BackpressureCheckpointDeferral();
                        }

                        // #1230: a walk holding only slot-reference pins waits with its epoch moved on, so it no longer protects what others tag meanwhile.
                        var refreshed = false;
                        if (t_refreshableWaitDepth > 0 && EntityAccessor.LiveIndexCursors == 0)
                        {
                            ChunkBasedSegment<PersistentStore>.RefreshWarmCacheEpoch(EpochManager.RefreshScope());
                            Interlocked.Increment(ref RefreshedWaits);
                            refreshed = true;
                        }
                        else if (t_restartableOpenDepth > 0 && t_publishSince == 0 && EntityAccessor.LiveIndexCursors == 0)
                        {
                            // #1230: an entity open does not wait with its pin. It unwinds to its start and moves its epoch there (RestartableOpenDepth),
                            // its restarts bounded together by one back-pressure timeout from its first round. From the first round, not the lap's end:
                            // above the sweep floor a lap is several rounds, each a wait the open would make with its pin.
                            // Past the timeout the restarts go on while the cache serves pages (S1): slow, not stuck.
                            t_openBudget.Start(ServedUnderPressure);
                            var timeouts = TimeoutOptions.Current;
                            if (t_openBudget.Allows(timeouts.PageCacheBackpressureTimeout, timeouts.PageCacheOverloadWaitCeiling, ServedUnderPressure,
                                    out var openExtended))
                            {
                                if (openExtended)
                                {
                                    Interlocked.Increment(ref _overloadWaitExtensions);
                                }

                                Interlocked.Increment(ref RestartedOpens);
                                throw new BackpressureOpenRestart();
                            }

                            ThrowBackpressureTimeout(t_openBudget.Waited);
                        }
                        else if (t_indexRestartArmed && OlcLatchHeld.Count == 0 && t_noBackpressureWaitDepth == 0 && EntityAccessor.LiveIndexCursors == 0
                                 && Stopwatch.GetElapsedTime(t_publishSince) < TimeoutOptions.Current.CommitPublishBackpressureTimeout)
                        {
                            // #1382: a publish's B+Tree write that has changed nothing yet does not wait with its pin either. It unwinds to its entry, which
                            // moves the epoch there and runs it again, within the publish's own bound (AP-03); past it, the wait below reports the publish.
                            // Disarmed before the throw: the unwind runs the write's finally blocks (a deferred-node reclaim among them), and a round
                            // there must wait, not throw a second restart through a half-done free. The entry catches by its own local, not the flag.
                            t_indexRestartArmed = false;
                            Interlocked.Increment(ref RestartedIndexWrites);
                            throw new BackpressureIndexRestart(this);
                        }

                        // Demand-driven flush, every round as before, a draw's included: wake the checkpoint manager so dirty pages get written to
                        // disk → DecrementDirty → SignalPageAvailable → waiter wakes, and let go of the spatial queries' pinned pages. Not once per lap:
                        // above 524 288 slots a lap is many rounds, and the remedies must not wait for it.
                        OnBackpressure?.Invoke();

                        // PS-24 (#1382): a thread that would wait here with its epoch pinned may hold the cache's floor, and nothing tagged since its
                        // pin can be evicted for it: it takes a reserved slot instead, finishes, and moves its epoch. A wait that moved its epoch
                        // does not hold the floor, and waits — unless it holds a lock pinned threads wait on (FloorInheritDepth): their pins hold the cache
                        // whatever its own epoch does, and only its finishing releases them.
                        if ((!refreshed || t_floorInheritDepth > 0) && TryDrawReserve(minActiveEpoch, out var reservedSlot))
                        {
                            memPageIndex = reservedSlot;
                            pi = Slot(reservedSlot);
                            evictedFilePageIndex = -1;
                            drawn = true;
                        }
                        else
                        {
                            // #831: a commit before its append that holds every slot a wait could get back is refused at once, never left to time out. Only
                            // after a whole lap in which no page was served to anyone: the check counts what is held for good, and errs toward the wait.
                            if (lapComplete && !refreshed && t_publishSince == 0 && t_commitMarks is { } commitMarks && commitMarks.Owner == this)
                            {
                                var served = ServedUnderPressure;
                                lapsUnserved = served == lapServed ? lapsUnserved + 1 : 0;
                                lapServed = served;
                                if (lapsUnserved >= CommitRefusalUnservedLaps)
                                {
                                    ThrowIfTheCommitHoldsTheCache(commitMarks);
                                }
                            }

                            // The timeout is honoured only at the end of a lap (#1137): a page that stays evictable is found before the allocation
                            // gives up, whatever the cache size or the configured timeout — so the timeout can be overrun by at most one lap. Until
                            // then a strategy that gives up just does not wait.
                            if (!_backpressureStrategy.OnPressure(ref bpCtx, dirtyCount, epochCount) && lapComplete)
                            {
                                // AP-03: past a commit's WAL append, a give-up cannot roll the commit back, only stop the engine. The publish waits on, a
                                // fresh PageCacheBackpressureTimeout at a time, up to CommitPublishBackpressureTimeout from the end of its append.
                                var publishSince = t_publishSince;
                                var limit = TimeoutOptions.Current.CommitPublishBackpressureTimeout;
                                if (publishSince != 0 && Stopwatch.GetElapsedTime(publishSince) < limit)
                                {
                                    Interlocked.Increment(ref _publishBackpressureExtensions);
                                    LogPublishBackpressureWaitExtended(Logger, dirtyCount, epochCount, Stopwatch.GetElapsedTime(publishSince).TotalMilliseconds,
                                        limit.TotalMilliseconds);
                                    bpCtx = new BackpressureContext(bpCtx.ResourcePath, TimeoutOptions.Current.PageCacheBackpressureTimeout);
                                }
                                else if (publishSince == 0
                                         && overload.AllowsPastTimeout(TimeoutOptions.Current.PageCacheBackpressureTimeout,
                                             TimeoutOptions.Current.PageCacheOverloadWaitCeiling, ServedUnderPressure))
                                {
                                    Interlocked.Increment(ref _overloadWaitExtensions);
                                    // S1 (#1382): pages were served during this timeout, so the engine is slow, not stuck: the wait goes on, a fresh
                                    // timeout at a time, and the work goes through. The health state reports it.
                                    LogOverloadWaitExtended(Logger, dirtyCount, epochCount, overload.Waited.TotalMilliseconds);
                                    bpCtx = new BackpressureContext(bpCtx.ResourcePath, TimeoutOptions.Current.PageCacheBackpressureTimeout);
                                }
                                else
                                {
                                    // The whole wait, extensions included, not its last timeout.
                                    ThrowBackpressureTimeout(publishSince != 0 || overload.Since != 0
                                        ? Stopwatch.GetElapsedTime(backpressureSince)
                                        : TimeoutOptions.Current.PageCacheBackpressureTimeout - bpCtx.WaitContext.Remaining);
                                }
                            }
                        }
                    }
                    finally
                    {
                        NoteBackpressureWait(Stopwatch.GetTimestamp() - backpressureSince);
                        bpScope.Dispose();
                    }

                    if (!drawn)
                    {
                        continue;
                    }
                }
            }

            // Test-only (#1382, EvictionGuardDepthForProcess): the reclaimed slot sits out a quarantine, inaccessible, and an older one serves instead.
            // Before the reserve takes it, so a reserved slot has sat out its quarantine: a drawn one goes straight to its new page.
            var displacedSlot = memPageIndex;
            var evictionGuard = _evictionGuard;
            if (!drawn && evictionGuard != null)
            {
                if (!evictionGuard.Exchange(ref memPageIndex))
                {
                    continue;   // the quarantine is filling: it kept the slot, look for another
                }

                pi = Slot(memPageIndex);
            }

            // PS-24 (#1382): while the reserve is short, the slot found refills it and the allocation looks for another. Not a slot that ends a wait:
            // its waiter would wait again for the next one, and a pinned waiter would draw back the slot it had found.
            if (!drawn && backpressureSince == 0 && TryStockReserve(memPageIndex))
            {
                if (evictedFilePageIndex >= 0)
                {
                    TyphonEvent.EmitPageEvicted(evictedFilePageIndex, 0);
                    RecordEvicted(evictedFilePageIndex, evictedTag);
                }

                continue;
            }

            ++_metrics.TotalMemPageAllocatedCount;
            NoteAllocated();

            // Record the eviction as a zero-duration marker span, parented under the enclosing PageCacheAllocatePage scope via TLS. Default-
            // suppressed alongside the other PageCache.* kinds — when the profiler is off or this kind is suppressed the whole call
            // dead-code-eliminates in Tier 1. evictedFilePageIndex < 0 means we claimed a slot that was previously Free (no displacement).
            if (evictedFilePageIndex >= 0)
            {
                // Phase 5: dirtyBit reflects whether the displaced page was dirty at eviction time (still under the lock that gates clean reuse).
                var dirtyBit = (byte)(HasWritebackDebt(displacedSlot) ? 1 : 0);
                TyphonEvent.EmitPageEvicted(evictedFilePageIndex, dirtyBit);
            }

            if (Options.PagesDebugPattern)
            {
                Span<int> pageAddr;
                unsafe
                {
                    pageAddr = new Span<int>(GetMemPageAddress(memPageIndex), PageSize / sizeof(int));
                }
                int i;
                for (i = 0; i < PageHeaderSize >> 2; i++)
                {
                    pageAddr[i] = (filePageIndex << 16) | 0xFF00 | i;
                }

                for (int j = 0; j < PageRawDataSize >> 2; j++, i++)
                {
                    pageAddr[i] = (filePageIndex << 16) | j;
                }
            }

            MissBeforePublishProbe?.Invoke(filePageIndex);

            // The slot's key, written as late as possible: a lookup paused on this slot in its old chain can reach it, so it should carry the new
            // key only just before it is published (the hit path validates it anyway, PS-15). The directory chains slots by this key (PS-17).
            pi.FilePageIndex = filePageIndex;

            // PS-25: the clock or probation, decided now — the page the slot gave up goes to its set's ghost list, a ghost hit for this one moves the
            // probation target — and set before the publish, so the first requester to find the page finds its placement.
            if (_probation != null)
            {
                PlaceLoad(memPageIndex, filePageIndex, drawn ? -1 : evictedFilePageIndex, evictedTag);
            }

            // Publish. From here a concurrent request for the same file page finds this slot, but it is not ready (PS-15) until the caller, which
            // owns it, has prepared it. There might have been a concurrent allocation for this FilePage, so we Get or Add and check which MemPage is set
            var newMemPageIndex = _directory.GetOrAdd(filePageIndex, memPageIndex);

            // If the returned one is different, another thread beat us, we need to clean up what we did here and consider the other one
            if (newMemPageIndex != memPageIndex)
            {
                // Undo the page allocation, we are not going to use it
                UnplaceLoad(pi);
                pi.StateSyncRoot.EnterExclusiveAccess(ref WaitContext.Null);
                pi.FilePageIndex = -1;
                pi.PageState = PageState.Free;
                DropReadTask(memPageIndex, pi);
                pi.ResetClockSweepCounter();
                pi.StateSyncRoot.ExitExclusiveAccess();

                // PS-15: the winner owns that slot and prepares it. We must not read into it, reset its CRC flag or replace its read task.
                memPageIndex = newMemPageIndex;
                owner = false;
                Interlocked.Increment(ref _metrics.FreeMemPageCount);   // TryAcquire took it when it claimed our slot, which is Free again
                _metrics.TotalMemPageAllocatedCount--;
                return true;
            }

            owner = true;
            return true;
        }
    }

    /// <summary>
    /// Reclaims slot <paramref name="memPageIndex"/> when PS-01 allows it, leaving it Allocating for the caller. <paramref name="probationPage"/> ≥ 0 is a
    /// probation take's: the slot must still hold that page, on probation, under its lock — popped from the queue, it may have been promoted or reloaded
    /// since. <paramref name="evictedFilePage"/> is the page the slot held, -1 for a free slot, and <paramref name="evictedTag"/> its probation tag (PS-25),
    /// cleared here: both read under the slot's lock, for the ghost lists.
    /// </summary>
    private bool TryAcquire(int memPageIndex, long minActiveEpoch, int probationPage, out int evictedFilePage, out byte evictedTag)
    {
        evictedFilePage = -1;
        evictedTag = 0;
        var info = Slot(memPageIndex);

        // First pass, check without locking (we won't bother to acquire the lock if the page is not in Free or Idle state)
        var state = info.PageState;
        if (state != PageState.Free && state != PageState.Idle)
        {
            return false;
        }

        // Don't evict pages that are slot-referenced, actively written, still dirty, or epoch-protected.
        // Two-layer protection: SlotRefCount prevents eviction of pages with live accessor slots (short-term),
        // EBR epoch protection prevents eviction of recently-accessed pages (long-term, bounded by re-stamp).
        if (state == PageState.Idle)
        {
            if (info.SlotRefCount > 0 || info.ActiveChunkWriters > 0 || info.DirtyCounter > 0 || HasDebt(info))
            {
                return false;
            }
            if (info.AccessEpoch >= minActiveEpoch)
            {
                return false;
            }
        }

        // Second pass, under lock
        ReclaimBeforeLockProbe?.Invoke(memPageIndex);
        try
        {
            var wc = WaitContext.FromTimeout(TimeoutOptions.Current.PageCacheLockTimeout);
            if (!info.StateSyncRoot.EnterExclusiveAccess(ref wc))
            {
                ThrowHelper.ThrowLockTimeout("PageCache/TryAcquire", TimeoutOptions.Current.PageCacheLockTimeout);
            }

            // We need to check the state again, because another thread might have changed between the first and second pass
            if (info.PageState is PageState.Free or PageState.Idle)
            {
                if (probationPage >= 0 && (info.FilePageIndex != probationPage || info.ProbationTag == 0))
                {
                    return false;
                }

                // Drop the slot's read task if it completed successfully. A failed one stays: the slot's next owner overwrites or drops it. Not for a
                // slot claimed since the first pass: its read is its owner's, and its requesters complete it — short-read check included (#1201).
                if (Volatile.Read(ref info.ReadPending) && _readTasks.TryGetValue(memPageIndex, out var readTask) && readTask.IsCompletedSuccessfully)
                {
                    DropReadTask(memPageIndex, info);
                }

                // PS-15: withdraw "ready" BEFORE re-checking the epoch, with a full fence between the two. A requester tags AccessEpoch (a full-fence
                // CAS) and then re-reads SlotReady and FilePageIndex, so one of us sees the other: either the re-check below finds the requester's tag
                // and backs off, or the requester finds the slot not ready and looks the page up again. Without it, a tag landing between the re-check
                // and the FilePageIndex reset below would hand the requester a slot that is being reclaimed. Restored on every back-off.
                // Only on a slot this lock holds Free or Idle, whose "ready" no one else writes. Another thread may have claimed the slot since the
                // first pass: it is then Allocating, and its owner sets "ready" without this lock — a withdraw and restore here would put back the
                // value read before the owner's write and erase it, leaving the page published and never ready (#1201).
                var wasReady = Volatile.Read(ref info.SlotReady);
                Volatile.Write(ref info.SlotReady, false);
                Interlocked.MemoryBarrier();
                ReclaimReadyWithdrawnProbe?.Invoke(memPageIndex);

                // Re-check all protection layers under lock (may have changed since first pass)
                if (info.PageState == PageState.Idle && (info.SlotRefCount > 0 || info.ActiveChunkWriters > 0 || info.DirtyCounter > 0 || HasDebt(info)
                                                         || Volatile.Read(ref info.AccessEpoch) >= minActiveEpoch))
                {
                    Volatile.Write(ref info.SlotReady, wasReady);
                    return false;
                }

                // Idle page is still referenced in the cache directory, so we remove it
                if (info.PageState == PageState.Idle)
                {
                    var unpublished = _directory.TryRemove(info.FilePageIndex, memPageIndex);
                    Debug.Assert(unpublished, "An Idle slot is the one published for its page.");
                }
                // Reset the seqlock ModificationCounter to a known EVEN (quiescent) value as the slot is repurposed. The counter is per-slot memory, never
                // reset elsewhere — TryLatch/Unlatch only increment it (parity-preserving) and the page-clear path deliberately PRESERVES it. So a slot whose
                // prior occupant left an ODD value (e.g. an OLC-only page that never touched the counter, over stale/loaded memory) would hand that odd value
                // to the fresh page, making it look permanently "write-in-progress": CopyPageWithSeqlock then spin-waits the full 100 ms skip timeout on a page
                // no one is writing, every checkpoint cycle. A page loaded from disk immediately overwrites this with its persisted (even) counter; a freshly
                // grown page keeps the 0. Done under StateSyncRoot with the slot detached from any accessor (Idle/Free, ACW==0, not dirty), so no reader races.
                unsafe
                {
                    ((PageBaseHeader*)(_memPagesAddr + memPageIndex * (long)PageSize))->ModificationCounter = 0;
                }
                info.ResetClockSweepCounter();
                evictedFilePage = info.FilePageIndex;
                info.FilePageIndex = -1;
                info.AccessEpoch = 0;  // Clear epoch tag on reallocation

                // PS-25: the page leaves probation with its slot.
                var probationTag = info.ProbationTag;
                if (probationTag != 0 && info.TryClearProbation(probationTag))
                {
                    evictedTag = probationTag;
                    Interlocked.Decrement(ref _probationCount.Value);
                }

                // The writeback pair carries over to the next occupant (PS-10): the guards above proved the two equal, and the next modification bumps
                // WritebackGen past them, so the new page is owed exactly when it should be. Resetting them to 0 is what used to let a capture published
                // late for the previous occupant — a checkpoint's, after SavePages had already settled the page and it was evicted — set CapturedGen
                // above the new occupant's WritebackGen: debt nothing could ever discharge, and a slot pinned for good.
                Debug.Assert(Volatile.Read(ref info.WritebackGen) == Volatile.Read(ref info.CapturedGen), "Reclaiming a slot that owes a writeback.");
                // PS-16: no debt, so no bit. A discharge that raced in may have left one set; clear it now rather than leave it to the checkpoint.
                ClearDebtBit(memPageIndex);
                // PS-15: SlotReady stays false (withdrawn above) until the new owner has prepared the slot — written before the owner publishes it,
                // so nobody who finds it there can see an older "ready".
                info.PageState = PageState.Allocating;
                Interlocked.Decrement(ref _metrics.FreeMemPageCount);
                Debug.Assert(info.ExclusiveLatchDepth == 0);
                Debug.Assert(info.SlotRefCount == 0, $"Page evicted with SlotRefCount={info.SlotRefCount}");
                return true;
            }
            else
            {
                return false;
            }
        }
        finally
        {
            info.StateSyncRoot.ExitExclusiveAccess();
        }
    }
    
    /// <param name="drainedByCheckpoint">The set ends by ReleaseDirtyMarks, never SaveChanges: the checkpoint writes its pages (PS-21).</param>
    public ChangeSet CreateChangeSet(bool drainedByCheckpoint = false) => new(this) { DrainedByCheckpoint = drainedByCheckpoint };

    // ─── ChangeSet pool ────────────────────────────────────────────────────────────────
    // Fence-tick parallel phases create one ChangeSet per chunk (FencePrep + FenceMigrate × chunkCount × tickRate ≈ thousands per second). Pool them via a
    // ConcurrentBag — bag uses thread-local internal storage so Rent/Return is lock-free in the common case (per-worker pool slot). The ChangeSet's owner
    // PagedMMF reference is stable across reuse cycles, so a rented ChangeSet behaves identically to a freshly-allocated one after ClearForReuse.
    private readonly ConcurrentBag<ChangeSet> _changeSetPool = new();

    /// <summary>
    /// Rent a reusable <see cref="ChangeSet"/> from the per-engine pool, falling back to a fresh allocation when the pool is empty. Caller must call
    /// <see cref="ReturnChangeSet"/> exactly once when done; pages tracked by the rented ChangeSet must have their dirty marks resolved
    /// (via ReleaseDirtyMarks / Reset) BEFORE returning, otherwise the next renter will receive stale state. A rented set is drained by the checkpoint
    /// (<see cref="ChangeSet.DrainedByCheckpoint"/>): it is never saved.
    /// </summary>
    public ChangeSet RentChangeSet() => _changeSetPool.TryTake(out var cs) ? cs : new ChangeSet(this) { DrainedByCheckpoint = true };

    /// <summary>
    /// Return a previously-rented <see cref="ChangeSet"/> to the pool. Clears the local tracking buffers via <see cref="ChangeSet.ClearForReuse"/>;
    /// caller is responsible for having resolved dirty marks beforehand.
    /// </summary>
    public void ReturnChangeSet(ChangeSet cs)
    {
        if (cs == null)
        {
            return;
        }

        cs.ClearForReuse();
        _changeSetPool.Add(cs);
    }

    /// <summary>
    /// Acquire exclusive latch on an epoch-protected page (Idle → Exclusive).
    /// Re-entrant: if already exclusively held by the current thread, increments
    /// a counter and returns true. This is needed because multiple chunks on the
    /// same page may be latched independently (e.g., in VariableSizedBufferAccessor.NextChunk).
    /// </summary>
    internal bool TryLatchPageExclusive(int memPageIndex)
    {
        var pi = Slot(memPageIndex);

        // Re-entrant fast path: already latched by this thread — skip StateSyncRoot entirely
        if (pi.PageExclusiveLatch.IsLockedByCurrentThread)
        {
            pi.ExclusiveLatchDepth++;
            return true;
        }

        // New acquisition: check page state under StateSyncRoot
        var wc = WaitContext.FromTimeout(TimeoutOptions.Current.PageCacheLockTimeout);
        if (!pi.StateSyncRoot.EnterExclusiveAccess(ref wc))
        {
            ThrowHelper.ThrowLockTimeout("PageCache/LatchPageExclusive", TimeoutOptions.Current.PageCacheLockTimeout);
        }

        try
        {
            if (pi.PageState != PageState.Idle)
            {
                return false;
            }

            pi.PageState = PageState.Exclusive;
        }
        finally
        {
            pi.StateSyncRoot.ExitExclusiveAccess();
        }

        // Acquire the latch (records thread ownership atomically)
        pi.PageExclusiveLatch.EnterExclusiveAccess(ref WaitContext.Null);
        pi.ExclusiveLatchDepth = 0;

        // Seqlock: signal modification in progress (even -> odd).
        //
        // NOT for atomicity. SL-05 guarantees a single writer — the counter is only ever touched under the exclusive latch, so there is no RMW race to
        // protect against. Interlocked is used here purely as a FENCE.
        //
        // The ordering that matters is against the checkpoint reader, which runs the seqlock protocol with no latch at all (CopyPageWithSeqlock). SL-02
        // requires the odd counter to be visible BEFORE any of the caller's page writes; otherwise the reader can load an even counter, memcpy a page that
        // already contains new data, re-read the still-even counter and accept a torn snapshot as valid. A plain `++` does not establish that on either the
        // hardware or the JIT: arm64 permits StoreStore reordering, and the .NET memory model permits ordinary writes to be reordered outright ("the effects
        // of ordinary reads and writes can be reordered as long as that preserves single-thread consistency").
        //
        // A release store (Volatile.Write) does NOT work here — release keeps EARLIER accesses from sinking below the store, and what this site needs is to
        // stop LATER stores rising above it. That is the opposite direction, and it is why this site and the closing one in UnlatchPageExclusive use
        // different primitives despite looking symmetric. Only a full fence gives StoreStore-after, and Interlocked.Increment is one instruction of it.
        //
        // An `if (!X86Base.IsSupported)` barrier would also be wrong here: it folds away on x64 and leaves the JIT unconstrained (#579).
        unsafe
        {
            var headerAddr = (PageBaseHeader*)(_memPagesAddr + (memPageIndex * (long)PageSize));
            Interlocked.Increment(ref headerAddr->ModificationCounter);
        }

        return true;
    }

    /// <summary>
    /// Release exclusive latch on an epoch-protected page (Exclusive → Idle).
    /// Decrements the re-entrance counter; only transitions to Idle when it reaches zero.
    /// </summary>
    internal void UnlatchPageExclusive(int memPageIndex)
    {
        var pi = Slot(memPageIndex);

        if (pi.ExclusiveLatchDepth > 0)
        {
            pi.ExclusiveLatchDepth--;
            return;
        }

        // Seqlock: signal modification complete (odd -> even).
        //
        // SL-03: every page write must be visible BEFORE the counter goes even, or a reader can observe an even counter while the last data stores are still
        // in flight and accept a torn snapshot. "Prior stores visible before this store" IS release semantics, so unlike the opening increment this site
        // needs no full fence — Volatile.Write expresses exactly the requirement, and costs nothing on x64 (plain mov under TSO; stlr on arm64).
        //
        // As at the open site, atomicity is not the point: SL-05 gives us a single writer, so the read-increment-write below cannot race. The plain read is
        // safe because we are reading back our own store from the matching TryLatchPageExclusive.
        //
        // The exclusive-latch release below is a fence too, but it happens AFTER the counter store, which is the wrong side — Linux's write_sequnlock places
        // its smp_wmb() before the counter bump for exactly this reason (#579).
        unsafe
        {
            var headerAddr = (PageBaseHeader*)(_memPagesAddr + (memPageIndex * (long)PageSize));
            Volatile.Write(ref headerAddr->ModificationCounter, headerAddr->ModificationCounter + 1);
        }

        pi.PageExclusiveLatch.ExitExclusiveAccess();

        pi.StateSyncRoot.EnterExclusiveAccess(ref WaitContext.Null);
        pi.PageState = PageState.Idle;
        // Reset epoch tag so the page becomes evictable immediately.
        // The exclusive latch already protected the page during writes;
        // once unlatched, epoch protection is no longer needed.
        pi.AccessEpoch = 0;
        pi.StateSyncRoot.ExitExclusiveAccess();
    }

    // ═══════════════════════════════════════════════════════════════
    // CRC Verification
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Lazily verifies the CRC32C checksum of a cached page. Called from <see cref="RequestPageEpoch"/>
    /// after the page data is ready. Skips verification for: already-verified pages, RecoveryOnly mode,
    /// root page (file page 0), and never-checkpointed pages (CRC == 0).
    /// On mismatch: in <see cref="PageChecksumVerification.RecoverySuspect"/> mode the page is recorded for post-apply resolution (heal or RB-04 loud-fail) and
    /// accepted; otherwise (OnLoad) it throws <see cref="PageCorruptionException"/> — there is no FPI repair (the rebuild net replaces it).
    /// </summary>
    private unsafe void EnsurePageVerified(int memPageIndex)
    {
        var pi = Slot(memPageIndex);

        // Already verified this load cycle (fast path, unlocked — once set true it stays true until the slot is reloaded, where CrcVerified is reset to false).
        if (pi.CrcVerified)
        {
            return;
        }

        // STO-10: serialize the check-and-set of CrcVerified — and the FPI repair that may overwrite the live page — under the page-state lock. A concurrent
        // writer must ALSO take StateSyncRoot to transition Idle→Exclusive before it can latch and mutate the page, so holding it here blocks writers for the
        // duration of verification, closing both the double-verify race and the verify-vs-concurrent-write race the unlocked check left open.
        pi.StateSyncRoot.EnterExclusiveAccess(ref WaitContext.Null);
        try
        {
            // Re-check under the lock: another thread may have verified (or reset) while we waited.
            if (pi.CrcVerified)
            {
                return;
            }

            // RecoveryOnly mode: skip on-load checks (recovery heals torn pages via the rebuild net + suspect-page resolution, RB-01/RB-04)
            if (_pageChecksumVerification == PageChecksumVerification.RecoveryOnly)
            {
                pi.CrcVerified = true;
                return;
            }

            // Root page (file page 0) uses a different header format — skip
            if (pi.FilePageIndex <= 0)
            {
                pi.CrcVerified = true;
                return;
            }

            // Read stored CRC from the page header
            var pageAddr = (PageBaseHeader*)(_memPagesAddr + (memPageIndex * (long)PageSize));
            var storedCrc = pageAddr->PageChecksum;
            var pageSpan = new ReadOnlySpan<byte>((byte*)pageAddr, PageSize);

            // CRC == 0 means the page has never been checkpointed — skip. The sentinel only applies to whole-page
            // checksumming: a page carrying a per-sector footer was definitionally written by the stamping path, so its
            // checksum field is a footer CRC that may legitimately be any value including zero.
            var sectorCount = PageSectorFooter.ReadSectorCount(pageSpan);
            if (storedCrc == 0 && sectorCount == 0)
            {
                pi.CrcVerified = true;
                return;
            }

            if (VerifyPageImage(pageSpan, out var computedCrc))
            {
                pi.CrcVerified = true;
                return;
            }

            // RecoverySuspect mode: record the torn page and accept it for now — never throw, never FPI-repair. The engine's post-apply resolution
            // (DatabaseEngine.ResolveSuspectPrimaryPages) classifies each: a derived page is rebuilt (RB-01); an orphaned primary page was in-window-replaced
            // and is healed; a primary page still holding a live chunk fails the open loudly (RB-04). This is what lets recovery proceed without FPI.
            if (_pageChecksumVerification == PageChecksumVerification.RecoverySuspect)
            {
                _suspectPages.TryAdd(pi.FilePageIndex, 0);
                pi.CrcVerified = true;
                return;
            }

            // CRC mismatch in a non-recovery mode (OnLoad) — unrecoverable corruption. There is no FPI repair: a torn checkpointed page is healed during recovery by
            // the rebuild net (RB-01 derived rebuild, CK-09 occupancy re-derive) or fails the open loudly via suspect resolution (RB-04, the RecoverySuspect path above).
            throw new PageCorruptionException(pi.FilePageIndex, storedCrc, computedCrc);
        }
        finally
        {
            pi.StateSyncRoot.ExitExclusiveAccess();
        }
    }

    /// <summary>
    /// Stamps a page image's identity and integrity fields immediately before it is written to disk.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two things are stamped. The page's own <b>logical index</b>, which makes a misdirected write — a page landing at the
    /// wrong file offset — detectable with certainty; without it such a write is invisible, because the page's checksum is
    /// perfectly valid and it is simply the wrong page.
    /// </para>
    /// <para>
    /// And the <b>checksum</b>, in whichever form the page declared at initialisation. A page that declared per-sector
    /// geometry gets one CRC32C per sector plus a currency stamp, and its <c>PageChecksum</c> field becomes a CRC over that
    /// footer — so the array protecting the sectors is itself protected. A page that declared none keeps the single
    /// whole-page checksum. The per-sector form is not merely finer, it is also <i>cheaper</i>: independent CRC chains
    /// break the <c>crc32</c> instruction's 3-cycle latency dependency that makes one 8 KiB chain leave the execution unit
    /// mostly idle.
    /// </para>
    /// <para>
    /// Callers must have advanced <see cref="PageBaseHeader.ChangeRevision"/> first — the per-sector currency stamp is
    /// derived from it.
    /// </para>
    /// </remarks>
    /// <param name="page">The page image about to be written.</param>
    /// <param name="logicalPageIndex">The page's logical file-page index.</param>
    /// <param name="allowSectorFooter">
    /// <c>false</c> for A/B protected pages. They are already covered against a torn write by their twin, so the finer
    /// granularity buys nothing, and keeping them on the whole-page checksum leaves the pair-selection predicate untouched.
    /// </param>
    internal static void StampPageForWrite(Span<byte> page, int logicalPageIndex, bool allowSectorFooter = true)
    {
        PageSectorFooter.StampFilePageIndex(page, logicalPageIndex);

        var sectors = allowSectorFooter ? PageSectorFooter.ReadSectorCount(page) : 0;
        if (sectors > 0)
        {
            PageSectorFooter.Stamp(page, sectors);
            return;
        }

        var crc = Crc32CUtil.ComputeSkipping(page, PageBaseHeader.PageChecksumOffset, PageBaseHeader.PageChecksumSize);
        MemoryMarshal.Write(page[PageBaseHeader.PageChecksumOffset..], in crc);
    }

    /// <summary>
    /// Verifies a page image the same way <see cref="StampPageForWrite"/> stamped it, honouring the page's own declared
    /// geometry so a reader never has to consult a directory to know how to check a page.
    /// </summary>
    /// <param name="page">The page image.</param>
    /// <param name="computed">Receives the computed whole-page checksum when the page uses that form; <c>0</c> otherwise.</param>
    /// <returns><c>true</c> when the page verifies.</returns>
    internal static bool VerifyPageImage(ReadOnlySpan<byte> page, out uint computed)
    {
        var sectors = PageSectorFooter.ReadSectorCount(page);
        if (sectors == 0)
        {
            computed = Crc32CUtil.ComputeSkipping(page, PageBaseHeader.PageChecksumOffset, PageBaseHeader.PageChecksumSize);
            return computed == MemoryMarshal.Read<uint>(page[PageBaseHeader.PageChecksumOffset..]);
        }

        computed = 0;
        Span<bool> sectorOk = stackalloc bool[PageSectorFooter.MaxSectorCount];
        PageSectorFooter.Verify(page, sectors, sectorOk, out var failed);
        return failed == 0;
    }

    /// <summary>
    /// Reads a full page directly from the data file into the destination buffer.
    /// Used by <see cref="WalRecovery"/> for torn page detection during crash recovery.
    /// </summary>
    internal void ReadPageDirect(int filePageIndex, Span<byte> destination)
        => RandomAccess.Read(_readHandle ?? _fileHandle, destination, filePageIndex * (long)PageSize);

    /// <summary>
    /// Writes a full page directly to the data file from the source buffer (used by the structural / direct-write paths).
    /// Also updates the tracked file size if the write extends beyond the current end of file.
    /// </summary>
    internal void WritePageDirect(int filePageIndex, ReadOnlySpan<byte> source) => IssueDataFileWrite(filePageIndex, 1, source);

    /// <summary>
    /// The synchronous half of the data-file write chokepoint (BKP-01): with <see cref="IssueDataFileWriteAsync"/>, the only code that calls
    /// <c>RandomAccess.Write*</c> on the data file. Every page the engine writes passes through one of the two, so whatever must see every write
    /// (the change map and write gate of online backup) lives here and nowhere else.
    /// </summary>
    /// <param name="filePageIndex">The first file page written.</param>
    /// <param name="pageCount">How many consecutive pages <paramref name="source"/> holds.</param>
    /// <param name="source">The bytes, <paramref name="pageCount"/> pages long.</param>
    private void IssueDataFileWrite(int filePageIndex, int pageCount, ReadOnlySpan<byte> source)
    {
        PageWriteInterceptor?.Invoke(filePageIndex);   // test-only crash injection; throws to abort mid-write
        var pageOffset = filePageIndex * (long)PageSize;
        var gated = DataFileWriteTracking.GateEnabled;
        var token = gated ? _writeGate.EnterShared() : default;
        try
        {
            long deadline = 0;
            BeforeDataFileWrite(filePageIndex, pageCount, ref deadline);
            RandomAccess.Write(_fileHandle, source, pageOffset);
        }
        finally
        {
            if (gated)
            {
                _writeGate.ExitShared(token);
            }
        }

        TrackFileGrowth(pageOffset + pageCount * (long)PageSize);
    }

    /// <summary>
    /// What every data-file write does inside the write gate, before it is issued (BKP-01): mark its pages in the change map, then let an online
    /// backup preserve the pages it still needs (copy-before-write). <paramref name="deadline"/> is the write's copy-before-write budget (0 until the
    /// hook starts it): one per write, shared by every run of a <see cref="SavePages"/> batch (BKP-12). Never throws, but for a test probe.
    /// </summary>
    private void BeforeDataFileWrite(int filePageIndex, int pageCount, ref long deadline)
    {
        if (DataFileWriteTracking.MapEnabled)
        {
            Volatile.Read(ref _changeMap).Set(filePageIndex, pageCount);
        }

        Volatile.Read(ref _writeHook)?.BeforeWrite(filePageIndex, pageCount, ref deadline);
        DataFileWriteProbe?.Invoke(filePageIndex, pageCount);
        Interlocked.Add(ref _dataFilePagesWritten, pageCount);
    }

    /// <summary>Pages written to the data file since the open (every write funnels through <see cref="BeforeDataFileWrite"/>). Diagnostic.</summary>
    internal long DataFilePagesWritten => Interlocked.Read(ref _dataFilePagesWritten);

    /// <summary>Pages the page cache read from the data file since the open. Diagnostic.</summary>
    internal long DataFilePagesRead => Interlocked.Read(ref _dataFilePagesRead);

    private long _dataFilePagesWritten;
    private long _dataFilePagesRead;

    /// <summary>
    /// The asynchronous half of the data-file write chokepoint (BKP-01), used by <see cref="SavePageInternal"/>. It does not advance the
    /// tracked file size (PS-08: <see cref="SavePages"/> does, once the batch is durable).
    /// </summary>
    /// <param name="filePageIndex">The first file page written.</param>
    /// <param name="source">The bytes, a whole number of pages, read by the OS until the returned task completes.</param>
    private ValueTask IssueDataFileWriteAsync(int filePageIndex, ReadOnlyMemory<byte> source)
        => RandomAccess.WriteAsync(_fileHandle, source, filePageIndex * (long)PageSize);

    /// <summary>
    /// Maps a logical file-page index to the on-disk byte offset to read it from. The identity mapping by default; a
    /// derived store overrides it for A/B-paired pages (CK-05) whose current content alternates between two physical
    /// slots — e.g. the meta pair, where logical page 0 reads from the current slot. Used on the cold page-cache miss.
    /// </summary>
    protected virtual long MapReadOffset(int filePageIndex) => filePageIndex * (long)PageSize;

    /// <summary>
    /// Whether a file page is persisted outside the normal checkpoint dirty-write path (its durability is owned
    /// elsewhere) and must therefore be skipped by <see cref="CollectDirtyMemPageIndices"/>. False by default; a
    /// derived store returns true for its A/B-paired protected pages (CK-05 meta pair), written only by the
    /// alternation path. Defence-in-depth: such pages are never DC-marked, but this guarantees they are never written
    /// in-place at their slot-A offset by a checkpoint.
    /// </summary>
    protected virtual bool IsExternallyPersisted(int filePageIndex) => false;

    /// <summary>
    /// Hook for the protected-page (CK-05) write redirect. When <paramref name="filePageIndex"/> is a protected segment-
    /// directory page, a derived store writes <paramref name="image"/> to the page's alternate slot (stamping
    /// <c>PairGeneration = gen+1</c> + a fresh CRC), fsyncs, and flips the in-memory current slot — returning <c>true</c>
    /// so the caller skips the normal in-place write + CRC. Base: not protected → <c>false</c> (caller writes in place).
    /// <paramref name="image"/> is the page's live or staging buffer and is mutated in place (generation + checksum).
    /// Called from both write paths (<see cref="SavePages"/> structural, <see cref="WritePagesForCheckpoint"/> checkpoint).
    /// </summary>
    protected virtual unsafe bool TryPersistProtectedPage(int filePageIndex, byte* image) => false;

    /// <summary>
    /// Whether a file page is a protected segment-directory page (CK-05, C2) — i.e. its writes must be redirected to an
    /// alternate slot. Lets the structural-save path partition such pages out before coalescing contiguous in-place writes.
    /// Base: false. A derived store returns true for any page currently registered in its directory-pair state.
    /// </summary>
    protected virtual bool IsProtectedPage(int filePageIndex) => false;

    // ─── Page-counter census (CP-13 / #817) ──────────────────────────────────────────────────────────────────────
    // Read with the workload QUIESCENT. That is the whole point: while anything is in flight, a counter that is too
    // high is indistinguishable from one that is legitimately busy, which is why an ACW leak survived 5 000+ tests
    // and only surfaced as a WalBackPressureTimeout ten minutes into a demo run.

    /// <summary>Live <see cref="PageInfo.ActiveChunkWriters"/> for a page. Non-zero at quiesce proves a leaked registration.</summary>
    internal int ActiveChunkWritersOf(int memPageIndex) => Volatile.Read(ref Slot(memPageIndex).ActiveChunkWriters);

    /// <summary>Live <see cref="PageInfo.SlotRefCount"/> for a page: the chunk-accessor windows holding it.</summary>
    internal int SlotRefCountOf(int memPageIndex) => Volatile.Read(ref Slot(memPageIndex).SlotRefCount);

    /// <summary>Slots in the page cache. Diagnostic.</summary>
    internal int CacheSlotCount => MemPagesCount;

    /// <summary>Slots an epoch scope holds now — tagged at or after the lowest pinned epoch. Diagnostic, O(cache).</summary>
    internal int CountEpochProtectedPages()
    {
        var minActive = EpochManager.MinActiveEpoch;
        var n = 0;
        for (var i = 0; i < MemPagesCount; i++)
        {
            if (Volatile.Read(ref Slot(i).AccessEpoch) >= minActive)
            {
                n++;
            }
        }

        return n;
    }

    /// <summary>Slots a chunk accessor's window holds by reference count (PS-01, PS-19) — unevictable whatever the epoch. Diagnostic, O(cache).</summary>
    internal int CountPagesWithSlotReferences()
    {
        var n = 0;
        for (var i = 0; i < MemPagesCount; i++)
        {
            if (Volatile.Read(ref Slot(i).SlotRefCount) > 0)
            {
                n++;
            }
        }

        return n;
    }

    /// <summary>Pages holding a writer registration. Must be zero at quiesce (CP-13).</summary>
    internal int CountPagesWithActiveChunkWriters()
    {
        var n = 0;
        for (var i = 0; i < MemPagesCount; i++)
        {
            if (Volatile.Read(ref Slot(i).ActiveChunkWriters) != 0)
            {
                n++;
            }
        }
        return n;
    }

    /// <summary>Live <see cref="PageInfo.DirtyCounter"/> for a page.</summary>
    internal int DirtyCounterOf(int memPageIndex) => Volatile.Read(ref Slot(memPageIndex).DirtyCounter);

    /// <summary>Pages still dirty, the cache size, and the lowest dirty page index (-1 if none).</summary>
    internal (int Dirty, int Total, int FirstDirtyPage) CountDirtyPages()
    {
        var n = 0;
        var first = -1;
        for (var i = 0; i < MemPagesCount; i++)
        {
            if (Volatile.Read(ref Slot(i).DirtyCounter) > 0)
            {
                n++;
                if (first < 0)
                {
                    first = i;
                }
            }
        }
        return (n, MemPagesCount, first);
    }

    /// <summary>
    /// Records that this page's bytes changed, so the next checkpoint must write it and no one may evict it until then.
    /// </summary>
    /// <remarks>
    /// The whole writeback contract is this one bump. It is idempotent in effect (any number of modifications between two
    /// captures owe exactly one write) but strictly ordered against the capture: a bump that lands after the checkpoint
    /// sampled <see cref="PageInfo.WritebackGen"/> leaves the page owed, which is precisely CP-04's re-dirty defence.
    /// Callers that also need eviction protection for a mutation still in flight take a ChangeSet mark on top — that is a
    /// separate concern and a separate field.
    /// </remarks>
    internal void MarkPageModified(int memPageIndex)
    {
        var pi = Slot(memPageIndex);
        Interlocked.Increment(ref pi.WritebackGen);
        RaiseDebtBit(memPageIndex);
    }

    /// <summary>
    /// The cache slot holding <paramref name="address"/>, a pointer into a cached page: its offset in the cache, so a hot writer that holds a pointer
    /// records its page (<see cref="MarkPageModified"/>) without a page lookup.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal unsafe int MemPageIndexOf(byte* address)
    {
        var memPageIndex = (int)((address - _memPagesAddr) >> PageSizePow2);
        Debug.Assert((uint)memPageIndex < (uint)MemPagesCount, "the address is not in the page cache");
        return memPageIndex;
    }

    /// <summary>
    /// Publishes that the bytes this page held at <paramref name="capturedGen"/> are durable on the data file.
    /// </summary>
    /// <remarks>
    /// Monotonic: a stale or duplicate publication can never walk <see cref="PageInfo.CapturedGen"/> backwards, so two
    /// writers racing on the same page settle on the newer capture rather than resurrecting an older one. Called only
    /// after the fsync that made <paramref name="capturedGen"/>'s bytes durable (CP-03).
    /// </remarks>
    internal void MarkCaptured(int memPageIndex, long capturedGen)
    {
        var pi = Slot(memPageIndex);
        SpinWait sw = default;
        while (true)
        {
            var current = Volatile.Read(ref pi.CapturedGen);
            if (current >= capturedGen)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref pi.CapturedGen, capturedGen, current) == current)
            {
                if (!HasDebt(pi))
                {
                    SettleDebtBit(memPageIndex, pi);
                }

                if (Volatile.Read(ref pi.DirtyCounter) == 0 && !HasDebt(pi))
                {
                    _backpressureStrategy.SignalPageAvailable();
                }
                return;
            }

            sw.SpinOnce();
        }
    }

    /// <summary>Whether this page holds bytes that are not yet on the data file.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool HasWritebackDebt(int memPageIndex) => HasDebt(Slot(memPageIndex));

    /// <inheritdoc cref="HasWritebackDebt"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasDebt(PageInfo pi) => Volatile.Read(ref pi.WritebackGen) != Volatile.Read(ref pi.CapturedGen);

    // ─── Writeback-debt bitmap (PS-16, #1127) ────────────────────────────────────────────────────────────────────
    // Lets the checkpoint find the slots that owe a writeback without visiting every slot. The generations stay the truth: eviction and every
    // "is this page owed" decision read them, never the bit. The bit only has to be a superset — set whenever the slot owes — and is kept so by
    // a store-buffer pairing: a writer bumps the generation (a full fence) then reads the bit; a discharge clears the bit (a full fence) then
    // reads the generations. Whatever the interleaving, one of the two sees the other, so the bit ends set whenever the debt is there.

    /// <summary>Sets the slot's debt bit, after the caller has bumped its generation. Reads first, so a page already owed costs a shared read.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RaiseDebtBit(int memPageIndex)
    {
        ref var word = ref _debtBits[memPageIndex >> 6];
        var mask = 1L << memPageIndex;   // The shift count is taken mod 64.
        if ((Volatile.Read(ref word) & mask) != 0)
        {
            return;
        }

        if ((Interlocked.Or(ref word, mask) & mask) == 0)
        {
            Interlocked.Increment(ref _debtPageCount.Value);
        }
    }

    /// <summary>Clears the slot's debt bit, counting the transition if this call made it.</summary>
    private void ClearDebtBit(int memPageIndex)
    {
        ref var word = ref _debtBits[memPageIndex >> 6];
        var mask = 1L << memPageIndex;
        if ((Volatile.Read(ref word) & mask) == 0)
        {
            return;
        }

        if ((Interlocked.And(ref word, ~mask) & mask) != 0)
        {
            Interlocked.Decrement(ref _debtPageCount.Value);
        }
    }

    /// <summary>
    /// Clears the bit of a slot found owing nothing, then re-checks: a writer that bumped the generation meanwhile may have read the bit as set
    /// and left it, so the bit goes back if the slot owes again. Two discharges crossing can leave a bit set with no debt behind it; the next
    /// <see cref="CollectDirtyMemPageIndices"/> clears it.
    /// </summary>
    private void SettleDebtBit(int memPageIndex, PageInfo pi)
    {
        DebtSettleProbe?.Invoke(memPageIndex);
        ClearDebtBit(memPageIndex);
        // The full fence between the clear and the re-check. Interlocked.And is one when it ran; the barrier also covers the early-out, where it did not.
        Interlocked.MemoryBarrier();
        DebtReCheckProbe?.Invoke(memPageIndex);
        if (HasDebt(pi))
        {
            RaiseDebtBit(memPageIndex);
        }
    }

    /// <summary>Sets a slot's debt bit whether or not it owes anything — a bit outliving its debt, as two crossing discharges can leave. Test seam.</summary>
    internal void RaiseDebtBitForTests(int memPageIndex) => RaiseDebtBit(memPageIndex);

    /// <summary>Whether the slot's debt bit is set. Test seam.</summary>
    internal bool IsDebtBitSetForTests(int memPageIndex) => (Volatile.Read(ref _debtBits[memPageIndex >> 6]) & (1L << memPageIndex)) != 0;

    /// <summary>The maintained count of set debt bits. Test seam.</summary>
    internal int DebtPageCountForTests => Volatile.Read(ref _debtPageCount.Value);

    /// <summary>The set debt bits, counted from the bitmap. Test seam: at quiescence it equals <see cref="DebtPageCountForTests"/>.</summary>
    internal int CountSetDebtBitsForTests()
    {
        var n = 0;
        foreach (var word in _debtBits)
        {
            n += BitOperations.PopCount((ulong)word);
        }
        return n;
    }

    /// <summary>Live <see cref="PageInfo.WritebackGen"/> for a page. Diagnostic.</summary>
    internal long WritebackGenOf(int memPageIndex) => Volatile.Read(ref Slot(memPageIndex).WritebackGen);

    /// <summary>Live <see cref="PageInfo.CapturedGen"/> for a page. Diagnostic.</summary>
    internal long CapturedGenOf(int memPageIndex) => Volatile.Read(ref Slot(memPageIndex).CapturedGen);

    /// <summary>Pages owing a writeback, i.e. modified since their last durable capture. Diagnostic.</summary>
    internal int CountPagesWithWritebackDebt()
    {
        var n = 0;
        for (var i = 0; i < MemPagesCount; i++)
        {
            if (HasWritebackDebt(i))
            {
                n++;
            }
        }
        return n;
    }

    /// <summary>
    /// Percentage (0-100) of the page cache's slots that owe a writeback.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Denominated in TOTAL slots, not resident ones. The question this answers is "can the next allocation find a slot
    /// to take", and a Free slot is as available as an evictable one — measuring against residency would report 100 %
    /// on a cache that is mostly empty and trigger checkpoints on a database that has barely started.
    /// </para>
    /// <para>
    /// Reads the count of set debt bits (PS-16), so it costs the same at any cache size (#1127): it used to scan every slot, every 250 ms while
    /// the dirty-page trigger is armed. The count is not a counter of modifications — it moves only when a bit flips, which is the clean→owed
    /// edge a maintained counter could not see — so it cannot drift. It may over-count: a bit can outlive its debt until the next checkpoint
    /// collects it. And it can dip for an instant while a writer and a discharge cross, hence the clamp.
    /// </para>
    /// </remarks>
    internal int WritebackDebtPercent()
    {
        // Reads no slot record, only the count; zero once the store is disposed.
        if (_slots == null || MemPagesCount == 0)
        {
            return 0;
        }

        var owed = Math.Max(0, Volatile.Read(ref _debtPageCount.Value));
        return (int)((owed * 100L) / MemPagesCount);
    }

    /// <summary>Lowest-indexed resident (non-Free) page, or -1. Test seam.</summary>
    /// <remarks>
    /// Tests that need "a real page" must ask for one rather than inventing an index: a synthetic index runs off the end
    /// of the live page-state array and tears the host down instead of failing an assertion.
    /// </remarks>
    internal int FirstResidentPage()
    {
        for (var i = 0; i < MemPagesCount; i++)
        {
            if (Slot(i).PageState != PageState.Free && Slot(i).FilePageIndex > 0)
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>Lowest-indexed resident page owing a writeback, or -1. Diagnostic / test seam.</summary>
    internal int FirstPageWithWritebackDebt()
    {
        for (var i = 0; i < MemPagesCount; i++)
        {
            if (Slot(i).PageState != PageState.Free && HasWritebackDebt(i))
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>Total page-cache slots, resident or not. Diagnostic.</summary>
    internal int PageCacheSlotCountForDiagnostics => _slots?.Count ?? 0;

    /// <summary>Highest writeback-debt page count observed while the cache was under back-pressure. Diagnostic.</summary>
    internal int PeakBackpressureDebt;

    /// <summary>Highest epoch-held page count observed while the cache was under back-pressure. Diagnostic.</summary>
    /// <remarks>
    /// Epoch holds are bounded by how long a scope stays open, not by anything the storage layer does — so unlike debt or
    /// writer registrations, this number cannot be brought down by checkpointing harder. A high value here means some
    /// scope is living long enough to pin everything it has touched, and the fix is in the scope's lifetime.
    /// </remarks>
    internal int PeakBackpressureEpochHeld;

    /// <summary>
    /// Longest time one allocation has waited under back-pressure so far, in <see cref="Stopwatch"/> ticks: from its first round that found no slot to the
    /// end of its latest wait. Diagnostic: against <c>PageCacheBackpressureTimeout</c>, the margin a workload has before an allocation times out.
    /// </summary>
    internal long PeakBackpressureWaitTicks;

    private void NoteBackpressureWait(long ticks)
    {
        var current = Volatile.Read(ref PeakBackpressureWaitTicks);
        while (ticks > current)
        {
            var seen = Interlocked.CompareExchange(ref PeakBackpressureWaitTicks, ticks, current);
            if (seen == current)
            {
                return;
            }

            current = seen;
        }
    }

    /// <summary>
    /// The full unevictability breakdown, taken in ONE pass so the parts are mutually consistent.
    /// </summary>
    /// <remarks>
    /// A page is unevictable if ANY of the five holds, so the individual counts overlap and do not sum — <c>Unevictable</c>
    /// is the union and is the only one that answers "how much of the cache is unavailable". Reporting the parts
    /// separately is what distinguishes the failure modes: writeback debt means the checkpoint is behind, ACW means a
    /// writer is mid-mutation, a dirty mark means a write set still in flight (a transaction's, a cleanup drain's), and epoch means some scope is old
    /// enough to pin everything touched since it opened — which, unlike the others, is bounded by transaction LIFETIME rather than by anything the
    /// storage layer does. <c>EpochOnly</c> counts the pages nothing else holds: what a refreshed epoch alone would free. Marks were not counted
    /// before #1382, and a cache 7,887 pages under them read as epoch-held.
    /// </remarks>
    internal (int Debt, int Acw, int SlotRef, int EpochHeld, int Marked, int EpochOnly, int Unevictable, int Total) CountUnevictablePages()
    {
        var slots = _slots;
        if (slots == null)
        {
            return (0, 0, 0, 0, 0, 0, 0, 0);
        }

        var minActiveEpoch = EpochManager?.MinActiveEpoch ?? long.MaxValue;
        int debt = 0, acw = 0, slotRef = 0, epochHeld = 0, marked = 0, epochOnly = 0, unevictable = 0, total = 0;

        // Read through the local: a diagnostic (the demo's census, a test) may call this after the store is disposed, which nulls the field.
        for (var i = 0; i < slots.Count; i++)
        {
            var pi = slots[i];
            if (pi.PageState is PageState.Free or PageState.Reserved)
            {
                continue;
            }

            total++;
            var d = Volatile.Read(ref pi.WritebackGen) != Volatile.Read(ref pi.CapturedGen);
            var a = Volatile.Read(ref pi.ActiveChunkWriters) != 0;
            var s = Volatile.Read(ref pi.SlotRefCount) > 0;
            var e = Volatile.Read(ref pi.AccessEpoch) >= minActiveEpoch;
            var m = Volatile.Read(ref pi.DirtyCounter) > 0;

            if (d) { debt++; }
            if (a) { acw++; }
            if (s) { slotRef++; }
            if (e) { epochHeld++; }
            if (m) { marked++; }
            if (e && !(d || a || s || m)) { epochOnly++; }
            if (d || a || s || e || m) { unevictable++; }
        }

        return (debt, acw, slotRef, epochHeld, marked, epochOnly, unevictable, total);
    }

    /// <summary>
    /// Whole laps in which no page was served to anyone, before a commit that holds the cache is refused (#831): long enough for any thread that is still
    /// working to give back a slot it only references.
    /// </summary>
    internal const int CommitRefusalUnservedLaps = 2;

    /// <summary>
    /// #831: throws <see cref="TransactionExceedsPageCacheException"/> when the waiting commit itself holds every slot a wait could get back, so its wait
    /// could never end. Held for good while it waits: the pages its change set marks, which only its own thread releases (PS-05a), and — when its pin is
    /// the cache's floor — every page tagged since that pin, since a wait that keeps its pin does not move the floor and every later tag is younger.
    /// A page held by slot references or a live chunk writer counts too, owed a write or not, since the checkpoint skips a page under a writer (CP-11):
    /// neither carries an owner, and the commit's own accessors hold their windows' pages that way, but the caller asks only after
    /// <see cref="CommitRefusalUnservedLaps"/> laps in which no page was served, which a thread still working would have ended by letting one go.
    /// Writeback debt alone and other owners' marks are counted as able to come back, so the check errs toward the wait.
    /// </summary>
    private void ThrowIfTheCommitHoldsTheCache(ChangeSet commitMarks)
    {
        var epochs = EpochManager;
        var pinned = epochs is { IsCurrentThreadInScope: true } ? epochs.CurrentThreadPinnedEpoch : 0;
        var holdsFloor = pinned != 0 && pinned <= epochs.MinActiveEpoch;

        // One pass: a page is held when the commit's pin keeps it, or when slot references or a live writer do and no mark does; the commit's own marks are
        // added after, those the pass did not already count.
        int pinnedPages = 0, referencedPages = 0;
        for (var i = 0; i < MemPagesCount; i++)
        {
            var pi = Slot(i);
            if (pi.PageState is PageState.Free or PageState.Reserved)
            {
                continue;
            }

            if (holdsFloor && Volatile.Read(ref pi.AccessEpoch) >= pinned)
            {
                pinnedPages++;
            }
            else if ((Volatile.Read(ref pi.SlotRefCount) > 0 || Volatile.Read(ref pi.ActiveChunkWriters) > 0) && Volatile.Read(ref pi.DirtyCounter) == 0)
            {
                // Owed a write too, it stays: the checkpoint skips a page under a live writer (CP-11).
                referencedPages++;
            }
        }

        var held = pinnedPages + referencedPages;
        var marks = commitMarks.EnumerateMarkedPages();
        while (marks.MoveNext())
        {
            if (!holdsFloor || Volatile.Read(ref Slot(marks.Current).AccessEpoch) < pinned)
            {
                held++;
            }
        }

        if (held >= MemPagesCount - ReservedSlotCount)
        {
            Interlocked.Increment(ref RefusedOversizedCommits);
            ThrowHelper.ThrowTransactionExceedsPageCache(held, MemPagesCount, commitMarks.MarkedPageCount, pinnedPages);
        }
    }

    /// <summary>Commits refused by <see cref="ThrowIfTheCommitHoldsTheCache"/>, process-wide (tests).</summary>
    internal static long RefusedOversizedCommits;

    /// <summary>
    /// Test seam: called on the throwing thread just before a back-pressure timeout throws, while the pins that held the cache are still in place — a stress
    /// test reads <see cref="EpochManager.DescribePinnedThreads"/> there to name the thread holding the floor. Null outside such a test.
    /// </summary>
    internal static Action<PagedMMF> BackpressureTimeoutObserverForTests;

    /// <summary>
    /// The back-pressure timeout, with the cache's breakdown taken in one pass at the throw (#1382): what held the slots, not only the lap census's
    /// debt and epoch counts, which leave marks out and count every epoch-tagged page as epoch-held. One pass over the cache, against a wait of seconds.
    /// </summary>
    [DoesNotReturn]
    internal void ThrowBackpressureTimeout(TimeSpan waited)
    {
        BackpressureTimeoutObserverForTests?.Invoke(this);
        var census = CountUnevictablePages();
        ThrowHelper.ThrowPageCacheBackpressureTimeout(census.Debt, census.EpochHeld, waited, EpochManager?.ActiveSlotCount ?? 0,
            EpochManager != null ? EpochManager.GlobalEpoch - EpochManager.MinActiveEpoch : 0, census.Marked, census.EpochOnly, census.SlotRef);
    }

    /// <summary>
    /// Every reason a slot cannot be evicted, counted once per slot and per reason (a slot can have several), plus the slots none of them holds: what a
    /// back-pressure timeout's two counts leave out. A diagnostic: one pass over the cache.
    /// </summary>
    internal string DescribeEvictionBlockers()
    {
        var slots = _slots;
        if (slots == null)
        {
            return "no cache";
        }

        var minActiveEpoch = EpochManager?.MinActiveEpoch ?? long.MaxValue;
        int free = 0, allocating = 0, exclusive = 0, idle = 0, slotRef = 0, acw = 0, dirtyMarks = 0, debt = 0, epochHeld = 0, evictable = 0, reserved = 0;
        for (var i = 0; i < slots.Count; i++)
        {
            var pi = slots[i];
            switch (pi.PageState)
            {
                case PageState.Free:
                    free++;
                    continue;
                case PageState.Reserved:
                    reserved++;
                    continue;
                case PageState.Allocating:
                    allocating++;
                    continue;
                case PageState.Exclusive:
                    exclusive++;
                    continue;
            }

            idle++;
            var s = Volatile.Read(ref pi.SlotRefCount) > 0;
            var a = Volatile.Read(ref pi.ActiveChunkWriters) > 0;
            var m = Volatile.Read(ref pi.DirtyCounter) > 0;
            var d = HasDebt(pi);
            var e = Volatile.Read(ref pi.AccessEpoch) >= minActiveEpoch;
            if (s) { slotRef++; }
            if (a) { acw++; }
            if (m) { dirtyMarks++; }
            if (d) { debt++; }
            if (e) { epochHeld++; }
            if (!(s || a || m || d || e)) { evictable++; }
        }

        return $"slots {slots.Count:N0}: free {free:N0}, reserved {reserved:N0} of {_reserveTarget:N0} ({ReserveDraws:N0} drawn), allocating {allocating:N0}, "
               + $"exclusive {exclusive:N0}, idle {idle:N0} — of the idle: slot-referenced "
               + $"{slotRef:N0}, active writers {acw:N0}, dirty marks {dirtyMarks:N0}, writeback debt {debt:N0}, epoch-held {epochHeld:N0} (min active epoch "
               + $"{minActiveEpoch}), evictable {evictable:N0}";
    }

    /// <summary>The file pages of the slots something holds a slot reference on. A diagnostic: one pass over the cache.</summary>
    internal List<int> SlotReferencedFilePages()
    {
        var result = new List<int>();
        var slots = _slots;
        for (var i = 0; slots != null && i < slots.Count; i++)
        {
            var pi = slots[i];
            if (pi.PageState != PageState.Free && Volatile.Read(ref pi.SlotRefCount) > 0)
            {
                result.Add(pi.FilePageIndex);
            }
        }

        return result;
    }

    /// <summary>Pages holding outstanding mutator marks. At quiesce this must be zero — see the conservation rule.</summary>
    internal int CountPagesWithDirtyMarks()
    {
        var n = 0;
        for (var i = 0; i < MemPagesCount; i++)
        {
            if (Volatile.Read(ref Slot(i).DirtyCounter) != 0)
            {
                n++;
            }
        }
        return n;
    }

    /// <summary>
    /// Takes one mutator mark on a page: it is being modified, and the modifier will release the mark when it is done.
    /// </summary>
    /// <remarks>
    /// Also records the modification (<see cref="MarkPageModified"/>) — every mark implies changed bytes, and keeping the
    /// two together here means no caller can take a mark and forget to owe the write.
    /// </remarks>
    internal void IncrementDirty(int memPageIndex)
    {
        var pi = Slot(memPageIndex);
        Debug.Assert(pi.PageState is PageState.Exclusive or PageState.Idle, "We can't increment the dirty counter for a page that is not Exclusive or Idle.");
        if (DirtyTracePage == memPageIndex)
        {
            RecordDcTrace(+1);
        }
        Interlocked.Increment(ref pi.WritebackGen);
        RaiseDebtBit(memPageIndex);
        Interlocked.Increment(ref pi.DirtyCounter);
    }

    /// <summary>
    /// Releases one mutator mark. Only the ChangeSet that took the mark may call this, and it must release exactly as many
    /// as it took — the writeback obligation is <see cref="PageInfo.WritebackGen"/>'s business, never this counter's.
    /// </summary>
    internal void DecrementDirty(int memPageIndex)
    {
        var pi = Slot(memPageIndex);
        if (DirtyTracePage == memPageIndex)
        {
            RecordDcTrace(-1);
        }
        var newVal = Interlocked.Decrement(ref pi.DirtyCounter);
        Debug.Assert(newVal >= 0, $"DirtyCounter went negative on page {memPageIndex}: a mark was released twice, or by someone who never took it.");
        if (newVal == 0 && !HasWritebackDebt(memPageIndex))
        {
            _backpressureStrategy.SignalPageAvailable();
        }
    }

    /// <summary>
    /// Atomically increments the <see cref="PageInfo.ActiveChunkWriters"/> counter for a page.
    /// Spins while ACW is negative (sentinel = checkpoint snapshot in progress on this page).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void IncrementActiveChunkWriters(int memPageIndex)
    {
        if (AcwTracePage == memPageIndex)
        {
            RecordAcwTrace(+1);
        }
        ref var acw = ref Slot(memPageIndex).ActiveChunkWriters;
        SpinWait sw = default;
        while (true)
        {
            var current = acw;
            if (current < 0)
            {
                // Checkpoint is copying this page (~250ns). Spin until done.
                sw.SpinOnce();
                continue;
            }

            if (Interlocked.CompareExchange(ref acw, current + 1, current) == current)
            {
                return;
            }
            sw.SpinOnce();
        }
    }

    /// <summary>
    /// Atomically decrements the <see cref="PageInfo.ActiveChunkWriters"/> counter for a page.
    /// Called by <see cref="ChunkAccessor{TStore}.CommitChanges"/> and <see cref="ChunkAccessor{TStore}.EvictSlot"/>
    /// when a dirty slot is flushed to the <see cref="ChangeSet"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void DecrementActiveChunkWriters(int memPageIndex)
    {
        if (AcwTracePage == memPageIndex)
        {
            RecordAcwTrace(-1);
        }
        Interlocked.Decrement(ref Slot(memPageIndex).ActiveChunkWriters);
    }

    // ─── #817 ACW balance tracing ────────────────────────────────────────────────────────────────────────────────
    // Reading the code found four balanced paths and no leak, yet the counter demonstrably never returns to zero.
    // So: make the leak name its own call site. Every increment and decrement for ONE page is bucketed by call
    // stack; any signature whose increments outnumber its decrements IS the unbalanced path. Off unless a page is
    // selected, and deliberately not thread-safe beyond the lock — this is a diagnostic, not a shipping feature.

    /// <summary>Page to trace ACW increments/decrements for, or -1 (off). Diagnostic only (#817).</summary>
    internal static int AcwTracePage = -1;

    private static readonly object AcwTraceLock = new();
    private static readonly Dictionary<string, (int Inc, int Dec)> AcwTraceBuckets = [];

    private static void RecordAcwTrace(int delta)
    {
        // Skip the two frames of this helper and its caller so the signature starts at the code that actually
        // decided to register a writer.
        var key = FormatStack(new StackTrace(2, false), 6);
        lock (AcwTraceLock)
        {
            AcwTraceBuckets.TryGetValue(key, out var e);
            AcwTraceBuckets[key] = delta > 0 ? (e.Inc + 1, e.Dec) : (e.Inc, e.Dec + 1);

            // Outstanding-increment ledger. The bucket table above cannot pair anything — increments and
            // decrements have structurally different stacks — but this can: push on increment, pop on decrement,
            // and whatever survives to a QUIESCED end of run is, by definition, an increment that was never
            // released. That set names the leaking call site directly.
            if (delta > 0)
            {
                AcwOutstanding.Add(key);
            }
            else if (AcwOutstanding.Count > 0)
            {
                AcwOutstanding.RemoveAt(AcwOutstanding.Count - 1);
            }
        }
    }

    private static readonly List<string> AcwOutstanding = [];

    // ─── DirtyCounter balance tracing ────────────────────────────────────────────────────────────────────────────
    // Same ledger, applied to DC. DC is exactly conserved (PS-05), but DecrementDirtyByDelta CLAMPS at zero, so in
    // Release an over-decrement is absorbed while a MISSING decrement leaks permanently. That asymmetry is why a leak
    // here shows up as a dirty-page count that only ever climbs, and why the surviving increments at a quiesced end of
    // run are the ones worth reading.

    /// <summary>Page to trace DirtyCounter mutations for, or -1 (off). Diagnostic only.</summary>
    internal static int DirtyTracePage = -1;

    private static readonly List<string> DcOutstanding = [];

    private static void RecordDcTrace(int delta)
    {
        if (delta == 0)
        {
            return;
        }
        var key = delta > 0 ? FormatStack(new StackTrace(1, false), 7) : null;
        lock (AcwTraceLock)
        {
            for (var i = 0; i < Math.Abs(delta); i++)
            {
                if (delta > 0)
                {
                    DcOutstanding.Add(key);
                }
                else if (DcOutstanding.Count > 0)
                {
                    DcOutstanding.RemoveAt(DcOutstanding.Count - 1);
                }
            }
        }
    }

    /// <summary>DirtyCounter increment sites still outstanding at end of run — the leak, named.</summary>
    internal static string DescribeDirtyOutstanding()
    {
        lock (AcwTraceLock)
        {
            if (DcOutstanding.Count == 0)
            {
                return "  (none outstanding — page balanced)";
            }
            var sb = new StringBuilder();
            foreach (var g in DcOutstanding.GroupBy(s => s).OrderByDescending(g => g.Count()))
            {
                sb.Append('\n').Append($"  LEAKED x{g.Count(),-4} {g.Key}");
            }
            return sb.ToString();
        }
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Diagnostic stack capture skips frames whose method metadata is unavailable.")]
    private static string FormatStack(StackTrace st, int limit)
    {
        var sb = new StringBuilder();
        var frames = Math.Min(limit, st.FrameCount);
        for (var i = 0; i < frames; i++)
        {
            var m = st.GetFrame(i)?.GetMethod();
            if (m == null)
            {
                continue;
            }
            if (i > 0)
            {
                sb.Append(" <- ");
            }
            sb.Append(m.DeclaringType?.Name).Append('.').Append(m.Name);
        }
        return sb.ToString();
    }

    /// <summary>Increment call sites still outstanding at end of run — the leak, named (#817).</summary>
    internal static string DescribeAcwOutstanding()
    {
        lock (AcwTraceLock)
        {
            if (AcwOutstanding.Count == 0)
            {
                return "  (none outstanding — page balanced)";
            }
            var sb = new StringBuilder();
            foreach (var g in AcwOutstanding.GroupBy(s => s).OrderByDescending(g => g.Count()))
            {
                sb.Append('\n').Append($"  LEAKED x{g.Count(),-4} {g.Key}");
            }
            return sb.ToString();
        }
    }

    /// <summary>Call-stack signatures whose ACW increments and decrements do not balance (#817).</summary>
    internal static string DescribeAcwImbalance()
    {
        lock (AcwTraceLock)
        {
            if (AcwTraceBuckets.Count == 0)
            {
                return "no ACW traces captured (set AcwTracePage)";
            }
            var sb = new StringBuilder();
            foreach (var kv in AcwTraceBuckets.OrderByDescending(k => k.Value.Inc - k.Value.Dec))
            {
                sb.Append('\n').Append($"  inc {kv.Value.Inc,6}  dec {kv.Value.Dec,6}  net {kv.Value.Inc - kv.Value.Dec,6}   {kv.Key}");
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// Releases <paramref name="delta"/> mutator marks that this caller previously took, in one CAS.
    /// </summary>
    /// <remarks>
    /// <para>
    /// O(1) regardless of <paramref name="delta"/>. A <see cref="ChangeSet"/> holds one mark per page and releases it here with a delta of 1:
    /// unlike <see cref="DecrementDirty"/>, this tolerates a store that has already been torn down (see below).
    /// </para>
    /// <para>
    /// Callers must pass exactly the number of marks they hold. The clamp at zero is a belt-and-braces guard against a
    /// caller that over-releases, not a licence to: an over-release is a conservation bug and the DEBUG assert below names
    /// it rather than absorbing it silently, which is how the old cap-to-1 primitive hid #385 for so long.
    /// </para>
    /// </remarks>
    internal void DecrementDirtyByDelta(int memPageIndex, int delta)
    {
        if (delta <= 0)
        {
            return;
        }

        // The page table is gone: the store was disposed while a unit of work was still open, which is legal and
        // deliberately exercised (a transaction outliving Dispose). There is no counter left to balance and nothing left
        // to protect, so releasing is vacuously complete. Checked here rather than at every call site because release is
        // the ONE operation that can legitimately arrive after teardown — a mark is taken while the store is alive by
        // construction, but it is returned whenever its owner happens to unwind.
        var slots = _slots;
        if (slots == null)
        {
            return;
        }

        var pi = slots[memPageIndex];
        SpinWait sw = default;
        while (true)
        {
            var current = Volatile.Read(ref pi.DirtyCounter);
            if (current == 0)
            {
                Debug.Assert(false, $"DirtyCounter release of {delta} on page {memPageIndex} found the counter already at 0 — marks were released by someone who did not take them.");
                return;
            }

            Debug.Assert(current >= delta, $"DirtyCounter release of {delta} on page {memPageIndex} exceeds the {current} outstanding marks — releasing marks taken by another owner.");
            var newVal = current > delta ? current - delta : 0;
            if (Interlocked.CompareExchange(ref pi.DirtyCounter, newVal, current) == current)
            {
                if (DirtyTracePage == memPageIndex)
                {
                    RecordDcTrace(newVal - current);
                }
                if (newVal == 0 && !HasDebt(pi))
                {
                    _backpressureStrategy.SignalPageAvailable();
                }
                return;
            }

            sw.SpinOnce();
        }
    }

    /// <summary>
    /// Flushes all pending writes to the underlying data file. Calls <c>RandomAccess.FlushToDisk</c> which issues an OS-level fsync.
    /// </summary>
    internal void FlushToDisk()
    {
        FlushToDiskInterceptor?.Invoke();   // test-only: records the fsync barrier for crash simulation
        // TestMode skips the physical fsync (FlushFileBuffers): a unit test lives in one process, so its writes remain visible via the OS page cache even
        // without a sync — the sync only matters for real power-loss durability, which same-process tests can't exercise (crash-simulation fixtures reproduce a
        // crash via interceptors + the clean-shutdown marker, not by dropping the OS cache). The interceptor above still fires, so barrier-counting crash tests
        // are unaffected. This is the single largest test-suite lever (fsync dominated wall-clock). Production and any fixture that leaves TestMode off still sync.
        if (!Options.TestMode && _fileHandle != null && !_fileHandle.IsInvalid)
        {
            RandomAccess.FlushToDisk(_fileHandle);
        }
    }

    /// <summary>
    /// Returns, in ascending order, the memory page indices of the pages that owe a writeback (PS-10). Approximate (no locking) — a page
    /// dirtied concurrently may be missed, which is safe because it is caught in the next checkpoint cycle; a modification that has returned is
    /// never missed.
    /// </summary>
    /// <remarks>
    /// Walks the debt bitmap (PS-16), not the slots: it reads one word per 64 slots and visits only the slots whose bit is set, so a large clean
    /// cache costs little (#1127). The generations decide, as before; a bit found without debt behind it is cleared on the way.
    /// </remarks>
    internal int[] CollectDirtyMemPageIndices()
    {
        // Empty once the store is disposed. The checkpoint thread and the engine's shutdown flush both run before it is.
        var slots = _slots;
        if (slots == null)
        {
            return [];
        }

        var bits = _debtBits;
        var dirty = new List<int>();
        var visits = 0;
        for (var w = 0; w < bits.Length; w++)
        {
            var word = Volatile.Read(ref bits[w]);
            while (word != 0)
            {
                var i = (w << 6) + BitOperations.TrailingZeroCount(word);
                word &= word - 1;
                visits++;

                var pi = slots[i];
                if (!HasDebt(pi))
                {
                    SettleDebtBit(i, pi);
                    continue;
                }

                if (pi.PageState != PageState.Free && !IsExternallyPersisted(pi.FilePageIndex))
                {
                    dirty.Add(i);
                }
            }
        }

        // Written once per call: these share the object with fields the hot paths read.
        DebtScanSlotVisits += visits;
        DebtScanWordVisits += bits.Length;
        return dirty.ToArray();
    }

    /// <summary>Slots <see cref="CollectDirtyMemPageIndices"/> has visited. Test seam: count, don't time.</summary>
    internal long DebtScanSlotVisits;

    /// <summary>Bitmap words <see cref="CollectDirtyMemPageIndices"/> has read. Test seam.</summary>
    internal long DebtScanWordVisits;

    /// <summary>Cumulative checkpoint page-skip counts by cause (#817). Diagnostic only.</summary>
    internal long CheckpointSkipAcw;

    /// <summary>Old tails a checkpoint left owed because the directory of their grow was not durable yet (CK-18). Diagnostic.</summary>
    internal long CheckpointSkipAwaitingDirectory;

    // CK-18: a grow's old tail, by file page, with the directory pages the grow wrote and the generation each had once it wrote them. Empty but for the
    // moments after a segment grows, so a checkpoint's test is one read.
    private readonly ConcurrentDictionary<int, DirectoryDependency[]> _directoryHolds = new();
    private int _directoryHoldCount;

    private readonly record struct DirectoryDependency(int FilePage, int MemPage, long Generation);

    /// <summary>
    /// Holds a grow's old tail back from every checkpoint write until each of <paramref name="directoryMemPageIndices"/> is durable at the generation it
    /// has now, the grow's (CK-18). The caller holds the tail's and the directory pages' latches, so no copy of the tail with its new link is in flight.
    /// </summary>
    internal void HoldForDirectory(int filePageIndex, ReadOnlySpan<int> directoryMemPageIndices)
    {
        var dependencies = new DirectoryDependency[directoryMemPageIndices.Length];
        for (var i = 0; i < dependencies.Length; i++)
        {
            var directory = Slot(directoryMemPageIndices[i]);
            dependencies[i] = new DirectoryDependency(directory.FilePageIndex, directoryMemPageIndices[i], Volatile.Read(ref directory.WritebackGen));
        }

        if (_directoryHolds.TryAdd(filePageIndex, dependencies))
        {
            Interlocked.Increment(ref _directoryHoldCount);
        }
        else
        {
            _directoryHolds[filePageIndex] = dependencies;
        }
    }

    /// <summary>Old tails held back for their grow's directory now (CK-18). Test seam.</summary>
    internal int DirectoryHoldCount => Volatile.Read(ref _directoryHoldCount);

    /// <summary>Whether a checkpoint would leave <paramref name="filePageIndex"/> owed for its grow's directory (CK-18). Test seam.</summary>
    internal bool IsHeldForDirectoryForTests(int filePageIndex) => HeldForDirectory(filePageIndex);

    /// <summary>
    /// Whether a checkpoint must leave <paramref name="filePageIndex"/> owed for now: a grow's old tail whose directory pages are not all durable as the
    /// grow left them (CK-18). The hold ends once each one's captured generation reaches the grow's — or the page left its slot, which only a page without
    /// writeback debt does, its debt discharged by a durable write.
    /// </summary>
    private bool HeldForDirectory(int filePageIndex)
    {
        if (Volatile.Read(ref _directoryHoldCount) == 0 || !_directoryHolds.TryGetValue(filePageIndex, out var dependencies))
        {
            return false;
        }

        foreach (var dependency in dependencies)
        {
            var directory = Slot(dependency.MemPage);
            if (directory.ReadFilePageIndexVolatile() == dependency.FilePage && Volatile.Read(ref directory.CapturedGen) < dependency.Generation)
            {
                return true;
            }
        }

        if (_directoryHolds.TryRemove(new KeyValuePair<int, DirectoryDependency[]>(filePageIndex, dependencies)))
        {
            Interlocked.Decrement(ref _directoryHoldCount);
        }

        return false;
    }
    internal long CheckpointSkipWriterHeld;
    internal long CheckpointSkipStaleCounter;

    /// <summary>
    /// Pages a checkpoint wave left for the next pass because their kind — protected directory page or plain — was not the wave's: a page that
    /// became a directory page after the pass was ordered (CK-16). Diagnostic.
    /// </summary>
    internal long CheckpointPagesDeferredForOrder;

    /// <summary>
    /// Copies a live page into a destination buffer using a seqlock read protocol.
    /// Spins while the page's <see cref="PageBaseHeader.ModificationCounter"/> is odd (writer in progress),
    /// then memcpys the page and validates the counter hasn't changed. Retries on torn reads.
    /// </summary>
    /// <returns>True if a consistent snapshot was obtained; false if the page was skipped — either because a real exclusive writer held the modification
    /// counter odd for longer than the checkpoint skip threshold (100ms), or because the counter was odd on a page no writer holds (a stale counter, skipped
    /// immediately). Skipping is safe: the page remains dirty and will be captured in the next checkpoint cycle.</returns>
    private unsafe bool CopyPageWithSeqlock(byte* pageAddr, byte* destAddr, int memPageIndex)
    {
        var sw = new SpinWait();
        long oddSpinStart = 0;
        while (true)
        {
            // Read the modification counter (must be even = quiescent). Acquire load: the page-data loads below must not be hoisted above this snapshot
            // (SL-06). Free on x64 (TSO — plain mov); emits ldar on arm64.
            var counter = Volatile.Read(ref ((PageBaseHeader*)pageAddr)->ModificationCounter);
            if ((counter & 1) != 0)
            {
                // A real writer sets PageState=Exclusive BEFORE making the counter odd (TryLatchPageExclusive) and makes it even BEFORE clearing Exclusive
                // (UnlatchPageExclusive). So an odd counter on a page that is NOT Exclusive-latched is stale — there is no writer to wait for. Skip at once
                // instead of burning the full 100ms timeout. Defensive: TryAcquire resets the counter to even on slot reuse, so a quiescent page should never
                // present odd here.
                //
                // That implication is only sound because BOTH sides are now ordered (#579): the writer's Interlocked increment keeps the PageState=Exclusive
                // store from sinking past the odd-counter store, and the acquire load above keeps this PageState load from being hoisted above the counter
                // snapshot. It previously rested on x64 TSO alone, so on arm64 a live writer could be misclassified as stale — bounded (the page stays dirty
                // and is retried next cycle) but an explicit x64-only assumption in a protocol required to be arm64-correct.
                if (Slot(memPageIndex).PageState != PageState.Exclusive)
                {
                    LogStaleSeqlockCounterSkip(Logger, memPageIndex, counter);
                    Interlocked.Increment(ref CheckpointSkipStaleCounter);
                    return false;
                }

                // A real exclusive writer holds the page — track how long we've been waiting
                if (oddSpinStart == 0)
                {
                    oddSpinStart = Stopwatch.GetTimestamp();
                }
                else
                {
                    var elapsedMs = (Stopwatch.GetTimestamp() - oddSpinStart) * 1000.0 / Stopwatch.Frequency;
                    if (elapsedMs > 100)
                    {
                        // Writer has held the page for >100ms — likely blocked (e.g., waiting for
                        // backpressure to free cache pages). Skip this page to avoid deadlock:
                        // the writer may be waiting for this checkpoint to discharge debt (MarkCaptured).
                        LogSeqlockWriterHeldSkip(Logger, (int)elapsedMs, counter);
                        Interlocked.Increment(ref CheckpointSkipWriterHeld);
                        return false;
                    }
                }

                sw.SpinOnce();
                continue;
            }

            // Writer finished (or was never active) — reset odd-spin timer
            oddSpinStart = 0;

            // Copy the full page
            Buffer.MemoryCopy(pageAddr, destAddr, PageSize, PageSize);

            // The memcpy's PLAIN loads sit between the counter snapshot and this validating re-read. An acquire load only stops LATER accesses from hoisting
            // above it — it does NOT stop those earlier loads from sinking BELOW the validating load on a weakly-ordered CPU. If they sink, the validation
            // checks a counter read that happened before the data it is meant to be validating, and the protocol degenerates to "read, copy, hope": the check
            // cannot fail, and a torn copy is then CRC-stamped over the torn bytes and written, defeating ADR-015 checksum validation on reload.
            //
            // x64 (TSO) orders loads in program order, so the fence is needed only off-x86. X86Base.IsSupported is a JIT-time constant, so this folds to
            // nothing on x64 and emits dmb ish on arm64 — the same shape as OlcLatch.ValidateVersion, which names this identical hazard (#579).
            if (!X86Base.IsSupported)
            {
                Interlocked.MemoryBarrier();
            }

            // Validate counter hasn't changed (no torn read)
            if (Volatile.Read(ref ((PageBaseHeader*)pageAddr)->ModificationCounter) == counter)
            {
                return true; // Consistent snapshot obtained
            }

            // Counter changed — torn read, retry
            sw.SpinOnce();
        }
    }

    /// <summary>
    /// Writes dirty pages to the data file via staging buffers WITHOUT decrementing their DirtyCounter.
    /// Each page is snapshot-copied through the seqlock protocol, then CRC-stamped on the staging copy,
    /// and written synchronously to the data file. Called by the checkpoint thread and its wave writers, each on its own range of pages (CK-15).
    /// </summary>
    /// <param name="memPageIndices">Memory page indices of dirty pages to write. On return, the first
    /// <paramref name="writtenCount"/> entries contain the indices of pages that were actually written.
    /// Pages with an actively-held writer (odd ModificationCounter for &gt;100ms) are skipped.</param>
    /// <param name="stagingPool">Pool from which to rent page-sized staging buffers.</param>
    /// <param name="writtenCount">Number of pages actually written (may be less than input length if pages were skipped).</param>
    /// <param name="capturedGen">
    /// Optional, aligned with the WRITTEN prefix of <paramref name="memPageIndices"/> on return: the page's
    /// <see cref="PageInfo.WritebackGen"/> as observed at the instant of capture, under the ACW sentinel. After the fsync
    /// that makes these bytes durable, the caller publishes each value via <see cref="MarkCaptured"/> — which is what
    /// discharges the page's writeback debt.
    /// <para>
    /// Sampling BEFORE the copy is what makes CP-04's re-dirty defence automatic: a modification that lands between this
    /// read and the copy bumps <see cref="PageInfo.WritebackGen"/> past the sampled value, so publishing the sample leaves
    /// the page still owed and the next cycle rewrites it. Sampling after the copy would discharge a debt the copy does
    /// not cover, which is the lost-write shape of #385.
    /// </para>
    /// </param>
    /// <param name="filter">Which pages this call may write; the others are left at the back, as skipped, and counted in
    /// <see cref="CheckpointPagesDeferredForOrder"/>. The checkpoint's waves write protected and plain pages apart (CK-16).</param>
    /// <param name="beforeWrite">
    /// Called with a run of copies captured and none of them written yet: this is where the caller makes the WAL durable through what the copies can reflect
    /// (CK-02). False leaves the run unwritten, at the back, as skipped. Null for a caller that has no WAL to order against.
    /// </param>
    unsafe internal void WritePagesForCheckpoint(
        Span<int> memPageIndices,
        StagingBufferPool stagingPool,
        out int writtenCount,
        Span<long> capturedGen = default,
        CheckpointWriteFilter filter = CheckpointWriteFilter.All,
        Func<bool> beforeWrite = null)
    {
        writtenCount = 0;

        if (memPageIndices.Length == 0)
        {
            return;
        }

        var memPageBaseAddr = _memPagesAddr;

        // CK-02 ordering (#585). A protected segment-directory page (CK-05) persists itself inside TryPersistProtectedPage as write → fsync → slot flip, and that
        // fsync is FILE-WIDE, not page-scoped. Reached at an arbitrary position in this array it would make every PLAIN page written earlier in the same
        // pass durable
        // at once. Hoisting protected pages to the front makes their fsync always PRECEDE the plain writes of this pass instead of following them, and
        // CheckpointProtectedAfterPlainWriteCount watches for an escape. SavePages reaches the same guarantee by persisting protected pages in a dedicated
        // pre-pass.
        //
        // Cheap in the common case: one FilePageIndex probe per page and zero swaps when the batch holds no directory page, which is the usual shape — they only
        // go dirty on segment create/grow.
        var plainWrittenThisPass = false;
        var protectedCount = 0;
        for (int i = 0; i < memPageIndices.Length; i++)
        {
            var probeFilePageIndex = Slot(memPageIndices[i]).FilePageIndex;
            if (probeFilePageIndex > 0 && IsProtectedPage(probeFilePageIndex))
            {
                (memPageIndices[protectedCount], memPageIndices[i]) = (memPageIndices[i], memPageIndices[protectedCount]);
                protectedCount++;
            }
        }

        // Written pages go to the front of the array and skipped ones to the back (the CK-03 retry contract), rebuilt from these once the order of the run
        // is settled.
        var written = ArrayPool<int>.Shared.Rent(memPageIndices.Length);
        var writtenGen = ArrayPool<long>.Shared.Rent(memPageIndices.Length);
        var skipped = ArrayPool<int>.Shared.Rent(memPageIndices.Length);
        var skippedCount = 0;

        // The run in hand: copies taken and not written. A staging buffer is a ref struct and cannot sit in an array, so its slot and address do.
        var run = stackalloc CapturedPage[CheckpointCaptureRunPages];
        var runPages = CaptureRunPages(stagingPool.PoolCapacity);
        var runCount = 0;
        try
        {
            for (int i = 0; i < memPageIndices.Length; i++)
            {
                var memPageIndex = memPageIndices[i];
                var pi = Slot(memPageIndex);

                // A wave writes one kind of page (CK-16). A page of the other kind stays at the back, owed, for the next pass to order again.
                if (filter != CheckpointWriteFilter.All)
                {
                    var fp = pi.FilePageIndex;
                    if (fp > 0 && IsProtectedPage(fp) != (filter == CheckpointWriteFilter.ProtectedOnly))
                    {
                        Interlocked.Increment(ref CheckpointPagesDeferredForOrder);
                        skipped[skippedCount++] = memPageIndex;
                        continue;
                    }
                }

                // A grow's old tail whose directory is not durable yet (CK-18): written now, its link would put the chain ahead of the directory on the
                // file. It stays owed; the pass that follows the directory's settle writes it.
                if (filter != CheckpointWriteFilter.ProtectedOnly && HeldForDirectory(pi.FilePageIndex))
                {
                    Interlocked.Increment(ref CheckpointSkipAwaitingDirectory);
                    skipped[skippedCount++] = memPageIndex;
                    continue;
                }

                // Wait for any pending I/O read to complete
                WaitForPendingRead(memPageIndex, pi);

                var livePageAddr = memPageBaseAddr + (memPageIndex * (long)PageSize);

                // Atomically claim the page for snapshot: CAS(ACW, -1, 0).
                // ACW = -1 is a sentinel that blocks new writers (they spin in IncrementActiveChunkWriters).
                // If ACW != 0, a writer is active — skip this page for the next checkpoint cycle.
                // This eliminates the TOCTOU race where a writer starts and completes (ACW 0→1→0) during the ~250ns memcpy, which CopyPageWithSeqlock can't
                // detect because OLC writes don't update ModificationCounter.
                if (Interlocked.CompareExchange(ref pi.ActiveChunkWriters, -1, 0) != 0)
                {
                    Interlocked.Increment(ref CheckpointSkipAcw);   // #817 diagnostic: cause A — a live chunk writer held the page
                    skipped[skippedCount++] = memPageIndex;
                    continue;
                }

                // Rent a staging buffer and snapshot the live page via seqlock.
                // No concurrent OLC writers can start while ACW = -1 (they spin-wait).
                // Page-level latches (TryLatchPageExclusive) are still detected by the seqlock.
                // Read under the ACW sentinel (ACW == -1 blocks new writers), so this is the generation the copy below
                // actually covers — not a racing sample.
                var genAtCapture = Volatile.Read(ref pi.WritebackGen);

                var staging = stagingPool.Rent();
                run[runCount] = new CapturedPage
                {
                    MemPageIndex = memPageIndex,
                    FilePageIndex = pi.FilePageIndex,
                    Generation = genAtCapture,
                    SettledGeneration = Volatile.Read(ref pi.CapturedGen),
                    StagingSlot = staging.SlotIndex,
                    Copy = staging.Pointer,
                };

                // The copy is the page's image: a lock held while it reads the page goes to disk in it, and its holder learns of it at release (PS-20).
                BeginCapture(memPageIndex);
                bool copied;
                try
                {
                    copied = CopyPageWithSeqlock(livePageAddr, staging.Pointer, memPageIndex);
                }
                catch
                {
                    stagingPool.Return(staging.SlotIndex);
                    throw;
                }
                finally
                {
                    EndCapture(memPageIndex);
                }

                // Release the sentinel — writers can resume.
                Interlocked.Exchange(ref pi.ActiveChunkWriters, 0);

                if (!copied)
                {
                    // Page has an active writer (via TryLatchPageExclusive) — skip it. The page stays dirty and will be picked up in the next checkpoint cycle.
                    // This prevents deadlock when the writer is blocked on backpressure waiting for THIS checkpoint to free pages.
                    stagingPool.Return(staging.SlotIndex);
                    skipped[skippedCount++] = memPageIndex;
                    continue;
                }

                if (++runCount == runPages)
                {
                    WriteCapturedRun(run, ref runCount, stagingPool, beforeWrite, written, writtenGen, ref writtenCount, skipped, ref skippedCount,
                        ref plainWrittenThisPass);
                }
            }

            WriteCapturedRun(run, ref runCount, stagingPool, beforeWrite, written, writtenGen, ref writtenCount, skipped, ref skippedCount,
                ref plainWrittenThisPass);

            written.AsSpan(0, writtenCount).CopyTo(memPageIndices);
            skipped.AsSpan(0, skippedCount).CopyTo(memPageIndices[writtenCount..]);
            writtenGen.AsSpan(0, Math.Min(writtenCount, capturedGen.Length)).CopyTo(capturedGen);
        }
        finally
        {
            // Copies a failed barrier or write left unwritten.
            for (var i = 0; i < runCount; i++)
            {
                stagingPool.Return(run[i].StagingSlot);
            }

            ArrayPool<int>.Shared.Return(written);
            ArrayPool<long>.Shared.Return(writtenGen);
            ArrayPool<int>.Shared.Return(skipped);
        }

        // Atomic, and once per call: a checkpoint wave's sub-batches are written by several threads at once.
        Interlocked.Add(ref _metrics.PageWrittenToDiskCount, writtenCount);
        Interlocked.Add(ref _metrics.WrittenOperationCount, writtenCount);
    }

    /// <summary>One page copied for a checkpoint and not written yet.</summary>
    private unsafe struct CapturedPage
    {
        public int MemPageIndex;
        public int FilePageIndex;
        public int StagingSlot;
        public long Generation;

        /// <summary>The page's <see cref="PageInfo.CapturedGen"/> at the copy: moved by the write, a direct save settled the page while the copy
        /// waited.</summary>
        public long SettledGeneration;
        public byte* Copy;
    }

    /// <summary>
    /// Copies a writer holds before it writes them. The pool holds 512 by default and is shared by up to four such writers, and a writer blocked renting
    /// the next
    /// buffer while holding its run would wait for buffers only its own write can return, so a run stays under a quarter of the pool.
    /// </summary>
    internal const int CheckpointCaptureRunPages = 64;

    /// <summary>A run on a pool of <paramref name="poolCapacity"/>: a quarter of it, at most <see cref="CheckpointCaptureRunPages"/>, at least one.</summary>
    internal static int CaptureRunPages(int poolCapacity) => Math.Clamp(poolCapacity / 4, 1, CheckpointCaptureRunPages);

    /// <summary>
    /// Writes a run of captured copies, after <paramref name="beforeWrite"/>. The WAL is flushed HERE, between the copies and their writes, and not at the
    /// fsync: a write
    /// reaches the file the moment it returns as far as anything but a power cut can tell, and the OS may write it back at any time. A process killed
    /// after the write and
    /// before a later flush leaves in the file a page whose records were still in its ring: half a transaction, with nothing to undo it (#1516, #1422).
    /// </summary>
    private unsafe void WriteCapturedRun(CapturedPage* run, ref int runCount, StagingBufferPool stagingPool, Func<bool> beforeWrite, int[] written,
        long[] writtenGen, ref int writtenCount, int[] skipped, ref int skippedCount, ref bool plainWrittenThisPass)
    {
        if (runCount == 0)
        {
            return;
        }

        if (beforeWrite != null && !beforeWrite())
        {
            for (var i = 0; i < runCount; i++)
            {
                skipped[skippedCount++] = run[i].MemPageIndex;
                stagingPool.Return(run[i].StagingSlot);
            }

            runCount = 0;
            return;
        }

        // The copies are as old as the wait above. A direct save starting from here waits for this run (EnterDirectSave); one already in flight may be
        // writing newer
        // bytes of these pages, so the run stands aside and stays owed. One that finished before is the stale check below.
        Interlocked.Increment(ref _checkpointRunsWriting);
        try
        {
            if (Volatile.Read(ref _directSavesInFlight) != 0)
            {
                Interlocked.Increment(ref CheckpointSkipDirectSave);
                for (var i = 0; i < runCount; i++)
                {
                    skipped[skippedCount++] = run[i].MemPageIndex;
                    stagingPool.Return(run[i].StagingSlot);
                }

                runCount = 0;
                return;
            }

            WriteCapturedCopies(run, runCount, written, writtenGen, ref writtenCount, skipped, ref skippedCount, ref plainWrittenThisPass);
        }
        finally
        {
            Interlocked.Decrement(ref _checkpointRunsWriting);
        }

        for (var i = 0; i < runCount; i++)
        {
            stagingPool.Return(run[i].StagingSlot);
        }

        runCount = 0;
    }

    /// <summary>The run's writes. A copy whose page a direct save settled while it waited, or whose slot holds another page since, is stale and stays
    /// unwritten:
    /// the file already holds the same bytes or newer ones, and written over them it would lose a write the page no longer owes.</summary>
    private unsafe void WriteCapturedCopies(CapturedPage* run, int count, int[] written, long[] writtenGen, ref int writtenCount, int[] skipped,
        ref int skippedCount, ref bool plainWrittenThisPass)
    {
        for (var i = 0; i < count; i++)
        {
            var page = run[i];
            var pi = Slot(page.MemPageIndex);
            if (pi.FilePageIndex != page.FilePageIndex || Volatile.Read(ref pi.CapturedGen) != page.SettledGeneration)
            {
                Interlocked.Increment(ref CheckpointSkipStaleCopy);
                skipped[skippedCount++] = page.MemPageIndex;
                continue;
            }

            var staging = new Span<byte>(page.Copy, PageSize);

            // Increment ChangeRevision and compute CRC on the staging copy (not the live page).
            var filePageIndex = page.FilePageIndex;
            var redirected = false;
            if (filePageIndex > 0)
            {
                var stagingHeader = (PageBaseHeader*)page.Copy;
                ++stagingHeader->ChangeRevision;

                // CK-05 (C2): a dirty segment-directory page is redirected to its alternate slot (PairGeneration + CRC stamped
                // on this staging copy, write, fsync, flip — all inside TryPersistProtectedPage). Non-directory pages fall
                // through to the normal in-place CRC + write below.
                redirected = TryPersistProtectedPage(filePageIndex, page.Copy);
                if (redirected)
                {
                    CheckpointProtectedPagePersistCount++;
                    if (plainWrittenThisPass)
                    {
                        CheckpointProtectedAfterPlainWriteCount++;   // CK-02 escape — see the field docs
                    }
                }
                else
                {
                    StampPageForWrite(staging, filePageIndex);
                }
            }

            // Write staging buffer to the data file (synchronous — checkpoint runs on dedicated thread). Skipped when the
            // page was already written (and fsynced) to its alternate slot by the protected-page redirect above.
            if (!redirected)
            {
                plainWrittenThisPass = true;
                IssueDataFileWrite(filePageIndex, 1, staging);   // its interceptor may throw to abort the checkpoint mid-cycle
            }

            written[writtenCount] = page.MemPageIndex;
            writtenGen[writtenCount] = page.Generation;
            writtenCount++;
        }
    }

    private int _checkpointRunsWriting;
    private int _directSavesInFlight;

    /// <summary>Runs of checkpoint copies that stood aside for a direct save in flight. Diagnostic.</summary>
    internal long CheckpointSkipDirectSave;

    /// <summary>Checkpoint copies a direct save overtook while they waited for the WAL. Diagnostic.</summary>
    internal long CheckpointSkipStaleCopy;

    /// <summary>
    /// Called before a direct save (<see cref="SavePages"/>) touches the file: makes the WAL durable through what the pages can reflect (CK-02). False
    /// leaves the
    /// pages unwritten and owed, for a checkpoint to write. Null for a store with no WAL to order against.
    /// </summary>
    internal Func<bool> DirectSaveBarrier { get; set; }

    /// <summary>
    /// A direct save begins: it waits for the checkpoint runs writing now, and the runs after it stand aside until it ends. A page has one writer of the
    /// file at a
    /// time, which is what lets a run hold its copies across a WAL flush: a save that wrote newer bytes before the run's writes began is seen by its stale
    /// check,
    /// and none can write during them.
    /// </summary>
    internal void EnterDirectSave()
    {
        Interlocked.Increment(ref _directSavesInFlight);
        var waiter = new AdaptiveWaiter();
        while (Volatile.Read(ref _checkpointRunsWriting) != 0)
        {
            waiter.Wait();
        }
    }

    /// <summary>Ends <see cref="EnterDirectSave"/>, once the save's pages are settled.</summary>
    internal void ExitDirectSave() => Interlocked.Decrement(ref _directSavesInFlight);

    /// <summary>
    /// Orders <paramref name="memPageIndices"/> for a checkpoint pass: protected segment-directory pages first, then every other page by file position.
    /// </summary>
    /// <remarks>
    /// Protected first because their persist fsyncs the whole file (see <see cref="WritePagesForCheckpoint"/>): ahead of every plain write of the pass it
    /// can only make durable what an earlier batch already flushed the WAL for (CK-02). File order for the rest makes the data file's writeback mostly
    /// sequential, which is what an fsync then pays for.
    /// </remarks>
    /// <returns>How many protected pages lead the order.</returns>
    internal int OrderForCheckpointWrite(int[] memPageIndices)
    {
        var n = memPageIndices.Length;
        var keys = ArrayPool<long>.Shared.Rent(n);
        try
        {
            var protectedCount = 0;
            for (var i = 0; i < n; i++)
            {
                long filePageIndex = Slot(memPageIndices[i]).FilePageIndex;
                var isProtected = filePageIndex > 0 && IsProtectedPage((int)filePageIndex);
                keys[i] = isProtected ? filePageIndex - (1L << 40) : filePageIndex;
                protectedCount += isProtected ? 1 : 0;
            }

            Array.Sort(keys, memPageIndices, 0, n);
            return protectedCount;
        }
        finally
        {
            ArrayPool<long>.Shared.Return(keys);
        }
    }

    internal Task SavePages(int[] memPageIndices)
    {
        // A suspect page (its checksum failed at a crash open's load) is left owed until the suspect resolution judges it (RB-04): written, its torn
        // bytes were checksummed again, and the next open served them (#1304).
        if (HasSuspectPages && !Volatile.Read(ref _suspectsResolved))
        {
            memPageIndices = WithoutSuspectPages(memPageIndices);
            if (memPageIndices.Length == 0)
            {
                return Task.CompletedTask;
            }
        }

        var barrier = DirectSaveBarrier;
        if (barrier != null && !barrier())
        {
            return Task.CompletedTask;   // the pages stay owed
        }

        EnterDirectSave();
        try
        {
            return SavePagesEntered(memPageIndices);   // ExitDirectSave is its own from the moment it has writes in flight
        }
        catch
        {
            ExitDirectSave();
            throw;
        }
    }

    private unsafe Task SavePagesEntered(int[] memPageIndices)
    {
        // Synchronous span brackets the setup+kickoff work. The async fsync+decrement completion in the ContinueWith is NOT captured under
        // this span because SpanScope is a ref struct — instead, we emit a separate PageCacheFlushCompleted record from inside the continuation,
        // correlated to this span by SpanId. PageCache.Flush is gated by Storage:PageCache:Enabled in JSON (post-2026-04-30 re-tier — only
        // PageCacheFetch is on the hard deny-list). The delta between FlushCompleted.duration and max(DiskWriteCompleted.duration)
        // is pure fsync cost — the single most useful number on a checkpoint-heavy workload.
        using var flushScope = TyphonEvent.BeginPageCacheFlush(memPageIndices.Length);

        // Capture begin-side correlator values before the ref-struct scope goes out of method scope. The existing ContinueWith already captures
        // memPageIndices into a display class, so adding these three fields to the capture costs zero extra allocations.
        var flushSpanId = flushScope.Header.SpanId;
        var flushBeginTs = flushScope.Header.StartTimestamp;
        var flushPageCount = memPageIndices.Length;

        var memPageBaseAddr = _memPagesAddr;

        // We want to generate as few IO operations as possible, so we sort the pages to identify the ones that are contiguous in the file. The bare
        // overload: a comparison lambda, even a static one, routes Array.Sort through the delegate path instead of the primitive int one.
        Array.Sort(memPageIndices);

        // Sample each page's writeback generation BEFORE anything is written, and publish these exact values once the fsync
        // below has made the bytes durable. Same contract as the checkpoint's capture, same reason: a modification landing
        // after this sample leaves the page owed, so it is rewritten rather than silently treated as clean. Sampled after the
        // sort so the array stays index-aligned with memPageIndices.
        var gensAtEntry = new long[memPageIndices.Length];
        for (int i = 0; i < memPageIndices.Length; i++)
        {
            gensAtEntry[i] = Volatile.Read(ref Slot(memPageIndices[i]).WritebackGen);
        }

        // CK-05 (C2): protected segment-directory pages must be written to their ALTERNATE slot (gen+1 + CRC + fsync + flip,
        // all inside PersistProtectedPage) — they cannot be coalesced with their in-place neighbors. Handle them individually
        // here and build `normalPages` (sorted, protected pages removed) for the coalesced in-place path below. memPageIndices
        // is left intact so the continuation's MarkCaptured still discharges the protected pages' writeback debt.
        // The common structural flush touches ZERO protected pages (pure data), so scan first — a cheap dictionary probe per
        // page, no allocation — and only build the partitioned `normalPages` list when a protected page is actually present.
        // (The previous version allocated a full-length List<int> on EVERY flush and discarded it whenever protectedCount==0.)
        // The same partition must ALSO exclude externally-persisted pages (the CK-05 meta pair). They are written only by
        // PersistMetaNow, which alternates slots and stamps a fresh CRC; the in-place path below skips the CRC stamp for
        // file page 0 (its `FilePageIndex > 0` guard) but did NOT skip the WRITE, so a structural flush that happened to
        // carry logical page 0 overwrote meta slot 0 with an image whose stored checksum no longer matched its content.
        // The pair then silently ran on one copy: the surviving slot still opened the database, so nothing complained —
        // until that slot tore too, at which point BOTH slots read invalid and the database became permanently unopenable.
        // That is precisely the failure CK-05 exists to make impossible, so the exclusion belongs here and not only in
        // CollectDirtyMemPageIndices (which had it all along — this path is fed by a ChangeSet, not by that scan).
        int[] normalPages = memPageIndices;
        var needsPartition = false;
        for (int i = 0; i < memPageIndices.Length; i++)
        {
            var filePageIdx = Slot(memPageIndices[i]).FilePageIndex;
            if (IsExternallyPersisted(filePageIdx) || (filePageIdx > 0 && IsProtectedPage(filePageIdx)))
            {
                needsPartition = true;
                break;
            }
        }

        if (needsPartition)
        {
            var normal = new List<int>(memPageIndices.Length);
            for (int i = 0; i < memPageIndices.Length; i++)
            {
                var pi = Slot(memPageIndices[i]);
                if (IsExternallyPersisted(pi.FilePageIndex))
                {
                    // Owned by PersistMetaNow. Not written here at all — the continuation still releases its DirtyCounter.
                    continue;
                }

                if (pi.FilePageIndex > 0 && IsProtectedPage(pi.FilePageIndex))
                {
                    // Wait for any pending IO read so the live page is complete, bump ChangeRevision, then redirect the write.
                    WaitForPendingRead(memPageIndices[i], pi);

                    var headerAddr = (PageBaseHeader*)(memPageBaseAddr + (memPageIndices[i] * (long)PageSize));
                    ++headerAddr->ChangeRevision;
                    TryPersistProtectedPage(pi.FilePageIndex, (byte*)headerAddr);
                }
                else
                {
                    normal.Add(memPageIndices[i]);
                }
            }

            // Sorted, protected pages removed; empty if every page was protected (handled by the length==0 branch below).
            normalPages = normal.ToArray();
        }

        if (normalPages.Length == 0)
        {
            // Every page was a protected directory page — already written + fsynced + flipped. Discharge their debt.
            for (int i = 0; i < memPageIndices.Length; i++)
            {
                MarkCaptured(memPageIndices[i], gensAtEntry[i]);
            }

            if (flushSpanId != 0)
            {
                TyphonEvent.EmitPageCacheFlushCompleted(flushSpanId, flushBeginTs, flushPageCount, Stopwatch.GetTimestamp());
            }

            ExitDirectSave();
            return Task.CompletedTask;
        }

        // These pages are written from live memory, read by the OS at any point until the writes complete: each is a capture of its page from here to the
        // continuation (PS-20). Ended there, or below if the writes cannot be issued.
        for (int i = 0; i < normalPages.Length; i++)
        {
            BeginCapture(normalPages[i]);
        }

        // Stamp every page (file page 0 is the file header, a different format, so it is left alone): bump its ChangeRevision, then stamp identity
        // and checksum so the on-disk copy is self-consistent (CP-07 equivalent for SavePages).
        var filePages = new int[normalPages.Length];
        for (int i = 0; i < normalPages.Length; i++)
        {
            var memPageIndex = normalPages[i];
            var pi = Slot(memPageIndex);
            filePages[i] = pi.FilePageIndex;
            if (filePages[i] > 0)
            {
                // Make sure the page to save is properly loaded first (wait for any pending IO read to complete).
                WaitForPendingRead(memPageIndex, pi);

                var headerAddr = (PageBaseHeader*)(memPageBaseAddr + (memPageIndex * (long)PageSize));
                ++headerAddr->ChangeRevision;
                StampPageForWrite(new Span<byte>((byte*)headerAddr, PageSize), filePages[i]);
            }
        }

        var operations = new List<(int memPageIndex, int length)>();
        BuildWriteRuns(normalPages, filePages, operations);

        // Highest byte offset this batch will have made durable once its async writes + fsync complete. SavePageInternal no longer advances
        // _fileSize (it is the async path); we advance it once in the continuation below, AFTER FlushToDisk and BEFORE MarkCaptured, so a
        // page is covered by the read gate's durable watermark before it can ever become evictable. Mirrors the per-write growth the
        // synchronous paths (WritePageDirect / WritePagesForCheckpoint) already do post-write.
        long batchEndOffset = 0;
        for (int i = 0; i < operations.Count; i++)
        {
            var opFilePageIdx = Slot(operations[i].memPageIndex).FilePageIndex;
            var end = (opFilePageIdx + operations[i].length) * (long)PageSize;
            if (end > batchEndOffset)
            {
                batchEndOffset = end;
            }
        }

        // BKP-01: the batch holds the write gate from before its change-map update until every one of its writes has completed, so a freeze sees
        // either none of the batch or all of it. Copy-before-write runs here, on this thread, before any write is issued: on Linux a pool thread
        // runs the pwrite later; the whole batch shares one copy-before-write budget (BKP-12). Exited at the top of the continuation, or in the catch
        // below: everything between the enter and the continuation's registration sits inside the try, so a throw cannot leak the hold.
        var gated = DataFileWriteTracking.GateEnabled;
        var batchToken = gated ? _writeGate.EnterShared() : default;
        Task[] tasks = null;
        var issued = 0;
        try
        {
            long deadline = 0;
            for (int i = 0; i < operations.Count; i++)
            {
                BeforeDataFileWrite(Slot(operations[i].memPageIndex).FilePageIndex, operations[i].length, ref deadline);
            }

            tasks = new Task[operations.Count];
            for (; issued < operations.Count; issued++)
            {
                tasks[issued] = SavePageInternal(operations[issued].memPageIndex, operations[issued].length).AsTask();
            }
        }
        catch
        {
            // A write reads its pages from the cache when it RUNS, not when it is issued: on Linux a pool thread runs the pwrite, often after this
            // method has returned. Abandoned here, an issued write could outlive the page cache and copy whatever then lived at the freed address: a
            // zeroed page landed over a good one (#978). So the writes already issued are waited for, and their captures ended, before the throw.
            WaitForIssuedWrites(tasks, issued);
            if (gated)
            {
                _writeGate.ExitShared(batchToken);
            }

            EndCaptures(normalPages);
            throw;
        }

        var saveTask = Task.WhenAll(tasks).ContinueWith(t =>
        {
            try
            {
                // Every write of the batch has completed, faulted or not: the data file no longer changes under a freeze.
                if (gated)
                {
                    _writeGate.ExitShared(batchToken);
                }

                EndCaptures(normalPages);

                // A faulted write never landed: neither the watermark nor the debt may move for it, or the page could be evicted over bytes the file never
                // got. The fault fails the save; the pages keep their debt, so the next checkpoint writes them again.
                if (t.IsFaulted)
                {
                    t.GetAwaiter().GetResult();
                }

                // CP-03: fsync data file before decrementing DirtyCounter.
                // Without this, pages become evictable (DC=0) while data is only in OS buffer cache,
                // risking stale reload after eviction if the OS hasn't flushed to stable media.
                FlushToDisk();

                // Now the batch's bytes are durable — advance the file-size watermark BEFORE any page becomes evictable (the debt discharge below). This keeps
                // _fileSize honest: the read gate never authorizes a disk read of a not-yet-written page (fixes the short-read race).
                TrackFileGrowth(batchEndOffset);

                for (int i = 0; i < memPageIndices.Length; i++)
                {
                    MarkCaptured(memPageIndices[i], gensAtEntry[i]);
                }

                // Completion event: captures the full "kickoff → writes done → fsync done" duration. No-op when either Flush or FlushCompleted
                // is suppressed — the internal helper checks both. flushSpanId == 0 means the kickoff span itself was suppressed, so nothing to
                // correlate with either.
                if (flushSpanId != 0)
                {
                    TyphonEvent.EmitPageCacheFlushCompleted(flushSpanId, flushBeginTs, flushPageCount, Stopwatch.GetTimestamp());
                }
            }
            finally
            {
                ExitDirectSave();
            }
        });
        return saveTask;
    }
    
    /// <summary>
    /// Groups pages sorted by mem page into write runs. A run grows while the next page follows it in memory AND on file, and ends on the last page
    /// of a page-cache window, so each run is one slice of one window (<see cref="PageCacheWindow.PageRunMemory"/>) and its byte length fits an
    /// <c>int</c>. Pure, so a test can feed it made-up indices.
    /// </summary>
    internal static void BuildWriteRuns(ReadOnlySpan<int> memPageIndices, ReadOnlySpan<int> filePageIndices, List<(int memPageIndex, int length)> runs)
    {
        if (memPageIndices.IsEmpty)
        {
            return;
        }

        var start = memPageIndices[0];
        var length = 1;
        for (var i = 1; i < memPageIndices.Length; i++)
        {
            var prev = memPageIndices[i - 1];
            if (memPageIndices[i] == prev + 1 && filePageIndices[i] == filePageIndices[i - 1] + 1 && !PageCacheAddressing.IsLastPageOfWindow(prev))
            {
                length++;
            }
            else
            {
                runs.Add((start, length));
                start = memPageIndices[i];
                length = 1;
            }
        }

        runs.Add((start, length));
    }

    private void EndCaptures(int[] memPageIndices)
    {
        for (var i = 0; i < memPageIndices.Length; i++)
        {
            EndCapture(memPageIndices[i]);
        }
    }

    /// <summary>
    /// Waits for the first <paramref name="count"/> writes of a batch whose next write could not be issued, so none of them is still reading the
    /// page cache once <see cref="SavePages"/> has thrown. Their own faults are observed and dropped: the batch failed already, and its pages keep
    /// their writeback debt, so the next checkpoint writes them again.
    /// </summary>
    private static void WaitForIssuedWrites(Task[] tasks, int count)
    {
        for (var i = 0; i < count; i++)
        {
            try
            {
                tasks[i].Wait();
            }
            catch (AggregateException)
            {
                // Observed; the issuing failure is the one the caller reports.
            }
        }
    }

    private ValueTask SavePageInternal(int firstMemPageIndex, int length)
    {
        var pi = Slot(firstMemPageIndex);

        // Save the page to disk
        var filePageIndex = pi.FilePageIndex;
        // A run never leaves its window (SavePages' run builder ends one on a window's last page), so its length fits an int.
        Debug.Assert((long)PageSize * length <= int.MaxValue, "A write run must fit one page-cache window.");
        var pageData = PageCacheWindow.PageRunMemory(_windows, firstMemPageIndex, length);

        // NOTE: file-growth tracking is deliberately NOT done here. This is the only ASYNC write path (WriteAsync below), so advancing
        // _fileSize here — before the bytes physically land — would let the read gate (FetchPageToMemoryOnMiss, "loadPage = offset+PageSize <=
        // _fileSize") authorize a disk read of a page whose WriteAsync hasn't extended the file yet, yielding a 0-byte read past EOF. _fileSize
        // must only ever reflect DURABLE bytes; SavePages advances it in its post-FlushToDisk continuation, before any page becomes evictable.
        PageWriteInterceptor?.Invoke(filePageIndex);   // test-only crash injection; throws to abort the async structural write
        Interlocked.Add(ref _metrics.PageWrittenToDiskCount, length);
        Interlocked.Increment(ref _metrics.WrittenOperationCount);

        // Synchronous span brackets only the WriteAsync kickoff. Manual scope + Dispose: `using var` marks the local readonly and blocks the
        // PageCount setter (CS1654). We capture SpanId + StartTimestamp before disposing so the optional async-completion wrap below can
        // correlate with this kickoff record through PageCacheDiskWriteCompleted.
        var writeScope = TyphonEvent.BeginPageCacheDiskWrite(filePageIndex);
        writeScope.PageCount = length;
        var writeSpanId = writeScope.Header.SpanId;
        var writeBeginTs = writeScope.Header.StartTimestamp;
        writeScope.Dispose();

        var writeTask = IssueDataFileWriteAsync(filePageIndex, pageData);

        // Async-completion tracking: opt-in via UnsuppressKind(PageCacheDiskWriteCompleted). Same gating logic as the read path — skip the
        // wrap when either the kickoff span is suppressed (nothing to correlate with) or the completion kind is suppressed (zero-alloc path).
        if (writeSpanId != 0 && !TyphonEvent.IsKindSuppressed(TraceEventKind.PageCacheDiskWriteCompleted))
        {
            var state = new PageCacheWriteCompletionState(writeSpanId, writeBeginTs, filePageIndex);
            return new ValueTask(writeTask.AsTask().ContinueWith(SWriteCompletionHandler, state, CancellationToken.None, 
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
        }

        return writeTask;
    }

    internal unsafe byte* GetMemPageAddress(int memPageIndex) => &_memPagesAddr[memPageIndex * (long)PageSize];

    /// <summary>
    /// PS-13: the slot whose raw data starts at <paramref name="rawData"/>, the reverse of <see cref="GetMemPageAddress"/> —
    /// <c>MemPageIndexOfRawData(GetMemPageAddress(i) + PageHeaderSize, MemPagesBaseAddress) == i</c>. Exact, and two instructions, only because
    /// the cache is one contiguous block: split into several, it would need a search.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static unsafe int MemPageIndexOfRawData(byte* rawData, byte* memPagesBase) => (int)((rawData - PageHeaderSize - memPagesBase) >> PageSizePow2);

    /// <summary>
    /// The page-cache block (#945): one 64-bit allocation, 4 KiB-aligned so every 8 KiB page covers exactly two OS pages, its contents undefined
    /// (PS-14: nothing reads a page before it is read from disk or cleared). There is no configured ceiling: the OS is the limit, and its refusal
    /// becomes a startup error naming the setting, the size and the limit that applied, instead of an <see cref="OutOfMemoryException"/>.
    /// </summary>
    internal static LargePinnedMemoryBlock AllocateCacheBlock(IMemoryAllocator allocator, IResource owner, ulong cacheSize)
    {
        try
        {
            return allocator.AllocateLargePinned("PageCache", owner, (long)cacheSize, 4096, LargeBlockContents.Undefined);
        }
        catch (OutOfMemoryException e)
        {
            throw CacheAllocationFailed(cacheSize, e);
        }
    }

    /// <summary>
    /// The named startup error for a cache the host will not grant: the setting, the whole footprint (pages, slot records, directory buckets)
    /// and the platform limit that applied.
    /// </summary>
    private static StorageException CacheAllocationFailed(ulong cacheSize, OutOfMemoryException e)
    {
        var pages = (long)(cacheSize >> PageSizePow2);
        var footprint = (long)cacheSize + pages * Unsafe.SizeOf<PageInfoData>() + PageDirectory.BucketCountFor(pages) * sizeof(int);
        var limit = OperatingSystem.IsWindows()
            ? "the system commit limit: physical memory plus the page file, less what is already committed"
            : "the kernel's overcommit policy (vm.overcommit_memory): under the default heuristic, one allocation larger than about RAM plus swap " +
              "is refused";
        return new StorageException(TyphonErrorCode.PageCacheAllocationFailed,
            $"The page cache could not be allocated: DatabaseCacheSize is {cacheSize:N0} bytes ({cacheSize / (1024.0 * 1024 * 1024):F1} GiB), and with " +
            $"its slot records and page directory it needs {footprint:N0} bytes, more than this host grants. The limit that applied is {limit}. " +
            "Lower DatabaseCacheSize, or give the host more memory.", e);
    }

    /// <summary>
    /// Test/diagnostic invariant check for the seqlock protocol: a quiescent (<see cref="PageState.Idle"/>) page that participates in the seqlock must carry an
    /// EVEN <see cref="PageBaseHeader.ModificationCounter"/> — an odd value signals a write in progress, but an Idle page has no writer. Returns the number of
    /// such Idle slots whose counter is odd; a correct engine always returns 0. A non-zero result means a slot was reused without resetting the stale counter
    /// (guarded in <see cref="TryAcquire"/>), which makes <see cref="CopyPageWithSeqlock"/> spin-wait the skip timeout on a page nobody is writing.
    /// </summary>
    internal int CountQuiescentPagesWithOddSeqlock() => CollectQuiescentOddSeqlockDiagnostics().Count;

    /// <summary>
    /// Test/diagnostic companion to <see cref="CountQuiescentPagesWithOddSeqlock"/>: returns a per-page description of every stably-Idle-with-odd-counter slot.
    /// The full slot state (file page, counter value, dirty/ACW/refcount/epoch) is captured under <see cref="PageInfo.StateSyncRoot"/> so the snapshot is
    /// coherent. Externally-persisted pages (the CK-05 meta pair, <see cref="IsExternallyPersisted"/>) are EXCLUDED: they use a different header format, are
    /// written only by PersistMetaNow, and never flow through <see cref="CopyPageWithSeqlock"/> — the bytes at the ModificationCounter offset are meta/generation
    /// data, not a seqlock counter, so applying the invariant to them is a category error (they legitimately read "odd").
    /// </summary>
    internal unsafe List<string> CollectQuiescentOddSeqlockDiagnostics()
    {
        var hits = new List<string>();
        for (var i = 0; i < MemPagesCount; i++)
        {
            var pi = Slot(i);
            if (pi.PageState != PageState.Idle)
            {
                continue;
            }
            // The meta pair does not participate in the seqlock (see the remark above) — its ModificationCounter offset holds directory/generation data. Skip it.
            if (IsExternallyPersisted(pi.FilePageIndex))
            {
                continue;
            }
            var hdr = (PageBaseHeader*)(_memPagesAddr + i * (long)PageSize);
            if ((hdr->ModificationCounter & 1) == 0)
            {
                continue;
            }
            pi.StateSyncRoot.EnterExclusiveAccess(ref WaitContext.Null);
            var counter = hdr->ModificationCounter;
            var state = pi.PageState;
            var filePage = pi.FilePageIndex;
            var dirty = pi.DirtyCounter;
            var acw = pi.ActiveChunkWriters;
            var refCount = pi.SlotRefCount;
            var epoch = pi.AccessEpoch;
            var crc = pi.CrcVerified;
            pi.StateSyncRoot.ExitExclusiveAccess();
            if (state == PageState.Idle && (counter & 1) != 0)
            {
                hits.Add($"memPage={i} filePage={filePage} counter={counter} state={state} dirty={dirty} acw={acw} refCount={refCount} epoch={epoch} crcVerified={crc}");
            }
        }
        return hits;
    }

    /// <summary>Diagnostic snapshot of a page's protection state. Used by ChunkAccessor error reporting.</summary>
    internal (int DirtyCounter, int ActiveChunkWriters, int SlotRefCount, long AccessEpoch, PageState PageState, bool CrcVerified) GetPageInfoForDiagnostic(int memPageIndex)
    {
        var pi = Slot(memPageIndex);
        return (pi.DirtyCounter, pi.ActiveChunkWriters, pi.SlotRefCount, pi.AccessEpoch, pi.PageState, pi.CrcVerified);
    }

    /// <summary>
    /// Diagnostic: the clock-sweep counter of a file page, or <c>-1</c> when the page is not resident. Used by the Database File Map tests to assert that
    /// <see cref="RequestPageEpochNoSweep"/> leaves the counter untouched.
    /// </summary>
    internal int GetClockSweepCounterForDiagnostic(int filePageIndex)
    {
        var directory = _directory;
        if (directory != null && _slots != null && directory.TryGet(filePageIndex, out var memPageIndex))
        {
            var pi = Slot(memPageIndex);
            if (pi.FilePageIndex == filePageIndex)
            {
                return pi.ClockSweepCounter;
            }
        }

        return -1;
    }

    /// <summary>
    /// Get a typed <see cref="PageAccessor"/> for a memory page.
    /// Provides type-safe access to page header, metadata, and raw data regions.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal unsafe PageAccessor GetPage(int memPageIndex) => new(GetMemPageAddress(memPageIndex));

    /// <summary>
    /// Get the raw data address for a memory page (skips header).
    /// Used by epoch-mode ChunkAccessor which computes chunk addresses directly.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal unsafe byte* GetMemPageRawDataAddress(int memPageIndex)
        => GetMemPageAddress(memPageIndex) + PageHeaderSize;

    /// <summary>
    /// Get the base address of the memory page cache.
    /// Used by ChunkAccessor to compute memPageIndex from raw data addresses.
    /// </summary>
    internal unsafe byte* MemPagesBaseAddress => _memPagesAddr;

    /// <summary>
    /// Returns the FilePageIndex currently stored in a memory page slot.
    /// Used by <see cref="ChunkAccessor{TStore}"/> to detect stale cached pointers after page eviction/reuse.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetFilePageIndex(int memPageIndex) => Slot(memPageIndex).FilePageIndex;

    /// <summary>Whether <paramref name="filePageIndex"/> is a protected segment-directory page (CK-05). Test seam.</summary>
    internal bool IsProtectedFilePageForTests(int filePageIndex) => IsProtectedPage(filePageIndex);

    /// <summary>
    /// Increments the slot reference count for a memory page. While SlotRefCount &gt; 0,
    /// <see cref="TryAcquire"/> will not evict this page, protecting raw pointers held by
    /// ChunkAccessor slots. This complements EBR epoch protection: epochs bound the long-term
    /// protected set, while SlotRefCount provides precise short-term protection for live slots.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void IncrementSlotRefCount(int memPageIndex) => Interlocked.Increment(ref Slot(memPageIndex).SlotRefCount);

    /// <summary>
    /// Decrements the slot reference count for a memory page.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void DecrementSlotRefCount(int memPageIndex) => Interlocked.Decrement(ref Slot(memPageIndex).SlotRefCount);

    /// <summary>Get the AccessEpoch for a memory page (test infrastructure).</summary>
    internal long GetPageAccessEpoch(int memPageIndex) => Slot(memPageIndex).AccessEpoch;

    /// <summary>Get the PageState for a memory page (test infrastructure).</summary>
    internal PageState GetPageState(int memPageIndex) => Slot(memPageIndex).PageState;

    /// <summary>
    /// Bytes this store holds itself: the debt bitmap; 0 once disposed. The cache block, the slot records and the page directory are child
    /// blocks of the store, which report themselves (<see cref="IMemoryResource"/> excludes children).
    /// </summary>
    public long EstimatedMemorySize => _slots == null ? 0 : (long)_debtBits.Length * sizeof(long);

    /// <summary>The slot table, for a test that checks it is released after dispose. Null once disposed.</summary>
    internal PageSlotTable SlotTableForTests => _slots;
}