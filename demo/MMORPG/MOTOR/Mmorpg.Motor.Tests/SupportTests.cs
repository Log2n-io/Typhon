using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mmorpg.Motor.Tests;

/// <summary>
/// <see cref="MotorQuery.SupportAt"/> (slice 1, remote y reconstruction): paths walked with the hint chained from the previous
/// answer, as CLINT/SHARD do per tick. <c>golden/support.json</c> is written by C# and replayed bit for bit by TS
/// (support.test.ts).
/// </summary>
public class SupportTests
{
    // fixture, x0, z0, x1, z1, seed hint, points: walked from (x0, z0) to (x1, z1), hint = previous y.
    private static readonly (string Fixture, double X0, double Z0, double X1, double Z1, double Hint, int N)[] Paths =
    [
        ("kit", 0, -26, 0, -14, 0, 121),       // at the stairs from behind (4 m back wall), then off their foot
        ("kit", 0, -14, 0, -26, 99, 121),      // seeded far above: lands, climbs the ramp 0 → 4 m, drops 4 m off its top
        ("kit", -3, 20, 3, 20, 0, 61),         // onto the box (scaled 1.25) and off its far side
        ("kit", 0, 20, 4, 20, 2.5, 41),        // standing on the box top, stepping off the ledge
        ("kit", -7, 18, -3, 18, 0, 41),        // across the table
        ("kit", 14, -20, 26, -20, 0, 121),     // through the doorway (door closed: its sill/leaf)
        ("terra-hills", 520, -250, 1020, 250, 0, 401),  // loaded chunks 6..7 × 3..4: hills and a lake bed
        ("kit", 118, 0, 138, 0, 0, 21),        // across the world edge (x = 128): None keeps the last y
    ];

