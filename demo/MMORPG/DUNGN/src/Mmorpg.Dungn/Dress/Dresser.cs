using Mmorpg.Dungn.Bundle;
using Mmorpg.Dungn.Core;
using Mmorpg.Dungn.Grid;
using Mmorpg.Dungn.Layout;
using Mmorpg.Dungn.Tiles;
using Mmorpg.Dungn.Walk;

namespace Mmorpg.Dungn.Dress;

[Flags]
public enum FreeFlags : byte
{
    None = 0,
    Loot = 1,

    /// <summary>Wall-mounted: does not block the walk grid.</summary>
    Mount = 2,

    /// <summary>On top of another piece (tableware on a table): does not block the walk grid, inside its support's footprint.</summary>
    OnTop = 4,

    /// <summary>Pieces that stand on nothing of their own (no footprint on the floor).</summary>
    Raised = Mount | OnTop,
}

public sealed record LightPoint(double X, double Y, double Z, double Radius, int Colour, int Level);

public sealed class DressResult
{
    public required List<FreePiece> Pieces { get; init; }

    public required List<LightPoint> Lights { get; init; }

    /// <summary>Per level, walk cells no prop may cover: door openings and 2 m in front of them on both sides.</summary>
    public required bool[][] Reserved { get; init; }
}

/// <summary>
/// Dressing (README §3.5), all draws from the Dress stage stream keyed per room:
/// <list type="bullet">
/// <item>Recipe items per role and theme: wall items back against a wall-class edge, front into the room, inside the
/// first walk row past the wall strip; centre items with a 0.5 m clearance ring.</item>
/// <item>Never in a door's reserved zone (opening + 2 m inwards), never on a non-walkable cell, never on another
/// prop. After each item, a flood inside the room must still join all its door openings, else the item is undone.</item>
/// <item>Wall lights (torches) and banners on wall-class edges; they do not block the walk grid.</item>
/// </list>
/// Free-piece positions are metres relative to the bundle origin; y = −level · level_m + floor walk height.
/// </summary>
public static class Dresser
{
    public const int R = WalkGrid.Resolution;
    public const double WalkM = 0.5;
    private const double LevelM = 4.0;
    private const double CellM = 4.0;

    /// <summary>A light shaft's reach (it lights the room below the broken ceiling).</summary>
    public const double ShaftRadiusM = 9;

    /// <summary>
    /// A wall mount's light is emitted this far in front of its flame: the manifest's light is the room's lighting centre,
    /// not the flame. A 1/d² light 0.3 m from the stone blows the wall out to white around every torch (DUNGN V1).
    /// </summary>
    public const double MountLightStandoffM = 0.6;

