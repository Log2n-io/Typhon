using Mmorpg.Asset;
using Mmorpg.Dungn.Checks;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Params;
using Mmorpg.Dungn.Tiles;
using Mmorpg.Dungn.Walk;
using NUnit.Framework;

namespace Mmorpg.Dungn.Tests;

/// <summary>
/// M3 tests against the real Dungeon Pack (ASSET's published folder, read through ASSET's C# reader). T2: they need
/// `ASSET/build/assets` (asset index / fetch); without it they are Inconclusive, never green by accident.
/// </summary>
[Category("Slow")]
public class KitTests
{
    private static readonly string Published = Path.GetFullPath(Path.Combine(
        TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "..", "..", "ASSET", "build", "assets"));

    private static CatalogueTileSource _kit;

    private static CatalogueTileSource Kit()
    {
        if (!File.Exists(Path.Combine(Published, "catalogue.json")))
        {
            Assert.Inconclusive($"no published ASSET folder at {Published}");
        }

        return _kit ??= CatalogueTileSource.LoadAsync(new DirectoryAssetSource(Published)).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Pinned catalogue 50 (the perf series' catalogue): its wall_cracked has no door collider, only one wall box from
    /// z −0.38 to +0.62, so the secret opening is split from it. The opening must stay walkable from both rooms.
    /// </summary>
    [Test]
    public void SecretDoor_OnPinnedCatalogue50_LeadsIntoTheSecretRoom()
    {
        Kit();
        CatalogueTileSource kit50 = CatalogueTileSource.LoadAsync(new DirectoryAssetSource(Published), 50).GetAwaiter().GetResult();
        for (ulong seed = 1; seed <= 3; seed++)
        {
            GenerationResult r = DungeonGenerator.Generate(seed, new DungeonParams { Preset = "medium", Tiles = "kit" }, kit50);
            Assert.That(r.Manifest.Doors.Any(d => d.Kind == "secret"), Is.True, $"seed {seed}: no secret door");
            Assert.That(r.Issues, Is.Empty, $"seed {seed}: {string.Join("; ", r.Issues.Select(i => $"{i.Code} {i.Detail}"))}");
        }
    }

    /// <summary>
    /// Catalogue 63+: the real secret door (wall_secret, a swinging panel, class:door) is the only secret piece of every theme,
    /// and a secret door is never offered as an ordinary door (it declares opening: door). Dungeons using it pass every check.
    /// </summary>
    [Test]
    public void SecretDoor_OnTheLatestCatalogue_IsTheSwingingWallSecret_NeverAnOrdinaryDoor()
    {
        CatalogueTileSource kit = Kit();
        Assume.That(kit.CatalogueVersion, Is.GreaterThanOrEqualTo(63), "wall_secret arrives with catalogue 63");
        foreach (string theme in DungeonParams.Themes)
        {
            IReadOnlyList<TileChoice> secret = kit.Query(new TileQuery(SlotKind.Edge, EdgeKind.Secret, theme, RoomRole.Guard));
            Assert.That(secret.Select(c => c.AssetId), Is.EqualTo(new[] { "mm.dungeon.wall_secret" }), theme);
            IReadOnlyList<TileChoice> doors = kit.Query(new TileQuery(SlotKind.Edge, EdgeKind.Door, theme, RoomRole.Guard));
            Assert.That(doors.Select(c => c.AssetId), Has.None.EqualTo("mm.dungeon.wall_secret").And.None.EqualTo("mm.dungeon.wall_cracked"), theme);
        }

        for (ulong seed = 1; seed <= 3; seed++)
        {
            GenerationResult r = DungeonGenerator.Generate(seed, new DungeonParams { Preset = "medium", Tiles = "kit" }, kit);
            Assert.That(r.Manifest.Doors.Any(d => d.Kind == "secret"), Is.True, $"seed {seed}: no secret door");
            Assert.That(r.Issues, Is.Empty, $"seed {seed}: {string.Join("; ", r.Issues.Select(i => $"{i.Code} {i.Detail}"))}");
        }
    }

    /// <summary>
    /// One truth for covers (A3 addition 7): the placeholder geometry DUNGN tested M0–M4 on declares the same half-edges
    /// as the catalogue's geometry-derived covers, piece by piece.
    /// </summary>
    [TestCase("ph.wall", "kk.dungeon.wall")]
    [TestCase("ph.wall_half", "kk.dungeon.wall_half")]
    [TestCase("ph.wall_corner", "kk.dungeon.wall_corner")]
    [TestCase("ph.wall_tsplit", "kk.dungeon.wall_tsplit")]
    [TestCase("ph.wall_crossing", "kk.dungeon.wall_crossing")]
    [TestCase("ph.wall_doorway", "kk.dungeon.wall_doorway")]
    [TestCase("ph.wall_gated", "kk.dungeon.wall_gated")]
    [TestCase("ph.pillar_structure", "kk.dungeon.pillar")]
    public void PlaceholderCovers_EqualTheCatalogues(string placeholder, string kitId)
    {
        CatalogueTileSource kit = Kit();
        var ph = new PlaceholderTileSource();
        TileChoice p = AllChoices(ph).First(c => c.AssetId == placeholder);
        TileChoice k = AllChoices(kit).First(c => c.AssetId == kitId);
        Assert.That(k.Geometry.Covers, Is.EqualTo(p.Geometry.Covers), $"{kitId} covers {k.Geometry.Covers:b4} vs {placeholder} {p.Geometry.Covers:b4}");
        Assert.That(k.Geometry.Anchor, Is.EqualTo(p.Geometry.Anchor));
        Assert.That(
            (k.Geometry.AnchorX, k.Geometry.AnchorY, k.Geometry.AnchorZ),
            Is.EqualTo((p.Geometry.AnchorX, p.Geometry.AnchorY, p.Geometry.AnchorZ)),
            "anchor offset");
    }

    /// <summary>Every slot the generator can ask for has at least one kit piece, in every theme (no unbuildable template);
    /// arches are optional (doors replace them in a theme without an open arch piece).</summary>
    [Test]
    public void EverySlot_HasAKitPiece_InEveryTheme()
    {
        CatalogueTileSource kit = Kit();
        foreach (string theme in DungeonParams.Themes)
        {
            foreach ((SlotKind slot, EdgeKind edge) in new[]
            {
                (SlotKind.Cell, EdgeKind.None), (SlotKind.Edge, EdgeKind.Wall), (SlotKind.Edge, EdgeKind.Door), (SlotKind.Edge, EdgeKind.Gate),
                (SlotKind.Edge, EdgeKind.Secret), (SlotKind.Edge, EdgeKind.Window), (SlotKind.Vertex, EdgeKind.Wall),
                (SlotKind.Vertex, EdgeKind.None), (SlotKind.Stair, EdgeKind.None),
            })
            {
                Assert.That(kit.Query(new TileQuery(slot, edge, theme, RoomRole.Guard)), Is.Not.Empty, $"{theme} {slot} {edge}");
            }

            // Half walls on both sides of a joint, and every joint shape — or, for a capped theme (the cave: joints with no arms
            // over full walls whose rock runs past the vertex), caps and full walls only.
            IReadOnlyList<TileChoice> walls = kit.Query(new TileQuery(SlotKind.Edge, EdgeKind.Wall, theme, RoomRole.Guard));
            IReadOnlyList<TileChoice> joints = kit.Query(new TileQuery(SlotKind.Vertex, EdgeKind.Wall, theme, RoomRole.Guard));
            if (joints.All(c => c.Geometry.Covers == 0))
            {
                Assert.That(walls.All(c => Dirs.Count(c.Geometry.Covers) == 2), Is.True, $"{theme}: capped theme, full walls");
                continue;
            }

            Assert.That(walls.Any(c => Dirs.Count(c.Geometry.Covers) == 1), Is.True, $"{theme}: a half wall");
            foreach (int arms in new[] { 2, 3, 4 })
            {
                Assert.That(joints.Any(c => Dirs.Count(c.Geometry.Covers) == arms), Is.True, $"{theme}: a {arms}-arm joint");
            }
        }
    }

    /// <summary>
    /// Every stair DUNGN can place climbs along local −z from 0 to one level, as TilePlacer's rotation and the walk
    /// grid assume (read from the descriptor, independently of the filter). Catalogue 44 corrected stairs_wall_left/right
    /// to climb along ∓x: they passed the old footprint/width filter and would have been placed a quarter turn wrong.
    /// </summary>
    [Test]
    public void EveryPlaceableStair_ClimbsMinusZ_OneLevel()
    {
        CatalogueTileSource kit = Kit();
        AssetCatalogue cat = AssetCatalogue.LoadAsync(new DirectoryAssetSource(Published), kit.CatalogueVersion).GetAwaiter().GetResult();
        var stairs = new HashSet<string>();
        foreach (string theme in DungeonParams.Themes)
        {
            foreach (TileChoice c in kit.Query(new TileQuery(SlotKind.Stair, EdgeKind.None, theme, RoomRole.Guard)))
            {
                stairs.Add(c.AssetId);
            }
        }

        Assert.That(stairs, Is.Not.Empty);
        foreach (string id in stairs)
        {
            TileInfo t = cat.DescriptorAsync(id).GetAwaiter().GetResult().Tile;
            Assert.That(t.Walk.Axis, Is.EqualTo("-z"), $"{id} climbs along {t.Walk.Axis}");
            Assert.That(t.Walk.FromM, Is.EqualTo(0).Within(0.05), id);
            Assert.That(t.Walk.ToM, Is.EqualTo(t.LevelM).Within(0.1), id);
        }
    }

    /// <summary>
    /// S3: floor_tile_large_rocks is placeable (its colliders cover its cell), dungeons using it pass every check, and its
    /// rocks are obstacles in the collider raster (cells the layout raster opens are blocked: a non-zero disagreement).
    /// </summary>
    [Test]
    public void RocksFloor_Placeable_ItsRocksBlockTheWalkGrid()
    {
        CatalogueTileSource kit = Kit();
        TileChoice rocks = kit.Query(new TileQuery(SlotKind.Cell, EdgeKind.None, "keep", RoomRole.Guard))
            .Single(c => c.AssetId == "kk.dungeon.floor_tile_large_rocks");
        bool tall = rocks.Geometry.Colliders.Any(c => c.Role is ColliderRole.Wall or ColliderRole.Obstacle && c.Box.MaxY > ColliderRaster.StepM + 0.05);
        Assert.That(tall, Is.True, "rocks taller than a step");
        for (ulong seed = 1; seed <= 40; seed++)
        {
            GenerationResult r = DungeonGenerator.Generate(seed, new DungeonParams { Preset = "medium", Tiles = "kit" }, kit);
            int rockCells = Bundle.TilesCodec.Decode(r.TilesBin).Grid.Count(g => r.Manifest.Assets[g.Asset].Id == rocks.AssetId);
            if (rockCells == 0)
            {
                continue;
            }

            Assert.That(r.Issues, Is.Empty, $"seed {seed}: {string.Join("; ", r.Issues.Select(i => $"{i.Code} {i.Detail}"))}");
            Assert.That(r.WalkDisagreement, Is.GreaterThan(0), $"seed {seed}: rocks must block cells the layout raster opens");
            return;
        }

        Assert.Inconclusive("no rocks floor in 40 medium seeds");
    }

    /// <summary>
    /// S2 on the kit: the collider raster stays within 4 % of the layout raster (measured on catalogue 47: p95 3.2 %, max
    /// 3.35 %; the gap is deep decorated walls, rocks, arch sills and gate thresholds), and every door, gate and secret
    /// record carries its openable colliders while arches and windows carry none.
    /// </summary>
    [Test]
    public void ColliderRaster_OnTheKit_WithinThreshold_DoorLayerComplete()
    {
        CatalogueTileSource kit = Kit();
        for (ulong seed = 1; seed <= 20; seed++)
        {
            GenerationResult r = DungeonGenerator.Generate(seed, new DungeonParams { Preset = "medium", Tiles = "kit" }, kit);
            Assert.That(r.WalkDisagreement, Is.LessThanOrEqualTo(0.04), $"seed {seed}");
            foreach (Bundle.DoorInfo d in r.Manifest.Doors)
            {
                bool openable = d.Kind is "door" or "gate" or "secret";
                Assert.That(d.Colliders.Length > 0, Is.EqualTo(openable), $"seed {seed}: {d.Kind} door {d.RoomA}→{d.RoomB}");
            }
        }
    }

    [TestCase("small", "keep")]
    [TestCase("medium", "mine")]
    [TestCase("large", "quarters")]
    public void TwentySeeds_OnTheKit_PassEveryCheck(string preset, string theme)
    {
        CatalogueTileSource kit = Kit();
        for (ulong seed = 1; seed <= 20; seed++)
        {
            GenerationResult r = DungeonGenerator.Generate(seed, new DungeonParams { Preset = preset, Theme = theme, Tiles = "kit" }, kit);
            Assert.That(r.Gaps, Is.Empty, $"{preset}/{theme} seed {seed}: {string.Join("; ", r.Gaps.Select(g => g.Reason))}");
            Assert.That(r.Issues, Is.Empty, $"{preset}/{theme} seed {seed}: {string.Join("; ", r.Issues.Select(i => $"{i.Code} {i.Detail}"))}");
        }
    }

    /// <summary>The AABB check bites: a stair whose anchor offset is applied twice sits 2 m off and overlaps the upper landing.</summary>
    [Test]
    public void AabbCheck_FlagsAStairWithADoubledAnchorOffset()
    {
        CatalogueTileSource kit = Kit();
        GenerationResult ok = DungeonGenerator.Generate(3, new DungeonParams { Preset = "large", Tiles = "kit" }, kit);
        Assert.That(ok.Issues.Where(i => i.Code == "aabb-overlap"), Is.Empty);

        var layout = LayoutGenerator.Generate(3, Graph.GraphGenerator.Generate(3, Graph.GraphPreset.Large)).Layout;
        LevelGrid[] grids = Raster.Rasterizer.Rasterize(layout);
        TilePlacement p = new TilePlacer(kit, "keep", 3).Place(grids, layout);
        Assert.That(AabbCheck.Run(p), Is.Empty, "baseline");

        // Same pieces, but every stair pushed 2 m on towards its rise (anchor offset applied twice): its top runs into the upper landing.
        var assets = new AssetTable();
        foreach (AssetEntry e in p.Assets.Entries)
        {
            assets.Add(e.Geometry.Ramp ? e with { Geometry = e.Geometry with { AnchorZ = e.Geometry.AnchorZ * 2 } } : e);
        }

        var shifted = new TilePlacement { Assets = assets, Pieces = p.Pieces, Gaps = [] };
        Assert.That(AabbCheck.Run(shifted).Select(i => i.Code), Has.Member("aabb-overlap"));
    }

    private static IEnumerable<TileChoice> AllChoices(ITileSource src)
    {
        foreach (string theme in DungeonParams.Themes)
        {
            foreach (SlotKind slot in new[] { SlotKind.Cell, SlotKind.Edge, SlotKind.Vertex, SlotKind.Stair })
            {
                foreach (EdgeKind edge in Enum.GetValues<EdgeKind>())
                {
                    foreach (TileChoice c in src.Query(new TileQuery(slot, edge, theme, RoomRole.Guard)))
                    {
                        yield return c;
                    }
                }
            }
        }
    }
}
