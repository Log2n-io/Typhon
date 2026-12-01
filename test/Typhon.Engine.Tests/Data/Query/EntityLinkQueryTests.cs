using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests;

// ═══════════════════════════════════════════════════════════════════════
// Fixtures: the FK-on-child pattern of design/Ecs/08-entity-relationships.md, with the reference held the way that doc models it — an
// [Index]ed EntityLink<T> field — in each storage mode, plus a unique link (1:1) and a bare EntityId reference (polymorphic).
// ═══════════════════════════════════════════════════════════════════════

[Component("Typhon.Test.Elq.Owner", 1)]
[StructLayout(LayoutKind.Sequential)]
struct ElqOwner
{
    [Index(AllowMultiple = true)] public int Age;
    public int _pad;
}

[Component("Typhon.Test.Elq.ItemV", 1)]
[StructLayout(LayoutKind.Sequential, Pack = 4)]
struct ElqItemV
{
    [Index(AllowMultiple = true)] public EntityLink<ElqOwnerArch> Owner;
    [Index(AllowMultiple = true)] public int Weight;   // a navigation's source predicate reads an index too
}

[Component("Typhon.Test.Elq.ItemSv", 1, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential, Pack = 4)]
struct ElqItemSv
{
    [Index(AllowMultiple = true)] public EntityLink<ElqOwnerArch> Owner;
    [Index(AllowMultiple = true)] public int Weight;   // a navigation's source predicate reads an index too
}

[Component("Typhon.Test.Elq.ItemTr", 1, StorageMode = StorageMode.Transient)]
[StructLayout(LayoutKind.Sequential, Pack = 4)]
struct ElqItemTr
{
    [Index(AllowMultiple = true)] public EntityLink<ElqOwnerArch> Owner;
    public int Weight;
}

[Component("Typhon.Test.Elq.Claim", 1)]
[StructLayout(LayoutKind.Sequential, Pack = 4)]
struct ElqClaim
{
    [Index] public EntityLink<ElqOwnerArch> Holder;
    public int Rank;
}

[Component("Typhon.Test.Elq.Ref", 1)]
[StructLayout(LayoutKind.Sequential, Pack = 4)]
struct ElqRef
{
    [Index(AllowMultiple = true)] public EntityId Target;
    public int Kind;
}

[Component("Typhon.Test.Elq.Unrelated", 1)]
[StructLayout(LayoutKind.Sequential)]
struct ElqUnrelated
{
    public int Value;
    public int _pad;
}

// A derived owner archetype carrying a component its base lacks: a link to the base can point at it (polymorphic link).
[Component("Typhon.Test.Elq.Vip", 1)]
[StructLayout(LayoutKind.Sequential)]
struct ElqVip
{
    [Index(AllowMultiple = true)] public int Tier;
    public int _pad;
}

// A bare EntityId FK names its target component with [ForeignKey], as a long one does.
[Component("Typhon.Test.Elq.FkRef", 1)]
[StructLayout(LayoutKind.Sequential, Pack = 4)]
struct ElqFkRef
{
    [Index(AllowMultiple = true), ForeignKey(typeof(ElqOwner))] public EntityId Target;
    public int Kind;
}

[Archetype]
class ElqOwnerArch : Archetype<ElqOwnerArch>
{
    public static readonly Comp<ElqOwner> Owner = Register<ElqOwner>();
}

[Archetype]
class ElqVipOwnerArch : Archetype<ElqVipOwnerArch, ElqOwnerArch>
{
    public static readonly Comp<ElqVip> Vip = Register<ElqVip>();
}

[Archetype]
class ElqFkRefArch : Archetype<ElqFkRefArch>
{
    public static readonly Comp<ElqFkRef> Ref = Register<ElqFkRef>();
}

[Archetype]
class ElqItemVArch : Archetype<ElqItemVArch>
{
    public static readonly Comp<ElqItemV> Item = Register<ElqItemV>();
}

[Archetype]
class ElqItemSvArch : Archetype<ElqItemSvArch>
{
    public static readonly Comp<ElqItemSv> Item = Register<ElqItemSv>();
}

[Archetype]
class ElqItemTrArch : Archetype<ElqItemTrArch>
{
    public static readonly Comp<ElqItemTr> Item = Register<ElqItemTr>();
}

