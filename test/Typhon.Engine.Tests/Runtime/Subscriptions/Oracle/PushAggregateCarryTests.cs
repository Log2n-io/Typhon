using System;
using System.Numerics;
using NUnit.Framework;
using Typhon.Engine.Internals;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests.Runtime.Subscriptions.Oracle;

/// <summary>
/// An <c>AGG</c> past its share of the frame is carried over the session's next frames (09 § 8, #1738): the first frame commits the aggregate with the rows
/// that fit, the rest are owed and go, with their current counts, in the frames that follow — never an oversize frame rebuilt every tick until the session is
/// closed as lagging.
/// </summary>
/// <remarks>
/// The world: one creature in each of 64 × 64 tiles of 64 m, outside a 72 m sphere at the origin, so the frames carry the aggregate alone. A RESET of it
/// encodes to 8 342 B: past an 8 KiB frame, within a 16 KiB one.
/// </remarks>
[TestFixture]
[NonParallelizable]
sealed class PushAggregateCarryTests : TestBase<PushAggregateCarryTests>
{
    private const int Side = 64;
    private const float TileM = 64f;
    private const float Origin = -6048f;
    private const string Profile = "map";

    private static ProjBounds At(float x, float y) => new() { Bounds = new AABB2F { MinX = x, MinY = y, MaxX = x, MaxY = y }, Speed = 1f };

    private static (float X, float Y) TileCentre(int i) => (Origin + (i % Side * TileM), Origin + (i / Side * TileM));

    private FrameHarness Create(string name, int frameBytes, double radiusM = 0, bool budgetOff = false, long framePool = 16L << 20)
    {
        var e = ProjectionTestSchema.SetupEngine(ServiceProvider);
        void Declare(SubscriptionsRegistry subs)
        {
            ProjectionTestSchema.DeclareCreature(subs);
            subs.Profile(Profile, p =>
            {
                p.Sphere(72).Of<ProjCreature>();
                p.Aggregate(64, 1, radiusM).Of<ProjCreature>();
            });
        }

        var h = FrameHarness.Create(e, Declare, name, new SubscriptionsOptions
        {
            IngressBytesPerSecond = TestIngress.Budget, MaxSessions = 8, ReplicationCellM = 32, FrameBytes = frameBytes,
            StatePoolBudgetBytes = 128L << 20, FramePoolBudgetBytes = framePool, FrameBudgetOffForTest = budgetOff, CheckFrameMeterForTest = true,
        });
        h.RunFence = h.RunIngress = true;
        return h;
    }

    private static void SpawnGrid(FrameHarness h, int count = Side * Side)
    {
        using var tx = h.Engine.CreateQuickTransaction();
        for (var i = 0; i < count; i++)
        {
            var (x, y) = TileCentre(i);
            var b = At(x, y);
            tx.Spawn<ProjCreature>(ProjCreature.Bounds.Set(in b));
        }

        tx.Commit();
    }

    private static void Spawn(FrameHarness h, float x, float y)
    {
        using var tx = h.Engine.CreateQuickTransaction();
        var b = At(x, y);
        tx.Spawn<ProjCreature>(ProjCreature.Bounds.Set(in b));
        tx.Commit();
    }

    private static void MoveAll(FrameHarness h, float dx)
    {
        using var tx = h.Engine.CreateQuickTransaction();
        var accessor = tx.For<ProjCreature>();
        foreach (var cluster in accessor.GetClusterEnumerator())
        {
            var occupancy = cluster.OccupancyBits;
            while (occupancy != 0)
            {
                var slot = BitOperations.TrailingZeroCount(occupancy);
                occupancy &= occupancy - 1;
                var b = cluster.GetReadOnly(ProjCreature.Bounds, slot).Bounds;
                cluster.WriteSpatial(ProjCreature.Bounds, slot, At(b.MinX + dx, b.MinY));
            }
        }

        tx.Commit();
    }

    private static SessionId Open(FrameHarness h)
    {
        var s = h.OpenSessions(1, Profile)[0];
        h.Sessions.SetViewpoint(s, new Vector3D(0, 0, 0));
        return s;
    }

