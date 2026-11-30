using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Microsoft.Extensions.Logging;
using Typhon.Protocol;

namespace Typhon.Engine.Internals;

/// <summary>
/// Everything engine-owned replication holds for the life of a runtime: the compiled plan, the catalog a client negotiates against, the session table, the
/// pools and the per-archetype replication state. Built once at <see cref="TyphonRuntime.Start"/>, torn down once at <see cref="TyphonRuntime.Dispose"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is where a later slice adds its field, not <see cref="SubscriptionsContext"/></b> (archive/Subscriptions/09-phase1-build-plan § 4). The context
/// is tick-scoped and shared by every stage; it holds this object through one field and nothing else. Without that boundary, eight independently-built
/// slices would each add a member to one file and every merge would conflict over it.
/// </para>
/// <para>
/// <b>It is also where the replication state is first constructed in production.</b> <see cref="ArchetypeReplicationState"/>,
/// <see cref="ReplicationBlockPool"/> and <see cref="ReplicationDirectory"/> were complete, tested primitives that nothing outside a test ever built, so
/// <see cref="ArchetypeClusterState.ReplicationState"/> was null everywhere and the ECS drain hook could not run. Attaching one state per replicated archetype
/// here is what makes that hook reachable.
/// </para>
/// <para>
/// <b>Nothing is built when nothing is declared.</b> A runtime whose application never touched <see cref="TyphonRuntime.Subscriptions"/> gets an inactive
/// instance: no plan, no catalog, no session table — which is a 544 KiB allocation at the default <see cref="SubscriptionsOptions.MaxSessions"/> — and no
/// block pool. An unused subsystem costs a database exactly nothing.
/// </para>
/// <para>
/// <b>Thread safety.</b> Built on the thread that calls <c>Start</c>, before the scheduler's workers exist, and disposed after they have been joined. Between
/// those two points every member here is read-only; the mutable state lives inside the objects it owns, each with its own contract.
/// </para>
/// <para>
/// <b>It is also the connection layer's <see cref="ISubscriptionsHost"/>, and the only one in production.</b> The interface is implemented EXPLICITLY,
/// member by member, because two of its names mean something else here: the host's <c>Sessions</c> is the application's
/// <see cref="SubscriptionsSessions"/> — declared kinds and the admission hook — while this object's <see cref="Sessions"/> is the native
/// <see cref="SessionTable"/>. Implicit implementation would have forced one of the two to be renamed for the other's benefit. Everything a connection reads is
/// either immutable after <c>Start</c> (the catalog, its hash, the metric flag) or a published counter (the three tick values); none of it is a session row,
/// which is what <c>SUB-05</c> reserves for the tick.
/// </para>
/// </remarks>
internal sealed unsafe class SubscriptionsRuntime : ISubscriptionsHost, IDisposable
{
    /// <summary>Microseconds per <see cref="Stopwatch"/> tick, resolved once: the conversion on the <c>PONG</c> path, which a transport thread runs.</summary>
    private static readonly double MicrosecondsPerStopwatchTick = 1_000_000.0 / Stopwatch.Frequency;

    private ArchetypeReplicationState[] _replicationStates = [];

    // The one resource-graph node every native block below is registered under, and the only thing that frees what is left in it (#1508). The resource
    // parent cascades its disposal to its children, and that parent is the scheduler: registered there directly, the session table's rows, the frame pool's
    // slabs and the ingress rings were freed by the scheduler's disposal — which TyphonRuntime used to run first — under the transport threads and send
    // pumps that this object's Dispose exists to quiesce. This node opts out of that cascade, so the blocks have one owner and are freed in Dispose's order.
    private readonly OwnedResourceNode _resources;
    private readonly SessionTable _sessions;
    private readonly IngressRingPool _ingressRings;
    private readonly SubscriptionsIngress _ingress;
    private readonly FrameAssembler _frames;
    private readonly SendPump _sendPump;
    private bool _disposed;

    // ── the tick state a transport thread reads ─────────────────────────────────────────────────────────────────────────────────────────────────────────
    //
    // Written once per tick by the tick driver (TyphonRuntime.OnTickStartInternal) and read by whichever thread happens to be answering a HELLO or a PING.
    // Three volatile writes and no allocation, which is the whole cost of making WELCOME and PONG tell the truth about where the server is. SUB-05 allows
    // exactly this: numbers published atomically by the tick, read by a transport thread, never a session row and never a managed reference.
    //
    // The origin is a Stopwatch timestamp rather than a microsecond count, because "how far into the tick" has to ADVANCE between ticks — a published count
    // would read the same value for the whole tick and place every round trip at the tick boundary.
    private long _tickOriginTimestamp;
    private uint _currentTick;

    // The policy clock, in microseconds: what the silence bound is measured on (SUB-15). Each tick advances it by the time that really passed since the
    // previous tick, capped at two periods — so a stall counts as at most two periods against a client, and the ticks a stalled metronome then runs back to
    // back count as the milliseconds they take rather than as a period each. A tick count did neither: a 1.5 s stall followed by its catch-up put 38 ticks
    // behind every PING in a few milliseconds and closed every session 4001, clients pinging four times a second included.
    private long _policyClockUs;
    private long _policyClockOrigin;
    private IngressPolicy _ingressPolicy;
    private uint _tickPeriodUs;

    // COMMANDS messages that arrived well-formed and in state with nowhere to go. P1-05 turns this into a write into the session's ingress ring.
    private long _commandMessagesDropped;