[Archetype]
class ElqClaimArch : Archetype<ElqClaimArch>
{
    public static readonly Comp<ElqClaim> Claim = Register<ElqClaim>();
}

[Archetype]
class ElqRefArch : Archetype<ElqRefArch>
{
    public static readonly Comp<ElqRef> Ref = Register<ElqRef>();
}

[Archetype]
class ElqUnrelatedArch : Archetype<ElqUnrelatedArch>
{
    public static readonly Comp<ElqUnrelated> Unrelated = Register<ElqUnrelated>();
}

/// <summary>
/// Every way to query an <see cref="EntityLink{T}"/> or <see cref="EntityId"/> field reads its index (QCLAUSE-03). Every engine test of the FK index used
/// to declare the reference as a <c>long</c>: an <c>EntityLink&lt;T&gt;</c>, the type the relationships design prescribes, threw InvalidCastException from
/// <c>WhereField</c>, could not be named by <c>NavigateField</c>, and the documented <c>i.Owner == bagId</c> did not compile.
/// </summary>
[TestFixture]
[NonParallelizable]   // QueryPathProbe.Forced must not leak into another test on this worker
class EntityLinkQueryTests : TestBase<EntityLinkQueryTests>
{
    public enum Shape { Versioned, SingleVersion, Transient }

    private DatabaseEngine SetupEngine()
    {
        var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        dbe.RegisterComponentFromAccessor<ElqOwner>();
        dbe.RegisterComponentFromAccessor<ElqItemV>();
        dbe.RegisterComponentFromAccessor<ElqItemSv>();
        dbe.RegisterComponentFromAccessor<ElqItemTr>();
        dbe.RegisterComponentFromAccessor<ElqClaim>();
        dbe.RegisterComponentFromAccessor<ElqRef>();
        dbe.RegisterComponentFromAccessor<ElqUnrelated>();
        dbe.RegisterComponentFromAccessor<ElqVip>();
        dbe.RegisterComponentFromAccessor<ElqFkRef>();
        dbe.InitializeArchetypes();
        return dbe;
    }

    [TearDown]
    public void ResetProbe() => QueryPathProbe.Reset();

    private static EntityId SpawnOwner(Transaction tx, int age) => tx.Spawn<ElqOwnerArch>(ElqOwnerArch.Owner.Set(new ElqOwner { Age = age }));

    private static EntityLink<ElqVipOwnerArch> SpawnVip(Transaction tx, int age, int tier) =>
        tx.Spawn<ElqVipOwnerArch>(ElqOwnerArch.Owner.Set(new ElqOwner { Age = age }), ElqVipOwnerArch.Vip.Set(new ElqVip { Tier = tier }));

    private static EntityId SpawnItem(Transaction tx, Shape shape, EntityLink<ElqOwnerArch> owner, int weight) => shape switch
    {
        Shape.Versioned => tx.Spawn<ElqItemVArch>(ElqItemVArch.Item.Set(new ElqItemV { Owner = owner, Weight = weight })),
        Shape.SingleVersion => tx.Spawn<ElqItemSvArch>(ElqItemSvArch.Item.Set(new ElqItemSv { Owner = owner, Weight = weight })),
        _ => tx.Spawn<ElqItemTrArch>(ElqItemTrArch.Item.Set(new ElqItemTr { Owner = owner, Weight = weight }))
    };

    /// <summary>The WhereField terminal for one shape, written as a caller writes it: the field compared with a link.</summary>
    private static HashSet<EntityId> ItemsWhere(Transaction tx, Shape shape, EntityLink<ElqOwnerArch> owner, bool equal) => shape switch
    {
        Shape.Versioned => equal
            ? tx.Query<ElqItemVArch>().WhereField<ElqItemV>(i => i.Owner == owner).Execute()
            : tx.Query<ElqItemVArch>().WhereField<ElqItemV>(i => i.Owner != owner).Execute(),
        Shape.SingleVersion => equal
            ? tx.Query<ElqItemSvArch>().WhereField<ElqItemSv>(i => i.Owner == owner).Execute()
            : tx.Query<ElqItemSvArch>().WhereField<ElqItemSv>(i => i.Owner != owner).Execute(),
        _ => equal
            ? tx.Query<ElqItemTrArch>().WhereField<ElqItemTr>(i => i.Owner == owner).Execute()
            : tx.Query<ElqItemTrArch>().WhereField<ElqItemTr>(i => i.Owner != owner).Execute()
    };

