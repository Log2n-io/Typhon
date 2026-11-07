using System.Collections.Concurrent;
using System.Security.Cryptography;
using Mmorpg.Dyntr.Stamps;
using Mmorpg.Terra;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using NUnit.Framework;

namespace Mmorpg.Dyntr.Tests;

/// <summary>D1 acceptance (rnd-dynamic-terrain.md §5.1) on the bytes TERRA bakes through the overlay (ask A).</summary>
public class StampTests
{
    // 8 km seed 2: 25 lakes, 3 rivers, 2 towns, a road (the smallest world with all of them; 2 km has no POI).

    private static readonly ConcurrentDictionary<(int, int), byte[]> BaseCache = new();
    private static readonly ConcurrentDictionary<(int, int), ChunkData> BaseDecoded = new();

    private static WorldPlan Plan => TestWorlds.Plan8;

    private static byte[] Base(int cx, int cz) => BaseCache.GetOrAdd((cx, cz), k => ChunkCodec.Encode(WorldGenerator.BakeChunk(Plan, k.Item1, k.Item2)));

    private static StampWorld NewWorld(StampRules rules = null) => new(Plan, rules, Base);

    private static (int Cx, int Cz) ChunkOf(double x, double z) =>
        ((int)Math.Floor((x - Plan.Grid.OriginM) / Plan.Grid.ChunkSizeM), (int)Math.Floor((z - Plan.Grid.OriginM) / Plan.Grid.ChunkSizeM));

    private static ChunkData Published(StampWorld w, int cx, int cz)
    {
        int rev = w.RevisionOf(cx, cz);
        return ChunkCodec.Decode(rev == 0 ? Base(cx, cz) : w.Get(cx, cz, rev).Bytes);
    }

    /// <summary>Collision surface at world (x, z) from a chunk's heights and diagonal bits (D7; TERRA's cell-triangles convention).</summary>
    internal static double SurfaceY(ChunkData c, double x, double z)
    {
        int n = c.CellsPerChunk, pps = n + 1;
        double gx = (x - c.OriginX) / c.SpacingM, gz = (z - c.OriginZ) / c.SpacingM;
        int i = Math.Clamp((int)Math.Floor(gx), 0, n - 1), j = Math.Clamp((int)Math.Floor(gz), 0, n - 1);
        double u = gx - i, v = gz - j;
        double h00 = c.Heights[j * pps + i], h10 = c.Heights[j * pps + i + 1], h01 = c.Heights[(j + 1) * pps + i], h11 = c.Heights[(j + 1) * pps + i + 1];
        if (!ChunkData.GetBit(c.DiagonalBits, j * n + i))
        {
            return v >= u ? h00 + (h11 - h01) * u + (h01 - h00) * v : h00 + (h10 - h00) * u + (h11 - h10) * v;
        }

        return u + v <= 1 ? h00 + (h10 - h00) * u + (h01 - h00) * v : h11 + (h01 - h11) * (1 - u) + (h10 - h11) * (1 - v);
    }

    private static ChunkData BaseChunk(int cx, int cz) => BaseDecoded.GetOrAdd((cx, cz), k => ChunkCodec.Decode(Base(k.Item1, k.Item2)));

    private static double BaseY(double x, double z)
    {
        (int cx, int cz) = ChunkOf(x, z);
        return SurfaceY(BaseChunk(cx, cz), x, z);
    }

    private static byte Kind(double x, double z)
    {
        CoarseGrid cg = Plan.Water.Height;
        int i = Math.Clamp((int)Math.Round((x - cg.OriginM) / cg.CellM), 0, cg.Posts - 1);
        int j = Math.Clamp((int)Math.Round((z - cg.OriginM) / cg.CellM), 0, cg.Posts - 1);
        return Plan.Water.Kind[j * cg.Posts + i];
    }

