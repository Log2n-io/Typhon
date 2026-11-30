using System;
using Typhon.Protocol;

namespace Typhon.Client;

/// <summary>
/// Receives a frame's events as they are decoded: the type, then its fields through the <see cref="IFieldSink"/> members. Called while the frame is being
/// applied, before its leaves, so an event can still resolve an entity that leaves in the same frame.
/// </summary>
/// <remarks>The store is not yet the frame's final state here; <see cref="TyphonClient.FrameApplied"/> is raised once it is.</remarks>
public interface IEventHandler : IFieldSink
{
    /// <summary>An event begins.</summary>
    /// <param name="type">The event type.</param>
    void Event(MessagePlan type);
}

/// <summary>
/// Decodes <c>TICK</c> messages straight into a <see cref="WorldStore"/>: one copy, from the wire into the store's columns (05-sdks § 1).
/// </summary>
/// <remarks>
/// <para>
/// <b>Apply order (03-wire-protocol § 5), whatever order the blocks travel in.</b> A first pass applies every block but <c>EVENTS</c> — enters, segments
/// and state records as they are decoded, then <c>SOURCES</c>, <c>SELF</c>, <c>ACKS</c> and <c>AGG</c> as they come — and collects the leaves; a second
/// pass reads the <c>EVENTS</c> blocks alone; the leaves apply last. An event therefore sees every enter and update of its frame, and every entity that
/// leaves in it (and this frame's aggregates, which § 5 orders after the leaves but nothing can observe in between). A <c>RESET</c> frame clears the store
/// before anything in it applies.
/// </para>
/// <para>
/// <b>netId reuse (03 § 10).</b> A frame never carries an enter and a leave for one netId, so an enter for a live netId replaces its holder and counts as
/// an anomaly, and a leave applies to whatever holds its netId once the frame's enters are in — provided the holder belongs to the leave's archetype, as a
/// segment or a state record must; otherwise the leave is an anomaly and changes nothing.
/// </para>
/// <para>
/// <b>No allocation in steady state.</b> The applier is the decoder's sink, so decoded numbers land in the store's arrays without an intermediate value; the
/// only allocations are text and bytes fields that change, and store growth.
/// </para>
/// </remarks>
public sealed class FrameApplier
{
    private enum Target
    {
        None,
        Entity,
        Self,
        Event,
    }

    private readonly WorldStore _store;
    private readonly IEventHandler _events;
    private readonly Clock _clock;
    private uint[] _leaves = new uint[64];
    private int[] _leaveArchetypes = new int[64];
    private int _leaveCount;
    private Target _target;

    /// <summary>Set by the first metric of a frame, read and cleared at its end, so one frame counts as one block however many values it carried.</summary>
    private bool _statsThisFrame;
    private ArchetypeStore _archetype;
    private AggregateGrid _aggregate;
    private int _slot;

    // The collection being decoded (W34) and its element: an element field's value goes there, whatever the record's target.
    private CollectionValue _collection;
    private int _element;

    /// <summary>Creates an applier.</summary>
    /// <param name="store">The store frames are applied to.</param>
    /// <param name="events">Receives decoded events, or <see langword="null"/> to drop them.</param>
    /// <param name="clock">
    /// Receives each frame's <c>PERIOD</c> change, and its receive time when <see cref="Apply(ReadOnlySpan{byte}, double)"/> is given one; or
    /// <see langword="null"/>. The TypeScript and native appliers' <c>clock</c> option. Not thread-safe: the clock must be driven (<see cref="Clock.Update"/>)
    /// on the thread that applies frames, or behind the caller's own lock.
    /// </param>
    public FrameApplier(WorldStore store, IEventHandler events = null, Clock clock = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _events = events;
        _clock = clock;
    }

    /// <summary>The clock this applier feeds, or <see langword="null"/>.</summary>
    public Clock Clock => _clock;

