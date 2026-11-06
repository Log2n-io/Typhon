using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Raster;
using Mmorpg.Dungn.Walk;
using NUnit.Framework;

namespace Mmorpg.Dungn.Tests;

public class WalkTests
{
    private const int R = WalkGrid.Resolution;

    [Test]
    public void WallStrip_IsBlocked_DoorCentre_IsWalkable()
    {
        LevelGrid[] grids = Rasterizer.Rasterize(FixedLayouts.ThreeRooms());
        WalkLevel w = WalkGridBuilder.Build(grids, [], 0.05).Levels[0];

        // Entrance cell (3,3) east side is the door (z-edge (4,3)): walk column x = 4·R − 1, rows j·R + 2 … j·R + 5 open.
        int x = 4 * R - 1;
        for (int t = 0; t < R; t++)
        {
            int z = 3 * R + t;
            bool expected = t >= 2 && t < R - 2;
            Assert.That(w.Flags[z * w.Width + x].HasFlag(WalkFlags.Walkable), Is.EqualTo(expected), $"t={t}");
        }

        // Entrance cell (3,2) east side is a wall: whole strip blocked; one cell inwards is walkable.
        Assert.That(w.Flags[(2 * R + 4) * w.Width + x], Is.EqualTo(WalkFlags.None));
        Assert.That(w.Flags[(2 * R + 4) * w.Width + x - 1], Is.EqualTo(WalkFlags.Walkable));
        Assert.That(w.HeightMm[(2 * R + 4) * w.Width + x - 1], Is.EqualTo(50));
    }

    [Test]
    public void Flood_FromEntrance_ReachesEveryRoom()
    {
        DungeonLayout layout = FixedLayouts.ThreeRooms();
        LevelGrid[] grids = Rasterizer.Rasterize(layout);
        WalkLevel w = WalkGridBuilder.Build(grids, [], 0.05).Levels[0];
        var seen = new bool[w.Flags.Length];
        var queue = new Queue<int>();
        int start = (3 * R + 4) * w.Width + 2 * R + 4; // centre of entrance cell (2,3)
        queue.Enqueue(start);
        seen[start] = true;
        while (queue.Count > 0)
        {
            int k = queue.Dequeue();
            int x = k % w.Width;
            int z = k / w.Width;
            foreach ((int dx, int dz) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
            {
                int nx = x + dx;
                int nz = z + dz;
                if (nx < 0 || nz < 0 || nx >= w.Width || nz >= w.Depth)
                {
                    continue;
                }

                int n = nz * w.Width + nx;
                if (!seen[n] && w.Flags[n].HasFlag(WalkFlags.Walkable))
                {
                    seen[n] = true;
                    queue.Enqueue(n);
                }
            }
        }

        foreach (Room room in layout.Rooms)
        {
            (int i, int j) = room.Cells[room.Cells.Count / 2];
            int centre = (j * R + R / 2) * w.Width + i * R + R / 2;
            Assert.That(seen[centre], Is.True, $"room {room.Id} ({room.Role})");
        }
    }
}
