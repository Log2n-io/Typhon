using Mmorpg.Dyntr.Wear;
using Mmorpg.Terra;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using NUnit.Framework;

namespace Mmorpg.Dyntr.Tests;

/// <summary>D2: the wear field and its two profiles (rnd-dynamic-terrain.md §3.1, §6.2).</summary>
public class WearTests
{
    private const double Cell = 2;

    private static WearField Field(WearProfile p) => new(-512, 256, 4, Cell, p);

    /// <summary>
    /// Steady traffic along a straight line through cell centres (z = cell centre), one pass every <c>3600 / passesPerHour</c>
    /// seconds, scanning every <paramref name="scanS"/>. Returns the first time each state was reached on the centre cell.
    /// </summary>
    private static Dictionary<WearState, double> Traffic(WearField f, double passesPerHour, double untilS, double scanS = 30)
    {
        var reached = new Dictionary<WearState, double>();
        double gap = 3600 / passesPerHour, nextPass = 0, nextScan = scanS;
        double speed = f.Profile.WalkSpeedMps, z = -511 + 64 * Cell; // a cell-centre row inside tile (0, 0)
        double x0 = -500, x1 = -300, passS = (x1 - x0) / speed;
        while (f.Time < untilS)
        {
            double next = Math.Min(nextPass, nextScan);
            f.Advance(next - f.Time);
            if (next == nextPass)
            {
                f.DepositSegment(x0, z, x1, z, passS);
                nextPass += gap;
            }
            else
            {
                f.Scan();
                WearState s = f.StateAt(-400, z);
                reached.TryAdd(s, f.Time);
                nextScan += scanS;
            }
        }

        return reached;
    }

    private static double FadeTime(WearField f, double scanS = 60)
    {
        double z = -511 + 64 * Cell;
        for (int i = 0; i < 400; i++)
        {
            f.DepositSegment(-500, z, -300, z, 200 / f.Profile.WalkSpeedMps);
        }

        f.Scan();
        Assert.That(f.StateAt(-400, z), Is.EqualTo(WearState.Packed), "saturated before the fade");
        Assert.That(f.WearAt(-400, z), Is.EqualTo(255).Within(1e-3));
        double t0 = f.Time;
        while (f.StateAt(-400, z) != WearState.Grass)
        {
            f.Advance(scanS);
            f.Scan();
            Assert.That(f.Time - t0, Is.LessThan(f.Profile.FadeS * 2), "never faded");
        }

        return f.Time - t0;
    }

    [TestCase("demo")]
    [TestCase("live")]
    public void Path_FormsWithinTheProfileTime_UnderItsReferenceTraffic(string name)
    {
        WearProfile p = WearProfile.ByName(name);
        WearField f = Field(p);
        Dictionary<WearState, double> reached = Traffic(f, p.RefPassesPerHour, p.FormS * 1.5, scanS: Math.Max(10, p.FormS / 200));
        Assert.That(reached.ContainsKey(WearState.Earth), Is.True, "the path never formed");
        // Loïc's windows: demo 10–15 min, live 2–3 h. The quantisation of passes and scans keeps it within ±10 % of FormS.
        double lo = name == "demo" ? 10 * 60 : 2 * 3600, hi = name == "demo" ? 15 * 60 : 3 * 3600;
        Assert.That(reached[WearState.Earth], Is.InRange(lo, hi), $"{name}: earth at {reached[WearState.Earth] / 60:F1} min");
        if (name == "live")
        {
            // "trampled visible at ~20 min"
            Assert.That(reached[WearState.Trampled], Is.InRange(12 * 60, 30 * 60), $"trampled at {reached[WearState.Trampled] / 60:F1} min");
        }
    }

    [TestCase("demo")]
    [TestCase("live")]
    public void AbandonedPath_FadesWithinTheProfileTime(string name)
    {
        WearProfile p = WearProfile.ByName(name);
        double t = FadeTime(Field(p), scanS: p.FadeS / 500);
        double lo = name == "demo" ? 3600 : 3 * 86400, hi = name == "demo" ? 2 * 3600 : 7 * 86400; // demo 1–2 h, live 3–7 days
        Assert.That(t, Is.InRange(lo, hi), $"{name}: faded in {t / 3600:F2} h");
    }

