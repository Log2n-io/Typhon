using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Typhon.Profiler;

/// <summary>
/// Incremental, instance-based variant of <see cref="TraceFileCacheBuilder"/>. The replay path constructs an instance,
/// pumps the trace file's record bytes through <see cref="FeedRawRecords"/>, and disposes (which writes the trailer when the sink
/// supports it). The live path constructs an instance from the engine's Init-frame metadata, pumps each Block frame's
/// decompressed records through <see cref="FeedRawRecords"/>, calls <see cref="FlushCurrentChunk"/> on a 200 ms timer for
/// in-flight chunk visibility, and disposes when the engine sends Shutdown.
/// </summary>
/// <remarks>
/// <para>
/// Behaviorally identical to <see cref="TraceFileCacheBuilder"/> for replay traces — <see cref="Build"/> is the static façade
/// that pumps a file through an instance and disposes. Parity tests assert byte-identical sidecar output across the old
/// static builder, the new static façade, and arbitrary record-span splits driven manually.
/// </para>
/// <para>
/// All record-walking state is held in instance fields (formerly method-locals). The <see cref="FeedRawRecords"/> entry point
/// expects raw record bytes back-to-back exactly matching the inner-loop format consumed by <see cref="TraceFileCacheBuilder"/>:
/// each record begins with a u16 size prefix followed by a u8 kind byte. Multiple records may be passed in a single span and
/// are walked sequentially. Partial records ARE NOT supported across calls — the caller must pass complete records (the engine's
/// block frames already align on record boundaries).
/// </para>
/// </remarks>
public sealed class IncrementalCacheBuilder : IDisposable
{
    private const int CommonHeaderSize = 12;
    private const int SpanHeaderExtSize = 25;
    private const int TraceContextSize = 16;

    /// <summary>
    /// Cap on the pre-tick buffer's size. Pre-tick events are records that arrive before the first <c>TickStart</c>
    /// (engine-startup memory events, GC suspensions, ThreadInfo records). Past this cap, additional pre-tick events are
    /// dropped and counted in <see cref="PreTickDroppedBytes"/>.
    /// </summary>
    public const int PreTickBufferCap = 16 * 1024 * 1024;

    private readonly ICacheChunkSink _sink;
    private readonly bool _ownsSink;
    private readonly double _ticksPerUs;
    private readonly ProfilerHeader _header;
    private readonly byte[] _fingerprint;
    private readonly IReadOnlyDictionary<int, string> _spanNames;

    // Tick + chunk accumulation state (formerly method-locals in TraceFileCacheBuilder.Build).
    private readonly List<TickSummary> _tickSummaries = new(capacity: 4096);
    private readonly Dictionary<int, (uint InvocationCount, double TotalDurationUs)> _systemAggregates = new();
    private readonly List<ChunkManifestEntry> _chunkManifest = new(capacity: 256);

    // Reused scratch buffers (grown as needed) — avoid the allocation churn of building a fresh array on every ~1 Hz
    // metrics snapshot (p95) and on every tick flush (the per-tick key buffers). Only ever touched on the single-threaded
    // build / ingest path (live: the builder lock serializes FeedRawRecords with the metrics read), so no sync is needed.
    private double[] _p95Scratch = [];
    private ushort[] _sysIdxScratch = [];
    private ushort[] _qIdxScratch = [];
    private uint[] _satKeyScratch = [];

    // ── v12 accumulators (#311) ─────────────────────────────────────────────
    // Per-tick scratch state for SystemTickSummary[]. Keyed by systemIndex; flushed at FinalizeCurrentTick().
    private readonly Dictionary<ushort, SystemTickAccumulator> _currentTickSystems = new();
    private readonly List<SystemTickSummary> _systemTickSummaries = new(capacity: 4096);
    // Per-tick scratch state for QueueTickSummary[]. Keyed by queueId; flushed at tick-finalize.
    private readonly Dictionary<ushort, QueueTickEndData> _currentTickQueues = new();
    private readonly List<QueueTickSummary> _queueTickSummaries = new(capacity: 1024);
    private readonly Dictionary<ushort, string> _queueIdToName = new();
    // Per-tick scratch state for PostTickSummary. One row per tick; mutated as each RuntimePhaseSpan arrives.
    private PostTickSummary _currentTickPostMarkers;
    private bool _currentTickPostMarkersHasData;
    private readonly List<PostTickSummary> _postTickSummaries = new(capacity: 4096);
    // Workbench Data Flow module (#327): per-tick scratch state for SystemArchetypeTouchSummary[]. Keyed by (sysIdx, archetypeId);
    // flushed at FinalizeCurrentTick. Sparse — only systems that emitted a SchedulerSystemArchetype event this tick land here.
    private readonly Dictionary<uint, SystemArchetypeTouchAccumulator> _currentTickSystemArchetypeTouches = new();
    private readonly List<SystemArchetypeTouchSummary> _systemArchetypeTouches = new(capacity: 4096);

    // Workbench entity lens (#620): spawn/destroy runs. Unlike the touch rollup there is nothing to accumulate — every lifecycle event *is* a run — so
    // this is a per-tick scratch buffer whose only job is to let FinalizeCurrentTick stamp the authoritative tick number and sort the tick's slice by
    // first key. Sorting per tick keeps the concatenated section sorted by (TickNumber, FirstEntityKey) without ever sorting the whole thing.
    private readonly List<EntityLifecycleRun> _currentTickLifecycleRuns = new();
    private readonly List<EntityLifecycleRun> _entityLifecycleRuns = new(capacity: 4096);

    /// <summary>Entity key from a raw <c>EntityId</c> — the high 48 bits. Consecutive entities differ by 1 here (and by 65,536 in raw value).</summary>
    private static long KeyOf(ulong rawEntityId) => (long)(rawEntityId >> 16);

    /// <summary>Durable per-database routing id from a raw <c>EntityId</c> — the low 16 bits.</summary>
    private static ushort RoutingIdOf(ulong rawEntityId) => (ushort)(rawEntityId & 0xFFFF);

    /// <summary>
    /// Folds one entity-lifecycle wire event (#620) into a buffered run.
    /// </summary>
    /// <remarks>
    /// Lives outside <see cref="FoldV12Event"/>'s switch because BOTH the per-tick fold and the pre-tick path call it. A world populated during setup does
    /// all its spawning before the first <c>TickStart</c>, and those records have to produce the same rows as in-tick ones — the first end-to-end probe of
    /// a real capture returned zero lifecycle rows precisely because they did not.
    /// </remarks>
    private void FoldLifecycleEvent(TraceEventKind kind, ReadOnlySpan<byte> records, int pos, int size)
    {
        switch (kind)
        {
            case TraceEventKind.EcsSpawn:
            {
                // Span event. Required payload: u16 archetypeId. Then the optMask byte, then optional u64 entityId (0x01), i64 tsn (0x02).
                // The entity id is what the whole entity lens joins on, so a record without it contributes nothing and is skipped rather than
                // recorded as a run with a fabricated key.
                if (!TryGetSpanPayload(records, pos, size, requiredBytes: 2, out var payload))
                {
                    return;
                }

                var archetypeId = BinaryPrimitives.ReadUInt16LittleEndian(payload);
                var optMask = payload[2];
                if ((optMask & 0x01) == 0 || payload.Length < 3 + 8)
                {
                    return;
                }

                var rawId = BinaryPrimitives.ReadUInt64LittleEndian(payload[3..]);
                AddLifecycleRun(EntityLifecycleKind.Spawn, archetypeId, RoutingIdOf(rawId), KeyOf(rawId), count: 1);
                return;
            }
            case TraceEventKind.EcsSpawnBatch:
            {
                // Instant event, all-required payload in declaration order: u16 archetypeId, u16 routingId, i64 baseKey, i32 count, i64 tsn = 24 B.
                // No optMask — nothing here is optional, precisely so the cohort can never arrive half-described.
                if (size < CommonHeaderSize + 24)
                {
                    return;
                }

                var batchArchetypeId = BinaryPrimitives.ReadUInt16LittleEndian(records[(pos + CommonHeaderSize)..]);
                var batchRoutingId = BinaryPrimitives.ReadUInt16LittleEndian(records[(pos + CommonHeaderSize + 2)..]);
                var baseKey = BinaryPrimitives.ReadInt64LittleEndian(records[(pos + CommonHeaderSize + 4)..]);
                var batchCount = BinaryPrimitives.ReadInt32LittleEndian(records[(pos + CommonHeaderSize + 12)..]);
                if (batchCount <= 0)
                {
                    return;
                }

                AddLifecycleRun(EntityLifecycleKind.Spawn, batchArchetypeId, batchRoutingId, baseKey, (uint)batchCount);
                return;
            }
            case TraceEventKind.EcsDestroy:
            {
                // Span event. Required payload: u64 entityId. Then optMask, then optional i32 cascadeCount (0x01), i64 tsn (0x02).
                // Only the routing id is recoverable here — the wire event carries no catalog archetype id, and inventing one would join the run to
                // whichever archetype happened to register in that slot (design §5.3).
                if (!TryGetSpanPayload(records, pos, size, requiredBytes: 8, out var destroyPayload))
                {
                    return;
                }

                var destroyedId = BinaryPrimitives.ReadUInt64LittleEndian(destroyPayload);
                AddLifecycleRun(EntityLifecycleKind.Destroy, EntityLifecycleRun.UnknownArchetypeId,
                    RoutingIdOf(destroyedId), KeyOf(destroyedId), count: 1);
                return;
            }
        }
    }

