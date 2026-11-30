using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Numerics;
using Typhon.Engine.Internals;
using Typhon.Protocol;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests.Runtime.Subscriptions;

/// <summary>
/// The subscription liveness bounds on the policy clock (#1702, design Runtime/17 § 6.3): the netId quarantine (D11), the lag bound and the reliable-ring
/// backstop — each a duration, so neither a stall's catch-up nor a fast-forwarded tick rate changes what it means.
/// </summary>
/// <remarks>
/// The harness ticks at 10 Hz (100 ms). A stall is one tick whose origin is seconds after the previous one; the catch-up after it is a run of ticks 1 ms
/// apart (<see cref="FrameHarness.TickSpacingUs"/>). Fast forward is a published wall period below the nominal one, with the ticks spaced at it.
/// </remarks>
[TestFixture]
[NonParallelizable]
unsafe class PolicyClockLivenessTests : TestBase<PolicyClockLivenessTests>
{
    private const string Profile = "god-world";
    private const int Creatures = 400;
    private const int TickRateHz = 10;

    private static void Declare(SubscriptionsRegistry subs)
    {
        ProjectionTestSchema.DeclareCreature(subs);
        subs.Profile(Profile, p => p.World().Of<ProjCreature>());
    }

    private static SubscriptionsOptions Options() => new()
    {
        MaxSessions = 4,
        StatePoolBudgetBytes = 32L * 1024 * 1024,
        FramePoolBudgetBytes = 32L * 1024 * 1024,
        ReplicationCellM = ProjectionTestSchema.ReplicationCellFor(0),
    };

    private FrameHarness Create(int creatures = Creatures, bool runtimeQuarantine = true)
    {
        var options = Options();
        var harness = FrameHarness.Create(ProjectionTestSchema.SetupEngine(ServiceProvider), Declare, TestContext.CurrentContext.Test.Name, options,
            netIdQuarantine: runtimeQuarantine ? SubscriptionsRuntime.NetIdQuarantineFor(options, TickRateHz) : 1);
        harness.RunFence = true;
        harness.DrainNetIds = true;

        using var tx = harness.Engine.CreateQuickTransaction();
        for (var i = 0; i < creatures; i++)
        {
            var bounds = At(i % 64 * 40f, i / 64 * 40f);
            tx.Spawn<ProjCreature>(ProjCreature.Bounds.Set(in bounds), ProjCreature.Ai.Set(new ProjAi { Template = (byte)i }));
        }

        tx.Commit();
        return harness;
    }

    private static ProjBounds At(float x, float y) => new() { Bounds = new AABB2F { MinX = x, MinY = y, MaxX = x, MaxY = y }, Speed = 1f };

    /// <summary>Every creature takes a step in a direction of its own, changing every tick, so every frame has something to say.</summary>
    private static void MoveEveryCreature(FrameHarness harness, long tick)
    {
        using var tx = harness.Engine.CreateQuickTransaction();
        var accessor = tx.For<ProjCreature>();
        foreach (var cluster in accessor.GetClusterEnumerator())
        {
            var occupancy = cluster.OccupancyBits;
            while (occupancy != 0)
            {
                var slot = BitOperations.TrailingZeroCount(occupancy);
                occupancy &= occupancy - 1;
                var b = cluster.GetReadOnly(ProjCreature.Bounds, slot).Bounds;
                var angle = (tick * 0.7) + (slot * 1.3);
                cluster.WriteSpatial(ProjCreature.Bounds, slot, At(b.MinX + (float)Math.Cos(angle), b.MinY + (float)Math.Sin(angle)));
            }
        }

        tx.Commit();
    }

    // ── D11: the netId quarantine ages on the policy clock ──────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// D11 (SUB-06): an identity released before a 4 s stall is not reissuable during the stall's catch-up while a session skipped since the release is still
    /// served. The skip run advances at most once per period of the policy clock, so the quarantine must age at the same rate: counted in ticks, the 1 ms
    /// catch-up ticks drained it in 31 ticks while the stalled session's run moved by one.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-06")]
    public void AnIdentityIsNotReissuedDuringACatchUpWhileASessionSkippedSinceItsReleaseIsServed()
    {
        using var harness = Create();
        var session = harness.OpenSessions(1, Profile)[0];
        harness.Sessions.SetViewpoint(session, new Vector3D(0d, 0d, 0d));
        var allocator = harness.Replication.NetIds;
        var closeBound = harness.Assembler.CloseBoundTicks;

        long tick = 0;
        void Step()
        {
            tick++;
            MoveEveryCreature(harness, tick);
            harness.RunTick(tick);
            harness.Assembler.SendStateOf(session.Slot).NotePing(harness.Assembler.PolicyClockUs);
        }

        // A client that pings and never takes a frame: two frames in flight, then every tick is a skip.
        for (var i = 0; i < 5; i++)
        {
            Step();
        }

        Assert.That(harness.Assembler.SendStateOf(session.Slot).SkipRun, Is.GreaterThan(0), "the stalled client's run had started");

        // An identity released now, then a 4 s stall, then the catch-up: twice the quarantine's width in ticks, 1 ms apart.
        var released = allocator.Allocate();
        allocator.Release(released);
        harness.TickSpacingUs = 4_000_000;
        Step();
        harness.TickSpacingUs = 1_000;
        var reissuedWhileServed = -1L;
        for (var i = 0; i < 2 * allocator.QuarantineTicks && reissuedWhileServed < 0; i++)
        {
            Step();
            var open = harness.Sessions.Row(session).PendingClose == 0;
            if (open && harness.Assembler.SendStateOf(session.Slot).SkipRun < closeBound && allocator.IsReissuableForTest(released))
            {
                reissuedWhileServed = tick;
            }
        }

        Assert.That(reissuedWhileServed, Is.EqualTo(-1L),
            $"identity {released} became reissuable at tick {reissuedWhileServed}, while the session skipped since its release was open with a run of "
            + $"{harness.Assembler.SendStateOf(session.Slot).SkipRun} against a close bound of {closeBound}");
    }

