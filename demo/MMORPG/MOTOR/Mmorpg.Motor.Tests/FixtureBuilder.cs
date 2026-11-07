using System.Text.Json;
using Mmorpg.Terra;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using Mmorpg.Terra.Bundle;

namespace Mmorpg.Motor.Tests;

/// <summary>
/// Writes the terrain fixtures under golden/fixtures (TERRA chunk format, encoded by TERRA's own codec). Explicit: run once
/// when a fixture changes, then regenerate the vectors (<c>MOTOR_GOLDEN_WRITE=1</c>). The committed bytes are the reference
/// for both suites.
/// </summary>
[TestFixture, Explicit("writes golden/fixtures")]
public class FixtureBuilder
{
    private const int Cells = 64;
    private const double Spacing = 4;

    /// <summary>A real TERRA world (2 km, seed 1): the 2 × 2 chunk block with the largest height range.</summary>
    [Test]
    public void TerraHills()
    {
        WorldPlan plan = WorldGenerator.Plan(1, new WorldParams { SizeM = 2048, SpacingM = Spacing, CellsPerChunk = Cells });
        int n = (int)(2048 / (Spacing * Cells));
        string tmp = Path.Combine(Path.GetTempPath(), "motor-fixture-" + Environment.ProcessId);
        BundleWriter.WriteAll(plan, tmp);
        var chunks = new ChunkData[n, n];
        for (int cz = 0; cz < n; cz++)
        {
            for (int cx = 0; cx < n; cx++)
            {
                chunks[cx, cz] = ChunkCodec.Decode(File.ReadAllBytes(Path.Combine(tmp, "chunks", $"{cx}_{cz}.bin")));
            }
        }
        Directory.Delete(tmp, true);
        (int bx, int bz, double best) = (0, 0, -1);
        for (int cz = 0; cz + 1 < n; cz++)
        {
            for (int cx = 0; cx + 1 < n; cx++)
            {
                double lo = double.MaxValue;
                double hi = double.MinValue;
                for (int k = 0; k < 4; k++)
                {
                    foreach (float h in chunks[cx + (k & 1), cz + (k >> 1)].Heights)
                    {
                        lo = Math.Min(lo, h);
                        hi = Math.Max(hi, h);
                    }
                }
                if (hi - lo > best)
                {
                    (bx, bz, best) = (cx, cz, hi - lo);
                }
            }
        }
        ChunkData c0 = chunks[0, 0];
        var list = new List<ChunkData>();
        for (int k = 0; k < 4; k++)
        {
            list.Add(chunks[bx + (k & 1), bz + (k >> 1)]);
        }
        Write("terra-hills", c0.OriginX, c0.OriginZ, n, n, list);
        TestContext.Out.WriteLine($"block {bx},{bz}: range {best:F1} m; centre corner at x={c0.OriginX + (bx + 1) * Cells * Spacing}, z={c0.OriginZ + (bz + 1) * Cells * Spacing}");
    }

    /// <summary>
    /// Hand-built 2 × 1 chunks (512 × 256 m, origin (−256, −128)): a 53° cone at (−128, 0); a 31° ramp crossing the seam at
    /// x = 0 up to a plateau that ends in an 80° cliff; a 3 × 3-cell hole at (128, 60).
    /// </summary>
    [Test]
    public void Synthetic()
    {
        const double ox = -256;
        const double oz = -128;
        var list = new List<ChunkData>();
        for (int cx = 0; cx < 2; cx++)
        {
            var c = new ChunkData(cx, 0, ox + cx * Cells * Spacing, oz, Spacing, Cells);
            for (int lj = 0; lj <= Cells; lj++)
            {
                for (int li = 0; li <= Cells; li++)
                {
                    double x = ox + (cx * Cells + li) * Spacing;
                    double z = oz + lj * Spacing;
                    c.Heights[lj * (Cells + 1) + li] = (float)SyntheticHeight(x, z);
                }
            }
            for (int lj = 0; lj < Cells; lj++)
            {
                for (int li = 0; li < Cells; li++)
                {
                    int p = lj * (Cells + 1) + li;
                    float h00 = c.Heights[p], h10 = c.Heights[p + 1], h01 = c.Heights[p + Cells + 1], h11 = c.Heights[p + Cells + 2];
                    ChunkData.SetBit(c.DiagonalBits, lj * Cells + li, Math.Abs((double)h10 - h01) < Math.Abs((double)h00 - h11));
                    double x = ox + (cx * Cells + li) * Spacing;
                    double z = oz + lj * Spacing;
                    ChunkData.SetBit(c.HoleBits, lj * Cells + li, x >= 120 && x < 132 && z >= 52 && z < 64);
                }
            }
            list.Add(c);
        }
        Write("synthetic", ox, oz, 2, 1, list);
    }

