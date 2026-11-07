namespace Mmorpg.Motor;

/// <summary>Buttons of one input frame.</summary>
[Flags]
public enum MoveButtons : byte
{
    None = 0,

    /// <summary>Walk instead of run: every speed × <see cref="MotorParams.WalkFactor"/>.</summary>
    Walk = 1,

    /// <summary>Jump this step (ignored unless grounded on a walkable facet).</summary>
    Jump = 2,
}

/// <summary>Locomotion mode, part of the replicated state.</summary>
public enum MoveMode : byte
{
    Ground = 0,
    Air = 1,

    /// <summary>In water deeper than <see cref="MotorParams.SwimDepth"/>: no gravity, feet held at water − SwimDepth.</summary>
    Swim = 2,
}

/// <summary>Persistent flags of a mover, part of the replicated state.</summary>
[Flags]
public enum MoverFlags : byte
{
    None = 0,

    /// <summary>The feet went below <see cref="MotorParams.KillY"/> (fell through a hole into nothing).</summary>
    Fell = 1,

    /// <summary>On the fast mount (set by gameplay): mount speeds and slope limit (README §1).</summary>
    Mounted = 2,
}

/// <summary>What happened during one step (diagnostics: lab, soak; never part of the state).</summary>
[Flags]
public enum StepFlags : ushort
{
    None = 0,
    Grounded = 1,
    SteepSlide = 2,

    /// <summary>The path reached unloaded terrain or the world edge and stopped there.</summary>
    Blocked = 4,

    /// <summary>The segment cap was reached; the rest of the displacement was dropped.</summary>
    IterationCap = 8,
    Fell = 16,
    Landed = 32,
    LeftGround = 64,
    Jumped = 128,

    /// <summary>The collide-and-slide met a collider.</summary>
    HitWall = 256,

    /// <summary>The body started (or ended) inside a solid and was pushed out.</summary>
    Depenetrated = 512,

    /// <summary>The slide cap was reached; the rest of the displacement was dropped.</summary>
    SlideCap = 1024,

    /// <summary>The head met a solid underside while rising.</summary>
    Ceiling = 2048,

    /// <summary>Speeds were reduced by wading this step.</summary>
    Wading = 4096,

    /// <summary>The step ended swimming.</summary>
    Swimming = 8192,

    /// <summary>The end position stayed inside solids after every depenetration pass; the horizontal move was undone.</summary>
    Wedged = 16384,
}

/// <summary>
/// One input frame. <see cref="Forward"/> and <see cref="Strafe"/> ∈ {−1, 0, 1} (strafe + = right); facing (<see cref="Fx"/>,
/// <see cref="Fz"/>) is any non-zero vector in world XZ, normalised by the step (README §2: (0, −1) = North). A zero or
/// non-finite facing keeps the previous one.
/// </summary>
public struct MoveInput
{
    public sbyte Forward;
    public sbyte Strafe;
    public MoveButtons Buttons;
    public float Fx;
    public float Fz;
}

/// <summary>
/// The whole replicated state of a mover: float32 + enums only, so a snapshot replays exactly (D8, README §3.4). World
/// position of the feet centre; velocity m/s; facing unit vector.
/// </summary>
public struct MoverState
{
    public float X;
    public float Y;
    public float Z;
    public float Vx;
    public float Vy;
    public float Vz;
    public float Fx;
    public float Fz;
    public MoveMode Mode;
    public MoverFlags Flags;
}

/// <summary>Result of one step.</summary>
public struct StepResult
{
    public StepFlags Flags;

    /// <summary>Terrain segments walked (cell edges and diagonals crossed + 1, slides included).</summary>
    public int Segments;
}

/// <summary>
/// Tuning (README §1). Every derived constant is computed with + − × / sqrt in the same order in C# and TS. Values are doubles
/// so both languages read the same literals.
/// </summary>
public struct MotorParams
{
    public double Dt;
    public double Radius;
    public double Height;
    public double StepUp;
    public double SnapDown;

    /// <summary>Minimum facet normal y to stand on (cos of the slope limit).</summary>
    public double SlopeCos;
    public double RunForward;
    public double RunStrafe;
    public double RunBack;
    public double WalkFactor;
    public double GroundAccel;
    public double GroundDecel;
    public double AirAccel;
    public double Gravity;
    public double JumpHeight;
    public double TerminalSpeed;

    /// <summary>Feet below this world y ⇒ <see cref="MoverFlags.Fell"/>.</summary>
    public double KillY;

    /// <summary>Water deeper than this over the ground ⇒ swim; swimming feet sit this far under the surface.</summary>
    public double SwimDepth;

    /// <summary>Water above the feet deeper than this ⇒ wade (speeds × <see cref="WadeFactor"/>).</summary>
    public double WadeDepth;
    public double WadeFactor;
    public double SwimSpeed;

    /// <summary>Vertical speed toward the swim height (m/s).</summary>
    public double SwimRise;
    public double MountForward;
    public double MountStrafe;
    public double MountBack;
    public double MountSlopeCos;

    public static MotorParams Default => new()
    {
        Dt = 1.0 / 30.0,
        Radius = 0.35,
        Height = 1.9,
        StepUp = 0.45,
        SnapDown = 0.45,
        SlopeCos = 0.7071067811865476,
        RunForward = 6.0,
        RunStrafe = 4.5,
        RunBack = 2.5,
        WalkFactor = 0.5,
        GroundAccel = 30.0,
        GroundDecel = 40.0,
        AirAccel = 5.0,
        Gravity = 20.0,
        JumpHeight = 1.1,
        TerminalSpeed = 50.0,
        KillY = -1000.0,
        SwimDepth = 1.3,
        WadeDepth = 0.6,
        WadeFactor = 0.6,
        SwimSpeed = 3.0,
        SwimRise = 2.0,
        MountForward = 14.0,
        MountStrafe = 5.0,
        MountBack = 4.0,
        MountSlopeCos = 0.766044443118978,
    };

    /// <summary>Throws when a value would break the step (non-positive dt, speeds, slope out of (0, 1]).</summary>
    public readonly void Validate()
    {
        if (!(Dt > 0) || !(Gravity > 0) || !(SlopeCos > 0 && SlopeCos <= 1) || !(RunForward > 0) || !(RunStrafe > 0) || !(RunBack > 0)
            || !(WalkFactor > 0) || !(GroundAccel > 0) || !(GroundDecel > 0) || !(AirAccel >= 0) || !(JumpHeight >= 0) || !(TerminalSpeed > 0)
            || !(SwimDepth > 0) || !(WadeDepth >= 0) || !(WadeFactor > 0) || !(SwimSpeed > 0) || !(SwimRise > 0) || !(MountForward > 0)
            || !(MountStrafe > 0) || !(MountBack > 0) || !(MountSlopeCos > 0 && MountSlopeCos <= 1) || !(Radius > 0) || !(Height > StepUp))
        {
            throw new ArgumentException("MotorParams: a value is out of range");
        }
    }
}