    public static DressResult Dress(
        ulong seed,
        string theme,
        DungeonLayout layout,
        IReadOnlyList<LevelGrid> grids,
        WalkGrid walk,
        ITileSource tiles,
        AssetTable assets,
        double floorM,
        IReadOnlyList<(int Level, int I, int J)> brokenCeilings = null)
    {
        var brokenAt = new HashSet<(int, int, int)>(brokenCeilings ?? []);
        var pieces = new List<FreePiece>();
        var lights = new List<LightPoint>();
        var reserved = new bool[grids.Count][];
        var used = new bool[grids.Count][];
        for (int k = 0; k < grids.Count; k++)
        {
            reserved[k] = new bool[walk.Levels[k].Flags.Length];
            used[k] = new bool[walk.Levels[k].Flags.Length];
        }

        foreach (Door d in layout.Doors)
        {
            foreach ((int x, int z) in DoorZone(d))
            {
                reserved[d.Level][z * walk.Levels[d.Level].Width + x] = true;
            }
        }

        var holes = new HashSet<int>(layout.Stairs.SelectMany(s => new[] { s.TopRoom, s.BottomRoom }));
        foreach (Room room in layout.Rooms)
        {
            if (holes.Contains(room.Id))
            {
                continue;
            }

            var rng = new Rng(Hash.Of(seed, (ulong)room.Id), Stage.Dress);
            var ctx = new RoomCtx(room, grids[room.Level], walk.Levels[room.Level], reserved[room.Level], used[room.Level], layout, floorM);
            // First, under a broken ceiling: rubble on the floor (if it fits), and the void above dressed as a light shaft (a pale
            // daylight emitter 1.5 m above the hole, colour 2) or left a dark cap (nothing: the void reads black), half and half.
            foreach ((int ci, int cj) in room.Cells.Where(c => brokenAt.Contains((room.Level, c.I, c.J))))
            {
                TileChoice rubble = tiles.Query(new TileQuery(SlotKind.Free, EdgeKind.None, theme, room.Role, "rubble")).FirstOrDefault();
                // Pushed into a corner of the cell (the four tried from a hashed start), so part of the shaft's pool lands on bare
                // floor; centred only if no corner fits.
                FreePiece? rp = null;
                ulong corner = Hash.Of(seed, (ulong)Stage.Dress, 0x9B1E, (ulong)(uint)ci, (ulong)(uint)cj);
                for (int k = 0; k < 4 && rubble != null && rp == null; k++)
                {
                    int q = (int)((corner + (ulong)k) & 3);
                    rp = ctx.TryAtCell(rubble, assets, ci, cj, (q & 1) * 2 - 1, (q >> 1) * 2 - 1);
                }

                rp ??= rubble != null ? ctx.TryAtCell(rubble, assets, ci, cj) : null;
                if (rp is { } placed)
                {
                    pieces.Add(placed with { Room = checked((ushort)room.Id) });
                }

                if ((Hash.Of(seed, (ulong)Stage.Dress, 0x5AF7, (ulong)room.Id) & 1) == 0)
                {
                    lights.Add(new LightPoint((ci + 0.5) * CellM, -room.Level * LevelM + LevelM + 1.5, (cj + 0.5) * CellM, ShaftRadiusM, 2, room.Level));
                }
            }

            foreach (RecipeItem item in Recipes.For(theme, room.Role))
            {
                IReadOnlyList<TileChoice> found = tiles.Query(new TileQuery(SlotKind.Free, EdgeKind.None, theme, room.Role, item.Class));
                if (found.Count == 0)
                {
                    continue;
                }

                // Count scales with the room (a 3×3 room is the recipe's size; up to ×3 for halls); loot and pillars never scale. Each piece
                // picks its own variant, so a room of barrels is not one barrel repeated.
                int n = item.Min + rng.NextInt(item.Max - item.Min + 1);
                if (!item.Loot && item.Class != "pillar")
                {
                    n = (int)Math.Round(n * Math.Clamp(room.Cells.Count / 9.0, 1.0, 3.0));
                }

                for (int k = 0; k < n; k++)
                {
                    TileChoice c = found[rng.NextInt(found.Count)];
                    FreePiece? p = item.Place == Placement.Wall ? ctx.TryWall(ref rng, c, assets) : ctx.TryCentre(ref rng, c, assets);
                    if (p is { } fp)
                    {
                        pieces.Add(fp with { Flags = (byte)(item.Loot ? FreeFlags.Loot : FreeFlags.None), Room = checked((ushort)room.Id) });
                        if (item.Class is "table" or "table_long")
                        {
                            ctx.Tabletop(ref rng, fp, c, theme, room, tiles, assets, pieces);
                        }
                        if (c.Geometry.LightRadiusM > 0)
                        {
                            // Light offset in the piece frame, rotated with the piece (x' = x·cos + z·sin, z' = −x·sin + z·cos).
                            (double lc, double ls) = CosSin(fp.Rot);
                            double lx = c.Geometry.LightX * lc + c.Geometry.LightZ * ls;
                            double lz = -c.Geometry.LightX * ls + c.Geometry.LightZ * lc;
                            lights.Add(new LightPoint(fp.X + lx, fp.Y + c.Geometry.LightY, fp.Z + lz, c.Geometry.LightRadiusM, 1, room.Level));
                        }
                    }
                }
            }

            ctx.Mounts(ref rng, seed, theme, tiles, assets, pieces, lights);
        }

        return new DressResult { Pieces = pieces, Lights = lights, Reserved = reserved };
    }

