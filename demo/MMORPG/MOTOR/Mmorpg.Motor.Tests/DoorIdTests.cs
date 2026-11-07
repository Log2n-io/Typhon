using System.Text.Json;

namespace Mmorpg.Motor.Tests;

/// <summary>
/// DUNGN door records → distinct door ids (mmo-main, after M5): in a generated dungeon, opening one door does not open another.
/// Fixture written by <see cref="FixtureBuilder.DungeonDoors"/>.
/// </summary>
public class DoorIdTests
{
    private sealed record Door(int Id, double FloorY, double[][] Boxes);

    [Test]
    public void TwoDoors_DifferentStates()
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Golden.Root, "fixtures", "dungeon-doors.json")));
        var cols = new List<PlacedCollider>();
        foreach (JsonElement e in doc.RootElement.GetProperty("colliders").EnumerateArray())
        {
            cols.Add(new PlacedCollider
            {
                Shape = (ColliderShape)e.GetProperty("shape").GetInt32(), Role = (ColliderRole)e.GetProperty("role").GetInt32(),
                DoorId = (ushort)e.GetProperty("doorId").GetInt32(), Cx = D(e, "cx"), Cz = D(e, "cz"), Y0 = D(e, "y0"), Y1 = D(e, "y1"), Hx = D(e, "hx"),
                Hz = D(e, "hz"), Ax = D(e, "ax"), Az = D(e, "az"), Radius = D(e, "radius"), Fx = D(e, "fx"), Fy = D(e, "fy"), Fz = D(e, "fz"),
                Tx = D(e, "tx"), Ty = D(e, "ty"), Tz = D(e, "tz"), HalfWidth = D(e, "halfWidth"),
            });
        }
        var doors = doc.RootElement.GetProperty("doors").EnumerateArray().Select(e => new Door(e.GetProperty("id").GetInt32(), D(e, "floorY"),
            e.GetProperty("boxes").EnumerateArray().Select(b => b.EnumerateArray().Select(v => v.GetDouble()).ToArray()).ToArray())).ToList();
        Assert.That(doors.Select(d => d.Id).Distinct().Count(), Is.EqualTo(doors.Count));
        Assert.That(cols.Where(c => c.Role == ColliderRole.Door).All(c => c.DoorId >= 1), "every door collider has a record id");
        Assert.That(cols.Where(c => c.Role == ColliderRole.Door).Select(c => c.DoorId).Distinct().Count(), Is.GreaterThan(1));

        double x0 = cols.Min(c => c.Shape == ColliderShape.Ramp ? c.Fx : c.Cx) - 32, z0 = cols.Min(c => c.Shape == ColliderShape.Ramp ? c.Fz : c.Cz) - 32;
        double x1 = cols.Max(c => c.Shape == ColliderShape.Ramp ? c.Fx : c.Cx) + 32, z1 = cols.Max(c => c.Shape == ColliderShape.Ramp ? c.Fz : c.Cz) + 32;
        var w = new MotorWorld(Math.Floor(x0), Math.Floor(z0), 4, 64, (int)Math.Ceiling((x1 - Math.Floor(x0)) / 256), (int)Math.Ceiling((z1 - Math.Floor(z0)) / 256),
            false);
        w.AddColliders(cols.ToArray());

        // Two doors whose leaf the body can walk through when open.
        var usable = doors.Where(d => Passes(w, d, Bits(d.Id)) && !Passes(w, d, [])).Take(2).ToList();
        Assert.That(usable, Has.Count.EqualTo(2), "need two passable doors in the fixture");
        Door a = usable[0], b = usable[1];
        uint[] onlyA = Bits(a.Id);
        Assert.That(Passes(w, a, onlyA), Is.True, "door A open");
        Assert.That(Passes(w, b, onlyA), Is.False, "door B stays closed while only A is open");
        uint[] onlyB = Bits(b.Id);
        Assert.That(Passes(w, b, onlyB), Is.True);
        Assert.That(Passes(w, a, onlyB), Is.False);
    }

    private static double D(JsonElement e, string name) => e.GetProperty(name).GetDouble();

    private static uint[] Bits(int id)
    {
        var bits = new uint[(id >> 5) + 1];
        bits[id >> 5] = 1u << (id & 31);
        return bits;
    }

    /// <summary>Starts 1.2 m before the leaf (across its thin axis) and walks 2.4 m through it; true when the body ends beyond it.</summary>
    private static bool Passes(MotorWorld w, Door d, uint[] doorsOpen)
    {
        double[] b = d.Boxes[0];
        double cx = (b[0] + b[2]) / 2, cz = (b[1] + b[3]) / 2;
        bool alongX = b[2] - b[0] < b[3] - b[1]; // the thin axis is the way through
        double dx = alongX ? 1 : 0, dz = alongX ? 0 : 1;
        MotorParams p = MotorParams.Default;
        var s = new MoverState { X = (float)(cx - dx * 1.2), Y = (float)(d.FloorY + 0.3), Z = (float)(cz - dz * 1.2), Fz = -1, Mode = MoveMode.Air };
        for (int k = 0; k < 20; k++)
        {
            Motor.Step(w, in p, ref s, default, doorsOpen);
        }
        var input = new MoveInput { Forward = 1, Fx = (float)dx, Fz = (float)dz };
        for (int k = 0; k < 60; k++)
        {
            Motor.Step(w, in p, ref s, in input, doorsOpen);
        }
        double along = (s.X - cx) * dx + (s.Z - cz) * dz;
        return along > 0.6;
    }
}
