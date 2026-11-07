using System.Buffers.Binary;
using System.Security.Cryptography;
using Mmorpg.Dungn.Bundle;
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

/// <summary>Tests added by the 2026-11-06 code review: each pins a finding so it cannot come back.</summary>
public class ReviewRegressionTests
{
    private static GenerationResult Gen(ulong seed, string preset) =>
        DungeonGenerator.Generate(seed, new DungeonParams { Preset = preset }, new PlaceholderTileSource());

    // ---- Determinism across platforms -------------------------------------------------------------------------------

    [Test]
    public void ManifestJson_HasNoCarriageReturn()
    {
        // JsonSerializerOptions.NewLine defaults to Environment.NewLine: "\r\n" on Windows made the bundle id differ by OS.
        Assert.That(Gen(42, "fixed3").ManifestBytes, Does.Not.Contain((byte)'\r'));
    }

    [Test]
    public void FixedBundle_MatchesTheGoldenHash()
    {
        // Pinned bytes of a placeholder bundle: any platform- or process-dependent output (newlines, culture, ordering,
        // hashing) changes them. Update deliberately when the generator, the placeholders or the format change.
        GenerationResult r = Gen(42, "fixed3");
        string sha = Convert.ToHexString(SHA256.HashData([.. r.ManifestBytes, .. r.TilesBin, .. r.WalkBin]));
        Assert.That(sha, Is.EqualTo(Golden.Fixed3Seed42), $"bundle {r.Manifest.BundleId}");
    }

    // ---- CoverageCheck: each new mismatch class fires -------------------------------------------------------------------

    private static (LevelGrid[] Grids, TilePlacement P, DungeonLayout Layout) Placed(DungeonLayout layout)
    {
        LevelGrid[] grids = Rasterizer.Rasterize(layout);
        TilePlacement p = new TilePlacer(new PlaceholderTileSource(), "keep", 3).Place(grids, layout);
        Assert.That(CoverageCheck.Run(grids, p, layout.Stairs), Is.Empty, "baseline");
        return (grids, p, layout);
    }

    private static IEnumerable<string> Codes(LevelGrid[] grids, TilePlacement p, List<PlacedPiece> pieces, DungeonLayout layout) =>
        CoverageCheck.Run(grids, new TilePlacement { Assets = p.Assets, Gaps = [], Pieces = pieces }, layout.Stairs).Select(i => i.Code);

    [Test]
    public void Coverage_FloorPieceAtAVertex_IsAMismatch()
    {
        (LevelGrid[] grids, TilePlacement p, DungeonLayout l) = Placed(FixedLayouts.ThreeRooms());
        PlacedPiece floor = p.Pieces.First(x => x.Slot == PieceSlot.Cell);
        Assert.That(Codes(grids, p, [.. p.Pieces, floor with { Slot = PieceSlot.Vertex }], l), Has.Member("connector-mismatch"));
    }

    [Test]
    public void Coverage_PieceOnALevelWithoutGrid_IsReported()
    {
        (LevelGrid[] grids, TilePlacement p, DungeonLayout l) = Placed(FixedLayouts.ThreeRooms());
        Assert.That(Codes(grids, p, [.. p.Pieces, p.Pieces[0] with { Level = 3 }], l), Has.Member("connector-mismatch"));
    }

    [Test]
    public void Coverage_JointNotMatchingItsVertexMask_IsAMismatch_MissingJointIsAGap()
    {
        // 3 × 1 room: its corners are corners. Rotating one corner joint breaks the mask; removing it leaves a gap.
        (LevelGrid[] grids, TilePlacement p, DungeonLayout l) = Placed(new DungeonLayout(5, 3, 1, [new Room(1, RoomRole.Guard, 0, FixedLayouts.Rect(1, 1, 3, 1))], []));
        PlacedPiece joint = p.Pieces.First(x => x.Slot == PieceSlot.Vertex);
        Assert.That(Codes(grids, p, p.Pieces.Select(x => x == joint ? x with { Rot = (byte)((x.Rot + 1) & 3) } : x).ToList(), l), Has.Member("connector-mismatch"));
        Assert.That(Codes(grids, p, p.Pieces.Where(x => x != joint).ToList(), l), Has.Member("gap"));
    }