    /// <summary>Decodes and applies one <c>TICK</c> message.</summary>
    /// <param name="message">The whole message, type byte included.</param>
    /// <exception cref="WireFormatException">The message is malformed; the store may hold part of the frame and the session must be closed.</exception>
    /// <remarks>An exception thrown by the event handler propagates the same way: the frame is partly applied, and the session must be closed.</remarks>
    public void Apply(ReadOnlySpan<byte> message) => Apply(message, double.NaN);

    /// <summary>Decodes and applies one <c>TICK</c> message received at local time <paramref name="recvMs"/>, which the clock records.</summary>
    /// <param name="message">The whole message, type byte included.</param>
    /// <param name="recvMs">
    /// The local time the message was received, in milliseconds, on the clock <see cref="Clock.Update"/> is driven with; <see cref="double.NaN"/> records no
    /// arrival (the clock still receives the frame's <c>PERIOD</c>).
    /// </param>
    /// <exception cref="WireFormatException">The message is malformed; the store may hold part of the frame and the session must be closed.</exception>
    public void Apply(ReadOnlySpan<byte> message, double recvMs)
    {
        if (IsKeepalive(message))
        {
            ApplyKeepalive((TickFlags)message[KeepaliveFlagsOffset]);
            return;
        }

        // The realm frame is the session's, carried across frames by the store: a REALM block in the first pass replaces it, and the events pass then
        // decodes its positions over the new one (12-realms § 5.2).
        var frame = _store.Realm;
        var pass = new Pass(this, events: false);
        TickReader.Read(message, _store.Plan, ref frame, ref pass, TickBlocks.AllButEvents);
        pass = new Pass(this, events: true);
        TickReader.Read(message, _store.Plan, ref frame, ref pass, TickBlocks.Events);
        ApplyLeaves();
        FeedClock(recvMs);
    }

    private const int KeepaliveFlagsOffset = 5;

    /// <summary>
    /// A header-only <c>TICK</c> — type, tick, flags and the period when flagged, no block — without <c>RESET</c>, whose tick does not advance past the last
    /// frame or that precedes the session's first: a keepalive (17-tick-control § 6.2). The server's pump sends it while a link is idle and while the engine
    /// is held, carrying a tick already sent, so applying it as a frame would count a repeated tick as an anomaly and feed the clock an arrival stale by the
    /// hold. A header-only <c>TICK</c> that advances is an empty frame (a <c>PERIOD</c> on a quiet tick) and applies as one.
    /// </summary>
    private bool IsKeepalive(ReadOnlySpan<byte> message)
    {
        if (message.Length <= KeepaliveFlagsOffset || message[0] != MessageTypes.Tick)
        {
            return false;
        }

        var flags = (TickFlags)message[KeepaliveFlagsOffset];
        if (message.Length != KeepaliveFlagsOffset + 1 + ((flags & TickFlags.Period) != 0 ? 4 : 0) || (flags & TickFlags.Reset) != 0)
        {
            return false;
        }

        return _store.Tick < 0 || System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(message[1..]) <= _store.Tick;
    }

    // A keepalive changes nothing but the paused state, and only to set it: a flag-clear keepalive on resume precedes the resumed frame, which clears it.
    private void ApplyKeepalive(TickFlags flags)
    {
        _store.Keepalives++;
        if ((flags & TickFlags.Paused) != 0)
        {
            _store.Paused = true;
            _clock?.OnPause();
        }
    }

