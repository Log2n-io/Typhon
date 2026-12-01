using System.Text.Json.Serialization;

namespace Typhon.Workbench.Dtos.Profiler;

/// <summary>
/// In-process channel envelope for the profiler live SSE delta stream (#289 unified pipeline,
/// retyped for #308). The <see cref="Kind"/> field is the SSE event type carried on the wire as
/// <c>event: &lt;kind&gt;</c> — clients listen with <c>addEventListener(&lt;kind&gt;, ...)</c> and
/// receive the per-kind sub-object directly. <see cref="Kind"/> is <see cref="JsonIgnoreAttribute"/>'d
/// so it never appears in the JSON payload.
/// <list type="bullet">
///   <item><c>metadata</c> — <see cref="Metadata"/> non-null. Full snapshot, emitted on connect / reconnect.</item>
///   <item><c>tickSummariesAdded</c> — <see cref="TickSummaries"/> non-null. Every tick the builder finalized in the
///     last 100 ms, in order. Coalesced rather than one frame per tick because one frame per tick is one frame per
///     engine tick (48.8/s at <c>--hz 50</c>), and each one re-rendered the client's profiler tree.</item>
///   <item><c>chunkAdded</c> — <see cref="ChunkEntry"/> non-null. One per chunk the builder flushes.</item>
///   <item><c>threadInfoAdded</c> — <see cref="ThreadInfo"/> non-null. One per (slot, name) pair as workers claim slots.</item>
///   <item><c>globalMetricsUpdated</c> — <see cref="GlobalMetrics"/> non-null. ~1 Hz coalesced.</item>
///   <item><c>heartbeat</c> — <see cref="Status"/> non-null. Connection-state change or 5 s idle pulse.</item>
///   <item><c>shutdown</c> — emitted when the engine sends a Shutdown frame; clients render a final state.</item>
///   <item><c>control</c> — <see cref="Control"/> is the engine's echoed control state (ADR-078), or null when it is unknown (not connected, or
///     an engine that predates control). Sent on connect, on every change and with the engine's ~1 s resend.</item>
/// </list>
/// </summary>
public record LiveStreamEventDto(
    [property: JsonIgnore] string Kind,
    ProfilerMetadataDto Metadata = null,
    IReadOnlyList<TickSummaryDto> TickSummaries = null,
    ChunkManifestEntryDto ChunkEntry = null,
    GlobalMetricsDto GlobalMetrics = null,
    ThreadInfoDto ThreadInfo = null,
    string Status = null,
    CaptureStateDto CaptureState = null,
    ControlStateDto Control = null);

/// <summary>
/// One (slot → thread name + kind) mapping. Emitted via <c>threadInfoAdded</c> SSE delta as the engine's worker
/// threads claim slots and publish their managed thread name. Independent of chunk loading — the client doesn't
/// have to have fetched any chunk to know which slot is which thread.
/// </summary>
/// <remarks>
/// <see cref="Kind"/> is the wire-byte form of <c>Typhon.Profiler.ThreadKind</c> (Main=0, Worker=1, Pool=2,
/// Other=3). Encoded as a plain byte rather than an enum so the OpenAPI spec stays a primitive number type and
/// doesn't require client-side enum codegen for a stable wire contract.
/// </remarks>
public record ThreadInfoDto(byte ThreadSlot, string Name, int ManagedThreadId, byte Kind);
