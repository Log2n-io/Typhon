# Benchmark Regression Report

**Date:** 2026-12-15T15:29:55Z
**Commit:** a3e4d48 (fix/benchmark-nvme-project-root)
**Environment:** Intel Xeon Platinum 8151 CPU 3.40GHz | Linux Ubuntu 22.04.5 LTS (Jammy Jellyfish) | .NET 11.0.1
**Baseline age:** 148.8 days (**STALE**)

> [!CAUTION]
> The baseline is not comparable with this run, so 91 benchmark(s) are reported as `stale_baseline` rather than as regressions or improvements:
>
> - dotnetVersion changed: 10.0.10 -> 11.0.1
>
> Machine drift and unrelated commits both push the same way, so an incomparable baseline can only invent regressions, never hide them. Re-measure anything you care about against its own parent commit, in one session, on one machine, before investigating it.

## Summary

| Status | Count |
|--------|-------|
| Regression | 0 |
| Improvement | 0 |
| Stable | 0 |
| Noisy (filtered) | 0 |
| Stale baseline (not judged) | 91 |
| Insufficient Data | 93 |

## Regressions

No regressions detected.

## Improvements

No improvements detected.

## Not judged — baseline not comparable (91)

| Benchmark | Current | Previous | Change (NOT a verdict) | Why not judged |
|-----------|---------|----------|------------------------|----------------|
| EcsQueryBenchmarks.PolymorphicQuery_Count | 5.65 us | 237.11 us | -97.6% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| EcsQueryBenchmarks.ExactQuery_Count | 3.74 us | 116.46 us | -96.8% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| EpochGuardBenchmarks.MinActiveEpoch | 2.22 ns | 1.18 ns | +88.0% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| EcsQueryBenchmarks.WhereField_Count | 135.06 us | 710.83 us | -81.0% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| AccessControlBenchmarks.SharedLock_Contended (ThreadCount=8) | 1.62 us | 5.04 us | -67.9% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| CascadeDeleteBenchmarks.CascadeDeleteAll (ParentCount=100&ChildrenPerParent=10) | 5.12 us | 15.59 us | -67.2% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| EcsQueryBenchmarks.EnableDisable_1000 | 119.78 us | 353.59 us | -66.1% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| CascadeDeleteBenchmarks.CascadeDeleteAll (ParentCount=100&ChildrenPerParent=100) | 4.92 us | 14.50 us | -66.0% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| WorkloadBenchmarks.WriteHeavy_Batch | 179.49 us | 515.80 us | -65.2% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| EpochGuardBenchmarks.EnterExit | 16.75 ns | 10.28 ns | +62.9% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| AccessControlBenchmarks.SharedLock_Contended (ThreadCount=2) | 332.80 ns | 841.00 ns | -60.4% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| WorkloadBenchmarks.WriteHeavy_SvIndexed_Batch | 273.18 us | 685.17 us | -60.1% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| IndexLookupBenchmarks.PrimaryKey_BatchSequential | 13.61 us | 33.66 us | -59.6% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| TransactionBenchmarks.Transaction_BulkRead (EntityCount=1000) | 127.39 us | 314.93 us | -59.5% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| AccessControlBenchmarks.SharedLock_Contended (ThreadCount=4) | 1.18 us | 2.64 us | -55.5% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| TransactionBenchmarks.Transaction_BulkRead (EntityCount=100) | 14.64 us | 30.98 us | -52.8% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| EcsQueryBenchmarks.Enabled_Query_Count | 131.22 us | 259.76 us | -49.5% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| WorkloadBenchmarks.ReadHeavy_90_10 | 29.21 us | 56.18 us | -48.0% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| IndexLookupBenchmarks.PrimaryKey_BatchRandom | 23.49 us | 40.59 us | -42.1% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| BTreeMicroBenchmarks.SequentialScan_100 | 154.52 ns | 259.03 ns | -40.3% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| String64Benchmarks.Compare_Equal | 5.84 ns | 4.20 ns | +38.9% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| PagedMMFBenchmarks.CacheHit | 14.62 ns | 10.65 ns | +37.3% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| String64Benchmarks.Compare_Order | 5.61 ns | 4.12 ns | +36.4% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| CascadeDeleteBenchmarks.CascadeDeleteAll (ParentCount=10&ChildrenPerParent=10) | 1.50 us | 2.35 us | -36.4% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| CascadeDeleteBenchmarks.CascadeDeleteAll (ParentCount=10&ChildrenPerParent=100) | 1.50 us | 2.32 us | -35.3% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| EpochGuardBenchmarks.MinActiveEpoch_WhilePinned | 24.10 ns | 17.95 ns | +34.2% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| ClusterRegressionBenchmarks.ClusterIteration_SV | 20.33 us | 15.57 us | +30.6% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| PagedMMFBenchmarks.CacheMiss | 14.22 ns | 10.92 ns | +30.2% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| BTreeMicroBenchmarks.Lookup_Hit | 243.41 ns | 345.01 ns | -29.4% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| BTreeMicroBenchmarks.Lookup_Miss | 245.49 ns | 347.11 ns | -29.3% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| EpochGuardBenchmarks.NestedThreeLevels | 24.28 ns | 18.93 ns | +28.3% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| ComponentTableBenchmarks.UpdateComponent_SingleField | 5.31 us | 4.23 us | +25.5% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| EcsQueryBenchmarks.Query_Any | 1.18 us | 956.95 ns | +23.1% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| ClusterRegressionBenchmarks.ClusterRandomAccess_Mixed | 20.15 us | 25.99 us | -22.5% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| ChunkAccessorBenchmarks.Dispose_16Slots | 208.19 ns | 172.17 ns | +20.9% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| ClusterRegressionBenchmarks.OrderedQuery_Take100 | 14.28 us | 17.82 us | -19.9% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| WorkloadBenchmarks.MultiComponent_Crud | 10.90 us | 9.11 us | +19.6% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| ClusterRegressionBenchmarks.IndexedQuery_1Percent | 10.20 us | 12.13 us | -16.0% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| ClusterRegressionBenchmarks.ClusterIteration_MixedSvVersioned | 21.08 us | 18.21 us | +15.8% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| String64Benchmarks.Construct_FromString | 20.66 ns | 18.02 ns | +14.6% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| SpawnBatchBenchmarks.SpawnBatch_SOA (EntityCount=1000) | 438.02 us | 394.39 us | +11.1% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| ClusterRegressionBenchmarks.VersionedWriteCommit | 158.97 us | 143.76 us | +10.6% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| WorkloadBenchmarks.CrudLifecycle | 8.42 us | 9.33 us | -9.7% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| FindNextUnsetBenchmarks.FindNextUnset_Sparse25 | 6.03 ns | 6.67 ns | -9.6% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| SpawnBatchBenchmarks.SpawnBatch_SharedValues (EntityCount=1000) | 471.43 us | 433.67 us | +8.7% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| ChunkAccessorBenchmarks.MRU_Hit | 2.36 ns | 2.58 ns | -8.6% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| StrictModeOffPathBenchmarks.EmptyMethod (LoopCount=1024) | 382.04 ns | 416.04 ns | -8.2% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| SpawnBatchBenchmarks.SpawnBatch_SharedValues (EntityCount=100) | 45.56 us | 42.31 us | +7.7% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| PagedMMFBenchmarks.PageAllocation | 1.42 us | 1.53 us | -7.1% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| AccessControlBenchmarks.Promotion_SharedToExclusive (ThreadCount=2) | 41.18 ns | 44.16 ns | -6.8% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| TyphonEventOffPathBenchmarks.BeginEcsSpawn_OffPath (LoopCount=1024) | 3.61 us | 3.86 us | -6.5% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| ChunkAccessorBenchmarks.Eviction_17Chunks | 6.05 ns | 5.69 ns | +6.4% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| AccessControlBenchmarks.Promotion_SharedToExclusive (ThreadCount=8) | 41.61 ns | 44.34 ns | -6.1% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| BTreeMicroBenchmarks.Delete_Reinsert | 859.37 ns | 914.66 ns | -6.0% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| AccessControlBenchmarks.Promotion_SharedToExclusive (ThreadCount=4) | 41.69 ns | 44.30 ns | -5.9% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| BTreeMicroBenchmarks.Insert_Random | 451.38 ns | 477.65 ns | -5.5% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| AccessControlBenchmarks.ExclusiveLock_Uncontended (ThreadCount=4) | 20.66 ns | 21.81 ns | -5.3% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| String64Benchmarks.HashCode | 17.08 ns | 16.23 ns | +5.2% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| AccessControlBenchmarks.SharedLock_Uncontended (ThreadCount=8) | 19.69 ns | 18.73 ns | +5.1% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| AccessControlBenchmarks.ExclusiveLock_Uncontended (ThreadCount=8) | 20.61 ns | 21.69 ns | -5.0% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| TyphonEventOffPathBenchmarks.BeginEcsSpawn_WithOptional_OffPath (LoopCount=1024) | 4.89 us | 5.14 us | -4.9% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| TransactionBenchmarks.Transaction_BulkUpdate (EntityCount=100) | 118.11 us | 113.16 us | +4.4% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| TransactionBenchmarks.Transaction_BulkUpdate (EntityCount=1000) | 1.19 ms | 1.24 ms | -4.1% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| AccessControlBenchmarks.SharedLock_Uncontended (ThreadCount=4) | 19.49 ns | 18.73 ns | +4.1% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| AccessControlBenchmarks.ExclusiveLock_Uncontended (ThreadCount=2) | 20.88 ns | 21.64 ns | -3.5% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| BTreeMicroBenchmarks.Insert_Sequential | 406.59 ns | 393.07 ns | +3.4% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| AccessControlBenchmarks.SharedLock_Uncontended (ThreadCount=2) | 19.44 ns | 18.87 ns | +3.0% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| TyphonEventOffPathBenchmarks.EmptyMethod (LoopCount=1024) | 414.25 ns | 425.90 ns | -2.7% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| TransactionBenchmarks.Transaction_CreateReadCommit (EntityCount=100) | 6.39 us | 6.22 us | +2.7% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| TransactionBenchmarks.Transaction_CreateReadCommit (EntityCount=1000) | 6.34 us | 6.51 us | -2.7% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| AccessControlSmallBenchmarks.ExclusiveLock_Uncontended | 18.02 ns | 18.51 ns | -2.6% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| AccessControlSmallBenchmarks.Promotion_SharedToExclusive | 35.70 ns | 36.36 ns | -1.8% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| RevisionBenchmarks.Read_SingleVersion | 1.51 us | 1.53 us | -1.4% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| ComponentTableBenchmarks.ReadComponent_ById | 1.55 us | 1.53 us | +1.3% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| StrictModeOffPathBenchmarks.Require_ConditionTrue_OffPath (LoopCount=1024) | 9.84 us | 9.77 us | +0.8% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| AccessControlSmallBenchmarks.SharedLock_Uncontended | 17.41 ns | 17.30 ns | +0.6% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| IndexLookupBenchmarks.DeleteEntity_SingleComponent | 9.88 us | 9.82 us | +0.6% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| SpawnBatchBenchmarks.SingleSpawnLoop (EntityCount=1000) | 527.17 us | 530.11 us | -0.6% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| RevisionBenchmarks.Read_50Versions | 1.52 us | 1.53 us | -0.4% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| ChunkAccessorBenchmarks.CommitChanges_AllDirty | 197.47 ns | 196.73 ns | +0.4% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| SpawnBatchBenchmarks.SingleSpawnLoop (EntityCount=100) | 51.25 us | 51.07 us | +0.3% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| FindNextUnsetBenchmarks.FindNextUnset_Dense | 6.03 ns | 6.01 ns | +0.3% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| SpawnBatchBenchmarks.SpawnBatch_SOA (EntityCount=100) | 38.03 us | 37.90 us | +0.3% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| IndexLookupBenchmarks.PrimaryKey_PointLookup | 1.49 us | 1.50 us | -0.3% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| ChunkAccessorBenchmarks.SIMD_Hit_4Chunks | 3.86 ns | 3.85 ns | +0.2% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| TyphonEventOffPathBenchmarks.BeginCheckpointCycle_OffPath (LoopCount=1024) | 4.64 us | 4.65 us | -0.2% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| ComponentTableBenchmarks.CreateEntity_SingleComponent | 6.13 us | 6.14 us | -0.2% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| FindNextUnsetBenchmarks.FindNextUnset_AlmostFull | 6.00 ns | 5.99 ns | +0.2% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| StrictModeOffPathBenchmarks.Require_ConditionFalse_OffPath (LoopCount=1024) | 9.83 us | 9.82 us | +0.1% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| RevisionBenchmarks.Read_10Versions | 1.50 us | 1.50 us | +0.1% | dotnetVersion changed: 10.0.10 -> 11.0.1 |
| TyphonEventOffPathBenchmarks.BeginBTreeInsert_OffPath (LoopCount=1024) | 2.58 us | 2.57 us | +0.0% | dotnetVersion changed: 10.0.10 -> 11.0.1 |

