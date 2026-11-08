using System.Runtime.CompilerServices;

// The 4 KB candidate buffer is stackalloc'd per step; only the first n entries are read (review M5).
[module: SkipLocalsInit]

namespace Mmorpg.Motor;

/// <summary>
/// The controller step (README §3.4). Twinned line for line in <c>ts/src/motor.ts</c>: only + − × / sqrt floor and comparisons,
/// every value in double, one float32 rounding of the state at the end (D4). Zero allocation.
/// </summary>
public static class Motor
{
    /// <summary>Terrain segments per step: cell edges and diagonals crossed. 0.47 m per step at mount speed crosses ≤ 4.</summary>
    internal const int MaxSegments = 16;

    /// <summary>Candidate colliders gathered per step (a full dungeon room is ~100).</summary>
    internal const int MaxCandidates = 1024;

    /// <summary>A collider surface within this of the feet is what the body stands on.</summary>
    internal const double SupportEps = 0.001;

    public static StepResult Step(MotorWorld world, in MotorParams p, ref MoverState s, in MoveInput input)
        => Step(world, in p, ref s, in input, default);

    /// <param name="doorsOpen">Bitset of open door ids (bit d of word d / 32); empty = every door closed.</param>
    public static StepResult Step(MotorWorld world, in MotorParams p, ref MoverState s, in MoveInput input, ReadOnlySpan<uint> doorsOpen)
    {
        StepResult r = default;
        double dt = p.Dt;
        double sp = world.SpacingM;
        double px = s.X;
        double pz = s.Z;
        double y0 = s.Y;
        double vx = s.Vx;
        double vy = s.Vy;
        double vz = s.Vz;
        double fx = s.Fx;
        double fz = s.Fz;
        bool grounded = s.Mode == MoveMode.Ground;
        bool swimming = s.Mode == MoveMode.Swim;
        bool mounted = (s.Flags & MoverFlags.Mounted) != 0;
        double slopeCos = mounted ? p.MountSlopeCos : p.SlopeCos;

        // 1. Facing: any non-zero finite vector, normalised. NaN fails the comparison and keeps the previous facing.
        double ix = input.Fx;
        double iz = input.Fz;
        double l2 = ix * ix + iz * iz;
        if (l2 > 0 && l2 < double.PositiveInfinity)
        {
            double l = Math.Sqrt(l2);
            fx = ix / l;
            fz = iz / l;
        }
        int a = input.Forward > 0 ? 1 : input.Forward < 0 ? -1 : 0;
        int b = input.Strafe > 0 ? 1 : input.Strafe < 0 ? -1 : 0;

        // 2. Colliders near the body (reach bounds this step's displacement), then out of any it overlaps.
        double reach = (Math.Sqrt(vx * vx + vz * vz) + p.RunForward + (p.GroundAccel + p.Gravity) * dt) * dt + p.Radius + 0.5;
        Span<int> buf = stackalloc int[MaxCandidates];
        int n = world.Gather(px - reach, pz - reach, px + reach, pz + reach, buf);
        ReadOnlySpan<int> cand = buf[..n];
        if (n > 0)
        {
            Contact.Depenetrate(world, cand, doorsOpen, in p, ref px, ref pz, y0, ref r);
        }

        // 3. What the feet stand on: a collider surface, else the terrain facet.
        bool onCollider = grounded && n > 0 && Contact.Support(world, cand, doorsOpen, px, pz, in p, y0 + p.StepUp) >= y0 - SupportEps;
        double gu = (px - world.OriginX) / sp;
        double gv = (pz - world.OriginZ) / sp;
        bool steep = false;
        Facet f0 = default;
        if (grounded && !onCollider)
        {
            int i = (int)Math.Floor(gu);
            int j = (int)Math.Floor(gv);
            if (!world.TryFacet(i, j, gu - i, gv - j, vx, vz, out f0))
            {
                // Chunk not loaded under the feet (streaming, revision): hold the mover, never let it fall (review M5).
                r.Flags |= StepFlags.Blocked;
            }
            else if (f0.Hole)
            {
                grounded = false;
                r.Flags |= StepFlags.LeftGround;
            }
            else
            {
                world.Normal(in f0, out _, out double ny0, out _);
                steep = ny0 < slopeCos;
            }
        }

        bool groundedStart = grounded;
        Water(world, gu, gv, out double w0, out _);
        bool wading = grounded && w0 - y0 > p.WadeDepth;

        // 4. Horizontal velocity: per-direction maxima of the mode (swim, mount, run), slowed when wading.
        double sForward = swimming ? p.SwimSpeed : mounted ? p.MountForward : p.RunForward;
        double sBack = swimming ? p.SwimSpeed : mounted ? p.MountBack : p.RunBack;
        double sStrafe = swimming ? p.SwimSpeed : mounted ? p.MountStrafe : p.RunStrafe;
        if (wading)
        {
            sForward *= p.WadeFactor;
            sBack *= p.WadeFactor;
            sStrafe *= p.WadeFactor;
            r.Flags |= StepFlags.Wading;
        }
        Target(in p, a, b, (input.Buttons & MoveButtons.Walk) != 0, sForward, sBack, sStrafe, fx, fz, out double tx, out double tz);
        if (swimming || (grounded && !steep))
        {
            Accelerate(ref vx, ref vz, tx, tz, (tx == 0 && tz == 0 ? p.GroundDecel : p.GroundAccel) * dt);
        }
        else if (grounded)
        {
            // Steep facet: no control, gravity along the plane (horizontal part = g·ny·(nx, nz)).
            world.Normal(in f0, out double nx, out double ny, out double nz);
            vx += p.Gravity * ny * nx * dt;
            vz += p.Gravity * ny * nz * dt;
            r.Flags |= StepFlags.SteepSlide;
        }
        else if (a != 0 || b != 0)
        {
            Accelerate(ref vx, ref vz, tx, tz, p.AirAccel * dt);
        }

        // 5. Vertical.
        bool jumped = false;
        if (grounded && !steep && (input.Buttons & MoveButtons.Jump) != 0)
        {
            vy = Math.Sqrt(2 * p.Gravity * p.JumpHeight);
            grounded = false;
            jumped = true;
            r.Flags |= StepFlags.Jumped;
        }
        double dy = 0;
        if (swimming && !(w0 > Contact.NoSupport))
        {
            swimming = false; // the water is gone (chunk revision): fall
        }
        if (swimming)
        {
            // Toward the swim height (feet SwimDepth under the surface) at SwimRise, no gravity.
            double rise = p.SwimRise * dt;
            dy = w0 - p.SwimDepth - y0;
            if (dy > rise)
            {
                dy = rise;
            }
            else if (dy < -rise)
            {
                dy = -rise;
            }
            vy = 0;
        }
        else if (!grounded)
        {
            vy -= p.Gravity * dt;
            if (vy < -p.TerminalSpeed)
            {
                vy = -p.TerminalSpeed;
            }
            dy = vy * dt;
        }
        else
        {
            vy = 0;
        }

        // 6. Collide-and-slide against colliders, then walk the moved displacement over the terrain.
        double mx = vx * dt;
        double mz = vz * dt;
        double sx = px;
        double sz = pz;
        if (n > 0)
        {
            Contact.Slide(world, cand, doorsOpen, in p, px, pz, vx * dt, vz * dt, ref vx, ref vz, y0, ref r, out mx, out mz);
        }
        double y = y0;
        bool onTerrain = grounded && !onCollider;
        Traverse(world, in p, slopeCos, ref gu, ref gv, ref y, ref vx, ref vz, ref vy, ref onTerrain, mx / sp, mz / sp, dy, ref r);
        px = gu * sp + world.OriginX;
        pz = gv * sp + world.OriginZ;
        grounded = onTerrain || (grounded && onCollider && !jumped);

        // 7. Collider surfaces: step up onto them, stay on them (snap), land on them; ceilings; end overlap.
        if (n > 0)
        {
            bool wasGrounded = groundedStart && !jumped && !onTerrain;
            double sup = Contact.Support(world, cand, doorsOpen, px, pz, in p, (y0 > y ? y0 : y) + p.StepUp);
            grounded = onTerrain;
            if (sup > Contact.NoSupport)
            {
                if (onTerrain)
                {
                    if (sup > y)
                    {
                        y = sup;
                    }
                }
                else if (wasGrounded && sup >= y - p.SnapDown)
                {
                    y = sup;
                    vy = 0;
                    grounded = true;
                }
                else if (!wasGrounded && y <= sup && y0 >= sup - p.StepUp)
                {
                    y = sup;
                    vy = 0;
                    grounded = true;
                    r.Flags |= StepFlags.Landed;
                }
            }
            if (!grounded && wasGrounded)
            {
                // Walked off a collider top onto terrain within SnapDown: snap to it, as onto a lower collider (slice 1, air-step
                // probe: these fell for a step or two).
                double eu = (px - world.OriginX) / sp;
                double ev = (pz - world.OriginZ) / sp;
                int ei = (int)Math.Floor(eu);
                int ej = (int)Math.Floor(ev);
                if (world.TryFacet(ei, ej, eu - ei, ev - ej, 0, 0, out Facet fs) && !fs.Hole)
                {
                    double hs = fs.HeightAt(eu - ei, ev - ej);
                    if (hs <= y && hs >= y - p.SnapDown)
                    {
                        y = hs;
                        vy = 0;
                        grounded = true;
                    }
                }
            }
            if (!grounded && vy > 0)
            {
                double head = p.Height - Contact.HeadTolerance; // the band's effective height (a tolerated head overlap is not a ceiling yet)
                double ceil = Contact.Ceiling(world, cand, doorsOpen, in p, px, pz, y0 + head, y + head);
                if (ceil < double.PositiveInfinity)
                {
                    y = ceil - head - Contact.Skin;
                    vy = 0;
                    r.Flags |= StepFlags.Ceiling;
                }
            }
            double qx = px;
            double qz = pz;
            bool wedged = !Contact.Depenetrate(world, cand, doorsOpen, in p, ref px, ref pz, y, ref r);
            if (wedged)
            {
                // Wedged between solids: undo this step's horizontal move.
                px = sx;
                pz = sz;
                y = y0;
                vx = 0;
                vz = 0;
                vy = 0;
                grounded = s.Mode == MoveMode.Ground;
                r.Flags |= StepFlags.Wedged;
            }
            if (px != qx || pz != qz)
            {
                // Pushed sideways: the terrain there may be higher (soak, M4). Never leave the feet under it.
                double eu = (px - world.OriginX) / sp;
                double ev = (pz - world.OriginZ) / sp;
                int ei = (int)Math.Floor(eu);
                int ej = (int)Math.Floor(ev);
                if (world.TryFacet(ei, ej, eu - ei, ev - ej, 0, 0, out Facet fe) && !fe.Hole)
                {
                    double he = fe.HeightAt(eu - ei, ev - ej);
                    if (y < he && (wedged || y >= he - p.StepUp))
                    {
                        y = he;
                        vy = 0;
                        grounded = true;
                    }
                }
            }
        }

        // 8. Water at the end point: enter swim (deep, feet at or under the swim height), stay (still deep), or leave.
        Water(world, (px - world.OriginX) / sp, (pz - world.OriginZ) / sp, out double w1, out double h1);
        bool swimNow = false;
        if (w1 > Contact.NoSupport && w1 - h1 > p.SwimDepth)
        {
            swimNow = swimming || y <= w1 - p.SwimDepth;
        }
        if (swimNow)
        {
            grounded = false;
            vy = 0;
            r.Flags |= StepFlags.Swimming;
        }

        // 9. Fell, flags, one rounding.
        MoverFlags flags = s.Flags;
        if (y < p.KillY)
        {
            flags |= MoverFlags.Fell;
            r.Flags |= StepFlags.Fell;
        }
        if (grounded)
        {
            r.Flags |= StepFlags.Grounded;
        }
        s.X = (float)px;
        s.Y = (float)y;
        s.Z = (float)pz;
        s.Vx = (float)vx;
        s.Vy = (float)vy;
        s.Vz = (float)vz;
        s.Fx = (float)fx;
        s.Fz = (float)fz;
        s.Mode = swimNow ? MoveMode.Swim : grounded ? MoveMode.Ground : MoveMode.Air;
        s.Flags = flags;
        return r;
    }