    /// <summary>Walk cells of a door's opening and the 2 m in front of it (past the 0.5 m wall strip), on both sides.</summary>
    public static IEnumerable<(int X, int Z)> DoorZone(Door d)
    {
        (int di, int dj) = Dirs.Step(d.Side);
        foreach ((int ci, int cj, Dir side) in new[] { (d.I, d.J, d.Side), (d.I + di, d.J + dj, Dirs.Opposite(d.Side)) })
        {
            for (int depth = 0; depth < 5; depth++)
            {
                for (int t = 2; t < R - 2; t++)
                {
                    (int sx, int sz) = side switch
                    {
                        Dir.N => (t, depth),
                        Dir.S => (t, R - 1 - depth),
                        Dir.W => (depth, t),
                        _ => (R - 1 - depth, t),
                    };
                    yield return (ci * R + sx, cj * R + sz);
                }
            }
        }
    }

    /// <summary>
    /// Walk-cell rectangle reserved for a free piece (inverse of <see cref="RoomCtx"/>'s placement): the piece's rotated
    /// bounds are centred in the rectangle, so a pivot off the bounds centre (an asset with its origin at its back) still
    /// lands where it was reserved.
    /// </summary>
    public static (int X0, int Z0, int W, int D) Footprint(FreePiece p, TileGeometry g)
    {
        (int fw, int fd) = Size(g, p.Rot);
        (double cx, double cz) = RotatedCentre(g, p.Rot);
        int x0 = (int)Math.Round((p.X + cx) / WalkM - fw / 2.0);
        int z0 = (int)Math.Round((p.Z + cz) / WalkM - fd / 2.0);
        return (x0, z0, fw, fd);
    }

    /// <summary>Centre of the bounds after rot·90° about +Y, relative to the pivot.</summary>
    public static (double X, double Z) RotatedCentre(TileGeometry g, int rot)
    {
        double mx = (g.Bounds.MinX + g.Bounds.MaxX) / 2;
        double mz = (g.Bounds.MinZ + g.Bounds.MaxZ) / 2;
        (double c, double s) = CosSin(rot);
        return (mx * c + mz * s, -mx * s + mz * c);
    }

    private static (double C, double S) CosSin(int rot) => (rot & 3) switch
    {
        0 => (1, 0),
        1 => (0, 1),
        2 => (-1, 0),
        _ => (0, -1),
    };

    /// <summary>Footprint in walk cells along X and Z after <paramref name="rot"/> quarter turns.</summary>
    public static (int W, int D) Size(TileGeometry g, int rot)
    {
        int w = (int)Math.Ceiling((g.Bounds.MaxX - g.Bounds.MinX) / WalkM - 1e-9);
        int d = (int)Math.Ceiling((g.Bounds.MaxZ - g.Bounds.MinZ) / WalkM - 1e-9);
        return (rot & 1) == 0 ? (w, d) : (d, w);
    }

    private sealed class RoomCtx
    {
        private readonly Room _room;
        private readonly LevelGrid _g;
        private readonly WalkLevel _w;
        private readonly bool[] _reserved;
        private readonly bool[] _used;
        private readonly List<(int X, int Z)> _doorCells = [];
        private readonly double _y;

        // Room-local walk-cell box: membership and flood stamps in flat arrays (no per-cell hashing).
        private readonly int _bx0;
        private readonly int _bz0;
        private readonly int _bw;
        private readonly int _bd;
        private readonly bool[] _in;
        private readonly int[] _seen;
        private readonly Queue<(int X, int Z)> _queue = new();
        private readonly List<((int I, int J) Cell, Dir Side)> _wallSides = [];
        private int _stamp;

