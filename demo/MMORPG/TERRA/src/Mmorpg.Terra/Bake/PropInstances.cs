using Mmorpg.Terra.Bundle;

namespace Mmorpg.Terra.Bake;

/// <summary>The one place an instance is quantised into its chunk (scatter and dressing share it, review 2026-11-07).</summary>
internal static class PropInstances
{
    /// <summary>
    /// World (x, z) → chunk-local floats. Ownership is decided in double by the caller; the float is clamped below the chunk
    /// size so a reader's floor(local / spacing) never lands on cell n (x0 + size − ε rounds to size in float).
    /// </summary>
    public static PropInstance Local(ushort asset, byte rank, byte cls, double x, float y, double z, double x0, double z0, double size, ushort yaw,
        double scale)
    {
        ushort s = (ushort)Math.Clamp(Math.Round(scale * ChunkCodec.ScaleOne), 1, ushort.MaxValue);
        float lx = Math.Min((float)(x - x0), MathF.BitDecrement((float)size));
        float lz = Math.Min((float)(z - z0), MathF.BitDecrement((float)size));
        return new PropInstance(asset, rank, cls, lx, y, lz, yaw, s);
    }
}
