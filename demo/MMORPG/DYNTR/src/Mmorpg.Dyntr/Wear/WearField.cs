namespace Mmorpg.Dyntr.Wear;

/// <summary>
/// The realm's wear field (rnd-dynamic-terrain.md §3.1): one value per 2 m cell, stored sparsely as one tile per 256 m chunk that
/// has ever been walked (128 × 128 cells). Server-authoritative and appearance-only (Loïc 2026-11-07), so it needs no
/// cross-machine determinism; it is deterministic on one machine for one input sequence.
/// <para>
/// Values are float u8 units (0…255) with an exact lazy linear decay per cell: a cell stores its value and when it was last
/// written; its current value is <c>max(0, v − k·(now − t))</c>. Decay therefore costs nothing per tick, whatever the
/// acceleration, and a deposit always lands on the decayed value. What leaves the server is u8 per cell (the D25 surface layer's
/// format) or the 2-bit state.
/// </para>
/// <para>
/// States change only in <see cref="Scan"/> (the replication cadence, §3.2: every 30–60 s live). A tile whose state changed gets
/// a new revision from one field-wide counter, so a revision names one tile content for ever, even across a tile dropped (all
/// grass, all zero) and re-created later.
/// </para>
/// Not thread-safe: the host serialises access.
/// </summary>
public sealed class WearField
{
    private readonly Dictionary<int, WearTile> _tiles = new();
    private WearProfile _profile;
    private WearRates _rates;
    private double _radius;
    private int _revision;

    public WearField(double originM, double chunkSizeM, int chunksPerSide, double cellM, WearProfile profile)
    {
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
        Profile = profile;
    }

    public double OriginM { get; }

    public double ChunkSizeM { get; }

    public int ChunksPerSide { get; }

    public double CellM { get; }

    /// <summary>Cells per tile side: 128 for 2 m cells on 256 m chunks.</summary>
    public int CellsPerChunk { get; }

