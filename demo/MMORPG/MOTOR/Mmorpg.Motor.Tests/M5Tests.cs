namespace Mmorpg.Motor.Tests;

/// <summary>Paths the M5 review found untested: unloaded chunks, removal, ceilings and head tolerance, closing doors, bad input.</summary>
public class M5Tests
{
    private static readonly MotorParams P = MotorParams.Default;

    private static MoverState StandAt(MotorWorld w, float x, float z, float y = 30, uint[] doors = null)
    {
        var s = new MoverState { X = x, Y = y, Z = z, Fz = -1, Mode = MoveMode.Air };
        for (int k = 0; k < 120 && s.Mode != MoveMode.Ground; k++)
        {
            Motor.Step(w, in P, ref s, default, doors ?? []);
        }
        Assert.That(s.Mode, Is.EqualTo(MoveMode.Ground));
        return s;
    }

    /// <summary>A chunk unloaded under a standing mover (streaming, revision) holds it: no fall, flagged Blocked.</summary>
    [Test]
    public void UnloadedChunk_UnderFeet_HoldsTheMover()
    {
        MotorWorld w = Golden.LoadFixture("synthetic");
        MoverState s = StandAt(w, -200, 100);
        float y = s.Y;
        w.RemoveTerrainChunk(0, 0);
        for (int k = 0; k < 90; k++)
        {
            StepResult r = Motor.Step(w, in P, ref s, default);
            Assert.That(r.Flags & StepFlags.Blocked, Is.EqualTo(StepFlags.Blocked));
        }
        Assert.That(s.Y, Is.EqualTo(y));
        Assert.That(s.Mode, Is.EqualTo(MoveMode.Ground));
        Assert.That(s.Flags & MoverFlags.Fell, Is.EqualTo(MoverFlags.None));
    }

    /// <summary>Walking into an unloaded chunk stops at its border.</summary>
    [Test]
    public void UnloadedChunk_Ahead_Blocks()
    {
        MotorWorld w = Golden.LoadFixture("synthetic");
        w.RemoveTerrainChunk(1, 0);
        MoverState s = StandAt(w, -10, 100);
        var input = new MoveInput { Forward = 1, Fx = 1, Fz = 0 };
        for (int k = 0; k < 120; k++)
        {
            Motor.Step(w, in P, ref s, in input);
        }
        Assert.That(s.X, Is.LessThanOrEqualTo(0f));
        Assert.That(s.Mode, Is.EqualTo(MoveMode.Ground));
    }

    /// <summary>Removing a collider group (the doorway wall) opens the way; the group id is single-use.</summary>
    [Test]
    public void RemoveColliders_OpensTheWay()
    {
        MotorWorld w = Golden.LoadFixture("kit");
        MoverState s = StandAt(w, 18.5f, -17, 0.5f);
        var input = new MoveInput { Forward = 1, Fx = 0, Fz = -1 };
        MoverState blocked = s;
        for (int k = 0; k < 90; k++)
        {
            Motor.Step(w, in P, ref blocked, in input);
        }
        Assert.That(blocked.Z, Is.GreaterThan(-19.5f), "the wall west of the door blocks first");
        w.RemoveColliders(1);
        for (int k = 0; k < 90; k++)
        {
            Motor.Step(w, in P, ref s, in input);
        }
        Assert.That(s.Z, Is.LessThan(-22f));
        Assert.Throws<ArgumentOutOfRangeException>(() => w.RemoveColliders(1));
    }

    /// <summary>Jumping under the open doorway's lintel: the head stops under it (effective height = height − HeadTolerance).</summary>
    [Test]
    public void Ceiling_StopsTheJump()
    {
        MotorWorld w = Golden.LoadFixture("kit");
        uint[] open = [1u << 1];
        MoverState s = StandAt(w, 20, -20, 0.5f, open);
        var jump = new MoveInput { Buttons = MoveButtons.Jump, Fz = -1 };
        Motor.Step(w, in P, ref s, in jump, open);
        double top = s.Y;
        bool ceiling = false;
        for (int k = 0; k < 60; k++)
        {
            ceiling |= (Motor.Step(w, in P, ref s, default, open).Flags & StepFlags.Ceiling) != 0;
            top = Math.Max(top, s.Y);
        }
        Assert.That(ceiling);
        // At the doorway centre the arch underside is at 2.7435 m: the feet stay under 2.7435 − (1.9 − 0.1).
        Assert.That(top, Is.LessThanOrEqualTo(2.7435 - (P.Height - Contact.HeadTolerance) + 1e-3));
        Assert.That(top, Is.GreaterThan(2.7435 - (P.Height - Contact.HeadTolerance) - 0.01), "stopped by the arch, not short of it");
        Assert.That(s.Mode, Is.EqualTo(MoveMode.Ground));
    }

