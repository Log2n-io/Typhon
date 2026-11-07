using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Tiles;

namespace Mmorpg.Dungn.Walk;

/// <summary>Result of <see cref="ColliderRaster.Build"/>: the walk grid and its agreement with the layout raster.</summary>
public sealed class ColliderRasterResult
{
    public required WalkGrid Walk { get; init; }

    /// <summary>Walk cells whose walkability differs between the layout raster and the collider raster.</summary>
    public required int Differing { get; init; }

    /// <summary>Walkable cells of the layout raster (the denominator of <see cref="Disagreement"/>).</summary>
    public required int LayoutWalkable { get; init; }

    /// <summary><see cref="Differing"/> / <see cref="LayoutWalkable"/>: the cross-check metric (0 = identical).</summary>
    public double Disagreement => LayoutWalkable == 0 ? 0 : (double)Differing / LayoutWalkable;

    /// <summary>
    /// The openable layer: door / portcullis colliders, and the walls of secret passages, per (level, edge), as world boxes
    /// in the dungeon frame (x, z from the frame origin; y = −level · 4 m + height). Keyed to the bundle's door records.
    /// </summary>
    public required IReadOnlyDictionary<(int Level, EdgeRef Edge), IReadOnlyList<Aabb>> DoorBoxes { get; init; }
}

/// <summary>
/// The walk grid from the placed pieces' colliders (ASSET §5.6, D7: one truth for collision), on the same 0.5 m grid as
/// <see cref="WalkGridBuilder"/>. A walk cell is walkable when a floor surface lies under its centre (the highest box top
/// or ramp height there) and no wall / obstacle box overlaps the cell inside the body band [floor + <see cref="StepM"/>,
/// floor + <see cref="BodyM"/>]. Door colliders, and the walls of a secret passage's piece, form a separate openable
/// layer: their cells stay walkable with the Door (and Secret) flag; MOTOR / interactables decide open or closed.
/// Semantic flags (stair, hazard) and the stair links come from the layout raster, which is also the cross-check.
/// Pieces are rasterised on their own level only (a stair belongs to its lower level; its ramp reaches the upper floor).
/// </summary>
public static class ColliderRaster
{
    /// <summary>Step-up a mover takes without a ramp (ASSET §5.6: surfaces meet within 0.2 m; 0.25 m assumed until MOTOR).</summary>
    public const double StepM = 0.25;

    /// <summary>Body height checked for clearance (2.2 m chibi).</summary>
    public const double BodyM = 2.2;

    private const int R = WalkGrid.Resolution;
    private const double WalkM = 0.5;
    private const double CellM = 4.0;
    private const double LevelM = 4.0;
    private const double Inset = 0.01; // a box touching a cell edge does not occupy the cell
    private const double Edge = 1e-6;

