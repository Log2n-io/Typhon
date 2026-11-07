namespace Mmorpg.Motor;

/// <summary>
/// Body (upright cylinder: radius r, feet → feet + height) against colliders (README §3.3), twinned in <c>ts/src/contact.ts</c>.
/// Every test is 2D in the collider's frame plus a y-interval: the body is blocked by solids overlapping the band
/// [feet + stepUp, feet + height]; anything lower is stepped onto by <see cref="Support"/>.
/// </summary>
internal static class Contact
{
    public const double NoSupport = double.NegativeInfinity;
    public const double Skin = 0.001;
    public const int MaxSlides = 4;
    public const int DepenetrationPasses = 4;

    /// <summary>
    /// Overhead solids count only below feet + height − this (M4 dungeon soak: DUNGN leaves 1.85 m under the upper slab around
    /// stairs; a 5 cm head overlap is ignored instead of shoving the body sideways; real ceilings under 1.8 m still block).
    /// </summary>
    public const double HeadTolerance = 0.1;

    public static bool IsOpen(int doorId, ReadOnlySpan<uint> doorsOpen)
    {
        int word = doorId >> 5;
        return word < doorsOpen.Length && ((doorsOpen[word] >> (doorId & 31)) & 1) != 0;
    }

    public static bool Solid(in PlacedCollider c, ReadOnlySpan<uint> doorsOpen)
        => (c.Shape == ColliderShape.Obb || c.Shape == ColliderShape.Cylinder) && !(c.Role == ColliderRole.Door && IsOpen(c.DoorId, doorsOpen));

