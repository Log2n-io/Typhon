using NUnit.Framework;
using System;
using System.Collections.Generic;
using Typhon.Client;
using Typhon.Engine.Internals;
using Typhon.Protocol;

namespace Typhon.Engine.Tests.Runtime;

/// <summary>
/// One tick of the whole Engine-Subscriptions track, driven by hand: the blocks step, projection, the push index and far fold, then frame assembly —
/// followed by the send side's half of the hand-off, so a test reads the bytes a client would.
/// </summary>
/// <remarks>
/// <para>
/// <b>It is the track's order, not an approximation of it.</b> The frame stage's inputs are the push index and the per-entity state S1 wrote into the
/// replication blocks, so a fixture that synthesized either would be asserting against a world the engine does not produce. The blocks step and the
/// projection dispatch are re-implemented here rather than called: both are a dozen lines of partitioning with no behaviour of their own.
/// </para>
/// <para>
/// <b>The send side is real.</b> A published frame is claimed through <see cref="SessionSendState.TryClaimFrame"/> against the publication gate and released
/// through <see cref="SessionSendState.CompleteSend"/>, exactly as <c>FrameHandoffTests.RunHandoffs</c> drives it. A test that wants a session SKIPPED simply
/// does not drain it: two frames later the producer finds no free slot, which is the engine's own skip and not a flag a fixture set.
/// </para>
/// </remarks>
sealed unsafe class FrameHarness : IDisposable
{
    private readonly ReplicationHarness _replication;
    private readonly Dictionary<uint, SessionReplica> _replicas = [];

    private FrameHarness(ReplicationHarness replication)
    {
        _replication = replication;
        CatalogPlan = CatalogPlan.Compile(replication.Subscriptions.Catalog.Canonical);
    }

    /// <summary>The engine whose clusters are projected.</summary>
    public DatabaseEngine Engine => _replication.Engine;

    /// <summary>The runtime half of the harness, for a fixture that has to read the cluster occupancy the track ran against.</summary>
    public ReplicationHarness Replication => _replication;

    /// <summary>Everything replication owns.</summary>
    public SubscriptionsRuntime Subscriptions => _replication.Subscriptions;

    /// <summary>The assembler under test.</summary>
    public FrameAssembler Assembler => Subscriptions.Frames;

    /// <summary>The session table.</summary>
    public SessionTable Sessions => Subscriptions.Sessions;

    /// <summary>The compiled catalog a client decodes against — the engine's own, exactly as <c>WELCOME</c> would carry it.</summary>
    public CatalogPlan CatalogPlan { get; }

    /// <summary>The tick the harness last ran.</summary>
    public long Tick { get; private set; }

    /// <summary>Builds the harness over an engine whose archetypes are already initialized.</summary>
    /// <param name="engine">The engine.</param>
    /// <param name="declare">Writes the projections and profiles.</param>
    /// <param name="name">A name for the resource registry.</param>
    /// <param name="options">Replication options; the defaults are used for anything not set.</param>
    /// <param name="replicationCellM">The cell side the defaults declare, as <see cref="ReplicationHarness.Create"/>.</param>
    /// <returns>The harness.</returns>
    /// <param name="maxSessions">The session table's width, as <see cref="ReplicationHarness.Create"/>.</param>
    /// <param name="netIdQuarantine">The identity quarantine, as <see cref="ReplicationHarness.Create"/>.</param>
    public static FrameHarness Create(DatabaseEngine engine, Action<SubscriptionsRegistry> declare, string name, SubscriptionsOptions options = null,
        double replicationCellM = 0, int maxSessions = 256, int netIdQuarantine = 1)
    {
        var replication = ReplicationHarness.Create(engine, declare, name, options, replicationCellM, maxSessions, netIdQuarantine);
        try
        {
            return new FrameHarness(replication);
        }
        catch
        {
            replication.Dispose();
            throw;
        }
    }

    /// <summary>Admits and opens sessions bound to a profile, and gives each one a replica to apply its frames to.</summary>
    /// <param name="count">How many.</param>
    /// <param name="profile">The declared profile.</param>
    /// <returns>The identities.</returns>
    public SessionId[] OpenSessions(int count, string profile)
    {
        var sessions = _replication.OpenSessions(count, profile);
        foreach (var session in sessions)
        {
            _replicas[session.Value] = new SessionReplica(CatalogPlan);
        }

        return sessions;
    }

    /// <summary>
    /// The netId replication gave <paramref name="entity"/>, located as a frame locates a controlled entity — or through its EntityMap when it has no
    /// position (14 § 5); 0 when it has none.
    /// </summary>
    /// <param name="entity">The entity.</param>
    /// <returns>The netId.</returns>
    public uint NetIdOf(EntityId entity)
    {
        using var epoch = EpochGuard.Enter(Engine.EpochManager);
        var locator = new BoundViewpoint(Engine) { Push = Subscriptions.Push };
        try
        {
            if (locator.TryLocate(entity, out var clusters, out var chunk, out var slot))
            {
                return Subscriptions.Push.TryReplicaAt(clusters, chunk, slot, entity, out _, out _, out var netId) ? netId : 0u;
            }
        }
        finally
        {
            locator.Dispose();
        }

        var any = new EntityLocator(Engine);
        try
        {
            var states = Engine._stateByRouting;
            return any.TryLocate(entity, out var chunk, out var slot) && entity.ArchetypeId < states.Length
                && Subscriptions.Push.TryReplicaAt(states[entity.ArchetypeId].ClusterState, chunk, slot, entity, out _, out _, out var netId)
                ? netId
                : 0u;
        }
        finally
        {
            any.Dispose();
        }
    }

    /// <summary>The client-side replica a session's frames have been applied to.</summary>
    /// <param name="session">The session.</param>
    /// <returns>The replica.</returns>
    public SessionReplica Replica(SessionId session) => _replicas[session.Value];

    /// <summary>Drops a closed session's decoded replica, so a fixture that churns sessions does not retain one per cycle.</summary>
    /// <param name="session">The session that has ended.</param>
    /// <remarks>A session id is a slot plus a GENERATION, so a recycled slot never reuses its key and nothing here is overwritten by the next occupant.</remarks>
    public void Forget(SessionId session) => _replicas.Remove(session.Value);

    /// <summary>The plan index of a replicated archetype, by wire name.</summary>
    /// <param name="name">The archetype's wire name.</param>
    /// <returns>The index.</returns>
    public int PlanIndex(string name) => _replication.PlanIndex(name);

