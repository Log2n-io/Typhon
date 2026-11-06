using Mmorpg.Dungn.Checks;
using Mmorpg.Dungn.Graph;
using Mmorpg.Dungn.Layout;
using NUnit.Framework;

namespace Mmorpg.Dungn.Tests;

public class GraphTests
{
    private const int Seeds = 1000;
    private const int T1Seeds = 200;

    private static IEnumerable<GraphPreset> Presets() => GraphPreset.All;

    /// <summary>M1 acceptance (T2): 1 000 seeds × each preset pass every graph check, counts inside the preset's ranges.</summary>
    [TestCaseSource(nameof(Presets))]
    [Category("Slow")]
    public void ThousandSeeds_PassReachability_AndStayInRange(GraphPreset p) => SeedsPassAndStayInRange(p, Seeds);

    /// <summary>T1 slice of the same.</summary>
    [TestCaseSource(nameof(Presets))]
    public void SeedsSlice_PassReachability_AndStayInRange(GraphPreset p) => SeedsPassAndStayInRange(p, T1Seeds);

    private static void SeedsPassAndStayInRange(GraphPreset p, int seeds)
    {
        for (ulong seed = 1; seed <= (ulong)seeds; seed++)
        {
            MissionGraph g = GraphGenerator.Generate(seed, p);
            List<CheckIssue> issues = GraphChecks.Validate(g);
            Assert.That(issues, Is.Empty, $"{p.Name} seed {seed}: {string.Join("; ", issues.Select(i => i.Detail))}");
            Assert.That(g.LockCount, Is.InRange(p.LocksMin, p.LocksMax), $"{p.Name} seed {seed} locks");
            Assert.That(g.LoopCount, Is.InRange(p.LoopsMin, p.LoopsMax), $"{p.Name} seed {seed} loops");
            Assert.That(g.Nodes.Max(n => n.Level) + 1, Is.InRange(p.LevelsMin, p.LevelsMax), $"{p.Name} seed {seed} levels");
            Assert.That(g.Nodes.Count, Is.GreaterThanOrEqualTo(p.MainMin + 3), $"{p.Name} seed {seed} rooms");
        }
    }

    [Test]
    public void Small_ReachesItsFiveRoomMinimum_Large_IsMultiLevel()
    {
        int minSmall = Enumerable.Range(1, 200).Min(s => GraphGenerator.Generate((ulong)s, GraphPreset.Small).Nodes.Count);
        Assert.That(minSmall, Is.GreaterThanOrEqualTo(5), "never below the 5-room floor");
        Assert.That(minSmall, Is.EqualTo(5), "and the floor is actually produced in 200 seeds (else the preset drifted)");
        Assert.That(Enumerable.Range(1, 200).All(s => GraphGenerator.Generate((ulong)s, GraphPreset.Large).Levels >= 2));
    }

    [Test]
    public void SameSeed_SameGraph_OtherSeed_OtherGraph()
    {
        MissionGraph a = GraphGenerator.Generate(99, GraphPreset.Large);
        MissionGraph b = GraphGenerator.Generate(99, GraphPreset.Large);
        Assert.That(a.Nodes, Is.EqualTo(b.Nodes));
        Assert.That(a.Edges, Is.EqualTo(b.Edges));
        MissionGraph c = GraphGenerator.Generate(100, GraphPreset.Large);
        Assert.That(c.Edges.SequenceEqual(a.Edges) && c.Nodes.SequenceEqual(a.Nodes), Is.False);
    }

    [Test]
    public void StairEdges_AreExactlyTheEdgesBetweenLevels()
    {
        for (ulong seed = 1; seed <= 100; seed++)
        {
            MissionGraph g = GraphGenerator.Generate(seed, GraphPreset.Large);
            foreach (GraphEdge e in g.Edges)
            {
                Assert.That(e.Stair, Is.EqualTo(g.Node(e.A).Level != g.Node(e.B).Level));
            }
        }
    }

    [Test]
    public void Tier_IsMonotoneInDepth_EntranceIsTierOne()
    {
        for (ulong seed = 1; seed <= 100; seed++)
        {
            MissionGraph g = GraphGenerator.Generate(seed, GraphPreset.Large);
            Assert.That(g.Node(1).Tier, Is.EqualTo(1));
            foreach (GraphNode a in g.Nodes)
            {
                foreach (GraphNode b in g.Nodes)
                {
                    if (a.Depth <= b.Depth)
                    {
                        Assert.That(a.Tier, Is.LessThanOrEqualTo(b.Tier), $"seed {seed}: {a.Id} (d{a.Depth}) vs {b.Id} (d{b.Depth})");
                    }
                }
            }
        }
    }

    [Test]
    public void FixedGraph_Passes()
    {
        Assert.That(GraphChecks.Validate(FixedLayouts.ThreeRoomsGraph()), Is.Empty);
    }

    // The checks are not vacuous: each code fires on a graph built to violate it.

    private static MissionGraph Make(GraphNode[] nodes, GraphEdge[] edges) => new(nodes, edges, 1);

    private static GraphNode N(int id, RoomRole role, ushort key = 0) => new(id, role, 0, 0, 1, key, 0);

    private static GraphEdge E(int a, int b, GraphEdgeKind k = GraphEdgeKind.Open, ushort l = 0) => new(a, b, k, l, false);

    private static IEnumerable<string> Codes(MissionGraph g) => GraphChecks.Validate(g).Select(i => i.Code);

    [Test]
    public void KeyBehindItsOwnLock_IsReported()
    {
        MissionGraph g = Make(
            [N(1, RoomRole.Entrance), N(2, RoomRole.Guard, key: 1), N(3, RoomRole.Exit)],
            [E(1, 2, GraphEdgeKind.Lock, 1), E(2, 3)]);
        Assert.That(Codes(g), Has.Member("key-after-lock"));
        Assert.That(Codes(g), Has.Member("unreachable"));
    }

    [Test]
    public void LockWithoutKey_AndKeyWithoutLock_AreReported()
    {
        MissionGraph g = Make(
            [N(1, RoomRole.Entrance, key: 2), N(2, RoomRole.Exit)],
            [E(1, 2, GraphEdgeKind.Lock, 1)]);
        Assert.That(Codes(g), Is.SupersetOf(new[] { "lock-without-key", "key-without-lock", "unreachable" }));
    }

    [Test]
    public void SecretReachableByAnOpenEdge_IsReported()
    {
        MissionGraph g = Make(
            [N(1, RoomRole.Entrance), N(2, RoomRole.Secret), N(3, RoomRole.Exit)],
            [E(1, 2, GraphEdgeKind.Open), E(1, 3)]);
        Assert.That(Codes(g), Has.Member("secret-exposed"));
    }

    [Test]
    public void OneWayIntoADeadEnd_IsASoftlock()
    {
        MissionGraph g = Make(
            [N(1, RoomRole.Entrance), N(2, RoomRole.Storage), N(3, RoomRole.Exit)],
            [E(1, 2, GraphEdgeKind.OneWay), E(1, 3)]);
        Assert.That(Codes(g), Has.Member("softlock"));
    }
}
