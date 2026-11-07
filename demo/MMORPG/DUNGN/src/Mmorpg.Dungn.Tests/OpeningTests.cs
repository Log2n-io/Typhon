using Mmorpg.Dungn.Checks;
using Mmorpg.Dungn.Graph;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Params;
using Mmorpg.Dungn.Raster;
using Mmorpg.Dungn.Tiles;
using Mmorpg.Dungn.Walk;
using NUnit.Framework;

namespace Mmorpg.Dungn.Tests;

/// <summary>Arches, windows and the layout-seed retry (Loïc, M3 follow-up).</summary>
public class OpeningTests
{
    private const int R = WalkGrid.Resolution;

    /// <summary>A window is seen through, not walked through: replacing the only door into room 2 by a window cuts it off.</summary>
    [Test]
    public void Window_IsNotAPassage_Door_Is()
    {
        DungeonLayout fixedLayout = FixedLayouts.ThreeRooms();
        Assert.That(Reaches(fixedLayout, 2), Is.True, "baseline: the door connects room 2");

        Door[] doors = [.. fixedLayout.Doors.Select(d => d.RoomA == 1 && d.RoomB == 2 ? d with { Kind = EdgeKind.Window } : d)];
        var windowed = new DungeonLayout(
            fixedLayout.Width,
            fixedLayout.Depth,
            fixedLayout.Levels,
            fixedLayout.Rooms,
            doors,
            fixedLayout.Stairs,
            fixedLayout.Pillars);
        Assert.That(Reaches(windowed, 2), Is.False, "a window must not connect room 2");
    }

    [Test]
    public void ArchesAndWindows_FollowTheirRules()
    {
        int arches = 0;
        int windows = 0;
        int corridorWindows = 0;
        for (ulong seed = 1; seed <= 200; seed++)
        {
            DungeonLayout layout = LayoutGenerator.Generate(seed, GraphGenerator.Generate(seed, GraphPreset.Large)).Layout;
            Dictionary<int, Room> rooms = layout.Rooms.ToDictionary(r => r.Id);
            foreach (Door d in layout.Doors)
            {
                Room a = rooms[d.RoomA];
                Room b = rooms[d.RoomB];
                bool hallCorridor = (a.Shape == "hall" && b.Role == RoomRole.Corridor) || (b.Shape == "hall" && a.Role == RoomRole.Corridor);
                if (d.Kind == EdgeKind.Door)
                {
                    Assert.That(hallCorridor, Is.False, $"seed {seed}: a plain door between hall and corridor ({d.RoomA}↔{d.RoomB}) must be an arch");
                }

                if (d.Kind == EdgeKind.Arch)
                {
                    arches++;
                    Assert.That(hallCorridor, Is.True, $"seed {seed}: arch {d.RoomA}↔{d.RoomB} is not hall↔corridor");
                }

                if (d.Kind == EdgeKind.Window)
                {
                    windows++;
                    foreach (Room r in new[] { a, b })
                    {
                        Assert.That(r.Role, Is.Not.AnyOf(RoomRole.Stair, RoomRole.Secret), $"seed {seed}: window into a {r.Role}");
                    }

                    Assert.That(a.Role == RoomRole.Corridor && b.Role == RoomRole.Corridor, Is.False, $"seed {seed}: corridor–corridor window");
                    corridorWindows += a.Role == RoomRole.Corridor || b.Role == RoomRole.Corridor ? 1 : 0;
                }

                // One opening per room pair at most when a window is involved (a window never doubles a door).
                (int, int) key = (Math.Min(d.RoomA, d.RoomB), Math.Max(d.RoomA, d.RoomB));
                if (d.Kind == EdgeKind.Window)
                {
                    Assert.That(layout.Doors.Count(o => (Math.Min(o.RoomA, o.RoomB), Math.Max(o.RoomA, o.RoomB)) == key), Is.EqualTo(1), $"seed {seed}");
                }

            }

            // Every window edge is buildable: rasterising and placing it is covered by the batch; here the edge must sit
            // between its two rooms on a straight wall (same rooms on both sides along the wall).
            LevelGrid[] grids = Rasterizer.Rasterize(layout);
            foreach (Door w in layout.Doors.Where(d => d.Kind == EdgeKind.Window))
            {
                LevelGrid g = grids[w.Level];
                (int di, int dj) = Dirs.Step(w.Side);
                foreach (int s in new[] { 1, -1 })
                {
                    Assert.That(g.RoomAt(w.I + dj * s, w.J + di * s), Is.EqualTo(g.RoomAt(w.I, w.J)), $"seed {seed}: window wall not straight");
                    Assert.That(g.RoomAt(w.I + di + dj * s, w.J + dj + di * s), Is.EqualTo(g.RoomAt(w.I + di, w.J + dj)), $"seed {seed}");
                }
            }
        }

        Assert.That(arches, Is.GreaterThan(0), "no arch in 200 large seeds: the rule is vacuous");
        Assert.That(windows, Is.GreaterThan(0), "no window in 200 large seeds: the rule is vacuous");
        Assert.That(corridorWindows, Is.GreaterThan(0), "no room–corridor window in 200 large seeds");
    }

