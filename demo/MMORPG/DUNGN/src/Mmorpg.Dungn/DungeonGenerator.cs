using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Mmorpg.Dungn.Bundle;
using Mmorpg.Dungn.Checks;
using Mmorpg.Dungn.Core;
using Mmorpg.Dungn.Dress;
using Mmorpg.Dungn.Graph;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Params;
using Mmorpg.Dungn.Raster;
using Mmorpg.Dungn.Tiles;
using Mmorpg.Dungn.Walk;

namespace Mmorpg.Dungn;

public sealed record StageTiming(string Stage, double Ms);

/// <summary>Layout outcome, outside the bundle bytes (stats.json / host response).</summary>
public sealed record LayoutStats(bool Success, int Attempts, int LoopsClosed, int LoopsDropped, int Rooms, int GraphNodes, int Cells, double Density)
{
    /// <summary>Occupied cells ÷ the cells of each level's bounding box, summed over levels: 1 = perfectly packed.</summary>
    public static double DensityOf(DungeonLayout layout)
    {
        long occupied = 0;
        long box = 0;
        foreach (IGrouping<int, Room> level in layout.Rooms.GroupBy(r => r.Level))
        {
            var cells = level.SelectMany(r => r.Cells).ToList();
            occupied += cells.Count;
            box += (long)(cells.Max(c => c.I) - cells.Min(c => c.I) + 1) * (cells.Max(c => c.J) - cells.Min(c => c.J) + 1);
        }

        return box == 0 ? 0 : (double)occupied / box;
    }
}

/// <summary>One generation: the bundle bytes plus what is not part of them (timings, checks).</summary>
public sealed class GenerationResult
{
    public required DungeonManifest Manifest { get; init; }

    public required byte[] ManifestBytes { get; init; }

    public required byte[] TilesBin { get; init; }

    public required byte[] WalkBin { get; init; }

    public required IReadOnlyList<StageTiming> Stats { get; init; }

    public required IReadOnlyList<CheckIssue> Issues { get; init; }

    public required IReadOnlyList<PlacementGap> Gaps { get; init; }

    public required int PieceCount { get; init; }

    public required LayoutStats Layout { get; init; }

    public int FreeCount { get; init; }

    public int PillarCount { get; init; }

    public int LightCount { get; init; }

    /// <summary>Layout raster vs collider raster: share of the layout's walkable cells whose walkability differs.</summary>
    public double WalkDisagreement { get; init; }

    public IReadOnlyList<MarkerInfo> Markers { get; init; } = [];

    public double TotalMs => Stats.Sum(s => s.Ms);
}

/// <summary>
/// The pipeline (README §3): pure function of (seed, params, generator version, catalogue version). M0 runs the fixed
/// layout through rasterisation, tile placement, the coverage check and the walk grid.
/// </summary>
public static class DungeonGenerator
{
    /// <summary>Joins the bundle identity; bump it with every output-changing edit (0.2.0: M3 kit, arches, windows, layout rounds).</summary>
    public const string Version = "0.6.4"; // 0.6.4: body clearance on walk.bin (r 0.35 m, MOTOR), sealed nooks dropped, gated stairs get a landing, NeutralProps dropped; 0.6.3: dressing scales with room area, per-piece variants, clutter, tableware on tables, torch coverage (V1); 0.6.2: broken-ceiling rubble = low rocks, pushed to a cell corner (V1); 0.6.1: wall-mount lights stand 0.6 m off their flame (V1); 0.6.0: chamfered corners, pits, ceilings (broken: rubble, shaft / cap), obb colliders, wall_secret; 0.5.0: walk.bin from colliders (S2); 0.4.0: stair landings; 0.3.0: door colliders

    /// <summary>
    /// S2: walk.bin from the collider raster (true) or the layout raster (false: the pre-S2 behaviour). Flipping it changes
    /// bundle bytes: bump <see cref="Version"/> with it (the bundle id hashes the version, not this switch).
    /// </summary>
    public const bool ColliderWalkIsSource = true;