    /// <summary>
    /// AC 2.9: identities reused during a 4 s stall's catch-up never reach a skipped session as a leave and an enter of one identity in one frame. The session
    /// holds the world, stops draining, the server stalls, a hundred held entities are destroyed and a hundred spawned while it catches up; when the session
    /// drains, no frame carries one netId as both, and its world is the server's.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-06")]
    public void IdentitiesReusedDuringAStallsCatchUpNeverReachASkippedSessionAsLeaveAndEnter()
    {
        using var harness = Create();
        var session = harness.OpenSessions(1, Profile)[0];
        harness.Sessions.SetViewpoint(session, new Vector3D(0d, 0d, 0d));
        var allocator = harness.Replication.NetIds;

        long tick = 0;
        void Step(bool deliver)
        {
            tick++;
            MoveEveryCreature(harness, tick);
            harness.RunTick(tick);
            harness.Assembler.SendStateOf(session.Slot).NotePing(harness.Assembler.PolicyClockUs);
            if (deliver)
            {
                harness.Deliver(session);
            }
        }

        // Filled: the session holds every creature.
        for (var i = 0; i < 6; i++)
        {
            Step(deliver: true);
        }

        Assert.That(harness.Replica(session).NetIds(harness.CatalogPlan.ArchetypeByName(nameof(ProjCreature)).Idx), Has.Length.EqualTo(Creatures), "the session holds the world before it stalls");

        // The free list emptied, so the destroyed entities' identities are the only ones a refill can hand out once their quarantine has passed.
        var mark = allocator.HighWaterMark;
        while (allocator.HighWaterMark == mark)
        {
            allocator.Allocate();
        }

        var victims = new List<EntityId>();
        using (var tx = harness.Engine.CreateQuickTransaction())
        {
            var accessor = tx.For<ProjCreature>();
            var n = 0;
            foreach (var cluster in accessor.GetClusterEnumerator())
            {
                var occupancy = cluster.OccupancyBits;
                while (occupancy != 0)
                {
                    var slot = BitOperations.TrailingZeroCount(occupancy);
                    occupancy &= occupancy - 1;
                    if (n++ % 4 == 0)
                    {
                        victims.Add(cluster.GetEntityId(slot));
                    }
                }
            }
        }

        // The session stops draining, then the world loses a quarter of its creatures, then the server stalls 4 s and catches up.
        Step(deliver: false);
        Step(deliver: false);
        using (var tx = harness.Engine.CreateQuickTransaction())
        {
            foreach (var victim in victims)
            {
                tx.Destroy(victim);
            }

            tx.Commit();
        }

        Step(deliver: false);
        harness.TickSpacingUs = 4_000_000;
        Step(deliver: false);
        harness.TickSpacingUs = 1_000;
        for (var i = 0; i < 2 * allocator.QuarantineTicks; i++)
        {
            if (i % 8 == 0)
            {
                // New creatures through the catch-up: past their leases, a refill takes whatever the free list holds.
                using var tx = harness.Engine.CreateQuickTransaction();
                for (var k = 0; k < 25; k++)
                {
                    var bounds = At(k * 40f, 2_000f + (i * 4f));
                    tx.Spawn<ProjCreature>(ProjCreature.Bounds.Set(in bounds), ProjCreature.Ai.Set(new ProjAi { Template = 77 }));
                }

                tx.Commit();
            }

            Step(deliver: false);
        }

        // The session catches up.
        harness.TickSpacingUs = 0;
        var frames = new List<FrameLog>();
        for (var i = 0; i < 6 && harness.Sessions.Row(session).PendingClose == 0; i++)
        {
            tick++;
            harness.RunTick(tick);
            harness.Assembler.SendStateOf(session.Slot).NotePing(harness.Assembler.PolicyClockUs);
            frames.AddRange(harness.DeliverLogged(session));
        }

        Assert.Multiple(() =>
        {
            foreach (var frame in frames)
            {
                if ((frame.Flags & TickFlags.Reset) != 0)
                {
                    continue;
                }

                var left = new HashSet<uint>(frame.Leaves);
                foreach (var entered in frame.Enters)
                {
                    Assert.That(left, Does.Not.Contain(entered), $"frame {frame.TickNumber} carries identity {entered} as a leave and an enter (SUB-06)");
                }
            }

            if (harness.Sessions.Row(session).PendingClose == 0)
            {
                Assert.That(harness.Replica(session).NetIds(harness.CatalogPlan.ArchetypeByName(nameof(ProjCreature)).Idx), Has.Length.EqualTo(Creatures - victims.Count + (25 * ((2 * allocator.QuarantineTicks + 7) / 8))),
                    "the session's world is the server's once it has caught up");
            }
        });
    }

