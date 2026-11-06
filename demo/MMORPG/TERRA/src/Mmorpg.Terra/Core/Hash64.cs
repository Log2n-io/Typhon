namespace Mmorpg.Terra.Core;

/// <summary>
/// Counter-based hashing: every random draw in TERRA is <c>hash(seed, stream, coordinates)</c>, never a sequential RNG shared
/// across chunks, so a chunk bakes the same alone or in a full bake (README §3). Moves to KERNL when it exists.
/// </summary>
public static class Hash64
{
    /// <summary>SplitMix64 finaliser: a bijective avalanche of 64 bits.</summary>
    public static ulong Mix(ulong z)
    {
        z += 0x9E37_79B9_7F4A_7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D0_49BB_1331_11EBUL;
        return z ^ (z >> 31);
    }

    public static ulong Of(ulong seed, ulong stream) => Mix(Mix(seed) ^ stream);

    public static ulong Of(ulong seed, ulong stream, int x, int z) => Mix(Of(seed, stream) ^ ((ulong)(uint)x << 32 | (uint)z));

    /// <summary>Uniform double in [0, 1) from the top 53 bits.</summary>
    public static double ToUnit(ulong h) => (h >> 11) * (1.0 / (1UL << 53));
}
