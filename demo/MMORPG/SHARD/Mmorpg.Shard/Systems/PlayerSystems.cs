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
public sealed class SessionSystem(InputQueues inputs, SeqRing seqs, SpawnPolicy spawn, MotorWorld world, TicketTable tickets)
{
    public const string Name = "Sessions";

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
        var subs = ctx.Subscriptions;
        foreach (ref readonly var e in subs.SessionEvents)
        {
            switch (e.Kind)
            {
                case SessionEventKind.Opened:
                    Opened += e.ResumedFrom.IsValid ? 0 : 1;
                    Resumed += e.ResumedFrom.IsValid ? 1 : 0;
                    Open(ctx, in e);
                    break;
                case SessionEventKind.Closed when e.Resumable:
                    ClosedResumable++;
                    break;
                case SessionEventKind.Closed when !e.Resumable:
                case SessionEventKind.ResumeExpired:
                    Retire(ctx, e.Session);
                    break;
            }
        }
    }

    private void Open(TickContext ctx, in SessionEvent e)
    {
        var subs = ctx.Subscriptions;
        var isBot = e.SessionKind == SessionKinds.Bot;
        var slot = Slot(e.Session);
        inputs.Reset(slot);
        seqs.Reset(slot);

        if (e.ResumedFrom.IsValid && _bodies.Remove(e.ResumedFrom.Value, out var resumed))
        {
            var held = resumed.Body;
            _bodies[e.Session.Value] = resumed;
            if (ctx.Transaction.TryOpenMut(held, out var body))
            {
                body.Set(Player.Session, new PlayerSession { Session = e.Session.Value });
            }

            subs.Session(e.Session).Profile(isBot ? Profiles.Bot : Profiles.Player).Control(held);
            return;
        }

        var ticket = e.AppData is Ticket t ? t : default;
        var (x, z) = spawn.PositionFor(slot);

        // Spawned standing on the terrain (Ground, exact f32 terrain height): a fresh remote sends no y (it is on the terrain), and its client gets
        // this exact pose in SELF. No step runs before the first input (rule 5). A spawn over a collider is depenetrated by MOTOR's first step.
        var ground = world.GroundAt(x, z, out var gy, out _, out _, out _) ? gy : 0d;
        var mover = new Mover { X = x, Y = (float)ground, Z = z, Fz = -1, Mode = (byte)MoveMode.Ground };
        var look = new PlayerLook
        {
            Kind = (byte)(isBot ? 1 : 0),
            AppearanceSeed = (uint)(ticket.Name?.GetHashCode() ?? 0),
            Name = ticket.Name ?? "?",
        };

        var id = ctx.Transaction.Spawn<Player>(
            Player.Placement.Set(new PlayerPlacement { Bounds = PlayerPlacement.BoxAt(x, mover.Y, z), OnGround = 1, Yaw = 0 }),
            Player.Move.Set(in mover),
            Player.Input.Set(default(InputStats)),
            Player.Look.Set(in look),
            Player.Session.Set(new PlayerSession { Session = e.Session.Value }));

        _bodies[e.Session.Value] = (id, ticket.Token);
        subs.Session(e.Session).Profile(isBot ? Profiles.Bot : Profiles.Player).Control(id);
    }

    /// <remarks>
    /// Never resets the session's input slot: after a resumable close the engine may already have recycled that slot for another session by the time
    /// <c>ResumeExpired</c> arrives, and <see cref="Open"/> resets a slot before any body uses it anyway.
    /// </remarks>
    private void Retire(TickContext ctx, SessionId session)
    {
        if (_bodies.Remove(session.Value, out var held))
        {
            ctx.Transaction.Destroy(held.Body);
            if (held.Token != null)
            {
                tickets.Release(held.Token);
            }
        }
    }

    internal static int Slot(SessionId session) => (int)(session.Value & 0xFFFF);
}

/// <summary>Where a new body appears. Slice 1: a ring around the town spawn, spread by session slot so bodies never overlap.</summary>
public sealed class SpawnPolicy(float centerX, float centerZ, float radiusM)
{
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
public sealed class MoveSystem(InputQueues inputs, SeqRing seqs, MotorStep step, Func<ViewBase> players, int maxSessions) : QuerySystem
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
        long bodies = 0, offTerrain = 0, airborne = 0, swimming = 0, hitWall = 0, steep = 0, wading = 0, turns = 0;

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

    // Per session slot, touched only by the worker that owns the entity (like InputQueues).
    private readonly StepFlags[] _prevFlags = new StepFlags[maxSessions];
    private readonly float[] _prevFx = new float[maxSessions];
    private readonly float[] _prevFz = new float[maxSessions];

    /// <summary>The body stands on the terrain surface, not on a collider: within 1 cm of the terrain height under its centre.</summary>
    public static bool OnTerrain(MotorWorld world, in Mover m) =>
        world.GroundAt(m.X, m.Z, out var gy, out _, out _, out _) && Math.Abs(gy - m.Y) <= 0.01;
}
