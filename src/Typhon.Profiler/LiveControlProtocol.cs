using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace Typhon.Profiler;

/// <summary>
/// The engine's run state as it travels on the live-attach control channel (ADR-078). The byte values are pinned: the engine's own
/// <c>RunState</c> enum uses the same numbers, and this library does not depend on the engine type, so neither side can renumber alone.
/// </summary>
public enum LiveRunState : byte
{
    /// <summary>The runtime was created but not started.</summary>
    NotStarted = 0,

    /// <summary>Ticking at its paced rate.</summary>
    Running = 1,

    /// <summary>Held at a fenced tick boundary.</summary>
    Paused = 2,

    /// <summary>Executing a step budget; returns to <see cref="Paused"/> when it reaches zero.</summary>
    Stepping = 3,

    /// <summary>Shut down. Terminal.</summary>
    Stopped = 4,

    /// <summary>A tick aborted or a fence failed. Terminal.</summary>
    Faulted = 5,
}

/// <summary>Flag bits of a <see cref="LiveFrameType.ControlState"/> frame.</summary>
[Flags]
public enum LiveControlFlags : byte
{
    /// <summary>No flag set.</summary>
    None = 0,

    /// <summary>The engine accepts control on this connection (opt-in key set, bind allowed). Without it the channel is read-only.</summary>
    Allowed = 1,

    /// <summary>This connection proved it holds a valid token in its <see cref="LiveFrameType.ControlHello"/>, so its commands are executed.</summary>
    Controller = 2,

    /// <summary>The run state is terminal (<see cref="LiveRunState.Stopped"/> or <see cref="LiveRunState.Faulted"/>); no command can change it.</summary>
    Terminal = 4,

    /// <summary>
    /// The command this state acknowledges (<see cref="LiveControlState.AckSeq"/>) was refused — a scale outside the engine's range, a runtime already
    /// stopped — or, with <see cref="LiveControlState.AckSeq"/> 0 on a connection that is not the controller, its hello was (a wrong token, an unknown
    /// version); <see cref="LiveControlState.Reason"/> says why. Clear when it executed.
    /// </summary>
    Refused = 8,

    /// <summary>
    /// The engine is held by a hold this connection's controller created and nothing has changed since: the hold its lease will release if the
    /// controller goes silent. Clear for an application's pause, so a Workbench warns "disconnect resumes" only when it would.
    /// </summary>
    RemoteHold = 16,

    /// <summary>
    /// Control is off by configuration (<c>Typhon:Profiler:AllowControl</c> unset): the opt-in default, not a fault. A Workbench shows a plain live
    /// attach for it, and keeps "control unavailable" for an engine that tried to allow control and could not (a malformed token, a second runtime…).
    /// </summary>
    Off = 32,

    /// <summary>
    /// With <see cref="Refused"/>, on the state answering a hello: the hello's proof matched no token — as opposed to a refusal for another reason (an
    /// unknown protocol version), which <see cref="LiveControlState.Reason"/> states.
    /// </summary>
    BadToken = 64,
}

