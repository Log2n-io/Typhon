using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Typhon.Protocol;

namespace Typhon.Engine.Tests.Runtime.Subscriptions;

/// <summary>
/// An <see cref="ISubscriptionLink"/> over a queue: the transport every later slice and the differential oracle drive the engine with.
/// </summary>
/// <remarks>
/// <para>
/// <b>It is a product seam, not scaffolding.</b> <c>design/Subscriptions/04-transport.md § 2</c> already specifies in-process links — an embedded application,
/// a test, or the oracle implements <see cref="ISubscriptionLink"/> over a queue and receives real frames, and nothing in the engine distinguishes it from a
/// remote session. That is why this fake has no shortcuts into the engine: it sees exactly the bytes a socket would.
/// </para>
/// <para>
/// <b>It copies on send, deliberately.</b> The engine hands out native memory it recycles the moment the returned task completes, so a link that stored the
/// <see cref="ReadOnlyMemory{T}"/> would be reading freed memory by the time a test looked at it — which is the bug this fake most needs to not hide.
/// </para>
/// <para>
/// <b>Delay and throttling are what make backpressure testable.</b> <see cref="Delay"/> models a fat link (AC-16's 200 ms-RTT god client, which must never be
/// degraded) and <see cref="BytesPerSecond"/> models a thin one (AC-16's 10 KB/s client, which must be closed 1013 within five seconds). Both leave the
/// message stream itself exact.
/// </para>
/// </remarks>
internal sealed class InProcessLink : ISubscriptionLink
{
    private readonly ConcurrentQueue<byte[]> _messages = new();
    private readonly SemaphoreSlim _arrived = new(0);
    private int _closes;
    private int _closeRecorded;
    private ushort _closeCode;
    private string _closeReason;
    private int _inFlight;
    private int _overlaps;
    private int _stalledSends;

    /// <summary>Non-null once <see cref="StallSends"/> is armed: every later send returns this task and completes only when the test faults it.</summary>
    private TaskCompletionSource _stall;

    /// <summary>How long every send waits before completing. Zero — the default — completes synchronously.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>A throughput ceiling in bytes per second, added to <see cref="Delay"/>. Zero — the default — is unthrottled.</summary>
    public int BytesPerSecond { get; set; }

    /// <summary>What a send should fail with, or <see langword="null"/> for a link that works.</summary>
    public Exception FailSendWith { get; set; }

    /// <summary>
    /// The connection to report the close to, as a real transport does.
    /// </summary>
    /// <remarks>
    /// Wired by the test after <see cref="ISubscriptionAcceptor.Accept"/> returns. A transport that never calls
    /// <see cref="ISubscriptionConnection.OnClosed"/> leaks a session slot for the life of the process, so the fake does call it — including for a close the
    /// engine itself asked for, which is the case a hand-written fake is most likely to skip.
    /// </remarks>
    public ISubscriptionConnection Connection { get; set; }

    /// <inheritdoc />
    public bool SupportsUnreliable => false;

    /// <summary>Whether the first close has been recorded — its code and reason are readable once this is true.</summary>
    /// <remarks>
    /// Reads <c>_closeRecorded</c> rather than <c>_closes</c>, and the difference is the whole point. The counter is bumped on ENTRY to <see cref="Close"/>,
    /// before the code and reason have been stored, so a reader that spun on it and then read <see cref="CloseCode"/> could legitimately see the default. The
    /// 2026-10-05 nightly read exactly that: close code 0 on two of six <c>ClientInputFuzzTests</c> seeds, 0 being a code no constant defines and nothing
    /// sends. The pump thread closes the link while the test thread waits, so a 4-vCPU runner is contention enough to land in a one-instruction window.
    /// </remarks>
    public bool IsClosed => Volatile.Read(ref _closeRecorded) != 0;

    /// <summary>How many times <see cref="Close"/> was called. More than one is a bug in the engine's close path, not in the link.</summary>
    /// <remarks>
    /// Counts every call, including the ones that return early, which is what makes it an engine-bug detector. It therefore moves BEFORE
    /// <see cref="IsClosed"/> does; spin on <see cref="IsClosed"/>, not on this, when the close's code is about to be read.
    /// </remarks>
    public int CloseCount => Volatile.Read(ref _closes);

    /// <summary>The code of the first close, or 0 before <see cref="IsClosed"/>.</summary>
    /// <remarks>
    /// Gated on <see cref="IsClosed"/> so the acquire load is part of reading the value, and a caller that reads this WITHOUT having spun on
    /// <see cref="IsClosed"/> first is still correctly ordered against the release store in <see cref="Close"/>.
    /// </remarks>
    public ushort CloseCode => IsClosed ? _closeCode : (ushort)0;

    /// <summary>The reason of the first close, or <see langword="null"/> before <see cref="IsClosed"/>.</summary>
    public string CloseReason => IsClosed ? _closeReason : null;

