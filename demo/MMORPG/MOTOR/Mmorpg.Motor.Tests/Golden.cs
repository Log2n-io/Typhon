using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Mmorpg.Motor.Sources;

namespace Mmorpg.Motor.Tests;

/// <summary>
/// Golden-vector runner, twinned in <c>ts/test/golden.ts</c> (README §5). A scripted random walker (xorshift32, integer ops
/// only) drives <see cref="Motor.Step"/>; every step's state is a 36-byte record (8 float32 + mode + mover flags + u16 step flags,
/// little-endian), hashed with sha256, plus a checkpoint record every 1 000 steps to locate a divergence.
/// </summary>
internal static class Golden
{
    public const int RecordBytes = 36;
    public const int CheckpointEvery = 1000;

    public static string Root
    {
        get
        {
            for (DirectoryInfo d = new(AppContext.BaseDirectory); d != null; d = d.Parent)
            {
                if (Directory.Exists(Path.Combine(d.FullName, "golden")) && File.Exists(Path.Combine(d.FullName, "Motor.slnx")))
                {
                    return Path.Combine(d.FullName, "golden");
                }
            }
            throw new DirectoryNotFoundException("MOTOR golden/ not found above the test binaries");
        }
    }

    public sealed record Vector(string Name, string Fixture, double StartX, double StartZ, double CenterX, double CenterZ, double Radius, int Steps,
        uint Seed, int Period)
    {
        /// <summary>Open door ids as a bitset (vector field <c>doorsOpen</c>: a list of ids).</summary>
        public uint[] DoorsOpen { get; init; } = [];

        /// <summary>Overrides <see cref="MotorParams.RunForward"/> when non-zero (vector field <c>runForward</c>: mount speed).</summary>
        public double RunForward { get; init; }

        /// <summary>Starts on the fast mount (vector field <c>mounted</c>).</summary>
        public bool Mounted { get; init; }
    }

    public static Vector Parse(JsonNode n) => new(
        (string)n["name"], (string)n["fixture"], (double)n["start"][0], (double)n["start"][1], (double)n["center"][0], (double)n["center"][1],
        (double)n["radius"], (int)n["steps"], (uint)n["seed"], (int)n["period"])
    {
        DoorsOpen = Bits(n["doorsOpen"]),
        RunForward = n["runForward"] is JsonNode rf ? (double)rf : 0,
        Mounted = n["mounted"] is JsonNode mo && (bool)mo,
    };

    private static uint[] Bits(JsonNode ids)
    {
        if (ids is not JsonArray a || a.Count == 0)
        {
            return [];
        }
        int max = a.Max(x => (int)x);
        var bits = new uint[(max >> 5) + 1];
        foreach (JsonNode x in a)
        {
            bits[(int)x >> 5] |= 1u << ((int)x & 31);
        }
        return bits;
    }

    public static MotorParams Params(Vector v)
    {
        MotorParams p = MotorParams.Default;
        if (v.RunForward != 0)
        {
            p.RunForward = v.RunForward;
        }
        return p;
    }

    public delegate void StepObserver(int step, in MoverState s, in StepResult r);

    /// <summary>Runs a vector; returns the sha256 (hex) and the checkpoint records (hex) keyed by step.</summary>
    public static (string Sha, SortedDictionary<int, string> Checkpoints) Run(Vector v, MotorWorld world, StepObserver observe = null)
    {
        MotorParams p = Params(v);
        MoverState start = Start(world, v);
        MoverState s = start;
        var w = new Walker(v);
        var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var checkpoints = new SortedDictionary<int, string>();
        Span<byte> rec = stackalloc byte[RecordBytes];
        for (int step = 1; step <= v.Steps; step++)
        {
            MoveInput input = w.Next(step, in s);
            StepResult r = Motor.Step(world, in p, ref s, in input, v.DoorsOpen);
            observe?.Invoke(step, in s, in r);
            if ((s.Flags & MoverFlags.Fell) != 0)
            {
                s = start;
            }
            Write(rec, in s, r.Flags);
            sha.AppendData(rec);
            if (step % CheckpointEvery == 0)
            {
                checkpoints[step] = Convert.ToHexStringLower(rec);
            }
        }
        return (Convert.ToHexStringLower(sha.GetHashAndReset()), checkpoints);
    }