    private static double RoadDistance(double x, double z)
    {
        double best = double.PositiveInfinity;
        foreach (Road r in Plan.Roads.Roads)
        {
            for (int k = 1; k < r.X.Length; k++)
            {
                double ax = r.X[k - 1], az = r.Z[k - 1], bx = r.X[k], bz = r.Z[k];
                double dx = bx - ax, dz = bz - az, l2 = dx * dx + dz * dz;
                double t = l2 > 0 ? Math.Clamp(((x - ax) * dx + (z - az) * dz) / l2, 0, 1) : 0;
                double ex = ax + dx * t - x, ez = az + dz * t - z;
                best = Math.Min(best, Math.Sqrt(ex * ex + ez * ez));
            }
        }

        return best;
    }

    /// <summary>
    /// A dry site: land with no water, POI or road within <paramref name="clearM"/>, and a base-height range under
    /// <paramref name="maxRelief"/> across the stamp's reach, scanned outward from the centre (deterministic).
    /// </summary>
    private static (double X, double Z, double Y) DrySite(double clearM, double maxRelief, double minRelief = 0, int skip = 0) =>
        Sites(clearM, maxRelief, minRelief, 64, 13, 7).Skip(skip).First();

    /// <summary>Dry sites on a lattice (step, offsets), nearest the world centre first.</summary>
    private static IEnumerable<(double X, double Z, double Y)> Sites(double clearM, double maxRelief, double minRelief, double step, double offX,
        double offZ)
    {
        double half = Plan.Grid.SizeM / 2 - 400;
        for (int ring = 0; ring * step < half; ring++)
        {
            for (int a = -ring; a <= ring; a++)
            {
                foreach ((int ia, int ib) in new[] { (a, -ring), (a, ring), (-ring, a), (ring, a) })
                {
                    double x = ia * step + offX, z = ib * step + offZ;
                    if (!Clear(x, z, clearM))
                    {
                        continue;
                    }

                    CoarseGrid cg = Plan.Water.Height;
                    double clo = double.MaxValue, chi = double.MinValue;
                    for (double ox = -clearM / 2; ox <= clearM / 2; ox += 16)
                    {
                        for (double oz = -clearM / 2; oz <= clearM / 2; oz += 16)
                        {
                            double y = cg.SampleLinear(x + ox, z + oz);
                            clo = Math.Min(clo, y);
                            chi = Math.Max(chi, y);
                        }
                    }

                    if (chi - clo > maxRelief + 2)
                    {
                        continue; // the coarse relief already rules it out: no bake
                    }

                    double lo = double.MaxValue, hi = double.MinValue;
                    for (double ox = -clearM / 2; ox <= clearM / 2; ox += 8)
                    {
                        for (double oz = -clearM / 2; oz <= clearM / 2; oz += 8)
                        {
                            double y = BaseY(x + ox, z + oz);
                            lo = Math.Min(lo, y);
                            hi = Math.Max(hi, y);
                        }
                    }

                    if (hi - lo <= maxRelief && hi - lo >= minRelief)
                    {
                        yield return (x, z, BaseY(x, z));
                    }
                }
            }
        }
    }

    private static bool Clear(double x, double z, double clearM)
    {
        for (double ox = -clearM; ox <= clearM; ox += 16)
        {
            for (double oz = -clearM; oz <= clearM; oz += 16)
            {
                if (Kind(x + ox, z + oz) != 0)
                {
                    return false;
                }
            }
        }

        foreach (Poi q in Plan.Pois)
        {
            if (Math.Sqrt((q.X - x) * (q.X - x) + (q.Z - z) * (q.Z - z)) < q.RadiusM * 2 + clearM)
            {
                return false;
            }
        }

        return RoadDistance(x, z) > clearM;
    }

    private static Stamp Circle(StampWorld w, double x, double z, double y, double r = 24, double falloff = 24, byte surface = 0) =>
        new(w.NewId(), 0, StampKind.Flatten, StampShape.Circle, x, z, r, 0, 0, 1, 0, y, falloff, surface);

    // --- ACs ---------------------------------------------------------------------------------------------------------------