    /// <summary>
    /// Whether each tick runs the engine's tick fence first, as the runtime does. The fence publishes the structure signal, and every path that rests on
    /// it — stationary retention above all — silently falls back to the walk without it.
    /// </summary>
    public bool RunFence { get; set; }

    /// <summary>
    /// How many worker lists the projection spreads its blocks over, round-robin; the push index's merge chunks then run concurrently, as the stage
    /// runs them. One by default: a single list and a single merge chunk.
    /// </summary>
    public int ProjectionWorkers { get; set; } = 1;

    /// <summary>
    /// Whether the index is built serially in the frame prologue instead of sorted by the projection and merged by the index stage: the path
    /// <c>TYPHON_PUSH_PARALLEL_INDEX=0</c> takes.
    /// </summary>
    public bool SerialIndex { get; set; }

    /// <summary>
    /// Whether the push index and far-flush stages run through <see cref="PushHub"/> over every served realm, as the runtime's stages do, instead of on
    /// realm 0's replication alone. The hub lays the realms' chunks end to end, so this is the only way a test reaches its per-chunk realm plan.
    /// </summary>
    public bool IndexThroughHub { get; set; }

    /// <summary>Stopwatch ticks spent in the hub's index and far stages under <see cref="IndexThroughHub"/>: plans and chunks, nothing else.</summary>
    public long HubIndexTicks { get; private set; }

    /// <summary>The longest frame <see cref="Deliver"/> has applied, in bytes: what a frame-limit test bounds.</summary>
    public int LargestFrame { get; private set; }

    /// <summary>
    /// Drains the identity quarantine at each tick's start, as the runtime does. Off by default, where no identity is ever reissued; on, a released netId
    /// comes back a tick later (the harness's quarantine is one tick), so a skipped session can meet its reuse inside the push log (SUB-06).
    /// </summary>
    public bool DrainNetIds { get; set; }

    /// <summary>Whether <see cref="RunTick"/> drains the ingress first, as Engine-Pre does: commands framed before it become this tick's.</summary>
    public bool RunIngress { get; set; }

    /// <summary>
    /// Whether the caller publishes each tick through the runtime's <c>SendPump.PublishAndWake</c>, as the tick driver does: <see cref="RunTick"/> then
    /// leaves the gate and the ready lists to it. Off, the harness publishes and empties the lists itself, and a pump woken after it would find nobody to
    /// wake.
    /// </summary>
    public bool PublishThroughPump { get; set; }

    /// <summary>Called after the ingress drain of each tick, where an application system would apply (or reject) the tick's commands.</summary>
    public Action<long> AfterIngress { get; set; }

    /// <summary>Runs after the tick fence and before the blocks step, when <see cref="RunFence"/> is set: where an off-DAG commit lands on the next tick's marks.</summary>
    public Action<long> AfterFence { get; set; }

    private readonly SubscriptionsContext _ingressContext = new();

    /// <summary>Runs one tick's ingress drain, exactly as the Engine-Pre system dispatches it.</summary>
    /// <param name="tick">The tick.</param>
    public void DrainIngress(long tick)
    {
        var ingress = Subscriptions.Ingress;
        _ingressContext.Reset(tick, 1);
        var chunks = ingress.BeginTick(_ingressContext);
        for (var chunk = 0; chunk < chunks; chunk++)
        {
            ingress.DrainChunk(chunk, chunks);
        }

        Assert.That(ingress.DrainFaults, Is.Zero, "the ingress drain threw");
    }

    /// <summary>Runs one whole tick of the track: blocks, projection, the push index, frames, then the durability gate.</summary>
    /// <param name="tick">The tick number, which must advance.</param>
    /// <param name="workers">Worker-pool width for the frame stage; the projection runs as one chunk.</param>
    /// <remarks>Ticks must be consecutive: a gap is a missed tick to the push log, and a session that seems to have missed one is caught up or reset.</remarks>
    // The tick driver's publication: what a connection stamps a PING with, so a live client is heard from on this tick (SUB-15's silence sweep). The
    // multiplier is the frame stage's current one, so a test that set an overload keeps it. The origin is SIMULATED, one period after the last, because
    // the policy clock advances by the time that really passed: harness ticks run back to back, and a real origin would make every test's clock crawl.
    // The whole TickPublishState (#1695) the runtime hands replication: a test sets the wall period (a time scale, an unpaced average), a hold before the
    // next tick, a hold after it, or a stepped tick, through the properties below.
    private void PublishTick(long tick)
    {
        var multiplier = Assembler.TickMultiplier;
        var wallPeriodUs = WallPeriodUs > 0 ? WallPeriodUs : (long)Subscriptions.NominalTickPeriodUs * multiplier;
        var spacingUs = TickSpacingUs > 0 ? TickSpacingUs : wallPeriodUs;
        var heldBefore = HoldBeforeNextUs > 0;
        if (heldBefore)
        {
            spacingUs += HoldBeforeNextUs;
            HoldBeforeNextUs = 0;
        }

        _simulatedOrigin += Math.Max(1, (long)(spacingUs * (System.Diagnostics.Stopwatch.Frequency / 1_000_000d)));
        Subscriptions.PublishTickState(new TickPublishState
        {
            TickNumber = tick,
            OriginTimestamp = _simulatedOrigin,
            Multiplier = multiplier,
            WallPeriodUs = wallPeriodUs,
            SimPeriodUs = Subscriptions.NominalTickPeriodUs,
            WallDeltaUs = _published ? spacingUs : 0,
            HeldBefore = heldBefore,
            HoldsAfter = HoldsAfter,
            Kind = Stepped ? TickKind.Stepped : TickKind.Normal,
            Unpaced = Unpaced,
        });
        _published = true;
    }

    private long _simulatedOrigin = System.Diagnostics.Stopwatch.GetTimestamp();
    private bool _published;

    /// <summary>
    /// The simulated time between two ticks' starts, in microseconds; 0 (the default) is one wall period. A test sets it below the period to stage the ticks
    /// a stalled metronome runs back to back to catch up its schedule.
    /// </summary>
    public long TickSpacingUs { get; set; }

    /// <summary>The wall period each tick publishes, in microseconds; 0 (the default) is the nominal period times the frame stage's multiplier.</summary>
    public long WallPeriodUs { get; set; }

    /// <summary>A hold of this many microseconds before the next tick, which then publishes <c>HeldBefore</c>; consumed by that tick.</summary>
    public long HoldBeforeNextUs { get; set; }

    /// <summary>Whether each tick publishes <c>HoldsAfter</c>: the engine holds after it.</summary>
    public bool HoldsAfter { get; set; }

    /// <summary>Whether each tick is a stepped one (<see cref="TickKind.Stepped"/>).</summary>
    public bool Stepped { get; set; }

