using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;

namespace Mmorpg.Dungn.Tiles;

/// <summary>Axis-aligned box in metres, asset frame (glTF: +Y up, right-handed, front = +Z).</summary>
public readonly record struct Aabb(double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ)
{
    public static Aabb Union(Aabb a, Aabb b) => new(
        Math.Min(a.MinX, b.MinX), Math.Min(a.MinY, b.MinY), Math.Min(a.MinZ, b.MinZ),
        Math.Max(a.MaxX, b.MaxX), Math.Max(a.MaxY, b.MaxY), Math.Max(a.MaxZ, b.MaxZ));
}

/// <summary>Where a piece's origin sits relative to its slot (README §5.1 <c>tile.anchor</c>).</summary>
public enum TileAnchor : byte
{
    CellCentre = 0,
    EdgeMid = 1,
    Vertex = 2,
}

/// <summary>What the generator asks for (README §5).</summary>
public enum SlotKind : byte
{
    Cell = 0,
    Edge = 1,
    Vertex = 2,
    MultiCell = 3,
    WallMount = 4,
    Free = 5,

    /// <summary>One-level stair ramp in a cell; rises towards −Z (N) at rotation 0.</summary>
    Stair = 6,

    /// <summary>A floor along a pit side: kept to local z = +0.6 m, dropping beyond (+z faces the pit at rotation 0).</summary>
    PitEdge = 7,

    /// <summary>A ceiling tile over a cell (anchored 4 m up).</summary>
    Ceiling = 8,

    /// <summary>A broken ceiling tile: a ragged hole onto the void above.</summary>
    CeilingBroken = 9,
}

/// <summary>
/// The tile metadata DUNGN needs (README §5.1), as DUNGN models it. A <c>CatalogueTileSource</c> (M3) fills it from
/// ASSET A3 descriptors; <see cref="PlaceholderTileSource"/> from the measured pack dimensions.
/// </summary>
public sealed record TileGeometry
{
    public required TileAnchor Anchor { get; init; }

    /// <summary>Edge state this piece realises: <see cref="EdgeKind.Wall"/> for wall-class pieces, an opening kind, or None (floors).</summary>
    public required EdgeKind Serves { get; init; }

    /// <summary>Half-edge arms at rotation 0, as <see cref="Dir"/> bits relative to the origin (<c>tile.covers</c>).</summary>
    public byte Covers { get; init; }

    /// <summary>Allowed quarter turns, bit q = rotation q allowed (<c>tile.rotations</c>).</summary>
    public byte RotationMask { get; init; } = 0b1111;

    /// <summary>False for one-sided pieces (inset, shelves, scaffold): front (+Z) must face the owning room (<c>tile.faces</c>).</summary>
    public bool TwoSided { get; init; } = true;

    /// <summary>A one-level ramp (stairs) rising towards −Z at rotation 0 (A3 measured convention, <c>walk.kind: ramp</c>).</summary>
    public bool Ramp { get; init; }

    /// <summary>A ceiling tile (cell slot, anchored 4 m up): no walk surface, its own layer (renderers hide it from above).</summary>
    public bool Ceiling { get; init; }

    /// <summary>Walk surface height above the slot's level base, metres (<c>tile.walk</c>).</summary>
    public double WalkHeightM { get; init; }

    public required Aabb Bounds { get; init; }

    /// <summary>Origin offset from the slot anchor at rotation 0, metres (A3 <c>anchor.offset_m</c>; stairs: [0, 0, −2]).</summary>
    public double AnchorX { get; init; }

    public double AnchorY { get; init; }

    public double AnchorZ { get; init; }

    /// <summary>A wall-mounted piece (ASSET <c>mount</c>).</summary>
    public bool Mount { get; init; }

    /// <summary>
    /// Mount anchor: true = origin at the wall face (torches), false = on the wall's centre line (banners, <c>edge_mid</c>).
    /// +Z into the room.
    /// </summary>
    public bool MountAtWallFace { get; init; } = true;

    /// <summary>Height of the mounted origin above the floor (A3 <c>mount.height_m</c>; 0 is valid: banners hang from their own origin).</summary>
    public double MountHeightM { get; init; }

    /// <summary>Emitter (ASSET <c>light</c>): radius in m, 0 = no light; position relative to the origin.</summary>
    public double LightRadiusM { get; init; }

    public double LightX { get; init; }

    public double LightY { get; init; }

    public double LightZ { get; init; }

    /// <summary>Placeholder visuals only (empty for catalogue assets): boxes the viewer draws.</summary>
    public IReadOnlyList<Aabb> Boxes { get; init; } = [];

    /// <summary>
    /// Collision (ASSET §5.6, revision 35), asset frame at rotation 0: the source of the walk raster (D7, one truth for
    /// collision). Floors are walkable surfaces (box tops, ramps); walls and obstacles block; doors are openable.
    /// </summary>
    public IReadOnlyList<Collider> Colliders { get; init; } = [];

