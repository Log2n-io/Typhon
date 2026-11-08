using System.Numerics;
using Mmorpg.Gates;
using Mmorpg.Netwk;
using Mmorpg.Shard.Ecs;
using Mmorpg.Motor;
using Mmorpg.Motor.Ecs;
using Typhon.Engine;
using Typhon.Schema.Definition;

namespace Mmorpg.Shard.Systems;

/// <summary>
/// Serial, first in the tick: an opened session gets a body, its profile and <c>Control</c>; a session gone for good loses its body. A resumable
/// close keeps the body standing until <c>Opened{ResumedFrom}</c> re-binds it or <c>ResumeExpired</c> retires it (SUB-12).
/// </summary>
public sealed class SessionSystem(InputQueues inputs, SeqRing seqs, SpawnPolicy spawn, MotorWorld world, TicketTable tickets, MotorParams prm,
    PositionTrace trace = null)
{
    public const string Name = "Sessions";

    // The continent's doors, for the spawn's overlap test: none open in slice 1.
    private static readonly uint[] NoDoors = [];

    // Serial system state: touched only from this system's single thread.
    // Session → its body and the login token behind it (released when the body retires, so the name can log in again).
    private readonly Dictionary<uint, (EntityId Body, string Token)> _bodies = new();

    public int Bodies => _bodies.Count;

    /// <summary>Session-event counts (diagnostics and tests). Written by this serial system only.</summary>
    public int Opened;

    public int Resumed;

    public int ClosedResumable;

    public void Execute(TickContext ctx)
    {
        // A struct store passed by constrained generic ref: no box per tick (it was boxed as IBodyStore, measured in the residual allocation).
        var bodies = new TransactionBodies(ctx.Transaction);
        Process(ctx.Subscriptions, ref bodies);
    }

    /// <summary>The lifecycle logic, over the engine's session seam and a body store, so T1 drives it with fakes (RecordingSessionRequests).</summary>
    public void Process<TBodies>(ISessionRequests subs, ref TBodies bodies)
        where TBodies : IBodyStore
    {
        foreach (ref readonly var e in subs.SessionEvents)
        {
            switch (e.Kind)
            {
                case SessionEventKind.Opened:
                    Opened += e.ResumedFrom.IsValid ? 0 : 1;
                    Resumed += e.ResumedFrom.IsValid ? 1 : 0;
                    Open(subs, ref bodies, in e);
                    break;
                case SessionEventKind.Closed when e.Resumable:
                    ClosedResumable++;
                    break;
                case SessionEventKind.Closed when !e.Resumable:
                case SessionEventKind.ResumeExpired:
                    Retire(ref bodies, e.Session);
                    break;
            }
        }
    }

    private void Open<TBodies>(ISessionRequests subs, ref TBodies bodies, in SessionEvent e)
        where TBodies : IBodyStore
    {
        var isBot = e.SessionKind == SessionKinds.Bot;
        var slot = Slot(e.Session);
        inputs.Reset(slot);
        seqs.Reset(slot);

        if (e.ResumedFrom.IsValid && _bodies.Remove(e.ResumedFrom.Value, out var resumed))
        {
            _bodies[e.Session.Value] = resumed;
            if (trace != null && trace.IsTraced(e.ResumedFrom.Value, out var traced))
            {
                trace.Unbind(e.ResumedFrom.Value);
                trace.Bind(e.Session.Value, traced);
            }

            bodies.Rebind(resumed.Body, e.Session.Value);
            subs.Session(e.Session).Profile(isBot ? Profiles.Bot : Profiles.Player).Control(resumed.Body);
            return;
        }

        var ticket = e.AppData is Ticket t ? t : default;

        // Spawned standing on the terrain (Ground, exact f32 terrain height) at a spot MOTOR reports free of solids: a body placed inside a building
        // stays wedged for ever (MOTOR deliberately has no free-space search; mmo-motor 2026-11-08). A fresh remote then sends no y, and its client gets
        // this exact pose in SELF. No step runs before the first input (rule 5).
        var (x, z, ground) = spawn.FindClear(slot, (cx, cz) =>
        {
            if (!world.GroundAt(cx, cz, out var gy, out _, out _, out _))
            {
                return (false, 0f);
            }

            var y = (float)gy;
            return (MotorQuery.Overlap(world, in prm, cx, y, cz, NoDoors) == 0, y);
        });
        var mover = new Mover { X = x, Y = ground, Z = z, Fz = -1, Mode = (byte)MoveMode.Ground };
        var look = new PlayerLook
        {
            Kind = (byte)(isBot ? 1 : 0),
            AppearanceSeed = (uint)(ticket.Name?.GetHashCode() ?? 0),
            Name = ticket.Name ?? "?",
        };

        var id = bodies.Spawn(in mover, in look, e.Session.Value);
        _bodies[e.Session.Value] = (id, ticket.Token);
        trace?.Bind(e.Session.Value, ticket.Name);
        subs.Session(e.Session).Profile(isBot ? Profiles.Bot : Profiles.Player).Control(id);
    }

    /// <remarks>
    /// Never resets the session's input slot: after a resumable close the engine may already have recycled that slot for another session by the time
    /// <c>ResumeExpired</c> arrives, and <see cref="Open"/> resets a slot before any body uses it anyway.
    /// </remarks>
    private void Retire<TBodies>(ref TBodies bodies, SessionId session)
        where TBodies : IBodyStore
    {
        trace?.Unbind(session.Value);
        if (_bodies.Remove(session.Value, out var held))
        {
            bodies.Destroy(held.Body);
            if (held.Token != null)
            {
                tickets.Release(held.Token);
            }
        }
    }

    internal static int Slot(SessionId session) => (int)(session.Value & 0xFFFF);
}

