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
    private long _tickOverruns;

    public async Task RunAsync(CancellationToken ct)
    {
        var connects = new List<Task>(tokens.Length);
        var gap = TimeSpan.FromSeconds(1d / options.ConnectRatePerSecond);
        for (var i = 0; i < tokens.Length && !ct.IsCancellationRequested; i++)
        {
            var bot = _bots[i] = new Bot(i, options.Seed);
            connects.Add(ConnectAsync(bot, tokens[i], ct));
            await Task.Delay(gap, ct).ContinueWith(_ => { }, TaskScheduler.Default);
        }

        await Task.WhenAll(connects);
        await DriveAsync(ct);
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

    private async Task DriveAsync(CancellationToken ct)
    {
        var period = TimeSpan.FromSeconds(1d / options.TickRateHz);
        using var timer = new PeriodicTimer(period);
        var sends = new List<Task<ushort>>(_bots.Length);
        var tick = 0L;
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var start = Stopwatch.GetTimestamp();
                sends.Clear();
                foreach (var bot in _bots)
                {
                    if (bot?.Client is { IsConnected: true } c)
                    {
                        sends.Add(c.SendCommandAsync(nameof(MoveCmd), bot.Next(tick, options.TickRateHz), ct));
                    }
                }

                await Task.WhenAll(sends);
                Interlocked.Add(ref _sent, sends.Count);
                if (Stopwatch.GetElapsedTime(start) > period)
                {
                    Interlocked.Increment(ref _tickOverruns);
                }

                tick++;
            }
        }
        catch (OperationCanceledException)
        {
        }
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
        return $"connected {connected}/{_bots.Length}, failures {_connectFailures}, sent {_sent}, overruns {_tickOverruns}, closes [{codes}] | {perClient}";
    }

    private sealed class Bot(int index, uint seed)
    {
        private uint _rng = Mix(seed, (uint)index);
        private long _turnAt;
        private double _fx;
        private double _fz = -1;
        private readonly RecordValues _values = new()
        {
            ["Forward"] = FieldValue.Of(1),
            ["Strafe"] = FieldValue.Of(0),
            ["Buttons"] = FieldValue.Of(0),
            ["Fx"] = FieldValue.Of(0),
            ["Fz"] = FieldValue.Of(-1),
        };

        public TyphonClient Client { get; set; }

        public long Frames;
        public long Segments;
        public long StateUpdates;
        public long Enters;
        public long HeldSum;

        public RecordValues Next(long tick, int hz)
        {
            if (tick >= _turnAt)
            {
                // Heading from two uniform draws, normalised (no trig: bots share MOTOR's no-angle convention).
                var x = (Uniform() * 2) - 1;
                var z = (Uniform() * 2) - 1;
                var len = Math.Sqrt((x * x) + (z * z));
                (_fx, _fz) = len > 1e-3 ? (x / len, z / len) : (0, -1);
                _turnAt = tick + (long)((2 + (Uniform() * 6)) * hz);
                _values["Fx"] = FieldValue.Of(_fx);
                _values["Fz"] = FieldValue.Of(_fz);
            }

            return _values;
        }

        private double Uniform()
        {
            // xorshift32
            _rng ^= _rng << 13;
            _rng ^= _rng >> 17;
            _rng ^= _rng << 5;
            return _rng / 4294967296d;
        }

        private static uint Mix(uint seed, uint index)
        {
            var h = (seed * 0x9E3779B1u) ^ (index * 0x85EBCA77u);
            h ^= h >> 15;
            return h == 0 ? 1u : h;
        }
    }
}
