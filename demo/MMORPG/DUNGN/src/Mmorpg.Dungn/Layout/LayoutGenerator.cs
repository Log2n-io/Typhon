using Mmorpg.Dungn.Core;
using Mmorpg.Dungn.Graph;
using Mmorpg.Dungn.Grid;

namespace Mmorpg.Dungn.Layout;

public sealed record LayoutResult(DungeonLayout Layout, bool Success, int Attempts, int LoopsClosed, int LoopsDropped, string FailReason);

/// <summary>
/// Mission graph → spatial layout on the 4 m grid (README §3.2), all draws from the Layout stage stream
/// <c>hash(seed, Layout, attempt)</c>:
/// <list type="number">
/// <item><b>Tree placement.</b> The parent links form a spanning tree in id order (a parent always has a smaller id).
/// Each child is placed against its parent: a door on a free side of a parent boundary cell, optionally a straight
/// corridor (0–3 cells), then the child's shape, positioned so one of its boundary cells faces the door. A child on the
/// next level goes through a <b>stair</b> cell: the hole on the parent's level, the ramp on the child's level, then one
/// landing cell (same stair room) before the child's door, so no door ever stands at a ramp's foot.</item>
/// <item><b>Loop closure.</b> Every non-tree edge (alternative route end, one-way shortcut) gets a direct door when its
/// rooms touch, else a corridor routed by A* over free cells (bends cost extra). A loop that cannot close is dropped and
/// counted; required structure is never dropped.</item>
/// <item><b>Retry.</b> A child that finds no free position after a bounded search fails the attempt; the whole layout is
/// re-rolled with attempt + 1, up to <see cref="MaxAttempts"/>; then the next layout seed (stream round + 1, same graph)
/// starts over, up to <see cref="MaxRounds"/> rounds.</item>
/// </list>
/// Rooms keep their graph id; corridors and stair rooms get ids after the graph's.
/// </summary>
public static class LayoutGenerator
{
    public const int MaxAttempts = 30;
    /// <summary>Layout seeds tried per dungeon seed (<see cref="MaxAttempts"/> attempts each) before the layout fails.</summary>
    public const int MaxRounds = 4;
    private const int TriesPerChild = 160;

    public static LayoutResult Generate(ulong seed, MissionGraph g, double compactness = 0, double windows = 0.5)
    {
        ArgumentNullException.ThrowIfNull(g);
        string reason = "";
        int tried = 0;
        // Rounds: when a layout seed fails all its attempts, the next deterministic layout seed (same graph) starts over.
        // Round 0 is the first layout seed's stream (round 1+ only runs when it fails all its attempts).
        for (int round = 0; round < MaxRounds; round++)
        {
            for (int attempt = 0; attempt < MaxAttempts; attempt++)
            {
                tried++;
                // Tightness decays over retries: full for attempts 0–4, then linearly to loose (0) at attempt 12, so a seed
                // too crowded to pack tight still lays out (loose layouts succeed 100 % over 3 000 seeds).
                double c = compactness * Math.Clamp((12 - attempt) / 8.0, 0, 1);
                var a = new Attempt(seed, ((ulong)(uint)round << 32) | (uint)attempt, g, c, windows);
                if (a.Run(out DungeonLayout layout, out reason))
                {
                    return new LayoutResult(layout, true, tried, a.LoopsClosed, a.LoopsDropped, "");
                }

                if (a.Structural)
                {
                    // A broken graph (missing parent edge, level jump) fails every attempt the same way: say so once.
                    return new LayoutResult(new DungeonLayout(1, 1, 0, [], []), false, tried, 0, 0, reason);
                }
            }
        }

        return new LayoutResult(new DungeonLayout(1, 1, 0, [], []), false, tried, 0, 0, reason);
    }

    private sealed class Draft
    {
        public int Id;
        public RoomRole Role;
        public int Level;
        public List<(int I, int J)> Cells;
        public string Shape = "rect";
        public List<(int I, int J)> Pillars = [];
    }

