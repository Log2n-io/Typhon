namespace Mmorpg.Shard.Systems;

/// <summary>Presentation angle for remote facing (server-only, outside MOTOR's twinned path, so trig is allowed, D4).</summary>
public static class Facing
{
    /// <summary>MOTOR convention (README §2): f = (−sin ψ, −cos ψ), ψ = 0 faces North (−Z), positive counter-clockwise seen from above.</summary>
    public static float YawOf(float fx, float fz) => MathF.Atan2(-fx, -fz);
}
