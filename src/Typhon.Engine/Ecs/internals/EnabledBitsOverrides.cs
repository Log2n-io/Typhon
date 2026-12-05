using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Typhon.Engine.Internals;

/// <summary>
/// Engine-level MVCC override dictionary for EnabledBits.
/// Fast path: when <see cref="_overrideCount"/> == 0, the inline EntityRecord.EnabledBits is correct (zero overhead).
/// Slow path: lookup the entity in the dictionary, resolve at transaction TSN.
/// </summary>
/// <remarks>
/// Keyed by the full <see cref="EntityId"/>, never its <see cref="EntityId.EntityKey"/>: a key is unique within one archetype only, so two archetypes' entities
/// with the same key shared one history and each resolved the other's changes (#1747).
/// </remarks>
internal partial class EnabledBitsOverrides
{
    /// <summary>Threshold above which a warning is logged about stale transactions blocking cleanup.</summary>
    private const int HighWaterMarkWarningThreshold = 10_000;

    private readonly ConcurrentDictionary<EntityId, EnabledBitsHistory> _overrides = new();
    private readonly ILogger _log;

    /// <summary>Number of entities with active overrides. Zero = fast path (no dictionary lookup needed).</summary>
    internal volatile int _overrideCount;

    /// <summary>Peak override count since last prune. Reset on each successful prune.</summary>
    internal volatile int _peakOverrideCount;

    /// <summary>Whether the high-water-mark warning has already been emitted (avoid log spam).</summary>
    private volatile bool _highWaterMarkWarned;

    /// <summary>
    /// The lowest snapshot floor at which <see cref="Prune"/> can remove something: the lowest published stamp no walk has removed yet, or
    /// <see cref="long.MinValue"/> when an abort emptied a history. Below it a prune returns in O(1) without walking (#1747).
    /// </summary>
    /// <remarks>
    /// Only lowered (<see cref="LowerPrunableAt"/>, an interlocked min) except by a walk, which raises it to <see cref="long.MaxValue"/> BEFORE it reads any
    /// history and merges back the lowest stamp it kept. A publish lowers it AFTER stamping its entry: either the walk reads the stamped entry, or the publish's
    /// lowering lands after the walk's reset — no prunable entry is ever left above the gate. Interlocked on both sides: full fences on x64 and arm64.
    /// </remarks>
    private long _prunableAt = long.MaxValue;

    /// <summary>Number of walks <see cref="Prune"/> made. Test seam: a prune at an unchanged floor must not walk.</summary>
    internal int _pruneWalks;

    /// <summary>
    /// The snapshots of the readers the transaction chain does not hold — <see cref="PointInTimeAccessor"/>s — whose floor bounds every prune as the chain's
    /// floor does: a change stamped after such a snapshot is never pruned while it lives (VIS-10). Copy-on-write: replaced under <see cref="_pinsLock"/> when
    /// a reader comes or goes (rare), read lock-free by the prune. A reader moving its snapshot writes only its own pin.
    /// </summary>
    private SnapshotPin[] _pins = [];
    private readonly Lock _pinsLock = new();

    /// <summary>
    /// One unregistered reader's snapshot (<see cref="PointInTimeAccessor"/>): its TSN, which only its owner writes (<see cref="MovePin"/>), and every prune
    /// reads. Padded to keep the TSN alone on its cache line: two readers attaching at once write two pins.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 136)]
    internal sealed class SnapshotPin
    {
        [FieldOffset(64)]
        internal long Tsn = long.MaxValue;

        // The line after the TSN's stays the pin's own, whatever is allocated next.
        [FieldOffset(128)]
        internal long PadEnd;
    }

    /// <summary>A pin for an unregistered reader, holding nothing until <see cref="MovePin"/> sets its snapshot. Once per reader: takes the lock.</summary>
    internal SnapshotPin RegisterPin()
    {
        var pin = new SnapshotPin();
        lock (_pinsLock)
        {
            var grown = new SnapshotPin[_pins.Length + 1];
            _pins.CopyTo(grown, 0);
            grown[^1] = pin;
            Volatile.Write(ref _pins, grown);
        }

        return pin;
    }

