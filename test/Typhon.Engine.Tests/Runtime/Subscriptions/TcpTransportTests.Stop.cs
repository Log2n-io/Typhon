using NUnit.Framework;
using System;
using System.Threading;
using System.Threading.Tasks;
using Typhon.Protocol;

namespace Typhon.Engine.Tests.Runtime.Subscriptions;

/// <summary>
/// #1761 / #1762 — <see cref="TcpSubscriptionTransport.StopAsync"/> is one shutdown that every caller shares, and it completes only once every receive loop
/// has exited and every link is gone (SUB-42).
/// </summary>
/// <remarks>
/// Every case parks the connection inside <see cref="ISubscriptionConnection.OnMessage"/> behind a gate, which is the one state the old drain got wrong: it
/// awaited each link's close notification, delivered from the teardown thread while the receive loop was still in the engine's callback.
/// </remarks>
partial class TcpTransportTests
{
    /// <summary>What SUB-42's verifier says when a stop completes with a receive loop still running; the mutant must produce exactly this.</summary>
    private const string StopBeforeDrainMarker = "StopAsync completed while a receive loop was still inside OnMessage";

    /// <summary>
    /// A stop does not complete while <see cref="ISubscriptionConnection.OnMessage"/> runs; the connection is told nothing until that call returns; and when
    /// the stop completes the link is out of <see cref="TcpSubscriptionTransport.ConnectionCount"/>.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-42")]
    public void AStopCompletesOnlyAfterTheReceiveLoopExitedAndTheLinkIsRemoved() => AssertStopDrainsReceiveLoops(skipDrain: false);

    /// <summary>The same scenario with the stop completing after its sweep, without waiting for the serves: the verifier above must reject it.</summary>
    [Test]
    [RuleMutant("SUB-42")]
    public void AStopThatDoesNotWaitForItsServesIsDetected() =>
        RuleMutants.AssertDetects("SUB-42", StopBeforeDrainMarker, () => AssertStopDrainsReceiveLoops(skipDrain: true));

    /// <summary>
    /// #1761: a second, overlapping <see cref="TcpSubscriptionTransport.StopAsync"/> returns the first call's task, so neither caller continues its teardown
    /// while the drain is still running; a call after it finished is already complete.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-42")]
    public void OverlappingStopsShareOneCompletion()
    {
        var (transport, connection) = ParkAConnectionInOnMessage();

        Task first;
        Task second;
        try
        {
            first = transport.StopAsync().AsTask();
            second = transport.StopAsync().AsTask();

            Assert.Multiple(() =>
            {
                Assert.That(second.IsCompleted, Is.False, "the second stop returned while the first was still draining");
                Assert.That(second, Is.SameAs(first), "overlapping stops must share one completion");
                Assert.That(first.IsCompleted, Is.False, StopBeforeDrainMarker);
            });
        }
        finally
        {
            connection.Release();
        }

        Assert.That(first.Wait(TimeoutMs), Is.True, "the stop did not drain once OnMessage returned");
        Assert.Multiple(() =>
        {
            Assert.That(transport.StopAsync().IsCompletedSuccessfully, Is.True, "a stop after the drain is already complete");
            Assert.That(transport.ConnectionCount, Is.Zero);
            Assert.That(connection.Closes, Is.EqualTo(1));
        });
    }

    /// <summary>A transport stopped before it started refuses to start: binding then would open a listener whose stop has already completed.</summary>
    [Test]
    public void AStoppedTransportRefusesToStart()
    {
        var transport = new TcpSubscriptionTransport();
        Assert.That(transport.StopAsync().AsTask().Wait(TimeoutMs), Is.True);

        Assert.Throws<InvalidOperationException>(() => transport.Start(new RecordingAcceptor()));
        Assert.That(transport.BoundEndPoint, Is.Null, "nothing was bound");
    }

