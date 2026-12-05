// unset

using System;
using System.Runtime.CompilerServices;

namespace Typhon.Engine.Internals;

/// <summary>
/// Equi-width histogram for selectivity estimation. Each histogram has <see cref="BucketCount"/> buckets spanning [<see cref="MinValue"/>,
/// <see cref="MaxValue"/>]. Bucket lookup is O(1).
/// </summary>
/// <remarks>
/// <para>Memory footprint: ~1.6 KB per indexed field (100 × 4-byte ints + metadata).</para>
/// <para>
/// <b>Coordinate system.</b> <see cref="MinValue"/>, <see cref="MaxValue"/> and every value passed to <see cref="GetBucket"/> and <see cref="EstimateRange"/>
/// are <i>coordinates</i> on the histogram's <see cref="Axis"/>, not B+Tree keys. Callers holding keys use
/// <see cref="EstimateKeyRange"/>, which maps them through the same axis the histogram was built on; every producer builds through
/// <see cref="HistogramBuilder"/>. The background rebuild, <see cref="IndexStatistics.RebuildHistogram"/> (tsh) and the estimator therefore agree on one
/// coordinate system and one bucket geometry (#1750 — the tsh path used to bucket raw float bits, and its range estimates were off by orders of magnitude).
/// </para>
/// </remarks>
internal class Histogram
{
    internal const int BucketCount = 100;

    public long MinValue { get; }
    public long MaxValue { get; }
    public int TotalCount { get; }
    internal int[] BucketCounts { get; }

    /// <summary>Width of each bucket. Zero when all keys have the same value (degenerate case).</summary>
    internal long BucketWidth { get; }

    /// <summary>How B+Tree keys map onto <see cref="MinValue"/>..<see cref="MaxValue"/>.</summary>
    internal HistogramAxis Axis { get; }

    /// <summary>The B+Tree keys (long encoding) the histogram spans — what <see cref="MinValue"/> and <see cref="MaxValue"/> are the coordinates of.</summary>
    internal long MinKey { get; }

    /// <inheritdoc cref="MinKey"/>
    internal long MaxKey { get; }

    /// <summary>
    /// Builds a histogram over the identity axis of signed keys, where coordinates and keys coincide. Producers of any other key type go through
    /// <see cref="HistogramBuilder"/>, which picks the axis and buckets for them.
    /// </summary>
    internal Histogram(long min, long max, int[] bucketCounts, int totalCount) : this(default, min, max, min, max, bucketCounts, totalCount)
    {
    }

    /// <summary>A histogram over <paramref name="axis"/>: <paramref name="min"/>/<paramref name="max"/> are the coordinates of the keys it spans.</summary>
    internal Histogram(HistogramAxis axis, long minKey, long maxKey, long min, long max, int[] bucketCounts, int totalCount)
    {
        Axis = axis;
        MinKey = minKey;
        MaxKey = maxKey;
        MinValue = min;
        MaxValue = max;
        BucketCounts = bucketCounts;
        TotalCount = totalCount;
        BucketWidth = ComputeBucketWidth(min, max);
    }

    /// <summary>Estimates the entries whose key lies in [<paramref name="lo"/>, <paramref name="hi"/>], both in the B+Tree's long encoding.</summary>
    public long EstimateKeyRange(long lo, long hi) => EstimateRange(Axis.ToCoordinate(lo), Axis.ToCoordinate(hi));

    /// <summary>
    /// Maps a B+Tree long-encoded key onto a signed long in its type's order. Float, double and ulong go through <see cref="OrderedKeyEncoding"/>
    /// (IEEE-aware for floating point; sign-flipped for ulong, so 2^63 and above sort after the smaller values); every other key's long encoding —
    /// sign-extended or zero-extended — already sorts in its type's order.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long OrderedKey(long rawBits, KeyType keyType)
        => keyType is KeyType.Float or KeyType.Double or KeyType.ULong ? OrderedKeyEncoding.Encode(rawBits, keyType) : rawBits;

