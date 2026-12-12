using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Typhon.Profiler;
using Typhon.Workbench.Fixtures;
using Typhon.Workbench.Sessions;

namespace Typhon.Workbench.Tests.Sessions;

/// <summary>
/// The Workbench side of the live-attach control channel (ADR-078, design Runtime/17 §7.4–7.5), driven against the mock's control responder: the
/// hello and its token, the capability edge, commands answered by the engine's echo, the lease pinged only while someone watches, and an engine that
/// predates control.
/// </summary>
[TestFixture]
public sealed class AttachSessionRuntimeControlTests
{
    private static MockTcpProfilerServer StartServer(bool writeToken = true, Action<MockTcpProfilerServer> configure = null)
    {
        var server = new MockTcpProfilerServer { MaxBlocks = 0, ControlResponder = true, ControlStateInterval = TimeSpan.FromMilliseconds(100) };
        configure?.Invoke(server);
        server.Start();
        if (writeToken)
        {
            // What the engine does when it binds: a fresh token for its bound port, in the per-user runtime directory.
            var token = LiveControlTokenFile.WriteNew(server.Port);
            server.ControlToken = ((ReadOnlySpan<byte>)token).ToArray();
        }
        else
        {
            LiveControlTokenFile.Delete(server.Port); // a port can be reused within a run: no stale token from an earlier test
        }
        return server;
    }

    private static async Task<AttachSessionRuntime> AttachAsync(MockTcpProfilerServer server, CancellationToken ct)
        => await AttachSessionRuntime.StartAsync($"127.0.0.1:{server.Port}", NullLogger.Instance, ct);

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
    public async Task A_valid_token_makes_the_session_a_controller()
    {
        await using var server = StartServer();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var runtime = await AttachAsync(server, cts.Token);

        await WaitUntilAsync(() => runtime.IsControlAvailable, "control available");
        Assert.Multiple(() =>
        {
            Assert.That(server.ControlHelloCount, Is.EqualTo(1), "one hello per connection");
            Assert.That(runtime.ControlState.Allowed, Is.True);
            Assert.That(runtime.ControlState.Controller, Is.True);
            Assert.That(runtime.ControlState.RunState, Is.EqualTo("Running"));
        });
    }

    /// <summary>
    /// A wrong supplied token (an operator pasting the wrong one through a tunnel) is reported as "token refused" once the engine answers the hello —
    /// not left looking like a session still authenticating, nor like one with no token at all.
    /// </summary>
    [Test]
    public async Task A_wrong_token_is_reported_as_refused_after_the_hello()
    {
        await using var server = StartServer();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var wrong = LiveControlToken.From(Enumerable.Repeat((byte)0x5A, LiveControlProtocol.TokenBytes).ToArray());
        using var runtime = await AttachSessionRuntime.StartAsync(Guid.NewGuid(), $"127.0.0.1:{server.Port}", NullLogger.Instance, cts.Token,
            controlToken: wrong);

        await WaitUntilAsync(() => runtime.ControlState is { TokenRefused: true }, "token refused");
        Assert.Multiple(() =>
        {
            Assert.That(runtime.ControlState.Allowed, Is.True);
            Assert.That(runtime.ControlState.Controller, Is.False);
            Assert.That(runtime.IsControlAvailable, Is.False, "read-only");
            Assert.That(server.ControlHelloCount, Is.Zero, "the mock never accepted it");
        });
    }

    /// <summary>Review 4: a hello refused for another reason than the token (an engine of another version) keeps the engine's reason, not "token refused".</summary>
    [Test]
    public async Task A_hello_refused_for_another_reason_keeps_the_engines_reason()
    {
        await using var server = StartServer(configure: s => s.HelloRefusalReason = "Unsupported control protocol version 2: this engine speaks version 3.");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var runtime = await AttachAsync(server, cts.Token);

        await WaitUntilAsync(() => runtime.ControlState is { HelloRefusal.Length: > 0 }, "the hello refusal");
        await WaitUntilAsync(() => server.ControlStatesSent >= 3, "a later state without the refusal");
        Assert.Multiple(() =>
        {
            Assert.That(runtime.ControlState.TokenRefused, Is.False, "not the token's fault");
            Assert.That(runtime.ControlState.HelloRefusal, Does.Contain("version 3"), "sticky for the connection");
            Assert.That(runtime.ControlUnavailableReason(), Does.Contain("version 3"));
        });
    }

