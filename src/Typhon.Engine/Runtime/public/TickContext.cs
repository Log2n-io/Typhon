using JetBrains.Annotations;
using System;
using System.Collections.Generic;
using Typhon.Schema.Definition;
using System.Diagnostics;

namespace Typhon.Engine;

/// <summary>
/// Factory for side-transactions created from a <see cref="TickContext"/>. The <paramref name="discipline"/> selects the
/// commit discipline for SingleVersion-layout writes (<see cref="CommitDiscipline.TickFence"/> default, or
/// <see cref="CommitDiscipline.Commit"/> for zero-loss, atomic, commit-scoped writes).
/// </summary>
[PublicAPI]
public delegate Transaction SideTransactionFactory(DurabilityMode mode, CommitDiscipline discipline = CommitDiscipline.TickFence);

/// <summary>
/// Context passed to CallbackSystem and QuerySystem delegates during tick execution.
/// Provides a valid <see cref="Transaction"/> for entity operations and a factory for side-transactions.
/// </summary>
/// <remarks>
/// <para>
/// Each CallbackSystem/QuerySystem receives its own TickContext with a dedicated <see cref="Transaction"/>
/// created on the worker thread (respecting Transaction's single-thread affinity).
/// The Transaction is committed automatically after the system completes — systems must NOT commit or dispose it.
/// </para>
/// <para>
/// Pipeline systems do NOT receive TickContext — they use an <see cref="System.Action{T1,T2}"/> and access entity data
/// through Gather/Scatter pipelines (separate mechanism).
/// </para>
/// </remarks>
[PublicAPI]
public struct TickContext
{
    /// <summary>Monotonically increasing tick number (0-based), within this session: it starts again at 0 when the database is reopened.</summary>
    public long TickNumber { get; init; }

    /// <summary>
    /// This tick as a world tick (#1495): <see cref="TickNumber"/> plus the ticks earlier sessions of this database completed
    /// (<see cref="DatabaseEngine.WorldTickBase"/>). Stamp persisted deadlines with it, not with <see cref="TickNumber"/>, which restarts at 0 on reopen.
    /// Exact across a clean close; after a crash it resumes at the clock of the last durable write, so a deadline a crash kept is judged against the clock
    /// that stamped it (TICK-01).
    /// </summary>
    public long WorldTick { get; init; }

    /// <summary>
    /// The simulation step, in seconds: <c>1 / BaseTickRate</c>, on every tick that runs — the first one included — whatever the time scale, the overload
    /// multiplier or the wall time since the previous tick (#1695, rule TC-04). Zero outside a tick (<c>OnShutdown</c>).
    /// </summary>
    /// <remarks>
    /// <para><b>A fixed step, not a measurement.</b> The engine is tick-count native — divisors, dormancy, quarantine, replication's per-tick velocity all
    /// count ticks — so the time scale and the overload response (time dilation) stretch the WALL interval between ticks and never the step: slow motion and
    /// fast forward slow or speed up tick-count logic and <c>dt</c>-based logic together, and a 30 s pause does not integrate 30 s in one step. Move entities
    /// by this (or <see cref="AmortizedDeltaTime"/>), never by <see cref="WallDeltaTime"/>, which would teleport them under overload.</para>
    /// <para>"How long since the last tick" in wall time is <see cref="WallDeltaTime"/>.</para>
    /// </remarks>
    public float DeltaTime { get; init; }

    /// <summary>
    /// Wall time in seconds since the previous tick started — a measurement, the held span included when the runtime was paused between the two (see
    /// <see cref="HeldBefore"/>). Zero on the first tick and outside a tick (#1695).
    /// </summary>
    /// <remarks>For wall-clock logic — a real-time cooldown, a rate limit, telemetry. Not for integration: see <see cref="DeltaTime"/>.</remarks>
    public float WallDeltaTime { get; init; }

    /// <summary>True on the first tick after the runtime was held (paused) — <see cref="WallDeltaTime"/> then includes the time held (#1695).</summary>
    public bool HeldBefore { get; init; }

    /// <summary>
    /// Transaction for this system's entity operations (Spawn, Open, OpenMut, Query, etc.).
    /// Created on the current worker thread. Valid only during this system's execution.
    /// Do NOT Commit or Dispose — the scheduler manages the Transaction lifecycle.
    /// Null when running without a DatabaseEngine (standalone scheduler tests).
    /// </summary>
    public Transaction Transaction { get; init; }

