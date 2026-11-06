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
        Assert.That(cat.Count, Is.EqualTo(5));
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
            Is.EqualTo(new[] { "kk.city.building_a", "kk.dungeon.wall_corner", "kk.forest.rock_1_a.color2", "kk.forest.tree_1_a.color1" }));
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
        Assert.That(src.Reads.Count(r => r == "kk.adv.knight-1.json"), Is.EqualTo(2));

        var src2 = new FakeSource();
        src2.Overrides["kk.adv.knight-1.json"] = """{ "schema": 9 }""";
        var fresh = await AssetCatalogue.LoadAsync(src2, version: 7);
        Assert.ThrowsAsync<AssetFormatException>(() => fresh.DescriptorAsync("kk.adv.knight"));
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
    }
}
