using System;
using System.Linq;
using NUnit.Framework;
using Typhon.Diagnostics;

namespace Typhon.Engine.Tests.Profiler;

/// <summary>
/// The optional-diagnostics seam (#409, #1789): CPU sampling and OS thread scheduling are provided by <c>Typhon.Diagnostics</c>, and the engine must
/// degrade to "feature unavailable" when no provider is registered instead of failing the profiling session.
/// </summary>
/// <remarks>
/// <see cref="TestBase"/> registers the providers for the whole test run, so the null-provider path is only reached here: each test clears a hook and
/// restores it. Non-parallelizable because the hooks are process-wide.
/// </remarks>
[TestFixture]
[NonParallelizable]
public sealed class DiagnosticsProviderHooksTests
{
    [Test]
    public void CreateCpuSampler_WithoutProvider_ReturnsNull()
    {
        var saved = DiagnosticsProviderHooks.CpuSamplerFactory;
        try
        {
            DiagnosticsProviderHooks.CpuSamplerFactory = null;
            Assert.That(DiagnosticsProviderHooks.CreateCpuSampler(), Is.Null);
        }
        finally
        {
            DiagnosticsProviderHooks.CpuSamplerFactory = saved;
        }
    }

    [Test]
    public void CreateSchedulingPump_WithoutProvider_ReturnsNull()
    {
        var saved = DiagnosticsProviderHooks.SchedulingPumpFactory;
        try
        {
            DiagnosticsProviderHooks.SchedulingPumpFactory = null;
            Assert.That(DiagnosticsProviderHooks.CreateSchedulingPump(), Is.Null);
        }
        finally
        {
            DiagnosticsProviderHooks.SchedulingPumpFactory = saved;
        }
    }

    [Test]
    public void ParseCpuSamples_WithoutProvider_ReturnsEmpty()
    {
        var saved = DiagnosticsProviderHooks.CpuSampleParse;
        try
        {
            DiagnosticsProviderHooks.CpuSampleParse = null;
            Assert.That(DiagnosticsProviderHooks.ParseCpuSamples("missing.nettrace"), Is.SameAs(ParsedCpuSamples.Empty));
        }
        finally
        {
            DiagnosticsProviderHooks.CpuSampleParse = saved;
        }
    }

    [Test]
    public void Enable_RegistersEveryProvider()
    {
        TyphonDiagnostics.Enable();

        Assert.Multiple(() =>
        {
            Assert.That(DiagnosticsProviderHooks.CpuSamplerFactory, Is.Not.Null);
            Assert.That(DiagnosticsProviderHooks.SchedulingPumpFactory, Is.Not.Null);
            Assert.That(DiagnosticsProviderHooks.CpuSampleParse, Is.Not.Null);
        });
    }

    [Test]
    public void EngineAssembly_DoesNotReferenceTheTracingLibraries()
    {
        // The point of the split: an engine-only host (and every Native AOT build) must not load TraceEvent or the EventPipe client.
        var references = typeof(DiagnosticsProviderHooks).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();

        Assert.That(references.Where(n => n.StartsWith("Microsoft.Diagnostics.", StringComparison.Ordinal)), Is.Empty,
            $"Typhon.Engine references: {string.Join(", ", references)}");
    }
}
