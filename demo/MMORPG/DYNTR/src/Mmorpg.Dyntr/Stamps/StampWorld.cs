using System.Collections.Concurrent;
using System.Diagnostics;
using Mmorpg.Terra;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Plan;

namespace Mmorpg.Dyntr.Stamps;

/// <summary>Outcome of a stamp edit.</summary>
public sealed record StampEditResult(
    bool Accepted,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<(int Cx, int Cz)> Dirty,
    IReadOnlyList<(int Cx, int Cz, int Revision)> Changed,
    double BakeMs,
    double MaxWaterLevel);

/// <summary>A chunk as published: its revision (0 = the base bake), bytes and bake time.</summary>
public sealed record ChunkRevision(int Revision, byte[] Bytes, double BakeMs);

/// <summary>
/// The stamps of one bundle and the chunks they edit (rnd-dynamic-terrain.md §2.2): every edit builds a new immutable overlay and
/// a TERRA view of the plan (ask A), re-bakes the dirty chunks (<see cref="WorldGenerator.OverlayDirtyChunks"/>), validates a
/// placed or moved stamp on the bytes it actually produced, and commits new chunk revisions. A chunk whose bytes come back to the
/// base bake returns to revision 0, the base URL: removing every stamp restores the base world exactly.
/// Thread-safe: edits are serialised; reads see the last committed state.
/// </summary>
public sealed class StampWorld
{
    private readonly object _gate = new();
    private readonly Func<int, int, byte[]> _baseBytes;
    private ImmutableState _state;
    private int _revision;
    private long _nextId = 1;

    /// <param name="baseBytes">The base bake of a chunk (TERRA's cache); defaults to baking it.</param>
    public StampWorld(WorldPlan plan, StampRules rules = null, Func<int, int, byte[]> baseBytes = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        Plan = plan;
        rules ??= new StampRules();
        rules.Validate();
        _baseBytes = baseBytes ?? ((cx, cz) => ChunkCodec.Encode(WorldGenerator.BakeChunk(plan, cx, cz)));
        _state = new ImmutableState([], rules, new Dictionary<(int, int), ChunkRevision>());
        _revision = RevisionBase.ForThisProcess;
    }

    public WorldPlan Plan { get; }

    public IReadOnlyList<Stamp> Stamps => _state.Stamps;

    public StampRules Rules => _state.Rules;

    /// <summary>Edited chunks (revision ≥ 1). Every other chunk is the base bake.</summary>
    public IEnumerable<(int Cx, int Cz, int Revision)> Revisions() =>
        _state.Chunks.Select(kv => (kv.Key.Item1, kv.Key.Item2, kv.Value.Revision));

    public int RevisionOf(int cx, int cz) => _state.Chunks.TryGetValue((cx, cz), out ChunkRevision r) ? r.Revision : 0;

    /// <summary>The edited chunk at a revision, or null (revision 0 is served from the base cache, not from here).</summary>
    public ChunkRevision Get(int cx, int cz, int revision) =>
        _state.Chunks.TryGetValue((cx, cz), out ChunkRevision r) && r.Revision == revision ? r : null;

    /// <summary>A fresh stamp id (ids order stamps with equal Order).</summary>
    public long NewId() => Interlocked.Increment(ref _nextId) - 1;

