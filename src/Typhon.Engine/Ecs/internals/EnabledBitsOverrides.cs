using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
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
    /// floor does: a change stamped after such a snapshot is never pruned while it lives (VIS-10). Guarded by itself.
    /// </summary>
    private readonly List<SnapshotPin> _pins = [];

    /// <summary>The lowest TSN among <see cref="_pins"/>, <see cref="long.MaxValue"/> with none. Published with an interlocked exchange under the lock.</summary>
    private long _pinFloor = long.MaxValue;

    /// <summary>One unregistered reader's snapshot (<see cref="PointInTimeAccessor"/>): its TSN, which only the owner moves, through <see cref="MovePin"/>.</summary>
    internal sealed class SnapshotPin
    {
        internal long Tsn = long.MaxValue;
    }

    /// <summary>A pin for an unregistered reader, holding nothing until <see cref="MovePin"/> sets its snapshot.</summary>
    internal SnapshotPin RegisterPin()
    {
        var pin = new SnapshotPin();
        lock (_pins)
        {
            _pins.Add(pin);
        }

        return pin;
    }

    /// <summary>The reader's snapshot moves to <paramref name="tsn"/>. Before drawing a new TSN, its owner moves the pin to a bound at or below it.</summary>
    /// <remarks>
    /// A prune reads <see cref="_pinFloor"/> with a full fence after its floor was computed from the TSN counter. The owner moves the pin (an interlocked
    /// exchange) BEFORE it draws its TSN (an interlocked increment): either the prune sees the pin, or the draw came after the prune read the counter, and the
    /// prune's floor is at or below the new TSN — no change stamped after it can be pruned.
    /// </remarks>
    internal void MovePin(SnapshotPin pin, long tsn)
    {
        lock (_pins)
        {
            pin.Tsn = tsn;
            PublishPinFloor();
        }
    }

    /// <summary>The reader is gone: its pin no longer bounds the prune.</summary>
    internal void UnregisterPin(SnapshotPin pin)
    {
        lock (_pins)
        {
            _pins.Remove(pin);
            PublishPinFloor();
        }
    }

    private void PublishPinFloor()
    {
        var floor = long.MaxValue;
        foreach (var p in _pins)
        {
            floor = p.Tsn < floor ? p.Tsn : floor;
        }

        Interlocked.Exchange(ref _pinFloor, floor);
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

        var pinFloor = Volatile.Read(ref _pinFloor);
        return Volatile.Read(ref _prunableAt) <= (pinFloor < floorBound ? pinFloor : floorBound);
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

        // The unregistered readers bound the floor too, read with a full fence after the caller computed minTSN (see MovePin): a point-in-time snapshot
        // older than the chain's floor keeps every change stamped after it.
        var pinFloor = Interlocked.Read(ref _pinFloor);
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
