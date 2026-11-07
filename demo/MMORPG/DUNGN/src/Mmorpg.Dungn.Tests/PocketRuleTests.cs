using Mmorpg.Dungn.Checks;
using Mmorpg.Dungn.Graph;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Raster;
using Mmorpg.Dungn.Walk;
using NUnit.Framework;

namespace Mmorpg.Dungn.Tests;

/// <summary>
/// Pocket rule (mmo-main decision on review #2): an unreached walk component is a pocket only if it can hold the body,
/// i.e. contains a disc of <see cref="WalkReachability.BodyRadiusM"/>.
/// </summary>
[TestFixture]
public class PocketRuleTests
{
    private const int R = WalkGrid.Resolution;

    [TestCase(1, 1, false, TestName = "Disc_OneCell_DoesNotFit")]
    [TestCase(1, 4, false, TestName = "Disc_HalfMetreStrip_DoesNotFit")]
    [TestCase(2, 2, true, TestName = "Disc_OneMetreSquare_Fits")]
    public void HoldsBody_Rectangle(int w, int d, bool expected)
    {
        var level = new WalkLevel(0, 0, 0, 10, 10);
        var cells = new List<int>();
        for (int z = 3; z < 3 + d; z++)
        {
            for (int x = 3; x < 3 + w; x++)
            {
                cells.Add(z * level.Width + x);
            }
        }

        Assert.That(WalkReachability.HoldsBody(level, cells, WalkReachability.BodyRadiusM), Is.EqualTo(expected));
    }

    [Test]
    public void HoldsBody_LOfThreeCells_DoesNotFit()
    {
        var level = new WalkLevel(0, 0, 0, 10, 10);
        List<int> cells = [3 * 10 + 3, 3 * 10 + 4, 4 * 10 + 3];
        Assert.That(WalkReachability.HoldsBody(level, cells, WalkReachability.BodyRadiusM), Is.False);
    }

    /// <summary>A walled-in 0.5 m cell in a room is ignored; a walled-in 1 m square (room for a body) still fails.</summary>
    [TestCase(1, false, TestName = "EnclosedSliver_IsNotAPocket")]
    [TestCase(2, true, TestName = "EnclosedBodySizedSpace_IsAPocket")]
    public void EnclosedSpace_InARoom(int size, bool pocket)
    {
        const ulong seed = 1;
        MissionGraph graph = GraphGenerator.Generate(seed, GraphPreset.Medium);
        DungeonLayout layout = LayoutGenerator.Generate(seed, graph).Layout;
        LevelGrid[] grids = Rasterizer.Rasterize(layout);
        WalkGrid walk = WalkGridBuilder.Build(grids, layout.Stairs, 0.05);
        Assert.That(WalkReachability.Run(graph, layout, grids, walk).Where(i => i.Code == "walk-pocket"), Is.Empty, "baseline");

        // Wall in a size × size block at the centre of the entrance room's first cell (a ring of blocked walk cells).
        Room room = layout.Rooms.First(r => r.Role == RoomRole.Entrance);
        (int ci, int cj) = room.Cells[0];
        WalkLevel w = walk.Levels[room.Level];
        int x0 = ci * R + R / 2 - 1 - w.I0, z0 = cj * R + R / 2 - 1 - w.J0;
        for (int z = z0 - 1; z <= z0 + size; z++)
        {
            for (int x = x0 - 1; x <= x0 + size; x++)
            {
                bool inside = x >= x0 && x < x0 + size && z >= z0 && z < z0 + size;
                int k = z * w.Width + x;
                if (!inside)
                {
                    w.Flags[k] &= ~WalkFlags.Walkable;
                }
                else
                {
                    Assert.That((w.Flags[k] & WalkFlags.Walkable) != 0, "enclosed cell must be open floor");
                }
            }
        }

        List<CheckIssue> issues = WalkReachability.Run(graph, layout, grids, walk);
        Assert.That(issues.Any(i => i.Code == "walk-pocket"), Is.EqualTo(pocket), string.Join("; ", issues.Select(i => $"{i.Code} {i.Detail}")));
        Assert.That(issues.Where(i => i.Code != "walk-pocket"), Is.Empty);
    }
}