        public RoomCtx(Room room, LevelGrid g, WalkLevel w, bool[] reserved, bool[] used, DungeonLayout layout, double floorM)
        {
            _room = room;
            _g = g;
            _w = w;
            _reserved = reserved;
            _used = used;
            _y = -room.Level * LevelM + floorM;
            _bx0 = room.Cells.Min(c => c.I) * R;
            _bz0 = room.Cells.Min(c => c.J) * R;
            _bw = (room.Cells.Max(c => c.I) + 1) * R - _bx0;
            _bd = (room.Cells.Max(c => c.J) + 1) * R - _bz0;
            _in = new bool[_bw * _bd];
            _seen = new int[_bw * _bd];
            foreach ((int i, int j) in room.Cells)
            {
                // No free props on a chamfered cell, a pit cell, or around a pit (its ring, landing included: every cell with a pit
                // cell among its 8 neighbours; an open stair top is always next to one).
                bool ring = false;
                for (int dj = -1; dj <= 1; dj++)
                {
                    for (int di = -1; di <= 1; di++)
                    {
                        ring |= g.CellKindAt(i + di, j + dj) == CellKind.Pit;
                    }
                }

                for (int sz = 0; sz < R && g.ChamferAt(i, j) == 0 && !ring; sz++)
                {
                    for (int sx = 0; sx < R; sx++)
                    {
                        _in[(j * R + sz - _bz0) * _bw + i * R + sx - _bx0] = true;
                    }
                }

                foreach (Dir d in Dirs.All)
                {
                    if (g.EdgeAt(LevelGrid.EdgeOfCell(i, j, d)) == EdgeKind.Wall)
                    {
                        _wallSides.Add(((i, j), d));
                    }
                }
            }

            foreach (Door d in layout.Doors)
            {
                if (d.Level != room.Level || (d.RoomA != room.Id && d.RoomB != room.Id))
                {
                    continue;
                }

                // The opening strip on this room's side of the door edge.
                (int di, int dj) = Dirs.Step(d.Side);
                (int ci, int cj, Dir side) = g.RoomAt(d.I, d.J) == room.Id ? (d.I, d.J, d.Side) : (d.I + di, d.J + dj, Dirs.Opposite(d.Side));
                if (g.RoomAt(ci, cj) != room.Id)
                {
                    continue;
                }

                for (int t = 2; t < R - 2; t++)
                {
                    (int sx, int sz) = side switch { Dir.N => (t, 0), Dir.S => (t, R - 1), Dir.W => (0, t), _ => (R - 1, t) };
                    _doorCells.Add((ci * R + sx, cj * R + sz));
                }
            }
        }

        public FreePiece? TryWall(ref Rng rng, TileChoice c, AssetTable assets)
        {
            List<((int I, int J) Cell, Dir Side)> sides = _wallSides;

            for (int t = 0; t < 24 && sides.Count > 0; t++)
            {
                ((int i, int j), Dir side) = sides[rng.NextInt(sides.Count)];
                Dir front = Dirs.Opposite(side);
                int rot = ((int)front - (int)Dir.S) & 3; // front (+Z) into the room
                (int fw, int fd) = Size(c.Geometry, rot);
                int along = side is Dir.N or Dir.S ? fw : fd;
                if (along > R - 2)
                {
                    continue;
                }

                int t0 = 1 + rng.NextInt(R - 1 - along); // along the wall, away from the corners' strips
                (int x0, int z0) = side switch
                {
                    Dir.N => (i * R + t0, j * R + 1),
                    Dir.S => (i * R + t0, j * R + R - 1 - fd),
                    Dir.W => (i * R + 1, j * R + t0),
                    _ => (i * R + R - 1 - fw, j * R + t0),
                };
                if (TryCommit(x0, z0, fw, fd))
                {
                    return Piece(c, assets, rot, x0, z0, fw, fd);
                }
            }

            return null;
        }

