using NUnit.Framework;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Typhon.Client;
using Typhon.Engine.Internals;
using Typhon.Protocol;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests.Runtime.Subscriptions;

/// <summary>
/// Tick control end to end (#1695, design Runtime/17 § 9.2): a real <see cref="TyphonRuntime"/>, its TCP subscription server and real <see cref="TyphonClient"/>
/// sessions, held with <see cref="TyphonRuntime.Pause"/>, fast-forwarded with <see cref="TyphonRuntime.TimeScale"/>, stepped with
/// <see cref="TyphonRuntime.Step"/> and resumed by a client's off-tick command.
/// </summary>
/// <remarks>
/// <para>
/// <b>One ping driver for every bot</b>, as <see cref="BotSwarmSmokeTests"/> does: clients run with <c>PingHz = 0</c> and one loop pings them at the
/// catalog's 4 Hz — the rate a held engine's keepalives ride.
/// </para>
/// <para>
/// <b>What is observed is what a client sees.</b> Keepalives are counted by the client's store (<see cref="WorldStore.Keepalives"/>), stamped when the count
/// moves; frames through <see cref="TyphonClient.FrameApplied"/>, with their tick and flags.
/// </para>
/// </remarks>
[TestFixture]
[NonParallelizable]
sealed class TickControlEndToEndTests : TestBase<TickControlEndToEndTests>
{
    private const int Bots = 50;
    private const int CreatureCount = 40;
    private const string Profile = "god-world";

    private static readonly long SixHundredMs = Stopwatch.Frequency * 6 / 10;

