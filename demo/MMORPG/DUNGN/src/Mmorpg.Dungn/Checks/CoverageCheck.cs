using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Tiles;

namespace Mmorpg.Dungn.Checks;

/// <summary>
/// A failed check. <see cref="Scope"/> says what (I, J) address: <c>grid</c> = a cell / edge / vertex of
/// <see cref="Level"/>; <c>graph</c> = I is a graph node id (or a lock id for lock codes), J unused.
/// </summary>
public readonly record struct CheckIssue(string Code, int Level, int I, int J, string Detail, string Scope = "grid");

/// <summary>
/// Connector / overlap / gap check on slots (README §3.4), recomputed from the placed pieces and their declared
/// geometry only, so it does not trust the placer:
/// <list type="bullet">
/// <item><c>connector-mismatch</c>: a piece in a slot its anchor does not fit; a piece realising an edge state other
/// than the edge's; an opening not covering its whole edge; a joint whose arms differ from the vertex's wall mask
/// (recomputed here from the edges); a non-ramp piece on a stair cell, a ramp on a floor cell, or a ramp not rising
/// towards its stair's upper door; a piece on a level with no grid.</item>
/// <item><c>overlap</c>: a half-edge, a cell or a vertex covered by two pieces.</item>
/// <item><c>gap</c>: a non-none half-edge, a floor / stair-bottom cell, or a corner / T / cross vertex with no piece.</item>
/// </list>
/// The AABB overlap test of §3.4 is deferred to M3: placeholder pieces are exactly their declared covers, so it only
/// becomes informative with catalogue geometry.
/// </summary>
public static class CoverageCheck
{
    public static List<CheckIssue> Run(
        IReadOnlyList<LevelGrid> grids,
        TilePlacement placement,
        IReadOnlyList<StairLink> stairs = null,
        IReadOnlyList<Pillar> pillars = null)
    {
        var issues = new List<CheckIssue>();
        var byLevel = new List<PlacedPiece>[grids.Count];
        for (int k = 0; k < grids.Count; k++)
        {
            byLevel[k] = [];
        }

        foreach (PlacedPiece piece in placement.Pieces)
        {
            if (piece.Level < 0 || piece.Level >= grids.Count)
            {
                issues.Add(new CheckIssue("connector-mismatch", piece.Level, piece.I, piece.J, $"{placement.Assets.Entries[piece.Asset].Id} on level {piece.Level}, which has no grid"));
                continue;
            }

            byLevel[piece.Level].Add(piece);
        }

        var rise = new Dictionary<(int L, int I, int J), Dir>();
        foreach (StairLink s in stairs ?? [])
        {
            rise[(s.LevelTop + 1, s.I, s.J)] = s.Rise;
        }

        var pillarAt = new HashSet<(int L, int I, int J)>();
        foreach (Pillar p in pillars ?? [])
        {
            pillarAt.Add((p.Level, p.I, p.J));
        }

        foreach (LevelGrid g in grids)
        {
            RunLevel(g, byLevel[g.Level], placement.Assets, rise, pillarAt, issues);
        }

        return issues;
    }