    /// <summary>
    /// ASSET <c>blocking</c> (props): false = walk-through (banners, candles, keys); true = its colliders block; null =
    /// unknown (placeholders, old catalogues): the walk grid falls back to the prop's footprint.
    /// </summary>
    public bool? Blocking { get; init; }
}

/// <summary>ASSET collider roles (§5.6).</summary>
public enum ColliderRole : byte
{
    Floor,
    Wall,
    Obstacle,
    Door,
}

/// <summary>
/// One collider in the asset frame: an axis-aligned box (cylinders become their bounding box), or, for a floor ramp, the
/// walk surface's centre line <c>From → To</c> with its horizontal <c>Width</c> across (<see cref="Box"/> is then its bounds).
/// </summary>
public readonly record struct Collider(ColliderRole Role, Aabb Box, bool IsRamp = false, double Fx = 0, double Fy = 0, double Fz = 0,
    double Tx = 0, double Ty = 0, double Tz = 0, double Width = 0, Obb Obb = default);

/// <summary>
/// An upright oriented box (ASSET format rev 55, <c>shape: obb</c>): centre, half extents along its own axes (x along, y up,
/// z across) and its local +x as a unit vector (Ax, Az) in the xz plane; local +z is (−Az, Ax). No angle anywhere: only + − ×
/// on stored values (D4/D7). <see cref="IsSet"/> false = not an obb (the collider is its <see cref="Collider.Box"/>).
/// </summary>
public readonly record struct Obb(double Cx, double Cy, double Cz, double Hx, double Hy, double Hz, double Ax, double Az)
{
    public bool IsSet => Hx > 0;

    /// <summary>The axis-aligned bounds of the box.</summary>
    public Aabb Bounds()
    {
        double ex = Math.Abs(Ax) * Hx + Math.Abs(Az) * Hz, ez = Math.Abs(Az) * Hx + Math.Abs(Ax) * Hz;
        return new Aabb(Cx - ex, Cy - Hy, Cz - ez, Cx + ex, Cy + Hy, Cz + ez);
    }

    /// <summary>Strictly inside the footprint (the rotated rectangle), faces excluded.</summary>
    public bool Contains2D(double x, double z)
    {
        double dx = x - Cx, dz = z - Cz;
        double u = dx * Ax + dz * Az, w = -dx * Az + dz * Ax;
        return Math.Abs(u) < Hx && Math.Abs(w) < Hz;
    }

    /// <summary>
    /// The footprint overlaps the open rectangle [x0, x1] × [z0, z1] (interiors intersect; touching edges do not count —
    /// ASSET 11-obb-colliders.md, "strict interior overlap"). Separating axis test over the 4 axes of the two rectangles.
    /// </summary>
    public bool OverlapsRect(double x0, double z0, double x1, double z1)
    {
        double rx = (x1 - x0) / 2, rz = (z1 - z0) / 2, dx = Cx - (x0 + x1) / 2, dz = Cz - (z0 + z1) / 2;
        // World axes: the obb's projected half extent against the rectangle's.
        double ex = Math.Abs(Ax) * Hx + Math.Abs(Az) * Hz, ez = Math.Abs(Az) * Hx + Math.Abs(Ax) * Hz;
        if (Math.Abs(dx) >= ex + rx || Math.Abs(dz) >= ez + rz)
        {
            return false;
        }

        // The obb's axes: the rectangle's projected half extent against the obb's.
        double du = dx * Ax + dz * Az, dw = -dx * Az + dz * Ax;
        double pu = rx * Math.Abs(Ax) + rz * Math.Abs(Az), pw = rx * Math.Abs(Az) + rz * Math.Abs(Ax);
        return Math.Abs(du) < Hx + pu && Math.Abs(dw) < Hz + pw;
    }

    /// <summary>Rotated about +Y by the quarter turn (cr, sr) used for pieces (x' = x·cr + z·sr, z' = −x·sr + z·cr), then moved.</summary>
    public Obb Placed(double cr, double sr, double tx, double ty, double tz) => this with
    {
        Cx = tx + Cx * cr + Cz * sr,
        Cy = ty + Cy,
        Cz = tz - Cx * sr + Cz * cr,
        Ax = Ax * cr + Az * sr,
        Az = -Ax * sr + Az * cr,
    };
}

/// <summary>
/// <see cref="Class"/>: dressing class (ASSET <c>class:</c> tag) for <see cref="SlotKind.Free"/> /
/// <see cref="SlotKind.WallMount"/> queries, else null.
/// </summary>
public readonly record struct TileQuery(SlotKind Slot, EdgeKind Edge, string Theme, RoomRole Role, string Class = null);

public sealed record TileChoice(string AssetId, int Rev, double Weight, TileGeometry Geometry);

/// <summary>DUNGN's tile-query interface (README §5): "edge pieces of theme keep whose connector is door, for a guard room".</summary>
public interface ITileSource
{
    /// <summary>Catalogue version the choices come from (0 = placeholders); part of the bundle identity.</summary>
    int CatalogueVersion { get; }

    /// <summary>Candidates in a deterministic order; the placer filters them by covers and rotation.</summary>
    IReadOnlyList<TileChoice> Query(in TileQuery q);
}
