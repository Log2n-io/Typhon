using Mmorpg.Terra.Bake;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using NUnit.Framework;

namespace Mmorpg.Terra.Tests;

/// <summary>Contact shade (README §7.1 item 3): building rectangles follow the instance yaw, built contacts do not stack.</summary>
public class TerrainLightTests
{
    private static readonly WorldParams Small = new() { SizeM = 1024, SpacingM = 4, CellsPerChunk = 64 };

    [Test]
    public void BoxContact_FollowsTheRendererRotation()
    {
        // A footprint long along local +z. The renderer maps local z to world (sin yaw, cos yaw) (prop-layer put(): row 2), so
        // at yaw = 90° the long side lies along world +x.
        var ct = new TerrainLight.Contact(0, 0, 7, 0.2, true, true, Cos: 0, Sin: 1, MinX: -1, MinZ: 0, MaxX: 1, MaxZ: 6);
        Assert.That(ct.Weight(5, 0), Is.EqualTo(1), "inside the rotated footprint");
        Assert.That(ct.Weight(0, 5), Is.LessThan(0.2), "4 m outside the footprint's short side");
        Assert.That(ct.Weight(-5, 0), Is.LessThan(0.2), "behind the origin: the box is off-centre");
        Assert.That(ct.Weight(0, ct.Reach), Is.Zero);
        Assert.That(ct.Weight(ct.Reach * 0.70710678, ct.Reach * 0.70710678), Is.Zero);
    }

    [Test]
    public void BuiltContacts_DoNotStack_AndRespectTheFloor()
    {
        WorldPlan plan = WorldGenerator.Plan(1, Small);
        int n = plan.Grid.CellsPerChunk;
        double x = plan.Grid.PostCoord(32), z = plan.Grid.PostCoord(32); // a post at the centre of chunk (0, 0)
        int k = 32 * (n + 1) + 32;

        byte Ao(params TerrainLight.Contact[] cs)
        {
            var c = new ChunkData(0, 0, plan.Grid.PostCoord(0), plan.Grid.PostCoord(0), plan.Grid.SpacingM, n);
            TerrainLight.Bake(plan, c, 0, 0, [.. cs]);
            return c.Ao[k];
        }

        byte open = Ao();
        // Weak enough that three multiplied (0.83) would stay above the floor: the check bites on a product.
        var one = TerrainLight.Contact.Disc(x, z, 4, 0.06, true);
        byte single = Ao(one);
        byte triple = Ao(one, one with { X = x + 0.5 }, one with { Z = z + 0.5 });
        Assert.That(single, Is.LessThan(open), "a contact darkens");
        Assert.That(triple, Is.EqualTo(single).Within(1), "overlapping built contacts take the strongest, they do not multiply");
        var strong = TerrainLight.Contact.Disc(x, z, 4, 0.9, true);
        Assert.That(Ao(strong), Is.GreaterThanOrEqualTo((byte)Math.Floor(open * TerrainLight.BuiltFloor)), "the built floor");

        // Natural contacts still accumulate (forest floor depth), down to their own floor.
        var tree = TerrainLight.Contact.Disc(x, z, 4, 0.35, false);
        Assert.That(Ao(tree, tree with { X = x + 0.5 }), Is.LessThan(Ao(tree)));
        Assert.That(Ao(tree, tree, tree, tree, tree), Is.GreaterThanOrEqualTo((byte)Math.Floor(open * TerrainLight.NaturalFloor)));
    }
}
