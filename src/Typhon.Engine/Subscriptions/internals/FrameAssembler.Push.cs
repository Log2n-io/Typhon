using System;
using System.Diagnostics;
using System.Threading;
using Typhon.Protocol;

namespace Typhon.Engine.Internals;

/// <summary>The frame stage's session half: every session bound to a profile, served from <see cref="PushReplication"/>'s cell index.</summary>
/// <remarks>
/// <para>
/// <b>No known-set.</b> A session's records are gathered by <see cref="PushReplication.Gather"/> into per-archetype sub-lists, encoded by
/// <see cref="EntitiesEncoder"/>, and published through the send state and frame pool. What a session knows is geometry, not a per-entity set.
/// </para>
/// <para>
/// <b>A frame that is not published is caught up from the push log</b> on the session's next frame, while every missed tick is still in it; after that, the
/// next frame is a RESET that re-delivers the view cell by cell. Measured by <see cref="PushReplication.LogCatchUps"/> and
/// <see cref="PushReplication.Resets"/>.
/// </para>
/// </remarks>
internal sealed unsafe partial class FrameAssembler
{
    /// <summary>The push path, when some profile observes an archetype.</summary>
    internal PushReplication Push;

    /// <summary>The served realm's frame, which every <c>RESET</c> frame carries as its first block (<c>typhon.3</c>); set by the runtime.</summary>
    internal RealmFrame Realm;

    private const int RealmBlockBound = EntitiesEncoder.RealmBlockBound;

    /// <summary>A <c>SOURCES</c> block's own bytes: type, the length prefix, the record count.</summary>
    private const int SourcesHeaderBound = 1 + 5 + 5;

    /// <summary>The declared profiles, which name each session's observer.</summary>
    internal SubscriptionProfiles Profiles;

    /// <summary>The explicit group sets' requests and answers (14 § 4); null when no set is explicit.</summary>
    internal GroupRequests Requests;

    /// <summary>The engine, whose EntityMap and clusters a followed entity's position is read from (09 § 6).</summary>
    internal DatabaseEngine Engine;

    /// <summary>The ingress, whose session rows hold the region each ClientRegion session last sent (09 § 7).</summary>
    internal SubscriptionsIngress Ingress;

    private static readonly ClientRegionCommand NoRegion;

    /// <summary>Frames whose followed entity was gone, served at its last position instead (09 § 6, Q6). The application rebinds or unplaces.</summary>
    public long BoundLost;

    // The entity each push session follows this tick (Bind or AroundControlled), or Null; resolved in the parallel chunk, not the serial prologue.
    private EntityId[] _pushFollow = [];

    // Per slot: the last position a followed entity was read at, and for which session generation — what a session keeps when its entity is gone.
    private readonly Vector3D[] _followed = [];
    private readonly uint[] _followedGeneration = [];
    private readonly EntityId[] _followedEntity = [];
    private readonly bool[] _followedValid = [];

    private SessionId[] _pushSessions = [];
    private Vector3D[] _pushViewpoints = [];
    private bool[] _pushPlaced = [];
    private int[] _pushProfiles = [];
    private double[] _pushRadius = [];
    private bool[] _pushWorld = [];
    private bool[] _pushRegion = [];
    private int[] _pushDivisor = [];

    // Per push session this tick: the replication of its realm (R4.3).
    private PushReplication[] _pushReplication = [];
    private int _pushSessionCount;
    private int _pushCursor;

    // Sessions bound to no profile, served events alone (09 § 11): Broadcast and EmitTo reach them. Their last committed events tick, by slot.
    private SessionId[] _eventSessions = [];
    private int _eventSessionCount;
    private int _eventCursor;

    // Aggregates (09 § 8), by slot, committed with the frame: the tick of the session's last AGG, the anchor it was centred on, and the generation they
    // belong to (0: none sent yet, so the next is a RESET).
    private readonly uint[] _aggLastTick = [];
    private readonly ushort[] _aggGeneration = [];
    private readonly Vector3D[] _aggAnchor = [];

    // DEBUG (09 § 15), by slot, committed with the frame: the generation the grid was sent to (0: none yet) and the hash of the last PUSH_GEOMETRY sent.
    private readonly ushort[] _debugGeneration = [];
    private readonly ulong[] _debugHash = [];

    // A ClientRegion session's aggregate region at its last AGG, sorted (09 § 8): its hull less what its near tier held.
    private readonly uint[][] _aggRegion = [];
    private readonly int[] _aggRegionCount = [];

    // A ClientRegion session's aggregate coverage at its last fresh AGG (#1760), committed with it: a fingerprint of the hull and near window its region was
    // measured from. A fresh AGG due with no row changed since and the same coverage has nothing to say and selects nothing.
    private readonly ulong[] _aggFingerprint = [];

    // The grid the session's last AGG described: a session whose profile names another grid starts it with a RESET, never a delta on the other's base.
    private readonly AggregateCounts[] _aggGrid = [];

    // The AGG rows owed to the session's next frames (09 § 8, #1738), committed with the frame: an AGG past its share of the frame sends a prefix and
    // owes the rest, [start, end) of these, ascending by tile — a row index of _aggGrid, or −1 for a region tile that left (sent as zero). Grown, never
    // shrunk, like _aggRegion.
    private readonly int[][] _aggOwedRows = [];
    private readonly uint[][] _aggOwedTiles = [];
    private readonly int[] _aggOwedStart = [];
    private readonly int[] _aggOwedEnd = [];

    // Whether the session's last AGG was carried and no AGG has been selected since: what changed during the carry — a tile stamped, a region tile left —
    // goes with that next one. Read by tests' quiet points alone.
    private readonly bool[] _aggCarried = [];

    // An AGG block's bytes before its rows: type, the length prefix BeginLengthPrefixed reserves (5), varu grid, u8 flags, varu row count.
    private const int AggregateHeaderBound = 1 + 5 + 5 + 1 + 5;

