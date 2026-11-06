namespace Mmorpg.Dungn.Grid;

/// <summary>
/// Grid directions in the dungeon frame (README §4.1, D16): i → +X (East), j → +Z (South, since North = −Z).
/// Numbered so that one quarter turn about +Y (glTF/right-handed yaw, +Z → +X) is <c>+1</c>: S → E → N → W.
/// </summary>
public enum Dir : byte
{
    S = 0, // +Z
    E = 1, // +X
    N = 2, // −Z
    W = 3, // −X
}

public static class Dirs
{
    public static readonly Dir[] All = [Dir.S, Dir.E, Dir.N, Dir.W];

    /// <summary>Direction after <paramref name="quarterTurns"/> yaw steps about +Y (q·90°, +Z → +X for q = 1).</summary>
    public static Dir Rotate(Dir d, int quarterTurns) => (Dir)(((int)d + quarterTurns) & 3);

    public static Dir Opposite(Dir d) => Rotate(d, 2);

    public static (int Di, int Dj) Step(Dir d) => d switch
    {
        Dir.S => (0, 1),
        Dir.E => (1, 0),
        Dir.N => (0, -1),
        _ => (-1, 0),
    };

    public static byte Bit(Dir d) => (byte)(1 << (int)d);

    public static byte RotateMask(byte mask, int quarterTurns)
    {
        byte r = 0;
        foreach (Dir d in All)
        {
            if ((mask & Bit(d)) != 0)
            {
                r |= Bit(Rotate(d, quarterTurns));
            }
        }

        return r;
    }

    public static int Count(byte mask) => System.Numerics.BitOperations.PopCount(mask);

    /// <summary>Two opposite arms (S+N or E+W): a straight run, which needs no joint piece (README §2.1 rule 4).</summary>
    public static bool IsStraight(byte mask) => mask == (Bit(Dir.S) | Bit(Dir.N)) || mask == (Bit(Dir.E) | Bit(Dir.W));
}
