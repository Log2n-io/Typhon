namespace Mmorpg.Motor;

/// <summary>
/// MOTOR's view of one terrain chunk (TERRA README §4.2 semantics, D7): posts (C + 1)², row-major z outer, world y; one bit per
/// cell for the diagonal (set ⇒ (1,0)-(0,1)) and the hole; optional water posts and wet bits. The arrays are referenced, not
/// copied: the caller must not mutate them while the chunk is loaded.
/// </summary>
public readonly struct TerrainChunkView
{
    public TerrainChunkView(float[] heights, byte[] diagonalBits, byte[] holeBits, float[] water, byte[] wetBits)
    {
        Heights = heights;
        DiagonalBits = diagonalBits;
        HoleBits = holeBits;
        Water = water;
        WetBits = wetBits;
    }

    public float[] Heights { get; }

    public byte[] DiagonalBits { get; }

    public byte[] HoleBits { get; }

    /// <summary>Water surface per post, world y; <see langword="null"/> when dry.</summary>
    public float[] Water { get; }

    /// <summary>Wet bit per cell; <see langword="null"/> when dry.</summary>
    public byte[] WetBits { get; }
}