    private static void RunLevel(
        LevelGrid g,
        List<PlacedPiece> pieces,
        AssetTable assets,
        Dictionary<(int L, int I, int J), Dir> rise,
        HashSet<(int L, int I, int J)> pillarAt,
        List<CheckIssue> issues)
    {
        var halfX = new byte[g.Width * (g.Depth + 1) * 2];
        var halfZ = new byte[(g.Width + 1) * g.Depth * 2];
        var cells = new byte[g.Width * g.Depth];
        var vertices = new byte[(g.Width + 1) * (g.Depth + 1)];
        var diagonals = new byte[g.Width * g.Depth];
        var ceilings = new byte[g.Width * g.Depth];
        // A chamfered cell's two diagonal end vertices take a pillar (the 135° joint with the straight walls).
        var chamferEnds = new HashSet<(int, int)>();
        for (int j = 0; j < g.Depth; j++)
        {
            for (int i = 0; i < g.Width; i++)
            {
                byte c = g.ChamferAt(i, j);
                if (c != 0)
                {
                    foreach ((int, int) v in ChamferEnds(i, j, c))
                    {
                        chamferEnds.Add(v);
                    }
                }
            }
        }

        foreach (PlacedPiece piece in pieces)
        {
            TileGeometry geo = assets.Entries[piece.Asset].Geometry;
            string id = assets.Entries[piece.Asset].Id;
            byte arms = Dirs.RotateMask(geo.Covers, piece.Rot);
            switch (piece.Slot)
            {
                case PieceSlot.Cell when geo.Serves == EdgeKind.Wall:
                    CheckDiagonal(g, piece, id, diagonals, issues);
                    break;

                case PieceSlot.Cell when geo.Ceiling:
                    // Over a room cell only, one per cell (the placer skips cells whose level above has a room: its floor).
                    if (g.CellKindAt(piece.I, piece.J) == CellKind.Empty)
                    {
                        issues.Add(new CheckIssue("connector-mismatch", g.Level, piece.I, piece.J, $"ceiling {id} over an empty cell"));
                    }
                    else if (++ceilings[piece.J * g.Width + piece.I] > 1)
                    {
                        issues.Add(new CheckIssue("overlap", g.Level, piece.I, piece.J, $"second ceiling {id}"));
                    }

                    break;

                case PieceSlot.Cell:
                    CheckCell(g, piece, geo, id, rise, cells, issues);
                    break;

                case PieceSlot.Vertex when arms == 0 && geo.Serves == EdgeKind.Wall:
                    // A wall cap (cave joint): where a wall meets another wall or an opening.
                    if (!TilePlacer.CapVertex(g, piece.I, piece.J))
                    {
                        issues.Add(new CheckIssue("connector-mismatch", g.Level, piece.I, piece.J, $"cap {id} on vertex ({piece.I}, {piece.J}) where no wall meets"));
                    }
                    else if (++vertices[piece.J * (g.Width + 1) + piece.I] > 1)
                    {
                        issues.Add(new CheckIssue("overlap", g.Level, piece.I, piece.J, $"second piece {id} on a capped vertex"));
                    }

                    break;

                case PieceSlot.Vertex when arms == 0 && chamferEnds.Contains((piece.I, piece.J)):
                    // The pillar at a diagonal wall's end (it stands where the diagonal meets the straight wall).
                    if (geo.Anchor != TileAnchor.Vertex || geo.Serves != EdgeKind.None)
                    {
                        issues.Add(new CheckIssue("connector-mismatch", g.Level, piece.I, piece.J, $"{id} on a chamfer end vertex is not a pillar"));
                    }
                    else if (++vertices[piece.J * (g.Width + 1) + piece.I] > 1)
                    {
                        issues.Add(new CheckIssue("overlap", g.Level, piece.I, piece.J, $"second piece {id} on a chamfer end vertex"));
                    }

                    break;

                case PieceSlot.Vertex when arms == 0:
                    // A free-standing pillar: only where the layout put one, on a vertex no wall meets.
                    if (geo.Anchor != TileAnchor.Vertex || geo.Serves != EdgeKind.None || !pillarAt.Contains((g.Level, piece.I, piece.J)) || Mask(g, piece.I, piece.J) != 0)
                    {
                        issues.Add(new CheckIssue("connector-mismatch", g.Level, piece.I, piece.J, $"{id} (no covers) on vertex ({piece.I}, {piece.J}), which is not a free pillar vertex"));
                    }
                    else if (++vertices[piece.J * (g.Width + 1) + piece.I] > 1)
                    {
                        issues.Add(new CheckIssue("overlap", g.Level, piece.I, piece.J, $"second piece {id} on a pillar vertex"));
                    }

                    break;

                case PieceSlot.Vertex:
                    if (geo.Anchor != TileAnchor.Vertex || piece.I < 0 || piece.J < 0 || piece.I > g.Width || piece.J > g.Depth)
                    {
                        issues.Add(new CheckIssue("connector-mismatch", g.Level, piece.I, piece.J, $"{id} (anchor {geo.Anchor}, arms {arms:b4}) is not a joint for vertex ({piece.I}, {piece.J})"));
                        break;
                    }

                    if (++vertices[piece.J * (g.Width + 1) + piece.I] > 1)
                    {
                        issues.Add(new CheckIssue("overlap", g.Level, piece.I, piece.J, $"second joint {id} on a vertex"));
                    }

                    byte mask = Mask(g, piece.I, piece.J);
                    if (arms != mask)
                    {
                        issues.Add(new CheckIssue("connector-mismatch", g.Level, piece.I, piece.J, $"{id} arms {arms:b4} ≠ vertex wall mask {mask:b4}"));
                    }

                    foreach (Dir d in Dirs.All)
                    {
                        if ((arms & Dirs.Bit(d)) != 0)
                        {
                            Cover(g, LevelGrid.ArmOfVertex(piece.I, piece.J, d), geo.Serves, id, halfX, halfZ, issues);
                        }
                    }

                    break;

                default:
                    var e = new EdgeRef(piece.Slot == PieceSlot.EdgeX ? EdgeAxis.X : EdgeAxis.Z, piece.I, piece.J);
                    Dir lowArm = e.Axis == EdgeAxis.X ? Dir.W : Dir.N;
                    Dir highArm = Dirs.Opposite(lowArm);
                    byte both = (byte)(Dirs.Bit(lowArm) | Dirs.Bit(highArm));
                    if (geo.Anchor != TileAnchor.EdgeMid || arms == 0 || (arms & ~both) != 0)
                    {
                        issues.Add(new CheckIssue("connector-mismatch", g.Level, e.I, e.J, $"{id} (anchor {geo.Anchor}, arms {arms:b4}) does not lie on its {e.Axis}-edge"));
                        break;
                    }

                    if (EdgeKinds.IsOpening(geo.Serves) && arms != both)
                    {
                        issues.Add(new CheckIssue("connector-mismatch", g.Level, e.I, e.J, $"{id}: an opening must cover its whole edge"));
                    }

                    if ((arms & Dirs.Bit(lowArm)) != 0)
                    {
                        Cover(g, new HalfEdgeRef(e, false), geo.Serves, id, halfX, halfZ, issues);
                    }

                    if ((arms & Dirs.Bit(highArm)) != 0)
                    {
                        Cover(g, new HalfEdgeRef(e, true), geo.Serves, id, halfX, halfZ, issues);
                    }

                    break;
            }
        }

        for (int j = 0; j <= g.Depth; j++)
        {
            for (int i = 0; i < g.Width; i++)
            {
                Gaps(g, new EdgeRef(EdgeAxis.X, i, j), halfX, halfZ, issues);
            }
        }

        for (int j = 0; j < g.Depth; j++)
        {
            for (int i = 0; i <= g.Width; i++)
            {
                Gaps(g, new EdgeRef(EdgeAxis.Z, i, j), halfX, halfZ, issues);
            }
        }

        for (int j = 0; j < g.Depth; j++)
        {
            for (int i = 0; i < g.Width; i++)
            {
                if (g.CellKindAt(i, j) is CellKind.Floor or CellKind.StairBottom && cells[j * g.Width + i] == 0)
                {
                    issues.Add(new CheckIssue("gap", g.Level, i, j, $"{g.CellKindAt(i, j)} cell without a piece"));
                }
            }
        }

        // A corner / T / cross vertex needs its joint (half walls alone leave the outer corner square open, §2.1).
        for (int j = 0; j <= g.Depth; j++)
        {
            for (int i = 0; i <= g.Width; i++)
            {
                byte mask = Mask(g, i, j);
                bool needsJoint = Dirs.Count(mask) >= 2 && !Dirs.IsStraight(mask);
                if (needsJoint && vertices[j * (g.Width + 1) + i] == 0)
                {
                    issues.Add(new CheckIssue("gap", g.Level, i, j, $"vertex mask {mask:b4} without a joint"));
                }
                else if (pillarAt.Contains((g.Level, i, j)) && vertices[j * (g.Width + 1) + i] == 0)
                {
                    issues.Add(new CheckIssue("gap", g.Level, i, j, "pillar vertex without a pillar"));
                }
                else if (chamferEnds.Contains((i, j)) && vertices[j * (g.Width + 1) + i] == 0)
                {
                    issues.Add(new CheckIssue("gap", g.Level, i, j, "chamfer end vertex without a pillar"));
                }

                if (i < g.Width && j < g.Depth && g.ChamferAt(i, j) != 0 && diagonals[j * g.Width + i] == 0)
                {
                    issues.Add(new CheckIssue("gap", g.Level, i, j, "chamfered cell without its diagonal wall"));
                }
            }
        }
    }