    [Test]
    public void RemovingEveryStamp_RestoresTheBaseBytes()
    {
        StampWorld w = NewWorld();
        var touched = new HashSet<(int, int)>();
        var sites = new[] { DrySite(80, 4), DrySite(80, 4, skip: 3), DrySite(80, 4, skip: 7) };
        var ids = new List<long>();
        foreach ((double x, double z, double y) in sites)
        {
            Stamp s = Circle(w, x, z, y + 0.5);
            StampEditResult r = w.Place(s);
            Assert.That(r.Accepted, Is.True, string.Join("; ", r.Reasons));
            ids.Add(s.Id);
            foreach ((int cx, int cz) in r.Dirty)
            {
                touched.Add((cx, cz));
            }
        }

        Assert.That(w.Revisions(), Is.Not.Empty);
        foreach (long id in ids)
        {
            Assert.That(w.Remove(id).Accepted, Is.True);
        }

        Assert.That(w.Revisions(), Is.Empty, "every chunk back at revision 0");
        var empty = new StampOverlay([], RoadMode.RoadsWin);
        foreach ((int cx, int cz) in touched)
        {
            Assert.That(w.RevisionOf(cx, cz), Is.Zero, $"chunk {cx}_{cz} serves the base URL");
            // Revision 0 is committed only when the re-baked bytes equal the base; the empty overlay must bake exactly them.
            byte[] viaOverlay = ChunkCodec.Encode(WorldGenerator.BakeChunk(Plan, cx, cz, empty));
            Assert.That(SHA256.HashData(viaOverlay), Is.EqualTo(SHA256.HashData(Base(cx, cz))), $"chunk {cx}_{cz}");
        }
    }

    [Test]
    public void EditedChunks_SeamsBitIdentical_HydrologyUnchanged()
    {
        StampWorld w = NewWorld();
        // A stamp centred on a chunk corner: four edited chunks meet under it (the world origin is a corner, chunks are 256 m).
        double cs = Plan.Grid.ChunkSizeM, o = Plan.Grid.OriginM;
        (double x, double z, double y) = Sites(80, 5, 0, cs, o - Math.Floor(o / cs) * cs, o - Math.Floor(o / cs) * cs).First();
        StampEditResult r = w.Place(Circle(w, x, z, y + 1, r: 30, falloff: 30));
        Assert.That(r.Accepted, Is.True, string.Join("; ", r.Reasons));
        Assert.That(r.Changed.Count(c => c.Revision > 0), Is.GreaterThanOrEqualTo(4));

        var edited = r.Dirty.ToHashSet();
        foreach ((int cx, int cz) in edited)
        {
            ChunkData a = Published(w, cx, cz);
            ChunkData b = ChunkCodec.Decode(Base(cx, cz));
            Assert.That(StampWorld.SameHydrology(b, a), Is.True, $"hydrology (wet bits, water levels) {cx}_{cz}");
            if (edited.Contains((cx + 1, cz)) || w.RevisionOf(cx, cz) > 0)
            {
                AssertSeam(a, Published(w, cx + 1, cz), east: true);
                AssertSeam(a, Published(w, cx, cz + 1), east: false);
                AssertSeam(Published(w, cx - 1, cz), a, east: true);
                AssertSeam(Published(w, cx, cz - 1), a, east: false);
            }
        }
    }

    /// <summary>Shared edge posts of two neighbours: heights, ground colour, AO, horizon, water — byte for byte.</summary>
    private static void AssertSeam(ChunkData a, ChunkData b, bool east)
    {
        int pps = a.PostsPerSide;
        for (int t = 0; t < pps; t++)
        {
            int ka = east ? t * pps + (pps - 1) : (pps - 1) * pps + t;
            int kb = east ? t * pps : t;
            string where = $"{a.Cx}_{a.Cz}|{b.Cx}_{b.Cz} post {t}";
            Assert.That(BitConverter.SingleToInt32Bits(a.Heights[ka]), Is.EqualTo(BitConverter.SingleToInt32Bits(b.Heights[kb])), "height " + where);
            Assert.That(a.Ground[ka], Is.EqualTo(b.Ground[kb]), "ground colour " + where);
            Assert.That(a.Ao[ka], Is.EqualTo(b.Ao[kb]), "ao " + where);
            for (int d = 0; d < 8; d++)
            {
                Assert.That(a.Horizon[ka * 8 + d], Is.EqualTo(b.Horizon[kb * 8 + d]), $"horizon {d} " + where);
            }

            if (a.Water is not null && b.Water is not null)
            {
                Assert.That(BitConverter.SingleToInt32Bits(a.Water[ka]), Is.EqualTo(BitConverter.SingleToInt32Bits(b.Water[kb])), "water " + where);
            }
        }
    }

