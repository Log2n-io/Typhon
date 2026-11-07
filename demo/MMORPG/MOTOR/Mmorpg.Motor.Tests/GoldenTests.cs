using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mmorpg.Motor.Tests;

/// <summary>
/// Golden vectors (D8, README §5): byte-identical with the TS suite. <c>MOTOR_GOLDEN_WRITE=1</c> rewrites sha256 and checkpoints
/// (C# is the authority); otherwise they are asserted. Each run also checks the ground invariant and that the vector really
/// exercises what it is named after.
/// </summary>
public class GoldenTests
{
    public static IEnumerable<string> Vectors() =>
        Directory.GetFiles(Path.Combine(Golden.Root, "vectors"), "*.json").Select(Path.GetFileNameWithoutExtension).Order();

    [TestCaseSource(nameof(Vectors))]
    public void Vector(string name)
    {
        string path = Path.Combine(Golden.Root, "vectors", name + ".json");
        JsonNode node = JsonNode.Parse(File.ReadAllText(path));
        Golden.Vector v = Golden.Parse(node);
        MotorWorld world = Golden.LoadFixture(v.Fixture);
        double chunk = world.SpacingM * 64;
        int steep = 0, landed = 0, jumps = 0, fell = 0, seams = 0, grounded = 0, caps = 0, rim = 0, walls = 0, slideCaps = 0, high = 0, crossings = 0, swim = 0, wade = 0, fast = 0;
        double inside = 0, contactSpeed = 0;
        MotorParams prm = Golden.Params(v);
        int[] buf = new int[Motor.MaxCandidates];
        double worst = 0;
        float px = 0, pz = 0;
        (string sha, SortedDictionary<int, string> cps) = Golden.Run(v, world, (int step, in MoverState s, in StepResult r) =>
        {
            Assert.That(float.IsFinite(s.X) && float.IsFinite(s.Y) && float.IsFinite(s.Z), $"step {step}: non-finite position");
            if (world.GroundAt(s.X, s.Z, out double h, out _, out _, out _))
            {
                if (s.Mode == MoveMode.Air && s.Y < h - MotorParams.Default.StepUp)
                {
                    rim++; // falling inside a hole, standing on its rim line (GroundAt reads the cell beyond)
                }
                else
                {
                    worst = Math.Max(worst, h - s.Y);
                }
            }
            steep += (r.Flags & StepFlags.SteepSlide) != 0 ? 1 : 0;
            landed += (r.Flags & StepFlags.Landed) != 0 ? 1 : 0;
            jumps += (r.Flags & StepFlags.Jumped) != 0 ? 1 : 0;
            fell += (r.Flags & StepFlags.Fell) != 0 ? 1 : 0;
            grounded += (r.Flags & StepFlags.Grounded) != 0 ? 1 : 0;
            caps += (r.Flags & StepFlags.IterationCap) != 0 ? 1 : 0;
            if (step > 1 && (Math.Floor((s.X - world.OriginX) / chunk) != Math.Floor((px - world.OriginX) / chunk)
                || Math.Floor((s.Z - world.OriginZ) / chunk) != Math.Floor((pz - world.OriginZ) / chunk)))
            {
                seams++;
            }
            // Doorway plane of door 1 (z = −20, x ∈ [19, 21]): crossings while walking through.
            if (step > 1 && s.X > 19 && s.X < 21 && px > 19 && px < 21 && (s.Z < -20) != (pz < -20))
            {
                crossings++;
            }
            px = s.X;
            pz = s.Z;
            walls += (r.Flags & StepFlags.HitWall) != 0 ? 1 : 0;
            swim += s.Mode == MoveMode.Swim ? 1 : 0;
            wade += (r.Flags & StepFlags.Wading) != 0 ? 1 : 0;
            fast += (double)s.Vx * s.Vx + (double)s.Vz * s.Vz > 64 ? 1 : 0;
            slideCaps += (r.Flags & StepFlags.SlideCap) != 0 ? 1 : 0;
            high += s.Y > 1 ? 1 : 0;
            if ((r.Flags & StepFlags.HitWall) != 0)
            {
                contactSpeed += Math.Sqrt((double)s.Vx * s.Vx + (double)s.Vz * s.Vz);
            }
            // Never inside a solid that blocks the body (band [feet + stepUp, feet + height]) beyond 1 mm (M4 soak AC, here per step).
            int n = world.Gather(s.X - 2, s.Z - 2, s.X + 2, s.Z + 2, buf);
            for (int k = 0; k < n; k++)
            {
                ref readonly PlacedCollider c = ref world.Collider(buf[k]);
                if (Contact.Solid(in c, v.DoorsOpen) && c.Y1 > s.Y + prm.StepUp + 0.001 && c.Y0 < s.Y + prm.Height - Contact.HeadTolerance - 0.001
                    && Contact.Penetration(in c, s.X, s.Z, prm.Radius, out _, out _, out double depth))
                {

                    inside = Math.Max(inside, depth);
                }
            }
        });
        TestContext.Out.WriteLine($"{name}: grounded {grounded}, steep {steep}, landed {landed}, jumps {jumps}, fell {fell}, seams {seams}, caps {caps}, rim {rim}, "
            + $"worst under ground {worst * 1000:F3} mm, walls {walls}, slide caps {slideCaps}, high {high}, door crossings {crossings}, "
            + $"worst inside {inside * 1000:F3} mm, contact speed {(walls > 0 ? contactSpeed / walls : 0):F2} m/s, swim {swim}, wade {wade}, fast {fast}");
        Assert.That(inside, Is.LessThanOrEqualTo(0.001), "body inside a solid beyond 1 mm");

        Assert.That(worst, Is.LessThanOrEqualTo(0.001), "feet more than 1 mm under the terrain");
        Assert.That(caps, Is.Zero, "segment cap reached");
        Assert.That(rim == 0 || name == "hole", $"{rim} steps below the surface outside the hole vector");
        Assert.That(landed, Is.GreaterThan(0));
        switch (name)
        {
            case "seam":
                Assert.That(seams, Is.GreaterThan(20));
                break;
            case "slope":
            case "walk":
                Assert.That(steep, Is.GreaterThan(100));
                break;
            case "hole":
                Assert.That(fell, Is.GreaterThan(0));
                break;
            case "stair":
                Assert.That(high, Is.GreaterThan(500), "never climbed the stairs");
                break;
            case "door-closed":
                Assert.That(crossings, Is.Zero, "walked through a closed door");
                Assert.That(walls, Is.GreaterThan(100));
                break;
            case "door-open":
                Assert.That(crossings, Is.GreaterThan(10), "never walked through the open door");
                break;
            case "wallslide":
                Assert.That(walls, Is.GreaterThan(100));
                Assert.That(contactSpeed / walls, Is.GreaterThan(1.0), "snagging along the wall");
                break;
            case "lake":
                Assert.That(swim, Is.GreaterThan(500), "never swam");
                Assert.That(wade, Is.GreaterThan(100), "never waded");
                break;
            case "mounted":
            case "mounted-kit":
                Assert.That(fast, Is.GreaterThan(500), "never above 8 m/s on the mount");
                break;
            case "props":
            case "rotated":
            case "mount":
                Assert.That(walls, Is.GreaterThan(50));
                break;
        }

        if (Environment.GetEnvironmentVariable("MOTOR_GOLDEN_WRITE") == "1")
        {
            node["sha256"] = sha;
            var obj = new JsonObject();
            foreach ((int k, string hex) in cps)
            {
                obj[k.ToString(System.Globalization.CultureInfo.InvariantCulture)] = hex;
            }
            node["checkpoints"] = obj;
            File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            Assert.Warn($"{name}: golden rewritten");
            return;
        }
        Assert.That(node["sha256"], Is.Not.Null, $"{name}: no sha256 yet (run with MOTOR_GOLDEN_WRITE=1)");
        foreach ((int k, string hex) in cps)
        {
            Assert.That(hex, Is.EqualTo((string)node["checkpoints"][k.ToString(System.Globalization.CultureInfo.InvariantCulture)]),
                $"{name}: first diverging checkpoint at step {k}");
        }
        Assert.That(sha, Is.EqualTo((string)node["sha256"]));
    }
}
