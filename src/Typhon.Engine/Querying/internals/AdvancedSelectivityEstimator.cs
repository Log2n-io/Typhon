// unset

using System;
using System.Runtime.CompilerServices;

namespace Typhon.Engine.Internals;

/// <summary>
/// Selectivity estimator that leverages MCV, Histogram, and B+Tree statistics in a priority chain:
/// <list type="bullet">
///   <item><b>Equality (==, !=):</b> MCV exact lookup → B+Tree point seek fallback</item>
///   <item><b>Range (&gt;, &gt;=, &lt;, &lt;=):</b> Histogram range estimation → uniform distribution fallback</item>
/// </list>
/// Replaces the former BasicSelectivityEstimator and HistogramSelectivityEstimator (both removed).
/// Gracefully degrades to B+Tree/uniform when no statistics are available.
/// </summary>
internal sealed class AdvancedSelectivityEstimator : ISelectivityEstimator
{
    public static readonly AdvancedSelectivityEstimator Instance = new();

    private AdvancedSelectivityEstimator() { }

    public long EstimateCardinality(IndexStatistics[] fieldStats, int fieldIndex, CompareOp op, long threshold)
    {
        // Phase 7: Query:Estimate span — covers selectivity estimation for one predicate.
        var estimateScope = TyphonEvent.BeginQueryEstimate((ushort)Math.Min(fieldIndex, ushort.MaxValue), 0);
        try
        {
            var result = EstimateCardinalityCore(fieldStats, fieldIndex, op, threshold);
            estimateScope.Cardinality = result;
            return result;
        }
        finally
        {
            estimateScope.Dispose();
        }
    }

    private static long EstimateCardinalityCore(IndexStatistics[] fieldStats, int fieldIndex, CompareOp op, long threshold)
    {
        var stats = fieldStats[fieldIndex];
        var entryCount = stats.EntryCount;
        if (entryCount == 0)
        {
            return 0;
        }

        // Total entity count: for AllowMultiple indexes, prefer histogram's TotalCount (entities, not keys)
        var histogram = stats.Histogram;
        int total = (stats.Index.AllowMultiple && histogram != null) ? histogram.TotalCount : entryCount;

        // Equality never looks at the key range, so it is answered before the bounds are read: MinValue and MaxValue are each a live descent to a B+Tree
        // edge (#1748), and an MCV hit would otherwise pay two of them for an answer that needs neither.
        if (op is CompareOp.Equal or CompareOp.NotEqual)
        {
            var eq = EstimateEquality(stats, stats.MostCommonValues, threshold);
            return op == CompareOp.Equal ? eq : Math.Max(0, total - eq);
        }

        long min = stats.MinValue;
        long max = stats.MaxValue;
        var keyType = stats.KeyType;

        switch (op)
        {
            case CompareOp.GreaterThan:
                // Float/double: skip ±1 adjustment (bit-level ±1 can cross NaN boundaries).
                // The approximation error is at most 1 entity — negligible for selectivity estimation.
                if (keyType is KeyType.Float or KeyType.Double)
                {
                    return EstimateRange(histogram, total, min, max, threshold, max, keyType);
                }
                return threshold == LargestKey(keyType) ? 0 : EstimateRange(histogram, total, min, max, threshold + 1, max, keyType);

            case CompareOp.GreaterThanOrEqual:
                return EstimateRange(histogram, total, min, max, threshold, max, keyType);

            case CompareOp.LessThan:
                if (keyType is KeyType.Float or KeyType.Double)
                {
                    return EstimateRange(histogram, total, min, max, min, threshold, keyType);
                }
                return threshold == SmallestKey(keyType) ? 0 : EstimateRange(histogram, total, min, max, min, threshold - 1, keyType);

            case CompareOp.LessThanOrEqual:
                return EstimateRange(histogram, total, min, max, min, threshold, keyType);

            default:
                throw new ArgumentOutOfRangeException(nameof(op), op, null);
        }
    }

    /// <summary>
    /// The largest and smallest key of <paramref name="keyType"/> in the B+Tree's long encoding: the bounds past which a strict comparison matches nothing.
    /// A ulong is stored reinterpreted, so its extremes are -1 (<see cref="ulong.MaxValue"/>) and 0 — <see cref="long.MaxValue"/> is 2^63 - 1, a key with
    /// half the range above it.
    /// </summary>
    private static long LargestKey(KeyType keyType) => keyType == KeyType.ULong ? -1L : long.MaxValue;

    /// <inheritdoc cref="LargestKey"/>
    private static long SmallestKey(KeyType keyType) => keyType == KeyType.ULong ? 0L : long.MinValue;