/// <summary>Where player bodies live: the tick's transaction in the shard, a fake in T1.</summary>
public interface IBodyStore
{
    EntityId Spawn(in Mover mover, in PlayerLook look, uint session);

    void Rebind(EntityId body, uint session);

    void Destroy(EntityId body);
}

/// <summary>The shard's <see cref="IBodyStore"/>: the tick's transaction.</summary>
public readonly struct TransactionBodies(Transaction tx) : IBodyStore
{
    public EntityId Spawn(in Mover mover, in PlayerLook look, uint session) => tx.Spawn<Player>(
        Player.Placement.Set(new PlayerPlacement { Bounds = PlayerPlacement.BoxAt(mover.X, mover.Y, mover.Z), OnGround = 1, Yaw = 0 }),
        Player.Move.Set(in mover),
        Player.Input.Set(default(InputStats)),
        Player.Look.Set(in look),
        Player.Session.Set(new PlayerSession { Session = session }));

    public void Rebind(EntityId body, uint session)
    {
        if (tx.TryOpenMut(body, out var e))
        {
            e.Set(Player.Session, new PlayerSession { Session = session });
        }
    }

    public void Destroy(EntityId body) => tx.Destroy(body);
}

/// <summary>Where a new body appears. Slice 1: a ring around the town spawn, spread by session slot so bodies never overlap.</summary>
public sealed class SpawnPolicy(float centerX, float centerZ, float radiusM)
{
    /// <summary>Candidates tried per spawn before giving up on a clear spot.</summary>
    public const int MaxAttempts = 64;

    /// <summary>
    /// The slot's spiral position if <paramref name="probe"/> says it is clear, else the next candidates (deterministic: the slot's position shifted by
    /// a prime stride along the same spiral). After <see cref="MaxAttempts"/> it returns the slot's own position and counts a failure.
    /// </summary>
    public (float X, float Z, float Y) FindClear(int slot, Func<float, float, (bool Clear, float Y)> probe)
    {
        for (var a = 0; a < MaxAttempts; a++)
        {
            var (x, z) = PositionFor(slot + (a * 4099));
            var (clear, y) = probe(x, z);
            if (clear)
            {
                return (x, z, y);
            }
        }

        Interlocked.Increment(ref _failures);
        var (fx, fz) = PositionFor(slot);
        return (fx, fz, probe(fx, fz).Y);
    }

    /// <summary>Spawns that found no clear spot in <see cref="MaxAttempts"/> tries (should stay 0; a non-zero count means the disc is too built-up).</summary>
    public long Failures => Interlocked.Read(ref _failures);

    private long _failures;

    public (float X, float Z) PositionFor(int slot)
    {
        // Golden-angle spiral: deterministic, evenly spread, no RNG.
        var r = radiusM * MathF.Sqrt((slot % 4096) / 4096f);
        var a = slot * 2.39996323f;
        return (centerX + (r * MathF.Cos(a)), centerZ + (r * MathF.Sin(a)));
    }
}

/// <summary>Profile names declared in <see cref="ShardHost"/>.</summary>
public static class Profiles
{
    public const string Player = "player";
    public const string Bot = "bot";
}

