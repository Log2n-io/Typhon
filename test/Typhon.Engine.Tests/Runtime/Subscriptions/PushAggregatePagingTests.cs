using NUnit.Framework;
using Typhon.Engine.Internals;
using Typhon.Engine.Tests.Runtime.Subscriptions.Oracle;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests.Runtime.Subscriptions;

/// <summary>
/// An aggregate larger than its share of a frame is carried as a pass over several frames (#1738), and an aggregate refresh with nothing to say looks at no
/// row (#1760).
/// </summary>
[TestFixture]
[NonParallelizable]
sealed class PushAggregatePagingTests : TestBase<PushAggregatePagingTests>
{
    private const int Tiles = 4096;

    /// <summary>
    /// The issue's workload: a whole-map aggregate of 4 096 occupied tiles, about 8.3 KB encoded, beside a 72 m sphere that holds none of them. Under an
    /// 8 KiB frame the RESET aggregate alone outgrew the frame, every frame was refused as oversize and the session closed lagging without ever having
    /// joined. Now the aggregate takes a quarter of each frame, the session stays open, no frame is refused, and the client ends up with every count.
    /// </summary>
    /// <param name="frameBytes">The frame limit: below the whole aggregate, and twice it.</param>
    [Test]
    [VerifiesRule("SUB-36")]
    [Property("CacheSize", 128 * 1024 * 1024)]
    public void AnAggregateLargerThanItsShareOfAFrameJoinsOverSeveralFrames([Values(8192, 16384)] int frameBytes)
    {
        using var h = Create(frameBytes, "join-" + frameBytes, out _);
        SpawnGrid(h.Engine);
        var s = h.OpenSessions(1, "map")[0];
        h.Sessions.SetViewpoint(s, new Vector3D(0, 0, 0));
        var fullAt = -1;
        for (var t = 1; t <= 80 && fullAt < 0; t++)
        {
            Step(h, s, t);
            if (ClientSum(h, s) == Tiles)
            {
                fullAt = t;
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(h.Sessions.IsOpen(s), Is.True, "the session closed");
            Assert.That(h.Assembler.SkipsBy(FrameSkipCause.Oversize), Is.Zero, "a frame was refused for its size");
            Assert.That(fullAt, Is.Positive, "the client never received every count");
            Assert.That(h.Assembler.AggregatePages, Is.Positive, "the aggregate fitted one frame: the case did not run");
            AssertClientIsServer(h, s);
        });
    }

    /// <summary>
    /// Rows that change while a pass is under way reach the client: a tile the pass already sent gains entities, and a tile it has not reached yet loses its
    /// own. Once the pass ends and the next AGG is due, the client's counts are the server's, tile for tile.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-36")]
    [Property("CacheSize", 128 * 1024 * 1024)]
    public void RowsThatChangeWhileAPassIsUnderWayArriveAfterIt()
    {
        using var h = Create(8192, "midpass", out _);
        var ids = SpawnGrid(h.Engine);
        var s = h.OpenSessions(1, "map")[0];
        h.Sessions.SetViewpoint(s, new Vector3D(0, 0, 0));
        Step(h, s, 1);
        Assert.That(h.Assembler.AggregatePages, Is.Positive, "the first page carried the whole aggregate: the case did not run");
        Assert.That(ClientSum(h, s), Is.InRange(1, Tiles - 1), "the first page is part of the aggregate");

        // A tile of the first page (the lowest tiles go first) gains two entities; the last tile, which no page has reached, loses its one.
        using (var tx = h.Engine.CreateQuickTransaction())
        {
            for (var k = 0; k < 2; k++)
            {
                var b = BoundsAt(0);
                tx.Spawn<ProjCreature>(ProjCreature.Bounds.Set(in b));
            }

            tx.Destroy(ids[Tiles - 1]);
            tx.Commit();
        }

        for (var t = 2; t <= 80; t++)
        {
            Step(h, s, t);
        }

        Assert.Multiple(() =>
        {
            Assert.That(h.Sessions.IsOpen(s), Is.True, "the session closed");
            Assert.That(h.Assembler.SkipsBy(FrameSkipCause.Oversize), Is.Zero, "a frame was refused for its size");
            Assert.That(ClientSum(h, s), Is.EqualTo(Tiles + 1), "the client's total is not the server's");
            AssertClientIsServer(h, s);
        });
    }

