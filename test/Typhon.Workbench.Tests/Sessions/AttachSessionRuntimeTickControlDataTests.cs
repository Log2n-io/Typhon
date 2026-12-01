using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Typhon.Profiler;
using Typhon.Workbench.Dtos.Profiler;
using Typhon.Workbench.Dtos.Sessions;
using Typhon.Workbench.Fixtures;
using Typhon.Workbench.Sessions;

namespace Typhon.Workbench.Tests.Sessions;

/// <summary>
/// The Workbench's tick-control data path (#1695, design Runtime/17 §7.5, §8): held spans reach the tick summaries the health view computes from, an
/// unknown frame type never breaks a session (AC 3.9's other half), and a remote engine's token can be supplied with the attach.
/// </summary>
[TestFixture]
public sealed class AttachSessionRuntimeTickControlDataTests
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"timed out waiting for: {what}");
            }
            await Task.Delay(5);
        }
    }

    [Test]
    public async Task AHeldSpan_ReachesTheNextTicksSummary_AsHeldBeforeUs()
    {
        await using var server = new MockTcpProfilerServer { Scripted = true };
        server.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var runtime = await AttachSessionRuntime.StartAsync($"127.0.0.1:{server.Port}", NullLogger.Instance, cts.Token);
        await server.WaitForClientAsync(cts.Token);

        var summaries = new ConcurrentQueue<TickSummaryDto>();
        runtime.TickSummaryAdded += summaries.Enqueue;

        // The mock's Init declares a 10 MHz clock: 10 ticks per µs. Held from 30 000 to 130 000 = 10 000 µs.
        await server.SendBlockAsync(MockRecordFactory.Concat(
            MockRecordFactory.TickStart(10_000),
            MockRecordFactory.TickEnd(20_000),
            MockRecordFactory.RuntimeControl(30_000, RuntimeControlAction.Pause, newState: 2, source: 1),
            MockRecordFactory.RuntimeControl(129_000, RuntimeControlAction.Resume, newState: 1, source: 1),
            MockRecordFactory.TickStart(130_000),
            MockRecordFactory.TickEnd(140_000),
            MockRecordFactory.TickStart(150_000)), cts.Token);

        await WaitUntilAsync(() => summaries.Count >= 2, "two finalized ticks");
        var ticks = summaries.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(ticks[0].HeldBeforeUs, Is.Zero, "the first tick did not follow a hold");
            Assert.That(ticks[1].HeldBeforeUs, Is.EqualTo(10_000u), "the tick after the hold carries the held span, Pause to its TickStart");
        });
    }

    [Test]
    public async Task AnUnknownFrameType_IsSkipped_AndTheSessionCarriesOn()
    {
        await using var server = new MockTcpProfilerServer { Scripted = true };
        server.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var runtime = await AttachSessionRuntime.StartAsync($"127.0.0.1:{server.Port}", NullLogger.Instance, cts.Token);
        await server.WaitForClientAsync(cts.Token);

        // What an older Workbench sees from a newer engine: a frame type it does not know. Frame 6 (ControlState) was that frame before ADR-078; 0x7F
        // stands in for the next one. It must be skipped, never treated as a malformed stream.
        await server.SendRawFrameAsync(0x7F, [1, 2, 3, 4, 5], cts.Token);
        await server.SendBlockAsync(MockRecordFactory.Concat(
            MockRecordFactory.TickStart(10_000), MockRecordFactory.TickEnd(20_000), MockRecordFactory.TickStart(30_000)), cts.Token);

        await WaitUntilAsync(() => runtime.TickCount >= 1, "ticks after the unknown frame");
        Assert.Multiple(() =>
        {
            Assert.That(runtime.IsConnected, Is.True, "no reconnect: the unknown frame did not drop the connection");
            Assert.That(server.ConnectionCount, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ASuppliedToken_AuthenticatesWithoutATokenFile()
    {
        var token = Enumerable.Range(0, LiveControlProtocol.TokenBytes).Select(i => (byte)(0xA0 + i)).ToArray();
        await using var server = new MockTcpProfilerServer { MaxBlocks = 0, ControlResponder = true, ControlToken = token };
        server.Start();
        LiveControlTokenFile.Delete(server.Port); // the token comes from the operator, not the local runtime directory

        using var factory = new WorkbenchFactory();
        using var client = factory.CreateAuthenticatedClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var resp = await client.PostAsJsonAsync("/api/sessions/attach",
            new CreateAttachSessionRequest($"127.0.0.1:{server.Port}", ControlToken: Convert.ToHexString(token)), cts.Token);
        resp.EnsureSuccessStatusCode();
        var session = JsonSerializer.Deserialize<SessionDto>(await resp.Content.ReadAsStringAsync(cts.Token), Json);

        await WaitUntilAsync(() => server.ControlHelloCount == 1, "the supplied token was presented");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!await SessionHasControlAsync(client, session.SessionId, cts.Token))
        {
            Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "the session never gained the control capability");
            await Task.Delay(10, cts.Token);
        }
    }

    [Test]
    public async Task AMalformedSuppliedToken_IsRefusedUpFront()
    {
        using var factory = new WorkbenchFactory();
        using var client = factory.CreateAuthenticatedClient();
        var resp = await client.PostAsJsonAsync("/api/sessions/attach", new CreateAttachSessionRequest("127.0.0.1:1", ControlToken: "not-hex"));
        Assert.Multiple(async () =>
        {
            Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await resp.Content.ReadAsStringAsync(), Does.Contain("invalid_control_token"));
        });
    }

    private static async Task<bool> SessionHasControlAsync(HttpClient client, Guid sessionId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/sessions/{sessionId}");
        req.Headers.Add("X-Session-Token", sessionId.ToString());
        using var resp = await client.SendAsync(req, ct);
        var dto = JsonSerializer.Deserialize<SessionDto>(await resp.Content.ReadAsStringAsync(ct), Json);
        return dto.Capabilities?.Contains(SessionCapability.Control) == true;
    }
}