/// <summary>
/// The engine's control state, as carried by a <see cref="LiveFrameType.ControlState"/> frame. Sent right after the handshake, on every change
/// and about once a second.
/// </summary>
/// <param name="RunState">The engine's run state.</param>
/// <param name="Flags">Allowed / controller / terminal.</param>
/// <param name="TickNumber">The engine's current tick number.</param>
/// <param name="Scale">The requested time scale; <see cref="double.PositiveInfinity"/> means unpaced.</param>
/// <param name="AchievedScale">The time scale measured over the engine's telemetry window.</param>
/// <param name="StepsPending">Steps still to execute.</param>
/// <param name="LeaseMs">The remote-hold lease, in milliseconds.</param>
/// <param name="AckSeq">The sequence number of the last command this state answers; 0 when none.</param>
/// <param name="Reason">Why control is not allowed, or why the acknowledged command (or the hello) was refused, or empty.</param>
/// <param name="MaxTimeScale">The engine's <c>RuntimeOptions.MaxTimeScale</c>: it accepts a time scale in [1/max, max], or +∞.</param>
/// <param name="Nonce">This connection's challenge: 32 random bytes, fresh per connection, the same in every state it sends. The hello answers it
/// with <see cref="LiveControlProtocol.ComputeHelloMac"/>, so the token itself never travels and a captured hello cannot be replayed on another
/// connection. All zero when control is off.</param>
public readonly record struct LiveControlState(
    LiveRunState RunState,
    LiveControlFlags Flags,
    long TickNumber,
    double Scale,
    double AchievedScale,
    uint StepsPending,
    uint LeaseMs,
    uint AckSeq,
    string Reason,
    double MaxTimeScale = LiveControlProtocol.DefaultMaxTimeScale,
    LiveControlToken Nonce = default)
{
    /// <summary>The engine accepts control on this connection.</summary>
    public bool IsAllowed => (Flags & LiveControlFlags.Allowed) != 0;

    /// <summary>This connection is the authenticated controller.</summary>
    public bool IsController => (Flags & LiveControlFlags.Controller) != 0;

    /// <summary>The run state is terminal.</summary>
    public bool IsTerminal => (Flags & LiveControlFlags.Terminal) != 0;

    /// <summary>The acknowledged command was refused; <see cref="Reason"/> says why.</summary>
    public bool IsRefused => (Flags & LiveControlFlags.Refused) != 0;

    /// <summary>The engine is held by this controller's own, still-unchanged hold.</summary>
    public bool IsRemoteHold => (Flags & LiveControlFlags.RemoteHold) != 0;

    /// <summary>Control is off by configuration: the opt-in default.</summary>
    public bool IsOff => (Flags & LiveControlFlags.Off) != 0;

    /// <summary>This state answers a hello whose proof matched no token.</summary>
    public bool IsBadToken => (Flags & LiveControlFlags.BadToken) != 0;
}

/// <summary>
/// A 256-bit value with no heap allocation: the control token, a connection's challenge nonce, or the hello's HMAC-SHA256 over that nonce.
/// </summary>
[InlineArray(LiveControlProtocol.TokenBytes)]
public struct LiveControlToken : IEquatable<LiveControlToken>
{
    private byte _element0;

    /// <summary>
    /// Value equality, so the records that carry a token (<see cref="LiveControlState"/>, <see cref="LiveControlCommand"/>) compare by value — the runtime
    /// refuses the built-in <c>ValueType.Equals</c> on an inline array. Not constant-time: compare secrets with <see cref="FixedTimeEquals"/>.
    /// </summary>
    public readonly bool Equals(LiveControlToken other) => ((ReadOnlySpan<byte>)this).SequenceEqual((ReadOnlySpan<byte>)other);

    /// <inheritdoc />
    public override readonly bool Equals(object obj) => obj is LiveControlToken other && Equals(other);

    /// <inheritdoc />
    public override readonly int GetHashCode()
    {
        var hash = new HashCode();
        hash.AddBytes((ReadOnlySpan<byte>)this);
        return hash.ToHashCode();
    }

    /// <summary>Builds a token from exactly <see cref="LiveControlProtocol.TokenBytes"/> bytes.</summary>
    public static LiveControlToken From(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != LiveControlProtocol.TokenBytes)
        {
            throw new ArgumentException($"A control token is exactly {LiveControlProtocol.TokenBytes} bytes.", nameof(bytes));
        }
        var token = new LiveControlToken();
        bytes.CopyTo(token);
        return token;
    }

    /// <summary>Constant-time comparison, so a wrong token leaks nothing about the right one through timing.</summary>
    public readonly bool FixedTimeEquals(in LiveControlToken other)
        => CryptographicOperations.FixedTimeEquals(
            (ReadOnlySpan<byte>)this,
            (ReadOnlySpan<byte>)other);
}

