using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;

namespace Mmorpg.Terra.Bundle;

/// <summary>
/// Chunk file encoder/decoder, format of README §4.2. Little-endian; sections follow the header in table order and their
/// sizes derive from C, flags and counts.
/// </summary>
public static class ChunkCodec
{
    public const uint Magic = 0x4843_5254; // "TRCH" little-endian
    public const ushort Schema = 3; // 2: per-post ground colour (RGB565) after the surface bytes; 3: AO + 8 horizon bytes per post after it
    public const int HeaderBytes = 64;
    public const int InstanceBytes = 20;

    /// <summary>Instance scale fixed point: stored u16 = scale × 4096 (0 .. 16).</summary>
    public const double ScaleOne = 4096;
    private const ushort FlagWater = 1;

    public static int EncodedSize(ChunkData c)
    {
        int posts = c.PostsPerSide * c.PostsPerSide;
        int cells = c.CellsPerChunk * c.CellsPerChunk;
        int bits = ChunkData.BitBytes(cells);
        int size = HeaderBytes + posts * 4 + bits * 2 + cells + posts * 2 + posts * 9;
        if (c.Water != null)
        {
            size += posts * 4 + bits;
        }

        size = Align4(size + c.Assets.Length * 2);
        size += c.Instances.Length * InstanceBytes;
        return size;
    }

