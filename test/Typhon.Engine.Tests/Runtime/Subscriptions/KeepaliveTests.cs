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
        pump.SetKeepaliveInterval(TimeSpan.FromMilliseconds(20), pingHz: 0);

        // A PING before the interval has passed: its PONG and nothing else.
        pump.RequestPong(sessions[0], 1);
        WaitIdle(harness);
        var early = Drain(links[0]);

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
}
