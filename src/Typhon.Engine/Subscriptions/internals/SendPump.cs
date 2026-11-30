using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Typhon.Protocol;

namespace Typhon.Engine.Internals;

/// <summary>
/// What carries a published frame from the engine to a link: one pump per session, started by the tick driver after the flush and running on the thread pool.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why the driver starts it and the pool runs it.</b> Publication is gated on the flush (SUB-02), and the flush is the tick driver's — so the moment a
/// frame becomes sendable is a moment only the driver knows. Sending on the driver, though, would put a socket write on the thread that owns the next tick's
/// deadline. The driver therefore does the one cheap thing (release the committed tick, walk the workers' ready lists) and hands each session to the pool.
/// </para>
/// <para>
/// <b>One in flight per session, and the flag is the proof.</b> <see cref="ISubscriptionLink"/> promises a link it will never be asked to send twice at once,
/// and that promise is kept here: a session's pump is started only by the transition of <c>_pumping[slot]</c> from 0 to 1, and it clears the flag only when it
/// has nothing left to send. Everything between is one loop on one thread. The re-check after clearing is what closes the lost-wakeup window — a frame
/// published between the last claim and the clear would otherwise sit until the next tick woke the session again.
/// </para>
/// <para>
/// <b>It never returns a block.</b> The producer recycles its own blocks: <c>SessionSendState.TryBeginFrame</c> hands the outgoing block back to the session
/// that claimed the slot, which returns it to the pool or encodes into it again. A pump that returned blocks would be a second owner of the same memory.
/// </para>
/// <para>
/// <b>Pointers, and what they point at.</b> A frame's bytes are native pool memory, reached through <see cref="NativeFrameMemoryManager"/> — one per slot,
/// reset per send — so a <see cref="ReadOnlyMemory{T}"/> reaches a socket with no pointer over GC memory anywhere on the path.
/// </para>
/// <para>
/// <b>What it may touch on the session table.</b> Only <see cref="SessionTable.BeginSend"/>, <see cref="SessionTable.EndSend"/> and
/// <see cref="SessionTable.RequestClose"/> — the interlocked words SUB-05 puts on a transport thread's allow-list. Every other field of a row belongs to the
/// tick.
/// </para>
/// </remarks>
internal sealed class SendPump : IDisposable
{
    /// <summary>How long <see cref="Dispose"/> waits for the pumps to come back before giving up on them.</summary>
    /// <remarks>
    /// Generous for a send that is merely in flight, short enough that a transport which never returns from a write does not hang the process's shutdown. The
    /// links are closed first, so a well-behaved transport is back in microseconds.
    /// </remarks>
    private const int QuiesceTimeoutMs = 5000;

    /// <summary>The widest a <c>KICK</c> can be: the type byte, the code, the reason's length prefix and the reason itself.</summary>
    private const int KickBytes = 1 + 2 + 1 + ProtocolConstants.KickReasonMaxBytes;

    /// <summary>A <c>PONG</c>: the type byte and three <c>u32</c>.</summary>
    private const int PongBytes = 1 + 4 + 4 + 4;

    /// <summary>A header-only <c>TICK</c> keepalive: the type byte, the tick and the flags (never a <c>PERIOD</c>).</summary>
    private const int KeepaliveBytes = 1 + 4 + 1;

    /// <summary>How often an idle link is sent a header-only <c>TICK</c> (03 § 3: "a header-only keepalive every 500 ms").</summary>
    private const long KeepaliveIntervalMs = 500;

    private readonly SessionTable _sessions;
    private readonly FrameAssembler _frames;
    private readonly ISubscriptionLink[] _links;
    private readonly NativeFrameMemoryManager[] _buffers;
    private readonly int[] _pumping;
    private readonly SessionPumpWorkItem[] _workItems;
    private readonly PendingKick[] _kicks;

    // The PING a session is owed an answer to: the client's clock plus one, zero for none, so one word says both whether and what, and a later PING
    // supersedes an unanswered one. The answer is encoded into the slot's own buffer, which the one-in-flight rule makes reusable without a lease.
    private readonly long[] _pongs;
    private readonly NativeFrameMemoryManager[] _pongBuffers;
    private readonly ISubscriptionsHost _clock;
    private readonly CancellationTokenSource _stopping = new();

    // The keepalive (D5, design Runtime/17 § 6.2), modelled on the PONG: per slot a native buffer the one-in-flight rule makes reusable, and the pump-local
    // state it decides from — the last TICK the link was sent and when. Written only by the pump that holds the slot's flag; the flag's interlocked
    // transitions order one pump's writes before the next one's reads, whichever thread each runs on. No session row is written (SUB-05).
    private readonly NativeFrameMemoryManager[] _keepaliveBuffers;
    private readonly KeepaliveState[] _keepalive;
    private long _keepaliveDueTicks;
    private long _keepalivesSent;

    // The engine's hold, from NotifyHoldChanged, as ONE word: a generation every transition bumps (high 24 bits), so a pump tells each one once, and the
    // held tick plus one (low 40 bits; 0 = running). One word, published by one compare-exchange, so two concurrent calls cannot pair one call's hold with
    // the other's generation, which two separate stores allowed (review 1).
    private long _hold;
    private const int HoldTickBits = 40;
    private const long HoldTickMask = (1L << HoldTickBits) - 1;

    private static int GenerationOf(long hold) => (int)((ulong)hold >> HoldTickBits);

    private static long HoldTickOf(long hold) => hold & HoldTickMask;

    private long _framesSent;
    private long _bytesSent;
    private long _sendFailures;
    private long _kicksSent;
    private long _pongsSent;
    private int _activePumps;
    private int _disposed;
    private int _quiesceTimeoutMs = QuiesceTimeoutMs;

    // Send-path telemetry, collected only while FrameAssembler.PhaseTimingEnabled is set: the driver's wake walk, the thread pool's delay before a woken pump
    // runs, and each link send's duration split by whether it completed synchronously. Stopwatch ticks.
    private long _publishStamp;
    private long _wakeTicks;
    private long _publishes;
    private long _woken;
    private long _queueDelayTicks;
    private long _pumpStarts;
    private long _sendTicks;
    private long _sendsSync;
    private long _sendsAsync;

