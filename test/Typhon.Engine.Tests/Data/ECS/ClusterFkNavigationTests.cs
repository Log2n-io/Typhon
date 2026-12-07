using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests;

// Target of every FK below. SingleVersion, so its own archetype is cluster-backed too.
[Component("Typhon.Test.Nav.MixGuild", 1, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential)]
public struct MixNavGuild
{
    [Index(AllowMultiple = true)] public int Level;
    public int Pad;

    public MixNavGuild(int level)
    {
        Level = level;
        Pad = 0;
    }
}

// VERSIONED FK source. On its own it would index on the ComponentTable — but its archetype below also holds an SV component, which makes the archetype
// cluster-eligible and moves this index onto the ARCHETYPE. That is the case the old NotSupportedException guard did not catch: it tested the component's
// storage mode, and this component is Versioned, so navigation proceeded and silently returned nothing.
[Component("Typhon.Test.Nav.MixPlayer", 1, StorageMode = StorageMode.Versioned)]
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public struct MixNavPlayer
{
    [Index(AllowMultiple = true), ForeignKey(typeof(MixNavGuild))]
    public long GuildId;
    [Index(AllowMultiple = true)] public int Score;

    public MixNavPlayer(long guildId, int score)
    {
        GuildId = guildId;
        Score = score;
    }
}

[Component("Typhon.Test.Nav.MixTag", 1, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential)]
public struct MixNavTag
{
    public int Marker;
    public int Pad;

    public MixNavTag(int marker)
    {
        Marker = marker;
        Pad = 0;
    }
}

[Archetype]
class MixNavGuildArch : Archetype<MixNavGuildArch>
{
    public static readonly Comp<MixNavGuild> Guild = Register<MixNavGuild>();
}

// Mixed: Versioned FK source + SV sibling ⇒ cluster-eligible ⇒ the FK index lives on the archetype.
[Archetype]
class MixNavPlayerArch : Archetype<MixNavPlayerArch>
{
    public static readonly Comp<MixNavPlayer> Player = Register<MixNavPlayer>();
    public static readonly Comp<MixNavTag> Tag = Register<MixNavTag>();
}

// Same source component, but ALONE — pure Versioned, so this archetype is NOT cluster-eligible and its FK index stays on the shared ComponentTable.
// Sources of one navigation query therefore straddle both index homes.
[Archetype]
class FlatNavPlayerArch : Archetype<FlatNavPlayerArch>
{
    public static readonly Comp<MixNavPlayer> Player = Register<MixNavPlayer>();
}

[Component("Typhon.Test.Nav.PolyExtra", 1, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential)]
public struct PolyNavExtra
{
    public int Value;
    public int Pad;
}

// A hierarchy over the same FK source: Query<PolyNavBaseArch> admits base and derived, never FlatNavPlayerArch or MixNavPlayerArch (#1741).
[Archetype]
class PolyNavBaseArch : Archetype<PolyNavBaseArch>
{
    public static readonly Comp<MixNavPlayer> Player = Register<MixNavPlayer>();
    public static readonly Comp<MixNavTag> Tag = Register<MixNavTag>();
}

[Archetype]
class PolyNavDerivedArch : Archetype<PolyNavDerivedArch, PolyNavBaseArch>
{
    public static readonly Comp<PolyNavExtra> Extra = Register<PolyNavExtra>();
}

/// <summary>
/// FK navigation when the source archetype keeps its indexes on the ARCHETYPE rather than the ComponentTable — issue #662.
/// </summary>
/// <remarks>
/// <para>
/// Navigation resolved its FK index with <c>PipelineExecutor.FindFKIndex(sourceCT, …)</c> — the ComponentTable tree, which is empty for a cluster-backed
/// archetype. For a pure-SingleVersion source that was a loud <c>NotSupportedException</c> (covered by <c>EcsNavigationTests</c>); for a <b>Versioned</b>
/// source in a mixed archetype the guard did not fire at all and the query returned a silently empty set.
/// </para>
/// <para>
/// The union case matters independently: the ComponentTable index spans archetypes, so a naive fix that scans it inside the per-archetype loop returns every
/// non-cluster hit once per archetype. <see cref="SourcesSplitAcrossBothIndexHomes_UnionIsCompleteWithNoDuplicates"/> is what catches that.
/// </para>
/// </remarks>
[TestFixture]
class ClusterFkNavigationTests : TestBase<ClusterFkNavigationTests>
{
    protected override void RegisterComponents(DatabaseEngine dbe)
    {
        base.RegisterComponents(dbe);
        dbe.RegisterComponentFromAccessor<MixNavGuild>();
        dbe.RegisterComponentFromAccessor<MixNavPlayer>();
        dbe.RegisterComponentFromAccessor<MixNavTag>();
        dbe.RegisterComponentFromAccessor<PolyNavExtra>();
    }

