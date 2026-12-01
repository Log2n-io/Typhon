using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Typhon.Profiler;

namespace Typhon.Workbench.Fixtures;

/// <summary>
/// The control responder (ADR-078, design Runtime/17 §7.5): an engine stand-in for the live-attach control channel, so Workbench tests and Playwright
/// canaries can pause, step and run without an engine.
/// </summary>
/// <remarks>
/// <para>
/// Off by default — <see cref="ControlResponder"/> unset is an engine that predates control: it sends no <see cref="LiveFrameType.ControlState"/> and
/// never reads the socket, which is exactly what an older engine does with the Workbench's control frames.
/// </para>
/// <para>
/// When on, it sends a <see cref="LiveFrameType.ControlState"/> right after Init, parses every inbound frame with <see cref="LiveControlProtocol"/>,
/// keeps a fake run state and echoes the state after each executed command (with its sequence as <c>ackSeq</c>) and every
/// <see cref="ControlStateInterval"/>. Like the engine, every state carries a nonce fresh per connection, and a connection is the controller once its
/// <see cref="LiveFrameType.ControlHello"/> carries HMAC-SHA256(<see cref="ControlToken"/>, nonce) under the current protocol version; the first hello
/// is answered (Controller or Refused), a second after a refusal closes the connection. Commands before that, or while <see cref="ControlAllowed"/> is
/// false, are ignored and counted. A remote hold is leased like the engine's: with no
/// <see cref="LiveFrameType.LeasePing"/>, hello or command for <see cref="LeaseMs"/>, the mock resumes — but only a hold a remote created.
/// </para>
/// <para>
/// The fake engine: <c>Pause</c> holds, <c>Resume</c> runs, <c>Step(n)</c> advances the tick by <c>n</c> at once and holds, <c>SetScale</c> stores the
/// scale. While running, the tick advances by one per <see cref="ControlStateInterval"/>, so "run" is observable.
/// </para>
/// </remarks>
public sealed partial class MockTcpProfilerServer
{
    private readonly object _controlLock = new();
    private readonly Stopwatch _leaseClock = Stopwatch.StartNew();
    private LiveRunState _runState = LiveRunState.Running;
    private long _controlTick;
    private double _timeScale = 1.0;
    private uint _lastAckSeq;
    private string _lastRefusal;
    private bool _remoteHold;
    private long _lastLeaseActivityMs;
    private TcpClient _controller;
    private int _helloCount;
    private int _leasePingCount;
    private int _ignoredControlFrames;
    private int _executedCommands;
    private int _controlStatesSent;
    private int _refusedHellos;

    // The current connection's challenge and hello count, like the engine's ControlConnection. Under _controlLock.
    private TcpClient _nonceClient;
    private LiveControlToken _nonce;
    private int _connectionHellos;
    private bool _connectionHelloRefused;

    /// <summary>Turns the control responder on. Must be set before <see cref="Start"/>.</summary>
    public bool ControlResponder { get; set; }

    /// <summary>Whether the fake engine accepts control (the engine's <c>AllowControl</c>). Default true.</summary>
    public bool ControlAllowed { get; set; } = true;

    /// <summary>
    /// While <see cref="ControlAllowed"/> is false: whether that is the engine's opt-in default (flagged <see cref="LiveControlFlags.Off"/>, default) or a
    /// misconfiguration the Workbench reports as "control unavailable" (false).
    /// </summary>
    public bool ControlOff { get; set; } = true;

    /// <summary>The <c>reason</c> a ControlState carries while <see cref="ControlAllowed"/> is false.</summary>
    public string ControlDisallowedReason { get; set; } = "control disabled (Typhon:Profiler:AllowControl)";

    /// <summary>
    /// The token a <see cref="LiveFrameType.ControlHello"/> must prove (32 bytes): its MAC must be HMAC-SHA256(token, this connection's nonce).
    /// <c>null</c> accepts any proof.
    /// </summary>
    public byte[] ControlToken { get; set; }

    /// <summary>When set, every hello is refused with this reason and NOT flagged a bad token — what an engine of another protocol version answers.</summary>
    public string HelloRefusalReason { get; set; }

    /// <summary>The engine's <c>RuntimeOptions.MaxTimeScale</c> the mock advertises and enforces. Default 64, the engine's default.</summary>
    public double MaxTimeScale { get; set; } = LiveControlProtocol.DefaultMaxTimeScale;

