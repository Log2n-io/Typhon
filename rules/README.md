# Typhon Correctness Rules

| Field | Value |
|-------|-------|
| Status | Living |
| Last Updated | 2026-04-25 |

> **Purpose:** A curated database of invariants that define correctness in Typhon.
> These rules are the **source of truth** — not the code, not the reference docs.
> Code and tests must conform to these rules. When rules change, code and tests follow.

> **Where this lives, and why.** `rules/` sits in the Typhon repository, beside the code it constrains, because
> it is checked *against* that code: ~185 `scope:` lines name C# symbols, 70 `[VerifiesRule]` attributes name
> rule ids, and 75 source files cite rule ids in comments. Every one of those is verified by CI here
> (`scripts/check-rule-scopes.py`, `scripts/audit-rule-coverage.py`, `scripts/check-doc-links.py`).
>
> The rest of the knowledge base — `design/`, `adr/`, `overview/`, `research/` — is a **separate private
> repository**. Rules occasionally name a document there for rationale; those references are written as plain
> paths rather than links, because a hyperlink most readers cannot follow is worse than a name they can ask for.

## What This Is

Each rule file covers one **domain** (a bounded area of the engine with cohesive correctness concerns). A domain contains **modules** (the finest-grained unit of atomic behavior). Each module has **rules**: invariants expressed in pseudo-code that must hold for the system to be correct.

### Hierarchy

```
Domain (file)           e.g., durability.md
  └─ Module             e.g., CheckpointManager
       └─ Rule          e.g., CP-01: LSN ordering
```

## Pseudo-Code Conventions

Rules use a minimal pseudo-code designed for token efficiency and precision.

### Keywords

| Keyword | Meaning |
|---------|---------|
| `invariant` | A predicate that must hold at all times (or at all observable points) |
| `pre` | Precondition — must hold before an operation |
| `post` | Postcondition — must hold after an operation |
| `on_violation` | What goes wrong if this rule is broken |
| `scope` | Source files / types that enforce or depend on this rule |
| `never` | An operation or state that must not occur |
| `requires` | A dependency — this rule assumes another rule holds |

### Notation

```
∀x ∈ Set: P(x)          — for all x in Set, P(x) holds
∃x ∈ Set: P(x)          — there exists x in Set where P(x)
A → B                    — A implies B (if A then B)
A ↔ B                    — A if and only if B
¬P                       — not P
A ∧ B                    — A and B
A ∨ B                    — A or B
x.field                  — field access
f(x)                     — function call
x ≤ y                    — less than or equal (also: ≥, <, >, ==, ≠)
[step1] → [step2]        — step1 must happen before step2 (temporal ordering)
```

### Entry Format

```
### XX-NN: Short title
  invariant <predicate>
  scope: File1.cs, File2.cs
  on_violation: <what breaks and how>
  requires: YY-MM (optional: dependency on another rule)
```

### Severity Markers (optional)

Rules may carry a severity tag after the ID:

| Tag | Meaning |
|-----|---------|
| `[fatal]` | Violation causes unrecoverable data loss or corruption |
| `[silent]` | Violation is not immediately detectable — corruption surfaces later |
| `[perf]` | Violation degrades performance but not correctness |
| `[correctness]` | Violation produces wrong results, but detectably (throws, fails a check) |
| `[design]` | Records a deliberate design constraint rather than a failure mode |
| `[strict-mode]` `[opt-in]` | Enforced only when a runtime check gate is enabled (see `CheckConfig`) |
| `[UNBUILT]` | The invariant describes intended behaviour that is **not implemented**. Kept so the ID is not mistaken for an accidentally deleted rule; must state what is missing and where |
| `[RETIRED]` | **Do not use.** Retired rules are DELETED outright — this project does not accumulate struck-through history |

**Rule IDs must be unique across the entire database, not just within a file.** Two modules previously defined
`SQ-01..SQ-05` and `PS-01` with different meanings, which any tool indexing by ID silently conflates. Renamed
2026-07-28: the durability Seqlock module is now `SL-`, and runtime Phase Semantics is now `PH-`.