    /// <summary>One tick: frames assembled, delivered, the session's PING kept current. False once the session is closed.</summary>
    private static bool Step(FrameHarness h, SessionId s, long tick)
    {
        h.RunTick(tick);
        if (!h.Sessions.IsOpen(s))
        {
            return false;
        }

        h.Deliver(s);
        h.Assembler.SendStateOf(s.Slot).NotePing(h.Assembler.PolicyClockUs);
        return true;
    }

    /// <summary>The tiles whose count the client holds differently from the server's, among those <paramref name="where"/> accepts (all by default).</summary>
    private static int Mismatches(FrameHarness h, SessionId s, Func<AggregateCounts, uint, bool> where = null)
    {
        var server = h.Subscriptions.Push.Aggregates[0];
        var client = h.Replica(s).Store.Aggregates[server.GridIdx];
        var plan = h.PlanIndex(nameof(ProjCreature));
        var column = server.Columns[plan];
        var wrong = 0;
        for (var r = 0; r < server.Rows; r++)
        {
            var tile = server.Tiles[r];
            if (where != null && !where(server, tile))
            {
                continue;
            }

            var got = client.Counts.Length == 0 ? 0 : (int)client.Counts[((int)tile * client.ArchetypeCount) + column];
            wrong += got != server.CountAt(tile, plan) ? 1 : 0;
        }

        return wrong;
    }

    private static long ClientSum(FrameHarness h, SessionId s)
    {
        long sum = 0;
        foreach (var c in h.Replica(s).Store.Aggregates[0].Counts)
        {
            sum += c;
        }

        return sum;
    }

    private static void AssertWithinLimit(FrameHarness h, int frameBytes) =>
        Assert.Multiple(() =>
        {
            Assert.That(h.Assembler.SkipsBy(FrameSkipCause.Oversize), Is.Zero, "no frame was refused as oversize");
            Assert.That(h.Assembler.SessionsClosedLagging, Is.Zero, "no session was closed as lagging");
            Assert.That(h.LargestFrame, Is.LessThanOrEqualTo(frameBytes), "every frame within the session's limit");
        });

    /// <summary>
    /// The issue's case: a map aggregate larger than an 8 KiB frame reaches a joining session over two frames, its first a RESET; within a 16 KiB frame it
    /// still arrives in one — the AGG takes the room the entities left, not only its share.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-24")]
    public void AMapAggregateLargerThanTheFrameReachesAJoiningSessionOverFrames([Values(8192, 16384)] int frameBytes)
    {
        using var h = Create(nameof(AMapAggregateLargerThanTheFrameReachesAJoiningSessionOverFrames) + frameBytes, frameBytes);
        SpawnGrid(h);
        var s = Open(h);
        var fullAt = -1;
        for (var t = 1; t <= 10; t++)
        {
            Assert.That(Step(h, s, t), Is.True, $"the session is open at tick {t}");
            if (fullAt < 0 && ClientSum(h, s) == Side * Side)
            {
                fullAt = t;
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(h.Subscriptions.Push.Aggregates[0].Rows, Is.EqualTo(Side * Side));
            Assert.That(fullAt, Is.EqualTo(frameBytes == 8192 ? 2 : 1), "the ticks the whole aggregate took to arrive");
            Assert.That(h.Assembler.AggregatesCarried, frameBytes == 8192 ? Is.Positive : Is.Zero, "an AGG was carried exactly when it had to be");
            Assert.That(Mismatches(h, s), Is.Zero);
            Assert.That(h.Assembler.AggregateOwedOf(s), Is.Zero, "nothing still owed");
        });
        AssertWithinLimit(h, frameBytes);
    }

    /// <summary>
    /// The mutant: with the frame budget off — no AGG share, every row in one block — the same join is refused as oversize every tick and the session is
    /// closed as lagging, having received nothing. It also turns the entity fit off, so it shows the join needs a budget; that the carry is what serves it
    /// is pinned by the case above (two frames, a carry counted) and by the mutants of 09 § 8's "Built (#1738)".
    /// </summary>
    [Test]
    [RuleMutant("SUB-24")]
    public void Mutant_WithoutTheAggregateBudgetAJoinStalls()
    {
        using var h = Create(nameof(Mutant_WithoutTheAggregateBudgetAJoinStalls), 8192, budgetOff: true);
        SpawnGrid(h);
        var s = Open(h);
        var t = 1;
        while (t <= 80 && Step(h, s, t))
        {
            t++;
        }

        Assert.Multiple(() =>
        {
            Assert.That(h.Assembler.SkipsBy(FrameSkipCause.Oversize), Is.Positive);
            Assert.That(h.Assembler.SessionsClosedLagging, Is.EqualTo(1));
        });
    }

