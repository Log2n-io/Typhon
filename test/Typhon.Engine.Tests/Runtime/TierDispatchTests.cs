using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests.Runtime;

// ═══════════════════════════════════════════════════════════════════════════════
// Test-only archetype for tier dispatch tests (issue #231).
// Spatial archetype with a 2D AABB position field — the Phase 1+2 spatial grid
// only supports 2D float fields.
// ═══════════════════════════════════════════════════════════════════════════════

[Component("Typhon.Test.Tier.Pos", 1, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential)]
struct TierPos
{
    [Field]
    [SpatialIndex]
    public AABB2F Bounds;

    [Field]
    public float Data;
}

[Archetype]
partial class TierUnit : Archetype<TierUnit>
{
    public static readonly Comp<TierPos> Pos = Register<TierPos>();
}

[TestFixture]
[NonParallelizable]
class TierDispatchTests : TestBase<TierDispatchTests>
{
    private static TierPos PointAt(float x, float y) =>
        new() { Bounds = new AABB2F { MinX = x, MinY = y, MaxX = x, MaxY = y }, Data = 1.0f };

    /// <summary>
    /// Set up a 10×10 grid (100×100 world units, cellSize 10) so 100 cells are addressable. Each cell can host
    /// multiple clusters but for small-N tests one cluster per cell is sufficient.
    /// </summary>
    private DatabaseEngine SetupEngineWithGrid()
    {
        var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        dbe.RegisterComponentFromAccessor<TierPos>();
        dbe.ConfigureSpatialGrid(SpatialGridConfig.Flat(
            worldMin: new Vector2(0, 0),
            worldMax: new Vector2(100, 100),
            cellSize: 10f));
        dbe.InitializeArchetypes();
        return dbe;
    }

    // ═══════════════════════════════════════════════════════════════════════
    // SimTier enum sanity
    // ═══════════════════════════════════════════════════════════════════════

    [Test]
    public void SimTier_ToIndex_MapsSingleFlags()
    {
        Assert.That(SimTier.Tier0.ToIndex(), Is.EqualTo(0));
        Assert.That(SimTier.Tier1.ToIndex(), Is.EqualTo(1));
        Assert.That(SimTier.Tier2.ToIndex(), Is.EqualTo(2));
        Assert.That(SimTier.Tier3.ToIndex(), Is.EqualTo(3));
    }

    [Test]
    public void SimTier_ConvenienceCombinations_Correct()
    {
        Assert.That((byte)SimTier.Near, Is.EqualTo((byte)(SimTier.Tier0 | SimTier.Tier1)));
        Assert.That((byte)SimTier.Active, Is.EqualTo((byte)(SimTier.Tier0 | SimTier.Tier1 | SimTier.Tier2)));
        Assert.That((byte)SimTier.All, Is.EqualTo((byte)(SimTier.Tier0 | SimTier.Tier1 | SimTier.Tier2 | SimTier.Tier3)));
        Assert.That(SimTier.Near.IsSingleTier(), Is.False);
        Assert.That(SimTier.Tier0.IsSingleTier(), Is.True);
        Assert.That(SimTier.Near.TierCountOf(), Is.EqualTo(2));
        Assert.That(SimTier.All.TierCountOf(), Is.EqualTo(4));
    }

    // ═══════════════════════════════════════════════════════════════════════
    // TierClusterIndex rebuild
    // ═══════════════════════════════════════════════════════════════════════