    /// <summary>Messages the engine tried to send after the link was closed. A real link would drop them too.</summary>
    public int DroppedAfterClose { get; private set; }

    /// <summary>How many messages are waiting to be read.</summary>
    public int PendingCount => _messages.Count;

    /// <summary>
    /// Sends that began while another was still in flight. <see cref="ISubscriptionLink"/> promises a link this never happens, so anything but zero is an
    /// engine bug a link written to the contract would suffer from.
    /// </summary>
    public int OverlappedSends => Volatile.Read(ref _overlaps);

    /// <summary>How many sends were parked by <see cref="StallSends"/>.</summary>
    public int StalledSends => Volatile.Read(ref _stalledSends);

    /// <summary>
    /// The message the last parked send was handed, kept as the memory itself rather than a copy — a parked send still owns it, so a test can check the
    /// engine left it alive (#1006). Readable once <see cref="WaitForStalledSend"/> has returned <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// Owned by the link only while the send is parked. After <see cref="FaultStalledSends"/> it is the engine's again, and reading it then is a check of
    /// what the engine did with it — released or not — never a read the link is entitled to.
    /// </remarks>
    public ReadOnlyMemory<byte> StalledMessage { get; private set; }

    /// <summary>
    /// Parks every later send until <see cref="FaultStalledSends"/>, ignoring the cancellation token.
    /// </summary>
    /// <remarks>
    /// <b>For #1006, and the ignored token is the point.</b> <see cref="Delay"/> parks on a <i>cancellable</i> <c>Task.Delay</c>, so shutdown's cancel releases
    /// the pump at once and it is never still inside a send when the quiesce deadline passes — which is why no fixture reached the hazard. A real transport
    /// parked in a socket write to a peer that has stopped reading does not observe cancellation either, and that is the case the bounded quiesce exists for.
    /// Arm this after the handshake: a link stalled from the start never delivers its own WELCOME.
    /// </remarks>
    public void StallSends() => Volatile.Write(ref _stall, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    /// <summary>Faults every parked send with a cancellation — the path the #1006 report captured, where the pump's catch calls <c>Complete</c>.</summary>
    public void FaultStalledSends() => Volatile.Read(ref _stall)?.TrySetCanceled();

    /// <summary>Waits until a send has actually been parked, so a test never tears down before the pump is inside one.</summary>
    public bool WaitForStalledSend(TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Volatile.Read(ref _stalledSends) == 0 && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(1);
        }

        return Volatile.Read(ref _stalledSends) > 0;
    }