    [Test]
    public void LightTraffic_BelowTheDecay_NeverLeavesGrass()
    {
        WearProfile p = WearProfile.Demo;
        WearRates r = p.Derive(Cell);
        double breakEven = r.DecayPerS / r.PerPass * 3600; // passes/h at which deposit = decay
        WearField f = Field(p);
        Dictionary<WearState, double> reached = Traffic(f, breakEven * 0.8, 6 * 3600);
        Assert.That(reached.Keys, Is.EquivalentTo(new[] { WearState.Grass }));
    }

    [Test]
    public void States_HaveHysteresis_NoFlickerAtABandEdge()
    {
        WearProfile p = WearProfile.Demo;
        WearState s = WearState.Grass;
        int changes = 0;
        // Wear wobbling ±(band/2 − 1) around the earth threshold: one rise, then no flicker.
        for (int i = 0; i < 200; i++)
        {
            double v = p.EarthAt + (i % 2 == 0 ? 1 : -(p.Band / 2.0 - 1));
            WearState n = p.Next(s, v);
            changes += n != s ? 1 : 0;
            s = n;
        }

        Assert.That(s, Is.EqualTo(WearState.Earth));
        Assert.That(changes, Is.EqualTo(1), "grass → earth once (skipping trampled in one step), never back");
        Assert.That(p.Next(WearState.Earth, p.EarthAt - p.Band - 0.01), Is.EqualTo(WearState.Trampled));
        Assert.That(p.Next(WearState.Grass, 255), Is.EqualTo(WearState.Packed));
        Assert.That(p.Next(WearState.Packed, 0), Is.EqualTo(WearState.Grass));
    }

    [Test]
    public void StateLadder_IsMonotonicUnderSteadyTraffic()
    {
        WearField f = Field(WearProfile.Demo);
        double z = -511 + 64 * Cell;
        WearState prev = WearState.Grass;
        for (int i = 0; i < 400; i++)
        {
            f.DepositSegment(-500, z, -300, z, 200 / 1.4);
            f.Advance(30);
            f.Scan();
            WearState s = f.StateAt(-400, z);
            Assert.That(s, Is.GreaterThanOrEqualTo(prev));
            prev = s;
        }

        Assert.That(prev, Is.EqualTo(WearState.Packed));
    }

    [Test]
    public void Tiles_AreSparse_RevisionsUnique_DroppedWhenBackToGrass()
    {
        WearField f = Field(WearProfile.Demo);
        Assert.That(f.TileCount, Is.Zero);
        double z = -511 + 64 * Cell;
        for (int i = 0; i < 100; i++)
        {
            f.DepositSegment(-500, z, -300, z, 200 / 1.4); // tile (0, 0) only
        }

        Assert.That(f.TileCount, Is.EqualTo(1));
        Assert.That(f.RevisionOf(0, 0), Is.Zero, "nothing published before a scan");
        Assert.That(f.EncodeStates(0, 0), Is.Null);
        List<(int Cx, int Cz, int Revision)> c1 = f.Scan();
        Assert.That(c1, Is.EqualTo(new[] { (0, 0, 1) }));
        Assert.That(f.EncodeStates(0, 0), Has.Length.EqualTo(128 * 128 / 4));
        Assert.That(f.EncodeU8(0, 0), Has.Length.EqualTo(128 * 128));
        Assert.That(f.Scan(), Is.Empty, "no state change → no new revision");

        f.Advance(WearProfile.Demo.FadeS * 1.2);
        List<(int Cx, int Cz, int Revision)> c2 = f.Scan();
        Assert.That(c2, Is.EqualTo(new[] { (0, 0, 0) }), "back to grass in this scan: reported as revision 0, not published then dropped");
        Assert.That(f.TileCount, Is.Zero, "all grass, all zero → dropped");
        Assert.That(f.Revisions(), Is.Empty);

        for (int i = 0; i < 100; i++)
        {
            f.DepositSegment(-500, z, -300, z, 200 / 1.4);
        }

        Assert.That(f.Scan()[0].Revision, Is.EqualTo(2), "a re-created tile never reuses a revision");
        Assert.That(f.RevisionOf(-1, 0), Is.Zero, "out-of-world chunk: no tile, no aliasing");
        Assert.That(f.EncodeU8(4, 0), Is.Null);
        Assert.That(f.EncodeU8(-1, 1), Is.Null, "(-1, 1) must not alias tile (N-1, 0)");
    }