    public static GenerationResult Generate(ulong seed, DungeonParams p, ITileSource tiles)
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(tiles);
        p.Validate();
        // p.Tiles hashes into the bundle id: the source passed in must be the one it names.
        if ((tiles is CatalogueTileSource) != (p.Tiles == "kit"))
        {
            throw new ArgumentException($"tiles '{p.Tiles}' does not match the tile source given ({tiles.GetType().Name})");
        }
        var stats = new List<StageTiming>();
        var sw = Stopwatch.StartNew();

        MissionGraph graph = p.Preset == "fixed3" ? FixedLayouts.ThreeRoomsGraph() : GraphGenerator.Generate(seed, GraphPreset.ByName(p.Preset));
        Lap(stats, sw, "graph");

        List<CheckIssue> issues = GraphChecks.Validate(graph);
        Lap(stats, sw, "graph_checks");

        LayoutResult laid = p.Preset == "fixed3"
            ? new LayoutResult(FixedLayouts.ThreeRooms(), true, 1, 0, 0, "")
            : LayoutGenerator.Generate(seed, graph, p.Compactness, p.Windows);
        DungeonLayout layout = laid.Layout;
        if (!laid.Success)
        {
            issues.Add(new CheckIssue("layout-failed", 0, 0, 0, laid.FailReason));
        }

        // An arch needs an open arch piece in the theme (catalogue 49: only the mine's wall_open_scaffold; wall_arched is a
        // blind arch). Without one, the arch edges are plain doors.
        if (layout.Doors.Any(d => d.Kind == EdgeKind.Arch) && tiles.Query(new TileQuery(SlotKind.Edge, EdgeKind.Arch, p.Theme, RoomRole.Corridor)).Count == 0)
        {
            Door[] doors = [.. layout.Doors.Select(d => d.Kind == EdgeKind.Arch ? d with { Kind = EdgeKind.Door } : d)];
            layout = new DungeonLayout(layout.Width, layout.Depth, layout.Levels, layout.Rooms, doors, layout.Stairs, layout.Pillars);
        }

        // Pits after the arch fallback (which rebuilds the layout): they need both pit-edge pieces and a stair piece in the theme.
        bool pitPieces = tiles.Query(new TileQuery(SlotKind.PitEdge, EdgeKind.None, p.Theme, RoomRole.Guard)).Count > 0
            && tiles.Query(new TileQuery(SlotKind.Stair, EdgeKind.None, p.Theme, RoomRole.Stair)).Count > 0;
        if (pitPieces && laid.Success && p.Preset != "fixed3")
        {
            layout = PitPlanner.Plan(layout, seed, p.Pits);
        }

        Lap(stats, sw, "layout");

        // A chamfered corner needs a diagonal wall piece in the theme (catalogue 68+); without one, no corner is chamfered.
        double chamfers = tiles.Query(new TileQuery(SlotKind.Cell, EdgeKind.Wall, p.Theme, RoomRole.Guard)).Count > 0 ? p.Chamfers : 0;
        LevelGrid[] grids = Rasterizer.Rasterize(layout, seed, chamfers);
        Lap(stats, sw, "raster");

        TilePlacement placement = new TilePlacer(tiles, p.Theme, seed) { BrokenCeilings = p.BrokenCeilings, Variant = p.Variant }.Place(grids, layout);
        Lap(stats, sw, "tiles");

        issues.AddRange(CoverageCheck.Run(grids, placement, layout.Stairs, layout.Pillars));
        issues.AddRange(AabbCheck.Run(placement));
        Lap(stats, sw, "checks");

        double floorM = FloorWalkHeight(grids, placement);
        // S2: walk.bin comes from the collider raster (ASSET §5.6, D7: one truth for collision); the layout raster is the
        // independent cross-check (WalkDisagreement) and supplies semantic flags and stair links. Kit points settled with
        // catalogue 50: gate sills are floor (≤ 0.4 m step), wall_arched is a blind arch, stair feet open onto landings.
        WalkGrid layoutWalk = WalkGridBuilder.Build(grids, layout.Stairs, floorM, layout.Pillars);
        ColliderRasterResult raster = ColliderRaster.Build(grids, placement, layoutWalk);
        WalkGrid walk = ColliderWalkIsSource ? raster.Walk : layoutWalk;
        Lap(stats, sw, "walk");

