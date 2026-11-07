using Mmorpg.Dungn.Bundle;
using Mmorpg.Dungn.Graph;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Walk;

namespace Mmorpg.Dungn.Checks;

/// <summary>
/// Reachability proven on the geometry (README §3.6), on the dressed walk grid, after markers. A flood starts on the
/// entrance marker (else the entrance room), collects a key when it enters the room holding it, crosses a gate opening
/// only with that gate's key, and changes level only through stair links. Codes:
/// <list type="bullet">
/// <item><c>walk-unreachable</c>: a room (other than a stair hole) none of whose walk cells is reached.</item>
/// <item><c>walk-pocket</c>: a walkable cell of a reached room that is not reached (props or walls cut it off): the
/// independent proof of the dresser's no-pocket rule.</item>
/// <item><c>door-blocked</c>: a reached room whose side of a door opening is never reached.</item>
/// <item><c>marker-unreachable</c>: a spawn / boss / key / entrance / exit marker on an unreached or non-walkable cell.</item>
/// <item><c>bad-link</c>: a stair link whose upper cells are not in front of a passage of the stair's upper room, or whose
/// lower cells are not ramp (Stair-flagged) cells of the stair cell: links are checked against the layout, not trusted.</item>
/// </list>
/// Room ids are graph ids for graph rooms, so keys come from the graph.
/// </summary>
public static class WalkReachability
{
    private const int R = WalkGrid.Resolution;

