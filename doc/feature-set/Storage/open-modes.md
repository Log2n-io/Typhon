---
uid: feature-storage-open-modes
title: 'Open Modes & Expected Identity'
description: 'Open an existing database without ever creating one, create one without ever opening one, and refuse any database but the expected one.'
---

# Open Modes & Expected Identity
> Open an existing database without ever creating one, create one without ever opening one, and refuse any database but the expected one.

**Status:** ✅ Implemented · **Visibility:** Public · **Level:** 🔵 Core · **Category:** [Storage](./README.md)

## 🎯 What it solves

By default an open creates the database when there is none. That suits a server with one fixed path, not a host that offers "Open saved world" and "Create world": a mistyped path becomes an empty world, and a name already taken opens somebody's save. Checking for the file first doesn't settle it, since the bundle can change between the check and the open. These modes make the open itself enforce the choice, before anything in the bundle changes.

## 💻 Usage

```csharp
// "Open saved world": never creates.
using var dbe = DatabaseEngine.Open(path, o => o.Register<Position>().OpenExisting());

// The same, and only the world the user picked (its DatabaseId, saved earlier).
using var dbe = DatabaseEngine.Open(path, o => o.Register<Position>().OpenExisting(expectedDatabaseId));

// "Create world": never opens.
using var dbe = DatabaseEngine.Open(path, o => o.Register<Position>().CreateNew());
```

The same calls work in `services.AddTyphon(o => …)`. The last one wins. They set `PagedMMFOptions.OpenMode` and `ExpectedDatabaseId`, which `ConfigureStorage` also reaches.

These refusals are `StorageException`s, told apart by `ErrorCode`:

| At the path | Default | `OpenExisting` | `CreateNew` |
|---|---|---|---|
| Nothing, or an empty bundle directory | creates | `DatabaseNotFound` | creates |
| A database | opens | opens | `DatabaseAlreadyExists` |
| A database with another id than expected, or none | — | `DatabaseIdentityMismatch` | — |
| A database whose creation was interrupted | `InvalidDatabaseBundle` | `InvalidDatabaseBundle` | `DatabaseAlreadyExists` |
| WAL segments or a restore marker, but no data file | `InvalidDatabaseBundle` | `InvalidDatabaseBundle` | `InvalidDatabaseBundle` |
| Other leftovers, no data file | creates | `DatabaseNotFound` | `InvalidDatabaseBundle` |
| A file instead of a directory | `InvalidDatabaseBundle` | `InvalidDatabaseBundle` | `InvalidDatabaseBundle` |

Other failures keep their own type:
- A database held by a live process is a `DatabaseLockedException`, except for `CreateNew`, which answers `DatabaseAlreadyExists` without asking for the lock.
- A parent directory that does not exist is an `OptionsValidationException` when the mode may create, and `DatabaseNotFound` for `OpenExisting`.
- A damaged data file, including one whose creation was killed in its first moments, is a plain `Exception` wrapping a `DatabaseIntegrityException`.

## ⚠️ Guarantees & limits

- **A refusal leaves the data file and the WAL as they were.** An identity refusal takes and releases `db.lock`, and clears one left by a dead process. If a [yieldable](./file-locking-lifecycle.md) holder such as the Workbench has the database, it is asked to release it first.
- **The identity is checked on the file the engine goes on to use**, before crash recovery. A bundle replaced since the host looked at it is caught.
- **A copy keeps its `DatabaseId`.** The check tells two databases apart, not two copies of one. WAL segments carry no id, so a foreign `wal/` beside the right data file is not detected.
- **`OpenExisting(Guid.Empty)` throws.** An empty id is one the host failed to load, not a request to skip the check.
- **Of several concurrent creators, at most one succeeds.** The others get `DatabaseLocked` or `DatabaseAlreadyExists`.
- **A `CreateNew` that throws can be retried.** Whatever step failed (an option, a registration, a `Seed`), the database it had started is removed and an empty bundle directory remains. Not when a WAL directory outside the bundle holds segments: everything is then kept, and the log says so. On the individual `Add*` chain, this covers the engine's construction only.
- **A process killed during a creation leaves a partial bundle.** `CreateNew` refuses it as an existing database, the other modes as an interrupted or damaged one. It holds no data; deleting it is the host's decision.
- **Deleting only `data` does not reset a database**, in any mode: its WAL remains, and the open refuses. Delete the whole bundle ([`EnsureFileDeleted`](../Hosting/ensure-file-deleted.md)), and the WAL directory if you configured one elsewhere.
- **`SchemaMatch.Exact` implies `OpenExisting`.**
- A data file whose WAL is missing after a crash is not refused by these modes ([#1657](https://github.com/Log2n-io/Typhon/issues/1657)).

## 🧪 Tests

- [DatabaseOpenModeTests](https://github.com/Log2n-io/Typhon/blob/main/test/Typhon.Engine.Tests/Storage/DatabaseOpenModeTests.cs) — bundles compared byte for byte around each refusal, failed and interrupted creations, racing creators

## 🔗 Related

- Source: `src/Typhon.Engine/Storage/public/DatabaseOpenMode.cs`, `src/Typhon.Engine/Storage/public/PagedMMFOptions.cs`, `src/Typhon.Engine/Storage/internals/PagedMMF.cs` (`RefuseByOpenMode`)
- Rules: `OPEN-01`..`OPEN-05` in `rules/durability.md`
- Sibling: [Database File Locking & Lifecycle](./file-locking-lifecycle.md)