    /// <summary>Serial: collects this tick's push sessions and their viewpoints, prepares their rows, and indexes the push events.</summary>
    private void BeginPushTick()
    {
        _pushSessionCount = 0;
        _pushCursor = 0;
        _eventSessionCount = 0;
        _eventCursor = 0;
        if (Push == null || Profiles == null)
        {
            return;
        }

        // This tick's rejections, sorted by session into the acknowledgement history (11 § 2.3).
        RecordAcks();

        // Overload (09 § 10): while the tick is stretched, every profile is served half as often (up to every fourth tick) and every Sphere session's LOD
        // level rises a step (the budget loop adds it); the enter budget shrinks by the multiplier. Stateless: it follows the multiplier the tick started
        // with, and the detector's hold is what brings it back.
        var multiplier = Math.Max(1, Volatile.Read(ref _tickMultiplier));
        var overload = multiplier > 1 ? 1 : 0;
        var n = 0;
        var tick = (uint)_tick;
        var hub = Push.Hub;
        NoteRealmMoves();
        foreach (var session in _sessions)
        {
            var hasProfile = Profiles.TryGetProfile(session, out var profile, out var world, out var divisor);

            // The session's realm this tick (R4.3, 12-realms § 1.3): its followed entity's for Bind and AroundControlled — after this tick's fence, so a
            // teleport moves its sessions in the same tick — realm 0 for At, and otherwise where the application placed it.
            var source = hasProfile ? Profiles.SourceOf(profile) : ViewpointSource.Placed;
            var follow = EntityId.Null;
            int realm;
            var stalePlacement = false;

            // Session(s).Follow(e) (12-realms § 2.2 Q5) outranks whatever the profile declared, and is legal on every shape: on a Sphere it is the centre and
            // the realm, on a World or a ClientRegion the realm alone (§ 1.5), because those shapes have no centre to move. Both anchors come out of ONE row
            // read: the follow has to be asked for unconditionally — that is how the engine learns a session follows nothing — and asking separately would be
            // a second identity check and gate load per session per tick for a field adjacent to the one the Controlled case wants anyway.
            _sessions.AnchorsOf(session, out var controlledEntity, out var followed);
            if (!followed.IsNull)
            {
                follow = followed;
                // Bind's staleness rule, not Controlled's: the Self reverse map NoteRealmMoves walks is keyed on what a session CONTROLS, and a followed
                // entity is deliberately absent from it (that map is how owner fields find their session, and a follower gets none). So the crossing is
                // noticed the other way, through the moved set.
                realm = AnchorRealm(session, follow, _anyRealmMoves && _movedEntities.Contains(follow.RawValue));
                source = ViewpointSource.Bound;
            }
            else
            {
                switch (source)
                {
                    case ViewpointSource.Fixed:
                        realm = RealmId.Default.Value;
                        break;
                    case ViewpointSource.Bound:
                        follow = Profiles.BoundEntityOf(profile);
                        realm = AnchorRealm(session, follow, _anyRealmMoves && _movedEntities.Contains(follow.RawValue));
                        break;
                    case ViewpointSource.Controlled:
                        follow = controlledEntity;
                        realm = AnchorRealm(session, follow, _anyRealmMoves && Self == null && _movedEntities.Contains(follow.RawValue));
                        break;
                    default:
                        realm = PlacedRealm(session, out stalePlacement);
                        break;
                }
            }

            // The realm's kind picks the profile's variant (12-realms § 1.4) — in the switch itself, so a realm and variant change is one reset. A realm no
            // session may be in (no replication declared) puts the session in none; a kind the profile excludes serves it nothing there. A placement in an
            // incarnation that is gone is gone, whatever now holds its id (RLM-06).
            var kind = stalePlacement ? RealmGone : RealmKindOf(realm);
            if (kind == RealmGone && realm != RealmId.NoneValue)
            {
                // The realm was unregistered and a fence found it empty and removed it, with this session still in it (12-realms § 1.6, Q7). Nothing else can
                // produce this: Enter and Place refuse an unregistered realm, and a followed entity's realm is registered while the entity is alive — so an
                // unresolvable realm on a session that is in one means the realm went out from under it. The id may already be registered again — reused once
                // the removal was durable (RLM-06) — and a placed session then compares incarnations rather than ids: it stays out of the new realm.
                //
                // It is noticed HERE rather than at the fence that removes the realm because the realm table is the engine's and the sessions are not: the
                // fence cannot reach them. The prologue already resolves every session's realm, so this is one comparison on a value it was going to compute.
                RealmClosed(session, (ushort)realm, source);
                realm = RealmId.NoneValue;
                kind = RealmGone;
                RealmsClosed++;
            }

            if (kind == UnreplicatedRealm)
            {
                realm = RealmId.NoneValue;
                RealmsUnreplicated++;
            }
            else if (hasProfile)
            {
                var variant = Profiles.VariantOf(profile, kind);
                if (variant < 0)
                {
                    RealmsUnserved++;
                }

                hasProfile = variant >= 0 && Profiles.IsServed(variant);
                if (hasProfile)
                {
                    profile = variant;
                    world = Profiles.IsWorld(variant);
                    divisor = Profiles.DivisorOf(variant);
                }
            }

            PrepareSession(session);
            var state = StateOf(session);
            PushReplication replication = null;
            if (hasProfile && realm != RealmId.NoneValue)
            {
                // Its realm-local slot and link state. A new slot while the client still holds frames: what it holds is another realm's, or this realm's
                // from before the slot went back — only a RESET says what it holds now (SUB-29).
                replication = hub.Place(session, (ushort)realm, tick, out var joined);
                if (joined && state != null && state.FramesProduced > 0)
                {
                    state.PendingReset = true;
                }
            }
            else
            {
                hub.Leave(session.Slot);
            }

            NoteRealm(session, state, realm);
            if (replication == null)
            {
                // No profile, no realm or one replication does not serve: no view. A broadcast or an EmitTo still reaches it (09 § 11), and so do its SELF
                // and its acknowledgements (11 § 2), in a frame of those alone — which carries its REALM on a switch.
                if (_eventSessionCount == _eventSessions.Length)
                {
                    Array.Resize(ref _eventSessions, Math.Max(16, _eventSessionCount * 2));
                }

                _eventSessions[_eventSessionCount++] = session;
                continue;
            }

            // A stepped tick serves every session whatever its rate class (§ 6.5 g): the step is the frame someone is waiting for.
            divisor = _steppedTick ? 1 : Math.Min(divisor << overload, 4);

            if (n == _pushSessions.Length)
            {
                var grown = Math.Max(16, n * 2);
                Array.Resize(ref _pushSessions, grown);
                Array.Resize(ref _pushViewpoints, grown);
                Array.Resize(ref _pushPlaced, grown);
                Array.Resize(ref _pushProfiles, grown);
                Array.Resize(ref _pushRadius, grown);
                Array.Resize(ref _pushFollow, grown);
                Array.Resize(ref _pushWorld, grown);
                Array.Resize(ref _pushRegion, grown);
                Array.Resize(ref _pushDivisor, grown);
                Array.Resize(ref _pushReplication, grown);
            }

            _pushWorld[n] = world;
            _pushRegion[n] = Profiles.RegionOf(profile);
            _pushDivisor[n] = divisor;
            _pushFollow[n] = follow;
            _pushReplication[n] = replication;
            switch (source)
            {
                case ViewpointSource.Fixed:
                    _pushPlaced[n] = true;
                    _pushViewpoints[n] = Profiles.PlacementOf(profile);
                    break;
                case ViewpointSource.Bound:
                case ViewpointSource.Controlled:
                    // Placed once its entity is read, in the session's chunk; a session that follows nothing yet is nowhere, as an unplaced one is.
                    _pushPlaced[n] = false;
                    break;
                default:
                    _pushPlaced[n] = _sessions.TryGetViewpoint(session, out var viewpoint);
                    _pushViewpoints[n] = viewpoint;
                    break;
            }

            _pushProfiles[n] = profile;

            // The radius this frame is gathered at: the session's run-time one when SetRadius gave it one, its profile's R′ otherwise (09 § 3–4).
            var radius = _sessions.Radius(session);
            // Bounded by the variant serving the realm (12-realms § 1.4): SetRadius was checked against the declared profile, whose maximum may be wider
            // than the window this realm was sized for.
            _pushRadius[n] = radius > 0 ? Math.Min(radius, Profiles.MaxRadiusOf(profile)) : Profiles.RadiusOf(profile);
            _pushSessions[n++] = session;
            // Only a World session served this tick can fill: a rate class skips the others (the check the frame stage repeats below).
            if (world && (divisor <= 1 || ((_tick + session.Slot) % (uint)divisor) == 0))
            {
                replication.NoteWorldSession(session, state != null && state.PendingReset);
            }
        }

        _pushSessionCount = n;

        // Slots of sessions that closed or lost their profile since the last sweep go back, and so do their realm observations.
        hub.SweepUnplaced(tick);
        SweepObservers(tick);
        hub.SetOverloadStep(overload);

        // Every tick the track runs is indexed in every served realm, sessions bound or not: the index is the tick's log slot, and its cell changes are the
        // occupancy's only input (SUB-24). A tick left unindexed would leave the occupancy short of its spawns and crossings. After the index, whose finish
        // brought the occupancy to this tick: the occupied cells in order, for the World fills still under way.
        hub.BuildIndexes();

        // Events (09 § 11): this tick's emissions, encoded once — after projection, so their entities' netIds exist — into the event log.
        if (Events != null)
        {
            // The prologue holds no epoch of its own, and resolving an entity reads the EntityMap and the cluster layout through chunk accessors.
            using var epoch = EpochGuard.Enter(Engine.EpochManager);
            var netIds = new BoundViewpoint(Engine) { Push = Push };
            try
            {
                Events.EncodeTick((uint)_tick, ref netIds, Push.Hub);
            }
            finally
            {
                netIds.Dispose();
            }
        }

        // Distance LOD: the far flushes into the tick's log slot — folded by their stage, or here when the index was built here.
        if (n > 0)
        {
            hub.EndFarFolds();
        }

        // The LOD census, recounted before this tick's commits move it — only while a level is in use (09 § 10).
        hub.RecountLevels(_pushSessions, n);

        // Shadow oracle: every 50 ticks, up to eight sessions compared with the geometry. Serial, and before the frames: the anchors it reads are the
        // committed ones, which is what the shadows describe.
        if (Push.Shadow && _tick % 50 == 49)
        {
            // Sampled now, CHECKED at the start of the next tick's blocks step — after this tick's frames are published and before the next projection
            // moves any block. Checking here would compare this tick's projected positions against last tick's frames.
            var sample = Math.Min(n, 8);
            for (var i = 0; i < sample; i++)
            {
                var k = (int)((i * (long)n) / sample);
                _pushReplication[k].QueueShadowCheck(_pushSessions[k], in Profiles.SetOf(_pushProfiles[k]));
            }
        }

        // A diagnostic, and it allocates: only where phase timing was asked for.
        if (PhaseTimingEnabled && _tick % 500 == 0)
        {
            ReportPush();
        }
    }

    private void ReportPush()
    {
        var p = Push;
        var f = 1000d / Stopwatch.Frequency;
        Console.Error.WriteLine(
            $"  PUSH: {_pushSessionCount} sessions; slots pushed {p.Hub.SlotsPushed}, events {p.Events}; enters {p.Enters}, leaves {p.Leaves}, updates {p.Updates}; "
            + $"cells delivered {p.CellsDelivered}, sweeps {p.Sweeps} ({p.SweepSlots} slots); resets {p.Resets}; "
            + $"serial prepare {p.Hub.PrepareTicks * f:F0} ms, index {p.IndexTicks * f:F0} ms "
            + $"(sort {p.SortTicks * f:F0}, merge {p.MergeTicks * f:F0}, finish {p.FinishTicks * f:F0}), gather busy {p.GatherTicks * f:F0} ms (cumulative)");
        // Realms (R4.6): the realms served now, with their sessions and the tick's events each; activations, deactivations and refusals since Start.
        var hub = p.Hub;
        if (hub.Active.Length > 1 || hub.RealmsActivated > 0 || RealmsUnreplicated > 0 || RealmsUnserved > 0 || RealmsClosed > 0)
        {
            var served = new System.Text.StringBuilder();
            foreach (var r in hub.Active)
            {
                served.Append($" {r.ServedRealm}:{r.SessionsHere}s/{r.Events}e");
            }

            Console.Error.WriteLine(
                $"  PUSH REALMS: {hub.Active.Length} served [realm:sessions/events{served}]; activated {hub.RealmsActivated}, deactivated {hub.RealmsDeactivated}, "
                + $"unservable {hub.RealmsUnservable}; session-ticks in an unreplicated realm {RealmsUnreplicated}, in an excluded kind {RealmsUnserved}; "
                + $"sessions whose realm closed under them {RealmsClosed}");
        }

        Console.Error.WriteLine(
            $"  PUSH CELLS: delivery {p.DeliverTicks * f:F0} ms, {p.DeliverDecoded} decoded for {p.DeliverEntered} entered; "
            + $"sweep {p.SweepTicks * f:F0} ms, {p.SweepDecoded} decoded for {p.SweepSlots} in the cell; empty skipped {p.EmptyCellsSkipped}");
        Console.Error.WriteLine($"  PUSH LOD: far fold phase {p.FarPhase} window {p.FarWindow}; updates withheld {p.UpdatesDeferred}, far flushes {p.FarFlushes}, crescent states {p.FarCrescentStates}, fold tail {p.FarEndTicks * f:F0} ms; levels raised {p.LevelRaises}, lowered {p.LevelLowers}; radius cells off {p.RadiusShrinks}, back {p.RadiusGrows}; overload step {p.OverloadStep}");
        Console.Error.WriteLine(
            $"  PUSH LOG: catch-ups {p.LogCatchUps} over {p.LogCatchUpTicks} missed ticks; resets: too old {p.LogTooOld}, ambiguous {p.LogAmbiguous}; "
            + $"gap re-pushes {p.GapRepushes}, "
            + $"occupancy recounts {p.OccupancyRecounts} ({p.RecountTicks * f:F0} ms)");
        if (p.Hub.ValidateClustersPerTick > 0)
        {
            var groups = new System.Text.StringBuilder();
            for (var a = 0; a < _plans.Length; a++)
            {
                var planGroups = _plans[a].Groups;
                for (var g = 0; planGroups != null && g < planGroups.Length; g++)
                {
                    var n = p.Hub.ForgottenGroups(a, g);
                    if (n > 0)
                    {
                        groups.Append($" {_plans[a].Name}.{planGroups[g].Name}={n}");
                    }
                }
            }

            Console.Error.WriteLine($"  PUSH VALIDATOR: {p.Hub.ValidatedSlots} slots checked, forgotten pushes {p.Hub.ForgottenPushes} (motion {p.Hub.ForgottenMotion});{groups}");
        }

        Console.Error.WriteLine("  PUSH MIGRATION: " + p.MigrationSummary() + $"orphans: release {p.OrphanRelease}, migrate {p.OrphanMigrate}, drain {p.OrphanDrain}");
        if (p.Shadow)
        {
            Console.Error.WriteLine(
                $"  PUSH SHADOW: {p.ShadowChecks} checks over {p.ShadowChecked} expected entities: illegal records {p.ShadowIllegal}, "
                + $"missing {p.ShadowMissing}, extra {p.ShadowExtra} (gone {p.ExtraGone}, outside {p.ExtraOutside} by "
                + $"{(p.ExtraOutside == 0 ? 0d : p.ExtraOutsideDistSum / p.ExtraOutside):F2} m, undelivered {p.ExtraUndelivered}; gone: in unoccupied slot {p.GoneInUnoccupiedSlot}, other {p.GoneOccupiedButNotProjected}, nowhere {p.GoneNowhere})");
        }
    }

