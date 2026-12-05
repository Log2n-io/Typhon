using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Typhon.Engine;
using Typhon.Protocol;

namespace Typhon.Subscriptions.AspNetCore;

/// <summary>
/// The transport an ASP.NET Core host registers: it owns no listener of its own, because Kestrel is the listener.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a transport at all, when the host already listens.</b> <see cref="ISubscriptionTransport"/> is how the engine hands out its acceptor, and the
/// acceptor is what turns a link into a session. The endpoint needs it on every upgrade, so something has to hold it between <c>Start</c> and the first
/// request — and holding it here, behind the same interface the TCP transport implements, keeps the engine's side of the seam identical for both.
/// </para>
/// <para>
/// <b>Started once, by the host, after <c>TyphonRuntime.Start()</c>.</b> An endpoint mapped before that answers 503: the catalog a client negotiates against
/// does not exist yet, so accepting would mean admitting a session the runtime cannot describe.
/// </para>
/// <para>
/// <b>It tracks every upgraded connection</b>, from the moment its link exists until the endpoint has finished with it, so <see cref="StopAsync"/> can close
/// them and wait for their receive loops (#1762) instead of leaving the drain to Kestrel, which the engine cannot see.
/// </para>
/// </remarks>
public sealed class WebSocketSubscriptionTransport : ISubscriptionTransport
{
    private readonly ConcurrentDictionary<WebSocketLink, byte> _links = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ISubscriptionAcceptor _acceptor;
    private Task _stop;
    private int _stopped;

    // The transport's own hold plus one per tracked connection: zero only once a stop has released its hold and every connection has finished.
    private int _serving = 1;
    private int _connections;

    /// <summary>The acceptor the runtime handed over, or <see langword="null"/> before it started.</summary>
    public ISubscriptionAcceptor Acceptor => Volatile.Read(ref _acceptor);

    /// <summary>Whether the host has stopped this transport, after which no upgrade is accepted.</summary>
    public bool IsStopped => Volatile.Read(ref _stopped) != 0;

    /// <summary>How many upgraded connections are being served right now, the ones not yet handed to the acceptor included.</summary>
    public int ConnectionCount => Volatile.Read(ref _connections);

    /// <summary>SUB-42's mutant: a stop completes after closing every link, without waiting for the receive loops to end.</summary>
    internal bool SkipDrainForTest { get; set; }

    /// <summary>Test seam: runs on the request's thread after the upgrade, just before the connection registers.</summary>
    internal Action BeforeRegisterForTest { get; set; }

    /// <inheritdoc />
    public void Start(ISubscriptionAcceptor acceptor)
    {
        ArgumentNullException.ThrowIfNull(acceptor);

        // Release: an endpoint on another thread reads this without a lock, and it must see a fully constructed acceptor or none.
        Volatile.Write(ref _acceptor, acceptor);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// <b>One shutdown, however many callers (#1761):</b> every call returns the same task.
    /// </para>
    /// <para>
    /// <b>It completes after every connection has finished (#1762):</b> each live link is closed with <see cref="CloseCodes.GoingAway"/>, its receive loop
    /// exits and delivers <see cref="ISubscriptionConnection.OnClosed"/> from its own finally, and the endpoint removes it — only then does the task complete.
    /// An upgrade that arrives once the stop has begun is closed without reaching the acceptor.
    /// </para>
    /// </remarks>
    public ValueTask StopAsync()
    {
        var stop = Volatile.Read(ref _stop);
        if (stop == null)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stop = Interlocked.CompareExchange(ref _stop, completion.Task, null);
            if (stop == null)
            {
                stop = completion.Task;
                _ = RunStopAsync(completion);
            }
        }

        return new ValueTask(stop);
    }

    /// <summary>
    /// Tracks a freshly upgraded connection. <see langword="false"/> once a stop has begun: the caller closes the link without handing it to the acceptor.
    /// </summary>
    /// <param name="link">The connection's link.</param>
    /// <returns>Whether the connection may be served. Either way the caller must call <see cref="Unregister"/> when it has finished with the link.</returns>
    internal bool TryRegister(WebSocketLink link)
    {
        _links[link] = 0;
        Interlocked.Increment(ref _connections);

        // Full fence, paired with the one StopCoreAsync's exchange makes: either the stop's sweep sees this link and counts it, or this sees the stop.
        Interlocked.Increment(ref _serving);
        return Volatile.Read(ref _stopped) == 0;
    }

    /// <summary>Forgets a connection the endpoint has finished with: its receive loop has exited and its close was reported.</summary>
    /// <param name="link">The link passed to <see cref="TryRegister"/>.</param>
    internal void Unregister(WebSocketLink link)
    {
        if (_links.TryRemove(link, out _))
        {
            Interlocked.Decrement(ref _connections);
        }

        ReleaseServing();
    }

    private async Task RunStopAsync(TaskCompletionSource completion)
    {
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception e)
        {
            completion.TrySetException(e);
        }
    }

    private async Task StopCoreAsync()
    {
        Interlocked.Exchange(ref _stopped, 1);
        Volatile.Write(ref _acceptor, null);

        // Each link's close cancels its receive loop, which reports OnClosed from its finally — never from this thread, so a connection still inside
        // OnMessage is not called from two threads at once.
        foreach (var pair in _links)
        {
            pair.Key.Close(CloseCodes.GoingAway, "server stopping");
        }

        ReleaseServing();

        if (SkipDrainForTest)
        {
            return;
        }

        await _drained.Task.ConfigureAwait(false);
    }

    private void ReleaseServing()
    {
        if (Interlocked.Decrement(ref _serving) == 0)
        {
            _drained.TrySetResult();
        }
    }
}
