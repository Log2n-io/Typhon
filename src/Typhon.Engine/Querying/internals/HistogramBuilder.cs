// unset

using System;

namespace Typhon.Engine.Internals;

/// <summary>
/// Accumulates B+Tree long-encoded keys into a <see cref="Histogram"/>. The single place that turns raw keys into buckets: it maps them through a
/// <see cref="HistogramAxis"/> and buckets them with <see cref="Histogram.BucketOf"/>, so every producer — the background rebuild and
/// <see cref="IndexStatistics.RebuildHistogram"/> — lands in the coordinate system the estimator queries (#1750). Producers keep their own scan strategy,
/// key weights and sampling; only the encoding and the bucket geometry are shared.
/// </summary>
internal sealed class HistogramBuilder
{
    private readonly HistogramAxis _axis;
    private readonly long _minKey;
    private readonly long _maxKey;
    private readonly long _min;
    private readonly long _max;
    private readonly long _width;
    private readonly int[] _counts = new int[Histogram.BucketCount];

    /// <summary>Starts a histogram spanning the B+Tree's live [<paramref name="rawMin"/>, <paramref name="rawMax"/>], in the tree's long encoding.</summary>
    public HistogramBuilder(long rawMin, long rawMax, KeyType keyType)
    {
        _axis = HistogramAxis.For(rawMin, rawMax, keyType);
        _minKey = rawMin;
        _maxKey = rawMax;
        _min = _axis.ToCoordinate(rawMin);
        _max = _axis.ToCoordinate(rawMax);
        _width = Histogram.ComputeBucketWidth(_min, _max);
    }

    /// <summary>Counts <paramref name="weight"/> entities at <paramref name="rawKey"/> (the tree's long encoding).</summary>
    public void Add(long rawKey, int weight = 1) => _counts[Histogram.BucketOf(_axis.ToCoordinate(rawKey), _min, _max, _width)] += weight;

    /// <summary>
    /// Publishes the histogram, multiplying every bucket by <paramref name="scaleFactor"/> when it is above 1 (a sampled scan). The builder must not be
    /// reused after an unscaled build: the histogram takes its bucket array.
    /// </summary>
    public Histogram Build(double scaleFactor = 1.0)
    {
        var counts = _counts;
        if (scaleFactor > 1.0)
        {
            counts = new int[Histogram.BucketCount];
            for (int b = 0; b < Histogram.BucketCount; b++)
            {
                counts[b] = Math.Max(0, (int)(_counts[b] * scaleFactor));
            }
        }

        int total = 0;
        for (int b = 0; b < Histogram.BucketCount; b++)
        {
            total += counts[b];
        }

        return new Histogram(_axis, _minKey, _maxKey, _min, _max, counts, total);
    }
}
