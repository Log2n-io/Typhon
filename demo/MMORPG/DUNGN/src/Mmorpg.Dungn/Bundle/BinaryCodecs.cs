using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Mmorpg.Dungn.Tiles;
using Mmorpg.Dungn.Walk;

namespace Mmorpg.Dungn.Bundle;

/// <summary>A dressing piece placed freely (README §4.2). Empty until M4.</summary>
public readonly record struct FreePiece(ushort Asset, byte Flags, byte Rot, float X, float Y, float Z, ushort Room);

/// <summary>
/// <c>tiles.bin</c> (README §4.2), little-endian.
/// Header 24 B: magic "DGTL", schema u16, flags u16, level count u16, asset count u16, grid piece count u32,
/// free piece count u32, total bytes u32. Then grid pieces (10 B), then free pieces (20 B).
/// </summary>
public static class TilesCodec
{
    public const ushort Schema = 1;
    public const int HeaderBytes = 24;
    public const int GridPieceBytes = 10;
    public const int FreePieceBytes = 20;
    private static ReadOnlySpan<byte> Magic => "DGTL"u8;

    public static byte[] Encode(int levelCount, int assetCount, IReadOnlyList<PlacedPiece> grid, IReadOnlyList<FreePiece> free)
    {
        int total = HeaderBytes + grid.Count * GridPieceBytes + free.Count * FreePieceBytes;
        var b = new byte[total];
        Span<byte> s = b;
        Magic.CopyTo(s);
        BinaryPrimitives.WriteUInt16LittleEndian(s[4..], Schema);
        BinaryPrimitives.WriteUInt16LittleEndian(s[6..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(s[8..], checked((ushort)levelCount));
        BinaryPrimitives.WriteUInt16LittleEndian(s[10..], checked((ushort)assetCount));
        BinaryPrimitives.WriteUInt32LittleEndian(s[12..], (uint)grid.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(s[16..], (uint)free.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(s[20..], (uint)total);
        int o = HeaderBytes;
        foreach (PlacedPiece p in grid)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(s[o..], p.Asset);
            s[o + 2] = (byte)p.Slot;
            s[o + 3] = p.Rot;
            BinaryPrimitives.WriteInt16LittleEndian(s[(o + 4)..], p.I);
            BinaryPrimitives.WriteInt16LittleEndian(s[(o + 6)..], p.J);
            s[o + 8] = unchecked((byte)p.Level);
            s[o + 9] = p.Flags;
            o += GridPieceBytes;
        }

        foreach (FreePiece f in free)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(s[o..], f.Asset);
            s[o + 2] = f.Flags;
            s[o + 3] = f.Rot;
            BinaryPrimitives.WriteSingleLittleEndian(s[(o + 4)..], f.X);
            BinaryPrimitives.WriteSingleLittleEndian(s[(o + 8)..], f.Y);
            BinaryPrimitives.WriteSingleLittleEndian(s[(o + 12)..], f.Z);
            BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 16)..], f.Room);
            BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 18)..], 0);
            o += FreePieceBytes;
        }

        return b;
    }

    public static (int LevelCount, int AssetCount, List<PlacedPiece> Grid, List<FreePiece> Free) Decode(ReadOnlySpan<byte> s)
    {
        if (s.Length < HeaderBytes || !s[..4].SequenceEqual(Magic))
        {
            throw new InvalidDataException("tiles.bin: bad magic");
        }

        ushort schema = BinaryPrimitives.ReadUInt16LittleEndian(s[4..]);
        if (schema != Schema)
        {
            throw new InvalidDataException($"tiles.bin schema {schema} unknown");
        }

        if (BinaryPrimitives.ReadUInt16LittleEndian(s[6..]) != 0)
        {
            throw new InvalidDataException("tiles.bin: unknown header flags");
        }

        int levels = BinaryPrimitives.ReadUInt16LittleEndian(s[8..]);
        int assets = BinaryPrimitives.ReadUInt16LittleEndian(s[10..]);
        uint gridCount = BinaryPrimitives.ReadUInt32LittleEndian(s[12..]);
        uint freeCount = BinaryPrimitives.ReadUInt32LittleEndian(s[16..]);
        uint total = BinaryPrimitives.ReadUInt32LittleEndian(s[20..]);
        // long arithmetic: a crafted count must not wrap the size check (0x1999999A × 10 wraps to 4 in int).
        long expected = HeaderBytes + (long)gridCount * GridPieceBytes + (long)freeCount * FreePieceBytes;
        if (total != s.Length || expected != s.Length)
        {
            throw new InvalidDataException("tiles.bin: size mismatch");
        }

        var grid = new List<PlacedPiece>((int)gridCount);
        int o = HeaderBytes;
        for (int k = 0; k < gridCount; k++, o += GridPieceBytes)
        {
            var p = new PlacedPiece(
                BinaryPrimitives.ReadUInt16LittleEndian(s[o..]),
                (PieceSlot)s[o + 2],
                s[o + 3],
                BinaryPrimitives.ReadInt16LittleEndian(s[(o + 4)..]),
                BinaryPrimitives.ReadInt16LittleEndian(s[(o + 6)..]),
                unchecked((sbyte)s[o + 8]),
                s[o + 9]);
            if (p.Asset >= assets || (byte)p.Slot > 3 || p.Rot > 3 || p.Level < 0 || p.Level >= levels)
            {
                throw new InvalidDataException($"tiles.bin: grid piece {k} out of range (asset {p.Asset}, slot {(byte)p.Slot}, rot {p.Rot}, level {p.Level})");
            }

            grid.Add(p);
        }

        var free = new List<FreePiece>((int)freeCount);
        for (int k = 0; k < freeCount; k++, o += FreePieceBytes)
        {
            var f = new FreePiece(
                BinaryPrimitives.ReadUInt16LittleEndian(s[o..]),
                s[o + 2],
                s[o + 3],
                BinaryPrimitives.ReadSingleLittleEndian(s[(o + 4)..]),
                BinaryPrimitives.ReadSingleLittleEndian(s[(o + 8)..]),
                BinaryPrimitives.ReadSingleLittleEndian(s[(o + 12)..]),
                BinaryPrimitives.ReadUInt16LittleEndian(s[(o + 16)..]));
            if (f.Asset >= assets || f.Rot > 3 || BinaryPrimitives.ReadUInt16LittleEndian(s[(o + 18)..]) != 0)
            {
                throw new InvalidDataException($"tiles.bin: free piece {k} out of range or non-zero padding");
            }

            free.Add(f);
        }

        return (levels, assets, grid, free);
    }
}

