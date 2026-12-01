using NUnit.Framework;
using System;
using Typhon.Engine.Internals;

namespace Typhon.Engine.Tests.Runtime.Subscriptions;

/// <summary>
/// Review 4: the acknowledgement history starts small and grows on demand toward its ceiling, so a runtime that never refuses a command does not hold
/// megabytes of large-object arrays — and once grown it records and collects a recurring storm without allocating.
/// </summary>
[TestFixture]
class AckHistoryTests
{
    private static CommandAck[] Storm(int count)
    {
        var acks = new CommandAck[count];
        for (var i = 0; i < count; i++)
        {
            acks[i] = new CommandAck { Session = (uint)(i % 97) + 1, Seq = (ushort)i };
        }

        return acks;
    }

    [Test]
    public void ItStartsSmallAndGrowsOnlyAsFarAsATickNeeds()
    {
        const int Ceiling = 65_536;
        var history = new AckHistory(Ceiling);
        var initial = history.GrownCapacity;
        history.Record(1, Storm(3));
        var afterSmall = history.GrownCapacity;
        history.Record(2, Storm(1_000));
        var afterStorm = history.GrownCapacity;
        history.Record(3, Storm(Ceiling));

        Assert.Multiple(() =>
        {
            Assert.That(initial, Is.EqualTo(AckHistory.InitialCapacity), "not sized for the ceiling up front");
            Assert.That(afterSmall, Is.EqualTo(AckHistory.InitialCapacity), "a few rejections fit");
            Assert.That(afterStorm, Is.InRange(1_000, 2_000), "a storm grows its slot to what it needs, not to the ceiling");
            Assert.That(history.GrownCapacity, Is.EqualTo(Ceiling), "and never past the ceiling");
            Assert.That(history.MaxPerTick, Is.EqualTo(Ceiling));
        });
    }

    [Test]
    public void OnceGrownARecurringStormIsRecordedAndCollectedWithoutAllocating()
    {
        var history = new AckHistory(4_096);
        var storm = Storm(3_000);
        var into = new CommandAck[64];
        for (uint tick = 1; tick <= 16; tick++)
        {
            history.Record(tick, storm);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        var collected = 0;
        for (uint tick = 17; tick <= 64; tick++)
        {
            history.Record(tick, storm);
            history.Collect(SessionId.FromValue(5), tick - 1, tick, into, out var count, out _, out _);
            collected += count;
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Multiple(() =>
        {
            Assert.That(collected, Is.GreaterThan(0), "the storm was collected");
            Assert.That(allocated, Is.Zero, "a recurring storm allocates nothing once the history has grown");
        });
    }
}
