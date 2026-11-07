using Mmorpg.Dungn.Grid;

namespace Mmorpg.Dungn.Tiles;

/// <summary>
/// Boxes at the measured Dungeon Pack dimensions (README §2, §2.1): what the pipeline and every check run on before
/// ASSET A3 publishes tile descriptors. Themes swap floor and wall ids; role is ignored.
/// </summary>
public sealed class PlaceholderTileSource : ITileSource
{
    private const double H = 4.0;    // wall height = level height
    private const double T = 0.5;    // half wall thickness
    private const double Post = 1.0; // doorway post width (opening 2 m)

    private static readonly byte Ew = (byte)(Dirs.Bit(Dir.E) | Dirs.Bit(Dir.W));

    private readonly Dictionary<(SlotKind, EdgeKind), TileChoice[]> _table;

    public PlaceholderTileSource()
    {
        Aabb wall = new(-2, 0, -T, 2, H, T);
        Aabb[] doorway = [new(-2, 0, -T, -Post, H, T), new(Post, 0, -T, 2, H, T), new(-Post, 3, -T, Post, H, T)];

        TileChoice floor = Choice("ph.floor", TileAnchor.CellCentre, EdgeKind.None, 0, [new(-2, -0.1, -2, 2, 0.05, 2)], walk: 0.05);
        TileChoice full = Choice("ph.wall", TileAnchor.EdgeMid, EdgeKind.Wall, Ew, [wall], rotations: 0b0101 | 0b1010);
        TileChoice half = Choice("ph.wall_half", TileAnchor.EdgeMid, EdgeKind.Wall, Dirs.Bit(Dir.E), [new(0, 0, -T, 2, H, T)]);
        TileChoice corner = Choice(
            "ph.wall_corner",
            TileAnchor.Vertex,
            EdgeKind.Wall,
            (byte)(Dirs.Bit(Dir.W) | Dirs.Bit(Dir.S)),
            [new(-2, 0, -T, T, H, T), new(-T, 0, T, T, H, 2)]);
        TileChoice tsplit = Choice(
            "ph.wall_tsplit",
            TileAnchor.Vertex,
            EdgeKind.Wall,
            (byte)(Ew | Dirs.Bit(Dir.S)),
            [wall, new(-T, 0, T, T, H, 2)]);
        TileChoice cross = Choice(
            "ph.wall_crossing",
            TileAnchor.Vertex,
            EdgeKind.Wall,
            0b1111,
            [wall, new(-T, 0, T, T, H, 2), new(-T, 0, -2, T, H, -T)],
            rotations: 0b0001);
        TileChoice door = Choice("ph.wall_doorway", TileAnchor.EdgeMid, EdgeKind.Door, Ew, doorway);
        TileChoice gate = Choice("ph.wall_gated", TileAnchor.EdgeMid, EdgeKind.Gate, Ew, [.. doorway, new(-Post, 0, -0.1, Post, 3, 0.1)]);
        // The portcullis bar fills the opening: a door collider (openable), as the kit's wall_gated (catalogue 44).
        gate = gate with
        {
            Geometry = gate.Geometry with
            {
                Colliders = [.. doorway.Select(b => new Collider(ColliderRole.Wall, b)), new Collider(ColliderRole.Door, new Aabb(-Post, 0, -0.1, Post, 3, 0.1))],
            },
        };
        TileChoice arch = Choice("ph.wall_arched", TileAnchor.EdgeMid, EdgeKind.Arch, Ew, [new(-2, 0, -T, -1.5, H, T), new(1.5, 0, -T, 2, H, T), new(-1.5, 3.5, -T, 1.5, H, T)]);
        TileChoice window = Choice("ph.wall_window", TileAnchor.EdgeMid, EdgeKind.Window, Ew, [new(-2, 0, -T, -1, H, T), new(1, 0, -T, 2, H, T), new(-1, 0, -T, 1, 1.5, T), new(-1, 3, -T, 1, H, T)]);
        TileChoice secret = Choice("ph.wall_cracked", TileAnchor.EdgeMid, EdgeKind.Secret, Ew, [wall]);

        // Stair ramp, 8 steps of 0.5 m rising 4 m towards −Z (N) at rotation 0 (stairs_modular: 4 m rise over 4 m).
        var steps = new Aabb[8];
        for (int k = 0; k < 8; k++)
        {
            steps[k] = new Aabb(-2, 0, 2 - 0.5 * (k + 1), 2, 0.5 * (k + 1), 2 - 0.5 * k);
        }

        TileChoice stairs = Choice("ph.stairs", TileAnchor.CellCentre, EdgeKind.None, 0, steps);
        // Collision: one ramp surface rising 4 m from the +Z edge to the −Z edge, 4 m wide.
        var ramp = new Collider(ColliderRole.Floor, new Aabb(-2, 0, -2, 2, 4, 2), true, 0, 0, 2, 0, 4, -2, 4);
        stairs = stairs with { Geometry = stairs.Geometry with { Ramp = true, Colliders = [ramp] } };

        _table = new Dictionary<(SlotKind, EdgeKind), TileChoice[]>
        {
            [(SlotKind.Cell, EdgeKind.None)] = [floor],
            [(SlotKind.Edge, EdgeKind.Wall)] = [full, half],
            [(SlotKind.Vertex, EdgeKind.Wall)] = [corner, tsplit, cross],
            [(SlotKind.Edge, EdgeKind.Door)] = [door],
            [(SlotKind.Edge, EdgeKind.Gate)] = [gate],
            [(SlotKind.Edge, EdgeKind.Arch)] = [arch],
            [(SlotKind.Edge, EdgeKind.Window)] = [window],
            [(SlotKind.Edge, EdgeKind.Secret)] = [secret],
            [(SlotKind.Stair, EdgeKind.None)] = [stairs],
            [(SlotKind.Vertex, EdgeKind.None)] = [Choice("ph.pillar_structure", TileAnchor.Vertex, EdgeKind.None, 0, [new(-0.75, 0, -0.75, 0.75, H, 0.75)])],
            [(SlotKind.Cell, EdgeKind.Wall)] = [Diagonal()],
            [(SlotKind.Ceiling, EdgeKind.None)] = [Ceiling("ph.ceiling", [new(-2, 3.95, -2, 2, 4.1, 2)])],
            // A broken ceiling: the slab with a 1.5 m hole in its middle.
            [(SlotKind.CeilingBroken, EdgeKind.None)] = [Ceiling("ph.ceiling_broken",
                [new(-2, 3.95, -2, 2, 4.1, -0.75), new(-2, 3.95, 0.75, 2, 4.1, 2), new(-2, 3.95, -0.75, -0.75, 4.1, 0.75), new(0.75, 3.95, -0.75, 2, 4.1, 0.75)])],
            // A pit edge: the floor kept to z = +0.6, solid down to the level below, as catalogue 67's piece.
            [(SlotKind.PitEdge, EdgeKind.None)] = [Choice("ph.floor_pit_edge", TileAnchor.CellCentre, EdgeKind.None, 0, [new(-2, -3.95, -2, 2, 0.05, 0.6)], walk: 0.05)],
        };

        // Themes swap pieces, never geometry classes: same slots, same covers, other ids (A3: theme:keep|mine|quarters).
        _themed = new Dictionary<(SlotKind, EdgeKind, string), TileChoice[]>
        {
            [(SlotKind.Cell, EdgeKind.None, "mine")] = [floor with { AssetId = "ph.floor_dirt" }],
            [(SlotKind.Cell, EdgeKind.None, "quarters")] = [floor with { AssetId = "ph.floor_wood" }],
            [(SlotKind.Edge, EdgeKind.Wall, "mine")] = [full with { AssetId = "ph.wall_scaffold" }, half with { AssetId = "ph.wall_half_scaffold" }],
        };

        // Dressing at the measured pack sizes (catalogue 5 bounds, README §2). Origin: floor centre; wall mounts: at the
        // wall face, +Z into the room. Mount heights and lights are placeholders until A3's `mount` / `light`.
        _props = new Dictionary<string, TileChoice>(StringComparer.Ordinal)
        {
            ["barrel"] = Prop("ph.barrel_small", 1.0, 1.02, 1.0),
            ["crate"] = Prop("ph.crate_large", 2.0, 0.8, 1.4),
            ["keg"] = Prop("ph.keg", 1.8, 2.05, 2.0),
            ["table"] = Prop("ph.table_medium", 2.0, 1.0, 2.0),
            ["table_long"] = Prop("ph.table_long", 2.0, 1.0, 4.0),
            ["chair"] = Prop("ph.chair", 0.75, 1.23, 0.75),
            ["bed"] = Prop("ph.bed_a_single", 2.0, 1.0, 3.0),
            ["trunk"] = Prop("ph.trunk_large", 1.5, 1.0, 1.3),
            ["bookcase"] = Prop("ph.bookcase_single", 2.0, 3.0, 0.5),
            ["chest"] = Prop("ph.chest", 1.7, 1.3, 1.45),
            ["chest_large"] = Prop("ph.chest_large", 2.2, 1.3, 1.85),
            ["coins"] = Prop("ph.coin_stack_medium", 1.0, 0.64, 1.0),
            ["pillar"] = Prop("ph.pillar", 1.5, 4.0, 1.5),
            ["rubble"] = Prop("ph.rubble", 1.5, 0.6, 1.5),
            ["clutter"] = Prop("ph.box_small", 0.8, 0.8, 0.8),
            ["tableware"] = Prop("ph.plate", 0.4, 0.1, 0.4),
            ["candles"] = Prop("ph.candle_triple", 0.5, 0.87, 0.4, light: 3, lightY: 1.0),
            ["rocks_gold"] = Prop("ph.rocks_gold", 2.84, 1.6, 2.74),
            ["pickaxes"] = Prop("ph.bucket_pickaxes", 1.25, 1.39, 1.13),
            ["torch"] = Mount("ph.torch_mounted", 0.55, 1.06, 0.62, height: 2.0, light: 8, lightY: 0.8, lightZ: 0.4),
            ["banner"] = Mount("ph.banner", 1.5, 3.2, 0.31, height: 0.5),
            ["shield"] = Mount("ph.sword_shield", 2.23, 1.67, 0.34, height: 1.6),
        };
    }

