using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Typhon.Engine.Internals;

/// <summary>
/// Dedicated background thread that drains the <see cref="WalCommitBuffer"/>, writes WAL records to segment files with durable I/O (FUA), and signals
/// waiting producers based on durability mode.
/// </summary>
/// <remarks>
/// <para>
/// The writer is the single consumer of the MPSC commit buffer. It runs on a dedicated OS thread (<c>IsBackground=true</c>,
/// <see cref="ThreadPriority.AboveNormal"/>, named "Typhon-WAL-Writer").
/// </para>
/// <para>
/// <b>Drain loop:</b>
/// <list type="number">
///   <item><see cref="WalCommitBuffer.TryDrain"/> to collect published frames</item>
///   <item>If no data: <see cref="WalCommitBuffer.WaitForData"/> with GroupCommit timeout, then retry</item>
///   <item>Walk frames to track LSNs and accumulate data</item>
///   <item>Copy to 4096-aligned staging buffer, zero-pad tail</item>
///   <item>Write aligned data to active segment via <see cref="IWalFileIO.WriteAligned"/></item>
///   <item><see cref="WalCommitBuffer.CompleteDrain"/> to advance buffer position</item>
///   <item>Advance <see cref="DurableLsn"/> and wake waiters on <see cref="_durabilitySync"/></item>
///   <item>Check segment rotation threshold (75%)</item>
/// </list>
/// </para>
/// <para>
/// <b>Error handling:</b> WAL write failure sets <see cref="_fatalError"/>. Subsequent <see cref="WaitForDurable"/> calls
/// throw <see cref="WalWriteException"/> (fail-fast per ADR-020).
/// </para>
/// </remarks>
[PublicAPI]
internal sealed unsafe partial class WalWriter : ResourceNode, IMetricSource
{
    // ═══════════════════════════════════════════════════════════════
    // Constants
    // ═══════════════════════════════════════════════════════════════

    private const int PageSize = 4096;
    private const double RotationThreshold = 0.75;

    // ═══════════════════════════════════════════════════════════════
    // Dependencies
    // ═══════════════════════════════════════════════════════════════

    private readonly WalCommitBuffer _commitBuffer;
    private readonly WalSegmentManager _segmentManager;
    private readonly IWalFileIO _fileIO;
    private readonly WalWriterOptions _options;
    private readonly IMemoryAllocator _allocator;

    /// <summary>Optional logger, set post-construction by engine initialization.</summary>
    internal ILogger Logger { get; set; }

    // ═══════════════════════════════════════════════════════════════
    // Staging buffer (4096-aligned for O_DIRECT)
    // ═══════════════════════════════════════════════════════════════

    private readonly PinnedMemoryBlock _stagingBlock;
    private readonly byte* _stagingBuffer;
    private readonly int _stagingBufferSize;

    // ═══════════════════════════════════════════════════════════════
    // Thread lifecycle
    // ═══════════════════════════════════════════════════════════════

    private Thread _thread;
    private volatile bool _shutdown;
    private readonly Lock _lifecycleLock = new();

    // ═══════════════════════════════════════════════════════════════
    // Durability signaling
    // ═══════════════════════════════════════════════════════════════

    private long _durableLsn;

    /// <summary>
    /// Monitor the waiters of <see cref="WaitForDurableSlow"/> block on. Pulsed on every durable-LSN advance, a fatal error, the writer's stop and a
    /// waiter's cancellation. A monitor, not a shared reset event: a waiter re-checks its own LSN under the lock, so no waiter can clear a signal another
    /// one needed (#1529).
    /// </summary>
    private readonly object _durabilitySync = new();

    /// <summary>
    /// Threads inside <see cref="WaitForDurableSlow"/>. Lets <see cref="AdvanceDurable"/> skip the lock when nobody waits. Dekker pairing: the waiter
    /// increments (full fence) before reading <see cref="_durableLsn"/>, the writer CASes <see cref="_durableLsn"/> (full fence) before reading this
    /// count, so at least one side sees the other's store.
    /// </summary>
    private int _durabilityWaiters;

    /// <summary>
    /// Set by <see cref="Dispose(bool)"/> once the writer thread has exited: nothing advances <see cref="_durableLsn"/> any more, so a waiter whose LSN is
    /// still ahead of it throws instead of sleeping to its deadline.
    /// </summary>
    private volatile bool _stopped;

    /// <summary>
    /// Longest single <see cref="Monitor.Wait(object,int)"/> in <see cref="WaitForDurableSlow"/>. A backstop only: every event a waiter reacts to (advance,
    /// fatal error, stop, cancellation) pulses the monitor.
    /// </summary>
    private const int DurabilityWaitSliceMs = 100;

    /// <summary>Test seam: called with each slice <see cref="WaitForDurabilitySignal"/> is about to sleep, so a test can check the clamp without timing
    /// the OS's wake-up.</summary>
    internal Action<int> DurabilityWaitSliceProbe { get; set; }

    // ═══════════════════════════════════════════════════════════════
    // CRC chain state (single-threaded — writer thread only)
    // ═══════════════════════════════════════════════════════════════

    private uint _lastFooterCrc;

    /// <summary>
    /// Highest LSN whose bytes are already written into the active segment. <see cref="WalSegmentContext.LastLSN"/> is only
    /// stamped at rotation time, so the fit-driven rotation at step 4a — which happens BEFORE a batch is written and must
    /// therefore seal the outgoing segment at the PREVIOUS batch's high LSN — has nothing else to read. Writer-thread only.
    /// </summary>
    private long _lastWrittenLsn;