        DressResult dressed = Dresser.Dress(seed, p.Theme, layout, grids, walk, tiles, placement.Assets, floorM, placement.BrokenCeilings);
        issues.AddRange(DressingChecks.Run(layout, walk, dressed.Pieces, placement.Assets));
        WalkGridBuilder.BlockProps(walk, dressed.Pieces, placement.Assets, layout);
        walk = BodyClearance.Apply(walk); // MOTOR body (r 0.35 m): sub-body passages and slivers close
        Lap(stats, sw, "dress");

        List<MarkerInfo> markers = MarkerPlacer.Place(seed, graph, layout, grids, walk, dressed.Reserved, dressed.Pieces, floorM);
        Lap(stats, sw, "markers");

        // After markers: the flood starts on the entrance marker and must reach every marker and every free cell.
        issues.AddRange(WalkReachability.Run(graph, layout, grids, walk, markers));
        Lap(stats, sw, "walk_checks");

        string paramsJson = JsonSerializer.Serialize(p, DungeonManifest.Canonical);
        string seedText = seed.ToString(CultureInfo.InvariantCulture);
        string bundleId = Hex(Hash.OfString($"{Version}|{seedText}|{paramsJson}|{tiles.CatalogueVersion}"));
        DungeonManifest manifest = BuildManifest(seedText, bundleId, p, paramsJson, tiles.CatalogueVersion, graph, layout, placement, raster.DoorBoxes) with
        {
            Markers = markers,
            Lights = [.. dressed.Lights.Select(l => new LightInfo([l.X, l.Y, l.Z], l.Radius, l.Colour, l.Level))],
        };
        byte[] manifestBytes = manifest.ToBytes();
        byte[] tilesBin = TilesCodec.Encode(layout.Levels, placement.Assets.Entries.Count, placement.Pieces, dressed.Pieces);
        byte[] walkBin = WalkCodec.Encode(walk);
        Lap(stats, sw, "encode");

