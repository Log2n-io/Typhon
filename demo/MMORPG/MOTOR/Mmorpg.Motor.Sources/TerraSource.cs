using System.Text.Json;
using Mmorpg.Terra.Bundle;

namespace Mmorpg.Motor.Sources;

/// <summary>TERRA chunk → <see cref="TerrainChunkView"/>. Decoding stays TERRA's (<see cref="ChunkCodec"/>, R3).</summary>
public static class TerraSource
{
    public static TerrainChunkView View(ChunkData c) => new(c.Heights, c.DiagonalBits, c.HoleBits, c.Water, c.WetBits);

    /// <summary>Decodes chunk bytes and adds them to the world at their own (cx, cz).</summary>
    public static void AddChunk(MotorWorld world, ReadOnlySpan<byte> chunkBytes)
    {
        ChunkData c = ChunkCodec.Decode(chunkBytes);
        world.AddTerrainChunk(c.Cx, c.Cz, View(c));
    }

    /// <summary>
    /// Loads a MOTOR test fixture (<c>golden/fixtures/&lt;name&gt;/fixture.json</c>): the grid, the chunk files (TERRA format; chunks
    /// not listed stay unloaded), and optionally <c>assets</c> (asset id → <see cref="LocalCollider"/> list, extracted from ASSET
    /// descriptors) with <c>placements</c> (asset, x, y, z, <c>q</c> quarter turns or <c>yaw</c> u16, scale, door id), added as one
    /// collider group in placement order. Twin: <c>ts/sources/terra.ts</c>.
    /// </summary>
    public static MotorWorld LoadFixture(string directory)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "fixture.json")));
        JsonElement r = doc.RootElement;
        bool terrain = !r.TryGetProperty("terrain", out JsonElement te) || te.GetBoolean();
        var world = new MotorWorld(r.GetProperty("originX").GetDouble(), r.GetProperty("originZ").GetDouble(), r.GetProperty("spacing").GetDouble(),
            r.GetProperty("cells").GetInt32(), r.GetProperty("chunksX").GetInt32(), r.GetProperty("chunksZ").GetInt32(), terrain);
        foreach (JsonElement name in r.GetProperty("chunks").EnumerateArray())
        {
            AddChunk(world, File.ReadAllBytes(Path.Combine(directory, name.GetString() + ".bin")));
        }
        if (r.TryGetProperty("placements", out JsonElement placements))
        {
            JsonElement assets = r.GetProperty("assets");
            var placed = new List<PlacedCollider>();
            foreach (JsonElement pl in placements.EnumerateArray())
            {
                double cos;
                double sin;
                if (pl.TryGetProperty("yaw", out JsonElement yaw))
                {
                    DetMath.YawU16(yaw.GetInt32(), out cos, out sin);
                }
                else
                {
                    DetMath.QuarterTurn(pl.TryGetProperty("q", out JsonElement q) ? q.GetInt32() : 0, out cos, out sin);
                }
                double scale = pl.TryGetProperty("scale", out JsonElement sc) ? sc.GetDouble() : 1;
                ushort door = pl.TryGetProperty("door", out JsonElement d) ? (ushort)d.GetInt32() : (ushort)0;
                double x = pl.GetProperty("x").GetDouble();
                double y = pl.GetProperty("y").GetDouble();
                double z = pl.GetProperty("z").GetDouble();
                foreach (JsonElement lc in assets.GetProperty(pl.GetProperty("asset").GetString()).EnumerateArray())
                {
                    LocalCollider l = ReadLocal(lc);
                    placed.Add(Placement.Place(in l, x, y, z, cos, sin, scale, door));
                }
            }
            world.AddColliders(placed.ToArray());
        }
        return world;
    }

    /// <summary>
    /// Loads a whole TERRA bundle (<c>world.json</c> + every chunk) with its prop instances as colliders: one collider group per
    /// chunk, instance yaw u16 and scale u16 / 4096 (TERRA README §4.2). <paramref name="resolve"/> maps an asset table entry
    /// (<c>world.json</c> <c>assets[i]</c>) to its colliders; null or empty = walk-through.
    /// </summary>
    public static MotorWorld LoadBundle(string directory, Func<JsonElement, LocalCollider[]> resolve, out int instanceColliders)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "world.json")));
        JsonElement r = doc.RootElement;
        double size = r.GetProperty("size_m").GetDouble();
        double spacing = r.GetProperty("spacing_m").GetDouble();
        int cells = r.GetProperty("cells_per_chunk").GetInt32();
        int n = (int)(size / (spacing * cells));
        var world = new MotorWorld(-size / 2, -size / 2, spacing, cells, n, n);
        var table = new List<LocalCollider[]>();
        foreach (JsonElement a in r.GetProperty("assets").EnumerateArray())
        {
            table.Add(resolve(a) ?? []);
        }
        instanceColliders = 0;
        for (int cz = 0; cz < n; cz++)
        {
            for (int cx = 0; cx < n; cx++)
            {
                ChunkData c = ChunkCodec.Decode(File.ReadAllBytes(Path.Combine(directory, "chunks", $"{cx}_{cz}.bin")));
                world.AddTerrainChunk(c.Cx, c.Cz, View(c));
                PlacedCollider[] placed = ChunkColliders(c, table);
                if (placed.Length > 0)
                {
                    world.AddColliders(placed);
                    instanceColliders += placed.Length;
                }
            }
        }
        return world;
    }

    /// <summary>
    /// A chunk's prop instances as world colliders: yaw u16, scale u16 / 4096, position chunk origin + instance offset;
    /// <paramref name="table"/>[i] = colliders of bundle asset i (empty or null = walk-through; an index outside the table throws). One group per chunk; load order does
    /// not matter (canonical collider order, README §12). Twin: <c>ts/sources/asset.ts</c> chunkColliders.
    /// </summary>
    public static PlacedCollider[] ChunkColliders(ChunkData c, IReadOnlyList<LocalCollider[]> table)
    {
        var placed = new List<PlacedCollider>();
        foreach (PropInstance i in c.Instances)
        {
            if (i.Asset >= table.Count)
            {
                throw new InvalidDataException($"MOTOR: chunk {c.Cx},{c.Cz} instance asset {i.Asset} is outside the table ({table.Count})");
            }
            LocalCollider[] cols = table[i.Asset];
            if (cols == null || cols.Length == 0)
            {
                continue;
            }
            DetMath.YawU16(i.Yaw, out double cos, out double sin);
            double scale = i.Scale / ChunkCodec.ScaleOne;
            foreach (LocalCollider l in cols)
            {
                placed.Add(Placement.Place(in l, c.OriginX + i.X, i.Y, c.OriginZ + i.Z, cos, sin, scale, 0));
            }
        }
        return placed.ToArray();
    }

    /// <summary>Fixture JSON of one <see cref="LocalCollider"/> (all fields; zero where unused).</summary>
    public static object WriteLocal(in LocalCollider l) => new
    {
        shape = (int)l.Shape,
        role = (int)l.Role,
        cx = l.Cx,
        cy = l.Cy,
        cz = l.Cz,
        hx = l.Hx,
        hy = l.Hy,
        hz = l.Hz,
        ax = l.Ax,
        az = l.Az,
        radius = l.Radius,
        fx = l.Fx,
        fy = l.Fy,
        fz = l.Fz,
        tx = l.Tx,
        ty = l.Ty,
        tz = l.Tz,
        width = l.Width,
    };

    private static LocalCollider ReadLocal(JsonElement e) => new()
    {
        Shape = (ColliderShape)e.GetProperty("shape").GetInt32(),
        Role = (ColliderRole)e.GetProperty("role").GetInt32(),
        Cx = e.GetProperty("cx").GetDouble(),
        Cy = e.GetProperty("cy").GetDouble(),
        Cz = e.GetProperty("cz").GetDouble(),
        Hx = e.GetProperty("hx").GetDouble(),
        Hy = e.GetProperty("hy").GetDouble(),
        Hz = e.GetProperty("hz").GetDouble(),
        Ax = e.GetProperty("ax").GetDouble(),
        Az = e.GetProperty("az").GetDouble(),
        Radius = e.GetProperty("radius").GetDouble(),
        Fx = e.GetProperty("fx").GetDouble(),
        Fy = e.GetProperty("fy").GetDouble(),
        Fz = e.GetProperty("fz").GetDouble(),
        Tx = e.GetProperty("tx").GetDouble(),
        Ty = e.GetProperty("ty").GetDouble(),
        Tz = e.GetProperty("tz").GetDouble(),
        Width = e.GetProperty("width").GetDouble(),
    };
}
