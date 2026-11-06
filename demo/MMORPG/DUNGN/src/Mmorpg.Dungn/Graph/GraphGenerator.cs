using Mmorpg.Dungn.Core;
using Mmorpg.Dungn.Layout;

namespace Mmorpg.Dungn.Graph;

/// <summary>
/// Mission graph by a small rewrite grammar (README §3.1), all draws from the Graph stage stream:
/// <list type="number">
/// <item>Main path: entrance → n rooms → boss → exit.</item>
/// <item>Locks on main-path edges, sorted; lock k splits the path into regions. Its key sits at the end of a 1–2 room
/// branch hung off a main node of the region just before it, so it is always reachable before the lock.</item>
/// <item>Loops: an alternative 1–2 room route between two main nodes of the SAME region (it never bypasses a lock),
/// or a one-way shortcut from a later main node back to an earlier one (backwards, so it never bypasses a lock).</item>
/// <item>Side rooms as leaves; one secret room behind a secret edge.</item>
/// <item>Levels: the main path is cut into contiguous segments; other nodes take their parent's level; an edge between
/// levels is a stair edge (becomes a stair room at layout).</item>
/// </list>
/// </summary>
public static class GraphGenerator
{
    private static readonly RoomRole[] MainRoles = [RoomRole.Guard, RoomRole.Guard, RoomRole.Corridor, RoomRole.Library, RoomRole.Quarters, RoomRole.Storage];
    private static readonly RoomRole[] SideRoles = [RoomRole.Storage, RoomRole.Quarters, RoomRole.Library, RoomRole.Shrine, RoomRole.Treasure];

