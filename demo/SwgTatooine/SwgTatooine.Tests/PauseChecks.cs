using System;
using System.Collections.Generic;
using System.Diagnostics;
using NUnit.Framework;
using SwgTatooine.Server;
using Typhon.Engine;
using Typhon.Protocol;

namespace SwgTatooine.Tests;

/// <summary>
/// An operator can pause, resume, step and scale the world's clock (<see cref="TickControl"/> off the tick, #1710), the engine really
/// holds while paused, and no one else can do any of it.
/// </summary>
/// <remarks>
/// <para>
/// <b>A pause is the engine's hold, not a gate in the simulation's systems.</b> No tick runs, so nothing moves and the tick number stands still; the session
/// stays alive on header-only keepalives flagged <c>PAUSED</c>, and the resume reaches the runtime because the command is handled on the receive thread,
/// never by a tick. The deadlock the old system gate risked — the command that resumes drained by a system that no longer runs — cannot be built.
/// </para>
/// <para>
/// The movement net is over <b>creatures and players</b> (<see cref="Positions"/>). With no tick running, every archetype is held alike, so the net no
/// longer has to be per-system: it proves the world was running before and runs again after.
/// </para>
/// </remarks>
[Category("Integration")]
[TestFixture]
[NonParallelizable]
internal sealed class PauseChecks : ServedChecks
{
    private SimConfig Config()
    {
        var config = Worlds.Served(Dir);
        config.WorkerCount = 1;
        return config;
    }

    private static RecordValues Control(byte action, int ticks = 0, double scale = 1d) => new()
    {
        ["action"] = FieldValue.Of(action),
        ["ticks"] = FieldValue.Of(ticks),
        ["scale"] = FieldValue.Of(scale),
    };

    /// <summary>Every creature's and player's position, by entity, so two snapshots can be compared.</summary>
    private static Dictionary<EntityId, (float X, float Z)> Positions(TatooineSim sim)
    {
        var rows = new Dictionary<EntityId, (float, float)>();
        foreach (var row in Causality.Creatures(sim))
        {
            rows[row.Id] = (row.X, row.Z);
        }

        using var tx = sim.Dbe.CreateQuickTransaction();
        foreach (var id in sim.Index.Players)
        {
            var place = tx.Open(id).Read(Player.Bounds);
            rows[id] = (place.X, place.Z);
        }

        return rows;
    }

    private static int Moved(Dictionary<EntityId, (float X, float Z)> before, Dictionary<EntityId, (float X, float Z)> after)
    {
        var moved = 0;
        foreach (var (id, a) in before)
        {
            if (after.TryGetValue(id, out var b) && MathF.Sqrt(((b.X - a.X) * (b.X - a.X)) + ((b.Z - a.Z) * (b.Z - a.Z))) > 0.01f)
            {
                moved++;
            }
        }

        return moved;
    }

    /// <summary>
    /// Keeps the clients alive for a wall-clock window of <paramref name="ticks"/> tick periods: what a held runtime must sit still through. A wait for a
    /// condition cannot express "nothing happens", so this one is timed.
    /// </summary>
    private void HoldFor(int ticks)
    {
        var window = Stopwatch.StartNew();
        var periodMs = 1000d / Worlds.ServedHz;
        SessionHarness.Until(() => window.Elapsed.TotalMilliseconds >= ticks * periodMs, $"a window of {ticks} tick periods");
    }

    /// <summary>Whether the link received a <c>TICK</c> flagged <c>PAUSED</c> at or after message <paramref name="from"/>.</summary>
    private static bool PausedTickSince(FakeLink link, int from)
    {
        var sent = link.Sent;
        for (var i = from; i < sent.Length; i++)
        {
            if (sent[i].Length >= 6 && sent[i][0] == MessageTypes.Tick && (((TickFlags)sent[i][5]) & TickFlags.Paused) != 0)
            {
                return true;
            }
        }

        return false;
    }

    private (TatooineSim Sim, FakeLink Operator) StartWithOperator()
    {
        var sim = new TatooineSim(Config());
        sim.Initialize();
        Harness = new SessionHarness(sim);
        var op = Harness.ConnectOperator();
        SessionHarness.Until(() => op.Received(MessageTypes.Welcome), "WELCOME");
        Harness.Ticks(10);
        return (sim, op);
    }

    private static void PauseAndWait(TatooineSim sim, FakeLink op)
    {
        op.SendCommand("TickControl", Control(TickControl.ActionPause));
        SessionHarness.Until(() => sim.Runtime.RunState == RunState.Paused, "the runtime to hold");
    }

