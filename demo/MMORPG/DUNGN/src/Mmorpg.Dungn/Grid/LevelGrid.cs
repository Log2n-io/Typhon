namespace Mmorpg.Dungn.Grid;

public enum CellKind : byte
{
    Empty = 0,
    Floor = 1,

    /// <summary>The hole a stair opens in the upper level: no floor, walled, entered by its door.</summary>
    StairTop = 2,

    /// <summary>The stair's ramp, on the lower level, rising to the upper level's floor.</summary>
    StairBottom = 3,

    /// <summary>A pit's hole: part of its room, no floor, no walls; the pit room lies one level down.</summary>
    Pit = 4,
}

/// <summary>Edge state, stored once per edge so both sides share it (README §3.3).</summary>
public enum EdgeKind : byte
{
    None = 0,
    Wall = 1,
    Door = 2,
    Gate = 3,
    Secret = 4,
    Window = 5,
    Arch = 6,
}

public static class EdgeKinds
{
    /// <summary>Wall-class edges take part in vertex joint masks; everything else is a full-edge opening (§2.1).</summary>
    public static bool IsWallClass(EdgeKind k) => k == EdgeKind.Wall;

    public static bool IsOpening(EdgeKind k) => k is EdgeKind.Door or EdgeKind.Gate or EdgeKind.Secret or EdgeKind.Window or EdgeKind.Arch;

    /// <summary>A walker can cross it (a gate needs its key, a secret needs to be found).</summary>
    public static bool IsPassage(EdgeKind k) => k is EdgeKind.Door or EdgeKind.Gate or EdgeKind.Secret or EdgeKind.Arch;
}

/// <summary>
/// One level's three slot spaces (README §3.3) on a <c>Width × Depth</c> cell grid.
/// <list type="bullet">
/// <item>Cell (i, j) spans x ∈ [4i, 4i+4], z ∈ [4j, 4j+4] (grid units of <c>cell_m</c>).</item>
/// <item>Vertex (i, j) is the point (4i, 4j); there are (W+1) × (D+1).</item>
/// <item>X-edge (i, j) runs along +X from vertex (i, j) to (i+1, j); it separates cell (i, j−1) (north) from (i, j)
/// (south). There are W × (D+1).</item>
/// <item>Z-edge (i, j) runs along +Z from vertex (i, j) to (i, j+1); it separates cell (i−1, j) (west) from (i, j)
/// (east). There are (W+1) × D.</item>
/// </list>
/// </summary>
public sealed class LevelGrid
{
    private readonly CellKind[] _cellKind;
    private readonly ushort[] _cellRoom;
    private readonly EdgeKind[] _xEdges;
    private readonly EdgeKind[] _zEdges;
    private readonly ushort[] _xEdgeTag;
    private readonly ushort[] _zEdgeTag;
    private readonly byte[] _chamfer;

