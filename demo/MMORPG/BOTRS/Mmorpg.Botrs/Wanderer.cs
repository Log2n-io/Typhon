using Mmorpg.Netwk;

namespace Mmorpg.Botrs;

/// <summary>
/// A wander persona: runs forward, holding a heading for 2–8 s, then picks a new one. Deterministic per (seed, bot index): its own xorshift32, no
/// shared RNG (R5), time in ticks (R9). Pure, so it is tested without a network or a shard.
/// </summary>
public sealed class Wanderer
{
    public const double MinHoldS = 2;
    public const double MaxHoldS = 8;

    private uint _rng;
    private long _turnAt;
    private MoveCmd _cmd = new() { Forward = 1, Fz = -1 };

    public Wanderer(uint seed, int index) => _rng = Mix(seed, (uint)index);

    /// <summary>The input for tick <paramref name="tick"/> at <paramref name="hz"/> ticks per second.</summary>
    public MoveCmd Next(long tick, int hz)
    {
        if (tick >= _turnAt)
        {
            // Heading from two uniform draws, normalised (no trig: MOTOR's no-angle convention).
            var x = (Uniform() * 2) - 1;
            var z = (Uniform() * 2) - 1;
            var len = Math.Sqrt((x * x) + (z * z));
            var (fx, fz) = len > 1e-3 ? (x / len, z / len) : (0d, -1d);
            _turnAt = tick + (long)((MinHoldS + (Uniform() * (MaxHoldS - MinHoldS))) * hz);
            _cmd.Fx = (float)fx;
            _cmd.Fz = (float)fz;
        }

        return _cmd;
    }

    private double Uniform()
    {
        _rng ^= _rng << 13;
        _rng ^= _rng >> 17;
        _rng ^= _rng << 5;
        return _rng / 4294967296d;
    }

    private static uint Mix(uint seed, uint index)
    {
        var h = (seed * 0x9E3779B1u) ^ (index * 0x85EBCA77u);
        h ^= h >> 15;
        return h == 0 ? 1u : h;
    }
}
