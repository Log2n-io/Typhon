using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NUnit.Framework;
using Typhon.Protocol;

namespace Typhon.Client.Tests;

/// <summary>
/// #1751: the reconnect contract, shared by the three SDKs. <c>reconnect.json</c> holds what each close code decides and a few scripted connection
/// sequences with the observable outcome of each; the .NET, TypeScript and native clients each replay it through their own test transport.
/// </summary>
/// <remarks>
/// <para>
/// <b>The vector is written from the literal tables below, not from a client.</b> Each SDK's tests used to keep their own expectations, and the .NET client
/// drifted from the other two unnoticed: it stopped after a link that died without a close frame (1006), which the others reconnect after, and a recovery
/// handshake that timed out ended its reconnect loop. A vector produced by one client would have pinned that client's bugs; this one is the reviewed
/// contract (03 § 10, 05 § 1), and every client — this one included — is checked against it.
/// </para>
/// <para>
/// <b>What it pins is the sequence, not the timing.</b> Backoff delays and jitter, and each platform's scheduling, stay in their own tests: an adapter runs
/// the backoff to completion between attempts.
/// </para>
/// </remarks>
[TestFixture]
public class ReconnectGoldenTests
{
    private const string VectorName = "reconnect";

    private const string Description =
        "The reconnect contract (03 § 3, 05 § 1), the same in every SDK. closeCodes: what a close with that code decides — reconnect (after the backoff), "
        + "never, or application (the application's call; the default is to stay closed). scenarios: per connection attempt, what the server does, in "
        + "order — welcome (WELCOME, the session opens), close N (the link closes with code N), kick N (KICK N, then the link closes with 1000), "
        + "kick-only N (KICK N, and the link stays open: the refusal alone ends the attempt), silent (no answer: the client's handshake timeout ends "
        + "the attempt). The first attempt always opens: what is pinned is recovery. events: what the client "
        + "reports, in order — open for a session that opened, close N retry|stop for every attempt or session that ended, with the code that ended it and "
        + "the decision it took. A handshake that timed out ends with 4002, a KICK with its own code. Before WELCOME a KICK ends the attempt at "
        + "once, so a close that follows it changes nothing.";

    private static readonly byte[] CatalogJson = GoldenFiles.ReadBin("catalog-kitchen-sink");

    // The contract, as 03 § 3 states it, plus the codes the table leaves implicit: 1006 (no close frame, transient), 4004 (the client's own refusal), the
    // engine-reserved range 4005-4099 (fatal until a rule gives a code a meaning), the application range's bounds, and two codes no table names — 1012
    // (service restart) and 3000 (the registered range) — which the fallback makes transient.
    private static readonly (ushort Code, string Rule)[] CloseCodeTable =
    [
        (1000, "application"),
        (1001, "reconnect"),
        (1002, "never"),
        (1006, "reconnect"),
        (1007, "never"),
        (1008, "reconnect"),
        (1009, "never"),
        (1011, "reconnect"),
        (1012, "reconnect"),
        (1013, "reconnect"),
        (3000, "reconnect"),
        (4001, "reconnect"),
        (4002, "reconnect"),
        (4003, "never"),
        (4004, "never"),
        (4005, "never"),
        (4099, "never"),
        (4100, "application"),
        (4999, "application"),
    ];

    private static readonly Scenario[] Scenarios =
    [
        new("a link lost without a close frame, then WELCOME",
            [["welcome", "close 1006"], ["welcome"]],
            ["open", "close 1006 retry", "open"]),
        new("a recovery handshake that timed out, then a retry that opened",
            [["welcome", "close 1001"], ["silent"], ["welcome"]],
            ["open", "close 1001 retry", "close 4002 retry", "open"]),
        new("a protocol error, not retried",
            [["welcome", "close 1002"]],
            ["open", "close 1002 stop"]),
        new("a recovery refused by an admission rejection, not retried",
            [["welcome", "close 1011"], ["kick 4003"]],
            ["open", "close 1011 retry", "close 4003 stop"]),
        new("a server full before WELCOME, then a retry that opened",
            [["welcome", "close 1001"], ["close 1013"], ["welcome"]],
            ["open", "close 1001 retry", "close 1013 retry", "open"]),
        new("a recovery refused by KICK alone, the server never closing",
            [["welcome", "close 1001"], ["kick-only 4003"]],
            ["open", "close 1001 retry", "close 4003 stop"]),
        new("an application code, left to the application, whose default is to stay closed",
            [["welcome", "kick 4100"]],
            ["open", "close 4100 stop"]),
    ];