    /// <summary>Parallel: this chunk's share of the push sessions, taken from a shared cursor.</summary>
    private void ExecutePushSessions(FrameWorkerScratch scratch, ref FrameCounters counters)
    {
        if (_pushSessionCount + _eventSessionCount == 0)
        {
            return;
        }

        long enters = 0, leaves = 0, updates = 0, lost = 0;

        // One reader for this worker's whole share: its accessors stay cached across the followed sessions it serves.
        var follow = new BoundViewpoint(Engine);
        try
        {
            while (true)
            {
                var i = Interlocked.Increment(ref _pushCursor) - 1;
                if (i >= _pushSessionCount)
                {
                    break;
                }

                var published = -1;
                AssemblePush(i, scratch, ref follow, ref lost, ref counters, ref enters, ref leaves, ref updates, ref published);

                // The budget loop, fed with every frame the session was given or had nothing for (09 § 10). World and ClientRegion sessions have no
                // LOD. The budget is read here, in the session's chunk, not in the serial prologue: a row per session there was a cache miss per session
                // in series.
                if (published >= 0 && !_pushWorld[i] && !_pushRegion[i])
                {
                    var session = _pushSessions[i];
                    _pushReplication[i].Pace(session, published, _sessions.BudgetOf(session), Volatile.Read(ref _tickSeconds));
                }
            }
        }
        finally
        {
            follow.Dispose();
        }

        if (lost > 0)
        {
            Interlocked.Add(ref BoundLost, lost);
        }

        if (_eventSessionCount > 0)
        {
            var locator = new BoundViewpoint(Engine);
            try
            {
                while (true)
                {
                    var i = Interlocked.Increment(ref _eventCursor) - 1;
                    if (i >= _eventSessionCount)
                    {
                        break;
                    }

                    AssembleEventsOnly(_eventSessions[i], scratch, ref locator, ref counters);
                }
            }
            finally
            {
                locator.Dispose();
            }
        }

        Interlocked.Add(ref Push.Enters, enters);
        Interlocked.Add(ref Push.Leaves, leaves);
        Interlocked.Add(ref Push.Updates, updates);
    }

    // ══ Sessions in realms (R4.3, 12-realms § 1) ══════════════════════════════════════════════════════════════════════════════════════════════════════

    /// <summary>The engine holds more than one realm: a session is then in none until placed, entered or anchored (12-realms § 1.2).</summary>
    internal bool MultiRealm;

    // Per session slot: the entity a Bind or AroundControlled session followed at its last placement, the realm that entity was in, and for which session
    // generation — the anchor's realm, kept in step by the fence's realm moves rather than read per session per tick.
    private EntityId[] _anchorEntity = [];
    private int[] _anchorRealm = [];
    private ushort[] _anchorGeneration = [];

    // This tick: the entities the fence moved across realms (their raw ids, reused set); and every anchor must be read again (the first tick, or one
    // after a tick the track missed).
    private readonly System.Collections.Generic.HashSet<ulong> _movedEntities = [];
    private bool _anyRealmMoves;
    private bool _anchorsStale;
    private long _realmTick;

    // Per session slot: the realm incarnation the session observes for the realm policy (RLM-03), for which session generation, and the last tick it was
    // seen doing so.
    private Realm[] _observedIncarnation = [];
    private ushort[] _observedGeneration = [];
    private uint[] _observedSeen = [];

    // Realm frames and kinds by realm id, built once per registered realm (the Realm object is the identity: an id reused after an Unregister is a new
    // frame).
    private RealmFrame[] _realmFrames = [];
    private int[] _realmKinds = [];
    private object[] _realmFrameOwners = [];

    /// <summary>What <see cref="RealmKindOf"/> answers for a registered realm no session may be in: no replication declared (12-realms § 2.1).</summary>
    private const int UnreplicatedRealm = -2;

    /// <summary>
    /// What <see cref="RealmKindOf"/> answers for no realm at all, and for one that is not registered — which, for a session that is IN one, means removed.
    /// </summary>
    private const int RealmGone = -1;

    /// <summary>
    /// Moves a session whose realm was removed under it into none, and tells the application once.
    /// </summary>
    /// <remarks>
    /// Both halves of "once" are here. The session table's stored realm is cleared, so a placed session stops resolving the dead id; and the anchor cache is
    /// cleared, so an entity-anchored session whose entity died with the realm stops being answered the dead realm from <see cref="AnchorRealm"/>'s memory of
    /// it. Miss either and the event fires on every tick for the rest of the session.
    /// </remarks>
    private void RealmClosed(SessionId session, ushort realm, ViewpointSource source)
    {
        if (source is ViewpointSource.Bound or ViewpointSource.Controlled)
        {
            var slot = session.Slot;
            if (slot < (uint)_anchorRealm.Length)
            {
                _anchorRealm[slot] = RealmId.NoneValue;
            }
        }

        _sessions.NoteRealmClosed(session, realm);
    }

    /// <summary>Session-ticks whose realm had been removed under them, cumulative — one per session that lost a realm, not one per tick after.</summary>
    public long RealmsClosed;

    /// <summary>Sessions whose realm has no replication declared — a followed entity that entered one — and so are in none; per session per tick.</summary>
    public long RealmsUnreplicated;

    /// <summary>Sessions in a realm whose kind their profile excludes (<c>NotIn</c>), served nothing there; per session per tick.</summary>
    public long RealmsUnserved;

    private void EnsureRealmSlots()
    {
        if (_anchorEntity.Length == _states.Length)
        {
            return;
        }

        var n = _states.Length;
        _anchorEntity = new EntityId[n];
        _anchorRealm = new int[n];
        _anchorGeneration = new ushort[n];
        _observedIncarnation = new Realm[n];
        _observedGeneration = new ushort[n];
        _observedSeen = new uint[n];
    }

    /// <summary>The realm the application placed a session in; unplaced, realm 0 on an engine with one realm and none on one with several.</summary>
    /// <param name="session">The session.</param>
    /// <param name="stale">Set when the session was placed in an incarnation of that id the realm table no longer holds: removed, and perhaps registered
    /// again since (RLM-06 reuses an id within the session once its emptiness is durable).</param>
    private int PlacedRealm(SessionId session, out bool stale)
    {
        var realm = _sessions.RealmOf(session);
        stale = false;
        if (realm >= 0 && realm != RealmId.NoneValue)
        {
            var placedIn = _sessions.RealmIncarnationOf(session);
            stale = placedIn != null && !ReferenceEquals(placedIn, Engine?.RealmTable?.TryGet((ushort)realm));
        }

        return realm >= 0 ? realm : MultiRealm ? RealmId.NoneValue : RealmId.Default.Value;
    }

    /// <summary>
    /// The fence's realm moves this tick (C4): a controlled entity that crossed takes its sessions along in this tick — one pass over the moves, through the
    /// Control map, never over the sessions. A tick the track did not run for lost its moves, so every anchor is read again.
    /// </summary>
    private void NoteRealmMoves()
    {
        EnsureRealmSlots();
        _anchorsStale = _realmTick == 0 || _tick != _realmTick + 1;
        _realmTick = _tick;
        _anyRealmMoves = false;
        _movedEntities.Clear();
        var states = MultiRealm ? Engine?._stateByRouting : null;
        if (states == null)
        {
            return;
        }

        foreach (var engineState in states)
        {
            var clusters = engineState?.ClusterState;
            if (clusters == null || clusters.LastTickRealmChanges == 0)
            {
                continue;
            }

            _anyRealmMoves = true;
            var moves = clusters.LastFenceRealmChanges;
            for (var m = 0; m < moves.Count; m++)
            {
                var move = moves[m];
                var raw = (ulong)move.EntityId;
                _movedEntities.Add(raw);
                for (var slot = Self?.FirstControlling(raw) ?? -1; slot >= 0; slot = Self.NextControlling(slot))
                {
                    if (_anchorEntity[slot].RawValue == raw)
                    {
                        _anchorRealm[slot] = move.ToRealm;
                    }
                }
            }
        }
    }

    /// <summary>
    /// The realm of the entity a session follows: read when the session, its entity or <paramref name="stale"/> says so, kept in step by
    /// <see cref="NoteRealmMoves"/> otherwise. An entity never read is nowhere; one that is gone leaves the session in its last realm (09 § 6).
    /// </summary>
    private int AnchorRealm(SessionId session, EntityId entity, bool stale)
    {
        if (!MultiRealm)
        {
            return RealmId.Default.Value;
        }

        var slot = session.Slot;
        var fresh = _anchorGeneration[slot] != session.Generation || _anchorEntity[slot] != entity;
        if (fresh || stale || _anchorsStale)
        {
            var found = entity.IsNull ? -1 : ProbeRealm(entity);
            if (found >= 0)
            {
                _anchorRealm[slot] = found;
            }
            else if (fresh)
            {
                _anchorRealm[slot] = RealmId.NoneValue;
            }

            _anchorGeneration[slot] = session.Generation;
            _anchorEntity[slot] = entity;
        }

        return _anchorRealm[slot];
    }

    // One EntityMap probe: a session's entity changed, or the anchors are stale. Rare by construction, so the reader is made per probe.
    private int ProbeRealm(EntityId entity)
    {
        using var epoch = EpochGuard.Enter(Engine.EpochManager);
        var probe = new BoundViewpoint(Engine);
        try
        {
            return probe.TryRealm(entity, out var realm) ? realm : -1;
        }
        finally
        {
            probe.Dispose();
        }
    }

    /// <summary>
    /// The session's realm this tick, and what its next frame says about it: a switch away from a realm its client holds entities of forces a RESET now
    /// (SUB-29); one from nothing rides the first frame that has something to say. The session observes its realm for the realm policy.
    /// </summary>
    private void NoteRealm(SessionId session, SessionFrameState state, int realm)
    {
        if (state == null || Realm == null)
        {
            return;
        }

        state.PendingRealm = realm;
        state.PendingFrame = FrameOf(realm);
        var held = state.CommittedRealm;
        if (realm != held && held >= 0 && held != RealmId.NoneValue)
        {
            state.PendingReset = true;
        }

        Observe(session, realm);
    }

    /// <summary>
    /// Before a <c>RESET</c> that switches the session's realm is published: the transport's view of it (<see cref="SessionRealmView"/>), so a command the
    /// client builds in the new realm can never be decoded over the old one. Called after every point that can refuse the frame, just before it is published.
    /// </summary>
    private void PublishRealmView(SessionId session, SessionFrameState state, bool reset)
    {
        if (!reset || Realm == null || state.PendingRealm == state.CommittedRealm)
        {
            return;
        }

        var ingress = Ingress;
        if (ingress != null)
        {
            var previous = ingress.RealmViewOf(session);
            ingress.PublishRealmView(new SessionRealmView(session, state.PendingRealm, state.PendingFrame, state.CommittedRealm, previous?.Frame, (uint)_tick));
        }
    }

    /// <summary>A published <c>RESET</c> carried the session's pending realm: it is what its client holds now.</summary>
    private void CommitRealm(SessionFrameState state)
    {
        if (Realm == null)
        {
            return;
        }

        if (state.CommittedRealm != state.PendingRealm)
        {
            state.PreviousRealm = state.CommittedRealm;
            state.RealmSwitchTick = (uint)_tick;
        }

        state.CommittedRealm = state.PendingRealm;
    }

    /// <summary>A realm's frame for the event encoder (SUB-30); null for none. Serial: the frame prologue.</summary>
    internal RealmFrame RealmFrameFor(ushort realm) => FrameOf(realm);

    /// <summary>The <c>REALM</c> block's frame for <paramref name="realm"/>; <see langword="null"/> for none, which the block writes as <c>REALM(NONE)</c>.</summary>
    private RealmFrame FrameOf(int realm) => ResolveRealm(realm) >= 0 ? (realm == RealmId.Default.Value || !MultiRealm ? Realm : _realmFrames[realm]) : null;

