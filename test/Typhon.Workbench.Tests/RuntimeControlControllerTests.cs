using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Typhon.Profiler;
using Typhon.Workbench.Dtos.Profiler;
using Typhon.Workbench.Dtos.Sessions;
using Typhon.Workbench.Fixtures;
using Typhon.Workbench.Sessions;
using Typhon.Workbench.Tests.Fixtures;

namespace Typhon.Workbench.Tests;

/// <summary>
/// <c>/api/sessions/{id}/runtime/*</c> (ADR-078, design Runtime/17 §7.5): the capability gate, the commands and their echo, input validation, the
/// SSE runtime stream, and the same capability on an Open session watching its holder.
/// </summary>
[TestFixture]
public sealed class RuntimeControlControllerTests
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private WorkbenchFactory _factory;
    private HttpClient _client;

    [SetUp]
    public void SetUp()
    {
        _factory = new WorkbenchFactory();
        _client = _factory.CreateAuthenticatedClient();
    }

    [TearDown]
    public void TearDown() => _factory.Dispose();

    private static MockTcpProfilerServer StartServer(bool writeToken = true)
    {
        var server = new MockTcpProfilerServer { MaxBlocks = 0, ControlResponder = true, ControlStateInterval = TimeSpan.FromMilliseconds(200) };
        server.Start();
        if (writeToken)
        {
            var token = LiveControlTokenFile.WriteNew(server.Port);
            server.ControlToken = ((ReadOnlySpan<byte>)token).ToArray();
        }
        else
        {
            LiveControlTokenFile.Delete(server.Port);
            server.ControlToken = new byte[LiveControlProtocol.TokenBytes];
        }
        return server;
    }

    private async Task<SessionDto> AttachAsync(MockTcpProfilerServer server, CancellationToken ct)
    {
        var resp = await _client.PostAsJsonAsync("/api/sessions/attach", new CreateAttachSessionRequest($"127.0.0.1:{server.Port}"), ct);
        resp.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<SessionDto>(await resp.Content.ReadAsStringAsync(ct), Json);
    }

    private HttpRequestMessage Request(HttpMethod method, Guid sessionId, string path, object body = null)
    {
        var req = new HttpRequestMessage(method, $"/api/sessions/{sessionId}/{path}");
        req.Headers.Add("X-Session-Token", sessionId.ToString());
        if (body != null)
        {
            req.Content = JsonContent.Create(body);
        }
        return req;
    }

    private async Task<string[]> CapabilitiesAsync(Guid sessionId, CancellationToken ct)
    {
        var resp = await _client.SendAsync(Request(HttpMethod.Get, sessionId, ""), ct);
        resp.EnsureSuccessStatusCode();
        return JsonSerializer.Deserialize<SessionDto>(await resp.Content.ReadAsStringAsync(ct), Json).Capabilities?.ToArray() ?? [];
    }

    private async Task WaitForCapabilityAsync(Guid sessionId, string capability, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if ((await CapabilitiesAsync(sessionId, ct)).Contains(capability))
            {
                return;
            }
            await Task.Delay(10, ct);
        }
        Assert.Fail($"the session never advertised '{capability}'");
    }

    private async Task<RuntimeCommandResultDto> PostAsync(Guid sessionId, string command, object body, CancellationToken ct)
    {
        var resp = await _client.SendAsync(Request(HttpMethod.Post, sessionId, $"runtime/{command}", body), ct);
        Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.OK), await resp.Content.ReadAsStringAsync(ct));
        return JsonSerializer.Deserialize<RuntimeCommandResultDto>(await resp.Content.ReadAsStringAsync(ct), Json);
    }

    [Test]
    public async Task Commands_drive_the_engine_and_return_its_echo()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = StartServer();
        var session = await AttachAsync(server, cts.Token);
        await WaitForCapabilityAsync(session.SessionId, SessionCapability.Control, cts.Token);

        var paused = await PostAsync(session.SessionId, "pause", null, cts.Token);
        Assert.Multiple(() =>
        {
            Assert.That(paused.Acknowledged, Is.True);
            Assert.That(paused.State.RunState, Is.EqualTo("Paused"));
            Assert.That(server.RunState, Is.EqualTo(LiveRunState.Paused));
        });

        var stepped = await PostAsync(session.SessionId, "step", new RuntimeStepRequest(3), cts.Token);
        Assert.That(stepped.State.TickNumber, Is.EqualTo(paused.State.TickNumber + 3));

        var scaled = await PostAsync(session.SessionId, "scale", new RuntimeScaleRequest(0.25), cts.Token);
        Assert.That(scaled.State.Scale, Is.EqualTo(0.25));

        var unpaced = await PostAsync(session.SessionId, "scale", new RuntimeScaleRequest(Unpaced: true), cts.Token);
        Assert.That(unpaced.State.Unpaced, Is.True);

        var resumed = await PostAsync(session.SessionId, "resume", null, cts.Token);
        Assert.That(resumed.State.RunState, Is.EqualTo("Running"));

        var state = await _client.SendAsync(Request(HttpMethod.Get, session.SessionId, "runtime"), cts.Token);
        Assert.That(state.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task Without_the_capability_commands_are_refused_with_the_reason()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = StartServer(writeToken: false);
        var session = await AttachAsync(server, cts.Token);

        var resp = await _client.SendAsync(Request(HttpMethod.Post, session.SessionId, "runtime/pause"), cts.Token);
        var body = await resp.Content.ReadAsStringAsync(cts.Token);
        Assert.Multiple(async () =>
        {
            Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(body, Does.Contain("control_unavailable"));
            Assert.That(await CapabilitiesAsync(session.SessionId, cts.Token), Does.Not.Contain(SessionCapability.Control),
                "AC 3.8: controls absent without the capability");
            Assert.That(server.RunState, Is.EqualTo(LiveRunState.Running));
        });
    }

    [TestCase("step", "{\"count\":0}", "invalid_step_count")]
    [TestCase("scale", "{\"scale\":0}", "invalid_scale")]
    [TestCase("scale", "{\"scale\":-2}", "invalid_scale")]
    [TestCase("scale", "{\"scale\":0.001}", "invalid_scale")] // below 1/64: the engine's default range (review 2)
    [TestCase("scale", "{\"scale\":100}", "invalid_scale")]   // above 64
    public async Task Invalid_arguments_are_rejected_before_reaching_the_engine(string command, string json, string title)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = StartServer();
        var session = await AttachAsync(server, cts.Token);
        await WaitForCapabilityAsync(session.SessionId, SessionCapability.Control, cts.Token);

        var req = Request(HttpMethod.Post, session.SessionId, $"runtime/{command}");
        req.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        var resp = await _client.SendAsync(req, cts.Token);
        Assert.Multiple(async () =>
        {
            Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await resp.Content.ReadAsStringAsync(cts.Token), Does.Contain(title));
            Assert.That(server.ExecutedControlCommands, Is.Zero);
        });
    }

    /// <summary>Review 3: the REST scale range is the one the engine advertises (its MaxTimeScale), not the default 64.</summary>
    [Test]
    public async Task The_scale_range_is_the_one_the_engine_advertises()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = StartServer();
        server.MaxTimeScale = 4;
        var session = await AttachAsync(server, cts.Token);
        await WaitForCapabilityAsync(session.SessionId, SessionCapability.Control, cts.Token);

        var tooFast = Request(HttpMethod.Post, session.SessionId, "runtime/scale");
        tooFast.Content = new StringContent("{\"scale\":10}", System.Text.Encoding.UTF8, "application/json");
        var rejected = await _client.SendAsync(tooFast, cts.Token);
        var body = await rejected.Content.ReadAsStringAsync(cts.Token);
        Assert.Multiple(() =>
        {
            Assert.That(rejected.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body);
            Assert.That(body, Does.Contain("[1/4, 4]"));
        });
        var ok = await PostAsync(session.SessionId, "scale", new RuntimeScaleRequest(4), cts.Token);
        Assert.That(ok.State.Scale, Is.EqualTo(4));
    }

    /// <summary>Review 2: a command the engine answers as refused is a 409 with the engine's reason, never a 200 that reads as success.</summary>
    [Test]
    public async Task A_refused_command_is_a_conflict_with_the_engines_reason()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = StartServer();
        var session = await AttachAsync(server, cts.Token);
        await WaitForCapabilityAsync(session.SessionId, SessionCapability.Control, cts.Token);
        server.SetRunState(LiveRunState.Faulted); // the engine faulted: nothing can change it

        var resp = await _client.SendAsync(Request(HttpMethod.Post, session.SessionId, "runtime/resume"), cts.Token);
        var body = await resp.Content.ReadAsStringAsync(cts.Token);
        Assert.Multiple(() =>
        {
            Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.Conflict), body);
            Assert.That(body, Does.Contain("command_refused"));
            Assert.That(body, Does.Contain("stopped or faulted"));
        });
    }

    [Test]
    public async Task The_runtime_stream_seeds_and_follows_the_control_state()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = StartServer();
        var session = await AttachAsync(server, cts.Token);
        await WaitForCapabilityAsync(session.SessionId, SessionCapability.Control, cts.Token);

        using var resp = await _client.SendAsync(Request(HttpMethod.Get, session.SessionId, "runtime/stream"), HttpCompletionOption.ResponseHeadersRead,
            cts.Token);
        resp.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(cts.Token));

        var seed = await ReadUntilAsync(reader, f => f.EventType == "control", cts.Token);
        Assert.That(ControlOf(seed).RunState, Is.EqualTo("Running"), "the current state is seeded on connect");

        await PostAsync(session.SessionId, "pause", null, cts.Token);
        var paused = await ReadUntilAsync(reader, f => f.EventType == "control" && ControlOf(f).RunState == "Paused", cts.Token);
        Assert.That(ControlOf(paused).Controller, Is.True);
    }

    [Test]
    public async Task The_profiler_stream_carries_control_too()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = StartServer();
        var session = await AttachAsync(server, cts.Token);
        await WaitForCapabilityAsync(session.SessionId, SessionCapability.Control, cts.Token);

        using var resp = await _client.SendAsync(Request(HttpMethod.Get, session.SessionId, "profiler/stream"), HttpCompletionOption.ResponseHeadersRead,
            cts.Token);
        resp.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await resp.Content.ReadAsStreamAsync(cts.Token));

        var seen = new List<string>();
        var control = await ReadUntilAsync(reader, f =>
        {
            seen.Add(f.EventType);
            return f.EventType == "control";
        }, cts.Token);
        Assert.Multiple(() =>
        {
            Assert.That(ControlOf(control).Allowed, Is.True);
            Assert.That(seen, Contains.Item("capabilitiesChanged"), "the control capability is replayed to a late subscriber");
        });
    }

    /// <summary>
    /// Review 3: watch-live takes the same optional control token as attach — validated up front (a typo is a 400), then presented to the engine, so an
    /// engine reached through a tunnel can be controlled from a database session too.
    /// </summary>
    [Test]
    public async Task Watch_live_accepts_a_control_token_and_validates_it()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = StartServer(writeToken: false);
        var token = System.Security.Cryptography.RandomNumberGenerator.GetBytes(LiveControlProtocol.TokenBytes);
        server.ControlToken = token; // no token file: only the supplied token can authenticate
        var session = new OpenSession(Guid.NewGuid(), @"C:\nowhere\world.typhon",
            new DatabaseHolder(4242, Environment.MachineName, DateTimeOffset.UtcNow, $"127.0.0.1:{server.Port}"), []);
        _factory.Services.GetRequiredService<SessionManager>().Create(session);

        var malformed = await _client.SendAsync(Request(HttpMethod.Post, session.Id, "profiler/watch", new WatchRequest(ControlToken: "abc")), cts.Token);
        Assert.Multiple(async () =>
        {
            Assert.That(malformed.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await malformed.Content.ReadAsStringAsync(cts.Token), Does.Contain("invalid_control_token"));
        });

        var watch = await _client.SendAsync(
            Request(HttpMethod.Post, session.Id, "profiler/watch", new WatchRequest(ControlToken: Convert.ToHexString(token))), cts.Token);
        Assert.That(watch.IsSuccessStatusCode, Is.True, await watch.Content.ReadAsStringAsync(cts.Token));
        await WaitForCapabilityAsync(session.Id, SessionCapability.Control, cts.Token);
        Assert.That(server.ControlHelloCount, Is.EqualTo(1));
    }

    [Test]
    public async Task An_open_session_watching_its_holder_gains_control()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = StartServer();
        var session = new OpenSession(Guid.NewGuid(), @"C:\nowhere\world.typhon",
            new DatabaseHolder(4242, Environment.MachineName, DateTimeOffset.UtcNow, $"127.0.0.1:{server.Port}"), []);
        var runtime = await AttachSessionRuntime.StartAsync(session.Id, $"127.0.0.1:{server.Port}", NullLogger.Instance, cts.Token, CaptureMode.CherryPick);
        session.StartWatching(runtime);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (!session.Capabilities.Contains(SessionCapability.Control) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(5, cts.Token);
            }
            Assert.Multiple(() =>
            {
                Assert.That(session.Capabilities, Contains.Item(SessionCapability.Control), "Open + watching is live attach (Apps/Workbench/12 §4)");
                Assert.That(session.Capabilities, Contains.Item(SessionCapability.Profiler));
                Assert.That(session.Kind, Is.EqualTo(SessionKind.Open));
            });

            session.StopWatching();
            Assert.That(session.Capabilities, Does.Not.Contain(SessionCapability.Control), "control goes with the live runtime");
        }
        finally
        {
            session.Dispose();
        }
    }

    private static ControlStateDto ControlOf(SseFrame frame)
    {
        using var doc = JsonDocument.Parse(frame.Data);
        return doc.RootElement.TryGetProperty("control", out var control)
            ? control.Deserialize<ControlStateDto>(Json)
            : null;
    }

    private static async Task<SseFrame> ReadUntilAsync(StreamReader reader, Func<SseFrame, bool> predicate, CancellationToken ct)
    {
        for (var i = 0; i < 256; i++)
        {
            var frame = await SseFrameReader.ReadFrameAsync(reader, ct);
            if (frame is null)
            {
                break;
            }
            if (predicate(frame.Value))
            {
                return frame.Value;
            }
        }
        Assert.Fail("the expected SSE frame never arrived");
        return default;
    }
}