    /// <summary>
    /// Stamps the buffered lifecycle runs with <paramref name="tickNumber"/> and appends them to the section, sorted by first key.
    /// </summary>
    /// <remarks>
    /// Stamping happens here rather than at fold time so the section always agrees with the tick the records were *attributed* to — which for pre-tick
    /// activity is the synthetic tick 0, not the first real tick. Sorting per tick keeps the concatenated section ordered by
    /// <c>(TickNumber, FirstEntityKey)</c> without ever sorting the whole array, which is the cohort endpoint's binary-search precondition.
    /// </remarks>
    private void FlushLifecycleRuns(uint tickNumber)
    {
        if (_currentTickLifecycleRuns.Count == 0)
        {
            return;
        }

        _currentTickLifecycleRuns.Sort(static (a, b) => a.FirstEntityKey.CompareTo(b.FirstEntityKey));
        for (var i = 0; i < _currentTickLifecycleRuns.Count; i++)
        {
            var run = _currentTickLifecycleRuns[i];
            run.TickNumber = tickNumber;
            _entityLifecycleRuns.Add(run);
        }
        _currentTickLifecycleRuns.Clear();
    }

    /// <summary>Buffer one run for the tick in progress. <see cref="FinalizeCurrentTick"/> stamps the tick number and sorts.</summary>
    private void AddLifecycleRun(EntityLifecycleKind kind, ushort archetypeId, ushort routingId, long firstKey, uint count)
        => _currentTickLifecycleRuns.Add(new EntityLifecycleRun
        {
            ArchetypeId = archetypeId,
            RoutingId = routingId,
            FirstEntityKey = firstKey,
            Count = count,
            Kind = (byte)kind,
        });

    /// <summary>
    /// Slices a span record's payload — everything after the variable-length span header. Returns false when the record is too short to hold
    /// <paramref name="requiredBytes"/> of required payload plus the always-present optMask byte that follows it.
    /// </summary>
    private static bool TryGetSpanPayload(ReadOnlySpan<byte> records, int pos, int size, int requiredBytes, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        if (size < CommonHeaderSize + SpanHeaderExtSize)
        {
            return false;
        }

        var spanFlags = records[pos + 36];
        var headerSize = TraceRecordHeader.SpanHeaderSize((spanFlags & 0x01) != 0, (spanFlags & 0x02) != 0);
        if (headerSize + requiredBytes + 1 > size)
        {
            return false;
        }

        payload = records.Slice(pos + headerSize, size - headerSize);
        return true;
    }

    /// <summary>Per-(system, archetype) per-tick scratch entry, accumulated as <c>SchedulerSystemArchetype</c> events arrive.</summary>
    private struct SystemArchetypeTouchAccumulator
    {
        public ushort SystemIndex;
        public ushort ArchetypeId;
        public uint EntityCount;
        public uint ChunkCount;
    }

    /// <summary>Per-system per-tick scratch row, accumulated as <c>SystemReady</c> / <c>SystemSkipped</c> / <c>SchedulerChunk</c> events arrive.</summary>
    private struct SystemTickAccumulator
    {
        public long ReadyTs;          // Stopwatch ticks (0 = unobserved)
        public long FirstChunkStartTs; // 0 = no chunk yet
        public long LastChunkEndTs;    // 0 = no chunk yet
        public long TotalCpuTicks;    // Σ chunk DurationTicks across all workers — populates SystemTickSummary.TotalCpuUs at finalize
        public uint EntitiesProcessed;
        public ushort ChunksProcessed;
        public uint WorkersTouchedMask; // bit per threadSlot, capped at 32 (good enough for "distinct workers" diagnostic)
        public byte SkipReasonCode;     // 0 = NotSkipped
    }

    /// <summary>Read-only view of finalized per-(tick, system) rows.</summary>
    public IReadOnlyList<SystemTickSummary> SystemTickSummaries => _systemTickSummaries;

    /// <summary>Read-only view of finalized per-(tick, queue) rows.</summary>
    public IReadOnlyList<QueueTickSummary> QueueTickSummaries => _queueTickSummaries;

    /// <summary>Read-only view of finalized per-(tick, system, archetype) rows.</summary>
    public IReadOnlyList<SystemArchetypeTouchSummary> SystemArchetypeTouches => _systemArchetypeTouches;

    /// <summary>Read-only view of finalized entity spawn/destroy runs, sorted by (TickNumber, FirstEntityKey).</summary>
    public IReadOnlyList<EntityLifecycleRun> EntityLifecycleRuns => _entityLifecycleRuns;

    /// <summary>Every thread slot the capture named so far, by slot: the cache's thread table.</summary>
    public IReadOnlyList<ThreadTableEntry> Threads => [.. _threads.Values];

    private readonly SortedDictionary<byte, ThreadTableEntry> _threads = new();

    /// <summary>Read-only view of finalized per-tick post-tick markers.</summary>
    public IReadOnlyList<PostTickSummary> PostTickSummaries => _postTickSummaries;

    /// <summary>
    /// Queue-id → display-name map. Seeded at construction from the source's <c>EventQueueCatalog</c> (the engine
    /// registers every queue up-front during <c>Init</c>, so the catalog is complete before any record arrives).
    /// <see cref="RegisterQueueName"/> stays available for late-arriving queues — the live attach path needs it
    /// if the engine ever ships a queue catalog mid-stream — but the replay path no longer relies on it.
    /// </summary>
    public IReadOnlyDictionary<ushort, string> QueueIdToName => _queueIdToName;

    /// <summary>
    /// Register a queue's display name. Idempotent (last write wins). Used only by paths that learn queue identities
    /// AFTER the constructor has run — e.g. a live engine that registers a new queue post-handshake. Replay traces
    /// hydrate the table via the constructor's <c>queueNames</c> parameter; calling this for those is unnecessary.
    /// </summary>
    public void RegisterQueueName(ushort queueId, string name) => _queueIdToName[queueId] = name ?? string.Empty;

    private bool _tickActive;
    private readonly MemoryStream _preTickBuffer = new(capacity: 4096);
    private uint _preTickEventCount;
    private long _preTickDroppedBytes;
    /// <summary>
    /// MIN startTs across all buffered pre-tick records. Initialized to <c>long.MaxValue</c>; updated only when a
    /// strictly-smaller startTs is seen. Pre-tick records can arrive in non-monotonic timestamp order across consumer
    /// drain passes (each pass sorts internally; cross-pass ordering isn't preserved), so tracking min ≠ tracking
    /// "first record processed".
    /// </summary>
    private long _preTickFirstTs = long.MaxValue;
    /// <summary>MAX startTs across all buffered pre-tick records. Initialized to <c>long.MinValue</c>.</summary>
    private long _preTickLastTs = long.MinValue;
    private uint _currentTickNumber;
    private long _currentTickFirstTs;
    private long _currentTickLastTs;
    private uint _currentEventCount;
    private long _currentMaxSystemDurationTicks;
    private ulong _currentActiveSystemsBitmask;
    // ── v9 (issue #289 follow-up) ──
    /// <summary>OverloadDetector level captured from the current tick's <c>TickEnd</c> payload — written into this tick's summary.</summary>
    private byte _currentOverloadLevel;
    /// <summary>Effective tick multiplier captured from the current tick's <c>TickEnd</c> payload.</summary>
    private byte _currentTickMultiplier;
    /// <summary>
    /// Metronome wait duration (µs, saturating at <see cref="ushort.MaxValue"/>) that ended just before the current tick's <c>TickStart</c>.
    /// Copied from <see cref="_pendingMetronomeWaitUs"/> at TickStart time.
    /// </summary>
    private ushort _currentMetronomeWaitUs;
    /// <summary>Intent class of the wait above (0=CatchUp, 1=Throttled, 2=Headroom).</summary>
    private byte _currentMetronomeIntentClass;
    /// <summary>
    /// Pending wait duration captured when the builder observes a <see cref="TraceEventKind.SchedulerMetronomeWait"/> span; consumed
    /// at the NEXT <c>TickStart</c> by copying into <see cref="_currentMetronomeWaitUs"/> + clearing back to zero.
    /// </summary>
    private ushort _pendingMetronomeWaitUs;
    /// <summary>Intent class of the pending wait above. Same lifecycle as <see cref="_pendingMetronomeWaitUs"/>.</summary>
    private byte _pendingMetronomeIntentClass;