    /// <summary>
    /// A realm's kind (its canonical index, which picks its sessions' profile variants): -1 for none or an unregistered realm, <see cref="UnreplicatedRealm"/>
    /// for one no session may be in.
    /// </summary>
    private int RealmKindOf(int realm) => ResolveRealm(realm);

    private int ResolveRealm(int realm)
    {
        if (realm < 0 || realm == RealmId.NoneValue)
        {
            return -1;
        }

        if (!MultiRealm)
        {
            return 0;
        }

        var owner = Engine?.RealmTable?.TryGet((ushort)realm);
        if (realm >= _realmFrames.Length)
        {
            Array.Resize(ref _realmFrames, Math.Max(realm + 1, Math.Max(8, _realmFrames.Length * 2)));
            Array.Resize(ref _realmKinds, _realmFrames.Length);
            Array.Resize(ref _realmFrameOwners, _realmFrames.Length);
        }

        if (!ReferenceEquals(_realmFrameOwners[realm], owner) || (_realmFrames[realm] == null && _realmKinds[realm] >= 0))
        {
            _realmFrameOwners[realm] = owner;
            var replication = owner?.Config?.Replication;
            if (owner == null)
            {
                _realmFrames[realm] = null;
                _realmKinds[realm] = -1;
            }
            else if (replication == null && realm != RealmId.Default.Value)
            {
                _realmFrames[realm] = null;
                _realmKinds[realm] = UnreplicatedRealm;
            }
            else if (Profiles.KindIndex(replication?.Kind ?? "") < 0)
            {
                // A kind the subscriptions never declared: nothing could say which variant serves it. Refused at Start for the realms registered by
                // then; one registered later is treated as a realm no session may be in, and counted.
                _realmFrames[realm] = null;
                _realmKinds[realm] = UnreplicatedRealm;
            }
            else
            {
                _realmKinds[realm] = Profiles.KindIndex(replication?.Kind ?? "");
                try
                {
                    _realmFrames[realm] = realm == RealmId.Default.Value
                        ? Realm
                        : SubscriptionsRuntime.BuildRealmFrame(Engine, _options, (ushort)realm, _realmKinds[realm]);
                }
                catch (ArgumentException)
                {
                    // A frame its values cannot make (a registration after Start the REALM validation refuses): no session may be in the realm,
                    // counted — the tick never throws.
                    _realmFrames[realm] = null;
                    _realmKinds[realm] = UnreplicatedRealm;
                }
            }
        }

        return _realmKinds[realm];
    }

    // A session observes the realm it is in (RLM-03): the realm policy keeps an observed realm active. Counted once per session, moved with it.
    private void Observe(SessionId session, int realm)
    {
        var table = MultiRealm ? Engine?.RealmTable : null;
        if (table == null)
        {
            return;
        }

        var slot = session.Slot;
        if (_observedGeneration[slot] != session.Generation)
        {
            Unobserve(slot);
            _observedGeneration[slot] = session.Generation;
        }

        _observedSeen[slot] = (uint)_tick;
        var incarnation = realm == RealmId.NoneValue ? null : table.TryGet((ushort)realm);
        if (ReferenceEquals(incarnation, _observedIncarnation[slot]))
        {
            return;
        }

        Unobserve(slot);
        if (incarnation != null)
        {
            RealmTable.AddObserver(incarnation);
            _observedIncarnation[slot] = incarnation;
        }
    }

    // The count is the incarnation's, released on the object it was taken on: a removed realm's is dropped with it, and an id registered again since
    // (RLM-06) starts from none — never inheriting, nor losing, a count that was another realm's.
    private void Unobserve(int slot)
    {
        var observed = _observedIncarnation[slot];
        _observedIncarnation[slot] = null;
        if (observed != null)
        {
            RealmTable.RemoveObserver(observed);
        }
    }

    // Every 64 ticks: a session no longer seen (closed) stops observing. Serial, after the tick's sessions.
    private void SweepObservers(uint tick)
    {
        var table = MultiRealm ? Engine?.RealmTable : null;
        if (table == null || tick % 64 != 0)
        {
            return;
        }

        for (var slot = 0; slot < _observedIncarnation.Length; slot++)
        {
            if (_observedIncarnation[slot] != null && _observedSeen[slot] != tick)
            {
                Unobserve(slot);
            }
        }
    }

    /// <summary>
    /// A followed session's viewpoint: its entity's position after this tick's fence (09 § 6), read here, in the session's parallel chunk. An entity that
    /// is gone leaves the session at the last position it was read at, and counts <see cref="BoundLost"/>; with none yet, the session is nowhere.
    /// </summary>
    private void ResolveFollowed(int index, SessionId session, ref BoundViewpoint follow, ref long lost)
    {
        var slot = session.Slot;
        if ((uint)slot >= (uint)_followed.Length)
        {
            return;
        }

        var entity = _pushFollow[index];
        if (follow.TryRead(entity, out var centre))
        {
            _followed[slot] = centre;
            _followedGeneration[slot] = session.Generation;
            _followedEntity[slot] = entity;
            _followedValid[slot] = true;
            _pushViewpoints[index] = centre;
            _pushPlaced[index] = true;
            return;
        }

        // Only the same entity's last position: a session switched to an entity that cannot be read yet is nowhere, not where the previous one was.
        if (_followedValid[slot] && _followedGeneration[slot] == session.Generation && _followedEntity[slot] == entity)
        {
            lost++;
            _pushViewpoints[index] = _followed[slot];
            _pushPlaced[index] = true;
        }
    }

    /// <summary>Tests only: the last position a session's followed entity was read at, and whether there is one.</summary>
    internal bool TryGetFollowed(SessionId session, out Vector3D position)
    {
        position = default;
        var slot = session.Slot;
        if ((uint)slot >= (uint)_followed.Length || !_followedValid[slot] || _followedGeneration[slot] != session.Generation)
        {
            return false;
        }

        position = _followed[slot];
        return true;
    }

    // published: the bytes the session's frame published, or zero when it had nothing to say; left as it was when no frame was made — not its tick, or a
    // frame refused (degraded, lagging, no slot, oversize, no pool): the budget loop reads the link's rate, and a refusal is congestion, not quiet.
    // A cursor older than the reliable ring: what the session is owed is gone, so it cannot be kept reliable (SUB-35). The skip sweep closes such a session
    // first; this is the backstop, reached only by a bound the sweep does not see.
    private void CloseIfUnreliable(SessionId session, bool lagging)
    {
        if (lagging && _sessions.RequestClose(session, SessionCloseReason.Lagging, CloseCodes.TryAgainLater))
        {
            Interlocked.Increment(ref _sessionsClosedReliable);
        }
    }

    /// <summary>
    /// A session bound to no profile: a frame of the events routed to it — broadcasts and its own <c>EmitTo</c> — since its last one, and nothing else
    /// (09 § 11). No frame when none is owed; a frame not sent leaves the events owed, caught up from the log.
    /// </summary>
    private void AssembleEventsOnly(SessionId session, FrameWorkerScratch scratch, ref BoundViewpoint locator, ref FrameCounters counters)
    {
        var state = StateOf(session);
        var slot = session.Slot;
        if (state == null || state.Generation != session.Generation || (uint)slot >= (uint)_states.Length)
        {
            return;
        }

        // The session's own limit (C10), as a push session's: an events-only session is not exempt from the frame size it was admitted with.
        var limit = FrameLimitOf(session);
        var events = Events;
        var count = 0;
        var bytes = 0;
        var lost = 0L;
        if (events != null)
        {
            // No view, so no geometric route; a ToRealm announcement of its realm still reaches it (12-realms § 3).
            var nowhere = new NoEventGeometry(state.PendingRealm is >= 0 and < RealmId.NoneValue ? (ushort)state.PendingRealm : RealmId.NoneValue,
                Engine?.RealmTable);
            events.Collect(scratch.EventPicks, state.EventsCursor, (uint)_tick, EntityId.Null, session, ref nowhere, out count, out bytes, out lost);
            events.CollectReliable(scratch.EventPicks, state, (uint)_tick, EntityId.Null, session, ref nowhere, limit / 2, out var reliable,
                out var reliableBytes, out var lagging);
            CloseIfUnreliable(session, lagging);
            if (bytes + reliableBytes > limit / 2)
            {
                events.ShedTo(scratch.EventPicks, (limit / 2) - reliableBytes, ref count, ref bytes, ref lost);
            }

            count += reliable;
            bytes += reliableBytes;
        }

        var reset = state.PendingReset;

        // A session's first published frame in a realm — its first, or after a switch — is a RESET carrying its REALM (typhon.3, SUB-29): decided before
        // SELF, which sends every owner group on a RESET.
        var first = Realm != null && state.PendingRealm != state.CommittedRealm;
        PrepareSelf(session, state, reset || first, scratch, ref locator, out var self);

        // The SubscribeRequest answers it is owed (14 § 4): no profile names a set, so each is an error, a pending subscription's NotInProfile. Metered as
        // the push path's are (#1764): what the events, the REALM and SELF leave of the frame's other half, at most a quarter of the frame, the first
        // answer always; the rest stay owed, in order. Unmetered, a burst of refusals at a small limit made a frame over it, rebuilt identical each tick.
        scratch.GroupRecords.Clear();
        var answerShare = _options.FrameBudgetOffForTest
            ? int.MaxValue
            : Math.Min(limit - (limit / 2) - EntitiesEncoder.MaxHeaderBytes - 16 - RealmBlockBound - SelfBound(in self), limit / 4);
        Requests?.Emit(session, null, scratch, _sessions.ProfileName(session), maxBytes: answerShare);

        // A period change is owed even with nothing else to say (D4): a header-only TICK(N, PERIOD). Never a session's first frame, though — that waits for
        // something to say, as below, and carries the period then.
        ref var send = ref SendStateOf(slot);
        var period = PeriodOwedBy(state, ref send);
        var periodOwed = PeriodAloneMakesAFrame(state, period);
        if (count == 0 && !reset && !self.Write && self.Acks == 0 && scratch.GroupRecords.Count == 0 && !periodOwed)
        {
            state.EventsCursor = (uint)_tick;
            events?.CommitReliable(state, scratch.EventPicks);
            CommitSelf(session, state, in self, -1, ref counters);
            return;
        }

        // ... and only once it has something to say: a frame for the REALM alone would be one more frame whose presence depends on when the session
        // connected. Nothing was published before it, so the store it clears is empty.
        reset |= first;

        var refused = Refused(state, _tick, ref send);
        if (refused != FrameSkipCause.None || !send.TryBeginFrame(out var sequence, out var recycled, _skipsCount))
        {
            NoteSkip(session, state, refused != FrameSkipCause.None ? refused : FrameSkipCause.InFlightFull);
            return;
        }

        var buffer = scratch.Bytes(64 + RealmBlockBound + bytes + SelfBound(in self) + SourcesBound(scratch));
        var writer = new WireWriter(buffer);
        period = PeriodOnReset(state, ref send, reset, period);
        EntitiesEncoder.WriteHeader(ref writer, (uint)_tick, (reset ? TickFlags.Reset : TickFlags.None) | _tickFlags, Realm != null, state.PendingFrame,
            period);
        WriteSources(ref writer, scratch);
        WriteSelf(ref writer, in self, scratch);
        if (count > 0)
        {
            events.Write(ref writer, scratch.EventPicks, count, lost);
        }

        var length = writer.Position;
        var block = recycled;
        var oversize = length > limit;
        if (oversize || (!Pool.TryRentOrKeep(length, ref block, out var previous) && !RentAfterRefusal(ref send, sequence, length, ref block, out previous)))
        {
            ReturnIfValid(block);
            send.AbandonFrame(sequence, _skipsCount);
            NoteSkip(session, state, oversize ? FrameSkipCause.Oversize : FrameSkipCause.PoolRefused);
            return;
        }

        ReturnIfValid(previous);
        buffer[..length].CopyTo(new Span<byte>(block.Bytes, block.Capacity));
        PublishRealmView(session, state, reset);
        send.PublishFrame(sequence, block, length, _tick);
        NotePeriodPublished(state, ref send, period);
        events?.NoteDelivered(count, lost);
        if (reset)
        {
            // A RESET clears the client's store: nothing is owed into it any more (SUB-36).
            ClearOwed(state);
        }

        Requests?.Retire(session, scratch.Answered);
        CommitSelf(session, state, in self, -1, ref counters);
        state.EventsCursor = (uint)_tick;
        events?.CommitReliable(state, scratch.EventPicks);
        state.PendingReset = false;
        if (reset)
        {
            CommitRealm(state);
        }

        state.BytesPublished += length;
        state.FramesProduced++;
        state.FramesSinceDegrade++;
        NoteProduced(session, state, sequence, length, reset);
        scratch.AddReady(session);
        counters.FramesProduced++;
        counters.BytesEncoded += length;
    }