    [Test]
    [Category("Integration")]
    public void APausedWorldRunsNoTick_AndAResumedOneMovesAgain()
    {
        var (sim, op) = StartWithOperator();
        using var _ = sim;

        // Running: something must move, or the rest of this proves nothing.
        var a = Positions(sim);
        Harness.Ticks(10);
        var b = Positions(sim);
        Assert.That(Moved(a, b), Is.GreaterThan(0), "nothing moved in a running world, so this cannot tell a pause from a calm");

        PauseAndWait(sim, op);
        var heldAt = sim.Runtime.CurrentTickNumber;
        var c = Positions(sim);
        HoldFor(10);
        Assert.Multiple(() =>
        {
            Assert.That(sim.Runtime.CurrentTickNumber, Is.EqualTo(heldAt), "a tick ran while the world was paused");
            Assert.That(Moved(c, Positions(sim)), Is.Zero, "an entity moved while the world was paused");
        });

        // The resume is handled off the tick, so a held runtime hears it.
        op.SendCommand("TickControl", Control(TickControl.ActionResume));
        SessionHarness.Until(() => sim.Runtime.RunState == RunState.Running, "the runtime to resume");
        Harness.Ticks(20);
        Assert.That(Moved(c, Positions(sim)), Is.GreaterThan(0), "the world did not restart after a resume");
    }

    [Test]
    [Category("Integration")]
    public void APausedServerKeepsTalkingToItsClients()
    {
        var (sim, op) = StartWithOperator();
        using var _ = sim;
        var watcher = Harness.Connect(TatooineReplication.GodKind);
        SessionHarness.Until(() => watcher.Received(MessageTypes.Welcome), "WELCOME");
        Harness.Ticks(5);

        var from = watcher.Sent.Length;
        PauseAndWait(sim, op);

        // Told, and kept alive: the frame before the hold or a keepalive carries PAUSED, and the session is not closed for silence through the hold.
        SessionHarness.Until(() => PausedTickSince(watcher, from), "a TICK flagged PAUSED");
        HoldFor(20);
        Assert.That(watcher.Closed, Is.Null, "a session was closed while the world was paused");
    }

    [Test]
    [Category("Integration")]
    public void AStepRunsExactlyTheTicksAsked_ThenHolds()
    {
        var (sim, op) = StartWithOperator();
        using var _ = sim;
        PauseAndWait(sim, op);
        var heldAt = sim.Runtime.CurrentTickNumber;

        op.SendCommand("TickControl", Control(TickControl.ActionStep, ticks: 5));
        SessionHarness.Until(
            () => sim.Runtime.CurrentTickNumber == heldAt + 5 && sim.Runtime.RunState == RunState.Paused, "five stepped ticks, then the hold");
        HoldFor(10);
        Assert.That(sim.Runtime.CurrentTickNumber, Is.EqualTo(heldAt + 5), "the runtime ran on past its step");
    }

    [Test]
    [Category("Integration")]
    public void AnOperatorSetsTheTimeScale_WithinTheDemosRange()
    {
        var (sim, op) = StartWithOperator();
        using var _ = sim;

        op.SendCommand("TickControl", Control(TickControl.ActionScale, scale: 0.25));
        SessionHarness.Until(() => sim.Runtime.TimeScale == 0.25, "the time scale to be applied");

        // Out of range: refused by the pre-check, before the handler, so the scale stands.
        op.SendCommand("TickControl", Control(TickControl.ActionScale, scale: 100));
        op.SendCommand("TickControl", Control(TickControl.ActionScale, scale: 1));
        SessionHarness.Until(() => sim.Runtime.TimeScale == 1d, "the in-range scale after the refused one");
        Assert.That(sim.Runtime.RunState, Is.EqualTo(RunState.Running));
    }

    [Test]
    [Category("Integration")]
    public void NeitherAPlayerNorARemoteGodCameraMayStopTheWorld()
    {
        using var sim = new TatooineSim(Config());
        sim.Initialize();
        Harness = new SessionHarness(sim);
        var player = Harness.Connect(TatooineReplication.PlayerKind);
        var remoteGod = Harness.Connect(TatooineReplication.GodKind);
        SessionHarness.Until(() => player.Received(MessageTypes.Welcome) && remoteGod.Received(MessageTypes.Welcome), "WELCOME");
        Harness.Ticks(10);

        player.SendCommand("TickControl", Control(TickControl.ActionPause));
        remoteGod.SendCommand("TickControl", Control(TickControl.ActionPause));

        // Roles(Operator): the engine refuses both on the transport thread, before the handler. Harness.Ticks would fail on a held runtime.
        Harness.Ticks(20);
        Assert.That(sim.Runtime.RunState, Is.EqualTo(RunState.Running), "a player or a remote spectator stopped the world for every other client");
    }
}