    /// <summary>
    /// The accessor a system body reads and writes through. For a parallel QuerySystem that writes no Versioned component, the worker's own EntityAccessor
    /// (Open/OpenMut with warm ChunkAccessor caches, no per-entity dictionary); wherever the system has a <see cref="Transaction"/>, that transaction, which is an
    /// EntityAccessor. So one body works on every dispatch path (DSEL-05). Null only for a system with neither, a chunked callback.
    /// </summary>
    public EntityAccessor Accessor { get; init; }

    /// <summary>
    /// Filtered entity set for this system's execution.
    /// <list type="bullet">
    /// <item><description>CallbackSystem: empty (no entity input)</description></item>
    /// <item><description>QuerySystem/PipelineSystem without changeFilter: full View entity set</description></item>
    /// <item><description>QuerySystem/PipelineSystem with changeFilter: dirty entities ∪ Added (only entities whose filtered components were written since last tick)</description></item>
    /// </list>
    /// The backing array is pooled — do not hold references beyond the system's Execute scope.
    /// <para>Built before the system runs and bound to no transaction: an entity the system destroys during this execution stays in it. Test
    /// <c>IsAlive</c> before acting on one after a destroy. A cluster walk through <see cref="Transaction"/> does skip its own destroys (CLUSTERWALK-04); with
    /// per-chunk transactions, a destroy made by another chunk's transaction stays visible until it commits.</para>
    /// </summary>
    public TickEntities Entities { get; init; }

    /// <summary>
    /// Event queues this system consumes. Null if the system has no consumed queues.
    /// Cast to <see cref="EventQueue{T}"/> and call <c>Drain(span)</c> to read events; size the span from <c>Count</c>, which a short span throws on.
    /// </summary>
    public EventQueueBase[] ConsumedQueues { get; init; }

    /// <summary>
    /// Creates a side-transaction with the specified durability mode.
    /// Side-transactions commit independently and are NOT visible to the main tick Transaction (snapshot isolation — the main Transaction's TSN is fixed at
    /// creation).
    /// The caller owns the returned Transaction and must Dispose it.
    /// </summary>
    /// <remarks>
    /// Use for economy-critical operations (trades, purchases, progression) that must be durable immediately, independent of the main tick's commit.
    /// Pass <see cref="CommitDiscipline.Commit"/> to make SingleVersion-layout writes zero-loss, atomic and commit-scoped (no revision chain).
    /// Null when running without a DatabaseEngine.
    /// </remarks>
    public SideTransactionFactory CreateSideTransaction { get; init; }

    /// <summary>
    /// Inclusive start index into <see cref="ClusterIds"/> for this worker's assigned cluster range. Used by cluster-native systems that iterate
    /// via <c>ctx.Accessor.GetClusterEnumerator&lt;TArch&gt;(ctx.ClusterIds, ctx.StartClusterIndex, ctx.EndClusterIndex)</c> for 2-3 ns/entity performance.
    /// Default 0.
    /// </summary>
    /// <remarks>
    /// <para>Before issue #231 this range indexed directly into <c>ArchetypeClusterState.ActiveClusterIds</c>. After #231 it indexes
    /// into <see cref="ClusterIds"/>, which points at either the full <c>ActiveClusterIds</c> (for <see cref="SimTier.All"/> systems) or a per-tier cluster
    /// list (for tier-filtered systems). Game code that passed <c>ctx.StartClusterIndex</c> / <c>ctx.EndClusterIndex</c> to the old two-argument
    /// <c>GetClusterEnumerator(int, int)</c> overload must migrate to the new three-argument overload that takes <see cref="ClusterIds"/> explicitly.</para>
    /// <para>A serial QuerySystem over a cluster archetype gets its whole selection, <c>0</c> to its count (DSEL-05, #908). An empty range with a non-null
    /// <see cref="ClusterIds"/> selects no cluster; with a null one the system has no cluster partition.</para>
    /// </remarks>
    public int StartClusterIndex { get; init; }

    /// <summary>Exclusive end index into <see cref="ClusterIds"/> for this worker's assigned cluster range.</summary>
    /// <remarks>Equal to <see cref="StartClusterIndex"/> when the selection holds no cluster.</remarks>
    public int EndClusterIndex { get; init; }