    /// <summary>
    /// Bucket width for the coordinate range [<paramref name="min"/>, <paramref name="max"/>]; zero when it is a single value. Unsigned subtraction handles
    /// ranges spanning the signed long boundary (e.g. order-preserving bit patterns); the result always fits in long because the largest unsigned range
    /// divided by <see cref="BucketCount"/> is ≤ 2^64 / 100 ≈ 1.8e17 &lt; long.MaxValue.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long ComputeBucketWidth(long min, long max) => (max == min) ? 0 : Math.Max(1L, (long)(((ulong)max - (ulong)min) / BucketCount));

    /// <summary>
    /// The 0-based bucket of coordinate <paramref name="value"/> in a histogram of geometry (<paramref name="min"/>, <paramref name="max"/>,
    /// <paramref name="width"/>), clamped to [0, BucketCount-1]. A value outside the range lands in the nearest edge bucket — a sampled build reads its bounds
    /// before scanning, so a key inserted meanwhile can fall outside them.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int BucketOf(long value, long min, long max, long width)
    {
        if (width == 0)
        {
            return 0;
        }

        // Bounds check using signed comparison (coordinates are signed-ordered).
        if (value < min)
        {
            return 0;
        }
        if (value > max)
        {
            return BucketCount - 1;
        }

        // Unsigned subtraction: correctly computes distance even when min is negative and value is positive (signed difference would overflow).
        var bucket = (long)(((ulong)value - (ulong)min) / (ulong)width);
        return (int)Math.Min(bucket, BucketCount - 1);
    }

    /// <summary>Returns the 0-based bucket index for coordinate <paramref name="value"/>, clamped to [0, BucketCount-1].</summary>
    public int GetBucket(long value) => BucketOf(value, MinValue, MaxValue, BucketWidth);

    /// <summary>
    /// Estimates the number of entries in [<paramref name="lo"/>, <paramref name="hi"/>] — both bounds inclusive — using linear interpolation for boundary
    /// buckets and full counts for interior buckets.
    /// </summary>
    public long EstimateRange(long lo, long hi)
    {
        if (TotalCount == 0 || lo > hi)
        {
            return 0;
        }

        // Degenerate: all keys have the same value
        if (BucketWidth == 0)
        {
            return (lo <= MinValue && MinValue <= hi) ? TotalCount : 0;
        }

        var loBucket = GetBucket(lo);
        var hiBucket = GetBucket(hi);

        // Interpolation measures half-open spans, so the inclusive upper bound ends one coordinate later. Treating hi as exclusive dropped the whole of an
        // integer key sitting at its bucket's start: over keys {10, 90}, `> 10` counted none of the rows at 90.
        var hiEnd = hi == long.MaxValue ? hi : hi + 1;

        if (loBucket == hiBucket)
        {
            return Math.Max(1, Interpolate(loBucket, lo, hiEnd));
        }

        long estimate = Interpolate(loBucket, lo, hiEnd);
        for (var i = loBucket + 1; i < hiBucket; i++)
        {
            estimate += BucketCounts[i];
        }
        estimate += Interpolate(hiBucket, lo, hiEnd);

        return estimate;
    }

    /// <summary>
    /// The share of bucket <paramref name="bucket"/>'s count lying in [<paramref name="from"/>, <paramref name="to"/>), interpolated linearly over the
    /// bucket's span. The last bucket runs to <see cref="MaxValue"/>: the width is rounded down, so the range can exceed BucketCount × BucketWidth, and the
    /// keys past the last full width are counted there. In double: a bucket can be 2^52 / 100 coordinates wide (linear float axis) or ~2^64 / 100 (a full
    /// ulong range), where <c>count * overlap</c> in long overflows at a few hundred thousand — or a few dozen — entities.
    /// </summary>
    private long Interpolate(int bucket, long from, long to)
    {
        long start = BucketStartValue(bucket);
        long end = bucket < BucketCount - 1 ? BucketStartValue(bucket + 1) : MaxValue == long.MaxValue ? MaxValue : MaxValue + 1;
        long lo = SignedMax(from, start);
        long hi = SignedMin(to, end);
        if (hi <= lo)
        {
            return 0;
        }

        // Unsigned distances: a span can cross the signed long boundary (order-preserving double encoding).
        return (long)(BucketCounts[bucket] * (double)((ulong)hi - (ulong)lo) / ((ulong)end - (ulong)start));
    }

