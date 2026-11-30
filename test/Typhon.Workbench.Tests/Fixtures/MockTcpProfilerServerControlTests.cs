using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Typhon.Profiler;
using Typhon.Workbench.Fixtures;

namespace Typhon.Workbench.Tests.Fixtures;

/// <summary>
/// The mock's control responder (ADR-078): what Workbench tests and canaries drive instead of an engine. Driven here over a raw socket with the
/// real <see cref="LiveControlProtocol"/> codecs, so the mock is checked against the wire, not against the Workbench's reading of it.
/// </summary>
[TestFixture]
public sealed class MockTcpProfilerServerControlTests
{
    private static readonly byte[] Token = Enumerable.Range(0, LiveControlProtocol.TokenBytes).Select(i => (byte)(i + 1)).ToArray();

    private sealed class RawPeer : IAsyncDisposable
    {
        private readonly TcpClient _client = new();
        private NetworkStream _stream;
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(10));
        private LiveControlToken _nonce;
        private bool _hasNonce;

        public async Task ConnectAsync(int port)
        {
            await _client.ConnectAsync("127.0.0.1", port);
            _stream = _client.GetStream();
        }

        public async Task<(LiveFrameType Type, byte[] Payload)> ReadFrameAsync()
        {
            var header = new byte[LiveStreamProtocol.FrameHeaderSize];
            await _stream.ReadExactlyAsync(header, _cts.Token);
            var (type, length) = LiveStreamProtocol.ReadFrameHeader(header);
            var payload = new byte[length];
            await _stream.ReadExactlyAsync(payload, _cts.Token);
            return (type, payload);
        }

        /// <summary>Reads until a ControlState matching <paramref name="predicate"/> arrives, skipping Init and Blocks.</summary>
        public async Task<LiveControlState> ReadStateAsync(Func<LiveControlState, bool> predicate = null)
        {
            while (true)
            {
                var (type, payload) = await ReadFrameAsync();
                if (type != LiveFrameType.ControlState)
                {
                    continue;
                }
                Assert.That(LiveControlProtocol.TryReadControlState(payload, out var state), Is.True, "the mock writes a valid ControlState");
                _nonce = state.Nonce;
                _hasNonce = true;
                if (predicate == null || predicate(state))
                {
                    return state;
                }
            }
        }

        public Task SendAsync(byte[] frame) => _stream.WriteAsync(frame, _cts.Token).AsTask();

