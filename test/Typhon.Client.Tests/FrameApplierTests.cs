using System;
using NUnit.Framework;
using Typhon.Protocol;

namespace Typhon.Client.Tests;

/// <summary>
/// The store's own rules, independent of any vector: stable slots, leaves applied last, netId replacement, apply order whatever the block order, owner
/// state per controlled entity, anomalies counted rather than thrown, and no allocation while applying a large steady-state frame (AC-6).
/// </summary>
[TestFixture]
public class FrameApplierTests
{
    private static readonly CatalogPlan Plan = CatalogPlan.Compile(CatalogSerializer.FromUtf8(GoldenFiles.ReadBin("catalog-kitchen-sink")));

    private static ArchetypePlan Beacon => Plan.ArchetypeByName("Beacon");

    /// <summary>
    /// typhon.3: a REALM re-lays the aggregate grids over its frame and raises <see cref="WorldStore.RealmChanged"/> once per change, before the records
    /// it frames apply; REALM(NONE) leaves the session in no realm.
    /// </summary>
    [Test]
    public void ARealmBlockReframesTheGridsAndRaisesRealmChangedOnce()
    {
        var store = new WorldStore(Plan);
        var applier = new FrameApplier(store);
        var changes = new System.Collections.Generic.List<(int? Previous, int? Current)>();
        store.RealmChanged += (previous, current) => changes.Add((previous?.RealmId, current?.RealmId));
        var small = new RealmFrame(4, 1, 0, 7, 16, 64, deep: false, [0, 0, 0], [1024, 512, 64]);

        byte[] Realm(uint tick, RealmFrame realm)
        {
            var w = new WireWriter(new byte[4096]);
            TickWriter.WriteHeader(ref w, tick, TickFlags.Reset);
            TickWriter.WriteRealm(ref w, realm);
            if (realm != null)
            {
                TickWriter.WriteEntities(ref w, tick, Beacon, [new EnterRecord { NetId = 1, Position = [10, 20], Values = Values(1, 0.5, -2) }], [], [],
                    [], realm);
            }

            return w.Written.ToArray();
        }

        applier.Apply(Realm(1, small));
        var grid = store.Aggregates[0];
        Assert.Multiple(() =>
        {
            Assert.That(store.Realm?.RealmId, Is.EqualTo((ushort)4));
            Assert.That(grid.Dims, Is.EqualTo(new[] { 4, 2, 1 }), "1024 x 512 m in 4-cell tiles of 64 m, one cell deep in a flat realm");
            Assert.That(grid.CellCount, Is.EqualTo(8));
            Assert.That(store.Archetypes[Beacon.Idx].LiveCount, Is.EqualTo(1));
        });

        applier.Apply(Realm(2, small));
        applier.Apply(Realm(3, null));
        Assert.Multiple(() =>
        {
            Assert.That(changes, Is.EqualTo(new (int?, int?)[] { (null, 4), (4, null) }), "once per change, not per REALM block");
            Assert.That(store.Realm, Is.Null);
            Assert.That(store.Archetypes[Beacon.Idx].LiveCount, Is.Zero);
        });
    }

    /// <summary>
    /// 03 § 9 (#1738): a <c>RESET</c> AGG need not carry every cell — the server carries the rest over its next frames as plain AGGs of the same grid, which
    /// add to what the RESET left rather than clear it.
    /// </summary>
    [Test]
    public void AResetAggregateIsContinuedByLaterNonResetAggregates()
    {
        var store = new WorldStore(Plan);
        var applier = new FrameApplier(store);
        var realm = new RealmFrame(4, 1, 0, 7, 16, 64, deep: false, [0, 0, 0], [1024, 512, 64]);
        var grid = Plan.Grids[0];

        var w = new WireWriter(new byte[512]);
        TickWriter.WriteHeader(ref w, 1, TickFlags.Reset);
        TickWriter.WriteRealm(ref w, realm);
        TickWriter.WriteAggregate(ref w, grid, reset: true, [(1u, [2u, 1u]), (2u, [3u, 0u])]);
        applier.Apply(w.Written.ToArray());

        w = new WireWriter(new byte[512]);
        TickWriter.WriteHeader(ref w, 2, TickFlags.None);
        TickWriter.WriteAggregate(ref w, grid, reset: false, [(5u, [0u, 4u])]);
        applier.Apply(w.Written.ToArray());

        var counts = store.Aggregates[grid.Idx].Counts;
        Assert.That(counts, Is.EqualTo(new uint[] { 0, 0, 2, 1, 3, 0, 0, 0, 0, 0, 0, 4, 0, 0, 0, 0 }), "cells 1 and 2 from the RESET, 5 from its continuation");
    }