    /// <summary>Hellos refused: a wrong proof, an unknown version, or a second hello after a refusal.</summary>
    public int RefusedHellos => Volatile.Read(ref _refusedHellos);

    /// <summary>
    /// When set with <see cref="ControlResponder"/>, <see cref="Start"/> does what an engine does when it binds: writes a fresh token for the bound port
    /// through <see cref="LiveControlTokenFile"/> (and requires it), and disposal deletes the file. For the DEBUG fixture endpoint, whose Workbench reads the
    /// real per-user runtime directory.
    /// </summary>
    public bool WriteControlTokenFile { get; set; }

    /// <summary>The lease advertised and enforced, in milliseconds. Default 10 000, the engine's default.</summary>
    public uint LeaseMs { get; set; } = 10_000;

    /// <summary>How often the state is re-sent (and, while running, how often the fake tick advances). Default 1 s, the engine's cadence.</summary>
    public TimeSpan ControlStateInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The fake engine's run state.</summary>
    public LiveRunState RunState
    {
        get
        {
            lock (_controlLock)
            {
                return _runState;
            }
        }
    }

    /// <summary>The fake engine's tick number.</summary>
    public long ControlTickNumber
    {
        get
        {
            lock (_controlLock)
            {
                return _controlTick;
            }
        }
    }

    /// <summary>The fake engine's time scale (<see cref="double.PositiveInfinity"/> = unpaced).</summary>
    public double TimeScale
    {
        get
        {
            lock (_controlLock)
            {
                return _timeScale;
            }
        }
    }

    /// <summary>Valid hellos received.</summary>
    public int ControlHelloCount => Volatile.Read(ref _helloCount);

    /// <summary>Lease pings received from the controller.</summary>
    public int LeasePingCount => Volatile.Read(ref _leasePingCount);

    /// <summary>Control frames ignored: unauthenticated, disallowed, malformed or not a control command (the engine's <c>IgnoredControlFrames</c>).</summary>
    public int IgnoredControlFrames => Volatile.Read(ref _ignoredControlFrames);

    /// <summary>Pause / Resume / Step / SetScale commands executed.</summary>
    public int ExecutedControlCommands => Volatile.Read(ref _executedCommands);

    /// <summary>ControlState frames sent.</summary>
    public int ControlStatesSent => Volatile.Read(ref _controlStatesSent);

    /// <summary>
    /// Sets the run state as the application would (an app-initiated pause, a fault, a stop) and broadcasts it. Such a hold is not remote, so no lease
    /// ever releases it (TC-06).
    /// </summary>
    public void SetRunState(LiveRunState state)
    {
        lock (_controlLock)
        {
            _runState = state;
            _remoteHold = false;
        }
        _ = BroadcastControlStateAsync();
    }

    /// <summary>Called by the accept loop right after Init.</summary>
    private void OnControlConnectionStarted(TcpClient client, NetworkStream stream)
    {
        if (!ControlResponder)
        {
            return;
        }

        lock (_controlLock)
        {
            _nonceClient = client;
            _nonce = LiveControlProtocol.NewNonce();
            _connectionHellos = 0;
            _connectionHelloRefused = false;
        }
        _ = SendControlStateAsync(client, stream);
        _ = Task.Run(() => ControlReadLoopAsync(client, stream));
    }

    /// <summary>
    /// One server-level loop, not one per connection: the lease must keep running while no Workbench is connected, which is the case it exists for.
    /// </summary>
    private void StartControlTimer()
    {
        if (!ControlResponder)
        {
            return;
        }
        if (WriteControlTokenFile)
        {
            var token = LiveControlTokenFile.WriteNew(Port);
            ControlToken = ((ReadOnlySpan<byte>)token).ToArray();
        }
        _ = Task.Run(ControlTimerLoopAsync);
    }

    private void DeleteControlTokenFile()
    {
        if (ControlResponder && WriteControlTokenFile)
        {
            LiveControlTokenFile.Delete(Port);
        }
    }

    private bool IsCurrent(TcpClient client)
    {
        lock (_clientLock)
        {
            return ReferenceEquals(_client, client);
        }
    }

