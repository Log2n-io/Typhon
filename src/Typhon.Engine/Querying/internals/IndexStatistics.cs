// unset

using System;
using System.Runtime.CompilerServices;

namespace Typhon.Engine.Internals;

/// <summary>
/// Per-index statistics for selectivity estimation. Basic counts (<see cref="EntryCount"/>, <see cref="MinValue"/>, <see cref="MaxValue"/>) are read
/// live from the B+Tree metadata at zero maintenance cost. The optional <see cref="Histogram"/> provides finer-grained distribution data when rebuilt
/// explicitly — including an accurate total entity count for AllowMultiple indexes (see <see cref="Histogram.TotalCount"/>).
/// </summary>
internal class IndexStatistics
{
    private readonly IBTreeIndex _index;

    public IndexStatistics(IBTreeIndex index)
    {
        _index = index;
        KeyType = DeriveKeyType(index);
    }

    /// <summary>
    /// The <see cref="KeyType"/> of the underlying B+Tree, derived from its runtime generic type.
    /// Used by selectivity estimators to decode float/double bit-pattern encodings correctly.
    /// </summary>
    public KeyType KeyType { get; }

    private static KeyType DeriveKeyType(IBTreeIndex index) => index switch
    {
        BTree<byte, PersistentStore> or BTree<byte, TransientStore> => KeyType.Byte,
        BTree<sbyte, PersistentStore> or BTree<sbyte, TransientStore> => KeyType.SByte,
        BTree<short, PersistentStore> or BTree<short, TransientStore> => KeyType.Short,
        BTree<ushort, PersistentStore> or BTree<ushort, TransientStore> => KeyType.UShort,
        BTree<char, PersistentStore> or BTree<char, TransientStore> => KeyType.UShort,
        BTree<int, PersistentStore> or BTree<int, TransientStore> => KeyType.Int,
        BTree<uint, PersistentStore> or BTree<uint, TransientStore> => KeyType.UInt,
        BTree<float, PersistentStore> or BTree<float, TransientStore> => KeyType.Float,
        BTree<double, PersistentStore> or BTree<double, TransientStore> => KeyType.Double,
        BTree<long, PersistentStore> or BTree<long, TransientStore> => KeyType.Long,
        // #676: the ULong trees are genuinely ulong-keyed now, so this arm reports what the planner's other half
        // (QueryResolverHelper.MapFieldTypeToKeyType) has always reported for the field. The two used to disagree about the same index.
        BTree<ulong, PersistentStore> or BTree<ulong, TransientStore> => KeyType.ULong,
        String64BTree<PersistentStore> or String64BTree<TransientStore> => KeyType.String64,
        _ => KeyType.Long
    };

    /// <summary>Whether this index has a key type supported by statistics (MCV, Histogram).</summary>
    internal bool SupportsStatistics => KeyType != KeyType.String64;

    /// <summary>
    /// Number of leaf entries in the B+Tree, read live. For unique indexes this equals the entity count.
    /// For AllowMultiple indexes this is the number of <b>distinct keys</b>, not entities — use
    /// <see cref="Histogram"/>.<see cref="Histogram.TotalCount"/> for an accurate entity count after rebuild.
    /// </summary>
    public int EntryCount => _index.EntryCount;

    /// <summary>Minimum key encoded as long (same encoding as <see cref="QueryResolverHelper.EncodeThreshold"/>).</summary>
    public long MinValue => _index.GetMinKeyAsLong();

    /// <summary>Maximum key encoded as long.</summary>
    public long MaxValue => _index.GetMaxKeyAsLong();

    /// <summary>
    /// Top-K most common values with frequencies. Null until statistics are rebuilt.
    /// Volatile for atomic reference swap by <see cref="StatisticsRebuilder"/>.
    /// </summary>
    public volatile MostCommonValues MostCommonValues;

