using System.Collections.Concurrent;
using System.Diagnostics;
using Mmorpg.Netwk;
using Typhon.Client;
using Typhon.Protocol;

namespace Mmorpg.Botrs;

public sealed class BotOptions
{
    public string TokensFile { get; init; } = "bot-tokens.txt";

    public int Count { get; init; } = int.MaxValue;

    public Uri Endpoint { get; init; } = new("tcp://127.0.0.1:5401");

    /// <summary>Connects per second. Far below the Windows TIME_WAIT wall (~1 300/s on one box, SWG); connections are then held, never churned.</summary>
    public int ConnectRatePerSecond { get; init; } = 200;

    /// <summary>0 = until Ctrl+C.</summary>
    public int Seconds { get; init; }

    public uint Seed { get; init; } = 1;

    /// <summary>"wander" (default) or "straight": constant run speed along the X axis, reversing every <see cref="LegSeconds"/>.</summary>
    public string Mode { get; init; } = "wander";

    public double LegSeconds { get; init; } = 16;

    public int TickRateHz { get; init; } = 30;

    public static BotOptions Parse(string[] a)
    {
        string Arg(string name, string fallback)
        {
            var i = Array.IndexOf(a, name);
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : fallback;
        }

        return new BotOptions
        {
            TokensFile = Arg("--tokens", "bot-tokens.txt"),
            Count = int.Parse(Arg("--count", int.MaxValue.ToString())),
            Endpoint = new Uri(Arg("--endpoint", "tcp://127.0.0.1:5401")),
            ConnectRatePerSecond = int.Parse(Arg("--connect-rate", "200")),
            Seconds = int.Parse(Arg("--seconds", "0")),
            Seed = uint.Parse(Arg("--seed", "1")),
            Mode = Arg("--mode", "wander"),
            LegSeconds = double.Parse(Arg("--leg-seconds", "16"), System.Globalization.CultureInfo.InvariantCulture),
        };
    }
}

/// <summary>
/// N wanderers on one timer (SWG BotSwarm pattern: one loop, not N): staggered connect, then one <see cref="MoveCmd"/> per bot per tick.
/// Each bot holds a heading for 2–8 s, chosen by its own seeded xorshift (deterministic per seed and bot index). No reconnect: a load generator
/// that silently reconnects reports a healthy run over a broken one.
/// </summary>
public sealed class Fleet(BotOptions options, string[] tokens)
{
    private readonly Bot[] _bots = new Bot[tokens.Length];
    private readonly ConcurrentDictionary<ushort, int> _closeCodes = new();
    private long _sent;
    private long _connectFailures;
    private long _rateLimited;