        public bool IsClosedByPeer()
        {
            // A closed peer reads 0 bytes; give the mock a moment to act.
            _stream.ReadTimeout = 2000;
            try
            {
                var buf = new byte[4096];
                while (true)
                {
                    var n = _stream.Read(buf, 0, buf.Length);
                    if (n == 0)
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

        /// <summary>Proves <paramref name="token"/> like a Workbench: HMAC over this connection's nonce, read from its first state when not yet seen.</summary>
        public async Task HelloAsync(byte[] token)
        {
            if (!_hasNonce)
            {
                await ReadStateAsync();
            }
            var frame = new byte[LiveControlProtocol.ControlHelloFrameBytes];
            LiveControlProtocol.WriteControlHello(frame, LiveControlProtocol.ComputeHelloMac(LiveControlToken.From(token), _nonce));
            await SendAsync(frame);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            _cts.Dispose();
            await Task.CompletedTask;
        }
    }

    private static byte[] Pause(uint seq)
    {
        var frame = new byte[LiveControlProtocol.SeqFrameBytes];
        LiveControlProtocol.WritePause(frame, seq);
        return frame;
    }

    private static byte[] Resume(uint seq)
    {
        var frame = new byte[LiveControlProtocol.SeqFrameBytes];
        LiveControlProtocol.WriteResume(frame, seq);
        return frame;
    }

    private static byte[] Step(uint seq, uint n)
    {
        var frame = new byte[LiveControlProtocol.StepFrameBytes];
        LiveControlProtocol.WriteStep(frame, seq, n);
        return frame;
    }

    private static MockTcpProfilerServer NewServer(Action<MockTcpProfilerServer> configure = null)
    {
        var server = new MockTcpProfilerServer
        {
            MaxBlocks = 0,
            ControlResponder = true,
            ControlToken = Token,
            ControlStateInterval = TimeSpan.FromSeconds(30), // no periodic noise unless a test asks for it
        };
        configure?.Invoke(server);
        server.Start();
        return server;
    }

    [Test]
    public async Task Without_the_responder_no_ControlState_is_sent()
    {
        await using var server = new MockTcpProfilerServer { MaxBlocks = 1, BlockInterval = TimeSpan.FromMilliseconds(10) };
        server.Start();
        await using var peer = new RawPeer();
        await peer.ConnectAsync(server.Port);

        var (first, _) = await peer.ReadFrameAsync();
        var (second, _) = await peer.ReadFrameAsync();
        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo(LiveFrameType.Init));
            Assert.That(second, Is.EqualTo(LiveFrameType.Block), "an engine that predates control goes straight from Init to blocks");
            Assert.That(server.ControlStatesSent, Is.Zero);
        });
    }

    [Test]
    public async Task ControlState_follows_Init_and_becomes_controller_after_a_valid_hello()
    {
        await using var server = NewServer();
        await using var peer = new RawPeer();
        await peer.ConnectAsync(server.Port);

        var (first, _) = await peer.ReadFrameAsync();
        Assert.That(first, Is.EqualTo(LiveFrameType.Init), "Init first, unchanged");
        var initial = await peer.ReadStateAsync();
        Assert.Multiple(() =>
        {
            Assert.That(initial.IsAllowed, Is.True);
            Assert.That(initial.IsController, Is.False, "no hello yet");
            Assert.That(initial.RunState, Is.EqualTo(LiveRunState.Running));
        });

        await peer.HelloAsync(Token);
        var afterHello = await peer.ReadStateAsync(s => s.IsController);
        Assert.That(afterHello.IsController, Is.True);
        Assert.That(server.ControlHelloCount, Is.EqualTo(1));
    }

    [Test]
    public async Task Pause_step_resume_echo_the_state_with_their_sequence()
    {
        await using var server = NewServer();
        await using var peer = new RawPeer();
        await peer.ConnectAsync(server.Port);
        await peer.HelloAsync(Token);
        await peer.ReadStateAsync(s => s.IsController);

        await peer.SendAsync(Pause(1));
        var paused = await peer.ReadStateAsync(s => s.AckSeq == 1);
        Assert.That(paused.RunState, Is.EqualTo(LiveRunState.Paused));
        var tickBeforeStep = paused.TickNumber;

        await peer.SendAsync(Step(2, 1));
        var stepped = await peer.ReadStateAsync(s => s.AckSeq == 2);
        Assert.Multiple(() =>
        {
            Assert.That(stepped.RunState, Is.EqualTo(LiveRunState.Paused), "a step ends held");
            Assert.That(stepped.TickNumber, Is.EqualTo(tickBeforeStep + 1), "Step(1) is exactly one tick");
        });

        await peer.SendAsync(Resume(3));
        var resumed = await peer.ReadStateAsync(s => s.AckSeq == 3);
        Assert.That(resumed.RunState, Is.EqualTo(LiveRunState.Running));
        Assert.That(server.ExecutedControlCommands, Is.EqualTo(3));
    }

    [Test]
    public async Task Commands_without_a_valid_hello_are_ignored_and_counted()
    {
        await using var server = NewServer();
        await using var peer = new RawPeer();
        await peer.ConnectAsync(server.Port);
        await peer.ReadStateAsync();

        var wrong = (byte[])Token.Clone();
        wrong[0] ^= 0xFF;
        await peer.HelloAsync(wrong);
        await peer.SendAsync(Pause(1));

        await WaitUntilAsync(() => server.IgnoredControlFrames >= 2);
        Assert.Multiple(() =>
        {
            Assert.That(server.RunState, Is.EqualTo(LiveRunState.Running), "a wrong token leaves the session read-only");
            Assert.That(server.ExecutedControlCommands, Is.Zero);
            Assert.That(server.ControlHelloCount, Is.Zero);
        });
    }

    [Test]
    public async Task Disallowed_control_says_why_and_ignores_everything()
    {
        await using var server = NewServer(s => s.ControlAllowed = false);
        await using var peer = new RawPeer();
        await peer.ConnectAsync(server.Port);

        var state = await peer.ReadStateAsync();
        Assert.Multiple(() =>
        {
            Assert.That(state.IsAllowed, Is.False);
            Assert.That(state.Reason, Is.Not.Empty);
        });

        await peer.HelloAsync(Token);
        await peer.SendAsync(Pause(1));
        await WaitUntilAsync(() => server.IgnoredControlFrames >= 2);
        Assert.That(server.RunState, Is.EqualTo(LiveRunState.Running));
    }

    [Test]
    public async Task An_oversized_inbound_frame_closes_the_connection()
    {
        await using var server = NewServer();
        await using var peer = new RawPeer();
        await peer.ConnectAsync(server.Port);
        await peer.ReadStateAsync();

        var header = new byte[LiveStreamProtocol.FrameHeaderSize];
        LiveStreamProtocol.WriteFrameHeader(header, LiveFrameType.Pause, LiveControlProtocol.MaxInboundFrameBytes);
        await peer.SendAsync(header);

        Assert.That(peer.IsClosedByPeer(), Is.True, "65+ bytes is not a control frame: the peer never chooses an allocation");
    }

    [Test]
    public async Task A_remote_hold_expires_without_lease_pings_but_an_application_hold_does_not()
    {
        await using var server = NewServer(s =>
        {
            s.LeaseMs = 150;
            s.ControlStateInterval = TimeSpan.FromMilliseconds(50);
        });
        await using (var peer = new RawPeer())
        {
            await peer.ConnectAsync(server.Port);
            await peer.HelloAsync(Token);
            await peer.ReadStateAsync(s => s.IsController);
            await peer.SendAsync(Pause(1));
            await peer.ReadStateAsync(s => s.AckSeq == 1 && s.RunState == LiveRunState.Paused);
        }

        // The Workbench is gone and nobody pings: the remote hold lapses.
        await WaitUntilAsync(() => server.RunState == LiveRunState.Running);

        server.SetRunState(LiveRunState.Paused); // the application pauses
        await Task.Delay(300);
        Assert.That(server.RunState, Is.EqualTo(LiveRunState.Paused), "a lease never resumes a hold it did not create (TC-06)");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("condition not met within 5 s");
            }
            await Task.Delay(10);
        }
    }

    [Test]
    public async Task WriteControlTokenFile_writes_the_token_an_engine_would_and_deletes_it_on_dispose()
    {
        var server = new MockTcpProfilerServer { MaxBlocks = 0, ControlResponder = true, WriteControlTokenFile = true };
        server.Start();
        var path = LiveControlTokenFile.PathFor(server.Port);
        try
        {
            Assert.That(LiveControlTokenFile.TryRead(server.Port, out var token), Is.True, "the file is written at Start, for the bound port");
            Assert.That(token.FixedTimeEquals(LiveControlToken.From(server.ControlToken)), Is.True, "and it is the token the mock requires");
        }
        finally
        {
            await server.DisposeAsync();
        }
        Assert.That(File.Exists(path), Is.False, "deleted at shutdown, as the engine does");
    }
}