    public static List<CheckIssue> Run(
        MissionGraph graph,
        DungeonLayout layout,
        IReadOnlyList<LevelGrid> grids,
        WalkGrid walk,
        IReadOnlyList<MarkerInfo> markers = null,
        double bodyRadiusM = BodyRadiusM)
    {
        var issues = new List<CheckIssue>();
        if (layout.Rooms.Count == 0)
        {
            return issues;
        }

        int levels = walk.Levels.Count;
        var reached = new bool[levels][];
        for (int k = 0; k < levels; k++)
        {
            reached[k] = new bool[walk.Levels[k].Flags.Length];
        }

        // Gate openings: a handful of walk cells per gate.
        var gateOf = new Dictionary<(int L, int K), ushort>();
        foreach (Door d in layout.Doors)
        {
            if (d.Kind != EdgeKind.Gate)
            {
                continue;
            }

            // The whole edge strip on both sides, not only the layout's centre 2 m: the real opening (the portcullis spans 3 m)
            // may leave more of the strip walkable, and every such cell is behind the gate.
            int width = walk.Levels[d.Level].Width;
            foreach ((int x, int z) in OpeningCells(d, bothSides: true, fullEdge: true))
            {
                gateOf[(d.Level, z * width + x)] = d.LockId;
            }
        }

        var linkTo = new Dictionary<(int L, int K), List<(int L, int K)>>();
        CheckLinks(layout, grids, walk, issues);
        foreach (WalkLink link in walk.Links)
        {
            var ends = new List<(int L, int K)>(link.Cells.Count);
            foreach ((int level, int x, int z) in link.Cells)
            {
                ends.Add((level, z * walk.Levels[level].Width + x));
            }

            foreach ((int L, int K) a in ends)
            {
                var other = new List<(int L, int K)>();
                foreach ((int L, int K) b in ends)
                {
                    if (b.L != a.L)
                    {
                        other.Add(b);
                    }
                }

                linkTo[a] = other;
            }
        }

        var keyOfRoom = new ushort[layout.Rooms.Count + 1];
        foreach (GraphNode n in graph.Nodes)
        {
            if (n.KeyId != 0 && n.Id < keyOfRoom.Length)
            {
                keyOfRoom[n.Id] = n.KeyId;
            }
        }

        var held = new HashSet<ushort>();
        var waiting = new HashSet<(int L, int K)>();
        var queue = new Queue<(int L, int K)>();

        // Start where the player spawns: the entrance marker; without markers, the entrance room's first walkable cell.
        MarkerInfo entranceMarker = markers?.FirstOrDefault(m => m.Type == "entrance");
        if (entranceMarker != null && TryCell(walk, entranceMarker, out int startK))
        {
            Seed(entranceMarker.Level, startK);
        }
        else
        {
            Room entrance = layout.Rooms.FirstOrDefault(r => r.Role == RoomRole.Entrance) ?? layout.Rooms[0];
            WalkLevel ew = walk.Levels[entrance.Level];
            foreach ((int ei, int ej) in entrance.Cells)
            {
                for (int s = 0; s < R * R && queue.Count == 0; s++)
                {
                    int k = (ej * R + s / R) * ew.Width + ei * R + s % R;
                    if ((ew.Flags[k] & WalkFlags.Walkable) != 0)
                    {
                        Seed(entrance.Level, k);
                    }
                }

                if (queue.Count > 0)
                {
                    break;
                }
            }
        }

        const WalkFlags linkable = WalkFlags.Door | WalkFlags.Stair;
        while (true)
        {
            while (queue.TryDequeue(out (int L, int K) c))
            {
                WalkLevel w = walk.Levels[c.L];
                int x = c.K % w.Width;
                int z = c.K / w.Width;
                ushort key = keyOfRoom[grids[c.L].RoomAt(x / R, z / R)];
                if (key != 0)
                {
                    held.Add(key);
                }

                if (x + 1 < w.Width && StepOk(w, c.K, c.K + 1))
                {
                    Seed(c.L, c.K + 1);
                }

                if (x > 0 && StepOk(w, c.K, c.K - 1))
                {
                    Seed(c.L, c.K - 1);
                }

                if (z + 1 < w.Depth && StepOk(w, c.K, c.K + w.Width))
                {
                    Seed(c.L, c.K + w.Width);
                }

                if (z > 0 && StepOk(w, c.K, c.K - w.Width))
                {
                    Seed(c.L, c.K - w.Width);
                }

                // Link ends are door-strip or ramp cells: no dictionary lookup for the other ~99 % of cells.
                if ((w.Flags[c.K] & linkable) != 0 && linkTo.TryGetValue(c, out List<(int L, int K)> other))
                {
                    foreach ((int L, int K) o in other)
                    {
                        Seed(o.L, o.K);
                    }
                }
            }

            // Gates whose key is now held open; stop when no waiting gate cell can open.
            var open = new List<(int L, int K)>();
            foreach ((int L, int K) c in waiting)
            {
                if (!reached[c.L][c.K] && held.Contains(gateOf[c]))
                {
                    open.Add(c);
                }
            }

            waiting.Clear();
            if (open.Count == 0)
            {
                break;
            }

            open.Sort();
            foreach ((int L, int K) c in open)
            {
                reached[c.L][c.K] = true;
                queue.Enqueue(c);
            }
        }

        var roomReached = new bool[layout.Rooms.Count + 1];
        for (int k = 0; k < levels; k++)
        {
            WalkLevel w = walk.Levels[k];
            bool[] rk = reached[k];
            for (int c = 0; c < rk.Length; c++)
            {
                if (rk[c])
                {
                    roomReached[grids[k].RoomAt(c % w.Width / R, c / w.Width / R)] = true;
                }
            }
        }

        var inPocketScan = new HashSet<int>();
        var holes = new HashSet<int>();
        foreach (StairLink s in layout.Stairs)
        {
            holes.Add(s.TopRoom);
        }

        foreach (Room room in layout.Rooms)
        {
            if (holes.Contains(room.Id))
            {
                continue;
            }

            if (!roomReached[room.Id])
            {
                (int i, int j) = room.Cells[0];
                issues.Add(new CheckIssue("walk-unreachable", room.Level, i, j, $"{room.Role} room {room.Id} not reached on the walk grid"));
                continue;
            }

            // No pockets: every unreached walkable component of a reached room that could hold a body is an issue. A sliver
            // no body fits in (a 0.5 m cell between rocks and a wall) is not a place anyone can stand, so it is not a pocket.
            WalkLevel w = walk.Levels[room.Level];
            int pockets = 0;
            (int pi, int pj) = (0, 0);
            foreach ((int i, int j) in room.Cells)
            {
                for (int s = 0; s < R * R; s++)
                {
                    int k = (j * R + s / R) * w.Width + i * R + s % R;
                    if ((w.Flags[k] & WalkFlags.Walkable) == 0 || reached[room.Level][k] || inPocketScan.Contains(k))
                    {
                        continue;
                    }

                    List<int> component = PocketComponent(w, reached[room.Level], k, inPocketScan);
                    if (HoldsBody(w, component, bodyRadiusM))
                    {
                        if (pockets == 0)
                        {
                            (pi, pj) = (i, j);
                        }

                        pockets += component.Count;
                    }
                }
            }

            inPocketScan.Clear();
            if (pockets > 0)
            {
                issues.Add(new CheckIssue("walk-pocket", room.Level, pi, pj, $"{room.Role} room {room.Id}: {pockets} walkable cells cut off"));
            }
        }

        // door-blocked: a reached room whose side of a door opening is never reached (a prop or a wall shut it).
        foreach (Door d in layout.Doors)
        {
            if (!EdgeKinds.IsPassage(d.Kind))
            {
                continue; // a window is seen through, never walked through: no side of it has to be reached via it
            }

            int width = walk.Levels[d.Level].Width;
            (int di, int dj) = Dirs.Step(d.Side);
            foreach ((int ci, int cj, bool far) in new[] { (d.I, d.J, false), (d.I + di, d.J + dj, true) })
            {
                int room = grids[d.Level].RoomAt(ci, cj);
                if (holes.Contains(room) || !roomReached[room])
                {
                    continue;
                }

                bool any = false;
                foreach ((int x, int z) in OpeningCells(d, bothSides: false, farSide: far))
                {
                    any |= reached[d.Level][z * width + x];
                }

                if (!any)
                {
                    issues.Add(new CheckIssue("door-blocked", d.Level, ci, cj, $"door {d.RoomA}→{d.RoomB}: the side in room {room} is never reached"));
                }
            }
        }

        if (markers != null)
        {
            foreach (MarkerInfo m in markers)
            {
                if (m.Type is not ("spawn" or "boss" or "key" or "entrance" or "exit"))
                {
                    continue;
                }

                if (!TryCell(walk, m, out int k) || !reached[m.Level][k])
                {
                    string detail = $"{m.Type} marker in room {m.Room} not reachable";
                    issues.Add(new CheckIssue("marker-unreachable", m.Level, (int)(m.Position[0] / 4), (int)(m.Position[2] / 4), detail));
                }
            }
        }

        return issues;

        void Seed(int level, int k)
        {
            if (reached[level][k] || (walk.Levels[level].Flags[k] & WalkFlags.Walkable) == 0)
            {
                return;
            }

            if (gateOf.TryGetValue((level, k), out ushort lockId) && !held.Contains(lockId))
            {
                waiting.Add((level, k));
                return;
            }

            reached[level][k] = true;
            queue.Enqueue((level, k));
        }
    }

