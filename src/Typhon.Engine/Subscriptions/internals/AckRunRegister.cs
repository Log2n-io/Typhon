using System.Threading;

namespace Typhon.Engine.Internals;

/// <summary>
/// One session's run of refusals of one kind — PAUSED or RATE_LIMITED — acknowledged as <c>(first, reason)</c> [+ <c>(last, reason-through)</c>] instead of
/// one ACK per command (design/Runtime/17 § 6.4): the open run, the closed runs waiting for a drain, and a run the drain took but could not place.
/// </summary>
/// <remarks>
/// <para>
/// <b>Two owners.</b> The transport thread that owns the connection starts, extends, closes and hands off runs; the drain chunk that owns the session takes
/// them. The register is one 64-bit word, <c>first | last &lt;&lt; 16 | Valid [| Closed] [| Handoff]</c>, changed by CAS only, with the ring position the
/// transport had reached as <c>last</c> was added (<see cref="IngressRing.ProducerPosition"/>) written BEFORE the store that publishes it: a drain that reads
/// the run then the stamp sees a stamp at least as new as its <c>last</c>, so its wait is only ever conservative.
/// </para>
/// <para>
/// <b>The ready queue</b> (review 2). A run closed while no drain had taken it — at <see cref="SessionIngress.MaxPausedRunSpan"/>, or by
/// <see cref="Close"/> — is claimed from the register with a CAS to a hand-off state the drain never takes, queued with its stamp (SPSC: the transport
/// releases <c>_readyHead</c>, the drain releases <c>_readyTail</c>), and the next run is installed with a release store after it: a drain that sees the next
/// run sees the closed one queued ahead of it. When the queue is full the run stays closed and the caller answers the refusal another way.
/// </para>
/// <para>
/// <b>The deferred run</b> is tick-owned: a run the drain took but whose ACK pair the shared log had no room for, delivered first by the next drain.
/// </para>
/// </remarks>
internal sealed class AckRunRegister
{
    private const long RunValid = 1L << 32;
    private const long RunClosed = 1L << 33;
    private const long RunHandoff = 1L << 34;
    private const long RunLastMask = 0xFFFF_0000L;
    private const long RunBoundsMask = 0xFFFF_FFFFL;

    private readonly long[] _readyRuns = new long[2 * SessionIngress.ReadyRunCapacity];
    private long _run;
    private long _stamp;
    private int _readyHead;
    private int _readyTail;
    private long _deferredRun;

    /// <summary>Any thread: whether a run is in the register — open, closed, or being handed off. One acquire load.</summary>
    public bool HasRun => (Volatile.Read(ref _run) & RunValid) != 0;

