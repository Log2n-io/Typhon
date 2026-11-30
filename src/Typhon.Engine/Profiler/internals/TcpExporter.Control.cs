using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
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

    /// <summary>The settings a launch config asks for.</summary>
    public static LiveControlSettings From(ProfilerLaunchConfig config) =>
        config == null ? Off : new LiveControlSettings(config.AllowControl, config.AllowNonLoopbackControl, config.ControlToken, config.ControlLeaseMs);

    /// <summary>The lease in milliseconds, the default applied.</summary>
    public int EffectiveLeaseMs => LeaseMs > 0 ? LeaseMs : ProfilerLaunchConfig.DefaultControlLeaseMs;
}

/// <summary>
/// The engine side of the live-attach control channel (ADR-078, design Runtime/17 §7.2–7.4): a receive thread per connection, the token, the lease, and
/// the <see cref="LiveFrameType.ControlState"/> the Workbench renders.
/// </summary>
/// <remarks>
/// <para>
/// <b>Opt-in, three gates.</b> <see cref="LiveControlSettings.AllowControl"/>; a loopback bind unless <see cref="LiveControlSettings.AllowNonLoopbackControl"/>
/// with a configured token; and a token — on loopback a fresh 256-bit one per start, written to <see cref="LiveControlTokenFile"/> for the bound port and
/// deleted at shutdown. A connection becomes the controller only by presenting it in a <see cref="LiveFrameType.ControlHello"/>; every other control frame is
/// ignored and counted (<see cref="IgnoredControlFrames"/>). With no runtime bound, or a second one, control is refused with a reason.
/// </para>
/// <para>
/// <b>The receive thread never blocks on the engine.</b> It calls <see cref="TyphonRuntime.RequestPause(ControlSource)"/>, never the draining
/// <c>Pause</c> (rule TC-05), and the other commands return at once. It polls its socket every <see cref="PollIntervalUs"/> µs, so a closed peer — a 0-byte
/// read — is noticed within that (AC 3.6), and pushes the state after the handshake, on every run-state change and every second.
/// </para>
/// <para>
/// <b>The lease (rule TC-06).</b> A hold a remote creates records the runtime's control generation. When the controller has been silent for the lease — no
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
    private LiveControlToken _controlToken;
    private bool _hasControlToken;
    private bool _tokenFileWritten;
    private string _tokenProblem;
    private int _boundPort;
    private Socket _controller;
    private bool _remoteHold;
    private int _remoteHoldGeneration;
    private long _leaseActivityTicks;
    private uint _lastAckSeq;
    private int _controlStateDirty;
    private long _ignoredControlFrames;
    private Timer _leaseTimer;

    /// <summary>
    /// Control frames ignored: control not allowed, no valid hello on this connection, or undecodable. A stat, like <see cref="DroppedFrames"/>.
    /// </summary>
    public long IgnoredControlFrames => Interlocked.Read(ref _ignoredControlFrames);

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
        if (!_hasControlToken)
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
    /// Resolves the token once the listener is bound: a fresh one in the per-user runtime directory on loopback, the configured one otherwise.
    /// </summary>
    private void InitializeControl()
    {
        _boundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        if (!_controlSettings.AllowControl)
        {
            return;
        }

        if (IPAddress.IsLoopback(_bindAddress))
        {
            try
            {
                _controlToken = LiveControlTokenFile.WriteNew(_boundPort);
                _hasControlToken = true;
                _tokenFileWritten = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _tokenProblem = $"The control token could not be written to {LiveControlTokenFile.PathFor(_boundPort)}: {ex.Message}";
            }
        }
        else if (_controlSettings.AllowNonLoopbackControl)
        {
            if (TryParseToken(_controlSettings.ControlToken, out var token))
            {
                _controlToken = token;
                _hasControlToken = true;
            }
            else
            {
                _tokenProblem = "A non-loopback bind needs Typhon:Profiler:ControlToken: 64 hexadecimal characters (256 bits).";
            }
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
    private void StartControlThread(Socket socket)
    {
        var thread = new Thread(() => ControlLoop(socket))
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
    private void ControlLoop(Socket socket)
    {
        var buffer = new byte[LiveControlProtocol.MaxInboundFrameBytes];
        var filled = 0;
        var lastSent = Stopwatch.GetTimestamp();
        var lastKey = StateKeyOf(socket);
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
                    if (!DrainFrames(socket, buffer, ref filled))
                    {
                        DisposeClient(socket);
                        break;
                    }
                }

                var now = Stopwatch.GetTimestamp();
                var key = StateKeyOf(socket);
                if (Interlocked.Exchange(ref _controlStateDirty, 0) == 1 || key != lastKey || now - lastSent >= StateResendTicks)
                {
                    SendControlState(socket);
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
        finally
        {
            OnControlConnectionEnded(socket);
        }
    }

    /// <summary>
    /// Decodes and executes every whole frame in the buffer. False when a frame claims more than <see cref="LiveControlProtocol.MaxInboundFrameBytes"/>.
    /// </summary>
    private bool DrainFrames(Socket socket, byte[] buffer, ref int filled)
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

            ExecuteFrame(socket, type, buffer.AsSpan(LiveStreamProtocol.FrameHeaderSize, length));
            filled -= total;
            if (filled > 0)
            {
                Buffer.BlockCopy(buffer, total, buffer, 0, filled);
            }
        }
        return true;
    }

    /// <summary>Executes one inbound frame. Every refusal is counted; the state is echoed after anything that executed.</summary>
    private void ExecuteFrame(Socket socket, LiveFrameType type, ReadOnlySpan<byte> payload)
    {
        if (!LiveControlProtocol.TryReadCommand(type, payload, out var command) || !IsControlAllowed(out _))
        {
            Interlocked.Increment(ref _ignoredControlFrames);
            return;
        }

        bool echo;
        lock (_controlLock)
        {
            echo = ExecuteLocked(socket, command);
        }
        if (echo)
        {
            SendControlState(socket);
        }
    }

    private bool ExecuteLocked(Socket socket, in LiveControlCommand command)
    {
        if (command.Type == LiveFrameType.ControlHello)
        {
            if (!command.Token.FixedTimeEquals(_controlToken))
            {
                Interlocked.Increment(ref _ignoredControlFrames);
                return false;
            }
            // A valid hello makes this connection the controller and reclaims the lease of a hold made before a reconnect.
            _controller = socket;
            _leaseActivityTicks = Stopwatch.GetTimestamp();
            return true;
        }

        if (!ReferenceEquals(_controller, socket))
        {
            Interlocked.Increment(ref _ignoredControlFrames);
            return false;
        }

        _leaseActivityTicks = Stopwatch.GetTimestamp();
        var runtime = _controlRuntime;
        try
        {
            switch (command.Type)
            {
                case LiveFrameType.LeasePing:
                    return false;

                case LiveFrameType.Pause:
                    // Never Pause(): it drains, and this thread must not block on the tick in flight (TC-05). The generation is the one captured with
                    // the hold, under the scheduler's lock: reading ControlGeneration afterwards would race every other control call (TC-06).
                    runtime.RequestPause(ControlSource.Remote, out var pauseGeneration);
                    _remoteHold = true;
                    _remoteHoldGeneration = pauseGeneration;
                    break;

                case LiveFrameType.Resume:
                    runtime.Resume(ControlSource.Remote);
                    _remoteHold = false;
                    break;

                case LiveFrameType.Step:
                    // The generation the step was set up under, captured with it (TC-06); the hold the step reaches carries it.
                    var step = runtime.Step((int)command.Steps, ControlSource.Remote, out var stepGeneration);
                    // Nobody awaits it: observe a fault (a stop or a fault while stepping) so it never surfaces as an unobserved task exception.
                    _ = step.ContinueWith(static t => _ = t.Exception, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
                    _remoteHold = true;
                    _remoteHoldGeneration = stepGeneration;
                    break;

                case LiveFrameType.SetScale:
                    runtime.TimeScale = command.Scale;
                    if (_remoteHold)
                    {
                        // The remote's own change bumped the generation: the hold is still the one it created. The ONE remaining non-atomic read —
                        // there is no scale setter returning its generation yet. Its window is the two lines here: an application control call
                        // landing in it is recorded as the remote's, and the release then still refuses an application Pause (the hold's source
                        // is no longer Remote). Pause and Step capture theirs atomically.
                        _remoteHoldGeneration = runtime.ControlGeneration;
                    }
                    break;
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or ObjectDisposedException or InvalidOperationException)
        {
            // A scale above MaxTimeScale, a runtime already disposed: the command is refused, the connection lives.
            Interlocked.Increment(ref _ignoredControlFrames);
        }

        _lastAckSeq = command.Seq;
        return true;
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

    private void OnLeaseTimer(object _)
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
            _remoteHold = false;
            runtime = _controlRuntime;
            generation = _remoteHoldGeneration;
        }

        try
        {
            // TC-06: resumes only the hold the remote created, and only if nothing changed it since; an application's pause is left alone.
            runtime.ReleaseRemoteLease(generation);
        }
        catch (ObjectDisposedException)
        {
            // The runtime went away first.
        }
        Volatile.Write(ref _controlStateDirty, 1);
    }

    /// <summary>
    /// What a pushed state is compared on: a change in any of these is sent at once. The tick number is not part of it — it changes every tick.
    /// </summary>
    private (LiveRunState RunState, LiveControlFlags Flags, double Scale, int StepsPending) StateKeyOf(Socket socket)
    {
        var state = BuildControlState(socket, includeAchieved: false);
        return (state.RunState, state.Flags, state.Scale, (int)state.StepsPending);
    }

    /// <summary>The state as this connection sees it: the controller flag is per connection.</summary>
    private LiveControlState BuildControlState(Socket socket, bool includeAchieved = true)
    {
        var allowed = IsControlAllowed(out var reason);
        TyphonRuntime runtime;
        bool controller;
        uint ack;
        lock (_controlLock)
        {
            runtime = _secondRuntimeSeen ? null : _controlRuntime;
            controller = socket != null && ReferenceEquals(_controller, socket);
            ack = _lastAckSeq;
        }

        var flags = LiveControlFlags.None;
        if (allowed)
        {
            flags |= LiveControlFlags.Allowed;
        }
        if (controller && allowed)
        {
            flags |= LiveControlFlags.Controller;
        }

        if (runtime == null)
        {
            return new LiveControlState(LiveRunState.NotStarted, flags, 0, 1.0, 0, 0, (uint)_controlSettings.EffectiveLeaseMs, ack, reason);
        }

        var runState = runtime.RunState;
        if (runState is RunState.Stopped or RunState.Faulted)
        {
            flags |= LiveControlFlags.Terminal;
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
            reason);
    }

    /// <summary>The ControlState frame for <paramref name="socket"/>.</summary>
    private byte[] BuildControlStateFrame(Socket socket)
    {
        var state = BuildControlState(socket);
        var frame = new byte[LiveControlProtocol.ControlStateFrameBytes(state.Reason)];
        LiveControlProtocol.WriteControlState(frame, state);
        return frame;
    }

    /// <summary>Sends the state on the (non-blocking) client socket, through the shared send path.</summary>
    private void SendControlState(Socket socket)
    {
        var frame = BuildControlStateFrame(socket);
        TrySendAll(socket, frame, 0, frame.Length);
    }
}
