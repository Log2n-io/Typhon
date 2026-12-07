using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using K4os.Compression.LZ4;
using Typhon.Profiler;

namespace Typhon.Engine.Internals;

/// <summary>
/// <see cref="IProfilerExporter"/> that streams typed-event record batches over TCP to a single connected client (typically the browser-based
/// profiler viewer).
/// </summary>
/// <remarks>
/// <para>
/// <b>Framing:</b> <see cref="LiveStreamProtocol"/> envelopes. On connect, the exporter sends an <see cref="LiveFrameType.Init"/> frame whose
/// payload is the v3 file header + system / archetype / component-type tables (identical binary format to the file writer). Subsequent batches
/// are sent as <see cref="LiveFrameType.Block"/> frames: <see cref="TraceBlockEncoder.BlockHeaderSize"/> + LZ4-compressed record bytes.
/// </para>
/// <para>
/// <b>Single-client model:</b> listens on one port, accepts one client at a time, rejects additional connections.
/// </para>
/// <para>
/// <b>Non-blocking sends:</b> after the initial Init frame is delivered in blocking mode, the socket is switched to non-blocking. Subsequent
/// sends treat <see cref="SocketError.WouldBlock"/> as a drop — the exporter thread never blocks on a slow client.
/// </para>
/// </remarks>
internal sealed partial class TcpExporter : ResourceNode, IProfilerExporter, IMetricSource
{
    private readonly int _port;
    private readonly IPAddress _bindAddress;
    private readonly int _liveConnectTimeoutMs;
    private readonly ManualResetEventSlim _firstClientConnected = new(false);
    private TcpListener _listener;
    private Thread _acceptThread;
    private bool _shutdown;
    private Socket _client;
    private long _droppedFrames;

    private byte[] _compressedBuffer;
    private byte[] _frameBuffer;
    private ProfilerSessionMetadata _metadata;

    private bool _disposed;
    private bool _shutdownFrameSent;

    /// <summary>
    /// Stopwatch timestamp of the last catch-up ThreadInfo block sent from <see cref="ProcessBatch"/>. Drives a 1 Hz
    /// re-emit of all currently-claimed slots' ThreadInfo records, backstopping any single-batch losses (WouldBlock,
    /// pre-_client_set window). Read/written only from the consumer thread that calls ProcessBatch — no lock needed.
    /// Initial value 0 forces the first ProcessBatch after each connect to fire a catch-up immediately.
    /// </summary>
    private long _lastCatchupTicks;

    /// <summary>Stopwatch ticks per catch-up interval (1 second).</summary>
    private static readonly long CatchupIntervalTicks = Stopwatch.Frequency;