    [Test]
    public void RevisionsContinue_FromTheGivenBase()
    {
        var f = new WearField(-512, 256, 4, Cell, WearProfile.Demo, firstRevision: 5_000_000);
        double z = -511 + 64 * Cell;
        for (int i = 0; i < 20; i++)
        {
            f.DepositSegment(-500, z, -300, z, 200 / 1.4);
        }

        Assert.That(f.Scan()[0].Revision, Is.EqualTo(5_000_001));
        Assert.That(f.LastRevision, Is.EqualTo(5_000_001));
    }

    [TestCase("live", 1.0, 6 * 86400.0)]
    [TestCase("live", 10.0, 6 * 86400.0)]
    [TestCase("demo", 0.1, 2 * 3600.0)]
    public void CompactStore_ShortScans_DecayLikeTheExactStore(string profile, double scanS, double untilS)
    {
        // A 4 × 4-cell world (8 m chunk) so millions of scans stay cheap. The compact store's epoch must keep the sub-quantum
        // remainder: with 1 s scans in the live profile one quantum (~6.9 s) never elapses between two scans.
        WearProfile p = WearProfile.ByName(profile);
        WearField[] f = [new(0, 8, 1, Cell, p, WearStorage.Compact), new(0, 8, 1, Cell, p, WearStorage.Exact)];
        foreach (WearField x in f)
        {
            for (int i = 0; i < 400; i++)
            {
                x.Deposit(3, 3, 10);
            }

            x.Scan();
        }

        Assert.That(f[1].WearAt(3, 3), Is.EqualTo(255).Within(1e-3), "saturated");
        double worst = 0, zeroCompact = -1, zeroExact = -1;
        for (double t = 0; t < untilS; t += scanS)
        {
            foreach (WearField x in f)
            {
                x.Advance(scanS);
                x.Scan();
            }

            double a = f[0].WearAt(3, 3), b = f[1].WearAt(3, 3);
            worst = Math.Max(worst, Math.Abs(a - b));
            if (zeroCompact < 0 && a <= 0)
            {
                zeroCompact = f[0].Time;
            }

            if (zeroExact < 0 && b <= 0)
            {
                zeroExact = f[1].Time;
            }
        }

        Assert.That(worst, Is.LessThanOrEqualTo(1.0), $"{profile}, {scanS} s scans: worst |compact − exact| = {worst:F3} u8");
        Assert.That(zeroExact, Is.GreaterThan(0), "the exact store faded to zero");
        Assert.That(zeroCompact, Is.EqualTo(zeroExact).Within(Math.Max(scanS, 1 / (p.Derive(Cell).DecayPerS)) + scanS),
            "the compact store fades at the same time");
    }

    [Test]
    public void U8Tile_IsFrozenAtItsRevision()
    {
        WearField f = Field(WearProfile.Demo);
        double z = -511 + 64 * Cell;
        for (int i = 0; i < 5; i++)
        {
            f.DepositSegment(-500, z, -300, z, 200 / 1.4); // enough to leave grass, so the scan publishes a revision
        }

        Assert.That(f.Scan(), Has.Count.EqualTo(1));
        byte[] a = (byte[])f.EncodeU8(0, 0).Clone();
        f.DepositSegment(-500, z, -300, z, 200 / 1.4); // not yet scanned
        Assert.That(f.EncodeU8(0, 0), Is.EqualTo(a));
    }