    /// <summary>
    /// 14 § 3.5: a group is complete from its <c>GROUP_COMPLETE</c> to its <c>GROUP_RELEASED</c> or a <c>RESET</c>; a release of a group never completed
    /// is a release mid-fill and nothing wrong; a second completion with no release between is the server's inconsistency, absorbed and counted.
    /// </summary>
    [Test]
    public void AGroupIsCompleteUntilReleasedOrResetAndASecondCompletionIsAnAnomaly()
    {
        var store = new WorldStore(Plan);
        var applier = new FrameApplier(store);

        byte[] Groups(uint tick, TickFlags flags, params (byte Kind, uint Set, long Key)[] records)
        {
            var w = new WireWriter(new byte[256]);
            TickWriter.WriteHeader(ref w, tick, flags);
            TickWriter.WriteSources(ref w, [], records);
            return w.Written.ToArray();
        }

        applier.Apply(Groups(1, TickFlags.None, (SourceStatus.GroupComplete, 1, -7), (SourceStatus.GroupReleased, 0, 3)));
        Assert.Multiple(() =>
        {
            Assert.That(store.IsGroupComplete(1, -7), Is.True);
            Assert.That(store.IsGroupComplete(0, 3), Is.False);
            Assert.That(store.Groups, Has.Count.EqualTo(2), "this frame's records, in stream order");
            Assert.That(store.Anomalies, Is.Zero, "a release of a group never completed is a release mid-fill");
        });

        applier.Apply(Groups(2, TickFlags.None, (SourceStatus.GroupComplete, 1, -7)));
        Assert.Multiple(() =>
        {
            Assert.That(store.Anomalies, Is.EqualTo(1), "completed twice in one hold");
            Assert.That(store.IsGroupComplete(1, -7), Is.True);
        });

        applier.Apply(Groups(3, TickFlags.None));
        Assert.That(store.Groups, Is.Empty, "a frame with no record clears the last frame's");

        applier.Apply(Groups(4, TickFlags.Reset, (SourceStatus.GroupComplete, 0, 5)));
        Assert.Multiple(() =>
        {
            Assert.That(store.IsGroupComplete(1, -7), Is.False, "a RESET releases every group");
            Assert.That(store.IsGroupComplete(0, 5), Is.True, "and what the frame completes is held");
            Assert.That(store.CompleteGroupCount, Is.EqualTo(1));
        });

        applier.Apply(Groups(5, TickFlags.None, (SourceStatus.GroupReleased, 0, 5)));
        Assert.That(store.CompleteGroupCount, Is.Zero);
    }

    /// <summary>
    /// #1407: a Region set's GROUP_TRUNCATED count holds until the next one or a RESET, 0 is whole again, and the record is never a release.
    /// </summary>
    [Test]
    public void ATruncationCountHoldsUntilItChangesOrAResetAndIsNeverARelease()
    {
        var store = new WorldStore(Plan);
        var applier = new FrameApplier(store);

        byte[] Groups(uint tick, TickFlags flags, params (byte Kind, uint Set, long Key)[] records)
        {
            var w = new WireWriter(new byte[256]);
            TickWriter.WriteHeader(ref w, tick, flags);
            TickWriter.WriteSources(ref w, [], records);
            return w.Written.ToArray();
        }

        applier.Apply(Groups(1, TickFlags.None, (SourceStatus.GroupComplete, 0, 3), (SourceStatus.GroupTruncated, 0, 3)));
        Assert.Multiple(() =>
        {
            Assert.That(store.GroupSetOverLimit(0), Is.EqualTo(3u));
            Assert.That(store.GroupSetOverLimit(1), Is.Zero);
            Assert.That(store.IsGroupComplete(0, 3), Is.True, "a truncation of the same set releases nothing");
        });

        applier.Apply(Groups(2, TickFlags.None));
        Assert.That(store.GroupSetOverLimit(0), Is.EqualTo(3u), "a level: held across frames with no record");

        applier.Apply(Groups(3, TickFlags.None, (SourceStatus.GroupTruncated, 0, 0)));
        Assert.That(store.GroupSetOverLimit(0), Is.Zero, "whole again");

        applier.Apply(Groups(4, TickFlags.None, (SourceStatus.GroupTruncated, 1, uint.MaxValue)));
        Assert.That(store.GroupSetOverLimit(1), Is.EqualTo(uint.MaxValue));
        applier.Apply(Groups(5, TickFlags.Reset));
        Assert.Multiple(() =>
        {
            Assert.That(store.GroupSetOverLimit(1), Is.Zero, "a RESET clears it");
            Assert.That(store.Anomalies, Is.Zero);
        });
    }

    /// <summary>A group record naming a set the catalog does not declare is malformed: the set index is what a client maps to its declaration.</summary>
    [Test]
    public void AGroupRecordForAnUndeclaredSetIsMalformed()
    {
        var w = new WireWriter(new byte[64]);
        TickWriter.WriteHeader(ref w, 1, TickFlags.None);
        TickWriter.WriteSources(ref w, [], [(SourceStatus.GroupComplete, (uint)Plan.GroupSets.Length, 1)]);
        var message = w.Written.ToArray();
        Assert.That(() => new FrameApplier(new WorldStore(Plan)).Apply(message), Throws.TypeOf<WireFormatException>());
    }

    [Test]
    public void AFreedSlotIsReusedOnlyInALaterFrame()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var applier = new FrameApplier(store);
        applier.Apply(Frame(1, TickFlags.None, enters: [1, 2]));
        store.TryLocate(1, out _, out var slotOf1);

        applier.Apply(Frame(2, TickFlags.None, enters: [3], leaves: [1]));
        store.TryLocate(3, out _, out var slotOf3);
        applier.Apply(Frame(3, TickFlags.None, enters: [4]));
        store.TryLocate(4, out _, out var slotOf4);

