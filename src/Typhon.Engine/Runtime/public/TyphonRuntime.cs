using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Typhon.Engine.internals;
using Typhon.Profiler;
using Typhon.Schema.Definition;

namespace Typhon.Engine;

/// <summary>
/// Top-level runtime for Typhon game servers. Wraps <see cref="DatabaseEngine"/> and <see cref="DagScheduler"/>, managing the per-tick UoW/Transaction
/// lifecycle so game developers never handle commits manually.
/// </summary>
/// <remarks>
/// <para>
/// Each tick: creates a UoW (Deferred) → for each CallbackSystem/QuerySystem, creates a Transaction on the executing worker
/// thread (respecting thread affinity) → commits after each system → flushes UoW at tick end.
/// </para>
/// <para>
/// Pipeline systems do not receive Transactions — their entity access goes through Gather/Scatter pipelines.
/// </para>
/// </remarks>
[PublicAPI]
public sealed partial class TyphonRuntime : IDisposable
{
    private readonly ILogger _logger;

    // Tick-level UoW (created at tick start, disposed at tick end)
    private UnitOfWork _currentUow;

    // Engine-internal fence executors (parallel WriteTickFence — chained Prep→Migrate→Finalize phases). Null when EnableParallelFence is false —
    // OnTickEndInternal then falls back to the legacy single-threaded WriteTickFence path. Each phase has its own FenceWorkPlan instance (rebuilt every tick).
    private readonly FencePrepExecSystem _fencePrepExec;
    private readonly FenceIndexMovesExecSystem _fenceIndexMovesExec;
    private readonly FenceMigrateExecSystem _fenceMigrateExec;
    private readonly FenceIndexMassUpdateExecSystem _fenceIndexMassUpdateExec;
    private readonly FenceEntityMapUpdateExecSystem _fenceEntityMapUpdateExec;
    private readonly FenceAabbRefreshExecSystem _fenceAabbRefreshExec;
    private readonly FenceFinalizeExecSystem _fenceFinalizeExec;
    private readonly LiveFenceCostModel _liveFenceCost;
    private readonly bool _parallelFenceEnabled;

    // Engine-owned replication (#955). The track is always declared — unlike the Fence DAG it has no alternative implementation, so
    // there is nothing to fall back to and no switch worth offering. With nothing subscribed its cost is the four gate checks, but only because
    // DispatchTrackMultiThreaded now returns before waking the pool for a track that drained inline; until that was fixed a declared-but-idle track cost
    // a full wake/barrier cycle every tick. The context is owned here rather than on DatabaseEngine because nothing in the engine touches v2; see
    // SubscriptionsContext's remarks.
    private readonly SubscriptionsContext _subscriptionsContext = new();

    // The database's network identities, shared by every replicated archetype because netIds are global: the wire encodes an event once and memcpy's it to
    // every receiver on the strength of that, and an entityRef arrives with no archetype to disambiguate it. Constructed in the ctor rather than inline
    // because it is a resource-graph node and needs a parent.
    private readonly NetIdAllocator _netIds;

    // What the application declares about replication: projections, profiles, sessions, commands, events and metrics. Holds no tick-time state of its own —
    // Start compiles it, and from then on it is frozen and the compiled plan is what the track reads.
    private readonly SubscriptionsRegistry _subscriptions;

    // What those declarations became: the compiled plan, the catalog WELCOME carries, the session table, the pools and the per-archetype replication state.
    // Built at Start because compiling needs the engine's archetypes initialised, and disposed with the runtime. Every later replication field belongs on IT,
    // not here and not on the tick context — see SubscriptionsRuntime's remarks.
    private SubscriptionsRuntime _subscriptionsRuntime;

    /// <summary>
    /// This tick's deferred entity commands (#1099), or null when the runtime has no database engine — a standalone scheduler, which has nothing to spawn
    /// into. Bound to the resolved worker count in the constructor and cleared at tick start.
    /// </summary>
    private readonly EntityCommandBuffer _entityCommands;

    /// <summary>Applies <see cref="_entityCommands"/> once per tick, just before the fence. Null when there is no engine to spawn into.</summary>
    private readonly EntityCommandDrain _entityCommandDrain;

    /// <summary>The replication track's tick-scoped context. Internal: the session count is written by ingress, and tests read its ordering journal.</summary>
    internal SubscriptionsContext SubscriptionsContextForTest => _subscriptionsContext;

    /// <summary>
    /// Invoked on the TickDriver at the very end of every tick that ran, with the context whose ordering journal has just been sealed.
    /// </summary>
    /// <remarks>
    /// The instrument SUB-02's verifier is written against. Asserting a phase ORDER from the test thread means reading four counters that the tick driver is
    /// concurrently resetting, and any such read can straddle a tick boundary; handing the sealed journal to a callback ON the driver thread removes the race
    /// rather than narrowing it. Null in every production path, so the cost is one null check per tick.
    /// </remarks>
    internal Action<SubscriptionsContext> SubscriptionsJournalObserver;

    // Per-system transaction tracking. Only one worker processes a given system index at a time (CAS on _isReady ensures single claimer), so no contention
    // on these slots.
    private readonly Transaction[] _systemTransactions;

    // Per system: whether it ever took the start hook — a single-invocation system, whose end without a transaction is a second end of one run (RT-02).
    private readonly bool[] _systemEverStarted;

    private long _duplicateSystemEnds;

    /// <summary>Ends of a system run that found no transaction of its own: a second end of one run (RT-02, #879). Non-zero names a scheduler defect.</summary>
    internal long DuplicateSystemEnds => Interlocked.Read(ref _duplicateSystemEnds);

    /// <summary>Test seam: the system-start hook, as the scheduler calls it.</summary>
    internal TickContext StartSystemForTest(int sysIdx, int workerId) => OnSystemStartInternal(sysIdx, workerId);

    /// <summary>Test seam: the system-end hook, as the scheduler calls it.</summary>
    internal void EndSystemForTest(int sysIdx, bool success) => OnSystemEndInternal(sysIdx, success);

    private readonly ViewBase[] _systemViews;                      // Resolved View per system (null if no input)
    // Per-system Stopwatch start ticks captured at OnSystemStart / OnParallelQueryPrepare; consumed by OnSystemEnd to emit a per-tick QueryPlan span (#342
    // follow-up). Zero means "no plan tracked this tick" — pull-mode views never produce a QueryPlan from BuildPlan, so the runtime drives the bracket explicitly.
    private readonly long[] _systemQueryPlanStartTicks;
    private readonly ComponentTable[][] _systemChangeFilterTables; // ComponentTables for changeFilter types (null if no filter)
    private readonly ArchetypeClusterState[] _systemClusterStates; // Cluster state for single-archetype cluster-eligible systems (null if not applicable)
    // Workbench Data Flow module (#327): the archetype id this system operates on, parallel to _systemClusterStates.
    // ushort.MaxValue means "not bound to a single archetype" — used by SchedulerSystemArchetypeEvent emission to skip systems
    // that don't fit the per-(system, archetype) telemetry model (callbacks, multi-archetype scans).
    private readonly ushort[] _systemArchetypeIds;
    private readonly PooledEntityList[] _systemEntityLists;        // For returning ArrayPool buffers
    private readonly EventQueueBase[][] _systemConsumedQueues;     // Pre-allocated consumed queue refs per system (null if none)
    private readonly PooledEntityList[] _parallelEntityLists;      // Full entity set for parallel QuerySystem chunk slicing
    private readonly HashMap<long>[] _multiTableFilterSets;        // Cached dedup sets for multi-table BuildFilteredEntitySet (avoids per-tick alloc)
    private readonly HashMap<long>[] _narrowedAddedSets;           // #841: per-system Added set narrowed like the dirty scans (AddedForFilteredRun)
    private readonly PointInTimeAccessor[] _parallelAccessors;      // Per-system reusable PTAs — Attach()ed each tick (per-system to avoid race with DAG-concurrent systems)
    private readonly PartitionEntityView[][] _partitionViews;      // Per-system per-worker partition views [sysIdx][workerId] — inner index is workerId, NOT chunkIndex (chunks may exceed worker count when ChunksPerWorker > 1)

    // Issue #231: per-system cluster-id partition source for tier-filtered dispatch. Non-null only when the system has a tier filter AND has a cluster state.
    // For non-amortized systems this points DIRECTLY at the per-archetype TierClusterIndex's per-tier buffer (zero-copy). For amortized systems
    // (cellAmortize > 0) it points at the per-system grow-on-demand buffer in _systemAmortizationBuffers, which contains only this tick's bucket.
    // Refreshed each tick inside OnParallelQueryPrepare. Decoupling these into per-system slots avoids the BUG-2 race on shared state.
    private readonly int[][] _systemTierClusterIds;
    private readonly int[] _systemTierClusterCount;
    // Issue #231 BUG-2 fix: per-system grow-on-demand buffer for amortized cluster ids. Owned exclusively by OnParallelQueryPrepare → ExecuteChunkWith*. Reused
    // across ticks; doubles on overflow. Null until the first amortized dispatch.
    private readonly int[][] _systemAmortizationBuffers;
    // RT-1 (Realms): how many times each system has run — incremented once per run at its entry point (OnParallelQueryPrepare's first call of a tick,
    // OnSystemStartInternal), never for a tick the scheduler skipped. The cellAmortize bucket is keyed on it rather than on the tick number, so a
    // TickDivisor sharing a factor with cellAmortize cannot starve a bucket (tick % 2 is always 0 for a system that runs every other tick).
    private readonly long[] _systemRunCount;

    // Realms (review #4), per system, set by each run's selection: whether the divisor stride applied (ctx.Realms.DeltaTime multiplies only then),
    // whether any realm narrowing applied (dormant filter or stride — descendants must then be narrowed the same way), and the run key the stride used.
    private readonly bool[] _systemStrided;
    private readonly bool[] _systemRealmNarrowed;
    // DSEL-03, per system, set by each run's selection: whether the cellAmortize stride actually applied. Declaring cellAmortize is not enough — the
    // bucketing lives on the tier-scoped path only, so a system whose EffectiveTier collapsed to All (no grid, or no tier index) covers everything every
    // run, and AmortizedDeltaTime must not then claim an N-tick step it did not take.
    private readonly bool[] _systemAmortizeApplied;
    private readonly ulong[] _systemStrideRun;
    // Issue #231: per-system cluster-range entity view, allocated lazily the first time a tier-filtered system runs Path 1 (full non-versioned). Reused across
    // ticks. [sysIdx][workerIdx]. Null slot = not allocated yet.
    private readonly ClusterRangeEntityView[][] _tierRangeViews;
    // The cost rule's input (RuntimeOptions.CostBasedChunking): each parallel QuerySystem's worker time per entity, in Stopwatch ticks, at its last
    // dispatch. Written at tick end on the tick driver (CaptureChunkCosts), read by the next dispatch's Prepare. Zero = no measurement yet: entity rule.
    private readonly double[] _chunkTicksPerEntity;
    // The cluster list a parallel QuerySystem's live dispatch splits, and its length, read once in Prepare. Its chunks walk this array and split this
    // length, never the live pair (CD-02).
    private readonly int[][] _dispatchClusterIds;
    private readonly int[] _dispatchClusterCount;
    // Each parallel QuerySystem dispatch's per-chunk plan: what chunk i walks, written once by PlanQueryChunks on the preparing thread (CD-02, CD-03).
    // [sysIdx], allocated on the system's first dispatch.
    private readonly ChunkTable<QueryChunk>[] _queryPlans;
    // Issue #234: checkerboard two-phase dispatch. Phase tracking + Red/Black cluster buffers per system.
    // _checkerboardPhase: 0 = not checkerboard or reset, 1 = Red (phase A active), 2 = Black (phase B active).
    private readonly int[] _checkerboardPhase;
    private readonly int[][] _checkerboardRedIds;
    private readonly int[] _checkerboardRedCount;
    private readonly int[][] _checkerboardBlackIds;
    private readonly int[] _checkerboardBlackCount;

    // Cached delegate — avoids per-TickContext allocation from method group conversion
    private readonly SideTransactionFactory _createSideTxDelegate;

    // First-tick flag
    private bool _firstTickExecuted;

    // Issue #234: per-tier budget metrics. Computed at tick end, exposed as _previousTickMetrics on the next tick's TickContext.
    private TierBudgetMetrics _previousTickMetrics;

    // The tick's time (#1695, TC-04): DeltaTime is the fixed simulation step 1 / BaseTickRate on every tick that runs; WallDeltaTime and HeldBefore are the
    // measurement, decided by the scheduler at the tick's entry. Written at tick start on the tick driver, read by every system of the tick (published to
    // the workers by the dispatch's wake, as every other per-tick field here).
    private readonly float _fixedDeltaTime;
    private float _currentDeltaTime;
    private float _currentWallDeltaTime;
    private bool _currentHeldBefore;

    // Unpaced (time scale +∞): the wall period announced to replication is an exponential moving average of the measured intervals (alpha 1/8), seeded
    // with the first one after entering unpaced, each sample capped at twice the average. Tick driver only.
    private double _unpacedPeriodEmaUs;
    private bool _wasUnpaced;

    // The nominal tick period in microseconds (1 / BaseTickRate): the simulation period replication is told at every tick start.
    private readonly long _nominalTickPeriodUs;

    /// <summary>Test seam: called on the tick driver with the state handed to replication at every tick start (#1695). Null outside tests.</summary>
    internal Action<TickPublishState> TickPublishStateObserver;

    // ═══════════════════════════════════════════════════════════════
    // Lifecycle events
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Fired once on the first tick. Use to rebuild transient state after crash recovery. The callback receives a valid Transaction for entity operations.
    /// </summary>
    /// <remarks>
    /// Subscribe before <see cref="Start"/>. Once the first tick has begun, subscribing throws <see cref="InvalidOperationException"/>: the handler
    /// would never run (#1745). The first tick is spent before anything can fail — a handler that throws, or a failure creating its transaction, is
    /// never retried, and the hook does not fire again.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Subscribing after the first tick has begun.</exception>
    public event Action<TickContext> OnFirstTick
    {
        add
        {
            lock (_firstTickLock)
            {
                if (_firstTickExecuted)
                {
                    throw new InvalidOperationException(
                        "OnFirstTick was subscribed after the runtime's first tick began: the handler would never run. Subscribe before Start.");
                }

                _onFirstTick += value;
            }
        }
        remove
        {
            lock (_firstTickLock)
            {
                _onFirstTick -= value;
            }
        }
    }

    // OnFirstTick's handlers and the guard pairing a subscription with tick 0's spend of _firstTickExecuted: either the handler is in the snapshot tick 0
    // takes, or its subscription throws (#1745). The tick path takes it once, on tick 0 only.
    private Action<TickContext> _onFirstTick;
    private readonly Lock _firstTickLock = new();

    /// <summary>
    /// Fired during <see cref="Shutdown"/>. Use for cleanup (save player state, etc.). The callback receives a dedicated Transaction (Immediate durability).
    /// </summary>
    public event Action<TickContext> OnShutdown;

    // ═══════════════════════════════════════════════════════════════
    // Public properties
    // ═══════════════════════════════════════════════════════════════

    /// <summary>The underlying database engine.</summary>
    public DatabaseEngine Engine { get; }

    /// <summary>
    /// This tick's deferred entity commands (#1099) — what <c>ctx.Commands</c> queues into. Null for a runtime with no database engine.
    /// </summary>
    /// <remarks>
    /// Exposed for telemetry and for tests: <see cref="EntityCommandBuffer.Count"/>, <see cref="EntityCommandBuffer.PendingEntities"/>,
    /// <see cref="EntityCommandBuffer.OverflowCount"/> and <see cref="EntityCommandBuffer.RejectedCount"/> are the numbers that say whether a tick lost
    /// anything. Systems must queue through <c>ctx.Commands</c>, which binds the handle to their own worker slot.
    /// </remarks>
    public EntityCommandBuffer EntityCommands => _entityCommands;

    /// <summary>Entities and commands the most recent drain applied — zero on a tick that queued nothing. Diagnostics and tests.</summary>
    internal (int Entities, int Commands) LastEntityCommandsApplied =>
        _entityCommandDrain == null ? (0, 0) : (_entityCommandDrain.LastAppliedEntities, _entityCommandDrain.LastAppliedCommands);

    /// <summary>The DAG scheduler driving tick execution.</summary>
    public DagScheduler Scheduler { get; }

    /// <summary>The runtime options this runtime was created with. The profiler derives session metadata from these.</summary>
    public RuntimeOptions Options { get; }

    /// <summary>Telemetry ring buffer for diagnostic inspection.</summary>
    public TickTelemetryRing Telemetry => Scheduler.Telemetry;

    /// <summary>Number of ticks executed so far.</summary>
    public long CurrentTickNumber => Scheduler.CurrentTickNumber;

    /// <summary>
    /// The archetype this system was bound to for parallel cluster dispatch, or <see cref="ushort.MaxValue"/> when it was bound to none — gate 1 of the
    /// Data Flow touch rollup (#327). Exposed for tests: the binding is otherwise unobservable, and a rollup that silently emits nothing is exactly the
    /// failure #631 reported.
    /// </summary>
    internal ushort SystemArchetypeIdOf(int sysIdx) => (uint)sysIdx < (uint)_systemArchetypeIds.Length ? _systemArchetypeIds[sysIdx] : ushort.MaxValue;

    /// <summary>Current overload response level.</summary>
    public OverloadLevel CurrentOverloadLevel => Scheduler.CurrentOverloadLevel;

    /// <summary>
    /// All registered systems including engine-internal ones (e.g. <c>FenceExec</c>). Use this when you need the full system list, indexed by canonical system
    /// index. For "the systems the user registered" use <see cref="UserSystems"/> instead.
    /// </summary>
    public SystemDefinition[] Systems => Scheduler.Systems;

    /// <summary>User-registered systems only (filters out engine-tagged-track systems such as the Fence DAG).</summary>
    public SystemDefinition[] UserSystems => Scheduler.UserSystems;

    /// <summary>Fires when overload reaches <see cref="OverloadLevel.PlayerShedding"/>. Game code decides what to do (migrate, disconnect, split).</summary>
    public event Action<TyphonRuntime> OnCriticalOverload;

    /// <summary>
    /// Outcome of the most recently completed tick. Refreshed every tick under every
    /// <see cref="RuntimeOptions.SystemExceptionPolicy"/>, so it is never stale.
    /// </summary>
    /// <remarks>
    /// This is the primary surface for a host that gates its own publication on tick success: it is pull-checkable, so the host's next loop iteration can ask
    /// "did that tick succeed?" without having subscribed to anything, and a host that wires up late does not silently miss the answer.
    /// <see cref="OnTickAborted"/> is the push counterpart.
    /// </remarks>
    public TickOutcome LastTickOutcome { get; private set; }

    /// <summary>
    /// Fires once when a tick leaves the runtime terminal — aborted under <see cref="SystemExceptionPolicy.AbortTickAndStop"/>, or its fence or its flush
    /// failed for good, under any policy (<see cref="TickOutcome.Reason"/>) — on the tick thread, after the tick has fully drained.
    /// Never fires for a successful tick, and never fires twice — the runtime is terminal after an abort. The handler should stop the runtime
    /// (<see cref="FatalStop"/>) and let the host decide whether to exit or rebuild the engine.
    /// <para>
    /// "Drained" means every system has run or been skipped — it does NOT mean the tick is over. The handler runs INSIDE the tick, on the tick thread, and
    /// the tick's own end-of-tick accounting still runs after the handler returns. So <see cref="FatalStop"/> called from here takes effect after the current
    /// tick completes, and <see cref="CurrentTickNumber"/> advances once more once it does. Do not block in this handler: you are holding up the tick thread.
    /// </para>
    /// </summary>
    public event Action<TyphonRuntime, TickOutcome> OnTickAborted;

    // Latches OnTickAborted to a single invocation. Only ever touched on the TickDriver thread inside OnTickEndInternal.
    private bool _tickAbortedNotified;