    [Test]
    public void Coverage_StairCell_NeedsARampRisingTheRightWay()
    {
        MissionGraph g = GraphGenerator.Generate(3, GraphPreset.Large);
        DungeonLayout layout = LayoutGenerator.Generate(3, g).Layout;
        (LevelGrid[] grids, TilePlacement p, DungeonLayout l) = Placed(layout);
        StairLink s = layout.Stairs[0];
        PlacedPiece ramp = p.Pieces.Single(x => x.Slot == PieceSlot.Cell && x.Level == s.LevelTop + 1 && x.I == s.I && x.J == s.J);
        ushort floorAsset = p.Pieces.First(x => x.Slot == PieceSlot.Cell && grids[x.Level].CellKindAt(x.I, x.J) == CellKind.Floor).Asset;
        Assert.That(Codes(grids, p, p.Pieces.Select(x => x == ramp ? x with { Rot = (byte)((x.Rot + 2) & 3) } : x).ToList(), l), Has.Member("connector-mismatch"), "wrong rise");
        Assert.That(Codes(grids, p, p.Pieces.Select(x => x == ramp ? x with { Asset = floorAsset } : x).ToList(), l), Has.Member("connector-mismatch"), "floor on a stair cell");
    }

    // ---- Graph checks: the review's counter-examples ---------------------------------------------------------------------

    private static GraphNode N(int id, RoomRole role, ushort key = 0, int parent = 0) => new(id, role, 0, 0, 1, key, parent);

    private static GraphEdge E(int a, int b, GraphEdgeKind k = GraphEdgeKind.Open, ushort l = 0) => new(a, b, k, l, false);

    private static IEnumerable<string> GraphCodes(MissionGraph g) => GraphChecks.Validate(g).Select(i => i.Code);

    [Test]
    public void ForwardOneWay_IntoARegionWhoseKeyIsBehind_IsASoftlock()
    {
        // 1 → 2 (key 1); 1 →(one-way) 3; 3 –lock 1– 4 exit. Taking 1 → 3 without the key strands the player.
        var g = new MissionGraph(
            [N(1, RoomRole.Entrance), N(2, RoomRole.Guard, 1, 1), N(3, RoomRole.Storage, 0, 1), N(4, RoomRole.Exit, 0, 3)],
            [E(1, 2), E(1, 3, GraphEdgeKind.OneWay), E(3, 4, GraphEdgeKind.Lock, 1)],
            1);
        Assert.That(GraphCodes(g), Has.Member("softlock"));
    }

    [Test]
    public void NonSecretRoom_ReachableOnlyThroughASecretEdge_IsReported()
    {
        var g = new MissionGraph([N(1, RoomRole.Entrance), N(2, RoomRole.Storage, 0, 1), N(3, RoomRole.Exit, 0, 1)], [E(1, 2, GraphEdgeKind.Secret), E(1, 3)], 1);
        Assert.That(GraphCodes(g), Has.Member("secret-only"));
    }

    [Test]
    public void DuplicateKeys_AndMissingGoal_AreReported()
    {
        var dup = new MissionGraph(
            [N(1, RoomRole.Entrance, 1), N(2, RoomRole.Guard, 1, 1), N(3, RoomRole.Exit, 0, 2)],
            [E(1, 2), E(2, 3, GraphEdgeKind.Lock, 1)],
            1);
        Assert.That(GraphCodes(dup), Has.Member("duplicate-key"));
        var noGoal = new MissionGraph([N(1, RoomRole.Entrance), N(2, RoomRole.Storage, 0, 1)], [E(1, 2)], 1);
        Assert.That(GraphCodes(noGoal), Has.Member("no-goal"));
    }

    [Test]
    public void GraphIssues_CarryTheGraphScope()
    {
        var noGoal = new MissionGraph([N(1, RoomRole.Entrance), N(2, RoomRole.Storage, 0, 1)], [E(1, 2)], 1);
        Assert.That(GraphChecks.Validate(noGoal).All(i => i.Scope == "graph"), Is.True);
    }

    // ---- Walk check: new codes fire ---------------------------------------------------------------------------------------

    private sealed record Built(MissionGraph G, DungeonLayout L, LevelGrid[] Grids, WalkGrid Walk);

    private static Built Walked(ulong seed, GraphPreset preset)
    {
        MissionGraph g = GraphGenerator.Generate(seed, preset);
        DungeonLayout l = LayoutGenerator.Generate(seed, g).Layout;
        LevelGrid[] grids = Rasterizer.Rasterize(l);
        WalkGrid w = WalkGridBuilder.Build(grids, l.Stairs, 0.05);
        Assert.That(WalkReachability.Run(g, l, grids, w), Is.Empty, "baseline");
        return new Built(g, l, grids, w);
    }