    /// <summary>
    /// Compiles the declarations, builds the catalog and attaches the per-archetype replication state — or does nothing at all when nothing was declared.
    /// </summary>
    /// <param name="engine">The engine whose archetypes, layouts and spatial grid the declarations resolve against.</param>
    /// <param name="registry">The frozen registry.</param>
    /// <param name="options">The runtime's options: the tick rate the codecs are sized against, and the replication options.</param>
    /// <param name="parent">
    /// Resource-graph parent of the node this registers its pools and session table under — the scheduler, as the identity allocator's already is. Its disposal
    /// does not reach them: <see cref="Dispose"/> frees them, after the threads that read them have left.
    /// </param>
    /// <param name="netIds">The database's identity allocator, shared by every replicated archetype and owned by the runtime, not by this object.</param>
    /// <param name="systemNames">The scheduled systems' names, in schedule order: the labels of the built-in per-system metric.</param>
    /// <param name="telemetry">
    /// The track's own per-tick timing, which the stages write and <c>STATS</c> reads. Pass the one the tick context owns; a <see langword="null"/> makes a
    /// private instance, which is right for a harness that drives the stages by hand — nothing writes to it, so the track metric honestly reads zero rather
    /// than reporting another runtime's numbers.
    /// </param>
    /// <param name="logger">Where the track reports the edges of a state-pool exhaustion (SUB-32); <see langword="null"/> logs nothing.</param>
    /// <exception cref="InvalidOperationException">A declaration cannot be compiled, or names something the engine does not hold.</exception>
    /// <exception cref="CatalogException">The declarations produce a catalog that breaks a wire rule.</exception>
    public SubscriptionsRuntime(DatabaseEngine engine, SubscriptionsRegistry registry, RuntimeOptions options, IResource parent, NetIdAllocator netIds,
        IReadOnlyList<string> systemNames, SubscriptionsTelemetry telemetry = null, ILogger logger = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(netIds);

        Registry = registry;
        Options = registry.Options;
        NetIds = netIds;

        if (!HasDeclarations(registry))
        {
            Plans = [];
            return;
        }

        if (Options.CloseStalledAfter <= TimeSpan.Zero)
        {
            // Refused rather than clamped. Zero reads as "never close a stalled session", and the netId quarantine is sized from this window (D1): with no
            // bound on how long a session may be skipped, an identity it still holds could be reissued while its next frame is still owed, which is the
            // leave-then-enter collision in one frame that SUB-06 exists to prevent. A positive duration that converts to very few ticks is floored instead,
            // because that is an operator asking for a short bound on a slow server rather than for no bound at all.
            throw new InvalidOperationException(
                $"SubscriptionsOptions.CloseStalledAfter is {Options.CloseStalledAfter}. It bounds how long a session may be stalled before it is closed, and "
                + "the network-identity quarantine is sized from it, so it must be positive.");
        }

        // ORDER IS THE POINT, and it is the reverse of Dispose's. Each step consumes the one above it: the plan resolves the declarations against the engine's
        // layouts, the catalog is emitted from the plan, and the replication state is carved to the block layout the plan computed. Anything that throws part
        // way leaves a half-built object behind, so the whole of it unwinds through Dispose rather than through a partially-initialised field.
        try
        {
            NominalTickPeriodSeconds = 1.0 / Math.Max(1, options.BaseTickRate);
            NominalTickPeriodUs = NominalTickPeriodUsFor(options.BaseTickRate);

            // From the detector rather than from BaseTickRate / MinTickRateHz: that ratio only FILTERS the fixed ladder, so the real ceiling is the ladder's
            // last surviving entry — at most 6 (finding F1). A vel codec derived from the ratio over-sizes every segment on a runtime whose ratio exceeds it.
            // A second detector instance is not a second copy of that arithmetic: the ladder stays in one place, which is what the exposed property is for.
            LargestTickMultiplier = new OverloadDetector(options.Overload, options.BaseTickRate).MaxTickMultiplier;

            Plans = ProjectionCompiler.Compile(registry, engine, NominalTickPeriodSeconds, LargestTickMultiplier, Options.ReplicationCellM,
                Options.VisibilitySlackMForTest);

            // Group sets (14 § 3.8): resolved against the schema, and each member plan's cold entry widened by its keys — before the replication state is
            // carved to that layout below.
            GroupSets = GroupSetCompiler.Compile(registry, engine, Plans);

            // Visibility tags (14 § 6): the mask's field, and four bytes of cold entry for the mask each push read.
            GroupSetCompiler.CompileTagMasks(registry, engine, Plans);
            foreach (var set in GroupSets)
            {
                if (set.Region == null)
                {
                    continue;
                }

                set.Region.ClusterState = engine._archetypeStates[set.Region.Archetype.ArchetypeId]?.ClusterState
                    ?? throw new InvalidOperationException(
                        $"Group set '{set.Name}' reads its regions from archetype '{set.Region.Archetype.Name}', which this engine holds no cluster state for. "
                        + "Call DatabaseEngine.InitializeArchetypes before TyphonRuntime.Start().");
            }

            Catalog = CatalogBuilder.Build(registry, Plans, CatalogBuilder.DefaultAppName, appRevision: 0, (int)NominalTickPeriodUs, systemNames, GroupSets);

            // The served realm's frame (typhon.3): what every position a session of it receives, and every position it sends, is quantized over.
            // Every registered realm's kind must be declared (12-realms § 2.7): a kind nobody declared picks no variant.
            var kinds = Catalog.Canonical.RealmKinds ?? [""];
            var registered = engine.RealmTable != null ? engine.RealmTable.Registered : [];
            foreach (var realm in registered)
            {
                var kind = realm.Config?.Replication?.Kind;
                if (kind != null && Array.IndexOf(kinds, kind) < 0)
                {
                    throw new InvalidOperationException(
                        $"Realm {realm.Id.Value} is of kind '{kind}', which Subscriptions.RealmKinds does not declare (12-realms § 2.7).");
                }
            }

            Realm0Frame = BuildRealm0Frame(engine, Options, Math.Max(0, Array.IndexOf(kinds,
                engine.RealmTable?.TryGet(RealmId.Default.Value)?.Config?.Replication?.Kind ?? "")));

            // Before the first native allocation, which every one of them registers under. See the field. The scheduler's cascade skips this node but drops it
            // from its child list, so a runtime nobody disposes leaks its blocks: a bounded leak, chosen over a free under a running pump.
            _resources = new OwnedResourceNode("Subscriptions", parent);

            _sessions = new SessionTable("Subscriptions.Sessions", _resources, engine.MemoryAllocator, Options, registry.Sessions.SessionEvents);

            // The explicit sets' per-session keys and answers (14 § 4): engine-wide, so a session keeps them across a realm switch and a RESET.
            foreach (var set in GroupSets)
            {
                if (set.Selector == GroupSelector.Explicit)
                {
                    GroupRequests = new GroupRequests(GroupSets, Options.MaxGroupsPerSession, Options.MaxSessions, registry);
                    break;
                }
            }

            _sessions.GroupRequests = GroupRequests;

            _replicationStates = AttachReplicationStates(engine, _resources, netIds);

            // Built after the session table, whose rows name each session's profile. It resolves every profile to plan indices here, so the tick path never
            // looks an archetype up by Type.
            Profiles = new SubscriptionProfiles(Plans, registry, _sessions, Catalog.Canonical.RealmKinds);

            // S2b (P1-13b). It owns the frame pool and the per-slot hand-off counters, so a frame's whole lifetime — gathered, encoded, published, released —
            // lives behind one field here rather than spread across the tick-scoped context.
            _frames = new FrameAssembler("Subscriptions.Frames", _resources, engine.MemoryAllocator, Options, Plans, Catalog.Canonical, _sessions,
                NominalTickPeriodUs);
            _frames.Profiles = Profiles;
            _frames.Engine = engine;
            _frames.Logger = logger;
            _frames.Realm = Realm0Frame;

            // A wide section's body is copied from its archetype's arena (13 § 6), which the replication state owns.
            for (var a = 0; a < Plans.Length; a++)
            {
                _frames.EncodePlanOf(a).Arena = _replicationStates[a].WideBodies;
            }

            // The push path (ADR-067): every archetype some profile observes is served by it.
            var observed = Profiles.ObservedArchetypes;
            var automatic = Profiles.AutomaticArchetypes;

            // An observer reaches what is somewhere (14 § 5, P17): an archetype with no position is a group set's member, reached through its keys alone.
            for (var a = 0; a < Plans.Length; a++)
            {
                if (observed[a] && Plans[a].Position == null)
                {
                    throw new NotSupportedException(
                        $"Archetype '{Plans[a].Name}' has no position and a profile's observer names it. An observer reaches entities by where they are; one "
                        + "with no position is reached through a group set it is a member of (subs.Groups(...).Member<T>()), or declare a Position or Motion.");
                }
            }

            // An archetype with owner fields has replication state whether or not a profile observes it (11 § 2.4, Q5): owner data follows Control, not
            // geometry, and a controlled entity with no state would have nowhere to be compared. No session's archetype set names it, so it sends no record.
            for (var a = 0; a < Plans.Length; a++)
            {
                if (Plans[a].OwnerFields.Length > 0)
                {
                    if (Plans[a].Position == null)
                    {
                        throw new NotSupportedException(
                            $"Archetype '{Plans[a].Name}' declares owner fields but no position. Owner state is served through the push path, which locates "
                            + "a controlled entity by its position (11 § 2.4); owner data with no place in the world is a shared or keyed source's, "
                            + "which Phase 4 builds. Declare a Position or Motion, or move the fields to the positioned entity the session controls.");
                    }

                    observed[a] = true;
                    Self ??= new SelfTracker(Options.MaxSessions);
                    _replicationStates[a].Self = Self;
                }
            }

            _frames.Self = Self;

            // A group member has replication state whether or not a profile's geometry observes it: a session reaches it through its key (14 § 3.8). A
            // write to its key component is marked as a structure change (the tap), so the projection reads the new key the tick it is written.
            foreach (var set in GroupSets)
            {
                foreach (var member in set.Members)
                {
                    observed[member.Plan] = true;
                    var clusters = ClusterStateOf(engine, Plans[member.Plan]);
                    clusters.AddGroupKeySlot(member.ComponentSlot);

                    // A positionless member's Versioned key is the one an off-DAG commit may move between the projection and the gather (EW-02): its
                    // archetype logs the moves for the fill (14 § 5). A positioned member's archetype is spatial, which no off-DAG thread may write.
                    if (member.Positionless && member.Versioned)
                    {
                        clusters.GroupKeyMoves ??= new GroupKeyMoveLog();
                        member.Moves = clusters.GroupKeyMoves;
                        member.MoveWatch = member.Moves.Watch(member.ComponentSlot, member.FieldOffsetInComponent, member.FieldSize);
                    }

                    _replicationStates[member.Plan].Lazy = member.Positionless;
                }
            }

            _frames.HasGroups = GroupSets.Length > 0;
            if (Array.IndexOf(automatic, true) >= 0 && !Options.AllowAutomaticPushDetection)
            {
                throw new NotSupportedException(
                    "A profile declares PushDetection.Automatic, which is off: replication is explicit (ADR-067). Call Replicate after each replicated "
                    + "write, or set SubscriptionsOptions.AllowAutomaticPushDetection for the experimental automatic mode.");
            }

            if (Array.IndexOf(observed, true) >= 0)
            {
                // Null only when no spatial grid is configured, and then an observed archetype has no position, which the push path refuses by name first.
                var spatial = engine.Realm0Grid;
                // Sized for the variants that serve realm 0's kind (12-realms § 1.4), not for every kind's: a space variant's radius does not bound a planet.
                Grid = spatial == null ? null : ReplicationGrid.Resolve(Options.ReplicationCellM, spatial.Config, Profiles.MaxRadiusFor(Realm0Frame?.KindIdx ?? 0));
                Push = PushReplication.Create(Plans, _replicationStates, observed, automatic, Grid, Options.MaxSessions, Options.PushShadow,
                    Options.ForceDeepReplicationForTest);

                // The engine-wide collector (R4.1), serving realm 0's replication; the stages below loop over its served realms as they are added.
                Hub = new PushHub(_replicationStates, observed, automatic, Push, Options.MaxSessions) { Logger = logger, ArchetypeNames = PlanNames(Plans) };
                Hub.ConfigureGroups(Plans, GroupSets);

                // SUB-30: what the projection quantizes with (the plans' frames) and what every RESET tells a client (the REALM block) are two computations
                // from the same grid; they must agree to the bit.
                for (var a = 0; a < Plans.Length; a++)
                {
                    var own = Plans[a].Position?.Frame;
                    if (own == null || Realm0Frame == null)
                    {
                        continue;
                    }

                    for (var axis = 0; axis < own.Dims; axis++)
                    {
                        if (own.Bits != Realm0Frame.PositionBits || own.Min[axis] != Realm0Frame.Min[axis] || own.Step[axis] != Realm0Frame.Step[axis])
                        {
                            throw new InvalidOperationException(
                                $"Plan {a}'s position frame and realm 0's REALM block disagree on axis {axis}: a client would decode other places (SUB-30).");
                        }
                    }
                }
                for (var a = 0; a < observed.Length; a++)
                {
                    if (observed[a])
                    {
                        _replicationStates[a].Push = Push;
                        _replicationStates[a].PushArchetypeIndex = a;
                    }
                }

                // References (13 § 5): one reverse index for the runtime — identities are global, and a referrer and its target may be of two archetypes.
                if (HasReferences(Plans, observed))
                {
                    References = new ReferenceIndex(engine, netIds, Plans, _replicationStates);
                    foreach (var state in _replicationStates)
                    {
                        state.References = References;
                    }

                    Hub.References = References;
                }

                _frames.Push = Push;
                _engine = engine;
                _observed = observed;
                _automatic = automatic;
                _encodePlans = new ArchetypeEncodePlan[Plans.Length];
                for (var a = 0; a < Plans.Length; a++)
                {
                    _encodePlans[a] = _frames.EncodePlanOf(a);
                }

                ConfigureRealm(Push, Grid, Realm0Frame, Realm0Frame?.KindIdx ?? 0, first: true);

                // Every other realm is served the first time a session is placed in it (R4.4), from its own grid and replication config.
                Hub.Factory = CreateRealmReplication;
                Hub.RealmIdentity = id => _engine.RealmTable?.TryGet(id);
            }

            // The send side (P1-14b). It holds no memory of its own beyond one view and one work item per slot; what it carries is the rule that a frame
            // leaves the engine only after the tick that produced it has flushed.
            _sendPump = new SendPump(_sessions, _frames, Options.MaxSessions, this, Options.PingHz);

            // Ingress (P1-05). The command registry is bound from the CATALOG, so the decode follows what the client negotiated against rather than a second
            // reading of the declarations; the ring pool is created here because a ring's lifetime is a session's, and sessions live in the table above it.
            CatalogPlan = CatalogPlan.Compile(Catalog.Canonical);
            CommandTypes = CommandRegistry.Build(registry, CatalogPlan);

            // The inbound rails (11 § 4.2). The budget is required once clients can send commands — the application's or ClientRegion — because it is the one
            // bound between a single client and the transport threads' decode work, and only the application knows what its commands cost.
            ValidateIngressRails(Options, CommandTypes.Count);
            _ingressPolicy = new IngressPolicy(Options.IngressBytesPerSecond, (long)(Options.AbuseWindow.TotalSeconds * Stopwatch.Frequency),
                Options.AbuseRefusalsPerWindow, Options.AbuseWindows, IngressPolicy.PingAllowance * Math.Max(1, Options.PingHz));
            _ingressRings = new IngressRingPool("Subscriptions.IngressRings", _resources, engine.MemoryAllocator, Options);
            _ingress = new SubscriptionsIngress(_sessions, registry, CommandTypes, new CommandTypeBuffers(CommandTypes, Options.MaxSessions), _ingressRings,
                Options.MaxSessions, _sendPump);
            _frames.Ingress = _ingress;
            _ingress.Frames = _frames;
            _ingress.Realm = Realm0Frame;
            _ingress.Realms = engine.RealmTable;
            _ingress.Profiles = Profiles;
            _ingress.GroupRequests = GroupRequests;
            _ingress.Requests.ExplicitSets = GroupRequests?.ExplicitNames();
            _frames.Requests = GroupRequests;
            _ingress.MultiRealm = engine.ConfiguredMaxRealms > 1;
            _frames.MultiRealm = _ingress.MultiRealm;
            _ingress.ReplicationStates = _replicationStates;

            // netId → entity for a command's entity references (SUB-26): the projection binds each identity it assigns, and every release unbinds it.
            foreach (var state in _replicationStates)
            {
                if (state != null)
                {
                    state.EntityIndex = _ingress.NetIds;
                }
            }
            // Events (09 § 11): compiled against the catalog, and one commands view per worker slot, so Emit records into the worker's own buffer.
            Events = EventHub.Build(registry, CatalogPlan);
            if (Events != null)
            {
                // Reliable events (14 § 7): the bytes kept for every live session are load-bearing, so declared, never defaulted.
                if (Events.HasReliable && Options.ReliableEventBytes <= 0)
                {
                    throw new InvalidOperationException(
                        "A reliable event is declared and SubscriptionsOptions.ReliableEventBytes is not set: it bounds the reliable events kept for the "
                        + "sessions that may still be owed them, over CloseStalledAfter. Size it as the reliable bytes a burst emits per tick times the "
                        + "ticks in CloseStalledAfter.");
                }

                // A reliable event that can never be emitted or never fit is a declaration error, said at Start rather than by every emit refused.
                foreach (var type in Events.Types)
                {
                    if (!type.Reliable)
                    {
                        continue;
                    }

                    if (type.MaxBytes > Options.ReliableEventBytes || type.MaxBytes > Math.Min(Options.FrameBytes, FramePool.LargestClassBytes) / 2)
                    {
                        throw new InvalidOperationException(
                            $"Reliable event '{type.Name}' encodes to up to {type.MaxBytes} bytes: more than ReliableEventBytes ({Options.ReliableEventBytes}) "
                            + $"or half a frame ({Options.FrameBytes / 2}), so it could never be accepted or carried.");
                    }

                    // Its trial encoding at the emitter (SUB-35) frames a position over realm 0: with several realms that frame is not the event's.
                    if (engine.ConfiguredMaxRealms > 1 && Array.Exists(type.Body.Fields, f => f.Kind is CodecKind.Pos2 or CodecKind.Pos3))
                    {
                        throw new NotSupportedException(
                            $"Reliable event '{type.Name}' carries a position, and this engine holds several realms: a reliable event is checked at the "
                            + "emitter against realm 0's frame. Carry the position as plain numbers, or make the event best effort.");
                    }
                }

                Events.Realm = Realm0Frame;
                Events.RealmFrames = _frames.RealmFrameFor;

                // With several realms a point is a place only with its realm (12-realms § 2.7): a realm-less RouteNear would file every point in realm 0.
                for (var i = 0; engine.ConfiguredMaxRealms > 1 && i < registry.Events.Count; i++)
                {
                    var declaration = registry.Events[i];
                    if (declaration.Routing == EventRouting.Near && declaration.RoutingRealmReader == null)
                    {
                        throw new NotSupportedException(
                            $"Event '{declaration.Name}' routes Near without a realm, and this engine holds several: declare RouteNear(point, realm) " +
                            "(12-realms § 2.7).");
                    }

                    // A position is a place only in one realm's frame (SUB-30); a session-addressed event reaches sessions of every realm.
                    if (declaration.Routing is EventRouting.Broadcast or EventRouting.ToOwner or EventRouting.ToSession)
                    {
                        foreach (var field in CatalogPlan.EventByName(declaration.Name)?.Body.Fields ?? [])
                        {
                            if (field.Kind is CodecKind.Pos2 or CodecKind.Pos3)
                            {
                                throw new NotSupportedException(
                                    $"Event '{declaration.Name}' carries position '{field.Name}' and reaches sessions of every realm ({declaration.Routing}): a " +
                                    "position means a place in one realm only. Route it to a realm (RouteNear, RouteToKnown, RouteToRealm) (SUB-30).");
                            }
                        }
                    }
                }

                // A position field is realm-framed (SUB-30): with no spatial world there is no frame to encode it over, and every emission would be
                // rejected on the tick. Refused here instead.
                for (var i = 0; Realm0Frame == null && i < registry.Events.Count; i++)
                {
                    var body = CatalogPlan.EventByName(registry.Events[i].Name)?.Body;
                    foreach (var field in body?.Fields ?? [])
                    {
                        if (field.Kind is CodecKind.Pos2 or CodecKind.Pos3)
                        {
                            throw new NotSupportedException(
                                $"Event '{registry.Events[i].Name}' carries position '{field.Name}', which needs a spatial world: configure a spatial grid.");
                        }
                    }
                }
            }

            _frames!.Events = Events;
            Events?.BindReliable(_frames.CloseBoundTicks, Options.ReliableEventBytes);
            var workerSlots = (parent as DagScheduler)?.WorkerSlotCount ?? 0;
            Events?.BindWorkerSlots(workerSlots);
            _ingress.Requests.EnsureWorkers(workerSlots + 1);   // slot 0 is the off-worker Commands, as for events
            Commands = new SubscriptionsCommands(_ingress, Events);
            _commandsByWorker = new SubscriptionsCommands[workerSlots];
            for (var w = 0; w < workerSlots; w++)
            {
                _commandsByWorker[w] = new SubscriptionsCommands(_ingress, Events, w + 1);
            }

            // STATS (P1-16). Last of the tick-path objects, because it reads across all of them — the session table's open count, the send pump's bytes, the
            // ingress rows' drop counters and the engine's per-archetype entity counts — and attached to the frame assembler rather than constructed by it,
            // which is what keeps the assembler ignorant of every source but the one interface it calls once a tick.
            Stats = new StatsEncoder(CatalogPlan, registry, engine, Plans, _sessions, _sendPump, _ingress, systemNames, NominalTickPeriodUs,
                telemetry ?? new SubscriptionsTelemetry());
            _frames!.AttachStats(Stats);

            // Before the first tick publishes anything, so a client that completes its handshake between Start and the first tick is told the period rather
            // than zero. The tick number and the origin stay zero until a tick runs, which is what they truthfully are.
            _tickPeriodUs = NominalTickPeriodUs;
            IsActive = true;

            // Last, and it escapes `this` deliberately: the acceptor holds the host and nothing else, so nothing it could touch is still half-built. Built
            // here rather than on demand so a transport can be started against a runtime whose acceptor identity never changes.
            Acceptor = new SubscriptionAcceptor(this);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Whether anything was declared, and therefore whether anything was built.</summary>
    public bool IsActive { get; }

    /// <summary>The declarations this was built from.</summary>
    public SubscriptionsRegistry Registry { get; }

    /// <summary>The operator's replication options.</summary>
    public SubscriptionsOptions Options { get; }

    /// <summary>One compiled plan per replicated archetype, in declaration order. Empty on an inactive runtime.</summary>
    public CompiledProjectionPlan[] Plans { get; }

    /// <summary>
    /// The catalog, its canonical bytes and their digest — what <c>WELCOME</c> carries, built exactly once. <see langword="null"/> on an inactive runtime.
    /// </summary>
    /// <remarks>
    /// One object holding all three, from <see cref="CatalogSerializer.Export"/>, so the bytes a client receives and the hash it offers back cannot come to
    /// describe two different declarations. Nothing on the tick path reads it: it is handed to a connection at <c>HELLO</c> and never rebuilt.
    /// </remarks>
    public CatalogExport Catalog { get; }

    /// <summary>The session table. <see langword="null"/> on an inactive runtime, where it would be a 544 KiB allocation for nobody.</summary>
    public SessionTable Sessions => _sessions;

    /// <summary>The database's network identities, shared by every replicated archetype. Used here, owned by <see cref="TyphonRuntime"/>.</summary>
    public NetIdAllocator NetIds { get; }

    /// <summary>Every command type a client may send, bound to the application's structs. <see langword="null"/> on an inactive runtime.</summary>
    public CommandRegistry CommandTypes { get; }

    /// <summary>
    /// The catalog compiled into the plans both directions encode from, built once here. <see langword="null"/> on an inactive runtime.
    /// </summary>
    public CatalogPlan CatalogPlan { get; }

    /// <summary>
    /// The <c>STATS</c> producer: the once-a-second snapshot of every declared metric. <see langword="null"/> on an inactive runtime.
    /// </summary>
    public StatsEncoder Stats { get; }

    /// <summary>
    /// The nominal tick period a base tick rate implies, in microseconds.
    /// </summary>
    /// <param name="baseTickRate">The runtime's base tick rate, in hertz.</param>
    /// <returns>The period.</returns>
    /// <remarks>
    /// One formula, because more than one thing converts a duration into ticks with it: the frame assembler's stall, lag and silence bounds, and the netId
    /// quarantine the runtime sizes before this object exists. A quarantine computed from a period that rounded differently than the close bound's would be
    /// a SUB-06 hole that nothing in the code reads as one.
    /// </remarks>
    internal static uint NominalTickPeriodUsFor(int baseTickRate)
        => (uint)Math.Round(1_000_000.0 / Math.Max(1, baseTickRate), MidpointRounding.AwayFromZero);

    /// <summary>
    /// The netId quarantine a runtime sizes its allocator with (SUB-06): the close bound plus the release's own period, counted in the policy clock's credited
    /// periods — the unit a skip run advances in — so no identity is reissued while a session skipped since its release can still be served.
    /// </summary>
    /// <param name="options">The replication options, whose <see cref="SubscriptionsOptions.CloseStalledAfter"/> sizes it.</param>
    /// <param name="baseTickRate">The runtime's base tick rate, in hertz.</param>
    /// <returns>The quarantine, in credited periods.</returns>
    internal static int NetIdQuarantineFor(SubscriptionsOptions options, int baseTickRate)
        => Math.Max(1, SkipPolicy.CloseBoundTicks(options, NominalTickPeriodUsFor(baseTickRate))) + 1;

    /// <summary>
    /// The inbound path: a session's ring, the transport-side decode, and the Engine-Pre drain that turns it into the tick's typed buffers.
    /// <see langword="null"/> on an inactive runtime.
    /// </summary>
    public SubscriptionsIngress Ingress => _ingress;

    /// <summary>
    /// What an application system reads and answers commands through. <see langword="null"/> on an inactive runtime.
    /// </summary>
    /// <remarks>
    /// The view off a worker — lifecycle hooks and tests — whose events go to slot 0. A system reads <c>ctx.Subscriptions</c>, which is its own worker's
    /// view (<see cref="CommandsFor"/>): holding this one instead would put its events on slot 0 with every other holder's.
    /// </remarks>
    public SubscriptionsCommands Commands { get; }

    private readonly SubscriptionsCommands[] _commandsByWorker = [];

    /// <summary>The commands view a system on worker <paramref name="workerId"/> is handed: its events go to that worker's buffer.</summary>
    /// <param name="workerId">The worker, or <see cref="TickContext.NonWorkerId"/>.</param>
    /// <returns>The view; <see cref="Commands"/> off a worker.</returns>
    public SubscriptionsCommands CommandsFor(int workerId) =>
        (uint)workerId < (uint)_commandsByWorker.Length ? _commandsByWorker[workerId] : Commands;

    /// <summary>
    /// ClientRegion sessions (09 § 7): one window width, sized for the widest extent any profile accepts, bounded like a Sphere's window, and the archetype
    /// sets the near budgets count.
    /// </summary>
    // What every realm's replication is built from (R4.4): the engine, the plans' push flags and encode plans, and the near budgets' archetype sets.
    private DatabaseEngine _engine;
    private bool[] _observed;

    /// <summary>The compiled group sets (14 § 3.8), by set index; empty when none is declared.</summary>
    internal CompiledGroupSet[] GroupSets { get; private set; } = [];

    /// <summary>The explicit group sets' per-session keys and answers (14 § 4); null when no set is explicit.</summary>
    internal GroupRequests GroupRequests { get; private set; }
    private bool[] _automatic;
    private ArchetypeEncodePlan[] _encodePlans;
    private ArchetypeSet[] _nearSets;

    /// <summary>Why the last realm whose replication could not be built was refused; diagnostics only.</summary>
    internal string LastUnservableRealm { get; private set; }

    // A realm's replication: far fold, encode plans, aggregates over its frame and region windows over its grid. The first (realm 0's, at Start) also binds
    // the profiles' aggregates and near budgets, which are realm-independent.
    private void ConfigureRealm(PushReplication push, ReplicationGrid grid, RealmFrame frame, int kind, bool first)
    {
        var (farPhase, farWindow) = Profiles.FarFold;
        push.ConfigureFar(farPhase, farWindow);
        push.GroupSets = GroupSets;
        push.MaxGroupsPerSession = Options.MaxGroupsPerSession;
        push.Requests = GroupRequests;
        push.AttachEncodePlans(_encodePlans);
        ConfigureAggregates(push, frame, first);
        ConfigureRegions(push, grid, kind);
    }

    /// <summary>
    /// Builds <paramref name="realm"/>'s replication the first time a session is placed in it (R4.4): its grid at its declared cell, its codecs over its
    /// bounds and width, its aggregates and region windows. Null when the realm declares no replication, or when its grid cannot serve the declared
    /// profiles — refused, counted by the hub, never thrown: this runs in the frame prologue.
    /// </summary>
    private PushReplication CreateRealmReplication(ushort realm)
    {
        var entry = _engine?.RealmTable?.TryGet(realm);
        var config = entry?.Config?.Replication;
        if (entry == null || config == null)
        {
            return null;
        }

        try
        {
            // Sized for the variants that serve the realm's kind, not for every profile's (12-realms § 1.4).
            var grid = ReplicationGrid.Resolve(config.CellM, entry.GridConfig, Profiles.MaxRadiusFor(Profiles.KindIndex(config.Kind)));
            var codecs = RealmCodecs.Create(realm, in entry.GridConfig, Plans, config.PositionBits);
            var push = PushReplication.Create(Plans, _replicationStates, _observed, _automatic, grid, Options.MaxSessions, Options.PushShadow,
                Options.ForceDeepReplicationForTest, realm, codecs);
            var kind = Math.Max(0, Profiles.KindIndex(config.Kind));
            var frame = BuildRealmFrame(_engine, Options, realm, kind);
            ConfigureRealm(push, grid, frame, kind, first: false);
            return push;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            LastUnservableRealm = $"realm {realm}: {e.Message}";
            return null;
        }
    }

    private void ConfigureRegions(PushReplication push, ReplicationGrid grid, int kind)
    {
        // ClientRegion (09 § 7): one window width for every region session of the realm, sized for the widest extent a variant serving its kind accepts,
        // and bounded like a Sphere's window — the cells a gather pays for.
        var edge = Profiles.MaxRegionEdgeFor(kind);
        if (edge <= 0)
        {
            return;
        }

        // The implementation's depth, not the grid's: the deep one (a flat grid served deep only in tests) keeps W² rows of W cells.
        var window = (long)Math.Ceiling(edge / grid.CellM) + 5;
        var cells = window * window * (push.Deep ? window : 1);
        if (window > 64 || cells > ReplicationGrid.MaxWindowCells)
        {
            var widest = push.Deep ? 9 : 48;
            throw new InvalidOperationException(
                $"A ClientRegion accepts regions {edge} m wide, and with a replication cell of {grid.CellM} m its sessions' window would be " +
                $"{window} cells per axis (⌈maxEdgeM / c⌉ + 5), {cells} cells, past the bound of {ReplicationGrid.MaxWindowCells}. In a " +
                $"{(push.Deep ? "deep" : "flat")} grid maxEdgeM is at most {widest} cells, {widest * grid.CellM} m: lower it, or raise the cell side to at " +
                $"least {Math.Ceiling(edge / widest * 1000d) / 1000d} m.");
        }

        _nearSets ??= Profiles.BindNearCounts().ToArray();
        push.ConfigureRegions((int)window, _nearSets);
    }

    /// <summary>
    /// The aggregate tiers' counts (09 § 8): one per canonical catalog grid, bound to the profiles that read them. A tile must be a whole number of replication
    /// cells over the same origin — the counts follow cell changes, so a tile edge inside a cell would let a move cross it unseen — and every archetype a grid
    /// counts must be one push replication serves.
    /// </summary>
    private void ConfigureAggregates(PushReplication push, RealmFrame realmFrame, bool bindProfiles)
    {
        var observed = _observed;
        var canonical = Catalog.Canonical.Grids ?? [];
        if (canonical.Length == 0)
        {
            return;
        }

        var planOfCanonical = new int[Catalog.Canonical.Archetypes.Length];
        for (var c = 0; c < planOfCanonical.Length; c++)
        {
            planOfCanonical[c] = Array.FindIndex(Plans, p => p.Name == Catalog.Canonical.Archetypes[c].Name);
        }

        var grids = new AggregateCounts[canonical.Length];
        for (var g = 0; g < canonical.Length; g++)
        {
            var grid = canonical[g];

            var columns = new int[Plans.Length];
            Array.Fill(columns, -1);
            for (var j = 0; j < grid.Archetypes.Length; j++)
            {
                var plan = planOfCanonical[grid.Archetypes[j]];
                if (plan < 0 || !observed[plan])
                {
                    throw new NotSupportedException(
                        $"An Aggregate counts '{Catalog.Canonical.Archetypes[grid.Archetypes[j]].Name}', which no profile replicates: its counts come from the " +
                        "push step's events. Observe the archetype in some profile.");
                }

                columns[plan] = j;
            }

            // Laid over the realm's frame (typhon.3, 12-realms § 5.3): the same origin and dimensions a client derives from the REALM block.
            var frame = realmFrame ?? throw new NotSupportedException("An Aggregate needs a spatial world: configure a spatial grid.");
            var tiles = grid.TileCells;

            // A client refuses a grid past the catalog's cell limit when it reads the REALM (1007): refused here, at Start, not on every session's first
            // frame.
            if (frame.AggregateCellCount(tiles) > CatalogValidator.MaxGridCells)
            {
                throw new NotSupportedException(
                    $"Aggregate grid {grid.Idx}: tiles of {tiles} cells of {frame.CellM} m over this world make {frame.AggregateCellCount(tiles)} tiles, " +
                    $"above the {CatalogValidator.MaxGridCells} a client accepts. Declare a larger tile.");
            }

            grids[g] = new AggregateCounts(grid.Idx, frame.Min[0], frame.Min[1], frame.Min[2], tiles * frame.CellM, frame.AggregateDim(0, tiles),
                frame.AggregateDim(1, tiles), frame.AggregateDim(2, tiles), columns, grid.Archetypes.Length);
        }

        push.ConfigureAggregates(grids);
        if (!bindProfiles)
        {
            return;
        }

        // Matched by the tile in cells, as the catalog built it: the metres the grid stores are cells × cellM, which need not equal the declared tile
        // bit for bit (0.3 m over 0.1 m cells is 3 cells, stored as 0.30000000000000004 m).
        var cellM = Realm0Frame.CellM;
        Profiles.BindAggregates((tileM, archetypes) =>
        {
            var tileCells = (long)Math.Round(tileM / cellM);
            for (var g = 0; g < grids.Length; g++)
            {
                if (canonical[g].TileCells != tileCells)
                {
                    continue;
                }

                var same = true;
                var n = 0;
                for (var a = 0; a < grids[g].Columns.Length; a++)
                {
                    if (grids[g].Columns[a] >= 0)
                    {
                        n++;
                        same &= Array.IndexOf(archetypes, a) >= 0;
                    }
                }

                if (same && n == archetypes.Length)
                {
                    return g;
                }
            }

            return -1;
        }, NominalTickPeriodSeconds);
    }

    /// <summary>The declared events' hub, or <see langword="null"/> when no event is declared.</summary>
    public EventHub Events { get; }

    /// <summary>The engine-wide half of push replication: the collector and the served realms' replications (R4.1); null without a push path.</summary>
    public PushHub Hub { get; private set; }

    /// <summary>
    /// Realm 0's frame (<c>typhon.3</c>), or <see langword="null"/> without a spatial grid: the <c>REALM</c> block every session's first frame carries, and
    /// the frame its positions — records, events, commands, regions, aggregate grids — are quantized over (SUB-30).
    /// </summary>
    public RealmFrame Realm0Frame { get; }

    /// <summary>Realm 0's frame: its grid's bounds, the replication cell, the default width, flat when the replication grid is one cell deep.</summary>
    internal static RealmFrame BuildRealm0Frame(DatabaseEngine engine, SubscriptionsOptions options, int kindIdx = 0) =>
        BuildRealmFrame(engine, options, RealmId.Default.Value, kindIdx);

    /// <summary>
    /// The frame a <c>REALM</c> block carries for <paramref name="realm"/> (12-realms § 2.1): its grid's bounds and its replication's cell, position width
    /// and tag. Realm 0 is replicated over <see cref="SubscriptionsOptions.ReplicationCellM"/> — the grid its replication was built on — whatever its
    /// config says; its kind and tag are the config's.
    /// </summary>
    internal static RealmFrame BuildRealmFrame(DatabaseEngine engine, SubscriptionsOptions options, ushort realm, int kindIdx)
    {
        var entry = engine.RealmTable?.TryGet(realm);
        var spatial = realm == RealmId.Default.Value ? engine.Realm0Grid : entry?.Grid;
        if (spatial == null)
        {
            return null;
        }

        var replication = entry?.Config?.Replication;

        ref readonly var config = ref spatial.Config;
        var cellM = realm != RealmId.Default.Value && replication != null ? replication.CellM
            : options.ReplicationCellM > 0 ? options.ReplicationCellM : config.CellSize;
        // The published copy, not the catalog dictionary: a registration on another thread may be inserting into it, and an id reused within the session
        // (RLM-06) moves its generation while the server runs.
        var generation = (ushort)engine.RealmGenerationOf(realm);
        return new RealmFrame(realm, generation, kindIdx, replication?.AppTag ?? 0, replication?.PositionBits ?? Codec.DefaultPositionBits, cellM,
            deep: !ReplicationGrid.IsFlat(config, cellM), [config.WorldMin.X, config.WorldMin.Y, config.WorldMin.Z],
            [config.WorldMax.X, config.WorldMax.Y, config.WorldMax.Z]);
    }

    /// <summary>The per-archetype replication state, parallel to <see cref="Plans"/>. Empty on an inactive runtime.</summary>
    public ArchetypeReplicationState[] ReplicationStates => _replicationStates;

    /// <summary>The reverse index of references (13 § 5), when an observed archetype projects one; <see langword="null"/> otherwise.</summary>
    internal ReferenceIndex References { get; }

    /// <summary>
    /// Whether an observed archetype projects a reference — and, for every <c>EntityLink&lt;T&gt;</c> one, that some profile observes <c>T</c> or an archetype
    /// deriving from it: a target nobody replicates never has an identity, so the field would send 0 forever (13 § 5). An untyped <see cref="EntityId"/>
    /// cannot be checked, and resolves to 0 when its target has none.
    /// </summary>
    private static bool HasReferences(CompiledProjectionPlan[] plans, bool[] observed)
    {
        var any = false;
        for (var a = 0; a < plans.Length; a++)
        {
            if (!observed[a] || (plans[a].ReferenceCount == 0 && !Array.Exists(plans[a].Collections, c => c.HasReferences)))
            {
                continue;
            }

            any = true;

            // A collection's element references are references too (13 § 5), checked the same way.
            var fields = new List<CompiledField>([.. plans[a].Fields, .. plans[a].OwnerFields]);
            foreach (var collection in plans[a].Collections)
            {
                fields.AddRange(collection.Fields);
            }

            foreach (var field in fields)
            {
                if (field.Path == ColumnPath.EntityRef && field.ReferenceTarget != null && !ObservesSubtree(plans, observed, field.ReferenceTarget))
                {
                    throw new InvalidOperationException(
                        $"Archetype '{plans[a].Name}' replicates the reference '{field.Name}', an EntityLink<{field.ReferenceTarget.Name}>, and no " +
                        $"profile observes '{field.ReferenceTarget.Name}' or an archetype deriving from it: its target never has a netId, so the field " +
                        "would always read 0. Observe the target's archetype, or leave the field unreplicated.");
                }
            }
        }

        return any;
    }

    private static bool ObservesSubtree(CompiledProjectionPlan[] plans, bool[] observed, Type target)
    {
        ArchetypeMetadata meta = null;
        foreach (var candidate in ArchetypeRegistry.GetAllArchetypes())
        {
            if (candidate.ArchetypeType == target)
            {
                meta = candidate;
                break;
            }
        }

        var subtree = meta?.SubtreeArchetypeIds ?? (meta != null ? [meta.ArchetypeId] : []);
        for (var a = 0; a < plans.Length; a++)
        {
            if (observed[a] && Array.IndexOf(subtree, plans[a].ArchetypeCatalogId) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The declared profiles, resolved to plan indices. <see langword="null"/> on an inactive runtime.</summary>
    public SubscriptionProfiles Profiles { get; }

    /// <summary>
    /// S2b: the pass that turns each session's share of the push events into a <c>TICK</c> message and hands it to the send side. <see langword="null"/> on
    /// an inactive runtime.
    /// </summary>
    /// <remarks>
    /// The one field P1-13b adds here, for the reason the class remarks give: everything the frame stage reaches at tick time hangs off this object, so the
    /// tick-scoped <see cref="SubscriptionsContext"/> stays frozen and the slices built beside this one do not meet in it.
    /// </remarks>
    public FrameAssembler Frames => _frames;

    /// <summary>The push path, or <see langword="null"/> when no profile observes anything.</summary>
    internal PushReplication Push { get; private set; }

    /// <summary>The send pump, so a teardown test can read what its quiesce observed (#1006).</summary>
    internal SendPump SendPumpForTest => _sendPump;

    /// <summary>Tests only: runs on entry to <see cref="Dispose"/>, so a test can see what was still running when it began (#1508).</summary>
    internal Action DisposingForTest { get; set; }

    /// <summary>The node this runtime's native blocks are registered under, so a teardown test can check who frees them (#1508).</summary>
    internal IResource ResourcesForTest => _resources;

    /// <summary>The ingress ring pool, so a teardown test can hold a ring the way a transport thread does (#1508).</summary>
    internal IngressRingPool IngressRingsForTest => _ingressRings;

    /// <summary>The owner routing (11 § 2.2), when an archetype declares owner fields; <see langword="null"/> otherwise.</summary>
    internal SelfTracker Self { get; private set; }

    /// <summary>The replication grid resolved at <c>Start</c>, or <see langword="null"/> when no profile observes anything.</summary>
    internal ReplicationGrid Grid { get; private set; }

    /// <summary>The send side: what carries a published frame to a link.</summary>
    public SendPump SendPump => _sendPump;

    /// <summary>The nominal tick period in seconds, <c>1 / BaseTickRate</c> — what the velocity codecs were sized against.</summary>
    public double NominalTickPeriodSeconds { get; }

    /// <summary>The same period in microseconds: what the catalog declares, and what the published period is a multiple of under overload dilation.</summary>
    public uint NominalTickPeriodUs { get; } = 1;

    /// <summary>
    /// The acceptor every transport reaches replication through. <see langword="null"/> on an inactive runtime, which therefore accepts nothing.
    /// </summary>
    public ISubscriptionAcceptor Acceptor { get; }

    /// <summary>
    /// <c>COMMANDS</c> messages received with no ingress path to take them — an inactive runtime, which has no session table and therefore no rings.
    /// </summary>
    /// <remarks>
    /// Counted rather than ignored, and it should stay at zero: a session cannot exist without a session table, so a message arriving here at all means a
    /// connection outlived the runtime that admitted it. A client sending a well-formed, in-state message is never disconnected for it.
    /// </remarks>
    public long CommandMessagesDropped => Volatile.Read(ref _commandMessagesDropped);

    /// <summary>The largest tick multiplier the runtime may fall back to, from <see cref="OverloadDetector.MaxTickMultiplier"/>.</summary>
    public int LargestTickMultiplier { get; } = 1;

    /// <summary>Whether this object would hand a transport a connection: it was built with declarations, and it has not been disposed.</summary>
    public bool IsAccepting => IsActive && !Volatile.Read(ref _disposed);

    // ── ISubscriptionsHost — explicitly, see the class remarks ──────────────────────────────────────────────────────────────────────────────────────────

    /// <inheritdoc />
    SubscriptionsSessions ISubscriptionsHost.Sessions => Registry.Sessions;

    /// <inheritdoc />
    SessionTable ISubscriptionsHost.SessionTable => _sessions;

    /// <inheritdoc />
    byte[] ISubscriptionsHost.CatalogJson => Catalog?.Utf8;

    /// <inheritdoc />
    ulong ISubscriptionsHost.CatalogHash => Catalog?.Hash ?? 0;

    /// <inheritdoc />
    /// <remarks>
    /// Read off the emitted catalog rather than off the registry's declarations, because the catalog carries the built-in metrics too: an application that
    /// declares none still publishes tick and per-system figures, and a <c>STATS</c> capability refused on the strength of the registry would deny a client
    /// the eleven built-ins it was entitled to.
    /// </remarks>
    bool ISubscriptionsHost.HasMetrics => Catalog?.Canonical?.Metrics is { Length: > 0 };

    /// <inheritdoc />
    bool ISubscriptionsHost.IsAccepting => IsAccepting;

    /// <inheritdoc />
    uint ISubscriptionsHost.CurrentTick => Volatile.Read(ref _currentTick);

    /// <inheritdoc />
    uint ISubscriptionsHost.TickPeriodUs => Volatile.Read(ref _tickPeriodUs);

    /// <inheritdoc />
    /// <remarks>
    /// Derived at the moment it is asked for, from the timestamp the tick published — the only shape that can answer the question. It is NOT clamped to the
    /// period: a tick that ran long genuinely is further into itself than its nominal period, and reporting the period back would hide exactly the overrun a
    /// client uses this value to notice.
    /// </remarks>
    uint ISubscriptionsHost.MicrosecondsIntoTick
    {
        get
        {
            var origin = Volatile.Read(ref _tickOriginTimestamp);
            if (origin == 0)
            {
                // No tick has started yet: the honest answer is "at its beginning", not a duration measured from the process's own epoch.
                return 0;
            }

            var elapsed = Stopwatch.GetTimestamp() - origin;
            if (elapsed <= 0)
            {
                return 0;
            }

            var microseconds = elapsed * MicrosecondsPerStopwatchTick;
            return microseconds >= uint.MaxValue ? uint.MaxValue : (uint)microseconds;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Straight into the session's ingress ring (P1-05). A <see cref="WireFormatException"/> out of the decode is deliberately not caught here: the connection
    /// is what turns it into the close code the protocol names, and swallowing it would leave a malformed client connected.
    /// </remarks>
    bool ISubscriptionsHost.RequestPong(SessionId session, uint clientMs) => _sendPump != null && _sendPump.RequestPong(session, clientMs);

    /// <inheritdoc />
    bool ISubscriptionsHost.RequestKick(SessionId session, ushort code, string reason) => _sendPump != null && _sendPump.RequestKick(session, code, reason);

    /// <inheritdoc />
    IngressPolicy ISubscriptionsHost.IngressPolicy => _ingressPolicy;

    /// <summary>
    /// Refuses inbound rails that would not do what they say (11 § 4.2): no budget when clients can send commands, a budget below the largest message a
    /// session may send (it would be refused forever), and an abuse rule that is off or cannot be converted to the clock.
    /// </summary>
    /// <param name="options">The options.</param>
    /// <param name="commandTypes">The command types the catalog declares, <c>ClientRegion</c> included.</param>
    internal static void ValidateIngressRails(SubscriptionsOptions options, int commandTypes)
    {
        if (commandTypes > 0 && options.IngressBytesPerSecond <= 0)
        {
            throw new InvalidOperationException(
                $"The catalog has {commandTypes} command type(s), so clients can send commands, and SubscriptionsOptions.IngressBytesPerSecond is not set. "
                + "It is each session's inbound budget and has no default: size it from your commands' rate and size (a player sending 20 small "
                + "commands a second needs a few KiB/s).");
        }

        if (options.IngressBytesPerSecond > 0 && options.IngressBytesPerSecond < options.ClientMessageBytes)
        {
            throw new InvalidOperationException(
                $"SubscriptionsOptions.IngressBytesPerSecond ({options.IngressBytesPerSecond}) is below ClientMessageBytes ({options.ClientMessageBytes}): "
                + "the budget is one second deep, so a message of the largest allowed size would be refused forever. Raise the budget or lower the cap.");
        }

        if (options.AbuseWindow <= TimeSpan.Zero || options.AbuseWindow > TimeSpan.FromHours(1))
        {
            throw new InvalidOperationException($"SubscriptionsOptions.AbuseWindow ({options.AbuseWindow}) must be positive and at most an hour.");
        }

        if (options.AbuseRefusalsPerWindow <= 0 || options.AbuseWindows <= 0)
        {
            throw new InvalidOperationException(
                $"SubscriptionsOptions.AbuseRefusalsPerWindow ({options.AbuseRefusalsPerWindow}) and AbuseWindows ({options.AbuseWindows}) must be positive: "
                + "the abuse rule is always on. To make it lenient, raise them.");
        }
    }

    /// <inheritdoc />
    long ISubscriptionsHost.PolicyRefusalsOf(SessionId session) => _ingress?.RowOf(session)?.PolicyRefusals ?? 0;

    /// <inheritdoc />
    int ISubscriptionsHost.RefuseCommands(SessionId session, ReadOnlySpan<byte> message) => _ingress?.RefuseCommands(session, message) ?? 0;

    /// <inheritdoc />
    void ISubscriptionsHost.BindSessionLink(SessionId session, ISubscriptionLink link)
    {
        if (link == null)
        {
            _sendPump?.DetachLink(session);
            return;
        }

        // The hand-off counters are zeroed HERE, on the admitting thread, before the client can send anything and before any tick prepares the slot. Doing it
        // in the tick's prologue instead put a second writer on the send-side line: the link is bound before WELCOME, so a PING can be calling NotePing while
        // the tick is clearing the whole struct — which is not a shape SUB-05's allow-list permits, however benign a lost first acknowledgement is.
        var frames = _frames;
        if (frames != null && session.IsValid && session.Slot < Options.MaxSessions)
        {
            ref var send = ref frames.SendStateOf(session.Slot);

            // The slot's last session gave its frame blocks back when the slot was recycled (SUB-40): zeroing the struct over a block would lose it for good.
            Debug.Assert(!send.BlockInSlot(0).IsValid && !send.BlockInSlot(1).IsValid, "a session slot is bound while it still holds a frame block (SUB-40)");
            SessionSendState.Initialize(ref send);

            // Silence is measured from the handshake, not from the first PING: a client that completes HELLO and then says nothing must be closed on the same
            // schedule as one that stops mid-session, and a zero here would exempt it forever.
            send.NotePing(Volatile.Read(ref _policyClockUs));
        }

        _sendPump?.AttachLink(session, link);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Onto the slot's send-side line, where the producer reads it. It lands after <see cref="ISubscriptionsHost.BindSessionLink"/> has zeroed the struct —
    /// the connection calls the two in that order on one thread — so the grant is never cleared by the slot's own initialisation.
    /// </remarks>
    void ISubscriptionsHost.NoteCapsGranted(SessionId session, Capabilities caps)
    {
        var frames = _frames;
        if (frames == null || !session.IsValid || session.Slot >= Options.MaxSessions)
        {
            return;
        }

        // The slot must still name THIS session, for the reason NoteSessionPing gives: a HELLO that completes after its session has closed and its row has
        // been re-leased would otherwise grant STATS to whoever holds the slot now — a session that never asked for the capability, and whose client closes
        // 1002 when a block it did not negotiate arrives.
        if (_sessions == null || _sessions.IdAt(session.Slot) != session)
        {
            return;
        }

        frames.SendStateOf(session.Slot).NoteCapsGranted(caps);
    }

    /// <inheritdoc />
    void ISubscriptionsHost.NoteWelcomePeriod(SessionId session, uint tickPeriodUs)
    {
        var frames = _frames;
        if (frames == null || !session.IsValid || session.Slot >= Options.MaxSessions || _sessions == null || _sessions.IdAt(session.Slot) != session)
        {
            return;
        }

        frames.SendStateOf(session.Slot).NoteWelcomePeriod(tickPeriodUs);
    }

    /// <inheritdoc />
    void ISubscriptionsHost.NoteSessionPing(SessionId session, uint appliedTick)
    {
        var frames = _frames;
        if (frames == null || !session.IsValid || session.Slot >= Options.MaxSessions)
        {
            return;
        }

        // The slot must still name THIS session. A late PING from a socket whose session has closed would otherwise land its acknowledgement and its
        // heard-from mark on whoever holds the slot now, suppressing that session's lag skip and its silence close — the one transport-side entry point that
        // did not validate what every other one does.
        if (_sessions == null || _sessions.IdAt(session.Slot) != session)
        {
            return;
        }

        ref var send = ref frames.SendStateOf(session.Slot);
        send.NotePing(Volatile.Read(ref _policyClockUs));
        send.ReportAppliedTick(appliedTick);
    }

    /// <inheritdoc />
    void ISubscriptionsHost.OnCommands(SessionId session, ReadOnlySpan<byte> message)
    {
        var ingress = _ingress;
        if (ingress == null)
        {
            Interlocked.Increment(ref _commandMessagesDropped);
            return;
        }

        ingress.OnCommands(session, message);
    }

    /// <summary>
    /// Publishes where the tick is, for the transport threads that answer <c>WELCOME</c> and <c>PONG</c>.
    /// </summary>
    /// <param name="tickNumber">The tick about to run. Truncated to the wire's <c>u32</c>, which wraps after 2³² ticks — 1.4 years at 100 Hz.</param>
    /// <param name="tickOriginTimestamp">The <see cref="Stopwatch"/> timestamp the tick started at; the driver already took it for its delta time.</param>
    /// <param name="tickMultiplier">The overload multiplier this tick was scheduled at, so the published period is the dilated one, not the nominal.</param>
    /// <remarks>
    /// <para>
    /// Called once per tick on the tick driver, before any worker wakes. Three volatile writes, no allocation, no lock — and nothing at all on a runtime whose
    /// application declared no subscriptions, which is what "an unused subsystem costs a database exactly nothing" has to mean on the tick path as well.
    /// </para>
    /// <para>
    /// <b>The origin is published before the tick number, and a reader can still straddle the pair.</b> Both orders leave the same one-tick worst case — an old
    /// number against a new origin reads as a tick that started just now, a new number against an old origin as one that started a period ago — so the origin
    /// goes first and the tick number, which NAMES the interval, becomes visible last. A client's clock is a min-offset estimator over many samples
    /// (<c>design/Subscriptions/05-sdks.md</c>), so one straddled <c>PONG</c> is filtered rather than believed.
    /// </para>
    /// </remarks>
    internal void PublishTickState(long tickNumber, long tickOriginTimestamp, int tickMultiplier)
    {
        var multiplier = Math.Max(1, tickMultiplier);
        PublishTickState(new TickPublishState
        {
            TickNumber = tickNumber,
            OriginTimestamp = tickOriginTimestamp,
            Multiplier = multiplier,
            WallPeriodUs = NominalTickPeriodUs * (long)multiplier,
            SimPeriodUs = NominalTickPeriodUs,
        });
    }

    /// <summary>Publishes this tick's state to replication (#1695): see <see cref="TickPublishState"/>.</summary>
    /// <param name="state">The tick's state, filled by the runtime at tick start.</param>
    internal void PublishTickState(in TickPublishState state)
    {
        if (!IsActive)
        {
            return;
        }

        Volatile.Write(ref _tickOriginTimestamp, state.OriginTimestamp);

        // The tick state before the clock: the clock's advance decides whether this tick's skips count. The period a WELCOME tells a client is the one the
        // frames announce (#1699) — an unpaced average only once it has moved by 10 % — so a client's first frame owes it nothing it was not told.
        var periodUs = (uint)Math.Clamp(state.WallPeriodUs, 1, uint.MaxValue);
        if (_frames != null)
        {
            _frames.SetTickPublishState(in state);
            periodUs = _frames.AnnouncedPeriodBaselineUs;
        }

        Volatile.Write(ref _tickPeriodUs, periodUs);
        AdvancePolicyClock(state.OriginTimestamp, state.WallPeriodUs, state.HeldBefore);

        // D11: the identity quarantine ages on exactly the ticks that advance a skip run, so it outlasts every run that could still be served (SUB-06). The
        // drain that reads this runs at this tick's end, on this thread.
        if (_frames != null)
        {
            NetIds.AgesOnDrain = _frames.SkipsCountThisTick;
        }

        Volatile.Write(ref _currentTick, (uint)state.TickNumber);
        var tickNumber = state.TickNumber;

        // Before any system of this tick emits: what a tick no frame stage encoded left behind is discarded, not delivered later.
        Events?.OnTickStart((uint)tickNumber);
    }

    /// <summary>
    /// Tells every connected client that the engine is now held after <paramref name="heldTick"/>, or running again (#1700, design Runtime/17 § 6.2): each
    /// linked send pump sends a header-only <c>TICK</c> with <c>PAUSED</c> on a hold — then every 500 ms while it lasts, and to a session admitted during
    /// it — and one without on the resume.
    /// </summary>
    /// <param name="held">Whether the engine is held.</param>
    /// <param name="heldTick">The last tick that ran before the hold; ignored on a resume.</param>
    /// <remarks>
    /// Called by the runtime's tick control: on a hold, after the held tick's frames are published (<c>SendPump.PublishAndWake</c>), so every link receives
    /// them before the keepalive; on a resume, before or after the next tick. Any thread; nothing on a runtime with no subscriptions.
    /// </remarks>
    internal void NotifyHoldChanged(bool held, long heldTick) => _sendPump?.NotifyHoldChanged(held, heldTick);

    /// <summary>SUB-15's mutant: the policy clock advances one period per tick whatever passed, which is the tick count the engine used before.</summary>
    internal bool PolicyClockCountsTicksForTest { get; set; }

    /// <summary>The policy clock now, in microseconds; see <see cref="_policyClockUs"/>.</summary>
    internal long PolicyClockUs => Volatile.Read(ref _policyClockUs);

    /// <summary>
    /// Advances the policy clock by the time since the previous tick began, capped at two wall periods — at one when the engine was held in between; the
    /// first tick counts one period.
    /// </summary>
    /// <param name="tickOriginTimestamp">This tick's start, a <see cref="Stopwatch"/> timestamp.</param>
    /// <param name="periodUs">The wall period the tick runs at.</param>
    /// <param name="heldBefore">Whether the engine was held between the previous tick and this one.</param>
    /// <remarks>
    /// <para>Tick driver only, so the read-modify-write is a plain one; transport threads read the result through <see cref="PolicyClockUs"/>.</para>
    /// <para>
    /// <b>A hold ages nothing (#1699, design Runtime/17 § 3.2).</b> The clock is frozen while the engine is held — no tick runs to advance it — and the first
    /// tick after the hold must not charge the held span either: its interval holds the hold, which the stall cap would still count as two periods against
    /// every session's silence, skip credit and reliable backlog. It is charged at most ONE period, the on-schedule share of the interval the hold
    /// interrupted, which is the most that can have been the session's time rather than the operator's.
    /// </para>
    /// </remarks>
    private void AdvancePolicyClock(long tickOriginTimestamp, long periodUs, bool heldBefore = false)
    {
        var advanceUs = periodUs;
        var intervalUs = periodUs;
        if (_policyClockOrigin != 0)
        {
            intervalUs = (long)((tickOriginTimestamp - _policyClockOrigin) * (1_000_000d / Stopwatch.Frequency));
            advanceUs = PolicyClockCountsTicksForTest ? periodUs : Math.Clamp(intervalUs, 0, (heldBefore ? 1 : 2) * periodUs);

            // The close report's longest interval is a server stall's measure; a hold is not one.
            if (heldBefore)
            {
                intervalUs = advanceUs;
            }
        }

        _policyClockOrigin = tickOriginTimestamp;
        var clock = _policyClockUs + advanceUs;
        Volatile.Write(ref _policyClockUs, clock);
        _frames?.SetPolicyClock(clock, intervalUs);
    }

    /// <summary>The replication state of a replicated archetype, or <see langword="null"/> when it is not replicated.</summary>
    /// <param name="archetypeCatalogId">The archetype's process-global catalog id.</param>
    /// <returns>The state, or <see langword="null"/>.</returns>
    public ArchetypeReplicationState StateOf(ushort archetypeCatalogId)
    {
        for (var i = 0; i < Plans.Length; i++)
        {
            if (Plans[i].ArchetypeCatalogId == archetypeCatalogId)
            {
                return _replicationStates[i];
            }
        }

        return null;
    }

    /// <summary>The compiled plan of a replicated archetype by its wire name, or <see langword="null"/>.</summary>
    /// <param name="name">The archetype's wire name.</param>
    /// <returns>The plan, or <see langword="null"/>.</returns>
    public CompiledProjectionPlan PlanNamed(string name)
    {
        foreach (var plan in Plans)
        {
            if (string.Equals(plan.Name, name, StringComparison.Ordinal))
            {
                return plan;
            }
        }

        return null;
    }

    /// <summary>
    /// Builds one replication state per replicated archetype and publishes it to that archetype's cluster state.
    /// </summary>
    /// <remarks>
    /// <see cref="ArchetypeReplicationState.AttachTo"/> rather than a raw field assignment: it remembers the attachment so disposal clears the ECS's own
    /// reference, and the ECS holds that reference through a cluster drain that must never throw.
    /// </remarks>
    private ArchetypeReplicationState[] AttachReplicationStates(DatabaseEngine engine, IResource parent, NetIdAllocator netIds)
    {
        var states = new ArchetypeReplicationState[Plans.Length];
        CatalogPlan wire = null;

        // Assigned to the field as they are created rather than at the end: a throw half way through has to reach Dispose with the states already built, or
        // their pools' native slabs and their registry nodes outlive the runtime that failed to start.
        _replicationStates = states;
        for (var i = 0; i < Plans.Length; i++)
        {
            var plan = Plans[i];
            var clusterState = ClusterStateOf(engine, plan);
            states[i] = new ArchetypeReplicationState($"Subscriptions.Replication.{plan.Name}", parent, engine.MemoryAllocator, plan.BlockLayout, Options,
                netIds);

            // The motion rule's teleport threshold and its heartbeat are both expressed in ticks, so the state carries the nominal period rather than
            // assuming one: a 10 Hz runtime left at the default would get a threshold six times too tight and a heartbeat six times too long.
            states[i].TickPeriodSeconds = NominalTickPeriodSeconds;
            states[i].SizeClampCounters(plan.Fields.Length + plan.OwnerFields.Length);
            states[i].AttachWideSections(plan, engine.MemoryAllocator, Options);

            // A collection's buffer segment, and the catalog section its stored body decodes with when its element names entities (13 § 6.5).
            wire ??= plan.Collections.Length > 0 ? CatalogPlan.Compile(Catalog.Canonical) : null;
            states[i].AttachCollections(plan, engine, wire?.ArchetypeByName(plan.Name));
            states[i].AttachTo(clusterState);

            // The membership signal, on for every replicated archetype: the engine's own pushes — spawns, destroys, WriteSpatial, migrations — ride it.
            clusterState.TrackStructureChanges = true;
        }

        return states;
    }

    private static ArchetypeClusterState ClusterStateOf(DatabaseEngine engine, CompiledProjectionPlan plan)
    {
        var states = engine._archetypeStates;
        var clusterState = states != null && plan.ArchetypeCatalogId < states.Length ? states[plan.ArchetypeCatalogId]?.ClusterState : null;
        if (clusterState == null)
        {
            throw new InvalidOperationException(
                $"Archetype '{plan.Name}' is replicated and this engine holds no cluster state for it. Replication follows entities through their clusters, " +
                "so the archetype has to be cluster-backed and initialised — call DatabaseEngine.InitializeArchetypes before TyphonRuntime.Start().");
        }

        return clusterState;
    }

    /// <summary>Whether the application declared anything at all. Nothing declared means nothing built.</summary>
    private static bool HasDeclarations(SubscriptionsRegistry registry) =>
        registry.Archetypes.Count > 0
        || registry.Profiles.Count > 0
        || registry.Commands.Count > 0
        || registry.Events.Count > 0
        || registry.Metrics.Count > 0
        || registry.Sessions.DeclaredKinds.Count > 0;

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// <b>The reverse of construction, and it is load-bearing.</b> Each replication state detaches itself from its cluster state before it frees its
    /// directory and returns its pool's slabs, so no drain that runs afterwards can reach freed native memory. The session table goes last because a session
    /// row outlives the blocks it was watching, never the other way round.
    /// </para>
    /// <para>
    /// <b>The identity allocator is not touched.</b> It is shared with nothing here and owned by <see cref="TyphonRuntime"/>, whose tick end drains its
    /// quarantine — disposing it from this object would free it while a tick past the shutdown check could still reach it.
    /// </para>
    /// </remarks>
    public void Dispose()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        // Published, not merely assigned: a transport thread reads it through IsAccepting to stop taking connections, and that read is on another core.
        Volatile.Write(ref _disposed, true);
        DisposingForTest?.Invoke();

        // Disposed, not cleared. A disposed state refuses every call that could reach its freed memory, and keeping the array intact leaves the pool counters
        // and the drain-fault count readable afterwards — which is what a shutdown leak is diagnosed from, and what this slice's teardown test asserts on.
        var states = _replicationStates;
        for (var i = 0; i < states.Length; i++)
        {
            states[i]?.Dispose();
        }

        // After the states, whose entries were its only writers.
        References?.Dispose();

        // Disposed and KEPT, where it used to be nulled. A transport thread can be inside a HELLO while this runs, and the table is built for exactly that —
        // it latches, waits for the callers already inside and then answers every later call as it would for a slot that is gone. Nulling the field instead
        // turned that designed-for race into a NullReferenceException on a network thread, which is the one outcome neither side can do anything about.
        _sessions?.Dispose();

        // Before the rings and the assembler. Its Dispose closes every link — which is what ends a transport thread's receive, and with it the COMMANDS that
        // write into a ring — and quiesces the pumps, each of which holds a pointer into the assembler's frame pool for the duration of one send.
        _sendPump?.Dispose();

        // After the table, and in this order for the same reason as the states above: the table is what stops new sessions reaching a ring, so the rings go
        // once nothing can take one. The ingress latches its transport calls and waits for the ones still framing a record (#1508), then drops its rows, so
        // the pool's Dispose frees slabs no row names and no transport thread is writing.
        _ingress?.Dispose();
        _ingressRings?.Dispose();

        // #1006: the quiesce above is bounded, so a pump can still be inside a send here, holding a pointer into a frame-pool slab. The assembler leaves those
        // slabs allocated rather than free them under a socket; its send states need no such care, being managed memory it references.
        _frames?.Dispose(pumpsStillRunning: (_sendPump?.PumpsStillRunningAtDispose ?? 0) > 0);

        // Last, and only now (#1508): every object above has unregistered what it freed, and a frame pool keeping its slabs for a send still on a socket has
        // unregistered itself with them, so what this frees is whatever a constructor that threw part way left behind. Then off the tree, which this node's
        // own Dispose does not do and the scheduler's — already gone, or not yet — will not do for it.
        if (_resources != null)
        {
            _resources.Dispose();
            _resources.Parent.RemoveChild(_resources);
        }
    }

    /// <summary>
    /// Releases the tick as durable and starts the send of every frame it produced.
    /// </summary>
    /// <param name="tick">The tick whose unit of work has flushed.</param>
    /// <remarks>
    /// Called by the tick driver at the publication gate, after the flush and only on a tick that earned publication — SUB-02's whole content in one call.
    /// </remarks>
    internal void PublishFrames(long tick) => _sendPump?.PublishAndWake(tick);

    /// <summary>
    /// Throws away what the tick produced, closing every session that produced a frame.
    /// </summary>
    /// <returns>How many sessions were closed.</returns>
    /// <remarks>
    /// The other half of the gate: a tick that aborted, failed its fence, faulted a replication stage or failed its flush has frames in slots that can never
    /// be sent, and the clients holding their baselines have to be told so.
    /// </remarks>
    internal int DiscardFrames() => _sendPump?.DiscardProduced() ?? 0;

    private static string[] PlanNames(CompiledProjectionPlan[] plans)
    {
        var names = new string[plans.Length];
        for (var a = 0; a < plans.Length; a++)
        {
            names[a] = plans[a].Name;
        }

        return names;
    }

    /// <summary>A resource-graph node its parent's disposal skips: what is registered under it is freed by the object that created it, and only then.</summary>
    /// <remarks>
    /// <see cref="ResourceNode"/> disposes every child by cascade, which makes the tree a second owner of every native block registered in it. That is
    /// harmless for memory only the disposing thread reaches; it is a use-after-free for memory other threads read until their owner has quiesced them (#1508).
    /// </remarks>
    private sealed class OwnedResourceNode : ResourceNode
    {
        public OwnedResourceNode(string id, IResource parent) : base(id, ResourceType.Node, parent)
        {
        }

        /// <inheritdoc />
        public override bool DisposeWithParent => false;
    }
}