    /// <summary>Places a stamp, or moves/replaces the stamp with the same id. Validated on its baked bytes; rejected edits change nothing.</summary>
    public StampEditResult Place(Stamp stamp)
    {
        ArgumentNullException.ThrowIfNull(stamp);
        lock (_gate)
        {
            ImmutableState s = _state;
            Stamp old = s.Stamps.FirstOrDefault(x => x.Id == stamp.Id);
            var reasons = new List<string>();
            if (old is null && (stamp.Id <= 0 || stamp.Id >= Interlocked.Read(ref _nextId)))
            {
                return new StampEditResult(false, [$"no stamp {stamp.Id}: new stamps take an id from NewId()"], [], [], 0,
                    double.NegativeInfinity);
            }

            try
            {
                stamp.ValidateShape();
            }
            catch (ArgumentException ex)
            {
                reasons.Add(ex.Message);
            }

            if (old is null && s.Stamps.Count >= s.Rules.MaxStamps)
            {
                reasons.Add($"stamp limit reached ({s.Rules.MaxStamps})");
            }

            if (reasons.Count > 0)
            {
                return new StampEditResult(false, reasons, [], [], 0, double.NegativeInfinity);
            }

            List<Stamp> next = [.. s.Stamps.Where(x => x.Id != stamp.Id), stamp];
            return Edit(s, next, s.Rules, old is null ? [stamp] : [old, stamp], stamp);
        }
    }

    /// <summary>
    /// Removes a stamp. Never refused (abandoning a city must always be possible, rnd §2.3), so it is not validated: removing a
    /// stamp under another one can leave the other's falloff steeper than <see cref="StampRules.MaxSlopeDeg"/>. Known limit.
    /// </summary>
    public StampEditResult Remove(long id)
    {
        lock (_gate)
        {
            ImmutableState s = _state;
            Stamp old = s.Stamps.FirstOrDefault(x => x.Id == id);
            if (old is null)
            {
                return new StampEditResult(false, [$"no stamp {id}"], [], [], 0, double.NegativeInfinity);
            }

            return Edit(s, [.. s.Stamps.Where(x => x.Id != id)], s.Rules, [old], null);
        }
    }

    /// <summary>New rules. A road-mode change re-bakes every stamp's chunks; placed stamps are not re-validated.</summary>
    public StampEditResult SetRules(StampRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        rules.Validate();
        lock (_gate)
        {
            ImmutableState s = _state;
            if (rules.Roads == s.Rules.Roads)
            {
                _state = s with { Rules = rules };
                return new StampEditResult(true, [], [], [], 0, double.NegativeInfinity);
            }

            return Edit(s, [.. s.Stamps], rules, [.. s.Stamps], null);
        }
    }

    private StampEditResult Edit(ImmutableState s, List<Stamp> next, StampRules rules, IReadOnlyList<Stamp> touched, Stamp validate)
    {
        long t0 = Stopwatch.GetTimestamp();
        ITerrainOverlay overlay = next.Count == 0 ? null : new StampOverlay(next, rules.Roads);
        RecordingOverlay recorder = validate is null || overlay is null ? null : new RecordingOverlay(overlay, validate);
        WorldPlan view = Plan.WithOverlay(recorder ?? overlay);

        var dirty = new HashSet<(int, int)>();
        foreach (Stamp t in touched)
        {
            (double x0, double z0, double x1, double z1) = t.Bounds();
            foreach ((int cx, int cz) in WorldGenerator.OverlayDirtyChunks(Plan, x0, z0, x1, z1))
            {
                dirty.Add((cx, cz));
            }
        }

        (int Cx, int Cz)[] order = [.. dirty.OrderBy(d => d.Item2).ThenBy(d => d.Item1)];
        var baked = new ConcurrentDictionary<(int, int), (ChunkData Data, byte[] Bytes)>();
        Parallel.ForEach(order, d =>
        {
            ChunkData c = overlay is null ? WorldGenerator.BakeChunk(Plan, d.Cx, d.Cz) : WorldGenerator.BakeChunk(view, d.Cx, d.Cz);
            baked[d] = (c, ChunkCodec.Encode(c));
        });
        double bakeMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

        // Base bytes once per dirty chunk for this edit (the provider may re-bake on every call).
        var baseCache = new Dictionary<(int, int), byte[]>();
        byte[] Base(int cx, int cz) => baseCache.TryGetValue((cx, cz), out byte[] b) ? b : baseCache[(cx, cz)] = _baseBytes(cx, cz);

        var reasons = new List<string>();
        double waterLevel = recorder?.MaxWaterLevel ?? double.NegativeInfinity;
        if (validate is not null)
        {
            Validate(s, rules, validate, recorder, baked, Base, reasons);
        }

        if (reasons.Count > 0)
        {
            return new StampEditResult(false, reasons, order, [], bakeMs, waterLevel);
        }

        var chunks = new Dictionary<(int, int), ChunkRevision>(s.Chunks);
        var changed = new List<(int, int, int)>();
        foreach ((int cx, int cz) in order)
        {
            byte[] bytes = baked[(cx, cz)].Bytes;
            byte[] current = chunks.TryGetValue((cx, cz), out ChunkRevision cur) ? cur.Bytes : Base(cx, cz);
            if (bytes.AsSpan().SequenceEqual(current))
            {
                continue;
            }

            if (bytes.AsSpan().SequenceEqual(Base(cx, cz)))
            {
                chunks.Remove((cx, cz));
                changed.Add((cx, cz, 0));
                continue;
            }

            int rev = ++_revision;
            chunks[(cx, cz)] = new ChunkRevision(rev, bytes, bakeMs / Math.Max(1, order.Length));
            changed.Add((cx, cz, rev));
        }

        _state = new ImmutableState(next, rules, chunks);
        return new StampEditResult(true, [], order, changed, bakeMs, waterLevel);
    }

