using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Typhon.Profiler;
using Typhon.Workbench.Dtos.Profiler;

namespace Typhon.Workbench.Sessions;

/// <summary>
/// Runtime control over the live-attach channel (ADR-078, design Runtime/17 §7.4–7.5): pause, resume, step and scale the engine this session is
/// watching.
/// </summary>
/// <remarks>
/// <para>
/// <b>State is the engine's, never ours.</b> <see cref="ControlState"/> is the last <see cref="LiveFrameType.ControlState"/> the engine sent, and is
/// cleared when the connection drops. Nothing here predicts the effect of a command: a command returns once the engine echoes a state that answers it
/// (its <c>ackSeq</c>), and the UI renders the echo.
/// </para>
/// <para>
/// <b>Authentication.</b> When the engine first advertises <c>allowed</c> on a connection, this sends <see cref="LiveFrameType.ControlHello"/> proving a
/// token — HMAC-SHA256(token, the nonce in that state), never the token itself. The token is the one supplied with the attach (the engine's configured
/// <c>ControlToken</c>, required through a tunnel or to a remote engine), else, on a loopback endpoint, the per-start token the engine wrote to
/// <see cref="LiveControlTokenFile"/> for its bound port. The stream is replaced on every reconnect, and the hello goes again on each — that is how a
/// dropped Workbench reclaims its lease. No token, or a refused one (<see cref="ControlStateDto.TokenRefused"/>), leaves the session read-only.
/// </para>
/// <para>
/// <b>Lease.</b> A hold this Workbench created resumes when the engine hears nothing for its lease. The server, not the browser, keeps it alive: a
/// <see cref="LiveFrameType.LeasePing"/> every min(2 s, lease / 3), only while at least one SSE subscriber (profiler stream or runtime stream) is
/// connected. By design (G7) a pause no one watches releases itself: a REST-only script's pause, and every pause once the last tab closes, resumes after
/// the lease even though this Workbench is still running.
/// </para>
/// </remarks>
public sealed partial class AttachSessionRuntime
{
    private const int LeasePingIntervalMs = 2000;
    private const int MinLeasePingIntervalMs = 50;
    private int _leasePingIntervalMs = LeasePingIntervalMs;
    private volatile bool _leasePingOverridden;
    private const int ControlSubscriberBufferSize = 16;

    /// <summary>Serialises every write to the engine: commands, hellos and lease pings share one stream.</summary>
    private readonly SemaphoreSlim _controlSendLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, Channel<LiveStreamEventDto>> _controlSubscribers = new();
    private readonly object _ackLock = new();
    private readonly List<(uint Seq, TaskCompletionSource<bool> Done)> _ackWaiters = [];

    /// <summary>The current connection's stream; null between connections. Replaced on every reconnect.</summary>
    private NetworkStream _controlStream;
    private volatile ControlStateDto _controlState;
    private volatile bool _controlHelloSent;
    /// <summary>The engine answered this connection's hello Refused: the token was wrong. Per connection; cleared once a hello succeeds.</summary>
    private volatile bool _controlTokenRefused;
    /// <summary>
    /// Why the engine refused this connection's hello when it was NOT the token (an unknown protocol version): kept for the connection, since the
    /// engine states it once, in the answer. Null otherwise.
    /// </summary>
    private volatile string _controlHelloRefusal;
    /// <summary>An undecodable ControlState was logged on this connection: an engine speaking another version sends one every second (review 4).</summary>
    private volatile bool _malformedStateLogged;
    private volatile bool _endpointIsLoopback;

    /// <summary>A token supplied with the attach (a remote engine's, given out of band); null when the loopback token file is the source. Write-once.</summary>
    private LiveControlToken? _suppliedControlToken;
    private int _controlSeq;
    private int _controlCapability;
    private Timer _leasePingTimer;

    /// <summary>The engine's last echoed control state, or null when unknown (not connected, or an engine that predates control).</summary>
    public ControlStateDto ControlState => _controlState;

    /// <summary>
    /// Whether this session can control the engine: connected, the engine advertises <c>allowed</c>, and it accepted this Workbench's token. Drives
    /// <see cref="SessionCapability.Control"/>.
    /// </summary>
    /// <remarks>
    /// The spec grants the capability on <c>allowed</c>; requiring <c>controller</c> too keeps the controls off a session whose token was missing or
    /// rejected, where every command would be silently ignored by the engine (AC 3.3: read-only).
    /// </remarks>
    public bool IsControlAvailable => IsConnected && _controlState is { Allowed: true, Controller: true };

    /// <summary>Fires whenever <see cref="ControlState"/> changes, including to null.</summary>
    public event Action<ControlStateDto> ControlStateChanged;