    // The SOURCES block of the worker's group records, exactly as WriteSources writes it but for the length prefix and count at their widest; 0 when it
    // has none.
    private static int SourcesBound(FrameWorkerScratch scratch)
    {
        if (scratch.GroupRecords.Count == 0)
        {
            return 0;
        }

        var bytes = SourcesHeaderBound;
        foreach (var g in scratch.GroupRecords)
        {
            bytes += SourceRecordBytes(in g);
        }

        return bytes;
    }

    // One SOURCES record's encoding (WriteSources, TickWriter.WriteGroupRecord): an answer's kind and u16s, a gather record's kind, varu set and key.
    private static int SourceRecordBytes(in GroupRecord g) => g.Kind switch
    {
        SourceStatus.Applied => GroupRequests.AppliedAnswerBytes,
        SourceStatus.Error => GroupRequests.ErrorAnswerBytes,
        SourceStatus.GroupTruncated => 1 + WireWriter.VaruSize((uint)g.Set) + WireWriter.VaruSize((uint)g.Key),
        _ => 1 + WireWriter.VaruSize((uint)g.Set) + WireWriter.Varu64Size((ulong)((g.Key << 1) ^ (g.Key >> 63))),
    };

    /// <summary>
    /// The gather's SOURCES records in the room <paramref name="share"/> gives them (#1764), metered exactly: the truncations and releases always — a
    /// release's leaves are in the frame already —, then the completions in order while they fit, the first always; a completion past them is withheld,
    /// its key held whole (<see cref="GroupSessionState.HeldAll"/>) for a later frame to complete first. A count alone bounded them: a key with no member
    /// costs the fill nothing, so the enter budget's 500 completions a frame outgrew a small frame, and their reservation left the fit a negative target.
    /// </summary>
    /// <returns>The room the gather's records left of <paramref name="share"/>, for the answers.</returns>
    private static int MeterSources(PushReplication push, SessionId session, FrameWorkerScratch scratch, int share)
    {
        var records = scratch.GroupRecords;
        if (records.Count == 0)
        {
            return share;
        }

        var bytes = SourcesHeaderBound;
        foreach (var g in records)
        {
            bytes += g.Kind == GroupRecordKind.Complete ? 0 : SourceRecordBytes(in g);
        }

        var kept = 0;
        var withheld = false;
        foreach (var g in records)
        {
            if (g.Kind != GroupRecordKind.Complete)
            {
                continue;
            }

            var size = SourceRecordBytes(in g);
            if (kept > 0 && bytes + size > share)
            {
                withheld = true;
                break;
            }

            bytes += size;
            kept++;
        }

        if (withheld)
        {
            push.WithholdCompletions(session, records, kept);
        }

        return share - bytes;
    }

    // The SOURCES block of the worker's group records (14 § 3.5): the gather's, then the SubscribeRequest answers. Nothing when there are none.
    private static void WriteSources(ref WireWriter writer, FrameWorkerScratch scratch)
    {
        if (scratch.GroupRecords.Count == 0)
        {
            return;
        }

        var sourcesMark = TickWriter.BeginBlock(ref writer, BlockTypes.Sources);
        writer.WriteVaru((uint)scratch.GroupRecords.Count);
        foreach (var g in scratch.GroupRecords)
        {
            if (g.Kind == SourceStatus.Applied)
            {
                writer.WriteU8(g.Kind);
                writer.WriteU16((ushort)g.Key);
            }
            else if (g.Kind == SourceStatus.Error)
            {
                // An answer's request id in the key's low 16 bits, its code in the next 16.
                writer.WriteU8(g.Kind);
                writer.WriteU16((ushort)g.Key);
                writer.WriteU16((ushort)(g.Key >> 16));
            }
            else
            {
                TickWriter.WriteGroupRecord(ref writer, g.Kind, (uint)g.Set, g.Key);
            }
        }

        TickWriter.EndBlock(ref writer, sourcesMark);
    }

    /// <summary>
    /// The rows an <c>AGG</c> block carries, sorted by tile into the worker's scratch: in the region (every tile, or those meeting the radius around the
    /// anchor), and changed since the last AGG, or newly in the region, or — on a reset — not empty.
    /// </summary>
    private static int SelectAggregateRows(AggregateCounts counts, FrameWorkerScratch scratch, bool reset, uint last, double radius, Vector3D anchor,
        Vector3D lastAnchor)
    {
        var n = 0;
        var a = counts.ArchetypeCount;
        for (var r = 0; r < counts.Rows; r++)
        {
            var tile = counts.Tiles[r];
            if (radius > 0 && !counts.Meets(tile, anchor.X, anchor.Y, anchor.Z, radius))
            {
                continue;
            }

            bool send;
            if (reset)
            {
                send = false;
                for (var c = 0; c < a && !send; c++)
                {
                    send = counts.Counts[(r * a) + c] > 0;
                }
            }
            else
            {
                send = counts.Stamps[r] > last || (radius > 0 && !counts.Meets(tile, lastAnchor.X, lastAnchor.Y, lastAnchor.Z, radius));
            }

            if (!send)
            {
                continue;
            }

            if (n == scratch.AggRows.Length)
            {
                Array.Resize(ref scratch.AggRows, n * 2);
                Array.Resize(ref scratch.AggTiles, n * 2);
            }

            scratch.AggRows[n] = r;
            scratch.AggTiles[n++] = tile;
        }

        if (n > 1)
        {
            Array.Sort(scratch.AggTiles, scratch.AggRows, 0, n);
        }

        return n;
    }

    /// <summary>An <c>AGG</c> block (03 § 9): the grid, RESET, and each row's tile as a gap from the previous and its counts, one per grid archetype.</summary>
    private static void WriteAggregate(ref WireWriter w, AggregateCounts counts, ReadOnlySpan<int> rowsOf, ReadOnlySpan<uint> tiles, bool reset)
    {
        var mark = TickWriter.BeginBlock(ref w, BlockTypes.Agg);
        w.WriteVaru((uint)counts.GridIdx);
        w.WriteU8(reset ? (byte)1 : (byte)0);
        w.WriteVaru((uint)rowsOf.Length);
        var prev = -1L;
        var a = counts.ArchetypeCount;
        for (var i = 0; i < rowsOf.Length; i++)
        {
            var tile = tiles[i];
            w.WriteVaru((uint)(tile - prev - 1));
            prev = tile;
            var r = rowsOf[i];
            for (var c = 0; c < a; c++)
            {
                // Row −1: a tile that left a region's aggregate, sent as zero (SelectRegionAggregateRows).
                w.WriteVaru(r < 0 ? 0u : (uint)Math.Max(0, counts.Counts[(r * a) + c]));
            }
        }

        TickWriter.EndBlock(ref w, mark);
    }

    /// <summary>
    /// The rows of an AGG's rows <paramref name="from"/> on that fit <paramref name="budget"/> bytes, with what they encode to added to
    /// <paramref name="bytes"/> (03 § 9: the tile's gap from the previous row of the block, then a varu count per archetype) — exact, for the counts are
    /// stable while frames are assembled (SUB-02). The block's first row always fits: an aggregate always progresses.
    /// </summary>
    private static int MeterAggregate(AggregateCounts counts, ReadOnlySpan<int> rowsOf, ReadOnlySpan<uint> tiles, int from, int budget, ref int bytes)
    {
        var a = counts.ArchetypeCount;
        var i = from;
        for (; i < rowsOf.Length; i++)
        {
            var gap = i == 0 ? tiles[0] : tiles[i] - tiles[i - 1] - 1;
            var row = WireWriter.VaruSize(gap);
            var r = rowsOf[i];
            for (var c = 0; c < a; c++)
            {
                row += r < 0 ? 1 : WireWriter.VaruSize((uint)Math.Max(0, counts.Counts[(r * a) + c]));
            }

            if (i > 0 && bytes + row > budget)
            {
                break;
            }

            bytes += row;
        }

        return i;
    }

    /// <summary>
    /// A published AGG's rows past <paramref name="sent"/>, owed to the session's next frames (09 § 8, #1738); none when every row went. Committed with
    /// the frame (SUB-03).
    /// </summary>
    private void CommitAggregateOwed(int slot, ReadOnlySpan<int> rowsOf, ReadOnlySpan<uint> tiles, int sent, ref FrameCounters counters)
    {
        var owed = rowsOf.Length - sent;
        _aggOwedStart[slot] = 0;
        _aggOwedEnd[slot] = 0;
        _aggCarried[slot] = owed > 0;
        if (owed <= 0)
        {
            return;
        }

        if (_aggOwedRows[slot] == null || _aggOwedRows[slot].Length < owed)
        {
            var size = Math.Max(64, Math.Max(owed, (_aggOwedRows[slot]?.Length ?? 0) * 2));
            _aggOwedRows[slot] = new int[size];
            _aggOwedTiles[slot] = new uint[size];
        }

        rowsOf[sent..].CopyTo(_aggOwedRows[slot]);
        tiles[sent..].CopyTo(_aggOwedTiles[slot]);
        _aggOwedEnd[slot] = owed;
        counters.AggregatesCarried++;
    }

    /// <summary>Tests: the AGG rows owed to a session's next frames, 0 when none (09 § 8, #1738).</summary>
    internal int AggregateOwedOf(SessionId session) =>
        (uint)session.Slot < (uint)_aggOwedEnd.Length && _aggGeneration[session.Slot] == session.Generation
            ? _aggOwedEnd[session.Slot] - _aggOwedStart[session.Slot]
            : 0;

