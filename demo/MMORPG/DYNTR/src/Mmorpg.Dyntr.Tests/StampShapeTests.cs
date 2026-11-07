using Mmorpg.Dyntr.Stamps;
using NUnit.Framework;

namespace Mmorpg.Dyntr.Tests;

/// <summary>Stamp geometry (rnd-dynamic-terrain.md §2.1): inner distance, smoothstep weight, bounds.</summary>
public class StampShapeTests
{
    private static Stamp Circle(double r = 10, double falloff = 8) =>
        new(1, 0, StampKind.Flatten, StampShape.Circle, 100, -50, r, 0, 0, 1, 0, 20, falloff);

    private static Stamp Rect(double yaw)
    {
        (double dx, double dz) = Stamp.DirectionFromYaw(yaw);
        return new Stamp(2, 0, StampKind.Flatten, StampShape.RoundedRect, 0, 0, 20, 5, 2, dx, dz, 10, 6);
    }

    [Test]
    public void Circle_WeightIsOneInside_SmoothstepAcrossFalloff_ZeroBeyond()
    {
        Stamp s = Circle();
        Assert.That(s.Weight(100, -50), Is.EqualTo(1));
        Assert.That(s.Weight(110, -50), Is.EqualTo(1));       // on the inner edge
        Assert.That(s.Weight(114, -50), Is.EqualTo(0.5).Within(1e-12)); // mid-band
        Assert.That(s.Weight(118, -50), Is.Zero);              // outer edge
        Assert.That(s.Weight(130, -50), Is.Zero);
        double prev = 1;
        for (double x = 110; x <= 118; x += 0.25)
        {
            double w = s.Weight(x, -50);
            Assert.That(w, Is.LessThanOrEqualTo(prev), "monotonic across the band");
            prev = w;
        }
    }

    [Test]
    public void RoundedRect_DistanceFollowsTheRotatedFrame()
    {
        Stamp a = Rect(0);
        Assert.That(a.DistanceToInner(19, 0), Is.Zero);
        Assert.That(a.DistanceToInner(23, 0), Is.EqualTo(3).Within(1e-12));
        Assert.That(a.DistanceToInner(0, 8), Is.EqualTo(3).Within(1e-12));

        // Rotated 90°: the long axis now runs along z.
        Stamp b = Rect(Math.PI / 2);
        Assert.That(b.DistanceToInner(0, 19), Is.Zero.Within(1e-9));
        Assert.That(b.DistanceToInner(8, 0), Is.EqualTo(3).Within(1e-9));

        // Rounded corner: outside the corner arc, the distance is to the arc, not to the sharp corner.
        double cx = 18, cz = 3; // corner circle centre
        double d = a.DistanceToInner(cx + 3, cz + 4);
        Assert.That(d, Is.EqualTo(5 - 2).Within(1e-12));
    }

    [Test]
    public void Bounds_ContainEveryPointWithWeight()
    {
        foreach (Stamp s in new[] { Circle(), Rect(0.3), Rect(2.1) })
        {
            (double x0, double z0, double x1, double z1) = s.Bounds();
            for (double x = x0 - 20; x <= x1 + 20; x += 0.5)
            {
                for (double z = z0 - 20; z <= z1 + 20; z += 0.5)
                {
                    if (s.Weight(x, z) > 0)
                    {
                        Assert.That(x >= x0 && x <= x1 && z >= z0 && z <= z1, $"stamp {s.Id}: ({x}, {z}) has weight outside its bounds");
                    }
                }
            }
        }
    }

    [Test]
    public void ValidateShape_RejectsBadSizes()
    {
        Assert.Throws<ArgumentException>(() => (Circle() with { HalfXM = 0 }).ValidateShape());
        Assert.Throws<ArgumentException>(() => (Circle() with { FalloffM = 0 }).ValidateShape());
        Assert.Throws<ArgumentException>(() => (Rect(0) with { CornerM = 6 }).ValidateShape());
        Assert.Throws<ArgumentException>(() => (Rect(0) with { DirX = 1, DirZ = 1 }).ValidateShape());
        Assert.DoesNotThrow(() => Rect(0.7).ValidateShape());
    }
}