    /// <summary>
    /// Computes the start value of bucket <paramref name="bucket"/> using unsigned arithmetic.
    /// Handles ranges that span the signed long boundary without overflow.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long BucketStartValue(int bucket) => (long)((ulong)MinValue + (ulong)bucket * (ulong)BucketWidth);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SignedMin(long a, long b) => a < b ? a : b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SignedMax(long a, long b) => a > b ? a : b;

}

/// <summary>
/// Maps B+Tree long-encoded keys onto a <see cref="Histogram"/>'s coordinates. Integer keys use <see cref="Histogram.OrderedKey"/> (identity, or the sign
/// flip that orders a <c>ulong</c> unsigned). Float/double keys are mapped <i>linearly in value</i> over the live [min, max]: equi-width buckets then cut the
/// numeric range evenly, as the uniform fallback does. Over the order-preserving bit pattern they did not — a range crossing zero spans ~2^63 coordinates, so
/// -2 and +1..4 fell into opposite edge buckets and <c>C &gt;= 1.0</c> estimated 18 of 192 rows. A range with no finite, positive, scalable width — an
/// index whose min or max key is NaN or infinite, a single value, or a span too narrow to scale — falls back to the bit order, which stays monotonic for
/// every value (NaN at the bottom, where the B+Tree sorts it) but brings back the coarse buckets across zero. Only the edge keys decide: the bounds are
/// read before the scan, so the finite extremes behind a NaN or infinity are not known when the axis is chosen.
/// </summary>
internal readonly struct HistogramAxis
{
    /// <summary>Coordinates spanned by a linear axis between the live min and max: 2^52, below double's exact-integer limit.</summary>
    private const double LinearSpan = 4503599627370496.0;

    /// <summary>Linear coordinates are clamped to ±2^62 so a far-out query bound (or an infinity) stays inside the histogram's unsigned arithmetic.</summary>
    private const double LinearClamp = 4611686018427387904.0;

    private readonly KeyType _keyType;
    private readonly bool _linear;
    private readonly double _min;
    private readonly double _scale;

    private HistogramAxis(KeyType keyType, bool linear, double min, double scale)
    {
        _keyType = keyType;
        _linear = linear;
        _min = min;
        _scale = scale;
    }

    /// <summary>The axis for keys of <paramref name="keyType"/> whose live range is [<paramref name="rawMin"/>, <paramref name="rawMax"/>].</summary>
    public static HistogramAxis For(long rawMin, long rawMax, KeyType keyType)
    {
        if (keyType is KeyType.Float or KeyType.Double)
        {
            double min = Decode(rawMin, keyType);
            double range = Decode(rawMax, keyType) - min;
            double scale = LinearSpan / range;
            if (double.IsFinite(range) && range > 0 && double.IsFinite(scale))
            {
                return new HistogramAxis(keyType, true, min, scale);
            }
        }

        return new HistogramAxis(keyType, false, 0, 0);
    }

    /// <summary>The coordinate of <paramref name="rawKey"/> (the B+Tree's long encoding). Monotonic in the key type's order.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long ToCoordinate(long rawKey)
    {
        if (!_linear)
        {
            // A NaN compares below every number (Comparer<float>.Default, the B+Tree's order); its bit pattern would put a positive-payload NaN above +Inf.
            return _keyType is KeyType.Float or KeyType.Double && double.IsNaN(Decode(rawKey, _keyType))
                ? long.MinValue
                : Histogram.OrderedKey(rawKey, _keyType);
        }

        double c = (Decode(rawKey, _keyType) - _min) * _scale;
        if (double.IsNaN(c))
        {
            // Same order as above: the bottom of the axis.
            return -(long)LinearClamp;
        }

        return (long)Math.Round(Math.Clamp(c, -LinearClamp, LinearClamp));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double Decode(long rawBits, KeyType keyType)
    {
        if (keyType == KeyType.Float)
        {
            var bits = (int)rawBits;
            return Unsafe.As<int, float>(ref bits);
        }

        return Unsafe.As<long, double>(ref rawBits);
    }
}
