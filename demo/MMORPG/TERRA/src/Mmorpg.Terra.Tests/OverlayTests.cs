using Mmorpg.Terra.Bake;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Core;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using NUnit.Framework;

namespace Mmorpg.Terra.Tests;

/// <summary>
/// DYNTR's terrain overlay (ask A, rnd-dynamic-terrain.md §5): no-op overlays bake today's bytes, a stamp keeps seams
/// bit-identical, changes no chunk outside <see cref="WorldGenerator.OverlayDirtyChunks"/>, and never touches water.
/// </summary>
public class OverlayTests
{
    private static readonly WorldParams Small = new() { SizeM = 1024, SpacingM = 4, CellsPerChunk = 64 };

    /// <summary>Returns h, false and no surface everywhere.</summary>
    private sealed class Identity : ITerrainOverlay
    {
        public double Height(double x, double z, double h, in PostContext ctx) => h;

        public bool ClearsScatter(double x, double z) => false;

        public bool TryGetSurface(double x, double z, out byte surface)
        {
            surface = 0;
            return false;
        }
    }

    /// <summary>A round stamp: raised plateau with a smooth falloff ring, painted town ground, scatter cleared inside.</summary>
    private sealed class Stamp(double cx, double cz, double radius, double ring, double rise) : ITerrainOverlay
    {
        public double Height(double x, double z, double h, in PostContext ctx)
        {
            double d = Math.Sqrt((x - cx) * (x - cx) + (z - cz) * (z - cz));
            return d >= radius + ring ? h : h + rise * (1 - Shape.SmoothStep(radius, radius + ring, d));
        }

        public bool ClearsScatter(double x, double z) => (x - cx) * (x - cx) + (z - cz) * (z - cz) < radius * radius;

        public bool TryGetSurface(double x, double z, out byte surface)
        {
            surface = Surfaces.TownGround;
            return (x - cx) * (x - cx) + (z - cz) * (z - cz) < radius * radius;
        }

        public (double, double, double, double) Bounds => (cx - radius - ring, cz - radius - ring, cx + radius + ring, cz + radius + ring);
    }

    /// <summary>Moves every dry post by <c>delta</c>: the harshest test of the water rules.</summary>
    private sealed class Shift(double delta) : ITerrainOverlay
    {
        public double Height(double x, double z, double h, in PostContext ctx) => h + delta;

        public bool ClearsScatter(double x, double z) => false;

        public bool TryGetSurface(double x, double z, out byte surface)
        {
            surface = 0;
            return false;
        }
    }

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void NullOrNoOpOverlay_BakesTodaysBytes()
    {
        WorldPlan plan = WorldGenerator.Plan(11, Small);
        Dictionary<(int, int), byte[]> baseline = BakeInvariantTests.BakeAll(plan, parallel: true);
        Assert.That(BakeInvariantTests.BakeAll(plan.WithOverlay(new Identity()), parallel: true), Is.EqualTo(baseline));
        Assert.That(plan.WithOverlay(null), Is.SameAs(plan));
        Assert.That(ChunkCodec.Encode(WorldGenerator.BakeChunk(plan, 1, 2, null)), Is.EqualTo(baseline[(1, 2)]));
    }

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void Stamp_KeepsSeamsBitIdentical_AndChangesOnlyTheDirtyChunks()
    {
        WorldPlan plan = WorldGenerator.Plan(11, Small);
        // Centred on a chunk corner so the stamp straddles four chunks.
        double c = plan.Grid.OriginM + 2 * plan.Grid.ChunkSizeM;
        var stamp = new Stamp(c, c, 20, 12, 6);
        WorldPlan view = plan.WithOverlay(stamp);
        BakeInvariantTests.AssertSeams(view);

        Dictionary<(int, int), byte[]> before = BakeInvariantTests.BakeAll(plan, parallel: true);
        Dictionary<(int, int), byte[]> after = BakeInvariantTests.BakeAll(view, parallel: true);
        (double x0, double z0, double x1, double z1) = stamp.Bounds;
        var dirty = WorldGenerator.OverlayDirtyChunks(plan, x0, z0, x1, z1).ToHashSet();
        int changed = 0;
        foreach (((int cx, int cz), byte[] b) in before)
        {
            if (!b.AsSpan().SequenceEqual(after[(cx, cz)]))
            {
                changed++;
                Assert.That(dirty, Does.Contain((cx, cz)), $"chunk ({cx}, {cz}) changed outside the dirty set");
            }
        }

        Assert.That(changed, Is.GreaterThanOrEqualTo(4), "the stamp straddles four chunks");
        Assert.That(dirty.Count, Is.LessThan(before.Count), "the dirty set must not be the whole world");
        TestContext.Out.WriteLine($"changed {changed}, dirty {dirty.Count} of {before.Count}, reach {plan.OverlayReachM:F1} m");
    }