    /// <summary>
    /// Source array for the <see cref="StartClusterIndex"/> / <see cref="EndClusterIndex"/> partition (issue #231).
    /// Points at <see cref="ArchetypeClusterState.ActiveClusterIds"/> for systems with no tier filter, or at a per-tier (or per-bucket, for <c>cellAmortize</c>)
    /// cluster list for tier-filtered systems, on the serial path as on the parallel one (DSEL-05). Null when the system has no view or its archetype has no
    /// cluster state.
    /// </summary>
    public int[] ClusterIds { get; init; }

    /// <summary>
    /// Elapsed time in seconds since the last tick this system processed the work it is about to process (issue #231, #1293) — the effective integration step
    /// for movement, decay, or a state machine that advances once per cycle. Equal to <see cref="DeltaTime"/> for a system that runs every tick over its whole
    /// selection; otherwise <c>DeltaTime × TickDivisor × CellAmortize</c>. Exact: <see cref="DeltaTime"/> is the fixed simulation step (#1695), so this is
    /// the simulation time one pass of this system covers, whatever the wall clock did.
    /// </summary>
    /// <remarks>
    /// <b>Use this, not <see cref="DeltaTime"/>, for anything that integrates.</b> The two coincide only for an undivided, unamortized system, and the
    /// difference is silent: a system at <c>TickDivisor 10</c> integrating by <see cref="DeltaTime"/> advances at a tenth of real time with nothing raised.
    /// Both strides count, and they multiply rather than compete — the divisor skips whole runs, <c>cellAmortize</c> skips clusters within a run — so a
    /// cluster in a <c>TickDivisor 2</c> + <c>cellAmortize 3</c> system is revisited every six ticks and steps by six periods (DSEL-03).
    /// </remarks>
    public float AmortizedDeltaTime { get; init; }

    /// <summary>
    /// Per-tier cost and entity count metrics from the previous tick (issue #234). Available to all systems — primarily consumed by <c>TierAssignment</c>
    /// <see cref="CallbackSystem"/> for adaptive tier boundary adjustment. Zero on the first tick (no previous-tick data).
    /// </summary>
    public TierBudgetMetrics TierBudgetMetrics { get; init; }

    /// <summary>
    /// Sentinel <see cref="WorkerId"/> for a context that is <b>not</b> executing on a scheduler worker — the runtime lifecycle hooks
    /// (<c>OnFirstTick</c>, <c>OnShutdown</c>), which run on the tick thread or the caller's thread rather than on a dispatched worker.
    /// </summary>
    /// <remarks>
    /// Deliberately negative so that indexing a per-worker array with it throws instead of silently aliasing worker 0 (#860). Code that indexes
    /// per-worker storage by <see cref="WorkerId"/> must either be unreachable from a lifecycle hook or handle this value explicitly.
    /// </remarks>
    public const int NonWorkerId = -1;

    /// <summary>
    /// Worker slot for the thread executing this system chunk. Use it to index per-worker data structures (per-worker scratch buffers, accumulators)
    /// without any synchronization.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Range is <c>[0, WorkerCount]</c> — inclusive of the upper bound</b>, so per-worker arrays must be sized
    /// <see cref="DagScheduler.WorkerSlotCount"/>, not <c>WorkerCount</c>. Slots <c>[0, WorkerCount)</c> are the pool's worker threads; the extra slot
    /// <see cref="DagScheduler.DispatcherWorkerId"/> belongs to the dispatcher (timer) thread, which runs a system body when a skipped root chains its
    /// successor into <c>ExecuteInline</c>. The dispatcher slot is disjoint from every worker slot by construction, which is what makes it safe to write
    /// without synchronization — see <see cref="DagScheduler.DispatcherWorkerId"/> for why disjointness, not quiescence, is the guarantee.
    /// </para>
    /// <para>
    /// <b>Single-worker runtimes never produce the dispatcher slot.</b> <c>WorkerCount == 1</c> takes <c>ExecuteTickSingleThreaded</c>, which runs the
    /// whole tick inline on the tick thread and stamps slot 0 — truthfully, since that thread is the one and only worker. The dispatcher slot arises
    /// only from multi-worker track dispatch. Size per-worker arrays by <see cref="DagScheduler.WorkerSlotCount"/> regardless, so the same code is
    /// correct under both.
    /// </para>
    /// <para>
    /// Contexts handed to the runtime lifecycle hooks (<c>OnFirstTick</c>, <c>OnShutdown</c>) carry <see cref="NonWorkerId"/> instead — those run on the
    /// tick thread or on whichever thread called <c>Shutdown</c>, outside system dispatch entirely, so no slot belongs to them.
    /// </para>
    /// <para>
    /// <b>Withdrawn in #860:</b> this used to be documented as "for non-parallel systems, always 0", and four of the six construction sites left it at
    /// the default 0 — so every thread claimed slot 0 and per-worker partitioning aliased instead of separating. A non-parallel system now reports
    /// whichever pool worker picked it up that tick, which varies from tick to tick. Code that read <c>perWorker[0]</c> on the strength of the old
    /// wording must aggregate across all slots instead.
    /// </para>
    /// </remarks>
    public int WorkerId { get; init; }

