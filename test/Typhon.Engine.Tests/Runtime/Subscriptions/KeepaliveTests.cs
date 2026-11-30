using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Typhon.Engine.Internals;
using Typhon.Protocol;
using Typhon.Schema.Definition;

namespace Typhon.Engine.Tests.Runtime.Subscriptions;

/// <summary>
/// The header-only <c>TICK</c> keepalive the send pump sends (D5, #1700, design Runtime/17 § 6.2): every 500 ms on an idle link, carrying the last tick the
/// link was sent — and, while the engine is held, the held tick with <c>PAUSED</c>, once on each transition, after a joiner's <c>WELCOME</c>, and every
/// interval after.
/// </summary>
/// <remarks>
/// The pump's interval is shortened (<see cref="SendPump.SetKeepaliveInterval"/>) so a case waits milliseconds, not seconds; a PING is what wakes an idle
/// pump, so the tests send PINGs (<see cref="SendPump.RequestPong"/>) as a client does.
/// </remarks>
[TestFixture]
[NonParallelizable]
class KeepaliveTests : TestBase<KeepaliveTests>
{
    private const string Profile = "god-world";

    private static void Declare(SubscriptionsRegistry subs)
    {
        ProjectionTestSchema.DeclareCreature(subs);
        subs.Profile(Profile, p => p.World().Of<ProjCreature>());
    }

    private FrameHarness Create()
    {
        var harness = FrameHarness.Create(ProjectionTestSchema.SetupEngine(ServiceProvider), Declare, TestContext.CurrentContext.Test.Name,
            new SubscriptionsOptions
            {
                MaxSessions = 64,
                StatePoolBudgetBytes = 32L * 1024 * 1024,
                FramePoolBudgetBytes = 32L * 1024 * 1024,
                ReplicationCellM = ProjectionTestSchema.ReplicationCellFor(0),
                IngressBytesPerSecond = TestIngress.Budget,
            });
        harness.RunFence = true;
        harness.PublishThroughPump = true;

        using var tx = harness.Engine.CreateQuickTransaction();
        for (var i = 0; i < 16; i++)
        {
            var bounds = new ProjBounds { Bounds = new AABB2F { MinX = i * 10f, MinY = 0f, MaxX = i * 10f, MaxY = 0f }, Speed = 1f };
            tx.Spawn<ProjCreature>(ProjCreature.Bounds.Set(in bounds));
        }

        tx.Commit();
        return harness;
    }

    /// <summary>One tick through the runtime's own publication: the gate, then the pumps of the sessions it produced for.</summary>
    private static void Tick(FrameHarness harness, ref long tick)
    {
        harness.RunTick(++tick);
        harness.Subscriptions.SendPump.PublishAndWake(tick);
    }

    /// <summary>Opens sessions with a link each and runs the world until every link has received its fill and the world has gone quiet.</summary>
    private static (SessionId[] Sessions, InProcessLink[] Links) OpenLinked(FrameHarness harness, int count, ref long tick)
    {
        var sessions = harness.OpenSessions(count, Profile);
        var links = new InProcessLink[count];
        for (var i = 0; i < count; i++)
        {
            harness.Sessions.SetViewpoint(sessions[i], default);
            links[i] = new InProcessLink();
            harness.Subscriptions.SendPump.AttachLink(sessions[i], links[i]);
        }

        for (var i = 0; i < 6; i++)
        {
            Tick(harness, ref tick);
        }

        WaitIdle(harness);
        return (sessions, links);
    }

    private static void WaitIdle(FrameHarness harness)
    {
        var deadline = Environment.TickCount64 + 5_000;
        while (harness.Subscriptions.SendPump.ActivePumps > 0 && Environment.TickCount64 < deadline)
        {
            Thread.Yield();
        }
    }

    /// <summary>Spins until at least <paramref name="ms"/> of wall time has passed: the keepalive's interval is wall time.</summary>
    private static void Elapse(double ms)
    {
        var until = Stopwatch.GetTimestamp() + (long)(ms * Stopwatch.Frequency / 1000d);
        while (Stopwatch.GetTimestamp() < until)
        {
            Thread.Yield();
        }
    }