    // ═══════════════════════════════════════════════════════════════
    // Error state
    // ═══════════════════════════════════════════════════════════════

    private volatile Exception _fatalError;

    // ═══════════════════════════════════════════════════════════════
    // Flush request (for Deferred mode explicit Flush)
    // ═══════════════════════════════════════════════════════════════

    private volatile bool _flushRequested;

    // ═══════════════════════════════════════════════════════════════
    // Segment-switch request (online backup, W2)
    // ═══════════════════════════════════════════════════════════════

    // Tickets: a requester increments _switchRequested; the writer thread rotates (if the active segment holds a record) and then publishes the
    // ticket it served in _switchServed. Only the writer thread writes _switchServed.
    private long _switchRequested;
    private long _switchServed;

    // ═══════════════════════════════════════════════════════════════
    // Metrics
    // ═══════════════════════════════════════════════════════════════

    private long _totalBytesWritten;
    private long _totalFlushes;
    private long _lastFlushUs;
    private double _meanFlushUs;
    private long _maxFlushUs;

    // ═══════════════════════════════════════════════════════════════
    // Constructor
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Creates a new WAL writer. Call <see cref="Start"/> to begin the writer thread.
    /// </summary>
    /// <param name="commitBuffer">The MPSC commit buffer to drain.</param>
    /// <param name="segmentManager">Manages WAL segment files.</param>
    /// <param name="fileIO">Platform I/O abstraction.</param>
    /// <param name="options">Writer configuration.</param>
    /// <param name="allocator">Memory allocator for the staging buffer.</param>
    /// <param name="parent">Parent resource node (typically <c>registry.Durability</c>).</param>
    internal WalWriter(WalCommitBuffer commitBuffer, WalSegmentManager segmentManager, IWalFileIO fileIO, WalWriterOptions options, IMemoryAllocator allocator, 
        IResource parent) : base("WalWriter", ResourceType.WAL, ValidatedParent(parent, () =>
        {
            ArgumentNullException.ThrowIfNull(commitBuffer);
            ArgumentNullException.ThrowIfNull(segmentManager);
            ArgumentNullException.ThrowIfNull(fileIO);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(allocator);
        }))
    {
        _commitBuffer = commitBuffer;
        _segmentManager = segmentManager;
        _fileIO = fileIO;
        _options = options;
        _allocator = allocator;

        _stagingBufferSize = options.StagingBufferSize;
        _stagingBlock = allocator.AllocatePinned("WalWriter.Staging", this, _stagingBufferSize, true, PageSize);
        _stagingBuffer = _stagingBlock.DataAsPointer;
    }

    // ═══════════════════════════════════════════════════════════════
    // Public properties
    // ═══════════════════════════════════════════════════════════════

    /// <summary>The highest LSN that has been durably written to stable media.</summary>
    public long DurableLsn => Interlocked.Read(ref _durableLsn);

    /// <summary>
    /// Seeds the durable watermark to a value already durable on disk from a prior lifecycle — used by crash recovery to mark the
    /// replayed WAL frontier as durable so the post-recovery seal checkpoint targets it (the cycle's targetLsn is DurableLsn, which
    /// is otherwise 0 on a fresh-opened writer). Monotonic; safe to call before the writer has produced any records this session.
    /// </summary>
    internal void SeedDurableLsn(long lsn) => AdvanceDurable(lsn);

    /// <summary>Whether the writer thread is currently running.</summary>
    public bool IsRunning => _thread != null && _thread.IsAlive;

    /// <summary>Threads currently inside a slow durability wait — lets a test stage a waiter that is blocked before it fires the event under test.</summary>
    internal int DurabilityWaitersForTest => Volatile.Read(ref _durabilityWaiters);

    /// <summary>Whether a fatal I/O error has occurred.</summary>
    public bool HasFatalError => _fatalError != null;

    /// <summary>Total bytes written to WAL segments since startup.</summary>
    public long TotalBytesWritten => Interlocked.Read(ref _totalBytesWritten);

    /// <summary>Total number of flush operations performed.</summary>
    public long TotalFlushes => Interlocked.Read(ref _totalFlushes);

    // ═══════════════════════════════════════════════════════════════
    // Producer API
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Requests a flush of the current buffer contents. Used by <see cref="DurabilityMode.Deferred"/>
    /// for explicit <c>Flush()</c> calls.
    /// </summary>
    public void RequestFlush()
    {
        _flushRequested = true;
        _commitBuffer.Signal(); // Wake the writer thread so it doesn't wait for the full GroupCommit interval
    }

    /// <summary>
    /// Asks the writer to seal the active segment at its next batch boundary, or at once when it is idle, so the records written so far sit in a sealed
    /// segment and later ones in a new one (online backup, W2: it keeps a backup's WAL tail short). A segment holding no record is not rotated.
    /// </summary>
    /// <returns>The request's ticket: the request is served once <see cref="SwitchesServed"/> reaches it.</returns>
    internal long RequestSegmentSwitch()
    {
        var ticket = Interlocked.Increment(ref _switchRequested);
        _commitBuffer.Signal();
        return ticket;
    }

    /// <summary>The highest switch ticket the writer has served (rotated, or skipped because the active segment was empty).</summary>
    internal long SwitchesServed => Volatile.Read(ref _switchServed);