### Entry keywords

Beyond `invariant` / `never` / `scope` / `on_violation`, the corpus uses: `pre`, `post`, `requires`, `enforce`,
`enforced_by`, `rationale`, `note`, `verified`, `spec`, `impl`, `release_behavior`, `semantic_meaning`.

`requires:` means **"this rule depends on another rule holding"** — not "what the author must do". (Both senses were in
use; the first is now the only correct one.)

`scope:` must name **every** site that has to obey the rule, including the callers — not just the primitive that
implements it. Scoping to the primitive is what lets a scope-driven review walk past a defect in a caller. Symbols
named here must exist: run `python3 scripts/check-rule-scopes.py` (nine dead symbols were found in the 2026-07-28 pass).

`verified:` may name a test only if that test **actually asserts the invariant**. A tag on a test that exercises the
area but never checks the property is a false assurance and scores as coverage in the gate.

## How Rules Are Maintained

1. **AI-primary:** Claude maintains rules as part of the development workflow
2. **On code changes:** Claude cross-references affected modules against the rule database
3. **On rule changes:** Claude identifies affected tests and code that must be updated
4. **Validation:** Periodic `/validate-rules` audit (future skill) to check rule-code alignment

## File Organization

Each file covers one domain. Rules are grouped by module within the domain.