        /// <summary>A piece centred in cell (i, j), rotation 0, if its footprint is free (rubble under a broken ceiling).</summary>
        /// <summary>1–3 tableware pieces on a table's top (flag OnTop: no floor footprint), inside its rotated bounds.</summary>
        public void Tabletop(ref Rng rng, FreePiece table, TileChoice t, string theme, Room room, ITileSource tiles, AssetTable assets, List<FreePiece> pieces)
        {
            IReadOnlyList<TileChoice> ware = tiles.Query(new TileQuery(SlotKind.Free, EdgeKind.None, theme, room.Role, "tableware"));
            if (ware.Count == 0)
            {
                return;
            }

            Aabb b = t.Geometry.Bounds;
            (double cr, double sr) = CosSin(table.Rot);
            int n = 1 + rng.NextInt(3);
            for (int k = 0; k < n; k++)
            {
                TileChoice w = ware[rng.NextInt(ware.Count)];
                Aabb wb = w.Geometry.Bounds;
                double half = Math.Max(wb.MaxX - wb.MinX, wb.MaxZ - wb.MinZ) / 2;
                double hx = Math.Max(0, (b.MaxX - b.MinX) / 2 - half - 0.1);
                double hz = Math.Max(0, (b.MaxZ - b.MinZ) / 2 - half - 0.1);
                // A point on the top in the table frame, rotated with the table (x' = x·cos + z·sin, z' = −x·sin + z·cos).
                double lx = (b.MinX + b.MaxX) / 2 + (rng.NextInt(1001) / 500.0 - 1) * hx;
                double lz = (b.MinZ + b.MaxZ) / 2 + (rng.NextInt(1001) / 500.0 - 1) * hz;
                double x = table.X + lx * cr + lz * sr;
                double z = table.Z - lx * sr + lz * cr;
                pieces.Add(new FreePiece(assets.Intern(w), (byte)FreeFlags.OnTop, (byte)rng.NextInt(4), (float)x, (float)(table.Y + b.MaxY), (float)z,
                    checked((ushort)room.Id)));
            }
        }

        /// <summary>The piece in cell (i, j): centred, or against the cell's −/+ side on each axis (cornerX / cornerZ = −1 / +1; 0 = centred).</summary>
        public FreePiece? TryAtCell(TileChoice c, AssetTable assets, int i, int j, int cornerX = 0, int cornerZ = 0)
        {
            (int fw, int fd) = Size(c.Geometry, 0);
            int x0 = i * R + (cornerX < 0 ? 0 : cornerX > 0 ? R - fw : (R - fw) / 2);
            int z0 = j * R + (cornerZ < 0 ? 0 : cornerZ > 0 ? R - fd : (R - fd) / 2);
            return TryCommit(x0, z0, fw, fd) ? Piece(c, assets, 0, x0, z0, fw, fd) : null;
        }

        public FreePiece? TryCentre(ref Rng rng, TileChoice c, AssetTable assets)
        {
            for (int t = 0; t < 40; t++)
            {
                (int ci, int cj) = _room.Cells[rng.NextInt(_room.Cells.Count)];
                int rot = rng.NextInt(2);
                (int fw, int fd) = Size(c.Geometry, rot);
                int x0 = ci * R + rng.NextInt(R);
                int z0 = cj * R + rng.NextInt(R);
                if (Free(x0 - 1, z0 - 1, fw + 2, fd + 2) && TryCommit(x0, z0, fw, fd))
                {
                    return Piece(c, assets, rot, x0, z0, fw, fd);
                }
            }

            return null;
        }