/// <summary>One decoded Workbench→engine control frame.</summary>
/// <param name="Type">One of <see cref="LiveFrameType.ControlHello"/> … <see cref="LiveFrameType.LeasePing"/>.</param>
/// <param name="Seq">The command's sequence number (Pause, Resume, Step, SetScale); 0 otherwise.</param>
/// <param name="Steps">The step count (Step only).</param>
/// <param name="Scale">The requested scale (SetScale only); <see cref="double.PositiveInfinity"/> is unpaced.</param>
/// <param name="Version">The protocol version (ControlHello only).</param>
/// <param name="Mac">HMAC-SHA256(token, the connection's nonce) (ControlHello only): the proof the peer holds the token, never the token itself.</param>
public readonly record struct LiveControlCommand(LiveFrameType Type, uint Seq, uint Steps, double Scale, ushort Version, LiveControlToken Mac);

/// <summary>
/// Encode / decode helpers for the live-attach control channel (ADR-078, design Runtime/17 §7.3). Frames use the
/// <see cref="LiveStreamProtocol"/> envelope (<c>[u8 type][u32 length][payload]</c>), little-endian, strings as <c>u16 length + UTF-8</c>.
/// </summary>
/// <remarks>
/// <para>
/// Workbench→engine frames use the high-bit range of <see cref="LiveFrameType"/> so they can never be mistaken for an engine→Workbench frame. They
/// are a separate protocol from the replication wire's <c>Typhon.Protocol.MessageTypes</c>: same byte values, different socket.
/// </para>
/// <para>
/// Decoders are strict: a payload whose length is not exactly the frame type's is malformed, as is a step count of 0 or above
/// <see cref="int.MaxValue"/>, or a scale that is NaN or not positive. A receiver closes the connection on any inbound frame larger than
/// <see cref="MaxInboundFrameBytes"/> before reading its payload, so the peer never chooses an allocation.
/// </para>
/// </remarks>
public static class LiveControlProtocol
{
    /// <summary>
    /// The control protocol version a <see cref="LiveFrameType.ControlHello"/> carries. 2: the hello carries HMAC-SHA256(token, nonce) instead of the
    /// token, and the state carries the nonce and the engine's max time scale. An engine refuses any other version with a reason.
    /// </summary>
    public const ushort Version = 2;

    /// <summary>Size of the control token: 256 bits.</summary>
    public const int TokenBytes = 32;

    /// <summary>
    /// The largest Workbench→engine frame a receiver accepts, header included. The largest legal one, <see cref="LiveFrameType.ControlHello"/>, is
    /// <see cref="ControlHelloFrameBytes"/>; anything above this is a malformed or hostile stream and closes the connection.
    /// </summary>
    public const int MaxInboundFrameBytes = 64;

    /// <summary>Payload size of <see cref="LiveFrameType.ControlHello"/>: <c>u16 version, bytes32 mac</c>.</summary>
    public const int ControlHelloPayloadBytes = 2 + TokenBytes;

    /// <summary>Payload size of <see cref="LiveFrameType.Pause"/> and <see cref="LiveFrameType.Resume"/>: <c>u32 seq</c>.</summary>
    public const int SeqPayloadBytes = 4;

    /// <summary>Payload size of <see cref="LiveFrameType.Step"/>: <c>u32 seq, u32 n</c>.</summary>
    public const int StepPayloadBytes = 8;

    /// <summary>Payload size of <see cref="LiveFrameType.SetScale"/>: <c>u32 seq, f64 scale</c>.</summary>
    public const int SetScalePayloadBytes = 12;

    /// <summary>Payload size of <see cref="LiveFrameType.LeasePing"/>: empty.</summary>
    public const int LeasePingPayloadBytes = 0;

    /// <summary>Whole-frame size of <see cref="LiveFrameType.ControlHello"/>.</summary>
    public const int ControlHelloFrameBytes = LiveStreamProtocol.FrameHeaderSize + ControlHelloPayloadBytes;

    /// <summary>Whole-frame size of <see cref="LiveFrameType.Pause"/> / <see cref="LiveFrameType.Resume"/>.</summary>
    public const int SeqFrameBytes = LiveStreamProtocol.FrameHeaderSize + SeqPayloadBytes;

