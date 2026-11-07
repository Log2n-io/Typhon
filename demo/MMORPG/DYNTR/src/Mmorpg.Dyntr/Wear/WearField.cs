using System.IO.Compression;

namespace Mmorpg.Dyntr.Wear;

/// <summary>How the field stores each cell's wear between scans.</summary>
public enum WearStorage : byte
{
    /// <summary>
    /// 4 B per cell (mmo-main 2026-11-07): the value as u8.8 fixed point (u16) and the time of its last write as u16, counted in
    /// decay quanta since the tile's epoch (the last scan). One quantum is the time decay takes to remove one u8.8 step, so the
    /// time and the value share one resolution and the lazy decay is exact to one u8.8 step (1/256 of a published u8 step).
    /// </summary>
    Compact = 0,

    /// <summary>Reference: f32 value + f64 time per cell (12 B), exact lazy decay. Tests compare Compact against it.</summary>
    Exact = 1,
}

/// <summary>
/// The realm's wear field (rnd-dynamic-terrain.md §3.1): one value per 2 m cell, stored sparsely as one tile per 256 m chunk that
/// has ever been walked (128 × 128 cells). Server-authoritative and appearance-only (Loïc 2026-11-07), so it needs no
/// cross-machine determinism; it is deterministic on one machine for one input sequence.
/// <para>
/// Decay is lazy and linear: a cell keeps its value and when it was last written, and its current value is
/// <c>max(0, v − k·(now − t))</c>. Decay therefore costs nothing per tick, whatever the acceleration, and a deposit always lands
/// on the decayed value. <see cref="Scan"/> brings every cell to now (a new tile epoch). What leaves the server is u8 per cell
/// (the D25 surface layer's format) or the 2-bit state.
/// </para>
/// <para>
/// States change only in <see cref="Scan"/> (the replication cadence, §3.2: every 30–60 s live). A tile whose state changed gets
/// a new revision from one field-wide counter and freezes its u8 bytes, so a revision names one tile content for ever, even
/// across a tile dropped (all grass, all zero) and re-created later.
/// </para>
/// Not thread-safe: the host serialises access.
/// </summary>
public sealed class WearField
{
    private readonly Dictionary<int, Tile> _tiles = new();
    private readonly WearStorage _storage;
    private WearProfile _profile;
    private WearRates _rates;
    private double _radius;
    private int _revision;

    /// <param name="firstRevision">Revisions continue from here (see <see cref="RevisionBase"/>): a re-created field or a restarted
    /// host must never reuse a revision number, because clients cache revisioned URLs as immutable.</param>
    public WearField(double originM, double chunkSizeM, int chunksPerSide, double cellM, WearProfile profile,
        WearStorage storage = WearStorage.Compact, int firstRevision = 0)
    {
        if (firstRevision < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(firstRevision));
        }

        _revision = firstRevision;
        double perChunk = chunkSizeM / cellM;
        if (!(cellM > 0) || perChunk != Math.Floor(perChunk) || perChunk < 1 || chunksPerSide < 1)
        {
            throw new ArgumentException($"a {chunkSizeM} m chunk does not hold a whole number of {cellM} m wear cells");
        }

