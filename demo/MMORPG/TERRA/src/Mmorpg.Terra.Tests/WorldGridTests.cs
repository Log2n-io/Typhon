using System;
using Mmorpg.Terra.Bake;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using NUnit.Framework;

namespace Mmorpg.Terra.Tests;

public class WorldGridTests
{
    [Test]
    public void Grid_IsCentredAndExact()
    {
        var g = new WorldGrid(new WorldParams { SizeM = 65536, SpacingM = 4, CellsPerChunk = 64 });
        Assert.Multiple(() =>
        {
            Assert.That(g.OriginM, Is.EqualTo(-32768.0));
            Assert.That(g.PostCoord(g.CellsPerSide), Is.EqualTo(32768.0)); // last post lands exactly on +size/2
            Assert.That(g.ChunksPerSide, Is.EqualTo(256));
            Assert.That(g.ChunkOriginCoord(128), Is.EqualTo(0.0));
        });
    }

    [TestCase(16000.0, 4.0, 64)]
    [TestCase(16384.0, 3.0, 64)]
    [TestCase(16384.0, 4.0, 48)]
    [TestCase(1024.0, 16.0, 128)]
    public void Validate_RejectsInexactGrids(double size, double spacing, int cells)
        => Assert.Throws<ArgumentException>(() => new WorldGrid(new WorldParams { SizeM = size, SpacingM = spacing, CellsPerChunk = cells }));

    [Test]
    public void BundleId_IsStableAndParamSensitive()
    {
        var p = new WorldParams { SizeM = 2048 };
        string a = WorldGenerator.BundleId(42, p);
        Assert.Multiple(() =>
        {
            Assert.That(WorldGenerator.BundleId(42, p with { }), Is.EqualTo(a));
            Assert.That(WorldGenerator.BundleId(43, p), Is.Not.EqualTo(a));
            Assert.That(WorldGenerator.BundleId(42, p with { SpacingM = 8 }), Is.Not.EqualTo(a));
        });
    }

    [Test]
    public void Bake_ChunkOriginsFollowGlobalGrid()
    {
        WorldPlan plan = WorldGenerator.Plan(1, new WorldParams { SizeM = 2048, SpacingM = 4, CellsPerChunk = 64 });
        ChunkData c = WorldGenerator.BakeChunk(plan, 5, 2);
        Assert.Multiple(() =>
        {
            Assert.That(c.OriginX, Is.EqualTo(-1024.0 + 5 * 256));
            Assert.That(c.OriginZ, Is.EqualTo(-1024.0 + 2 * 256));
            Assert.That(c.Heights.Length, Is.EqualTo(65 * 65));
        });
        Assert.Throws<ArgumentOutOfRangeException>(() => WorldGenerator.BakeChunk(plan, 8, 0));
    }

    [TestCase(0f, 0f, 0f, 0f, false)] // tie keeps (0,0)-(1,1)
    [TestCase(0f, 5f, 3f, 0f, false)] // h00 = h11 → join them
    [TestCase(5f, 0f, 0f, 1f, true)]  // h10 = h01 → join them
    public void ChooseDiagonal_JoinsTheFlatterPair(float h00, float h10, float h01, float h11, bool expected)
        => Assert.That(ChunkBaker.ChooseDiagonal(h00, h10, h01, h11), Is.EqualTo(expected));
}