<details>
<summary>Stable Benchmarks (0)</summary>

No stable benchmarks.

</details>

<details>
<summary>Noisy Benchmarks (0) — filtered from regression detection</summary>

No noisy benchmarks.

</details>

<details>
<summary>Insufficient Data (93)</summary>

| Benchmark | Current |
|-----------|---------|
| BTreeConcurrentMixedBenchmarks.Mixed_95Read_5Write (ThreadCount=1) | 222.11 ns |
| BTreeConcurrentMixedBenchmarks.Mixed_95Read_5Write (ThreadCount=16) | 68.89 ns |
| BTreeConcurrentMixedBenchmarks.Mixed_95Read_5Write (ThreadCount=32) | 69.48 ns |
| BTreeConcurrentMixedBenchmarks.Mixed_95Read_5Write (ThreadCount=4) | 92.89 ns |
| BTreeConcurrentMixedBenchmarks.Mixed_95Read_5Write (ThreadCount=8) | 69.11 ns |
| BTreeConcurrentReadBenchmarks.ConcurrentLookup_RandomKeys (ThreadCount=1) | 182.94 ns |
| BTreeConcurrentReadBenchmarks.ConcurrentLookup_RandomKeys (ThreadCount=16) | 20.43 ns |
| BTreeConcurrentReadBenchmarks.ConcurrentLookup_RandomKeys (ThreadCount=32) | 16.83 ns |
| BTreeConcurrentReadBenchmarks.ConcurrentLookup_RandomKeys (ThreadCount=4) | 49.19 ns |
| BTreeConcurrentReadBenchmarks.ConcurrentLookup_RandomKeys (ThreadCount=8) | 26.27 ns |
| BTreeConcurrentSecondaryBenchmarks.SecondaryUpdate_HotLeaf (ThreadCount=1) | 696.95 ns |
| BTreeConcurrentSecondaryBenchmarks.SecondaryUpdate_HotLeaf (ThreadCount=16) | 2.20 us |
| BTreeConcurrentSecondaryBenchmarks.SecondaryUpdate_HotLeaf (ThreadCount=32) | 4.54 us |
| BTreeConcurrentSecondaryBenchmarks.SecondaryUpdate_HotLeaf (ThreadCount=4) | 1.29 us |
| BTreeConcurrentSecondaryBenchmarks.SecondaryUpdate_HotLeaf (ThreadCount=8) | 1.22 us |
| BTreeConcurrentWriteBenchmarks.ConcurrentDelete_Random (ThreadCount=1) | 807.04 ns |
| BTreeConcurrentWriteBenchmarks.ConcurrentDelete_Random (ThreadCount=16) | 673.30 ns |
| BTreeConcurrentWriteBenchmarks.ConcurrentDelete_Random (ThreadCount=32) | 1.28 us |
| BTreeConcurrentWriteBenchmarks.ConcurrentDelete_Random (ThreadCount=4) | 923.36 ns |
| BTreeConcurrentWriteBenchmarks.ConcurrentDelete_Random (ThreadCount=8) | 737.53 ns |
| BTreeConcurrentWriteBenchmarks.ConcurrentInsert_Random (ThreadCount=1) | 791.40 ns |
| BTreeConcurrentWriteBenchmarks.ConcurrentInsert_Random (ThreadCount=16) | 656.87 ns |
| BTreeConcurrentWriteBenchmarks.ConcurrentInsert_Random (ThreadCount=32) | 1.10 us |
| BTreeConcurrentWriteBenchmarks.ConcurrentInsert_Random (ThreadCount=4) | 808.23 ns |
| BTreeConcurrentWriteBenchmarks.ConcurrentInsert_Random (ThreadCount=8) | 698.58 ns |
| BTreeMicroBenchmarks.Move_CrossLeaf | 651.71 ns |
| BTreeMicroBenchmarks.Move_SameLeaf | 463.46 ns |
| BTreeMicroBenchmarks.RemoveAdd_SameKey | 852.49 ns |
| BTreeMicroBenchmarks.UpdateValue_SameKey | 297.34 ns |
| BTreeMicroBenchmarks.UpdateValues_SingleEntry | 201.97 ns |
| ClusterReclamationBenchmarks.DrainingDestroyCommit (Case=N=4500,D=100) | 885.44 us |
| ClusterReclamationBenchmarks.DrainingDestroyCommit (Case=N=4500,D=1000) | 17.48 ms |
| ClusterReclamationBenchmarks.DrainingDestroyCommit (Case=N=500,D=100) | 503.34 us |
| ClusterReclamationBenchmarks.FenceAfterDrains (Case=N=4500,D=100) | 58.08 us |
| ClusterReclamationBenchmarks.FenceAfterDrains (Case=N=4500,D=1000) | 150.38 us |
| ClusterReclamationBenchmarks.FenceAfterDrains (Case=N=500,D=100) | 50.62 us |
| ClusterRegressionBenchmarks.IndexedQuery_HighFanOut | 32.98 us |
| ClusterRegressionBenchmarks.IndexedVersionedCommit_KeyChanges | 176.41 us |
| ClusterRegressionBenchmarks.IndexedVersionedCommit_KeyUnchanged | 120.02 us |
| EcsLifecycleBenchmarks.Commit_Sv_Commit | 309.95 ns |
| EcsLifecycleBenchmarks.Commit_Sv_TickFence | 111.93 ns |
| EcsLifecycleBenchmarks.Commit_Versioned | 1.13 us |
| EcsLifecycleBenchmarks.DestroyBatch_Sv | 46.30 ns |
| EcsLifecycleBenchmarks.Destroy_Sv | 56.62 ns |
| EcsLifecycleBenchmarks.Spawn_Sv | 124.96 ns |
| EcsLifecycleBenchmarks.Spawn_Sv_Indexed | 103.90 ns |
| EcsLifecycleBenchmarks.Spawn_Transient | 95.69 ns |
| EcsLifecycleBenchmarks.Spawn_Versioned | 517.68 ns |
| EventQueueBenchmarks.IsEmpty_UntouchedQueue | 1.35 ns |
| EventQueueBenchmarks.Push_RawArrayBaseline | 0.63 ns |
| EventQueueBenchmarks.Push_ViaSharedAtomicTail | 7.17 ns |
| EventQueueBenchmarks.Push_ViaWriter | 1.61 ns |
| EventQueueBenchmarks.Reset_UntouchedQueue | 2.16 ns |
| ForeachSmallResultBenchmarks.Foreach_1 | 7.33 us |
| ForeachSmallResultBenchmarks.Foreach_10k | 1.20 ms |
| ForeachSmallResultBenchmarks.Foreach_10k_BreakAfterOne | 1.61 us |
| ForeachSmallResultBenchmarks.Foreach_16 | 8.43 us |
| ForeachSmallResultBenchmarks.Foreach_256 | 35.63 us |
| RevisionLockedWalkBenchmarks.Read_ChainPinnedByAReader | 199.22 ns |
| RevisionLockedWalkBenchmarks.Read_TrimmedChain | 108.60 ns |
| SnapshotWalkBenchmarks.ClusterEnumerator_Sv | 25.15 us |
| SnapshotWalkBenchmarks.Foreach_Sv | 1.16 ms |
| SnapshotWalkBenchmarks.TxWalk_MixedVersionedColumn | 66.96 us |
| SnapshotWalkBenchmarks.TxWalk_Sv | 39.24 us |
| SpawnLookupBenchmarks.SpawnAfterOneLookup (N=16) | 2.88 us |
| SpawnLookupBenchmarks.SpawnAfterOneLookup (N=256) | 26.18 us |
| SpawnLookupBenchmarks.SpawnAfterOneLookup (N=4096) | 430.80 us |
| SpawnLookupBenchmarks.SpawnAllThenOpenMut (N=16) | 4.68 us |
| SpawnLookupBenchmarks.SpawnAllThenOpenMut (N=256) | 54.12 us |
| SpawnLookupBenchmarks.SpawnAllThenOpenMut (N=4096) | 947.48 us |
| SpawnLookupBenchmarks.SpawnThenOpenMut (N=16) | 4.81 us |
| SpawnLookupBenchmarks.SpawnThenOpenMut (N=256) | 53.38 us |
| SpawnLookupBenchmarks.SpawnThenOpenMut (N=4096) | 899.93 us |
| StorageModeProofBenchmarks.L1_Read_SingleVersion | 2.64 ns |
| StorageModeProofBenchmarks.L1_Read_Transient | 1.68 ns |
| StorageModeProofBenchmarks.L1_Read_Versioned | 1.90 ns |
| StorageModeProofBenchmarks.L1_Write_SingleVersion | 1.33 ns |
| StorageModeProofBenchmarks.L1_Write_Transient | 1.42 ns |
| StorageModeProofBenchmarks.L2_Read_SingleVersion | 90.47 ns |
| StorageModeProofBenchmarks.L2_Read_Transient | 88.46 ns |
| StorageModeProofBenchmarks.L2_Read_Versioned | 129.83 ns |
| StorageModeProofBenchmarks.L2_Resolve_Only | 86.41 ns |
| StorageModeProofBenchmarks.L2_Write_SingleVersion | 109.12 ns |
| StorageModeProofBenchmarks.L2_Write_SingleVersion_Committed | 152.01 ns |
| StorageModeProofBenchmarks.L2_Write_Transient | 104.60 ns |
| StorageModeProofBenchmarks.L2_Write_Versioned | 794.16 ns |
| StorageModeProofBenchmarks.L3_WriteCommit_SingleVersion_Committed | 317.52 ns |
| StorageModeProofBenchmarks.L3_WriteCommit_SingleVersion_TickFence | 111.85 ns |
| StorageModeProofBenchmarks.L3_WriteCommit_Transient | 100.46 ns |
| StorageModeProofBenchmarks.L3_WriteCommit_Versioned | 1.18 us |
| TransactionBeginBenchmarks.CreateDispose_Quick | 887.29 ns |
| TransactionBeginBenchmarks.CreateDispose_ReadOnly | 308.76 ns |
| TransactionCutoffWalkBenchmarks.Cutoff_64Live | 265.86 ns |