    // The TypeScript and native appliers' clock feed, step for step.
    private void FeedClock(double recvMs)
    {
        var clock = _clock;
        if (clock == null)
        {
            return;
        }

        // A RESET frame going back in time is a restarted server: the clock's timeline and render time belong to the old one, and would otherwise hold
        // render time at the old tick until the new one caught up.
        if ((_store.Flags & TickFlags.Reset) != 0 && _store.Tick < clock.LatestTick)
        {
            clock.Reset();
        }

        // A PAUSED frame pauses before its PERIOD and its arrival are read: a held or stepped tick's period is a wall length, and its arrival is stale.
        var paused = (_store.Flags & TickFlags.Paused) != 0;
        if (paused)
        {
            clock.OnPause();
        }

        if (_store.PeriodUs != 0)
        {
            // PERIOD in frame N + 1 is the duration of [N, N + 1] (03 § 3); ignored while paused, so the hold's length on the resumed frame too.
            clock.OnPeriodChange(_store.Tick - 1, _store.PeriodUs / 1000.0);
        }

        if (!paused)
        {
            // The first frame after a hold: the offset window is flushed before this frame's arrival re-anchors it.
            clock.OnResume();
        }

        if (!double.IsNaN(recvMs))
        {
            clock.OnFrame(_store.Tick, recvMs);
        }
    }

    private void BeginTick(uint tick, TickFlags flags, uint periodUs)
    {
        _store.BeginFrame();
        if ((flags & TickFlags.Reset) != 0)
        {
            _store.Reset();
        }

        // Ticks only advance within a session; a RESET is exempt, since a restarted server begins again low and its client keeps the store.
        if ((flags & TickFlags.Reset) == 0 && _store.Frames > 0 && tick <= _store.Tick)
        {
            _store.Anomalies++;
        }

        _store.Tick = tick;
        _store.Flags = flags;
        _store.PeriodUs = periodUs;
        _store.Paused = (flags & TickFlags.Paused) != 0;
        _leaveCount = 0;
        _target = Target.None;
    }

    private void Realm(RealmFrame frame)
    {
        _target = Target.None;
        _store.SetRealm(frame);
    }

    private void BeginEntities(ArchetypePlan archetype)
    {
        _archetype = _store.Archetypes[archetype.Idx];
        _target = Target.None;
        _collection = null;
    }

    private void Enter(uint netId, scoped ReadOnlySpan<double> position, scoped ReadOnlySpan<double> velocity, uint t0, byte epoch)
    {
        if (_store.TryLocate(netId, out var oldArchetype, out var oldSlot))
        {
            // A frame never carries a netId's leave and its reuse (03 § 10), so this holder was never released: the enter replaces it.
            _store.Archetypes[oldArchetype].Release(oldSlot, immediate: false);
            _store.Unmap(netId);
            _store.Anomalies++;
        }

        if (netId == 0 || netId > _store.MaxNetId)
        {
            _store.Anomalies++;
            _target = Target.None;
            return;
        }

        var slot = _archetype.Allocate(netId);
        _store.TryMap(netId, _archetype.Plan.Idx, slot);

        if (_archetype.Dims > 0)
        {
            // An enter is the entity's first segment: the ring starts again from it, so nothing of the slot's previous occupant can be evaluated.
            _archetype.ResetMotion(slot, position, velocity, t0, epoch);
        }

        _slot = slot;
        _target = Target.Entity;
    }

    private void Segment(uint netId, scoped ReadOnlySpan<double> position, scoped ReadOnlySpan<double> velocity, uint t0, byte epoch)
    {
        _target = Target.None;
        if (!_store.TryLocate(netId, out var archetype, out var slot) || archetype != _archetype.Plan.Idx)
        {
            _store.Anomalies++;
            return;
        }

        _archetype.PushSegment(slot, position, velocity, t0, epoch);
        _archetype.MarkUpdated(slot, 0, moved: true);
    }

    private void State(uint netId, byte groupMask)
    {
        if (!_store.TryLocate(netId, out var archetype, out var slot) || archetype != _archetype.Plan.Idx)
        {
            _store.Anomalies++;
            _target = Target.None;
            return;
        }

        _archetype.MarkUpdated(slot, groupMask, moved: false);
        _slot = slot;
        _target = Target.Entity;
    }

    private void Leave(uint netId)
    {
        _target = Target.None;
        if (_leaveCount == _leaves.Length)
        {
            Array.Resize(ref _leaves, _leaves.Length * 2);
            Array.Resize(ref _leaveArchetypes, _leaves.Length);
        }

        _leaves[_leaveCount] = netId;
        _leaveArchetypes[_leaveCount++] = _archetype.Plan.Idx;
    }

