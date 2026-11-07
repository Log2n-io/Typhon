using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Core;
using Mmorpg.Terra.Plan;

namespace Mmorpg.Terra.Bake;

/// <summary>
/// Baked terrain lighting (chunk schema 3, TERRA README §7.1 item 3): per post, the horizon in 8 directions and an ambient
/// occlusion byte that folds in contact darkening under props and buildings. Everything is computed from GLOBAL data (fine
/// posts of a ring around the chunk, a far height lattice anchored to world coordinates, contacts decided by the pure scatter
/// and dressing layouts), so a border post gets identical bytes from both chunks.
/// </summary>
internal static class TerrainLight
{
    /// <summary>Natural contacts (trees, rocks, bushes, logs) multiply; their product never darkens below this.</summary>
    internal const double NaturalFloor = 0.62;

    /// <summary>
    /// Built contacts (buildings, town clutter) do not accumulate: a post takes the strongest one, never below this. A subtle
    /// shade, not soot (mmo-main 2026-11-07); 0.68 since item 7 (foundations: buildings read pasted at 0.78).
    /// </summary>
    internal const double BuiltFloor = 0.68;

    /// <summary>Soft edge of a building's shade outside its footprint rectangle, metres (posts are 4 m apart at LOD 0).</summary>
    internal const double BoxFalloffM = 3; // item 7: tighter, so the shade hugs the walls (was 5)

    /// <summary>
    /// A grounded object darkening the posts around it, <see cref="Strength"/> = darkening at its core. A disc (radius
    /// <see cref="R"/>, falloff from 0.3 R to R + 2 m) unless <see cref="Box"/>: then the oriented footprint rectangle
    /// MinX..MaxZ in the object's frame (yaw: <see cref="Cos"/>, <see cref="Sin"/>), full inside, fading over
    /// <see cref="BoxFalloffM"/> outside. <see cref="Built"/> selects the channel (see the floors).
    /// </summary>
    internal readonly record struct Contact(double X, double Z, double R, double Strength, bool Built, bool Box = false, double Cos = 1,
        double Sin = 0, double MinX = 0, double MinZ = 0, double MaxX = 0, double MaxZ = 0)
    {
        internal static Contact Disc(double x, double z, double r, double strength, bool built) => new(x, z, r, strength, built);

        /// <summary>The farthest the contact darkens from its centre, metres.</summary>
        internal double Reach => Box
            ? Math.Sqrt(Math.Max(MinX * MinX, MaxX * MaxX) + Math.Max(MinZ * MinZ, MaxZ * MaxZ)) + BoxFalloffM
            : R + 2;

        /// <summary>Darkening weight in [0, 1] at offset (dx, dz) from the centre.</summary>
        internal double Weight(double dx, double dz)
        {
            if (!Box)
            {
                return 1 - Shape.SmoothStep(0.3 * R, R + 2, Math.Sqrt(dx * dx + dz * dz));
            }

            // World → object frame: the inverse of the instance rotation (x' = x cos − z sin, z' = x sin + z cos).
            double lx = dx * Cos - dz * Sin, lz = dx * Sin + dz * Cos;
            double ex = Math.Max(Math.Max(MinX - lx, lx - MaxX), 0), ez = Math.Max(Math.Max(MinZ - lz, lz - MaxZ), 0);
            return 1 - Shape.SmoothStep(0, BoxFalloffM, Math.Sqrt(ex * ex + ez * ez));
        }
    }


    private static int CompareContacts(Contact a, Contact b)
    {
        int c = a.X.CompareTo(b.X);
        if (c == 0) { c = a.Z.CompareTo(b.Z); }
        if (c == 0) { c = a.R.CompareTo(b.R); }
        if (c == 0) { c = a.Strength.CompareTo(b.Strength); }
        if (c == 0) { c = a.Built.CompareTo(b.Built); }
        if (c == 0) { c = a.Box.CompareTo(b.Box); }
        if (c == 0) { c = a.Cos.CompareTo(b.Cos); }
        if (c == 0) { c = a.Sin.CompareTo(b.Sin); }
        if (c == 0) { c = a.MinX.CompareTo(b.MinX); }
        if (c == 0) { c = a.MinZ.CompareTo(b.MinZ); }
        if (c == 0) { c = a.MaxX.CompareTo(b.MaxX); }
        if (c == 0) { c = a.MaxZ.CompareTo(b.MaxZ); }
        return c;
    }

    /// <summary>Fine ring around the chunk, in posts: the near horizon samples (≤ 4 posts away) read exact post heights.</summary>
    private const int Ring = 4;

    /// <summary>Far horizon samples, metres along each direction, read from the far lattice.</summary>
    private static readonly double[] Far = [24, 32, 48, 64, 96];

    /// <summary>The far height lattice spacing, metres; anchored to world multiples so neighbours share sample points.</summary>
    private const double FarStep = 8;

    private const double R2 = 0.70710678118654752;

    /// <summary>Direction d = d × 45° from +z towards +x, as (x, z) unit steps and post steps.</summary>
    private static readonly (double X, double Z, int Di, int Dj)[] Dirs =
    [
        (0, 1, 0, 1), (R2, R2, 1, 1), (1, 0, 1, 0), (R2, -R2, 1, -1), (0, -1, 0, -1), (-R2, -R2, -1, -1), (-1, 0, -1, 0), (-R2, R2, -1, 1),
    ];