    /// <summary>Whether each tick publishes its wall period as an unpaced average.</summary>
    public bool Unpaced { get; set; }


    // The message is built only when the check fails: an interpolated message passed to Assert.That is built on every call, and the allocation tests
    // measure these calls.
    private void RequireNextTick(long tick)
    {
        if (Tick != 0 && tick != Tick + 1)
        {
            Assert.Fail($"tick {tick} follows tick {Tick}: the harness runs ticks back to back");
        }
    }

    public void RunTick(long tick, int workers = 1)
    {
        RequireNextTick(tick);
        Tick = tick;

        PublishTick(tick);
        if (RunIngress)
        {
            DrainIngress(tick);
            AfterIngress?.Invoke(tick);
        }

        if (RunFence)
        {
            Engine.WriteTickFence(tick);
            AfterFence?.Invoke(tick);
        }

        // The tick boundary the runtime drains the identity quarantine at: last tick's releases become reissuable.
        if (DrainNetIds)
        {
            Replication.NetIds.DrainQuarantine();
        }

        Sessions.BeginTick();
        RunProject(tick);
        RunFrames(tick, workers);

        // The shadow oracle's checks this tick's frame stage queued (#1766): its frames are published, its shadows and committed geometries are this tick's,
        // and so is every block — what the runtime's ingress drain sees at the start of the next tick, before its fence. Run any later and a test's next
        // writes and fence (the oracle runs the fence itself, before RunTick) have parked or carried an entry a client holds: it reads extra, or missing.
        Subscriptions.Hub?.RunQueuedShadowChecks();
        if (PublishThroughPump)
        {
            return;
        }

        // The publication gate, which the tick driver moves once the unit of work has flushed (SUB-02). Nothing a test reads is sendable before it.
        Assembler.Gate.Publish(tick);

        // What the runtime's send pump does once it has woken the sessions the frames were for: without it every worker's ready list grows by a session a
        // frame for the life of the harness, and an allocation measurement reads the growth as the track's (#1040).
        Assembler.ClearReady();
    }

    /// <summary>Advances to <paramref name="tick"/> without running the track: a tick its gate skipped (no session connected, an aborted tick).</summary>
    /// <param name="tick">The tick number, which must advance.</param>
    public void SkipTick(long tick)
    {
        RequireNextTick(tick);
        Tick = tick;
        PublishTick(tick);
        if (RunFence)
        {
            Engine.WriteTickFence(tick);
        }
    }

    /// <summary>
    /// A tick whose track ran up to the index merge and stopped: the projection and the merge ran, the index was never finished and no frame was built —
    /// what a stage fault between the projection and the frames leaves behind.
    /// </summary>
    /// <param name="tick">The tick number, which must advance.</param>
    public void RunTickWithoutIndex(long tick)
    {
        RequireNextTick(tick);
        Tick = tick;
        PublishTick(tick);
        if (RunFence)
        {
            Engine.WriteTickFence(tick);
        }

        Sessions.BeginTick();
        RunProject(tick, finish: false);
    }

    /// <summary>Runs a tick's blocks and projection steps but not the frame stage — what an allocation measurement brackets.</summary>
    /// <param name="tick">The tick number.</param>
    /// <param name="workers">Worker-pool width.</param>
    public void RunUpToFrames(long tick, int workers = 1)
    {
        RequireNextTick(tick);
        Tick = tick;
        PublishTick(tick);
        if (RunFence)
        {
            Engine.WriteTickFence(tick);
        }

        Sessions.BeginTick();
        RunProject(tick);
    }

    /// <summary>Runs the frame stage alone, for a tick whose earlier steps <see cref="RunUpToFrames"/> already ran.</summary>
    /// <param name="tick">The tick number.</param>
    /// <param name="workers">Worker-pool width.</param>
    public void RunFramesOnly(long tick, int workers = 1) => RunFrames(tick, workers);

    /// <summary>Claims and applies every frame ready for a session, releasing each slot as the send side would.</summary>
    /// <param name="session">The session.</param>
    /// <returns>How many frames were delivered.</returns>
    public int Deliver(SessionId session)
    {
        var replica = _replicas[session.Value];
        ref var send = ref Assembler.SendStateOf(session.Slot);
        var delivered = 0;

        while (send.TryClaimFrame(Assembler.Gate.CommittedTick, out var frame))
        {
            var bytes = new ReadOnlySpan<byte>(frame.Bytes, frame.Length);
            if (DigestFrames)
            {
                FoldDigest(session, bytes);
            }

            replica.Apply(bytes);
            send.CompleteSend(frame.Sequence);
            LargestFrame = Math.Max(LargestFrame, frame.Length);
            delivered++;
        }

        return delivered;
    }

    /// <summary>Claims and releases every frame ready for a session without decoding it: the send side's cost, with no client work.</summary>
    /// <param name="session">The session.</param>
    /// <returns>How many frames were drained.</returns>
    public int Drain(SessionId session)
    {
        ref var send = ref Assembler.SendStateOf(session.Slot);
        var drained = 0;
        while (send.TryClaimFrame(Assembler.Gate.CommittedTick, out var frame))
        {
            send.CompleteSend(frame.Sequence);
            drained++;
        }

        return drained;
    }

    /// <summary>
    /// Whether <see cref="Deliver"/> folds every frame it applies into <see cref="Digest"/>: the session and everything the decoded frame hands a client —
    /// records with their positions, velocities, segment times and epochs, field values, events — but no metric value, so the digest is a function of
    /// what was replicated only.
    /// </summary>
    public bool DigestFrames { get; set; }

    /// <summary>FNV-1a 64 over every frame <see cref="Deliver"/> applied while <see cref="DigestFrames"/> was set.</summary>
    public ulong Digest { get; private set; } = 14695981039346656037UL;

    private void FoldDigest(SessionId session, ReadOnlySpan<byte> frame)
    {
        var sink = new DigestSink(Digest);
        sink.Fold($"s{session.Value}");

        // Every session is in the served realm (R4.2), so its held frame is realm 0's whether or not this frame carried the REALM that set it.
        var held = Subscriptions.Realm0Frame;
        TickReader.Read(frame, CatalogPlan, ref held, ref sink);
        Digest = sink.Hash;
        var fill = _fillFrames.GetValueOrDefault(session.Value);
        if (fill.CompleteAt == 0)
        {
            fill.Frames++;
            fill.CompleteAt = (sink.Flags & TickFlags.ViewComplete) != 0 ? fill.Frames : 0;
            _fillFrames[session.Value] = fill;
        }
    }