    /// <summary>Drains a link: every message, as (type, tick, flags, length); the tick and flags only for a TICK.</summary>
    private static List<(byte Type, uint Tick, TickFlags Flags, int Length)> Drain(InProcessLink link)
    {
        var messages = new List<(byte, uint, TickFlags, int)>();
        while (link.TryTake(out var message, 0))
        {
            var tick = message[0] == MessageTypes.Tick ? BitConverter.ToUInt32(message, 1) : 0u;
            var flags = message[0] == MessageTypes.Tick ? (TickFlags)message[5] : TickFlags.None;
            messages.Add((message[0], tick, flags, message.Length));
        }

        return messages;
    }

    private static bool IsKeepalive((byte Type, uint Tick, TickFlags Flags, int Length) m) => m.Type == MessageTypes.Tick && m.Length == 6;

    // ── D5: the idle keepalive ──────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// D5: an idle link is sent a header-only <c>TICK</c> once the interval has passed since its last <c>TICK</c>, on the PING wake, carrying its last frame's
    /// tick — a no-op for its client (SUB-41) — and the keepalive is no produced frame: no sequence, no slot, no produced tick moved.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-41")]
    public void AnIdleLinkIsSentItsLastTickHeaderOnlyOnThePingWake() => AssertIdleKeepalive(committedTick: false);

    /// <summary>A keepalive that carries the committed tick — ahead of what the link was sent after quiet ticks: the test above must say so.</summary>
    [Test]
    [RuleMutant("SUB-41")]
    public void AKeepaliveCarryingTheCommittedTickIsDetected() =>
        RuleMutants.AssertDetects("SUB-41", LastTickMarker, () => AssertIdleKeepalive(committedTick: true));

    private const string LastTickMarker = "the last frame's tick, no flag";

    private void AssertIdleKeepalive(bool committedTick)
    {
        using var harness = Create();
        harness.Subscriptions.SendPump.KeepaliveCarriesCommittedTickForTest = committedTick;
        long tick = 0;
        var (sessions, links) = OpenLinked(harness, 1, ref tick);
        var pump = harness.Subscriptions.SendPump;
        var frames = Drain(links[0]);
        var lastFrameTick = frames.FindLast(m => m.Type == MessageTypes.Tick).Tick;
        Assert.That(lastFrameTick, Is.GreaterThan(0u), "the session was sent its fill");

        // Quiet ticks: nothing to say, so no frame — the link is idle from here.
        Tick(harness, ref tick);
        Tick(harness, ref tick);
        WaitIdle(harness);
        Assert.That(Drain(links[0]), Is.Empty, "the world is quiet: no frame");

        ref var send = ref harness.Assembler.SendStateOf(sessions[0].Slot);
        var sequence = send.ReadySequence;
        var produced = send.ProducedTick;
        // A PING before the interval has passed: its PONG and nothing else. The interval is wide for this one PING, so the wall time a loaded box lets pass
        // since the last frame cannot make it due; then it is shortened for the rounds.
        pump.SetKeepaliveInterval(TimeSpan.FromSeconds(5), pingHz: 0);
        pump.RequestPong(sessions[0], 1);
        WaitIdle(harness);
        var early = Drain(links[0]);
        pump.SetKeepaliveInterval(TimeSpan.FromMilliseconds(20), pingHz: 0);

        var keepalives = new List<(byte Type, uint Tick, TickFlags Flags, int Length)>();
        for (var i = 0; i < 4; i++)
        {
            Elapse(25);
            pump.RequestPong(sessions[0], (uint)(2 + i));
            WaitIdle(harness);
            keepalives.AddRange(Drain(links[0]).FindAll(IsKeepalive));
        }

        var sequenceAfter = send.ReadySequence;
        var producedAfter = send.ProducedTick;
        Assert.Multiple(() =>
        {
            Assert.That(early.TrueForAll(m => m.Type == MessageTypes.Pong), Is.True, "no keepalive before the interval");
            Assert.That(keepalives, Has.Count.EqualTo(4), "one per PING wake past the interval");
            Assert.That(keepalives.TrueForAll(m => m.Tick == lastFrameTick && m.Flags == TickFlags.None), Is.True, LastTickMarker);
            Assert.That(sequenceAfter, Is.EqualTo(sequence), "no frame sequence was claimed");
            Assert.That(producedAfter, Is.EqualTo(produced), "nothing was produced");
            Assert.That(pump.KeepalivesSent, Is.EqualTo(4));
            Assert.That(links[0].OverlappedSends, Is.Zero, "one send in flight at a time");
        });
    }