    /// <summary>Runs a vector and records every input and every state (after the harness respawn), for the replay test.</summary>
    public static (MoveInput[] Inputs, MoverState[] States) Record(Vector v, MotorWorld world)
    {
        MotorParams p = Params(v);
        MoverState start = Start(world, v);
        MoverState s = start;
        var w = new Walker(v);
        var inputs = new MoveInput[v.Steps + 1];
        var states = new MoverState[v.Steps + 1];
        states[0] = s;
        for (int step = 1; step <= v.Steps; step++)
        {
            inputs[step] = w.Next(step, in s);
            Motor.Step(world, in p, ref s, in inputs[step], v.DoorsOpen);
            if ((s.Flags & MoverFlags.Fell) != 0)
            {
                s = start;
            }
            states[step] = s;
        }
        return (inputs, states);
    }

    /// <summary>Start state: 2 m above the ground at the start point (or 2 m above 0 over a hole), airborne, facing North.</summary>
    public static MoverState Start(MotorWorld world, Vector v)
    {
        double y = world.GroundAt(v.StartX, v.StartZ, out double h, out _, out _, out _) ? h + 2 : 2;
        return new MoverState
        {
            X = (float)v.StartX, Y = (float)y, Z = (float)v.StartZ, Fx = 0, Fz = -1, Mode = MoveMode.Air,
            Flags = v.Mounted ? MoverFlags.Mounted : MoverFlags.None,
        };
    }

    public static void Write(Span<byte> rec, in MoverState s, StepFlags flags = StepFlags.None)
    {
        BinaryPrimitives.WriteSingleLittleEndian(rec[0..], s.X);
        BinaryPrimitives.WriteSingleLittleEndian(rec[4..], s.Y);
        BinaryPrimitives.WriteSingleLittleEndian(rec[8..], s.Z);
        BinaryPrimitives.WriteSingleLittleEndian(rec[12..], s.Vx);
        BinaryPrimitives.WriteSingleLittleEndian(rec[16..], s.Vy);
        BinaryPrimitives.WriteSingleLittleEndian(rec[20..], s.Vz);
        BinaryPrimitives.WriteSingleLittleEndian(rec[24..], s.Fx);
        BinaryPrimitives.WriteSingleLittleEndian(rec[28..], s.Fz);
        rec[32] = (byte)s.Mode;
        rec[33] = (byte)s.Flags;
        BinaryPrimitives.WriteUInt16LittleEndian(rec[34..], (ushort)flags);
    }

    public static MotorWorld LoadFixture(string name) => TerraSource.LoadFixture(Path.Combine(Root, "fixtures", name));

    /// <summary>The scripted walker: new random intent every <c>period</c> steps, steers home beyond <c>radius</c>, rare jumps.</summary>
    private sealed class Walker(Vector v)
    {
        private static readonly sbyte[] ForwardTable = [-1, 0, 1, 1, 1];
        private static readonly sbyte[] StrafeTable = [-1, 0, 0, 1];
        private uint _rng = v.Seed;
        private sbyte _forward;
        private sbyte _strafe;
        private bool _walk;
        private float _fx;
        private float _fz = -1;

        public MoveInput Next(int step, in MoverState s)
        {
            if (step % v.Period == 1)
            {
                _forward = ForwardTable[Rand() % 5];
                _strafe = StrafeTable[Rand() % 4];
                _walk = Rand() % 8 == 0;
                _fx = Unit(Rand());
                _fz = Unit(Rand());
            }
            double dx = v.CenterX - s.X;
            double dz = v.CenterZ - s.Z;
            if (dx * dx + dz * dz > v.Radius * v.Radius)
            {
                _fx = (float)dx;
                _fz = (float)dz;
                _forward = 1;
                _strafe = 0;
            }
            bool jump = Rand() % 64 == 0;
            return new MoveInput
            {
                Forward = _forward,
                Strafe = _strafe,
                Buttons = (_walk ? MoveButtons.Walk : MoveButtons.None) | (jump ? MoveButtons.Jump : MoveButtons.None),
                Fx = _fx,
                Fz = _fz,
            };
        }

        private uint Rand()
        {
            uint x = _rng;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _rng = x;
            return x;
        }

        private static float Unit(uint r) => (float)(r / 4294967296.0 * 2 - 1);
    }
}
