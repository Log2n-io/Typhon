using Mmorpg.Dungn.Bundle;
using Mmorpg.Dungn.Dress;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Tiles;
using Mmorpg.Dungn.Walk;

namespace Mmorpg.Dungn.Checks;

/// <summary>
/// Dressing checks (README §3.5), recomputed from the free pieces' GEOMETRY, independently of the dresser: footprints are
/// the world AABB of the piece's rotated bounds corners (not the dresser's rectangle formula), door zones are a distance
/// test to the door edge (not the dresser's strip enumeration), and the level is the piece's room's level.
/// <list type="bullet">
/// <item><c>prop-overlap</c>: two prop footprints share a walk cell (one issue per pair).</item>
/// <item><c>prop-in-wall</c>: a footprint covers a cell that was not walkable before dressing (wall strip, void).</item>
/// <item><c>door-clearance</c>: a footprint covers a door zone: within 1 m of the opening's centre line along the door
/// and 2.5 m of the door edge across it, on either side.</item>
/// </list>
/// Run on the undressed walk grid; wall mounts are exempt.
/// </summary>
public static class DressingChecks
{
    private const double WalkM = 0.5;
    private const double CellM = 4.0;
    private const double Tol = 0.001 / WalkM;

    public static List<CheckIssue> Run(DungeonLayout layout, WalkGrid undressed, IReadOnlyList<FreePiece> pieces, AssetTable assets)
    {
        var issues = new List<CheckIssue>();
        var owner = new Dictionary<(int L, int K), int>();
        var pairs = new HashSet<(int, int)>();

        for (int n = 0; n < pieces.Count; n++)
        {
            FreePiece p = pieces[n];
            if ((p.Flags & (byte)FreeFlags.Raised) != 0)
            {
                continue;
            }

            if (p.Room == 0 || p.Room > layout.Rooms.Count)
            {
                issues.Add(new CheckIssue("prop-in-wall", 0, 0, 0, $"piece {n} names no room ({p.Room})"));
                continue;
            }

            int level = layout.Rooms[p.Room - 1].Level;
            WalkLevel w = undressed.Levels[level];
            AssetEntry a = assets.Entries[p.Asset];
            (double x0, double z0, double x1, double z1) = WorldBox(p, a.Geometry);
            // 1 mm tolerance: positions are float32 in the bundle (~4 µm error at 100 m); an exact-fit prop must not spill.
            int cx0 = (int)Math.Floor(x0 / WalkM + Tol);
            int cz0 = (int)Math.Floor(z0 / WalkM + Tol);
            int cx1 = (int)Math.Ceiling(x1 / WalkM - Tol);
            int cz1 = (int)Math.Ceiling(z1 / WalkM - Tol);
            bool inWall = false;
            bool inDoor = false;
            for (int z = cz0; z < cz1; z++)
            {
                for (int x = cx0; x < cx1; x++)
                {
                    if (x < 0 || z < 0 || x >= w.Width || z >= w.Depth || (w.Flags[z * w.Width + x] & WalkFlags.Walkable) == 0)
                    {
                        inWall = true;
                        continue;
                    }

                    inDoor |= InDoorZone(layout, level, (x + 0.5) * WalkM, (z + 0.5) * WalkM);
                    int k = z * w.Width + x;
                    if (owner.TryGetValue((level, k), out int other))
                    {
                        if (pairs.Add((other, n)))
                        {
                            issues.Add(new CheckIssue("prop-overlap", level, x / WalkGrid.Resolution, z / WalkGrid.Resolution, $"{a.Id} overlaps {assets.Entries[pieces[other].Asset].Id}"));
                        }
                    }
                    else
                    {
                        owner[(level, k)] = n;
                    }
                }
            }

            if (inWall)
            {
                issues.Add(new CheckIssue("prop-in-wall", level, cx0 / WalkGrid.Resolution, cz0 / WalkGrid.Resolution, $"{a.Id} in room {p.Room} covers a non-walkable cell"));
            }

            if (inDoor)
            {
                issues.Add(new CheckIssue("door-clearance", level, cx0 / WalkGrid.Resolution, cz0 / WalkGrid.Resolution, $"{a.Id} in room {p.Room} blocks a door zone"));
            }
        }

        return issues;
    }

    /// <summary>World AABB (x, z) of the piece: its four bounds corners rotated by rot·90° about +Y (+Z → +X), translated.</summary>
    public static (double X0, double Z0, double X1, double Z1) WorldBox(FreePiece p, TileGeometry g)
    {
        double x0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, z1 = double.MinValue;
        double c = (p.Rot & 3) switch { 0 => 1, 2 => -1, _ => 0 };
        double s = (p.Rot & 3) switch { 1 => 1, 3 => -1, _ => 0 };
        foreach (double bx in new[] { g.Bounds.MinX, g.Bounds.MaxX })
        {
            foreach (double bz in new[] { g.Bounds.MinZ, g.Bounds.MaxZ })
            {
                // Right-handed yaw: x' = x·cos + z·sin, z' = −x·sin + z·cos.
                double wx = p.X + bx * c + bz * s;
                double wz = p.Z - bx * s + bz * c;
                x0 = Math.Min(x0, wx);
                z0 = Math.Min(z0, wz);
                x1 = Math.Max(x1, wx);
                z1 = Math.Max(z1, wz);
            }
        }

        return (x0, z0, x1, z1);
    }

    private static bool InDoorZone(DungeonLayout layout, int level, double x, double z)
    {
        foreach (Door d in layout.Doors)
        {
            if (d.Level != level)
            {
                continue;
            }

            (int si, int sj) = Dirs.Step(d.Side);
            double mx = (d.I + 0.5) * CellM + si * CellM / 2;
            double mz = (d.J + 0.5) * CellM + sj * CellM / 2;
            double along = si != 0 ? Math.Abs(z - mz) : Math.Abs(x - mx);
            double across = si != 0 ? Math.Abs(x - mx) : Math.Abs(z - mz);
            if (along < 1.0 && across < 2.5)
            {
                return true;
            }
        }

        return false;
    }
}
