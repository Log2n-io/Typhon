using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Typhon.Engine;

/// <summary>
/// Fluent builder for a navigation (foreign-key join) view: tracks <typeparamref name="TSource"/> entities whose
/// FK-referenced <typeparamref name="TTarget"/> satisfies the accumulated predicates. Call <see cref="Where"/> one or
/// more times, then <see cref="ToView"/> to materialize a live <see cref="NavigationView{TSource,TTarget}"/>.
/// </summary>
/// <typeparam name="TSource">Source component holding the foreign-key field.</typeparam>
/// <typeparam name="TTarget">Target component referenced by the foreign key.</typeparam>
public class NavigationQueryBuilder<TSource, TTarget> where TSource : unmanaged where TTarget : unmanaged
{
    private readonly DatabaseEngine _dbe;
    private readonly string _fkFieldName;
    private readonly List<FieldPredicate> _sourcePredicates = new();
    private readonly List<FieldPredicate> _targetPredicates = new();

    internal NavigationQueryBuilder(DatabaseEngine dbe, string fkFieldName)
    {
        _dbe = dbe;
        _fkFieldName = fkFieldName;
    }

    /// <summary>
    /// Adds a predicate over source and target fields. The expression may reference both <typeparamref name="TSource"/> and
    /// <typeparamref name="TTarget"/> fields; each comparison is routed to the matching component's predicate set.
    /// </summary>
    /// <param name="predicate">Boolean expression over a source and a target component instance.</param>
    /// <returns>This builder, for chaining.</returns>
    public NavigationQueryBuilder<TSource, TTarget> Where(Expression<Func<TSource, TTarget, bool>> predicate)
    {
        (FieldPredicate[] forSource, FieldPredicate[] forTarget) = ExpressionParser.Parse(predicate);
        _sourcePredicates.AddRange(forSource);
        _targetPredicates.AddRange(forTarget);
        return this;
    }

    /// <summary>
    /// Builds and registers a live <see cref="NavigationView{TSource,TTarget}"/> from the accumulated predicates, populates
    /// its initial entity set, and returns it. At least one target predicate is required so target-side changes stay tracked.
    /// </summary>
    /// <param name="bufferCapacity">Delta ring-buffer capacity for the view (power of two).</param>
    /// <param name="callerFile">Automatically captured source file of the call site; do not pass explicitly.</param>
    /// <param name="callerLine">Automatically captured source line of the call site; do not pass explicitly.</param>
    /// <param name="callerMethod">Automatically captured calling member name; do not pass explicitly.</param>
    /// <returns>The registered navigation view, populated with the current matching source entities.</returns>
    /// <exception cref="InvalidOperationException">
    /// No predicate was specified, no target predicate was specified, a referenced component is unregistered, or the FK field
    /// is missing / not marked <c>[ForeignKey]</c> / lacks an <c>[Index(AllowMultiple = true)]</c>.
    /// </exception>
    public ViewBase ToView(
        int bufferCapacity = ViewDeltaRingBuffer.DefaultCapacity,
        [CallerFilePath]   string callerFile = null,
        [CallerLineNumber] int    callerLine = 0,
        [CallerMemberName] string callerMethod = null)
        => ToViewAt(null, null, bufferCapacity, callerFile, callerLine, callerMethod);

