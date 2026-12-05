using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests;

[Component("Typhon.Test.Spatial.MaskTag", 1, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential)]
public struct SpatialMaskTag
{
    public int Value;
    public int Pad;
}

// Three archetypes sharing the SpatialShip index: a base, a subtype of it, and an unrelated decoy. QueryExact<base> admits the base alone,
// Query<base> the base and the subtype; neither admits the decoy (#1758).
[Archetype]
partial class SpatialMaskBaseArch : Archetype<SpatialMaskBaseArch>
{
    public static readonly Comp<SpatialShip> Ship = Register<SpatialShip>();
    public static readonly Comp<SpatialMaskTag> Tag = Register<SpatialMaskTag>();
}

[Archetype]
partial class SpatialMaskDerivedArch : Archetype<SpatialMaskDerivedArch, SpatialMaskBaseArch>
{
    public static readonly Comp<SpatialName> Name = Register<SpatialName>();
}

[Archetype]
partial class SpatialMaskDecoyArch : Archetype<SpatialMaskDecoyArch>
{
    public static readonly Comp<SpatialShip> Ship = Register<SpatialShip>();
}

/// <summary>
/// A spatial query walks only the spatial indexes of the archetypes its mask admits (#1758), and a spatial pull view's refresh allocates no result set
/// (#1759).
/// </summary>
class SpatialArchetypeMaskTests : TestBase<SpatialArchetypeMaskTests>
{
    private const int DecoyCount = 512;

    private DatabaseEngine SetupEngine()
    {
        var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        dbe.RegisterComponentFromAccessor<SpatialShip>();
        dbe.RegisterComponentFromAccessor<SpatialName>();
        dbe.RegisterComponentFromAccessor<SpatialMaskTag>();
        dbe.ConfigureSpatialGrid(SpatialGridConfig.Flat(worldMin: new Vector2(-10_000, -10_000), worldMax: new Vector2(10_000, 10_000), cellSize: 100f));
        dbe.InitializeArchetypes();
        return dbe;
    }

    private static SpatialShip Ship(float x) => new() { Bounds = new AABB3F { MinX = x, MinY = 10, MinZ = 0, MaxX = x + 1, MaxY = 11, MaxZ = 1 }, Speed = 1f };

    /// <summary>One base, one derived and <see cref="DecoyCount"/> decoys, every one in the same box, then a fence.</summary>
    private static (EntityId Base, EntityId Derived) Populate(DatabaseEngine dbe)
    {
        EntityId b, d;
        using (var t = dbe.CreateQuickTransaction())
        {
            b = t.Spawn<SpatialMaskBaseArch>(SpatialMaskBaseArch.Ship.Set(Ship(10)), SpatialMaskBaseArch.Tag.Set(new SpatialMaskTag { Value = 1 }));
            d = t.Spawn<SpatialMaskDerivedArch>(SpatialMaskBaseArch.Ship.Set(Ship(10)), SpatialMaskBaseArch.Tag.Set(new SpatialMaskTag { Value = 2 }),
                SpatialMaskDerivedArch.Name.Set(new SpatialName { Id = 2 }));
            for (var i = 0; i < DecoyCount; i++)
            {
                t.Spawn<SpatialMaskDecoyArch>(SpatialMaskDecoyArch.Ship.Set(Ship(10)));
            }

            t.Commit();
        }

        dbe.WriteTickFence(1);
        return (b, d);
    }

    private static SpatialMigrationTelemetry Telemetry<TArch>(DatabaseEngine dbe) where TArch : class
        => dbe.GetSpatialTelemetry(ArchetypeRegistry.GetMetadata<TArch>().ArchetypeId);

