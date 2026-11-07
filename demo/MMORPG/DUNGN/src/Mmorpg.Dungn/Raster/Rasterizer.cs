using Mmorpg.Dungn.Core;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;

namespace Mmorpg.Dungn.Raster;

/// <summary>
/// Layout → per-level slot grids (README §3.3). Rules, in order:
/// <list type="number">
/// <item>Every room cell becomes <see cref="CellKind.Floor"/> tagged with its room id.</item>
/// <item>Every edge: floor | empty ⇒ wall (closed hull); two different rooms ⇒ wall; same room or empty | empty ⇒ none.</item>
/// <item>Every door overrides its edge, after checking it really separates its two rooms.</item>
/// </list>
/// </summary>
public static class Rasterizer
{
    /// <summary>Rooms whose corners may be chamfered: real rooms, not corridors, stairs or secret rooms.</summary>
    private static bool Chamferable(RoomRole r) => r is not (RoomRole.Corridor or RoomRole.Stair or RoomRole.Secret or RoomRole.Pit);

    public static LevelGrid[] Rasterize(DungeonLayout layout, ulong seed = 0, double chamfers = 0)
    {
        var grids = new LevelGrid[layout.Levels];
        for (int k = 0; k < layout.Levels; k++)
        {
            grids[k] = new LevelGrid(k, layout.Width, layout.Depth);
        }

        // Only the stair cell itself is a hole (upper level) or a ramp (lower level); a stair room's other cells (the
        // landing in front of the ramp's foot) are plain floor.
        var stairTop = new HashSet<(int, int, int)>(layout.Stairs.Select(s => (s.LevelTop, s.I, s.J)));
        var stairBottom = new HashSet<(int, int, int)>(layout.Stairs.Select(s => (s.LevelTop + 1, s.I, s.J)));
        var pits = new HashSet<(int, int, int)>(layout.Pits);
        foreach (Room room in layout.Rooms)
        {
            LevelGrid g = grids[room.Level];
            foreach ((int i, int j) in room.Cells)
            {
                CellKind kind = stairTop.Contains((room.Level, i, j)) ? CellKind.StairTop
                    : stairBottom.Contains((room.Level, i, j)) ? CellKind.StairBottom
                    : pits.Contains((room.Level, i, j)) ? CellKind.Pit
                    : CellKind.Floor;
                if (g.CellKindAt(i, j) != CellKind.Empty)
                {
                    throw new InvalidOperationException($"room {room.Id} overlaps room {g.RoomAt(i, j)} at ({i}, {j}, L{room.Level})");
                }

                g.SetCell(i, j, kind, checked((ushort)room.Id));
            }
        }

        foreach (LevelGrid g in grids)
        {
            for (int j = 0; j <= g.Depth; j++)
            {
                for (int i = 0; i < g.Width; i++)
                {
                    g.SetXEdge(i, j, Classify(g, new EdgeRef(EdgeAxis.X, i, j)));
                }
            }

            for (int j = 0; j < g.Depth; j++)
            {
                for (int i = 0; i <= g.Width; i++)
                {
                    g.SetZEdge(i, j, Classify(g, new EdgeRef(EdgeAxis.Z, i, j)));
                }
            }
        }

        // An open stair (a pit's) has no walls around its top: it is a hole of the room, like the pit cells around it.
        foreach (StairLink s in layout.Stairs.Where(s => s.Open))
        {
            foreach (Dir d in Dirs.All)
            {
                grids[s.LevelTop].SetEdge(LevelGrid.EdgeOfCell(s.I, s.J, d), EdgeKind.None);
            }
        }

        var doorEdges = new HashSet<(int Level, EdgeRef Edge)>();
        foreach (Door door in layout.Doors)
        {
            LevelGrid g = grids[door.Level];
            (int di, int dj) = Dirs.Step(door.Side);
            ushort a = g.RoomAt(door.I, door.J);
            ushort b = g.RoomAt(door.I + di, door.J + dj);
            bool matches = (a == door.RoomA && b == door.RoomB) || (a == door.RoomB && b == door.RoomA);
            // Both sides must be rooms: a door onto empty space (RoomAt = 0) would break the closed hull.
            if (!matches || a == 0 || b == 0 || door.RoomA == door.RoomB)
            {
                throw new InvalidOperationException(
                    $"door {door.RoomA}→{door.RoomB} at ({door.I}, {door.J}) {door.Side} separates rooms {a} and {b}");
            }

            if (!EdgeKinds.IsOpening(door.Kind))
            {
                throw new InvalidOperationException($"door {door.RoomA}→{door.RoomB} has kind {door.Kind}, not an opening");
            }

            EdgeRef edge = LevelGrid.EdgeOfCell(door.I, door.J, door.Side);
            if (!doorEdges.Add((door.Level, edge)))
            {
                throw new InvalidOperationException($"two doors on one edge {edge} at level {door.Level}");
            }

            g.SetEdge(edge, door.Kind, door.LockId);
        }

        if (chamfers > 0)
        {
            Chamfer(layout, grids, seed, chamfers);
        }

        return grids;
    }