    private sealed class Attempt
    {
        private readonly MissionGraph _g;
        private Rng _rng;
        private readonly Dictionary<(int L, int I, int J), int> _occ = [];
        private readonly List<Draft> _rooms = [];
        private readonly List<Door> _doors = [];
        private readonly List<(int Top, int Bottom, int Level, int I, int J, Dir Rise)> _stairs = [];
        private readonly Dictionary<int, (int I0, int J0, int I1, int J1)> _box = [];
        private readonly List<(int I, int J)> _facing = [];
        private readonly double _compactness;
        private readonly double _windows;

        public Attempt(ulong seed, ulong attempt, MissionGraph g, double compactness, double windows)
        {
            _g = g;
            _windows = windows;
            _rng = new Rng(seed, Stage.Layout, attempt);
            _compactness = compactness;
        }

        public int LoopsClosed { get; private set; }

        public int LoopsDropped { get; private set; }

        /// <summary>The failure comes from the graph, not from the draws: retrying cannot help.</summary>
        public bool Structural { get; private set; }

        public bool Run(out DungeonLayout layout, out string reason)
        {
            layout = null;
            reason = "";
            var treeEdges = new HashSet<int>();

            // Graph rooms first, so room id = graph id = index + 1.
            foreach (GraphNode n in _g.Nodes)
            {
                _rooms.Add(new Draft { Id = n.Id, Role = n.Role, Level = n.Level, Cells = [] });
            }

            for (int id = 2; id <= _g.Nodes.Count; id++)
            {
                int e = FindEdge(_g.Node(id).Parent, id);
                if (e < 0)
                {
                    reason = $"node {id} has no edge to its parent {_g.Node(id).Parent}";
                    Structural = true;
                    return false;
                }

                treeEdges.Add(e);
            }

            // Breadth-first placement over the parent tree: a room's children are placed while space around it is
            // still free (id order placed side rooms last, next to parents long walled in).
            List<int> order = BreadthFirstOrder();
            var rank = new int[_g.Nodes.Count + 1];
            for (int k = 0; k < order.Count; k++)
            {
                rank[order[k]] = k;
            }

            // A loop closes as soon as both its rooms exist (when the later-placed one is placed), before rooms placed
            // afterwards can wall either end in.
            var loopsAt = new Dictionary<int, List<GraphEdge>>();
            for (int e = 0; e < _g.Edges.Count; e++)
            {
                if (!treeEdges.Contains(e))
                {
                    int later = rank[_g.Edges[e].A] > rank[_g.Edges[e].B] ? _g.Edges[e].A : _g.Edges[e].B;
                    if (!loopsAt.TryGetValue(later, out List<GraphEdge> list))
                    {
                        loopsAt[later] = list = [];
                    }

                    list.Add(_g.Edges[e]);
                }
            }

            RoomShape first = RoomTemplates.Pick(ref _rng, _g.Node(1).Role);
            _rooms[0].Shape = first.Kind;
            Add(_rooms[0], first.Cells, 0, 0);
            AddPillars(_rooms[0], first.Pillars, 0, 0);
            foreach (int id in order.Skip(1))
            {
                GraphNode node = _g.Node(id);
                if (node.Level != _rooms[node.Parent - 1].Level && node.Level != _rooms[node.Parent - 1].Level + 1)
                {
                    reason = $"node {id} on level {node.Level} under parent {node.Parent} on level {_rooms[node.Parent - 1].Level}: a stair edge steps exactly one level down";
                    Structural = true;
                    return false;
                }

                if (!PlaceChild(node.Parent, id, _g.Edges[FindEdge(node.Parent, id)], loopsAt.GetValueOrDefault(id)))
                {
                    reason = $"no room for {node.Role} {id} next to {node.Parent}";
                    return false;
                }

                foreach (GraphEdge loop in loopsAt.GetValueOrDefault(id) ?? [])
                {
                    if (Close(loop))
                    {
                        LoopsClosed++;
                    }
                    else
                    {
                        LoopsDropped++;
                    }
                }
            }

            layout = Build();
            return true;
        }

