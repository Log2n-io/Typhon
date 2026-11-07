namespace Mmorpg.Dungn.Walk;

/// <summary>
/// Body clearance on the 0.5 m walk grid (MOTOR cross-check, 2026-11-07): a walk cell is walkable only if a disc of
/// <see cref="RadiusM"/> lying entirely in free cells covers its centre (a morphological opening of the free cells by the
/// body). Passages narrower than the body (0.7 m) close, slivers a body cannot stand in drop. The raster is conservative
/// (a box touching a cell blocks it), so free space here is a subset of the real free space.
/// </summary>
public static class BodyClearance
{
    /// <summary>MOTOR's body radius (capsule 0.35 m).</summary>
    public const double RadiusM = 0.35;

    private const double R = RadiusM / 0.5; // in walk cells
    private const int Lattice = 8; // candidate disc centres every 1/8 cell
    private static readonly (double Dx, double Dz)[] Offsets = BuildOffsets();

    /// <summary>Clears Walkable on every cell no body disc covers, and drops link cells that lost it.</summary>
    public static WalkGrid Apply(WalkGrid walk)
    {
        foreach (WalkLevel w in walk.Levels)
        {
            var keep = new bool[w.Flags.Length];
            for (int k = 0; k < keep.Length; k++)
            {
                keep[k] = (w.Flags[k] & WalkFlags.Walkable) != 0 && Covered(w.Flags, null, w.Width, w.Depth, k % w.Width, k / w.Width);
            }

            for (int k = 0; k < keep.Length; k++)
            {
                if (!keep[k])
                {
                    w.Flags[k] &= ~WalkFlags.Walkable;
                }
            }
        }

        var links = new List<WalkLink>(walk.Links.Count);
        foreach (WalkLink l in walk.Links)
        {
            links.Add(l with { Cells = [.. l.Cells.Where(c => (walk.Levels[c.Level].Flags[c.Z * walk.Levels[c.Level].Width + c.X] & WalkFlags.Walkable) != 0)] });
        }

        return new WalkGrid { Levels = walk.Levels, Links = links };
    }

    /// <summary>
    /// Whether some body disc in free cells covers the centre of free cell (x, z). Free = Walkable and not
    /// <paramref name="used"/> (null: none used).
    /// </summary>
    public static bool Covered(WalkFlags[] flags, bool[] used, int width, int depth, int x, int z)
    {
        if (!Free(flags, used, width, depth, x, z))
        {
            return false;
        }

        // Fast path: a disc at the centre touches the cell and its 4 neighbours only (diagonal corners are 0.707 cells away).
        if (Free(flags, used, width, depth, x + 1, z) && Free(flags, used, width, depth, x - 1, z)
            && Free(flags, used, width, depth, x, z + 1) && Free(flags, used, width, depth, x, z - 1))
        {
            return true;
        }

        foreach ((double dx, double dz) in Offsets)
        {
            if (Fits(flags, used, width, depth, x + 0.5 + dx, z + 0.5 + dz))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether the open disc of radius R at (cx, cz) (walk-cell units) touches only free cells.</summary>
    private static bool Fits(WalkFlags[] flags, bool[] used, int width, int depth, double cx, double cz)
    {
        int x0 = (int)Math.Floor(cx - R), x1 = (int)Math.Floor(cx + R);
        int z0 = (int)Math.Floor(cz - R), z1 = (int)Math.Floor(cz + R);
        for (int z = z0; z <= z1; z++)
        {
            for (int x = x0; x <= x1; x++)
            {
                double nx = Math.Clamp(cx, x, x + 1) - cx, nz = Math.Clamp(cz, z, z + 1) - cz;
                if (nx * nx + nz * nz < R * R - 1e-9 && !Free(flags, used, width, depth, x, z))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool Free(WalkFlags[] flags, bool[] used, int width, int depth, int x, int z)
    {
        if (x < 0 || z < 0 || x >= width || z >= depth)
        {
            return false;
        }

        int k = z * width + x;
        return (flags[k] & WalkFlags.Walkable) != 0 && (used == null || !used[k]);
    }

    /// <summary>Lattice offsets within R of the cell centre, nearest first (the likeliest fit is tried first).</summary>
    private static (double, double)[] BuildOffsets()
    {
        var list = new List<(double, double)>();
        int n = (int)Math.Floor(R * Lattice);
        for (int b = -n; b <= n; b++)
        {
            for (int a = -n; a <= n; a++)
            {
                double dx = (double)a / Lattice, dz = (double)b / Lattice;
                if (dx * dx + dz * dz <= R * R)
                {
                    list.Add((dx, dz));
                }
            }
        }

        return [.. list.OrderBy(o => o.Item1 * o.Item1 + o.Item2 * o.Item2).ThenBy(o => o.Item2).ThenBy(o => o.Item1)];
    }
}
