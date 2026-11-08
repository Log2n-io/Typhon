using Mmorpg.Netwk;
using Mmorpg.Motor.Ecs;
using NUnit.Framework;

namespace Mmorpg.Shard.Tests;

/// <summary>T1: the consume rule of SHARD README §3.2 (moves to Mmorpg.Motor.Ecs with its golden).</summary>
public class InputQueuesTests
{
    private static MoveCmd Cmd(sbyte forward) => new() { Forward = forward, Fz = -1 };

    [Test]
    public void OnePerTick_InSeqOrder()
    {
        var q = new InputQueues(4);
        q.Push(1, Cmd(1));
        q.Push(1, Cmd(-1));
        Assert.That(q.StepsThisTick(1), Is.EqualTo(1));
        Assert.That(q.Pop(1, out var r1).Forward, Is.EqualTo(1));
        Assert.That(r1, Is.False);
        Assert.That(q.Pop(1, out _).Forward, Is.EqualTo(-1));
    }

    [Test]
    public void Empty_RepeatsTheLast_AndSaysSo()
    {
        var q = new InputQueues(4);
        Assert.That(q.StepsThisTick(0), Is.Zero, "never spoke: not stepped, so nothing to predict");
        q.Push(0, Cmd(1));
        Assert.That(q.StepsThisTick(0), Is.EqualTo(1));
        q.Pop(0, out _);
        Assert.That(q.Pop(0, out var r).Forward, Is.EqualTo(1));
        Assert.That(r, Is.True);
    }

    [Test]
    public void BacklogAboveTwo_ConsumesTwo()
    {
        var q = new InputQueues(4);
        for (var i = 0; i < 3; i++)
        {
            q.Push(2, Cmd(1));
        }

        Assert.That(q.StepsThisTick(2), Is.EqualTo(2));
        q.Pop(2, out _);
        q.Pop(2, out _);
        Assert.That(q.StepsThisTick(2), Is.EqualTo(1));
    }

    [Test]
    public void Cap_DropsTheOldest()
    {
        var q = new InputQueues(1);
        var dropped = 0;
        for (sbyte i = 0; i < InputQueues.Capacity + 2; i++)
        {
            dropped += q.Push(0, new MoveCmd { Strafe = i }) ? 1 : 0;
        }

        Assert.That(dropped, Is.EqualTo(2));
        Assert.That(q.Depth(0), Is.EqualTo(InputQueues.Capacity));
        Assert.That(q.Pop(0, out _).Strafe, Is.EqualTo(2), "0 and 1 were dropped");
    }

    [Test]
    public void Reset_ForgetsQueueAndLast()
    {
        var q = new InputQueues(1);
        q.Push(0, Cmd(1));
        q.Reset(0);
        Assert.That(q.Depth(0), Is.Zero);
        Assert.That(q.StepsThisTick(0), Is.Zero, "a recycled slot waits for its first input again");
        Assert.That(q.Pop(0, out _).Forward, Is.EqualTo(0));
    }
}