    private readonly Dictionary<(SlotKind, EdgeKind, string), TileChoice[]> _themed;
    private readonly Dictionary<string, TileChoice> _props;

    public int CatalogueVersion => 0;

    public IReadOnlyList<TileChoice> Query(in TileQuery q)
    {
        if (q.Slot is SlotKind.Free or SlotKind.WallMount)
        {
            return q.Class != null && _props.TryGetValue(q.Class, out TileChoice p) && p.Geometry.Mount == (q.Slot == SlotKind.WallMount) ? [p] : [];
        }

        // The placeholder cave is the placeholder mine (same fallback as the kit).
        string theme = Params.DungeonParams.FallbackTheme(q.Theme) ?? q.Theme;
        if (_themed.TryGetValue((q.Slot, q.Edge, theme), out TileChoice[] t))
        {
            return t;
        }

        return _table.TryGetValue((q.Slot, q.Edge), out TileChoice[] c) ? c : [];
    }

    private static TileChoice Prop(string id, double w, double h, double d, double light = 0, double lightY = 0)
    {
        var box = new Aabb(-w / 2, 0, -d / 2, w / 2, h, d / 2);
        return new TileChoice(id, 1, 1.0, new TileGeometry
        {
            Anchor = TileAnchor.CellCentre,
            Serves = EdgeKind.None,
            Bounds = box,
            Boxes = [box],
            LightRadiusM = light,
            LightY = lightY,
        });
    }