    /// <summary>OverloadDetector consecutive-overrun counter from the latest kind-242 instant observed in this tick. Written into the summary at finalize.</summary>
    private ushort _currentConsecutiveOverrun;
    /// <summary>OverloadDetector consecutive-underrun counter from the latest kind-242 instant. Same lifecycle.</summary>
    private ushort _currentConsecutiveUnderrun;

    /// <summary>
    /// Stopwatch timestamp of the <see cref="TraceEventKind.RuntimeControl"/> record that reported the engine Paused, while no tick has started since
    /// (<see cref="_holdPending"/>). The held span runs from it to the next <c>TickStart</c> (tick control, #1695).
    /// </summary>
    private long _pendingHoldStartTs;

    /// <summary>Whether a held span is open: a timestamp of 0 is a legal timestamp, so it cannot be its own sentinel.</summary>
    private bool _holdPending;

    /// <summary>The held span that preceded the current tick, in µs (saturating); 0 when the tick did not follow a hold.</summary>
    private uint _currentHeldBeforeUs;

    /// <summary>The current and the previous tick's <c>TickStart</c> timestamps: a held span is placed by timestamp, not by stream order (review 3).</summary>
    private long _currentTickStartTs = long.MinValue;
    private long _previousTickStartTs = long.MinValue;
    /// <summary>
    /// Set when <c>TickEnd</c> or <c>SchedulerMetronomeWait</c> fires. Blocks any subsequent events from updating
    /// <c>_currentTickLastTs</c>. Prevents next-tick worker spans (e.g. <c>ConcurrencyEpochScopeEnter</c>) from
    /// bleeding into the current tick's duration window when they arrive in the stream before the next TickStart.
    /// Reset to <c>false</c> at each TickStart.
    /// </summary>
    private bool _tickEndSeen;

    private readonly MemoryStream _chunkBuffer = new(capacity: TraceFileCacheConstants.ByteCap);
    private uint _chunkFromTick;
    private uint _chunkEventCount;
    private uint _chunkFlags;
    private long _tickBytesInChunk;
    private uint _tickEventsInChunk;

    private readonly Dictionary<ulong, long> _openKickoffs = new();
    private long _foldedCount;

    private double _globalStartUs;
    private bool _globalStartSet;
    private double _globalMaxTickDurationUs;
    private double _globalMaxSystemDurationUs;
    private long _globalTotalEvents;

    private bool _disposed;

    /// <summary>Read-only view of finalized tick summaries. Grows over time as the builder finalizes ticks.</summary>
    public IReadOnlyList<TickSummary> TickSummaries => _tickSummaries;

    /// <summary>Read-only view of flushed chunks. Grows as the builder flushes chunks.</summary>
    public IReadOnlyList<ChunkManifestEntry> ChunkManifest => _chunkManifest;

    /// <summary>
    /// Snapshot of accumulated per-system aggregate durations as a sorted-by-system-index array. Recomputed on each access — caller should
    /// cache for hot paths. Used by the live save flow to capture aggregates before disposal.
    /// </summary>
    public SystemAggregateDuration[] GetSystemAggregatesSnapshot()
    {
        var arr = new SystemAggregateDuration[_systemAggregates.Count];
        var i = 0;
        foreach (var kv in _systemAggregates)
        {
            arr[i++] = new SystemAggregateDuration
            {
                SystemIndex = (ushort)kv.Key,
                Padding = 0,
                InvocationCount = kv.Value.InvocationCount,
                TotalDurationUs = kv.Value.TotalDurationUs,
            };
        }
        Array.Sort(arr, static (a, b) => a.SystemIndex.CompareTo(b.SystemIndex));
        return arr;
    }

    /// <summary>
    /// Read-only view of the span-name intern table. Replay traces have this pre-populated; live attaches grow it lazily as records arrive.
    /// </summary>
    public IReadOnlyDictionary<int, string> SpanNames => _spanNames;

    /// <summary>Folded-completion count (kickoff/completion async fold). Mirrors <see cref="TraceFileCacheBuilder.BuildResult.FoldedCount"/>.</summary>
    public long FoldedCount => _foldedCount;

    /// <summary>Total event count across all chunks (matches the value reported in <see cref="GlobalMetricsFixed.TotalEvents"/>).</summary>
    public long TotalEvents => _globalTotalEvents;

    /// <summary>Bytes that were dropped because the pre-tick buffer was at <see cref="PreTickBufferCap"/>. Diagnostic only.</summary>
    public long PreTickDroppedBytes => _preTickDroppedBytes;

    /// <summary>
    /// Snapshot of the global metrics computed from the current state. Recomputed on each access — caller should cache for
    /// per-frame use. Live SSE delta emission throttles to ~1 Hz.
    /// </summary>
    public GlobalMetricsFixed CurrentGlobalMetrics => BuildGlobalMetricsSnapshot();

    /// <summary>
    /// Build a <see cref="GlobalMetricsFixed"/> from the current state — shared by the live <see cref="CurrentGlobalMetrics"/>
    /// property (1 Hz SSE delta) and the trailer-write path in <see cref="Dispose"/>. Recomputes p95 on every call.
    /// </summary>
    private GlobalMetricsFixed BuildGlobalMetricsSnapshot()
    {
        double p95 = 0;
        var tickCount = _tickSummaries.Count;
        if (tickCount > 0)
        {
            if (_p95Scratch.Length < tickCount)
            {
                _p95Scratch = new double[tickCount];
            }
            var durations = _p95Scratch;
            for (var i = 0; i < tickCount; i++)
            {
                durations[i] = _tickSummaries[i].DurationUs;
            }
            Array.Sort(durations, 0, tickCount);
            var p95Idx = (int)(tickCount * 0.95);
            p95 = durations[Math.Min(p95Idx, tickCount - 1)];
        }
        return new GlobalMetricsFixed
        {
            GlobalStartUs = _globalStartUs,
            GlobalEndUs = _tickSummaries.Count > 0 ? _currentTickLastTs / _ticksPerUs : _globalStartUs,
            MaxTickDurationUs = _globalMaxTickDurationUs,
            MaxSystemDurationUs = _globalMaxSystemDurationUs,
            P95TickDurationUs = p95,
            TotalEvents = _globalTotalEvents,
            TotalTicks = (uint)_tickSummaries.Count,
            SystemAggregateCount = (uint)_systemAggregates.Count,
        };
    }

    /// <summary>Raised every time a tick is finalized (added to <see cref="TickSummaries"/>). Live mode subscribes; replay ignores.</summary>
    public event Action<TickSummary> TickFinalized;

    /// <summary>Raised every time a chunk is flushed (added to <see cref="ChunkManifest"/>). Live mode subscribes; replay ignores.</summary>
    public event Action<ChunkManifestEntry> ChunkFlushed;

    /// <summary>
    /// Construct a builder. Caller is responsible for parsing the source's header / system tables / archetypes / component types
    /// up front (replay: via <see cref="TraceFileReader"/>; live: via the engine's Init frame which carries the same data).
    /// </summary>
    /// <param name="sink">Where flushed chunks land. <see cref="FileCacheSink"/> for replay, <c>AppendOnlyChunkSink</c> for live.</param>
    /// <param name="ownsSink">If <c>true</c>, the builder disposes the sink in its own <see cref="Dispose"/>.</param>
    /// <param name="header">Source profiler header (used for <c>TimestampFrequency</c> and version stamping).</param>
    /// <param name="sourceFingerprint">32-byte source fingerprint to embed in the cache header. Live: arbitrary 32-byte session ID.</param>
    /// <param name="spanNames">Span-name intern table from the source. Pre-populated for replay traces; empty / lazily-grown for live (live appends spans through the same buffer).</param>
    /// <param name="queueNames">
    /// Queue-id → display-name map from the source's <c>EventQueueCatalog</c>. Pre-populated for replay traces (the
    /// engine writes every queue at <c>Init</c> time, so the catalog is complete before any block). Empty for live
    /// attach until the engine ships the equivalent catalog over the wire — at which point
    /// <see cref="RegisterQueueName"/> fills in the gaps. Required (not optional) so a forgotten call site fails the
    /// compile instead of silently shipping an empty <c>QueueNameTable</c> cache section (which caused #?? where the
    /// Workbench's aggregate endpoint couldn't resolve queue names declared in topology).
    /// </param>
    public IncrementalCacheBuilder(
        ICacheChunkSink sink,
        bool ownsSink,
        in ProfilerHeader header,
        ReadOnlySpan<byte> sourceFingerprint,
        IReadOnlyDictionary<int, string> spanNames,
        IReadOnlyDictionary<ushort, string> queueNames)
    {
        ArgumentNullException.ThrowIfNull(sink);
        if (sourceFingerprint.Length < 32)
        {
            throw new ArgumentException("Fingerprint must be at least 32 bytes.", nameof(sourceFingerprint));
        }
        _sink = sink;
        _ownsSink = ownsSink;
        _header = header;
        _ticksPerUs = header.TimestampFrequency / 1_000_000.0;
        _fingerprint = sourceFingerprint[..32].ToArray();
        _spanNames = spanNames ?? new Dictionary<int, string>();
        if (queueNames != null)
        {
            foreach (var kv in queueNames) _queueIdToName[kv.Key] = kv.Value ?? string.Empty;
        }
    }

