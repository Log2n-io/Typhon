namespace Mmorpg.Motor.Tests;

public class MotorTests
{
    private static MotorWorld Synthetic() => Golden.LoadFixture("synthetic");

    /// <summary>Heading convention (README §2, D12): asymmetric 3-4-5 data. Facing (0.6, −0.8): forward along it, right = (0.8, 0.6).</summary>
    [TestCase(1, 0, 0.6, -0.8)]
    [TestCase(0, 1, 0.8, 0.6)]
    [TestCase(0, -1, -0.8, -0.6)]
    public void Heading_345(int forward, int strafe, double ex, double ez)
    {
        MotorWorld w = Synthetic();
        MotorParams p = MotorParams.Default;
        w.GroundAt(200, 100, out double h, out _, out _, out _);
        var s = new MoverState { X = 200, Y = (float)h, Z = 100, Fz = -1, Mode = MoveMode.Ground };
        var input = new MoveInput { Forward = (sbyte)forward, Strafe = (sbyte)strafe, Fx = 0.6f, Fz = -0.8f };
        for (int k = 0; k < 30; k++)
        {
            Motor.Step(w, in p, ref s, in input);
        }
        double dx = s.X - 200, dz = s.Z - 100, l = Math.Sqrt(dx * dx + dz * dz);
        Assert.That(dx / l, Is.EqualTo(ex).Within(1e-4));
        Assert.That(dz / l, Is.EqualTo(ez).Within(1e-4));
        Assert.That(s.Fx, Is.EqualTo(0.6f));
        Assert.That(s.Fz, Is.EqualTo(-0.8f));
    }

    [Test]
    public void Step_DoesNotAllocate()
    {
        MotorWorld w = Synthetic();
        MotorParams p = MotorParams.Default;
        var s = new MoverState { X = -20, Y = 12, Z = -70, Fz = -1, Mode = MoveMode.Air };
        var input = new MoveInput { Forward = 1, Fx = 1, Fz = 0.1f };
        Motor.Step(w, in p, ref s, in input);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int k = 0; k < 1000; k++)
        {
            Motor.Step(w, in p, ref s, in input);
        }
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }

    /// <summary>A mover pushing up the 53° cone never gains height beyond the walkable band.</summary>
    [Test]
    public void SteepCone_CannotBeClimbed()
    {
        MotorWorld w = Synthetic();
        MotorParams p = MotorParams.Default;
        w.GroundAt(-128, 70, out double h, out _, out _, out _);
        var s = new MoverState { X = -128, Y = (float)h, Z = 70, Fz = -1, Mode = MoveMode.Ground };
        var input = new MoveInput { Forward = 1, Fx = 0, Fz = -1 };
        double top = 0;
        for (int k = 0; k < 600; k++)
        {
            Motor.Step(w, in p, ref s, in input);
            top = Math.Max(top, s.Y);
        }
        Assert.That(top, Is.LessThan(10 + 4 * 80.0 / 60 + 0.01), "climbed more than one cell up the steep flank");
    }

    /// <summary>The 31° ramp is walkable across the seam at x = 0, up to the plateau (58 m).</summary>
    [Test]
    public void Ramp_IsWalkable_AcrossSeam()
    {
        MotorWorld w = Synthetic();
        MotorParams p = MotorParams.Default;
        w.GroundAt(-10, -70, out double h, out _, out _, out _);
        var s = new MoverState { X = -10, Y = (float)h, Z = -70, Fz = -1, Mode = MoveMode.Ground };
        var input = new MoveInput { Forward = 1, Fx = 1, Fz = 0 };
        for (int k = 0; k < 900 && s.X < 100; k++)
        {
            Motor.Step(w, in p, ref s, in input);
        }
        Assert.That(s.X, Is.GreaterThan(100));
        Assert.That(s.Y, Is.EqualTo(58).Within(0.001));
    }

    [Test]
    public void Hole_DropsTheMover()
    {
        MotorWorld w = Synthetic();
        MotorParams p = MotorParams.Default;
        Assert.That(w.GroundAt(126, 58, out _, out _, out _, out _), Is.False);
        var s = new MoverState { X = 110, Y = 10, Z = 58, Fz = -1, Mode = MoveMode.Ground };
        var input = new MoveInput { Forward = 1, Fx = 1, Fz = 0 };
        bool fell = false;
        for (int k = 0; k < 2000 && !fell; k++)
        {
            fell = (Motor.Step(w, in p, ref s, in input).Flags & StepFlags.Fell) != 0;
        }
        Assert.That(fell);
    }
}