        Assert.Multiple(() =>
        {
            Assert.That(slotOf3, Is.Not.EqualTo(slotOf1), "a slot freed in frame 2 cannot be handed out in frame 2");
            Assert.That(slotOf4, Is.EqualTo(slotOf1), "it is free again from frame 3");
            Assert.That(store.Anomalies, Is.Zero);
        });
    }

    /// <summary>
    /// 03 § 10: a correct server never enters a live netId (its leave and its reuse travel in different frames), so a replacement is an anomaly.
    /// </summary>
    [Test]
    public void AnEnterForALiveNetIdReplacesItsHolderAndCountsAnAnomaly()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var applier = new FrameApplier(store);
        applier.Apply(Frame(1, TickFlags.None, enters: [5]));
        applier.Apply(Frame(2, TickFlags.None, enters: [5]));

        Assert.Multiple(() =>
        {
            Assert.That(store.TryLocate(5, out _, out _), Is.True);
            Assert.That(store.Archetypes[Beacon.Idx].LiveCount, Is.EqualTo(1));
            Assert.That(store.Anomalies, Is.EqualTo(1));
        });
    }

    /// <summary>
    /// Leaves apply last, to whatever holds the netId then. A correct server never sends this frame (D1); a store that receives it still ends with nothing
    /// held rather than a ghost.
    /// </summary>
    [Test]
    public void ALeaveAppliesToTheHolderOnceTheFramesEntersAreIn()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var applier = new FrameApplier(store);
        applier.Apply(Frame(1, TickFlags.None, enters: [5], leaves: [5]));

        Assert.Multiple(() =>
        {
            Assert.That(store.TryLocate(5, out _, out _), Is.False);
            Assert.That(store.Archetypes[Beacon.Idx].LiveCount, Is.Zero);
        });
    }

    /// <summary>
    /// § 5's order holds whatever order the blocks travel in: events sent before the <c>ENTITIES</c> block still resolve the entity entering in it and the
    /// entity leaving in it.
    /// </summary>
    [Test]
    public void AnEventSeesTheEntersAndLeavesOfItsFrameWhateverTheBlockOrder()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var handler = new ResolvingHandler(store);
        var applier = new FrameApplier(store, handler);
        applier.Apply(Frame(1, TickFlags.None, enters: [9]));

        applier.Apply(Frame(2, TickFlags.None, enters: [8], leaves: [9], events: [Ping(8), Ping(9)]));

        Assert.Multiple(() =>
        {
            Assert.That(handler.Resolved, Is.EqualTo(2), "both events ran after the enter and before the leave");
            Assert.That(store.TryLocate(8, out _, out _), Is.True);
            Assert.That(store.TryLocate(9, out _, out _), Is.False, "the leave still applied");
        });
    }

    /// <summary>A leave belongs to its block's archetype, as a segment or a state record does: one naming another archetype's entity changes nothing.</summary>
    [Test]
    public void ALeaveInAnotherArchetypesBlockIsAnAnomaly()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var applier = new FrameApplier(store);
        applier.Apply(Frame(1, TickFlags.None, enters: [9]));

        var w = new WireWriter(new byte[4096]);
        TickWriter.WriteHeader(ref w, 2, TickFlags.None);
        TickWriter.WriteEntities(ref w, 2, Plan.ArchetypeByName("Ledger"), [], [], [], [9], TestFrames.Kitchen);
        applier.Apply(w.Written.ToArray());

        Assert.Multiple(() =>
        {
            Assert.That(store.TryLocate(9, out _, out _), Is.True);
            Assert.That(store.Anomalies, Is.EqualTo(1));
        });
    }

    /// <summary>W17: owner values belong to one entity — a control change to another netId of the same archetype starts from nothing.</summary>
    [Test]
    public void OwnerStateResetsWhenTheControlledNetIdChanges()
    {
        var drone = Plan.ArchetypeByName("Drone");
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var applier = new FrameApplier(store);

        var w = new WireWriter(new byte[4096]);
        TickWriter.WriteHeader(ref w, 1, TickFlags.None);
        TickWriter.WriteSelf(ref w, drone, 100, 1, 0b10, new RecordValues { ["pin"] = FieldValue.Of(42), ["vault"] = FieldValue.Of(1) }, TestFrames.Kitchen);
        applier.Apply(w.Written.ToArray());
        var pin = Array.FindIndex(drone.OwnerFields, f => f.Name == "pin");
        var heldBefore = store.Self.Numbers[pin] != null;

        w = new WireWriter(new byte[4096]);
        TickWriter.WriteHeader(ref w, 2, TickFlags.None);
        TickWriter.WriteSelf(ref w, drone, 101, 2, 0, new RecordValues(), TestFrames.Kitchen);
        applier.Apply(w.Written.ToArray());

        Assert.Multiple(() =>
        {
            Assert.That(heldBefore, Is.True);
            Assert.That(store.Self.NetId, Is.EqualTo(101u));
            Assert.That(store.Self.Numbers[pin], Is.Null, "netId 100's pin does not show as netId 101's");
        });
    }

    /// <summary>W17′: a <c>SELF</c> with netId 0 is no controlled entity — the owner state goes, <c>lastSeq</c> stays.</summary>
    [Test]
    public void OwnerStateIsDroppedWhenTheSessionControlsNoEntity()
    {
        var drone = Plan.ArchetypeByName("Drone");
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var applier = new FrameApplier(store);

        var w = new WireWriter(new byte[4096]);
        TickWriter.WriteHeader(ref w, 1, TickFlags.None);
        TickWriter.WriteSelf(ref w, drone, 100, 1, 0b10, new RecordValues { ["pin"] = FieldValue.Of(42), ["vault"] = FieldValue.Of(1) }, TestFrames.Kitchen);
        applier.Apply(w.Written.ToArray());

        w = new WireWriter(new byte[4096]);
        TickWriter.WriteHeader(ref w, 2, TickFlags.None);
        TickWriter.WriteSelfNone(ref w, 7);
        applier.Apply(w.Written.ToArray());

        Assert.Multiple(() =>
        {
            Assert.That(store.Self.Received, Is.True);
            Assert.That(store.Self.Archetype, Is.Null);
            Assert.That(store.Self.NetId, Is.Zero);
            Assert.That(store.Self.LastSeq, Is.EqualTo(7));
            Assert.That(store.Self.Numbers, Is.Empty, "the old entity's owner values are gone");
        });
    }

    [Test]
    public void UnknownNetIdsAreCountedNotThrown()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var applier = new FrameApplier(store);
        applier.Apply(Frame(1, TickFlags.None, states: [42], leaves: [43]));

        Assert.That(store.Anomalies, Is.EqualTo(2));
    }

    [Test]
    public void ANetIdAboveTheMapLimitIsAnAnomalyNotAnAllocation()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan, maxNetId: 1000));
        var applier = new FrameApplier(store);
        applier.Apply(Frame(1, TickFlags.None, enters: [1001]));

        Assert.Multiple(() =>
        {
            Assert.That(store.Anomalies, Is.EqualTo(1));
            Assert.That(store.Archetypes[Beacon.Idx].LiveCount, Is.Zero);
        });
    }

    [Test]
    public void ResetClearsBeforeTheFrameApplies()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var applier = new FrameApplier(store);
        applier.Apply(Frame(1, TickFlags.None, enters: [1, 2, 3]));
        applier.Apply(Frame(2, TickFlags.Reset, enters: [2]));

        Assert.Multiple(() =>
        {
            Assert.That(store.Archetypes[Beacon.Idx].LiveCount, Is.EqualTo(1));
            Assert.That(store.TryLocate(1, out _, out _), Is.False);
            Assert.That(store.TryLocate(2, out _, out _), Is.True);
        });
    }

    /// <summary>
    /// The <c>tick-limits</c> vector through the store: its five leaves name netIds nobody holds (2³² − 1 beyond the map), so five anomalies and nothing
    /// thrown. The TypeScript store asserts the same count.
    /// </summary>
    [Test]
    public void TheLimitsVectorAppliesWithFiveAnomalies()
    {
        var wide = CatalogPlan.Compile(CatalogSerializer.FromUtf8(GoldenFiles.ReadBin("catalog-wide")));
        var store = new WorldStore(wide);
        new FrameApplier(store).Apply(GoldenFiles.ReadBin("tick-limits"));

        Assert.Multiple(() =>
        {
            Assert.That(store.Anomalies, Is.EqualTo(5));
            Assert.That(store.TryLocate(2, out _, out _), Is.True, "A127's enter");
            Assert.That(store.Archetypes[wide.ArchetypeByName("A254").Idx].LiveCount, Is.EqualTo(1));
        });
    }

    /// <summary>
    /// AC-6: once the store has grown to the frames' size, applying 10 000 state records, 100 enters or 100 leaves and 100 events per frame — both passes
    /// and the leaves — allocates nothing.
    /// </summary>
    [Test]
    public void ASteadyStateFrameAllocatesNothing()
    {
        var netIds = Range(1, 10_000);
        var churn = Range(10_001, 100);
        var events = new (MessagePlan, RecordValues)[100];
        Array.Fill(events, Ping(1));

        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var applier = new FrameApplier(store, new ResolvingHandler(store));
        applier.Apply(Frame(1, TickFlags.None, enters: netIds));
        var arrive = Frame(2, TickFlags.None, enters: churn, states: netIds, events: events);
        var depart = Frame(3, TickFlags.None, states: netIds, leaves: churn, events: events);
        var tick = 3u;
        for (var i = 0; i < 3; i++)
        {
            applier.Apply(Retick(arrive, ++tick));
            applier.Apply(Retick(depart, ++tick));
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        applier.Apply(Retick(arrive, ++tick));
        applier.Apply(Retick(depart, ++tick));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Multiple(() =>
        {
            Assert.That(allocated, Is.Zero);
            Assert.That(store.Anomalies, Is.Zero);
        });
    }

    /// <summary>A frame that repeats or goes back in tick is an anomaly unless it resets the store (a restarted server begins again low).</summary>
    [Test]
    public void ATickThatDoesNotAdvanceIsAnAnomalyUnlessTheFrameResets()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var applier = new FrameApplier(store);
        applier.Apply(Frame(5, TickFlags.None));
        applier.Apply(Frame(5, TickFlags.None));
        applier.Apply(Frame(4, TickFlags.None));
        var afterRepeats = store.Anomalies;
        applier.Apply(Frame(1, TickFlags.Reset));

        Assert.Multiple(() =>
        {
            Assert.That(afterRepeats, Is.EqualTo(2));
            Assert.That(store.Anomalies, Is.EqualTo(2), "a RESET frame may go back");
            Assert.That(store.Tick, Is.EqualTo(1u));
        });
    }

    /// <summary>
    /// D6: the applier feeds a clock as the TypeScript and native appliers do — <c>PERIOD</c> in frame N + 1 becomes the period of [N, N + 1], and an arrival
    /// time becomes a frame of the clock.
    /// </summary>
    [Test]
    public void TheClockReceivesEachFramesPeriodAndArrival()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var clock = new Clock(new ClockOptions { TickPeriodMs = 50 });
        var applier = new FrameApplier(store, clock: clock);
        for (uint t = 10; t < 20; t++)
        {
            applier.Apply(Frame(t, TickFlags.None), 1000 + ((t - 10) * 50));
        }

        // Ticks 20.. are stretched to 100 ms: frame 21 says [20, 21] lasted 100 ms.
        applier.Apply(Frame(20, TickFlags.None), 1500);
        applier.Apply(Frame(21, TickFlags.Overload, periodUs: 100_000), 1600);
        applier.Apply(Frame(22, TickFlags.Overload), 1700);

        Assert.Multiple(() =>
        {
            Assert.That(applier.Clock, Is.SameAs(clock));
            Assert.That(clock.LatestTick, Is.EqualTo(22));
            Assert.That(clock.TickPeriodMs, Is.EqualTo(100));
            // Every arrival sits on the piecewise map at the same offset, so the least-delayed one is exactly it: tick 10 anchors server time 0 at 1 000.
            Assert.That(clock.OffsetMs, Is.EqualTo(1000));
            Assert.That(clock.SubTickPhase(1000 + 500 + 100 + 25), Is.EqualTo(0.25).Within(1e-12), "25 ms into a 100 ms tick");
        });
    }

    /// <summary>D6: a frame applied without an arrival time still carries its period to the clock, and records no arrival.</summary>
    [Test]
    public void AFrameWithoutAnArrivalTimeStillCarriesItsPeriod()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var clock = new Clock(new ClockOptions { TickPeriodMs = 50 });
        var applier = new FrameApplier(store, clock: clock);
        applier.Apply(Frame(5, TickFlags.None, periodUs: 75_000));

        Assert.Multiple(() =>
        {
            Assert.That(clock.LatestTick, Is.EqualTo(-1), "no arrival, no frame of the clock");
            Assert.That(clock.TickPeriodMs, Is.EqualTo(75), "before the first arrival a period change becomes the anchor's period");
        });
    }

    /// <summary>
    /// D6: a <c>RESET</c> frame going back in tick is a restarted server — the clock forgets the old timeline instead of holding at its tick.
    /// </summary>
    [Test]
    public void ARestartedServerResetsTheClock()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var clock = new Clock(new ClockOptions { TickPeriodMs = 50 });
        var applier = new FrameApplier(store, clock: clock);
        for (uint t = 1000; t < 1010; t++)
        {
            applier.Apply(Frame(t, TickFlags.None), 5000 + ((t - 1000) * 50));
        }

        applier.Apply(Frame(1, TickFlags.Reset), 9000);
        clock.Update(9000);

        Assert.Multiple(() =>
        {
            Assert.That(clock.LatestTick, Is.EqualTo(1));
            Assert.That(clock.OffsetMs, Is.EqualTo(9000), "re-anchored on the restarted server's first frame");
            Assert.That(clock.RenderTick, Is.LessThan(1), "render time follows the new timeline, one render delay behind tick 1");
        });
    }

    /// <summary>
    /// The keepalive rule (17-tick-control § 6.2): a header-only <c>TICK</c> whose tick does not advance is a no-op — no frame, no tick, no anomaly, no
    /// arrival for the clock — and a header-only <c>TICK</c> that advances is an empty frame.
    /// </summary>
    [Test]
    public void AHeaderOnlyTickThatDoesNotAdvanceIsAKeepalive()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var clock = new Clock(new ClockOptions { TickPeriodMs = 50 });
        var applier = new FrameApplier(store, clock: clock);
        applier.Apply(Frame(1, TickFlags.Reset, enters: [5]), 1000);
        applier.Apply(Frame(2, TickFlags.None, states: [5]), 1050);
        var offset = clock.OffsetMs;

        applier.Apply(Header(2, TickFlags.None), 1600);
        applier.Apply(Header(1, TickFlags.ViewComplete), 2100);
        applier.Apply(Header(2, TickFlags.None, periodUs: 999_000), 2600);
        var afterKeepalives = (store.Tick, store.Frames, store.Anomalies, clock.LatestTick, clock.OffsetMs, clock.TickPeriodMs);

        applier.Apply(Header(3, TickFlags.None, periodUs: 100_000), 2700);

        Assert.Multiple(() =>
        {
            Assert.That(afterKeepalives, Is.EqualTo((2L, 2L, 0L, 2L, offset, 50d)), "three keepalives changed nothing");
            Assert.That(store.Keepalives, Is.EqualTo(3));
            Assert.That(store.Tick, Is.EqualTo(3), "a header-only TICK that advances is an empty frame");
            Assert.That(store.Frames, Is.EqualTo(3));
            Assert.That(clock.LatestTick, Is.EqualTo(3));
            Assert.That(clock.TickPeriodMs, Is.EqualTo(100));
            Assert.That(store.TryLocate(5, out _, out _), Is.True);
        });
    }

    /// <summary>
    /// A keepalive before the session's first frame (a session admitted while the engine is held gets <c>WELCOME</c> + a <c>PAUSED</c> keepalive) is legal and
    /// ignored, but its <c>PAUSED</c> is kept; a header-only <c>RESET</c> is always a frame.
    /// </summary>
    [Test]
    public void AKeepaliveBeforeTheFirstFrameIsIgnoredButItsPausedIsKept()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var clock = new Clock(new ClockOptions { TickPeriodMs = 50 });
        var applier = new FrameApplier(store, clock: clock);
        applier.Apply(Header(70, TickFlags.Paused), 1000);
        var before = (store.Tick, store.Frames, store.Anomalies, clock.LatestTick);

        applier.Apply(Header(70, TickFlags.Reset | TickFlags.Paused), 1100);

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo((-1L, 0L, 0L, -1L)));
            Assert.That(store.Keepalives, Is.EqualTo(1));
            Assert.That(store.Frames, Is.EqualTo(1), "a header-only RESET resets: it is the session's first frame");
            Assert.That(store.Tick, Is.EqualTo(70));
            Assert.That(store.Paused, Is.True);
            Assert.That(clock.IsPaused, Is.True);
            Assert.That(clock.LatestTick, Is.EqualTo(70));
        });
    }

    /// <summary>
    /// <c>PAUSED</c> on a keepalive pauses the store and the clock; the held tick's <c>PERIOD</c> on the resumed frame does not enter the map, and that frame
    /// clears the pause.
    /// </summary>
    [Test]
    public void PausedHoldsTheClockAndTheResumedFrameReleasesIt()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var clock = new Clock(new ClockOptions { TickPeriodMs = 50 });
        var applier = new FrameApplier(store, clock: clock);
        for (uint t = 1; t <= 10; t++)
        {
            applier.Apply(Frame(t, t == 1 ? TickFlags.Reset : TickFlags.None), 1000 + (t * 50));
        }

        applier.Apply(Header(10, TickFlags.Paused), 1510);
        var paused = (store.Paused, clock.IsPaused, store.Frames);

        // Held 10 s: the resumed frame carries PERIOD = the held span, the next one the running period again.
        applier.Apply(Frame(11, TickFlags.None, periodUs: 10_050_000), 11_550);
        var resumed = (store.Paused, clock.IsPaused, clock.TickPeriodMs, clock.OffsetMs);
        applier.Apply(Frame(12, TickFlags.None, periodUs: 50_000), 11_600);

        Assert.Multiple(() =>
        {
            Assert.That(paused, Is.EqualTo((true, true, 10L)));
            Assert.That(resumed.Item1, Is.False);
            Assert.That(resumed.Item2, Is.False);
            Assert.That(resumed.TickPeriodMs, Is.EqualTo(50), "the held span is not a rate");
            Assert.That(resumed.OffsetMs, Is.EqualTo(11_550 - (10 * 50)), "the window was flushed: the hold sits in the offset");
            Assert.That(clock.TimeScale, Is.EqualTo(1));
        });
    }

    /// <summary>
    /// A stepped frame (<c>PAUSED</c> + the held span as <c>PERIOD</c>) applies its records and advances the clock's newest tick, but is no sample.
    /// </summary>
    [Test]
    public void ASteppedFrameAppliesButIsNoClockSample()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var clock = new Clock(new ClockOptions { TickPeriodMs = 50 });
        var applier = new FrameApplier(store, clock: clock);
        applier.Apply(Frame(1, TickFlags.Reset, enters: [5]), 1000);
        applier.Apply(Header(1, TickFlags.Paused), 1010);
        var offset = clock.OffsetMs;

        applier.Apply(Frame(2, TickFlags.Paused, states: [5], periodUs: 3_000_000), 4000);

        Assert.Multiple(() =>
        {
            Assert.That(store.Tick, Is.EqualTo(2));
            Assert.That(store.Paused, Is.True);
            Assert.That(store.Anomalies, Is.Zero);
            Assert.That(clock.LatestTick, Is.EqualTo(2));
            Assert.That(clock.OffsetMs, Is.EqualTo(offset));
            Assert.That(clock.TickPeriodMs, Is.EqualTo(50));
        });
    }

    /// <summary>
    /// A session's first frame carrying <c>PERIOD</c> (a joiner while the server runs slowed): the clock maps from it at that period at once, whether the
    /// clock is fresh or follows a restarted server.
    /// </summary>
    [Test]
    public void APeriodOnTheFirstFrameAfterResetSetsTheClocksPeriod()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var clock = new Clock(new ClockOptions { TickPeriodMs = 50 });
        var applier = new FrameApplier(store, clock: clock);
        applier.Apply(Frame(500, TickFlags.Reset, periodUs: 200_000), 1000);
        var fresh = (clock.TickPeriodMs, clock.TimeScale);
        applier.Apply(Frame(501, TickFlags.None), 1200);
        var offset = clock.OffsetMs;

        // A restarted server's first frame, low again, slowed ×0.5.
        applier.Apply(Frame(3, TickFlags.Reset, periodUs: 100_000), 5000);

        Assert.Multiple(() =>
        {
            Assert.That(fresh, Is.EqualTo((200d, 0.25)));
            Assert.That(offset, Is.EqualTo(1000), "tick 501 sits one 200 ms period after tick 500");
            Assert.That(clock.TickPeriodMs, Is.EqualTo(100));
            Assert.That(clock.TimeScale, Is.EqualTo(0.5));
            Assert.That(clock.LatestTick, Is.EqualTo(3));
        });
    }

    /// <summary>
    /// <see cref="FrameApplier.Apply(ReadOnlySpan{byte})"/> says whether a frame applied, and a keepalive clears the previous frame's per-frame state, so a
    /// caller re-reading the lists sees nothing new.
    /// </summary>
    [Test]
    public void AKeepaliveReturnsFalseAndClearsThePreviousFramesLists()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var applier = new FrameApplier(store);
        var framed = applier.Apply(Frame(1, TickFlags.Reset, enters: [5, 6]));
        var w = new WireWriter(new byte[64]);
        TickWriter.WriteHeader(ref w, 2, TickFlags.None);
        TickWriter.WriteAcks(ref w, [(7, AckReasons.Rejected)]);
        TickWriter.WriteSelfNone(ref w, 9);
        applier.Apply(w.Written.ToArray());
        var before = (store.Acks.Count, store.Self.Received);

        var keepalive = applier.Apply(Header(2, TickFlags.None));

        Assert.Multiple(() =>
        {
            Assert.That(framed, Is.True);
            Assert.That(before, Is.EqualTo((1, true)));
            Assert.That(keepalive, Is.False);
            Assert.That(store.Acks, Is.Empty);
            Assert.That(store.Self.Received, Is.False);
            Assert.That(store.Self.LastSeq, Is.EqualTo(9), "kept: it is the session's, not the frame's");
            Assert.That(store.Archetypes[Beacon.Idx].EnteredCount, Is.Zero);
            Assert.That(store.TryLocate(5, out _, out _), Is.True);
        });
    }

    /// <summary>
    /// A new session on a kept store (a reconnect to the same catalog): until its first frame, a header-only <c>TICK</c> is a keepalive whatever its tick —
    /// the store still holds the old session's.
    /// </summary>
    [Test]
    public void BeginSessionMakesAHeaderOnlyTickBeforeTheNewResetAKeepalive()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var applier = new FrameApplier(store);
        applier.Apply(Frame(10, TickFlags.Reset, enters: [5]));
        applier.BeginSession();

        var ahead = applier.Apply(Header(80, TickFlags.Paused));
        var reset = applier.Apply(Header(80, TickFlags.Reset));
        var next = applier.Apply(Header(81, TickFlags.None));

        Assert.Multiple(() =>
        {
            Assert.That(ahead, Is.False, "before the new session's RESET");
            Assert.That(store.Paused, Is.False, "the RESET frame cleared the keepalive's PAUSED");
            Assert.That(reset, Is.True);
            Assert.That(next, Is.True, "an advancing header-only TICK after it is an empty frame again");
            Assert.That(store.Tick, Is.EqualTo(81));
            Assert.That(store.Keepalives, Is.EqualTo(1));
        });
    }

    /// <summary>
    /// Review 3 (a): under ×0.25, a <c>PAUSED</c> keepalive, then the resume as a <c>RESET</c> carrying the held span as <c>PERIOD</c>, then a plain frame
    /// re-announcing the running period: the clock ends at the running period, the held span never entering the map.
    /// </summary>
    [Test]
    public void AResumingResetWithTheHeldSpanThenAReannouncedPeriodEndsAtTheRunningPeriod()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var clock = new Clock(new ClockOptions { TickPeriodMs = 50 });
        var applier = new FrameApplier(store, clock: clock);
        applier.Apply(Frame(1, TickFlags.Reset, periodUs: 200_000), 1000);
        for (uint t = 2; t <= 10; t++)
        {
            applier.Apply(Frame(t, TickFlags.None), 1000 + ((t - 1) * 200));
        }

        applier.Apply(Header(10, TickFlags.Paused), 2810);
        applier.Apply(Frame(11, TickFlags.Reset, periodUs: 5_200_000), 8000);
        var resumed = (clock.IsPaused, clock.TickPeriodMs);
        applier.Apply(Frame(12, TickFlags.None, periodUs: 200_000), 8200);

        Assert.Multiple(() =>
        {
            Assert.That(resumed, Is.EqualTo((false, 200d)), "the held span is no rate");
            Assert.That(clock.TickPeriodMs, Is.EqualTo(200));
            Assert.That(clock.TimeScale, Is.EqualTo(0.25));
            Assert.That(clock.OffsetMs, Is.EqualTo(8000 - (10 * 200)), "the resumed RESET re-anchored the offset; tick 1 maps to 0");
        });
    }

    /// <summary>
    /// Review 3 (b): a reconnect on a kept clock. The old session ran ×0.25; the new session's first frame is a <c>RESET</c> carrying <c>PERIOD</c> =
    /// nominal. Whether its tick is lower (a restarted server) or higher (the same server), <see cref="FrameApplier.BeginSession"/> resets the clock and it
    /// maps the new session at nominal from a fresh anchor.
    /// </summary>
    [TestCase(5u)]
    [TestCase(1_200u)]
    public void AReconnectOnAKeptClockMapsTheNewSessionAtItsFirstPeriod(uint firstTick)
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var clock = new Clock(new ClockOptions { TickPeriodMs = 50 });
        var applier = new FrameApplier(store, clock: clock);
        applier.Apply(Frame(1_000, TickFlags.Reset, periodUs: 200_000), 1000);
        for (uint t = 1_001; t <= 1_010; t++)
        {
            applier.Apply(Frame(t, TickFlags.None), 1000 + ((t - 1_000) * 200));
        }

        applier.BeginSession();
        applier.Apply(Frame(firstTick, TickFlags.Reset, periodUs: 50_000), 9000);
        applier.Apply(Frame(firstTick + 1, TickFlags.None), 9050);

        Assert.Multiple(() =>
        {
            Assert.That(clock.TickPeriodMs, Is.EqualTo(50));
            Assert.That(clock.TimeScale, Is.EqualTo(1));
            Assert.That(clock.LatestTick, Is.EqualTo(firstTick + 1));
            Assert.That(clock.OffsetMs, Is.EqualTo(9000), "a fresh anchor: nothing of the old session's map or offset");
        });
    }

    /// <summary>
    /// Review 3 (c): a stepped frame carrying <c>PAUSED|PERIOD</c> (its wall length), the resume (the held span as <c>PERIOD</c>), then the running period
    /// re-announced: neither wall length enters the map, the clock ends at the running period.
    /// </summary>
    [Test]
    public void APausedPeriodThenTheResumeThenAReannouncedPeriodEndsAtTheRunningPeriod()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var clock = new Clock(new ClockOptions { TickPeriodMs = 50 });
        var applier = new FrameApplier(store, clock: clock);
        applier.Apply(Frame(1, TickFlags.Reset, periodUs: 100_000), 1000);
        for (uint t = 2; t <= 10; t++)
        {
            applier.Apply(Frame(t, TickFlags.None), 1000 + ((t - 1) * 100));
        }

        applier.Apply(Frame(11, TickFlags.Paused, periodUs: 2_000_000), 3900);
        var stepped = (clock.IsPaused, clock.TickPeriodMs);
        applier.Apply(Frame(12, TickFlags.None, periodUs: 4_000_000), 7900);
        applier.Apply(Frame(13, TickFlags.None, periodUs: 100_000), 8000);

        Assert.Multiple(() =>
        {
            Assert.That(stepped, Is.EqualTo((true, 100d)));
            Assert.That(clock.IsPaused, Is.False);
            Assert.That(clock.TickPeriodMs, Is.EqualTo(100));
            Assert.That(clock.TimeScale, Is.EqualTo(0.5));
        });
    }

    /// <summary>
    /// A <c>RATE_LIMITED</c> run across the seq wrap, (65534, 1) … (2, 8), holding a per-seq rejection and a <c>PAUSED</c> run inside it: the decoder keeps
    /// every record, in wire order, for the reader to apply the precedence (per-seq, then <c>PAUSED</c>, then <c>RATE_LIMITED</c>) — the mixed block the
    /// golden acks-rate-limited-run (a bare run) does not carry.
    /// </summary>
    [Test]
    public void ARateLimitedRunAcrossTheWrapDecodesInWireOrder()
    {
        byte[] message =
        [
            0x02, 0x05, 0x00, 0x00, 0x00, 0x00, // TICK 5
            0x07, 0x10, 0x05, // ACKS, 16 bytes, 5 records
            0xFE, 0xFF, 0x01, // 65 534 RATE_LIMITED
            0xFF, 0xFF, 0x02, // 65 535 REJECTED
            0x00, 0x00, 0x06, // 0 PAUSED
            0x01, 0x00, 0x07, // 1 PAUSED_THROUGH
            0x02, 0x00, 0x08, // 2 RATE_LIMITED_THROUGH
        ];
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        new FrameApplier(store).Apply(message);

        Assert.That(store.Acks, Is.EqualTo(new (ushort, byte)[]
        {
            (65534, AckReasons.RateLimited), (65535, AckReasons.Rejected), (0, AckReasons.Paused), (1, AckReasons.PausedThrough),
            (2, AckReasons.RateLimitedThrough),
        }));
        Assert.That(AckReasons.RateLimitedThrough, Is.EqualTo(8));
    }

    /// <summary>
    /// Review 4: a reconnect while the server is held. The new session gets WELCOME and a <c>PAUSED</c> keepalive and no frame until a step or resume, so
    /// the kept clock must not be reset at <see cref="FrameApplier.BeginSession"/>: render time stays frozen at the old newest tick. The session's first
    /// frame resets it and maps the new session fresh.
    /// </summary>
    [Test]
    public void AReconnectWhileHeldKeepsTheFrozenRenderUntilTheFirstFrame()
    {
        var store = TestFrames.InKitchen(new WorldStore(Plan));
        var clock = new Clock(new ClockOptions { TickPeriodMs = 50 });
        var applier = new FrameApplier(store, clock: clock);
        for (uint t = 1; t <= 40; t++)
        {
            applier.Apply(Frame(t, t == 1 ? TickFlags.Reset : TickFlags.None), t * 50);
        }

        applier.Apply(Header(40, TickFlags.Paused), 2010);
        for (var now = 2010.0; now < 3000; now += 16)
        {
            clock.Update(now);
        }

        var frozen = clock.RenderTick;
        applier.BeginSession();
        applier.Apply(Header(40, TickFlags.Paused), 5000);
        for (var now = 5000.0; now < 6000; now += 16)
        {
            clock.Update(now);
        }

        var afterKeepalive = (clock.RenderTick, clock.LatestTick, clock.IsPaused);
        applier.Apply(Frame(41, TickFlags.Reset | TickFlags.Paused, periodUs: 50_000), 7000);
        clock.Update(7000);

        Assert.Multiple(() =>
        {
            Assert.That(frozen, Is.EqualTo(40));
            Assert.That(afterKeepalive, Is.EqualTo((40L, 40L, true)), "render time stays frozen at the old newest tick");
            Assert.That(clock.LatestTick, Is.EqualTo(41), "the first frame maps the new session");
            Assert.That(clock.RenderTick, Is.EqualTo(41), "paused, a fresh clock renders the newest frame");
            Assert.That(clock.SubTickPhase(7000), Is.NaN, "a fresh map: no offset sample from the paused frame");
        });
    }

    private static byte[] Header(uint tick, TickFlags flags, uint periodUs = 0)
    {
        var buffer = new byte[16];
        var w = new WireWriter(buffer);
        TickWriter.WriteHeader(ref w, tick, flags, periodUs);
        return w.Written.ToArray();
    }

    // The tick sits right after the message type (03 § 3); rewriting it in place keeps the measured loop free of allocation.
    private static byte[] Retick(byte[] frame, uint tick)
    {
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(1), tick);
        return frame;
    }

    private static uint[] Range(uint first, int count)
    {
        var ids = new uint[count];
        for (var i = 0; i < count; i++)
        {
            ids[i] = first + (uint)i;
        }

        return ids;
    }

    private static (MessagePlan, RecordValues) Ping(uint from) =>
        (Plan.EventByName("Ping"), new RecordValues { ["from"] = FieldValue.Of(from), ["path"] = FieldValue.Of(0, 0), ["loud"] = FieldValue.Of(0) });

    // Events, when given, travel before the ENTITIES block, so every test using them also exercises the apply order.
    private static byte[] Frame(
        uint tick,
        TickFlags flags,
        uint[] enters = null,
        uint[] states = null,
        uint[] leaves = null,
        (MessagePlan, RecordValues)[] events = null,
        uint periodUs = 0)
    {
        var buffer = new byte[1 << 20];
        var w = new WireWriter(buffer);
        TickWriter.WriteHeader(ref w, tick, flags, periodUs);
        if (events != null)
        {
            TickWriter.WriteEvents(ref w, events, TestFrames.Kitchen);
        }

        var enterRecords = Array.ConvertAll(enters ?? [], id => new EnterRecord
        {
            NetId = id, Position = [id % 100, -(double)(id % 100)], Values = Values(1, 0.5, -2),
        });
        var stateRecords = Array.ConvertAll(states ?? [], id => new StateRecord { NetId = id, GroupMask = 1, Values = Values(1, tick, (int)tick) });
        TickWriter.WriteEntities(ref w, tick, Beacon, enterRecords, [], stateRecords, leaves ?? [], TestFrames.Kitchen);
        return w.Written.ToArray();
    }

    private sealed class ResolvingHandler(WorldStore store) : IEventHandler
    {
        public int Resolved { get; private set; }

        public void Event(MessagePlan type)
        {
        }

        public void Number(FieldPlan field, scoped ReadOnlySpan<double> components)
        {
            if (field.Name == "from" && store.TryLocate((uint)components[0], out _, out _))
            {
                Resolved++;
            }
        }

        public void Integer64(FieldPlan field, scoped ReadOnlySpan<ulong> components)
        {
        }

        public void Text(FieldPlan field, scoped ReadOnlySpan<byte> utf8)
        {
        }

        public void Bytes(FieldPlan field, scoped ReadOnlySpan<byte> bytes)
        {
        }

        public void List(FieldPlan field, int count, scoped ReadOnlySpan<double> components)
        {
        }
    }

    private static RecordValues Values(double channel, double strength, double drift) => new()
    {
        ["channel"] = FieldValue.Of(channel), ["strength"] = FieldValue.Of(strength), ["drift"] = FieldValue.Of(drift),
    };
}