    /// <summary>Subscribes to control-only events (<c>control</c>, <c>capabilitiesChanged</c>, <c>heartbeat</c>). Counts toward the lease.</summary>
    public (Guid Id, ChannelReader<LiveStreamEventDto> Reader) SubscribeControl()
    {
        // DropOldest: control events are snapshots, so a slow reader loses only states already superseded.
        var channel = Channel.CreateBounded<LiveStreamEventDto>(
            new BoundedChannelOptions(ControlSubscriberBufferSize) { FullMode = BoundedChannelFullMode.DropOldest });
        var id = Guid.NewGuid();
        _controlSubscribers[id] = channel;
        return (id, channel.Reader);
    }

    /// <summary>Removes a control subscriber. No-op when already gone.</summary>
    public void UnsubscribeControl(Guid id)
    {
        if (_controlSubscribers.TryRemove(id, out var channel))
        {
            channel.Writer.TryComplete();
        }
    }

    /// <summary>Number of connected SSE subscribers of either kind: the lease is kept alive only while this is positive.</summary>
    internal int LiveSubscriberCount => _subscribers.Count + _controlSubscribers.Count;

    /// <summary>
    /// Sends one control command and waits up to <paramref name="ackTimeout"/> for the engine's echo of it.
    /// </summary>
    /// <param name="type">
    /// <see cref="LiveFrameType.Pause"/>, <see cref="LiveFrameType.Resume"/>, <see cref="LiveFrameType.Step"/> or <see cref="LiveFrameType.SetScale"/>.
    /// </param>
    /// <param name="steps">The step count, for <see cref="LiveFrameType.Step"/>.</param>
    /// <param name="scale">The scale, for <see cref="LiveFrameType.SetScale"/>; <see cref="double.PositiveInfinity"/> is unpaced.</param>
    /// <param name="ackTimeout">How long to wait for the echo.</param>
    /// <param name="ct">Cancels the send and the wait.</param>
    /// <exception cref="InvalidOperationException">The session cannot control the engine right now (<see cref="IsControlAvailable"/> is false).</exception>
    public async Task<RuntimeCommandResultDto> SendControlAsync(LiveFrameType type, uint steps, double scale, TimeSpan ackTimeout, CancellationToken ct)
    {
        var stream = Volatile.Read(ref _controlStream);
        if (stream == null || !IsControlAvailable)
        {
            throw new InvalidOperationException(ControlUnavailableReason());
        }

        var seq = (uint)Interlocked.Increment(ref _controlSeq);
        var frame = new byte[LiveControlProtocol.SetScaleFrameBytes];
        var length = type switch
        {
            LiveFrameType.Pause => LiveControlProtocol.WritePause(frame, seq),
            LiveFrameType.Resume => LiveControlProtocol.WriteResume(frame, seq),
            LiveFrameType.Step => LiveControlProtocol.WriteStep(frame, seq, steps),
            LiveFrameType.SetScale => LiveControlProtocol.WriteSetScale(frame, seq, scale),
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Not a runtime control command."),
        };

        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_ackLock)
        {
            _ackWaiters.Add((seq, done));
        }

        try
        {
            // Written with no cancellation: a write cancelled half-way leaves a partial frame on the stream, which the engine reads as the start of the next
            // one. The request's token cancels only the wait for the echo (review 2).
            await WriteControlFrameAsync(stream, frame.AsMemory(0, length), CancellationToken.None).ConfigureAwait(false);
            LogControlCommandSent(type.ToString(), seq);
            bool answered;
            try
            {
                answered = await done.Task.WaitAsync(ackTimeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                answered = false;
            }
            var state = _controlState;
            // An echo that answers this command but says it was refused is not an acknowledgement (review 2).
            var refused = answered && state is { Refused: true } && state.AckSeq == seq;
            return new RuntimeCommandResultDto(seq, answered && !refused, state);
        }
        finally
        {
            lock (_ackLock)
            {
                _ackWaiters.RemoveAll(w => w.Done == done);
            }
        }
    }

    /// <summary>A human sentence for why <see cref="IsControlAvailable"/> is false.</summary>
    public string ControlUnavailableReason()
    {
        var state = _controlState;
        if (!IsConnected)
        {
            return "The engine is not connected.";
        }
        if (state == null)
        {
            return "The engine does not advertise runtime control (an older engine, or the handshake has not finished).";
        }
        if (!state.Allowed)
        {
            return string.IsNullOrEmpty(state.Reason) ? "The engine does not allow runtime control." : state.Reason;
        }
        if (!state.Controller && !string.IsNullOrEmpty(state.HelloRefusal))
        {
            return state.HelloRefusal;
        }
        if (!state.Controller)
        {
            return _endpointIsLoopback || _suppliedControlToken.HasValue
                ? "The engine did not accept this Workbench's control token: the session is read-only."
                : "Runtime control of a non-loopback engine needs its configured token (supply it with the attach): the session is read-only.";
        }
        return "Runtime control is available.";
    }