    /// <summary>
    /// Real ASSET colliders (catalogue in ASSET/build/assets, via ASSET's reader) placed on one flat chunk (y = 0, origin
    /// (−128, −128)): stairs, a doorway (door 1) and the diagonal wall at rotation 0 along z = −20; the same doorway (door 2)
    /// and wall at a quarter turn along z = 20; props at TERRA yaws and scales (box ×1.25 at 60°, table at 165°, a tree).
    /// </summary>
    [Test]
    public async Task Kit()
    {
        string assetDir = Path.GetFullPath(Path.Combine(Golden.Root, "..", "..", "ASSET", "build", "assets"));
        Mmorpg.Asset.AssetCatalogue cat = await Mmorpg.Asset.AssetCatalogue.LoadAsync(new Mmorpg.Asset.DirectoryAssetSource(assetDir));
        string[] ids = ["kk.dungeon.stairs", "kk.dungeon.wall_doorway", "mm.dungeon.wall_diagonal", "kk.dungeon.box_large", "kk.dungeon.table_medium",
            "kk.forest.tree_1_a.color1"];
        var assets = new Dictionary<string, object>();
        var revisions = new Dictionary<string, int>();
        foreach (string id in ids)
        {
            Mmorpg.Asset.AssetDescriptor d = await cat.DescriptorAsync(id);
            assets[id] = Mmorpg.Motor.Sources.AssetSource.ToLocal(d.Colliders).Select(l => Mmorpg.Motor.Sources.TerraSource.WriteLocal(in l)).ToArray();
            revisions[id] = d.Rev;
        }
        object[] placements =
        [
            new { asset = "kk.dungeon.stairs", x = 0.0, y = 0.0, z = -20.0, q = 0 },
            new { asset = "kk.dungeon.wall_doorway", x = 20.0, y = 0.0, z = -20.0, q = 0, door = 1 },
            new { asset = "mm.dungeon.wall_diagonal", x = 40.0, y = 0.0, z = -20.0, q = 0 },
            new { asset = "kk.dungeon.wall_doorway", x = 20.0, y = 0.0, z = 20.0, q = 1, door = 2 },
            new { asset = "mm.dungeon.wall_diagonal", x = 40.0, y = 0.0, z = 20.0, q = 1 },
            new { asset = "kk.dungeon.box_large", x = 0.0, y = 0.0, z = 20.0, yaw = 10923, scale = 1.25 },
            new { asset = "kk.dungeon.table_medium", x = -5.0, y = 0.0, z = 18.0, yaw = 30000 },
            new { asset = "kk.forest.tree_1_a.color1", x = 6.0, y = 0.0, z = 22.0, yaw = 0 },
        ];
        var c = new ChunkData(0, 0, -128, -128, Spacing, Cells);
        for (int k = 0; k < Cells * Cells; k++)
        {
            ChunkData.SetBit(c.DiagonalBits, k, false);
        }
        string dir = Path.Combine(Golden.Root, "fixtures", "kit");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "0_0.bin"), ChunkCodec.Encode(c));
        var json = new
        {
            originX = -128.0,
            originZ = -128.0,
            spacing = Spacing,
            cells = Cells,
            chunksX = 1,
            chunksZ = 1,
            chunks = new[] { "0_0" },
            catalogue = cat.Version,
            revisions,
            assets,
            placements,
        };
        File.WriteAllText(Path.Combine(dir, "fixture.json"), JsonSerializer.Serialize(json, new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    /// <summary>
    /// One chunk (origin (−128, −128)): ground at 5 m with a conical lake bed at (0, 0), radius 50 m, down to −1 m; lake level
    /// 4 m (water posts 4 m everywhere, wet bit where a cell's lowest post is under it). Swim (water − ground > 1.3 m) inside
    /// r ≈ 31 m, wade band beyond.
    /// </summary>
    [Test]
    public void Lake()
    {
        var c = new ChunkData(0, 0, -128, -128, Spacing, Cells);
        c.Water = new float[(Cells + 1) * (Cells + 1)];
        c.WetBits = new byte[ChunkData.BitBytes(Cells * Cells)];
        for (int lj = 0; lj <= Cells; lj++)
        {
            for (int li = 0; li <= Cells; li++)
            {
                double x = -128 + li * Spacing;
                double z = -128 + lj * Spacing;
                double r = Math.Sqrt(x * x + z * z);
                c.Heights[lj * (Cells + 1) + li] = (float)(r < 50 ? 5 - 6 * (1 - r / 50) : 5);
                c.Water[lj * (Cells + 1) + li] = 4f;
            }
        }
        for (int lj = 0; lj < Cells; lj++)
        {
            for (int li = 0; li < Cells; li++)
            {
                int p = lj * (Cells + 1) + li;
                float h00 = c.Heights[p], h10 = c.Heights[p + 1], h01 = c.Heights[p + Cells + 1], h11 = c.Heights[p + Cells + 2];
                ChunkData.SetBit(c.DiagonalBits, lj * Cells + li, Math.Abs((double)h10 - h01) < Math.Abs((double)h00 - h11));
                ChunkData.SetBit(c.WetBits, lj * Cells + li, Math.Min(Math.Min(h00, h10), Math.Min(h01, h11)) < 4f);
            }
        }
        Write("lake", -128, -128, 1, 1, [c]);
    }

    /// <summary>
    /// A generated DUNGN dungeon (seed 5002, large, catalogue in ASSET/build/assets) as placed colliders with per-record door ids, plus
    /// each door's id, level floor y and openable boxes in world space: the door-id test walks through two of them.
    /// </summary>
    [Test]
    public async Task DungeonDoors()
    {
        string assetDir = Path.GetFullPath(Path.Combine(Golden.Root, "..", "..", "ASSET", "build", "assets"));
        var source = new Mmorpg.Asset.DirectoryAssetSource(assetDir);
        Mmorpg.Asset.AssetCatalogue cat = await Mmorpg.Asset.AssetCatalogue.LoadAsync(source);
        var tiles = await Mmorpg.Dungn.Tiles.CatalogueTileSource.LoadAsync(source);
        Mmorpg.Dungn.GenerationResult g = Mmorpg.Dungn.DungeonGenerator.Generate(5002, new Mmorpg.Dungn.Params.DungeonParams { Preset = "large", Tiles = "kit" }, tiles);
        Mmorpg.Dungn.Bundle.DungeonManifest m = g.Manifest;
        List<PlacedCollider> cols = Mmorpg.Motor.Sources.DungnSource.Colliders(m, g.TilesBin, id =>
        {
            Mmorpg.Asset.AssetDescriptor d = cat.DescriptorAsync(id).GetAwaiter().GetResult();
            IReadOnlyList<double> off = d.Tile?.AnchorOffsetM ?? [];
            return new Mmorpg.Motor.Sources.TileColliders(Mmorpg.Motor.Sources.AssetSource.ToLocal(d.Colliders), off.Count > 0 ? off[0] : 0,
                off.Count > 1 ? off[1] : 0, off.Count > 2 ? off[2] : 0);
        }, 0, out int unmatched);
        Assert.That(unmatched, Is.Zero);
        double ox = m.Frame.Origin[0], oy = m.Frame.Origin[1], oz = m.Frame.Origin[2];
        var doors = m.Doors.Select((d, k) => new
        {
            id = k + 1,
            floorY = oy - m.Frame.LevelM * d.Level,
            boxes = d.Colliders.Select(b => new[] { b[0] + ox, b[2] + oz, b[3] + ox, b[5] + oz }).ToArray(),
        }).Where(d => d.boxes.Length > 0).ToArray();
        var json = new
        {
            catalogue = cat.Version,
            seed = 5002,
            colliders = cols.Select(c => new
            {
                shape = (int)c.Shape, role = (int)c.Role, doorId = (int)c.DoorId, cx = c.Cx, cz = c.Cz, y0 = c.Y0, y1 = c.Y1, hx = c.Hx, hz = c.Hz,
                ax = c.Ax, az = c.Az, radius = c.Radius, fx = c.Fx, fy = c.Fy, fz = c.Fz, tx = c.Tx, ty = c.Ty, tz = c.Tz, halfWidth = c.HalfWidth,
            }),
            doors,
        };
        File.WriteAllText(Path.Combine(Golden.Root, "fixtures", "dungeon-doors.json"), JsonSerializer.Serialize(json) + "\n");
    }

    private static double SyntheticHeight(double x, double z)
    {
        double h = 10;
        double r = Math.Sqrt((x + 128) * (x + 128) + z * z);
        if (r < 60)
        {
            h += (60 - r) * 80 / 60;
        }
        if (z >= -100 && z <= -40 && x >= 0 && x <= 128)
        {
            h += x <= 80 ? x * 0.6 : x <= 120 ? 48 : Math.Max(0, 48 - (x - 120) * 6);
        }
        return h;
    }

    private static void Write(string name, double originX, double originZ, int chunksX, int chunksZ, List<ChunkData> chunks)
    {
        string dir = Path.Combine(Golden.Root, "fixtures", name);
        Directory.CreateDirectory(dir);
        foreach (string f in Directory.GetFiles(dir, "*.bin"))
        {
            File.Delete(f);
        }
        var names = new List<string>();
        foreach (ChunkData c in chunks)
        {
            string n = $"{c.Cx}_{c.Cz}";
            names.Add(n);
            File.WriteAllBytes(Path.Combine(dir, n + ".bin"), ChunkCodec.Encode(c));
        }
        var json = new { originX, originZ, spacing = Spacing, cells = Cells, chunksX, chunksZ, chunks = names };
        File.WriteAllText(Path.Combine(dir, "fixture.json"), JsonSerializer.Serialize(json, new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }
}
