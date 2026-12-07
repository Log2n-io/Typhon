using NUnit.Framework;
using Typhon.Engine.Internals;
using Typhon.Engine.Tests.Runtime.Subscriptions.Oracle;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests.Runtime.Subscriptions;

/// <summary>
/// An aggregate refresh with nothing to say looks at no row (#1760): no row stamped since the session's last AGG and the coverage it was measured from
/// unchanged — the same anchor, or a ClientRegion's same hull and near window.
/// </summary>
[TestFixture]
[NonParallelizable]
sealed class PushAggregateIdleTests : TestBase<PushAggregateIdleTests>
{
    private const int Tiles = 4096;

    /// <summary>
    /// The issue's workload: 4 096 tiles once occupied, every entity destroyed, the counts all zero. Once the session has the zeros, an AGG due with no row
    /// changed and the observer where it was looks at no row; a spawn afterwards is selected and reaches the client.
    /// </summary>
    /// <param name="radiusM">The aggregate's radius around the viewpoint: 0 for the whole map.</param>
    [Test]
    [VerifiesRule("SUB-24")]
    [Property("CacheSize", 128 * 1024 * 1024)]
    public void AnIdleAggregateLooksAtNoRow([Values(0, 2000)] int radiusM)
    {
        using var h = Create("idle-" + radiusM, radiusM);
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
    /// ClientRegion sessions, budgeted so each one's aggregate region is its hull less the cells its near tier holds: after churn and a quiet stretch their
    /// AGGs look at no row while neither the counts nor the regions change. Then every region pans with no entity changing: the coverage alone moved, so the
    /// next AGGs must measure again — the newly covered tiles and the zero rows of the tiles left reach every client.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-24")]
    public void AnIdleRegionAggregateLooksAtNoRow_AndAPannedRegionIsMeasuredAgain()
    {
        using var oracle = OracleHarness.Create(ProjectionTestSchema.SetupEngine(ServiceProvider), seed: 7690, [0, 0], nameof(PushAggregateIdleTests),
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

        oracle.PanRegions();
        oracle.Quiesce();
        Assert.That(oracle.Assembler.AggregateRowsScanned - scanned, Is.Positive, "a panned region's AGG was skipped as idle");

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

    /// <summary>
    /// A recount after a tick the index missed (#1765) stamps only the tiles whose counts it changed: with nothing changed across the gap, no row and
    /// <see cref="AggregateCounts.MaxStamp"/> stays put; with one entity destroyed during it, that tile's row alone. Red when the recount stamps every row,
    /// which made every later AGG measured from a tick before the recount the whole visited grid. The session here resets after the gap (the push log does
    /// not cover the unindexed tick), so its own next AGG is a RESET either way: the stamps are what the test reads, the client's counts what it checks.
    /// </summary>
    /// <param name="destroyOne">Whether an entity is destroyed during the unindexed tick.</param>
    [Test]
    [VerifiesRule("SUB-24")]
    [Property("CacheSize", 128 * 1024 * 1024)]
    public void ARecountStampsOnlyTheTilesItChanged([Values] bool destroyOne)
    {
        using var h = Create("recount-" + destroyOne, 0);
        var ids = SpawnGrid(h.Engine);
        var s = h.OpenSessions(1, "map")[0];
        h.Sessions.SetViewpoint(s, new Vector3D(0, 0, 0));
        var t = 1;
        for (; t <= 30; t++)
        {
            Step(h, s, t);
        }

        var push = h.Subscriptions.Push;
        var grid = push.Aggregates[0];
        Assert.That(ClientSum(h, s), Is.EqualTo(Tiles), "the client did not receive the grid before the gap");
        var settled = grid.MaxStamp;
        var recounts = push.OccupancyRecounts;
        if (destroyOne)
        {
            using var tx = h.Engine.CreateQuickTransaction();
            tx.Destroy(ids[1234]);
            tx.Commit();
        }

        h.RunTickWithoutIndex(t++);
        Step(h, s, t++);
        Assert.That(push.OccupancyRecounts, Is.EqualTo(recounts + 1), "the tick after the unindexed one did not recount");

        var stamped = 0;
        for (var r = 0; r < grid.Rows; r++)
        {
            stamped += grid.Stamps[r] > settled ? 1 : 0;
        }

        Assert.That(stamped, Is.EqualTo(destroyOne ? 1 : 0), "the recount stamped rows it did not change");
        for (var end = t + 30; t < end; t++)
        {
            Step(h, s, t);
        }

        Assert.Multiple(() =>
        {
            if (!destroyOne)
            {
                Assert.That(grid.MaxStamp, Is.EqualTo(settled), "a recount that changed nothing advanced MaxStamp");
            }

            Assert.That(ClientSum(h, s), Is.EqualTo(Tiles - (destroyOne ? 1 : 0)), "the client's counts after the recount");
            AssertClientIsServer(h, s);
        });
    }

    private FrameHarness Create(string name, int radiusM)
    {
        var engine = ProjectionTestSchema.SetupEngine(ServiceProvider);
        void Declare(SubscriptionsRegistry subs)
        {
            ProjectionTestSchema.DeclareCreature(subs);
            subs.Profile("map", p =>
            {
                p.Sphere(72).Of<ProjCreature>();
                p.Aggregate(64, 1, radiusM).Of<ProjCreature>();
            });
        }

        var h = FrameHarness.Create(engine, Declare, nameof(PushAggregateIdleTests) + name, new SubscriptionsOptions
        {
            IngressBytesPerSecond = TestIngress.Budget, MaxSessions = 8, ReplicationCellM = 32, FrameBytes = 256 * 1024, StatePoolBudgetBytes = 128L << 20,
            FramePoolBudgetBytes = 16L << 20,
        });
        h.RunFence = h.RunIngress = true;
        return h;
    }

    // One entity in each of 64 × 64 tiles of 64 m, all outside the sphere's 72 m around the origin.
    private static EntityId[] SpawnGrid(DatabaseEngine engine)
    {
        var ids = new EntityId[Tiles];
        using var tx = engine.CreateQuickTransaction();
        for (var i = 0; i < Tiles; i++)
        {
            var x = -6048 + ((i % 64) * 64f);
            var y = -6048 + ((i / 64) * 64f);
            var b = new ProjBounds { Bounds = new AABB2F { MinX = x, MinY = y, MaxX = x, MaxY = y }, Speed = 1f };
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
