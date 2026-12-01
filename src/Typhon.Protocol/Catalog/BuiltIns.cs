using System;

namespace Typhon.Protocol;

/// <summary>
/// The events the engine declares itself, at reserved indices 0–15 (W27): today one, <see cref="EventsLost"/>.
/// </summary>
public static class BuiltInEvents
{
    /// <summary>
    /// The name of the event that tells a session how many events it was never sent: the ones routed to it while it was skipped for longer than the event
    /// log keeps (09 § 11, D7). First in its frame's <c>EVENTS</c> block when present.
    /// </summary>
    public const string EventsLost = "EventsLost";

    /// <summary>The reserved index of <see cref="EventsLost"/>.</summary>
    public const int EventsLostIdx = 0;

    /// <summary>The <c>EventsLost</c> field carrying the count.</summary>
    public const string EventsLostCountField = "count";

    /// <summary>The scope token of an event addressed to one session: <c>EventsLost</c>, and an application's <c>RouteToSession</c> events.</summary>
    public const string SessionScope = "session";

    /// <summary>The reserved index of a built-in event, or −1 when <paramref name="name"/> is an application event.</summary>
    /// <param name="name">The event name.</param>
    /// <returns>The reserved index, or −1.</returns>
    public static int ReservedIdx(string name) => name == EventsLost ? EventsLostIdx : -1;

    /// <summary>Whether <paramref name="e"/> is shaped exactly as <see cref="CreateEventsLost"/> builds it: one <c>varu</c> field named <c>count</c>.</summary>
    /// <param name="e">An event named <see cref="EventsLost"/>.</param>
    /// <returns><see langword="true"/> when the shape matches.</returns>
    public static bool HasEventsLostShape(CatalogEvent e) =>
        e.Fields is [{ Name: EventsLostCountField, Codec.Kind: CodecKind.Varu, Group: null, OnEnter: false, Enum: null }]
        && e.Scope == SessionScope;

    /// <summary>Builds the <c>EventsLost</c> event: one <c>varu</c> count.</summary>
    /// <returns>The event definition.</returns>
    public static CatalogEvent CreateEventsLost() => new()
    {
        Idx = EventsLostIdx,
        Name = EventsLost,
        Scope = SessionScope,
        Fields = [new CatalogField { Name = EventsLostCountField, Codec = new CatalogCodec { Kind = CodecKind.Varu } }],
    };
}

/// <summary>
/// The commands the engine itself understands (W27, W28). They sit in the catalog beside the application's, at reserved indices that never move.
/// </summary>
public static class BuiltInCommands
{
    /// <summary>The name of the client-supplied viewpoint footprint.</summary>
    public const string ClientRegion = "ClientRegion";

    /// <summary>The reserved index of <see cref="ClientRegion"/>.</summary>
    public const int ClientRegionIdx = 0;

    /// <summary>
    /// The name of a client's request for one key of an explicit group set (14 § 4, P13): <c>{u16 requestId, varu set, vari key, u8 op}</c>, answered in
    /// <c>SOURCES</c> by <c>SOURCE_APPLIED{requestId}</c> once the key is complete — or released — or by <c>SOURCE_ERROR{requestId, code}</c>.
    /// </summary>
    public const string SubscribeRequest = "SubscribeRequest";

    /// <summary>The reserved index of <see cref="SubscribeRequest"/>.</summary>
    public const int SubscribeRequestIdx = 1;

    /// <summary>The <c>SubscribeRequest</c> field the client chose to recognise the answer by.</summary>
    public const string SubscribeRequestIdField = "requestId";

    /// <summary>The <c>SubscribeRequest</c> field naming the group set, by its index in the catalog's <c>groupSets</c>.</summary>
    public const string SubscribeSetField = "set";

    /// <summary>The <c>SubscribeRequest</c> field carrying the key, as a 64-bit integer.</summary>
    public const string SubscribeKeyField = "key";

    /// <summary>The <c>SubscribeRequest</c> field saying what to do with the key: <see cref="SubscribeOp"/> or <see cref="UnsubscribeOp"/>.</summary>
    public const string SubscribeOpField = "op";

