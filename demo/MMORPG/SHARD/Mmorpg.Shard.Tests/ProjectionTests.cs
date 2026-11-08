using System.Text.Json;
using NUnit.Framework;

namespace Mmorpg.Shard.Tests;

/// <summary>
/// T2: the network policy as the catalog states it (ShardReplication), on a real but tiny engine: started, never serving, no client. Pins what CLINT
/// and the codegen rely on: ground-clamped 3D motion, no public y, the exact owner section, queued MoveCmd.
/// </summary>
[NonParallelizable]
[Category("T2")]
public class ProjectionTests
{
    private static readonly string Fixture = Path.Combine(TestContext.CurrentContext.TestDirectory, "../../../../../MOTOR/golden/fixtures/synthetic");

    [Test]
    [CancelAfter(10_000)]
    public void CatalogStatesTheNetworkPolicy()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mmorpg-shard-proj-" + Guid.NewGuid().ToString("N"));
        using var shard = new ShardHost(new ShardOptions
        {
            WorldFixture = Fixture, WorldEdgeM = 1024, WorkerCount = 2, MaxSessions = 16, DatabaseDirectory = dir, PageCacheBytes = 16UL << 20,
        });
        shard.Build();
        shard.Start();
        using var doc = JsonDocument.Parse(shard.CatalogJson);
        var root = doc.RootElement;

        var player = root.GetProperty("archetypes").EnumerateArray().Single(a => a.GetProperty("name").GetString() == "Player");
        var position = player.GetProperty("position");
        Assert.That(position.GetProperty("pos").GetProperty("t").GetString(), Is.EqualTo("pos3"));
        Assert.That(position.GetProperty("ground").GetBoolean(), Is.True, "ground-clamped motion (#1616)");
        Assert.That(position.GetProperty("up").GetInt32(), Is.EqualTo(1));

        var publicFields = player.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()).ToArray();
        Assert.That(publicFields, Is.EquivalentTo(new[] { "appearanceSeed", "kind", "name", "mounted", "mode", "yaw" }), "no public y");

        var owner = player.GetProperty("owner").GetProperty("fields").EnumerateArray()
            .ToDictionary(f => f.GetProperty("name").GetString(), f => f.GetProperty("codec").GetProperty("t").GetString());
        foreach (var f in new[] { "X", "Y", "Z", "Vx", "Vy", "Vz", "Fx", "Fz" })
        {
            Assert.That(owner[f], Is.EqualTo("f32"), $"{f} exact (D4)");
        }

        Assert.That(owner.Keys, Is.SupersetOf(new[] { "Mode", "Flags", "QueueDepth", "Repeats" }));

        var move = root.GetProperty("commands").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "MoveCmd");
        Assert.That(move.GetProperty("delivery").GetString(), Is.EqualTo("queued"), "never coalesced (rules 1–5)");
        Assert.That(move.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("codec").GetProperty("t").GetString()),
            Is.EquivalentTo(new[] { "u8", "i8", "f32", "f32", "i8" }), "MoveCmd travels exact");
        Assert.That(root.GetProperty("tick").GetProperty("periodUs").GetInt32(), Is.EqualTo(33333), "30 Hz = MOTOR's golden step");
    }
}
