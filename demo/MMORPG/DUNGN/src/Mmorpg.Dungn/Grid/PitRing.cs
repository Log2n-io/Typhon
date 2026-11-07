namespace Mmorpg.Dungn.Grid;

/// <summary>How a floor cell meets a pit: not at all, or along one side (a pit edge).</summary>
public enum PitContact : byte
{
    None = 0,
    Edge = 1,
}

/// <summary>
/// The ring around a pit (layout <c>Pits</c> + the open stair's hole): which floor cells take pit-edge pieces and how they turn.
/// One rule for the placer and both walk grids, so they agree on where the floor is.
/// <list type="bullet">
/// <item>A pit-edge piece (ASSET catalogue 67) keeps its floor up to local z ≈ +0.6 m, its +z towards the pit at rotation 0;
/// beyond, the floor drops to the level below. The kept part is solid rock down to the level below (its floor colliders reach
/// −3.95 m), so one level down only the hole is open: the pit cells, the dropped strips, and the cells under plain floor.</item>
/// <item>A 2 × 2 pit's ring corners touch it diagonally only: plain floor (the hole's corners are notched). The cell in front
/// of an open stair (its landing) is a full floor.</item>
/// </list>
/// </summary>
public static class PitRing
{
    /// <summary>Width of the dropped strip of a pit-edge cell, metres from the pit side (4 m cell − (2 + 0.6) m kept).</summary>
    public const double LipM = 1.4;

    /// <summary>A hole of the pit: a pit cell, or an open stair's top cell.</summary>
    public static bool IsHole(LevelGrid g, int i, int j, ISet<(int L, int I, int J)> openTops) =>
        g.CellKindAt(i, j) == CellKind.Pit || openTops.Contains((g.Level, i, j));

    /// <summary>
    /// The contact of floor cell (i, j) with a pit, the piece rotation that turns its broken side towards it (0 faces S (+z),
    /// 1 E, 2 N, 3 W) and that side.
    /// </summary>
    public static (PitContact Contact, int Rot, Dir Side) Classify(LevelGrid g, int i, int j, ISet<(int L, int I, int J)> openTops,
        ISet<(int L, int I, int J)> landings)
    {
        if (g.CellKindAt(i, j) != CellKind.Floor || landings.Contains((g.Level, i, j)))
        {
            return (PitContact.None, 0, Dir.N);
        }

        foreach (Dir d in Dirs.All)
        {
            (int di, int dj) = Dirs.Step(d);
            if (IsHole(g, i + di, j + dj, openTops))
            {
                return (PitContact.Edge, d switch { Dir.S => 0, Dir.E => 1, Dir.N => 2, _ => 3 }, d);
            }
        }

        return (PitContact.None, 0, Dir.N);
    }

    /// <summary>
    /// One level down, under a pit-edge cell: whether the 0.5 m walk cell centred at (x, z) lies wholly in the dropped strip (the
    /// kept part above is solid rock, and a blocker occupies every walk cell it overlaps).
    /// </summary>
    public static bool UnderOpen(Dir side, double x, double z, double cellM = 4)
    {
        double fromPit = side switch { Dir.S => cellM - z, Dir.N => z, Dir.E => cellM - x, _ => x };
        return fromPit + 0.25 < LipM - 0.01;
    }

    /// <summary>Whether cell-local (x, z) ∈ [0, 4]² of a pit-edge cell (x east, z south) is on its kept floor.</summary>
    public static bool OnFloor(Dir side, double x, double z, double cellM = 4)
    {
        double fromPit = side switch { Dir.S => cellM - z, Dir.N => z, Dir.E => cellM - x, _ => x };
        return fromPit > LipM;
    }
}
