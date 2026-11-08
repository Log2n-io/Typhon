using System.Runtime.InteropServices;
using Typhon.Protocol;
using Typhon.Schema.Definition;

namespace Mmorpg.Motor.Ecs;

/// <summary>
/// MOTOR's <see cref="MoverState"/> as a Typhon component, exact float32, visible to the controlling session only (SELF) so its
/// client replays byte for byte (D4, D8). Same field order as <see cref="MoverState"/>; moved from SHARD (slice 1).
/// </summary>
[Component("Mmorpg.Mover", 1, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential)]
public struct Mover
{
    [Field, Owner(CodecKind.F32, Group = "mover")] public float X;
    [Field, Owner(CodecKind.F32, Group = "mover")] public float Y;
    [Field, Owner(CodecKind.F32, Group = "mover")] public float Z;
    [Field, Owner(CodecKind.F32, Group = "mover")] public float Vx;
    [Field, Owner(CodecKind.F32, Group = "mover")] public float Vy;
    [Field, Owner(CodecKind.F32, Group = "mover")] public float Vz;
    [Field, Owner(CodecKind.F32, Group = "mover")] public float Fx;
    [Field, Owner(CodecKind.F32, Group = "mover")] public float Fz;

    /// <summary>MOTOR <see cref="MoveMode"/>.</summary>
    [Field, Owner(CodecKind.U8, Group = "mover")] public byte Mode;

    /// <summary>MOTOR <see cref="MoverFlags"/>.</summary>
    [Field, Owner(CodecKind.U8, Group = "mover")] public byte Flags;

    public readonly MoverState ToState() => new()
    {
        X = X, Y = Y, Z = Z, Vx = Vx, Vy = Vy, Vz = Vz, Fx = Fx, Fz = Fz, Mode = (MoveMode)Mode, Flags = (MoverFlags)Flags,
    };

    public static Mover From(in MoverState s) => new()
    {
        X = s.X, Y = s.Y, Z = s.Z, Vx = s.Vx, Vy = s.Vy, Vz = s.Vz, Fx = s.Fx, Fz = s.Fz, Mode = (byte)s.Mode, Flags = (byte)s.Flags,
    };
}
