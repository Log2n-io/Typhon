using System.Security.Cryptography;
using Mmorpg.Dungn.Bundle;
using Mmorpg.Dungn.Params;
using Mmorpg.Dungn.Tiles;
using Mmorpg.Dungn.Walk;
using NUnit.Framework;

namespace Mmorpg.Dungn.Tests;

public class BundleTests
{
    private static GenerationResult Gen(ulong seed = 42, string theme = "keep") =>
        DungeonGenerator.Generate(seed, new DungeonParams { Theme = theme }, new PlaceholderTileSource());

    [Test]
    public void TilesBin_RoundTrip_IsByteIdentical()
    {
        GenerationResult r = Gen();
        (int levels, int assets, List<PlacedPiece> grid, List<FreePiece> free) = TilesCodec.Decode(r.TilesBin);
        Assert.That(grid, Has.Count.EqualTo(r.PieceCount));
        Assert.That(TilesCodec.Encode(levels, assets, grid, free), Is.EqualTo(r.TilesBin));
    }

    [Test]
    public void TilesBin_RoundTrip_WithFreePieces()
    {
        PlacedPiece[] grid = [new(3, PieceSlot.Vertex, 2, -5, 7, 1, 1)];
        FreePiece[] free = [new(1, 0, 3, 1.25f, -4f, 9.5f, 12)];
        byte[] bytes = TilesCodec.Encode(2, 4, grid, free);
        (_, _, List<PlacedPiece> g2, List<FreePiece> f2) = TilesCodec.Decode(bytes);
        Assert.That(g2, Is.EqualTo(grid));
        Assert.That(f2, Is.EqualTo(free));
    }

    [Test]
    public void WalkBin_RoundTrip_IsByteIdentical()
    {
        GenerationResult r = Gen();
        WalkGrid w = WalkCodec.Decode(r.WalkBin);
        Assert.That(WalkCodec.Encode(w), Is.EqualTo(r.WalkBin));
    }

    [Test]
    public void Manifest_RoundTrip_IsByteIdentical()
    {
        GenerationResult r = Gen();
        DungeonManifest m = DungeonManifest.FromBytes(r.ManifestBytes);
        Assert.That(m.ToBytes(), Is.EqualTo(r.ManifestBytes));
        Assert.That(m.Assets.Select(a => a.Id), Has.Member("ph.wall_corner"));
    }

    [Test]
    public void SameInputs_GiveIdenticalBytes()
    {
        GenerationResult a = Gen();
        GenerationResult b = Gen();
        Assert.That(Sha(a), Is.EqualTo(Sha(b)));
    }

    [Test]
    public void SeedAndParams_AreInTheIdentity()
    {
        Assert.That(Gen(42).Manifest.BundleId, Is.Not.EqualTo(Gen(43).Manifest.BundleId));
        Assert.That(Gen(42, "keep").Manifest.BundleId, Is.Not.EqualTo(Gen(42, "mine").Manifest.BundleId));
    }

    [Test]
    public void Generate_FixedLayout_HasNoIssuesOrGaps()
    {
        GenerationResult r = Gen();
        Assert.That(r.Issues, Is.Empty);
        Assert.That(r.Gaps, Is.Empty);
    }

    private static string Sha(GenerationResult r) =>
        Convert.ToHexString(SHA256.HashData([.. r.ManifestBytes, .. r.TilesBin, .. r.WalkBin]));
}
