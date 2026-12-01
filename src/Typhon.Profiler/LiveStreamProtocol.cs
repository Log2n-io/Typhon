using System;
using System.Buffers.Binary;

namespace Typhon.Profiler;

/// <summary>
/// Frame envelope for the Tracy-style profiler's live TCP stream. Each frame: <c>[u8 type][u32 length][payload length bytes]</c>.
/// </summary>
/// <remarks>
/// The live stream carries the same content as the file format but delivered incrementally: <c>Init</c> sends the file header + metadata tables,
/// <c>Block</c> sends one compressed record block per consumer drain, <c>Shutdown</c> signals end-of-session.
/// </remarks>
public static class LiveStreamProtocol
{
    /// <summary>Size of the frame header in bytes: 1 (type) + 4 (length) = 5.</summary>
    public const int FrameHeaderSize = 5;

    /// <summary>
    /// The largest frame a receiver accepts, header included. A longer one is a malformed stream, not a big message: the length field is the only thing a
    /// reader has to trust before it allocates, so an unbounded value is an allocation an attacker — or a corrupted socket — chooses. It lives here rather
    /// than in one reader because it binds BOTH ends: a producer that writes a larger frame is not sending a message a reader merely declines, it is
    /// dropping the connection. The Init frame is the only one that can approach it (it carries the whole schema), and <c>TcpExporter</c> checks against
    /// this constant before sending.
    /// </summary>
    public const int MaxFrameBytes = 8 * 1024 * 1024;

    /// <summary>Write a frame header into <paramref name="destination"/>.</summary>
    public static void WriteFrameHeader(Span<byte> destination, LiveFrameType type, int payloadLength)
    {
        if (destination.Length < FrameHeaderSize)
        {
            throw new ArgumentException($"Buffer must be at least {FrameHeaderSize} bytes", nameof(destination));
        }
        destination[0] = (byte)type;
        BinaryPrimitives.WriteInt32LittleEndian(destination[1..], payloadLength);
    }

    /// <summary>Read a frame header from <paramref name="source"/>.</summary>
    public static (LiveFrameType Type, int PayloadLength) ReadFrameHeader(ReadOnlySpan<byte> source)
    {
        if (source.Length < FrameHeaderSize)
        {
            throw new ArgumentException($"Buffer must be at least {FrameHeaderSize} bytes", nameof(source));
        }
        var type = (LiveFrameType)source[0];
        var length = BinaryPrimitives.ReadInt32LittleEndian(source[1..]);
        return (type, length);
    }
}

/// <summary>Frame kinds in the live TCP stream.</summary>
public enum LiveFrameType : byte
{
    /// <summary>Session init: file header + system / archetype / component type tables.</summary>
    Init = 1,

    /// <summary>One compressed block of typed records. Payload = <see cref="TraceBlockEncoder.BlockHeaderSize"/> + LZ4-compressed bytes.</summary>
    Block = 2,

    /// <summary>Session end.</summary>
    Shutdown = 3,

    /// <summary>
    /// File-table frame (#302, Phase 4 of profiler-source-attribution): interned source-file paths.
    /// Sent once during the init handshake before any Block frames; payload is identical to the
    /// FileTable section of <c>.typhon-trace</c> files (u32 entryCount, then per-entry: u16 fileId,
    /// u16 pathLen, UTF-8 path bytes). Absent when the engine has no source attribution to report.
    /// See claude/design/Profiler/10-profiler-source-attribution.md §4.7.
    /// </summary>
    FileTable = 4,

    /// <summary>
    /// SourceLocationManifest frame (#302, Phase 4): id → (fileId, line, kind, method) entries.
    /// Sent once during the init handshake immediately after the FileTable. Payload is identical to the
    /// SourceLocationManifest section of <c>.typhon-trace</c> files. No delta frames during the session —
    /// the table is fixed at compile time (per design §4.4).
    /// </summary>
    SourceLocationManifest = 5,

    /// <summary>
    /// Engine→Workbench control state (ADR-078): run state, flags, tick, scale, steps pending, lease, the sequence it answers and a reason. Sent right
    /// after the handshake frames, on every change and about once a second. An older Workbench skips it as an unknown frame; an older engine never sends
    /// it, which is how a Workbench recognises an engine that cannot be controlled. Payload: <see cref="LiveControlProtocol.WriteControlState"/>.
    /// </summary>
    ControlState = 6,

    // ── Workbench → engine (ADR-078). The high-bit range keeps them disjoint from every engine→Workbench frame. Payloads in LiveControlProtocol. ──

    /// <summary>Workbench→engine: <c>u16 version, bytes32 token</c>. Authenticates the connection; re-sent on every reconnect (the lease reclaim).</summary>
    ControlHello = 0x81,

    /// <summary>Workbench→engine: <c>u32 seq</c>. Hold the engine at the next fenced tick boundary.</summary>
    Pause = 0x82,

    /// <summary>Workbench→engine: <c>u32 seq</c>. Release a hold.</summary>
    Resume = 0x83,

    /// <summary>Workbench→engine: <c>u32 seq, u32 n</c>. Execute exactly <c>n</c> ticks, then hold.</summary>
    Step = 0x84,

    /// <summary>Workbench→engine: <c>u32 seq, f64 scale</c>. Set the time scale; <c>+∞</c> is unpaced.</summary>
    SetScale = 0x85,

    /// <summary>Workbench→engine: empty. Keeps a remote hold's lease alive; sent every 2 s while controlling.</summary>
    LeasePing = 0x86,
}