    private DatabaseEngine SetupEngine()
    {
        var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        RegisterComponents(dbe);
        dbe.InitializeArchetypes();
        return dbe;
    }

    /// <summary>
    /// Guards the premise: both FK source shapes index on the ARCHETYPE, which is the only home left (#629).
    /// </summary>
    /// <remarks>
    /// This used to assert that the two shapes landed in DIFFERENT homes, which was the whole point of #662 — the reverse lookup had to scan both. After the
    /// eligibility flip there is one home, so what needs guarding is the opposite: that no fixture here has quietly fallen back to the shared tree, which
    /// would leave the lookup below reading an empty index and passing for the wrong reason.
    /// </remarks>
    [Test]
    public void Fixture_SourceArchetypesShareTheArchetypeIndexHome()
    {
        using var dbe = SetupEngine();

        Assert.That(Archetype<MixNavPlayerArch>.Metadata.HasClusterIndexes, Is.True,
            "a Versioned FK source in an archetype with an SV sibling must index on the ARCHETYPE");
        Assert.That(Archetype<FlatNavPlayerArch>.Metadata.HasClusterIndexes, Is.True,
            "the same component alone is cluster-backed too now — Versioned-only is no longer a disqualifier");
    }

    /// <summary>AC: Versioned FK source in a mixed SV+Versioned archetype — silently empty before #662.</summary>
    [Test]
    public void VersionedFkSource_InMixedArchetype_ResolvesThroughTheArchetypeIndex()
    {
        using var dbe = SetupEngine();

        EntityId lowGuild, highGuild;
        using (var tx = dbe.CreateQuickTransaction())
        {
            lowGuild = tx.Spawn<MixNavGuildArch>(MixNavGuildArch.Guild.Set(new MixNavGuild(10)));
            highGuild = tx.Spawn<MixNavGuildArch>(MixNavGuildArch.Guild.Set(new MixNavGuild(50)));
            tx.Commit();
        }
        dbe.WriteTickFence(1);

        EntityId inLow, inHigh1, inHigh2;
        using (var tx = dbe.CreateQuickTransaction())
        {
            inLow = tx.Spawn<MixNavPlayerArch>(MixNavPlayerArch.Player.Set(new MixNavPlayer((long)lowGuild.RawValue, 1)),
                MixNavPlayerArch.Tag.Set(new MixNavTag(0)));
            inHigh1 = tx.Spawn<MixNavPlayerArch>(MixNavPlayerArch.Player.Set(new MixNavPlayer((long)highGuild.RawValue, 2)),
                MixNavPlayerArch.Tag.Set(new MixNavTag(0)));
            inHigh2 = tx.Spawn<MixNavPlayerArch>(MixNavPlayerArch.Player.Set(new MixNavPlayer((long)highGuild.RawValue, 3)),
                MixNavPlayerArch.Tag.Set(new MixNavTag(0)));
            tx.Commit();
        }
        dbe.WriteTickFence(2);

        using var txQ = dbe.CreateQuickTransaction();
        var result = txQ.Query<MixNavPlayerArch>()
            .NavigateField<MixNavPlayer, MixNavGuild>(p => p.GuildId)
            .Where((p, g) => g.Level >= 30)
            .Execute();

        Assert.That(result.Count, Is.EqualTo(2), "both players in the high-level guild");
        Assert.That(result.Contains(inHigh1), Is.True);
        Assert.That(result.Contains(inHigh2), Is.True);
        Assert.That(result.Contains(inLow), Is.False, "the low-level guild's player must not match");
    }

