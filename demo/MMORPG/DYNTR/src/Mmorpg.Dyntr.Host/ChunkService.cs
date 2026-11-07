using System.Collections.Concurrent;
using Mmorpg.Dyntr.Stamps;
using Mmorpg.Terra.Host;
using Mmorpg.Terra.Plan;

namespace Mmorpg.Dyntr.Host;

/// <summary>
/// Chunk bytes as DYNTR serves them. Revision 0 is the base bake, served from TERRA's own <see cref="PlanCache"/> (public host
/// API), so an unedited chunk is byte-identical to TERRA's host. Edited revisions come from the bundle's <see cref="StampWorld"/>
/// (stamps baked through TERRA's overlay entry, ask A), named <c>chunks/&lt;cx&gt;_&lt;cz&gt;@&lt;rev&gt;.bin</c> and immutable.
/// </summary>
public sealed class ChunkService(PlanCache plans)
{
    private readonly ConcurrentDictionary<string, StampWorld> _stamps = new();

    public PlanCache Plans { get; } = plans;

    /// <summary>The stamp world of a planned bundle (created on first use), or null when the bundle is not planned.</summary>
    public StampWorld Stamps(string bundleId)
    {
        if (!Plans.TryGet(bundleId, out WorldPlan plan))
        {
            return null;
        }

        return _stamps.GetOrAdd(bundleId, _ => new StampWorld(plan, baseBytes: (cx, cz) => Plans.GetChunk(bundleId, cx, cz)?.Bytes
            ?? throw new InvalidOperationException($"bundle {bundleId} was evicted")));
    }

    /// <summary>The current revision of a chunk: 0 unless a stamp edited it.</summary>
    public int Revision(string bundleId, int cx, int cz) => _stamps.TryGetValue(bundleId, out StampWorld w) ? w.RevisionOf(cx, cz) : 0;

    /// <summary>Bytes of a chunk at a revision, or <see langword="null"/> when the plan is not cached or the revision is not current.</summary>
    public BakedChunk Get(string bundleId, int cx, int cz, int revision)
    {
        if (revision == 0)
        {
            return Plans.GetChunk(bundleId, cx, cz);
        }

        ChunkRevision r = _stamps.TryGetValue(bundleId, out StampWorld w) ? w.Get(cx, cz, revision) : null;
        return r is null ? null : new BakedChunk(r.Bytes, r.BakeMs);
    }
}