    /// <summary>
    /// A delta larger than the frame is carried too: every creature moves one tile in one tick, which stamps every tile, and the delta that follows goes over
    /// several frames, after which the client holds the server's counts.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-24")]
    public void AnAggregateDeltaLargerThanTheFrameIsCarriedOverFrames()
    {
        using var h = Create(nameof(AnAggregateDeltaLargerThanTheFrameIsCarriedOverFrames), 8192);
        SpawnGrid(h);
        var s = Open(h);
        long t = 1;
        for (; t <= 5; t++)
        {
            Assert.That(Step(h, s, t), Is.True);
        }

        var carriedAtJoin = h.Assembler.AggregatesCarried;
        MoveAll(h, TileM);
        for (; t <= 40; t++)
        {
            Assert.That(Step(h, s, t), Is.True, $"the session is open at tick {t}");
        }

        Assert.Multiple(() =>
        {
            Assert.That(h.Assembler.AggregatesCarried, Is.GreaterThan(carriedAtJoin), "the delta was carried");
            Assert.That(Mismatches(h, s), Is.Zero);
            Assert.That(ClientSum(h, s), Is.EqualTo(Side * Side));
        });
        AssertWithinLimit(h, 8192);
    }

    /// <summary>
    /// A tile that changes while an AGG is carried reaches the client with the next AGG, whether it was already sent or still owed: the carried AGG keeps
    /// the tick of its first frame as the next one's base, never a later frame's.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-24")]
    public void TilesChangedDuringADrainArriveWithTheNextDelta()
    {
        using var h = Create(nameof(TilesChangedDuringADrainArriveWithTheNextDelta), 8192);
        SpawnGrid(h);
        var s = Open(h);
        Assert.That(Step(h, s, 1), Is.True);
        Assert.That(h.Assembler.AggregateOwedOf(s), Is.Positive, "the join is carried: the case runs mid-drain");

        // The lowest tile went with the first frame; the highest is still owed.
        var (x0, y0) = TileCentre(0);
        var (x1, y1) = TileCentre((Side * Side) - 1);
        Spawn(h, x0, y0);
        Spawn(h, x1, y1);
        for (var t = 2; t <= 30; t++)
        {
            Assert.That(Step(h, s, t), Is.True);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Mismatches(h, s), Is.Zero);
            Assert.That(ClientSum(h, s), Is.EqualTo((Side * Side) + 2));
        });
        AssertWithinLimit(h, 8192);
    }

    /// <summary>
    /// A carried frame refused after it was encoded — the frame pool short — is replayed, not lost: the owed rows move only with a published frame (SUB-03).
    /// The pool's budget holds one slab of 512 B blocks (65 664 B) and no slab of 8 KiB ones: the session's first frame goes at a 512 B limit, its second
    /// at 8 KiB, which encodes a carry of about 8 KB the pool refuses, and the rest at 512 B again. The first frame is still on its way to the link when the
    /// second is refused: sent, its 512 B block would go back and its slab give way to the 8 KiB class (#1767).
    /// </summary>
    [Test]
    [VerifiesRule("SUB-03")]
    public void ASkippedFrameReplaysTheAggregateChunk()
    {
        using var h = Create(nameof(ASkippedFrameReplaysTheAggregateChunk), 8192, framePool: 70_000);
        SpawnGrid(h);
        var s = Open(h);
        h.Sessions.SetFrameBytesForTest(s, 512);
        h.RunTick(1);
        Assert.That(h.Assembler.AggregateOwedOf(s), Is.Positive, "mid-drain");

        h.Sessions.SetFrameBytesForTest(s, 8192);
        Assert.That(Step(h, s, 2), Is.True);
        Assert.That(h.Assembler.SkipsBy(FrameSkipCause.PoolRefused), Is.Positive, "the carry was refused after it was encoded");

        h.Sessions.SetFrameBytesForTest(s, 512);
        for (var t = 3; t <= 60; t++)
        {
            Assert.That(Step(h, s, t), Is.True);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Mismatches(h, s), Is.Zero);
            Assert.That(ClientSum(h, s), Is.EqualTo(Side * Side));
        });
    }

    /// <summary>
    /// A session whose frames move to another size class is not refused for good while its other send slot holds the last block lent of the class it left
    /// (#1767). The budget holds one slab of 8 KiB blocks or one of 512 B ones, never both: the first frame goes at 8 KiB, the rest at 512 B. The refused
    /// frame rolled the sequence back, so the slot claimed every tick was the empty one and the 8 KiB block was never given back: every later frame was
    /// refused, the aggregate never finished.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-40")]
    public void FramesThatChangeSizeClassAreNotRefusedForGood()
    {
        using var h = Create(nameof(FramesThatChangeSizeClassAreNotRefusedForGood), 8192, framePool: 70_000);
        SpawnGrid(h);
        var s = Open(h);
        Assert.That(Step(h, s, 1), Is.True);
        Assert.That(h.Assembler.Pool.BlocksInClass(2), Is.Positive, "the premise: the first frame took an 8 KiB block");

        h.Sessions.SetFrameBytesForTest(s, 512);
        for (var t = 2; t <= 60; t++)
        {
            Assert.That(Step(h, s, t), Is.True);
        }

        Assert.Multiple(() =>
        {
            Assert.That(h.Assembler.SkipsBy(FrameSkipCause.PoolRefused), Is.Zero, "a frame was refused a block");
            Assert.That(h.Assembler.Pool.BlocksInClass(2), Is.Zero, "the idle 8 KiB slab gave way to the 512 B class");
            Assert.That(Mismatches(h, s), Is.Zero);
            Assert.That(ClientSum(h, s), Is.EqualTo(Side * Side));
        });
    }

    /// <summary>
    /// A RESET during a carry — the session's visibility changes — replaces what was owed: the new AGG starts over with a RESET of its own, and tiles emptied
    /// meanwhile are not left with their old counts on the client.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-24")]
    public void AResetDuringADrainRestartsTheAggregate()
    {
        using var h = Create(nameof(AResetDuringADrainRestartsTheAggregate), 8192);
        SpawnGrid(h);
        var s = Open(h);
        Assert.That(Step(h, s, 1), Is.True);
        Assert.That(h.Assembler.AggregateOwedOf(s), Is.Positive, "mid-drain");

        // Empty the top rows of the grid — owed tiles — and change the visibility mask, which makes the next frame a RESET.
        using (var tx = h.Engine.CreateQuickTransaction())
        {
            var doomed = new System.Collections.Generic.List<EntityId>();
            var accessor = tx.For<ProjCreature>();
            foreach (var cluster in accessor.GetClusterEnumerator())
            {
                var occupancy = cluster.OccupancyBits;
                while (occupancy != 0)
                {
                    var slot = BitOperations.TrailingZeroCount(occupancy);
                    occupancy &= occupancy - 1;
                    if (cluster.GetReadOnly(ProjCreature.Bounds, slot).Bounds.MinY > Origin + ((Side - 4) * TileM) - 1)
                    {
                        doomed.Add(cluster.GetEntityId(slot));
                    }
                }
            }

            foreach (var id in doomed)
            {
                tx.Destroy(id);
            }

            tx.Commit();
        }

        Assert.That(h.Sessions.SetVisibility(s, h.Sessions.VisibilityOf(s) ^ 0x2u), Is.True);
        for (var t = 2; t <= 30; t++)
        {
            Assert.That(Step(h, s, t), Is.True);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Mismatches(h, s), Is.Zero);
            Assert.That(ClientSum(h, s), Is.EqualTo(Side * (Side - 4)));
        });
        AssertWithinLimit(h, 8192);
    }

    /// <summary>
    /// An aggregate with a radius whose anchor walks while it is carried converges on the tiles of the new radius: an owed row is sent even when it left the
    /// radius, and "newly covers" is measured against the anchor the carried AGG was selected at — a tile that entered the radius during the carry goes with
    /// the next AGG, never lost. The walk stays under a cell a tick: a jump past it is a teleport, a RESET, which would resend everything.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-24")]
    public void ARadiusAggregateWhoseAnchorMovesDuringADrainConverges()
    {
        const double radius = 1800;
        using var h = Create(nameof(ARadiusAggregateWhoseAnchorMovesDuringADrainConverges), 2048, radiusM: radius);
        SpawnGrid(h);

        var centre = Origin + (Side / 2 * TileM);
        var s = h.OpenSessions(1, Profile)[0];
        var x = (double)centre;
        h.Sessions.SetViewpoint(s, new Vector3D(x, centre, 0));
        Assert.That(Step(h, s, 1), Is.True);
        Assert.That(h.Assembler.AggregateOwedOf(s), Is.Positive, "mid-drain");

        var walked = 0;
        for (var t = 2; t <= 60; t++)
        {
            if (h.Assembler.AggregateOwedOf(s) > 0)
            {
                x += 25;
                walked++;
                h.Sessions.SetViewpoint(s, new Vector3D(x, centre, 0));
            }

            Assert.That(Step(h, s, t), Is.True);
        }

        Assert.That(walked, Is.GreaterThanOrEqualTo(2), "the anchor walked during the carry");
        var anchor = h.Subscriptions.Push.PendingAnchorOf(s);

        var inRadius = 0;
        Assert.Multiple(() =>
        {
            Assert.That(Mismatches(h, s, (grid, tile) =>
            {
                var meets = grid.Meets(tile, anchor.X, anchor.Y, anchor.Z, radius);
                inRadius += meets ? 1 : 0;
                return meets;
            }), Is.Zero, "every tile meeting the current radius holds the server's count");
            Assert.That(inRadius, Is.GreaterThan(1000), "the radius covers a carried AGG's worth of tiles");
        });
        AssertWithinLimit(h, 2048);
    }

    /// <summary>
    /// A session closed while its AGG is carried leaves nothing to the next session of its slot: that one starts with a RESET of its own and receives the
    /// whole aggregate, not the old session's remainder.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-24")]
    public void ASlotReusedDuringADrainStartsWithAFreshReset()
    {
        using var h = Create(nameof(ASlotReusedDuringADrainStartsWithAFreshReset), 8192);
        SpawnGrid(h);
        var first = Open(h);
        Assert.That(Step(h, first, 1), Is.True);
        Assert.That(h.Assembler.AggregateOwedOf(first), Is.Positive, "mid-drain");
        h.Sessions.Close(first, SessionCloseReason.ClientLeft, 1000);
        h.RunTick(2);

        var second = Open(h);
        Assert.That(second.Slot, Is.EqualTo(first.Slot), "the slot is reused");
        for (var t = 3; t <= 12; t++)
        {
            Assert.That(Step(h, second, t), Is.True);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Mismatches(h, second), Is.Zero);
            Assert.That(ClientSum(h, second), Is.EqualTo(Side * Side));
        });
        AssertWithinLimit(h, 8192);
    }

    /// <summary>
    /// An AGG reserves what it encodes to, not five times it: a 1 200-tile aggregate (about 2.4 KB) arriving with twenty creatures entering the near view
    /// leaves them the rest of an 8 KiB frame, so the first frame carries every one. The five-fold bound (12 KB here) left the fit a negative target, and
    /// every enter but one was owed.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-36")]
    public void AnAggregateReservesItsEncodingNotFiveTimesIt()
    {
        using var h = Create(nameof(AnAggregateReservesItsEncodingNotFiveTimesIt), 8192);
        SpawnGrid(h, 1200);
        using (var tx = h.Engine.CreateQuickTransaction())
        {
            for (var i = 0; i < 20; i++)
            {
                var b = At(-40 + (i % 5 * 20), -40 + (i / 5 * 20));
                tx.Spawn<ProjCreature>(ProjCreature.Bounds.Set(in b));
            }

            tx.Commit();
        }

        var s = Open(h);
        Assert.That(Step(h, s, 1), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(h.Replica(s).NetIds(h.PlanIndex(nameof(ProjCreature))), Has.Length.EqualTo(20), "every near creature in the first frame");
            Assert.That(h.Assembler.FramesOwing, Is.Zero, "nothing owed");
        });

        for (var t = 2; t <= 3; t++)
        {
            Assert.That(Step(h, s, t), Is.True);
        }

        Assert.That(ClientSum(h, s), Is.EqualTo(1220), "and the whole aggregate");
        AssertWithinLimit(h, 8192);
    }
}
