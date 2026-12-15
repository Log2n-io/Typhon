# Typhon.Diagnostics

**Adds CPU sampling and Windows thread scheduling to the [Typhon](https://typhondb.io) profiler.**

Reference this package in the JIT host that records the trace. Use the same version as
[Typhon](https://www.nuget.org/packages/Typhon). Register the providers once, before creating the runtime.

> ⚠️ **Alpha.** APIs may change between releases.

```csharp
Typhon.Diagnostics.TyphonDiagnostics.Enable();
```

Choose what to record in your telemetry configuration. CPU sampling uses EventPipe. Scheduling uses Windows ETW
and requires permission to start a kernel trace. A Native AOT host can use the base profiler without this package.

## Learn more

- [CPU sampling and call trees](https://doc.typhondb.io/latest/guides/feature-catalog/Profiler/cpu-sampling-calltree.html)
- [Off-CPU time and scheduling](https://doc.typhondb.io/latest/guides/feature-catalog/Profiler/offcpu-thread-scheduling.html)
