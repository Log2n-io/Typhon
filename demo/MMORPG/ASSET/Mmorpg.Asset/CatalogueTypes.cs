using System.Text.Json;

namespace Mmorpg.Asset;

/// <summary>Asset kinds this reader knows (ASSET_FORMAT §5.1). Entries of any other kind are skipped (rule 3).</summary>
public enum AssetKind
{
    Prop,
    Character,
    Animset,
}

/// <summary>An axis-aligned box in the asset frame (glTF: metres, +Y up, right-handed).</summary>
public readonly record struct Aabb(double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ)
{
    public double SizeX => MaxX - MinX;
    public double SizeY => MaxY - MinY;
    public double SizeZ => MaxZ - MinZ;
}

/// <summary>Catalogue summary of a dungeon tile (ASSET_FORMAT §5.4): enough to pick candidates without descriptors.</summary>
public sealed record TileSummary(string Slot, IReadOnlyList<string> Covers, string Opening);

/// <summary>A connector on a tile's footprint boundary (ASSET_FORMAT §5.4).</summary>
public sealed record TileConnector(string Side, int Index, int Level, string Type);

/// <summary>A tile's walk surface: <c>Kind</c> flat | ramp | blocked | none.</summary>
public sealed record TileWalk(string Kind, double HeightM, string Axis, double FromM, double ToM);

/// <summary>The descriptor's <c>tile</c> block (ASSET_FORMAT §5.4). Rotations: q × 90° about +Y, +Z → +X per turn.</summary>
public sealed record TileInfo
{
    public required double CellM { get; init; }
    public required double LevelM { get; init; }
    public required string Slot { get; init; }

    /// <summary><c>[w, d, levels]</c> in cells; empty for edge / vertex / wall_mount / free pieces.</summary>
    public required IReadOnlyList<double> Footprint { get; init; }

    public required string AnchorAt { get; init; }
    public required IReadOnlyList<double> AnchorOffsetM { get; init; }

    /// <summary>Half-edges at rotation 0 (<c>-x +x -z +z</c>); empty for cell / multi / free pieces.</summary>
    public required IReadOnlyList<string> Covers { get; init; }

    /// <summary>door | gate | window | arch, or null.</summary>
    public string Opening { get; init; }

    public required IReadOnlyList<TileConnector> Connectors { get; init; }
    public required string Symmetry { get; init; }
    public required string Faces { get; init; }
    public required double JointOverlapM { get; init; }
    public double SideOverlapM { get; init; }
    public required TileWalk Walk { get; init; }

    /// <summary>The half-edges after <paramref name="quarterTurns"/> quarter turns (+Z → +X per turn).</summary>
    public static IReadOnlyList<string> RotateCovers(IReadOnlyList<string> covers, int quarterTurns)
    {
        var q = ((quarterTurns % 4) + 4) % 4;
        var result = new string[covers.Count];
        for (var i = 0; i < covers.Count; i++)
        {
            var h = covers[i];
            for (var k = 0; k < q; k++)
            {
                h = h switch { "+z" => "+x", "+x" => "-z", "-z" => "-x", "-x" => "+z", _ => h };
            }

            result[i] = h;
        }

        return result;
    }
}

/// <summary>Wall-mount frame (ASSET_FORMAT §5.4): origin on the wall face, centre line or vertex; local +Z into the room.</summary>
public sealed record MountInfo(string Anchor, double HeightM, double DepthM);

/// <summary>A light emitter in the asset frame (ASSET_FORMAT §5.4).</summary>
public sealed record LightInfo(double X, double Y, double Z, double RadiusM, double R, double G, double B, bool Estimated);

/// <summary>Placement hints of a <c>use:scatter</c> prop (03-prop-curation.md). Absent on every other asset.</summary>
public sealed record ScatterHints(double SpacingM, double SlopeMaxDeg, bool AlignNormal, double YawMinDeg, double YawMaxDeg,
    double ScaleMin, double ScaleMax);

/// <summary>One asset of a catalogue: enough to query and budget without fetching its descriptor (ASSET_FORMAT §4.2).</summary>
public sealed record CatalogueAsset
{
    public required string Id { get; init; }
    public required int Rev { get; init; }
    public required AssetKind Kind { get; init; }
    public required IReadOnlyList<string> Tags { get; init; }
    public required string Descriptor { get; init; }
    public required string Glb { get; init; }
    public required IReadOnlyList<string> Textures { get; init; }
    public required int Triangles { get; init; }
    public required long Bytes { get; init; }

    /// <summary>Render bounds at world scale; <c>null</c> when the asset has no mesh.</summary>
    public required Aabb? Bounds { get; init; }

    /// <summary>Curated world-scale factor already baked in the GLB (D15). Informative: never rescale. 1 when absent.</summary>
    public double Scale { get; init; } = 1.0;

    /// <summary>Ground-plane radius about the origin holding every LOD0 vertex, metres. 0 = not published.</summary>
    public double FootprintM { get; init; }

    /// <summary>Scatter hints, <c>null</c> unless the asset is <c>use:scatter</c>.</summary>
    public ScatterHints Scatter { get; init; }

    /// <summary>Dungeon tile summary, <c>null</c> unless the asset is a grid piece (revision 6).</summary>
    public TileSummary Tile { get; init; }

    public bool HasTag(string tag)
    {
        for (var i = 0; i < Tags.Count; i++)
        {
            if (Tags[i] == tag)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>A shared texture of the catalogue.</summary>
public sealed record CatalogueTexture(string Id, int Rev, string File, long Bytes, int Width, int Height);

/// <summary>Every condition must hold. <see cref="Tags"/>: all of them; <see cref="AnyTags"/>: at least one.</summary>
public sealed record AssetQuery
{
    public AssetKind? Kind { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public IReadOnlyList<string> AnyTags { get; init; } = [];
    public string IdPrefix { get; init; }
}

/// <summary>A descriptor's common fields, typed; everything else (kind-specific, future revisions) stays in <see cref="Raw"/>.</summary>
public sealed record AssetDescriptor
{
    public required string Id { get; init; }
    public required int Rev { get; init; }
    public required AssetKind Kind { get; init; }
    public required string Pack { get; init; }
    public required bool Processed { get; init; }
    public required IReadOnlyList<string> Tags { get; init; }
    public required int Triangles { get; init; }
    public required Aabb? Bounds { get; init; }
    public double Scale { get; init; } = 1.0;

    /// <summary><c>rig.name</c> (characters, animsets), <c>null</c> otherwise.</summary>
    public string RigName { get; init; }

    /// <summary><c>rig.joints</c>, joint names in skin order. Bind clips by NAME (ASSET_FORMAT §5.2).</summary>
    public IReadOnlyList<string> RigJoints { get; init; } = [];

    /// <summary>The <c>tile</c> block, <c>null</c> unless the asset is a grid piece (revision 6).</summary>
    public TileInfo Tile { get; init; }

    public MountInfo Mount { get; init; }
    public LightInfo Light { get; init; }

    /// <summary>The whole descriptor.</summary>
    public required JsonElement Raw { get; init; }
}

/// <summary>A file breaks the contract: unknown schema, missing required field, HTTP or IO failure.</summary>
public sealed class AssetFormatException(string message, Exception inner = null) : Exception(message, inner);

public sealed class UnknownAssetException(string id) : Exception($"unknown asset id '{id}'")
{
    public string Id { get; } = id;
}