    /// <summary>
    /// Exact number of distinct keys, read live: the B+Tree holds one leaf entry per distinct key, for a unique and an AllowMultiple index alike. Zero for
    /// an empty index; a sparse index counts only the keys it stores. Replaces the HyperLogLog sketch the statistics rebuild used to maintain (#1749): an
    /// approximation of a count the index already keeps exactly, rebuilt at a cost on every pass.
    /// </summary>
    public long DistinctValues => _index.EntryCount;

    /// <summary>
    /// Optional equi-width histogram. Null until statistics are rebuilt.
    /// Volatile for atomic reference swap by <see cref="StatisticsRebuilder"/>.
    /// </summary>
    public volatile Histogram Histogram;

    /// <summary>The underlying B+Tree index.</summary>
    internal IBTreeIndex Index => _index;

    /// <summary>
    /// Rebuilds the histogram by scanning all leaf entries in the B+Tree.
    /// Cold path — acceptable to use type-switch dispatch.
    /// </summary>
    /// <remarks>
    /// <b>Scalability warning:</b> This performs a full O(N) leaf scan. Acceptable for Phase 2 (explicit, infrequent calls)
    /// but must be replaced with a scalable approach (sampling, incremental, or background streaming) before 1.0.
    /// See Phase 4 note in <c>claude/design/Querying/ViewSystem/phase-2.md</c>.
    /// </remarks>
    public void RebuildHistogram()
    {
        if (_index.EntryCount == 0)
        {
            Histogram = null;
            return;
        }

        var builder = new HistogramBuilder(_index.GetMinKeyAsLong(), _index.GetMaxKeyAsLong(), KeyType);

        // Type-switch to dispatch into the generic BTree<TKey, PersistentStore>.EnumerateLeaves()
        switch (_index)
        {
            case BTree<sbyte, PersistentStore> tree:
                ScanAndBucket(tree, builder);
                break;
            case BTree<byte, PersistentStore> tree:
                ScanAndBucket(tree, builder);
                break;
            case BTree<short, PersistentStore> tree:
                ScanAndBucket(tree, builder);
                break;
            case BTree<ushort, PersistentStore> tree:
                ScanAndBucket(tree, builder);
                break;
            case BTree<char, PersistentStore> tree:
                ScanAndBucket(tree, builder);
                break;
            case BTree<int, PersistentStore> tree:
                ScanAndBucket(tree, builder);
                break;
            case BTree<uint, PersistentStore> tree:
                ScanAndBucket(tree, builder);
                break;
            case BTree<long, PersistentStore> tree:
                ScanAndBucket(tree, builder);
                break;
            case BTree<ulong, PersistentStore> tree:
                ScanAndBucket(tree, builder);
                break;
            case BTree<float, PersistentStore> tree:
                ScanAndBucket(tree, builder);
                break;
            case BTree<double, PersistentStore> tree:
                ScanAndBucket(tree, builder);
                break;
            default:
                throw new NotSupportedException($"Histogram rebuild not supported for index type {_index.GetType().Name}.");
        }

        Histogram = builder.Build();
    }

    private static unsafe void ScanAndBucket<TKey>(BTree<TKey, PersistentStore> tree, HistogramBuilder builder)
        where TKey : unmanaged
    {
        bool allowMultiple = tree.AllowMultiple;

        using var guard = EpochGuard.Enter(tree.Segment.Store.EpochManager);
        var accessor = allowMultiple ? tree.Segment.CreateChunkAccessor() : default;
        try
        {
            foreach (var kv in tree.EnumerateLeaves())
            {
                // For AllowMultiple indexes, the leaf Value is a VSBS root chunk ID.
                // Read the buffer's TotalCount to weight this key by its actual entity count.
                int weight = 1;
                if (allowMultiple)
                {
                    int bufferRootChunkId = kv.Value;
                    byte* rootAddr = accessor.GetChunkAddress(bufferRootChunkId);
                    weight = Unsafe.AsRef<VariableSizedBufferRootHeader>(rootAddr).TotalCount;
                }

                builder.Add(BTree<TKey, PersistentStore>.KeyToLong(kv.Key), weight);
            }
        }
        finally
        {
            if (allowMultiple)
            {
                accessor.Dispose();
            }
        }
    }
}
