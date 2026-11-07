using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;

namespace Mmorpg.Dungn.Walk;

[Flags]
public enum WalkFlags : byte
{
    None = 0,
    Walkable = 1,
    Door = 2,
    Stair = 4,
    Hazard = 8,
    Secret = 16,
}

/// <summary>One level's walk grid (README §3.6, §4.3): <see cref="Resolution"/> walk cells per grid cell side (0.5 m).</summary>
public sealed class WalkLevel
{
    public WalkLevel(int level, int i0, int j0, int width, int depth)
    {
        Level = level;
        I0 = i0;
        J0 = j0;
        Width = width;
        Depth = depth;
        Flags = new WalkFlags[width * depth];
        HeightMm = new short[width * depth];
    }

    public int Level { get; }

    /// <summary>Walk-cell coordinates of this grid's first cell.</summary>
    public int I0 { get; }

    public int J0 { get; }

    public int Width { get; }

    public int Depth { get; }

    public WalkFlags[] Flags { get; }

    /// <summary>Floor height in mm above the level base.</summary>
    public short[] HeightMm { get; }
}

/// <summary>Stair link between two levels (README §3.6): only links cross levels. Empty until stairs exist (M2).</summary>
public sealed record WalkLink(ushort Id, byte Kind, int LevelA, int LevelB, IReadOnlyList<(int Level, int X, int Z)> Cells);

public sealed class WalkGrid
{
    public const int Resolution = 8;

    public required IReadOnlyList<WalkLevel> Levels { get; init; }

    public required IReadOnlyList<WalkLink> Links { get; init; }
}

/// <summary>
/// Slot grids → walk grid. Until ASSET publishes colliders with roles, blocking comes from slot states: a wall-class
/// or window edge blocks 0.5 m (one walk cell) on each side; a passage blocks the same strip except its centre 2 m.
/// A stair's ramp (lower level) is walkable with heights rising towards its upper door; its hole (upper level) is not.
/// Each stair is a <see cref="WalkLink"/>: the upper landing (the walk cells in front of the upper door) and the
/// ramp's top row — the only way between levels (README §3.6).
/// </summary>
public static class WalkGridBuilder
{
    private const int R = WalkGrid.Resolution;
    private const int LevelMm = 4000;

    /// <summary>Walk cells of a chamfered cell closer than this to the diagonal (room side) are blocked by its wall.</summary>
    public const double ChamferClearM = 0.5 + 0.25 * 1.4142135623730951;

