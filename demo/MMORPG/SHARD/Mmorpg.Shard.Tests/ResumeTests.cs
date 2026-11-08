using System.Net;
using System.Net.Sockets;
using Mmorpg.Netwk;
using NUnit.Framework;
using Typhon.Client;
using Typhon.Engine;
using Typhon.Protocol;

namespace Mmorpg.Shard.Tests;

/// <summary>
/// T3 (Slow): the reconnect paths, end to end. A link cut (RST through a local proxy) is link-dead, so resumable: the body stands for the grace,
/// a client presenting its resume token gets the SAME body back with its state intact (no respawn), and a client that never comes back has its body
/// retired and its name freed for a new login.
/// </summary>
[NonParallelizable]
[Category("Slow")]
public class ResumeTests
{
    private static readonly string Fixture = Path.Combine(TestContext.CurrentContext.TestDirectory, "../../../../../MOTOR/golden/fixtures/synthetic");

    [Test]
    [CancelAfter(20_000)]
    public async Task LinkCut_ThenResume_GetsTheSameBodyBack()
    {
        using var shard = Start(graceMs: 1_500, out var port);
        using var proxy = new CutProxy(port);
        shard.Tickets.TryIssue("Aria", isBot: false, out var ticket);
        await using var a = await Connect(proxy.Port, ticket.Token, resumeToken: null);
        await Until(() => a.Store?.Self is { Received: true });

        // Walk, then stop: a stopped body is a fixed point under rule-2 repeats, so its pose must survive the cut unchanged.
        var walk = new RecordValues
        {
            ["Forward"] = FieldValue.Of(1), ["Strafe"] = FieldValue.Of(0), ["Buttons"] = FieldValue.Of(0), ["Fx"] = FieldValue.Of(0), ["Fz"] = FieldValue.Of(-1),
        };
        for (var i = 0; i < 6; i++)
        {
            await a.SendCommandAsync(nameof(MoveCmd), walk);
        }

        walk["Forward"] = FieldValue.Of(0);
        var last = await a.SendCommandAsync(nameof(MoveCmd), walk);
        await Until(() => Owner(a, "AckSeq") == last && Owner(a, "Vz") == 0 && Owner(a, "QueueDepth") == 0);
        var before = (X: Owner(a, "X"), Z: Owner(a, "Z"));
        var token = a.ResumeToken;
        Assert.That(token, Is.Not.Null, "the shard issues resume tokens");

        proxy.Cut();
        await Until(() => !a.IsConnected);

        Assert.That(shard.Sessions.Bodies, Is.EqualTo(1), "the body stands during the grace");

        await using var back = await Connect(port, ticket.Token, token);
        await Until(() => back.Store?.Self is { Received: true } && back.Store.Self.Numbers.Length > 0 && Owner(back, "X") != 0);
        Assert.That(Owner(back, "X"), Is.EqualTo(before.X), $"same body, same pose: resumed, not respawned (opened {shard.Sessions.Opened}, resumed {shard.Sessions.Resumed}, closed-resumable {shard.Sessions.ClosedResumable}; before {before.X},{before.Z}; after {Owner(back, "X")},{Owner(back, "Z")}; ack {Owner(back, "AckSeq")})");
        Assert.That(Owner(back, "Z"), Is.EqualTo(before.Z));
        Assert.That(shard.Sessions.Bodies, Is.EqualTo(1), "no second body");

        // Reconnected immediately, before the shard may have noticed the cut: #1622 takes the old session over (Closed{Resumable} then Opened{ResumedFrom}).
        await Until(() => shard.Sessions.ClosedResumable == 1);
        Assert.That((shard.Sessions.Opened, shard.Sessions.Resumed, shard.Sessions.ClosedResumable), Is.EqualTo((1, 1, 1)), "one fresh session, one resume, one resumable close");

        // Past the grace: the resumed body must not be retired by a stale ResumeExpired.
        await Task.Delay(2_000);
        Assert.That(shard.Sessions.Bodies, Is.EqualTo(1), "no ResumeExpired after a successful resume");
    }

