using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Typhon.Protocol;

namespace Typhon.Engine.Internals;

/// <summary>Where one wire field of an event is read from inside the event struct, resolved once at <c>Start</c> (09 § 11).</summary>
internal readonly struct EventFieldBinding
{
    public EventFieldBinding(
        FieldPlan field,
        int offset,
        int components,
        CommandFieldElement element,
        int elementSize,
        bool entity,
        int textCapacity = 0,
        int textWireCap = 0)
    {
        Field = field;
        Offset = offset;
        Components = components;
        Element = element;
        ElementSize = elementSize;
        Entity = entity;
        TextCapacity = textCapacity;
        TextWireCap = textWireCap;
    }

    private readonly IntegerRange _clamp;
    private readonly double _clampMin;
    private readonly double _clampMax;

    /// <summary>
    /// Whether the declaration narrowed this integer field with <c>Codec.Saturate()</c> (13 § 2.3): the value is clamped to <see cref="Clamp"/> before it
    /// is encoded, as an archetype field's is, rather than refused by the encoder and the whole event dropped.
    /// </summary>
    public bool Saturating { get; init; }

    /// <summary>The codec's codes, for a saturating field — exact for a 64-bit codec too. Its bounds as doubles are taken here, once.</summary>
    public IntegerRange Clamp
    {
        get => _clamp;
        init
        {
            _clamp = value;
            _clampMin = value.Min;
            _clampMax = value.Max;
        }
    }

    /// <summary>
    /// Each component's byte offset from <see cref="Offset"/>, for a fixed shape (W33) whose wire order is its members' names, not their places; null for
    /// a field whose components are contiguous in order.
    /// </summary>
    public int[] ComponentOffsets { get; init; }

    /// <summary>Applies the declared narrowing to loaded values; a no-op unless <see cref="Saturating"/>.</summary>
    /// <param name="values">The values <see cref="Load"/> produced.</param>
    public void Narrow(Span<double> values)
    {
        if (!Saturating)
        {
            return;
        }

        for (var i = 0; i < values.Length; i++)
        {
            values[i] = Math.Clamp(values[i], _clampMin, _clampMax);
        }
    }

    /// <summary>
    /// Reads the stored integers of a 64-bit field (W32) as wire bit patterns — exactly, never through a double. A declared narrowing clamps here, a
    /// signed source against both bounds and an unsigned one against the top alone, so a <see cref="ulong"/> into an <c>i64</c> clamps rather than wraps.
    /// </summary>
    public void LoadInteger64(ReadOnlySpan<byte> payload, Span<ulong> into)
    {
        for (var i = 0; i < Components; i++)
        {
            var slot = payload.Slice(Offset + ComponentOffset(i), ElementSize);
            switch (Element)
            {
                case CommandFieldElement.I8:
                case CommandFieldElement.I16:
                case CommandFieldElement.I32:
                case CommandFieldElement.I64:
                {
                    long value = Element switch
                    {
                        CommandFieldElement.I8 => (sbyte)slot[0],
                        CommandFieldElement.I16 => MemoryMarshal.Read<short>(slot),
                        CommandFieldElement.I32 => MemoryMarshal.Read<int>(slot),
                        _ => MemoryMarshal.Read<long>(slot),
                    };

                    if (Saturating)
                    {
                        value = value < _clamp.Min ? _clamp.Min : value > _clamp.SignedMax ? _clamp.SignedMax : value;
                    }

                    into[i] = unchecked((ulong)value);
                    break;
                }
                default:
                {
                    ulong value = Element switch
                    {
                        CommandFieldElement.U8 => slot[0],
                        CommandFieldElement.U16 => MemoryMarshal.Read<ushort>(slot),
                        CommandFieldElement.U32 => MemoryMarshal.Read<uint>(slot),
                        _ => MemoryMarshal.Read<ulong>(slot),
                    };

                    // An unsigned value is never below a range that contains 0: only the top can bind.
                    into[i] = Saturating && value > _clamp.Max ? _clamp.Max : value;
                    break;
                }
            }
        }
    }

    private int ComponentOffset(int i) => ComponentOffsets?[i] ?? i * ElementSize;

    /// <summary>The wire field, in the catalog's wire order.</summary>
    public FieldPlan Field { get; }

    /// <summary>Byte offset of the struct field.</summary>
    public int Offset { get; }

    /// <summary>Numbers the codec takes: 1 for a scalar, 2 or 3 for a vector.</summary>
    public int Components { get; }

    /// <summary>How each number is stored.</summary>
    public CommandFieldElement Element { get; }

    /// <summary>Bytes each stored number occupies.</summary>
    public int ElementSize { get; }

    /// <summary>An <see cref="EntityId"/>: it travels as the entity's netId, 0 when it has none.</summary>
    public bool Entity { get; }

    /// <summary>An inline <c>Utf8Text</c>'s capacity, or 0 when the field is not text.</summary>
    /// <remarks>
    /// The layout is the type's: a <see cref="ushort"/> length at <see cref="Offset"/>, then that many UTF-8 bytes. It is
    /// read out of the raw payload rather than through the type, because the payload in the arena is bytes and the encoder
    /// never reconstitutes the struct.
    /// </remarks>
    public int TextCapacity { get; }

    /// <summary>
    /// The bytes this field may actually put on the wire — its codec's cap, which may be <b>smaller</b> than the struct's.
    /// </summary>
    /// <remarks>
    /// The binder deliberately admits a struct larger than the cap, so that a 24-byte name field does not have to admit
    /// 256 bytes from every client on every message. What it did not do is honour the cap: the text was clamped to the
    /// STRUCT's capacity and then handed to <c>WireWriter.WriteStr</c> with the codec's, which throws — and the throw was
    /// caught around the whole encode, so a single over-long string discarded the <b>entire event</b>, every other field
    /// included, and no session ever saw it. <see cref="LoadText"/> honours this bound instead.
    /// </remarks>
    public int TextWireCap { get; }

    /// <summary>Whether this field carries text rather than numbers.</summary>
    public bool IsText => TextCapacity > 0;

    /// <summary>The UTF-8 bytes of a text field, aliasing the payload.</summary>
    public ReadOnlySpan<byte> LoadText(ReadOnlySpan<byte> payload)
    {
        var length = MemoryMarshal.Read<ushort>(payload[Offset..]);

        // Clamped rather than trusted: the payload came from an application's struct, and a length past the capacity would
        // read a neighbouring field onto the wire. The setter refuses it; this is the second line.
        var bytes = payload.Slice(Offset + sizeof(ushort), Math.Min(length, TextCapacity));
        if (bytes.Length <= TextWireCap)
        {
            return bytes;
        }

        // Past the codec's cap. Shortened here rather than left for WriteStr to refuse, because that refusal is an
        // exception caught around the whole encode and it takes the event with it — a chat line one byte too long
        // silently deleting its speaker, its sequence number and every other field of the message.
        //
        // Cut on a CODEPOINT boundary, never on a byte: a continuation byte left at the end is invalid UTF-8, which a
        // strict reader is right to reject, and that would put the drop back one layer down.
        var cut = TextWireCap;
        while (cut > 0 && (bytes[cut] & 0xC0) == 0x80)
        {
            cut--;
        }

        return bytes[..cut];
    }

    /// <summary>Reads the stored numbers.</summary>
    public void Load(ReadOnlySpan<byte> payload, Span<double> into)
    {
        for (var i = 0; i < Components; i++)
        {
            var slot = payload.Slice(Offset + ComponentOffset(i), ElementSize);
            into[i] = Element switch
            {
                CommandFieldElement.I8 => (sbyte)slot[0],
                CommandFieldElement.U8 => slot[0],
                CommandFieldElement.I16 => MemoryMarshal.Read<short>(slot),
                CommandFieldElement.U16 => MemoryMarshal.Read<ushort>(slot),
                CommandFieldElement.I32 => MemoryMarshal.Read<int>(slot),
                CommandFieldElement.U32 => MemoryMarshal.Read<uint>(slot),
                CommandFieldElement.I64 => MemoryMarshal.Read<long>(slot),
                CommandFieldElement.U64 => MemoryMarshal.Read<ulong>(slot),
                CommandFieldElement.F32 => MemoryMarshal.Read<float>(slot),
                _ => MemoryMarshal.Read<double>(slot),
            };
        }

        // Here rather than at each encode site, so the packed and the byte-aligned writers both see the clamped value: the encoder refuses an
        // out-of-range integer, which would drop the whole event for a narrowing the declaration asked for.
        Narrow(into[..Components]);
    }
}

/// <summary>Reads a <see cref="EventRouting.Near"/> event's point from its payload; built once, in the declaring generic context.</summary>
internal delegate Vector3D EventPointReader(ReadOnlySpan<byte> payload);

/// <summary>Reads the realm an event's point, or the event itself, is in, from its bytes.</summary>
internal delegate ushort EventRealmReader(ReadOnlySpan<byte> payload);

/// <summary>Resolves a live entity an event names: its netId and v̂ (09 § 11).</summary>
internal interface IEventEntities
{
    /// <summary>
    /// An entity's identity and v̂ in its realm, that realm (12-realms § 3: ToKnown files in the entity's realm), and its visibility mask (14 § 6: an event
    /// naming an entity reaches only the sessions that see it).
    /// </summary>
    bool TryResolve(EntityId entity, out uint netId, out float x, out float y, out float z, out ushort realm, out uint mask);

    /// <summary>
    /// A live entity's replication entry, whatever its archetype — positionless ones included (14 § 5): its plan index, block and slot, its identity, and
    /// the realm of its block. What a ToKnown event naming a group member is filed under its keys by (14 § 3).
    /// </summary>
    bool TryResolveMember(EntityId entity, out int archetype, out nint block, out int slot, out uint netId, out ushort realm);
}

/// <summary>A session's geometry for the geometric routes: the cells it spans, and whether it sees a point (09 § 11).</summary>
internal interface IEventGeometry
{
    /// <summary>A World session: it sees a point whose cell it has delivered, and no cell box bounds that.</summary>
    bool World { get; }

    void CellBox(out int minCx, out int maxCx, out int minCy, out int maxCy, out int minCz, out int maxCz);

    bool Sees(float x, float y, float z, float viewRadius);

    /// <summary>The session's realm: a geometric filing of another realm never matches, whatever its coordinates (SUB-28).</summary>
    ushort Realm { get; }