</details>

## Trend Charts

### Category: EndToEnd
![TransactionBenchmarks.Transaction_BulkRead (EntityCount=100)](charts/TransactionBenchmarks.Transaction_BulkRead_EntityCount_100.svg)

![TransactionBenchmarks.Transaction_BulkRead (EntityCount=1000)](charts/TransactionBenchmarks.Transaction_BulkRead_EntityCount_1000.svg)

![TransactionBenchmarks.Transaction_BulkUpdate (EntityCount=100)](charts/TransactionBenchmarks.Transaction_BulkUpdate_EntityCount_100.svg)

![TransactionBenchmarks.Transaction_BulkUpdate (EntityCount=1000)](charts/TransactionBenchmarks.Transaction_BulkUpdate_EntityCount_1000.svg)

![TransactionBenchmarks.Transaction_CreateReadCommit (EntityCount=100)](charts/TransactionBenchmarks.Transaction_CreateReadCommit_EntityCount_100.svg)

![TransactionBenchmarks.Transaction_CreateReadCommit (EntityCount=1000)](charts/TransactionBenchmarks.Transaction_CreateReadCommit_EntityCount_1000.svg)

### Category: Workload
![WorkloadBenchmarks.CrudLifecycle](charts/WorkloadBenchmarks.CrudLifecycle.svg)