    /// <summary>
    /// Feed one or more raw records (back-to-back, each prefixed with a u16 size) through the builder. Records must be complete
    /// — partial records across calls are NOT supported. The format matches the engine's block-frame payload exactly.
    /// </summary>
    public void FeedRawRecords(ReadOnlySpan<byte> records)
    {
        ThrowIfDisposed();
        Span<byte> foldDurationBuf = stackalloc byte[8];
        var pos = 0;
        while (pos + CommonHeaderSize <= records.Length)
        {
            var size = BinaryPrimitives.ReadUInt16LittleEndian(records[pos..]);
            if (size < CommonHeaderSize || pos + size > records.Length)
            {
                break;
            }

            var kind = (TraceEventKind)records[pos + 2];
            var startTs = BinaryPrimitives.ReadInt64LittleEndian(records[(pos + 4)..]);

            if (kind == TraceEventKind.ThreadInfo && size >= ThreadInfoEventCodec.PrefixSize)
            {
                // A slot is named once, wherever its first record falls: gathered here for the cache's thread table, so a reader names every lane
                // without having loaded the chunk that happens to hold the name. A later claim of the same slot renames it.
                var nameLength = Math.Min((int)BinaryPrimitives.ReadUInt16LittleEndian(records[(pos + CommonHeaderSize + 4)..]),
                    size - ThreadInfoEventCodec.PrefixSize);
                var name = System.Text.Encoding.UTF8.GetString(records.Slice(pos + ThreadInfoEventCodec.PrefixSize, nameLength));
                var threadKind = size > ThreadInfoEventCodec.PrefixSize + nameLength
                    ? (ThreadKind)records[pos + ThreadInfoEventCodec.PrefixSize + nameLength]
                    : ThreadKind.Other;
                _threads[records[pos + 3]] = new ThreadTableEntry(records[pos + 3], threadKind, name);
            }

            // Tick control (#1695): a RuntimeControl record reporting Paused opens a held span, closed by the first TickStart AFTER it in time. Observed
            // for every record, in or out of a tick: StartPaused reports its hold before the first TickStart. Placed by timestamp, never by stream order
            // (review 3): the record is emitted on the delivering thread, so it can reach the stream after the TickStart that ended its hold — then it
            // belongs to the current tick, if it started after the previous one — or before a TickStart that began before the hold did.
            // Payload: action u8, newState u8 (2 = Paused), source u8, ...
            if (kind == TraceEventKind.RuntimeControl && size >= CommonHeaderSize + 2 && records[pos + CommonHeaderSize + 1] == (byte)LiveRunState.Paused)
            {
                if (_tickActive && startTs < _currentTickStartTs)
                {
                    // Late: the hold ended at the current tick's start. Older than the previous tick's start, it belongs to a finalized row: dropped.
                    if (startTs >= _previousTickStartTs)
                    {
                        _currentHeldBeforeUs = Math.Max(_currentHeldBeforeUs, SaturatingUs(_currentTickStartTs - startTs));
                    }
                }
                else if (!_holdPending || startTs < _pendingHoldStartTs)
                {
                    // The earliest Paused record of a hold opens its span (a step out of a hold and its HoldReached report Paused again).
                    _pendingHoldStartTs = startTs;
                    _holdPending = true;
                }
            }

            if (kind == TraceEventKind.TickStart)
            {
                if (_tickActive)
                {
                    FinalizeCurrentTick();
                }

                var nextTickNumber = _currentTickNumber + 1;
                if (_chunkFromTick == 0)
                {
                    if (_preTickBuffer.Length > 0)
                    {
                        // Pre-tick records (events emitted before the first TickStart — typical AntHill case where
                        // _bridge.Initialize spawns 200K entities before the runtime's DAG scheduler emits its first
                        // TickStart) get flushed as a SYNTHETIC TICK 0 chunk: own [FromTick=0, ToTick=1) range, own
                        // TickSummary with the pre-tick event window, IsContinuation=true so the client decoder seeds
                        // currentTick=0 (no TickStart record at chunk head). This makes the events selectable from
                        // TickOverview — without this they'd get prepended into chunk 1 with timestamps outside any
                        // selectable tick's range and never render.
                        _chunkBuffer.Write(_preTickBuffer.GetBuffer(), 0, (int)_preTickBuffer.Length);
                        _chunkEventCount += _preTickEventCount;
                        _globalTotalEvents += _preTickEventCount;

                        // Synthesize tick-0 summary BEFORE flushing so it lands in TickSummaries in tick-number order.
                        SynthesizeTickZeroSummary();

                        // #620: the lifecycle runs folded from those pre-tick records belong to the same synthetic tick 0. FinalizeCurrentTick never
                        // ran for it (no tick was active), so this is the only place they can be stamped correctly.
                        FlushLifecycleRuns(tickNumber: 0);

                        _chunkFromTick = 0;
                        _chunkFlags = TraceFileCacheConstants.FlagIsContinuation;
                        FlushChunkInternal(toTick: 1);
                        _chunkFlags = 0;

                        _preTickBuffer.SetLength(0);
                        _preTickBuffer.Position = 0;
                        _preTickEventCount = 0;
                    }
                    _chunkFromTick = nextTickNumber;
                }
                else
                {
                    var ticksInChunk = nextTickNumber - _chunkFromTick;
                    if (ticksInChunk >= TraceFileCacheConstants.TickCap
                        || _chunkBuffer.Length >= TraceFileCacheConstants.ByteCap
                        || _chunkEventCount >= TraceFileCacheConstants.EventCap)
                    {
                        FlushChunkInternal(nextTickNumber);
                        _chunkFromTick = nextTickNumber;
                        _chunkFlags = 0;
                    }
                }
                _tickBytesInChunk = 0;
                _tickEventsInChunk = 0;

                _currentTickNumber = nextTickNumber;
                _currentTickFirstTs = startTs;
                _currentTickLastTs = startTs;
                _currentEventCount = 0;
                _currentMaxSystemDurationTicks = 0;
                _currentActiveSystemsBitmask = 0;
                _tickActive = true;

                // v9 (#289): consume pending metronome-wait values captured between the previous tick's TickEnd and this TickStart.
                // The wait that ENDED just before this tick's TickStart conceptually belongs to *this* tick (it's the gap THIS
                // tick was waiting through). overloadLevel + multiplier are populated separately by the TickEnd handler when this
                // tick eventually ends — they describe *this* tick's overload state, not the previous one.
                _currentMetronomeWaitUs = _pendingMetronomeWaitUs;
                _currentMetronomeIntentClass = _pendingMetronomeIntentClass;
                _pendingMetronomeWaitUs = 0;
                _pendingMetronomeIntentClass = 0;
                _currentOverloadLevel = 0;
                _currentTickMultiplier = 0;
                _currentConsecutiveOverrun = 0;
                _currentConsecutiveUnderrun = 0;
                _tickEndSeen = false;

                // Tick control (#1695): the span the engine was held before this tick belongs to this tick, like the metronome wait that preceded it —
                // only a span that opened before this tick started; one that opened after (a record that overtook this TickStart) waits for the next.
                _previousTickStartTs = _currentTickStartTs;
                _currentTickStartTs = startTs;
                _currentHeldBeforeUs = 0;
                if (_holdPending && _pendingHoldStartTs <= startTs)
                {
                    _currentHeldBeforeUs = SaturatingUs(startTs - _pendingHoldStartTs);
                    _holdPending = false;
                }

                if (!_globalStartSet)
                {
                    _globalStartUs = startTs / _ticksPerUs;
                    _globalStartSet = true;
                }
            }

            if (_tickActive)
            {
                // Root cause of DurationUs inflation: next-tick worker spans (e.g. ConcurrencyEpochScopeEnter) can
                // arrive in the stream BEFORE the next TickStart marker, while _tickActive is still true for the current
                // tick. Freezing _currentTickLastTs at TickEnd/SchedulerMetronomeWait prevents their timestamps
                // (≈ next tick's start) from inflating DurationUs of the current tick.
                if (kind == TraceEventKind.TickEnd)
                {
                    // TickEnd always updates (it's the canonical end marker), then seals.
                    _currentTickLastTs = startTs;
                    _tickEndSeen = true;
                }
                else if (kind == TraceEventKind.SchedulerMetronomeWait)
                {
                    // SchedulerMetronomeWait fires right after TickEnd+GaugeSnapshot. Its startTs = waitStart ≈ T+4ms.
                    // Allow it to update (it nudges DurationUs to include post-TickEnd setup time), then seal so
                    // nothing after the wait-start is counted.
                    if (startTs > _currentTickLastTs)
                    {
                        _currentTickLastTs = startTs;
                    }

                    _tickEndSeen = true;
                }
                else if (!_tickEndSeen && startTs > _currentTickLastTs)
                {
                    _currentTickLastTs = startTs;
                }

                // v9 (#289): capture per-tick overload state from TickEnd payload (overloadLevel u8 at offset 0, tickMultiplier u8 at offset 1).
                if (kind == TraceEventKind.TickEnd && size >= CommonHeaderSize + 2)
                {
                    _currentOverloadLevel = records[pos + CommonHeaderSize];
                    _currentTickMultiplier = records[pos + CommonHeaderSize + 1];
                }

                // v9 (#289): observe the metronome wait span — capture wait duration (saturating u16) + intent class for the *next*
                // TickStart to consume into _currentMetronomeWait*. SchedulerMetronomeWait (kind 241) has no trace context flag set
                // by the producer, so the payload starts at SpanHeaderExtSize (no TraceContextSize offset). Layout: scheduledTs i64,
                // multiplier u8, intentClass u8, phaseFlags u8.
                if (kind == TraceEventKind.SchedulerMetronomeWait && size >= CommonHeaderSize + SpanHeaderExtSize + 11)
                {
                    var durationTicks = BinaryPrimitives.ReadInt64LittleEndian(records[(pos + 12)..]);
                    var spanFlags = records[pos + 36];
                    var hasTraceContext = (spanFlags & 0x01) != 0;
                    var payloadOffset = pos + CommonHeaderSize + SpanHeaderExtSize + (hasTraceContext ? TraceContextSize : 0);
                    if (payloadOffset + 11 <= pos + size)
                    {
                        var waitUs = durationTicks / _ticksPerUs;
                        // Saturate at u16.MaxValue ≈ 65 ms — far above any realistic metronome wait (worst case ≈ 100 ms at multiplier=6 + 60Hz).
                        _pendingMetronomeWaitUs = waitUs <= 0 ? (ushort)0 : (waitUs >= ushort.MaxValue ? ushort.MaxValue : (ushort)waitUs);
                        // intentClass at scheduledTs(8) + multiplier(1) → offset +9.
                        _pendingMetronomeIntentClass = records[payloadOffset + 9];
                    }
                }

                // v11 (#289 follow-up): capture OverloadDetector consecutive counters from kind 242. Instant payload layout (after
                // CommonHeaderSize): tick i64, overrunRatio f32, consecutiveOverrun u16, consecutiveUnderrun u16,
                // consecutiveQueueGrowth u16, queueDepth i32, level u8, multiplier u8 (24 B). We need the two consecutive counters
                // at offsets +12 and +14 to surface in the OverloadStrip tooltip.
                if (kind == TraceEventKind.SchedulerOverloadDetector && size >= CommonHeaderSize + 24)
                {
                    var p = pos + CommonHeaderSize;
                    _currentConsecutiveOverrun = BinaryPrimitives.ReadUInt16LittleEndian(records[(p + 12)..]);
                    _currentConsecutiveUnderrun = BinaryPrimitives.ReadUInt16LittleEndian(records[(p + 14)..]);
                }

                // ── v12 fold (#311) ─────────────────────────────────────────────────
                FoldV12Event(kind, records, pos, size, startTs);

                if (IsCompletionKind(kind) && size >= CommonHeaderSize + SpanHeaderExtSize)
                {
                    var completionSpanId = BinaryPrimitives.ReadUInt64LittleEndian(records[(pos + 20)..]);
                    if (_openKickoffs.Remove(completionSpanId, out var kickoffOffset))
                    {
                        var completionDurationTicks = BinaryPrimitives.ReadInt64LittleEndian(records[(pos + 12)..]);
                        var savedLength = _chunkBuffer.Length;
                        _chunkBuffer.Position = kickoffOffset + CommonHeaderSize;
                        BinaryPrimitives.WriteInt64LittleEndian(foldDurationBuf, completionDurationTicks);
                        _chunkBuffer.Write(foldDurationBuf);
                        _chunkBuffer.Position = savedLength;

                        _foldedCount++;
                        pos += size;
                        continue;
                    }
                }

                if (_tickBytesInChunk + size > TraceFileCacheConstants.IntraTickByteCap
                    || _tickEventsInChunk >= TraceFileCacheConstants.IntraTickEventCap)
                {
                    FlushChunkInternal(_currentTickNumber + 1);
                    _chunkFromTick = _currentTickNumber;
                    _chunkFlags = TraceFileCacheConstants.FlagIsContinuation;
                    _tickBytesInChunk = 0;
                    _tickEventsInChunk = 0;
                }

                _currentEventCount++;
                _globalTotalEvents++;
                if (IsKickoffKind(kind) && size >= CommonHeaderSize + SpanHeaderExtSize)
                {
                    var kickoffSpanId = BinaryPrimitives.ReadUInt64LittleEndian(records[(pos + 20)..]);
                    _openKickoffs[kickoffSpanId] = _chunkBuffer.Length;
                }
                _chunkBuffer.Write(records.Slice(pos, size));
                _chunkEventCount++;
                _tickBytesInChunk += size;
                _tickEventsInChunk++;
            }
            else
            {
                // Pre-tick: any record that arrives before the first TickStart gets buffered and emitted as a
                // synthetic tick 0 when the first tick begins. This catches the AntHill case where the engine's
                // setup phase emits events (ThreadInfo, MemoryAllocEvent, EcsSpawn for 200K entities, etc.) BEFORE
                // the runtime's DAG scheduler emits its first TickStart. The original whitelist (only
                // Memory/GC/ThreadInfo) silently dropped EcsSpawn and other "real" event kinds emitted pre-tick —
                // fixing #289 also fixes that latent bug for replay traces of the same pattern. The 16 MB cap
                // protects against runaway buffering.
                // #620: fold the entity-lifecycle kinds even before the first TickStart. A world populated at startup does ALL its spawning here — the
                // comment above is explicit that this is the AntHill 200K-entity case — so an entity lens that only folded post-TickStart records would
                // report an empty cohort set for exactly the captures it exists to explain. Deliberately narrow: the other v12 accumulators are keyed to a
                // tick that has not begun, and folding them here would attribute setup-phase work to tick 1.
                FoldLifecycleEvent(kind, records, pos, size);

                // ThreadInfo is exempt from the cap: a few bytes a thread, and without it a lane loses its name — a start-up that writes more than
                // the cap before the first tick (the SWG demo spawns its world there: 20 MB) dropped 21 of its 26.
                if (_preTickBuffer.Length + size <= PreTickBufferCap || kind == TraceEventKind.ThreadInfo)
                {
                    _preTickBuffer.Write(records.Slice(pos, size));
                    if (startTs < _preTickFirstTs)
                    {
                        _preTickFirstTs = startTs;
                    }

                    if (startTs > _preTickLastTs)
                    {
                        _preTickLastTs = startTs;
                    }

                    _preTickEventCount++;
                }
                else
                {
                    _preTickDroppedBytes += size;
                }
            }

            if (kind == TraceEventKind.SchedulerChunk && size >= CommonHeaderSize + SpanHeaderExtSize + 2)
            {
                var durationTicks = BinaryPrimitives.ReadInt64LittleEndian(records[(pos + 12)..]);
                var spanFlags = records[pos + 36];
                var hasTraceContext = (spanFlags & 0x01) != 0;
                var payloadOffset = pos + CommonHeaderSize + SpanHeaderExtSize + (hasTraceContext ? TraceContextSize : 0);
                if (payloadOffset + 2 <= pos + size)
                {
                    var systemIdx = BinaryPrimitives.ReadUInt16LittleEndian(records[payloadOffset..]);

                    if (durationTicks > _currentMaxSystemDurationTicks)
                    {
                        _currentMaxSystemDurationTicks = durationTicks;
                    }
                    if (systemIdx < 64)
                    {
                        _currentActiveSystemsBitmask |= 1UL << systemIdx;
                    }

                    var durationUs = durationTicks / _ticksPerUs;
                    if (!_systemAggregates.TryGetValue(systemIdx, out var agg))
                    {
                        agg = (0u, 0.0);
                    }
                    _systemAggregates[systemIdx] = (agg.InvocationCount + 1, agg.TotalDurationUs + durationUs);
                }
            }

            pos += size;
        }
    }