    /// <summary>
    /// AC: sources split across a cluster-backed AND a non-cluster archetype — the union must be complete and duplicate-free.
    /// </summary>
    [Test]
    public void SourcesSplitAcrossBothIndexHomes_UnionIsCompleteWithNoDuplicates()
    {
        using var dbe = SetupEngine();

        EntityId guild;
        using (var tx = dbe.CreateQuickTransaction())
        {
            guild = tx.Spawn<MixNavGuildArch>(MixNavGuildArch.Guild.Set(new MixNavGuild(50)));
            tx.Commit();
        }
        dbe.WriteTickFence(1);

        // Three sources in the CLUSTER-backed archetype, two in the FLAT one — all pointing at the same guild.
        var clusterIds = new EntityId[3];
        var flatIds = new EntityId[2];
        using (var tx = dbe.CreateQuickTransaction())
        {
            for (var i = 0; i < clusterIds.Length; i++)
            {
                clusterIds[i] = tx.Spawn<MixNavPlayerArch>(MixNavPlayerArch.Player.Set(new MixNavPlayer((long)guild.RawValue, 10 + i)),
                    MixNavPlayerArch.Tag.Set(new MixNavTag(i)));
            }
            for (var i = 0; i < flatIds.Length; i++)
            {
                flatIds[i] = tx.Spawn<FlatNavPlayerArch>(FlatNavPlayerArch.Player.Set(new MixNavPlayer((long)guild.RawValue, 20 + i)));
            }
            tx.Commit();
        }
        dbe.WriteTickFence(2);

        // Query the cluster-backed archetype: the archetype mask admits only those three, even though the ComponentTable tree also holds the flat two.
        using var txQ = dbe.CreateQuickTransaction();
        var clusterOnly = txQ.Query<MixNavPlayerArch>()
            .NavigateField<MixNavPlayer, MixNavGuild>(p => p.GuildId)
            .Where((p, g) => g.Level >= 30)
            .Execute();

        Assert.That(clusterOnly.Count, Is.EqualTo(clusterIds.Length), "the mask must exclude the other archetype's sources");
        foreach (var id in clusterIds)
        {
            Assert.That(clusterOnly.Contains(id), Is.True);
        }

        // And the flat archetype resolves through the ComponentTable home, untouched by the cluster path.
        var flatOnly = txQ.Query<FlatNavPlayerArch>()
            .NavigateField<MixNavPlayer, MixNavGuild>(p => p.GuildId)
            .Where((p, g) => g.Level >= 30)
            .Execute();

        Assert.That(flatOnly.Count, Is.EqualTo(flatIds.Length));
        foreach (var id in flatIds)
        {
            Assert.That(flatOnly.Contains(id), Is.True);
        }

        // The union: a HashSet<EntityId> would hide a duplicate, so count the raw hits the reverse lookup produces. Phase 1 scans the shared ComponentTable
        // tree ONCE for all non-cluster archetypes; running it inside the per-archetype loop instead would report each flat source once per candidate.
        var hits = CountRawReverseLookupHits(dbe, (long)guild.RawValue);
        Assert.That(hits, Is.EqualTo(clusterIds.Length + flatIds.Length),
            "every source exactly once — a per-archetype rescan of the shared tree would double-count the flat sources");
    }

    /// <summary>
    /// Counts the raw callbacks the reverse lookup makes for <paramref name="targetPK"/>, without de-duplicating. A set-based assertion cannot see a
    /// duplicate; this can.
    /// </summary>
    private static int CountRawReverseLookupHits(DatabaseEngine dbe, long targetPK)
    {
        using var epoch = EpochGuard.Enter(dbe.EpochManager);
        var sourceCT = dbe.GetComponentTable<MixNavPlayer>();
        var fkField = sourceCT.Definition.FieldsByName["GuildId"];
        var ordinal = PipelineExecutor.FindFKIndexOrdinal(sourceCT, fkField.OffsetInComponentStorage);
        var candidates = FkReverseLookup.ResolveCandidates(dbe, ArchetypeRegistry.GetComponentTypeId<MixNavPlayer>());

        var counter = new HitCounter();
        FkReverseLookup.ForEachSource(dbe, sourceCT, in candidates, ordinal, targetPK, ref counter);
        return counter.Count;
    }

    private struct HitCounter : IFkSourceAction
    {
        public int Count;

