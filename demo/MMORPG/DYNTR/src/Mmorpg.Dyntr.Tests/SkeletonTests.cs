using System.Security.Cryptography;
using Mmorpg.Dyntr.Host;
using Mmorpg.Terra;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Host;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using NUnit.Framework;

namespace Mmorpg.Dyntr.Tests;

/// <summary>D0: an unedited chunk served by DYNTR is byte-identical to TERRA's base bake.</summary>
public class SkeletonTests
{
    internal static readonly WorldParams Small = new() { SizeM = 1024, SpacingM = 4, CellsPerChunk = 64 };

    [Test]
    public void UneditedChunks_AreTerrasBaseBytes()
    {
        var service = new ChunkService(new PlanCache());
        WorldPlan plan = service.Plans.GetOrCreate(7, Small);
        int side = plan.Grid.ChunksPerSide;
        Assert.That(side * side, Is.EqualTo(16));
        for (int cz = 0; cz < side; cz++)
        {
            for (int cx = 0; cx < side; cx++)
            {
                byte[] served = service.Get(plan.BundleId, cx, cz, 0).Bytes;
                byte[] direct = ChunkCodec.Encode(WorldGenerator.BakeChunk(plan, cx, cz));
                Assert.That(SHA256.HashData(served), Is.EqualTo(SHA256.HashData(direct)), $"chunk {cx}_{cz}");
                Assert.That(service.Revision(plan.BundleId, cx, cz), Is.Zero);
            }
        }
    }

    [Test]
    public void UnknownRevision_IsNotServed()
    {
        var service = new ChunkService(new PlanCache());
        WorldPlan plan = service.Plans.GetOrCreate(7, Small);
        Assert.That(service.Get(plan.BundleId, 0, 0, 1), Is.Null);
    }
}