    /// <summary>A link that has been sent no frame is sent no idle keepalive: its client has no tick to keep, and a keepalive is no substitute for a frame.</summary>
    [Test]
    [VerifiesRule("SUB-41")]
    public void ALinkSentNoFrameIsSentNoIdleKeepalive()
    {
        using var harness = Create();
        var session = harness.OpenSessions(1, null)[0];
        var link = new InProcessLink();
        var pump = harness.Subscriptions.SendPump;
        pump.AttachLink(session, link);
        pump.SetKeepaliveInterval(TimeSpan.FromMilliseconds(5), pingHz: 0);
        for (var i = 0; i < 3; i++)
        {
            Elapse(8);
            pump.RequestPong(session, (uint)(i + 1));
            WaitIdle(harness);
        }

        var messages = Drain(link);
        Assert.Multiple(() =>
        {
            Assert.That(messages, Has.Count.EqualTo(3));
            Assert.That(messages.TrueForAll(m => m.Type == MessageTypes.Pong), Is.True, "PONGs only");
        });
    }

    // ── PAUSED: the hold's keepalives ───────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A hold is told to every linked session at once, with no PING needed — a header-only <c>TICK</c> carrying its last tick and <c>PAUSED</c>, after
    /// every frame it was owed — then every interval while it lasts (on the PING wake), and the resume once, without <c>PAUSED</c>.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-41")]
    public void AHoldIsToldToEveryLinkOnceThenEveryIntervalAndTheResumeOnce()
    {
        using var harness = Create();
        long tick = 0;
        var (sessions, links) = OpenLinked(harness, 4, ref tick);
        var pump = harness.Subscriptions.SendPump;
        var lastFrame = new uint[links.Length];
        for (var i = 0; i < links.Length; i++)
        {
            lastFrame[i] = Drain(links[i]).FindLast(m => m.Type == MessageTypes.Tick).Tick;
        }

        pump.SetKeepaliveInterval(TimeSpan.FromMilliseconds(20), pingHz: 0);
        harness.Subscriptions.NotifyHoldChanged(held: true, tick);
        WaitIdle(harness);
        var told = new List<(byte Type, uint Tick, TickFlags Flags, int Length)>[links.Length];
        for (var i = 0; i < links.Length; i++)
        {
            told[i] = Drain(links[i]);
        }

        // While held: PINGs, past the interval, each answered by a PONG and a PAUSED keepalive.
        var held = new List<(byte Type, uint Tick, TickFlags Flags, int Length)>[links.Length];
        for (var i = 0; i < links.Length; i++)
        {
            held[i] = [];
        }

        for (var round = 0; round < 3; round++)
        {
            Elapse(25);
            for (var i = 0; i < links.Length; i++)
            {
                pump.RequestPong(sessions[i], (uint)round);
            }

            WaitIdle(harness);
            for (var i = 0; i < links.Length; i++)
            {
                held[i].AddRange(Drain(links[i]).FindAll(IsKeepalive));
            }
        }

        harness.Subscriptions.NotifyHoldChanged(held: false, 0);
        WaitIdle(harness);
        var resumed = new List<(byte Type, uint Tick, TickFlags Flags, int Length)>[links.Length];
        for (var i = 0; i < links.Length; i++)
        {
            resumed[i] = Drain(links[i]);
        }

        Assert.Multiple(() =>
        {
            for (var i = 0; i < links.Length; i++)
            {
                Assert.That(told[i], Has.Count.EqualTo(1), "one keepalive on the hold, with no PING");
                Assert.That(IsKeepalive(told[i][0]) && told[i][0].Flags == TickFlags.Paused && told[i][0].Tick == lastFrame[i], Is.True,
                    "header-only, PAUSED, the last tick the link was sent");
                Assert.That(held[i], Has.Count.EqualTo(3), "one per PING wake past the interval while held");
                Assert.That(held[i].TrueForAll(m => m.Flags == TickFlags.Paused && m.Tick == lastFrame[i]), Is.True, "each PAUSED");
                Assert.That(resumed[i], Has.Count.EqualTo(1), "one keepalive on the resume");
                Assert.That(IsKeepalive(resumed[i][0]) && resumed[i][0].Flags == TickFlags.None, Is.True, "without PAUSED");
                Assert.That(links[i].OverlappedSends, Is.Zero);
            }

            Assert.That(pump.IsHeld, Is.False);
        });
    }

