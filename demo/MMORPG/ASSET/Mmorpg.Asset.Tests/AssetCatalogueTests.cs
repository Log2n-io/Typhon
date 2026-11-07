using System.Text;
using NUnit.Framework;

namespace Mmorpg.Asset.Tests;

/// <summary>Same fixtures and same cases as reader-ts/test/catalogue.test.ts.</summary>
public class AssetCatalogueTests
{
    private static string Fixtures => Path.Combine(TestContext.CurrentContext.TestDirectory, "fixtures");

    /// <summary>A source over the fixtures plus in-memory overrides, counting reads.</summary>
    private sealed class FakeSource : IAssetSource
    {
        public readonly Dictionary<string, string> Overrides = new();
        public readonly List<string> Reads = [];

        public Task<byte[]> ReadAsync(string fileName, CancellationToken ct = default)
        {
            Reads.Add(fileName);
            if (Overrides.TryGetValue(fileName, out var text))
            {
                return Task.FromResult(Encoding.UTF8.GetBytes(text));
            }

            var path = Path.Combine(Fixtures, fileName);
            return File.Exists(path) ? Task.FromResult(File.ReadAllBytes(path)) : throw new AssetFormatException($"404 {fileName}");
        }
    }

    [Test]
    public async Task Load_FollowsPointer_SkipsUnknownKinds()
    {
        var skipped = new List<string>();
        var cat = await AssetCatalogue.LoadAsync(new FakeSource(), onSkip: (id, _) => skipped.Add(id));
        Assert.That(cat.Version, Is.EqualTo(7));
        Assert.That(cat.Count, Is.EqualTo(6));
        Assert.That(skipped, Is.EqualTo(new[] { "kk.future.thing" }));
        Assert.That(cat.Has("kk.future.thing"), Is.False);
    }

    [Test]
    public async Task Load_PinnedVersion_DoesNotReadPointer()
    {
        var src = new FakeSource();
        var cat = await AssetCatalogue.LoadAsync(src, version: 7);
        Assert.That(cat.Version, Is.EqualTo(7));
        Assert.That(src.Reads, Is.EqualTo(new[] { "catalogue-7.json" }));
    }

    [Test]
    public void Load_UnknownSchema_IsRefused()
    {
        var src = new FakeSource();
        src.Overrides["catalogue.json"] = """{ "schema": 2, "version": 1, "catalogue": "catalogue-1.json" }""";
        Assert.ThrowsAsync<AssetFormatException>(() => AssetCatalogue.LoadAsync(src));
        var src2 = new FakeSource();
        src2.Overrides["catalogue-1.json"] = """{ "schema": 3, "version": 1, "assets": {} }""";
        Assert.ThrowsAsync<AssetFormatException>(() => AssetCatalogue.LoadAsync(src2, version: 1));
    }

    [Test]
    public async Task Query_KindTagsAnyTagsPrefix_SortedById()
    {
        var cat = await AssetCatalogue.LoadAsync(new FakeSource(), version: 7);
        Assert.That(cat.Query(new AssetQuery { Kind = AssetKind.Prop }).Select(a => a.Id),
            Is.EqualTo(new[] { "kk.city.building_a", "kk.dungeon.wall_corner", "kk.forest.rock_1_a.color2", "kk.forest.tree_1_a.color1",
                "kk.platformer.bomb_a.red" }));
        Assert.That(cat.Query(new AssetQuery { Tags = ["pack:forest", "variant:color1"] }).Select(a => a.Id),
            Is.EqualTo(new[] { "kk.forest.tree_1_a.color1" }));
        Assert.That(cat.Query(new AssetQuery { AnyTags = ["rig:medium", "variant:color2"] }).Select(a => a.Id),
            Is.EqualTo(new[] { "kk.adv.knight", "kk.forest.rock_1_a.color2" }));
        Assert.That(cat.Query(new AssetQuery { IdPrefix = "kk.adv." }).Select(a => a.Id), Is.EqualTo(new[] { "kk.adv.knight" }));
        Assert.That(cat.TagValues("variant"), Is.EqualTo(new[] { "color1", "color2" }));
    }