    /// <summary>
    /// Tests: whether a session's AGG still has something to say — rows owed, a carry not yet followed by a fresh AGG, or a row of the grid it was last sent
    /// changed since (09 § 8, #1738). A tile that changes, or a region tile that leaves, while an AGG is carried goes with the next one, up to an aggregate
    /// period after the carry ends: a quiet point waits for it.
    /// </summary>
    internal bool AggregatePendingOf(SessionId session)
    {
        var slot = session.Slot;
        if ((uint)slot >= (uint)_aggOwedEnd.Length || _aggGeneration[slot] != session.Generation || _aggGrid[slot] == null)
        {
            return false;
        }

        if (_aggOwedStart[slot] < _aggOwedEnd[slot] || _aggCarried[slot])
        {
            return true;
        }

        var grid = _aggGrid[slot];
        var last = _aggLastTick[slot];
        for (var r = 0; r < grid.Rows; r++)
        {
            if (grid.Stamps[r] > last)
            {
                return true;
            }
        }

        return false;
    }

    private void CommitAggregate(SessionId session, Vector3D anchor, FrameWorkerScratch region, AggregateCounts counts, ulong fingerprint)
    {
        var slot = session.Slot;
        _aggFingerprint[slot] = fingerprint;
        _aggLastTick[slot] = (uint)_tick;
        _aggAnchor[slot] = anchor;
        _aggGeneration[slot] = session.Generation;
        _aggGrid[slot] = counts;
        if (region != null)
        {
            var count = region.AggRegionCount;
            if (_aggRegion[slot] == null || _aggRegion[slot].Length < count)
            {
                _aggRegion[slot] = new uint[Math.Max(64, Math.Max(count, (_aggRegion[slot]?.Length ?? 0) * 2))];
            }

            Array.Copy(region.AggRegion, _aggRegion[slot], count);
            _aggRegionCount[slot] = count;
        }
    }

    /// <summary>
    /// A ClientRegion session's <c>AGG</c> rows (09 § 8): the tiles of its aggregate region — its hull less the cells its near tier delivered — that changed
    /// since its last AGG or that the region did not cover then; every non-empty one on a reset. The region's tiles are kept, sorted, for the next AGG.
    /// </summary>
    private int SelectRegionAggregateRows(PushReplication push, SessionId session, AggregateCounts counts, FrameWorkerScratch scratch, bool reset,
        uint last)
    {
        var slot = session.Slot;
        var previous = reset || _aggRegion[slot] == null ? [] : new ReadOnlySpan<uint>(_aggRegion[slot], 0, _aggRegionCount[slot]);
        var n = 0;
        var inRegion = 0;
        var a = counts.ArchetypeCount;
        for (var r = 0; r < counts.Rows; r++)
        {
            var tile = counts.Tiles[r];
            if (!push.RegionAggregates(session, counts, tile))
            {
                continue;
            }

            if (inRegion == scratch.AggRegion.Length)
            {
                Array.Resize(ref scratch.AggRegion, inRegion * 2);
            }

            scratch.AggRegion[inRegion++] = tile;
            bool send;
            if (reset)
            {
                send = false;
                for (var c = 0; c < a && !send; c++)
                {
                    send = counts.Counts[(r * a) + c] > 0;
                }
            }
            else
            {
                send = counts.Stamps[r] > last || previous.BinarySearch(tile) < 0;
            }

            if (!send)
            {
                continue;
            }

            if (n == scratch.AggRows.Length)
            {
                Array.Resize(ref scratch.AggRows, n * 2);
                Array.Resize(ref scratch.AggTiles, n * 2);
            }

            scratch.AggRows[n] = r;
            scratch.AggTiles[n++] = tile;
        }

        Array.Sort(scratch.AggRegion, 0, inRegion);
        scratch.AggRegionCount = inRegion;

        // A tile the region no longer covers gets a zero row: the client knows its hull but not which cells the near tier delivered, so a tile that left
        // because its last cell was delivered would otherwise keep its count beside the entities now held (09 § 8, a region's aggregate).
        var current = new ReadOnlySpan<uint>(scratch.AggRegion, 0, inRegion);
        foreach (var tile in previous)
        {
            if (current.BinarySearch(tile) >= 0)
            {
                continue;
            }

            if (n == scratch.AggRows.Length)
            {
                Array.Resize(ref scratch.AggRows, n * 2);
                Array.Resize(ref scratch.AggTiles, n * 2);
            }

            scratch.AggRows[n] = -1;
            scratch.AggTiles[n++] = tile;
        }

        if (n > 1)
        {
            Array.Sort(scratch.AggTiles, scratch.AggRows, 0, n);
        }

        return n;
    }

    /// <summary>
    /// A frame's enter budget (09 § 10): the profile's fill budget, or the engine's, halved per LOD level, divided by the overload multiplier, never below one.
    /// </summary>
    private int EnterBudget(int profile, int level) => Math.Max(1, (FillBudgetOf(profile) >> level) / Math.Max(1, Volatile.Read(ref _tickMultiplier)));

    /// <summary>The enters a frame of <paramref name="profile"/>'s fill may take before any LOD level: its <c>Fill</c>, or the engine's budget.</summary>
    private int FillBudgetOf(int profile)
    {
        var own = Profiles.FillBudgetOf(profile);
        return own > 0 ? own : Math.Max(1, _options.EnterBudgetPerFrame);
    }