    public static MissionGraph Generate(ulong seed, GraphPreset p)
    {
        ArgumentNullException.ThrowIfNull(p);
        var rng = new Rng(seed, Stage.Graph);
        var b = new Builder();

        // 1. Main path.
        int nMain = Range(ref rng, p.MainMin, p.MainMax);
        var main = new List<int> { b.Add(RoomRole.Entrance, 0) };
        for (int k = 0; k < nMain; k++)
        {
            main.Add(b.Add(MainRoles[rng.NextInt(MainRoles.Length)], main[^1]));
        }

        main.Add(b.Add(RoomRole.Boss, main[^1]));
        main.Add(b.Add(RoomRole.Exit, main[^1]));
        int bossIdx = main.Count - 2;
        var mainEdge = new int[main.Count - 1]; // edge index of main[i] → main[i+1]
        for (int i = 0; i + 1 < main.Count; i++)
        {
            mainEdge[i] = b.Link(main[i], main[i + 1], GraphEdgeKind.Open);
        }

        // 2. Locks on main edges 1 … bossIdx−1 (never entrance → first room, never boss → exit).
        var candidates = new List<int>();
        for (int i = 1; i < bossIdx; i++)
        {
            candidates.Add(i);
        }

        Shuffle(ref rng, candidates);
        int nLocks = Math.Min(Range(ref rng, p.LocksMin, p.LocksMax), candidates.Count);
        List<int> lockAt = candidates.Take(nLocks).Order().ToList();
        var regionOf = new int[main.Count]; // region index of each main node
        for (int k = 0, r = 0; k < main.Count; k++)
        {
            regionOf[k] = r;
            if (r < lockAt.Count && lockAt[r] == k)
            {
                r++; // edge k → k+1 is lock r: the next node starts region r+1
            }
        }

        for (int r = 0; r < lockAt.Count; r++)
        {
            ushort lockId = (ushort)(r + 1);
            b.SetEdge(mainEdge[lockAt[r]], GraphEdgeKind.Lock, lockId);
            List<int> region = Enumerable.Range(0, main.Count).Where(k => regionOf[k] == r).ToList();
            int parent = main[region[rng.NextInt(region.Count)]];
            int len = Range(ref rng, 1, 2);
            for (int k = 0; k < len; k++)
            {
                int n = b.Add(k == len - 1 ? RoomRole.Guard : RoomRole.Corridor, parent);
                b.Link(parent, n, GraphEdgeKind.Open);
                parent = n;
            }

            b.SetKey(parent, lockId);
        }

        // Levels are fixed before loops: a loop joins two main nodes of the same level (its corridor is routed on one level).
        int levels = Range(ref rng, p.LevelsMin, p.LevelsMax);
        var levelOf = new int[main.Count];
        for (int k = 0; k < main.Count; k++)
        {
            levelOf[k] = Math.Min(levels - 1, k * levels / main.Count);
        }

        // 3. Loops.
        int nLoops = Range(ref rng, p.LoopsMin, p.LoopsMax);
        var usedPairs = new HashSet<(int, int)>();
        for (int l = 0; l < nLoops; l++)
        {
            bool done = rng.NextDouble() < 0.6 && TryAltRoute(ref rng, b, main, regionOf, levelOf, bossIdx, usedPairs);
            if (!done)
            {
                done = TryShortcut(ref rng, b, main, levelOf, bossIdx, usedPairs);
            }

            if (!done)
            {
                TryAltRoute(ref rng, b, main, regionOf, levelOf, bossIdx, usedPairs);
            }
        }

        // 4. Side rooms (leaves). Never off boss or exit.
        int nSide = Range(ref rng, p.SideMin, p.SideMax);
        for (int k = 0; k < nSide; k++)
        {
            List<int> parents = b.Ids.Where(id => b.RoleOf(id) is not (RoomRole.Boss or RoomRole.Exit)).ToList();
            int parent = parents[rng.NextInt(parents.Count)];
            int n = b.Add(SideRoles[rng.NextInt(SideRoles.Length)], parent);
            b.Link(parent, n, GraphEdgeKind.Open);
        }

        // 5. Secret room, off a leaf when there is one.
        if (rng.NextDouble() < p.SecretChance)
        {
            List<int> leaves = b.Ids.Where(id => b.Degree(id) == 1 && b.RoleOf(id) is not (RoomRole.Entrance or RoomRole.Exit)).ToList();
            List<int> pool = leaves.Count > 0 ? leaves : b.Ids.Where(id => b.RoleOf(id) is not (RoomRole.Boss or RoomRole.Exit)).ToList();
            int parent = pool[rng.NextInt(pool.Count)];
            int n = b.Add(RoomRole.Secret, parent);
            b.Link(parent, n, GraphEdgeKind.Secret);
        }

        // 6. Levels (drawn above): main nodes by segment, the others inherit from their parent.
        var mainLevel = new Dictionary<int, int>();
        for (int k = 0; k < main.Count; k++)
        {
            mainLevel[main[k]] = levelOf[k];
        }

        return b.Build(levels, mainLevel);
    }

    private static bool TryAltRoute(
        ref Rng rng,
        Builder b,
        List<int> main,
        int[] regionOf,
        int[] levelOf,
        int bossIdx,
        HashSet<(int, int)> used)
    {
        var pairs = new List<(int A, int B)>();
        for (int a = 0; a <= bossIdx; a++)
        {
            for (int c = a + 2; c <= bossIdx; c++)
            {
                if (regionOf[a] == regionOf[c] && levelOf[a] == levelOf[c] && !used.Contains((a, c)))
                {
                    pairs.Add((a, c));
                }
            }
        }

        if (pairs.Count == 0)
        {
            return false;
        }

        (int ia, int ic) = pairs[rng.NextInt(pairs.Count)];
        used.Add((ia, ic));
        int len = Range(ref rng, 1, 2);
        int prev = main[ia];
        for (int k = 0; k < len; k++)
        {
            int n = b.Add(RoomRole.Corridor, prev); // parent = the previous room of the route (tree edge)
            b.Link(prev, n, GraphEdgeKind.Open);
            prev = n;
        }

        b.Link(prev, main[ic], GraphEdgeKind.Open); // the loop-closing (non-tree) edge
        return true;
    }

