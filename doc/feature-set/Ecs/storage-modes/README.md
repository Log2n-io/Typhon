---
uid: feature-ecs-storage-modes-index
title: 'Storage Modes'
description: 'Pick durability and write cost per component type — from microsecond ACID to nanosecond scratch memory, in one engine.'
---

# Storage Modes
> Pick durability and write cost per component type — from microsecond ACID to nanosecond scratch memory, in one engine.

**Status:** ✅ Implemented · **Visibility:** Public · **Level:** 🟢 Start Here · **Category:** [Ecs](../README.md)

## 🎯 What it solves

Game and server workloads mix data with wildly different needs: a position updated every tick can tolerate
losing a few frames, while inventory or currency can never be lost or read half-written. Forcing all of it
through one storage tier means either paying full ACID cost for high-frequency data or risking real state on a
fast-but-loose tier. Storage Modes let each *component type* — not the whole database — declare its own point
on the durability/performance spectrum, so a single entity can mix a `Versioned` wallet with a `SingleVersion`
position and a `Transient` animation cursor.

## ⚙️ How it works (in brief)

`StorageMode` is set via `[Component(StorageMode = ...)]` and cannot change yet once a database holds the component:
re-declaring it with a different mode throws `InvalidOperationException` on reopen, whatever the revision. `Versioned` keeps a full MVCC revision chain
(snapshot isolation, zero loss once the WAL is flushed); `SingleVersion` stores one in-place HEAD slot with WAL tick-fence durability
(≤1 tick loss); `Transient` is heap-only and never persisted. All three are read and written through the same
`EntityRef.Read<T>()` / `EntityRefMut.Set<T>()` calls — only the cost and guarantees differ, not the API. A runtime
commit discipline (`CommitDiscipline.Commit`) layers commit-time, zero-loss atomicity onto the `SingleVersion` layout
without paying for a revision chain.

## Sub-features

| Sub-feature | Use it for | Write cost (Zen 4)      | Durability | `Rollback` reverts it |
|-------------|-----------|-------------------------|------------|-----------------------|
| [Versioned](./storage-mode-versioned.md) | Inventory, economy, progression, anything needing snapshot isolation or AS-OF reads | ~250 ns                 | Zero loss once the WAL is flushed, full ACID | yes |
| [SingleVersion (Tick-Fence Durability)](./storage-mode-singleversion.md) | Position, velocity, health, cooldowns — high-frequency, loss-tolerant | ~40 ns                  | ≤1 tick loss | no — written in place |
| [Transient](./storage-mode-transient.md) | Animation state, input buffers, pathfinding scratch, targeting info | ~40 ns                  | None — gone on crash | no |
| [Commit Discipline](./storage-mode-committed.md) | A `SingleVersion` write that must be rollback-able, atomic and zero-loss without MVCC (teleport, item pickup, currency debit) | ~40 ns + commit publish | Zero loss, atomic, no chain | **yes** — O(1), staging discarded |

## ⚠️ Guarantees & limits

- Changing the `StorageMode` of a component a database already holds is not supported yet ([#546](https://github.com/Log2n-io/Typhon/issues/546)): the open refuses it, even with a new revision. Declare the component under another name, or recreate the database.
- An entity can freely mix component types across all three modes (`Spawn`/`Open`/`OpenMut`/`Destroy` work
  uniformly); rollback semantics differ per mode — the Rollback column above is the short answer, each
  sub-feature has the long one.
- Indexes, spatial queries, and ECS lifecycle (Spawn/Destroy/Enable) are available in all three modes, but with
  different freshness/synchronicity guarantees — check the Storage Mode Feature Matrix (linked below) before
  committing to a mode.
- The mode choice is silent at the API level — picking `Versioned` for scratch data overpays, picking
  `SingleVersion` for currency under-protects. There is no compiler or runtime guard for "wrong mode for this
  data."

## 🧪 Tests

- [StorageModeReadWriteTests](https://github.com/Log2n-io/Typhon/blob/main/test/Typhon.Engine.Tests/Data/StorageModeReadWriteTests.cs) — an entity mixing all three modes, uniform `Read`/`Set` across them, per-mode rollback/dirty-bitmap behavior
- [StorageModeInfrastructureTests](https://github.com/Log2n-io/Typhon/blob/main/test/Typhon.Engine.Tests/Data/StorageModeInfrastructureTests.cs) — `[Component(StorageMode = ...)]` attribute defaults, per-mode segment allocation differences
- [StorageModeRevisionLockTests](https://github.com/Log2n-io/Typhon/blob/main/test/Typhon.Engine.Tests/Data/ECS/StorageModeRevisionLockTests.cs) — a `(name, revision)` re-declared with a different `StorageMode` on reopen throws

## 🔗 Related

- Sub-features: [Versioned](./storage-mode-versioned.md), [SingleVersion (Tick-Fence Durability)](./storage-mode-singleversion.md), [Transient](./storage-mode-transient.md), [Commit Discipline](./storage-mode-committed.md)

<!-- Deep dive: claude/design/Ecs/06-storage-modes.md, claude/design/Ecs/01-motivation.md, claude/overview/04-data.md — Storage Mode Feature Matrix -->