        private List<int> BreadthFirstOrder()
        {
            var children = new List<int>[_g.Nodes.Count + 1];
            foreach (GraphNode n in _g.Nodes)
            {
                if (n.Parent != 0)
                {
                    (children[n.Parent] ??= []).Add(n.Id);
                }
            }

            var order = new List<int>(_g.Nodes.Count) { 1 };
            for (int k = 0; k < order.Count; k++)
            {
                order.AddRange(children[order[k]] ?? []);
            }

            return order;
        }

        private int FindEdge(int a, int b)
        {
            for (int k = 0; k < _g.Edges.Count; k++)
            {
                GraphEdge e = _g.Edges[k];
                if ((e.A == a && e.B == b) || (e.A == b && e.B == a))
                {
                    return k;
                }
            }

            return -1;
        }

        private static (EdgeKind Kind, ushort Lock) DoorOf(GraphEdge e) => e.Kind switch
        {
            GraphEdgeKind.Lock => (EdgeKind.Gate, e.LockId),
            GraphEdgeKind.Secret => (EdgeKind.Secret, 0),
            _ => (EdgeKind.Door, 0), // one-way: a door in geometry; the gameplay side enforces the direction
        };

        private bool PlaceChild(int parentId, int childId, GraphEdge edge, List<GraphEdge> loops)
        {
            Draft parent = _rooms[parentId - 1];
            Draft child = _rooms[childId - 1];
            bool stair = child.Level != parent.Level; // exactly one level down: checked by Run

            List<((int I, int J) Cell, Dir Side)> boundary = Boundary(parent);
            int[] lengths = edge.Kind == GraphEdgeKind.Secret ? [0] : stair ? [0, 0, 1, 2] : [0, 0, 1, 1, 1, 2, 2, 3];
            int[] farLengths = edge.Kind == GraphEdgeKind.Secret ? [0] : [2, 3, 4, 5, 6];
            if (_compactness > 0 && edge.Kind != GraphEdgeKind.Secret)
            {
                // Tight: the loose distribution truncated at round(3 · (1 − c)), so it is continuous at c = 0 and never
                // lengthens a stair corridor beyond its own set.
                int max = (int)Math.Round(3 * (1 - _compactness));
                int keep = 0;
                foreach (int l in lengths)
                {
                    keep += l <= max ? 1 : 0;
                }

                int[] cut = new int[Math.Max(1, keep)];
                int w = 0;
                foreach (int l in lengths)
                {
                    if (l <= max)
                    {
                        cut[w++] = l;
                    }
                }

                lengths = cut;
            }

            // Compactness 0: the first fitting candidate (M2 behaviour, same draws). Above 0: the best of up to
            // 1 + 15·c fitting candidates by bounding-box growth, then corridor length.
            int want = 1 + (int)Math.Round(15 * _compactness);
            Candidate best = null;
            int found = 0;
            for (int t = 0; t < TriesPerChild && boundary.Count > 0 && found < want; t++)
            {
                ((int I, int J) pc, Dir d) = boundary[_rng.NextInt(boundary.Count)];
                (int di, int dj) = Dirs.Step(d);
                // Second half of the search: longer corridors, to get out of a crowded neighbourhood.
                int[] pool = t < TriesPerChild / 2 ? lengths : farLengths;
                int len = pool[_rng.NextInt(pool.Length)];
                var corridor = new List<(int I, int J)>(len);
                for (int k = 1; k <= len; k++)
                {
                    corridor.Add((pc.I + di * k, pc.J + dj * k));
                }

                (int I, int J) stairCell = (pc.I + di * (len + 1), pc.J + dj * (len + 1));
                // A stair's foot never touches a door or gate: one landing cell (part of the lower stair room) separates
                // the ramp from the child's door. The ramp starts one riser before its piece, so a door right at the foot
                // would put its lintel over the first tread (~1.7 m headroom for a 2.2 m body, catalogue 44+ colliders).
                (int I, int J) landing = (stairCell.I + di, stairCell.J + dj);
                (int I, int J) attach = stair ? (landing.I + di, landing.J + dj) : stairCell;

                // Stair-top landing (MOTOR, 2026-11-07): a gate's sill (0.38 m) right at a stair top is a ~0.73 m step off the
                // 45° ramp, one-way for a body. A gated stair edge gets a corridor cell first: the gate opens onto flat floor
                // and the stair top keeps a plain (sill-free) door.
                if (stair && len == 0 && edge.Kind == GraphEdgeKind.Lock)
                {
                    continue;
                }

                RoomShape picked = RoomTemplates.Pick(ref _rng, child.Role);
                List<(int I, int J)> shape = picked.Cells;
                Dir back = Dirs.Opposite(d);
                (int bi, int bj) = Dirs.Step(back);
                _facing.Clear();
                foreach ((int I, int J) c in shape)
                {
                    if (!shape.Contains((c.I + bi, c.J + bj)))
                    {
                        _facing.Add(c);
                    }
                }

                (int I, int J) e = _facing[_rng.NextInt(_facing.Count)];
                int oi = attach.I - e.I;
                int oj = attach.J - e.J;

                if (!AllFree(parent.Level, corridor, 0, 0) || !AllFree(child.Level, shape, oi, oj))
                {
                    continue;
                }

                // Non-convex shapes (T, cross) can wrap around the corridor or stair cell: those cells must stay outside.
                if (Overlaps(shape, oi, oj, corridor)
                    || (stair && (shape.Contains((stairCell.I - oi, stairCell.J - oj)) || shape.Contains((landing.I - oi, landing.J - oj)))))
                {
                    continue;
                }

                if (stair && (!Free(parent.Level, stairCell) || !Free(child.Level, stairCell) || !Free(child.Level, landing)))
                {
                    continue;
                }

                found++;
                long score = Growth(child.Level, shape, oi, oj) * 100 + len;
                if (_compactness > 0 && loops is not null)
                {
                    // Tight: a position touching a loop partner closes that loop with a direct door, not a corridor
                    // squeezed through packed space.
                    foreach (GraphEdge loop in loops)
                    {
                        int partner = loop.A == childId ? loop.B : loop.A;
                        if (_rooms[partner - 1].Level == child.Level && Touches(child.Level, shape, oi, oj, partner))
                        {
                            score -= 100_000;
                        }
                    }
                }

                var cand = new Candidate(pc, d, len, corridor, stairCell, picked, oi, oj, score);
                if (best is null || cand.Score < best.Score)
                {
                    best = cand;
                }
            }

            if (best is null)
            {
                return false;
            }

            Commit(parentId, childId, edge, stair, best);
            return true;
        }