    private void AssertStopDrainsReceiveLoops(bool skipDrain)
    {
        var (transport, connection) = ParkAConnectionInOnMessage();
        transport.SkipDrainForTest = skipDrain;

        Task stop;
        try
        {
            stop = transport.StopAsync().AsTask();

            // The teardown runs while OnMessage is parked: the client sees the FIN, so the socket side of the close has happened and only the receive loop
            // is left. The old drain completed right here.
            Assert.That(connection.Client.ReadWhatever(), Is.Empty, "the client sees a FIN, not bytes");
            Assert.That(stop.Wait(50), Is.False, StopBeforeDrainMarker);
            Assert.Multiple(() =>
            {
                Assert.That(connection.Closes, Is.Zero, "OnClosed was delivered while OnMessage was still running: one connection called from two threads");
                Assert.That(transport.ConnectionCount, Is.EqualTo(1), "the link left ConnectionCount while its receive loop was still running");
            });
        }
        finally
        {
            connection.Release();
        }

        Assert.That(stop.Wait(TimeoutMs), Is.True, "the stop did not drain once OnMessage returned");
        Assert.Multiple(() =>
        {
            Assert.That(connection.MessageReturned, Is.True);
            Assert.That(connection.Closes, Is.EqualTo(1), "exactly one OnClosed");
            Assert.That(connection.CloseCode, Is.EqualTo(CloseCodes.GoingAway));
            Assert.That(connection.ClosesDuringMessage, Is.Zero, "OnClosed overlapped OnMessage");
            Assert.That(transport.ConnectionCount, Is.Zero, "the stop completed with a link still counted");
        });
    }

    /// <summary>Starts the fixture's transport, connects one client and parks its connection inside its first <c>OnMessage</c>.</summary>
    /// <returns>The transport, and the parked connection with its client.</returns>
    private (TcpSubscriptionTransport Transport, GatedConnection Connection) ParkAConnectionInOnMessage()
    {
        var acceptor = new GatedAcceptor();
        var endpoint = StartTransport(acceptor);

        var client = Connect(endpoint);
        client.Send(ProtocolConstants.TcpPreamble);
        Assert.That(client.ReadExactly(4), Is.EqualTo(ProtocolConstants.TcpPreamble.ToArray()), "the server's preamble");
        client.SendFramed([1, 2, 3]);

        Assert.That(acceptor.Entered.Wait(TimeoutMs), Is.True, "the connection never entered OnMessage");
        var connection = acceptor.Connection;
        connection.Client = client;
        return (_transport, connection);
    }

    /// <summary>Adopts one connection whose <c>OnMessage</c> parks behind a gate.</summary>
    private sealed class GatedAcceptor : ISubscriptionAcceptor
    {
        public ManualResetEventSlim Entered { get; } = new(false);

        public GatedConnection Connection { get; private set; }

        public ISubscriptionConnection Accept(ISubscriptionLink link, in LinkInfo info)
        {
            var connection = new GatedConnection(Entered);
            Connection = connection;
            return connection;
        }
    }

    /// <summary>A connection that holds its first message until released, and records any close that arrives while it does.</summary>
    private sealed class GatedConnection(ManualResetEventSlim entered) : ISubscriptionConnection
    {
        private readonly ManualResetEventSlim _release = new(false);
        private int _inMessage;
        private int _closes;
        private int _closesDuringMessage;
        private int _returned;

        public TestClient Client { get; set; }

        public int Closes => Volatile.Read(ref _closes);

        public int ClosesDuringMessage => Volatile.Read(ref _closesDuringMessage);

        public bool MessageReturned => Volatile.Read(ref _returned) != 0;

        public ushort CloseCode { get; private set; }

        public void Release() => _release.Set();

        public void OnMessage(ReadOnlySpan<byte> message)
        {
            Volatile.Write(ref _inMessage, 1);
            entered.Set();

            // Bounded, so a broken drain fails the test instead of hanging it.
            _release.Wait(TimeoutMs);

            Volatile.Write(ref _inMessage, 0);
            Volatile.Write(ref _returned, 1);
        }

        public void OnClosed(ushort code, Exception error)
        {
            if (Volatile.Read(ref _inMessage) != 0)
            {
                Interlocked.Increment(ref _closesDuringMessage);
            }

            if (Interlocked.Increment(ref _closes) == 1)
            {
                CloseCode = code;
            }
        }
    }
}
