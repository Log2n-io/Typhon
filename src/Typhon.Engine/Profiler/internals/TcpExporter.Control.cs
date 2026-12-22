using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Typhon.Profiler;

namespace Typhon.Engine.Internals;

/// <summary>
/// The live-attach channel's control settings (ADR-078, design Runtime/17 §7.2), resolved from <see cref="ProfilerLaunchConfig"/>.
/// </summary>
/// <param name="AllowControl"><c>Typhon:Profiler:AllowControl</c>: the opt-in. Off, the channel stays read-only.</param>
/// <param name="AllowNonLoopbackControl"><c>Typhon:Profiler:AllowNonLoopbackControl</c>: control on a routable bind, which then needs
/// <paramref name="ControlToken"/>.</param>
/// <param name="ControlToken"><c>Typhon:Profiler:ControlToken</c>: 64 hex characters, required for a non-loopback bind (a remote Workbench cannot read
/// the per-start token file).</param>
/// <param name="LeaseMs">The remote-hold lease, in milliseconds; 0 means <see cref="ProfilerLaunchConfig.DefaultControlLeaseMs"/>.</param>
internal sealed record LiveControlSettings(bool AllowControl, bool AllowNonLoopbackControl, string ControlToken, int LeaseMs)
{
    /// <summary>Control off: what an exporter built without settings has.</summary>
    public static readonly LiveControlSettings Off = new(false, false, null, 0);

    /// <summary>
    /// The settings a launch config asks for. A configured lease below <see cref="ProfilerLaunchConfig.MinControlLeaseMs"/> is raised to it: the Workbench
    /// pings every min(2 s, lease / 3), so a shorter lease would expire between pings (review 2).
    /// </summary>
    public static LiveControlSettings From(ProfilerLaunchConfig config) =>
        config == null
            ? Off
            : new LiveControlSettings(config.AllowControl, config.AllowNonLoopbackControl, config.ControlToken,
                config.ControlLeaseMs > 0 ? Math.Max(config.ControlLeaseMs, ProfilerLaunchConfig.MinControlLeaseMs) : 0);

    /// <summary>The lease in milliseconds, the default applied.</summary>
    public int EffectiveLeaseMs => LeaseMs > 0 ? LeaseMs : ProfilerLaunchConfig.DefaultControlLeaseMs;

    /// <summary>The generated ToString without the token: a settings object that reaches a log must not carry the secret (review 2).</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append($"AllowControl = {AllowControl}, AllowNonLoopbackControl = {AllowNonLoopbackControl}, ");
        builder.Append($"ControlToken = {(ControlToken == null ? "null" : "<redacted>")}, LeaseMs = {LeaseMs}");
        return true;
    }
}

/// <summary>
/// The engine side of the live-attach control channel (ADR-078, design Runtime/17 §7.2–7.4): a receive thread per connection, the token, the lease, and
/// the <see cref="LiveFrameType.ControlState"/> the Workbench renders.
/// </summary>
/// <remarks>
/// <para>
/// <b>Opt-in, three gates.</b> <see cref="LiveControlSettings.AllowControl"/>; a loopback bind unless <see cref="LiveControlSettings.AllowNonLoopbackControl"/>
/// with a configured token; and a token — on loopback a fresh 256-bit one per start, written to <see cref="LiveControlTokenFile"/> for the bound port and
/// deleted at shutdown, plus the configured one when set. A connection becomes the controller only by proving it holds a token: its
/// <see cref="LiveFrameType.ControlHello"/> carries HMAC-SHA256(token, nonce) over the 32-byte nonce this connection's state carries, so the token never
/// travels and a captured hello is worthless on another connection. The channel itself is not encrypted. Every other control frame is ignored and counted
/// (<see cref="IgnoredControlFrames"/>). With no runtime bound, or a second one, control is refused with a reason.
/// </para>
/// <para>
/// <b>One hello per connection.</b> The first is answered — Controller, or Refused with a reason (wrong proof, unknown version); a second after a refusal
/// closes the connection, so a peer cannot make the engine work, or allocate, at its own rate. A connection's state frames are written into one buffer it
/// owns, from its own receive thread.
/// </para>
/// <para>
/// <b>The receive thread never blocks on the engine.</b> It calls <see cref="TyphonRuntime.RequestPause(ControlSource)"/>, never the draining
/// <c>Pause</c> (rule TC-05), and the other commands return at once. It polls its socket every <see cref="PollIntervalUs"/> µs, so a closed peer — a 0-byte
/// read — is noticed within that (AC 3.6), and pushes the state after the handshake, on every run-state change and every second.
/// </para>
/// <para>
/// <b>The lease (rule TC-06).</b> A hold a remote creates records the runtime's hold generation. When the controller has been silent for the lease — no
/// <see cref="LiveFrameType.LeasePing"/>, hello or command — the exporter calls <see cref="TyphonRuntime.ReleaseRemoteLease"/> with that generation, which
/// resumes only a hold the remote created and nothing has changed since. A connection close starts the same window, which a valid hello on a new connection
/// reclaims. An application's pause is never resumed by it.
/// </para>
/// </remarks>
internal sealed partial class TcpExporter
{
    /// <summary>The receive thread's poll interval: the bound on close detection and on pushing a changed state.</summary>
    private const int PollIntervalUs = 20_000;