    /// <summary>The reader's snapshot moves to <paramref name="tsn"/>, lock-free: its own pin only. Before drawing a TSN, the owner moves it to a bound at or
    /// below that TSN.</summary>
    /// <remarks>
    /// <para>
    /// The ordering, on x64 and arm64. The owner: (1) <c>Interlocked.Exchange</c> of its pin to the counter's current value, (2) the TSN draw, an
    /// <c>Interlocked.Increment</c> of the counter, (3) <c>Interlocked.Exchange</c> of its pin to the TSN. The prune: (a) its floor computed from a read of
    /// the counter (<c>ComputeNextMinTSN</c>), (b) <c>Interlocked.MemoryBarrier</c>, (c) a <c>Volatile.Read</c> of every pin (<see cref="PinFloor"/>).
    /// Interlocked operations are full fences on both architectures (a locked instruction on x64; a barrier-bracketed exclusive pair or LSE atomic on
    /// arm64), so (1) is ordered before (2) and (a) before (c). Store-buffering is the only reordering to fear here and the two fences forbid its outcome:
    /// either (c) sees (1) — the pin is at or below the TSN — or (1) follows (c), so (2) follows (a), the TSN is above the counter value (a) read, and the
    /// prune's floor (at most that value plus one) is at or below the TSN: nothing stamped after the snapshot is under it. A pin (c) reads stale holds the
    /// previous, lower TSN, or long.MaxValue before its first move — the first only delays a prune; the second is the case just argued.
    /// </para>
    /// <para>
    /// (3) may lag: a prune that still sees the provisional value keeps more than it must, never less.
    /// </para>
    /// </remarks>
    internal static void MovePin(SnapshotPin pin, long tsn) => Interlocked.Exchange(ref pin.Tsn, tsn);

    /// <summary>The reader is gone: its pin no longer bounds the prune.</summary>
    internal void UnregisterPin(SnapshotPin pin)
    {
        Interlocked.Exchange(ref pin.Tsn, long.MaxValue);
        lock (_pinsLock)
        {
            var pins = _pins;
            var index = Array.IndexOf(pins, pin);
            if (index < 0)
            {
                return;
            }

            var shrunk = new SnapshotPin[pins.Length - 1];
            Array.Copy(pins, 0, shrunk, 0, index);
            Array.Copy(pins, index + 1, shrunk, index, pins.Length - index - 1);
            Volatile.Write(ref _pins, shrunk);
        }
    }

    /// <summary>The lowest TSN any live pin holds, <see cref="long.MaxValue"/> with none: a lock-free scan of the pins.</summary>
    private long PinFloor()
    {
        var floor = long.MaxValue;
        foreach (var pin in Volatile.Read(ref _pins))
        {
            var tsn = Volatile.Read(ref pin.Tsn);
            floor = tsn < floor ? tsn : floor;
        }

        return floor;
    }

    /// <summary>
    /// Whether a prune at a floor no higher than <paramref name="floorBound"/> could remove something: a cheap, fence-free upper bound for a dispose to ask
    /// before it computes the real floor. A stale answer only delays a prune or costs one empty floor computation.
    /// </summary>
    internal bool PruneMayRemove(long floorBound)
    {
        if (_overrideCount == 0)
        {
            return false;
        }

        var prunableAt = Volatile.Read(ref _prunableAt);
        if (prunableAt > floorBound)
        {
            return false;
        }

        return _pins.Length == 0 || prunableAt <= PinFloor();
    }

    internal EnabledBitsOverrides(ILogger log = null) => _log = log;

    /// <summary>
    /// Resolve the EnabledBits for an entity at the given transaction TSN.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort ResolveEnabledBits(EntityId entityId, ushort inlineBits, long txTsn, CommitCardTable cards)
    {
        // Fast path: no overrides exist anywhere → use inline bits
        if (_overrideCount == 0)
        {
            return inlineBits;
        }

        // Check if this specific entity has overrides
        if (!_overrides.TryGetValue(entityId, out var history))
        {
            return inlineBits;
        }

        return history.ResolveAt(txTsn, inlineBits, cards);
    }

    /// <summary>
    /// A commit's EnabledBits change, in its PREPARE (VIS-10): pending under its owner until <see cref="Publish"/>. Every change is recorded — a reader that
    /// begins between the commit point and the publish needs it whatever was alive at PREPARE.
    /// </summary>
    public void AddPending(EntityId entityId, long owner, ushort oldBits, ushort newBits)
    {
        // A history retired by a concurrent prune refuses the change; the prune removes it, and the retry records into its replacement.
        while (!HistoryOf(entityId).AddPending(owner, oldBits, newBits))
        {
            Thread.Yield();
        }
    }

    /// <summary>The owner's pending change of <paramref name="entityId"/> takes its commit stamp, at publish.</summary>
    public void Publish(EntityId entityId, long owner, long stamp)
    {
        if (_overrides.TryGetValue(entityId, out var history))
        {
            history.Publish(owner, stamp);
            LowerPrunableAt(stamp);
        }
    }

    /// <summary>An aborted commit's pending change of <paramref name="entityId"/> is dropped.</summary>
    public void RemovePending(EntityId entityId, long owner)
    {
        if (_overrides.TryGetValue(entityId, out var history) && history.RemovePending(owner))
        {
            LowerPrunableAt(long.MinValue);   // emptied by the abort: the next prune removes it, whatever the floor
        }
    }