    // ═══════════════════════════════════════════════════════════════════════
    // WhereField
    // ═══════════════════════════════════════════════════════════════════════

    [TestCase(Shape.Versioned)]
    [TestCase(Shape.SingleVersion)]
    [TestCase(Shape.Transient)]
    [VerifiesRule("QCLAUSE-03")]
    public void WhereField_OnALinkField_SelectsTheEntitiesHoldingThatLink(Shape shape)
    {
        using var dbe = SetupEngine();
        using var tx = dbe.CreateQuickTransaction();
        var a = SpawnOwner(tx, 40);
        var b = SpawnOwner(tx, 20);
        var ofA = new[] { SpawnItem(tx, shape, a, 1), SpawnItem(tx, shape, a, 2), SpawnItem(tx, shape, a, 3) };
        var ofB = SpawnItem(tx, shape, b, 4);
        var orphan = SpawnItem(tx, shape, EntityLink<ElqOwnerArch>.Null, 5);
        Assert.That(tx.Commit(), Is.True);

        using var q = dbe.CreateQuickTransaction();
        Assert.That(ItemsWhere(q, shape, a, equal: true), Is.EquivalentTo(ofA));
        Assert.That(ItemsWhere(q, shape, b, equal: true), Is.EquivalentTo(new[] { ofB }));
        Assert.That(ItemsWhere(q, shape, a, equal: false), Is.EquivalentTo(new[] { ofB, orphan }));
        Assert.That(ItemsWhere(q, shape, EntityLink<ElqOwnerArch>.Null, equal: true), Is.EquivalentTo(new[] { orphan }), "a null link is a key like any other");
    }

    [TestCase(Shape.Versioned)]
    [TestCase(Shape.SingleVersion)]
    [VerifiesRule("QCLAUSE-03")]
    public void WhereField_OnALinkField_SeeksTheIndex(Shape shape)
    {
        using var dbe = SetupEngine();
        using var tx = dbe.CreateQuickTransaction();
        var a = SpawnOwner(tx, 40);
        var b = SpawnOwner(tx, 20);
        for (var i = 0; i < 20; i++)
        {
            SpawnItem(tx, shape, i < 5 ? a : b, i);
        }
        Assert.That(tx.Commit(), Is.True);

        using var q = dbe.CreateQuickTransaction();
        QueryPathProbe.Forced = ClusterScanPath.Selective;
        EntityLink<ElqOwnerArch> owner = a;
        var explained = shape == Shape.Versioned
            ? q.Query<ElqItemVArch>().WhereField<ElqItemV>(i => i.Owner == owner).Explain()
            : q.Query<ElqItemSvArch>().WhereField<ElqItemSv>(i => i.Owner == owner).Explain();
        var entry = explained.Archetypes.Single();
        Assert.That(entry.Path, Is.EqualTo(QueryAccessPath.IndexSeek), explained.ToString());
        Assert.That(entry.Index, Is.EqualTo(shape == Shape.Versioned ? "Typhon.Test.Elq.ItemV.Owner" : "Typhon.Test.Elq.ItemSv.Owner"));
        Assert.That(explained.ResultCount, Is.EqualTo(5));
    }

