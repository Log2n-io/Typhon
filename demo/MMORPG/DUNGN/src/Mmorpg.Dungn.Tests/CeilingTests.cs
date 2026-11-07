using Mmorpg.Dungn.Bundle;
using Mmorpg.Dungn.Params;
using Mmorpg.Dungn.Tiles;
using NUnit.Framework;

namespace Mmorpg.Dungn.Tests;

/// <summary>Ceiling tiles; broken ones with rubble below and a light shaft or a dark cap above.</summary>
public class CeilingTests
{
    private static (HashSet<(int L, int I, int J)> Cells, Dictionary<(int, int, int), string> Ceiling) Read(GenerationResult r)
    {
        var cells = new HashSet<(int, int, int)>();
        foreach (RoomInfo room in r.Manifest.Rooms)
        {
            foreach (int[] row in room.Rows)
            {
                for (int i = row[1]; i <= row[2]; i++)
                {
                    cells.Add((room.Level, i, row[0]));
                }
            }
        }

        var ceiling = new Dictionary<(int, int, int), string>();
        foreach (PlacedPiece p in TilesCodec.Decode(r.TilesBin).Grid)
        {
            AssetInfo a = r.Manifest.Assets[p.Asset];
            if (a.Layer == "ceiling")
            {
                Assert.That(ceiling.TryAdd((p.Level, p.I, p.J), a.Id), Is.True, $"two ceilings at L{p.Level} ({p.I}, {p.J})");
            }
        }

        return (cells, ceiling);
    }

    [TestCase("medium")]
    [TestCase("large")]
    public void EveryRoomCell_HasOneCeiling_UnlessARoomLiesAbove(string preset)
    {
        for (ulong seed = 1; seed <= 5; seed++)
        {
            GenerationResult r = DungeonGenerator.Generate(seed, new DungeonParams { Preset = preset, Pits = 1 }, new PlaceholderTileSource());
            Assert.That(r.Issues, Is.Empty, $"seed {seed}: {string.Join("; ", r.Issues.Select(i => $"{i.Code} {i.Detail}"))}");
            (HashSet<(int L, int I, int J)> cells, Dictionary<(int, int, int), string> ceiling) = Read(r);
            int covered = 0, underRoom = 0;
            foreach ((int l, int i, int j) in cells)
            {
                bool roomAbove = l > 0 && cells.Contains((l - 1, i, j));
                Assert.That(ceiling.ContainsKey((l, i, j)), Is.EqualTo(!roomAbove), $"seed {seed}: L{l} ({i}, {j}), room above: {roomAbove}");
                covered += roomAbove ? 0 : 1;
                underRoom += roomAbove ? 1 : 0;
            }

            Assert.That(ceiling.Keys.All(cells.Contains), Is.True, "no ceiling over an empty cell");
            Assert.That(covered, Is.GreaterThan(0));
            if (preset == "large")
            {
                Assert.That(underRoom, Is.GreaterThan(0), "stairs and pits put rooms under rooms");
            }
        }
    }

    [Test]
    public void BrokenCeilings_OnePerRoom_RubbleBelow_ShaftOrCapAbove()
    {
        int broken = 0, shafts = 0, caps = 0, rubble = 0, offCentre = 0;
        for (ulong seed = 1; seed <= 6; seed++)
        {
            GenerationResult r = DungeonGenerator.Generate(seed, new DungeonParams { Preset = "large", BrokenCeilings = 1 }, new PlaceholderTileSource());
            Assert.That(r.Issues, Is.Empty, $"seed {seed}: {string.Join("; ", r.Issues.Select(i => $"{i.Code} {i.Detail}"))}");
            (_, Dictionary<(int L, int I, int J), string> ceiling) = Read(r);
            var brokenCells = ceiling.Where(kv => kv.Value == "ph.ceiling_broken").Select(kv => kv.Key).ToList();
            broken += brokenCells.Count;
            var byRoom = new Dictionary<int, int>();
            foreach ((int l, int i, int j) in brokenCells)
            {
                int room = r.Manifest.Rooms.First(x => x.Level == l && x.Rows.Any(row => row[0] == j && row[1] <= i && i <= row[2])).Id;
                byRoom[room] = byRoom.GetValueOrDefault(room) + 1;
                Assert.That(r.Manifest.Rooms[room - 1].Role, Is.Not.EqualTo("corridor").And.Not.EqualTo("stair").And.Not.EqualTo("pit"));
                // Above: a shaft (a colour-2 light over the hole, 1.5 m above the slab) or nothing (a dark cap).
                bool shaft = r.Manifest.Lights.Any(li => li.Colour == 2 && li.Level == l
                    && Math.Abs(li.Position[0] - (i + 0.5) * 4) < 1e-9 && Math.Abs(li.Position[2] - (j + 0.5) * 4) < 1e-9
                    && Math.Abs(li.Position[1] - (-l * 4 + 5.5)) < 1e-9);
                shafts += shaft ? 1 : 0;
                caps += shaft ? 0 : 1;
                // Below: rubble inside the cell when its footprint was free, mostly pushed off the centre (pool on bare floor).
                FreePiece[] here = [.. TilesCodec.Decode(r.TilesBin).Free.Where(f => r.Manifest.Assets[f.Asset].Id == "ph.rubble"
                    && Math.Abs(f.X - (i + 0.5) * 4) < 2 && Math.Abs(f.Z - (j + 0.5) * 4) < 2)];
                rubble += here.Length > 0 ? 1 : 0;
                offCentre += here.Any(f => Math.Max(Math.Abs(f.X - (i + 0.5) * 4), Math.Abs(f.Z - (j + 0.5) * 4)) > 0.5) ? 1 : 0;
            }

            Assert.That(byRoom.Values, Has.All.EqualTo(1), "one broken tile per room at most");
            Assert.That(r.Manifest.Lights.Count(li => li.Colour == 2), Is.EqualTo(brokenCells.Count(c => r.Manifest.Lights.Any(li =>
                li.Colour == 2 && li.Level == c.L && Math.Abs(li.Position[0] - (c.I + 0.5) * 4) < 1e-9 && Math.Abs(li.Position[2] - (c.J + 0.5) * 4) < 1e-9))),
                "every shaft light stands over a broken tile");
        }

        Assert.That(broken, Is.GreaterThan(10));
        Assert.That(shafts, Is.GreaterThan(0), "some voids are light shafts");
        Assert.That(caps, Is.GreaterThan(0), "some voids are dark caps");
        Assert.That(rubble, Is.GreaterThan(broken / 2), "rubble lies under most broken tiles");
        Assert.That(offCentre, Is.GreaterThan(rubble / 2), "most rubble sits in a corner of its cell");
    }

    [Test]
    public void ThemeWithoutCeilingTiles_StaysOpenTopped()
    {
        GenerationResult r = DungeonGenerator.Generate(2, new DungeonParams { Preset = "medium" }, new NoCeiling(new PlaceholderTileSource()));
        Assert.That(r.Manifest.Assets.Any(a => a.Layer == "ceiling"), Is.False);
        Assert.That(r.Issues, Is.Empty);
    }

    private sealed class NoCeiling(ITileSource inner) : ITileSource
    {
        public int CatalogueVersion => inner.CatalogueVersion;

        public IReadOnlyList<TileChoice> Query(in TileQuery q) => q.Slot is SlotKind.Ceiling or SlotKind.CeilingBroken ? [] : inner.Query(q);
    }
}
