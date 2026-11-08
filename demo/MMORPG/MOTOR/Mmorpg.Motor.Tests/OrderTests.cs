namespace Mmorpg.Motor.Tests;

/// <summary>
/// Canonical collider order (slice 1, README §3.1): client and server load the same colliders in different orders and groups,
/// so a cell's candidates must come back in an order fixed by collider content alone. The step goldens order-* pin the
/// end-to-end result; this pins the candidate order itself, which those vectors rarely reach (step() is order-sensitive only
/// on exact slide ties and multi-solid depenetration). TS twin: order.test.ts.
/// </summary>
public class OrderTests
{
    [TestCase("rev")]
    [TestCase("stride")]
    [TestCase("readd")]
    public void Gather_SameSequence_AnyLoadOrder(string mode)
    {
        MotorWorld a = Build("fwd");
        MotorWorld b = Build(mode);
        int[] ba = new int[Motor.MaxCandidates], bb = new int[Motor.MaxCandidates];
        int probes = 0, multi = 0;
        for (double x = -4; x <= 4; x += 0.25)
        {
            for (double z = 16; z <= 24; z += 0.25)
            {
                int na = a.Gather(x - 0.6, z - 0.6, x + 0.6, z + 0.6, ba);
                int nb = b.Gather(x - 0.6, z - 0.6, x + 0.6, z + 0.6, bb);
                Assert.That(nb, Is.EqualTo(na), $"({x}, {z}): candidate count");
                for (int k = 0; k < na; k++)
                {
                    Assert.That(MotorWorld.CompareColliders(in a.Collider(ba[k]), in b.Collider(bb[k])), Is.Zero, $"({x}, {z}): candidate {k}");
                }
                probes++;
                multi += na > 1 ? 1 : 0;
            }
        }
        Assert.That(multi, Is.GreaterThan(probes / 2), "the pile must put several colliders in most probes");
    }

    [Test]
    public void RemoveReadd_ReusesSlots()
    {
        MotorWorld a = Build("fwd");
        MotorWorld b = Build("readd");
        Assert.That(b.ColliderSlots, Is.EqualTo(a.ColliderSlots), "removed ranges are reused, the slot array does not grow");
    }

    [Test]
    public void FreeRanges_Merge_NoGrowth()
    {
        MotorWorld w = Golden.LoadFixture("kit");
        PlacedCollider[] p = Golden.Pile(40, 0, 20);
        int g1 = w.AddColliders(p[..10]), g2 = w.AddColliders(p[10..20]), g3 = w.AddColliders(p[20..30]);
        int slots = w.ColliderSlots;
        w.RemoveColliders(g1);
        w.RemoveColliders(g3);
        w.RemoveColliders(g2);
        Assert.That(w.FreeRanges, Is.EqualTo(1), "three adjacent freed ranges merge into one");
        w.AddColliders(p[..30]);
        Assert.That(w.ColliderSlots, Is.EqualTo(slots), "a group of the merged size reuses it, no growth");
    }

    [Test]
    public void NonFinite_Throws()
    {
        MotorWorld w = Golden.LoadFixture("kit");
        PlacedCollider c = Golden.Pile(1, 0, 20)[0];
        c.Cx = double.NaN;
        Assert.Throws<ArgumentException>(() => w.AddColliders([c]));
    }

    private static MotorWorld Build(string mode)
    {
        MotorWorld w = Golden.LoadFixture("kit");
        w.AddColliders(Golden.Pile(40, 0, 20));
        Golden.Reload(w, mode);
        return w;
    }
}
