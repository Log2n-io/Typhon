using System;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace Typhon.Engine.Tests;

/// <summary>
/// A pull view re-executes its query on every refresh. The broad shape — a query with an <c>Enabled</c>/<c>Disabled</c> clause and no field predicate —
/// takes <c>EcsQuery.ExecuteBroad</c>; warm, with stable content, its refresh allocates nothing (#1759).
/// </summary>
[TestFixture]
class PullRefreshAllocationTests : TestBase<PullRefreshAllocationTests>
{
    private const int Entities = 256;

    protected override void RegisterComponents(DatabaseEngine dbe)
    {
        base.RegisterComponents(dbe);
        dbe.RegisterComponentFromAccessor<MixNavGuild>();
        dbe.RegisterComponentFromAccessor<MixNavPlayer>();
        dbe.RegisterComponentFromAccessor<MixNavTag>();
        dbe.RegisterComponentFromAccessor<PolyNavExtra>();
    }

    private DatabaseEngine SetupPopulated()
    {
        var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        using (var tx = dbe.CreateQuickTransaction())
        {
            for (var i = 0; i < Entities; i++)
            {
                tx.Spawn<MixNavPlayerArch>(MixNavPlayerArch.Player.Set(new MixNavPlayer(0, i)), MixNavPlayerArch.Tag.Set(new MixNavTag(i)));
            }

            tx.Commit();
        }

        dbe.WriteTickFence(1);
        return dbe;
    }

    /// <summary>Bytes a warm refresh allocates, averaged over 20, after asserting the view stayed stable.</summary>
    private static long WarmRefreshBytes(ViewBase view, Transaction reader, int expectedCount)
    {
        for (var i = 0; i < 3; i++)
        {
            view.Refresh(reader);
        }

        const int refreshes = 20;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < refreshes; i++)
        {
            view.Refresh(reader);
        }

        var perRefresh = (GC.GetAllocatedBytesForCurrentThread() - before) / refreshes;
        var delta = view.GetDelta();
        Assert.That(view.Count, Is.EqualTo(expectedCount));
        Assert.That(delta.Added.Count + delta.Removed.Count, Is.Zero, "stable content");
        return perRefresh;
    }

    /// <summary>
    /// The broad scan deposited through <c>CollectMatching((id, _) =&gt; result.Add(id))</c>: a closure and a delegate per refresh. It now deposits through a
    /// struct sink, and the view's scratch set is reused.
    /// </summary>
    [Test]
    public void AWarmBroadPullViewRefresh_AllocatesNothing()
    {
        using var dbe = SetupPopulated();
        using var reader = dbe.CreateQuickTransaction();
        using var view = reader.QueryExact<MixNavPlayerArch>().Enabled<MixNavTag>().ToView();
        Assert.That(view.IsPullMode && !view.IsMembershipEligible, Is.True, "premise: the broad re-query path, not the membership channel");

        var perRefresh = WarmRefreshBytes(view, reader, Entities);
        Assert.That(perRefresh, Is.Zero, $"a warm broad refresh allocated {perRefresh} bytes");
    }

    /// <summary>
    /// A <c>.Where(lambda)</c> pull view pays for its filter alone: the closure and the predicate delegate <c>RemoveWhere</c> takes, a fixed handful of
    /// bytes whatever the result size — never the result set, which grows with the entities.
    /// </summary>
    [Test]
    public void AWarmWhereLambdaPullViewRefresh_AllocatesOnlyItsFilterClosure()
    {
        using var dbe = SetupPopulated();
        using var reader = dbe.CreateQuickTransaction();
        using var view = reader.QueryExact<MixNavPlayerArch>().Where<MixNavPlayer>(p => p.Score >= 0).ToView();
        Assert.That(view.IsPullMode && !view.IsMembershipEligible, Is.True, "premise: the broad re-query path");

        var perRefresh = WarmRefreshBytes(view, reader, Entities);
        Assert.That(perRefresh, Is.LessThanOrEqualTo(256), $"a warm .Where(lambda) refresh allocated {perRefresh} bytes");
    }
}
