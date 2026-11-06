using Mmorpg.Dungn.Bundle;
using Mmorpg.Dungn.Core;
using Mmorpg.Dungn.Graph;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Walk;

namespace Mmorpg.Dungn.Dress;

/// <summary>
/// Gameplay markers (README §3.6), on the dressed walk grid:
/// <c>entrance</c>, <c>exit</c>, <c>key</c> (room holding it), <c>lock</c> / <c>secret</c> (door midpoints),
/// <c>loot</c> (each loot prop; secret rooms one tier up), <c>spawn</c> (count by role and size, ≥ 1.5 m apart, never in a
/// door zone), <c>boss</c> (first slot of the boss room), <c>encounter</c> (room box of every room with spawns).
/// Tier = the graph node's tier (rises with progress depth).
/// </summary>
public static class MarkerPlacer
{
    private const int R = WalkGrid.Resolution;
    private const double LevelM = 4.0;
    private const int MinSpacing = 3; // walk cells = 1.5 m

    /// <summary>Spawn slots per room: (role, cells) → count. Boss counts include the boss itself.</summary>
    public static int SpawnCount(RoomRole role, int cells) => role switch
    {
        RoomRole.Guard => Math.Clamp(cells / 2, 2, 5),
        RoomRole.Boss => 1 + Math.Clamp(cells / 8, 1, 3),
        RoomRole.Library or RoomRole.Quarters or RoomRole.Storage or RoomRole.Shrine => Math.Clamp(cells / 4, 0, 2),
        RoomRole.Treasure => 1,
        _ => 0,
    };

    public static List<MarkerInfo> Place(
        ulong seed,
        MissionGraph graph,
        DungeonLayout layout,
        IReadOnlyList<LevelGrid> grids,
        WalkGrid walk,
        bool[][] reserved,
        IReadOnlyList<FreePiece> pieces,
        double floorM)
    {
        var markers = new List<MarkerInfo>();
        if (layout.Rooms.Count == 0)
        {
            return markers;
        }

        int TierOf(int room) => room <= graph.Nodes.Count ? graph.Node(room).Tier : 0;
        double Y(int level) => -level * LevelM + floorM;

        foreach (Room room in layout.Rooms)
        {
            if (room.Id > graph.Nodes.Count)
            {
                continue; // corridors and stairs carry no markers
            }

            GraphNode node = graph.Node(room.Id);
            var rng = new Rng(Hash.Of(seed, (ulong)room.Id), Stage.Markers);
            List<(int X, int Z)> free = FreeCells(room, grids[room.Level], walk.Levels[room.Level], reserved[room.Level]);
            if (free.Count == 0)
            {
                continue;
            }

            (int X, int Z) centre = Nearest(free, Centroid(room));
            if (room.Role == RoomRole.Entrance || room.Role == RoomRole.Exit)
            {
                markers.Add(At(room.Role == RoomRole.Entrance ? "entrance" : "exit", room, centre, Y(room.Level), node.Tier, 0));
            }

            if (node.KeyId != 0)
            {
                markers.Add(At("key", room, free[rng.NextInt(free.Count)], Y(room.Level), node.Tier, node.KeyId));
            }

            int n = SpawnCount(room.Role, room.Cells.Count);
            var taken = new List<(int X, int Z)>();
            for (int t = 0; t < 200 && taken.Count < n; t++)
            {
                (int X, int Z) c = free[rng.NextInt(free.Count)];
                if (taken.All(o => Math.Abs(o.X - c.X) >= MinSpacing || Math.Abs(o.Z - c.Z) >= MinSpacing))
                {
                    taken.Add(c);
                    string type = room.Role == RoomRole.Boss && taken.Count == 1 ? "boss" : "spawn";
                    markers.Add(At(type, room, c, Y(room.Level), node.Tier, 0));
                }
            }

            if (taken.Count > 0)
            {
                double x0 = room.Cells.Min(c => c.I) * 4.0;
                double x1 = (room.Cells.Max(c => c.I) + 1) * 4.0;
                double z0 = room.Cells.Min(c => c.J) * 4.0;
                double z1 = (room.Cells.Max(c => c.J) + 1) * 4.0;
                markers.Add(new MarkerInfo(
                    "encounter",
                    room.Level,
                    [(x0 + x1) / 2, Y(room.Level) + 2, (z0 + z1) / 2],
                    0,
                    node.Tier,
                    0,
                    room.Id,
                    [(x1 - x0) / 2, 2, (z1 - z0) / 2]));
            }
        }

        foreach (FreePiece p in pieces)
        {
            if ((p.Flags & (byte)FreeFlags.Loot) != 0)
            {
                Room room = layout.Rooms[p.Room - 1];
                int tier = TierOf(room.Id) + (room.Role == RoomRole.Secret ? 1 : 0);
                markers.Add(new MarkerInfo("loot", room.Level, [p.X, p.Y, p.Z], p.Rot, tier, 0, room.Id, null));
            }
        }

        foreach (Door d in layout.Doors)
        {
            if (d.Kind is not (EdgeKind.Gate or EdgeKind.Secret))
            {
                continue;
            }

            (int sx, int sz) = Dirs.Step(d.Side);
            double x = (d.I + 0.5) * 4 + sx * 2;
            double z = (d.J + 0.5) * 4 + sz * 2;
            markers.Add(new MarkerInfo(d.Kind == EdgeKind.Gate ? "lock" : "secret", d.Level, [x, Y(d.Level), z], 0, TierOf(d.RoomB), d.LockId, d.RoomB, null));
        }

        return markers;
    }

    private static MarkerInfo At(string type, Room room, (int X, int Z) c, double y, int tier, int key) =>
        new(type, room.Level, [(c.X + 0.5) * 0.5, y, (c.Z + 0.5) * 0.5], 0, tier, key, room.Id, null);

    private static List<(int X, int Z)> FreeCells(Room room, LevelGrid g, WalkLevel w, bool[] reserved)
    {
        var list = new List<(int, int)>();
        foreach ((int i, int j) in room.Cells)
        {
            // Inner 6×6 of each cell, so a marker is never right against a wall.
            for (int sz = 1; sz < R - 1; sz++)
            {
                for (int sx = 1; sx < R - 1; sx++)
                {
                    int x = i * R + sx;
                    int z = j * R + sz;
                    int k = z * w.Width + x;
                    if ((w.Flags[k] & WalkFlags.Walkable) != 0 && !reserved[k])
                    {
                        list.Add((x, z));
                    }
                }
            }
        }

        return list;
    }

    private static (double X, double Z) Centroid(Room room) =>
        (room.Cells.Average(c => c.I) * R + R / 2.0, room.Cells.Average(c => c.J) * R + R / 2.0);

    private static (int X, int Z) Nearest(List<(int X, int Z)> cells, (double X, double Z) p)
    {
        (int X, int Z) best = cells[0];
        double bd = double.MaxValue;
        foreach ((int X, int Z) c in cells)
        {
            double d = (c.X - p.X) * (c.X - p.X) + (c.Z - p.Z) * (c.Z - p.Z);
            if (d < bd)
            {
                bd = d;
                best = c;
            }
        }

        return best;
    }
}