    /// <summary>The <c>op</c> that asks for the key. 0 is no operation and refused.</summary>
    public const byte SubscribeOp = 1;

    /// <summary><c>SubscribeRequest</c>'s sustained rate, per second.</summary>
    public const int SubscribeRatePerSec = 5;

    /// <summary>
    /// The fewest and the most requests a <c>SubscribeRequest</c> burst admits. A server sets it to the keys a session may hold of a set, so a client that
    /// subscribes all of them at once — at login — is admitted in one tick; the sustained rate is fixed.
    /// </summary>
    public const int MinSubscribeBurst = 5;

    /// <inheritdoc cref="MinSubscribeBurst"/>
    public const int MaxSubscribeBurst = 1024;

    /// <summary>The <c>op</c> that gives the key back.</summary>
    public const byte UnsubscribeOp = 2;

    /// <summary>Whether <paramref name="command"/> is shaped as <see cref="CreateSubscribeRequest"/> builds it, for any burst it admits.</summary>
    /// <param name="command">A command named <see cref="SubscribeRequest"/>.</param>
    /// <returns><see langword="true"/> when the shape matches.</returns>
    public static bool HasSubscribeRequestShape(CatalogCommand command)
    {
        var fields = command.Fields ?? [];
        var requestId = Array.Find(fields, f => f?.Name == SubscribeRequestIdField)?.Codec;
        var set = Array.Find(fields, f => f?.Name == SubscribeSetField)?.Codec;
        var key = Array.Find(fields, f => f?.Name == SubscribeKeyField)?.Codec;
        var op = Array.Find(fields, f => f?.Name == SubscribeOpField)?.Codec;
        return fields.Length == 4
            && command.Delivery == CatalogCommand.QueuedDelivery
            && command.Rate is { PerSec: SubscribeRatePerSec, Burst: >= MinSubscribeBurst and <= MaxSubscribeBurst }
            && requestId?.Kind == CodecKind.U16
            && set?.Kind == CodecKind.Varu
            && key?.Kind == CodecKind.Vari64
            && op?.Kind == CodecKind.U8
            && Array.TrueForAll(fields, f => f is { Group: null, OnEnter: false, Enum: null });
    }

    /// <summary>Builds the <c>SubscribeRequest</c> command: every request kept, in order, 5 a second past a burst of <paramref name="burst"/>.</summary>
    /// <param name="burst">The burst, <see cref="MinSubscribeBurst"/> to <see cref="MaxSubscribeBurst"/>; the engine's is the keys a session may hold of a set.</param>
    /// <returns>The command definition.</returns>
    public static CatalogCommand CreateSubscribeRequest(int burst = MinSubscribeBurst)
    {
        if (burst is < MinSubscribeBurst or > MaxSubscribeBurst)
        {
            throw new ArgumentOutOfRangeException(nameof(burst), burst, $"A SubscribeRequest burst is {MinSubscribeBurst} to {MaxSubscribeBurst}.");
        }

        return CreateSubscribeRequestOf(burst);
    }

    private static CatalogCommand CreateSubscribeRequestOf(int burst) => new()
    {
        Idx = SubscribeRequestIdx,
        Name = SubscribeRequest,
        Delivery = CatalogCommand.QueuedDelivery,
        Rate = new CatalogCommandRate { PerSec = SubscribeRatePerSec, Burst = burst },
        Fields =
        [
            new CatalogField { Name = SubscribeRequestIdField, Codec = new CatalogCodec { Kind = CodecKind.U16 } },
            new CatalogField { Name = SubscribeSetField, Codec = new CatalogCodec { Kind = CodecKind.Varu } },
            new CatalogField { Name = SubscribeKeyField, Codec = new CatalogCodec { Kind = CodecKind.Vari64 } },
            new CatalogField { Name = SubscribeOpField, Codec = new CatalogCodec { Kind = CodecKind.U8 } },
        ],
    };

    /// <summary>The fewest vertices a flat world's region may carry: a triangle.</summary>
    public const int MinRegionVertices = 3;

    /// <summary>The fewest vertices a deep world's region may carry: a tetrahedron (10 § 6).</summary>
    public const int MinRegionVertices3 = 4;