    [Test]
    [CancelAfter(20_000)]
    public async Task LinkCut_NoResume_RetiresTheBody_AndFreesTheName()
    {
        using var shard = Start(graceMs: 300, out var port);
        using var proxy = new CutProxy(port);
        shard.Tickets.TryIssue("Bram", isBot: false, out var ticket);
        await using var a = await Connect(proxy.Port, ticket.Token, resumeToken: null);
        await Until(() => a.Store?.Self is { Received: true });
        Assert.That(shard.Sessions.Bodies, Is.EqualTo(1));

        proxy.Cut();
        await Until(() => shard.Sessions.Bodies == 0);
        await Until(() => !shard.Tickets.TryGet(ticket.Token, out _));
        Assert.That(shard.Tickets.TryIssue("Bram", isBot: false, out _), Is.EqualTo(Mmorpg.Gates.LoginError.None), "the name can log in again");
    }

    private static ShardHost Start(int graceMs, out int port)
    {
        port = FreePort();
        var dir = Path.Combine(Path.GetTempPath(), "mmorpg-shard-resume-" + Guid.NewGuid().ToString("N"));
        var shard = new ShardHost(new ShardOptions
        {
            WorldFixture = Fixture, WorldEdgeM = 1024, SpawnX = -200, SpawnZ = 0, SpawnRadiusM = 4, WorkerCount = 2, MaxSessions = 64,
            DatabaseDirectory = dir, PageCacheBytes = 32UL << 20, ResumeGraceMs = graceMs,
        });
        shard.Build();
        shard.Start();
        shard.Runtime.StartSubscriptionTransport(new TcpSubscriptionTransport(new TcpSubscriptionOptions { Port = port }));
        return shard;
    }

    private static async Task<TyphonClient> Connect(int port, string token, byte[] resumeToken)
    {
        var c = new TyphonClient(new ClientOptions
        {
            Endpoint = new Uri($"tcp://127.0.0.1:{port}"),
            Kind = SessionKinds.Player,
            Token = token,
            ResumeToken = resumeToken,
            Reconnect = false,
        });
        await c.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        return c;
    }

    private static double Owner(TyphonClient c, string field)
    {
        var self = c.Store.Self;
        var plan = self.Archetype.OwnerFields.First(f => f.Name == field);
        return self.Numbers[plan.Ordinal]?[0] ?? double.NaN;
    }

    private static async Task Until(Func<bool> condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"condition at line {line} not reached in 5 s");
            }

            await Task.Delay(5);
        }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    /// <summary>A loopback TCP relay whose <see cref="Cut"/> resets every relayed connection: a link that dies, not one that says goodbye.</summary>
    private sealed class CutProxy : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<Socket> _sockets = [];
        private readonly int _target;

        public CutProxy(int target)
        {
            _target = target;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        public int Port { get; }

        public void Cut()
        {
            lock (_sockets)
            {
                foreach (var s in _sockets)
                {
                    s.LingerState = new LingerOption(true, 0);
                    s.Close();
                }

                _sockets.Clear();
            }
        }

        public void Dispose()
        {
            Cut();
            _listener.Stop();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptSocketAsync();
                    var server = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    await server.ConnectAsync(IPAddress.Loopback, _target);
                    lock (_sockets)
                    {
                        _sockets.Add(client);
                        _sockets.Add(server);
                    }

                    _ = Pump(client, server);
                    _ = Pump(server, client);
                }
            }
            catch (Exception) when (!_listener.Server.IsBound)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private static async Task Pump(Socket from, Socket to)
        {
            var buffer = new byte[16 * 1024];
            try
            {
                while (true)
                {
                    var n = await from.ReceiveAsync(buffer, SocketFlags.None);
                    if (n == 0)
                    {
                        break;
                    }

                    await to.SendAsync(buffer.AsMemory(0, n), SocketFlags.None);
                }
            }
            catch (Exception)
            {
                // A cut socket: the relay simply ends.
            }
        }
    }
}
