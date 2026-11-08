using NUnit.Framework;

namespace Mmorpg.Botrs.Tests;

/// <summary>T1: the wander persona, pure (no network, no shard).</summary>
public class WandererTests
{
    private const int Hz = 30;

    [Test]
    public void SameSeedAndIndex_SameInputs_OtherIndex_Differs()
    {
        var a = new Wanderer(7, 3);
        var b = new Wanderer(7, 3);
        var c = new Wanderer(7, 4);
        var differs = false;
        for (var t = 0; t < 3000; t++)
        {
            var x = a.Next(t, Hz);
            Assert.That(b.Next(t, Hz), Is.EqualTo(x));
            differs |= !c.Next(t, Hz).Equals(x);
        }

        Assert.That(differs, Is.True);
    }

    [Test]
    public void RunsForward_UnitFacing_HoldsTwoToEightSeconds()
    {
        var w = new Wanderer(1, 0);
        var last = w.Next(0, Hz);
        var lastTurn = 0;
        var turns = 0;
        for (var t = 1; t < 30 * 600; t++)
        {
            var m = w.Next(t, Hz);
            Assert.That(m.Forward, Is.EqualTo(1));
            Assert.That(m.Strafe, Is.Zero);
            Assert.That(m.Buttons, Is.Zero, "never jumps");
            Assert.That(Math.Sqrt((m.Fx * m.Fx) + (m.Fz * m.Fz)), Is.EqualTo(1).Within(1e-6));
            if (m.Fx != last.Fx || m.Fz != last.Fz)
            {
                var held = (t - lastTurn) / (double)Hz;
                Assert.That(held, Is.InRange(Wanderer.MinHoldS - 0.05, Wanderer.MaxHoldS + 0.05));
                lastTurn = t;
                turns++;
            }

            last = m;
        }

        Assert.That(turns, Is.InRange(600 / 8, 600 / 2), "about one turn every 2–8 s over 10 minutes");
    }
}