    private readonly System.Collections.Generic.Dictionary<uint, (int Frames, int CompleteAt)> _fillFrames = [];

    /// <summary>
    /// While <see cref="DigestFrames"/> is set: the frames a session was delivered up to and including its first <c>VIEW_COMPLETE</c>; 0 before.
    /// </summary>
    public int FramesToComplete(SessionId session) => _fillFrames.GetValueOrDefault(session.Value).CompleteAt;

    /// <summary>
    /// Folds everything a decoded frame hands a client — records with their positions, velocities, segment times and epochs, field values, events —
    /// except metric values, which are measurements rather than replication.
    /// </summary>
    private struct DigestSink : ITickSink
    {
        public ulong Hash;
        public TickFlags Flags;

        public DigestSink(ulong seed)
        {
            Hash = seed;
            Flags = TickFlags.None;
        }

        public void Fold(string s)
        {
            foreach (var ch in s)
            {
                Mix(ch);
            }

            Mix('|');
        }

        private void Mix(ulong v) => Hash = (Hash ^ v) * 1099511628211UL;

        private void Mix(scoped ReadOnlySpan<double> values)
        {
            foreach (var v in values)
            {
                Mix((ulong)BitConverter.DoubleToInt64Bits(v));
            }
        }

        private void Mix(scoped ReadOnlySpan<byte> bytes)
        {
            foreach (var b in bytes)
            {
                Mix(b);
            }
        }

        public void BeginTick(uint tick, TickFlags flags, uint periodUs)
        {
            Flags = flags;
            Mix(1);
            Mix(tick);
            Mix((ulong)flags);
        }

        // A REALM block is folded by its identity: re-pinned digests change once for it, never again for its f64 bounds.
        public void Realm(RealmFrame frame) => Fold(frame == null ? "r-" : $"r{frame.RealmId}.{frame.Generation}");

        public void BeginEntities(ArchetypePlan archetype) => Fold("e" + archetype.Name);

        public void Enter(uint netId, scoped ReadOnlySpan<double> position, scoped ReadOnlySpan<double> velocity, uint t0, byte epoch)
        {
            Mix(2);
            Mix(netId);
            Mix(position);
            Mix(velocity);
            Mix(t0);
            Mix(epoch);
        }

        public void Segment(uint netId, scoped ReadOnlySpan<double> position, scoped ReadOnlySpan<double> velocity, uint t0, byte epoch)
        {
            Mix(3);
            Mix(netId);
            Mix(position);
            Mix(velocity);
            Mix(t0);
            Mix(epoch);
        }

        public void State(uint netId, byte groupMask)
        {
            Mix(4);
            Mix(netId);
            Mix(groupMask);
        }

        public void Leave(uint netId)
        {
            Mix(5);
            Mix(netId);
        }

        public void Event(MessagePlan type) => Fold("v" + type.Name);

        public void Self(ArchetypePlan archetype, uint netId, ushort lastSeq, byte ownerMask)
        {
            Mix(6);
            Mix(netId);
            Mix(lastSeq);
            Mix(ownerMask);
        }

        public void Ack(ushort seq, byte reason)
        {
            Mix(7);
            Mix(seq);
            Mix(reason);
        }

        public void Source(ushort requestId, byte status, ushort code)
        {
            Mix(8);
            Mix(requestId);
            Mix(status);
            Mix(code);
        }

        public void Group(byte kind, uint set, long key)
        {
            Mix(12);
            Mix(kind);
            Mix(set);
            Mix((ulong)key);
        }

        public void BeginAggregate(CatalogGrid grid, bool reset)
        {
            Mix(9);
            Mix((ulong)grid.Idx);
        }

        public void AggregateCell(uint cell, scoped ReadOnlySpan<uint> counts)
        {
            Mix(cell);
            foreach (var c in counts)
            {
                Mix(c);
            }
        }

        public void Metric(MetricPlan metric, int valueIndex, double value) => Fold("m" + metric.Name);

        public void Debug(byte subType, scoped ReadOnlySpan<byte> payload) => Mix(subType);

        public void Ext(uint appTypeId, scoped ReadOnlySpan<byte> payload)
        {
            Mix(appTypeId);
            Mix(payload);
        }

        public void UnknownBlock(byte blockType) => Mix(blockType);

        public void EndTick() => Mix(10);

        public void Number(FieldPlan field, scoped ReadOnlySpan<double> components) => Mix(components);

        public void Integer64(FieldPlan field, scoped ReadOnlySpan<ulong> components) => Mix(System.Runtime.InteropServices.MemoryMarshal.AsBytes(components));

        public void Text(FieldPlan field, scoped ReadOnlySpan<byte> utf8) => Mix(utf8);

        public void Bytes(FieldPlan field, scoped ReadOnlySpan<byte> bytes) => Mix(bytes);

        public void List(FieldPlan field, int count, scoped ReadOnlySpan<double> components)
        {
            Mix((ulong)count);
            Mix(components);
        }
    }

    /// <summary>Claims and copies out every frame ready for a session without applying it — what the golden vector is built from.</summary>
    /// <param name="session">The session.</param>
    /// <returns>The frames, in order.</returns>
    public List<byte[]> Collect(SessionId session)
    {
        var frames = new List<byte[]>();
        ref var send = ref Assembler.SendStateOf(session.Slot);
        while (send.TryClaimFrame(Assembler.Gate.CommittedTick, out var frame))
        {
            frames.Add(new ReadOnlySpan<byte>(frame.Bytes, frame.Length).ToArray());
            send.CompleteSend(frame.Sequence);
        }

        return frames;
    }

    /// <summary>Applies every ready frame to the session's replica, as <see cref="Deliver"/> does, and returns each one decoded into a call log.</summary>
    /// <param name="session">The session.</param>
    /// <returns>The logs, oldest first; empty when no frame was ready.</returns>
    public List<FrameLog> DeliverLogged(SessionId session)
    {
        var replica = _replicas[session.Value];
        ref var send = ref Assembler.SendStateOf(session.Slot);
        var logs = new List<FrameLog>();
        while (send.TryClaimFrame(Assembler.Gate.CommittedTick, out var frame))
        {
            var bytes = new ReadOnlySpan<byte>(frame.Bytes, frame.Length);
            var log = new FrameLog();
            log.Decode(bytes, CatalogPlan, Subscriptions.Realm0Frame);
            logs.Add(log);
            replica.Apply(bytes);
            send.CompleteSend(frame.Sequence);
        }

        return logs;
    }

