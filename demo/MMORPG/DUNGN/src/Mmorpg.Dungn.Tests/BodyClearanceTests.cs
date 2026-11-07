using Mmorpg.Dungn.Graph;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Walk;
using NUnit.Framework;

namespace Mmorpg.Dungn.Tests;

/// <summary>
/// Body clearance (MOTOR cross-check, 2026-11-07): a walk cell is walkable only if a body centre (disc r 0.35 m in free
/// cells) can stand inside it; sealed nooks under 4 m² drop; gated stairs get a landing before their top.
/// </summary>
[TestFixture]
public class BodyClearanceTests
{
    /// <summary>Two 3 m rooms joined by a passage <paramref name="gap"/> walk cells wide (0.5 m each), 2 cells long.</summary>
    private static WalkGrid TwoRooms(int gap)
    {
        var w = new WalkLevel(0, 0, 0, 16, 8);
        for (int z = 1; z < 7; z++)
        {
            for (int x = 1; x < 15; x++)
            {
                bool passage = x is 7 or 8;
                if (!passage || (z >= 3 && z < 3 + gap))
                {
                    w.Flags[z * w.Width + x] = WalkFlags.Walkable;
                }
            }
        }

        return new WalkGrid { Levels = [w], Links = [] };
    }

    [TestCase(1, false, TestName = "Passage_HalfMetre_Closes")]
    [TestCase(2, true, TestName = "Passage_OneMetre_StaysOpen")]
    public void Passage(int gap, bool open)
    {
        WalkLevel w = BodyClearance.Apply(TwoRooms(gap)).Levels[0];
        Assert.That((w.Flags[3 * w.Width + 7] & WalkFlags.Walkable) != 0, Is.EqualTo(open));
        // The rooms themselves stay walkable, wall rows included (a body centre stands 0.35 m from the wall, inside them).
        Assert.That((w.Flags[1 * w.Width + 1] & WalkFlags.Walkable) != 0, Is.True);
        Assert.That((w.Flags[6 * w.Width + 14] & WalkFlags.Walkable) != 0, Is.True);
    }

    [Test]
    public void CornerPinch_IsNotAPassage()
    {
        // Two blocked cells meeting corner to corner across a free column (MOTOR seed 5077: table + trunk corners 0.6 m
        // apart): the free cells either side each hold a body, but no body centre fits on their shared edge.
        var w = new WalkLevel(0, 0, 0, 10, 10);
        for (int k = 0; k < w.Flags.Length; k++)
        {
            w.Flags[k] = WalkFlags.Walkable;
        }

        w.Flags[5 * w.Width + 3] = WalkFlags.None; // the table, west of the column, south side
        w.Flags[4 * w.Width + 5] = WalkFlags.None; // the trunk, east of the column, north side
        Assert.That(BodyClearance.Passable(w.Flags, null, w.Width, w.Depth, 4, 4, 0, 1), Is.False);
        Assert.That(BodyClearance.Passable(w.Flags, null, w.Width, w.Depth, 7, 4, 0, 1), Is.True);

        // walk.bin keeps no false link: every remaining 4-adjacency is passable.
        WalkLevel o = BodyClearance.Apply(new WalkGrid { Levels = [w], Links = [] }).Levels[0];
        bool On(int x, int z) => (o.Flags[z * o.Width + x] & WalkFlags.Walkable) != 0;
        Assert.That(On(4, 4) && On(4, 5), Is.False);
    }

    [Test]
    public void Sliver_BesideAWall_Drops()
    {
        // A 1-cell stub off a room: no body centre fits in it.
        var w = new WalkLevel(0, 0, 0, 10, 10);
        for (int z = 1; z < 7; z++)
        {
            for (int x = 1; x < 7; x++)
            {
                w.Flags[z * w.Width + x] = WalkFlags.Walkable;
            }
        }

        w.Flags[3 * w.Width + 7] = WalkFlags.Walkable;
        WalkLevel o = BodyClearance.Apply(new WalkGrid { Levels = [w], Links = [] }).Levels[0];
        Assert.That(o.Flags[3 * o.Width + 7] & WalkFlags.Walkable, Is.EqualTo(WalkFlags.None));
    }

    [Test]
    public void SealedNook_Drops_ButADoorCellKeepsIt()
    {
        var w = new WalkLevel(0, 0, 0, 10, 10);
        for (int z = 2; z < 5; z++)
        {
            for (int x = 2; x < 4; x++)
            {
                w.Flags[z * w.Width + x] = WalkFlags.Walkable; // 1 × 1.5 m: a body fits, nothing joins it
            }
        }

        WalkLevel o = BodyClearance.Apply(new WalkGrid { Levels = [w], Links = [] }).Levels[0];
        Assert.That(o.Flags.Count(f => (f & WalkFlags.Walkable) != 0), Is.Zero);

        var d = new WalkLevel(0, 0, 0, 10, 10);
        for (int z = 2; z < 5; z++)
        {
            for (int x = 2; x < 4; x++)
            {
                d.Flags[z * d.Width + x] = WalkFlags.Walkable;
            }
        }

        d.Flags[2 * d.Width + 2] |= WalkFlags.Door;
        WalkLevel od = BodyClearance.Apply(new WalkGrid { Levels = [d], Links = [] }).Levels[0];
        Assert.That(od.Flags.Count(f => (f & WalkFlags.Walkable) != 0), Is.EqualTo(6));
    }

    [Test]
    public void GatedStair_NeverOpensStraightOntoTheStairTop()
    {
        int gated = 0;
        for (ulong seed = 1; seed <= 200; seed++)
        {
            MissionGraph graph = GraphGenerator.Generate(seed, GraphPreset.Large);
            LayoutResult laid = LayoutGenerator.Generate(seed, graph);
            if (!laid.Success)
            {
                continue;
            }

            DungeonLayout layout = laid.Layout;
            var tops = new HashSet<int>(layout.Stairs.Select(s => s.TopRoom));
            foreach (Door d in layout.Doors)
            {
                if (tops.Contains(d.RoomA) || tops.Contains(d.RoomB))
                {
                    Assert.That(d.Kind, Is.Not.EqualTo(EdgeKind.Gate), $"seed {seed}: gate {d.RoomA}→{d.RoomB} at a stair top");
                }
                else
                {
                    gated += d.Kind == EdgeKind.Gate ? 1 : 0;
                }
            }
        }

        Assert.That(gated, Is.GreaterThan(0));
    }
}
