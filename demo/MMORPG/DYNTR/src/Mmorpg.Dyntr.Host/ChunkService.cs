using Mmorpg.Terra.Host;

namespace Mmorpg.Dyntr.Host;

/// <summary>
/// Chunk bytes as DYNTR serves them. Revision 0 is the base bake, served from TERRA's own <see cref="PlanCache"/> (public host
/// API), so an unedited chunk is byte-identical to TERRA's host. Edited revisions (stamps, D1) are baked through TERRA's
/// overlay entry (ask A) and cached here under <c>(bundle, chunk, revision)</c> — immutable, like the URLs that name them.
/// </summary>
public sealed class ChunkService(PlanCache plans)
{
    public PlanCache Plans { get; } = plans;

    /// <summary>The current revision of a chunk: 0 until a stamp touches it (D1).</summary>
    public int Revision(string bundleId, int cx, int cz) => 0;

    /// <summary>Bytes of a chunk at a revision, or <see langword="null"/> when the plan is not cached or the revision is unknown.</summary>
    public BakedChunk Get(string bundleId, int cx, int cz, int revision)
    {
        if (revision != 0)
        {
            return null; // D1: edited revisions
        }

        return Plans.GetChunk(bundleId, cx, cz);
    }
}
