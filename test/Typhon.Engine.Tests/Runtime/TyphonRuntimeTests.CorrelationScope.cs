using NUnit.Framework;
using System.Threading.Tasks;

namespace Typhon.Engine.Tests.Runtime;

partial class TyphonRuntimeTests
{
    /// <summary>
    /// The correlation switch alone, profiler off (#1729): work staged into the tick runs under the cause of the thread that staged it, and the tick
    /// thread is left with no cause afterwards. The profiler's own records stay off.
    /// </summary>
    [Test]
    [Category("CorrelationScopeGated")] // shard.py's X pass: correlation on, profiler off
    public void With_only_the_correlation_switch_on_an_InTick_item_runs_under_its_callers_cause()
    {
        Assume.That(CausalScope.IsActive, Is.True, "needs TYPHON__PROFILER__CORRELATION__ENABLED=true (shard.py X pass)");
        Assume.That(TelemetryConfig.ProfilerActive, Is.False, "needs TYPHON__PROFILER__ENABLED=false (shard.py X pass)");
        Assert.That(TelemetryConfig.ProfilerCorrelationActive, Is.False, "the profiler's correlation records need the profiler");

        using var dbe = SetupEngine();
        var runs = new StrongBox<int>();
        using var runtime = CountingRuntime(dbe, runs, new RuntimeOptions { WorkerCount = 2, BaseTickRate = 1000 });
        runtime.Start();

        var cause = new CausalId(0x1729_0000_0000_0001UL, 2);
        Task<CausalId> inScope;
        using (CausalScope.Enter(cause))
        {
            inScope = runtime.InTick((_, _) => CausalScope.Current, DurabilityMode.Deferred);
        }

        var outOfScope = runtime.InTick((_, _) => CausalScope.Current, DurabilityMode.Deferred);

        Assert.That(Task.WaitAll([inScope, outOfScope], StepTimeoutMs), Is.True, "both items ran");
        Assert.That(inScope.Result, Is.EqualTo(cause), "the item ran under the cause captured where it was queued");
        Assert.That(outOfScope.Result.IsNone, Is.True, "an item queued with nothing in scope runs under none: the first item's cause did not linger");

        runtime.Shutdown();
    }
}