    [Test]
    public void TheContractIsTheCommittedVector()
    {
        var codes = new JsonArray();
        foreach (var (code, rule) in CloseCodeTable)
        {
            codes.Add(new JsonObject { ["code"] = code, ["rule"] = rule });
        }

        var scenarios = new JsonArray();
        foreach (var s in Scenarios)
        {
            var attempts = new JsonArray();
            foreach (var attempt in s.Attempts)
            {
                attempts.Add(new JsonArray(attempt.Select(a => (JsonNode)a).ToArray()));
            }

            scenarios.Add(new JsonObject
            {
                ["name"] = s.Name,
                ["attempts"] = attempts,
                ["events"] = new JsonArray(s.Events.Select(e => (JsonNode)e).ToArray()),
            });
        }

        GoldenFiles.AssertJson(VectorName, new JsonObject
        {
            ["description"] = Description,
            ["closeCodes"] = codes,
            ["scenarios"] = scenarios,
        });
    }

    [Test]
    public void EveryCloseCodeDecidesWhatTheVectorSays()
    {
        Assert.Multiple(() =>
        {
            foreach (var entry in GoldenFiles.ReadJson(VectorName)["closeCodes"].AsArray())
            {
                var code = (ushort)entry["code"].GetValue<int>();
                var expected = entry["rule"].GetValue<string>() switch
                {
                    "reconnect" => ReconnectDecision.Retry,
                    "never" => ReconnectDecision.Stop,
                    "application" => ReconnectDecision.Application,
                    var other => throw new InvalidOperationException($"unknown rule {other}"),
                };
                Assert.That(ReconnectPolicy.DecideFor(code), Is.EqualTo(expected), $"close code {code}");
            }
        });
    }

    private static IEnumerable<string> ScenarioNames() =>
        GoldenFiles.ReadJson(VectorName)["scenarios"].AsArray().Select(s => s["name"].GetValue<string>());

    [TestCaseSource(nameof(ScenarioNames))]
    public async Task EveryScenarioReportsWhatTheVectorSays(string name)
    {
        var scenario = GoldenFiles.ReadJson(VectorName)["scenarios"].AsArray().Single(s => s["name"].GetValue<string>() == name);
        var attempts = scenario["attempts"].AsArray().Select(a => a.AsArray().Select(x => x.GetValue<string>()).ToArray()).ToArray();
        var expected = scenario["events"].AsArray().Select(e => e.GetValue<string>()).ToArray();

        var events = await Replay(attempts, expected.Length);
        Assert.That(events, Is.EqualTo(expected));
    }

