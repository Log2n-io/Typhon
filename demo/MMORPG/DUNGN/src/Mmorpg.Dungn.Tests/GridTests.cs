using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Raster;
using NUnit.Framework;

namespace Mmorpg.Dungn.Tests;

public class GridTests
{
    [Test]
    public void QuarterTurn_MapsPlusZToPlusX_RightHandedYaw()
    {
        // glTF/right-handed yaw +90° about +Y: (0,0,1) → (1,0,0). Dir.S = +Z, Dir.E = +X.
        Assert.That(Dirs.Rotate(Dir.S, 1), Is.EqualTo(Dir.E));
        Assert.That(Dirs.Rotate(Dir.E, 1), Is.EqualTo(Dir.N));
        Assert.That(Dirs.Rotate(Dir.W, 1), Is.EqualTo(Dir.S));
        Assert.That(Dirs.Rotate(Dir.S, 4), Is.EqualTo(Dir.S));
    }

    [Test]
    public void RotateMask_CornerArms_FollowTheQuarterTurns()
    {
        byte corner = (byte)(Dirs.Bit(Dir.W) | Dirs.Bit(Dir.S)); // wall_corner at rotation 0: −X and +Z arms
        Assert.That(Dirs.RotateMask(corner, 1), Is.EqualTo(Dirs.Bit(Dir.S) | Dirs.Bit(Dir.E)));
        Assert.That(Dirs.RotateMask(corner, 2), Is.EqualTo(Dirs.Bit(Dir.E) | Dirs.Bit(Dir.N)));
        Assert.That(Dirs.RotateMask(corner, 3), Is.EqualTo(Dirs.Bit(Dir.N) | Dirs.Bit(Dir.W)));
    }

    [Test]
    public void VertexArms_AreTheHalvesTouchingTheVertex()
    {
        // Vertex (2, 3): its E arm starts the x-edge (2, 3), its W arm ends the x-edge (1, 3).
        Assert.That(LevelGrid.ArmOfVertex(2, 3, Dir.E), Is.EqualTo(new HalfEdgeRef(new EdgeRef(EdgeAxis.X, 2, 3), false)));
        Assert.That(LevelGrid.ArmOfVertex(2, 3, Dir.W), Is.EqualTo(new HalfEdgeRef(new EdgeRef(EdgeAxis.X, 1, 3), true)));
        Assert.That(LevelGrid.ArmOfVertex(2, 3, Dir.S), Is.EqualTo(new HalfEdgeRef(new EdgeRef(EdgeAxis.Z, 2, 3), false)));
        Assert.That(LevelGrid.ArmOfVertex(2, 3, Dir.N), Is.EqualTo(new HalfEdgeRef(new EdgeRef(EdgeAxis.Z, 2, 2), true)));
    }

    [Test]
    public void Raster_FloorAgainstEmpty_IsAlwaysWall()
    {
        LevelGrid g = Rasterizer.Rasterize(FixedLayouts.ThreeRooms())[0];
        int boundary = 0;
        for (int j = 0; j < g.Depth; j++)
        {
            for (int i = 0; i < g.Width; i++)
            {
                if (g.CellKindAt(i, j) == CellKind.Empty)
                {
                    continue;
                }

                foreach (Dir d in Dirs.All)
                {
                    (int di, int dj) = Dirs.Step(d);
                    if (g.CellKindAt(i + di, j + dj) == CellKind.Empty)
                    {
                        boundary++;
                        Assert.That(g.EdgeAt(LevelGrid.EdgeOfCell(i, j, d)), Is.EqualTo(EdgeKind.Wall), $"cell ({i},{j}) side {d}");
                    }
                }
            }
        }

        Assert.That(boundary, Is.GreaterThan(20));
    }

    [Test]
    public void Raster_DoorsAndGates_LandOnTheirEdge_WithLockId()
    {
        LevelGrid g = Rasterizer.Rasterize(FixedLayouts.ThreeRooms())[0];
        Assert.That(g.ZEdge(4, 3), Is.EqualTo(EdgeKind.Door)); // entrance (3,3) east side
        Assert.That(g.ZEdge(7, 3), Is.EqualTo(EdgeKind.Gate)); // corridor (6,3) east side
        Assert.That(g.ZEdgeTag(7, 3), Is.EqualTo(1));
        Assert.That(g.ZEdge(4, 2), Is.EqualTo(EdgeKind.Wall), "entrance east wall next to the door");
    }

    [Test]
    public void Raster_RejectsADoorBetweenTheWrongRooms()
    {
        DungeonLayout l = FixedLayouts.ThreeRooms();
        var bad = new DungeonLayout(l.Width, l.Depth, l.Levels, l.Rooms, [new Door(1, 3, 0, 3, 3, Dir.E, EdgeKind.Door)]);
        Assert.Throws<InvalidOperationException>(() => Rasterizer.Rasterize(bad));
    }
}
