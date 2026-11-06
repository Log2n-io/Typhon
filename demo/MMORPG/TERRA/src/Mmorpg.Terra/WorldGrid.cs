using Mmorpg.Terra.Params;

namespace Mmorpg.Terra;

/// <summary>
/// The post/cell/chunk geometry of a world (README §2). Origin at the continent centre, East = +X, North = −Z (D16).
/// </summary>
/// <remarks>
/// Every position is <c>−size/2 + g · spacing</c> with <c>g</c> a global post index: exact in double because both terms are
/// binary-exact. Chunk-local x, z are <c>i · spacing</c>, also exact, so they are never stored.
/// </remarks>
public sealed class WorldGrid
{
    public WorldGrid(WorldParams p)
    {
        p.Validate();
        SizeM = p.SizeM;
        SpacingM = p.SpacingM;
        CellsPerChunk = p.CellsPerChunk;
        CellsPerSide = (int)(p.SizeM / p.SpacingM);
        ChunksPerSide = CellsPerSide / CellsPerChunk;
        OriginM = -p.SizeM / 2;
    }

    public double SizeM { get; }

    public double SpacingM { get; }

    public int CellsPerChunk { get; }

    /// <summary>Cells per world side; posts per side is one more.</summary>
    public int CellsPerSide { get; }

    public int ChunksPerSide { get; }

    /// <summary>World x (and z) of post 0.</summary>
    public double OriginM { get; }

    public int PostsPerChunkSide => CellsPerChunk + 1;

    public double ChunkSizeM => CellsPerChunk * SpacingM;

    /// <summary>World coordinate of global post index <paramref name="g"/>.</summary>
    public double PostCoord(int g) => OriginM + g * SpacingM;

    /// <summary>World x of chunk column <paramref name="cx"/>'s first post (and likewise z for a row).</summary>
    public double ChunkOriginCoord(int c) => PostCoord(c * CellsPerChunk);

    public bool ContainsChunk(int cx, int cz) => (uint)cx < (uint)ChunksPerSide && (uint)cz < (uint)ChunksPerSide;
}