    /// <summary>Water surface and ground under (gu, gv); both <see cref="Contact.NoSupport"/> where the cell is not wet.</summary>
    private static void Water(MotorWorld w, double gu, double gv, out double water, out double ground)
    {
        int i = (int)Math.Floor(gu);
        int j = (int)Math.Floor(gv);
        if (!w.TryFacet(i, j, gu - i, gv - j, 0, 0, out Facet f) || !f.Wet)
        {
            water = Contact.NoSupport;
            ground = Contact.NoSupport;
            return;
        }
        water = f.WaterAt(gu - i, gv - j);
        ground = f.Hole ? Contact.NoSupport : f.HeightAt(gu - i, gv - j);
    }

    /// <summary>Desired horizontal velocity: per-direction maxima blended on an ellipse (README §1), in world XZ.</summary>
    private static void Target(in MotorParams p, int a, int b, bool walk, double forward, double back, double strafe, double fx, double fz, out double tx,
        out double tz)
    {
        if (a == 0 && b == 0)
        {
            tx = 0;
            tz = 0;
            return;
        }
        double sf = a > 0 ? forward : back;
        double ss = strafe;
        if (walk)
        {
            sf *= p.WalkFactor;
            ss *= p.WalkFactor;
        }
        double fa = a;
        double fb = b;
        if (a != 0 && b != 0)
        {
            double inv = 1 / Math.Sqrt(2.0);
            fa = a * inv;
            fb = b * inv;
        }
        double qa = fa / sf;
        double qb = fb / ss;
        double speed = 1 / Math.Sqrt(qa * qa + qb * qb);
        double lf = fa * speed;
        double ls = fb * speed;
        // right = (−fz, fx) (README §2).
        tx = lf * fx - ls * fz;
        tz = lf * fz + ls * fx;
    }

