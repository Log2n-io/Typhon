---
uid: feature-ecs-entity-relationships
title: 'Entity Relationships'
description: 'Typed EntityLink references plus declarative cascade delete and reactive FK joins.'
---

# Entity Relationships
> Typed `EntityLink<T>` references plus declarative cascade delete and reactive FK joins.

**Status:** ✅ Implemented · **Visibility:** Public · **Level:** 🔵 Core · **Category:** [Ecs](./README.md)

## 🎯 What it solves

Entities rarely stand alone — bags own items, characters own equipment, guilds own members. An ECS needs a
relationship model with the same guarantees as the rest of the database: type-checked endpoints (not raw
integer IDs), indexed reverse lookups, predictable cleanup when a parent goes away, and reactive joins for views
that must stay live as relationships change. `EntityLink<T>` plus the indexing/cascade/navigation machinery
built on top of it covers 1:1, 1:N, and N:M relationships, and hierarchical trees, without ad-hoc bookkeeping.

## ⚙️ How it works (in brief)

`EntityLink<TArchetype>` is an 8-byte, archetype-checked wrapper around `EntityId` — `EntityLink<Building>`
accepts `Building` or any descendant archetype, `EntityLink.Null` means "no reference." Marking the field
`[Index]` gives an indexed FK: a child stores a link to its parent (1:N, "FK on child"), or a parent stores a
`ComponentCollection<EntityLink<T>>` of children (1:N, "collection on parent"); the two compose for bidirectional
access. `[Index(OnParentDelete = CascadeAction.Delete)]` on an FK field makes `tx.Destroy()` on the parent
recursively destroy every child still pointing to it — validated cycle- and diamond-free at registration.
The index stores the link as the referenced id, so "which items are in this bag?" is a `WhereField` seek on
that index, and reactive FK joins (`NavigateField`/`NavigationView`, see [Query System](./query-system.md)) take
the `EntityLink<T>` field directly.

## 💻 Usage

```csharp
public struct ItemData
{
    [Index(AllowMultiple = true, OnParentDelete = CascadeAction.Delete)]
    public EntityLink<Bag> Owner;
    public int Damage;
}

public struct BagData
{
    public int Capacity;
}

// FK on child — O(1) reverse lookup, no contention on the parent
EntityId itemId = tx.Spawn<Item>(Item.Data.Set(new ItemData { Owner = bagId, Damage = 15 }));

// "Items in this bag": a seek on the Owner index
foreach (EntityRef item in tx.Query<Item>().WhereField<ItemData>(i => i.Owner == bagId))
{
    ItemData data = item.Read<ItemData>();
}

// "Items in a bag of capacity > 10": a join through the same index
HashSet<EntityId> items = tx.Query<Item>()
    .NavigateField<ItemData, BagData>(i => i.Owner)
    .Where((i, b) => b.Capacity > 10)
    .Execute();

// Safe follow of a possibly-stale link
if (tx.TryOpen(item.Read<ItemData>().Owner, out EntityRef bag))
{
    // alive — use it
}

// Cascade delete — destroying the bag destroys every Item whose Owner points to it
tx.Destroy(bagId);
```

| Relationship shape | Mechanism | Reverse lookup | Reactive join (`NavigateField`) |
|---------------------|-----------|-----------------|-----------------|
| 1:1 | `EntityLink<T>` field, optionally `[Index]` | Only if indexed | Needs `[Index(AllowMultiple = true)]` |
| 1:N (FK on child) | `[Index(AllowMultiple = true)]` `EntityLink<T>` | O(1) field read | ✅ on the link field |
| 1:N (collection on parent) | `ComponentCollection<EntityLink<T>>` | Not indexed | Not applicable |
| N:M | Junction archetype with two indexed `EntityLink<T>` fields | Both sides indexed | ✅ on either link field |

## ⚠️ Guarantees & limits

- `EntityLink<T>` is 8 bytes, same layout as `EntityId` — zero overhead over a raw reference; construction
  asserts (debug builds) that the target archetype is in `T`'s subtree.
- A unique `[Index]` (no `AllowMultiple`) on an `EntityLink<T>` field rejects a second entity claiming the same
  target — enforced at index-update time, at commit.
- Cascade delete (`OnParentDelete = CascadeAction.Delete`) only follows indexed FK fields; the cascade graph is
  validated at registration — cycles and diamonds both fail startup with a descriptive error, so cascade is
  always a bounded tree traversal. All cascaded destroys commit atomically with the parent destroy.
- The cascade takes the children the parent has **now**, not at the destroyer's snapshot: they are looked up when
  `Destroy()` runs and again at commit, alive at HEAD, with the transaction's own spawns and FK writes counted. A
  child committed or re-keyed onto the parent by another transaction before the destroy commits is destroyed too;
  one moved to another parent first survives.
