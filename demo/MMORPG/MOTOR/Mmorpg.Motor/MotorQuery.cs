namespace Mmorpg.Motor;

/// <summary>What <see cref="MotorQuery.SupportAt"/> found.</summary>
public enum SupportKind : byte
{
    /// <summary>No ground: a hole, an unloaded chunk, outside the world, and no collider surface. Keep the last y.</summary>
    None = 0,
    Terrain = 1,
    Collider = 2,
}

/// <summary>Read-only queries over a <see cref="MotorWorld"/> (README §4), twinned in TS (<c>ts/src/query.ts</c>) and golden-pinned.</summary>
public static class MotorQuery
{
    /// <summary>
    /// The surface a body standing at (x, z) is on, for reconstructing a remote's y (slice 1, CLINT/SHARD): the highest of the
    /// terrain under (x, z) and the collider surfaces whose top is ≤ <paramref name="yHint"/> + StepUp. Collider support uses the step's own
    /// <see cref="Contact.Support"/> (body disc, ramp line, headroom guard). Terrain is solid, so it counts at any height.
    /// </summary>
    /// <param name="yHint">The remote's previous y (the last real or reconstructed one). Going up, it tracks ≤ StepUp per call (stairs,
    /// ramps); going down there is no limit, so stepping off a ledge lands on the lower surface; a deck above hint + StepUp is
    /// ignored (passing under a bridge stays under).</param>
    /// <param name="y">The surface y rounded to float32 once (the step's state precision); unchanged when <see cref="SupportKind.None"/>.</param>
    public static SupportKind SupportAt(MotorWorld world, in MotorParams p, double x, double z, double yHint, ReadOnlySpan<uint> doorsOpen, ref float y)
    {
        double best = Contact.NoSupport;
        SupportKind kind = SupportKind.None;
        if (world.GroundAt(x, z, out double t, out _, out _, out _))
        {
            best = t;
            kind = SupportKind.Terrain;
        }
        double reach = p.Radius + 0.5;
        Span<int> buf = stackalloc int[Motor.MaxCandidates];
        int n = world.Gather(x - reach, z - reach, x + reach, z + reach, buf);
        if (n > 0)
        {
            double c = Contact.Support(world, buf[..n], doorsOpen, x, z, in p, yHint + p.StepUp);
            if (c > best)
            {
                best = c;
                kind = SupportKind.Collider;
            }
        }
        if (kind != SupportKind.None)
        {
            y = (float)best;
        }
        return kind;
    }
}
