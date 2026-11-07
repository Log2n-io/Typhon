using Mmorpg.Dungn.Grid;

namespace Mmorpg.Dungn.Layout;

public enum RoomRole : byte
{
    Entrance,
    Corridor,
    Guard,
    Storage,
    Quarters,
    Library,
    Treasure,
    Shrine,
    Boss,
    Exit,
    Secret,
    Stair,

    /// <summary>The room under a pit: one level below its room, reached by an open stair (PitPlanner).</summary>
    Pit,
}

/// <summary>A room: a polyomino of 4 m cells on one level (README §3.2). Ids are 1-based (0 = no room in grids).</summary>
public sealed record Room(int Id, RoomRole Role, int Level, IReadOnlyList<(int I, int J)> Cells)
{
    /// <summary>Template kind (<see cref="RoomTemplates.Kinds"/>, or corridor / stair): reporting and the variety histogram.</summary>
    public string Shape { get; init; } = "rect";
}

/// <summary>A free-standing pillar on interior vertex (I, J) of a pillared hall (a vertex piece with no covers).</summary>
public readonly record struct Pillar(int Level, int I, int J, int Room);

/// <summary>A passage between two rooms: the edge on side <see cref="Side"/> of cell (I, J), which belongs to RoomA.</summary>
public sealed record Door(int RoomA, int RoomB, int Level, int I, int J, Dir Side, EdgeKind Kind, ushort LockId = 0);

/// <summary>
/// A one-level stair (README §3.2, §3.6): cell (I, J) is the hole on <see cref="LevelTop"/> (room <see cref="TopRoom"/>)
/// and the ramp on <see cref="LevelTop"/> + 1 (room <see cref="BottomRoom"/>). The ramp rises towards <see cref="Rise"/>,
/// the side of the top room's door; the bottom room's door is on the opposite side.
/// </summary>
public sealed record StairLink(ushort Id, int TopRoom, int BottomRoom, int LevelTop, int I, int J, Dir Rise)
{
    /// <summary>A pit's stair: its top cell is a hole of the room above with no walls and no door (PitPlanner).</summary>
    public bool Open { get; init; }
}

/// <summary>Spatial layout: rooms and passages on per-level grids (output of §3.2, input of §3.3).</summary>
public sealed class DungeonLayout
{
    public DungeonLayout(
        int width,
        int depth,
        int levels,
        IReadOnlyList<Room> rooms,
        IReadOnlyList<Door> doors,
        IReadOnlyList<StairLink> stairs = null,
        IReadOnlyList<Pillar> pillars = null)
    {
        for (int k = 0; k < rooms.Count; k++)
        {
            if (rooms[k].Id != k + 1)
            {
                throw new ArgumentException($"room at index {k} has id {rooms[k].Id}: ids must be dense, 1-based, in order (consumers index Rooms[id − 1])");
            }
        }

        Width = width;
        Depth = depth;
        Levels = levels;
        Rooms = rooms;
        Doors = doors;
        Stairs = stairs ?? [];
        Pillars = pillars ?? [];
    }

    public IReadOnlyList<Pillar> Pillars { get; }

    /// <summary>Pit cells (no floor) of rooms, besides each pit's open stair top (PitPlanner).</summary>
    public IReadOnlyList<(int Level, int I, int J)> Pits { get; init; } = [];

    public IReadOnlyList<StairLink> Stairs { get; }

    public int Width { get; }

    public int Depth { get; }

    public int Levels { get; }

    public IReadOnlyList<Room> Rooms { get; }

    public IReadOnlyList<Door> Doors { get; }
}

/// <summary>Hand-made layouts: the M0 fixture and test fixtures.</summary>
public static class FixedLayouts
{
    /// <summary>
    /// M0: entrance (3×3) → corridor (3×1) → boss room (4×4) behind a gate, on a 12 × 6 grid with a 1-cell margin.
    /// Asymmetric on purpose (D12/D16): the boss room is east (+X) of the entrance and reaches further north (−Z).
    /// </summary>
    public static DungeonLayout ThreeRooms()
    {
        var rooms = new List<Room>
        {
            new(1, RoomRole.Entrance, 0, Rect(1, 2, 3, 3)),
            new(2, RoomRole.Corridor, 0, Rect(4, 3, 3, 1)),
            new(3, RoomRole.Boss, 0, Rect(7, 1, 4, 4)),
        };
        var doors = new List<Door>
        {
            new(1, 2, 0, 3, 3, Dir.E, EdgeKind.Door),
            new(2, 3, 0, 6, 3, Dir.E, EdgeKind.Gate, 1),
        };
        return new DungeonLayout(12, 6, 1, rooms, doors);
    }

    /// <summary>The mission graph of <see cref="ThreeRooms"/>: entrance (holds key 1) → corridor → boss behind lock 1.</summary>
    public static Graph.MissionGraph ThreeRoomsGraph() => new(
        [
            new(1, RoomRole.Entrance, 0, 0, 1, 1, 0),
            new(2, RoomRole.Corridor, 0, 1, 2, 0, 1),
            new(3, RoomRole.Boss, 0, 2, 3, 0, 2),
        ],
        [
            new(1, 2, Graph.GraphEdgeKind.Open, 0, false),
            new(2, 3, Graph.GraphEdgeKind.Lock, 1, false),
        ],
        1);

    public static List<(int I, int J)> Rect(int i0, int j0, int w, int d)
    {
        var cells = new List<(int, int)>(w * d);
        for (int j = j0; j < j0 + d; j++)
        {
            for (int i = i0; i < i0 + w; i++)
            {
                cells.Add((i, j));
            }
        }

        return cells;
    }
}