    private async Task ControlReadLoopAsync(TcpClient client, NetworkStream stream)
    {
        var header = new byte[LiveStreamProtocol.FrameHeaderSize];
        var payload = new byte[LiveControlProtocol.MaxInboundFrameBytes];
        try
        {
            while (!_cts.IsCancellationRequested && IsCurrent(client))
            {
                await stream.ReadExactlyAsync(header, _cts.Token).ConfigureAwait(false);
                var (type, length) = LiveStreamProtocol.ReadFrameHeader(header);
                if (length < 0 || LiveStreamProtocol.FrameHeaderSize + length > LiveControlProtocol.MaxInboundFrameBytes)
                {
                    // The engine closes on an oversized inbound frame rather than allocate what the peer asked for.
                    CloseClient(client);
                    return;
                }
                if (length > 0)
                {
                    await stream.ReadExactlyAsync(payload.AsMemory(0, length), _cts.Token).ConfigureAwait(false);
                }

                if (!LiveControlProtocol.TryReadCommand(type, payload.AsSpan(0, length), out var command))
                {
                    Interlocked.Increment(ref _ignoredControlFrames);
                    continue;
                }

                var echo = Execute(client, command, out var helloRefusal, out var close);
                if (close)
                {
                    CloseClient(client);
                    return;
                }
                if (echo)
                {
                    await SendControlStateAsync(client, stream, helloRefusal).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
        finally
        {
            lock (_controlLock)
            {
                if (ReferenceEquals(_controller, client))
                {
                    _controller = null;
                }
            }
        }
    }

    /// <summary>
    /// Applies one command. Returns whether the state must be echoed; <paramref name="helloRefusal"/> is the reason a refused hello is answered with
    /// (like the engine: flagged Refused, ack 0, this frame only); <paramref name="close"/> is a second hello after a refused one.
    /// </summary>
    private bool Execute(TcpClient client, in LiveControlCommand command, out string helloRefusal, out bool close)
    {
        helloRefusal = null;
        close = false;
        lock (_controlLock)
        {
            if (!ControlAllowed)
            {
                Interlocked.Increment(ref _ignoredControlFrames);
                return false;
            }

            if (command.Type == LiveFrameType.ControlHello)
            {
                var current = ReferenceEquals(_nonceClient, client);
                if (current && ++_connectionHellos > 1)
                {
                    Interlocked.Increment(ref _ignoredControlFrames);
                    if (_connectionHelloRefused)
                    {
                        Interlocked.Increment(ref _refusedHellos);
                        close = true;
                    }
                    return false;
                }
                if (HelloRefusalReason != null)
                {
                    helloRefusal = HelloRefusalReason;
                }
                else if (command.Version != LiveControlProtocol.Version)
                {
                    helloRefusal = $"Unsupported control protocol version {command.Version}: this engine speaks version {LiveControlProtocol.Version}.";
                }
                else if (ControlToken != null
                    && !command.Mac.FixedTimeEquals(LiveControlProtocol.ComputeHelloMac(LiveControlToken.From(ControlToken), current ? _nonce : default)))
                {
                    helloRefusal = HelloRefusal;
                }
                if (helloRefusal != null)
                {
                    _connectionHelloRefused = true;
                    Interlocked.Increment(ref _ignoredControlFrames);
                    Interlocked.Increment(ref _refusedHellos);
                    return true;
                }
                _controller = client;
                _lastLeaseActivityMs = _leaseClock.ElapsedMilliseconds;
                // Like the engine: a new session's acks start again, so a stale one never answers a new command.
                _lastAckSeq = 0;
                _lastRefusal = null;
                Interlocked.Increment(ref _helloCount);
                return true;
            }

            if (!ReferenceEquals(_controller, client))
            {
                Interlocked.Increment(ref _ignoredControlFrames);
                return false;
            }

            _lastLeaseActivityMs = _leaseClock.ElapsedMilliseconds;
            if (command.Type == LiveFrameType.LeasePing)
            {
                Interlocked.Increment(ref _leasePingCount);
                return false;
            }

            var terminal = _runState is LiveRunState.Stopped or LiveRunState.Faulted;
            // Like the engine: a command it cannot apply is answered, flagged Refused, with a reason — never acknowledged as if it ran.
            _lastRefusal = null;
            if (terminal && command.Type != LiveFrameType.SetScale)
            {
                _lastRefusal = "The runtime is stopped or faulted: no command can change it.";
            }
            else if (command.Type == LiveFrameType.SetScale && !LiveControlProtocol.IsInEngineRange(command.Scale, MaxTimeScale))
            {
                var max = MaxTimeScale;
                _lastRefusal = $"Time scale {command.Scale} refused: outside [1/{max}, {max}].";
            }
            switch (_lastRefusal == null ? command.Type : LiveFrameType.LeasePing)
            {
                case LiveFrameType.Pause when !terminal && _runState != LiveRunState.Paused:
                    _runState = LiveRunState.Paused;
                    _remoteHold = true;
                    break;
                case LiveFrameType.Resume when !terminal:
                    _runState = LiveRunState.Running;
                    _remoteHold = false;
                    break;
                case LiveFrameType.Step when !terminal:
                    _controlTick += command.Steps;
                    _runState = LiveRunState.Paused;
                    _remoteHold = true;
                    break;
                case LiveFrameType.SetScale:
                    _timeScale = command.Scale;
                    break;
            }
            _lastAckSeq = command.Seq;
            Interlocked.Increment(ref _executedCommands);
            return true;
        }
    }

    private async Task ControlTimerLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(ControlStateInterval, _cts.Token).ConfigureAwait(false);
                lock (_controlLock)
                {
                    if (_runState == LiveRunState.Running)
                    {
                        _controlTick++;
                    }
                    if (_remoteHold && _runState == LiveRunState.Paused
                        && _leaseClock.ElapsedMilliseconds - _lastLeaseActivityMs > LeaseMs)
                    {
                        // Lease expired: resume, but only the hold a remote created.
                        _runState = LiveRunState.Running;
                        _remoteHold = false;
                    }
                }
                await BroadcastControlStateAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task BroadcastControlStateAsync()
    {
        TcpClient client;
        lock (_clientLock)
        {
            client = _client;
        }
        if (client == null || !ControlResponder)
        {
            return;
        }
        try
        {
            await SendControlStateAsync(client, client.GetStream()).ConfigureAwait(false);
        }
        catch (InvalidOperationException) { /* includes ObjectDisposedException: the client went away */ }
    }

    /// <summary>The engine's answer to a refused hello (<c>TcpExporter.HelloRefusal</c>).</summary>
    public const string HelloRefusal = "The control token was refused: this connection stays read-only.";

    private async Task SendControlStateAsync(TcpClient client, NetworkStream stream, string refusalOverride = null)
    {
        LiveControlState state;
        lock (_controlLock)
        {
            var controller = ReferenceEquals(_controller, client);
            var refusal = refusalOverride ?? (controller ? _lastRefusal : null);
            var flags = LiveControlFlags.None;
            if (ControlAllowed)
            {
                flags |= LiveControlFlags.Allowed;
            }
            if (controller)
            {
                flags |= LiveControlFlags.Controller;
            }
            if (_runState is LiveRunState.Stopped or LiveRunState.Faulted)
            {
                flags |= LiveControlFlags.Terminal;
            }
            if (ControlAllowed && refusal != null)
            {
                flags |= LiveControlFlags.Refused;
            }
            if (!ControlAllowed && ControlOff)
            {
                flags |= LiveControlFlags.Off;
            }
            if (ReferenceEquals(refusalOverride, HelloRefusal))
            {
                flags |= LiveControlFlags.BadToken;
            }
            if (_remoteHold && _runState == LiveRunState.Paused)
            {
                flags |= LiveControlFlags.RemoteHold;
            }
            var reason = !ControlAllowed ? ControlDisallowedReason : refusal ?? string.Empty;
            state = new LiveControlState(_runState, flags, _controlTick, _timeScale, double.IsPositiveInfinity(_timeScale) ? 100 : _timeScale, 0, LeaseMs,
                controller ? _lastAckSeq : 0, reason, MaxTimeScale, ReferenceEquals(_nonceClient, client) ? _nonce : default);
        }

        var frame = new byte[LiveControlProtocol.ControlStateFrameBytes(state.Reason)];
        LiveControlProtocol.WriteControlState(frame, state);
        var payload = frame.AsSpan(LiveStreamProtocol.FrameHeaderSize).ToArray();
        try
        {
            await WriteLockedAsync(stream, LiveFrameType.ControlState, payload, _cts.Token).ConfigureAwait(false);
            Interlocked.Increment(ref _controlStatesSent);
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private void CloseClient(TcpClient client)
    {
        lock (_clientLock)
        {
            if (ReferenceEquals(_client, client))
            {
                _client = null;
                _clientConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        try { client.Close(); } catch { /* already gone */ }
    }
}