    private void LowerPrunableAt(long floor)
    {
        var current = Interlocked.Read(ref _prunableAt);
        while (floor < current)
        {
            var seen = Interlocked.CompareExchange(ref _prunableAt, floor, current);
            if (seen == current)
            {
                return;
            }

            current = seen;
        }
    }

    private EnabledBitsHistory HistoryOf(EntityId entityId)
    {
        while (true)
        {
            if (_overrides.TryGetValue(entityId, out var existing))
            {
                return existing;
            }

            // Counted only by the thread whose history went in. GetOrAdd's factory runs on every racing thread and counted each, so the count never got
            // back to zero: no fast path, and a prune due on every dispose for the life of the engine.
            var created = new EnabledBitsHistory();
            HistoryRaceProbeForTest?.Invoke(entityId);
            if (!_overrides.TryAdd(entityId, created))
            {
                continue;
            }

            CountAdded();
            return created;
        }
    }

    /// <summary>Test seam: runs between a history's creation and its insertion — a racing thread's insertion of the same key, staged on one thread.</summary>
    internal Action<EntityId> HistoryRaceProbeForTest;

    private void CountAdded()
    {
        int count = Interlocked.Increment(ref _overrideCount);

        // Track peak for diagnostics
        int peak;
        do
        {
            peak = _peakOverrideCount;
            if (count <= peak)
            {
                break;
            }
        } while (Interlocked.CompareExchange(ref _peakOverrideCount, count, peak) != peak);

        // Warn once if override count grows suspiciously large (stale transactions blocking cleanup)
        if (count >= HighWaterMarkWarningThreshold && !_highWaterMarkWarned)
        {
            _highWaterMarkWarned = true;
            LogHighOverrideCount(count);
        }
    }

    /// <summary>
    /// Prune all entries whose changeTSN is at or below minTSN. Called when MinTSN advances: at every retirement of the tail transaction while an override
    /// exists, whether or not a destroyed entity is due (#1747).
    /// </summary>
    public void Prune(long minTSN)
    {
        // O(1) and allocation-free until the floor passes the lowest stamp a walk can remove: the prune runs at each tail retirement while any override lives.
        if (!PruneMayRemove(minTSN))
        {
            return;
        }

        // The unregistered readers bound the floor too, read after a full fence that follows the caller's computation of minTSN (see MovePin): a
        // point-in-time snapshot older than the chain's floor keeps every change stamped after it.
        Interlocked.MemoryBarrier();
        var pinFloor = PinFloor();
        if (pinFloor < minTSN)
        {
            minTSN = pinFloor;
        }

        if (Interlocked.Read(ref _prunableAt) > minTSN)
        {
            return;
        }

        // Reset before reading any history (see _prunableAt); a concurrent prune then sees the gate closed and leaves the walk to this one.
        Interlocked.Exchange(ref _prunableAt, long.MaxValue);
        Interlocked.Increment(ref _pruneWalks);

        List<EntityId> toRemove = null;
        var minKept = long.MaxValue;
        var walked = false;
        try
        {
            foreach (var kvp in _overrides)
            {
                if (kvp.Value.TryPrune(minTSN, out var kept))
                {
                    (toRemove ??= []).Add(kvp.Key);
                }
                else if (kept < minKept)
                {
                    minKept = kept;
                }
            }

            walked = true;
        }
        finally
        {
            // A walk cut short has not seen every history: the gate stays open for the next prune.
            LowerPrunableAt(walked ? minKept : long.MinValue);
        }

        if (toRemove == null)
        {
            return;
        }

        foreach (var key in toRemove)
        {
            // Only the history the prune retired: a replacement a concurrent change created under the same key stays.
            if (_overrides.TryGetValue(key, out var retired) && retired.Count == 0
                && _overrides.TryRemove(new KeyValuePair<EntityId, EnabledBitsHistory>(key, retired)))
            {
                // Clamp to 0 — concurrent Record() may have incremented between our TryPrune and TryRemove
                int prev;
                do
                {
                    prev = _overrideCount;
                    if (prev <= 0)
                    {
                        break;
                    }
                } while (Interlocked.CompareExchange(ref _overrideCount, prev - 1, prev) != prev);
            }
        }

        // Reset peak tracking and re-arm warning after successful prune
        _peakOverrideCount = _overrideCount;
        if (_overrideCount < HighWaterMarkWarningThreshold)
        {
            _highWaterMarkWarned = false;
        }
    }

    [LoggerMessage(LogLevel.Warning,
        "EnabledBitsOverrides: {count} entities have active overrides — long-running transactions may be blocking cleanup. " +
        "Consider reducing transaction lifetime or Enable/Disable frequency.")]
    private partial void LogHighOverrideCount(int count);
}
