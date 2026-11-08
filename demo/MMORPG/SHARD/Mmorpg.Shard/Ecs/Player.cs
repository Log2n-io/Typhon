using System.Runtime.InteropServices;
using Mmorpg.Motor.Ecs;
using Typhon.Engine;
using Typhon.Schema.Definition;

namespace Mmorpg.Shard.Ecs;

// Mover (the exact MOTOR state, SELF) comes from Mmorpg.Motor.Ecs; SHARD owns placement, look, session and input stats.
// No replication attributes here: the projection is network policy, declared in ShardReplication with run options (tolerance, heading, bands).

/// <summary>
/// Where a player is, for the spatial index and remote clients. Horizontal position is the 2D index box (motion segments); height travels
/// separately (<see cref="AirY"/>) and never inside the position codec, so a climb is not read as a horizontal jump (SWG lesson, PlayerPlacement).
/// </summary>
[Component("Mmorpg.PlayerPlacement", 1, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential)]
public struct PlayerPlacement
{
    /// <summary>Half-extent of the index box: the MOTOR body radius (0.35 m).</summary>
    public const float HalfExtent = 0.35f;

    [Field, SpatialIndex(1.0f)]
    public AABB2F Bounds;

    /// <summary>
    /// Feet height when it is NOT the terrain under the body: airborne, swimming, or standing on a collider (stairs, decks, props). 0 when the body
    /// stands on the terrain itself, so walking slopes never changes it and forces no update. A client then takes the terrain height at the position
    /// it renders (TERRA/MOTOR groundAt, single-valued, D7). The hero's exact y is in <see cref="Mover"/>.
    /// </summary>
    [Field]
    public float AirY;

    /// <summary>Facing as a yaw (MOTOR convention: f = (−sin ψ, −cos ψ), ψ = 0 faces North). Server-only atan2, outside the twinned path (D4).</summary>
    [Field]
    public float Yaw;

    public static AABB2F BoxAt(float x, float z) => new() { MinX = x - HalfExtent, MinY = z - HalfExtent, MaxX = x + HalfExtent, MaxY = z + HalfExtent };
}

/// <summary>Per-player input bookkeeping CLINT reads to adapt its input lead (SHARD README §3.1).</summary>
[Component("Mmorpg.InputStats", 1, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential)]
public struct InputStats
{
    /// <summary>Inputs left queued after this tick's consume.</summary>
    [Field] public int QueueDepth;

    /// <summary>Cumulative steps taken with a repeated input (queue empty).</summary>
    [Field] public uint Repeats;

    /// <summary>Cumulative inputs dropped at the queue cap. Server-side only.</summary>
    [Field] public uint Dropped;
}

/// <summary>What others see of a player besides position and facing.</summary>
[Component("Mmorpg.PlayerLook", 1, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential)]
public struct PlayerLook
{
    /// <summary>MOTOR <c>MoveMode</c>, for remote locomotion.</summary>
    [Field] public byte Mode;

    /// <summary>1 when mounted (a byte: a bool marshals to 4 bytes, TYPHON011).</summary>
    [Field] public byte Mounted;

    /// <summary>0 human, 1 bot.</summary>
    [Field] public byte Kind;

    [Field] public uint AppearanceSeed;

    [Field] public String64 Name;
}

/// <summary>The session driving this body. Server-only.</summary>
[Component("Mmorpg.PlayerSession", 1, StorageMode = StorageMode.SingleVersion)]
[StructLayout(LayoutKind.Sequential)]
public struct PlayerSession
{
    /// <summary><c>SessionId.Value</c>.</summary>
    [Field] public uint Session;
}

/// <summary>Players and bots: one archetype, since bots are players through the real protocol (slice brief §1).</summary>
/// <remarks>Its projection is declared in <see cref="ShardReplication"/>.</remarks>
[Archetype(1, "Players", ClusterDurability = ClusterDurability.Checkpoint)]
public partial class Player : Archetype<Player>
{
    public static readonly Comp<PlayerPlacement> Placement = Register<PlayerPlacement>();
    public static readonly Comp<Mover> Move = Register<Mover>();
    public static readonly Comp<InputStats> Input = Register<InputStats>();
    public static readonly Comp<PlayerLook> Look = Register<PlayerLook>();
    public static readonly Comp<PlayerSession> Session = Register<PlayerSession>();
}