    public LevelGrid(int level, int width, int depth)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(depth);
        Level = level;
        Width = width;
        Depth = depth;
        _cellKind = new CellKind[width * depth];
        _cellRoom = new ushort[width * depth];
        _xEdges = new EdgeKind[width * (depth + 1)];
        _zEdges = new EdgeKind[(width + 1) * depth];
        _xEdgeTag = new ushort[_xEdges.Length];
        _zEdgeTag = new ushort[_zEdges.Length];
        _chamfer = new byte[width * depth];
    }

    /// <summary>
    /// The outer corner a chamfered floor cell cuts (two <see cref="Dirs.Bit"/> bits, e.g. N|W), 0 for none: a 45° wall runs
    /// across the cell between the two vertices next to that corner; the corner's two outer edges carry no wall.
    /// </summary>
    public byte ChamferAt(int i, int j) => InBounds(i, j) ? _chamfer[j * Width + i] : (byte)0;

    public void SetChamfer(int i, int j, byte corner) => _chamfer[j * Width + i] = corner;

    /// <summary>
    /// Signed distance (m) from the diagonal of a chamfered cell, positive towards the cut corner, at cell-local (x, z) ∈
    /// [0, 4]² (x east, z south). The diagonal joins the two vertices next to the cut corner (a + b = 4 below).
    /// </summary>
    public static double ChamferDistance(byte corner, double x, double z, double cellM = 4)
    {
        double a = (corner & Dirs.Bit(Dir.E)) != 0 ? x : cellM - x;
        double b = (corner & Dirs.Bit(Dir.S)) != 0 ? z : cellM - z;
        return (a + b - cellM) / Math.Sqrt(2);
    }

    public int Level { get; }

    public int Width { get; }

    public int Depth { get; }

    public bool InBounds(int i, int j) => (uint)i < (uint)Width && (uint)j < (uint)Depth;

    public CellKind CellKindAt(int i, int j) => InBounds(i, j) ? _cellKind[j * Width + i] : CellKind.Empty;

    /// <summary>Room id (1-based) of a cell, 0 when none or out of bounds.</summary>
    public ushort RoomAt(int i, int j) => InBounds(i, j) ? _cellRoom[j * Width + i] : (ushort)0;

    public void SetCell(int i, int j, CellKind kind, ushort room)
    {
        if (!InBounds(i, j))
        {
            throw new ArgumentOutOfRangeException(nameof(i), $"cell ({i}, {j}) outside {Width}×{Depth}");
        }

        _cellKind[j * Width + i] = kind;
        _cellRoom[j * Width + i] = room;
    }

    public bool HasXEdge(int i, int j) => (uint)i < (uint)Width && (uint)j <= (uint)Depth;

    public bool HasZEdge(int i, int j) => (uint)i <= (uint)Width && (uint)j < (uint)Depth;

    public EdgeKind XEdge(int i, int j) => HasXEdge(i, j) ? _xEdges[j * Width + i] : EdgeKind.None;

    public EdgeKind ZEdge(int i, int j) => HasZEdge(i, j) ? _zEdges[j * (Width + 1) + i] : EdgeKind.None;

    /// <summary>Lock id (gate) or other per-edge tag, 0 = none.</summary>
    public ushort XEdgeTag(int i, int j) => HasXEdge(i, j) ? _xEdgeTag[j * Width + i] : (ushort)0;

    public ushort ZEdgeTag(int i, int j) => HasZEdge(i, j) ? _zEdgeTag[j * (Width + 1) + i] : (ushort)0;

    public void SetXEdge(int i, int j, EdgeKind kind, ushort tag = 0)
    {
        if (!HasXEdge(i, j))
        {
            throw new ArgumentOutOfRangeException(nameof(i), $"x-edge ({i}, {j}) outside");
        }

        _xEdges[j * Width + i] = kind;
        _xEdgeTag[j * Width + i] = tag;
    }

    public void SetZEdge(int i, int j, EdgeKind kind, ushort tag = 0)
    {
        if (!HasZEdge(i, j))
        {
            throw new ArgumentOutOfRangeException(nameof(i), $"z-edge ({i}, {j}) outside");
        }

        _zEdges[j * (Width + 1) + i] = kind;
        _zEdgeTag[j * (Width + 1) + i] = tag;
    }

    /// <summary>The edge on side <paramref name="side"/> of cell (i, j), as (axis, i, j) in edge coordinates.</summary>
    public static EdgeRef EdgeOfCell(int i, int j, Dir side) => side switch
    {
        Dir.N => new EdgeRef(EdgeAxis.X, i, j),
        Dir.S => new EdgeRef(EdgeAxis.X, i, j + 1),
        Dir.W => new EdgeRef(EdgeAxis.Z, i, j),
        _ => new EdgeRef(EdgeAxis.Z, i + 1, j),
    };

    public EdgeKind EdgeAt(EdgeRef e) => e.Axis == EdgeAxis.X ? XEdge(e.I, e.J) : ZEdge(e.I, e.J);

    public ushort EdgeTagAt(EdgeRef e) => e.Axis == EdgeAxis.X ? XEdgeTag(e.I, e.J) : ZEdgeTag(e.I, e.J);

    public void SetEdge(EdgeRef e, EdgeKind kind, ushort tag = 0)
    {
        if (e.Axis == EdgeAxis.X)
        {
            SetXEdge(e.I, e.J, kind, tag);
        }
        else
        {
            SetZEdge(e.I, e.J, kind, tag);
        }
    }

    /// <summary>
    /// Arm <paramref name="arm"/> of vertex (i, j) as a half-edge: E = low half of X-edge (i, j), W = high half of X-edge
    /// (i−1, j), S = low half of Z-edge (i, j), N = high half of Z-edge (i, j−1). "Low" = the half touching the edge's
    /// start vertex.
    /// </summary>
    public static HalfEdgeRef ArmOfVertex(int i, int j, Dir arm) => arm switch
    {
        Dir.E => new HalfEdgeRef(new EdgeRef(EdgeAxis.X, i, j), false),
        Dir.W => new HalfEdgeRef(new EdgeRef(EdgeAxis.X, i - 1, j), true),
        Dir.S => new HalfEdgeRef(new EdgeRef(EdgeAxis.Z, i, j), false),
        _ => new HalfEdgeRef(new EdgeRef(EdgeAxis.Z, i, j - 1), true),
    };

    public bool HasEdge(EdgeRef e) => e.Axis == EdgeAxis.X ? HasXEdge(e.I, e.J) : HasZEdge(e.I, e.J);

    /// <summary>4-bit mask of the wall-class arms at vertex (i, j) (README §2.1 rule 1).</summary>
    public byte WallMask(int i, int j)
    {
        byte m = 0;
        foreach (Dir d in Dirs.All)
        {
            EdgeRef e = ArmOfVertex(i, j, d).Edge;
            if (HasEdge(e) && EdgeKinds.IsWallClass(EdgeAt(e)))
            {
                m |= Dirs.Bit(d);
            }
        }

        return m;
    }

    /// <summary>The two cells an edge separates: (north or west cell, south or east cell).</summary>
    public static ((int I, int J) A, (int I, int J) B) CellsOfEdge(EdgeRef e) =>
        e.Axis == EdgeAxis.X ? ((e.I, e.J - 1), (e.I, e.J)) : ((e.I - 1, e.J), (e.I, e.J));
}

public enum EdgeAxis : byte
{
    X = 0,
    Z = 1,
}

public readonly record struct EdgeRef(EdgeAxis Axis, int I, int J);

/// <summary>Half of an edge: <see cref="High"/> = the half touching the edge's end vertex.</summary>
public readonly record struct HalfEdgeRef(EdgeRef Edge, bool High);