    /// <summary>Claims one frame, decodes it into a call log and releases it.</summary>
    /// <param name="session">The session.</param>
    /// <returns>The log, or <see langword="null"/> when no frame was ready.</returns>
    public FrameLog Read(SessionId session)
    {
        ref var send = ref Assembler.SendStateOf(session.Slot);
        if (!send.TryClaimFrame(Assembler.Gate.CommittedTick, out var frame))
        {
            return null;
        }

        var log = new FrameLog();
        var bytes = new ReadOnlySpan<byte>(frame.Bytes, frame.Length);
        log.Decode(bytes, CatalogPlan, Subscriptions.Realm0Frame);
        send.CompleteSend(frame.Sequence);
        return log;
    }

    /// <summary>Whether a frame is waiting for a session.</summary>
    /// <param name="session">The session.</param>
    /// <returns><see langword="true"/> when one is ready.</returns>
    public bool HasFrame(SessionId session)
    {
        ref var send = ref Assembler.SendStateOf(session.Slot);
        return send.ReadySequence > send.SentSequence;
    }

    /// <summary>The per-session frame state, for a test that has to set up a condition the engine reaches rarely.</summary>
    /// <param name="session">The session.</param>
    /// <returns>The state.</returns>
    public SessionFrameState StateOf(SessionId session) => Assembler.StateOf(session);

    /// <inheritdoc />
    public void Dispose() => _replication.Dispose();

    /// <summary>The blocks step and S1, single-threaded: the push set and its blocks, the parked drain, the marks, then each block's projection.</summary>
    private void RunProject(long tick, bool finish = true)
    {
        var push = Subscriptions.Push;
        if (push == null)
        {
            return;
        }

        var states = Subscriptions.ReplicationStates;
        var plans = Subscriptions.Plans;
        var stamp = (uint)tick;

        // The runtime's order (SubscriptionsProjectExecSystem.BlocksStep): the push set and a block for every cluster in it, before the parked drain, so an
        // entity that migrated into a cluster with no block lands in one this tick. The reverse index's step first: its referrers ride the repush list.
        Subscriptions.References?.Step(states, Subscriptions.Hub);
        Subscriptions.Hub.PrepareBlocks(stamp);
        Subscriptions.Self?.Refresh(Sessions);
        for (var a = 0; a < states.Length; a++)
        {
            states[a].DrainParkedEntries();
        }

        for (var a = 0; a < states.Length; a++)
        {
            states[a].BeginWatchedBlocks(stamp);
        }

        // The projection sorts its events for the parallel index, which the push index stage then merges (SubscriptionsPushIndexExecSystem).
        var lists = Math.Max(1, ProjectionWorkers);
        Subscriptions.Hub.MarkPushed(workers: lists, countInProject: !SerialIndex);

        // As the runtime: a tick with no watched block skips the projection's opening, and only flushes the identity releases that fall due.
        var watched = 0;
        for (var a = 0; a < states.Length; a++)
        {
            watched += states[a].WatchedBlocks.Count;
        }

        for (var a = 0; a < states.Length; a++)
        {
            if (watched == 0)
            {
                states[a].FlushIdleTick();
            }
            else
            {
                states[a].BeginProjectTick(workers: lists);
            }
        }

        var projected = 0;
        var references = Subscriptions.References;
        if (watched != 0)
        {
            references?.BeginTick(lists);
        }

        using (EpochGuard.Enter(Engine.EpochManager))
        {
            for (var w = 0; references != null && watched != 0 && w < lists; w++)
            {
                references.ResolverFor(w).Open();
            }

            try
            {
                for (var a = 0; a < plans.Length; a++)
                {
                    var state = states[a];
                    var clusterState = state.ClusterState;
                    if (clusterState == null || state.WatchedBlocks.Count == 0)
                    {
                        continue;
                    }

                    // Both stores, as SubscriptionsProjectExecSystem.ProjectOne reads them: a transient-only archetype has no persistent segment at all.
                    var persistent = clusterState.ClusterSegment;
                    var transient = clusterState.TransientSegment;
                    var persistentAccessor = persistent != null ? persistent.CreateChunkAccessor() : default;
                    var transientAccessor = transient != null ? transient.CreateChunkAccessor() : default;
                    try
                    {
                        for (var i = 0; i < state.WatchedBlocks.Count; i++)
                        {
                            var block = state.WatchedBlocks[i];
                            var chunkId = block->ChunkId;
                            if (chunkId < 0)
                            {
                                continue;
                            }

                            var clusterBase = persistent != null ? persistentAccessor.GetChunkAddress(chunkId) : transientAccessor.GetChunkAddress(chunkId);
                            var transientBase = persistent != null && transient != null ? transientAccessor.GetChunkAddress(chunkId) : null;
                            var worker = projected++ % lists;
                            ProjectionPass.ProjectBlock(plans[a], a, state, worker, block, clusterBase, transientBase, stamp,
                                plans[a].ResolvesReferences ? references?.ResolverFor(worker) : null);
                        }
                    }
                    finally
                    {
                        persistentAccessor.Dispose();
                        transientAccessor.Dispose();
                    }
                }
            }
            finally
            {
                for (var w = 0; watched != 0 && w < lists; w++)
                {
                    references?.ResolverFor(w).Close();
                    foreach (var state in states)
                    {
                        state.CollectionContextFor(w)?.Close();
                    }
                }
            }
        }

        if (IndexThroughHub)
        {
            RunHubIndex(lists, finish);
            return;
        }

        // The push index stage: sorted by the projection above, split into key ranges, then merged one range at a time.
        for (var w = 0; w < lists; w++)
        {
            push.CountWorker(w);
        }

        var ranges = push.BeginParallelIndex();
        if (ranges > 1)
        {
            System.Threading.Tasks.Parallel.For(0, ranges, push.PlaceWorker);
        }
        else
        {
            for (var r = 0; r < ranges; r++)
            {
                push.PlaceWorker(r);
            }
        }

        // The far-flush stage (SubscriptionsPushFarExecSystem): the index's serial tail, then the fold in two chunks so a chunk boundary is crossed — and,
        // as there, only with a session open.
        if (!finish)
        {
            return;
        }

        push.FinishIndex();
        var chunks = Sessions.OpenCount > 0 ? push.BeginFarFold(2) : 0;
        for (var c = 0; c < chunks; c++)
        {
            push.FoldFarChunk(c);
        }
    }