    [Test]
    [VerifiesRule("QCLAUSE-03")]
    public void WhereField_EverySpellingOfALinkComparison_SelectsTheSameRows()
    {
        using var dbe = SetupEngine();
        using var tx = dbe.CreateQuickTransaction();
        var bagId = SpawnOwner(tx, 40);
        var other = SpawnOwner(tx, 20);
        var expected = new[] { SpawnItem(tx, Shape.Versioned, bagId, 1), SpawnItem(tx, Shape.Versioned, bagId, 2) };
        SpawnItem(tx, Shape.Versioned, other, 3);
        Assert.That(tx.Commit(), Is.True);

        using var q = dbe.CreateQuickTransaction();
        EntityLink<ElqOwnerArch> link = bagId;
        var spellings = new (string Name, Func<HashSet<EntityId>> Run)[]
        {
            ("link == captured link", () => q.Query<ElqItemVArch>().WhereField<ElqItemV>(i => i.Owner == link).Execute()),
            ("link == captured EntityId (the design doc's form)", () => q.Query<ElqItemVArch>().WhereField<ElqItemV>(i => i.Owner == bagId).Execute()),
            ("EntityId == link (operands swapped)", () => q.Query<ElqItemVArch>().WhereField<ElqItemV>(i => bagId == i.Owner).Execute()),
            ("link.Id == EntityId", () => q.Query<ElqItemVArch>().WhereField<ElqItemV>(i => i.Owner.Id == bagId).Execute()),
            ("(EntityId)link == EntityId", () => q.Query<ElqItemVArch>().WhereField<ElqItemV>(i => (EntityId)i.Owner == bagId).Execute()),
            ("link == (EntityLink<T>)EntityId", () => q.Query<ElqItemVArch>().WhereField<ElqItemV>(i => i.Owner == (EntityLink<ElqOwnerArch>)bagId).Execute()),
            ("link == captured link.Id", () => q.Query<ElqItemVArch>().WhereField<ElqItemV>(i => i.Owner == link.Id).Execute()),
            ("Where(Func), the per-entity reference", () => q.Query<ElqItemVArch>().Where<ElqItemV>(i => i.Owner == bagId).Execute()),
        };

        foreach (var (name, run) in spellings)
        {
            Assert.That(run(), Is.EquivalentTo(expected), name);
        }
        Assert.That(q.Query<ElqItemVArch>().WhereField<ElqItemV>(i => i.Owner == bagId).Count(), Is.EqualTo(2));
        Assert.That(q.Query<ElqItemVArch>().WhereField<ElqItemV>(i => i.Owner == bagId).Any(), Is.True);
    }

    [Test]
    [VerifiesRule("QCLAUSE-03")]
    public void WhereField_OnALinkField_CountsTheTransactionsOwnSpawnsWithTheCommittedRows()
    {
        using var dbe = SetupEngine();
        EntityId a, committed;
        using (var tx = dbe.CreateQuickTransaction())
        {
            a = SpawnOwner(tx, 40);
            committed = SpawnItem(tx, Shape.Versioned, a, 1);
            Assert.That(tx.Commit(), Is.True);
        }

        using var q = dbe.CreateQuickTransaction();
        var pending = SpawnItem(q, Shape.Versioned, a, 2);
        SpawnItem(q, Shape.Versioned, EntityLink<ElqOwnerArch>.Null, 3);

        Assert.That(q.Query<ElqItemVArch>().WhereField<ElqItemV>(i => i.Owner == a).Execute(), Is.EquivalentTo(new[] { committed, pending }));
    }

    [Test]
    [VerifiesRule("QCLAUSE-03")]
    public void WhereField_OnAUniqueLink_FindsItsOneHolder()
    {
        using var dbe = SetupEngine();
        using var tx = dbe.CreateQuickTransaction();
        var a = SpawnOwner(tx, 40);
        var b = SpawnOwner(tx, 20);
        var claimA = tx.Spawn<ElqClaimArch>(ElqClaimArch.Claim.Set(new ElqClaim { Holder = a, Rank = 1 }));
        tx.Spawn<ElqClaimArch>(ElqClaimArch.Claim.Set(new ElqClaim { Holder = b, Rank = 2 }));
        Assert.That(tx.Commit(), Is.True);

        using var q = dbe.CreateQuickTransaction();
        Assert.That(q.Query<ElqClaimArch>().WhereField<ElqClaim>(c => c.Holder == a).Execute(), Is.EquivalentTo(new[] { claimA }));
    }

    [Test]
    [VerifiesRule("QCLAUSE-03")]
    public void WhereField_OnABareEntityIdField_SelectsTheEntitiesHoldingThatId()
    {
        using var dbe = SetupEngine();
        using var tx = dbe.CreateQuickTransaction();
        var owner = SpawnOwner(tx, 40);
        var unrelated = tx.Spawn<ElqUnrelatedArch>(ElqUnrelatedArch.Unrelated.Set(new ElqUnrelated { Value = 7 }));
        var toOwner = tx.Spawn<ElqRefArch>(ElqRefArch.Ref.Set(new ElqRef { Target = owner, Kind = 1 }));
        var toUnrelated = tx.Spawn<ElqRefArch>(ElqRefArch.Ref.Set(new ElqRef { Target = unrelated, Kind = 2 }));
        Assert.That(tx.Commit(), Is.True);

        using var q = dbe.CreateQuickTransaction();
        Assert.That(q.Query<ElqRefArch>().WhereField<ElqRef>(r => r.Target == owner).Execute(), Is.EquivalentTo(new[] { toOwner }));
        Assert.That(q.Query<ElqRefArch>().WhereField<ElqRef>(r => r.Target != owner).Execute(), Is.EquivalentTo(new[] { toUnrelated }));
    }