    /// <summary>
    /// Construct a TcpExporter listening on <paramref name="port"/> at <paramref name="bindAddress"/>.
    /// <see cref="IPAddress.Loopback"/> is the normal default supplied by <see cref="ProfilerLaunchConfig"/>; it is
    /// IPv4-only (<c>127.0.0.1</c>), matching the Workbench's current IPv4 attach path. Pass
    /// <paramref name="liveConnectTimeoutMs"/> &gt; 0 to make <see cref="Initialize"/> block until the first client
    /// connects (or the timeout elapses) — gives the host an attach-the-viewer-before-startup window. <c>0</c>
    /// preserves the original async behavior: Initialize returns immediately, clients connect when they connect. <c>controlSettings</c> configures the
    /// control channel (ADR-078); <c>null</c> leaves it read-only.
    /// </summary>
    public TcpExporter(int port, IResource parent, int liveConnectTimeoutMs = 0, IPAddress bindAddress = null, LiveControlSettings controlSettings = null)
        : base("TcpExporter", ResourceType.Service, ValidatedParent(parent, () =>
        {
            if (liveConnectTimeoutMs < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(liveConnectTimeoutMs), "must be ≥ 0 (0 = don't wait)");
            }
        }))
    {
        _controlSettings = controlSettings ?? LiveControlSettings.Off;
        _port = port;
        _bindAddress = bindAddress ?? IPAddress.Loopback;
        _liveConnectTimeoutMs = liveConnectTimeoutMs;
        // Match <see cref="FileExporter"/>'s capacity — 64 gives the socket-send path ~16 MB of slack, enough to absorb a single// gcChurn-class burst
        // without drop-newest firing. Previously 4, which was too tight for any workload with multi-tick-spanning// I/O pressure. See FileExporter ctor for
        // why not 256.
        Queue = new ExporterQueue(64);
    }

    /// <summary>True if the first client has connected since startup. Stays true after the client disconnects (we only signal once).</summary>
    public bool HasClientEverConnected => _firstClientConnected.IsSet;

    /// <summary>The configured live-connect wait timeout in milliseconds (0 = no wait).</summary>
    public int LiveConnectTimeoutMs => _liveConnectTimeoutMs;

    /// <inheritdoc />
    public ExporterQueue Queue { get; }

    /// <summary>
    /// The exporter's lifecycle is owned by <see cref="TyphonProfiler"/> (attach → <c>Stop</c> drains then disposes it), not by the engine resource tree it
    /// is parented under for display. Returning <c>false</c> keeps a host's engine teardown from disposing it before the profiler's final drain.
    /// </summary>
    public override bool DisposeWithParent => false;

    /// <summary>Number of frames dropped because the socket was not write-ready or partially sent.</summary>
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

    /// <summary>
    /// Set when the Init frame carried empty static-structure sections because the populated ones would not fit under
    /// <see cref="LiveStreamProtocol.MaxFrameBytes"/>. The attach session then has no schema, exactly as it had none before #WB-01 — the only way to
    /// tell that branch from a genuinely empty schema is this flag.
    /// </summary>
    public bool SchemaOmittedFromInit { get; private set; }

    /// <summary>
    /// Payload size, in bytes, of an Init frame that is still over <see cref="LiveStreamProtocol.MaxFrameBytes"/> AFTER the schema was omitted; 0 when the
    /// frame is sendable.
    /// </summary>
    /// <remarks>
    /// Non-zero means attach cannot succeed at all against this engine, and the failure mode is silent and endless: the receiver rejects an over-long frame by
    /// declaring the stream malformed, the Workbench reconnects, and the same frame arrives again. Omitting the schema is the remedy for a large schema; it is
    /// no remedy for a large system/archetype/track/DAG set. Surfaced as state rather than a throw because refusing to start the exporter would take the
    /// engine's own trace file down with it, and a trace to disk is still worth having.
    /// </remarks>
    public long InitPayloadUnsendableBytes { get; private set; }

    /// <inheritdoc />
    public void Initialize(ProfilerSessionMetadata metadata)
    {
        _metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));

        _compressedBuffer = new byte[LZ4Codec.MaximumOutputSize(TraceRecordBatchPool.MaxPayloadBytes)];
        _frameBuffer = new byte[LiveStreamProtocol.FrameHeaderSize + TraceBlockEncoder.BlockHeaderSize + _compressedBuffer.Length];

        _listener = new TcpListener(_bindAddress, _port);
        _listener.Start(1);
        // The token is written for the BOUND port before any client can connect, so a Workbench never finds a listener without its token (ADR-078).
        InitializeControl();

        _acceptThread = new Thread(AcceptLoop)
        {
            Name = "TyphonProfilerTcpExporterAccept",
            IsBackground = true
        };
        _acceptThread.Start();

        // Synchronous "wait for first client" gate. The listener is up, the accept thread is running — both
        // necessary for a client to actually connect during this wait. Block on `_firstClientConnected` (Set
        // by AcceptLoop after `_client = socket`). The wait is a no-op when the timeout is 0.
        if (_liveConnectTimeoutMs > 0)
        {
            // We don't reach Stopwatch.Elapsed here for logging because the host owns logging — the
            // counterpart `HasClientEverConnected` after Initialize lets the host observe the outcome
            // (timeout vs. connected) and decide what to print.
            _firstClientConnected.Wait(_liveConnectTimeoutMs);
        }
    }

    /// <inheritdoc />
    public void ProcessBatch(TraceRecordBatch batch)
    {
        var client = _client;
        if (client == null || batch.PayloadBytes == 0)
        {
            return;
        }

        // Periodic catch-up backstop. The producer's one-shot ThreadInfo emit at AssignClaim time can be lost if its
        // batch hits a WouldBlock send or lands during the pre-_client_set window — the workbench then never learns
        // that slot's name and falls back to "Slot N". Re-emitting catch-up here at most once per second walks the
        // registry's OwnerThreadName cache (authoritative once AssignClaim completes) and re-ships ThreadInfo for
        // every active slot. Workbench's upsertThreadInfo is idempotent, so re-sends are no-ops once received.
        // Cost: ~600 bytes/sec while connected; runs on the consumer thread (same as the batch send below) so no
        // socket lock needed. Initial _lastCatchupTicks=0 forces an immediate fire on the first batch after connect,
        // backstopping the connect-time catch-up that ran in AcceptLoop before _client_set.
        var now = Stopwatch.GetTimestamp();
        if (now - _lastCatchupTicks > CatchupIntervalTicks)
        {
            var (catchupFrame, catchupLen) = BuildCatchupThreadInfoFrame();
            if (catchupFrame != null)
            {
                TrySendAll(client, catchupFrame, 0, catchupLen);
            }
            _lastCatchupTicks = now;
        }

        // Frame layout: [5B envelope][12B block header][LZ4-compressed records]
        var fb = _frameBuffer.AsSpan();
        var blockHeader = fb.Slice(LiveStreamProtocol.FrameHeaderSize, TraceBlockEncoder.BlockHeaderSize);
        var compressedSlot = fb[(LiveStreamProtocol.FrameHeaderSize + TraceBlockEncoder.BlockHeaderSize)..];

        var compressedSize = TraceBlockEncoder.EncodeBlock(
            batch.Payload.AsSpan(0, batch.PayloadBytes),
            batch.Count,
            compressedSlot,
            blockHeader);

        var payloadSize = TraceBlockEncoder.BlockHeaderSize + compressedSize;
        LiveStreamProtocol.WriteFrameHeader(fb, LiveFrameType.Block, payloadSize);

        TrySendAll(client, _frameBuffer, 0, LiveStreamProtocol.FrameHeaderSize + payloadSize);
    }

    /// <inheritdoc />
    public void Flush()
    {
        SendShutdownFrame();

        _shutdown = true;
        ShutdownControl();
        try { _listener?.Stop(); }
        catch
        {
            // ignored
        }

        _acceptThread?.Join(500);
    }

    /// <summary>
    /// Send the <see cref="LiveFrameType.Shutdown"/> envelope synchronously, switching the socket back to blocking mode for this one send. The
    /// hot-path uses non-blocking <see cref="TrySendAll"/>, which silently drops on <see cref="SocketError.WouldBlock"/> — fine for Block frames
    /// (the consumer's bounded queue absorbs back-pressure) but disastrous for the Shutdown signal. If the workbench misses Shutdown, it sees
    /// the socket close as "connection lost" and enters the reconnect loop forever. Idempotent — second call no-ops.
    /// </summary>
    private void SendShutdownFrame()
    {
        if (_shutdownFrameSent)
        {
            return;
        }
        _shutdownFrameSent = true;

        var client = _client;
        if (client == null)
        {
            return;
        }

        var shutdownFrame = new byte[LiveStreamProtocol.FrameHeaderSize];
        LiveStreamProtocol.WriteFrameHeader(shutdownFrame, LiveFrameType.Shutdown, 0);
        lock (_sendLock)
        {
            try
            {
                client.Blocking = true;
                client.SendTimeout = 500;
                client.Send(shutdownFrame, 0, shutdownFrame.Length, SocketFlags.None);
            }
            catch
            {
                // Best-effort — peer may already be gone or the socket may be in a bad state.
            }
        }
    }

    /// <inheritdoc />
    void IDisposable.Dispose() => Dispose(true);

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (disposing)
        {
            _shutdown = true;
            // Belt-and-suspenders: if Flush wasn't called (e.g. owner skipped Stop and went straight to Dispose),
            // still try to deliver the Shutdown envelope before tearing down the socket.
            SendShutdownFrame();
            ShutdownControl();
            var client = Interlocked.Exchange(ref _client, null);
            if (client != null)
            {
                try { client.Shutdown(SocketShutdown.Both); }
                catch
                {
                    // ignored
                }

                try { client.Close(); }
                catch
                {
                    // ignored
                }
            }
            try { _listener?.Stop(); }
            catch
            {
                // ignored
            }

            _acceptThread?.Join(2000);
            try { Queue?.Dispose(); }
            catch
            {
                // ignored
            }
            try { _firstClientConnected.Dispose(); }
            catch
            {
                // ignored
            }
        }
        base.Dispose(disposing);
    }

    private void TrySendAll(Socket client, byte[] buffer, int offset, int length)
    {
        // Two threads send on the client — the exporter thread (blocks) and the control thread (control states) — so every send is serialised. The
        // socket is non-blocking, so the lock is held for one bounded send.
        lock (_sendLock)
        {
            TrySendAllLocked(client, buffer, offset, length);
        }
    }

    private void TrySendAllLocked(Socket client, byte[] buffer, int offset, int length)
    {
        try
        {
            var sent = client.Send(buffer, offset, length, SocketFlags.None, out var error);
            if (error == SocketError.Success && sent == length)
            {
                return;
            }

            if (error == SocketError.WouldBlock)
            {
                Interlocked.Increment(ref _droppedFrames);
                return;
            }
            Interlocked.Increment(ref _droppedFrames);
            DisposeClient(client);
        }
        catch (SocketException)
        {
            DisposeClient(client);
        }
        catch (ObjectDisposedException)
        {
            // CAS, not a plain store: a new client may already have replaced this one, and must not be clobbered by a stale send's failure (review 2).
            DisposeClient(client);
        }
    }

    private void DisposeClient(Socket expected)
    {
        if (Interlocked.CompareExchange(ref _client, null, expected) == expected)
        {
            try { expected.Close(); }
            catch
            {
                // ignored
            }
        }
    }

    private void AcceptLoop()
    {
        while (!_shutdown)
        {
            Socket socket;
            try
            {
                socket = _listener.AcceptSocket();
            }
            catch (SocketException) when (_shutdown) { break; }
            catch (ObjectDisposedException) { break; }

            socket.NoDelay = true;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

            if (_client != null)
            {
                try { socket.Close(); }
                catch
                {
                    // ignored
                }

                continue;
            }

            try
            {
                var connection = NewControlConnection(socket);
                lock (_sendLock)
                {
                    SendHandshake(connection);
                }

                socket.Blocking = false;
                _client = socket;

                // Signal any synchronous-wait gate set up at Initialize time. Done AFTER `_client = socket` so a
                // host that observes HasClientEverConnected and starts emitting can be sure ProcessBatch will
                // see a non-null client. ManualResetEventSlim.Set is idempotent — second connect doesn't re-block.
                _firstClientConnected.Set();

                // The control channel (ADR-078): one receive thread per connection, dying with it.
                StartControlThread(connection);
            }
            catch (SocketException)
            {
                try { socket.Close(); }
                catch
                {
                    // ignored
                }
            }
        }
    }

    /// <summary>
    /// The handshake, in blocking mode, before the socket is exposed to the exporter thread: Init, the source-location frames, a ThreadInfo catch-up, then the
    /// control state — sent right after the handshake whether or not control is allowed, so a Workbench learns what this engine offers (ADR-078).
    /// </summary>
    private void SendHandshake(ControlConnection connection)
    {
        var socket = connection.Socket;
        var initPayload = BuildInitPayload();
        var frameBuffer = new byte[LiveStreamProtocol.FrameHeaderSize + initPayload.Length];
        LiveStreamProtocol.WriteFrameHeader(frameBuffer.AsSpan(), LiveFrameType.Init, initPayload.Length);
        initPayload.CopyTo(frameBuffer.AsSpan(LiveStreamProtocol.FrameHeaderSize));

        socket.SendTimeout = 5000;
        socket.Send(frameBuffer);

        // #302 Phase 4: send the FileTable + SourceLocationManifest frames once during the init handshake.
        // No-op when the generated SourceLocations table is empty (zero attributed sites).
        // Sent BEFORE the catch-up block so the client has the manifest by the time spans start arriving.
        var (fileTableFrame, slManifestFrame) = BuildSourceLocationFrames();
        if (fileTableFrame != null)
        {
            socket.Send(fileTableFrame);
        }
        if (slManifestFrame != null)
        {
            socket.Send(slManifestFrame);
        }

        // Before switching to non-blocking (and before exposing _client to ProcessBatch), send a catch-up Block frame
        // carrying a synthetic ThreadInfo record for every currently-claimed slot. Without this, mid-session live
        // connections never see the one-shot ThreadInfo records emitted when each worker claimed its slot — those
        // were silently dropped by ProcessBatch while _client was null — and the viewer has no slot→name mapping,
        // which leaves lanes unlabeled and the UI unable to lay out span tracks. ProcessBatch fires another catch-up
        // every ~1 s as a backstop for any slots claimed during the window between this scan and `_client = socket`,
        // and for any later batch drops that wipe out a slot's one-shot ThreadInfo record.
        var (catchupFrame, catchupLen) = BuildCatchupThreadInfoFrame();
        if (catchupFrame != null)
        {
            socket.Send(catchupFrame, 0, catchupLen, SocketFlags.None);
        }

        var (stateFrame, stateLength) = WriteControlStateFrame(connection);
        socket.Send(stateFrame, 0, stateLength, SocketFlags.None);
    }

    /// <summary>
    /// #302 Phase 4: build the optional FileTable + SourceLocationManifest frames sent during the init handshake.
    /// Returns (null, null) when the generated <c>SourceLocations</c> table is empty (zero attributed sites).
    /// Each frame's payload mirrors the corresponding <c>.typhon-trace</c> trailer section MINUS the magic constants (the LiveFrameType byte already identifies
    /// the section). See claude/design/Profiler/10-profiler-source-attribution.md §4.7.
    /// </summary>
    private static (byte[] FileTableFrame, byte[] ManifestFrame) BuildSourceLocationFrames()
    {
        // Merged manifest: compile-time call sites + runtime-resolved system entries from
        // RuntimeSourceLocationManifest (populated by DagScheduler's constructor).
        var (files, entries) = RuntimeSourceLocationManifest.BuildMerged();
        if (files.Length == 0 || entries.Length == 0)
        {
            return (null, null);
        }

        // FileTable frame payload: [u32 entryCount][per entry: u16 fileId, u16 pathLen, UTF-8 bytes]
        byte[] fileTableFrame;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, false))
        {
            bw.Write((uint)files.Length);
            for (ushort i = 0; i < files.Length; i++)
            {
                bw.Write(i);
                var bytes = Encoding.UTF8.GetBytes(files[i] ?? string.Empty);
                var len = (ushort)Math.Min(bytes.Length, ushort.MaxValue);
                bw.Write(len);
                bw.Write(bytes, 0, len);
            }
            bw.Flush();
            var payload = ms.ToArray();
            fileTableFrame = new byte[LiveStreamProtocol.FrameHeaderSize + payload.Length];
            LiveStreamProtocol.WriteFrameHeader(fileTableFrame.AsSpan(), LiveFrameType.FileTable, payload.Length);
            payload.CopyTo(fileTableFrame.AsSpan(LiveStreamProtocol.FrameHeaderSize));
        }

        // SourceLocationManifest frame payload: [u32 entryCount][per entry: u16 id, u16 fileId, u32 line, u8 kind, u8 methodLen, UTF-8 method bytes]
        byte[] manifestFrame;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, false))
        {
            bw.Write((uint)entries.Length);
            foreach (var e in entries)
            {
                bw.Write(e.Id);
                bw.Write(e.FileId);
                bw.Write(e.Line);
                bw.Write(e.Kind);
                var bytes = Encoding.UTF8.GetBytes(e.Method ?? string.Empty);
                var len = (byte)Math.Min(bytes.Length, 255);
                bw.Write(len);
                bw.Write(bytes, 0, len);
            }
            bw.Flush();
            var payload = ms.ToArray();
            manifestFrame = new byte[LiveStreamProtocol.FrameHeaderSize + payload.Length];
            LiveStreamProtocol.WriteFrameHeader(manifestFrame.AsSpan(), LiveFrameType.SourceLocationManifest, payload.Length);
            payload.CopyTo(manifestFrame.AsSpan(LiveStreamProtocol.FrameHeaderSize));
        }

        return (fileTableFrame, manifestFrame);
    }

    /// <summary>
    /// Build the INIT frame payload — identical layout to the leading sections of a <c>.typhon-trace</c> file: header + system defs
    /// + archetype table + component type table + tracks table + DAGs table + the six v7 static-structure sections (schema).
    /// </summary>
    private byte[] BuildInitPayload()
    {
        using var ms = new MemoryStream();

        var header = new TraceFileHeader
        {
            Magic = TraceFileHeader.MagicValue,
            Version = TraceFileHeader.CurrentVersion,
            Flags = 0,
            TimestampFrequency = _metadata.StopwatchFrequency,
            BaseTickRate = _metadata.BaseTickRate,
            WorkerCount = (byte)_metadata.WorkerCount,
            SystemCount = (ushort)_metadata.Systems.Length,
            ArchetypeCount = (ushort)_metadata.Archetypes.Length,
            ComponentTypeCount = (ushort)_metadata.ComponentTypes.Length,
            TrackCount = (ushort)_metadata.Tracks.Length,
            DagCount = (ushort)_metadata.Dags.Length,
            CreatedUtcTicks = _metadata.StartedUtc.Ticks,
            SamplingSessionStartQpc = _metadata.SamplingSessionStartQpc,
            // Capture identity (v12, #614). A live-attach stream has no close, so the close-time fields (TsnMax / DurationTicks / TickCount) stay 0 — the
            // client already knows the session is open-ended and reads duration from the live stream itself.
            DatabaseId = _metadata.DatabaseId,
            TsnMin = _metadata.TsnAtStart,
            SchemaFingerprint = _metadata.SchemaFingerprint,
        };
        header.SetDatabaseName(_metadata.DatabaseName);
        ms.Write(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in header, 1)));

        using var bw = new BinaryWriter(ms, Encoding.UTF8, true);

        // System definitions
        bw.Write((ushort)_metadata.Systems.Length);
        foreach (var sys in _metadata.Systems)
        {
            bw.Write(sys.Index);
            WriteShortString(bw, sys.Name);
            bw.Write(sys.Type);
            bw.Write(sys.Priority);
            bw.Write(sys.IsParallel);
            bw.Write(sys.TierFilter);

            bw.Write((byte)sys.Predecessors.Length);
            foreach (var pred in sys.Predecessors)
            {
                bw.Write(pred);
            }

            bw.Write((byte)sys.Successors.Length);
            foreach (var succ in sys.Successors)
            {
                bw.Write(succ);
            }

            WriteShortString(bw, sys.PhaseName ?? string.Empty);
            bw.Write(sys.IsExclusivePhase);
            WriteStringArray(bw, sys.Reads);
            WriteStringArray(bw, sys.ReadsFresh);
            WriteStringArray(bw, sys.ReadsSnapshot);
            WriteStringArray(bw, sys.AdditionalReads);
            WriteStringArray(bw, sys.Writes);
            WriteStringArray(bw, sys.SideWrites);
            WriteStringArray(bw, sys.WritesEvents);
            WriteStringArray(bw, sys.ReadsEvents);
            WriteStringArray(bw, sys.WritesResources);
            WriteStringArray(bw, sys.ReadsResources);
            WriteStringArray(bw, sys.ExplicitAfter);
            WriteStringArray(bw, sys.ExplicitBefore);

            // Track→DAG hierarchy (v11+) — trailing DagId ushort.
            bw.Write(sys.DagId);
        }

        // Archetype table
        bw.Write((ushort)_metadata.Archetypes.Length);
        foreach (var a in _metadata.Archetypes)
        {
            bw.Write(a.ArchetypeId);
            WriteShortString(bw, a.Name);
            bw.Write(a.RoutingId);  // v12 (#614) — must match TraceFileWriter.WriteArchetypes; the client walks this table positionally
        }

        // Component type table
        bw.Write((ushort)_metadata.ComponentTypes.Length);
        foreach (var c in _metadata.ComponentTypes)
        {
            bw.Write(c.ComponentTypeId);
            WriteShortString(bw, c.Name);
        }

        // Tracks table (v11+, #354) — top level of the Track→DAG hierarchy. Mirrors TraceFileWriter.WriteTracks.
        bw.Write((ushort)_metadata.Tracks.Length);
        foreach (var t in _metadata.Tracks)
        {
            WriteShortString(bw, t.Name ?? string.Empty);
            bw.Write(t.OrderIndex);
            WriteStringArray(bw, t.Tags);
        }

        // DAGs table (v11+, #354) — mirrors TraceFileWriter.WriteDags.
        bw.Write((ushort)_metadata.Dags.Length);
        foreach (var d in _metadata.Dags)
        {
            bw.Write(d.Id);
            WriteShortString(bw, d.Name ?? string.Empty);
            bw.Write(d.TrackIndex);
            WriteStringArray(bw, d.PhaseNames);
        }

        // v7 static-structure tables (#WB-01). The TCP init frame mirrors the source-file layout exactly so receivers can wrap the bytes in a
        // TraceFileReader, which is why these six sections go through TraceFileWriter rather than being hand-mirrored here: a divergence in this
        // method is not a bug in this method, it is a decode failure in the Workbench, and the tables above have already had to carry
        // "must match TraceFileWriter" comments to stay honest. The writer is deliberately not disposed — its Dispose would close `ms`, which
        // still owes us its bytes — and every section writer flushes, so nothing is buffered when the last one returns.
        bw.Flush();
        var staticSectionsStart = ms.Position;
        var staticWriter = new TraceFileWriter(ms);
        staticWriter.WriteComponentDefinitions(_metadata.ComponentDefinitions);
        staticWriter.WriteArchetypeDefinitions(_metadata.ArchetypeDefinitions);
        staticWriter.WriteIndexCatalog(_metadata.IndexCatalog);
        staticWriter.WriteRuntimeConfig(_metadata.RuntimeConfig);
        staticWriter.WriteEventQueueCatalog(_metadata.EventQueues);
        staticWriter.WriteResourceGraphSnapshot(_metadata.ResourceGraphNodes);

        // A receiver refuses a frame longer than LiveStreamProtocol.MaxFrameBytes and treats it as a malformed stream, so an engine whose schema
        // does not fit must send the schema-less Init it used to send rather than a frame that drops the connection. Attach then degrades to what
        // it was before this change — the Workbench's existing "schema unavailable for this session type" state — instead of failing to attach at
        // all. SchemaOmittedFromInit is how a test sees which branch ran; nothing else can tell them apart from the outside.
        // The predicate is the RECEIVER's, over the payload alone: `AttachSessionRuntime`'s read loop rejects on `length > MaxFrameBytes` where `length` is
        // the payload it is about to read, so measuring the header in here made the producer five bytes stricter than the consumer while a comment on the
        // other side claimed the two checked the same thing. Five bytes never mattered; two subtly different predicates around one shared constant would.
        if (ms.Length > LiveStreamProtocol.MaxFrameBytes)
        {
            ms.SetLength(staticSectionsStart);
            ms.Position = staticSectionsStart;
            staticWriter.WriteEmptyStaticStructures();
            SchemaOmittedFromInit = true;

            // Omitting the schema is only a remedy when the REST of the Init fits. If the header plus the system, archetype, component-type, track and DAG
            // tables alone exceed the limit, this still returns a frame the receiver will refuse, and because it refuses by declaring the stream malformed
            // the Workbench drops the connection, reconnects, and is handed the identical frame — forever, with nothing in either log saying why. That is the
            // one outcome worse than failing to carry the schema, so it is stated once, loudly, at the point the size is known.
            // Assigned unconditionally, so a later Initialize with smaller metadata clears it. Setting it only on the over-limit branch made the property
            // contradict its own summary ("0 when the frame is sendable"): once raised it stayed raised for the exporter's life, so an operator reading it
            // after a reconnect that succeeded saw a permanent "attach cannot succeed" that was no longer true.
            InitPayloadUnsendableBytes = ms.Length > LiveStreamProtocol.MaxFrameBytes ? ms.Length : 0;
        }

        return ms.ToArray();
    }

    private static void WriteStringArray(BinaryWriter bw, string[] values)
    {
        if (values == null)
        {
            bw.Write((ushort)0);
            return;
        }
        bw.Write((ushort)values.Length);
        for (var i = 0; i < values.Length; i++)
        {
            WriteShortString(bw, values[i] ?? string.Empty);
        }
    }

    /// <summary>
    /// Encode a Block frame containing a synthetic ThreadInfo record for every currently-claimed slot, reading
    /// <see cref="ThreadSlot.OwnerManagedThreadId"/> + <see cref="ThreadSlot.OwnerThreadName"/> from the registry.
    /// Returns <c>(null, 0)</c> if no slots qualify (registry empty, or every active slot is mid-flight in
    /// <c>AssignClaim</c> with <c>OwnerManagedThreadId == 0</c>).
    /// </summary>
    /// <remarks>
    /// Called from two paths: (1) <see cref="AcceptLoop"/> on client accept (sent synchronously while the socket is
    /// still blocking) — covers slots active at connect time; (2) <see cref="ProcessBatch"/> on a 1 Hz cadence (sent
    /// non-blocking via <see cref="TrySendAll"/>) — backstops slots whose producer-side ThreadInfo emit was lost in
    /// a dropped batch (WouldBlock or pre-_client_set window). Workbench's upsert is idempotent, so re-sends are
    /// harmless once received.
    /// </remarks>
    private static (byte[] Frame, int Length) BuildCatchupThreadInfoFrame()
    {
        var scanLimit = ThreadSlotRegistry.HighWaterMark;
        if (scanLimit == 0)
        {
            return (null, 0);
        }

        // Allocate generously — 256 max slots × 273 bytes (12+4+2+255 name cap) = ~70 KB worst case. Heap-allocated
        // (vs. stackalloc) because this runs at most 1 Hz and keeps the stack frame small.
        var rawScratch = new byte[ThreadSlotRegistry.MaxSlots * 273];
        var writePos = 0;
        var recordCount = 0;
        var timestamp = Stopwatch.GetTimestamp();

        for (var i = 0; i < scanLimit; i++)
        {
            var state = ThreadSlotRegistry.GetSlotState(i);
            if (!ThreadSlotRegistry.IsDrainable(state))
            {
                continue;
            }

            var slot = ThreadSlotRegistry.GetSlot(i);
            var managedThreadId = slot.OwnerManagedThreadId;
            if (managedThreadId == 0)
            {
                continue; // AssignClaim still mid-flight — producer will emit its own ThreadInfo
            }

            var name = slot.OwnerThreadName;
            var kind = slot.OwnerThreadKind;
            var nameBytes = name != null ? Encoding.UTF8.GetBytes(name) : Array.Empty<byte>();
            if (nameBytes.Length > 255)
            {
                nameBytes = nameBytes.AsSpan(0, 255).ToArray(); // defensive cap; pathological for a thread name
            }

            var recordSize = ThreadInfoEventCodec.ComputeSize(nameBytes.Length);
            if (writePos + recordSize > rawScratch.Length)
            {
                break;
            }

            ThreadInfoEventCodec.WriteThreadInfo(rawScratch.AsSpan(writePos), (byte)i, timestamp, managedThreadId, nameBytes, kind, out var bytesWritten);
            writePos += bytesWritten;
            recordCount++;
        }

        if (recordCount == 0)
        {
            return (null, 0);
        }

        // Same framing as ProcessBatch: [frame header][block header][LZ4 compressed records].
        var maxCompressed = LZ4Codec.MaximumOutputSize(writePos);
        var frame = new byte[LiveStreamProtocol.FrameHeaderSize + TraceBlockEncoder.BlockHeaderSize + maxCompressed];
        var blockHeader = frame.AsSpan(LiveStreamProtocol.FrameHeaderSize, TraceBlockEncoder.BlockHeaderSize);
        var compressedSlot = frame.AsSpan(LiveStreamProtocol.FrameHeaderSize + TraceBlockEncoder.BlockHeaderSize);

        var compressedSize = TraceBlockEncoder.EncodeBlock(rawScratch.AsSpan(0, writePos), recordCount, compressedSlot, blockHeader);
        var payloadSize = TraceBlockEncoder.BlockHeaderSize + compressedSize;
        LiveStreamProtocol.WriteFrameHeader(frame.AsSpan(), LiveFrameType.Block, payloadSize);

        return (frame, LiveStreamProtocol.FrameHeaderSize + payloadSize);
    }

    private static void WriteShortString(BinaryWriter bw, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
        var len = (byte)Math.Min(bytes.Length, 255);
        bw.Write(len);
        bw.Write(bytes, 0, len);
    }
}