    [Test]
    public async Task Entry_Fields_ScaleDefaultsToOne_BoundsMayBeNull_UnknownFieldsIgnored()
    {
        var cat = await AssetCatalogue.LoadAsync(new FakeSource(), version: 7);
        var tree = cat.Get("kk.forest.tree_1_a.color1");
        Assert.That(tree.Glb, Is.EqualTo("kk.forest.tree_1_a.color1-1.glb"));
        Assert.That(tree.Triangles, Is.EqualTo(530));
        Assert.That(tree.Scale, Is.EqualTo(1.0));
        Assert.That(tree.FootprintM, Is.EqualTo(0)); // not published yet: 0 = no data
        Assert.That(tree.Scatter, Is.Null);
        Assert.That(tree.Bounds.Value.SizeY, Is.EqualTo(4.2).Within(1e-9));
        Assert.That(cat.Get("kk.city.building_a").Scale, Is.EqualTo(5.3));
        Assert.That(cat.Get("kk.forest.rock_1_a.color2").Bounds, Is.Null);
        Assert.That(cat.Get("kk.forest.rock_1_a.color2").VariantOf, Is.EqualTo("kk.forest.rock_1_a.color1"));
        Assert.That(cat.Get("kk.forest.rock_1_a.color2").VariantUvOffset, Is.EqualTo(new[] { 0.125, 0.0 }));
        Assert.That(tree.VariantOf, Is.Null);
        Assert.That(cat.Textures["kk.forest.forest_texture"].Width, Is.EqualTo(256));
        Assert.Throws<UnknownAssetException>(() => cat.Get("kk.nope"));
    }

    [Test]
    public async Task Descriptor_ReadOnce_SchemaChecked_RetriedAfterFailure()
    {
        var src = new FakeSource();
        src.Overrides["kk.adv.knight-1.json"] = "not json";
        var cat = await AssetCatalogue.LoadAsync(src, version: 7);
        Assert.ThrowsAsync<AssetFormatException>(() => cat.DescriptorAsync("kk.adv.knight"));
        src.Overrides.Remove("kk.adv.knight-1.json"); // the fixture file now
        var d1 = await cat.DescriptorAsync("kk.adv.knight");
        var d2 = await cat.DescriptorAsync("kk.adv.knight");
        Assert.That(d1, Is.SameAs(d2));
        Assert.That(d1.RigName, Is.EqualTo("medium"));
        Assert.That(d1.RigJoints, Is.EqualTo(new[] { "root", "hips" }));
        Assert.That(d1.Kind, Is.EqualTo(AssetKind.Character));
        Assert.That(d1.Regions.GridPx, Is.EqualTo(new[] { 128, 256 }));
        Assert.That(d1.Regions.Cells[0].Region, Is.EqualTo("skin"));
        Assert.That(d1.Regions.Cells[0].BaseLum, Is.EqualTo(0.5817));
        Assert.That(d1.Regions.Cells[0].Painted, Is.Null);
        Assert.That(d1.Regions.Cells[1].Painted, Is.EqualTo("Glow"));
        Assert.That(d1.PartSlots[1].Node, Is.EqualTo("Knight_HelmetVisor"));
        Assert.That(d1.PartSlots[1].Slot, Is.EqualTo("headwear"));
        Assert.That(d1.PartSlots[1].Requires, Is.EqualTo(new[] { "headwear" }));
        Assert.That(d1.PartSlots[0].Replaces, Is.Empty);
        Assert.That(d1.Sockets["back"].Joint, Is.EqualTo("chest"));
        Assert.That(d1.Sockets["back"].Pos, Is.EqualTo(new[] { 0.0, 0, -0.31 }));
        Assert.That(d1.Sockets["back"].SocketVerified, Is.False);
        Assert.That(src.Reads.Count(r => r == "kk.adv.knight-1.json"), Is.EqualTo(2));

        var src2 = new FakeSource();
        src2.Overrides["kk.adv.knight-1.json"] = """{ "schema": 9 }""";
        var fresh = await AssetCatalogue.LoadAsync(src2, version: 7);
        Assert.ThrowsAsync<AssetFormatException>(() => fresh.DescriptorAsync("kk.adv.knight"));
    }

    [Test]
    public async Task Weapon_SummaryInCatalogue_BlockWithHandScaleInDescriptor()
    {
        var cat = await AssetCatalogue.LoadAsync(new FakeSource(), version: 7);
        Assert.That(cat.Get("kk.platformer.bomb_a.red").Weapon, Is.EqualTo(new WeaponSummary("main", "thrown")));
        Assert.That(cat.Get("kk.dungeon.wall_corner").Weapon, Is.Null);
        var w = (await cat.DescriptorAsync("kk.platformer.bomb_a.red")).Weapon;
        Assert.That(w.Family, Is.EqualTo("thrown"));
        Assert.That(w.GripPos, Is.EqualTo(new[] { 0.0, 0, 0 }));
        Assert.That(w.GripRot, Is.EqualTo(new[] { 0.0, 0, 0, 1 }));
        Assert.That(w.GripVerified, Is.False);
        Assert.That(w.HandScale, Is.EqualTo(0.35));
        Assert.That(w.Sheath, Is.EqualTo("hip.r"));
        Assert.That(w.ForRig, Is.EqualTo("medium"));
        Assert.That((await cat.DescriptorAsync("kk.dungeon.wall_corner")).Weapon, Is.Null);
    }