    /// <summary>The two vertices a chamfered cell's diagonal joins: the cell corners next to its cut corner.</summary>
    internal static (int I, int J)[] ChamferEnds(int i, int j, byte corner)
    {
        bool east = (corner & Dirs.Bit(Dir.E)) != 0, south = (corner & Dirs.Bit(Dir.S)) != 0;
        int ci = east ? i + 1 : i, cj = south ? j + 1 : j;
        return [(east ? i : i + 1, cj), (ci, south ? j : j + 1)];
    }

    /// <summary>A diagonal wall: only on a chamfered cell, one per cell, turned so it joins the two vertices next to the cut corner.</summary>
    private static void CheckDiagonal(LevelGrid g, PlacedPiece piece, string id, byte[] diagonals, List<CheckIssue> issues)
    {
        byte corner = g.ChamferAt(piece.I, piece.J);
        if (corner == 0)
        {
            issues.Add(new CheckIssue("connector-mismatch", g.Level, piece.I, piece.J, $"diagonal wall {id} on a cell that is not chamfered"));
            return;
        }

        // Rotation 0 joins (+x,−z) and (−x,+z): it cuts the NW and SE corners; rotation 1 the NE and SW ones.
        bool cutsNwOrSe = corner == (Dirs.Bit(Dir.N) | Dirs.Bit(Dir.W)) || corner == (Dirs.Bit(Dir.S) | Dirs.Bit(Dir.E));
        if ((piece.Rot & 1) != (cutsNwOrSe ? 0 : 1))
        {
            issues.Add(new CheckIssue("connector-mismatch", g.Level, piece.I, piece.J, $"diagonal wall {id} rotation {piece.Rot} does not cut corner {corner:b4}"));
        }

        if (++diagonals[piece.J * g.Width + piece.I] > 1)
        {
            issues.Add(new CheckIssue("overlap", g.Level, piece.I, piece.J, $"second diagonal wall {id}"));
        }
    }