        return new GenerationResult
        {
            Manifest = manifest,
            ManifestBytes = manifestBytes,
            TilesBin = tilesBin,
            WalkBin = walkBin,
            Stats = stats,
            Issues = issues,
            Gaps = placement.Gaps,
            PieceCount = placement.Pieces.Count,
            FreeCount = dressed.Pieces.Count,
            PillarCount = layout.Pillars.Count,
            LightCount = dressed.Lights.Count,
            WalkDisagreement = raster.Disagreement,
            Markers = markers,
            Layout = new LayoutStats(
                laid.Success,
                laid.Attempts,
                laid.LoopsClosed,
                laid.LoopsDropped,
                layout.Rooms.Count,
                graph.Nodes.Count,
                layout.Rooms.Sum(r => r.Cells.Count),
                LayoutStats.DensityOf(layout)),
        };
    }

    private static DungeonManifest BuildManifest(
        string seed,
        string bundleId,
        DungeonParams p,
        string paramsJson,
        int catalogueVersion,
        MissionGraph graph,
        DungeonLayout layout,
        TilePlacement placement,
        IReadOnlyDictionary<(int Level, EdgeRef Edge), IReadOnlyList<Aabb>> doorBoxes)
    {
        var graphInfo = new GraphInfo(
            graph.Levels,
            [.. graph.Nodes.Select(n => new GraphNodeInfo(n.Id, Snake(n.Role.ToString()), n.Level, n.Depth, n.Tier, n.KeyId, n.Parent))],
            [.. graph.Edges.Select(e => new GraphEdgeInfo(e.A, e.B, Snake(e.Kind.ToString()), e.LockId, e.Stair))]);

        var levels = new List<LevelInfo>(layout.Levels);
        for (int k = 0; k < layout.Levels; k++)
        {
            levels.Add(new LevelInfo(k, layout.Width, layout.Depth));
        }

        var rooms = new List<RoomInfo>(layout.Rooms.Count);
        foreach (Room r in layout.Rooms)
        {
            rooms.Add(new RoomInfo(r.Id, Snake(r.Role.ToString()), r.Level, Rows(r.Cells)) { Shape = r.Shape });
        }

        var doors = new List<DoorInfo>(layout.Doors.Count);
        foreach (Door d in layout.Doors)
        {
            // The openable layer (door leaf, portcullis, secret panel): its colliders keyed to this door record (edge slot).
            double[][] boxes = doorBoxes.TryGetValue((d.Level, LevelGrid.EdgeOfCell(d.I, d.J, d.Side)), out IReadOnlyList<Aabb> list)
                ? [.. list.Select(Box6)]
                : [];
            doors.Add(new DoorInfo(d.RoomA, d.RoomB, d.Level, d.I, d.J, Snake(d.Side.ToString()), Snake(d.Kind.ToString()), d.LockId) { Colliders = boxes });
        }

        var assets = new List<AssetInfo>(placement.Assets.Entries.Count);
        for (int k = 0; k < placement.Assets.Entries.Count; k++)
        {
            AssetEntry e = placement.Assets.Entries[k];
            TileGeometry g = e.Geometry;
            assets.Add(new AssetInfo(
                k,
                e.Id,
                e.Rev,
                Snake(g.Anchor.ToString()),
                Snake(g.Serves.ToString()),
                g.Covers,
                Box(g.Bounds),
                [.. g.Boxes.Select(Box)])
            {
                AnchorOffset = [g.AnchorX, g.AnchorY, g.AnchorZ],
                Layer = g.Ceiling ? "ceiling" : null,
            });
        }

        return new DungeonManifest
        {
            GeneratorVersion = Version,
            BundleId = bundleId,
            Seed = seed,
            Params = p,
            ParamsHash = Hex(Hash.OfString(paramsJson)),
            CatalogueVersion = catalogueVersion,
            Theme = p.Theme,
            Frame = new FrameInfo(4.0, 4.0, [0.0, 0.0, 0.0]),
            Graph = graphInfo,
            Levels = levels,
            Rooms = rooms,
            Doors = doors,
            Stairs = [.. layout.Stairs.Select(s => new StairInfo(s.Id, s.TopRoom, s.BottomRoom, s.LevelTop, s.I, s.J, Snake(s.Rise.ToString())))],
            Assets = assets,
        };
    }

    /// <summary>Run-length rows [j, i0, i1] in (j, i) order.</summary>
    private static int[][] Rows(IReadOnlyList<(int I, int J)> cells)
    {
        var sorted = cells.OrderBy(c => c.J).ThenBy(c => c.I).ToList();
        var rows = new List<int[]>();
        for (int k = 0; k < sorted.Count;)
        {
            int j = sorted[k].J;
            int i0 = sorted[k].I;
            int i1 = i0;
            k++;
            while (k < sorted.Count && sorted[k].J == j && sorted[k].I == i1 + 1)
            {
                i1++;
                k++;
            }

            rows.Add([j, i0, i1]);
        }

        return [.. rows];
    }

    private static double[] Box6(Aabb b) =>
        [Math.Round(b.MinX, 3), Math.Round(b.MinY, 3), Math.Round(b.MinZ, 3), Math.Round(b.MaxX, 3), Math.Round(b.MaxY, 3), Math.Round(b.MaxZ, 3)];

    /// <summary>Walk height of the floor piece on the first floor cell (one floor kind per dungeon until themes vary it).</summary>
    private static double FloorWalkHeight(LevelGrid[] grids, TilePlacement placement)
    {
        foreach (PlacedPiece piece in placement.Pieces)
        {
            TileGeometry geo = placement.Assets.Entries[piece.Asset].Geometry;
            if (piece.Slot == PieceSlot.Cell && grids[piece.Level].CellKindAt(piece.I, piece.J) == CellKind.Floor && geo.Serves == EdgeKind.None && !geo.Ceiling)
            {
                return placement.Assets.Entries[piece.Asset].Geometry.WalkHeightM;
            }
        }

        return 0;
    }

    private static double[][] Box(Aabb b) => [[b.MinX, b.MinY, b.MinZ], [b.MaxX, b.MaxY, b.MaxZ]];

    private static string Hex(ulong v) => v.ToString("x16", CultureInfo.InvariantCulture);

    private static string Snake(string pascal) => JsonNamingPolicy.SnakeCaseLower.ConvertName(pascal);

    private static void Lap(List<StageTiming> stats, Stopwatch sw, string stage)
    {
        stats.Add(new StageTiming(stage, sw.Elapsed.TotalMilliseconds));
        sw.Restart();
    }
}