    /// <summary>The window chance is a parameter: 0 gives none, and it never changes the placed rooms.</summary>
    [Test]
    public void WindowChance_Zero_GivesNoWindow_AndKeepsTheRooms()
    {
        int withWindows = 0;
        for (ulong seed = 1; seed <= 30; seed++)
        {
            MissionGraph g = GraphGenerator.Generate(seed, GraphPreset.Medium);
            DungeonLayout none = LayoutGenerator.Generate(seed, g, 0, 0).Layout;
            DungeonLayout all = LayoutGenerator.Generate(seed, g, 0, 1).Layout;
            Assert.That(none.Doors.Count(d => d.Kind == EdgeKind.Window), Is.Zero, $"seed {seed}");
            withWindows += all.Doors.Count(d => d.Kind == EdgeKind.Window);
            Assert.That(
                all.Rooms.Select(r => (r.Id, string.Join(";", r.Cells))),
                Is.EqualTo(none.Rooms.Select(r => (r.Id, string.Join(";", r.Cells)))),
                $"seed {seed}");
            Assert.That(all.Doors.Where(d => d.Kind != EdgeKind.Window), Is.EqualTo(none.Doors), $"seed {seed}: windows must not change the other openings");
        }

        Assert.That(withWindows, Is.GreaterThan(0), "chance 1 placed no window in 30 seeds: the parameter would be ignored unnoticed");
    }

    /// <summary>Large seed 558 fails all 30 attempts of its first layout seed; the next layout seed lays it out.</summary>
    [Test]
    public void FailedLayoutSeed_RetriesWithTheNext()
    {
        LayoutResult r = LayoutGenerator.Generate(558, GraphGenerator.Generate(558, GraphPreset.Large));
        Assert.That(r.Success, Is.True, r.FailReason);
        Assert.That(r.Attempts, Is.GreaterThan(LayoutGenerator.MaxAttempts), "558 should need a second layout seed");
    }

    /// <summary>
    /// Round 0 of the layout retry is the historical stream: rooms and doors of generated layouts stay byte-stable
    /// (arches read as the doors they replace, windows left out: both are drawn after placement). Regenerate deliberately.
    /// </summary>
    [Test]
    public void GeneratedLayouts_Round0_MatchTheGolden()
    {
        var text = new System.Text.StringBuilder();
        foreach (GraphPreset preset in new[] { GraphPreset.Small, GraphPreset.Medium })
        {
            for (ulong seed = 1; seed <= 5; seed++)
            {
                DungeonLayout l = LayoutGenerator.Generate(seed, GraphGenerator.Generate(seed, preset), 0, 0).Layout;
                foreach (Room r in l.Rooms)
                {
                    text.Append($"R{r.Id}:{r.Role}:{r.Level}:{string.Join(",", r.Cells)}|");
                }

                foreach (Door d in l.Doors)
                {
                    EdgeKind k = d.Kind == EdgeKind.Arch ? EdgeKind.Door : d.Kind;
                    text.Append($"D{d.RoomA}-{d.RoomB}:{d.Level}:{d.I},{d.J}:{d.Side}:{k}:{d.LockId}|");
                }
            }
        }

        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(text.ToString());
        string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        Assert.That(sha, Is.EqualTo(LayoutGolden), "layout streams changed: regenerate only for an intended layout change");
    }

    private const string LayoutGolden = "5A6DF3869BC747054D32F56CA3787C0F2F8EE7193649A034DEFF557D1ABDBD2C"; // 0.4.0: stair landings