    /// <summary>The fewest vertices a region may carry over a position codec of <paramref name="dims"/> axes.</summary>
    /// <param name="dims">2 or 3.</param>
    /// <returns><see cref="MinRegionVertices"/> or <see cref="MinRegionVertices3"/>.</returns>
    public static int MinVertices(int dims) => dims == 3 ? MinRegionVertices3 : MinRegionVertices;

    /// <summary>The most footprint vertices a region may carry: a horizon-clipped frustum needs 5–8, 16 is headroom.</summary>
    public const int MaxRegionVertices = 16;

    /// <summary>The <c>ClientRegion</c> field carrying the convex footprint polygon.</summary>
    public const string RegionVerticesField = "vertices";

    /// <summary>The <c>ClientRegion</c> field carrying the viewpoint altitude, in metres.</summary>
    public const string RegionAltitudeField = "altitudeM";

    /// <summary>The <c>ClientRegion</c> field carrying the client's byte budget, in KiB per second.</summary>
    public const string RegionBudgetField = "budgetKiBps";

    /// <summary>The reserved index of a built-in command, or −1 when <paramref name="name"/> is an application command.</summary>
    /// <param name="name">The command name.</param>
    /// <returns>The reserved index, or −1.</returns>
    public static int ReservedIdx(string name) => name switch
    {
        ClientRegion => ClientRegionIdx,
        SubscribeRequest => SubscribeRequestIdx,
        _ => -1,
    };

    /// <summary>
    /// Whether <paramref name="command"/> is shaped exactly as <see cref="CreateClientRegion"/> builds it, for whatever position codec. The engine
    /// interprets this command itself, so an application command that merely takes its name must be refused, not decoded as a region.
    /// </summary>
    /// <param name="command">A command named <see cref="ClientRegion"/>.</param>
    /// <returns><see langword="true"/> when the shape matches.</returns>
    public static bool HasClientRegionShape(CatalogCommand command)
    {
        var fields = command.Fields ?? [];
        var vertices = Array.Find(fields, f => f?.Name == RegionVerticesField)?.Codec;
        var altitude = Array.Find(fields, f => f?.Name == RegionAltitudeField)?.Codec;
        var budget = Array.Find(fields, f => f?.Name == RegionBudgetField)?.Codec;
        return fields.Length == 3
            && command.Delivery == CatalogCommand.LatestDelivery
            && command.Rate is { PerSec: 5, Burst: 5 }
            && vertices is { Kind: CodecKind.List, MinCount: MinRegionVertices, MaxCount: MaxRegionVertices, Of.Kind: CodecKind.Pos3 }
            && altitude?.Kind == CodecKind.F16
            && budget?.Kind == CodecKind.U16
            && Array.TrueForAll(fields, f => f is { Group: null, OnEnter: false, Enum: null });
    }

    /// <summary>
    /// Builds the <c>ClientRegion</c> command: its vertices are always <c>list&lt;pos3&gt;</c> over the session's realm frame (<c>typhon.3</c>, D-8), so a
    /// decoded region can never leave the realm. A flat realm ignores z and needs a polygon of 3–16 points; a deep one a polyhedron of 4–16, which the
    /// engine checks when it builds the hull (10 § 6).
    /// </summary>
    /// <returns>The command definition: latest-wins, at most 5 per second.</returns>
    public static CatalogCommand CreateClientRegion()
    {
        return new CatalogCommand
        {
            Idx = ClientRegionIdx,
            Name = ClientRegion,
            Delivery = CatalogCommand.LatestDelivery,
            Rate = new CatalogCommandRate { PerSec = 5, Burst = 5 },
            Fields =
            [
                new CatalogField
                {
                    Name = RegionVerticesField,
                    Codec = new CatalogCodec
                    {
                        Kind = CodecKind.List, Of = new CatalogCodec { Kind = CodecKind.Pos3 }, MinCount = MinRegionVertices,
                        MaxCount = MaxRegionVertices,
                    },
                },
                new CatalogField { Name = RegionAltitudeField, Codec = new CatalogCodec { Kind = CodecKind.F16 } },
                new CatalogField { Name = RegionBudgetField, Codec = new CatalogCodec { Kind = CodecKind.U16 } },
            ],
        };
    }
}