    /// <summary>
    /// <see cref="ToView"/>, populated at <paramref name="creator"/>'s snapshot when given (#1247): a view built from a transaction's query answers what that
    /// query would, as <c>EcsQuery.ToView</c> does — a fresh transaction held a newer snapshot, so the view held sources spawned after the creator's and
    /// dropped ones destroyed after it. Null: a fresh transaction, for a builder made from the engine.
    /// <paramref name="admittedSources"/>: the source archetypes the creating query admits, by catalog id (#1741) — the view's population, its source deltas
    /// and its fan-out keep to them, as that query's <c>Execute</c> does. Null: every archetype carrying the source component, for a builder made from the
    /// engine.
    /// </summary>
    internal ViewBase ToViewAt(Transaction creator, bool[] admittedSources, int bufferCapacity, string callerFile, int callerLine, string callerMethod)
    {
        if (_sourcePredicates.Count == 0 && _targetPredicates.Count == 0)
        {
            throw new InvalidOperationException("A Where predicate must be specified before calling ToView().");
        }

        if (_targetPredicates.Count == 0)
        {
            throw new InvalidOperationException(
                "Navigation views require at least one target predicate to detect target entity changes. " +
                "Without target predicates, target deletions would not be detected and the view would become stale. " +
                "Add a predicate on the target component (e.g., Where((s, t) => s.Active == true && t.Level >= 0)).");
        }

        var (sourceCT, targetCT, fkField, fkFieldIndex) = ValidateAndResolve();

        // Resolve evaluators for source (componentTag=0) and target (componentTag=1)
        var sourceEvals = _sourcePredicates.Count > 0 ? QueryResolverHelper.ResolveEvaluators(_sourcePredicates.ToArray(), sourceCT, 0) : [];
        var targetEvals = _targetPredicates.Count > 0 ? QueryResolverHelper.ResolveEvaluators(_targetPredicates.ToArray(), targetCT, 1) : [];

        // Build the NavigationView
        var view = new NavigationView<TSource, TTarget>(sourceEvals, targetEvals, sourceCT, targetCT, fkFieldIndex, fkField.OffsetInComponentStorage,
            admittedSources, bufferCapacity, 0, callerFile, callerLine, callerMethod);

        // Build field dependency arrays for each component table's ViewRegistry
        // Source needs: FK field + any source predicate fields
        var sourceFkFieldIdx = QueryResolverHelper.FindFieldIndex(sourceCT.Definition, fkField);
        var sourceFieldDeps = new HashSet<int> { sourceFkFieldIdx };
        for (var i = 0; i < sourceEvals.Length; i++)
        {
            sourceFieldDeps.Add(sourceEvals[i].FieldIndex);
        }
        var sourceFieldDepsArray = new int[sourceFieldDeps.Count];
        sourceFieldDeps.CopyTo(sourceFieldDepsArray);
        Array.Sort(sourceFieldDepsArray);

        var targetFieldDeps = new int[targetEvals.Length];
        for (var i = 0; i < targetEvals.Length; i++)
        {
            targetFieldDeps[i] = targetEvals[i].FieldIndex;
        }

        // Register in BOTH registries BEFORE population
        sourceCT.ViewRegistry.RegisterView(view, view.DeltaBuffer, sourceFieldDepsArray, 0);
        if (targetFieldDeps.Length > 0)
        {
            targetCT.ViewRegistry.RegisterView(view, view.DeltaBuffer, targetFieldDeps, 1);
        }

        // Populate initial entity set by scanning all archetype EntityMaps containing TSource
        if (creator != null)
        {
            Populate(view, creator);
        }
        else
        {
            using var tx = _dbe.CreateQuickTransaction();
            Populate(view, tx);
        }

        view.ClearDelta();
        view.OweRefreshFull();

        return view;
    }

    private static void Populate(NavigationView<TSource, TTarget> view, Transaction tx)
    {
        view.PopulateFromEntityMaps(tx);

        // Drain any concurrent entries that arrived during population (engine-internal — no user execution site)
        view.RefreshFromScheduler(tx);
    }

    /// <summary>Expose resolved tables, FK field, and evaluators for external execution (e.g., EntityMap-based navigation).</summary>
    internal (ComponentTable sourceCT, ComponentTable targetCT, DBComponentDefinition.Field fkField, FieldEvaluator[] sourceEvals, FieldEvaluator[] targetEvals)
        ResolveForExternalExecution()
    {
        var (sourceCT, targetCT, fkField, _) = ValidateAndResolve();
        var sourceEvals = _sourcePredicates.Count > 0 ? QueryResolverHelper.ResolveEvaluators(_sourcePredicates.ToArray(), sourceCT, 0) : [];
        var targetEvals = _targetPredicates.Count > 0 ? QueryResolverHelper.ResolveEvaluators(_targetPredicates.ToArray(), targetCT, 1) : [];
        return (sourceCT, targetCT, fkField, sourceEvals, targetEvals);
    }

