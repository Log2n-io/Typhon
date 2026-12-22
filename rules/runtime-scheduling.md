# Runtime Scheduling Rules

| Field | Value |
|-------|-------|
| Status | Living |
| Last Updated | 2026-09-15 |
| Domain | DagScheduler, RuntimeSchedule, Track, Dag, AccessDagDeriver, SystemBuilder, Phase |

> Invariants codifying the auto-DAG model from RFC 07. These rules describe what must
> hold for system scheduling to be correct: phase resolution, access-conflict detection,
> derived edge construction, and runtime write validation.
>
> **Track → DAG hierarchy (#354).** Phases are **DAG-local**: each DAG declares its own ordered
> phase list, and phase resolution + access-conflict detection + edge derivation all run
> **per-DAG**. Cross-DAG `.After()` / `.Before()` edges are rejected at `Build()`. Where a rule
> below says "phase P", read it as "phase P within one DAG"; the cross-phase passes never span a
> DAG boundary.

---

## Module: Phase Semantics

> **ID prefix `PH-` (renamed from `PS-`, 2026-07-28).** `PS-` collided with the
> durability Page Safety module (`PS-01..PS-09`). Rule IDs must be unique across the whole database.

Phases form a **logical ordering contract**, not a runtime barrier. A system in phase N+1 is
guaranteed to observe the *committed* effects of any system in phase N that it has a derived
data-dependency on; if no such dependency exists, phase N+1 systems may run concurrently with
still-executing phase N systems on a free worker (cross-phase eager dispatch).

This is a deliberate change from the original design (07-system-access-declarations.md, Q-Phase-1
"all systems in phase N complete before any system in phase N+1 starts"): the all-to-all
bipartite cross-phase chain caused stragglers to gate the entire pool, costing 30-50% pool
utilisation on production traces (AntHill measured ~50% wait per worker).

### PH-01: Phases are ordering contracts, not barriers `[design]`
  invariant phase order P_a < P_b implies, for any (sys_a ∈ P_a, sys_b ∈ P_b) with a derived
            data dependency, sys_a.completion < sys_b.start
  invariant ¬(derived data dependency) ⟹ sys_a and sys_b may overlap in time
  scope: AccessDagDeriver.DeriveAndValidate cross-phase pass + DagScheduler dispatch
  rationale: phases stay as the human contract for "Sense after Lifecycle" and as the freshness
    contract for ReadsFresh / ReadsSnapshot WITHIN a phase; the runtime scheduler never sees
    phases — only the derived DAG edges.
  on_violation: pool utilisation regresses to barrier-mode levels; tooling DAG view
    misrepresents which systems can actually overlap.

## Module: Phase Resolution

The total-order skeleton for system scheduling. Every system lands in *some* phase.

### PR-01: Every system has a resolved phase index `[fatal]`
  invariant ∀sys ∈ scheduler.Systems: sys.PhaseIndex >= 0
  note PhaseIndex is DAG-local — an index into the owning DAG's declared phase list (#354).
  scope: RuntimeSchedule.Build (per-DAG phase resolution), AccessDagDeriver.DeriveAndValidate
  enforced_by:
    - reg.PhaseSet == true → resolved via the owning DAG's phaseIndexMap[reg.Phase.Name]
    - reg.PhaseSet == false → resolved via the owning DAG's resolved default phase
    - resolution validates the DAG's default phase ∈ that DAG's phase list at Build() (early-fail)
  on_violation: AccessDagDeriver skips the system, breaking the total-order property;
    cross-phase edges fail to form; conflict detection is silently bypassed

### PR-02: Each DAG's phases form a total order, deduped, non-empty `[fatal]`
  invariant ∀ dag: dag.ResolvedPhases.Length > 0
            (a DAG that declares no phases is given a single implicit phase)
  invariant ∀ dag, ∀i,j: i ≠ j → dag.ResolvedPhases[i].Name ≠ dag.ResolvedPhases[j].Name
  scope: RuntimeSchedule.Build (per-DAG phase-index map construction)
  on_violation: ambiguous index resolution; cross-phase ordering breaks

### PR-03: Declared phase must exist in its DAG's phase list `[fatal]`
  pre  reg.PhaseSet == true
  post the owning DAG's phaseIndexMap.ContainsKey(reg.Phase.Name)
  scope: RuntimeSchedule.Build (per-DAG phase resolution)
  on_violation: thrown immediately at Build() with the offending system + phase name

---

## Module: Access Conflict Detection

Build()-time guarantees against silent races. All run in `AccessDagDeriver.DerivePhase`.

### AC-01: Same-phase W×W requires explicit ordering `[fatal][silent]`
  invariant ∀ phase P, ∀ component T:
            (writers_of_T_in_P.Count > 1) →
            (∀ pair (a, b) ∈ writers: explicitEdges contains EXACTLY ONE of (a→b) ⊕ (b→a))
  note corrected 2026-07-27: the relation is exclusive-or, not or — declaring BOTH directions is also rejected
       (cycle error). Direct adjacency only: A.Before(B).Before(C) does NOT resolve the (A,C) pair, so with 3+
       writers every pair must be directly ordered.
  scope: AccessDagDeriver.DerivePhase
  on_violation: thrown at Build() with names of conflicting systems + suggestion

### AC-02: Same-phase R×W with plain Reads<T> is forbidden `[fatal][silent]`
  invariant ∀ phase P, ∀ component T:
            ¬(∃ reader: T ∈ (reader.Reads ∪ reader.AdditionalReads) ∧ ∃ writer: Writes<T> ∈ writer.Access ∧ both in P)
  note AdditionalReads<T> is a plain read here and in ED-05a/b (#1650); it used to be ignored by the deriver, so a declared
       cross-entity read derived no edge and no error
  scope: AccessDagDeriver.DerivePhase
  on_violation: thrown at Build(); reader must upgrade to ReadsFresh<T> or ReadsSnapshot<T>

### AC-03: Resource W×W requires explicit ordering `[fatal][silent]`
  invariant ∀ phase P, ∀ resource_name R:
            (resource_writers_of_R_in_P.Count > 1) →
            (∀ pair (a, b): explicitEdges contains EXACTLY ONE of (a→b) ⊕ (b→a))
  note same exclusive-or and direct-adjacency-only corrections as AC-01 (2026-07-27)
  scope: AccessDagDeriver.DerivePhase
  same on_violation form as AC-01

### AC-04: ExclusivePhase forbids co-location `[fatal][silent]`
  invariant ∀ phase P: (∃ sys ∈ P: sys.Access.ExclusivePhase) → P.Count == 1
  scope: AccessDagDeriver.DerivePhase
  on_violation: thrown at Build(); user must remove ExclusivePhase or move other systems out

### AC-05: ReadsSnapshot requires a Versioned component `[fatal][silent]` (CM-04, issue #392)
  invariant ∀ system S, ∀ component T ∈ S.Access.ReadsSnapshot:
            StorageMode(T) == Versioned
  scope: RuntimeSchedule.Build (Phase 2a.5)
  rationale: a snapshot read freezes to MVCC history; SingleVersion (under either TickFence or Commit discipline)
             and Transient layouts have no history, so ReadsSnapshot has nothing to freeze to.
  on_violation: thrown at Build() naming the system + component; user must use Reads/ReadsFresh or make the component Versioned

---

## Module: Edge Derivation

Every same-phase access relationship that is *allowed* produces a derived edge.

### ED-01: ReadsFresh derives writer→reader `[correctness]`
  inputs ∀ T: writers_of_T_in_P, fresh_readers_of_T_in_P
  output ∀ (writer, reader) ∈ writers × freshReaders, writer ≠ reader: derived.Add((writer, reader))
  scope: AccessDagDeriver.DerivePhase
  semantic_meaning: reader sees this-tick value of T (after writer commits)

### ED-02: ReadsSnapshot derives reader→writer `[correctness]`
  inputs ∀ T: writers_of_T_in_P, snapshot_readers_of_T_in_P
  output ∀ (reader, writer): derived.Add((reader, writer))
  scope: AccessDagDeriver.DerivePhase
  semantic_meaning: reader sees previous-tick value (executes before writer commits new state)

### ED-03: Event producer→consumer same phase `[correctness]`
  inputs ∀ Q: producers_of_Q_in_P, consumers_of_Q_in_P
  output ∀ (p, c): derived.Add((p, c))
  scope: AccessDagDeriver.DerivePhase
  semantic_meaning: consumer drains queue after producer fills it

### ED-04: Resource R×W derives writer→reader `[correctness]`
  inputs ∀ R: resource_writers_in_P, resource_readers_in_P
  output ∀ (w, r): derived.Add((w, r))
  scope: AccessDagDeriver.DerivePhase
  note: resources have no Fresh/Snapshot distinction in v1; reader always sees writer's output

### ED-05: Cross-phase edges are conflict-driven, not all-to-all `[correctness]`
  ∀ (sys_a ∈ P_a, sys_b ∈ P_b) where P_a < P_b:
    derived.Add((sys_a.Name, sys_b.Name)) iff any of ED-05a..ED-05e holds
  scope: AccessDagDeriver.DeriveAndValidate (cross-phase pass)
  rationale: chaining every system in P_a to every system in P_b serialises stragglers across
    the pool. Conflict-driven edges preserve the "phase N+1 sees phase N effects" contract for
    systems that *actually* depend on those effects, while letting independent systems overlap.
  on_violation: either (a) over-constraint regresses utilisation to barrier behaviour, or
    (b) under-constraint surfaces as torn reads / lost-update bugs in cross-phase data flows.

### ED-05a: Cross-phase write→reader / write→writer (component) `[correctness]`
  ∀ (sys_a ∈ P_a, sys_b ∈ P_b, P_a < P_b), ∀ T:
    T ∈ sys_a.Writes ∧ T ∈ (sys_b.Writes ∪ sys_b.Reads ∪ sys_b.AdditionalReads ∪ sys_b.ReadsFresh ∪ sys_b.ReadsSnapshot)
    ⟹ derived.Add((sys_a, sys_b))
  semantic_meaning: sys_a's commit of T must happen-before any sys_b access that depends on T.
    For sys_b.ReadsSnapshot<T> with sys_a in an earlier phase: phase order forces "writer first",
    so the snapshot reader observes sys_a's this-tick value (not previous-tick). This is the
    documented semantic shift relative to the v1 design (see PH-01 rationale).
  scope: AccessDagDeriver.DeriveCrossPhase

### ED-05b: Cross-phase reader→writer (component) `[correctness]`
  ∀ (sys_a ∈ P_a, sys_b ∈ P_b, P_a < P_b), ∀ T:
    T ∈ (sys_a.Reads ∪ sys_a.AdditionalReads ∪ sys_a.ReadsFresh ∪ sys_a.ReadsSnapshot) ∧ T ∈ sys_b.Writes
    ⟹ derived.Add((sys_a, sys_b))
  semantic_meaning: sys_a (earlier phase) reads T must complete before sys_b (later phase) writes
    T, so sys_a does not race against the in-progress write. Edge points "reader-first" exactly
    as the within-phase ReadsSnapshot rule (ED-02), preserving the snapshot semantic across
    phases — sys_a sees the value as of the start of its read, not partial mid-write data.
  scope: AccessDagDeriver.DeriveCrossPhase

### ED-05c: Cross-phase event producer→consumer `[correctness]`
  ∀ (sys_a ∈ P_a, sys_b ∈ P_b, P_a < P_b), ∀ Q:
    Q ∈ sys_a.WritesEvents ∧ Q ∈ sys_b.ReadsEvents ⟹ derived.Add((sys_a, sys_b))
  semantic_meaning: identical to ED-03 but spans phases. Without this edge a consumer could
    drain the queue concurrently with a producer's write, missing or tearing events.
  scope: AccessDagDeriver.DeriveCrossPhase

### ED-05d: Cross-phase resource conflicts `[correctness]`
  ∀ (sys_a ∈ P_a, sys_b ∈ P_b, P_a < P_b), ∀ R:
    (R ∈ sys_a.WritesResources ∧ R ∈ sys_b.WritesResources) ∨
    (R ∈ sys_a.WritesResources ∧ R ∈ sys_b.ReadsResources) ∨
    (R ∈ sys_a.ReadsResources ∧ R ∈ sys_b.WritesResources)
    ⟹ derived.Add((sys_a, sys_b))
  semantic_meaning: resources have no Fresh/Snapshot variants in v1; any access combination
    that includes at least one writer must serialise. Edge always points earlier-phase →
    later-phase regardless of which side is the writer (phase order disambiguates).
  scope: AccessDagDeriver.DeriveCrossPhase

### ED-05e: Cross-phase explicit edges preserved `[design]`
  invariant explicit `.After("X")` / `.Before("X")` declarations spanning phases survive
            verbatim — they are never elided by the conflict-driven pass.
  scope: SystemBuilder.After/Before, RuntimeSchedule.Build (Phase 2 explicit-edge merge)
  rationale: explicit edges remain the escape hatch for non-access ordering constraints
    (e.g. "TierAssignment must run before MoveAll for spatial-grid invariants the engine
    cannot infer from declarations"). Cross-phase explicit edges are syntactically identical
    to within-phase ones and merge into the derived set unchanged.

### ED-05f: Cross-phase W×W needs no disambiguation `[design]`
  Two writers of T in different phases do NOT trigger the AC-01 hard error. Phase order is the
  disambiguator; the cross-phase edge from ED-05a serialises them in phase-index order.
  scope: AccessDagDeriver.DerivePhase (skip W×W check across phases — only same-phase pairs)

---

## Module: EQ — Event queue production

### EQ-01: One worker slot, one producer `[fatal][silent]`
  invariant ∀ event queue Q, ∀ worker slot w: at most ONE thread appends to Q.segment[w] at any instant
  enforce a producer reaches a segment only through `TickContext.Writer(queue)`, which supplies the caller's
    `TickContext.WorkerId`. The slot-taking overloads are `internal` precisely so no caller can name another
    worker's slot.
  never cache a segment's buffer across pushes. Two live writers on one slot leave one holding an orphaned array
    after the other grows it; a later `Drain` drops `Count` below the stale length and the orphan then accepts
    writes, losing the event and re-delivering a consumed one. Slot disjointness (rule #860: `[0, WorkerCount)` are pool workers, `WorkerCount` is the
    dispatcher) is what makes the segment's non-atomic `Count`/`Produced` increments correct.
  never index a segment by `ChunkIndex`. Oversubscription (`ChunksPerWorker > 1`) makes `ChunkIndex >= WorkerCount`,
    and two chunks of one system routinely run on one worker — the same trap `_partitionViews` documents.
  never produce from a lifecycle-hook context. `OnFirstTick` / `OnShutdown` carry `TickContext.NonWorkerId`, own no
    segment, and `GetWriter` throws rather than aliasing slot 0.
  rationale: the pre-#861 implementation was a single `_buffer[_count++]`, and `AntUpdateSystem` — declared
    `.Parallel().ChunksPerWorker(2f)` AND `.WritesEvents(...)` — drove it from every chunk worker. Shipping.
    A count-only assertion does NOT catch this: two racing increments can yield the right total while one event is
    lost and another slot is written twice. Assert exact multiset equality after a drain.
  scope: EventQueue`1.GetWriter, EventWriter`1.Push, TickContext.Writer
  verified: EventQueueConcurrencyTests.ParallelProducer_EveryEventArrivesExactlyOnce [VerifiesRule],
    EventQueueConcurrencyTests.LifecycleHookContext_CannotProduce [VerifiesRule],
    EventQueueTests.SecondWriterOnASlot_SeesAGrowthPerformedByTheFirst [VerifiesRule] — the stale-buffer aliasing case
  on_violation:
    two workers sharing a slot → lost events AND duplicated slots, silently, with a plausible total
    indexing by ChunkIndex → IndexOutOfRange under oversubscription, or slot aliasing when chunks share a worker

### EQ-02: The consumer fences; the producer does not `[fatal][silent]`
  invariant ∀ Q: every consumer-side fold of segment state (`Drain`, `Count`, `IsEmpty`, `OverflowCount`) issues an
    acquire barrier BEFORE its first segment load
  enforce `EventQueue`1.AcquireSegments` — `if (!X86Base.IsSupported) Interlocked.MemoryBarrier()`, JIT-folded to
    nothing on x64.
  never rely on the DAG completion barrier alone. That was the original claim here and it is WRONG: the barrier is
    decremented with `Interlocked` but SPUN ON with a plain load (`while (_systemsRemaining.Value > 0)`), so an arm64
    reader may sink its segment loads above it. CLAUDE.md states the general form — an acquire load does not stop
    earlier plain reads from sinking below it.
  never add a release store to the push path to compensate. One fence per read is O(reads); a release per push is
    O(events), and avoiding exactly that is why the queue is segmented.
  rationale: producers 2..N issue no ordering store at all — `MarkProduced` fires only on a segment's 0 -> 1
    transition — so nothing on the write side publishes them.
  scope: EventQueue`1.Drain, EventQueue`1.Count, EventQueue`1.IsEmpty
  on_violation: a stale per-slot Count folds to 0 -> the consumer is marked EmptyInput and the tick's events are
    discarded by the next Reset, silently

### EQ-04: One consumer per queue `[fatal][silent]`
  invariant ∀ Q: at most one system declares `ReadsEvents(Q)` / `Consumes(Q)`, the two forms counted together
  enforce rejected at schedule build in `RuntimeSchedule.Build`.
  rationale: two consumers get no derived edge between them (ED-03 only relates producers to consumers), so both flip
    ready on the producer's completion and race inside `Drain` — overlapping `CopyTo` of the same prefix delivers the
    same events twice, both store `Count = 0`, and `Consumed +=` loses an update, which corrupts the derived
    `Produced` on the telemetry wire. Only the PARALLEL-consumer case was enforced before; cardinality was not.
  scope: RuntimeSchedule.Build
  verified: EventQueueValidationTests.TwoConsumers_AreRejectedAtBuild,
            EventQueueValidationTests.AConsumesAndAReadsEvents_AreTwoConsumers_RejectedAtBuild [VerifiesRule]

### EQ-05: `Capacity` is a construction constant `[correctness]`
  invariant `EventQueue`1.Capacity` returns the value passed to the constructor, never a fold over live allocations
  rationale: the profiler builds its one-shot `EventQueueRecord` catalog inside `TyphonRuntime.Create` — before the
    first tick, before any segment is allocated — and the Workbench divides per-tick depth by it. A fold over lazily
    allocated buffers reported 0 for every queue in every trace. Live allocation is `AllocatedCapacity`.
  scope: EventQueue`1.Capacity
  verified: EventQueueTests.Capacity_IsTheConstructionConstant_NotTheLiveAllocation [VerifiesRule]

### EQ-03: Overflow drops and counts — it never throws `[correctness]`
  invariant a `Push` that cannot be stored returns false and increments `OverflowCount`; it raises no exception
  rationale: `Push` runs inside parallel chunks, where an exception is caught into `_systemFailed` and, under
    `SystemExceptionPolicy.AbortTickAndStop` (#567), cancels the rest of the tick — a queue sizing mistake must not be
    able to stop the simulation. `OverflowCount` keeps its wire meaning ("events were lost"): the Workbench DAG paints
    an edge deep red on `overflowSum > 0` and says so in its legend.
  never truncate on the DRAIN side to match. A short destination span throws: silent truncation is event loss that
    `OverflowCount` does not count and the Workbench cannot show.
  scope: EventWriter`1.Push, EventQueue`1.PushSlow, EventQueue`1.Drain
  verified: EventQueueTests.Push_WhenAtCeiling_DropsAndCounts_NeverThrows [VerifiesRule],
    EventQueueTests.Drain_IntoAShortSpan_Throws [VerifiesRule]

## Module: Declared-Access Validation

A runtime check of declaration drift (DV-01): an undeclared access derives no edge (ED-01..05), so it races silently, and
this is the only thing that sees it.

### DV-01: Every access inside a system body must be declared `[strict-mode][debug-default]`
  pre  inside the body of a dispatched CLASS-FORM system (SystemAccessValidator.EnterSystem set its descriptor). A lambda-form
       registration (Dag.CallbackSystem / QuerySystem / PipelineSystem) has no declaration surface and no descriptor: not checked.
       Code outside any system is not checked.
  pre  the check is ENABLED: CheckConfig.DeclaredAccessActive, a static readonly bool from `Typhon:Checks:DeclaredAccess`,
       independent of `Typhon:Checks:Enabled`. Unset, it defaults to TRUE when the entry assembly is a Debug build
       (DebuggableAttribute.IsJITOptimizerDisabled) and FALSE otherwise; under `dotnet test` the entry assembly is the optimized
       test host, so test runs need the key set
  let  readable(S) = S.Reads ∪ S.ReadsFresh ∪ S.ReadsSnapshot ∪ S.AdditionalReads ∪ S.Writes
       writable(S) = S.Writes
       side(S)     = S.SideWrites, granted only through a transaction with IsSideTransaction (ctx.CreateSideTransaction)
  invariant component read of T (EntityRef.Read / TryRead, ClusterRef.GetReadOnly / GetReadOnlySpan):
            T ∈ readable(S) ∨ (T ∈ side(S) ∧ via side transaction)
  invariant component write of T (EntityRefMut.Set / WriteRef, ClusterRef.Set / Get / GetSpan / WriteSpatial):
            T ∈ writable(S) ∨ (T ∈ side(S) ∧ via side transaction)
  invariant spawn of archetype A writes every component of A; destroy writes every component of A and of every archetype its
            cascade-delete reaches (and their sub-archetypes): each must satisfy the write invariant
  invariant ctx.Writer(Q) requires Q ∈ S.WritesEvents; Q.Drain requires Q ∈ S.ReadsEvents. The schedule-level Produces(S, Q) /
            Consumes(S, Q) put Q in those sets too (RuntimeSchedule.Build, after the edge derivation: they derive no edge)
  invariant a class-form system with no declaration at all is checked like any other (every access undeclared); an engine track's
            systems are not checked (SystemDefinition.CheckedAccess = null: they reach storage through internals, and a throw there would
            latch the terminal fence verdict in every Debug host)
  note a system declaring T in both Writes and a read kind is no AC-02 pair with itself: Writes<T> grants the read
  note not checked: untyped reads (EntityRef.ReadRaw, ReadText), query field predicates, ClusterRef.MarkDirty, deferred ctx.Commands
       spawns/destroys (applied by the runtime at a serial point outside any system)
  scope: SystemAccessValidator.AssertRead, SystemAccessValidator.AssertWrite, SystemAccessValidator.AssertStructural,
         SystemAccessValidator.AssertEventWrite, SystemAccessValidator.AssertEventRead, RuntimeSchedule.Build
  on_violation: throws InvalidAccessException naming the system, the undeclared type or queue, and the declared set
  release_behavior: available in Release; when the gate is off the JIT folds every check away. On, a component check is a
    thread-static load, an array load and a bit test over the descriptor's bitsets (AccessTypeIds, compiled at Build)
  verified: DeclaredAccessTests [VerifiesRule]
  rationale: rewritten 2026-11-12 (#1650). The rule used to cover EntityRefMut writes only, exempted systems that declared
    nothing, accepted SideWrites through the system's own transaction (escaping AC-01), and required both
    `Typhon:Checks:Enabled` and `DeclaredAccess`, so no default run ever executed it.

### DV-02: Per-thread descriptor isolation `[fatal]`
  invariant the [ThreadStatic] descriptor is set/cleared deterministically around each system invocation
  scope: DagScheduler dispatch sites (7 wrap points — corrected 2026-07-27, was stated as 5)
  on_violation: descriptor leaks between systems → false positives or missed violations

### DV-03: Push/pop pairing `[fatal]`
  invariant ∀ EnterSystem(d, n): paired with a parameterless LeaveSystem() in finally
  note corrected 2026-07-27 — LeaveSystem takes no argument; the saved frame lives on the thread-static frame stack
  scope: DagScheduler dispatch wrappers
  on_violation: descriptor stays set after system exits, leaks into next system's execution

---

---

## Module: Tick Phase Ordering

### TP-01: Tick phases run fence → flush → output `[fatal]`
  invariant within one tick: WriteTickFence completes, THEN the UoW flush, THEN the output/subscription phase
  never flush before the fence — the fence publishes WAL records for the tick's dirty cluster content and runs the
        migration fence, so running it first is what lets the flush wait on a currentLsn that already covers them
  never run output before the flush — output requires a complete ring buffer, this tick's dirty bitmap, and quiescence
  scope: TyphonRuntime tick loop (WriteTickFence → flush → output)
  on_violation: inverting fence and flush makes migration writes durable only at the NEXT tick's flush — a persistent
    cluster mutation acknowledged this tick can be lost by a crash before the next one
  rationale: the ordering is deliberate (issue #229) and the code documents it inline, but no rule stated it. A design
    doc had the order backwards with nothing in the rule database to contradict it.
  note AMENDED by SUB-02 (`rules/subscriptions.md`, #955): "output" splits into replication COMPUTE, which runs after the
    fence and before the flush on the Engine-Subscriptions track, and replication PUBLISH, which runs after the flush.
    That four-step form is the only reading: nothing remains that runs "output" as a single post-flush step.
  verified: SubscriptionsTrackTests.NormalTick_RunsFenceThenComputeThenFlushThenPublish [VerifiesRule]

### TP-01a: The fence and the flush are mandatory on EVERY tick `[fatal][silent]` (issue #567)
  invariant WriteTickFence and the UoW flush run on every tick, including a tick aborted by a fatal system exception
  never skip WriteTickFence to "avoid establishing a durability boundary" — that reasoning is inverted, see below
  may the output/subscription phase be suppressed for a tick — it is the ONLY one of the three that may be skipped,
      because publication is the only tick-end act carrying tick-wide "this was a good tick" semantics
  may a tick that does NOT RUN skip both — the terminal gates in DagScheduler.ExecuteCallbacks (tick abort, and fence failure since #890)
      return before TickStartCallback, so no UoW is created and no SV/Transient write happens. This rule's failure mode is mutate-then-skip;
      with no mutation there is nothing for a fence to cover. The damage a fence failure DOES leave is on its own tick, and stopping bounds
      it rather than undoing it.
  invariant a hold (#1695, TC-01) keeps the tick in flight whole the same way: the hold closes the tick entry on the stop's gate and Pause()
      waits for the tick in flight; it never runs a fence of its own because it never interrupts one
  invariant a graceful stop keeps the tick in flight whole: TyphonRuntime.Shutdown, called off the tick thread, closes the tick entry and
      waits for the tick it did not stop in time — its systems, its fence, its flush — before the workers go. A stop that abandons a tick
      between its systems and its fence is mutate-then-skip by another route (#1085: the moved entities a box query then missed, the
      un-logged pages a checkpoint could then persist). On the tick thread (an OnTickAborted handler calling it) it cannot wait for the
      tick it is part of, and a tick hung past the drain's timeout is logged and abandoned
  scope: TyphonRuntime.OnTickEndInternal; RuntimeOptions.SystemExceptionPolicy = AbortTickAndStop; DagScheduler.ExecuteCallbacks;
    TyphonRuntime.Shutdown, DagScheduler.StopTicksAndDrain; the hold (TC-01: TyphonRuntime.Pause, DagScheduler.Hold) rides the same gate
  on_violation: SingleVersion / Transient writes are made IN PLACE into cluster pages and receive their WAL record at
    the fence. Skipping the fence leaves the page mutated, dirty and un-logged; the checkpoint thread then persists it
    on its own schedule, producing a durable mutation with no WAL record behind it. CK-02's WAL-before-data ordering
    does not help — it flushes to the global high-water LSN and there is no record covering this page to order
    against. This is exactly AP-01's failure mode: "a checkpoint can capture never-durable state → phantom data
    after crash". Skipping the fence therefore CREATES an illegal durability boundary rather than avoiding one.
  rationale: issue #567 requested skipping fence+flush so a failed tick would not become a durability boundary. The
    engine relied on the fence being unconditional but nothing said so, and the request was reasonable from outside.
    Recorded so a future "abort the tick" variant cannot re-derive the same wrong conclusion. See
    design/Runtime/08-strict-tick-abort.md §"Why the fence must still run".
  note the skippable "output" step is BOTH halves of replication and nothing else — compute and publish are skipped
    together and only together. Engine-tagged systems are exempt from the scheduler's tick-abort guard, which is what
    makes the fence run on an aborted tick, so the replication track does NOT inherit the suppression: it opts out
    itself, in every stage's ShouldRun.
  host_mode: a host that never calls WriteTickFence (doc/guide/embedding-without-the-runtime.md) violates this rule with nothing raised.
    No detector, deliberately (#1658): the only observable is a checkpoint finding SV dirty bits with no fence since the write, and that is
    ALSO the state of a compliant host whose tick is longer than the checkpoint interval (a write made, its fence not yet due). Any threshold
    (N checkpoints, a wall-clock age) is timing, not context, so it would either miss the slow violator or refuse the slow compliant host.
    The guide states the obligation and its phantom-data consequence instead.
  verified: SubscriptionsTrackTests.AbortedTick_StillFencesAndFlushes_ButNeitherComputesNorPublishes [VerifiesRule];
    ShutdownDrainTests.AShutdownDuringATick_LeavesThatTickFenced [VerifiesRule] (red when the drain does not wait);
    TickEndFailureTests.DeferredCommandsThatFail_DoNotCostTheTickItsFenceOrItsNumber [VerifiesRule]

### TP-02: Parallel cluster dispatch binds to the system's own view archetype `[fatal][silent]`
  invariant a system's cluster-range dispatch binds to the ArchetypeClusterState of THAT system's queried archetype,
            never the first cluster-eligible archetype found globally
  invariant the ActiveClusterCount > 0 guard is load-bearing and must not be removed as dead code — binding a cluster
            state switches the system to cluster-RANGE dispatch, which walks ActiveClusterIds and IGNORES view-level
            filtering
  scope: TyphonRuntime parallel-dispatch binding, ViewBase.QueriedArchetypeId / EcsView override
  on_violation: bound to an archetype with MORE clusters → page-index throw every tick and successors DependencyFailed;
    with FEWER → the system silently processes a SUBSET of its own entities. Removing the guard double-processes every
    entity in a tier-filtered or dormancy-filtered view.
  rationale: fixed in #566; before that the binding took the first cluster-eligible archetype globally. Recorded so a
    cleanup does not reintroduce either half.

## Module: Tick Fence Exclusivity

The interval in which the tick fence owns the structures it maintains. Everything the spatial partitioning update
is allowed to do cheaply — and steps 4-7 of `design/Spatial/vdb-cell-grid-and-migration.md` are built on it —
descends from this one property.

### EW-02: What a thread outside the DAG may touch `[fatal]` `[silent]`
  invariant a thread that is not executing a system may, at any time and with no coordination:
              - READ anything (pinned: ExclusiveWindowTests.ForeignThreadREADINGInsideTheWindow_IsNotAViolation)
              - read and write StorageMode.Versioned components of an archetype that is neither spatial nor realm-keyed,
                including their [Index]ed fields
              - spawn, destroy, enable or disable entities of an archetype that is neither spatial nor realm-keyed, whatever
                its storage modes (ADR-072 D1) — the commit passes the STRUCTURAL GATE below
            and must NOT, ever:
              - write a StorageMode.SingleVersion or StorageMode.Transient component of an existing entity
              - write any component of, spawn, destroy, enable or disable an entity of an archetype that has a [SpatialIndex]
                field or a [RealmKey]: the fence moves its entities between clusters
              - call DatabaseEngine.WriteTickFence
  invariant the structural gate: an off-DAG commit that claims, releases or re-enables cluster slots (a pending spawn, destroy or
        enable/disable) never overlaps the fence window. Every archetype is cluster-backed (#666), and those commits write the
        occupancy and enabled words, the active list, the free-cluster head and the drain list, which the fence writes plainly — its
        eviction pass compacts ActiveClusterIds and stores the count with no lock, so an append racing it is lost and a live cluster
        vanishes from every walk. Transaction.Commit of an unbound transaction with structural changes calls
        ExclusiveWindow.EnterStructuralWriter (increment, then read the window depth; back off and wait while a fence runs) and
        ExitStructuralWriter; ExclusiveWindow.Open increments the depth, then waits for the in-flight count to reach zero. Dekker on two
        Interlocked RMWs, full fences on x64 and arm64: one side always sees the other. Gated with or without a runtime. A fence thread
        is never gated (it would wait for itself). Cost: two Interlocked per off-DAG structural commit; a fence waits at most for the
        commits already admitted, an admitted commit at most for one fence. Corrected 2026-11-12 (#1651): the review first refused every
        off-DAG structural change, contradicting ADR-072 D1; the gate keeps D1 and removes the race
  rationale: Versioned is MVCC and the structures such a write touches are all concurrent by construction — the
            revision chain, the EntityMap under its bucket write latch, a B+Tree under OLC, the WAL ring under
            claim/publish, UowRegistry under Interlocked, NextEntityKey under Interlocked. This is the engine's
            founding guarantee and it holds. Being BLUNT about the other two is the point of this rule: SV and
            Transient in-place writes and anything spatial are NOT thread-safe outside the DAG, by design, because
            that is where the fence's fast paths live.
  never an off-tick SV or Transient in-place write. It sets ClusterShadowBitmap/ClusterDirtyBitmap bits while the
        fence is draining and Clear()ing those same bitmaps, and DirtyBitmap.Clear is documented "Not thread-safe —
        call only when no concurrent writers are active" (DirtyBitmap.cs:100). A lost bit means the index keeps the
        pre-mutation key, or the write never reaches the WAL. SILENT: no detector covers this.
  never an off-tick write to ClusterAabbs, ClusterCellMap, the per-cell spatial index or the ZoneMapArray widen outside the
        structural gate. The fence writes these plainly and ClusterRef.WriteSpatial CASes ClusterAabbs from a user thread under a
        growth stamp, so the window is the only thing ordering them. The cluster occupancy word, AddToActiveList, FreeClusterHead,
        EnabledBits and NoteClusterBorn are written by a structural commit and are ordered against the fence by the gate.
  caveat a transaction's Dispose can drain the ECS cleanup queue and call EntityMap.Remove
        (DatabaseEngine.cs:1586), so even a READ-ONLY off-tick transaction mutates a guarded structure on the way
        out. Harmless under EW-01 as now scoped, but it is why "reads are always safe" is true of the reads and not
        of the transaction object.
  scope: DatabaseEngineExtensions.CreateQuickTransaction, Transaction.Commit, EntityRefMut.ShadowClusterIndexedFields,
         ClusterRef.WriteSpatial, DatabaseEngine.WriteTickFence
  enforced: under TyphonRuntime, always on, by context rather than timing (#1651, implements #1139). Every transaction — and every
        application PointInTimeAccessor worker — is stamped at creation: UNBOUND when the creating thread runs no system, BOUND to the
        run when it does (DagThread: one run id per system run, the same for all its chunks, entered at every dispatch; serial points
        OnFirstTick, OnShutdown and the in-tick drain get their own). The runtime's own transactions and workers are runtime-owned and
        never checked (the system transactions, the deferred command drain's, the view refresh's, its parallel PointInTimeAccessors).
        While a runtime ticks the engine (DatabaseEngine.RuntimeTicking: from just before the scheduler starts until Shutdown has drained
        the tick in flight, or Dispose), each write entry of an unbound accessor — or of a bound one whose run has ended — calls
        TickWriteGuard, which throws InvalidOperationException naming EW-02: EntityRefMut.Set / WriteRef and ClusterRef.Set / Get /
        GetSpan / WriteSpatial for a non-Versioned component or a spatial / realm-keyed archetype; Enable, Disable, Spawn, SpawnBatch,
        SpawnByArchetypeId, Destroy, DestroyBatch for a spatial / realm-keyed archetype. A transaction
        opened before Start is unbound like any other and is checked once the runtime ticks. Public WriteTickFence throws while a
        runtime ticks.
  compliance: TyphonRuntime.WriteInTick / InTick — the supported way to make, from any thread, a write this rule refuses there. The
        work is drained on the scheduler thread at tick start, before any system dispatches, each item in its own runtime-owned
        transaction; bounded by RuntimeOptions.InTickQueueCapacity (TickQueueFullException beyond) and InTickMaxItemsPerTick.
        It is also the held-edit path (#1695): a hold widens nothing (TC-07), and a held runtime applies queued items on the next tick that
        runs — a Step or after Resume — at most InTickMaxItemsPerTick per tick, a stepped tick included.
  host_mode: the write checks are unenforced (without a runtime nothing ticks); the structural gate still applies, so an unbound structural
        commit on one thread and a host's WriteTickFence on another are kept apart. The rest of EW-01 is the host's to own.
  on_violation: thrown at the write (enforced); silent data loss / structural corruption for a host that breaks it.
  verified: OffTickWriteGuardTests [VerifiesRule] — one refused case per clause (SV, Transient, spatial Set and WriteSpatial, cluster
        write, spatial spawn / SpawnByArchetypeId / Destroy / DestroyBatch / disable, a transaction opened before Start, WriteTickFence)
        and the legal complements (Versioned non-spatial write; spawn, destroy, enable and disable of a Versioned and of a SingleVersion
        archetype off-tick; a write after Shutdown through a transaction stamped while ticking; the same writes through WriteInTick, seen
        by that tick's systems). The gate, both orders, staged: AnOffTickStructuralCommit_WaitsOutARunningFence and
        AFence_WaitsForAnAdmittedStructuralCommit_AndAFenceThreadIsNeverGated (red with the fence-side wait removed). The Versioned-is-safe half is also pinned by
        ExclusiveWindowTests.ForeignThreadMutatingATreeTheFenceIsNotRewriting_IsFine and ForeignThreadREADINGInsideTheWindow_IsNotAViolation.
        Held: HeldWriteInTickDurabilityTests.AWriteInTickQueuedWhileHeld_IsAppliedOnTheNextStep_Fenced_AndSurvivesACrash [VerifiesRule] (off-tick SV
        write still refused while held; the queued write runs on the step and recovers from the WAL after a crash).

### EW-01: The tick fence runs with no concurrent mutation of the structures it writes WITHOUT their protocol `[fatal]` `[silent]`
  invariant ∀ t ∈ fence_window: ¬∃ thread ≠ fence_thread mutating a structure the fence is, at t, writing
            through a path that has dropped that structure's latch or OLC validation. Concretely:
              (a) a cluster B+Tree under a bulk VALUE REWRITE (UpdateValues -> RunBatch -> ApplyBatch), or under a cut
                  BATCH OF INDEX MOVES (PrepareMoveBatch -> ApplyMoveRange -> FinishMoveBatch, #1346), for every
                  prep-sliceable archetype
              (b) the EntityMap under a pre-sorted BULK BATCH (UpdateValuesBulk / InsertNewBulk)
              (c) the per-cell spatial index, ClusterCellMap and ClusterAabbs, which the fence writes plainly
                  throughout (no latch on any path)
  invariant under TyphonRuntime the window opens at Scheduler.TickEndCallback, so every system has completed;
            a system's own Transaction is committed and disposed in its epilogue before the tick can end
  NOT_the_invariant: an ordinary latched mutation of a B+Tree or the EntityMap from another thread, while the
            fence runs, is SAFE and always was — both run their full protocols (BTree.Insert/Remove take
            SpinWriteLock + ValidateVersionLocked; RawValuePagedHashMap.ApplyBucketRun takes OlcLatch.TryWriteLock).
            A StorageMode.Versioned, non-spatial entity written from an HTTP handler or an external worker touches
            nothing else, and is concurrent by design. Stating this as a `never` is what the detector used to do and
            it was a false positive on the engine's own guarantee -- see `verified:`.
  licences: (a) and (b) skip OLC version validation, the write latch and the B-link right-walk; their safety comes
            from slice boundaries snapped to leaf edges (FenceWorkItem.cs:35-36) and from the batch's bucket sort,
            NOT from the window alone.
            Detection gap (2026-10-05), stated rather than implied: the licence SPANS the serial prepare and the
            parallel apply, but the detector is armed only across the apply. The boundaries are computed in
            FenceExecSystem.PrepareArchetype (FenceExecSystem.cs:1054, tree.PartitionBulkEntries) and consumed much
            later by DispatchItem (FenceExecSystem.cs:1091, ApplyBulkEntries -> UpdateValues -> RunBatch), which is
            where EnterUnlatchedRewrite brackets. BTree._unlatchedRewriteDepth is therefore ZERO for the whole
            prepare -> apply gap, so a foreign latched Add that splits a leaf in that gap relocates keys across a
            boundary and NoteMutation says nothing. It is worse than undetected: ApplyBatch skips a routed-but-absent
            key BECAUSE "under EW-01 no concurrent structural change can move it elsewhere"
            (BTree.UpdateValues.cs:294-297), so the update is dropped with nothing raised. The pre-scoping detector
            caught this case, because it armed every latched mutator for the whole window.
            NOT fixed by narrowing further: spanning the bracket would mean a per-tree depth incremented on the
            prepare thread and released after the last of W parallel slices, which is a cross-thread lifecycle in the
            fence's hot path. It is a DETECTION gap and not a new hazard for a compliant application — EW-02 forbids
            an off-tick thread from writing any component of an archetype with a spatial field, which is the only kind
            of archetype whose index the fence bulk-rewrites. See `verified:` for what is and is not covered.
            The move batch is armed across its whole licence, from the cut to the finish (#1365): its close is ONE
            serial call (FinishMoveBatch, in a finally) after every range, so the release has a single home and needs
            no count of slices — which is what the value rewrite lacks. A cut that throws disarms before the caller's
            fallback to a whole ApplyMoves. (c) is plain stores against a per-axis CAS writer (ClusterRef.cs:819,
            ArchetypeClusterState.cs:9893-9900), and there the window is the ONLY thing ordering them.
            Scope correction (2026-10-05): the epoch guard is NOT among the licences — fence workers take guards
            (FenceExecSystem.cs:242,418,919,996) and the B+Tree / EntityMap mutators never took a per-operation one,
            so there was never a per-op guard to shed. The "roughly 15-20%" figure is an ESTIMATE, not a
            measurement: claude/design/Spatial/vdb-cell-grid-and-migration.md:474 says "Estimated ~15-20 %" and no
            benchmark, trx or issue backs it. Both claims were carried here as fact and were not.
  enforced (#1651): a side transaction is bound to the system run that created it (Transaction.SideRun = DagThread.CurrentRun); once
        that run has returned, its writes are judged as off-tick (EW-02) and its Commit throws InvalidOperationException naming EW-01.
        verified: OffTickWriteGuardTests.ASideTransactionCommittedInsideItsSystem_Passes_AndOneCommittedOnALaterRun_IsRefused [VerifiesRule]
  never a side transaction that writes a structure under (a), (b) or (c) is committed while the window is open.
        TickContext.CreateSideTransaction returns an ORDINARY transaction (TyphonRuntime.CreateSideTransactionInternal
        -> DatabaseEngine.CreateQuickTransaction), so it CAN write an indexed field and therefore mutate a B+Tree, and
        its caller owns Commit and Dispose — nothing joins it to the tick. One that touches none of those structures is
        harmless, but the distinction is not checkable at the fence and not obvious at the call site, so the API states
        the conservative form: commit and dispose it before the creating system returns. It is the one path inside the
        runtime that can overlap the window.
  scope: DatabaseEngine.TickFence.cs (WriteTickFence, WriteClusterTickFence), TyphonRuntime.cs (OnTickEndInternal),
         TickContext.cs (CreateSideTransaction), ExclusiveWindow.BeginRead, ExclusiveWindow.EndRead, ExclusiveWindow.ReadOverlapped
  rationale: the window is not built, it already exists — OnTickEndInternal is the scheduler's TickEndCallback.
    What was missing is that nothing STATED it, so nothing protected it: a licence nobody wrote down is one a
    later change silently revokes. Phases cannot supply this property and never could — see PH-01, which makes
    them ordering contracts rather than barriers, and ExclusivePhase, which is Build()-time validation that no
    other system shares a phase and says nothing about adjacent ones.
  host_mode: WriteTickFence is public and a runtime-less host drives it directly (the pattern in
    doc/guide/embedding-without-the-runtime.md). For such a host this is a DOCUMENTED CALLER OBLIGATION, not an enforced one, and it
    is stated on the method's own XML doc. Trivially satisfied single-threaded; unchecked for a host that runs its
    own worker threads. Enforcing it would require the engine to track every application thread, which it does not
    and should not. The fence is also where emptied clusters are reclaimed (CLUSTERWALK-03, #582): a runtime-less host
    that never calls WriteTickFence never frees one until the database is closed or reopened.
  readers: the window excludes concurrent WRITERS; nothing excludes a reader, and the licences above make the structures it maintains unsafe to
    read while it runs. A read from a thread no tick bounds (a user thread, not a system) of an archetype's active-cluster list, its per-cell spatial
    index or cluster lists, its B+Trees or its cluster data can overlap the fence and see them mid-change: the active list compacted in place by the
    reclamation (CLUSTERWALK-03), a cell index's swap-with-last, a batch of index values half applied, a chunk freed and reissued. This is a
    DOCUMENTED CALLER OBLIGATION, like host_mode: an off-tick reader does not read during the fence. Not enforced, and deliberately not made safe
    one structure at a time — a copy-and-publish of the active list was rejected (#582): it removes the duplicate and the skip but not the read of a
    freed chunk, costs an allocation per reclaiming fence (on the large object heap past ~21 000 clusters), and would leave the other structures as
    exposed. The one engine reader on such a thread is StatisticsRebuilder, an accepted exception (CLUSTERWALK-01's note): its throw is swallowed, its
    pages stay mapped under its EpochGuard, and the cost is a stale estimate.
    The window also spans the deferred subscriptions track on both fence paths (the serial path opens one around WriteTickFence AND the dispatch,
    TyphonRuntime.OnTickEndInternal; the parallel path holds RunParallelFence's across it), so the committed views a command's entity reference is judged
    by (SUB-26) are written inside it: projection, frame stage, PushReplication.Commit, CommitOwed. There the obligation IS ENFORCED, because the read is a
    public call of bounded size: SubscriptionsCommands.TryResolve / TryNetIdOf / TryResolveAny bracket their read with ExclusiveWindow.BeginRead /
    EndRead, a seqcount's reader side (#1494). The window bumps a count when it opens AND when it closes — opening alone misses a reader that took its
    token between the opening's two increments and read through the whole fence. A foreign thread whose call starts inside the window is refused before
    it reads (the read follows raw pointers into replication blocks); one a whole fence ran during reads again, up to MaxReadAttempts, so a call between
    ticks is answered; one whose read ends with the window still open is refused. A managed fault of an overlapped read is the refusal's inner
    exception; an access violation cannot be caught — the residue of a read with no protocol, kept rare by the entry check. A subscriptions-track stage
    runs inside the window beside the stages committing other sessions' views (SUB-02), enrols in nothing, and is refused like any foreign thread.
    Cost: two more locked increments per Open/close pair (the serial arm opens twice: around the fence and the track, and inside WriteTickFence), a
    relaxed load at each end of the call.
  on_violation: silent. A concurrent writer racing a fence that has taken the licences above corrupts index
    structure with no exception at the point of damage — the B+Tree's own validators find it later, or a query
    returns a wrong answer and nothing finds it at all.
  verified: the readers bracket: ExclusiveWindowTests.AReadAFenceRanDuringIsReadAgainAndAQuietOneStands (red when EndRead compares only the depth),
            ExclusiveWindowTests.AReadBegunBetweenTheOpeningsTwoIncrementsIsDetected (staged by OpeningProbeForTest; red without the close's bump),
            ExclusiveWindowTests.AForeignReadIsRefusedBeforeItStartsInsideTheWindow (red without BeginRead's entry check),
            ExclusiveWindowTests.AFaultIsRethrownUnlessAFenceOverlappedTheRead,
            TryResolveTests.AForeignCallWhileTheFenceWindowIsOpenThrowsAndTheFenceThreadIsAnswered (all three calls, a fence thread answered),
            TryResolveTests.AFenceThatCameAndWentDuringTheReadIsReadAgainAndOneStillOpenRefusesIt (staged by ReadProbeForTest; red when a call skips
            EndRead).
            ExclusiveWindowTests.LiveWorkload_TheFenceNeverSeesAForeignWriter — a spawn / destroy / indexed-field
            rewrite workload over 6+ ticks asserting zero foreign writers, and asserting ObservedFenceMutation too
            so a fence that wrote no guarded structure fails as loudly as one that was raced. Mutant:
            ForeignThreadMutatingAnIndexInsideTheWindow_IsCaught, which now arms the condition with
            BTree.EnterUnlatchedRewrite before expecting the throw. The complement is pinned by
            ForeignThreadMutatingATreeTheFenceIsNotRewriting_IsFine: window open, 64 latched inserts from a foreign
            thread, zero violations.
            The detector is ExclusiveWindow, an assertion at the MUTATION SITES: armed on NINE typed B+Tree mutators
            and the EntityMap's SEVEN (the "seven and five" this rule claimed were stale), ALWAYS COMPILED (the merge
            gate runs Release, so a [Conditional("DEBUG")] guard is one the gate never executes), and scoped PER
            ENGINE off EpochManager rather than to a process-wide static — under the parallel fixtures a global would
            let one engine's fence indict another engine's legal write.
            The ENGINE's own arming is pinned by
            ExclusiveWindowTests.TheProductionBulkPathArmsTheDetector — every other case here arms the scope from the
            test, so deleting EnterUnlatchedRewrite from BTree.RunBatch left all six of them green while the detector
            went permanently silent (measured 2026-10-05). That case drives the real UpdateValues path against a
            hammering foreign writer and asserts the window's own violation counter, which nothing but the production
            bracket can raise.
            verified: NOT COVERED — the prepare -> apply gap described under `licences:`, and the `never` clause on a
            side transaction below, which the per-structure scoping also stopped detecting: a side transaction
            committed after its creating system returns now reports nothing unless the fence happens to be mid-bulk on
            that exact structure. Both need a detector that spans the window per tree rather than per call.
            EnterBulkBatch — the EntityMap half of the scoping — has no test in either direction.
            Scoped per STRUCTURE since 2026-10-05: NoteMutation takes `unlatchedHere`, and a latched mutator passes
            its own per-instance depth (BTree._unlatchedRewriteDepth, RawValuePagedHashMap._bulkBatchDepth). A
            fence-thread mutation still sets ObservedFenceMutation unconditionally, so the anti-vacuity pairing is
            unaffected; only the VIOLATION narrowed. Before that, the check was "is any fence running on this
            engine", with no idea which structure the caller held — so it rejected every off-tick commit.
            Two cheaper proxies were tried in step 3 and rejected: TransactionChain.ActiveCount counts handles that
            exist rather than threads that are mutating, and reddens 21 tests that legitimately hold a
            committed-or-idle transaction across the fence — `using var tx = ...; tx.Commit();` before the scope
            ends, and the long-lived read transaction that owns a pull View. Asserting "no system runs
            concurrently" verifies the half that was never in doubt. A rule whose verifier cannot fail is worse
            than a rule with no verifier.

## Module: Chunk Dispatch

### CD-01: A chunk is claimed only from the dispatch it belongs to `[fatal]` `[silent]`
  invariant a system's claim word packs the live dispatch's chunk count (high 32 bits) and the next index (low 32 bits); a claim is
            ONE Interlocked.Increment, and it names chunk c of dispatch D only when c < D's count read from that same word
  invariant the word holds count 0 from ResetTickState; a dispatch publishes (count << 32) as its LAST store (OpenChunkClaims, a
            release after _remainingChunks and the prepared state); a completed dispatch leaves its word exhausted — every chunk was
            claimed — so it refuses every claim and nothing has to close it between two dispatches of one tick
  invariant a failed system's chunks are counted down one claim at a time by the ordinary claim loop (DrainClaimedChunk), the
            failure flag read after the claim — never by a loop that cached the dispatch's size
  invariant a claim is compared UNSIGNED against its count, so no number of increments on an exhausted word reads as a chunk
  invariant a parallel query's dispatch ends in CompleteParallelDispatch whether its last chunk ran or was drained: its cleanup runs
            once, and a failed system starts no further phase, whatever the cleanup asks for — the single-threaded path's rule. The
            drain used to complete a failed system without its cleanup (its entity list never returned, its checkerboard phase left
            behind), and a failed phase A still re-dispatched phase B
  invariant a prepare that throws fails THAT system (DispatchParallelQuery, #1063): the failure is recorded against it, its cleanup runs
            once, no further phase starts and it is completed, so its successors are skipped and the tick ends. It runs from its
            predecessor's completion (or the root marking), and escaping from there the worker's safety net blamed the predecessor —
            already complete — and the parallel system was never completed: the tick waited on it forever
  never a chunk index judged against a count read separately from its claim
  rationale: nothing fences workers out between dispatches. A parallel system's ready flag stays set once it completes, and a worker
    can be preempted anywhere in its claim loop and resume one or more dispatches later. With the count and the index held apart,
    three windows let such a worker run a chunk of a dispatch it was never part of: (1) the ready flag read in tick N and a counter
    that ResetTickState had put back to 0 read in tick N+1 — the finished dispatch's chunks re-run mid-tick, and their decrements
    complete the system a second time; (2) an increment past the end of one dispatch judged against the NEXT dispatch's larger count —
    a chunk run twice and the system completed one chunk early; (3) a drainer that had cached a failed dispatch's count swallowing
    the next dispatch's chunks, or hanging its tick. With one word a claim either belongs to the live dispatch — legitimate, whatever
    the worker did before — or answers "nothing left".
  on_violation: silent for an application system — a chunk re-run or skipped outside its dispatch. Observed on the fence through
    window 1: a stale FencePrep repair allocated a cluster, and a stale Finalize drain freed one, under the next tick's systems;
    CellClusterPool's single-writer detector aborted 5 of 40 SWG Tatooine x64/w16 runs on it, and a counting build logged ~2 stale
    claims in one ordinary run. A fence chunk also refuses to run with the fence window closed (FencePhaseExecSystemBase.Execute):
    that names fence work running outside its tick whatever the cause — one of these windows, or a worker left behind when
    shutdown abandons a stalled tick — but it cannot see a stale claim landing inside the NEXT fence window. The claim word is what
    prevents those.
  scope: DagScheduler.cs (ResetTickState, DispatchParallelQuery, OpenChunkClaims, FindReadySystem, ProcessParallelQuery,
         ProcessPipeline, DrainClaimedChunk, CompleteParallelDispatch, AbortSystemFromChunkZero, MarkTrackRootsReady, OnSystemComplete),
         FenceExecSystem.cs (ThrowOutsideFenceWindow)
  verified: ChunkClaimStragglerTests, one deterministic test per window, each reproduced on the pre-fix code —
            AWorkerCaughtMidScan_DoesNotRunChunksOfASystemTheNextTickHasNotDispatched (window 1: FindReadySystemProbe parks a worker
            between P's ready flag and its claim word in tick 1 and releases it in tick 2 before P is dispatched);
            AClaimPastTheEndOfOneDispatch_DoesNotRunAChunkOfTheNext (window 2: ClaimProbe parks a worker after a tick-1 claim past the
            end and releases it once tick 2's larger dispatch is live — chunk 4 ran twice);
            AClaimPastTheEndOfPhaseA_DoesNotRunAChunkOfPhaseB (window 2 within one tick: the same across the #234 checkerboard
            re-dispatch, which is what shows an exhausted word needs no close between two dispatches);
            ADrainerParkedInAFailedTick_DoesNotSwallowChunksOfTheNext (window 3: the worker that threw is parked before its next
            drain claim — 13 of tick 2's 16 chunks were swallowed). Mutant: ACounterOpenAcrossTheTickBoundary_IsCaughtByTheVerifier
            reopens P's finished dispatch's claims before the release. FenceWindowTripwireTests covers the tripwire, and
            ExceptionHandlingTests.AFailedParallelSystem_RunsItsCleanupOnce_AndStartsNoFurtherPhase the completion of a drained system,
            ExceptionHandlingTests.AParallelSystemWhosePrepareThrows_FailsItself_AndTheTickCompletes a prepare that throws (hung before).

### CD-02: A dispatch's chunks tile the cluster list Prepare counted `[fatal]` `[silent]`
  invariant the cluster ranges a parallel QuerySystem's chunks walk tile the list its dispatch splits exactly: chunk k of n walks its share of an
            equal split (PlanQueryChunks, written once into the dispatch's per-chunk plan, CD-03), the first (length mod n) chunks taking one cluster more, so every cluster is walked by exactly one chunk
  invariant the list and its length are read once, in Prepare (OnParallelQueryPrepare), and every chunk walks that array and splits that length,
            never the live pair: a spawn can append to an archetype's list while the chunks run (AddToActiveList, under its latch), and chunks that
            read two lengths do not tile. An append leaves the array's first entries as they are, even when it moves the list to a larger array.
            Clusters appended during a dispatch are walked from the next tick
  requires: CLUSTERWALK-01 (no Destroy commit on the archetype overlaps the walk: a removal swaps the last cluster into the hole, which no snapshot
            of the length protects against)
  on_violation: silent: a cluster walked twice (its entities updated twice, its queries counted twice) or not at all (a tick of work skipped for
    its entities), with nothing raised
  scope: TyphonRuntime.cs (OnParallelQueryPrepare, ChunkUnits, PlanQueryChunks, ExecuteChunkWithAccessor, ExecuteChunkWithTransaction)
  verified: ChunkClusterRangeTests.AListThatGrowsDuringTheDispatch_IsStillTiled (the first chunk spawns a new cluster before the next reads its
            range, on the accessor path and on the per-chunk Transaction path; against the code that split the live length it fails:
            "[0,18) [19,37)" for a list of 36 on both paths, the second chunk splitting the 37 clusters the spawn left). The change-filtered path reaches the
            same plan but no test drives it
  note: no RuleMutant. Putting the live read back on the chunk path would take a seam there; the verifier was run against the code that did it,
        and failed as quoted

### CD-03: A chunk runs with the record its own dispatch's prepare wrote `[fatal]` `[silent]`
  invariant a typed chunked system's prepare (ChunkedCallbackSystem<TContext, TChunk>.Prepare, or a Dag.ChunkedSystem prepare lambda) sizes its
            ChunkTable with Reset and writes every record BEFORE it returns; chunk c of that dispatch runs with record c and no other
  invariant a ChunkTable is written only by prepare, and prepare runs only between dispatches: a dispatch's prepare starts after every chunk of
            the previous dispatch of that system has completed (CompleteParallelDispatch), so no chunk reads a table being rewritten
  invariant the records need no fence of their own: prepare's writes precede the release that publishes the claim word (OpenChunkClaims, CD-01)
            and a chunk is reached only through an Interlocked claim on that word
  invariant a dispatch never reads past what its prepare wrote: a prepare returning more chunks than records fails the system at prepare
            (ChunkPlans.Checked), and a chunk whose index is not below the table's Count throws rather than reading a record left over from a
            larger dispatch — including under -1, which keeps the static ChunkedParallel count and still needs that many records
  never a ChunkTable written from inside a chunk, or shared by two systems
  on_violation: silent — a chunk does the work of another chunk, or of an earlier dispatch: work done twice or skipped, with nothing raised
  scope: ChunkTable.cs (Reset), ChunkedCallbackSystem.cs, ChunkPlans.cs (Checked), LambdaChunkedSystem.cs (OnPrepare), Dag.cs (ChunkedSystem),
         PushHub.cs (Plan, PlaceWorker, FoldFarChunk), TyphonRuntime.cs (PlanQueryChunks), QueryChunk.cs,
         FenceWorkPlan.cs (Build, FenceChunk), FenceExecSystem.cs (DispatchItem)
  verified: ChunkTableTests.TypedSystem_EachChunkRunsWithTheRecordItsDispatchWrote and
            ChunkTableTests.LambdaSystem_EachChunkRunsWithTheRecordItsDispatchWrote (60+ dispatches of 1-13 chunks on 4 workers, the count
            rising and falling; every chunk checks its record's dispatch, index and checksum, and every planned chunk runs once). Run against an
            Execute that read record 0 for every chunk: the typed test and MinusOne_KeepsTheStaticCount fail.
            RealmReplicationTests.EveryServedRealmsIndexChunkReachesItsOwnRealmAndChunk covers the engine's first user, PushHub's realm plan (#1112):
            three served realms each merging in several chunks through the hub; it fails when every record names realm 0, and when every record names
            its realm's chunk 0.
            QueryChunkPlanTests (change-filtered and Versioned parallel dispatches, 600 entities in 16 chunks: every entity to exactly one chunk, every tick)
            covers the runtime's own query plan (#1114) with ChunkClusterRangeTests on its cluster side; both fail when every record takes chunk 0's
            share. Before #1114 no test covered the entity slices at all.
            The parallel fence's plan (#1115) — each chunk's run of FenceWorkPlan.Items, and the item's plan position handed to DispatchItem — is
            covered by PrepSliceEquivalenceTests' SlicedPrep_BuildsTheSameQueueAsTheUnslicedPath (2, 4 and 8 workers), which fail when every item of a chunk
            is given the chunk's first position

### CD-04: A system completes once, whatever throws on its way `[fatal]` `[silent]` (issue #1509)
  invariant every system a dispatch reaches is completed exactly once (OnSystemComplete), whichever hook throws: the system-start hook, which
            opens the system's transaction and selects its entities (TryStartSystem); the system-end hook, which commits or rolls it back
            (EndSystem); the untyped ShouldRun gate; the reactive skip (CompletedByReactiveSkip); a parallel dispatch's cleanup
            (CleanUpParallelDispatch). A throw fails THAT system: the failure is recorded against it, its successors are skipped as
            DependencyFailed, and a parallel one starts no further phase. A failed start is completed without its end hook (RT-02)
  invariant the single-threaded path (RunSystemSingleThreaded) holds the same hooks to the same rule: a throw fails the system and its
            successors, never the tick
  invariant a commit that throws in the end hook fails the system: its writes did not land, so nothing that reads them runs this tick
  rationale: the hooks ran outside the bodies' try/catch. A throw escaped to the worker's last-resort catch, which marks the system failed and
             completes nothing. A throw from a successor's gate also left every later successor of the predecessor's fan-out unreached. The
             track's remaining count never reached zero: the dispatcher spun on it, and every worker found nothing ready and parked, for the
             life of the process. The SWG demo hung that way at tick ~300 under 2 000 connecting sessions, and #879's commit NRE reached the
             same catch. #1063 had closed it for a parallel prepare alone
  scope: DagScheduler.TryStartSystem, DagScheduler.EndSystem, DagScheduler.CleanUpParallelDispatch, DagScheduler.CompletedByReactiveSkip,
         DagScheduler.EvaluateShouldRunAndPrepare, DagScheduler.ExecuteInline, DagScheduler.CompleteParallelDispatch, DagScheduler.FailSingleThreaded
  on_violation: the tick never ends: no exception reaches the host, the workers park, the dispatcher spins a core
  verified: ExceptionHandlingTests.AThrowingLifecycleHook_FailsItsSystem_AndTheTickCompletes (the start hook, the end hook of a system run by a
            worker and of one run inline as a successor, the untyped ShouldRun and the reactive skip, each on 2 workers: the tick advances,
            the throwing system is Exception and its successor DependencyFailed), on 2 workers and single-threaded. Each multi-worker case hangs
            the tick without its hook's guard

## Module: RT — Epoch scope around system bodies

### RT-01: Every system body runs inside an epoch scope, and must not block in it `[fatal]` `[silent]`
  invariant ∀ system S dispatched by the runtime: S's body executes with a live EpochGuard scope on the executing thread, whatever S's shape —
            a serial CallbackSystem / non-parallel QuerySystem gets it from the transaction OnSystemStartInternal creates (Transaction.Init calls
            EnterScope unconditionally); a parallel QuerySystem from its worker's lease, once per chunk (ExecuteChunkWithAccessor →
            PointInTimeAccessor.Enter, EP-04);
            a ChunkedCallbackSystem from the dispatcher itself, once per chunk (ExecuteChunkedCallback); and a parallel QuerySystem that WritesVersioned
            from its per-chunk Transaction (ExecuteChunkWithTransaction) rather than from an accessor — four mechanisms, not three
  invariant a parallel QuerySystem's PREPARE — the runtime's own work before its chunks: the change filter's dirty scan, the tier, sleep and
            descendant materializations — runs inside a scope the runtime opens (OnParallelQueryPrepare, #1063). It reads cluster pages
            through ChunkAccessors like a body does, and outside a scope it read pages nothing protected (Debug asserted, which hung the tick)
  note the parallel-query accessor used to pin for the ACCESSOR'S lifetime (EntityAccessor.InitLightweight): a standing pin rather than a scope, that
       outlived the chunk, the tick and the worker's park, and froze the cache's eviction floor (#1532). It is a lease now, scoped to the chunk (EP-04)
  note the dispatcher's own EpochGuard.Dispose THROWS on a depth mismatch (EpochThreadRegistry.UnpinCurrentThread), so a body that leaks a scope —
       an undisposed Transaction, say — fails loudly here rather than corrupting reclamation silently. That is deliberate: swallowing it would hide
       epoch-depth corruption, which is worse than a loud failure, but it does put a throw on the tick path
  invariant the scopes NEST: EpochGuard.Enter increments a depth and only the outermost scope advances the global epoch, so a body that opens its
            own guard — or the fence, which opens one in its own Execute override — stays correct and costs one atomic pair
  never a system body that blocks — a lock held across I/O, a wait on another tick's work — because the scope pins an epoch for the body's whole
        duration and page eviction plus view-buffer reclamation wait on the oldest live epoch (PS-09)
  note the guarantee is scoped to a runtime WITH a live engine. ExecuteChunkedCallback runs the body unscoped when Engine or its EpochManager is
       null, because throwing an NRE on the tick path would be worse and this file guards Engine at ten other sites (TyphonRuntime.cs:588, :1064
       and the Engine?.SpatialGrid reads). That case is pre-#909 behaviour for this shape, not a regression — but it IS the one hole in the ∀, and
       a body that reaches it can take no page access safely
  requires: PS-02 (every page access sits inside an EpochGuard scope — this rule is how a system body satisfies it without saying so)
  rationale: ClusterSpatialQuery is PUBLIC and its enumerator builds a ChunkAccessor over cluster pages, so it needs the pages pinned. EpochGuard is
    internal and stays internal (a public RAII pin is the footgun PS-09 describes), so the guarantee has to come from the framework rather than from
    the caller. Before this rule, ChunkedCallbackSystem — also public — was the one shape the dispatcher gave no scope: a user could write that shape
    and then had NO legal way to call the public spatial query from it, because the only way to satisfy the documented precondition was a friend
    declaration. Making the dispatcher open the scope costs one Interlocked pair per chunk against a per-dispatch overhead already in the 10-30 µs
    range, and it is what lets the query's XML doc stop naming a precondition its caller cannot express.
  on_violation: a body reading cluster or component pages with no live scope can have those pages reclaimed under it mid-read — a torn read or a
    use-after-free, silent, and only under eviction pressure. The reverse violation, blocking inside the scope, is silent too: reclamation stalls
    behind the oldest live epoch and the page cache grows until something else fails
  scope: TyphonRuntime.cs (ExecuteChunkedCallback, ExecuteChunkWithAccessor, ExecuteChunkWithTransaction, OnParallelQueryChunk, OnParallelQueryPrepare),
         Transaction.cs (Init),
         ChunkedCallbackSystem.cs,
         PointInTimeAccessor.cs (Enter, WorkerLease), EpochGuard.cs (Enter, Dispose), ClusterSpatialQuery.cs
  verified: EpochScopeAroundSystemBodiesTests — one test per mechanism, each asserting a live scope from inside the body:
            ASerialCallbackSystemBody_RunsInsideAnEpochScope, AParallelQuerySystemBody_RunsInsideAnEpochScope,
            AChunkedCallbackSystemBody_RunsInsideAnEpochScope (the last fails on the pre-fix dispatcher, which called CallbackAction with no guard), plus
            AChunkedCallbackBody_CanRunThePublicClusterSpatialQuery, the case the rule exists for;
            ParallelChangeFilterEpochTests.AParallelChangeFilterOverAnIndexedComponent_KeepsTicking_AndSeesItsChanges the prepare (red without its
            scope: the Debug assert, then the hung tick)

### RT-02: A system's transaction is started once per run and ended once, by that run `[fatal]` `[silent]` (issue #879)
  invariant the start hook installs the run's transaction only into an empty slot (Interlocked.CompareExchange), and refuses before
            touching anything when a run of the same system is live: it throws, the system fails (CD-04) and the tick ends failed
  invariant the end hook takes the transaction exactly once (Interlocked.Exchange): an end that finds the slot empty for a system that takes
            the start hook is a second end of one run — counted (TyphonRuntime.DuplicateSystemEnds) and logged Critical, never acted on
  invariant a start that throws undoes its own work before it propagates — its transaction taken back out of the slot only if still its own,
            disposed, its entity list returned, its lifecycle span closed — and the scheduler then fails the system WITHOUT calling the end hook
            (CD-04). An end is only ever the end of a run whose start succeeded, so it never has to guess whose transaction the slot holds
  requires: CD-01 — a system completed twice is what lets its next run start over the live one
  rationale: two NullReferenceExceptions from a commit's tail, always on runtime workers, read as one Transaction ended by two owners: the
             transaction's _dbe nulled by its reset while its Commit ran. A system completing twice (CD-01's window 1) ended its tick early;
             the next tick started the still-running system again and overwrote its slot; the old run's end then committed and disposed the
             new run's transaction under it, and a double dispose could pool one object twice
  scope: TyphonRuntime.OnSystemStartInternal, TyphonRuntime.OnSystemEndInternal, TyphonRuntime.DuplicateSystemEnds
  on_violation: a transaction committed, disposed or pooled by a run that does not own it: an NRE in a commit, one object handed to two
                systems, a run's writes lost
  verified: SystemTransactionLifecycleTests.ASystemEndedTwice_IsCounted_AndEndsNothingElse,
            SystemTransactionLifecycleTests.ASystemStartedOverALiveRun_IsRefused_AndTheLiveRunCommits (red with an unguarded start: the
            live run's writes are lost) [VerifiesRule]

## Module: Worker Wake

Between dispatches every worker parks in a kernel wait. These rules say how a dispatch gets each one back.

### WK-01: Every dispatch wakes every parked worker `[perf]` `[silent]`
  invariant each worker parks between dispatches on its OWN event (_workerWake[workerId], one per worker, made by the DagScheduler constructor);
            every dispatch Sets every worker's event (WakeWorkers, called by DispatchTrackMultiThreaded), and so do Shutdown and Dispose
  invariant the generation is bumped BEFORE any Set — an Interlocked.Increment, a full fence — so a worker a Set wakes reads a generation at least
            as new as that Set's: the one it last joined only when the Set was stale, which the next invariant consumes. The dispatcher never Resets
            an event
  invariant only the owning worker Resets its event: after EVERY return from its Wait, and BEFORE it re-checks the generation, with a full barrier
            between the two (a store, then a load, which x64 reorders too; the barrier is explicit rather than left to Reset's own implementation).
            Never between the check and the Wait, where the Reset would swallow a Set that landed in between. Any Set the Reset clears then belongs
            to a generation the re-check sees
  invariant a worker starts from the generation Start found (_generationAtStart), not the one its thread first reads: a thread that first
            runs after the first bump still joins that dispatch
  invariant the backstop (BetweenTickWaitBackstop, 50 ms) is a shutdown-liveness net, not a way to be woken
  rationale: one event shared by the pool made every released worker re-take the event's lock to leave its Wait, a convoy: with 32 workers the
    median ran 293 µs after the Set and the last 5.9 ms. With an event each nothing queues, and a wake can only be lost through the orderings
    above
  on_violation: a worker sits a dispatch out until its backstop, or spins on a Set it has already seen until the next dispatch (the first
    per-worker cut did: 114 k loop iterations in one gap). It costs latency, not correctness: the dispatch completes on the other workers, only
    later. Silent: a lost wake the next dispatch's Set rescues leaves no trace (WK-02)
  scope: DagScheduler.cs (DagScheduler, WorkerLoop, WakeWorkers, DispatchTrackMultiThreaded, Start, Shutdown, Dispose)
  verified: WorkerWakeTests — EveryDispatch_WakesEveryWorker (two dispatches a tick, each chunk waiting until every worker is inside one);
            AWakeLandingAsAWorkerParks_IsNotLost (a worker held between the check and the Wait until the next dispatch has Set its event; it also
            fails, on no worker ever reaching the Wait with its event clear, when the Reset comes after the check instead of before it);
            AWokenWorker_FindsTheDispatch_BeforeTheLastSet (the dispatcher held before the last Set: a worker already Set must not park again;
            it sees a bump placed after the first Set, which the wake latency hides from every other test);
            AWakeAlreadySeen_IsConsumedNotSpunOn (a stale Set costs one round, not a spin, bounded in ticks);
            AWorkerThatStartsLate_JoinsTheFirstDispatch; Shutdown_WakesEveryParkedWorker. Mutant:
            ASetSwallowedBeforeTheWait_IsCaughtByTheVerifier (the held worker Resets its own event once the dispatch has Set it)
  note: hand-made mutants, each caught by its test: the last worker never woken, no Reset after a return, the generation read at thread start,
        Shutdown without a wake (when the per-worker wake landed); the bump after the Sets, and a second Reset just before the Wait (2026-09-14).
        No test pins the dispatcher never Resetting, the barrier after the Reset, or Dispose's wake (every test calls Shutdown first)

### WK-02: A lost wake is counted once, and nothing else is counted
  invariant the dispatcher publishes _wokenGeneration once a round's Sets are all done. A worker whose backstop fires while _wokenGeneration is
            newer than the generation it last joined, with its own event still clear, missed that round's Set: it is counted once
            (LostWakeCount, and TickTelemetry.LostWakes of the tick that catches it, which may be the one after) and warned about once per scheduler
  never counting a backstop that fires between a bump and the worker's own Set (_wokenGeneration still older), nor one whose Set landed after
        the backstop and before the check (the event is set)
  requires: WK-01 (the bump before every Set, and only the owning worker Resetting its event, after each return and before the re-check: together
            they make a clear event after a completed round mean a lost Set)
  note: the count sees only a lost wake the backstop resumes. One the next dispatch's Set rescues first leaves no trace, so at tick rates faster
        than the backstop a broken protocol mostly reads zero: non-zero proves a defect, zero proves nothing, and WK-01's tests remain the check.
        No tag: a wrong count is neither corruption nor detectable. The once-per-scheduler warning is not asserted by any test
  scope: DagScheduler.cs (WorkerLoop, OnLostWake, DispatchTrackMultiThreaded, LostWakeCount), DagScheduler.Telemetry.cs (ComputeAndRecordTelemetry)
  verified: WorkerWakeTests — ALostWake_IsCountedOnce (a wake taken away before the worker parks, counted once in total and in the ticks'
            telemetry); ABackstopFiringBeforeItsSetArrives_IsNotALostWake; ASetLandingAfterTheBackstop_IsNotALostWake
  note: no RuleMutant. When the counter landed, hand-made mutants of the check, one of them dropping the clear-event clause, were each caught
        by these tests

### WK-03: A worker parked inside a dispatch is woken for the work it is needed for, and when the dispatch ends `[perf]` `[silent]`
  invariant under the parking policy (HotSpinners >= 0) an idle worker spins with PAUSE, never a yield, and after ParkAfterUs parks on its OWN in-tick
            event (_parkWake[workerId]) unless fewer than HotSpinners other workers are spinning; its state (_idleState) is busy, spinning or parked
  invariant a worker parks by storing "parked" and counting itself (_parkedCount, an interlocked increment: a full fence) BEFORE it re-checks for work,
            the dispatch's end and shutdown; a publisher stores the ready flag and claim word BEFORE a full fence and only then reads the parked count
            and the states (WakeParked). One of the two sees the other: the fenced store-buffer pattern
  invariant a wake is claimed by compare-exchanging a state from parked to busy; the claimer alone Sets the event, and the worker alone Resets it, only
            after consuming that Set (also when it un-parks itself and loses the race to a claimer): an event is set exactly when a claimed wake is
            unconsumed
  invariant a multi-chunk dispatch (DispatchParallelQuery, a pipeline's successor publish) wakes one parked worker per chunk beyond the publishing worker
            and the workers spinning at that moment (WakeForChunks); the completion that takes _systemsRemaining to zero wakes every parked worker, and so do
            the end of DispatchTrackMultiThreaded, Shutdown and Dispose
  invariant the park wait's backstop (ParkBackstop, 2 ms) is a liveness net, not a way to be woken
  rationale: the legacy policy spun, then yielded forever. Thread.Yield gives the core up only to a thread ready on it and otherwise returns at once, so
    an idle worker was a tight loop at 100 % of a core — measured on the SWG demo at 1 000 sessions as ~36 % of worker time inside dispatches — which
    starved the thread pool running the sends and ASP.NET Core. Parking (no hot spinner, park after 10 µs) returned ~2.9 cores and made the tick 4.3 %
    shorter at P50 and 6.2 % at P99 over six interleaved pairs, with the same worker work per tick. A worker left parked when its dispatch ends is still
    inside it: the next dispatch's wake Sets the between-tick events (WK-01), not the park events, so it stays there until its backstop or until some later
    multi-chunk dispatch happens to wake it — which is why the end of a track must wake it
  on_violation: a worker sleeps through work it was needed for until the backstop — latency, not corruption: the dispatch completes on the other
    workers, later. Silent: nothing counts a late wake
  scope: DagScheduler.Idle.cs (ParkIdleWorker, WakeParked, WakeForChunks, CountSpinning), DagScheduler.cs (WorkerLoop, DispatchParallelQuery,
         OnSystemComplete, DispatchTrackMultiThreaded, Shutdown, Dispose)
  verified: WorkerParkingTests — every test with no hot spinner, parking at once and a 30 s backstop, over all-hands parallel systems whose chunks wait
            for the whole pool: AParallelDispatchAfterASerialGap_WakesTheParkedPool (the pool parks during a serial gate, the dispatch after it must wake
            it); TheEndOfADispatch_ReturnsEveryParkedWorkerToTheBetweenTickWait (one serial system per tick: every worker must reach the between-tick
            wait on most ticks); NoWakeIsLost_AcrossThousandsOfParks
  note: no RuleMutant. Hand-made mutants, each caught (2026-09-22): WakeForChunks made a no-op fails the serial-gap and churn tests; both track-end
        wakes removed fails the end-of-dispatch test. That test replaced one that ended a track and needed all hands in the next, which the mutant
        passed: the next track's multi-chunk root dispatch woke the leftover workers itself

## Module: API Contract Stability

### AS-01: `.After()` / `.Before()` survive auto-DAG `[design]`
  invariant: explicit edge declarations remain functional
  rationale: needed for W×W disambiguation (AC-01), explicit pure-ordering escape hatch
  scope: SystemBuilder.After, SystemBuilder.Before, RuntimeSchedule.Build (Phase 2)

### AS-02: Backwards compatibility for non-fluent callers `[design]`
  invariant: pre-RFC code calling `b.Name(...); b.After(...);` (return value discarded) compiles unchanged
  rationale: SystemBuilder methods now return `this`; old callers ignore the return value transparently

---

## Cross-references

- Implementation: `design/Runtime/07-system-access-declarations.md` (private knowledge base — named, not linked)
- Related rules: [`durability.md`](./durability.md) (the WAL/checkpoint pipeline runs orthogonal to scheduler concerns)
- Source files (two-namespace split — both `public/` and `internals/` folders sit under the flat namespaces `Typhon.Engine` (public) and `Typhon.Engine.Internals` (internal); TYPHON008 enforces accessibility-vs-namespace alignment, not per-subsystem namespaces):
  - `src/Typhon.Engine/Runtime/public/Phase.cs`
  - `src/Typhon.Engine/Runtime/public/Track.cs` / `Dag.cs` (#354 Track → DAG hierarchy)
  - `src/Typhon.Engine/Runtime/public/SystemAccessDescriptor.cs`
  - `src/Typhon.Engine/Runtime/public/RuntimeSchedule.cs` (Build orchestration — per-DAG resolution)
  - `src/Typhon.Engine/Runtime/public/DagScheduler.cs` (dispatch wrappers)
  - `src/Typhon.Engine/Runtime/internals/AccessDagDeriver.cs`
  - `src/Typhon.Engine/Runtime/internals/SystemAccessValidator.cs`

---

## Module: DSEL — Dispatch selection (Realms RT-1)

Which clusters a QuerySystem runs over this tick — its tier, its `cellAmortize` bucket, the awake clusters — is decided in ONE place,
`TyphonRuntime.SelectDispatchClusters`, and every dispatch path draws from it. Before RT-1 only the parallel non-Versioned path applied
dormancy and amortization; the non-parallel path, the Versioned paths and the change-filter scans each re-derived their own list.

### DSEL-01: Every QuerySystem path dispatches the one selection `[fatal]` `[silent]`
  invariant ∀ QuerySystem S with a bound archetype, ∀ run: the entities S's callback receives come from the clusters
            SelectDispatchClusters returned for that run (or, for a checkerboard system, the half of them its phase serves),
            whatever S's shape — parallel or not, Versioned or not
  invariant a null selection means "nothing narrows S": it covers its whole view (the zero-copy path); a non-null one is
            materialized from those clusters, never from a fresh walk of the tier index
  invariant ONE selection per run: made at the run's entry point (the parallel Prepare's first phase, OnSystemStartInternal) and
            only read afterwards — every materialization, including a change filter's first-tick fallback, reads it
            (BuildFullViewEntitySet); a second selection would rewrite the buffer the dispatch already handed out
  invariant the tier selected is the EFFECTIVE tier: the system's filter AND its view's (ViewBase.TierFilter), on every path;
            without a grid no tier applies, on every path; a disjoint pair is refused at runtime construction
  invariant every tier a system can select is rebuilt and its multi-tier merge prepared at tick start (TI-01); dispatch never
            rebuilds and never fills the shared merge cache (a set not prepared is merged into the system's own buffer)
  invariant sleeping clusters are absent from every path, including the change-filter dirty scans (both branches)
  never cellAmortize together with a change filter (refused at build: striding a once-delivered dirty set drops changes)
  never checkerboard together with a change filter (refused at build: the dirty list has no half, both phases would process it)
  scope: TyphonRuntime.SelectDispatchClusters, TyphonRuntime.OnParallelQueryPrepare, TyphonRuntime.BuildFullViewEntitySet,
         TyphonRuntime.PrepareVersionedFallback, TyphonRuntime.ScanClusterDirtyEntities, TyphonRuntime.ScanClusterDirtyEntitiesIntoSet,
         RuntimeSchedule.ValidateRegistration
  on_violation: a non-parallel or Versioned tier system integrates every entity of every tier each tick — with cellAmortize N,
                with N× dt (AmortizedDeltaTime) — and dormant clusters are simulated; a Versioned checkerboard system
                processes its whole tier in both phases. Nothing raises.
  verified: DispatchSelectionTests

### DSEL-02: The cellAmortize bucket is keyed on the system's run count `[silent]`
  invariant bucket(S, run) = runIndex(S) mod cellAmortize, where runIndex counts the runs S actually made (advanced once per run at
            its entry point, never for a tick the scheduler skipped, never twice for a checkerboard's second phase)
  never keyed on the tick number: a TickDivisor sharing a factor with cellAmortize then never visits some buckets
        (TickDivisor 2 × cellAmortize 2 → tick always even → bucket 0 only → half the clusters never run)
  scope: TyphonRuntime.SelectDispatchClusters, TyphonRuntime._systemRunCount
  on_violation: clusters starved for the life of the process, silently
  verified: DispatchSelectionTests.TickDivisor2_CellAmortize2_EveryClusterVisited

### DSEL-03: A system's integration step is its own revisit interval `[silent]` (issue #1293)
  invariant AmortizedDeltaTime(S) = DeltaTime x EffectiveRateDivisor(S) x (amortizeApplied(S) ? CellAmortize(S) : 1), on EVERY
            path that builds a TickContext for a system — the serial query, the parallel non-Versioned chunk, the parallel
            Versioned chunk, and the chunked callback
  invariant EffectiveRateDivisor is the spacing the SCHEDULER is enforcing this tick, not the declared TickDivisor alone: a run
            must pass both rate gates, so under overload a Normal-priority system runs on the ticks divisible by TickDivisor
            AND by ThrottledTickDivisor — their LCM. (divisor 2, throttled 3) runs every 6 ticks under load, not every 2
  invariant the amortization factor counts only when the run's selection STRIDED: the bucketing lives on the tier-scoped path,
            so a system whose EffectiveTier collapsed to All (no grid, no tier index) covers everything every run however it was
            declared, and the step is then the rate divisor alone. Read from the run's own selection, like the realm stride
  invariant the PRODUCT of the strides, not the larger: the rate divisors skip whole runs and cellAmortize skips clusters within
            a run, so a cluster of a (divisor 2, amortize 3) system is revisited every 6 ticks and steps by 6 periods. DSEL-02
            is what makes the product exact rather than an upper bound — the bucket is keyed on run count, so the divisor
            cannot alias the rotation into an uneven revisit interval
  invariant DeltaTime is NOT scaled by any stride: it is the fixed simulation step, the same for every system whatever its rate (TC-04,
            #1695 — it was the measured inter-tick interval until then; "how long since the last tick" in wall time is WallDeltaTime). The
            product is therefore exact: AmortizedDeltaTime is the simulation time one pass of the system covers
  never a divided system together with a change filter (refused at build, DSEL-01): a filter's dirty set is delivered once, so
        the skipped ticks' changes are gone rather than deferred
  note: ShouldRun and a reactive change-filter skip are NOT accounted for. They are the application's decision about one tick
        rather than a declared rate, and the engine cannot attribute elapsed time to a condition it does not own.
  scope: TyphonRuntime.AmortizedDeltaTimeFor, TyphonRuntime.ExecuteChunkedCallback, TyphonRuntime.ExecuteChunkWithAccessor,
         TyphonRuntime.ExecuteChunkWithTransaction, TyphonRuntime.OnSystemStartInternal, TyphonRuntime.SelectDispatchClusters,
         DagScheduler.EffectiveRateDivisor, TickContext.AmortizedDeltaTime, RuntimeSchedule.ValidateRegistration
  on_violation: a system at divisor N integrates at 1/N of real time — movement, decay and timers all run slow, with nothing
                raised and every test green, because the error is proportional and a fixture that asserts "it moved" still passes
  verified: DispatchSelectionTests.TheStepEqualsTheMeasuredRevisitInterval (the interval MEASURED, not the formula restated),
            DispatchSelectionTests.TickDivisor_ScalesAmortizedDeltaTime, DispatchSelectionTests.TickDivisor_DeltaTimeIsTheFixedStep,
            DispatchSelectionTests.TickDivisorWithChangeFilter_IsRefusedAtBuild,
            DispatchSelectionTests.ThrottledTickDivisor_ScalesAmortizedDeltaTimeUnderOverload,
            DispatchSelectionTests.CellAmortizeWithoutATierIndex_DoesNotClaimAStrideItDidNotTake,
            DispatchSelectionTests.TickDivisorAndCellAmortize_StridesMultiply, DispatchSelectionTests.TickDivisor_RunsOnlyOnItsOwnTicks

### DSEL-04: A tick offset never separates two divided systems the DAG joins `[fatal]` `[silent]` (issue #1294)
  invariant a gated system runs exactly on the ticks where tick mod gate == TickOffset, for EVERY gate it has: TickDivisor
            always, and ThrottledTickDivisor additionally at OverloadLevel >= 1 for Normal priority. The offset is used raw by
            both, which is sound because it is bounded by the TIGHTEST gate — so no gate has to reduce it, and the throttled
            path pays no integer division on ticks already short of budget
  invariant TickOffset < OffsetBound(S) = min over the gates of S that exceed 1, or 1 when it has none. Bounding by TickDivisor
            alone would leave a throttle-only system (TickDivisor 1, ThrottledTickDivisor 4) with no phase, so every one of
            them re-synchronises onto phase 0 when overload engages — the spike this rule exists to remove
  invariant one offset per connected component of the rate-gated subgraph (nodes: OffsetBound > 1; edges: any DAG edge between
            two of them), and that offset is below the component's tightest bound so every member can reach it
  invariant components that requested nothing are spread by ONE cursor over the whole schedule, not one per bound: a per-bound
            cursor puts the first bound-2 and the first bound-4 component both on phase 0, which is the pile-up being removed
  invariant co-running is preserved by construction, not by solving: two systems share a tick iff o1 == o2 (mod gcd(d1, d2))
            (CRT), and one offset common to the component satisfies that for every edge in it trivially
  invariant assignment is STATIC — decided once at RuntimeSchedule.Build from declaration order, never from measured cost: a
            schedule whose shape depends on last tick's timings is not a static DAG
  never an explicit offset outside [0, OffsetBound(S)), one at or above its component's tightest bound, or two disagreeing
        offsets in one component (all refused at build; the disagreement names both systems, the closure bound names the asker
        and the bound)
  never an offset on a system with no gate above 1 (refused at build: no gate would apply it, so it would silently do nothing —
        and the guard tests against AutoTickOffset, not against 0, or an explicit 0 and an explicit -3 both slip through)
  why: for a plain component read a staggered consumer sees output a few ticks old, which the DAG never promised otherwise —
       it orders systems rather than making their inputs fresh. For an EVENT QUEUE it is silent damage: a producer and
       consumer that stop sharing a tick change what the queue holds when the drain runs, and drain is single-consumer
       precisely because its timing is load-bearing (EQ-04)
  note: ONLY DIRECT edges union, and the transitive case is accepted rather than overlooked. A div 2 -> B div 1 -> C div 2
        leaves A and C in different components, so they may hold different phases. That is sound because every relationship
        whose freshness is DECLARED carries a direct edge of its own: AccessDagDeriver emits producer->consumer for
        WritesEvents x ReadsEvents (ED-05c) and writer->reader for Writes x ReadsFresh, whatever phases the two sit in. What
        is left staggerable is a transitive chain of PLAIN reads, which is what the DAG only ever ordered. The alternative —
        unioning through undivided interiors — was rejected after measuring its reach: in any real schedule nearly everything
        is connected through some every-tick system, so it collapses the schedule into one component and the stagger does
        nothing. A system needing another's output in ITS OWN tick says so with ReadsFresh or a queue, and is then unioned.
  scope: RuntimeSchedule.AssignTickOffsets, RuntimeSchedule.OffsetBound, DagScheduler.CheckOverloadSkip,
         SystemDefinition.TickOffset, SystemDefinition.AutoTickOffset, SystemBuilder.TickOffset, SystemStat
  on_violation: a producer and its consumer never run in the same tick again. The queue drains against a batch assembled on a
                different tick from the one that filled it, so events are processed late, in the wrong groups, or dropped by an
                overflow that the paired cadence used to prevent. Nothing raises.
  verified: TickOffsetTests.NoEdgeInTheGraph_SpansTwoOffsets, TickOffsetTests.SystemsTheDagJoins_KeepOneOffset,
            TickOffsetTests.AClosuresOffset_IsBelowItsSmallestDivisor,
            TickOffsetTests.AnOffsetItsThrottledGateCannotReach_IsRefusedAtBuild,
            TickOffsetTests.AnOffsetBothGatesCanReach_RunsUnderBoth,
            TickOffsetTests.EachSystemRunsOnItsOwnPhase_AndNeverOnTheOthers,
            TickOffsetTests.TwoJoinedSystemsAskingForDifferentOffsets_AreRefusedAtBuild,
            TickOffsetTests.AnEdgeSpanningTwoPhases_IsCaughtByTheVerifier,
            TickOffsetTests.AQueueBetweenTwoGatedSystems_UnionsThemAcrossAnUndividedMiddle,
            TickOffsetTests.ATransitivePlainReadPath_MayBeStaggered,
            TickOffsetTests.AThrottleOnlySystem_StillGetsAPhase,
            TickOffsetTests.AnOffsetOnAnUngatedSystem_IsRefusedAtBuild

### DSEL-05: A QuerySystem receives its selection as a cluster range on every path `[silent]` (issue #908)
  invariant a QuerySystem over a cluster archetype receives the clusters its entities were selected from as ClusterIds with a range covering
            them — the chunk's share on the parallel path, the whole selection (0 to its count) on the serial one; with nothing narrowing the
            system, the archetype's active list read once as a pair (CLUSTERWALK-02)
  invariant TickContext.Accessor is non-null wherever TickContext.Transaction is: the transaction is an EntityAccessor, so one cluster walk
            over ctx.Accessor runs on every dispatch path
  invariant a selection of no cluster arrives as a non-null ClusterIds and an empty range; ClusterIds is null only for a system with no view
            or no cluster state
  rationale: DSEL-01 gave the serial path the same selection and stopped short of its context: ClusterIds null, the range (0, 0), Accessor
             null. A walk written for the parallel path threw on ctx.Accessor, or over ctx.Transaction walked nothing, silently
  scope: TyphonRuntime.OnSystemStartInternal, TickContext.ClusterIds, TickContext.Accessor
  on_violation: a serial system walks no cluster, or throws, where the same body on the parallel path works
  verified: DispatchSelectionTests.OneClusterWalk_VisitsTheSelection_SerialAndParallel (serial and parallel, the whole view and a tier: the walk
            visits the entities the context lists; both serial cases red without the serial context's selection) [VerifiesRule]

## Module: BIND — QuerySystem ↔ archetype binding

A `QuerySystem` — parallel or not (RT-1, Realms) — is bound to one `ArchetypeClusterState` at runtime construction. That binding decides two things at
once: whether the system takes cluster-RANGE dispatch, and whether the #327 per-(system, archetype) touch rollup can emit at
all. Both failures are silent.

### BIND-01: A permanent binding is never decided by a transient condition `[fatal]` `[silent]`
  invariant the binding is resolved from facts that cannot change after construction — the system's input-view archetype and
            whether that archetype is cluster-eligible. Population is NOT such a fact.
  never gating the binding on `ActiveClusterCount > 0`. It is a runtime population count read once, in the constructor; an
        application that builds its runtime before loading its data — the order every sample and every capture harness uses —
        is then unbound for the life of the session.
  enforce bind whenever `ArchetypeClusterState != null`; both dispatch paths already read the count LIVE per tick
          (`PrepareFullNonVersioned` → 0 chunks → `EmptyInput` skip; `ExecuteChunkWithAccessor` → an empty range), so an
          archetype empty at construction and empty forever behaves exactly as before.
  scope: TyphonRuntime.ResolveChangeFilters (construction), TyphonRuntime.BuildTierIndexesAtTickStart (late recovery),
         TyphonRuntime.SystemArchetypeIdOf
  on_violation: the system silently falls back to materializing a per-entity id list from its view instead of taking
                cluster-range dispatch — a permanent performance regression on precisely the storage mode cluster dispatch
                exists for — and gate 1 of the touch rollup stays shut, so the Workbench Data Flow panel is empty forever.
  rationale: #631. A bound state whose count is zero was ALWAYS reachable — nothing un-binds a system whose archetype is
             later drained — so requiring the count at bind time was checking a condition the rest of the code already
             tolerates.
  verified: SystemArchetypeTouchTests.ParallelSystem_OnAnArchetypePopulatedAfterConstruction_StillBindsToIt [VerifiesRule],
            at 1 and 4 workers. Asserts the BINDING only, deliberately: the obvious follow-on — that the system then walks
            cluster ids — cannot be asserted in this ordering, because the input view was necessarily built before the spawns
            and an unfiltered pull view is frozen at construction (#718).

### BIND-02: A system binds to ITS OWN view's archetype `[fatal]`
  invariant every resolution site derives the archetype from `_systemViews[i].QueriedArchetypeId`, never from a scan of the
            global registry
  never taking "the first cluster-eligible archetype found". Correct only in a world with exactly one, which is why it
        survived so long.
  enforce both sites resolve by id and require `IsClusterEligible`; both set `_systemArchetypeIds[i]`, not just
          `_systemClusterStates[i]` — a system bound without its archetype id keeps the touch rollup shut
  scope: TyphonRuntime.ResolveChangeFilters, TyphonRuntime.BuildTierIndexesAtTickStart
  on_violation: the system receives ANOTHER archetype's cluster ids — a page-index-out-of-range throw when the counts
                differ, silent double- or zero-processing when they happen to match.
  rationale: #662, twice. The construction site was fixed; an identical copy survived in the late-spawn recovery path and
             was found only because #631 sent someone back to the same file. A rule stated once for one call site is a rule
             enforced at one call site — the same lesson IXS-03/IXW-01 record for readers and writers.
  requires BIND-01 (the recovery path exists only because the binding could fail at construction)

### BIND-03: The entity count a system reports is the one it processed `[silent]`
  invariant `SystemTelemetry.EntitiesProcessed` equals the entities the system's dispatch actually covered this tick
  scope: TyphonRuntime.PrepareFullNonVersioned / PrepareFilteredNonVersioned / PrepareVersionedFallback / OnSystemStartInternal,
         TyphonRuntime.EmitSchedulerSystemArchetypeIfActive (gate 2), DagScheduler.InspectorChunkEnd, tier-budget rollup
  on_violation: under-report ⟹ the touch rollup, the tier-budget rollup and the Execution Inspector all silently flatten to
                zero. Over-report ⟹ worse: the Data Flow panel shows numbers nobody did, which is not distinguishable from
                real work by anyone reading it.
  rationale: #631 hypothesised that this was structurally 0 for cluster-native parallel systems — that gate 1 selected
             exactly the systems for which gate 2 could never pass. Measured and REFUTED: both gates pass together, and the
             count is exact. Recorded as a rule anyway because the hypothesis was plausible, and the only reason it is known
             to be false is that someone finally asserted on the number.
  verified: SystemArchetypeTouchTests.ParallelClusterNativeSystem_ReportsTheEntitiesItProcessed [VerifiesRule], at 1 and 4
            workers, asserting EQUALITY with the entities the walk visited rather than `> 0`.

### BIND-04: A system's input View reflects membership as of the tick it runs in `[fatal]` `[silent]`
  invariant for every system with an input View, the entity set the system dispatches over is the query's result as of THIS
            tick, not as of the moment the View was constructed
  never a View passed as `input:` whose membership is never re-evaluated after construction
  enforce `TyphonRuntime.RefreshSystemInputViewsAtTickStart` re-queries every PULL-mode system input once per tick, on the
          scheduler thread, BEFORE the tier-index rebuild and before any dispatch — both read the entity set, so a set
          refreshed after them is a set they do not know about. Incremental views are excluded because they already receive
          spawns and destroys as ViewRegistry deltas, and draining their ring buffer here would consume entries the
          per-system consumption path expects to still be there. A View shared by two systems refreshes once.
  scope: TyphonRuntime.RefreshSystemInputViewsAtTickStart, ViewBase.IsPullMode, ViewBase.LastSystemInputRefreshTick,
         EcsQuery.ToPullView, EcsView.RefreshPull
  on_violation: no system ever processes an entity spawned after startup. Silent — the system runs every tick and reports a
                plausible entity count, while the missing entities are committed, durable and queryable by everything else.
  rationale: #718. `ToView()` has two modes and only one is live: with a `WhereField` predicate it subscribes to the
             ViewRegistry, without one — the plain `Query<T>().ToView()` every sample and every doc uses to mean "all
             entities of this archetype" — it registers nothing. The API rewarded NARROWING with correctness. It is also
             #631's actual cause: a harness that builds its views before loading its data reports zero entities processed on
             every tick, and the Data Flow panel is then honestly empty.
  note direction 1 — the lifecycle-level channel views subscribe to BY ARCHETYPE — shipped in #790 and is the `MEMB` module in
       `rules/ecs.md`. This rule still names `IsPullMode` rather than `IsMembershipEligible`, and deliberately: it must go on
       driving all THREE pull shapes, and only the archetype-only one has a channel. For that one the per-tick refresh is now
       O(changed) with an O(1) gate when the archetype is untouched (measured ~3 100 us -> 0.25 us at 50 000 entities, three runs); for the
       `.Where(lambda)` and spatial ones the cost is unchanged — an O(N) re-query plus the set `EcsQuery.Execute` allocates —
       because a membership notification cannot re-evaluate an opaque delegate or a position. See `MEMB-03`.
  note a pull View held by USER code and never refreshed is still a snapshot — that part is unchanged and is deliberate
       (ADR-042: a View holds no transaction, so it has no snapshot to become live against).
       `ViewCreatedBeforeTheSpawns_ConvergesWithOneCreatedAfter` is no longer quarantined: #790 gave it the channel it was
       waiting for, and it now asserts convergence after ONE refresh plus which PATH delivered it, because convergence alone
       is satisfied by the O(N) rescan the channel exists to remove.
  verified: SystemInputViewLivenessTests.SystemInputView_SeesEntitiesSpawnedWhileTheRuntimeIsRunning — spawns while the
            runtime is ticking, which no fixture anywhere did before, and asserts the system sees 20 rather than 10.
  requires BIND-01 (a system with no input View has no membership to keep fresh)

## Module: TR — Tick telemetry ring readers

`TickTelemetryRing` is written once per tick by the tick driver and read by everything that reports what the engine is doing: the HTTP stats
snapshot, the `STATS` block that reaches game clients, the push-replication operator records. Its two bounds are the only thing a reader has to
go on, and both report `-1` while the ring is empty — which is the state EVERY reader sees on tick 0, because the ring is written at the end of a
tick. The hand-written window pass does not survive that, and three shipped copies of it did not.

### TR-01: A window pass over the tick telemetry ring never asks it for a tick the ring does not hold `[fatal]` `[silent]`
  invariant a reader resolves its window through `TickTelemetryRing.TryGetRange`, which returns false for an empty ring and otherwise yields
            `first >= OldestAvailableTick` and `last == NewestTick`; every tick in `[first, last]` is one `GetTick` / `GetSystemMetrics` accepts
  never a reader forming its own bounds as `Math.Max(OldestAvailableTick, tick - window)`: on an empty ring that is `Math.Max(-1, -1)` and the
        loop's first call is `GetTick(-1)`, which throws `ArgumentOutOfRangeException`
  note: `[fatal]` because of WHERE these readers run, not because a percentile matters. The operator emission is called from
        `SubscriptionsContext.Reset`, on the unconditional tick path, BEFORE the ring is written — so the throw stopped the recording that would
        have made the next tick's call legal and the condition sustained itself for every tick of the run. `[silent]` is the reason it needs a
        rule: arguments are evaluated before a gated emit is entered, so the throw fires whether or not anyone wanted the record, and it surfaced
        as 508 ticks with 2 337 trace records and not one record of the expected kind, every gate true and every null check passing. Nobody saw
        an exception
  note: `TryGetRange` takes an absolute `fromInclusive`, not a width: the two shipped readers run on different sides of the ring write. `StatsEncoder` runs before
        the tick's `Record`, so its `[tick - window, ...]` ends at `tick - 1`; `ReadStats` runs after, and walks `[newest - window + 1, newest]`. Different arithmetic,
        the same `window` ticks
  invariant a window handed to `SubscriptionsTelemetry.Percentile` ends at a finished tick: the slot of the tick in progress is open and its track unfinished, so
            counting it loses the one tick each STATS emission costs (#1066)
  scope: TickTelemetryRing.cs (TryGetRange, GetTick, GetSystemMetrics, OldestAvailableTick, NewestTick), StatsEncoder.cs
         (DurabilityWaitPercentile, FillTickSamples, SystemMeans, TrackPercentile), SubscriptionsTelemetry.Percentile, TyphonRuntime.cs (ReadStats)
  verified: TickTelemetryRingTests.TryGetRange_RefusesAnEmptyRing_AndNeverYieldsATickGetTickWouldRefuse — asserts the property directly, over
            every `from` a caller could compute against a ring from empty through wrapped, including the negative one the trap produces;
            SubscriptionsOperatorTelemetryTests.EveryTickTelemetryWindowPassSurvivesAnEmptyRing — the consumer end, on a real encoder
  note: no RuleMutant. The guard was mutation-verified by hand when it landed — widening it to `newest < -99` reproduced the exact
        `ArgumentOutOfRangeException` the empty-ring test names — and a mutant of `TryGetRange` itself is caught by the exhaustive cross-check,
        which calls `GetTick` on every tick the helper returns

## Module: TICK — The world clock across sessions

A session numbers its ticks from 0 (`TickContext.TickNumber`, `DagScheduler.CurrentTickNumber`), and a persistent world stores deadlines as absolute
ticks in its components — a stamp written once per decision keeps a cluster dormant where a countdown would dirty it every tick. Stamped with the
session tick, every such deadline lies D ticks further away after a reopen of a world that ran D ticks (#1495). The world tick is the session tick plus
what earlier sessions completed.

### TICK-01: The world tick continues across a reopen; after a crash it is the clock of the last durable write `[silent]`
  invariant DatabaseEngine.WorldTickBase = the NextWorldTick the last meta flip persisted (DurabilityWatermarks.NextWorldTickKey), raised after a crash-open
            to the highest world tick the replayed WAL carries (RecoveryDriver.Result.MaxWorldTick); 0 for a database no session ever ticked. A runtime's
            scheduler is seeded with the engine's NextWorldTick when it is built, so TickContext.WorldTick = DagScheduler.CurrentWorldTick = that seed +
            TickNumber — a second runtime on one session, or one started after a host drove the fence, continues the world ticks already issued
  invariant the world clock (DatabaseEngine.WorldClock, NextWorldTick) = one past the last completed world tick, raised by DatabaseEngine.NoteTickCompleted
            at every tick end (the runtime's OnTickEndInternal with CurrentWorldTick, both fence arms; an aborted tick too, its number is spent) and by
            a host's WriteTickFence(n), each of which completes the world tick the clock stands at (#1658: the engine counts, so a host numbering
            from a persisted value cannot inflate the clock, and host fences after a runtime ran continue from where it left the clock). n itself
            must be non-negative and strictly increase within the session (gaps accepted; anything else throws); it labels the tick's WAL records
            and paces cluster repair. Never lowered
  invariant every WAL append writes the clock as it stands on its records (DurabilityLog: the TxCommit trailer after the commit stamp, every fence record's
            own trailer, bulk-load records included — WAL format 3; a segment of another format fails the open, WalSegmentHeader.ThrowIfAnotherFormat). A
            commit made during tick T carries T; a fence, appended once its tick has ended, carries T + 1. The clock is read after the claim, so it is
            not monotonic in LSN order: recovery takes the max
  invariant the CheckpointLSN flip persists max(WorldTickBase, the highest clock any append carried), sampled BEFORE the allocation frontier, and only
            when the cycle's barrier covers that frontier (CheckpointManager.WorldTickToPersist) — an append raises the max after its claim with a full
            fence, so a claim past the barrier (unpublished, or behind the CK-13 floor) persists nothing that cycle. So never a clock no durable record
            carried, and never below a crash-open's recovered clock, which lives in the WAL that open's seal recycles. The clean close persists the exact
            clock (idle ticks included); both only raise the persisted value. The runtime raises the clock from its scheduler and calls the fence through
            WriteTickFenceNoClock; a host's WriteTickFence raises it by one per fence
  invariant hence after a clean close the next session's WorldTickBase is exactly one past the last tick completed; after a crash it is the clock of the
            last durable write — the tick it was written in, which the reopened session repeats — so every deadline the crash kept is judged against the
            clock that stamped it, never late and never early. What a crash loses is ticks that wrote nothing durable, in which nothing was stamped. A
            restore resumes at the clock of the last write it restores (the image's persisted value, or its WAL's replay)
  note TickNumber keeps its meaning: per session, from 0. Engine consumers that cast it to 32 bits or treat 0 as "none" (subscriptions' claim stamps,
       telemetry) keep reading it; WorldTick is for what is persisted
  note "never lowered" has no operator path back. Since #1658 a host cannot inflate the clock through WriteTickFence (it counts fences, not n);
       a clock inflated before that stays inflated. Pre-alpha, accepted
  scope: DatabaseEngine.WorldTickBase, DatabaseEngine.NextWorldTick, DatabaseEngine.NoteTickCompleted, DatabaseEngine.WriteTickFence, DatabaseEngine.WorldClock,
         WorldClock.Raise, DurabilityLog.MaxAppendedWorldTick, DurabilityLog.Clock, RecordCodec.CommitTrailerSize, RecordCodec.FenceTrailerSize,
         CheckpointManager.WorldTickToPersist, DatabaseEngine.WriteTickFenceNoClock, WalSegmentHeader.ThrowIfAnotherFormat,
         RecoveryDriver.Result, DurabilityWatermarks.ReadNextWorldTick, DurabilityWatermarks.UpdateCheckpointLsn, DurabilityWatermarks.MarkCleanShutdown,
         CheckpointManager.NextWorldTick, DagScheduler.CurrentWorldTick, DagScheduler.WorldTickBase, TickContext.WorldTick, TyphonRuntime.OnTickEndInternal
  on_violation: silent. A deadline stored as a session tick, or a world clock that restarts, leaves every persisted timer of a reopened world D ticks in
    the future: lairs that never retire, bodies that rest for hours, a downed player who does not get up
  verified: WorldTickTests.ACleanReopenContinuesTheWorldClock (0, then 10, then 15 across three sessions),
            WorldTickTests.ASessionThatNeverTicksDoesNotMoveTheClock,
            WorldTickTests.ACrashResumesAtTheClockOfTheLastDurableWrite (checkpoint at 10, writes to 19, crash: 19, read back from the WAL),
            WorldTickTests.TheClockACrashResumesAtIsNeverAheadOfTheDataItKept (writes to 9, idle to 20, checkpoint, crash: 9),
            WorldTickTests.AFenceRecordDatesItsTickForRecovery (SingleVersion writes through fence records: one past the last fenced tick),
            WorldTickTests.ARecoveredClockSurvivesASecondCrashWithNoWriteBetween,
            WorldTickTests.AMigratingCrashOpensStagedFlipPersistsTheRecoveredClock (the staged-commit arm of the flip),
            WorldTickTests.TheCleanCloseKeepsTheClockWhenItsCheckpointCannotAdvance (CheckpointManager.GateCheckpointForTest holds the shutdown cycle back),
            WorldTickTests.TheRuntimeHandsSystemsTheWorldTick, WorldTickTests.ASecondRuntimeOnOneSessionContinuesTheWorldTicks,
            WorldTickTests.ARuntimeSystemsCommitIsDatedByItsTickContext (a crash after a runtime resumes at the highest TickContext.WorldTick a system saw),
            WorldTickTests.TheCheckpointPersistsTheSampledClockOnlyWhenItsBarrierCoversTheFrontier (the decision; the window itself cannot be parked: a
            cycle cannot finish while a commit is held between its claim and its publish), WorldTickTests.AWalSegmentOfAnotherFormatFailsTheOpen,
            FenceBlockCodecTests (the trailer round-trips),
            WorldTickRestoreTests.ARestoredDatabaseResumesAtTheClockOfTheLastWriteItRestores (red only when both the image's value and the replay are lost:
            either alone restores it). Mutation-checked by hand, each reddening its case: recovery ignoring the WAL's clock, the checkpoint persisting the
            live clock instead of the appended one, a fence record writing 0, no floor at the base, the staged arm dropping the clock, the clean close
            writing 0, the scheduler not seeded or seeded with WorldTickBase, the format guard removed

## Module: Tick Control

The tick loop's pacing and its hold (#1695). One `Typhon.TickDriver` thread runs a metronome (`DagScheduler.GetNextTick`): it advances
`_nextTickTimestamp` by one interval per tick, so a tick that starts late is followed by ticks that start early until the metronome is caught up — the
right answer to jitter, the wrong one to a long stall, a hold or a rate change. On top of it, `TyphonRuntime` holds the loop (`Pause` / `RequestPause`),
releases it (`Resume`), and runs N ticks out of a hold or before one (`Step`), on the same Dekker gate the graceful stop uses. Design:
`design/Runtime/17-tick-control.md` (private knowledge base — named, not linked).

### TC-01: A hold never splits a tick `[fatal][silent]`
  invariant the hold boundary is `_tickExecuting == 0`: the tick in flight has finished its systems, its fence, its flush, its publish and its telemetry.
            The gate is TP-01a's: ExecuteCallbacks writes `_tickExecuting = 1` with a full fence and then reads `_held`; the control side writes `_held`
            with a full fence and then reads `_tickExecuting`. A tick that sees the hold at its entry does not run; a tick the control side sees in flight
            runs to its end, and `Pause()` (off the tick) returns only after it
  invariant at the tick's end the timer thread clears `_tickExecuting` with a full fence (Interlocked, not a release store) before it reads the hold, so
            the transition to Paused is completed by the control side (it saw 0) or by the timer thread (it saw the hold) — never by neither
  invariant a held engine runs no tick: GetNextTick returns long.MaxValue (or `now` for a step), and the timer thread parks on its idle event with an
            infinite wait — every way out of it (a control action, a stop) sets the event, after a Reset → full fence → recheck of `_controlGen`. A wake
            that ends a Sleep-phase wait without abandoning it is reset the same way, so a stale one never turns the phase into a spin
  invariant Pause() returns Held only once the engine has reached Paused (or before Start, which then comes up Paused); a Step queued while it waits
            makes the engine Stepping (held throughout) and the Pause returns after the stepped ticks; a Resume preempts it (Requested). Its wait only
            observes: the transition is completed by RequestHold (its Dekker read found no tick in flight) or by the timer thread at the end of the tick
            it saw the hold in — never by the waiting Pause, which would decide from a stale read while the timer thread consumes a step without the lock
  invariant the hold is published at decision time, under `_holdLock` (HoldDecidedCallback, one volatile store: the ingress's Held flag), not at the
            asynchronous event delivery
  invariant run-state transitions and time-scale changes are delivered in the order they were decided: queued under `_holdLock`, drained outside it
            by one thread at a time (DrainEvents), never re-entrantly — so a handler may run on any control thread or on the TickDriver, and should
            hold with RequestPause. Step tasks are not queued: the deciding thread completes them right after its own delivery attempt, never inside
            another thread's drain (a handler waiting on a Step would otherwise wait on itself). The runtime's own events (the initial transition included) are
            delivered only once its Start has returned, outside its lifecycle lock; replication follows the LIVE run state at delivery
  scope: DagScheduler.ExecuteCallbacks, DagScheduler.GetNextTick, DagScheduler.RequestHold, DagScheduler.Hold, DagScheduler.OnHoldBoundary,
         DagScheduler.TryReachPausedLocked, DagScheduler.IdleWaitMs, DagScheduler.DrainEvents, DagScheduler.EnableEventDelivery, DagScheduler.StepTicks,
         HighResolutionTimerServiceBase.WakeIdle, HighResolutionTimerServiceBase.ShouldAbandonWait, TyphonRuntime.Pause, TyphonRuntime.RequestPause,
         TyphonRuntime.Start, TyphonRuntime.TellReplication
  on_violation: a hold landing between a tick's systems and its fence leaves their writes committed and unfenced — moves the spatial index has not caught
                up with, SingleVersion pages mutated and un-logged that a checkpoint then persists (AP-01's phantom); a lost transition leaves the engine
                held while RunState says Running and step tasks never complete
  verified: ShutdownDrainTests.APauseDuringATick_ReturnsOnlyOnceThatTickIsFenced [VerifiesRule] (the moved entity answers where it went);
            TyphonRuntimeTests.AHeldRuntime_RunsNoTick_AndItsTickDriverIsParked [VerifiesRule] (500 ms held: no tick, no system run, no idle re-entry);
            TyphonRuntimeTests.AStepsSteppingIsDeliveredBeforeItsPaused_EvenWhenTheTickWinsTheRace [VerifiesRule] (staged; red with the transition
            raised by its own thread), TyphonRuntimeTests.RunStateEvents_AreDeliveredInTheOrderTheyWereDecided,
            TyphonRuntimeTests.AStepWhileAPauseIsRequested_IsStepping_AndThePauseReturnsHeld, TyphonRuntimeTests.TheInitialTransition_IsDeliveredToAStartedRuntime,
            HighResolutionTimerServiceBaseTests.AStaleWake_DoesNotTurnTheSleepPhaseIntoASpin;
            DagSchedulerTests.APause_NeverReturnsHeldWhileTheLastSteppedTickRuns [VerifiesRule] (staged between the last step's consume and its tick's end;
            mutant DagSchedulerTests.AHoldLoopThatCompletesTheTransitionItself_IsDetected), DagSchedulerTests.TheHoldIsPublishedWhenItIsDecided.
            The full-fence clause has no staged test: a store-load reordering cannot be forced from a test

### TC-02: No catch-up debt crosses a hold, a step or a rate change; a stall's is capped `[silent]`
  invariant the metronome is anchored at the first tick, never at the scheduler's construction: DagScheduler's constructor leaves a rebase pending
            (`_rebasePending`), which the first GetNextTick consumes by anchoring at its own `now`. Nothing is written at Start, so the timer thread stays
            the single writer of `_nextTickTimestamp`
  invariant a resume out of a hold rebases to `now` (the first tick starts at once); a running step, a resume that was not held and a rate change
            rebase keeping the phase: max(last tick start + interval × multiplier, now) — a resume of a pause still pending (held, Running, the tick in
            flight) included: only a resume out of a REACHED hold (Paused, Stepping) rebases to now. A rebase never advances the metronome
  invariant a GetNextTick re-asked after an abandoned wait never advances twice: a paced target stays outstanding until ExecuteCallbacks consumes it,
            and a re-ask re-issues it (`_targetOutstanding`) — whatever order the control side's rebase and generation bump landed in relative to the
            ask that consumed the rebase
  invariant a stall (a tick or a pause in the timer thread longer than an interval) is repaid by at most RuntimeOptions.MaxCatchUpTicks back-to-back
            ticks: when the advanced target is more than MaxCatchUpTicks intervals behind now, the metronome keeps that much debt and drops the rest in
            whole intervals (the phase is kept), adding them to HighResolutionTimerServiceBase.MissedTicks. MaxCatchUpTicks -1 = BaseTickRate / 4;
            0 = never catch up
  scope: DagScheduler.GetNextTick, DagScheduler constructor (_rebasePending, _maxCatchUpTicks), DagScheduler.RaiseRebase, DagScheduler.Release,
         DagScheduler.StepTicks, DagScheduler.ExecuteCallbacks, RuntimeOptions.MaxCatchUpTicks, RuntimeOptions.ResolveMaxCatchUpTicks,
         HighResolutionTimerServiceBase.AddMissedTicks
  on_violation: a burst of back-to-back ticks — (Start − construction) / interval of them for a late Start (D1), one per interval a stall lasted (D2), one
                per interval held — which a client sees as the world fast-forwarding and the overload detector reads as a run of short ticks
  verified: DagSchedulerTests.AStartLongAfterConstruction_DoesNotBurstTheTicksItMissed [VerifiesRule] (red before the D1 fix: tick 2 began 0.01 ms
            after tick 1 when Start came 300 ms after construction at 100 Hz);
            DagSchedulerTests.AStallInsideATick_IsRepaidAtMostMaxCatchUpTicks_AndTheRestIsCountedMissed [VerifiesRule] (red before the D2 fix: a
            500 ms stall at 100 Hz with a cap of 5 was repaid with 50 back-to-back ticks and 0 missed);
            DagSchedulerTests.AHold_IsNotRepaidAfterTheResume [VerifiesRule] (6 ticks in the 100 ms after a 500 ms hold at 60 Hz);
            DagSchedulerTests.AReAskedGetNextTick_NeverAdvancesTwice [VerifiesRule] (red before the review-1 fix: the re-ask landed one interval late;
            mutant DagSchedulerTests.AReAskThatAdvancesAgain_IsDetected); DagSchedulerTests.AResumeOfAPendingPause_KeepsThePhase [VerifiesRule] (a
            Resume of a pause still pending keeps the phase — the engine never stopped)

### TC-03: Terminal states win `[fatal]`
  invariant no tick runs after a tick abort, a fence failure, a flush the WAL can no longer serve (#1819), a Shutdown or a FatalStop, whatever Resume or Step is called: `_held` is separate from
            `_ticksStopped`, so a resume clears only the hold. Stopped is derived from `_ticksStopped || _workerShutdown` (FatalStop sets only the
            latter) and Faulted from IsTickAborted || IsFenceFailed; neither is stored, neither is cleared, and Faulted wins over Stopped.
            A terminal flush failure latches IsFenceFailed with TickOutcomeReason.FlushFailure: one latch, so every terminal gate honours both
  invariant once terminal, Resume returns false, Step returns a faulted task, Pause returns Terminal; a Pause whose drain ends on a tick that aborted
            re-checks after the drain and returns Terminal; pending steps are cancelled by the stop (Shutdown, FatalStop, Dispose: StopWorkers) and
            faulted by a fault (the runtime's tick end, NoteFaulted)
  invariant nothing follows Faulted: TryReachPausedLocked returns early once terminal, so a stepped or pause-pending tick that aborts reports Faulted
            and no Paused after it
  invariant a throw never leaves the tick's end unreported: the flush's is caught like the fence's, so the outcome, NoteFaulted and OnTickAborted run
            whatever failed, together or alone. Not terminal when only the flush's deadline expired on a healthy WAL: the tick counts, nothing is
            published for it, and LastTickOutcome says FlushFailure
  invariant a throw in the tick's start (an OnFirstTick handler, the tick's setup) runs no system and is not terminal; a pending step never reports it as
            zero executed ticks: it faults at the boundary and the engine holds (NoteTickDropped). The tick still ends and counts (TP-01a), unless it had
            no unit of work yet: then nothing was written, and it is dropped whole
  invariant a tick number whose systems were dispatched never runs again, whatever throws after them: deferred commands that fail, or an
            OnCriticalOverload handler that throws, are reported and the tick completes; a throw that skipped the fence or the flush is a fence failure
  invariant the kind of a tick and the waiters it stamps are decided together under _holdLock when a hold or a new step is in play
            (TryEnterControlledTick), so a step never claims a tick that ran on another step's budget
  scope: DagScheduler.TryEnterControlledTick, DagScheduler.RunTickStart, TyphonRuntime.OnTickEscapedInternal, DagScheduler.RecordFlushFailure, DagScheduler.NoteTickDropped,
         TyphonRuntime.OnTickEndInternal,
         DagScheduler.RunState, DagScheduler.IsTerminalState, DagScheduler.ExecuteCallbacks, DagScheduler.Hold, DagScheduler.Release, DagScheduler.StepTicks,
         DagScheduler.NoteStopped, DagScheduler.NoteFaulted, DagScheduler.CancelStepWaiters, DagScheduler.FaultStepWaiters, TyphonRuntime.Resume,
         TyphonRuntime.Step, TyphonRuntime.FatalStop
  on_violation: a resume restarts a simulation whose systems only partly ran (08 D3), or layers ticks on a fence that did not finish — un-logged page
                mutations compounding every tick; a step completed with Executed = 0 for a tick whose edits committed makes a host apply them twice
  verified: TickEndFailureTests.AStepWhoseFlushFails_Faults_AndTheRuntimeIsTerminal [VerifiesRule];
            TickEndFailureTests.AnAbortWhoseFlushAlsoFails_StillFaultsTheStep_AndNamesTheSystem [VerifiesRule];
            TickEndFailureTests.AFlushThatTimesOut_CountsTheTick_AndIsNotTerminal; TickEndFailureTests.AThrowingOnFirstTick_FaultsTheStep_AndTheRuntimeHolds;
            TickEndFailureTests.ATickDroppedBeforeItsUnitOfWork_DoesNotCount_AndResumeReportsTheNextTick [VerifiesRule];
            TickEndFailureTests.AStepLandingAtATicksEntry_DoesNotClaimThatTick; TickEndFailureTests.AThrowingOverloadHandler_DoesNotCostTheTick;
            StrictTickAbortRuntimeTests.AfterAnAbort_ResumeIsRefused_StepFaults_AndNoTickRunsAgain [VerifiesRule];
            TyphonRuntimeTests.FatalStop_WhilePaused_IsTerminal_AndCancelsAPendingStep [VerifiesRule];
            StrictTickAbortRuntimeTests.AStepThatAborts_EndsTheEventStreamAtFaulted [VerifiesRule] (red without the terminal check)

### TC-04: DeltaTime is the fixed simulation step on every executed tick, never a measurement `[silent]`
  invariant TickContext.DeltaTime = 1 / BaseTickRate on every tick that runs — tick 0, a stepped tick, a tick after a hold included — whatever the time
            scale and the overload multiplier; 0 outside a tick (OnShutdown, the scheduler's no-runtime fallback context). The wall elapsed time is
            TickContext.WallDeltaTime (start-to-start, the held span included, 0 on tick 0), and TickContext.HeldBefore marks the first tick after a hold
  invariant the time scale and the overload response stretch the WALL interval only: wall interval = base × multiplier / scale (unpaced: 0, back-to-back).
            The accepted range is symmetric, [1 / MaxTimeScale, MaxTimeScale] or +∞: below it the interval grows without bound (at ~1e-14 it
            overflowed and ticks ran back to back); SetTimeScale clamps the interval too
            One rule for both (03 R7 TiDi, DEC-3): the simulation runs behind the wall clock under sustained overload, by design
  invariant the overload detector measures each tick's duration against the base budget × multiplier, never the scaled interval: fast forward and unpaced
            never escalate the overload response by themselves
  invariant AmortizedDeltaTime keeps DSEL-03's form (DeltaTime × EffectiveRateDivisor × amortize) and is now exact; ctx.Realms.DeltaTime(realm) follows it
            (RLM-05 in spatial.md)
  scope: TyphonRuntime.OnTickStartInternal, TyphonRuntime.AmortizedDeltaTimeFor, TyphonRuntime.ExecuteChunkedCallback, TyphonRuntime.ExecuteChunkWithAccessor,
         TyphonRuntime.ExecuteChunkWithTransaction, TyphonRuntime.OnSystemStartInternal, TyphonRuntime.TimeScale, TyphonRuntime.WallPeriodUs,
         TickContext.DeltaTime, TickContext.WallDeltaTime, TickContext.HeldBefore, DagScheduler.SetTimeScale, DagScheduler.GetNextTick,
         DagScheduler.ComputeAndRecordTelemetry, RuntimeOptions.MaxTimeScale
  on_violation: a measured dt across a 30 s hold integrates 30 s in one step; slow motion does nothing to dt-based logic while tick-count logic slows;
                fast forward multiplies per-tick displacement, saturating the replication velocity codec (sized per tick) and tripping the teleport test
  verified: DeltaTimeTests.DeltaTime_IsTheFixedStep_OnEveryTick_IncludingTheFirst [VerifiesRule], DeltaTimeTests.SlowMotion_StretchesTheWallInterval_NotTheStep
            [VerifiesRule] (20.000 ms mean at scale 0.5, 100 Hz), DeltaTimeTests.FastForward_CompressesTheWallInterval_AndUnpacedRunsBackToBack [VerifiesRule]
            (25.000 ms at scale 4, 10 Hz; unpaced 0.15-0.19 ms; level Normal), DispatchSelectionTests.TickDivisor_DeltaTimeIsTheFixedStep [VerifiesRule];
            OverloadThrottleTests.FastForwardBeyondWhatTheCpuSustains_NeverEscalates_AndReportsTheAchievedScale (achieved 4.8 of 8 requested, Normal)

### TC-05: A control call made in-tick never blocks `[fatal]`
  invariant Pause called on the timer thread or inside the DAG (`IsOnTimerThread || DagThread.InDag` — a system body, OnFirstTick, OnTickAborted, an in-tick
            item, an OnRunStateChanged handler raised on the timer thread) requests the hold and returns Requested (Terminal when the runtime is already
            faulted, as in OnTickAborted) without waiting: the tick it would wait for is its own. The same from an off-tick command handler
            (`OffTickHandlerScope.Active`, set by the receive thread around the handler): a drain there would stall that connection's ingress for a tick.
            RequestPause, Resume and Step never block anywhere.
            OnRunStateChanged handlers and step completions run after `_holdLock` is released (task continuations asynchronously), never under it
  scope: DagScheduler.Hold, DagScheduler.IsInTick, DagScheduler.DrainEvents, DagScheduler.StepWaiter, OffTickHandlerScope.Active, TyphonRuntime.Pause,
         TyphonRuntime.RequestPause, TyphonRuntime.Resume, TyphonRuntime.Step
  on_violation: a self-deadlock — the tick waits for the pause, the pause waits for the tick — that stalls the runtime for the pause's timeout or forever
  verified: StrictTickAbortRuntimeTests.APauseFromInsideATick_NeverBlocks_AndTheNextTickDoesNotStart [VerifiesRule] (system body at 1 and 2 workers, in-tick
            item); StrictTickAbortRuntimeTests.APauseFromOnTickAborted_ReturnsAtOnce [VerifiesRule];
            TyphonRuntimeTests.APauseFromAnOffTickHandler_NeverBlocks [VerifiesRule] (red without the OffTickHandlerScope check)

### TC-06: A lease releases only the hold its remote source created `[fatal]`
  invariant a hold made over the live-attach channel (ADR-078) is leased: the exporter records the runtime's hold generation when its controller
            pauses or steps, and when that controller has been silent for the lease (no LeasePing, hello or command for
            ProfilerLaunchConfig.ControlLeaseMs, default 10 s, at least MinControlLeaseMs; a connection close restarts the window, a valid hello on a
            new connection reclaims it), it calls TyphonRuntime.ReleaseRemoteLease with that generation
  invariant the release resumes only when, under _holdLock, the hold in place is owned by ControlSource.Remote AND the hold generation still equals the
            recorded one. The hold generation is bumped by every action that creates, steps or ends a hold (Pause/RequestHold, Step, Resume/Release,
            StartPaused), never by a time-scale change. An application Pause or Step makes the hold Application-owned; no Remote action converts an
            Application-owned hold, or a pending application step-hold, into a Remote one. The StartPaused hold is Application-owned whatever came
            before Start (a remote pause before Start included).
  invariant every generation the lease records is the hold generation the remote's command captured with itself under `_holdLock` (RequestPause and
            Step with `out generation`), never a generation read after the call; a remote scale change records nothing. A remote Step made while
            Running holds nothing until its last paced tick: a lease expiring before then cancels that pending Remote step-hold (the engine keeps
            running). A release that fails while the recorded generation is still TyphonRuntime.HoldGeneration is retried at the next lease check,
            and the lease lets go once the hold generation has moved on. The transition a release makes is raised with ControlSource.Lease and
            logged at Warning
  scope: TyphonRuntime.ReleaseRemoteLease, TyphonRuntime.HoldGeneration, DagScheduler._holdGen, DagScheduler.ReleaseIfHoldUnchanged, DagScheduler.Release,
         TcpExporter.ExecuteFrame, TcpExporter.Execute, TcpExporter.OnLeaseTimer, TcpExporter.OnControlConnectionEnded, ProfilerLaunchConfig.ControlLeaseMs
  on_violation: a Workbench that dies or reconnects resumes a world the application deliberately held (a game paused for its players, a test driving
                StartPaused + Step), or a lease that never expires leaves the engine held forever by a closed tab
  verified: TcpExporterControlTests.ARemoteHold_IsReleasedByTheLease_WhenTheWorkbenchDies [VerifiesRule] (resumed within lease ± 1 s of the kill);
            TcpExporterControlTests.ALeaseThatExpiresDuringARunningRemoteStep_NeverLeavesTheEngineHeld [VerifiesRule] (red with the retry removed);
            TcpExporterControlTests.AnApplicationPause_IsNeverReleasedByALease [VerifiesRule] (an application hold, and one taken over from a remote,
            survive three leases);
            TcpExporterControlTests.ARemotePause_ThenAnApplicationScaleChange_IsStillReleasedByTheLease [VerifiesRule];
            TcpExporterControlTests.AnApplicationPause_ThenARemotePause_IsNeverReleasedByTheLease [VerifiesRule] (still held after three leases);
            TyphonRuntimeTests.TheStartPausedHold_IsApplicationOwned_EvenAfterARemotePauseBeforeStart [VerifiesRule]

### TC-07: A hold holds nothing `[fatal][silent]`
  invariant a held engine holds no epoch scope, no unit of work and no transaction: the hold is a flag on the gate, entered between ticks, after the
            tick's UoW was flushed and disposed. DatabaseEngine.RuntimeTicking stays true while held — TickWriteGuard stays armed, public WriteTickFence
            keeps throwing, UnnoteTicking is never called by a hold — so EW-02 is unchanged: held edits go through WriteInTick / InTick
  scope: DagScheduler.RequestHold, DagScheduler.Hold, TyphonRuntime.Pause, DatabaseEngine.RuntimeTicking
  on_violation: a pinned epoch blocks every deferred reclamation for the length of the hold; an open transaction or UoW blocks the transaction chain's
                cutoff (TXC-01) and the checkpoint; a guard disarmed by a hold lets an off-tick SV write land unfenced before a Shutdown that runs no
                final fence (AP-01)
  verified: TyphonRuntimeTests.AHold_HoldsNoEpochNoUnitOfWorkAndNoTransaction [VerifiesRule] (min active epoch = global epoch, no UoW, no transaction,
            RuntimeTicking true and public WriteTickFence refused, sampled over 500 ms; mutant
            TyphonRuntimeTests.AHoldThatDisarmsTheOffTickGuard_IsDetected)

## Module: Deferred Entity Commands

`ctx.Commands` lets a system inside a parallel chunk queue a spawn or a destroy and get the entity's final id back
immediately (#1099). The id comes from a per-chunk key block, which is the whole reason the push path needs no atomic
per command — and the reason the disjointness question below has a wrong answer that looks right.

### EC-01: A key block is owned by a (archetype, ChunkIndex) pair, and that pair is NOT exclusive `[fatal][silent]`
  invariant ∀ reserved runs r1, r2 issued by EntityKeyBlocks: r1 ∩ r2 = ∅
  invariant the scheduler guarantees disjoint WORKER SLOTS, not disjoint ChunkIndex values:
            ∃ sys_a, sys_b with no derived dependency, both dispatched with ChunkCount == 1,
            both therefore reporting ChunkIndex == 0, running concurrently
  invariant ⟹ the cursor for (archetype, ChunkIndex) may be read-modify-written by more than one
            thread at a time, and must be updated atomically
  scope: EntityKeyBlocks.Reserve, EntityKeyBlocks.TryEnsureGeneration, TickContext.Commands
  rationale: striding key blocks by ChunkIndex rather than by worker slot is what makes an issued id
    independent of which worker picked the chunk up, and therefore reproducible at a different worker
    count. That is correct and worth keeping. What it does NOT buy is exclusivity: slot disjointness is
    a scheduler guarantee, chunk-index disjointness is not, and `ctx.Commands` requires no resource
    declaration, so two systems can hold the same chunk index in the same tick with no edge between
    them. A CallbackSystem is one chunk, so two of them is the easiest case, not an exotic one.
  enforced_by:
    - the (generation, used) pair is one packed long, updated by Interlocked.CompareExchange, so a
      losing producer retries and re-reads rather than overwriting
    - a generation's base is published once under a CAS gate and read with Volatile.Read, so the base
      a retry reads is the one the winner wrote
  on_violation: two producers are handed the SAME key. Two identical EntityIds reach
    SpawnBatchAllocateRaw, which inserts two rows into the EntityMap under one key — silently, with no
    throw and no counter, and every later lookup of that key resolves to whichever row it finds first.
  verified: EntityCommandReviewFixTests.TwoProducersOnOneChunkIndexNeverShareAKey — two writers on one
            chunk index and two worker slots, released by a barrier and repeated, asserting the issued
            key sets are disjoint; EntityCommandReviewFixTests.EveryReservedRunIsDisjoint — the same
            property over randomised (chunk, count) sequences, which also covers the block-boundary case
            where a run takes a fresh generation and must not reissue the tail it left
  note: the reproducibility guarantee is therefore scoped, and the scope is the rule rather than a
        caveat: an id sequence reproduces across worker counts while ONE system owns an archetype's
        spawning in a tick. Two concurrent systems spawning into one archetype have a timing-dependent
        order, and no cursor discipline fixes that — only keying the block by system index as well would,
        which nothing needs yet.

### EC-02: The declared per-tick command budget is the real bound on one producer `[silent]`
  invariant EntityKeyBlocks.MaxKeysPerProducerPerTick >= RuntimeOptions.EntityCommandsPerTick
  scope: EntityKeyBlocks.DeriveBlockSize, EntityKeyBlocks constructor (_maxGenerations)
  rationale: a block is the budget divided by the stride, and a producer that exhausts one takes
    another generation. If the generation ceiling is a constant rather than derived from the budget,
    the two numbers disagree and the smaller one wins without saying so.
  on_violation: a producer is refused inside its declared budget and the caller gets EntityId.Null for
    entities it had every reason to expect. Measured before the fix: a block capped at 1 024 / stride
    with an 8-generation ceiling let ONE chunk queue 1 024 entities per tick whatever the budget said,
    so a 3 000-entity burst from a serial system silently lost 1 976 of them — found by counting rows in
    the entity map, not by any counter, because the per-tick counters had been cleared by then.
  verified: EntityCommandWriteSideTests.OneProducerCanQueueTheWholeDeclaredBudget — asserted from ONE
            chunk deliberately, because spread over eight the old arithmetic would have passed

