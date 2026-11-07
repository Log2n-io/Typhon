using Mmorpg.Asset;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Params;
using Mmorpg.Dungn.Layout;
using AssetAabb = Mmorpg.Asset.Aabb;

namespace Mmorpg.Dungn.Tiles;

/// <summary>
/// The Dungeon Pack through ASSET's C# reader (README §5; ASSET_FORMAT §5.4 tile block, A3). Answers the same queries as
/// <see cref="PlaceholderTileSource"/>, so the swap is mechanical:
/// <list type="bullet">
/// <item><b>Cells</b>: one-cell floors (footprint [1,1,1], walk flat) by theme — keep = <c>class:floor_stone</c>, mine =
/// <c>floor_dirt</c>, quarters = <c>floor_wood</c>; <c>state:plain</c> weighted over broken / decorated.</item>
/// <item><b>Edges</b>: wall-class = edge pieces with no <c>opening</c> and class <c>wall_plain</c> / <c>wall_deco</c> /
/// <c>wall_pillar</c> (deco and pillar lighter); openings by <c>opening</c> (door / gate / window / arch); secret = a
/// full <c>class:wall_broken</c> piece in <c>state:plain</c> (the cracked wall). One-sided pieces (<c>faces: +z</c>)
/// keep their front into the room.</item>
/// <item><b>Vertices</b>: joints = <c>class:wall_plain</c> vertex pieces with ≥ 2 full-length (2 m) arms; pillars =
/// <c>class:pillar</c> vertex pieces with no covers.</item>
/// <item><b>Stairs</b>: <c>multi</c> pieces with a ramp walk, footprint [1,1,2] and at most a cell wide (rails that reach
/// into the side walls are excluded: <c>side_overlap_m</c> &gt; 0).</item>
/// <item><b>Dressing</b>: DUNGN's recipe classes → kit ids (a data table here until recipes move to CODEX), with
/// <c>mount</c> and <c>light</c> from the descriptors.</item>
/// </list>
/// Everything is filtered by <c>theme:</c>; candidates come in ordinal id order (the catalogue's), so choices are deterministic.
/// </summary>
public sealed class CatalogueTileSource : ITileSource
{
    private readonly Dictionary<(SlotKind, EdgeKind, string), List<TileChoice>> _table = [];
    private readonly Dictionary<(string Class, string Theme), List<TileChoice>> _props = [];
    private readonly Dictionary<(string Class, string Theme, bool Mount), TileChoice[]> _propsBySlot = [];

    /// <summary>Recipe class → kit asset ids (variants are alternatives, picked by the dresser's stream).</summary>
    /// <summary>Prop classes that dress every theme regardless of the asset's <c>theme:</c> tags.</summary>
    public static readonly IReadOnlySet<string> NeutralProps = new HashSet<string>(StringComparer.Ordinal) { "rubble" };

