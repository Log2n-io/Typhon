using Mmorpg.Dungn.Core;
using Mmorpg.Dungn.Grid;

namespace Mmorpg.Dungn.Layout;

/// <summary>
/// Pits (mmo-main 2026-11-07, option (a): the pit floor connects back to the room, checked by the flood). A pit is a 2 × 2
/// hole in a room, inside a 4 × 4 block of that room (the ring around the hole takes pit-edge floor pieces). One level down,
/// the whole block is a pit room (role <see cref="RoomRole.Pit"/>), and an open stair climbs from it to the room above: its
/// ramp stands in one pit cell and arrives at the ring cell in front of it (the landing, a full floor). Whoever falls in
/// lands in the pit room and walks back up.
/// <list type="bullet">
/// <item>The stair is a normal <see cref="StairLink"/> with <see cref="StairLink.Open"/>: its top cell is a hole of the room
/// (its own one-cell stair room, as every stair top), with no walls and no door around it.</item>
/// <item>The other three pit cells stay in the room as <see cref="DungeonLayout.Pits"/> (no floor).</item>
/// <item>The block one level down must be free (no room, no stair); a pit may add a level below the deepest one.</item>
/// </list>
/// </summary>
public static class PitPlanner
{
    public const int Block = 4;

    private static bool Pittable(RoomRole r) => r is not (RoomRole.Corridor or RoomRole.Stair or RoomRole.Secret or RoomRole.Pit);

    public static DungeonLayout Plan(DungeonLayout layout, ulong seed, double chance)
    {
        if (chance <= 0)
        {
            return layout;
        }

        var rooms = new List<Room>(layout.Rooms);
        var stairs = new List<StairLink>(layout.Stairs);
        var pits = new List<(int Level, int I, int J)>(layout.Pits);
        int levels = layout.Levels;
        var occupied = new HashSet<(int L, int I, int J)>();
        foreach (Room r in layout.Rooms)
        {
            foreach ((int i, int j) in r.Cells)
            {
                occupied.Add((r.Level, i, j));
            }
        }

        var stairCells = new HashSet<(int L, int I, int J)>();
        foreach (StairLink s in layout.Stairs)
        {
            stairCells.Add((s.LevelTop, s.I, s.J));
            stairCells.Add((s.LevelTop + 1, s.I, s.J));
        }

        var pillars = new HashSet<(int L, int I, int J)>(layout.Pillars.Select(p => (p.Level, p.I, p.J)));
        ushort nextStair = (ushort)(layout.Stairs.Count == 0 ? 1 : layout.Stairs.Max(s => s.Id) + 1);
        ulong key = Hash.Of(seed, (ulong)Stage.Layout, 0x917);

        foreach (Room room in layout.Rooms)
        {
            if (!Pittable(room.Role) || Hash.Unit(Hash.Of(key, (ulong)room.Id)) >= chance)
            {
                continue;
            }

            var cells = new HashSet<(int, int)>(room.Cells);
            int lower = room.Level + 1;
            // Candidate blocks in a hashed order, the first that fits.
            var blocks = new List<(int I, int J, ulong H)>();
            foreach ((int ci, int cj) in room.Cells)
            {
                blocks.Add((ci, cj, Hash.Of(key, (ulong)room.Id, (ulong)(uint)ci, (ulong)(uint)cj)));
            }

            foreach ((int bi, int bj, ulong h) in blocks.OrderBy(b => b.H))
            {
                if (!Fits(room, cells, bi, bj, lower, layout, occupied, stairCells, pillars))
                {
                    continue;
                }

                // The stair: one of the four pit cells, rising outwards to the ring cell beyond it.
                int pick = (int)(h % 8);
                int si = bi + 1 + (pick & 1), sj = bj + 1 + ((pick >> 1) & 1);
                Dir rise = (pick & 4) == 0 ? (si == bi + 1 ? Dir.W : Dir.E) : (sj == bj + 1 ? Dir.N : Dir.S);

                var top = new Room(rooms.Count + 1, RoomRole.Stair, room.Level, [(si, sj)]) { Shape = "stair" };
                rooms.Add(top);
                rooms[room.Id - 1] = room with { Cells = [.. room.Cells.Where(c => c != (si, sj))] };
                var blockCells = new List<(int, int)>();
                for (int j = bj; j < bj + Block; j++)
                {
                    for (int i = bi; i < bi + Block; i++)
                    {
                        blockCells.Add((i, j));
                        occupied.Add((lower, i, j));
                    }
                }

                var pit = new Room(rooms.Count + 1, RoomRole.Pit, lower, blockCells) { Shape = "pit" };
                rooms.Add(pit);
                stairs.Add(new StairLink(nextStair++, top.Id, pit.Id, room.Level, si, sj, rise) { Open = true });
                stairCells.Add((room.Level, si, sj));
                stairCells.Add((lower, si, sj));
                for (int j = bj + 1; j <= bj + 2; j++)
                {
                    for (int i = bi + 1; i <= bi + 2; i++)
                    {
                        if ((i, j) != (si, sj))
                        {
                            pits.Add((room.Level, i, j));
                        }
                    }
                }

                levels = Math.Max(levels, lower + 1);
                break;
            }
        }

        if (pits.Count == layout.Pits.Count)
        {
            return layout;
        }

        return new DungeonLayout(layout.Width, layout.Depth, levels, rooms, layout.Doors, stairs, layout.Pillars) { Pits = pits };
    }

    /// <summary>A 4 × 4 block of the room, free one level down, no stair in it, no pillar inside, inside the layout's bounds.</summary>
    private static bool Fits(Room room, HashSet<(int, int)> cells, int bi, int bj, int lower, DungeonLayout layout,
        HashSet<(int L, int I, int J)> occupied, HashSet<(int L, int I, int J)> stairCells, HashSet<(int L, int I, int J)> pillars)
    {
        if (bi + Block > layout.Width || bj + Block > layout.Depth)
        {
            return false;
        }

        for (int j = bj; j < bj + Block; j++)
        {
            for (int i = bi; i < bi + Block; i++)
            {
                if (!cells.Contains((i, j)) || occupied.Contains((lower, i, j)) || stairCells.Contains((room.Level, i, j))
                    || stairCells.Contains((lower, i, j)))
                {
                    return false;
                }
            }
        }

        for (int vj = bj + 1; vj < bj + Block; vj++)
        {
            for (int vi = bi + 1; vi < bi + Block; vi++)
            {
                if (pillars.Contains((room.Level, vi, vj)))
                {
                    return false;
                }
            }
        }

        return true;
    }
}