    /// <summary>Whole-frame size of <see cref="LiveFrameType.Step"/>.</summary>
    public const int StepFrameBytes = LiveStreamProtocol.FrameHeaderSize + StepPayloadBytes;

    /// <summary>Whole-frame size of <see cref="LiveFrameType.SetScale"/>.</summary>
    public const int SetScaleFrameBytes = LiveStreamProtocol.FrameHeaderSize + SetScalePayloadBytes;

    /// <summary>Whole-frame size of <see cref="LiveFrameType.LeasePing"/>.</summary>
    public const int LeasePingFrameBytes = LiveStreamProtocol.FrameHeaderSize;

    /// <summary>Fixed part of a <see cref="LiveFrameType.ControlState"/> payload, before the reason's UTF-8 bytes.</summary>
    /// <remarks>
    /// <c>u8 runState, u8 flags, u64 tick, f64 scale, f64 achievedScale, u32 stepsPending, u32 leaseMs, u32 ackSeq, f64 maxTimeScale, bytes32 nonce,
    /// u16 reasonLength</c>.
    /// </remarks>
    public const int ControlStateFixedBytes = 1 + 1 + 8 + 8 + 8 + 4 + 4 + 4 + 8 + TokenBytes + 2;

    private const int MaxTimeScaleOffset = 38;
    private const int NonceOffset = 46;
    private const int ReasonLengthOffset = NonceOffset + TokenBytes;

    /// <summary>Whether <paramref name="type"/> is a Workbench→engine control frame.</summary>
    public static bool IsControlCommand(LiveFrameType type) => type >= LiveFrameType.ControlHello && type <= LiveFrameType.LeasePing;

    /// <summary>The exact payload size of a control command, or -1 when <paramref name="type"/> is not one.</summary>
    public static int CommandPayloadBytes(LiveFrameType type) => type switch
    {
        LiveFrameType.ControlHello => ControlHelloPayloadBytes,
        LiveFrameType.Pause or LiveFrameType.Resume => SeqPayloadBytes,
        LiveFrameType.Step => StepPayloadBytes,
        LiveFrameType.SetScale => SetScalePayloadBytes,
        LiveFrameType.LeasePing => LeasePingPayloadBytes,
        _ => -1,
    };

    // ── Workbench → engine ──────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Writes a <see cref="LiveFrameType.ControlHello"/> frame carrying <paramref name="mac"/> — <see cref="ComputeHelloMac"/> of the token over the
    /// nonce the engine sent in this connection's state. Returns the bytes written (<see cref="ControlHelloFrameBytes"/>).
    /// </summary>
    public static int WriteControlHello(Span<byte> destination, in LiveControlToken mac, ushort version = Version)
    {
        var payload = Header(destination, LiveFrameType.ControlHello, ControlHelloPayloadBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(payload, version);
        ((ReadOnlySpan<byte>)mac).CopyTo(payload[2..]);
        return ControlHelloFrameBytes;
    }

    /// <summary>
    /// The hello's proof: HMAC-SHA256 keyed by the control token over the connection's nonce. Both sides compute it — the Workbench to send, the engine to
    /// compare in constant time — so the token never crosses the wire and a hello is worthless on any other connection. Allocation-free.
    /// </summary>
    public static LiveControlToken ComputeHelloMac(in LiveControlToken token, in LiveControlToken nonce)
    {
        var mac = new LiveControlToken();
        HMACSHA256.HashData((ReadOnlySpan<byte>)token, (ReadOnlySpan<byte>)nonce, mac);
        return mac;
    }

    /// <summary>A fresh random nonce from the OS's cryptographic generator.</summary>
    public static LiveControlToken NewNonce()
    {
        var nonce = new LiveControlToken();
        RandomNumberGenerator.Fill(nonce);
        return nonce;
    }

    /// <summary>Writes a <see cref="LiveFrameType.Pause"/> frame. Returns the bytes written.</summary>
    public static int WritePause(Span<byte> destination, uint seq) => WriteSeq(destination, LiveFrameType.Pause, seq);

    /// <summary>Writes a <see cref="LiveFrameType.Resume"/> frame. Returns the bytes written.</summary>
    public static int WriteResume(Span<byte> destination, uint seq) => WriteSeq(destination, LiveFrameType.Resume, seq);

    /// <summary>Writes a <see cref="LiveFrameType.Step"/> frame. Returns the bytes written.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="steps"/> is 0 or above <see cref="int.MaxValue"/>.</exception>
    public static int WriteStep(Span<byte> destination, uint seq, uint steps)
    {
        if (steps == 0 || steps > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(steps), steps, "A step count is between 1 and int.MaxValue.");
        }
        var payload = Header(destination, LiveFrameType.Step, StepPayloadBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(payload, seq);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[4..], steps);
        return StepFrameBytes;
    }