    /// <summary>
    /// A session admitted while the engine is held is told so once its link is past the handshake — its first PING's PONG — with the held tick and
    /// <c>PAUSED</c>, a keepalive its client ignores before its first RESET (SUB-41).
    /// </summary>
    [Test]
    [VerifiesRule("SUB-41")]
    public void ASessionAdmittedWhileHeldIsToldAfterItsHandshake()
    {
        using var harness = Create();
        long tick = 0;
        OpenLinked(harness, 1, ref tick);
        var pump = harness.Subscriptions.SendPump;
        harness.Subscriptions.NotifyHoldChanged(held: true, tick);
        WaitIdle(harness);

        var joiner = harness.OpenSessions(1, Profile)[0];
        var link = new InProcessLink();
        pump.AttachLink(joiner, link);
        WaitIdle(harness);
        var beforePing = Drain(link);
        pump.RequestPong(joiner, 7);
        WaitIdle(harness);
        var afterPing = Drain(link);

        Assert.Multiple(() =>
        {
            Assert.That(beforePing, Is.Empty, "nothing before the handshake is known to be done");
            Assert.That(afterPing, Has.Count.EqualTo(2));
            Assert.That(afterPing[0].Type, Is.EqualTo(MessageTypes.Pong), "the PONG first");
            Assert.That(IsKeepalive(afterPing[1]) && afterPing[1].Flags == TickFlags.Paused && afterPing[1].Tick == (uint)tick, Is.True,
                "then the held tick, PAUSED");
        });
    }

    /// <summary>
    /// AC 2.3, at the production interval: fifty sessions held for 1.5 s, pinging four times a second, each get <c>TICK(N, PAUSED)</c> within 600 ms of the
    /// hold and at least one every 600 ms after; none is closed by the ticks that run after the resume. (The engine half — a real runtime held 10 s, its policy clock frozen — needs the runtime's
    /// <c>Pause</c>; the clock's side is <c>TickControlFrameTests.AHoldAdvancesThePolicyClockByAtMostOnePeriod</c>.)
    /// </summary>
    [Test]
    [Category("Sensitive")]
    [VerifiesRule("SUB-41")]
    public void FiftyHeldSessionsAreToldWithinSixHundredMillisecondsAndEverySixHundredAfter()
    {
        const int Count = 50;
        using var harness = Create();
        long tick = 0;
        var (sessions, links) = OpenLinked(harness, Count, ref tick);
        foreach (var link in links)
        {
            Drain(link);
        }

        var pump = harness.Subscriptions.SendPump;
        var arrivals = new List<long>[Count];
        for (var i = 0; i < Count; i++)
        {
            arrivals[i] = [];
        }

        ISubscriptionsHost host = harness.Subscriptions;
        var holdAt = Stopwatch.GetTimestamp();
        harness.Subscriptions.NotifyHoldChanged(held: true, tick);
        var end = holdAt + (long)(1.5 * Stopwatch.Frequency);
        var nextPing = holdAt + (Stopwatch.Frequency / 4);
        while (Stopwatch.GetTimestamp() < end)
        {
            if (Stopwatch.GetTimestamp() >= nextPing)
            {
                // A PING as the connection handles one: the heard-from mark (stamped with the frozen policy clock) and the PONG request.
                for (var i = 0; i < Count; i++)
                {
                    host.NoteSessionPing(sessions[i], (uint)tick);
                    pump.RequestPong(sessions[i], 1);
                }

                nextPing += Stopwatch.Frequency / 4;
            }

            for (var i = 0; i < Count; i++)
            {
                while (links[i].TryTake(out var message, 0))
                {
                    if (message[0] == MessageTypes.Tick && message.Length == 6 && (TickFlags)message[5] == TickFlags.Paused)
                    {
                        arrivals[i].Add(Stopwatch.GetTimestamp());
                    }
                }
            }

            Thread.Yield();
        }

        // The resume, and ticks after it: the first one charged the 1.5 s hold. Neither the silence sweep nor the skip policy may close a session that kept
        // pinging through it — the claim "none closed" is only meaningful once a tick has run to judge it.
        harness.Subscriptions.NotifyHoldChanged(held: false, 0);
        harness.HoldBeforeNextUs = (long)(1.5 * 1_000_000);
        for (var i = 0; i < 3; i++)
        {
            Tick(harness, ref tick);
            WaitIdle(harness);
        }

        var limit = (long)(0.6 * Stopwatch.Frequency);
        Assert.Multiple(() =>
        {
            for (var i = 0; i < Count; i++)
            {
                Assert.That(arrivals[i], Is.Not.Empty, $"session {i} was told");
                if (arrivals[i].Count == 0)
                {
                    continue;
                }

                Assert.That(arrivals[i][0] - holdAt, Is.LessThan(limit), $"session {i} told within 600 ms of the hold");
                for (var k = 1; k < arrivals[i].Count; k++)
                {
                    Assert.That(arrivals[i][k] - arrivals[i][k - 1], Is.LessThan(limit), $"session {i}: a PAUSED keepalive every 600 ms");
                }

                Assert.That(end - arrivals[i][^1], Is.LessThan(limit), $"session {i}: still told at the end");
                Assert.That(harness.Sessions.Row(sessions[i]).PendingClose, Is.Zero, $"session {i} not closed by the ticks after the hold");
            }
        });
    }