    /// <summary>
    /// Opens a writer on <paramref name="queue"/> bound to this context's worker slot (#861). Resolve it once per system body and push through it.
    /// </summary>
    /// <remarks>
    /// This is the only supported way to produce events: it supplies <see cref="WorkerId"/> for you, so a producer cannot accidentally write another
    /// worker's segment. Calling it from a lifecycle hook throws — those contexts carry <see cref="NonWorkerId"/> and own no segment.
    /// </remarks>
    /// <typeparam name="T">The event type.</typeparam>
    /// <param name="queue">The queue to produce into, or null for a no-op writer — the <c>queue?.Push(...)</c> idiom, kept working.
    /// The system should declare the queue via <c>WritesEvents</c> / <c>produces:</c>.</param>
    public readonly EventWriter<T> Writer<T>(EventQueue<T> queue)
    {
        if (queue == null)
        {
            return default;
        }
        SystemAccessValidator.AssertEventWrite(queue);   // DV-01 (#1650): an undeclared producer derives no producer→consumer edge
        return queue.GetWriter(WorkerId);
    }

    /// <summary>
    /// The tick's deferred entity commands, or null outside a database engine. Internal because <c>ctx.Commands</c> is the supported surface — a system
    /// must not be able to reach another worker's segment.
    /// </summary>
    internal EntityCommandBuffer CommandBuffer { get; init; }

    /// <summary>
    /// Queues a spawn or a destroy from inside this chunk, without a transaction (#1099). Resolve it ONCE per system body and queue through it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The handle is bound to this context's worker slot and chunk index, so a producer cannot write another worker's segment and the ids it hands out do
    /// not depend on which worker picked the chunk up. The returned <see cref="EntityId"/> is real and final; the entity becomes alive at the fence.
    /// </para>
    /// <para>
    /// <see cref="EntityCommands.IsValid"/> is false in a lifecycle hook and in a scheduler running without a database engine, and every method on an
    /// invalid handle is a no-op — the same shape as the <c>queue?.Push(...)</c> idiom <see cref="Writer{T}"/> keeps working for. It is not a property to
    /// store: a <c>ref struct</c> cannot leave the stack, which is what makes the no-atomics design safe.
    /// </para>
    /// </remarks>
    public readonly EntityCommands Commands =>
        CommandBuffer == null || WorkerId == NonWorkerId ? default : CommandBuffer.GetWriter(WorkerId, ChunkIndex);

    /// <summary>
    /// Debug-only guard that <see cref="WorkerId"/> is a usable worker slot on every context that reaches user system code (#860).
    /// </summary>
    /// <param name="slotCount"><see cref="DagScheduler.WorkerSlotCount"/> — worker threads plus the dispatcher slot.</param>
    /// <param name="systemName">System whose context is being validated; named in the assertion message.</param>
    /// <remarks>
    /// Compiled out entirely in Release. It exists because the failure it catches is silent: an unassigned <c>init</c> property leaves
    /// <see cref="WorkerId"/> at 0, so every worker claims slot 0 and per-worker partitioning aliases instead of throwing. <see cref="NonWorkerId"/> is
    /// rejected here on purpose — lifecycle-hook contexts carry it, but they never reach system dispatch.
    /// </remarks>
    [Conditional("DEBUG")]
    internal readonly void DebugValidateWorkerId(int slotCount, string systemName) => DebugValidateWorkerSlot(WorkerId, slotCount, systemName);