    [Test]
    public void Stamp_RaisesPaintsAndClears()
    {
        WorldPlan plan = WorldGenerator.Plan(11, Small);
        double c = plan.Grid.OriginM + 2 * plan.Grid.ChunkSizeM + 32; // inside chunk (2, 2)
        ChunkData a = WorldGenerator.BakeChunk(plan, 2, 2);
        ChunkData b = WorldGenerator.BakeChunk(plan, 2, 2, new Stamp(c, c, 20, 12, 6));
        int n = plan.Grid.CellsPerChunk, pps = n + 1, centre = 8 * pps + 8; // post (c, c): 32 m = 8 posts in
        bool wet = a.WetBits != null && ChunkData.GetBit(a.WetBits, 8 * n + 8);
        Assume.That(wet, Is.False, "seed 11's chunk (2, 2) centre is dry");
        Assert.That(b.Heights[centre], Is.EqualTo(a.Heights[centre] + 6).Within(1e-3));
        Assert.That(b.Surface[8 * n + 8], Is.EqualTo(Surfaces.TownGround));
        double ox = plan.Grid.PostCoord(2 * n), oz = plan.Grid.PostCoord(2 * n);
        Assert.That(b.Instances.Where(q => Math.Pow(q.X + ox - c, 2) + Math.Pow(q.Z + oz - c, 2) < 19 * 19), Is.Empty);
    }

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void Overlay_NeverTouchesWater([Values(-30.0, 30.0)] double delta)
    {
        WorldPlan plan = WorldGenerator.Plan(5, Small); // 8 chunks with water
        WorldPlan view = plan.WithOverlay(new Shift(delta));
        int side = plan.Grid.ChunksPerSide, n = plan.Grid.CellsPerChunk, pps = n + 1;
        int wetCells = 0, movedDry = 0;
        for (int cz = 0; cz < side; cz++)
        {
            for (int cx = 0; cx < side; cx++)
            {
                ChunkData a = WorldGenerator.BakeChunk(plan, cx, cz), b = WorldGenerator.BakeChunk(view, cx, cz);
                Assert.That(b.WetBits, Is.EqualTo(a.WetBits), "wet bits are the base terrain's");
                var locked = new bool[pps * pps];
                for (int j = 0; j < n; j++)
                {
                    for (int i = 0; i < n; i++)
                    {
                        if (a.WetBits != null && ChunkData.GetBit(a.WetBits, j * n + i))
                        {
                            wetCells++;
                            Assert.That(b.Surface[j * n + i], Is.EqualTo(a.Surface[j * n + i]), "a wet cell keeps its bed");
                            int k = j * pps + i;
                            locked[k] = locked[k + 1] = locked[k + pps] = locked[k + pps + 1] = true;
                        }
                    }
                }

                for (int k = 0; k < pps * pps; k++)
                {
                    if (locked[k])
                    {
                        Assert.That(b.Heights[k], Is.EqualTo(a.Heights[k]), "a corner of a wet cell never moves");
                        Assert.That(b.Water[k], Is.EqualTo(a.Water[k]));
                    }
                    else if (b.Heights[k] != a.Heights[k])
                    {
                        movedDry++;
                        if (a.Water != null && a.Water[k] != a.Heights[k])
                        {
                            Assert.That(b.Heights[k], Is.GreaterThanOrEqualTo(a.Water[k]), "a dry post stays above the water it borders");
                        }
                    }
                }
            }
        }

        Assert.That(wetCells, Is.GreaterThan(0), "non-vacuity: the world has water");
        Assert.That(movedDry, Is.GreaterThan(0), "non-vacuity: dry posts moved");
    }

    [Test]
    [Category("Slow")] // R7: > 0.1 s in Release (2026-11-08)
    public void StampOnATownPad_ChangesOnlyDirtyChunks_WhichCoverTheTown()
    {
        WorldPlan plan = WorldGenerator.Plan(1, new WorldParams { SizeM = 16384, SpacingM = 4, CellsPerChunk = 64 });
        Poi town = plan.Pois.First(q => q.Type == PoiType.Town);
        var stamp = new Stamp(town.X + 30, town.Z + 10, 6, 4, 3);
        (double x0, double z0, double x1, double z1) = stamp.Bounds;
        var dirty = WorldGenerator.OverlayDirtyChunks(plan, x0, z0, x1, z1).ToHashSet();
        int Chunk(double v) => (int)Math.Floor((v - plan.Grid.OriginM) / plan.Grid.ChunkSizeM);
        double r = town.RadiusM;
        Assert.That(dirty, Does.Contain((Chunk(town.X - r), Chunk(town.Z - r))), "the whole town is dirty");
        Assert.That(dirty, Does.Contain((Chunk(town.X + r), Chunk(town.Z + r))));

        // Every chunk around the town that changes is in the dirty set.
        WorldPlan view = plan.WithOverlay(stamp);
        int changed = 0;
        double look = r + plan.OverlayReachM + plan.Grid.ChunkSizeM;
        for (int cz = Math.Max(0, Chunk(town.Z - look)); cz <= Math.Min(plan.Grid.ChunksPerSide - 1, Chunk(town.Z + look)); cz++)
        {
            for (int cx = Math.Max(0, Chunk(town.X - look)); cx <= Math.Min(plan.Grid.ChunksPerSide - 1, Chunk(town.X + look)); cx++)
            {
                byte[] a = ChunkCodec.Encode(WorldGenerator.BakeChunk(plan, cx, cz)), b = ChunkCodec.Encode(WorldGenerator.BakeChunk(view, cx, cz));
                if (!a.AsSpan().SequenceEqual(b))
                {
                    changed++;
                    Assert.That(dirty, Does.Contain((cx, cz)), $"chunk ({cx}, {cz}) changed outside the dirty set");
                }
            }
        }

        Assert.That(changed, Is.GreaterThan(0));
        TestContext.Out.WriteLine($"town stamp: changed {changed}, dirty {dirty.Count}");
    }
}