    /// <summary>Step-up between neighbouring walk cells (ASSET §5.6 walk contract; until MOTOR defines its own).</summary>
    public const int StepMm = 250;

    /// <summary>
    /// Body radius for the pocket rule (contract assumption beside <see cref="StepMm"/>, to align with MOTOR): an unreached
    /// walk component is a pocket only if it contains a disc of this radius.
    /// </summary>
    public const double BodyRadiusM = 0.35;

    /// <summary>Door and gate sills may step up to 0.4 m (ASSET §5.6 exception, catalogue 49).</summary>
    public const int SillMm = 400;

    /// <summary>Between two ramp cells: a 45° ramp rises 500 mm per 0.5 m walk cell; 600 leaves margin, not a gap.</summary>
    public const int RampStepMm = 600;

    /// <summary>
    /// Can a mover cross from walk cell a to its neighbour b? Height difference ≤ <see cref="StepMm"/>, ≤
    /// <see cref="SillMm"/> when either cell is a door opening (sill), ≤ <see cref="RampStepMm"/> when both are ramp cells
    /// (a continuous surface sampled every 0.5 m: a 45° ramp differs by 0.5 m per cell).
    /// </summary>
    /// <summary>The unreached walkable component holding <paramref name="start"/> on one level (4-neighbours, step rule).</summary>
    private static List<int> PocketComponent(WalkLevel w, bool[] reached, int start, HashSet<int> seen)
    {
        var component = new List<int> { start };
        seen.Add(start);
        for (int n = 0; n < component.Count; n++)
        {
            int k = component[n];
            int x = k % w.Width;
            int z = k / w.Width;
            Visit(x > 0, k - 1);
            Visit(x < w.Width - 1, k + 1);
            Visit(z > 0, k - w.Width);
            Visit(z < w.Depth - 1, k + w.Width);

            void Visit(bool inside, int o)
            {
                if (inside && !reached[o] && (w.Flags[o] & WalkFlags.Walkable) != 0 && !seen.Contains(o) && StepOk(w, k, o))
                {
                    seen.Add(o);
                    component.Add(o);
                }
            }
        }

        return component;
    }

    /// <summary>
    /// Whether a disc of radius <paramref name="r"/> fits inside the union of the component's walk cells. Candidate centres
    /// on an eighth-of-a-cell lattice (corners and centres included); a centre fits when every cell the open disc touches
    /// belongs to the component.
    /// </summary>
    internal static bool HoldsBody(WalkLevel w, List<int> component, double r)
    {
        const double Cell = 4.0 / R; // 4 m grid cells, R walk cells per side
        const int Sub = 4;
        var set = new HashSet<int>(component);
        int reach = (int)Math.Ceiling(r / Cell);
        foreach (int k in component)
        {
            int cx = k % w.Width;
            int cz = k / w.Width;
            for (int s = 0; s < Sub * Sub; s++)
            {
                double px = (cx + (double)(s % Sub) / Sub) * Cell;
                double pz = (cz + (double)(s / Sub) / Sub) * Cell;
                if (DiscFits(px, pz))
                {
                    return true;
                }
            }
        }

        return false;

        bool DiscFits(double px, double pz)
        {
            int x0 = (int)Math.Floor(px / Cell);
            int z0 = (int)Math.Floor(pz / Cell);
            for (int z = z0 - reach; z <= z0 + reach; z++)
            {
                for (int x = x0 - reach; x <= x0 + reach; x++)
                {
                    double dx = Math.Max(Math.Max(x * Cell - px, px - (x + 1) * Cell), 0);
                    double dz = Math.Max(Math.Max(z * Cell - pz, pz - (z + 1) * Cell), 0);
                    if (dx * dx + dz * dz >= r * r)
                    {
                        continue; // the open disc does not enter this cell
                    }

                    if (x < 0 || z < 0 || x >= w.Width || z >= w.Depth || !set.Contains(z * w.Width + x))
                    {
                        return false;
                    }
                }
            }

            return true;
        }
    }

