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

/// <summary>Revision 38: <c>Motion</c> swing (Hinge, Axis, OpenDeg) | lift / slide (TravelM); arrays empty when absent.</summary>
public sealed record OpeningPart(string Node, string Motion, IReadOnlyList<double> Hinge, IReadOnlyList<double> Axis,
    IReadOnlyList<double> OpenDeg, double TravelM);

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
    /// <summary>Revision 38: the moving part filling the opening; <c>null</c> when none.</summary>
    public OpeningPart OpeningPart { get; init; }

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
public sealed record LightInfo(double X, double Y, double Z, double RadiusM, double R, double G, double B, bool Estimated)
{
    /// <summary>Revision 56: <c>"flags"</c> when the flame's vertices carry <c>_FLAGS</c> R = 1 (shade them emissive; the
    /// position is then the flame's centre, <see cref="Estimated"/> false); null otherwise.</summary>
    public string Emissive { get; init; }
}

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

    /// <summary>Revision 24: the base this colour variant collapses onto (same mesh, UVs shifted), or <c>null</c>.</summary>
    public string VariantOf { get; init; }

    /// <summary>Revision 24: [du, dv] added to the base's transformed UVs; empty when not a collapsed variant.</summary>
    public IReadOnlyList<double> VariantUvOffset { get; init; } = [];

    /// <summary>Revision 29: false = walk-through; <c>null</c> = no collision data published.</summary>
    public bool? Blocking { get; init; }

    /// <summary>Held-prop summary, <c>null</c> unless the asset is a weapon, shield, tool or thrown item (revision 17).</summary>
    public WeaponSummary Weapon { get; init; }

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

/// <summary>Catalogue summary of a held prop's <c>weapon</c> block (revision 17): <c>main</c>|<c>off</c>|<c>both</c> and the family.</summary>
public sealed record WeaponSummary(string Hand, string Family);

/// <summary>
/// A held prop's <c>weapon</c> block (ASSET_FORMAT §5.5, revisions 17 and 19). <see cref="GripPos"/> / <see cref="GripRot"/> place the
/// prop relative to the hand slot (glTF frame, quaternion x, y, z, w); identity until <see cref="GripVerified"/>.
/// <see cref="HandScale"/>: uniform scale applied only while held, about the hand slot (1 when absent); world placement keeps the
/// published size.
/// </summary>
public sealed record WeaponInfo
{
    public required string Hand { get; init; }
    public required string Family { get; init; }
    public required IReadOnlyList<double> GripPos { get; init; }
    public required IReadOnlyList<double> GripRot { get; init; }
    public required bool GripVerified { get; init; }
    public required string ForRig { get; init; }
    public double HandScale { get; init; } = 1.0;

    /// <summary>Revision 23: scale in the other rigs' hands (rig name to scale); multiplies <see cref="HandScale"/>.</summary>
    public IReadOnlyDictionary<string, double> HandScaleByRig { get; init; } = new Dictionary<string, double>();

    /// <summary>Revision 20: <c>back</c> · <c>hip.r</c> · <c>hip.l</c>, or <c>null</c> before it.</summary>
    public string Sheath { get; init; }

    /// <summary>Revision 29: rotation relative to the hip socket while sheathed (x, y, z, w); empty when none.</summary>
    public IReadOnlyList<double> SheathRot { get; init; } = [];
}

/// <summary>One labelled colour cell of a character atlas (revision 14; colours revision 15, linear light).</summary>
/// <param name="Rect">[u0, v0, u1, v1] in the atlas UV space (v down, as glTF).</param>
/// <param name="Region"><c>skin</c> · <c>hair</c> · <c>shirt</c> · <c>pants</c> · <c>accent</c> · <c>metal</c> · <c>fixed</c>.</param>
/// <param name="Painted">The untextured material whose colour fills this reserved cell, or <c>null</c>.</param>
/// <param name="BaseLum">Mean linear Rec. 709 luminance over the cell; 0 when not published.</param>
/// <param name="Top">Linear RGB of the gradient's first row (empty when not published).</param>
/// <param name="Bottom">Linear RGB of the gradient's last row (empty when not published).</param>
public sealed record RegionCell(IReadOnlyList<double> Rect, string Region, string Painted, double BaseLum,
    IReadOnlyList<double> Top, IReadOnlyList<double> Bottom);