/// <summary>
/// The metrics every Typhon server can publish (W25), at reserved indices 0–31 under the reserved <c>typhon.</c> prefix. Durations travel in milliseconds as
/// <c>f16</c>: microseconds would overflow a half at 65 ms.
/// </summary>
public static class BuiltInMetrics
{
    // Labelled is a column, as in the TypeScript and native validators' tables, rather than a list of names beside it that could drift from them.
    private static readonly (string Name, string Unit, CodecKind Codec, string Kind, string Scope, bool Labelled)[] Table =
    [
        ("typhon.tick.p50", "ms", CodecKind.F16, null, null, false),
        ("typhon.tick.p99", "ms", CodecKind.F16, null, null, false),
        ("typhon.system.mean", "ms", CodecKind.F16, null, null, true),
        ("typhon.archetype.entities", "count", CodecKind.Varu, null, null, true),
        ("typhon.sessions", "count", CodecKind.Varu, null, null, false),
        ("typhon.net.outBytesPerSec", "B/s", CodecKind.Varu, null, null, false),
        ("typhon.subscriptions.track.p99", "ms", CodecKind.F16, null, null, false),
        ("typhon.durability.wait.p99", "ms", CodecKind.F16, null, null, false),
        ("typhon.session.outBytesPerSec", "B/s", CodecKind.Varu, null, CatalogMetric.SessionScope, false),
        ("typhon.session.skippedFrames", "count", CodecKind.Varu, CatalogMetric.CounterKind, CatalogMetric.SessionScope, false),
        ("typhon.session.droppedCommands", "count", CodecKind.Varu, CatalogMetric.CounterKind, CatalogMetric.SessionScope, false),
        (SessionsClosed, "count", CodecKind.Varu, CatalogMetric.CounterKind, null, true),
        (FramesSkipped, "count", CodecKind.Varu, CatalogMetric.CounterKind, null, true),
        (TickMax, "ms", CodecKind.F16, null, null, false),
    ];

    /// <summary>
    /// The longest tick of the last emission window (one second). <c>typhon.tick.p99</c> is a percentile over ten seconds; over one it was this maximum
    /// under a percentile's name.
    /// </summary>
    public const string TickMax = "typhon.tick.max";

    /// <summary>Sessions closed since the server started, one value per reason in <see cref="SessionsClosedLabels"/> order. Cumulative.</summary>
    public const string SessionsClosed = "typhon.sessions.closed";

    /// <summary>
    /// The labels of <see cref="SessionsClosed"/>: the engine's close reasons by their numeric value, so label <c>k</c> is reason <c>k</c>. Fixed, append only.
    /// </summary>
    public static readonly string[] SessionsClosedLabels =
        ["clientLeft", "kicked", "linkLost", "lagging", "unacknowledged", "protocolError", "serverShutdown", "internalError", "abusive"];

    /// <summary>Frames skipped since the server started, one value per cause in <see cref="FramesSkippedLabels"/> order. Cumulative.</summary>
    public const string FramesSkipped = "typhon.frames.skipped";

    /// <summary>
    /// The labels of <see cref="FramesSkipped"/>: why the engine denied a session a frame — the degrade gate, an acknowledgement past the lag bound, both
    /// frame slots in flight, a frame over the wire cap, a frame pool that would not lend, a backlog repaired by a <c>RESET</c>. Fixed, append only.
    /// </summary>
    public static readonly string[] FramesSkippedLabels = ["gated", "lagging", "inFlightFull", "oversize", "poolRefused", "owedReset"];

    /// <summary>Per-system mean duration; its labels are the system names, in schedule order.</summary>
    public const string SystemMean = "typhon.system.mean";

    /// <summary>Entities per replicated archetype; its labels are the archetype names, in index order.</summary>
    public const string ArchetypeEntities = "typhon.archetype.entities";

    /// <summary>The number of built-in metrics defined today.</summary>
    public static int Count => Table.Length;

