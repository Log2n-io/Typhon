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
            a.Motion(Player.Placement, m => m.Tolerance(o.MotionToleranceM).Teleport(TeleportMps).MaxAge(o.MotionMaxAgeS))
                .Field(Player.Placement, p => p.AirY, Codec.Quant(-1024, 1024, 16), "y", "air")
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
                    .Field(Player.Input, i => i.Repeats, Codec.VarUInt, "Repeats", "input"));
        });

        subs.Profile(Profiles.Player, p => Sphere(p.Sphere(o.PlayerRadiusM, leave: o.PlayerLeaveM), o));
        subs.Profile(Profiles.Bot, p => Sphere(p.Sphere(o.BotRadiusM, leave: o.BotRadiusM + 8), o));
    }

    private static void Sphere(ObserverBuilder s, ShardOptions o)
    {
        s.AroundControlled().Of<Player>();
        if (o.DistanceBands)
        {
            // Rate only (the engine's bands): beyond half the radius every 2 ticks, beyond three quarters every 4. Per-band tolerance is asked of
            // the engine (mmo-typhon, 2026-11-07).
            s.Bands(b => b.Every(2, beyond: 0.5).Every(4, beyond: 0.75));
        }
    }
}