/// <summary>
/// Parallel over players: this tick's <see cref="MoveCmd"/>s into the session's queue, the consume rule, one <see cref="IMover"/> step per consumed
/// input through MOTOR's step, then the components, the spatial index and the push (SHARD README §3.2). The queue rule and the step are MOTOR's
/// (Mmorpg.Motor.Ecs); this system composes them with session slots, the spatial write and replication.
/// </summary>
public sealed class MoveSystem(InputQueues inputs, SeqRing seqs, MotorStep step, Func<ViewBase> players, int maxSessions, MotorParams prm, bool checkOverlap,
    PositionTrace trace = null)
    : QuerySystem
{
    public const string SystemName = "Move";

    // The continent's open doors: none in slice 1 (empty = every door closed). Per realm once realms exist.
    private readonly uint[] _doorsOpen = [];

    protected override void Configure(SystemBuilder b) => b
        .Name(SystemName)
        .After(SessionSystem.Name)
        .Parallel()
        .Reads<PlayerSession>()
        .Writes<PlayerPlacement>()
        .Writes<Mover>()
        .Writes<InputStats>()
        .Writes<PlayerLook>()
        .Input(players);

    protected override void Execute(TickContext ctx)
    {
        var subs = ctx.Subscriptions;
        var all = subs.Commands<MoveCmd>();
        long bodies = 0, offTerrain = 0, airborne = 0, swimming = 0, hitWall = 0, steep = 0, wading = 0, turns = 0, under = 0, inside = 0, wedged = 0, overlapping = 0, worstMicro = 0, dropped = 0;

        using var clusters = ctx.ClusterIds != null
            ? ctx.Accessor.GetClusterEnumerator<Player>(ctx.ClusterIds, ctx.StartClusterIndex, ctx.EndClusterIndex)
            : ctx.Accessor.GetClusterEnumerator<Player>(ctx.StartClusterIndex, ctx.EndClusterIndex);

        foreach (var cluster in clusters)
        {
            var bits = cluster.OccupancyBits;
            if (bits == 0)
            {
                continue;
            }

            var sessions = cluster.GetReadOnlySpan(Player.Session);
            var movers = cluster.GetSpan(Player.Move);
            var stats = cluster.GetSpan(Player.Input);
            var looks = cluster.GetSpan(Player.Look);
            var places = cluster.GetReadOnlySpan(Player.Placement);

            while (bits != 0)
            {
                var idx = BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;

                var session = SessionId.FromValue(sessions[idx].Session);
                var slot = SessionSystem.Slot(session);
                ref var st = ref stats[idx];
                foreach (ref readonly var c in all.ForSession(session))
                {
                    if (inputs.Push(slot, c.Value))
                    {
                        st.Dropped++;
                        dropped++;
                    }

                    seqs.Push(slot, c.Seq);
                }

                ref var m = ref movers[idx];
                var steps = inputs.StepsThisTick(slot);
                for (var i = 0; i < steps; i++)
                {
                    var input = inputs.Pop(slot, out var repeated);
                    seqs.Consumed(slot, repeated);
                    if (repeated)
                    {
                        st.Repeats++;
                    }

                    var r = step.Step(ref m, in input, _doorsOpen);

                    // Velocity-change attribution (network report): onsets of the MOTOR cases that bend horizontal motion, and facing changes.
                    // AC3, per step: feet more than 1 mm under the terrain (where there is terrain), or MOTOR had to push the body out of a solid.
                    if (step.World.GroundAt(m.X, m.Z, out var tgy, out _, out _, out _) && m.Y < tgy - 0.001)
                    {
                        under++;
                    }

                    inside += (r.Flags & StepFlags.Depenetrated) != 0 ? 1 : 0;

                    // AC3 exact (soak only, --ac3): MOTOR's overlap ≤ 1 mm after every step (float32 rounding); Wedged steps revert, counted apart.
                    if (checkOverlap)
                    {
                        if ((r.Flags & StepFlags.Wedged) != 0)
                        {
                            wedged++;
                        }
                        else
                        {
                            var depth = MotorQuery.Overlap(step.World, in prm, m.X, m.Y, m.Z, _doorsOpen);
                            overlapping += depth > 0.001 ? 1 : 0;
                            worstMicro = Math.Max(worstMicro, (long)(depth * 1e6));
                        }
                    }

                    var on = r.Flags & ~_prevFlags[slot];
                    hitWall += (on & StepFlags.HitWall) != 0 ? 1 : 0;
                    steep += (on & StepFlags.SteepSlide) != 0 ? 1 : 0;
                    wading += ((r.Flags ^ _prevFlags[slot]) & StepFlags.Wading) != 0 ? 1 : 0;
                    turns += input.Fx != _prevFx[slot] || input.Fz != _prevFz[slot] ? 1 : 0;
                    _prevFlags[slot] = r.Flags;
                    _prevFx[slot] = input.Fx;
                    _prevFz[slot] = input.Fz;
                }

                st.QueueDepth = inputs.Depth(slot);
                st.AckSeq = seqs.Stepped(slot);
                looks[idx].Mode = m.Mode;
                looks[idx].Mounted = (byte)(((MoverFlags)m.Flags & MoverFlags.Mounted) != 0 ? 1 : 0);

                var place = places[idx];
                place.Bounds = PlayerPlacement.BoxAt(m.X, m.Y, m.Z);
                // Ground clamp (#1616): on the terrain itself the segments omit y; anywhere else (air, water, colliders, the only multi-level cases)
                // they carry it.
                var grounded = (MoveMode)m.Mode == MoveMode.Ground;
                var onTerrain = grounded && OnTerrain(step.World, in m);
                place.OnGround = onTerrain ? (byte)1 : (byte)0;
                if (steps > 0)
                {
                    // Stepped bodies only: one not yet started (rule 5) holds its spawn pose and is not a mover.
                    if (grounded && !onTerrain)
                    {
                        offTerrain++;
                    }
                    else if ((MoveMode)m.Mode == MoveMode.Swim)
                    {
                        swimming++;
                    }
                    else if (!grounded)
                    {
                        airborne++;
                    }

                    bodies++;
                }

                // Server-only presentation angle (not twinned, D4): ψ with f = (−sin ψ, −cos ψ).
                place.Yaw = Facing.YawOf(m.Fx, m.Fz);
                cluster.WriteSpatial(Player.Placement, idx, in place);
                if (trace != null && trace.IsTraced(sessions[idx].Session, out var tracedName))
                {
                    trace.Record(ctx.TickNumber, tracedName, in m, place.OnGround);
                }

                subs.Replicate(in cluster, idx);
            }
        }

        Interlocked.Add(ref BodySteps, bodies);
        Interlocked.Add(ref OffTerrainSteps, offTerrain);
        Interlocked.Add(ref AirborneSteps, airborne);
        Interlocked.Add(ref SwimmingSteps, swimming);
        Interlocked.Add(ref HitWallOnsets, hitWall);
        Interlocked.Add(ref SteepOnsets, steep);
        Interlocked.Add(ref WadingChanges, wading);
        Interlocked.Add(ref FacingChanges, turns);
        Interlocked.Add(ref UnderTerrainSteps, under);
        Interlocked.Add(ref DepenetratedSteps, inside);
        Interlocked.Add(ref WedgedSteps, wedged);
        Interlocked.Add(ref DroppedInputs, dropped);
        Interlocked.Add(ref OverlapSteps, overlapping);
        long seen;
        while ((seen = Interlocked.Read(ref WorstOverlapMicrometres)) < worstMicro
               && Interlocked.CompareExchange(ref WorstOverlapMicrometres, worstMicro, seen) != seen)
        {
        }
    }

    /// <summary>Cumulative per-body tick counts, for the network report: how often y must be sent (off terrain = on a collider, or airborne).</summary>
    public long BodySteps;

    public long OffTerrainSteps;

    public long AirborneSteps;

    public long SwimmingSteps;

    public long HitWallOnsets;

    public long SteepOnsets;

    public long WadingChanges;

    public long FacingChanges;

    /// <summary>AC3: steps ending with the feet more than 1 mm under the terrain. Must stay 0.</summary>
    public long UnderTerrainSteps;

    /// <summary>AC3 proxy: steps where MOTOR depenetrated the body out of a solid (it was inside at a step boundary).</summary>
    public long DepenetratedSteps;

    /// <summary>AC3 exact (with --ac3): steps ending more than 1 mm inside a blocking solid (MotorQuery.Overlap). Must stay 0.</summary>
    public long OverlapSteps;

    /// <summary>Steps MOTOR flagged Wedged (move reverted); excluded from the overlap check, as in MOTOR's own soak.</summary>
    public long WedgedSteps;

    /// <summary>Inputs dropped at the queue cap (rule 4): a client sending faster than the tick. Owner corrections follow; should stay ~0.</summary>
    public long DroppedInputs;

    /// <summary>Deepest overlap seen, micrometres.</summary>
    public long WorstOverlapMicrometres;

    // Per session slot, touched only by the worker that owns the entity (like InputQueues).
    private readonly StepFlags[] _prevFlags = new StepFlags[maxSessions];
    private readonly float[] _prevFx = new float[maxSessions];
    private readonly float[] _prevFz = new float[maxSessions];

    /// <summary>The body stands on the terrain surface, not on a collider: within 1 cm of the terrain height under its centre.</summary>
    public static bool OnTerrain(MotorWorld world, in Mover m) =>
        world.GroundAt(m.X, m.Z, out var gy, out _, out _, out _) && Math.Abs(gy - m.Y) <= 0.01;
}