    // ── Wiring called by the read loop ───────────────────────────────────────────────────────────────────────────

    private void StartLeasePingTimer() => _leasePingTimer = new Timer(OnLeasePingTimer, null, LeasePingIntervalMs, LeasePingIntervalMs);

    /// <summary>Test hook: re-arms the lease-ping timer at <paramref name="interval"/> instead of 2 s, so a lease test waits milliseconds.</summary>
    internal void SetLeasePingIntervalForTests(TimeSpan interval)
    {
        _leasePingOverridden = true;
        _leasePingTimer?.Change(interval, interval);
    }

    /// <summary>
    /// Pings at min(2 s, lease / 3) of the lease the engine advertises (review 2): a 2 s cadence against a short lease would let the lease expire between
    /// two pings. Re-armed only when the interval changes.
    /// </summary>
    private void AdjustLeasePingInterval(uint leaseMs)
    {
        if (_leasePingOverridden || leaseMs == 0)
        {
            return;
        }
        var interval = (int)Math.Clamp(leaseMs / 3, MinLeasePingIntervalMs, LeasePingIntervalMs);
        if (Interlocked.Exchange(ref _leasePingIntervalMs, interval) != interval)
        {
            _leasePingTimer?.Change(interval, interval);
        }
    }

    private void OnControlStreamOpened(NetworkStream stream)
    {
        _controlHelloSent = false;
        _controlTokenRefused = false;
        _controlHelloRefusal = null;
        _malformedStateLogged = false;
        Volatile.Write(ref _controlStream, stream);
    }

    private void OnControlStreamClosed(NetworkStream stream)
    {
        Interlocked.CompareExchange(ref _controlStream, null, stream);
        SetControlState(null);
    }

    private async Task HandleControlStateAsync(byte[] payload, int length, CancellationToken ct)
    {
        if (!LiveControlProtocol.TryReadControlState(payload.AsSpan(0, length), out var state))
        {
            // Once per connection: an engine of another protocol version re-sends its state every second.
            if (!_malformedStateLogged)
            {
                _malformedStateLogged = true;
                LogMalformedFrame(nameof(LiveFrameType.ControlState), "undecodable (an engine speaking another control protocol version?)");
            }
            return;
        }

        // A hello is always answered: Controller when the token was accepted, Refused (ack 0, not a controller) when it was not. The refusal is the
        // token's only when the engine flags it BadToken — "token refused" in the UI; any other (an unknown version) keeps the engine's reason for the
        // connection. Distinct from "no token" (no hello sent) and from the moment before the answer.
        if (state.IsController)
        {
            _controlTokenRefused = false;
            _controlHelloRefusal = null;
        }
        else if (_controlHelloSent && state.IsAllowed && state.IsRefused && state.AckSeq == 0)
        {
            if (state.IsBadToken)
            {
                _controlTokenRefused = true;
            }
            else
            {
                _controlHelloRefusal = string.IsNullOrEmpty(state.Reason) ? "The engine refused this Workbench's hello." : state.Reason;
            }
        }
        SetControlState(Project(state, _controlTokenRefused, _controlHelloRefusal));
        CompleteAckWaiters(state.AckSeq);
        AdjustLeasePingInterval(state.LeaseMs);

        if (state.IsAllowed && !state.IsController && !_controlHelloSent)
        {
            // First ControlState of this connection: authenticate. Once per connection — a token the engine refused is not retried until the next one.
            _controlHelloSent = true;
            if (TryGetControlToken(out var token))
            {
                // The token never travels: the hello proves it with HMAC-SHA256 over the nonce this connection's state carries (review 3), so a captured
                // hello is worthless on any other connection.
                var hello = new byte[LiveControlProtocol.ControlHelloFrameBytes];
                LiveControlProtocol.WriteControlHello(hello, LiveControlProtocol.ComputeHelloMac(token, state.Nonce));
                var stream = Volatile.Read(ref _controlStream);
                if (stream != null)
                {
                    await WriteControlFrameAsync(stream, hello, ct).ConfigureAwait(false);
                }
            }
            else
            {
                LogNoControlToken(_endpointAddress);
            }
        }
    }

    /// <summary>The token to authenticate with: the one supplied with the attach, else a loopback engine's per-start token file.</summary>
    private bool TryGetControlToken(out LiveControlToken token)
    {
        if (_suppliedControlToken is { } supplied)
        {
            token = supplied;
            return true;
        }
        token = default;
        return _endpointIsLoopback && LiveControlTokenFile.TryRead(_port, out token);
    }