    private static bool StepOk(WalkLevel w, int a, int b)
    {
        int dh = Math.Abs(w.HeightMm[a] - w.HeightMm[b]);
        if (dh <= StepMm)
        {
            return true;
        }

        WalkFlags fa = w.Flags[a];
        WalkFlags fb = w.Flags[b];
        if ((fa & fb & WalkFlags.Stair) != 0)
        {
            return dh <= RampStepMm; // along a ramp: its slope over one walk cell, never a fall beside it
        }

        return dh <= SillMm && ((fa | fb) & WalkFlags.Door) != 0;
    }

    /// <summary>The walkable walk cell under a marker; false if outside the grid or not walkable.</summary>
    private static bool TryCell(WalkGrid walk, MarkerInfo m, out int k)
    {
        WalkLevel w = walk.Levels[m.Level];
        int x = (int)Math.Floor(m.Position[0] / 0.5);
        int z = (int)Math.Floor(m.Position[2] / 0.5);
        k = z * w.Width + x;
        return x >= 0 && z >= 0 && x < w.Width && z < w.Depth && (w.Flags[k] & WalkFlags.Walkable) != 0;
    }

    /// <summary>The 2 m opening strip of a door: on the door cell's side, the far side, or both.</summary>
    private static IEnumerable<(int X, int Z)> OpeningCells(Door d, bool bothSides, bool farSide = false, bool fullEdge = false)
    {
        (int di, int dj) = Dirs.Step(d.Side);
        for (int s = 0; s < 2; s++)
        {
            bool far = s == 1;
            if (!bothSides && far != farSide)
            {
                continue;
            }

            (int ci, int cj, Dir side) = far ? (d.I + di, d.J + dj, Dirs.Opposite(d.Side)) : (d.I, d.J, d.Side);
            for (int t = fullEdge ? 0 : 2; t < (fullEdge ? R : R - 2); t++)
            {
                (int sx, int sz) = side switch { Dir.N => (t, 0), Dir.S => (t, R - 1), Dir.W => (0, t), _ => (R - 1, t) };
                yield return (ci * R + sx, cj * R + sz);
            }
        }
    }

    /// <summary>
    /// Each link must join (a) cells of the upper level lying in the cell in front of the stair's upper door, on the door
    /// side, walkable, and (b) Stair-flagged cells of the stair cell on the level below.
    /// </summary>
    private static void CheckLinks(DungeonLayout layout, IReadOnlyList<LevelGrid> grids, WalkGrid walk, List<CheckIssue> issues)
    {
        foreach (StairLink s in layout.Stairs)
        {
            WalkLink link = walk.Links.FirstOrDefault(l => l.Id == s.Id);
            if (link == null)
            {
                issues.Add(new CheckIssue("bad-link", s.LevelTop, s.I, s.J, $"stair {s.Id} has no walk link"));
                continue;
            }

            (int di, int dj) = Dirs.Step(s.Rise);
            // An open stair (a pit's) arrives with no door: its rise edge is open floor.
            EdgeKind riseEdge = grids[s.LevelTop].EdgeAt(LevelGrid.EdgeOfCell(s.I, s.J, s.Rise));
            bool doorOk = s.Open ? riseEdge == EdgeKind.None : EdgeKinds.IsPassage(riseEdge);
            int upper = 0;
            int lower = 0;
            bool bad = !doorOk;
            foreach ((int level, int x, int z) in link.Cells)
            {
                WalkLevel w = walk.Levels[level];
                WalkFlags f = w.Flags[z * w.Width + x];
                if (level == s.LevelTop)
                {
                    upper++;
                    bool inFront = x / R == s.I + di && z / R == s.J + dj;
                    bad |= !inFront || (f & WalkFlags.Walkable) == 0;
                }
                else if (level == s.LevelTop + 1)
                {
                    lower++;
                    bool onRamp = x / R == s.I && z / R == s.J;
                    bad |= !onRamp || (f & WalkFlags.Stair) == 0;
                }
                else
                {
                    bad = true;
                }
            }

            if (bad || upper == 0 || lower == 0)
            {
                issues.Add(new CheckIssue("bad-link", s.LevelTop, s.I, s.J, $"stair {s.Id}: link cells do not join its upper door to its ramp"));
            }
        }
    }
}