/// <summary>
/// <c>walk.bin</c> (README §4.3), little-endian.
/// Header 12 B: magic "DGWK", schema u16, level count u16, link count u16, resolution u16.
/// Per level: level i16, i0 i16, j0 i16, width u16, depth u16, then flags u8[w·d], heights i16[w·d], then the sparse
/// link list: count u32 + (cell index u32, link id u16) entries.
/// Links: id u16, kind u8, level a i8, level b i8, cell count u16, cells (level i8, x u16, z u16).
/// </summary>
public static class WalkCodec
{
    public const ushort Schema = 1;
    private static ReadOnlySpan<byte> Magic => "DGWK"u8;

    public static byte[] Encode(WalkGrid w)
    {
        if (!BitConverter.IsLittleEndian)
        {
            throw new PlatformNotSupportedException("walk.bin bulk encoding assumes a little-endian host");
        }

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms); // little-endian by specification
        bw.Write(Magic);
        bw.Write(Schema);
        bw.Write(checked((ushort)w.Levels.Count));
        bw.Write(checked((ushort)w.Links.Count));
        bw.Write((ushort)WalkGrid.Resolution);
        foreach (WalkLevel l in w.Levels)
        {
            bw.Write(checked((short)l.Level));
            bw.Write(checked((short)l.I0));
            bw.Write(checked((short)l.J0));
            bw.Write(checked((ushort)l.Width));
            bw.Write(checked((ushort)l.Depth));
            // Bulk: both payloads are little-endian in memory on every target (x64, arm64), checked below.
            bw.Write(MemoryMarshal.AsBytes(l.Flags.AsSpan()));
            bw.Write(MemoryMarshal.AsBytes(l.HeightMm.AsSpan()));

            bw.Write(0u); // sparse stair-cell → link list (M2)
        }

