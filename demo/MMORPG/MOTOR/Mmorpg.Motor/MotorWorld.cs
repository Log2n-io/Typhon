namespace Mmorpg.Motor;

/// <summary>
/// One terrain triangle (README §3.2): the stored cell diagonal picks two triangles per cell, as TERRA's
/// <c>cell-triangles.ts</c>. Coordinates are cell-local u, v ∈ [0, 1]; <see cref="Gu"/>, <see cref="Gv"/> = dh/du, dh/dv in metres
/// per cell.
/// </summary>
internal struct Facet
{
    public bool Hole;
    public bool Flip;
    public bool Tri0;
    public double H00;
    public double H10;
    public double H01;
    public double H11;
    public double Gu;
    public double Gv;

    /// <summary>The cell's wet bit (TERRA §4.2); the water posts below are valid only when set.</summary>
    public bool Wet;
    public double W00;
    public double W10;
    public double W01;
    public double W11;

    /// <summary>Water surface at (u, v): the same triangle and formula as the ground, over the water posts.</summary>
    public readonly double WaterAt(double u, double v)
    {
        if (!Flip)
        {
            return Tri0 ? W00 + (W11 - W01) * u + (W01 - W00) * v : W00 + (W10 - W00) * u + (W11 - W10) * v;
        }
        return Tri0 ? W00 + (W10 - W00) * u + (W01 - W00) * v : W11 + (W01 - W11) * (1 - u) + (W10 - W11) * (1 - v);
    }

    /// <summary>Surface height at cell-local (u, v): TERRA's formula, term for term.</summary>
    public readonly double HeightAt(double u, double v)
    {
        if (!Flip)
        {
            return Tri0 ? H00 + (H11 - H01) * u + (H01 - H00) * v : H00 + (H10 - H00) * u + (H11 - H10) * v;
        }
        return Tri0 ? H00 + (H10 - H00) * u + (H01 - H00) * v : H11 + (H01 - H11) * (1 - u) + (H10 - H11) * (1 - v);
    }
}

/// <summary>
/// The static collision set of one realm (README §3.1). M1: the terrain heightfield. Built at load, read-only during steps;
/// a chunk revision is <see cref="RemoveTerrainChunk"/> + <see cref="AddTerrainChunk"/>.
/// <para><b>Threading:</b> queries and <see cref="Motor.Step"/> are safe from many threads at once (no shared scratch). Mutation
/// (chunks, colliders) is not atomic: it must not overlap any step or query; the host applies revisions between ticks.</para>
/// </summary>
public sealed class MotorWorld
{
    /// <summary>
    /// Cell units (4 nm at 4 m spacing): a point this close to a diagonal is on it, and the direction of travel picks the
    /// triangle. A crossing point cannot be placed exactly on a diagonal in floating point, so without it a mover could stall.
    /// </summary>
    internal const double DiagonalEps = 1e-9;

    private readonly double _originX;
    private readonly double _originZ;
    private readonly double _spacing;
    private readonly int _cells;
    private readonly int _chunksX;
    private readonly int _chunksZ;
    private readonly TerrainChunkView[] _chunks;
    private readonly bool[] _loaded;
    private readonly bool _terrain;

    // Colliders (README §3.1): a flat array, groups as ranges, and per chunk-sized block a CSR index over sub-cells of
    // one terrain cell (4 m; 16 m overflowed the 1 024-candidate buffer in dense dungeons, M4). Built at load; queries never allocate. Insertion order is preserved, so C# and TS iterate alike.
    private readonly int _sub;
    private readonly double _subSize;
    private PlacedCollider[] _colliders = new PlacedCollider[64];
    private int _colliderCount;
    private readonly List<int> _groupStart = [];
    private readonly List<int> _groupCount = [];
    private readonly List<long>[] _blockEntries;
    private readonly int[][] _blockStart;
    private readonly int[][] _blockItems;

    /// <param name="originX">World x of post (0, 0) of chunk (0, 0) (TERRA <c>origin</c>, −size/2).</param>
    /// <param name="originZ">World z of that post.</param>
    /// <param name="spacingM">Post spacing (D18: 4 m).</param>
    /// <param name="cellsPerChunk">Cells per chunk side (64; a multiple of 4).</param>
    /// <param name="chunksX">Chunks along x.</param>
    /// <param name="chunksZ">Chunks along z.</param>
    public MotorWorld(double originX, double originZ, double spacingM, int cellsPerChunk, int chunksX, int chunksZ)
        : this(originX, originZ, spacingM, cellsPerChunk, chunksX, chunksZ, true)
    {
    }

