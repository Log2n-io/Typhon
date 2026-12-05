using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;
using System;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Typhon.Engine;
using Typhon.Engine.Tests;
using Typhon.Protocol;

namespace Typhon.Subscriptions.AspNetCore.Tests;

/// <summary>
/// #1761 / #1762 for the WebSocket transport: <see cref="WebSocketSubscriptionTransport.StopAsync"/> is one shutdown every caller shares, and it completes
/// only once every connection's receive loop has exited and reported its close (SUB-42).
/// </summary>
/// <remarks>
/// The connection parks inside <see cref="ISubscriptionConnection.OnMessage"/> behind a gate: the state the old stop ignored, since it only flipped a flag
/// and left the connections to Kestrel.
/// </remarks>
[TestFixture]
public class WebSocketStopTests
{
    private const int TimeoutMs = 5000;

    /// <summary>What SUB-42's verifier says when a stop completes with a receive loop still running; the mutant must produce exactly this.</summary>
    private const string StopBeforeDrainMarker = "StopAsync completed while a receive loop was still inside OnMessage";

    /// <summary>
    /// A stop closes the live connection with 1001 but does not complete while its <c>OnMessage</c> runs; the close is reported once, from the loop, after
    /// that call returned; and the stop's completion is shared by every caller.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-42")]
    public Task AStopClosesEveryConnectionAndWaitsForItsReceiveLoop() => AssertStopDrainsReceiveLoopsAsync(skipDrain: false);

    /// <summary>The same scenario with the stop completing after its sweep: the verifier above must reject it.</summary>
    [Test]
    [RuleMutant("SUB-42")]
    public void AStopThatDoesNotWaitForItsReceiveLoopsIsDetected() =>
        RuleMutants.AssertDetects("SUB-42", StopBeforeDrainMarker, () => AssertStopDrainsReceiveLoopsAsync(skipDrain: true).GetAwaiter().GetResult());

    /// <summary>
    /// A connection that registers once a stop has begun — an upgrade completing during the stop — is refused, and does not hold the stop open once released.
    /// </summary>
    [Test]
    [VerifiesRule("SUB-42")]
    public void AnUpgradeArrivingDuringAStopIsRefused()
    {
        var transport = new WebSocketSubscriptionTransport();
        transport.Start(new GatedAcceptor());

        var stop = transport.StopAsync().AsTask();
        Assert.That(stop.Wait(TimeoutMs), Is.True, "a stop with nothing connected completes at once");

        using var socket = WebSocket.CreateFromStream(Stream.Null, new WebSocketCreationOptions { IsServer = true });
        var link = new WebSocketLink(socket);
        Assert.Multiple(() =>
        {
            Assert.That(transport.TryRegister(link), Is.False, "a connection registered after the stop began must not reach the acceptor");
            Assert.That(transport.Acceptor, Is.Null);
        });

        transport.Unregister(link);
        link.Dispose();
        Assert.That(transport.ConnectionCount, Is.Zero);
    }

    private static async Task AssertStopDrainsReceiveLoopsAsync(bool skipDrain)
    {
        var acceptor = new GatedAcceptor();
        using var host = await StartAsync(acceptor).ConfigureAwait(false);
        var transport = host.Services.GetRequiredService<WebSocketSubscriptionTransport>();
        transport.SkipDrainForTest = skipDrain;

        var client = host.GetTestServer().CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers["Sec-WebSocket-Protocol"] = ProtocolConstants.WebSocketSubprotocol;
        using var socket = await client.ConnectAsync(new Uri("http://localhost/ws"), CancellationToken.None).ConfigureAwait(false);
        await socket.SendAsync(new byte[] { MessageTypes.Hello }, WebSocketMessageType.Binary, true, CancellationToken.None).ConfigureAwait(false);

        Assert.That(acceptor.Entered.Wait(TimeoutMs), Is.True, "the connection never entered OnMessage");
        var connection = acceptor.Connection;

        Task stop;
        try
        {
            stop = transport.StopAsync().AsTask();
            var second = transport.StopAsync().AsTask();

            Assert.That(second, Is.SameAs(stop), "overlapping stops must share one completion");
            Assert.That(stop.Wait(50), Is.False, StopBeforeDrainMarker);
            Assert.Multiple(() =>
            {
                Assert.That(connection.Closes, Is.Zero, "OnClosed was delivered while OnMessage was still running: one connection called from two threads");
                Assert.That(transport.ConnectionCount, Is.EqualTo(1), "the connection left the transport while its receive loop was still running");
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
            Assert.That(transport.ConnectionCount, Is.Zero, "the stop completed with a connection still tracked");
            Assert.That(transport.StopAsync().IsCompletedSuccessfully, Is.True, "a stop after the drain is already complete");
        });
    }

    private static async Task<IHost> StartAsync(GatedAcceptor acceptor)
    {
        var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddTyphonSubscriptions(o => o.AllowAnyOrigin());
                    services.AddRouting();
                })
                .Configure(app =>
                {
                    app.UseWebSockets();
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapTyphonSubscriptions("/ws"));
                }))
            .StartAsync()
            .ConfigureAwait(false);

        host.Services.GetRequiredService<WebSocketSubscriptionTransport>().Start(acceptor);
        return host;
    }

    /// <summary>Adopts every connection with one whose first <c>OnMessage</c> parks behind a gate.</summary>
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

    /// <summary>A connection that holds its message until released, and records any close that arrives while it does.</summary>
    private sealed class GatedConnection(ManualResetEventSlim entered) : ISubscriptionConnection
    {
        private readonly ManualResetEventSlim _release = new(false);
        private int _inMessage;
        private int _closes;
        private int _closesDuringMessage;
        private int _returned;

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