    private void Event(MessagePlan type)
    {
        _target = Target.Event;
        _events?.Event(type);
    }

    private void Self(ArchetypePlan archetype, uint netId, ushort lastSeq, byte ownerMask)
    {
        _store.Self.Receive(archetype, netId, lastSeq, ownerMask);
        _target = Target.Self;
    }

    private void Ack(ushort seq, byte reason) => _store.Acks.Add((seq, reason));

    private void Source(ushort requestId, byte status, ushort code) => _store.Sources.Add((requestId, status, code));

    private void Group(byte kind, uint set, long key) => _store.Group(kind, set, key);

    private void BeginAggregate(CatalogGrid grid, bool reset)
    {
        _target = Target.None;
        if (reset)
        {
            _store.Aggregates[grid.Idx].Clear();
        }

        _aggregate = _store.Aggregates[grid.Idx];
    }

    private void AggregateCell(uint cell, scoped ReadOnlySpan<uint> counts)
    {
        if (cell >= (uint)_aggregate.CellCount)
        {
            _store.Anomalies++;
            return;
        }

        _aggregate.Set(cell, counts);
    }

    private void Metric(MetricPlan metric, int valueIndex, double value)
    {
        _statsThisFrame = true;

        // MetricPlan.Offset, not a scan for the plan in its segment: the arrays are built from the same two lists in the same order (WorldStore's
        // constructor), so the position the plan carries IS the row, and finding it again per VALUE was quadratic in the metric count (F10).
        var values = metric.Session ? _store.SessionMetricValues : _store.ServerMetricValues;
        values[metric.Offset][valueIndex] = value;
    }

    private void Debug(byte subType, scoped ReadOnlySpan<byte> payload) => _target = Target.None;

    private void Ext(uint appTypeId, scoped ReadOnlySpan<byte> payload) => _target = Target.None;

    private void UnknownBlock(byte blockType) => _target = Target.None;

    private void ApplyLeaves()
    {
        for (var i = 0; i < _leaveCount; i++)
        {
            var netId = _leaves[i];
            if (!_store.TryLocate(netId, out var archetype, out var slot) || archetype != _leaveArchetypes[i])
            {
                _store.Anomalies++;
                continue;
            }

            _store.Archetypes[archetype].Release(slot, immediate: false);
            _store.Unmap(netId);
        }

        _target = Target.None;
        _store.Frames++;
    }

    private void Number(FieldPlan field, scoped ReadOnlySpan<double> components)
    {
        if (field.Parent != null)
        {
            if (_collection != null)
            {
                components.CopyTo(_collection.Numbers[field.Ordinal].AsSpan(_element * field.Components, field.Components));
            }

            return;
        }

        switch (_target)
        {
            case Target.Entity:
                components.CopyTo(_archetype.Numbers[field.Ordinal].AsSpan(_slot * field.Components, field.Components));
                break;
            case Target.Self:
                components.CopyTo(_store.Self.Numbers[field.Ordinal] ??= new double[field.Components]);
                break;
            case Target.Event:
                _events?.Number(field, components);
                break;
        }
    }

    private void Integer64(FieldPlan field, scoped ReadOnlySpan<ulong> components)
    {
        if (field.Parent != null)
        {
            if (_collection != null)
            {
                components.CopyTo(_collection.Integers[field.Ordinal].AsSpan(_element * field.Components, field.Components));
            }

            return;
        }

        switch (_target)
        {
            case Target.Entity:
                components.CopyTo(_archetype.Integers[field.Ordinal].AsSpan(_slot * field.Components, field.Components));
                break;
            case Target.Self:
                components.CopyTo(_store.Self.Integers[field.Ordinal] ??= new ulong[field.Components]);
                break;
            case Target.Event:
                _events?.Integer64(field, components);
                break;
        }
    }