    [TestCase("demo", 10.0)]
    [TestCase("demo", 100.0)]
    [TestCase("live", 60.0)]
    [TestCase("live", 3000.0)]
    public void CompactStore_MatchesExactDecay_WithinOneU8StepAtPublish(string profile, double scanS)
    {
        // Same walkers, same steps, same scans: the 4 B/cell store and the exact reference publish u8 tiles at most 1 apart.
        WorldPlan plan = TestWorlds.Plan8;
        WearProfile p = WearProfile.ByName(profile);
        var fields = new[] { WearStorage.Compact, WearStorage.Exact }
            .Select(s => new WearField(plan.Grid.OriginM, plan.Grid.ChunkSizeM, plan.Grid.ChunksPerSide, Cell, p, s)).ToArray();
        // Attraction off: it feeds the field back into the walkers, so sub-step store differences would change trajectories.
        var sims = fields.Select(f => new WalkerSim(plan, f, new WalkerParams { Count = 40, Seed = 9, AttractionM = 0 })).ToArray();
        double dt = 5, total = profile == "demo" ? 1.5 * 3600 : 6 * 3600, sinceScan = 0;
        int published = 0;
        double maxDiff = 0;
        for (double t = 0; t < total; t += dt)
        {
            for (int k = 0; k < 2; k++)
            {
                sims[k].Step(dt);
                fields[k].Advance(dt);
            }

            sinceScan += dt;
            if (sinceScan + 1e-9 < scanS)
            {
                continue;
            }

            sinceScan = 0;
            fields[0].Scan();
            fields[1].Scan();
            var held = fields[0].Revisions().Concat(fields[1].Revisions()).Select(r => (r.Cx, r.Cz)).Distinct();
            foreach ((int cx, int cz) in held)
            {
                published++;
                for (int c = 0; c < 128 * 128; c++)
                {
                    double x = plan.Grid.OriginM + (cx * 128 + c % 128 + 0.5) * Cell, zz = plan.Grid.OriginM + (cz * 128 + c / 128 + 0.5) * Cell;
                    maxDiff = Math.Max(maxDiff, Math.Abs(fields[0].WearAt(x, zz) - fields[1].WearAt(x, zz)));
                }
            }
        }

        Assert.That(published, Is.GreaterThan(5), "tiles compared");
        Assert.That(maxDiff, Is.LessThanOrEqualTo(1), $"{profile}, scan {scanS} s");
        Assert.That(fields[0].BytesPerCell, Is.EqualTo(4.25), "4 B store + 2-bit state (published copy deflated, per tile)");
        double perCell = (double)fields[0].HeldBytes / Math.Max(1, fields[0].TileCount) / (128 * 128);
        Assert.That(perCell, Is.LessThan(4.5), $"held bytes per cell with the deflated published copies: {perCell:F3}");
    }

    [Test]
    public void TrailAttraction_ConcentratesTrafficOnFewerTrails()
    {
        // Same walkers with and without attraction: attraction concentrates the same traffic on fewer cells (lanes merge), so
        // fewer cells are worn past trampled and the hottest cells are hotter.
        WorldPlan plan = TestWorlds.Plan8;
        (int Worn, int Earth) Run(double attraction)
        {
            var f = new WearField(plan.Grid.OriginM, plan.Grid.ChunkSizeM, plan.Grid.ChunksPerSide, Cell, WearProfile.Demo);
            var sim = new WalkerSim(plan, f, new WalkerParams { Count = 40, Seed = 4, AttractionM = attraction, LateralSigmaM = 1.5 });
            for (int t = 0; t < 2400; t++)
            {
                sim.Step(5);
                f.Advance(5);
            }

            f.Scan();
            int worn = 0, earth = 0;
            foreach ((int cx, int cz, int _) in f.Revisions())
            {
                foreach (byte v in f.EncodeU8(cx, cz))
                {
                    worn += v >= WearProfile.Demo.TrampledAt ? 1 : 0;
                    earth += v >= WearProfile.Demo.EarthAt ? 1 : 0;
                }
            }

            return (worn, earth);
        }

        (int wornOff, int earthOff) = Run(0);
        (int wornOn, int earthOn) = Run(0.6);
        // Lanes merging concentrate the same traffic: a larger share of the worn cells reaches bare earth.
        double on = (double)earthOn / wornOn, off = (double)earthOff / wornOff;
        Assert.That(on, Is.GreaterThan(off * 1.1), $"bare earth / worn: {earthOn}/{wornOn} with attraction, {earthOff}/{wornOff} without");
    }

