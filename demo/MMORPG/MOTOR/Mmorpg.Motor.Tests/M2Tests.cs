using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Mmorpg.Motor.Tests;

public class M2Tests
{
    /// <summary>DetMath over all 65 536 u16 yaws: sha256 of (cos, sin) as little-endian doubles, shared with the TS suite (D4).</summary>
    [Test]
    public void YawTable_Golden()
    {
        var bytes = new byte[65536 * 16];
        for (int yaw = 0; yaw < 65536; yaw++)
        {
            DetMath.YawU16(yaw, out double cos, out double sin);
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(yaw * 16), cos);
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(yaw * 16 + 8), sin);
            Assert.That(Math.Abs(cos * cos + sin * sin - 1), Is.LessThan(1e-15));
        }
        DetMath.YawU16(16384, out double c90, out double s90);
        Assert.That((c90, s90), Is.EqualTo((0.0, 1.0)));
        DetMath.YawU16(10923, out double c60, out double s60);
        Assert.That(c60, Is.EqualTo(Math.Cos(10923 * Math.PI / 32768)).Within(1e-15));
        Assert.That(s60, Is.EqualTo(Math.Sin(10923 * Math.PI / 32768)).Within(1e-15));
        string sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string path = Path.Combine(Golden.Root, "yaw.json");
        if (Environment.GetEnvironmentVariable("MOTOR_GOLDEN_WRITE") == "1")
        {
            File.WriteAllText(path, new JsonObject { ["what"] = "sha256 of DetMath.YawU16(0..65535) as LE doubles (cos, sin)", ["sha256"] = sha }
                .ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n");
            Assert.Warn("yaw golden rewritten");
            return;
        }
        Assert.That(sha, Is.EqualTo((string)JsonNode.Parse(File.ReadAllText(path))["sha256"]));
    }

    /// <summary>ASSET OBB rule 3 (3-4-5): axis_x (0.6, 0.8), local (2, 0, 1) from the centre lands at world offset (0.4, 2.2).</summary>
    [Test]
    public void Obb_345()
    {
        var l = new LocalCollider { Shape = ColliderShape.Obb, Role = ColliderRole.Wall, Hx = 3, Hy = 1, Hz = 2, Ax = 0.6, Az = 0.8 };
        PlacedCollider c = Placement.Place(in l, 10, 0, 20, 1, 0, 1, 0);
        // A point 1 mm inside local (2, 1) corner region of a (2, 1)-sized query: test via the frame directly.
        double wx = 10 + 0.4;
        double wz = 20 + 2.2;
        double u = (wx - c.Cx) * c.Ax + (wz - c.Cz) * c.Az;
        double v = -(wx - c.Cx) * c.Az + (wz - c.Cz) * c.Ax;
        Assert.That(u, Is.EqualTo(2).Within(1e-12));
        Assert.That(v, Is.EqualTo(1).Within(1e-12));
        // A quarter turn maps axis (a, b) to (b, −a) exactly.
        DetMath.QuarterTurn(1, out double qc, out double qs);
        PlacedCollider q = Placement.Place(in l, 0, 0, 0, qc, qs, 1, 0);
        Assert.That((q.Ax, q.Az), Is.EqualTo((0.8, -0.6)));
    }

    [Test]
    public void Step_WithColliders_DoesNotAllocate()
    {
        MotorWorld w = Golden.LoadFixture("kit");
        MotorParams p = MotorParams.Default;
        var s = new MoverState { X = 20, Y = 0, Z = -17, Fz = -1, Mode = MoveMode.Ground };
        var input = new MoveInput { Forward = 1, Fx = 0.1f, Fz = -1 };
        Motor.Step(w, in p, ref s, in input);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int k = 0; k < 1000; k++)
        {
            Motor.Step(w, in p, ref s, in input);
        }
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }

    /// <summary>A closed door blocks at mount speed; opening it lets the body through.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void Door_BlocksUnlessOpen(bool open)
    {
        MotorWorld w = Golden.LoadFixture("kit");
        MotorParams p = MotorParams.Default;
        p.RunForward = 14;
        var s = new MoverState { X = 20, Y = 0, Z = -16, Fz = -1, Mode = MoveMode.Ground };
        var input = new MoveInput { Forward = 1, Fx = 0, Fz = -1 };
        uint[] doors = open ? [1u << 1] : [];
        for (int k = 0; k < 60; k++)
        {
            Motor.Step(w, in p, ref s, in input, doors);
        }
        Assert.That(s.Z < -21, Is.EqualTo(open));
    }
}
