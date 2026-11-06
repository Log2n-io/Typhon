using Mmorpg.Dungn.Core;

namespace Mmorpg.Dungn.Layout;

/// <summary>A picked room shape: cells and free-standing pillar vertices, relative to (0, 0), already rotated.</summary>
public sealed record RoomShape(string Kind, List<(int I, int J)> Cells, List<(int I, int J)> Pillars);

/// <summary>
/// Room shapes as polyominoes of 4 m cells (README §3.2): per role a size range and weights over five kinds —
/// rectangle, L, T, cross, and pillared hall (a rectangle ≥ 5 × 5 with free-standing pillars on interior vertices two
/// cells in from the walls). Sizes and weights are data (CODEX later).
/// </summary>
public static class RoomTemplates
{
    public static readonly string[] Kinds = ["rect", "l", "t", "cross", "hall"];

    private sealed record Spec(int WMin, int WMax, int DMin, int DMax, double Rect, double L, double T, double Cross, double Hall);

    private static readonly Dictionary<RoomRole, Spec> Specs = new()
    {
        [RoomRole.Entrance] = new(3, 3, 3, 4, 1, 0, 0, 0, 0),
        [RoomRole.Corridor] = new(1, 1, 2, 4, 1, 0, 0, 0, 0),
        [RoomRole.Guard] = new(3, 5, 3, 5, 0.40, 0.25, 0.20, 0.10, 0.05),
        [RoomRole.Storage] = new(2, 3, 2, 3, 1, 0, 0, 0, 0),
        [RoomRole.Quarters] = new(3, 4, 3, 5, 0.50, 0.30, 0.20, 0, 0),
        [RoomRole.Library] = new(3, 4, 4, 5, 0.60, 0.20, 0.20, 0, 0),
        [RoomRole.Treasure] = new(2, 3, 2, 3, 1, 0, 0, 0, 0),
        [RoomRole.Shrine] = new(3, 5, 3, 5, 0.30, 0, 0, 0.50, 0.20),
        [RoomRole.Boss] = new(5, 6, 5, 6, 0.30, 0, 0, 0.20, 0.50),
        [RoomRole.Exit] = new(2, 2, 2, 2, 1, 0, 0, 0, 0),
        [RoomRole.Secret] = new(2, 2, 2, 2, 1, 0, 0, 0, 0),
    };

    public static RoomShape Pick(ref Rng rng, RoomRole role)
    {
        Spec s = Specs.TryGetValue(role, out Spec spec) ? spec : Specs[RoomRole.Guard];
        int w = s.WMin + rng.NextInt(s.WMax - s.WMin + 1);
        int d = s.DMin + rng.NextInt(s.DMax - s.DMin + 1);
        double total = s.Rect + s.L + s.T + s.Cross + s.Hall;
        double x = rng.NextDouble() * total;
        string kind = (x -= s.Rect) < 0 ? "rect" : (x -= s.L) < 0 ? "l" : (x -= s.T) < 0 ? "t" : (x -= s.Cross) < 0 ? "cross" : "hall";

        // A kind the size cannot carry falls back to a rectangle (same draws either way).
        if ((kind is "l" or "t" or "cross" && (w < 3 || d < 3)) || (kind == "hall" && (w < 5 || d < 5)))
        {
            kind = "rect";
        }

        var cells = new List<(int I, int J)>(w * d);
        var pillars = new List<(int I, int J)>();
        for (int j = 0; j < d; j++)
        {
            for (int i = 0; i < w; i++)
            {
                if (Keep(kind, w, d, i, j))
                {
                    cells.Add((i, j));
                }
            }
        }

        if (kind == "hall")
        {
            // Colonnade: interior vertices two cells in from each wall (4 pillars on 5 × 5 / 6 × 6).
            foreach (int vi in new[] { 2, w - 2 })
            {
                foreach (int vj in new[] { 2, d - 2 })
                {
                    if (!pillars.Contains((vi, vj)))
                    {
                        pillars.Add((vi, vj));
                    }
                }
            }
        }

        (List<(int I, int J)> rc, List<(int I, int J)> rp) = Rotate(cells, pillars, rng.NextInt(4));
        return new RoomShape(kind, rc, rp);
    }

    private static bool Keep(string kind, int w, int d, int i, int j)
    {
        int bandW0 = w / 3;
        int bandW1 = w - w / 3;
        int bandD0 = d / 3;
        int bandD1 = d - d / 3;
        return kind switch
        {
            "l" => !(i >= w - w / 2 && j < d / 2), // north-east block removed
            "t" => j < Math.Max(1, d / 3) || (i >= bandW0 && i < bandW1), // bar along the north, stem down the middle
            "cross" => (i >= bandW0 && i < bandW1) || (j >= bandD0 && j < bandD1),
            _ => true,
        };
    }

    /// <summary>
    /// Quarter turns (+Z → +X per turn) of cells and vertices together, in doubled coordinates (cell centre = 2i + 1,
    /// vertex = 2v) so both stay consistent, then re-anchored so the minimum cell is (0, 0).
    /// </summary>
    public static (List<(int I, int J)> Cells, List<(int I, int J)> Vertices) Rotate(List<(int I, int J)> cells, List<(int I, int J)> vertices, int quarterTurns)
    {
        int q = quarterTurns & 3;
        (int X, int Z) Turn(int x, int z) => q switch
        {
            0 => (x, z),
            1 => (-z, x),
            2 => (-x, -z),
            _ => (z, -x),
        };

        var rc = new List<(int X, int Z)>(cells.Count);
        foreach ((int i, int j) in cells)
        {
            rc.Add(Turn(2 * i + 1, 2 * j + 1));
        }

        var rv = new List<(int X, int Z)>(vertices.Count);
        foreach ((int i, int j) in vertices)
        {
            rv.Add(Turn(2 * i, 2 * j));
        }

        int minX = int.MaxValue;
        int minZ = int.MaxValue;
        foreach ((int x, int z) in rc)
        {
            minX = Math.Min(minX, x - 1);
            minZ = Math.Min(minZ, z - 1);
        }

        var outCells = new List<(int I, int J)>(rc.Count);
        foreach ((int x, int z) in rc)
        {
            outCells.Add(((x - 1 - minX) / 2, (z - 1 - minZ) / 2));
        }

        var outVertices = new List<(int I, int J)>(rv.Count);
        foreach ((int x, int z) in rv)
        {
            outVertices.Add(((x - minX) / 2, (z - minZ) / 2));
        }

        return (outCells, outVertices);
    }
}