    /// <summary>
    /// An exact query over the base answers one row and opens nothing of the decoy archetype: it walked the decoy's index whole — every cluster, every
    /// candidate — and discarded the hits by routing id after.
    /// </summary>
    [Test]
    [VerifiesRule("SQ-09")]
    public void AnExactSpatialQuery_DoesNotWalkAnExcludedArchetypesIndex()
    {
        using var dbe = SetupEngine();
        var (b, _) = Populate(dbe);

        using (var reader = dbe.CreateQuickTransaction())
        {
            var found = reader.QueryExact<SpatialMaskBaseArch>().WhereInAABB<SpatialShip>(0, 0, -1, 20, 20, 2).Execute();
            Assert.That(found, Is.EquivalentTo(new[] { b }));
            Assert.That(reader.QueryExact<SpatialMaskBaseArch>().WhereNearby<SpatialShip>(10, 10, 0, 5).Count(), Is.EqualTo(1));
            Assert.That(reader.QueryExact<SpatialMaskBaseArch>().WhereNearby<SpatialShip>(10, 10, 0, 5).Any(), Is.True);
        }

        dbe.WriteTickFence(2);   // the fence takes the query counters' delta (SO-02)

        var decoy = Telemetry<SpatialMaskDecoyArch>(dbe);
        Assert.That(decoy.QueryClustersOpened, Is.Zero, "no cluster of the excluded archetype opened");
        Assert.That(decoy.QueryCandidates, Is.Zero, "no candidate of the excluded archetype tested");
        Assert.That(Telemetry<SpatialMaskDerivedArch>(dbe).QueryClustersOpened, Is.Zero, "QueryExact excludes the subtype too");
        Assert.That(Telemetry<SpatialMaskBaseArch>(dbe).QueryClustersOpened, Is.GreaterThan(0), "the admitted archetype was walked");
    }

    /// <summary>A polymorphic query still visits every subtype its mask admits, and still not the decoy.</summary>
    [Test]
    [VerifiesRule("SQ-09")]
    public void APolymorphicSpatialQuery_VisitsEverySubtype_AndNotTheDecoy()
    {
        using var dbe = SetupEngine();
        var (b, d) = Populate(dbe);

        using (var reader = dbe.CreateQuickTransaction())
        {
            Assert.That(reader.Query<SpatialMaskBaseArch>().WhereInAABB<SpatialShip>(0, 0, -1, 20, 20, 2).Execute(), Is.EquivalentTo(new[] { b, d }));
        }

        dbe.WriteTickFence(2);   // the fence takes the query counters' delta (SO-02): the only query of this tick is the polymorphic one
        Assert.That(Telemetry<SpatialMaskBaseArch>(dbe).QueryClustersOpened, Is.GreaterThan(0));
        Assert.That(Telemetry<SpatialMaskDerivedArch>(dbe).QueryClustersOpened, Is.GreaterThan(0), "the subtype is visited");
        Assert.That(Telemetry<SpatialMaskDecoyArch>(dbe).QueryClustersOpened, Is.Zero, "the decoy, outside the hierarchy, is not");
        Assert.That(Telemetry<SpatialMaskDecoyArch>(dbe).QueryCandidates, Is.Zero);
    }

    /// <summary>A spatial predicate on a navigation's source query is refused at NavigateField (#1741): neither the navigation nor its view applied it.
    /// </summary>
    [Test]
    public void NavigateField_OnASpatialQuery_Throws()
    {
        using var dbe = SetupEngine();
        using var tx = dbe.CreateQuickTransaction();
        var q = tx.QueryExact<SpatialMaskDerivedArch>().WhereInAABB<SpatialShip>(0, 0, -1, 20, 20, 2);
        Assert.Throws<NotSupportedException>(() => q.NavigateField<SpatialName, SpatialShip>(n => n.Id));
    }

    /// <summary>
    /// A spatial pull view re-executes its query on every refresh. With stable content a warm refresh allocates nothing: Execute allocated a result-sized
    /// set, then handed the spatial path nothing and let it allocate its own (#1759) — two sets per refresh, 195 KB at 4 096 entities.
    /// </summary>
    [Test]
    public void AWarmSpatialPullViewRefresh_AllocatesNothing()
    {
        using var dbe = SetupEngine();
        Populate(dbe);

        using var reader = dbe.CreateQuickTransaction();
        using var view = reader.Query<SpatialMaskDecoyArch>().WhereInAABB<SpatialShip>(0, 0, -1, 20, 20, 2).ToView();
        for (var i = 0; i < 3; i++)
        {
            view.Refresh(reader);   // warm: the first refresh sizes the view's scratch, JIT and pools settle
        }

        Assert.That(view.Count, Is.EqualTo(DecoyCount));
        const int refreshes = 20;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < refreshes; i++)
        {
            view.Refresh(reader);
        }

        var perRefresh = (GC.GetAllocatedBytesForCurrentThread() - before) / refreshes;
        var delta = view.GetDelta();
        Assert.That(view.Count, Is.EqualTo(DecoyCount));
        Assert.That(delta.Added.Count + delta.Removed.Count, Is.Zero, "stable content");

        // Nothing at all: a result set for 512 entities is ~10 KB, and the delta caches' empty enumerations were two iterators a refresh.
        Assert.That(perRefresh, Is.Zero, $"a warm refresh allocated {perRefresh} bytes");
    }
}