    /// <summary>How often the state is re-sent with nothing changed: the Workbench's "the engine is still there" signal while the stream is quiet.</summary>
    private static readonly long StateResendTicks = Stopwatch.Frequency;

    /// <summary>The lease check's period.</summary>
    private const int LeaseCheckMs = 50;

    private readonly LiveControlSettings _controlSettings;

    /// <summary>Taken by every send on the client socket — blocks, the handshake, control states, the shutdown frame — so frames never interleave.</summary>
    private readonly Lock _sendLock = new();

    /// <summary>Guards the runtime binding, the controller and the lease.</summary>
    private readonly Lock _controlLock = new();

    private TyphonRuntime _controlRuntime;
    private bool _secondRuntimeSeen;
    /// <summary>The per-start token written to this machine's token file (loopback binds only).</summary>
    private LiveControlToken _fileToken;
    private bool _hasFileToken;
    /// <summary>Typhon:Profiler:ControlToken: the only token on a non-loopback bind, a second accepted one on loopback (an SSH tunnel's client).</summary>
    private LiveControlToken _configuredToken;
    private bool _hasConfiguredToken;
    private bool _tokenFileWritten;
    private string _tokenProblem;
    private int _boundPort;
    private Socket _controller;
    private bool _remoteHold;
    private int _remoteHoldGeneration;
    private long _leaseActivityTicks;
    private uint _lastAckSeq;

    /// <summary>Why the command <see cref="_lastAckSeq"/> acknowledges was refused; null when it executed (review 2: a refused command is not acked).</summary>
    private string _lastRefusal;
    private int _controlStateDirty;

    /// <summary>The engine's logger, once a runtime is bound; a no-op until then.</summary>
    private ILogger _controlLogger = NullLogger.Instance;
    private long _ignoredControlFrames;
    private long _refusedHellos;
    private Timer _leaseTimer;

    /// <summary>
    /// Control frames ignored: control not allowed, no valid hello on this connection, a refused hello, or undecodable. Exported as the resource metric
    /// <c>IgnoredControlFrames</c> (<see cref="ReadMetrics"/>).
    /// </summary>
    public long IgnoredControlFrames => Interlocked.Read(ref _ignoredControlFrames);

    /// <summary>Hellos refused (a wrong proof or an unknown version). Exported as the resource metric <c>RefusedHellos</c>.</summary>
    public long RefusedHellos => Interlocked.Read(ref _refusedHellos);

    /// <summary>The size of a connection's reusable state-frame buffer; a longer reason (none of ours is) falls back to a one-off array.</summary>
    private const int StateFrameBufferBytes = 512;

    /// <summary>
    /// One accepted connection's control-channel state. Its <see cref="StateFrame"/> buffer is written by the accept thread for the handshake's state, then
    /// only by the connection's own receive thread, so it needs no lock.
    /// </summary>
    private sealed class ControlConnection(Socket socket, LiveControlToken nonce, string peer)
    {
        public Socket Socket { get; } = socket;

        /// <summary>The challenge every state of this connection carries; all zero when control is off.</summary>
        public LiveControlToken Nonce { get; } = nonce;

        /// <summary>The peer's endpoint, captured once for the hello logs.</summary>
        public string Peer { get; } = peer;

        /// <summary>Hellos seen. Receive thread only.</summary>
        public int Hellos;