    /// <summary>
    /// Outer room corners → chamfered cells (README §3.3): the room's bounding-box corner cell is a plain floor cell of the room,
    /// at least 3 × 3 cells, its two outer edges are walls against nothing (no room, no opening) and so is the cell diagonally
    /// beyond; its two inner edges are open (same room). Chosen by a hash of (seed, room, corner). The outer edges lose their
    /// walls: the diagonal wall closes the room.
    /// </summary>
    private static void Chamfer(DungeonLayout layout, LevelGrid[] grids, ulong seed, double chance)
    {
        ulong key = Hash.Of(seed, (ulong)Stage.Raster, 0xC4A3);
        var openTops = new HashSet<(int, int, int)>(layout.Stairs.Where(s => s.Open).Select(s => (s.LevelTop, s.I, s.J)));
        foreach (Room room in layout.Rooms)
        {
            if (!Chamferable(room.Role))
            {
                continue;
            }

            int i0 = room.Cells.Min(c => c.I), i1 = room.Cells.Max(c => c.I), j0 = room.Cells.Min(c => c.J), j1 = room.Cells.Max(c => c.J);
            if (i1 - i0 < 2 || j1 - j0 < 2)
            {
                continue;
            }

            LevelGrid g = grids[room.Level];
            foreach ((int ci, int cj, Dir dx, Dir dz) in new[] { (i0, j0, Dir.W, Dir.N), (i1, j0, Dir.E, Dir.N), (i0, j1, Dir.W, Dir.S), (i1, j1, Dir.E, Dir.S) })
            {
                // Not next to a pit (its ring takes pit-edge pieces) nor a pit stair's top.
                bool nearPit = false;
                for (int dj = -1; dj <= 1; dj++)
                {
                    for (int di = -1; di <= 1; di++)
                    {
                        nearPit |= g.CellKindAt(ci + di, cj + dj) is CellKind.Pit || openTops.Contains((room.Level, ci + di, cj + dj));
                    }
                }

                if (g.RoomAt(ci, cj) != room.Id || g.CellKindAt(ci, cj) != CellKind.Floor || nearPit)
                {
                    continue;
                }

                (int sx, _) = Dirs.Step(dx);
                (_, int sz) = Dirs.Step(dz);
                EdgeRef ex = LevelGrid.EdgeOfCell(ci, cj, dx), ez = LevelGrid.EdgeOfCell(ci, cj, dz);
                EdgeRef inX = LevelGrid.EdgeOfCell(ci, cj, Dirs.Opposite(dx)), inZ = LevelGrid.EdgeOfCell(ci, cj, Dirs.Opposite(dz));
                bool outerFree = g.EdgeAt(ex) == EdgeKind.Wall && g.EdgeAt(ez) == EdgeKind.Wall
                    && g.RoomAt(ci + sx, cj) == 0 && g.RoomAt(ci, cj + sz) == 0 && g.RoomAt(ci + sx, cj + sz) == 0;
                bool innerOpen = g.EdgeAt(inX) == EdgeKind.None && g.EdgeAt(inZ) == EdgeKind.None;
                if (!outerFree || !innerOpen)
                {
                    continue;
                }

                if (Hash.Unit(Hash.Of(key, (ulong)room.Id, (ulong)dx, (ulong)dz)) >= chance)
                {
                    continue;
                }

                g.SetEdge(ex, EdgeKind.None);
                g.SetEdge(ez, EdgeKind.None);
                g.SetChamfer(ci, cj, (byte)(Dirs.Bit(dx) | Dirs.Bit(dz)));
            }
        }
    }

    private static EdgeKind Classify(LevelGrid g, EdgeRef e)
    {
        ((int I, int J) a, (int I, int J) b) = LevelGrid.CellsOfEdge(e);
        ushort ra = g.RoomAt(a.I, a.J);
        ushort rb = g.RoomAt(b.I, b.J);
        if (ra == rb)
        {
            return EdgeKind.None; // same room, or empty | empty
        }

        return EdgeKind.Wall; // floor | empty (closed hull) or room | room (until a door says otherwise)
    }
}