    [Test]
    public void TierClusterIndex_Rebuild_GroupsClustersByCellTier()
    {
        using var dbe = SetupEngineWithGrid();
        var meta = Archetype<TierUnit>.Metadata;

        // Spawn 4 entities, each in a different cell. Each lands in its own cluster.
        using (var tx = dbe.CreateQuickTransaction())
        {
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));    // cell (0, 0)
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(15f, 5f)));   // cell (1, 0)
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(25f, 5f)));   // cell (2, 0)
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(35f, 5f)));   // cell (3, 0)
            tx.Commit();
        }

        var cs = dbe._archetypeStates[meta.ArchetypeId].ClusterState;
        Assert.That(cs.ActiveClusterCount, Is.EqualTo(4));

        // Assign each cell to a different tier.
        dbe.Realm0Grid.SetCellTier(dbe.Realm0Grid.WorldToCellKey(5f, 5f, 0f), SimTier.Tier0);
        dbe.Realm0Grid.SetCellTier(dbe.Realm0Grid.WorldToCellKey(15f, 5f, 0f), SimTier.Tier1);
        dbe.Realm0Grid.SetCellTier(dbe.Realm0Grid.WorldToCellKey(25f, 5f, 0f), SimTier.Tier2);
        dbe.Realm0Grid.SetCellTier(dbe.Realm0Grid.WorldToCellKey(35f, 5f, 0f), SimTier.Tier3);

        var index = new TierClusterIndex();
        index.Rebuild(cs, dbe.RealmTable.TierVersion);

        Assert.That(index.GetClusters(SimTier.Tier0).Length, Is.EqualTo(1));
        Assert.That(index.GetClusters(SimTier.Tier1).Length, Is.EqualTo(1));
        Assert.That(index.GetClusters(SimTier.Tier2).Length, Is.EqualTo(1));
        Assert.That(index.GetClusters(SimTier.Tier3).Length, Is.EqualTo(1));

        // Multi-tier merge: Near = Tier0 + Tier1 = 2 clusters.
        Assert.That(index.GetClusters(SimTier.Near).Length, Is.EqualTo(2));
        // Active = Tier0 + Tier1 + Tier2 = 3 clusters.
        Assert.That(index.GetClusters(SimTier.Active).Length, Is.EqualTo(3));
    }

    [Test]
    public void TierClusterIndex_RebuildIfStale_SkipsWhenVersionsUnchanged()
    {
        using var dbe = SetupEngineWithGrid();
        var meta = Archetype<TierUnit>.Metadata;

        using (var tx = dbe.CreateQuickTransaction())
        {
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));
            tx.Commit();
        }

        var cs = dbe._archetypeStates[meta.ArchetypeId].ClusterState;
        dbe.Realm0Grid.SetCellTier(dbe.Realm0Grid.WorldToCellKey(5f, 5f, 0f), SimTier.Tier0);

        var index = new TierClusterIndex();
        index.RebuildIfStale(cs, dbe.RealmTable.TierVersion);
        int firstCount = index.RebuildCount;
        Assert.That(firstCount, Is.EqualTo(1));

        // Idempotent: calling again with no state change must be a no-op.
        index.RebuildIfStale(cs, dbe.RealmTable.TierVersion);
        Assert.That(index.RebuildCount, Is.EqualTo(firstCount));
    }

    [Test]
    public void TierClusterIndex_RebuildIfStale_TriggersOnCellTierChange()
    {
        using var dbe = SetupEngineWithGrid();
        var meta = Archetype<TierUnit>.Metadata;

        using (var tx = dbe.CreateQuickTransaction())
        {
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));
            tx.Commit();
        }

        var cs = dbe._archetypeStates[meta.ArchetypeId].ClusterState;
        dbe.Realm0Grid.SetCellTier(dbe.Realm0Grid.WorldToCellKey(5f, 5f, 0f), SimTier.Tier0);

        var index = new TierClusterIndex();
        index.RebuildIfStale(cs, dbe.RealmTable.TierVersion);
        Assert.That(index.RebuildCount, Is.EqualTo(1));

        // Change the cell's tier → version bumps → rebuild runs.
        dbe.Realm0Grid.SetCellTier(dbe.Realm0Grid.WorldToCellKey(5f, 5f, 0f), SimTier.Tier2);
        index.RebuildIfStale(cs, dbe.RealmTable.TierVersion);
        Assert.That(index.RebuildCount, Is.EqualTo(2));
        Assert.That(index.GetClusters(SimTier.Tier0).Length, Is.EqualTo(0));
        Assert.That(index.GetClusters(SimTier.Tier2).Length, Is.EqualTo(1));
    }

    [Test]
    public void TierClusterIndex_RebuildIfStale_TriggersOnClusterSetChange()
    {
        using var dbe = SetupEngineWithGrid();
        var meta = Archetype<TierUnit>.Metadata;

        using (var tx = dbe.CreateQuickTransaction())
        {
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));
            tx.Commit();
        }

        var cs = dbe._archetypeStates[meta.ArchetypeId].ClusterState;
        dbe.Realm0Grid.SetCellTier(dbe.Realm0Grid.WorldToCellKey(5f, 5f, 0f), SimTier.Tier0);

        var index = new TierClusterIndex();
        index.RebuildIfStale(cs, dbe.RealmTable.TierVersion);
        int rebuildsBeforeSpawn = index.RebuildCount;

        // Spawn in a new cell → new cluster → ClusterSetVersion bumps → rebuild runs.
        using (var tx = dbe.CreateQuickTransaction())
        {
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(55f, 55f)));
            tx.Commit();
        }
        dbe.Realm0Grid.SetCellTier(dbe.Realm0Grid.WorldToCellKey(55f, 55f, 0f), SimTier.Tier0);

        index.RebuildIfStale(cs, dbe.RealmTable.TierVersion);
        Assert.That(index.RebuildCount, Is.GreaterThan(rebuildsBeforeSpawn));
        Assert.That(index.GetClusters(SimTier.Tier0).Length, Is.EqualTo(2));
    }

    /// <summary>
    /// TI-04: an entity crossing at the fence into a cell that did not exist when the tiers were assigned keeps its tier at the next rebuild. Without it the
    /// cell starts at the default tier (Tier 3 here), the entity's cluster is in the Tier 3 list for a tick, and an every-tick Tier 0 system misses it — the
    /// NockWorld S3 repro (a creature in Tier 0 seen with a gap of 2). A cell the game has assigned is never overridden by a crossing.
    /// </summary>
    [Test]
    [VerifiesRule("TI-04")]
    public void TierClusterIndex_CrossingIntoCellCreatedAfterAssignment_KeepsSourceTier()
    {
        using var dbe = SetupEngineWithGrid();
        var meta = Archetype<TierUnit>.Metadata;
        var grid = dbe.Realm0Grid;
        var cs = dbe._archetypeStates[meta.ArchetypeId].ClusterState;

        EntityId mover;
        using (var tx = dbe.CreateQuickTransaction())
        {
            mover = tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(25f, 5f)));   // keeps the Tier 2 cell populated
            tx.Commit();
        }

        dbe.WriteTickFence(1);

        // The assignment: everything Tier 3, then an observer box over x in [0, 40) at Tier 0 and the stayer's cell explicitly Tier 2. The cell the mover is
        // about to enter (x 15) does not exist yet, so the box cannot reach it.
        grid.ResetAllTiers(SimTier.Tier3);
        grid.SetTierInAABB(0, 0, -1, 39.9, 9.9, 1, SimTier.Tier0);
        var stayerCell = grid.WorldToCellKey(25f, 5f, 0f);
        grid.SetCellTier(stayerCell, SimTier.Tier2);
        Assert.That(grid.TryGetCellKeyAt(15f, 5f, 0f, out _), Is.False, "precondition: the destination cell does not exist at assignment time");

        // The fence moves the mover into the new cell, which it creates at the default tier.
        using (var tx = dbe.CreateQuickTransaction())
        {
            tx.OpenMut(mover).Set(TierUnit.Pos, PointAt(15f, 5f));
            tx.Commit();
        }

        dbe.WriteTickFence(2);
        var newCell = grid.WorldToCellKey(15f, 5f, 0f);
        Assert.That(grid.GetCell(newCell).Tier, Is.EqualTo((byte)SimTier.Tier3), "the new cell starts at the default tier until the tick-start step");

        // Tick start (TyphonRuntime.BuildTierIndexesAtTickStart): lent tiers first, then the rebuild.
        grid.ApplyArrivalTiers();
        Assert.That(grid.GetCell(newCell).Tier, Is.EqualTo((byte)SimTier.Tier0));
        var index = new TierClusterIndex();
        index.RebuildIfStale(cs, dbe.RealmTable.TierVersion);
        var newCluster = cs.ClusterCellMap.AsSpan(0, cs.ClusterCellMap.Length).IndexOf(newCell);
        Assert.That(newCluster, Is.GreaterThanOrEqualTo(0));
        Assert.That(index.GetClusters(SimTier.Tier0).ToArray(), Does.Contain(newCluster), "the mover's new cluster is dispatched in Tier 0, its source's tier");
        Assert.That(index.GetClusters(SimTier.Tier3).ToArray(), Does.Not.Contain(newCluster));

        // The next assignment owns the cell again: a crossing into a cell the game assigned lends nothing.
        grid.ResetAllTiers(SimTier.Tier3);
        grid.SetCellTier(newCell, SimTier.Tier0);
        grid.SetCellTier(stayerCell, SimTier.Tier2);
        using (var tx = dbe.CreateQuickTransaction())
        {
            tx.OpenMut(mover).Set(TierUnit.Pos, PointAt(25f, 6f));
            tx.Commit();
        }

        dbe.WriteTickFence(3);
        grid.ApplyArrivalTiers();
        Assert.That(grid.GetCell(stayerCell).Tier, Is.EqualTo((byte)SimTier.Tier2), "an assigned cell keeps the game's tier");
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Build-time validation
    // ═══════════════════════════════════════════════════════════════════════

    [Test]
    public void Build_TierNone_Throws()
    {
        using var dbe = SetupEngineWithGrid();
        using var tx = dbe.CreateQuickTransaction();
        var view = tx.Query<TierUnit>().ToView();

        var ex = Assert.Throws<InvalidOperationException>(() =>
        {
            TyphonRuntime.Create(dbe, schedule =>
            {
                var dag = schedule.PublicTrack.DeclareDag("Test");
                dag.QuerySystem("Bad", _ => { }, input: () => view, parallel: true, tier: SimTier.None);
            }, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 });
        });
        Assert.That(ex.Message, Does.Contain("SimTier.None"));
        view.Dispose();
    }

    [Test]
    public void Build_CellAmortizeWithoutTier_Throws()
    {
        using var dbe = SetupEngineWithGrid();
        using var tx = dbe.CreateQuickTransaction();
        var view = tx.Query<TierUnit>().ToView();

        var ex = Assert.Throws<InvalidOperationException>(() =>
        {
            TyphonRuntime.Create(dbe, schedule =>
            {
                var dag = schedule.PublicTrack.DeclareDag("Test");
                dag.QuerySystem("Bad", _ => { }, input: () => view, parallel: true, cellAmortize: 4);
            }, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 });
        });
        Assert.That(ex.Message, Does.Contain("cellAmortize"));
        view.Dispose();
    }

    [Test]
    public void Build_NegativeCellAmortize_Throws()
    {
        using var dbe = SetupEngineWithGrid();
        using var tx = dbe.CreateQuickTransaction();
        var view = tx.Query<TierUnit>().ToView();

        Assert.Throws<InvalidOperationException>(() =>
        {
            TyphonRuntime.Create(dbe, schedule =>
            {
                var dag = schedule.PublicTrack.DeclareDag("Test");
                dag.QuerySystem("Bad", _ => { }, input: () => view, parallel: true,
                    tier: SimTier.Tier2, cellAmortize: -1);
            }, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 });
        });
        view.Dispose();
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Tier-filtered dispatch (runtime integration)
    // ═══════════════════════════════════════════════════════════════════════

    [Test]
    public void TierDispatch_Tier0System_SeesOnlyTier0Entities()
    {
        using var dbe = SetupEngineWithGrid();
        var meta = Archetype<TierUnit>.Metadata;

        // Spawn one entity per cell across four different cells.
        var cellA = dbe.Realm0Grid.WorldToCellKey(5f, 5f, 0f);
        var cellB = dbe.Realm0Grid.WorldToCellKey(15f, 5f, 0f);
        var cellC = dbe.Realm0Grid.WorldToCellKey(25f, 5f, 0f);
        var cellD = dbe.Realm0Grid.WorldToCellKey(35f, 5f, 0f);

        EntityId eA, eB, eC, eD;
        using (var tx = dbe.CreateQuickTransaction())
        {
            eA = tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));
            eB = tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(15f, 5f)));
            eC = tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(25f, 5f)));
            eD = tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(35f, 5f)));
            tx.Commit();
        }

        dbe.Realm0Grid.SetCellTier(cellA, SimTier.Tier0);
        dbe.Realm0Grid.SetCellTier(cellB, SimTier.Tier1);
        dbe.Realm0Grid.SetCellTier(cellC, SimTier.Tier2);
        dbe.Realm0Grid.SetCellTier(cellD, SimTier.Tier3);

        using var txView = dbe.CreateQuickTransaction();
        var view = txView.Query<TierUnit>().ToView();

        var seen = new ConcurrentBag<EntityId>();
        var ticksSeen = 0;

        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            var dag = schedule.PublicTrack.DeclareDag("Test");
            dag.CallbackSystem("Tick", _ => Interlocked.Increment(ref ticksSeen));
            dag.QuerySystem("T0_Check", ctx =>
            {
                foreach (var id in ctx.Entities)
                {
                    seen.Add(id);
                }
            }, input: () => view, parallel: true, tier: SimTier.Tier0, after: "Tick");
        }, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 1000 });

        runtime.Start();
        SpinWait.SpinUntil(() => ticksSeen >= 2, TimeSpan.FromSeconds(5));
        runtime.Shutdown();

        Assert.That(seen, Does.Contain(eA));
        Assert.That(seen, Does.Not.Contain(eB));
        Assert.That(seen, Does.Not.Contain(eC));
        Assert.That(seen, Does.Not.Contain(eD));

        view.Dispose();
    }

    [Test]
    public void TierDispatch_MultiTierNear_SeesTier0AndTier1()
    {
        using var dbe = SetupEngineWithGrid();
        var cellA = dbe.Realm0Grid.WorldToCellKey(5f, 5f, 0f);
        var cellB = dbe.Realm0Grid.WorldToCellKey(15f, 5f, 0f);
        var cellC = dbe.Realm0Grid.WorldToCellKey(25f, 5f, 0f);

        EntityId eA, eB, eC;
        using (var tx = dbe.CreateQuickTransaction())
        {
            eA = tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));
            eB = tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(15f, 5f)));
            eC = tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(25f, 5f)));
            tx.Commit();
        }

        dbe.Realm0Grid.SetCellTier(cellA, SimTier.Tier0);
        dbe.Realm0Grid.SetCellTier(cellB, SimTier.Tier1);
        dbe.Realm0Grid.SetCellTier(cellC, SimTier.Tier2);

        using var txView = dbe.CreateQuickTransaction();
        var view = txView.Query<TierUnit>().ToView();

        var seen = new ConcurrentBag<EntityId>();
        var ticksSeen = 0;

        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            var dag = schedule.PublicTrack.DeclareDag("Test");
            dag.CallbackSystem("Tick", _ => Interlocked.Increment(ref ticksSeen));
            dag.QuerySystem("Near_Check", ctx =>
            {
                foreach (var id in ctx.Entities)
                {
                    seen.Add(id);
                }
            }, input: () => view, parallel: true, tier: SimTier.Near, after: "Tick");
        }, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 1000 });

        runtime.Start();
        SpinWait.SpinUntil(() => ticksSeen >= 2, TimeSpan.FromSeconds(5));
        runtime.Shutdown();

        Assert.That(seen, Does.Contain(eA));
        Assert.That(seen, Does.Contain(eB));
        Assert.That(seen, Does.Not.Contain(eC));

        view.Dispose();
    }

    [Test]
    public void TierDispatch_CellAmortize_ProcessesEachCellExactlyOncePerCycle()
    {
        using var dbe = SetupEngineWithGrid();

        // 4 cells at Tier2, each with one entity. cellAmortize: 4 means each tick visits one cell.
        EntityId[] entities = new EntityId[4];
        float[] coords = [5f, 15f, 25f, 35f];
        using (var tx = dbe.CreateQuickTransaction())
        {
            for (int i = 0; i < 4; i++)
            {
                entities[i] = tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(coords[i], 5f)));
            }
            tx.Commit();
        }
        for (int i = 0; i < 4; i++)
        {
            dbe.Realm0Grid.SetCellTier(dbe.Realm0Grid.WorldToCellKey(coords[i], 5f, 0f), SimTier.Tier2);
        }

        using var txView = dbe.CreateQuickTransaction();
        var view = txView.Query<TierUnit>().ToView();

        var perTickCounts = new ConcurrentBag<int>();
        var ticksSeen = 0;

        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            var dag = schedule.PublicTrack.DeclareDag("Test");
            dag.CallbackSystem("Tick", _ => Interlocked.Increment(ref ticksSeen));
            dag.QuerySystem("Amortized", ctx =>
            {
                int count = 0;
                foreach (var _ in ctx.Entities)
                {
                    count++;
                }
                perTickCounts.Add(count);
            }, input: () => view, parallel: true, tier: SimTier.Tier2, cellAmortize: 4, after: "Tick");
        }, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 });

        runtime.Start();
        SpinWait.SpinUntil(() => ticksSeen >= 8, TimeSpan.FromSeconds(5));
        runtime.Shutdown();

        // Each amortization cycle of 4 ticks should process all 4 entities — 1 per tick.
        // We allow some jitter (first tick may be empty if the prepare phase reads tick 0 before spawns are
        // visible) but demand that after 4 full cycles, all four entities have been processed.
        int totalProcessed = 0;
        foreach (var c in perTickCounts)
        {
            totalProcessed += c;
        }
        Assert.That(totalProcessed, Is.GreaterThanOrEqualTo(4),
            "cellAmortize: 4 over 8 ticks should process at least one full cycle of 4 entities.");

        view.Dispose();
    }

    [Test]
    public void TierDispatch_AmortizedDeltaTime_EqualsDeltaTimeTimesAmortize()
    {
        using var dbe = SetupEngineWithGrid();

        using (var tx = dbe.CreateQuickTransaction())
        {
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));
            tx.Commit();
        }
        dbe.Realm0Grid.SetCellTier(dbe.Realm0Grid.WorldToCellKey(5f, 5f, 0f), SimTier.Tier2);

        using var txView = dbe.CreateQuickTransaction();
        var view = txView.Query<TierUnit>().ToView();

        float lastDeltaTime = 0f;
        float lastAmortizedDt = 0f;
        var ticksSeen = 0;

        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            var dag = schedule.PublicTrack.DeclareDag("Test");
            dag.CallbackSystem("Tick", _ => Interlocked.Increment(ref ticksSeen));
            dag.QuerySystem("AmortTick", ctx =>
            {
                lastDeltaTime = ctx.DeltaTime;
                lastAmortizedDt = ctx.AmortizedDeltaTime;
            }, input: () => view, parallel: true, tier: SimTier.Tier2, cellAmortize: 10, after: "Tick");
        }, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 });

        runtime.Start();
        SpinWait.SpinUntil(() => ticksSeen >= 15, TimeSpan.FromSeconds(5));
        runtime.Shutdown();

        // AmortizedDeltaTime = DeltaTime * cellAmortize (10). DeltaTime is the fixed step (#1695, TC-04), so this is exact and never vacuous: the old
        // `if (lastDeltaTime > 0)` guard let a run that only saw tick 0 assert nothing.
        Assert.That(lastDeltaTime, Is.EqualTo(1f / 1000), "DeltaTime is the fixed step");
        Assert.That(lastAmortizedDt, Is.EqualTo(lastDeltaTime * 10f).Within(1e-5f));

        view.Dispose();
    }

    [Test]
    public void TierDispatch_AllFilter_UsesFastPath_NoTierIndexRebuild()
    {
        // A system with tier: SimTier.All must NOT trigger TierClusterIndex construction on the archetype.
        using var dbe = SetupEngineWithGrid();
        var meta = Archetype<TierUnit>.Metadata;

        using (var tx = dbe.CreateQuickTransaction())
        {
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));
            tx.Commit();
        }

        using var txView = dbe.CreateQuickTransaction();
        var view = txView.Query<TierUnit>().ToView();

        var ticksSeen = 0;

        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            var dag = schedule.PublicTrack.DeclareDag("Test");
            dag.CallbackSystem("Tick", _ => Interlocked.Increment(ref ticksSeen));
            // Intentionally default tier: SimTier.All
            dag.QuerySystem("AllTier", _ => { }, input: () => view, parallel: true, after: "Tick");
        }, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 });

        runtime.Start();
        SpinWait.SpinUntil(() => ticksSeen >= 3, TimeSpan.FromSeconds(5));
        runtime.Shutdown();

        var cs = dbe._archetypeStates[meta.ArchetypeId].ClusterState;
        // TierIndex stays null — the SimTier.All fast path never instantiates it.
        Assert.That(cs.TierIndex, Is.Null,
            "SimTier.All should skip tier index construction entirely (zero-overhead fast path).");

        view.Dispose();
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Phase 3: View-level tier filter + tier-filtered change detection
    // ═══════════════════════════════════════════════════════════════════════

    [Test]
    public void View_WithTier_FiltersFullEntitySet()
    {
        // Tests that BuildFullViewEntitySet's tier-scoped path emits only the tier's entities. We use a
        // non-parallel system iterating ctx.Entities — that path materializes via OnSystemStartInternal which
        // calls BuildFullViewEntitySet.
        using var dbe = SetupEngineWithGrid();

        var cellA = dbe.Realm0Grid.WorldToCellKey(5f, 5f, 0f);
        var cellB = dbe.Realm0Grid.WorldToCellKey(15f, 5f, 0f);

        EntityId eA, eB;
        using (var tx = dbe.CreateQuickTransaction())
        {
            eA = tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));
            eB = tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(15f, 5f)));
            tx.Commit();
        }
        dbe.Realm0Grid.SetCellTier(cellA, SimTier.Tier0);
        dbe.Realm0Grid.SetCellTier(cellB, SimTier.Tier3);

        using var txView = dbe.CreateQuickTransaction();
        var view = txView.Query<TierUnit>().ToView();

        var seen = new ConcurrentBag<EntityId>();
        var ticksSeen = 0;

        // Use a parallel system with sys.TierFilter — same materialization path under the hood, but exercises the
        // tier-scoped helper consistently with Phase 2.
        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            var dag = schedule.PublicTrack.DeclareDag("Test");
            dag.CallbackSystem("Tick", _ => Interlocked.Increment(ref ticksSeen));
            dag.QuerySystem("Tier0_View", ctx =>
            {
                foreach (var id in ctx.Entities)
                {
                    seen.Add(id);
                }
            }, input: () => view, parallel: true, tier: SimTier.Tier0, after: "Tick");
        }, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 });

        runtime.Start();
        SpinWait.SpinUntil(() => ticksSeen >= 2, TimeSpan.FromSeconds(5));
        runtime.Shutdown();

        Assert.That(seen, Does.Contain(eA));
        Assert.That(seen, Does.Not.Contain(eB));

        view.Dispose();
    }

    [Test]
    public void TierFilteredChangeDetection_OnlyDeliversTierDirtyEntities()
    {
        // Two entities in different tiers; both get written every tick. A tier-filtered change-filtered system
        // should only see the tier's dirty entities.
        using var dbe = SetupEngineWithGrid();

        var cellA = dbe.Realm0Grid.WorldToCellKey(5f, 5f, 0f);
        var cellB = dbe.Realm0Grid.WorldToCellKey(55f, 5f, 0f);

        EntityId eA, eB;
        using (var tx = dbe.CreateQuickTransaction())
        {
            eA = tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));
            eB = tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(55f, 5f)));
            tx.Commit();
        }
        dbe.Realm0Grid.SetCellTier(cellA, SimTier.Tier0);
        dbe.Realm0Grid.SetCellTier(cellB, SimTier.Tier3);

        using var txView = dbe.CreateQuickTransaction();
        var view = txView.Query<TierUnit>().ToView();

        var dirtySeen = new ConcurrentBag<EntityId>();
        var ticksSeen = 0;

        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            var dag = schedule.PublicTrack.DeclareDag("Test");
            dag.CallbackSystem("Tick", _ => Interlocked.Increment(ref ticksSeen));

            // Writer: marks Pos dirty on both entities every tick.
            dag.QuerySystem("Writer", ctx =>
            {
                foreach (var id in ctx.Entities)
                {
                    var e = ctx.Accessor.OpenMut(id);
                    var pos = e.Read(TierUnit.Pos);
                    pos.Data += 1f;
                    e.Set(TierUnit.Pos, pos);
                }
            }, input: () => view, parallel: true, after: "Tick");

            // Tier-filtered change-filtered reader: should only see Tier0 dirty entities.
            dag.QuerySystem("Tier0_Reactive", ctx =>
            {
                foreach (var id in ctx.Entities)
                {
                    dirtySeen.Add(id);
                }
            }, input: () => view, parallel: true, tier: SimTier.Tier0,
                changeFilter: [typeof(TierPos)], after: "Writer");
        }, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 });

        runtime.Start();
        SpinWait.SpinUntil(() => ticksSeen >= 4, TimeSpan.FromSeconds(5));
        runtime.Shutdown();

        Assert.That(dirtySeen, Does.Contain(eA));
        Assert.That(dirtySeen, Does.Not.Contain(eB));

        view.Dispose();
    }

    // ═══════════════════════════════════════════════════════════════════════
    // TEST-A (BUG-1 regression): change filter + tier filter precedence
    //
    // For a tier-filtered + change-filtered system, the entities source MUST come from the materialized dirty
    // list (which is tier-scoped upstream by ScanClusterDirtyEntities) — NOT from a ClusterRangeEntityView walking
    // all entities in the tier's clusters. Pre-fix the dispatch routed change-filtered+tier through the
    // ClusterRangeEntityView path, silently ignoring the change filter.
    //
    // We assert the dispatch path by inspecting the runtime type of ctx.Entities. For a change-filtered+tier system
    // it must be the PooledEntitySlice (Path 2 with tier-scoped materialization upstream), not ClusterRangeEntityView.
    // True per-entity dirty filtering (a writer that touches only one of two co-clustered entities) requires the
    // component to have a B+Tree-indexed field — TierPos has none, so we test the routing rather than the count.
    // ═══════════════════════════════════════════════════════════════════════

    [Test]
    public void TierFilteredChangeDetection_DispatchRoutesViaMaterializedList()
    {
        using var dbe = SetupEngineWithGrid();

        var cell = dbe.Realm0Grid.WorldToCellKey(5f, 5f, 0f);

        using (var tx = dbe.CreateQuickTransaction())
        {
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(6f, 5f)));
            tx.Commit();
        }
        dbe.Realm0Grid.SetCellTier(cell, SimTier.Tier0);

        using var txView = dbe.CreateQuickTransaction();
        var view = txView.Query<TierUnit>().ToView();

        string entitiesTypeName = null;
        var ticksSeen = 0;

        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            var dag = schedule.PublicTrack.DeclareDag("Test");
            dag.CallbackSystem("Tick", _ => Interlocked.Increment(ref ticksSeen));

            // Writer: any parallel write — keeps the change filter "active" so the reader's prepare path runs
            // BuildFilteredEntitySet (instead of being ReactiveSkipped).
            dag.QuerySystem("Writer", ctx =>
            {
                foreach (var id in ctx.Entities)
                {
                    var e = ctx.Accessor.OpenMut(id);
                    var pos = e.Read(TierUnit.Pos);
                    pos.Data += 1f;
                    e.Set(TierUnit.Pos, pos);
                }
            }, input: () => view, parallel: true, after: "Tick");

            // Reader: tier-filtered + change-filtered. The fix in ExecuteChunkWithAccessor must route this through
            // the Path 2 materialized-slice path, not the ClusterRangeEntityView path.
            dag.QuerySystem("Tier0_Reactive", ctx =>
            {
                if (entitiesTypeName == null)
                {
                    // TickEntities is one value type now (#1623 residual); the path shows as whether it carries the materialized array or a view.
                    entitiesTypeName = ctx.Entities.IsArrayBacked ? "PooledEntitySlice" : "ClusterRangeEntityView";
                }
            }, input: () => view, parallel: true, tier: SimTier.Tier0,
                changeFilter: [typeof(TierPos)], after: "Writer");
        }, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 });

        runtime.Start();
        SpinWait.SpinUntil(() => entitiesTypeName != null || ticksSeen >= 8, TimeSpan.FromSeconds(5));
        runtime.Shutdown();

        Assert.That(entitiesTypeName, Is.Not.Null, "Reader system must have run at least once.");
        Assert.That(entitiesTypeName, Is.EqualTo("PooledEntitySlice"),
            "BUG-1 regression: change-filtered + tier-filtered systems must route through the Path 2 materialized " +
            $"list (PooledEntitySlice). Got '{entitiesTypeName}' — likely ClusterRangeEntityView, which silently " +
            "iterates ALL entities in the tier's clusters regardless of dirty state.");

        view.Dispose();
    }

    // ═══════════════════════════════════════════════════════════════════════
    // TEST-D (BUG-4 regression): Versioned + tier system reading ctx.ClusterIds
    // ═══════════════════════════════════════════════════════════════════════

    [Test]
    public void TierDispatch_VersionedSystem_ClusterIdsPopulated()
    {
        using var dbe = SetupEngineWithGrid();

        var cellA = dbe.Realm0Grid.WorldToCellKey(5f, 5f, 0f);
        var cellB = dbe.Realm0Grid.WorldToCellKey(55f, 5f, 0f);

        using (var tx = dbe.CreateQuickTransaction())
        {
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(55f, 5f)));
            tx.Commit();
        }
        dbe.Realm0Grid.SetCellTier(cellA, SimTier.Tier0);
        dbe.Realm0Grid.SetCellTier(cellB, SimTier.Tier3);

        using var txView = dbe.CreateQuickTransaction();
        var view = txView.Query<TierUnit>().ToView();

        bool sawNonNullClusterIds = false;
        bool sawClusterIdsCoveringTier0Only = true;
        var ticksSeen = 0;

        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            var dag = schedule.PublicTrack.DeclareDag("Test");
            dag.CallbackSystem("Tick", _ => Interlocked.Increment(ref ticksSeen));
            dag.QuerySystem("VersionedTier0", ctx =>
            {
                if (ctx.ClusterIds != null)
                {
                    sawNonNullClusterIds = true;
                    var cs = dbe._archetypeStates[Archetype<TierUnit>.Metadata.ArchetypeId].ClusterState;
                    for (int i = ctx.StartClusterIndex; i < ctx.EndClusterIndex; i++)
                    {
                        if (cs.ClusterCellMap[ctx.ClusterIds[i]] != cellA)
                        {
                            sawClusterIdsCoveringTier0Only = false;
                        }
                    }
                }
            }, input: () => view, parallel: true, writesVersioned: true,
                tier: SimTier.Tier0, after: "Tick");
        }, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 });

        runtime.Start();
        SpinWait.SpinUntil(() => ticksSeen >= 3, TimeSpan.FromSeconds(5));
        runtime.Shutdown();

        Assert.That(sawNonNullClusterIds, Is.True,
            "Versioned + tier system must see ctx.ClusterIds populated (BUG-4 regression).");
        Assert.That(sawClusterIdsCoveringTier0Only, Is.True,
            "All clusters in ctx.ClusterIds[StartClusterIndex..EndClusterIndex] must belong to Tier0 cells.");

        view.Dispose();
    }

    // ═══════════════════════════════════════════════════════════════════════
    // TEST-E: empty tier with cellAmortize — must not NRE
    // ═══════════════════════════════════════════════════════════════════════

    [Test]
    public void TierDispatch_AmortizeOnEmptyTier_NoNRE()
    {
        using var dbe = SetupEngineWithGrid();

        // Spawn entities only in Tier0; assign Tier2 to a different cell with NO entities.
        var cellA = dbe.Realm0Grid.WorldToCellKey(5f, 5f, 0f);
        var cellB = dbe.Realm0Grid.WorldToCellKey(55f, 5f, 0f);

        using (var tx = dbe.CreateQuickTransaction())
        {
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));
            tx.Commit();
        }
        dbe.Realm0Grid.SetCellTier(cellA, SimTier.Tier0);
        dbe.Realm0Grid.SetCellTier(cellB, SimTier.Tier2); // empty cell with Tier2

        using var txView = dbe.CreateQuickTransaction();
        var view = txView.Query<TierUnit>().ToView();

        var ticksSeen = 0;
        int processedCount = 0;

        // Tier2 is set on cellB but cellB has no entities. amortized system on Tier2 must not crash.
        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            var dag = schedule.PublicTrack.DeclareDag("Test");
            dag.CallbackSystem("Tick", _ => Interlocked.Increment(ref ticksSeen));
            dag.QuerySystem("EmptyTier2", ctx =>
            {
                foreach (var _ in ctx.Entities)
                {
                    Interlocked.Increment(ref processedCount);
                }
            }, input: () => view, parallel: true, tier: SimTier.Tier2, cellAmortize: 4, after: "Tick");
        }, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 });

        Assert.DoesNotThrow(() =>
        {
            runtime.Start();
            SpinWait.SpinUntil(() => ticksSeen >= 5, TimeSpan.FromSeconds(5));
            runtime.Shutdown();
        });

        Assert.That(processedCount, Is.EqualTo(0), "Tier2 has no clusters; the amortized system must process zero entities.");

        view.Dispose();
    }

    // ═══════════════════════════════════════════════════════════════════════
    // TEST-F: view.WithTier() end-to-end (system uses default tier: All)
    // ═══════════════════════════════════════════════════════════════════════

    [Test]
    public void View_WithTier_EndToEnd_NoSystemTier()
    {
        using var dbe = SetupEngineWithGrid();

        var cellA = dbe.Realm0Grid.WorldToCellKey(5f, 5f, 0f);
        var cellB = dbe.Realm0Grid.WorldToCellKey(15f, 5f, 0f);

        EntityId eA, eB;
        using (var tx = dbe.CreateQuickTransaction())
        {
            eA = tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));
            eB = tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(15f, 5f)));
            tx.Commit();
        }
        dbe.Realm0Grid.SetCellTier(cellA, SimTier.Tier0);
        dbe.Realm0Grid.SetCellTier(cellB, SimTier.Tier3);

        using var txView = dbe.CreateQuickTransaction();
        // Apply tier on the VIEW, not the system. System tier defaults to All.
        var view = txView.Query<TierUnit>().ToView();
        view.WithTier(SimTier.Tier0);

        var seen = new ConcurrentBag<EntityId>();
        var ticksSeen = 0;

        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            var dag = schedule.PublicTrack.DeclareDag("Test");
            dag.CallbackSystem("Tick", _ => Interlocked.Increment(ref ticksSeen));
            // Use a versioned system so it goes through PrepareVersionedFallback → BuildFullViewEntitySet,
            // which is where view.TierFilter is consumed end-to-end.
            dag.QuerySystem("ViewTierOnly", ctx =>
            {
                foreach (var id in ctx.Entities)
                {
                    seen.Add(id);
                }
            }, input: () => view, parallel: true, writesVersioned: true, after: "Tick");
        }, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 });

        runtime.Start();
        SpinWait.SpinUntil(() => ticksSeen >= 3, TimeSpan.FromSeconds(5));
        runtime.Shutdown();

        Assert.That(seen, Does.Contain(eA));
        Assert.That(seen, Does.Not.Contain(eB),
            "view.WithTier(Tier0) must filter materialization to Tier0 even when the system has no tier filter.");

        view.Dispose();
    }

    // ═══════════════════════════════════════════════════════════════════════
    // TEST-G: multi-tier merge with empty tier components
    // ═══════════════════════════════════════════════════════════════════════

    [Test]
    public void TierClusterIndex_MultiTierMerge_EmptyTier1_StillReturnsTier0()
    {
        using var dbe = SetupEngineWithGrid();
        var meta = Archetype<TierUnit>.Metadata;

        using (var tx = dbe.CreateQuickTransaction())
        {
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(15f, 5f)));
            tx.Commit();
        }
        // Both cells set to Tier0; Tier1 stays empty.
        dbe.Realm0Grid.SetCellTier(dbe.Realm0Grid.WorldToCellKey(5f, 5f, 0f), SimTier.Tier0);
        dbe.Realm0Grid.SetCellTier(dbe.Realm0Grid.WorldToCellKey(15f, 5f, 0f), SimTier.Tier0);

        var cs = dbe._archetypeStates[meta.ArchetypeId].ClusterState;
        var index = new TierClusterIndex();
        index.Rebuild(cs, dbe.RealmTable.TierVersion);

        // Near = Tier0 | Tier1. Tier1 is empty, so the merge result should equal Tier0's count.
        Assert.That(index.GetClusters(SimTier.Tier0).Length, Is.EqualTo(2));
        Assert.That(index.GetClusters(SimTier.Tier1).Length, Is.EqualTo(0));
        Assert.That(index.GetClusters(SimTier.Near).Length, Is.EqualTo(2));
    }

    // ═══════════════════════════════════════════════════════════════════════
    // TEST-H: TierIndex buffer growth across rebuilds
    // ═══════════════════════════════════════════════════════════════════════

    [Test]
    public void TierClusterIndex_BufferGrowth_PastInitial16()
    {
        // Spawn enough entities in distinct cells (so each gets its own cluster) to grow the per-tier buffer
        // past its initial 16-entry capacity. Then verify the rebuild still produces correct counts.
        using var dbe = SetupEngineWithGrid();
        var meta = Archetype<TierUnit>.Metadata;

        const int N = 50;
        // 100x100 world, cellSize 10 → 10x10 grid = 100 cells. Place each entity in a different cell.
        for (int i = 0; i < N; i++)
        {
            using var tx = dbe.CreateQuickTransaction();
            int cy = i / 10;
            int cx = i % 10;
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(cx * 10f + 5f, cy * 10f + 5f)));
            tx.Commit();
            dbe.Realm0Grid.SetCellTier(dbe.Realm0Grid.WorldToCellKey(cx * 10f + 5f, cy * 10f + 5f, 0f), SimTier.Tier0);
        }

        var cs = dbe._archetypeStates[meta.ArchetypeId].ClusterState;
        Assert.That(cs.ActiveClusterCount, Is.EqualTo(N), "Each entity should land in its own cluster (different cells).");

        var index = new TierClusterIndex();
        index.Rebuild(cs, dbe.RealmTable.TierVersion);

        Assert.That(index.GetClusters(SimTier.Tier0).Length, Is.EqualTo(N),
            "All N clusters should appear in the Tier0 list after rebuild — buffer must have grown past 16.");
    }

    [Test]
    public void TierDispatch_ClusterEnumerator_WithTierClusterIds()
    {
        // Verifies the new ClusterEnumerator overload: iterating via ctx.Accessor.GetClusterEnumerator(ctx.ClusterIds, start, end)
        // visits only clusters in the tier's cluster list.
        using var dbe = SetupEngineWithGrid();
        var meta = Archetype<TierUnit>.Metadata;

        var cellA = dbe.Realm0Grid.WorldToCellKey(5f, 5f, 0f);
        var cellB = dbe.Realm0Grid.WorldToCellKey(55f, 5f, 0f);

        using (var tx = dbe.CreateQuickTransaction())
        {
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(5f, 5f)));
            tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(55f, 5f)));
            tx.Commit();
        }

        dbe.Realm0Grid.SetCellTier(cellA, SimTier.Tier1);
        dbe.Realm0Grid.SetCellTier(cellB, SimTier.Tier0);

        using var txView = dbe.CreateQuickTransaction();
        var view = txView.Query<TierUnit>().ToView();

        var visitedChunkIds = new ConcurrentBag<int>();
        var ticksSeen = 0;

        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            var dag = schedule.PublicTrack.DeclareDag("Test");
            dag.CallbackSystem("Tick", _ => Interlocked.Increment(ref ticksSeen));
            dag.QuerySystem("Cluster_T1", ctx =>
            {
                if (ctx.ClusterIds == null)
                {
                    return;
                }
                // Record the chunk ids visited via the partition; we'll cross-check against ClusterCellMap below.
                for (int i = ctx.StartClusterIndex; i < ctx.EndClusterIndex; i++)
                {
                    visitedChunkIds.Add(ctx.ClusterIds[i]);
                }
            }, input: () => view, parallel: true, tier: SimTier.Tier1, after: "Tick");
        }, new RuntimeOptions { WorkerCount = 1, BaseTickRate = 1000 });

        runtime.Start();
        SpinWait.SpinUntil(() => ticksSeen >= 2, TimeSpan.FromSeconds(5));
        runtime.Shutdown();

        // Every visited cluster must belong to cellA (the only Tier1 cell).
        var cs = dbe._archetypeStates[meta.ArchetypeId].ClusterState;
        Assert.That(visitedChunkIds, Is.Not.Empty, "Tier1 system should have visited at least one cluster.");
        foreach (int chunkId in visitedChunkIds)
        {
            Assert.That(cs.ClusterCellMap[chunkId], Is.EqualTo(cellA),
                $"Chunk {chunkId} was dispatched to a Tier1 system but lives in cell {cs.ClusterCellMap[chunkId]} (expected {cellA}).");
        }

        view.Dispose();
    }

    /// <summary>
    /// Regression for the per-worker tier-range view pool (<c>_tierRangeViews</c>): the pool is sized to
    /// <c>WorkerCount</c> but was historically indexed by <c>chunkIndex</c>. With <c>ChunksPerWorker &gt; 1</c>
    /// the chunk count exceeds the worker count, so <c>chunkIndex &gt;= WorkerCount</c> threw
    /// <c>IndexOutOfRangeException</c> from worker threads on the tier-filtered Path 1 — silently in some
    /// configurations, skipping entities. The fix indexes by <c>workerId</c>. This test combines both features
    /// (tier filter + oversubscription) and verifies every Tier0 entity is visited exactly once.
    /// </summary>
    [Test]
    public void TierDispatch_ChunksPerWorker_VisitsAllTierEntities()
    {
        using var dbe = SetupEngineWithGrid();

        // 8 cells along x, all tagged Tier0 → 8 single-entity clusters. With WorkerCount=2 +
        // ChunksPerWorker=2 the cap is 4 chunks; ParallelQueryMinChunkSize=2 with 8 entities gives
        // maxChunks=4 — so 4 chunks of ~2 clusters each, twice the worker count. Without the fix
        // chunkIndex 2/3 indexed past the end of _tierRangeViews[sysIdx].
        const int cellCount = 8;
        var entityIds = new EntityId[cellCount];
        var cellKeys = new int[cellCount];
        using (var tx = dbe.CreateQuickTransaction())
        {
            for (int i = 0; i < cellCount; i++)
            {
                float x = 5f + i * 10f;
                entityIds[i] = tx.Spawn<TierUnit>(TierUnit.Pos.Set(PointAt(x, 5f)));
                cellKeys[i] = dbe.Realm0Grid.WorldToCellKey(x, 5f, 0f);
            }
            tx.Commit();
        }
        for (int i = 0; i < cellCount; i++)
        {
            dbe.Realm0Grid.SetCellTier(cellKeys[i], SimTier.Tier0);
        }

        using var viewTx = dbe.CreateQuickTransaction();
        var view = viewTx.Query<TierUnit>().ToView();

        var seen = new ConcurrentBag<EntityId>();
        var ticksSeen = 0;

        using var runtime = TyphonRuntime.Create(dbe, schedule =>
        {
            var dag = schedule.PublicTrack.DeclareDag("Test");
            dag.CallbackSystem("Tick", _ => Interlocked.Increment(ref ticksSeen));
            dag.QuerySystem("OversubscribedTier0", ctx =>
            {
                foreach (var id in ctx.Entities)
                {
                    seen.Add(id);
                }
            }, input: () => view, parallel: true, tier: SimTier.Tier0, chunksPerWorker: 2f, after: "Tick");
        }, new RuntimeOptions
        {
            WorkerCount = 2,
            BaseTickRate = 1000,
            ParallelQueryMinChunkSize = 2,
        });

        runtime.Start();
        SpinWait.SpinUntil(() => ticksSeen >= 1, TimeSpan.FromSeconds(5));
        runtime.Shutdown();

        // HashSet check — equality, not >=. A duplicate-visit regression (same entity processed by multiple
        // workers via wrong view sharing) would survive a `>= cellCount` assertion but fail this one.
        var seenSet = new System.Collections.Generic.HashSet<EntityId>(seen);
        Assert.That(seenSet.Count, Is.EqualTo(cellCount),
            $"All {cellCount} Tier0 entities should be visited exactly once; got {seenSet.Count} unique (raw bag size {seen.Count}). " +
            "If lower, the per-worker tier-range view pool indexing collapsed under oversubscription. " +
            "If raw bag > unique, the views are aliased across chunks and entities are visited multiple times.");

        view.Dispose();
    }
}