        /// <summary>The first hello was refused. Receive thread only.</summary>
        public bool HelloRefused;

        public readonly byte[] StateFrame = new byte[StateFrameBufferBytes];
    }

    /// <summary>A connection's control state: a fresh nonce when control is configured, captured before the handshake sends the first state.</summary>
    private ControlConnection NewControlConnection(Socket socket)
    {
        string peer;
        try
        {
            peer = socket.RemoteEndPoint?.ToString() ?? "unknown";
        }
        catch (SocketException)
        {
            peer = "unknown";
        }
        return new ControlConnection(socket, _controlSettings.AllowControl ? LiveControlProtocol.NewNonce() : default, peer);
    }

    /// <summary>Snapshot metrics: send drops and the control channel's ignored frames and refused hellos. Plain reads, no lock, no allocation.</summary>
    public void ReadMetrics(IMetricWriter writer)
    {
        writer.WriteThroughput("DroppedFrames", Interlocked.Read(ref _droppedFrames));
        writer.WriteThroughput("IgnoredControlFrames", Interlocked.Read(ref _ignoredControlFrames));
        writer.WriteThroughput("RefusedHellos", Interlocked.Read(ref _refusedHellos));
    }

    /// <summary>No high-water marks.</summary>
    public void ResetPeaks()
    {
    }

    /// <summary>Whether a client connection is currently held (test observation for close detection).</summary>
    internal bool HasClient => Volatile.Read(ref _client) != null;

    /// <summary>The port the listener is bound to (the configured one, or the OS's choice for port 0). 0 before <see cref="Initialize"/>.</summary>
    internal int BoundPort => _boundPort;

    /// <summary>
    /// Binds the runtime the control channel drives. Called by <c>ProfilerBootstrap</c> for the runtime that starts the profiler. The profiler is a
    /// process singleton bound to one runtime: a second one makes the target ambiguous, so control is then refused for every connection.
    /// </summary>
    internal void BindControl(TyphonRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        lock (_controlLock)
        {
            if (_controlRuntime == null)
            {
                _controlRuntime = runtime;
                _controlLogger = runtime.Engine?.Logger ?? (ILogger)NullLogger.Instance;
                runtime.OnRunStateChanged += OnControlRunStateChanged;
            }
            else if (!ReferenceEquals(_controlRuntime, runtime))
            {
                _secondRuntimeSeen = true;
            }
        }
        Volatile.Write(ref _controlStateDirty, 1);
    }