    public static WalkGrid Build(IReadOnlyList<LevelGrid> grids, IReadOnlyList<StairLink> stairs, double floorWalkHeightM, IReadOnlyList<Pillar> pillars = null)
    {
        var levels = new List<WalkLevel>(grids.Count);
        short h = checked((short)Math.Round(floorWalkHeightM * 1000.0));
        var riseAt = stairs.ToDictionary(s => (s.LevelTop + 1, s.I, s.J), s => s.Rise);
        var openTops = new HashSet<(int, int, int)>(stairs.Where(s => s.Open).Select(s => (s.LevelTop, s.I, s.J)));
        var landings = new HashSet<(int, int, int)>(stairs.Where(s => s.Open).Select(s => (s.LevelTop, s.I + Dirs.Step(s.Rise).Di, s.J + Dirs.Step(s.Rise).Dj)));
        foreach (LevelGrid g in grids)
        {
            var w = new WalkLevel(g.Level, 0, 0, g.Width * R, g.Depth * R);
            for (int j = 0; j < g.Depth; j++)
            {
                for (int i = 0; i < g.Width; i++)
                {
                    CellKind ck = g.CellKindAt(i, j);
                    if (ck is not (CellKind.Floor or CellKind.StairBottom))
                    {
                        continue;
                    }

                    Dir rise = ck == CellKind.StairBottom ? riseAt[(g.Level, i, j)] : Dir.N;
                    (PitContact pit, _, Dir pitSide) = PitRing.Classify(g, i, j, openTops, landings);
                    // One level down, under a pit-edge cell, only the dropped strip is open (its kept part is solid rock).
                    (PitContact under, _, Dir underSide) = g.Level > 0 ? PitRing.Classify(grids[g.Level - 1], i, j, openTops, landings) : (PitContact.None, 0, Dir.N);
                    for (int sz = 0; sz < R; sz++)
                    {
                        for (int sx = 0; sx < R; sx++)
                        {
                            int k = (j * R + sz) * w.Width + i * R + sx;
                            if (ck == CellKind.Floor)
                            {
                                // A chamfered cell: walkable on the room side only, clear of the diagonal wall's footprint (its
                                // 0.5 m half thickness plus half a walk cell's diagonal: a 0.5 m cell touching the band is blocked).
                                byte corner = g.ChamferAt(i, j);
                                if (corner != 0 && LevelGrid.ChamferDistance(corner, (sx + 0.5) * 0.5, (sz + 0.5) * 0.5) > -ChamferClearM)
                                {
                                    continue;
                                }

                                // A pit-edge cell: its floor drops LipM before the pit.
                                if (pit == PitContact.Edge && !PitRing.OnFloor(pitSide, (sx + 0.5) * 0.5, (sz + 0.5) * 0.5))
                                {
                                    continue;
                                }

                                if (under == PitContact.Edge && !PitRing.UnderOpen(underSide, (sx + 0.5) * 0.5, (sz + 0.5) * 0.5))
                                {
                                    continue;
                                }

                                w.Flags[k] = WalkFlags.Walkable;
                                w.HeightMm[k] = h;
                            }
                            else
                            {
                                // Distance (in walk cells) from the rise edge: 0 at the top, R−1 at the bottom.
                                int fromTop = rise switch { Dir.N => sz, Dir.S => R - 1 - sz, Dir.W => sx, _ => R - 1 - sx };
                                w.Flags[k] = WalkFlags.Walkable | WalkFlags.Stair;
                                w.HeightMm[k] = checked((short)(LevelMm - (fromTop + 0.5) * LevelMm / R));
                            }
                        }
                    }

                    foreach (Dir side in Dirs.All)
                    {
                        EdgeRef e = LevelGrid.EdgeOfCell(i, j, side);
                        EdgeKind kind = g.EdgeAt(e);
                        if (kind == EdgeKind.None)
                        {
                            continue;
                        }

                        bool passage = EdgeKinds.IsPassage(kind);
                        for (int t = 0; t < R; t++)
                        {
                            // Strip of walk cells along this side of the cell; t runs along the edge.
                            (int sx, int sz) = side switch
                            {
                                Dir.N => (t, 0),
                                Dir.S => (t, R - 1),
                                Dir.W => (0, t),
                                _ => (R - 1, t),
                            };
                            int k = (j * R + sz) * w.Width + i * R + sx;
                            bool inOpening = passage && t >= 2 && t < R - 2; // centre 2 m of a 4 m edge
                            if (inOpening)
                            {
                                w.Flags[k] |= WalkFlags.Door | (kind == EdgeKind.Secret ? WalkFlags.Secret : WalkFlags.None);
                            }
                            else
                            {
                                w.Flags[k] = WalkFlags.None;
                            }
                        }
                    }

                    // Corner walk cells sit within 0.5 m of a vertex: if any edge meeting there carries a piece, the
                    // post or wall end fills them (else a concave corner leaves an isolated walkable cell in the wall).
                    for (int c = 0; c < 4; c++)
                    {
                        int vi = i + (c & 1);
                        int vj = j + (c >> 1);
                        if (VertexHasPiece(g, vi, vj))
                        {
                            int sx = (c & 1) * (R - 1);
                            int sz = (c >> 1) * (R - 1);
                            w.Flags[(j * R + sz) * w.Width + i * R + sx] = WalkFlags.None;
                        }
                    }
                }
            }

            // A pillar (1.5 m square, centred on its vertex) blocks every walk cell it overlaps: the 4 × 4 around the vertex.
            foreach (Pillar p in pillars ?? [])
            {
                if (p.Level != g.Level)
                {
                    continue;
                }

                for (int dz = -2; dz < 2; dz++)
                {
                    for (int dx = -2; dx < 2; dx++)
                    {
                        int x = p.I * R + dx;
                        int z = p.J * R + dz;
                        if (x >= 0 && z >= 0 && x < w.Width && z < w.Depth)
                        {
                            w.Flags[z * w.Width + x] = WalkFlags.None;
                        }
                    }
                }
            }

            levels.Add(w);
        }

        var links = new List<WalkLink>(stairs.Count);
        foreach (StairLink s in stairs)
        {
            var cells = new List<(int Level, int X, int Z)>();
            (int di, int dj) = Dirs.Step(s.Rise);
            // Upper landing: the strip of the cell in front of the upper door, on its door side, centre 2 m.
            int li = s.I + di;
            int lj = s.J + dj;
            Dir landingSide = Dirs.Opposite(s.Rise);
            foreach ((int x, int z) in Strip(li, lj, landingSide, 0))
            {
                cells.Add((s.LevelTop, x, z));
                if (s.Open)
                {
                    // An open stair (a pit's) has no door: its landing strip is the doorway onto the stair (the flood enters links
                    // from Door / Stair cells only, and nothing is dressed in a doorway).
                    WalkLevel up = levels[s.LevelTop];
                    up.Flags[z * up.Width + x] |= WalkFlags.Door;
                }
            }

            // Ramp top: the second row from the rise edge (the first is the wall strip), centre 2 m.
            foreach ((int x, int z) in Strip(s.I, s.J, s.Rise, 1))
            {
                cells.Add((s.LevelTop + 1, x, z));
            }

            links.Add(new WalkLink(s.Id, 0, s.LevelTop, s.LevelTop + 1, cells));
        }

        return new WalkGrid { Levels = levels, Links = links };
    }