    // ── AC 2.4: fast forward changes no liveness bound ──────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The wall period of ten times the rate: 10 ms against the harness's 100 ms nominal.</summary>
    private const long FastForwardPeriodUs = 10_000;

    /// <summary>
    /// AC 2.4: at ten times the rate, a healthy client whose acknowledgements come back 300 ms behind — thirty ticks at that rate, four times the lag bound in
    /// ticks — is never skipped for lag, degraded or closed. The lag bound is a duration on the policy clock (SUB-15), so a fast-forwarded tick rate leaves a
    /// client's round trip what it was.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-15")]
    public void AFastForwardedRateSkipsNoHealthyClientForLag() => AssertFastForwardSkipsNoHealthyClient(lagInTicks: false);

    /// <summary>The lag bound counted in ticks, as before #1702: the test above must say so.</summary>
    [Test]
    [RuleMutant("SUB-15")]
    public void ALagBoundCountedInTicksIsDetected() =>
        RuleMutants.AssertDetects("SUB-15", FastForwardLagMarker, () => AssertFastForwardSkipsNoHealthyClient(lagInTicks: true));

    private const string FastForwardLagMarker = "a healthy client was skipped for lag at ten times the rate";

    private void AssertFastForwardSkipsNoHealthyClient(bool lagInTicks)
    {
        using var harness = Create(creatures: 32, runtimeQuarantine: false);
        harness.Assembler.LagCountsTicksForTest = lagInTicks;
        harness.WallPeriodUs = FastForwardPeriodUs;
        var session = harness.OpenSessions(1, Profile)[0];
        harness.Sessions.SetViewpoint(session, new Vector3D(0d, 0d, 0d));
        const int RoundTripTicks = 30;
        for (long tick = 1; tick <= 400; tick++)
        {
            MoveEveryCreature(harness, tick);
            harness.RunTick(tick);
            harness.Deliver(session);
            ref var send = ref harness.Assembler.SendStateOf(session.Slot);
            send.NotePing(harness.Assembler.PolicyClockUs);
            if (tick > RoundTripTicks)
            {
                send.ReportAppliedTick(tick - RoundTripTicks);
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(harness.Assembler.SkipsBy(FrameSkipCause.Lagging), Is.Zero, FastForwardLagMarker);
            Assert.That(harness.Assembler.SessionsDegraded, Is.Zero, "degraded at ten times the rate");
            Assert.That(harness.Sessions.Row(session).PendingClose, Is.Zero, "closed at ten times the rate");
        });
    }

    /// <summary>
    /// AC 2.4's other half: at ten times the rate, a client that never takes a frame is closed 1013 after <see cref="SubscriptionsOptions.CloseStalledAfter"/>
    /// of policy-clock time, not after a tenth of it. The skip run's credit is one NOMINAL period: counted per wall period, every on-schedule tick counted
    /// and the client was closed after thirty ticks — 300 ms of a 3 s bound.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-15")]
    public void AStalledClientIsClosedAfterTheSameDurationAtTenTimesTheRate()
    {
        using var harness = Create(creatures: 32, runtimeQuarantine: false);
        harness.WallPeriodUs = FastForwardPeriodUs;
        var session = harness.OpenSessions(1, Profile)[0];
        harness.Sessions.SetViewpoint(session, new Vector3D(0d, 0d, 0d));
        var bound = (long)Options().CloseStalledAfter.TotalMilliseconds * 1000;
        var firstSkipUs = -1L;
        var closedUs = -1L;
        for (long tick = 1; tick <= 1_000 && closedUs < 0; tick++)
        {
            MoveEveryCreature(harness, tick);
            harness.RunTick(tick);
            harness.Assembler.SendStateOf(session.Slot).NotePing(harness.Assembler.PolicyClockUs);
            if (firstSkipUs < 0 && harness.Assembler.SendStateOf(session.Slot).SkipRun > 0)
            {
                firstSkipUs = harness.Assembler.PolicyClockUs;
            }

            if (harness.Sessions.Row(session).PendingClose != 0)
            {
                closedUs = harness.Assembler.PolicyClockUs;
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(closedUs, Is.GreaterThan(0), "the stalled client was closed");
            Assert.That((ushort)(harness.Sessions.Row(session).PendingClose & 0xFFFF), Is.EqualTo(CloseCodes.TryAgainLater), "with 1013");
            Assert.That(closedUs - firstSkipUs, Is.GreaterThanOrEqualTo(bound - 200_000), "not before CloseStalledAfter of time");
            Assert.That(closedUs - firstSkipUs, Is.LessThanOrEqualTo(bound + 300_000), "and not long after it");
        });
    }
}