![WorkloadBenchmarks.MultiComponent_Crud](charts/WorkloadBenchmarks.MultiComponent_Crud.svg)

![WorkloadBenchmarks.ReadHeavy_90_10](charts/WorkloadBenchmarks.ReadHeavy_90_10.svg)

![WorkloadBenchmarks.WriteHeavy_Batch](charts/WorkloadBenchmarks.WriteHeavy_Batch.svg)

![WorkloadBenchmarks.WriteHeavy_SvIndexed_Batch](charts/WorkloadBenchmarks.WriteHeavy_SvIndexed_Batch.svg)

### Category: ECS
![CascadeDeleteBenchmarks.CascadeDeleteAll (ParentCount=10&ChildrenPerParent=10)](charts/CascadeDeleteBenchmarks.CascadeDeleteAll_ParentCount_10_ChildrenPerParent_10.svg)

![CascadeDeleteBenchmarks.CascadeDeleteAll (ParentCount=10&ChildrenPerParent=100)](charts/CascadeDeleteBenchmarks.CascadeDeleteAll_ParentCount_10_ChildrenPerParent_100.svg)

![CascadeDeleteBenchmarks.CascadeDeleteAll (ParentCount=100&ChildrenPerParent=10)](charts/CascadeDeleteBenchmarks.CascadeDeleteAll_ParentCount_100_ChildrenPerParent_10.svg)

![CascadeDeleteBenchmarks.CascadeDeleteAll (ParentCount=100&ChildrenPerParent=100)](charts/CascadeDeleteBenchmarks.CascadeDeleteAll_ParentCount_100_ChildrenPerParent_100.svg)

![EcsQueryBenchmarks.EnableDisable_1000](charts/EcsQueryBenchmarks.EnableDisable_1000.svg)

![EcsQueryBenchmarks.Enabled_Query_Count](charts/EcsQueryBenchmarks.Enabled_Query_Count.svg)

![EcsQueryBenchmarks.ExactQuery_Count](charts/EcsQueryBenchmarks.ExactQuery_Count.svg)

![EcsQueryBenchmarks.PolymorphicQuery_Count](charts/EcsQueryBenchmarks.PolymorphicQuery_Count.svg)

![EcsQueryBenchmarks.Query_Any](charts/EcsQueryBenchmarks.Query_Any.svg)

![EcsQueryBenchmarks.WhereField_Count](charts/EcsQueryBenchmarks.WhereField_Count.svg)

![SpawnBatchBenchmarks.SingleSpawnLoop (EntityCount=100)](charts/SpawnBatchBenchmarks.SingleSpawnLoop_EntityCount_100.svg)

![SpawnBatchBenchmarks.SingleSpawnLoop (EntityCount=1000)](charts/SpawnBatchBenchmarks.SingleSpawnLoop_EntityCount_1000.svg)

![SpawnBatchBenchmarks.SpawnBatch_SOA (EntityCount=100)](charts/SpawnBatchBenchmarks.SpawnBatch_SOA_EntityCount_100.svg)

![SpawnBatchBenchmarks.SpawnBatch_SOA (EntityCount=1000)](charts/SpawnBatchBenchmarks.SpawnBatch_SOA_EntityCount_1000.svg)