    /// <summary>A door that closes on a body pushes it out of the leaf.</summary>
    [Test]
    public void ClosingDoor_PushesTheBodyOut()
    {
        MotorWorld w = Golden.LoadFixture("kit");
        uint[] open = [1u << 1];
        MoverState s = StandAt(w, 20, -20.1f, 0.5f, open);
        Motor.Step(w, in P, ref s, default, open);
        StepResult r = Motor.Step(w, in P, ref s, default);
        Assert.That(r.Flags & StepFlags.Depenetrated, Is.EqualTo(StepFlags.Depenetrated));
        Assert.That(Math.Abs(s.Z - (-20f)), Is.GreaterThanOrEqualTo(0.25f + 0.35f - 1e-3f), "outside the 0.5 m leaf, by the body radius");
    }

    /// <summary>NaN or infinite facing keeps the previous facing; nothing non-finite enters the state.</summary>
    [TestCase(float.NaN, 0f)]
    [TestCase(float.PositiveInfinity, 1f)]
    [TestCase(0f, 0f)]
    public void BadFacing_KeepsThePreviousFacing(float fx, float fz)
    {
        MotorWorld w = Golden.LoadFixture("synthetic");
        MoverState s = StandAt(w, 200, 100);
        var input = new MoveInput { Forward = 1, Fx = fx, Fz = fz };
        for (int k = 0; k < 10; k++)
        {
            Motor.Step(w, in P, ref s, in input);
        }
        Assert.That((s.Fx, s.Fz), Is.EqualTo((0f, -1f)));
        Assert.That(float.IsFinite(s.X) && float.IsFinite(s.Z) && float.IsFinite(s.Vx), Is.True);
    }

    /// <summary>A degenerate ramp (from = to) is ignored, never a NaN height.</summary>
    [Test]
    public void ZeroLengthRamp_IsIgnored()
    {
        MotorWorld w = Golden.LoadFixture("synthetic");
        var ramp = new LocalCollider { Shape = ColliderShape.Ramp, Role = ColliderRole.Floor, Fx = 0, Fy = 1, Fz = 0, Tx = 0, Ty = 1, Tz = 0, Width = 2 };
        w.AddColliders([Placement.Place(in ramp, 200, 10, 100, 1, 0, 1, 0)]);
        MoverState s = StandAt(w, 200, 100);
        Assert.That(s.Y, Is.EqualTo(10f));
    }

    /// <summary>No jump while swimming; a swimmer reaching the shallow bed stands again.</summary>
    [Test]
    public void Swim_NoJump_AndExitsOntoTheShore()
    {
        MotorWorld w = Golden.LoadFixture("lake");
        var s = new MoverState { X = 0, Y = 6, Z = 0, Fz = -1, Mode = MoveMode.Air };
        for (int k = 0; k < 200 && s.Mode != MoveMode.Swim; k++)
        {
            Motor.Step(w, in P, ref s, default);
        }
        Assert.That(s.Mode, Is.EqualTo(MoveMode.Swim));
        var jump = new MoveInput { Buttons = MoveButtons.Jump, Fz = -1 };
        Assert.That(Motor.Step(w, in P, ref s, in jump).Flags & StepFlags.Jumped, Is.EqualTo(StepFlags.None));
        var toShore = new MoveInput { Forward = 1, Fx = 1, Fz = 0 };
        for (int k = 0; k < 600 && s.Mode != MoveMode.Ground; k++)
        {
            Motor.Step(w, in P, ref s, in toShore);
        }
        Assert.That(s.Mode, Is.EqualTo(MoveMode.Ground));
        Assert.That(s.X, Is.LessThan(40f), "stood up in the shallows, not past the shore");
    }

    [Test]
    public void Validate_RejectsZeroMountStrafe()
    {
        MotorParams p = MotorParams.Default;
        p.Validate();
        p.MountStrafe = 0;
        Assert.Throws<ArgumentException>(() => p.Validate());
    }
}