    private static void CheckCell(LevelGrid g, PlacedPiece piece, TileGeometry geo, string id, Dictionary<(int L, int I, int J), Dir> rise, byte[] cells, List<CheckIssue> issues)
    {
        CellKind kind = g.CellKindAt(piece.I, piece.J);
        if (geo.Anchor != TileAnchor.CellCentre || geo.Serves != EdgeKind.None || kind is CellKind.Empty or CellKind.StairTop)
        {
            issues.Add(new CheckIssue("connector-mismatch", g.Level, piece.I, piece.J, $"{id} (anchor {geo.Anchor}) on a {kind} cell"));
            return;
        }

        if (kind == CellKind.StairBottom)
        {
            if (!geo.Ramp)
            {
                issues.Add(new CheckIssue("connector-mismatch", g.Level, piece.I, piece.J, $"{id} on a stair cell is not a ramp"));
            }
            else if (!rise.TryGetValue((g.Level, piece.I, piece.J), out Dir r) || Dirs.Rotate(Dir.N, piece.Rot) != r)
            {
                issues.Add(new CheckIssue("connector-mismatch", g.Level, piece.I, piece.J, $"{id} rotation {piece.Rot} does not rise towards its stair's upper door"));
            }
        }
        else if (geo.Ramp)
        {
            issues.Add(new CheckIssue("connector-mismatch", g.Level, piece.I, piece.J, $"ramp {id} on a floor cell"));
        }

        if (++cells[piece.J * g.Width + piece.I] > 1)
        {
            issues.Add(new CheckIssue("overlap", g.Level, piece.I, piece.J, $"second cell piece {id}"));
        }
    }

