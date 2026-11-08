using Mmorpg.Motor.Ecs;
using Mmorpg.Shard.Ecs;
using Mmorpg.Shard.Systems;
using Typhon.Engine;

namespace Mmorpg.Shard;

/// <summary>Network policy for players (SHARD README §3): one place, every knob a run option, so the network sweep changes no code.</summary>
public static class ShardReplication
{
    /// <summary>1.5 × MOTOR's 14 m/s mount: a margin, or rounding flags a mover at full speed as a teleport.</summary>
    public const double TeleportMps = 21;

    public static void Declare(SubscriptionsRegistry subs, ShardOptions o)
    {
        subs.Archetype<Player>(a =>
        {
            a.Motion(Player.Placement, m => m.Tolerance(o.MotionToleranceM).Teleport(TeleportMps).MaxAge(o.MotionMaxAgeS)
                    .Grounded(Player.Placement, p => p.OnGround, up: 1))
                .Heading(Player.Placement, p => p.Yaw, 8, o.HeadingToleranceDeg, "yaw", "state")
                .Field(Player.Look, l => l.Mode, Codec.U8, "mode", "state")
                .Field(Player.Look, l => l.Mounted, Codec.Bool.Saturate(), "mounted", "state")
                .OnEnter(Player.Look, l => l.Kind, Codec.U8, "kind")
                .OnEnter(Player.Look, l => l.AppearanceSeed, Codec.U32, "appearanceSeed")
                .OnEnter(Player.Look, l => l.Name, Codec.Str(31), "name")
                .Owner(w => w
                    .Field(Player.Move, m => m.X, Codec.F32, "X", "mover")
                    .Field(Player.Move, m => m.Y, Codec.F32, "Y", "mover")
                    .Field(Player.Move, m => m.Z, Codec.F32, "Z", "mover")
                    .Field(Player.Move, m => m.Vx, Codec.F32, "Vx", "mover")
                    .Field(Player.Move, m => m.Vy, Codec.F32, "Vy", "mover")
                    .Field(Player.Move, m => m.Vz, Codec.F32, "Vz", "mover")
                    .Field(Player.Move, m => m.Fx, Codec.F32, "Fx", "mover")
                    .Field(Player.Move, m => m.Fz, Codec.F32, "Fz", "mover")
                    .Field(Player.Move, m => m.Mode, Codec.U8, "Mode", "mover")
                    .Field(Player.Move, m => m.Flags, Codec.U8, "Flags", "mover")
                    .Field(Player.Input, i => i.QueueDepth, Codec.U8.Saturate(), "QueueDepth", "input")
                    .Field(Player.Input, i => i.Repeats, Codec.VarUInt, "Repeats", "input")

                    // In the mover group: it must arrive in the same block as the state it describes, never alone.
                    .Field(Player.Input, i => i.AckSeq, Codec.U16, "AckSeq", "mover"));
        });

        subs.Profile(Profiles.Player, p => Sphere(p.Sphere(o.PlayerRadiusM, leave: o.PlayerLeaveM), o));
        subs.Profile(Profiles.Bot, p => Sphere(p.Sphere(o.BotRadiusM, leave: o.BotRadiusM + 8), o));
    }

    private static void Sphere(ObserverBuilder s, ShardOptions o)
    {
        s.AroundControlled().Of<Player>();
        if (o.DistanceBands && o.BandTolerance)
        {
            // Rate and tolerance by distance (#1615): the base tolerance within ~30 m of a 160 m sphere, then ×2, ×4, ×8 outward (Loïc: grow with distance).
            s.Bands(b => b.Every(1, beyond: 0.1875, tolerance: 2).Every(2, beyond: 0.375, tolerance: 4).Every(4, beyond: 0.75, tolerance: 8));
        }
        else if (o.DistanceBands)
        {
            // Rate only: beyond half the radius every 2 ticks, beyond three quarters every 4.
            s.Bands(b => b.Every(2, beyond: 0.5).Every(4, beyond: 0.75));
        }
    }
}