    [Test]
    public void RotateCovers_CornerArms_FollowTheQuarterTurns()
    {
        // ASSET_FORMAT §5.4 test vector: one quarter turn maps +Z -> +X and +X -> -Z.
        string[] corner = ["-x", "+z"];
        Assert.That(TileInfo.RotateCovers(corner, 0), Is.EqualTo(new[] { "-x", "+z" }));
        Assert.That(TileInfo.RotateCovers(corner, 1), Is.EqualTo(new[] { "+z", "+x" }));
        Assert.That(TileInfo.RotateCovers(corner, 2), Is.EqualTo(new[] { "+x", "-z" }));
        Assert.That(TileInfo.RotateCovers(corner, 3), Is.EqualTo(new[] { "-z", "-x" }));
        Assert.That(TileInfo.RotateCovers(corner, -1), Is.EqualTo(new[] { "-z", "-x" }));
    }

    [Test]
    public async Task Tile_SummaryInCatalogue_BlockMountLightInDescriptor()
    {
        var cat = await AssetCatalogue.LoadAsync(new FakeSource(), version: 7);
        var entry = cat.Get("kk.dungeon.wall_corner");
        Assert.That(entry.Tile.Slot, Is.EqualTo("vertex"));
        Assert.That(entry.Tile.Covers, Is.EqualTo(new[] { "-x", "+z" }));
        Assert.That(entry.Tile.Opening, Is.Null);
        var d = await cat.DescriptorAsync("kk.dungeon.wall_corner");
        Assert.That(d.Tile.AnchorAt, Is.EqualTo("vertex"));
        Assert.That(d.Tile.CellM, Is.EqualTo(4));
        Assert.That(d.Tile.JointOverlapM, Is.EqualTo(0.5));
        Assert.That(d.Tile.Walk.Kind, Is.EqualTo("blocked"));
        Assert.That(d.Mount, Is.EqualTo(new MountInfo("wall_face", 2.0, 0.62)));
        Assert.That(d.Light.RadiusM, Is.EqualTo(8));
        Assert.That(d.Light.Estimated, Is.True);
        Assert.That(d.Light.Emissive, Is.Null);
        Assert.That(cat.Get("kk.adv.knight").Tile, Is.Null);
    }

    [Test]
    public void DirectorySource_RefusesPathsOutsideTheFlatFolder()
    {
        var src = new DirectoryAssetSource(Fixtures);
        Assert.ThrowsAsync<AssetFormatException>(() => src.ReadAsync("../secret.json"));
        Assert.ThrowsAsync<AssetFormatException>(() => src.ReadAsync("sub/x.json"));
    }