    [Test]
    public void Props_NoneInsideInner_ContactOnTheNewSurface()
    {
        StampWorld w = NewWorld();
        (double x, double z, double y) = DrySite(120, 6);
        Stamp s = Circle(w, x, z, y + 1.5, r: 30, falloff: 30);
        StampEditResult r = w.Place(s);
        Assert.That(r.Accepted, Is.True, string.Join("; ", r.Reasons));
        // Every scatter class (flags bits 0–3 = TERRA's ScatterClass, CLASS_NAMES order): all but waterplant (on the water),
        // building and dressing (town/lair layouts, not scatter).
        string[] names = ["tree", "rock", "log", "bush", "waterplant", "flower", "mushroom", "grass", "tree_ancient", "sapling", "pebbles", "building", "dressing"];
        var notScatter = new HashSet<string> { "waterplant", "building", "dressing" };
        int inInnerBefore = 0;
        foreach ((int cx, int cz) in r.Dirty)
        {
            ChunkData b0 = BaseChunk(cx, cz);
            inInnerBefore += b0.Instances.Count(p => !notScatter.Contains(names[p.Flags & 0xF])
                && s.DistanceToInner(b0.OriginX + p.X, b0.OriginZ + p.Z) <= 0);
        }

        Assert.That(inInnerBefore, Is.GreaterThan(0), "precondition: the base terrain had scatter inside the inner region");
        int checkedProps = 0, nearStamp = 0;
        foreach ((int cx, int cz) in r.Dirty)
        {
            ChunkData c = Published(w, cx, cz);
            foreach (PropInstance p in c.Instances)
            {
                string cls = names[p.Flags & 0xF];
                if (notScatter.Contains(cls))
                {
                    continue;
                }

                double wx = c.OriginX + p.X, wz = c.OriginZ + p.Z;
                double d = s.DistanceToInner(wx, wz);
                Assert.That(d, Is.GreaterThan(0), $"{cls} inside the inner region at ({wx:F1}, {wz:F1})");
                Assert.That(Math.Abs(p.Y - SurfaceY(c, wx, wz)), Is.LessThanOrEqualTo(0.001), $"contact at ({wx:F1}, {wz:F1})");
                checkedProps++;
                nearStamp += s.WeightAt(d) > 0 ? 1 : 0;
            }
        }

        Assert.That(checkedProps, Is.GreaterThan(100));
        Assert.That(nearStamp, Is.GreaterThan(0), "some props stand in the falloff band (re-seated on the stamped surface)");
    }

    [Test]
    public void FalloffSlope_StaysWithinTheLimit_OrTheStampIsRejected()
    {
        // Moderately rolling ground: a 6 m lift with a 4 m falloff makes a ~56° bank → rejected; a 40 m falloff passes.
        StampWorld w = NewWorld(new StampRules { MaxSlopeDeg = 35, MaxDeltaM = 8 });
        (double x, double z, double y) = DrySite(120, 6);
        StampEditResult steep = w.Place(Circle(w, x, z, y + 6, r: 20, falloff: 4));
        Assert.That(steep.Accepted, Is.False);
        Assert.That(steep.Reasons, Has.Some.Contains("steeper than 35°"));
        Assert.That(w.Revisions(), Is.Empty, "a rejected stamp changes nothing");

        StampEditResult gentle = w.Place(Circle(w, x, z, y + 6, r: 20, falloff: 40));
        Assert.That(gentle.Accepted, Is.True, string.Join("; ", gentle.Reasons));
        double limit = Math.Tan(35 * Math.PI / 180);
        foreach ((int cx, int cz) in gentle.Dirty)
        {
            ChunkData now = Published(w, cx, cz), was = ChunkCodec.Decode(Base(cx, cz));
            for (int j = 0; j < now.CellsPerChunk; j++)
            {
                for (int i = 0; i < now.CellsPerChunk; i++)
                {
                    double sNow = StampWorld.CellSlope(now, i, j);
                    Assert.That(sNow <= limit || sNow <= StampWorld.CellSlope(was, i, j) + 1e-6, Is.True, $"facet {cx}_{cz} ({i}, {j})");
                }
            }
        }
    }

