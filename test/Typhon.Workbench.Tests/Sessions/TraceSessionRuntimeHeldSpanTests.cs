using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Typhon.Workbench.Fixtures;
using Typhon.Workbench.Sessions;

namespace Typhon.Workbench.Tests.Sessions;

/// <summary>
/// A replay carries its held spans (tick control, #1695, design Runtime/17 §7.5): the RuntimeControl records in the recorded trace are folded into the tick
/// summaries the timeline draws its read-only held bands from, through the same DTO a live session uses.
/// </summary>
[TestFixture]
public sealed class TraceSessionRuntimeHeldSpanTests
{
    private string _dir;

    [SetUp]
    public void SetUp() => _dir = Path.Combine(Path.GetTempPath(), "typhon-wb-holds", Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Test]
    public async Task AReplay_CarriesItsHeldSpans_InTheTickSummaries()
    {
        var tracePath = TraceFixtureBuilder.BuildTraceWithHolds(_dir);
        using var runtime = TraceSessionRuntime.Start(tracePath, NullLogger.Instance);
        var metadata = await runtime.MetadataReady.WaitAsync(TimeSpan.FromSeconds(10));

        var held = metadata.TickSummaries.ToDictionary(s => s.TickNumber, s => s.HeldBeforeUs);
        Assert.Multiple(() =>
        {
            Assert.That(held[4], Is.EqualTo(50_000u), "the 50 ms hold ended by a Resume belongs to tick 4");
            Assert.That(held[6], Is.EqualTo(20_000u), "the 20 ms hold ended by a Step belongs to tick 6");
            Assert.That(held.Where(kv => kv.Key is not (4 or 6)).All(kv => kv.Value == 0), Is.True, "no other tick followed a hold");
        });
    }
}
