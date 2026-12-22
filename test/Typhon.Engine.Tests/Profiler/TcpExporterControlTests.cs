using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Typhon.Engine.Internals;
using Typhon.Profiler;

namespace Typhon.Engine.Tests.Profiler;

/// <summary>
/// The engine side of the live-attach control channel (ADR-078, design Runtime/17 §7.2–7.4) on a real <see cref="TyphonRuntime"/> and a real
/// <see cref="TcpExporter"/>, driven over a raw socket with <see cref="LiveControlProtocol"/>: the opt-in gates, the token, commands, the pushed state,
/// close detection, and the lease (rule TC-06).
/// </summary>
[TestFixture]
[NonParallelizable] // LiveControlTokenFile.DirectoryOverride is process-wide
[Category("Sensitive")] // close-detection and lease timings
class TcpExporterControlTests : TestBase<TcpExporterControlTests>
{
    private const int LeaseMs = 600;

    /// <summary>The TC-06 verifier's rejection message: the positive evidence its mutant looks for.</summary>
    private const string LeaseMarker = "TC-06: a lease resumed a hold it did not create";

    private ResourceRegistry _registry;
    private string _tokenDirectory;
    private string _previousTokenDirectory;

    [SetUp]
    public void SetUpControl()
    {
        _registry = new ResourceRegistry(new ResourceRegistryOptions { Name = $"TcpExporterControl-{Guid.NewGuid():N}" });
        _tokenDirectory = Path.Combine(Path.GetTempPath(), "typhon-engine-control-tokens", Guid.NewGuid().ToString("N"));
        _previousTokenDirectory = LiveControlTokenFile.DirectoryOverride;
        LiveControlTokenFile.DirectoryOverride = _tokenDirectory;
    }

    [TearDown]
    public void TearDownControl()
    {
        LiveControlTokenFile.DirectoryOverride = _previousTokenDirectory;
        try { Directory.Delete(_tokenDirectory, recursive: true); } catch { /* best effort */ }
    }

    // ── Harness ──────────────────────────────────────────────────────────────────────────────────────────────────────────

    private static readonly LiveControlSettings Allowed = new(true, false, null, LeaseMs);

    private DatabaseEngine SetupEngine()
    {
        var dbe = ServiceProvider.GetRequiredService<DatabaseEngine>();
        dbe.InitializeArchetypes();
        return dbe;
    }

    private static TyphonRuntime NewRuntime(DatabaseEngine dbe, bool startPaused = false) =>
        TyphonRuntime.Create(dbe, schedule => schedule.PublicTrack.DeclareDag("Test").CallbackSystem("Noop", _ => { }),
            new RuntimeOptions { WorkerCount = 1, BaseTickRate = 100, StartPaused = startPaused });

    private TcpExporter StartExporter(LiveControlSettings settings, TyphonRuntime runtime, IPAddress bind = null)
    {
        var exporter = new TcpExporter(0, _registry.Profiler, bindAddress: bind, controlSettings: settings);
        if (runtime != null)
        {
            exporter.BindControl(runtime);
        }
        exporter.Initialize(new ProfilerSessionMetadata(
            systems: [], archetypes: [], componentTypes: [], workerCount: 0, baseTickRate: 100f,
            startTimestamp: Stopwatch.GetTimestamp(), stopwatchFrequency: Stopwatch.Frequency, startedUtc: DateTime.UtcNow, samplingSessionStartQpc: 0));
        return exporter;
    }

    private static void Stop(TcpExporter exporter)
    {
        exporter.Flush();
        ((IDisposable)exporter).Dispose();
    }

    /// <summary>A Workbench stand-in on a raw socket.</summary>
    private sealed class Peer : IDisposable
    {
        private readonly TcpClient _client = new();
        private NetworkStream _stream;
        private LiveControlToken _nonce;
        private bool _hasNonce;

        /// <summary>This connection's challenge, from the first state read.</summary>
        public LiveControlToken Nonce => _nonce;

        public Peer(int port)
        {
            var deadline = Environment.TickCount64 + 2000;
            while (true)
            {
                try
                {
                    _client.Connect(IPAddress.Loopback, port);
                    break;
                }
                catch (SocketException) when (Environment.TickCount64 < deadline)
                {
                    Thread.Sleep(10);
                }
            }
            _stream = _client.GetStream();
            _stream.ReadTimeout = 5000;
        }

        /// <summary>Reads until a ControlState matching <paramref name="predicate"/> arrives, skipping the handshake and blocks.</summary>
        public LiveControlState ReadState(Func<LiveControlState, bool> predicate = null)
        {
            var header = new byte[LiveStreamProtocol.FrameHeaderSize];
            while (true)
            {
                _stream.ReadExactly(header);
                var (type, length) = LiveStreamProtocol.ReadFrameHeader(header);
                var payload = new byte[length];
                _stream.ReadExactly(payload);
                if (type != LiveFrameType.ControlState)
                {
                    continue;
                }
                Assert.That(LiveControlProtocol.TryReadControlState(payload, out var state), Is.True);
                _nonce = state.Nonce;
                _hasNonce = true;
                if (predicate == null || predicate(state))
                {
                    return state;
                }
            }
        }