    /// <summary>
    /// Serves a pending switch request, on the writer thread (or a stopped writer's synchronous drain). <paramref name="lastWrittenLsn"/> is the high
    /// LSN of the last batch written into the active segment. Resets the CRC chain when it rotates, as every rotation does.
    /// </summary>
    private void ServeSwitchRequest(long lastWrittenLsn)
    {
        var requested = Volatile.Read(ref _switchRequested);
        if (requested == _switchServed)
        {
            return;
        }

        var active = _segmentManager.ActiveSegment;
        if (active != null && active.WriteOffset > WalSegmentHeader.SizeInBytes)
        {
            var sealAt = Math.Max(lastWrittenLsn, active.FirstLSN - 1);
            using var rotateScope = TyphonEvent.BeginWalSegmentRotate((int)active.SegmentId);
            _segmentManager.RotateSegment(sealAt + 1, sealAt);
            _lastFooterCrc = 0;
        }

        Volatile.Write(ref _switchServed, requested);
    }

    /// <summary>The LSN the active segment ends at, were it sealed now. A rotation names it to the reclaim gate and to the next segment's header.</summary>
    private long SealLsn => Math.Max(_lastWrittenLsn, _segmentManager.ActiveSegment.FirstLSN - 1);

    /// <summary>
    /// Blocks the caller until the specified LSN has been durably written to stable media.
    /// Used by <see cref="DurabilityMode.Immediate"/> producers and explicit <c>Flush()</c> callers.
    /// </summary>
    /// <param name="lsn">The LSN that must be durable before returning.</param>
    /// <param name="ctx">Wait context with timeout/cancellation.</param>
    /// <exception cref="WalWriteException">A fatal I/O error occurred — no further durable commits possible.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WaitForDurable(long lsn, ref WaitContext ctx)
    {
        // Fast path: already durable, returns inline. The WalWait span and wait loop live in WaitForDurableSlow so this shim stays EH-free and inlinable into
        // the per-commit caller (Transaction.PersistAndFinalize).
        if (Interlocked.Read(ref _durableLsn) >= lsn)
        {
            return;
        }
        WaitForDurableSlow(lsn, ref ctx);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WaitForDurableSlow(long lsn, ref WaitContext ctx)
    {
        // Check for fatal error
        if (_fatalError != null)
        {
            ThrowHelper.ThrowWalWriteFailure(_fatalError);
        }

        // Slow path — actual wait. The WalWait span captures how long this thread blocked waiting for the WAL writer to catch up.
        // Emitted on the CALLING thread (inside TransactionCommit), not the WAL writer thread. Parents under TransactionCommit
        // via the TLS open-span chain, so the viewer shows "Commit contained a WAL wait of N µs".
        using var waitScope = TyphonEvent.BeginWalWait(lsn);

        var waitStart = Stopwatch.GetTimestamp();

        // A cancellation wakes the wait at once rather than at the next backstop slice. Registered once per slow wait, which blocks on an fsync anyway.
        var cancelRegistration = !Unsafe.IsNullRef(ref ctx) && ctx.Token.CanBeCanceled
            ? ctx.Token.UnsafeRegister(static s => ((WalWriter)s).PulseDurabilityWaiters(), this)
            : default;
        try
        {
            while (Interlocked.Read(ref _durableLsn) < lsn)
            {
                if (!Unsafe.IsNullRef(ref ctx) && ctx.ShouldStop)
                {
                    // Elapsed, not Deadline.Remaining — Remaining is TimeSpan.Zero whenever ShouldStop is true, so the exception could only
                    // ever say "timeout after 0ms". See the same fix in WalCommitBuffer.TryClaim's back-pressure loop.
                    ThrowHelper.ThrowWalBackPressureTimeout(0, Stopwatch.GetElapsedTime(waitStart));
                }

                if (_fatalError != null)
                {
                    ThrowHelper.ThrowWalWriteFailure(_fatalError);
                }

                ObjectDisposedException.ThrowIf(_stopped, this);
                WaitForDurabilitySignal(lsn, ref ctx);
            }
        }
        finally
        {
            cancelRegistration.Dispose();
        }
    }

    /// <summary>
    /// Blocks until <see cref="_durabilitySync"/> is pulsed (an advance, a fatal error, the writer's stop, a cancellation) or one backstop slice elapses;
    /// the caller's loop re-checks every condition. Never a timed poll on the normal path: a 1 ms kernel-wait timeout rounds up to the 15.6 ms Windows
    /// timer quantum (#1529).
    /// </summary>
    /// <remarks>
    /// A deadline under 1 ms away is not slept on: <c>Monitor.Wait(1)</c> would overrun it by up to a quantum, so the thread yields and the loop re-checks
    /// (a spin of at most that last millisecond). A longer deadline still expires at timer resolution: the wait wakes at the first tick past it.
    /// </remarks>
    private void WaitForDurabilitySignal(long lsn, ref WaitContext ctx)
    {
        var sliceMs = DurabilityWaitSliceMs;
        if (!Unsafe.IsNullRef(ref ctx))
        {
            var remaining = ctx.Deadline.RemainingMilliseconds;
            if (remaining == 0)
            {
                Thread.Yield();
                return;
            }

            if (remaining > 0)
            {
                sliceMs = Math.Min(sliceMs, remaining);
            }
        }

        DurabilityWaitSliceProbe?.Invoke(sliceMs);
        Interlocked.Increment(ref _durabilityWaiters);
        try
        {
            lock (_durabilitySync)
            {
                if (Interlocked.Read(ref _durableLsn) < lsn && _fatalError == null && !_stopped)
                {
                    Monitor.Wait(_durabilitySync, sliceMs);
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _durabilityWaiters);
        }
    }

    /// <summary>Wakes every <see cref="WaitForDurableSlow"/> waiter to re-check its LSN and the fatal-error flag.</summary>
    private void PulseDurabilityWaiters()
    {
        lock (_durabilitySync)
        {
            Monitor.PulseAll(_durabilitySync);
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // Lifecycle
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Starts the WAL writer thread. Idempotent — does nothing if already running.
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
            _thread = new Thread(WriterLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "Typhon-WAL-Writer"
            };
            _thread.Start();
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // IMetricSource
    // ═══════════════════════════════════════════════════════════════

    /// <inheritdoc />
    public void ReadMetrics(IMetricWriter writer)
    {
        writer.WriteThroughput("BytesWritten", _totalBytesWritten);
        writer.WriteThroughput("Flushes", _totalFlushes);
        writer.WriteDuration("FlushLatency", _lastFlushUs, (long)_meanFlushUs, _maxFlushUs);

        var segment = _segmentManager.ActiveSegment;
        if (segment != null)
        {
            writer.WriteThroughput("ActiveSegmentId", segment.SegmentId);
        }
    }

    /// <inheritdoc />
    public void ResetPeaks() => _maxFlushUs = _lastFlushUs;

    // ═══════════════════════════════════════════════════════════════
    // Writer loop (core — runs on dedicated thread)
    // ═══════════════════════════════════════════════════════════════

    [LoggerMessage(Level = LogLevel.Debug, Message = "WAL writer thread started")]
    private static partial void LogWriterStarted(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "WAL writer: loop iter, nextLsn={NextLsn} drain={DrainPos} tail={TailPos} swap={Swap} inflight={Inflight} active={Active}")]
    private static partial void LogLoopIteration(ILogger logger, long nextLsn, long drainPos, long tailPos, int swap, int inflight, int active);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "WAL batch of {Bytes} bytes does not fit the active segment, rotating before the write (sealing at LSN {LastLsn})")]
    private static partial void LogBatchDoesNotFit(ILogger logger, int bytes, long lastLsn);

    [LoggerMessage(Level = LogLevel.Debug, Message = "WAL writer: advancing durable LSN to {DurableLsn}, wrote {BytesWritten} bytes ({FrameCount} frames)")]
    private static partial void LogAdvancingDurable(ILogger logger, long durableLsn, int bytesWritten, int frameCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "WAL segment rotation at {Utilization:P0}, rotating after LSN {LastLsn}")]
    private static partial void LogRotationStart(ILogger logger, double utilization, long lastLsn);

