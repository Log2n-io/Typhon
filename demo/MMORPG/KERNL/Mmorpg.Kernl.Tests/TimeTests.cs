using Mmorpg.Kernl;
using NUnit.Framework;

namespace Mmorpg.Kernl.Tests;

public class TimeTests
{
    [Test]
    public void ManualClock_Advances_InTicks()
    {
        var clock = new ManualClock(0.05);
        clock.Advance(20);
        Assert.That(clock.Now.Tick, Is.EqualTo(20));
        Assert.That(clock.Now.Seconds, Is.EqualTo(1.0).Within(1e-12));
    }
}