        public bool Process(long sourcePK, ArchetypeMetadata meta)
        {
            Count++;
            return true;
        }
    }

    /// <summary>
    /// AC: no allocation per target PK in the fan-out. <c>ReverseLookupAndUpdate</c> runs once per target delta entry, so anything rebuilt inside it — the
    /// candidate list, the FK ordinal, a closure — is rebuilt on every fan-out. Measured rather than asserted from inspection.
    /// </summary>
    [Test]
    public void ReverseLookup_AcrossManyTargets_DoesNotAllocatePerTarget()
    {
        using var dbe = SetupEngine();

        EntityId guild;
        using (var tx = dbe.CreateQuickTransaction())
        {
            guild = tx.Spawn<MixNavGuildArch>(MixNavGuildArch.Guild.Set(new MixNavGuild(50)));
            tx.Commit();
        }
        dbe.WriteTickFence(1);

        using (var tx = dbe.CreateQuickTransaction())
        {
            for (var i = 0; i < 8; i++)
            {
                tx.Spawn<MixNavPlayerArch>(MixNavPlayerArch.Player.Set(new MixNavPlayer((long)guild.RawValue, i)),
                    MixNavPlayerArch.Tag.Set(new MixNavTag(i)));
            }
            tx.Commit();
        }
        dbe.WriteTickFence(2);

        var targetPK = (long)guild.RawValue;

        // Warm up: first call JITs the generic instantiation and touches the accessor pools.
        CountRawReverseLookupHits(dbe, targetPK);
        CountRawReverseLookupHits(dbe, targetPK);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 50; i++)
        {
            CountRawReverseLookupHits(dbe, targetPK);
        }
        var perCall = (GC.GetAllocatedBytesForCurrentThread() - before) / 50;

