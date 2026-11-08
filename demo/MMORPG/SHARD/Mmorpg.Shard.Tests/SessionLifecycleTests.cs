using Mmorpg.Gates;
using Mmorpg.Motor;
using Mmorpg.Motor.Ecs;
using Mmorpg.Motor.Sources;
using Mmorpg.Netwk;
using Mmorpg.Shard.Ecs;
using Mmorpg.Shard.Systems;
using NUnit.Framework;
using Typhon.Engine;

namespace Mmorpg.Shard.Tests;

/// <summary>
/// T1: the session lifecycle (spawn + Control, resumable hold, rebind on resume incl. the #1622 takeover order, retire + name release) on the engine's
/// session seam (RecordingSessionRequests) and a fake body store. No engine, no network.
/// </summary>
public class SessionLifecycleTests
{
    private static readonly MotorWorld World = TerraSource.LoadFixture(
        Path.Combine(TestContext.CurrentContext.TestDirectory, "../../../../../MOTOR/golden/fixtures/synthetic"));

    private RecordingSessionRequests _subs;
    private FakeBodies _bodies;
    private TicketTable _tickets;
    private InputQueues _inputs;
    private SessionSystem _system;

    [SetUp]
    public void SetUp()
    {
        _subs = new RecordingSessionRequests();
        _bodies = new FakeBodies();
        _tickets = new TicketTable();
        _inputs = new InputQueues(64);
        _system = new SessionSystem(_inputs, new SeqRing(64), new SpawnPolicy(-200, 0, 4), World, _tickets, MotorParams.Default);
    }

    private static SessionId S(ushort slot, ushort gen = 1) => new(slot, gen);

    private Ticket Login(string name, bool bot = false)
    {
        _tickets.TryIssue(name, bot, out var t);
        return t;
    }

    private void Tick(params SessionEvent[] events)
    {
        foreach (var e in events)
        {
            _subs.Raise(in e);
        }

        _system.Process(_subs, ref _bodies);
        _subs.NextTick();
    }

    [Test]
    public void Opened_SpawnsGroundedOnTheTerrain_AndControlsIt()
    {
        var t = Login("Aria");
        Tick(SessionEvent.Create(SessionEventKind.Opened, S(1), t, sessionKind: SessionKinds.Player));

        Assert.That(_bodies.Live, Has.Count.EqualTo(1));
        var (id, mover, look) = _bodies.Live.Single().Value;
        Assert.That(_subs.ControlledOf(S(1)), Is.EqualTo(id));
        Assert.That(_subs.ProfileOf(S(1)), Is.EqualTo(Profiles.Player));
        Assert.That(look.Name.AsString, Is.EqualTo("Aria"));
        Assert.That((MoveMode)mover.Mode, Is.EqualTo(MoveMode.Ground));
        Assert.That(World.GroundAt(mover.X, mover.Z, out var gy, out _, out _, out _), Is.True);
        Assert.That(mover.Y, Is.EqualTo((float)gy), "standing exactly on the terrain");
    }

    [Test]
    public void BotKind_GetsTheBotProfile()
    {
        var t = Login("bot00001", bot: true);
        Tick(SessionEvent.Create(SessionEventKind.Opened, S(2), t, sessionKind: SessionKinds.Bot));
        Assert.That(_subs.ProfileOf(S(2)), Is.EqualTo(Profiles.Bot));
        Assert.That(_bodies.Live.Single().Value.Look.Kind, Is.EqualTo(1));
    }

    [Test]
    public void Closed_NotResumable_RetiresTheBody_AndFreesTheName()
    {
        var t = Login("Aria");
        Tick(SessionEvent.Create(SessionEventKind.Opened, S(1), t, sessionKind: SessionKinds.Player));
        Tick(SessionEvent.Create(SessionEventKind.Closed, S(1), resumable: false));
        Assert.That(_bodies.Live, Is.Empty);
        Assert.That(_tickets.TryIssue("Aria", false, out _), Is.EqualTo(LoginError.None));
    }

