using System.Buffers.Binary;
using Mmorpg.Terra.Plan;

namespace Mmorpg.Terra.Bundle;

/// <summary>
/// <c>map/&lt;layer&gt;.bin</c> (README §4): a coarse raster for the 2D map and overlays. Little-endian; header then
/// <c>posts²</c> f32 values, row-major z outer, row 0 = north (D16).
/// </summary>
public static class MapRaster
{
    public const uint Magic = 0x504D_5254; // "TRMP"
    public const ushort Schema = 1;
    public const ushort TypeF32 = 1;
    public const int HeaderBytes = 32;

    public static byte[] Encode(CoarseGrid g)
    {
        int n = g.Posts * g.Posts;
        byte[] buf = new byte[HeaderBytes + n * 4];
        Span<byte> s = buf;
        BinaryPrimitives.WriteUInt32LittleEndian(s, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(s[4..], Schema);
        BinaryPrimitives.WriteUInt16LittleEndian(s[6..], TypeF32);
        BinaryPrimitives.WriteUInt32LittleEndian(s[8..], (uint)g.Posts);
        BinaryPrimitives.WriteDoubleLittleEndian(s[16..], g.CellM);
        BinaryPrimitives.WriteDoubleLittleEndian(s[24..], g.OriginM);
        for (int k = 0; k < n; k++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(s[(HeaderBytes + k * 4)..], (float)g.Values[k]);
        }

        return buf;
    }
}
