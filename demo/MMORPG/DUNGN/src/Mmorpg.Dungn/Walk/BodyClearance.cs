namespace Mmorpg.Dungn.Walk;

/// <summary>
/// Body clearance on the 0.5 m walk grid (MOTOR cross-check, 2026-11-07): a walk cell is walkable only if a body centre
/// can stand inside it, i.e. some point of the (closed) cell is the centre of a disc of <see cref="RadiusM"/> lying entirely
/// in free cells (free space eroded by the body, as MOTOR's probe). Passages narrower than the body (0.7 m) close, slivers a body cannot stand in drop. The raster is conservative
/// (a box touching a cell blocks it), so free space here is a subset of the real free space.
/// </summary>
public static class BodyClearance
{
    /// <summary>MOTOR's body radius (capsule 0.35 m).</summary>
    public const double RadiusM = 0.35;

    private const double R = RadiusM / 0.5; // in walk cells
    private const int Lattice = 8; // candidate disc centres every 1/8 cell
    private static readonly (double Dx, double Dz)[] Offsets = BuildOffsets();

    /// <summary>Clears Walkable on every cell no body centre can stand in, and drops link cells that lost it.</summary>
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

            DropFalseLinks(w);
            DropNooks(w);
        }

        var links = new List<WalkLink>(walk.Links.Count);
        foreach (WalkLink l in walk.Links)
        {
            links.Add(l with { Cells = [.. l.Cells.Where(c => (walk.Levels[c.Level].Flags[c.Z * walk.Levels[c.Level].Width + c.X] & WalkFlags.Walkable) != 0)] });
        }

        return new WalkGrid { Levels = walk.Levels, Links = links };
    }

    /// <summary>
    /// Whether a body passes between walkable neighbours (x, z) and (x + dx, z + dz): some body centre fits on their shared
    /// edge. Two cells may each hold a body yet meet only at a pinch (two prop corners 0.6 m apart): 4-adjacency alone
    /// would link them (MOTOR, seed 5077).
    /// </summary>
    public static bool Passable(WalkFlags[] flags, bool[] used, int width, int depth, int x, int z, int dx, int dz)
    {
        // Fast path: both cells and every cell touching the shared edge's discs free (the 2 × 3 block around the edge).
        bool allFree = true;
        for (int a = -1; a <= 1 && allFree; a++)
        {
            allFree = dx != 0
                ? Free(flags, used, width, depth, x, z + a) && Free(flags, used, width, depth, x + dx, z + a)
                : Free(flags, used, width, depth, x + a, z) && Free(flags, used, width, depth, x + a, z + dz);
        }

        if (allFree)
        {
            return true;
        }

        // The shared edge in walk-cell units: x = ex (dx ≠ 0) or z = ez (dz ≠ 0).
        double ex = x + (dx > 0 ? 1 : 0), ez = z + (dz > 0 ? 1 : 0);
        for (int t = 0; t <= Lattice; t++)
        {
            double u = (double)t / Lattice;
            if (dx != 0 ? Fits(flags, used, width, depth, ex, z + u) : Fits(flags, used, width, depth, x + u, ez))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Body centres that fit in the closed cell (x, z), on the 1/8 lattice: the tie-break when a link is false.</summary>
    private static int Room(WalkFlags[] flags, int width, int depth, int x, int z)
    {
        int n = 0;
        foreach ((double dx, double dz) in Offsets)
        {
            n += Fits(flags, null, width, depth, x + dx, z + dz) ? 1 : 0;
        }

        return n;
    }

    /// <summary>
    /// Walkable neighbours a body cannot pass between: the cell with less room for a body centre loses Walkable, until
    /// every remaining 4-adjacency is a real passage (walk.bin's adjacency is what PATHS and the flood trust).
    /// </summary>
    private static void DropFalseLinks(WalkLevel w)
    {
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int k = 0; k < w.Flags.Length; k++)
            {
                if ((w.Flags[k] & WalkFlags.Walkable) == 0)
                {
                    continue;
                }

                int x = k % w.Width, z = k / w.Width;
                foreach ((int dx, int dz) in new[] { (1, 0), (0, 1) })
                {
                    int o = k + dx + dz * w.Width;
                    if (x + dx >= w.Width || z + dz >= w.Depth || (w.Flags[o] & WalkFlags.Walkable) == 0
                        || Passable(w.Flags, null, w.Width, w.Depth, x, z, dx, dz))
                    {
                        continue;
                    }

                    // Drop the side with less room for a body, unless that cuts a real passage through it (its passable neighbours
                    // must stay joined without it); then the other side; else keep both (the pinch link stays: rare, see report).
                    bool kFirst = Room(w.Flags, w.Width, w.Depth, x, z) <= Room(w.Flags, w.Width, w.Depth, x + dx, z + dz);
                    int drop = -1;
                    foreach (int c in kFirst ? [k, o] : new[] { o, k })
                    {
                        if (SafeToDrop(w, c))
                        {
                            drop = c;
                            break;
                        }
                    }

                    if (drop < 0)
                    {
                        continue;
                    }

                    w.Flags[drop] &= ~WalkFlags.Walkable;
                    changed = true;
                    if (drop == k)
                    {
                        break;
                    }
                }
            }
        }
    }

    private const int SafeBox = 8; // walk cells around the dropped cell searched for a detour (4 m)

    /// <summary>
    /// Whether clearing cell c keeps its passable walkable neighbours joined (a detour within <see cref="SafeBox"/> cells,
    /// over passable edges): clearing a pinch cell must not cut a real passage that runs through it.
    /// </summary>
    private static bool SafeToDrop(WalkLevel w, int c)
    {
        int cx = c % w.Width, cz = c / w.Width;
        var ends = new List<int>(4);
        foreach ((int dx, int dz) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
        {
            int nx = cx + dx, nz = cz + dz;
            if (nx >= 0 && nz >= 0 && nx < w.Width && nz < w.Depth && (w.Flags[nz * w.Width + nx] & WalkFlags.Walkable) != 0
                && Passable(w.Flags, null, w.Width, w.Depth, cx, cz, dx, dz))
            {
                ends.Add(nz * w.Width + nx);
            }
        }

        if (ends.Count <= 1)
        {
            return true;
        }

        WalkFlags saved = w.Flags[c];
        w.Flags[c] &= ~WalkFlags.Walkable;
        var seen = new HashSet<int> { ends[0] };
        var queue = new Queue<int>();
        queue.Enqueue(ends[0]);
        while (queue.TryDequeue(out int k))
        {
            int x = k % w.Width, z = k / w.Width;
            foreach ((int dx, int dz) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
            {
                int nx = x + dx, nz = z + dz, n = nz * w.Width + nx;
                if (nx < 0 || nz < 0 || nx >= w.Width || nz >= w.Depth || Math.Abs(nx - cx) > SafeBox || Math.Abs(nz - cz) > SafeBox
                    || seen.Contains(n) || (w.Flags[n] & WalkFlags.Walkable) == 0 || !Passable(w.Flags, null, w.Width, w.Depth, x, z, dx, dz))
                {
                    continue;
                }

                seen.Add(n);
                queue.Enqueue(n);
            }
        }

        w.Flags[c] = saved;
        return ends.TrueForAll(seen.Contains);
    }

    /// <summary>A sealed walk component smaller than this (cells, 4 m²) with no door or stair cell is a nook in the rock, not floor.</summary>
    public const int NookCells = 16;

    /// <summary>
    /// Clears sealed nooks: 4-connected walkable components under <see cref="NookCells"/> that hold no Door / Stair cell (a
    /// body fits but the only way in is narrower than the body, e.g. between cave rocks). Larger sealed components stay and
    /// fail the reachability gate (the layout must widen them).
    /// </summary>
    private static void DropNooks(WalkLevel w)
    {
        var seen = new bool[w.Flags.Length];
        var comp = new List<int>();
        for (int s = 0; s < seen.Length; s++)
        {
            if (seen[s] || (w.Flags[s] & WalkFlags.Walkable) == 0)
            {
                continue;
            }

            comp.Clear();
            comp.Add(s);
            seen[s] = true;
            bool linked = false;
            for (int n = 0; n < comp.Count; n++)
            {
                int k = comp[n];
                linked |= (w.Flags[k] & (WalkFlags.Door | WalkFlags.Stair)) != 0;
                int x = k % w.Width, z = k / w.Width;
                Visit(x > 0, k - 1);
                Visit(x < w.Width - 1, k + 1);
                Visit(z > 0, k - w.Width);
                Visit(z < w.Depth - 1, k + w.Width);
            }

            if (comp.Count < NookCells && !linked)
            {
                foreach (int k in comp)
                {
                    w.Flags[k] &= ~WalkFlags.Walkable;
                }
            }
        }

        void Visit(bool inside, int o)
        {
            if (inside && !seen[o] && (w.Flags[o] & WalkFlags.Walkable) != 0)
            {
                seen[o] = true;
                comp.Add(o);
            }
        }
    }

    /// <summary>
    /// Whether a body centre can stand inside free cell (x, z): a disc of R in free cells centred in the closed cell. Free = Walkable and not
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
            if (Fits(flags, used, width, depth, x + dx, z + dz))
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

    /// <summary>Lattice points of the closed cell [0, 1]², nearest the centre first (the likeliest fit is tried first).</summary>
    private static (double, double)[] BuildOffsets()
    {
        var list = new List<(double, double)>();
        for (int b = 0; b <= Lattice; b++)
        {
            for (int a = 0; a <= Lattice; a++)
            {
                list.Add(((double)a / Lattice, (double)b / Lattice));
            }
        }

        return [.. list.OrderBy(o => (o.Item1 - 0.5) * (o.Item1 - 0.5) + (o.Item2 - 0.5) * (o.Item2 - 0.5)).ThenBy(o => o.Item2).ThenBy(o => o.Item1)];
    }
}