    /// <summary>The real published set, when built locally (asset index); skipped elsewhere.</summary>
    [Test]
    public async Task PublishedCatalogue_LoadsCompletely()
    {
        var dir = Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "build", "assets"));
        if (!File.Exists(Path.Combine(dir, "catalogue.json")))
        {
            Assert.Ignore($"no published set at {dir}");
        }

        var skipped = 0;
        var cat = await AssetCatalogue.LoadAsync(new DirectoryAssetSource(dir), onSkip: (_, _) => skipped++);
        Assert.That(skipped, Is.Zero);
        Assert.That(cat.Count, Is.GreaterThan(4000));
        var d = await cat.DescriptorAsync("kk.anim.rig_medium_general");
        Assert.That(d.RigJoints, Has.Count.EqualTo(23));

        // Revision 3 fields: curated tags, footprint, scatter, scale.
        var trees = cat.Query(new AssetQuery { Kind = AssetKind.Prop, Tags = ["class:tree", "biome:boreal", "use:scatter"] });
        Assert.That(trees, Is.Not.Empty);
        Assert.That(trees.All(t => t.Scatter != null && t.Scatter.SpacingM >= 2.5 && t.FootprintM > 0), Is.True);
        Assert.That(cat.TagValues("shape"), Does.Contain("conifer_stacked"));
        Assert.That(cat.Get("kk.city.building_a").Scale, Is.GreaterThan(1));

        // Revision 38: opening parts (DUNGN door layer).
        var doorway = await cat.DescriptorAsync("kk.dungeon.wall_doorway");
        Assert.That(doorway.Tile.OpeningPart.Motion, Is.EqualTo("swing"));
        Assert.That(doorway.Tile.OpeningPart.Hinge[0], Is.EqualTo(-0.82).Within(0.01));
        var gated = await cat.DescriptorAsync("kk.dungeon.wall_gated");
        Assert.That(gated.Tile.OpeningPart.Motion, Is.EqualTo("lift"));
        Assert.That(gated.Tile.OpeningPart.TravelM, Is.GreaterThan(2.5));

        // Revision 37: clip category / upper_ok / events (AVATR A4).
        var melee = await cat.DescriptorAsync("kk.anim.rig_medium_combatmelee");
        var chop = melee.Clips.Single(c => c.Name == "Melee_1H_Attack_Chop");
        Assert.That(chop.Category, Is.EqualTo("combat_melee"));
        Assert.That(chop.UpperOk, Is.True);
        Assert.That(chop.Events.Select(ev => ev.Type), Is.SupersetOf(new[] { "hit", "cancel" }));

        // Revision 35: walk ramps (shape ramp, role floor) on the derived road bridge.
        var bridge = await cat.DescriptorAsync("mm.hex.building_bridge_a_road.neutral");
        var ramps = bridge.Colliders.Where(c => c.Shape == "ramp").ToList();
        Assert.That(ramps, Is.Not.Empty);
        Assert.That(ramps.All(r => r.Role == "floor" && r.From.Count == 3 && r.To.Count == 3 && r.Width > 0 && r.Center.Count == 0), Is.True);

        // Revision 58: ceilings block (one wall box over the slab), wall torches do not.
        var ceiling = await cat.DescriptorAsync("mm.dungeon.ceiling_tile_broken_a");
        Assert.That(ceiling.Colliders.Single().Role, Is.EqualTo("wall"));
        Assert.That((await cat.DescriptorAsync("kk.dungeon.torch_mounted")).Colliders, Is.Empty);

        // Revision 56: flames marked emissive (_FLAGS R), the light on the flame; the scaffold brackets carry none.
        foreach (var lit in new[] { "kk.dungeon.torch_lit", "kk.dungeon.torch_mounted", "kk.halloween.candle_triple" })
        {
            var ld = await cat.DescriptorAsync(lit);
            Assert.That(ld.Light.Emissive, Is.EqualTo("flags"), lit);
            Assert.That(ld.Light.Estimated, Is.False, lit);
        }

        Assert.That((await cat.DescriptorAsync("kk.dungeon.scaffold_pillar_wall_torch")).Light, Is.Null);
        Assert.That(cat.Get("kk.dungeon.rocks_small").Tags, Does.Contain("theme:keep").And.Contain("theme:quarters").And.Contain("theme:cave"));

        // Revision 55: the diagonal wall's oriented boxes, the raster kept as the fallback.
        var diagonal = await cat.DescriptorAsync("mm.dungeon.wall_diagonal");
        Assert.That(diagonal.Colliders.Select(c => c.Shape), Is.All.EqualTo("obb"));
        Assert.That(diagonal.Colliders.Count, Is.EqualTo(3));
        Assert.That(diagonal.Colliders[0].AxisX[0], Is.EqualTo(0.70710677).Within(1e-7));
        Assert.That(diagonal.Colliders[0].AxisX[1], Is.EqualTo(-0.70710677).Within(1e-7));
        Assert.That(diagonal.CollidersAabb, Is.Not.Empty);
        Assert.That(diagonal.CollidersAabb.Select(c => c.Shape), Is.All.EqualTo("box"));
    }

    [Test]
    public void Obb_convention_three_four_five()
    {
        // the asymmetric 3-4-5 case (D12, the TS reader runs the same): a wrong sign or a swapped axis lands elsewhere
        var c = new ColliderInfo("wall", "obb", [1.0, 2.0, -1.0], [], 0, 0) { Half = [2.5, 2.0, 1.5], AxisX = [0.6, 0.8] };
        var (x, z) = c.ObbWorld(2, 1);
        Assert.That(x - 1, Is.EqualTo(0.4).Within(1e-12));
        Assert.That(z + 1, Is.EqualTo(2.2).Within(1e-12));
        var (u, w) = c.ObbLocal(x, z);
        Assert.That(u, Is.EqualTo(2).Within(1e-12));
        Assert.That(w, Is.EqualTo(1).Within(1e-12));
        Assert.That(c.ObbContains(x, 2, z), Is.True);
        var (x2, z2) = c.ObbWorld(1, 1.6); // local w 1.6 > half 1.5
        Assert.That(c.ObbContains(x2, 2, z2), Is.False);
        var turned = c with { AxisX = [0.8, -0.6] }; // a quarter turn: [a, b] -> [b, -a]
        var (tx, tz) = turned.ObbWorld(2, 1);
        Assert.That(tx - 1, Is.EqualTo(2.2).Within(1e-12)); // +90 deg about +Y (glTF): (x, z) offset -> (z, -x)
        Assert.That(tz + 1, Is.EqualTo(-0.4).Within(1e-12));
    }
}