    private static TileChoice Mount(string id, double w, double h, double d, double height, double light = 0, double lightY = 0, double lightZ = 0)
    {
        var box = new Aabb(-w / 2, 0, 0, w / 2, h, d);
        return new TileChoice(id, 1, 1.0, new TileGeometry
        {
            Anchor = TileAnchor.EdgeMid,
            Serves = EdgeKind.None,
            Bounds = box,
            Boxes = [box],
            Mount = true,
            MountHeightM = height,
            LightRadiusM = light,
            LightY = lightY,
            LightZ = lightZ,
        });
    }

    /// <summary>Placeholder ceiling: slabs at 4 m (no anchor offset), no colliders (nothing walks on a ceiling).</summary>
    private static TileChoice Ceiling(string id, Aabb[] boxes)
    {
        Aabb bounds = boxes.Aggregate(Aabb.Union);
        return new TileChoice(id, 1, 1.0, new TileGeometry
        {
            Anchor = TileAnchor.CellCentre,
            Serves = EdgeKind.None,
            Bounds = bounds,
            Boxes = boxes,
            Colliders = [],
            Ceiling = true,
        });
    }

    /// <summary>
    /// Placeholder diagonal wall: one obb (rev 55 convention) from (+2, −2) to (−2, +2), 0.5 m thick, as wall_diagonal's core;
    /// its box is the obb's bounds (coverage / AABB checks), the raster uses the obb.
    /// </summary>
    private static TileChoice Diagonal()
    {
        double r2 = Math.Sqrt(0.5);
        var obb = new Obb(0, H / 2, 0, 2.83, H / 2, 0.25, r2, -r2);
        Aabb bounds = obb.Bounds();
        var g = new TileGeometry
        {
            Anchor = TileAnchor.CellCentre,
            Serves = EdgeKind.Wall,
            Covers = 0,
            RotationMask = 0b0011,
            Bounds = bounds,
            Boxes = [bounds],
            Colliders = [new Collider(ColliderRole.Wall, bounds, Obb: obb)],
        };
        return new TileChoice("ph.wall_diagonal", 1, 1.0, g);
    }

    private static TileChoice Choice(
        string id,
        TileAnchor anchor,
        EdgeKind serves,
        byte covers,
        Aabb[] boxes,
        byte rotations = 0b1111,
        double walk = 0)
    {
        Aabb bounds = boxes[0];
        for (int k = 1; k < boxes.Length; k++)
        {
            bounds = Aabb.Union(bounds, boxes[k]);
        }

        var g = new TileGeometry
        {
            Anchor = anchor,
            Serves = serves,
            Covers = covers,
            RotationMask = rotations,
            WalkHeightM = walk,
            Bounds = bounds,
            Boxes = boxes,
            // Placeholder collision = its boxes (ASSET §5.6 roles): a floor slab is a floor; everything else is wall (lintels
            // above 2 m leave the passage free under them, as in the kit's measured colliders).
            Colliders = [.. boxes.Select(b => new Collider(walk > 0 && anchor == TileAnchor.CellCentre ? ColliderRole.Floor : ColliderRole.Wall, b))],
        };
        return new TileChoice(id, 1, 1.0, g);
    }
}