    private static bool VertexHasPiece(LevelGrid g, int vi, int vj)
    {
        foreach (Dir d in Dirs.All)
        {
            EdgeRef e = LevelGrid.ArmOfVertex(vi, vj, d).Edge;
            if (g.HasEdge(e) && g.EdgeAt(e) != EdgeKind.None)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Props block their footprint (wall mounts do not). Until colliders with roles exist, the footprint is the bounds.</summary>
    public static void BlockProps(WalkGrid walk, IReadOnlyList<Bundle.FreePiece> pieces, Tiles.AssetTable assets, DungeonLayout layout)
    {
        foreach (Bundle.FreePiece p in pieces)
        {
            if ((p.Flags & (byte)Dress.FreeFlags.Raised) != 0)
            {
                continue;
            }

            int level = layout.Rooms[p.Room - 1].Level; // the room's level, never guessed from height
            WalkLevel w = walk.Levels[level];
            Tiles.TileGeometry g = assets.Entries[p.Asset].Geometry;
            if (g.Blocking == false)
            {
                continue; // walk-through (ASSET blocking: false)
            }

            if (g.Colliders.Count > 0)
            {
                ColliderRaster.BlockProp(w, p, g, level); // D7: its colliders, inside the body band
                continue;
            }

            (int x0, int z0, int fw, int fd) = Dress.Dresser.Footprint(p, g); // no collider data: the footprint
            for (int z = Math.Max(0, z0); z < Math.Min(w.Depth, z0 + fd); z++)
            {
                for (int x = Math.Max(0, x0); x < Math.Min(w.Width, x0 + fw); x++)
                {
                    w.Flags[z * w.Width + x] &= ~WalkFlags.Walkable;
                }
            }
        }
    }

    /// <summary>Walk cells of cell (i, j) along its <paramref name="side"/>, <paramref name="inset"/> rows in, centre 2 m.</summary>
    private static IEnumerable<(int X, int Z)> Strip(int i, int j, Dir side, int inset)
    {
        for (int t = 2; t < R - 2; t++)
        {
            (int sx, int sz) = side switch
            {
                Dir.N => (t, inset),
                Dir.S => (t, R - 1 - inset),
                Dir.W => (inset, t),
                _ => (R - 1 - inset, t),
            };
            yield return (i * R + sx, j * R + sz);
        }
    }
}