    /// <summary>
    /// Force-flush the current in-progress chunk. Live mode calls this on a 200 ms timer so partial chunks become visible to
    /// clients without waiting for the chunk-cap trigger. Mid-tick: opens a new continuation chunk on the next emit.
    /// </summary>
    public bool FlushCurrentChunk()
    {
        ThrowIfDisposed();
        if (_chunkBuffer.Length == 0 || _chunkEventCount == 0)
        {
            return false;
        }
        if (_tickActive)
        {
            FlushChunkInternal(_currentTickNumber + 1);
            _chunkFromTick = _currentTickNumber;
            _chunkFlags = TraceFileCacheConstants.FlagIsContinuation;
            _tickBytesInChunk = 0;
            _tickEventsInChunk = 0;
        }
        else
        {
            FlushChunkInternal(_currentTickNumber + 1);
            _chunkFromTick = 0;
            _chunkFlags = 0;
        }
        return true;
    }

    /// <summary>
    /// Finalize the open tick (uses event timestamps to derive durationUs if no <c>TickEnd</c> arrived). Idempotent — safe to
    /// call multiple times. Live mode calls this from a 250 ms fallback timer so the latest bar settles even when the next
    /// <c>TickStart</c> hasn't arrived yet.
    /// </summary>
    public void FlushTrailingTick()
    {
        ThrowIfDisposed();
        if (!_tickActive)
        {
            return;
        }
        FinalizeCurrentTick();
        _tickActive = false;
    }