    public static readonly IReadOnlyDictionary<string, string[]> PropIds = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["barrel"] = ["kk.dungeon.barrel_small", "kk.dungeon.barrel_large", "kk.dungeon.barrel_large_decorated", "kk.dungeon.barrel_small_stack"],
        ["crate"] = ["kk.dungeon.crate_large", "kk.dungeon.crate_small", "kk.dungeon.crates_stacked", "kk.dungeon.crate_large_decorated"],
        ["keg"] = ["kk.dungeon.keg", "kk.dungeon.keg_decorated"],
        ["table"] = ["kk.dungeon.table_medium", "kk.dungeon.table_medium_tablecloth", "kk.dungeon.table_round_medium", "kk.dungeon.table_medium_broken"],
        ["table_long"] = ["kk.dungeon.table_long", "kk.dungeon.table_long_tablecloth", "kk.dungeon.table_long_decorated_a",
            "kk.dungeon.table_long_decorated_b", "kk.dungeon.table_long_tablecloth_decorated_a", "kk.dungeon.table_long_broken"],
        ["chair"] = ["kk.dungeon.chair", "kk.dungeon.stool", "kk.dungeon.stool_round", "kk.dungeon.bench"],
        ["bed"] = ["kk.dungeon.bed_a_single", "kk.dungeon.bed_b_single", "kk.dungeon.bed_frame", "kk.dungeon.bed_a_double", "kk.dungeon.bed_decorated",
            "kk.dungeon.bed_floor"],
        ["trunk"] = ["kk.dungeon.trunk_large_a", "kk.dungeon.trunk_large_b", "kk.dungeon.trunk_medium_a"],
        ["bookcase"] = ["kk.dungeon.bookcase_single", "kk.dungeon.bookcase_single_decorateda", "kk.dungeon.bookcase_single_decoratedb",
            "kk.dungeon.bookcase_double", "kk.dungeon.bookcase_double_decorateda", "kk.dungeon.bookcase_double_decoratedb"],
        ["chest"] = ["kk.dungeon.chest"],
        ["chest_large"] = ["kk.dungeon.chest_large", "kk.dungeon.chest_large_gold", "kk.dungeon.chest_gold"],
        ["coins"] = ["kk.dungeon.coin_stack_medium", "kk.dungeon.coin_stack_small", "kk.dungeon.coin_stack_large"],
        ["pillar"] = ["kk.dungeon.column"],
        ["candles"] = ["kk.dungeon.candle_triple", "kk.dungeon.candle_lit", "kk.dungeon.candle_thin_lit"],
        ["rocks_gold"] = ["kk.dungeon.rocks_gold", "kk.dungeon.rocks", "kk.dungeon.rocks_decorated"],
        ["pickaxes"] = ["kk.dungeon.bucket_pickaxes"],
        // Small storage along walls (V1 dressing variety).
        ["clutter"] = ["kk.dungeon.box_small", "kk.dungeon.box_small_decorated", "kk.dungeon.box_stacked", "kk.dungeon.box_large", "kk.dungeon.bucket"],
        // On tables only (FreeFlags.OnTop).
        ["tableware"] = ["kk.dungeon.plate", "kk.dungeon.plate_food_a", "kk.dungeon.plate_food_b", "kk.dungeon.plate_stack", "kk.dungeon.bottle_a_brown",
            "kk.dungeon.bottle_b_green", "kk.dungeon.bottle_c_brown", "kk.dungeon.book_brown", "kk.dungeon.book_tan", "kk.dungeon.candle",
            "kk.dungeon.candle_melted", "kk.dungeon.key", "kk.dungeon.coin"],
        ["torch"] = ["kk.dungeon.torch_mounted"],
        ["banner"] = ["kk.dungeon.banner_patterna_red", "kk.dungeon.banner_patternb_blue", "kk.dungeon.banner_brown"],
        ["shield"] = ["kk.dungeon.sword_shield"],
        // Debris under a broken ceiling: low and wide (0.81 m high, 2.15 × 1.86 m). rubble_half / rubble_large are 3.5 m wall
        // collapses: under a 1–2 m hole they read as a monolith (DUNGN V1).
        ["rubble"] = ["kk.dungeon.rocks_small"],
    };

    private static readonly string[] Canonical =
    [
        "wall", "wall_half", "wall_half_endcap", "wall_corner", "wall_tsplit", "wall_crossing", "wall_doorway", "wall_gated",
        "wall_arched", "wall_window_open", "wall_cracked", "floor_tile_large", "floor_dirt_large", "floor_wood_large", "pillar",
        "stairs_narrow", "wall_scaffold", "wall_doorway_scaffold", "wall_corner_scaffold",
    ];

    private CatalogueTileSource(int version)
    {
        CatalogueVersion = version;
    }

    public int CatalogueVersion { get; }

    /// <summary>Asset ids a recipe class or slot asks for that the catalogue does not have: kit gaps (report §missing pieces).</summary>
    public List<string> Missing { get; } = [];

    /// <summary>
    /// Grid pieces present in the catalogue but not placed, with the reason (the <c>dungn kit</c> report; not a failure):
    /// sloped walls, stairs that do not climb −z or overlap their side walls, floors whose colliders leave holes. Pieces
    /// that simply serve no DUNGN slot (dressing, other packs' kinds) are not listed.
    /// </summary>
    public SortedSet<string> Excluded { get; } = new(StringComparer.Ordinal);

    public static async Task<CatalogueTileSource> LoadAsync(IAssetSource source, int version = 0, CancellationToken ct = default)
    {
        AssetCatalogue cat = await AssetCatalogue.LoadAsync(source, version).ConfigureAwait(false);
        var src = new CatalogueTileSource(cat.Version);
        // The Dungeon Pack, plus the cave walls and joints (pack:forest, theme:cave, catalogue 54).
        List<CatalogueAsset> dungeon = [.. cat.Query(new AssetQuery { Tags = ["pack:dungeon"] }),
            .. cat.Query(new AssetQuery { Tags = ["theme:cave", "class:wall_cave"] }).Where(a => !a.HasTag("pack:dungeon"))];
        // Descriptors fetched concurrently (one round trip each over HTTP), then stored in catalogue order.
        AssetDescriptor[] fetched = await Task.WhenAll(dungeon.Select(a => cat.DescriptorAsync(a.Id, ct))).ConfigureAwait(false);
        var descriptors = new Dictionary<string, AssetDescriptor>(StringComparer.Ordinal);
        for (int k = 0; k < dungeon.Count; k++)
        {
            descriptors[dungeon[k].Id] = fetched[k];
        }

        foreach (CatalogueAsset a in dungeon)
        {
            src.AddGridPiece(a, descriptors[a.Id]);
        }

        src.PreferRealSecrets();

        foreach ((string cls, string[] ids) in PropIds)
        {
            foreach (string id in ids)
            {
                if (!descriptors.TryGetValue(id, out AssetDescriptor d))
                {
                    src.Missing.Add($"{cls}: {id}");
                    continue;
                }

                CatalogueAsset a = cat.Get(id);
                if (a.Bounds == null)
                {
                    src.Missing.Add($"{cls}: {id} (no bounds: the dressing and AABB checks could not see it)");
                    continue;
                }

                TileChoice c = Prop(a, d);
                // Theme-neutral classes (fallen ceiling debris is rock in any theme) go to every theme, whatever the asset's tags.
                foreach (string theme in NeutralProps.Contains(cls) ? Params.DungeonParams.Themes : DungeonThemes(a))
                {
                    src.Props(cls, theme).Add(c);
                }
            }
        }

        // Free / wall-mount lists split once (the dresser queries them per slot).
        foreach (((string cls, string theme), List<TileChoice> list) in src._props)
        {
            src._propsBySlot[(cls, theme, false)] = [.. list.Where(c => !c.Geometry.Mount)];
            src._propsBySlot[(cls, theme, true)] = [.. list.Where(c => c.Geometry.Mount)];
        }

        src.CheckSlots();
        return src;
    }

    /// <summary>
    /// Every slot the generator can ask for must have a piece in every theme (half walls and 2-, 3-, 4-arm joints
    /// included); an empty one is a kit gap, listed in <see cref="Missing"/> so <c>dungn kit</c> fails on it. Arches are
    /// optional: without an open arch piece in a theme, the generator places doors there.
    /// </summary>
    private void CheckSlots()
    {
        (SlotKind, EdgeKind)[] required =
        [
            (SlotKind.Cell, EdgeKind.None), (SlotKind.Edge, EdgeKind.Wall), (SlotKind.Edge, EdgeKind.Door), (SlotKind.Edge, EdgeKind.Gate),
            (SlotKind.Edge, EdgeKind.Secret), (SlotKind.Edge, EdgeKind.Window), (SlotKind.Vertex, EdgeKind.Wall),
            (SlotKind.Vertex, EdgeKind.None), (SlotKind.Stair, EdgeKind.None),
        ];
        foreach (string theme in DungeonParams.Themes)
        {
            foreach ((SlotKind slot, EdgeKind edge) in required)
            {
                if (!_table.TryGetValue((slot, edge, theme), out List<TileChoice> list) || list.Count == 0)
                {
                    Missing.Add($"{theme}: no {slot} {edge} piece");
                }
            }

            List<TileChoice> walls = _table.GetValueOrDefault((SlotKind.Edge, EdgeKind.Wall, theme)) ?? [];
            if (!walls.Any(c => Dirs.Count(c.Geometry.Covers) == 1))
            {
                Missing.Add($"{theme}: no half wall");
            }

            List<TileChoice> joints = _table.GetValueOrDefault((SlotKind.Vertex, EdgeKind.Wall, theme)) ?? [];
            foreach (int arms in new[] { 2, 3, 4 })
            {
                if (!joints.Any(c => Dirs.Count(c.Geometry.Covers) == arms))
                {
                    Missing.Add($"{theme}: no {arms}-arm joint");
                }
            }
        }
    }

    /// <summary>What each slot query can return, per theme: the kit as DUNGN sees it (the <c>dungn kit</c> report).</summary>
    public IEnumerable<(string Key, IReadOnlyList<TileChoice> Choices)> Describe()
    {
        foreach (var kv in _table.OrderBy(kv => kv.Key.Item3, StringComparer.Ordinal).ThenBy(kv => kv.Key.Item1).ThenBy(kv => kv.Key.Item2))
        {
            yield return ($"{kv.Key.Item3,-9} {kv.Key.Item1,-7} {kv.Key.Item2}", kv.Value);
        }

        foreach (var kv in _props.OrderBy(kv => kv.Key.Theme, StringComparer.Ordinal).ThenBy(kv => kv.Key.Class, StringComparer.Ordinal))
        {
            yield return ($"{kv.Key.Theme,-9} prop    {kv.Key.Class}", kv.Value);
        }
    }

    public IReadOnlyList<TileChoice> Query(in TileQuery q)
    {
        if (q.Slot is SlotKind.Free or SlotKind.WallMount)
        {
            if (q.Class != null && _propsBySlot.TryGetValue((q.Class, q.Theme, q.Slot == SlotKind.WallMount), out TileChoice[] list) && list.Length > 0)
            {
                return list;
            }

            string pfb = Params.DungeonParams.FallbackTheme(q.Theme);
            return pfb != null ? Query(q with { Theme = pfb }) : [];
        }

        if (_table.TryGetValue((q.Slot, q.Edge, q.Theme), out List<TileChoice> c2) && c2.Count > 0)
        {
            return c2;
        }

        // The theme's fallback (cave → mine) for the slots its set lacks, except diagonal walls and pit edges.
        string fb = Params.DungeonParams.FallbackTheme(q.Theme);
        // Not for ceilings either: a rock cave has no beam ceiling (it stays open onto the dark).
        bool fallbackOk = fb != null && !(q.Slot == SlotKind.Cell && q.Edge == EdgeKind.Wall)
            && q.Slot is not (SlotKind.PitEdge or SlotKind.Ceiling or SlotKind.CeilingBroken);
        return fallbackOk ? Query(q with { Theme = fb }) : [];
    }

    private void AddGridPiece(CatalogueAsset a, AssetDescriptor d)
    {
        TileInfo t = d.Tile;
        if (t == null || a.Bounds is not AssetAabb b)
        {
            return;
        }

        string cls = Tag(a, "class:");
        string state = Tag(a, "state:") ?? "plain";
        string name = a.Id[(a.Id.LastIndexOf('.') + 1)..];
        if (name.EndsWith("_sloped", StringComparison.Ordinal))
        {
            Excluded.Add($"{a.Id}: sloped top (does not match the flat-topped kit)");
            return; // sloped-top walls do not match the flat-topped kit around them (DUNGN choice, report)
        }

        // Canonical pieces carry the look; variants (rocks, gated corners, inset shelves…) season it.
        double weight = Array.IndexOf(Canonical, name) >= 0 ? 1.0 : state == "plain" ? 0.3 : 0.1;
        byte covers = Covers(t.Covers);
        var geo = new TileGeometry
        {
            Anchor = t.AnchorAt switch { "edge_mid" => TileAnchor.EdgeMid, "vertex" => TileAnchor.Vertex, _ => TileAnchor.CellCentre },
            Serves = EdgeKind.None,
            Covers = covers,
            TwoSided = t.Faces != "+z",
            Ramp = t.Walk?.Kind == "ramp",
            WalkHeightM = t.Walk?.Kind == "flat" ? t.Walk.HeightM : 0,
            AnchorX = t.AnchorOffsetM.Count > 0 ? t.AnchorOffsetM[0] : 0,
            AnchorY = t.AnchorOffsetM.Count > 1 ? t.AnchorOffsetM[1] : 0,
            AnchorZ = t.AnchorOffsetM.Count > 2 ? t.AnchorOffsetM[2] : 0,
            Bounds = new Aabb(b.MinX, b.MinY, b.MinZ, b.MaxX, b.MaxY, b.MaxZ),
            Colliders = Colliders(d),
        };

        if (t.Slot == "multi" && geo.Ramp)
        {
            if (!ClimbsMinusZ(t))
            {
                Excluded.Add($"{a.Id}: stair climbs along {t.Walk.Axis} (DUNGN places stairs climbing −z)");
            }
            else if (t.SideOverlapM > 0)
            {
                Excluded.Add($"{a.Id}: stair rails reach {t.SideOverlapM} m into its side walls");
            }
        }

        foreach (string theme in DungeonThemes(a))
        {
            switch (t.Slot)
            {
                // A floor's colliders must cover its whole cell (floor, or an obstacle standing on it): a hole would be a
                // walk-grid hole (S2). floor_tile_large_rocks qualifies: its rocks are obstacles standing on the cell (S3).
                // Ceiling tiles (class:ceiling, anchored 4 m up): plain, or broken (catalogue 65, a ragged hole).
                case "cell" when cls == "ceiling":
                    Add(state == "broken" ? SlotKind.CeilingBroken : SlotKind.Ceiling, EdgeKind.None, theme, a, geo with { Ceiling = true }, 1.0);
                    break;

                // A diagonal wall (catalogue 68+): a cell piece across its cell, for chamfered room corners.
                case "cell" when a.HasTag("use:wall_diagonal"):
                    Add(SlotKind.Cell, EdgeKind.Wall, theme, a, geo with { Serves = EdgeKind.Wall }, weight);
                    break;

                // Pit edges (use:pit_edge, catalogue 67): floors only in part, never a plain floor. The corner piece (kept only in
                // its −x −z square) fits a cell touching a pit on two sides, which a 2 × 2 pit never makes: not used yet.
                case "cell" when a.HasTag("use:pit_edge"):
                    if (!a.HasTag("family:floor_tile_large_pit_corner"))
                    {
                        Add(SlotKind.PitEdge, EdgeKind.None, theme, a, geo, 1.0);
                    }

                    break;

                case "cell" when Footprint(t, 1, 1, 1) && t.Walk?.Kind == "flat" && FloorClassOf(theme) == cls && CoversCell(geo, a.Id):
                    // Floor variants (rocks, dark wood) cover a whole 4 m cell: rarer than wall variants, or rooms look strewn.
                    Add(SlotKind.Cell, EdgeKind.None, theme, a, geo, weight >= 1 ? 1.0 : 0.08);
                    break;

                // A secret door (use:secret_door) is never an ordinary door, whatever its opening says: wall_secret (catalogue
                // 63+, class:door, a swinging panel) and the wall_cracked stopgap (53+, slides down). The real one supersedes
                // the stopgap and the old wall_broken rule per theme (see PreferRealSecrets).
                case "edge" when a.HasTag("use:secret_door") && Dirs.Count(covers) == 2:
                    Add(SlotKind.Edge, EdgeKind.Secret, theme, a, geo with { Serves = EdgeKind.Secret }, 1.0);
                    if (cls == "door")
                    {
                        _realSecrets.Add(a.Id);
                    }

                    break;

                case "edge" when t.Opening != null:
                    EdgeKind open = t.Opening switch { "door" => EdgeKind.Door, "gate" => EdgeKind.Gate, "window" => EdgeKind.Window, _ => EdgeKind.Arch };
                    Add(SlotKind.Edge, open, theme, a, geo with { Serves = open }, weight);
                    break;

                case "edge" when cls == "wall_broken" && state == "plain" && Dirs.Count(covers) == 2:
                    Add(SlotKind.Edge, EdgeKind.Secret, theme, a, geo with { Serves = EdgeKind.Secret }, 1.0);
                    break;

                // Cave walls (catalogue 54): full-edge rock, up to 0.48 m past each vertex; the cave joints cap the seams.
                case "edge" when cls == "wall_cave" && Dirs.Count(covers) == 2:
                    Add(SlotKind.Edge, EdgeKind.Wall, theme, a, geo with { Serves = EdgeKind.Wall }, 1.0);
                    break;

                // A cave joint: a vertex cap with no arms (Serves Wall, Covers 0), placed on every vertex where cave walls meet.
                case "vertex" when cls == "wall_cave" && a.HasTag("use:joint"):
                    Add(SlotKind.Vertex, EdgeKind.Wall, theme, a, geo with { Serves = EdgeKind.Wall }, 1.0);
                    break;

                case "edge" when cls is "wall_plain" or "wall_deco" or "wall_pillar" && covers != 0:
                    Add(SlotKind.Edge, EdgeKind.Wall, theme, a, geo with { Serves = EdgeKind.Wall }, weight);
                    break;

                case "vertex" when cls == "wall_plain" && Dirs.Count(covers) >= 2 && FullArms(b):
                    Add(SlotKind.Vertex, EdgeKind.Wall, theme, a, geo with { Serves = EdgeKind.Wall }, weight);
                    break;

                case "vertex" when cls == "pillar" && covers == 0 && Math.Min(b.MaxX - b.MinX, b.MaxZ - b.MinZ) >= 1.0:
                    Add(SlotKind.Vertex, EdgeKind.None, theme, a, geo, weight);
                    break;

                // One-cell ramps climbing along local −z from 0 to one level (stairs_narrow): the convention TilePlacer's
                // stair rotation and the walk grid assume. Catalogue 44 corrected stairs_wall_left/right to climb along
                // ∓x; they pass every other test, so the axis must be checked, not implied by footprint and width.
                case "multi" when geo.Ramp && ClimbsMinusZ(t) && Footprint(t, 1, 1, 2) && t.SideOverlapM <= 0 && b.MaxX - b.MinX is >= 3.9 and <= 4.01:
                    Add(SlotKind.Stair, EdgeKind.None, theme, a, geo, weight);
                    break;
            }
        }
    }

    /// <summary>Secret-door pieces that are real doors (class:door, an opening panel), not a cracked-wall stopgap.</summary>
    private readonly HashSet<string> _realSecrets = new(StringComparer.Ordinal);

    /// <summary>Per theme: when a real secret door exists, it is the only secret piece (mmo-asset: it replaces the stopgap).</summary>
    private void PreferRealSecrets()
    {
        foreach (string theme in Params.DungeonParams.Themes)
        {
            if (_table.TryGetValue((SlotKind.Edge, EdgeKind.Secret, theme), out List<TileChoice> list) && list.Any(c => _realSecrets.Contains(c.AssetId)))
            {
                list.RemoveAll(c => !_realSecrets.Contains(c.AssetId));
            }
        }
    }

    private void Add(SlotKind slot, EdgeKind edge, string theme, CatalogueAsset a, TileGeometry geo, double weight)
    {
        if (!_table.TryGetValue((slot, edge, theme), out List<TileChoice> list))
        {
            _table[(slot, edge, theme)] = list = [];
        }

        list.Add(new TileChoice(a.Id, a.Rev, weight, geo));
    }

    private List<TileChoice> Props(string cls, string theme)
    {
        if (!_props.TryGetValue((cls, theme), out List<TileChoice> list))
        {
            _props[(cls, theme)] = list = [];
        }

        return list;
    }

    private static TileChoice Prop(CatalogueAsset a, AssetDescriptor d)
    {
        AssetAabb b = a.Bounds.Value; // LoadAsync lists a prop without bounds as missing, never builds it
        var geo = new TileGeometry
        {
            Anchor = d.Mount != null && d.Mount.Anchor != "wall_face" ? TileAnchor.EdgeMid : TileAnchor.CellCentre,
            Serves = EdgeKind.None,
            Bounds = new Aabb(b.MinX, b.MinY, b.MinZ, b.MaxX, b.MaxY, b.MaxZ),
            Mount = d.Mount != null,
            MountAtWallFace = d.Mount == null || d.Mount.Anchor == "wall_face",
            MountHeightM = d.Mount?.HeightM ?? 0,
            LightRadiusM = d.Light?.RadiusM ?? 0,
            LightX = d.Light?.X ?? 0,
            LightY = d.Light?.Y ?? 0,
            LightZ = d.Light?.Z ?? 0,
            Colliders = Colliders(d),
            Blocking = d.Blocking ?? a.Blocking,
        };
        return new TileChoice(a.Id, a.Rev, 1.0, geo);
    }

    private static string FloorClassOf(string theme) => theme switch
    {
        "mine" => "floor_dirt",
        "quarters" => "floor_wood",
        _ => "floor_stone",
    };

    /// <summary>A joint's arms are full half-edges (2 m) when its bounds reach ≥ 1.9 m from the origin on each covered axis.</summary>
    private static bool FullArms(AssetAabb b) => Math.Max(-b.MinX, b.MaxX) >= 1.9 && Math.Max(-b.MinZ, b.MaxZ) >= 1.9;

    /// <summary>
    /// True when the piece's colliders cover its 4 × 4 m cell on a 0.25 m raster (asset frame, cell-centred): every sample
    /// lies under a floor surface or an obstacle box. A piece without colliders, or with a hole, is listed in
    /// <see cref="Excluded"/>.
    /// </summary>
    private bool CoversCell(TileGeometry g, string id)
    {
        if (g.Colliders.Count == 0)
        {
            Excluded.Add($"{id}: no colliders");
            return false;
        }

        int holes = 0;
        for (int zi = 0; zi < 16; zi++)
        {
            for (int xi = 0; xi < 16; xi++)
            {
                double x = -2 + 0.125 + xi * 0.25;
                double z = -2 + 0.125 + zi * 0.25;
                bool covered = false;
                foreach (Collider c in g.Colliders)
                {
                    if (c.Obb.IsSet ? c.Obb.Contains2D(x, z) : x > c.Box.MinX && x < c.Box.MaxX && z > c.Box.MinZ && z < c.Box.MaxZ)
                    {
                        covered = true;
                        break;
                    }
                }

                holes += covered ? 0 : 1;
            }
        }

        if (holes > 0)
        {
            Excluded.Add($"{id}: colliders leave {holes} of 256 samples (0.25 m) of its cell uncovered");
        }

        return holes == 0;
    }

    /// <summary>ASSET §5.6 colliders → DUNGN colliders (asset frame). Unknown roles or shapes are skipped (rule 2).</summary>
    private static Collider[] Colliders(AssetDescriptor d)
    {
        var list = new List<Collider>(d.Colliders.Count);
        foreach (ColliderInfo c in d.Colliders)
        {
            ColliderRole? role = c.Role switch
            {
                "floor" => ColliderRole.Floor,
                "wall" => ColliderRole.Wall,
                "obstacle" => ColliderRole.Obstacle,
                "door" => ColliderRole.Door,
                _ => null,
            };
            if (role == null)
            {
                continue;
            }

            if (c.Shape == "ramp" && c.From.Count == 3 && c.To.Count == 3)
            {
                // Exact bounds: the width spreads across the centre line only (|dz|/len on x, |dx|/len on z).
                double dx = c.To[0] - c.From[0], dz = c.To[2] - c.From[2], len = Math.Max(1e-9, Math.Sqrt(dx * dx + dz * dz));
                double hx = c.Width / 2 * Math.Abs(dz) / len, hz = c.Width / 2 * Math.Abs(dx) / len;
                var box = new Aabb(
                    Math.Min(c.From[0], c.To[0]) - hx, Math.Min(c.From[1], c.To[1]), Math.Min(c.From[2], c.To[2]) - hz,
                    Math.Max(c.From[0], c.To[0]) + hx, Math.Max(c.From[1], c.To[1]), Math.Max(c.From[2], c.To[2]) + hz);
                list.Add(new Collider(role.Value, box, true, c.From[0], c.From[1], c.From[2], c.To[0], c.To[1], c.To[2], c.Width));
            }
            else if (c.Shape == "box" && c.Center.Count == 3 && c.Size.Count == 3)
            {
                list.Add(new Collider(role.Value, new Aabb(
                    c.Center[0] - c.Size[0] / 2, c.Center[1] - c.Size[1] / 2, c.Center[2] - c.Size[2] / 2,
                    c.Center[0] + c.Size[0] / 2, c.Center[1] + c.Size[1] / 2, c.Center[2] + c.Size[2] / 2)));
            }
            else if (c.Shape == "obb" && c.Center.Count == 3 && c.Half.Count == 3 && c.AxisX.Count == 2)
            {
                // Rev 55: an upright oriented box. Its Box is the bounds (coarse uses); the raster tests the rotated footprint.
                var obb = new Obb(c.Center[0], c.Center[1], c.Center[2], c.Half[0], c.Half[1], c.Half[2], c.AxisX[0], c.AxisX[1]);
                list.Add(new Collider(role.Value, obb.Bounds(), Obb: obb));
            }
            else if (c.Shape == "cylinder" && c.Center.Count == 3)
            {
                // Axis +Y, centre at mid-height (ASSET scripts/colliders.py); its bounding box is enough for a 0.5 m raster.
                double h2 = c.Height / 2;
                list.Add(new Collider(role.Value, new Aabb(
                    c.Center[0] - c.Radius, c.Center[1] - h2, c.Center[2] - c.Radius, c.Center[0] + c.Radius, c.Center[1] + h2, c.Center[2] + c.Radius)));
            }
        }

        return [.. list];
    }

    /// <summary>A ramp whose walk climbs along local −z, from its floor (0) to one level up (A3 <c>walk.axis/from_m/to_m</c>).</summary>
    private static bool ClimbsMinusZ(TileInfo t) =>
        t.Walk is { Kind: "ramp", Axis: "-z" } w && Math.Abs(w.FromM) < 0.05 && Math.Abs(w.ToM - t.LevelM) < 0.1;

    private static bool Footprint(TileInfo t, double w, double d, double levels) =>
        t.Footprint.Count == 3 && Math.Abs(t.Footprint[0] - w) < 1e-6 && Math.Abs(t.Footprint[1] - d) < 1e-6 && Math.Abs(t.Footprint[2] - levels) < 1e-6;

    private static IEnumerable<string> DungeonThemes(CatalogueAsset a)
    {
        foreach (string theme in Params.DungeonParams.Themes)
        {
            if (a.HasTag("theme:" + theme))
            {
                yield return theme;
            }
        }
    }

    private static string Tag(CatalogueAsset a, string ns)
    {
        foreach (string t in a.Tags)
        {
            if (t.StartsWith(ns, StringComparison.Ordinal))
            {
                return t[ns.Length..];
            }
        }

        return null;
    }

    /// <summary>A3 half-edge names → <see cref="Dir"/> bits: −x = W, +x = E, −z = N, +z = S.</summary>
    public static byte Covers(IReadOnlyList<string> covers)
    {
        byte m = 0;
        foreach (string c in covers)
        {
            m |= c switch
            {
                "-x" => Dirs.Bit(Dir.W),
                "+x" => Dirs.Bit(Dir.E),
                "-z" => Dirs.Bit(Dir.N),
                "+z" => Dirs.Bit(Dir.S),
                _ => throw new FormatException($"unknown half-edge '{c}'"),
            };
        }

        return m;
    }
}