    /// <summary>Review 4: control off by configuration is the opt-in default, flagged so the UI shows a plain live attach.</summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task Control_off_by_configuration_is_told_apart_from_a_misconfiguration(bool off)
    {
        await using var server = StartServer(configure: s =>
        {
            s.ControlAllowed = false;
            s.ControlOff = off;
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var runtime = await AttachAsync(server, cts.Token);

        await WaitUntilAsync(() => runtime.ControlState != null, "a control state");
        Assert.Multiple(() =>
        {
            Assert.That(runtime.ControlState.Allowed, Is.False);
            Assert.That(runtime.ControlState.ControlOff, Is.EqualTo(off));
        });
    }

    [Test]
    public async Task No_token_file_is_not_reported_as_refused()
    {
        await using var server = StartServer(writeToken: false);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        server.ControlToken = Enumerable.Repeat((byte)0x11, LiveControlProtocol.TokenBytes).ToArray();
        using var runtime = await AttachAsync(server, cts.Token);

        await WaitUntilAsync(() => runtime.ControlState != null, "a control state");
        await Task.Delay(200, cts.Token); // no hello is sent, so no answer can come: TokenRefused must stay false
        Assert.That(runtime.ControlState.TokenRefused, Is.False, "no token is not a refused token");
    }

    [Test]
    public async Task Pause_step_resume_return_the_engines_echo()
    {
        await using var server = StartServer();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var runtime = await AttachAsync(server, cts.Token);
        await WaitUntilAsync(() => runtime.IsControlAvailable, "control available");
        var ack = TimeSpan.FromSeconds(2);

        var paused = await runtime.SendControlAsync(LiveFrameType.Pause, 0, 0, ack, cts.Token);
        Assert.Multiple(() =>
        {
            Assert.That(paused.Acknowledged, Is.True);
            Assert.That(paused.State.AckSeq, Is.GreaterThanOrEqualTo(paused.Seq));
            Assert.That(paused.State.RunState, Is.EqualTo("Paused"));
            Assert.That(server.RunState, Is.EqualTo(LiveRunState.Paused));
        });

        var stepped = await runtime.SendControlAsync(LiveFrameType.Step, 1, 0, ack, cts.Token);
        Assert.Multiple(() =>
        {
            Assert.That(stepped.Acknowledged, Is.True);
            Assert.That(stepped.State.TickNumber, Is.EqualTo(paused.State.TickNumber + 1), "Step → exactly one tick (AC 3.4)");
            Assert.That(stepped.State.RunState, Is.EqualTo("Paused"));
        });

        var scaled = await runtime.SendControlAsync(LiveFrameType.SetScale, 0, double.PositiveInfinity, ack, cts.Token);
        Assert.Multiple(() =>
        {
            Assert.That(scaled.State.Unpaced, Is.True, "+∞ travels as Unpaced: JSON has no infinity");
            Assert.That(scaled.State.Scale, Is.Zero);
        });

        var resumed = await runtime.SendControlAsync(LiveFrameType.Resume, 0, 0, ack, cts.Token);
        Assert.That(resumed.State.RunState, Is.EqualTo("Running"));
    }

    [Test]
    public async Task Without_a_token_the_session_stays_read_only()
    {
        await using var server = StartServer(writeToken: false, s => s.ControlToken = new byte[LiveControlProtocol.TokenBytes]);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var runtime = await AttachAsync(server, cts.Token);

        await WaitUntilAsync(() => runtime.ControlState != null, "a control state");
        Assert.Multiple(() =>
        {
            Assert.That(runtime.ControlState.Allowed, Is.True);
            Assert.That(runtime.ControlState.Controller, Is.False);
            Assert.That(runtime.IsControlAvailable, Is.False, "AC 3.3: missing token ⇒ read-only");
            Assert.That(server.ControlHelloCount, Is.Zero);
            Assert.That(runtime.ControlUnavailableReason(), Does.Contain("read-only"));
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SendControlAsync(LiveFrameType.Pause, 0, 0, TimeSpan.FromSeconds(1), cts.Token));
    }

    [Test]
    public async Task A_disallowed_engine_reports_its_reason()
    {
        await using var server = StartServer(configure: s => s.ControlAllowed = false);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var runtime = await AttachAsync(server, cts.Token);

        await WaitUntilAsync(() => runtime.ControlState != null, "a control state");
        Assert.Multiple(() =>
        {
            Assert.That(runtime.ControlState.Allowed, Is.False);
            Assert.That(runtime.IsControlAvailable, Is.False);
            Assert.That(runtime.ControlUnavailableReason(), Is.EqualTo(server.ControlDisallowedReason));
        });
    }

    [Test]
    public async Task An_engine_that_predates_control_leaves_the_session_as_it_was()
    {
        await using var server = new MockTcpProfilerServer { MaxBlocks = 3, BlockInterval = TimeSpan.FromMilliseconds(10) };
        server.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var runtime = await AttachAsync(server, cts.Token);

        await WaitUntilAsync(() => runtime.TickCount >= 2, "blocks flowing");
        Assert.Multiple(() =>
        {
            Assert.That(runtime.ControlState, Is.Null, "no ControlState frame ⇒ control-unaware (AC 3.9)");
            Assert.That(runtime.IsControlAvailable, Is.False);
            Assert.That(runtime.IsConnected, Is.True);
        });
    }

    [Test]
    public async Task Lease_pings_go_only_while_someone_is_subscribed()
    {
        await using var server = StartServer();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var runtime = await AttachAsync(server, cts.Token);
        await WaitUntilAsync(() => runtime.IsControlAvailable, "control available");
        runtime.SetLeasePingIntervalForTests(TimeSpan.FromMilliseconds(20));

        await Task.Delay(150, cts.Token);
        Assert.That(server.LeasePingCount, Is.Zero, "no SSE subscriber ⇒ no lease ping: a closed tab must not hold the engine");

        var (id, _) = runtime.SubscribeControl();
        await WaitUntilAsync(() => server.LeasePingCount >= 2, "lease pings while subscribed");

        runtime.UnsubscribeControl(id);
        await Task.Delay(60, cts.Token); // let a ping already in flight land
        var settled = server.LeasePingCount;
        await Task.Delay(150, cts.Token);
        Assert.That(server.LeasePingCount, Is.EqualTo(settled), "pings stop with the last subscriber");
    }

    /// <summary>Review 2: the ping cadence follows the engine's lease — min(2 s, lease / 3) — so a short lease never expires between two pings.</summary>
    [Test]
    public async Task Lease_pings_follow_the_engines_lease_not_a_fixed_two_seconds()
    {
        await using var server = StartServer(configure: s => s.LeaseMs = 300); // ⇒ a ping every 100 ms
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var runtime = await AttachAsync(server, cts.Token);
        await WaitUntilAsync(() => runtime.IsControlAvailable, "control available");

        var (id, _) = runtime.SubscribeControl();
        try
        {
            var start = server.LeasePingCount;
            await Task.Delay(1_000, cts.Token);
            Assert.That(server.LeasePingCount - start, Is.GreaterThanOrEqualTo(5), "at 2 s there would be none in this second");
        }
        finally
        {
            runtime.UnsubscribeControl(id);
        }
    }

    /// <summary>Review 2: a command the engine refuses comes back unacknowledged, with the reason.</summary>
    [Test]
    public async Task A_refused_command_is_not_acknowledged()
    {
        await using var server = StartServer();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var runtime = await AttachAsync(server, cts.Token);
        await WaitUntilAsync(() => runtime.IsControlAvailable, "control available");
        server.SetRunState(LiveRunState.Faulted);
        await WaitUntilAsync(() => runtime.ControlState?.Terminal == true, "the fault is seen");

        var result = await runtime.SendControlAsync(LiveFrameType.Resume, 0, 0, TimeSpan.FromSeconds(2), cts.Token);
        Assert.Multiple(() =>
        {
            Assert.That(result.Acknowledged, Is.False, "a refusal is an answer, not an acknowledgement");
            Assert.That(result.State.Refused, Is.True);
            Assert.That(result.State.Reason, Does.Contain("stopped or faulted"));
        });
    }

    [Test]
    public async Task A_remote_hold_is_released_by_the_lease_once_nobody_watches()
    {
        await using var server = StartServer(configure: s => s.LeaseMs = 300);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var runtime = await AttachAsync(server, cts.Token);
        await WaitUntilAsync(() => runtime.IsControlAvailable, "control available");
        runtime.SetLeasePingIntervalForTests(TimeSpan.FromMilliseconds(50));

        var (id, _) = runtime.SubscribeControl();
        var paused = await runtime.SendControlAsync(LiveFrameType.Pause, 0, 0, TimeSpan.FromSeconds(2), cts.Token);
        Assert.That(paused.State.RunState, Is.EqualTo("Paused"));

        await Task.Delay(500, cts.Token);
        Assert.That(server.RunState, Is.EqualTo(LiveRunState.Paused), "pinged ⇒ the hold outlives the lease");

        runtime.UnsubscribeControl(id); // the tab closes (AC 3.12)
        await WaitUntilAsync(() => server.RunState == LiveRunState.Running, "lease expiry resumes the engine");
        await WaitUntilAsync(() => runtime.ControlState?.RunState == "Running", "the echo reaches the Workbench");
    }

    [Test]
    public async Task Every_change_is_announced_to_control_subscribers_with_the_capability_edge()
    {
        await using var server = StartServer();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var runtime = await AttachAsync(server, cts.Token);
        await WaitUntilAsync(() => runtime.IsControlAvailable, "control available");

        var (id, reader) = runtime.SubscribeControl();
        try
        {
            await runtime.SendControlAsync(LiveFrameType.Pause, 0, 0, TimeSpan.FromSeconds(2), cts.Token);
            var sawPaused = false;
            while (!sawPaused)
            {
                var evt = await reader.ReadAsync(cts.Token);
                sawPaused = evt.Kind == "control" && evt.Control?.RunState == "Paused";
            }

            await server.DropClientAsync(); // the connection goes: the state is no longer known
            var sawCleared = false;
            var sawCapabilityEdge = false;
            while (!(sawCleared && sawCapabilityEdge))
            {
                var evt = await reader.ReadAsync(cts.Token);
                sawCleared |= evt.Kind == "control" && evt.Control == null;
                sawCapabilityEdge |= evt.Kind == "capabilitiesChanged";
            }
            Assert.That(runtime.IsControlAvailable, Is.False);
        }
        finally
        {
            runtime.UnsubscribeControl(id);
        }
    }

    [Test]
    public async Task A_reconnect_sends_the_hello_again_and_keeps_the_hold()
    {
        await using var server = StartServer();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var runtime = await AttachAsync(server, cts.Token);
        await WaitUntilAsync(() => runtime.IsControlAvailable, "control available");
        await runtime.SendControlAsync(LiveFrameType.Pause, 0, 0, TimeSpan.FromSeconds(2), cts.Token);

        await server.DropClientAsync();
        await WaitUntilAsync(() => server.ControlHelloCount == 2 && runtime.IsControlAvailable, "hello re-sent after the reconnect", timeoutMs: 10_000);
        Assert.Multiple(() =>
        {
            Assert.That(server.ConnectionCount, Is.EqualTo(2));
            Assert.That(runtime.ControlState.RunState, Is.EqualTo("Paused"), "AC 3.10: a drop and reconnect within the lease keeps the remote hold");
        });
    }
}