    /// <summary>The reserved index of a built-in metric, or −1 when <paramref name="name"/> is not one.</summary>
    /// <param name="name">The metric name.</param>
    /// <returns>The reserved index, or −1.</returns>
    public static int ReservedIdx(string name)
    {
        for (var i = 0; i < Table.Length; i++)
        {
            if (string.Equals(Table[i].Name, name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Whether <paramref name="metric"/> is shaped exactly as <see cref="Create"/> builds the built-in at <paramref name="idx"/>.</summary>
    /// <param name="idx">The built-in's reserved index.</param>
    /// <param name="metric">A metric carrying that built-in's name.</param>
    /// <returns><see langword="true"/> when unit, codec, kind, scope and the presence of labels all match.</returns>
    public static bool HasShape(int idx, CatalogMetric metric)
    {
        var (_, unit, codec, kind, scope, labelled) = Table[idx];
        return metric.Unit == unit
            && metric.Codec?.Kind == codec
            && (metric.Kind ?? CatalogMetric.GaugeKind) == (kind ?? CatalogMetric.GaugeKind)
            && (metric.Scope ?? CatalogMetric.ServerScope) == (scope ?? CatalogMetric.ServerScope)
            && (metric.Labels != null) == labelled;
    }

    /// <summary>Builds the definition of the built-in metric at <paramref name="idx"/>.</summary>
    /// <param name="idx">The reserved index, in [0, <see cref="Count"/>).</param>
    /// <param name="labels">
    /// The labels, for a labelled built-in — <see cref="SystemMean"/>, <see cref="ArchetypeEntities"/>, <see cref="SessionsClosed"/> and
    /// <see cref="FramesSkipped"/>; otherwise <see langword="null"/>.
    /// </param>
    /// <returns>The metric definition.</returns>
    public static CatalogMetric Create(int idx, string[] labels = null)
    {
        var (name, unit, codec, kind, scope, _) = Table[idx];
        return new CatalogMetric
        {
            Idx = idx, Name = name, Unit = unit, Codec = new CatalogCodec { Kind = codec }, Kind = kind, Scope = scope, Labels = labels,
        };
    }
}

/// <summary>
/// Reason codes of an <c>ACKS</c> rejection record. Codes 128–255 belong to the application.
/// </summary>
public static class AckReasons
{
    /// <summary>The command type's rate limit was exceeded.</summary>
    public const byte RateLimited = 1;

    /// <summary>An application system rejected the command.</summary>
    public const byte Rejected = 2;

    /// <summary>A <c>ClientRegion</c> whose convex hull has fewer than three points or no area; the previous region is kept.</summary>
    public const byte RegionInvalid = 3;

    /// <summary>The session's role may not send this command type (the catalog's <c>roles</c>).</summary>
    public const byte Forbidden = 4;

    /// <summary>
    /// A command with a realm-framed field built in a realm the session has since left (12-realms § 2.5): its positions mean places in the old realm, so it
    /// never reaches the application. A <c>ClientRegion</c> is dropped instead — the client sends its new realm's.
    /// </summary>
    public const byte RealmChanged = 5;

    /// <summary>The server is held (paused) and the command type declares <c>WhileHeld.Reject</c>: the command was not queued for the resume.</summary>
    public const byte Paused = 6;

    /// <summary>
    /// Closes a run of <see cref="Paused"/> refusals: every <c>WhileHeld.Reject</c> command with a seq in [the preceding reason-6 seq of this session, this
    /// seq] was not applied. The server answers one hold's refusals as that pair. A reader that does not know it sees a refusal of this seq, which is true.
    /// </summary>
    public const byte PausedThrough = 7;

    /// <summary>
    /// Closes a run of <see cref="RateLimited"/> refusals: every ring-bound command (a queued type — neither latest-wins nor off-tick) with a seq in [the
    /// preceding reason-1 seq of this session, this seq] was not applied, unless it carries a more specific acknowledgement. Precedence, all meaning "not
    /// applied": a per-seq acknowledgement, then a <see cref="Paused"/> run, then this run.
    /// </summary>
    public const byte RateLimitedThrough = 8;

    /// <summary>The first application-defined reason code.</summary>
    public const byte FirstApplicationReason = 128;
}
