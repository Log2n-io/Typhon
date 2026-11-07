using System.Text.Json.Nodes;

namespace Mmorpg.Motor.Tests;

/// <summary>
/// D8 replay: the same input stream from any snapshot reproduces the same states, byte for byte (the state is all float32 +
/// enums, nothing hidden survives a step). Snapshots every 997 steps across walk, stair, lake and mounted-kit.
/// </summary>
public class ReplayTests
{
    [TestCase("walk")]
    [TestCase("stair")]
    [TestCase("lake")]
    [TestCase("mounted-kit")]
    [TestCase("hole")]
    public void FromAnySnapshot(string name)
    {
        Golden.Vector v = Golden.Parse(JsonNode.Parse(File.ReadAllText(Path.Combine(Golden.Root, "vectors", name + ".json"))));
        MotorWorld world = Golden.LoadFixture(v.Fixture);
        MotorParams p = Golden.Params(v);
        MoverState start = Golden.Start(world, v);
        (MoveInput[] inputs, MoverState[] states) = Golden.Record(v, world);
        Span<byte> a = stackalloc byte[Golden.RecordBytes];
        Span<byte> b = stackalloc byte[Golden.RecordBytes];
        int checkedSteps = 0;
        for (int k = 0; k < v.Steps; k += 997)
        {
            MoverState s = states[k];
            for (int step = k + 1; step <= Math.Min(v.Steps, k + 2000); step++)
            {
                Motor.Step(world, in p, ref s, in inputs[step], v.DoorsOpen);
                if ((s.Flags & MoverFlags.Fell) != 0)
                {
                    s = start;
                }
                Golden.Write(a, in s);
                Golden.Write(b, in states[step]);
                Assert.That(a.SequenceEqual(b), $"{name}: replay from step {k} diverged at step {step}");
                checkedSteps++;
            }
        }
        Assert.That(checkedSteps, Is.GreaterThan(10000));
    }
}