    /// <summary>Writes a <see cref="LiveFrameType.SetScale"/> frame (<see cref="double.PositiveInfinity"/> = unpaced). Returns the bytes written.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="scale"/> is NaN or not positive.</exception>
    public static int WriteSetScale(Span<byte> destination, uint seq, double scale)
    {
        if (!IsValidScale(scale))
        {
            throw new ArgumentOutOfRangeException(nameof(scale), scale, "A time scale is positive, or +∞ for unpaced.");
        }
        var payload = Header(destination, LiveFrameType.SetScale, SetScalePayloadBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(payload, seq);
        BinaryPrimitives.WriteDoubleLittleEndian(payload[4..], scale);
        return SetScaleFrameBytes;
    }

    /// <summary>Writes a <see cref="LiveFrameType.LeasePing"/> frame. Returns the bytes written.</summary>
    public static int WriteLeasePing(Span<byte> destination)
    {
        Header(destination, LiveFrameType.LeasePing, LeasePingPayloadBytes);
        return LeasePingFrameBytes;
    }

    /// <summary>
    /// Decodes a control command payload (the bytes after the frame header). Returns false when the type is not a control command, the
    /// payload length is not the type's exact length, or a field is out of range.
    /// </summary>
    public static bool TryReadCommand(LiveFrameType type, ReadOnlySpan<byte> payload, out LiveControlCommand command)
    {
        command = default;
        var expected = CommandPayloadBytes(type);
        if (expected < 0 || payload.Length != expected)
        {
            return false;
        }

        switch (type)
        {
            case LiveFrameType.ControlHello:
            {
                var version = BinaryPrimitives.ReadUInt16LittleEndian(payload);
                command = new LiveControlCommand(type, 0, 0, 0, version, LiveControlToken.From(payload.Slice(2, TokenBytes)));
                return true;
            }
            case LiveFrameType.Pause:
            case LiveFrameType.Resume:
                command = new LiveControlCommand(type, BinaryPrimitives.ReadUInt32LittleEndian(payload), 0, 0, 0, default);
                return true;
            case LiveFrameType.Step:
            {
                var steps = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]);
                if (steps == 0 || steps > int.MaxValue)
                {
                    return false;
                }
                command = new LiveControlCommand(type, BinaryPrimitives.ReadUInt32LittleEndian(payload), steps, 0, 0, default);
                return true;
            }
            case LiveFrameType.SetScale:
            {
                var scale = BinaryPrimitives.ReadDoubleLittleEndian(payload[4..]);
                if (!IsValidScale(scale))
                {
                    return false;
                }
                command = new LiveControlCommand(type, BinaryPrimitives.ReadUInt32LittleEndian(payload), 0, scale, 0, default);
                return true;
            }
            case LiveFrameType.LeasePing:
                command = new LiveControlCommand(type, 0, 0, 0, 0, default);
                return true;
            default:
                return false;
        }
    }

    // ── Engine → Workbench ──────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Whole-frame size of a <see cref="LiveFrameType.ControlState"/> carrying <paramref name="reason"/>.</summary>
    public static int ControlStateFrameBytes(string reason)
        => LiveStreamProtocol.FrameHeaderSize + ControlStateFixedBytes + ReasonBytes(reason);

    /// <summary>Writes a <see cref="LiveFrameType.ControlState"/> frame. Returns the bytes written (<see cref="ControlStateFrameBytes"/>).</summary>
    public static int WriteControlState(Span<byte> destination, in LiveControlState state)
    {
        var reasonBytes = ReasonBytes(state.Reason);
        var payloadLength = ControlStateFixedBytes + reasonBytes;
        var payload = Header(destination, LiveFrameType.ControlState, payloadLength);
        payload[0] = (byte)state.RunState;
        payload[1] = (byte)state.Flags;
        BinaryPrimitives.WriteInt64LittleEndian(payload[2..], state.TickNumber);
        BinaryPrimitives.WriteDoubleLittleEndian(payload[10..], state.Scale);
        BinaryPrimitives.WriteDoubleLittleEndian(payload[18..], state.AchievedScale);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[26..], state.StepsPending);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[30..], state.LeaseMs);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[34..], state.AckSeq);
        BinaryPrimitives.WriteDoubleLittleEndian(payload[MaxTimeScaleOffset..], state.MaxTimeScale);
        var nonce = state.Nonce;
        ((ReadOnlySpan<byte>)nonce).CopyTo(payload[NonceOffset..]);
        BinaryPrimitives.WriteUInt16LittleEndian(payload[ReasonLengthOffset..], (ushort)reasonBytes);
        if (reasonBytes > 0)
        {
            Encoding.UTF8.GetBytes(state.Reason, payload[ControlStateFixedBytes..]);
        }
        return LiveStreamProtocol.FrameHeaderSize + payloadLength;
    }

    /// <summary>
    /// Decodes a <see cref="LiveFrameType.ControlState"/> payload. Returns false when it is shorter than its fixed part, its reason length disagrees
    /// with the payload length, or its run state is not a known value.
    /// </summary>
    public static bool TryReadControlState(ReadOnlySpan<byte> payload, out LiveControlState state)
    {
        state = default;
        if (payload.Length < ControlStateFixedBytes)
        {
            return false;
        }
        var runState = payload[0];
        if (runState > (byte)LiveRunState.Faulted)
        {
            return false;
        }
        var reasonLength = BinaryPrimitives.ReadUInt16LittleEndian(payload[ReasonLengthOffset..]);
        if (payload.Length != ControlStateFixedBytes + reasonLength)
        {
            return false;
        }
        var reason = reasonLength == 0 ? string.Empty : Encoding.UTF8.GetString(payload.Slice(ControlStateFixedBytes, reasonLength));
        state = new LiveControlState(
            (LiveRunState)runState,
            (LiveControlFlags)payload[1],
            BinaryPrimitives.ReadInt64LittleEndian(payload[2..]),
            BinaryPrimitives.ReadDoubleLittleEndian(payload[10..]),
            BinaryPrimitives.ReadDoubleLittleEndian(payload[18..]),
            BinaryPrimitives.ReadUInt32LittleEndian(payload[26..]),
            BinaryPrimitives.ReadUInt32LittleEndian(payload[30..]),
            BinaryPrimitives.ReadUInt32LittleEndian(payload[34..]),
            reason,
            BinaryPrimitives.ReadDoubleLittleEndian(payload[MaxTimeScaleOffset..]),
            LiveControlToken.From(payload.Slice(NonceOffset, TokenBytes)));
        return true;
    }

    /// <summary>A scale that can travel: positive and not NaN, or <see cref="double.PositiveInfinity"/> (unpaced). The engine narrows it further.</summary>
    public static bool IsValidScale(double scale) => scale > 0 && !double.IsNaN(scale);

    /// <summary>The engine's default <c>RuntimeOptions.MaxTimeScale</c>: the time scale an engine accepts is [1/max, max], or +∞.</summary>
    public const double DefaultMaxTimeScale = 64;

    /// <summary>Whether <paramref name="scale"/> is inside an engine's accepted range for <paramref name="maxTimeScale"/>: [1/max, max], or +∞.</summary>
    public static bool IsInEngineRange(double scale, double maxTimeScale = DefaultMaxTimeScale)
        => double.IsPositiveInfinity(scale) || (scale >= 1 / maxTimeScale && scale <= maxTimeScale);

    private static int ReasonBytes(string reason)
    {
        if (string.IsNullOrEmpty(reason))
        {
            return 0;
        }
        var count = Encoding.UTF8.GetByteCount(reason);
        if (count > ushort.MaxValue)
        {
            throw new ArgumentException($"A control-state reason is at most {ushort.MaxValue} UTF-8 bytes.", nameof(reason));
        }
        return count;
    }

    private static int WriteSeq(Span<byte> destination, LiveFrameType type, uint seq)
    {
        var payload = Header(destination, type, SeqPayloadBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(payload, seq);
        return SeqFrameBytes;
    }

    private static Span<byte> Header(Span<byte> destination, LiveFrameType type, int payloadLength)
    {
        var total = LiveStreamProtocol.FrameHeaderSize + payloadLength;
        if (destination.Length < total)
        {
            throw new ArgumentException($"A {type} frame needs {total} bytes.", nameof(destination));
        }
        LiveStreamProtocol.WriteFrameHeader(destination, type, payloadLength);
        return destination.Slice(LiveStreamProtocol.FrameHeaderSize, payloadLength);
    }
}