    /// <summary>Parses a control token given as 64 hexadecimal characters (the format of the engine's config key and of its token file).</summary>
    public static bool TryParseControlToken(string hex, out LiveControlToken token)
    {
        token = default;
        var text = hex?.Trim();
        if (text == null || text.Length != LiveControlProtocol.TokenBytes * 2)
        {
            return false;
        }
        Span<byte> raw = stackalloc byte[LiveControlProtocol.TokenBytes];
        if (Convert.FromHexString(text, raw, out _, out var written) != System.Buffers.OperationStatus.Done || written != raw.Length)
        {
            return false;
        }
        token = LiveControlToken.From(raw);
        return true;
    }

    private void SetControlState(ControlStateDto state)
    {
        var previous = _controlState;
        _controlState = state;
        if (previous == null && state == null)
        {
            return;
        }

        ControlStateChanged?.Invoke(state);
        var evt = new LiveStreamEventDto(Kind: "control", Control: state);
        BroadcastDelta(evt);
        BroadcastControl(evt);

        // Announce the capability edge — not every state — so clients re-read the session exactly when the controls appear or vanish.
        var available = IsControlAvailable ? 1 : 0;
        if (Interlocked.Exchange(ref _controlCapability, available) != available)
        {
            var changed = new LiveStreamEventDto(Kind: "capabilitiesChanged");
            BroadcastDelta(changed);
            BroadcastControl(changed);
        }
    }

    private void BroadcastControl(LiveStreamEventDto evt)
    {
        foreach (var (_, channel) in _controlSubscribers)
        {
            channel.Writer.TryWrite(evt);
        }
    }

    private void CompleteAckWaiters(uint ackSeq)
    {
        if (ackSeq == 0)
        {
            return;
        }
        lock (_ackLock)
        {
            foreach (var (seq, done) in _ackWaiters)
            {
                // Wrap-safe "seq <= ackSeq": the engine acknowledges in order, so a later ack answers every earlier command too.
                if ((int)(ackSeq - seq) >= 0)
                {
                    done.TrySetResult(true);
                }
            }
        }
    }

    private void OnLeasePingTimer(object _)
    {
        if (LiveSubscriberCount == 0 || _controlState is not { Controller: true })
        {
            return;
        }
        var stream = Volatile.Read(ref _controlStream);
        if (stream == null)
        {
            return;
        }
        _ = SendLeasePingAsync(stream);
    }

    private async Task SendLeasePingAsync(NetworkStream stream)
    {
        var frame = new byte[LiveControlProtocol.LeasePingFrameBytes];
        LiveControlProtocol.WriteLeasePing(frame);
        try
        {
            await WriteControlFrameAsync(stream, frame, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException or InvalidOperationException)
        {
            // The connection is going away; the read loop notices and reconnects.
        }
    }

    private async Task WriteControlFrameAsync(NetworkStream stream, ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        // The token may cancel the wait for the lock; the write itself always runs to completion, so a frame is never cut in half.
        await _controlSendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(frame, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _controlSendLock.Release();
        }
    }

    private void DisposeControl()
    {
        try { _leasePingTimer?.Dispose(); } catch { }
        lock (_ackLock)
        {
            foreach (var (_, done) in _ackWaiters)
            {
                done.TrySetResult(false);
            }
            _ackWaiters.Clear();
        }
        foreach (var kv in _controlSubscribers)
        {
            try { kv.Value.Writer.TryComplete(); } catch { }
        }
        _controlSubscribers.Clear();
    }

    private static ControlStateDto Project(in LiveControlState s, bool tokenRefused, string helloRefusal)
    {
        var unpaced = double.IsPositiveInfinity(s.Scale);
        return new ControlStateDto(
            s.RunState.ToString(),
            s.IsAllowed,
            s.IsController,
            s.IsTerminal,
            s.TickNumber,
            unpaced || !double.IsFinite(s.Scale) ? 0 : s.Scale,
            unpaced,
            double.IsFinite(s.AchievedScale) ? s.AchievedScale : 0,
            s.StepsPending,
            s.LeaseMs,
            s.AckSeq,
            s.Reason ?? string.Empty,
            s.IsRefused,
            s.IsRemoteHold,
            tokenRefused && s.IsAllowed && !s.IsController,
            double.IsFinite(s.MaxTimeScale) && s.MaxTimeScale >= 1 ? s.MaxTimeScale : LiveControlProtocol.DefaultMaxTimeScale,
            s.IsOff,
            s.IsController ? string.Empty : helloRefusal ?? string.Empty);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Attach: runtime control {Command} sent (seq {Seq})")]
    private partial void LogControlCommandSent(string command, uint seq);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Attach: the engine at {Endpoint} allows runtime control, but no control token is readable for it — the session stays read-only")]
    private partial void LogNoControlToken(string endpoint);
}