    [Test]
    public void WalkCheck_ReportsAPocketAndABlockedDoor()
    {
        Built b = Walked(4, GraphPreset.Small);
        const int r = WalkGrid.Resolution;

        // Pocket: wall in the inner 4 × 4 of the exit room's first cell with a ring of blocked cells.
        Room exit = b.L.Rooms.First(x => x.Role == RoomRole.Exit);
        (int i, int j) = exit.Cells[0];
        WalkLevel w = b.Walk.Levels[exit.Level];
        for (int t = 1; t < r - 1; t++)
        {
            foreach ((int x, int z) in new[] { (t, 1), (t, r - 2), (1, t), (r - 2, t) })
            {
                w.Flags[(j * r + z) * w.Width + i * r + x] = WalkFlags.None;
            }
        }

        Assert.That(WalkReachability.Run(b.G, b.L, b.Grids, b.Walk).Select(x => x.Code), Has.Member("walk-pocket"));

        // Blocked door: clear the opening strip of the first door on its own side.
        Built c = Walked(4, GraphPreset.Small);
        Door d = c.L.Doors.Last();
        WalkLevel wd = c.Walk.Levels[d.Level];
        for (int t = 2; t < r - 2; t++)
        {
            (int sx, int sz) = d.Side switch { Dir.N => (t, 0), Dir.S => (t, r - 1), Dir.W => (0, t), _ => (r - 1, t) };
            for (int depth = 0; depth < 3; depth++)
            {
                (int dx, int dz) = d.Side switch { Dir.N => (0, depth), Dir.S => (0, -depth), Dir.W => (depth, 0), _ => (-depth, 0) };
                wd.Flags[(d.J * r + sz + dz) * wd.Width + d.I * r + sx + dx] = WalkFlags.None;
            }
        }

        IEnumerable<string> codes = WalkReachability.Run(c.G, c.L, c.Grids, c.Walk).Select(x => x.Code);
        Assert.That(codes, Has.Some.Matches<string>(x => x is "door-blocked" or "walk-unreachable" or "walk-pocket"));
    }

    [Test]
    public void WalkCheck_RejectsALinkThatDoesNotJoinTheStairsUpperDoorToItsRamp()
    {
        Built b = Walked(3, GraphPreset.Large);
        WalkLink link = b.Walk.Links[0];
        // Shift every upper-level cell one cell sideways: still walkable floor somewhere, but not in front of the door.
        var moved = link.Cells.Select(c => c.Level == link.LevelA ? (c.Level, c.X + WalkGrid.Resolution, c.Z) : c).ToList();
        var walk = new WalkGrid { Levels = b.Walk.Levels, Links = [link with { Cells = moved }, .. b.Walk.Links.Skip(1)] };
        Assert.That(WalkReachability.Run(b.G, b.L, b.Grids, walk).Select(x => x.Code), Has.Member("bad-link"));
    }

    [Test]
    public void WalkCheck_ReportsAMarkerOnABlockedCell()
    {
        GenerationResult r = Gen(5, "medium");
        MarkerInfo spawn = r.Manifest.Markers.First(m => m.Type == "spawn");
        MissionGraph g = GraphGenerator.Generate(5, GraphPreset.Medium);
        DungeonLayout l = LayoutGenerator.Generate(5, g).Layout;
        LevelGrid[] grids = Rasterizer.Rasterize(l);
        WalkGrid w = WalkCodec.Decode(r.WalkBin);
        var moved = r.Manifest.Markers.Select(m => m == spawn ? m with { Position = [0.25, m.Position[1], 0.25] } : m).ToList();
        Assert.That(WalkReachability.Run(g, l, grids, w, moved).Select(x => x.Code), Has.Member("marker-unreachable"));
    }

    // ---- Codecs refuse bad input ------------------------------------------------------------------------------------------