    /// <summary>
    /// Slot-value overload of <see cref="DebugValidateWorkerId"/>, for dispatch paths that build their context inside a <c>try</c> and so must
    /// validate the slot before entering it — otherwise the enclosing handler converts the failure into an ordinary system failure.
    /// </summary>
    /// <param name="workerSlot">The slot about to be stamped onto a context.</param>
    /// <param name="slotCount"><see cref="DagScheduler.WorkerSlotCount"/> — worker threads plus the dispatcher slot.</param>
    /// <param name="systemName">System whose dispatch is being validated; named in the assertion message.</param>
    [Conditional("DEBUG")]
    internal static void DebugValidateWorkerSlot(int workerSlot, int slotCount, string systemName)
    {
        // Branch first, format second: Debug.Assert(bool, string) evaluates its message eagerly, so an interpolated string there would allocate on
        // every system dispatch and every chunk in Debug — the configuration the whole test suite runs in. Same reasoning as CLAUDE.md's
        // [LoggerMessage] rule.
        if (workerSlot >= 0 && workerSlot < slotCount)
        {
            return;
        }

        // Throw, do NOT Debug.Fail: Fail terminates the process and is not catchable, so in Debug — the configuration the whole suite runs in — a
        // single mis-stamped slot would abort the test host and lose every fixture with no attribution, instead of producing one red test.
        throw new InvalidOperationException(
            $"TickContext.WorkerId ({workerSlot}) is outside [0, {slotCount}) for system '{systemName}'. "
            + "Every dispatch path must stamp the executing worker's slot onto the context (#860).");
    }

    /// <summary>
    /// Zero-based chunk index for chunked-parallel systems (e.g. <see cref="ChunkedCallbackSystem"/>).
    /// Range: [0, <see cref="ChunkCount"/>). For non-chunked systems, always 0. Use to compute the per-chunk slice of arbitrary work:
    /// <c>start = ChunkIndex × totalSize / ChunkCount</c>.
    /// </summary>
    public int ChunkIndex { get; init; }

    /// <summary>
    /// Total number of chunks for chunked-parallel systems. For non-chunked systems, always 1.
    /// For a <see cref="ChunkedCallbackSystem"/>, the value passed to <see cref="SystemBuilder.ChunkedParallel"/> (or its Prepare's). For a parallel
    /// QuerySystem, the live dispatch's count, which <see cref="RuntimeOptions.CostBasedChunking"/> sets from measured cost: it can change from one tick
    /// to the next and reach twice <c>round(WorkerCount × ChunksPerWorker)</c>, so size nothing by that ceiling.
    /// </summary>
    public int ChunkCount { get; init; }

    /// <summary>
    /// Game-facing accessor for the engine's spatial grid (issue #232). Provides cell tier assignment, coordinate conversion, and multi-observer
    /// helpers (<see cref="SpatialGridAccessor.SetCellTierMin"/>, <see cref="SpatialGridAccessor.ResetAllTiers"/>,
    /// <see cref="SpatialGridAccessor.SetTierInAABB"/>). Check <see cref="SpatialGridAccessor.IsValid"/> before use — false when no grid is configured.
    /// </summary>
    public SpatialGridAccessor SpatialGrid { get; init; }

    /// <summary>
    /// The realm policy this tick (Realms D4): each realm's state and divisor, and the delta time a cluster of a realm integrates over —
    /// <c>ctx.Realms.DeltaTime(cluster.Realm)</c> in a system that runs over realms simulated at a divisor.
    /// </summary>
    public RealmsAccessor Realms { get; init; }

    /// <summary>
    /// What a system reads this tick's client commands through, and answers them with — <c>ctx.Subscriptions.Commands&lt;MoveIntent&gt;()</c>
    /// (design/Subscriptions/01-model.md § 7). <see langword="null"/> when the application declared no subscriptions, and on a context built without a
    /// <see cref="TyphonRuntime"/> at all (standalone scheduler tests).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>It is the runtime's own object, not a per-tick wrapper.</b> <c>SubscriptionsRuntime</c> creates exactly one at <c>Start</c> and never replaces it,
    /// so this is one reference copied into the context — no allocation per tick, per system or per chunk, and nothing to dispose. Everything it exposes
    /// describes the tick the context belongs to, because the Engine-Pre drain refills the buffers it reads before the application's track runs.
    /// </para>
    /// <para>
    /// <b>Null is a real answer, and the reason to check it is the same as for <see cref="Transaction"/>.</b> A runtime whose application never touched
    /// <c>TyphonRuntime.Subscriptions</c> builds no session table, no pools and no command registry — "an unused subsystem costs a database exactly nothing" —
    /// so there is no empty instance to hand out that would not be a 544 KiB allocation for nobody.
    /// </para>
    /// </remarks>
    public SubscriptionsCommands Subscriptions { get; init; }
}