- A commit that points a cascade FK at a destroyed parent, or one a committing transaction is destroying, throws
  `ForeignKeyViolationException` (`ErrorCode` 4002) with nothing changed; the transaction stays open, to be fixed
  or rolled back. `ParentDying` (and `IsTransient`) says the parent was only being destroyed — that destroy may
  still abort. A destroy waits for the commits that passed this check on its parent, so no child slips past it.
  Every write of a component holding a cascade FK is checked, the key unchanged too: the write publishes the value
  the transaction read, which may name a parent destroyed since. Limits: a `SingleVersion` FK written in place (the
  default TickFence discipline) is visible at once and checked by no commit — a re-key onto a parent after its
  destroy's commit-time lookup outlives it; use the Commit discipline for such a field when that matters. A
  `Transient` cascade FK is followed through its index only.
- `ComponentCollection<EntityLink<T>>` relationships are not indexed — no reverse lookup, no independent query
  on members, and concurrent writers to the same parent collection conflict: without a `ConcurrencyConflictHandler` the last
  writer wins (the conflict is only counted), so merge the adds in a handler passed to `Commit(handler)`. Cascade for these is a parent-side iterate-and-destroy, not an index scan.
- Opening a stale (destroyed, non-cascaded) link fails the MVCC visibility check; use `tx.TryOpen` to handle it
  without an exception.
- An indexed `EntityLink<T>` (or bare `EntityId`) field is queried like any indexed field: `WhereField` with `==`
  against a link or an `EntityId` seeks its index, in any spelling C# accepts (`i.Owner == bagId`,
  `i.Owner.Id == bagId`, …); `!=` is evaluated per row, as on any field; `ToView()` over it is incremental. A link
  has no order, so there are no range comparisons on it. Test a link for null with `link.IsNull` or
  `== EntityLink<T>.Null`: `link == default` is ambiguous, because a link and an `EntityId` convert to each other. `Where<T>(Func<T, bool>)` still works but visits every entity; analyzer TYPHON017 offers the
  rewrite.
- `NavigateField` takes an `EntityLink<T>` field (`i => i.Owner`) with no `[ForeignKey]`: the join's target
  component must be carried by `T` or an archetype derived from it, or the join throws. A `long` or `EntityId` FK
  field still declares its target with `[ForeignKey(typeof(TargetComponent))]`.
- A navigation takes only its source query's archetype set (`Query`/`QueryExact`, `With`, `Without`): `Execute` and
  `ToView()` hold the same sources. `Enabled`/`Disabled`, `WhereField`, `Where`, spatial predicates, `InRealm` and
  `OrderBy`/`Skip`/`Take` on the source query throw `NotSupportedException` at `NavigateField`; put source
  conditions in the navigation's own `Where((s, t) => ...)`. The archetype set is taken when the view is built: an
  archetype registered afterwards is not admitted (the query's mask does not admit it either). A navigation builder
  made from the engine has no set: its population and source changes admit every archetype carrying the source
  component, later ones included, while its target fan-out, like every navigation view's, covers the archetypes that
  existed when it was built.

## 🧪 Tests

- [CascadeDeleteTests](https://github.com/Log2n-io/Typhon/blob/main/test/Typhon.Engine.Tests/Data/ECS/CascadeDeleteTests.cs) — cascade graph validation, multi-level and mixed-ownership cascade, already-dead children, same-transaction cascade
- [CascadeHeadTests](https://github.com/Log2n-io/Typhon/blob/main/test/Typhon.Engine.Tests/Data/ECS/CascadeHeadTests.cs) — children committed or re-keyed after the destroyer's snapshot and after `Destroy()`, the destroyer's own re-keys, in-place `SingleVersion` re-keys before the fence, the referential check and the destroyer/referrer handshake
- [EcsHardeningTests](https://github.com/Log2n-io/Typhon/blob/main/test/Typhon.Engine.Tests/Data/ECS/EcsHardeningTests.cs) — `EntityLink<T>` implicit conversion round-trip, null detection, `IsAlive`/`Open` via a link, deep cascade hierarchies
- [EcsNavigationTests](https://github.com/Log2n-io/Typhon/blob/main/test/Typhon.Engine.Tests/Data/ECS/EcsNavigationTests.cs) — `NavigateField` reactive FK join, combined source/target predicates, incremental view over the join
- [EntityLinkQueryTests](https://github.com/Log2n-io/Typhon/blob/main/test/Typhon.Engine.Tests/Data/Query/EntityLinkQueryTests.cs) — `WhereField` on a link field in each storage mode, every spelling, links of a derived archetype, the index seek, pending spawns, unique links, bare and nullable `EntityId`, `ToView` (incl. OR), `NavigateField` over a link (polymorphic target, target- and source-side view updates) and over a `[ForeignKey]` `EntityId`

## 🔗 Related

- Source: `src/Typhon.Engine/Ecs/public/EntityLink.cs`, `src/Typhon.Engine/Ecs/public/EcsNavigationQueryBuilder.cs`,
  `src/Typhon.Engine/Ecs/internals/ArchetypeRegistry.cs` (cascade graph validation)
- Related features: [Query System](./query-system.md), [Automatic Secondary Indexes](../Indexing/secondary-index-storage-modes/README.md),
  [ECS Query API](../Querying/README.md)

<!-- Deep dive: claude/design/Ecs/08-entity-relationships.md -->
