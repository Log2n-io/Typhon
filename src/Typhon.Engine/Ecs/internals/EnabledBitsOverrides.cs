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
        return _overrides.GetOrAdd(entityId, static (_, self) =>
        {
            int count = Interlocked.Increment(ref self._overrideCount);

            // Track peak for diagnostics
            int peak;
            do
            {
                peak = self._peakOverrideCount;
                if (count <= peak)
                {
                    break;
                }
            } while (Interlocked.CompareExchange(ref self._peakOverrideCount, count, peak) != peak);

            // Warn once if override count grows suspiciously large (stale transactions blocking cleanup)
            if (count >= HighWaterMarkWarningThreshold && !self._highWaterMarkWarned)
            {
                self._highWaterMarkWarned = true;
                self.LogHighOverrideCount(count);
            }

            return new EnabledBitsHistory();
        }, this);
    }

    /// <summary>
    /// Prune all entries whose changeTSN is at or below minTSN. Called when MinTSN advances: at every retirement of the tail transaction while an override
    /// exists, whether or not a destroyed entity is due (#1747).
    /// </summary>
    public void Prune(long minTSN)
    {
        // O(1) and allocation-free until the floor passes the lowest stamp a walk can remove: the prune runs at each tail retirement while any override lives.
        if (_overrideCount == 0 || Interlocked.Read(ref _prunableAt) > minTSN)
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