    public async Task RunAsync(CancellationToken ct)
    {
        var connects = new List<Task>(tokens.Length);
        var gap = TimeSpan.FromSeconds(1d / options.ConnectRatePerSecond);
        for (var i = 0; i < tokens.Length && !ct.IsCancellationRequested; i++)
        {
            var bot = _bots[i] = new Bot(i, options.Seed, options.Mode == "straight" ? options.LegSeconds : 0);
            connects.Add(ConnectAsync(bot, tokens[i], ct));
            await Task.Delay(gap, ct).ContinueWith(_ => { }, TaskScheduler.Default);
        }

        await Task.WhenAll(connects);
        // Inputs are sent from each bot's frame handler (paced by the server); this only waits for the run to end.
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException)
        {
        }
        foreach (var b in _bots)
        {
            if (b?.Client != null)
            {
                await b.Client.DisposeAsync();
            }
        }
    }

    private async Task ConnectAsync(Bot bot, string token, CancellationToken ct)
    {
        var client = new TyphonClient(new ClientOptions
        {
            Endpoint = options.Endpoint,
            Kind = SessionKinds.Bot,
            Token = token,
            Reconnect = false,
            PingHz = 1,

            // One bot reads the engine's own STATS (tick p50/p99, 1 Hz) for the checkpoint; the others don't pay for it.
            Caps = bot.Index == 0 ? Capabilities.Stats : 0,
        });
        client.Disconnected += (code, _) => _closeCodes.AddOrUpdate(code, 1, (_, n) => n + 1);

        // Network accounting per client (SHARD README §9 checkpoint): moved updates = motion segments received, enters, held entities. Runs on this
        // client's receive thread only, so plain increments on its own Bot are race-free; Report reads them as a snapshot.
        client.FrameApplied += store =>
        {
            var players = store.Archetypes[0];
            var moved = 0;
            for (var i = 0; i < players.UpdatedCount; i++)
            {
                if (players.Moved[players.Updated[i]])
                {
                    moved++;
                }
            }

            bot.Frames++;
            bot.Segments += moved;
            bot.StateUpdates += players.UpdatedCount - moved;
            bot.Enters += players.EnteredCount;
            bot.HeldSum += players.LiveCount;

            // Paced by the server's own frames, not a wall-clock timer: one MoveCmd per received tick frame, two on the first so the queue holds one
            // spare. A timer's jitter built backlogs > 2, which the input rule steps twice in one tick (a real 0.4 m stutter, mmo-clint 2026-11-08).
            if (bot.Client is { IsConnected: true } c)
            {
                for (var n = bot.Frames == 1 ? 2 : 1; n > 0; n--)
                {
                    var cmd = bot.Next(bot.InputTick++, options.TickRateHz);
                    var seq = c.Enqueue(in cmd);
                    if (seq == CommandRefused.RateLimited)
                    {
                        Interlocked.Increment(ref _rateLimited);
                    }
                    else if (seq > 0)
                    {
                        Interlocked.Increment(ref _sent);
                    }
                }

                _ = c.FlushCommandsAsync();
            }
        };
        try
        {
            await client.ConnectAsync(ct);
            bot.Client = client;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            Interlocked.Increment(ref _connectFailures);
            await client.DisposeAsync();
        }
    }

    /// <summary>The engine's tick p50/p99 (ms) from bot 0's STATS block; empty until it has one.</summary>
    private string ServerStats()
    {
        var store = _bots.Length > 0 ? _bots[0]?.Client?.Store : null;
        if (store == null)
        {
            return "";
        }

        double Metric(string name)
        {
            var metrics = store.Plan.ServerMetrics;
            for (var i = 0; i < metrics.Length; i++)
            {
                if (metrics[i].Name == name)
                {
                    var v = store.ServerMetricValues[i];
                    return v.Length > 0 ? v[0] : double.NaN;
                }
            }

            return double.NaN;
        }

        return $" | server tick p50 {Metric("typhon.tick.p50"):F2} ms, p99 {Metric("typhon.tick.p99"):F2} ms, track p99 {Metric("typhon.subscriptions.track.p99"):F2} ms";
    }

    private long _lastBytes;
    private long _lastSegments;
    private long _lastStates;
    private long _lastEnters;
    private long _lastFrames;
    private long _lastHeld;
    private long _lastAt = Stopwatch.GetTimestamp();

    /// <summary>Since the previous report: per connected client, downstream bytes/s, segments/s, state updates/s, enters/s, held entities.</summary>
    public string Report()
    {
        var connected = 0;
        long bytes = 0, segs = 0, states = 0, enters = 0, frames = 0, held = 0;
        foreach (var b in _bots)
        {
            if (b?.Client == null)
            {
                continue;
            }

            connected += b.Client.IsConnected ? 1 : 0;
            bytes += b.Client.BytesReceived;
            segs += Volatile.Read(ref b.Segments);
            states += Volatile.Read(ref b.StateUpdates);
            enters += Volatile.Read(ref b.Enters);
            frames += Volatile.Read(ref b.Frames);
            held += Volatile.Read(ref b.HeldSum);
        }

        var now = Stopwatch.GetTimestamp();
        var dt = Stopwatch.GetElapsedTime(_lastAt, now).TotalSeconds;
        var n = Math.Max(1, _bots.Count(b => b?.Client != null));
        var dFrames = Math.Max(1, frames - _lastFrames);
        var perClient = $"per client: {(bytes - _lastBytes) / dt / n:F0} B/s, segments {(segs - _lastSegments) / dt / n:F1}/s, " +
                        $"state {(states - _lastStates) / dt / n:F1}/s, enters {(enters - _lastEnters) / dt / n:F2}/s, held {(double)(held - _lastHeld) / dFrames:F1}";
        (_lastBytes, _lastSegments, _lastStates, _lastEnters, _lastFrames, _lastHeld, _lastAt) = (bytes, segs, states, enters, frames, held, now);

        var codes = string.Join(",", _closeCodes.Select(kv => $"{kv.Key}x{kv.Value}"));
        perClient += ServerStats();
        return $"connected {connected}/{_bots.Length}, failures {_connectFailures}, sent {_sent}, rate-limited {_rateLimited}, closes [{codes}] | {perClient}";
    }

    private sealed class Bot(int index, uint seed, double straightLegSeconds)
    {
        private readonly Wanderer _persona = new(seed, index);
        private MoveCmd _straight = new() { Forward = 1, Fx = 1, Fz = 0 };

        public int Index => index;

        public TyphonClient Client { get; set; }

        public long Frames;
        public long Segments;
        public long StateUpdates;
        public long Enters;
        public long HeldSum;

        /// <summary>Inputs sent so far: the persona's tick (straight legs and wander holds count server-paced ticks).</summary>
        public long InputTick;

        public MoveCmd Next(long tick, int hz)
        {
            if (straightLegSeconds <= 0)
            {
                return _persona.Next(tick, hz);
            }

            // Straight: East, then West, reversing every leg (no other turn, no jump), so remote motion is a constant-velocity line.
            var leg = (long)(straightLegSeconds * hz);
            _straight.Fx = (tick / leg) % 2 == 0 ? 1 : -1;
            return _straight;
        }
    }
}