    /// <summary>
    /// Placement rules on the bytes the edit produced. Water (TERRA's facts: wet cells, bordering levels) and the falloff slope are
    /// judged against what is published now (a stamp is blamed only for facets IT makes steeper); |Δy| against the BASE terrain,
    /// so re-placing or stacking stamps cannot ratchet the ground away from it step by step; hydrology against both.
    /// </summary>
    private static void Validate(ImmutableState s, StampRules rules, Stamp st, RecordingOverlay rec,
        ConcurrentDictionary<(int, int), (ChunkData Data, byte[] Bytes)> baked, Func<int, int, byte[]> baseBytes, List<string> reasons)
    {
        double slopeLimit = Math.Tan(rules.MaxSlopeDeg * Math.PI / 180);
        double maxDelta = 0, worstSlope = 0;
        int wetInInner = 0, wetUnder = 0, steeper = 0, hydro = 0;
        foreach (((int cx, int cz), (ChunkData now, byte[] _)) in baked)
        {
            ChunkData baseData = ChunkCodec.Decode(baseBytes(cx, cz));
            ChunkData prev = s.Chunks.TryGetValue((cx, cz), out ChunkRevision r) ? ChunkCodec.Decode(r.Bytes) : baseData;
            int n = now.CellsPerChunk, pps = n + 1;
            double sp = now.SpacingM;

            if (!SameHydrology(baseData, now))
            {
                hydro++;
            }

            for (int k = 0; k < now.Heights.Length; k++)
            {
                double d = Math.Abs((double)now.Heights[k] - baseData.Heights[k]);
                maxDelta = double.IsNaN(d) ? double.PositiveInfinity : Math.Max(maxDelta, d);
            }

            for (int j = 0; j < n; j++)
            {
                for (int i = 0; i < n; i++)
                {
                    int cell = j * n + i;
                    double x = now.OriginX + (i + 0.5) * sp, z = now.OriginZ + (j + 0.5) * sp;
                    if (now.WetBits is not null && ChunkData.GetBit(now.WetBits, cell))
                    {
                        double d = st.DistanceToInner(x, z);
                        wetInInner += d <= 0 ? 1 : 0;
                        wetUnder += st.WeightAt(d) > 0 ? 1 : 0;
                    }

                    int k00 = j * pps + i, k10 = k00 + 1, k01 = k00 + pps, k11 = k01 + 1;
                    if (now.Heights[k00] == prev.Heights[k00] && now.Heights[k10] == prev.Heights[k10]
                        && now.Heights[k01] == prev.Heights[k01] && now.Heights[k11] == prev.Heights[k11])
                    {
                        continue;
                    }

                    double sNow = CellSlope(now, i, j), sPrev = CellSlope(prev, i, j);
                    if (sNow > slopeLimit && sNow > sPrev + 1e-6)
                    {
                        steeper++;
                        worstSlope = Math.Max(worstSlope, sNow);
                    }
                }
            }
        }

        if (wetInInner > 0)
        {
            reasons.Add($"inner region covers {wetInInner} water cells");
        }

        if (rules.Water == WaterMode.Forbidden && (wetUnder > 0 || rec.MaxWaterLevel > double.NegativeInfinity))
        {
            reasons.Add("water under the stamp (water mode: forbidden)");
        }

        if (rules.Water == WaterMode.Clamp && st.TargetY < rec.MaxWaterLevel + rules.WaterMarginM)
        {
            reasons.Add($"target {st.TargetY:F2} m is below the water level {rec.MaxWaterLevel:F2} m + {rules.WaterMarginM} m");
        }

        if (maxDelta > rules.MaxDeltaM)
        {
            reasons.Add($"height change {maxDelta:F2} m exceeds {rules.MaxDeltaM} m");
        }

        if (steeper > 0)
        {
            reasons.Add($"{steeper} facets made steeper than {rules.MaxSlopeDeg}° (worst {Math.Atan(worstSlope) * 180 / Math.PI:F1}°)");
        }

        if (hydro > 0)
        {
            reasons.Add($"hydrology bytes changed in {hydro} chunks (TERRA contract broken)");
        }
    }