    /// <summary>
    /// Transport side: adds a refusal to the run — starting one, or extending the open one to <paramref name="seq"/>. A run that is closed, would pass
    /// <see cref="SessionIngress.MaxPausedRunSpan"/>, or is older than <paramref name="seq"/>'s first, moves to the ready queue and this refusal starts the
    /// next run.
    /// </summary>
    /// <param name="seq">The refused command's sequence number.</param>
    /// <param name="stamp">The session ring's <see cref="IngressRing.ProducerPosition"/> as the refusal is made.</param>
    /// <returns><see langword="false"/> when a closed run cannot be queued (the queue is full): the caller must answer this refusal another way.</returns>
    public bool Extend(ushort seq, long stamp)
    {
        while (true)
        {
            var current = Volatile.Read(ref _run);
            long next;
            if ((current & RunValid) == 0)
            {
                next = RunValid | ((long)seq << 16) | seq;
            }
            else
            {
                var first = (ushort)current;
                if ((current & RunClosed) != 0 || (ushort)(seq - first) >= SessionIngress.MaxPausedRunSpan)
                {
                    var handed = TryHandOff(current, RunValid | ((long)seq << 16) | seq, stamp);
                    if (handed == HandOff.Done)
                    {
                        return true;
                    }

                    if (handed == HandOff.Changed)
                    {
                        continue;
                    }

                    if ((current & RunClosed) != 0 || Interlocked.CompareExchange(ref _run, current | RunClosed, current) == current)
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

            Volatile.Write(ref _stamp, stamp);
            if (Interlocked.CompareExchange(ref _run, next, current) == current)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Transport side: closes the open run, if any, so no later refusal extends it — it moves to the ready queue when the queue has room.
    /// </summary>
    public void Close()
    {
        while (true)
        {
            var current = Volatile.Read(ref _run);
            if ((current & RunValid) == 0 || (current & RunClosed) != 0)
            {
                return;
            }

            var handed = TryHandOff(current, 0, 0);
            if (handed == HandOff.Done || (handed == HandOff.QueueFull && Interlocked.CompareExchange(ref _run, current | RunClosed, current) == current))
            {
                return;
            }
        }
    }

    private HandOff TryHandOff(long current, long next, long nextStamp)
    {
        var head = _readyHead;
        if (unchecked(head - Volatile.Read(ref _readyTail)) >= SessionIngress.ReadyRunCapacity)
        {
            return HandOff.QueueFull;
        }

        if (Interlocked.CompareExchange(ref _run, current | RunClosed | RunHandoff, current) != current)
        {
            return HandOff.Changed;
        }

        var at = 2 * (int)((uint)head % SessionIngress.ReadyRunCapacity);
        _readyRuns[at] = current & RunBoundsMask;
        _readyRuns[at + 1] = Volatile.Read(ref _stamp);
        Volatile.Write(ref _readyHead, unchecked(head + 1));

        if (next != 0)
        {
            Volatile.Write(ref _stamp, nextStamp);
        }

        // Release: the queued entry, and the next run's stamp, are visible before the register leaves the hand-off state.
        Volatile.Write(ref _run, next);
        return HandOff.Done;
    }

    /// <summary>
    /// Tick side: the register, read once BEFORE the ready queue, so a run installed after a hand-off is never taken ahead of the queued one.
    /// </summary>
    public long Read() => Volatile.Read(ref _run);

    /// <summary>Tick side: the oldest ready run, once the ring has been drained past its stamp. Removed with <see cref="TakeReady"/>.</summary>
    public bool TryPeekReady(long drainedPosition, out ushort first, out ushort last)
    {
        first = last = 0;
        var tail = _readyTail;
        if (tail == Volatile.Read(ref _readyHead))
        {
            return false;
        }

        var at = 2 * (int)((uint)tail % SessionIngress.ReadyRunCapacity);
        if (_readyRuns[at + 1] > drainedPosition)
        {
            return false;
        }

        first = (ushort)_readyRuns[at];
        last = (ushort)(_readyRuns[at] >> 16);
        return true;
    }

    /// <summary>Tick side: removes the run <see cref="TryPeekReady"/> returned.</summary>
    public void TakeReady() => Volatile.Write(ref _readyTail, unchecked(_readyTail + 1));

    /// <summary>Tick side: takes the register's run, once the ring has been drained past the point its last refusal was added at.</summary>
    public bool TryTake(long drainedPosition, out ushort first, out ushort last) => TryTake(Read(), drainedPosition, out first, out last);

    /// <summary>
    /// Tick side: takes the run read as <paramref name="snapshot"/>, once the ring has been drained past its stamp. The run is frozen first (review 4):
    /// marked closed with a CAS, so no refusal extends it any more — a later one hands it to the ready queue and starts a new run. A run that cannot be
    /// taken yet (its last refusal was added after the ring drain) stays frozen, and is taken at a coming drain from the register or the ready queue,
    /// instead of being extended for as long as refusals keep arriving.
    /// </summary>
    public bool TryTake(long snapshot, long drainedPosition, out ushort first, out ushort last)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            first = (ushort)snapshot;
            last = (ushort)(snapshot >> 16);
            if ((snapshot & RunValid) == 0 || (snapshot & RunHandoff) != 0)
            {
                return false;
            }

            var frozen = snapshot | RunClosed;
            if (frozen != snapshot && Interlocked.CompareExchange(ref _run, frozen, snapshot) != snapshot)
            {
                // Extended or handed off in between: once more against the new value.
                snapshot = Read();
                continue;
            }

            // Frozen: the stamp now belongs to `last` (or is newer, from an extension that lost to the freeze — only ever conservative).
            if (Volatile.Read(ref _stamp) > drainedPosition)
            {
                return false;
            }

            // A transport handing the frozen run off in between makes the exchange fail; it is then in the ready queue for a coming drain.
            return Interlocked.CompareExchange(ref _run, 0, frozen) == frozen;
        }

        first = last = 0;
        return false;
    }

    /// <summary>Tick side: keeps a taken run whose ACK pair did not fit the log, for the next drain.</summary>
    public void Defer(ushort first, ushort last) => _deferredRun = RunValid | ((long)last << 16) | first;

    /// <summary>Tick side: the deferred run, if any.</summary>
    public bool TryGetDeferred(out ushort first, out ushort last)
    {
        first = (ushort)_deferredRun;
        last = (ushort)(_deferredRun >> 16);
        return (_deferredRun & RunValid) != 0;
    }

    /// <summary>Tick side: forgets the deferred run once delivered.</summary>
    public void ClearDeferred() => _deferredRun = 0;

    /// <summary>
    /// Tick side: the first seq of the oldest run not yet delivered — the deferred run, else the ready queue's head (stamp or not), else the register's run.
    /// </summary>
    public bool TryGetOldestUndelivered(out ushort first)
    {
        if (TryGetDeferred(out first, out _) || TryPeekReady(long.MaxValue, out first, out _))
        {
            return true;
        }

        var current = Read();
        first = (ushort)current;
        return (current & RunValid) != 0;
    }

    private enum HandOff
    {
        Done,
        QueueFull,
        Changed,
    }
}