| File | Domain | Modules |
|------|--------|---------|
| [durability.md](durability.md) | WAL, Checkpoint, Recovery, revision-chain mutation | WAL Pipeline, Checkpoint, Rebuild/Suspect-Mode, Seqlock, UoW Registry, Page Safety, OPEN (no open creates a database over what remains of another — `OPEN-01`; OpenExisting creates nothing — `OPEN-02`; an unexpected database is refused untouched — `OPEN-03`; one whose creation did not finish is refused — `OPEN-04`; no engine opens without `db.lock` — `OPEN-05`), CHAIN (a transaction voids its own entry, found by identity under the chain's lock — `CHAIN-01`; a cache entry claims a revision only once it exists — `CHAIN-02`), BKP (online backup capture: every data-file write is tracked and gated — `BKP-01`; a point is the data file at its freeze — `BKP-02`; copy-before-write — `BKP-03`; the WAL tail holds every record the image can reflect — `BKP-04`; a restored bundle opens to exactly its point — `BKP-05`; an incremental only on a trusted map and an unbroken chain — `BKP-06`; a failed point forgets no page — `BKP-07`; a published pack is never modified and its id names one point — `BKP-08`; offline writers delete backup-state — `BKP-09`; no WAL segment leaves un-archived but by the backlog release, and every loss is a visible gap — `BKP-10`; a restore to an LSN or a time is the committed prefix at its cut, on one timeline, from one history — `BKP-11`; the engine never waits on a backup past its budget — `BKP-12`; compaction preserves its point exactly and is visible only verified — `BKP-13`; retention deletes only what no kept point needs, newest first — `BKP-14`; backup health never reports better than the store and the schedule are — `BKP-15`; the ops loop never endangers the engine and writes only to its store — `BKP-16`) |
| [runtime-scheduling.md](runtime-scheduling.md) | DagScheduler, RuntimeSchedule, Auto-DAG (RFC 07) | Phase Resolution, Access Conflict Detection, Edge Derivation, Debug-Runtime Write Validation, API Contract Stability |
| [spatial.md](spatial.md) | Spatial R-Tree, Queries, Triggers, Interest, Spatial Tiers | R-Tree Structure, Queries, Fat AABB Updates, Trigger Volumes, Interest Management, Cluster Spatial AABBs, ClusterCellMap, TierClusterIndex, Migration Dirty Bits, Dormancy, Checkerboard Partition, SetCellTier Validation |
| [ecs.md](ecs.md) | Component schema identity, component-type identity, tick-fence dirty bitmaps | SCHEMA (a persisted component's StorageMode does not change; ComponentTypeId is a process-global in-memory handle; an exact-schema open — a drill, a restore's settle — opens only with the build that wrote the database — `SCHEMA-14`), CLUSTERWALK (a transaction's walk never yields its own destroy — `CLUSTERWALK-04`; a snapshot walk yields each entity once across fences — `WALK-01`), CLUSTERVIS, DIRTY (a spawn sets no dirty bit — `DIRTY-01`), STAGE (a cluster-backed non-Versioned spawn allocates no content chunk — `STAGE-01`), REAP (every deferred-cleanup queue has a production drain — `REAP-01`; an entity's Versioned storage is freed exactly once — `REAP-02`), VIEWLIFE (a retained view query holds no transaction between operations — `VIEW-01`) |
| [data-engine.md](data-engine.md) | MVCC visibility (family 1: revision elements) | VIS (a flagged effect is decided by its owner's card — `VIS-01`; staged before the commit point — `VIS-02`; reserve, register, stamp in that order — `VIS-03`; stamped before deregistered — `VIS-04`; newest = highest stamp — `VIS-05`; reclaimed by stamp — `VIS-06`; no staged revision survives an open — `VIS-07`), built by plan 06 Phase 3 |
| [indexing.md](indexing.md) | Secondary-index ownership and scope, ordered index reads | Index Ownership & Scope (`IX-01..05`), Ordered Index Reads (`IXS-01..03`) |
| [concurrency.md](concurrency.md) | UoW cancellation, structural holdoff, thread identity, lock-wait budgets, the transaction chain's cutoff, MVCC snapshot retention, epoch pinning | Cooperative Cancellation ⊗ Structural Holdoff (`CX-01..04` — a coupled pair, see the module note), Thread Identity (`CX-05`), Lock waits (a wait's budget starts with the wait — `CX-06`), Transaction chain (a cutoff never passes a snapshot that exists or is being created — `TXC-01`; a chain holding a transaction has a tail — `TXC-02`), Snapshot Retention (`SNAP-01..02`), Epoch Pinning ⊗ Page Eviction (`EP-01`), SIGNAL (a permit is produced only when there is a consumer for it — `SIGNAL-01`) |
| [execution.md](execution.md) | Transaction lifecycle | TX (Commit and Rollback end the transaction, an empty one included — `TX-01`) |
| [subscriptions.md](subscriptions.md) | Engine-owned replication | Projection (component values are read only through the archetype's cluster layout — `SUB-01`), Replication State Sizing (cost follows the watched set, never the archetype — `SUB-13`; no managed allocation in the steady state — `SUB-07`), Per-Entity State Lifetime (state follows its entity and never survives slot reuse — `SUB-09`, `[UNBUILT]`), Session Ownership (session state has one writer, the tick; transport threads touch rings, leases and counters — `SUB-05`), Ingress (the inbound ring publishes with release/acquire — `SUB-04`; a command is drained once, visible for exactly its tick, in per-session order — `SUB-08`) |

## Roadmap

Domains to add, in priority order (highest-risk invariants first):

- [ ] **`concurrency.md`** *(partial)* — AccessControl state machine, lock ordering, deadlock prevention. The epoch/eviction interaction has its first invariant (`EP-01`, from #838, which cost a P0 self-deadlock to establish); the rest of the epoch protocol is still unwritten. Remains high priority: it spans multiple subsystems and violations cause use-after-free.
- [ ] **`data-engine.md`** *(started: MVCC visibility, family 1 — `VIS-01..07`)* — the other stamp families (plan 06 Phase 5), revision chain integrity, B+Tree structural invariants, schema versioning field-ID stability. High priority: visibility bugs cause silent incorrect query results.
- [ ] **`storage.md`** — Page state machine (partially covered in durability via seqlock/eviction), segment allocation, bitmap consistency. Medium priority: most rules are local to PagedMMF.
- [ ] **`execution.md`** *(partial)* — the transaction lifecycle has its first invariant (`TX-01`, #1056). Still to write: commit path ordering, transaction pool, DurabilityMode contracts, holdoff/yield-point placement. Medium priority: partly covered in durability already.
- [ ] **`resources.md`** — Exhaustion policy contracts, budget hierarchy, back-pressure thresholds. Lower priority: violations cause degradation, not corruption.
