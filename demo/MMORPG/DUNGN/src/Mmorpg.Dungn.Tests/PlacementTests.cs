using Mmorpg.Dungn.Checks;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Raster;
using Mmorpg.Dungn.Tiles;
using NUnit.Framework;

namespace Mmorpg.Dungn.Tests;

public class PlacementTests
{
    private static (LevelGrid[] Grids, TilePlacement P) Place(DungeonLayout layout, ulong seed = 7)
    {
        LevelGrid[] grids = Rasterizer.Rasterize(layout);
        TilePlacement p = new TilePlacer(new PlaceholderTileSource(), "keep", seed).Place(grids, layout);
        return (grids, p);
    }

    private static string IdOf(TilePlacement p, PlacedPiece piece) => p.Assets.Entries[piece.Asset].Id;

    [Test]
    public void ThreeRooms_PlacesWithoutIssuesOrGaps()
    {
        (LevelGrid[] grids, TilePlacement p) = Place(FixedLayouts.ThreeRooms());
        Assert.That(p.Gaps, Is.Empty);
        Assert.That(CoverageCheck.Run(grids, p), Is.Empty);
    }

    [Test]
    public void SingleCellRoom_IsFourCornersAndNothingElse()
    {
        // 1×1 room: every edge is a 1-cell run between two corner joints, so the corners own every half-edge.
        var layout = new DungeonLayout(3, 3, 1, [new Room(1, RoomRole.Guard, 0, [(1, 1)])], []);
        (LevelGrid[] grids, TilePlacement p) = Place(layout);
        string[] walls = p.Pieces.Where(x => x.Slot != PieceSlot.Cell).Select(x => IdOf(p, x)).ToArray();
        Assert.That(walls, Is.EquivalentTo(new[] { "ph.wall_corner", "ph.wall_corner", "ph.wall_corner", "ph.wall_corner" }));
        Assert.That(CoverageCheck.Run(grids, p), Is.Empty);
    }

    [Test]
    public void Corner_RotationMatchesItsVertex()
    {
        // 1×1 room at (1,1): the NW vertex (1,1) has arms E and S; corner covers W|S at rotation 0 ⇒ rotation 1 (S|E).
        var layout = new DungeonLayout(3, 3, 1, [new Room(1, RoomRole.Guard, 0, [(1, 1)])], []);
        (_, TilePlacement p) = Place(layout);
        PlacedPiece nw = p.Pieces.Single(x => x.Slot == PieceSlot.Vertex && x.I == 1 && x.J == 1);
        Assert.That(nw.Rot, Is.EqualTo(1));
        PlacedPiece se = p.Pieces.Single(x => x.Slot == PieceSlot.Vertex && x.I == 2 && x.J == 2);
        Assert.That(se.Rot, Is.EqualTo(3)); // arms W|N
    }

    [Test]
    public void LongWall_NextToCorner_GetsAHalfOnTheFreeHalf()
    {
        // 3×1 room: the north wall is 3 edges; the end edges lose one half to the corner joints, the middle stays full.
        var layout = new DungeonLayout(5, 3, 1, [new Room(1, RoomRole.Corridor, 0, FixedLayouts.Rect(1, 1, 3, 1))], []);
        (LevelGrid[] grids, TilePlacement p) = Place(layout);
        PlacedPiece[] north = p.Pieces.Where(x => x.Slot == PieceSlot.EdgeX && x.J == 1).OrderBy(x => x.I).ToArray();
        Assert.That(north.Select(x => IdOf(p, x)), Is.EqualTo(new[] { "ph.wall_half", "ph.wall", "ph.wall_half" }));
        Assert.That(north[0].Rot, Is.EqualTo(0), "west edge keeps its east (high) half: covers E at rotation 0");
        Assert.That(north[2].Rot, Is.EqualTo(2), "east edge keeps its west (low) half");
        Assert.That(CoverageCheck.Run(grids, p), Is.Empty);
    }

    [Test]
    public void TJunction_GetsTsplit_AndDoorsNeverLoseAHalf()
    {
        // Two 2×2 rooms side by side; the shared wall (z-edges i = 3) has a door in its north cell.
        // Bottom vertex (3,3): arms W, E, N are walls ⇒ T. Top vertex (3,1): the stem is the door, which is not
        // wall-class ⇒ mask W|E = straight ⇒ no joint (README §2.1 rules 1 and 4).
        var rooms = new List<Room>
        {
            new(1, RoomRole.Guard, 0, FixedLayouts.Rect(1, 1, 2, 2)),
            new(2, RoomRole.Storage, 0, FixedLayouts.Rect(3, 1, 2, 2)),
        };
        var layout = new DungeonLayout(6, 4, 1, rooms, [new Door(1, 2, 0, 2, 1, Dir.E, EdgeKind.Door)]);
        (LevelGrid[] grids, TilePlacement p) = Place(layout);
        PlacedPiece t = p.Pieces.Single(x => IdOf(p, x) == "ph.wall_tsplit");
        Assert.That((t.I, t.J), Is.EqualTo((3, 3)));
        Assert.That(p.Pieces.Any(x => x.Slot == PieceSlot.Vertex && x.I == 3 && x.J == 1), Is.False);
        Assert.That(p.Pieces.Count(x => IdOf(p, x) == "ph.wall_doorway"), Is.EqualTo(1));
        Assert.That(p.Gaps, Is.Empty);
        Assert.That(CoverageCheck.Run(grids, p), Is.Empty);
    }

    [Test]
    public void Check_IsNotVacuous_RemovedPieceIsAGap_DuplicateIsAnOverlap()
    {
        (LevelGrid[] grids, TilePlacement p) = Place(FixedLayouts.ThreeRooms());
        PlacedPiece wall = p.Pieces.First(x => x.Slot == PieceSlot.EdgeX);

        var removed = new TilePlacement { Assets = p.Assets, Gaps = [], Pieces = p.Pieces.Where(x => x != wall).ToList() };
        Assert.That(CoverageCheck.Run(grids, removed).Select(x => x.Code), Has.Member("gap"));

        var doubled = new TilePlacement { Assets = p.Assets, Gaps = [], Pieces = [.. p.Pieces, wall] };
        Assert.That(CoverageCheck.Run(grids, doubled).Select(x => x.Code), Has.Member("overlap"));
    }

    [Test]
    public void Check_FlagsAConnectorMismatch_WallPieceOnADoorEdge()
    {
        (LevelGrid[] grids, TilePlacement p) = Place(FixedLayouts.ThreeRooms());
        PlacedPiece door = p.Pieces.Single(x => IdOf(p, x) == "ph.wall_doorway");
        ushort wallAsset = p.Pieces.First(x => IdOf(p, x) == "ph.wall").Asset;
        var swapped = new TilePlacement
        {
            Assets = p.Assets,
            Gaps = [],
            Pieces = p.Pieces.Select(x => x == door ? x with { Asset = wallAsset } : x).ToList(),
        };
        Assert.That(CoverageCheck.Run(grids, swapped).Select(x => x.Code), Has.Member("connector-mismatch"));
    }
}