    [Test]
    public void MaxDelta_IsEnforced()
    {
        StampWorld w = NewWorld(new StampRules { MaxDeltaM = 3 });
        (double x, double z, double y) = DrySite(120, 6);
        StampEditResult r = w.Place(Circle(w, x, z, y + 5, falloff: 60));
        Assert.That(r.Accepted, Is.False);
        Assert.That(r.Reasons, Has.Some.Contains("exceeds 3 m"));
    }

    [Test]
    public void Water_InnerNeverOnWater_TargetAboveLevelPlusMargin_ForbiddenModeRefusesAny()
    {
        (double sx, double sz, double level) = LakeShore();
        // Inner over the lake: rejected in every mode. The slope rule is relaxed here: TERRA stops the falloff at the water edge,
        // so a stamp above the shore leaves a bank there; the slope rule has its own test.
        StampWorld w = NewWorld(new StampRules { MaxSlopeDeg = 60 });
        StampEditResult onLake = w.Place(Circle(w, sx, sz, level + 2, r: 40, falloff: 20));
        Assert.That(onLake.Accepted, Is.False);
        Assert.That(onLake.Reasons, Has.Some.Contains("water cells"));

        // A small stamp on the shore, inner on land, falloff reaching the water: the target must clear level + 0.5 m.
        (double lx, double lz) = Landward(sx, sz, 56);
        StampEditResult low = w.Place(Circle(w, lx, lz, level + 0.2, r: 6, falloff: 48));
        Assert.That(low.Reasons, Has.Some.Contains("below the water level"), string.Join("; ", low.Reasons));
        Assert.That(low.MaxWaterLevel, Is.EqualTo(level).Within(0.01));

        StampEditResult ok = w.Place(Circle(w, lx, lz, Math.Max(level + 0.6, BaseY(lx, lz)), r: 6, falloff: 48));
        Assert.That(ok.Accepted, Is.True, string.Join("; ", ok.Reasons));
        Assert.That(ok.Dirty.Any(d => BaseChunk(d.Cx, d.Cz).WetBits is not null), Is.True, "precondition: water in the dirty set");
        foreach ((int cx, int cz) in ok.Dirty)
        {
            Assert.That(StampWorld.SameHydrology(BaseChunk(cx, cz), Published(w, cx, cz)), Is.True, $"hydrology {cx}_{cz}");
        }

        StampWorld f = NewWorld(new StampRules { Water = WaterMode.Forbidden });
        StampEditResult forbidden = f.Place(Circle(f, lx, lz, Math.Max(level + 0.6, BaseY(lx, lz)), r: 6, falloff: 48));
        Assert.That(forbidden.Accepted, Is.False);
        Assert.That(forbidden.Reasons, Has.Some.Contains("forbidden"));
    }

    /// <summary>A lake cell with land on one side: (shore point on the water, lake level).</summary>
    private static (double X, double Z, double Level) LakeShore()
    {
        CoarseGrid cg = Plan.Water.Height;
        int n = cg.Posts;
        for (int j = 4; j < n - 4; j++)
        {
            for (int i = 4; i < n - 8; i++)
            {
                int k = j * n + i;
                // A lake run of ≥ 3 cells along x, then ≥ 4 land cells: a straight shore, landward = +x.
                if (Plan.Water.Kind[k] == 2 && Plan.Water.Kind[k - 1] == 2 && Plan.Water.Kind[k - 2] == 2
                    && Plan.Water.Kind[k + 1] == 0 && Plan.Water.Kind[k + 2] == 0 && Plan.Water.Kind[k + 3] == 0 && Plan.Water.Kind[k + 4] == 0
                    && Plan.Water.Kind[k + n] == 2 && Plan.Water.Kind[k - n] == 2)
                {
                    return (cg.Coord(i), cg.Coord(j), Plan.Water.LakeLevel[k]);
                }
            }
        }

        throw new InvalidOperationException("no straight lake shore");
    }