        // The helper under test allocates nothing per target; the small residue is the fixture's own per-call setup (ResolveCandidates' array, the epoch
        // guard). A per-target rebuild of the reverse-lookup state would put this in the kilobytes.
        Assert.That(perCall, Is.LessThan(512), $"reverse lookup allocated {perCall} bytes per target PK");
    }

    // ── #1741: a navigation view keeps to its query's archetype set ───────────────────────────────────────────────────────────────────────────────────

    private static EntityId SpawnMix(DatabaseEngine dbe, EntityId guild, int score)
    {
        using var tx = dbe.CreateQuickTransaction();
        var id = tx.Spawn<MixNavPlayerArch>(MixNavPlayerArch.Player.Set(new MixNavPlayer((long)guild.RawValue, score)),
            MixNavPlayerArch.Tag.Set(new MixNavTag(score)));
        tx.Commit();
        return id;
    }

    private static EntityId SpawnFlat(DatabaseEngine dbe, EntityId guild, int score)
    {
        using var tx = dbe.CreateQuickTransaction();
        var id = tx.Spawn<FlatNavPlayerArch>(FlatNavPlayerArch.Player.Set(new MixNavPlayer((long)guild.RawValue, score)));
        tx.Commit();
        return id;
    }

    private static EntityId SpawnGuild(DatabaseEngine dbe, int level)
    {
        using var tx = dbe.CreateQuickTransaction();
        var id = tx.Spawn<MixNavGuildArch>(MixNavGuildArch.Guild.Set(new MixNavGuild(level)));
        tx.Commit();
        return id;
    }

    private static void SetLevel(DatabaseEngine dbe, EntityId guild, int level)
    {
        using var tx = dbe.CreateQuickTransaction();
        tx.OpenMut(guild).Set(MixNavGuildArch.Guild, new MixNavGuild(level));
        tx.Commit();
    }

    private static void Retarget(DatabaseEngine dbe, EntityId player, EntityId guild)
    {
        using var tx = dbe.CreateQuickTransaction();
        tx.OpenMut(player).Set(FlatNavPlayerArch.Player, new MixNavPlayer((long)guild.RawValue, 99));
        tx.Commit();
    }

    private static void Refresh(DatabaseEngine dbe, ViewBase view)
    {
        using var r = dbe.CreateQuickTransaction();
        view.Refresh(r);
    }

    /// <summary>
    /// #1775: a navigation view made without a query's archetype set admitted archetypes registered after it, in its population and source deltas, while
    /// its fan-out stayed on the candidates resolved at build — a later archetype's source entered the view and never saw its target change. Every view is
    /// made from a query now; the builder refuses one without the set, or without the creating transaction whose snapshot it populates at.
    /// </summary>
    [Test]
    [VerifiesRule("VIS-13")]
    public void ANavigationView_IsOnlyMadeFromAQuery_WithItsArchetypeSetAndSnapshot()
    {
        using var dbe = SetupEngine();
        using var tx = dbe.CreateQuickTransaction();
        var builder = new NavigationQueryBuilder<MixNavPlayer, MixNavGuild>(dbe, nameof(MixNavPlayer.GuildId)).Where((p, g) => g.Level >= 30);
        var admitted = tx.Query<MixNavPlayerArch>().AdmittedArchetypesCarrying(ArchetypeRegistry.GetComponentTypeId<MixNavPlayer>());

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentNullException>(() => builder.ToViewAt(tx, null, ViewDeltaRingBuffer.DefaultCapacity, null, 0, null),
                "no archetype set: the view's population and fan-out would cover different archetypes");
            Assert.Throws<ArgumentNullException>(() => builder.ToViewAt(null, admitted, ViewDeltaRingBuffer.DefaultCapacity, null, 0, null),
                "no creating transaction: no snapshot to populate at");
            Assert.That(typeof(NavigationQueryBuilder<,>).IsPublic, Is.False, "nothing public may build a navigation outside a query");
        });
    }

    /// <summary>
    /// A navigation view built from <c>QueryExact</c> holds what that query's <c>Execute</c> returns — at population, after a spawn of the excluded archetype,
    /// after a target's boundary crossing fans out, and after an excluded source is retargeted onto a qualifying target. It held all five sources of both
    /// archetypes, and an excluded spawn arrived as an Added delta (#1741).
    /// </summary>
    [Test]
    [VerifiesRule("VIS-13")]
    public void ANavigationViewFromAnExactQuery_KeepsToItsArchetype_AsItsExecuteDoes()
    {
        using var dbe = SetupEngine();
        var guild = SpawnGuild(dbe, 50);
        var low = SpawnGuild(dbe, 10);
        dbe.WriteTickFence(1);
        var mix = new[] { SpawnMix(dbe, guild, 1), SpawnMix(dbe, guild, 2), SpawnMix(dbe, guild, 3) };
        SpawnFlat(dbe, guild, 4);
        SpawnFlat(dbe, guild, 5);
        var flatOnLow = SpawnFlat(dbe, low, 6);
        dbe.WriteTickFence(2);

        ViewBase view;
        using (var txQ = dbe.CreateQuickTransaction())
        {
            var q = txQ.QueryExact<MixNavPlayerArch>().NavigateField<MixNavPlayer, MixNavGuild>(p => p.GuildId).Where((p, g) => g.Level >= 30);
            var found = q.Execute();
            view = q.ToView();
            Assert.That(found.Count, Is.EqualTo(3), "Execute: the exact archetype's three");
            Assert.That(view.Count, Is.EqualTo(found.Count), "the view's population answers what Execute does");
            foreach (var id in mix)
            {
                Assert.That(view.Contains((long)id.RawValue), Is.True);
            }
        }

        using (view)
        {
            Refresh(dbe, view);
            view.ClearDelta();

            // A source delta from the excluded archetype.
            SpawnFlat(dbe, guild, 7);
            dbe.WriteTickFence(3);
            Refresh(dbe, view);
            Assert.That(view.Count, Is.EqualTo(3), "an excluded spawn is not a member");
            Assert.That(view.GetDelta().Added.Count, Is.Zero, "nor an Added delta");

            // An excluded source retargeted onto a qualifying target: an FK delta of the excluded archetype.
            Retarget(dbe, flatOnLow, guild);
            dbe.WriteTickFence(4);
            Refresh(dbe, view);
            Assert.That(view.Count, Is.EqualTo(3), "an excluded retarget is not a member");

            // The target crosses out and back: each crossing fans out to the target's sources, the excluded ones among them in storage.
            SetLevel(dbe, guild, 10);
            dbe.WriteTickFence(5);
            Refresh(dbe, view);
            Assert.That(view.Count, Is.Zero);
            view.ClearDelta();
            SetLevel(dbe, guild, 50);
            dbe.WriteTickFence(6);
            Refresh(dbe, view);
            Assert.That(view.Count, Is.EqualTo(3), "the fan-out re-admits the exact archetype's sources only");
            Assert.That(view.GetDelta().Added.Count, Is.EqualTo(3));

            using var txE = dbe.CreateQuickTransaction();
            var again = txE.QueryExact<MixNavPlayerArch>().NavigateField<MixNavPlayer, MixNavGuild>(p => p.GuildId).Where((p, g) => g.Level >= 30)
                .Execute();
            Assert.That(again.Count, Is.EqualTo(view.Count), "the view still answers what Execute does");
        }
    }

    /// <summary>A polymorphic <c>Query&lt;Base&gt;</c> view admits the base and every subtype, and nothing outside the hierarchy (#1741).</summary>
    [Test]
    [VerifiesRule("VIS-13")]
    public void ANavigationViewFromAPolymorphicQuery_AdmitsTheSubtypes_AndNothingElse()
    {
        using var dbe = SetupEngine();
        var guild = SpawnGuild(dbe, 50);
        dbe.WriteTickFence(1);
        EntityId b, d;
        using (var tx = dbe.CreateQuickTransaction())
        {
            b = tx.Spawn<PolyNavBaseArch>(PolyNavBaseArch.Player.Set(new MixNavPlayer((long)guild.RawValue, 1)), PolyNavBaseArch.Tag.Set(new MixNavTag(1)));
            d = tx.Spawn<PolyNavDerivedArch>(PolyNavBaseArch.Player.Set(new MixNavPlayer((long)guild.RawValue, 2)), PolyNavBaseArch.Tag.Set(new MixNavTag(2)),
                PolyNavDerivedArch.Extra.Set(new PolyNavExtra { Value = 2 }));
            tx.Commit();
        }

        SpawnMix(dbe, guild, 3);
        SpawnFlat(dbe, guild, 4);
        dbe.WriteTickFence(2);

        ViewBase view;
        using (var txQ = dbe.CreateQuickTransaction())
        {
            var q = txQ.Query<PolyNavBaseArch>().NavigateField<MixNavPlayer, MixNavGuild>(p => p.GuildId).Where((p, g) => g.Level >= 30);
            var found = q.Execute();
            view = q.ToView();
            Assert.That(found, Is.EquivalentTo(new[] { b, d }), "Execute: base and derived");
            Assert.That(view.Count, Is.EqualTo(2));
            Assert.That(view.Contains((long)b.RawValue) && view.Contains((long)d.RawValue), Is.True);
        }

        using (view)
        {
            Refresh(dbe, view);
            view.ClearDelta();
            EntityId d2;
            using (var tx = dbe.CreateQuickTransaction())
            {
                d2 = tx.Spawn<PolyNavDerivedArch>(PolyNavBaseArch.Player.Set(new MixNavPlayer((long)guild.RawValue, 5)),
                    PolyNavBaseArch.Tag.Set(new MixNavTag(5)), PolyNavDerivedArch.Extra.Set(new PolyNavExtra { Value = 5 }));
                tx.Commit();
            }

            SpawnMix(dbe, guild, 6);
            SpawnFlat(dbe, guild, 7);
            dbe.WriteTickFence(3);
            Refresh(dbe, view);
            Assert.That(view.Count, Is.EqualTo(3), "the derived spawn is admitted, the two outside the hierarchy are not");
            Assert.That(view.GetDelta().Added.Count, Is.EqualTo(1));
            Assert.That(view.Contains((long)d2.RawValue), Is.True);
        }
    }

    /// <summary>
    /// A clause on the source query that neither a navigation's <c>Execute</c> nor its view applies is refused where it meets the navigation (#1741): they
    /// answered a wider set than the query read.
    /// </summary>
    /// <remarks>A spatial predicate needs a spatial engine: SpatialArchetypeMaskTests covers it.</remarks>
    [TestCase(SourceClause.Enabled)]
    [TestCase(SourceClause.Disabled)]
    [TestCase(SourceClause.WhereField)]
    [TestCase(SourceClause.WhereLambda)]
    [TestCase(SourceClause.OrderBy)]
    [TestCase(SourceClause.OrderBySkipTake)]
    [TestCase(SourceClause.InRealm)]
    public void NavigateField_OnAQueryCarryingAClauseItCannotApply_Throws(SourceClause clause)
    {
        using var dbe = SetupEngine();
        using var tx = dbe.CreateQuickTransaction();
        var q = tx.QueryExact<MixNavPlayerArch>();
        q = clause switch
        {
            SourceClause.Enabled => q.Enabled<MixNavTag>(),
            SourceClause.Disabled => q.Disabled<MixNavTag>(),
            SourceClause.WhereField => q.WhereField<MixNavPlayer>(p => p.Score > 2),
            SourceClause.WhereLambda => q.Where<MixNavPlayer>(p => p.Score > 2),
            SourceClause.OrderBy => q.WhereField<MixNavPlayer>(p => p.Score > 2).OrderByField<MixNavPlayer, int>(p => p.Score),   // OrderBy requires WhereField
            SourceClause.OrderBySkipTake => q.WhereField<MixNavPlayer>(p => p.Score > 2).OrderByField<MixNavPlayer, int>(p => p.Score).Skip(1).Take(2),
            SourceClause.InRealm => q.InRealm(RealmId.Default),
            _ => throw new ArgumentOutOfRangeException(nameof(clause)),
        };

        var ex = Assert.Throws<NotSupportedException>(() => q.NavigateField<MixNavPlayer, MixNavGuild>(p => p.GuildId));
        Assert.That(ex.Message, Does.Contain("NavigateField"));
    }

    /// <summary>The source-query clauses a navigation refuses (an enum, not strings: the case name becomes the test database's name).</summary>
    public enum SourceClause
    {
        Enabled,
        Disabled,
        WhereField,
        WhereLambda,
        OrderBy,
        OrderBySkipTake,
        InRealm,
    }

    /// <summary>The archetype-set clauses are what a navigation applies: they never throw.</summary>
    [Test]
    public void NavigateField_OnAQueryCarryingOnlyArchetypeSetClauses_DoesNotThrow()
    {
        using var dbe = SetupEngine();
        using var tx = dbe.CreateQuickTransaction();
        Assert.DoesNotThrow(() => tx.Query<PolyNavBaseArch>().Without<PolyNavExtra>().NavigateField<MixNavPlayer, MixNavGuild>(p => p.GuildId));
        Assert.DoesNotThrow(() => tx.Query<PolyNavBaseArch>().With<PolyNavExtra>().NavigateField<MixNavPlayer, MixNavGuild>(p => p.GuildId));
    }

    /// <summary>
    /// A warm targeted execution (WhereField, no <c>.Where(lambda)</c>) into a caller's set allocates its plan and nothing else: the post-filter closure
    /// was captured from a method-scope local, so it was allocated on every call whether a filter was set or not (#1759).
    /// </summary>
    [Test]
    public void AWarmTargetedExecution_AllocatesItsPlanAndNothingElse()
    {
        using var dbe = SetupEngine();
        using (var tx = dbe.CreateQuickTransaction())
        {
            for (var i = 0; i < 256; i++)
            {
                tx.Spawn<MixNavPlayerArch>(MixNavPlayerArch.Player.Set(new MixNavPlayer(0, i)), MixNavPlayerArch.Tag.Set(new MixNavTag(i)));
            }

            tx.Commit();
        }

        dbe.WriteTickFence(1);

        using var reader = dbe.CreateQuickTransaction();
        var q = reader.QueryExact<MixNavPlayerArch>().WhereField<MixNavPlayer>(p => p.Score >= 10);
        var into = new HashSet<EntityId>();
        for (var i = 0; i < 3; i++)
        {
            q.ExecuteInto(into);
            q.PlanTargeted();
        }

        const int runs = 20;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < runs; i++)
        {
            q.PlanTargeted();
        }

        var planBytes = (GC.GetAllocatedBytesForCurrentThread() - before) / runs;
        before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < runs; i++)
        {
            q.ExecuteInto(into);
        }

        var executeBytes = (GC.GetAllocatedBytesForCurrentThread() - before) / runs;
        Assert.That(into.Count, Is.EqualTo(246));
        Assert.That(executeBytes, Is.EqualTo(planBytes), $"a warm targeted execution allocated {executeBytes} bytes, its plan {planBytes}");
    }
}