    public static byte[] Encode(ChunkData c)
    {
        if (!BitConverter.IsLittleEndian)
        {
            throw new PlatformNotSupportedException("chunk codec assumes a little-endian host");
        }

        if (c.Water is null != c.WetBits is null)
        {
            throw new InvalidDataException("water posts and wet bits must be present together");
        }

        int size = EncodedSize(c);
        byte[] buf = new byte[size];
        Span<byte> s = buf;
        BinaryPrimitives.WriteUInt32LittleEndian(s, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(s[4..], Schema);
        BinaryPrimitives.WriteUInt16LittleEndian(s[6..], c.Water != null ? FlagWater : (ushort)0);
        BinaryPrimitives.WriteInt32LittleEndian(s[8..], c.Cx);
        BinaryPrimitives.WriteInt32LittleEndian(s[12..], c.Cz);
        BinaryPrimitives.WriteDoubleLittleEndian(s[16..], c.OriginX);
        BinaryPrimitives.WriteDoubleLittleEndian(s[24..], c.OriginY);
        BinaryPrimitives.WriteDoubleLittleEndian(s[32..], c.OriginZ);
        BinaryPrimitives.WriteDoubleLittleEndian(s[40..], c.SpacingM);
        BinaryPrimitives.WriteUInt16LittleEndian(s[48..], checked((ushort)c.CellsPerChunk));
        BinaryPrimitives.WriteUInt16LittleEndian(s[50..], checked((ushort)c.Assets.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(s[52..], checked((uint)c.Instances.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(s[56..], checked((uint)size));

        int o = HeaderBytes;
        o = Put(s, o, MemoryMarshal.AsBytes(c.Heights.AsSpan()));
        o = Put(s, o, c.DiagonalBits);
        o = Put(s, o, c.HoleBits);
        o = Put(s, o, c.Surface);
        o = Put(s, o, MemoryMarshal.AsBytes(c.Ground.AsSpan()));
        o = Put(s, o, c.Ao);
        o = Put(s, o, c.Horizon);
        if (c.Water != null)
        {
            o = Put(s, o, MemoryMarshal.AsBytes(c.Water.AsSpan()));
            o = Put(s, o, c.WetBits);
        }

        o = Put(s, o, MemoryMarshal.AsBytes(c.Assets.AsSpan()));
        o = Align4(o);
        foreach (PropInstance i in c.Instances)
        {
            Span<byte> d = s.Slice(o, InstanceBytes);
            BinaryPrimitives.WriteUInt16LittleEndian(d, i.Asset);
            d[2] = i.KeepRank;
            d[3] = i.Flags;
            BinaryPrimitives.WriteSingleLittleEndian(d[4..], i.X);
            BinaryPrimitives.WriteSingleLittleEndian(d[8..], i.Y);
            BinaryPrimitives.WriteSingleLittleEndian(d[12..], i.Z);
            BinaryPrimitives.WriteUInt16LittleEndian(d[16..], i.Yaw);
            BinaryPrimitives.WriteUInt16LittleEndian(d[18..], i.Scale);
            o += InstanceBytes;
        }

        if (o != size)
        {
            throw new InvalidOperationException($"chunk encoder wrote {o} bytes, expected {size}");
        }

        return buf;
    }

    public static ChunkData Decode(ReadOnlySpan<byte> s)
    {
        if (s.Length < HeaderBytes || BinaryPrimitives.ReadUInt32LittleEndian(s) != Magic)
        {
            throw new InvalidDataException("not a TERRA chunk (bad magic)");
        }

        ushort schema = BinaryPrimitives.ReadUInt16LittleEndian(s[4..]);
        if (schema != Schema)
        {
            throw new InvalidDataException($"chunk schema {schema} is unknown (this reader knows {Schema})");
        }

        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(s[6..]);
        int cx = BinaryPrimitives.ReadInt32LittleEndian(s[8..]);
        int cz = BinaryPrimitives.ReadInt32LittleEndian(s[12..]);
        double ox = BinaryPrimitives.ReadDoubleLittleEndian(s[16..]);
        double oy = BinaryPrimitives.ReadDoubleLittleEndian(s[24..]);
        double oz = BinaryPrimitives.ReadDoubleLittleEndian(s[32..]);
        double spacing = BinaryPrimitives.ReadDoubleLittleEndian(s[40..]);
        int cells = BinaryPrimitives.ReadUInt16LittleEndian(s[48..]);
        int assetCount = BinaryPrimitives.ReadUInt16LittleEndian(s[50..]);
        int instanceCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(s[52..]));
        uint total = BinaryPrimitives.ReadUInt32LittleEndian(s[56..]);
        if (total != s.Length)
        {
            throw new InvalidDataException($"chunk declares {total} bytes, buffer holds {s.Length}");
        }

        // Validate everything the header implies BEFORE allocating from it (review B9): a corrupt count must fail as
        // InvalidDataException, not as an out-of-range slice or a huge allocation.
        if (oy != 0)
        {
            throw new InvalidDataException($"chunk origin.y = {oy}: heights are world y, origin.y must be 0 (README §4.2)");
        }

        if (cells < 1 || cells > 4096 || (cells & (cells - 1)) != 0 || !(spacing > 0))
        {
            throw new InvalidDataException($"chunk header: cells = {cells}, spacing = {spacing} are not a valid grid");
        }

        long posts = (long)(cells + 1) * (cells + 1);
        long cellCount = (long)cells * cells;
        long bitBytes = (cellCount + 7) >> 3;
        long expected = HeaderBytes + posts * 4 + bitBytes * 2 + cellCount + posts * 2 + posts * 9;
        if ((flags & FlagWater) != 0)
        {
            expected += posts * 4 + bitBytes;
        }

        expected = (expected + assetCount * 2L + 3) & ~3L;
        expected += (long)instanceCount * InstanceBytes;
        if (expected != s.Length)
        {
            throw new InvalidDataException($"chunk header implies {expected} bytes, buffer holds {s.Length}");
        }

        var c = new ChunkData(cx, cz, ox, oz, spacing, cells);
        int o = HeaderBytes;
        o = Get(s, o, MemoryMarshal.AsBytes(c.Heights.AsSpan()));
        o = Get(s, o, c.DiagonalBits);
        o = Get(s, o, c.HoleBits);
        o = Get(s, o, c.Surface);
        o = Get(s, o, MemoryMarshal.AsBytes(c.Ground.AsSpan()));
        o = Get(s, o, c.Ao);
        o = Get(s, o, c.Horizon);
        if ((flags & FlagWater) != 0)
        {
            c.Water = new float[c.Heights.Length];
            c.WetBits = new byte[c.DiagonalBits.Length];
            o = Get(s, o, MemoryMarshal.AsBytes(c.Water.AsSpan()));
            o = Get(s, o, c.WetBits);
        }

        c.Assets = new ushort[assetCount];
        o = Get(s, o, MemoryMarshal.AsBytes(c.Assets.AsSpan()));
        o = Align4(o);
        var inst = new PropInstance[instanceCount];
        for (int k = 0; k < instanceCount; k++, o += InstanceBytes)
        {
            ReadOnlySpan<byte> d = s.Slice(o, InstanceBytes);
            inst[k] = new PropInstance(
                BinaryPrimitives.ReadUInt16LittleEndian(d),
                d[2],
                d[3],
                BinaryPrimitives.ReadSingleLittleEndian(d[4..]),
                BinaryPrimitives.ReadSingleLittleEndian(d[8..]),
                BinaryPrimitives.ReadSingleLittleEndian(d[12..]),
                BinaryPrimitives.ReadUInt16LittleEndian(d[16..]),
                BinaryPrimitives.ReadUInt16LittleEndian(d[18..]));
        }

        c.Instances = inst;
        if (o != s.Length)
        {
            throw new InvalidDataException($"chunk decoder consumed {o} of {s.Length} bytes");
        }

        return c;
    }

    private static int Align4(int v) => (v + 3) & ~3;

    private static int Put(Span<byte> dst, int o, ReadOnlySpan<byte> src)
    {
        src.CopyTo(dst[o..]);
        return o + src.Length;
    }

    private static int Get(ReadOnlySpan<byte> src, int o, Span<byte> dst)
    {
        src.Slice(o, dst.Length).CopyTo(dst);
        return o + dst.Length;
    }
}