/// <summary>
/// The per-start control token file (ADR-078): <c>&lt;root&gt;/Typhon/runtime/control-&lt;boundPort&gt;.token</c> (on POSIX
/// <c>$XDG_RUNTIME_DIR/typhon/</c> when set), holding the token as 64 hex characters, readable by the user alone.
/// The engine writes it when it binds its live port and deletes it at shutdown; a local Workbench reads it to authenticate.
/// </summary>
/// <remarks>
/// The root follows <c>DatabaseRegistry.DefaultDirectory</c>'s resolution (LocalAppData on Windows; <c>$XDG_DATA_HOME</c>, falling back to
/// <c>~/.local/share</c>, elsewhere). It is resolved here rather than through that class because this library sits below <c>Typhon.Engine</c>
/// and both the engine and the Workbench need the same path. Whoever can read the user's local data directory can control the engine: the same
/// trust boundary as the Workbench's bootstrap token (ADR-048).
/// </remarks>
public static class LiveControlTokenFile
{
    /// <summary>Redirects the token directory away from <see cref="DefaultDirectory"/>. For tests.</summary>
    public static string DirectoryOverride { get; set; }

    /// <summary>
    /// Where a new token is written: the POSIX runtime directory (<see cref="RuntimeDirectory"/>) when there is one, otherwise the data directory
    /// (<see cref="DataDirectory"/>). A reader looks in both, in that order (<see cref="ReadDirectories"/>).
    /// </summary>
    public static string DefaultDirectory => RuntimeDirectory ?? DataDirectory;