    /// <summary>
    /// Review 1: concurrent hold notifications cannot pair one call's held tick with another's generation — the hold and its generation are one word, so
    /// every call is one generation, and the word ends holding the tick of whichever call published last.
    /// </summary>
    [Test]
    public void ConcurrentHoldNotificationsEachPublishOneConsistentWord()
    {
        using var harness = Create();
        var pump = harness.Subscriptions.SendPump;
        const int Threads = 4;
        const int Calls = 2_000;
        var before = pump.HoldForTest.Generation;
        using var start = new ManualResetEventSlim(false);
        var threads = new Thread[Threads];
        for (var t = 0; t < Threads; t++)
        {
            var id = t;
            threads[t] = new Thread(() =>
            {
                start.Wait();
                for (var i = 0; i < Calls; i++)
                {
                    pump.NotifyHoldChanged(held: true, (id * 1_000_000L) + i);
                }
            }) { IsBackground = true };
            threads[t].Start();
        }

        start.Set();
        foreach (var thread in threads)
        {
            thread.Join();
        }

        var (generation, holdTick) = pump.HoldForTest;
        Assert.Multiple(() =>
        {
            Assert.That(generation - before, Is.EqualTo(Threads * Calls), "every call is exactly one generation");
            Assert.That((holdTick - 1) % 1_000_000, Is.EqualTo(Calls - 1), "the held tick is some thread's last one, whole");
        });
    }

    /// <summary>
    /// Review 3: a hold notification older than a frame the link was already sent — a Resume that landed between the engine's look at its state and its
    /// notification, the next tick's frame already out — sends no PAUSED keepalive, on the transition or after it: it would re-pause a running client.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-41")]
    public void AHoldOlderThanAFrameAlreadySentIsNeverToldAsPaused()
    {
        using var harness = Create();
        long tick = 0;
        var (sessions, links) = OpenLinked(harness, 1, ref tick);
        var pump = harness.Subscriptions.SendPump;
        Drain(links[0]);

        // Frame T+1 goes out (something moved), then the stale notification of a hold after T arrives.
        using (var tx = harness.Engine.CreateQuickTransaction())
        {
            var bounds = new ProjBounds { Bounds = new AABB2F { MinX = 500f, MinY = 0f, MaxX = 500f, MaxY = 0f }, Speed = 1f };
            tx.Spawn<ProjCreature>(ProjCreature.Bounds.Set(in bounds));
            tx.Commit();
        }

        Tick(harness, ref tick);
        WaitIdle(harness);
        var sent = Drain(links[0]);
        harness.Subscriptions.NotifyHoldChanged(held: true, tick - 1);
        WaitIdle(harness);
        var onTransition = Drain(links[0]);
        pump.SetKeepaliveInterval(TimeSpan.FromMilliseconds(5), pingHz: 0);
        Elapse(10);
        pump.RequestPong(sessions[0], 1);
        WaitIdle(harness);
        var later = Drain(links[0]);

        Assert.Multiple(() =>
        {
            Assert.That(sent.Exists(m => m.Type == MessageTypes.Tick && m.Tick == (uint)tick), Is.True, "the premise: frame T+1 was sent");
            Assert.That(onTransition.FindAll(m => (m.Flags & TickFlags.Paused) != 0), Is.Empty, "no PAUSED keepalive on the stale transition");
            Assert.That(later.FindAll(m => (m.Flags & TickFlags.Paused) != 0), Is.Empty, "nor on the PING wake after it");
        });
    }
}