        private sealed record Candidate(
            (int I, int J) Pc,
            Dir D,
            int Len,
            List<(int I, int J)> Corridor,
            (int I, int J) StairCell,
            RoomShape Shape,
            int Oi,
            int Oj,
            long Score);

        private void Commit(int parentId, int childId, GraphEdge edge, bool stair, Candidate c)
        {
            Draft parent = _rooms[parentId - 1];
            Draft child = _rooms[childId - 1];
            (EdgeKind kind, ushort lockId) = DoorOf(edge);
            child.Shape = c.Shape.Kind;
            Add(child, c.Shape.Cells, c.Oi, c.Oj);
            AddPillars(child, c.Shape.Pillars, c.Oi, c.Oj);
            int from = parentId;
            (int I, int J) fromCell = c.Pc;
            bool first = true;
            if (c.Len > 0)
            {
                Draft corr = NewRoom(RoomRole.Corridor, parent.Level, c.Corridor);
                _doors.Add(new Door(from, corr.Id, parent.Level, fromCell.I, fromCell.J, c.D, kind, lockId));
                first = false;
                from = corr.Id;
                fromCell = c.Corridor[^1];
            }

            if (stair)
            {
                Draft top = NewRoom(RoomRole.Stair, parent.Level, [c.StairCell]);
                (int di, int dj) = Dirs.Step(c.D);
                (int I, int J) landing = (c.StairCell.I + di, c.StairCell.J + dj);
                Draft bottom = NewRoom(RoomRole.Stair, child.Level, [c.StairCell, landing]); // ramp + landing: open between them
                _doors.Add(new Door(from, top.Id, parent.Level, fromCell.I, fromCell.J, c.D, first ? kind : EdgeKind.Door, first ? lockId : (ushort)0));
                _doors.Add(new Door(bottom.Id, childId, child.Level, landing.I, landing.J, c.D, EdgeKind.Door));
                _stairs.Add((top.Id, bottom.Id, parent.Level, c.StairCell.I, c.StairCell.J, Dirs.Opposite(c.D)));
            }
            else
            {
                _doors.Add(new Door(from, childId, parent.Level, fromCell.I, fromCell.J, c.D, first ? kind : EdgeKind.Door, first ? lockId : (ushort)0));
            }
        }