    /// <summary>
    /// <c>$XDG_RUNTIME_DIR/typhon</c> on POSIX when the variable is set: per-user, mode 0700, tmpfs, cleared at logout — where a per-start secret belongs.
    /// <c>null</c> on Windows or without the variable.
    /// </summary>
    public static string RuntimeDirectory
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return null;
            }
            var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            return string.IsNullOrWhiteSpace(runtimeDir) ? null : Path.Combine(runtimeDir, "typhon");
        }
    }

    /// <summary><c>&lt;LocalAppData on Windows; $XDG_DATA_HOME, else ~/.local/share, on POSIX&gt;/Typhon/runtime</c>.</summary>
    public static string DataDirectory
    {
        get
        {
            string root;
            if (OperatingSystem.IsWindows())
            {
                root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            }
            else
            {
                var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
                root = !string.IsNullOrWhiteSpace(xdg)
                    ? xdg
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            }
            return Path.Combine(root, "Typhon", "runtime");
        }
    }

    /// <summary>
    /// Where a reader looks, in order: <see cref="DirectoryOverride"/> alone when set; otherwise the runtime directory (when there is one), then the data
    /// directory — an engine started without <c>$XDG_RUNTIME_DIR</c> (a service manager that sets none) and a Workbench started with it still meet.
    /// </summary>
    public static string[] ReadDirectories()
    {
        if (!string.IsNullOrWhiteSpace(DirectoryOverride))
        {
            return [DirectoryOverride];
        }
        var runtime = RuntimeDirectory;
        return runtime == null ? [DataDirectory] : [runtime, DataDirectory];
    }

    /// <summary><see cref="DirectoryOverride"/> when set, otherwise <see cref="DefaultDirectory"/>.</summary>
    public static string EffectiveDirectory => string.IsNullOrWhiteSpace(DirectoryOverride) ? DefaultDirectory : DirectoryOverride;

    /// <summary>The token file of the live listener bound to <paramref name="boundPort"/>.</summary>
    public static string PathFor(int boundPort) => Path.Combine(EffectiveDirectory, FileName(boundPort));

    /// <summary>
    /// Generates a fresh random token and writes it atomically (temporary file, then a move) for <paramref name="boundPort"/>, replacing any previous one.
    /// A file for the same port left in the other read directory is deleted: readers look in the runtime directory first, so a stale token there — an
    /// engine that crashed under a session with <c>$XDG_RUNTIME_DIR</c>, restarted by a service manager without it — would shadow this one.
    /// </summary>
    public static LiveControlToken WriteNew(int boundPort)
    {
        Span<byte> raw = stackalloc byte[LiveControlProtocol.TokenBytes];
        RandomNumberGenerator.Fill(raw);
        var token = LiveControlToken.From(raw);
        var path = PathFor(boundPort);
        WriteOwnerOnly(path, Convert.ToHexString(raw));
        foreach (var directory in ReadDirectories())
        {
            var other = Path.Combine(directory, FileName(boundPort));
            if (!string.Equals(Path.GetFullPath(other), Path.GetFullPath(path), StringComparison.Ordinal))
            {
                TryDelete(other);
            }
        }
        return token;
    }

    private static string FileName(int boundPort) => $"control-{boundPort}.token";

    /// <summary>
    /// Writes <paramref name="content"/> atomically (temporary file, then a move) so that only the current user can read it: on POSIX the directory is
    /// 0700 and the file 0600 from its creation — never world-readable, not even for the instant before a chmod. On Windows the per-user profile directory
    /// already carries an owner-only ACL. Shared by every per-user secret file (this token, the Workbench's bootstrap token).
    /// </summary>
    public static void WriteOwnerOnly(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            // CreateDirectory leaves an existing directory's mode alone: tighten one an older build created world-listable.
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var tmp = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        using (var stream = new FileStream(tmp, options))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
        {
            writer.Write(content);
        }
        if (!OperatingSystem.IsWindows())
        {
            // UnixCreateMode applies only when the file is created: a leftover .tmp from a crashed run keeps its old mode, so set it explicitly too.
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Reads the token for <paramref name="boundPort"/>: of the valid files in <see cref="ReadDirectories"/>, the most recently written — a stale one left
    /// by an earlier engine never shadows the fresh one, even when the writer could not see the other directory to delete it (an engine started without
    /// <c>$XDG_RUNTIME_DIR</c>). Directory order breaks a tie. False when no file is present, readable and 64 hex characters.
    /// </summary>
    public static bool TryRead(int boundPort, out LiveControlToken token)
    {
        token = default;
        var found = false;
        var newest = DateTime.MinValue;
        foreach (var directory in ReadDirectories())
        {
            var path = Path.Combine(directory, FileName(boundPort));
            if (!TryReadFile(path, out var candidate))
            {
                continue;
            }
            DateTime written;
            try
            {
                written = File.GetLastWriteTimeUtc(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (!found || written > newest)
            {
                token = candidate;
                newest = written;
                found = true;
            }
        }
        return found;
    }

    private static bool TryReadFile(string path, out LiveControlToken token)
    {
        token = default;
        string text;
        try
        {
            text = File.ReadAllText(path).Trim();
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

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

    /// <summary>Deletes the token file for <paramref name="boundPort"/>, if any. Never throws.</summary>
    public static void Delete(int boundPort) => TryDelete(PathFor(boundPort));

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