    private static void Accelerate(ref double vx, ref double vz, double tx, double tz, double maxDelta)
    {
        double dx = tx - vx;
        double dz = tz - vz;
        double d2 = dx * dx + dz * dz;
        if (d2 <= maxDelta * maxDelta)
        {
            vx = tx;
            vz = tz;
            return;
        }
        double k = maxDelta / Math.Sqrt(d2);
        vx += dx * k;
        vz += dz * k;
    }

    /// <summary>
    /// Walks the displacement (du, dv) in grid units across terrain triangles, splitting it at every cell edge and diagonal
    /// (README §3.2): grounded movers follow the facets, steep facets remove the uphill component, airborne movers land where
    /// the linear path meets a facet (exact per segment: both are linear), holes drop the mover.
    /// </summary>
    private static void Traverse(MotorWorld w, in MotorParams p, double slopeCos, ref double gu, ref double gv, ref double y, ref double vx, ref double vz,
        ref double vy, ref bool grounded, double du, double dv, double dy, ref StepResult r)
    {
        int seg = 0;
        while (seg < MaxSegments && (du != 0 || dv != 0))
        {
            seg++;
            int i = (int)Math.Floor(gu);
            int j = (int)Math.Floor(gv);
            if (gu == i && du < 0)
            {
                i--;
            }
            if (gv == j && dv < 0)
            {
                j--;
            }
            double u = gu - i;
            double v = gv - j;
            if (!w.TryFacet(i, j, u, v, du, dv, out Facet f))
            {
                r.Flags |= StepFlags.Blocked;
                vx = 0;
                vz = 0;
                du = 0;
                dv = 0;
                break;
            }
            if (!grounded && !f.Hole && y < f.HeightAt(u, v) - p.StepUp)
            {
                // Below the surface beside a hole: its rim is a wall (never pop up through the terrain).
                r.Flags |= StepFlags.Blocked;
                vx = 0;
                vz = 0;
                du = 0;
                dv = 0;
                break;
            }
            if (grounded && !f.Hole)
            {
                w.Normal(in f, out _, out double ny, out _);
                if (ny < slopeCos)
                {
                    // Steep: remove the uphill component of the path and of the velocity (slide along the level line).
                    double g2 = f.Gu * f.Gu + f.Gv * f.Gv;
                    double up = du * f.Gu + dv * f.Gv;
                    if (up > 0)
                    {
                        double k = up / g2;
                        du -= k * f.Gu;
                        dv -= k * f.Gv;
                        r.Flags |= StepFlags.SteepSlide;
                    }
                    double upv = vx * f.Gu + vz * f.Gv;
                    if (upv > 0)
                    {
                        double kv = upv / g2;
                        vx -= kv * f.Gu;
                        vz -= kv * f.Gv;
                    }
                    if (du == 0 && dv == 0)
                    {
                        break;
                    }
                }
            }

            // Exit of the triangle along the path, as a fraction t of the remaining displacement. Cell borders are snapped
            // exactly (a rounded crossing could leave the point a hair inside and stall); the diagonal uses DiagonalEps.
            double cu = du > 0 ? (1 - u) / du : du < 0 ? -u / du : 2;
            double cv = dv > 0 ? (1 - v) / dv : dv < 0 ? -v / dv : 2;
            double s0 = f.Flip ? 1 - (u + v) : v - u;
            double ds = f.Flip ? -(du + dv) : dv - du;
            double cd = (ds < 0 && s0 > MotorWorld.DiagonalEps) || (ds > 0 && s0 < -MotorWorld.DiagonalEps) ? -s0 / ds : 2;
            double t = 1;
            if (cu < t)
            {
                t = cu;
            }
            if (cv < t)
            {
                t = cv;
            }
            if (cd < t)
            {
                t = cd;
            }

            double rem = 1 - t;
            gu = cu == t ? (du > 0 ? i + 1 : i) : gu + du * t;
            gv = cv == t ? (dv > 0 ? j + 1 : j) : gv + dv * t;
            du *= rem;
            dv *= rem;
            if (f.Hole)
            {
                if (grounded)
                {
                    grounded = false;
                    r.Flags |= StepFlags.LeftGround;
                }
                y += dy * t;
                dy *= rem;
            }
            else if (grounded)
            {
                y = f.HeightAt(gu - i, gv - j);
            }
            else
            {
                y += dy * t;
                dy *= rem;
                double h = f.HeightAt(gu - i, gv - j);
                if (y < h)
                {
                    y = h;
                    grounded = true;
                    vy = 0;
                    dy = 0;
                    r.Flags |= StepFlags.Landed;
                }
            }
        }
        if ((du != 0 || dv != 0) && (r.Flags & StepFlags.Blocked) == 0)
        {
            r.Flags |= StepFlags.IterationCap;
        }
        r.Segments = seg;

        // Remaining fall (no horizontal motion left), then settle on the facet under the final point.
        y += dy;
        int fi = (int)Math.Floor(gu);
        int fj = (int)Math.Floor(gv);
        if (w.TryFacet(fi, fj, gu - fi, gv - fj, 0, 0, out Facet ff))
        {
            if (ff.Hole)
            {
                if (grounded)
                {
                    grounded = false;
                    r.Flags |= StepFlags.LeftGround;
                }
            }
            else
            {
                double h = ff.HeightAt(gu - fi, gv - fj);
                if (grounded)
                {
                    y = h;
                }
                else if (y < h && y >= h - p.StepUp)
                {
                    // Deeper than step-up: the point sits on a hole's rim line, falling inside it.
                    y = h;
                    grounded = true;
                    vy = 0;
                    r.Flags |= StepFlags.Landed;
                }
            }
        }
    }
}