    private static (double X, double Z) Landward(double x, double z, double m) => (x + m, z);

    [Test]
    public void RoadBeds_WinByDefault_AbsorbToggleFlattensThem()
    {
        Road road = Plan.Roads.Roads.OrderByDescending(r => r.X.Length).First();
        int mid = road.X.Length / 2;
        double x = road.X[mid], z = road.Z[mid];
        double y = BaseY(x, z);

        StampWorld win = NewWorld(new StampRules { MaxSlopeDeg = 89, MaxDeltaM = 20 });
        StampEditResult a = win.Place(Circle(win, x, z, y + 2, r: 30, falloff: 30));
        Assert.That(a.Accepted, Is.True, string.Join("; ", a.Reasons));
        (int cx, int cz) = ChunkOf(x, z);
        Assert.That(SurfaceY(Published(win, cx, cz), x, z), Is.EqualTo(y).Within(1e-3), "road bed kept under the stamp");

        StampWorld absorb = NewWorld(new StampRules { MaxSlopeDeg = 89, MaxDeltaM = 20, Roads = RoadMode.Absorb });
        StampEditResult b = absorb.Place(Circle(absorb, x, z, y + 2, r: 30, falloff: 30));
        Assert.That(b.Accepted, Is.True, string.Join("; ", b.Reasons));
        Assert.That(SurfaceY(Published(absorb, cx, cz), x, z), Is.EqualTo(y + 2).Within(1e-3), "road bed flattened");

        // Toggling the rule live re-bakes: win → absorb gives absorb's bytes.
        Assert.That(win.SetRules(win.Rules with { Roads = RoadMode.Absorb }).Accepted, Is.True);
        Assert.That(SurfaceY(Published(win, cx, cz), x, z), Is.EqualTo(y + 2).Within(1e-3));
    }

    [Test]
    public void Moving_ReBakesOldAndNewArea_UntouchedChunksKeepTheirRevision()
    {
        StampWorld w = NewWorld();
        // The two farthest-apart of the first eight dry sites: their dirty sets cannot overlap (reach 210 m).
        var sites = Sites(80, 4, 0, 64, 13, 7).Take(8).ToArray();
        var pair = (from p in sites from q in sites orderby -((p.X - q.X) * (p.X - q.X) + (p.Z - q.Z) * (p.Z - q.Z)) select (p, q)).First();
        ((double x, double z, double y), (double x2, double z2, double y2)) = pair;
        Assert.That(Math.Abs(x2 - x) + Math.Abs(z2 - z), Is.GreaterThan(1200), "far apart");
        Stamp a = Circle(w, x, z, y + 0.5), b = Circle(w, x2, z2, y2 + 0.5);
        Assert.That(w.Place(a).Accepted && w.Place(b).Accepted, Is.True);
        var before = w.Revisions().ToDictionary(r => (r.Cx, r.Cz), r => r.Revision);
        // Move a by 40 m: b's chunks keep their revisions.
        StampEditResult m = w.Place(a with { X = x + 40 });
        Assert.That(m.Accepted, Is.True, string.Join("; ", m.Reasons));
        var bChunks = WorldGenerator.OverlayDirtyChunks(Plan, b.Bounds().MinX, b.Bounds().MinZ, b.Bounds().MaxX, b.Bounds().MaxZ).ToHashSet();
        Assert.That(bChunks.Overlaps(m.Dirty), Is.False, "precondition: the move does not reach b");
        foreach ((int cx, int cz) in bChunks)
        {
            Assert.That(w.RevisionOf(cx, cz), Is.EqualTo(before.GetValueOrDefault((cx, cz))), $"b's chunk {cx}_{cz}");
        }

        // A point of a's old inner region that the moved stamp no longer reaches is back at its base height.
        (double ox, double oz) = (x - 20, z);
        Assert.That(a.Weight(ox, oz), Is.EqualTo(1), "precondition: inside the old inner region");
        Assert.That((a with { X = x + 40 }).Weight(ox, oz), Is.Zero, "precondition: outside the moved stamp");
        (int ocx, int ocz) = ChunkOf(ox, oz);
        Assert.That(SurfaceY(Published(w, ocx, ocz), ox, oz), Is.EqualTo(BaseY(ox, oz)).Within(1e-3), "old area re-baked");

        Assert.That(m.Changed.All(c => c.Revision == 0 || !before.ContainsValue(c.Revision)), Is.True, "new revisions are new numbers");
    }