        public void Mounts(ref Rng rng, ulong seed, string theme, ITileSource tiles, AssetTable assets, List<FreePiece> pieces, List<LightPoint> lights)
        {
            TileChoice torch = tiles.Query(new TileQuery(SlotKind.WallMount, EdgeKind.None, theme, _room.Role, "torch")).FirstOrDefault();
            TileChoice banner = tiles.Query(new TileQuery(SlotKind.WallMount, EdgeKind.None, theme, _room.Role, rng.NextInt(2) == 0 ? "banner" : "shield")).FirstOrDefault();
            int banners = Recipes.HasBanners(_room.Role) ? 1 + rng.NextInt(2) : 0;
            // Torch coverage: a hashed edge takes a torch unless one already burns within TorchMinGapM; any wall edge with no
            // torch within TorchCoverM takes one (long walls never go dark between hashed picks).
            var torches = new List<(double X, double Z)>();
            bool Near(double x, double z, double r) => torches.Exists(t => (t.X - x) * (t.X - x) + (t.Z - z) * (t.Z - z) < r * r);
            foreach ((int i, int j) in _room.Cells)
            {
                foreach (Dir side in Dirs.All)
                {
                    if (_g.EdgeAt(LevelGrid.EdgeOfCell(i, j, side)) != EdgeKind.Wall)
                    {
                        continue;
                    }

                    ulong h = Hash.Of(seed, (ulong)Stage.Dress, (ulong)(uint)_room.Level, (ulong)(uint)(i * 4 + (int)side), (ulong)(uint)j);
                    TileChoice c = null;
                    (int ex, int ez) = Dirs.Step(side);
                    double mx = (i + 0.5) * 4 + ex * 2, mz = (j + 0.5) * 4 + ez * 2;
                    if (torch != null && ((h % Recipes.TorchEvery == 0 && !Near(mx, mz, Recipes.TorchMinGapM)) || !Near(mx, mz, Recipes.TorchCoverM)))
                    {
                        c = torch;
                        torches.Add((mx, mz));
                    }
                    else if (banner != null && banners > 0 && h % 5 == 1)
                    {
                        c = banner;
                        banners--;
                    }

                    if (c == null)
                    {
                        continue;
                    }

                    // Origin at the wall face (the edge line moved 0.5 m into the room) or on the wall's centre line,
                    // as the piece's mount anchor says; front (+Z) into the room.
                    Dir front = Dirs.Opposite(side);
                    int rot = ((int)front - (int)Dir.S) & 3;
                    (int fx, int fz) = Dirs.Step(front);
                    (int sx, int sz) = Dirs.Step(side);
                    double inset = c.Geometry.MountAtWallFace ? 0.5 : 0.0;
                    double cx = (i + 0.5) * 4 + sx * 2 + fx * inset;
                    double cz = (j + 0.5) * 4 + sz * 2 + fz * inset;
                    double cy = _y + c.Geometry.MountHeightM;
                    pieces.Add(new FreePiece(assets.Intern(c), (byte)FreeFlags.Mount, (byte)rot, (float)cx, (float)cy, (float)cz, checked((ushort)_room.Id)));
                    if (c.Geometry.LightRadiusM > 0)
                    {
                        // Light offset is in the piece frame (local +Z = front, local X along the wall), rotated by rot·90°
                        // about +Y with +Z → +X: world = (x·cos + z·sin, −x·sin + z·cos). Local +Z lands on (fx, fz).
                        double cr = (rot & 3) switch { 0 => 1, 2 => -1, _ => 0 };
                        double sr = (rot & 3) switch { 1 => 1, 3 => -1, _ => 0 };
                        double lx = cx + c.Geometry.LightX * cr + c.Geometry.LightZ * sr + fx * MountLightStandoffM;
                        double lz = cz - c.Geometry.LightX * sr + c.Geometry.LightZ * cr + fz * MountLightStandoffM;
                        lights.Add(new LightPoint(lx, cy + c.Geometry.LightY, lz, c.Geometry.LightRadiusM, 0, _room.Level));
                    }
                }
            }
        }

        private FreePiece Piece(TileChoice c, AssetTable assets, int rot, int x0, int z0, int fw, int fd)
        {
            // Centre the rotated bounds in the reserved rectangle (pivot-correct, see Footprint).
            (double cx, double cz) = RotatedCentre(c.Geometry, rot);
            double x = (x0 + fw / 2.0) * WalkM - cx;
            double z = (z0 + fd / 2.0) * WalkM - cz;
            return new FreePiece(assets.Intern(c), 0, (byte)rot, (float)x, (float)_y, (float)z, 0);
        }