    // ═══════════════════════════════════════════════════════════════════════
    // ToView — an incremental view over a link predicate
    // ═══════════════════════════════════════════════════════════════════════

    [TestCase(Shape.Versioned)]
    [TestCase(Shape.SingleVersion)]
    [VerifiesRule("QCLAUSE-03")]
    public void ToView_OverALinkPredicate_FollowsAnItemMovedToAnotherOwnerAndANewItem(Shape shape)
    {
        using var dbe = SetupEngine();
        EntityId a, b, moved, kept;
        using (var tx = dbe.CreateQuickTransaction())
        {
            a = SpawnOwner(tx, 40);
            b = SpawnOwner(tx, 20);
            moved = SpawnItem(tx, shape, a, 1);
            kept = SpawnItem(tx, shape, a, 2);
            Assert.That(tx.Commit(), Is.True);
        }

        using var txView = dbe.CreateQuickTransaction();
        using ViewBase view = shape == Shape.Versioned
            ? txView.Query<ElqItemVArch>().WhereField<ElqItemV>(i => i.Owner == a).ToView()
            : txView.Query<ElqItemSvArch>().WhereField<ElqItemSv>(i => i.Owner == a).ToView();
        Assert.That(view.Count, Is.EqualTo(2));

        EntityId added;
        using (var tx = dbe.CreateQuickTransaction())
        {
            if (shape == Shape.Versioned)
            {
                tx.OpenMut(moved).Set(ElqItemVArch.Item, new ElqItemV { Owner = b, Weight = 1 });
            }
            else
            {
                tx.OpenMut(moved).Set(ElqItemSvArch.Item, new ElqItemSv { Owner = b, Weight = 1 });
            }
            added = SpawnItem(tx, shape, a, 3);
            Assert.That(tx.Commit(), Is.True);
        }

        using (var txR = dbe.CreateQuickTransaction())
        {
            view.Refresh(txR);
        }
        Assert.That(view.Contains((long)kept.RawValue), Is.True);
        Assert.That(view.Contains((long)added.RawValue), Is.True, "an entity spawned with the link enters the view");
        Assert.That(view.Contains((long)moved.RawValue), Is.False, "an entity whose link moved to another owner leaves the view");
        Assert.That(view.Count, Is.EqualTo(2));
    }

    // ═══════════════════════════════════════════════════════════════════════
    // NavigateField — a join over a link field
    // ═══════════════════════════════════════════════════════════════════════

    [TestCase(Shape.Versioned)]
    [TestCase(Shape.SingleVersion)]
    [VerifiesRule("QCLAUSE-03")]
    public void NavigateField_OverALinkField_JoinsOnTheLinkedEntity(Shape shape)
    {
        using var dbe = SetupEngine();
        EntityId old, young;
        EntityId[] ofOld;
        using (var tx = dbe.CreateQuickTransaction())
        {
            old = SpawnOwner(tx, 40);
            young = SpawnOwner(tx, 20);
            ofOld = [SpawnItem(tx, shape, old, 1), SpawnItem(tx, shape, old, 9)];
            SpawnItem(tx, shape, young, 1);
            SpawnItem(tx, shape, EntityLink<ElqOwnerArch>.Null, 1);
            Assert.That(tx.Commit(), Is.True);
        }

        using var q = dbe.CreateQuickTransaction();
        var joined = shape == Shape.Versioned
            ? q.Query<ElqItemVArch>().NavigateField<ElqItemV, ElqOwner>(i => i.Owner).Where((i, o) => o.Age > 30).Execute()
            : q.Query<ElqItemSvArch>().NavigateField<ElqItemSv, ElqOwner>(i => i.Owner).Where((i, o) => o.Age > 30).Execute();
        Assert.That(joined, Is.EquivalentTo(ofOld));

        var withSource = shape == Shape.Versioned
            ? q.Query<ElqItemVArch>().NavigateField<ElqItemV, ElqOwner>(i => i.Owner).Where((i, o) => i.Weight > 5 && o.Age > 30).Execute()
            : q.Query<ElqItemSvArch>().NavigateField<ElqItemSv, ElqOwner>(i => i.Owner).Where((i, o) => i.Weight > 5 && o.Age > 30).Execute();
        Assert.That(withSource, Is.EquivalentTo(new[] { ofOld[1] }));
    }

