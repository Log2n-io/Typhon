# Typhon

**A real-time, low-latency ACID database engine for .NET.**

Typhon is an embedded database engine built on an **ECS (Entity-Component-System)** architecture with
**MVCC snapshot isolation**, engineered for microsecond-level performance. It targets workloads that need
transactional correctness *and* tight, predictable latency — real-time simulations, game servers, and
in-process analytical/transactional (HTAP-shaped) data.

> ⚠️ **Alpha.** This package is published as a prerelease. APIs, on-disk formats, and defaults will
> change without notice until the first stable release. Not for production use yet.

## Fastest way to see it work

Don't start from an empty project. The `typhon` CLI scaffolds a runnable, already-profiled app:

```bash
dotnet tool install --global Typhon.Cli --prerelease
typhon new MyApp && cd MyApp
dotnet run                  # deploys a world shard, ticks the runtime, writes a trace
typhon ui --open-latest     # open that trace in the Workbench profiler
typhon ui --open-db         # browse the database you just created
```

That gives you a working data model, tick systems, and config-driven profiling — with no code to write and
nothing else to install. See the [`Typhon.Cli`](https://www.nuget.org/packages/Typhon.Cli) package for the
scaffolder, the shell, and `typhon telemetry` (which tunes what gets traced without touching your code).

## Install

To add the engine to an existing project:

```bash
dotnet add package Typhon --prerelease
```

Prerelease packages are opt-in — the `--prerelease` flag (or checking "Include prerelease" in your IDE)
is required.

## What's in the box

This package bundles the engine's public surface:

- **Engine** — transactions, component tables, B+Tree indexes, storage/persistence, MVCC, the runtime, Subscriptions (replication).
- **Profiler** — the in-box CPU/event profiler APIs.
- **Schema.Definition** — the `[Archetype]` / component-definition attributes.

It depends on [`Typhon.Protocol`](https://www.nuget.org/packages/Typhon.Protocol) — the Subscriptions wire format and the replication
attributes — which a contracts assembly shared with clients can reference alone.

**Source generators** ship alongside: decorate a partial class with `[Archetype]` and Typhon generates the strongly-typed, zero-copy
component accessors for it at compile time; `[Replicated]` / `[ReplicatedMessage]` declare what Subscriptions send.

**Analyzers** ship too, and run in every project that references this package directly: they catch at build time the mistakes Typhon would
otherwise report late or never — an undisposed transaction, a component layout the schema cannot describe, a hidden copy of an entity handle.
Each diagnostic links to its fix: <https://doc.typhondb.io/latest/guides/diagnostics.html>.

## Serving remote clients

Subscriptions replicate engine state to game clients, browsers and bots. Host the WebSocket endpoint with
[`Typhon.Subscriptions.AspNetCore`](https://www.nuget.org/packages/Typhon.Subscriptions.AspNetCore); clients use
[`Typhon.Client`](https://www.nuget.org/packages/Typhon.Client) (.NET), [`@typhondb/client`](https://www.npmjs.com/package/@typhondb/client)
(TypeScript) or the C SDK from the [GitHub releases](https://github.com/Log2n-io/Typhon/releases). Guide:
<https://doc.typhondb.io/latest/guides/07-subscriptions.html>

## Using with an AI coding agent

Typhon is new — it's in no model's training data, so a coding agent will guess a SQL-shaped API by
default. Point it at **<https://doc.typhondb.io/llms.txt>** (most agent tools probe it automatically),
or paste this primer:

> Typhon is an ECS database (not SQL). Model data as `[Component("Name", 1)]` blittable structs (public
> fields, ≥ 8 bytes when Versioned; any namespace); an archetype is `[Archetype] partial class Foo : Archetype<Foo>` with
> `public static readonly Comp<T> X = Register<T>();`. Open with `DatabaseEngine.Open(path, o => o.Register<T>())`,
> registering every component; do all writes in `using var tx = dbe.CreateQuickTransaction(); … tx.Commit();`,
> mutating via `tx.OpenMut(id)`. Query with `tx.Query<Foo>().WhereField<T>(x => …)` on an `[Index]` (not LINQ;
> `Where<T>` is a full scan); read an entity via `tx.Open(id).Read(Foo.X)`. In systems, declare every component
> touched (`Writes<T>()`/`Reads<T>()`/…) — undeclared reads race silently.

Full guide: <https://doc.typhondb.io/latest/guides/using-with-ai-coding-agents.html>

## Requirements

- **.NET 11** (`net11.0`).

For a host with a fixed schema, see the [Native AOT guide](https://doc.typhondb.io/latest/guides/native-aot.html). The base profiler is included. JIT hosts can add [Typhon.Diagnostics](https://www.nuget.org/packages/Typhon.Diagnostics) for CPU sampling and Windows scheduling traces.

## Links

- Documentation: <https://doc.typhondb.io>
- Website: <https://typhondb.io>
- Source: <https://github.com/log2n-io/Typhon>

## License

Source-available. See the bundled `LICENSE.md`. Pre-1.0 use is unrestricted.