    [Test]
    public void SupportAt_Golden()
    {
        string path = Path.Combine(Golden.Root, "support.json");
        MotorParams p = MotorParams.Default;
        var paths = new JsonArray();
        var cache = new Dictionary<string, MotorWorld>();
        int down = 0;
        foreach (var q in Paths)
        {
            MotorWorld w = cache.TryGetValue(q.Fixture, out MotorWorld cw) ? cw : cache[q.Fixture] = Golden.LoadFixture(q.Fixture);
            float y = (float)q.Hint;
            var pts = new JsonArray();
            for (int k = 0; k < q.N; k++)
            {
                double x = q.X0 + (q.X1 - q.X0) * k / (q.N - 1);
                double z = q.Z0 + (q.Z1 - q.Z0) * k / (q.N - 1);
                float prev = y;
                SupportKind kind = MotorQuery.SupportAt(w, in p, x, z, y, [], ref y);
                if (prev - y > p.StepUp)
                {
                    down++;
                }
                Assert.That(y - prev, Is.LessThanOrEqualTo(p.StepUp + 1e-6).Or.Matches<float>(_ => kind == SupportKind.Terrain), $"{q.Fixture} {k}: a collider climb > stepUp");
                pts.Add(new JsonArray((int)kind, BitConverter.SingleToInt32Bits(y)));
            }
            paths.Add(new JsonObject
            {
                ["fixture"] = q.Fixture, ["x0"] = q.X0, ["z0"] = q.Z0, ["x1"] = q.X1, ["z1"] = q.Z1, ["hint"] = q.Hint, ["n"] = q.N, ["expect"] = pts,
            });
        }
        // Overlap probes: a grid over the box, table and doorway at feet 0 (C# double, round-tripped by JSON).
        var ov = new JsonArray();
        MotorWorld kit = cache["kit"];
        int inside = 0;
        foreach ((double cx, double cz) in new[] { (0.0, 20.0), (-5.0, 18.0), (20.0, -20.0) })
        {
            for (double dx = -2; dx <= 2; dx += 0.25)
            {
                for (double dz = -2; dz <= 2; dz += 0.25)
                {
                    double d = MotorQuery.Overlap(kit, in p, cx + dx, 0, cz + dz, []);
                    inside += d > 0 ? 1 : 0;
                    ov.Add(new JsonArray(cx + dx, 0.0, cz + dz, d));
                }
            }
        }
        Assert.That(inside, Is.GreaterThan(20), "the probes must hit solids");
        Assert.That(inside, Is.LessThan(ov.Count), "and miss them");

        Assert.That(down, Is.GreaterThanOrEqualTo(2), "paths must step down by more than stepUp (seeded high, box ledge) and land below");

        if (Environment.GetEnvironmentVariable("MOTOR_GOLDEN_WRITE") == "1")
        {
            File.WriteAllText(path, new JsonObject { ["doc"] = "MotorQuery.SupportAt paths, hint chained; expect = [kind, float32 bits]. Written by C# SupportTests.", ["paths"] = paths, ["overlap"] = ov }
                .ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
            Assert.Ignore("support.json written");
        }
        JsonNode g = JsonNode.Parse(File.ReadAllText(path));
        Assert.That(paths.ToJsonString(), Is.EqualTo(g["paths"].ToJsonString()));
        Assert.That(ov.ToJsonString(), Is.EqualTo(g["overlap"].ToJsonString()));
    }

    [Test]
    public void Overlap_StepsLeaveBodiesClear()
    {
        // The AC3 assertion shape: after every step the body is at most 1 mm into a solid (Skin, then one float32 rounding).
        MotorWorld w = Golden.LoadFixture("kit");
        w.AddColliders(Golden.Pile(40, 0, 20));
        MotorParams p = MotorParams.Default;
        var s = new MoverState { X = 0.2f, Y = 0.5f, Z = 20.1f, Fz = -1, Mode = MoveMode.Air };
        double worst = 0;
        int depen = 0;
        for (int k = 0; k < 3000; k++)
        {
            var input = new MoveInput { Forward = 1, Fx = (float)Math.Sin(k * 0.013), Fz = (float)-Math.Cos(k * 0.017) };
            StepResult r = Motor.Step(w, in p, ref s, in input);
            depen += (r.Flags & StepFlags.Depenetrated) != 0 ? 1 : 0;
            if ((r.Flags & StepFlags.Wedged) == 0)
            {
                worst = Math.Max(worst, MotorQuery.Overlap(w, in p, s.X, s.Y, s.Z, []));
            }
        }
        Assert.That(worst, Is.LessThanOrEqualTo(0.001), "inside a solid by more than 1 mm after a step");
        TestContext.Out.WriteLine($"worst overlap {worst * 1000:F4} mm, Depenetrated on {depen} of 3000 steps");
    }

    [Test]
    public void LedgeStepDown_LandsBelow()
    {
        MotorWorld w = Golden.LoadFixture("kit");
        MotorParams p = MotorParams.Default;
        float y = 0;
        Assert.That(MotorQuery.SupportAt(w, in p, 0, 20, 0, [], ref y), Is.EqualTo(SupportKind.Terrain), "box top above hint + stepUp from the ground: ignored");
        Assert.That(MotorQuery.SupportAt(w, in p, 0, 20, 5, [], ref y), Is.EqualTo(SupportKind.Collider), "hint above the box: its top");
        float top = y;
        Assert.That(top, Is.GreaterThan(p.StepUp), "a ledge higher than stepUp");
        Assert.That(MotorQuery.SupportAt(w, in p, 6, 15, top, [], ref y), Is.EqualTo(SupportKind.Terrain), "off the ledge: the ground, not the old height");
        Assert.That(y, Is.EqualTo(0f));
    }

    [Test]
    public void SupportAt_Cost()
    {
        MotorWorld w = Golden.LoadFixture("kit");
        MotorParams p = MotorParams.Default;
        float y = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        const int N = 200_000;
        for (int k = 0; k < N; k++)
        {
            MotorQuery.SupportAt(w, in p, (k % 400) * 0.1 - 20, -20 + (k % 7) * 0.5, y, [], ref y);
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - a0;
        sw.Stop();
        Assert.That(bytes, Is.Zero, "zero allocation");
        TestContext.Out.WriteLine($"SupportAt: {sw.Elapsed.TotalNanoseconds / N:F0} ns/call");
    }
}