![SpawnBatchBenchmarks.SpawnBatch_SharedValues (EntityCount=100)](charts/SpawnBatchBenchmarks.SpawnBatch_SharedValues_EntityCount_100.svg)

![SpawnBatchBenchmarks.SpawnBatch_SharedValues (EntityCount=1000)](charts/SpawnBatchBenchmarks.SpawnBatch_SharedValues_EntityCount_1000.svg)

### Category: Data
![ComponentTableBenchmarks.CreateEntity_SingleComponent](charts/ComponentTableBenchmarks.CreateEntity_SingleComponent.svg)

![ComponentTableBenchmarks.ReadComponent_ById](charts/ComponentTableBenchmarks.ReadComponent_ById.svg)

![ComponentTableBenchmarks.UpdateComponent_SingleField](charts/ComponentTableBenchmarks.UpdateComponent_SingleField.svg)

### Category: MVCC
![RevisionBenchmarks.Read_10Versions](charts/RevisionBenchmarks.Read_10Versions.svg)

![RevisionBenchmarks.Read_50Versions](charts/RevisionBenchmarks.Read_50Versions.svg)

![RevisionBenchmarks.Read_SingleVersion](charts/RevisionBenchmarks.Read_SingleVersion.svg)

### Category: Epoch
![EpochGuardBenchmarks.EnterExit](charts/EpochGuardBenchmarks.EnterExit.svg)

![EpochGuardBenchmarks.MinActiveEpoch](charts/EpochGuardBenchmarks.MinActiveEpoch.svg)

![EpochGuardBenchmarks.MinActiveEpoch_WhilePinned](charts/EpochGuardBenchmarks.MinActiveEpoch_WhilePinned.svg)

![EpochGuardBenchmarks.NestedThreeLevels](charts/EpochGuardBenchmarks.NestedThreeLevels.svg)

### Category: BTree
![BTreeMicroBenchmarks.Delete_Reinsert](charts/BTreeMicroBenchmarks.Delete_Reinsert.svg)

![BTreeMicroBenchmarks.Insert_Random](charts/BTreeMicroBenchmarks.Insert_Random.svg)

![BTreeMicroBenchmarks.Insert_Sequential](charts/BTreeMicroBenchmarks.Insert_Sequential.svg)

![BTreeMicroBenchmarks.Lookup_Hit](charts/BTreeMicroBenchmarks.Lookup_Hit.svg)

![BTreeMicroBenchmarks.Lookup_Miss](charts/BTreeMicroBenchmarks.Lookup_Miss.svg)

![BTreeMicroBenchmarks.Move_CrossLeaf](charts/BTreeMicroBenchmarks.Move_CrossLeaf.svg)

![BTreeMicroBenchmarks.Move_SameLeaf](charts/BTreeMicroBenchmarks.Move_SameLeaf.svg)

![BTreeMicroBenchmarks.RemoveAdd_SameKey](charts/BTreeMicroBenchmarks.RemoveAdd_SameKey.svg)

![BTreeMicroBenchmarks.SequentialScan_100](charts/BTreeMicroBenchmarks.SequentialScan_100.svg)

![BTreeMicroBenchmarks.UpdateValue_SameKey](charts/BTreeMicroBenchmarks.UpdateValue_SameKey.svg)

![BTreeMicroBenchmarks.UpdateValues_SingleEntry](charts/BTreeMicroBenchmarks.UpdateValues_SingleEntry.svg)

### Category: BTreeConcurrency
![BTreeConcurrentMixedBenchmarks.Mixed_95Read_5Write (ThreadCount=1)](charts/BTreeConcurrentMixedBenchmarks.Mixed_95Read_5Write_ThreadCount_1.svg)

![BTreeConcurrentMixedBenchmarks.Mixed_95Read_5Write (ThreadCount=16)](charts/BTreeConcurrentMixedBenchmarks.Mixed_95Read_5Write_ThreadCount_16.svg)

![BTreeConcurrentMixedBenchmarks.Mixed_95Read_5Write (ThreadCount=32)](charts/BTreeConcurrentMixedBenchmarks.Mixed_95Read_5Write_ThreadCount_32.svg)

![BTreeConcurrentMixedBenchmarks.Mixed_95Read_5Write (ThreadCount=4)](charts/BTreeConcurrentMixedBenchmarks.Mixed_95Read_5Write_ThreadCount_4.svg)

![BTreeConcurrentMixedBenchmarks.Mixed_95Read_5Write (ThreadCount=8)](charts/BTreeConcurrentMixedBenchmarks.Mixed_95Read_5Write_ThreadCount_8.svg)

![BTreeConcurrentReadBenchmarks.ConcurrentLookup_RandomKeys (ThreadCount=1)](charts/BTreeConcurrentReadBenchmarks.ConcurrentLookup_RandomKeys_ThreadCount_1.svg)

![BTreeConcurrentReadBenchmarks.ConcurrentLookup_RandomKeys (ThreadCount=16)](charts/BTreeConcurrentReadBenchmarks.ConcurrentLookup_RandomKeys_ThreadCount_16.svg)

![BTreeConcurrentReadBenchmarks.ConcurrentLookup_RandomKeys (ThreadCount=32)](charts/BTreeConcurrentReadBenchmarks.ConcurrentLookup_RandomKeys_ThreadCount_32.svg)

![BTreeConcurrentReadBenchmarks.ConcurrentLookup_RandomKeys (ThreadCount=4)](charts/BTreeConcurrentReadBenchmarks.ConcurrentLookup_RandomKeys_ThreadCount_4.svg)

![BTreeConcurrentReadBenchmarks.ConcurrentLookup_RandomKeys (ThreadCount=8)](charts/BTreeConcurrentReadBenchmarks.ConcurrentLookup_RandomKeys_ThreadCount_8.svg)

![BTreeConcurrentSecondaryBenchmarks.SecondaryUpdate_HotLeaf (ThreadCount=1)](charts/BTreeConcurrentSecondaryBenchmarks.SecondaryUpdate_HotLeaf_ThreadCount_1.svg)

![BTreeConcurrentSecondaryBenchmarks.SecondaryUpdate_HotLeaf (ThreadCount=16)](charts/BTreeConcurrentSecondaryBenchmarks.SecondaryUpdate_HotLeaf_ThreadCount_16.svg)

![BTreeConcurrentSecondaryBenchmarks.SecondaryUpdate_HotLeaf (ThreadCount=32)](charts/BTreeConcurrentSecondaryBenchmarks.SecondaryUpdate_HotLeaf_ThreadCount_32.svg)

![BTreeConcurrentSecondaryBenchmarks.SecondaryUpdate_HotLeaf (ThreadCount=4)](charts/BTreeConcurrentSecondaryBenchmarks.SecondaryUpdate_HotLeaf_ThreadCount_4.svg)

![BTreeConcurrentSecondaryBenchmarks.SecondaryUpdate_HotLeaf (ThreadCount=8)](charts/BTreeConcurrentSecondaryBenchmarks.SecondaryUpdate_HotLeaf_ThreadCount_8.svg)