    private (ComponentTable sourceCT, ComponentTable targetCT, DBComponentDefinition.Field fkField, int fkFieldIndex) ValidateAndResolve()
    {
        var sourceCT = _dbe.GetComponentTable<TSource>();
        if (sourceCT == null)
        {
            throw new InvalidOperationException($"Component type {typeof(TSource).Name} is not registered.");
        }

        var targetCT = _dbe.GetComponentTable<TTarget>();
        if (targetCT == null)
        {
            throw new InvalidOperationException($"Component type {typeof(TTarget).Name} is not registered.");
        }

        if (!sourceCT.Definition.FieldsByName.TryGetValue(_fkFieldName, out var fkField))
        {
            throw new InvalidOperationException($"Field '{_fkFieldName}' not found on component '{sourceCT.Definition.Name}'.");
        }

        if (fkField.IsForeignKey)
        {
            if (fkField.ForeignKeyTargetType != typeof(TTarget))
            {
                throw new InvalidOperationException(
                    $"Field '{_fkFieldName}' targets {fkField.ForeignKeyTargetType.Name}, but Navigate<{typeof(TTarget).Name}>() was called.");
            }
        }
        else
        {
            var linkTarget = EntityLinkTarget(_fkFieldName) ?? throw new InvalidOperationException(
                $"Field '{_fkFieldName}' is neither an EntityLink<T> nor marked with [ForeignKey]. Navigate() requires a foreign key field.");
            RequireLinkTargetCarries(linkTarget);
        }

        if (!fkField.HasIndex || !fkField.IndexAllowMultiple)
        {
            throw new InvalidOperationException(
                $"Field '{_fkFieldName}' must have [Index(AllowMultiple = true)] for navigation queries (reverse lookup requires AllowMultiple index).");
        }

        var fkFieldIndex = QueryResolverHelper.FindFieldIndex(sourceCT.Definition, fkField);
        return (sourceCT, targetCT, fkField, fkFieldIndex);
    }

    /// <summary>
    /// Throws at the <c>NavigateField</c> call when <paramref name="fieldName"/> is an <see cref="EntityLink{T}"/> no archetype of which carries
    /// <typeparamref name="TTarget"/>: the join could never match, and QCLAUSE-02 raises such a clause where it is written, not at the terminal.
    /// </summary>
    internal static void RequireLinkCanReachTarget(string fieldName)
    {
        var linkTarget = EntityLinkTarget(fieldName);
        if (linkTarget != null)
        {
            RequireLinkTargetCarries(linkTarget);
        }
    }

    /// <summary>The archetype an <see cref="EntityLink{T}"/> FK field names (its <c>T</c>), or null when the field is not a link.</summary>
    private static Type EntityLinkTarget(string fieldName)
    {
        var field = typeof(TSource).GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        return field != null && ExpressionParser.IsEntityLinkType(field.FieldType) ? field.FieldType.GenericTypeArguments[0] : null;
    }

    /// <summary>
    /// Throws unless an archetype the link can point at carries <typeparamref name="TTarget"/>: the link's own archetype or one derived from it. An
    /// <see cref="EntityLink{T}"/> is a foreign key to an ARCHETYPE, so it needs no <c>[ForeignKey]</c> naming a component — the join reads
    /// <typeparamref name="TTarget"/> on whichever entity the link holds (QCLAUSE-03).
    /// </summary>
    private static void RequireLinkTargetCarries(Type linkTarget)
    {
        var meta = ArchetypeRegistry.GetMetadata(linkTarget);
        var typeId = ArchetypeRegistry.GetComponentTypeId<TTarget>();
        if (meta?.SubtreeArchetypeIds != null && typeId >= 0)
        {
            foreach (var id in meta.SubtreeArchetypeIds)
            {
                if (ArchetypeRegistry.GetMetadata(id)?.HasComponent(typeId) == true)
                {
                    return;
                }
            }
        }

        throw new InvalidOperationException(
            $"Navigate<{typeof(TTarget).Name}>() over an EntityLink<{linkTarget.Name}>: no archetype the link can point at carries {typeof(TTarget).Name}.");
    }
}