    /// <summary>
    /// The issue's idle workload (#1760): 4 096 tiles once occupied, every entity destroyed, the counts all zero. Once the session has the zeros, an AGG due
    /// with no row changed and the observer where it was looks at no row; a spawn afterwards is selected and reaches the client.
    /// </summary>
    /// <param name="radiusM">The aggregate's radius around the viewpoint: 0 for the whole map.</param>
    [Test]
    [VerifiesRule("SUB-24")]
    [Property("CacheSize", 128 * 1024 * 1024)]
    public void AnIdleAggregateLooksAtNoRow([Values(0, 2000)] int radiusM)
    {
        using var h = Create(256 * 1024, "idle-" + radiusM, out _, radiusM);
        var ids = SpawnGrid(h.Engine);
        var s = h.OpenSessions(1, "map")[0];
        h.Sessions.SetViewpoint(s, new Vector3D(0, 0, 0));
        var t = 1;
        for (; t <= 5; t++)
        {
            Step(h, s, t);
        }

        using (var tx = h.Engine.CreateQuickTransaction())
        {
            foreach (var id in ids)
            {
                tx.Destroy(id);
            }

            tx.Commit();
        }

        // Every AGG of the settle window: the zeros go out, then nothing changes.
        for (var end = t + 30; t < end; t++)
        {
            Step(h, s, t);
        }

        Assert.That(h.Subscriptions.Push.Aggregates[0].Rows, Is.EqualTo(Tiles), "the rows of the destroyed entities are kept");
        Assert.That(ClientSum(h, s), Is.Zero, "the client did not receive the zeros");
        var scanned = h.Assembler.AggregateRowsScanned;
        for (var end = t + 30; t < end; t++)
        {
            Step(h, s, t);
        }

        Assert.That(h.Assembler.AggregateRowsScanned - scanned, Is.Zero, "an idle AGG looked at the rows");

        using (var tx = h.Engine.CreateQuickTransaction())
        {
            // Within both aggregates' reach — 700 m from the viewpoint — and outside the sphere's 72 m.
            var b = new ProjBounds { Bounds = new AABB2F { MinX = -500, MinY = -500, MaxX = -500, MaxY = -500 }, Speed = 1f };
            tx.Spawn<ProjCreature>(ProjCreature.Bounds.Set(in b));
            tx.Commit();
        }

        for (var end = t + 30; t < end; t++)
        {
            Step(h, s, t);
        }

        Assert.Multiple(() =>
        {
            Assert.That(h.Assembler.AggregateRowsScanned - scanned, Is.Positive, "the AGG after a change looked at no row");
            Assert.That(ClientSum(h, s), Is.EqualTo(1), "the spawn after the idle stretch did not reach the client");
            AssertClientIsServer(h, s);
        });
    }

