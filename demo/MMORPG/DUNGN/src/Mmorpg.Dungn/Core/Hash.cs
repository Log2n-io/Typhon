using System.Text;

namespace Mmorpg.Dungn.Core;

/// <summary>
/// Counter-based hashing (README §3): every random draw is a pure function of (seed, stream, counter / coordinates).
/// SplitMix64 finaliser; integer-only, identical on every platform. Moves to KERNL when it exists.
/// </summary>
public static class Hash
{
    private const ulong Golden = 0x9E3779B97F4A7C15UL;

    public static ulong Mix(ulong x)
    {
        x ^= x >> 30;
        x *= 0xBF58476D1CE4E5B9UL;
        x ^= x >> 27;
        x *= 0x94D049BB133111EBUL;
        x ^= x >> 31;
        return x;
    }

    public static ulong Of(ulong seed, ulong a) => Mix(seed ^ Mix(a + Golden));

    public static ulong Of(ulong seed, ulong a, ulong b) => Of(Of(seed, a), b);

    public static ulong Of(ulong seed, ulong a, ulong b, ulong c) => Of(Of(seed, a, b), c);

    public static ulong Of(ulong seed, ulong a, ulong b, ulong c, ulong d) => Of(Of(seed, a, b, c), d);

    /// <summary>FNV-1a 64 over UTF-8, finalised: identity hashes of strings (params, bundle ids).</summary>
    public static ulong OfString(string s)
    {
        ulong h = 0xCBF29CE484222325UL;
        foreach (byte b in Encoding.UTF8.GetBytes(s))
        {
            h ^= b;
            h *= 0x100000001B3UL;
        }

        return Mix(h);
    }

    /// <summary>Uniform double in [0, 1) from the top 53 bits.</summary>
    public static double Unit(ulong h) => (h >> 11) * (1.0 / (1UL << 53));
}

/// <summary>Pipeline stages; each draws from its own stream so one stage's draw count never shifts another's.</summary>
public enum Stage : ulong
{
    Graph = 1,
    Layout = 2,
    Raster = 3,
    Tiles = 4,
    Dress = 5,
    Markers = 6,
}

/// <summary>
/// A per-stage random stream: <c>hash(seed, stage, attempt)</c> keyed, then a counter. A mutable value owned by one
/// stage invocation, never shared and never static (R5).
/// </summary>
public struct Rng
{
    private readonly ulong _key;
    private ulong _counter;

    public Rng(ulong seed, Stage stage, ulong attempt = 0)
    {
        _key = Hash.Of(seed, (ulong)stage, attempt);
        _counter = 0;
    }

    public ulong NextU64() => Hash.Of(_key, _counter++);

    public double NextDouble() => Hash.Unit(NextU64());

    /// <summary>Uniform integer in [0, n). Multiply-high, no modulo bias worth caring about at n ≪ 2^32.</summary>
    public int NextInt(int n)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(n);
        return (int)(((NextU64() >> 32) * (ulong)n) >> 32);
    }
}