    /// <summary>
    /// A <c>Connected</c> handler that throws on a recovered session is reported, and the session goes on. The throw used to escape into the reconnect
    /// attempt's catch, which dropped the healthy session and reconnected in a loop at the shortest backoff.
    /// </summary>
    [Test]
    public async Task AConnectedHandlerThatThrowsKeepsTheRecoveredSession()
    {
        var connects = 0;
        var outcome = await Replay([["welcome", "close 1001"], ["welcome"]], 3, client =>
            client.Connected += _ =>
            {
                if (Interlocked.Increment(ref connects) == 2)
                {
                    throw new InvalidOperationException("an application handler bug");
                }
            });

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Events, Is.EqualTo(new[] { "open", "close 1001 retry", "open" }));
            Assert.That(outcome.Faults, Has.Count.EqualTo(1));
            Assert.That(outcome.StillConnected, Is.True, "the recovered session is kept");
        });
    }

    /// <summary>
    /// Every way a .NET reconnect attempt can fail before a session opens reports the code that says why, and the policy decides on it: what fails the
    /// same way again stops, what can change retries. The failures here are the .NET transport's own — a connect that fails or hangs, a peer that is not
    /// Typhon — or ones whose exact code the SDKs' decoders choose for themselves (a WELCOME cut short reads as 1002 or 1007), so they are not in the shared
    /// vector.
    /// They used to be retried as a 1001 nothing had sent, forever, the deterministic ones included.
    /// </summary>
    [TestCase("connect-fails", "close 1006 retry", TestName = "AFailedAttempt_AConnectThatFails_Retries1006")]
    [TestCase("connect-hangs", "close 1001 retry", TestName = "AFailedAttempt_AConnectNothingAnswers_Retries1001")]
    [TestCase("not-typhon", "close 1002 stop", TestName = "AFailedAttempt_APeerThatIsNotTyphon_Stops1002")]
    [TestCase("bad-catalog", "close 1007 stop", TestName = "AFailedAttempt_ACatalogThatWillNotCompile_Stops1007")]
    [TestCase("malformed", "close 1007 stop", TestName = "AFailedAttempt_AWelcomeCutShort_Stops1007")]
    public async Task AFailedAttemptReportsWhatEndedIt(string failure, string expected)
    {
        var retries = expected.EndsWith(" retry", StringComparison.Ordinal);
        string[][] script = retries ? [["welcome", "close 1001"], [failure], ["welcome"]] : [["welcome", "close 1001"], [failure]];
        string[] events = retries ? ["open", "close 1001 retry", expected, "open"] : ["open", "close 1001 retry", expected];

        var outcome = await Replay(script, events.Length, null);

        Assert.That(outcome.Events, Is.EqualTo(events));
    }

    /// <summary>
    /// A <c>Kicked</c> handler may dispose the client while a recovery handshake is being refused. Raised outside the receive loop's bookkeeping, the dispose
    /// waited on the very loop the handler ran on, and never returned.
    /// </summary>
    [Test]
    public async Task AKickedHandlerMayDisposeTheClientDuringARecoveryHandshake()
    {
        var next = 0;
        TyphonClient client = null;
        var disposed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client = new TyphonClient(
            new ClientOptions
            {
                Endpoint = new Uri("tcp://127.0.0.1:1/"),
                PingHz = 0,
                InitialBackoff = TimeSpan.FromMilliseconds(1),
                HandshakeTimeout = TimeSpan.FromMilliseconds(500),
            },
            () => new ScriptedTransport(Interlocked.Increment(ref next) == 1 ? ["welcome", "close 1001"] : ["kick-only 4003"]));
        client.Kicked += _ => disposed.TrySetResult(client.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)));

        await client.ConnectAsync();
        var finished = await Task.WhenAny(disposed.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.That(finished, Is.SameAs(disposed.Task), "the recovery handshake was never refused");
        Assert.That(disposed.Task.Result, Is.True, "a dispose from the handler completes instead of waiting on the loop it runs on");
        await client.DisposeAsync();
    }

    /// <summary>
    /// Runs a client against one scripted transport per attempt and returns what it reported, once it has reported <paramref name="count"/> events or gave
    /// up. A real client, real timers: the backoff is a millisecond and the handshake timeout half a second, which only a silent attempt waits out.
    /// </summary>
    private static async Task<List<string>> Replay(string[][] attempts, int count) => (await Replay(attempts, count, null)).Events;

    private static async Task<Outcome> Replay(string[][] attempts, int count, Action<TyphonClient> configure)
    {
        var faults = new List<Exception>();
        var stillConnected = false;
        var events = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = 0;
        var made = new List<ScriptedTransport>();

        void Report(string e)
        {
            lock (events)
            {
                events.Add(e);
                if (events.Count >= count)
                {
                    done.TrySetResult();
                }
            }
        }

        var client = new TyphonClient(
            new ClientOptions
            {
                Endpoint = new Uri("tcp://127.0.0.1:1/"),
                PingHz = 0,
                InitialBackoff = TimeSpan.FromMilliseconds(1),
                // Long enough that a slow box — cold JIT, a GC, a loaded shard — cannot make a scripted WELCOME late; a silent attempt costs exactly this.
                HandshakeTimeout = TimeSpan.FromMilliseconds(500),
            },
            () =>
            {
                // An attempt past the script is counted, not asserted: on the reconnect path the factory runs inside the handshake, whose failures the
                // client absorbs as a failed attempt. It gets a link that never answers.
                var index = Interlocked.Increment(ref next) - 1;
                var transport = new ScriptedTransport(index < attempts.Length ? attempts[index] : ["silent"]);
                lock (made)
                {
                    made.Add(transport);
                }

                return transport;
            });

        client.Connected += _ => Report("open");
        client.Fault += e =>
        {
            lock (faults)
            {
                faults.Add(e);
            }
        };
        configure?.Invoke(client);
        client.Disconnected += (code, retry) =>
        {
            Report($"close {code} {(retry ? "retry" : "stop")}");
            if (!retry)
            {
                done.TrySetResult();
            }
        };

        try
        {
            await client.ConnectAsync();
            var finished = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.That(finished, Is.SameAs(done.Task), $"the client reported {string.Join(", ", events)} and then nothing");

            // Long enough for a stray retry, a millisecond's backoff away, to have started an attempt the script does not name.
            await Task.Delay(Settle);
            Assert.That(Volatile.Read(ref next), Is.EqualTo(attempts.Length), "the client made a connection attempt the scenario does not script");
            stillConnected = client.IsConnected;
        }
        finally
        {
            await client.DisposeAsync();
        }

        lock (made)
        {
            // A transport whose connect failed was never handed to the client's field, and used to stay open until the finalizer, once per attempt.
            Assert.That(made.FindAll(t => !t.Disposed), Is.Empty, "every transport the client made is disposed once it is");
        }

        lock (events)
        {
            lock (faults)
            {
                return new Outcome([.. events], [.. faults], stillConnected);
            }
        }
    }

    private sealed record Outcome(List<string> Events, List<Exception> Faults, bool StillConnected);

    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(100);

    private sealed record Scenario(string Name, string[][] Attempts, string[] Events);

    /// <summary>A transport that plays one attempt's script: what the server sends, then how the link ends — or nothing at all.</summary>
    private sealed class ScriptedTransport : IClientTransport
    {
        // Built once, outside any attempt: the factory runs inside the handshake deadline, and encoding the catalog there would spend it.
        private static readonly byte[] WelcomeBytes = Welcome(CatalogJson);
        private static readonly byte[] BadCatalogWelcomeBytes = Welcome("not a catalog"u8.ToArray());

        private readonly Channel<byte[]> _inbound = Channel.CreateUnbounded<byte[]>();
        private ushort _pendingClose;
        private string _connect = "";

        public ScriptedTransport(string[] script)
        {
            foreach (var action in script)
            {
                var parts = action.Split(' ');
                switch (parts[0])
                {
                    case "welcome":
                        _inbound.Writer.TryWrite(WelcomeBytes);
                        break;
                    case "bad-catalog":
                        _inbound.Writer.TryWrite(BadCatalogWelcomeBytes);
                        break;
                    case "connect-fails":
                    case "connect-hangs":
                    case "not-typhon":
                        _connect = parts[0];
                        break;
                    case "close":
                        // The code is read when the receive sees the end of the stream, after everything queued before it.
                        _pendingClose = ushort.Parse(parts[1]);
                        _inbound.Writer.TryComplete();
                        break;
                    case "kick":
                        _inbound.Writer.TryWrite(Kick(ushort.Parse(parts[1])));
                        _pendingClose = CloseCodes.Normal;
                        _inbound.Writer.TryComplete();
                        break;
                    case "kick-only":
                        _inbound.Writer.TryWrite(Kick(ushort.Parse(parts[1])));
                        break;
                    case "silent":
                        break;
                    case "malformed":
                        // A WELCOME cut short: its type byte and nothing the decoder can read.
                        _inbound.Writer.TryWrite([MessageTypes.Welcome, 0x01]);
                        break;
                    default:
                        throw new InvalidOperationException($"unknown action {action}");
                }
            }
        }

        public bool IsConnected { get; private set; }

        public ushort CloseCode { get; private set; }

        public async Task ConnectAsync(CancellationToken ct)
        {
            switch (_connect)
            {
                case "connect-fails":
                    throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused);
                case "connect-hangs":
                    await Task.Delay(Timeout.Infinite, ct);
                    break;
                case "not-typhon":
                    throw new WireFormatException(CloseCodes.ProtocolError, "the peer did not answer the TYP3 preamble");
            }

            IsConnected = true;
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct) => ValueTask.CompletedTask;

        public async ValueTask<byte[]> ReceiveAsync(CancellationToken ct)
        {
            try
            {
                return await _inbound.Reader.ReadAsync(ct);
            }
            catch (ChannelClosedException)
            {
                CloseCode = _pendingClose;
                IsConnected = false;
                return null;
            }
        }

        public Task CloseAsync(ushort code, string reason)
        {
            IsConnected = false;
            _inbound.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            IsConnected = false;
            _inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        private static byte[] Welcome(byte[] catalogJson)
        {
            var w = new WireWriter(new byte[ProtocolConstants.WelcomeMaxBytes]);
            new WelcomeMessage { SessionId = 1, CatalogHash = 42, CatalogJson = catalogJson }.Write(ref w);
            return w.Written.ToArray();
        }

        private static byte[] Kick(ushort code)
        {
            var w = new WireWriter(new byte[256]);
            new KickMessage(code, "scripted").Write(ref w);
            return w.Written.ToArray();
        }
    }
}