    /// <summary>Builds the pump table for a runtime's session capacity.</summary>
    /// <param name="sessions">The session table, for the in-flight counter and the close request.</param>
    /// <param name="frames">The assembler, for the publication gate, the per-slot hand-off state and the ready lists.</param>
    /// <param name="maxSessions">How many slots the table has.</param>
    /// <param name="clock">The server clock a <c>PONG</c> reports, read when it is sent; <see langword="null"/> reports zero.</param>
    /// <param name="pingHz">
    /// The rate clients ping at (the catalog's <c>pingHz</c>): an idle link's keepalive rides the PING wake, so it is due half a ping period early to land
    /// every 500 ms rather than every 500 ms plus up to a ping period.
    /// </param>
    public SendPump(SessionTable sessions, FrameAssembler frames, int maxSessions, ISubscriptionsHost clock = null, int pingHz = 4)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSessions);

        _sessions = sessions;
        _frames = frames;
        _links = new ISubscriptionLink[maxSessions];
        _buffers = new NativeFrameMemoryManager[maxSessions];
        _pumping = new int[maxSessions];
        _workItems = new SessionPumpWorkItem[maxSessions];
        _kicks = new PendingKick[maxSessions];
        _pongs = new long[maxSessions];
        _pongBuffers = new NativeFrameMemoryManager[maxSessions];
        _keepaliveBuffers = new NativeFrameMemoryManager[maxSessions];
        _keepalive = new KeepaliveState[maxSessions];
        _clock = clock;
        SetKeepaliveInterval(TimeSpan.FromMilliseconds(KeepaliveIntervalMs), pingHz);
    }

    /// <summary>SUB-41's mutant: the idle keepalive carries the committed tick rather than the last tick the link was sent.</summary>
    internal bool KeepaliveCarriesCommittedTickForTest { get; set; }

    /// <summary>Header-only <c>TICK</c> keepalives handed to a link and completed.</summary>
    public long KeepalivesSent => Volatile.Read(ref _keepalivesSent);

    /// <summary>
    /// Sets the keepalive interval: due <paramref name="interval"/> minus half a ping period after the link's last <c>TICK</c>. The production interval is
    /// 500 ms; a test shortens it so a case does not wait seconds of wall time.
    /// </summary>
    internal void SetKeepaliveInterval(TimeSpan interval, int pingHz)
    {
        var halfPingMs = pingHz <= 0 ? 0 : 500d / pingHz;
        var dueMs = Math.Max(1d, interval.TotalMilliseconds - halfPingMs);
        Volatile.Write(ref _keepaliveDueTicks, (long)(dueMs * Stopwatch.Frequency / 1000d));
    }

    /// <summary>Frames handed to a link and completed.</summary>
    public long FramesSent => Volatile.Read(ref _framesSent);

    /// <summary>Bytes of frame handed to a link.</summary>
    public long BytesSent => Volatile.Read(ref _bytesSent);

    /// <summary>Sends that faulted, each of which closed its session with 1011.</summary>
    public long SendFailures => Volatile.Read(ref _sendFailures);

    /// <summary>Sessions the tick closed that were told so with a <c>KICK</c> before their link was closed.</summary>
    public long KicksSent => Volatile.Read(ref _kicksSent);

    private long _pumpFaults;

    /// <summary>Pumps that ended on an exception — each one would have left its session unable to send, had its flag not been lowered.</summary>
    public long PumpFaults => Volatile.Read(ref _pumpFaults);

    /// <summary>The last exception a pump ended on, for diagnosis.</summary>
    public Exception LastPumpFault { get; private set; }

    /// <summary>Tests only: whether a slot's pump flag is up, a KICK is pending, and the slot has a link.</summary>
    internal (bool Pumping, bool KickPending, bool Linked) SlotStateForTest(int slot) =>
        (Volatile.Read(ref _pumping[slot]) != 0, Volatile.Read(ref _kicks[slot]) != null, Volatile.Read(ref _links[slot]) != null);

    /// <summary><c>PONG</c> answers handed to a link and completed.</summary>
    public long PongsSent => Volatile.Read(ref _pongsSent);

    /// <summary>Pumps that had not come back when <see cref="Dispose"/> gave up waiting. Non-zero is a transport that does not honour a close.</summary>
    public int PumpsStillRunningAtDispose { get; private set; }

    /// <summary>Tests only: shortens the quiesce, so a case that needs it to time out does not spend five seconds getting there.</summary>
    /// <param name="milliseconds">The new bound.</param>
    internal void SetQuiesceTimeoutForTest(int milliseconds) => _quiesceTimeoutMs = milliseconds;

    /// <summary>
    /// The send path as measured while phase timing is on: driver wake time and sessions woken per publish, mean pool delay from publish to a pump starting,
    /// mean link send duration, and how many sends completed synchronously against asynchronously.
    /// </summary>
    public (double WakeMsPerPublish, double WokenPerPublish, double QueueDelayUs, double SendUs, long SendsSync, long SendsAsync) SendPath
    {
        get
        {
            var publishes = Volatile.Read(ref _publishes);
            var starts = Volatile.Read(ref _pumpStarts);
            var sync = Volatile.Read(ref _sendsSync);
            var async = Volatile.Read(ref _sendsAsync);
            var ms = 1000d / Stopwatch.Frequency;
            return (publishes == 0 ? 0d : Volatile.Read(ref _wakeTicks) * ms / publishes,
                publishes == 0 ? 0d : (double)Volatile.Read(ref _woken) / publishes,
                starts == 0 ? 0d : Volatile.Read(ref _queueDelayTicks) * ms * 1000d / starts,
                sync + async == 0 ? 0d : Volatile.Read(ref _sendTicks) * ms * 1000d / (sync + async),
                sync, async);
        }
    }

    /// <summary>Sessions whose pump is running right now. Zero means every frame published so far has left or been abandoned.</summary>
    public int ActivePumps => Volatile.Read(ref _activePumps);

    /// <summary>Whether the pump has been torn down. Acquire, because a pump thread reads it to decide whether the frame pool is still there.</summary>
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Binds a session's slot to the link its frames go out on.
    /// </summary>
    /// <param name="session">The session, just admitted.</param>
    /// <param name="link">Its link.</param>
    /// <remarks>
    /// Called by the connection once the row is published, so the pump can never find a link for a slot whose session is not yet open. The store is a release
    /// for the same reason the row's is: a pump that sees the link must see everything the admitting thread wrote before it.
    /// </remarks>
    public void AttachLink(SessionId session, ISubscriptionLink link)
    {
        ArgumentNullException.ThrowIfNull(link);

        if (session.IsValid && (uint)session.Slot < (uint)_links.Length)
        {
            // A PING the slot's previous occupant left unanswered is not this session's to answer. Cleared before the link is published, and before WELCOME,
            // so no PING of the new session can have been latched yet.
            Volatile.Write(ref _pongs[session.Slot], 0);
            Volatile.Write(ref _links[session.Slot], link);
        }
    }

    /// <summary>
    /// Unbinds a slot's link, after which nothing more is sent for it.
    /// </summary>
    /// <param name="session">The session that closed.</param>
    /// <remarks>
    /// A pump already inside a send keeps its own reference for that one message and completes normally; the next claim finds no link and stops. The frame's
    /// bytes stay valid throughout, because the table only re-leases a row once every send it counted has ended.
    /// </remarks>
    public void DetachLink(SessionId session)
    {
        if (session.IsValid && (uint)session.Slot < (uint)_links.Length)
        {
            Volatile.Write(ref _links[session.Slot], null);
            Volatile.Write(ref _kicks[session.Slot], null);
            Volatile.Write(ref _pongs[session.Slot], 0);
        }
    }

    /// <summary>
    /// Records that a session's <c>PING</c> must be answered, and wakes its pump to answer it.
    /// </summary>
    /// <param name="session">The session whose <c>PING</c> arrived.</param>
    /// <param name="clientMs">The client clock the <c>PING</c> carried, echoed back.</param>
    /// <returns><see langword="false"/> when there is no link to answer on.</returns>
    /// <remarks>
    /// <b>The pump answers, not the receive thread.</b> <see cref="ISubscriptionLink"/> promises at most one send in flight per session, and a receive thread
    /// that sent its own <c>PONG</c> broke that promise whenever a frame was going out at the same moment. The built-in links serialize internally, so nothing
    /// was corrupted, but a link written to the contract could be. The server clock is read when the answer is encoded, as close as possible to the send,
    /// which is what a client placing its round trip inside the tick wants.
    /// </remarks>
    public bool RequestPong(SessionId session, uint clientMs)
    {
        if (IsDisposed || !session.IsValid || (uint)session.Slot >= (uint)_pongs.Length || Volatile.Read(ref _links[session.Slot]) == null)
        {
            return false;
        }

        Volatile.Write(ref _pongs[session.Slot], (long)clientMs + 1);
        Wake(session);
        return true;
    }

    /// <summary>
    /// Records that a session the tick has closed must be told so, and wakes its pump to say it.
    /// </summary>
    /// <param name="session">The session, already <c>Closing</c> in the table.</param>
    /// <param name="code">The close code, which the <c>KICK</c> and the link's own close both carry.</param>
    /// <param name="reason">Why, truncated by the encoder. May be <see langword="null"/>.</param>
    /// <returns><see langword="false"/> when there was nothing to tell — no link, or the slot no longer names this session.</returns>
    /// <remarks>
    /// <para>
    /// <b>The tick decides, the pump speaks.</b> A close the engine started — silence, a skip run, the application's <c>Kick</c> verb, an unpublished tick —
    /// is decided on the tick thread, which must not write to a socket. Sending it from there would also break the one promise
    /// <see cref="ISubscriptionLink"/> makes to a transport: at most one send in flight per session. Latching it here and letting the session's own pump send
    /// it keeps both — the pump is the single writer for the slot, and the <c>KICK</c> simply becomes the last message it sends.
    /// </para>
    /// <para>
    /// <b>Without this, the close is silent.</b> The row is marked and a <c>Closed</c> event is queued, and nothing else happens: the socket stays open, no
    /// code reaches the client, and no frame ever comes again. A client in that state cannot even reconnect, because nothing told it to.
    /// </para>
    /// </remarks>
    public bool RequestKick(SessionId session, ushort code, string reason)
    {
        if (IsDisposed || !session.IsValid || (uint)session.Slot >= (uint)_kicks.Length)
        {
            return false;
        }

        var link = Volatile.Read(ref _links[session.Slot]);
        if (link == null)
        {
            // A close the CLIENT started, or a link that has already gone: the connection unbinds before it asks the tick to close, so an absent link here
            // means the peer already knows. There is nobody to tell.
            return false;
        }

        // Release, so the pump woken below sees the code, the reason and the link, not just the reference. The link is captured here, so the KICK reaches
        // the connection it was decided for even if the slot is recycled before the pump runs.
        Volatile.Write(ref _kicks[session.Slot], new PendingKick(session, code, reason, link));
        Wake(session);
        return true;
    }

    /// <summary>
    /// Publishes a tick as durable and wakes the pump of every session that produced a frame for it.
    /// </summary>
    /// <param name="tick">The tick whose unit of work has flushed.</param>
    /// <remarks>
    /// <b>The order is the rule.</b> The committed tick is released first, so a pump woken by the walk below already sees the value that makes its frame
    /// sendable. Waking first and publishing after would let a pump run, find the tick uncommitted, clear its flag and stop — with no further wakeup until the
    /// next tick produced a frame for that session.
    /// </remarks>
    public void PublishAndWake(long tick)
    {
        if (IsDisposed)
        {
            // Cleared even here. The lists are appended to by the producer and emptied only by this method and by DiscardProduced, so returning without
            // clearing would grow them by one entry per session per tick for as long as a disposed runtime kept ticking.
            _frames.ClearReady();
            return;
        }

        _frames.Gate.Publish(tick);

        var measure = FrameAssembler.PhaseTimingEnabled;
        var from = measure ? Stopwatch.GetTimestamp() : 0L;
        if (measure)
        {
            Volatile.Write(ref _publishStamp, from);
        }

        var woken = 0;
        for (var worker = 0; worker < _frames.WorkerCount; worker++)
        {
            var ready = _frames.ReadyOf(worker);
            for (var i = 0; i < ready.Length; i++)
            {
                Wake(ready[i]);
            }

            woken += ready.Length;
        }

        _frames.ClearReady();
        if (measure)
        {
            _wakeTicks += Stopwatch.GetTimestamp() - from;
            _woken += woken;
            _publishes++;
        }
    }

    /// <summary>
    /// Discards what the tick produced without publishing it, because the tick did not earn publication.
    /// </summary>
    /// <returns>How many sessions had a frame that will now never be sent.</returns>
    /// <remarks>
    /// <b>SUB-02's fourth clause.</b> An aborted tick, a failed fence, a faulted replication stage or a flush that threw all leave frames sitting in slots
    /// describing a tick that is not durable. Those frames can never be sent — the gate will refuse them forever — and the sessions holding them would fill
    /// their K slots and stall. Closing every session that produced one is the only correct outcome: its client's baseline would otherwise be ahead of what
    /// the server can prove it wrote.
    /// </remarks>
    public int DiscardProduced()
    {
        if (IsDisposed)
        {
            _frames.ClearReady();
            return 0;
        }

        var closed = 0;
        for (var worker = 0; worker < _frames.WorkerCount; worker++)
        {
            var ready = _frames.ReadyOf(worker);
            for (var i = 0; i < ready.Length; i++)
            {
                // The identity the frame was produced for, not whoever holds the slot now. A row can close, drain and be re-leased between the publication
                // and this walk, and closing the new occupant for its predecessor's frame would end a session that had done nothing wrong; RequestClose
                // validates the generation, so a stale identity is refused rather than misapplied.
                if (_sessions.RequestClose(ready[i], SessionCloseReason.InternalError, CloseCodes.InternalError))
                {
                    closed++;
                }
            }
        }

        _frames.ClearReady();
        return closed;
    }

    /// <summary>Starts a session's pump if it is not already running.</summary>
    /// <param name="session">The session a frame was published for.</param>
    private void Wake(SessionId session)
    {
        var slot = session.Slot;
        if (!session.IsValid || (uint)slot >= (uint)_pumping.Length)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _pumping[slot], 1, 0) != 0)
        {
            return;
        }

        // Enrol, THEN re-read the latch. The other order has a window: this thread passes the check, Dispose sets the latch and spins, observes zero active
        // pumps and frees the pool — and then this pump starts reading the frame bytes out of freed memory. Enrolling first makes the two orders exclusive,
        // because Dispose's spin cannot observe zero once this increment has happened and this pump cannot proceed once the latch is set.
        Interlocked.Increment(ref _activePumps);
        if (IsDisposed)
        {
            Interlocked.Decrement(ref _activePumps);
            Volatile.Write(ref _pumping[slot], 0);
            return;
        }


        // One reusable work item per slot, so waking a session allocates nothing. The item is only ever queued by the thread that won the flag above, and it
        // is not queued again until that pump has cleared it, so one instance can never be in two queues.
        var item = _workItems[slot] ??= new SessionPumpWorkItem(this, slot);
        ThreadPool.UnsafeQueueUserWorkItem(item, preferLocal: false);
    }

    /// <summary>
    /// One session's send loop: claim, send, complete, repeat until nothing is claimable.
    /// </summary>
    /// <param name="slot">The session table row.</param>
    /// <returns>The loop.</returns>
    internal async Task PumpAsync(int slot)
    {
        if (FrameAssembler.PhaseTimingEnabled)
        {
            Interlocked.Add(ref _queueDelayTicks, Stopwatch.GetTimestamp() - Volatile.Read(ref _publishStamp));
            Interlocked.Increment(ref _pumpStarts);
        }

        var exitedNormally = false;
        try
        {
            while (true)
            {
                while (await TrySendOneAsync(slot).ConfigureAwait(false))
                {
                }

                // A PING's answer after the frames that were ready with it: its ordering against frames means nothing to the client, and a frame is late work.
                await TryPongAsync(slot).ConfigureAwait(false);

                // The keepalive after the frames and the PONG, before a KICK (design Runtime/17 § 6.2): it carries a tick the link has already been sent.
                await TryKeepaliveAsync(slot).ConfigureAwait(false);

                // After the frames, because a session that has a published frame and a close pending is owed both, in that order: the frame belongs to a tick
                // the server already committed, and dropping it would leave the client's baseline short of what the engine proved it wrote.
                await TryKickAsync(slot).ConfigureAwait(false);

                // Clear, then look again. A frame published between the failed claim above and this store would otherwise wait for the next tick that
                // produced for this session — which, for a session that is now idle, may never come.
                // A full fence, not a release store: this is a store-then-load handshake with Wake, whose requester stores its KICK, PONG or frame and then
                // CASes this flag. A release store may sit behind the load below — on x64 too — so the pump read no work while the requester read the flag
                // still up, and both left: the work stranded, which the nightly fuzz showed as a KICK unsent for 5 s and as sessions closed 1013 as lagging.
                Interlocked.Exchange(ref _pumping[slot], 0);

                if (!Claimable(slot) || Interlocked.CompareExchange(ref _pumping[slot], 1, 0) != 0)
                {
                    exitedNormally = true;
                    return;
                }
            }
        }
        catch (Exception e)
        {
            // Nothing below expects to throw, and a pump is a pool work item nobody observes: counted and kept, so it is visible rather than lost.
            Interlocked.Increment(ref _pumpFaults);
            LastPumpFault = e;
        }
        finally
        {
            if (!exitedNormally)
            {
                // The flag would otherwise stay up with no pump behind it, and every later Wake for the slot would find it taken and do nothing: the session's
                // frames, PONGs and KICK stranded for good. Lowered, the next wake starts a pump again.
                Volatile.Write(ref _pumping[slot], 0);
            }

            Interlocked.Decrement(ref _activePumps);
        }
    }

    /// <summary>
    /// Whether another pass would send anything for this slot.
    /// </summary>
    /// <param name="slot">The session table row.</param>
    /// <returns><see langword="true"/> when a claim would succeed AND there is still a link to send it on.</returns>
    /// <remarks>
    /// <b>It must agree with <see cref="TrySendOneAsync"/> on every reason to stop, or the loop never stops.</b> Testing only the claim was a live-lock: a
    /// session whose link is detached while a committed frame is still in its slot — an ordinary disconnect racing a tick that produced for it — would send
    /// nothing, clear the flag, find the frame still claimable, re-arm, and spin a pool thread at full tilt until the runtime was disposed.
    /// </remarks>
    private unsafe bool Claimable(int slot)
    {
        if (IsDisposed)
        {
            return false;
        }

        // A pending KICK first: it carries its own link, so a slot whose link the close has already detached still owes it — checking the slot's link
        // first stranded it, the pump clearing its flag and leaving with the KICK unsent.
        if (Volatile.Read(ref _kicks[slot]) != null)
        {
            return true;
        }

        if (Volatile.Read(ref _links[slot]) == null)
        {
            return false;
        }

        if (Volatile.Read(ref _pongs[slot]) != 0 || TransitionKeepaliveOwed(slot))
        {
            return true;
        }

        var session = _sessions.IdAt(slot);
        return session.IsValid && _frames.SendStateOf(slot).TryClaimFrame(_frames.Gate.CommittedTick, out _);
    }

    /// <summary>Claims a slot's next sendable frame, as values an async method may hold across an await.</summary>
    /// <param name="slot">The session table row.</param>
    /// <param name="bytes">The frame's first byte.</param>
    /// <param name="length">Its length.</param>
    /// <param name="sequence">The sequence to complete once the link is done with it.</param>
    /// <param name="tick">The tick the frame was assembled for.</param>
    /// <returns><see langword="false"/> when nothing is claimable.</returns>
    /// <remarks>
    /// The pointer leaves as an <see cref="nint"/> because an async method cannot be compiled in an unsafe context, and because a raw pointer must not be a
    /// field of a state machine the compiler may place on the heap. It is turned back into a pointer only inside <see cref="ViewOf"/>, on the stack.
    /// </remarks>
    private unsafe bool TryClaim(int slot, out nint bytes, out int length, out long sequence, out long tick)
    {
        if (!_frames.SendStateOf(slot).TryClaimFrame(_frames.Gate.CommittedTick, out var frame))
        {
            bytes = 0;
            length = 0;
            sequence = 0;
            tick = 0;
            return false;
        }

        bytes = (nint)frame.Bytes;
        length = frame.Length;
        sequence = frame.Sequence;
        tick = frame.Tick;
        return true;
    }

    /// <summary>Points this slot's reusable view at a claimed frame, creating it on the session's first send.</summary>
    /// <param name="slot">The session table row.</param>
    /// <param name="bytes">The frame's first byte.</param>
    /// <param name="length">Its length.</param>
    /// <returns>The view.</returns>
    private unsafe NativeFrameMemoryManager ViewOf(int slot, nint bytes, int length)
    {
        var buffer = _buffers[slot];
        if (buffer == null)
        {
            buffer = new NativeFrameMemoryManager((byte*)bytes, length);
            _buffers[slot] = buffer;
            return buffer;
        }

        buffer.Reset((byte*)bytes, length);
        return buffer;
    }

    /// <summary>Releases the slot a frame occupied. The release inside it is what lets the producer overwrite the bytes (SUB-04).</summary>
    /// <param name="slot">The session table row.</param>
    /// <param name="sequence">The sequence that was sent.</param>
    private void Complete(int slot, long sequence) => _frames.SendStateOf(slot).CompleteSend(sequence);


    /// <summary>
    /// Sends at most one frame for a session.
    /// </summary>
    /// <param name="slot">The session table row.</param>
    /// <returns><see langword="false"/> when nothing was claimable, the link is gone, or the send failed.</returns>
    private async ValueTask<bool> TrySendOneAsync(int slot)
    {
        if (IsDisposed)
        {
            return false;
        }

        var link = Volatile.Read(ref _links[slot]);
        if (link == null)
        {
            return false;
        }

        if (!TryClaim(slot, out var bytes, out var length, out var sequence, out var frameTick))
        {
            return false;
        }

        // The identity is read AFTER the frame is claimed, so a row recycled in between is caught by BeginSend refusing an identity it no longer names —
        // rather than by this pump sending one session's bytes under another's send count.
        var session = _sessions.IdAt(slot);
        if (!session.IsValid || !_sessions.BeginSend(session))
        {
            // The session is gone or closing. The frame is left claimed: the row cannot be re-leased until it drains, and the close path is what drains it.
            return false;
        }

        // Built on the session's first send and re-pointed thereafter, which is what keeps a per-frame allocation off the path. Re-pointing is safe here
        // precisely because of the one-in-flight rule: every Memory<byte> this manager handed out belongs to a send that has already completed.
        var buffer = ViewOf(slot, bytes, length);

        try
        {
            var measure = FrameAssembler.PhaseTimingEnabled;
            var from = measure ? Stopwatch.GetTimestamp() : 0L;
            var pending = link.SendAsync(buffer.Memory, _stopping.Token);
            // After SendAsync returned, so a send that throws synchronously is not recorded as sent; one that fails later still is (handed to the link).
            // The tick is the claimed frame's own, so the Workbench answers a command with the frame of its tick.
            TyphonEvent.EmitEgressSent(session.Value, unchecked((uint)frameTick), length, 0);
            if (measure)
            {
                if (pending.IsCompletedSuccessfully)
                {
                    Interlocked.Increment(ref _sendsSync);
                }
                else
                {
                    Interlocked.Increment(ref _sendsAsync);
                }
            }

            await pending.ConfigureAwait(false);
            if (measure)
            {
                Interlocked.Add(ref _sendTicks, Stopwatch.GetTimestamp() - from);
            }

            // Only now may the producer overwrite the slot: the release inside CompleteSend is what orders the link's reads of these bytes ahead of the
            // next frame's writes into them (SUB-04).
            Complete(slot, sequence);
            Interlocked.Increment(ref _framesSent);
            Interlocked.Add(ref _bytesSent, length);
            ref var keepalive = ref KeepaliveOf(slot, session);
            keepalive.LastSentTick = (uint)frameTick;
            keepalive.LastSendStamp = Stopwatch.GetTimestamp();
            keepalive.Armed = true;
            return true;
        }
        catch (Exception)
        {
            // A faulted send means the link no longer carries this session's bytes in order, and ordering is the whole of what the protocol rests on. The
            // frame still completes — the bytes are no longer in use either way — and the session is closed.
            Complete(slot, sequence);
            Interlocked.Increment(ref _sendFailures);
            _sessions.RequestClose(session, SessionCloseReason.LinkLost, CloseCodes.InternalError);
            link.Close(CloseCodes.InternalError, "send failed");
            return false;
        }
        finally
        {
            // The view is left pointing at the block it just sent rather than cleared: Reset refuses a null, and nothing reads a manager between sends. The
            // block itself is the producer's to recycle, and it does not move.
            _sessions.EndSend(session);
        }
    }

    /// <summary>
    /// Sends the <c>PONG</c> a session is owed, if any.
    /// </summary>
    /// <param name="slot">The session table row.</param>
    /// <returns>The send.</returns>
    /// <remarks>
    /// The bytes are this pump's own per-slot buffer, not a frame-pool block, so no <c>BeginSend</c> is taken: the buffer lives until <see cref="Dispose"/>,
    /// which waits for every pump first and leaves it allocated when one outlives the wait. A failed send closes the session exactly as a failed frame does.
    /// </remarks>
    private async ValueTask TryPongAsync(int slot)
    {
        var pending = Interlocked.Exchange(ref _pongs[slot], 0);
        if (pending == 0)
        {
            return;
        }

        var link = Volatile.Read(ref _links[slot]);
        if (link == null)
        {
            return;
        }

        var buffer = _pongBuffers[slot] ??= NativeFrameMemoryManager.Allocate(PongBytes);
        var length = EncodePong(buffer, (uint)(pending - 1), _clock);
        try
        {
            await link.SendAsync(buffer.Memory[..length], _stopping.Token).ConfigureAwait(false);
            Interlocked.Increment(ref _pongsSent);

            // A PONG answers a PING, which a client sends only after its WELCOME: the link is past the handshake, and a keepalive may follow.
            var session = _sessions.IdAt(slot);
            if (session.IsValid)
            {
                KeepaliveOf(slot, session).Armed = true;
            }
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _sendFailures);
            _sessions.RequestClose(_sessions.IdAt(slot), SessionCloseReason.LinkLost, CloseCodes.InternalError);
            link.Close(CloseCodes.InternalError, "send failed");
        }
    }

    /// <summary>
    /// The slot's keepalive state, reset when the slot holds another session than the one it was last written for. Pump only (the slot's flag holder).
    /// </summary>
    private ref KeepaliveState KeepaliveOf(int slot, SessionId session)
    {
        ref var state = ref _keepalive[slot];
        if (state.Owner != session.Value)
        {
            // A session admitted while the engine is held is owed the hold, told once its link is armed; one admitted while it runs is owed nothing.
            var hold = Volatile.Read(ref _hold);
            var told = HoldTickOf(hold) != 0 ? int.MinValue : GenerationOf(hold);
            state = new KeepaliveState { Owner = session.Value, LastSendStamp = Stopwatch.GetTimestamp(), ToldGeneration = told };
        }

        return ref state;
    }

    /// <summary>Whether the slot's pump owes its link the keepalive of a hold transition, which a pump already running when it was woken could miss.</summary>
    private bool TransitionKeepaliveOwed(int slot)
    {
        var session = _sessions.IdAt(slot);
        if (!session.IsValid)
        {
            return false;
        }

        ref var state = ref _keepalive[slot];
        var hold = Volatile.Read(ref _hold);
        return state.Owner == session.Value && state.Armed && state.ToldGeneration != GenerationOf(hold) && (HoldTickOf(hold) != 0 || state.LastSentTick != 0)
            && !(HoldTickOf(hold) != 0 && (ulong)(HoldTickOf(hold) - 1) < state.LastSentTick);
    }

    /// <summary>
    /// Publishes that the engine is now held after <paramref name="heldTick"/>, or running again, and wakes every linked pump to tell its link: a
    /// <c>TICK</c> keepalive with <c>PAUSED</c> on a hold, without it on a resume (design Runtime/17 § 6.2).
    /// </summary>
    /// <param name="held">Whether the engine is held.</param>
    /// <param name="heldTick">The last tick that ran before the hold; ignored on a resume.</param>
    /// <remarks>
    /// The hold and its generation are one word published by a compare-exchange (a full fence), then the wake: a pump reads both in one load, so a
    /// generation always comes with its own hold, even under two concurrent calls; and a pump woken while already running re-checks
    /// <see cref="Claimable"/> after lowering its flag, which reads the word too, so the transition is never stranded. Called by the engine after the held tick's frames are published (so they precede the
    /// keepalive on every link) and on a resume. Wakes are per slot holding a link: no allocation, any thread.
    /// </remarks>
    public void NotifyHoldChanged(bool held, long heldTick)
    {
        if (IsDisposed)
        {
            return;
        }

        var tick = held ? (Math.Clamp(heldTick, 0, HoldTickMask - 1) + 1) : 0;
        var current = Volatile.Read(ref _hold);
        while (true)
        {
            var next = ((long)(((ulong)GenerationOf(current) + 1) & 0xFFFFFF) << HoldTickBits) | tick;
            var seen = Interlocked.CompareExchange(ref _hold, next, current);
            if (seen == current)
            {
                break;
            }

            current = seen;
        }
        for (var slot = 0; slot < _links.Length; slot++)
        {
            if (Volatile.Read(ref _links[slot]) == null)
            {
                continue;
            }

            var session = _sessions.IdAt(slot);
            if (session.IsValid)
            {
                Wake(session);
            }
        }
    }

    /// <summary>Whether the engine is held, as last published by <see cref="NotifyHoldChanged"/>.</summary>
    public bool IsHeld => HoldTickOf(Volatile.Read(ref _hold)) != 0;

    /// <summary>Tests only: the hold word's generation and held tick plus one.</summary>
    internal (int Generation, long HoldTick) HoldForTest
    {
        get
        {
            var word = Volatile.Read(ref _hold);
            return (GenerationOf(word), HoldTickOf(word));
        }
    }

    /// <summary>
    /// Sends the header-only <c>TICK</c> an idle link is owed (D5, 03 § 3): its last frame's tick, once no <c>TICK</c> has gone out for the keepalive
    /// interval. Rides the PING wake the pump already gets at <c>pingHz</c>, so it needs no timer of its own.
    /// </summary>
    /// <param name="slot">The session table row.</param>
    /// <returns>The send.</returns>
    /// <remarks>
    /// <para>
    /// <b>Which tick (the only race-free choice).</b> The last tick this pump sent the link, which its client has applied or is about to: a header-only
    /// <c>TICK</c> at or below the last applied tick is a no-op (SUB-41). Never the committed tick read after the last claim — a frame published in between
    /// would then follow a <c>TICK</c> of its own number.
    /// </para>
    /// <para>
    /// <b>While held</b> (<see cref="NotifyHoldChanged"/>), the keepalive carries <c>PAUSED</c>: once on the transition, every interval after, and once for a
    /// session admitted while held as soon as its link is armed; on the resume, once without it.
    /// </para>
    /// <para>
    /// <b>Not before the handshake.</b> The link is armed by the first frame or <c>PONG</c> this pump sends: both follow the <c>WELCOME</c>, which the
    /// connection sends itself. Not a produced frame either: no sequence, no slot, no row touched — the skip run, the lag bound and the acknowledgement
    /// never see it.
    /// </para>
    /// </remarks>
    private async ValueTask TryKeepaliveAsync(int slot)
    {
        if (!TryTakeKeepalive(slot, out var link, out var length))
        {
            return;
        }

        try
        {
            await link.SendAsync(_keepaliveBuffers[slot].Memory[..length], _stopping.Token).ConfigureAwait(false);
            Interlocked.Increment(ref _keepalivesSent);
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _sendFailures);
            _sessions.RequestClose(_sessions.IdAt(slot), SessionCloseReason.LinkLost, CloseCodes.InternalError);
            link.Close(CloseCodes.InternalError, "send failed");
        }
    }

    /// <summary>Decides whether a keepalive is owed and, if so, encodes it into the slot's buffer and records it as sent. Not async: it holds a ref.</summary>
    private bool TryTakeKeepalive(int slot, out ISubscriptionLink link, out int length)
    {
        length = 0;
        link = Volatile.Read(ref _links[slot]);
        var session = _sessions.IdAt(slot);
        if (link == null || !session.IsValid || IsDisposed)
        {
            return false;
        }

        ref var state = ref KeepaliveOf(slot, session);
        if (!state.Armed)
        {
            return false;
        }

        // The generation and the hold in one load: NotifyHoldChanged publishes them as one word.
        var word = Volatile.Read(ref _hold);
        var generation = GenerationOf(word);
        var hold = HoldTickOf(word);
        var now = Stopwatch.GetTimestamp();
        var due = now - state.LastSendStamp >= Volatile.Read(ref _keepaliveDueTicks);
        var transition = state.ToldGeneration != generation;
        uint tick;
        TickFlags flags;
        if (hold != 0)
        {
            // Held: once on the transition (or for a joiner, once its link is armed), then every interval — the last tick the link was sent, or the held
            // tick for a link sent none yet (a joiner, whose client ignores a keepalive before its first RESET). A tick the client has applied, so
            // whatever frame a step publishes meanwhile, the keepalive is a no-op it reads PAUSED from (SUB-41).
            if (!transition && !due)
            {
                return false;
            }

            // A hold older than a frame the link was already sent is stale (review 3): a Resume that landed between the engine's look at its state and its
            // notification, the frame of the next tick already out. A PAUSED keepalive now would re-pause a client that is running. Not sent; told.
            if ((ulong)(hold - 1) < state.LastSentTick)
            {
                state.ToldGeneration = generation;
                return false;
            }

            tick = state.LastSentTick != 0 ? state.LastSentTick : (uint)(hold - 1);
            flags = TickFlags.Paused;
        }
        else
        {
            // Running: once on the resume (PAUSED cleared), then the idle keepalive. Neither for a link sent no frame yet.
            if ((!transition && !due) || state.LastSentTick == 0)
            {
                state.ToldGeneration = generation;
                return false;
            }

            tick = KeepaliveCarriesCommittedTickForTest ? (uint)_frames.Gate.CommittedTick : state.LastSentTick;
            flags = TickFlags.None;
        }

        var buffer = _keepaliveBuffers[slot] ??= NativeFrameMemoryManager.Allocate(KeepaliveBytes);
        length = EncodeKeepalive(buffer, tick, flags);
        state.LastSendStamp = now;
        state.ToldGeneration = generation;
        return true;
    }

    /// <summary>Writes a header-only <c>TICK</c> into a buffer and answers its length.</summary>
    private static int EncodeKeepalive(NativeFrameMemoryManager buffer, uint tick, TickFlags flags)
    {
        var writer = new WireWriter(buffer.GetSpan());
        TickWriter.WriteHeader(ref writer, tick, flags);
        return writer.Position;
    }

    /// <summary>Writes a <c>PONG</c> into a buffer and answers its length.</summary>
    /// <param name="buffer">The slot's buffer, at least <see cref="PongBytes"/> long.</param>
    /// <param name="clientMs">The client clock being echoed.</param>
    /// <param name="clock">The server clock, or <see langword="null"/>.</param>
    /// <returns>How many bytes were written.</returns>
    private static int EncodePong(NativeFrameMemoryManager buffer, uint clientMs, ISubscriptionsHost clock)
    {
        var writer = new WireWriter(buffer.GetSpan());
        new PongMessage(clientMs, clock?.CurrentTick ?? 0, clock?.MicrosecondsIntoTick ?? 0).Write(ref writer);
        return writer.Position;
    }

    /// <summary>
    /// Sends the close a session is owed, then closes its link.
    /// </summary>
    /// <param name="slot">The session table row.</param>
    /// <returns>The send.</returns>
    /// <remarks>
    /// <para>
    /// <b>The link is unbound before the <c>KICK</c> goes out, and that is what makes this the last message.</b> A tick running beside this one can still be
    /// producing for the slot; clearing the link first means the frame it publishes finds nothing to send, rather than racing the close onto the same socket.
    /// The compare-exchange is what keeps that from unbinding a link the slot's NEXT occupant has already attached.
    /// </para>
    /// <para>
    /// <b>The message's bytes are this method's own allocation</b>, not a frame-pool block, so a row recycled while the send is in flight frees nothing this
    /// is reading. That is also why no <c>BeginSend</c> is taken: the send counter exists to hold a POOL block alive, and there is no pool block here.
    /// </para>
    /// <para>
    /// <b>The close happens whatever the send did.</b> A transport that faults on the <c>KICK</c> still owes its peer a close, and the two carry the same
    /// code — which is the whole reason the protocol sends both (03 § 3: <c>KICK</c>, then close; on TCP, <c>KICK</c> then FIN).
    /// </para>
    /// </remarks>
    private async ValueTask TryKickAsync(int slot)
    {
        var kick = Interlocked.Exchange(ref _kicks[slot], null);
        if (kick == null)
        {
            return;
        }

        // The link the KICK was decided for, captured with it: unbound from the slot if the slot still holds it — never a link the slot's next occupant has
        // attached — and told whatever the slot has become since. Checking the slot's identity instead dropped a refusal whose session the tick had
        // already closed and recycled before this pump ran, leaving its client with neither a KICK nor a close.
        var link = kick.Link;
        if (link == null)
        {
            return;
        }

        Interlocked.CompareExchange(ref _links[slot], null, link);

        var reason = KickMessage.TruncateUtf8(kick.Reason ?? string.Empty, ProtocolConstants.KickReasonMaxBytes);
        var buffer = NativeFrameMemoryManager.Allocate(KickBytes);
        try
        {
            var length = EncodeKick(buffer, kick.Code, reason);
            await link.SendAsync(buffer.Memory[..length], _stopping.Token).ConfigureAwait(false);
            Interlocked.Increment(ref _kicksSent);
        }
        catch (Exception)
        {
            // Recorded, not rethrown: this runs on a pool thread with nobody to catch it, and the close below is what the client actually needs.
            Interlocked.Increment(ref _sendFailures);
        }
        finally
        {
            buffer.Release();
        }

        try
        {
            link.Close(kick.Code, reason);
        }
        catch (Exception)
        {
            // A transport whose close throws has already been told everything it is going to be told, and there is no caller to report it to.
        }
    }

    /// <summary>Writes a <c>KICK</c> into a buffer and answers its length.</summary>
    /// <param name="buffer">The allocation, at least <see cref="KickBytes"/> long.</param>
    /// <param name="code">The close code.</param>
    /// <param name="reason">The reason, already truncated.</param>
    /// <returns>How many bytes were written.</returns>
    /// <remarks>Separate from <see cref="TryKickAsync"/> because <c>WireWriter</c> is a <c>ref struct</c>, which no async method may hold a local of.</remarks>
    private static int EncodeKick(NativeFrameMemoryManager buffer, ushort code, string reason)
    {
        var writer = new WireWriter(buffer.GetSpan());
        new KickMessage(code, reason).Write(ref writer);
        return writer.Position;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // The exchange above is the release every pump's acquire pairs with, and it also makes a second Dispose a no-op rather than a second teardown.
        _stopping.Cancel();

        // Close every link before waiting. A pump parked inside a socket write to a peer that has stopped reading would otherwise hold this thread — which is
        // the one disposing the runtime — for as long as that peer liked; closing the link is what makes the write return.
        for (var i = 0; i < _links.Length; i++)
        {
            var link = Volatile.Read(ref _links[i]);
            Volatile.Write(ref _links[i], null);

            // A close the tick latched but no pump got to. The teardown's own close carries 1001, which is the truer answer at this point anyway.
            Volatile.Write(ref _kicks[i], null);
            try
            {
                link?.Close(CloseCodes.GoingAway, "server stopping");
            }
            catch (Exception)
            {
                // A transport whose close throws must not stop the teardown of the others, and there is nobody left to report it to.
            }
        }

        // Quiesce before anything a running pump reads is freed. A pump lends a link pool memory, or its own PONG buffer, for the duration of one send; the
        // wait is what lets an ordinary teardown free both, and the count taken when it ends is what keeps them when it gives up.
        var spin = new SpinWait();
        var deadline = Environment.TickCount64 + _quiesceTimeoutMs;
        while (Volatile.Read(ref _activePumps) > 0 && Environment.TickCount64 < deadline)
        {
            spin.SpinOnce();
        }

        // Bounded, and the overrun is recorded rather than waited out: a link that never returns from a write is a transport defect, and blocking the
        // runtime's disposal for it forever turns that defect into a hang with no diagnosis. What remains is a pump still inside a send, and the count is what
        // tells the assembler to keep its frame slabs (#1006).
        PumpsStillRunningAtDispose = Volatile.Read(ref _activePumps);

        // The same rule for this object's own memory (#1006): a send's message is the link's until its task ends, whichever way. A PONG's buffer is a
        // native allocation, so releasing it under a parked send frees what the socket is about to read; a frame's view only points into the pool, but
        // releasing it leaves a kept slab behind a zero-length view, and the send faults mid-write. Past the deadline nothing is released: a bounded leak.
        if (PumpsStillRunningAtDispose == 0)
        {
            for (var i = 0; i < _buffers.Length; i++)
            {
                _buffers[i]?.Release();
                _buffers[i] = null;
                _pongBuffers[i]?.Release();
                _pongBuffers[i] = null;
                _keepaliveBuffers[i]?.Release();
                _keepaliveBuffers[i] = null;
            }
        }

        _stopping.Dispose();
    }

    /// <summary>One session's reusable thread-pool work item: the pump and the slot, and nothing else.</summary>
    /// <remarks>
    /// <see cref="IThreadPoolWorkItem"/> rather than a <see cref="WaitCallback"/> because a callback would box the slot on every wake — one allocation per
    /// session per tick, on the path that exists to keep allocations off the tick.
    /// </remarks>
    private sealed class SessionPumpWorkItem : IThreadPoolWorkItem
    {
        private readonly SendPump _pump;
        private readonly int _slot;

        public SessionPumpWorkItem(SendPump pump, int slot)
        {
            _pump = pump;
            _slot = slot;
        }

        /// <inheritdoc />
        public void Execute() => _ = _pump.PumpAsync(_slot);
    }
}

