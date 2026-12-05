---
uid: overview-querying
title: '09 — Querying'
description: 'Querying is the read side of Typhon''s ECS data model. Application code asks "give me the entities matching these constraints"; the engine turns that into an…'
---

# 09 — Querying

**Code:** [`src/Typhon.Engine/Querying/`](https://github.com/Log2n-io/Typhon/tree/main/src/Typhon.Engine/Querying) 

Querying is the read side of Typhon's ECS data model. Application code asks "give me the entities matching these constraints"; the engine turns that into an execution plan, scans the smallest possible amount of state, and streams matching primary keys into a caller-owned container. On top of that one-shot pipeline sits a **view system** — long-lived, incrementally maintained sets of entity IDs that get push-notified by writers and report `Added` / `Removed` / `Modified` deltas back to the consumer.

This doc covers both layers. The query builder ([`EcsQuery<TArchetype>`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Ecs/public/EcsQuery.cs)) actually lives in `Ecs/` because it's archetype-shaped — but every plumbing piece behind it (`ExpressionParser`, `PlanBuilder`, `ExecutionPlan`, `FieldEvaluator`, `PipelineExecutor`, statistics) lives in `Querying/`. The view types (`IView`, `ViewBase`, `ViewDelta`, `ViewDeltaRingBuffer`, `ViewRegistry`) live in `Querying/` too. `EcsView<TArch>` lives in `Ecs/` for the same reason as `EcsQuery`.

<a href="assets/typhon-query-overview.svg">
  <img src="assets/typhon-query-overview.svg" width="691" alt="Query engine — component overview">
</a>
<br>
<sub>The diagram's <code>PipelineExecutor</code> box predates #629: the scans now run in <code>EcsQuery</code>, and <code>PipelineExecutor</code> keeps two helpers (§4). Query engine components: <code>EcsQuery</code> (fluent API) → <code>ExpressionParser</code> → <code>PlanBuilder</code> → plan execution, feeding the view layer (<code>ViewBase._entityIds</code>, <code>ViewDelta</code> + <code>DeltaKind</code>, <code>ViewRegistry</code> / <code>IndexMaintainer</code>) and reading from ComponentTable / B+Tree indexes / statistics.</sub>

---

## 1. Overview — the two pipelines

There are two distinct query paths and one shared planner, plus two streaming ways to consume a match set.

| Path | Trigger | Lifetime | Output |
|---|---|---|---|
| **One-shot `Execute()`** | `tx.Query<T>()....Execute()` | Runs once, allocates a `HashSet<EntityId>`, returns | Snapshot at `tx.TSN` |
| **View (`.ToView()`)** | `tx.Query<T>()....ToView()` | Registers with `ViewRegistry`, lives until `Dispose()` | Maintained `HashMap<long>` + per-tick `ViewDelta` |
| **`foreach` over a query** | `foreach (var e in tx.Query<T>()...)` | Streams: each archetype's entity map read in fills (64 keys, growing to 4 096), or a `WhereField` query's clusters, as the loop consumes them | Memory and pages held do not grow with the result |
| **Snapshot walk** | `foreach (var batch in tx.Walk<TArch>())` | `ArchetypeWalk<TArch>` over a `SnapshotWalker`: every entity of exactly `TArch` visible at the snapshot, up to 64 per batch, a bounded page window and no epoch pin between batches | Storage order (entity-map order on a spatial archetype) |

Both go through the same machinery:

1. **`ExpressionParser`** — `Expression<Func<T, bool>>` lambdas are normalized to Disjunctive Normal Form (OR of ANDs), one `FieldPredicate[]` per OR branch.
2. **`QueryResolverHelper.ResolveEvaluators`** — `FieldPredicate` (string field name + op + boxed value) becomes `FieldEvaluator` (16 B: field index, key type, op, byte branch index, 8-byte widened threshold). String64 predicates are **rejected here** ([`QueryResolverHelper.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/internals/QueryResolverHelper.cs)) — `KeyType.String64` exists for the index/statistics layer only; no scalar comparator for it.
3. **`PlanBuilder`** — picks the most selective indexed field as the primary scan (via `AdvancedSelectivityEstimator`), narrows its key range, orders the rest of the evaluators by ascending estimated cardinality (most selective first → short-circuit), builds an `ExecutionPlan`.
4. **`EcsQuery`** — executes the plan per archetype (`ScanAllArchetypes` for unordered, `ExecuteOrderedClustered` for ordered): a range scan of the archetype's B+Tree or a zone-map-pruned pass over its clusters (§3), evaluating the remaining predicates inline, and streams the matching entities into a sink — a `HashSet<EntityId>` for a one-shot query, the view's `HashMap<long>` for a view refresh; an ordered query returns a `List<EntityId>`.

Views layer on top of (4) by registering an `IView` with the per-`ComponentTable` `ViewRegistry`. When the index maintainer commits a mutation that crosses a registered field's boundary, the registry routes a `ViewDeltaEntry` into each affected view's lock-free MPSC `ViewDeltaRingBuffer`. The view's `Refresh(tx)` drains the ring buffer and reconciles its `HashMap<long>` against the new state.

<a href="assets/typhon-query-pipeline.svg">
  <img src="assets/typhon-query-pipeline.svg" width="1200" alt="Query execution pipeline">
</a>
<br>
<sub>The query execution pipeline's five steps: select the most-selective primary index → stream entity IDs via index scan (in <code>EcsQuery</code>) → check secondary predicates → materialize components → add to the view's entity set (<code>ViewBase._entityIds</code>).</sub>

---

## 2. Query API — `EcsQuery<TArchetype>`

[`Ecs/public/EcsQuery.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Ecs/public/EcsQuery.cs)

Constructed via `tx.Query<TArchetype>()` (polymorphic — includes descendant archetypes) or `tx.QueryExact<TArchetype>()` (only the exact archetype). The struct is mutated fluently; each call returns the modified struct value.

### Three tiers of constraints

| Tier | Method | What it filters | Cost |
|---|---|---|---|
| T1 — Archetype | `With<T>()`, `Without<T>()`, `Exclude<TArch>()` | Mask over `ArchetypeId` (256-bit or large bitmap) | One bit test per archetype |
| T2 — Enabled bits | `Enabled<T>()`, `Disabled<T>()` | Per-entity 16-bit enable mask (max **4** of each kind per query) | Cluster occupancy mask AND |
| T3 — Field predicates | `Where<T>(Func<T,bool>)`, `WhereField<T>(Expression<Func<T,bool>>)`, spatial predicates | Per-entity component values | Index scan + predicate eval |

`Where<T>(Func<T, bool>)` takes a compiled delegate — opaque to the planner, evaluated post-scan via `tx.Open(id).TryRead<T>(...)`. It chains as AND.

`WhereField<T>(Expression<Func<T, bool>>)` is the **planner-visible** form. The lambda gets parsed by `ExpressionParser`, broken into DNF, indexed-field-resolved, and folded into the execution plan. Multiple `WhereField` calls on the **same component** cross-product as **AND of ORs** (DNF normalization at `EcsQuery.cs`); a second call on a **different** component throws `InvalidOperationException` — use `.Where<T>(lambda)` for the second component. Required for incremental views.

### Spatial predicates

```csharp
query.WhereInAABB<Position>(minX, minY, minZ, maxX, maxY, maxZ);
query.WhereNearby<Position>(centerX, centerY, centerZ, radius);
query.WhereRay<Position>(originX, originY, originZ, dirX, dirY, dirZ, maxDist);
query.WhereFrustum<Position>(planes, planeCount, boundsMinX, boundsMinY, boundsMinZ, boundsMaxX, boundsMaxY, boundsMaxZ);
```

The component type `T` must be tagged `[SpatialIndex]` (see [07-spatial](07-spatial.md)). Only one spatial predicate per query: a second one throws `InvalidOperationException`. At execution, the spatial index produces candidate entity IDs and the rest of the query (archetype mask + visibility + remaining predicates) filters them.

### `OrderBy` / `Skip` / `Take`

```csharp
query.WhereField<Position>(p => p.X >= 0)
     .OrderByField<Position, int>(p => p.Level)
     .Skip(100).Take(50)
     .ExecuteOrdered();
```

`OrderByField`/`OrderByFieldDescending` require a prior `WhereField` to identify the component table. The OrderBy field **must be indexed**. `Skip` / `Take` require `OrderBy` (without it the result set is unordered).

Two ordered execution paths inside `ExecuteOrdered`. The choice turns on whether **every** archetype in the query mask carries per-archetype indexes on the where-component — `HasClusterIndexes` set and a non-null `ClusterState.IndexSlots` — not on how its entities are stored:

- **Every archetype does:** K-way merge across each archetype's per-archetype B+Tree (`ExecuteOrderedClustered`). Each stream yields keys in sort order; the merge interleaves them. Early termination once `Skip + Take` entries are collected.
- **Any archetype does not:** `ExecuteTargeted()` then sort by the OrderBy field (`ExecuteOrderedViaSortFallback`). O(n log n) — acceptable for a case the schema has to go out of its way to produce.

### `EcsNavigationQueryBuilder<TArch, TSource, TTarget>`

[`Ecs/public/EcsNavigationQueryBuilder.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Ecs/public/EcsNavigationQueryBuilder.cs)

```csharp
tx.Query<Worker>()
  .NavigateField<Worker, Building>(w => w.HomeBuildingId)
  .Where((src, tgt) => src.Active && tgt.Level >= 5)
  .Execute();
```

FK-join query. Created from `EcsQuery.NavigateField<TSource, TTarget>(fkSelector)`. The FK selector names a `long` or `EntityId` field declared `[ForeignKey]`, or an `EntityLink<T>` field (which needs none) on the source component. Wraps a plain [`NavigationQueryBuilder<TSource, TTarget>`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/public/NavigationQueryBuilder.cs) for the planner-side resolution. `Execute()` scans each target archetype's `EntityMap`, looks up the FK index on the source table, and joins. `ToView()` registers with **both** source and target `ViewRegistry` (deletions to the target invalidate the view, which is why target predicates are mandatory).

---

## 3. Plan building

### `ExpressionParser` — DNF with a 16-branch cap

[`Querying/internals/ExpressionParser.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/internals/ExpressionParser.cs)

`ParseDnf<T>(Expression<Func<T, bool>>)`:

1. Build an AST from the expression tree.
2. Apply DNF rewrite (distribute `&&` over `||`).
3. Collect leaves into `FieldPredicate[][]` — outer = OR branches, inner = AND predicates per branch.

**Branch cap:** `MaxDnfBranches = 16` ([`ExpressionParser.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/internals/ExpressionParser.cs)). DNF normalization can blow up exponentially — `(A||B) && (C||D) && (E||F)` produces 2×2×2 = 8 branches; five ANDed pairs would explode past 16. Hit the cap → `InvalidOperationException` with a message telling you to split the query or reduce ANDed OR pairs. The cap aligns with the OR-mode view's 16-bit branch bitmap (see [§5](#5-view-system)).

### `PlanBuilder`

[`Querying/internals/PlanBuilder.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/internals/PlanBuilder.cs)

Singleton (`PlanBuilder.Instance`). Two stages:

1. **`OrderBySelectivity`** — calls `AdvancedSelectivityEstimator.EstimateCardinality(table, fieldIdx, op, threshold)` for each evaluator, sorts evaluators ascending by estimated count.
2. **`BuildPlanWithPrimarySelection`** — picks the most selective indexed evaluator as the primary scan stream, computes its `[scanMin, scanMax]` range, builds the `ExecutionPlan`.

`BuildPlanAttributed` is the production entry point — accepts the originating query's identity and source-location info for trace attribution (Phase 7 observability — see [12-observability](12-observability.md)).

### `ExecutionPlan`

[`Querying/public/ExecutionPlan.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/public/ExecutionPlan.cs)

`readonly struct` (16-byte fixed fields + two arrays):

| Field | Meaning |
|---|---|
| `PrimaryFieldIndex` | Index into `ComponentTable.IndexedFieldInfos`. `-1` means the planner couldn't pick a secondary index. |
| `PrimaryKeyType` | `KeyType` of the primary index. Valid only when `PrimaryFieldIndex >= 0`. |
| `PrimaryScanMin` / `PrimaryScanMax` | Long-encoded inclusive bounds for the primary scan. |
| `Descending` | Iterate primary index in reverse order. |
| `OrderedEvaluators` | All evaluators, sorted by ascending estimated cardinality (selectivity-first). |
| `EstimatedCounts` | Per-evaluator cardinality (parallel array). |
| `UsesSecondaryIndex` | `PrimaryFieldIndex >= 0`. |

**When the planner cannot narrow a range.** `SelectPrimaryStream` picks a range where the predicate allows one; an all-`!=` predicate defeats it, because `NotEqual` is excluded from range selection. `BuildPlanWithPrimarySelection` then calls `SelectFullScanStream`, which picks any indexed field the predicate references and scans its full type range, leaving every evaluator to filter — so the typical NE-only query still comes out with a non-negative `PrimaryFieldIndex`. Two cases produce `-1`: OrderBy PK (`orderByFieldIndex == -1`, because no secondary index reproduces PK order) and the degenerate case where no evaluator carries a usable index, which `WhereField` makes unreachable by rejecting non-indexed fields.

**A `-1` plan is still executable, and `PrimaryFieldIndex` decides scan *shape*, not whether a scan happens.** Every archetype is cluster-backed and carries per-archetype B+Trees, and `EcsQuery` dispatches straight to them. `PipelineExecutor` holds only predicate evaluation (`EvaluateFilters`) and foreign-key ordinal lookup (`FindFKIndexOrdinal`); it runs no scan and counts nothing, so no plan shape can route a query into an empty result through it:

| Query shape | Entry point |
|---|---|
| Unordered, plan proposes a stream and the primary index's fan-out is high enough (many rows per distinct key) | `ExecuteTargeted` → `ScanPerArchetypeBTreeSelective` — **Path A**: range-scan the archetype's B+Tree, then verify the remaining predicates on the matched slots only; a `Versioned` cluster updated after the reader's snapshot is read whole and verified against a per-transaction snapshot column (`FillSnapshotColumn`, VIS-12) |
| Unordered, otherwise | `ExecuteTargeted` → `ScanPerArchetypeBTree` — **Path B**: zone-map-prune each cluster and evaluate every predicate against the SoA column; for `Versioned` clusters whose update watermark is above the reader's snapshot, evaluation uses a per-transaction snapshot column instead (`FillSnapshotColumn`, VIS-12) |
| Ordered, and every archetype in the mask carries per-archetype indexes on the where-component (`HasClusterIndexes`, non-null `IndexSlots`) | `ExecuteOrderedClustered` — K-way merge over the OrderBy field's per-archetype B+Trees |
| Ordered, and any archetype in the mask lacks them | `ExecuteOrderedViaSortFallback` — scan, then sort |
| `Count()` with field predicates | `ExecuteTargeted().Count` — the same scan, then its size (a broad `Count()` with no predicate counts the entity maps instead) |

All of them scan real data and return correct results (`src/Typhon.Engine/Ecs/public/EcsQuery.cs`). In particular, a query is never empty and `Count` is never 0 *merely because of plan shape*.

**Path A vs Path B is a performance decision only.** Both return the same entities, including the same MVCC born/died visibility gate on a `Versioned` archetype, and the planner chooses between them on the primary index's **fan-out** (rows per distinct key): Path A is taken when fan-out is high enough that per-key tree cost beats the per-cluster zone-map pass; at low fan-out Path B wins on every layout measured. A Transient index home always takes Path B, whose body never touches a tree and is therefore correct for either home. The equality of the two paths is asserted rather than assumed — `QueryPathEquivalenceTests` runs a key-type × operator × sign matrix through both with the choice forced, because while they agreed only by convention no end-to-end test could have told the difference.

### `FieldEvaluator`

[`Querying/public/FieldEvaluator.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/public/FieldEvaluator.cs)

```csharp
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct FieldEvaluator  // exactly 16 bytes
{
    public byte FieldIndex;      // index into IndexedFieldInfos (max 63)
    public byte FieldSize;
    public KeyType KeyType;      // Bool..Double; String64 reserved (see below)
    public CompareOp CompareOp;  // ==, !=, <, <=, >, >=
    public byte ComponentTag;    // 0 = T1, 1 = T2 (multi-component views)
    public byte BranchIndex;     // DNF branch (0 for AND view, 0..15 for OR view)
    public ushort FieldOffset;   // byte offset within component
    public long Threshold;       // 8-byte widened constant; float/double via reinterpret
}
```

`Evaluate(ref FieldEvaluator eval, byte* fieldPtr)` dispatches on `KeyType` to the right primitive comparator and short-circuits on the first false. `[MethodImpl(AggressiveInlining)]` on every step.

**Why no String64 evaluator:** the `Threshold` slot is 8 bytes — not large enough to hold a 64-byte `String64`. Predicates with string fields are rejected at `ResolveEvaluators` time by `QueryResolverHelper.MapFieldTypeToKeyType` (throws `NotSupportedException` for `FieldType.String`). The `String64BTree` still exists as an index — it just can't be used as a scalar predicate target. The `KeyType.String64` tag survives in `IndexStatistics` to flag "no selectivity stats for this index".

---

## 4. Execution — `EcsQuery` scans, `PipelineExecutor` helpers

[`Querying/internals/PipelineExecutor.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/internals/PipelineExecutor.cs)

`PipelineExecutor` is a **static class** (no `Instance`). Its B+Tree scan machinery was removed when the shared per-`ComponentTable` index home was replaced by per-archetype indexes (#629); the scan paths now live in `EcsQuery` (`ScanAllArchetypes`, `ScanPerArchetypeBTree`, `ScanPerArchetypeBTreeSelective`, `ExecuteOrderedClustered`, `ExecuteOrderedViaSortFallback`). Two static helpers remain:

- **`EvaluateFilters<T>(FieldEvaluator[] evaluators, Transaction tx, long pk)`** — reads component `T` for `pk` at the transaction's snapshot and evaluates every field predicate against it. Used by the navigation path (`EcsNavigationQueryBuilder`); `EcsQuery`'s scans do not call it.
- **`FindFKIndexOrdinal(ComponentTable ct, int fkFieldOffset)`** — maps a foreign-key field's byte offset to its ordinal in the per-archetype B+Trees' `IndexSlots` array. Used by navigation (`EcsNavigationQueryBuilder`, `NavigationView`) and by cascade delete (`Transaction.ECS.cs`).

### Iterator shape (in `EcsQuery`)

The B+Tree iteration lives in `EcsQuery`. For an `AllowMultiple = true` index, the tree exposes `EnumerateRangeMultiple(min, max)` / `EnumerateRangeMultipleDescending` — one outer `MoveNextKey` per distinct key, an inner `do { var values = enumerator.CurrentValues; ... } while (NextChunk());` for all chunks of multi-values at that key. For unique indexes it's a plain `foreach (var kv in EnumerateRange(min, max))`.

### View full scan — `EcsQuery.ExecuteFullScanAcrossArchetypes`

The full-scan entry point for view refreshes is `EcsQuery.ExecuteFullScanAcrossArchetypes`. `EcsView` holds an `EcsViewFieldReader` (an abstract typed wrapper for per-entity secondary predicate checks) and calls: `_query.ExecuteFullScanAcrossArchetypes(CachedPlan, CachedPlan.OrderedEvaluators, _componentTable, _entityIds)` (`Ecs/public/EcsView.cs`). `EcsViewFieldReader<T>` is the typed subclass used by the delta-check path for field evaluation via `TryOpen` + `TryRead<T>`.

### What's not there (audit clarifications)

There is **no** "batch 256 PKs into a stackalloc buffer" mechanism. There is no `Batch` or `BatchSize` constant in `PipelineExecutor` or `EcsQuery`. Streaming is per-entry: from the tree enumerator (Path A, ordered) or the cluster pass (Path B) into the caller's container, through a struct sink (`IEntityIdSink`).

---

## 5. View system

[`Querying/public/IView.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/public/IView.cs), [`Querying/public/ViewBase.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/public/ViewBase.cs), [`Ecs/public/EcsView.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Ecs/public/EcsView.cs)

### `IView` — registry-facing contract

```csharp
public interface IView
{
    int ViewId { get; }                // monotonic per-process
    int[] FieldDependencies { get; }   // indices into ComponentTable.IndexedFieldInfos
    bool IsDisposed { get; }
}
```

The `IView` surface deliberately omits the internal `ViewDeltaRingBuffer` — that's supplied separately at registration time. The registry holds the buffer but **not** the view: storing the `IView` reference would root the object and prevent the GC from collecting an abandoned view, keeping its buffer subscribed and receiving commit deltas indefinitely (#865).

### `ViewBase` — shared state

```csharp
public abstract class ViewBase : IView, IDisposable, IEnumerable<long>
{
    internal readonly HashMap<long> _entityIds = new();                      // POH-allocated entity-PK set
    private readonly Dictionary<long, DeltaKind> _deltas = new(16);          // per-tick delta map
    protected readonly FieldEvaluator[] Evaluators;
    internal ViewDeltaRingBuffer DeltaBuffer { get; }
    // ViewId, FieldDependencies, IsDisposed, SourceFile/Line/Method (caller-attribute capture)
}
```

The single concrete derived type is `EcsView<TArchetype>`.

`_entityIds` is the maintained working set. `_deltas` accumulates per-tick `DeltaKind` (Added / Removed / Modified) per PK; `ClearDelta()` drops the map. Idempotent compaction is done inline in `CompactDelta`: Added+Removed cancels, Modified+Removed promotes to Removed, Removed+Added becomes Modified.

### `EcsView<TArchetype>`

Five constructors, five modes:

| Mode | Trigger | Behavior |
|---|---|---|
| Membership | `EcsQuery` with no predicate (no `WhereField`, no `.Where`, no spatial, no T2 `Enabled`/`Disabled`) | Registers with `ArchetypeMembershipRegistry` (not `ViewRegistry`). `Refresh()` checks a structural epoch (O(1) gate); drains the spawn/destroy channel when it moved. Never re-executes the full query on quiet ticks. |
| Pull | `EcsQuery` without `WhereField` but with an opaque `.Where(lambda)`, a spatial predicate, or a T2 `Enabled`/`Disabled` filter | No evaluators, no `ViewRegistry` registration. `Refresh()` re-executes the full query every call. |
| Incremental (single AND branch) | One `WhereField` call | Single `ExecutionPlan`, ring buffer driven, registered with `ViewRegistry`. |
| Incremental (cached plan) | Same as above, with plan reuse for descriptor emission | Caches the plan in `ViewBase._cachedPlans` for per-tick `QueryPlan` span emission. |
| OR mode | Multiple DNF branches | One `ExecutionPlan` and one `FieldEvaluator[]` per branch. Per-entity `ushort` branch bitmap (`_branchBitmaps`) records which branches that entity currently satisfies. |

EntityId-facing surface:

- `EntityIdEnumerator GetEntityEnumerator()` — over the internal `HashMap<long>` keys cast to `EntityId`.
- `IReadOnlyList<EntityId> Added`, `Removed` — caches rebuilt from `ViewBase._deltas` on each `Refresh()`, so consumers can `foreach` typed handles instead of raw longs.
- `bool Contains(EntityId)` / `Contains(long)`, `int Count`, `bool HasChanges`.

### `DeltaKind` and `ViewDelta`

[`Querying/internals/DeltaKind.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/internals/DeltaKind.cs), [`Querying/public/ViewDelta.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/public/ViewDelta.cs)

```csharp
internal enum DeltaKind : byte { Added = 0, Removed = 1, Modified = 2 }

public readonly struct ViewDelta
{
    public readonly DeltaView Added;     // O(1) Count, O(1) Contains
    public readonly DeltaView Removed;
    public readonly DeltaView Modified;
    public bool IsEmpty { get; }
}
```

`ViewDelta` is a zero-allocation read-only handle over `ViewBase._deltas`. `DeltaView` is a filtered IReadOnlyCollection over the same dictionary that only enumerates entries matching its `DeltaKind` filter. Lifetime is "until the next `ClearDelta()`" — do not cache across refresh cycles.

### OR-mode bitmaps

When an OR view has N branches (1 ≤ N ≤ 16), each entity in `_entityIds` also has a `ushort` entry in `_branchBitmaps`: bit *i* set means "entity satisfies branch *i*". An entity is in the view iff its bitmap is non-zero. When an incoming delta clears the last branch, the entity is removed; when a new branch flips on, the bitmap is updated but the view membership doesn't change. This is why the DNF branch cap is 16 — the bitmap is a `ushort`.

### `ViewRegistry`

[`Querying/internals/ViewRegistry.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/internals/ViewRegistry.cs)

One per `ComponentTable`. Maps `fieldIndex → ViewRegistration[]` (copy-on-write — readers are lock-free, writers take a `Lock`).

```csharp
internal readonly struct ViewRegistration
{
    public readonly int ViewId;                       // NOT IView — holding the view would root it, blocking GC of abandoned views (#865)
    public readonly ViewDeltaRingBuffer DeltaBuffer;
    public readonly byte ComponentTag;                // 0 = T1, 1 = T2 (multi-component views)
}
```

On `RegisterView(IView, DeltaBuffer)` the registry inserts a `ViewRegistration` into each field-dependency bucket. On `DeregisterView`, it sweeps all buckets, removing every registration for that view (some views are registered under multiple component tags). Both `RegisterView` and `DeregisterView` also sweep registrations whose view was finalized without `Dispose` (`DeltaBuffer.IsAbandoned`), retiring the buffer and removing the entry.

### `ViewDeltaRingBuffer`

[`Querying/internals/ViewDeltaRingBuffer.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/internals/ViewDeltaRingBuffer.cs)

MPSC lock-free ring buffer. Per-view. **Default capacity 4096** (must be a power of two). SOA layout — separate arrays for the 24-byte `ViewDeltaEntry`, the 8-byte `tsn`, the 1-byte `flags`, the 1-byte `componentTag`, the 1-byte `written` marker — each starting at a 64-byte cache-line boundary, all backed by a **single `IMemoryAllocator.AllocatePinned` block** so the buffer accounts as one resource node.

Producer hot path is a CAS on a `PaddedLong _tail`; consumer hot path is a plain increment on a `PaddedLong _head` — `PaddedLong` is `[StructLayout(Explicit, Size = 64)]` to keep producer and consumer counters on separate cache lines. On overflow (`tail - head >= capacity`), the producer sets a sticky `_overflow = 1` flag and returns false; the owning view's next `Refresh()` reacts by doing a full re-scan and reporting `HasOverflow`.

`ViewDeltaEntry` is exactly **24 bytes**:

```csharp
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct ViewDeltaEntry  // 24 bytes
{
    public long EntityPK;        //  8 B offset  0
    public KeyBytes8 BeforeKey;  //  8 B offset  8
    public KeyBytes8 AfterKey;   //  8 B offset 16
}
```

`KeyBytes8` is an 8-byte opaque field key — sized to fit any indexed scalar exactly. Larger key types (String64) aren't supported as view predicates, so 8 B is sufficient.

---

## 6. Statistics — selectivity estimation

The planner can't pick the most selective index without per-field cardinality estimates. Typhon maintains three sketches per indexed field, rebuilt by a background worker.

### `StatisticsWorker`

[`Querying/internals/StatisticsWorker.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/internals/StatisticsWorker.cs)

Dedicated background thread. Wakes every `PollIntervalMs`. For each archetype with a `ClusterState`: if `ArchetypeClusterState.MutationsSinceRebuild` exceeds `MutationThreshold` and the estimated live entity count ≥ `MinEntitiesForRebuild`, it triggers a `StatisticsRebuilder.RebuildClusterAll(...)` pass. Page-granularity sampling kicks in above `SamplingMinEntities`. There is no per-`ComponentTable` sweep: cluster-backed archetypes store no entities in `ComponentSegment`, so such a pass would scan nothing.

### `StatisticsOptions`

[`Querying/public/StatisticsOptions.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/public/StatisticsOptions.cs)

| Property | Default | Meaning |
|---|---|---|
| `MutationThreshold` | 1000 | Index mutations before a rebuild triggers |
| `PollIntervalMs` | 5000 | Worker poll cadence (floor-clamped to 100) |
| `MinEntitiesForRebuild` | 100 | Skip tables smaller than this |
| `SamplingMinEntities` | 10000 | Above this, page-sample instead of full-scan |
| `Enabled` | `true` | Master switch |

### Distinct values

There is no cardinality sketch. `IndexStatistics.DistinctValues` returns the B+Tree's `EntryCount`: the tree holds one leaf entry per distinct key, for a unique and an AllowMultiple index alike, so the count is exact, live and free. A HyperLogLog used to be rebuilt alongside the other statistics; nothing read it, and it was removed.

### `MostCommonValues` (MCV)

[`Querying/internals/MostCommonValues.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/internals/MostCommonValues.cs)

Top-100 values by count. Entries are sorted by value (not by count) for **O(log K) binary search** on equality probes. `TotalEntities` and `RemainingEntries` let the estimator interpolate counts for values not in the top-K. ~1.8 KB per field. Immutable after build.

### `Histogram`

[`Querying/internals/Histogram.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/internals/Histogram.cs)

Equi-width: **100 buckets** spanning `[MinValue, MaxValue]`. ~1.6 KB per field. `BucketCount[i]` is the number of entries falling into bucket *i*. O(1) bucket lookup. Handles ranges that span the signed-long boundary (e.g., order-preserving float encoding) via unsigned subtraction.

Bounds and buckets are coordinates on a `HistogramAxis` fixed at build time from the live min/max. Integer keys keep their order (a `ulong` is sign-flipped so values at or above 2^63 sort last); float/double keys map **linearly in value**, so equi-width buckets cut the numeric range evenly — bucketing the IEEE bit pattern instead would put the two sides of zero ~2^63 apart. Both producers, the background rebuild and the shell's `stats-rebuild` (`IndexStatistics.RebuildHistogram`), go through [`HistogramBuilder`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/internals/HistogramBuilder.cs), and the estimator queries with keys (`EstimateKeyRange`), so all three agree on one coordinate system.

### `AdvancedSelectivityEstimator`

[`Querying/internals/AdvancedSelectivityEstimator.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Querying/internals/AdvancedSelectivityEstimator.cs)

Singleton (`AdvancedSelectivityEstimator.Instance`). The priority chain:

| Op | Primary | Fallback |
|---|---|---|
| `==` | MCV exact lookup (O(log K)) | B+Tree point seek (O(log N)) |
| `!=` | `total − Equal(threshold)` | same |
| `<`, `<=`, `>`, `>=` | Histogram range estimation | uniform distribution over `[min, max]` |

Floats/doubles skip the ±1 boundary adjustment for `>` / `<` (bit-level ±1 can cross NaN boundaries); the approximation error is at most 1 entity. Replaces the older `BasicSelectivityEstimator` and `HistogramSelectivityEstimator`, both removed. When no stats exist, it degrades gracefully to a B+Tree point-seek (equality) or a uniform-distribution guess (range).

---

## 7. Pending-spawn visibility

A transaction can `Spawn` an entity and then immediately query — the query must see its own uncommitted writes. But pending spawns are held on `Transaction.PendingSpawns` (a list); they have no entry in the `EntityMap` yet, and crucially **no entry in any secondary index**, because indexes are populated by the commit pipeline.

`EcsQuery` handles this in two places:

- **Targeted scan** (`WhereField` path): after the index-driven scan, `ExecuteTargeted` calls `CollectPendingSpawnsWithFieldFilter(result)` ([`EcsQuery.cs`](https://github.com/Log2n-io/Typhon/blob/main/src/Typhon.Engine/Ecs/public/EcsQuery.cs)). For each entry in `tx.PendingSpawns`: skip if in `PendingDestroys`, skip if not in archetype mask, then evaluate the **compiled predicate** (`_pendingSpawnFieldFilter`) via `tx.Open(id).TryRead<T>(out value) && predicate(value)`. The compiled `Func<T,bool>` is deferred — it's only `.Compile()`d on first invocation (Expression.Compile costs ~100+ µs) and cached in a closure.
- **Broad scan** (opaque `Where<T>(Func<T,bool>)`): pending spawns are reached by `CollectMatching`, which enumerates archetype `EntityMap`s — but `tx.Open(id)` resolves to the pending-spawn data, so opaque `Where` filters work transparently for pending entities.

`PendingDestroys` is checked first in both paths — an entity that was spawned and then destroyed in the same transaction is invisible to its own queries.

---

## 8. Subscriptions — pushing state to external clients

Replication to remote clients has its own chapter: **[15-subscriptions](15-subscriptions.md)**. It does not read views: it is built from
declared projections and answered from geometry, so the view machinery in [§5](#5-view-system) is unaffected by it.


---

## See also

- [01-foundation](01-foundation.md) — `HashMap<T>` (POH allocation, used as `ViewBase._entityIds`), `EpochManager` / `EpochGuard` (pinning during scans)
- [03-indexing](03-indexing.md) — B+Tree iterators (`EnumerateRange`, `EnumerateRangeMultiple`) that the executor streams from
- [06-ecs](06-ecs.md) — where `EcsQuery` and `EcsView` live, `EntityRef` enumeration, archetype masks, `Transaction.Open` / `TryRead`
- [07-spatial](07-spatial.md) — how `WhereInAABB` / `WhereNearby` / `WhereRay` / `WhereFrustum` translate to R-Tree queries
- [12-observability](12-observability.md) — the `Query*` trace event kinds (`QueryParse`, `QueryPlan`, `QueryEstimate`, `QueryExecuteIndexScan` / `QueryExecuteIterate` / `QueryExecuteFilter` / `QueryExecutePagination`, …); `QueryDefinitionDescribe` for caller attribution
