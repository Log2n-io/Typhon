using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Numerics;
using Typhon.Engine.Internals;
using Typhon.Protocol;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests.Runtime.Subscriptions;

/// <summary>
/// What tick control puts in the frames (#1695, design Runtime/17 § 6.1–§ 6.2, § 6.5 g): <c>PERIOD</c> and <c>OVERLOAD</c> (D4), the hold's interval in the
/// period map, and the policy clock across a hold — driven through the <see cref="TickPublishState"/> the runtime publishes at each tick's start.
/// </summary>
/// <remarks>The harness's nominal period is 100 ms (10 Hz).</remarks>
[TestFixture]
[NonParallelizable]
unsafe class TickControlFrameTests : TestBase<TickControlFrameTests>
{
    private const string Profile = "god-world";
    private const int Creatures = 32;
    private const uint NominalUs = 100_000;

    private static void Declare(SubscriptionsRegistry subs)
    {
        ProjectionTestSchema.DeclareCreature(subs);
        subs.Profile(Profile, p => p.World().Of<ProjCreature>());
    }

    private FrameHarness Create(int creatures = Creatures)
    {
        var harness = FrameHarness.Create(ProjectionTestSchema.SetupEngine(ServiceProvider), Declare, TestContext.CurrentContext.Test.Name,
            new SubscriptionsOptions
            {
                MaxSessions = 8,
                StatePoolBudgetBytes = 32L * 1024 * 1024,
                FramePoolBudgetBytes = 32L * 1024 * 1024,
                ReplicationCellM = ProjectionTestSchema.ReplicationCellFor(0),
            });
        harness.RunFence = true;

        using var tx = harness.Engine.CreateQuickTransaction();
        for (var i = 0; i < creatures; i++)
        {
            var bounds = At(i % 8 * 40f, i / 8 * 40f);
            tx.Spawn<ProjCreature>(ProjCreature.Bounds.Set(in bounds), ProjCreature.Ai.Set(new ProjAi { Template = (byte)i }));
        }

        tx.Commit();
        return harness;
    }

    private static ProjBounds At(float x, float y) => new() { Bounds = new AABB2F { MinX = x, MinY = y, MaxX = x, MaxY = y }, Speed = 1f };

    private static void MoveOne(FrameHarness harness, long tick)
    {
        using var tx = harness.Engine.CreateQuickTransaction();
        var accessor = tx.For<ProjCreature>();
        foreach (var cluster in accessor.GetClusterEnumerator())
        {
            var occupancy = cluster.OccupancyBits;
            if (occupancy == 0)
            {
                continue;
            }

            var slot = BitOperations.TrailingZeroCount(occupancy);
            var b = cluster.GetReadOnly(ProjCreature.Bounds, slot).Bounds;
            cluster.WriteSpatial(ProjCreature.Bounds, slot, At(b.MinX + (float)Math.Cos(tick), b.MinY + (float)Math.Sin(tick)));
            break;
        }

        tx.Commit();
    }

    /// <summary>Opens sessions and runs the world until every one of them holds it and has gone quiet: no frame on the last tick.</summary>
    private static SessionId[] OpenQuiet(FrameHarness harness, int count, ref long tick)
    {
        var sessions = harness.OpenSessions(count, Profile);
        foreach (var session in sessions)
        {
            harness.Sessions.SetViewpoint(session, new Vector3D(0d, 0d, 0d));
        }

        for (var i = 0; i < 6; i++)
        {
            harness.RunTick(++tick);
            foreach (var session in sessions)
            {
                harness.Deliver(session);
            }
        }

        harness.RunTick(++tick);
        foreach (var session in sessions)
        {
            Assert.That(harness.DeliverLogged(session), Is.Empty, "the session is quiet before the change");
        }

        return sessions;
    }

    private static bool HeaderOnly(FrameLog frame) => frame.Calls.Count == 2;

