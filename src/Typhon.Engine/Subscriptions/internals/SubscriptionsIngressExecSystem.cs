using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using Typhon.Profiler;
using Typhon.Protocol;

namespace Typhon.Engine.Internals;

/// <summary>
/// A session's realm as its client holds it, for the transport's command decode (12-realms § 2.5): the realm of its last published <c>RESET</c> with its
/// frame, the one before with its frame, and the tick of the switch between them. Immutable, replaced whole by the frame stage BEFORE the switching frame
/// is published — so a command a client built in the new realm can never meet the old view — and read by the transport with one acquire load; the
/// transport reads no other session state (SUB-05).
/// </summary>
internal sealed class SessionRealmView
{
    public SessionRealmView(SessionId session, int committed, RealmFrame frame, int previous, RealmFrame previousFrame, uint switchTick)
    {
        Session = session;
        Committed = committed;
        Frame = frame;
        Previous = previous;
        PreviousFrame = previousFrame;
        SwitchTick = switchTick;
    }

    /// <summary>The session this view is of: a slot's next occupant never reads its predecessor's.</summary>
    public SessionId Session { get; }

    public int Committed { get; }

    public RealmFrame Frame { get; }

    public int Previous { get; }

    public RealmFrame PreviousFrame { get; }

    public uint SwitchTick { get; }
}

/// <summary>
/// One session's inbound path: the ring a transport thread frames into, the per-type token buckets that gate it, and the region and sequence the tick keeps.
/// </summary>
/// <remarks>
/// <b>Two owners, split by field and not by lock.</b> The ring is SPSC and needs neither side to hold anything; the buckets and the drop counters belong to
/// the transport thread that owns the connection; the region, the last sequence and the delivered counters belong to the tick. Nothing here is written by
/// both, which is what makes the whole path lock-free once a session exists (SUB-05's shape, one level below the session table).
/// </remarks>
internal sealed class SessionIngress
{
    /// <summary>Creates a row for a session that has just taken a ring.</summary>
    /// <param name="session">The identity.</param>
    /// <param name="lease">Its ring.</param>
    /// <param name="commandTypeCount">How many command types the catalog declares, which sizes the token buckets.</param>
    /// <param name="commands">The bound command types, whose latest-wins types each get a slot; <see langword="null"/> for none.</param>
    public SessionIngress(SessionId session, in IngressRingLease lease, int commandTypeCount, CommandRegistry commands = null)
    {
        Session = session;
        Lease = lease;
        Tokens = new double[commandTypeCount];
        BucketStamp = new long[commandTypeCount];
        BucketPrimed = new bool[commandTypeCount];

        var latest = commands?.LatestTypes ?? [];
        Slots = new LatestCommandSlot[latest.Length];
        for (var i = 0; i < latest.Length; i++)
        {
            Slots[i] = new LatestCommandSlot(latest[i].PayloadSize);
        }
    }

    /// <summary>
    /// How many refusals the side store holds between two drains: the drain places at most <see cref="SubscriptionsIngress.RefusalAcksPerTick"/> of a session's
    /// refusals in a tick's log, so more would only be capped there.
    /// </summary>
    internal const int AckStoreCapacity = SubscriptionsIngress.RefusalAcksPerTick;

    private const long SettledValid = 1L << 16;
    private const int SettledStampShift = 17;

    // The ACK side store (D7): refusals the ring had no room for — an ACK is a ring record, so it cannot travel in the ring that overflowed. SPSC: the
    // transport thread writes an entry then releases _ackHead; the drain acquires _ackHead, reads, then releases _ackTail. An entry is
    // (reason << 16) | seq, stamped with the ring position the transport had reached (IngressRing.ProducerPosition): the drain takes it only once the ring
    // is drained that far, so an ACK never reaches a client in a frame whose lastSeq it does not settle, and lastSeq never covers a refusal whose ACK is
    // still waiting here.
    private readonly int[] _ackStore = new int[AckStoreCapacity];
    private readonly long[] _ackStamp = new long[AckStoreCapacity];
    private int _ackHead;
    private int _ackTail;

    // The highest seq settled outside any record — a refusal past the side store, an off-tick command — packed as (ring position << 17) | SettledValid | seq,
    // 0 for none. Raised by the transport thread with a CAS, taken (and cleared) by the drain with a CAS once the ring is drained past the position: a value
    // folded every tick for ever would, after 2¹⁵ more seqs, read as NEWER than lastSeq under serial arithmetic and move it backwards.
    private long _settledSeq;

    /// <summary>
    /// The session's newest command of each latest-wins type, indexed by <see cref="CommandTypeInfo.LatestSlot"/>: written by the transport thread, taken by
    /// the drain (<see cref="LatestCommandSlot"/>).
    /// </summary>
    public LatestCommandSlot[] Slots { get; }

    /// <summary>Whose row this is.</summary>
    public SessionId Session { get; }

    /// <summary>The ring, and the proof the pool handed it out.</summary>
    public IngressRingLease Lease { get; }

    /// <summary>The ring itself.</summary>
    public IngressRing Ring => Lease.Ring;

    /// <summary>Tokens left in each command type's bucket. Transport-thread owned.</summary>
    public double[] Tokens { get; }

    /// <summary>When each bucket was last refilled, as a <see cref="Stopwatch"/> timestamp. Transport-thread owned.</summary>
    public long[] BucketStamp { get; }

    /// <summary>Whether each command type's bucket has been primed (filled to its own depth on that type's first command). Transport-thread owned.</summary>
    public bool[] BucketPrimed { get; }

    /// <summary>Commands refused on the transport thread — past the rate, refused by role, or failing the pre-check. Transport-thread owned.</summary>
    public long RefusedCommands;

    /// <summary>
    /// Commands refused for ignoring the catalog's declared limits — past a command's rate, or sent by a role that may not — which the abuse rule counts
    /// (SUB-27). A pre-check refusal or an invalid region is not in it: those are game outcomes or client bugs, not a client ignoring its limits.
    /// Transport-thread owned.
    /// </summary>
    public long PolicyRefusals;

    /// <summary>Whole <c>COMMANDS</c> messages refused over the session's inbound budget. Transport-thread owned.</summary>
    public long OverBudgetMessages;

    /// <summary>The tick <see cref="RefusalAcksThisTick"/> counts for. Tick owned.</summary>
    public long RefusalAckTick = long.MinValue;

    /// <summary>Transport-side refusals placed in the tick's acknowledgement log this tick. Tick owned.</summary>
    public int RefusalAcksThisTick;

    /// <summary>
    /// Transport-side refusals past <see cref="SubscriptionsIngress.RefusalAcksPerTick"/> in one tick: settled by <c>lastSeq</c>, not acknowledged, so one
    /// session cannot take the whole shared log from the others. Tick owned.
    /// </summary>
    public long RefusalAcksCapped;

    /// <summary>Commands the ring had no room for. Each one is answered <c>RATE_LIMITED</c> through the side store. Transport-thread owned.</summary>
    public long DroppedCommands;

    /// <summary>
    /// Refusals — already decided, so not drops — whose ACK record the ring had no room for: each one travels in the side store instead. Transport-thread
    /// owned.
    /// </summary>
    public long OverflowedRefusals;

    /// <summary>
    /// Refusals the side store had no room for either: settled by <c>lastSeq</c> alone, never acknowledged. Transport-thread owned.
    /// </summary>
    public long UnstoredAcks;

    /// <summary>Transport side: where the session's ring has been framed up to, which stamps what is handed to the tick outside it.</summary>
    private long ProducerStamp => Ring?.ProducerPosition ?? 0;

    /// <summary>
    /// Transport side: answers a record the ring refused. The refusal goes to the side store, or — when that is full too — is settled through
    /// <c>lastSeq</c> and counted on <see cref="UnstoredAcks"/>.
    /// </summary>
    /// <param name="seq">The refused command's sequence number.</param>
    /// <param name="reason">An <see cref="AckReasons"/> code.</param>
    /// <returns><see langword="false"/> when the store was full and only <c>lastSeq</c> will settle it.</returns>
    public bool StoreAck(ushort seq, byte reason)
    {
        var head = _ackHead;
        if (unchecked(head - Volatile.Read(ref _ackTail)) >= AckStoreCapacity)
        {
            UnstoredAcks++;
            NoteSettledSeq(seq);
            return false;
        }

        var at = (int)((uint)head % AckStoreCapacity);
        _ackStore[at] = (reason << 16) | seq;
        _ackStamp[at] = ProducerStamp;

        // Release: the entry is visible before the cursor that publishes it.
        Volatile.Write(ref _ackHead, unchecked(head + 1));
        return true;
    }

    /// <summary>Tick side: takes the oldest refusal the side store holds, once the ring has been drained past the point it was stored at.</summary>
    /// <param name="drainedPosition">The ring's <see cref="IngressRing.ConsumerPosition"/> after this tick's ring drain.</param>
    /// <param name="seq">Its sequence number.</param>
    /// <param name="reason">Its <see cref="AckReasons"/> code.</param>
    /// <returns><see langword="false"/> when the store is empty, or its oldest entry waits for the next tick.</returns>
    public bool TryTakeStoredAck(long drainedPosition, out ushort seq, out byte reason)
    {
        seq = 0;
        reason = 0;
        var tail = _ackTail;
        if (tail == Volatile.Read(ref _ackHead))
        {
            return false;
        }

        var at = (int)((uint)tail % AckStoreCapacity);
        if (_ackStamp[at] > drainedPosition)
        {
            return false;
        }

        var entry = _ackStore[at];
        seq = (ushort)entry;
        reason = (byte)(entry >> 16);

        // Release: the entry is read before the transport may reuse its place.
        Volatile.Write(ref _ackTail, unchecked(tail + 1));
        return true;
    }