    private void Text(FieldPlan field, scoped ReadOnlySpan<byte> utf8)
    {
        if (field.Parent != null)
        {
            if (_collection != null)
            {
                var texts = _collection.Texts[field.Ordinal];
                texts[_element] = Same(texts[_element], utf8) ? texts[_element] : Utf8(utf8);
            }

            return;
        }

        switch (_target)
        {
            case Target.Entity:
                _archetype.Texts[field.Ordinal][_slot] = Utf8(utf8);
                break;
            case Target.Self:
                _store.Self.Texts[field.Ordinal] = Utf8(utf8);
                break;
            case Target.Event:
                _events?.Text(field, utf8);
                break;
        }
    }

    private void Bytes(FieldPlan field, scoped ReadOnlySpan<byte> bytes)
    {
        if (field.Parent != null)
        {
            // A plan refuses bytes in a collection's element; never routed by the element's ordinal into the record's fields.
            return;
        }

        switch (_target)
        {
            case Target.Entity:
                _archetype.BytesColumns[field.Ordinal][_slot] = Copy(bytes, _archetype.BytesColumns[field.Ordinal][_slot]);
                break;
            case Target.Self:
                _store.Self.Bytes[field.Ordinal] = Copy(bytes, _store.Self.Bytes[field.Ordinal]);
                break;
            case Target.Event:
                _events?.Bytes(field, bytes);
                break;
        }
    }

    // A collection (W34), entity or owner: its elements overwrite the list whole, into the columns it already has.
    private void Collection(FieldPlan field, int total, int sent)
    {
        _collection = _target switch
        {
            Target.Entity => _archetype.CollectionAt(field, _slot),
            Target.Self => _store.Self.CollectionAt(field),
            _ => null,
        };

        _collection?.Begin(total, sent);
        _element = 0;
    }

    private void CollectionElement(FieldPlan field, int index) => _element = index;

    // A list's text rarely changes between two sends of it: an equal string is kept rather than decoded again.
    private static bool Same(string held, ReadOnlySpan<byte> utf8) =>
        held != null && System.Text.Encoding.UTF8.GetByteCount(held) == utf8.Length && Utf8Equals(held, utf8);

    // Decoded a chunk at a time against the held string, so a long text compares without a buffer of its length.
    private static bool Utf8Equals(string held, ReadOnlySpan<byte> utf8)
    {
#if !NET
        // netstandard2.1 has no Utf8.ToUtf16: decode whole (one allocation, on that target only), with the same replacement of invalid sequences.
        return held == System.Text.Encoding.UTF8.GetString(utf8);
#else
        Span<char> chunk = stackalloc char[128];
        var rest = held.AsSpan();
        while (!utf8.IsEmpty)
        {
            System.Text.Unicode.Utf8.ToUtf16(utf8, chunk, out var read, out var written);
            if (read == 0 || written > rest.Length || !chunk[..written].SequenceEqual(rest[..written]))
            {
                return false;
            }

            utf8 = utf8[read..];
            rest = rest[written..];
        }

        return rest.IsEmpty;
#endif
    }

    private void List(FieldPlan field, int count, scoped ReadOnlySpan<double> components)
    {
        // Lists are event and command fields only (the catalog validator refuses them on archetypes).
        if (_target == Target.Event)
        {
            _events?.List(field, count, components);
        }
    }