    // The index and far stages as the runtime runs them (SubscriptionsPushIndexExecSystem, SubscriptionsPushFarExecSystem): one plan over every served
    // realm, its chunks run concurrently.
    private void RunHubIndex(int lists, bool finish)
    {
        var hub = Subscriptions.Hub;
        for (var w = 0; w < lists; w++)
        {
            hub.CountWorkers(w);
        }

        var from = System.Diagnostics.Stopwatch.GetTimestamp();
        var ranges = hub.BeginParallelIndex();
        RunChunks(ranges, hub.PlaceWorker);
        if (finish)
        {
            var chunks = hub.PrepareFar(2, Sessions.OpenCount > 0);
            RunChunks(chunks, hub.FoldFarChunk);
        }

        HubIndexTicks += System.Diagnostics.Stopwatch.GetTimestamp() - from;
    }

    // Concurrently when ProjectionWorkers asks for it, on this thread otherwise: a single-threaded run is the one whose time measures the chunks rather
    // than the thread pool.
    private void RunChunks(int chunks, Action<int> chunk)
    {
        if (ProjectionWorkers > 1)
        {
            System.Threading.Tasks.Parallel.For(0, chunks, chunk);
            return;
        }

        for (var c = 0; c < chunks; c++)
        {
            chunk(c);
        }
    }

    private void RunFrames(long tick, int workers)
    {
        var chunks = Assembler.BeginTick(tick, workers);
        for (var c = 0; c < chunks; c++)
        {
            using (EpochGuard.Enter(Engine.EpochManager))
            {
                Assembler.ExecuteChunk(c, chunks);
            }
        }
    }
}

/// <summary>One session's client-side replica: the store <c>Typhon.Client</c> builds, and the applier that fills it.</summary>
sealed class SessionReplica
{
    private readonly FrameApplier _applier;

    /// <summary>Creates a replica against the engine's own catalog.</summary>
    /// <param name="plan">The compiled catalog.</param>
    public SessionReplica(CatalogPlan plan)
    {
        Store = new WorldStore(plan);
        Events = new EventRecorder();
        _applier = new FrameApplier(Store, Events);
    }

    /// <summary>Every event the frames carried, in the order they were applied.</summary>
    public EventRecorder Events { get; }

    /// <summary>The replica.</summary>
    public WorldStore Store { get; }

    /// <summary>Applies one <c>TICK</c> message.</summary>
    /// <param name="frame">The message.</param>
    public void Apply(ReadOnlySpan<byte> frame)
    {
        Events.BeginFrame();
        _applier.Apply(frame);
        BytesApplied += frame.Length;
    }

    /// <summary>The bytes of every message applied: the wire cost of the session, as a client measures it.</summary>
    public long BytesApplied { get; private set; }

    /// <summary>The netIds the replica holds for an archetype, ascending.</summary>
    /// <param name="archetype">The archetype's wire index.</param>
    /// <returns>The identities.</returns>
    public uint[] NetIds(int archetype)
    {
        var store = Store.Archetypes[archetype];
        var ids = new List<uint>();
        for (var i = 0; i < store.LiveCount; i++)
        {
            ids.Add(store.NetIds[store.Live[i]]);
        }

        ids.Sort();
        return ids.ToArray();
    }

    /// <summary>The head segment's position for an entity the replica holds.</summary>
    /// <param name="archetype">The archetype's wire index.</param>
    /// <param name="netId">The entity.</param>
    /// <returns>The position, one value per axis.</returns>
    public double[] Position(int archetype, uint netId)
    {
        Assert.That(Store.TryLocate(netId, out var located, out var slot), Is.True, $"the replica does not hold netId {netId}");
        Assert.That(located, Is.EqualTo(archetype));
        return Store.Archetypes[archetype].HeadPosition(slot).ToArray();
    }

    /// <summary>One field's first component for an entity the replica holds, or <see langword="null"/> when it holds no such entity.</summary>
    /// <param name="archetype">The archetype's wire index.</param>
    /// <param name="netId">The entity.</param>
    /// <param name="field">The field's wire name.</param>
    /// <returns>The value.</returns>
    public double? Value(int archetype, uint netId, string field)
    {
        if (!Store.TryLocate(netId, out var located, out var slot) || located != archetype)
        {
            return null;
        }

        var store = Store.Archetypes[archetype];
        foreach (var plan in store.Plan.Fields)
        {
            if (plan.Name == field)
            {
                return store.Numbers[plan.Ordinal][slot * plan.Components];
            }
        }

        return null;
    }

    /// <summary>Every component of a numeric field (a count's included, W33) for an entity the replica holds.</summary>
    /// <param name="archetype">The archetype's wire index.</param>
    /// <param name="netId">The entity.</param>
    /// <param name="field">The field's wire name.</param>
    /// <returns>The components.</returns>
    public double[] Numbers(int archetype, uint netId, string field)
    {
        var (store, plan, slot) = Locate(archetype, netId, field);
        return store.Numbers[plan.Ordinal].AsSpan(slot * plan.Components, plan.Components).ToArray();
    }

    /// <summary>Every component of a 64-bit integer field (W32) for an entity the replica holds, as bit patterns — never through a double.</summary>
    /// <param name="archetype">The archetype's wire index.</param>
    /// <param name="netId">The entity.</param>
    /// <param name="field">The field's wire name.</param>
    /// <returns>The components.</returns>
    public ulong[] Integers(int archetype, uint netId, string field)
    {
        var (store, plan, slot) = Locate(archetype, netId, field);
        return store.Integers[plan.Ordinal].AsSpan(slot * plan.Components, plan.Components).ToArray();
    }

    /// <summary>A text field's value for an entity the replica holds.</summary>
    /// <param name="archetype">The archetype's wire index.</param>
    /// <param name="netId">The entity.</param>
    /// <param name="field">The field's wire name.</param>
    /// <returns>The text.</returns>
    public string Text(int archetype, uint netId, string field)
    {
        var (store, plan, slot) = Locate(archetype, netId, field);
        return store.Texts[plan.Ordinal][slot];
    }

    /// <summary>A collection field (W34) of an entity the replica holds.</summary>
    public CollectionValue Collection(int archetype, uint netId, string field)
    {
        var (store, plan, slot) = Locate(archetype, netId, field);
        return store.Collections[plan.Ordinal][slot];
    }

    private (ArchetypeStore Store, FieldPlan Plan, int Slot) Locate(int archetype, uint netId, string field)
    {
        Assert.That(Store.TryLocate(netId, out var located, out var slot) && located == archetype, Is.True, $"the replica does not hold netId {netId}");
        var store = Store.Archetypes[archetype];
        var plan = Array.Find(store.Plan.Fields, f => f.Name == field);
        Assert.That(plan, Is.Not.Null, $"no field '{field}'");
        return (store, plan, slot);
    }
}