    [Test]
    public void Closed_Resumable_HoldsTheBody_ThenResumeRebindsTheSameOne()
    {
        var t = Login("Aria");
        Tick(SessionEvent.Create(SessionEventKind.Opened, S(1), t, sessionKind: SessionKinds.Player));
        var body = _bodies.Live.Single().Key;

        Tick(SessionEvent.Create(SessionEventKind.Closed, S(1), resumable: true));
        Assert.That(_bodies.Live, Has.Count.EqualTo(1), "held for the grace");
        Assert.That(_tickets.TryGet(t.Token, out _), Is.True, "name still held");

        Tick(SessionEvent.Create(SessionEventKind.Opened, S(5), t, resumedFrom: S(1), sessionKind: SessionKinds.Player));
        Assert.That(_bodies.Spawns, Is.EqualTo(1), "no second body");
        Assert.That(_subs.ControlledOf(S(5)), Is.EqualTo(body));
        Assert.That(_bodies.SessionOf[body], Is.EqualTo(S(5).Value), "rebound to the new session");
        Assert.That(_system.Resumed, Is.EqualTo(1));
    }

    [Test]
    public void Takeover_ClosedAndOpenedInOneBatch_KeepsTheBody()
    {
        // #1622: a resume HELLO while the old session is still open closes it resumable and opens the new one, in that order, in one batch.
        var t = Login("Aria");
        Tick(SessionEvent.Create(SessionEventKind.Opened, S(1), t, sessionKind: SessionKinds.Player));
        var body = _bodies.Live.Single().Key;
        Tick(
            SessionEvent.Create(SessionEventKind.Closed, S(1), resumable: true, reason: SessionCloseReason.LinkLost, closeCode: 4005),
            SessionEvent.Create(SessionEventKind.Opened, S(7), t, resumedFrom: S(1), sessionKind: SessionKinds.Player));
        Assert.That(_bodies.Live, Has.Count.EqualTo(1));
        Assert.That(_subs.ControlledOf(S(7)), Is.EqualTo(body));
    }

    [Test]
    public void ResumeExpired_RetiresAndFreesTheName_WithoutTouchingTheRecycledSlot()
    {
        var t = Login("Aria");
        Tick(SessionEvent.Create(SessionEventKind.Opened, S(3, 1), t, sessionKind: SessionKinds.Player));
        Tick(SessionEvent.Create(SessionEventKind.Closed, S(3, 1), resumable: true));

        // The engine recycles slot 3 for another player, who queues an input, before the old session's grace runs out.
        var other = Login("Bram");
        Tick(SessionEvent.Create(SessionEventKind.Opened, S(3, 2), other, sessionKind: SessionKinds.Player));
        _inputs.Push(3, new MoveCmd { Forward = 1, Fz = -1 });

        Tick(SessionEvent.Create(SessionEventKind.ResumeExpired, S(3, 1)));
        Assert.That(_bodies.Live, Has.Count.EqualTo(1), "only Bram's body remains");
        Assert.That(_tickets.TryIssue("Aria", false, out _), Is.EqualTo(LoginError.None));
        Assert.That(_inputs.Depth(3), Is.EqualTo(1), "Bram's queued input survives Aria's expiry");
    }

    [Test]
    public void IdleTick_AllocatesNothing()
    {
        // Steady state: no session events. With a struct store passed by constrained generic ref there is no box per tick (it was one, measured).
        var store = new NullBodies();
        _system.Process(_subs, ref store); // warm (JIT, first-call paths)
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            _system.Process(_subs, ref store);
        }

        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero, "0 B over 1 000 idle ticks");
    }

    private struct NullBodies : IBodyStore
    {
        public EntityId Spawn(in Mover mover, in PlayerLook look, uint session) => EntityId.Null;

        public void Rebind(EntityId body, uint session)
        {
        }

        public void Destroy(EntityId body)
        {
        }
    }

    private sealed class FakeBodies : IBodyStore
    {
        private ulong _next = 1;

        public Dictionary<EntityId, (EntityId Id, Mover Mover, PlayerLook Look)> Live { get; } = [];

        public Dictionary<EntityId, uint> SessionOf { get; } = [];

        public int Spawns { get; private set; }

        public EntityId Spawn(in Mover mover, in PlayerLook look, uint session)
        {
            var id = EntityId.FromRawValue(_next++);
            Live[id] = (id, mover, look);
            SessionOf[id] = session;
            Spawns++;
            return id;
        }

        public void Rebind(EntityId body, uint session) => SessionOf[body] = session;

        public void Destroy(EntityId body)
        {
            Live.Remove(body);
            SessionOf.Remove(body);
        }
    }
}