    /// <summary>Steepest of the cell's two collision triangles (|gradient| of each plane), by the stored diagonal (D7).</summary>
    internal static double CellSlope(ChunkData c, int i, int j)
    {
        int n = c.CellsPerChunk, pps = n + 1;
        double s = c.SpacingM;
        double h00 = c.Heights[j * pps + i], h10 = c.Heights[j * pps + i + 1];
        double h01 = c.Heights[(j + 1) * pps + i], h11 = c.Heights[(j + 1) * pps + i + 1];
        static double G(double gx, double gz) => Math.Sqrt(gx * gx + gz * gz);
        if (!ChunkData.GetBit(c.DiagonalBits, j * n + i))
        {
            // (00, 01, 11) and (00, 11, 10)
            return Math.Max(G((h11 - h01) / s, (h01 - h00) / s), G((h10 - h00) / s, (h11 - h10) / s));
        }

        // (00, 01, 10) and (10, 01, 11)
        return Math.Max(G((h10 - h00) / s, (h01 - h00) / s), G((h11 - h01) / s, (h11 - h10) / s));
    }

    /// <summary>
    /// Hydrology unchanged: the same wet bits, and every post that stores a water level (water ≠ its ground) keeps that level.
    /// Dry posts store their ground in the water section (TERRA README §4.2), so they follow the stamped heights by design.
    /// </summary>
    internal static bool SameHydrology(ChunkData prev, ChunkData now)
    {
        if (!SameBytes(prev.WetBits, now.WetBits) || (prev.Water is null) != (now.Water is null))
        {
            return false;
        }

        if (prev.Water is null)
        {
            return true;
        }

        for (int k = 0; k < prev.Water.Length; k++)
        {
            bool levelBefore = BitConverter.SingleToInt32Bits(prev.Water[k]) != BitConverter.SingleToInt32Bits(prev.Heights[k]);
            bool levelNow = BitConverter.SingleToInt32Bits(now.Water[k]) != BitConverter.SingleToInt32Bits(now.Heights[k]);
            if ((levelBefore || levelNow) && BitConverter.SingleToInt32Bits(prev.Water[k]) != BitConverter.SingleToInt32Bits(now.Water[k]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameBytes(byte[] a, byte[] b) => a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);

    private sealed record ImmutableState(IReadOnlyList<Stamp> Stamps, StampRules Rules, Dictionary<(int, int), ChunkRevision> Chunks);
}