/// <summary>Records every call one decoded frame makes into its sink, so a test can assert the ORDER a decoder sees and not only the state it ends in.</summary>
sealed class FrameLog : ITickSink
{
    /// <summary>Every call, in stream order.</summary>
    public List<string> Calls { get; } = [];

    /// <summary>The archetypes an <c>ENTITIES</c> block was opened for, in stream order — a repeat is the 1007 the reader refuses.</summary>
    public List<string> Blocks { get; } = [];

    /// <summary>Enters, in stream order.</summary>
    public List<uint> Enters { get; } = [];

    /// <summary>Segments, in stream order.</summary>
    public List<uint> Segments { get; } = [];

    /// <summary>State records, in stream order, with their masks.</summary>
    public List<(uint NetId, byte Mask)> States { get; } = [];

    /// <summary>Leaves, in stream order.</summary>
    public List<uint> Leaves { get; } = [];

    /// <summary>The <c>DEBUG</c> sub-blocks, in stream order, with their payloads.</summary>
    public List<(byte SubType, byte[] Payload)> Debugs { get; } = [];

    /// <summary>The <c>SELF</c> blocks: the archetype (null for none, W17′), the netId, <c>lastSeq</c> and the owner mask.</summary>
    public List<(string Archetype, uint NetId, ushort LastSeq, byte Mask)> Selves { get; } = [];

    /// <summary>The owner field values the <c>SELF</c> blocks carried, by field name (the last one wins).</summary>
    public Dictionary<string, double> SelfNumbers { get; } = [];

    /// <summary>The 64-bit owner field values (W32) the <c>SELF</c> blocks carried, as bit patterns, by field name (the last one wins).</summary>
    public Dictionary<string, ulong> SelfIntegers { get; } = [];

    /// <summary>The <c>ACKS</c> records, in stream order.</summary>
    public List<(ushort Seq, byte Reason)> Acks { get; } = [];

    private bool _inSelf;

    /// <summary>The frame's tick.</summary>
    public uint TickNumber { get; private set; }

    /// <summary>The frame's flags.</summary>
    public TickFlags Flags { get; private set; }

    /// <summary>The frame's <c>PERIOD</c>, or 0 when it carried none.</summary>
    public uint PeriodUs { get; private set; }

    /// <summary>Decodes one <c>TICK</c> message into this log.</summary>
    /// <param name="frame">The message.</param>
    /// <param name="plan">The compiled catalog.</param>
    /// <param name="realm">The realm frame the session holds before this message (its own REALM block, if any, replaces it).</param>
    public void Decode(ReadOnlySpan<byte> frame, CatalogPlan plan, RealmFrame realm = null)
    {
        var sink = new Sink(this);
        TickReader.Read(frame, plan, ref realm, ref sink);
    }

    /// <inheritdoc />
    public void Realm(RealmFrame frame) => Calls.Add(frame == null ? "realm none" : $"realm {frame.RealmId}");

    /// <inheritdoc />
    public void BeginTick(uint tick, TickFlags flags, uint periodUs)
    {
        TickNumber = tick;
        Flags = flags;
        PeriodUs = periodUs;
        Calls.Add($"beginTick {tick}");
    }

    /// <inheritdoc />
    public void BeginEntities(ArchetypePlan archetype)
    {
        _inSelf = false;
        Blocks.Add(archetype.Name);
        Calls.Add($"beginEntities {archetype.Name}");
    }

    /// <inheritdoc />
    public void Enter(uint netId, scoped ReadOnlySpan<double> position, scoped ReadOnlySpan<double> velocity, uint t0, byte epoch)
    {
        Enters.Add(netId);
        Calls.Add($"enter {netId}");
    }

    /// <inheritdoc />
    public void Segment(uint netId, scoped ReadOnlySpan<double> position, scoped ReadOnlySpan<double> velocity, uint t0, byte epoch)
    {
        Segments.Add(netId);
        Calls.Add($"segment {netId}");
    }

    /// <inheritdoc />
    public void State(uint netId, byte groupMask)
    {
        States.Add((netId, groupMask));
        Calls.Add($"state {netId} 0x{groupMask:x2}");
    }

    /// <inheritdoc />
    public void Leave(uint netId)
    {
        Leaves.Add(netId);
        Calls.Add($"leave {netId}");
    }

    /// <inheritdoc />
    public void Event(MessagePlan type)
    {
        _inSelf = false;
        Calls.Add($"event {type.Name}");
    }

    /// <inheritdoc />
    public void Self(ArchetypePlan archetype, uint netId, ushort lastSeq, byte ownerMask)
    {
        _inSelf = true;
        Selves.Add((archetype?.Name, netId, lastSeq, ownerMask));
        Calls.Add($"self {netId}");
    }

    /// <inheritdoc />
    public void Ack(ushort seq, byte reason)
    {
        _inSelf = false;
        Acks.Add((seq, reason));
        Calls.Add($"ack {seq}");
    }

    /// <inheritdoc />
    public void Source(ushort requestId, byte status, ushort code) => Calls.Add($"source {requestId}");

    /// <summary>Every group record decoded so far, in stream order: kind, set and key.</summary>
    public List<(byte Kind, uint Set, long Key)> Groups { get; } = [];

    /// <inheritdoc />
    public void Group(byte kind, uint set, long key)
    {
        _inSelf = false;
        Groups.Add((kind, set, key));
        Calls.Add($"group {kind} {set} {key}");
    }

    /// <inheritdoc />
    public void BeginAggregate(CatalogGrid grid, bool reset) => Calls.Add($"beginAggregate {grid.Idx}");

    /// <inheritdoc />
    public void AggregateCell(uint cell, scoped ReadOnlySpan<uint> counts) => Calls.Add($"aggregateCell {cell}");

    /// <inheritdoc />
    public void Metric(MetricPlan metric, int valueIndex, double value) => Calls.Add($"metric {metric.Name}");

    /// <inheritdoc />
    public void Debug(byte subType, scoped ReadOnlySpan<byte> payload)
    {
        Debugs.Add((subType, payload.ToArray()));
        Calls.Add($"debug {subType}");
    }

    /// <inheritdoc />
    public void Ext(uint appTypeId, scoped ReadOnlySpan<byte> payload) => Calls.Add($"ext {appTypeId}");

    /// <inheritdoc />
    public void UnknownBlock(byte blockType) => Calls.Add($"unknownBlock {blockType}");

    /// <inheritdoc />
    public void EndTick() => Calls.Add("endTick");

    /// <inheritdoc />
    public void Number(FieldPlan field, scoped ReadOnlySpan<double> components)
    {
        if (_inSelf)
        {
            SelfNumbers[field.Name] = components[0];
        }
    }

