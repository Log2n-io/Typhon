using Mmorpg.Dungn.Core;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;

namespace Mmorpg.Dungn.Tiles;

/// <summary>
/// Slot grids → pieces (README §3.4, half-edge rule §2.1):
/// <list type="number">
/// <item>Vertices first: a corner / T / cross wall mask gets a joint piece, which claims its arms' half-edges.</item>
/// <item>Edges: an opening gets its full piece; a wall-class edge gets a full piece if both halves are free, a half
/// piece on the free half if one is, nothing if none is.</item>
/// <item>Cells: one floor piece per floor cell.</item>
/// </list>
/// Each choice (candidate, rotation) is a hash of (seed, stage Tiles, slot), so a slot's piece does not depend on how
/// many draws other slots made.
/// </summary>
public sealed class TilePlacer
{
    private readonly ITileSource _source;
    private readonly string _theme;
    private readonly ulong _key;
    private readonly Dictionary<(int Level, int I, int J), StairLink> _stairAt = [];
    private readonly List<(TileChoice C, int RotMask)> _fits = [];

    public TilePlacer(ITileSource source, string theme, ulong seed)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
        _theme = theme;
        _key = Hash.Of(seed, (ulong)Stage.Tiles);
    }

    public TilePlacement Place(IReadOnlyList<LevelGrid> grids, DungeonLayout layout)
    {
        var result = new TilePlacement { Assets = new AssetTable(), Pieces = [], Gaps = [] };
        _stairAt.Clear();
        foreach (StairLink s in layout.Stairs)
        {
            _stairAt[(s.LevelTop + 1, s.I, s.J)] = s;
        }

        foreach (LevelGrid g in grids)
        {
            PlaceLevel(g, layout, result);
        }

        return result;
    }

    private void PlaceLevel(LevelGrid g, DungeonLayout layout, TilePlacement r)
    {
        var claims = new HalfEdgeClaims(g.Width, g.Depth);

        // 1. Joints.
        for (int j = 0; j <= g.Depth; j++)
        {
            for (int i = 0; i <= g.Width; i++)
            {
                byte mask = g.WallMask(i, j);
                if (Dirs.Count(mask) < 2 || Dirs.IsStraight(mask))
                {
                    continue;
                }

                var q = new TileQuery(SlotKind.Vertex, EdgeKind.Wall, _theme, RoleNear(g, layout, i, j));
                if (!TryPick(q, PieceSlot.Vertex, g.Level, i, j, mask, front: null, out TileChoice c, out int rot))
                {
                    r.Gaps.Add(new PlacementGap(g.Level, PieceSlot.Vertex, i, j, $"no joint for mask {mask:b4}"));
                    continue;
                }

                Add(r, c, PieceSlot.Vertex, rot, i, j, g.Level);
                foreach (Dir d in Dirs.All)
                {
                    if ((mask & Dirs.Bit(d)) != 0)
                    {
                        claims.Claim(LevelGrid.ArmOfVertex(i, j, d));
                    }
                }
            }
        }

        // 1b. Free-standing pillars of pillared halls: vertex pieces with no covers.
        foreach (Pillar pl in layout.Pillars)
        {
            if (pl.Level != g.Level)
            {
                continue;
            }

            var q = new TileQuery(SlotKind.Vertex, EdgeKind.None, _theme, RoleOf(layout, (ushort)pl.Room));
            if (!TryPick(q, PieceSlot.Vertex, g.Level, pl.I, pl.J, needArms: 0, front: null, out TileChoice c, out int rot))
            {
                r.Gaps.Add(new PlacementGap(g.Level, PieceSlot.Vertex, pl.I, pl.J, "no pillar piece"));
                continue;
            }

            Add(r, c, PieceSlot.Vertex, rot, pl.I, pl.J, g.Level);
        }

        // 2. Edges.
        for (int j = 0; j <= g.Depth; j++)
        {
            for (int i = 0; i < g.Width; i++)
            {
                PlaceEdge(g, layout, r, claims, new EdgeRef(EdgeAxis.X, i, j));
            }
        }

        for (int j = 0; j < g.Depth; j++)
        {
            for (int i = 0; i <= g.Width; i++)
            {
                PlaceEdge(g, layout, r, claims, new EdgeRef(EdgeAxis.Z, i, j));
            }
        }

        // 3. Floors and stair ramps (the stair's upper cell is a hole: no piece).
        for (int j = 0; j < g.Depth; j++)
        {
            for (int i = 0; i < g.Width; i++)
            {
                if (g.CellKindAt(i, j) == CellKind.StairBottom)
                {
                    PlaceStair(g, layout, r, i, j);
                    continue;
                }

                if (g.CellKindAt(i, j) != CellKind.Floor)
                {
                    continue;
                }

                var q = new TileQuery(SlotKind.Cell, EdgeKind.None, _theme, RoleOf(layout, g.RoomAt(i, j)));
                if (!TryPick(q, PieceSlot.Cell, g.Level, i, j, needArms: 0, front: null, out TileChoice c, out int rot))
                {
                    r.Gaps.Add(new PlacementGap(g.Level, PieceSlot.Cell, i, j, "no floor piece"));
                    continue;
                }

                Add(r, c, PieceSlot.Cell, rot, i, j, g.Level);
            }
        }
    }

    /// <summary>Ramp at a stair's lower cell, rotated so it rises towards the stair's upper door (rotation 0 rises to N).</summary>
    private void PlaceStair(LevelGrid g, DungeonLayout layout, TilePlacement r, int i, int j)
    {
        _stairAt.TryGetValue((g.Level, i, j), out StairLink s);
        IReadOnlyList<TileChoice> all = _source.Query(new TileQuery(SlotKind.Stair, EdgeKind.None, _theme, RoomRole.Stair));
        if (s is null || all.Count == 0)
        {
            r.Gaps.Add(new PlacementGap(g.Level, PieceSlot.Cell, i, j, s is null ? "stair cell without a link" : "no stair piece"));
            return;
        }

        int rot = ((int)s.Rise - (int)Dir.N) & 3;
        ulong h = Hash.Of(_key, 7, (ulong)(uint)g.Level, (ulong)(uint)i, (ulong)(uint)j);
        Add(r, all[(int)(h % (ulong)all.Count)], PieceSlot.Cell, rot, i, j, g.Level);
    }

    private void PlaceEdge(LevelGrid g, DungeonLayout layout, TilePlacement r, HalfEdgeClaims claims, EdgeRef e)
    {
        EdgeKind kind = g.EdgeAt(e);
        if (kind == EdgeKind.None)
        {
            return;
        }

        bool lowFree = !claims.IsClaimed(new HalfEdgeRef(e, false));
        bool highFree = !claims.IsClaimed(new HalfEdgeRef(e, true));
        PieceSlot slot = e.Axis == EdgeAxis.X ? PieceSlot.EdgeX : PieceSlot.EdgeZ;

        // Arms relative to the edge midpoint: the low half points back to the start vertex (W for X-edges, N for Z-edges).
        Dir lowArm = e.Axis == EdgeAxis.X ? Dir.W : Dir.N;
        Dir highArm = Dirs.Opposite(lowArm);
        byte need = 0;
        if (lowFree)
        {
            need |= Dirs.Bit(lowArm);
        }

        if (highFree)
        {
            need |= Dirs.Bit(highArm);
        }

        if (EdgeKinds.IsOpening(kind) && need != (Dirs.Bit(lowArm) | Dirs.Bit(highArm)))
        {
            r.Gaps.Add(new PlacementGap(g.Level, slot, e.I, e.J, $"{kind} edge has a claimed half"));
            return;
        }

        if (need == 0)
        {
            return; // both halves owned by joints
        }

        // Which way may a one-sided piece face: towards the floor side when exactly one side is floor.
        ((int I, int J) a, (int I, int J) b) = LevelGrid.CellsOfEdge(e);
        bool aFloor = g.RoomAt(a.I, a.J) != 0;
        bool bFloor = g.RoomAt(b.I, b.J) != 0;
        Dir? front = null;
        Dir towardsB = e.Axis == EdgeAxis.X ? Dir.S : Dir.E;
        if (aFloor != bFloor)
        {
            front = bFloor ? towardsB : Dirs.Opposite(towardsB);
        }
        else if (aFloor && kind == EdgeKind.Arch)
        {
            // An open arch between two rooms reads the same from both sides (wall_open_scaffold, faces +z, the only open
            // arch since catalogue 49): it may face B. One-sided doors, windows and walls keep requiring a single floor side:
            // their backs are not finished.
            front = towardsB;
        }

        ushort room = bFloor ? g.RoomAt(b.I, b.J) : g.RoomAt(a.I, a.J);
        var q = new TileQuery(SlotKind.Edge, kind, _theme, RoleOf(layout, room));
        if (!TryPick(q, slot, g.Level, e.I, e.J, need, front, out TileChoice c, out int rot))
        {
            r.Gaps.Add(new PlacementGap(g.Level, slot, e.I, e.J, $"no {kind} piece for arms {need:b4}"));
            return;
        }

        Add(r, c, slot, rot, e.I, e.J, g.Level);
        if (lowFree)
        {
            claims.Claim(new HalfEdgeRef(e, false));
        }

        if (highFree)
        {
            claims.Claim(new HalfEdgeRef(e, true));
        }
    }

    /// <summary>
    /// Picks a (candidate, rotation) whose rotated covers equal <paramref name="needArms"/> (0 = cell pieces: any allowed
    /// rotation) and, for one-sided pieces, whose rotated front (+Z) equals <paramref name="front"/>.
    /// </summary>
    private bool TryPick(
        in TileQuery q,
        PieceSlot slot,
        int level,
        int i,
        int j,
        byte needArms,
        Dir? front,
        out TileChoice choice,
        out int rot)
    {
        IReadOnlyList<TileChoice> all = _source.Query(q);
        Span<int> rots = stackalloc int[4];
        double total = 0;
        List<(TileChoice C, int RotMask)> fits = _fits;
        fits.Clear();
        foreach (TileChoice c in all)
        {
            if (!(c.Weight > 0))
            {
                continue; // a zero / negative weight is never picked, even by rounding drift
            }

            int mask = 0;
            for (int k = 0; k < 4; k++)
            {
                if ((c.Geometry.RotationMask & (1 << k)) == 0)
                {
                    continue;
                }

                if (needArms != 0 && Dirs.RotateMask(c.Geometry.Covers, k) != needArms)
                {
                    continue;
                }

                if (!c.Geometry.TwoSided && (front is null || Dirs.Rotate(Dir.S, k) != front.Value))
                {
                    continue;
                }

                mask |= 1 << k;
            }

            if (mask != 0)
            {
                fits.Add((c, mask));
                total += c.Weight;
            }
        }

        choice = null;
        rot = 0;
        if (fits.Count == 0 || total <= 0)
        {
            return false;
        }

        ulong h = Hash.Of(_key, (ulong)slot, (ulong)(uint)level, (ulong)(uint)i, (ulong)(uint)j);
        double pickAt = Hash.Unit(h) * total;
        (TileChoice C, int RotMask) pick = fits[^1];
        foreach ((TileChoice C, int RotMask) f in fits)
        {
            pickAt -= f.C.Weight;
            if (pickAt < 0)
            {
                pick = f;
                break;
            }
        }

        int n = 0;
        for (int k = 0; k < 4; k++)
        {
            if ((pick.RotMask & (1 << k)) != 0)
            {
                rots[n++] = k;
            }
        }

        choice = pick.C;
        rot = rots[(int)(Hash.Mix(h) % (ulong)n)];
        return true;
    }

    private static void Add(TilePlacement r, TileChoice c, PieceSlot slot, int rot, int i, int j, int level) =>
        r.Pieces.Add(new PlacedPiece(r.Assets.Intern(c), slot, (byte)rot, checked((short)i), checked((short)j), checked((sbyte)level), 0));

    private static RoomRole RoleOf(DungeonLayout layout, ushort room) =>
        room == 0 || room > layout.Rooms.Count ? RoomRole.Corridor : layout.Rooms[room - 1].Role;

    private static RoomRole RoleNear(LevelGrid g, DungeonLayout layout, int i, int j)
    {
        for (int dj = -1; dj <= 0; dj++)
        {
            for (int di = -1; di <= 0; di++)
            {
                ushort room = g.RoomAt(i + di, j + dj);
                if (room != 0)
                {
                    return RoleOf(layout, room);
                }
            }
        }

        return RoomRole.Corridor;
    }

    /// <summary>Two bits per edge: which halves are already owned by a piece.</summary>
    private sealed class HalfEdgeClaims
    {
        private readonly int _width;
        private readonly byte[] _x;
        private readonly byte[] _z;

        public HalfEdgeClaims(int width, int depth)
        {
            _width = width;
            _x = new byte[width * (depth + 1)];
            _z = new byte[(width + 1) * depth];
        }

        public bool IsClaimed(HalfEdgeRef h) => (Slot(h.Edge) & Bit(h)) != 0;

        public void Claim(HalfEdgeRef h) => Slot(h.Edge) |= Bit(h);

        private static byte Bit(HalfEdgeRef h) => h.High ? (byte)2 : (byte)1;

        private ref byte Slot(EdgeRef e) => ref e.Axis == EdgeAxis.X ? ref _x[e.J * _width + e.I] : ref _z[e.J * (_width + 1) + e.I];
    }
}
