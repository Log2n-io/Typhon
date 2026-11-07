namespace Mmorpg.Motor.Cli;

/// <summary>Soak diagnostics: re-runs a failing step and reports what the contact code sees (MOTOR_DBG=1).</summary>
internal static class Dbg
{
    public static void Probe(MotorWorld w, MotorParams p, MoverState prev, MoveInput input, uint[] doors, MoverState after)
    {
        MoverState s = prev;
        Motor.Step(w, in p, ref s, in input, doors);
        Console.WriteLine($"  re-step equal: {s.X == after.X && s.Y == after.Y && s.Z == after.Z}; prev {prev.X},{prev.Y},{prev.Z} {prev.Mode} v {prev.Vx},{prev.Vy},{prev.Vz}");
        double reach = (Math.Sqrt((double)prev.Vx * prev.Vx + (double)prev.Vz * prev.Vz) + p.RunForward + (p.GroundAccel + p.Gravity) * p.Dt) * p.Dt + p.Radius + 0.5;
        int[] startCand = new int[Motor.MaxCandidates];
        int ns = w.Gather(prev.X - reach, prev.Z - reach, prev.X + reach, prev.Z + reach, startCand);
        int[] buf = new int[Motor.MaxCandidates];
        int n = w.Gather(s.X - 2, s.Z - 2, s.X + 2, s.Z + 2, buf);
        for (int k = 0; k < n; k++)
        {
            ref readonly PlacedCollider c = ref w.Collider(buf[k]);
            if (Contact.Penetration(in c, s.X, s.Z, p.Radius, out double nx, out double nz, out double d))
            {
                bool inStart = Array.IndexOf(startCand, buf[k], 0, ns) >= 0;
                Console.WriteLine($"  overlap id {buf[k]} {c.Shape} {c.Role} y {c.Y0:F3}..{c.Y1:F3} axis ({c.Ax:F3},{c.Az:F3}) depth {d:F4} n ({nx:F3},{nz:F3}) "
                    + $"inBand(final) {c.Y1 > s.Y + p.StepUp && c.Y0 < s.Y + p.Height} inBand(start) {c.Y1 > prev.Y + p.StepUp && c.Y0 < prev.Y + p.Height} inStartCand {inStart}");
            }
        }
        var r = default(StepResult);
        double px = s.X, pz = s.Z;
        bool ok = Contact.Depenetrate(w, buf.AsSpan(0, n), doors, in p, ref px, ref pz, s.Y, ref r);
        Console.WriteLine($"  depenetrate on the result: resolved {ok}, moved ({px - s.X:F4},{pz - s.Z:F4})");
    }
}