    /// <summary>
    /// Pushes the body out of every solid it overlaps in its band (up to <see cref="DepenetrationPasses"/> passes). False when the last
    /// pass still moved it: a pocket narrower than the body between solids (soak, M4); the caller reverts the move.
    /// </summary>
    public static bool Depenetrate(MotorWorld w, ReadOnlySpan<int> cand, ReadOnlySpan<uint> doorsOpen, in MotorParams p, ref double px, ref double pz,
        double feet, ref StepResult r)
    {
        double lo = feet + p.StepUp;
        double hi = feet + p.Height - HeadTolerance;
        for (int pass = 0; pass < DepenetrationPasses; pass++)
        {
            bool moved = false;
            for (int k = 0; k < cand.Length; k++)
            {
                ref readonly PlacedCollider c = ref w.Collider(cand[k]);
                if (!Solid(in c, doorsOpen) || !(c.Y1 > lo && c.Y0 < hi))
                {
                    continue;
                }
                if (Penetration(in c, px, pz, p.Radius, out double nx, out double nz, out double depth))
                {
                    double push = depth + Skin;
                    px += nx * push;
                    pz += nz * push;
                    moved = true;
                    r.Flags |= StepFlags.Depenetrated;
                }
            }
            if (!moved)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Collide-and-slide of the displacement (dx, dz) from (px, pz) (≤ <see cref="MaxSlides"/> contacts). Returns the displacement
    /// actually moved, accumulated (never by subtraction, so a free path returns (dx, dz) bit for bit). Velocity loses its
    /// component into each contact.
    /// </summary>
    public static void Slide(MotorWorld w, ReadOnlySpan<int> cand, ReadOnlySpan<uint> doorsOpen, in MotorParams p, double px, double pz, double dx,
        double dz, ref double vx, ref double vz, double feet, ref StepResult r, out double mx, out double mz)
    {
        double lo = feet + p.StepUp;
        double hi = feet + p.Height - HeadTolerance;
        mx = 0;
        mz = 0;
        for (int iter = 0; iter < MaxSlides && (dx != 0 || dz != 0); iter++)
        {
            double bestT = 2;
            double bnx = 0;
            double bnz = 0;
            for (int k = 0; k < cand.Length; k++)
            {
                ref readonly PlacedCollider c = ref w.Collider(cand[k]);
                if (!Solid(in c, doorsOpen) || !(c.Y1 > lo && c.Y0 < hi))
                {
                    continue;
                }
                if (Sweep(in c, px + mx, pz + mz, dx, dz, p.Radius, out double t, out double nx, out double nz) && t < bestT)
                {
                    bestT = t;
                    bnx = nx;
                    bnz = nz;
                }
            }
            if (bestT > 1)
            {
                mx += dx;
                mz += dz;
                dx = 0;
                dz = 0;
                break;
            }
            double len = Math.Sqrt(dx * dx + dz * dz);
            double tt = bestT - Skin / len;
            if (tt < 0)
            {
                tt = 0;
            }
            mx += dx * tt;
            mz += dz * tt;
            double rem = 1 - tt;
            dx *= rem;
            dz *= rem;
            double dot = dx * bnx + dz * bnz;
            if (dot < 0)
            {
                dx -= dot * bnx;
                dz -= dot * bnz;
            }
            double vd = vx * bnx + vz * bnz;
            if (vd < 0)
            {
                vx -= vd * bnx;
                vz -= vd * bnz;
            }
            r.Flags |= StepFlags.HitWall;
        }
        if (dx != 0 || dz != 0)
        {
            r.Flags |= StepFlags.SlideCap;
        }
    }

    /// <summary>
    /// The highest walk surface at or below <paramref name="maxTop"/>: solid tops the body disc overlaps (standing on an edge: a
    /// centre-only test let bodies fall into pockets narrower than themselves between props, soak M4) and ramp surfaces under
    /// the foot centre. <see cref="NoSupport"/> when none.
    /// </summary>
    public static double Support(MotorWorld w, ReadOnlySpan<int> cand, ReadOnlySpan<uint> doorsOpen, double px, double pz, in MotorParams p, double maxTop)
    {
        // Headroom guard (M4 dungeon soak): a surface with a solid underside inside the body's band above it (1.85 m slab
        // clearance around DUNGN stairs) is no support; the next lower surface is tried.
        double limit = maxTop;
        bool strict = false;
        for (int t = 0; t < 4; t++)
        {
            double h = Highest(w, cand, doorsOpen, px, pz, p.Radius, limit, strict);
            if (h == NoSupport || Headroom(w, cand, doorsOpen, px, pz, in p, h))
            {
                return h;
            }
            limit = h;
            strict = true;
        }
        return NoSupport;
    }

    private static bool Headroom(MotorWorld w, ReadOnlySpan<int> cand, ReadOnlySpan<uint> doorsOpen, double px, double pz, in MotorParams p, double h)
    {
        for (int k = 0; k < cand.Length; k++)
        {
            ref readonly PlacedCollider c = ref w.Collider(cand[k]);
            if (Solid(in c, doorsOpen) && c.Y0 > h + p.StepUp && c.Y0 < h + p.Height - HeadTolerance && Penetration(in c, px, pz, p.Radius, out _, out _, out _))
            {
                return false;
            }
        }
        return true;
    }

    private static double Highest(MotorWorld w, ReadOnlySpan<int> cand, ReadOnlySpan<uint> doorsOpen, double px, double pz, double rad, double maxTop,
        bool strict)
    {
        double best = NoSupport;
        for (int k = 0; k < cand.Length; k++)
        {
            ref readonly PlacedCollider c = ref w.Collider(cand[k]);
            double h;
            if (c.Shape == ColliderShape.Ramp)
            {
                double rx = c.Tx - c.Fx;
                double rz = c.Tz - c.Fz;
                double l2 = rx * rx + rz * rz;
                if (l2 == 0)
                {
                    continue;
                }
                double qx = px - c.Fx;
                double qz = pz - c.Fz;
                double s = (qx * rx + qz * rz) / l2;
                if (s < 0 || s > 1)
                {
                    continue;
                }
                double cr = qx * rz - qz * rx;
                if (cr * cr > c.HalfWidth * c.HalfWidth * l2)
                {
                    continue;
                }
                h = c.Fy + s * (c.Ty - c.Fy);
            }
            else if (Solid(in c, doorsOpen) && Penetration(in c, px, pz, rad, out _, out _, out _))
            {
                h = c.Y1;
            }
            else
            {
                continue;
            }
            if ((strict ? h < maxTop : h <= maxTop) && h > best)
            {
                best = h;
            }
        }
        return best;
    }

    /// <summary>The lowest solid underside the head rose into this step (it was above the head at the start), or +∞.</summary>
    public static double Ceiling(MotorWorld w, ReadOnlySpan<int> cand, ReadOnlySpan<uint> doorsOpen, in MotorParams p, double px, double pz,
        double headStart, double headNow)
    {
        double best = double.PositiveInfinity;
        for (int k = 0; k < cand.Length; k++)
        {
            ref readonly PlacedCollider c = ref w.Collider(cand[k]);
            if (!Solid(in c, doorsOpen) || c.Y0 < headStart || c.Y0 >= headNow || c.Y0 >= best)
            {
                continue;
            }
            if (Penetration(in c, px, pz, p.Radius, out _, out _, out _))
            {
                best = c.Y0;
            }
        }
        return best;
    }

    /// <summary>Overlap of the body disc (radius <paramref name="rad"/>) with the footprint: push-out normal and depth.</summary>
    internal static bool Penetration(in PlacedCollider c, double px, double pz, double rad, out double nx, out double nz, out double depth)
    {
        double lx = px - c.Cx;
        double lz = pz - c.Cz;
        if (c.Shape == ColliderShape.Cylinder)
        {
            double rr = rad + c.Radius;
            double d2c = lx * lx + lz * lz;
            if (d2c >= rr * rr)
            {
                nx = nz = depth = 0;
                return false;
            }
            double dc = Math.Sqrt(d2c);
            if (dc > 0)
            {
                nx = lx / dc;
                nz = lz / dc;
            }
            else
            {
                nx = 1;
                nz = 0;
            }
            depth = rr - dc;
            return true;
        }
        double u = lx * c.Ax + lz * c.Az;
        double v = -lx * c.Az + lz * c.Ax;
        double qu = u < -c.Hx ? -c.Hx : u > c.Hx ? c.Hx : u;
        double qv = v < -c.Hz ? -c.Hz : v > c.Hz ? c.Hz : v;
        double du = u - qu;
        double dv = v - qv;
        double d2 = du * du + dv * dv;
        if (d2 >= rad * rad)
        {
            nx = nz = depth = 0;
            return false;
        }
        double nu;
        double nv;
        if (d2 > 0)
        {
            double d = Math.Sqrt(d2);
            nu = du / d;
            nv = dv / d;
            depth = rad - d;
        }
        else
        {
            double pu = c.Hx - Math.Abs(u);
            double pv = c.Hz - Math.Abs(v);
            if (pu <= pv)
            {
                nu = u >= 0 ? 1 : -1;
                nv = 0;
                depth = pu + rad;
            }
            else
            {
                nu = 0;
                nv = v >= 0 ? 1 : -1;
                depth = pv + rad;
            }
        }
        nx = nu * c.Ax - nv * c.Az;
        nz = nu * c.Az + nv * c.Ax;
        return true;
    }

    /// <summary>
    /// First contact of the disc moving by (dx, dz) with the footprint's Minkowski sum: t ∈ [0, 1] and the contact normal.
    /// Only contacts the disc moves into count.
    /// </summary>
    internal static bool Sweep(in PlacedCollider c, double px, double pz, double dx, double dz, double rad, out double t, out double nx, out double nz)
    {
        t = nx = nz = 0;
        double lx = px - c.Cx;
        double lz = pz - c.Cz;
        if (c.Shape == ColliderShape.Cylinder)
        {
            double rr = rad + c.Radius;
            double a = dx * dx + dz * dz;
            double b = lx * dx + lz * dz;
            if (b >= 0 || a == 0)
            {
                return false;
            }
            double cc = lx * lx + lz * lz - rr * rr;
            if (cc > 0)
            {
                double disc = b * b - a * cc;
                if (disc < 0)
                {
                    return false;
                }
                t = (-b - Math.Sqrt(disc)) / a;
                if (t > 1)
                {
                    return false;
                }
            }
            double hx = lx + dx * t;
            double hz = lz + dz * t;
            double hl = Math.Sqrt(hx * hx + hz * hz);
            if (hl == 0)
            {
                return false;
            }
            nx = hx / hl;
            nz = hz / hl;
            return true;
        }

        double u = lx * c.Ax + lz * c.Az;
        double v = -lx * c.Az + lz * c.Ax;
        double du = dx * c.Ax + dz * c.Az;
        double dv = -dx * c.Az + dz * c.Ax;
        double ex = c.Hx + rad;
        double ez = c.Hz + rad;
        double t0 = double.NegativeInfinity;
        double t1 = double.PositiveInfinity;
        int axis = 0;
        double sgn = 0;
        if (du != 0)
        {
            double a1 = (-ex - u) / du;
            double a2 = (ex - u) / du;
            if (a1 > a2)
            {
                (a1, a2) = (a2, a1);
            }
            if (a1 > t0)
            {
                t0 = a1;
                axis = 1;
                sgn = du > 0 ? -1 : 1;
            }
            if (a2 < t1)
            {
                t1 = a2;
            }
        }
        else if (u <= -ex || u >= ex)
        {
            return false;
        }
        if (dv != 0)
        {
            double a1 = (-ez - v) / dv;
            double a2 = (ez - v) / dv;
            if (a1 > a2)
            {
                (a1, a2) = (a2, a1);
            }
            if (a1 > t0)
            {
                t0 = a1;
                axis = 2;
                sgn = dv > 0 ? -1 : 1;
            }
            if (a2 < t1)
            {
                t1 = a2;
            }
        }
        else if (v <= -ez || v >= ez)
        {
            return false;
        }
        if (axis == 0 || t0 > t1 || t1 <= 0 || t0 > 1)
        {
            return false;
        }
        double tc = t0 < 0 ? 0 : t0;
        double eu = u + du * tc;
        double ev = v + dv * tc;
        double nu;
        double nv;
        if ((eu >= -c.Hx && eu <= c.Hx) || (ev >= -c.Hz && ev <= c.Hz))
        {
            if (t0 < 0)
            {
                // Starting inside the expanded rectangle (touching within the skin): the nearest face.
                double pu = ex - Math.Abs(eu);
                double pv = ez - Math.Abs(ev);
                axis = pu <= pv ? 1 : 2;
                sgn = axis == 1 ? (eu >= 0 ? 1 : -1) : (ev >= 0 ? 1 : -1);
            }
            nu = axis == 1 ? sgn : 0;
            nv = axis == 2 ? sgn : 0;
            if (du * nu + dv * nv >= 0)
            {
                return false;
            }
            t = tc;
        }
        else
        {
            double ccu = eu > 0 ? c.Hx : -c.Hx;
            double ccv = ev > 0 ? c.Hz : -c.Hz;
            double mu = u - ccu;
            double mv = v - ccv;
            double a = du * du + dv * dv;
            double b = mu * du + mv * dv;
            if (b >= 0)
            {
                return false;
            }
            double cc = mu * mu + mv * mv - rad * rad;
            if (cc > 0)
            {
                double disc = b * b - a * cc;
                if (disc < 0)
                {
                    return false;
                }
                t = (-b - Math.Sqrt(disc)) / a;
                if (t > 1)
                {
                    return false;
                }
            }
            double hu = mu + du * t;
            double hv = mv + dv * t;
            double hl = Math.Sqrt(hu * hu + hv * hv);
            if (hl == 0)
            {
                return false;
            }
            nu = hu / hl;
            nv = hv / hl;
        }
        nx = nu * c.Ax - nv * c.Az;
        nz = nu * c.Az + nv * c.Ax;
        return true;
    }
}