    // ── D4: PERIOD and OVERLOAD ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// AC 2.1: a change of the wall period — a time scale here — is followed, for every session, by exactly one frame carrying <c>PERIOD</c> = the new
    /// period, header-only for a session with nothing else to say, and nothing more while it holds; a change back the same.
    /// </summary>
    [Test]
    public void EachPeriodChangeReachesEverySessionOnceHeaderOnlyWhenIdle()
    {
        using var harness = Create();
        long tick = 0;
        var sessions = OpenQuiet(harness, 3, ref tick);

        foreach (var period in new long[] { 50_000, 400_000, NominalUs })
        {
            harness.WallPeriodUs = period;
            for (var i = 0; i < 3; i++)
            {
                harness.RunTick(++tick);
                foreach (var session in sessions)
                {
                    var frames = harness.DeliverLogged(session);
                    if (i == 0)
                    {
                        Assert.That(frames, Has.Count.EqualTo(1), $"one frame on the change to {period} µs");
                        Assert.That(frames[0].PeriodUs, Is.EqualTo((uint)period), "it carries the new period");
                        Assert.That((frames[0].Flags & TickFlags.Period) != 0, Is.True, "with the PERIOD flag");
                        Assert.That(HeaderOnly(frames[0]), Is.True, "header-only: the session had nothing else to say");
                        Assert.That(frames[0].TickNumber, Is.EqualTo((uint)tick), "on the change tick");
                    }
                    else
                    {
                        Assert.That(frames, Is.Empty, "nothing more while the period holds");
                    }
                }
            }
        }
    }

    /// <summary>
    /// The header-only period frame is byte for byte what the protocol's encoder writes, the golden <c>tick-period-overload</c>'s shape: a World session that
    /// holds its whole world says VIEW_COMPLETE on every frame.
    /// </summary>
    [Test]
    public void APeriodFrameIsTheProtocolsHeader()
    {
        using var harness = Create();
        long tick = 0;
        var session = OpenQuiet(harness, 1, ref tick)[0];
        harness.Assembler.SetTickState(2 * NominalUs, 2);
        harness.RunTick(++tick);
        var bytes = harness.Collect(session);
        var expected = new byte[16];
        var w = new WireWriter(expected);
        TickWriter.WriteHeader(ref w, (uint)tick, TickFlags.ViewComplete | TickFlags.Overload, 2 * NominalUs);
        Assert.That(bytes, Has.Count.EqualTo(1));
        Assert.That(bytes[0], Is.EqualTo(w.Written.ToArray()));
    }

    /// <summary>
    /// AC 2.2: <c>OVERLOAD</c> is set on every frame while the multiplier is above one and on none once it is back to one; the dilated period is announced
    /// on the way in and the nominal one on the way out.
    /// </summary>
    [Test]
    public void OverloadIsSetIffTheMultiplierIsAboveOne()
    {
        using var harness = Create();
        long tick = 0;
        var session = OpenQuiet(harness, 1, ref tick)[0];

        harness.Assembler.SetTickState(2 * NominalUs, 2);
        var overloaded = new List<FrameLog>();
        for (var i = 0; i < 4; i++)
        {
            MoveOne(harness, tick + 1);
            harness.RunTick(++tick);
            overloaded.AddRange(harness.DeliverLogged(session));
        }

        harness.Assembler.SetTickState(NominalUs, 1);
        var nominal = new List<FrameLog>();
        for (var i = 0; i < 4; i++)
        {
            MoveOne(harness, tick + 1);
            harness.RunTick(++tick);
            nominal.AddRange(harness.DeliverLogged(session));
        }

        Assert.Multiple(() =>
        {
            Assert.That(overloaded, Is.Not.Empty);
            Assert.That(nominal, Is.Not.Empty);
            Assert.That(overloaded.TrueForAll(f => (f.Flags & TickFlags.Overload) != 0), Is.True, "OVERLOAD on every frame while dilated");
            Assert.That(nominal.TrueForAll(f => (f.Flags & TickFlags.Overload) == 0), Is.True, "and on none once the multiplier is back to one");
            Assert.That(overloaded[0].PeriodUs, Is.EqualTo(2 * NominalUs), "the dilated period announced on the way in");
            Assert.That(overloaded.FindAll(f => f.PeriodUs != 0), Has.Count.EqualTo(1), "once");
            Assert.That(nominal[0].PeriodUs, Is.EqualTo(NominalUs), "the nominal period on the way out");
            Assert.That(nominal.FindAll(f => f.PeriodUs != 0), Has.Count.EqualTo(1), "once");
        });
    }