    /// <summary>
    /// ClientRegion sessions (#1760), budgeted so each one's aggregate region is its hull less the cells its near tier holds: after churn and a quiet stretch
    /// their AGGs look at no row while neither the counts nor the regions change, and every client's aggregate region still holds the server's counts.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-24")]
    public void AnIdleRegionAggregateLooksAtNoRow()
    {
        using var oracle = OracleHarness.Create(ProjectionTestSchema.SetupEngine(ServiceProvider), seed: 7690, [0, 0], nameof(PushAggregatePagingTests),
            replicationCellM: 250, regionEdgeM: 6000, nearBudget: 12, aggregateCells: 2);
        for (var i = 0; i < 40; i++)
        {
            oracle.Step();
        }

        oracle.Quiesce();
        oracle.Quiesce();
        var scanned = oracle.Assembler.AggregateRowsScanned;
        oracle.Quiesce();
        Assert.That(oracle.Assembler.AggregateRowsScanned - scanned, Is.Zero, "an idle region AGG looked at the rows");

        var push = oracle.Push;
        var grid = push.Aggregates[0];
        var creature = oracle.Frames.PlanIndex(nameof(ProjCreature));
        long aggregated = 0;
        foreach (var session in oracle.Sessions)
        {
            aggregated += RegionAggregateCheck.Assert(push, session, oracle.Frames.Subscriptions.Ingress.RowOf(session).Region, grid,
                oracle.Frames.Replica(session).Store.Aggregates[grid.GridIdx], creature, deep: false, $"session {session.Value}");
        }

        Assert.That(aggregated, Is.GreaterThan(0), "the aggregate regions counted nothing: the case did not run");
    }

    private FrameHarness Create(int frameBytes, string name, out DatabaseEngine engine, int radiusM = 0)
    {
        engine = ProjectionTestSchema.SetupEngine(ServiceProvider);
        void Declare(SubscriptionsRegistry subs)
        {
            ProjectionTestSchema.DeclareCreature(subs);
            subs.Profile("map", p =>
            {
                p.Sphere(72).Of<ProjCreature>();
                p.Aggregate(64, 1, radiusM).Of<ProjCreature>();
            });
        }

        var h = FrameHarness.Create(engine, Declare, nameof(PushAggregatePagingTests) + name, new SubscriptionsOptions
        {
            IngressBytesPerSecond = TestIngress.Budget, MaxSessions = 8, ReplicationCellM = 32, FrameBytes = frameBytes, StatePoolBudgetBytes = 128L << 20,
            FramePoolBudgetBytes = 16L << 20,
        });
        h.RunFence = h.RunIngress = true;
        return h;
    }

    // One entity in each of 64 × 64 tiles of 64 m, all outside the sphere's 72 m around the origin.
    private static ProjBounds BoundsAt(int i)
    {
        var x = -6048 + ((i % 64) * 64f);
        var y = -6048 + ((i / 64) * 64f);
        return new ProjBounds { Bounds = new AABB2F { MinX = x, MinY = y, MaxX = x, MaxY = y }, Speed = 1f };
    }

    private static EntityId[] SpawnGrid(DatabaseEngine engine)
    {
        var ids = new EntityId[Tiles];
        using var tx = engine.CreateQuickTransaction();
        for (var i = 0; i < Tiles; i++)
        {
            var b = BoundsAt(i);
            ids[i] = tx.Spawn<ProjCreature>(ProjCreature.Bounds.Set(in b));
        }

        tx.Commit();
        return ids;
    }

    private static void Step(FrameHarness h, SessionId s, int t)
    {
        h.RunTick(t);
        if (h.Sessions.IsOpen(s))
        {
            h.Deliver(s);
            h.Assembler.SendStateOf(s.Slot).NotePing(h.Assembler.PolicyClockUs);
        }
    }

    private static long ClientSum(FrameHarness h, SessionId s)
    {
        var sum = 0L;
        foreach (var c in h.Replica(s).Store.Aggregates[0].Counts)
        {
            sum += c;
        }

        return sum;
    }

    private static void AssertClientIsServer(FrameHarness h, SessionId s)
    {
        var server = h.Subscriptions.Push.Aggregates[0];
        var client = h.Replica(s).Store.Aggregates[server.GridIdx];
        var plan = h.PlanIndex(nameof(ProjCreature));
        var column = server.Columns[plan];
        for (var r = 0; r < server.Rows; r++)
        {
            var tile = server.Tiles[r];
            var got = client.Counts.Length == 0 ? 0 : client.Counts[((int)tile * client.ArchetypeCount) + column];
            Assert.That(got, Is.EqualTo(server.CountAt(tile, plan)), $"tile {tile}");
        }
    }
}
