using Mmorpg.Dungn.Layout;

namespace Mmorpg.Dungn.Graph;

/// <summary>How a graph edge can be crossed (README §3.1).</summary>
public enum GraphEdgeKind : byte
{
    /// <summary>Both ways, always.</summary>
    Open = 0,

    /// <summary>Both ways once the key of <see cref="GraphEdge.LockId"/> is held (a gate).</summary>
    Lock = 1,

    /// <summary>Both ways, but hidden: the only way into a secret room.</summary>
    Secret = 2,

    /// <summary>From A to B only (a shortcut opened from the far side; B is earlier in the progress order).</summary>
    OneWay = 3,
}

/// <summary>A room-to-be. Ids are 1-based and become room ids at layout (M2).</summary>
public sealed record GraphNode(int Id, RoomRole Role, int Level, int Depth, int Tier, ushort KeyId, int Parent);

public sealed record GraphEdge(int A, int B, GraphEdgeKind Kind, ushort LockId, bool Stair);

/// <summary>Output of the graph stage: rooms, passages, locks and the node holding each key.</summary>
public sealed class MissionGraph
{
    public MissionGraph(IReadOnlyList<GraphNode> nodes, IReadOnlyList<GraphEdge> edges, int levels)
    {
        for (int k = 0; k < nodes.Count; k++)
        {
            if (nodes[k].Id != k + 1 || nodes[k].Parent < 0 || nodes[k].Parent >= nodes[k].Id)
            {
                throw new ArgumentException($"node at index {k}: id {nodes[k].Id}, parent {nodes[k].Parent}; ids must be dense and 1-based, parents earlier");
            }
        }

        foreach (GraphEdge e in edges)
        {
            if (e.A < 1 || e.A > nodes.Count || e.B < 1 || e.B > nodes.Count || e.A == e.B)
            {
                throw new ArgumentException($"edge {e.A}–{e.B} names no node or is a self-loop");
            }
        }

        Nodes = nodes;
        Edges = edges;
        Levels = levels;
    }

    public IReadOnlyList<GraphNode> Nodes { get; }

    public IReadOnlyList<GraphEdge> Edges { get; }

    public int Levels { get; }

    public GraphNode Node(int id) => Nodes[id - 1];

    public int LockCount => Edges.Count(e => e.Kind == GraphEdgeKind.Lock);

    /// <summary>Independent cycles of the undirected graph: E − V + 1 (alternative routes and shortcuts).</summary>
    public int LoopCount => Edges.Count - Nodes.Count + 1;
}

/// <summary>Grammar ranges per size preset (README §3.1). Data, not code: moves to CODEX later.</summary>
public sealed record GraphPreset(
    string Name,
    int MainMin,
    int MainMax,
    int LocksMin,
    int LocksMax,
    int LoopsMin,
    int LoopsMax,
    int SideMin,
    int SideMax,
    double SecretChance,
    int LevelsMin,
    int LevelsMax)
{
    public static readonly GraphPreset Small = new("small", 2, 3, 0, 1, 0, 1, 0, 1, 0.5, 1, 1);
    public static readonly GraphPreset Medium = new("medium", 5, 7, 1, 2, 1, 2, 2, 4, 1.0, 1, 2);
    public static readonly GraphPreset Large = new("large", 10, 14, 2, 4, 2, 4, 4, 8, 1.0, 2, 3);

    public static readonly GraphPreset[] All = [Small, Medium, Large];

    public static GraphPreset ByName(string name) =>
        Array.Find(All, p => p.Name == name) ?? throw new ArgumentException($"no graph preset '{name}'");
}