    /// <summary>A session skipped on the change carries the period on its next frame: the belief moves only with a published frame.</summary>
    [Test]
    public void ASessionSkippedOnTheChangeCarriesThePeriodOnItsNextFrame()
    {
        using var harness = Create();
        long tick = 0;
        var session = OpenQuiet(harness, 1, ref tick)[0];

        // Two frames in flight fill the session's slots: moving a creature gives every tick something to say, and nothing is drained.
        for (var i = 0; i < 3; i++)
        {
            MoveOne(harness, tick + 1);
            harness.RunTick(++tick);
        }

        harness.WallPeriodUs = 250_000;
        MoveOne(harness, tick + 1);
        harness.RunTick(++tick);
        var skipped = harness.DeliverLogged(session);
        MoveOne(harness, tick + 1);
        harness.RunTick(++tick);
        var next = harness.DeliverLogged(session);

        Assert.Multiple(() =>
        {
            Assert.That(skipped.TrueForAll(f => f.PeriodUs == 0), Is.True, "the frames already in flight were built before the change");
            Assert.That(next, Has.Count.EqualTo(1));
            Assert.That(next[0].PeriodUs, Is.EqualTo(250_000u), "the next frame carries it");
        });
    }

    /// <summary>
    /// Reviews 2 and 3: a joiner's first frame always carries the period — in slow motion (×0.25) and at the nominal rate alike: no SDK reads the WELCOME's,
    /// and a client that reconnected keeps a clock mapping at its old session's period.
    /// </summary>
    [TestCase(4u, TestName = "AJoinerInSlowMotionIsToldThePeriodOnItsFirstFrame")]
    [TestCase(1u, TestName = "AJoinerAtTheNominalRateIsToldTheNominalPeriod")]
    public void AJoinersFirstFrameCarriesThePeriodWhenItIsNotNominal(uint slowdown)
    {
        var wallPeriodUs = slowdown * NominalUs;
        var expected = wallPeriodUs;
        using var harness = Create();
        harness.WallPeriodUs = wallPeriodUs;
        long tick = 0;
        for (var i = 0; i < 3; i++)
        {
            harness.RunTick(++tick);
        }

        var joiner = harness.OpenSessions(1, Profile)[0];
        harness.Sessions.SetViewpoint(joiner, new Vector3D(0d, 0d, 0d));
        harness.RunTick(++tick);
        var first = harness.DeliverLogged(joiner);
        harness.RunTick(++tick);
        var next = harness.DeliverLogged(joiner);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Not.Empty);
            Assert.That(first[0].Flags & TickFlags.Reset, Is.EqualTo(TickFlags.Reset), "the joiner's first frame");
            Assert.That(first[0].PeriodUs, Is.EqualTo(expected), "carries the period, whatever it is");
            Assert.That(next.TrueForAll(f => f.PeriodUs == 0), Is.True, "and once");
        });
    }

    /// <summary>
    /// Reviews 2 and 3: a session that takes over a slot whose last session had been told the slowed period — a resumed session is a new session like any —
    /// is told the period on its first frame, a RESET, whether the period is still slowed or back to nominal: its client may keep the old session's clock.
    /// </summary>
    [TestCase(4u, TestName = "AResumedSessionInSlowMotionIsToldThePeriodAgain")]
    [TestCase(1u, TestName = "AReconnectAtTheNominalRateAfterASlowedSessionIsToldTheNominalPeriod")]
    public void AResumedSessionsFirstFrameCarriesThePeriodAgain(uint slowdownAfter)
    {
        using var harness = Create();
        harness.WallPeriodUs = 4 * NominalUs;
        long tick = 0;
        var before = OpenQuiet(harness, 1, ref tick)[0];
        harness.Deliver(before);
        harness.Sessions.Close(before, SessionCloseReason.ClientLeft, CloseCodes.Normal);
        harness.Forget(before);

        // Two advances: the first delivers the Closed event, the second recycles the row.
        harness.Sessions.BeginTick();
        harness.Sessions.BeginTick();

        // Sessions until one lands in the slot the old one left: the case is a new session over a slot whose frame state knew the period.
        var resumed = SessionId.None;
        for (var i = 0; i < 8 && !resumed.IsValid; i++)
        {
            var opened = harness.OpenSessions(1, null)[0];
            if (opened.Slot == before.Slot)
            {
                resumed = opened;
            }
        }

        Assert.That(resumed.IsValid, Is.True, "a new session took the slot the old one left");
        harness.WallPeriodUs = slowdownAfter * NominalUs;
        harness.Sessions.SetProfile(resumed, Profile);
        harness.Sessions.SetViewpoint(resumed, new Vector3D(0d, 0d, 0d));
        harness.RunTick(++tick);
        var first = harness.DeliverLogged(resumed);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Not.Empty);
            Assert.That(first[0].Flags & TickFlags.Reset, Is.EqualTo(TickFlags.Reset), "its first frame is a RESET");
            Assert.That(first[0].PeriodUs, Is.EqualTo(slowdownAfter * NominalUs), "carrying the period in force");
        });
    }

    /// <summary>
    /// AC 2.10: the first frame after a 5 s hold carries <c>PERIOD</c> = the interval that really elapsed, the hold included; the next frame carries the
    /// normal period again — for an idle session too, header-only.
    /// </summary>
    [Test]
    public void TheFirstFrameAfterAHoldCarriesTheHeldIntervalAndTheNextOneTheNormalPeriod()
    {
        using var harness = Create();
        long tick = 0;
        var sessions = OpenQuiet(harness, 2, ref tick);
        const long HoldUs = 5_000_000;

        harness.HoldBeforeNextUs = HoldUs;
        harness.RunTick(++tick);
        var first = new[] { harness.DeliverLogged(sessions[0]), harness.DeliverLogged(sessions[1]) };
        harness.RunTick(++tick);
        var second = new[] { harness.DeliverLogged(sessions[0]), harness.DeliverLogged(sessions[1]) };
        harness.RunTick(++tick);
        var third = new[] { harness.DeliverLogged(sessions[0]), harness.DeliverLogged(sessions[1]) };

        Assert.Multiple(() =>
        {
            for (var s = 0; s < 2; s++)
            {
                Assert.That(first[s], Has.Count.EqualTo(1), "one frame on the first tick after the hold");
                Assert.That(first[s][0].PeriodUs, Is.EqualTo((uint)(HoldUs + NominalUs)), "the hold and the interval it interrupted");
                Assert.That(HeaderOnly(first[s][0]), Is.True);
                Assert.That(second[s], Has.Count.EqualTo(1), "and one on the next");
                Assert.That(second[s][0].PeriodUs, Is.EqualTo(NominalUs), "the normal period again");
                Assert.That(third[s], Is.Empty, "then nothing");
            }
        });
    }

    /// <summary>
    /// A hold ages no liveness bound: the policy clock advances at most one period across a 10 s hold, so a client that kept pinging during it is neither
    /// closed for silence nor charged a skip, and the close report sees no stall.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-15")]
    public void AHoldAdvancesThePolicyClockByAtMostOnePeriod()
    {
        using var harness = Create();
        long tick = 0;
        var session = OpenQuiet(harness, 1, ref tick)[0];
        var before = harness.Subscriptions.PolicyClockUs;

        // The client pings throughout the hold: the clock it stamps is the frozen one.
        harness.Assembler.SendStateOf(session.Slot).NotePing(harness.Assembler.PolicyClockUs);
        harness.HoldBeforeNextUs = 10_000_000;
        harness.RunTick(++tick);
        var advance = harness.Subscriptions.PolicyClockUs - before;
        harness.Deliver(session);
        for (var i = 0; i < 3; i++)
        {
            harness.RunTick(++tick);
            harness.Deliver(session);
            harness.Assembler.SendStateOf(session.Slot).NotePing(harness.Assembler.PolicyClockUs);
        }

        Assert.Multiple(() =>
        {
            Assert.That(advance, Is.LessThanOrEqualTo(NominalUs), "a 10 s hold charged at most one period");
            Assert.That(advance, Is.GreaterThan(0), "and the interval it interrupted is still time");
            Assert.That(harness.Sessions.Row(session).PendingClose, Is.Zero, "no close after the hold");
            Assert.That(harness.Assembler.SendStateOf(session.Slot).SkipRun, Is.Zero, "no skip charged");
        });
    }

    /// <summary>Unpaced, the measured average is re-announced only when it has moved by 10 % or more since it was last announced.</summary>
    [Test]
    public void AnUnpacedAverageIsReannouncedOnlyOnATenPercentChange()
    {
        using var harness = Create();
        long tick = 0;
        var session = OpenQuiet(harness, 1, ref tick)[0];
        harness.Unpaced = true;

        var announced = new List<uint>();
        foreach (var average in new long[] { 2_000, 2_100, 1_850, 2_190, 2_200, 1_980, 1_979 })
        {
            harness.WallPeriodUs = average;
            harness.RunTick(++tick);
            foreach (var frame in harness.DeliverLogged(session))
            {
                announced.Add(frame.PeriodUs);
            }
        }

        // 2000 announced; 2100 (+5 %), 1850 (−7.5 %) and 2190 (+9.5 %) are not; 2200 (+10 %) is; 1980 (−10 %) is; 1979 is not (−0.05 %).
        Assert.That(announced, Is.EqualTo(new uint[] { 2_000, 2_200, 1_980 }));
    }

    // ── PAUSED on frames ────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// #1700: every frame of a tick after which the engine holds carries <c>PAUSED</c>, and so does every frame of a stepped tick; frames of an ordinary
    /// running tick never do.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-41")]
    public void PausedIsSetOnTheLastFrameBeforeAHoldAndOnSteppedFrames()
    {
        using var harness = Create();
        long tick = 0;
        var session = OpenQuiet(harness, 1, ref tick)[0];

        FrameLog Next(bool holdsAfter, bool stepped)
        {
            harness.HoldsAfter = holdsAfter;
            harness.Stepped = stepped;
            MoveOne(harness, tick + 1);
            harness.RunTick(++tick);
            var frames = harness.DeliverLogged(session);
            Assert.That(frames, Has.Count.EqualTo(1));
            return frames[0];
        }

        var running = Next(holdsAfter: false, stepped: false);
        var beforeHold = Next(holdsAfter: true, stepped: false);
        var stepped = Next(holdsAfter: false, stepped: true);
        var lastStep = Next(holdsAfter: true, stepped: true);
        var resumed = Next(holdsAfter: false, stepped: false);

        Assert.Multiple(() =>
        {
            Assert.That(running.Flags & TickFlags.Paused, Is.EqualTo(TickFlags.None), "running");
            Assert.That(beforeHold.Flags & TickFlags.Paused, Is.EqualTo(TickFlags.Paused), "the last frame before a hold");
            Assert.That(stepped.Flags & TickFlags.Paused, Is.EqualTo(TickFlags.Paused), "a stepped frame");
            Assert.That(lastStep.Flags & TickFlags.Paused, Is.EqualTo(TickFlags.Paused), "the last stepped frame");
            Assert.That(resumed.Flags & TickFlags.Paused, Is.EqualTo(TickFlags.None), "running again");
        });
    }

    // ── D8: a stepped tick bypasses every rate gate ────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// AC 2.8: a stepped tick yields a frame for every session with changes — a degraded one (level 2: one tick in four) and an overload-rate-classed one
    /// (multiplier 2: half the ticks) included. Running, the same sessions skip three ticks in four.
    /// </summary>
    [Test]
    public void ASteppedTickYieldsAFrameForDegradedAndRateClassedSessions()
    {
        using var harness = Create();
        long tick = 0;
        var sessions = OpenQuiet(harness, 2, ref tick);
        harness.StateOf(sessions[0]).DegradeLevel = 2;
        harness.Assembler.SetTickState(2 * NominalUs, 2);

        int Frames(bool stepped, int ticks)
        {
            harness.Stepped = stepped;
            var produced = 0;
            for (var i = 0; i < ticks; i++)
            {
                MoveOne(harness, tick + 1);
                harness.RunTick(++tick);
                foreach (var session in sessions)
                {
                    produced += harness.DeliverLogged(session).Count;
                }
            }

            return produced;
        }

        var running = Frames(stepped: false, ticks: 8);
        var steppedFrames = Frames(stepped: true, ticks: 8);
        Assert.Multiple(() =>
        {
            Assert.That(running, Is.LessThan(16), "running, the rate gates skip ticks");
            Assert.That(steppedFrames, Is.EqualTo(16), "stepped, both sessions get a frame on every tick");
            Assert.That(harness.Assembler.SkipsBy(FrameSkipCause.Gated), Is.GreaterThan(0), "the degrade gate was live while running");
        });
    }

    // ── Review 1 ────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Review 1, finding 1: in slow motion a client pinging at 4 Hz stays open — its PINGs are stamped with a policy clock that moves only at tick starts, by a
    /// wall period of 2 s here (scale 0.05) or 6.4 s (1/64 of this 10 Hz harness's period), longer than three ping periods — and a client that stopped pinging
    /// is still closed 4001, once two wall periods and a ping period have passed.
    /// </summary>
    [TestCase(2_000_000)]
    [TestCase(6_400_000)]
    [VerifiesRule("SUB-15")]
    public void InSlowMotionAPingingClientStaysOpenAndASilentOneIsClosed(long wallPeriodUs)
    {
        using var harness = Create();
        long tick = 0;
        var sessions = OpenQuiet(harness, 2, ref tick);
        harness.WallPeriodUs = wallPeriodUs;
        foreach (var session in sessions)
        {
            harness.Assembler.SendStateOf(session.Slot).NotePing(harness.Assembler.PolicyClockUs);
        }

        for (var i = 0; i < 6; i++)
        {
            harness.RunTick(++tick);

            // Only the first pings: four PINGs during each tick, all stamped with the clock the tick started at.
            harness.Assembler.SendStateOf(sessions[0].Slot).NotePing(harness.Assembler.PolicyClockUs);
            foreach (var session in sessions)
            {
                harness.Deliver(session);
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(harness.Sessions.Row(sessions[0]).PendingClose, Is.Zero, "the pinging client is open");
            Assert.That((ushort)(harness.Sessions.Row(sessions[1]).PendingClose & 0xFFFF), Is.EqualTo(CloseCodes.NoAcknowledgement),
                "the silent one is closed 4001");
            Assert.That(harness.Assembler.SilenceBoundUs, Is.EqualTo((2 * wallPeriodUs) + 250_000), "two wall periods and a ping period");
        });
    }

    /// <summary>
    /// Reviews 1 (finding 5) and 3: a session whose first frame — a RESET — falls on the first tick after a hold is told the running period, never the held
    /// span; and because a client paused by an earlier keepalive drops a PERIOD that arrives before it resumes, the next plain frame announces it again.
    /// </summary>
    [Test]
    public void ARESETOnTheFirstTickAfterAHoldNeverCarriesTheHeldSpan()
    {
        using var harness = Create();
        var session = harness.OpenSessions(1, Profile)[0];
        harness.Sessions.SetViewpoint(session, new Vector3D(0d, 0d, 0d));
        harness.HoldBeforeNextUs = 5_000_000;
        harness.RunTick(1);
        var first = harness.DeliverLogged(session);
        harness.RunTick(2);
        var second = harness.DeliverLogged(session);
        harness.RunTick(3);
        var third = harness.DeliverLogged(session);

        Assert.Multiple(() =>
        {
            Assert.That(first, Has.Count.EqualTo(1));
            Assert.That(first[0].Flags & TickFlags.Reset, Is.EqualTo(TickFlags.Reset), "the session's first frame is a RESET");
            Assert.That(first[0].PeriodUs, Is.EqualTo(NominalUs), "carrying the running period, not the held span");
            Assert.That(second, Has.Count.EqualTo(1), "the next tick owes the period again");
            Assert.That(second[0].PeriodUs, Is.EqualTo(NominalUs), "announced on the first plain frame");
            Assert.That(third.TrueForAll(f => f.PeriodUs == 0), Is.True, "then believed");
        });
    }

    /// <summary>
    /// Review 1, finding 6: a session sent nothing on a hold's first tick does not come to believe the held span — the belief is stored only when a frame is
    /// published.
    /// </summary>
    [Test]
    public void ASessionSentNothingOnAHoldsFirstTickBelievesNothingNew()
    {
        using var harness = Create();
        var session = harness.OpenSessions(1, null)[0];
        harness.RunTick(1);
        harness.HoldBeforeNextUs = 5_000_000;
        harness.RunTick(2);
        Assert.Multiple(() =>
        {
            Assert.That(harness.DeliverLogged(session), Is.Empty, "a session bound to no profile is sent nothing");
            Assert.That(harness.StateOf(session)?.AnnouncedPeriodUs ?? 0, Is.Zero, "and holds no belief");
        });
    }

    /// <summary>Review 1, finding 7: the unpaced average is seeded by its first sample, and a stall moves it by an eighth of twice the average at most.</summary>
    [Test]
    public void TheUnpacedAverageIsSeededAndAStallSampleIsCapped()
    {
        var ema = TyphonRuntime.NextUnpacedPeriodEma(0, 1_000);
        var afterStall = TyphonRuntime.NextUnpacedPeriodEma(ema, 4_000_000);
        var steady = TyphonRuntime.NextUnpacedPeriodEma(ema, 1_000);
        Assert.Multiple(() =>
        {
            Assert.That(ema, Is.EqualTo(1_000d), "seeded by the first sample");
            Assert.That(afterStall, Is.EqualTo(1_000d + (1_000d / 8)), "a 4 s stall counts as twice the average");
            Assert.That(steady, Is.EqualTo(1_000d));
        });
    }

    // ── Review 3: a PERIOD a paused client drops ───────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Review 3, finding 1: a joiner admitted while the engine is held (its client paused by the keepalive it got after the handshake) has its first frame on
    /// the resume tick — a RESET carrying the running period, which its paused clock drops — so the next plain frame announces the period again.
    /// </summary>
    [Test]
    public void AJoinerAdmittedWhileHeldIsToldTheRunningPeriodAgainAfterTheResume()
    {
        using var harness = Create();
        harness.WallPeriodUs = 4 * NominalUs;
        long tick = 0;
        OpenQuiet(harness, 1, ref tick);
        harness.HoldsAfter = true;
        harness.RunTick(++tick);
        harness.HoldsAfter = false;

        var joiner = harness.OpenSessions(1, Profile)[0];
        harness.Sessions.SetViewpoint(joiner, new Vector3D(0d, 0d, 0d));
        harness.HoldBeforeNextUs = 2_000_000;
        harness.RunTick(++tick);
        var first = harness.DeliverLogged(joiner);
        harness.RunTick(++tick);
        var second = harness.DeliverLogged(joiner);
        harness.RunTick(++tick);
        var third = harness.DeliverLogged(joiner);

        Assert.Multiple(() =>
        {
            Assert.That(first, Has.Count.EqualTo(1));
            Assert.That(first[0].Flags & TickFlags.Reset, Is.EqualTo(TickFlags.Reset), "the joiner's first frame, on the resume tick");
            Assert.That(first[0].PeriodUs, Is.EqualTo(4 * NominalUs), "carries the running period");
            Assert.That(second, Has.Count.EqualTo(1), "a frame on the next tick, if only for the period");
            Assert.That(second[0].PeriodUs, Is.EqualTo(4 * NominalUs), "which is announced again");
            Assert.That(third.TrueForAll(f => f.PeriodUs == 0), Is.True, "then believed");
        });
    }

    /// <summary>
    /// Review 3, finding 3: a period change announced on a PAUSED frame — dropped by a paused client — is announced again on the first plain frame after the
    /// resume, even when the session was skipped on the resume tick itself (two frames still in flight), so the hold's own interval never reached it.
    /// </summary>
    [Test]
    public void APeriodOnAPausedFrameIsAnnouncedAgainAfterTheResumeEvenWhenTheResumeTickIsSkipped()
    {
        using var harness = Create();
        long tick = 0;
        var session = OpenQuiet(harness, 1, ref tick)[0];

        // One plain frame left in flight, then the change on the tick before a hold: a PAUSED frame carrying the new period, the second in flight.
        MoveOne(harness, tick + 1);
        harness.RunTick(++tick);
        harness.WallPeriodUs = 4 * NominalUs;
        harness.HoldsAfter = true;
        MoveOne(harness, tick + 1);
        harness.RunTick(++tick);
        harness.HoldsAfter = false;

        // The resume tick: both slots full, so the session is skipped.
        harness.HoldBeforeNextUs = 2_000_000;
        MoveOne(harness, tick + 1);
        harness.RunTick(++tick);
        var skippedOnResume = harness.Assembler.SendStateOf(session.Slot).SkipRun;
        var inFlight = harness.DeliverLogged(session);

        MoveOne(harness, tick + 1);
        harness.RunTick(++tick);
        var after = harness.DeliverLogged(session);

        Assert.Multiple(() =>
        {
            Assert.That(inFlight, Has.Count.EqualTo(2), "the two frames that were in flight");
            Assert.That(inFlight[1].Flags & (TickFlags.Paused | TickFlags.Period), Is.EqualTo(TickFlags.Paused | TickFlags.Period),
                "the second announced the change on a PAUSED frame");
            Assert.That(skippedOnResume, Is.GreaterThan(0), "the session was skipped on the resume tick");
            Assert.That(after, Has.Count.EqualTo(1));
            Assert.That(after[0].PeriodUs, Is.EqualTo(4 * NominalUs), "the first plain frame after the resume announces the period again");
        });
    }
}