    [LoggerMessage(Level = LogLevel.Information, Message = "WAL segment rotation complete, new segment {SegmentId}")]
    private static partial void LogRotationComplete(ILogger logger, long segmentId);

    [LoggerMessage(Level = LogLevel.Error, Message = "WAL segment rotation FAILED")]
    private static partial void LogRotationFailed(ILogger logger, Exception error);

    [LoggerMessage(Level = LogLevel.Debug, Message = "WAL writer: shutdown requested, draining remaining")]
    private static partial void LogShutdownDraining(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "WAL writer: still draining after {Seconds} s; the close waits")]
    private static partial void LogShutdownWaiting(ILogger logger, int seconds);

    [LoggerMessage(Level = LogLevel.Critical, Message = "WAL writer FATAL error — thread terminating")]
    private static partial void LogWriterFatal(ILogger logger, Exception error);

    private void WriterLoop()
    {
        if (Logger != null)
        {
            LogWriterStarted(Logger);
        }
        try
        {
            while (!_shutdown)
            {
                // [LoggerMessage]: the params overload boxed six values and allocated their array on every loop pass, filtered or not (#1623 residual).
                if (Logger != null)
                {
                    LogLoopIteration(Logger, _commitBuffer.NextLsn, _commitBuffer.DrainPosition, _commitBuffer.TailPosition, _commitBuffer.SwapState,
                        _commitBuffer.InflightCount, _commitBuffer.ActiveBufferIndex);
                }

                // 1. Try to drain published frames from the commit buffer
                if (!_commitBuffer.TryDrain(out var data, out var frameCount))
                {
                    // 2. No data — wait with GroupCommit timeout
                    if (_shutdown)
                    {
                        break;
                    }

                    _commitBuffer.WaitForData(_options.GroupCommitIntervalMs);

                    // Retry drain after waking
                    if (!_commitBuffer.TryDrain(out data, out frameCount))
                    {
                        // Still no data — handle GroupCommit timer flush if needed
                        if (_flushRequested)
                        {
                            // Phase 8: GroupCommit instant — captures the trigger interval + producer thread for latency analysis.
                            TyphonEvent.EmitDurabilityWalGroupCommit((ushort)Math.Min(_options.GroupCommitIntervalMs, ushort.MaxValue), Environment.CurrentManagedThreadId);
                            _flushRequested = false;
                            PerformFlush();
                        }

                        // An idle writer never reaches the post-write rotation below, so a switch request is served here too (W2).
                        ServeSwitchRequest(_lastWrittenLsn);
                        continue;
                    }
                }

                // 3. Highest LSN actually contained in this drained batch (LOG-05 honest watermark). TryDrain accumulated it from the drained frames' headers.
                //    This is NOT NextLsn - 1: that counts claims which have been assigned an LSN but whose frames are not yet drained/written, so advancing the
                //    durable watermark to it falsely acknowledges records still sitting in the buffer (TXW-2). LastDrainHighLsn never exceeds bytes about to be written.
                long batchHighLsn = _commitBuffer.LastDrainHighLsn;

                // WalFlush span: covers the write + signal cycle. The WAL writer thread claims its own ThreadSlotRegistry slot
                // on first emit, so it appears as a dedicated lane in the viewer.
                // Phase 8: kind 80 stays as the wrapper; QueueDrain/OsWrite/Signal sub-spans nest inside via the TLS open-span
                // chain so the viewer renders them as children of the existing WalFlush span.
                var flushScope = TyphonEvent.BeginWalFlush(data.Length, frameCount, batchHighLsn);
                try
                {

                    // 4. Copy to staging buffer with 4096-byte alignment
                    var bytesToWrite = AlignUp(data.Length, PageSize);

                    // 4a. Fit-driven rotation (WR-03 / #785). The threshold check at step 8 runs AFTER the write, so on its
                    // own it cannot stop a batch bigger than the room left from being appended past the segment's declared
                    // end — where WalSegmentReader, which bounds its scan by the header's declared SegmentSize, can never
                    // see it. Rotating HERE is what makes "every written record lies inside a declared segment" structural
                    // rather than a coincidence of how SegmentSize and the commit-buffer capacity happen to be configured.
                    // Must precede the staging copy: PatchChunkCrcs continues the _lastFooterCrc chain, which resets per
                    // segment, so the rotation has to be visible before this batch's CRCs are computed.
                    if (!_segmentManager.ActiveSegmentCanHold(bytesToWrite))
                    {
                        var sealAt = SealLsn;
                        if (Logger != null)
                        {
                            LogBatchDoesNotFit(Logger, bytesToWrite, sealAt);
                        }
                        using var fitRotateScope = TyphonEvent.BeginWalSegmentRotate((int)(_segmentManager.ActiveSegment?.SegmentId ?? -1));
                        _segmentManager.RotateSegment(sealAt + 1, sealAt, bytesToWrite);
                        _lastFooterCrc = 0; // Reset CRC chain for new segment
                    }

                    // Phase 8: Buffer span — covers the staging-buffer copy + zero-pad + CRC patch.
                    var bufferScope = TyphonEvent.BeginDurabilityWalBuffer(bytesToWrite, bytesToWrite - data.Length);
                    try
                    {
                        if (bytesToWrite > _stagingBufferSize)
                        {
                            // Data exceeds staging buffer — write in chunks
                            WriteInChunks(data);
                        }
                        else
                        {
                            // Copy data to staging buffer and zero-pad
                            data.CopyTo(new Span<byte>(_stagingBuffer, _stagingBufferSize));

                            // Zero-pad the remainder to the 4096 boundary
                            var padStart = data.Length;
                            var padLength = bytesToWrite - padStart;
                            if (padLength > 0)
                            {
                                new Span<byte>(_stagingBuffer + padStart, padLength).Clear();
                            }

                            // Patch chunk CRCs before writing to disk
                            PatchChunkCrcs(new Span<byte>(_stagingBuffer, _stagingBufferSize), data.Length);
                        }
                    }
                    finally
                    {
                        bufferScope.Dispose();
                    }

                    // Phase 8: OsWrite span — covers the actual disk write (WriteAligned + fsync via direct I/O).
                    if (bytesToWrite <= _stagingBufferSize)
                    {
                        var osWriteScope = TyphonEvent.BeginDurabilityWalOsWrite(bytesToWrite, frameCount, batchHighLsn);
                        try
                        {
                            // 5. Write aligned to active segment
                            var segment = _segmentManager.ActiveSegment;
                            var writeSpan = new ReadOnlySpan<byte>(_stagingBuffer, bytesToWrite);

                            var flushStart = Stopwatch.GetTimestamp();
                            _fileIO.WriteAligned(segment.Handle, segment.WriteOffset, writeSpan);
                            RecordFlushLatency(flushStart);

                            segment.WriteOffset += bytesToWrite;
                            segment.CompleteBatch();
                            Interlocked.Add(ref _totalBytesWritten, bytesToWrite);
                        }
                        finally
                        {
                            osWriteScope.Dispose();
                        }
                    }

                    // 6. Complete drain to advance buffer position. Phase 8: QueueDrain span — covers the drain advance.
                    var queueDrainScope = TyphonEvent.BeginDurabilityWalQueueDrain(data.Length, frameCount);
                    try
                    {
                        _commitBuffer.CompleteDrain(data.Length);
                    }
                    finally
                    {
                        queueDrainScope.Dispose();
                    }


                    // 7. Advance durable LSN and signal waiters. Phase 8: Signal span — LSN advance + waiter wake-up.
                    //    The outer check only gates span emission (avoid creating the Signal span when no advance is likely); AdvanceDurable performs the
                    //    monotonic advance itself.
                    if (batchHighLsn > Interlocked.Read(ref _durableLsn))
                    {
                        var signalScope = TyphonEvent.BeginDurabilityWalSignal(batchHighLsn);
                        try
                        {
                            if (Logger != null)
                            {
                                LogAdvancingDurable(Logger, batchHighLsn, bytesToWrite, frameCount);
                            }
                            AdvanceDurable(batchHighLsn);
                        }
                        finally
                        {
                            signalScope.Dispose();
                        }
                    }

                    Interlocked.Increment(ref _totalFlushes);

                    // This batch's bytes are now in the active segment — record where it ends so the next batch's fit check
                    // (step 4a) can seal the segment at the right LSN if it has to rotate before writing.
                    // A batch of abandoned claims alone has no high LSN (0): the segment still ends where the last record did.
                    _lastWrittenLsn = Math.Max(_lastWrittenLsn, batchHighLsn);

                    // 8. Check segment rotation threshold, then any switch request (W2): one volatile read per drained batch
                    if (Volatile.Read(ref _switchRequested) != _switchServed)
                    {
                        ServeSwitchRequest(_lastWrittenLsn);
                    }

                    if (_segmentManager.ActiveSegmentUtilization >= RotationThreshold)
                    {
                        if (Logger != null)
                        {
                            LogRotationStart(Logger, _segmentManager.ActiveSegmentUtilization, SealLsn);
                        }
                        using var rotateScope = TyphonEvent.BeginWalSegmentRotate((int)(_segmentManager.ActiveSegment?.SegmentId ?? -1));
                        try
                        {
                            _segmentManager.RotateSegment(SealLsn + 1, SealLsn);
                            _lastFooterCrc = 0; // Reset CRC chain for new segment
                            if (Logger != null)
                            {
                                LogRotationComplete(Logger, _segmentManager.ActiveSegment?.SegmentId ?? -1);
                            }
                        }
                        catch (Exception rotEx)
                        {
                            if (Logger != null)
                            {
                                LogRotationFailed(Logger, rotEx);
                            }
                            throw; // Let outer catch handle it
                        }
                    }

                    // Handle explicit flush request
                    if (_flushRequested)
                    {
                        _flushRequested = false;
                        PerformFlush();
                    }

                } // end WalFlush try
                finally
                {
                    flushScope.Dispose();
                }
            }

            // Shutdown: drain any remaining data
            if (Logger != null)
            {
                LogShutdownDraining(Logger);
            }
            DrainRemaining();
        }
        catch (Exception ex)
        {
            // Fatal I/O error — set error flag and wake all waiters
            if (Logger != null)
            {
                LogWriterFatal(Logger, ex);
            }
            _fatalError = ex;
            // Unconditional: a volatile store followed by a load of the waiter count is not Dekker-safe, and this path runs once.
            PulseDurabilityWaiters();
        }
    }

    /// <summary>
    /// Writes a drained batch larger than the staging buffer. The CRC chain must be patched over the WHOLE batch in one pass: a record-batch chunk can be up to
    /// <see cref="RecordCodec.DefaultMaxChunkSize"/> (~64 KB) and a single committed frame up to the commit-buffer capacity (megabytes), so a chunk routinely straddles
    /// a staging-sized write boundary. Patching per-write-slice (the old behaviour) left any straddling chunk's footer CRC at its zero placeholder, which recovery then
    /// reads as a CRC break and treats as a torn tail — silently truncating the WAL at that point and losing every record after it. So patch first, then stream.
    /// </summary>
    /// <remarks>
    /// Patching happens in place on the drained region of the commit buffer. The WAL writer is the buffer's single consumer and producers never touch a frame once it is
    /// published (they only claim space ahead of the tail), so mutating the published bytes here races with nothing; the region is recycled (cleared) only on the next
    /// buffer swap, well after this write completes. Intermediate slices are exactly <see cref="_stagingBufferSize"/> (a 4096 multiple), so the batch lands contiguously
    /// on disk — identical bytes to what the single-write path would produce — with zero padding only after the final slice.
    /// </remarks>
    private void WriteInChunks(ReadOnlySpan<byte> data)
    {
        var segment = _segmentManager.ActiveSegment;

        // Patch the entire batch's CRC chain in one pass before any byte reaches disk (see remarks). `data` aliases the pinned commit buffer, so a writable view over the
        // same memory is sound — the bytes are mutable; the ReadOnlySpan is only an access restriction on this seam.
        PatchChunkCrcs(MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(data), data.Length), data.Length);

        int offset = 0;
        while (offset < data.Length)
        {
            var sliceLen = Math.Min(data.Length - offset, _stagingBufferSize);
            var writeLen = AlignUp(sliceLen, PageSize);

            // Copy the already-patched slice to the aligned staging buffer (the O_DIRECT write source must be page-aligned; the commit buffer is only 64-byte aligned).
            data.Slice(offset, sliceLen).CopyTo(new Span<byte>(_stagingBuffer, _stagingBufferSize));

            // Zero-pad the tail — only ever non-empty on the final slice, since intermediate slices are a whole _stagingBufferSize (page multiple) and stay contiguous.
            var padLen = writeLen - sliceLen;
            if (padLen > 0)
            {
                new Span<byte>(_stagingBuffer + sliceLen, padLen).Clear();
            }

            var writeSpan = new ReadOnlySpan<byte>(_stagingBuffer, writeLen);

            var flushStart = Stopwatch.GetTimestamp();
            _fileIO.WriteAligned(segment.Handle, segment.WriteOffset, writeSpan);
            RecordFlushLatency(flushStart);

            segment.WriteOffset += writeLen;
            Interlocked.Add(ref _totalBytesWritten, writeLen);
            offset += sliceLen;
        }

        segment.CompleteBatch();   // only now: a reader of the batch end must never see a slice of this batch without the rest (BKP-04)
    }

    /// <summary>
    /// Performs an explicit flush (FlushFileBuffers) for GroupCommit timer or Deferred Flush().
    /// </summary>
    private void PerformFlush()
    {
        var segment = _segmentManager.ActiveSegment;
        if (segment?.Handle != null)
        {
            _fileIO.FlushBuffers(segment.Handle);
        }
    }

    /// <summary>
    /// Drains any remaining committed frames during shutdown.
    /// </summary>
    /// <remarks>
    /// Runs on the writer thread once <see cref="WriterLoop"/> breaks, and catches frames published in the window between the loop's last failed
    /// <c>TryDrain</c> and its shutdown <c>break</c>. <c>internal</c> rather than <c>private</c> so a test can drive this path deterministically — that window
    /// is not externally schedulable — following the same seam as <see cref="DrainAndWriteSync"/>. Must not be called while the writer thread is running.
    /// </remarks>
    internal void DrainRemaining()
    {
        // One final drain attempt
        if (_commitBuffer.TryDrain(out var data, out var frameCount) && frameCount > 0)
        {
            var bytesToWrite = AlignUp(data.Length, PageSize);

            // WP-03: every drained byte must reach WriteAligned BEFORE CompleteDrain discards the batch and AdvanceDurable moves the watermark over it. The
            // staging path below can only carry a batch that fits in _stagingBufferSize (256 KB default); the commit-buffer half is megabytes, so a large last
            // commit or a fat fence batch at Dispose overflows it. Without this branch that batch was silently dropped on an orderly shutdown while DurableLsn
            // advanced past it — recovery then starts after the watermark and never looks for the missing records (#580). Mirrors WriterLoop.
            if (bytesToWrite > _stagingBufferSize)
            {
                // Data exceeds staging buffer — write in chunks (patches the CRC chain and advances WriteOffset itself)
                if (_segmentManager.ActiveSegment?.Handle != null)
                {
                    WriteInChunks(data);
                }
            }
            else
            {
                data.CopyTo(new Span<byte>(_stagingBuffer, _stagingBufferSize));

                var padLen = bytesToWrite - data.Length;
                if (padLen > 0)
                {
                    new Span<byte>(_stagingBuffer + data.Length, padLen).Clear();
                }

                // Patch chunk CRCs before writing to disk
                PatchChunkCrcs(new Span<byte>(_stagingBuffer, _stagingBufferSize), data.Length);

                var segment = _segmentManager.ActiveSegment;
                if (segment?.Handle != null)
                {
                    var writeSpan = new ReadOnlySpan<byte>(_stagingBuffer, bytesToWrite);
                    _fileIO.WriteAligned(segment.Handle, segment.WriteOffset, writeSpan);
                    segment.WriteOffset += bytesToWrite;
                    segment.CompleteBatch();
                    Interlocked.Add(ref _totalBytesWritten, bytesToWrite);
                }
            }

            _commitBuffer.CompleteDrain(data.Length);

            // Final durable LSN advance — honest watermark over the drained frames (LOG-05), monotonic; never NextLsn - 1 (TXW-2).
            AdvanceDurable(_commitBuffer.LastDrainHighLsn);
        }

        // Final flush to ensure everything is on stable media
        PerformFlush();
    }

    // ═══════════════════════════════════════════════════════════════
    // Synchronous drain (crash-simulation tests — OQ-3)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Synchronously drains and writes every currently-published WAL frame on the CALLING thread, then flushes — the deterministic equivalent of running the
    /// background drain loop to quiescence. Runs the same staging-copy → CRC-patch → <see cref="IWalFileIO.WriteAligned"/> → durable-watermark-advance path as
    /// <see cref="WriterLoop"/> (minus telemetry spans), so a crash-simulation test can drive the real write path and fail the underlying <see cref="IWalFileIO"/>
    /// at a chosen write/flush boundary, then inspect the resulting on-disk state.
    /// </summary>
    /// <remarks>
    /// The background writer thread MUST NOT be running: the CRC chain state (<see cref="_lastFooterCrc"/>) assumes single-threaded access. Crash tests either never
    /// call <see cref="Start"/> or stop the thread first.
    /// </remarks>
    internal void DrainAndWriteSync()
    {
        if (IsRunning)
        {
            ThrowHelper.ThrowInvalidOp("DrainAndWriteSync must not be called while the WAL writer thread is running (CRC chain state is single-threaded).");
        }

        while (_commitBuffer.TryDrain(out var data, out var frameCount))
        {
            if (frameCount == 0)
            {
                break;
            }

            // Honest watermark over exactly these frames (LOG-05), captured before the write so a crash mid-write leaves the watermark unadvanced.
            var batchHighLsn = _commitBuffer.LastDrainHighLsn;
            var bytesToWrite = AlignUp(data.Length, PageSize);

            if (bytesToWrite > _stagingBufferSize)
            {
                WriteInChunks(data);
            }
            else
            {
                data.CopyTo(new Span<byte>(_stagingBuffer, _stagingBufferSize));

                var padLength = bytesToWrite - data.Length;
                if (padLength > 0)
                {
                    new Span<byte>(_stagingBuffer + data.Length, padLength).Clear();
                }

                PatchChunkCrcs(new Span<byte>(_stagingBuffer, _stagingBufferSize), data.Length);

                var segment = _segmentManager.ActiveSegment;
                var writeSpan = new ReadOnlySpan<byte>(_stagingBuffer, bytesToWrite);
                _fileIO.WriteAligned(segment.Handle, segment.WriteOffset, writeSpan);
                segment.WriteOffset += bytesToWrite;
                segment.CompleteBatch();
                Interlocked.Add(ref _totalBytesWritten, bytesToWrite);
            }

            _commitBuffer.CompleteDrain(data.Length);

            AdvanceDurable(batchHighLsn);

            Interlocked.Increment(ref _totalFlushes);

            _lastWrittenLsn = Math.Max(_lastWrittenLsn, batchHighLsn);

            // Segment rotation parity with WriterLoop so multi-segment sync workloads behave like production.
            ServeSwitchRequest(_lastWrittenLsn);
            if (_segmentManager.ActiveSegmentUtilization >= RotationThreshold)
            {
                _segmentManager.RotateSegment(SealLsn + 1, SealLsn);
                _lastFooterCrc = 0;
            }
        }

        ServeSwitchRequest(_lastWrittenLsn);
        PerformFlush();
    }

    // ═══════════════════════════════════════════════════════════════
    // CRC patching (single-threaded — writer thread only)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Patches PrevCRC and footer CRC for all chunks within the staging data.
    /// Called after data is copied to the staging buffer but before <see cref="IWalFileIO.WriteAligned"/>.
    /// Walks frame-by-frame, chunk-by-chunk, maintaining the CRC chain in <see cref="_lastFooterCrc"/>.
    /// </summary>
    private void PatchChunkCrcs(Span<byte> stagingData, int dataLength)
    {
        int frameOffset = 0;
        while (frameOffset + WalFrameHeader.SizeInBytes <= dataLength)
        {
            ref var frameHeader = ref Unsafe.As<byte, WalFrameHeader>(ref stagingData[frameOffset]);
            if (frameHeader.FrameLength <= 0)
            {
                break;
            }

            var frameEnd = frameOffset + frameHeader.FrameLength;
            if (frameEnd > dataLength)
            {
                break;
            }

            var chunkOffset = frameOffset + WalFrameHeader.SizeInBytes;
            for (int i = 0; i < frameHeader.RecordCount; i++)
            {
                if (chunkOffset + WalChunkHeader.SizeInBytes > frameEnd)
                {
                    break;
                }

                ref var chunkHeader = ref Unsafe.As<byte, WalChunkHeader>(ref stagingData[chunkOffset]);

                // Validate chunk fits within frame bounds
                if (chunkHeader.ChunkSize < WalChunkHeader.SizeInBytes + WalChunkFooter.SizeInBytes ||
                    chunkOffset + chunkHeader.ChunkSize > frameEnd)
                {
                    break;
                }

                // 1. Patch PrevCRC from writer's chain state
                chunkHeader.PrevCRC = _lastFooterCrc;

                // 2. Compute CRC over [0, ChunkSize - FooterSize) — header + body
                var crcSpan = stagingData.Slice(chunkOffset, chunkHeader.ChunkSize - WalChunkFooter.SizeInBytes);
                var crc = Crc32CUtil.Compute(crcSpan);

                // 3. Write footer CRC
                Unsafe.As<byte, uint>(ref stagingData[chunkOffset + chunkHeader.ChunkSize - WalChunkFooter.SizeInBytes]) = crc;

                // 4. Carry forward
                _lastFooterCrc = crc;
                chunkOffset += chunkHeader.ChunkSize;
            }

            frameOffset += frameHeader.FrameLength;
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // Internal helpers
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Monotonically advances the durable watermark to <paramref name="candidate"/> and wakes waiters. The single source of the advance invariant, shared by the
    /// background drain loop, shutdown drain, the synchronous crash-test drain and <see cref="SeedDurableLsn"/>. A CAS loop, not a check-then-store: the
    /// seed runs on the engine's thread, and with a running writer a store could lower the watermark the writer had just raised.
    /// </summary>
    /// <remarks>
    /// The monotonic guard is <b>defence in depth</b>, not a correctness mechanism. It previously justified itself by pointing at claim order and drain order
    /// diverging — "tail and LSN are claimed via two independent <c>Interlocked.Add</c>s" — but that divergence was a bug, not a property to accommodate:
    /// it let the watermark advance past a frame whose bytes were never written, so an <c>Immediate</c> commit could be acknowledged with its record still in
    /// RAM (WP-06 → WP-02, #581). <see cref="WalCommitBuffer.TryClaim"/> now allocates position and LSN in one atomic, so a batch's high LSN can no longer
    /// fall below the watermark for that reason. The guard stays because lowering the watermark would un-acknowledge an already-durable record, and no caller
    /// should be able to cause that by accident.
    /// </remarks>
    private void AdvanceDurable(long candidate)
    {
        var current = Interlocked.Read(ref _durableLsn);
        while (candidate > current)
        {
            var seen = Interlocked.CompareExchange(ref _durableLsn, candidate, current);
            if (seen == current)
            {
                if (Volatile.Read(ref _durabilityWaiters) > 0)
                {
                    PulseDurabilityWaiters();
                }

                return;
            }

            current = seen;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AlignUp(int value, int alignment) => (value + alignment - 1) & ~(alignment - 1);

    private void RecordFlushLatency(long startTimestamp)
    {
        var elapsed = Stopwatch.GetTimestamp() - startTimestamp;
        var us = (long)((double)elapsed / Stopwatch.Frequency * 1_000_000.0);

        _lastFlushUs = us;

        // EMA with alpha = 0.05 (~20-sample window)
        _meanFlushUs = _meanFlushUs * 0.95 + us * 0.05;

        if (us > _maxFlushUs)
        {
            _maxFlushUs = us;
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // Dispose
    // ═══════════════════════════════════════════════════════════════

    private bool _disposed;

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
            _commitBuffer.Signal(); // Wake the writer thread so it sees _shutdown immediately

            // However long the drain takes: the thread writes from the staging block freed below, into segments the caller closes next.
            var waited = 0;
            while (_thread != null && !_thread.Join(TimeSpan.FromSeconds(5)))
            {
                waited += 5;
                if (Logger != null)
                {
                    LogShutdownWaiting(Logger, waited);
                }
            }

            // The shutdown drain has advanced the watermark as far as it will ever go: wake whoever is still waiting past it.
            _stopped = true;
            PulseDurabilityWaiters();

            _stagingBlock.Dispose();
        }

        base.Dispose(disposing);
        _disposed = true;
    }
}