    [Test]
    [VerifiesRule("QCLAUSE-03")]
    public void NavigateField_OverALinkField_ToViewAdmitsANewReferrer()
    {
        using var dbe = SetupEngine();
        EntityId old, first;
        using (var tx = dbe.CreateQuickTransaction())
        {
            old = SpawnOwner(tx, 40);
            first = SpawnItem(tx, Shape.Versioned, old, 1);
            Assert.That(tx.Commit(), Is.True);
        }

        using var txView = dbe.CreateQuickTransaction();
        using var view = txView.Query<ElqItemVArch>().NavigateField<ElqItemV, ElqOwner>(i => i.Owner).Where((i, o) => o.Age > 30).ToView();
        Assert.That(view.Contains((long)first.RawValue), Is.True);

        EntityId second;
        using (var tx = dbe.CreateQuickTransaction())
        {
            second = SpawnItem(tx, Shape.Versioned, old, 2);
            Assert.That(tx.Commit(), Is.True);
        }

        using (var txR = dbe.CreateQuickTransaction())
        {
            view.Refresh(txR);
        }
        Assert.That(view.Count, Is.EqualTo(2));
        Assert.That(view.Contains((long)second.RawValue), Is.True);
    }

    [Test]
    [VerifiesRule("QCLAUSE-03")]
    public void NavigateField_ToAComponentNoLinkTargetCarries_Throws()
    {
        using var dbe = SetupEngine();
        using var q = dbe.CreateQuickTransaction();

        // Raised at the clause (QCLAUSE-02), before any Where/Execute/ToView.
        var ex = Assert.Throws<InvalidOperationException>(() => q.Query<ElqItemVArch>().NavigateField<ElqItemV, ElqUnrelated>(i => i.Owner));
        Assert.That(ex.Message, Does.Contain("no archetype the link can point at carries ElqUnrelated"));
    }

    // ═══════════════════════════════════════════════════════════════════════
    // Polymorphic links, cross-type comparisons, OR, bare EntityId FKs, the join's target side
    // ═══════════════════════════════════════════════════════════════════════

    [TestCase(false)]
    [TestCase(true)]
    [VerifiesRule("QCLAUSE-03")]
    public void WhereField_ComparingALinkWithALinkOfADerivedArchetype_AgreesOnCommittedAndPendingRows(bool castForm)
    {
        using var dbe = SetupEngine();
        EntityLink<ElqVipOwnerArch> vip;
        EntityId committed;
        using (var tx = dbe.CreateQuickTransaction())
        {
            vip = SpawnVip(tx, 50, 3);
            committed = SpawnItem(tx, Shape.Versioned, vip.Id, 1);
            SpawnItem(tx, Shape.Versioned, SpawnOwner(tx, 20), 2);
            Assert.That(tx.Commit(), Is.True);
        }

        // `i.Owner == vip` is ambiguous in C# (EntityLink<ElqOwnerArch> against EntityLink<ElqVipOwnerArch>), so a caller writes one of these. The
        // transaction holds a pending spawn of the queried archetype, so the pending filter compiled from the parsed constant runs too.
        using var q = dbe.CreateQuickTransaction();
        var pending = SpawnItem(q, Shape.Versioned, vip.Id, 3);
        var rows = castForm
            ? q.Query<ElqItemVArch>().WhereField<ElqItemV>(i => (EntityId)i.Owner == vip).Execute()
            : q.Query<ElqItemVArch>().WhereField<ElqItemV>(i => i.Owner.Id == vip).Execute();
        Assert.That(rows, Is.EquivalentTo(new[] { committed, pending }));
    }