    /// <summary>Whether a connection may control the engine, and why not. Pure over the exporter's state.</summary>
    internal bool IsControlAllowed(out string reason)
    {
        if (!_controlSettings.AllowControl)
        {
            reason = "Runtime control is off (Typhon:Profiler:AllowControl).";
            return false;
        }
        if (!IPAddress.IsLoopback(_bindAddress) && !_controlSettings.AllowNonLoopbackControl)
        {
            reason = "The live port is not bound to loopback: runtime control needs Typhon:Profiler:AllowNonLoopbackControl and Typhon:Profiler:ControlToken.";
            return false;
        }
        if (_tokenProblem != null || !(_hasFileToken || _hasConfiguredToken))
        {
            reason = _tokenProblem ?? "No control token.";
            return false;
        }
        lock (_controlLock)
        {
            if (_controlRuntime == null)
            {
                reason = "No runtime: the profiler was started without one, so there is nothing to control.";
                return false;
            }
            if (_secondRuntimeSeen)
            {
                reason = "More than one runtime in this process: the profiler cannot tell which one to control.";
                return false;
            }
        }
        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// Resolves the tokens once the listener is bound. A configured token is parsed first, on any bind: a malformed one disables control with a reason,
    /// never silently. On loopback a fresh token is also written to the per-user token file, and either one is accepted — the file serves a Workbench on
    /// this machine, the configured one a Workbench reaching the port through a tunnel. A non-loopback bind accepts the configured token alone.
    /// </summary>
    private void InitializeControl()
    {
        _boundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        if (!_controlSettings.AllowControl)
        {
            return;
        }

        var loopback = IPAddress.IsLoopback(_bindAddress);
        if (!string.IsNullOrEmpty(_controlSettings.ControlToken))
        {
            if (TryParseToken(_controlSettings.ControlToken, out var configured))
            {
                _configuredToken = configured;
                _hasConfiguredToken = true;
            }
            else
            {
                _tokenProblem = "Typhon:Profiler:ControlToken is malformed: it must be 64 hexadecimal characters (256 bits). Runtime control is off.";
            }
        }

        if (_tokenProblem == null && loopback)
        {
            try
            {
                _fileToken = LiveControlTokenFile.WriteNew(_boundPort);
                _hasFileToken = true;
                _tokenFileWritten = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Without the file, a configured token still serves; with neither, the write failure is the reason.
                if (!_hasConfiguredToken)
                {
                    _tokenProblem = $"The control token could not be written to {LiveControlTokenFile.PathFor(_boundPort)}: {ex.Message}";
                }
            }
        }
        else if (_tokenProblem == null && _controlSettings.AllowNonLoopbackControl && !_hasConfiguredToken)
        {
            _tokenProblem = "A non-loopback bind needs Typhon:Profiler:ControlToken: 64 hexadecimal characters (256 bits).";
        }

        _leaseTimer = new Timer(OnLeaseTimer, null, LeaseCheckMs, LeaseCheckMs);
    }

    /// <summary>Deletes the token file and stops the lease. Idempotent.</summary>
    private void ShutdownControl()
    {
        try { _leaseTimer?.Dispose(); } catch { /* best effort */ }
        if (_tokenFileWritten)
        {
            _tokenFileWritten = false;
            LiveControlTokenFile.Delete(_boundPort);
        }
        TyphonRuntime runtime;
        lock (_controlLock)
        {
            runtime = _controlRuntime;
        }
        if (runtime != null)
        {
            runtime.OnRunStateChanged -= OnControlRunStateChanged;
        }
    }

    private static bool TryParseToken(string hex, out LiveControlToken token)
    {
        token = default;
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }
        var text = hex.Trim();
        if (text.Length != LiveControlProtocol.TokenBytes * 2)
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

    private void OnControlRunStateChanged(TyphonRuntime runtime, RunStateChange change) => Volatile.Write(ref _controlStateDirty, 1);

    /// <summary>Starts the receive thread of a connection that just completed its handshake.</summary>
    private void StartControlThread(ControlConnection connection)
    {
        var thread = new Thread(() => ControlLoop(connection))
        {
            Name = "Typhon.ProfilerControl",
            IsBackground = true,
        };
        thread.Start();
    }

    /// <summary>
    /// One connection's receive loop: poll, read whatever arrived, decode whole frames, act, push the state when it changed or a second passed. Ends with
    /// the connection — a 0-byte read, an error, an oversized frame, or the exporter replacing or closing the client.
    /// </summary>
    private void ControlLoop(ControlConnection connection)
    {
        var socket = connection.Socket;
        var buffer = new byte[LiveControlProtocol.MaxInboundFrameBytes];
        var filled = 0;
        var lastSent = Stopwatch.GetTimestamp();
        var lastKey = StateKeyOf(connection);
        try
        {
            while (!_shutdown && ReferenceEquals(Volatile.Read(ref _client), socket))
            {
                if (socket.Poll(PollIntervalUs, SelectMode.SelectRead))
                {
                    var read = socket.Receive(buffer, filled, buffer.Length - filled, SocketFlags.None, out var error);
                    if (error == SocketError.WouldBlock)
                    {
                        continue;
                    }
                    if (error != SocketError.Success || read == 0)
                    {
                        // A 0-byte read is the peer's close: noticed here within one poll, not at the next failed send (AC 3.6).
                        DisposeClient(socket);
                        break;
                    }

                    filled += read;
                    if (!DrainFrames(connection, buffer, ref filled))
                    {
                        DisposeClient(socket);
                        break;
                    }
                }

                var now = Stopwatch.GetTimestamp();
                var key = StateKeyOf(connection);
                if (Interlocked.Exchange(ref _controlStateDirty, 0) == 1 || key != lastKey || now - lastSent >= StateResendTicks)
                {
                    SendControlState(connection);
                    lastSent = now;
                    lastKey = key;
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // The exporter closed the socket under us.
        }
        catch (SocketException)
        {
            DisposeClient(socket);
        }
        catch (Exception ex)
        {
            // Never let one bad frame or an engine exception escape a background thread and take the process down: drop this connection, keep the
            // engine and the listener (review 2).
            TcpExporterLog.ControlLoopFailed(_controlLogger, ex);
            DisposeClient(socket);
        }
        finally
        {
            OnControlConnectionEnded(socket);
        }
    }

    /// <summary>
    /// Decodes and executes every whole frame in the buffer. False — close the connection — when a frame claims more than
    /// <see cref="LiveControlProtocol.MaxInboundFrameBytes"/>, or on a second hello after a refused one.
    /// </summary>
    private bool DrainFrames(ControlConnection connection, byte[] buffer, ref int filled)
    {
        while (filled >= LiveStreamProtocol.FrameHeaderSize)
        {
            var (type, length) = LiveStreamProtocol.ReadFrameHeader(buffer);
            if (length < 0 || LiveStreamProtocol.FrameHeaderSize + length > LiveControlProtocol.MaxInboundFrameBytes)
            {
                // The peer never chooses an allocation: anything bigger than the largest control frame closes the connection.
                return false;
            }
            var total = LiveStreamProtocol.FrameHeaderSize + length;
            if (filled < total)
            {
                return true;
            }

            if (!ExecuteFrame(connection, type, buffer.AsSpan(LiveStreamProtocol.FrameHeaderSize, length)))
            {
                return false;
            }
            filled -= total;
            if (filled > 0)
            {
                Buffer.BlockCopy(buffer, total, buffer, 0, filled);
            }
        }
        return true;
    }

    /// <summary>
    /// Executes one inbound frame. Frames from a connection that may not control are ignored and counted; a command is echoed with its sequence, flagged
    /// <see cref="LiveControlFlags.Refused"/> with a reason when the engine refused it.
    /// </summary>
    /// <remarks>
    /// The runtime is called OUTSIDE <c>_controlLock</c> (review 2): the lock only decides whether this connection may act and records the lease
    /// afterwards, so a runtime callback raised synchronously can never meet the exporter's lock. The calls never block: <c>RequestPause</c>, never the
    /// draining <c>Pause</c> (TC-05).
    /// </remarks>
    private bool ExecuteFrame(ControlConnection connection, LiveFrameType type, ReadOnlySpan<byte> payload)
    {
        var socket = connection.Socket;
        if (!LiveControlProtocol.TryReadCommand(type, payload, out var command) || !IsControlAllowed(out _))
        {
            Interlocked.Increment(ref _ignoredControlFrames);
            return true;
        }

        if (command.Type == LiveFrameType.ControlHello)
        {
            return ExecuteHello(connection, in command);
        }

        TyphonRuntime runtime;
        lock (_controlLock)
        {
            if (!ReferenceEquals(_controller, socket))
            {
                Interlocked.Increment(ref _ignoredControlFrames);
                return true;
            }
            _leaseActivityTicks = Stopwatch.GetTimestamp();
            runtime = _controlRuntime;
        }

        if (command.Type == LiveFrameType.LeasePing)
        {
            return true;
        }

        var outcome = Execute(runtime, command);
        lock (_controlLock)
        {
            if (outcome.Refusal == null)
            {
                switch (command.Type)
                {
                    case LiveFrameType.Pause:
                    case LiveFrameType.Step:
                        _remoteHold = true;
                        _remoteHoldGeneration = outcome.Generation;
                        break;
                    case LiveFrameType.Resume:
                        _remoteHold = false;
                        break;
                }
            }
            _lastAckSeq = command.Seq;
            _lastRefusal = outcome.Refusal;
        }
        SendControlState(connection);
        return true;
    }

    /// <summary>
    /// A hello: the first on a connection is checked and answered — Controller, or Refused with a reason — and logged with the peer at Warning; a repeat
    /// after an accepted one is ignored, after a refused one it closes the connection (returns false), so hello spam costs the engine nothing per frame.
    /// </summary>
    private bool ExecuteHello(ControlConnection connection, in LiveControlCommand command)
    {
        if (++connection.Hellos > 1)
        {
            Interlocked.Increment(ref _ignoredControlFrames);
            if (!connection.HelloRefused)
            {
                return true;
            }
            Interlocked.Increment(ref _refusedHellos);
            TcpExporterLog.HelloRefused(_controlLogger, connection.Peer, "a second hello after a refused one; the connection is closed");
            return false;
        }

        string refusal = null;
        if (command.Version != LiveControlProtocol.Version)
        {
            refusal = $"Unsupported control protocol version {command.Version}: this engine speaks version {LiveControlProtocol.Version}.";
        }
        else
        {
            // Both proofs are computed and compared on every hello, and the results combine without short-circuit: which token matched — or whether one
            // is configured at all — must not show in the time a hello takes.
            var nonce = connection.Nonce;
            var fileMac = LiveControlProtocol.ComputeHelloMac(in _fileToken, in nonce);
            var configuredMac = LiveControlProtocol.ComputeHelloMac(in _configuredToken, in nonce);
            var fileMatch = command.Mac.FixedTimeEquals(fileMac) & _hasFileToken;
            var configuredMatch = command.Mac.FixedTimeEquals(configuredMac) & _hasConfiguredToken;
            if (!(fileMatch | configuredMatch))
            {
                refusal = HelloRefusal;
            }
        }

        if (refusal == null)
        {
            lock (_controlLock)
            {
                // A valid hello makes this connection the controller and reclaims the lease of a hold made before a reconnect. The ack is reset: a new
                // session's sequence starts again, and a stale ack must never complete one of its commands (review 2).
                _controller = connection.Socket;
                _leaseActivityTicks = Stopwatch.GetTimestamp();
                _lastAckSeq = 0;
                _lastRefusal = null;
            }
            TcpExporterLog.HelloAccepted(_controlLogger, connection.Peer);
        }
        else
        {
            connection.HelloRefused = true;
            Interlocked.Increment(ref _ignoredControlFrames);
            Interlocked.Increment(ref _refusedHellos);
            TcpExporterLog.HelloRefused(_controlLogger, connection.Peer, refusal);
        }

        // Answered either way, so the Workbench can say "token refused" instead of waiting for a controller flag that never comes. The answer tells the
        // peer nothing it did not have: the state is advertised on connect.
        SendControlState(connection, refusal);
        return true;
    }

    /// <summary>What a command did: the control generation it captured with itself, or why it was refused.</summary>
    private readonly record struct CommandOutcome(int Generation, string Refusal);

    /// <summary>Calls the runtime for one command. Outside every exporter lock; never blocks.</summary>
    private static CommandOutcome Execute(TyphonRuntime runtime, in LiveControlCommand command)
    {
        try
        {
            switch (command.Type)
            {
                case LiveFrameType.Pause:
                {
                    // The HOLD generation captured with the hold, under the scheduler's lock: reading a generation afterwards would race
                    // every other control call (TC-06).
                    var outcome = runtime.RequestPause(ControlSource.Remote, out var generation);
                    return outcome == PauseOutcome.Terminal ? new CommandOutcome(0, TerminalRefusal) : new CommandOutcome(generation, null);
                }
                case LiveFrameType.Resume:
                    return runtime.Resume(ControlSource.Remote) ? new CommandOutcome(0, null) : new CommandOutcome(0, TerminalRefusal);
                case LiveFrameType.Step:
                {
                    // The generation the step was set up under, captured with it; the hold the step reaches carries it (TC-06).
                    var step = runtime.Step((int)command.Steps, ControlSource.Remote, out var generation);
                    // The state, not the task alone: an accepted step whose first tick could not start has faulted too by now, with the engine held — by this
                    // step, so the lease must record its generation or nothing releases it once the controller is gone (TC-06, #1819).
                    if (step.IsFaulted && runtime.RunState is RunState.Faulted or RunState.Stopped)
                    {
                        _ = step.Exception;
                        return new CommandOutcome(0, TerminalRefusal);
                    }
                    // Nobody awaits it: observe a later fault (a stop while stepping) so it never surfaces as an unobserved task exception.
                    _ = step.ContinueWith(static t => _ = t.Exception, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
                    return new CommandOutcome(generation, null);
                }
                case LiveFrameType.SetScale:
                    // Validates like the TimeScale property: [1/MaxTimeScale, MaxTimeScale] or +∞. The record and the log carry Remote. A scale change
                    // leaves the HOLD generation alone (TC-06), so the lease keeps the one its hold was created with: nothing to re-record.
                    runtime.SetTimeScale(command.Scale, ControlSource.Remote);
                    return new CommandOutcome(0, null);
                default:
                    return new CommandOutcome(0, $"{command.Type} is not a runtime command.");
            }
        }
        catch (ArgumentOutOfRangeException ex)
        {
            return new CommandOutcome(0, command.Type == LiveFrameType.SetScale
                ? $"Time scale {command.Scale} refused: {FirstLine(ex.Message)}"
                : $"{command.Type} refused: {FirstLine(ex.Message)}");
        }
        catch (ObjectDisposedException)
        {
            return new CommandOutcome(0, "The runtime is disposed.");
        }
        catch (InvalidOperationException ex)
        {
            return new CommandOutcome(0, FirstLine(ex.Message));
        }
    }

    private const string TerminalRefusal = "The runtime is stopped or faulted: no command can change it.";

    private static string FirstLine(string message)
    {
        var cut = message.IndexOfAny(['\r', '\n']);
        return cut < 0 ? message : message[..cut];
    }

    /// <summary>A connection ended: it is no longer the controller, and its close starts the lease window a new connection's hello can reclaim.</summary>
    private void OnControlConnectionEnded(Socket socket)
    {
        lock (_controlLock)
        {
            if (ReferenceEquals(_controller, socket))
            {
                _controller = null;
                _leaseActivityTicks = Stopwatch.GetTimestamp();
            }
        }
    }

    /// <summary>
    /// The lease check, every <see cref="LeaseCheckMs"/>. When the controller has been silent for the lease, it asks the runtime to release the remote's
    /// hold (TC-06). A refused release is retried while the recorded generation is still the runtime's current one — the hold of a remote Step that was
    /// still running when the controller died is only reached at its last tick, and must not then outlive the lease for ever (review 2). Once the
    /// generation moves on, something else owns the state and the lease lets go.
    /// </summary>
    private void OnLeaseTimer(object _)
    {
        try
        {
            TyphonRuntime runtime;
            int generation;
            lock (_controlLock)
            {
                if (!_remoteHold || _controlRuntime == null)
                {
                    return;
                }
                var silentMs = (Stopwatch.GetTimestamp() - _leaseActivityTicks) * 1000 / Stopwatch.Frequency;
                if (silentMs <= _controlSettings.EffectiveLeaseMs)
                {
                    return;
                }
                runtime = _controlRuntime;
                generation = _remoteHoldGeneration;
            }

            bool released;
            bool current;
            try
            {
                // Resumes only the hold the remote created, and only if nothing changed it since; an application's pause is left alone.
                released = runtime.ReleaseRemoteLease(generation);
                // Only asks whether the recorded generation is still the live one; it never chooses what to release, so it cannot race the release.
                current = runtime.HoldGeneration == generation;
            }
            catch (ObjectDisposedException)
            {
                released = false;
                current = false;
            }

            lock (_controlLock)
            {
                if (_remoteHold && _remoteHoldGeneration == generation && (released || !current))
                {
                    _remoteHold = false;
                }
            }
            if (released)
            {
                Volatile.Write(ref _controlStateDirty, 1);
            }
        }
        catch (Exception ex)
        {
            // A timer callback that throws takes the process down: log and try again next period.
            TcpExporterLog.LeaseCheckFailed(_controlLogger, ex);
        }
    }

    /// <summary>
    /// What a pushed state is compared on: a change in any of these is sent at once. The tick number is not part of it — it changes every tick.
    /// </summary>
    private (LiveRunState RunState, LiveControlFlags Flags, double Scale, int StepsPending) StateKeyOf(ControlConnection connection)
    {
        var state = BuildControlState(connection, includeAchieved: false);
        return (state.RunState, state.Flags, state.Scale, (int)state.StepsPending);
    }

    /// <summary>The reason a hello with a wrong proof is answered with (flagged Refused, ack 0).</summary>
    internal const string HelloRefusal = "The control token was refused: this connection stays read-only.";

    /// <summary>
    /// The state as this connection sees it: the controller flag is per connection, and so is a refusal — the controller's last refused command, or
    /// <paramref name="refusalOverride"/> (a refused hello) for this one frame.
    /// </summary>
    private LiveControlState BuildControlState(ControlConnection connection, bool includeAchieved = true, string refusalOverride = null)
    {
        var socket = connection.Socket;
        var allowed = IsControlAllowed(out var reason);
        TyphonRuntime runtime;
        bool controller;
        uint ack;
        string refusal;
        bool remoteHold;
        int remoteHoldGeneration;
        lock (_controlLock)
        {
            runtime = _secondRuntimeSeen ? null : _controlRuntime;
            controller = socket != null && ReferenceEquals(_controller, socket);
            ack = controller ? _lastAckSeq : 0;
            refusal = refusalOverride ?? (controller ? _lastRefusal : null);
            remoteHold = _remoteHold;
            remoteHoldGeneration = _remoteHoldGeneration;
        }

        var flags = LiveControlFlags.None;
        if (allowed)
        {
            flags |= LiveControlFlags.Allowed;
        }
        if (!_controlSettings.AllowControl)
        {
            flags |= LiveControlFlags.Off;
        }
        if (ReferenceEquals(refusalOverride, HelloRefusal))
        {
            flags |= LiveControlFlags.BadToken;
        }
        if (controller && allowed)
        {
            flags |= LiveControlFlags.Controller;
        }
        if (allowed && refusal != null)
        {
            flags |= LiveControlFlags.Refused;
            reason = refusal;
        }

        if (runtime == null)
        {
            return new LiveControlState(LiveRunState.NotStarted, flags, 0, 1.0, 0, 0, (uint)_controlSettings.EffectiveLeaseMs, ack, reason,
                LiveControlProtocol.DefaultMaxTimeScale, connection.Nonce);
        }

        var runState = runtime.RunState;
        if (runState is RunState.Stopped or RunState.Faulted)
        {
            flags |= LiveControlFlags.Terminal;
        }
        // The hold in place is the remote's own and unchanged — its lease would release it, so the owner is checked, not just the generation: a remote
        // Pause on an application hold leaves it the application's (TC-06). The Workbench warns "disconnect resumes" only then. The live run state is
        // read here, never taken from an event, so a reordered event cannot publish a stale one.
        if (remoteHold && runState is RunState.Paused or RunState.Stepping && runtime.IsRemoteLeaseHold(remoteHoldGeneration))
        {
            flags |= LiveControlFlags.RemoteHold;
        }
        // The engine's RunState and LiveRunState share their byte values (design §4.1, pinned on both sides).
        return new LiveControlState(
            (LiveRunState)(byte)runState,
            flags,
            runtime.CurrentTickNumber,
            runtime.TimeScale,
            includeAchieved ? runtime.AchievedTimeScale : 0,
            (uint)Math.Max(0, runtime.Scheduler.StepsPending),
            (uint)_controlSettings.EffectiveLeaseMs,
            ack,
            reason,
            runtime.Options.MaxTimeScale,
            connection.Nonce);
    }

    /// <summary>
    /// Writes the ControlState frame for <paramref name="connection"/> into its reusable buffer — or, for a reason too long for it, a one-off array — and
    /// returns the buffer and the frame's length. Accept thread (handshake) or the connection's receive thread only.
    /// </summary>
    private (byte[] Frame, int Length) WriteControlStateFrame(ControlConnection connection, string refusalOverride = null)
    {
        var state = BuildControlState(connection, refusalOverride: refusalOverride);
        var length = LiveControlProtocol.ControlStateFrameBytes(state.Reason);
        var frame = length <= connection.StateFrame.Length ? connection.StateFrame : new byte[length];
        LiveControlProtocol.WriteControlState(frame, state);
        return (frame, length);
    }

    /// <summary>Sends the state on the (non-blocking) client socket, through the shared send path.</summary>
    private void SendControlState(ControlConnection connection, string refusalOverride = null)
    {
        var (frame, length) = WriteControlStateFrame(connection, refusalOverride);
        TrySendAll(connection.Socket, frame, 0, length);
    }
}

/// <summary>Source-generated log messages of the live-attach control channel.</summary>
internal static partial class TcpExporterLog
{
    [LoggerMessage(Level = LogLevel.Error,
        Message = "Profiler control: the receive thread failed; the connection is dropped, the engine and the listener keep running")]
    public static partial void ControlLoopFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Profiler control: the lease check failed; it retries next period")]
    public static partial void LeaseCheckFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Profiler control: {Peer} authenticated; it now controls the runtime")]
    public static partial void HelloAccepted(ILogger logger, string peer);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Profiler control: a hello from {Peer} was refused: {Reason}")]
    public static partial void HelloRefused(ILogger logger, string peer, string reason);
}
