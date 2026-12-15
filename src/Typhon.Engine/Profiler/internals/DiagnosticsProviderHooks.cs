using System;

namespace Typhon.Engine.Internals;

/// <summary>
/// An OS-level thread-scheduling pump: consumes kernel context-switch events and feeds the profiler one record per ON-CPU slice for Typhon-registered
/// threads. Implemented in <c>Typhon.Diagnostics</c> because every viable implementation needs a reflection-heavy tracing package.
/// </summary>
internal interface ISchedulingPump : IDisposable
{
    /// <summary>Opens the kernel tracing session and starts pumping. Best-effort: a failure must be reported to stderr, never thrown into the host.</summary>
    /// <returns><see langword="true"/> when the session started; <see langword="false"/> when the platform, privileges or another tool prevented it.</returns>
    bool Start();
}

/// <summary>
/// An in-process CPU sampling session that captures a <c>.nettrace</c> for later symbol resolution. Implemented in <c>Typhon.Diagnostics</c> because it
/// requires the EventPipe diagnostics client.
/// </summary>
internal interface ICpuSamplerSession : IDisposable
{
    /// <summary>QPC timestamp captured when sampling began; the profiler uses it to align samples with its own span timeline.</summary>
    long SamplingSessionStartQpc { get; }

    /// <summary>Path of the transient <c>.nettrace</c> capture. Readable after <see cref="IDisposable.Dispose"/> finalizes the session.</summary>
    string NetTracePath { get; }

    /// <summary>Starts the sampling session, writing its capture next to <paramref name="traceFilePath"/>.</summary>
    /// <param name="traceFilePath">The Typhon trace file this session accompanies.</param>
    void Start(string traceFilePath);
}

/// <summary>
/// Registration point for the optional, reflection-heavy diagnostics providers that the engine deliberately does <b>not</b> depend on.
/// </summary>
/// <remarks>
/// <para><b>Why this seam exists (#409).</b> ETW kernel tracing (<c>Microsoft.Diagnostics.Tracing.TraceEvent</c>) and EventPipe CPU sampling
/// (<c>Microsoft.Diagnostics.NETCore.Client</c>) are reflection-driven and cannot be made Native-AOT-safe. They live in the separate
/// <c>Typhon.Diagnostics</c> assembly; an application that wants them references it and calls <c>TyphonDiagnostics.Enable()</c>, which fills these hooks.
/// An application that does not, including every Native AOT build, never pulls those packages into its dependency graph.</para>
/// <para><b>Internal on purpose.</b> <c>Typhon.Diagnostics</c> is an <c>InternalsVisibleTo</c> friend, so the only public surface of the seam is
/// <c>TyphonDiagnostics.Enable()</c>. Nothing outside the two assemblies can replace the profiler's providers.</para>
/// <para>Every hook is null by default. A null hook means "feature unavailable": the engine writes one stderr note and profiling continues without that
/// data source, exactly as when the OS or privileges deny the capability.</para>
/// <para><b>Cost:</b> nil. The hooks are read once per profiling-session start or stop, never on an emit path and never per tick.</para>
/// </remarks>
internal static class DiagnosticsProviderHooks
{
    /// <summary>Factory for the OS thread-scheduling pump, or <see langword="null"/> when no provider is registered.</summary>
    internal static Func<ISchedulingPump> SchedulingPumpFactory { get; set; }

    /// <summary>Factory for the CPU sampling session, or <see langword="null"/> when no provider is registered.</summary>
    internal static Func<ICpuSamplerSession> CpuSamplerFactory { get; set; }

    /// <summary>
    /// Parses a <c>.nettrace</c> CPU-sample capture into resolved, interned samples, or <see langword="null"/> when no provider is registered. Reached
    /// once per profiling-session stop.
    /// </summary>
    internal static Func<string, ParsedCpuSamples> CpuSampleParse { get; set; }

    /// <summary>Creates the registered CPU sampler, or writes one stderr note and returns <see langword="null"/> when no provider is registered.</summary>
    internal static ICpuSamplerSession CreateCpuSampler()
    {
        var factory = CpuSamplerFactory;
        if (factory == null)
        {
            Console.Error.WriteLine(
                "[Typhon] CpuSampler: CpuSampling is enabled but no CPU-sampling provider is registered; CPU sampling skipped. Reference the "
                + "Typhon.Diagnostics package and call TyphonDiagnostics.Enable() at start-up to enable it (not available in Native AOT builds).");
            return null;
        }
        return factory();
    }

    /// <summary>Creates the registered scheduling pump, or writes one stderr note and returns <see langword="null"/> when no provider is registered.</summary>
    internal static ISchedulingPump CreateSchedulingPump()
    {
        var factory = SchedulingPumpFactory;
        if (factory == null)
        {
            Console.Error.WriteLine(
                "[Typhon] ThreadScheduling: no OS scheduling provider is registered; thread-scheduling tracing skipped. Reference the "
                + "Typhon.Diagnostics package and call TyphonDiagnostics.Enable() at start-up to enable it (not available in Native AOT builds).");
            return null;
        }
        return factory();
    }

    /// <summary>
    /// Parses a <c>.nettrace</c> capture through the registered provider, or returns <see cref="ParsedCpuSamples.Empty"/> when none is registered.
    /// </summary>
    internal static ParsedCpuSamples ParseCpuSamples(string netTracePath)
    {
        var parse = CpuSampleParse;
        return parse == null ? ParsedCpuSamples.Empty : parse(netTracePath);
    }
}
