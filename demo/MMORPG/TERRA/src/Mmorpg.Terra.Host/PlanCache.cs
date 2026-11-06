using System.Collections.Concurrent;
using System.Diagnostics;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using Mmorpg.Terra.Props;

namespace Mmorpg.Terra.Host;

/// <summary>A baked chunk as served: the encoded bytes and how long the bake took.</summary>
public sealed record BakedChunk(byte[] Bytes, double BakeMs);

/// <summary>
/// Plans by bundle id, and per plan the chunks baked so far. Instance state only (R5): one per host, injected.
/// Bounded twice: at most <see cref="MaxPlans"/> plans (LRU), and a global byte budget over baked chunks — beyond it the
/// least recently used plans drop their chunk caches (they re-bake on demand; bytes are deterministic).
/// </summary>
public sealed class PlanCache
{
    public const int MaxPlans = 6;

    private readonly ConcurrentDictionary<string, Lazy<Entry>> _plans = new();
    private readonly object _evictLock = new();
    private readonly long _chunkBudgetBytes;

    private readonly IPropSource _props;

    public PlanCache(long chunkBudgetBytes = 512L << 20, IPropSource props = null)
    {
        _chunkBudgetBytes = chunkBudgetBytes;
        _props = props ?? PlaceholderPropSource.Instance;
    }

    /// <summary>Where this host's plans get their scatter props.</summary>
    public string PropSource => _props.Identity;

    /// <summary>Bytes of baked chunks currently cached (tests, diagnostics).</summary>
    /// <remarks>
    /// Summed over the live plans (≤ MaxPlans) instead of a global counter: a bake still in flight when its plan is evicted
    /// or trimmed adds to that plan's own tally only, so nothing drifts for ever (review 2026-11-06).
    /// </remarks>
    public long ChunkBytes
    {
        get
        {
            long sum = 0;
            foreach (Lazy<Entry> l in _plans.Values)
            {
                if (l.IsValueCreated)
                {
                    sum += Interlocked.Read(ref l.Value.Bytes);
                }
            }

            return sum;
        }
    }

    public int PlanCount => _plans.Count;

    /// <summary>Builds (once, even under concurrent identical requests) or returns the plan.</summary>
    public WorldPlan GetOrCreate(ulong seed, WorldParams p)
    {
        // Lazy: GetOrAdd's factory is not atomic, and a 16 km plan takes a second or more (review B3).
        string id = WorldGenerator.BundleId(seed, p, _props);
        Lazy<Entry> lazy = _plans.GetOrAdd(id, _ => new Lazy<Entry>(() => new Entry(WorldGenerator.Plan(seed, p, _props))));
        Entry e;
        try
        {
            e = lazy.Value;
        }
        catch
        {
            _plans.TryRemove(new KeyValuePair<string, Lazy<Entry>>(id, lazy));
            throw;
        }

        e.Touch();
        Evict();
        return e.Plan;
    }

    public bool TryGet(string bundleId, out WorldPlan plan)
    {
        if (_plans.TryGetValue(bundleId, out Lazy<Entry> lazy) && lazy.IsValueCreated)
        {
            lazy.Value.Touch();
            plan = lazy.Value.Plan;
            return true;
        }

        plan = null;
        return false;
    }

    /// <summary>
    /// Bakes on first request, then serves the cached bytes; concurrent requests for one chunk bake it once. Returns
    /// <see langword="null"/> when the plan is not (or no longer) cached — the caller answers 404 (review B2).
    /// A failed bake is not cached (review B4): the next request tries again.
    /// </summary>
    public BakedChunk GetChunk(string bundleId, int cx, int cz)
    {
        if (!_plans.TryGetValue(bundleId, out Lazy<Entry> lazyEntry) || !lazyEntry.IsValueCreated)
        {
            return null;
        }

        Entry e = lazyEntry.Value;
        e.Touch();
        var key = (cx, cz);
        Lazy<BakedChunk> lazy = e.Chunks.GetOrAdd(key, k => new Lazy<BakedChunk>(() =>
        {
            long t0 = Stopwatch.GetTimestamp();
            byte[] bytes = ChunkCodec.Encode(WorldGenerator.BakeChunk(e.Plan, k.Item1, k.Item2));
            // Counted inside the factory: a Lazy runs it once, and a failed bake counts nothing.
            Interlocked.Add(ref e.Bytes, bytes.Length);
            return new BakedChunk(bytes, Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        }));

        BakedChunk chunk;
        try
        {
            chunk = lazy.Value;
        }
        catch
        {
            e.Chunks.TryRemove(new KeyValuePair<(int, int), Lazy<BakedChunk>>(key, lazy));
            throw;
        }

        if (ChunkBytes > _chunkBudgetBytes)
        {
            TrimChunks(e);
        }

        return chunk;
    }

    private void TrimChunks(Entry keep)
    {
        lock (_evictLock)
        {
            foreach (Entry victim in _plans.Values.Where(l => l.IsValueCreated).Select(l => l.Value).OrderBy(x => x.LastUse))
            {
                if (ChunkBytes <= _chunkBudgetBytes / 2)
                {
                    return;
                }

                if (victim == keep && _plans.Count > 1)
                {
                    continue;
                }

                victim.Chunks.Clear();
                Interlocked.Exchange(ref victim.Bytes, 0);
            }
        }
    }

    private void Evict()
    {
        if (_plans.Count <= MaxPlans)
        {
            return;
        }

        lock (_evictLock)
        {
            while (_plans.Count > MaxPlans)
            {
                KeyValuePair<string, Lazy<Entry>> oldest = _plans
                    .Where(kv => kv.Value.IsValueCreated)
                    .MinBy(kv => kv.Value.Value.LastUse);
                if (oldest.Value is null || !_plans.TryRemove(oldest.Key, out Lazy<Entry> removed))
                {
                    return;
                }
            }
        }
    }

    private sealed class Entry(WorldPlan plan)
    {
        private long _lastUse = Stopwatch.GetTimestamp();

        public long Bytes;

        public WorldPlan Plan { get; } = plan;

        public ConcurrentDictionary<(int, int), Lazy<BakedChunk>> Chunks { get; } = new();

        public long LastUse => Volatile.Read(ref _lastUse);

        public void Touch() => Volatile.Write(ref _lastUse, Stopwatch.GetTimestamp());
    }
}
