using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using Typhon.Schema.Definition;

namespace Typhon.Engine;

// DatabaseEngine — cluster migration & shadow-entry processing (partial). Extracted from DatabaseEngine.cs for file-size / IDE-analysis reasons;
// behaviour unchanged. Detects and executes intra-archetype cluster migrations discovered during the tick fence, recomputes cluster zone maps,
// and drains shadow / shadow-field index entries. Runs as part of the fence finalize path (see DatabaseEngine.TickFence.cs).
public partial class DatabaseEngine
{
    /// <summary>
    /// Recompute zone maps for all dirty clusters in the dirty bitmap snapshot. Each dirty cluster gets a full min/max scan for each indexed field whose
    /// component was actually written this tick — a field nobody wrote cannot have changed its min/max, so rescanning it reproduces the same two values.
    /// </summary>
    /// <remarks>
    /// The narrowing reuses <see cref="ArchetypeClusterState.FenceWrittenSlots"/> (#559 §4.5), snapshotted by the caller immediately before this call. Without
    /// it an archetype whose indexed field is stable — the common shape: index the classification, scan the value that churns — rescans every dirty cluster
    /// every tick to recompute an identical answer. On the guide sample (20 001 entities, one indexed field the tick systems never touch) that was ~80 % of
    /// the fence's Prep phase.
    /// <para>
    /// Fail-safe by construction: the union is <see cref="ArchetypeClusterState.AllSlotsWritten"/> when any writer did not identify its component, so an
    /// unidentified write rescans everything. The failure direction is redundant work, never a stale zone map.
    /// </para>
    /// <para>
    /// Migration does not rely on this pass — <c>ExecuteMigrations</c> widens the destination zone map directly as it moves each entity (see the
    /// <c>ZoneMap?.Widen(dstChunkId, ...)</c> call below), so a cluster that only gained entities by migration is correct without a rescan here.
    /// </para>
    /// </remarks>
    /// <param name="clusterState">The archetype whose zone maps are being refreshed.</param>
    /// <param name="dirtyBits">One word per cluster chunk id; a non-zero word marks a cluster whose summaries may be stale.</param>
    /// <param name="clusterAccessor">
    /// The caller's OPEN accessor on <see cref="ArchetypeClusterState.ClusterSegment"/>, or <c>default</c> when the archetype is pure-Transient and has no
    /// cluster segment to accessorise. See the remarks on <see cref="ProcessClusterShadowEntries"/> for why this is threaded in rather than rented here.
    /// </param>
    private void RecomputeClusterZoneMaps(ArchetypeClusterState clusterState, long[] dirtyBits, ref ChunkAccessor<PersistentStore> clusterAccessor)
    {
        BeginZoneMapTick(clusterState);
        RecomputeClusterZoneMapsRange(clusterState, dirtyBits, ref clusterAccessor, 0, dirtyBits.Length);
    }

    /// <summary>Advances the zone-map exact-pass rotation once for this tick and publishes the phase every slice reads (#886 lead D).</summary>
    private static void BeginZoneMapTick(ArchetypeClusterState clusterState)
        => clusterState.ZoneMapRetightenPhase = (int)(Interlocked.Increment(ref clusterState.ZoneMapRetightenTick) & (ZoneMapRetightenPeriod - 1));

    /// <inheritdoc cref="RecomputeClusterZoneMaps"/>
    /// <remarks>The <c>[firstWord, firstWord + wordCount)</c> range is the slice's; the rotation phase must already have been published by
    /// <see cref="BeginZoneMapTick"/> — this method never advances it, or W slices would rotate the exact pass W times too fast.</remarks>
    private void RecomputeClusterZoneMapsRange(ArchetypeClusterState clusterState, long[] dirtyBits, ref ChunkAccessor<PersistentStore> clusterAccessor,
        int firstWord, int wordCount)
    {
        // Nothing durable-or-indexed was written this tick ⇒ every zone map still describes its cluster exactly. Bail before touching anything.
        var writtenSlots = clusterState.FenceWrittenSlots;
        if (writtenSlots == 0)
        {
            return;
        }

        var pureTransient = clusterState.ClusterSegment == null;

        if (HasZoneMaps(clusterState.IndexSlots))
        {
            Debug.Assert(!pureTransient, "a pure-Transient archetype cannot own PersistentStore-backed index slots");
            RecomputeZoneMapsForHome(clusterState, dirtyBits, writtenSlots, clusterState.IndexSlots, clusterState.ClusterSegment, ref clusterAccessor,
                ref clusterAccessor, firstWord, wordCount);
        }

        if (HasZoneMaps(clusterState.TransientIndexSlots))
        {
            var transientAccessor = clusterState.TransientSegment.CreateChunkAccessor();
            try
            {
                if (pureTransient)
                {
                    RecomputeZoneMapsForHome(clusterState, dirtyBits, writtenSlots, clusterState.TransientIndexSlots, clusterState.TransientSegment,
                        ref transientAccessor, ref transientAccessor, firstWord, wordCount);
                }
                else
                {
                    RecomputeZoneMapsForHome(clusterState, dirtyBits, writtenSlots, clusterState.TransientIndexSlots, clusterState.ClusterSegment,
                        ref clusterAccessor, ref transientAccessor, firstWord, wordCount);
                }
            }
            finally
            {
                transientAccessor.Dispose();
            }
        }
    }