    /// <summary>
    /// The sink of one read: every block but <c>EVENTS</c>, or <c>EVENTS</c> alone. A struct, so the reader's calls stay direct and nothing allocates; and
    /// private, so no caller can read a frame into the store without the second pass and the leaves.
    /// </summary>
    private readonly struct Pass : ITickSink
    {
        private readonly FrameApplier _applier;
        private readonly bool _events;

        public Pass(FrameApplier applier, bool events)
        {
            _applier = applier;
            _events = events;
        }

        public void BeginTick(uint tick, TickFlags flags, uint periodUs)
        {
            if (_events)
            {
                _applier._target = Target.None;
            }
            else
            {
                _applier.BeginTick(tick, flags, periodUs);
            }
        }

        public void Realm(RealmFrame frame) => _applier.Realm(frame);

        public void BeginEntities(ArchetypePlan archetype) => _applier.BeginEntities(archetype);

        public void Enter(uint netId, scoped ReadOnlySpan<double> position, scoped ReadOnlySpan<double> velocity, uint t0, byte epoch)
        {
            _applier._store.Records++;
            _applier.Enter(netId, position, velocity, t0, epoch);
        }

        public void Segment(uint netId, scoped ReadOnlySpan<double> position, scoped ReadOnlySpan<double> velocity, uint t0, byte epoch)
        {
            _applier._store.Records++;
            _applier.Segment(netId, position, velocity, t0, epoch);
        }

        public void State(uint netId, byte groupMask)
        {
            _applier._store.Records++;
            _applier.State(netId, groupMask);
        }

        public void Leave(uint netId)
        {
            _applier._store.Records++;
            _applier.Leave(netId);
        }

        public void Event(MessagePlan type) => _applier.Event(type);

        public void Self(ArchetypePlan archetype, uint netId, ushort lastSeq, byte ownerMask) => _applier.Self(archetype, netId, lastSeq, ownerMask);

        public void Ack(ushort seq, byte reason) => _applier.Ack(seq, reason);

        public void Source(ushort requestId, byte status, ushort code) => _applier.Source(requestId, status, code);

        public void Group(byte kind, uint set, long key) => _applier.Group(kind, set, key);

        public void BeginAggregate(CatalogGrid grid, bool reset) => _applier.BeginAggregate(grid, reset);

        public void AggregateCell(uint cell, scoped ReadOnlySpan<uint> counts) => _applier.AggregateCell(cell, counts);

        public void Metric(MetricPlan metric, int valueIndex, double value) => _applier.Metric(metric, valueIndex, value);

        public void Debug(byte subType, scoped ReadOnlySpan<byte> payload) => _applier.Debug(subType, payload);

        public void Ext(uint appTypeId, scoped ReadOnlySpan<byte> payload) => _applier.Ext(appTypeId, payload);

        public void UnknownBlock(byte blockType) => _applier.UnknownBlock(blockType);

        public void EndTick()
        {
            if (_applier._statsThisFrame)
            {
                _applier._statsThisFrame = false;
                _applier._store.StatsBlocks++;
            }

            _applier._target = Target.None;
            _applier._collection = null;
        }

        public void Number(FieldPlan field, scoped ReadOnlySpan<double> components) => _applier.Number(field, components);

        public void Integer64(FieldPlan field, scoped ReadOnlySpan<ulong> components) => _applier.Integer64(field, components);

        public void Text(FieldPlan field, scoped ReadOnlySpan<byte> utf8) => _applier.Text(field, utf8);

        public void Bytes(FieldPlan field, scoped ReadOnlySpan<byte> bytes) => _applier.Bytes(field, bytes);

        public void List(FieldPlan field, int count, scoped ReadOnlySpan<double> components) => _applier.List(field, count, components);

        public void Collection(FieldPlan field, int total, int sent) => _applier.Collection(field, total, sent);

        public void CollectionElement(FieldPlan field, int index) => _applier.CollectionElement(field, index);
    }

    // A text field that changes allocates its new string: the one allocation a decode makes, and only for a field that travelled. An empty text reuses
    // the interned empty string.
    private static string Utf8(ReadOnlySpan<byte> utf8) =>
        utf8.IsEmpty ? string.Empty : System.Text.Encoding.UTF8.GetString(utf8);

    private static byte[] Copy(ReadOnlySpan<byte> bytes, byte[] previous)
    {
        if (previous != null && previous.AsSpan().SequenceEqual(bytes))
        {
            return previous;
        }

        return bytes.ToArray();
    }
}