    public static void Bake(WorldPlan plan, ChunkData c, int gx0, int gz0, List<Contact> contacts)
    {
        WorldGrid g = plan.Grid;
        int n = c.CellsPerChunk, pps = n + 1, side = pps + 2 * Ring, maxPost = g.CellsPerSide;
        double s = g.SpacingM;

        // Fine posts: the chunk's own heights, the ring sampled like any post (global).
        var fine = new double[side * side];
        for (int j = 0; j < side; j++)
        {
            for (int i = 0; i < side; i++)
            {
                int li = i - Ring, lj = j - Ring;
                fine[j * side + i] = li >= 0 && lj >= 0 && li < pps && lj < pps
                    ? c.Heights[lj * pps + li]
                    : ChunkBaker.SamplePost(plan, Math.Clamp(gx0 + li, 0, maxPost), Math.Clamp(gz0 + lj, 0, maxPost)).Ground;
            }
        }

        // Far lattice: base heights at world multiples of FarStep covering the chunk + the farthest sample.
        double x0 = g.PostCoord(gx0), z0 = g.PostCoord(gz0), reach = Far[^1] + FarStep;
        int fi0 = (int)Math.Floor((x0 - reach) / FarStep), fj0 = (int)Math.Floor((z0 - reach) / FarStep);
        int fside = (int)Math.Ceiling((n * s + 2 * reach) / FarStep) + 2;
        var far = new double[fside * fside];
        for (int j = 0; j < fside; j++)
        {
            for (int i = 0; i < fside; i++)
            {
                far[j * fside + i] = ChunkBaker.BaseHeight(plan, (fi0 + i) * FarStep, (fj0 + j) * FarStep);
            }
        }

        double FarAt(double x, double z)
        {
            double fx = x / FarStep - fi0, fz = z / FarStep - fj0;
            int i = Math.Clamp((int)Math.Floor(fx), 0, fside - 2), j = Math.Clamp((int)Math.Floor(fz), 0, fside - 2);
            double tx = fx - i, tz = fz - j;
            double a = far[j * fside + i] + (far[j * fside + i + 1] - far[j * fside + i]) * tx;
            double b = far[(j + 1) * fside + i] + (far[(j + 1) * fside + i + 1] - far[(j + 1) * fside + i]) * tx;
            return a + (b - a) * tz;
        }

        var ao = new double[pps * pps];
        for (int pj = 0; pj < pps; pj++)
        {
            for (int pi = 0; pi < pps; pi++)
            {
                double h0 = c.Heights[pj * pps + pi], x = g.PostCoord(gx0 + pi), z = g.PostCoord(gz0 + pj), occluded = 0;
                for (int d = 0; d < 8; d++)
                {
                    (double dx, double dz, int di, int dj) = Dirs[d];
                    double step = di != 0 && dj != 0 ? s * 1.41421356237309505 : s, best = 0;
                    for (int k = 1; k <= Ring; k++)
                    {
                        double dh = fine[(pj + Ring + dj * k) * side + pi + Ring + di * k] - h0, dist = step * k;
                        best = Math.Max(best, dh / Math.Sqrt(dh * dh + dist * dist));
                    }

                    foreach (double dist in Far)
                    {
                        double dh = FarAt(x + dx * dist, z + dz * dist) - h0;
                        best = Math.Max(best, dh / Math.Sqrt(dh * dh + dist * dist));
                    }

                    c.Horizon[(pj * pps + pi) * 8 + d] = (byte)Math.Round(Math.Clamp(best, 0, 1) * 255);
                    occluded += best;
                }

                // Open sky ≈ 1 − mean horizon sine (the steeper the surrounding terrain, the less sky); contacts below.
                ao[pj * pps + pi] = 1 - 0.85 * occluded / 8;
            }
        }

        // Contacts, each over the posts of its own disc, in a canonical order (the product's bits must not depend on the list
        // order: a border post multiplies the same contacts, in the same order, from both chunks).
        var natural = new double[pps * pps];
        var built = new double[pps * pps];
        Array.Fill(natural, 1.0);
        Array.Fill(built, 1.0);
        // A total order (List.Sort is unstable): the natural product must multiply in the same order in every chunk, or float
        // rounding could make border AO bytes differ (review 2026-11-07).
        contacts.Sort(CompareContacts);
        foreach (Contact ct in contacts)
        {
            double outer = ct.Reach;
            int i0 = Math.Max(0, (int)Math.Floor((ct.X - outer - x0) / s)), i1 = Math.Min(n, (int)Math.Ceiling((ct.X + outer - x0) / s));
            int j0 = Math.Max(0, (int)Math.Floor((ct.Z - outer - z0) / s)), j1 = Math.Min(n, (int)Math.Ceiling((ct.Z + outer - z0) / s));
            for (int pj = j0; pj <= j1; pj++)
            {
                for (int pi = i0; pi <= i1; pi++)
                {
                    double ex = g.PostCoord(gx0 + pi) - ct.X, ez = g.PostCoord(gz0 + pj) - ct.Z;
                    if (ex * ex + ez * ez < outer * outer)
                    {
                        int k = pj * pps + pi;
                        double f = 1 - ct.Strength * ct.Weight(ex, ez);
                        if (ct.Built)
                        {
                            built[k] = Math.Min(built[k], f); // the strongest, not the sum: overlaps do not stack into soot
                        }
                        else
                        {
                            natural[k] *= f;
                        }
                    }
                }
            }
        }

        for (int k = 0; k < ao.Length; k++)
        {
            c.Ao[k] = (byte)Math.Round(Math.Clamp(ao[k] * Math.Max(natural[k], NaturalFloor) * Math.Max(built[k], BuiltFloor), 0, 1) * 255);
        }
    }
}
