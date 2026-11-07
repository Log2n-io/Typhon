using Mmorpg.Asset;
using Mmorpg.Dungn.Tiles;
using Aabb = Mmorpg.Dungn.Tiles.Aabb;
using NUnit.Framework;

namespace Mmorpg.Dungn.Tests;

/// <summary>Upright oriented box colliders (ASSET format rev 55, doc/design/ASSET/11-obb-colliders.md).</summary>
public class ObbTests
{
    private static readonly string Published = Path.GetFullPath(Path.Combine(
        TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "..", "..", "ASSET", "build", "assets"));

    private static readonly double R2 = Math.Sqrt(0.5);

    [Test]
    public void AxisAligned_ObbMatchesItsBox_TouchingEdgesDoNotOverlap()
    {
        var o = new Obb(0, 1, 0, 1, 1, 0.5, 1, 0);
        Assert.That(o.Bounds(), Is.EqualTo(new Aabb(-1, 0, -0.5, 1, 2, 0.5)));
        Assert.That(o.OverlapsRect(0.5, 0, 1.5, 1), Is.True);
        Assert.That(o.OverlapsRect(1, 0, 2, 1), Is.False, "edge on edge: no interior overlap");
        Assert.That(o.OverlapsRect(-0.5, 0.5, 0.5, 1.5), Is.False, "touching z = 0.5");
        Assert.That(o.Contains2D(0.99, 0.49), Is.True);
        Assert.That(o.Contains2D(1, 0), Is.False, "faces excluded");
    }

    [Test]
    public void Diagonal_ObbOverlapsOnlyTheCellsItsFootprintCrosses()
    {
        // A 4 m long, 0.5 m thick wall on the (+x,−z)→(−x,+z) diagonal of a 4 m cell centred at the origin.
        var o = new Obb(0, 2, 0, 2.83, 2, 0.25, R2, -R2);
        Assert.That(o.OverlapsRect(-0.25, -0.25, 0.25, 0.25), Is.True, "centre cell");
        Assert.That(o.OverlapsRect(1.5, 1.5, 2, 2), Is.False, "(+x,+z) corner: free");
        Assert.That(o.OverlapsRect(-2, -2, -1.5, -1.5), Is.False, "(−x,−z) corner: free");
        Assert.That(o.OverlapsRect(1.5, -2, 2, -1.5), Is.True, "(+x,−z) corner: on the wall");
        // Its bounding box would claim the free corners: the exact test is what frees them.
        Aabb b = o.Bounds();
        Assert.That(b.MaxX > 1.75 && b.MaxZ > 1.75, Is.True);
    }

    [Test]
    public void Placed_QuarterTurnRotatesCentreAndAxis_WithoutAngles()
    {
        var o = new Obb(1, 0, 0, 2, 1, 0.5, 1, 0);
        // rot 1: x' = z, z' = −x (the pieces' convention, +Z → +X).
        Obb p = o.Placed(0, 1, 10, 0.5, 20);
        Assert.That((p.Cx, p.Cy, p.Cz), Is.EqualTo((10.0, 0.5, 19.0)));
        Assert.That((p.Ax, p.Az), Is.EqualTo((0.0, -1.0)));
        Assert.That(p.Bounds(), Is.EqualTo(new Aabb(9.5, -0.5, 17, 10.5, 1.5, 21)));
    }

    [Test]
    public void WallDiagonal_OnTheLatestCatalogue_ObbRasterFreesBothCornersAndBlocksNoMoreThanTheStaircase()
    {
        if (!File.Exists(Path.Combine(Published, "catalogue.json")))
        {
            Assert.Inconclusive($"no published ASSET folder at {Published}");
        }

        AssetCatalogue cat = AssetCatalogue.LoadAsync(new DirectoryAssetSource(Published)).GetAwaiter().GetResult();
        Assert.That(cat.Version, Is.GreaterThanOrEqualTo(69), "OBB colliders arrive with catalogue 69");
        AssetDescriptor d = cat.DescriptorAsync("mm.dungeon.wall_diagonal").GetAwaiter().GetResult();
        ColliderInfo[] obbs = [.. d.Colliders.Where(c => c.Shape == "obb")];
        Assert.That(obbs, Is.Not.Empty);
        Assert.That(d.CollidersAabb, Is.Not.Empty, "fallback set published alongside");

        // The piece's 4 m cell on the walk raster (0.5 m), at body height (0.25…1.8 m above the floor).
        int obbBlocked = 0, aabbBlocked = 0, obbNotInAabb = 0;
        bool[,] blockedObb = new bool[8, 8];
        for (int j = 0; j < 8; j++)
        {
            for (int i = 0; i < 8; i++)
            {
                double x0 = -2 + i * 0.5 + 0.01, z0 = -2 + j * 0.5 + 0.01, x1 = x0 + 0.48, z1 = z0 + 0.48;
                bool byObb = obbs.Any(c => c.Center[1] + c.Half[1] > 0.25 && c.Center[1] - c.Half[1] < 1.8
                    && new Obb(c.Center[0], c.Center[1], c.Center[2], c.Half[0], c.Half[1], c.Half[2], c.AxisX[0], c.AxisX[1])
                        .OverlapsRect(x0, z0, x1, z1));
                bool byAabb = d.CollidersAabb.Any(c => c.Shape == "box" && c.Center[1] + c.Size[1] / 2 > 0.25 && c.Center[1] - c.Size[1] / 2 < 1.8
                    && c.Center[0] - c.Size[0] / 2 < x1 && c.Center[0] + c.Size[0] / 2 > x0 && c.Center[2] - c.Size[2] / 2 < z1 && c.Center[2] + c.Size[2] / 2 > z0);
                blockedObb[i, j] = byObb;
                obbBlocked += byObb ? 1 : 0;
                aabbBlocked += byAabb ? 1 : 0;
                obbNotInAabb += byObb && !byAabb ? 1 : 0;
            }
        }

        Assert.That(obbBlocked, Is.GreaterThan(0));
        Assert.That(obbNotInAabb, Is.Zero, "the obb never blocks a cell the staircase leaves free");
        Assert.That(obbBlocked, Is.LessThanOrEqualTo(aabbBlocked));
        // Both free corners (the wall runs (+x,−z) → (−x,+z)): a 2 × 2-cell (1 m) patch at each stays walkable.
        foreach ((int ci, int cj) in new[] { (6, 6), (7, 7), (6, 7), (7, 6), (0, 0), (1, 1), (0, 1), (1, 0) })
        {
            Assert.That(blockedObb[ci, cj], Is.False, $"free-corner cell ({ci}, {cj})");
        }

        TestContext.Out.WriteLine($"wall_diagonal: obb blocks {obbBlocked} of 64 raster cells, the aabb staircase {aabbBlocked}");
    }
}
