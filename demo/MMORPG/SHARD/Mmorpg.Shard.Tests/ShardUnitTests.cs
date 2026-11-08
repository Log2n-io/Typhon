using Mmorpg.Motor;
using Mmorpg.Motor.Ecs;
using Mmorpg.Motor.Sources;
using Mmorpg.Shard.Systems;
using Mmorpg.Netwk;
using NUnit.Framework;

namespace Mmorpg.Shard.Tests;

/// <summary>T1: SHARD's pure pieces, no engine, no network.</summary>
public class ShardUnitTests
{
    private static readonly string Fixture = Path.Combine(TestContext.CurrentContext.TestDirectory, "../../../../../MOTOR/golden/fixtures/synthetic");

    [TestCase(0f, -1f, 0d, TestName = "North (−Z) is yaw 0")]
    [TestCase(1f, 0f, -Math.PI / 2, TestName = "East (+X) is yaw −90°")]
    [TestCase(-1f, 0f, Math.PI / 2, TestName = "West is yaw +90°")]
    [TestCase(0.6f, -0.8f, -0.6435011087932844, TestName = "Asymmetric 3-4-5 facing")]
    public void YawFollowsMotorConvention(float fx, float fz, double expected)
    {
        var yaw = Facing.YawOf(fx, fz);
        Assert.That(yaw, Is.EqualTo(expected).Within(1e-6));

        // And back: f = (−sin ψ, −cos ψ).
        Assert.That(-Math.Sin(yaw), Is.EqualTo(fx).Within(1e-6));
        Assert.That(-Math.Cos(yaw), Is.EqualTo(fz).Within(1e-6));
    }

    [Test]
    public void SpawnSpreadsDeterministicallyInsideTheRadiusWithoutOverlap()
    {
        var spawn = new SpawnPolicy(100, -50, 70);
        var points = new (float X, float Z)[600];
        for (var i = 0; i < points.Length; i++)
        {
            points[i] = spawn.PositionFor(i);
            Assert.That(spawn.PositionFor(i), Is.EqualTo(points[i]), "deterministic");
            var d = Math.Sqrt(Math.Pow(points[i].X - 100, 2) + Math.Pow(points[i].Z + 50, 2));
            Assert.That(d, Is.LessThanOrEqualTo(70.001));
        }

        var minGap = double.MaxValue;
        for (var i = 0; i < points.Length; i++)
        {
            for (var j = i + 1; j < points.Length; j++)
            {
                minGap = Math.Min(minGap, Math.Sqrt(Math.Pow(points[i].X - points[j].X, 2) + Math.Pow(points[i].Z - points[j].Z, 2)));
            }
        }

        Assert.That(minGap, Is.GreaterThan(2 * 0.35), "bodies (radius 0.35 m) never spawn overlapping");
    }

    [Test]
    public void OnTerrain_IsTrueOnTheSurfaceOnly()
    {
        var world = TerraSource.LoadFixture(Fixture);
        Assert.That(world.GroundAt(-200, 0, out var gy, out _, out _, out _), Is.True);
        var on = new Mover { X = -200, Y = (float)gy, Z = 0, Mode = (byte)MoveMode.Ground };
        Assert.That(MoveSystem.OnTerrain(world, in on), Is.True, "standing on the terrain: the ground clamp applies, no y on the wire");

        var above = on with { Y = (float)(gy + 0.5) };
        Assert.That(MoveSystem.OnTerrain(world, in above), Is.False, "0.5 m up (a collider top): y is sent");

        var outside = on with { X = 10_000 };
        Assert.That(MoveSystem.OnTerrain(world, in outside), Is.False, "no terrain there");
    }
}

/// <summary>T1: the stepped-seq mirror (AckSeq) follows MOTOR's queue exactly: FIFO, drop-oldest, repeats keep the last stepped seq.</summary>
public class SeqRingTests
{
    [Test]
    public void StepsInOrder_RepeatsKeepTheLastStepped()
    {
        var q = new InputQueues(2);
        var s = new SeqRing(2);
        Assert.That(s.Stepped(1), Is.Zero);
        for (ushort seq = 10; seq < 13; seq++)
        {
            q.Push(1, default);
            s.Push(1, seq);
        }

        // A backlog of 3 still steps once per tick (no catch-up since rule 3 was deleted): two ticks consume 10 and 11.
        for (var tick = 0; tick < 2; tick++)
        {
            Assert.That(q.StepsThisTick(1), Is.EqualTo(1), "never two steps in one tick");
            q.Pop(1, out var repeated);
            s.Consumed(1, repeated);
        }

        Assert.That(s.Stepped(1), Is.EqualTo(11), "the state is after seq 11; 12 is still queued, though the engine's lastSeq already says 12");
        q.Pop(1, out var r1);
        s.Consumed(1, r1);
        Assert.That(s.Stepped(1), Is.EqualTo(12));
        q.Pop(1, out var r2);
        s.Consumed(1, r2);
        Assert.That(r2, Is.True);
        Assert.That(s.Stepped(1), Is.EqualTo(12), "a repeat steps no new seq");
    }

    [Test]
    public void DropOldestAtCapacity_LikeTheQueue()
    {
        var q = new InputQueues(1);
        var s = new SeqRing(1);
        for (ushort seq = 1; seq <= InputQueues.Capacity + 2; seq++)
        {
            q.Push(0, default);
            s.Push(0, seq);
        }

        q.Pop(0, out var r);
        s.Consumed(0, r);
        Assert.That(s.Stepped(0), Is.EqualTo(3), "seqs 1 and 2 were dropped with their inputs");
        s.Reset(0);
        Assert.That(s.Stepped(0), Is.Zero);
    }
}

/// <summary>T1: the spawn never places a body where the probe says a solid is (a body spawned inside a building stays wedged for ever).</summary>
public class SpawnClearTests
{
    [Test]
    public void SkipsBlockedCandidates_Deterministically()
    {
        var spawn = new SpawnPolicy(0, 0, 50);
        var blocked = new HashSet<(float, float)>();
        for (var a = 0; a < 3; a++)
        {
            blocked.Add(spawn.PositionFor(7 + (a * 4099)));
        }

        (bool, float) Probe(float x, float z) => (!blocked.Contains((x, z)), 12.5f);
        var first = spawn.FindClear(7, Probe);
        Assert.That(first, Is.EqualTo(spawn.FindClear(7, Probe)), "deterministic");
        Assert.That(blocked.Contains((first.X, first.Z)), Is.False);
        Assert.That((first.X, first.Z), Is.EqualTo(spawn.PositionFor(7 + (3 * 4099))), "the first clear candidate");
        Assert.That(first.Y, Is.EqualTo(12.5f), "the probe's ground height");
        Assert.That(spawn.Failures, Is.Zero);
    }

    [Test]
    public void NoClearSpot_CountsAFailure()
    {
        var spawn = new SpawnPolicy(0, 0, 50);
        spawn.FindClear(1, (_, _) => (false, 0f));
        Assert.That(spawn.Failures, Is.EqualTo(1));
    }
}