/// <summary>A curated character's <c>regions</c> block (ASSET_FORMAT §5.2, revision 14).</summary>
/// <param name="Atlas">The texture file the merged levels sample.</param>
/// <param name="GridPx">Swatch cell size in pixels, or <c>null</c> when the atlas has no grid.</param>
public sealed record RegionsInfo(string Atlas, IReadOnlyList<int> GridPx, IReadOnlyList<RegionCell> Cells);

/// <summary>A part node's slot (revision 20). Replaces / Requires are empty when absent.</summary>
public sealed record PartSlotEntry(string Node, string Slot, IReadOnlyList<string> Replaces, IReadOnlyList<string> Requires);

/// <summary>An attachment frame (revision 20): offset from Joint in its bind frame; Rot = x, y, z, w.</summary>
public sealed record SocketInfo(string Joint, IReadOnlyList<double> Pos, IReadOnlyList<double> Rot, bool SocketVerified);

/// <summary>An animset clip (revision 1; metadata revision 26). Speed fields are set only on locomotion clips;
/// <see cref="NaturalSpeedMps"/> 0 = unknown (absent in the file).</summary>
public sealed record ClipInfo
{
    public required string Name { get; init; }
    public required double DurationS { get; init; }
    public bool? Loop { get; init; }
    public bool Locomotion { get; init; }
    public double NaturalSpeedMps { get; init; }
    /// <summary>[x = the character's left, z = forward]; empty when absent.</summary>
    public IReadOnlyList<double> Direction { get; init; } = [];
    /// <summary><c>contacts</c> or <c>stride</c>; <c>null</c> when no speed.</summary>
    public string SpeedSource { get; init; }
    /// <summary>Planted phase intervals per foot ("l", "r"), each [start, end] in 0..1.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<IReadOnlyList<double>>> Contacts { get; init; } =
        new Dictionary<string, IReadOnlyList<IReadOnlyList<double>>>();
    /// <summary>Revision 37: locomotion, combat_melee, … (by name rule unless AVATR set it); <c>null</c> before.</summary>
    public string Category { get; init; }
    /// <summary>Revision 37: playable on the upper body while moving; <c>null</c> before.</summary>
    public bool? UpperOk { get; init; }
    /// <summary>Revision 37: events sorted by phase (footstep, hit, release, cancel).</summary>
    public IReadOnlyList<ClipEvent> Events { get; init; } = [];
    /// <summary>Revision 39: never played (T-Pose, experimental transforms).</summary>
    public bool Excluded { get; init; }
    /// <summary>Revision 39: usable as an additive layer.</summary>
    public bool AdditiveOk { get; init; }
    /// <summary>Revision 39: [phase, dx, dz] samples of the hips' travel; empty for in-place clips.</summary>
    public IReadOnlyList<IReadOnlyList<double>> Displacement { get; init; } = [];
}

/// <summary>Revision 37: a clip event at <c>Phase</c> in [0, 1); <c>Source</c> contacts | peak_speed | rule | avatr.</summary>
public sealed record ClipEvent(string Type, double Phase, string Source, string Foot, string Joint);

/// <summary>A measured collision primitive (revision 29), asset frame, true vertical extent. Box: <see cref="Size"/>;
/// cylinder (axis +Y): <see cref="Radius"/> + <see cref="Height"/>.</summary>
public sealed record ColliderInfo(string Role, string Shape, IReadOnlyList<double> Center, IReadOnlyList<double> Size, double Radius, double Height)
{
    /// <summary>Revision 35, <c>shape: ramp</c>: the walk surface's centre-line end points (linear between them); empty otherwise.</summary>
    public IReadOnlyList<double> From { get; init; } = [];