    /// <inheritdoc />
    public void Integer64(FieldPlan field, scoped ReadOnlySpan<ulong> components)
    {
        if (_inSelf)
        {
            SelfIntegers[field.Name] = components[0];
        }
    }

    /// <inheritdoc />
    public void Text(FieldPlan field, scoped ReadOnlySpan<byte> utf8) { }

    /// <inheritdoc />
    public void Bytes(FieldPlan field, scoped ReadOnlySpan<byte> bytes) { }

    /// <inheritdoc />
    public void List(FieldPlan field, int count, scoped ReadOnlySpan<double> components) { }

    /// <summary>The reader's sink, a struct so the decode stays direct; it forwards to the log.</summary>
    private readonly struct Sink : ITickSink
    {
        private readonly FrameLog _log;

        public Sink(FrameLog log) => _log = log;

        public void BeginTick(uint tick, TickFlags flags, uint periodUs) => _log.BeginTick(tick, flags, periodUs);

        public void Realm(RealmFrame frame) => _log.Realm(frame);

        public void BeginEntities(ArchetypePlan archetype) => _log.BeginEntities(archetype);

        public void Enter(uint netId, scoped ReadOnlySpan<double> position, scoped ReadOnlySpan<double> velocity, uint t0, byte epoch) =>
            _log.Enter(netId, position, velocity, t0, epoch);

        public void Segment(uint netId, scoped ReadOnlySpan<double> position, scoped ReadOnlySpan<double> velocity, uint t0, byte epoch) =>
            _log.Segment(netId, position, velocity, t0, epoch);

        public void State(uint netId, byte groupMask) => _log.State(netId, groupMask);

        public void Leave(uint netId) => _log.Leave(netId);

        public void Event(MessagePlan type) => _log.Event(type);

        public void Self(ArchetypePlan archetype, uint netId, ushort lastSeq, byte ownerMask) => _log.Self(archetype, netId, lastSeq, ownerMask);

        public void Ack(ushort seq, byte reason) => _log.Ack(seq, reason);

        public void Source(ushort requestId, byte status, ushort code) => _log.Source(requestId, status, code);

        public void Group(byte kind, uint set, long key) => _log.Group(kind, set, key);

        public void BeginAggregate(CatalogGrid grid, bool reset) => _log.BeginAggregate(grid, reset);

        public void AggregateCell(uint cell, scoped ReadOnlySpan<uint> counts) => _log.AggregateCell(cell, counts);

        public void Metric(MetricPlan metric, int valueIndex, double value) => _log.Metric(metric, valueIndex, value);

        public void Debug(byte subType, scoped ReadOnlySpan<byte> payload) => _log.Debug(subType, payload);

        public void Ext(uint appTypeId, scoped ReadOnlySpan<byte> payload) => _log.Ext(appTypeId, payload);

        public void UnknownBlock(byte blockType) => _log.UnknownBlock(blockType);

        public void EndTick() => _log.EndTick();

        public void Number(FieldPlan field, scoped ReadOnlySpan<double> components) => _log.Number(field, components);

        public void Integer64(FieldPlan field, scoped ReadOnlySpan<ulong> components) => _log.Integer64(field, components);

        public void Text(FieldPlan field, scoped ReadOnlySpan<byte> utf8) { }

        public void Bytes(FieldPlan field, scoped ReadOnlySpan<byte> bytes) { }

        public void List(FieldPlan field, int count, scoped ReadOnlySpan<double> components) { }
    }
}

/// <summary>Records a replica's decoded events: each one's type, numeric fields and text, in order; <c>EventsLost</c> is summed, not listed.</summary>
sealed class EventRecorder : IEventHandler
{
    private Dictionary<string, double> _current;
    private Dictionary<string, byte[]> _currentText;

    /// <summary>The events, in order: name and field values (a vector field's first component).</summary>
    public List<(string Name, Dictionary<string, double> Fields)> Received { get; } = [];

    /// <summary>
    /// The text fields of each received event, by index into <see cref="Received"/>, as the RAW decoded UTF-8.
    /// </summary>
    /// <remarks>
    /// Bytes rather than strings, because what a test about text on the wire has to be able to say is that the bytes are
    /// the ones that were sent — a string comparison would pass on a value that had been through a lossy decode.
    /// </remarks>
    public List<Dictionary<string, byte[]>> Texts { get; } = [];

    /// <summary>
    /// The 64-bit integer fields (W32) of the received events, exactly — a double in <see cref="Received"/> would round them: the event's index into
    /// <see cref="Received"/>, the field and its first component's bit pattern.
    /// </summary>
    public List<(int Event, string Field, ulong Bits)> Integers { get; } = [];

    /// <summary>The sum of every <c>EventsLost</c> count received.</summary>
    public long Lost { get; private set; }

    /// <summary><c>EventsLost</c> records that were not their frame's first event: 03 § 7 puts it first.</summary>
    public int LostOutOfPlace { get; private set; }

    private bool _lost;
    private int _inFrame;

    /// <summary>A frame begins.</summary>
    public void BeginFrame() => _inFrame = 0;

    /// <inheritdoc />
    public void Event(MessagePlan type)
    {
        _lost = type.Idx == BuiltInEvents.EventsLostIdx;
        LostOutOfPlace += _lost && _inFrame > 0 ? 1 : 0;
        _inFrame++;
        _current = new Dictionary<string, double>(StringComparer.Ordinal);
        _currentText = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (!_lost)
        {
            Received.Add((type.Name, _current));
            Texts.Add(_currentText);
        }
    }

    /// <inheritdoc />
    public void Number(FieldPlan field, scoped ReadOnlySpan<double> components)
    {
        if (_lost)
        {
            Lost += (long)components[0];
            return;
        }

        _current[field.Name] = components[0];
    }

    /// <inheritdoc />
    public void Integer64(FieldPlan field, scoped ReadOnlySpan<ulong> components)
    {
        if (!_lost)
        {
            Integers.Add((Received.Count - 1, field.Name, components[0]));
        }
    }

    /// <inheritdoc />
    public void Text(FieldPlan field, scoped ReadOnlySpan<byte> utf8)
    {
        if (!_lost)
        {
            _currentText[field.Name] = utf8.ToArray();
        }
    }

    /// <inheritdoc />
    public void Bytes(FieldPlan field, scoped ReadOnlySpan<byte> bytes)
    {
    }

    /// <inheritdoc />
    public void List(FieldPlan field, int count, scoped ReadOnlySpan<double> components)
    {
    }
}