/// <summary>One slot's keepalive bookkeeping, the pump's own (see <c>SendPump._keepalive</c>).</summary>
internal struct KeepaliveState
{
    /// <summary>The session (<see cref="SessionId.Value"/>) the rest belongs to; another in the slot resets it.</summary>
    public uint Owner;

    /// <summary>Whether the link is past its handshake: a frame or a PONG has been sent on it.</summary>
    public bool Armed;

    /// <summary>The tick of the last <c>TICK</c> the link was sent, frame or keepalive; 0 for none.</summary>
    public uint LastSentTick;

    /// <summary>When it was sent, a <see cref="Stopwatch"/> timestamp.</summary>
    public long LastSendStamp;

    /// <summary>The hold generation the link was last told (<c>SendPump.NotifyHoldChanged</c>); <see cref="int.MinValue"/> for none yet.</summary>
    public int ToldGeneration;
}

/// <summary>A close the tick decided, waiting for the session's own pump to send it.</summary>
/// <param name="Session">Whose close it is, so a recycled slot cannot inherit it.</param>
/// <param name="Code">The close code.</param>
/// <param name="Reason">Why, untruncated; the encoder cuts it at a code-point boundary.</param>
/// <param name="Link">The link the close was decided for: the KICK goes to it even if the slot is recycled before the pump runs.</param>
/// <remarks>
/// A record rather than three slot-indexed arrays because the three values must become visible together — a pump that saw a new code beside the previous
/// close's reason would tell a client something neither the tick nor the protocol ever said. One reference published with a release says all three at once,
/// and a close is rare enough that the allocation is not worth avoiding.
/// </remarks>
internal sealed record PendingKick(SessionId Session, ushort Code, string Reason, ISubscriptionLink Link);
