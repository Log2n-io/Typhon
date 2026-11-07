using Mmorpg.Terra;

namespace Mmorpg.Dyntr.Stamps;

/// <summary>
/// The stamps of a realm as TERRA's <see cref="ITerrainOverlay"/> (ask A). Immutable: one instance per edit, as TERRA's contract
/// requires. Effective height = the base post height folded over the stamps in <c>(Order, Id)</c> order,
/// <c>h ← h + (target − h)·w</c>, in double (TERRA rounds to f32 once). Only <c>+ − × / sqrt</c> on stored values: a post's
/// height is the same on every machine (x64 = arm64), like TERRA's own height path.
/// </summary>
public sealed class StampOverlay : ITerrainOverlay
{
    private readonly Stamp[] _stamps;
    private readonly (double MinX, double MinZ, double MaxX, double MaxZ)[] _bounds;
    private readonly bool _roadsWin;

    public StampOverlay(IEnumerable<Stamp> stamps, RoadMode roads)
    {
        _stamps = [.. stamps.OrderBy(s => s.Order).ThenBy(s => s.Id)];
        _bounds = [.. _stamps.Select(s => s.Bounds())];
        _roadsWin = roads == RoadMode.RoadsWin;
    }

    public IReadOnlyList<Stamp> Stamps => Array.AsReadOnly(_stamps);

    public double Height(double x, double z, double h, in PostContext ctx)
    {
        if (_roadsWin && ctx.OnRoadBed)
        {
            return h;
        }

        for (int k = 0; k < _stamps.Length; k++)
        {
            (double x0, double z0, double x1, double z1) = _bounds[k];
            if (x < x0 || x > x1 || z < z0 || z > z1)
            {
                continue;
            }

            Stamp s = _stamps[k];
            double w = s.Weight(x, z);
            if (w > 0)
            {
                h += (s.TargetY - h) * w;
            }
        }

        return h;
    }

    public bool ClearsScatter(double x, double z)
    {
        for (int k = 0; k < _stamps.Length; k++)
        {
            (double x0, double z0, double x1, double z1) = _bounds[k];
            if (x >= x0 && x <= x1 && z >= z0 && z <= z1 && _stamps[k].DistanceToInner(x, z) <= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Fraction of the falloff band the painted surface dithers into (the paint edge is not a cell-stepped line).</summary>
    public const double PaintDitherBand = 0.4;

    public bool TryGetSurface(double x, double z, out byte surface)
    {
        // The last stamp in application order wins, like the heights. Inside the inner region every cell is painted; across the
        // first PaintDitherBand of the falloff the paint thins out by a hash of the cell (a pure function of its global position).
        for (int k = _stamps.Length - 1; k >= 0; k--)
        {
            Stamp s = _stamps[k];
            if (s.SurfaceId == 0)
            {
                continue;
            }

            (double x0, double z0, double x1, double z1) = _bounds[k];
            if (x < x0 || x > x1 || z < z0 || z > z1)
            {
                continue;
            }

            double d = s.DistanceToInner(x, z), band = s.FalloffM * PaintDitherBand;
            if (d <= 0 || (d < band && CellHash(x, z) > d / band))
            {
                surface = s.SurfaceId;
                return true;
            }
        }

        surface = 0;
        return false;
    }

    /// <summary>A uniform [0, 1) value per cell centre from its global position (integer hashing only: same on every machine).</summary>
    internal static double CellHash(double x, double z)
    {
        ulong h = (ulong)(long)Math.Floor(x * 8) * 0x9E37_79B9_7F4A_7C15UL ^ (ulong)(long)Math.Floor(z * 8) * 0xC2B2_AE3D_27D4_EB4FUL;
        h = (h ^ (h >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
        h = (h ^ (h >> 27)) * 0x94D0_49BB_1331_11EBUL;
        h ^= h >> 31;
        return (h >> 11) * (1.0 / (1UL << 53));
    }
}

/// <summary>
/// Wraps an overlay and records, per watched stamp, the highest water level TERRA reports for a dry post under that stamp's
/// influence. Returns exactly what the inner overlay returns, so a recorded bake's bytes ARE the overlay's bytes. Thread-safe
/// (TERRA may bake chunks in parallel).
/// </summary>
internal sealed class RecordingOverlay(ITerrainOverlay inner, Stamp watched) : ITerrainOverlay
{
    private readonly object _gate = new();
    private readonly (double MinX, double MinZ, double MaxX, double MaxZ) _b = watched.Bounds();

    /// <summary>Highest bordering water level under the watched stamp (−∞ when none).</summary>
    public double MaxWaterLevel { get; private set; } = double.NegativeInfinity;

    /// <summary>Dry posts under the watched stamp's inner region that sit on a road bed.</summary>
    public int RoadBedPostsInInner { get; private set; }

    public double Height(double x, double z, double h, in PostContext ctx)
    {
        if (x >= _b.MinX && x <= _b.MaxX && z >= _b.MinZ && z <= _b.MaxZ)
        {
            double d = watched.DistanceToInner(x, z);
            if (watched.WeightAt(d) > 0)
            {
                lock (_gate)
                {
                    if (ctx.WaterLevel > MaxWaterLevel)
                    {
                        MaxWaterLevel = ctx.WaterLevel;
                    }

                    if (d <= 0 && ctx.OnRoadBed)
                    {
                        RoadBedPostsInInner++;
                    }
                }
            }
        }

        return inner.Height(x, z, h, ctx);
    }

    public bool ClearsScatter(double x, double z) => inner.ClearsScatter(x, z);

    public bool TryGetSurface(double x, double z, out byte surface) => inner.TryGetSurface(x, z, out surface);
}