    [Test]
    public void TilesCodec_RefusesBadInput()
    {
        byte[] good = Gen(42, "fixed3").TilesBin;
        byte[] magic = [.. good];
        magic[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => TilesCodec.Decode(magic));

        byte[] flags = [.. good];
        flags[6] = 1;
        Assert.Throws<InvalidDataException>(() => TilesCodec.Decode(flags));

        Assert.Throws<InvalidDataException>(() => TilesCodec.Decode(good.AsSpan(0, good.Length - 1)));

        // Overflowing count: 0x1999999A × 10 wraps to 4 in int arithmetic; a 28-byte file must still be refused.
        byte[] overflow = new byte[28];
        good.AsSpan(0, 24).CopyTo(overflow);
        BinaryPrimitives.WriteUInt32LittleEndian(overflow.AsSpan(12), 0x1999999A);
        BinaryPrimitives.WriteUInt32LittleEndian(overflow.AsSpan(16), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(overflow.AsSpan(20), 28);
        Assert.Throws<InvalidDataException>(() => TilesCodec.Decode(overflow));

        byte[] badSlot = [.. good];
        badSlot[TilesCodec.HeaderBytes + 2] = 9;
        Assert.Throws<InvalidDataException>(() => TilesCodec.Decode(badSlot));
    }

    [Test]
    public void WalkCodec_RefusesTruncatedAndTrailingBytes()
    {
        byte[] good = Gen(42, "fixed3").WalkBin;
        Assert.Throws<InvalidDataException>(() => WalkCodec.Decode(good[..^10]));
        Assert.Throws<InvalidDataException>(() => WalkCodec.Decode([.. good, 0]));
    }

    // ---- Rasteriser refuses doors that break the hull ---------------------------------------------------------------------

    [Test]
    public void Rasterizer_RefusesDoorsOntoVoid_NonOpenings_AndDuplicates()
    {
        DungeonLayout l = FixedLayouts.ThreeRooms();
        Assert.Throws<InvalidOperationException>(() => Rasterizer.Rasterize(new DungeonLayout(l.Width, l.Depth, 1, l.Rooms, [new Door(1, 0, 0, 1, 2, Dir.W, EdgeKind.Door)])));
        Assert.Throws<InvalidOperationException>(() => Rasterizer.Rasterize(new DungeonLayout(l.Width, l.Depth, 1, l.Rooms, [l.Doors[0] with { Kind = EdgeKind.None }])));
        Assert.Throws<InvalidOperationException>(() => Rasterizer.Rasterize(new DungeonLayout(l.Width, l.Depth, 1, l.Rooms, [l.Doors[0], l.Doors[0]])));
    }

    [Test]
    public void Layout_RefusesSparseRoomIds_Graph_RefusesBadParents()
    {
        Assert.Throws<ArgumentException>(() => new DungeonLayout(3, 3, 1, [new Room(2, RoomRole.Guard, 0, [(1, 1)])], []));
        Assert.Throws<ArgumentException>(() => new MissionGraph([N(1, RoomRole.Entrance, 0, 1)], [], 1));
    }

    // ---- Router outputs honour the Door contract --------------------------------------------------------------------------

    [Test]
    public void CorridorRouter_StartAndEnd_FaceThePath()
    {
        var a = new List<(int, int)> { (0, 0) };
        var b = new List<(int, int)> { (6, 0) };
        var blocked = new HashSet<(int, int)> { (3, -2), (3, -1), (3, 0), (3, 1), (3, 2), (0, 0), (6, 0) };
        List<(int I, int J)> path = CorridorRouter.Route(a, b, c => !blocked.Contains(c), out (int I, int J) sc, out Dir ss, out (int I, int J) ec, out Dir es);
        (int di, int dj) = Dirs.Step(ss);
        Assert.That(sc, Is.EqualTo((0, 0)));
        Assert.That((sc.I + di, sc.J + dj), Is.EqualTo(path[0]), "start side faces the first corridor cell");
        (int ei, int ej) = Dirs.Step(es);
        Assert.That(ec, Is.EqualTo((6, 0)));
        Assert.That((ec.I + ei, ec.J + ej), Is.EqualTo(path[^1]), "end side faces the last corridor cell");
    }
}

/// <summary>Golden values; regenerate deliberately (and say why in the commit) when an output-changing edit is intended.</summary>
internal static class Golden
{
    public const string Fixed3Seed42 = "DA9704172A9BC9EEF3BBBA8D295CE61E7E86F7D19B58AC2314BCA52F377538BB"; // generator 0.6.4 (body clearance, gated-stair landing, dressing density/variety, tableware, torch coverage, corner rubble, mount light standoff, chamfered corners, pits, ceilings, obb colliders, wall_secret)
}
