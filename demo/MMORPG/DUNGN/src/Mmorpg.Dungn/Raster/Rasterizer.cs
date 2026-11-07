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
    public static LevelGrid[] Rasterize(DungeonLayout layout)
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
        foreach (Room room in layout.Rooms)
        {
            LevelGrid g = grids[room.Level];
            foreach ((int i, int j) in room.Cells)
            {
                CellKind kind = stairTop.Contains((room.Level, i, j)) ? CellKind.StairTop
                    : stairBottom.Contains((room.Level, i, j)) ? CellKind.StairBottom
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

        return grids;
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