    /// <summary>Revision 35, <c>shape: ramp</c>: see <see cref="From"/>.</summary>
    public IReadOnlyList<double> To { get; init; } = [];

    /// <summary>Revision 35, <c>shape: ramp</c>: width across, horizontal and perpendicular to From→To; 0 otherwise.</summary>
    public double Width { get; init; }

    /// <summary>Revision 55, <c>shape: obb</c>: half-extents along the box's own axes (x along, y up, z across); empty otherwise.</summary>
    public IReadOnlyList<double> Half { get; init; } = [];

    /// <summary>Revision 55, <c>shape: obb</c>: the box's local +x in asset space as [x, z], unit, float32; local +z is
    /// [-AxisX[1], AxisX[0]]. No angle: use only + - * on it (D4/D7); a quarter turn maps [a, b] to [b, -a].</summary>
    public IReadOnlyList<double> AxisX { get; init; } = [];

    /// <summary>Revision 55: (u, w) of the point (x, z) in this obb's frame (u along AxisX, w along local +z).</summary>
    public (double U, double W) ObbLocal(double x, double z)
    {
        double dx = x - Center[0], dz = z - Center[2], ax = AxisX[0], az = AxisX[1];
        return (dx * ax + dz * az, -dx * az + dz * ax);
    }

    /// <summary>Revision 55: the world (x, z) of the point (u, w) given in this obb's frame.</summary>
    public (double X, double Z) ObbWorld(double u, double w)
    {
        double ax = AxisX[0], az = AxisX[1];
        return (Center[0] + u * ax - w * az, Center[2] + u * az + w * ax);
    }

    /// <summary>Revision 55: true when the point lies inside this obb (faces included).</summary>
    public bool ObbContains(double x, double y, double z)
    {
        var (u, w) = ObbLocal(x, z);
        return Math.Abs(u) <= Half[0] && Math.Abs(y - Center[1]) <= Half[1] && Math.Abs(w) <= Half[2];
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

    /// <summary>The <c>weapon</c> block, <c>null</c> unless the asset is a held prop (revision 17).</summary>
    public WeaponInfo Weapon { get; init; }

    /// <summary>The <c>regions</c> block, <c>null</c> unless the asset is a curated character with labels (revision 14).</summary>
    public RegionsInfo Regions { get; init; }

    /// <summary><c>clips</c> of an animset, empty otherwise.</summary>
    public IReadOnlyList<ClipInfo> Clips { get; init; } = [];

    /// <summary>Movement colliders (revision 29); empty for walk-through props or when not published.</summary>
    public IReadOnlyList<ColliderInfo> Colliders { get; init; } = [];

    /// <summary>Revision 55: when <see cref="Colliders"/> holds an obb, the full axis-aligned set (the structure raster) for
    /// a consumer that cannot read obbs; empty otherwise.</summary>
    public IReadOnlyList<ColliderInfo> CollidersAabb { get; init; } = [];

    /// <summary>Pick (selection) shapes, never for movement (revision 29).</summary>
    public IReadOnlyList<ColliderInfo> Pick { get; init; } = [];

    /// <summary><c>blocking</c> (revision 29): <c>null</c> = not published, false = walk-through.</summary>
    public bool? Blocking { get; init; }

    /// <summary><c>part_slots</c> (revision 20), empty unless a curated character.</summary>
    public IReadOnlyList<PartSlotEntry> PartSlots { get; init; } = [];

    /// <summary><c>sockets</c> by name (revision 20), empty unless a curated character.</summary>
    public IReadOnlyDictionary<string, SocketInfo> Sockets { get; init; } = new Dictionary<string, SocketInfo>();

    /// <summary>The whole descriptor.</summary>
    public required JsonElement Raw { get; init; }
}

/// <summary>A file breaks the contract: unknown schema, missing required field, HTTP or IO failure.</summary>
public sealed class AssetFormatException(string message, Exception inner = null) : Exception(message, inner);

public sealed class UnknownAssetException(string id) : Exception($"unknown asset id '{id}'")
{
    public string Id { get; } = id;
}