    /// <summary>The AABB check catches an edge piece rotated a quarter turn (its box then runs across its edge).</summary>
    [Test]
    public void AabbAxis_FlagsAQuarterTurnedEdgePiece()
    {
        DungeonLayout layout = FixedLayouts.ThreeRooms();
        TilePlacement p = new TilePlacer(new PlaceholderTileSource(), "keep", 42).Place(Rasterizer.Rasterize(layout), layout);
        Assert.That(AabbCheck.Run(p), Is.Empty, "baseline");
        int k = p.Pieces.FindIndex(x => x.Slot == PieceSlot.EdgeX && p.Assets.Entries[x.Asset].Id == "ph.wall");
        Assert.That(k, Is.GreaterThanOrEqualTo(0));
        var pieces = new List<PlacedPiece>(p.Pieces);
        pieces[k] = pieces[k] with { Rot = (byte)((pieces[k].Rot + 1) & 3) };
        var turned = new TilePlacement { Assets = p.Assets, Pieces = pieces, Gaps = [] };
        Assert.That(AabbCheck.Run(turned).Select(i => i.Code), Has.Member("aabb-axis"));
    }

    /// <summary>
    /// S2 cross-check metric: the collider raster (placeholder colliders = their boxes) and the layout raster agree on all
    /// but a sliver of walk cells (≤ 1 %), and door records carry their openable colliders (gate bar, secret wall).
    /// </summary>
    [Test]
    public void ColliderRaster_AgreesWithTheLayoutRaster_DoorLayerKeyedToRecords()
    {
        for (ulong seed = 1; seed <= 20; seed++)
        {
            GenerationResult r = DungeonGenerator.Generate(seed, new DungeonParams { Preset = "medium" }, new PlaceholderTileSource());
            Assert.That(r.WalkDisagreement, Is.LessThanOrEqualTo(0.01), $"seed {seed}");
            foreach (Bundle.DoorInfo d in r.Manifest.Doors)
            {
                bool openable = d.Kind is "gate" or "secret";
                Assert.That(d.Colliders.Length > 0, Is.EqualTo(openable), $"seed {seed}: {d.Kind} door {d.RoomA}→{d.RoomB}");
            }
        }
    }

    /// <summary>
    /// A stair's foot never touches a door or gate: on the lower level the edge at the ramp's foot is internal (no piece,
    /// the landing belongs to the stair room), so no lintel hangs over the first tread.
    /// </summary>
    [Test]
    public void StairFoot_OpensOntoALanding_NeverADoor()
    {
        int stairs = 0;
        for (ulong seed = 1; seed <= 100; seed++)
        {
            DungeonLayout layout = LayoutGenerator.Generate(seed, GraphGenerator.Generate(seed, GraphPreset.Large)).Layout;
            LevelGrid[] grids = Rasterizer.Rasterize(layout);
            foreach (StairLink s in layout.Stairs)
            {
                stairs++;
                LevelGrid lower = grids[s.LevelTop + 1];
                Dir foot = Dirs.Opposite(s.Rise);
                Assert.That(lower.EdgeAt(LevelGrid.EdgeOfCell(s.I, s.J, foot)), Is.EqualTo(EdgeKind.None), $"seed {seed}: stair {s.Id} foot edge");
                (int di, int dj) = Dirs.Step(foot);
                Assert.That(lower.RoomAt(s.I + di, s.J + dj), Is.EqualTo(s.BottomRoom), $"seed {seed}: stair {s.Id} landing");
                Assert.That(lower.CellKindAt(s.I + di, s.J + dj), Is.EqualTo(CellKind.Floor), $"seed {seed}: landing is floor");
            }
        }

        Assert.That(stairs, Is.GreaterThan(0));
    }

    private static bool Reaches(DungeonLayout layout, int roomId)
    {
        WalkLevel w = WalkGridBuilder.Build(Rasterizer.Rasterize(layout), [], 0.05).Levels[0];
        var seen = new bool[w.Flags.Length];
        var queue = new Queue<int>();
        (int si, int sj) = layout.Rooms.First(r => r.Role == RoomRole.Entrance).Cells[0];
        int start = (sj * R + R / 2) * w.Width + si * R + R / 2;
        queue.Enqueue(start);
        seen[start] = true;
        while (queue.Count > 0)
        {
            int k = queue.Dequeue();
            int x = k % w.Width;
            int z = k / w.Width;
            foreach ((int dx, int dz) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
            {
                int nx = x + dx;
                int nz = z + dz;
                int n = nz * w.Width + nx;
                if (nx >= 0 && nz >= 0 && nx < w.Width && nz < w.Depth && !seen[n] && w.Flags[n].HasFlag(WalkFlags.Walkable))
                {
                    seen[n] = true;
                    queue.Enqueue(n);
                }
            }
        }

        Room room = layout.Rooms.First(r => r.Id == roomId);
        (int i, int j) = room.Cells[room.Cells.Count / 2];
        return seen[(j * R + R / 2) * w.Width + i * R + R / 2];
    }
}
