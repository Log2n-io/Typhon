using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mmorpg.Dungn.Params;

namespace Mmorpg.Dungn.Bundle;

/// <summary>
/// <c>dungeon.json</c> (README §4.1). Producer-owned contract: <see cref="Schema"/> is the breaking-change number,
/// readers ignore unknown fields. Contains nothing run-dependent (timings live in <c>stats.json</c>), so equal inputs
/// give equal bytes.
/// </summary>
public sealed record DungeonManifest
{
    public const int CurrentSchema = 1;

    /// <summary>
    /// Bundle JSON. <see cref="JsonSerializerOptions.NewLine"/> is pinned to "\n": its default is
    /// <see cref="Environment.NewLine"/>, which made dungeon.json (and the bundle id) differ between Windows and Linux.
    /// </summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>Compact form for identity hashes (params hash, bundle id): no whitespace at all, so no newline question.</summary>
    public static readonly JsonSerializerOptions Canonical = new(Json) { WriteIndented = false };

    public int Schema { get; init; } = CurrentSchema;

    public required string GeneratorVersion { get; init; }

    public required string BundleId { get; init; }

    /// <summary>Unsigned 64-bit decimal, as a string (JS numbers lose precision above 2^53).</summary>
    public required string Seed { get; init; }

    public required DungeonParams Params { get; init; }

    public required string ParamsHash { get; init; }

    public required int CatalogueVersion { get; init; }

    public required string Theme { get; init; }

    public required FrameInfo Frame { get; init; }

    public required GraphInfo Graph { get; init; }

    public required IReadOnlyList<LevelInfo> Levels { get; init; }

    public required IReadOnlyList<RoomInfo> Rooms { get; init; }

    public required IReadOnlyList<DoorInfo> Doors { get; init; }

    public IReadOnlyList<StairInfo> Stairs { get; init; } = [];

    public IReadOnlyList<MarkerInfo> Markers { get; init; } = [];

    public required IReadOnlyList<AssetInfo> Assets { get; init; }

    public IReadOnlyList<LightInfo> Lights { get; init; } = [];

    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, Json);

    public static DungeonManifest FromBytes(ReadOnlySpan<byte> utf8)
    {
        DungeonManifest m = JsonSerializer.Deserialize<DungeonManifest>(utf8, Json)
                            ?? throw new InvalidDataException("dungeon.json is empty");
        if (m.Schema != CurrentSchema)
        {
            throw new InvalidDataException($"dungeon.json schema {m.Schema} unknown (this reader knows {CurrentSchema})");
        }

        return m;
    }
}

/// <summary>Grid i → +X, j → +Z, level k → y = −k · level_m; origin = position of vertex (0, 0) at level 0 (realm frame).</summary>
public sealed record FrameInfo(double CellM, double LevelM, double[] Origin);

public sealed record LevelInfo(int Level, int Width, int Depth);

/// <summary>Mission graph (README §4.1): node ids = room ids once laid out.</summary>
public sealed record GraphInfo(int Levels, IReadOnlyList<GraphNodeInfo> Nodes, IReadOnlyList<GraphEdgeInfo> Edges);

public sealed record GraphNodeInfo(int Id, string Role, int Level, int Depth, int Tier, int KeyId, int Parent);

public sealed record GraphEdgeInfo(int A, int B, string Kind, int LockId, bool Stair);

/// <summary>Cells as run-length rows <c>[j, i0, i1]</c> (inclusive).</summary>
public sealed record RoomInfo(int Id, string Role, int Level, int[][] Rows)
{
    /// <summary>Template kind: rect, l, t, cross, hall, corridor or stair.</summary>
    public string Shape { get; init; } = "rect";
}

/// <summary>Stair: hole at (i, j) on <c>level_top</c>, ramp at (i, j) on <c>level_top</c> + 1, rising towards <c>rise</c>.</summary>
public sealed record StairInfo(int Id, int TopRoom, int BottomRoom, int LevelTop, int I, int J, string Rise);

public sealed record DoorInfo(int RoomA, int RoomB, int Level, int I, int J, string Side, string Kind, int LockId)
{
    /// <summary>
    /// The openable layer at this door's edge (door leaf, portcullis, secret panel) as [minX, minY, minZ, maxX, maxY, maxZ]
    /// boxes in the dungeon frame; the consumer (interactables, MOTOR) opens or closes them. Empty for arches and windows.
    /// </summary>
    public double[][] Colliders { get; init; } = [];
}

/// <summary>Gameplay marker (README §3.6). <see cref="Extent"/>: half-size of a trigger volume (encounters), else null.</summary>
public sealed record MarkerInfo(string Type, int Level, double[] Position, int YawQuarterTurns, int Tier, int KeyId, int Room, double[] Extent);

/// <summary>Asset table entry; <see cref="Boxes"/> only for placeholder assets (<c>ph.*</c>).</summary>
public sealed record AssetInfo(int Index, string Id, int Rev, string Anchor, string Serves, int Covers, double[][] Bounds, double[][][] Boxes)
{
    /// <summary>Origin offset from the slot anchor at rotation 0 (A3 <c>anchor.offset_m</c>), metres: renderers add it rotated.</summary>
    public double[] AnchorOffset { get; init; } = [0, 0, 0];

    /// <summary>"ceiling" for ceiling tiles (renderers hide them when looking from above); null for everything else.</summary>
    public string Layer { get; init; }
}

/// <summary>Emitter; <see cref="Level"/> is explicit (a torch 2 m above the floor is not on the level its height rounds to).</summary>
public sealed record LightInfo(double[] Position, double Radius, int Colour, int Level);
