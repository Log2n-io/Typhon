---
uid: guide-native-aot
title: 'Publishing with Native AOT'
description: 'Take the world shard from the guide through a native publish, check the reopened database and bind a custom subscription message.'
---

# Publishing with Native AOT

In [chapter 1](01-first-app.md) you built a world shard. You know the character's components, the archetypes
and the systems when you ship it. That's a good fit for **Native AOT** — the .NET SDK compiles the app and
the engine into a native executable for one platform.

The key question is **when do you learn the schema?** If a user picks an assembly after the process starts,
as they can in the [Workbench](../tools/workbench/index.md) or the Shell, keep that host on the JIT runtime
and leave trimming off. You can still use it to inspect a database written by your native server.

Start with the JIT for a long-running shard. In the [original experiment](https://github.com/Log2n-io/Typhon/issues/409),
the native process spent about 57% less time before `Main` but delivered about 13% fewer steady-state updates per second.
Those figures describe that workload. Measure your own tick budget, startup cost and memory use before choosing a deployment.

## Build the host

The engine, schema definitions, profiler, protocol, client and both ASP.NET Core integrations run the AOT,
trimming and single-file analyzers on .NET 11. These checks run when the libraries build. Your host decides
how to publish the application.

Keep the [`Typhon` package](packages.md) and its source generators enabled. Put these properties in the
**executable** project. Setting `PublishAot` on the entire solution would also target the .NET Standard compiler extensions.

```xml
<PropertyGroup>
  <TargetFramework>net11.0</TargetFramework>
  <PublishAot>true</PublishAot>
  <TrimmerSingleWarn>false</TrimmerSingleWarn>
</PropertyGroup>
```

Install the [native toolchain](https://learn.microsoft.com/dotnet/core/deploying/native-aot/) for your platform.
From the app directory, publish for the machine you're building on. For example, on x64 Linux run

```sh
dotnet publish -c Release -r linux-x64
```

Run the executable under `bin/Release/net11.0/linux-x64/publish/`. On x64 Windows use `win-x64` in both places.
Test a real write, a query and a reopen. A publish can succeed even when the runtime lacks layout information for a field.

## What the generator can see

The generated module initializer registers [components and archetypes](02-modeling.md) before your code runs.
If you register an archetype yourself, use `DatabaseEngine.RegisterArchetype<T>()`. For a schema assembly that
references only the schema definitions, call `DatabaseEngine.RegisterComponentCollectionFactory<T>()` in the
host for each collection **element** type before opening the database.

For [subscriptions](07-subscriptions.md), the built-in `Utf8Text64` and `Utf8Text256` work out of the box. Suppose
you've defined a smaller `ChatText` implementing `IInlineUtf8Text`. The command and event binders expect a
`ushort` byte count at offset zero followed by exactly `Capacity` bytes. Swapping those fields leaves the size
unchanged but the binder would read the first two bytes of your message as its length. Typhon checks that offset
at startup and rejects the reversed layout.

When the generator sees a concrete `Command<Say>` or `Event<Said>` call, it registers accessible custom text
fields and preserves the fields of nested structs it can name. For layouts it can inspect in full, it also
records whether a command or event can be read by offset and whether a nested component or collection element holds
a `String1024`. Both checks include private fields. A reference assembly can omit those fields, so Typhon
checks incomplete layouts at startup.

If you hide the concrete message behind a generic helper, register the text type yourself before starting
the runtime.

```csharp
SubscriptionsRegistry.RegisterInlineText<ChatText>();
```

A native host rejects an incomplete layout if it cannot verify the fields of a nested type. For a private
type in another assembly, register that type from code that can name it, before the host opens the database.
Repeat for nested types that the generator cannot reach. Registration keeps the fields available for inspection.
It does not make a `bool` or `char` safe to read by offset.

```csharp
GeneratedSchemaRegistry.RegisterNestedFields(typeof(Header));
```

For query predicates, use literals or capture values in locals. A native host cannot compile an arbitrary
constant expression at runtime. For example, compute `var limit = baseline + margin;` before passing
`x => x.Level > limit` to the query.

## Verify the executable

From a repository checkout you can run the guide's systems under both runtimes. In PowerShell 7 on an x64 host run

```powershell
./scripts/aot-compare.ps1 -Runs 3 -Ticks 300
$rid = [System.Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
dotnet publish test/Typhon.Subscriptions.E2EHost -c Release -r $rid -p:TyphonNative=true
$hostDir = "test/Typhon.Subscriptions.E2EHost/bin/Release/net11.0/$rid/publish"
$exe = if ($IsWindows) { 'Typhon.Subscriptions.E2EHost.exe' } else { 'Typhon.Subscriptions.E2EHost' }
& "$hostDir/$exe" --check-layouts
& "$hostDir/$exe" --check-websocket
```

The script runs the same workload under JIT and Native AOT. It checks transactions, indexed and spatial queries,
pending writes, scheduled systems and persistence after reopening the database. Use longer runs to study sustained
throughput. The script alternates run order and reports medians. Active throughput divides the total entity
updates by total execution time over the same retained ticks, excluding pacing. The JSON records the size of
that window and managed allocation bytes. Time outside the workload includes process startup and shutdown.

- `--check-layouts` binds a twelve-byte text in a command and an event. It rejects both the reversed text
  and messages whose nested `bool` shifts a field without changing the total size. It also rejects a collection
  element containing a nested `String1024`.
- `--check-websocket` starts Kestrel on loopback, compares its HTTP catalog with the running world's catalog
  and checks three subscription frames and the values echoed from a command, including a 64-bit token.

With no arguments the host prints `PORT` and its bound TCP port, then serves clients until you close standard input.

## Profiling

The engine includes the [base profiler](06-operating.md#the-profiler). Native builds skip the portable PDB
lookup that maps a registered system's IL method token to a source line in the Workbench.
For [EventPipe CPU sampling](../feature-set/Profiler/cpu-sampling-calltree.md)
and [Windows ETW scheduling](../feature-set/Profiler/offcpu-thread-scheduling.md) in a JIT application,
reference the matching version of `Typhon.Diagnostics` and call `Typhon.Diagnostics.TyphonDiagnostics.Enable()`
before starting the profiler. Enable the desired providers in the telemetry configuration. Leave this package out
of native applications.
