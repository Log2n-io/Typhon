using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using JetBrains.Annotations;

namespace Typhon.Engine;

/// <summary>
/// ECS-aware navigation query builder. Handles FK-based joins between archetype entities.
/// Created via <c>EcsQuery&lt;TArchetype&gt;.NavigateField</c>, over a <c>long</c> or an <see cref="EntityLink{T}"/> / <see cref="EntityId"/> FK field.
/// </summary>
[PublicAPI]
#pragma warning disable TYPHON005 // Builder borrows Transaction, doesn't own it
public unsafe class EcsNavigationQueryBuilder<TSourceArch,
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)] TSource,
    TTarget> where TSourceArch : class where TSource : unmanaged where TTarget : unmanaged
{
    private readonly NavigationQueryBuilder<TSource, TTarget> _inner;
    private readonly EcsQuery<TSourceArch> _query;
    private readonly Transaction _tx;

    internal EcsNavigationQueryBuilder(EcsQuery<TSourceArch> query, Transaction tx, string fkFieldName)
    {
        _query = query;
        _tx = tx;
        _inner = new NavigationQueryBuilder<TSource, TTarget>(tx.DBE, fkFieldName);
    }

    /// <summary>
    /// Filter by source and target predicates. Source parameters come first, target second.
    /// Only indexed fields are supported (same constraint as navigation views).
    /// </summary>
    public EcsNavigationQueryBuilder<TSourceArch, TSource, TTarget> Where(Expression<Func<TSource, TTarget, bool>> predicate)
    {
        _inner.Where(predicate);
        return this;
    }

    /// <summary>Create an incremental navigation view. Registers with both source and target ViewRegistries.</summary>
    public ViewBase ToView(
        int bufferCapacity = ViewDeltaRingBuffer.DefaultCapacity,
        [CallerFilePath]   string callerFile = null,
        [CallerLineNumber] int    callerLine = 0,
        [CallerMemberName] string callerMethod = null)
    {
        _tx.ResumeIfSuspended();   // EP-03: re-enters a scope a walk step suspended
        // At this query's snapshot (#1247), over this query's source archetypes (#1741): the view answers what Execute does.
        var admitted = _query.AdmittedArchetypesCarrying(ArchetypeRegistry.GetComponentTypeId<TSource>());
        return _inner.ToViewAt(_tx, admitted, bufferCapacity, callerFile, callerLine, callerMethod);
    }

    /// <summary>Execute the navigation query and return matching source entity IDs.</summary>
    public HashSet<EntityId> Execute(
        [CallerFilePath]   string callerFile = null,
        [CallerLineNumber] int    callerLine = 0,
        [CallerMemberName] string callerMethod = null)
    {
        // callerFile/Line/Method captured at user call site; consumed by trace emission in P2 (issue #335).
        _ = callerFile; _ = callerLine; _ = callerMethod;
        _tx.ResumeIfSuspended();   // EP-03: re-enters a scope a walk step suspended
        return ExecuteViaEntityMap();    // All entities use EntityMap-based enumeration (PK B+Tree removed)
    }

    private HashSet<EntityId> ExecuteViaEntityMap()
    {
        var (sourceCT, _, fkField, sourceEvals, targetEvals) = _inner.ResolveForExternalExecution();
        var result = new HashSet<EntityId>();

        // The FK field's position among the source's indexed fields — indexes both index homes (see FindFKIndexOrdinal).
        var fkFieldOrdinal = PipelineExecutor.FindFKIndexOrdinal(sourceCT, fkField.OffsetInComponentStorage);
        // Resolved once for the whole query, not per target PK — over the archetypes the query admits only, so an excluded one's tree is never walked.
        var sourceTypeId = ArchetypeRegistry.GetComponentTypeId<TSource>();
        var candidates = FkReverseLookup.ResolveCandidates(_tx.DBE, sourceTypeId, _query.AdmittedArchetypesCarrying(sourceTypeId));

        // Collect target entity PKs by scanning all archetype EntityMaps that include TTarget.
        // Use a separate scope for the EntityMap scan (avoids nested epoch guard issues with FK lookup).
        var targetPKs = new List<long>();
        {
            var targetTypeId = ArchetypeRegistry.GetComponentTypeId<TTarget>();
            foreach (var meta in ArchetypeRegistry.GetAllArchetypes())
            {
                if (!meta.TryGetSlot(targetTypeId, out _))
                {
                    continue;
                }

                var engineState = _tx.DBE._archetypeStates[meta.ArchetypeId];
                if (engineState?.EntityMap == null)
                {
                    continue;
                }

                using var scanGuard = EpochGuard.Enter(_tx.DBE.EpochManager);
                var accessor = engineState.EntityMap.Segment.CreateScanAccessor();   // EP-02: a whole map, however large
                var collector = new TargetCollector
                {
                    RoutingId = _tx.DBE.RoutingIdOf(meta),
                    TargetPKs = targetPKs,
                    TSN = _tx.TSN,
                    Cards = _tx.DBE.CommitCards,
                    Map = engineState.EntityMap,
                };
                try
                {
                    engineState.EntityMap.ForEachEntry(ref accessor, ref collector, _tx.BeginScanYield());
                }
                finally
                {
                    accessor.Dispose();
                }
            }
        }

        // FK reverse lookup on collected target PKs
        using var guard = EpochGuard.Enter(_tx.DBE.EpochManager);

        var sourceCollector = new SourceMatchCollector
        {
            Query = _query,
            Tx = _tx,
            SourceEvals = sourceEvals,
            Result = result,
        };

        // The sources whose foreign key names each target at the transaction's snapshot (#1247, VIS-13) — its own spawns and destroys counted, as its
        // field queries count them — built once for the whole query, at its first target.
        FkSnapshot sourcesAt = null;
        try
        {
            foreach (var targetPK in targetPKs)
            {
                _tx.NoteEntityOpen();   // EP-03: a lookup per target of a whole archetype; between two the query holds no address

                // Evaluate target predicates
                if (targetEvals.Length > 0 && !PipelineExecutor.EvaluateFilters<TTarget>(targetEvals, _tx, targetPK))
                {
                    continue;
                }

                // Reverse lookup across BOTH index homes: the shared ComponentTable tree AND each cluster-backed archetype's own tree. Scanning only the first
                // returned nothing for a cluster-backed source archetype (#662).
                sourcesAt ??= new FkSnapshot(_tx, in candidates, fkFieldOrdinal, includeOwn: true);
                FkReverseLookup.ForEachSource(_tx.DBE, sourceCT, in candidates, fkFieldOrdinal, targetPK, ref sourceCollector, sourcesAt);
            }
        }
        finally
        {
            sourcesAt?.Dispose();
        }

        return result;
    }

    /// <summary>Applies the archetype mask and the source predicates, collecting survivors.</summary>
    private struct SourceMatchCollector : IFkSourceAction
    {
        public EcsQuery<TSourceArch> Query;
        public Transaction Tx;
        public FieldEvaluator[] SourceEvals;
        public HashSet<EntityId> Result;

        public bool Process(long sourcePK, ArchetypeMetadata meta)
        {
            Tx.NoteEntityOpen();   // EP-03: a target's sources are unbounded, and between two the lookup holds no address

            // The candidates hold only the archetypes the mask admits; `meta` is the owning archetype, catalog space like the mask.
            Debug.Assert(Query.MaskTestPublic(meta.ArchetypeId), "a source of an archetype the query's mask excludes reached the navigation");

            if (SourceEvals.Length > 0 && !PipelineExecutor.EvaluateFilters<TSource>(SourceEvals, Tx, sourcePK))
            {
                return true;
            }

            Result.Add(EntityId.FromRaw(sourcePK));
            return true;
        }
    }

    /// <summary>Collects visible entity PKs from EntityMap enumeration.</summary>
    private struct TargetCollector : RawValuePagedHashMap<long, PersistentStore>.IEntryAction<long>
    {
        public ushort RoutingId;
        public List<long> TargetPKs;
        public long TSN;
        public CommitCardTable Cards;
        public RawValuePagedHashMap<long, PersistentStore> Map;

        public bool Process(long key, byte* value)
        {
            bool visible = EntityVisibility.IsVisibleInScan(value, TSN, Cards, Map, key);
            if (visible)
            {
                var entityId = new EntityId(key, RoutingId);
                TargetPKs.Add((long)entityId.RawValue);
            }
            return true; // continue enumeration (ForEachEntry convention: true=continue, false=stop)
        }
    }

    /// <summary>Count matching source entities.</summary>
    public int Count(
        [CallerFilePath]   string callerFile = null,
        [CallerLineNumber] int    callerLine = 0,
        [CallerMemberName] string callerMethod = null)
    {
        // callerFile/Line/Method captured at user call site; consumed by trace emission in P2 (issue #335).
        _ = callerFile; _ = callerLine; _ = callerMethod;
        return Execute().Count;
    }

    /// <summary>Test if any source entity matches.</summary>
    public bool Any(
        [CallerFilePath]   string callerFile = null,
        [CallerLineNumber] int    callerLine = 0,
        [CallerMemberName] string callerMethod = null)
    {
        // callerFile/Line/Method captured at user call site; consumed by trace emission in P2 (issue #335).
        _ = callerFile; _ = callerLine; _ = callerMethod;
        return Execute().Count > 0;
    }
}