        foreach (WalkLink link in w.Links)
        {
            bw.Write(link.Id);
            bw.Write(link.Kind);
            bw.Write(checked((sbyte)link.LevelA));
            bw.Write(checked((sbyte)link.LevelB));
            bw.Write(checked((ushort)link.Cells.Count));
            foreach ((int level, int x, int z) in link.Cells)
            {
                bw.Write(checked((sbyte)level));
                bw.Write(checked((ushort)x));
                bw.Write(checked((ushort)z));
            }
        }

        bw.Flush();
        return ms.ToArray();
    }

    public static WalkGrid Decode(byte[] bytes)
    {
        try
        {
            return DecodeCore(bytes);
        }
        catch (EndOfStreamException e)
        {
            throw new InvalidDataException("walk.bin: truncated", e);
        }
    }

    private static WalkGrid DecodeCore(byte[] bytes)
    {
        if (!BitConverter.IsLittleEndian)
        {
            throw new PlatformNotSupportedException("walk.bin bulk decoding assumes a little-endian host");
        }

        using var br = new BinaryReader(new MemoryStream(bytes));
        if (!br.ReadBytes(4).AsSpan().SequenceEqual(Magic))
        {
            throw new InvalidDataException("walk.bin: bad magic");
        }

        ushort schema = br.ReadUInt16();
        if (schema != Schema)
        {
            throw new InvalidDataException($"walk.bin schema {schema} unknown");
        }

        int levelCount = br.ReadUInt16();
        int linkCount = br.ReadUInt16();
        int res = br.ReadUInt16();
        if (res != WalkGrid.Resolution)
        {
            throw new InvalidDataException($"walk.bin resolution {res} unsupported");
        }

        var levels = new List<WalkLevel>(levelCount);
        for (int k = 0; k < levelCount; k++)
        {
            int level = br.ReadInt16();
            int i0 = br.ReadInt16();
            int j0 = br.ReadInt16();
            int w = br.ReadUInt16();
            int d = br.ReadUInt16();
            long cells = (long)w * d;
            if (cells * 3 > bytes.Length - br.BaseStream.Position)
            {
                throw new InvalidDataException($"walk.bin: level {k} claims {w}×{d} cells, more than the file holds");
            }

            var l = new WalkLevel(level, i0, j0, w, d);
            if (br.Read(MemoryMarshal.AsBytes(l.Flags.AsSpan())) != cells || br.Read(MemoryMarshal.AsBytes(l.HeightMm.AsSpan())) != cells * 2)
            {
                throw new InvalidDataException("walk.bin: truncated level");
            }

            uint sparse = br.ReadUInt32();
            if (sparse != 0)
            {
                throw new InvalidDataException("walk.bin: stair link lists not supported before M2");
            }

            levels.Add(l);
        }

        var links = new List<WalkLink>(linkCount);
        for (int k = 0; k < linkCount; k++)
        {
            ushort id = br.ReadUInt16();
            byte kind = br.ReadByte();
            int a = br.ReadSByte();
            int b = br.ReadSByte();
            int n = br.ReadUInt16();
            var cells = new List<(int, int, int)>(n);
            for (int c = 0; c < n; c++)
            {
                cells.Add((br.ReadSByte(), br.ReadUInt16(), br.ReadUInt16()));
            }

            links.Add(new WalkLink(id, kind, a, b, cells));
        }

        if (br.BaseStream.Position != bytes.Length)
        {
            throw new InvalidDataException("walk.bin: trailing bytes");
        }

        return new WalkGrid { Levels = levels, Links = links };
    }
}