![BTreeConcurrentWriteBenchmarks.ConcurrentDelete_Random (ThreadCount=1)](charts/BTreeConcurrentWriteBenchmarks.ConcurrentDelete_Random_ThreadCount_1.svg)

![BTreeConcurrentWriteBenchmarks.ConcurrentDelete_Random (ThreadCount=16)](charts/BTreeConcurrentWriteBenchmarks.ConcurrentDelete_Random_ThreadCount_16.svg)

![BTreeConcurrentWriteBenchmarks.ConcurrentDelete_Random (ThreadCount=32)](charts/BTreeConcurrentWriteBenchmarks.ConcurrentDelete_Random_ThreadCount_32.svg)

![BTreeConcurrentWriteBenchmarks.ConcurrentDelete_Random (ThreadCount=4)](charts/BTreeConcurrentWriteBenchmarks.ConcurrentDelete_Random_ThreadCount_4.svg)

![BTreeConcurrentWriteBenchmarks.ConcurrentDelete_Random (ThreadCount=8)](charts/BTreeConcurrentWriteBenchmarks.ConcurrentDelete_Random_ThreadCount_8.svg)

![BTreeConcurrentWriteBenchmarks.ConcurrentInsert_Random (ThreadCount=1)](charts/BTreeConcurrentWriteBenchmarks.ConcurrentInsert_Random_ThreadCount_1.svg)

![BTreeConcurrentWriteBenchmarks.ConcurrentInsert_Random (ThreadCount=16)](charts/BTreeConcurrentWriteBenchmarks.ConcurrentInsert_Random_ThreadCount_16.svg)

![BTreeConcurrentWriteBenchmarks.ConcurrentInsert_Random (ThreadCount=32)](charts/BTreeConcurrentWriteBenchmarks.ConcurrentInsert_Random_ThreadCount_32.svg)

![BTreeConcurrentWriteBenchmarks.ConcurrentInsert_Random (ThreadCount=4)](charts/BTreeConcurrentWriteBenchmarks.ConcurrentInsert_Random_ThreadCount_4.svg)

![BTreeConcurrentWriteBenchmarks.ConcurrentInsert_Random (ThreadCount=8)](charts/BTreeConcurrentWriteBenchmarks.ConcurrentInsert_Random_ThreadCount_8.svg)

### Category: Index
![IndexLookupBenchmarks.DeleteEntity_SingleComponent](charts/IndexLookupBenchmarks.DeleteEntity_SingleComponent.svg)

![IndexLookupBenchmarks.PrimaryKey_BatchRandom](charts/IndexLookupBenchmarks.PrimaryKey_BatchRandom.svg)

![IndexLookupBenchmarks.PrimaryKey_BatchSequential](charts/IndexLookupBenchmarks.PrimaryKey_BatchSequential.svg)

![IndexLookupBenchmarks.PrimaryKey_PointLookup](charts/IndexLookupBenchmarks.PrimaryKey_PointLookup.svg)

### Category: Storage
![PagedMMFBenchmarks.CacheHit](charts/PagedMMFBenchmarks.CacheHit.svg)

![PagedMMFBenchmarks.CacheMiss](charts/PagedMMFBenchmarks.CacheMiss.svg)

![PagedMMFBenchmarks.PageAllocation](charts/PagedMMFBenchmarks.PageAllocation.svg)

### Category: ChunkAccessor
![ChunkAccessorBenchmarks.CommitChanges_AllDirty](charts/ChunkAccessorBenchmarks.CommitChanges_AllDirty.svg)

![ChunkAccessorBenchmarks.Dispose_16Slots](charts/ChunkAccessorBenchmarks.Dispose_16Slots.svg)

![ChunkAccessorBenchmarks.Eviction_17Chunks](charts/ChunkAccessorBenchmarks.Eviction_17Chunks.svg)

![ChunkAccessorBenchmarks.MRU_Hit](charts/ChunkAccessorBenchmarks.MRU_Hit.svg)

![ChunkAccessorBenchmarks.SIMD_Hit_4Chunks](charts/ChunkAccessorBenchmarks.SIMD_Hit_4Chunks.svg)

### Category: Collections
![FindNextUnsetBenchmarks.FindNextUnset_AlmostFull](charts/FindNextUnsetBenchmarks.FindNextUnset_AlmostFull.svg)

![FindNextUnsetBenchmarks.FindNextUnset_Dense](charts/FindNextUnsetBenchmarks.FindNextUnset_Dense.svg)

![FindNextUnsetBenchmarks.FindNextUnset_Sparse25](charts/FindNextUnsetBenchmarks.FindNextUnset_Sparse25.svg)

### Category: Primitives
![String64Benchmarks.Compare_Equal](charts/String64Benchmarks.Compare_Equal.svg)

![String64Benchmarks.Compare_Order](charts/String64Benchmarks.Compare_Order.svg)

![String64Benchmarks.Construct_FromString](charts/String64Benchmarks.Construct_FromString.svg)

![String64Benchmarks.HashCode](charts/String64Benchmarks.HashCode.svg)

### Category: Concurrency
![AccessControlBenchmarks.ExclusiveLock_Uncontended (ThreadCount=2)](charts/AccessControlBenchmarks.ExclusiveLock_Uncontended_ThreadCount_2.svg)

![AccessControlBenchmarks.ExclusiveLock_Uncontended (ThreadCount=4)](charts/AccessControlBenchmarks.ExclusiveLock_Uncontended_ThreadCount_4.svg)

![AccessControlBenchmarks.ExclusiveLock_Uncontended (ThreadCount=8)](charts/AccessControlBenchmarks.ExclusiveLock_Uncontended_ThreadCount_8.svg)

![AccessControlBenchmarks.Promotion_SharedToExclusive (ThreadCount=2)](charts/AccessControlBenchmarks.Promotion_SharedToExclusive_ThreadCount_2.svg)

![AccessControlBenchmarks.Promotion_SharedToExclusive (ThreadCount=4)](charts/AccessControlBenchmarks.Promotion_SharedToExclusive_ThreadCount_4.svg)

![AccessControlBenchmarks.Promotion_SharedToExclusive (ThreadCount=8)](charts/AccessControlBenchmarks.Promotion_SharedToExclusive_ThreadCount_8.svg)

![AccessControlBenchmarks.SharedLock_Contended (ThreadCount=2)](charts/AccessControlBenchmarks.SharedLock_Contended_ThreadCount_2.svg)

![AccessControlBenchmarks.SharedLock_Contended (ThreadCount=4)](charts/AccessControlBenchmarks.SharedLock_Contended_ThreadCount_4.svg)

![AccessControlBenchmarks.SharedLock_Contended (ThreadCount=8)](charts/AccessControlBenchmarks.SharedLock_Contended_ThreadCount_8.svg)

![AccessControlBenchmarks.SharedLock_Uncontended (ThreadCount=2)](charts/AccessControlBenchmarks.SharedLock_Uncontended_ThreadCount_2.svg)

