namespace Mmorpg.Dyntr.Stamps;

/// <summary>Shape of a stamp's full-effect region (rnd-dynamic-terrain.md §2.1).</summary>
public enum StampShape : byte
{
    Circle = 0,
    RoundedRect = 1,
}

/// <summary>What a stamp does to the height under it. Only <see cref="Flatten"/> exists in the prototype (§2.1).</summary>
public enum StampKind : byte
{
    Flatten = 0,
}

/// <summary>
/// A terrain stamp (§2.1): a persistent, realm-scoped edit applied over the immutable base bake. Applied in
/// <c>(Order, Id)</c> order; the effective height folds <c>h ← lerp(h, TargetY, w(d))</c> with <c>w</c> = 1 inside the
/// inner region and a smoothstep to 0 across <see cref="FalloffM"/>. Positions in double, world frame (TERRA README §2).
/// </summary>
/// <param name="SurfaceId">A TERRA surface id painted on dry cells inside the inner region (plaza, packed earth); 0 keeps TERRA's
/// (id 0 is TERRA's "none", never a valid paint, so 0 means no override).</param>
/// <param name="HalfXM">Circle: the inner radius. Rounded rectangle: the half extent along the local x axis.</param>
/// <param name="HalfZM">Rounded rectangle: the half extent along the local z axis (ignored for a circle).</param>
/// <param name="CornerM">Rounded rectangle: the corner radius, ≤ min(HalfXM, HalfZM) (ignored for a circle).</param>
/// <param name="DirX">Rounded rectangle: the local x axis as a unit vector (DirX, DirZ) in the world xz plane. Stored, never
/// derived from an angle at bake time: the fold uses only + − × / sqrt, like TERRA's height path (README §3, x64 = arm64).</param>
public sealed record Stamp(
    long Id,
    int Order,
    StampKind Kind,
    StampShape Shape,
    double X,
    double Z,
    double HalfXM,
    double HalfZM,
    double CornerM,
    double DirX,
    double DirZ,
    double TargetY,
    double FalloffM,
    byte SurfaceId = 0)
{
    /// <summary>A unit direction from a yaw (radians about +Y), computed once when a stamp is created, never at bake time.</summary>
    public static (double DirX, double DirZ) DirectionFromYaw(double yaw) => (Math.Cos(yaw), Math.Sin(yaw));

    /// <summary>
    /// Signed-free distance from <c>(x, z)</c> to the inner region: 0 inside, the Euclidean distance to its boundary outside.
    /// </summary>
    public double DistanceToInner(double x, double z)
    {
        double dx = x - X, dz = z - Z;
        if (Shape == StampShape.Circle)
        {
            return Math.Max(0, Math.Sqrt(dx * dx + dz * dz) - HalfXM);
        }

        // Rounded rectangle: rotate into the stamp frame, then the classic rounded-box distance.
        double lx = Math.Abs(DirX * dx + DirZ * dz), lz = Math.Abs(-DirZ * dx + DirX * dz);
        double r = CornerM;
        double qx = lx - (HalfXM - r), qz = lz - (HalfZM - r);
        double ox = Math.Max(qx, 0), oz = Math.Max(qz, 0);
        return Math.Max(0, Math.Sqrt(ox * ox + oz * oz) + Math.Min(Math.Max(qx, qz), 0) - r);
    }

    /// <summary>The stamp's weight at <c>(x, z)</c>: 1 inside, smoothstep down to 0 at <see cref="FalloffM"/> beyond.</summary>
    public double Weight(double x, double z) => WeightAt(DistanceToInner(x, z));

    /// <summary>The weight at a distance from the inner region (1 → 0 across the falloff band, smoothstep).</summary>
    public double WeightAt(double d)
    {
        if (d <= 0)
        {
            return 1;
        }

        if (d >= FalloffM)
        {
            return 0;
        }

        double t = 1 - d / FalloffM;
        return t * t * (3 - 2 * t);
    }

    /// <summary>World-space bounds of everything the stamp can touch (inner + falloff), for dirty-set computation.</summary>
    public (double MinX, double MinZ, double MaxX, double MaxZ) Bounds()
    {
        double reach;
        if (Shape == StampShape.Circle)
        {
            reach = HalfXM + FalloffM;
            return (X - reach, Z - reach, X + reach, Z + reach);
        }

        double c = Math.Abs(DirX), s = Math.Abs(DirZ);
        double ex = c * HalfXM + s * HalfZM + FalloffM, ez = s * HalfXM + c * HalfZM + FalloffM;
        return (X - ex, Z - ez, X + ex, Z + ez);
    }

    /// <summary>Shape sanity (not the placement rules, which live in <see cref="StampRules"/>).</summary>
    public void ValidateShape()
    {
        if (!Enum.IsDefined(Kind) || !Enum.IsDefined(Shape))
        {
            throw new ArgumentException($"stamp {Id}: unknown kind {Kind} or shape {Shape}");
        }

        // Every number finite (NaN fails every comparison below and would bake NaN heights), sizes > 0.
        if (!double.IsFinite(X) || !double.IsFinite(Z) || !double.IsFinite(TargetY) || !double.IsFinite(HalfXM) || !double.IsFinite(HalfZM)
            || !double.IsFinite(CornerM) || !double.IsFinite(DirX) || !double.IsFinite(DirZ) || !double.IsFinite(FalloffM)
            || !(HalfXM > 0) || !(FalloffM > 0))
        {
            throw new ArgumentException($"stamp {Id}: sizes must be > 0 and every value finite");
        }

        if (Shape == StampShape.RoundedRect && (!(HalfZM > 0) || CornerM < 0 || CornerM > Math.Min(HalfXM, HalfZM)))
        {
            throw new ArgumentException($"stamp {Id}: a rounded rectangle needs HalfZM > 0 and 0 ≤ CornerM ≤ min(HalfXM, HalfZM)");
        }

        if (Shape == StampShape.RoundedRect && Math.Abs(DirX * DirX + DirZ * DirZ - 1) > 1e-9)
        {
            throw new ArgumentException($"stamp {Id}: (DirX, DirZ) must be a unit vector");
        }
    }
}
