using Mmorpg.Dungn.Checks;
using Mmorpg.Dungn.Layout;

namespace Mmorpg.Dungn.Graph;

/// <summary>
/// Key-collecting reachability (README §3.1), run on every generation. Codes (scope <c>graph</c>):
/// <list type="bullet">
/// <item><c>unreachable</c>: a node the player can never reach (starting at the entrance with no key).</item>
/// <item><c>secret-only</c>: a non-secret node reachable only through a secret edge.</item>
/// <item><c>key-after-lock</c>: a lock whose key cannot be reached while that lock is closed.</item>
/// <item><c>lock-without-key</c> (I = lock id) / <c>key-without-lock</c> / <c>duplicate-key</c>.</item>
/// <item><c>secret-exposed</c>: a secret room reachable without crossing a secret edge.</item>
/// <item><c>softlock</c>: a reachable node from which the goal cannot be reached starting with NO key (keys picked up
/// on the way). Conservative for backward shortcuts; catches a forward one-way into a region whose key is behind.</item>
/// <item><c>no-goal</c>: the graph has neither an exit nor a boss.</item>
/// </list>
/// </summary>
public static class GraphChecks
{
    public static List<CheckIssue> Validate(MissionGraph g)
    {
        var issues = new List<CheckIssue>();
        int n = g.Nodes.Count;
        var keyNode = new Dictionary<ushort, int>();
        foreach (GraphNode node in g.Nodes)
        {
            if (node.KeyId == 0)
            {
                continue;
            }

            if (!keyNode.TryAdd(node.KeyId, node.Id))
            {
                issues.Add(Issue("duplicate-key", node, $"key {node.KeyId} held by nodes {keyNode[node.KeyId]} and {node.Id}"));
            }
        }

        var locks = new List<ushort>();
        foreach (GraphEdge e in g.Edges)
        {
            if (e.Kind == GraphEdgeKind.Lock && !locks.Contains(e.LockId))
            {
                locks.Add(e.LockId);
            }
        }

        foreach (ushort l in locks)
        {
            if (!keyNode.ContainsKey(l))
            {
                issues.Add(new CheckIssue("lock-without-key", 0, l, 0, $"lock {l} has no key", "graph"));
            }
        }

        foreach ((ushort k, int node) in keyNode)
        {
            if (!locks.Contains(k))
            {
                issues.Add(Issue("key-without-lock", g.Node(node), $"key {k} opens nothing"));
            }
        }

        bool[] reached = Simulate(g, start: 1, closedLock: 0, secretOpen: true, allKeys: false);
        bool[] noSecret = Simulate(g, 1, closedLock: 0, secretOpen: false, allKeys: false);
        for (int id = 1; id <= n; id++)
        {
            GraphNode node = g.Node(id);
            if (!reached[id])
            {
                issues.Add(Issue("unreachable", node, $"{node.Role} {id} unreachable"));
            }
            else if (!noSecret[id] && node.Role != RoomRole.Secret)
            {
                issues.Add(Issue("secret-only", node, $"{node.Role} {id} is reachable only through a secret edge"));
            }
            else if (noSecret[id] && node.Role == RoomRole.Secret)
            {
                issues.Add(Issue("secret-exposed", node, $"secret {id} reachable without a secret edge"));
            }
        }

        foreach (ushort l in locks)
        {
            if (keyNode.TryGetValue(l, out int kn) && !Simulate(g, 1, closedLock: l, secretOpen: true, allKeys: false)[kn])
            {
                issues.Add(Issue("key-after-lock", g.Node(kn), $"key {l} at node {kn} is behind its own lock"));
            }
        }

        int goal = 0;
        foreach (GraphNode node in g.Nodes)
        {
            if (node.Role == RoomRole.Exit)
            {
                goal = node.Id;
                break;
            }

            if (node.Role == RoomRole.Boss && goal == 0)
            {
                goal = node.Id;
            }
        }

        if (goal == 0)
        {
            issues.Add(new CheckIssue("no-goal", 0, 0, 0, "graph has neither an exit nor a boss", "graph"));
            return issues;
        }

        for (int id = 1; id <= n; id++)
        {
            if (reached[id] && !Simulate(g, id, closedLock: 0, secretOpen: true, allKeys: false)[goal])
            {
                issues.Add(Issue("softlock", g.Node(id), $"goal {goal} unreachable from {g.Node(id).Role} {id} (keys picked up on the way)"));
            }
        }

        return issues;
    }

    private static CheckIssue Issue(string code, GraphNode node, string detail) => new(code, node.Level, node.Id, 0, detail, "graph");

    /// <summary>
    /// Fixed point: flood from <paramref name="start"/> through passable edges, picking up keys, until nothing changes.
    /// Open and secret edges (when open) go both ways, one-way edges A → B only, lock edges both ways with their key
    /// (never <paramref name="closedLock"/>).
    /// </summary>
    public static bool[] Simulate(MissionGraph g, int start, ushort closedLock, bool secretOpen, bool allKeys)
    {
        var reached = new bool[g.Nodes.Count + 1];
        var held = new HashSet<ushort>();
        reached[start] = true;
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int id = 1; id <= g.Nodes.Count; id++)
            {
                if (reached[id] && g.Node(id).KeyId != 0 && held.Add(g.Node(id).KeyId))
                {
                    changed = true;
                }
            }

            foreach (GraphEdge e in g.Edges)
            {
                bool passable = e.Kind switch
                {
                    GraphEdgeKind.Open or GraphEdgeKind.OneWay => true,
                    GraphEdgeKind.Secret => secretOpen,
                    GraphEdgeKind.Lock => e.LockId != closedLock && (allKeys || held.Contains(e.LockId)),
                    _ => false,
                };
                if (!passable)
                {
                    continue;
                }

                if (reached[e.A] && !reached[e.B])
                {
                    reached[e.B] = true;
                    changed = true;
                }

                if (e.Kind != GraphEdgeKind.OneWay && reached[e.B] && !reached[e.A])
                {
                    reached[e.A] = true;
                    changed = true;
                }
            }
        }

        return reached;
    }
}