    private static bool TryShortcut(ref Rng rng, Builder b, List<int> main, int[] levelOf, int bossIdx, HashSet<(int, int)> used)
    {
        var pairs = new List<(int A, int B)>();
        for (int a = 0; a <= bossIdx; a++)
        {
            for (int c = a + 2; c <= bossIdx; c++)
            {
                if (levelOf[a] == levelOf[c] && !used.Contains((a, c)))
                {
                    pairs.Add((a, c));
                }
            }
        }

        if (pairs.Count == 0)
        {
            return false;
        }

        (int ia, int ic) = pairs[rng.NextInt(pairs.Count)];
        used.Add((ia, ic));
        b.Link(main[ic], main[ia], GraphEdgeKind.OneWay); // from the later node back to the earlier one
        return true;
    }

    private static int Range(ref Rng rng, int min, int max) => min + rng.NextInt(max - min + 1);

    private static void Shuffle(ref Rng rng, List<int> list)
    {
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = rng.NextInt(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    private sealed class Builder
    {
        private readonly List<(RoomRole Role, int Parent, ushort Key)> _nodes = [];
        private readonly List<GraphEdge> _edges = [];

        public IEnumerable<int> Ids => Enumerable.Range(1, _nodes.Count);

        public int Add(RoomRole role, int parent)
        {
            _nodes.Add((role, parent, 0));
            return _nodes.Count;
        }

        public RoomRole RoleOf(int id) => _nodes[id - 1].Role;

        public int Degree(int id) => _edges.Count(e => e.A == id || e.B == id);

        public int Link(int a, int bNode, GraphEdgeKind kind)
        {
            _edges.Add(new GraphEdge(a, bNode, kind, 0, false));
            return _edges.Count - 1;
        }

        public void SetEdge(int index, GraphEdgeKind kind, ushort lockId) => _edges[index] = _edges[index] with { Kind = kind, LockId = lockId };

        public void SetKey(int id, ushort lockId) => _nodes[id - 1] = _nodes[id - 1] with { Key = lockId };

        public MissionGraph Build(int levels, Dictionary<int, int> mainLevel)
        {
            var level = new int[_nodes.Count + 1];
            for (int id = 1; id <= _nodes.Count; id++)
            {
                // Parents always have smaller ids, so they are resolved first.
                level[id] = mainLevel.TryGetValue(id, out int l) ? l : level[_nodes[id - 1].Parent];
            }

            int[] depth = Depths();
            int maxDepth = depth.Skip(1).DefaultIfEmpty(0).Max();
            var nodes = new List<GraphNode>(_nodes.Count);
            for (int id = 1; id <= _nodes.Count; id++)
            {
                (RoomRole role, int parent, ushort key) = _nodes[id - 1];
                int tier = 1 + depth[id] * 3 / (maxDepth + 1);
                nodes.Add(new GraphNode(id, role, level[id], depth[id], tier, key, parent));
            }

            var edges = _edges.Select(e => e with { Stair = level[e.A] != level[e.B] }).ToList();
            return new MissionGraph(nodes, edges, levels);
        }

        /// <summary>Progress depth: hops from the entrance, all edges passable, one-way edges respected.</summary>
        private int[] Depths()
        {
            var depth = new int[_nodes.Count + 1];
            Array.Fill(depth, -1);
            depth[1] = 0;
            var q = new Queue<int>();
            q.Enqueue(1);
            while (q.Count > 0)
            {
                int n = q.Dequeue();
                foreach (GraphEdge e in _edges)
                {
                    int next = e.A == n ? e.B : e.B == n && e.Kind != GraphEdgeKind.OneWay ? e.A : 0;
                    if (next != 0 && depth[next] < 0)
                    {
                        depth[next] = depth[n] + 1;
                        q.Enqueue(next);
                    }
                }
            }

            return depth;
        }
    }
}