    /// <summary>Whether the session sees an entity with <paramref name="mask"/> (14 § 6, P19): 0 is public.</summary>
    bool SeesTags(uint mask);

    /// <summary>Whether a <see cref="EventRouting.ToRealm"/> filing for <paramref name="realm"/> reaches the session (with its subtree, when asked).</summary>
    bool InRealm(ushort realm, bool subtree);

    /// <summary>The keys the session's gather holds before and after this frame, with their fill cursors (14 § 3.8); null when it holds none.</summary>
    GroupSessionState Groups { get; }
}

/// <summary>A worker's scratch for one session's events: the (tick slot, event) pairs it will write.</summary>
internal sealed class EventPicks
{
    public long[] Items = new long[64];
    public int Count;
    public int[] Temp = new int[64];
    public int TempCount;

    // Reliable events (14 § 7), written ahead of the best-effort ones: (tick, event) pairs this frame carries — the first ReliableFromOwed of them from the
    // session's owed queue — and the newly judged ones it could not carry, which its publish queues. Never shed.
    public long[] Reliable = new long[16];
    public int ReliableCount;
    public int ReliableFromOwed;
    public long[] ReliableNew = new long[16];
    public int ReliableNewCount;

    public void AddReliable(long pick)
    {
        if (ReliableCount == Reliable.Length)
        {
            Array.Resize(ref Reliable, ReliableCount * 2);
        }

        Reliable[ReliableCount++] = pick;
    }

    public void AddReliableNew(long pick)
    {
        if (ReliableNewCount == ReliableNew.Length)
        {
            Array.Resize(ref ReliableNew, ReliableNewCount * 2);
        }

        ReliableNew[ReliableNewCount++] = pick;
    }

    public void Clear()
    {
        Count = 0;
        TempCount = 0;
    }

    public void AddTemp(int e)
    {
        if (TempCount == Temp.Length)
        {
            Array.Resize(ref Temp, TempCount * 2);
        }

        Temp[TempCount++] = e;
    }

    public void Add(long pick)
    {
        if (Count == Items.Length)
        {
            Array.Resize(ref Items, Count * 2);
        }

        Items[Count++] = pick;
    }
}

/// <summary>A declared event, compiled against the catalog: its wire index, routing, and field bindings in wire order.</summary>
internal sealed class EventTypeInfo
{
    public EventTypeInfo(string name, int index, int wireIdx, EventRouting routing, int[] entityOffsets, EventPointReader point, float nearRadius,
        int payloadSize, SectionPlan body, EventFieldBinding[] bindings, EventRealmReader realm = null, bool subtree = false, bool reliable = false)
    {
        Reliable = reliable;
        RealmOf = realm;
        Subtree = subtree;
        Name = name;
        Index = index;
        WireIdx = wireIdx;
        Routing = routing;
        EntityOffsets = entityOffsets;
        Point = point;
        NearRadius = nearRadius;
        PayloadSize = payloadSize;
        Body = body;
        Bindings = bindings;
        var max = 5 + body.PackBytes + 8;
        foreach (var b in bindings)
        {
            // A str is a varu length and up to its WIRE cap in bytes — not the struct's, which may be far larger and is
            // never what reaches the frame; a number is at most five bytes, or ten for a 64-bit one (W32).
            var perNumber = b.Field.ValueKind == FieldValueKind.Integer64 || b.Field.Kind == CodecKind.F64 ? 10 : 5;
            max += b.IsText ? 5 + b.TextWireCap : b.Field.Packed ? 0 : perNumber * Math.Max(1, b.Components);
        }

        MaxBytes = max;
    }

    public string Name { get; }

    /// <summary>A reliable event (14 § 7): kept in the reliable ring, delivered once and in order, never counted lost.</summary>
    public bool Reliable { get; }

    /// <summary>The declaration's position in the registry: the index an emission record carries.</summary>
    public int Index { get; }

    public int WireIdx { get; }

    public EventRouting Routing { get; }

    /// <summary>The routing entities' offsets: the owner for <see cref="EventRouting.ToOwner"/>, each named entity for <see cref="EventRouting.ToKnown"/>.</summary>
    public int[] EntityOffsets { get; }

    /// <summary>The point of a <see cref="EventRouting.Near"/> event.</summary>
    public EventPointReader Point { get; }

    /// <summary>A <see cref="EventRouting.Near"/> event's viewpoint radius; 0 for none.</summary>
    public float NearRadius { get; }

    /// <summary>The realm of a <see cref="EventRouting.Near"/> point or a <see cref="EventRouting.ToRealm"/> event; null for realm 0.</summary>
    public EventRealmReader RealmOf { get; }

    /// <summary>A <see cref="EventRouting.ToRealm"/> event reaches the realms below its realm too.</summary>
    public bool Subtree { get; }

    public int PayloadSize { get; }

    public SectionPlan Body { get; }

    public EventFieldBinding[] Bindings { get; }

    /// <summary>The most bytes one encoded event of this type takes: its index, its pack, and five bytes per number.</summary>
    public int MaxBytes { get; }
}

/// <summary>
/// Server events to clients (09 § 11, SUB-21): what systems <c>Emit</c> this tick, encoded once, routed per session, and kept for the sessions that miss
/// frames.
/// </summary>
/// <remarks>
/// <para>
/// <b>Emission.</b> Each worker slot appends to its own segment — <c>[int type][u64 target][payload]</c> records in a managed buffer that only grows past its
/// high-water mark — so <c>Emit</c> takes no lock, and a tick's order is the slots' order, then each slot's call order.
/// </para>
/// <para>
/// <b>Encode once.</b> The frame prologue encodes every record into the tick's arena, through the catalog's own field plans and
/// <see cref="FieldCodec.WriteNumber"/>: the bytes are, by construction, what a client decodes, and the same for every session. An <see cref="EntityId"/>
/// travels as the entity's netId — resolved live, or from this tick's departed entities (a destroyed one still names its netId, Q7) — 0 when it has none.
/// A value its codec cannot carry drops that event, counted in <see cref="Rejected"/>: the tick path does not throw.
/// </para>
/// <para>
/// <b>Routing.</b> <c>Broadcast</c> to every session; <c>ToOwner</c> and <c>ToSession</c> through two lists sorted once per tick, each session
/// binary-searching its own key — its controlled entity, its identity. <c>Near</c> and <c>ToKnown</c> are geometric: one entry per point (the event's, or
/// each named entity's v̂) filed by cell and sorted once; a session searches only its cell box's rows and asks its own geometry whether it sees the point —
/// the push step's known-set test, against its committed or pending geometry. A session's matches are deduplicated and written in emission order.
/// </para>
/// <para>
/// <b>Skips: a log, not buffers.</b> The last <see cref="PushReplication.LogDepth"/> ticks' arenas and routing stay, and a session's frame carries every tick
/// since its last one. Past the log, a <see cref="SummaryDepth"/>-tick summary of the routing (no bytes) counts what the session missed — the geometric
/// routes against its geometry now — sent first as the built-in <c>EventsLost</c>; beyond the summary the count is a lower bound.
/// </para>
/// </remarks>
internal sealed class EventHub
{
    /// <summary>The served realm's frame, which an event's realm-framed field is quantized over (SUB-30); set by the runtime.</summary>
    internal RealmFrame Realm { get; set; }

    /// <summary>A realm's frame, for an event whose point or entity is in another realm than 0 (SUB-30); set by the runtime. Called in the prologue.</summary>
    internal Func<ushort, RealmFrame> RealmFrames { get; set; }

    // The frame this tick's event being encoded is framed by: its realm's.
    private RealmFrame _encodeFrame;

    /// <summary>How many ticks the loss count reaches back.</summary>
    public const int SummaryDepth = 256;

    private const int RecordHeader = sizeof(int) + sizeof(ulong);

    private readonly EventTypeInfo[] _types;

    /// <summary>The declared events, compiled.</summary>
    internal ReadOnlySpan<EventTypeInfo> Types => _types;
    private readonly Dictionary<Type, EventTypeInfo> _byType = [];
    private readonly Dictionary<long, NetIdLeaseSet.DepartedEntity> _departed = [];
    private Segment[] _segments = [new Segment()];

    private readonly Tick[] _log = new Tick[PushReplication.LogDepth];
    private readonly Tick[] _summaries = new Tick[SummaryDepth];

    // The last tick that encoded any event: a frame whose range starts after it has none to look for.
    private uint _lastNonEmpty;

    /// <summary>Events dropped at encode — a value its codec cannot carry, or a routing point that threw — cumulative.</summary>
    public long Rejected;

    /// <summary>
    /// Emissions of ticks no frame stage encoded — no session was open, no profile observes an archetype, or the tick aborted — discarded at the next tick's
    /// start rather than held: their bytes, cumulative.
    /// </summary>
    public long DiscardedBytes;

    // A slot's arena past this is given back when the ring reuses the slot: a burst does not stay resident a ring later.
    private const int LargeArenaBytes = 64 * 1024;

    // The last tick EncodeTick ran for: a tick that starts after one that did not encode discards what that one emitted.
    private uint _lastEncoded;

    // Whether EncodeTick has run: before it, no reliable slot holds anything, so the first encode has no skipped tick to reclaim (#1757).
    private bool _encodedAny;

    /// <summary>
    /// Test seam (#1757): reliable-ring slots visited to reclaim ticks no encode reached — cumulative; the current tick's own slot is not one.
    /// </summary>
    internal long ReliableSkippedVisits;

    /// <summary>Events encoded — cumulative.</summary>
    public long Encoded;

    /// <summary>Events written into frames, <c>EventsLost</c> included — cumulative.</summary>
    public long Delivered;

    /// <summary>Events counted into <c>EventsLost</c> — cumulative.</summary>
    public long Lost;

    /// <summary>Time spent encoding, serial, in the frame prologue — cumulative, in Stopwatch ticks.</summary>
    public long EncodeTicks;

    // ── Reliable events (14 § 7, SUB-35) ──

    /// <summary>Whether any declared event is reliable.</summary>
    public bool HasReliable { get; private set; }

    // A ring of ticks deeper than the close bound: every live session's gap is inside it, since a session skipped longer is closed (SweepSkipPolicy).
    private Tick[] _reliable = [];
    private int _reliableMask;
    private long _reliableBudget;