![AccessControlBenchmarks.SharedLock_Uncontended (ThreadCount=4)](charts/AccessControlBenchmarks.SharedLock_Uncontended_ThreadCount_4.svg)

![AccessControlBenchmarks.SharedLock_Uncontended (ThreadCount=8)](charts/AccessControlBenchmarks.SharedLock_Uncontended_ThreadCount_8.svg)

![AccessControlSmallBenchmarks.ExclusiveLock_Uncontended](charts/AccessControlSmallBenchmarks.ExclusiveLock_Uncontended.svg)

![AccessControlSmallBenchmarks.Promotion_SharedToExclusive](charts/AccessControlSmallBenchmarks.Promotion_SharedToExclusive.svg)

![AccessControlSmallBenchmarks.SharedLock_Uncontended](charts/AccessControlSmallBenchmarks.SharedLock_Uncontended.svg)

### Category: Uncategorized
![ClusterReclamationBenchmarks.DrainingDestroyCommit (Case=N=4500,D=100)](charts/ClusterReclamationBenchmarks.DrainingDestroyCommit_Case_N_4500_D_100.svg)

![ClusterReclamationBenchmarks.DrainingDestroyCommit (Case=N=4500,D=1000)](charts/ClusterReclamationBenchmarks.DrainingDestroyCommit_Case_N_4500_D_1000.svg)

![ClusterReclamationBenchmarks.DrainingDestroyCommit (Case=N=500,D=100)](charts/ClusterReclamationBenchmarks.DrainingDestroyCommit_Case_N_500_D_100.svg)

![ClusterReclamationBenchmarks.FenceAfterDrains (Case=N=4500,D=100)](charts/ClusterReclamationBenchmarks.FenceAfterDrains_Case_N_4500_D_100.svg)

![ClusterReclamationBenchmarks.FenceAfterDrains (Case=N=4500,D=1000)](charts/ClusterReclamationBenchmarks.FenceAfterDrains_Case_N_4500_D_1000.svg)

![ClusterReclamationBenchmarks.FenceAfterDrains (Case=N=500,D=100)](charts/ClusterReclamationBenchmarks.FenceAfterDrains_Case_N_500_D_100.svg)

![ClusterRegressionBenchmarks.ClusterIteration_MixedSvVersioned](charts/ClusterRegressionBenchmarks.ClusterIteration_MixedSvVersioned.svg)

![ClusterRegressionBenchmarks.ClusterIteration_SV](charts/ClusterRegressionBenchmarks.ClusterIteration_SV.svg)

![ClusterRegressionBenchmarks.ClusterRandomAccess_Mixed](charts/ClusterRegressionBenchmarks.ClusterRandomAccess_Mixed.svg)

![ClusterRegressionBenchmarks.IndexedQuery_1Percent](charts/ClusterRegressionBenchmarks.IndexedQuery_1Percent.svg)

![ClusterRegressionBenchmarks.IndexedQuery_HighFanOut](charts/ClusterRegressionBenchmarks.IndexedQuery_HighFanOut.svg)

![ClusterRegressionBenchmarks.IndexedVersionedCommit_KeyChanges](charts/ClusterRegressionBenchmarks.IndexedVersionedCommit_KeyChanges.svg)

![ClusterRegressionBenchmarks.IndexedVersionedCommit_KeyUnchanged](charts/ClusterRegressionBenchmarks.IndexedVersionedCommit_KeyUnchanged.svg)

![ClusterRegressionBenchmarks.OrderedQuery_Take100](charts/ClusterRegressionBenchmarks.OrderedQuery_Take100.svg)

![ClusterRegressionBenchmarks.VersionedWriteCommit](charts/ClusterRegressionBenchmarks.VersionedWriteCommit.svg)

![EcsLifecycleBenchmarks.Commit_Sv_Commit](charts/EcsLifecycleBenchmarks.Commit_Sv_Commit.svg)

![EcsLifecycleBenchmarks.Commit_Sv_TickFence](charts/EcsLifecycleBenchmarks.Commit_Sv_TickFence.svg)

![EcsLifecycleBenchmarks.Commit_Versioned](charts/EcsLifecycleBenchmarks.Commit_Versioned.svg)

![EcsLifecycleBenchmarks.DestroyBatch_Sv](charts/EcsLifecycleBenchmarks.DestroyBatch_Sv.svg)

![EcsLifecycleBenchmarks.Destroy_Sv](charts/EcsLifecycleBenchmarks.Destroy_Sv.svg)

![EcsLifecycleBenchmarks.Spawn_Sv](charts/EcsLifecycleBenchmarks.Spawn_Sv.svg)

![EcsLifecycleBenchmarks.Spawn_Sv_Indexed](charts/EcsLifecycleBenchmarks.Spawn_Sv_Indexed.svg)

![EcsLifecycleBenchmarks.Spawn_Transient](charts/EcsLifecycleBenchmarks.Spawn_Transient.svg)

![EcsLifecycleBenchmarks.Spawn_Versioned](charts/EcsLifecycleBenchmarks.Spawn_Versioned.svg)

![EventQueueBenchmarks.IsEmpty_UntouchedQueue](charts/EventQueueBenchmarks.IsEmpty_UntouchedQueue.svg)

![EventQueueBenchmarks.Push_RawArrayBaseline](charts/EventQueueBenchmarks.Push_RawArrayBaseline.svg)

![EventQueueBenchmarks.Push_ViaSharedAtomicTail](charts/EventQueueBenchmarks.Push_ViaSharedAtomicTail.svg)

![EventQueueBenchmarks.Push_ViaWriter](charts/EventQueueBenchmarks.Push_ViaWriter.svg)

![EventQueueBenchmarks.Reset_UntouchedQueue](charts/EventQueueBenchmarks.Reset_UntouchedQueue.svg)

![ForeachSmallResultBenchmarks.Foreach_1](charts/ForeachSmallResultBenchmarks.Foreach_1.svg)

![ForeachSmallResultBenchmarks.Foreach_10k](charts/ForeachSmallResultBenchmarks.Foreach_10k.svg)

![ForeachSmallResultBenchmarks.Foreach_10k_BreakAfterOne](charts/ForeachSmallResultBenchmarks.Foreach_10k_BreakAfterOne.svg)

![ForeachSmallResultBenchmarks.Foreach_16](charts/ForeachSmallResultBenchmarks.Foreach_16.svg)

![ForeachSmallResultBenchmarks.Foreach_256](charts/ForeachSmallResultBenchmarks.Foreach_256.svg)

![RevisionLockedWalkBenchmarks.Read_ChainPinnedByAReader](charts/RevisionLockedWalkBenchmarks.Read_ChainPinnedByAReader.svg)

![RevisionLockedWalkBenchmarks.Read_TrimmedChain](charts/RevisionLockedWalkBenchmarks.Read_TrimmedChain.svg)

![SnapshotWalkBenchmarks.ClusterEnumerator_Sv](charts/SnapshotWalkBenchmarks.ClusterEnumerator_Sv.svg)