    /// <summary>
    /// Equality estimation chain: MCV exact lookup → B+Tree point seek.
    /// MCV provides O(log K) lookup with exact frequency; B+Tree seek is O(log N) fallback.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long EstimateEquality(IndexStatistics stats, MostCommonValues mcv, long threshold)
    {
        // Priority 1: MCV exact frequency
        if (mcv != null && mcv.TryGetCount(threshold, out long mcvCount))
        {
            return mcvCount;
        }

        // Priority 2: B+Tree point seek
        return ExactEqualityCountDispatch(stats.Index, threshold);
    }

    /// <summary>
    /// Range estimation chain: Histogram → uniform distribution.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long EstimateRange(Histogram histogram, int total, long min, long max, long lo, long hi, KeyType keyType)
    {
        // Priority 1: Histogram, which maps the keys onto the axis it was built on
        if (histogram != null)
        {
            return histogram.EstimateKeyRange(lo, hi);
        }

        // Priority 2: Uniform distribution
        return EstimateUniformRange(total, min, max, lo, hi, keyType);
    }

    /// <summary>
    /// Returns the exact count of entries matching <paramref name="key"/> via B+Tree point lookup.
    /// For unique indexes: 0 or 1. For multi-value indexes: the buffer's TotalCount.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ExactEqualityCountDispatch(IBTreeIndex index, long key)
    {
        if (index is BTreeBase<TransientStore> transientIndex)
        {
            return ExactEqualityCount(transientIndex, key);
        }
        return ExactEqualityCount((BTreeBase<PersistentStore>)index, key);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe long ExactEqualityCount<TStore>(BTreeBase<TStore> index, long key) where TStore : struct, IPageStore
    {
        using var guard = EpochGuard.Enter(index.Segment.Store.EpochManager);
        var accessor = index.Segment.CreateChunkAccessor();
        try
        {
            var buf = stackalloc byte[8];
            *(long*)buf = key;

            if (!index.AllowMultiple)
            {
                var result = index.TryGet(buf, ref accessor);
                return result.IsSuccess ? 1 : 0;
            }

            var multiResult = index.TryGetMultiple(buf, ref accessor);
            if (!multiResult.IsValid)
            {
                return 0;
            }

            var count = multiResult.TotalCount;
            multiResult.Dispose();
            return count;
        }
        finally
        {
            accessor.Dispose();
        }
    }

    /// <summary>
    /// Estimates cardinality assuming uniform distribution in [min, max]. Decodes float/double bit patterns before range arithmetic, and compares every
    /// other key in its type's order (<see cref="Histogram.OrderedKey"/>), so a ulong at or above 2^63 is not read as negative.
    /// </summary>
    private static long EstimateUniformRange(int total, long min, long max, long lo, long hi, KeyType keyType)
    {
        if (keyType is KeyType.Float or KeyType.Double)
        {
            return EstimateUniformRangeFloat(total, min, max, lo, hi, keyType);
        }

        min = Histogram.OrderedKey(min, keyType);
        max = Histogram.OrderedKey(max, keyType);
        lo = Histogram.OrderedKey(lo, keyType);
        hi = Histogram.OrderedKey(hi, keyType);

        if (lo > hi || lo > max || hi < min)
        {
            return 0;
        }

        if (min == max)
        {
            return (lo <= min && min <= hi) ? total : 0;
        }

        lo = Math.Max(lo, min);
        hi = Math.Min(hi, max);

        // In double: a span of more than half the long range (any ulong range crossing 2^63 once ordered, or a long one crossing zero) overflows a long.
        double fullRange = (double)max - min;
        double queryRange = (double)hi - lo;

        return Math.Max(0L, (long)(total * queryRange / fullRange));
    }

    /// <summary>
    /// Float/double specialization: decodes IEEE 754 bit patterns back to double before computing range proportions.
    /// </summary>
    private static long EstimateUniformRangeFloat(int total, long minBits, long maxBits, long loBits, long hiBits, KeyType keyType)
    {
        double dMin = HistogramAxis.Decode(minBits, keyType);
        double dMax = HistogramAxis.Decode(maxBits, keyType);
        double dLo = HistogramAxis.Decode(loBits, keyType);
        double dHi = HistogramAxis.Decode(hiBits, keyType);

        if (dLo > dHi || dLo > dMax || dHi < dMin)
        {
            return 0;
        }

        if (dMin == dMax)
        {
            return (dLo <= dMin && dMin <= dHi) ? total : 0;
        }

        dLo = Math.Max(dLo, dMin);
        dHi = Math.Min(dHi, dMax);

        var fullRange = dMax - dMin;
        var queryRange = dHi - dLo;

        return Math.Max(0L, (long)(total * queryRange / fullRange));
    }
}