        private bool Touches(int level, List<(int I, int J)> shape, int oi, int oj, int room)
        {
            foreach ((int i, int j) in shape)
            {
                foreach (Dir d in Dirs.All)
                {
                    (int di, int dj) = Dirs.Step(d);
                    if (_occ.TryGetValue((level, i + oi + di, j + oj + dj), out int r) && r == room)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>Cells the level's bounding box would gain if the shape were placed at (oi, oj).</summary>
        private long Growth(int level, List<(int I, int J)> shape, int oi, int oj)
        {
            if (!_box.TryGetValue(level, out (int I0, int J0, int I1, int J1) b))
            {
                return 0;
            }

            int i0 = b.I0, j0 = b.J0, i1 = b.I1, j1 = b.J1;
            foreach ((int i, int j) in shape)
            {
                i0 = Math.Min(i0, i + oi);
                j0 = Math.Min(j0, j + oj);
                i1 = Math.Max(i1, i + oi);
                j1 = Math.Max(j1, j + oj);
            }

            return (long)(i1 - i0 + 1) * (j1 - j0 + 1) - (long)(b.I1 - b.I0 + 1) * (b.J1 - b.J0 + 1);
        }

        /// <summary>Loop-closing edge: a direct door when the rooms touch, else an A* corridor between them.</summary>
        private bool Close(GraphEdge edge)
        {
            Draft a = _rooms[edge.A - 1];
            Draft b = _rooms[edge.B - 1];
            if (a.Level != b.Level)
            {
                return false;
            }

            (EdgeKind kind, ushort lockId) = DoorOf(edge);
            var bCells = new HashSet<(int I, int J)>(b.Cells);
            foreach ((int I, int J) c in a.Cells)
            {
                foreach (Dir d in Dirs.All)
                {
                    (int di, int dj) = Dirs.Step(d);
                    if (bCells.Contains((c.I + di, c.J + dj)))
                    {
                        _doors.Add(new Door(a.Id, b.Id, a.Level, c.I, c.J, d, kind, lockId));
                        return true;
                    }
                }
            }

            List<(int I, int J)> path = CorridorRouter.Route(a.Cells, b.Cells, c => Free(a.Level, c), out (int I, int J) startCell, out Dir startSide, out (int I, int J) endCell, out Dir endSide);
            if (path == null)
            {
                return false;
            }

            Draft corr = NewRoom(RoomRole.Corridor, a.Level, path);
            _doors.Add(new Door(a.Id, corr.Id, a.Level, startCell.I, startCell.J, startSide, kind, lockId));
            (int ei, int ej) = Dirs.Step(endSide);
            _doors.Add(new Door(corr.Id, b.Id, a.Level, endCell.I + ei, endCell.J + ej, Dirs.Opposite(endSide), EdgeKind.Door));
            return true;
        }

        private List<((int I, int J) Cell, Dir Side)> Boundary(Draft r)
        {
            var set = new HashSet<(int I, int J)>(r.Cells);
            var list = new List<((int I, int J), Dir)>();
            foreach ((int I, int J) c in r.Cells)
            {
                foreach (Dir d in Dirs.All)
                {
                    (int di, int dj) = Dirs.Step(d);
                    if (!set.Contains((c.I + di, c.J + dj)) && Free(r.Level, (c.I + di, c.J + dj)))
                    {
                        list.Add((c, d));
                    }
                }
            }

            return list;
        }

        private bool Free(int level, (int I, int J) c) => !_occ.ContainsKey((level, c.I, c.J));

        private bool AllFree(int level, List<(int I, int J)> cells, int oi, int oj)
        {
            foreach ((int i, int j) in cells)
            {
                if (_occ.ContainsKey((level, i + oi, j + oj)))
                {
                    return false;
                }
            }

            return true;
        }

        private void Add(Draft r, List<(int I, int J)> shape, int oi, int oj)
        {
            foreach ((int i, int j) in shape)
            {
                int ci = i + oi;
                int cj = j + oj;
                r.Cells.Add((ci, cj));
                _occ[(r.Level, ci, cj)] = r.Id;
                _box[r.Level] = _box.TryGetValue(r.Level, out var b)
                    ? (Math.Min(b.I0, ci), Math.Min(b.J0, cj), Math.Max(b.I1, ci), Math.Max(b.J1, cj))
                    : (ci, cj, ci, cj);
            }
        }

        private void AddPillars(Draft r, List<(int I, int J)> pillars, int oi, int oj)
        {
            foreach ((int i, int j) in pillars)
            {
                r.Pillars.Add((i + oi, j + oj));
            }
        }

        private static bool Overlaps(List<(int I, int J)> shape, int oi, int oj, List<(int I, int J)> cells)
        {
            foreach ((int i, int j) in cells)
            {
                if (shape.Contains((i - oi, j - oj)))
                {
                    return true;
                }
            }

            return false;
        }

        private Draft NewRoom(RoomRole role, int level, List<(int I, int J)> cells)
        {
            var r = new Draft { Id = _rooms.Count + 1, Role = role, Level = level, Cells = [], Shape = role == RoomRole.Stair ? "stair" : "corridor" };
            _rooms.Add(r);
            Add(r, cells, 0, 0);
            return r;
        }

        /// <summary>
        /// Openings that carry no gameplay (Loïc, M3): a plain door between a pillared hall and a corridor becomes an
        /// <b>arch</b>; two touching spaces with no opening between them (room–room or room–corridor) get a <b>window</b>
        /// (see-through, not passable) with probability <c>windows</c> (a generation parameter). Drawn after every placement
        /// draw, so the layout itself is unchanged.
        /// A window edge needs its wall to run straight through both end vertices (the same rooms continue on both sides
        /// along the wall), because an opening is a full-edge piece and never part of a joint.
        /// </summary>
        private void AddArchesAndWindows()
        {
            var byId = _rooms.ToDictionary(r => r.Id);
            Draft RoomOf(int id) => byId[id];
            for (int k = 0; k < _doors.Count; k++)
            {
                Door d = _doors[k];
                if (d.Kind != EdgeKind.Door)
                {
                    continue;
                }

                Draft a = RoomOf(d.RoomA);
                Draft b = RoomOf(d.RoomB);
                if ((a.Shape == "hall" && b.Role == RoomRole.Corridor) || (b.Shape == "hall" && a.Role == RoomRole.Corridor))
                {
                    _doors[k] = d with { Kind = EdgeKind.Arch };
                }
            }

            var opened = new HashSet<(int, int)>();
            foreach (Door d in _doors)
            {
                opened.Add((Math.Min(d.RoomA, d.RoomB), Math.Max(d.RoomA, d.RoomB)));
            }

            // Candidate edges per room pair, in a deterministic order (rooms by id, cells in placement order, E then S).
            var candidates = new SortedDictionary<(int A, int B), List<Door>>();
            foreach (Draft r in _rooms)
            {
                if (!Windowed(r.Role))
                {
                    continue;
                }

                foreach ((int i, int j) in r.Cells)
                {
                    foreach (Dir side in new[] { Dir.E, Dir.S })
                    {
                        (int di, int dj) = Dirs.Step(side);
                        if (!_occ.TryGetValue((r.Level, i + di, j + dj), out int other) || other == r.Id || !Windowed(RoomOf(other).Role)
                            || (r.Role == RoomRole.Corridor && RoomOf(other).Role == RoomRole.Corridor))
                        {
                            continue; // corridor–corridor: a window between two passages shows nothing new
                        }

                        // Straight wall through both vertices: the cells beside A and beside B (across the wall's axis)
                        // belong to the same two rooms.
                        (int pi, int pj) = (dj, di); // perpendicular to the step
                        bool straight = true;
                        foreach (int s in new[] { 1, -1 })
                        {
                            straight &= _occ.TryGetValue((r.Level, i + pi * s, j + pj * s), out int a2) && a2 == r.Id
                                && _occ.TryGetValue((r.Level, i + di + pi * s, j + dj + pj * s), out int b2) && b2 == other;
                        }

                        (int lo, int hi) = (Math.Min(r.Id, other), Math.Max(r.Id, other));
                        if (!straight || opened.Contains((lo, hi)))
                        {
                            continue;
                        }

                        if (!candidates.TryGetValue((lo, hi), out List<Door> list))
                        {
                            candidates[(lo, hi)] = list = [];
                        }

                        list.Add(new Door(r.Id, other, r.Level, i, j, side, EdgeKind.Window));
                    }
                }
            }

            foreach (List<Door> list in candidates.Values)
            {
                if (_rng.NextDouble() < _windows)
                {
                    _doors.Add(list[_rng.NextInt(list.Count)]);
                }
            }
        }

        /// <summary>Spaces that take windows: rooms and corridors, never stair rooms or secret rooms (a window would give them away).</summary>
        private static bool Windowed(RoomRole role) => role is not (RoomRole.Stair or RoomRole.Secret);

        /// <summary>Shifts everything so the minimum cell is (1, 1): a one-cell margin keeps every wall inside the grid.</summary>
        private DungeonLayout Build()
        {
            AddArchesAndWindows();
            int mi = _rooms.SelectMany(r => r.Cells).Min(c => c.I);
            int mj = _rooms.SelectMany(r => r.Cells).Min(c => c.J);
            int xi = _rooms.SelectMany(r => r.Cells).Max(c => c.I);
            int xj = _rooms.SelectMany(r => r.Cells).Max(c => c.J);
            int si = 1 - mi;
            int sj = 1 - mj;
            var rooms = _rooms.Select(r => new Room(r.Id, r.Role, r.Level, r.Cells.Select(c => (c.I + si, c.J + sj)).ToList()) { Shape = r.Shape }).ToList();
            var pillars = _rooms.SelectMany(r => r.Pillars.Select(p => new Pillar(r.Level, p.I + si, p.J + sj, r.Id))).ToList();
            var doors = _doors.Select(d => d with { I = d.I + si, J = d.J + sj }).ToList();
            var stairs = _stairs.Select((s, k) => new StairLink((ushort)(k + 1), s.Top, s.Bottom, s.Level, s.I + si, s.J + sj, s.Rise)).ToList();
            return new DungeonLayout(xi - mi + 3, xj - mj + 3, _g.Levels, rooms, doors, stairs, pillars);
        }
    }
}