![SnapshotWalkBenchmarks.Foreach_Sv](charts/SnapshotWalkBenchmarks.Foreach_Sv.svg)

![SnapshotWalkBenchmarks.TxWalk_MixedVersionedColumn](charts/SnapshotWalkBenchmarks.TxWalk_MixedVersionedColumn.svg)

![SnapshotWalkBenchmarks.TxWalk_Sv](charts/SnapshotWalkBenchmarks.TxWalk_Sv.svg)

![SpawnLookupBenchmarks.SpawnAfterOneLookup (N=16)](charts/SpawnLookupBenchmarks.SpawnAfterOneLookup_N_16.svg)

![SpawnLookupBenchmarks.SpawnAfterOneLookup (N=256)](charts/SpawnLookupBenchmarks.SpawnAfterOneLookup_N_256.svg)

![SpawnLookupBenchmarks.SpawnAfterOneLookup (N=4096)](charts/SpawnLookupBenchmarks.SpawnAfterOneLookup_N_4096.svg)

![SpawnLookupBenchmarks.SpawnAllThenOpenMut (N=16)](charts/SpawnLookupBenchmarks.SpawnAllThenOpenMut_N_16.svg)

![SpawnLookupBenchmarks.SpawnAllThenOpenMut (N=256)](charts/SpawnLookupBenchmarks.SpawnAllThenOpenMut_N_256.svg)

![SpawnLookupBenchmarks.SpawnAllThenOpenMut (N=4096)](charts/SpawnLookupBenchmarks.SpawnAllThenOpenMut_N_4096.svg)

![SpawnLookupBenchmarks.SpawnThenOpenMut (N=16)](charts/SpawnLookupBenchmarks.SpawnThenOpenMut_N_16.svg)

![SpawnLookupBenchmarks.SpawnThenOpenMut (N=256)](charts/SpawnLookupBenchmarks.SpawnThenOpenMut_N_256.svg)

![SpawnLookupBenchmarks.SpawnThenOpenMut (N=4096)](charts/SpawnLookupBenchmarks.SpawnThenOpenMut_N_4096.svg)

![StorageModeProofBenchmarks.L1_Read_SingleVersion](charts/StorageModeProofBenchmarks.L1_Read_SingleVersion.svg)

![StorageModeProofBenchmarks.L1_Read_Transient](charts/StorageModeProofBenchmarks.L1_Read_Transient.svg)

![StorageModeProofBenchmarks.L1_Read_Versioned](charts/StorageModeProofBenchmarks.L1_Read_Versioned.svg)

![StorageModeProofBenchmarks.L1_Write_SingleVersion](charts/StorageModeProofBenchmarks.L1_Write_SingleVersion.svg)

![StorageModeProofBenchmarks.L1_Write_Transient](charts/StorageModeProofBenchmarks.L1_Write_Transient.svg)

![StorageModeProofBenchmarks.L2_Read_SingleVersion](charts/StorageModeProofBenchmarks.L2_Read_SingleVersion.svg)

![StorageModeProofBenchmarks.L2_Read_Transient](charts/StorageModeProofBenchmarks.L2_Read_Transient.svg)

![StorageModeProofBenchmarks.L2_Read_Versioned](charts/StorageModeProofBenchmarks.L2_Read_Versioned.svg)

![StorageModeProofBenchmarks.L2_Resolve_Only](charts/StorageModeProofBenchmarks.L2_Resolve_Only.svg)

![StorageModeProofBenchmarks.L2_Write_SingleVersion](charts/StorageModeProofBenchmarks.L2_Write_SingleVersion.svg)

![StorageModeProofBenchmarks.L2_Write_SingleVersion_Committed](charts/StorageModeProofBenchmarks.L2_Write_SingleVersion_Committed.svg)

![StorageModeProofBenchmarks.L2_Write_Transient](charts/StorageModeProofBenchmarks.L2_Write_Transient.svg)

![StorageModeProofBenchmarks.L2_Write_Versioned](charts/StorageModeProofBenchmarks.L2_Write_Versioned.svg)

![StorageModeProofBenchmarks.L3_WriteCommit_SingleVersion_Committed](charts/StorageModeProofBenchmarks.L3_WriteCommit_SingleVersion_Committed.svg)

![StorageModeProofBenchmarks.L3_WriteCommit_SingleVersion_TickFence](charts/StorageModeProofBenchmarks.L3_WriteCommit_SingleVersion_TickFence.svg)

![StorageModeProofBenchmarks.L3_WriteCommit_Transient](charts/StorageModeProofBenchmarks.L3_WriteCommit_Transient.svg)

![StorageModeProofBenchmarks.L3_WriteCommit_Versioned](charts/StorageModeProofBenchmarks.L3_WriteCommit_Versioned.svg)

![StrictModeOffPathBenchmarks.EmptyMethod (LoopCount=1024)](charts/StrictModeOffPathBenchmarks.EmptyMethod_LoopCount_1024.svg)

![StrictModeOffPathBenchmarks.Require_ConditionFalse_OffPath (LoopCount=1024)](charts/StrictModeOffPathBenchmarks.Require_ConditionFalse_OffPath_LoopCount_1024.svg)

![StrictModeOffPathBenchmarks.Require_ConditionTrue_OffPath (LoopCount=1024)](charts/StrictModeOffPathBenchmarks.Require_ConditionTrue_OffPath_LoopCount_1024.svg)

![TransactionBeginBenchmarks.CreateDispose_Quick](charts/TransactionBeginBenchmarks.CreateDispose_Quick.svg)

![TransactionBeginBenchmarks.CreateDispose_ReadOnly](charts/TransactionBeginBenchmarks.CreateDispose_ReadOnly.svg)

![TransactionCutoffWalkBenchmarks.Cutoff_64Live](charts/TransactionCutoffWalkBenchmarks.Cutoff_64Live.svg)

![TyphonEventOffPathBenchmarks.BeginBTreeInsert_OffPath (LoopCount=1024)](charts/TyphonEventOffPathBenchmarks.BeginBTreeInsert_OffPath_LoopCount_1024.svg)

![TyphonEventOffPathBenchmarks.BeginCheckpointCycle_OffPath (LoopCount=1024)](charts/TyphonEventOffPathBenchmarks.BeginCheckpointCycle_OffPath_LoopCount_1024.svg)

![TyphonEventOffPathBenchmarks.BeginEcsSpawn_OffPath (LoopCount=1024)](charts/TyphonEventOffPathBenchmarks.BeginEcsSpawn_OffPath_LoopCount_1024.svg)

![TyphonEventOffPathBenchmarks.BeginEcsSpawn_WithOptional_OffPath (LoopCount=1024)](charts/TyphonEventOffPathBenchmarks.BeginEcsSpawn_WithOptional_OffPath_LoopCount_1024.svg)

![TyphonEventOffPathBenchmarks.EmptyMethod (LoopCount=1024)](charts/TyphonEventOffPathBenchmarks.EmptyMethod_LoopCount_1024.svg)