    public static ColliderRasterResult Build(IReadOnlyList<LevelGrid> grids, TilePlacement placement, WalkGrid layout)
    {
        var levels = new List<WalkLevel>(grids.Count);
        var doorBoxes = new Dictionary<(int, EdgeRef), IReadOnlyList<Aabb>>();
        int differing = 0;
        int layoutWalkable = 0;
        foreach (LevelGrid g in grids)
        {
            WalkLevel lw = layout.Levels[g.Level];
            var w = new WalkLevel(g.Level, lw.I0, lw.J0, lw.Width, lw.Depth);
            int n = w.Width * w.Depth;
            var top = new double[n];
            Array.Fill(top, double.NaN);
            var blockers = new List<(Aabb Box, bool Door, bool Secret)>();
            foreach (PlacedPiece p in placement.Pieces)
            {
                if (p.Level != g.Level)
                {
                    continue;
                }

                TileGeometry geo = placement.Assets.Entries[p.Asset].Geometry;
                EdgeRef? edge = p.Slot switch
                {
                    PieceSlot.EdgeX => new EdgeRef(EdgeAxis.X, p.I, p.J),
                    PieceSlot.EdgeZ => new EdgeRef(EdgeAxis.Z, p.I, p.J),
                    _ => null,
                };
                bool secret = edge is EdgeRef se && g.EdgeAt(se) == EdgeKind.Secret;
                List<Aabb> openable = null;
                foreach (Collider c in geo.Colliders)
                {
                    if (c.Role == ColliderRole.Floor)
                    {
                        if (c.IsRamp)
                        {
                            RasterRamp(w, top, p, geo, c);
                        }
                        else
                        {
                            RasterFloorBox(w, top, Place(p, geo, c.Box));
                        }

                        continue;
                    }

                    Aabb box = Place(p, geo, c.Box);
                    bool door = c.Role == ColliderRole.Door || secret;
                    blockers.Add((box, door, secret));
                    if (door && edge is EdgeRef de)
                    {
                        openable ??= [];
                        openable.Add(box with { MinY = box.MinY - g.Level * LevelM, MaxY = box.MaxY - g.Level * LevelM });
                    }
                }

                if (openable != null)
                {
                    doorBoxes[(g.Level, edge.Value)] = openable;
                }
            }

            var blocked = new bool[n];
            var doorLayer = new bool[n];
            var secretLayer = new bool[n];
            foreach ((Aabb b, bool door, bool sec) in blockers)
            {
                ForCells(w, b.MinX + Inset, b.MinZ + Inset, b.MaxX - Inset, b.MaxZ - Inset, k =>
                {
                    double h = top[k];
                    if (double.IsNaN(h) || b.MaxY <= h + StepM || b.MinY >= h + BodyM)
                    {
                        return;
                    }

                    if (door)
                    {
                        doorLayer[k] = true;
                        secretLayer[k] |= sec;
                    }
                    else
                    {
                        blocked[k] = true;
                    }
                });
            }

            const WalkFlags semantic = WalkFlags.Stair | WalkFlags.Hazard | WalkFlags.Door | WalkFlags.Secret;
            for (int k = 0; k < n; k++)
            {
                bool walkable = !double.IsNaN(top[k]) && !blocked[k];
                bool layoutOk = (lw.Flags[k] & WalkFlags.Walkable) != 0;
                layoutWalkable += layoutOk ? 1 : 0;
                differing += walkable != layoutOk ? 1 : 0;
                if (!walkable)
                {
                    continue;
                }

                w.Flags[k] = WalkFlags.Walkable | (lw.Flags[k] & semantic)
                    | (doorLayer[k] ? WalkFlags.Door : WalkFlags.None)
                    | (secretLayer[k] ? WalkFlags.Secret : WalkFlags.None);
                w.HeightMm[k] = checked((short)Math.Round(top[k] * 1000.0));
            }

            levels.Add(w);
        }

        // Links keep only the cells the real geometry leaves walkable (a door jamb may clip the layout's 2 m strip).
        var links = new List<WalkLink>(layout.Links.Count);
        foreach (WalkLink l in layout.Links)
        {
            links.Add(l with { Cells = [.. l.Cells.Where(c => (levels[c.Level].Flags[c.Z * levels[c.Level].Width + c.X] & WalkFlags.Walkable) != 0)] });
        }

        return new ColliderRasterResult
        {
            Walk = new WalkGrid { Levels = levels, Links = links },
            Differing = differing,
            LayoutWalkable = layoutWalkable,
            DoorBoxes = doorBoxes,
        };
    }

    /// <summary>
    /// A collider box in the dungeon frame at its level's height above the level base: the piece's slot anchor, its
    /// rotated anchor offset and the box rotated by rot·90° about +Y (+Z → +X), as <c>AabbCheck.WorldBox</c>.
    /// </summary>
    private static Aabb Place(PlacedPiece p, TileGeometry g, Aabb b)
    {
        (double ax, double az) = Anchor(p, g, out double cr, out double sr);
        double x0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, z1 = double.MinValue;
        foreach (double bx in new[] { b.MinX, b.MaxX })
        {
            foreach (double bz in new[] { b.MinZ, b.MaxZ })
            {
                double wx = bx * cr + bz * sr;
                double wz = -bx * sr + bz * cr;
                x0 = Math.Min(x0, wx);
                z0 = Math.Min(z0, wz);
                x1 = Math.Max(x1, wx);
                z1 = Math.Max(z1, wz);
            }
        }

        return new Aabb(ax + x0, g.AnchorY + b.MinY, az + z0, ax + x1, g.AnchorY + b.MaxY, az + z1);
    }

    private static (double X, double Z) Anchor(PlacedPiece p, TileGeometry g, out double cr, out double sr)
    {
        double ax = p.I * CellM + (p.Slot is PieceSlot.Cell or PieceSlot.EdgeX ? CellM / 2 : 0);
        double az = p.J * CellM + (p.Slot is PieceSlot.Cell or PieceSlot.EdgeZ ? CellM / 2 : 0);
        cr = (p.Rot & 3) switch { 0 => 1, 2 => -1, _ => 0 };
        sr = (p.Rot & 3) switch { 1 => 1, 3 => -1, _ => 0 };
        return (ax + g.AnchorX * cr + g.AnchorZ * sr, az - g.AnchorX * sr + g.AnchorZ * cr);
    }

    /// <summary>A floor box's top under every walk cell whose centre it covers (the highest surface wins).</summary>
    private static void RasterFloorBox(WalkLevel w, double[] top, Aabb b)
    {
        ForCells(w, b.MinX, b.MinZ, b.MaxX, b.MaxZ, k =>
        {
            (double cx, double cz) = Centre(w, k);
            // Inclusive (± Edge): ASSET measures on a 0.25 m raster, so floor boxes tile the cell edge to edge and their
            // shared edges fall exactly on walk-cell centres; a strict test sees a hole along every seam.
            if (cx >= b.MinX - Edge && cx <= b.MaxX + Edge && cz >= b.MinZ - Edge && cz <= b.MaxZ + Edge && !(b.MaxY <= top[k]))
            {
                top[k] = b.MaxY;
            }
        });
    }

