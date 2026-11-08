using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Host;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using NUnit.Framework;

namespace Mmorpg.Terra.Tests;

/// <summary>Tests added by the pre-M3 code review: codec robustness, parameter edge cases, golden bytes, bundle writer, plan cache.</summary>
public class ReviewRegressionTests
{
    private static readonly WorldParams Small = new() { SizeM = 1024, SpacingM = 4, CellsPerChunk = 64 }; // T1: Debug budget

    // --- Codec ------------------------------------------------------------------------------------------------------

    [Test]
    public void Codec_HeaderOffsets_AreTheDocumentedOnes()
    {
        // Pins README §4.2 independently of the decoder: a shared offset error in encoder AND decoder cannot hide here.
        var c = new ChunkData(-3, 5, -1024.5, 768.25, 4.0, 8) { Assets = [7], Instances = [new PropInstance(1, 2, 3, 4, 5, 6, 7, 8)] };
        c.Water = new float[c.Heights.Length];
        c.WetBits = new byte[c.DiagonalBits.Length];
        byte[] b = ChunkCodec.Encode(c);
        Assert.Multiple(() =>
        {
            Assert.That(b.AsSpan()[..4].ToArray(), Is.EqualTo("TRCH"u8.ToArray()));
            Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan()[4..]), Is.EqualTo(3), "schema");
            Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan()[6..]), Is.EqualTo(1), "flags: water");
            Assert.That(BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan()[8..]), Is.EqualTo(-3));
            Assert.That(BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan()[12..]), Is.EqualTo(5));
            Assert.That(BinaryPrimitives.ReadDoubleLittleEndian(b.AsSpan()[16..]), Is.EqualTo(-1024.5));
            Assert.That(BinaryPrimitives.ReadDoubleLittleEndian(b.AsSpan()[24..]), Is.EqualTo(0.0), "origin.y");
            Assert.That(BinaryPrimitives.ReadDoubleLittleEndian(b.AsSpan()[32..]), Is.EqualTo(768.25));
            Assert.That(BinaryPrimitives.ReadDoubleLittleEndian(b.AsSpan()[40..]), Is.EqualTo(4.0));
            Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan()[48..]), Is.EqualTo(8));
            Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan()[50..]), Is.EqualTo(1));
            Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan()[52..]), Is.EqualTo(1u));
            Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan()[56..]), Is.EqualTo((uint)b.Length));
            // heights 81×4 + diag 8 + holes 8 + surface 64 + ground 81×2 + ao 81 + horizon 81×8 + water 81×4 + wet 8 + asset 2 → pad to 4 + instance 20
            Assert.That(b.Length, Is.EqualTo(((64 + 324 + 8 + 8 + 64 + 162 + 81 + 648 + 324 + 8 + 2 + 3) & ~3) + 20));
        });
    }

    [Test]
    public void Codec_RejectsCorruptInput_WithInvalidDataException()
    {
        byte[] good = ChunkCodec.Encode(new ChunkData(0, 0, 0, 0, 4, 8) { Instances = [new PropInstance(1, 0, 0, 1, 2, 3, 0, 0)] });
        byte[] truncated = good[..^4];
        byte[] badTotal = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badTotal.AsSpan(56), (uint)good.Length + 4);
        byte[] badCount = (byte[])good.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badCount.AsSpan(52), 1_000_000); // huge instance count, same total
        byte[] badMagic = (byte[])good.Clone();
        badMagic[0] = (byte)'X';
        byte[] badOriginY = (byte[])good.Clone();
        BinaryPrimitives.WriteDoubleLittleEndian(badOriginY.AsSpan(24), 12.5);
        foreach (byte[] b in new[] { truncated, badTotal, badCount, badMagic, badOriginY })
        {
            Assert.Throws<InvalidDataException>(() => ChunkCodec.Decode(b));
        }
    }

    [Test]
    public void Codec_WaterWithoutWetBits_IsRefused_AndDryChunkKeepsInstances()
    {
        var c = new ChunkData(0, 0, 0, 0, 4, 8) { Water = new float[81] };
        Assert.Throws<InvalidDataException>(() => ChunkCodec.Encode(c));
        var dry = new ChunkData(1, 1, 4, 4, 4, 8) { Assets = [3, 4, 5], Instances = [new PropInstance(4, 9, 0, -1, 2, -3, 100, 200)] };
        ChunkData d = ChunkCodec.Decode(ChunkCodec.Encode(dry));
        Assert.That(d.Water, Is.Null);
        Assert.That(d.Instances, Is.EqualTo(dry.Instances));
        Assert.That(d.Assets, Is.EqualTo(dry.Assets));
    }

    /// <summary>
    /// The C#↔TS parity vector (review B-T1): a small chunk with asymmetric values, water, an odd asset count and instances.
    /// This test pins its bytes to the committed file web/test/golden/chunk-c8.bin; the web suite (vitest) decodes the same
    /// file and compares it to chunk-c8.json. Set TERRA_WRITE_GOLDEN=1 to (re)write both after a deliberate format change.
    /// </summary>
    [Test]
    public void Codec_GoldenChunk_MatchesTheCommittedParityVector()
    {
        var c = new ChunkData(-2, 7, -2048.0, 1792.0, 4.0, 8)
        {
            Assets = [5, 3, 11],
            Instances = [new PropInstance(2, 200, 1, 1.5f, -3.25f, 30.75f, 65535, 1000), new PropInstance(1, 7, 0, 0.125f, 9f, 2f, 3, 4)],
        };
        for (int k = 0; k < c.Heights.Length; k++)
        {
            c.Heights[k] = (k * 37 % 101) * 0.25f - 7.5f;
            c.Ground[k] = (ushort)(k * 2654435761u >> 16);
            c.Ao[k] = (byte)(k * 37 % 256);
        }

        for (int k = 0; k < c.Horizon.Length; k++)
        {
            c.Horizon[k] = (byte)(k * 101 % 256);
        }

        c.Water = new float[c.Heights.Length];
        c.WetBits = new byte[c.DiagonalBits.Length];
        for (int k = 0; k < c.Water.Length; k++)
        {
            c.Water[k] = k % 5 == 0 ? 2.5f : c.Heights[k];
        }

        for (int k = 0; k < 64; k++)
        {
            ChunkData.SetBit(c.DiagonalBits, k, k % 3 == 0);
            ChunkData.SetBit(c.HoleBits, k, k % 17 == 0);
            ChunkData.SetBit(c.WetBits, k, k % 5 == 1);
            c.Surface[k] = (byte)(k % 15);
        }

        byte[] bytes = ChunkCodec.Encode(c);
        string dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "web", "test", "golden"));
        string bin = Path.Combine(dir, "chunk-c8.bin");
        bool write = Environment.GetEnvironmentVariable("TERRA_WRITE_GOLDEN") == "1";
        // A missing vector is a failure, not a silent rewrite: a clean checkout must compare, never pass vacuously (review 2026-11-07).
        Assert.That(write || File.Exists(bin), Is.True, $"{bin} is missing: run with TERRA_WRITE_GOLDEN=1 and commit it");
        if (write)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(bin, bytes);
            var dump = new
            {
                cx = c.Cx, cz = c.Cz, originX = c.OriginX, originY = c.OriginY, originZ = c.OriginZ, spacing = c.SpacingM, cells = c.CellsPerChunk,
                heights = c.Heights, diagonal = c.DiagonalBits, holes = c.HoleBits, surface = c.Surface, ground = c.Ground, ao = c.Ao, horizon = c.Horizon, water = c.Water, wet = c.WetBits,
                assets = c.Assets,
                classes = Mmorpg.Terra.Props.ScatterClasses.AllCount, // the client's CLASS_NAMES must have one entry per class
                instances = c.Instances.Select(i => new
                {
                    asset = i.Asset, keepRank = i.KeepRank, flags = i.Flags, x = i.X, y = i.Y, z = i.Z, yaw = i.Yaw, scale = i.Scale,
                }),
            };
            File.WriteAllText(Path.Combine(dir, "chunk-c8.json"), JsonSerializer.Serialize(dump, new JsonSerializerOptions { WriteIndented = false }));
            Assert.Warn("golden chunk written: commit web/test/golden/chunk-c8.{bin,json}");
            return;
        }

        Assert.That(bytes, Is.EqualTo(File.ReadAllBytes(bin)), "the chunk encoding changed: a format change needs a schema bump and TERRA_WRITE_GOLDEN=1");
    }

    // --- Parameters -------------------------------------------------------------------------------------------------

    [Test]
    public void LandFractionOne_GivesFiniteHeights()
    {
        WorldPlan plan = WorldGenerator.Plan(1, Small with { Continent = new ContinentParams { LandFraction = 1 } });
        Assert.That(plan.Continent.Height.Values.All(double.IsFinite), Is.True);
        Assert.That(WorldGenerator.BakeChunk(plan, 2, 2).Heights.All(float.IsFinite), Is.True);
    }

    [Test]
    public void Validate_RejectsDegenerateAndOversizedParams()
    {
        WorldParams[] bad =
        [
            Small with { Climate = new ClimateParams { RainPerKm = 0 } },
            Small with { Continent = new ContinentParams { Peaks = [new PeakSpec(0, 0, 100, 0)] } },
            Small with { Continent = new ContinentParams { DetailWavelengthM = 0 } },
            Small with { Water = new WaterParams { LakeMinCells = 0 } },
            new WorldParams { SizeM = 16384, CoarseCellM = 4 },     // coarse cell below 8 m
            new WorldParams { SizeM = 65536, CoarseCellM = 8 },     // 8 192 coarse cells per side
            new WorldParams { SizeM = 65536, SpacingM = 1 },        // 65 536 fine cells per side
        ];
        foreach (WorldParams p in bad)
        {
            Assert.Throws<ArgumentException>(p.Validate, JsonSerializer.Serialize(p));
        }
    }

    [Test]
    public void DetailNoise_IsNotZeroOnTheLattice()
    {
        // Wavelength = post spacing: without per-octave offsets every post sampled exactly a lattice point (detail 0).
        var flat = Small with { Continent = new ContinentParams { Enabled = false, FlatHeightM = 20, DetailAmplitudeM = 3, DetailWavelengthM = 4 } };
        var noDetail = flat with { Continent = flat.Continent with { DetailAmplitudeM = 0 } };
        // Continent disabled ⇒ detail is off by design; so compare through an enabled, all-land world instead.
        var land = Small with { Continent = new ContinentParams { LandFraction = 1, DetailAmplitudeM = 3, DetailWavelengthM = 4 } };
        float[] a = WorldGenerator.BakeChunk(WorldGenerator.Plan(2, land), 2, 2).Heights;
        float[] b = WorldGenerator.BakeChunk(WorldGenerator.Plan(2, land with { Continent = land.Continent with { DetailAmplitudeM = 0 } }), 2, 2).Heights;
        int differing = a.Zip(b).Count(t => Math.Abs(t.First - t.Second) > 1e-3);
        Assert.That(differing, Is.GreaterThan(a.Length / 2));
        Assert.That(noDetail.Continent.DetailAmplitudeM, Is.Zero);
    }

    // --- Golden bytes -------------------------------------------------------------------------------------------------

    /// <summary>
    /// SHA-256 of every chunk of a 1 km world, seed 1, default params. A change here means generated bytes changed: bump
    /// <see cref="WorldPlan.GeneratorVersion"/> in the same commit and update this constant. Catches a silent change and
    /// x64/arm64 drift.
    /// </summary>
    private const string GoldenSmallWorldSha256 = "c87e18ffd1e1249e460394216719cc2b57c983b72be811e54f105ec1a1a9f3b0"; // 0.7.4: market stalls

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void GoldenBytes_SmallWorld()
    {
        WorldPlan plan = WorldGenerator.Plan(1, Small);
        using var sha = SHA256.Create();
        for (int cz = 0; cz < plan.Grid.ChunksPerSide; cz++)
        {
            for (int cx = 0; cx < plan.Grid.ChunksPerSide; cx++)
            {
                byte[] b = ChunkCodec.Encode(WorldGenerator.BakeChunk(plan, cx, cz));
                sha.TransformBlock(b, 0, b.Length, null, 0);
            }
        }

        sha.TransformFinalBlock([], 0, 0);
        string hash = Convert.ToHexStringLower(sha.Hash!);
        TestContext.Out.WriteLine($"golden small-world sha256 ({WorldPlan.GeneratorVersion}): {hash}");
        Assert.That(hash, Is.EqualTo(GoldenSmallWorldSha256), "generated bytes changed: bump GeneratorVersion and update the constant");
    }

    // --- Bundle writer ------------------------------------------------------------------------------------------------

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void BundleWriter_SerialAndParallel_WriteIdenticalChunkFiles_AndAnIndex()
    {
        WorldPlan plan = WorldGenerator.Plan(4, Small);
        string a = Path.Combine(Path.GetTempPath(), "terra-test-" + Guid.NewGuid().ToString("N"));
        string b = a + "-serial";
        try
        {
            BundleWriter.WriteAll(plan, a, parallel: true);
            BundleWriter.WriteAll(plan, b, parallel: false);
            foreach (string f in Directory.GetFiles(Path.Combine(a, "chunks")))
            {
                Assert.That(File.ReadAllBytes(f), Is.EqualTo(File.ReadAllBytes(Path.Combine(b, "chunks", Path.GetFileName(f)))), Path.GetFileName(f));
            }

            using JsonDocument world = JsonDocument.Parse(File.ReadAllText(Path.Combine(a, "world.json")));
            JsonElement chunks = world.RootElement.GetProperty("chunks");
            Assert.That(chunks.GetArrayLength(), Is.EqualTo(plan.Grid.ChunksPerSide * plan.Grid.ChunksPerSide));
            Assert.That(Directory.GetFiles(Path.Combine(a, "map")).Length, Is.EqualTo(MapLayers.Names.Length));
        }
        finally
        {
            Directory.Delete(a, true);
            Directory.Delete(b, true);
        }
    }

    // --- Plan cache (host) ----------------------------------------------------------------------------------------------

    [Test]
    public void PlanCache_BuildsOncePerId_UnderConcurrency()
    {
        var cache = new PlanCache();
        var plans = new WorldPlan[16];
        Parallel.For(0, plans.Length, k => plans[k] = cache.GetOrCreate(9, Small));
        Assert.That(plans.Distinct().Count(), Is.EqualTo(1));
        Assert.That(cache.PlanCount, Is.EqualTo(1));
    }

    [Test]
    public void PlanCache_EvictsBeyondMaxPlans_AndAnEvictedIdServesNull()
    {
        var cache = new PlanCache();
        WorldPlan first = cache.GetOrCreate(100, Small);
        for (ulong s = 101; s <= 100 + PlanCache.MaxPlans; s++)
        {
            cache.GetOrCreate(s, Small);
        }

        Assert.That(cache.PlanCount, Is.EqualTo(PlanCache.MaxPlans));
        Assert.That(cache.TryGet(first.BundleId, out _), Is.False);
        Assert.That(cache.GetChunk(first.BundleId, 0, 0), Is.Null);
    }

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void PlanCache_RespectsTheChunkByteBudget()
    {
        var cache = new PlanCache(chunkBudgetBytes: 100_000);
        WorldPlan plan = cache.GetOrCreate(5, Small);
        for (int k = 0; k < 16; k++)
        {
            Assert.That(cache.GetChunk(plan.BundleId, k % 4, (k / 4) % 4), Is.Not.Null);
            Assert.That(cache.ChunkBytes, Is.LessThanOrEqualTo(100_000 + 40_000), $"after chunk {k}");
        }
    }
}