    [Test]
    [VerifiesRule("QCLAUSE-03")]
    public void WhereField_OnABareEntityIdField_ComparedWithANullableId_SelectsAsCSharpDoes()
    {
        using var dbe = SetupEngine();
        EntityId owner, toOwner;
        using (var tx = dbe.CreateQuickTransaction())
        {
            owner = SpawnOwner(tx, 40);
            toOwner = tx.Spawn<ElqRefArch>(ElqRefArch.Ref.Set(new ElqRef { Target = owner, Kind = 1 }));
            tx.Spawn<ElqRefArch>(ElqRefArch.Ref.Set(new ElqRef { Target = SpawnOwner(tx, 20), Kind = 2 }));
            Assert.That(tx.Commit(), Is.True);
        }

        using var q = dbe.CreateQuickTransaction();
        EntityId? some = owner;
        EntityId? none = null;
        Assert.That(q.Query<ElqRefArch>().WhereField<ElqRef>(r => r.Target == some).Execute(), Is.EquivalentTo(new[] { toOwner }));
        Assert.That(q.Query<ElqRefArch>().WhereField<ElqRef>(r => r.Target == none).Execute(), Is.Empty, "a lifted == against null is false");
    }

    [Test]
    [VerifiesRule("QCLAUSE-03")]
    public void ToView_OverAnOrOfLinks_HoldsTheItemsOfEitherOwner()
    {
        using var dbe = SetupEngine();
        EntityId a, b, ofA, ofB;
        using (var tx = dbe.CreateQuickTransaction())
        {
            a = SpawnOwner(tx, 40);
            b = SpawnOwner(tx, 30);
            ofA = SpawnItem(tx, Shape.Versioned, a, 1);
            ofB = SpawnItem(tx, Shape.Versioned, b, 2);
            SpawnItem(tx, Shape.Versioned, SpawnOwner(tx, 20), 3);
            Assert.That(tx.Commit(), Is.True);
        }

        using var txView = dbe.CreateQuickTransaction();
        using var view = txView.Query<ElqItemVArch>().WhereField<ElqItemV>(i => i.Owner == a || i.Owner == b).ToView();
        Assert.That(view.Count, Is.EqualTo(2));
        Assert.That(view.Contains((long)ofA.RawValue) && view.Contains((long)ofB.RawValue), Is.True);

        EntityId added;
        using (var tx = dbe.CreateQuickTransaction())
        {
            added = SpawnItem(tx, Shape.Versioned, b, 4);
            Assert.That(tx.Commit(), Is.True);
        }
        using (var txR = dbe.CreateQuickTransaction())
        {
            view.Refresh(txR);
        }
        Assert.That(view.Contains((long)added.RawValue), Is.True);
        Assert.That(view.Count, Is.EqualTo(3));
    }

    [Test]
    [VerifiesRule("QCLAUSE-03")]
    public void NavigateField_OverALinkToABaseArchetype_JoinsOnAComponentOnlyADerivedArchetypeCarries()
    {
        using var dbe = SetupEngine();
        EntityId ofGoldVip;
        using (var tx = dbe.CreateQuickTransaction())
        {
            ofGoldVip = SpawnItem(tx, Shape.Versioned, SpawnVip(tx, 50, 3).Id, 1);
            SpawnItem(tx, Shape.Versioned, SpawnVip(tx, 50, 1).Id, 2);
            SpawnItem(tx, Shape.Versioned, SpawnOwner(tx, 50), 3);      // a plain owner has no ElqVip: no match, no error
            Assert.That(tx.Commit(), Is.True);
        }

        using var q = dbe.CreateQuickTransaction();
        var joined = q.Query<ElqItemVArch>().NavigateField<ElqItemV, ElqVip>(i => i.Owner).Where((i, v) => v.Tier > 2).Execute();
        Assert.That(joined, Is.EquivalentTo(new[] { ofGoldVip }));
    }