    // ── AC 2.3: a hold ──────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// AC 2.3: fifty bot sessions, the engine held with <see cref="TyphonRuntime.Pause"/> for 3 s. Every session stays open; each receives
    /// <c>TICK(N, PAUSED)</c> within 600 ms of the hold and at least one every 600 ms after; the tick number does not move; a session that connects while the
    /// engine is held gets its <c>WELCOME</c> and then a <c>PAUSED</c> keepalive; and on the resume the frames come back.
    /// </summary>
    /// <remarks>
    /// <b>3 s rather than the criterion's 10 s.</b> The keepalive is periodic — due 500 ms less half a ping period after the link's last TICK, on the PING
    /// wake — so six intervals prove the cadence as well as twenty; and nothing else ages during a hold, because the policy clock is frozen (no tick runs, and
    /// the first tick after it advances the clock by one period at most: <see cref="TickControlFrameTests.AHoldAdvancesThePolicyClockByAtMostOnePeriod"/>).
    /// </remarks>
    [Test]
    [Category("Sensitive")]
    [VerifiesRule("SUB-41")]
    public void FiftyBotsHeldStayOpenAndAreToldPausedEverySixHundredMilliseconds()
    {
        var dbe = ProjectionTestSchema.SetupEngine(ServiceProvider);
        Populate(dbe);
        using var runtime = CreateRuntime(dbe, tickRateHz: 20, moving: true);
        Declare(runtime.Subscriptions);
        runtime.Start();
        var transport = new TcpSubscriptionTransport(null);
        runtime.StartSubscriptionTransport(transport);

        var swarm = new Swarm(transport);
        try
        {
            swarm.Connect(Bots);
            swarm.StartPinging();
            Assert.That(SpinWait.SpinUntil(() => swarm.AllReceivedFrames(), TimeSpan.FromSeconds(20)), Is.True, "every bot received the world");

            Assert.That(runtime.Pause(TimeSpan.FromSeconds(5)), Is.EqualTo(PauseOutcome.Held));
            var heldAt = Stopwatch.GetTimestamp();
            var heldTick = runtime.CurrentTickNumber;
            var arrivals = swarm.WatchKeepalives(heldAt, TimeSpan.FromSeconds(3), out var joiner, connectJoinerAfter: TimeSpan.FromSeconds(1));
            var tickDuringHold = runtime.CurrentTickNumber;
            var end = Stopwatch.GetTimestamp();
            var notPaused = swarm.NotPaused();

            var framesBefore = swarm.Clients[0].Store.Frames;
            Assert.That(runtime.Resume(), Is.True);
            var resumed = SpinWait.SpinUntil(() => swarm.Clients[0].Store.Frames > framesBefore && !swarm.Clients[0].Store.Paused, TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                for (var i = 0; i < Bots; i++)
                {
                    var times = arrivals[i];
                    Assert.That(times, Is.Not.Empty, $"bot {i} was told the engine is held");
                    if (times.Count == 0)
                    {
                        continue;
                    }

                    Assert.That(times[0] - heldAt, Is.LessThan(SixHundredMs), $"bot {i}: TICK(N, PAUSED) within 600 ms of the hold");
                    for (var k = 1; k < times.Count; k++)
                    {
                        Assert.That(times[k] - times[k - 1], Is.LessThan(SixHundredMs), $"bot {i}: a keepalive every 600 ms while held");
                    }

                    Assert.That(end - times[^1], Is.LessThan(SixHundredMs), $"bot {i}: still told at the end of the hold");
                }

                Assert.That(tickDuringHold, Is.EqualTo(heldTick), "no tick ran during the hold");
                Assert.That(notPaused, Is.Empty, "every bot's store says paused");
                Assert.That(joiner, Is.Not.Null, "a session connected during the hold: it got its WELCOME");
                Assert.That(joiner?.Store?.Keepalives ?? 0, Is.GreaterThan(0), "and a keepalive after it");
                Assert.That(joiner?.Store?.Paused ?? false, Is.True, "which said paused");
                Assert.That(joiner?.Store?.Frames ?? -1, Is.Zero, "and no frame: nothing is published while held");
                Assert.That(swarm.Unexpected(), Is.Empty, "sessions were lost during the hold: " + string.Join(", ", swarm.Unexpected()));
                Assert.That(swarm.Anomalies(), Is.Zero, "a client could not apply something the server sent it");
                Assert.That(resumed, Is.True, "frames came back on the resume, without PAUSED");
            });
        }
        finally
        {
            swarm.Dispose();
            transport.StopAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
            runtime.Shutdown();
        }
    }

    // ── AC 2.4: fast forward ────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// AC 2.4: fifty bots at 20 Hz with <see cref="TyphonRuntime.TimeScale"/> = 10 — 200 ticks a second of a moving world, every bot pinging at 4 Hz — for
    /// 8 s of wall time: no session closed 4001 or 1013, no frame skipped for lag. In ticks, a 250 ms ping cadence is 50 ticks of acknowledgement lag here
    /// against a 12-tick bound, so every healthy bot would be lag-skipped and the run would grow toward 1013.
    /// </summary>
    /// <remarks><b>8 s rather than 60 s</b>: 1 600 ticks at ten times the rate — 80 s of simulated time — and 32 ping rounds, twice the close bound.</remarks>
    [Test]
    [Category("Sensitive")]
    [VerifiesRule("SUB-15")]
    public void FiftyBotsAtTenTimesTheRateAreNeitherClosedNorLagSkipped()
    {
        var dbe = ProjectionTestSchema.SetupEngine(ServiceProvider);
        Populate(dbe);
        using var runtime = CreateRuntime(dbe, tickRateHz: 20, moving: true);
        Declare(runtime.Subscriptions);
        runtime.Start();
        var transport = new TcpSubscriptionTransport(null);
        runtime.StartSubscriptionTransport(transport);

        var swarm = new Swarm(transport);
        try
        {
            swarm.Connect(Bots);
            swarm.StartPinging();
            Assert.That(SpinWait.SpinUntil(() => swarm.AllReceivedFrames(), TimeSpan.FromSeconds(20)), Is.True, "every bot received the world");

            var frames = runtime.SubscriptionsContextForTest.Subscriptions.Frames;
            var lagSkips = frames.SkipsBy(FrameSkipCause.Lagging);
            var closedLagging = frames.SessionsClosedLagging;
            var closedSilent = frames.SessionsClosedSilent;
            runtime.TimeScale = 10;
            var from = runtime.CurrentTickNumber;
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(8))
            {
                Thread.Sleep(50);
            }

            var ticks = runtime.CurrentTickNumber - from;
            var achieved = runtime.AchievedTimeScale;
            TestContext.Out.WriteLine($"{ticks} ticks in {watch.Elapsed.TotalSeconds:F1} s, achieved scale {achieved:F2}, "
                + $"skips: in-flight {frames.SkipsBy(FrameSkipCause.InFlightFull)}, lag {frames.SkipsBy(FrameSkipCause.Lagging) - lagSkips}");

            Assert.Multiple(() =>
            {
                Assert.That(ticks, Is.GreaterThan(800), "the engine ran fast-forwarded: well past the 160 ticks 8 s takes at 20 Hz");
                Assert.That(frames.SkipsBy(FrameSkipCause.Lagging) - lagSkips, Is.Zero, "no frame skipped for lag at ten times the rate");
                Assert.That(frames.SessionsClosedLagging - closedLagging, Is.Zero, "no 1013");
                Assert.That(frames.SessionsClosedSilent - closedSilent, Is.Zero, "no 4001");
                Assert.That(swarm.Unexpected(), Is.Empty, "sessions were lost: " + string.Join(", ", swarm.Unexpected()));
                Assert.That(swarm.Anomalies(), Is.Zero, "a client could not apply something the server sent it");
            });
        }
        finally
        {
            swarm.Dispose();
            transport.StopAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
            runtime.Shutdown();
        }
    }

    // ── AC 2.7: a client resumes a held engine ──────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// AC 2.7: a command declared <c>OffTick</c> (with its roles) and sent by a TCP client while the engine is held reaches its handler on the receive
    /// thread — no tick has to run — and the handler's <see cref="TyphonRuntime.Resume"/> starts the engine again within a round trip: the run state is
    /// <see cref="RunState.Running"/> and ticks advance.
    /// </summary>
    [Test]
    [Category("Sensitive")]
    public void AnOffTickResumeFromAClientRestartsAHeldEngine()
    {
        var dbe = ProjectionTestSchema.SetupEngine(ServiceProvider);
        Populate(dbe);
        TyphonRuntime runtime = null;
        var handled = 0;
        var handlerSawPaused = false;
        var options = new SubscriptionsOptions { ReplicationCellM = ProjectionTestSchema.ReplicationCellFor(0), IngressBytesPerSecond = TestIngress.Budget };
        runtime = CreateRuntime(dbe, options, tickRateHz: 20, moving: true);
        try
        {
            Declare(runtime.Subscriptions);
            runtime.Subscriptions.Command<ResumeWorld>(c => c
                .Roles(SessionRole.Spectator)
                .OffTick((SessionId _, in ResumeWorld _) =>
                {
                    handlerSawPaused = runtime.RunState == RunState.Paused;
                    Interlocked.Increment(ref handled);
                    runtime.Resume();
                }));
            runtime.Start();
            var transport = new TcpSubscriptionTransport(null);
            runtime.StartSubscriptionTransport(transport);
            var swarm = new Swarm(transport);
            try
            {
                swarm.Connect(1);
                swarm.StartPinging();
                var client = swarm.Clients[0];
                Assert.That(SpinWait.SpinUntil(() => swarm.AllReceivedFrames(), TimeSpan.FromSeconds(20)), Is.True, "the client received the world");

                Assert.That(runtime.Pause(TimeSpan.FromSeconds(5)), Is.EqualTo(PauseOutcome.Held));
                var heldTick = runtime.CurrentTickNumber;
                var sent = Stopwatch.StartNew();
                client.SendCommandAsync("ResumeWorld", new RecordValues { ["Reason"] = FieldValue.Of(1) }).Wait(TimeSpan.FromSeconds(5));
                var running = SpinWait.SpinUntil(() => runtime.RunState == RunState.Running, TimeSpan.FromSeconds(5));
                var resumeMs = sent.Elapsed.TotalMilliseconds;
                var advanced = SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= heldTick + 5, TimeSpan.FromSeconds(5));

                Assert.Multiple(() =>
                {
                    Assert.That(running, Is.True, "the engine resumed");
                    Assert.That(handled, Is.EqualTo(1), "the handler ran once");
                    Assert.That(handlerSawPaused, Is.True, "while the engine was held: no tick carried the command");
                    Assert.That(resumeMs, Is.LessThan(250), "within a round trip on loopback (bounded at 250 ms for a loaded box)");
                    Assert.That(advanced, Is.True, "ticks advance again");
                    Assert.That(swarm.Unexpected(), Is.Empty);
                });
            }
            finally
            {
                swarm.Dispose();
                transport.StopAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
                runtime.Shutdown();
            }
        }
        finally
        {
            runtime.Dispose();
        }
    }

    // ── AC 1.6, frame side: stepping ────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// AC 1.6, frame side: <c>Step(n)</c> while running runs n more ticks and holds — the frame of the n-th carries <c>PAUSED</c> and none before it does —
    /// and every frame of a <c>Step(n)</c> from a held engine carries <c>PAUSED</c>.
    /// </summary>
    [Test]
    [Category("Sensitive")]
    public void SteppedFramesCarryPaused()
    {
        var dbe = ProjectionTestSchema.SetupEngine(ServiceProvider);
        Populate(dbe);
        using var runtime = CreateRuntime(dbe, tickRateHz: 50, moving: true);
        Declare(runtime.Subscriptions);
        runtime.Start();
        var transport = new TcpSubscriptionTransport(null);
        runtime.StartSubscriptionTransport(transport);
        var swarm = new Swarm(transport);
        try
        {
            swarm.Connect(1);
            swarm.StartPinging();
            var client = swarm.Clients[0];
            var frames = new ConcurrentQueue<(long Tick, TickFlags Flags)>();
            client.FrameApplied += store => frames.Enqueue((store.Tick, store.Flags));
            Assert.That(SpinWait.SpinUntil(() => swarm.AllReceivedFrames(), TimeSpan.FromSeconds(20)), Is.True, "the client received the world");

            // Running: five more ticks, then held.
            var running = runtime.Step(5);
            Assert.That(running.Wait(TimeSpan.FromSeconds(10)), Is.True, "the running step completed");
            var r = running.Result;
            Assert.That(SpinWait.SpinUntil(() => client.Store.Tick >= r.LastTick, TimeSpan.FromSeconds(5)), Is.True, "the n-th frame arrived");
            var afterRunning = Snapshot(frames);

            // Held: three stepped ticks, back to back.
            var held = runtime.Step(3);
            Assert.That(held.Wait(TimeSpan.FromSeconds(10)), Is.True, "the held step completed");
            var h = held.Result;
            Assert.That(SpinWait.SpinUntil(() => client.Store.Tick >= h.LastTick, TimeSpan.FromSeconds(5)), Is.True, "the stepped frames arrived");
            var afterHeld = Snapshot(frames);

            Assert.Multiple(() =>
            {
                Assert.That(r.Executed, Is.EqualTo(5));
                Assert.That(runtime.RunState, Is.EqualTo(RunState.Paused));
                Assert.That(afterRunning.Find(f => f.Tick == r.LastTick).Flags & TickFlags.Paused, Is.EqualTo(TickFlags.Paused),
                    "the n-th frame of a running step carries PAUSED");
                Assert.That(afterRunning.FindAll(f => f.Tick < r.LastTick && (f.Flags & TickFlags.Paused) != 0), Is.Empty,
                    "no frame before it does: the engine had not held yet");
                Assert.That(h.Executed, Is.EqualTo(3));
                var stepped = afterHeld.FindAll(f => f.Tick >= h.FirstTick && f.Tick <= h.LastTick);
                Assert.That(stepped, Is.Not.Empty);
                Assert.That(stepped.TrueForAll(f => (f.Flags & TickFlags.Paused) != 0), Is.True, "every stepped frame carries PAUSED");
                Assert.That(client.Store.Paused, Is.True);
                Assert.That(swarm.Anomalies(), Is.Zero);
            });
        }
        finally
        {
            swarm.Dispose();
            transport.StopAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
            runtime.Shutdown();
        }
    }

    private static List<(long Tick, TickFlags Flags)> Snapshot(ConcurrentQueue<(long Tick, TickFlags Flags)> frames) => [.. frames];

    // ── the swarm ───────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Bots over one transport, one ping driver, and the close codes they were given.</summary>
    private sealed class Swarm : IDisposable
    {
        private readonly TcpSubscriptionTransport _transport;
        private readonly List<TyphonClient> _clients = [];
        private readonly Dictionary<ushort, int> _disconnects = [];
        private readonly CancellationTokenSource _stopping = new();
        private Task _driver;

        public Swarm(TcpSubscriptionTransport transport) => _transport = transport;

        public List<TyphonClient> Clients
        {
            get
            {
                lock (_clients)
                {
                    return [.. _clients];
                }
            }
        }

        public TyphonClient Connect()
        {
            var client = new TyphonClient(new ClientOptions
            {
                Endpoint = new Uri($"tcp://127.0.0.1:{_transport.BoundEndPoint.Port}/"),
                Kind = "god",
                PingHz = 0,
                Reconnect = false,
                HandshakeTimeout = TimeSpan.FromSeconds(15),
            });
            client.Disconnected += (code, _) =>
            {
                lock (_disconnects)
                {
                    _disconnects[code] = _disconnects.GetValueOrDefault(code) + 1;
                }
            };

            Assert.That(client.ConnectAsync().Wait(TimeSpan.FromSeconds(20)), Is.True, "a bot did not complete its handshake");
            lock (_clients)
            {
                _clients.Add(client);
            }

            return client;
        }

        public void Connect(int count)
        {
            for (var i = 0; i < count; i++)
            {
                Connect();
            }
        }

        /// <summary>Pings every bot at the catalog's 4 Hz from one loop.</summary>
        public void StartPinging() => _driver = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            try
            {
                while (await timer.WaitForNextTickAsync(_stopping.Token).ConfigureAwait(false))
                {
                    foreach (var client in Clients)
                    {
                        try
                        {
                            await client.SendPingAsync(_stopping.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                        catch (Exception)
                        {
                            // A socket going away must not stop the others being driven; the disconnect handler counts it.
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        public bool AllReceivedFrames()
        {
            foreach (var client in Clients)
            {
                if (client.Store is not { Frames: > 0 })
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>The bots whose store does not say paused, described.</summary>
        public List<string> NotPaused()
        {
            var found = new List<string>();
            var clients = Clients;
            for (var i = 0; i < clients.Count; i++)
            {
                var store = clients[i].Store;
                if (store is not { Paused: true })
                {
                    found.Add($"bot {i}: tick {store?.Tick}, flags {store?.Flags}, frames {store?.Frames}, keepalives {store?.Keepalives}");
                }
            }

            return found;
        }

        public long Anomalies()
        {
            var sum = 0L;
            foreach (var client in Clients)
            {
                sum += client.Store?.Anomalies ?? 0;
            }

            return sum;
        }

        /// <summary>
        /// Watches every bot's keepalive count for <paramref name="duration"/>, stamping each move; connects one more bot after
        /// <paramref name="connectJoinerAfter"/>, which is not watched.
        /// </summary>
        public List<long>[] WatchKeepalives(long from, TimeSpan duration, out TyphonClient joiner, TimeSpan connectJoinerAfter)
        {
            var watched = Clients;
            var arrivals = new List<long>[watched.Count];
            var seen = new long[watched.Count];
            for (var i = 0; i < watched.Count; i++)
            {
                arrivals[i] = [];
                seen[i] = watched[i].Store.Keepalives;
            }

            joiner = null;
            var joinAt = from + (long)(connectJoinerAfter.TotalSeconds * Stopwatch.Frequency);
            var end = from + (long)(duration.TotalSeconds * Stopwatch.Frequency);
            Task<TyphonClient> joining = null;
            while (Stopwatch.GetTimestamp() < end)
            {
                if (joining == null && Stopwatch.GetTimestamp() >= joinAt)
                {
                    joining = Task.Run(Connect);
                }

                var now = Stopwatch.GetTimestamp();
                for (var i = 0; i < watched.Count; i++)
                {
                    var count = watched[i].Store.Keepalives;
                    if (count != seen[i])
                    {
                        seen[i] = count;
                        arrivals[i].Add(now);
                    }
                }

                Thread.Sleep(2);
            }

            if (joining != null && joining.Wait(TimeSpan.FromSeconds(20)))
            {
                joiner = joining.Result;
            }

            return arrivals;
        }

        public List<string> Unexpected()
        {
            var findings = new List<string>();
            lock (_disconnects)
            {
                foreach (var (code, count) in _disconnects)
                {
                    findings.Add($"{count} closed with {code}");
                }
            }

            return findings;
        }

        public void Dispose()
        {
            _stopping.Cancel();
            _driver?.Wait(TimeSpan.FromSeconds(5));
            foreach (var client in Clients)
            {
                client.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
            }

            _stopping.Dispose();
        }
    }

    // ── the world ───────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    private static TyphonRuntime CreateRuntime(DatabaseEngine dbe, SubscriptionsOptions subscriptions = null, int tickRateHz = 20, bool moving = false)
        => TyphonRuntime.Create(dbe, schedule =>
        {
            var dag = schedule.PublicTrack.DeclareDag("Test");
            dag.CallbackSystem("BindProfiles", ctx =>
            {
                var subs = ctx.Subscriptions;
                if (subs == null)
                {
                    return;
                }

                foreach (ref readonly var e in subs.SessionEvents)
                {
                    if (e.Kind == SessionEventKind.Opened)
                    {
                        subs.Session(e.Session).Profile(Profile);
                    }
                }
            });

            if (moving)
            {
                dag.CallbackSystem("MoveCreatures", ctx => MoveCreatures(ctx));
            }
        }, new RuntimeOptions
        {
            WorkerCount = 2,
            BaseTickRate = tickRateHz,
            Subscriptions = subscriptions ?? new SubscriptionsOptions { ReplicationCellM = ProjectionTestSchema.ReplicationCellFor(0) },
        });

    /// <summary>A per-slot sine, so every tick is new information a motion segment does not predict, and every bot has a frame every tick.</summary>
    private static void MoveCreatures(in TickContext ctx)
    {
        var tx = ctx.Transaction;
        if (tx == null)
        {
            return;
        }

        var phase = ctx.TickNumber * 0.37f;
        var accessor = tx.For<ProjCreature>();
        foreach (var cluster in accessor.GetClusterEnumerator())
        {
            var occupancy = cluster.OccupancyBits;
            while (occupancy != 0)
            {
                var slot = BitOperations.TrailingZeroCount(occupancy);
                occupancy &= occupancy - 1;
                var current = cluster.GetReadOnly(ProjCreature.Bounds, slot);
                var width = current.Bounds.MaxX - current.Bounds.MinX;
                var minX = (slot * 9f) + (8f * MathF.Sin(phase + slot));
                current.Bounds.MinX = minX;
                current.Bounds.MaxX = minX + width;
                cluster.WriteSpatial(ProjCreature.Bounds, slot, current);
            }
        }
    }

    private static void Declare(SubscriptionsRegistry subs)
    {
        subs.Sessions.Kinds("god");
        ProjectionTestSchema.DeclareCreature(subs);
        subs.Profile(Profile, p => p.World().Of<ProjCreature>());
    }

    private static void Populate(DatabaseEngine dbe)
    {
        using var tx = dbe.CreateQuickTransaction();
        for (var i = 0; i < CreatureCount; i++)
        {
            var bounds = new ProjBounds { Bounds = new AABB2F { MinX = i * 9f, MinY = 10f, MaxX = (i * 9f) + 1f, MaxY = 11f }, Speed = 1f };
            tx.Spawn<ProjCreature>(ProjCreature.Bounds.Set(in bounds));
        }

        tx.Commit();
    }
}