    /// <summary>
    /// Disposes the builder. Flushes the trailing tick and any in-progress chunk, then writes the trailer if the sink supports it.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        try
        {
            FinalizePendingState();

            if (_sink.SupportsTrailer)
            {
                // Source-derived close path: no embedded SourceMetadata, no IsSelfContained flag, fingerprint from constructor.
                // (The live save-as-replay flow does NOT go through this; it builds + writes its own trailer against a fresh sink with a
                //  RELOCATED manifest — see AttachSessionRuntime.SaveSessionCore.)
                var metrics = BuildGlobalMetricsSnapshot();
                var aggArr = GetSystemAggregatesSnapshot();
                var cacheHeader = new CacheHeader
                {
                    Flags = 0,
                    SourceVersion = _header.Version,
                    ChunkerVersion = TraceFileCacheConstants.CurrentChunkerVersion,
                    CreatedUtcTicks = DateTime.UtcNow.Ticks,
                };
                CacheHeader.SetIdentifier(ref cacheHeader, _fingerprint);
                _sink.WriteTrailer(_tickSummaries, metrics, aggArr, _chunkManifest, _spanNames, default, cacheHeader,
                    _systemTickSummaries, _queueTickSummaries, _postTickSummaries, _queueIdToName, _systemArchetypeTouches, _entityLifecycleRuns,
                    Threads);
            }
        }
        finally
        {
            // Always release the sink even if trailer-write throws — otherwise the OS file handle leaks and the file stays
            // locked, masking the real exception with a downstream "file in use" error in the test harness or save flow.
            if (_ownsSink)
            {
                _sink.Dispose();
            }
        }
    }

    /// <summary>
    /// Flush trailing tick / in-progress chunk so subsequent trailer writes see a consistent snapshot. Idempotent — safe to call before
    /// the live save-as-replay flow takes a snapshot of <see cref="ChunkManifest"/> + <see cref="TickSummaries"/>.
    /// </summary>
    public void FinalizePendingState()
    {
        if (_tickActive)
        {
            FinalizeCurrentTick();
            _tickActive = false;
        }
        if (_chunkBuffer.Length > 0)
        {
            FlushChunkInternal(_currentTickNumber + 1);
        }
    }

    /// <summary>
    /// Static convenience: build a sidecar cache from a trace file in one call. Behavior matches
    /// <see cref="TraceFileCacheBuilder.Build"/>; this overload is the implementation used by the static façade.
    /// </summary>
    public static TraceFileCacheBuilder.BuildResult Build(string sourcePath, string cachePath, IProgress<TraceFileCacheBuilder.BuildProgress> progress = null)
    {
        ArgumentNullException.ThrowIfNull(sourcePath);
        ArgumentNullException.ThrowIfNull(cachePath);
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("Source trace file not found.", sourcePath);
        }

        var fingerprint = new byte[32];
        TraceFileCacheReader.ComputeSourceFingerprint(sourcePath, fingerprint);

        var started = DateTime.UtcNow;
        var lastProgressAt = started;

        using var sourceStream = File.OpenRead(sourcePath);
        var totalBytes = sourceStream.Length;
        using var reader = new TraceFileReader(sourceStream);
        progress?.Report(new TraceFileCacheBuilder.BuildProgress(0, totalBytes, 0, 0));

        var fileHeader = reader.ReadHeader();
        reader.ReadSystemDefinitions();
        reader.ReadArchetypes();
        reader.ReadComponentTypes();
        reader.ReadTracks(); // v11+ Track→DAG hierarchy — replaces the v6 PhasesTable slot.
        reader.ReadDags();
        // v7+ static-structure tables — walk past them so the next ReadNextBlock lands on the first compressed
        // record block. Reader exposes the data via its public state lists; the cache propagates them through new
        // CacheSectionId entries (see Phase B reader extensions).
        reader.ReadComponentDefinitions();
        reader.ReadArchetypeDefinitions();
        reader.ReadIndexCatalog();
        reader.ReadRuntimeConfig();
        reader.ReadEventQueueCatalog();
        reader.ReadResourceGraphSnapshot();

        var profilerHeader = new ProfilerHeader
        {
            Version = fileHeader.Version,
            TimestampFrequency = fileHeader.TimestampFrequency,
        };

        // Project the EventQueueCatalog (queueIndex → display name) into the dict shape the builder ctor expects.
        // Required so the cache's QueueNameTable section is populated — otherwise the Workbench's aggregate endpoint
        // rejects queue-name lookups even when topology declares the queues (root cause of the AntHill demo's
        // "No queue named 'AntDied' in topology" errors).
        var queueNames = new Dictionary<ushort, string>(reader.EventQueues.Count);
        foreach (var q in reader.EventQueues) queueNames[q.QueueIndex] = q.Name;

        var sink = FileCacheSink.Create(cachePath);
        // ownsSink: true so that disposing the builder closes the underlying TraceFileCacheWriter.
        var builder = new IncrementalCacheBuilder(sink, ownsSink: true, profilerHeader, fingerprint, reader.SpanNames, queueNames);
        try
        {
            while (reader.ReadNextBlock(out var recordBytes, out _))
            {
                builder.FeedRawRecords(recordBytes.Span);

                if (progress != null)
                {
                    var now = DateTime.UtcNow;
                    if ((now - lastProgressAt).TotalMilliseconds >= ProgressIntervalMs)
                    {
                        progress.Report(new TraceFileCacheBuilder.BuildProgress(sourceStream.Position, totalBytes, builder.TickSummaries.Count, builder.TotalEvents));
                        lastProgressAt = now;
                    }
                }
            }

            // Builder.Dispose() finalizes the trailing tick + flushes the last chunk + writes the trailer.

            // Capture stats before disposal — Dispose closes the sink and we want them for BuildResult.
            // We pre-materialize them here, then dispose.
            builder.Dispose();
            var summaryCount = builder._tickSummaries.Count;
            var eventCount = builder._globalTotalEvents;
            var foldedCount = builder._foldedCount;
            var systemCount = builder._systemAggregates.Count;

            progress?.Report(new TraceFileCacheBuilder.BuildProgress(totalBytes, totalBytes, summaryCount, eventCount));

            return new TraceFileCacheBuilder.BuildResult(summaryCount, eventCount, foldedCount, systemCount, DateTime.UtcNow - started, cachePath);
        }
        catch
        {
            builder.Dispose();
            throw;
        }
    }

    private const int ProgressIntervalMs = 200;

    /// <summary>
    /// Emit a synthetic <c>tick 0</c> <see cref="TickSummary"/> covering the pre-tick event window — the time between
    /// the earliest pre-tick record and the latest. Called once on first <c>TickStart</c> when pre-tick records are
    /// present. Pairs with the same call's chunk-0 flush so the client can click tick 0 in <c>TickOverview</c> and
    /// have its viewRange land on the right time slice.
    /// </summary>
    private void SynthesizeTickZeroSummary()
    {
        if (_preTickEventCount == 0 || _preTickFirstTs == long.MaxValue)
        {
            return;
        }
        var startUs = _preTickFirstTs / _ticksPerUs;
        var lastUs = _preTickLastTs / _ticksPerUs;
        var durationUs = lastUs > startUs ? lastUs - startUs : 0;
        var summary = new TickSummary
        {
            TickNumber = 0,
            DurationUs = (float)durationUs,
            EventCount = _preTickEventCount,
            MaxSystemDurationUs = 0,
            ActiveSystemsBitmask = 0,
            StartUs = startUs,
        };
        _tickSummaries.Add(summary);
        if (!_globalStartSet)
        {
            _globalStartUs = startUs;
            _globalStartSet = true;
        }
        if (durationUs > _globalMaxTickDurationUs)
        {
            _globalMaxTickDurationUs = durationUs;
        }
        TickFinalized?.Invoke(summary);
    }

    /// <summary>A Stopwatch-tick span in µs, saturating to the <c>uint</c> range; 0 for a negative span.</summary>
    private uint SaturatingUs(long ticks)
    {
        var us = ticks / _ticksPerUs;
        return us <= 0 ? 0u : us >= uint.MaxValue ? uint.MaxValue : (uint)us;
    }

    private void FinalizeCurrentTick()
    {
        if (_currentTickFirstTs <= 0)
        {
            return;
        }
        if (_tickSummaries.Count > 0)
        {
            var prevFirstTs = (long)(_tickSummaries[^1].StartUs * _ticksPerUs);
            if (_currentTickFirstTs < prevFirstTs)
            {
                return;
            }
        }

        var durationUs = (_currentTickLastTs - _currentTickFirstTs) / _ticksPerUs;
        if (durationUs < 0)
        {
            durationUs = 0;
        }

        var maxSysUs = _currentMaxSystemDurationTicks / _ticksPerUs;
        var startUs = _currentTickFirstTs / _ticksPerUs;

        var summary = new TickSummary
        {
            TickNumber = _currentTickNumber,
            DurationUs = (float)durationUs,
            EventCount = _currentEventCount,
            MaxSystemDurationUs = (float)maxSysUs,
            ActiveSystemsBitmask = _currentActiveSystemsBitmask,
            StartUs = startUs,
            // v9 fields (#289 follow-up). Wait values describe the metronome gap immediately PRECEDING this tick;
            // overload/multiplier come from this tick's TickEnd payload. Either set may be zero on a v8 trace replay.
            OverloadLevel = _currentOverloadLevel,
            TickMultiplier = _currentTickMultiplier,
            MetronomeWaitUs = _currentMetronomeWaitUs,
            MetronomeIntentClass = _currentMetronomeIntentClass,
            // v11 fields — OverloadDetector consecutive streak counters from the kind-242 instant.
            ConsecutiveOverrun = _currentConsecutiveOverrun,
            ConsecutiveUnderrun = _currentConsecutiveUnderrun,
            HeldBeforeUs = _currentHeldBeforeUs,
        };
        _tickSummaries.Add(summary);

        if (durationUs > _globalMaxTickDurationUs)
        {
            _globalMaxTickDurationUs = durationUs;
        }
        if (maxSysUs > _globalMaxSystemDurationUs)
        {
            _globalMaxSystemDurationUs = maxSysUs;
        }

        // v12 (#311): flush per-tick scratch state into the dense rollup lists.
        FlushV12CurrentTick();

        TickFinalized?.Invoke(summary);
    }

    /// <summary>
    /// Flush per-tick v12 scratch state — system rows, queue rows, post-tick row — into the cumulative section lists.
    /// Called from <see cref="FinalizeCurrentTick"/> immediately after the v11 <see cref="TickSummary"/> entry is appended, so the per-tick rows appear in
    /// tick-monotonic order. Called even when none of the v12-specific events arrived in this tick (e.g. legacy v11 traces replayed against a v12 reader): the
    /// system/queue/post-tick rows are simply empty for that tick and consumers see zero per-tick records.
    /// </summary>
    private void FlushV12CurrentTick()
    {
        var ticksPerUs = _ticksPerUs;
        var tickStartTs = _currentTickFirstTs;
        var tickNumber = _currentTickNumber;

        // Per-system rows. Order by SystemIndex for deterministic output (binary-search friendly).
        if (_currentTickSystems.Count > 0)
        {
            // Reusable scratch (grown as needed) — populated, sorted over its prefix, appended.
            var sysCount = _currentTickSystems.Count;
            if (_sysIdxScratch.Length < sysCount)
            {
                _sysIdxScratch = new ushort[sysCount];
            }
            var sysIdxBuf = _sysIdxScratch;
            var sk = 0;
            foreach (var key in _currentTickSystems.Keys)
            {
                sysIdxBuf[sk++] = key;
            }

            Array.Sort(sysIdxBuf, 0, sysCount);
            for (var i = 0; i < sysCount; i++)
            {
                var sysIdx = sysIdxBuf[i];
                var acc = _currentTickSystems[sysIdx];

                var skipped = acc.SkipReasonCode != 0;
                var startUs = (acc.FirstChunkStartTs > 0) ? (acc.FirstChunkStartTs - tickStartTs) / ticksPerUs : 0;
                var endUs = (acc.LastChunkEndTs > 0) ? (acc.LastChunkEndTs - tickStartTs) / ticksPerUs : 0;
                var readyUs = (acc.ReadyTs > 0) ? (acc.ReadyTs - tickStartTs) / ticksPerUs : 0;
                var durationUs = endUs > startUs ? endUs - startUs : 0;
                if (skipped)
                {
                    startUs = 0; endUs = 0; durationUs = 0;
                }
                // Total cpu µs — converted from accumulated ticks. Skipped systems carry zero (no chunks ran).
                var totalCpuUs = (skipped || acc.TotalCpuTicks <= 0) ? 0u : (uint)Math.Min(uint.MaxValue, acc.TotalCpuTicks / ticksPerUs);
                _systemTickSummaries.Add(new SystemTickSummary
                {
                    TickNumber = tickNumber,
                    SystemIndex = sysIdx,
                    SkipReasonCode = acc.SkipReasonCode,
                    Flags = 0,
                    StartUs = startUs,
                    EndUs = endUs,
                    ReadyUs = readyUs,
                    DurationUs = (float)durationUs,
                    EntitiesProcessed = acc.EntitiesProcessed,
                    WorkersTouched = (byte)System.Numerics.BitOperations.PopCount(acc.WorkersTouchedMask),
                    ChunksProcessed = acc.ChunksProcessed,
                    _reserved = 0,
                    TotalCpuUs = totalCpuUs,
                });
            }
            _currentTickSystems.Clear();
        }

        // Per-queue rows. Order by QueueId.
        if (_currentTickQueues.Count > 0)
        {
            var qCount = _currentTickQueues.Count;
            if (_qIdxScratch.Length < qCount)
            {
                _qIdxScratch = new ushort[qCount];
            }
            var qIdxBuf = _qIdxScratch;
            var qk = 0;
            foreach (var key in _currentTickQueues.Keys)
            {
                qIdxBuf[qk++] = key;
            }

            Array.Sort(qIdxBuf, 0, qCount);
            for (var i = 0; i < qCount; i++)
            {
                var qid = qIdxBuf[i];
                var data = _currentTickQueues[qid];
                _queueTickSummaries.Add(new QueueTickSummary
                {
                    TickNumber = tickNumber,
                    QueueId = qid,
                    _reserved = 0,
                    PeakDepth = data.PeakDepth,
                    EndOfTickDepth = data.EndOfTickDepth,
                    OverflowCount = data.OverflowCount,
                    Produced = data.Produced,
                    Consumed = data.Consumed,
                });
            }
            _currentTickQueues.Clear();
        }

        // Per-(system, archetype) rows. Sparse — most ticks emit a handful of rows. Sort by (sysIdx, archetypeId) so the
        // section is sorted by (TickNumber, SystemIndex, ArchetypeId) once concatenated across ticks (FoldV12 calls per-tick).
        if (_currentTickSystemArchetypeTouches.Count > 0)
        {
            var satCount = _currentTickSystemArchetypeTouches.Count;
            if (_satKeyScratch.Length < satCount)
            {
                _satKeyScratch = new uint[satCount];
            }
            var keys = _satKeyScratch;
            var k = 0;
            foreach (var key in _currentTickSystemArchetypeTouches.Keys)
            {
                keys[k++] = key;
            }
            Array.Sort(keys, 0, satCount);
            for (var i = 0; i < satCount; i++)
            {
                var acc = _currentTickSystemArchetypeTouches[keys[i]];
                _systemArchetypeTouches.Add(new SystemArchetypeTouchSummary
                {
                    TickNumber = tickNumber,
                    SystemIndex = acc.SystemIndex,
                    ArchetypeId = acc.ArchetypeId,
                    EntityCount = acc.EntityCount,
                    ChunkCount = acc.ChunkCount,
                });
            }
            _currentTickSystemArchetypeTouches.Clear();
        }

        FlushLifecycleRuns(tickNumber);

        // Post-tick row. Always emit one row per tick — zero µs for phases that didn't fire — so consumers can index by tick.
        if (_currentTickPostMarkersHasData)
        {
            _currentTickPostMarkers.TickNumber = tickNumber;
            _currentTickPostMarkers._reserved = 0;
            _postTickSummaries.Add(_currentTickPostMarkers);
        }
        _currentTickPostMarkers = default;
        _currentTickPostMarkersHasData = false;
    }

    /// <summary>
    /// Per-event v12 fold (#311). Pure observer — does not mutate the chunk byte stream. Called from the inner dispatch loop
    /// for every record that lands during an active tick. Cheap: dictionary updates + a few BinaryPrimitives reads. Records that
    /// fall outside the v12 fold's interest set (most events) hit the default branch and return immediately.
    /// </summary>
    private void FoldV12Event(TraceEventKind kind, ReadOnlySpan<byte> records, int pos, int size, long startTs)
    {
        switch (kind)
        {
            case TraceEventKind.SystemReady:
            {
                // Payload: u16 systemIdx (offset 12). Total record = 16 B.
                if (size < CommonHeaderSize + 2)
                {
                    return;
                }

                var sysIdx = BinaryPrimitives.ReadUInt16LittleEndian(records[(pos + CommonHeaderSize)..]);
                ref var acc = ref GetOrCreateSystemAcc(sysIdx);
                if (acc.ReadyTs == 0)
                {
                    acc.ReadyTs = startTs; // First observation wins (same-tick re-ready shouldn't happen).
                }

                break;
            }
            case TraceEventKind.SystemSkipped:
            {
                // Payload: u16 systemIdx, u8 skipReason (offset 14). Total = 19 B.
                if (size < CommonHeaderSize + 3)
                {
                    return;
                }

                var sysIdx = BinaryPrimitives.ReadUInt16LittleEndian(records[(pos + CommonHeaderSize)..]);
                var skipReason = records[pos + CommonHeaderSize + 2];
                ref var acc = ref GetOrCreateSystemAcc(sysIdx);
                if (skipReason != 0)
                {
                    acc.SkipReasonCode = skipReason;
                }

                break;
            }
            case TraceEventKind.SchedulerChunk:
            {
                // Span event. Header: 12 B common + 25 B span ext = 37 B. Payload after that:
                //   u16 systemIdx, u16 chunkIdx, u16 totalChunks, i32 entitiesProcessed = 10 B.
                if (size < CommonHeaderSize + SpanHeaderExtSize + 10)
                {
                    return;
                }

                var spanFlags = records[pos + 36];
                var hasTraceContext = (spanFlags & 0x01) != 0;
                var payloadOffset = pos + CommonHeaderSize + SpanHeaderExtSize + (hasTraceContext ? TraceContextSize : 0);
                if (payloadOffset + 10 > pos + size)
                {
                    return;
                }

                var sysIdx = BinaryPrimitives.ReadUInt16LittleEndian(records[payloadOffset..]);
                var entities = BinaryPrimitives.ReadInt32LittleEndian(records[(payloadOffset + 6)..]);
                var durationTicks = BinaryPrimitives.ReadInt64LittleEndian(records[(pos + CommonHeaderSize)..]);
                var threadSlot = records[pos + 3]; // common header byte 3 (after size + kind)

                ref var acc = ref GetOrCreateSystemAcc(sysIdx);
                var endTs = startTs + durationTicks;
                if (acc.FirstChunkStartTs == 0 || startTs < acc.FirstChunkStartTs)
                {
                    acc.FirstChunkStartTs = startTs;
                }

                if (endTs > acc.LastChunkEndTs)
                {
                    acc.LastChunkEndTs = endTs;
                }

                acc.EntitiesProcessed += (uint)Math.Max(0, entities);
                if (acc.ChunksProcessed < ushort.MaxValue)
                {
                    acc.ChunksProcessed++;
                }

                if (threadSlot < 32)
                {
                    acc.WorkersTouchedMask |= 1u << threadSlot;
                }

                // Cumulative cpu time across workers (chunker v13). Saturates implicitly via the finalize step's `uint` narrowing — ticks at
                // 10 MHz × 4.3 billion fits a uint of µs without overflow until ~71 minutes of cpu PER SYSTEM PER TICK, well past any conceivable usage.
                acc.TotalCpuTicks += durationTicks;

                break;
            }
            case TraceEventKind.QueueTickEnd:
            {
                if (size < QueueTickEndCodec.Size)
                {
                    return;
                }

                var data = QueueTickEndCodec.Read(records.Slice(pos, size));
                _currentTickQueues[data.QueueId] = data;
                break;
            }
            case TraceEventKind.SchedulerSystemArchetype:
            {
                // Span event. Header: 12 B common + 25 B span ext (+ optional 16 B trace context). Payload after that:
                //   u16 systemIdx, u16 archetypeId, i32 entityCount, i32 chunkCount = 12 B.
                if (size < CommonHeaderSize + SpanHeaderExtSize + 12)
                {
                    return;
                }

                var spanFlags = records[pos + 36];
                var hasTraceContext = (spanFlags & 0x01) != 0;
                var payloadOffset = pos + CommonHeaderSize + SpanHeaderExtSize + (hasTraceContext ? TraceContextSize : 0);
                if (payloadOffset + 12 > pos + size)
                {
                    return;
                }

                var sysIdx = BinaryPrimitives.ReadUInt16LittleEndian(records[payloadOffset..]);
                var archId = BinaryPrimitives.ReadUInt16LittleEndian(records[(payloadOffset + 2)..]);
                var entities = BinaryPrimitives.ReadInt32LittleEndian(records[(payloadOffset + 4)..]);
                var chunks = BinaryPrimitives.ReadInt32LittleEndian(records[(payloadOffset + 8)..]);

                var key = ((uint)sysIdx << 16) | archId;
                ref var acc = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_currentTickSystemArchetypeTouches, key, out _);
                acc.SystemIndex = sysIdx;
                acc.ArchetypeId = archId;
                // The engine emits one event per (system, archetype) pair per tick at system completion, so accumulation is degenerate
                // (last write wins). Add anyway so a future capture pattern that emits multiple events per pair stays consistent.
                acc.EntityCount += (uint)Math.Max(0, entities);
                acc.ChunkCount += (uint)Math.Max(0, chunks);
                break;
            }
            case TraceEventKind.EcsSpawn:
            case TraceEventKind.EcsSpawnBatch:
            case TraceEventKind.EcsDestroy:
                FoldLifecycleEvent(kind, records, pos, size);
                break;
            case TraceEventKind.RuntimePhaseSpan:
            {
                // Span event with u8 phase payload. Need durationTicks + the trailing phase byte.
                if (size < CommonHeaderSize + SpanHeaderExtSize + 1)
                {
                    return;
                }

                var spanFlags = records[pos + 36];
                var hasTraceContext = (spanFlags & 0x01) != 0;
                var hasSourceLocation = (spanFlags & 0x02) != 0;
                var headerSize = TraceRecordHeader.SpanHeaderSize(hasTraceContext, hasSourceLocation);
                if (pos + headerSize + 1 > pos + size)
                {
                    return;
                }

                var phase = records[pos + headerSize];
                var durationTicks = BinaryPrimitives.ReadInt64LittleEndian(records[(pos + CommonHeaderSize)..]);
                var durationUs = (float)(durationTicks / _ticksPerUs);
                _currentTickPostMarkersHasData = true;
                switch ((TickPhase)phase)
                {
                    case TickPhase.WriteTickFence: _currentTickPostMarkers.WriteTickFenceUs += durationUs; break;
                    case TickPhase.UowFlush:        _currentTickPostMarkers.WalFlushUs += durationUs; break;
                    case TickPhase.TierIndexRebuild:_currentTickPostMarkers.TierIndexRebuildUs += durationUs; break;
                    case TickPhase.DormancySweep:   _currentTickPostMarkers.DormancySweepUs += durationUs; break;
                    // SystemDispatch is the system DAG itself — not part of the post-tick serial block.
                    default: _currentTickPostMarkersHasData = (_currentTickPostMarkers.WriteTickFenceUs + _currentTickPostMarkers.WalFlushUs
                        + _currentTickPostMarkers.TierIndexRebuildUs
                        + _currentTickPostMarkers.DormancySweepUs) > 0; break;
                }
                break;
            }
        }
    }

    private ref SystemTickAccumulator GetOrCreateSystemAcc(ushort systemIndex)
    {
        ref var acc = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_currentTickSystems, systemIndex, out _);
        return ref acc;
    }

    private void FlushChunkInternal(uint toTick)
    {
        if (_chunkBuffer.Length == 0 || _chunkEventCount == 0)
        {
            return;
        }

        var payload = _chunkBuffer.GetBuffer().AsSpan(0, (int)_chunkBuffer.Length);
        var (cacheOffset, compressedLength, uncompressedLength) = _sink.AppendChunk(payload);

        var entry = new ChunkManifestEntry
        {
            FromTick = _chunkFromTick,
            ToTick = toTick,
            CacheByteOffset = cacheOffset,
            CacheByteLength = compressedLength,
            EventCount = _chunkEventCount,
            UncompressedBytes = uncompressedLength,
            Flags = _chunkFlags,
        };
        _chunkManifest.Add(entry);

        _chunkBuffer.SetLength(0);
        _chunkBuffer.Position = 0;
        _chunkEventCount = 0;
        _openKickoffs.Clear();

        ChunkFlushed?.Invoke(entry);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(IncrementalCacheBuilder));
        }
    }

    private static bool IsKickoffKind(TraceEventKind kind) =>
        kind == TraceEventKind.PageCacheDiskRead ||
        kind == TraceEventKind.PageCacheDiskWrite ||
        kind == TraceEventKind.PageCacheFlush;

    private static bool IsCompletionKind(TraceEventKind kind) =>
        kind == TraceEventKind.PageCacheDiskReadCompleted ||
        kind == TraceEventKind.PageCacheDiskWriteCompleted ||
        kind == TraceEventKind.PageCacheFlushCompleted;
}

/// <summary>
/// Minimal subset of <see cref="TraceFileHeader"/> needed by <see cref="IncrementalCacheBuilder"/> — kept abstract so the live path
/// can construct one from the engine's Init frame without owning a full <see cref="TraceFileHeader"/>.
/// </summary>
public readonly struct ProfilerHeader
{
    /// <summary>Source format version (mirrors <see cref="TraceFileHeader.Version"/>).</summary>
    public ushort Version { get; init; }

    /// <summary>Stopwatch frequency (Hz) used to convert tick durations to microseconds.</summary>
    public long TimestampFrequency { get; init; }
}