    /// <summary>Wall-class arms of vertex (i, j), recomputed here from the edges (not through the placer).</summary>
    private static byte Mask(LevelGrid g, int i, int j)
    {
        byte m = 0;
        if (g.HasXEdge(i, j) && g.XEdge(i, j) == EdgeKind.Wall)
        {
            m |= Dirs.Bit(Dir.E);
        }

        if (g.HasXEdge(i - 1, j) && g.XEdge(i - 1, j) == EdgeKind.Wall)
        {
            m |= Dirs.Bit(Dir.W);
        }

        if (g.HasZEdge(i, j) && g.ZEdge(i, j) == EdgeKind.Wall)
        {
            m |= Dirs.Bit(Dir.S);
        }

        if (g.HasZEdge(i, j - 1) && g.ZEdge(i, j - 1) == EdgeKind.Wall)
        {
            m |= Dirs.Bit(Dir.N);
        }

        return m;
    }

    private static void Cover(LevelGrid g, HalfEdgeRef h, EdgeKind serves, string id, byte[] halfX, byte[] halfZ, List<CheckIssue> issues)
    {
        if (!g.HasEdge(h.Edge))
        {
            issues.Add(new CheckIssue("connector-mismatch", g.Level, h.Edge.I, h.Edge.J, $"{id} covers a half-edge outside the grid"));
            return;
        }

        EdgeKind state = g.EdgeAt(h.Edge);
        if (state != serves)
        {
            issues.Add(new CheckIssue("connector-mismatch", g.Level, h.Edge.I, h.Edge.J, $"{id} ({serves}) on a {state} {h.Edge.Axis}-edge"));
        }

        if (++Count(g, h, halfX, halfZ) > 1)
        {
            issues.Add(new CheckIssue("overlap", g.Level, h.Edge.I, h.Edge.J, $"{h.Edge.Axis}-edge {(h.High ? "high" : "low")} half covered twice ({id})"));
        }
    }

    private static void Gaps(LevelGrid g, EdgeRef e, byte[] halfX, byte[] halfZ, List<CheckIssue> issues)
    {
        if (g.EdgeAt(e) == EdgeKind.None)
        {
            return;
        }

        for (int h = 0; h < 2; h++)
        {
            bool high = h == 1;
            if (Count(g, new HalfEdgeRef(e, high), halfX, halfZ) == 0)
            {
                issues.Add(new CheckIssue("gap", g.Level, e.I, e.J, $"{g.EdgeAt(e)} {e.Axis}-edge {(high ? "high" : "low")} half uncovered"));
            }
        }
    }

    private static ref byte Count(LevelGrid g, HalfEdgeRef h, byte[] halfX, byte[] halfZ)
    {
        int half = h.High ? 1 : 0;
        return ref h.Edge.Axis == EdgeAxis.X
            ? ref halfX[(h.Edge.J * g.Width + h.Edge.I) * 2 + half]
            : ref halfZ[(h.Edge.J * (g.Width + 1) + h.Edge.I) * 2 + half];
    }
}
