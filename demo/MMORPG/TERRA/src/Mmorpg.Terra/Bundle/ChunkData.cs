using System;

namespace Mmorpg.Terra.Bundle;

/// <summary>One prop instance, chunk-local (README §4.2). 20 bytes on disk.</summary>
public readonly record struct PropInstance(ushort Asset, byte KeepRank, byte Flags, float X, float Y, float Z, ushort Yaw, ushort Scale);

/// <summary>
/// The decoded content of one chunk file. Arrays are row-major, z outer. Heights and water are <b>world</b> y (origin.y = 0).
/// </summary>
public sealed class ChunkData
{
    public ChunkData(int cx, int cz, double originX, double originZ, double spacingM, int cellsPerChunk)
    {
        Cx = cx;
        Cz = cz;
        OriginX = originX;
        OriginZ = originZ;
        SpacingM = spacingM;
        CellsPerChunk = cellsPerChunk;
        int posts = (cellsPerChunk + 1) * (cellsPerChunk + 1);
        int cells = cellsPerChunk * cellsPerChunk;
        Heights = new float[posts];
        DiagonalBits = new byte[BitBytes(cells)];
        HoleBits = new byte[BitBytes(cells)];
        Surface = new byte[cells];
        Ground = new ushort[posts];
        Ao = new byte[posts];
        Horizon = new byte[posts * 8];
    }

    public int Cx { get; }

    public int Cz { get; }

    public double OriginX { get; }

    /// <summary>Always 0: y is stored as world height so neighbours' border bytes agree (README §4.2 note).</summary>
    public double OriginY => 0;

    public double OriginZ { get; }

    public double SpacingM { get; }

    public int CellsPerChunk { get; }

    public int PostsPerSide => CellsPerChunk + 1;

    public float[] Heights { get; }

    /// <summary>Bit set ⇒ the cell's diagonal joins posts (1,0)-(0,1); clear ⇒ (0,0)-(1,1).</summary>
    public byte[] DiagonalBits { get; }

    public byte[] HoleBits { get; }

    public byte[] Surface { get; }

    /// <summary>
    /// Ground colour per post, RGB565 (schema 2): the surfaces of the cells around the post blended by a radial kernel, so the
    /// ground is a continuous field (no cell-aligned blocks); facets take the mean of their three posts. Border posts are
    /// computed from global cells, so neighbours store the same value.
    /// </summary>
    public ushort[] Ground { get; }

    /// <summary>
    /// Ambient occlusion per post (schema 3), 0..255 = 0..1 of open sky: terrain occlusion from the horizon angles below,
    /// times contact darkening under props and buildings. Border posts are computed from global data: neighbours agree.
    /// </summary>
    public byte[] Ao { get; }

    /// <summary>
    /// Horizon per post and direction (schema 3): 8 bytes per post, direction d at d × 45° from +z towards +x, the sine of
    /// the highest terrain elevation angle seen within 96 m, 0..255 = 0..1. The shader compares the sun's elevation with the
    /// horizon in the sun's direction: soft terrain shadows at any sun angle, without shadow maps.
    /// </summary>
    public byte[] Horizon { get; }

    /// <summary>Water surface per post, world y; <see langword="null"/> when the chunk is dry.</summary>
    public float[] Water { get; set; }

    /// <summary>Wet bit per cell; <see langword="null"/> exactly when <see cref="Water"/> is.</summary>
    public byte[] WetBits { get; set; }

    public ushort[] Assets { get; set; } = [];

    public PropInstance[] Instances { get; set; } = [];

    public static int BitBytes(int bits) => (bits + 7) >> 3;

    public static bool GetBit(ReadOnlySpan<byte> bits, int i) => (bits[i >> 3] & (1 << (i & 7))) != 0;

    public static void SetBit(Span<byte> bits, int i, bool v)
    {
        if (v)
        {
            bits[i >> 3] |= (byte)(1 << (i & 7));
        }
        else
        {
            bits[i >> 3] &= (byte)~(1 << (i & 7));
        }
    }
}