    // What the ring holds (written by the encode, read by Emit on any thread) and what this tick's emits reserved (each its event's largest encoding).
    private long _reliableRetained;
    private long _reliablePending;
    private uint _lastReliable;

    /// <summary>Reliable emits refused for want of room under <see cref="SubscriptionsOptions.ReliableEventBytes"/>.</summary>
    public long ReliableRefused;

    /// <summary>Reliable events delivered, counted per session.</summary>
    public long ReliableDelivered;

    /// <summary>The ticks the reliable ring holds; 0 when no reliable event is declared.</summary>
    public int ReliableDepth => _reliable.Length;

    /// <summary>The bytes the reliable ring holds now.</summary>
    public long ReliableRetained => System.Threading.Volatile.Read(ref _reliableRetained);

    /// <summary>
    /// Sizes the reliable ring from the session close bound: a power of two above twice it, so a session's oldest owed tick is always still held while the
    /// session lives — the close sweep forces the close the tick before the ring would reuse that slot. Called once by the runtime, before the first tick.
    /// </summary>
    public void BindReliable(int closeBoundTicks, long budgetBytes)
    {
        if (!HasReliable)
        {
            return;
        }

        // A slot is made the first time a reliable event lands on its tick: the ring is as deep as the close bound, not as large as it. Twice as deep:
        // the close is measured on the policy clock (SUB-15), and the ticks a stalled metronome runs back to back can outrun it — the second half is
        // their headroom before the ring itself forces the close.
        var depth = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Clamp((2 * closeBoundTicks) + 2, 2, 1 << 24));
        _reliable = new Tick[depth];
        _reliableMask = depth - 1;
        _reliableBudget = budgetBytes;
    }

    /// <summary>
    /// Deepens the reliable ring to at least <paramref name="ticks"/> (a power of two), keeping every slot it holds at its tick's new place. Called by the
    /// frame prologue when a faster wall period needs more ticks to hold the close bound's duration (#1702); never shrinks. Serial, before the encode.
    /// </summary>
    /// <param name="ticks">The depth wanted.</param>
    /// <remarks>
    /// The ring holds at most one live tick per residue of its depth, so a live slot's tick is unique modulo twice that depth too and no two land on one
    /// place. A released slot (<see cref="Tick.Valid"/> false) holds nothing owed and is kept only as an allocation to reuse, where its place is free.
    /// </remarks>
    public void EnsureReliableDepth(int ticks)
    {
        if (!HasReliable || ticks <= _reliable.Length)
        {
            return;
        }

        var depth = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)ticks);
        var grown = new Tick[depth];
        foreach (var slot in _reliable)
        {
            if (slot is { Valid: true })
            {
                grown[slot.TickNumber & (uint)(depth - 1)] = slot;
            }
        }

        foreach (var slot in _reliable)
        {
            if (slot is { Valid: false } && grown[slot.TickNumber & (uint)(depth - 1)] == null)
            {
                grown[slot.TickNumber & (uint)(depth - 1)] = slot;
            }
        }

        _reliable = grown;
        _reliableMask = depth - 1;
    }

    private EventHub(EventTypeInfo[] types)
    {
        _types = types;
        for (var i = 0; i < _log.Length; i++)
        {
            _log[i] = new Tick();
        }

        for (var i = 0; i < _summaries.Length; i++)
        {
            _summaries[i] = new Tick();
        }
    }

    /// <summary>Compiles the declared events against the catalog; <see langword="null"/> when none is declared.</summary>
    /// <exception cref="InvalidOperationException">An event's field cannot be read from its struct.</exception>
    public static EventHub Build(SubscriptionsRegistry registry, CatalogPlan plan)
    {
        if (registry.Events.Count == 0)
        {
            return null;
        }

        var types = new EventTypeInfo[registry.Events.Count];
        for (var i = 0; i < types.Length; i++)
        {
            types[i] = Compile(registry.Events[i], plan);
        }

        var hub = new EventHub(types);
        for (var i = 0; i < types.Length; i++)
        {
            hub._byType[registry.Events[i].EventType] = types[i];
            hub.HasReliable |= types[i].Reliable;
        }

        return hub;
    }

    private static EventTypeInfo Compile(EventDeclaration declaration, CatalogPlan plan)
    {
        var type = declaration.EventType;
        var message = plan.EventByName(declaration.Name)
                      ?? throw new InvalidOperationException($"Event '{declaration.Name}' is not in the catalog it was declared into.");
        int marshalled;
        try
        {
            marshalled = Marshal.SizeOf(type);
        }
        catch (ArgumentException)
        {
            marshalled = -1;
        }

        // Fields are read by their marshalled offsets from the struct's managed bytes: the two layouts must be one, which a bool or a char anywhere breaks.
        if (marshalled != declaration.PayloadSize || !IsBlittable(type))
        {
            throw new InvalidOperationException(
                $"Event '{declaration.Name}': '{type.Name}' is not blittable (a bool, a char, or a type with automatic layout), so its fields cannot be read " +
                "by offset. Carry a flag as a byte.");
        }

        if (message.Body.PackBytes > MaxPackBytes)
        {
            throw new InvalidOperationException(
                $"Event '{declaration.Name}' packs {message.Body.PackBytes} bytes of flags and bit fields; an event packs at most {MaxPackBytes}.");
        }

        var fields = message.Body.Fields;
        var bindings = new EventFieldBinding[fields.Length];
        for (var i = 0; i < fields.Length; i++)
        {
            bindings[i] = Bind(declaration, type, fields[i]);
        }

        var entities = new int[declaration.RoutingEntityFields.Count];
        for (var i = 0; i < entities.Length; i++)
        {
            entities[i] = (int)Marshal.OffsetOf(type, declaration.RoutingEntityFields[i]);
        }

        return new EventTypeInfo(declaration.Name, declaration.Index, message.Idx, declaration.Routing, entities, declaration.RoutingPointReader,
            (float)declaration.RoutingRadiusM, declaration.PayloadSize, message.Body, bindings, declaration.RoutingRealmReader, declaration.RoutingSubtree,
            declaration.Reliable);
    }

    /// <summary>The most bytes an event's leading bit pack may take.</summary>
    public const int MaxPackBytes = 64;

    private static bool IsBlittable(Type type)
    {
        foreach (var f in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            var t = f.FieldType.IsEnum ? Enum.GetUnderlyingType(f.FieldType) : f.FieldType;
            if (t == typeof(bool) || t == typeof(char) || (t.IsValueType && !t.IsPrimitive && !IsBlittable(t)))
            {
                return false;
            }
        }

        return !type.IsAutoLayout;
    }

    private static EventFieldBinding Bind(EventDeclaration declaration, Type type, FieldPlan field)
    {
        if (field.ValueKind is not (FieldValueKind.Number or FieldValueKind.Integer64 or FieldValueKind.Text))
        {
            throw new InvalidOperationException(
                $"Event '{declaration.Name}' field '{field.Name}' travels as {field.ValueKind}, and an event is an unmanaged struct: it carries numbers and " +
                "an inline Utf8Text, but no blob and no list.");
        }

        var sourceName = field.Name;
        var saturating = false;
        foreach (var declared in declaration.Fields)
        {
            if (string.Equals(declared.Name, field.Name, StringComparison.Ordinal))
            {
                sourceName = declared.SourceFieldName;
                saturating = declared.Codec.Saturating;
                break;
            }
        }

        var member = type.GetField(sourceName, BindingFlags.Public | BindingFlags.Instance)
                     ?? throw new InvalidOperationException($"Event '{declaration.Name}' carries '{field.Name}', and '{type.Name}' has no field '{sourceName}'.");
        var offset = (int)Marshal.OffsetOf(type, sourceName);
        if (field.ValueKind == FieldValueKind.Text)
        {
            var capacity = MessageText.CapacityOf(member.FieldType)
                           ?? throw new InvalidOperationException(
                               $"Event '{declaration.Name}' field '{field.Name}' travels as a str, and '{type.Name}.{sourceName}' is a " +
                               $"'{member.FieldType.Name}'. A str field is an inline text type — {MessageText.KnownTypes} — " +
                               "because an event struct owns its bytes.");
            // Only a capacity SMALLER than the wire cap is unsafe — then the wire admits more bytes than the struct can
            // hold and the surplus is truncated silently. A capacity LARGER is allowed: the wire cap is then the tighter
            // of the two, and `EventFieldBinding.LoadText` is what applies it. Demanding equality made one storage size
            // the engine's ingress policy, since a 24-byte name field then had to admit 256 bytes from every client on
            // every message — and the wire design names per-field `maxBytes` as exactly that knob.
            if (capacity < field.Codec.MaxBytes)
            {
                throw new InvalidOperationException(
                    $"Event '{declaration.Name}' field '{field.Name}' declares Codec.Str({field.Codec.MaxBytes}) and " +
                    $"'{type.Name}.{sourceName}' holds only {capacity}. The struct must be able to carry the cap the wire " +
                    "enforces, or the surplus is truncated without a word.");
            }

            return new EventFieldBinding(
                field,
                offset,
                1,
                CommandFieldElement.U8,
                sizeof(byte),
                entity: false,
                textCapacity: capacity,
                textWireCap: field.Codec.MaxBytes);
        }

        // An EntityLink<T> is the same eight bytes as the EntityId it wraps.
        if (CodecPairing.IsReference(member.FieldType))
        {
            return new EventFieldBinding(field, offset, 1, CommandFieldElement.U64, sizeof(ulong), entity: true);
        }

        var (element, elementSize) = CommandRegistry.ElementOf(member.FieldType, declaration.Name, field.Name, field.Components);
        var fieldSize = Marshal.SizeOf(member.FieldType.IsEnum ? Enum.GetUnderlyingType(member.FieldType) : member.FieldType);
        if (fieldSize != field.Components * elementSize)
        {
            throw new InvalidOperationException(
                $"Event '{declaration.Name}' field '{field.Name}' encodes {field.Components} number(s) of {elementSize} bytes, and '{type.Name}.{sourceName}' " +
                $"is {fieldSize} bytes.");
        }

        if (field.ValueKind == FieldValueKind.Integer64 && element is CommandFieldElement.F32 or CommandFieldElement.F64)
        {
            throw new InvalidOperationException(
                $"Event '{declaration.Name}' field '{field.Name}' travels as {field.Codec.Type}, a 64-bit integer, and '{type.Name}.{sourceName}' is a " +
                $"'{member.FieldType.Name}'.");
        }

        return new EventFieldBinding(field, offset, field.Components, element, elementSize, entity: false)
        {
            Saturating = saturating && CodecPairing.IsIntegerCodec(field.Codec.Kind),
            Clamp = CodecPairing.CodeRange(field.Codec),
            ComponentOffsets = FieldShape.Of(member.FieldType)?.Offsets,
        };
    }

    // ══ Emission (any worker) ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════

    /// <summary>Sizes the segments for the scheduler's worker slots, plus slot 0 for callers outside a worker. Before the first tick.</summary>
    public void BindWorkerSlots(int workerSlots)
    {
        var segments = new Segment[workerSlots + 1];
        for (var i = 0; i < segments.Length; i++)
        {
            segments[i] = i < _segments.Length ? _segments[i] : new Segment();
        }

        _segments = segments;
    }

    /// <summary>Records an event from segment <paramref name="slot"/>'s worker; <see langword="false"/> for a reliable one refused for want of room.</summary>
    public bool Emit<T>(int slot, in T evt) where T : unmanaged
    {
        var info = InfoOf<T>();
        if (info.Routing == EventRouting.ToSession)
        {
            throw new InvalidOperationException($"'{typeof(T).Name}' routes to a session: emit it with EmitTo(session, …).");
        }

        if (info.Reliable && !Admit(info, in evt))
        {
            return false;
        }

        Record(slot, info, 0UL, in evt);
        return true;
    }

    /// <summary>Records an event addressed to one session; <see langword="false"/> for a reliable one refused for want of room.</summary>
    public bool EmitTo<T>(int slot, SessionId session, in T evt) where T : unmanaged
    {
        var info = InfoOf<T>();
        if (info.Routing != EventRouting.ToSession)
        {
            throw new InvalidOperationException($"'{typeof(T).Name}' does not route to a session (RouteToSession); emit it with Emit(…).");
        }

        if (info.Reliable && !Admit(info, in evt))
        {
            return false;
        }

        Record(slot, info, session.Value, in evt);
        return true;
    }

    /// <summary>Reliable events rejected at the emitter for a value their codec cannot carry, or a realm reader that threw (SUB-35).</summary>
    public long ReliableInvalid;

    // A reliable emit is admitted only if it will encode and fits the budget: refused here, at the emitter, rather than dropped later.
    private bool Admit<T>(EventTypeInfo info, in T evt) where T : unmanaged
    {
        if (!WillEncode(info, MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in evt))))
        {
            System.Threading.Interlocked.Increment(ref ReliableInvalid);
            return false;
        }

        return Reserve(info);
    }

    // A reliable emit reserves its largest encoding against the budget, beside what the ring holds.
    private bool Reserve(EventTypeInfo info)
    {
        var after = System.Threading.Interlocked.Add(ref _reliablePending, info.MaxBytes);
        if (System.Threading.Volatile.Read(ref _reliableRetained) + after <= _reliableBudget)
        {
            return true;
        }

        System.Threading.Interlocked.Add(ref _reliablePending, -info.MaxBytes);
        System.Threading.Interlocked.Increment(ref ReliableRefused);
        return false;
    }

    private EventTypeInfo InfoOf<T>() where T : unmanaged =>
        _byType.TryGetValue(typeof(T), out var info)
            ? info
            : throw new InvalidOperationException($"'{typeof(T).Name}' is not a declared event: declare it with Subscriptions.Event<{typeof(T).Name}>(…).");

    private void Record<T>(int slot, EventTypeInfo info, ulong target, in T evt) where T : unmanaged
    {
        var segments = _segments;
        System.Diagnostics.Debug.Assert((uint)slot < (uint)segments.Length, "a worker slot past the segments BindWorkerSlots sized");
        var segment = segments[(uint)slot < (uint)segments.Length ? slot : 0];

        // One writer per slot is the design — each worker's TickContext carries its own view — but a view captured into a field or used from a Parallel.For
        // would put two threads on one segment. The gate makes that a wait, not a torn record; uncontended, it is one interlocked exchange.
        segment.Enter();
        try
        {
            var need = RecordHeader + info.PayloadSize;
            if (segment.Length + need > segment.Bytes.Length)
            {
                Array.Resize(ref segment.Bytes, Math.Max(segment.Bytes.Length * 2, segment.Length + need));
            }

            var span = segment.Bytes.AsSpan(segment.Length, need);
            if (info.Reliable)
            {
                segment.Reserved += info.MaxBytes;
            }

            MemoryMarshal.Write(span, info.Index);
            MemoryMarshal.Write(span[sizeof(int)..], target);
            MemoryMarshal.Write(span[RecordHeader..], in evt);
            segment.Length += need;
        }
        finally
        {
            segment.Exit();
        }
    }

    /// <summary>
    /// At a tick's start: a previous tick that no frame stage encoded — no session, no profile observing an archetype, an aborted tick — leaves its emissions
    /// behind; they are discarded, counted, rather than held and delivered later under another tick's number to sessions that were not there.
    /// </summary>
    /// <param name="tick">The tick starting.</param>
    public void OnTickStart(uint tick)
    {
        if (_lastEncoded + 1 == tick)
        {
            return;
        }

        foreach (var segment in _segments)
        {
            segment.Enter();
            try
            {
                if (segment.Length > 0)
                {
                    DiscardedBytes += segment.Length;
                    segment.Length = 0;
                }

                System.Threading.Interlocked.Add(ref _reliablePending, -segment.Reserved);
                segment.Reserved = 0;
            }
            finally
            {
                segment.Exit();
            }
        }

    }

    // ══ Encode (serial, frame prologue) ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Encodes the tick's emissions into its log slot and summary, then clears the segments. Serial, in the frame prologue, after projection (netIds and v̂
    /// exist), inside an epoch.
    /// </summary>
    /// <param name="tick">The tick.</param>
    /// <param name="entities">Resolves a live entity.</param>
    /// <param name="push">The push replication: this tick's departed entities, and the cell a point lies in.</param>
    public void EncodeTick<TEntities>(uint tick, ref TEntities entities, PushHub push) where TEntities : IEventEntities, allows ref struct
    {
        var from = System.Diagnostics.Stopwatch.GetTimestamp();
        var slot = _log[tick % PushReplication.LogDepth];
        slot.Reset(tick);

        // The reliable ring's slot for this tick: what it held a ring ago leaves the budget, as does what the slots of ticks no encode reached held.
        Tick reliable = null;
        var ring = 0;
        if (HasReliable)
        {
            // The ticks strictly between the last encode and this one, of which only the newest Length - 1 can still hold a slot that is not this tick's.
            // Counted, not bounded by tick numbers: `tick - Length + 1` wrapped below depth and walked every future empty slot (#1757); unsigned
            // distances also stay right across a uint wrap of the tick number. Ticks are encoded in increasing order.
            var skipped = _encodedAny ? tick - _lastEncoded - 1 : 0u;
            skipped = Math.Min(skipped, (uint)_reliable.Length - 1);
            ReliableSkippedVisits += skipped;
            for (var t = tick - skipped; t != tick; t++)
            {
                ReleaseReliable((int)(t & (uint)_reliableMask));
            }

            ring = (int)(tick & (uint)_reliableMask);
            ReleaseReliable(ring);
        }

        var any = false;
        foreach (var segment in _segments)
        {
            any |= segment.Length > 0;
        }

        if (any)
        {
            _departed.Clear();
            push.Realm0.CollectDeparted(_departed);
            _unplacedMembers = push.IsAnyLazy;
            Array.Clear(_memo);
            Span<double> one = stackalloc double[ProtocolConstants.MaxCount];
            Span<byte> pack = stackalloc byte[64];
            foreach (var segment in _segments)
            {
                segment.Enter();
                try
                {
                    var at = 0;
                    while (at + RecordHeader <= segment.Length)
                    {
                        var type = MemoryMarshal.Read<int>(segment.Bytes.AsSpan(at));
                        if ((uint)type >= (uint)_types.Length || at + RecordHeader + _types[type].PayloadSize > segment.Length)
                        {
                            Rejected++;
                            break;
                        }

                        var info = _types[type];
                        var target = MemoryMarshal.Read<ulong>(segment.Bytes.AsSpan(at + sizeof(int)));
                        var payload = segment.Bytes.AsSpan(at + RecordHeader, info.PayloadSize);
                        at += RecordHeader + info.PayloadSize;

                        // The routing point is the application's code: whatever it throws drops its event, not the tick.
                        try
                        {
                            // A position field is framed by the event's realm (SUB-30) — its point's, its entity's or its addressee's — where its hearers are.
                            var realm = EventRealm(info, payload, ref entities);
                            _encodeFrame = realm == RealmId.Default.Value || RealmFrames == null ? Realm : RealmFrames(realm) ?? Realm;
                            var into = info.Reliable ? reliable ??= ReliableSlot(ring, tick) : slot;
                            if (Encode(into, info, payload, ref entities, one, pack))
                            {
                                Route(into, info, payload, target, ref entities, push);
                            }
                        }
                        catch (Exception)
                        {
                            Rejected++;
                        }
                    }
                }
                finally
                {
                    segment.Length = 0;
                    System.Threading.Interlocked.Add(ref _reliablePending, -segment.Reserved);
                    segment.Reserved = 0;
                    segment.Exit();
                }
            }
        }

        _lastEncoded = tick;
        _encodedAny = true;

        if (reliable != null)
        {
            reliable.Finish();
            System.Threading.Interlocked.Add(ref _reliableRetained, reliable.ArenaLength);
            if (reliable.Count > 0)
            {
                _lastReliable = tick;
                Encoded += reliable.Count;
            }
        }

        slot.Finish();
        _summaries[tick % SummaryDepth].CopyRouting(slot);
        if (slot.Count > 0)
        {
            _lastNonEmpty = tick;
            Encoded += slot.Count;
        }

        EncodeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - from;
    }

    // A ring slot's previous tick leaves it: its bytes leave the budget, and a large arena is given back.
    private void ReleaseReliable(int ring)
    {
        var held = _reliable[ring];
        if (held == null)
        {
            return;
        }

        System.Threading.Interlocked.Add(ref _reliableRetained, -held.ArenaLength);
        if (held.Arena.Length > LargeArenaBytes)
        {
            _reliable[ring] = null;
            return;
        }

        held.Release();
    }

    private Tick ReliableSlot(int ring, uint tick)
    {
        var slot = _reliable[ring] ??= new Tick(256);
        slot.Reset(tick);
        return slot;
    }

    // The last few entities resolved this tick: an event's entity fields and its routing name the same entities, and an EntityMap probe is most of an
    // event's cost. Cleared per tick — projection moves entities between ticks, not within the encode.
    private readonly Memo[] _memo = new Memo[4];

    // Positionless members exist (14 § 5): an entity field the spatial resolve cannot find may still name one, by its identity alone.
    private bool _unplacedMembers;
    private int _memoNext;

    private struct Memo
    {
        public ulong Entity;
        public bool Found;
        public uint NetId;
        public float X;
        public float Y;
        public float Z;
        public ushort Realm;
        public uint Mask;
    }

    private bool Resolve<TEntities>(ref TEntities entities, EntityId entity, out uint netId, out float x, out float y, out float z, out ushort realm,
        out uint mask)
        where TEntities : IEventEntities, allows ref struct
    {
        var raw = entity.RawValue;
        for (var i = 0; i < _memo.Length; i++)
        {
            ref var m = ref _memo[i];
            if (m.Entity == raw && raw != 0)
            {
                (netId, x, y, z, realm, mask) = (m.NetId, m.X, m.Y, m.Z, m.Realm, m.Mask);
                return m.Found;
            }
        }

        var found = entities.TryResolve(entity, out netId, out x, out y, out z, out realm, out mask);
        if (!found && _departed.TryGetValue((long)raw, out var gone))
        {
            (netId, x, y, z, realm, mask) = (gone.NetId, gone.X, gone.Y, gone.Z, gone.Realm, gone.Mask);
            found = true;
        }

        _memo[_memoNext] = new Memo { Entity = raw, Found = found, NetId = netId, X = x, Y = y, Z = z, Realm = realm, Mask = mask };
        _memoNext = (_memoNext + 1) & (_memo.Length - 1);
        return found;
    }

    private void Route<TEntities>(Tick slot, EventTypeInfo info, ReadOnlySpan<byte> payload, ulong target, ref TEntities entities, PushHub hub)
        where TEntities : IEventEntities, allows ref struct
    {
        var near = info.Routing == EventRouting.Near ? info.Point(payload) : default;
        var e = slot.Add();
        switch (info.Routing)
        {
            case EventRouting.Broadcast:
                slot.AddBroadcast(e);
                break;
            case EventRouting.ToOwner:
                slot.AddOwner(MemoryMarshal.Read<ulong>(payload[info.EntityOffsets[0]..]), e);
                break;
            case EventRouting.ToSession:
                slot.AddDirect(target, e);
                break;
            case EventRouting.Near:
            {
                // Filed in the point's realm, by that realm's cells (12-realms § 3); a realm nobody serves has no session to hear it.
                var realm = info.RealmOf?.Invoke(payload) ?? RealmId.Default.Value;
                var push = hub.For(realm);
                if (push != null)
                {
                    push.CellOf(near.X, near.Y, near.Z, out var cx, out var cy, out var cz);
                    slot.AddGeo(CellKey(cx, cy, cz), e, (float)near.X, (float)near.Y, (float)near.Z, info.NearRadius, realm);
                }

                break;
            }

            case EventRouting.ToRealm:
                slot.AddRealm(info.RealmOf?.Invoke(payload) ?? RealmId.Default.Value, info.Subtree, e);
                break;

            case EventRouting.ToKnown:
                foreach (var offset in info.EntityOffsets)
                {
                    var entity = EntityId.FromRaw((long)MemoryMarshal.Read<ulong>(payload[offset..]));
                    if (!entity.IsNull && Resolve(ref entities, entity, out var netId, out var x, out var y, out var z, out var realm, out var mask)
                        && hub.For(realm) is { } push)
                    {
                        // Filed in the entity's realm (12-realms § 3), where its sessions knew it — and with its mask, which only the sessions that see it
                        // pass (14 § 6).
                        push.CellOf(x, y, z, out var cx, out var cy, out var cz);
                        slot.AddGeo(CellKey(cx, cy, cz), e, x, y, z, 0f, realm, mask);

                        // was ∨ is: an entity this tick moved to another cell is filed where it was too, so a session that knew it there hears of it
                        // — "X killed Y" as Y leaves the view. The match is deduplicated.
                        if (netId != 0 && push.TryOldVisibility(netId, x, y, z, out var ox, out var oy, out var oz))
                        {
                            push.CellOf(ox, oy, oz, out cx, out cy, out cz);
                            slot.AddGeo(CellKey(cx, cy, cz), e, ox, oy, oz, 0f, realm, mask);
                        }
                    }

                    // A group member is known by the sessions holding one of its keys too (14 § 3), wherever it is and whether or not it has a position.
                    if (!entity.IsNull && hub.Realm0.HasGroups)
                    {
                        FileMember(slot, e, entity, ref entities, hub);
                    }
                }

                break;
        }
    }

    // The realm an event is heard in: a Near point's or a ToRealm addressee's, a ToKnown's first entity's; realm 0 for a session-addressed route.
    /// <summary>
    /// Files a ToKnown event under the keys of the group member it names: its current keys, and — was ∨ is, as the cell filings — the key a change this
    /// tick moved it from, or the keys a member that left this tick held. The filing carries the member's identity, so a session matches it only once its
    /// fill has reached the member, and its mask (14 § 6).
    /// </summary>
    private void FileMember<TEntities>(Tick slot, int e, EntityId entity, ref TEntities entities, PushHub hub)
        where TEntities : IEventEntities, allows ref struct
    {
        var push0 = hub.Realm0;
        if (entities.TryResolveMember(entity, out var archetype, out var block, out var at, out var netId, out var realm))
        {
            var keys = push0.GroupKeysOf(archetype);
            if (keys.Length == 0)
            {
                return;
            }

            var unplaced = push0.IsUnplaced(archetype);
            var owner = unplaced ? push0 : hub.For(realm) ?? push0;
            var mask = owner.MaskOf(archetype, block, at);
            GroupFold.KeySlots current = default;
            owner.ReadMemberKeys(archetype, block, at, netId, ref current);
            for (var g = 0; g < keys.Length; g++)
            {
                var key = current[keys[g].Slot];
                if (key != 0)
                {
                    slot.AddMember(keys[g].Set, key, e, netId, mask, realm, unplaced);
                }

                if (unplaced)
                {
                    if (hub.TryUnplacedOldKey(netId, keys[g].Set, out var old) && old != 0 && old != key)
                    {
                        slot.AddMember(keys[g].Set, old, e, netId, mask, realm, true);
                    }

                    continue;
                }

                // Every served realm's changes: a member that crossed realms this tick left its old key in the realm it left, where its sessions held it
                // — the same key, there, is still a filing of its own.
                foreach (var served in hub.Active)
                {
                    if (served.TryTickOldKey(netId, keys[g].Set, out var old) && old != 0 && (old != key || served.ServedRealm != realm))
                    {
                        slot.AddMember(keys[g].Set, old, e, netId, mask, served.ServedRealm, false);
                    }
                }
            }

            return;
        }

        // Gone this tick ("X killed Y"): its leave set every key to 0, and the tick's key changes keep the ones it held.
        if (!_departed.TryGetValue((long)entity.RawValue, out var gone) || gone.NetId == 0)
        {
            return;
        }

        for (var set = 0; set < push0.GroupSets.Length; set++)
        {
            if (hub.TryUnplacedOldKey(gone.NetId, set, out var old) && old != 0)
            {
                slot.AddMember(set, old, e, gone.NetId, gone.Mask, gone.Realm, true);
                continue;
            }

            foreach (var served in hub.Active)
            {
                if (served.TryTickOldKey(gone.NetId, set, out old) && old != 0)
                {
                    slot.AddMember(set, old, e, gone.NetId, gone.Mask, served.ServedRealm, false);
                }
            }
        }
    }

    private ushort EventRealm<TEntities>(EventTypeInfo info, ReadOnlySpan<byte> payload, ref TEntities entities) where TEntities : IEventEntities, allows ref struct
    {
        switch (info.Routing)
        {
            case EventRouting.Near:
            case EventRouting.ToRealm:
                return info.RealmOf?.Invoke(payload) ?? RealmId.Default.Value;
            case EventRouting.ToKnown:
                foreach (var offset in info.EntityOffsets)
                {
                    var entity = EntityId.FromRaw((long)MemoryMarshal.Read<ulong>(payload[offset..]));
                    if (!entity.IsNull && Resolve(ref entities, entity, out _, out _, out _, out _, out var realm, out _))
                    {
                        return realm;
                    }
                }

                return RealmId.Default.Value;
            default:
                return RealmId.Default.Value;
        }
    }

    private static ulong CellKey(int cx, int cy, int cz) => ((ulong)(uint)cz << 42) | ((ulong)(uint)cy << 21) | (uint)cx;

    private bool Encode<TEntities>(Tick slot, EventTypeInfo info, ReadOnlySpan<byte> payload, ref TEntities entities, scoped Span<double> one,
        scoped Span<byte> pack) where TEntities : IEventEntities, allows ref struct
    {
        slot.EnsureArena(info.MaxBytes);
        var bindings = info.Bindings;
        Span<uint> netIds = stackalloc uint[bindings.Length];
        for (var i = info.Body.PackedCount; i < bindings.Length; i++)
        {
            if (bindings[i].Entity)
            {
                var entity = EntityId.FromRaw((long)MemoryMarshal.Read<ulong>(payload[bindings[i].Offset..]));
                netIds[i] = entity.IsNull ? 0u
                    : Resolve(ref entities, entity, out var netId, out _, out _, out _, out _, out _) ? netId
                    : _unplacedMembers && entities.TryResolveMember(entity, out _, out _, out _, out netId, out _) ? netId
                    : 0u;
            }
        }

        var w = new WireWriter(slot.Arena.AsSpan(slot.ArenaLength, info.MaxBytes));
        try
        {
            WriteBody(ref w, info, payload, one, pack, netIds, _encodeFrame);
        }
        catch (ArgumentException)
        {
            Rejected++;
            return false;
        }

        slot.Commit(w.Position);
        return true;
    }

    /// <summary>
    /// An event's encoding, its entity fields already resolved to <paramref name="netIds"/> (by binding index): what the encode writes into the tick's arena,
    /// and what a reliable emit tries into a scratch buffer to refuse at the emitter a value its codec cannot carry. Throws <see cref="ArgumentException"/>
    /// for such a value.
    /// </summary>
    private static void WriteBody(ref WireWriter w, EventTypeInfo info, ReadOnlySpan<byte> payload, scoped Span<double> one, scoped Span<byte> pack,
        scoped ReadOnlySpan<uint> netIds, RealmFrame frame)
    {
        // A field is either numbers or 64-bit integers, each written before the next is loaded: the caller's buffer serves both, not zeroed per event.
        var wide = MemoryMarshal.Cast<double, ulong>(one);
        {
            w.WriteVaru((uint)info.WireIdx);
            var body = info.Body;
            var bindings = info.Bindings;
            if (body.PackBytes > 0)
            {
                var bits = pack[..body.PackBytes];
                bits.Clear();
                for (var i = 0; i < body.PackedCount; i++)
                {
                    var f = bindings[i];
                    f.Load(payload, one);
                    FieldCodec.WritePackedBits(bits, f.Field.BitOffset, f.Field.BitCount, FieldCodec.PackedCode(f.Field, one[0]));
                }

                w.WriteBytes(bits);
            }

            for (var i = body.PackedCount; i < bindings.Length; i++)
            {
                var f = bindings[i];
                if (f.IsText)
                {
                    w.WriteStr(f.LoadText(payload), f.Field.Codec.MaxBytes);
                    continue;
                }

                if (f.Field.ValueKind == FieldValueKind.Integer64)
                {
                    f.LoadInteger64(payload, wide);
                    FieldCodec.WriteInteger64(ref w, f.Field, wide[..f.Components]);
                    continue;
                }

                if (f.Entity)
                {
                    one[0] = netIds[i];
                }
                else
                {
                    f.Load(payload, one);
                }

                FieldCodec.WriteNumber(ref w, f.Field, one, frame);
            }
        }
    }

    // A reliable emit's trial encoding (14 § 7): the emitter's thread's own buffer, sized to the largest event it has tried.
    [ThreadStatic]
    private static byte[] _trial;

    /// <summary>
    /// Whether a reliable event will encode: its values against their codecs, entity fields as 0 (any netId fits), its realm reader called. A failure is
    /// refused here, at the emitter, so an accepted reliable event is never dropped by the encode (SUB-35). Position fields are tried over realm 0's frame —
    /// the only frame a reliable event with a position can have, since Start refuses one in an engine of several realms.
    /// </summary>
    private bool WillEncode(EventTypeInfo info, ReadOnlySpan<byte> payload)
    {
        var buffer = _trial;
        if (buffer == null || buffer.Length < info.MaxBytes)
        {
            buffer = _trial = new byte[Math.Max(256, info.MaxBytes)];
        }

        Span<double> one = stackalloc double[ProtocolConstants.MaxCount];
        Span<byte> pack = stackalloc byte[MaxPackBytes];
        Span<uint> netIds = stackalloc uint[info.Bindings.Length];
        netIds.Clear();
        try
        {
            info.RealmOf?.Invoke(payload);
            var w = new WireWriter(buffer.AsSpan(0, info.MaxBytes));
            WriteBody(ref w, info, payload, one, pack, netIds, Realm);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ══ Frames (parallel, read-only) ══════════════════════════════════════════════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Collects what a session's frame carries: the events routed to it in the ticks after <paramref name="lastTick"/> up to <paramref name="tick"/> — the
    /// current tick alone for a session with no frame yet — into <paramref name="picks"/>, and how many the log no longer holds.
    /// </summary>
    /// <param name="picks">The worker's scratch, filled for <see cref="Write"/>.</param>
    /// <param name="lastTick">The tick of the session's last committed frame; 0 for none.</param>
    /// <param name="tick">This tick.</param>
    /// <param name="controlled">The entity the session controls, for owner-routed events.</param>
    /// <param name="session">The session, for session-routed events.</param>
    /// <param name="geometry">The session's geometry, for the geometric routes.</param>
    /// <param name="count">Events to write, <c>EventsLost</c> included.</param>
    /// <param name="bytes">Their bytes, count and block header excluded.</param>
    /// <param name="lost">Events the log no longer holds.</param>
    public void Collect<TGeometry>(EventPicks picks, uint lastTick, uint tick, EntityId controlled, SessionId session, ref TGeometry geometry,
        out int count, out int bytes, out long lost) where TGeometry : IEventGeometry, allows ref struct
    {
        picks.Clear();
        count = 0;
        bytes = 0;
        lost = 0;
        var from = lastTick == 0 || lastTick >= tick ? tick : lastTick + 1;
        if (from > _lastNonEmpty)
        {
            return;
        }

        // Nothing older than the summary can be counted: a longer outage's count is a lower bound, and walking it would cost the gap.
        if (tick - from >= SummaryDepth)
        {
            from = tick - SummaryDepth + 1;
        }

        for (var t = from; t <= tick && t != 0; t++)
        {
            var slotIndex = (int)(t % PushReplication.LogDepth);
            var slot = _log[slotIndex];
            if (slot.Valid && slot.TickNumber == t)
            {
                slot.Match(picks, controlled.RawValue, session.Value, ref geometry);
                for (var i = 0; i < picks.TempCount; i++)
                {
                    var e = picks.Temp[i];
                    picks.Add(((long)slotIndex << 32) | (uint)e);
                    bytes += slot.Lengths[e];
                }

                count += picks.TempCount;
                continue;
            }

            var summary = _summaries[t % SummaryDepth];
            if (summary.Valid && summary.TickNumber == t)
            {
                summary.Match(picks, controlled.RawValue, session.Value, ref geometry);
                lost += picks.TempCount;
            }
        }

        if (lost > 0)
        {
            count++;
            bytes += 10;
        }
    }

    /// <summary>
    /// The reliable events <paramref name="state"/>'s session is owed (14 § 7, SUB-35), in emission order, up to <paramref name="budget"/> bytes but always the
    /// first, so a burst larger than a frame goes over the next frames rather than being cut: first the ones an earlier frame judged routed to it and could
    /// not carry (its owed queue), then those of every tick after its cursor, each judged once, now — against its committed view, unchanged since its last
    /// published frame and so the view it had when they were emitted, or its pending one. What this frame cannot carry is queued by its publish
    /// (<see cref="CommitReliable"/>), never judged again.
    /// </summary>
    /// <param name="picks">The worker's scratch: its reliable list is filled.</param>
    /// <param name="state">The session's frame state: its committed cursor read, its pending one written.</param>
    /// <param name="tick">The tick being assembled.</param>
    /// <param name="controlled">The session's controlled entity, for <c>ToOwner</c>.</param>
    /// <param name="session">The session, for <c>ToSession</c>.</param>
    /// <param name="geometry">The session's geometry, for the geometric and key routes.</param>
    /// <param name="budget">The bytes this frame may give them, past the first.</param>
    /// <param name="count">Reliable events collected.</param>
    /// <param name="bytes">Their bytes.</param>
    /// <param name="lagging">The cursor is older than the ring: the session can no longer be kept reliable, and must be closed.</param>
    public void CollectReliable<TGeometry>(EventPicks picks, SessionFrameState state, uint tick, EntityId controlled, SessionId session, ref TGeometry geometry,
        int budget, out int count, out int bytes, out bool lagging) where TGeometry : IEventGeometry, allows ref struct
    {
        picks.ReliableCount = 0;
        picks.ReliableFromOwed = 0;
        picks.ReliableNewCount = 0;
        count = 0;
        bytes = 0;
        lagging = false;
        state.PendingReliableCursor = tick;
        if (!HasReliable)
        {
            return;
        }

        var depth = (uint)_reliable.Length;
        var full = false;
        for (var i = state.ReliableOwedHead; i < state.ReliableOwedCount; i++)
        {
            var pick = state.ReliableOwed[i];
            var t = (uint)(pick >> 32);
            var slot = _reliable[t & (uint)_reliableMask];
            if (tick - t >= depth || slot == null || slot.TickNumber != t)
            {
                // What it is owed has left the ring: it cannot be kept reliable, and is closed (the skip sweep closes it first).
                lagging = true;
                state.PendingReliableCursor = state.ReliableCursor;
                picks.ReliableCount = picks.ReliableFromOwed = count = bytes = 0;
                return;
            }

            var size = slot.Lengths[(int)(uint)pick];
            if (count > 0 && bytes + size > budget)
            {
                full = true;
                break;
            }

            picks.AddReliable(pick);
            picks.ReliableFromOwed++;
            bytes += size;
            count++;
        }

        // The first frame starts at its own tick.
        var from = state.ReliableCursor == 0 ? tick : state.ReliableCursor + 1;
        if (from <= tick && tick - from >= depth)
        {
            lagging = true;
            state.PendingReliableCursor = state.ReliableCursor;
            picks.ReliableCount = picks.ReliableFromOwed = count = bytes = 0;
            return;
        }

        for (var t = from; t <= tick && t <= _lastReliable; t++)
        {
            var slot = _reliable[t & (uint)_reliableMask];
            if (slot == null || !slot.Valid || slot.TickNumber != t || slot.Count == 0)
            {
                continue;
            }

            slot.Match(picks, controlled.RawValue, session.Value, ref geometry);
            for (var i = 0; i < picks.TempCount; i++)
            {
                var e = picks.Temp[i];
                var pick = ((long)t << 32) | (uint)e;
                var size = slot.Lengths[e];
                if (!full && (count == 0 || bytes + size <= budget))
                {
                    picks.AddReliable(pick);
                    bytes += size;
                    count++;
                }
                else
                {
                    full = true;
                    picks.AddReliableNew(pick);
                }
            }
        }
    }

    /// <summary>
    /// Commits a published (or idle) frame's reliable events: the owed ones it carried leave the queue, the newly judged ones it could not carry join it in
    /// order, and the cursor moves past every tick judged. Never called for a frame that was not published.
    /// </summary>
    public void CommitReliable(SessionFrameState state, EventPicks picks)
    {
        if (!HasReliable)
        {
            return;
        }

        state.ReliableOwedHead += picks.ReliableFromOwed;
        if (state.ReliableOwedHead == state.ReliableOwedCount)
        {
            state.ReliableOwedHead = 0;
            state.ReliableOwedCount = 0;
        }

        if (picks.ReliableNewCount > 0)
        {
            var live = state.ReliableOwedCount - state.ReliableOwedHead;
            var need = live + picks.ReliableNewCount;
            if (state.ReliableOwed.Length < need)
            {
                var grown = new long[Math.Max(need, state.ReliableOwed.Length * 2)];
                Array.Copy(state.ReliableOwed, state.ReliableOwedHead, grown, 0, live);
                state.ReliableOwed = grown;
            }
            else if (state.ReliableOwedHead > 0)
            {
                Array.Copy(state.ReliableOwed, state.ReliableOwedHead, state.ReliableOwed, 0, live);
            }

            Array.Copy(picks.ReliableNew, 0, state.ReliableOwed, live, picks.ReliableNewCount);
            state.ReliableOwedHead = 0;
            state.ReliableOwedCount = need;
        }

        state.ReliableCursor = state.PendingReliableCursor;
        System.Threading.Interlocked.Add(ref ReliableDelivered, picks.ReliableCount);
    }

    /// <summary>The tick of the oldest reliable event a session is still owed, or 0 when it is owed none.</summary>
    public static uint OldestOwed(SessionFrameState state) =>
        state.ReliableOwedHead < state.ReliableOwedCount ? (uint)(state.ReliableOwed[state.ReliableOwedHead] >> 32) : 0u;

    /// <summary>
    /// Bounds a frame's best-effort events to <paramref name="budget"/> bytes, the loss count's own included: the oldest that fit are kept and the rest are
    /// folded into the loss count — what a frame carries of events is bounded, so a burst can never make every frame oversize and starve the session's
    /// replication, and the best-effort events beside a reliable backlog take what is left of the frame's half.
    /// </summary>
    public void ShedTo(EventPicks picks, int budget, ref int count, ref int bytes, ref long lost)
    {
        var room = budget - 10;
        var keep = 0;
        var used = 0;
        for (; keep < picks.Count; keep++)
        {
            var pick = picks.Items[keep];
            var length = _log[(int)(pick >> 32)].Lengths[(int)(uint)pick];
            if (used + length > room)
            {
                break;
            }

            used += length;
        }

        lost += picks.Count - keep;
        picks.Count = keep;
        count = keep + (lost > 0 ? 1 : 0);
        bytes = used + (lost > 0 ? 10 : 0);
    }

    /// <summary>Writes the <c>EVENTS</c> block <see cref="Collect"/> described.</summary>
    public void Write(ref WireWriter w, EventPicks picks, int count, long lost)
    {
        var mark = TickWriter.BeginBlock(ref w, BlockTypes.Events);
        w.WriteVaru((uint)count);
        if (lost > 0)
        {
            w.WriteVaru(BuiltInEvents.EventsLostIdx);
            w.WriteVaru((uint)Math.Min(lost, uint.MaxValue));
        }

        // Reliable ones first: they are the older of the two whenever they carry a backlog, and in order among themselves either way.
        for (var i = 0; i < picks.ReliableCount; i++)
        {
            var pick = picks.Reliable[i];
            var slot = _reliable[(uint)(pick >> 32) & (uint)_reliableMask];
            var e = (int)(uint)pick;
            w.WriteBytes(slot.Arena.AsSpan(slot.Starts[e], slot.Lengths[e]));
        }

        for (var i = 0; i < picks.Count; i++)
        {
            var pick = picks.Items[i];
            var slot = _log[(int)(pick >> 32)];
            var e = (int)(uint)pick;
            w.WriteBytes(slot.Arena.AsSpan(slot.Starts[e], slot.Lengths[e]));
        }

        TickWriter.EndBlock(ref w, mark);
    }

    /// <summary>Counts a frame's delivery: <paramref name="count"/> events, <paramref name="lost"/> of them folded into <c>EventsLost</c>.</summary>
    public void NoteDelivered(int count, long lost)
    {
        System.Threading.Interlocked.Add(ref Delivered, count);
        if (lost > 0)
        {
            System.Threading.Interlocked.Add(ref Lost, lost);
        }
    }

    // ══ Storage ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════

    /// <summary>A worker slot's emissions. Padded past a cache line: workers emitting into neighbouring segments must not share one.</summary>
    private sealed class Segment
    {
        public byte[] Bytes = new byte[4096];
        public int Length;

        // The bytes the reliable records in Bytes reserved (each its event's largest encoding): given back when the segment is drained or discarded, so an
        // emit made after this tick's drain keeps its reservation for the next.
        public long Reserved;
        private int _gate;
#pragma warning disable CS0169, IDE0051 // padding
        private long _p0, _p1, _p2, _p3, _p4, _p5, _p6;
#pragma warning restore CS0169, IDE0051

        public void Enter()
        {
            while (System.Threading.Interlocked.CompareExchange(ref _gate, 1, 0) != 0)
            {
                System.Threading.Thread.SpinWait(8);
            }
        }

        public void Exit() => System.Threading.Volatile.Write(ref _gate, 0);
    }

    /// <summary>A geometric route's point: the event, the cell, the point, the event's viewpoint radius and the realm the point is in.</summary>
    private struct Geo
    {
        public ulong Key;
        public int Event;
        public float X;
        public float Y;
        public float Z;
        public float Radius;
        public ushort Realm;

        // The named entity's visibility mask (14 § 6), 0 for a point or a public entity.
        public uint Mask;
    }

    /// <summary>A ToKnown event filed under a group member's key (14 § 3): the set and key, the event, the member's identity, mask and realm.</summary>
    private struct Member
    {
        public long Key;
        public int Set;
        public int Event;
        public uint NetId;
        public uint Mask;
        public ushort Realm;

        // Positionless (14 § 5): held through the keys of any realm's sessions, so its block's realm does not bound who hears it.
        public bool Unplaced;
    }

    /// <summary>
    /// One tick of the event log: the encoded arena, each event's span, and its routing — the broadcast list, the owner and session lists sorted by key, the
    /// geometric entries sorted by cell. A summary slot keeps the routing and no bytes.
    /// </summary>
    private sealed class Tick
    {
        public Tick(int arenaBytes = 4096) => Arena = new byte[arenaBytes];

        public uint TickNumber;
        public bool Valid;
        public byte[] Arena;
        public int ArenaLength;
        public int[] Starts = new int[64];
        public int[] Lengths = new int[64];
        public int Count;
        public int[] Broadcast = new int[64];
        public int BroadcastCount;
        public ulong[] OwnerKeys = new ulong[16];
        public int[] OwnerEvents = new int[16];
        public int OwnerCount;
        public ulong[] DirectKeys = new ulong[16];
        public int[] DirectEvents = new int[16];
        public int DirectCount;
        public Geo[] Geos = new Geo[16];
        public int GeoCount;

        // ToKnown filings by group key (14 § 3), sorted by (set, key, event).
        public Member[] Members = new Member[4];
        public int MemberCount;

        // ToRealm filings (12-realms § 3): (realm << 1) | subtree, and the event.
        public ulong[] RealmKeys = new ulong[4];
        public int[] RealmEvents = new int[4];
        public int RealmCount;
        private int _pendingStart;

        public void Reset(uint tick)
        {
            TickNumber = tick;
            Valid = true;
            ArenaLength = 0;
            Count = 0;
            BroadcastCount = 0;
            OwnerCount = 0;
            DirectCount = 0;
            GeoCount = 0;
            RealmCount = 0;
            MemberCount = 0;
        }

        /// <summary>Empties the slot and marks it held by no tick.</summary>
        public void Release()
        {
            Reset(0);
            Valid = false;
        }

        public void EnsureArena(int bytes)
        {
            if (ArenaLength + bytes > Arena.Length)
            {
                Array.Resize(ref Arena, Math.Max(Arena.Length * 2, ArenaLength + bytes));
            }

            _pendingStart = ArenaLength;
        }

        public void Commit(int length) => ArenaLength = _pendingStart + length;

        /// <summary>The event just committed; returns its index.</summary>
        public int Add()
        {
            if (Count == Starts.Length)
            {
                Array.Resize(ref Starts, Count * 2);
                Array.Resize(ref Lengths, Count * 2);
            }

            Starts[Count] = _pendingStart;
            Lengths[Count] = ArenaLength - _pendingStart;
            return Count++;
        }

        public void AddBroadcast(int e)
        {
            if (BroadcastCount == Broadcast.Length)
            {
                Array.Resize(ref Broadcast, BroadcastCount * 2);
            }

            Broadcast[BroadcastCount++] = e;
        }

        public void AddOwner(ulong key, int e) => Append(ref OwnerKeys, ref OwnerEvents, ref OwnerCount, key, e);

        public void AddDirect(ulong key, int e) => Append(ref DirectKeys, ref DirectEvents, ref DirectCount, key, e);

        public void AddGeo(ulong key, int e, float x, float y, float z, float radius, ushort realm, uint mask = 0)
        {
            if (GeoCount == Geos.Length)
            {
                Array.Resize(ref Geos, GeoCount * 2);
            }

            Geos[GeoCount++] = new Geo { Key = key, Event = e, X = x, Y = y, Z = z, Radius = radius, Realm = realm, Mask = mask };
        }

        public void AddMember(int set, long key, int e, uint netId, uint mask, ushort realm, bool unplaced)
        {
            if (MemberCount == Members.Length)
            {
                Array.Resize(ref Members, MemberCount * 2);
            }

            Members[MemberCount++] = new Member { Set = set, Key = key, Event = e, NetId = netId, Mask = mask, Realm = realm, Unplaced = unplaced };
        }

        public void AddRealm(ushort realm, bool subtree, int e) => Append(ref RealmKeys, ref RealmEvents, ref RealmCount, ((ulong)realm << 1) | (subtree ? 1UL : 0UL), e);

        private static void Append(ref ulong[] keys, ref int[] events, ref int count, ulong key, int e)
        {
            if (count == keys.Length)
            {
                Array.Resize(ref keys, count * 2);
                Array.Resize(ref events, count * 2);
            }

            keys[count] = key;
            events[count++] = e;
        }

        /// <summary>Sorts the keyed lists by key, then emission order, and the geometric entries by cell.</summary>
        public void Finish()
        {
            SortKeyed(OwnerKeys, OwnerEvents, OwnerCount);
            SortKeyed(DirectKeys, DirectEvents, DirectCount);
            if (GeoCount > 1)
            {
                Geos.AsSpan(0, GeoCount).Sort(static (a, b) => a.Key != b.Key ? a.Key.CompareTo(b.Key) : a.Event.CompareTo(b.Event));
            }

            if (MemberCount > 1)
            {
                Members.AsSpan(0, MemberCount).Sort(static (a, b) =>
                    a.Set != b.Set ? a.Set.CompareTo(b.Set) : a.Key != b.Key ? a.Key.CompareTo(b.Key) : a.Event.CompareTo(b.Event));
            }
        }

        private static void SortKeyed(ulong[] keys, int[] events, int count)
        {
            if (count < 2)
            {
                return;
            }

            Array.Sort(keys, events, 0, count);

            // Array.Sort is not stable: restore emission order within each key's run.
            for (var i = 0; i < count;)
            {
                var j = i + 1;
                while (j < count && keys[j] == keys[i])
                {
                    j++;
                }

                if (j - i > 1)
                {
                    Array.Sort(events, i, j - i);
                }

                i = j;
            }
        }

        /// <summary>Copies another slot's routing, without its bytes: the summary of a tick the log will drop.</summary>
        public void CopyRouting(Tick from)
        {
            TickNumber = from.TickNumber;
            Valid = true;
            Count = from.Count;
            BroadcastCount = from.BroadcastCount;
            OwnerCount = from.OwnerCount;
            DirectCount = from.DirectCount;
            GeoCount = from.GeoCount;
            RealmCount = from.RealmCount;
            MemberCount = from.MemberCount;
            Copy(from.Members, ref Members, MemberCount);
            Copy(from.RealmKeys, ref RealmKeys, RealmCount);
            Copy(from.RealmEvents, ref RealmEvents, RealmCount);
            Copy(from.Broadcast, ref Broadcast, BroadcastCount);
            Copy(from.OwnerKeys, ref OwnerKeys, OwnerCount);
            Copy(from.OwnerEvents, ref OwnerEvents, OwnerCount);
            Copy(from.DirectKeys, ref DirectKeys, DirectCount);
            Copy(from.DirectEvents, ref DirectEvents, DirectCount);
            Copy(from.Geos, ref Geos, GeoCount);
        }

        private static void Copy<T>(T[] source, ref T[] target, int count)
        {
            if (target.Length < count)
            {
                target = new T[Math.Max(count, target.Length * 2)];
            }

            Array.Copy(source, target, count);
        }

        /// <summary>A session's matches in this tick, deduplicated, in emission order, into <paramref name="picks"/>' temp list.</summary>
        public void Match<TGeometry>(EventPicks picks, ulong controlled, ulong session, ref TGeometry geometry) where TGeometry : IEventGeometry, allows ref struct
        {
            picks.TempCount = 0;
            for (var i = 0; i < BroadcastCount; i++)
            {
                picks.AddTemp(Broadcast[i]);
            }

            var sources = BroadcastCount > 0 ? 1 : 0;
            var before = picks.TempCount;
            AddRun(picks, OwnerKeys, OwnerEvents, OwnerCount, controlled);
            sources += picks.TempCount > before ? 1 : 0;
            before = picks.TempCount;
            AddRun(picks, DirectKeys, DirectEvents, DirectCount, session);
            sources += picks.TempCount > before ? 1 : 0;
            before = picks.TempCount;

            // ToRealm (12-realms § 3): announcements, few per tick — walked, each tested against the session's realm and, for a subtree, its ancestors.
            for (var i = 0; i < RealmCount; i++)
            {
                if (geometry.InRealm((ushort)(RealmKeys[i] >> 1), (RealmKeys[i] & 1) != 0))
                {
                    picks.AddTemp(RealmEvents[i]);
                }
            }

            sources += picks.TempCount > before ? 1 : 0;
            before = picks.TempCount;
            var realm = geometry.Realm;

            if (GeoCount > 0)
            {
                if (geometry.World)
                {
                    for (var i = 0; i < GeoCount; i++)
                    {
                        ref var g = ref Geos[i];
                        if (g.Realm == realm && geometry.Sees(g.X, g.Y, g.Z, g.Radius) && (g.Mask == 0 || geometry.SeesTags(g.Mask)))
                        {
                            picks.AddTemp(g.Event);
                        }
                    }
                }
                else
                {
                    geometry.CellBox(out var minCx, out var maxCx, out var minCy, out var maxCy, out var minCz, out var maxCz);

                    // No entry in the box's key range: none in any of its rows.
                    if (CellKey(maxCx, maxCy, maxCz) < Geos[0].Key || CellKey(minCx, minCy, minCz) > Geos[GeoCount - 1].Key)
                    {
                        minCz = maxCz + 1;
                    }

                    for (var cz = minCz; cz <= maxCz; cz++)
                    {
                        for (var cy = minCy; cy <= maxCy; cy++)
                        {
                            var hi = CellKey(maxCx, cy, cz);
                            for (var i = LowerBound(CellKey(minCx, cy, cz)); i < GeoCount && Geos[i].Key <= hi; i++)
                            {
                                ref var g = ref Geos[i];
                                if (g.Realm == realm && geometry.Sees(g.X, g.Y, g.Z, g.Radius) && (g.Mask == 0 || geometry.SeesTags(g.Mask)))
                                {
                                    picks.AddTemp(g.Event);
                                }
                            }
                        }
                    }
                }
            }

            // By key (14 § 3): each key the session holds before or after the frame, and of its filings those naming a member its fill has reached.
            if (MemberCount > 0 && geometry.Groups is { } groups)
            {
                for (var set = 0; set < groups.SetCount; set++)
                {
                    var committed = groups.Committed(set);
                    MatchKeys(picks, set, committed, groups.Pending(set), realm, ref geometry);
                }
            }

            // Each source's matches are in emission order but for the geometric ones (in cell order); several sources interleave, and an event with two
            // points the session sees counts once — then they are sorted and deduplicated.
            var geo = picks.TempCount > before;
            if (picks.TempCount > 1 && (geo || sources > 1))
            {
                Array.Sort(picks.Temp, 0, picks.TempCount);
                var n = 1;
                for (var i = 1; i < picks.TempCount; i++)
                {
                    if (picks.Temp[i] != picks.Temp[n - 1])
                    {
                        picks.Temp[n++] = picks.Temp[i];
                    }
                }

                picks.TempCount = n;
            }
        }

        /// <summary>
        /// The filings of <paramref name="set"/> under a key held before or after the frame, below that key's fill cursor — the larger of the two sides' when
        /// both hold it. Each distinct key of the two is looked up from where the last ended, or, when the filings are fewer, each filing is tested against
        /// the keys: O(min · log max), never per held key and filing (#1407).
        /// </summary>
        private void MatchKeys<TGeometry>(EventPicks picks, int set, HeldKeys committed, HeldKeys pending, ushort realm, ref TGeometry geometry)
            where TGeometry : IEventGeometry, allows ref struct
        {
            if (committed.Count == 0 && pending.Count == 0)
            {
                return;
            }

            var lo = LowerBoundMember(set, long.MinValue);
            var hi = lo == MemberCount || Members[lo].Set != set ? lo : LowerBoundMember(set + 1, long.MinValue);
            if (lo == hi)
            {
                return;
            }

            if (hi - lo <= committed.Count + pending.Count)
            {
                var last = 0L;
                var cursor = 0u;
                for (var j = lo; j < hi; j++)
                {
                    ref var m = ref Members[j];
                    if (j == lo || m.Key != last)
                    {
                        last = m.Key;
                        cursor = Math.Max(committed.CursorOf(m.Key), pending.CursorOf(m.Key));
                    }

                    Pick(picks, ref m, cursor, realm, ref geometry);
                }

                return;
            }

            var c = 0;
            var p = 0;
            var from = lo;
            while ((c < committed.Count || p < pending.Count) && from < hi)
            {
                long key;
                uint keyCursor;
                if (p >= pending.Count || (c < committed.Count && committed.Keys[c] < pending.Keys[p]))
                {
                    key = committed.Keys[c];
                    keyCursor = committed.Cursors[c++];
                }
                else if (c >= committed.Count || pending.Keys[p] < committed.Keys[c])
                {
                    key = pending.Keys[p];
                    keyCursor = pending.Cursors[p++];
                }
                else
                {
                    key = committed.Keys[c];
                    keyCursor = Math.Max(committed.Cursors[c++], pending.Cursors[p++]);
                }

                var j = LowerBoundMember(set, key, from, hi);
                for (; j < hi && Members[j].Key == key; j++)
                {
                    Pick(picks, ref Members[j], keyCursor, realm, ref geometry);
                }

                from = j;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Pick<TGeometry>(EventPicks picks, ref Member m, uint cursor, ushort realm, ref TGeometry geometry)
            where TGeometry : IEventGeometry, allows ref struct
        {
            if (m.NetId < cursor && (m.Unplaced || m.Realm == realm) && (m.Mask == 0 || geometry.SeesTags(m.Mask)))
            {
                picks.AddTemp(m.Event);
            }
        }

        private int LowerBoundMember(int set, long key) => LowerBoundMember(set, key, 0, MemberCount);

        private int LowerBoundMember(int set, long key, int lo, int hi)
        {
            while (lo < hi)
            {
                var mid = (lo + hi) >>> 1;
                ref var m = ref Members[mid];
                if (m.Set < set || (m.Set == set && m.Key < key))
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo;
        }

        private static void AddRun(EventPicks picks, ulong[] keys, int[] events, int count, ulong key)
        {
            if (key == 0 || count == 0)
            {
                return;
            }

            for (var i = LowerBound(keys, count, key); i < count && keys[i] == key; i++)
            {
                picks.AddTemp(events[i]);
            }
        }

        private int LowerBound(ulong key)
        {
            var lo = 0;
            var hi = GeoCount;
            while (lo < hi)
            {
                var mid = (lo + hi) >>> 1;
                if (Geos[mid].Key < key)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo;
        }

        private static int LowerBound(ulong[] keys, int count, ulong key)
        {
            var lo = 0;
            var hi = count;
            while (lo < hi)
            {
                var mid = (lo + hi) >>> 1;
                if (keys[mid] < key)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo;
        }
    }
}