        private bool Free(int x0, int z0, int fw, int fd)
        {
            for (int z = z0; z < z0 + fd; z++)
            {
                for (int x = x0; x < x0 + fw; x++)
                {
                    if (x < 0 || z < 0 || x >= _w.Width || z >= _w.Depth)
                    {
                        return false;
                    }

                    int k = z * _w.Width + x;
                    if (_used[k] || _reserved[k] || (_w.Flags[k] & WalkFlags.Walkable) == 0 || !InRoom(x, z))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        /// <summary>Marks the footprint used if it is free and every door opening of the room stays joined; else undoes.</summary>
        private bool TryCommit(int x0, int z0, int fw, int fd)
        {
            if (!Free(x0, z0, fw, fd))
            {
                return false;
            }

            Mark(x0, z0, fw, fd, true);
            if (DoorsJoined())
            {
                return true;
            }

            Mark(x0, z0, fw, fd, false);
            return false;
        }

        private void Mark(int x0, int z0, int fw, int fd, bool v)
        {
            for (int z = z0; z < z0 + fd; z++)
            {
                for (int x = x0; x < x0 + fw; x++)
                {
                    _used[z * _w.Width + x] = v;
                }
            }
        }

        private bool InRoom(int x, int z)
        {
            int lx = x - _bx0;
            int lz = z - _bz0;
            return lx >= 0 && lz >= 0 && lx < _bw && lz < _bd && _in[lz * _bw + lx];
        }

        /// <summary>
        /// From the first door opening, a flood over the room's free cells must reach every door opening AND every free
        /// walkable cell: props never cut off a pocket of floor (a single-door room would otherwise allow one).
        /// </summary>
        private bool DoorsJoined()
        {
            if (_doorCells.Count == 0)
            {
                return true;
            }

            _stamp++;
            int reachedCount = 1;
            Queue<(int X, int Z)> q = _queue;
            q.Clear();
            (int X, int Z) s0 = _doorCells[0];
            _seen[(s0.Z - _bz0) * _bw + s0.X - _bx0] = _stamp;
            q.Enqueue(s0);
            while (q.TryDequeue(out (int X, int Z) c))
            {
                Visit(c.X, c.Z, 1, 0, ref reachedCount);
                Visit(c.X, c.Z, -1, 0, ref reachedCount);
                Visit(c.X, c.Z, 0, 1, ref reachedCount);
                Visit(c.X, c.Z, 0, -1, ref reachedCount);
            }

            foreach ((int X, int Z) c in _doorCells)
            {
                if (_seen[(c.Z - _bz0) * _bw + c.X - _bx0] != _stamp)
                {
                    return false;
                }
            }

            int free = 0;
            for (int lz = 0; lz < _bd; lz++)
            {
                for (int lx = 0; lx < _bw; lx++)
                {
                    int n = (lz + _bz0) * _w.Width + lx + _bx0;
                    if (_in[lz * _bw + lx] && Body(n))
                    {
                        free++;
                    }
                }
            }

            return reachedCount == free;
        }

        private void Visit(int x, int z, int dx, int dz, ref int reachedCount)
        {
            int nx = x + dx, nz = z + dz;
            if (!InRoom(nx, nz))
            {
                return;
            }

            int local = (nz - _bz0) * _bw + nx - _bx0;
            int n = nz * _w.Width + nx;
            // A body passes: the neighbour holds one and the shared edge is not a pinch (two prop corners < 0.7 m apart).
            if (_seen[local] != _stamp && Body(n) && BodyClearance.Passable(_w.Flags, _used, _w.Width, _w.Depth, x, z, dx, dz))
            {
                _seen[local] = _stamp;
                reachedCount++;
                _queue.Enqueue((nx, nz));
            }
        }

        /// <summary>A free cell a body can stand on (BodyClearance with the props placed so far): the flood never squeezes through a sub-body gap.</summary>
        private bool Body(int n) => BodyClearance.Covered(_w.Flags, _used, _w.Width, _w.Depth, n % _w.Width, n / _w.Width);
    }
}
