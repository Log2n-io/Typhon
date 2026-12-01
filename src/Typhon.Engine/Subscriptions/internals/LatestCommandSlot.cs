using System;
using System.Buffers.Binary;
using System.Threading;

namespace Typhon.Engine.Internals;

/// <summary>
/// One session's newest command of one latest-wins type (<see cref="CommandCoalesce.LatestPerSession"/>), overwritten at WRITE by the transport thread and
/// taken at most once per tick by the drain: a wait-free triple buffer.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why at write and not at drain (D7, design/Runtime/17 § 6.4).</b> Coalescing used to happen when the drain appended to the tick's buffer, so a latest-wins
/// command travelled through the session's ring like any other. A tick that does not come — a held engine, a stalled one — let the ring fill with the
/// OLDEST intents and drop the newest, and the resume applied input that was already wrong. Here the newest replaces the previous one where it is written,
/// so the ring never carries a latest-wins command and a hold of any length keeps exactly one, the newest.
/// </para>
/// <para>
/// <b>The protocol: three buffers, one exchanged word.</b> The writer owns one buffer, the reader owns one, and the third is published in
/// <see cref="_state"/> with a fresh bit. The writer fills its own buffer, then exchanges it with the published one — taking back whatever was there; the
/// reader swaps its own buffer with the published one when the fresh bit is set. Each side touches only the buffer it owns, so neither waits or reads a
/// torn record. <see cref="Interlocked"/> operations are full fences on x64 and arm64 alike, so the writer's record bytes are visible before the word that
/// publishes them and the reader's copy-out finishes before its buffer is handed back. A seqlock would need the <c>OlcLatch</c> barriers on arm64 and a
/// retry loop on the tick; this needs neither.
/// </para>
/// <para>
/// <b>The published word carries the ring position the writer had reached</b> (<see cref="IngressRing.ProducerPosition"/>). The drain takes a record only
/// once it has drained the session's ring up to that position: every ring record the session framed before this command is then delivered in the same
/// tick, so <c>lastSeq</c> — the highest seq drained — never covers a seq still waiting in the ring, nor a slot the drain has not taken. A record written
/// after the drain's ring pass waits one tick. The take is one compare-exchange; when the writer publishes in between, it is retried next tick.
/// </para>
/// <para>
/// <b>One writer per session.</b> The transport thread that owns the connection is the only writer (its <c>OnMessage</c> runs under the connection's gate),
/// as for the session's ring and token buckets; the drain chunk that owns the session is the only reader. The writer's and the reader's indices are plain
/// fields for that reason.
/// </para>
/// <para>
/// <b>A record is stored exactly as the ring frames it</b> — <c>u16 wireIdx | u16 seq | u32 clientTick</c>, then the decoded command — so the drain applies it
/// through the same path as a ring record, realm check included, and lastSeq settles it the same way.
/// </para>
/// </remarks>
internal sealed class LatestCommandSlot
{
    private const long IndexMask = 0b11;
    private const long Fresh = 0b100;
    private const int StampShift = 3;
    private const int LengthBytes = sizeof(ushort);

    private readonly byte[] _buffers;
    private readonly int _stride;

    // Shared: (ring position << 3) | Fresh | the published buffer's index. Written only by Interlocked operations.
    private long _state;

    // Writer-owned and reader-owned: always a permutation of {0, 1, 2} with the published index.
    private int _writeIdx = 1;
    private int _readIdx = 2;

    /// <summary>Creates a slot for a command type whose decoded payload is at most <paramref name="payloadBytes"/>.</summary>
    /// <param name="payloadBytes">The command's payload size, or the region's largest record.</param>
    public LatestCommandSlot(int payloadBytes)
    {
        _stride = LengthBytes + SubscriptionsIngress.RecordHeaderBytes + Math.Max(0, payloadBytes);
        _buffers = new byte[3 * _stride];
    }

    /// <summary>Whether a record is waiting for the drain. Any thread; an acquire load.</summary>
    public bool HasFresh => (Volatile.Read(ref _state) & Fresh) != 0;

    /// <summary>
    /// Writer side: makes this the session's newest command of the type, replacing the one the drain has not taken yet, if any.
    /// </summary>
    /// <param name="wireIdx">The command's wire index, with its realm-framing flag.</param>
    /// <param name="seq">The client's sequence number.</param>
    /// <param name="clientTick">The client's tick for the batch.</param>
    /// <param name="payload">The decoded command.</param>
    /// <param name="ringPosition">The session ring's <see cref="IngressRing.ProducerPosition"/> as this command is written.</param>
    /// <param name="replacedSeq">The sequence number of the record this one replaced, when one was replaced.</param>
    /// <returns><see langword="true"/> when an untaken record was replaced: its command was coalesced away and will never be read.</returns>
    public bool Write(ushort wireIdx, ushort seq, uint clientTick, scoped ReadOnlySpan<byte> payload, long ringPosition, out ushort replacedSeq)
    {
        var buffer = new Span<byte>(_buffers, _writeIdx * _stride, _stride);
        var length = SubscriptionsIngress.RecordHeaderBytes + payload.Length;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, (ushort)length);
        var record = buffer[LengthBytes..];
        BinaryPrimitives.WriteUInt16LittleEndian(record, wireIdx);
        BinaryPrimitives.WriteUInt16LittleEndian(record[2..], seq);
        BinaryPrimitives.WriteUInt32LittleEndian(record[4..], clientTick);
        payload.CopyTo(record[SubscriptionsIngress.RecordHeaderBytes..]);

        // Full fence: the bytes above are visible before the word that publishes them. What comes back is now this thread's buffer.
        var previous = Interlocked.Exchange(ref _state, (ringPosition << StampShift) | Fresh | (uint)_writeIdx);
        _writeIdx = (int)(previous & IndexMask);
        if ((previous & Fresh) == 0)
        {
            replacedSeq = 0;
            return false;
        }

        replacedSeq = BinaryPrimitives.ReadUInt16LittleEndian(new ReadOnlySpan<byte>(_buffers, (_writeIdx * _stride) + LengthBytes + 2, sizeof(ushort)));
        return true;
    }

    /// <summary>
    /// Reader side: takes the newest record, if one arrived since the last take and the ring has been drained past the point it was written at. The span
    /// stays valid until the next take.
    /// </summary>
    /// <param name="drainedPosition">The session ring's <see cref="IngressRing.ConsumerPosition"/> after this tick's ring drain.</param>
    /// <param name="record">The record, in the ring's framing (header, then payload).</param>
    /// <returns><see langword="false"/> when nothing new was written, or it must wait for the next tick.</returns>
    public bool TryTake(long drainedPosition, out ReadOnlySpan<byte> record)
    {
        // One acquire load when nothing is waiting, which is the common case on every tick for every session.
        var state = Volatile.Read(ref _state);
        if ((state & Fresh) == 0 || (state >> StampShift) > drainedPosition)
        {
            record = default;
            return false;
        }

        // Only the reader clears Fresh. A writer publishing in between makes the exchange fail: its newer record is taken next tick.
        if (Interlocked.CompareExchange(ref _state, _readIdx, state) != state)
        {
            record = default;
            return false;
        }

        _readIdx = (int)(state & IndexMask);
        var buffer = new ReadOnlySpan<byte>(_buffers, _readIdx * _stride, _stride);
        record = buffer.Slice(LengthBytes, BinaryPrimitives.ReadUInt16LittleEndian(buffer));
        return true;
    }
}