    /// <summary>A ramp surface: the height along its centre line at every walk-cell centre within its width.</summary>
    private static void RasterRamp(WalkLevel w, double[] top, PlacedPiece p, TileGeometry g, Collider c)
    {
        (double ax, double az) = Anchor(p, g, out double cr, out double sr);
        double fx = ax + c.Fx * cr + c.Fz * sr, fz = az - c.Fx * sr + c.Fz * cr;
        double tx = ax + c.Tx * cr + c.Tz * sr, tz = az - c.Tx * sr + c.Tz * cr;
        double fy = g.AnchorY + c.Fy, ty = g.AnchorY + c.Ty;
        double dx = tx - fx, dz = tz - fz, len2 = dx * dx + dz * dz;
        if (len2 <= 1e-9)
        {
            return;
        }

        double half = c.Width / 2, len = Math.Sqrt(len2);
        ForCells(w, Math.Min(fx, tx) - half, Math.Min(fz, tz) - half, Math.Max(fx, tx) + half, Math.Max(fz, tz) + half, k =>
        {
            (double cx, double cz) = Centre(w, k);
            double t = ((cx - fx) * dx + (cz - fz) * dz) / len2;
            double across = Math.Abs((cx - fx) * dz - (cz - fz) * dx) / len;
            if (t < 0 || t > 1 || across > half)
            {
                return;
            }

            double y = fy + t * (ty - fy);
            if (!(y <= top[k]))
            {
                top[k] = y;
            }
        });
    }

    /// <summary>
    /// A placed prop's wall / obstacle colliders block the walk cells they overlap inside the body band above each cell's
    /// floor (props are free pieces: origin at (X, Y, Z) in the frame, yaw = rot · 90°).
    /// </summary>
    public static void BlockProp(WalkLevel w, Bundle.FreePiece p, TileGeometry g, int level)
    {
        double cr = (p.Rot & 3) switch { 0 => 1, 2 => -1, _ => 0 };
        double sr = (p.Rot & 3) switch { 1 => 1, 3 => -1, _ => 0 };
        double baseY = -level * LevelM;
        foreach (Collider c in g.Colliders)
        {
            if (c.Role == ColliderRole.Floor)
            {
                continue;
            }

            double x0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, z1 = double.MinValue;
            foreach (double bx in new[] { c.Box.MinX, c.Box.MaxX })
            {
                foreach (double bz in new[] { c.Box.MinZ, c.Box.MaxZ })
                {
                    double wx = p.X + bx * cr + bz * sr;
                    double wz = p.Z - bx * sr + bz * cr;
                    x0 = Math.Min(x0, wx);
                    z0 = Math.Min(z0, wz);
                    x1 = Math.Max(x1, wx);
                    z1 = Math.Max(z1, wz);
                }
            }

            double y0 = p.Y + c.Box.MinY - baseY;
            double y1 = p.Y + c.Box.MaxY - baseY;
            ForCells(w, x0 + Inset, z0 + Inset, x1 - Inset, z1 - Inset, k =>
            {
                double h = w.HeightMm[k] / 1000.0;
                if ((w.Flags[k] & WalkFlags.Walkable) != 0 && y1 > h + StepM && y0 < h + BodyM)
                {
                    w.Flags[k] &= ~WalkFlags.Walkable;
                }
            });
        }
    }

    private static (double X, double Z) Centre(WalkLevel w, int k) =>
        (((k % w.Width) + w.I0 + 0.5) * WalkM, ((k / w.Width) + w.J0 + 0.5) * WalkM);

    /// <summary>Visits every walk cell overlapping the open rectangle (x0, z0)–(x1, z1).</summary>
    private static void ForCells(WalkLevel w, double x0, double z0, double x1, double z1, Action<int> visit)
    {
        int cx0 = Math.Max(0, (int)Math.Floor(x0 / WalkM) - w.I0);
        int cz0 = Math.Max(0, (int)Math.Floor(z0 / WalkM) - w.J0);
        int cx1 = Math.Min(w.Width - 1, (int)Math.Ceiling(x1 / WalkM) - 1 - w.I0);
        int cz1 = Math.Min(w.Depth - 1, (int)Math.Ceiling(z1 / WalkM) - 1 - w.J0);
        for (int z = cz0; z <= cz1; z++)
        {
            for (int x = cx0; x <= cx1; x++)
            {
                visit(z * w.Width + x);
            }
        }
    }
}