        public void Send(byte[] frame) => _stream.Write(frame);

        /// <summary>Proves <paramref name="token"/> the way a Workbench does: HMAC over this connection's nonce, read from its first state.</summary>
        public void Hello(LiveControlToken token)
        {
            if (!_hasNonce)
            {
                ReadState();
            }
            HelloRaw(LiveControlProtocol.ComputeHelloMac(token, _nonce));
        }

        /// <summary>A hello carrying exactly <paramref name="mac"/> — a replayed one, or one of another version.</summary>
        public void HelloRaw(LiveControlToken mac, ushort version = LiveControlProtocol.Version)
        {
            var frame = new byte[LiveControlProtocol.ControlHelloFrameBytes];
            LiveControlProtocol.WriteControlHello(frame, mac, version);
            Send(frame);
        }

        public void Pause(uint seq) => SendSeq(seq, LiveControlProtocol.WritePause);

        public void Resume(uint seq) => SendSeq(seq, LiveControlProtocol.WriteResume);

        public void Step(uint seq, uint n)
        {
            var frame = new byte[LiveControlProtocol.StepFrameBytes];
            LiveControlProtocol.WriteStep(frame, seq, n);
            Send(frame);
        }

        public void Ping()
        {
            var frame = new byte[LiveControlProtocol.LeasePingFrameBytes];
            LiveControlProtocol.WriteLeasePing(frame);
            Send(frame);
        }

        /// <summary>True when the exporter closed the connection (a 0-byte read).</summary>
        public bool ClosedByEngine()
        {
            var buffer = new byte[4096];
            try
            {
                while (true)
                {
                    if (_stream.Read(buffer, 0, buffer.Length) == 0)
                    {
                        return true;
                    }
                }
            }
            catch (IOException)
            {
                return true;
            }
        }

        private void SendSeq(uint seq, Func<Span<byte>, uint, int> write)
        {
            var frame = new byte[LiveControlProtocol.SeqFrameBytes];
            write(frame, seq);
            Send(frame);
        }

        public void Dispose() => _client.Dispose();
    }

    private static LiveControlToken TokenFor(TcpExporter exporter)
    {
        Assert.That(LiveControlTokenFile.TryRead(exporter.BoundPort, out var token), Is.True, "the engine wrote its token for the bound port");
        return token;
    }

    private static Peer ControllerOf(TcpExporter exporter)
    {
        var peer = new Peer(exporter.BoundPort);
        peer.Hello(TokenFor(exporter));
        peer.ReadState(s => s.IsController);
        return peer;
    }

    private static void WaitFor(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var deadline = Stopwatch.GetTimestamp() + timeoutMs * Stopwatch.Frequency / 1000;
        while (!condition())
        {
            Assert.That(Stopwatch.GetTimestamp() < deadline, Is.True, $"timed out waiting for: {what}");
            Thread.Yield();
        }
    }

    /// <summary>True when <paramref name="condition"/> stays true for <paramref name="ms"/>: the negative assertions of the lease.</summary>
    private static bool HoldsFor(Func<bool> condition, int ms)
    {
        var deadline = Stopwatch.GetTimestamp() + ms * Stopwatch.Frequency / 1000;
        while (Stopwatch.GetTimestamp() < deadline)
        {
            if (!condition())
            {
                return false;
            }
            Thread.Sleep(5);
        }
        return condition();
    }

    private static double MsSince(long start) => (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;

    // ── Gates (AC 3.1, 3.2, 3.3, 3.11) ───────────────────────────────────────────────────────────────────────────────────

    [Test]
    public void ControlOff_IsFlaggedOff_ButAMisconfigurationIsNot()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var off = StartExporter(LiveControlSettings.Off, runtime);
        var malformed = StartExporter(new LiveControlSettings(true, false, "deadbeef", LeaseMs), runtime);
        try
        {
            using (var peer = new Peer(off.BoundPort))
            {
                var state = peer.ReadState();
                Assert.That(state.IsAllowed || !state.IsOff, Is.False, "AllowControl unset: flagged Off, the opt-in default");
            }
            using (var peer = new Peer(malformed.BoundPort))
            {
                var state = peer.ReadState();
                Assert.That(!state.IsAllowed && !state.IsOff, Is.True, "a malformed token is a misconfiguration, not Off");
            }
        }
        finally
        {
            Stop(off);
            Stop(malformed);
            runtime.Shutdown();
        }
    }

