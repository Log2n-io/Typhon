using System.Text.Json;
using System.Text.Json.Nodes;
using Mmorpg.Motor.Ecs;
using Mmorpg.Netwk;

namespace Mmorpg.Motor.Tests;

/// <summary>
/// Mmorpg.Motor.Ecs (slice 1): the input rule (SHARD README §3.2) pinned by <c>golden/input-rule.json</c>, shared with the TS
/// twin, and <see cref="MotorStep"/> = <see cref="Motor.Step(MotorWorld, in MotorParams, ref MoverState, in MoveInput, ReadOnlySpan{uint})"/>.
/// </summary>
public class EcsTests
{
    [Test]
    public void InputRule_Golden()
    {
        string path = Path.Combine(Golden.Root, "input-rule.json");
        JsonNode node = JsonNode.Parse(File.ReadAllText(path));
        var expect = new JsonArray();
        var q = new InputQueues(1);
        int ticks = (int)node["ticks"];
        uint repeats = 0, dropped = 0;
        for (int t = 0; t < ticks; t++)
        {
            foreach (JsonNode e in node["events"].AsArray())
            {
                if ((int)e["tick"] != t)
                {
                    continue;
                }
                if (e["reset"] is JsonNode r && (bool)r)
                {
                    q.Reset(0);
                }
                foreach (JsonNode s in e["push"]?.AsArray() ?? [])
                {
                    dropped += q.Push(0, new MoveCmd { Forward = 1, Fx = (int)s, Fz = 0 }) ? 1u : 0u;
                }
            }
            var steps = new JsonArray();
            int n = q.StepsThisTick(0);
            for (int k = 0; k < n; k++)
            {
                MoveCmd c = q.Pop(0, out bool repeated);
                repeats += repeated ? 1u : 0u;
                steps.Add(repeated ? -(int)c.Fx : (int)c.Fx);
            }
            expect.Add(new JsonObject { ["steps"] = steps, ["depth"] = q.Depth(0) });
        }
        var totals = new JsonObject { ["repeats"] = repeats, ["dropped"] = dropped };

        // The rule's own claims, independent of the recorded vector.
        Assert.That(expect.Take(3).All(x => x["steps"].AsArray().Count == 0), "rule 5: no step before the first input");
        Assert.That(expect[5]["steps"].AsArray().Select(x => (int)x), Is.EqualTo(new[] { -2 }), "rule 2: empty → repeat last");
        Assert.That(expect.All(x => x["steps"].AsArray().Count <= 1), "exactly one step per tick, bursts included (rule 3 removed)");
        Assert.That(expect[7]["depth"].GetValue<int>(), Is.EqualTo(3), "a burst of 4 waits in the queue");
        Assert.That(dropped, Is.EqualTo(4u), "rule 4: 12 pushed onto an empty queue of 8 → 4 dropped");
        Assert.That(expect.Skip(20).Take(4).All(x => x["steps"].AsArray().Count == 0), "rule 5 re-armed by a reset");

        if (Environment.GetEnvironmentVariable("MOTOR_GOLDEN_WRITE") == "1")
        {
            node["expect"] = expect;
            node["totals"] = totals;
            File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Assert.Ignore("input-rule.json written");
        }
        Assert.That(node["expect"], Is.Not.Null, "no expect yet (run with MOTOR_GOLDEN_WRITE=1)");
        Assert.That(expect.ToJsonString(), Is.EqualTo(node["expect"].ToJsonString()));
        Assert.That(totals.ToJsonString(), Is.EqualTo(node["totals"].ToJsonString()));
    }

    [Test]
    public void MotorStep_EqualsMotorStep()
    {
        MotorWorld w = Golden.LoadFixture("kit");
        MotorParams p = MotorParams.Default;
        var adapter = new MotorStep(w, p);
        var s = new MoverState { X = 2, Y = 0.5f, Z = 15, Fz = -1, Mode = MoveMode.Air };
        Mover m = Mover.From(in s);
        for (int k = 0; k < 300; k++)
        {
            var cmd = new MoveCmd { Forward = 1, Strafe = (sbyte)(k / 50 % 3 - 1), Buttons = (byte)(k % 90 == 30 ? MoveButtons.Jump : 0), Fx = 0.6f, Fz = 0.8f };
            Motor.Step(w, in p, ref s, MotorStep.Input(in cmd), []);
            adapter.Step(ref m, in cmd, []);
            MoverState ms = m.ToState();
            Assert.That(ms, Is.EqualTo(s), $"step {k}");
        }
    }
}