    private void AssemblePush(int index, FrameWorkerScratch scratch, ref BoundViewpoint follow, ref long lost, ref FrameCounters counters, ref long enters,
        ref long leaves, ref long updates, ref int published)
    {
        var session = _pushSessions[index];
        var state = StateOf(session);
        if (state == null || state.Generation != session.Generation)
        {
            return;
        }

        // The replication of the session's realm: its geometry, its aggregates and its grid (R4.3).
        var push = _pushReplication[index];

        // A rate class: not this session's tick. Not a skip — nothing was refused — and the log carries the union on its next one. Staggered by slot so a
        // profile's sessions do not all land on the same tick.
        var divisor = _pushDivisor[index];
        if (divisor > 1 && ((_tick + session.Slot) % (uint)divisor) != 0)
        {
            return;
        }

        // A rate-classed session's degrade class runs on the same staggered tick as its rate class: on the bare tick, a divisor-2 session of odd slot at
        // degrade level 1 would pass one gate only on the ticks the other refuses, and never produce a frame — never closed either, since neither gate is a
        // skip of its run. An undivided session keeps the bare tick, so every session at one level lands on the same ticks.
        ref var send = ref SendStateOf(session.Slot);
        var refused = Refused(state, divisor > 1 ? _tick + session.Slot : _tick, ref send);
        if (refused != FrameSkipCause.None)
        {
            NoteSkip(session, state, refused);
            push.NoteNotPublished(session);
            return;
        }

        if (!send.TryBeginFrame(out var sequence, out var recycled, _skipsCount))
        {
            NoteSkip(session, state, FrameSkipCause.InFlightFull);
            push.NoteNotPublished(session);
            return;
        }

        var timing = PhaseTimingEnabled;
        var mark = timing ? Stopwatch.GetTimestamp() : 0L;

        scratch.BeginSession(_plans.Length);
        if (!_pushFollow[index].IsNull)
        {
            ResolveFollowed(index, session, ref follow, ref lost);
        }

        // The frame budget (15 § 4.2): the session's own limit, and what of it the cursor-driven steps may fill this frame.
        var limit = FrameLimitOf(session);
        scratch.FillAllowance = FillAllowanceOf(state, limit, state.PendingReset);

        // The session's visibility mask for this frame (14 § 6): a change of it makes this frame a RESET.
        push.NoteVisibility(session, _sessions.VisibilityOf(session));

        bool reset, complete;
        if (_pushRegion[index])
        {
            // The region the client last sent, read from its ingress row: the ingress drain wrote it earlier in this tick, and nothing writes it again
            // before the next one (SUB-05).
            var row = Ingress?.RowOf(session);
            var hasRegion = row is { HasRegion: true };
            var profile = _pushProfiles[index];
            var (nearBudget, nearCounts) = Profiles.NearOf(profile);
            reset = push.GatherRegion(session, hasRegion, in hasRegion ? ref row.Region : ref NoRegion, Profiles.MaxEdgeOf(profile), nearBudget, nearCounts,
                Volatile.Read(ref _tickSeconds), state.PendingReset, in Profiles.SetOf(profile), scratch, EnterBudget(profile, 0), ref enters, ref leaves,
                ref updates, out complete);
        }
        else
        {
            reset = _pushWorld[index]
                ? push.GatherWorld(session, state.PendingReset, in Profiles.SetOf(_pushProfiles[index]), scratch, EnterBudget(_pushProfiles[index], 0),
                    ref enters, ref leaves,
                    ref updates, out complete)
                : push.Gather(session, _pushPlaced[index], _pushViewpoints[index], _pushRadius[index], Profiles.BandsOf(_pushProfiles[index]),
                    state.PendingReset, in Profiles.SetOf(_pushProfiles[index]), scratch, _encodePlans,
                    EnterBudget(_pushProfiles[index], push.TargetLevelOf(session)), ref enters,
                    ref leaves, ref updates, out complete, Profiles.GroupsOf(_pushProfiles[index]));
        }

        if (timing)
        {
            var now = Stopwatch.GetTimestamp();
            counters.GatherTicks += now - mark;
            mark = now;
        }

        // A pending reset is owed whatever the gather found: a realm switch lands on a fresh realm-local state, whose gather has nothing of its own to reset,
        // while the client still holds the old realm's view (SUB-29).
        reset |= state.PendingReset;
        var flags = TickFlags.None;
        if (reset)
        {
            flags |= TickFlags.Reset;
            Interlocked.Increment(ref push.Resets);
        }

        if (complete)
        {
            flags |= TickFlags.ViewComplete;
        }

        var records = SortAndCount(scratch);
        if (timing)
        {
            var now = Stopwatch.GetTimestamp();
            counters.SortTicks += now - mark;
            mark = now;
        }

        // Events since the session's last frame (09 § 11): the log's, and a loss count for the ticks it no longer holds.
        var events = Events;
        var eventCount = 0;
        var eventBytes = 0;
        var eventsLost = 0L;
        if (events != null)
        {
            // The session's realm's filings only (SUB-28): a geometric route is filed in its point's realm, by that realm's cells.
            var geometry = new SessionEventGeometry(push, session, _pushWorld[index], Engine?.RealmTable);
            events.Collect(scratch.EventPicks, state.EventsCursor, (uint)_tick, _sessions.ControlledOf(session), session, ref geometry, out eventCount,
                out eventBytes, out eventsLost);

            // Reliable events first (14 § 7): up to half a frame but at least one, the rest carried to the next frames — never shed.
            events.CollectReliable(scratch.EventPicks, state, (uint)_tick, _sessions.ControlledOf(session), session, ref geometry, limit / 2,
                out var reliable, out var reliableBytes, out var lagging);
            CloseIfUnreliable(session, lagging);

            // Events take at most half a frame: past it the best-effort ones are counted, not sent, so a burst cannot make every frame oversize and starve
            // the session.
            if (eventBytes + reliableBytes > limit / 2)
            {
                events.ShedTo(scratch.EventPicks, (limit / 2) - reliableBytes, ref eventCount, ref eventBytes, ref eventsLost);
            }

            eventCount += reliable;
            eventBytes += reliableBytes;
        }

        // The aggregate tier (09 § 8): on the session's aggregate tick — at most its rate, staggered by slot — the tiles of its region that changed since its
        // last AGG, and the tiles its region newly covers; every non-empty tile, with RESET, on the first or after a reset. An AGG past its share of the
        // frame sends a prefix and owes the rest (#1738): while rows are owed, every frame carries the next of them with their current counts and nothing
        // new is selected — the AGG they belong to was committed with its first rows, its tick the base of the next, its anchor and region what the next
        // measures "newly covers" against, so a tile that changes or enters during the carry goes with the next AGG.
        var (aggGrid, aggPeriod, aggRadius) = Profiles.AggregateOf(_pushProfiles[index]);
        var aggDue = false;
        var aggCarry = false;
        var aggReset = false;
        var aggAnchor = default(Vector3D);
        var aggIdle = false;
        var aggFingerprint = 0UL;
        AggregateCounts aggCounts = null;
        ReadOnlySpan<int> aggRowsOf = default;
        ReadOnlySpan<uint> aggTiles = default;
        if (aggGrid >= 0 && (uint)session.Slot < (uint)_aggLastTick.Length)
        {
            var slot = session.Slot;
            aggCounts = push.Aggregates[aggGrid];
            var sent = _aggGeneration[slot] == session.Generation && _aggGrid[slot] == aggCounts;
            // A RESET supersedes what is owed — a slot reused, a grid changed, the view reset — so owing needs no guard of its own.
            var owing = _aggOwedStart[slot] < _aggOwedEnd[slot];
            aggReset = !sent || reset;
            aggDue = aggReset || (!owing && ((_tick + slot) % aggPeriod) == 0);
            if (aggDue)
            {
                aggAnchor = aggRadius > 0 ? push.PendingAnchorOf(session) : default;
                var last = sent ? _aggLastTick[slot] : 0u;
                aggFingerprint = _pushRegion[index] ? push.RegionAggregateFingerprint(session) : 0UL;

                // Nothing changed since the last AGG and it was measured from the same coverage — the same anchor, or a ClientRegion's same hull and near
                // window — so no row can be selected and none need be looked at (#1760). Only a fresh AGG: never instead of a RESET, and a carry never gets here.
                aggIdle = !aggReset && aggCounts.MaxStamp <= last
                          && (_pushRegion[index]
                              ? aggFingerprint != 0 && aggFingerprint == _aggFingerprint[slot]
                              : aggRadius <= 0 || aggAnchor.Equals(_aggAnchor[slot]));
                var rows = 0;
                if (!aggIdle)
                {
                    rows = _pushRegion[index]
                        ? SelectRegionAggregateRows(push, session, aggCounts, scratch, aggReset, last)
                        : SelectAggregateRows(aggCounts, scratch, aggReset, last, aggRadius, aggAnchor, _aggAnchor[slot]);
                    counters.AggregateRowsScanned += aggCounts.Rows;
                }

                aggRowsOf = new ReadOnlySpan<int>(scratch.AggRows, 0, rows);
                aggTiles = new ReadOnlySpan<uint>(scratch.AggTiles, 0, rows);
            }
            else if (owing)
            {
                aggCarry = true;
                var start = _aggOwedStart[slot];
                var count = _aggOwedEnd[slot] - start;
                aggRowsOf = new ReadOnlySpan<int>(_aggOwedRows[slot], start, count);
                aggTiles = new ReadOnlySpan<uint>(_aggOwedTiles[slot], start, count);
            }
        }

        var aggWrite = (aggDue && (aggRowsOf.Length > 0 || aggReset)) || aggCarry;
        var stats = Stats;
        var emitStats = stats != null && stats.IsEmissionTick && (send.Caps & Capabilities.Stats) != 0;
        var newlyComplete = complete && !state.ViewComplete;

        // DEBUG (09 § 15), for a session granted the cap — which admission grants only under AllowDebug: the grid with its first frame and every RESET, its
        // push geometry whenever it changed. The geometry is the pending one, what the session holds once this frame is published.
        var debugGrid = false;
        var debugGeometry = 0;
        var debugHash = 0UL;
        if ((send.Caps & Capabilities.Debug) != 0 && (uint)session.Slot < (uint)_debugGeneration.Length)
        {
            var profile = _pushProfiles[index];
            var shape = _pushRegion[index] ? PushShape.Region : _pushWorld[index] ? PushShape.World : PushShape.Sphere;
            debugGeometry = push.WriteDebugGeometry(session, shape, Profiles.SlackOf(profile), Profiles.NearOf(profile).Budget, complete,
                scratch.DebugGeometry);
            var hash = CanonicalHashBuilder.Create();
            hash.AddBytes(scratch.DebugGeometry.AsSpan(0, debugGeometry));
            debugHash = hash.Value;
            debugGrid = reset || _debugGeneration[session.Slot] != session.Generation;
            if (!debugGrid && debugHash == _debugHash[session.Slot])
            {
                debugGeometry = 0;
            }
        }

        var debugWrite = debugGrid || debugGeometry > 0;

        // SELF and ACKS (11 § 2): the controlled entity's owner groups changed since the last published frame, lastSeq, and the rejections since then.
        // The first-frame RESET (below) decided before SELF, which sends every owner group on a RESET.
        var first = !reset && Realm != null && state.PendingRealm != state.CommittedRealm;
        PrepareSelf(session, state, reset || first, scratch, ref follow, out var self);

        // SOURCES (#1764), before the answers, which read the cursors a withheld completion moves: the gather's records, then the answers, metered exactly
        // in what the events and the other blocks leave of the frame's other half — at most a quarter of the frame, at least one completion and one
        // answer. A completion past it waits, its key held whole; an answer past it stays owed, in order.
        var othersNoSources = OtherBlocksBound(scratch, emitStats, eventCount, eventBytes, 0, debugWrite, debugGeometry, in self) - SourcesBound(scratch);
        var sourcesShare = Math.Min(limit - (limit / 2) - EntitiesEncoder.MaxHeaderBytes - 16 - othersNoSources, limit / 4);
        var answerRoom = _options.FrameBudgetOffForTest ? int.MaxValue : MeterSources(push, session, scratch, sourcesShare);

        // The fit (15 § 4.4): the entity records take what every other block's bound leaves of the frame, and what does not fit is owed to the next
        // frames. Before the answers; their bytes are reserved from the answers that can be due, as far as the SOURCES share allows.
        // The AGG takes its share first (#1738), metered exactly: what the events and the other blocks leave of the frame's other half, at most a quarter
        // of the frame, at least a row — never the entities' half (P7) — and, once the fit is done, the room the entities left.
        var answerBytes = Requests?.DueAnswerBytes(session, push, _sessions.ProfileName(session), answerRoom) ?? 0;
        var othersNoAgg = EntitiesEncoder.MaxHeaderBytes + OtherBlocksBound(scratch, emitStats, eventCount, eventBytes, 0, debugWrite, debugGeometry,
            in self) + 16 + answerBytes;
        var aggSent = aggRowsOf.Length;
        var aggBytes = 0;
        if (aggWrite && !_options.FrameBudgetOffForTest)
        {
            var share = Math.Min((limit - (limit / 2)) - othersNoAgg, limit / 4) - AggregateHeaderBound;
            aggSent = MeterAggregate(aggCounts, aggRowsOf, aggTiles, 0, share, ref aggBytes);
        }
        else if (aggWrite)
        {
            MeterAggregate(aggCounts, aggRowsOf, aggTiles, 0, int.MaxValue, ref aggBytes);
        }

        var others = othersNoAgg + (aggWrite ? AggregateHeaderBound + aggBytes : 0);
        var fit = FitEntities(state, scratch, limit - others, self.Write && !self.None ? self.NetId : NetIdAllocator.NoNetId, reset,
            (int)Math.Min(int.MaxValue, 4L * FillBudgetOf(_pushProfiles[index])), out var owedLost, out var metered);
        if (fit == FitOutcome.Overflow || owedLost)
        {
            // More owed than the cap, or an owed entity found nowhere: a RESET is the repair. Nothing of this frame is committed (SUB-03).
            Interlocked.Increment(ref owedLost ? ref _owedLosts : ref _owedOverflows);
            state.PendingReset = true;
            send.AbandonFrame(sequence, _skipsCount);
            ReturnIfValid(recycled);
            NoteSkip(session, state, FrameSkipCause.OwedReset);
            push.NoteNotPublished(session);
            return;
        }

        // No completion while an enter is owed (15 § 4.6): a GROUP_COMPLETE, VIEW_COMPLETE or SOURCE_APPLIED says every member is in the store.
        var owesEnter = fit == FitOutcome.Fitted && OwesEnter(scratch);
        if (fit == FitOutcome.Fitted)
        {
            records = CountRecords(scratch);
            if (owesEnter)
            {
                push.WithholdCompletions(session, scratch.GroupRecords);
                complete = false;
                newlyComplete = false;
                flags &= ~TickFlags.ViewComplete;
            }
        }

        // The SubscribeRequest answers due in this frame (14 § 4), after the gather's own records: an APPLIED follows the GROUP_COMPLETE it reports.
        Requests?.Emit(session, push, scratch, _sessions.ProfileName(session), holdCompletions: owesEnter, maxBytes: answerRoom);
        var groupRecords = scratch.GroupRecords.Count;

        // An AGG cut short of its rows takes the room the fit left (#1738): a quiet frame carries more than the share.
        if (aggSent < aggRowsOf.Length)
        {
            // Metered once: EntityBound below reads it back.
            metered = metered >= 0 ? metered : MeteredBytes(scratch);
            var entityBytes = metered;
            var room = limit - EntitiesEncoder.MaxHeaderBytes - entityBytes - 16
                       - OtherBlocksBound(scratch, emitStats, eventCount, eventBytes, AggregateHeaderBound + aggBytes, debugWrite, debugGeometry, in self);
            if (room > 0)
            {
                aggSent = MeterAggregate(aggCounts, aggRowsOf, aggTiles, aggSent, aggBytes + room, ref aggBytes);
            }
        }

        // A period change is owed even with nothing else to say (D4): the idle abandon yields, and the frame goes out header-only, TICK(N, PERIOD). Never a
        // session's first frame: that waits for something to say, and carries the period then.
        var period = PeriodOwedBy(state, ref send);
        var periodOwed = PeriodAloneMakesAFrame(state, period);
        if (records == 0 && groupRecords == 0 && eventCount == 0 && !aggWrite && !reset && !emitStats && !newlyComplete && !debugWrite && !self.Write
            && self.Acks == 0 && !periodOwed)
        {
            // Nothing to say. The anchor may still have moved and a cell with nothing in it may have been delivered; neither changes what the client holds,
            // so the pending state is committed even though no frame is.
            send.AbandonIdleFrame(sequence);
            ReturnIfValid(recycled);
            NoteSkip(session, state, FrameSkipCause.None, counted: false);
            push.Commit(session);
            if (fit == FitOutcome.Fitted)
            {
                CommitOwed(state, scratch);
                counters.OwedLargest = Math.Max(counters.OwedLargest, state.OwedCount);
                if (push.Shadow)
                {
                    push.ShadowOwe(session, state.Owed, state.OwedCount);
                }
            }

            state.EventsCursor = (uint)_tick;
            events?.CommitReliable(state, scratch.EventPicks);
            CommitSelf(session, state, in self, _pushProfiles[index], ref counters);
            if (aggDue)
            {
                // An empty AGG, which owes nothing.
                CommitAggregate(session, aggAnchor, _pushRegion[index] && !aggIdle ? scratch : null, aggCounts, aggFingerprint);
                CommitAggregateOwed(session.Slot, default, default, 0, ref counters);
            }

            published = 0;
            return;
        }

        // A session's first published frame is a RESET carrying its REALM (typhon.3), and only once it has something to say: a frame for the REALM alone
        // would be one more frame whose presence depends on when the session connected. Nothing was published before it, so the store it clears is empty
        // and nothing gathered above assumed otherwise — it is not a view reset, and is not counted as one.
        if (first)
        {
            reset = true;
            flags |= TickFlags.Reset;
        }

        var bound = EntityBound(scratch, limit, metered) + OtherBlocksBound(scratch, emitStats, eventCount, eventBytes,
            aggWrite ? AggregateHeaderBound + aggBytes : 0, debugWrite, debugGeometry, in self);
        var buffer = scratch.Bytes(bound);
        var writer = new WireWriter(buffer);
        period = PeriodOnReset(state, ref send, reset, period);
        EntitiesEncoder.WriteHeader(ref writer, (uint)_tick, flags | _tickFlags, Realm != null, state.PendingFrame, period);
        for (var a = 0; a < _plans.Length; a++)
        {
            if (scratch.Count(a, FrameListKind.Enter) == 0 && scratch.Count(a, FrameListKind.Segment) == 0 && scratch.Count(a, FrameListKind.State) == 0
                && scratch.Count(a, FrameListKind.Leave) == 0)
            {
                continue;
            }

            EntitiesEncoder.WriteEntities(ref writer, _encodePlans[a], scratch.List(a, FrameListKind.Enter), scratch.List(a, FrameListKind.Segment),
                scratch.List(a, FrameListKind.State), scratch.List(a, FrameListKind.Leave));
            if (_options.CheckFrameMeterForTest)
            {
                CheckMeter(scratch, a);
            }
        }

        // SOURCES (14 § 3.5): applied after ENTITIES, so a GROUP_COMPLETE lands once the enters it completes are in the store.
        WriteSources(ref writer, scratch);

        WriteSelf(ref writer, in self, scratch);
        if (eventCount > 0)
        {
            events.Write(ref writer, scratch.EventPicks, eventCount, eventsLost);
        }

        if (aggWrite)
        {
            WriteAggregate(ref writer, aggCounts, aggRowsOf[..aggSent], aggTiles[..aggSent], aggReset);
        }

        if (emitStats)
        {
            stats.WriteBlock(ref writer, session, state, _tick);
        }

        if (debugWrite)
        {
            WriteDebug(ref writer, push, debugGrid, scratch.DebugGeometry.AsSpan(0, debugGeometry));
        }

        var length = writer.Position;
        if (timing)
        {
            var now = Stopwatch.GetTimestamp();
            counters.EncodeTicks += now - mark;
            mark = now;
        }

        if (length > limit)
        {
            counters.OversizeSkips++;
            send.AbandonFrame(sequence, _skipsCount);
            ReturnIfValid(recycled);
            NoteSkip(session, state, FrameSkipCause.Oversize);
            push.NoteNotPublished(session);
            return;
        }

        var block = recycled;
        if (!Pool.TryRentOrKeep(length, ref block, out var previous) && !RentAfterRefusal(ref send, sequence, length, ref block, out previous))
        {
            ReturnIfValid(block);
            send.AbandonFrame(sequence, _skipsCount);
            NoteSkip(session, state, FrameSkipCause.PoolRefused);
            push.NoteNotPublished(session);
            return;
        }

        ReturnIfValid(previous);
        buffer[..length].CopyTo(new Span<byte>(block.Bytes, block.Capacity));
        PublishRealmView(session, state, reset);
        send.PublishFrame(sequence, block, length, _tick);
        NotePeriodPublished(state, ref send, period);
        published = length;
        if (eventCount > 0)
        {
            events.NoteDelivered(eventCount, eventsLost);
        }

        // COMMIT — the anchor and the delivered cells move with the frame that describes them, and so do the owner state and the acknowledgements.
        push.Commit(session);
        if (fit == FitOutcome.Fitted)
        {
            CommitOwed(state, scratch);
            counters.OwedLargest = Math.Max(counters.OwedLargest, state.OwedCount);
        }
        else if (reset)
        {
            ClearOwed(state);
        }

        Requests?.Retire(session, scratch.Answered);
        state.EventsCursor = (uint)_tick;
        events?.CommitReliable(state, scratch.EventPicks);
        CommitSelf(session, state, in self, _pushProfiles[index], ref counters);
        if (aggDue)
        {
            // The AGG is committed with its first rows; the rest are owed (#1738).
            CommitAggregate(session, aggAnchor, _pushRegion[index] && !aggIdle ? scratch : null, aggCounts, aggFingerprint);
            CommitAggregateOwed(session.Slot, aggRowsOf, aggTiles, aggSent, ref counters);
        }
        else if (aggCarry)
        {
            // A carry moves along the owed rows alone: the AGG they belong to keeps its tick, anchor and region.
            var slot = session.Slot;
            _aggOwedStart[slot] += aggSent;
            if (_aggOwedStart[slot] >= _aggOwedEnd[slot])
            {
                _aggOwedStart[slot] = 0;
                _aggOwedEnd[slot] = 0;
            }
            else
            {
                counters.AggregatesCarried++;
            }
        }

        if (push.Shadow)
        {
            push.ShadowApply(session, scratch, _plans.Length, reset);
            push.ShadowOwe(session, state.Owed, state.OwedCount);
        }
        if (newlyComplete)
        {
            state.ViewComplete = true;
        }
        else if (!complete)
        {
            state.ViewComplete = false;
        }

        if (timing)
        {
            counters.PublishTicks += Stopwatch.GetTimestamp() - mark;
        }

        if (emitStats)
        {
            StatsEncoder.NoteBlockPublished(state, _tick);
        }

        if (debugWrite)
        {
            _debugGeneration[session.Slot] = session.Generation;
            if (debugGeometry > 0)
            {
                _debugHash[session.Slot] = debugHash;
            }
        }

        state.BytesPublished += length;
        state.PendingReset = false;
        if (reset)
        {
            CommitRealm(state);
        }

        state.FramesProduced++;
        state.FramesSinceDegrade++;
        NoteProduced(session, state, sequence, length, reset);
        scratch.AddReady(session);

        counters.FramesProduced++;
        counters.BytesEncoded += length;
        counters.RecordsEncoded += records;
        for (var a = 0; a < _plans.Length; a++)
        {
            counters.EntersEmitted += scratch.Count(a, FrameListKind.Enter);
            counters.LeavesEmitted += scratch.Count(a, FrameListKind.Leave);
        }
    }