    [Test]
    public void WalkerDeposit_DependsOnDistance_NotOnTheTickRate()
    {
        WorldPlan plan = TestWorlds.Plan8;
        (double Sum, long Deposits) Run(double dt)
        {
            var f = new WearField(plan.Grid.OriginM, plan.Grid.ChunkSizeM, plan.Grid.ChunksPerSide, Cell, WearProfile.Live);
            var sim = new WalkerSim(plan, f, new WalkerParams { Count = 30, Seed = 5 });
            for (double t = 0; t < 600 - 1e-9; t += dt)
            {
                sim.Step(dt);
                f.Advance(dt);
            }

            f.Scan();
            double sum = f.Revisions().Sum(r => f.EncodeU8(r.Cx, r.Cz).Sum(b => (double)b));
            return (sum, f.Deposits);
        }

        (double fine, long nFine) = Run(0.05);
        (double coarse, long nCoarse) = Run(5);
        Assert.That(fine, Is.GreaterThan(0));
        Assert.That(coarse, Is.EqualTo(fine).Within(2).Percent, "same wear at 20 ticks/s and at 0.2 ticks/s");
        Assert.That(nCoarse, Is.EqualTo(nFine).Within(1).Percent, "same number of deposit samples");
    }

    [Test]
    public void Walkers_AreDeterministic_AndWearOnlyLand()
    {
        // 8 km is the smallest size with towns AND a road (2 km has no POI, 4 km no town): every walker kind runs.
        WorldPlan plan = TestWorlds.Plan8;
        Assert.That(plan.Pois.Count(q => q.Type == PoiType.Town), Is.GreaterThanOrEqualTo(2));
        Assert.That(plan.Roads.Roads, Is.Not.Empty);
        byte[][] Run()
        {
            var f = new WearField(plan.Grid.OriginM, plan.Grid.ChunkSizeM, plan.Grid.ChunksPerSide, Cell, WearProfile.Demo);
            var sim = new WalkerSim(plan, f, new WalkerParams { Count = 40, Seed = 3 });
            Assert.That(sim.Positions().Select(w => w.Kind).Distinct().Count(), Is.EqualTo(3), "road, trip and wander walkers");
            for (int i = 0; i < 1800; i++)
            {
                sim.Step(1);
                f.Advance(1);
                if (i % 30 == 29)
                {
                    f.Scan();
                }
            }

            Assert.That(sim.DistanceM, Is.GreaterThan(40 * 1800 * 1.4 * 0.3), "walkers walked");
            // Wear only on land: no published cell above 0 on sea or lake (coarse water raster, as the walkers test it).
            CoarseGrid cg = plan.Water.Height;
            foreach ((int cx, int cz, int _) in f.Revisions())
            {
                byte[] u8 = f.EncodeU8(cx, cz);
                for (int c = 0; c < u8.Length; c++)
                {
                    if (u8[c] < 32)
                    {
                        continue;
                    }

                    double x = f.OriginM + (cx * f.CellsPerChunk + c % f.CellsPerChunk + 0.5) * f.CellM;
                    double z = f.OriginM + (cz * f.CellsPerChunk + c / f.CellsPerChunk + 0.5) * f.CellM;
                    int ci = Math.Clamp((int)Math.Round((x - cg.OriginM) / cg.CellM), 0, cg.Posts - 1);
                    int cj = Math.Clamp((int)Math.Round((z - cg.OriginM) / cg.CellM), 0, cg.Posts - 1);
                    byte kind = plan.Water.Kind[cj * cg.Posts + ci];
                    // Rivers only where a road crosses them (road followers use the bridges); travellers and wanderers never ford.
                    bool bridge = kind == 3 && plan.Roads.Roads.Any(r => Enumerable.Range(0, r.X.Length).Any(k => Math.Abs(r.X[k] - x) < 40 && Math.Abs(r.Z[k] - z) < 40));
                    Assert.That(kind == 0 || bridge, Is.True, $"worn cell at ({x}, {z}) is water (kind {kind})");
                }
            }

            return [.. f.Revisions().OrderBy(r => r.Cz).ThenBy(r => r.Cx).Select(r => f.EncodeU8(r.Cx, r.Cz))];
        }

        byte[][] a = Run(), b = Run();
        Assert.That(a, Is.Not.Empty);
        Assert.That(b, Is.EqualTo(a));
    }
}
