using Mmorpg.Asset;
using Mmorpg.Terra.Props;
using NUnit.Framework;

namespace Mmorpg.Terra.Tests;

/// <summary>
/// Catalogue 51's derived forms (snag, lean, fallen) are rare in a stand, not a third of it each: each of the 7 tree shapes
/// gained a snag and a lean, so equal weights would make 1/3 of every forest dead and 1/3 leaning.
/// </summary>
public class VarietyWeightTests
{
    private static CatalogueAsset Asset(string id, params string[] tags) => new()
    {
        Id = id, Rev = 1, Kind = AssetKind.Prop, Tags = tags, Descriptor = "", Glb = "", Textures = [], Triangles = 1, Bytes = 1,
        Bounds = null,
    };

    [Test]
    public void DerivedForms_AreWeightedDown()
    {
        Assert.That(CatalogueDrivenPropSource.VarietyWeight(Asset("forest.tree_1_a.color1", "class:tree")), Is.EqualTo(1));
        Assert.That(CatalogueDrivenPropSource.VarietyWeight(Asset("mm.forest.tree_1_a_snag.color1", "class:tree", "season:dead", "form:snag")),
            Is.EqualTo(CatalogueDrivenPropSource.SnagWeight));
        Assert.That(CatalogueDrivenPropSource.VarietyWeight(Asset("mm.forest.tree_4_a_lean.color1", "class:tree", "form:lean")),
            Is.EqualTo(CatalogueDrivenPropSource.LeanWeight));
        Assert.That(CatalogueDrivenPropSource.VarietyWeight(Asset("mm.forest.tree_2_a_fallen.color1", "class:log", "form:fallen")),
            Is.EqualTo(CatalogueDrivenPropSource.FallenWeight));
        // Tags decide, not ids (catalogue 53): an id that looks like a form but carries no form tag is a plain model.
        Assert.That(CatalogueDrivenPropSource.VarietyWeight(Asset("mm.forest.tree_4_a_lean.color1", "class:tree")), Is.EqualTo(1));
    }

    [Test]
    public void GroundTintedModels_StayOutOfTheBakedScatter()
    {
        // Catalogue 56's neutral grass is class:grass + use:scatter like the colour grass, but only the client layer tints it.
        Assert.That(CatalogueDrivenPropSource.BakedScatterEligible(
            Asset("mm.forest.grass_2_b_singlesided_neutral.color1", "class:grass", "use:scatter", "tint:ground")), Is.False);
        Assert.That(CatalogueDrivenPropSource.BakedScatterEligible(
            Asset("kk.forest.grass_2_b_singlesided.color1", "class:grass", "use:scatter", "hue:green")), Is.True);
    }

    [Test]
    public void AStandOfSevenShapes_IsMostlyPlainTrees()
    {
        // 7 plain + 7 snag + 7 lean models, as catalogue 51 publishes them for one biome.
        double plain = 7, snag = 7 * CatalogueDrivenPropSource.SnagWeight, lean = 7 * CatalogueDrivenPropSource.LeanWeight;
        double total = plain + snag + lean;
        Assert.That(snag / total, Is.InRange(0.02, 0.06), "dead snags");
        Assert.That(lean / total, Is.InRange(0.05, 0.12), "leaning trees");
    }
}
