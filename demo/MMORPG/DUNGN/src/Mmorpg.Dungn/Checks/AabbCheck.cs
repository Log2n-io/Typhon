using Mmorpg.Dungn.Tiles;

namespace Mmorpg.Dungn.Checks;

/// <summary>
/// §3.4 geometric overlap (code <c>aabb-overlap</c>), from the pieces' declared bounds only: each grid piece's world
/// AABB = its bounds rotated by rot·90° about +Y (+Z → +X), moved by its rotated anchor offset and its slot anchor
/// (cell centre, edge midpoint or vertex), at y = −level · 4 m. Two pieces conflict when their boxes intersect by more
/// than <see cref="JointOverlapM"/> on BOTH horizontal axes and by more than <see cref="VerticalTolM"/> vertically:
/// walls meeting at a vertex (≤ 0.5 m into each other's thickness, A3 <c>joint_overlap_m</c>) and floors under walls
/// (a few cm) pass; a misplaced anchor or offset does not. Code <c>aabb-axis</c>: an edge piece's world box must run along
/// its edge (longer on the edge's axis than across it), which catches a piece rotated a quarter turn.
/// Pairs are compared within a layer only: cells and stairs together, edge pieces on the same axis together. Vertex
/// joints are L / T shaped, so one AABB also covers the floor square between their arms: comparing them would flag every
/// corner. They, and pillars, are validated exactly by <see cref="CoverageCheck"/>'s half-edge and vertex rules.
/// Buckets are grid columns across all levels, because a stair spans two levels and its top meets the upper landing.
/// This assumes every piece stays within about [−0.1, 4.1] m of its own level's floor; the vertical tolerance absorbs
/// floors under walls. Issues are sorted, so their order never depends on dictionary enumeration.
/// </summary>
public static class AabbCheck
{
    public const double JointOverlapM = 0.5 + 1e-3;
    public const double VerticalTolM = 0.1;
    private const double CellM = 4.0;
    private const double LevelM = 4.0;

    public static List<CheckIssue> Run(TilePlacement placement)
    {
        var issues = new List<CheckIssue>();
        int n = placement.Pieces.Count;
        var boxes = new Aabb[n];
        // Buckets by column only (see the class comment); Y overlap separates the levels.
        var buckets = new Dictionary<(int I, int J), List<int>>();
        for (int k = 0; k < n; k++)
        {
            PlacedPiece p = placement.Pieces[k];
            if (p.Slot == PieceSlot.Vertex)
            {
                continue;
            }

            boxes[k] = WorldBox(p, placement.Assets.Entries[p.Asset].Geometry);
            double alongX = boxes[k].MaxX - boxes[k].MinX;
            double alongZ = boxes[k].MaxZ - boxes[k].MinZ;
            if ((p.Slot == PieceSlot.EdgeX && alongZ > alongX) || (p.Slot == PieceSlot.EdgeZ && alongX > alongZ))
            {
                string id = placement.Assets.Entries[p.Asset].Id;
                issues.Add(new CheckIssue("aabb-axis", p.Level, p.I, p.J, $"{id} ({p.Slot} {p.I},{p.J}) runs across its edge: {alongX:F2} × {alongZ:F2} m"));
            }

            for (int i = (int)Math.Floor(boxes[k].MinX / CellM); i <= (int)Math.Floor(boxes[k].MaxX / CellM); i++)
            {
                for (int j = (int)Math.Floor(boxes[k].MinZ / CellM); j <= (int)Math.Floor(boxes[k].MaxZ / CellM); j++)
                {
                    if (!buckets.TryGetValue((i, j), out List<int> list))
                    {
                        buckets[(i, j)] = list = [];
                    }

                    list.Add(k);
                }
            }
        }

        var reported = new HashSet<(int, int)>();
        foreach (List<int> bucket in buckets.Values)
        {
            for (int x = 0; x < bucket.Count; x++)
            {
                for (int y = x + 1; y < bucket.Count; y++)
                {
                    int a = bucket[x];
                    int b = bucket[y];
                    // Same layer, and for edges the same axis: perpendicular walls meet at vertices (half-edge rules); a
                    // decorated wall's AABB spans its whole length though its bulge is mid-edge (wall_pillar 1.5 m deep).
                    bool sameLayer = placement.Pieces[a].Slot == placement.Pieces[b].Slot;
                    if (!sameLayer || !Conflict(boxes[a], boxes[b]) || !reported.Add((Math.Min(a, b), Math.Max(a, b))))
                    {
                        continue;
                    }

                    PlacedPiece pa = placement.Pieces[a];
                    PlacedPiece pb = placement.Pieces[b];
                    string ida = placement.Assets.Entries[pa.Asset].Id;
                    string idb = placement.Assets.Entries[pb.Asset].Id;
                    string detail = $"{ida} ({pa.Slot} {pa.I},{pa.J}) intersects {idb} ({pb.Slot} {pb.I},{pb.J})";
                    issues.Add(new CheckIssue("aabb-overlap", pa.Level, pa.I, pa.J, detail));
                }
            }
        }

        issues.Sort(static (x, y) =>
        {
            int c = x.Level.CompareTo(y.Level);
            c = c != 0 ? c : x.I.CompareTo(y.I);
            c = c != 0 ? c : x.J.CompareTo(y.J);
            c = c != 0 ? c : string.CompareOrdinal(x.Code, y.Code);
            return c != 0 ? c : string.CompareOrdinal(x.Detail, y.Detail);
        });
        return issues;
    }

    private static bool Conflict(Aabb a, Aabb b)
    {
        double ox = Math.Min(a.MaxX, b.MaxX) - Math.Max(a.MinX, b.MinX);
        double oz = Math.Min(a.MaxZ, b.MaxZ) - Math.Max(a.MinZ, b.MinZ);
        double oy = Math.Min(a.MaxY, b.MaxY) - Math.Max(a.MinY, b.MinY);
        return ox > JointOverlapM && oz > JointOverlapM && oy > VerticalTolM;
    }

    /// <summary>World AABB of a grid piece (see the class comment).</summary>
    public static Aabb WorldBox(PlacedPiece p, TileGeometry g)
    {
        double ax = p.I * CellM;
        double az = p.J * CellM;
        switch (p.Slot)
        {
            case PieceSlot.Cell:
                ax += CellM / 2;
                az += CellM / 2;
                break;
            case PieceSlot.EdgeX:
                ax += CellM / 2;
                break;
            case PieceSlot.EdgeZ:
                az += CellM / 2;
                break;
        }

        double c = (p.Rot & 3) switch { 0 => 1, 2 => -1, _ => 0 };
        double s = (p.Rot & 3) switch { 1 => 1, 3 => -1, _ => 0 };
        double ox = g.AnchorX * c + g.AnchorZ * s;
        double oz = -g.AnchorX * s + g.AnchorZ * c;
        double x0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, z1 = double.MinValue;
        foreach (double bx in new[] { g.Bounds.MinX, g.Bounds.MaxX })
        {
            foreach (double bz in new[] { g.Bounds.MinZ, g.Bounds.MaxZ })
            {
                double wx = bx * c + bz * s;
                double wz = -bx * s + bz * c;
                x0 = Math.Min(x0, wx);
                z0 = Math.Min(z0, wz);
                x1 = Math.Max(x1, wx);
                z1 = Math.Max(z1, wz);
            }
        }

        double y = -p.Level * LevelM + g.AnchorY;
        return new Aabb(ax + ox + x0, y + g.Bounds.MinY, az + oz + z0, ax + ox + x1, y + g.Bounds.MaxY, az + oz + z1);
    }
}