    [Test]
    public void ControlOff_AdvertisesWhy_AndIgnoresEveryFrame()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(LiveControlSettings.Off, runtime);
        try
        {
            using var peer = new Peer(exporter.BoundPort);
            var state = peer.ReadState();
            Assert.Multiple(() =>
            {
                Assert.That(state.IsAllowed, Is.False);
                Assert.That(state.Reason, Does.Contain("AllowControl"), "AC 3.1: allowed=false with a reason");
                Assert.That(File.Exists(LiveControlTokenFile.PathFor(exporter.BoundPort)), Is.False, "no token without the opt-in");
            });

            peer.Hello(default);
            peer.Pause(1);
            WaitFor(() => exporter.IgnoredControlFrames >= 2, "both frames counted as ignored");
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Running), "engine behaviour unchanged");
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    [Test]
    public void ANonLoopbackBind_RefusesControl_UntilBothKeysAreSet()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();

        void Expect(LiveControlSettings settings, bool allowed, string reasonPart)
        {
            var exporter = StartExporter(settings, runtime, IPAddress.Any);
            try
            {
                using var peer = new Peer(exporter.BoundPort);
                var state = peer.ReadState();
                Assert.That(state.IsAllowed, Is.EqualTo(allowed), state.Reason);
                if (reasonPart != null)
                {
                    Assert.That(state.Reason, Does.Contain(reasonPart));
                }
                Assert.That(File.Exists(LiveControlTokenFile.PathFor(exporter.BoundPort)), Is.False, "a routable bind never writes the local token file");
            }
            finally
            {
                Stop(exporter);
            }
        }

        var hex = Convert.ToHexString(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        Expect(new LiveControlSettings(true, false, hex, LeaseMs), false, "AllowNonLoopbackControl");
        Expect(new LiveControlSettings(true, true, null, LeaseMs), false, "ControlToken");
        Expect(new LiveControlSettings(true, true, "not-a-token", LeaseMs), false, "ControlToken");
        Expect(new LiveControlSettings(true, true, hex, LeaseMs), true, null);

        // With both keys, the configured token is the one that authenticates.
        var remote = StartExporter(new LiveControlSettings(true, true, hex, LeaseMs), runtime, IPAddress.Any);
        try
        {
            using var peer = new Peer(remote.BoundPort);
            peer.Hello(LiveControlToken.From(Convert.FromHexString(hex)));
            Assert.That(peer.ReadState(s => s.IsController).IsController, Is.True);
        }
        finally
        {
            Stop(remote);
            runtime.Shutdown();
        }
    }

    /// <summary>
    /// The tunnel workflow: on loopback a configured token is accepted besides the file token — a Workbench reaching the port through an SSH tunnel cannot
    /// read this machine's token file. A wrong token is still ignored.
    /// </summary>
    [Test]
    public void ALoopbackBind_WithAConfiguredToken_AcceptsBothTokens_AndIgnoresAWrongOne()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var configured = Convert.ToHexString(Enumerable.Range(1, 32).Select(i => (byte)(i * 7)).ToArray());
        var exporter = StartExporter(new LiveControlSettings(true, false, configured, LeaseMs), runtime);
        try
        {
            Assert.That(exporter.IsControlAllowed(out var reason), Is.True, reason);
            using (var viaFile = new Peer(exporter.BoundPort))
            {
                viaFile.Hello(TokenFor(exporter));
                Assert.That(viaFile.ReadState(s => s.IsController).IsController, Is.True, "the file token");
            }

            using (var viaTunnel = new Peer(exporter.BoundPort))
            {
                viaTunnel.Hello(LiveControlToken.From(Convert.FromHexString(configured)));
                Assert.That(viaTunnel.ReadState(s => s.IsController).IsController, Is.True, "the configured token");
            }

            using var wrong = new Peer(exporter.BoundPort);
            var ignoredBefore = exporter.IgnoredControlFrames;
            wrong.Hello(LiveControlToken.From(Enumerable.Repeat((byte)0xAB, 32).ToArray()));
            WaitFor(() => exporter.IgnoredControlFrames > ignoredBefore, "the wrong hello is ignored");
            wrong.Pause(1);
            WaitFor(() => exporter.IgnoredControlFrames > ignoredBefore + 1, "and so is its pause");
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Running));
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    /// <summary>A malformed configured token disables control with a reason — on loopback too, where the file token alone would have worked.</summary>
    [Test]
    public void AMalformedConfiguredToken_DisablesControl_WithAReason()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(new LiveControlSettings(true, false, "deadbeef", LeaseMs), runtime);
        try
        {
            using var peer = new Peer(exporter.BoundPort);
            var state = peer.ReadState();
            Assert.That(state.IsAllowed, Is.False);
            Assert.That(state.Reason, Does.Contain("ControlToken").And.Contain("malformed"));
            Assert.That(File.Exists(LiveControlTokenFile.PathFor(exporter.BoundPort)), Is.False, "no token file for a disabled channel");
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    [Test]
    public void WithoutAValidToken_TheConnectionStaysReadOnly()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            using var peer = new Peer(exporter.BoundPort);
            var first = peer.ReadState();
            Assert.That(first.IsAllowed && !first.IsController, Is.True, "allowed, not yet a controller");

            peer.Pause(1); // no hello at all
            var wrong = new byte[LiveControlProtocol.TokenBytes];
            peer.Hello(LiveControlToken.From(wrong));
            peer.Pause(2);
            WaitFor(() => exporter.IgnoredControlFrames >= 3, "three ignored frames");
            // The wrong hello is answered — Refused, with a reason, not a controller — so the Workbench can say "token refused" at once.
            var answer = peer.ReadState(s => s.IsRefused);
            Assert.Multiple(() =>
            {
                Assert.That(runtime.RunState, Is.EqualTo(RunState.Running), "AC 3.3: missing or wrong token ⇒ read-only");
                Assert.That(answer.IsAllowed && !answer.IsController, Is.True);
                Assert.That(answer.Reason, Is.EqualTo(TcpExporter.HelloRefusal));
                Assert.That(answer.IsBadToken, Is.True, "review 4: the refusal is the token's, flagged so");
                Assert.That(answer.AckSeq, Is.Zero, "a non-controller never sees an ack");
            });
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    /// <summary>
    /// Review 3: the token never travels. The hello carries HMAC(token, nonce) over a nonce fresh per connection, so a hello captured on one connection —
    /// cleartext on a routable bind — is refused on the next.
    /// </summary>
    [Test]
    public void AHelloCapturedOnOneConnection_IsRefusedOnTheNext()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            LiveControlToken captured;
            LiveControlToken firstNonce;
            using (var first = new Peer(exporter.BoundPort))
            {
                first.ReadState();
                firstNonce = first.Nonce;
                captured = LiveControlProtocol.ComputeHelloMac(TokenFor(exporter), firstNonce);
                first.HelloRaw(captured);
                Assert.That(first.ReadState(s => s.IsController).IsController, Is.True, "the proof is valid on its own connection");
            }
            WaitFor(() => !exporter.HasClient, "the first connection is gone");

            using var replay = new Peer(exporter.BoundPort);
            var state = replay.ReadState();
            Assert.That(replay.Nonce.FixedTimeEquals(firstNonce), Is.False, "a fresh nonce per connection");
            replay.HelloRaw(captured);
            var answer = replay.ReadState(s => s.IsRefused);
            Assert.That(answer.IsController, Is.False);
            Assert.That(answer.Reason, Is.EqualTo(TcpExporter.HelloRefusal));
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    [Test]
    public void AnUnknownHelloVersion_IsRefusedWithAReason()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            using var peer = new Peer(exporter.BoundPort);
            peer.ReadState();
            peer.HelloRaw(LiveControlProtocol.ComputeHelloMac(TokenFor(exporter), peer.Nonce), version: 1);
            var answer = peer.ReadState(s => s.IsRefused);
            Assert.Multiple(() =>
            {
                Assert.That(answer.IsController, Is.False, "a valid proof under an unknown version is still refused");
                Assert.That(answer.IsBadToken, Is.False, "review 4: not the token's fault — a Workbench must not say \"token refused\"");
                Assert.That(answer.Reason, Does.Contain("version 1").And.Contain($"version {LiveControlProtocol.Version}"));
            });
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    /// <summary>
    /// Review 3: hello spam costs the engine nothing per frame. The first hello is answered; a repeat after an accepted one is ignored; a second hello
    /// after a refused one closes the connection. The counters are exported as resource metrics.
    /// </summary>
    [Test]
    public void OneHelloIsAnsweredPerConnection_AndASecondAfterARefusalCloses()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            using (var good = new Peer(exporter.BoundPort))
            {
                good.Hello(TokenFor(exporter));
                good.ReadState(s => s.IsController);
                var ignored = exporter.IgnoredControlFrames;
                good.Hello(TokenFor(exporter));
                WaitFor(() => exporter.IgnoredControlFrames > ignored, "the repeat is ignored");
                good.Pause(1);
                Assert.That(good.ReadState(s => s.AckSeq == 1).IsController, Is.True, "still the controller");
                good.Resume(2);
                good.ReadState(s => s.AckSeq == 2);
            }
            WaitFor(() => !exporter.HasClient, "the first connection is gone");

            using var bad = new Peer(exporter.BoundPort);
            var wrong = LiveControlToken.From(Enumerable.Repeat((byte)0x33, LiveControlProtocol.TokenBytes).ToArray());
            bad.Hello(wrong);
            bad.ReadState(s => s.IsRefused);
            bad.Hello(wrong);
            Assert.That(bad.ClosedByEngine(), Is.True, "a second hello after a refusal closes the connection");

            var metrics = new CapturingWriter();
            exporter.ReadMetrics(metrics);
            Assert.Multiple(() =>
            {
                Assert.That(exporter.RefusedHellos, Is.EqualTo(2));
                Assert.That(metrics.Throughput["RefusedHellos"], Is.EqualTo(2));
                Assert.That(metrics.Throughput["IgnoredControlFrames"], Is.EqualTo(exporter.IgnoredControlFrames));
                Assert.That(metrics.Throughput, Does.ContainKey("DroppedFrames"));
            });
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    private sealed class CapturingWriter : IMetricWriter
    {
        public Dictionary<string, long> Throughput { get; } = [];

        public void WriteMemory(long allocatedBytes, long peakBytes)
        {
        }

        public void WriteCapacity(long current, long maximum)
        {
        }

        public void WriteDiskIO(long readOps, long writeOps, long readBytes, long writeBytes)
        {
        }

        public void WriteThroughput(string name, long count) => Throughput[name] = count;

        public void WriteDuration(string name, long lastUs, long avgUs, long maxUs)
        {
        }
    }

    [Test]
    public void WithoutARuntime_OrWithASecondOne_ControlIsRefusedWithAReason()
    {
        var unbound = StartExporter(Allowed, runtime: null);
        try
        {
            using var peer = new Peer(unbound.BoundPort);
            var state = peer.ReadState();
            Assert.Multiple(() =>
            {
                Assert.That(state.IsAllowed, Is.False);
                Assert.That(state.Reason, Does.Contain("No runtime"), "AC 3.11: a runtime-less profiler");
            });
        }
        finally
        {
            Stop(unbound);
        }

        using var dbe = SetupEngine();
        using var first = NewRuntime(dbe, startPaused: true);
        using var second = NewRuntime(dbe, startPaused: true);
        var exporter = StartExporter(Allowed, first);
        try
        {
            exporter.BindControl(second);
            using var peer = new Peer(exporter.BoundPort);
            var state = peer.ReadState();
            Assert.Multiple(() =>
            {
                Assert.That(state.IsAllowed, Is.False);
                Assert.That(state.Reason, Does.Contain("More than one runtime"), "AC 3.11: a second runtime");
            });
        }
        finally
        {
            Stop(exporter);
        }
    }

    [Test]
    public void TheTokenIsWrittenForTheBoundPort_AndDeletedAtShutdown()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe, startPaused: true);
        var exporter = StartExporter(Allowed, runtime);
        var path = LiveControlTokenFile.PathFor(exporter.BoundPort);
        Assert.That(File.Exists(path), Is.True, "written at bind, before any client can connect");
        Stop(exporter);
        Assert.That(File.Exists(path), Is.False, "deleted at shutdown");
    }

    // ── Commands and the pushed state (AC 3.4, engine side) ──────────────────────────────────────────────────────────────

    [Test]
    public void PauseStepResume_DriveTheRuntime_AndEchoTheirSequence()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            using var peer = ControllerOf(exporter);

            var sent = Stopwatch.GetTimestamp();
            peer.Pause(1);
            var paused = peer.ReadState(s => s.AckSeq == 1 && s.RunState == LiveRunState.Paused);
            var pauseEchoMs = MsSince(sent);
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
            TestContext.Out.WriteLine($"pause → echoed Paused: {pauseEchoMs:F1} ms");
            Assert.That(pauseEchoMs, Is.LessThan(100), "AC 3.4: the echoed state within 100 ms on loopback");

            var before = runtime.CurrentTickNumber;
            peer.Step(2, 1);
            var stepped = peer.ReadState(s => s.AckSeq == 2 && s.RunState == LiveRunState.Paused && s.TickNumber == before + 1);
            Assert.Multiple(() =>
            {
                Assert.That(runtime.CurrentTickNumber, Is.EqualTo(before + 1), "Step → exactly one tick");
                Assert.That(stepped.IsController, Is.True);
            });

            peer.Resume(3);
            peer.ReadState(s => s.AckSeq == 3 && s.RunState == LiveRunState.Running);
            Assert.That(runtime.RunState, Is.EqualTo(RunState.Running));
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    [Test]
    public void ARunStateChangeMadeByTheApplication_IsPushedAtOnce()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            using var peer = ControllerOf(exporter);
            var start = Stopwatch.GetTimestamp();
            Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Held));
            peer.ReadState(s => s.RunState == LiveRunState.Paused);
            var pushMs = MsSince(start);
            TestContext.Out.WriteLine($"application pause → pushed: {pushMs:F1} ms");
            Assert.That(pushMs, Is.LessThan(500), "pushed on the change, not on the 1 s resend");
            runtime.Resume();
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    // ── The connection (AC 3.6, oversize) ────────────────────────────────────────────────────────────────────────────────

    [Test]
    public void ACloseIsDetected_WithinOnePoll()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe, startPaused: true);
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            var peer = new Peer(exporter.BoundPort);
            peer.ReadState();
            WaitFor(() => exporter.HasClient, "the connection is held");

            var closed = Stopwatch.GetTimestamp();
            peer.Dispose();
            WaitFor(() => !exporter.HasClient, "the close is noticed", 2000);
            var detectMs = MsSince(closed);
            TestContext.Out.WriteLine($"socket close → detected: {detectMs:F1} ms");
            Assert.That(detectMs, Is.LessThan(100), "AC 3.6: a 0-byte read is noticed in < 100 ms, without waiting for a failed send");
        }
        finally
        {
            Stop(exporter);
        }
    }

    [Test]
    public void AnOversizedInboundFrame_ClosesTheConnection()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe, startPaused: true);
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            using var peer = new Peer(exporter.BoundPort);
            peer.ReadState();
            var header = new byte[LiveStreamProtocol.FrameHeaderSize];
            LiveStreamProtocol.WriteFrameHeader(header, LiveFrameType.Pause, LiveControlProtocol.MaxInboundFrameBytes);
            peer.Send(header);
            Assert.That(peer.ClosedByEngine(), Is.True, "65+ bytes is not a control frame: the peer never chooses an allocation");
        }
        finally
        {
            Stop(exporter);
        }
    }

    // ── The lease (TC-06, AC 3.5, AC 3.10) ───────────────────────────────────────────────────────────────────────────────

    [Test]
    [VerifiesRule("TC-06")]
    public void ARemoteHold_IsReleasedByTheLease_WhenTheWorkbenchDies()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            var peer = ControllerOf(exporter);
            peer.Pause(1);
            peer.ReadState(s => s.AckSeq == 1 && s.RunState == LiveRunState.Paused);

            var killed = Stopwatch.GetTimestamp();
            peer.Dispose(); // the Workbench is killed while it holds the engine
            WaitFor(() => runtime.RunState == RunState.Running, "the lease resumes the engine", LeaseMs + 3000);
            var resumedMs = MsSince(killed);
            TestContext.Out.WriteLine($"Workbench killed → resumed by the lease: {resumedMs:F0} ms (lease {LeaseMs} ms)");
            Assert.That(resumedMs, Is.InRange(LeaseMs - 50, LeaseMs + 1000), "AC 3.5: resumed within lease ± 1 s");
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    [Test]
    [VerifiesRule("TC-06")]
    public void AnApplicationPause_IsNeverReleasedByALease()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            // The application holds; a Workbench connects, authenticates, and dies.
            Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Held));
            ControllerOf(exporter).Dispose();
            Assert.That(HoldsFor(() => runtime.RunState == RunState.Paused, LeaseMs * 3), Is.True, LeaseMarker + " (the application's pause)");
            Assert.That(runtime.Resume(), Is.True);
            WaitFor(() => runtime.RunState == RunState.Running, "running again");

            // The remote holds, then the application takes the hold over: the lease must leave it alone too.
            var peer = ControllerOf(exporter);
            peer.Pause(1);
            peer.ReadState(s => s.AckSeq == 1 && s.RunState == LiveRunState.Paused);
            Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Held), "the application pauses on top of the remote hold");
            peer.Dispose();
            Assert.That(HoldsFor(() => runtime.RunState == RunState.Paused, LeaseMs * 3), Is.True,
                LeaseMarker + " (the hold changed hands: Source is no longer Remote and the generation moved)");
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    /// <summary>
    /// A time-scale change never bumps the hold generation (TC-06): the application rescaling while a remote holds leaves that hold the remote's, so the
    /// lease still releases it when the Workbench dies.
    /// </summary>
    [Test]
    [VerifiesRule("TC-06")]
    public void ARemotePause_ThenAnApplicationScaleChange_IsStillReleasedByTheLease()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            var peer = ControllerOf(exporter);
            peer.Pause(1);
            peer.ReadState(s => s.AckSeq == 1 && s.RunState == LiveRunState.Paused);
            runtime.TimeScale = 0.5;
            peer.ReadState(s => s.Scale == 0.5);

            var killed = Stopwatch.GetTimestamp();
            peer.Dispose();
            WaitFor(() => runtime.RunState == RunState.Running, "the lease releases the remote hold an application scale change left alone", LeaseMs + 3000);
            Assert.That(MsSince(killed), Is.InRange(LeaseMs - 50, LeaseMs + 1000));
            Assert.That(runtime.TimeScale, Is.EqualTo(0.5), "the release resumes; it leaves the application's scale alone");
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    /// <summary>
    /// Application ownership is sticky (TC-06): a remote Pause on top of an application hold does not make it the remote's, so a Workbench that dies after
    /// pausing an already-paused engine never resumes it.
    /// </summary>
    [Test]
    [VerifiesRule("TC-06")]
    public void AnApplicationPause_ThenARemotePause_IsNeverReleasedByTheLease()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Held));
            var peer = ControllerOf(exporter);
            peer.Pause(1);
            var state = peer.ReadState(s => s.AckSeq == 1);
            Assert.That(state.RunState, Is.EqualTo(LiveRunState.Paused));
            Assert.That(state.IsRemoteHold, Is.False, "the hold stays the application's");
            peer.Dispose();
            Assert.That(HoldsFor(() => runtime.RunState == RunState.Paused, LeaseMs * 3), Is.True, LeaseMarker + " (an application hold a remote paused again)");
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    /// <summary>
    /// The remote's own later commands keep the hold its: a Step out of the remote hold (its generation captured with the step) and a scale change while
    /// held (which leaves the hold generation alone) — so the lease still releases the hold when the Workbench dies: a closed tab never holds for ever.
    /// </summary>
    [Test]
    public void ARemoteHold_SteppedAndRescaledByTheRemote_IsStillReleasedByTheLease()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            var peer = ControllerOf(exporter);
            peer.Pause(1);
            peer.ReadState(s => s.AckSeq == 1 && s.RunState == LiveRunState.Paused);
            var before = runtime.CurrentTickNumber;
            peer.Step(2, 1);
            peer.ReadState(s => s.AckSeq == 2 && s.RunState == LiveRunState.Paused && s.TickNumber == before + 1);

            var scale = new byte[LiveControlProtocol.SetScaleFrameBytes];
            LiveControlProtocol.WriteSetScale(scale, 3, 0.5);
            peer.Send(scale);
            peer.ReadState(s => s.AckSeq == 3 && s.Scale == 0.5);

            var killed = Stopwatch.GetTimestamp();
            peer.Dispose();
            WaitFor(() => runtime.RunState == RunState.Running, "the lease releases the remote's stepped and rescaled hold", LeaseMs + 3000);
            Assert.That(MsSince(killed), Is.InRange(LeaseMs - 50, LeaseMs + 1000));
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    /// <summary>
    /// A remote Step whose tick cannot start has already faulted when the exporter looks at it, with the engine held and not terminal (#1819). It is not
    /// refused, and its hold is the remote's: the lease releases it when the Workbench dies.
    /// </summary>
    [Test]
    [VerifiesRule("TC-06")]
    public void ARemoteStepWhoseTickCannotStart_IsStillReleasedByTheLease()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            var peer = ControllerOf(exporter);
            peer.Pause(1);
            peer.ReadState(s => s.AckSeq == 1 && s.RunState == LiveRunState.Paused);

            runtime.TickPublishStateObserver = _ => throw new InvalidOperationException("no start");
            runtime.OnRunStateChanged += (_, c) =>
            {
                if (c.Current == RunState.Stepping)
                {
                    // On the exporter's thread, inside its Step call: hold it until the step has faulted (the task completes right after Paused is stored).
                    SpinWait.SpinUntil(() => runtime.RunState == RunState.Paused, 5000);
                    Thread.Sleep(50);
                }
            };
            peer.Step(2, 1);
            var state = peer.ReadState(s => s.AckSeq == 2);
            Assert.That(state.IsRefused, Is.False, "the engine is held, not stopped or faulted");
            Assert.That(runtime.LastTickOutcome.Reason, Is.EqualTo(TickOutcomeReason.TickStartFailure), "premise: the stepped tick could not start");

            runtime.TickPublishStateObserver = null;
            peer.Dispose();
            WaitFor(() => runtime.RunState == RunState.Running, "the lease releases the hold the failed step left", LeaseMs + 3000);
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    /// <summary>
    /// Review 2: a remote Step made while Running holds nothing until its last paced tick. A controller that dies mid-step must not leave the engine held
    /// once that tick is reached — the lease keeps trying while its generation is current, and the engine ends running, never held.
    /// </summary>
    [Test]
    [VerifiesRule("TC-06")]
    public void ALeaseThatExpiresDuringARunningRemoteStep_NeverLeavesTheEngineHeld()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            var peer = ControllerOf(exporter);
            var before = runtime.CurrentTickNumber;
            peer.Step(1, 150); // 150 paced ticks at 100 Hz: 1.5 s, longer than the 600 ms lease
            peer.ReadState(s => s.AckSeq == 1);
            Assert.That(runtime.RunState, Is.Not.EqualTo(RunState.Paused), "precondition: the step is still running, nothing is held yet");

            peer.Dispose(); // the controller dies mid-step
            // Past the step's last tick (whether the engine cancels the pending hold at expiry or the lease releases it once reached) and running.
            WaitFor(() => runtime.CurrentTickNumber > before + 152 && runtime.RunState == RunState.Running,
                "the engine runs on past the step's last tick", 6000);
            Assert.That(HoldsFor(() => runtime.RunState == RunState.Running, 400), Is.True, "the engine never ends held by a remote whose lease expired");
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    /// <summary>Review 2: a valid hello starts a new session's acks at 0, so a stale ack can never answer one of its commands.</summary>
    [Test]
    public void AValidHello_ResetsTheAcknowledgedSequence()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            using (var first = ControllerOf(exporter))
            {
                first.Pause(7);
                Assert.That(first.ReadState(s => s.AckSeq == 7).AckSeq, Is.EqualTo(7u));
            }
            WaitFor(() => !exporter.HasClient, "the first session is gone");

            using var second = new Peer(exporter.BoundPort);
            second.Hello(TokenFor(exporter));
            var state = second.ReadState(s => s.IsController);
            Assert.That(state.AckSeq, Is.Zero, "the new session must not inherit ack 7: its own command 7 would be answered before it ran");
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    /// <summary>Review 2: a command the engine refuses is answered with its sequence, flagged Refused with the reason — never acked as executed.</summary>
    [Test]
    public void ARefusedCommand_IsAnsweredAsRefused_WithItsReason()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            using var peer = ControllerOf(exporter);
            var frame = new byte[LiveControlProtocol.SetScaleFrameBytes];
            LiveControlProtocol.WriteSetScale(frame, 4, 0.001); // below 1/MaxTimeScale (1/64)
            peer.Send(frame);
            var refused = peer.ReadState(s => s.AckSeq == 4);
            Assert.Multiple(() =>
            {
                Assert.That(refused.IsRefused, Is.True);
                Assert.That(refused.Reason, Does.Contain("refused"));
                Assert.That(runtime.TimeScale, Is.EqualTo(1.0), "nothing changed");
            });

            LiveControlProtocol.WriteSetScale(frame, 5, 2.0);
            peer.Send(frame);
            var applied = peer.ReadState(s => s.AckSeq == 5);
            Assert.Multiple(() =>
            {
                Assert.That(applied.IsRefused, Is.False, "the flag answers the last command only");
                Assert.That(applied.Scale, Is.EqualTo(2.0));
            });
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    /// <summary>Review 2 nit: the RemoteHold flag marks the remote's own unchanged hold — set for it, clear for an application's pause.</summary>
    [Test]
    public void TheRemoteHoldFlag_MarksOnlyTheRemotesOwnHold()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            using var peer = ControllerOf(exporter);
            peer.Pause(1);
            Assert.That(peer.ReadState(s => s.AckSeq == 1 && s.RunState == LiveRunState.Paused).IsRemoteHold, Is.True);

            Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Held)); // the application takes the hold over
            peer.ReadState(s => !s.IsRemoteHold);
            Assert.That(runtime.Resume(), Is.True);
            Assert.That(peer.ReadState(s => s.RunState == LiveRunState.Running).IsRemoteHold, Is.False);
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    [Test]
    public void AConfiguredLeaseBelowTheFloor_IsRaisedToIt_AndTheTokenNeverPrints()
    {
        var token = new string('c', 64);
        var settings = LiveControlSettings.From(new ProfilerLaunchConfig { AllowControl = true, ControlLeaseMs = 200, ControlToken = token });
        Assert.Multiple(() =>
        {
            Assert.That(settings.EffectiveLeaseMs, Is.EqualTo(ProfilerLaunchConfig.MinControlLeaseMs),
                "a lease shorter than three pings would expire between them");
            Assert.That(LiveControlSettings.From(new ProfilerLaunchConfig { ControlLeaseMs = 0 }).EffectiveLeaseMs,
                Is.EqualTo(ProfilerLaunchConfig.DefaultControlLeaseMs));
            Assert.That(settings.ToString(), Does.Not.Contain(token).And.Contain("<redacted>"));
            Assert.That(new ProfilerLaunchConfig { ControlToken = token }.ToString(), Does.Not.Contain(token).And.Contain("<redacted>"));
        });
    }

    /// <summary>The verifier can fail: a lease that resumes whatever hold is in place — the violation TC-06 forbids — is rejected by its assertion.</summary>
    [Test]
    [RuleMutant("TC-06")]
    public void Mutant_ALeaseThatIgnoresTheHoldsSource_IsDetected()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        try
        {
            Assert.That(runtime.Pause(), Is.EqualTo(PauseOutcome.Held));
            RuleMutants.AssertDetects("TC-06", LeaseMarker, () =>
            {
                runtime.Resume(ControlSource.Lease); // the mutant lease: no source check, no generation check
                Assert.That(HoldsFor(() => runtime.RunState == RunState.Paused, 100), Is.True, LeaseMarker + " (the application's pause)");
            });
        }
        finally
        {
            runtime.Shutdown();
        }
    }

    [Test]
    public void LeasePings_KeepARemoteHold_AndItLapsesWhenTheyStop()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            using var peer = ControllerOf(exporter);
            peer.Pause(1);
            peer.ReadState(s => s.AckSeq == 1 && s.RunState == LiveRunState.Paused);

            var pinged = Stopwatch.GetTimestamp();
            var lastPing = pinged;
            while (MsSince(pinged) < LeaseMs * 3)
            {
                Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused), "pinged ⇒ held");
                peer.Ping();
                lastPing = Stopwatch.GetTimestamp();
                Thread.Sleep(LeaseMs / 4);
            }

            WaitFor(() => runtime.RunState == RunState.Running, "the lease lapses once the pings stop", LeaseMs + 3000);
            var lapseMs = MsSince(lastPing);
            TestContext.Out.WriteLine($"last lease ping → resumed: {lapseMs:F0} ms (lease {LeaseMs} ms)");
            Assert.That(lapseMs, Is.InRange(LeaseMs - 50, LeaseMs + 1000), "silent for the lease ⇒ released, measured from the last ping");
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }

    [Test]
    public void ADropAndReconnectWithinTheLease_KeepsTheHold()
    {
        using var dbe = SetupEngine();
        using var runtime = NewRuntime(dbe);
        runtime.Start();
        var exporter = StartExporter(Allowed, runtime);
        try
        {
            var first = ControllerOf(exporter);
            first.Pause(1);
            first.ReadState(s => s.AckSeq == 1 && s.RunState == LiveRunState.Paused);
            first.Dispose();
            WaitFor(() => !exporter.HasClient, "the drop is noticed");

            // The Workbench's reconnect loop lands within the lease and re-sends its hello: that reclaims the lease (AC 3.10).
            using var second = ControllerOf(exporter);
            var reclaimed = Stopwatch.GetTimestamp();
            while (MsSince(reclaimed) < LeaseMs * 2)
            {
                second.Ping();
                Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused), "the remote hold survived the drop");
                Thread.Sleep(LeaseMs / 4);
            }
        }
        finally
        {
            Stop(exporter);
            runtime.Shutdown();
        }
    }
}