    [Test]
    public void Surface_IsPaintedInsideInnerOnly()
    {
        StampWorld w = NewWorld();
        (double x, double z, double y) = DrySite(80, 4);
        StampEditResult r = w.Place(Circle(w, x, z, y + 0.5, r: 20, falloff: 20, surface: Terra.Bake.Surfaces.TownGround));
        Assert.That(r.Accepted, Is.True, string.Join("; ", r.Reasons));
        (int cx, int cz) = ChunkOf(x, z);
        ChunkData c = Published(w, cx, cz);
        int i = (int)((x - c.OriginX) / c.SpacingM), j = (int)((z - c.OriginZ) / c.SpacingM);
        Assert.That(c.Surface[j * c.CellsPerChunk + i], Is.EqualTo(Terra.Bake.Surfaces.TownGround));
        ChunkData b = ChunkCodec.Decode(Base(cx, cz));
        Assert.That(b.Surface[j * c.CellsPerChunk + i], Is.Not.EqualTo(Terra.Bake.Surfaces.TownGround));
        // Beyond the dither band (inner + 40 % of the falloff), every dry cell keeps TERRA's surface.
        double band = 20 + 20 * StampOverlay.PaintDitherBand;
        int outside = 0;
        foreach ((int dcx, int dcz) in r.Dirty)
        {
            ChunkData now = Published(w, dcx, dcz), was = BaseChunk(dcx, dcz);
            for (int k = 0; k < now.Surface.Length; k++)
            {
                double px = now.OriginX + (k % now.CellsPerChunk + 0.5) * now.SpacingM, pz = now.OriginZ + (k / now.CellsPerChunk + 0.5) * now.SpacingM;
                if (Math.Sqrt((px - x) * (px - x) + (pz - z) * (pz - z)) > band + 3)
                {
                    Assert.That(now.Surface[k], Is.EqualTo(was.Surface[k]), $"cell ({px}, {pz}) outside the paint");
                    outside++;
                }
            }
        }

        Assert.That(outside, Is.GreaterThan(1000));
    }

    [Test]
    public void CellSlope_OfAKnownPlane_IsItsGradient_WhateverTheDiagonal()
    {
        var c = new ChunkData(0, 0, 0, 0, 4, 8);
        for (int k = 0; k < c.Heights.Length; k++)
        {
            int i = k % 9, j = k / 9;
            c.Heights[k] = (float)(0.3 * i * 4 + 0.4 * j * 4); // gradient (0.3, 0.4): slope 0.5
        }

        for (int cell = 0; cell < 64; cell++)
        {
            ChunkData.SetBit(c.DiagonalBits, cell, cell % 3 == 0);
        }

        for (int j = 0; j < 8; j++)
        {
            for (int i = 0; i < 8; i++)
            {
                Assert.That(StampWorld.CellSlope(c, i, j), Is.EqualTo(0.5).Within(1e-5));
            }
        }
    }

