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

    public static DressResult Dress(
        ulong seed,
        string theme,
        DungeonLayout layout,
        IReadOnlyList<LevelGrid> grids,
        WalkGrid walk,
        ITileSource tiles,
        AssetTable assets,
        double floorM)
    {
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
            foreach (RecipeItem item in Recipes.For(theme, room.Role))
            {
                IReadOnlyList<TileChoice> found = tiles.Query(new TileQuery(SlotKind.Free, EdgeKind.None, theme, room.Role, item.Class));
                if (found.Count == 0)
                {
                    continue;
                }

                TileChoice c = found[rng.NextInt(found.Count)];
                int n = item.Min + rng.NextInt(item.Max - item.Min + 1);
                for (int k = 0; k < n; k++)
                {
                    FreePiece? p = item.Place == Placement.Wall ? ctx.TryWall(ref rng, c, assets) : ctx.TryCentre(ref rng, c, assets);
                    if (p is { } fp)
                    {
                        pieces.Add(fp with { Flags = (byte)(item.Loot ? FreeFlags.Loot : FreeFlags.None), Room = checked((ushort)room.Id) });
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
                for (int sz = 0; sz < R; sz++)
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
                    if (torch != null && h % Recipes.TorchEvery == 0)
                    {
                        c = torch;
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
                        double lx = cx + c.Geometry.LightX * cr + c.Geometry.LightZ * sr;
                        double lz = cz - c.Geometry.LightX * sr + c.Geometry.LightZ * cr;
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
                Visit(c.X + 1, c.Z, ref reachedCount);
                Visit(c.X - 1, c.Z, ref reachedCount);
                Visit(c.X, c.Z + 1, ref reachedCount);
                Visit(c.X, c.Z - 1, ref reachedCount);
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
                    if (_in[lz * _bw + lx] && !_used[n] && (_w.Flags[n] & WalkFlags.Walkable) != 0)
                    {
                        free++;
                    }
                }
            }

            return reachedCount == free;
        }

        private void Visit(int nx, int nz, ref int reachedCount)
        {
            if (!InRoom(nx, nz))
            {
                return;
            }

            int local = (nz - _bz0) * _bw + nx - _bx0;
            int n = nz * _w.Width + nx;
            if (_seen[local] != _stamp && !_used[n] && (_w.Flags[n] & WalkFlags.Walkable) != 0)
            {
                _seen[local] = _stamp;
                reachedCount++;
                _queue.Enqueue((nx, nz));
            }
        }
    }
}