    /// <summary>True when any field in <paramref name="ixSlots"/> carries a zone map. Null-safe; also false for a home whose only indexed fields are
    /// <c>String64</c>, which get none.</summary>
    private static bool HasZoneMaps<TStore>(ClusterIndexSlot<TStore>[] ixSlots) where TStore : struct, IPageStore
    {
        if (ixSlots == null)
        {
            return false;
        }

        for (var s = 0; s < ixSlots.Length; s++)
        {
            for (var f = 0; f < ixSlots[s].Fields.Length; f++)
            {
                if (ixSlots[s].Fields[f].ZoneMap != null)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// How often a cluster's zone map is re-derived exactly rather than widened. Power of two so the rotation is a mask.
    /// </summary>
    /// <remarks>
    /// 16 ticks is ~0.27 s at 60 Hz. The cost of a larger value is selectivity: a bound stays as wide as the widest key any entity held since the last exact
    /// pass, so a cluster whose extreme entity left keeps that entity's key in its range until its turn comes round. The cost of a smaller one is the scan
    /// this whole path exists to avoid. Nothing depends on the exact figure — it is a knob, and the shape of the trade is monotone in both directions.
    /// </remarks>
    private const int ZoneMapRetightenPeriod = 16;

    /// <summary>
    /// Recomputes one index home's zone maps over the dirty clusters. Same three-store split as <see cref="ProcessClusterShadowEntries"/>: the occupancy word
    /// comes from <paramref name="primaryAccessor"/>, the component column from <paramref name="dataAccessor"/>, and they are the same accessor for every home
    /// except a Transient slot on a mixed archetype.
    /// </summary>
    /// <remarks>
    /// Allocation guard reads <paramref name="primarySegment"/> — the segment the dirty bits are indexed against. Chunk ids are lockstep across the two
    /// segments, so one guard covers both.
    /// </remarks>
    private static unsafe void RecomputeZoneMapsForHome<TIdx, TPrimary, TData>(ArchetypeClusterState clusterState, long[] dirtyBits, int writtenSlots,
        ClusterIndexSlot<TIdx>[] ixSlots, ChunkBasedSegment<TPrimary> primarySegment, ref ChunkAccessor<TPrimary> primaryAccessor,
        ref ChunkAccessor<TData> dataAccessor, int firstWord, int wordCount)
        where TIdx : struct, IPageStore
        where TPrimary : struct, IPageStore
        where TData : struct, IPageStore
    {
        // Field-outer, cluster-inner (#886 lead D): one shared acquire of the zone map's grow latch per field per call, not one per (cluster × field).
        // Under a sliced Prep the per-write acquire was a CAS on one padded word per field from eight cores at once — ~4 000 bounces a tick — and the
        // step's CPU tripled. The addresses are re-resolved per field, which is an accessor window hit; the latch was the cost.
        var retightenPhase = clusterState.ZoneMapRetightenPhase;
        var end = Math.Min(dirtyBits.Length, firstWord + wordCount);
        for (var s = 0; s < ixSlots.Length; s++)
        {
            ref var ixSlot = ref ixSlots[s];
            if ((writtenSlots & (1 << ixSlot.Slot)) == 0)
            {
                continue;
            }

            for (var f = 0; f < ixSlot.Fields.Length; f++)
            {
                var zoneMap = ixSlot.Fields[f].ZoneMap;
                if (zoneMap == null)
                {
                    continue;
                }

                var fieldOffset = ixSlot.Fields[f].FieldOffset;
                var store = zoneMap.BeginBatch(end);
                try
                {
                    for (var wordIdx = firstWord; wordIdx < end; wordIdx++)
                    {
                        if (dirtyBits[wordIdx] == 0)
                        {
                            continue;
                        }

                        var clusterChunkId = wordIdx;
                        if (clusterChunkId == 0 || !primarySegment.IsChunkAllocated(clusterChunkId))
                        {
                            continue;
                        }

                        var primaryBase = primaryAccessor.GetChunkAddress(clusterChunkId);
                        var dataBase = dataAccessor.GetChunkAddress(clusterChunkId);
                        var exactPass = ((clusterChunkId + retightenPhase) & (ZoneMapRetightenPeriod - 1)) == 0;
                        if (exactPass)
                        {
                            zoneMap.RecomputeInto(store, clusterChunkId, primaryBase, dataBase, clusterState.Layout, ixSlot.Slot, fieldOffset);
                        }
                        else
                        {
                            zoneMap.WidenMaskedInto(store, clusterChunkId, (ulong)dirtyBits[wordIdx], dataBase, clusterState.Layout, ixSlot.Slot, fieldOffset);
                        }
                    }
                }
                finally
                {
                    zoneMap.EndBatch();
                }
            }
        }
    }

    private unsafe void DetectClusterMigrations(ArchetypeClusterState clusterState, ArchetypeEngineState engineState, ushort archetypeId, long[] dirtyBits,
        ref ChunkAccessor<PersistentStore> clusterAccessor)
    {
        clusterState.EnsurePendingMigrationCapacityForTick();

        // A null <paramref name="dirtyBits"/> means "this archetype has no change list this tick", which is the barrier-only clean branch (#939): step (a)
        // is the whole of detection there, so there is nothing to size a word range against and the range is empty by construction.
        DetectClusterMigrationsRange(clusterState, engineState, archetypeId, dirtyBits, ref clusterAccessor, 0, dirtyBits?.Length ?? 0, null);
    }

    /// <summary>
    /// Step (a) of detection: the crossings <c>ClusterRef.WriteSpatial</c> already flagged at write time
    /// (<see cref="ArchetypeClusterState.ClusterMigrationPendingSlots"/>), appended to the shared queue in ascending cluster order. Serial — the
    /// unsliced detector calls it first, the sliced Prep's head calls it once before the slices; a slice never does.
    /// </summary>
    /// <remarks>
    /// <para><b>The flag says WHICH slot moved; the position says WHERE it is.</b> The barrier records a per-cluster destination computed from the value
    /// it was handed, and nothing un-flags a slot: an entity written out of its cell and back within one tick, or a slot two writes carried to two
    /// different cells, still carries the first destination at the fence. Executing it moves an entity into a cell it is not in — silently, every
    /// counter balancing (CC-02). The same goes for a write that reaches a spawn's slot inside the claim-to-data window the spawn commit still has
    /// (see <c>NoteClusterBorn</c>'s "known residual"): the writer flags a crossing from ITS value, the spawn's own position then lands, and the flag
    /// describes an entity that never existed. <c>ClusterPlacementTests.ConcurrentSpawnsAndBoundGrowthKeepClustersInTheirCell</c> reached that one in
    /// about one cold run in ten; <c>ClusterMigrationTests.WriteSpatial_CrossAndReturnInOneTick_StaysInItsCell</c> reaches the first with two writes.</para>
    /// <para>So the drain re-reads the slot's field and decides exactly as the legacy scan does — exited with the hysteresis margin, then the cell the
    /// centre resolves to — and the recorded key is at most a hint. One field read per flagged slot, against the migration it would otherwise
    /// mis-execute. A flag whose entity is home is dropped and counted in <see cref="ArchetypeClusterState.LastTickStaleFlagsDropped"/>.</para>
    /// </remarks>
    private static unsafe void DrainPreFlaggedMigrations(ArchetypeClusterState clusterState, ushort archetypeId, ref ChunkAccessor<PersistentStore> clusterAccessor,
        ref int migrationsQueuedCount, ref int clustersTouched)
    {
        var processBitmap = clusterState.ClusterProcessBitmap;
        var migrationPending = clusterState.ClusterMigrationPendingSlots;
        if (processBitmap == null || migrationPending == null)
        {
            return;
        }

        if (clusterState.ClusterMigrationTakenSlots.Length < migrationPending.Length)
        {
            clusterState.ClusterMigrationTakenSlots = new ulong[migrationPending.Length];
        }

        var taken = clusterState.ClusterMigrationTakenSlots;

        ref var ss = ref clusterState.SpatialSlot;
        var layout = clusterState.Layout;
        var compSize = layout.ComponentSize(ss.Slot);
        var compOffset = layout.ComponentOffset(ss.Slot);
        var fieldType = ss.FieldInfo.FieldType;
        var is3D = fieldType.Is3D();
        // The frame of the realm the current cluster is in (Realms SP-3), re-resolved only when that realm changes — never with one realm.
        RealmArchetypeSpatial realmSpatial = null;
        SpatialGrid grid = null;
        ref readonly var cfg = ref Unsafe.NullRef<SpatialGridConfig>();
        double cellSize = 0, hysteresisMargin = 0;
        var staleDropped = 0;
        var jumps = 0;
        var clamped = 0;
        // Rides the realm-change branch this loop already takes to reload its grid and hysteresis margin (#1083).
        var fold = default(RealmFold);
        var realmChanges = 0;
        var keyed = ss.HasRealmKey;

        for (var wordIdx = 0; wordIdx < processBitmap.Length; wordIdx++)
        {
            var word = processBitmap[wordIdx];
            if (word == 0)
            {
                continue;
            }

            while (word != 0)
            {
                var chunkId = (wordIdx << 6) + BitOperations.TrailingZeroCount((ulong)word);
                word &= word - 1;
                if (chunkId >= migrationPending.Length)
                {
                    continue;
                }

                // TAKEN, not read: the bits are zeroed in the same atomic step, so a slot another thread flags from here on — a transaction committing
                // while this fence runs — stays flagged for the next fence instead of being wiped by this one's clear, unseen (CC-02).
                var slotMask = Interlocked.Exchange(ref migrationPending[chunkId], 0UL);
                if (slotMask == 0)
                {
                    continue;
                }

                // What step (b)'s scan skips as handled: it used to read the pending mask itself, which is zero now.
                taken[chunkId] |= slotMask;

                var clusterRealm = clusterState.SpatialOfCluster(chunkId);
                if (!ReferenceEquals(clusterRealm, realmSpatial))
                {
                    fold.Switch(clusterRealm);
                    realmSpatial = clusterRealm;
                    grid = realmSpatial.Grid;
                    cfg = ref grid.Config;
                    cellSize = cfg.CellSize;
                    hysteresisMargin = cellSize * cfg.MigrationHysteresisRatio;
                }

                var currentCellKey = clusterState.ClusterCellMap[chunkId];
                if (currentCellKey < 0)
                {
                    continue;
                }

                clustersTouched++;
                var clusterBase = clusterAccessor.GetChunkAddress(chunkId);
                var (cx, cy, cz) = grid.CellKeyToCoords(currentCellKey);
                var curCellMinX = cfg.WorldMin.X + cx * cellSize;
                var curCellMinY = cfg.WorldMin.Y + cy * cellSize;
                var curCellMinZ = cfg.WorldMin.Z + cz * cellSize;
                while (slotMask != 0)
                {
                    var slotIndex = BitOperations.TrailingZeroCount(slotMask);
                    slotMask &= slotMask - 1;
                    var fieldPtr = clusterBase + compOffset + slotIndex * compSize + ss.FieldOffset;
                    SpatialGrid.ReadSpatialCenter3D(fieldPtr, fieldType, out var posX, out var posY, out var posZ);

                    // Realms C4: the realm first. A changed key is a mandatory crossing into the new realm's cell, whatever the hysteresis band (RM-03);
                    // an invalid one is reverted to this cluster's realm (D-2) and the slot then tested as an ordinary move.
                    if (keyed)
                    {
                        var clusterRealmId = grid.Realm.Value;
                        var slotRealm = clusterState.ResolveSlotRealmAtFence(clusterBase, chunkId, slotIndex, clusterRealmId);
                        if (slotRealm != clusterRealmId)
                        {
                            var realmDest = clusterState.GridOfRealm(slotRealm).WorldToCellKey(posX, posY, posZ);
                            migrationsQueuedCount++;
                            realmChanges++;
                            clusterState.EnqueueMigration(chunkId, slotIndex, slotRealm, realmDest);
                            continue;
                        }
                    }

                    var exited = posX < curCellMinX - hysteresisMargin || posX > curCellMinX + cellSize + hysteresisMargin
                                 || posY < curCellMinY - hysteresisMargin || posY > curCellMinY + cellSize + hysteresisMargin
                                 || posZ < curCellMinZ - hysteresisMargin || posZ > curCellMinZ + cellSize + hysteresisMargin;
                    var destCellKey = exited ? grid.WorldToCellKey(posX, posY, posZ) : currentCellKey;
                    if (destCellKey == currentCellKey)
                    {
                        staleDropped++;
                        fold.T.StaleFlagsDropped++;
                        continue;
                    }

                    migrationsQueuedCount++;
                    var (dx, dy, dz) = grid.CellKeyToCoords(destCellKey);
                    var isJump = SpatialGrid.IsJump(cx, cy, cz, dx, dy, dz);
                    var isClamped = grid.IsClampedPoint(posX, posY, posZ, is3D);
                    jumps += isJump ? 1 : 0;
                    clamped += isClamped ? 1 : 0;
                    fold.T.JumpCrossings += isJump ? 1 : 0;
                    fold.T.ClampedDestinations += isClamped ? 1 : 0;
                    TyphonEvent.EmitSpatialClusterMigrationDetect(archetypeId, chunkId, currentCellKey, destCellKey);
                    clusterState.EnqueueMigration(chunkId, slotIndex, grid.Realm.Value, destCellKey);
                    TyphonEvent.EmitSpatialClusterMigrationQueue(archetypeId, chunkId,
                        (ushort)Math.Min(clusterState.PendingMigrationCount, ushort.MaxValue));
                }
            }
        }

        clusterState.LastTickStaleFlagsDropped = staleDropped;
        fold.Flush();
        AddCrossingClassification(clusterState, jumps, clamped);
        if (realmChanges != 0)
        {
            Interlocked.Add(ref clusterState.LastTickRealmChanges, realmChanges);
        }
    }

    /// <summary>
    /// Publish one producer call's #910 T0 counts. One atomic per call rather than per crossing: Prep slices file crossings concurrently, and the reset at
    /// the top of the fence is ordered against them by the phase barrier, the same arrangement as <c>PrepSliceHysteresisAbsorbed</c>.
    /// </summary>
    private static void AddCrossingClassification(ArchetypeClusterState clusterState, int jumps, int clamped)
    {
        if (jumps != 0)
        {
            Interlocked.Add(ref clusterState.LastTickJumpCrossings, jumps);
        }

        if (clamped != 0)
        {
            Interlocked.Add(ref clusterState.LastTickClampedDestinations, clamped);
        }
    }

    /// <inheritdoc cref="DetectClusterMigrations"/>
    // firstWord: First dirty-bitmap word this call owns (#886 lead D: a Prep slice detects only its own clusters).
    // wordCount: Width of the owned range, in words.
    // sink: Where a slice files its crossings — slice-private, concatenated by the tail in slice order. <c>null</c> appends to the shared
    // queue directly, which is the unsliced path and the only one allowed to grow it.
    private unsafe void DetectClusterMigrationsRange(ArchetypeClusterState clusterState, ArchetypeEngineState engineState, ushort archetypeId, long[] dirtyBits,
        ref ChunkAccessor<PersistentStore> clusterAccessor, int firstWord, int wordCount, List<MigrationRequest> sink)
    {
        // Hybrid migration detection:
        //   (a) Drain pre-flagged migrations from ClusterMigrationPendingSlots (set by WriteSpatial at write time — sparse, near-zero cost).
        //   (b) Fall back to the legacy scan over dirtyBits for slots the barrier didn't cover (legacy writers: Transaction.OpenMut + Write — the MVCC commit
        //       path doesn't go through WriteSpatial yet). Each cluster's pre-flagged slot mask is used to skip already-handled slots in the scan, so the two
        //       paths don't double-enqueue.
        //
        // For AntHill (all writes through WriteSpatial), step (b)'s per-slot work is fully masked out — the loop body becomes a popcount-and-skip,
        // which is fast even at 100k entities.

        // The span's slot count changes meaning for a barrier-only clean tick as of #939, and the change is deliberate: it used to be the popcount of the
        // occupancy words Prep had just written into a synthetic change list, and is now 0, because there is no longer a list and nothing is scanned. The
        // field means "slots this call iterated", which is honest in both readings — but a trace spanning the commit will show it fall to zero for those
        // archetypes without their workload having changed.
        var scanSlotCount = 0;
        if (dirtyBits != null && TelemetryConfig.SpatialClusterMigrationDetectActive)
        {
            var scanEnd = Math.Min(dirtyBits.Length, firstWord + wordCount);
            for (var wi = firstWord; wi < scanEnd; wi++)
            {
                scanSlotCount += BitOperations.PopCount((ulong)dirtyBits[wi]);
            }
        }
        var detectScanSpan = TyphonEvent.BeginSpatialClusterMigrationDetectScan(archetypeId, scanSlotCount);
        try
        {
            var migrationsQueuedCount = 0;
            var hysteresisAbsorbedCount = 0;
            // Same discipline as the arm above: the realm-change branch already reloads cell size and the hysteresis margin, so the fold costs it nothing.
            var fold = default(RealmFold);
            var clustersTouched = 0;
            var jumps = 0;
            var clamped = 0;

            // ─── Step (a): drain WriteSpatial-flagged migrations ───
            //
            // Whole-bitmap and serial by shape: it walks ClusterProcessBitmap end to end and appends to the shared queue. A Prep slice therefore never runs
            // it — the head does, once, before the slices (#886): the queue then reads step (a) first and the slices' step (b) after, which is the order
            // the unsliced detector produces. Running it per slice would have appended W copies of every pre-flagged request through the unsynchronised
            // EnqueueMigration, and CR-05's guard is Debug-only.
            if (sink == null)
            {
                DrainPreFlaggedMigrations(clusterState, archetypeId, ref clusterAccessor, ref migrationsQueuedCount, ref clustersTouched);
            }

            // ─── Step (b): legacy scan over dirtyBits for slots not covered by step (a) ───
            // Skipped entirely when SpatialBarrierOnly — every spatial write on such an archetype raises the write-time flags step (a) drains (WriteSpatial,
            // EntityRefMut.Set, Teleport, the Commit publish), so step (a) is exhaustive.
            //
            // A null change list means the same thing said the other way round (#939): the clean branch builds none for a barrier-only archetype, because
            // this is the guard it would have been built for. Asserted rather than merely tolerated — any OTHER archetype arriving without one would skip
            // step (b) silently, which is a crossing never detected rather than a crash.
            Debug.Assert(dirtyBits != null || clusterState.SpatialBarrierOnly,
                "a null change list is only meaningful on a barrier-only archetype, whose spatial writes all raise write-time flags");

            // Deliberately NOT `|| dirtyBits == null`. In every state the assert above permits, null implies SpatialBarrierOnly and the test below has already
            // fired, so the extra disjunct is dead — it becomes live only in the state the assert FORBIDS, and there it would turn a Release
            // NullReferenceException into a silently skipped step (b): one crossing never detected, which is exactly the [fatal][silent] outcome MD-02 names.
            // A Debug-only assert paired with Release silence is the wrong pairing for a silent-fatal rule; let it throw.
            if (clusterState.SpatialBarrierOnly)
            {
                // This branch contributes NOTHING to the absorbed count, and must not pretend otherwise. The local's only ++ is in step (b) below, which this
                // branch returns before reaching, so it is provably zero here — writing it to the field or the span would be arithmetic that reads as if it
                // did something. On the barrier-only path the count is produced at write time by ArchetypeClusterState.MaybeFlagMigration and already drained
                // into LastTickHysteresisAbsorbedCount by PrepareArchetypeFence, so THAT is the truthful value for the span to report (#872).
                Debug.Assert(hysteresisAbsorbedCount == 0,
                    "step (a) has started counting absorbed crossings — fold it into the drain in PrepareArchetypeFence instead of dropping it here");
                detectScanSpan.MigrationsQueued = migrationsQueuedCount;
                detectScanSpan.HysteresisAbsorbed = clusterState.LastTickHysteresisAbsorbedCount;
                detectScanSpan.ClustersTouched = clustersTouched;
                return;
            }

            ref var ss = ref clusterState.SpatialSlot;
            var layout = clusterState.Layout;
            var compSlot = ss.Slot;
            var compSize = layout.ComponentSize(compSlot);
            var compOffset = layout.ComponentOffset(compSlot);
            var clusterCellMap = clusterState.ClusterCellMap;
            var clusterRealmMap = clusterState.ClusterRealmMap;
            var fieldType = ss.FieldInfo.FieldType;
            var is3D = fieldType.Is3D();

            // The cluster's realm's grid, reloaded only when the realm changes from one dirty cluster to the next (Realms C1): a cell key is a key of ONE
            // realm's grid, so the exit test and the destination key must both be that grid's. With one realm this loads once.
            var frameRealm = -1;
            SpatialGrid grid = null;
            double cellSize = 0d, worldMinX = 0d, worldMinY = 0d, worldMinZ = 0d, hysteresisMargin = 0d;
            var keyed = ss.HasRealmKey;
            var realmChanges = 0;

            var end = Math.Min(dirtyBits.Length, firstWord + wordCount);
            for (var wordIdx = firstWord; wordIdx < end; wordIdx++)
            {
                var word = dirtyBits[wordIdx];
                if (word == 0)
                {
                    continue;
                }

                var clusterChunkId = wordIdx;
                // Mask out slots already handled by step (a) — what its drain took, since it zeroes the pending mask as it reads it.
                var takenSlots = clusterState.ClusterMigrationTakenSlots;
                var handledMask = clusterChunkId < takenSlots.Length ? takenSlots[clusterChunkId] : 0UL;
                var effective = (ulong)word & ~handledMask;
                if (effective == 0)
                {
                    continue;
                }

                var clusterBase = clusterAccessor.GetChunkAddress(clusterChunkId);
                var currentCellKey = clusterCellMap[clusterChunkId];
                if (currentCellKey < 0)
                {
                    continue;
                }

                var clusterRealm = clusterRealmMap[clusterChunkId];
                if (clusterRealm != frameRealm)
                {
                    fold.Switch(clusterState.RealmSpatial[clusterRealm]);
                    frameRealm = clusterRealm;
                    grid = clusterState.RealmSpatial[clusterRealm].Grid;
                    ref readonly var cfg = ref grid.Config;
                    cellSize = cfg.CellSize;
                    worldMinX = cfg.WorldMin.X;
                    worldMinY = cfg.WorldMin.Y;
                    worldMinZ = cfg.WorldMin.Z;
                    hysteresisMargin = cellSize * cfg.MigrationHysteresisRatio;
                }

                var (cx, cy, cz) = grid.CellKeyToCoords(currentCellKey);
                var curCellMinX = worldMinX + cx * cellSize;
                var curCellMinY = worldMinY + cy * cellSize;
                var curCellMinZ = worldMinZ + cz * cellSize;
                var curCellMaxX = curCellMinX + cellSize;
                var curCellMaxY = curCellMinY + cellSize;
                var curCellMaxZ = curCellMinZ + cellSize;
                clustersTouched++;

                var remaining = effective;
                while (remaining != 0)
                {
                    var slotIndex = BitOperations.TrailingZeroCount(remaining);
                    remaining &= remaining - 1;
                    var entityPK = *(long*)(clusterBase + layout.EntityIdsOffset + slotIndex * 8);
                    var fieldPtr = clusterBase + compOffset + slotIndex * compSize + ss.FieldOffset;
                    SpatialGrid.ReadSpatialCenter3D(fieldPtr, fieldType, out var posX, out var posY, out var posZ);
                    if (!double.IsFinite(posX) || !double.IsFinite(posY) || !double.IsFinite(posZ))
                    {
                        throw new InvalidOperationException(
                            $"Non-finite position on spatial entity: entityId=0x{entityPK:X16}, clusterChunkId={clusterChunkId}, slotIndex={slotIndex}, "
                            + $"position=({posX}, {posY}, {posZ}).");
                    }

                    // Realms C4, as in the pre-flagged drain: a changed key (an OpenMut write, which the barrier never saw) crosses into the new realm
                    // whatever the band says; an invalid one is reverted (D-2).
                    if (keyed)
                    {
                        var slotRealm = clusterState.ResolveSlotRealmAtFence(clusterBase, clusterChunkId, slotIndex, (ushort)frameRealm);
                        if (slotRealm != frameRealm)
                        {
                            var realmDest = clusterState.GridOfRealm(slotRealm).WorldToCellKey(posX, posY, posZ);
                            migrationsQueuedCount++;
                            realmChanges++;
                            if (sink != null)
                            {
                                sink.Add(new MigrationRequest(clusterChunkId, slotIndex, slotRealm, realmDest));
                            }
                            else
                            {
                                clusterState.EnqueueMigration(clusterChunkId, slotIndex, slotRealm, realmDest);
                            }

                            continue;
                        }
                    }
                    var exited = posX < curCellMinX - hysteresisMargin
                                 || posX > curCellMaxX + hysteresisMargin
                                 || posY < curCellMinY - hysteresisMargin
                                 || posY > curCellMaxY + hysteresisMargin
                                 || posZ < curCellMinZ - hysteresisMargin
                                 || posZ > curCellMaxZ + hysteresisMargin;
                    if (exited)
                    {
                        var newCellKey = grid.WorldToCellKey(posX, posY, posZ);
                        if (newCellKey != currentCellKey)
                        {
                            migrationsQueuedCount++;
                            var (dx, dy, dz) = grid.CellKeyToCoords(newCellKey);
                            var isJump = SpatialGrid.IsJump(cx, cy, cz, dx, dy, dz);
                            var isClamped = grid.IsClampedPoint(posX, posY, posZ, is3D);
                            jumps += isJump ? 1 : 0;
                            clamped += isClamped ? 1 : 0;
                            fold.T.JumpCrossings += isJump ? 1 : 0;
                            fold.T.ClampedDestinations += isClamped ? 1 : 0;
                            TyphonEvent.EmitSpatialClusterMigrationDetect(archetypeId, clusterChunkId, currentCellKey, newCellKey);
                            if (sink != null)
                            {
                                sink.Add(new MigrationRequest(clusterChunkId, slotIndex, grid.Realm.Value, newCellKey));
                            }
                            else
                            {
                                clusterState.EnqueueMigration(clusterChunkId, slotIndex, grid.Realm.Value, newCellKey);
                            }

                            TyphonEvent.EmitSpatialClusterMigrationQueue(archetypeId, clusterChunkId,
                                (ushort)Math.Min(sink?.Count ?? clusterState.PendingMigrationCount, ushort.MaxValue));
                        }
                    }
                    else if (   posX < curCellMinX || posX > curCellMaxX
                             || posY < curCellMinY || posY > curCellMaxY
                             || posZ < curCellMinZ || posZ > curCellMaxZ)
                    {
                        hysteresisAbsorbedCount++;
                        if (TelemetryConfig.SpatialClusterMigrationHysteresisActive)
                        {
                            var ex = posX < curCellMinX ? (curCellMinX - posX) : (posX > curCellMaxX ? (posX - curCellMaxX) : 0f);
                            var ey = posY < curCellMinY ? (curCellMinY - posY) : (posY > curCellMaxY ? (posY - curCellMaxY) : 0f);
                            var ez = posZ < curCellMinZ ? (curCellMinZ - posZ) : (posZ > curCellMaxZ ? (posZ - curCellMaxZ) : 0f);
                            TyphonEvent.EmitSpatialClusterMigrationHysteresis(archetypeId, clusterChunkId, (float)((ex * ex) + (ey * ey) + (ez * ez)));
                        }
                    }
                }
            }

            // This is the ONLY producer of the absorbed count on the non-barrier path, and the mirror image of the branch above: here the scan counts and the
            // live write-time accumulator is the one that stays zero. `+=` rather than `=` so the two compose instead of one clobbering the other — the fence
            // has already drained the live value into this field by the time we get here, and a `=` would silently discard it if an archetype ever produced
            // both. Exactly one of the two is non-zero for a given archetype today; the Debug.Assert above is what says so out loud.
            if (sink != null)
            {
                Interlocked.Add(ref clusterState.PrepSliceHysteresisAbsorbed, hysteresisAbsorbedCount);
            }
            else
            {
                clusterState.LastTickHysteresisAbsorbedCount += hysteresisAbsorbedCount;
                clusterState.TotalHysteresisAbsorbedCount += hysteresisAbsorbedCount;
            }

            fold.Flush();
            AddCrossingClassification(clusterState, jumps, clamped);
            if (realmChanges != 0)
            {
                Interlocked.Add(ref clusterState.LastTickRealmChanges, realmChanges);
            }

            detectScanSpan.MigrationsQueued = migrationsQueuedCount;
            detectScanSpan.HysteresisAbsorbed = sink != null ? hysteresisAbsorbedCount : clusterState.LastTickHysteresisAbsorbedCount;
            detectScanSpan.ClustersTouched = clustersTouched;
        }
        finally
        {
            detectScanSpan.Dispose();
        }
    }

    /// <summary>
    /// The inline per-entity location updater, used when the batch is too small for bucket runs to exist.
    /// </summary>
    /// <remarks>
    /// Reads the record's own BornTSN/DiedTSN back out under the same bucket write lock that performs the patch, exactly as
    /// <see cref="ClusterLocationBulkUpdater"/> does for the staged path — the H1 fold needs them at that instant, not from a later lookup.
    /// </remarks>
    private unsafe struct ClusterLocationInlineUpdater : IRawValueUpdater
    {
        private readonly int _chunkId;
        private readonly byte _slotIndex;

        public ClusterLocationInlineUpdater(int chunkId, byte slotIndex)
        {
            _chunkId = chunkId;
            _slotIndex = slotIndex;
        }

        public long ObservedBornTsn;

        public long ObservedDiedTsn;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Update(byte* valueBytes)
        {
            ref var header = ref ClusterEntityRecordAccessor.GetHeader(valueBytes);
            ObservedBornTsn = header.BornTSN;
            ObservedDiedTsn = header.DiedTSN;
            ClusterEntityRecordAccessor.SetClusterChunkId(valueBytes, _chunkId);
            ClusterEntityRecordAccessor.SetSlotIndex(valueBytes, _slotIndex);
        }
    }

    // ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
    // #926 — the Migrate phase's zone-map batches.
    //
    // ZoneMapArray.Widen takes the archetype-wide grow latch shared and releases it, so the pre-#926 Migrate loop issued two locked read-modify-writes on ONE
    // word per migrant per indexed field. A shared acquire still takes the line exclusive; eight workers draining ten thousand migrations bounced that word
    // between cores tens of thousands of times under no logical contention. #886 measured and fixed exactly this on the Prep path and left the batched API
    // behind; this is the Migrate path finally using it. Rule MD-03.
    // ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// The stores this thread's open zone-map batches write into, indexed by the running field id the migrant loop computes.
    /// </summary>
    /// <remarks>
    /// <b>Thread-static rather than pooled or passed:</b> a Migrate slice runs wholly on one worker thread, so there is nothing to share and nothing to
    /// synchronise; the array is grown once per thread and reused for every slice that thread ever runs, which is what keeps the batching allocation-free on
    /// the hot path. It is only ever read between <see cref="OpenZoneMapBatches"/> and <see cref="CloseZoneMapBatches"/> in the same call.
    /// </remarks>
    [ThreadStatic]
    private static ZoneMapArray.Store[] _zoneBatchStores;

    /// <summary>Opens one zone-map batch per indexed field and returns how many field slots <see cref="_zoneBatchStores"/> now describes.</summary>
    /// <remarks>
    /// Returns 0 — every write falling back to the per-write form — when the archetype has no indexed fields or when the A/B toggle is off. A field without
    /// a zone map still consumes its slot, because the migrant loop's field id counts fields and not zone maps; that slot holds null and the call site reads
    /// it as "no batch".
    /// </remarks>
    private static int OpenZoneMapBatches(ArchetypeClusterState clusterState)
    {
        if (clusterState.IndexSlots == null || !ArchetypeClusterState.BatchMigrateZoneMaps)
        {
            return 0;
        }

        // THE SERIAL FENCE DOES NOT BATCH, and this is a correctness gate rather than a tuning one.
        //
        // Batching exists to stop W workers taking one archetype-wide latch per migrant. A serial fence has one writer and no contention to amortise, so it
        // gains nothing — and it LOSES: holding a batch means holding the grow latch shared, and a destination past the pinned store then has nowhere to go.
        // The parallel path answers that with a fence failure, which it can afford because its pre-size makes it unreachable. The serial path cannot throw
        // over something the pre-size concedes can happen (PreSizeArchetypeFence keeps a growth safety net for exactly this on the sibling arrays), so it
        // must be able to fall back to the growing `Widen` — and that fallback deadlocks against the batch's own shared count if a batch is open, because
        // the shared counter is not per-thread. Not opening one at all is the fix; AC-4's "serial unchanged" is then literally true.
        if (!ArchetypeClusterState.InMigrateSlice)
        {
            return 0;
        }


        var fieldCount = 0;
        for (var s = 0; s < clusterState.IndexSlots.Length; s++)
        {
            fieldCount += clusterState.IndexSlots[s].Fields.Length;
        }

        for (var s = 0; clusterState.TransientIndexSlots != null && s < clusterState.TransientIndexSlots.Length; s++)
        {
            fieldCount += clusterState.TransientIndexSlots[s].Fields.Length;
        }

        if (fieldCount == 0)
        {
            return 0;
        }

        var stores = _zoneBatchStores;
        if (stores == null || stores.Length < fieldCount)
        {
            stores = new ZoneMapArray.Store[Math.Max(fieldCount, 8)];
            _zoneBatchStores = stores;
        }

        // Unwinds its own partial work. A latch leaked here is worse than a leaked ring slot or accessor: it is not reclaimed at any later point, so every
        // future grower on that map waits on it forever — a recoverable exception turned into a permanent hang.
        var fieldId = 0;
        try
        {
            BeginZoneMapBatches(clusterState.IndexSlots, stores, ref fieldId);
            BeginZoneMapBatches(clusterState.TransientIndexSlots, stores, ref fieldId);
        }
        catch
        {
            CloseZoneMapBatches(clusterState, fieldId);
            throw;
        }

        return fieldCount;
    }

    private static void BeginZoneMapBatches<TStore>(ClusterIndexSlot<TStore>[] ixSlots, ZoneMapArray.Store[] stores, ref int fieldId) where TStore : struct, IPageStore
    {
        for (var s = 0; ixSlots != null && s < ixSlots.Length; s++)
        {
            ref var ixSlot = ref ixSlots[s];
            for (var f = 0; f < ixSlot.Fields.Length; f++, fieldId++)
            {
                // BeginBatchAtCapacity, not BeginBatch: the growing form would replace the store under sibling workers that already hold batches on the
                // same field, which is the MD-02 abandonment ZoneMapArray.Grow refuses. Coverage comes from PreSizeArchetypeFence instead.
                stores[fieldId] = ixSlot.Fields[f].ZoneMap?.BeginBatchAtCapacity();
            }
        }
    }

    /// <summary>Releases every batch <see cref="OpenZoneMapBatches"/> opened, and drops the store references so a stale one cannot be written through.</summary>
    private static void CloseZoneMapBatches(ArchetypeClusterState clusterState, int fieldCount)
    {
        if (fieldCount == 0)
        {
            return;
        }

        var fieldId = 0;
        EndZoneMapBatches(clusterState.IndexSlots, _zoneBatchStores, fieldCount, ref fieldId);
        EndZoneMapBatches(clusterState.TransientIndexSlots, _zoneBatchStores, fieldCount, ref fieldId);
    }

    private static void EndZoneMapBatches<TStore>(ClusterIndexSlot<TStore>[] ixSlots, ZoneMapArray.Store[] stores, int fieldCount, ref int fieldId)
        where TStore : struct, IPageStore
    {
        for (var s = 0; ixSlots != null && s < ixSlots.Length; s++)
        {
            ref var ixSlot = ref ixSlots[s];
            for (var f = 0; f < ixSlot.Fields.Length && fieldId < fieldCount; f++, fieldId++)
            {
                if (stores[fieldId] == null)
                {
                    continue;
                }

                // Cleared as well as released. The Store is dead the moment the latch is dropped — that is BeginBatch's stated contract — and a live reference
                // in a thread-static array is how a later slice on this thread would write through an abandoned generation, silently. The clear costs one
                // store per field per slice and removes the whole class of mistake.
                stores[fieldId] = null;
                ixSlot.Fields[f].ZoneMap.EndBatch();
            }
        }
    }

    /// <summary>
    /// Step 7 of <see cref="ExecuteMigrations"/>, for one index home: each indexed field's value update staged, its elementId tail carried to the destination and
    /// its zone map widened over the destination cluster. The Transient home goes through the same steps as the persistent one (IX-02, IX-08, #1162): left at the
    /// source location, its entries named a released slot, its multi-value tails their slot's previous occupant, and its zone maps a repaired cluster unbounded.
    /// </summary>
    /// <param name="clusterState">The archetype's cluster state.</param>
    /// <param name="ixSlots">The home's index slots; null for none.</param>
    /// <param name="dstData">The destination cluster's bytes on the segment that holds this home's columns.</param>
    /// <param name="srcPrimary">The source cluster on the primary segment, where the elementId tails of both homes live.</param>
    /// <param name="dstPrimary">The destination cluster on the primary segment.</param>
    /// <param name="srcSlot">The migrant's source slot.</param>
    /// <param name="dstSlot">The migrant's destination slot.</param>
    /// <param name="dstChunkId">The destination cluster.</param>
    /// <param name="oldClusterLocation">The migrant's source location.</param>
    /// <param name="newClusterLocation">The migrant's destination location.</param>
    /// <param name="chunkIndex">The Migrate chunk staging this entry.</param>
    /// <param name="fieldId">The next flattened field id: carried from one home to the next, in the order of <see cref="IndexUpdateStaging.FieldRef"/>.</param>
    /// <param name="zoneBatchStores">The slice's open zone-map batches, by field id.</param>
    /// <param name="zoneBatchFieldCount">How many of them there are.</param>
    /// <param name="archetypeId">The archetype, for the failure message.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void StageMigrantIndexEntries<TIdx>(ArchetypeClusterState clusterState, ClusterIndexSlot<TIdx>[] ixSlots, byte* dstData, byte* srcPrimary,
        byte* dstPrimary, int srcSlot, int dstSlot, int dstChunkId, int oldClusterLocation, int newClusterLocation, int chunkIndex, ref int fieldId,
        ZoneMapArray.Store[] zoneBatchStores, int zoneBatchFieldCount, ushort archetypeId) where TIdx : struct, IPageStore
    {
        if (ixSlots == null)
        {
            return;
        }

        var layout = clusterState.Layout;
        var staging = clusterState.IndexUpdates;
        for (var ixs = 0; ixs < ixSlots.Length; ixs++)
        {
            ref var ixSlot = ref ixSlots[ixs];
            var ixCompSize = layout.ComponentSize(ixSlot.Slot);
            var dstCompBase = dstData + layout.ComponentOffset(ixSlot.Slot) + dstSlot * ixCompSize;
            for (var fi = 0; fi < ixSlot.Fields.Length; fi++, fieldId++)
            {
                ref var field = ref ixSlot.Fields[fi];
                // fieldPtr already holds the key: the component copy in step 4 is src -> dst, so the destination bytes are the entity's current
                // value. Passed straight through as a raw address rather than copied into a local first — building a KeyBytes8 here memcpy'd
                // FieldSize bytes into an 8-byte struct (64 for a String64 field), smashing the stack and crashing the host. Same defect and
                // same fix as the destroy twin (Transaction.ECS.cs:1393).
                var fieldPtr = dstCompBase + field.FieldOffset;
                // A sparse tree holds no key 0 (IX-09): nothing to re-value, so nothing staged — for a group field most of the batch.
                var staged = !field.Index.SkipsKey(fieldPtr);
                var stride = field.Index.BulkEntryStride(field.AllowMultiple);

                if (field.AllowMultiple)
                {
                    // The elementId does NOT change, and that is the quiet simplification the conversion buys. Remove+Add relocated the entity's
                    // element into a new buffer and had to write the new id into the destination tail; a value-only update leaves the element
                    // exactly where it is, so the destination inherits the source's id and one VSBS allocation per migrant per field disappears.
                    // srcPrimary still holds the source cluster's bytes — step 4's copy is src -> dst and does not touch the elementId tail.
                    var elementId = *(int*)(srcPrimary + layout.IndexElementIdOffset(field.MultiFieldIndex, srcSlot));
                    if (staged)
                    {
                        field.Index.WriteBulkMultiEntry(staging.Reserve(chunkIndex, fieldId, stride), fieldPtr, elementId, oldClusterLocation,
                            newClusterLocation);
                    }

                    *(int*)(dstPrimary + layout.IndexElementIdOffset(field.MultiFieldIndex, dstSlot)) = elementId;
                }
                else if (staged)
                {
                    // Only where the tree names this migrant (#1348): the key its data holds may be another entity's in the tree, a unique
                    // collision's holder when this migrant is the loser.
                    field.Index.WriteBulkEntry(staging.Reserve(chunkIndex, fieldId, stride), fieldPtr, newClusterLocation, oldClusterLocation);
                }

                // The zone map is not an index and has no ordering dependency on the tree, so it stays inline.
                //
                // #926. Written through the slice's open batch instead of through `Widen`, which would take the archetype-wide grow latch
                // shared and release it again for THIS ONE entity. The batch holds it once for the whole slice.
                var zoneMap = field.ZoneMap;
                if (zoneMap != null)
                {
                    var zoneStore = fieldId < zoneBatchFieldCount ? zoneBatchStores[fieldId] : null;
                    if (zoneStore == null)
                    {
                        // No batch — the serial fence, or the A/B arm with batching off. The per-write form is correct on both; it is merely
                        // contended on a path that has no contention to suffer from.
                        zoneMap.Widen(dstChunkId, fieldPtr);
                    }
                    else if (!zoneMap.WidenInto(zoneStore, dstChunkId, fieldPtr))
                    {
                        // A pinned store implies a Migrate slice (OpenZoneMapBatches refuses to batch anywhere else), so the destination falling
                        // past it means PreSizeArchetypeFence's bound was wrong. Growing out of it here would abandon the store every sibling
                        // worker is writing into, so this is a loud fence failure (#890) — the same answer the sibling per-cluster arrays give.
                        ThrowZoneMapBatchTooSmall(archetypeId, dstChunkId);
                    }
                }
            }
        }
    }

    /// <summary>The batch a Migrate slice opened does not cover a destination the slice reached — the pre-size bound was wrong. See #890 for the verdict.</summary>
    private static void ThrowZoneMapBatchTooSmall(ushort archetypeId, int dstChunkId)
    {
        ThrowHelper.ThrowInvalidOp(
            $"Archetype {archetypeId}'s Migrate slice reached destination cluster {dstChunkId}, which falls outside the zone-map batch it opened at slice "
            + "start. Widening it would need the grow latch exclusively, which would abandon the store every sibling worker is writing into and silently "
            + "drop their bounds (MD-02, MD-03). PreSizeArchetypeFence sizes every zone map to PrimarySegmentCapacity + 2 * PendingMigrationCount + 64, a "
            + "bound the Migrate phase cannot exceed, so reaching this means that bound is wrong.");
    }

    /// <summary>
    /// Execute all pending cell-crossing migrations queued by <see cref="DetectClusterMigrations"/>.
    /// Called at the cluster tick fence, AFTER detection, BEFORE the cluster tick fence WAL publish loop.
    /// Issue #229 Phase 3.
    /// </summary>
    /// <remarks>
    /// <para>Per-migration pipeline:</para>
    /// <list type="number">
    ///   <item>Read entity id from source slot</item>
    ///   <item><see cref="ArchetypeClusterState.ClaimSlotInCell(int, ref ChunkAccessor{PersistentStore}, ChangeSet, SpatialGrid, long)"/> on the
    ///         destination cell (allocates a new cluster if needed)</item>
    ///   <item>Copy every component slot's bytes source → destination (Persistent + Transient; Q8)</item>
    ///   <item>Copy EntityId and EnabledBits</item>
    ///   <item>Remove the old per-archetype B+Tree index entries and insert new ones at the new <c>clusterLocation</c></item>
    ///   <item>Union the migrant's bounds into the destination cluster's AABB, rebased into the destination cell's frame, and add or update that
    ///         cluster in the destination cell's index. There is no per-entity spatial back-pointer to move: since #872 step 13 the per-cell cluster
    ///         index is the only index home (rule SH-01), and the entity-level R-Tree it used to point into no longer exists. The SOURCE cluster's
    ///         bound is deliberately left conservative here rather than shrunk in place; the fence's refresh pass retightens it</item>
    ///   <item>Upsert the EntityMap <see cref="ClusterEntityRecordAccessor"/> with the new (chunkId, slot)</item>
    ///   <item><see cref="ArchetypeClusterState.ReleaseSlot(ref ChunkAccessor{PersistentStore}, int, int, ChangeSet, SpatialGrid, bool, bool)"/> on the
    ///         source (clears occupancy, decrements cell.EntityCount, detaches empty clusters)</item>
    ///   <item>Record the dirty-bit transition — clear the source bit (so WAL publish won't serialize a cleared source) and set the destination bit (so the
    ///         destination's new content IS serialized by the subsequent ClusterTickFence WAL publish loop). On the parallel path the transition is appended to
    ///         the worker-local <paramref name="dirtyBuffer"/> as a <see cref="DirtyBitDelta"/>; on the serial path (null buffer) it is applied directly to the
    ///         archetype's <see cref="ArchetypeClusterState.FenceDirtyBits"/></item>
    /// </list>
    ///
    /// <para><b>WAL atomicity.</b> All writes flow through a single <see cref="ChangeSet"/> scoped to this method, so either the entire migration batch lands
    /// or none of it does (Q1 decision). The enclosing <c>OnTickEndInternal</c> ordering — <c>WriteTickFence</c> before <c>UoW.Flush</c> — ensures the
    /// migration is durable within the tick that triggered it.</para>
    ///
    /// <para><b>Destination-cluster growth.</b> If <c>ClaimSlotInCell</c> allocates a brand-new cluster whose chunk id exceeds the current
    /// <see cref="ArchetypeClusterState.FenceDirtyBits"/> length, the array is grown on demand: the serial path calls
    /// <see cref="ArchetypeClusterState.GrowFenceDirtyBitsForChunkId"/> before setting the bit, while the parallel path defers the set to
    /// <see cref="ArchetypeClusterState.ApplyDirtyBitDeltas"/>, which grows the array once under its finalize lock when draining the buffer. Either way the
    /// destination slot bit survives the subsequent WAL publish.</para>
    /// </remarks>
    private unsafe void ExecuteMigrations(ArchetypeClusterState clusterState, ArchetypeEngineState engineState, ushort archetypeId, int sliceStart, 
        int sliceCount, ChangeSet changeSet, List<DirtyBitDelta> dirtyBuffer = null, int chunkIndex = 0)
    {
        var totalPending = clusterState.PendingMigrationCount;
        if (sliceCount <= 0 || sliceStart >= totalPending)
        {
            return;
        }
        var sliceEndExclusive = Math.Min(sliceStart + sliceCount, totalPending);
        var count = sliceEndExclusive - sliceStart;
        if (count <= 0)
        {
            return;
        }
        // dirtyBits[] is the FenceDirtyBits buffer set by Prep. Pre-sized by TickDriver to PrimarySegmentCapacity + PendingMigrationCount, so no Array.Resize
        // is ever needed inside this slice loop — workers Interlocked.Or/And on disjoint or shared words without parallel-resize race.
        var dirtyBits = clusterState.FenceDirtyBits;

        // Non-null by construction, and worth asserting now that it is conditional (#939): PreSizeArchetypeFence runs from FinishArchetypeFencePrep on every
        // Prep exit, outside the hasWork gate, and allocates whenever PendingMigrationCount > 0 — the same count that gates this phase running at all. The
        // pairing is prose rather than a type, and the contemplated `hasWork |= queue.Count > 0` (TickFence.cs, the barrier-only re-nomination gap) is exactly
        // the edit that would file requests after that count is read.
        Debug.Assert(dirtyBits != null,
            "the Migrate phase reached a slice with no dirty-bit buffer — PreSizeArchetypeFence did not run, or ran before the queue was filled");

        var startTimestamp = Stopwatch.GetTimestamp();

        var layout = clusterState.Layout;
        var componentCount = layout.ComponentCount;
        // Total component instances moved this batch — surfaces in the profiler tooltip alongside the entity count
        // so users see the actual data-shuffling cost (a 3-component archetype migrating 1300 entities moves 3900
        // component slots' worth of data, not just 1300).
        //
        // Position is load-bearing: this brackets the three CreateChunkAccessor rentals below, any of which can block on page acquisition, exactly as it did
        // before #911. Moving it past them shrinks kind 60's duration with no work getting faster, which silently breaks every timeline comparison against a
        // pre-#911 trace. Not a `using var` — the per-kind fields are written after the loop and a using-variable is readonly — so it is disposed in the
        // `finally` below, after those writes, because Dispose is what publishes the record.
        //
        // Residual, stated rather than papered over: an exception between here and that `try` leaks the ring slot. The statements in between are field reads
        // and struct constructions, so this is the "the process is already failing" case, and the alternative (an outer try wrapping the whole method) buys
        // that at the price of re-indenting 400 lines.
        var migrationScope = TyphonEvent.BeginClusterMigration(archetypeId, count, count * componentCount);

        // #911 O1 counted these only when the profiler was on; #912 made them unconditional, and the reason is that the profiler is the wrong instrument for
        // the question they answer. A Migrate slice mixes all three kinds by construction — the queue is sorted by destination cell key, not by kind — so
        // attributing a cost to relocation rather than to crossing REQUIRES the split, and turning the profiler on to get it perturbs the very bracket being
        // measured, because the ring emits from inside it. Every per-kind finding in the design's §5.8 was reached with throwaway counters on a branch for
        // exactly that reason, and the point of a permanent surface is that the next campaign does not have to.
        //
        // The cost is one predictable branch per migration on a switch over a field the loop has already loaded. Counted over the whole slice rather than over
        // the requests that survive the stale-source guard, because the span's own MigrationCount is the slice length: the three add up to it exactly, which
        // makes the split checkable rather than merely plausible, in a trace AND on the telemetry snapshot.
        var crossingCount = 0;
        var relocationCount = 0;
        var repairCount = 0;

        // The destination realm's grid, reloaded when a request names another realm (Realms C1). The prefix is sorted by (realm, cell), so a slice
        // switches realm at most once per realm it holds; with one realm this loads once.
        var gridRealm = -1;
        SpatialGrid grid = null;
        // Rides the realm reload below. The prefix is sorted by (realm, cell), so a slice switches realm at most once per realm it holds — the fold costs
        // one publish per realm the slice touched, not one per migration.
        var fold = default(RealmFold);
        var transientMask = layout.TransientSlotMask;
        ref var ss = ref clusterState.SpatialSlot;
        var spatialCompSlot = ss.Slot;
        var spatialCompOffset = layout.ComponentOffset(spatialCompSlot);
        var spatialCompSize = layout.ComponentSize(spatialCompSlot);

        // Single-assignment accessor construction (TYPHON004 forbids the default→reassign pattern).
        var hasClusterAccessor = clusterState.ClusterSegment != null;

        // Step 14: the cluster this slice allocated for FreshCluster relocations, per destination cell. Slices are carved on DestCellKey and a
        // relocation's destination is its source cell, so the pair never has to survive the slice. See ClaimSlotInFreshCluster.
        var freshCell = -1;
        var freshCluster = -1;
        var clusterAccessor = hasClusterAccessor ? clusterState.ClusterSegment.CreateChunkAccessor(changeSet) : default;

        var hasTransientClusterAccessor = clusterState.TransientSegment != null;
        var transientClusterAccessor = hasTransientClusterAccessor ? clusterState.TransientSegment.CreateChunkAccessor() : default;

        // No index accessor is rented here anymore. Step 6 replaced this loop's Remove(key) + Add(key, newLoc) with an append to IndexUpdateStaging, and
        // staging touches no B+Tree page — the IndexMassUpdate phase rents its own accessors when it applies the batch. The pair that used to be rented (the
        // archetype's index segment and, for String64 fields, its second segment — #658) were created and disposed with nothing in between.

        var emAccessor = engineState.EntityMap.Segment.CreateChunkAccessor(changeSet);

        // #912. Closes the PROLOGUE — the span construction and the three rentals above, any of which can block on page acquisition. Inside the bracket, where
        // it has always been; measured rather than moved, so subtracting it does not change what LastTickMigrationExecuteMs means. One extra timestamp per
        // SLICE, of which a tick has tens.
        // Declared out here, ASSIGNED inside the try below. The assignment is what the `finally` releases against, so opening the batches anywhere the
        // `finally` does not yet cover would leak the grow latch on a throw in between — and a leaked latch is not reclaimed later by anything, so it turns
        // a recoverable exception into a permanent hang for every future grower on that map.
        var zoneBatchFieldCount = 0;
        ZoneMapArray.Store[] zoneBatchStores = null;

        var afterPrologue = 0L;
        // Accumulated in the finally, published with the rest AFTER it. Publishing from inside would leave a slice that threw contributing an epilogue to a
        // tick whose slice count and execute span it never contributed to — a telemetry surface reporting a part larger than the whole it belongs to.
        var epilogueTicks = 0L;

        // Narrowphase scratch for the #230 Phase 1 per-cell index migration hook. Hoisted out of the
        // migration loop to avoid CA2014 stack-pressure accumulation — a batch of thousands of migrations
        // would otherwise allocate 32 bytes per iteration that can't be released until ExecuteMigrations
        // returns.
        // Sized for 3D ([minX, minY, minZ, maxX, maxY, maxZ]); 2D reads only populate the first 4 slots. Issue #230 Phase 3 unified 2D/3D per-cell paths.
        Span<double> migrantCoords = stackalloc double[6];

        try
        {
            // #926. One zone-map batch per indexed field, held for the whole slice. Inside the prologue bracket because that is what it is — per-SLICE fixed
            // cost — and the telemetry that divides the execute span by entities has to be able to see it.
            zoneBatchFieldCount = OpenZoneMapBatches(clusterState);
            zoneBatchStores = _zoneBatchStores;
            afterPrologue = Stopwatch.GetTimestamp();

            var pending = clusterState.PendingMigrations;
            for (var i = sliceStart; i < sliceEndExclusive; i++)
            {
                var req = pending[i];
                var srcChunkId = req.SourceClusterChunkId;
                var srcSlot = req.SourceSlotIndex;
                var destCellKey = req.DestCellKey;
                if (req.DestRealm != gridRealm)
                {
                    // The destination realm's state was created by the Prep tail's pre-size (a Migrate slice may not create it — MD-02). The fresh-cluster
                    // pair is a cell key of the realm it was allocated in: another realm's cell can carry the same key.
                    gridRealm = req.DestRealm;
                    var destRealmSpatial = clusterState.RealmSpatial[gridRealm];
                    fold.Switch(destRealmSpatial);
                    grid = destRealmSpatial.Grid;
                    freshCell = -1;
                    freshCluster = -1;
                }

                // Counted over the whole slice, exactly as the archetype-wide trio beside it is — so the per-realm three still sum to the per-realm
                // MigrationCount, which is the identity that makes the split checkable rather than plausible.
                fold.T.MigrationCount++;
                switch (req.Kind)
                {
                    case MigrationKind.Relocation:
                        relocationCount++;
                        fold.T.RelocationsExecuted++;
                        break;
                    case MigrationKind.Repair:
                        repairCount++;
                        fold.T.RepairsExecuted++;
                        break;
                    default:
                        crossingCount++;
                        fold.T.CrossingsExecuted++;
                        break;
                }

                // 0. Stale-source guard: verify the source slot's occupancy bit is still set.
                // The detection phase reads occupancy through a read-only accessor (no ChangeSet → DC not bumped). If
                // checkpoint decremented DC to 0 between detection and execution, the page may have been evicted and
                // reloaded from disk with stale occupancy data. Skip the migration — the entity was already migrated
                // in a previous tick and the detection saw phantom occupancy.
                var srcPrimaryPre = hasClusterAccessor ? clusterAccessor.GetChunkAddress(srcChunkId, true) : transientClusterAccessor.GetChunkAddress(srcChunkId, true);
                var srcOcc = *(ulong*)srcPrimaryPre;
                if ((srcOcc & (1UL << srcSlot)) == 0)
                {
                    continue;
                }

                // 1. Read entity id from source slot (needed before any reallocation pointer invalidation).
                var entityPK = *(long*)(srcPrimaryPre + layout.EntityIdsOffset + srcSlot * 8);

                // 1b. Destroyed-in-flight check. The occupancy bit read in step 0 and the entityId read here are NOT atomic together — a concurrent destroy on
                // the same source slot (FlushPendingDestroys clears occupancy bit then zeros entityId) can land between the two reads. The torn-read tell is
                // entityPK == 0: occupancy looked set, but by the time we read entityId, the slot was cleared. Skip the migration: the source entity is gone,
                // there's nothing to move.
                if (entityPK == 0)
                {
                    continue;
                }

                // 1c. A slot whose index lock is held (VIS-08) — a spawn still publishing, occupied with its index entries and element-id tails not written
                //     yet, or a commit maintaining them. Moved now, the tails copied were stale and the holder then wrote them, and its entries, at the source
                //     location. Left for a later fence.
                if (clusterState.IsSlotIndexLocked(srcChunkId, srcSlot))
                {
                    continue;
                }

                // 1d. TI-04: a crossing into a cell created since the game's last tier assignment lends it the source cell's tier, applied at the next
                //     tick start before the tier indexes rebuild. Without it the entity spends that tick at the grid's default tier (Tier 3 under the usual
                //     ResetAllTiers(Tier3)), where an amortized or empty tier system may not visit it. Same realm only: tiers are per realm grid. The source
                //     cluster's map entries do not change during Migrate, so a copy grown by a concurrent claim holds the same value.
                if (req.Kind == MigrationKind.CellCrossing)
                {
                    var cellMap = Volatile.Read(ref clusterState.ClusterCellMap);
                    var realmMap = Volatile.Read(ref clusterState.ClusterRealmMap);
                    if (cellMap != null && (uint)srcChunkId < (uint)cellMap.Length
                        && (realmMap == null || ((uint)srcChunkId < (uint)realmMap.Length && realmMap[srcChunkId] == gridRealm)))
                    {
                        var srcCellKey = cellMap[srcChunkId];
                        if (srcCellKey >= 0 && srcCellKey != destCellKey)
                        {
                            grid.NoteArrival(destCellKey, srcCellKey);
                        }
                    }
                }

                // 2. Claim destination slot in the target cell. May allocate a new cluster (new chunk id).
                //    ClaimSlotInCell maintains cell.EntityCount / cell.ClusterCount + ClusterCellMap.
                //    H1 bound: the claim publishes the destination occupancy bit, so the destination's visibility summary has to bound this entity BEFORE that
                //    store — but the entity's own BornTSN is not readable until step 9, under the EntityMap bucket lock. NextFreeId is the TSN high-water mark,
                //    hence an upper bound on the BornTSN of anything that already exists, which is what a migrated entity is. Folding it is conservative: the
                //    destination is gated until snapshots pass the current tick, and step 9's fold of the real (lower) value then only confirms it. Passing
                //    the real value here instead would need a second EntityMap probe per migrated entity, and reading it before the claim reopens exactly the
                //    torn-read window step 1b exists to close.
                var migrationBornBound = TransactionChain.NextFreeId;
                int dstChunkId;
                int dstSlot;
                // A step-10 intra-cell relocation names its destination CLUSTER, not just the cell: the least-enlargement choice detection made is the
                // entire point of the move, and first-fit would discard it (see MigrationRequest.DestClusterChunkId). AnyCluster keeps the cell-crossing
                // behaviour byte for byte — the pinned overload's first test is the sign check.
                // A step-12 repair additionally names the SLOT, because the whole destination layout is an output of the Morton sort rather than of the
                // claim. AnySlot keeps step 10's behaviour byte for byte — the pinned overload tests the sign before touching the exact-slot path.
                var preferredCluster = req.DestClusterChunkId;
                var preferredSlot = req.DestSlotIndex;
                if (preferredCluster == MigrationRequest.FreshCluster)
                {
                    (dstChunkId, dstSlot) = hasClusterAccessor
                        ? clusterState.ClaimSlotInFreshCluster(destCellKey, ref clusterAccessor, changeSet, grid, migrationBornBound, ref freshCell,
                            ref freshCluster)
                        : clusterState.ClaimSlotInFreshCluster(destCellKey, ref transientClusterAccessor, null, grid, migrationBornBound, ref freshCell,
                            ref freshCluster);
                }
                else
                {
                    // Step 15 (D4). A cell-crossing request names no cluster, and the drain is where the choice is best made: the destination cell is
                    // this slice's alone (slices are carved on DestCellKey), so the occupancy it reads is live and the bounds it reads already include
                    // the arrivals this slice has unioned in. The position comes from the source slot — the line the copy below is about to read anyway
                    // — rather than travelling in the request, rebased into the DESTINATION cell's frame, which is the frame ClusterAabbs stores (C15).
                    // A pinned request (relocation, repair) passes straight through: the pinned overload tests the pin before it looks at the point.
                    var destPx = 0f;
                    var destPy = 0f;
                    var destPz = 0f;
                    if (grid.Config.LeastEnlargementPlacement || grid.Config.GrowthCapPlacement)
                    {
                        // Both switches off: the pinned overload never looks at the point, so the field is not read for it (step 15 review).
                        var srcFieldPtr = srcPrimaryPre + spatialCompOffset + srcSlot * spatialCompSize + ss.FieldOffset;
                        SpatialGrid.ReadSpatialCenter3D(srcFieldPtr, ss.FieldInfo.FieldType, out var migrantX, out var migrantY, out var migrantZ);
                        grid.CellOrigin(destCellKey, out var destOriginX, out var destOriginY, out var destOriginZ);
                        destPx = (float)(migrantX - destOriginX);
                        destPy = (float)(migrantY - destOriginY);
                        destPz = (float)(migrantZ - destOriginZ);
                    }

                    if (hasClusterAccessor)
                    {
                        (dstChunkId, dstSlot) = clusterState.ClaimSlotInCell(destCellKey, preferredCluster, preferredSlot, destPx, destPy, destPz,
                            ref clusterAccessor, changeSet, grid, migrationBornBound);
                    }
                    else
                    {
                        (dstChunkId, dstSlot) = clusterState.ClaimSlotInCell(destCellKey, preferredCluster, preferredSlot, destPx, destPy, destPz,
                            ref transientClusterAccessor, grid, migrationBornBound);
                    }
                }

                // 2b. VIS-12: the entity's HEAD moves to the destination, an update newer than an older snapshot with it. The destination says so before the
                //     copy below — the slot's change stamp (#1247), then its watermark, the archetype's stamp and count — as the update said so for the
                //     source; the cluster's words once per destination.
                clusterState.NoteSlotChanged(dstChunkId, dstSlot, clusterState.SlotChangeStamp(srcChunkId, srcSlot),
                    clusterState.SlotKeyStamp(srcChunkId, srcSlot));
                var srcUpdated = clusterState.ClusterMaxUpdated(srcChunkId);
                if (srcUpdated > clusterState.ClusterMaxUpdated(dstChunkId))
                {
                    clusterState.NoteUpdatePublished(dstChunkId, -1, srcUpdated, false);
                }

                // 3. Re-fetch source / destination bases after potential segment growth inside ClaimSlotInCell.
                byte* srcBase;
                byte* dstBase;
                byte* srcTransBase = null;
                byte* dstTransBase = null;
                if (hasClusterAccessor)
                {
                    srcBase = clusterAccessor.GetChunkAddress(srcChunkId, true);
                    dstBase = clusterAccessor.GetChunkAddress(dstChunkId, true);
                    if (hasTransientClusterAccessor)
                    {
                        srcTransBase = transientClusterAccessor.GetChunkAddress(srcChunkId, true);
                        dstTransBase = transientClusterAccessor.GetChunkAddress(dstChunkId, true);
                    }
                }
                else
                {
                    // Pure-Transient archetype: primary is the transient segment itself.
                    srcBase = transientClusterAccessor.GetChunkAddress(srcChunkId, true);
                    dstBase = transientClusterAccessor.GetChunkAddress(dstChunkId, true);
                }

                // 4. Copy component data src → dst for EVERY slot, routing Transient vs Persistent via TransientSlotMask.
                //    Transient data survives across ticks (Q8) so both must be copied.
                for (var s = 0; s < componentCount; s++)
                {
                    var compSize = layout.ComponentSize(s);
                    var compOff = layout.ComponentOffset(s);
                    byte* sBase;
                    byte* dBase;
                    if ((transientMask & (1 << s)) != 0)
                    {
                        // Mixed archetype: transient slots live in the transient store. Pure-Transient archetype: primary
                        // IS the transient store, so srcBase/dstBase already point at it.
                        sBase = (srcTransBase != null) ? srcTransBase : srcBase;
                        dBase = (dstTransBase != null) ? dstTransBase : dstBase;
                    }
                    else
                    {
                        sBase = srcBase;
                        dBase = dstBase;
                    }
                    var src = sBase + compOff + srcSlot * compSize;
                    var dst = dBase + compOff + dstSlot * compSize;
                    Unsafe.CopyBlockUnaligned(dst, src, (uint)compSize);
                }

                // 5. Copy EntityId into destination slot primary segment.
                *(long*)(dstBase + layout.EntityIdsOffset + dstSlot * 8) = entityPK;

                // 6. Copy per-component EnabledBits. For each slot, transcribe src.bit(srcSlot) → dst.bit(dstSlot), clearing as well as setting: the
                //    claimed destination slot is not guaranteed clean of its previous occupant's bits (ENABLE-01). Plain writes are safe here — the
                //    fence window admits no committing transaction (EW-01) and slices are carved on destination cell, so no other writer shares the word.
                //    Source bits are cleared later by ReleaseSlot.
                for (var s = 0; s < componentCount; s++)
                {
                    var ebOff = layout.EnabledBitsOffset(s);
                    var srcEnabled = *(ulong*)(srcBase + ebOff);
                    ref var dstWord = ref *(ulong*)(dstBase + ebOff);
                    if ((srcEnabled & (1UL << srcSlot)) != 0)
                    {
                        dstWord |= 1UL << dstSlot;
                    }
                    else
                    {
                        dstWord &= ~(1UL << dstSlot);
                    }
                }

                // The claim took the destination in the claim word only: it is published once its bytes, entity id and enabled bits are in, so no reader
                // finds it occupied with its previous occupant's data (VIS-08). It used to be published by the claim, before the copy.
                clusterState.PublishClaimedSlot(dstBase, dstSlot);

                // 6b. Carry the entity's replication entry to the slot it arrived in (SUB-09's movement half). Beside the component copy because it
                //     inherits that loop's ordering and its parallel split: slices are cut by destination cell, so no two workers write one destination.
                //     An entity nobody watches has no block behind its cluster, so this is two branches for almost every move in a large archetype.
                //     Without it the destination slot reads as a brand-new entity and every watching session is sent a leave and a full enter for
                //     something that merely walked over a boundary, losing its netId and the client's interpolation state with it.
                clusterState.ReplicationState?.MigrateEntry(srcChunkId, srcSlot, dstChunkId, dstSlot, chunkIndex);

                var oldClusterLocation = srcChunkId * 64 + srcSlot;
                var newClusterLocation = dstChunkId * 64 + dstSlot;

                // 7. Stage this migrant's index value updates instead of applying them (#872 step 6). The KEY is unchanged — the component copy in step 4
                //    already moved the entity's bytes, so the destination holds the same indexed value it had — and only the VALUE (clusterLocation) moves.
                //    That is precisely the shape the bulk partitioning descent exists for, so what used to be Remove(key) + Add(key, newLoc) per migrant per
                //    field, two root-to-leaf descents to change four bytes, becomes one appended record. The IndexMassUpdate phase then applies every
                //    archetype's whole batch in one descent per leaf-snapped key range.
                // Gated on the slots alone, not on `IndexSegment != null`: a field's nodes live in whichever segment its stride requires, so an archetype indexed ONLY
                // on String64 fields keeps them all in IndexSegmentString64 (#658). The slots are the list of fields that need updating.
                if (clusterState.IndexSlots != null || clusterState.TransientIndexSlots != null)
                {
                    var fieldId = 0;
                    StageMigrantIndexEntries(clusterState, clusterState.IndexSlots, dstBase, srcBase, dstBase, srcSlot, dstSlot, dstChunkId, oldClusterLocation,
                        newClusterLocation, chunkIndex, ref fieldId, zoneBatchStores, zoneBatchFieldCount, archetypeId);
                    // A mixed archetype's Transient columns live in its Transient store; a pure-Transient archetype's primary IS that store, as in step 4. The
                    // elementId tails live in the primary for both homes.
                    StageMigrantIndexEntries(clusterState, clusterState.TransientIndexSlots, dstTransBase != null ? dstTransBase : dstBase, srcBase, dstBase, srcSlot,
                        dstSlot, dstChunkId, oldClusterLocation, newClusterLocation, chunkIndex, ref fieldId, zoneBatchStores, zoneBatchFieldCount, archetypeId);
                }

                // 8. Maintain per-cell cluster AABB index at the destination (issue #230 Phase 3 Option B: the legacy R-Tree step 8 call has been removed;
                // the per-cell index is the single source of truth).
                var dstFieldPtr = dstBase + spatialCompOffset + dstSlot * spatialCompSize + ss.FieldOffset;

                // Union the migrant's bounds into the dst cluster's AABB.
                // If dst is a brand-new cluster (first entity since allocation), reset the AABB to Empty first so any stale state from a prior life of
                // the chunk id is discarded. Gated on Dynamic mode (static mode is handled at spawn/destroy only — static clusters don't migrate).
                // The src cluster's AABB stays conservative (not shrunk) — Phase 1 trade-off.
                // If src becomes empty, ReleaseSlot below → FinaliseEmptyClusterCellState removes it from the per-cell index.
                if (ss.FieldInfo.Mode == SpatialMode.Dynamic && clusterState.ClusterCellMap != null)
                {
                    if (SpatialMaintainer.ReadAndValidateBoundsFromPtr(dstFieldPtr, ss.FieldInfo, migrantCoords))
                    {
                        clusterState.EnsureClusterAabbsCapacity(dstChunkId + 1);
                        clusterState.EnsureClusterSpatialIndexSlotCapacity(dstChunkId + 1);

                        var wasInIndex = clusterState.ClusterSpatialIndexSlot[dstChunkId] >= 0;
                        ref var dstClusterAabb = ref clusterState.ClusterAabbs[dstChunkId];
                        if (!wasInIndex)
                        {
                            dstClusterAabb = ClusterSpatialAabb.Empty;
                        }
                        // Tier-dispatched union: 2D fields wrote [minX, minY, maxX, maxY] into the first 4 slots; 3D fields wrote the full 6-double layout.
                        // Category mask comes from the archetype-level [SpatialIndex(Category=)] attribute (issue #230 Phase 3).
                        var archetypeCategory = ss.FieldInfo.Category;

                        // C15 (#872 step 9): the destination cluster's bounds belong to the DESTINATION cell's frame. This is the rebase point — a migrant's
                        // coordinates arrive in world space and are converted here, so a cluster that changes cell never carries a bound measured from the
                        // cell it left. Getting this wrong is silent: every bound would be off by exactly the offset between the two cells.
                        var dstCellKey = clusterState.ClusterCellMap[dstChunkId];
                        if (dstCellKey >= 0)
                        {
                            grid.CellOrigin(dstCellKey, out double dstOriginX, out double dstOriginY, out double dstOriginZ);
                            if (ss.FieldInfo.FieldType.Is3D())
                            {
                                dstClusterAabb.Union3F(
                                    ClusterSpatialAabb.ToCellRelativeMin(migrantCoords[0], dstOriginX),
                                    ClusterSpatialAabb.ToCellRelativeMin(migrantCoords[1], dstOriginY),
                                    ClusterSpatialAabb.ToCellRelativeMin(migrantCoords[2], dstOriginZ),
                                    ClusterSpatialAabb.ToCellRelativeMax(migrantCoords[3], dstOriginX),
                                    ClusterSpatialAabb.ToCellRelativeMax(migrantCoords[4], dstOriginY),
                                    ClusterSpatialAabb.ToCellRelativeMax(migrantCoords[5], dstOriginZ),
                                    archetypeCategory);
                            }
                            else
                            {
                                dstClusterAabb.Union2F(
                                    ClusterSpatialAabb.ToCellRelativeMin(migrantCoords[0], dstOriginX),
                                    ClusterSpatialAabb.ToCellRelativeMin(migrantCoords[1], dstOriginY),
                                    ClusterSpatialAabb.ToCellRelativeMax(migrantCoords[2], dstOriginX),
                                    ClusterSpatialAabb.ToCellRelativeMax(migrantCoords[3], dstOriginY),
                                    archetypeCategory);
                            }
                            if (!wasInIndex)
                            {
                                clusterState.AddClusterToPerCellIndex(dstChunkId, dstCellKey, dstClusterAabb);
                            }
                            else
                            {
                                clusterState.UpdateClusterInPerCellIndex(dstChunkId, dstCellKey, in dstClusterAabb);
                            }
                        }
                    }
                }

                // 9. Stage this migrant's EntityMap location patch instead of applying it (#872 step 7, §5.4).
                //    CRITICAL: EntityMap is keyed by EntityKey (the 52-bit top half of RawValue), NOT by the full RawValue stored in cluster slots. Passing
                //    RawValue here would silently miss every lookup — the map would never get updated, and the entity would remain resolvable via its stale
                //    (srcChunkId, srcSlot) pointer until a subsequent spawn reclaimed that slot, at which point the stale EntityMap entry would resolve to the
                //    unrelated new entity's bytes. Unpack explicitly.
                //    Regression test: Migration_ThenSubsequentSpawn_ReclaimingSourceSlot_DoesNotCorruptMigratedEntity.
                //
                //    What staging buys: TryUpdateInPlace already wrote only the 5 bytes that change, so the cost it could not shed was the hash, the
                //    PackedMeta read, the ResolveBucket, the directory lookup, the dirty-mark and the OLC lock/unlock pair — all per entity. Sorting the batch
                //    by bucket amortises every one of those across the entries sharing a bucket. The bucket index is computed HERE, on the worker, because the
                //    batch has to be sorted by it and recomputing it in the apply would put one of the two hashes back.
                var entityKey = EntityId.FromRaw(entityPK).EntityKey;
                if (clusterState.UseBulkEntityMapUpdate)
                {
                    clusterState.EntityMapUpdates.Add(chunkIndex, new EntityLocationUpdate
                    {
                        EntityKey = entityKey,
                        Bucket = engineState.EntityMap.BucketIndexOf(entityKey),
                        DstChunkId = dstChunkId,
                        DstSlot = dstSlot,
                    });
                }
                else
                {
                    // The inline path, kept for batches too small to produce bucket runs. It differs from the staged one ONLY in where the map write happens:
                    // the same fold, the same rollback, and the same conservative treatment of steps 10 and 11 below, so the two arms are comparable and the
                    // engine has one set of semantics rather than two.
                    var entry = new EntityLocationUpdate { EntityKey = entityKey, DstChunkId = dstChunkId, DstSlot = dstSlot };
                    var updater = new ClusterLocationInlineUpdater(dstChunkId, (byte)dstSlot);
                    if (engineState.EntityMap.TryUpdateInPlace(entityKey, ref updater, ref emAccessor))
                    {
                        clusterState.NoteClusterBorn(dstChunkId, updater.ObservedBornTsn);
                        if (updater.ObservedDiedTsn != 0)
                        {
                            clusterState.NoteClusterDied(dstChunkId, ArchetypeClusterState.VisibilityUnknown);
                        }
                    }
                    else
                    {
                        clusterState.RollbackOrphanedDestinationSlot(entry.DstChunkId, entry.DstSlot, entry.EntityKey, changeSet);
                    }
                }

                // The H1 visibility fold and the destroyed-in-flight rollback that used to live here now run in the EntityMapUpdate phase, which is where the
                // "was the entity still in the map" verdict becomes known. Steps 10 and 11 below are therefore no longer gated on that verdict, and both
                // resulting differences are CONSERVATIVE:
                //
                //   * An orphan's source slot is now released. ReleaseSlot derives `wasOccupied` from ClearSlotMetadata's return and gates the cell-count
                //     decrement and the drain check on it, so releasing a slot a destroy already cleared is a no-op — and a destroy clearing that slot is the
                //     only way the entity left the map. Had it somehow not, releasing is the correct action regardless.
                //   * An orphan now records a dirty-bit delta for a migration that gets rolled back. That marks slots dirty which need not be, never the
                //     reverse.
                //
                // Neither is reachable unless the orphan case fires at all, which step 0's occupancy pre-check and step 1b's entityPK guard are supposed to
                // have filtered out, and which is additionally an EW-01 violation that ExclusiveWindow now throws on rather than absorbing silently.

                // 10. Release the source slot. Clears occupancy, EnabledBits, EntityId, decrements cell.EntityCount. If the cluster becomes empty, the
                // finalize-and-free is DEFERRED to FinalizeArchetypeFence (review C-1) — freeing here would race with a concurrent ClaimSlotInCell that may
                // have just CAS-claimed a slot.
                // The SOURCE cluster's realm: the destination's for a move within a realm, another for a realm change (C4), which is recorded for the
                // replication layer (F3) before the source slot is released.
                var srcRealmSpatial = clusterState.SpatialOfCluster(srcChunkId);
                var srcGrid = srcRealmSpatial.Grid;
                if (srcRealmSpatial.Realm.Value != req.DestRealm)
                {
                    clusterState.RecordRealmChange(entityPK, srcRealmSpatial.Realm.Value, req.DestRealm);

                    // Realms D3 (RT-5): an entry wakes the realm from the next tick on — a dormant interior a player walks into runs again. A byte store,
                    // from a parallel Migrate slice; the tick-start evaluation reads it.
                    _realms.RequestWake(req.DestRealm);
                }
                if (hasClusterAccessor)
                {
                    clusterState.ReleaseSlot(ref clusterAccessor, srcChunkId, srcSlot, changeSet, srcGrid, isMove: true);
                }
                else
                {
                    clusterState.ReleaseSlot(ref transientClusterAccessor, srcChunkId, srcSlot, srcGrid, isMove: true);
                }

                // 10b. The source cluster just lost an entity, so its AABB may be too large — flag a full recompute for this tick's refresh pass (#872
                // step 10, AC-10.9). Step 8 above notes the src AABB "stays conservative (not shrunk) — Phase 1 trade-off"; that trade is what an
                // intra-cell relocation cannot accept, since tightening the source IS the point of the move. Cheap and unconditional: a cell-crossing
                // migration wants it just as much, and the flag costs one CAS against a cluster the refresh is likely to visit anyway.
                // #912: on the parallel path this is DEFERRED to the per-chunk drain, which already carries srcChunkId and already runs under the finalize
                // latch — see ArchetypeClusterState.DeferMigrateClusterFlags. The two atomics it saves are issued once per migration into arrays so densely
                // packed that the whole process bitmap is a single cache line at realistic cluster counts, so every worker took the same line exclusive on
                // every migrant. The serial path has no buffer and no contention, and keeps the direct call.
                if (dirtyBuffer == null || !ArchetypeClusterState.DeferMigrateClusterFlags)
                {
                    clusterState.FlagClusterForShrinkRefresh(srcChunkId);
                }

                // 11. Record dirty-bit deltas to a worker-local buffer instead of writing FenceDirtyBits directly. False-sharing on adjacent chunkIds
                //     (8 longs per 64B cache line) made concurrent Interlocked.Or/And ping-pong cache lines across workers — drained at chunk end under
                //     _finalizeLock as a single batched write per archetype (no cross-worker contention). When the chunk's buffer is null (serial
                //     WriteTickFence path), fall back to a direct Interlocked write with on-demand grow.
                if (dirtyBuffer != null)
                {
                    dirtyBuffer.Add(new DirtyBitDelta
                    {
                        ArchetypeId = archetypeId,
                        SrcChunkId = srcChunkId,
                        SrcClearMask = 1L << srcSlot,
                        DstChunkId = dstChunkId,
                        DstSetMask = 1L << dstSlot,
                    });
                }
                else
                {
                    if (srcChunkId < dirtyBits.Length)
                    {
                        Interlocked.And(ref dirtyBits[srcChunkId], ~(1L << srcSlot));
                    }
                    if (dstChunkId >= dirtyBits.Length)
                    {
                        clusterState.GrowFenceDirtyBitsForChunkId(dstChunkId);
                        dirtyBits = clusterState.FenceDirtyBits;
                    }
                    Interlocked.Or(ref dirtyBits[dstChunkId], 1L << dstSlot);
                }
            }
        }
        finally
        {
            // #912. Opens the EPILOGUE — three accessor disposals and the span's own publish, which is what Dispose does.
            var epilogueStart = Stopwatch.GetTimestamp();

            migrationScope.CrossingCount = crossingCount;
            migrationScope.RelocationCount = relocationCount;
            migrationScope.RepairCount = repairCount;

            // Before the accessors, because this is a LATCH and they are page rentals: every other worker's batch on the same field waits behind nothing,
            // but a grower waits behind all of them, so the shortest hold is the correct one.
            CloseZoneMapBatches(clusterState, zoneBatchFieldCount);

            emAccessor.Dispose();
            if (hasTransientClusterAccessor)
            {
                transientClusterAccessor.Dispose();
            }
            if (hasClusterAccessor)
            {
                clusterAccessor.Dispose();
            }

            // AFTER the accessor disposals, which is where `using var migrationScope` used to put it before the readonly-field rules forced an explicit
            // Dispose. The argument the comment at the span's START makes — that moving it shrinks kind 60 with no work getting faster, and silently breaks
            // every timeline comparison against a pre-#911 trace — applies to the END in exactly the same way. Releasing three accessors is real work this
            // method does, and the span has always covered it.
            migrationScope.Dispose();
            epilogueTicks = Stopwatch.GetTimestamp() - epilogueStart;

            // saveChanges and ReleaseDirtyMarks are deliberately NOT called here. ExecuteMigrations operates on the UoW's shared ChangeSet (passed
            // by the caller through WriteClusterTickFence → WriteTickFence). The UoW owns the commit lifecycle: in WAL mode SaveChanges is never called
            // (WAL records replace direct page writes); in WAL-less GroupCommit/Deferred modes UoW.Flush invokes SaveChanges + FlushToDisk centrally;
            // ReleaseDirtyMarks happens once at UoW disposal. See claude/overview/02-execution.md §2.1 (UoW lifecycle) and §2.3 (durability modes).
            // Test/admin callers that invoke WriteTickFence without a UoW get a one-shot local ChangeSet created and committed by WriteTickFence itself.

            // NOTE: PendingMigrationCount is reset to 0 by FinalizeArchetypeFence after ALL slices have completed — resetting here would race with sibling
            // slices reading PendingMigrations / PendingMigrationCount.
        }

        var endTimestamp = Stopwatch.GetTimestamp();
        var durationMs = (endTimestamp - startTimestamp) * 1000.0 / Stopwatch.Frequency;
        // Accumulate per-slice counters atomically — multiple workers may slice the same archetype's PendingMigrations.
        fold.Flush();
        Interlocked.Add(ref clusterState.LastTickMigrationCount, count);
        // #912. The number of spans summed into LastTickMigrationExecuteMs below, and the per-kind split of what they moved. Without the first, that sum
        // divided by an entity count cannot be told apart from the same work cut into more pieces — which is what raising the worker count does to it.
        Interlocked.Increment(ref clusterState.LastTickMigrationSliceCount);
        // #926's proof, and it is a count rather than a timing on purpose: one batch per indexed field per slice makes this INDEPENDENT of the migration
        // count, so a per-migrant acquire surviving anywhere on the path shows up as an identity failure rather than as a number someone has to interpret.
        Interlocked.Add(ref clusterState.LastTickZoneMapBatchOpens, zoneBatchFieldCount);
        // `afterPrologue` stays 0 when the batch open threw before it was stamped; publishing `0 - startTimestamp` would contribute a large NEGATIVE prologue
        // to the tick, which is the "a part larger than the whole" failure SO-01 names, with the sign reversed.
        Interlocked.Add(ref clusterState.LastTickMigrationPrologueTicks, afterPrologue > startTimestamp ? afterPrologue - startTimestamp : 0L);
        Interlocked.Add(ref clusterState.LastTickMigrationEpilogueTicks, epilogueTicks);
        Interlocked.Add(ref clusterState.LastTickCrossingsExecuted, crossingCount);
        Interlocked.Add(ref clusterState.LastTickRelocationsExecuted, relocationCount);
        Interlocked.Add(ref clusterState.LastTickRepairsExecuted, repairCount);
        // Cumulative twin of the above (#872 step 1). One Interlocked per SLICE, not per migration — the per-tick counter is reset every fence, so an
        // asynchronous scrape of it samples one arbitrary tick and cannot yield a rate.
        //
        // This may well touch a SECOND contended cache line rather than sharing the one above: ArchetypeClusterState is a plain sealed class, so the CLR uses
        // LayoutKind.Auto and groups fields by alignment — an 8-byte long and a 4-byte int declared adjacently are not laid out adjacently, and declaration
        // order buys nothing. If the Migrate phase ever shows up as contended here, MD-03's remedy is an explicit padded struct, not a field reorder.
        Interlocked.Add(ref clusterState.TotalMigrationCount, count);
        // CLUSTERWALK-04: live entities changed slots; a transaction's located own destroys are stale from here on.
        Interlocked.Increment(ref clusterState.SlotMoveEpoch);
        // Time accumulation as double via CAS-loop (no Interlocked.Add(double) in .NET).
        SpinWait sw = default;
        while (true)
        {
            var current = clusterState.LastTickMigrationExecuteMs;
            var candidate = current + durationMs;
            if (Interlocked.CompareExchange(ref Unsafe.As<double, long>(ref clusterState.LastTickMigrationExecuteMs), BitConverter.DoubleToInt64Bits(candidate), 
                    BitConverter.DoubleToInt64Bits(current)) == BitConverter.DoubleToInt64Bits(current))
            {
                break;
            }
            sw.SpinOnce();
        }
        // Test observation hook: each slice writes the (constant for this fence) dirtyBits length — the last writer wins; value is the same.
        clusterState.LastMigrationDirtyBitsWordCount = dirtyBits.Length;

        if (count >= 1000)
        {
            SpatialMaintainer.LogHighMigrationRate(Logger, count, archetypeId, durationMs);
        }
    }

    /// <summary>
    /// Drains the per-archetype shadow buffers for cluster-backed indexed fields, updating per-archetype B+Trees. Reads current field values from cluster SoA,
    /// compares with captured old values, and calls B+Tree.Move for changes. Called at tick boundary from <see cref="WriteClusterTickFence"/>.
    /// </summary>
    /// <remarks>
    /// Dispatches over the archetype's two index homes (#655). Three segments are in play and they are not the same axis:
    /// <list type="bullet">
    ///   <item><description><b>index</b> — where the tree's nodes live: the persisted segments for SingleVersion / Versioned slots, the heap-backed ones for
    ///   Transient slots.</description></item>
    ///   <item><description><b>primary</b> — where the occupancy word and the AllowMultiple elementId tail live: the cluster segment, or the Transient segment
    ///   when the archetype is pure-Transient and has no cluster segment at all (as <c>ScanActiveChunksTransient</c> already treats it).</description></item>
    ///   <item><description><b>data</b> — where this slot's component bytes live: whichever segment matches the slot's storage mode.</description></item>
    /// </list>
    /// For a SingleVersion / Versioned slot all three collapse onto the cluster segment, which is why this needed only one accessor before.
    /// </remarks>
    /// <param name="clusterState">The archetype whose parked index key-changes are being replayed.</param>
    /// <param name="engineState">Resolves a component slot to its table, for the view-registry notifications the drain emits.</param>
    /// <param name="changeSet">Threaded into the index accessor for a persisted store; <c>null</c> for a Transient one, which logs nothing.</param>
    /// <param name="clusterAccessor">
    /// The caller's OPEN accessor on <see cref="ArchetypeClusterState.ClusterSegment"/>, or <c>default</c> when the archetype is pure-Transient (the
    /// <c>ClusterSegment == null</c> branch of <c>PrepareArchetypeFenceCore</c>), where no cluster-segment address is ever taken.
    /// </param>
    /// <remarks>
    /// <para><b>#882 — threaded in rather than rented here, and the reason is the page window.</b> Prep already holds an accessor on this very segment for
    /// its occupancy mask and its crossing test. An accessor is a self-contained ~430-byte struct with its OWN 32-slot page window and its own clock hand —
    /// two of them share nothing — so renting a second one here made both re-resolve the same pages and each pay
    /// <c>IncrementSlotRefCount</c>/<c>DecrementSlotRefCount</c> on the same shared <c>PageInfo</c> cache lines. With
    /// <see cref="RecomputeClusterZoneMaps"/> renting a third, one Prep opened three windows onto one segment and let them evict each other's entries.</para>
    /// <para>Measured before the change: the shadow drain was <b>43 % of Prep</b> at the 25 % reference point of the #872 matrix, and 47 % under stress —
    /// almost none of it B+Tree work.</para>
    /// </remarks>
    private int ProcessClusterShadowEntries(ArchetypeClusterState clusterState, ArchetypeEngineState engineState, ChangeSet changeSet,
        ref ChunkAccessor<PersistentStore> clusterAccessor)
        => ProcessClusterShadowEntriesRange(clusterState, engineState, changeSet, ref clusterAccessor, 0, int.MaxValue, true);

    /// <inheritdoc cref="ProcessClusterShadowEntries"/>
    // firstWord: First cluster chunk id this call owns (#886 lead D: a Prep slice drains only the entries of its own clusters).
    // wordCount: Width of the owned range, in clusters.
    // resetBuffers: Whether to reset each drained buffer and the shadow bitmap afterwards. A slice must not — other slices are still reading
    // the same buffers — so the tail does it once for all of them.
    private int ProcessClusterShadowEntriesRange(ArchetypeClusterState clusterState, ArchetypeEngineState engineState, ChangeSet changeSet,
        ref ChunkAccessor<PersistentStore> clusterAccessor, int firstWord, int wordCount, bool resetBuffers)
    {
        var totalShadowEntries = 0;
        var pureTransient = clusterState.ClusterSegment == null;

        if (HasPendingShadow(clusterState.IndexSlots))
        {
            Debug.Assert(!pureTransient, "a pure-Transient archetype cannot own PersistentStore-backed index slots");
            totalShadowEntries += DrainClusterShadowSlots(clusterState, engineState, clusterState.IndexSlots, ref clusterAccessor, ref clusterAccessor,
                changeSet, firstWord, wordCount, resetBuffers);
        }

        if (HasPendingShadow(clusterState.TransientIndexSlots))
        {
            var transientAccessor = clusterState.TransientSegment.CreateChunkAccessor();
            try
            {
                if (pureTransient)
                {
                    totalShadowEntries += DrainClusterShadowSlots(clusterState, engineState, clusterState.TransientIndexSlots, ref transientAccessor,
                        ref transientAccessor, changeSet, firstWord, wordCount, resetBuffers);
                }
                else
                {
                    totalShadowEntries += DrainClusterShadowSlots(clusterState, engineState, clusterState.TransientIndexSlots, ref clusterAccessor,
                        ref transientAccessor, changeSet, firstWord, wordCount, resetBuffers);
                }
            }
            finally
            {
                transientAccessor.Dispose();
            }
        }

        if (resetBuffers)
        {
            clusterState.ClusterShadowBitmap.Clear();
            clusterState.SvShadowBitmap?.Clear();
            ThrowPendingIndexCollision(clusterState);   // the drain is complete and its buffers reset (#1342)
        }

        return totalShadowEntries;
    }

    /// <summary>True when any field in <paramref name="ixSlots"/> has captured shadow entries awaiting a drain. Null-safe: an archetype has a slot array per
    /// index home and may have only one of them.</summary>
    private static bool HasPendingShadow<TStore>(ClusterIndexSlot<TStore>[] ixSlots) where TStore : struct, IPageStore
    {
        if (ixSlots == null)
        {
            return false;
        }

        for (var s = 0; s < ixSlots.Length; s++)
        {
            for (var f = 0; f < ixSlots[s].Fields.Length; f++)
            {
                if (ixSlots[s].ShadowBuffers[f].Count > 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Opens an accessor over an index segment, threading the caller's <see cref="ChangeSet"/> only for a persisted store.</summary>
    /// <remarks>
    /// A Transient segment has nothing to log or checkpoint, and the tick-fence shadow pass makes the same distinction by hand in its two branches.
    /// Resolved by type test rather than by an overload because the caller is generic over the store; the test is a JIT-time constant per instantiation.
    /// </remarks>
    internal static ChunkAccessor<TStore> CreateIndexAccessor<TStore>(ChunkBasedSegment<TStore> segment, ChangeSet changeSet) where TStore : struct, IPageStore
        => typeof(TStore) == typeof(PersistentStore) ? segment.CreateChunkAccessor(changeSet) : segment.CreateChunkAccessor();

    /// <summary>Drains one index home's shadow buffers. See <see cref="ProcessClusterShadowEntries"/> for what each of the three stores addresses.</summary>
    private unsafe int DrainClusterShadowSlots<TIdx, TPrimary, TData>(ArchetypeClusterState clusterState, ArchetypeEngineState engineState,
        ClusterIndexSlot<TIdx>[] ixSlots, ref ChunkAccessor<TPrimary> primaryAccessor, ref ChunkAccessor<TData> dataAccessor, ChangeSet changeSet,
        int firstWord, int wordCount, bool resetBuffers)
        where TIdx : struct, IPageStore
        where TPrimary : struct, IPageStore
        where TData : struct, IPageStore
    {
        var totalShadowEntries = 0;

        // One shared write per drain instead of one per shadow entry per field (review M4). The fence drains archetypes in parallel, so this counter is a
        // store other cores may be watching; N of them bought nothing over one.
        var mutations = 0;
            // ── Nothing wrote this component, so no key in it moved ────────────────────────────────────────────────
            //
            // Capture is per ENTITY, not per field: ShadowClusterIndexedFields runs on the first write to an entity and shadows EVERY indexed field of EVERY
            // fence-maintained slot, because at that moment it cannot know which components the transaction is about to touch. The drain can know. A
            // component absent from FenceWrittenSlots was not written by anyone this tick, so every one of its shadow entries is guaranteed to compare equal
            // — and reaching that verdict costs a page-window probe and a key read each.
            //
            // Measured: the partitioning benchmark's archetype pairs a moving `Bounds` with an indexed `Tag` that nothing ever writes, which is the ordinary
            // shape of a component, not a contrivance. At 100 % moving the drain walked 64 000 entries per tick to prove Tag had not changed — 22 % of the
            // entire fence.
            //
            // Gated on SlotReleasesThisTick as well, and that second term is what makes this exact rather than merely plausible. The loop below is not only
            // a compare: its `occupancy == 0` branch is the destroy-side index REMOVAL for fence-maintained slots. An entity written for component T and then
            // destroyed needs its indexed component S taken out of the tree, and S is precisely what the written-slot test would skip. With no releases at all
            // this tick that case cannot exist. With releases, the drain runs in full, exactly as before.
            //
            // `writtenSlots != 0` is the third term and it is a FAIL-SAFE, not an optimisation. Zero is ambiguous: it means "nothing was written" on the
            // paths that maintain WrittenSlotUnion, and "this path does not maintain it" everywhere else — and a pure-Transient archetype is the second kind.
            // Its writes never reach the SetDirty overload that records a component slot, so the union stays zero while the shadow buffers fill, and a gate
            // that trusted the zero skipped every drain and left the tree on the pre-mutation key
            // (ClusterPureTransientIndexTests.Mutate_MovesTheKeyInTheTreeAtTheFence, caught exactly this). A non-empty buffer with an empty union is a
            // contradiction, and the honest response to a contradiction is to do the work.
            var writtenSlots = clusterState.FenceWrittenSlots;
            var skipUnwritten = writtenSlots != 0 && Volatile.Read(ref clusterState.SlotReleasesThisTick) == 0;

            for (var s = 0; s < ixSlots.Length; s++)
            {
                ref var ixSlot = ref ixSlots[s];
                var slotUnwritten = skipUnwritten && (writtenSlots & (1 << ixSlot.Slot)) == 0;

                for (var f = 0; f < ixSlot.Fields.Length; f++)
                {
                    var buffer = ixSlot.ShadowBuffers[f];
                    var count = buffer.Count;
                    if (count == 0)
                    {
                        continue;
                    }

                    if (slotUnwritten)
                    {
                        // Reset, not skip: the entries describe THIS tick and must not be seen by the next one, whose FenceWrittenSlots may well include
                        // this component. Leaving them queued would replay stale old-keys against a tree that has since moved.
                        if (resetBuffers)
                        {
                            buffer.Reset();
                        }

                        continue;
                    }

                    ref var field = ref ixSlot.Fields[f];

                    // Walk the buffer in ascending cluster order rather than in the order user code happened to write the entities (#882). The two
                    // GetChunkAddress calls below are the drain's whole cost on the common path — the one where the indexed field did not actually change —
                    // and in append order they miss the accessor's 32-page window on nearly every entry. See BuildShadowDrainOrder for the measurement.
                    //
                    // One behaviour this reorders, deliberately: with two entities colliding on a UNIQUE key inside one drain,
                    // Transaction.RejectUniqueIndexCollision below rejects whichever it reaches SECOND, so which of the two is rejected now follows cluster
                    // order instead of write order. Both are legal and neither is promised by any rule — but NOTHING PINS IT: no fixture in this repo
                    // declares a unique cluster index and drives two colliding writes through one drain, so this paragraph is the only record that the
                    // choice moved.
                    // The atomic path orders the buffer here, into the archetype's scratch. A slice reads the plan the head built once for the whole
                    // buffer and takes its own clusters' contiguous range of it (#886 lead D) — the field's ChunkId column is read once per tick, not
                    // three times per slice.
                    var order = resetBuffers 
                        ? clusterState.BuildShadowDrainOrder(buffer, count) : buffer.DrainOrderForClusters(firstWord, firstWord + wordCount);
                    var planBase = resetBuffers ? 0 : buffer.PlanPositionOf(firstWord);   // a slice stages at its entries' plan positions
                    var included = order.Length;
                    totalShadowEntries += included;
                    var idxAccessor = CreateIndexAccessor(field.Index.Segment, changeSet);

                    // Batch mode for the field's tree operations (#1346): each Move / MoveValue rents this thread's warm accessors and, outside batch mode,
                    // commits their dirty pages on every return — a page marked, recorded in the ChangeSet and unmarked again for each of the 3 to 6 pages one
                    // move touches. In batch mode the marks stay until an exit, which commits them once through the index accessor's ChangeSet (a Prep
                    // slice's carries its chunk's); the commit path's publish does the same (Transaction.cs). Per thread: each Prep slice worker enters and
                    // exits its own. Until an exit the touched pages keep an active writer, which a checkpoint skips — so, as the publish does, the batch is
                    // flushed every 1 024 entries: a checkpoint overlapping a long drain would otherwise skip those pages on every coverage pass.
                    // The order is ascending by cluster, so one cluster's entries come in a run: its bases are resolved once per run, and the element-id
                    // writes of a run are recorded once, after its last one (#1346) — the record must follow the stores (PS-10, CP-04), and every store of the
                    // run is to the same page.
                    var runChunk = -1;
                    byte* primaryBase = null;
                    byte* dataBase = null;
                    if (resetBuffers)
                    {
                        buffer.PrepareMoves(count);   // the atomic path stages and applies within this field; the slices' staging is sized at the head
                    }

                    // Per field, not per entry: the column's place in the cluster, the key's place in the component, the views watching the field.
                    var compSize = clusterState.Layout.ComponentSize(ixSlot.Slot);
                    var fieldInComponent = clusterState.Layout.ComponentOffset(ixSlot.Slot) + field.FieldOffset;
                    var fieldSize = field.FieldSize;
                    var fieldViews = engineState.SlotToComponentTable[ixSlot.Slot].ViewRegistry.GetViewsForField(f);

                    ChunkBasedSegment<TIdx>.EnterBatchMode();
                    try
                    {
                        for (var k = 0; k < included; k++)
                        {
                            if ((k & 0x3FF) == 0x3FF)
                            {
                                ChunkBasedSegment<TIdx>.ExitBatchMode();
                                ChunkBasedSegment<TIdx>.EnterBatchMode();
                            }

                            ref var entry = ref buffer[order[k]];
                            var clusterChunkId = entry.ChunkId >> 6;   // entityIndex → chunkId
                            var slotIndex = entry.ChunkId & 0x3F;      // entityIndex → slot

                            // Check occupancy (entity may have been destroyed this tick). The occupancy word and the elementId tail come from the PRIMARY
                            // segment; this slot's component bytes come from the DATA one. They are the same chunk of the same segment for a SingleVersion /
                            // Versioned slot, and different segments for a Transient slot in a mixed archetype (#655).
                            if (clusterChunkId != runChunk)
                            {
                                runChunk = clusterChunkId;
                                primaryBase = primaryAccessor.GetChunkAddress(clusterChunkId);
                                dataBase = dataAccessor.GetChunkAddress(clusterChunkId);
                            }

                            var occupancy = *(ulong*)primaryBase;
                            if ((occupancy & (1UL << slotIndex)) == 0)
                            {
                                // Entity destroyed — remove old index entry using shadow value
                                mutations++;   // (#665)
                                var destroyOldKey = entry.OldKey;
                                if (field.AllowMultiple)
                                {
                                    // Remove only THIS entity's (key, clusterLocation) element — Remove(key) would drop the whole buffer and
                                    // take every sibling sharing the value with it (issue #659; same rule as the destroy and commit paths).
                                    // ClearSlotMetadata zeroes occupancy, EnabledBits and the EntityIds slot but leaves the elementId tail
                                    // intact, so it is still readable here even though the slot is already released.
                                    var destroyElementId = *(int*)(primaryBase + clusterState.Layout.IndexElementIdOffset(field.MultiFieldIndex, slotIndex));
                                    field.Index.RemoveValue(&destroyOldKey, destroyElementId, entry.ChunkId, ref idxAccessor);
                                }
                                else
                                {
                                    field.Index.Remove(&destroyOldKey, out _, ref idxAccessor);
                                }

                                // Notify views of deletion (same pattern as ProcessShadowFieldEntries)
                                var table = engineState.SlotToComponentTable[ixSlot.Slot];
                                var delViews = table.ViewRegistry.GetViewsForField(f);
                                for (var v = 0; v < delViews.Length; v++)
                                {
                                    var reg = delViews[v];
                                    if (reg.DeltaBuffer.IsClosed)
                                    {
                                        continue;
                                    }

                                    var delFlags = (byte)((f & 0x3F) | 0x80); // isDeletion
                                    QueryPathProbe.PrePublishAppendHook?.Invoke();
                                    reg.DeltaBuffer.TryAppend(entry.EntityPK, entry.OldKey, default, 0, delFlags, reg.ComponentTag);
                                }

                                continue;
                            }

                            // Read current (post-mutation) field value from cluster SoA
                            var fieldPtr = dataBase + fieldInComponent + slotIndex * compSize;
                            var oldKey = entry.OldKey;
                            var newKey = KeyBytes8.FromPointer(fieldPtr, fieldSize);

                            if (oldKey.RawValue == newKey.RawValue)
                            {
                                continue; // Field didn't actually change
                            }

                            mutations++;   // past the guard, so this is real tree work (#665)

                            // Staged, not applied (#1346): the field's moves are applied in one batch once its drain is done — below on the atomic path,
                            // after the Prep slices by the IndexMoves phase and the tail (ApplyStagedIndexMoves). One Move / MoveValue per changed key cost
                            // ~350–450 ns, nearly all of it per call: a descent, a latch, the accessors' rent and return. An AllowMultiple move carries the
                            // entity's element id (the cluster's elementId tail, read from the primary segment); the batch writes the new one back (#659). A
                            // unique collision is decided on the batch's final state (#1342) and raised once the drain has reset its buffers (#675).
                            var move = new IndexMove
                            {
                                OldKey = oldKey,
                                NewKey = newKey,
                                Value = entry.ChunkId,   // entityIndex = clusterLocation
                                ElementId = field.AllowMultiple
                                    ? *(int*)(primaryBase + clusterState.Layout.IndexElementIdOffset(field.MultiFieldIndex, slotIndex))
                                    : 0,
                            };
                            if (resetBuffers)
                            {
                                buffer.StageMove(in move);
                            }
                            else
                            {
                                buffer.StageMoveAt(planBase + k, in move);
                            }

                            // Notify registered views (same pattern as ProcessShadowFieldEntries)
                            {
                                var views = fieldViews;
                                for (var v = 0; v < views.Length; v++)
                                {
                                    var reg = views[v];
                                    if (reg.DeltaBuffer.IsClosed)
                                    {
                                        continue;
                                    }

                                    var flags = (byte)(f & 0x3F);
                                    QueryPathProbe.PrePublishAppendHook?.Invoke();
                                    reg.DeltaBuffer.TryAppend(entry.EntityPK, oldKey, newKey, 0, flags, reg.ComponentTag);
                                }
                            }
                        }

                        if (resetBuffers)
                        {
                            ApplyStagedMoves(clusterState, ref field, buffer, ref primaryAccessor, ref idxAccessor);
                        }
                    }
                    finally
                    {
                        try
                        {
                            ChunkBasedSegment<TIdx>.ExitBatchMode();
                        }
                        finally
                        {
                            idxAccessor.Dispose();   // even if the exit's commit throws: an undisposed accessor keeps its pages' active writers (CP-13)
                        }
                    }

                    if (resetBuffers)
                    {
                        buffer.Reset();
                    }
                }
            }

        // Through the padded field, atomically: W slices of one archetype fold into it at once (#886 lead D). The statistics worker only compares it
        // to a threshold.
        Interlocked.Add(ref clusterState._mutationsSinceRebuild.Value, mutations);
        return totalShadowEntries;
    }

    /// <summary>
    /// Applies one field's staged moves in one batch (#1346) and writes each AllowMultiple entity's new element id into its cluster's elementId tail.
    /// </summary>
    /// <remarks>
    /// The tail writes are recorded per cluster run, after the run's last store (PS-10, #1171): unrecorded, Migrate's loads could evict the page before the
    /// fence's WAL emit recorded it, Migrate then read the old id from the reloaded image, its location update named a chunk that no longer held the element,
    /// and the index kept the entity at the slot it had left. A run is noted before the next one's chunk is mapped, so the noted page is still the one written.
    /// A unique collision is kept in <see cref="ArchetypeClusterState.PendingIndexCollision"/> for the caller to raise once its drain is complete.
    /// </remarks>
    private static unsafe void ApplyStagedMoves<TIdx, TPrimary>(ArchetypeClusterState clusterState, ref ClusterIndexField<TIdx> field,
        FieldShadowBuffer buffer, ref ChunkAccessor<TPrimary> primaryAccessor, ref ChunkAccessor<TIdx> idxAccessor)
        where TIdx : struct, IPageStore
        where TPrimary : struct, IPageStore
    {
        var moves = buffer.StagedMoves;
        if (moves.Length == 0)
        {
            return;
        }

        // Prepared by the parallel fence's IndexMoves phase, whose workers applied its ranges: only the structural remainder is left. Otherwise whole.
        var outcome = buffer.MoveRangeCount > 0
            ? field.Index.FinishMoveBatch(moves, buffer.MoveRanges.AsSpan(0, buffer.MoveRangeCount), ref idxAccessor)
            : field.Index.ApplyMoves(moves, ref idxAccessor);
        if (outcome.Misses > 0)
        {
            Interlocked.Add(ref BTreeMoveValueMisses.Count, outcome.Misses);
        }

        if (field.AllowMultiple)
        {
            var runChunk = -1;
            byte* runBase = null;
            for (var i = 0; i < moves.Length; i++)
            {
                var location = moves[i].Value;
                if (location >> 6 != runChunk)
                {
                    if (runBase != null)
                    {
                        clusterState.NoteClusterPageModifiedAt(runBase);
                    }

                    runChunk = location >> 6;
                    runBase = primaryAccessor.GetChunkAddress(runChunk, true);
                }

                *(int*)(runBase + clusterState.Layout.IndexElementIdOffset(field.MultiFieldIndex, location & 63)) = moves[i].ElementId;
            }

            if (runBase != null)
            {
                clusterState.NoteClusterPageModifiedAt(runBase);
            }
        }

        if (!field.AllowMultiple && outcome.Collisions > 0 && clusterState.PendingIndexCollision == null)
        {
            ref var collided = ref moves[outcome.FirstCollision];
            var key = collided.NewKey;
            var holder = field.Index.TryGet(&key, ref idxAccessor);
            clusterState.PendingIndexCollision = new InvalidOperationException(
                $"unique index collision: cluster location {collided.Value} is being indexed under a key already held by the entity at cluster location "
                + $"{(holder.IsSuccess ? holder.Value : -1)}. A unique index stores one entity per key, so writing this would make the incumbent unreachable "
                + "through the index while it remains present in the data. Declare the field [Index(AllowMultiple = true)] if its values are meant to repeat. "
                + $"See https://github.com/Log2n-io/Typhon/issues/675. ({outcome.Collisions} collision(s) this tick.)");
        }

        buffer.ClearStagedMoves();   // not PrepareMoves(0): that gives a large staging back, and the next tick's drain would allocate it again
    }

    /// <summary>Test seam: called by each IndexMoves work item before its range is applied; a throw there leaves the range unapplied, its tree
    /// healthy.</summary>
    internal static Action IndexMoveRangeProbe;

    /// <summary>Marks a work item's field as one of the archetype's Transient index slots (<see cref="IndexMoveFieldCode"/>).</summary>
    internal const int IndexMoveTransientFlag = 1 << 30;

    /// <summary>A field of an archetype's index slots, as an IndexMoves work item names it: the slot array, the slot, the field.</summary>
    internal static int IndexMoveFieldCode(bool transient, int slot, int field) => (transient ? IndexMoveTransientFlag : 0) | (slot << 12) | field;

    /// <summary>
    /// The parallel fence's IndexMoves phase, serial half (#1346): for every archetype whose Prep ran as slices, packs each field's staged moves and cuts
    /// the batch into at most <paramref name="desiredParts"/> leaf-disjoint key ranges, which the phase's workers gather, sort and apply. The tail
    /// (<see cref="ApplyStagedIndexMoves"/>) finishes each batch. Single-threaded: the phase's Prepare.
    /// </summary>
    internal void PrepareStagedIndexMoveBatches(int desiredParts)
    {
        var states = _archetypeStates;
        if (states == null)
        {
            return;
        }

        for (var aid = 0; aid < states.Length; aid++)
        {
            var clusterState = states[aid]?.ClusterState;
            if (clusterState == null || !clusterState.PrepSliceable)
            {
                continue;
            }

            PrepareMoveBatches(clusterState.IndexSlots, desiredParts);
            PrepareMoveBatches(clusterState.TransientIndexSlots, desiredParts);
        }
    }

    private static void PrepareMoveBatches<TStore>(ClusterIndexSlot<TStore>[] ixSlots, int desiredParts) where TStore : struct, IPageStore
    {
        for (var s = 0; ixSlots != null && s < ixSlots.Length; s++)
        {
            for (var f = 0; f < ixSlots[s].Fields.Length; f++)
            {
                var buffer = ixSlots[s].ShadowBuffers[f];
                buffer.CompactStagedMoves();
                buffer.MoveRangeCount = 0;
                var moves = buffer.StagedMoves;
                if (moves.Length == 0)
                {
                    continue;
                }

                var tree = ixSlots[s].Fields[f].Index;
                if (buffer.MoveRanges.Length < desiredParts)
                {
                    buffer.MoveRanges = new IndexMoveRange[desiredParts];
                }

                try
                {
                    var accessor = tree.Segment.CreateChunkAccessor();
                    try
                    {
                        buffer.MoveRangeCount = tree.PrepareMoveBatch(moves, desiredParts, buffer.MoveRanges, ref accessor);
                    }
                    finally
                    {
                        accessor.Dispose();
                    }
                }
                catch (Exception e)
                {
                    // Not thrown from the phase's Prepare: that would fail Migrate, whose Prepare runs every archetype's tail, on every tick the tree stays
                    // faulted. The field emits no work item; the tail applies its batch whole (a faulted tree throws there, field by field) and raises this.
                    buffer.MoveRangeCount = 0;
                    buffer.MoveRangeFailure ??= e;
                }
            }
        }
    }

    /// <summary>
    /// The parallel fence's IndexMoves phase, one work item: applies range <paramref name="range"/> of one field's prepared batch, concurrently with the
    /// batch's other ranges. A range that throws is raised by the tail, after every batch is finished: the tree is faulted and <c>FinishMoveBatch</c>
    /// raises it, or it is not and the tail applies the range then raises <see cref="FieldShadowBuffer.MoveRangeFailure"/> (#1346). Thrown here, it would
    /// fail every later phase of the fence, the tail among them, and every other tree's batch would be left applied in place but never finished.
    /// </summary>
    internal void ApplyIndexMoveRange(int archetypeId, int fieldCode, int range, ChangeSet changeSet)
    {
        var clusterState = _archetypeStates[archetypeId].ClusterState;
        var slot = (fieldCode & ~IndexMoveTransientFlag) >> 12;
        var field = fieldCode & 0xFFF;
        if ((fieldCode & IndexMoveTransientFlag) != 0)
        {
            ApplyIndexMoveRange(clusterState.TransientIndexSlots, slot, field, range, changeSet);
        }
        else
        {
            ApplyIndexMoveRange(clusterState.IndexSlots, slot, field, range, changeSet);
        }
    }

    private static void ApplyIndexMoveRange<TStore>(ClusterIndexSlot<TStore>[] ixSlots, int slot, int field, int range, ChangeSet changeSet)
        where TStore : struct, IPageStore
    {
        var buffer = ixSlots[slot].ShadowBuffers[field];
        var tree = ixSlots[slot].Fields[field].Index;
        var accessor = CreateIndexAccessor(tree.Segment, changeSet);
        try
        {
            IndexMoveRangeProbe?.Invoke();
            tree.ApplyMoveRange(buffer.StagedMoves, ref buffer.MoveRanges[range], ref accessor);
        }
        catch (Exception e)
        {
            // Faulted: FinishMoveBatch raises the fault in the tail. Not: the range is not applied, FinishMoveBatch applies it, and the tail raises this.
            Interlocked.CompareExchange(ref buffer.MoveRangeFailure, e, null);
        }
        finally
        {
            accessor.Dispose();
        }
    }

    /// <summary>
    /// The serial tail's half of the sliced shadow drain (#1346): finishes every field's batch — the IndexMoves phase applied its in-place part — or applies
    /// it whole. Before the buffers are reset and before Migrate, which reads the elementId tails and the trees. Every field is finished even when one
    /// throws; the first exception is returned, for the tail to raise once every archetype's tail has run.
    /// </summary>
    internal unsafe Exception ApplyStagedIndexMoves(ArchetypeClusterState clusterState, ChangeSet changeSet)
    {
        CompactStagedMoves(clusterState.IndexSlots);
        CompactStagedMoves(clusterState.TransientIndexSlots);
        if (!HasStagedMoves(clusterState.IndexSlots) && !HasStagedMoves(clusterState.TransientIndexSlots))
        {
            return null;
        }

        Exception failure = null;

        using var epoch = EpochGuard.Enter(EpochManager);
        if (clusterState.ClusterSegment == null)
        {
            var transientAccessor = clusterState.TransientSegment.CreateChunkAccessor();
            try
            {
                ApplyStagedMoves(clusterState, clusterState.TransientIndexSlots, ref transientAccessor, changeSet, ref failure);
            }
            finally
            {
                transientAccessor.Dispose();
            }

            return failure;
        }

        var clusterAccessor = clusterState.ClusterSegment.CreateChunkAccessor(changeSet);
        try
        {
            ApplyStagedMoves(clusterState, clusterState.IndexSlots, ref clusterAccessor, changeSet, ref failure);
            ApplyStagedMoves(clusterState, clusterState.TransientIndexSlots, ref clusterAccessor, changeSet, ref failure);
        }
        finally
        {
            clusterAccessor.Dispose();
        }

        return failure;
    }

    private static void ApplyStagedMoves<TIdx, TPrimary>(ArchetypeClusterState clusterState, ClusterIndexSlot<TIdx>[] ixSlots,
        ref ChunkAccessor<TPrimary> primaryAccessor, ChangeSet changeSet, ref Exception failure)
        where TIdx : struct, IPageStore
        where TPrimary : struct, IPageStore
    {
        for (var s = 0; ixSlots != null && s < ixSlots.Length; s++)
        {
            for (var f = 0; f < ixSlots[s].Fields.Length; f++)
            {
                var buffer = ixSlots[s].ShadowBuffers[f];
                if (buffer.StagedMoves.Length == 0)
                {
                    continue;
                }

                ref var field = ref ixSlots[s].Fields[f];
                var rangeFailure = buffer.MoveRangeFailure;
                try
                {
                    var idxAccessor = CreateIndexAccessor(field.Index.Segment, changeSet);
                    try
                    {
                        ApplyStagedMoves(clusterState, ref field, buffer, ref primaryAccessor, ref idxAccessor);
                    }
                    finally
                    {
                        idxAccessor.Dispose();
                    }

                    failure ??= rangeFailure;
                }
                catch (Exception e)
                {
                    // The other fields are still finished — the IndexMoves phase applied every batch's in-place part. Nothing of this one is kept for a
                    // replay: a batch that could not finish faulted its tree, and one that did must not be applied twice (the tail resets every buffer).
                    failure ??= e;
                }
            }
        }
    }

    private static void CompactStagedMoves<TStore>(ClusterIndexSlot<TStore>[] ixSlots) where TStore : struct, IPageStore
    {
        for (var s = 0; ixSlots != null && s < ixSlots.Length; s++)
        {
            for (var f = 0; f < ixSlots[s].Fields.Length; f++)
            {
                ixSlots[s].ShadowBuffers[f].CompactStagedMoves();
            }
        }
    }

    private static bool HasStagedMoves<TStore>(ClusterIndexSlot<TStore>[] ixSlots) where TStore : struct, IPageStore
    {
        for (var s = 0; ixSlots != null && s < ixSlots.Length; s++)
        {
            for (var f = 0; f < ixSlots[s].Fields.Length; f++)
            {
                if (ixSlots[s].ShadowBuffers[f].StagedMoves.Length > 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Raises the collision a batched index move left pending (<see cref="ArchetypeClusterState.PendingIndexCollision"/>), once.</summary>
    private static void ThrowPendingIndexCollision(ArchetypeClusterState clusterState)
    {
        var pending = clusterState.PendingIndexCollision;
        if (pending != null)
        {
            clusterState.PendingIndexCollision = null;
            throw pending;
        }
    }

    /// <summary>
    /// Processes all shadow entries for a single indexed field, updating the B+Tree index and notifying views.
    /// Generic over TStore to support both PersistentStore (Versioned/SV) and TransientStore paths.
    /// </summary>
    private static unsafe void ProcessShadowFieldEntries<TStore>(ComponentTable table, int fieldIdx, ref IndexedFieldInfo ifi,
        FieldShadowBuffer buffer, int count, BTreeBase<TStore> index, ref ChunkAccessor<TStore> compAccessor, ref ChunkAccessor<TStore> idxAccessor)
        where TStore : struct, IPageStore
    {
        for (var e = 0; e < count; e++)
        {
            ref var entry = ref buffer[e];

            // Check if entity was destroyed this tick.
            // PrepareEcsDestroys handles non-shadowed destroys; here we handle shadowed (mutated-then-destroyed).
            if (table.IsChunkDestroyed(entry.ChunkId))
            {
                // Entity is dead — remove old index entry using shadow value (matches current index key).
                // Copy to local to allow address-of on stack variable.
                var destroyOldKey = entry.OldKey;
                if (index.AllowMultiple)
                {
                    var ptr = compAccessor.GetChunkAddress(entry.ChunkId);
                    var elementId = *(int*)(ptr + ifi.OffsetToIndexElementId);
                    index.RemoveValue(&destroyOldKey, elementId, entry.ChunkId, ref idxAccessor);
                }
                else
                {
                    index.Remove(&destroyOldKey, out _, ref idxAccessor);
                }

                // Notify views of deletion
                var delViews = table.ViewRegistry.GetViewsForField(fieldIdx);
                for (var v = 0; v < delViews.Length; v++)
                {
                    var reg = delViews[v];
                    if (reg.DeltaBuffer.IsClosed)
                    {
                        continue;
                    }

                    var delFlags = (byte)((fieldIdx & 0x3F) | 0x80); // isDeletion
                    QueryPathProbe.PrePublishAppendHook?.Invoke();
                    reg.DeltaBuffer.TryAppend(entry.EntityPK, entry.OldKey, default, 0, delFlags, reg.ComponentTag);
                }

                continue;
            }

            // Read current (post-mutation) field value
            var chunkPtr = compAccessor.GetChunkAddress(entry.ChunkId);
            var newFieldPtr = chunkPtr + ifi.OffsetToField;
            var oldKey = entry.OldKey;
            var newKey = KeyBytes8.FromPointer(newFieldPtr, ifi.Size);

            // Skip if field value didn't actually change
            if (oldKey.RawValue == newKey.RawValue)
            {
                continue;
            }

            // Update B+Tree index
            if (index.AllowMultiple)
            {
                var elementId = *(int*)(chunkPtr + ifi.OffsetToIndexElementId);
                var newElementId = index.MoveValueOrReindex(&oldKey, newFieldPtr, elementId, entry.ChunkId, ref idxAccessor);
                // Write back new element ID — page is already dirty from the mutation that triggered shadowing
                *(int*)(chunkPtr + ifi.OffsetToIndexElementId) = newElementId;
            }
            else
            {
                index.Move(&oldKey, newFieldPtr, entry.ChunkId, ref idxAccessor);
            }

            // Notify registered views
            var views = table.ViewRegistry.GetViewsForField(fieldIdx);
            for (var v = 0; v < views.Length; v++)
            {
                var reg = views[v];
                if (reg.DeltaBuffer.IsClosed)
                {
                    continue;
                }

                var flags = (byte)(fieldIdx & 0x3F);
                QueryPathProbe.PrePublishAppendHook?.Invoke();
                reg.DeltaBuffer.TryAppend(entry.EntityPK, oldKey, newKey, 0, flags, reg.ComponentTag);
            }
        }
    }
}