    /// <param name="terrain">False for a realm without a heightfield (a dungeon): only colliders support movers, and nothing
    /// is "unloaded".</param>
    public MotorWorld(double originX, double originZ, double spacingM, int cellsPerChunk, int chunksX, int chunksZ, bool terrain)
    {
        if (!(spacingM > 0) || cellsPerChunk < 4 || (cellsPerChunk & 3) != 0 || chunksX < 1 || chunksZ < 1)
        {
            throw new ArgumentException("MotorWorld: invalid grid");
        }
        _originX = originX;
        _originZ = originZ;
        _spacing = spacingM;
        _cells = cellsPerChunk;
        _chunksX = chunksX;
        _chunksZ = chunksZ;
        _chunks = new TerrainChunkView[chunksX * chunksZ];
        _loaded = new bool[chunksX * chunksZ];
        _terrain = terrain;
        _sub = cellsPerChunk;
        _subSize = spacingM;
        _blockEntries = new List<long>[chunksX * chunksZ];
        _blockStart = new int[chunksX * chunksZ][];
        _blockItems = new int[chunksX * chunksZ][];
    }

    /// <summary>False for a collider-only realm (see the constructor).</summary>
    public bool HasTerrain => _terrain;

    /// <summary>Adds world-space colliders; returns their group id (≥ 1) for <see cref="RemoveColliders"/>.</summary>
    public int AddColliders(ReadOnlySpan<PlacedCollider> colliders)
    {
        int start = _colliderCount;
        if (_colliderCount + colliders.Length > _colliders.Length)
        {
            Array.Resize(ref _colliders, Math.Max(_colliders.Length * 2, _colliderCount + colliders.Length));
        }
        var dirty = new HashSet<int>();
        for (int k = 0; k < colliders.Length; k++)
        {
            ref readonly PlacedCollider c = ref colliders[k];
            if (c.Shape == ColliderShape.None || c.Role == ColliderRole.None)
            {
                throw new ArgumentException($"MotorWorld: collider {k} has no shape or role");
            }
            int id = _colliderCount++;
            _colliders[id] = c;
            Bounds(in c, out double x0, out double z0, out double x1, out double z1);
            SubRange(x0, z0, x1, z1, out int gx0, out int gz0, out int gx1, out int gz1);
            for (int gz = gz0; gz <= gz1; gz++)
            {
                for (int gx = gx0; gx <= gx1; gx++)
                {
                    int b = (gz / _sub) * _chunksX + gx / _sub;
                    int cell = (gz % _sub) * _sub + gx % _sub;
                    (_blockEntries[b] ??= []).Add(((long)cell << 32) | (uint)id);
                    dirty.Add(b);
                }
            }
        }
        _groupStart.Add(start);
        _groupCount.Add(colliders.Length);
        Compile(dirty);
        return _groupStart.Count;
    }

