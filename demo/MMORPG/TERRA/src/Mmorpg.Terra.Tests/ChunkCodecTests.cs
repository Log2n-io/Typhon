using Mmorpg.Terra.Bundle;
using NUnit.Framework;

namespace Mmorpg.Terra.Tests;

public class ChunkCodecTests
{
    [Test]
    public void RoundTrip_PreservesEverySection()
    {
        // Asymmetric, non-default values in every field so a swapped or shifted section cannot pass.
        var c = new ChunkData(3, 7, -1024.0, 512.0, 4.0, 8);
        for (int k = 0; k < c.Heights.Length; k++)
        {
            c.Heights[k] = k * 0.37f - 5f;
            c.Ground[k] = (ushort)(0xF800 - k * 97);
            c.Ao[k] = (byte)(255 - k % 251);
        }

        for (int k = 0; k < c.Horizon.Length; k++)
        {
            c.Horizon[k] = (byte)(k * 13 % 256);
        }

        ChunkData.SetBit(c.DiagonalBits, 5, true);
        ChunkData.SetBit(c.HoleBits, 63, true);
        c.Surface[10] = 9;
        c.Water = new float[c.Heights.Length];
        c.Water[4] = 12.5f;
        c.WetBits = new byte[c.DiagonalBits.Length];
        ChunkData.SetBit(c.WetBits, 1, true);
        c.Assets = [4, 1, 9];
        c.Instances = [new PropInstance(2, 200, 1, 1.5f, -3.25f, 30f, 65535, 1000)];

        byte[] bytes = ChunkCodec.Encode(c);
        Assert.That(bytes.Length, Is.EqualTo(ChunkCodec.EncodedSize(c)));
        ChunkData d = ChunkCodec.Decode(bytes);

        Assert.Multiple(() =>
        {
            Assert.That((d.Cx, d.Cz, d.OriginX, d.OriginZ, d.SpacingM, d.CellsPerChunk), Is.EqualTo((3, 7, -1024.0, 512.0, 4.0, 8)));
            Assert.That(d.Heights, Is.EqualTo(c.Heights));
            Assert.That(d.DiagonalBits, Is.EqualTo(c.DiagonalBits));
            Assert.That(d.HoleBits, Is.EqualTo(c.HoleBits));
            Assert.That(d.Surface, Is.EqualTo(c.Surface));
            Assert.That(d.Ground, Is.EqualTo(c.Ground));
            Assert.That(d.Ao, Is.EqualTo(c.Ao));
            Assert.That(d.Horizon, Is.EqualTo(c.Horizon));
            Assert.That(d.Water, Is.EqualTo(c.Water));
            Assert.That(d.WetBits, Is.EqualTo(c.WetBits));
            Assert.That(d.Assets, Is.EqualTo(c.Assets));
            Assert.That(d.Instances, Is.EqualTo(c.Instances));
        });
    }

    [Test]
    public void DryChunk_StoresNoWaterSection()
    {
        var c = new ChunkData(0, 0, 0, 0, 4, 64);
        byte[] bytes = ChunkCodec.Encode(c);
        Assert.That(bytes.Length, Is.EqualTo((64 + 65 * 65 * 4 + 512 * 2 + 4096 + 65 * 65 * 2 + 65 * 65 * 9 + 3) & ~3));
        Assert.That(ChunkCodec.Decode(bytes).Water, Is.Null);
    }

    [Test]
    public void Decode_RejectsUnknownSchema()
    {
        byte[] bytes = ChunkCodec.Encode(new ChunkData(0, 0, 0, 0, 4, 8));
        bytes[4] = 99;
        Assert.Throws<System.IO.InvalidDataException>(() => ChunkCodec.Decode(bytes));
    }
}