    public int CellsPerSide { get; }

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
            _rates = value.Derive(CellM); // validates
            _profile = value;
            _radius = value.KernelRadiusM(CellM);
        }
    }

    public WearRates Rates => _rates;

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
    /// tent kernel over cell centres, centre weight 1 (§3.1).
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
        float now = (float)Time;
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

                WearTile t = TileFor(i / CellsPerChunk, j / CellsPerChunk, create: true);
                int c = (j % CellsPerChunk) * CellsPerChunk + i % CellsPerChunk;
                t.Value[c] = (float)Math.Min(255, Current(t, c, now) + amount * w);
                t.Last[c] = now;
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
        int i = (int)Math.Floor((x - OriginM) / CellM), j = (int)Math.Floor((z - OriginM) / CellM);
        if ((uint)i >= (uint)CellsPerSide || (uint)j >= (uint)CellsPerSide)
        {
            return 0;
        }

        WearTile t = TileFor(i / CellsPerChunk, j / CellsPerChunk, create: false);
        return t is null ? 0 : Current(t, (j % CellsPerChunk) * CellsPerChunk + i % CellsPerChunk, (float)Time);
    }

    /// <summary>The state of the cell containing <c>(x, z)</c> as of the last <see cref="Scan"/>.</summary>
    public WearState StateAt(double x, double z)
    {
        int i = (int)Math.Floor((x - OriginM) / CellM), j = (int)Math.Floor((z - OriginM) / CellM);
        if ((uint)i >= (uint)CellsPerSide || (uint)j >= (uint)CellsPerSide)
        {
            return WearState.Grass;
        }

        WearTile t = TileFor(i / CellsPerChunk, j / CellsPerChunk, create: false);
        return t is null ? WearState.Grass : (WearState)t.State[(j % CellsPerChunk) * CellsPerChunk + i % CellsPerChunk];
    }

    /// <summary>
    /// The replication step (§3.2): brings every held cell to now, re-derives states with hysteresis, gives each tile whose
    /// states changed a new revision, and drops tiles that are back to all-grass and all-zero. Returns the tiles that changed.
    /// </summary>
    public List<(int Cx, int Cz, int Revision)> Scan()
    {
        var changed = new List<(int, int, int)>();
        var dropped = new List<int>();
        float now = (float)Time;
        foreach ((int key, WearTile t) in _tiles)
        {
            bool stateChanged = false, anyWear = false;
            for (int c = 0; c < t.Value.Length; c++)
            {
                float v = Current(t, c, now);
                t.Value[c] = v;
                t.Last[c] = now;
                var s = (byte)_profile.Next((WearState)t.State[c], v);
                if (s != t.State[c])
                {
                    t.State[c] = s;
                    stateChanged = true;
                }

                anyWear |= v > 0 || s != 0;
            }

            if (stateChanged)
            {
                t.Revision = ++_revision;
                changed.Add((t.Cx, t.Cz, t.Revision));
            }

            if (!anyWear)
            {
                dropped.Add(key);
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
        foreach (WearTile t in _tiles.Values)
        {
            if (t.Revision > 0)
            {
                yield return (t.Cx, t.Cz, t.Revision);
            }
        }
    }

    /// <summary>The revision a tile was last published at; 0 when it holds no published state (absent ⇒ all grass).</summary>
    public int RevisionOf(int cx, int cz) => TileFor(cx, cz, create: false)?.Revision ?? 0;

    /// <summary>States as of the last scan, 2 bits per cell, 4 cells per byte, cell order row-major z-outer (§3.2: 4 KB/tile).</summary>
    public byte[] EncodeStates(int cx, int cz)
    {
        WearTile t = TileFor(cx, cz, create: false);
        if (t is null || t.Revision == 0)
        {
            return null;
        }

        var bytes = new byte[(t.State.Length + 3) / 4];
        for (int c = 0; c < t.State.Length; c++)
        {
            bytes[c >> 2] |= (byte)(t.State[c] << ((c & 3) * 2));
        }

        return bytes;
    }

    /// <summary>
    /// Wear as of the last scan, u8 per cell, row-major z-outer: the format of TERRA's per-cell surface layer (D25), so this tile
    /// drops into it unchanged. The bytes of a revision are fixed at that scan (later deposits show at the next revision).
    /// </summary>
    public byte[] EncodeU8(int cx, int cz)
    {
        WearTile t = TileFor(cx, cz, create: false);
        if (t is null || t.Revision == 0)
        {
            return null;
        }

        return t.Published ??= Snapshot(t);
    }

    /// <summary>Server memory held by the tiles: value, time and published-value floats plus the state byte, per cell.</summary>
    public long HeldBytes => (long)_tiles.Count * CellsPerChunk * CellsPerChunk * 13;

    private static byte[] Snapshot(WearTile t)
    {
        var b = new byte[t.Value.Length];
        for (int c = 0; c < b.Length; c++)
        {
            b[c] = (byte)Math.Clamp((int)t.ScanValue[c], 0, 255);
        }

        return b;
    }

    private float Current(WearTile t, int c, float now)
    {
        float v = t.Value[c] - (float)_rates.DecayPerS * (now - t.Last[c]);
        return v > 0 ? v : 0;
    }

    private WearTile TileFor(int cx, int cz, bool create)
    {
        int key = cz * ChunksPerSide + cx;
        if (_tiles.TryGetValue(key, out WearTile t))
        {
            return t;
        }

        if (!create)
        {
            return null;
        }

        t = new WearTile(cx, cz, CellsPerChunk * CellsPerChunk);
        _tiles[key] = t;
        return t;
    }

    private sealed class WearTile(int cx, int cz, int cells)
    {
        public readonly int Cx = cx, Cz = cz;

        public readonly float[] Value = new float[cells];

        public readonly float[] Last = new float[cells];

        public readonly byte[] State = new byte[cells];

        public int Revision
        {
            get;
            set
            {
                field = value;
                Array.Copy(Value, ScanValue, Value.Length);
                Published = null;
            }
        }

        /// <summary>Values frozen at the scan that published <see cref="Revision"/>: the u8 tile of that revision.</summary>
        public readonly float[] ScanValue = new float[cells];

        public byte[] Published;
    }
}
