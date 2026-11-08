using Typhon.Protocol;

namespace Mmorpg.Netwk;

/// <summary>
/// One client tick of movement input = exactly one MOTOR step on the server (SHARD README §3.2). Mirrors MOTOR's <c>MoveInput</c>
/// field for field. Every field travels exact: the server steps with these bytes and the client replays with the same ones (D4, D8).
/// </summary>
/// <remarks>Sent queued (never coalesced) once per client tick; the SDK attaches <c>seq</c> and <c>clientTick</c>.</remarks>
[ReplicatedMessage]
public partial struct MoveCmd
{
    /// <summary>Forward axis, −1..1 (MOTOR <c>MoveInput.Forward</c>).</summary>
    public sbyte Forward;

    /// <summary>Strafe axis, −1..1, positive = right (MOTOR <c>MoveInput.Strafe</c>).</summary>
    public sbyte Strafe;

    /// <summary>MOTOR <c>MoveButtons</c> bits (jump, walk, …).</summary>
    public byte Buttons;

    /// <summary>Facing x, world XZ unit vector (MOTOR heading convention: (0, −1) = North).</summary>
    public float Fx;

    /// <summary>Facing z.</summary>
    public float Fz;
}
