using Mmorpg.Dungn.Grid;

namespace Mmorpg.Dungn.Layout;

/// <summary>
/// Loop-closing corridors (README §3.2): Dijkstra over free cells from every free cell next to room A to any free cell
/// next to room B, inside the two rooms' bounding box grown by <see cref="Margin"/>. A step costs 10, a bend 25 more,
/// so corridors stay straight. Ties break on a fixed direction order: the route is deterministic.
/// </summary>
public static class CorridorRouter
{
    public const int Margin = 12;
    private const int StepCost = 10;
    private const int BendCost = 25;

    public static List<(int I, int J)> Route(
        IReadOnlyList<(int I, int J)> a,
        IReadOnlyList<(int I, int J)> b,
        Func<(int I, int J), bool> free,
        out (int I, int J) startRoomCell,
        out Dir startSide,
        out (int I, int J) endRoomCell,
        out Dir endSide)
    {
        startRoomCell = default;
        startSide = Dir.S;
        endRoomCell = default;
        endSide = Dir.S;

        int i0 = Math.Min(a.Min(c => c.I), b.Min(c => c.I)) - Margin;
        int j0 = Math.Min(a.Min(c => c.J), b.Min(c => c.J)) - Margin;
        int i1 = Math.Max(a.Max(c => c.I), b.Max(c => c.I)) + Margin;
        int j1 = Math.Max(a.Max(c => c.J), b.Max(c => c.J)) + Margin;
        bool Inside((int I, int J) c) => c.I >= i0 && c.I <= i1 && c.J >= j0 && c.J <= j1;

        var bSet = new HashSet<(int I, int J)>(b);
        var dist = new Dictionary<((int I, int J) C, Dir D), int>();
        var prev = new Dictionary<((int I, int J) C, Dir D), ((int I, int J) C, Dir D)>();
        var origin = new Dictionary<((int I, int J) C, Dir D), ((int I, int J) Room, Dir Side)>();
        var queue = new PriorityQueue<((int I, int J) C, Dir D), (int Cost, int Order)>();
        int order = 0;

        foreach ((int I, int J) rc in a)
        {
            foreach (Dir d in Dirs.All)
            {
                (int di, int dj) = Dirs.Step(d);
                (int I, int J) n = (rc.I + di, rc.J + dj);
                if (!Inside(n) || !free(n))
                {
                    continue;
                }

                var s = (n, d);
                if (!dist.ContainsKey(s))
                {
                    dist[s] = StepCost;
                    origin[s] = (rc, d);
                    queue.Enqueue(s, (StepCost, order++));
                }
            }
        }

        while (queue.TryDequeue(out var s, out var pr))
        {
            if (pr.Cost != dist[s])
            {
                continue;
            }

            foreach (Dir d in Dirs.All)
            {
                (int di, int dj) = Dirs.Step(d);
                (int I, int J) n = (s.C.I + di, s.C.J + dj);
                if (bSet.Contains(n))
                {
                    // Goal: s.C is a corridor cell touching B on side d.
                    var path = new List<(int I, int J)>();
                    var cur = s;
                    while (true)
                    {
                        path.Add(cur.C);
                        if (!prev.TryGetValue(cur, out var p))
                        {
                            break;
                        }

                        cur = p;
                    }

                    path.Reverse();
                    (startRoomCell, startSide) = origin[cur];
                    endRoomCell = n;
                    endSide = Dirs.Opposite(d);
                    return path;
                }

                if (!Inside(n) || !free(n))
                {
                    continue;
                }

                var next = (n, d);
                int cost = pr.Cost + StepCost + (d == s.D ? 0 : BendCost);
                if (!dist.TryGetValue(next, out int old) || cost < old)
                {
                    dist[next] = cost;
                    prev[next] = s;
                    queue.Enqueue(next, (cost, order++));
                }
            }
        }

        return null;
    }
}