    [Test]
    public void BadStampsAndRules_AreRefused()
    {
        StampWorld w = NewWorld();
        (double x, double z, double y) = DrySite(80, 4);
        Assert.That(w.Place(Circle(w, x, z, double.NaN)).Accepted, Is.False, "NaN target");
        Assert.That(w.Place(Circle(w, x, z, y) with { CornerM = double.NaN, Shape = StampShape.RoundedRect, HalfZM = 5 }).Accepted, Is.False);
        Assert.That(w.Place(Circle(w, x, z, y) with { FalloffM = double.PositiveInfinity }).Accepted, Is.False);
        Assert.That(w.Place(Circle(w, x, z, y) with { Shape = (StampShape)5 }).Accepted, Is.False, "unknown shape");
        Assert.That(w.Place(Circle(w, x, z, y) with { Id = 999_999 }).Accepted, Is.False, "unknown id");
        Assert.That(w.Revisions(), Is.Empty);
        Assert.Throws<ArgumentException>(() => new StampRules { Water = (WaterMode)7 }.Validate());
        Assert.Throws<ArgumentException>(() => new StampRules { Roads = (RoadMode)3 }.Validate());
    }

    [Test]
    public void MaxDelta_IsMeasuredFromTheBase_NoRatchetByRePlacing()
    {
        (double x, double z, double _) = DrySite(80, 4);
        // The base range under the stamp's reach sets the rule so that the first placement passes and the re-placement, only
        // 1.5 m above what is published but beyond the cap from the base, fails.
        double lo = double.MaxValue, hi = double.MinValue;
        for (double ox = -24; ox <= 24; ox += 2)
        {
            for (double oz = -24; oz <= 24; oz += 2)
            {
                if (ox * ox + oz * oz <= 24 * 24) // the inner region, where the weight is 1: the largest |Δy| is there
                {
                    double b = BaseY(x + ox, z + oz);
                    lo = Math.Min(lo, b);
                    hi = Math.Max(hi, b);
                }
            }
        }

        double cap = hi - lo + 1.5;
        StampWorld w = NewWorld(new StampRules { MaxDeltaM = cap, MaxSlopeDeg = 60 });
        Stamp s = Circle(w, x, z, hi + 1, falloff: 60);
        StampEditResult first = w.Place(s);
        Assert.That(first.Accepted, Is.True, string.Join("; ", first.Reasons));
        StampEditResult again = w.Place(s with { TargetY = hi + 2.5 });
        Assert.That(again.Accepted, Is.False, "1.5 m from what is published, but more than the cap from the base");
        Assert.That(again.Reasons, Has.Some.Contains("exceeds"));
    }

    /// <summary>
    /// Writes an edited chunk + expected collision samples for the TS walk-sampler check (web/test/walk-sampler.test.ts): the
    /// editor's sampler (TERRA's sampleGround) must agree with this collision sample on the stamped triangles within 1 mm.
    /// </summary>
    [Test]
    public void WalkSamplerFixture_IsWritten()
    {
        StampWorld w = NewWorld();
        (double x, double z, double y) = DrySite(120, 6);
        Assert.That(w.Place(Circle(w, x, z, y + 2, r: 25, falloff: 35)).Accepted, Is.True);
        (int cx, int cz) = ChunkOf(x, z);
        byte[] bytes = w.Get(cx, cz, w.RevisionOf(cx, cz)).Bytes;
        ChunkData c = ChunkCodec.Decode(bytes);
        var rng = new Random(5);
        var samples = new List<double[]>();
        for (int k = 0; k < 10_000; k++)
        {
            double lx = rng.NextDouble() * c.CellsPerChunk * c.SpacingM, lz = rng.NextDouble() * c.CellsPerChunk * c.SpacingM;
            samples.Add([lx, lz, SurfaceY(c, c.OriginX + lx, c.OriginZ + lz)]);
        }

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Dyntr.slnx")))
        {
            root = root.Parent;
        }

        Assert.That(root, Is.Not.Null, "DYNTR root (Dyntr.slnx) above the test binaries");
        string dir = Path.Combine(root.FullName, "generated", "fixtures");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "edited-chunk.bin"), bytes);
        File.WriteAllText(Path.Combine(dir, "edited-chunk-samples.json"), System.Text.Json.JsonSerializer.Serialize(samples));
        Assert.That(c.Heights.Zip(ChunkCodec.Decode(Base(cx, cz)).Heights).Count(p => p.First != p.Second), Is.GreaterThan(100));
    }
}