    /// <summary>
    /// Transport side: settles <paramref name="seq"/> through <c>lastSeq</c> at a coming drain, with no record — a refusal past the side store, an off-tick
    /// command. Keeps the highest under RFC 1982 serial arithmetic.
    /// </summary>
    /// <param name="seq">The sequence number.</param>
    public void NoteSettledSeq(ushort seq)
    {
        var stamped = (ProducerStamp << SettledStampShift) | SettledValid | seq;
        while (true)
        {
            var current = Volatile.Read(ref _settledSeq);
            if ((current & SettledValid) != 0 && (short)(seq - (ushort)current) <= 0)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _settledSeq, stamped, current) == current)
            {
                return;
            }
        }
    }

    /// <summary>Tick side: takes the highest seq settled outside any record, once the ring has been drained past the point it was settled at.</summary>
    /// <param name="drainedPosition">The ring's <see cref="IngressRing.ConsumerPosition"/> after this tick's ring drain.</param>
    /// <param name="seq">The sequence number.</param>
    /// <returns><see langword="false"/> when none was, or it waits for the next tick.</returns>
    public bool TryTakeSettledSeq(long drainedPosition, out ushort seq)
    {
        // One acquire load in the common case, where nothing was settled off the ring.
        var current = Volatile.Read(ref _settledSeq);
        seq = (ushort)current;
        if ((current & SettledValid) == 0 || (current >> SettledStampShift) > drainedPosition)
        {
            return false;
        }

        // A transport raising it in between makes the exchange fail; the newer value is taken at a coming drain.
        return Interlocked.CompareExchange(ref _settledSeq, 0, current) == current;
    }

    /// <summary>The widest a PAUSED run may span, in seqs: a run reaching it is closed, so its range stays well inside RFC 1982's half-space.</summary>
    /// <remarks>The client contract keeps a session's unsettled window below 2¹⁴ (every SDK refuses locally there); the server does not depend on it.</remarks>
    internal const int MaxPausedRunSpan = 1 << 14;

    /// <summary>
    /// Closed runs waiting for a drain (review 2): a run closed while untaken — at <see cref="MaxPausedRunSpan"/>, or by a framed Reject command — moves
    /// here, so the next refusal starts a new run instead of falling back to per-command ACKs. Past it, the per-command path takes over.
    /// </summary>
    internal const int ReadyRunCapacity = 4;

    private const long RunValid = 1L << 32;
    private const long RunClosed = 1L << 33;
    private const long RunHandoff = 1L << 34;
    private const long RunLastMask = 0xFFFF_0000L;
    private const long RunBoundsMask = 0xFFFF_FFFFL;

    // The PAUSED run (design/Runtime/17 § 6.4, policy C): the WhileHeld(Reject) commands one hold refused, as first | last << 16 | RunValid [| RunClosed]
    // [| RunHandoff], 0 for none. Changed by the transport thread (start, extend, close, hand off) and the drain (take). _pausedRunStamp is the ring
    // position as `last` was added, written BEFORE the store that publishes it: a drain that reads the run then the stamp sees a stamp at least as new as
    // its `last`, so its wait is only ever conservative. RunHandoff marks a closed run the transport has claimed to move into the ready queue: the drain
    // never takes it, and only the transport leaves that state, with one release store of the next run.
    private long _pausedRun;
    private long _pausedRunStamp;

    // The ready-run queue: closed runs, oldest first, as (first | last << 16, stamp) pairs. SPSC: the transport writes an entry then releases _readyHead;
    // the drain acquires _readyHead, reads, then releases _readyTail.
    private readonly long[] _readyRuns = new long[2 * ReadyRunCapacity];
    private int _readyHead;
    private int _readyTail;

    // Tick-owned: a run the drain took but whose ACK pair the shared log had no room for; delivered first at the next drain.
    private long _deferredRun;

    /// <summary>
    /// Transport side: adds a PAUSED refusal to the session's run — starting one, or extending the open one to <paramref name="seq"/>. Never the ring, never
    /// the side store: a hold costs the session one run per drain, plus one per run closed before a drain took it (up to <see cref="ReadyRunCapacity"/>).
    /// </summary>
    /// <param name="seq">The refused command's sequence number.</param>
    /// <returns>
    /// <see langword="false"/> when the run is closed, not yet taken and the ready queue is full — the caller must acknowledge this refusal on its own.
    /// </returns>
    public bool ExtendPausedRun(ushort seq)
    {
        var stamp = ProducerStamp;
        while (true)
        {
            var current = Volatile.Read(ref _pausedRun);
            long next;
            if ((current & RunValid) == 0)
            {
                next = RunValid | ((long)seq << 16) | seq;
            }
            else
            {
                var first = (ushort)current;

                // Closed (a framed Reject command, or a queue that was full), too wide, or older than its first (which also wraps past the bound): the run
                // ends here. Handed to the ready queue when it has room, and this refusal starts the next run; otherwise answered on its own.
                if ((current & RunClosed) != 0 || (ushort)(seq - first) >= MaxPausedRunSpan)
                {
                    var handed = TryHandOffPausedRun(current, RunValid | ((long)seq << 16) | seq, stamp);
                    if (handed == HandOff.Done)
                    {
                        return true;
                    }

                    if (handed == HandOff.Changed)
                    {
                        continue;
                    }

                    if ((current & RunClosed) != 0 || Interlocked.CompareExchange(ref _pausedRun, current | RunClosed, current) == current)
                    {
                        return false;
                    }

                    continue;
                }

                if ((short)(seq - (ushort)(current >> 16)) <= 0)
                {
                    // Already inside [first, last]: the run's meaning covers it.
                    return true;
                }

                next = (current & ~RunLastMask) | ((long)seq << 16);
            }

            Volatile.Write(ref _pausedRunStamp, stamp);
            if (Interlocked.CompareExchange(ref _pausedRun, next, current) == current)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Transport side: closes the open run, if any — a WhileHeld(Reject) command is being framed, so it will be applied, and no later refusal may extend a
    /// run across it. The closed run moves to the ready queue when it has room, so a hold after this one starts a run of its own.
    /// </summary>
    public void ClosePausedRun()
    {
        while (true)
        {
            var current = Volatile.Read(ref _pausedRun);
            if ((current & RunValid) == 0 || (current & RunClosed) != 0)
            {
                return;
            }

            var handed = TryHandOffPausedRun(current, 0, 0);
            if (handed == HandOff.Done
                || (handed == HandOff.QueueFull && Interlocked.CompareExchange(ref _pausedRun, current | RunClosed, current) == current))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Transport side: moves the untaken run <paramref name="current"/> into the ready queue and installs <paramref name="next"/> (0 for none). The run is
    /// first claimed with a CAS to <see cref="RunHandoff"/>, so a drain cannot take it as well; the entry is published before the next run, so a drain that
    /// sees the next run sees the closed one queued ahead of it.
    /// </summary>
    /// <returns>Done; QueueFull; or Changed — the drain took the run or it changed first, and the caller re-reads.</returns>
    private HandOff TryHandOffPausedRun(long current, long next, long nextStamp)
    {
        var head = _readyHead;
        if (unchecked(head - Volatile.Read(ref _readyTail)) >= ReadyRunCapacity)
        {
            return HandOff.QueueFull;
        }

        if (Interlocked.CompareExchange(ref _pausedRun, current | RunClosed | RunHandoff, current) != current)
        {
            return HandOff.Changed;
        }

        var at = 2 * (int)((uint)head % ReadyRunCapacity);
        _readyRuns[at] = current & RunBoundsMask;
        _readyRuns[at + 1] = Volatile.Read(ref _pausedRunStamp);
        Volatile.Write(ref _readyHead, unchecked(head + 1));

        if (next != 0)
        {
            Volatile.Write(ref _pausedRunStamp, nextStamp);
        }

        // Release: the queued entry, and the next run's stamp, are visible before the register leaves the hand-off state.
        Volatile.Write(ref _pausedRun, next);
        return HandOff.Done;
    }

    private enum HandOff
    {
        Done,
        QueueFull,
        Changed,
    }

    /// <summary>
    /// Tick side: the run register, read once BEFORE the ready queue, so a run installed after a hand-off is never taken ahead of the one queued.
    /// </summary>
    public long ReadPausedRun() => Volatile.Read(ref _pausedRun);

    /// <summary>Tick side: the oldest ready run, once the ring has been drained past its stamp. Taken with <see cref="TakeReadyRun"/>.</summary>
    public bool TryPeekReadyRun(long drainedPosition, out ushort first, out ushort last)
    {
        first = last = 0;
        var tail = _readyTail;
        if (tail == Volatile.Read(ref _readyHead))
        {
            return false;
        }

        var at = 2 * (int)((uint)tail % ReadyRunCapacity);
        if (_readyRuns[at + 1] > drainedPosition)
        {
            return false;
        }

        first = (ushort)_readyRuns[at];
        last = (ushort)(_readyRuns[at] >> 16);
        return true;
    }

    /// <summary>Tick side: removes the run <see cref="TryPeekReadyRun"/> returned.</summary>
    public void TakeReadyRun() => Volatile.Write(ref _readyTail, unchecked(_readyTail + 1));

    /// <summary>Tick side: takes the PAUSED run, once the ring has been drained past the point its last refusal was added at.</summary>
    /// <param name="drainedPosition">The ring's <see cref="IngressRing.ConsumerPosition"/> after this tick's ring drain.</param>
    /// <param name="first">The run's first refused seq.</param>
    /// <param name="last">Its last.</param>
    /// <returns><see langword="false"/> when there is none, or it waits for the next tick.</returns>
    public bool TryTakePausedRun(long drainedPosition, out ushort first, out ushort last)
        => TryTakePausedRun(ReadPausedRun(), drainedPosition, out first, out last);

    /// <summary>
    /// Tick side: takes the run read as <paramref name="snapshot"/>, if the register still holds it and the ring has been drained past its stamp.
    /// </summary>
    public bool TryTakePausedRun(long snapshot, long drainedPosition, out ushort first, out ushort last)
    {
        first = (ushort)snapshot;
        last = (ushort)(snapshot >> 16);
        if ((snapshot & RunValid) == 0 || (snapshot & RunHandoff) != 0 || Volatile.Read(ref _pausedRunStamp) > drainedPosition)
        {
            return false;
        }

        // A transport extending or handing it off in between makes the exchange fail; it is taken at a coming drain.
        return Interlocked.CompareExchange(ref _pausedRun, 0, snapshot) == snapshot;
    }

    /// <summary>Tick side: keeps a taken run whose ACK pair did not fit the log, for the next drain.</summary>
    public void DeferPausedRun(ushort first, ushort last) => _deferredRun = RunValid | ((long)last << 16) | first;

    /// <summary>Tick side: the run deferred by <see cref="DeferPausedRun"/>, if any.</summary>
    public bool TryGetDeferredRun(out ushort first, out ushort last)
    {
        first = (ushort)_deferredRun;
        last = (ushort)(_deferredRun >> 16);
        return (_deferredRun & RunValid) != 0;
    }

    /// <summary>Tick side: forgets the deferred run once delivered.</summary>
    public void ClearDeferredRun() => _deferredRun = 0;

    /// <summary>
    /// Tick side: the first seq of the oldest run not yet delivered — the deferred run, else the ready queue's head (stamp or not), else the run in the
    /// register — which <c>lastSeq</c> must not reach (review 3).
    /// </summary>
    /// <param name="first">That run's first refused seq.</param>
    /// <returns><see langword="false"/> when every run was delivered.</returns>
    public bool TryGetOldestUndeliveredRun(out ushort first)
    {
        if (TryGetDeferredRun(out first, out _) || TryPeekReadyRun(long.MaxValue, out first, out _))
        {
            return true;
        }

        var current = ReadPausedRun();
        first = (ushort)current;
        return (current & RunValid) != 0;
    }

    /// <summary>The session's footprint, once it has sent a valid one. Tick owned.</summary>
    public ClientRegionCommand Region;

    /// <summary>Whether <see cref="Region"/> holds anything. Tick owned.</summary>
    public bool HasRegion;

    /// <summary>The highest sequence drained into a tick, as <c>SELF.lastSeq</c> reports it. Tick owned.</summary>
    public ushort LastSeq;

    /// <summary>Whether <see cref="LastSeq"/> means anything yet. Tick owned.</summary>
    public bool HasLastSeq;

    /// <summary>
    /// The highest seq drained that <see cref="LastSeq"/> was capped below, while an undelivered PAUSED run held it back (review 3); raised again by every
    /// drain until the run is delivered. Tick owned.
    /// </summary>
    public ushort HeldBackSeq;

    /// <summary>Whether <see cref="HeldBackSeq"/> holds a seq. Tick owned.</summary>
    public bool HasHeldBackSeq;

    /// <summary>Commands drained into a tick for this session. Tick owned.</summary>
    public long DrainedCommands;

    /// <summary>
    /// Takes one token from a command type's bucket, refilling it from the clock first.
    /// </summary>
    /// <param name="typeIndex">The command type's wire index.</param>
    /// <param name="perSecond">The sustained rate; zero or less means the type is not rate limited.</param>
    /// <param name="burst">The bucket's depth.</param>
    /// <param name="now">The current <see cref="Stopwatch"/> timestamp.</param>
    /// <returns><see langword="false"/> when the client is past its rate for this type.</returns>
    /// <remarks>
    /// On the transport thread, before the ring, so a client flooding one command type costs the tick nothing at all (01-model § 7). The bucket starts FULL:
    /// a client's first batch after connecting is within its burst by definition, and starting it empty would throttle the handshake's own first intent.
    /// Each type's bucket is filled to its OWN depth on that type's first command: priming every bucket with the first command's depth gave a 20-deep
    /// type the 4 tokens of a 4-deep one sent before it, and refused its 5th command of a quick burst.
    /// </remarks>
    public bool TryTakeToken(int typeIndex, int perSecond, int burst, long now)
    {
        if (perSecond <= 0)
        {
            return true;
        }

        var depth = Math.Max(burst, perSecond);
        if (!BucketPrimed[typeIndex])
        {
            Tokens[typeIndex] = depth;
            BucketStamp[typeIndex] = now;
            BucketPrimed[typeIndex] = true;
        }

        var elapsed = (now - BucketStamp[typeIndex]) / (double)Stopwatch.Frequency;
        BucketStamp[typeIndex] = now;
        var tokens = Math.Min(depth, Tokens[typeIndex] + (elapsed * perSecond));
        if (tokens < 1d)
        {
            Tokens[typeIndex] = tokens;
            return false;
        }

        Tokens[typeIndex] = tokens - 1d;
        return true;
    }
}

/// <summary>
/// The engine's inbound half: a transport thread's <c>COMMANDS</c> message becomes framed records in that session's ring, and the Engine-Pre drain turns them
/// into the tick's typed buffers.
/// </summary>
/// <remarks>
/// <para>
/// <b>Where the two threads meet is the ring and nowhere else.</b> The transport side validates, decodes, rate-limits and frames; the tick side drains,
/// coalesces and indexes. The ring is the whole interface between them (archive/Subscriptions/foundation/05), which is why neither side takes a lock on
/// the hot path and why a late tick can never make a network thread wait.
/// </para>
/// <para>
/// <b>Records carry a small header of their own inside the ring's framing</b> — <c>u16 wireIdx | u16 seq | u32 clientTick</c>, then the decoded command. The
/// ring frames the length; this frames the meaning. A <see cref="AckRecordMarker"/> in place of a wire index is how the transport side hands a rejection it
/// decided by itself (a rate limit) to the tick, over the same SPSC channel rather than over a second one that would need its own synchronization.
/// </para>
/// </remarks>
internal sealed class SubscriptionsIngress : IDisposable
{
    /// <summary>A record whose wire index is this one is not a command but a rejection the transport side decided.</summary>
    internal const ushort AckRecordMarker = 0xFFFF;

    /// <summary>
    /// Set in a ring record's type index: the command carries a realm-framed field (12-realms § 2.5), which the drain refuses when the session left the
    /// realm it was built in between the transport's decode and the drain. Command wire indices stay below it (checked at Start).
    /// </summary>
    internal const ushort FramedRecordFlag = 0x8000;

    /// <summary>
    /// The transport-side refusals (rate, role, budget, pre-check, region) one session may place in a tick's shared acknowledgement log. The log is sized
    /// to hold this many for every session (<see cref="CommandTypeBuffers.AckCapacity"/>), so no session's refusals can crowd out another's. An honest client
    /// is refused a handful of commands a tick at most; past this share the rest settle through <c>lastSeq</c> and are counted.
    /// </summary>
    internal const int RefusalAcksPerTick = 8;

    // Written by the runtime (tick control), read by transport threads: a number published with one release store, never session state (SUB-05).
    private bool _held;

    /// <summary>
    /// Whether the engine is held: a command declared <see cref="CommandWhileHeld.Reject"/> is then refused on arrival with a
    /// <see cref="AckReasons.Paused"/> <c>ACK</c>. Set by the runtime as it holds and releases the tick loop; read by transport threads.
    /// </summary>
    internal bool Held
    {
        get => Volatile.Read(ref _held);
        set => Volatile.Write(ref _held, value);
    }

    /// <summary>
    /// The per-archetype replication states, for diagnostics only. Set by the runtime once both exist, so <see cref="SubscriptionsCommands"/> can report
    /// projection and migration counts without the application reaching into an internal type. Nothing on the tick path reads it.
    /// </summary>
    internal ArchetypeReplicationState[] ReplicationStates;

    /// <summary>The frame assembler, for diagnostics only. Set by the runtime once both exist; nothing on the tick path reads it.</summary>
    internal FrameAssembler Frames;

    /// <summary>The explicit group sets' requests (14 § 4), which a drained <c>SubscribeRequest</c> goes to; null when no set is explicit.</summary>
    internal GroupRequests GroupRequests;

    /// <summary>The engine's realms, which <see cref="SubscriptionsCommands.Place(SessionId, RealmId, Vector3D)"/> checks a realm against; set at Start.</summary>
    internal RealmTable Realms;

    /// <summary>The compiled profiles, whose anchors decide who may move a session between realms; set at Start.</summary>
    internal SubscriptionProfiles Profiles;

    /// <summary>The engine is configured for more than one realm: a session is then in no realm until placed, entered or anchored (12-realms § 1.2).</summary>
    internal bool MultiRealm;

    /// <summary>Bytes of a ring record before the command itself.</summary>
    internal const int RecordHeaderBytes = 8;

    /// <summary>How many drain passes one session may cost in one tick. A bound, so a producer racing the drain cannot hold a worker indefinitely.</summary>
    private const int MaxDrainPassesPerTick = 64;

    private readonly SessionTable _sessions;
    private readonly SubscriptionsRegistry _registry;
    private readonly IngressRingPool _pool;
    private readonly SendPump _sendPump;

    /// <summary>The runtime's send pump, for its telemetry.</summary>
    internal SendPump SendPump => _sendPump;
    private readonly Lock _rowLock = new();

    private readonly SessionIngress[] _rows;

    // The transport threads inside OnCommands / RefuseCommands, which write into ring memory the pool frees after this object is disposed (#1508, SUB-38).
    // Dispose latches it and waits for them, so the pool's slabs are never freed under a record a transport thread is still framing.
    private CallerGate _transportCalls;
    private readonly List<IngressRingLease> _abandoned = [];
    private readonly List<int> _closing = [];

    private SessionId[] _tickSessions = [];
    private byte[][] _scratch = [];
    private int _tickSessionCount;
    private long _refusedRings;
    private long _drainFaults;
    private long _offTickFaults;

    /// <summary>Creates the ingress path for a started runtime.</summary>
    /// <param name="sessions">The session table.</param>
    /// <param name="registry">The frozen declarations, for the profiles a region is clamped by.</param>
    /// <param name="commands">The bound command types.</param>
    /// <param name="buffers">This tick's typed buffers.</param>
    /// <param name="pool">Where a session's ring comes from.</param>
    /// <param name="maxSessions">The session table's width.</param>
    /// <param name="sendPump">
    /// The send side, so a close the tick performs reaches the client as a <c>KICK</c>. <see langword="null"/> in fixtures that exercise the drain alone,
    /// where a close has no socket behind it.
    /// </param>
    public SubscriptionsIngress(SessionTable sessions, SubscriptionsRegistry registry, CommandRegistry commands, CommandTypeBuffers buffers,
        IngressRingPool pool, int maxSessions, SendPump sendPump = null)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(buffers);
        ArgumentNullException.ThrowIfNull(pool);

        _sessions = sessions;
        _registry = registry;
        _pool = pool;
        _sendPump = sendPump;
        _realmViews = new SessionRealmView[Math.Max(1, maxSessions)];
        _rows = new SessionIngress[maxSessions];
        Commands = commands;
        Buffers = buffers;
        NetIds = new NetIdEntityIndex();

        // One segment per slot, sized when the runtime starts. It is created here rather than by the runtime because its lifetime is the ingress's: a
        // request is made by an application system during a tick and applied by the next tick's prologue, which is the same span this object is alive for.
        Requests = new SessionRequestLog(1);
    }

    /// <summary>The bound command types.</summary>
    public CommandRegistry Commands { get; }

    /// <summary>
    /// The served realm's frame: a command's realm-framed field is decoded over it at <see cref="RealmFrame.CommandPositionBits"/>. Realm 0's, fixed for the
    /// runtime's life until sessions are placed in realms (R4.3), which is what lets the transport decode it without reading the session's realm (SUB-05).
    /// </summary>
    public RealmFrame Realm { get; set; }

    /// <summary>This tick's typed buffers.</summary>
    public CommandTypeBuffers Buffers { get; }

    /// <summary>Which entity each network identity names, so a command's <c>entityRef</c> can be resolved.</summary>
    public NetIdEntityIndex NetIds { get; }

    /// <summary>
    /// What application systems ask of a session — its profile, its observers, the entity it controls — staged per worker and applied by the next tick.
    /// </summary>
    /// <remarks>
    /// <b>Why it is staged and not applied where it is asked.</b> A system runs on a worker, and a session row belongs to the tick (SUB-05). Writing the row
    /// from a system would put a second writer on it; recording the intent costs a bounded append and lets one thread apply the batch at a point where nothing
    /// else is reading. It is also what makes "bind the profile in the Opened handler" work: the handler runs during the tick, the binding takes effect at the
    /// start of the next one, before interest is gathered.
    /// </remarks>
    public SessionRequestLog Requests { get; }

    /// <summary>The session table, so the public surface can check an identity before answering about it.</summary>
    public SessionTable Sessions => _sessions;

    /// <summary>Sessions whose ring could not be leased. Each one is a client whose commands were dropped before the ring.</summary>
    public long RefusedRingCount => Interlocked.Read(ref _refusedRings);

    /// <summary>Drains that threw. A non-zero value is a defect: the drain runs on an engine track whose failure is terminal, so it never propagates.</summary>
    public long DrainFaults => Interlocked.Read(ref _drainFaults);

    /// <summary>Off-tick handlers that threw: each one answered <c>REJECTED</c>, its connection kept. A non-zero value is an application defect.</summary>
    public long OffTickFaults => Interlocked.Read(ref _offTickFaults);

    /// <summary>The last exception an off-tick handler threw, kept so a test or an operator can see what it was.</summary>
    public Exception LastOffTickFault { get; private set; }

    /// <summary>Records an off-tick handler's fault. Transport side.</summary>
    /// <param name="fault">What it threw.</param>
    internal void NoteOffTickFault(Exception fault)
    {
        Interlocked.Increment(ref _offTickFaults);
        LastOffTickFault = fault;
    }

    /// <summary>The last exception a drain swallowed, kept so a test or an operator can see what it was.</summary>
    public Exception LastDrainFault { get; private set; }

    /// <summary>Sessions the current tick drains, snapshotted before the chunks run.</summary>
    public int TickSessionCount => _tickSessionCount;

    /// <summary>A session's ingress row, or <see langword="null"/> when it has never sent a command.</summary>
    /// <param name="session">The identity.</param>
    /// <returns>The row.</returns>
    public SessionIngress RowOf(SessionId session)
    {
        if (!session.IsValid || session.Slot >= _rows.Length)
        {
            return null;
        }

        var row = Volatile.Read(ref _rows[session.Slot]);
        return row != null && row.Session == session ? row : null;
    }

    // ── the transport side ──────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The frame a <c>COMMANDS</c> message's realm-framed fields are decoded over (12-realms § 2.5): the realm the client held at the batch's
    /// <c>clientTick</c> — the committed one, or the one before when the batch predates the switch (<paramref name="stale"/>). One realm: its frame.
    /// </summary>
    /// <param name="session">The session, whose realm view is read.</param>
    /// <param name="message">The message, type byte included.</param>
    /// <param name="stale">The batch was built in a realm the session has since left.</param>
    private RealmFrame CommandFrame(SessionId session, ReadOnlySpan<byte> message, out bool stale)
    {
        stale = false;
        if (!MultiRealm)
        {
            return Realm;
        }

        var view = RealmViewOf(session);
        if (view == null)
        {
            return null;
        }

        // u8 type | u32 clientTick: a message too short for it is refused by the decode itself.
        if (message.Length < 5 || BinaryPrimitives.ReadUInt32LittleEndian(message[1..]) >= view.SwitchTick)
        {
            return view.Frame;
        }

        // Decoded over the old realm's frame when there was one: its positioned commands are refused either way, and a batch from before any realm must
        // not close the session for a frame it could not have had.
        stale = view.Committed != view.Previous;
        return view.PreviousFrame ?? view.Frame;
    }

    /// <summary>
    /// Validates a whole <c>COMMANDS</c> message and frames each command it carries into the session's ring.
    /// </summary>
    /// <param name="session">Whose commands they are.</param>
    /// <param name="message">The message, type byte included. Borrowed; everything kept is copied.</param>
    /// <exception cref="WireFormatException">The message is malformed. Nothing was framed — the caller turns it into a close.</exception>
    /// <remarks>
    /// <b>Whole-message validation is <see cref="CommandsMessage.Read"/>'s, not a second parser's</b> (03 § 8, § 10): it decodes once into its own checking
    /// sink and only then into this one, so a malformed tail can never deliver the valid commands in front of it. The role check, the token bucket and the
    /// declaration's pre-check run here, per command, because they are policy rather than framing and because running them on the tick would be paying for
    /// traffic that was never going to be applied.
    /// </remarks>
    public void OnCommands(SessionId session, ReadOnlySpan<byte> message)
    {
        if (!_transportCalls.TryEnter())
        {
            // Disposed: the rings are going or gone, and the link is being closed. Nothing is framed and nothing is validated — there is no session left to
            // close for a malformed message.
            return;
        }

        try
        {
            OnCommandsInside(session, message);
        }
        finally
        {
            _transportCalls.Exit();
        }
    }

    /// <summary>Tests only: runs on the transport thread inside <see cref="OnCommands"/>, holding the session's ring, before the message is decoded.</summary>
    internal Action InsideCommandsForTest { get; set; }

    private void OnCommandsInside(SessionId session, ReadOnlySpan<byte> message)
    {
        var row = RowFor(session);
        if (row == null)
        {
            // No ring to frame into (the pool is exhausted, or the session is going away) — but a malformed message is still malformed: validated, so it
            // still closes with 1007.
            var validating = new RefusingSink(null);
            CommandsMessage.Read(message, Commands.Plan, ref validating, CommandFrame(session, message, out _));
            return;
        }

        InsideCommandsForTest?.Invoke();

        var role = SessionRole.Player;
        try
        {
            role = (SessionRole)_sessions.Row(session).Role;
        }
        catch (InvalidOperationException)
        {
            // The session went away between the connection's state check and here. Its ring is about to be reclaimed; dropping the batch is the whole answer.
            return;
        }

        // The decode buffers are the CALLER's stack, not the sink's: a ref struct cannot stackalloc in its own constructor (the frame is gone before it is
        // used), and a heap buffer per message is the allocation this whole path exists to avoid.
        Span<byte> payload = stackalloc byte[CommandRegistry.MaxPayloadBytes];
        Span<RegionVertex> vertices = stackalloc RegionVertex[BuiltInCommands.MaxRegionVertices];
        var frame = CommandFrame(session, message, out var stale);
        var sink = new IngressCommandSink(this, row, role, payload, vertices, frame, stale);
        CommandsMessage.Read(message, Commands.Plan, ref sink, frame);
        sink.Flush();
    }

    /// <summary>
    /// A whole <c>COMMANDS</c> message over its session's inbound budget: each command answered with a <c>RATE_LIMITED</c> <c>ACK</c>, none framed. Validated
    /// like any other — a malformed message throws <see cref="WireFormatException"/> here too — so it is decoded, twice (the validating pass, then this one):
    /// the budget bounds what reaches the tick, and the abuse rule is what bounds the decoding.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="message">The whole message.</param>
    /// <returns>The commands the message carried, each one a refusal for the abuse rule.</returns>
    public int RefuseCommands(SessionId session, ReadOnlySpan<byte> message)
    {
        if (!_transportCalls.TryEnter())
        {
            return 0;
        }

        try
        {
            var row = RowFor(session);
            var sink = new RefusingSink(row);
            CommandsMessage.Read(message, Commands.Plan, ref sink, CommandFrame(session, message, out _));
            if (row != null)
            {
                row.OverBudgetMessages++;
            }

            return sink.Count;
        }
        finally
        {
            _transportCalls.Exit();
        }
    }

    /// <summary>Answers every command of a refused message with a <c>RATE_LIMITED</c> <c>ACK</c>, counts them, and reads nothing else.</summary>
    private struct RefusingSink : ICommandSink
    {
        private readonly SessionIngress _row;

        public RefusingSink(SessionIngress row)
        {
            _row = row;
            Count = 0;
        }

        /// <summary>Commands seen.</summary>
        public int Count { get; private set; }

        public void Command(MessagePlan type, ushort seq, uint clientTick)
        {
            Count++;
            if (_row == null)
            {
                return;
            }

            Span<byte> reason = [AckReasons.RateLimited];
            Publish(_row, AckRecordMarker, seq, clientTick, reason);
        }

        public void Number(FieldPlan field, scoped ReadOnlySpan<double> components)
        {
        }

        public void Integer64(FieldPlan field, scoped ReadOnlySpan<ulong> components)
        {
        }

        public void Text(FieldPlan field, scoped ReadOnlySpan<byte> utf8)
        {
        }

        public void Bytes(FieldPlan field, scoped ReadOnlySpan<byte> bytes)
        {
        }

        public void List(FieldPlan field, int count, scoped ReadOnlySpan<double> components)
        {
        }
    }

    /// <summary>
    /// Hands one admitted command to the tick: a latest-wins type into its slot, where it replaces the session's previous one (D7); anything else into the
    /// session's ring.
    /// </summary>
    /// <param name="row">The session's row.</param>
    /// <param name="info">The command's type.</param>
    /// <param name="wireIdx">The command's wire index, with its realm-framing flag.</param>
    /// <param name="seq">The client's sequence number.</param>
    /// <param name="clientTick">The client's tick.</param>
    /// <param name="payload">The decoded command.</param>
    internal static void Frame(SessionIngress row, CommandTypeInfo info, ushort wireIdx, ushort seq, uint clientTick, scoped ReadOnlySpan<byte> payload)
    {
        var slots = row.Slots;
        if ((uint)info.LatestSlot >= (uint)slots.Length)
        {
            Publish(row, wireIdx, seq, clientTick, payload);
            return;
        }

        // Read before the write publishes the record, as in Publish.
        var receivedAt = TelemetryConfig.ProfilerCorrelationActive ? Stopwatch.GetTimestamp() : 0L;
        var replaced = slots[info.LatestSlot].Write(wireIdx, seq, clientTick, payload, row.Ring?.ProducerPosition ?? 0, out var replacedSeq);
        TyphonEvent.EmitIngressReceived(receivedAt, row.Session.Value, seq, (ushort)(wireIdx & ~FramedRecordFlag), payload.Length);
        if (replaced)
        {
            // The newer one took its place before any drain read it: its trace ends here (#1517), and lastSeq settles it with the newer one.
            TyphonEvent.EmitIngressDropped(row.Session.Value, replacedSeq, IngressDropReason.Coalesced);
        }
    }

    /// <summary>Frames one decoded command into the session's ring.</summary>
    /// <param name="row">The session's row.</param>
    /// <param name="wireIdx">The command's wire index, or <see cref="AckRecordMarker"/> for a rejection.</param>
    /// <param name="seq">The client's sequence number.</param>
    /// <param name="clientTick">The client's tick.</param>
    /// <param name="payload">The decoded command.</param>
    /// <remarks>
    /// <b>A record the ring has no room for is answered, never silently dropped</b> (D7, DEC-9). An ACK is itself a ring record, so the refusal goes to the
    /// row's side store instead — <c>RATE_LIMITED</c> for a command, the refusal's own reason for an ACK — which the drain folds in under the session's
    /// <see cref="RefusalAcksPerTick"/> share; past the store, the seq settles through <c>lastSeq</c> and is counted (SUB-27).
    /// </remarks>
    internal static void Publish(SessionIngress row, ushort wireIdx, ushort seq, uint clientTick, scoped ReadOnlySpan<byte> payload)
    {
        Span<byte> record = stackalloc byte[RecordHeaderBytes + CommandRegistry.MaxPayloadBytes];
        BinaryPrimitives.WriteUInt16LittleEndian(record, wireIdx);
        BinaryPrimitives.WriteUInt16LittleEndian(record[2..], seq);
        BinaryPrimitives.WriteUInt32LittleEndian(record[4..], clientTick);
        payload.CopyTo(record[RecordHeaderBytes..]);

        // Read before the write publishes the record: once it is in the ring the drain may admit it, and its Admitted must not precede this Received.
        var receivedAt = TelemetryConfig.ProfilerCorrelationActive ? Stopwatch.GetTimestamp() : 0L;
        if (!row.Ring.TryWrite(record[..(RecordHeaderBytes + payload.Length)]))
        {
            // Never a throw and never a wait: the producer is a network thread, and the drop counter is the session's own backpressure signal (EQ-03's shape).
            if (wireIdx != AckRecordMarker)
            {
                row.DroppedCommands++;
                row.StoreAck(seq, AckReasons.RateLimited);
                TyphonEvent.EmitIngressDropped(row.Session.Value, seq, IngressDropReason.RingFull);
            }
            else
            {
                // A refusal, not a drop: its command was refused for its own reason, which its ACK keeps, and its trace says (#1517).
                var reason = payload.Length > 0 ? payload[0] : AckReasons.Rejected;
                row.OverflowedRefusals++;
                row.StoreAck(seq, reason);
                TyphonEvent.EmitIngressDropped(row.Session.Value, seq, DropReasonOf(reason));
            }
        }
        else if (wireIdx != AckRecordMarker)
        {
            // The wire index without its realm-framing bit, as the drain's Admitted records it.
            TyphonEvent.EmitIngressReceived(receivedAt, row.Session.Value, seq, (ushort)(wireIdx & ~FramedRecordFlag), payload.Length);
        }
        else
        {
            TyphonEvent.EmitIngressDropped(row.Session.Value, seq, DropReasonOf(payload.Length > 0 ? payload[0] : AckReasons.Rejected));
        }
    }

    /// <summary>The profiler's drop reason for a refusal the transport acknowledged with <paramref name="ackReason"/> (#1517).</summary>
    private static IngressDropReason DropReasonOf(byte ackReason) => ackReason switch
    {
        AckReasons.RateLimited => IngressDropReason.RateLimited,
        AckReasons.RealmChanged => IngressDropReason.RealmChanged,
        _ => IngressDropReason.Rejected,
    };

    /// <summary>Takes or creates the ingress row of a session that is sending commands. Callable from a transport thread.</summary>
    private SessionIngress RowFor(SessionId session)
    {
        if (!session.IsValid || session.Slot >= _rows.Length)
        {
            return null;
        }

        var existing = Volatile.Read(ref _rows[session.Slot]);
        if (existing != null && existing.Session == session)
        {
            return existing;
        }

        lock (_rowLock)
        {
            existing = _rows[session.Slot];
            if (existing != null && existing.Session == session)
            {
                return existing;
            }

            if (existing != null)
            {
                // A recycled slot. The previous tenant's ring is NOT returned here: a drain chunk may be reading it this very instant, and the pool's Release
                // resets the cursors. It is handed to the tick, which returns it at the next BeginTick, where no chunk is running.
                _abandoned.Add(existing.Lease);
                Volatile.Write(ref _rows[session.Slot], null);
            }

            if (!_pool.TryAcquire(out var lease))
            {
                Interlocked.Increment(ref _refusedRings);
                return null;
            }

            var row = new SessionIngress(session, lease, Commands.WireIdxCount, Commands);

            // Release: the row's fields are written above and must be visible to a drain that sees the reference.
            Volatile.Write(ref _rows[session.Slot], row);
            return row;
        }
    }

    // ── the tick side ───────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Advances the session table, resets the tick's buffers and plans the drain. Runs single-threaded, before any chunk.
    /// </summary>
    /// <param name="ctx">The tick's replication context, whose session count this sets.</param>
    /// <returns>How many chunks the drain should dispatch.</returns>
    public int BeginTick(SubscriptionsContext ctx)
    {
        ReturnRetiredRings();

        // Closes a transport thread asked for become real closes, then this tick's lifecycle batch is published — both before any application system runs,
        // which is what lets an app react to an Opened or a Closed with an ordinary transaction in the same tick (archive/Subscriptions/foundation/05 § 4.2).
        _sessions.ApplyPendingCloses();

        // What last tick's systems asked for, applied before the table publishes this tick's open set — so a profile bound in an Opened handler is in force
        // for the first frame that can see the session, rather than one tick later.
        Requests.Apply(_sessions);

        _sessions.BeginTick();

        foreach (ref readonly var e in _sessions.Events)
        {
            if (e.Kind == SessionEventKind.Closed)
            {
                _closing.Add(e.Session.Slot);

                // The client is told here, once, for every reason a session ends — silence, a skip run, an unpublished tick, the application's Kick verb. The
                // table's close marks the row and queues this event and does nothing else; without this line the socket stays open and no code ever arrives,
                // which is the one failure a client cannot recover from because nothing tells it to reconnect. A close the client itself started has already
                // unbound its link, and the pump answers false for it rather than sending a second goodbye.
                _sendPump?.RequestKick(e.Session, e.CloseCode, _sessions.CloseDetail(e.Session));
            }
        }

        ctx.SessionCount = _sessions.OpenCount;

        var workers = Math.Max(1, ctx.WorkerCount);
        EnsureScratch(workers);

        _tickSessionCount = 0;
        foreach (var session in _sessions)
        {
            if (_tickSessionCount == _tickSessions.Length)
            {
                Array.Resize(ref _tickSessions, Math.Max(16, _tickSessions.Length * 2));
            }

            _tickSessions[_tickSessionCount++] = session;
        }

        Buffers.BeginTick(ctx.TickNumber, workers);
        return Math.Min(workers, _tickSessionCount);
    }

    /// <summary>Drains the sessions this chunk owns.</summary>
    /// <param name="chunkIndex">The chunk.</param>
    /// <param name="chunkCount">How many chunks the drain dispatched.</param>
    /// <remarks>
    /// Sessions are partitioned by index, so each is touched by exactly one worker and its records stay in that worker's segment in arrival order — which is
    /// where per-session order comes from (SUB-08). Ordering between sessions is not defined, and nothing needs it.
    /// </remarks>
    public void DrainChunk(int chunkIndex, int chunkCount)
    {
        var count = _tickSessionCount;
        if (chunkCount <= 0 || (uint)chunkIndex >= (uint)_scratch.Length)
        {
            // Unreachable through the exec system, which dispatches exactly what BeginTick planned. Answered rather than asserted because the caller is an
            // engine track whose failure is terminal, and a bounds check is cheaper than the outcome of being wrong about that.
            NoteFault(new ArgumentOutOfRangeException(nameof(chunkIndex), chunkIndex, $"chunk {chunkIndex} of {chunkCount} has no drain scratch"));
            return;
        }

        var start = (int)((long)chunkIndex * count / chunkCount);
        var end = (int)((long)(chunkIndex + 1) * count / chunkCount);

        for (var i = start; i < end; i++)
        {
            var session = _tickSessions[i];
            var row = RowOf(session);
            if (row == null)
            {
                continue;
            }

            try
            {
                DrainSession(row, chunkIndex);
            }
            catch (Exception e)
            {
                // The drain is on Engine-Pre, whose failure IS terminal for the engine. A command that cannot be decoded must cost that client its command,
                // never the database, so the fault is counted and kept rather than propagated.
                NoteFault(e);
            }
        }
    }

    /// <summary>Records a fault the drain swallowed. A non-zero count is a defect; propagating it would be a worse one.</summary>
    /// <param name="fault">What went wrong.</param>
    internal void NoteFault(Exception fault)
    {
        Interlocked.Increment(ref _drainFaults);
        LastDrainFault = fault;
    }

    private void DrainSession(SessionIngress row, int segment)
    {
        // Last tick's SubscribeRequests, now that last tick's session requests — a profile bound on Opened among them — are in force (14 § 4).
        GroupRequests?.DecideParked(row.Session, _sessions.ProfileName(row.Session));

        var startHasSeq = row.HasLastSeq;
        var startSeq = row.LastSeq;
        var scratch = _scratch[segment];
        for (var pass = 0; pass < MaxDrainPassesPerTick; pass++)
        {
            var written = row.Ring.Drain(scratch, out var records);
            if (records == 0)
            {
                break;
            }

            var framed = new ReadOnlySpan<byte>(scratch, 0, written);
            while (!framed.IsEmpty)
            {
                var record = IngressRing.ReadFramed(framed, out var consumed);
                framed = framed[consumed..];
                Apply(row, segment, record);
            }
        }

        // Then what the transport handed the tick OUTSIDE the ring (D7): refusals the ring had no room for, seqs settled with no record, and the newest
        // command of each latest-wins type. Each is stamped with the ring position the transport had reached, and taken only once the ring is drained that
        // far — so every ring record framed before it is in this tick too, and lastSeq, the highest seq drained, covers nothing still waiting anywhere. The
        // ring was acquired above, and every one of these was published before a ring record it precedes: having seen the record, the drain sees them.
        var drained = row.Ring.ConsumerPosition;

        DeliverPausedRuns(row, drained);

        while (row.TryTakeStoredAck(drained, out var storedSeq, out var storedReason))
        {
            AddRefusalAck(row, storedSeq, storedReason);
        }

        if (row.TryTakeSettledSeq(drained, out var settledSeq))
        {
            NoteSeq(row, settledSeq);
        }

        var slots = row.Slots;
        for (var i = 0; i < slots.Length; i++)
        {
            if (slots[i].TryTake(drained, out var latest))
            {
                Apply(row, segment, latest);
            }
        }

        CapLastSeqBelowUndeliveredRun(row, startHasSeq, startSeq);
    }

    /// <summary>
    /// Keeps <c>lastSeq</c> below the first seq of a PAUSED run this drain did not deliver — deferred by a full log, or waiting in the ready queue or the
    /// register (review 3): a queued command drained in the same tick would otherwise settle the run's seqs before their ACKs, which arrive later.
    /// </summary>
    /// <remarks>
    /// Safe: a drained record whose seq reaches the run's first was written after the run's first refusal, so every seq below it is drained or settled. Never
    /// below the <c>lastSeq</c> the drain started from, which a frame may already carry.
    /// </remarks>
    private static void CapLastSeqBelowUndeliveredRun(SessionIngress row, bool startHasSeq, ushort startSeq)
    {
        // What an earlier cap held back is still drained: raised again, then held back again only if a run still stands in front of it.
        if (row.HasHeldBackSeq)
        {
            NoteSeq(row, row.HeldBackSeq);
            row.HasHeldBackSeq = false;
        }

        if (!row.HasLastSeq || !row.TryGetOldestUndeliveredRun(out var first) || (short)(row.LastSeq - first) < 0)
        {
            return;
        }

        row.HeldBackSeq = row.LastSeq;
        row.HasHeldBackSeq = true;

        var capped = unchecked((ushort)(first - 1));
        if (startHasSeq && (short)(capped - startSeq) < 0)
        {
            capped = startSeq;
        }

        row.LastSeq = capped;
    }

    private void Apply(SessionIngress row, int segment, ReadOnlySpan<byte> record)
    {
        if (record.Length < RecordHeaderBytes)
        {
            return;
        }

        var wireIdx = BinaryPrimitives.ReadUInt16LittleEndian(record);
        var framed = wireIdx != AckRecordMarker && (wireIdx & FramedRecordFlag) != 0;
        if (wireIdx != AckRecordMarker)
        {
            wireIdx &= unchecked((ushort)~FramedRecordFlag);
        }

        var seq = BinaryPrimitives.ReadUInt16LittleEndian(record[2..]);
        var clientTick = BinaryPrimitives.ReadUInt32LittleEndian(record[4..]);
        var body = record[RecordHeaderBytes..];

        if (wireIdx == AckRecordMarker)
        {
            AddRefusalAck(row, seq, body.Length > 0 ? body[0] : AckReasons.Rejected);
            return;
        }

        var info = Commands.ByWireIdx(wireIdx);
        if (info == null)
        {
            TyphonEvent.EmitIngressDropped(row.Session.Value, seq, IngressDropReason.Malformed);
            return;
        }

        NoteSeq(row, seq);
        row.DrainedCommands++;

        // The realm the client held when it built the batch (12-realms § 2.5), from the frame stage's own record: tick side, like this drain.
        var built = RealmAt(row.Session, clientTick);
        if (info.IsSubscribeRequest)
        {
            // An explicit group set's request (14 § 4): parked for the next tick's drain, then validated, decided by the application and answered in
            // SOURCES — never a buffer, and an ACK only when it cannot be taken.
            if (GroupRequests != null && SubscribeRequestRecord.TryRead(body, out var requestId, out var set, out var key, out var op)
                && !GroupRequests.Park(row.Session, requestId, set, key, op))
            {
                // Its session is owed as many answers as it may be: refused like a request past the command's rate.
                Buffers.Acks.Add(row.Session, seq, AckReasons.RateLimited);
                TyphonEvent.EmitIngressDropped(row.Session.Value, seq, IngressDropReason.RateLimited);
            }

            return;
        }

        if (info.IsClientRegion)
        {
            // A region framed in a realm the session has since left names places that are no longer its own: dropped, as the transport would have.
            if (!MultiRealm || built == Frames?.StateOf(row.Session)?.CommittedRealm)
            {
                ApplyRegion(row, seq, body);
            }
            else
            {
                TyphonEvent.EmitIngressDropped(row.Session.Value, seq, IngressDropReason.RealmChanged);
            }

            return;
        }

        // A position built in a realm the session has left since the transport decoded it: refused, never delivered (SUB-30).
        if (MultiRealm && framed && built != Frames?.StateOf(row.Session)?.CommittedRealm)
        {
            Buffers.Acks.Add(row.Session, seq, AckReasons.RealmChanged);
            TyphonEvent.EmitIngressDropped(row.Session.Value, seq, IngressDropReason.RealmChanged);
            return;
        }

        var buffer = Buffers.ByWireIdx(wireIdx);
        if (buffer == null)
        {
            TyphonEvent.EmitIngressDropped(row.Session.Value, seq, IngressDropReason.Malformed);
            return;
        }

        TyphonEvent.EmitIngressAdmitted(row.Session.Value, seq, wireIdx, unchecked((uint)Buffers.Tick));
        buffer.Append(segment, row.Session, seq, clientTick, built < 0 ? RealmId.NoneValue : (ushort)built, body);
    }

    /// <summary>
    /// A hold's PAUSED refusals, as runs (design/Runtime/17 § 6.4): each (first, PAUSED), then (last, PAUSED_THROUGH) when it spans more than one seq —
    /// outside the session's share, in the frame whose lastSeq settles `last`. Oldest first: a run deferred by a full log, the ready queue's closed runs,
    /// then the open run. A pair is placed whole or not at all (<see cref="CommandAckLog.TryAddRun"/>); the first that does not fit stops the rest, which
    /// wait for the next drain.
    /// </summary>
    private void DeliverPausedRuns(SessionIngress row, long drained)
    {
        if (row.TryGetDeferredRun(out var first, out var last))
        {
            if (!Buffers.Acks.TryAddRun(row.Session, first, last))
            {
                return;
            }

            row.ClearDeferredRun();
            NoteSeq(row, last);
        }

        // Read BEFORE the ready queue: a run installed after a hand-off is published after the closed run it follows was queued.
        var snapshot = row.ReadPausedRun();
        while (row.TryPeekReadyRun(drained, out first, out last))
        {
            if (!Buffers.Acks.TryAddRun(row.Session, first, last))
            {
                return;
            }

            row.TakeReadyRun();
            NoteSeq(row, last);
        }

        if (row.TryTakePausedRun(snapshot, drained, out first, out last))
        {
            if (!Buffers.Acks.TryAddRun(row.Session, first, last))
            {
                // Taken from the transport but not placed: kept tick-side, delivered first next drain — never a torn pair.
                row.DeferPausedRun(first, last);
                return;
            }

            NoteSeq(row, last);
        }
    }

    /// <summary>
    /// Places a transport-side refusal — a ring record or a side-store entry — in the tick's shared log, within the session's share, and settles its seq.
    /// </summary>
    /// <remarks>
    /// Each session's share of the shared log (SUB-27): past it, the refusal settles through lastSeq alone and is counted, so a session flooding refusals —
    /// or a held engine's overflowing ring — cannot drop another session's acknowledgements.
    /// </remarks>
    private void AddRefusalAck(SessionIngress row, ushort seq, byte reason)
    {
        if (row.RefusalAckTick != Buffers.Tick)
        {
            row.RefusalAckTick = Buffers.Tick;
            row.RefusalAcksThisTick = 0;
        }

        if (row.RefusalAcksThisTick < RefusalAcksPerTick)
        {
            row.RefusalAcksThisTick++;
            Buffers.Acks.Add(row.Session, seq, reason);
        }
        else
        {
            row.RefusalAcksCapped++;
        }

        NoteSeq(row, seq);
    }

    // Per session slot: the session's realm as its client holds it, for the transport's command decode — written by the frame stage, read by transports.
    private SessionRealmView[] _realmViews;

    /// <summary>
    /// Publishes a session's realm view (<see cref="SessionRealmView"/>) — with a release store, before the frame that switches the client is published.
    /// Tick side.
    /// </summary>
    internal void PublishRealmView(SessionRealmView view)
    {
        var slot = view.Session.Slot;
        if (slot >= _realmViews.Length)
        {
            var grown = new SessionRealmView[Math.Max(slot + 1, Math.Max(16, _realmViews.Length * 2))];
            Array.Copy(_realmViews, grown, _realmViews.Length);
            Volatile.Write(ref _realmViews, grown);
        }

        Volatile.Write(ref _realmViews[slot], view);
    }

    /// <summary>The session's realm view, or null before its first published <c>RESET</c>. Any thread: one acquire load of an immutable object.</summary>
    internal SessionRealmView RealmViewOf(SessionId session)
    {
        var views = Volatile.Read(ref _realmViews);
        var view = session.IsValid && session.Slot < views.Length ? Volatile.Read(ref views[session.Slot]) : null;
        return view != null && view.Session == session ? view : null;
    }

    /// <summary>
    /// The realm a session's client held at <paramref name="clientTick"/>: the committed one from its switch on, the one before it earlier — -1 before any.
    /// Tick side (the frame state's).
    /// </summary>
    internal int RealmAt(SessionId session, uint clientTick)
    {
        var state = Frames?.StateOf(session);
        if (state == null || state.Generation != session.Generation)
        {
            return -1;
        }

        return clientTick >= state.RealmSwitchTick ? state.CommittedRealm : state.PreviousRealm;
    }

    private void ApplyRegion(SessionIngress row, ushort seq, ReadOnlySpan<byte> body)
    {
        if (!ClientRegionCommand.TryRead(body, out var region))
        {
            Buffers.Acks.Add(row.Session, seq, AckReasons.RegionInvalid);
            TyphonEvent.EmitIngressDropped(row.Session.Value, seq, IngressDropReason.Rejected);
            return;
        }

        if (!TakeRegion(row, ref region))
        {
            // The ingress hull accepted it and the clamp scales it uniformly, so this is a hostile or corrupted record, refused like one.
            Buffers.Acks.Add(row.Session, seq, AckReasons.RegionInvalid);
            TyphonEvent.EmitIngressDropped(row.Session.Value, seq, IngressDropReason.Rejected);
        }
    }

    // Clamped to the session's profile and turned into half-spaces, then the session's region: what the frame stage reads (09 § 7).
    private bool TakeRegion(SessionIngress row, ref ClientRegionCommand region)
    {
        region.ClampToMaxEdge(MaxEdgeOf(row.Session));
        if (!region.BuildPlanes())
        {
            return false;
        }

        row.Region = region;
        row.HasRegion = true;
        return true;
    }

    /// <summary>
    /// Tests only: gives a session a region as a drained <c>ClientRegion</c> command would — the hull of the vertices, clamped by its profile, as
    /// half-spaces — without a client, a ring record or a drain. The row is the tick's (SUB-05): call it between ticks only.
    /// </summary>
    internal bool SetRegionForTest(SessionId session, ReadOnlySpan<RegionVertex> vertices, int dims)
    {
        var row = RowFor(session);
        if (row == null || ConvexHull.Build(vertices, dims, 0f, 0, out var region) != ClientRegionOutcome.Accepted)
        {
            return false;
        }

        return TakeRegion(row, ref region);
    }

    /// <summary>The longest edge the session's profile accepts for a client region, or zero when it declares none.</summary>
    private double MaxEdgeOf(SessionId session)
    {
        var profileName = _sessions.ProfileName(session);
        if (profileName == null)
        {
            return 0;
        }

        foreach (var profile in _registry.Profiles)
        {
            if (!string.Equals(profile.Name, profileName, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var observer in profile.Observers)
            {
                if (observer.Kind == ObserverKind.ClientRegion)
                {
                    return observer.MaxEdgeM;
                }
            }

            return 0;
        }

        return 0;
    }

    /// <summary>Advances the session's <c>lastSeq</c>, comparing with RFC 1982 serial arithmetic so the wrap at 65 535 is not a step backwards.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void NoteSeq(SessionIngress row, ushort seq)
    {
        if (!row.HasLastSeq || (short)(seq - row.LastSeq) > 0)
        {
            row.LastSeq = seq;
            row.HasLastSeq = true;
        }
    }

    /// <summary>Gives back the rings of sessions that are gone. Runs where no chunk is in flight, which is what makes resetting a ring safe.</summary>
    private void ReturnRetiredRings()
    {
        lock (_rowLock)
        {
            foreach (var lease in _abandoned)
            {
                _pool.Release(lease);
            }

            _abandoned.Clear();

            for (var i = _closing.Count - 1; i >= 0; i--)
            {
                var slot = _closing[i];
                var row = _rows[slot];
                if (row == null)
                {
                    _closing.RemoveAt(i);
                    continue;
                }

                // Only once the table has recycled the slot: that is the point at which the Closed event has been delivered and no send is in flight, so no
                // transport thread can still be framing into this ring.
                if (_sessions.IsLive(row.Session))
                {
                    continue;
                }

                _rows[slot] = null;
                _pool.Release(row.Lease);
                _closing.RemoveAt(i);
            }
        }
    }

    private void EnsureScratch(int workers)
    {
        if (_scratch.Length >= workers)
        {
            return;
        }

        Array.Resize(ref _scratch, workers);
        for (var i = 0; i < workers; i++)
        {
            _scratch[i] ??= new byte[_pool.RingBytes];
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <b>Quiesce, then let go of the rings.</b> A transport thread inside <see cref="OnCommands"/> holds a ring it is writing into, and the pool frees the
    /// ring's slab right after this returns (<c>SubscriptionsRuntime.Dispose</c>). The latch stops new calls; the wait lets the ones inside finish.
    /// </remarks>
    public void Dispose()
    {
        if (!_transportCalls.LatchAndDrain())
        {
            return;
        }

        lock (_rowLock)
        {
            _abandoned.Clear();
            _closing.Clear();
            Array.Clear(_rows);
        }
    }
}

/// <summary>
/// The sink <see cref="CommandsMessage.Read"/> delivers a validated message into: it rebuilds each command in a stack buffer, applies the checks that belong
/// to the transport thread, and frames what survives into the session's ring.
/// </summary>
/// <remarks>
/// A <c>ref struct</c> because the payload it builds is a <c>stackalloc</c>: a command never becomes a heap object on this path, which is what keeps a
/// message from costing the GC anything at all.
/// </remarks>
internal ref struct IngressCommandSink : ICommandSink
{
    private readonly SubscriptionsIngress _ingress;
    private readonly SessionIngress _row;
    private readonly SessionRole _role;
    private readonly Span<byte> _payload;
    private readonly Span<RegionVertex> _vertices;
    private readonly RealmFrame _frame;
    private readonly bool _stale;

    private CommandTypeInfo _current;
    private bool _framed;
    private ushort _seq;
    private uint _clientTick;
    private int _vertexCount;
    private int _vertexDims;
    private float _altitudeM;
    private ushort _budgetKiBps;
    private bool _open;
    private ushort _requestId;
    private uint _requestSet;
    private long _requestKey;
    private byte _requestOp;

    /// <summary>Creates a sink for one message.</summary>
    /// <param name="ingress">The ingress path.</param>
    /// <param name="row">The session's row.</param>
    /// <param name="role">The session's role, which decides what it may send.</param>
    /// <param name="payload">The caller's scratch for the command being rebuilt, <see cref="CommandRegistry.MaxPayloadBytes"/> wide.</param>
    /// <param name="vertices">The caller's scratch for a region's vertices.</param>
    /// <param name="frame">The realm frame the batch's realm-framed fields are decoded over.</param>
    /// <param name="stale">The batch was built in a realm the session has since left: a command with a realm-framed field is refused.</param>
    public IngressCommandSink(SubscriptionsIngress ingress, SessionIngress row, SessionRole role, Span<byte> payload, Span<RegionVertex> vertices,
        RealmFrame frame = null, bool stale = false)
    {
        _ingress = ingress;
        _row = row;
        _role = role;
        _payload = payload;
        _vertices = vertices;
        _frame = frame ?? ingress.Realm;
        _stale = stale;
    }

    /// <inheritdoc />
    public void Command(MessagePlan type, ushort seq, uint clientTick)
    {
        Flush();

        _current = _ingress.Commands.ByWireIdx(type.Idx);
        _seq = seq;
        _clientTick = clientTick;
        _vertexCount = 0;
        _vertexDims = 2;
        _framed = false;
        _altitudeM = 0;
        _budgetKiBps = 0;
        _requestId = 0;
        _requestSet = 0;
        _requestKey = 0;
        _requestOp = 0;
        _open = _current != null;

        if (_current == null)
        {
            // A type the catalog declares and the registry did not bind: never expected, and still answered — every refused command is (SUB-27).
            Refuse(AckReasons.Rejected);
            return;
        }

        _payload.Clear();

        if (!_current.AllowsRole(_role))
        {
            // Refused, not fatal: a spectator sending a player's command is a client that has not read the catalog's roles, which is not a protocol violation.
            _row.PolicyRefusals++;
            _open = false;
            Refuse(AckReasons.Forbidden);
            return;
        }

        if (!_row.TryTakeToken(_current.WireIdx, _current.RatePerSecond, _current.RateBurst, Stopwatch.GetTimestamp()))
        {
            _row.PolicyRefusals++;
            _open = false;
            Refuse(AckReasons.RateLimited);
        }
    }

    /// <summary>
    /// Refuses the command being decoded because the engine is held: it joins the session's PAUSED run, never the ring and never the side store — a hold can
    /// refuse without bound and must cost one run. When the run is closed and untaken (a Reject command was applied after it), this refusal is acknowledged
    /// on its own, under the session's share.
    /// </summary>
    private void RefusePaused()
    {
        _row.RefusedCommands++;
        if (!_row.ExtendPausedRun(_seq))
        {
            _row.StoreAck(_seq, AckReasons.Paused);
        }

        TyphonEvent.EmitIngressDropped(_row.Session.Value, _seq, IngressDropReason.Rejected);
    }

    /// <summary>Answers the command being decoded with a refusal <c>ACK</c> and counts it.</summary>
    /// <param name="reasonCode">An <see cref="AckReasons"/> code.</param>
    private void Refuse(byte reasonCode)
    {
        _row.RefusedCommands++;
        Span<byte> reason = [reasonCode];
        SubscriptionsIngress.Publish(_row, SubscriptionsIngress.AckRecordMarker, _seq, _clientTick, reason);
    }

    /// <inheritdoc />
    public void Number(FieldPlan field, scoped ReadOnlySpan<double> components)
    {
        if (!_open)
        {
            return;
        }

        if (_current.IsSubscribeRequest)
        {
            if (field.Name == BuiltInCommands.SubscribeRequestIdField)
            {
                _requestId = (ushort)Math.Clamp(components[0], 0, ushort.MaxValue);
            }
            else if (field.Name == BuiltInCommands.SubscribeSetField)
            {
                _requestSet = (uint)Math.Clamp(components[0], 0, uint.MaxValue);
            }
            else if (field.Name == BuiltInCommands.SubscribeOpField)
            {
                _requestOp = (byte)Math.Clamp(components[0], 0, byte.MaxValue);
            }

            return;
        }

        if (_current.IsClientRegion)
        {
            if (field.Name == BuiltInCommands.RegionAltitudeField)
            {
                _altitudeM = (float)components[0];
            }
            else if (field.Name == BuiltInCommands.RegionBudgetField)
            {
                _budgetKiBps = (ushort)Math.Clamp(components[0], 0, ushort.MaxValue);
            }

            return;
        }

        _framed |= field.Kind is CodecKind.Pos2 or CodecKind.Pos3;
        var bindings = _current.Bindings;
        if ((uint)field.Ordinal < (uint)bindings.Length)
        {
            bindings[field.Ordinal].Store(_payload, components);
        }
    }

    /// <inheritdoc />
    public void Integer64(FieldPlan field, scoped ReadOnlySpan<ulong> components)
    {
        if (!_open || _current.IsClientRegion)
        {
            return;
        }

        if (_current.IsSubscribeRequest)
        {
            if (field.Name == BuiltInCommands.SubscribeKeyField)
            {
                _requestKey = unchecked((long)components[0]);
            }

            return;
        }

        var bindings = _current.Bindings;
        if ((uint)field.Ordinal < (uint)bindings.Length)
        {
            bindings[field.Ordinal].StoreInteger64(_payload, components, signedWire: field.Kind is CodecKind.I64 or CodecKind.Vari64);
        }
    }

    /// <inheritdoc />
    public void Text(FieldPlan field, scoped ReadOnlySpan<byte> utf8)
    {
        if (!_open || _current.IsBuiltIn)
        {
            return;
        }

        // The reader validated the UTF-8 and capped the length before this; the binding refuses a struct field that cannot
        // hold the declared cap. A field the bindings do not cover is one the catalog declares and the struct does not,
        // which Start refuses — so the bound check is the same defence the Number path keeps.
        var bindings = _current.Bindings;
        if ((uint)field.Ordinal < (uint)bindings.Length && bindings[field.Ordinal].IsText)
        {
            bindings[field.Ordinal].StoreText(_payload, utf8);
        }
    }

    /// <inheritdoc />
    public void Bytes(FieldPlan field, scoped ReadOnlySpan<byte> bytes)
    {
    }

    /// <inheritdoc />
    /// <remarks>A command never carries a collection (W34): the catalog refuses one there, so this is never called.</remarks>
    public void Collection(FieldPlan field, int total, int sent)
    {
    }

    /// <inheritdoc />
    public void CollectionElement(FieldPlan field, int index)
    {
    }

    /// <inheritdoc />
    public void List(FieldPlan field, int count, scoped ReadOnlySpan<double> components)
    {
        if (!_open || !_current.IsClientRegion || field.Name != BuiltInCommands.RegionVerticesField)
        {
            return;
        }

        // Always pos3 on the wire (typhon.3, D-8); the realm decides the hull: a flat realm's region is (x, y) on the plane z = 0 (10 § 6).
        var stride = field.Components;
        _framed = true;
        _vertexDims = _frame is { Deep: true } ? 3 : 2;
        _vertexCount = Math.Min(count, BuiltInCommands.MaxRegionVertices);
        for (var i = 0; i < _vertexCount; i++)
        {
            var at = i * stride;
            _vertices[i] = new RegionVertex { X = components[at], Y = components[at + 1], Z = _vertexDims == 3 ? components[at + 2] : 0d };
        }
    }

    /// <summary>Frames the command being decoded, if any. Called before each new command and once at the end of the message.</summary>
    public void Flush()
    {
        if (!_open)
        {
            _open = false;
            return;
        }

        _open = false;

        // Built in a realm the session has left (12-realms § 2.5): its positions are the old realm's. A region is dropped — the client sends its new
        // realm's on the switch — and anything else is refused, never delivered.
        if (_stale && _framed)
        {
            if (!_current.IsClientRegion)
            {
                Refuse(AckReasons.RealmChanged);
            }

            return;
        }

        if (_current.IsClientRegion)
        {
            FlushRegion();
            return;
        }

        if (_current.IsSubscribeRequest)
        {
            Span<byte> request = stackalloc byte[SubscribeRequestRecord.Bytes];
            SubscribeRequestRecord.Write(request, _requestId, _requestSet, _requestKey, _requestOp);
            SubscriptionsIngress.Publish(_row, (ushort)_current.WireIdx, _seq, _clientTick, request);
            return;
        }

        if (_current.PrecheckAdapter != null && !_current.PrecheckAdapter(_current.Precheck, _payload[.._current.PayloadSize]))
        {
            // The application's own verdict, answered as the application's rejection would be.
            Refuse(AckReasons.Rejected);
            return;
        }

        if (_current.OffTickAdapter != null)
        {
            RunOffTick();
            return;
        }

        if (_current.WhileHeld == CommandWhileHeld.Reject)
        {
            if (_ingress.Held)
            {
                // Declared stale by the time the engine resumes: refused now, and answered with the first frame after the hold as part of the hold's run.
                RefusePaused();
                return;
            }

            // Framed, so applied: no later refusal may extend a run across it.
            _row.ClosePausedRun();
        }

        SubscriptionsIngress.Frame(_row, _current, (ushort)(_current.WireIdx | (_framed ? SubscriptionsIngress.FramedRecordFlag : 0)), _seq, _clientTick,
            _payload[.._current.PayloadSize]);
    }

    /// <summary>
    /// Hands an off-tick command to its handler, here on the transport thread, in place of the ring (design/Runtime/17 § 6.4): it must reach the application
    /// while the engine is held, when no tick drains anything and the ring may be full.
    /// </summary>
    /// <remarks>
    /// Its seq settles <c>lastSeq</c> through the row's settled seq, since no ring record carries it — "coalesced away" in the protocol's terms (03 § 8). A
    /// handler that throws costs the client its command, answered <c>REJECTED</c>, never its connection: the throw is counted, not propagated into the
    /// transport's message loop.
    /// </remarks>
    private void RunOffTick()
    {
        // The engine's hold treats a marked thread as in-tick (TC-05): a Pause from the handler answers Requested rather than blocking this thread, which holds
        // its connection's gate.
        OffTickHandlerScope.Enter();
        try
        {
            _current.OffTickAdapter(_current.OffTick, _row.Session, _payload[.._current.PayloadSize]);
        }
        catch (Exception e)
        {
            _ingress.NoteOffTickFault(e);
            Refuse(AckReasons.Rejected);
            return;
        }
        finally
        {
            OffTickHandlerScope.Exit();
        }

        _row.NoteSettledSeq(_seq);
    }

    private void FlushRegion()
    {
        // The hull is taken here, on the transport thread: it needs no engine state, and a footprint that cannot become a polygon must never reach the tick.
        // The profile's edge clamp is the tick's, because the profile is session state the transport side does not own (SUB-05).
        if (ConvexHull.Build(_vertices[.._vertexCount], _vertexDims, _altitudeM, _budgetKiBps, out var region) != ClientRegionOutcome.Accepted)
        {
            Refuse(AckReasons.RegionInvalid);
            return;
        }

        Span<byte> scratch = stackalloc byte[ClientRegionCommand.MaxRecordBytes];
        SubscriptionsIngress.Frame(_row, _current, (ushort)_current.WireIdx, _seq, _clientTick, region.Write(scratch));
    }
}

/// <summary>
/// The Engine-Pre drain: every session's ring into the tick's typed command buffers, chunked over sessions.
/// </summary>
/// <remarks>
/// <para>
/// <b>Engine-Pre, because that track is this drain's home and carries nothing else</b> (<c>RuntimeSchedule.cs:38</c>). It runs before the application's own
/// track, which is what "a command arrives inside one tick" means: a message that reached a ring before this tick's Engine-Pre is applied by a system in the
/// same tick, and one that arrives afterwards waits exactly one tick rather than racing the systems that would read it.
/// </para>
/// <para>
/// <b>It is not a <see cref="SubscriptionsExecSystemBase"/>.</b> That base gates on <see cref="SubscriptionsContext.ShouldTrackRun"/>, which requires a
/// non-zero session count — and this system is what establishes the session count, by advancing the session table. Sharing the gate would make the drain
/// depend on its own output, and the first session would never be seen.
/// </para>
/// <para>
/// <b>Nothing here may throw.</b> Engine-Pre carries the engine tag, and a throw on an engine track latches the terminal fence verdict; the Subscriptions
/// track is exempt from that by <c>Track.FailureIsTerminal</c>, and this one is not. A replication defect must cost a client its command, never the database,
/// so every fault is counted on <see cref="SubscriptionsIngress.DrainFaults"/> and the tick continues.
/// </para>
/// </remarks>
internal sealed class SubscriptionsIngressExecSystem : ChunkedCallbackSystem<SubscriptionsContext>
{
    /// <inheritdoc />
    protected override void Configure(SystemBuilder<SubscriptionsContext> b) => b
        .Name("SubscriptionsIngress")
        .ChunkedParallel(1);

    /// <inheritdoc />
    protected override bool ShouldRun(SubscriptionsContext ctx) => ctx.Subscriptions is { IsActive: true };

    /// <inheritdoc />
    protected override int Prepare(SubscriptionsContext ctx)
    {
        var ingress = ctx.Subscriptions?.Ingress;
        if (ingress == null)
        {
            return 0;
        }

        try
        {
            // The shadow oracle's check runs HERE — after last tick's frames were published and before this tick's fence moves any
            // replication entry. Anywhere later compares the clients against entries a migration has already carried or parked.
            // Blocks are replication's own native memory and the active list is an array: no page is read, so no epoch is needed.
            ctx.Subscriptions.Hub?.RunQueuedShadowChecks();

            return ingress.BeginTick(ctx);
        }
        catch (Exception e)
        {
            // Same reasoning as the chunk body: Prepare runs on the scheduler's thread for an engine-tagged track, so a throw here would be terminal. It is
            // counted on the same fault counter rather than swallowed, because a prologue that cannot run is the loudest kind of replication defect there is.
            ingress.NoteFault(e);
            return 0;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// No <c>EpochGuard</c>, unlike the Engine-Subscriptions stages: this drain touches native ring buffers and replication's own managed segments, and reads
    /// no cluster page at all, so PS-02 has nothing to say about it. The outer catch is the same terminal-failure argument as everywhere else on this track.
    /// </remarks>
    protected override void Execute(TickContext tick)
    {
        var ingress = Context?.Subscriptions?.Ingress;
        if (ingress == null)
        {
            return;
        }

        try
        {
            ingress.DrainChunk(tick.ChunkIndex, tick.ChunkCount);
        }
        catch (Exception e)
        {
            ingress.NoteFault(e);
        }
    }
}