    /// <inheritdoc />
    public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct)
    {
        if (FailSendWith != null)
        {
            return ValueTask.FromException(FailSendWith);
        }

        if (IsClosed)
        {
            DroppedAfterClose++;
            return ValueTask.CompletedTask;
        }

        var stall = Volatile.Read(ref _stall);
        if (stall != null)
        {
            // Before the in-flight bookkeeping: this send never completes, so counting it there would report an overlap that never happened. The message
            // is stored before the count, whose interlocked increment publishes it to a reader that saw the count move.
            StalledMessage = message;
            Interlocked.Increment(ref _stalledSends);
            return new ValueTask(stall.Task);
        }

        if (Interlocked.Increment(ref _inFlight) > 1)
        {
            Interlocked.Increment(ref _overlaps);
        }

        var copy = message.ToArray();
        var wait = Delay;
        if (BytesPerSecond > 0)
        {
            wait += TimeSpan.FromSeconds((double)copy.Length / BytesPerSecond);
        }

        if (wait <= TimeSpan.Zero)
        {
            Deliver(copy);
            Interlocked.Decrement(ref _inFlight);
            return ValueTask.CompletedTask;
        }

        return new ValueTask(SlowSendAsync(copy, wait, ct));
    }

    /// <inheritdoc />
    public bool TrySendUnreliable(ReadOnlySpan<byte> datagram) => false;

    /// <inheritdoc />
    public void Close(ushort code, string reason)
    {
        if (Interlocked.Increment(ref _closes) != 1)
        {
            return;
        }

        // Store the payload, THEN publish it. The release store is what makes the two plain writes above visible to any thread that observes
        // _closeRecorded, and nothing may observe the close before them: a reader seeing the close but not its code is the bug this ordering removes.
        _closeCode = code;
        _closeReason = reason;
        Volatile.Write(ref _closeRecorded, 1);
        Connection?.OnClosed(code, null);
    }

    /// <summary>Takes the next message the engine sent.</summary>
    /// <param name="message">The message's bytes.</param>
    /// <param name="timeoutMs">How long to wait for one.</param>
    /// <returns><see langword="false"/> when none arrived in time.</returns>
    public bool TryTake(out byte[] message, int timeoutMs = 2000)
    {
        if (_arrived.Wait(timeoutMs))
        {
            return _messages.TryDequeue(out message);
        }

        message = null;
        return false;
    }

    /// <summary>Takes the next message, failing the test when none arrives.</summary>
    /// <param name="timeoutMs">How long to wait.</param>
    /// <returns>The message.</returns>
    public byte[] Take(int timeoutMs = 2000)
        => TryTake(out var message, timeoutMs) ? message : throw new TimeoutException("the engine sent no message");

    /// <summary>The type byte of the next message, without consuming it.</summary>
    /// <param name="type">The type byte.</param>
    /// <returns><see langword="false"/> when nothing is queued.</returns>
    public bool TryPeekType(out byte type)
    {
        if (_messages.TryPeek(out var message) && message.Length > 0)
        {
            type = message[0];
            return true;
        }

        type = 0;
        return false;
    }

    private async Task SlowSendAsync(byte[] copy, TimeSpan wait, CancellationToken ct)
    {
        try
        {
            await Task.Delay(wait, ct).ConfigureAwait(false);
            Deliver(copy);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    private void Deliver(byte[] copy)
    {
        _messages.Enqueue(copy);
        _arrived.Release();
    }
}

/// <summary>
/// A stand-in for the replication runtime, holding what a connection reads from it and nothing else.
/// </summary>
/// <remarks>
/// <c>SubscriptionsRuntime</c> (P1-03) is what implements <see cref="ISubscriptionsHost"/> in production; this is the same surface with a catalog a test
/// chooses and a tick a test advances, so the handshake can be driven through every branch without a running engine.
/// </remarks>
internal sealed class FakeSubscriptionsHost : ISubscriptionsHost
{
    /// <inheritdoc />
    public SubscriptionsSessions Sessions { get; init; }

    /// <inheritdoc />
    public SessionTable SessionTable { get; init; }

    /// <inheritdoc />
    public byte[] CatalogJson { get; set; } = "{\"protocol\":{\"major\":2,\"minor\":0}}"u8.ToArray();

    /// <inheritdoc />
    public ulong CatalogHash { get; set; } = 0xD1CEF00DBAADF00DUL;

    /// <inheritdoc />
    public bool HasMetrics { get; set; } = true;

    /// <inheritdoc />
    public bool IsAccepting { get; set; } = true;

    /// <inheritdoc />
    public uint CurrentTick { get; set; } = 1234;

    /// <inheritdoc />
    public uint TickPeriodUs { get; set; } = 100_000;

    /// <inheritdoc />
    public uint MicrosecondsIntoTick { get; set; } = 99_999;

    /// <summary>How many <c>COMMANDS</c> messages reached ingress. P1-05 is what turns them into commands.</summary>
    public int CommandMessages { get; private set; }

    /// <inheritdoc />
    public void OnCommands(SessionId session, ReadOnlySpan<byte> message) => CommandMessages++;

    /// <summary>The link each session was bound to, and null once it was unbound — what a test asserts the send side would have found.</summary>
    public Dictionary<SessionId, ISubscriptionLink> BoundLinks { get; } = [];

    /// <summary>The newest applied tick each session reported, so a test can see the ping reach the send state's stand-in.</summary>
    public Dictionary<SessionId, uint> AppliedTicks { get; } = [];

    /// <summary>What the handshake granted each session, which is what decides whether its frames carry a <c>STATS</c> block.</summary>
    /// <remarks>
    /// Recorded rather than ignored: the grant is computed by the handshake — requested ∩ known ∩ authorized — and the only place a test can observe that
    /// intersection is where the connection reports it. A fake that swallowed it would let a capability negotiated wrongly go unnoticed here.
    /// </remarks>
    public Dictionary<SessionId, Capabilities> GrantedCaps { get; } = [];

    /// <inheritdoc />
    public void NoteCapsGranted(SessionId session, Capabilities caps) => GrantedCaps[session] = caps;

    /// <summary>The tick period each session's <c>WELCOME</c> carried, as the connection reported it.</summary>
    public Dictionary<SessionId, uint> WelcomePeriods { get; } = [];

    /// <inheritdoc />
    public void NoteWelcomePeriod(SessionId session, uint tickPeriodUs) => WelcomePeriods[session] = tickPeriodUs;

    /// <inheritdoc />
    public void BindSessionLink(SessionId session, ISubscriptionLink link) => BoundLinks[session] = link;

    /// <inheritdoc />
    public void NoteSessionPing(SessionId session, uint appliedTick) => AppliedTicks[session] = appliedTick;

    /// <summary>The <c>PING</c>s the connection handed to the send side to answer, in order.</summary>
    public List<(SessionId Session, uint ClientMs)> PongRequests { get; } = [];

    /// <summary>
    /// Whether a requested <c>PONG</c> is also sent on the bound link, as the runtime's send pump would. Off by default, so a handshake test can see that the
    /// connection itself wrote nothing; on for a fixture that compares what reaches the wire.
    /// </summary>
    public bool AnswerPongs { get; init; }

    /// <inheritdoc />
    /// <remarks>Refused, as the runtime refuses it, when the session has no bound link.</remarks>
    /// <summary>
    /// No send pump here: the connection writes a refusal's KICK itself, which is what the handshake tests read synchronously. A host with a pump
    /// (the runtime) takes it instead, so the KICK never overlaps the pump's own writes.
    /// </summary>
    public bool RequestKick(SessionId session, ushort code, string reason) => false;

    /// <summary>No inbound rails unless a test sets them.</summary>
    public IngressPolicy IngressPolicy { get; set; }

    /// <summary>What the ingress would report as policy refusals (rate, role), set by a test.</summary>
    public long PolicyRefusals { get; set; }

    /// <summary><c>COMMANDS</c> messages refused over budget, whole.</summary>
    public int RefusedMessages { get; private set; }

    /// <summary>How many commands each refused message is reported to carry.</summary>
    public int CommandsPerRefusedMessage { get; set; } = 1;

    public long PolicyRefusalsOf(SessionId session) => PolicyRefusals;

    public int RefuseCommands(SessionId session, ReadOnlySpan<byte> message)
    {
        RefusedMessages++;
        return CommandsPerRefusedMessage;
    }

    public bool RequestPong(SessionId session, uint clientMs)
    {
        if (!BoundLinks.TryGetValue(session, out var link) || link == null)
        {
            return false;
        }

        PongRequests.Add((session, clientMs));
        if (AnswerPongs)
        {
            var bytes = new byte[1 + 4 + 4 + 4];
            var writer = new WireWriter(bytes);
            new PongMessage(clientMs, CurrentTick, MicrosecondsIntoTick).Write(ref writer);
            link.SendAsync(bytes, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }

        return true;
    }
}

/// <summary>
/// Builds the client-to-server messages a test sends, through <c>Typhon.Protocol</c>'s own writers.
/// </summary>
/// <remarks>
/// Never a hand-written byte array: a test that spells the wire out itself is green in the same build as a red encoder, which is the trap
/// <c>scripts/audit-rule-coverage.py</c> was written about (LOG-06's hand-constructed bytes).
/// </remarks>
internal static class ClientMessages
{
    /// <summary>Encodes a <c>HELLO</c>.</summary>
    /// <param name="kind">The session kind.</param>
    /// <param name="caps">The capabilities asked for.</param>
    /// <param name="clientCatalogHash">The catalog hash the client already holds, or zero.</param>
    /// <param name="token">The opaque credential.</param>
    /// <param name="major">The protocol major to claim.</param>
    /// <param name="payload">The application payload.</param>
    /// <returns>The message.</returns>
    public static byte[] Hello(string kind = "", Capabilities caps = Capabilities.None, ulong clientCatalogHash = 0, string token = "opaque",
        ushort major = ProtocolConstants.Major, byte[] payload = null)
    {
        var hello = new HelloMessage
        {
            Major = major,
            Minor = ProtocolConstants.Minor,
            Caps = caps,
            Kind = kind,
            Token = token,
            ClientCatalogHash = clientCatalogHash,
            HelloPayload = payload ?? [],
        };

        return Encode(hello.Write);
    }

    /// <summary>Encodes a <c>PING</c>.</summary>
    /// <param name="clientMs">The client's own clock reading, which the server echoes.</param>
    /// <param name="lastAppliedTick">The newest tick the client has applied.</param>
    /// <returns>The message.</returns>
    public static byte[] Ping(uint clientMs, uint lastAppliedTick) => Encode(new PingMessage(clientMs, lastAppliedTick).Write);

    /// <summary>Encodes a <c>BYE</c>.</summary>
    /// <param name="code">1000, or a code in 4000-4999.</param>
    /// <returns>The message.</returns>
    public static byte[] Bye(ushort code = CloseCodes.Normal) => Encode(new ByeMessage(code).Write);

    /// <summary>Encodes a <c>COMMANDS</c> message carrying no commands' worth of bytes a test needs to decode.</summary>
    /// <param name="bytes">How long the whole message should be.</param>
    /// <returns>The message.</returns>
    public static byte[] Commands(int bytes)
    {
        var message = new byte[bytes];
        message[0] = MessageTypes.Commands;
        return message;
    }

    private delegate void Writer(ref WireWriter writer);

    private static byte[] Encode(Writer write)
    {
        Span<byte> scratch = stackalloc byte[ProtocolConstants.HelloMaxBytes];
        var writer = new WireWriter(scratch);
        write(ref writer);
        return writer.Written.ToArray();
    }
}
