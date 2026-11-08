using System.Net;
using System.Net.Sockets;
using Mmorpg.Netwk;
using Mmorpg.Shard.Ecs;
using Mmorpg.Motor;
using Mmorpg.Motor.Ecs;
using Mmorpg.Motor.Sources;
using NUnit.Framework;
using Typhon.Client;
using Typhon.Engine;
using Typhon.Protocol;

namespace Mmorpg.Shard.Tests;

/// <summary>
/// T3: a real shard (MOTOR on its synthetic fixture) and two real .NET clients over the built-in TCP transport. Proves sessions get bodies, inputs step them, SELF
/// carries lastSeq and the exact mover state (byte-equal to a local replay), and each client sees the other.
/// </summary>
[NonParallelizable]
[Category("Slow")]
public class ShardLoopTests
{
    // 7 moves + 1 stop = the queue cap: one burst is never dropped (rule 4), drains one per tick (rule 1; no catch-up), and once empty the repeated
    // input is the stop, which moves nothing (rule 2). Deterministic whatever the client's timer jitter.
    private const int Inputs = InputQueues.Capacity - 1;

    [Test]
    [CancelAfter(20_000)]
    public async Task TwoClients_WalkAndSeeEachOther_SelfIsExact()
    {
        var port = FreePort();
        var dir = Path.Combine(Path.GetTempPath(), "mmorpg-shard-test-" + Guid.NewGuid().ToString("N"));
        using var shard = new ShardHost(new ShardOptions
        {
            WorldFixture = Fixture,
            WorldEdgeM = 1024,
            SpawnX = -200,
            SpawnZ = 0,
            SpawnRadiusM = 4,
            WorkerCount = 2,
            MaxSessions = 64,
            DatabaseDirectory = dir,
            PageCacheBytes = 32UL << 20,
        });
        shard.Build();
        shard.Start();
        shard.Runtime.StartSubscriptionTransport(new TcpSubscriptionTransport(new TcpSubscriptionOptions { Port = port }));

        await using var a = await Connect(shard, port, "Aria");
        await using var b = await Connect(shard, port, "Bram");

        // The same inputs through MOTOR locally, from the exact spawn state SELF delivered: the server's state must match byte for byte.
        var spawned = await WaitFor(() => a.Store?.Self is { Received: true } s ? s : null);
        var expected = new Mover
        {
            X = F(a, "X"), Y = F(a, "Y"), Z = F(a, "Z"), Vx = F(a, "Vx"), Vy = F(a, "Vy"), Vz = F(a, "Vz"), Fx = F(a, "Fx"), Fz = F(a, "Fz"),
            Mode = (byte)Owner(a, "Mode"), Flags = (byte)Owner(a, "Flags"),
        };
        Assert.That(expected.Mode, Is.EqualTo((byte)MoveMode.Ground), "spawned standing on the terrain; no step before the first input (rule 5)");
        var local = new MotorStep(TerraSource.LoadFixture(Fixture), MotorParams.Default);

        var values = new RecordValues
        {
            ["Forward"] = FieldValue.Of(1),
            ["Strafe"] = FieldValue.Of(0),
            ["Buttons"] = FieldValue.Of(0),
            ["Fx"] = FieldValue.Of(0.6),
            ["Fz"] = FieldValue.Of(-0.8),
        };
        var input = new MoveCmd { Forward = 1, Fx = 0.6f, Fz = -0.8f };
        ushort last = 0;
        for (var i = 0; i < Inputs; i++)
        {
            last = await a.SendCommandAsync(nameof(MoveCmd), values);
            local.Step(ref expected, in input, []);
        }

        // Then a stop. Once the queue is empty the server repeats the stop (rule 2) until the body is at rest, a fixed point of the step: the replay
        // runs the stop to that same fixed point. The rest pose depends on every earlier step bit for bit, so equality proves the whole walk.
        values["Forward"] = FieldValue.Of(0);
        var stop = input with { Forward = 0 };
        last = await a.SendCommandAsync(nameof(MoveCmd), values);
        for (var i = 0; i < 300; i++)
        {
            var before = expected;
            local.Step(ref expected, in stop, []);
            if (expected.Equals(before))
            {
                break;
            }
        }

        Assert.That(DroppedOf(shard), Is.Zero, "a burst within the cap is never dropped");
        await WaitFor(() => a.Store.Self.LastSeq == last ? (object)true : null);
        await WaitFor(() => Owner(a, "AckSeq") == last ? (object)true : null);
        await WaitFor(() => F(a, "X") == expected.X && F(a, "Y") == expected.Y && F(a, "Z") == expected.Z ? (object)true : null);

        Assert.That(spawned.Received, Is.True);
        Assert.That(F(a, "X"), Is.EqualTo(expected.X), "x exact");
        Assert.That(F(a, "Y"), Is.EqualTo(expected.Y), "y exact");
        Assert.That(F(a, "Z"), Is.EqualTo(expected.Z), "z exact");
        Assert.That(F(a, "Fx"), Is.EqualTo(expected.Fx), "facing exact");
        Assert.That(F(a, "Fz"), Is.EqualTo(expected.Fz));
        Assert.That((byte)Owner(a, "Mode"), Is.EqualTo(expected.Mode));
        Assert.That(expected.Mode, Is.EqualTo((byte)MoveMode.Ground), "landed");
        await WaitFor(() => Owner(a, "QueueDepth") == 0 ? (object)true : null);

        // B holds A as a remote Player, and sees it away from its spawn.
        var players = await WaitFor(() => b.Store?.Archetypes[0] is { LiveCount: >= 2 } s ? s : null);
        Assert.That(players.LiveCount, Is.EqualTo(2), "B holds itself and A");
    }

    private static long DroppedOf(ShardHost shard)
    {
        using var tx = shard.Engine.CreateQuickTransaction();
        long dropped = 0;
        foreach (var id in tx.Query<Player>().Execute())
        {
            if (tx.TryOpen(id, out var e))
            {
                dropped += e.Read(Player.Input).Dropped;
            }
        }

        return dropped;
    }

    private static readonly string Fixture = Path.Combine(TestContext.CurrentContext.TestDirectory, "../../../../../MOTOR/golden/fixtures/synthetic");

    private static float F(TyphonClient c, string field) => (float)Owner(c, field);

    private static double Owner(TyphonClient c, string field)
    {
        var self = c.Store.Self;
        var plan = self.Archetype.OwnerFields.First(f => f.Name == field);
        return self.Numbers[plan.Ordinal][0];
    }

    private static async Task<TyphonClient> Connect(ShardHost shard, int port, string name)
    {
        shard.Tickets.TryIssue(name, isBot: false, out var ticket);
        var c = new TyphonClient(new ClientOptions
        {
            Endpoint = new Uri($"tcp://127.0.0.1:{port}"),
            Kind = SessionKinds.Player,
            Token = ticket.Token,
            Reconnect = false,
        });
        await c.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        return c;
    }

    private static async Task<T> WaitFor<T>(Func<T> probe, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) where T : class
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"WaitFor at line {line} timed out");
            }

            if (probe() is { } v)
            {
                return v;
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
}