    [Test]
    [VerifiesRule("QCLAUSE-03")]
    public void NavigateField_NamedThroughTheLinksId_RunsTheSameJoin()
    {
        using var dbe = SetupEngine();
        EntityId ofOld;
        using (var tx = dbe.CreateQuickTransaction())
        {
            ofOld = SpawnItem(tx, Shape.Versioned, SpawnOwner(tx, 40), 1);
            SpawnItem(tx, Shape.Versioned, SpawnOwner(tx, 20), 2);
            Assert.That(tx.Commit(), Is.True);
        }

        using var q = dbe.CreateQuickTransaction();
        var joined = q.Query<ElqItemVArch>().NavigateField<ElqItemV, ElqOwner>(i => i.Owner.Id).Where((i, o) => o.Age > 30).Execute();
        Assert.That(joined, Is.EquivalentTo(new[] { ofOld }));
    }

    [Test]
    [VerifiesRule("QCLAUSE-03")]
    public void NavigateField_OverABareEntityIdField_NeedsItsForeignKey()
    {
        using var dbe = SetupEngine();
        EntityId toOld;
        using (var tx = dbe.CreateQuickTransaction())
        {
            toOld = tx.Spawn<ElqFkRefArch>(ElqFkRefArch.Ref.Set(new ElqFkRef { Target = SpawnOwner(tx, 40), Kind = 1 }));
            tx.Spawn<ElqFkRefArch>(ElqFkRefArch.Ref.Set(new ElqFkRef { Target = SpawnOwner(tx, 20), Kind = 2 }));
            Assert.That(tx.Commit(), Is.True);
        }

        using var q = dbe.CreateQuickTransaction();
        var joined = q.Query<ElqFkRefArch>().NavigateField<ElqFkRef, ElqOwner>(r => r.Target).Where((r, o) => o.Age > 30).Execute();
        Assert.That(joined, Is.EquivalentTo(new[] { toOld }));

        // ElqRef.Target is an EntityId with no [ForeignKey]: it names no target, so the join is refused.
        var ex = Assert.Throws<InvalidOperationException>(() =>
            q.Query<ElqRefArch>().NavigateField<ElqRef, ElqOwner>(r => r.Target).Where((r, o) => o.Age > 30).Execute());
        Assert.That(ex.Message, Does.Contain("neither an EntityLink<T> nor marked with [ForeignKey]"));
    }

    [Test]
    [VerifiesRule("QCLAUSE-03")]
    public void NavigateField_OverALinkField_ToViewFollowsTheTargetCrossingThePredicateAndAReKeyedSource()
    {
        using var dbe = SetupEngine();
        EntityId young, old, ofYoung, ofOld;
        using (var tx = dbe.CreateQuickTransaction())
        {
            young = SpawnOwner(tx, 20);
            old = SpawnOwner(tx, 40);
            ofYoung = SpawnItem(tx, Shape.Versioned, young, 1);
            ofOld = SpawnItem(tx, Shape.Versioned, old, 2);
            Assert.That(tx.Commit(), Is.True);
        }

        using var txView = dbe.CreateQuickTransaction();
        using var view = txView.Query<ElqItemVArch>().NavigateField<ElqItemV, ElqOwner>(i => i.Owner).Where((i, o) => o.Age > 30).ToView();
        Assert.That(view.Contains((long)ofOld.RawValue) && !view.Contains((long)ofYoung.RawValue), Is.True);

        // The young owner ages past the threshold: its referrer enters through the link index (target side).
        using (var tx = dbe.CreateQuickTransaction())
        {
            tx.OpenMut(young).Set(ElqOwnerArch.Owner, new ElqOwner { Age = 35 });
            Assert.That(tx.Commit(), Is.True);
        }
        using (var txR = dbe.CreateQuickTransaction())
        {
            view.Refresh(txR);
        }
        Assert.That(view.Contains((long)ofYoung.RawValue), Is.True, "a target crossing the predicate brings its referrers in");

        // The old owner's item is re-keyed to a fresh young owner: it leaves (source side).
        using (var tx = dbe.CreateQuickTransaction())
        {
            var fresh = SpawnOwner(tx, 10);
            tx.OpenMut(ofOld).Set(ElqItemVArch.Item, new ElqItemV { Owner = fresh, Weight = 2 });
            Assert.That(tx.Commit(), Is.True);
        }
        using (var txR = dbe.CreateQuickTransaction())
        {
            view.Refresh(txR);
        }
        Assert.That(view.Contains((long)ofOld.RawValue), Is.False, "a source re-keyed to an owner failing the predicate leaves");
        Assert.That(view.Count, Is.EqualTo(1));
    }
}