        OriginM = originM;
        ChunkSizeM = chunkSizeM;
        ChunksPerSide = chunksPerSide;
        CellM = cellM;
        CellsPerChunk = (int)perChunk;
        CellsPerSide = CellsPerChunk * chunksPerSide;
        _storage = storage;
        Profile = profile;
    }

    public double OriginM { get; }

    public double ChunkSizeM { get; }

    public int ChunksPerSide { get; }

    public double CellM { get; }

    /// <summary>Cells per tile side: 128 for 2 m cells on 256 m chunks.</summary>
    public int CellsPerChunk { get; }

    public int CellsPerSide { get; }

    public WearStorage Storage => _storage;

    /// <summary>Simulated time in seconds since the field was created.</summary>
    public double Time { get; private set; }

    /// <summary>Tiles currently held (chunks ever walked and not yet back to all-grass, all-zero).</summary>
    public int TileCount => _tiles.Count;

    /// <summary>Deposits since creation, counted per kernel application (one per walker sample).</summary>
    public long Deposits { get; private set; }

    /// <summary>Cell writes since creation (a kernel touches up to 9 cells).</summary>
    public long CellWrites { get; private set; }

    public WearProfile Profile
    {
        get => _profile;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            WearRates rates = value.Derive(CellM); // validates
            // Stored times are in decay quanta of the OLD rate: bring every cell to now under it before switching.
            foreach (Tile t in _tiles.Values)
            {
                t.Normalise(Time, _rates.DecayPerS);
            }

            _rates = rates;
            _profile = value;
            _radius = value.KernelRadiusM(CellM);
        }
    }

    public WearRates Rates => _rates;

    /// <summary>The last revision this field handed out (a successor field continues after it).</summary>
    public int LastRevision => _revision;

    /// <summary>Fixed server memory per held cell: the working store plus the 2-bit state (the published copy is deflated, see <see cref="HeldBytes"/>).</summary>
    public double BytesPerCell => (_storage == WearStorage.Compact ? 4 : 12) + 0.25;

    /// <summary>Server memory held by the tiles: fixed per cell, plus each tile's deflated published copy (mostly zeros: small).</summary>
    public long HeldBytes
    {
        get
        {
            long published = 0;
            foreach (Tile t in _tiles.Values)
            {
                published += t.PublishedDeflated?.Length ?? 0;
            }

            return (long)(_tiles.Count * (double)CellsPerChunk * CellsPerChunk * BytesPerCell) + published;
        }
    }

    /// <summary>Moves simulated time forward. Decay is lazy, so this is O(1).</summary>
    public void Advance(double seconds)
    {
        if (!(seconds >= 0))
        {
            throw new ArgumentOutOfRangeException(nameof(seconds));
        }

        Time += seconds;
    }

    /// <summary>
    /// One walker standing at <c>(x, z)</c> for <paramref name="seconds"/> (×<paramref name="weight"/>, mounts heavier): the
    /// squared tent kernel over cell centres, centre weight 1 (§3.1).
    /// </summary>
    public void Deposit(double x, double z, double seconds, double weight = 1)
    {
        double amount = _rates.DepositPerS * seconds * weight;
        if (!(amount > 0))
        {
            return;
        }

        Deposits++;
        double fx = (x - OriginM) / CellM - 0.5, fz = (z - OriginM) / CellM - 0.5; // cell-centre space
        double rc = _radius / CellM;
        int i0 = Math.Max(0, (int)Math.Ceiling(fx - rc)), i1 = Math.Min(CellsPerSide - 1, (int)Math.Floor(fx + rc));
        int j0 = Math.Max(0, (int)Math.Ceiling(fz - rc)), j1 = Math.Min(CellsPerSide - 1, (int)Math.Floor(fz + rc));
        for (int j = j0; j <= j1; j++)
        {
            for (int i = i0; i <= i1; i++)
            {
                double dx = i - fx, dz = j - fz;
                double w = 1 - Math.Sqrt(dx * dx + dz * dz) / rc;
                if (w <= 0)
                {
                    continue;
                }

                w *= w; // squared tent: the trail's core is narrow, its shoulders fall off fast (a desire path, not a road)

                Tile t = TileFor(i / CellsPerChunk, j / CellsPerChunk, create: true);
                int c = (j % CellsPerChunk) * CellsPerChunk + i % CellsPerChunk;
                t.Add(c, amount * w, Time, _rates.DecayPerS);
                CellWrites++;
            }
        }
    }

    /// <summary>
    /// A walker moving from <c>(x0, z0)</c> to <c>(x1, z1)</c> over <paramref name="seconds"/>: the time is spread over samples
    /// every half cell along the segment, so the deposit follows the distance walked whatever the step size.
    /// </summary>
    public void DepositSegment(double x0, double z0, double x1, double z1, double seconds, double weight = 1)
    {
        double dx = x1 - x0, dz = z1 - z0;
        double len = Math.Sqrt(dx * dx + dz * dz);
        int n = Math.Max(1, (int)Math.Ceiling(len / (CellM / 2)));
        double per = seconds / n;
        for (int s = 0; s < n; s++)
        {
            double t = (s + 0.5) / n;
            Deposit(x0 + dx * t, z0 + dz * t, per, weight);
        }
    }

    /// <summary>The current wear (u8 units, fractional) of the cell containing <c>(x, z)</c>; 0 where nothing was ever walked.</summary>
    public double WearAt(double x, double z)
    {
        (Tile t, int c) = Locate(x, z);
        return t is null ? 0 : t.Current(c, Time, _rates.DecayPerS);
    }

    /// <summary>The state of the cell containing <c>(x, z)</c> as of the last <see cref="Scan"/>.</summary>
    public WearState StateAt(double x, double z)
    {
        (Tile t, int c) = Locate(x, z);
        return t is null ? WearState.Grass : t.GetState(c);
    }

    /// <summary>
    /// The replication step (§3.2): brings every held cell to now (a new epoch), re-derives states with hysteresis, gives each tile
    /// whose states changed a new revision (and freezes its u8 bytes), and drops tiles that are back to all-grass and all-zero
    /// (reported with revision 0). Returns the tiles that changed.
    /// </summary>
    public List<(int Cx, int Cz, int Revision)> Scan()
    {
        var changed = new List<(int, int, int)>();
        var dropped = new List<int>();
        foreach ((int key, Tile t) in _tiles)
        {
            t.Normalise(Time, _rates.DecayPerS);
            bool stateChanged = false, anyWear = false;
            for (int c = 0; c < t.Cells; c++)
            {
                double v = t.Value(c);
                WearState prev = t.GetState(c);
                WearState s = _profile.Next(prev, v);
                if (s != prev)
                {
                    t.SetState(c, s);
                    stateChanged = true;
                }

                anyWear |= v > 0 || s != WearState.Grass;
            }

            if (!anyWear)
            {
                // Back to grass everywhere: dropped, and reported as revision 0 when clients may hold it (they delete it).
                dropped.Add(key);
                if (t.Revision > 0)
                {
                    changed.Add((t.Cx, t.Cz, 0));
                }
            }
            else if (stateChanged)
            {
                t.Revision = ++_revision;
                t.Publish();
                changed.Add((t.Cx, t.Cz, t.Revision));
            }
        }

        foreach (int key in dropped)
        {
            _tiles.Remove(key);
        }

        return changed;
    }

    /// <summary>Every held tile with a published revision (≥ 1): what a joining client fetches (§3.2).</summary>
    public IEnumerable<(int Cx, int Cz, int Revision)> Revisions()
    {
        foreach (Tile t in _tiles.Values)
        {
            if (t.Revision > 0)
            {
                yield return (t.Cx, t.Cz, t.Revision);
            }
        }
    }

    /// <summary>The revision a tile was last published at; 0 when it holds no published state (absent ⇒ all grass).</summary>
    public int RevisionOf(int cx, int cz) => Contains(cx, cz) ? TileFor(cx, cz, create: false)?.Revision ?? 0 : 0;

    private bool Contains(int cx, int cz) => (uint)cx < (uint)ChunksPerSide && (uint)cz < (uint)ChunksPerSide;

    /// <summary>States as of the last scan, 2 bits per cell, 4 cells per byte, cell order row-major z-outer (§3.2: 4 KB/tile).</summary>
    public byte[] EncodeStates(int cx, int cz)
    {
        Tile t = Contains(cx, cz) ? TileFor(cx, cz, create: false) : null;
        return t is null || t.Revision == 0 ? null : (byte[])t.States.Clone();
    }

    /// <summary>
    /// Wear at the scan that published the current revision, u8 per cell, row-major z-outer: the format of TERRA's per-cell
    /// surface layer (D25), so this tile drops into it unchanged. Later deposits show at the next revision.
    /// </summary>
    public byte[] EncodeU8(int cx, int cz)
    {
        Tile t = Contains(cx, cz) ? TileFor(cx, cz, create: false) : null;
        if (t is null || t.Revision == 0)
        {
            return null;
        }

        var u8 = new byte[t.Cells];
        using var z = new DeflateStream(new MemoryStream(t.PublishedDeflated), CompressionMode.Decompress);
        z.ReadExactly(u8);
        return u8;
    }

    private (Tile Tile, int Cell) Locate(double x, double z)
    {
        int i = (int)Math.Floor((x - OriginM) / CellM), j = (int)Math.Floor((z - OriginM) / CellM);
        if ((uint)i >= (uint)CellsPerSide || (uint)j >= (uint)CellsPerSide)
        {
            return (null, 0);
        }

        return (TileFor(i / CellsPerChunk, j / CellsPerChunk, create: false), (j % CellsPerChunk) * CellsPerChunk + i % CellsPerChunk);
    }

    private Tile TileFor(int cx, int cz, bool create)
    {
        int key = cz * ChunksPerSide + cx;
        if (_tiles.TryGetValue(key, out Tile t))
        {
            return t;
        }

        if (!create)
        {
            return null;
        }

        int cells = CellsPerChunk * CellsPerChunk;
        t = _storage == WearStorage.Compact ? new CompactTile(cx, cz, cells, Time) : new ExactTile(cx, cz, cells, Time);
        _tiles[key] = t;
        return t;
    }

    /// <summary>A tile: its working store (per storage mode), 2-bit states, revision and published u8 copy.</summary>
    private abstract class Tile(int cx, int cz, int cells)
    {
        public readonly int Cx = cx, Cz = cz, Cells = cells;

        /// <summary>2 bits per cell, as served (row-major z-outer, 4 cells per byte).</summary>
        public readonly byte[] States = new byte[(cells + 3) / 4];

        public int Revision;

        /// <summary>u8 per cell frozen at the scan that published <see cref="Revision"/>, deflated (trails are sparse: mostly zeros).</summary>
        public byte[] PublishedDeflated;

        public WearState GetState(int c) => (WearState)((States[c >> 2] >> ((c & 3) * 2)) & 3);

        public void SetState(int c, WearState s)
        {
            int sh = (c & 3) * 2;
            States[c >> 2] = (byte)((States[c >> 2] & ~(3 << sh)) | ((int)s << sh));
        }

        public void Publish()
        {
            var u8 = new byte[Cells];
            for (int c = 0; c < Cells; c++)
            {
                u8[c] = (byte)Math.Clamp((int)Value(c), 0, 255);
            }

            var ms = new MemoryStream();
            using (var z = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                z.Write(u8);
            }

            PublishedDeflated = ms.ToArray();
        }

        /// <summary>The current value at <paramref name="now"/>, u8 units.</summary>
        public abstract double Current(int c, double now, double k);

        /// <summary>The value as of the last <see cref="Normalise"/> (only valid right after it), u8 units.</summary>
        public abstract double Value(int c);

        public abstract void Add(int c, double amount, double now, double k);

        /// <summary>Brings every cell to <paramref name="now"/> and starts a new epoch there.</summary>
        public abstract void Normalise(double now, double k);
    }

    private sealed class ExactTile(int cx, int cz, int cells, double epoch) : Tile(cx, cz, cells)
    {
        private readonly float[] _v = new float[cells];
        private readonly double[] _t = InitTimes(cells, epoch);

        private static double[] InitTimes(int n, double epoch)
        {
            var t = new double[n];
            Array.Fill(t, epoch);
            return t;
        }

        public override double Current(int c, double now, double k) => Math.Max(0, _v[c] - k * (now - _t[c]));

        public override double Value(int c) => _v[c];

        public override void Add(int c, double amount, double now, double k)
        {
            _v[c] = (float)Math.Min(255, Current(c, now, k) + amount);
            _t[c] = now;
        }

        public override void Normalise(double now, double k)
        {
            for (int c = 0; c < Cells; c++)
            {
                _v[c] = (float)Current(c, now, k);
                _t[c] = now;
            }
        }
    }

    /// <summary>
    /// u8.8 value + u16 last-write time in decay quanta since the epoch. A quantum = 1 / (256·k) s: the time decay takes to remove
    /// one u8.8 step. The u16 time spans 65 535 quanta = 256 u8 units of decay, i.e. a full fade, so a write long after the epoch
    /// re-normalises the tile first instead of overflowing (rare: scans re-normalise every tile).
    /// </summary>
    private sealed class CompactTile(int cx, int cz, int cells, double epoch) : Tile(cx, cz, cells)
    {
        private const double Step = 256; // u8.8
        private const double Max = 255 * Step; // values saturate at 255, as the exact store does
        private readonly ushort[] _v = new ushort[cells];
        private readonly ushort[] _t = new ushort[cells];
        private double _epoch = epoch;

        private double Quanta(double now, double k) => (now - _epoch) * k * Step;

        public override double Current(int c, double now, double k)
        {
            double q = Quanta(now, k);
            return q >= ushort.MaxValue ? Math.Max(0, (_v[c] - (q - _t[c])) / Step) : Math.Max(0, _v[c] - (Math.Round(q) - _t[c])) / Step;
        }

        public override double Value(int c) => _v[c] / Step;

        public override void Add(int c, double amount, double now, double k)
        {
            double q = Quanta(now, k);
            if (q >= ushort.MaxValue)
            {
                Normalise(now, k);
                q = Quanta(now, k); // the sub-quantum remainder
            }

            double qr = Math.Round(q);
            double cur = Math.Max(0, _v[c] - (qr - _t[c]));
            _v[c] = (ushort)Math.Min(Max, Math.Round(cur + amount * Step));
            _t[c] = (ushort)qr;
        }

        public override void Normalise(double now, double k)
        {
            double qr = Math.Round(Quanta(now, k));
            for (int c = 0; c < Cells; c++)
            {
                double v = _v[c] - (qr - _t[c]);
                _v[c] = (ushort)Math.Clamp(v, 0, ushort.MaxValue);
                _t[c] = 0;
            }

            // The new epoch is the old one advanced by the WHOLE quanta applied, not "now": the sub-quantum remainder carries to
            // the next scan. (Setting it to now dropped up to half a quantum per scan, systematically: live profile, 1 s scans at
            // ×1 never decayed at all.)
            _epoch += qr / (k * Step);
        }
    }
}