    public void RemoveColliders(int group)
    {
        if (group < 1 || group > _groupStart.Count || _groupCount[group - 1] < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(group));
        }
        int start = _groupStart[group - 1];
        int end = start + _groupCount[group - 1];
        _groupCount[group - 1] = -1;
        var dirty = new HashSet<int>();
        for (int b = 0; b < _blockEntries.Length; b++)
        {
            List<long> list = _blockEntries[b];
            if (list != null && list.RemoveAll(e => (int)(uint)e >= start && (int)(uint)e < end) > 0)
            {
                dirty.Add(b);
            }
        }
        for (int id = start; id < end; id++)
        {
            _colliders[id].Shape = ColliderShape.None;
        }
        Compile(dirty);
    }

    internal ref readonly PlacedCollider Collider(int id) => ref _colliders[id];

    /// <summary>
    /// Collider ids whose cells meet the box, in a fixed order (sub-cells z then x, insertion order within a cell). A collider
    /// spanning cells appears once per cell: every consumer is idempotent. Throws when <paramref name="buf"/> is too small.
    /// </summary>
    internal int Gather(double minX, double minZ, double maxX, double maxZ, Span<int> buf)
    {
        if (_colliderCount == 0)
        {
            return 0;
        }
        SubRange(minX, minZ, maxX, maxZ, out int gx0, out int gz0, out int gx1, out int gz1);
        int n = 0;
        for (int gz = gz0; gz <= gz1; gz++)
        {
            for (int gx = gx0; gx <= gx1; gx++)
            {
                int b = (gz / _sub) * _chunksX + gx / _sub;
                int[] st = _blockStart[b];
                if (st == null)
                {
                    continue;
                }
                int cell = (gz % _sub) * _sub + gx % _sub;
                int[] items = _blockItems[b];
                for (int k = st[cell]; k < st[cell + 1]; k++)
                {
                    if (n == buf.Length)
                    {
                        throw new InvalidOperationException("MotorWorld: collider gather overflow");
                    }
                    buf[n++] = items[k];
                }
            }
        }
        return n;
    }

    private void SubRange(double x0, double z0, double x1, double z1, out int gx0, out int gz0, out int gx1, out int gz1)
    {
        int nx = _chunksX * _sub - 1;
        int nz = _chunksZ * _sub - 1;
        gx0 = ClampCell(Math.Floor((x0 - _originX) / _subSize), nx);
        gz0 = ClampCell(Math.Floor((z0 - _originZ) / _subSize), nz);
        gx1 = ClampCell(Math.Floor((x1 - _originX) / _subSize), nx);
        gz1 = ClampCell(Math.Floor((z1 - _originZ) / _subSize), nz);
    }

    private static int ClampCell(double v, int max) => v < 0 ? 0 : v > max ? max : (int)v;

    private static void Bounds(in PlacedCollider c, out double x0, out double z0, out double x1, out double z1)
    {
        switch (c.Shape)
        {
            case ColliderShape.Obb:
            {
                double ex = Math.Abs(c.Ax) * c.Hx + Math.Abs(c.Az) * c.Hz;
                double ez = Math.Abs(c.Az) * c.Hx + Math.Abs(c.Ax) * c.Hz;
                x0 = c.Cx - ex;
                x1 = c.Cx + ex;
                z0 = c.Cz - ez;
                z1 = c.Cz + ez;
                break;
            }
            case ColliderShape.Cylinder:
                x0 = c.Cx - c.Radius;
                x1 = c.Cx + c.Radius;
                z0 = c.Cz - c.Radius;
                z1 = c.Cz + c.Radius;
                break;
            default:
                x0 = Math.Min(c.Fx, c.Tx) - c.HalfWidth;
                x1 = Math.Max(c.Fx, c.Tx) + c.HalfWidth;
                z0 = Math.Min(c.Fz, c.Tz) - c.HalfWidth;
                z1 = Math.Max(c.Fz, c.Tz) + c.HalfWidth;
                break;
        }
    }

    private void Compile(HashSet<int> dirty)
    {
        int cells = _sub * _sub;
        foreach (int b in dirty)
        {
            List<long> list = _blockEntries[b];
            if (list == null || list.Count == 0)
            {
                _blockStart[b] = null;
                _blockItems[b] = null;
                continue;
            }
            var st = new int[cells + 1];
            foreach (long e in list)
            {
                st[(int)(e >> 32) + 1]++;
            }
            for (int k = 0; k < cells; k++)
            {
                st[k + 1] += st[k];
            }
            var items = new int[list.Count];
            var fill = new int[cells];
            foreach (long e in list)
            {
                int cell = (int)(e >> 32);
                items[st[cell] + fill[cell]++] = (int)(uint)e;
            }
            _blockStart[b] = st;
            _blockItems[b] = items;
        }
    }

    public double SpacingM => _spacing;

    public void AddTerrainChunk(int cx, int cz, in TerrainChunkView chunk)
    {
        int k = ChunkIndex(cx, cz);
        int posts = (_cells + 1) * (_cells + 1);
        int bitBytes = (_cells * _cells + 7) >> 3;
        if (chunk.Heights == null || chunk.Heights.Length != posts || chunk.DiagonalBits == null || chunk.DiagonalBits.Length < bitBytes
            || chunk.HoleBits == null || chunk.HoleBits.Length < bitBytes || (chunk.Water != null && chunk.Water.Length != posts)
            || (chunk.Water != null && (chunk.WetBits == null || chunk.WetBits.Length < bitBytes)))
        {
            throw new ArgumentException($"MotorWorld: chunk {cx},{cz} arrays do not match {_cells} cells");
        }
        _chunks[k] = chunk;
        _loaded[k] = true;
    }

    public void RemoveTerrainChunk(int cx, int cz)
    {
        int k = ChunkIndex(cx, cz);
        _chunks[k] = default;
        _loaded[k] = false;
    }

    /// <summary>
    /// Terrain surface under (x, z): height and unit normal. <see langword="false"/> over a hole, an unloaded chunk or outside
    /// the world.
    /// </summary>
    public bool GroundAt(double x, double z, out double y, out double nx, out double ny, out double nz)
    {
        double gu = (x - _originX) / _spacing;
        double gv = (z - _originZ) / _spacing;
        int i = (int)Math.Floor(gu);
        int j = (int)Math.Floor(gv);
        if (!TryFacet(i, j, gu - i, gv - j, 0, 0, out Facet f) || f.Hole)
        {
            y = nx = ny = nz = 0;
            return false;
        }
        y = f.HeightAt(gu - i, gv - j);
        Normal(in f, out nx, out ny, out nz);
        return true;
    }

    internal double OriginX => _originX;

    internal double OriginZ => _originZ;

    /// <summary>Unit normal of a facet (metres).</summary>
    internal void Normal(in Facet f, out double nx, out double ny, out double nz)
    {
        double ax = f.Gu / _spacing;
        double az = f.Gv / _spacing;
        ny = 1 / Math.Sqrt(1 + ax * ax + az * az);
        nx = -ax * ny;
        nz = -az * ny;
    }

    /// <summary>
    /// The facet of global cell (i, j) holding cell-local (u, v). On the diagonal, (du, dv) — the direction of travel — picks the
    /// triangle being entered; a zero direction picks triangle 0. <see langword="false"/> when the cell is not loaded.
    /// </summary>
    internal bool TryFacet(int i, int j, double u, double v, double du, double dv, out Facet f)
    {
        f = default;
        if (!_terrain)
        {
            f.Hole = true;
            return true;
        }
        if (i < 0 || j < 0)
        {
            return false;
        }
        int cx = i / _cells;
        int cz = j / _cells;
        if (cx >= _chunksX || cz >= _chunksZ)
        {
            return false;
        }
        int k = cz * _chunksX + cx;
        if (!_loaded[k])
        {
            return false;
        }
        ref readonly TerrainChunkView c = ref _chunks[k];
        int li = i - cx * _cells;
        int lj = j - cz * _cells;
        int cell = lj * _cells + li;
        int p = lj * (_cells + 1) + li;
        f.Hole = (c.HoleBits[cell >> 3] & (1 << (cell & 7))) != 0;
        f.Flip = (c.DiagonalBits[cell >> 3] & (1 << (cell & 7))) != 0;
        f.H00 = c.Heights[p];
        f.H10 = c.Heights[p + 1];
        f.H01 = c.Heights[p + _cells + 1];
        f.H11 = c.Heights[p + _cells + 2];
        if (c.Water != null && c.WetBits != null && (c.WetBits[cell >> 3] & (1 << (cell & 7))) != 0)
        {
            f.Wet = true;
            f.W00 = c.Water[p];
            f.W10 = c.Water[p + 1];
            f.W01 = c.Water[p + _cells + 1];
            f.W11 = c.Water[p + _cells + 2];
        }
        if (!f.Flip)
        {
            double d = v - u;
            f.Tri0 = d > DiagonalEps || (d >= -DiagonalEps && dv - du >= 0);
            f.Gu = f.Tri0 ? f.H11 - f.H01 : f.H10 - f.H00;
            f.Gv = f.Tri0 ? f.H01 - f.H00 : f.H11 - f.H10;
        }
        else
        {
            double d = 1 - (u + v);
            f.Tri0 = d > DiagonalEps || (d >= -DiagonalEps && du + dv <= 0);
            f.Gu = f.Tri0 ? f.H10 - f.H00 : f.H11 - f.H01;
            f.Gv = f.Tri0 ? f.H01 - f.H00 : f.H11 - f.H10;
        }
        return true;
    }

    private int ChunkIndex(int cx, int cz)
    {
        if (cx < 0 || cz < 0 || cx >= _chunksX || cz >= _chunksZ)
        {
            throw new ArgumentOutOfRangeException(nameof(cx), $"chunk {cx},{cz} outside {_chunksX}×{_chunksZ}");
        }
        return cz * _chunksX + cx;
    }
}