    // ═══════════════════════════════════════════════════════════════
    // Factory
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Creates a new TyphonRuntime from a DatabaseEngine and a schedule configuration.
    /// </summary>
    /// <param name="engine">The database engine for entity storage.</param>
    /// <param name="configure">Action to register systems on the <see cref="RuntimeSchedule"/>.</param>
    /// <param name="options">Runtime options. If null, defaults are used.</param>
    /// <param name="parent">Parent resource node. If null, uses the registry's Runtime node.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="serviceProvider">
    /// Optional DI container. When supplied, a profiler-launch override registered via <c>AddTyphonProfiler</c> is resolved
    /// from it. The zero-host-code profiler path works without it — pass it only when a host wants to override config in code.
    /// </param>
    public static TyphonRuntime Create(DatabaseEngine engine, Action<RuntimeSchedule> configure, RuntimeOptions options = null, IResource parent = null,
        ILogger logger = null, IServiceProvider serviceProvider = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(configure);

        var opts = options ?? new RuntimeOptions();
        // The scale range is [1 / MaxTimeScale, MaxTimeScale]: below 1 it is empty (scale 1 itself refused), NaN refuses everything, <= 0 inverts it.
        if (!double.IsFinite(opts.MaxTimeScale) || opts.MaxTimeScale < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), opts.MaxTimeScale,
                "RuntimeOptions.MaxTimeScale must be finite and at least 1: it bounds fast forward and, inverted, slow motion. Unpaced (+∞) is always " +
                "accepted by TimeScale whatever this is.");
        }
        var schedule = RuntimeSchedule.Create(opts);
        configure(schedule);

        // Declare the engine's parallel Fence as a normal DAG on the schedule's Engine-Post track. Only when the user opts in via
        // RuntimeOptions.EnableParallelFence (default true); otherwise the legacy serial WriteTickFence runs from OnTickEndInternal as before.
        FenceExecBundle? fenceBundle = null;
        if (opts.EnableParallelFence)
        {
            fenceBundle = FenceDagBuilder.DeclareFenceDag(schedule, engine);
        }

        // Engine-owned replication on the Engine-Subscriptions track (#955). Declared unconditionally and with no option to suppress it: a disable switch would
        // reintroduce, as configuration, the same "silently never runs" trap the serial-fence dispatch below closes.
        SubscriptionsDagBuilder.DeclareSubscriptionsDag(schedule, engine);

        var resourceParent = parent ?? engine.Parent; // DatabaseEngine registers under DataEngine node
        var scheduler = schedule.Build(resourceParent, logger);

        var runtime = new TyphonRuntime(engine, scheduler, opts, logger, fenceBundle);

        // Self-wire the profiler from configuration (issue #332) — a no-op unless typhon.telemetry.json enables it.
        // Done here, with the runtime fully built and the engine fully populated, so the session metadata is complete.
        ProfilerBootstrap.TryStart(runtime, serviceProvider);

        return runtime;
    }

    private TyphonRuntime(DatabaseEngine engine, DagScheduler scheduler, RuntimeOptions options, ILogger logger, FenceExecBundle? fenceBundle = null)
    {
        if (fenceBundle.HasValue)
        {
            _fencePrepExec = fenceBundle.Value.Prep;
            _fenceIndexMovesExec = fenceBundle.Value.IndexMoves;
            _fenceMigrateExec = fenceBundle.Value.Migrate;
            _fenceIndexMassUpdateExec = fenceBundle.Value.IndexMassUpdate;
            _fenceEntityMapUpdateExec = fenceBundle.Value.EntityMapUpdate;
            _fenceAabbRefreshExec = fenceBundle.Value.AabbRefresh;
            _fenceFinalizeExec = fenceBundle.Value.Finalize;
            _liveFenceCost = new LiveFenceCostModel(options.FenceCostModel);
            _parallelFenceEnabled = true;
        }
        Engine = engine;
        Scheduler = scheduler;
        Options = options;
        // The engine's clock as it stands, not the base it opened with: a second runtime on the same session, or one started after a host drove the fence
        // itself, continues the world ticks already issued instead of repeating them (#1495).
        scheduler.WorldTickBase = engine?.NextWorldTick ?? 0;

        // Parented under the scheduler, not under engine.Parent. The scheduler is always present, whereas a runtime built against an engine with no resource
        // parent would otherwise throw here — during EVERY runtime construction, for a subsystem nothing has switched on yet.
        // The quarantine spans the whole window a session may be stalled for, plus the tick of the release itself (D1): an identity must not be reissued
        // while any session could still owe a frame that names its previous holder. It is derived from the SAME conversion the frame assembler does, at this
        // runtime's own tick rate, so the two cannot drift: a quarantine sized from a different number than the one that closes sessions is a SUB-06 hole.
        _netIds = new NetIdAllocator("Subscriptions.NetIds", scheduler,
            quarantineTicks: SubscriptionsRuntime.NetIdQuarantineFor(options.Subscriptions, options.BaseTickRate));
        _subscriptions = new SubscriptionsRegistry(options.Subscriptions);

        // The key-block stride is derived from the worker count, which is first known here — the same moment DagScheduler binds the event queues, and for
        // the same reason. No engine means nothing to spawn into, so the buffer stays null and `ctx.Commands` reports invalid rather than throwing.
        if (engine != null)
        {
            _entityCommands = new EntityCommandBuffer(engine, options.EntityCommandsPerTick);
            _entityCommands.BindWorkerSlots(scheduler.WorkerSlotCount, scheduler.WorkerCount);
            _entityCommands.Logger = logger;
            _entityCommandDrain = new EntityCommandDrain(engine);
        }
        _logger = logger ?? NullLogger.Instance;
        _systemTransactions = new Transaction[scheduler.AllSystemCount];
        _systemEverStarted = new bool[scheduler.AllSystemCount];
        _systemViews = new ViewBase[scheduler.AllSystemCount];
        _systemQueryPlanStartTicks = new long[scheduler.AllSystemCount];
        _systemChangeFilterTables = new ComponentTable[scheduler.AllSystemCount][];
        _systemClusterStates = new ArchetypeClusterState[scheduler.AllSystemCount];
        _systemArchetypeIds = new ushort[scheduler.AllSystemCount];
        Array.Fill(_systemArchetypeIds, ushort.MaxValue);
        _systemEntityLists = new PooledEntityList[scheduler.AllSystemCount];
        _systemConsumedQueues = new EventQueueBase[scheduler.AllSystemCount][];
        _parallelEntityLists = new PooledEntityList[scheduler.AllSystemCount];
        _multiTableFilterSets = new HashMap<long>[scheduler.AllSystemCount];
        _narrowedAddedSets = new HashMap<long>[scheduler.AllSystemCount];
        _parallelAccessors = new PointInTimeAccessor[scheduler.AllSystemCount];
        _partitionViews = new PartitionEntityView[scheduler.AllSystemCount][];
        _systemTierClusterIds = new int[scheduler.AllSystemCount][];
        _systemTierClusterCount = new int[scheduler.AllSystemCount];
        _chunkTicksPerEntity = new double[scheduler.AllSystemCount];
        _dispatchClusterIds = new int[scheduler.AllSystemCount][];
        _dispatchClusterCount = new int[scheduler.AllSystemCount];
        _queryPlans = new ChunkTable<QueryChunk>[scheduler.AllSystemCount];
        _systemAmortizationBuffers = new int[scheduler.AllSystemCount][];
        _systemRunCount = new long[scheduler.AllSystemCount];
        _systemStrided = new bool[scheduler.AllSystemCount];
        _systemAmortizeApplied = new bool[scheduler.AllSystemCount];
        _systemRealmNarrowed = new bool[scheduler.AllSystemCount];
        _systemStrideRun = new ulong[scheduler.AllSystemCount];
        _tierRangeViews = new ClusterRangeEntityView[scheduler.AllSystemCount][];
        _checkerboardPhase = new int[scheduler.AllSystemCount];
        _checkerboardRedIds = new int[scheduler.AllSystemCount][];
        _checkerboardRedCount = new int[scheduler.AllSystemCount];
        _checkerboardBlackIds = new int[scheduler.AllSystemCount][];
        _checkerboardBlackCount = new int[scheduler.AllSystemCount];
        _createSideTxDelegate = CreateSideTransactionInternal;

        ResolveChangeFilters(scheduler);

        // Wire tick lifecycle hooks
        Scheduler.TickStartCallback = OnTickStartInternal;
        Scheduler.TickEndCallback = OnTickEndInternal;
        Scheduler.TickEscapedCallback = OnTickEscapedInternal;
        Scheduler.TickStartFailedCallback = () => _currentUow != null;
        Scheduler.SystemStartCallback = OnSystemStartInternal;
        Scheduler.SystemEndCallback = OnSystemEndInternal;
        Scheduler.ParallelQueryPrepareCallback = OnParallelQueryPrepare;
        Scheduler.ParallelQueryChunkCallback = OnParallelQueryChunk;
        Scheduler.ParallelQueryCleanupCallback = OnParallelQueryCleanup;

        // Wire profiler gauge snapshot — only when gauges are enabled, so the callback pointer stays null otherwise and the scheduler's
        // null-check is the only cost. See TyphonRuntime.GaugeSnapshot.cs for the collection + emit implementation.
        if (TelemetryConfig.ProfilerGaugesActive)
        {
            Scheduler.GaugeSnapshotCallback = EmitGaugeSnapshotFromScheduler;
        }

        Scheduler.OnCriticalOverloadCallback = () => OnCriticalOverload?.Invoke(this);
        Scheduler.RunStateChangedCallback = OnSchedulerRunStateChanged;
        Scheduler.HoldDecidedCallback = OnHoldDecided;
        Scheduler.DeferEventDelivery = true;   // delivered once Start has returned, outside _lifecycleLock (see Start)
        Scheduler.TimeScaleChangedCallback = OnSchedulerTimeScaleChanged;
        _nominalTickPeriodUs = SubscriptionsRuntime.NominalTickPeriodUsFor(options.BaseTickRate);
        _fixedDeltaTime = 1f / options.BaseTickRate;

        // Bind the engine's shared FenceContext onto every typed fence-phase system. Done in the ctor — after schedule build, before Start.
        // Required for Start-time context-binding validation to pass on parallel-fence runtimes.
        if (_parallelFenceEnabled)
        {
            Scheduler.RegisterContext(Engine.FenceContext);
        }

        // Same window as the fence context: after Build, before Start, or Start's binding validation rejects the typed stages. Unconditional, because the
        // Subscriptions track is unconditional — a stage left with a null Context would throw at Start rather than quietly not run.
        _subscriptionsContext.AttachScheduler(Scheduler);
        Scheduler.RegisterContext(_subscriptionsContext);
    }

    // ═══════════════════════════════════════════════════════════════
    // Lifecycle
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// What clients may see, send and hear: projections, interest profiles, session kinds, commands, events and metrics. Configure it before
    /// <see cref="Start"/>; afterwards it is frozen and every declaring call throws.
    /// </summary>
    /// <remarks>
    /// <b>Replication belongs to the runtime, not to <see cref="DatabaseEngine"/>, because it rides the tick.</b> The declarations here are compiled exactly
    /// once, at <see cref="Start"/>, into the plan the subscriptions track walks and the catalog clients negotiate against — which is why a late declaration
    /// is refused loudly rather than silently ignored: it would be a declaration no client had ever been told about.
    /// </remarks>
    public SubscriptionsRegistry Subscriptions => _subscriptions;

    /// <summary>
    /// The canonical catalog this runtime compiled, as UTF-8 JSON. Empty before <c>Start</c>, and on a runtime that declares nothing.
    /// </summary>
    /// <remarks>
    /// Exactly the bytes <c>WELCOME</c> carries, which is the point: a host serving them at <c>/typhon/catalog.json</c> for build-time codegen and for tools
    /// must not be serving a second rendering of the same declarations, because the hash a client echoes is computed over these bytes. Never mutated after
    /// <c>Start</c>, so it is handed out directly rather than copied.
    /// </remarks>
    public ReadOnlyMemory<byte> SubscriptionsCatalogJson => _subscriptionsRuntime?.Catalog?.Utf8;

    /// <summary>
    /// The acceptor a transport hands its connections to. <see langword="null"/> before <see cref="Start"/>, and on a runtime whose application declared no
    /// subscriptions.
    /// </summary>
    /// <remarks>
    /// <b>Public since P1-08, which is the slice that had to answer it.</b> The interfaces it is used through — <see cref="ISubscriptionTransport"/>,
    /// <see cref="ISubscriptionAcceptor"/>, <see cref="ISubscriptionLink"/> — were public already, because a transport is a thing an application writes;
    /// <c>Typhon.Subscriptions.AspNetCore</c> is a separate assembly and has to be able to register one. The shape is the smallest that works: hand the
    /// listener over, it is started once and given the acceptor, and stopping it stays the caller's through its own <c>StopAsync</c>.
    /// </remarks>
    internal ISubscriptionAcceptor SubscriptionAcceptor => _subscriptionsRuntime?.Acceptor;

    /// <summary>
    /// Starts <paramref name="transport"/> against this runtime's replication.
    /// </summary>
    /// <param name="transport">The listener. It is started once and handed the acceptor; stopping it is the caller's, through its own <c>StopAsync</c>.</param>
    /// <exception cref="InvalidOperationException">The runtime has not started, or it declares no subscriptions.</exception>
    /// <remarks>
    /// Both refusals are loud, and deliberately: a transport bound to a runtime that can never admit anyone is a listener that accepts connections and closes
    /// every one of them, which reads to an operator as a network fault rather than as a missing declaration.
    /// </remarks>
    public void StartSubscriptionTransport(ISubscriptionTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);

        if (_subscriptionsRuntime == null)
        {
            throw new InvalidOperationException(
                "A subscription transport can only be started after TyphonRuntime.Start(): the catalog a client negotiates against is compiled there.");
        }

        var acceptor = _subscriptionsRuntime.Acceptor;
        if (acceptor == null)
        {
            throw new InvalidOperationException(
                "This runtime declares no subscriptions, so it has no catalog, no session table and nothing to admit a client to. Declare at least one " +
                "archetype, profile or session kind on TyphonRuntime.Subscriptions before Start().");
        }

        transport.Start(acceptor);
    }

    /// <summary>Starts the scheduler (worker threads + tick driver).</summary>
    public void Start()
    {
        lock (_lifecycleLock)
        {
            StartCore();
        }

        // The initial run-state transition, and any a quick first tick already queued, are delivered here: after _started is set and outside the
        // lifecycle lock. Delivered from inside StartCore, a handler calling WriteInTick ran it inline off the tick (the runtime not yet started), and one
        // blocking in Pause could deadlock against CloseInTick, which takes the same lock.
        Scheduler.EnableEventDelivery();
    }

    private void StartCore()
    {
        if (_started || _inTickClosed)
        {
            throw new InvalidOperationException("This runtime was already started: a TyphonRuntime starts once.");
        }
        if (_inlineInTick)
        {
            throw new InvalidOperationException("Start was called from in-tick work running before Start: let that work return first.");
        }
        // Before the scheduler, deliberately: compiling the declarations can refuse the configuration, and refusing it on a runtime whose workers have not yet
        // started leaves nothing to unwind. Building here rather than in the constructor is equally deliberate — resolving a projection reads the engine's
        // archetype layouts and its spatial grid, and an application configures both between Create and Start.
        _subscriptions.Freeze();
        if (_subscriptionsRuntime == null)
        {
            // The context's telemetry, not a fresh one: the stages write to the instance the context owns, and STATS has to read the same object or the
            // track metric would report zeros from a ring nothing fills.
            var built = new SubscriptionsRuntime(Engine, _subscriptions, Options, Scheduler, _netIds, SystemNames(), _subscriptionsContext.Telemetry, _logger);
            _subscriptionsRuntime = built;
            if (built.Grid is { } grid)
            {
                LogReplicationGrid(grid.CellM, Engine.Realm0Grid.Config.CellSize, grid.DimX, grid.DimY, grid.DimZ, grid.Window, grid.Radius,
                    grid.Flat ? "flat" : "deep");
            }

            // Published to the stages before a worker exists to read it: Scheduler.Start is what creates them, and starting a thread is itself a barrier.
            _subscriptionsContext.AttachSubscriptions(built);
        }

        // From here a transaction created on a thread running no system is off-tick (#1651) — before the first tick can start, so none is missed.
        Engine?.NoteRuntimeTicking(true);
        _tickingNoted = 1;
        try
        {
            Scheduler.Start();
        }
        catch
        {
            UnnoteTicking();
            throw;
        }
        _started = true;
    }

    // ═══════════════════════════════════════════════════════════════
    // In-tick work (#1651)
    // ═══════════════════════════════════════════════════════════════

    private readonly object _lifecycleLock = new();
    private bool _started;
    private int _tickingNoted;
    private InTickQueue _inTickQueue;

    // Created under _lifecycleLock, read by the tick thread: published with a release store, read with an acquire load.
    private InTickQueue InTickWork
    {
        get
        {
            var q = Volatile.Read(ref _inTickQueue);
            if (q == null)
            {
                q = new InTickQueue(Options.InTickQueueCapacity, Options.InTickMaxItemsPerTick);
                Volatile.Write(ref _inTickQueue, q);
            }
            return q;
        }
    }

    private bool _inTickClosed;
    private bool _inlineInTick;

    /// <summary>No more in-tick work: pending items fault, and so does every later call, even one that would create the queue (#1651).</summary>
    private void CloseInTick(Exception reason)
    {
        lock (_lifecycleLock)
        {
            _inTickClosed = true;
            Volatile.Read(ref _inTickQueue)?.Close(reason);
        }
    }

    /// <summary>The engine no longer counts this runtime as ticking. Once: from whichever of Shutdown (after its drain) and Dispose comes first.</summary>
    private void UnnoteTicking()
    {
        if (Interlocked.Exchange(ref _tickingNoted, 0) == 1)
        {
            Engine?.NoteRuntimeTicking(false);
        }
    }

    /// <summary>
    /// Runs <paramref name="write"/> inside the tick: the supported way to write, from a thread that is not a system (an HTTP handler, a test, a tool),
    /// what the off-tick guard refuses there — SingleVersion and Transient components, spatial archetypes (rule EW-02).
    /// </summary>
    /// <param name="write">The write. Receives its own transaction and the tick number; the transaction is committed after it returns — do not commit
    /// it.</param>
    /// <param name="durability">How the item's commit is made durable. Required: <see cref="DurabilityMode.Deferred"/> waits for a later flush and can be
    /// lost to a crash before it; <see cref="DurabilityMode.Immediate"/> is refused (it would block the tick on a WAL flush per item) — use
    /// <see cref="DurabilityMode.GroupCommit"/>.</param>
    /// <returns>The tick the write ran on (-1 before <see cref="Start"/>).</returns>
    /// <remarks>When and how it runs: see <see cref="InTick{T}"/>.</remarks>
    public Task<long> WriteInTick(Action<Transaction, long> write, DurabilityMode durability)
    {
        ArgumentNullException.ThrowIfNull(write);
        return InTick((tx, tick) =>
        {
            write(tx, tick);
            return tick;
        }, durability);
    }

    /// <summary>Runs <paramref name="work"/> inside the tick and returns its result: a write, or a read consistent as of the tick start.</summary>
    /// <param name="work">The work. Receives its own transaction and the tick number; the transaction is committed after it returns — do not commit
    /// it.</param>
    /// <param name="durability">How the item's commit is made durable. Required, as in <see cref="WriteInTick"/>.</param>
    /// <typeparam name="T">The result type.</typeparam>
    /// <returns>A task that completes once the work has committed, on a thread-pool thread — never inline on the tick.</returns>
    /// <remarks>
    /// <para><b>Before <see cref="Start"/></b> the work runs at once, on the caller's thread, in a quick transaction, with tick number -1.</para>
    /// <para><b>While the runtime runs</b> it is queued and runs at the start of a later tick, on the scheduler thread, before any system of that tick
    /// dispatches: nothing runs concurrently with it, so it needs no access declaration. Each item gets its own transaction, committed after the work
    /// returns. <b>It is applied before this tick's systems run, and they may overwrite it.</b> A read sees the state as of the tick start, before this
    /// tick's writes. At most <see cref="RuntimeOptions.InTickMaxItemsPerTick"/> items run per tick, and their time is the tick's: keep each short.</para>
    /// <para><b>While the runtime is held</b> (<see cref="Pause(TimeSpan)"/>, <see cref="RuntimeOptions.StartPaused"/>) this is the way to edit the world:
    /// items wait for the next tick that runs — a <see cref="Step(int)"/> or after <see cref="Resume()"/> — and a stepped tick drains at most
    /// <see cref="RuntimeOptions.InTickMaxItemsPerTick"/> of them like any other (<see cref="RuntimeStatsSnapshot.InTickQueueDepth"/> counts the rest). Never
    /// wait on the task on the thread that would resume or step the runtime: nothing else will run the tick it waits for. A long hold can fill
    /// <see cref="RuntimeOptions.InTickQueueCapacity"/>.</para>
    /// <para><b>Faults</b> go to the task, never to the tick: an exception from <paramref name="work"/> or a failed commit rolls the item back. A full queue
    /// (<see cref="RuntimeOptions.InTickQueueCapacity"/>) faults the task at once with <see cref="TickQueueFullException"/>; a stopped runtime faults every
    /// pending and later item with <see cref="InvalidOperationException"/> (inner: the aborted tick's fault, after <see cref="FatalStop"/>).</para>
    /// <para>The caller's causal scope (<see cref="CausalScope"/>) is carried onto the tick. Never wait on the returned task from inside a system or from
    /// other in-tick work: the item runs on a later tick, so that wait blocks the tick that would run it.</para>
    /// </remarks>
    public Task<T> InTick<T>(Func<Transaction, long, T> work, DurabilityMode durability)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (durability == DurabilityMode.Immediate)
        {
            // Each item commits on the scheduler thread at tick start: an Immediate commit would wait for its own WAL flush there, up to
            // InTickMaxItemsPerTick serial waits in one tick.
            throw new ArgumentException("In-tick work cannot use DurabilityMode.Immediate: it would block the tick on a WAL flush per item. Use GroupCommit.",
                nameof(durability));
        }
        lock (_lifecycleLock)
        {
            if (_inTickClosed)
            {
                return Task.FromException<T>(new InvalidOperationException("The runtime stopped, or a tick aborted it: it runs no more in-tick work."));
            }
            if (_started)
            {
                return InTickWork.Enqueue(work, durability);
            }

            // Not started: run now, under the lock, so a racing Start either waits for this or came first (and the work queued).
            _inlineInTick = true;
            try
            {
                using var tx = Engine.CreateQuickTransaction(durability);
                var value = work(tx, -1);
                return tx.Commit() ? Task.FromResult(value) : Task.FromException<T>(new InvalidOperationException("In-tick work did not commit."));
            }
            catch (Exception e)
            {
                return Task.FromException<T>(e);
            }
            finally
            {
                _inlineInTick = false;
            }
        }
    }

    /// <summary>
    /// Reads the numbers an operator watches: tick percentiles against the target, overruns, the durability wait, per-system cost, entities per archetype,
    /// and the session figures when replication is running.
    /// </summary>
    /// <param name="windowTicks">
    /// How many recorded ticks to compute the percentiles over. <c>0</c> (the default) means one WALL second's worth at the current time scale —
    /// <c>BaseTickRate × TimeScale</c> ticks, and for unpaced the achieved rate (#1695) — which at scale 1 is the window the <c>STATS</c> wire block uses.
    /// (STATS is tick-counted, so away from scale 1 the two windows differ: a second of wall time is what an operator reading this means.) Clamped to what
    /// the ring still holds.
    /// </param>
    /// <returns>A snapshot. Never null; every figure is zero on an engine that has not ticked.</returns>
    /// <remarks>
    /// <para>
    /// <b>This is the read the <c>STATS</c> block could not be.</b> Those values are computed once a second inside the subscriptions runtime, held in a
    /// private array, and written into a game client's frame — so nothing else could see one of them, and an engine with replication off, or whose
    /// application declared no metrics, computed none at all. This reads the ring and the engine directly: it answers on any running engine, with or without
    /// replication, whatever the application declared.
    /// </para>
    /// <para>
    /// <b>Not for the tick path.</b> It allocates a snapshot and two arrays and walks the window. Call it from an HTTP endpoint, a CLI verb or a log timer,
    /// at human rate. It takes no lock and blocks no tick: the ring is a single-writer diagnostic structure, so a sample read while the driver is writing it
    /// may be torn, perturbing one sample in a percentile — the same trade the encoder makes, for the same reason.
    /// </para>
    /// </remarks>
    public RuntimeStatsSnapshot ReadStats(int windowTicks = 0)
    {
        var ring = Telemetry;
        var targetMs = Options.BaseTickRate > 0 ? 1000.0 / Options.BaseTickRate : 0.0;
        var window = windowTicks > 0 ? windowTicks : DefaultStatsWindowTicks();

        var newest = ring?.NewestTick ?? -1;
        if (ring == null || newest < 0)
        {
            // An engine that has not ticked has no percentiles, and saying so with zeros beats inventing a window over no samples. The archetype counts are
            // still real — they come from the engine, not the ring — so they are read anyway.
            return new RuntimeStatsSnapshot
            {
                Tick = newest,
                TargetTickMs = targetMs,
                // 1 rather than the default 0: a runtime that has not ticked is not modulating, and 0 is not a multiplier any tick ever runs under.
                TickMultiplier = 1,
                Archetypes = ReadArchetypeStats(),
                Realms = ReadRealmStats(),
                RealmPassSteps = ReadRealmPassSteps(_subscriptionsRuntime),
                RealmPolicyEvaluations = ReadPolicyEvaluations(),
                ReplicationPrologueMsTotal = _subscriptionsRuntime?.Frames?.PrologueTotal.Ms ?? 0.0,
                ReplicationPrologueTicks = _subscriptionsRuntime?.Frames?.PrologueTotal.Ticks ?? 0L,
                ReplicatedArchetypes = _subscriptionsRuntime?.Registry?.Archetypes?.Count ?? 0,
                SessionsClosed = ReadCloseCounts(_subscriptionsRuntime),
                FramesSkipped = ReadSkipCounts(_subscriptionsRuntime),
                FramePool = ReadFramePool(_subscriptionsRuntime),
                InTickQueueDepth = Volatile.Read(ref _inTickQueue)?.Count ?? 0,
                RunState = RunState,
                TimeScale = Scheduler.TimeScale,
                AchievedTimeScale = AchievedTimeScale,
                MissedTicks = Scheduler.MissedTicks,
            };
        }

        // One spelling of the clamp, shared with the STATS path, rather than two that have to agree. Re-reading `newest` from it also makes the pair
        // self-consistent: the tick driver can advance between the read above and this one, and a window whose ends came from different reads is not a window.
        // A false return needs `window < 1`, which the old form turned into a zero-tick window; keep that rather than inventing a different answer.
        var spanTicks = ring.TryGetRange(newest - window + 1, out var oldest, out newest) ? (int)(newest - oldest + 1) : 0;
        var durations = new double[spanTicks];
        var waits = new double[spanTicks];
        var systemSums = new double[Scheduler.AllSystemCount];
        var overruns = 0;
        var multiplier = 1;

        // How many ticks were actually READ, which is not the width of the range resolved above. The tick driver writes this ring concurrently, so a resolved
        // range is not a promise that every tick in it still exists when the loop reaches it: with `windowTicks` as wide as the ring — it is caller-supplied
        // and unbounded — `oldest` clamps exactly to OldestAvailableTick, and one tick recorded in between evicts it. GetTick would throw out of this public
        // method, failing an operator's stats call rather than returning a window one sample short, so both reads go through the Try peers and a tick that has
        // gone is skipped. That is the tearing this method's remarks already accept.
        //
        // Both reads are taken BEFORE anything is recorded, so a tick contributes to every figure or to none. Incrementing on the first and continuing on the
        // second would leave the per-system means dividing by a count that includes ticks whose metrics were never summed.
        var ticks = 0;
        for (var t = oldest; t <= newest; t++)
        {
            if (!ring.TryGetTick(t, out var tick) || !ring.TryGetSystemMetrics(t, out var systems))
            {
                continue;
            }

            durations[ticks] = tick.ActualDurationMs;
            waits[ticks] = tick.UowFlushMs;
            // The newest tick's, so it ends up holding the last one the loop sees. Published beside Overruns because that count is measured against the 1×
            // target and a modulated tick legitimately exceeds it — see RuntimeStatsSnapshot.Overruns.
            multiplier = tick.TickMultiplier;
            ticks++;
            if (targetMs > 0 && tick.ActualDurationMs > targetMs)
            {
                overruns++;
            }

            var upTo = Math.Min(systems.Length, systemSums.Length);
            for (var sys = 0; sys < upTo; sys++)
            {
                systemSums[sys] += systems[sys].DurationUs;
            }
        }

        var systemStats = new SystemStat[systemSums.Length];
        for (var sys = 0; sys < systemStats.Length; sys++)
        {
            var definition = Scheduler.Systems[sys];
            systemStats[sys] = new SystemStat(
                definition?.Name ?? string.Empty,
                ticks > 0 ? systemSums[sys] / ticks : 0.0,
                definition?.TickDivisor ?? 1,
                definition?.TickOffset ?? 0);
        }

        var subscriptions = _subscriptionsRuntime;
        return new RuntimeStatsSnapshot
        {
            Tick = newest,
            TicksInWindow = ticks,
            TargetTickMs = targetMs,
            // The same nearest-rank definition the STATS block uses, from the same helper, so the HTTP figure and the wire figure cannot drift apart on the
            // meaning of "p99" while both look plausible.
            TickP50Ms = TelemetryPercentile.NearestRank(durations, ticks, 0.50),
            TickP99Ms = TelemetryPercentile.NearestRank(durations, ticks, 0.99),
            Overruns = overruns,
            TickMultiplier = multiplier,
            DurabilityWaitP99Ms = TelemetryPercentile.NearestRank(waits, ticks, 0.99),
            Systems = systemStats,
            Archetypes = ReadArchetypeStats(),
            Realms = ReadRealmStats(),
            RealmPassSteps = ReadRealmPassSteps(subscriptions),
            RealmPolicyEvaluations = ReadPolicyEvaluations(),
            ReplicationPrologueMsTotal = subscriptions?.Frames?.PrologueTotal.Ms ?? 0.0,
            ReplicationPrologueTicks = subscriptions?.Frames?.PrologueTotal.Ticks ?? 0L,
            ReplicatedArchetypes = subscriptions?.Registry?.Archetypes?.Count ?? 0,
            Sessions = subscriptions?.Sessions?.OpenCount ?? 0,
            NetOutBytesTotal = subscriptions?.SendPump?.BytesSent ?? 0L,
            SessionsClosedSilent = subscriptions?.Frames?.SessionsClosedSilent ?? 0L,
            SessionsClosedLagging = subscriptions?.Frames?.SessionsClosedLagging ?? 0L,
            ReplicationTrackP99Ms = (_subscriptionsContext.Telemetry?.Percentile(newest, window, 0.99, new double[ticks]) ?? 0.0) / 1000.0,
            SessionsClosed = ReadCloseCounts(subscriptions),
            FramesSkipped = ReadSkipCounts(subscriptions),
            FramePool = ReadFramePool(subscriptions),
            OwedOverflows = subscriptions?.Frames?.OwedOverflows ?? 0L,
            OwedLosts = subscriptions?.Frames?.OwedLosts ?? 0L,
            OwedLargest = subscriptions?.Frames?.OwedLargest ?? 0,
            LogResets = ReadLogResets(subscriptions),
            InTickQueueDepth = Volatile.Read(ref _inTickQueue)?.Count ?? 0,
            RunState = RunState,
            TimeScale = Scheduler.TimeScale,
            AchievedTimeScale = AchievedTimeScale,
            MissedTicks = Scheduler.MissedTicks,
        };
    }

    /// <summary>
    /// <see cref="ReadStats"/>'s default window: one wall second of ticks at the current time scale (the achieved one when unpaced), within the ring.
    /// </summary>
    private int DefaultStatsWindowTicks()
    {
        var scale = Scheduler.TimeScale;
        if (double.IsPositiveInfinity(scale))
        {
            var achieved = AchievedTimeScale;
            scale = achieved > 0 ? achieved : 1;
        }

        var ticks = Math.Round(Options.BaseTickRate * scale, MidpointRounding.AwayFromZero);
        return (int)Math.Clamp(ticks, 1, Math.Max(1, Options.TelemetryRingCapacity));
    }

    /// <summary>
    /// The push log's RESETs — a gap it no longer covers, or one it cannot fold — summed over every served realm's replication, read as
    /// <see cref="ReadRealmStats"/> reads them: through <c>SnapshotFor</c>, off the tick, stale by a tick at most and never torn.
    /// </summary>
    private long ReadLogResets(SubscriptionsRuntime subscriptions)
    {
        var table = Engine?.RealmTable;
        var hub = subscriptions?.Hub;
        if (table == null || table.MaxRealms <= 1 || hub == null)
        {
            var push = subscriptions?.Push;
            return push == null ? 0L : System.Threading.Volatile.Read(ref push.LogTooOld) + System.Threading.Volatile.Read(ref push.LogAmbiguous);
        }

        var sum = 0L;
        foreach (var realm in table.Registered)
        {
            var replication = hub.SnapshotFor(realm.Id.Value);
            if (replication != null)
            {
                sum += System.Threading.Volatile.Read(ref replication.LogTooOld) + System.Threading.Volatile.Read(ref replication.LogAmbiguous);
            }
        }

        return sum;
    }

    /// <summary>The session table's cumulative closes per reason; zeros with no replication.</summary>
    private static SessionCloseCounts ReadCloseCounts(SubscriptionsRuntime subscriptions)
    {
        var t = subscriptions?.Sessions;
        return t == null
            ? default
            : new SessionCloseCounts(t.ClosesBy(SessionCloseReason.ClientLeft), t.ClosesBy(SessionCloseReason.Kicked), t.ClosesBy(SessionCloseReason.LinkLost),
                t.ClosesBy(SessionCloseReason.Lagging), t.ClosesBy(SessionCloseReason.Unacknowledged), t.ClosesBy(SessionCloseReason.ProtocolError),
                t.ClosesBy(SessionCloseReason.ServerShutdown), t.ClosesBy(SessionCloseReason.InternalError), t.ClosesBy(SessionCloseReason.Abusive));
    }

    /// <summary>The frame pool's budget and occupancy; <c>default</c> with no replication.</summary>
    private static FramePoolStats ReadFramePool(SubscriptionsRuntime subscriptions)
    {
        var pool = subscriptions?.Frames?.Pool;
        if (pool == null)
        {
            return default;
        }

        var blocks = new int[FramePool.SizeClassCount];
        var free = new int[FramePool.SizeClassCount];
        for (var c = 0; c < blocks.Length; c++)
        {
            blocks[c] = pool.BlocksInClass(c);
            free[c] = pool.FreeInClass(c);
        }

        return new FramePoolStats(pool.BudgetBytes, pool.CommittedBytes, pool.BlockCount, pool.RentedCount, pool.BudgetSkipCount, pool.SlabsReleasedCount, blocks,
            free);
    }

    /// <summary>The frame stage's cumulative skips per cause; zeros with no replication.</summary>
    private static FrameSkipCounts ReadSkipCounts(SubscriptionsRuntime subscriptions)
    {
        var f = subscriptions?.Frames;
        return f == null
            ? default
            : new FrameSkipCounts(f.SkipsBy(FrameSkipCause.Gated), f.SkipsBy(FrameSkipCause.Lagging), f.SkipsBy(FrameSkipCause.InFlightFull),
                f.SkipsBy(FrameSkipCause.Oversize), f.SkipsBy(FrameSkipCause.PoolRefused), f.SkipsBy(FrameSkipCause.OwedReset));
    }

    /// <summary>
    /// The hub's cumulative serial per-realm pass count, read with an acquire load.
    /// </summary>
    /// <remarks>
    /// <b>Volatile, although nothing is published alongside it.</b> This is the first counter of the hub's read from off the tick thread — its neighbours
    /// (<c>PrepareTicks</c>, <c>SlotsPushed</c>) are only ever read on the tick thread — so there is no established local convention to lean on, and the
    /// project's ordering rule asks for the acquire whenever a load crosses threads. It is a plain <c>mov</c> on x64 and one <c>ldar</c> on arm64, read at
    /// human rate.
    /// </remarks>
    private static long ReadRealmPassSteps(SubscriptionsRuntime subscriptions)
    {
        var hub = subscriptions?.Hub;
        return hub == null ? 0L : System.Threading.Volatile.Read(ref hub.RealmPassSteps);
    }

    /// <summary>The realm table's cumulative policy-evaluation count, read with an acquire load for the reason above.</summary>
    private long ReadPolicyEvaluations()
    {
        var table = Engine?.RealmTable;
        return table?.EvaluationCountVolatile ?? 0L;
    }

    /// <summary>
    /// One row per registered realm: what it is, what it is doing, and the replication work its sessions have been served.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The realm table is walked, not the hub's served list</b>, because the absence of a served realm is the fact worth reporting (see
    /// <see cref="RuntimeStatsSnapshot.Realms"/>). The table hands back one consistent snapshot — count and array in one reference — so a realm registered or
    /// removed while this runs makes the row list one longer or shorter, never torn.
    /// </para>
    /// <para>
    /// <b>Empty for a single-realm engine.</b> Every figure on the snapshot already describes that realm, and a one-row array saying the same thing again would
    /// invite a reader to add the two together. At scale this is O(registered realms) with a handful of loads each, off the tick, at human rate.
    /// </para>
    /// <para>
    /// <b>Read off the tick thread, and the staleness is accepted</b> — the same trade the rest of this snapshot makes and for the same reason (see
    /// <see cref="RuntimeStatsSnapshot"/>'s remarks on the telemetry ring). <b>Staleness is all that is accepted, though:</b> the hub's per-realm table is
    /// reached through <c>SnapshotFor</c> rather than <c>For</c>, because the latter reads its array field twice and the tick can replace that array between
    /// the two — a race that throws rather than returning an old number. A realm can appear or disappear between rows; no row can be torn. A figure one tick
    /// old is the right answer for a stats endpoint and the wrong price to pay a publication protocol on the tick path for.
    /// </para>
    /// <para>
    /// <b>The state read cannot throw.</b> <c>Realms.StateOf</c> raises for a realm that is not registered, and a realm removed between the snapshot and the
    /// read is exactly that — which would turn an operator's stats call into a 500 once a dungeon closed under it. The realm's own <c>Closing</c> flag is the
    /// answer in that case, and it is the last thing that was true of it.
    /// </para>
    /// </remarks>
    private RealmStat[] ReadRealmStats()
    {
        var table = Engine?.RealmTable;
        if (table == null || table.MaxRealms <= 1)
        {
            return [];
        }

        var hub = _subscriptionsRuntime?.Hub;
        var registered = table.Registered;
        var stats = new RealmStat[registered.Length];
        for (var i = 0; i < registered.Length; i++)
        {
            var realm = registered[i];
            var id = realm.Id.Value;
            var replication = hub?.SnapshotFor(id);
            stats[i] = new RealmStat(
                id,
                Engine.Realms.GenerationOf(realm.Id),
                realm.Config?.Replication?.Kind ?? string.Empty,
                realm.Closing ? RealmRunState.Closing : table.StateOfRow(id),
                replication != null,
                table.DivisorOf(id),

                // Clamped: SessionsHere is a subtraction of two counters the tick moves independently, so an off-tick read can land between them and see a
                // negative. A session count below zero is not a fact about any realm and would only ever be read as one.
                Math.Max(0, replication?.SessionsHere ?? 0),
                replication?.Enters ?? 0,
                replication?.Updates ?? 0,
                replication?.Leaves ?? 0,
                replication?.CellsDelivered ?? 0,
                replication?.Resets ?? 0,
                replication?.Events ?? 0);
        }

        return stats;
    }

    /// <summary>Live entity count per registered archetype, named. Read from the engine, so it is meaningful before the first tick.</summary>
    private ArchetypeStat[] ReadArchetypeStats()
    {
        var stats = new List<ArchetypeStat>();
        foreach (var meta in Engine.OwnArchetypes())
        {
            if (meta == null)
            {
                continue;
            }

            stats.Add(new ArchetypeStat(meta.Name, Engine.GetArchetypeEntityCount(meta.ArchetypeId)));
        }

        return stats.ToArray();
    }

    /// <summary>The scheduled systems' names, in schedule order — the labels of the built-in per-system metric the catalog declares.</summary>
    private string[] SystemNames()
    {
        var names = new string[Scheduler.AllSystemCount];
        for (var i = 0; i < names.Length; i++)
        {
            names[i] = Scheduler.Systems[i]?.Name;
        }

        return names;
    }

    /// <summary>
    /// Bind an ambient context onto every registered system deriving from <see cref="ChunkedCallbackSystem{TContext}"/>.
    /// Must be called after Configure (systems must already be registered) and before <see cref="Start"/>.
    /// </summary>
    public void RegisterContext<TContext>(TContext context) where TContext : class => Scheduler.RegisterContext(context);

    /// <summary>Test/diagnostic accessor for the adaptive fence cost model. Null when parallel fence is disabled.</summary>
    internal LiveFenceCostModel LiveFenceCost => _liveFenceCost;

    /// <summary>Test/diagnostic accessor for the four fence-phase exec systems (parallel fence only).</summary>
    internal FencePrepExecSystem FencePrepExec => _fencePrepExec;
    internal FenceMigrateExecSystem FenceMigrateExec => _fenceMigrateExec;
    internal FenceAabbRefreshExecSystem FenceAabbRefreshExec => _fenceAabbRefreshExec;
    internal FenceFinalizeExecSystem FenceFinalizeExec => _fenceFinalizeExec;
    internal FenceIndexMassUpdateExecSystem FenceIndexMassUpdateExec => _fenceIndexMassUpdateExec;
    internal FenceEntityMapUpdateExecSystem FenceEntityMapUpdateExec => _fenceEntityMapUpdateExec;

    /// <summary>
    /// Gracefully shuts down the runtime. Stops starting ticks and waits for the one in flight to finish — its systems, its fence, its flush — then stops the
    /// subscription server, fires <see cref="OnShutdown"/>, and stops the scheduler.
    /// </summary>
    /// <remarks>
    /// The wait is what makes the world read after this a fenced one. Without it a stop landing between a tick's systems and its fence left their writes
    /// committed and unfenced — moves the spatial index had not caught up with, realm changes not migrated — until a later fence or a reopen fixed them.
    /// Called on the tick thread (an <see cref="OnTickAborted"/> handler) it cannot wait for the tick it is part of; a tick that hangs past
    /// <see cref="ShutdownDrainTimeout"/> is logged and abandoned, as before.
    /// </remarks>
    public void Shutdown()
    {
        var outcome = Scheduler.StopTicksAndDrain(ShutdownDrainTimeout);
        if (outcome == DagScheduler.DrainOutcome.TimedOut)
        {
            LogShutdownDrainTimedOut(ShutdownDrainTimeout.TotalSeconds);
        }
        else if (outcome == DagScheduler.DrainOutcome.Drained)
        {
            UnnoteTicking();   // no tick runs any more: a write from any thread is legal again (#1651)
        }
        // Before OnShutdown: no tick is coming for a pending step, and a handler waiting on one would wait for the cancellation that follows it.
        Scheduler.CancelStepWaiters();
        CloseInTick(null);

        StopInternal(true);
    }

    /// <summary>How long <see cref="Shutdown"/> waits for the tick in flight. A tick is milliseconds; this only bounds a tick that hangs.</summary>
    private static readonly TimeSpan ShutdownDrainTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Stops the runtime **without** running the <see cref="OnShutdown"/> hook — the fatal path, for a host reacting to <see cref="OnTickAborted"/> (issue #567).
    /// </summary>
    /// <remarks>
    /// <see cref="OnShutdown"/> deliberately runs its handlers inside an <see cref="DurabilityMode.Immediate"/> transaction, which is the right thing for an
    /// orderly stop and the wrong thing after a fatal tick: the abort means the simulation is logically incomplete, so committing a final round of shutdown
    /// writes on top of it would persist state derived from a tick that never finished. Everything else — subscription server, profiler, scheduler — is
    /// torn down exactly as in <see cref="Shutdown"/>.
    /// <para>
    /// <b>This is not a quiescence point.</b> It stops new ticks and does not wait for the tick in flight, which <see cref="Shutdown"/> does when called off
    /// the tick thread. The expected caller is an <see cref="OnTickAborted"/> handler, which runs on the tick thread — so this typically returns into the very
    /// tick it is stopping, which then finishes and posts its accounting. Dispose the runtime when you need "nothing is running": <see cref="Dispose"/> joins
    /// the tick thread.
    /// </para>
    /// </remarks>
    public void FatalStop()
    {
        CloseInTick(LastTickOutcome.FailedSystemException);
        StopInternal(false);
    }

    private void StopInternal(bool runOnShutdown)
    {
        // Publish the final tick number to any in-flight capture before teardown starts (#614 D-5) — the trace header is patched after the scheduler is gone.
        ProfilerCaptureCounters.RecordRuntimeTick(CurrentTickNumber);

        // Begin the async CPU-sampler stop first so its (seconds-long) .nettrace transcode overlaps the rest of teardown.
        // No-op unless the profiler was self-wired by ProfilerBootstrap.TryStart.
        ProfilerBootstrap.BeginStop();

        // Whatever the handler or its Immediate commit throws (a dead WAL, for one), the scheduler stops: the exception surfaces after.
        try
        {
            // Execute OnShutdown callback with a dedicated transaction
            if (runOnShutdown && OnShutdown != null)
            {
                using var serial = DagThread.Serial();   // OnShutdown is a runtime serial point (#1651)
                using var tx = Engine.CreateQuickTransaction(DurabilityMode.Immediate);
                var ctx = new TickContext
                {
                    TickNumber = Scheduler.CurrentTickNumber,
                    WorldTick = Scheduler.CurrentWorldTick,
                    DeltaTime = 0f,
                    Transaction = tx,
                    CreateSideTransaction = _createSideTxDelegate,
                    Entities = PooledEntityList.Empty,
                    TierBudgetMetrics = _previousTickMetrics,
                    SpatialGrid = new SpatialGridAccessor(Engine?.Realm0Grid),
                    Subscriptions = _subscriptionsRuntime?.Commands,
                    CommandBuffer = _entityCommands,
                    // Runs on whichever thread called Shutdown()/FatalStop() — no worker slot belongs to it (#860).
                    WorkerId = TickContext.NonWorkerId,
                    ChunkCount = 1
                };
                OnShutdown.Invoke(ctx);
                tx.Commit();
            }
        }
        finally
        {
            Scheduler.Shutdown();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Nothing ticks past this line — the workers are joined and the timer thread is stopped — but the scheduler's resource node is still alive.
        Scheduler.Quiesce();
        UnnoteTicking();
        CloseInTick(null);

        // AFTER the tick has stopped, and for the same reason as the identity allocator below, only harder: the replication state hands the ECS a reference
        // the cluster-drain hook calls, and its directory holds raw pointers into the block pool's native slabs. Tearing it down while a tick could still reach
        // it is a use-after-free rather than a disposed-object exception. Shutdown() is not the place either — neither it nor FatalStop is a quiescence point.
        // BEFORE the scheduler's disposal (#1508): this latches the session table's gate, closes every link and quiesces the send pumps, and the scheduler's
        // disposal frees everything registered under it. The runtime's own blocks are out of that cascade's reach (SUB-38); this order is what keeps a block
        // some later change does register under the scheduler from being freed under a pump.
        try
        {
            _subscriptionsRuntime?.Dispose();
        }
        finally
        {
            // Whatever the subscriptions teardown threw (a cancellation callback faulting inside SendPump.Dispose, say), the scheduler's resources, the
            // identity allocator and the accessors below are still released.
            Scheduler.Dispose();
        }

        // AFTER the scheduler, not before. A tick already past the shutdown check keeps dispatching on the timer thread, and every tick ends by draining this
        // allocator's quarantine — so disposing it first opens a window where that drain runs against a disposed object. Scheduler.Dispose joins the workers
        // and stops the timer thread, so nothing can reach it once this line is passed. DrainQuarantine tolerates disposal as well, because belt and braces is
        // what the equivalent disposed-signal bug cost to learn the first time.
        _netIds?.Dispose();

        // Dispose per-system PTAs AFTER scheduler — workers must be fully stopped
        // before we flush their per-thread EntityAccessors' ChangeSets.
        for (var i = 0; i < _parallelAccessors.Length; i++)
        {
            _parallelAccessors[i]?.Dispose();
        }

        // A tick's UoW is disposed at its end; one a tick never reached (a FatalStop, a shutdown between its start and its end) still holds its registry
        // slot and change set. Nothing ticks past Quiesce, so it is released here.
        _currentUow?.Dispose();
        _currentUow = null;

        // The profiler is intentionally NOT finalized here. ProfilerBootstrap finalizes the trace from the engine
        // storage's Disposing event (ManagedPagedMMF, disposed after DatabaseEngine) — that runs deterministically on
        // every host AND after the engine's shutdown teardown, so those events still reach the trace. Stopping it here
        // would precede the engine teardown and drop it. Shutdown() above only pre-warms the async CPU-sampler stop.
    }

    // ═══════════════════════════════════════════════════════════════
    // Side-transaction factory
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Creates a side-transaction with the specified durability mode.
    /// The caller owns the returned Transaction and must Commit + Dispose it.
    /// Side-transactions are NOT visible to the current tick's main Transactions (snapshot isolation).
    /// </summary>
    /// <remarks>
    /// <b>Commit and dispose it before the system that created it returns</b> (rule <c>EW-01</c>). This is an ordinary transaction — it can write an indexed
    /// field and therefore mutate a B+Tree — and nothing joins it to the tick. Held past the system's epilogue and committed later, it can land while the tick
    /// fence is rewriting those same structures, which is the one path inside the runtime that can violate the fence's exclusivity. Per-system transactions
    /// carry no such risk: the runtime commits and disposes those itself.
    /// </remarks>
    public Transaction CreateSideTransaction(DurabilityMode durability = DurabilityMode.Immediate,
        CommitDiscipline discipline = CommitDiscipline.TickFence) => CreateSideTransactionInternal(durability, discipline);

    private Transaction CreateSideTransactionInternal(DurabilityMode durability, CommitDiscipline discipline)
    {
        var tx = Engine.CreateQuickTransaction(durability, discipline);
        tx.IsSideTransaction = true;   // Init bound it to the system run opening it (EW-01, #1651); outside any system it is unbound
        return tx;
    }

    // ═══════════════════════════════════════════════════════════════
    // #197: Change filter resolution
    // ═══════════════════════════════════════════════════════════════

    private void ResolveChangeFilters(DagScheduler scheduler)
    {
        for (var i = 0; i < scheduler.AllSystemCount; i++)
        {
            var sys = scheduler.Systems[i];

            // Resolve input View
            if (sys.InputFactory != null)
            {
                _systemViews[i] = sys.InputFactory();
                if (_systemViews[i] == null)
                {
                    throw new InvalidOperationException($"System '{sys.Name}': InputFactory returned null. The View must be created before the runtime starts.");
                }

                _systemViews[i].IsSystemInput = true;
                ThrowIfTierFiltersDisjoint(sys, _systemViews[i]);

                // Resolve the cluster state for parallel cluster dispatch from THIS system's own input view. It feeds ctx.ClusterIds /
                // ctx.StartClusterIndex / ctx.EndClusterIndex, the tier index and the checkerboard split, so binding the wrong archetype hands a system
                // another archetype's cluster ids — a page-index-out-of-range throw when the counts differ, or silent double/zero processing when they
                // happen to match. This previously scanned the global ArchetypeRegistry and took the FIRST cluster-eligible archetype, which is correct
                // only in a world with exactly one; every multi-archetype schema using parallel cluster-native systems was broken.
                // RT-1: bound for EVERY QuerySystem, not only parallel ones. The non-parallel path reads the same binding for its tier scope and its sleep
                // filter; unbound, a non-parallel tier system silently processed every entity of every tier, and with cellAmortize N did so with N× dt.
                if (sys.Type == SystemType.QuerySystem && Engine != null)
                {
                    var viewArchetypeId = _systemViews[i].QueriedArchetypeId;
                    foreach (var meta in Engine.OwnArchetypes())
                    {
                        // Same shape as before, with one difference that is the whole fix: match the view's archetype instead of taking the first
                        // cluster-eligible one found.
                        if (meta.ArchetypeId != viewArchetypeId || !meta.IsClusterEligible || meta.ArchetypeId >= Engine._archetypeStates.Length)
                        {
                            continue;
                        }

                        // #631: this used to also require `ActiveClusterCount > 0`, which reads a TRANSIENT condition to make a PERMANENT decision. This
                        // runs once, in the constructor; an application that builds its runtime before loading its data — the ordering every sample and
                        // every Workbench capture harness uses — leaves the system unbound for the rest of the session. It then silently falls back to
                        // materializing a per-entity id list from the view instead of taking cluster-RANGE dispatch, and the #327 touch rollup, whose
                        // first gate is exactly this id, can never emit a row.
                        //
                        // Dropping the count is safe because the code already tolerates a bound state whose count is zero: nothing un-binds a system whose
                        // archetype is later fully drained, so `ActiveClusterCount == 0` on a bound system was always reachable. Both dispatch paths read
                        // the count LIVE per tick (`PrepareFullNonVersioned` → 0 chunks → EmptyInput skip; `ExecuteChunkWithAccessor` → an empty range),
                        // so an archetype that is empty at construction and empty forever behaves exactly as before.
                        var es = Engine._archetypeStates[meta.ArchetypeId];
                        if (es?.ClusterState != null)
                        {
                            _systemClusterStates[i] = es.ClusterState;
                            _systemArchetypeIds[i] = meta.ArchetypeId;
                        }

                        break;
                    }
                }

                // Issue #231 BUG-3 fix: pre-create the per-archetype TierClusterIndex eagerly when ANY system on this archetype declares a tier filter.
                // Removes the racy lazy-init from OnParallelQueryPrepare. Single-threaded constructor context, so plain assignment is safe.
                if (sys.TierFilter != SimTier.All && _systemClusterStates[i] != null)
                {
                    _systemClusterStates[i].TierIndex ??= new TierClusterIndex();
                }
            }

            // A realm narrowing is a cluster selection: it needs a QuerySystem over a cluster archetype, and realm ids the engine can hold.
            if (sys.RealmMask != null)
            {
                if (_systemClusterStates[i] == null)
                {
                    throw new InvalidOperationException(
                        $"System '{sys.Name}' is narrowed to realms (InRealm/InRealms), which selects clusters: it must be a QuerySystem over a cluster archetype.");
                }

                var maxRealms = Engine?.RealmTable?.MaxRealms ?? 1;
                foreach (var realm in sys.Realms)
                {
                    if (realm.Value >= maxRealms)
                    {
                        throw new InvalidOperationException(
                            $"System '{sys.Name}' is narrowed to realm {realm.Value}, beyond the engine's {maxRealms} realm ids (ConfigureRealms).");
                    }
                }
            }

            // Resolve changeFilter component types → ComponentTable references
            if (sys.ChangeFilterTypes is { Length: > 0 })
            {
                var tables = new ComponentTable[sys.ChangeFilterTypes.Length];
                for (var j = 0; j < sys.ChangeFilterTypes.Length; j++)
                {
                    var ct = Engine.GetComponentTable(sys.ChangeFilterTypes[j]);
                    if (ct == null)
                    {
                        throw new InvalidOperationException(
                            $"System '{sys.Name}': ChangeFilter type '{sys.ChangeFilterTypes[j].Name}' is not a registered component type.");
                    }

                    if (ct.StorageMode == StorageMode.Versioned)
                    {
                        throw new InvalidOperationException(
                            $"System '{sys.Name}': ChangeFilter type '{sys.ChangeFilterTypes[j].Name}' uses Versioned storage mode, " +
                            "which does not support dirty tracking. ChangeFilter requires SingleVersion or Transient storage.");
                    }

                    tables[j] = ct;
                }

                _systemChangeFilterTables[i] = tables;

                // #841: the Added half of dirtySet ∪ Added. Shared by every change-filtered system on this view, filled at tick start by the pull refresh.
                // An incremental (WhereField) input view is never refreshed by the runtime — not for a plain system either (BIND-04 names a consumption
                // path that does not exist) — so its set stays empty and such a system sees neither spawns nor the view's own membership changes.
                var added = _systemViews[i].AddedThisTick ??= new HashMap<long>(16);

                // Build ReactiveSkip closure: returns true when the view gained no entity and no dirty entities exist for this system's change filter.
                // Uses PreviousTickHadDirtyEntities (reliable, works regardless of EntityPK overhead).
                var filterTables = tables;
                sys.ReactiveSkip = () =>
                {
                    if (added.Count > 0)
                    {
                        return false; // The view gained entities — don't skip
                    }

                    for (var t = 0; t < filterTables.Length; t++)
                    {
                        if (filterTables[t].PreviousTickHadDirtyEntities)
                        {
                            return false; // Dirty entities exist — don't skip
                        }
                    }

                    return true; // No dirty entities — skip
                };
            }

            // Pre-allocate consumed queue refs (zero allocation per tick)
            if (sys.ConsumesQueueIndices is { Length: > 0 })
            {
                var consumed = new EventQueueBase[sys.ConsumesQueueIndices.Length];
                for (var j = 0; j < sys.ConsumesQueueIndices.Length; j++)
                {
                    consumed[j] = scheduler.GetEventQueue(sys.ConsumesQueueIndices[j]);
                }

                _systemConsumedQueues[i] = consumed;

                // Extend ReactiveSkip: don't skip if any consumed queue has events
                var originalSkip = sys.ReactiveSkip;
                var queueRefs = consumed;
                sys.ReactiveSkip = () =>
                {
                    for (var q = 0; q < queueRefs.Length; q++)
                    {
                        if (!queueRefs[q].IsEmpty)
                        {
                            return false; // Events pending — don't skip
                        }
                    }

                    // No events — fall through to original skip check (dirty entities) or default skip
                    return originalSkip == null || originalSkip();
                };
            }
        }
    }

    /// <summary>
    /// Build the filtered entity set for a system with change filter: <c>dirtySet ∪ Added</c>.
    /// Iterates the raw dirty bitmap from the previous tick, reads entity PKs from chunk offset 0, and intersects with the View's entity set. OR logic
    /// across multiple changeFilter tables. The entities the view gained at this tick's refresh are added (<see cref="AddedForFilteredRun"/>): a spawn sets
    /// no dirty bit (DIRTY-01), so the dirty set alone never holds one (#841).
    /// Falls back to full View when PK resolution is unavailable (first tick, or SV without indexed fields).
    /// </summary>
    private PooledEntityList BuildFilteredEntitySet(int sysIdx)
    {
        var view = _systemViews[sysIdx];
        var filterTables = _systemChangeFilterTables[sysIdx];
        var added = AddedForFilteredRun(sysIdx, view);

        // Single-table fast path: skip intermediate collection, write directly to result array.
        // Most systems filter on a single component type — this eliminates HashSet allocation + copy.
        if (filterTables.Length == 1)
        {
            return BuildFilteredSingleTable(sysIdx, view, filterTables[0], added);
        }

        // Multi-table path: deduplicate across tables using cached HashMap<long> (zero alloc after first tick)
        var dirtyInView = _multiTableFilterSets[sysIdx] ??= new HashMap<long>();
        dirtyInView.Clear();

        for (var t = 0; t < filterTables.Length; t++)
        {
            if (!ScanDirtyBitmapIntoSet(sysIdx, view, filterTables[t], dirtyInView, out var fallback))
            {
                return fallback;
            }
        }

        if (added != null)
        {
            foreach (var pk in added)
            {
                dirtyInView.TryAdd(pk);
            }
        }

        if (dirtyInView.Count == 0)
        {
            return PooledEntityList.Empty;
        }

        var list = PooledEntityList.Rent(dirtyInView.Count);
        var span = list.AsSpan();
        var idx = 0;
        foreach (var pk in dirtyInView)
        {
            span[idx++] = EntityId.FromRaw(pk);
        }

        return list;
    }

    /// <summary>
    /// The Added half of this run's <c>dirtySet ∪ Added</c>: the entities the view gained at this tick's refresh (<see cref="ViewBase.AddedThisTick"/>),
    /// narrowed exactly as the dirty scans narrow a dirty entity — or null when none remains.
    /// </summary>
    /// <remarks>
    /// <para>The dirty scans (<see cref="ScanClusterDirtyEntities"/>, <see cref="ScanClusterDirtyEntitiesIntoSet"/>) deliver a dirty slot only when its
    /// cluster passes four per-cluster tests: in the run's tier when tier-filtered, not sleeping, not in a dormant realm, in the run's <c>InRealms</c> mask. A
    /// non-cluster table's entity is in realm 0 and only the realm test applies. An Added entity is delivered on the same terms, so a narrowed system sees a
    /// new entity exactly when it would see a write to it (DSEL-01) — an Added entity in a sleeping cluster is dropped, as a write there is.</para>
    /// <para>Cost: nothing when the view gained nothing. Otherwise one routing lookup per Added entity; the EntityMap is read only for an entity whose
    /// archetype has a narrowing in force, and the set is copied only when one does.</para>
    /// </remarks>
    private HashMap<long> AddedForFilteredRun(int sysIdx, ViewBase view)
    {
        var added = view.AddedThisTick;
        if (added is not { Count: > 0 })
        {
            return null;
        }

        var tier = EffectiveTier(sysIdx);
        var realmMask = Scheduler.Systems[sysIdx].RealmMask;
        var states = Engine._stateByRouting;
        var narrowed = false;
        foreach (var pk in added)
        {
            if (AddedNeedsClusterTest(states, EntityId.FromRaw(pk), tier, realmMask))
            {
                narrowed = true;
                break;
            }
        }

        if (!narrowed)
        {
            return added;
        }

        var kept = _narrowedAddedSets[sysIdx] ??= new HashMap<long>(16);
        kept.Clear();
        FilterAddedByCluster(added, kept, states, tier, realmMask);
        return kept.Count > 0 ? kept : null;
    }

    /// <summary>
    /// True when <paramref name="id"/> must be located to decide whether this run delivers it: its archetype has clusters and one of the per-cluster tests
    /// can reject. False when the answer is known from the archetype alone — then it is delivered unless it is a non-cluster entity outside the realm mask,
    /// which also counts as true here so that the filtering pass drops it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AddedNeedsClusterTest(ArchetypeEngineState[] states, EntityId id, SimTier tier, ulong[] realmMask)
    {
        var routing = id.ArchetypeId;
        var cs = routing < states.Length ? states[routing]?.ClusterState : null;
        if (cs == null)
        {
            return realmMask != null && !SystemDefinition.InMask(realmMask, RealmId.Default.Value);
        }

        return realmMask != null || (tier != SimTier.All && cs.TierIndex != null) || cs.SleepingClusterCount > 0 || cs.RealmDispatch is { Filtering: true };
    }

    /// <summary>Copies into <paramref name="kept"/> the entities of <paramref name="added"/> that pass the dirty scans' per-cluster tests (see
    /// <see cref="AddedForFilteredRun"/>).</summary>
    private unsafe void FilterAddedByCluster(HashMap<long> added, HashMap<long> kept, ArchetypeEngineState[] states, SimTier tier, ulong[] realmMask)
    {
        var record = stackalloc byte[ClusterEntityRecordAccessor.MaxRecordSize];
        using var guard = EpochGuard.Enter(Engine.EpochManager);
        ArchetypeEngineState open = null;
        var mapAccessor = default(ChunkAccessor<PersistentStore>);
        try
        {
            foreach (var pk in added)
            {
                var id = EntityId.FromRaw(pk);
                if (!AddedNeedsClusterTest(states, id, tier, realmMask))
                {
                    kept.TryAdd(pk);
                    continue;
                }

                var state = states[id.ArchetypeId];
                var cs = state?.ClusterState;
                if (cs == null || state.EntityMap == null)
                {
                    continue; // a non-cluster entity outside the realm mask
                }

                if (!ReferenceEquals(state, open))
                {
                    mapAccessor.Dispose();
                    mapAccessor = state.EntityMap.Segment.CreateChunkAccessor();
                    open = state;
                }

                if (!state.EntityMap.TryGet(id.EntityKey, record, ref mapAccessor) || !ClusterEntityRecordAccessor.GetHeader(record).IsAlive)
                {
                    continue; // destroyed since the refresh: nothing to deliver
                }

                if (ClusterPassesDispatchTests(cs, ClusterEntityRecordAccessor.GetClusterChunkId(record), tier, realmMask))
                {
                    kept.TryAdd(pk);
                }
            }
        }
        finally
        {
            mapAccessor.Dispose();
        }
    }

    /// <summary>The dirty scans' per-cluster tests, for one cluster: tier (when tier-filtered and the archetype has a tier index), sleep, dormant realm,
    /// realm mask.</summary>
    private static bool ClusterPassesDispatchTests(ArchetypeClusterState cs, int chunkId, SimTier tier, ulong[] realmMask)
    {
        if (tier != SimTier.All && cs.TierIndex != null && !ClusterInTier(cs, chunkId, tier))
        {
            return false;
        }

        var sleepStates = cs.SleepStates;
        if (sleepStates != null && (uint)chunkId < (uint)sleepStates.Length && sleepStates[chunkId] == ClusterSleepState.Sleeping)
        {
            return false;
        }

        if (cs.RealmDispatch is { Filtering: true } dormant && dormant.IsExcluded(chunkId))
        {
            return false;
        }

        return realmMask == null || SystemDefinition.InMask(realmMask, RealmOfCluster(cs, chunkId));
    }

    /// <summary>
    /// Whether <paramref name="chunkId"/> is in one of <paramref name="tier"/>'s lists — the test <see cref="TierClusterIndex.Rebuild"/> applies: the cluster's
    /// cell, in the cluster's own realm's grid, carries a tier bit of <paramref name="tier"/>.
    /// </summary>
    private static bool ClusterInTier(ArchetypeClusterState cs, int chunkId, SimTier tier)
    {
        var cellMap = cs.ClusterCellMap;
        if (cellMap == null || (uint)chunkId >= (uint)cellMap.Length)
        {
            return false;
        }

        var cellKey = cellMap[chunkId];
        var realms = cs.RealmSpatial;
        var realm = RealmOfCluster(cs, chunkId);
        var grid = cellKey < 0 || realms == null || realm >= realms.Length ? null : realms[realm]?.Grid;
        return grid != null && (grid.GetCell(cellKey).Tier & (byte)tier) != 0;
    }

    /// <summary>
    /// Single-table fast path: <paramref name="added"/>, then dirty bitmap → View intersection → result array, minus <paramref name="added"/>.
    /// No intermediate collection: one table holds no duplicates, and the only overlap with <paramref name="added"/> — a spawn written later in its own
    /// tick — is skipped by the scans.
    /// Includes cluster entity scanning (Phase 4a): reads PreviousTickDirtySnapshot from each cluster archetype that references this table.
    /// </summary>
    private unsafe PooledEntityList BuildFilteredSingleTable(int sysIdx, ViewBase view, ComponentTable table, HashMap<long> added)
    {
        if (!table.PreviousTickHadDirtyEntities)
        {
            return added == null ? PooledEntityList.Empty : BuildAddedEntityList(added);
        }

        var bitmap = table.PreviousTickDirtyBitmap;
        if (bitmap == null || table.IndexedFieldInfos == null || table.IndexedFieldInfos.Length == 0)
        {
            // The whole view, which holds every Added entity.
            return BuildFullViewEntitySet(sysIdx);
        }

        // Upper bound: view.Count (Added and dirty ∩ view are disjoint subsets of the view). Avoids separate cluster estimate scan.
        var list = PooledEntityList.Rent(view.Count);
        var span = list.AsSpan();
        int count = 0;
        if (added != null)
        {
            // Added ⊆ view: both come from this tick's refresh, and a pull view is frozen until the next one (#718).
            Debug.Assert(added.Count <= view.Count, "#841: the Added set outgrew the view it was taken from");
            foreach (var pk in added)
            {
                span[count++] = EntityId.FromRaw(pk);
            }
        }

        // Non-cluster path: scan ComponentTable dirty bitmap. Those entities are in realm 0.
        var realmMask = Scheduler.Systems[sysIdx].RealmMask;
        if (bitmap.Length > 0 && SystemDefinition.InMask(realmMask, RealmId.Default.Value))
        {
            var accessor = table.ComponentSegment.CreateChunkAccessor();
            try
            {
                for (var wordIdx = 0; wordIdx < bitmap.Length; wordIdx++)
                {
                    var word = bitmap[wordIdx];
                    while (word != 0)
                    {
                        var bit = BitOperations.TrailingZeroCount((ulong)word);
                        var chunkId = wordIdx * 64 + bit;
                        word &= word - 1;

                        if (table.IsChunkDestroyed(chunkId))
                        {
                            continue;
                        }

                        var entityPK = *(long*)accessor.GetChunkAddress(chunkId);
                        if (view.Contains(entityPK) && (added == null || !added.Contains(entityPK)))
                        {
                            span[count++] = EntityId.FromRaw(entityPK);
                        }
                    }
                }
            }
            finally
            {
                accessor.Dispose();
            }
        }

        // Cluster path (Phase 4a): scan cluster dirty bitmaps for archetypes referencing this table.
        // Issue #231: tier-filtered systems scope the scan to the tier's clusters (Q9) instead of walking the full snapshot bitmap.
        var sys = Scheduler.Systems[sysIdx];
        var effectiveTier = (SimTier)((byte)sys.TierFilter & (byte)view.TierFilter);
        count = ScanClusterDirtyEntities(table, view, effectiveTier, span, count, realmMask, added);

        if (count == 0)
        {
            list.Return();
            return PooledEntityList.Empty;
        }

        return new PooledEntityList(list.BackingArray, count);
    }

    /// <summary>A change filter's set on a tick nothing was written: the entities the view gained, alone (#841).</summary>
    private static PooledEntityList BuildAddedEntityList(HashMap<long> added)
    {
        var list = PooledEntityList.Rent(added.Count);
        var span = list.AsSpan();
        var idx = 0;
        foreach (var pk in added)
        {
            span[idx++] = EntityId.FromRaw(pk);
        }

        return list;
    }

    /// <summary>
    /// Scan cluster dirty bitmaps for all archetypes referencing the given table, adding matching entities to the result span.
    /// Uses direct array loop over <see cref="ArchetypeRegistry"/> (no yield-return allocation).
    /// When <paramref name="effectiveTier"/> is non-<see cref="SimTier.All"/> and the archetype has a configured spatial grid, the scan walks only the
    /// tier's clusters (issue #231 Q9). Entities in <paramref name="exclude"/> (already in the span) are skipped. Returns the updated count.
    /// </summary>
    private unsafe int ScanClusterDirtyEntities(ComponentTable table, ViewBase view, SimTier effectiveTier, Span<EntityId> span, int count,
        ulong[] realmMask, HashMap<long> exclude)
    {
        int maxArchId = Math.Min(ArchetypeRegistry.MaxArchetypeId, Engine._archetypeStates.Length - 1);
        bool tierFiltered = effectiveTier != SimTier.All && Engine.PrimaryGrid != null;

        for (int archId = 0; archId <= maxArchId; archId++)
        {
            var es = Engine._archetypeStates[archId];
            var cs = es?.ClusterState;
            if (cs?.PreviousTickDirtySnapshot == null)
            {
                continue;
            }

            if (!ArchetypeReferencesTable(es, table))
            {
                continue;
            }

            var snapshot = cs.PreviousTickDirtySnapshot;
            var clusterAccessor = cs.ClusterSegment.CreateChunkAccessor();
            try
            {
                if (tierFiltered && cs.TierIndex != null)
                {
                    // Tier-scoped path: the archetype has a TierIndex (pre-created in ResolveChangeFilters and rebuilt at TickStart).
                    // Scan only the tier's clusters.
                    var tierClusters = cs.TierIndex.GetClustersArray(effectiveTier, out int tierCount);
                    var sleepStates = cs.SleepStates; // Issue #233: may be null for non-spatial secondary archetypes
                    for (int i = 0; i < tierCount; i++)
                    {
                        int chunkId = tierClusters[i];
                        // Issue #233: skip sleeping clusters in the dirty scan
                        if (sleepStates != null && chunkId < sleepStates.Length && sleepStates[chunkId] == ClusterSleepState.Sleeping)
                        {
                            continue;
                        }

                        // InRealms: a narrowed change filter sees its realms' changes only.
                        if (realmMask != null && !SystemDefinition.InMask(realmMask, RealmOfCluster(cs, chunkId)))
                        {
                            continue;
                        }
                        if (chunkId >= snapshot.Length)
                        {
                            continue;
                        }
                        long word = snapshot[chunkId];
                        if (word == 0)
                        {
                            continue;
                        }
                        byte* clusterBase = clusterAccessor.GetChunkAddress(chunkId);
                        while (word != 0)
                        {
                            int bit = BitOperations.TrailingZeroCount((ulong)word);
                            word &= word - 1;
                            long entityPK = *(long*)(clusterBase + cs.Layout.EntityIdsOffset + bit * 8);
                            if (view.Contains(entityPK) && (exclude == null || !exclude.Contains(entityPK)))
                            {
                                span[count++] = EntityId.FromRaw(entityPK);
                            }
                        }
                    }
                }
                else
                {
                    // RT-1: sleeping clusters are skipped on this branch too, as on the tier branch above (issue #233) and on every other dispatch path.
                    var sleepStates = cs.SleepingClusterCount > 0 ? cs.SleepStates : null;
                    // Realms D1: and so are the clusters of dormant realms — a change made there is DROPPED for change-filtered systems, not deferred:
                    // the snapshot is per tick, and a wake does not replay it (a dormant realm's systems do not run; its changes are its own business).
                    var dormant = cs.RealmDispatch is { Filtering: true } dispatch ? dispatch : null;
                    for (int wordIdx = 0; wordIdx < snapshot.Length; wordIdx++)
                    {
                        long word = snapshot[wordIdx];
                        if (word == 0 || (sleepStates != null && wordIdx < sleepStates.Length && sleepStates[wordIdx] == ClusterSleepState.Sleeping)
                            || (dormant != null && dormant.IsExcluded(wordIdx))
                        || (realmMask != null && !SystemDefinition.InMask(realmMask, RealmOfCluster(cs, wordIdx))))
                        {
                            continue;
                        }

                        byte* clusterBase = clusterAccessor.GetChunkAddress(wordIdx);
                        while (word != 0)
                        {
                            int bit = BitOperations.TrailingZeroCount((ulong)word);
                            word &= word - 1;

                            long entityPK = *(long*)(clusterBase + cs.Layout.EntityIdsOffset + bit * 8);
                            if (view.Contains(entityPK) && (exclude == null || !exclude.Contains(entityPK)))
                            {
                                span[count++] = EntityId.FromRaw(entityPK);
                            }
                        }
                    }
                }
            }
            finally
            {
                clusterAccessor.Dispose();
            }
        }

        return count;
    }

    /// <summary>
    /// Scan a single table's dirty bitmap and add matching entities to the dedup set.
    /// Returns false if a fallback is needed (first tick, no indexed fields).
    /// </summary>
    private unsafe bool ScanDirtyBitmapIntoSet(int sysIdx, ViewBase view, ComponentTable table, HashMap<long> dirtyInView, out PooledEntityList fallback)
    {
        fallback = default;

        if (!table.PreviousTickHadDirtyEntities)
        {
            return true;
        }

        var bitmap = table.PreviousTickDirtyBitmap;
        if (bitmap == null || table.IndexedFieldInfos == null || table.IndexedFieldInfos.Length == 0)
        {
            fallback = BuildFullViewEntitySet(sysIdx);
            return false;
        }

        // Non-cluster path: those entities are in realm 0.
        var realmMask = Scheduler.Systems[sysIdx].RealmMask;
        var accessor = table.ComponentSegment.CreateChunkAccessor();
        try
        {
            for (var wordIdx = 0; wordIdx < (SystemDefinition.InMask(realmMask, RealmId.Default.Value) ? bitmap.Length : 0); wordIdx++)
            {
                var word = bitmap[wordIdx];
                while (word != 0)
                {
                    var bit = BitOperations.TrailingZeroCount((ulong)word);
                    var chunkId = wordIdx * 64 + bit;
                    word &= word - 1;

                    if (table.IsChunkDestroyed(chunkId))
                    {
                        continue;
                    }

                    var entityPK = *(long*)accessor.GetChunkAddress(chunkId);
                    if (view.Contains(entityPK))
                    {
                        dirtyInView.TryAdd(entityPK);
                    }
                }
            }
        }
        finally
        {
            accessor.Dispose();
        }

        // Cluster path (Phase 4a): scan cluster dirty bitmaps for archetypes referencing this table
        ScanClusterDirtyEntitiesIntoSet(table, view, dirtyInView, realmMask);

        return true;
    }

    /// <summary>
    /// Scan cluster dirty bitmaps for all archetypes referencing the given table, adding matching entities to the dedup set.
    /// Multi-table variant that adds to HashMap instead of Span.
    /// </summary>
    private unsafe void ScanClusterDirtyEntitiesIntoSet(ComponentTable table, ViewBase view, HashMap<long> dirtyInView, ulong[] realmMask)
    {
        int maxArchId = Math.Min(ArchetypeRegistry.MaxArchetypeId, Engine._archetypeStates.Length - 1);
        for (int archId = 0; archId <= maxArchId; archId++)
        {
            var es = Engine._archetypeStates[archId];
            var cs = es?.ClusterState;
            if (cs?.PreviousTickDirtySnapshot == null)
            {
                continue;
            }

            if (!ArchetypeReferencesTable(es, table))
            {
                continue;
            }

            var snapshot = cs.PreviousTickDirtySnapshot;
            var clusterAccessor = cs.ClusterSegment.CreateChunkAccessor();
            try
            {
                // RT-1: sleeping clusters are skipped, as on every other dispatch path (issue #233) — and, Realms D1, those of dormant realms.
                var sleepStates = cs.SleepingClusterCount > 0 ? cs.SleepStates : null;
                var dormant = cs.RealmDispatch is { Filtering: true } dispatch ? dispatch : null;
                for (int wordIdx = 0; wordIdx < snapshot.Length; wordIdx++)
                {
                    long word = snapshot[wordIdx];
                    if (word == 0 || (sleepStates != null && wordIdx < sleepStates.Length && sleepStates[wordIdx] == ClusterSleepState.Sleeping)
                        || (dormant != null && dormant.IsExcluded(wordIdx))
                        || (realmMask != null && !SystemDefinition.InMask(realmMask, RealmOfCluster(cs, wordIdx))))
                    {
                        continue;
                    }

                    byte* clusterBase = clusterAccessor.GetChunkAddress(wordIdx);
                    while (word != 0)
                    {
                        int bit = BitOperations.TrailingZeroCount((ulong)word);
                        word &= word - 1;

                        long entityPK = *(long*)(clusterBase + cs.Layout.EntityIdsOffset + bit * 8);
                        if (view.Contains(entityPK))
                        {
                            dirtyInView.TryAdd(entityPK);
                        }
                    }
                }
            }
            finally
            {
                clusterAccessor.Dispose();
            }
        }
    }

    /// <summary>
    /// Check whether an archetype's component slots include the given ComponentTable.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ArchetypeReferencesTable(ArchetypeEngineState es, ComponentTable table)
    {
        for (int slot = 0; slot < es.SlotToComponentTable.Length; slot++)
        {
            if (es.SlotToComponentTable[slot] == table)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Build entity set from full View (no change filter — all entities). When the system has a tier filter or the view itself has one (issue #231),
    /// the materialization is scoped to the tier's clusters instead of walking the view's full HashMap. The effective tier is the bit-AND of the system filter
    /// and the view filter.
    /// </summary>
    private PooledEntityList BuildFullViewEntitySet(int sysIdx)
    {
        var view = _systemViews[sysIdx];
        if (view.Count == 0)
        {
            return PooledEntityList.Empty;
        }

        // RT-1: materialize exactly what this run dispatches — the selection its entry point made (OnSystemStartInternal, or the parallel Prepare, whose
        // checkerboard half it is) — never a selection of its own: a second one would rewrite the buffer the dispatch already handed out, and could rebuild
        // the tier index from a worker (TI-01). No selection: the whole view.
        if (_systemTierClusterIds[sysIdx] != null)
        {
            var sys = Scheduler.Systems[sysIdx];
            var cs = _systemClusterStates[sysIdx];
            return BuildClusterScopedEntityList(cs, _dispatchClusterIds[sysIdx], _dispatchClusterCount[sysIdx], view,
                WithDescendants(sys, cs, EffectiveTier(sysIdx)), sysIdx);
        }

        var list = PooledEntityList.Rent(view.Count);
        var span = list.AsSpan();
        var idx = 0;
        // Iterate the internal HashMap directly: ViewBase.GetEnumerator() is internal, so foreach over `view` would/ bind to the explicit IEnumerable<long>
        // interface and box the enumerator. EntityIdsInternal exposes the value-type HashMap<long>.Enumerator (warning CS0279 — no boxing).
        foreach (var pk in view.EntityIdsInternal)
        {
            span[idx++] = EntityId.FromRaw(pk);
        }

        return list;
    }

    /// <summary>
    /// The view's entities of the bound archetype's descendants, walked through each descendant's own clusters so the realm narrowing of this run applies
    /// to them too: clusters of non-runnable realms skipped, those of divided realms kept only on this run's stride. A descendant without realm state is
    /// appended from the view unfiltered, as before.
    /// </summary>
    private unsafe void AppendRealmScopedDescendants(ArchetypeClusterState parent, ViewBase view, Span<EntityId> span, ref int count, int sysIdx)
    {
        var realms = Engine.RealmTable;
        var strided = _systemStrided[sysIdx];
        var run = _systemStrideRun[sysIdx];
        var realmMask = Scheduler.Systems[sysIdx].RealmMask;
        var subtree = ArchetypeRegistry.GetMetadata((ushort)parent.ArchetypeId)?.SubtreeArchetypeIds;
        if (subtree == null)
        {
            return;
        }

        using var guard = EpochGuard.Enter(Engine.EpochManager);
        foreach (var archetypeId in subtree)
        {
            if (archetypeId == parent.ArchetypeId)
            {
                continue;
            }

            var cs = archetypeId < Engine._archetypeStates.Length ? Engine._archetypeStates[archetypeId]?.ClusterState : null;
            var map = cs?.ClusterRealmMap;
            if (cs?.ClusterSegment == null || map == null || realms == null)
            {
                // No realm state: the archetype's entities are in realm 0.
                if (!SystemDefinition.InMask(realmMask, RealmId.Default.Value))
                {
                    continue;
                }

                foreach (var pk in view.EntityIdsInternal)
                {
                    if (EntityId.FromRaw(pk).ArchetypeId == archetypeId)
                    {
                        span[count++] = EntityId.FromRaw(pk);
                    }
                }

                continue;
            }

            var accessor = cs.ClusterSegment.CreateChunkAccessor();
            try
            {
                var active = cs.ReadActiveClusterList(out var activeCount);
                for (var i = 0; i < activeCount; i++)
                {
                    var chunkId = active[i];
                    var realm = chunkId < map.Length ? map[chunkId] : (ushort)0;
                    if (!realms.IsRunnable(realm) || !SystemDefinition.InMask(realmMask, realm))
                    {
                        continue;
                    }

                    var divisor = (uint)realms.DivisorOf(realm);
                    if (strided && divisor > 1 && (run + (ulong)RealmTable.PhaseOf(realm) + (ulong)chunkId) % divisor != 0)
                    {
                        continue;
                    }

                    var clusterBase = accessor.GetChunkAddress(chunkId);
                    for (var bits = *(ulong*)clusterBase; bits != 0; bits &= bits - 1)
                    {
                        var pk = *(long*)(clusterBase + cs.Layout.EntityIdsOffset + (BitOperations.TrailingZeroCount(bits) * 8));
                        if (view.Contains(pk))
                        {
                            span[count++] = EntityId.FromRaw(pk);
                        }
                    }
                }
            }
            finally
            {
                accessor.Dispose();
            }
        }
    }

    /// <summary>
    /// True when a materialized selection must also carry the view's entities of other archetypes than the bound one. A view over an archetype with
    /// descendants holds their entities too, but the selection walks only the bound archetype's clusters. Carried — unfiltered, as before RT-1 — only when
    /// the selection is a sleep filter alone: a tier or checkerboard selection never included them (the bound archetype's grid cells decide both).
    /// </summary>
    private static bool WithDescendants(SystemDefinition sys, ArchetypeClusterState cs, SimTier tier) =>
        tier == SimTier.All && !sys.IsCheckerboard && ArchetypeRegistry.GetMetadata((ushort)cs.ArchetypeId)?.SubtreeArchetypeIds is { Length: > 1 };

    /// <summary>
    /// Materialize the entities of the selected clusters (issue #231 Q9 pattern, RT-1): each cluster's occupancy bitmap is decoded via TZCNT to emit entity
    /// ids in cluster order, kept when the view holds them. Cost is proportional to the selected clusters' entities, not to the view. With
    /// <paramref name="withDescendants"/> the view's entities of other archetypes follow (see <see cref="WithDescendants"/>).
    /// </summary>
    private PooledEntityList BuildClusterScopedEntityList(ArchetypeClusterState cs, int[] clusterIds, int clusterCount, ViewBase view, bool withDescendants,
        int sysIdx)
    {
        var extra = 0;
        if (withDescendants)
        {
            foreach (var pk in view.EntityIdsInternal)
            {
                if (EntityId.FromRaw(pk).ArchetypeId != cs.ArchetypeId)
                {
                    extra++;
                }
            }
        }

        if (clusterCount == 0 && extra == 0)
        {
            return PooledEntityList.Empty;
        }

        // Support pure-Transient archetypes (ClusterSegment == null) by falling back to TransientSegment.
        // Layout.EntityIdsOffset is the same in both stores — chunk ids are synchronized via lockstep allocation.
        PooledEntityList list;
        int count;
        if (cs.ClusterSegment != null)
        {
            list = BuildTierScopedEntityListPersistent(cs, view, clusterIds, clusterCount, extra, out count);
        }
        else if (cs.TransientSegment != null)
        {
            list = BuildTierScopedEntityListTransient(cs, view, clusterIds, clusterCount, extra, out count);
        }
        else
        {
            list = extra > 0 ? PooledEntityList.Rent(extra) : PooledEntityList.Empty;
            count = 0;
        }

        if (extra > 0)
        {
            var span = list.AsSpan();
            if (_systemRealmNarrowed[sysIdx])
            {
                // Realm narrowing applied to the bound archetype: descendants get the same — their clusters in dormant realms left out, those of divided
                // realms strided on the same run key (review #4: appended unfiltered they bypassed RLM-04 and RLM-05).
                AppendRealmScopedDescendants(cs, view, span, ref count, sysIdx);
            }
            else
            {
                foreach (var pk in view.EntityIdsInternal)
                {
                    if (EntityId.FromRaw(pk).ArchetypeId != cs.ArchetypeId)
                    {
                        span[count++] = EntityId.FromRaw(pk);
                    }
                }
            }
        }

        if (count == 0)
        {
            list.Return();
            return PooledEntityList.Empty;
        }

        return new PooledEntityList(list.BackingArray, count);
    }

    private unsafe PooledEntityList BuildTierScopedEntityListPersistent(ArchetypeClusterState cs, ViewBase view, int[] tierClusters, int tierCount, int extra,
        out int count)
    {
        // ChunkAccessor construction asserts an epoch scope is active. The Versioned tier path (PrepareVersionedFallback → BuildFullViewEntitySet → here) runs
        // from the scheduler thread without an outer scope, so we enter one explicitly. The non-Versioned change-filter path piggybacks on the outer EpochGuard
        // set up by the existing scheduler infrastructure, but we keep our own to be safe. EpochGuard supports nesting (only the outermost scope advances the
        // global epoch). Always enter to keep semantics simple — the cost is one atomic increment/decrement when already inside a scope.
        using var guard = EpochGuard.Enter(Engine.EpochManager);
        var accessor = cs.ClusterSegment.CreateChunkAccessor();
        try
        {
            // Pre-count via popcount of OccupancyBits. Avoids (tierCount × ClusterSize) over-rent for sparse clusters.
            // The first pass touches header words sequentially — L1/L2-hot for the second pass.
            int exactCount = 0;
            for (int i = 0; i < tierCount; i++)
            {
                byte* clusterBase = accessor.GetChunkAddress(tierClusters[i]);
                exactCount += BitOperations.PopCount(*(ulong*)clusterBase);
            }
            count = 0;
            if (exactCount + extra == 0)
            {
                return PooledEntityList.Empty;
            }

            // Returned rented, not trimmed: the caller appends up to `extra` more and trims (BuildClusterScopedEntityList).
            var list = PooledEntityList.Rent(exactCount + extra);
            var span = list.AsSpan();
            for (int i = 0; i < tierCount; i++)
            {
                byte* clusterBase = accessor.GetChunkAddress(tierClusters[i]);
                ulong bits = *(ulong*)clusterBase;
                while (bits != 0)
                {
                    int slot = BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    long pk = *(long*)(clusterBase + cs.Layout.EntityIdsOffset + slot * 8);
                    if (view.Contains(pk))
                    {
                        span[count++] = EntityId.FromRaw(pk);
                    }
                }
            }

            return list;
        }
        finally
        {
            accessor.Dispose();
        }
    }

    private unsafe PooledEntityList BuildTierScopedEntityListTransient(ArchetypeClusterState cs, ViewBase view, int[] tierClusters, int tierCount, int extra,
        out int count)
    {
        // EpochGuard supports nesting (only the outermost scope advances the global epoch). Always enter to keep semantics simple — the cost is one atomic
        // increment/decrement when already inside a scope.
        using var guard = EpochGuard.Enter(Engine.EpochManager);
        var accessor = cs.TransientSegment.CreateChunkAccessor();
        try
        {
            int exactCount = 0;
            for (int i = 0; i < tierCount; i++)
            {
                byte* clusterBase = accessor.GetChunkAddress(tierClusters[i]);
                exactCount += BitOperations.PopCount(*(ulong*)clusterBase);
            }
            count = 0;
            if (exactCount + extra == 0)
            {
                return PooledEntityList.Empty;
            }

            // Returned rented, not trimmed: the caller appends up to `extra` more and trims (BuildClusterScopedEntityList).
            var list = PooledEntityList.Rent(exactCount + extra);
            var span = list.AsSpan();
            for (int i = 0; i < tierCount; i++)
            {
                byte* clusterBase = accessor.GetChunkAddress(tierClusters[i]);
                ulong bits = *(ulong*)clusterBase;
                while (bits != 0)
                {
                    int slot = BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    long pk = *(long*)(clusterBase + cs.Layout.EntityIdsOffset + slot * 8);
                    if (view.Contains(pk))
                    {
                        span[count++] = EntityId.FromRaw(pk);
                    }
                }
            }

            return list;
        }
        finally
        {
            accessor.Dispose();
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // Parallel QuerySystem callbacks (called by DagScheduler)
    //
    // Four dispatch paths based on (WritesVersioned × HasChangeFilter):
    //   Path 1: Full, Non-Versioned  — O(1) prepare, PTA + PartitionEntityView (zero-copy)
    //   Path 2: Filtered, Non-Versioned — O(dirty) prepare, PTA + PooledEntitySlice
    //   Path 3: Full, Versioned (fallback) — O(N) prepare, per-chunk Transaction
    //   Path 4: Filtered, Versioned (fallback) — O(dirty) prepare, per-chunk Transaction
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// The tier a system runs over: its own filter AND its input view's (<see cref="ViewBase.TierFilter"/>, a materialization scope). A tier is a
    /// property of grid cells, so without a grid it is not applied — on every path alike. A disjoint pair yields <see cref="SimTier.None"/> (nothing
    /// dispatched): it is refused at construction (<see cref="ThrowIfTierFiltersDisjoint"/>), and the dispatch path, which must not throw, only meets it
    /// when a view's <c>WithTier</c> changed afterwards.
    /// </summary>
    private SimTier EffectiveTier(int sysIdx)
    {
        var sys = Scheduler.Systems[sysIdx];
        var view = _systemViews[sysIdx];
        var tier = view == null ? sys.TierFilter : (SimTier)((byte)sys.TierFilter & (byte)view.TierFilter);
        return Engine?.PrimaryGrid == null ? SimTier.All : tier;
    }

    /// <summary>
    /// Refuses a system tier filter and a view tier filter that are mutually exclusive (e.g. system Tier0, view <c>WithTier(Tier1)</c>): their AND is
    /// <see cref="SimTier.None"/>, which would silently dispatch zero entities.
    /// </summary>
    private static void ThrowIfTierFiltersDisjoint(SystemDefinition sys, ViewBase view)
    {
        if (view == null || sys.TierFilter == SimTier.None || view.TierFilter == SimTier.None
            || ((byte)sys.TierFilter & (byte)view.TierFilter) != 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"System '{sys.Name}': system tier filter '{sys.TierFilter}' and view tier filter '{view.TierFilter}' have no overlap. " +
            "Their intersection is SimTier.None, which would dispatch zero entities. Make the filters compatible " +
            "(e.g. system Tier0 + view Near, where view's tier set is a superset of the system's).");
    }

    /// <summary>
    /// RT-1 — the one cluster selection every QuerySystem path dispatches from: the clusters of <paramref name="tier"/> (the archetype's whole active
    /// list for <see cref="SimTier.All"/>), strided to this run's <c>cellAmortize</c> bucket, minus sleeping clusters.
    /// </summary>
    /// <returns>
    /// The selected chunk ids (the first <paramref name="count"/> entries), or null when nothing narrows the system: it then covers its whole view, which
    /// is the zero-copy path and the only one taken when no tier, no amortization and no sleeping cluster apply.
    /// </returns>
    /// <remarks>
    /// Reads only what tick start prepared single-threaded (TI-01) and writes only this system's own buffer, so the Prepares of different systems may run
    /// concurrently. The caller advances <see cref="_systemRunCount"/> for the run first.
    /// </remarks>
    private int[] SelectDispatchClusters(int sysIdx, SimTier tier, out int count)
    {
        count = 0;
        _systemStrided[sysIdx] = false;
        _systemRealmNarrowed[sysIdx] = false;
        _systemAmortizeApplied[sysIdx] = false;
        var cs = _systemClusterStates[sysIdx];
        if (cs == null)
        {
            return null;
        }

        var sys = Scheduler.Systems[sysIdx];
        int[] ids = null;
        if (tier != SimTier.All && cs.TierIndex != null)
        {
            // Prepared at tick start (TI-01). A multi-tier set tick start did not prepare — a view whose WithTier changed mid-tick — is merged into this
            // system's own buffer rather than into the index's shared cache, which concurrent Prepares would otherwise fill together.
            if (!cs.TierIndex.TryGetPreparedClusters(tier, out var tierIds, out var tierCount))
            {
                tierIds = EnsureSelectionBuffer(sysIdx, cs.TierIndex.CountClusters(tier));
                tierCount = cs.TierIndex.CopyClusters(tier, tierIds);
            }

            if (sys.CellAmortize > 0)
            {
                // Stride the tier list by index, which spreads it evenly whatever the cell-key encoding (Morton or row-major). The bucket is keyed on the
                // system's run count, not the tick: under TickDivisor 2 the tick is always even, and a tick-keyed cellAmortize 2 never left bucket 0.
                var amortize = sys.CellAmortize;
                var startOffset = (int)((ulong)Math.Max(0, _systemRunCount[sysIdx] - 1) % (uint)amortize);
                var bucketCount = tierCount > startOffset ? (tierCount - startOffset + amortize - 1) / amortize : 0;
                // In place when the tier list already is this buffer (merged just above): the write cursor never overtakes the read cursor.
                var buf = ReferenceEquals(tierIds, _systemAmortizationBuffers[sysIdx]) ? tierIds : EnsureSelectionBuffer(sysIdx, bucketCount);
                for (var i = startOffset; i < tierCount; i += amortize)
                {
                    buf[count++] = tierIds[i];
                }
                ids = buf;
                // DSEL-03: the step this run earns. Set HERE and not from sys.CellAmortize, because this is the only branch that strides.
                _systemAmortizeApplied[sysIdx] = true;
            }
            else
            {
                // Zero-copy into the TierClusterIndex buffer: rebuilt at tick start, and not again before every system of this tick has run.
                ids = tierIds;
                count = tierCount;
            }
        }

        // Realms D1: a system nothing else narrowed selects its archetype's runnable clusters — zero-copy, the index is rebuilt only at tick start. The tier
        // lists above already leave dormant realms out. Filtering false (one realm, or none dormant) keeps the pre-realm path (RLM-04).
        // A system narrowed to realms (InRealms): its realms' own cluster lists — O(clusters there) — or, after a tier selection, that selection filtered
        // by realm. Non-runnable realms give nothing (RLM-04), so the runnable-set filter below is not needed.
        if (sys.RealmMask is { } realmMask)
        {
            _systemRealmNarrowed[sysIdx] = true;
            ids = SelectRealmClusters(sysIdx, cs, realmMask, ids, ref count);
        }

        if (ids == null && tier == SimTier.All && cs.RealmDispatch is { Filtering: true } dispatch)
        {
            _systemRealmNarrowed[sysIdx] = true;
            if (dispatch.BuiltClusterSetVersion == cs.ClusterSetVersion)
            {
                ids = dispatch.Ids;
                count = dispatch.Count;
            }
            else
            {
                // A system earlier in this tick changed the cluster set (a destroy commit frees a cluster inline, CLUSTERWALK-01, and its chunk id can be
                // reused at once): the tick-start list may name a freed or reused chunk. Filter the live list into this system's own buffer (review #4).
                var live = ReadActiveClusterList(cs, out var liveCount);
                var buf = EnsureSelectionBuffer(sysIdx, liveCount);
                var map = cs.ClusterRealmMap;
                var table = Engine.RealmTable;
                for (var i = 0; i < liveCount; i++)
                {
                    var chunkId = live[i];
                    if (chunkId >= map.Length || table.IsRunnable(map[chunkId]))
                    {
                        buf[count++] = chunkId;
                    }
                }

                ids = buf;
            }
        }

        // Realms D4 (RLM-05): a realm simulated at divisor N contributes each of its clusters once every N runs of the system — keyed on the system's own
        // run count, the realm's phase and the chunk id, so the realm's load spreads over the N runs and a TickDivisor cannot alias it. Not for a
        // change-filtered system (its input is already the dirty set) nor a RealmRate.Full one. No divided realm: one branch.
        var realms = Engine?.RealmTable;
        if (realms is { DividedCount: > 0 } && sys.RealmRate == RealmRate.Divided && _systemChangeFilterTables[sysIdx] == null
            && cs.ClusterRealmMap != null && (ids != null || tier == SimTier.All))
        {
            if (ids == null)
            {
                ids = ReadActiveClusterList(cs, out count);
            }

            var buf = ReferenceEquals(ids, _systemAmortizationBuffers[sysIdx]) ? ids : EnsureSelectionBuffer(sysIdx, count);
            var realmMap = cs.ClusterRealmMap;

            // With cellAmortize A the list is already one bucket in A, rotating on the run count: the realm stride counts BUCKET visits (run / A), or with
            // gcd(A, N) > 1 some clusters would never meet both conditions (review #4).
            var run = (ulong)Math.Max(0, _systemRunCount[sysIdx] - 1);
            if (sys.CellAmortize > 0)
            {
                run /= (ulong)sys.CellAmortize;
            }

            _systemStrided[sysIdx] = true;
            _systemRealmNarrowed[sysIdx] = true;
            _systemStrideRun[sysIdx] = run;
            var written = 0;
            for (var i = 0; i < count; i++)
            {
                var chunkId = ids[i];
                var realm = chunkId < realmMap.Length ? realmMap[chunkId] : (ushort)0;
                var divisor = (uint)realms.DivisorOf(realm);
                if (divisor <= 1 || (run + (ulong)RealmTable.PhaseOf(realm) + (ulong)chunkId) % divisor == 0)
                {
                    buf[written++] = chunkId;
                }
            }

            ids = buf;
            count = written;
        }

        // Issue #233: sleeping clusters leave the selection. A system nothing else narrowed is "promoted" to a filtered copy of its archetype's active
        // list, so the dispatch walks clusters from here on. SleepingClusterCount == 0 skips it all (DM-02's fast path).
        if (cs.SleepingClusterCount > 0 && cs.SleepStates != null)
        {
            if (ids == null && tier == SimTier.All)
            {
                ids = ReadActiveClusterList(cs, out count);
            }

            if (ids != null)
            {
                // Filtered into this system's buffer; in place when the source already is that buffer (an amortized bucket) — compaction never overtakes
                // the read cursor.
                var buf = ReferenceEquals(ids, _systemAmortizationBuffers[sysIdx]) ? ids : EnsureSelectionBuffer(sysIdx, count);
                var sleepStates = cs.SleepStates;
                var written = 0;
                for (var i = 0; i < count; i++)
                {
                    var chunkId = ids[i];
                    if (chunkId >= sleepStates.Length || sleepStates[chunkId] != ClusterSleepState.Sleeping)
                    {
                        buf[written++] = chunkId;
                    }
                }

                ids = buf;
                count = written;
            }
        }

        return ids;
    }

    /// <summary>
    /// The clusters of the realms <paramref name="mask"/> names that are runnable this tick. From the realms' own lists when nothing selected before
    /// (<paramref name="ids"/> null) — one runnable realm's list is taken as it is, several are gathered into this system's buffer — or
    /// <paramref name="ids"/> filtered by realm. An archetype without realm state is wholly in realm 0.
    /// </summary>
    private int[] SelectRealmClusters(int sysIdx, ArchetypeClusterState cs, ulong[] mask, int[] ids, ref int count)
    {
        var table = Engine.RealmTable;
        var map = System.Threading.Volatile.Read(ref cs.ClusterRealmMap);
        if (ids != null)
        {
            var buf = ReferenceEquals(ids, _systemAmortizationBuffers[sysIdx]) ? ids : EnsureSelectionBuffer(sysIdx, count);
            var written = 0;
            for (var i = 0; i < count; i++)
            {
                var chunkId = ids[i];
                var realm = map != null && chunkId < map.Length ? map[chunkId] : RealmId.Default.Value;
                if (SystemDefinition.InMask(mask, realm) && (table == null || table.IsRunnable(realm)))
                {
                    buf[written++] = chunkId;
                }
            }

            count = written;
            return buf;
        }

        // The realms to gather, runnable and registered, in id order.
        int[] single = null;
        var singleCount = 0;
        var realms = 0;
        var total = 0;
        for (var word = 0; word < mask.Length; word++)
        {
            for (var bits = mask[word]; bits != 0; bits &= bits - 1)
            {
                var realm = (ushort)((word << 6) + BitOperations.TrailingZeroCount(bits));
                if (table != null && (table.TryGet(realm) == null || !table.IsRunnable(realm)))
                {
                    continue;
                }

                var list = cs.ReadRealmClusterList(realm, out var n);
                if (n == 0)
                {
                    continue;
                }

                realms++;
                total += n;
                single = list;
                singleCount = n;
            }
        }

        if (realms <= 1)
        {
            // CD-02 holds as for the active list: an append leaves the list's first entries in place, so the pair read above tiles the dispatch.
            count = singleCount;
            return single ?? EnsureSelectionBuffer(sysIdx, 0);
        }

        var gathered = EnsureSelectionBuffer(sysIdx, total);
        count = 0;
        for (var word = 0; word < mask.Length; word++)
        {
            for (var bits = mask[word]; bits != 0; bits &= bits - 1)
            {
                var realm = (ushort)((word << 6) + BitOperations.TrailingZeroCount(bits));
                if (table != null && (table.TryGet(realm) == null || !table.IsRunnable(realm)))
                {
                    continue;
                }

                var list = cs.ReadRealmClusterList(realm, out var n);
                n = Math.Min(n, gathered.Length - count);
                Array.Copy(list, 0, gathered, count, n);
                count += n;
            }
        }

        return gathered;
    }

    // A cluster's realm for the dispatch's realm tests: realm 0 for an archetype without realm state.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort RealmOfCluster(ArchetypeClusterState cs, int chunkId)
    {
        var map = cs.ClusterRealmMap;
        return map != null && (uint)chunkId < (uint)map.Length ? map[chunkId] : RealmId.Default.Value;
    }

    /// <summary>This system's own selection buffer, grown (never shrunk) to hold at least <paramref name="needed"/> ids.</summary>
    private int[] EnsureSelectionBuffer(int sysIdx, int needed)
    {
        var buf = _systemAmortizationBuffers[sysIdx];
        if (buf == null || buf.Length < needed)
        {
            // Doubling, not an exact fit: a slowly growing active list would otherwise reallocate on every run.
            buf = new int[Math.Max(Math.Max(16, needed), (buf?.Length ?? 0) * 2)];
            _systemAmortizationBuffers[sysIdx] = buf;
        }

        return buf;
    }

    /// <summary>
    /// Prepare phase: selects the dispatch path based on WritesVersioned and change filter presence.
    /// For non-Versioned systems, creates/advances a long-lived PointInTimeAccessor.
    /// For the full non-Versioned path (Path 1), NO entity list is materialized — O(1).
    /// </summary>
    private int OnParallelQueryPrepare(int sysIdx)
    {
        // A chunked callback prepares nothing but a chunk count.
        var epochs = Engine?.EpochManager;
        if (epochs == null || Scheduler.Systems[sysIdx].ExplicitChunkCount > 0)
        {
            return PlanQueryChunks(sysIdx, OnParallelQueryPrepareCore(sysIdx));
        }

        // The prepare reads cluster pages — the change filter's dirty scan, the tier, sleep and descendant materializations — so it holds an epoch, as
        // every chunk does (#1063). Outside one, a scan's accessor held pages nothing protected; in Debug it asserted, which hung the tick. Guards nest:
        // inside another scope this is one atomic pair.
        using (EpochGuard.Enter(epochs))
        {
            return PlanQueryChunks(sysIdx, OnParallelQueryPrepareCore(sysIdx));
        }
    }

    /// <summary>
    /// Writes what each of a parallel QuerySystem's <paramref name="chunks"/> walks into its plan, once, on the preparing thread: the one place a query
    /// chunk's ranges are decided (CD-02, CD-03). A chunked callback has no entity context and no plan here.
    /// </summary>
    private int PlanQueryChunks(int sysIdx, int chunks)
    {
        if (chunks <= 0 || Scheduler.Systems[sysIdx].ExplicitChunkCount > 0)
        {
            return chunks;
        }

        // The lengths Prepare counted (CD-02): the cluster list it captured, and the entity list it materialized — empty on the paths that have none.
        var clusters = _dispatchClusterCount[sysIdx];
        var entities = _parallelEntityLists[sysIdx].Count;
        var plan = _queryPlans[sysIdx] ??= new ChunkTable<QueryChunk>();
        var records = plan.Reset(chunks);
        for (var c = 0; c < chunks; c++)
        {
            ref var r = ref records[c];
            (r.ClusterStart, r.ClusterEnd) = EqualShare(clusters, chunks, c);
            var (entityStart, entityEnd) = EqualShare(entities, chunks, c);
            r.EntityStart = entityStart;
            r.EntityCount = entityEnd - entityStart;
        }

        return chunks;
    }

    /// <summary>Share <paramref name="index"/> of an equal split of <paramref name="length"/> into <paramref name="parts"/>, the first (length mod parts) one larger.</summary>
    private static (int Start, int End) EqualShare(int length, int parts, int index)
    {
        var size = length / parts;
        var remainder = length % parts;
        var start = index * size + Math.Min(index, remainder);
        return (start, start + size + (index < remainder ? 1 : 0));
    }

    private int OnParallelQueryPrepareCore(int sysIdx)
    {
        var sys = Scheduler.Systems[sysIdx];

        // Chunked-CallbackSystem fast-path: skip all entity-prep (no view, no PTA, no tier index, no change-filter materialization).
        // The scheduler dispatches exactly ExplicitChunkCount chunks (or RuntimeChunkCount if the runtime set a per-dispatch override — used by FenceExec to
        // size chunks from the per-tick FenceWorkPlan) and OnParallelQueryChunk routes to the simple dispatch below.
        if (sys.ExplicitChunkCount > 0)
        {
            ref var metrics = ref Scheduler.GetCurrentSystemMetrics(sysIdx);
            metrics.EntitiesProcessed = 0;
            return sys.RuntimeChunkCount > 0 ? sys.RuntimeChunkCount : sys.ExplicitChunkCount;
        }

        var hasView = _systemViews[sysIdx] != null;
        var hasChangeFilter = hasView && _systemChangeFilterTables[sysIdx] != null;

        // P2 of umbrella #342 — emit the catalog descriptor for this view's query identity. The tracker dedups across the session so only the first call per
        // (Kind, LocalId) actually writes to the trace; subsequent ticks pay one ConcurrentDictionary.ContainsKey-equivalent lookup inside the emit helper.
        // Pull-mode/system-input views never go through View.Refresh, so this is the only hot path where the descriptor can be emitted with the profiler gate
        // definitely open.
        if (hasView && TelemetryConfig.QueryActive)
        {
            _systemViews[sysIdx].EmitDescriptorIfNeeded();
            // Capture once per tick — Prepare can be called multiple times (checkerboard phases). The first call sets
            // it; subsequent calls keep the original tick-start ts so the QueryPlan spans the full system body.
            if (_systemQueryPlanStartTicks[sysIdx] == 0)
            {
                _systemQueryPlanStartTicks[sysIdx] = Stopwatch.GetTimestamp();
            }
        }

        // RT-1: the one selection seam — tier ∩ this run's cellAmortize bucket ∩ awake clusters, null when none applies. Once per run: a checkerboard
        // system's second Prepare of the tick serves the Black half of the selection its first one split (below), and must not select or count again.
        if (!sys.IsCheckerboard || _checkerboardPhase[sysIdx] == 0)
        {
            _systemRunCount[sysIdx]++;
            _systemTierClusterIds[sysIdx] = SelectDispatchClusters(sysIdx, EffectiveTier(sysIdx), out var selectedCount);
            _systemTierClusterCount[sysIdx] = selectedCount;
        }

        // Issue #234: checkerboard two-phase dispatch. On first call (phase 0→1), split filtered cluster list into Red/Black and serve Red. On second call
        // (phase 1→2, after re-dispatch), serve Black.
        if (sys.IsCheckerboard)
        {
            var phase = _checkerboardPhase[sysIdx];
            if (phase == 0)
            {
                // BUG-2 fix: for non-tier-filtered checkerboard systems (SimTier.All, no sleeping clusters), _systemTierClusterIds
                // is null at this point. Promote from ActiveClusterIds so the split has cluster data to work with.
                if (_systemTierClusterIds[sysIdx] == null)
                {
                    var cs2 = _systemClusterStates[sysIdx];
                    if (cs2 != null)
                    {
                        _systemTierClusterIds[sysIdx] = ReadActiveClusterList(cs2, out var promotedCount);
                        _systemTierClusterCount[sysIdx] = promotedCount;
                    }
                }

                // First call this tick: split into Red/Black, serve Red
                _checkerboardPhase[sysIdx] = 1;
                SplitCheckerboardClusters(sysIdx);
                _systemTierClusterIds[sysIdx] = _checkerboardRedIds[sysIdx];
                _systemTierClusterCount[sysIdx] = _checkerboardRedCount[sysIdx];
            }
            else
            {
                // Second call (re-dispatched after Red): serve Black
                _checkerboardPhase[sysIdx] = 2;
                _systemTierClusterIds[sysIdx] = _checkerboardBlackIds[sysIdx];
                _systemTierClusterCount[sysIdx] = _checkerboardBlackCount[sysIdx];
            }
        }

        // CD-02: the dispatch splits the cluster list as it stands now, and its chunks walk this array and split this length, not the live pair. A spawn can
        // append to the archetype's list while they run (AddToActiveList, under its latch), and chunks that read two lengths would not tile it; an append
        // leaves the array's first entries as they are, even when it moves the list to a larger array. A removal does not, and no Destroy commit on the
        // archetype may overlap the walk (CLUSTERWALK-01).
        var dispatchIds = _systemTierClusterIds[sysIdx];
        var dispatchClusters = _systemTierClusterCount[sysIdx];
        if (dispatchIds == null)
        {
            dispatchClusters = 0;
            var dispatchState = _systemClusterStates[sysIdx];
            if (dispatchState != null)
            {
                dispatchIds = ReadActiveClusterList(dispatchState, out dispatchClusters);
            }
        }

        _dispatchClusterIds[sysIdx] = dispatchIds;
        _dispatchClusterCount[sysIdx] = dispatchClusters;

        if (sys.WritesVersioned)
        {
            // Paths 3 & 4: Versioned fallback — materialize entity list, per-chunk Transactions
            return PrepareVersionedFallback(sysIdx, hasChangeFilter);
        }

        // Paths 1 & 2: Non-Versioned — use PointInTimeAccessor
        if (hasChangeFilter)
        {
            return PrepareFilteredNonVersioned(sysIdx);
        }

        return PrepareFullNonVersioned(sysIdx);
    }

    /// <summary>Lazy-init per-system PTA and PartitionEntityViews on first use. Zero-alloc on subsequent ticks.</summary>
    private void EnsureParallelResources(int sysIdx)
    {
        if (_parallelAccessors[sysIdx] == null)
        {
            _parallelAccessors[sysIdx] = new PointInTimeAccessor { RuntimeOwned = true };
            _partitionViews[sysIdx] = new PartitionEntityView[Scheduler.WorkerCount];
            for (var w = 0; w < Scheduler.WorkerCount; w++)
            {
                _partitionViews[sysIdx][w] = new PartitionEntityView();
            }
        }

        _parallelAccessors[sysIdx].Attach(Engine, Scheduler.WorkerCount);
    }

    /// <summary>Path 1: Full View, Non-Versioned. O(1) prepare — no entity list materialization.</summary>
    private int PrepareFullNonVersioned(int sysIdx)
    {
        var view = _systemViews[sysIdx];
        if (view == null || view.Count == 0)
        {
            return 0;
        }

        EnsureParallelResources(sysIdx);

        ref var metrics = ref Scheduler.GetCurrentSystemMetrics(sysIdx);

        // Issue #231: tier-filtered Path 1 partitions across the tier's cluster count (× cluster size as a proxy for entity count), not the full view.
        // The chunk execution reads ctx.ClusterIds from the _systemTierClusterIds slot prepared in OnParallelQueryPrepare.
        if (_systemTierClusterIds[sysIdx] != null)
        {
            int tierClusterCount = _systemTierClusterCount[sysIdx];
            if (tierClusterCount == 0)
            {
                metrics.EntitiesProcessed = 0;
                return 0;
            }

            var cs = _systemClusterStates[sysIdx];

            // Pre-allocate per-worker tier range view array (single-threaded) to avoid racy lazy-init from worker threads.
            if (_tierRangeViews[sysIdx] == null)
            {
                _tierRangeViews[sysIdx] = new ClusterRangeEntityView[Scheduler.WorkerCount];
            }

            // Pure-Transient fallback: materialize entity list here (single-threaded) to avoid the BUG where each worker would
            // independently build and store a full list in _parallelEntityLists[sysIdx], leaking (WorkerCount-1) pooled lists per tick.
            if (cs.ClusterSegment == null)
            {
                var entityList = BuildClusterScopedEntityList(cs, _systemTierClusterIds[sysIdx], tierClusterCount, view, withDescendants: false, sysIdx);
                _parallelEntityLists[sysIdx] = entityList;
                metrics.EntitiesProcessed = entityList.Count;
                return entityList.Count == 0 ? 0 : ComputeChunkCount(entityList.Count, sysIdx);
            }

            int clusterSize = cs.Layout.ClusterSize;
            int approxEntityCount = tierClusterCount * clusterSize;
            metrics.EntitiesProcessed = approxEntityCount;
            return ComputeChunkCount(approxEntityCount, sysIdx);
        }

        metrics.EntitiesProcessed = view.Count;
        return ComputeChunkCount(view.Count, sysIdx);
    }

    /// <summary>Path 2: Change-filtered, Non-Versioned. O(dirty) prepare — materialize dirty list, use PTA for access.</summary>
    private int PrepareFilteredNonVersioned(int sysIdx)
    {
        var entityList = BuildFilteredEntitySet(sysIdx);
        _parallelEntityLists[sysIdx] = entityList;

        EnsureParallelResources(sysIdx);

        ref var metrics = ref Scheduler.GetCurrentSystemMetrics(sysIdx);
        metrics.EntitiesProcessed = entityList.Count;
        if (_systemViews[sysIdx] != null)
        {
            metrics.EntitiesSkippedByChangeFilter = _systemViews[sysIdx].Count - entityList.Count;
        }

        if (entityList.Count == 0)
        {
            return 0;
        }

        return ComputeChunkCount(entityList.Count, sysIdx);
    }

    /// <summary>Paths 3 &amp; 4: Versioned fallback — materialize entity list (same as original path).</summary>
    private int PrepareVersionedFallback(int sysIdx, bool hasChangeFilter)
    {
        PooledEntityList entityList;
        if (hasChangeFilter)
        {
            entityList = BuildFilteredEntitySet(sysIdx);
        }
        else if (_systemViews[sysIdx] != null)
        {
            // RT-1: the clusters this dispatch covers — Prepare's selection, or its checkerboard half — not a fresh walk of the tier: that walk skipped
            // neither sleeping clusters nor the cellAmortize bucket, and handed a checkerboard system the whole tier in both of its phases.
            entityList = BuildFullViewEntitySet(sysIdx);
        }
        else
        {
            entityList = PooledEntityList.Empty;
        }

        _parallelEntityLists[sysIdx] = entityList;

        ref var metrics = ref Scheduler.GetCurrentSystemMetrics(sysIdx);
        metrics.EntitiesProcessed = entityList.Count;
        if (hasChangeFilter && _systemViews[sysIdx] != null)
        {
            metrics.EntitiesSkippedByChangeFilter = _systemViews[sysIdx].Count - entityList.Count;
        }

        if (entityList.Count == 0)
        {
            return 0;
        }

        return ComputeChunkCount(entityList.Count, sysIdx);
    }

    // The cost rule's grain (RuntimeOptions.CostBasedChunking): the reasoning of the fence's FenceWorkPlan.TargetChunkCost, at a query chunk's smaller
    // dispatch cost — a claim, a context and a view reset, a few µs, where a fence chunk pays 10-30 µs. Below the floor a chunk costs more to hand out than
    // the parallelism it buys; above the ceiling one chunk can keep the whole pool waiting at the end of its system.
    internal const double ChunkCostFloorUs = 25;
    internal const double ChunkCostCeilingUs = 100;

    private int ComputeChunkCount(int entityCount, int sysIdx)
    {
        var workerCount = Scheduler.WorkerCount;
        var sys = Scheduler.Systems[sysIdx];

        // Per-system oversubscription: lift the workerCount cap by ChunksPerWorker (default 1.0 = no change).
        // Round-to-nearest so 1.5 × 16 = 24 exactly; small bumps like 1.1 × 16 = 17.6 → 18.
        var workerCap = Math.Max(1, (int)MathF.Round(workerCount * sys.ChunksPerWorker));

        // The cost rule, from the system's second dispatch on: its previous dispatch's worker time per entity (CaptureChunkCosts). The option is read
        // here too, not only at capture, so a host switching it off mid-run is obeyed from the next dispatch.
        var ticksPerEntity = _chunkTicksPerEntity[sysIdx];
        if (ticksPerEntity > 0 && Options.CostBasedChunking)
        {
            var costUs = entityCount * ticksPerEntity * 1_000_000.0 / Stopwatch.Frequency;
            return CostChunkCount(costUs, workerCap, ChunkUnits(entityCount, workerCap, sysIdx));
        }

        // The entity rule: a first dispatch, or a system the cost rule does not size. Per-system floor, falling back to the global one. The global value is
        // a bet that per-entity work is roughly uniform across the schedule — it is the same entity count for every system — and a system whose per-entity
        // cost is orders above its neighbours' is starved of workers by it: 320 entities against a 64 floor is five chunks no matter how high
        // ChunksPerWorker goes, because the entity cap and not the worker cap is binding.
        var minChunkSize = sys.MinChunkSize > 0 ? sys.MinChunkSize : Options.ParallelQueryMinChunkSize;
        var maxChunks = Math.Max(1, (entityCount + minChunkSize - 1) / minChunkSize);
        return Math.Min(workerCap, maxChunks);
    }

    /// <summary>
    /// The cost rule's chunk count for <paramref name="costUs"/> of work: <paramref name="width"/> chunks while each would carry between
    /// <see cref="ChunkCostFloorUs"/> and <see cref="ChunkCostCeilingUs"/>; below that band fewer chunks, of the floor; above it more, of the ceiling, up to
    /// twice the width. At least one, at most <paramref name="units"/>.
    /// </summary>
    /// <remarks>
    /// <para>Beyond the width the extra chunks buy the tail, not parallelism: each goes to whichever worker comes free, so the pool no longer waits on one
    /// long last chunk (SWG x1, entity rule: Awareness ran as 5 chunks on a 32-worker pool; x64: the pool waited 3.9 ms per tick at the median for the
    /// slowest of its 64).</para>
    /// <para>Twice the width is the fence's cap too (FenceWorkPlan.ComputeMaxChunks), and for the same reason: every chunk pays for its own chunk
    /// accessors, which is not free. Uncapped, SWG x64's Awareness went to 1,092 chunks, one per player cluster, for ~13 ms more worker time per tick,
    /// while past twice the width the slowest chunk is already a small share of the span.</para>
    /// </remarks>
    internal static int CostChunkCount(double costUs, int width, int units)
    {
        var share = costUs / width;
        var chunks = share < ChunkCostFloorUs ? Math.Ceiling(costUs / ChunkCostFloorUs)
            : share > ChunkCostCeilingUs ? Math.Min(2.0 * width, Math.Ceiling(costUs / ChunkCostCeilingUs)) : width;
        return (int)Math.Clamp(chunks, 1, Math.Max(1, units));
    }

    /// <summary>
    /// The most chunks worth dispatching: one entity each, and beyond the width one cluster each — the smallest piece a system walking
    /// <c>ctx.ClusterIds</c> can be handed; a chunk past it would find its cluster range empty.
    /// </summary>
    private int ChunkUnits(int entityCount, int width, int sysIdx)
    {
        // The length Prepare counted (CD-02), not the live one: a spawn since must not size the chunks against a longer list than they split.
        var clusters = _systemTierClusterIds[sysIdx] != null || _systemClusterStates[sysIdx] is { ClusterSegment: not null }
            ? _dispatchClusterCount[sysIdx]
            : int.MaxValue;
        return Math.Min(entityCount, Math.Max(width, clusters));
    }

    /// <summary>
    /// The cost rule's input: each parallel QuerySystem's worker time per entity this tick, which sizes its next dispatch. Tick end, on the tick driver:
    /// every system of the tick has completed. A checkerboard system (two dispatches, one entity count) and one with its own MinChunkSize keep the entity
    /// rule. A failed or aborted dispatch is not a measurement — its drained chunks add no time against the full entity count — so the system keeps its
    /// last one.
    /// </summary>
    private void CaptureChunkCosts()
    {
        if (!Options.CostBasedChunking)
        {
            return;
        }

        for (var i = 0; i < Scheduler.AllSystemCount; i++)
        {
            var sys = Scheduler.Systems[i];
            if (!sys.IsParallelQuery || sys.ExplicitChunkCount > 0 || sys.IsCheckerboard || sys.MinChunkSize > 0)
            {
                continue;
            }

            ref var m = ref Scheduler.GetCurrentSystemMetrics(i);
            if (!m.WasSkipped && m.EntitiesProcessed > 0 && m.WorkTicks > 0)
            {
                _chunkTicksPerEntity[i] = (double)m.WorkTicks / m.EntitiesProcessed;
            }
        }
    }

    /// <summary>
    /// Chunk execution: dispatches to the appropriate path based on WritesVersioned.
    /// Non-Versioned: uses shared PointInTimeAccessor (no per-chunk Transaction).
    /// Versioned: creates a per-chunk Transaction (original fallback path).
    /// </summary>
    private void OnParallelQueryChunk(int sysIdx, int chunkIndex, int totalChunks, int workerId)
    {
        var sys = Scheduler.Systems[sysIdx];

        // Chunked-CallbackSystem fast-path: no Accessor, no per-chunk Transaction, no entity slice.
        // The system body uses ctx.ChunkIndex / ctx.ChunkCount to compute its own data slice.
        if (sys.ExplicitChunkCount > 0)
        {
            ExecuteChunkedCallback(sysIdx, chunkIndex, totalChunks, workerId);
            return;
        }

        if (sys.WritesVersioned)
        {
            ExecuteChunkWithTransaction(sysIdx, chunkIndex, totalChunks, workerId);
            return;
        }

        ExecuteChunkWithAccessor(sysIdx, chunkIndex, totalChunks, workerId);
    }

    /// <summary>
    /// The integration step for the system at <paramref name="sysIdx"/>: <see cref="TickContext.DeltaTime"/> scaled by every reason this system runs at a
    /// reduced rate (DSEL-03). It is the interval since the system last processed the work it is about to process, which is what an integration must step by.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The PRODUCT of the two strides, not the larger of them, because they stride for different reasons and compose: the rate divisors skip whole runs,
    /// <see cref="SystemDefinition.CellAmortize"/> skips clusters within a run. A cluster in a <c>TickDivisor 2</c> + <c>cellAmortize 3</c> system is
    /// therefore visited once every six ticks, and six periods is the step. DSEL-02 is what makes the product exact rather than an upper bound: the bucket
    /// rotation is keyed on the system's own run count, so a divisor sharing a factor with the amortization cannot alias it into revisiting some buckets
    /// more often than others.
    /// </para>
    /// <para>
    /// <b>The amortization factor applies only when the selection actually strided.</b> <see cref="SelectDispatchClusters"/> buckets the cluster list only on
    /// the tier-scoped path, so a system whose <see cref="EffectiveTier"/> collapsed to <see cref="SimTier.All"/> — no spatial grid, or no tier index
    /// built — visits every cluster every run however it was declared. Multiplying regardless would then over-step by the whole amortization factor, which
    /// is the shape of bug this method exists to remove rather than relocate. Read from the run's own selection, the way the realm stride already is.
    /// </para>
    /// <para>
    /// <b><see cref="TickContext.DeltaTime"/> is the fixed simulation step</b> (#1695, rule TC-04), so this product is exact: the simulation time one pass
    /// of the system covers. "How long since the last tick" in wall time is <see cref="TickContext.WallDeltaTime"/>, unscaled by any stride.
    /// </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float AmortizedDeltaTimeFor(int sysIdx)
    {
        var sys = Scheduler.Systems[sysIdx];
        var stride = Scheduler.EffectiveRateDivisor(sysIdx);
        if (_systemAmortizeApplied[sysIdx])
        {
            stride *= sys.CellAmortize;
        }

        return stride == 1 ? _currentDeltaTime : _currentDeltaTime * stride;
    }

    /// <summary>
    /// Chunked-parallel <see cref="CallbackSystem"/> dispatch. Builds a minimal <see cref="TickContext"/> (no entity Accessor, no per-chunk Transaction,
    /// empty Entities) carrying tick metadata + chunk coordinates, then invokes the system callback. Used by systems registered with
    /// <see cref="SystemBuilder.ChunkedParallel"/>.
    /// </summary>
    private void ExecuteChunkedCallback(int sysIdx, int chunkIndex, int totalChunks, int workerId)
    {
        var sys = Scheduler.Systems[sysIdx];
        var ctx = new TickContext
        {
            TickNumber = Scheduler.CurrentTickNumber,
            WorldTick = Scheduler.CurrentWorldTick,
            DeltaTime = _currentDeltaTime,
            WallDeltaTime = _currentWallDeltaTime,
            HeldBefore = _currentHeldBefore,
            AmortizedDeltaTime = AmortizedDeltaTimeFor(sysIdx),
            WorkerId = workerId,
            ChunkIndex = chunkIndex,
            ChunkCount = totalChunks,
            TierBudgetMetrics = _previousTickMetrics,
            SpatialGrid = new SpatialGridAccessor(Engine?.Realm0Grid),
            CommandBuffer = _entityCommands,
            Subscriptions = _subscriptionsRuntime?.CommandsFor(workerId)
        };
        ctx.DebugValidateWorkerId(Scheduler.WorkerSlotCount, sys.Name);

        // RT-01: every system body runs inside an epoch scope. This shape is the one that had none — a serial system gets one from its transaction and a
        // parallel query system from its per-worker accessor, but a chunked callback builds a bare TickContext and calls straight into user code. Without
        // this, ChunkedCallbackSystem is a PUBLIC shape from which the public spatial query cannot legally be called (#909). EpochGuard nests and only the
        // outermost scope advances the global epoch, so the fence's own guards stay correct and this costs one atomic pair per chunk.
        // The null check is NOT dead code, whatever the construction path alone suggests. This file guards Engine at ten sites — two of them explicit
        // `Engine != null` tests on dispatch paths (:588, :1064) — and the TickContext built just above already reads `Engine?.SpatialGrid`. A dispatch that
        // reaches here without a live engine must not take an NullReferenceException on the tick path, which is what dereferencing unguarded would give it.
        // When it does happen the body runs unscoped: that is exactly the pre-#909 behaviour for this shape, and strictly better than throwing, so RT-01
        // carries the caveat rather than this method asserting it away.
        var epochManager = Engine?.EpochManager;
        if (epochManager == null)
        {
            sys.CallbackAction(ctx);
            return;
        }

        using (EpochGuard.Enter(epochManager))
        {
            sys.CallbackAction(ctx);
        }
    }

    /// <summary>
    /// The EP-04 mutant, for its [RuleMutant] test: each worker takes an epoch scope at its first parallel chunk and never exits it — the standing pin
    /// worker accessors held before #1532. Per runtime, so a parallel test is never touched.
    /// </summary>
    internal bool PinWorkersPastTheirChunkForTest;

    [ThreadStatic] private static bool t_mutantWorkerPinned;

    /// <summary>Paths 1 &amp; 2: Non-Versioned chunk execution with per-worker EntityAccessor from per-system PTA.</summary>
    private void ExecuteChunkWithAccessor(int sysIdx, int chunkIndex, int totalChunks, int workerId)
    {
        var pta = _parallelAccessors[sysIdx];
        var hasChangeFilter = _systemChangeFilterTables[sysIdx] != null;
        var sys = Scheduler.Systems[sysIdx];

        TickEntities entities;
        int clusterStart = 0, clusterEnd = 0;
        int[] clusterIdArray = null;
        ref var plan = ref _queryPlans[sysIdx][chunkIndex];

        // RT-01 / EP-04: the chunk runs under this worker's lease — its epoch scope, held for the chunk and released with it, on this thread. The worker
        // accessor carries no pin of its own: a parked worker holds none (#1532).
        if (PinWorkersPastTheirChunkForTest && !t_mutantWorkerPinned)
        {
            // The EP-04 mutant: the standing pin the worker accessor used to take on its first use, below the lease and never exited.
            t_mutantWorkerPinned = true;
            _ = Engine.EpochManager.EnterScope();
        }

        using var lease = pta.Enter(workerId);

        // Change filter MUST take precedence over tier filter for the entities source.
        //   - Change-filtered: ctx.Entities = sliced materialized list (already tier-scoped upstream).
        //     Tier list still wins for ctx.ClusterIds so cluster-iterating systems see the tier subset.
        //   - Tier-filtered (no change filter): ctx.Entities = ClusterRangeEntityView walking the tier's clusters.
        //   - Neither: existing Path 1 — PartitionEntityView over the View HashMap.
        var tierIds = _systemTierClusterIds[sysIdx];
        if (hasChangeFilter)
        {
            // Path 2 with optional tier scoping. The materialized list already contains only tier-scoped dirty entities
            // (tier scoping happens in BuildFilteredSingleTable → ScanClusterDirtyEntities).
            entities = new PooledEntitySlice(_parallelEntityLists[sysIdx].BackingArray, plan.EntityStart, plan.EntityCount);

            // ClusterIds: the list Prepare captured — the tier list when present, otherwise the archetype's ActiveClusterIds. Game systems iterating via
            // ctx.Accessor.GetClusterEnumerator(ctx.ClusterIds, ...) still get the correct cluster set.
            clusterIdArray = _dispatchClusterIds[sysIdx];
            if (clusterIdArray != null)
            {
                (clusterStart, clusterEnd) = (plan.ClusterStart, plan.ClusterEnd);
            }
        }
        else if (tierIds != null)
        {
            // Tier-filtered, no change filter: walk the tier's clusters via ClusterRangeEntityView.
            (clusterStart, clusterEnd) = (plan.ClusterStart, plan.ClusterEnd);
            clusterIdArray = tierIds;

            var cs = _systemClusterStates[sysIdx];
            if (cs.ClusterSegment != null)
            {
                // PersistentStore path: ClusterRangeEntityView for sequential cluster-order iteration.
                // Per-worker pool (sized to WorkerCount) — must index by workerId, not chunkIndex,
                // since oversubscription (ChunksPerWorker > 1) allows chunkIndex >= workerCount.
#pragma warning disable TYPHON004 // Pooled per worker, not created here: the runtime disposes the pool
                var rangeView = GetOrCreateTierRangeView(sysIdx, workerId);
#pragma warning restore TYPHON004
                rangeView.Reset(cs, cs.ClusterSegment, tierIds, clusterStart, clusterEnd);
                entities = TickEntities.Of(rangeView);
            }
            else
            {
                // Pure-Transient fallback: entity list was pre-materialized in PrepareFullNonVersioned (single-threaded) to avoid
                // per-worker pool leak. Each worker slices the shared list by its chunk partition.
                entities = new PooledEntitySlice(_parallelEntityLists[sysIdx].BackingArray, plan.EntityStart, plan.EntityCount);
            }
        }
        else
        {
            // Path 1: Full — zero-copy partition view over HashMap buckets (per-system views, safe for concurrent systems).
            // Per-worker pool (sized to WorkerCount) — must index by workerId, not chunkIndex, since oversubscription
            // (ChunksPerWorker > 1) allows chunkIndex >= workerCount. Reset() reconfigures the view for this chunk's slice.
            var partView = _partitionViews[sysIdx][workerId];
            partView.Reset(_systemViews[sysIdx].EntityIdsInternal, chunkIndex, totalChunks);
            entities = TickEntities.Of(partView);

            // Cluster-aware parallel dispatch: partition ActiveClusterIds range for this chunk.
            // Systems that use GetClusterEnumerator(ctx.ClusterIds, ctx.StartClusterIndex, ctx.EndClusterIndex) get
            // correct work partitioning without iterating the full cluster set on every worker.
            var cs = _systemClusterStates[sysIdx];
            if (cs != null)
            {
                clusterIdArray = _dispatchClusterIds[sysIdx];
                (clusterStart, clusterEnd) = (plan.ClusterStart, plan.ClusterEnd);
            }
        }

        // This worker's EntityAccessor — direct array lookup, zero dictionary overhead
        var workerAccessor = lease.Accessor;

        float amortizedDt = AmortizedDeltaTimeFor(sysIdx);

        var ctx = new TickContext
        {
            TickNumber = Scheduler.CurrentTickNumber,
            WorldTick = Scheduler.CurrentWorldTick,
            DeltaTime = _currentDeltaTime,
            WallDeltaTime = _currentWallDeltaTime,
            HeldBefore = _currentHeldBefore,
            AmortizedDeltaTime = amortizedDt,
            Accessor = workerAccessor,
            CreateSideTransaction = _createSideTxDelegate,
            Entities = entities,
            ConsumedQueues = null,
            StartClusterIndex = clusterStart,
            EndClusterIndex = clusterEnd,
            ClusterIds = clusterIdArray,
            TierBudgetMetrics = _previousTickMetrics,
            SpatialGrid = new SpatialGridAccessor(Engine?.Realm0Grid),
            Realms = new RealmsAccessor(Engine?.RealmTable, amortizedDt, _systemStrided[sysIdx]),
            Subscriptions = _subscriptionsRuntime?.CommandsFor(workerId),
            CommandBuffer = _entityCommands,
            WorkerId = workerId,
            ChunkIndex = chunkIndex,
            ChunkCount = totalChunks
        };

        ctx.DebugValidateWorkerId(Scheduler.WorkerSlotCount, Scheduler.Systems[sysIdx].Name);
        Scheduler.Systems[sysIdx].CallbackAction(ctx);
    }

    /// <summary>
    /// Lazy-init helper for the per-system, per-worker <see cref="ClusterRangeEntityView"/> pool used by tier-filtered Path 1 dispatch (issue #231).
    /// Returns a view that is reconfigured each chunk via <see cref="ClusterRangeEntityView.Reset"/> — the allocation only happens the first time a given
    /// system runs under tier-filtered dispatch. Indexed by <paramref name="workerId"/> (not chunkIndex) so oversubscription
    /// (<see cref="SystemDefinition.ChunksPerWorker"/> &gt; 1) stays within the WorkerCount-sized pool.
    /// </summary>
    private ClusterRangeEntityView GetOrCreateTierRangeView(int sysIdx, int workerId)
    {
        var perWorker = _tierRangeViews[sysIdx];
        if (perWorker == null)
        {
            perWorker = new ClusterRangeEntityView[Scheduler.WorkerCount];
            _tierRangeViews[sysIdx] = perWorker;
        }
        var view = perWorker[workerId];
        if (view == null)
        {
            view = new ClusterRangeEntityView();
            perWorker[workerId] = view;
        }
        return view;
    }

    /// <summary>
    /// Split the filtered cluster list for a checkerboard system into Red and Black sets based on cell coordinates (issue #234).
    /// Red = clusters in cells where <c>(cellX + cellY + cellZ) % 2 == 0</c>, Black = the rest. Reads <see cref="_systemTierClusterIds"/>
    /// + <see cref="_systemTierClusterCount"/> as input, writes to the per-system Red/Black buffers.
    /// </summary>
    private void SplitCheckerboardClusters(int sysIdx)
    {
        var srcIds = _systemTierClusterIds[sysIdx];
        int srcCount = _systemTierClusterCount[sysIdx];
        var cs = _systemClusterStates[sysIdx];

        // If no cluster data or no grid, Red = full list, Black = empty (degenerate: non-spatial archetype)
        if (srcIds == null || cs?.ClusterCellMap == null || cs.ClusterRealmMap == null || Engine?.PrimaryGrid == null)
        {
            _checkerboardRedIds[sysIdx] = srcIds;
            _checkerboardRedCount[sysIdx] = srcCount;
            _checkerboardBlackIds[sysIdx] = _checkerboardBlackIds[sysIdx] ?? [];
            _checkerboardBlackCount[sysIdx] = 0;
            return;
        }

        // Ensure Red/Black buffers have sufficient capacity
        if (_checkerboardRedIds[sysIdx] == null || _checkerboardRedIds[sysIdx].Length < srcCount)
        {
            _checkerboardRedIds[sysIdx] = new int[Math.Max(16, srcCount)];
        }
        if (_checkerboardBlackIds[sysIdx] == null || _checkerboardBlackIds[sysIdx].Length < srcCount)
        {
            _checkerboardBlackIds[sysIdx] = new int[Math.Max(16, srcCount)];
        }

        int redCount = 0, blackCount = 0;
        var redBuf = _checkerboardRedIds[sysIdx];
        var blackBuf = _checkerboardBlackIds[sysIdx];
        // The realm map is published before the cell map, so read the cell map FIRST: a realm map read after it is at least as long. Both are also
        // bounded below, since srcIds predates both reads.
        var cellMap = System.Threading.Volatile.Read(ref cs.ClusterCellMap);
        var realmMap = System.Threading.Volatile.Read(ref cs.ClusterRealmMap);
        var realmSpatial = cs.RealmSpatial;
        var gridRealm = -1;
        SpatialGrid grid = null;

        for (int i = 0; i < srcCount; i++)
        {
            int chunkId = srcIds[i];
            int cellKey = (uint)chunkId < (uint)cellMap.Length && (uint)chunkId < (uint)realmMap.Length ? cellMap[chunkId] : -1;
            if (cellKey >= 0)
            {
                // Each cluster coloured in its OWN realm's grid (Realms C1). Two realms never share a neighbour, so CB-01 (no two adjacent cells one
                // colour) is a per-realm property and a per-realm parity keeps it.
                var realm = realmMap[chunkId];
                if (realm != gridRealm)
                {
                    gridRealm = realm;
                    grid = realmSpatial[realm]?.Grid;
                }
            }

            if (cellKey < 0 || grid == null)
            {
                // Unmapped cluster — put in Red as fallback
                redBuf[redCount++] = chunkId;
                continue;
            }
            // (x + y + z) % 2 — the three-dimensional 2-colouring. Still exhaustive and disjoint, and still gives no two 6-neighbour-adjacent cells the same
            // colour, which is the property CB-01 actually depends on. A flat world has z = 0 throughout, so its Red/Black split is unchanged.
            var (x, y, z) = grid.CellKeyToCoords(cellKey);
            if ((x + y + z) % 2 == 0)
            {
                redBuf[redCount++] = chunkId;
            }
            else
            {
                blackBuf[blackCount++] = chunkId;
            }
        }

        _checkerboardRedCount[sysIdx] = redCount;
        _checkerboardBlackCount[sysIdx] = blackCount;
    }

    /// <summary>Paths 3 &amp; 4: Versioned fallback — per-chunk Transaction (original path).</summary>
    private void ExecuteChunkWithTransaction(int sysIdx, int chunkIndex, int totalChunks, int workerId)
    {
        var fullList = _parallelEntityLists[sysIdx];
        ref var plan = ref _queryPlans[sysIdx][chunkIndex];

        TickContext.DebugValidateWorkerSlot(workerId, Scheduler.WorkerSlotCount, Scheduler.Systems[sysIdx].Name);

        // Create per-chunk Transaction on THIS worker thread (respects thread affinity), with a ChangeSet of its own: the chunks of this dispatch run
        // concurrently, and the UoW's shared ChangeSet is single-thread-affine (#1116).
        var tx = _currentUow.CreateConcurrentTransaction();
        var success = true;
        try
        {
            var slice = new PooledEntitySlice(fullList.BackingArray, plan.EntityStart, plan.EntityCount);
            var sys = Scheduler.Systems[sysIdx];
            float amortizedDt = AmortizedDeltaTimeFor(sysIdx);

            // Populate ClusterIds + StartClusterIndex/EndClusterIndex for tier-filtered Versioned systems so game code that iterates via
            // ctx.Accessor.GetClusterEnumerator(ctx.ClusterIds, ...) sees the correct tier scope. The cluster partition is computed independently of
            // the entity partition above.
            int clusterStart = 0, clusterEnd = 0;
            var clusterIdArray = _dispatchClusterIds[sysIdx];
            if (clusterIdArray != null)
            {
                (clusterStart, clusterEnd) = (plan.ClusterStart, plan.ClusterEnd);
            }

            var ctx = new TickContext
            {
                TickNumber = Scheduler.CurrentTickNumber,
                WorldTick = Scheduler.CurrentWorldTick,
                DeltaTime = _currentDeltaTime,
                WallDeltaTime = _currentWallDeltaTime,
                HeldBefore = _currentHeldBefore,
                AmortizedDeltaTime = amortizedDt,
                Transaction = tx,
                Accessor = tx,
                CreateSideTransaction = _createSideTxDelegate,
                Entities = slice,
                ConsumedQueues = null,
                StartClusterIndex = clusterStart,
                EndClusterIndex = clusterEnd,
                ClusterIds = clusterIdArray,
                TierBudgetMetrics = _previousTickMetrics,
                SpatialGrid = new SpatialGridAccessor(Engine?.Realm0Grid),
                Realms = new RealmsAccessor(Engine?.RealmTable, amortizedDt, _systemStrided[sysIdx]),
                Subscriptions = _subscriptionsRuntime?.CommandsFor(workerId),
                CommandBuffer = _entityCommands,
                WorkerId = workerId,
                ChunkIndex = chunkIndex,
                ChunkCount = totalChunks
            };

            Scheduler.Systems[sysIdx].CallbackAction(ctx);
        }
        catch
        {
            success = false;
            throw; // Re-throw — DagScheduler's ProcessParallelQuery handles logging + _systemFailed
        }
        finally
        {
            if (success)
            {
                tx.Commit();
            }
            else
            {
                tx.Rollback();
            }

            tx.Dispose();
        }
    }

    /// <summary>
    /// Cleanup: returns pooled entity lists (if any) and resets state.
    /// Long-lived PTAs are NOT disposed here — they persist across ticks.
    /// </summary>
    private bool OnParallelQueryCleanup(int sysIdx)
    {
        // Flush every worker once per system, not per chunk: commits and cluster caches. No epoch moves here: a worker holds a pin only inside its lease
        // (EP-04). This used to refresh the CALLING thread's pin once per worker, and no worker's own (#1532).
        var pta = _parallelAccessors[sysIdx];
        if (pta != null && Engine?.EpochManager is { } epochManager)
        {
            // One scope for the loop: each FlushWorker nests in it, so the cleanup advances the global epoch once, not once per worker.
            using var guard = EpochGuard.Enter(epochManager);
            for (int w = 0; w < Scheduler.WorkerCount; w++)
            {
                pta.FlushWorker(w);
            }
        }

        _parallelEntityLists[sysIdx].Return();
        _parallelEntityLists[sysIdx] = default;

        // Issue #234: checkerboard re-dispatch. After Red phase (1), return true to trigger Black phase.
        // After Black phase (2) or non-checkerboard (0), return false to proceed to successor dispatch.
        var phase = _checkerboardPhase[sysIdx];
        if (phase == 1)
        {
            return true; // Re-dispatch for Black phase
        }
        // Reset for next tick (phase 2 → 0, or was already 0)
        _checkerboardPhase[sysIdx] = 0;
        return false;
    }

    // ═══════════════════════════════════════════════════════════════
    // Tick lifecycle hooks (called by DagScheduler)
    // ═══════════════════════════════════════════════════════════════

    private void OnTickStartInternal(DagScheduler scheduler)
    {
        // Before any system body runs, so a command queued this tick cannot be cleared by it. O(1) on a tick that queued nothing.
        _entityCommands?.Reset();

        var now = Stopwatch.GetTimestamp();
        var wallDeltaTicks = scheduler.CurrentTickWallDeltaTicks;
        _currentDeltaTime = _fixedDeltaTime;
        _currentWallDeltaTime = (float)(wallDeltaTicks / (double)Stopwatch.Frequency);
        _currentHeldBefore = scheduler.CurrentTickHeldBefore;

        // Where the tick is, for the transport threads that answer WELCOME and PONG: the tick number, the period it is running at, and the instant it began.
        // Here rather than from a timer of replication's own, because this is the statement that already knows all three — `now` is the tick's origin, and it
        // has just been taken. A few volatile writes, no allocation, and nothing at all when the application declared no subscriptions.
        // #1695: the hold decided at this tick's start rides along — HoldsAfter is what flags this tick's frame PAUSED.
        var multiplier = Math.Max(1, scheduler.CurrentTickMultiplier);
        var wallDeltaUs = (long)(wallDeltaTicks * (1_000_000d / Stopwatch.Frequency));
        var publish = new TickPublishState
        {
            TickNumber = scheduler.CurrentTickNumber,
            OriginTimestamp = now,
            Multiplier = multiplier,
            WallPeriodUs = WallPeriodUs(scheduler, multiplier, wallDeltaUs),
            SimPeriodUs = _nominalTickPeriodUs,
            WallDeltaUs = wallDeltaUs,
            HeldBefore = scheduler.CurrentTickHeldBefore,
            HoldsAfter = scheduler.CurrentTickHoldsAfter,
            Kind = scheduler.CurrentTickKind,
            Unpaced = scheduler.IsUnpaced,
        };
        TickPublishStateObserver?.Invoke(publish);
        _subscriptionsRuntime?.PublishTickState(in publish);

        // Every checkerboard system starts the tick at phase 0 (CB-02). A system that failed in its Red phase starts no Black phase, and its cleanup has left
        // phase 1 behind; kept, it would make this tick's first prepare serve the previous tick's Black list and skip Red.
        Array.Clear(_checkerboardPhase);

        // Create UoW for this tick (Deferred — batch all system commits, single WAL flush at end)
        _currentUow = Engine.CreateUnitOfWork();
        TyphonEvent.EmitRuntimePhaseUoWCreate(scheduler.CurrentTickNumber);

        // OnFirstTick, then the in-tick queue (#1651): BEFORE the view refresh and the tier-index rebuild below, so the entities they spawn, destroy or move
        // are in this tick's sets — refreshed after them, a set would be one the tier index does not know about, and this tick's systems would miss them.
        // OnFirstTick: runs once, on the timer thread before workers wake. The first tick is spent whether or not anyone subscribed, and under the lock
        // the subscription takes, so a later subscription throws instead of firing on tick N (#1745); spent before the transaction and the handler, so a
        // failure in either is not retried. The handlers are read once, into a local.
        Action<TickContext> firstTickHandler = null;
        if (!_firstTickExecuted)
        {
            lock (_firstTickLock)
            {
                _firstTickExecuted = true;
                firstTickHandler = _onFirstTick;
            }
        }

        if (firstTickHandler != null)
        {
            var tx = _currentUow.CreateTransaction();
            tx.MarkRuntimeOwned();
            var ctx = new TickContext
            {
                TickNumber = scheduler.CurrentTickNumber,
                WorldTick = scheduler.CurrentWorldTick,
                DeltaTime = _currentDeltaTime,
                WallDeltaTime = _currentWallDeltaTime,
                HeldBefore = _currentHeldBefore,
                // DSEL-03 tells every caller to integrate by the amortized step, and this hook belongs to no system, so no rate divisor applies to it.
                // Set rather than left at its 0 default: a hook that follows that advice would otherwise integrate by nothing at all.
                AmortizedDeltaTime = _currentDeltaTime,
                Transaction = tx,
                CreateSideTransaction = _createSideTxDelegate,
                Entities = PooledEntityList.Empty,
                TierBudgetMetrics = _previousTickMetrics,
                SpatialGrid = new SpatialGridAccessor(Engine?.Realm0Grid),
                Subscriptions = _subscriptionsRuntime?.Commands,
                CommandBuffer = _entityCommands,
                // Runs on the tick thread before any worker wakes — no worker slot belongs to it (#860).
                WorkerId = TickContext.NonWorkerId,
                ChunkCount = 1
            };

            try
            {
                using var serial = DagThread.Serial();   // a runtime serial point: a transaction the handler opens is not off-tick (#1651)
                firstTickHandler.Invoke(ctx);
                tx.Commit();
            }
            finally
            {
                tx.Dispose();
            }
        }

        // The work handed to the tick (#1651): serial, before any system of this tick dispatches. Never throws — a fault goes to the caller's task.
        if (Engine != null)
        {
            Volatile.Read(ref _inTickQueue)?.Drain(Engine, scheduler.CurrentTickNumber);
        }

        // A pull-mode system input is a snapshot until someone re-queries it (#718). Must run BEFORE the tier-index rebuild and before any dispatch: both
        // read the view's entity set, and a set refreshed after them is a set the tier index does not know about.
        RefreshSystemInputViewsAtTickStart();

        // Realms D1 (RLM-03): every realm's state and divisor for this tick, decided once, here, before anything is dispatched — then the per-archetype
        // runnable sets the tier indexes and the dispatch below read.
        UpdateRealmPolicyAtTickStart();

        // Rebuild per-archetype tier indexes ONCE per tick on the scheduler thread, before any parallel system dispatch. This eliminates the race where
        // multiple worker threads concurrently invoking OnParallelQueryPrepare for different systems on the same archetype would corrupt shared
        // TierClusterIndex buffers. After this point, every reader (parallel prepare callbacks, change-filter scans, view materialization) only READS the tier
        // index — no concurrent rebuilds possible.
        BuildTierIndexesAtTickStart();
    }

    /// <summary>
    /// The wall period replication is told this tick runs at (#1695, design Runtime/17 §6.1): nominal × multiplier ÷ time scale; unpaced, the moving average
    /// of the measured intervals (the first tick after a hold, whose interval includes the time held, is not a sample).
    /// </summary>
    private long WallPeriodUs(DagScheduler scheduler, int multiplier, long wallDeltaUs)
    {
        if (scheduler.IsUnpaced)
        {
            // Reseeded on entering unpaced: an average left from an earlier unpaced spell describes another load. A sample is capped at twice the average,
            // so one stall (a GC, a slow fsync) moves the announced period by an eighth at most rather than re-anchoring every client's map on it.
            if (!_wasUnpaced)
            {
                _unpacedPeriodEmaUs = 0;
                _wasUnpaced = true;
            }

            if (wallDeltaUs > 0 && !scheduler.CurrentTickHeldBefore)
            {
                _unpacedPeriodEmaUs = NextUnpacedPeriodEma(_unpacedPeriodEmaUs, wallDeltaUs);
            }

            return Math.Max(1L, (long)Math.Round(_unpacedPeriodEmaUs > 0 ? _unpacedPeriodEmaUs : _nominalTickPeriodUs * (double)multiplier));
        }

        _wasUnpaced = false;
        return Math.Max(1L, (long)Math.Round(_nominalTickPeriodUs * (double)multiplier / scheduler.TimeScale));
    }

    /// <summary>The unpaced period average after one more measured interval: seeded by the first, each later one capped at twice the average, alpha
    /// 1/8.</summary>
    /// <param name="emaUs">The average so far, 0 for none.</param>
    /// <param name="sampleUs">The measured interval.</param>
    /// <returns>The new average.</returns>
    internal static double NextUnpacedPeriodEma(double emaUs, long sampleUs)
    {
        if (emaUs <= 0)
        {
            return sampleUs;
        }

        var sample = Math.Min(sampleUs, 2 * emaUs);
        return emaUs + ((sample - emaUs) / 8);
    }

    /// <summary>
    /// Re-query every pull-mode View the scheduler feeds to a system, once per tick, on the scheduler thread (#718).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>ToView()</c> has two modes and only one of them is live. With a <c>WhereField</c> predicate it takes the incremental path and subscribes to the
    /// <see cref="ViewRegistry"/>, so spawns and destroys reach it as deltas. Without one — the plain <c>Query&lt;T&gt;().ToView()</c> that every sample and
    /// every doc uses to mean "all entities of this archetype" — it takes the pull path, which registers nothing. Membership was therefore frozen at the
    /// moment the view was constructed, and a system declared with <c>input: () =&gt; view</c> ran against that snapshot for the entire life of the runtime:
    /// no system ever processed an entity spawned after startup. Silent — the system ran every tick and reported a plausible count.
    /// </para>
    /// <para>
    /// The mechanism to fix it already existed: <c>EcsView.Refresh</c> dispatches a pull view into a full re-query and diff. Nothing called it, because
    /// system-input views are consumed as cached entity sets rather than refreshed. This drives it once per tick, single-threaded, before anything reads the
    /// set.
    /// </para>
    /// <para>
    /// This is the interim of the three directions #718 lists, and its cost is honest: an O(N) re-query per tick per pull system input, where the incremental
    /// path pays O(deltas). It is correct for every pull view including the <c>.Where(lambda)</c> and spatial ones, which is what the cheaper alternatives are
    /// not — a delta channel keyed on archetype membership would still be exact only for the UNFILTERED case. The endpoint is a lifecycle-level view
    /// notification channel (direction 1), which is a design change to the view subsystem rather than a repair.
    /// </para>
    /// </remarks>
    private void RefreshSystemInputViewsAtTickStart()
    {
        Transaction tx = null;
        try
        {
            for (var i = 0; i < _systemViews.Length; i++)
            {
                var view = _systemViews[i];
                // Incremental views are excluded deliberately, not incidentally: they already receive spawns and destroys as deltas, and draining their ring
                // buffer here would consume entries the per-system consumption path expects to still be there.
                if (view == null || !view.IsPullMode || view.IsDisposed || view.LastSystemInputRefreshTick == Scheduler.CurrentTickNumber)
                {
                    continue;
                }

                // Created lazily: a schedule with no pull system input must not pay for a transaction it never uses.
                if (tx == null)
                {
                    tx = _currentUow.CreateTransaction();
                    tx.MarkRuntimeOwned();
                }
                view.RefreshFromScheduler(tx);
                // #841: a change filter's Added set is this refresh's Added delta, which the line below would otherwise discard.
                var added = view.AddedThisTick;
                if (added != null)
                {
                    if (added.Count > 0)
                    {
                        added.Clear();
                    }

                    view.CopyAddedTo(added);
                }

                view.ClearDelta();
                view.LastSystemInputRefreshTick = Scheduler.CurrentTickNumber;
            }

            tx?.Commit();
        }
        finally
        {
            tx?.Dispose();
        }
    }

    /// <summary>
    /// Realms D1 (RT-3): evaluate the realm policy, then bring every spatial archetype's runnable set (<see cref="RealmDispatchIndex"/>) up to date. With
    /// every realm runnable — one realm, or none dormant — the walk only clears indexes that were filtering, and is skipped outright once none is.
    /// </summary>
    private void UpdateRealmPolicyAtTickStart()
    {
        var realms = Engine?.RealmTable;
        if (realms == null)
        {
            return;
        }

        realms.EvaluatePolicy();
        if (realms.NonRunnableCount == 0 && !_realmFilteringActive)
        {
            return;
        }

        var filtering = false;
        var states = Engine._archetypeStates;
        for (var i = 0; i < states.Length; i++)
        {
            var cs = states[i]?.ClusterState;
            if (cs?.ClusterRealmMap == null)
            {
                continue;
            }

            cs.RealmDispatch ??= new RealmDispatchIndex();
            cs.RealmDispatch.Update(cs, realms);
            filtering |= cs.RealmDispatch.Filtering;
        }

        _realmFilteringActive = filtering;
    }

    // True while some archetype's runnable set filters: the tick-start walk must then run even once every realm is runnable again, to clear it.
    private bool _realmFilteringActive;

    /// <summary>
    /// Walk every system that declares a tier filter, and rebuild the per-archetype <see cref="TierClusterIndex"/> once per tick on the scheduler thread.
    /// The version-skip in <see cref="TierClusterIndex.RebuildIfStale"/> means redundant calls (multiple systems on the same archetype) short-circuit on a
    /// two-int compare. The actual rebuild only runs when the grid tier version OR the archetype cluster set has changed since the previous tick.
    /// </summary>
    private void BuildTierIndexesAtTickStart()
    {
        // One engine-wide tier version for every realm's grid (Realms C1): an archetype's tier index spans the realms it lives in.
        var realms = Engine?.RealmTable;
        if (realms == null)
        {
            return;
        }

        // TI-04: tiers lent by last fence's crossings into cells the game had not assigned yet, applied first — they bump the tier version read below.
        foreach (var realm in realms.Registered)
        {
            realm.Grid?.ApplyArrivalTiers();
        }

        var tierVersion = realms.TierVersion;

        // Issue #233: transition WakePending → Active for all archetypes BEFORE rebuilding tier indexes.
        // This ensures woken clusters appear in this tick's per-tier lists. The TransitionWakePendingToActive method is guarded by _lastWakeTransitionTick
        // so calling it for the same archetype via multiple systems is a no-op after the first call.
        long tick = Scheduler.CurrentTickNumber;
        for (int i = 0; i < Scheduler.AllSystemCount; i++)
        {
            var cs = _systemClusterStates[i];
            if (cs?.SleepStates != null)
            {
                cs.TransitionWakePendingToActive(tick);
            }
        }

        for (int i = 0; i < Scheduler.AllSystemCount; i++)
        {
            var sys = Scheduler.Systems[i];
            var cs = _systemClusterStates[i];

            // Late-spawn recovery: if the archetype had no ClusterState at all when ResolveChangeFilters ran, _systemClusterStates[i] is null. Re-evaluate
            // now — the state may have been created between construction and the first tick. One registry lookup per tick per unbound QuerySystem.
            // RT-1: for every QuerySystem, not only tier ones — the sleep filter reads the same binding.
            //
            // #662 again: this used to take the FIRST cluster-eligible archetype it found rather than the system's own view archetype — the exact defect
            // #662 fixed at the construction site, left behind in the recovery path. In any schema with more than one cluster archetype it hands the system
            // another archetype's cluster ids, which is a page-index-out-of-range throw when the counts differ and silent wrong work when they match. It
            // also never set `_systemArchetypeIds`, so a system rescued here kept gate 1 of the #327 touch rollup shut for the rest of the session.
            if (cs == null && sys.Type == SystemType.QuerySystem && sys.InputFactory != null && _systemViews[i] != null)
            {
                var viewArchetypeId = _systemViews[i].QueriedArchetypeId;
                if (viewArchetypeId < Engine._archetypeStates.Length)
                {
                    var meta = ArchetypeRegistry.GetMetadata(viewArchetypeId);
                    var es = Engine._archetypeStates[viewArchetypeId];
                    if (meta is { IsClusterEligible: true } && es?.ClusterState != null)
                    {
                        cs = es.ClusterState;
                        _systemClusterStates[i] = cs;
                        _systemArchetypeIds[i] = viewArchetypeId;
                    }
                }
            }

            if (cs == null || _systemViews[i] == null)
            {
                continue;
            }

            // RT-1 / TI-01: every tier a system of this tick can select — its own AND its view's — is rebuilt and prepared HERE, single-threaded. Dispatch
            // only reads: a rebuild from a worker would zero the per-tier arrays under a parallel system walking them zero-copy. A disjoint pair is left for
            // the dispatch path to report (EffectiveTier throws there, as it always did); the tick path itself never throws.
            var tier = (SimTier)((byte)sys.TierFilter & (byte)_systemViews[i].TierFilter);
            if (tier == SimTier.All || tier == SimTier.None)
            {
                continue;
            }

            cs.TierIndex ??= new TierClusterIndex();
            cs.TierIndex.RebuildIfStale(cs, tierVersion);
            // A multi-tier set (SimTier.Near, …) is served from a merge cache the first read after a rebuild fills; fill it here so dispatch never does.
            cs.TierIndex.GetClustersArray(tier, out _);
        }
    }

    private void OnTickEndInternal(DagScheduler scheduler)
    {
        // All system transactions have been committed individually.
        //
        // Issue #229 Phase 3 ordering — WriteTickFence runs BEFORE UoW.Flush.
        // Reason: the cluster tick fence publishes WAL records (ClusterTickFence chunks) describing the tick's dirty cluster-content changes.
        // It is ALSO the point where the Phase 3 migration fence runs (DetectClusterMigrations + ExecuteMigrations), mutating cluster pages directly.
        // By running WriteTickFence first, the subsequent UoW.Flush waits for a currentLsn that includes those publishes, so all migration writes become
        // per-tick durable via the/ same fsync that covers normal system commits. Moving WriteTickFence after Flush (the pre-Phase-3 ordering) would make
        // migration writes durable only at the NEXT tick's flush — a one-tick lag that's acceptable for the original R-Tree maintenance use case but unsafe
        // for persistent cluster content mutation.
        //
        // See debate decision Q1 in the Phase 3 design notes, and claude/design/Spatial/SpatialTiers/01-spatial-clusters.md §"Migration fence WAL atomicity".
        // Pass the per-tick UoW's shared ChangeSet so all dirty pages mutated during the tick fence (migrations, shadow drains, spatial maintenance) flow
        // through one accounting bucket. UoW.Flush below handles the writeback per the configured DurabilityMode (and skips it entirely in WAL mode where
        // WAL records carry durability). Without this, each tick-fence callee would create+commit its own private ChangeSet, doing redundant disk I/O on
        // every tick (measured at ~22 ms / 88% of ExecuteMigrations time on a 1071-migration AntHill storm).
        // Caught, on BOTH arms, and that is #890's other half. The serial arm runs the whole fence inline on this thread, so a throw from it used to
        // escape OnTickEndInternal entirely: the UoW flush and dispose below never ran (`_currentUow` leaked and was overwritten by the next tick's), the
        // outcome stayed the PREVIOUS tick's `Success`, and the runtime went on ticking — the same silence the parallel arm had, reached a different way.
        // The parallel arm's own phases are caught by the scheduler and reported through RecordSystemFailure; what can still reach here from it is a throw
        // in RunParallelFence's serial prep, which is engine code on the tick driver and belongs in the same verdict.

        // Reset the replication context BEFORE the fence, not beside the dispatch. A fence that throws never reaches its dispatch, so a reset placed there
        // would leave the previous tick's journal standing on exactly the tick whose emptiness is the thing worth observing.
        _subscriptionsContext.Reset(scheduler.CurrentTickNumber, scheduler.WorkerCount);

        // The tick boundary the identity quarantine is defined against. Every netId released during the previous tick becomes reissuable here and not before,
        // so no frame can carry both the leave of an identity's old holder and the enter of its new one — the wire applies leaves last, so such a frame would
        // land the leave on the entity that just entered. Once per tick, on the driver thread, before the track dispatches.
        _netIds.DrainQuarantine();

        // Apply this tick's deferred entity commands (#1102). HERE, and the position is three separate decisions.
        //
        // Before the fence, because an entity queued this tick has to be cluster-slotted and index-visible by the time the fence's own phases run — the AABB
        // refresh, the index merge, the spatial maintenance — or it is a tick late to all of them. Before FenceWindow.Open() specifically, so this is ordinary
        // engine code holding an ordinary transaction: no licence taken, no invariant suspended, nothing to argue about under EW-01.
        //
        // On the tick driver rather than in the fence DAG, because the DAG has two arms. A drain inside it would have to be built into FenceExecBundle AND
        // duplicated for hosts running with EnableParallelFence off; here one call serves both.
        //
        // Serially, which is a retreat from the ENG-01 design and is priced: about 1 us a spawn plus 0.2 us an indexed field, measured over a hundred
        // 3 000-entity bursts, so the realistic mass-death burst is ~3 ms. Worth removing from the tick eventually, not worth new concurrency inside the
        // B+Tree and the EntityMap to remove today.
        //
        // Caught (#1819): a duplicate unique key in one queued spawn is the application's mistake, and escaping here it skipped the fence and the flush of a
        // tick whose systems had committed (TP-01a), then ran those systems again under the same number. Its transaction rolls back: no command took effect.
        Exception commandFailure = null;
        try
        {
            _entityCommandDrain?.Apply(_entityCommands);
        }
        catch (Exception ex)
        {
            commandFailure = ex;
            scheduler.ReportDriverFailure(ex);
        }

        // The world clock (#1495, TICK-01): this tick ended — an aborted one too, its number is spent. Both fence arms, one call; the fence's records then
        // carry the next tick's clock, as a commit made between ticks would.
        Engine?.NoteTickCompleted(scheduler.CurrentWorldTick);

        try
        {
            if (_parallelFenceEnabled)
            {
                // Timed from OUT HERE rather than inside RunParallelFence, and that placement is the point: the stall a host feels is the whole call, which
                // includes the serial prep before the DAG is dispatched and the epoch fence window's close after it. `LastFenceWallTicks` — what
                // `LastFenceSpanMs` publishes — starts at Prep's Prepare, so it cannot see the serial prep, and a worker-count sweep reading only the span
                // reports a speed-up on a fraction of the interruption. `finally` so a fence that throws still reports how long it blocked the host before
                // it did: the tick is failed either way (#890), but a stall is a stall.
                var stallStart = Stopwatch.GetTimestamp();
                try
                {
                    // RunParallelFence brackets its own serial-prep portion with the WriteTickFence phase marker and dispatches the Fence DAG *outside* it —
                    // the four Fence systems carry their own Engine-Post telemetry, so wrapping the dispatch would double-count them into `writeTickFenceUs`.
                    RunParallelFence(scheduler);
                }
                finally
                {
                    Engine.SetLastFenceStallTicks(Stopwatch.GetTimestamp() - stallStart);
                }
            }
            else
            {
                // EW-01's window is opened INSIDE DatabaseEngine.WriteTickFence and closes when that returns, so a track dispatched afterwards would run
                // OUTSIDE it — while the parallel path runs the same track inside one. Opening a window here holds it across both the fence and the dispatch,
                // so the two fence paths offer the same quiescence, which is what SingleVersion and Transient reads require (AC-05 / SNAP-02: no snapshot to
                // read from, so the guarantee has to be that nothing is writing). ExclusiveWindow keeps a DEPTH rather than a flag precisely so this nests —
                // the inner Open() takes it to 2 and back to 1, and the track still sees an open window.
                using var window = Engine.EpochManager.FenceWindow.Open();
                // Inline span, not InspectorPhase(lambda): a lambda capturing `scheduler` allocated its closure and delegate every tick (#1623 residual).
                using (TyphonEvent.BeginRuntimePhase(TickPhase.WriteTickFence))
                {
                    Engine.WriteTickFenceNoClock(scheduler.CurrentTickNumber, _currentUow?.ChangeSet);
                }

                // The trap #955 closes. DispatchDeferredTracks had exactly ONE call site — inside RunParallelFence — so with EnableParallelFence = false
                // every deferred track silently never executed. That was invisible while the Fence DAG was the only one, because it is not declared in
                // serial mode at all: the loop was empty, so nothing was missing. A second deferred track inherits the trap instead of revealing it.
                _subscriptionsContext.NoteFence();
                scheduler.DispatchDeferredTracks();
            }
        }
        catch (Exception ex)
        {
            // Latched through the scheduler so there is ONE fence-failure verdict however the fence failed, and so the terminal gate in ExecuteCallbacks and
            // the host callback both fire exactly as they do for a phase that threw. Execution then continues to the flush below: TP-01a's other half is
            // that the flush is mandatory, and a partly-run fence's pages are exactly the ones that must not be left un-flushed AND un-logged.
            scheduler.RecordFenceDriverFailure(ex);
        }

        // Flush the UoW to make all Deferred writes (including the tick fence publishes above) durable, then dispose. UoW.Flush in WAL mode calls
        // WalManager.RequestFlush + WaitForDurable(currentLsn), where currentLsn is captured at the moment of the call — so it includes every publish made
        // in WriteTickFence.
        //
        // Timed unconditionally (#CLI-04). The InspectorPhase span below measures the same thing but exists only while the profiler records, so with the
        // profiler off there was no durability number at all and typhon.durability.wait.p99 emitted a hard zero. One Stopwatch pair per tick, on the path
        // that just waited for an fsync, is not a cost worth gating — and a gated measurement is how the metric came to be unsourced in the first place.
        //
        // Caught, like the fence above and for the same reason (#1819): escaping, it skipped the outcome, the terminal notification and the tick count, so a
        // step reported zero ticks for one that ran. A dead WAL is terminal; an expired deadline is not (it is the unit of work's, taken at the tick's start,
        // so a debugger break inside a system spends it on a healthy WAL).
        Exception flushFailure = null;
        var flushStart = Stopwatch.GetTimestamp();
        try
        {
            using (TyphonEvent.BeginRuntimePhase(TickPhase.UowFlush))
            {
                try
                {
                    _currentUow?.Flush();
                }
                finally
                {
                    _currentUow?.Dispose();
                    _currentUow = null;
                    TyphonEvent.EmitRuntimePhaseUoWFlush(scheduler.CurrentTickNumber, 0);

                    // In the `finally`, so a flush that THREW still stamps. SUB-02's fourth clause is about exactly that tick — a flush that fails after
                    // frames were produced has to close every session, because produced-but-unpublished frames leave client baselines ahead of the
                    // clients — and a verifier for it needs to see that the flush was reached at all.
                    _subscriptionsContext.NoteFlush();
                }
            }
        }
        catch (Exception ex)
        {
            flushFailure = ex;
            scheduler.RecordFlushFailure(ex, ex is not TyphonTimeoutException || Engine.WalManager is { HasFatalError: true });
        }
        finally
        {
            // In a `finally` for the same reason the stamp above is: a flush that THREW still waited, and it is the slowest durability event the engine can
            // have. A tick reporting zero because its flush failed would hide exactly the outlier the percentile exists to show. A field write on the tick
            // driver's own thread cannot itself throw, so this cannot displace the flush's exception.
            scheduler.NoteUowFlushMs((float)Stopwatch.GetElapsedTime(flushStart).TotalMilliseconds);
        }

        // Publish this tick's outcome BEFORE the output phase, so a host reading LastTickOutcome from a subscription callback already sees the verdict.
        // Written on EVERY tick under EVERY policy (#567 AC8b) — a stale outcome must never be mistaken for a fresh one. Under Isolate this is always Success:
        // a tick in which a system threw and its branch was skipped completed exactly as that policy promises. Per-system detail stays in SkipReason.
        // A fence phase that threw is its own verdict (#890, design/Runtime/08-strict-tick-abort.md D3): the fence is the work that ends the tick, so there is
        // no "rest of the tick" to cancel and it is never reported as an abort — but it is emphatically not a Success either, and before #890 it WAS, because
        // nothing but per-system telemetry recorded it. Checked after the abort so a tick carrying both keeps naming the user system that started it.
        var tickAborted = scheduler.IsTickAborted;
        var fenceFailed = !tickAborted && scheduler.IsFenceFailed;
        LastTickOutcome = tickAborted ? scheduler.AbortedOutcome
            : fenceFailed ? scheduler.FenceFailureOutcome
            : flushFailure != null
                ? new TickOutcome(scheduler.CurrentTickNumber, TickOutcomeReason.FlushFailure, -1, DagScheduler.FlushDriverName, flushFailure)
            : scheduler.CurrentTickStartFailure is { } startFailure
                ? new TickOutcome(scheduler.CurrentTickNumber, TickOutcomeReason.TickStartFailure, -1, DagScheduler.TickDriverName, startFailure)
            : commandFailure != null
                ? new TickOutcome(scheduler.CurrentTickNumber, TickOutcomeReason.EntityCommandFailure, -1, DagScheduler.TickDriverName, commandFailure)
                : TickOutcome.ForSuccess(scheduler.CurrentTickNumber);

        // Issue #234: compute per-tier budget metrics from this tick's system telemetry, for the next tick's TickContext.
        ComputeTierBudgetMetrics();
        CaptureChunkCosts();

        // Publication is the ONE tick-end act carrying tick-wide "this was a good tick" semantics, so it is the only one of the three that may be skipped on an
        // aborted or fence-failed tick (#567) — the fence and the flush above ran unconditionally and must keep doing so, rule TP-01a.
        if (!tickAborted && !fenceFailed && flushFailure == null)
        {
            // Replication publishes here, after the flush, under the same gate as the compute half PLUS the fault check — SUB-02 makes the two skippable
            // together and only together. The extra condition exists because making a replication failure non-terminal (Track.FailureIsTerminal) removed the
            // signal this gate used to key on: a stage throw latches neither `tickAborted` nor `fenceFailed`, so without it a tick whose compute blew up would
            // publish as though it had succeeded — moving every receiving session's baseline past records it was never sent.
            if (!_subscriptionsContext.Faulted)
            {
                _subscriptionsContext.NotePublish();

                // The frames themselves leave here, and nowhere else. Releasing the committed tick is what makes them sendable, and it happens after the
                // flush above because a frame must never tell a session a story the WAL does not carry (SUB-02).
                _subscriptionsRuntime?.PublishFrames(scheduler.CurrentTickNumber);
            }
            else
            {
                // A replication stage faulted after frames were produced. They describe a tick that will never be published, so they can never be sent —
                // and the sessions holding them would fill their slots and stall. Closing them is SUB-02's fourth clause.
                _subscriptionsRuntime?.DiscardFrames();
            }
        }
        else
        {
            // Aborted, fence-failed, or not known durable (SUB-02: a frame never tells a session a story the WAL does not carry): same reasoning as the faulted case above, and it has to happen on every such tick rather than only on the first, since
            // each one can have produced frames of its own.
            _subscriptionsRuntime?.DiscardFrames();
        }

        if (tickAborted || fenceFailed)
        {
            NotifyTerminalOnce(scheduler);
        }

        // Last statement of the tick, and on EVERY path through it — an aborted or fence-failed tick seals a journal too, because "nothing was computed or
        // published" is an observation that needs a sealed record to be read from, not an absence of one.
        SubscriptionsJournalObserver?.Invoke(_subscriptionsContext);
    }

    /// <summary>The runtime ran its last tick: fails the callers no later tick will serve, then tells the host. Once; timer thread.</summary>
    private void NotifyTerminalOnce(DagScheduler scheduler)
    {
        if (!_tickAbortedNotified)
        {
            // One event for both verdicts: a host that reacts to OnTickAborted by stopping the runtime wants to do exactly that here too, and
            // TickOutcome.Reason tells the two apart.
            // Fires once, on the TickDriver, after the tick has fully drained — so every worker's stores are ordered ahead of the handler reading the outcome.
            // Subsequent ticks never reach here: DagScheduler.ExecuteCallbacks returns early once the abort latch is set.
            _tickAbortedNotified = true;
            // No later tick drains the in-tick queue: its callers are failed now, with the tick's exception, rather than left waiting for a host that may
            // never stop the runtime (#1651).
            CloseInTick(LastTickOutcome.FailedSystemException);
            // Pending steps fault (their ticks will never run) and the run state reports Faulted, before the host's handler — which may FatalStop.
            scheduler.NoteFaulted(LastTickOutcome.FailedSystemException);
            OnTickAborted?.Invoke(this, LastTickOutcome);
        }
    }

    /// <summary>
    /// An exception escaped the tick. Dropped before it had a unit of work, it only needs its outcome. Past that, what matters is whether its flush was
    /// reached: if not, writes may stand that no fence covered, which is a fence failure and terminal (TP-01a); if so the tick is complete and keeps the
    /// outcome its end published. Timer thread.
    /// </summary>
    private void OnTickEscapedInternal(Exception ex, bool bodyReached)
    {
        if (!bodyReached)
        {
            LastTickOutcome = new TickOutcome(Scheduler.CurrentTickNumber, TickOutcomeReason.TickStartFailure, -1, DagScheduler.TickDriverName, ex);
            return;
        }

        var uow = _currentUow;
        _currentUow = null;
        if (uow != null)
        {
            Scheduler.RecordFenceDriverFailure(ex);
            _subscriptionsRuntime?.DiscardFrames();
            try
            {
                uow.Dispose();
            }
            catch (Exception release)
            {
                Scheduler.ReportDriverFailure(release);
            }
        }

        if (Scheduler.IsTickAborted || Scheduler.IsFenceFailed)
        {
            LastTickOutcome = Scheduler.IsTickAborted ? Scheduler.AbortedOutcome : Scheduler.FenceFailureOutcome;
            NotifyTerminalOnce(Scheduler);
        }
    }

    /// <summary>
    /// Parallel cluster tick fence orchestration. Runs on TickDriver. Resets the shared <see cref="FenceContext"/>, drains dormancy wake requests, runs the
    /// serial component-table fences, then triggers ONE <see cref="DagScheduler.DispatchDeferredTracks"/> call. The scheduler walks the four chained Fence-DAG
    /// exec systems (Prep → Migrate → AabbRefresh → Finalize) via the declared <c>.After()</c> edges — each phase's typed <c>Prepare(FenceContext)</c> builds
    /// its plan and sets the dynamic chunk count. Aggregates the highest WAL LSN across tables + Finalize and publishes it via
    /// <see cref="DatabaseEngine.UpdateLastTickFenceLSNAtomic"/>. See <c>claude/design/Spatial/SpatialTiers/01-spatial-clusters.md</c>
    /// §"Parallel migration apply" and rule MD-02 in <c>rules/spatial.md</c>.
    /// </summary>
    private void RunParallelFence(DagScheduler scheduler)
    {
        // WAL + checkpoint are mandatory (ADR-054), so the per-worker ChangeSet cleanup via ReleaseDirtyMarks is always correct here: the checkpoint
        // writes the pages the workers touched. The serial WriteTickFence path is reached only via the EnableParallelFence=false opt-out (call site in
        // OnTickEndInternal).
        var ctx = Engine.FenceContext;

        // EW-01's window covers the WHOLE phase — the serial prep AND the Fence DAG dispatched below — because both mutate the structures the rule names.
        // Opening it enrols the TickDriver thread; each fence worker enrols itself in FencePhaseExecSystemBase.Execute.
        using var window = Engine.EpochManager.FenceWindow.Open();

        // `TickPhase.WriteTickFence` brackets ONLY the serial prep — context reset, dormancy drain, and the serial component-table fences. This is the sole
        // genuinely-serial post-tick fence cost; the Fence DAG dispatched below is four chained systems on the Engine-Post track, each with its own per-system
        // telemetry. Pre-#354 the marker wrapped `DispatchDeferredTracks` too, so `writeTickFenceUs` double-counted the Fence systems' wall-time.
        using (TyphonEvent.BeginRuntimePhase(TickPhase.WriteTickFence))
        {
            ctx.Reset(scheduler.CurrentTickNumber, _currentUow?.ChangeSet, scheduler.WorkerCount, Options.FenceChunkOversubscription, _liveFenceCost,
                Options.EntityMapBulkMinEntriesPerBucket);

            // Drain this engine's dormancy wake requests on TickDriver (single-threaded contract from issue #233).
            Engine.DrainDormancyWakeRequests();

            // Serial table fences on TickDriver. Uses the UoW's ChangeSet (single-thread context).
            //
            // The epoch scope is NOT optional: ProcessTableFence creates a ChunkAccessor over the component segment, which requires one, and the serial
            // WriteTickFenceCore and the worker-side FenceExecSystem both take one for exactly this reason. This path did not, and was reachable only
            // through #837 — a spawn-staging chunk in a table's DirtyBitmap was the sole way to make entryCount non-zero for a cluster archetype, so the
            // accessor was never created and the omission never surfaced. Scoped to the loop alone: an epoch scope pins every page touched inside it for
            // its whole life (EP-01), and the Fence DAG dispatched below takes its own per-worker scopes.
            using (EpochGuard.Enter(Engine.EpochManager))
            {
                foreach (var table in Engine.GetAllComponentTables())
                {
                    if (table.StorageMode == StorageMode.Versioned || table.DirtyBitmap == null)
                    {
                        continue;
                    }

                    long lsn = Engine.ProcessTableFence(table, ctx.TickNumber, ctx.UowChangeSet);
                    if (lsn > ctx.HighestTableLsn)
                    {
                        ctx.HighestTableLsn = lsn;
                    }
                }
            }
        }

        // Dispatch the deferred Engine-Post track (the Fence DAG) — OUTSIDE the WriteTickFence marker (see above). The scheduler walks Prep → Migrate →
        // AabbRefresh → Finalize via the declared `.After()` edges. Each phase's Prepare(ctx) builds its plan from FenceContext and sets RuntimeChunkCount;
        // ShouldRun/Prepare returning 0 skips cleanly with successor fan-out.
        // Stamped immediately before the dispatch, because this ONE call walks Engine-Post and Engine-Subscriptions in order: there is no statement between
        // the Fence DAG and the replication track to stamp from. Track order is a barrier (PH-01), and THAT is what guarantees every fence phase completes
        // before replication's first stage starts — the stamp records the serial fence prep, and the barrier does the rest.
        _subscriptionsContext.NoteFence();
        scheduler.DispatchDeferredTracks();

        // Realms D5: a Closing realm this fence emptied goes now — still inside EW-01's window, after every fence phase.
        Engine.RemoveEmptyClosingRealms();

        ctx.HighestArchetypeLsn = _fenceFinalizeExec.HighestLsn;
        long overall = Math.Max(ctx.HighestTableLsn, ctx.HighestArchetypeLsn);
        if (overall > 0)
        {
            Engine.UpdateLastTickFenceLSNAtomic(overall);
        }

        // Step 14 (D2): the migration cost model charges a frame budget, so it needs the migration phases' CPU-to-span ratio — how many workers' worth of
        // CPU one unit of span bought. Summed across the three phases a migration passes through; a tick that moved nothing leaves the previous value.
        var migrationCpuTicks = _fenceMigrateExec.TotalWallTicks + _fenceIndexMassUpdateExec.TotalWallTicks + _fenceEntityMapUpdateExec.TotalWallTicks;
        var migrationSpanTicks = _fenceMigrateExec.PhaseSpanTicks + _fenceIndexMassUpdateExec.PhaseSpanTicks + _fenceEntityMapUpdateExec.PhaseSpanTicks;
        if (migrationSpanTicks > 0 && migrationCpuTicks > 0)
        {
            Engine.SetLastFenceMigrationParallelism(migrationCpuTicks / (double)migrationSpanTicks);
        }

        // #911 — the fence's own span, published beside the ratio above because they are read together: the summed-CPU figures on the telemetry surface are
        // uninterpretable without the span they were spent in. Pushed rather than pulled for the same reason the parallelism is — the engine has no handle
        // on the runtime, and this is the one place that knows the phase timings.
        Engine.SetLastFenceSpanTicks(LastFenceWallTicks);

        if (Options.AdaptiveFenceCost)
        {
            _liveFenceCost.UpdatePhase(FencePhase.Prep, _fencePrepExec.TotalWallTicks, _fencePrepExec.TotalUnitCount);
            _liveFenceCost.UpdatePhase(FencePhase.Migrate, _fenceMigrateExec.TotalWallTicks, _fenceMigrateExec.TotalUnitCount);
            _liveFenceCost.UpdatePhase(FencePhase.IndexMassUpdate, _fenceIndexMassUpdateExec.TotalWallTicks, _fenceIndexMassUpdateExec.TotalUnitCount);
            _liveFenceCost.UpdatePhase(FencePhase.EntityMapUpdate, _fenceEntityMapUpdateExec.TotalWallTicks, _fenceEntityMapUpdateExec.TotalUnitCount);
            _liveFenceCost.UpdatePhase(FencePhase.AabbRefresh, _fenceAabbRefreshExec.TotalWallTicks, _fenceAabbRefreshExec.TotalUnitCount);
            _liveFenceCost.UpdatePhase(FencePhase.Finalize, _fenceFinalizeExec.TotalWallTicks, _fenceFinalizeExec.TotalUnitCount);
        }
    }

    /// <summary>
    /// Last tick's Prep phase — cell-crossing detection, the relocation throttle and the repair planner.
    /// </summary>
    /// <remarks>
    /// <b>Exposed because a fence measured only at Migrate, IndexMassUpdate and EntityMapUpdate leaves most of its cost unattributed.</b> #872's partition
    /// campaign measured a 128 000-entity fence at 47 ms of which migration accounted for 10.4 ms, and had no instrumentation to say what the other 36.7 ms
    /// was — which made the largest term in the measurement the one nobody could name. Prep, AabbRefresh and Finalize are where it lives, and all three
    /// already keep the counters; only the accessors were missing.
    /// </remarks>
    internal (long SpanTicks, long CpuTicks, long Units, int Chunks) LastPrepStats
        => _fencePrepExec == null
            ? (0, 0, 0, 0)
            : (_fencePrepExec.PhaseSpanTicks, _fencePrepExec.TotalWallTicks, _fencePrepExec.TotalUnitCount, _fencePrepExec.PlanForTest.ChunkCount);

    /// <summary>Last tick's IndexMoves phase (#1346): span, chunk CPU, events applied, chunks — the shadow drain's index moves on the workers.</summary>
    internal (long SpanTicks, long CpuTicks, long Units, int Chunks) LastIndexMovesStats
        => _fenceIndexMovesExec == null
            ? default
            : (_fenceIndexMovesExec.PhaseSpanTicks, _fenceIndexMovesExec.TotalWallTicks, _fenceIndexMovesExec.TotalUnitCount,
               _fenceIndexMovesExec.PlanForTest.ChunkCount);

    /// <summary>Last tick's IndexMoves Prepare — the batches' sort and cut, serial — in <see cref="Stopwatch"/> ticks; part of its span.</summary>
    internal long LastIndexMovesSerialTicks => _fenceIndexMovesExec?.LastSerialPrepareTicks ?? 0;

    /// <summary>Last tick's AabbRefresh phase — cluster bound recompute, drift detection and the outlier guard.</summary>
    /// <inheritdoc cref="LastPrepStats" path="/remarks"/>
    internal (long SpanTicks, long CpuTicks, long Units, int Chunks) LastAabbRefreshStats
        => _fenceAabbRefreshExec == null
            ? (0, 0, 0, 0)
            : (_fenceAabbRefreshExec.PhaseSpanTicks,
               _fenceAabbRefreshExec.TotalWallTicks,
               _fenceAabbRefreshExec.TotalUnitCount,
               _fenceAabbRefreshExec.PlanForTest.ChunkCount);

    /// <summary>Last tick's Finalize phase — bookkeeping clear, dormancy sweep, cluster finalization and the WAL emit.</summary>
    /// <inheritdoc cref="LastPrepStats" path="/remarks"/>
    internal (long SpanTicks, long CpuTicks, long Units, int Chunks) LastFinalizeStats
        => _fenceFinalizeExec == null
            ? (0, 0, 0, 0)
            : (_fenceFinalizeExec.PhaseSpanTicks,
               _fenceFinalizeExec.TotalWallTicks,
               _fenceFinalizeExec.TotalUnitCount,
               _fenceFinalizeExec.PlanForTest.ChunkCount);

    /// <summary>Last tick's Migrate phase, in the same shape. Needed to compare the inline EntityMap path against the staged one: the inline path's cost
    /// lands here, the staged path's in <see cref="LastEntityMapUpdateStats"/>.</summary>
    internal (long SpanTicks, long CpuTicks, long Units, int Chunks) LastMigrateStats
        => _fenceMigrateExec == null
            ? (0, 0, 0, 0)
            : (_fenceMigrateExec.PhaseSpanTicks, _fenceMigrateExec.TotalWallTicks, _fenceMigrateExec.TotalUnitCount, _fenceMigrateExec.PlanForTest.ChunkCount);

    /// <summary>Last tick's EntityMapUpdate phase, in the same shape as <see cref="LastIndexMassUpdateStats"/> (#872 step 7).</summary>
    internal (long SpanTicks, long CpuTicks, long Units, int Chunks) LastEntityMapUpdateStats
        => _fenceEntityMapUpdateExec == null
            ? (0, 0, 0, 0)
            : (_fenceEntityMapUpdateExec.PhaseSpanTicks,
               _fenceEntityMapUpdateExec.TotalWallTicks,
               _fenceEntityMapUpdateExec.TotalUnitCount,
               _fenceEntityMapUpdateExec.PlanForTest.ChunkCount);

    /// <summary>
    /// Last tick's IndexMassUpdate phase: summed per-chunk wall time in <see cref="Stopwatch"/> ticks, entries applied, and chunks dispatched.
    /// </summary>
    /// <remarks>
    /// Exposed so <c>AC-6.5</c> can be measured on the PHASE rather than on the primitive underneath it. Hand-rolling W threads around
    /// <c>BTree.UpdateValues</c> measures the descent's scaling and misses everything the phase actually pays for: the planner choosing its own chunk count
    /// from the cost model, bin-packing, dependency resolution, the per-chunk ChangeSet and EpochGuard, and the barriers either side.
    /// </remarks>
    internal (long SpanTicks, long CpuTicks, long Units, int Chunks) LastIndexMassUpdateStats
        => _fenceIndexMassUpdateExec == null
            ? (0, 0, 0, 0)
            : (_fenceIndexMassUpdateExec.PhaseSpanTicks,
               _fenceIndexMassUpdateExec.TotalWallTicks,
               _fenceIndexMassUpdateExec.TotalUnitCount,
               _fenceIndexMassUpdateExec.PlanForTest.ChunkCount);

    /// <summary>
    /// Last tick's fence from the start of Prep's Prepare to the end of the last phase that dispatched a chunk — the six spans PLUS the scheduler's gaps
    /// between them. The sum of the six is what the partitioning costs; this is what the host waits.
    /// </summary>
    internal long LastFenceWallTicks
    {
        get
        {
            if (_fencePrepExec == null)
            {
                return 0;
            }

            var start = _fencePrepExec.PhaseStartTicks;
            var end = Math.Max(
                Math.Max(Math.Max(_fenceFinalizeExec.PhaseEndTicks, _fenceAabbRefreshExec.PhaseEndTicks), _fenceIndexMovesExec.PhaseEndTicks),
                Math.Max(Math.Max(_fenceEntityMapUpdateExec.PhaseEndTicks, _fenceIndexMassUpdateExec.PhaseEndTicks),
                    Math.Max(_fenceMigrateExec.PhaseEndTicks, _fencePrepExec.PhaseEndTicks)));
            return start > 0 && end > start ? end - start : 0;
        }
    }

    /// <summary>
    /// Last tick's serial steps inside the phases, in <see cref="Stopwatch"/> ticks: the #886 Prep tails (Migrate's Prepare — the sliced archetypes'
    /// drain-order sort among them since #910; every archetype's sort is the <c>PrepSortMs</c> sub-span), the merge and leaf-snap (index Prepare), the
    /// merge and bucket partition (EntityMap Prepare), and the WAL emit summed over every archetype Finalize handled. Each is a piece of a phase span that
    /// no worker count can shrink, which is why they are reported apart from the spans.
    /// </summary>
    internal (long MigrateTail, long IndexMerge, long EntityMapMerge, long FinalizeEmit, long FinalizeAppend) LastFenceSerialTicks
    {
        get
        {
            if (_fenceMigrateExec == null)
            {
                return (0, 0, 0, 0, 0);
            }

            long emit = 0;
            long append = 0;
            var states = Engine._archetypeStates;
            if (states != null)
            {
                for (var aid = 0; aid < states.Length; aid++)
                {
                    var cs = states[aid]?.ClusterState;
                    if (cs != null)
                    {
                        emit += cs.LastTickFinalizeEmitTicks;
                        append += cs.LastTickFinalizeAppendTicks;
                    }
                }
            }

            return (_fenceMigrateExec.LastTailTicks, _fenceIndexMassUpdateExec.LastSerialPrepareTicks, _fenceEntityMapUpdateExec.LastSerialPrepareTicks,
                emit, append);
        }
    }

    /// <summary>
    /// Last tick's per-chunk sort CPU in the Migrate phase's <c>OnAfterChunk</c>, in <see cref="Stopwatch"/> ticks summed over the chunks: the index runs,
    /// the EntityMap runs, the dirty-delta grouping. Worker time, not span — the chunks run in parallel — reported so the sorts can be A/B'd.
    /// </summary>
    internal (long IndexSort, long MapSort, long DirtySort) LastFenceChunkSortTicks => _fenceMigrateExec?.ChunkSortTicks ?? default;

    /// <summary>
    /// Aggregate per-system telemetry by tier for <see cref="TierBudgetMetrics"/> (issue #234). Each system's <see cref="SystemTelemetry.DurationUs"/> is
    /// attributed to the tier(s) in its <see cref="SystemDefinition.TierFilter"/>. Multi-tier systems contribute equally to each matching tier.
    /// </summary>
    private void ComputeTierBudgetMetrics()
    {
        var metrics = new TierBudgetMetrics { BudgetMs = 1000f / Options.BaseTickRate };

        for (int i = 0; i < Scheduler.AllSystemCount; i++)
        {
            ref var t = ref Scheduler.GetCurrentSystemMetrics(i);
            if (t.WasSkipped || t.FirstChunkGrabTick == 0)
            {
                continue;
            }

            // DurationUs hasn't been computed yet (ComputeAndRecordTelemetry runs after OnTickEndInternal).
            // Compute from raw Stopwatch ticks directly.
            long durationTicks = t.LastChunkDoneTick - t.FirstChunkGrabTick;
            if (durationTicks <= 0)
            {
                continue; // Defensive: skip systems with unset or corrupted timestamps
            }
            float costMs = (float)((double)durationTicks / Stopwatch.Frequency * 1000.0);
            metrics.TotalCostMs += costMs;

            var tier = Scheduler.Systems[i].TierFilter;
            if (tier == SimTier.All || tier == SimTier.None)
            {
                // Non-tier-filtered systems contribute to total but not per-tier buckets
                continue;
            }

            int tierCount = tier.TierCountOf();
            float costPerTier = tierCount > 1 ? costMs / tierCount : costMs;
            int entitiesPerTier = tierCount > 1 ? t.EntitiesProcessed / tierCount : t.EntitiesProcessed;

            if (((byte)tier & (byte)SimTier.Tier0) != 0) { metrics.Tier0CostMs += costPerTier; metrics.Tier0EntityCount += entitiesPerTier; }
            if (((byte)tier & (byte)SimTier.Tier1) != 0) { metrics.Tier1CostMs += costPerTier; metrics.Tier1EntityCount += entitiesPerTier; }
            if (((byte)tier & (byte)SimTier.Tier2) != 0) { metrics.Tier2CostMs += costPerTier; metrics.Tier2EntityCount += entitiesPerTier; }
            if (((byte)tier & (byte)SimTier.Tier3) != 0) { metrics.Tier3CostMs += costPerTier; metrics.Tier3EntityCount += entitiesPerTier; }
        }

        metrics.UtilizationRatio = metrics.BudgetMs > 0 ? metrics.TotalCostMs / metrics.BudgetMs : 0f;
        _previousTickMetrics = metrics;
    }

    /// <summary>
    /// Reads the <c>(ActiveClusterIds, ActiveClusterCount)</c> pair as a usable snapshot — #582 face 2.
    /// </summary>
    /// <remarks>
    /// The pair is mutated by committing workers while other workers walk it, with nothing excluding the overlap. `AddToActiveList` releases the grown
    /// array before the count; this acquires them in the mirror order, so the array is never older than the count and `count &lt;= array.Length` holds.
    /// Loading the array first — which three call sites used to do — admits a plain interleaving that needs no reordering to fault: read the old
    /// length-16 array, a concurrent spawn resizes and bumps the count, read the count as 17, index 16 of the old array.
    /// <para>
    /// This makes the pair CONSISTENT. The walk is safe against a concurrent destroy for another reason: within a tick nothing removes from the list — a
    /// cluster a destroy empties is reclaimed at the fence (#582 face 1, CLUSTERWALK-01).
    /// </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int[] ReadActiveClusterList(ArchetypeClusterState cs, out int count) => cs.ReadActiveClusterList(out count);

    /// <remarks>
    /// A start that throws undoes what it did, and the scheduler then fails the system without calling the end hook (CD-04, RT-02): its transaction taken
    /// back out of the slot and disposed, its entity list returned, its lifecycle span closed. Nothing is left for an end to find, so an end never has to
    /// guess whose transaction the slot holds.
    /// </remarks>
    private TickContext OnSystemStartInternal(int sysIdx, int workerId)
    {
        if (!_systemEverStarted[sysIdx])
        {
            _systemEverStarted[sysIdx] = true;
        }

        // RT-02 (#879): a run starting while one of the same system is live — a system completed twice, its tick ended early and the next one started it
        // again — would overwrite the live run's transaction, and the live run's end would then commit and dispose the new one under it. Refused before
        // anything is touched: the system fails and the tick ends failed instead of aliasing a transaction.
        if (Volatile.Read(ref _systemTransactions[sysIdx]) != null)
        {
            LogSystemStartedOverALiveRun(Scheduler.Systems[sysIdx].Name, Scheduler.CurrentTickNumber, workerId);
            throw new InvalidOperationException($"System '{Scheduler.Systems[sysIdx].Name}' started while a run of it was still live (RT-02)");
        }

        Transaction installed = null;
        try
        {
            return StartSystemRun(sysIdx, workerId, ref installed);
        }
        catch
        {
            if (installed != null)
            {
                // Taken back only if still ours: a concurrent start refused by the CAS left the slot alone.
#pragma warning disable TYPHON004 // the slot's own transaction is taken back here and disposed just below; another run's is left alone
                _ = Interlocked.CompareExchange(ref _systemTransactions[sysIdx], null, installed);
#pragma warning restore TYPHON004
                installed.Dispose();
                _systemEntityLists[sysIdx].Return();
                _systemEntityLists[sysIdx] = default;
            }

            _systemQueryPlanStartTicks[sysIdx] = 0;
            TyphonEvent.EmitRuntimeTransactionLifecycleEnd(false);
            throw;
        }
    }

    private TickContext StartSystemRun(int sysIdx, int workerId, ref Transaction installed)
    {
        TyphonEvent.BeginRuntimeTransactionLifecycleTls((ushort)sysIdx);

        // P2 of umbrella #342 — emit the catalog descriptor for this view's query identity (see OnParallelQueryPrepare for the parallel-path analogue).
        // Tracker dedups across the session.
        if (_systemViews[sysIdx] != null && TelemetryConfig.QueryActive)
        {
            _systemViews[sysIdx].EmitDescriptorIfNeeded();
            // Capture the per-tick QueryPlan start ts; OnSystemEndInternal emits the span with this start and Stopwatch.GetTimestamp() as end.
            // Pull-mode views never go through BuildPlan, so the Execution Inspector would be empty without this synthetic bracket.
            _systemQueryPlanStartTicks[sysIdx] = Stopwatch.GetTimestamp();
        }

        // RT-1: one run of this system, and its one selection — the cellAmortize bucket is keyed on the run count. Stored where the parallel path keeps its
        // own, so every materialization (BuildFullViewEntitySet, the change-filter fallback) reads the same clusters.
        _systemRunCount[sysIdx]++;
        if (_systemViews[sysIdx] != null)
        {
            var selected = SelectDispatchClusters(sysIdx, EffectiveTier(sysIdx), out var selectedCount);
            _systemTierClusterIds[sysIdx] = selected;
            _dispatchClusterIds[sysIdx] = selected;
            _dispatchClusterCount[sysIdx] = selected != null ? selectedCount : 0;
        }

        // Create a Transaction on the CALLING THREAD (worker thread).
        // This respects Transaction's single-thread affinity constraint.
        // With a ChangeSet of its own (PS-05a, #1653): systems the DAG runs side by side each have a live transaction of the tick's unit of work, on their
        // own workers, and the shared ChangeSet takes one writer at a time. Shared, two systems dirtying pages at once corrupted it; the guard now refuses it.
        var tx = _currentUow.CreateConcurrentTransaction();
        tx.MarkRuntimeOwned();   // the system's own transaction: inside the DAG by construction (#1651)
        if (Interlocked.CompareExchange(ref _systemTransactions[sysIdx], tx, null) != null)
        {
            tx.Dispose();
            LogSystemStartedOverALiveRun(Scheduler.Systems[sysIdx].Name, Scheduler.CurrentTickNumber, workerId);
            throw new InvalidOperationException($"System '{Scheduler.Systems[sysIdx].Name}' started while a run of it was still live (RT-02)");
        }

        installed = tx;

        // #197: Build entity set based on input View and change filter
        TickEntities entities;
        var hasChangeFilter = _systemViews[sysIdx] != null && _systemChangeFilterTables[sysIdx] != null;
        if (hasChangeFilter)
        {
            var list = BuildFilteredEntitySet(sysIdx);
            _systemEntityLists[sysIdx] = list;
            entities = list;
        }
        else if (_systemViews[sysIdx] != null)
        {
            var list = BuildFullViewEntitySet(sysIdx);
            _systemEntityLists[sysIdx] = list;
            entities = list;
        }
        else
        {
            entities = PooledEntityList.Empty;
        }

        // #198: Record entity counts into per-system telemetry
        ref var metrics = ref Scheduler.GetCurrentSystemMetrics(sysIdx);
        var entityCount = entities.Count;
        metrics.EntitiesProcessed = entityCount;
        if (hasChangeFilter && _systemViews[sysIdx] != null)
        {
            metrics.EntitiesSkippedByChangeFilter = _systemViews[sysIdx].Count - entityCount;
        }

        // DSEL-05 (#908): the selection a serial QuerySystem's entities came from, handed over as the parallel path hands its chunk's — one cluster walk serves
        // both. Locals, so _dispatchClusterIds keeps its "null is the whole view" meaning for BuildFullViewEntitySet.
        int[] clusterIds = null;
        var clusterCount = 0;
        if (_systemViews[sysIdx] != null && _systemClusterStates[sysIdx] is { } clusterState)
        {
            clusterIds = _dispatchClusterIds[sysIdx];
            clusterCount = _dispatchClusterCount[sysIdx];
            if (clusterIds == null)
            {
                // Nothing narrows the system: the whole active list, read once as a pair (CLUSTERWALK-02).
                clusterIds = clusterState.ReadActiveClusterList(out clusterCount);
            }
        }

        float amortizedDt = AmortizedDeltaTimeFor(sysIdx);
        return new TickContext
        {
            TickNumber = Scheduler.CurrentTickNumber,
            WorldTick = Scheduler.CurrentWorldTick,
            DeltaTime = _currentDeltaTime,
            WallDeltaTime = _currentWallDeltaTime,
            HeldBefore = _currentHeldBefore,
            AmortizedDeltaTime = amortizedDt,
            Transaction = tx,
            // The transaction is an EntityAccessor: a body written over ctx.Accessor runs on every dispatch path (DSEL-05).
            Accessor = tx,
            ClusterIds = clusterIds,
            StartClusterIndex = 0,
            EndClusterIndex = clusterCount,
            CreateSideTransaction = _createSideTxDelegate,
            Entities = entities,
            ConsumedQueues = _systemConsumedQueues[sysIdx],
            TierBudgetMetrics = _previousTickMetrics,
            SpatialGrid = new SpatialGridAccessor(Engine?.Realm0Grid),
            Realms = new RealmsAccessor(Engine?.RealmTable, amortizedDt, _systemStrided[sysIdx]),
            Subscriptions = _subscriptionsRuntime?.CommandsFor(workerId),
            CommandBuffer = _entityCommands,
            WorkerId = workerId,
            // Single-invocation system: one chunk, index 0. Left at the default 0 before #860, which made the documented slicing formula
            // (start = ChunkIndex * len / ChunkCount) divide by zero for any non-chunked system that used it.
            ChunkCount = 1
        };
    }

    private void OnSystemEndInternal(int sysIdx, bool success)
    {
        EmitSchedulerSystemArchetypeIfActive(sysIdx);

        // P7 follow-up of umbrella #342 — emit one QueryPlan span per (system, tick) bracketing the system body.
        // Without this, pull-mode/system-input views (the common AntHill case: tx.Query<Ant>().ToView()) never produce QueryPlan events at consumption time,
        // and the Workbench Execution Inspector stays empty.
        var planStart = _systemQueryPlanStartTicks[sysIdx];
        if (planStart != 0)
        {
            if (_systemViews[sysIdx] != null && TelemetryConfig.QueryActive)
            {
                _systemViews[sysIdx].EmitPerTickQueryPlan(planStart, Stopwatch.GetTimestamp(), (ushort)sysIdx);
            }
            _systemQueryPlanStartTicks[sysIdx] = 0;
        }

        // Taken exactly once (RT-02, #879): a second end of one run finds the slot empty, and is counted instead of ending whatever run holds it next.
        var tx = Interlocked.Exchange(ref _systemTransactions[sysIdx], null);
        if (tx == null)
        {
            if (_systemEverStarted[sysIdx])
            {
                Interlocked.Increment(ref _duplicateSystemEnds);
                LogDuplicateSystemEnd(Scheduler.Systems[sysIdx].Name, Scheduler.CurrentTickNumber, Environment.CurrentManagedThreadId);
            }

            return;
        }

        try
        {
            if (success)
            {
                tx.Commit();
            }
            else
            {
                tx.Rollback();
            }
        }
        finally
        {
            tx.Dispose();
            TyphonEvent.EmitRuntimeTransactionLifecycleEnd(success);

            // #197: Return pooled entity list to ArrayPool
            _systemEntityLists[sysIdx].Return();
            _systemEntityLists[sysIdx] = default;
        }
    }

    // Workbench Data Flow module (#327): per-(system, archetype) entity-touch rollup.
    // Fires once per system per tick from OnSystemEndInternal, after all parallel-query chunks have completed.
    // Skip when (a) the gate is off, (b) the system isn't bound to a single archetype (callbacks, multi-archetype scans),
    // or (c) the system did no useful work this tick (skipped or zero entities).
    private void EmitSchedulerSystemArchetypeIfActive(int sysIdx)
    {
        if (!TelemetryConfig.SchedulerArchetypeTouchesActive)
        {
            return;
        }

        var archetypeId = _systemArchetypeIds[sysIdx];
        if (archetypeId == ushort.MaxValue)
        {
            return;
        }

        ref var metrics = ref Scheduler.GetCurrentSystemMetrics(sysIdx);
        var entityCount = metrics.EntitiesProcessed;
        if (entityCount <= 0)
        {
            return;
        }

        var startTs = metrics.FirstChunkGrabTick;
        var endTs = metrics.LastChunkDoneTick;
        if (startTs <= 0 || endTs <= 0 || endTs < startTs)
        {
            return;
        }

        var chunkCount = Scheduler.Systems[sysIdx].TotalChunks;
        TyphonEvent.EmitSchedulerSystemArchetype(startTs, endTs, sysIdx, archetypeId, entityCount, chunkCount);
    }
}