    /// <summary>Writes a <c>DEBUG</c> block (03 § 3, 09 § 15): the <c>GRID</c> sub-block when asked, then the <c>PUSH_GEOMETRY</c> payload when there is one.</summary>
    private static void WriteDebug(ref WireWriter w, PushReplication push, bool grid, ReadOnlySpan<byte> geometry)
    {
        var mark = TickWriter.BeginBlock(ref w, BlockTypes.Debug);
        if (grid)
        {
            Span<byte> payload = stackalloc byte[DebugGrid.MaxBytes];
            var g = new WireWriter(payload);
            push.DebugGrid.Write(ref g);
            w.WriteU8(DebugSubTypes.Grid);
            w.WriteVaru((uint)g.Position);
            w.WriteBytes(g.Written);
        }

        if (geometry.Length > 0)
        {
            w.WriteU8(DebugSubTypes.PushGeometry);
            w.WriteVaru((uint)geometry.Length);
            w.WriteBytes(geometry);
        }

        TickWriter.EndBlock(ref w, mark);
    }
}

/// <summary>A session's geometry for the events' geometric routes (09 § 11): the push step's own known-set test, committed or pending.</summary>
internal readonly ref struct SessionEventGeometry : IEventGeometry
{
    private readonly PushReplication _push;
    private readonly SessionId _session;
    private readonly RealmTable _realms;

    public SessionEventGeometry(PushReplication push, SessionId session, bool world, RealmTable realms = null)
    {
        _push = push;
        _session = session;
        _realms = realms;
        World = world;
    }

    public bool World { get; }

    public ushort Realm => _push.ServedRealm;

    public bool InRealm(ushort realm, bool subtree) => RealmTree.Reaches(_realms, _push.ServedRealm, realm, subtree);

    public void CellBox(out int minCx, out int maxCx, out int minCy, out int maxCy, out int minCz, out int maxCz) =>
        _push.SessionCellBox(_session, out minCx, out maxCx, out minCy, out maxCy, out minCz, out maxCz);

    public bool Sees(float x, float y, float z, float viewRadius) =>
        World ? _push.WorldSeesPoint(_session, x, y, z) : _push.SeesPoint(_session, x, y, z, viewRadius);

    public bool SeesTags(uint mask) => _push.SessionSees(_session, mask);

    public GroupSessionState Groups => _push.GroupsOf(_session);
}

/// <summary>No geometry: a session with no profile sees no point, so the geometric routes never match it (09 § 11).</summary>
internal readonly ref struct NoEventGeometry : IEventGeometry
{
    private readonly ushort _realm;
    private readonly RealmTable _realms;

    public NoEventGeometry(ushort realm, RealmTable realms = null)
    {
        _realm = realm;
        _realms = realms;
    }

    public NoEventGeometry() => _realm = RealmId.NoneValue;

    public bool World => false;

    public ushort Realm => _realm;

    public bool InRealm(ushort realm, bool subtree) => RealmTree.Reaches(_realms, _realm, realm, subtree);

    public void CellBox(out int minCx, out int maxCx, out int minCy, out int maxCy, out int minCz, out int maxCz)
    {
        (minCx, minCy, minCz) = (0, 0, 0);
        (maxCx, maxCy, maxCz) = (-1, -1, -1);
    }

    public bool Sees(float x, float y, float z, float viewRadius) => false;

    public bool SeesTags(uint mask) => mask == 0;

    public GroupSessionState Groups => null;
}

/// <summary>The realm parent tree, for <see cref="EventRouting.ToRealm"/> (12-realms § 3): routing only, never visibility.</summary>
internal static class RealmTree
{
    /// <summary>The deepest a parent chain is walked: a realm tree is shallow (galaxy → planet → interior).</summary>
    public const int MaxDepth = 8;

    /// <summary>Whether a session in <paramref name="session"/>'s realm hears an event addressed to <paramref name="target"/> (and its subtree).</summary>
    public static bool Reaches(RealmTable realms, ushort session, ushort target, bool subtree)
    {
        if (session == RealmId.NoneValue)
        {
            return false;
        }

        if (session == target)
        {
            return true;
        }

        if (!subtree || realms == null)
        {
            return false;
        }

        var at = session;
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            var parent = realms.TryGet(at)?.Config?.Parent ?? RealmId.None;
            if (parent.IsNone)
            {
                return false;
            }

            if (parent.Value == target)
            {
                return true;
            }

            at = parent.Value;
        }

        return false;
    }
}
