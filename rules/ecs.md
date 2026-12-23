# ECS Rules

| Field | Value |
|-------|-------|
| Status | Living |
| Last Updated | 2026-11-02 |
| Domain | Component schema identity, archetype registry, component-type identity, tick-fence dirty bitmaps, spawn payload staging, entity handles, view lifetime, indexed queries between a write and its fence |

> Type-location: `Ecs/internals/ArchetypeRegistry.cs`, `Ecs/internals/ArchetypeMetadata.cs` (+ `ArchetypeEngineState`), `Ecs/public/DatabaseEngine.cs`
> (`RegisterComponentFromAccessor`, the reopen schema-load path), `Schema.Definition/Attributes.cs` (`[Component]`).

---

## Module: SCHEMA — Component schema identity

A component's durable identity is `(schema name, revision)` — persisted in `ComponentR1` and re-matched by name on reopen. `StorageMode`
(Versioned / SingleVersion / Transient) is part of the schema for that identity, not a per-engine or per-registration choice: it decides the physical storage
discipline (MVCC revision chains vs in-place SV vs heap-backed Transient), so reinterpreting persisted bytes under a different mode is silent corruption.

### SCHEMA-01: A persisted component's StorageMode does not change, as no migration converts it `[fatal][silent]`
  invariant ∀ component a database holds: it opens only under the StorageMode it is stored in, whatever the revision — the value declared on `[Component]`
            is the sole source of truth; there is NO per-registration override
  never two registrations (in one process or across a reopen) resolve the same (name, rev) to different StorageModes
  requires to change how a component is stored, the author declares it under another name, or recreates the database: no migration moves data between modes
  note this is a missing feature, not a principle: #546 adds the migration on a revision bump, and then narrows this rule to the transitions it leaves out
  enforce (registration) StorageMode comes only from the `[Component]` attribute — `RegisterComponentFromAccessor` has no `storageModeOverride`; the definition's
          mode is never mutated post-build (DatabaseEngine.cs)
  enforce (reopen) if a persisted component is re-declared with a different StorageMode, registration throws, at any revision and whether or not a field
          changed too (`DatabaseEngine.ThrowIfEvolutionRefused`), before anything is written; `DatabaseSchema.ValidateEvolution` runs the same check
  scope: DatabaseEngine.ThrowIfEvolutionRefused, DatabaseSchema.ValidateEvolution
  on_violation: persisted data is read under the wrong storage discipline (e.g. Versioned revision-chain heads parsed as SingleVersion in-place) → silent wrong
                data. Cross-engine, a peer's divergent mode also stomped the shared cluster layout keyed off StorageMode (the #530/#514 flaky-fixture bug).
  rationale: until #1820's review only a same-revision change was refused, and its error told the author to increase the revision. That opened, with no field
             changed, on the persisted mode at the DECLARED mode's stride, 8 bytes apart: every value past the first was read and written at the wrong offset.
             And the old `storageModeOverride` (test-only) let one process hold two contradictory definitions of the same (name, rev); removing it
             makes the invariant hold by construction and lets cluster-eligibility/layout (derived from StorageMode) stay safely on the
             process-shared `ArchetypeMetadata`.
  verified: StorageModeRevisionLockTests [VerifiesRule], DatabaseSchemaReadOnlyTests.WhatAnOpenRefuses_ValidateEvolutionReports [VerifiesRule]

### SCHEMA-02: ComponentTypeId is a process-global in-memory handle `[fatal]`
  invariant a component type's dense ComponentTypeId is assigned once per process (first `Register<T>()` / DeclareComponent), stable for the type's lifetime,
            deduped by schema name within its load context (V1/V2 of a name share one id); it is NEVER persisted — durability addresses `(routingId, slot)` (see durability LOG-06)
  never a per-engine or per-DB ComponentTypeId — the static `Comp<T>` handle captures the id once and every engine resolves the same slot from it
  scope: ArchetypeRegistry.DeclareComponent (ComponentTypeIds / ComponentTypeById / ComponentTypeIdsBySchemaName / NextComponentTypeId), Comp<T>
  on_violation: static handles disagree with an engine's slot map → wrong-component reads/writes

### SCHEMA-03: An archetype catalog id and a routing id are never interchangeable `[fatal][silent]`
  invariant an archetype has TWO ids that are both `ushort` and usually differ: the per-PROCESS **catalog id** (`ArchetypeMetadata.ArchetypeId`, assigned in
            registration order by `GetOrAssignCatalogId`, capped at 4095, NEVER persisted) and the per-DATABASE **routing id** (`ArchetypeR1.RoutingId`,
            persisted, re-matched by name on reopen, embedded in the low 16 bits of every `EntityId`)
  never a catalog id is compared to, joined against, or substituted for a routing id — in either direction
  never `entityId.ArchetypeId == someEvent.ArchetypeId` (the left side is a routing id; the right side, in every profiler event, is a catalog id)
  enforce (engine) cross the boundary only through `DatabaseEngine.RoutingIdOf(meta)` / `RoutingIdForCatalog(catalogId)`; `NoRoutingId` (0xFFFF) means "this DB
          has no such archetype" and must be handled, not treated as an id
  enforce (trace) a `.typhon-trace` records BOTH: events carry the catalog id, and the v12 archetype table carries the matching routing id
          (`ArchetypeRecord.RoutingId`). Consumers resolve through `TraceArchetypeIdentity`, which is also the one place that honours
          `TraceHeaderFlags.MultipleEnginesObserved` — under which the routing ids are absent, not merely suspect (#614 D-3/D-9)
  on_violation: a plausible but WRONG archetype for every archetype whose registration order differs from its persisted routing order. **It cannot be caught by
                a fixture**: in a freshly-created database the two orders coincide, so the mistake passes every test written against one and fails only on a
                database that gained archetypes over time — i.e. on real user data.
  rationale: two dense small-integer id spaces over the same domain, with no type distinction, is a trap that reads as correct at the call site. The design that
             surfaced it is claude/design/Apps/Workbench/10-database-and-profiles.md §5.3.
  verified: RoutingIdTests, TraceV12SelfDescribingTests, CaptureIdentityFromLiveEngineTests [VerifiesRule]

### SCHEMA-04: A rename is journalled at the instant it is carried forward, or the mapping is lost forever `[silent]`
  invariant whenever a `PreviousName` match causes a persisted row to be re-keyed to a new name, a `SchemaHistoryR1` row with
            `Kind = SchemaChangeKind.Rename` is written recording `(PreviousName → ComponentName, Target, FromRevision → ToRevision)`
  never a re-key without a journal entry — that carry-forward is the ONLY moment at which both names are simultaneously known
  scope: DatabaseEngine.RecordSchemaRename; the carry-forward blocks in DatabaseEngine.RegisterComponentFromAccessor and DatabaseEngine.PersistNewArchetypes
  enforce exactly one row per hop: both call sites are reached only while the persisted row is still keyed by the old name, so a reopen after carry-forward
          cannot re-journal. Repeated renames therefore leave a chain, walkable forward oldest-first, not a single hop.
  enforce a rename that coincides with a field change writes TWO rows — the schema-change row and the rename row — so neither `Kind` is ambiguous and the
          field counters stay attached to the change that moved fields
  requires SCHEMA-05 (the system-schema gate), since the journal fields live in a system component
  on_violation: the mapping is **unrecoverable**. `[Component(PreviousName=…)]` / `[Archetype(PreviousName=…)]` are explicitly intended to be deleted from
                source once the row has been re-keyed (`DatabaseEngine.cs`, the carry-forward comments). After that the old name exists in no source file and
                in no database row, while profiling captures months older still refer to it — so every name-based bridge fails to match with no way to tell a
                rename from a deletion.
  rationale: robustness that cannot be retrofitted — the evidence is destroyed by the passage of a release, not by a bug. See
             claude/design/Apps/Workbench/10-database-and-profiles.md D-4 / §5.6.
  verified: SchemaRenameHistoryTests [VerifiesRule]

### SCHEMA-05: A system component's layout is gated by `BK_SystemSchemaRevision` `[fatal][silent]`
  invariant a database whose recorded `BK_SystemSchemaRevision` differs from `DatabaseEngine.CurrentSystemSchemaRevision` is REFUSED at open, in both
            directions (older data, and data written by a newer build)
  never a system component (`ComponentR1`, `SchemaHistoryR1`, `ArchetypeR1`, `AssemblyR1`) changes layout without bumping the constant
  scope: DatabaseEngine.CurrentSystemSchemaRevision, DatabaseEngine.LoadSystemSchemaR1, DatabaseEngine.CreateSystemSchemaR1
  requires the check runs BEFORE the system tables are constructed — everything after rebuilds them from the CLR types at the current layout
  on_violation: system components do not go through schema evolution. `LoadSystemSchemaR1` rebuilds their tables directly from the CLR types, bypassing the
                `SchemaDiff` / `FieldIdResolver` / migration machinery that user components get on registration, and their chunk stride is fixed when the
                table is created. A layout change therefore reinterprets existing rows under a new stride **with no error at all** — including in an
                otherwise-empty table, since the stride alone is enough to corrupt the read.
  rationale: the audit trail is what the Workbench consults to explain schema drift; a silently misread audit trail is worse than none. Bumping the constant
             requires no migration code, only that every existing database be recreated — the accepted pre-alpha trade (#615).
  verified: SystemSchemaRevisionGateTests [VerifiesRule]

### SCHEMA-06: A component's storage stride is the CLR size of its struct `[fatal][silent]`
  invariant ∀ component C backed by CLR struct T: `C.ComponentStorageSize == sizeof(T)`
  never a column is strided by the extent of C's fields (`lastField.Offset + lastField.Size`) when `sizeof(T)` is larger
  scope: DBComponentDefinition.Build, DBComponentDefinition.ComponentStorageSize, ArchetypeClusterInfo.ComponentSize, ClusterRef.CheckStride
  never the two accessor families disagree on the stride: `EntityRef` multiplies `ComponentSize(slot)` explicitly, while `ClusterRef` takes
        `ComponentOffset(slot)` as a base and lets `Span<T>` / `Unsafe.Add<T>` supply `sizeof(T)` implicitly. That asymmetry is exactly why the invariant is
        stated on the LAYOUT rather than on either call site — it is the only place the two can be made to agree
  on_violation: every accessor that hands out a `Span<T>` or a `ref T` steps by `sizeof(T)`, because that is what those types mean. A column strided by
                anything else mis-addresses slot i, so reads alias the wrong slot and run off the end of the column into the next component's, and a
                whole-struct write stamps the neighbouring slot's leading bytes. Nothing detects it: the bytes are structurally valid, the CRC covers what
                was written, and the flat per-entity view keeps reading correctly for interior slots — so the two views of the same memory disagree with no
                error anywhere (#816, found via #815).
  rationale: the two quantities differ exactly by the trailing padding the compiler adds to keep T's alignment inside an array, which the schema cannot see —
             `struct { long A; int B; }` has a field extent of 12 and a CLR size of 16. 14 components in this repository were in that state, including the
             engine's own `ArchetypeR1` and `SchemaHistoryR1`. Taking the CLR size costs those padding bytes per entity; a component that does not want to
             pay declares `[StructLayout(LayoutKind.Sequential, Pack = 4)]`, which caps field alignment and satisfies the invariant from the other side.
             TYPHON010 reports the choice at compile time, and reports only padding beyond a 4-byte multiple — rounding to 4 costs at most 3 bytes and is
             accepted; the 8-byte rounding one `long` imposes on a whole struct is not. `Pack` moves interior offsets, which are persisted, so a component
             with data already on disk pins `Size` to its extent instead.
  verified: ClusterPaddedComponentTests [VerifiesRule] [RuleMutant]

### SCHEMA-07: A field offset is only recorded when it was measured against the managed layout `[fatal][silent]`
  invariant ∀ field F of a component backed by CLR struct T: `F.OffsetInComponentStorage` is F's offset in the MANAGED layout of T — the layout every
            accessor reads through
  never a definition whose offsets were not measured against the managed layout is built from a CLR type that `LayoutDivergence.Detect` reports on — a `bool`
        or `char` at ANY depth, including inside a nested struct the schema does not model, which is dropped from the field list yet still displaces
        everything after it. Detection excludes the declarations that reconcile the two layouts: `CharSet.Unicode`, an explicit `[MarshalAs]`,
        `LayoutKind.Explicit`, and `fixed` buffers
  never a consumer of a `ComponentSchemaSpec` trusts its offsets without checking `ManagedOffsets` — the flag is the claim, and a spec registered by a
        pre-#819 generator or by hand through the public registry carries offsets nobody measured
  scope: LayoutDivergence.Detect, ComponentSchemaSpec.ManagedOffsets, DBComponentDefinition.OffsetsAreManaged, DBComponentDefinition.Build,
         DatabaseDefinitions.CreateFromAccessor, DatabaseDefinitions.ReflectComponentSpec, AssemblySchemaLoader.BuildSchema,
         AssemblySchemaLoader.TryBuildSchemaFromGeneratedSpec
  requires SCHEMA-06 — the stride and the offsets describe the same layout, or neither addresses the component correctly
  on_violation: the marshalled layout differs from the managed one for exactly two field types: `bool` is 4 bytes marshalled and 1 managed, `char` is 1 and 2.
                Recording marshalled offsets therefore shifts every field after the first such one, and every field-addressed consumer — index key
                extraction, WAL field decode, crash recovery, schema evolution, the integrity scanner, the Workbench raw read — reads the wrong bytes.
                Whole-struct copies are unaffected, which is what keeps it quiet. For `char` the two layouts can total the SAME size
                (`{ char; char; int }` is 8 bytes either way, with only the middle offset wrong), so no size comparison at any layer can detect it.
  rationale: the source generator measures each field with `Unsafe.ByteOffset` against a stack probe, so a generated spec describes the managed layout and
             carries `ManagedOffsets`. Runtime reflection holds only a `Type`; getting a managed offset from one needs a typed `ref` to the field, which
             means IL emit — ruled out on AOT grounds (#409). So the reflection path declares what it cannot measure and the engine refuses those components
             rather than trusting them. The refusal is deliberately BROADER than analyzer TYPHON011, which compares the two layouts in full and permits a
             shape where they coincide (a lone `bool` before an `int` sits at the same offset either way): reproducing that comparison at runtime would mean
             reimplementing managed struct layout, so presence of the type is the proxy for divergence. Both paths that reach the check first consult
             `GeneratedSchemaRegistry`, so a component built with the generator is unaffected and the refusal lands only on assemblies built without Typhon's
             tooling, where "rebuild it with the generator" is the remedy (#819).
  verified: ReflectedOffsetProvenanceTests [VerifiesRule]

### SCHEMA-08: A component field is in the schema at its true width, or the component is refused `[silent]`
  invariant ∀ non-static field F of a component, F not a fixed buffer: `FromType(F.type) ≠ None` — F gets a field id — or registration throws, naming the
            component, the field and the type
  invariant ∀ CLR type T with `FromType(T) = K`, K not a handle kind (`Collection`, `Component`): `FieldSizeInComp(K) == sizeof(T)`. `VarString`, a 1-byte
            marker with no storage, maps to nothing, so registration refuses it: mapped at the 32 bytes of its handle, the next field overlapped it (#1474)
  invariant ∀ storage FieldType K (not `None`, not a flag bit, not a handle kind, not `String`, reserved for a field with storage): some CLR type T has
            `FromType(T) = K`
  scope: DatabaseSchemaExtensions.FromType, DatabaseSchemaExtensions.FieldSizeInComp, DatabaseDefinitions.ReflectComponentSpec,
         DatabaseDefinitions.BuildFromSpec
  on_violation: a field the mapping skips keeps its bytes in the struct and stays readable from C#, because component values are copied whole, so nothing
                looks wrong — but it has no field id: no Workbench column, no index, no foreign key, no replicated field. A field mapped at the wrong width
                is worse: every field-addressed consumer (index keys and their change guard, WAL field decode, the Workbench raw read) reads a different number
                of bytes than the struct holds — at width 0, an empty field.
  rationale: the two engine tables are written by hand, side by side, and drift one entry at a time. `EntityId` was missing from the first (#1099), and
             `FieldType.Variant` from both at once (#1449): it existed as an enum value that no CLR type produced, sized 0. The tests enumerate every type
             the schema assembly exports instead of one type per bug. A third copy of the mapping, the CLI's `AssemblySchemaLoader.MapDotNetTypeToFieldType`,
             is outside this rule's scope and already drifts (no AABB / BSphere, `EntityId` or `EntityLink<T>`); it is tracked separately.
  verified: FieldTypeMappingTests [VerifiesRule] [RuleMutant], UnmappableFieldTypeTests [VerifiesRule]

### SCHEMA-09: A schema migration becomes durable in one meta flip, the one that advances CheckpointLSN `[fatal][silent]`
  invariant ∀ component C, at every durable state of the file: the revision `ComponentR1` records for C is the revision of every WAL record of C above
            CheckpointLSN, and the segments `ComponentR1` and `ArchetypeR1` name hold C in that revision's layout
  invariant a migration's durable effects — the new catalog rows of the migrated components and of every archetype re-pointed at new segments, and the
            `UserSchemaVersion` bump — become durable at ONE instant: the meta flip that carries `BK_SchemaCommit`, which is the same flip that advances
            CheckpointLSN (the recovery seal on a crash open, a forced checkpoint on a clean one)
  never the layout change of a migration reaches a catalog row before that flip: the rows go to a durable intent segment, and are written only after
        it. (A rename that comes with it is still re-stamped in place at registration, SCHEMA-04: it moves no byte of the layout.)
  never a segment a migration replaced or abandoned is freed before that flip: until then the catalog names it
  never a buffer the pending rows name is freed before that flip: the crash open's collection sweep counts them as named
  never a cycle that took a staged commit and cannot flip it — the stager withdrew it — advances CheckpointLSN or recycles the WAL: the window it would
        consume was replayed into segments the catalog does not name. A withdrawn commit leaves the session flush-only
  enforce `BK_SchemaCommit` set ⟹ the open writes the intent's rows before it reads the catalog, then clears the key (component rows in
          `LoadSystemSchemaR1`, archetype rows as the `ArchetypeR1` table loads)
  enforce a migrating open whose commit checkpoint stops making progress fails, leaving the pre-migration image: catalog, segments and WAL window
  enforce the open's WAL replay converts a migrated component's values from the layout it migrated from, through the same field map or user migration
          chain as the table, and refuses a value whose size is not that layout's; a chain whose types are not the stored and declared sizes, and a
          migration that would also change the storage mode, are refused at registration
  invariant the archetype rows a migration commits carry, for every archetype whose set, revision or stored names the open changes (SCHEMA-11),
            `ComponentCount`, `Revision` and a NEW `ComponentNames` buffer, all in the intent beside the new segment roots; such a row rides the commit
            even when no segment moved (a metadata-only change), with one journal row (`Target = Archetype`) and one `UserSchemaVersion` bump per archetype
  never the names buffer a rewritten archetype row replaced is freed before the rows naming the new one are written: it is freed after the flip, by
        `CompleteSchemaCommit`; a crash in between leaves it named by nothing, which the next crash open's collection sweep reclaims
  never the new names buffer exists before the crash open's collection sweep: it is allocated by `PrepareSchemaCommit`, which runs after that sweep
        (`SweepCollectionOrphans`), so the sweep can never free it as named by nothing
  invariant the slot numbering and the enabled-bit numbering of every WAL record of an archetype A above CheckpointLSN are those of the COMMITTED
            `ArchetypeR1(A).ComponentNames`; an open that changes A's set translates them, committed → runtime, as each record is built
            (`RecoveryDriver`): a Slot, FenceBlock column or CollectionDelta slot through `TranslateWalSlot`, a Spawn or SetEnabledBits mask through
            `TranslateWalEnabledBits`; a Destroy is untouched. A slot the runtime set does not hold, and a Slot value or FenceBlock column whose length
            is not its component's committed size, are refused before any record is applied (`InvalidDataException`). Every other open pays one flag
            per record
  scope: DatabaseEngine.StageMigratedComponentRow, DatabaseEngine.PrepareSchemaCommit, DatabaseEngine.WaitForSchemaCommit,
         DatabaseEngine.CompleteSchemaCommit, DatabaseEngine.NotePendingSchemaCommitBuffers, DatabaseEngine.ApplyCommittedSchemaIntentToComponents,
         DatabaseEngine.ApplyCommittedSchemaIntentToArchetypes, DatabaseEngine.ThrowIfMigrationChainDoesNotFit,
         DatabaseEngine.ThrowIfEvolutionRefused, SchemaCatalogReader.ReadCommittedPatches, CheckpointManager.StageMetaCommit,
         CheckpointManager.UnstageMetaCommit, StagedMetaCommit,
         DurabilityWatermarks.UpdateCheckpointLsn, SchemaEvolutionEngine.MigrateWalPayload, RecoveryApplier.MigrateSlots,
         DatabaseEngine.StageArchetypeSetChange, DatabaseEngine.PersistArchetypeStateInto, DatabaseEngine.RewriteArchetypeRowForSetChange,
         DatabaseEngine.JournalArchetypeSetChanges, DatabaseEngine.FreeReplacedComponentNameLists, DatabaseEngine.TranslateWalSlot,
         DatabaseEngine.TranslateWalEnabledBits, DatabaseEngine.ThrowIfWalPayloadIsNotCommittedSize, RecoveryDriver.Run
  requires CK-05 — the meta flip is the only multi-field atomic write the file has; catalog rows are ordinary pages, written by `SavePages` with no WAL
  on_violation: two failures, both measured. A migrating crash-open that persisted the new catalog before replaying its window, then failed before the
                seal, left a new-revision catalog over an old-layout window, and the next open — no migration left to run — copied the window's values in
                raw: an `int` read back as the float `1.557E-42` (#1469). A migrating clean open that crashed before its first checkpoint left
                `ComponentR1` naming the new segments while `ArchetypeR1` still named the old EntityMap and cluster the migration had freed: the entity was
                gone at the next open (#1473). Neither raised an error.
  rationale: the catalog spans several pages and several tables, so it cannot itself be written atomically; the meta pair can. Redo through an intent keeps
             the catalog's format unchanged and leaves every reader of `ComponentR1` / `ArchetypeR1` in an engine as it is: they only ever see one image. One
             that reads the file with no engine applies the intent to what it reads (`SchemaCatalogReader`, #1820). A migration
             is therefore committed when its open completes — `InitializeArchetypes` — never at registration, which is also when its archetype clusters are
             migrated: committing the component rows any earlier would publish a catalog whose clusters are still in the old layout.
  verified: SchemaMigrationAtomicityTests [VerifiesRule] [RuleMutant], SchemaMigrationRecoveryTests [VerifiesRule],
            ArchetypeSetMigrationTests.SetMigration_JournalsAnArchetypeRow [VerifiesRule], ArchetypeSetMigrationCrashTests [VerifiesRule] (every commit
            stage on both paths and at open, the names buffers across a crash sweep, no WAL before the commit),
            ArchetypeSetMigrationCrashTests.CrashOpen_PayloadOfAnotherSize_IsRefused [VerifiesRule] (a window value of another size refuses the open, end
            to end through the replay, for a Slot record and a FenceBlock column)

### SCHEMA-11: An archetype slot is matched by its component's schema name, never by its index `[fatal][silent]`
  invariant ∀ persisted archetype A opened by an engine, ∀ runtime slot s of A: the persisted slot s' whose bytes, enabled bit, record root and WAL
            records are read as s satisfies resolve(ArchetypeR1(A).ComponentNames[s']) == schemaName(slot s), where resolve follows the SchemaHistoryR1
            rename journal (SCHEMA-04) for a stored name the catalog no longer holds
  invariant names(persisted A) ≠ names(runtime A) as sequences, after resolve → the open MIGRATES A or refuses it; it never loads A's segments under the
            runtime layout. Refused before the names are read: a runtime revision below the stored one (R3). Refused after: a change of set or order with
            no effective revision increase, whatever the count — a same-count swap is a removal plus an addition (R1); a stored component the runtime no
            longer declares (R4); a names buffer that is absent or disagrees with `ComponentCount` (R5); a stored name the catalog holds no row for (R6)
  invariant the effective revision of A is its own `[Archetype(Revision)]`, or that of an ancestor whose OWN component set changed in this open and
            whose declared revision exceeds that ancestor's persisted row, or — when A's parent migrated its set in an earlier open that left A
            unopened, so the parent's committed row already names its declared set — the parent's committed bump, provided every difference of A's
            set lies in the parent's part (A's own components present in their declared order). A revision-only bump of an ancestor is no witness:
            it would let a child's reorder of its own components through with the child's revision unmoved
  invariant a set change with an effective revision increase and no removal migrates A in the field migration's rebuild (SCHEMA-12): each runtime slot
            reads the persisted slot its component name held (`ArchetypeSetDiff.NewToOld`) — SingleVersion bytes at the persisted geometry, the enabled
            bit of the pre-migration record in PERSISTED numbering, the Versioned chain root at the runtime Versioned index — and the row is rewritten in
            the schema commit (SCHEMA-09). A revision-only bump, or names that differ only through the journal, rewrite the row alone and move nothing
  invariant ∀ entity e of A that predates the open, ∀ slot s the migration added: e is ABSENT in s — Versioned: root 0 ∧ bit clear; SingleVersion:
            bytes 0 ∧ bit clear; Transient: bit clear — in the record and in the cluster word alike (STAGE-02, ENABLE-01)
  enforce R1 and R3-R6 are raised by the classification of EVERY resolved archetype before the first is built, under both policies
          (`ClassifyArchetypesBeforeBuild`): under Apply they refuse the open, and no archetype of it has fresh segments allocated; under Refuse each
          skips its own archetype, listed as `ArchetypeSetChangeKind.Refused` with the refusal, and the rest of the database opens (D4). R8 and R10,
          which are not of one archetype, refuse under both
  enforce refused before the first claim, the file left the pre-migration image: an added Versioned slot with a revision chain already carrying A's
          routing id whose entity the migration places (R9: those values would read as present; a destroyed entity's chain, whose tombstoned head a
          crash open has not dropped yet, places nothing and is not counted); an added component with a unique, non-sparse index while A holds more
          than one entity (R7: every entity would hold key 0); an added component carrying A's spatial field or its realm key while A holds an entity
          (R12: every entity would be placed at position 0, or in realm 0) — an empty A migrates. R7 and R12 count EVERY entity A holds once the
          open is done: on a clean open those the re-placement places, the chain-only ones included (SCHEMA-12); on a crash open the population at
          the END of the WAL window, refused by the replay before any record is applied (`ThrowIfSetMigrationPopulationsRefused`): the placed
          entities less those the window destroys, plus the window's spawns it does not destroy — each absent in every added component, the window
          being in the committed set. Both refusals name the remedy, and on a crash open how to finish the recovery they left undone
  invariant a crash open's WAL window is read in the committed numbering and translated to the runtime one before any apply (SCHEMA-09)
  never a component dropped by the runtime set has its data discarded at open: removal is refused until an opt-in exists (#1561)
  requires SCHEMA-04 (the rename journal), SCHEMA-09 (one flip), SCHEMA-12 (the re-placement), STAGE-02 (absent states), ENABLE-01 (both copies),
           LOG-06 (WAL slot identity is durable via `ComponentNames`)
  scope: DatabaseEngine.ClassifyArchetypeSchema, DatabaseEngine.ReadPersistedComponentNames, DatabaseEngine.BuildComponentRenameMap,
         DatabaseEngine.ResolvePersistedComponentName, ArchetypeSetDiff.Compute, ArchetypeSetDiff.RemapEnabledBits, DatabaseEngine.IsMigratingArchetype,
         DatabaseEngine.CapturePreMigrationCluster, DatabaseEngine.CopyPreMigrationSlot, DatabaseEngine.PlaceRebuiltEntity,
         DatabaseEngine.ThrowIfAddedVersionedSlotHasChains, DatabaseEngine.ThrowIfAddedUniqueDenseIndex,
         DatabaseEngine.ThrowIfAddedComponentCarriesPlacement, DatabaseEngine.TranslateWalSlot, DatabaseEngine.TranslateWalEnabledBits, RecoveryDriver.Run,
         DatabaseEngine.ClassifyArchetypesBeforeBuild, DatabaseEngine.AncestorRevisionIncreased, DatabaseEngine.ThrowIfSetMigrationPopulationsRefused,
         RecoveryDriver.RefuseSetMigrationPopulations
  on_violation: before #1394 only the count and the revision were compared, so a reordered or swapped Register<T>() at the same count and revision
                opened silently: SingleVersion columns read at the wrong offset and size, enabled bits on the wrong component, WAL slot records applied
                to the wrong component. Well-formed bytes, no error.
  verified: ArchetypeSchemaValidationTests.SameCountSwapWithoutRevision_IsRefused [VerifiesRule] [RuleMutant], ArchetypeSetDiffTests,
            ArchetypeSetMigrationTests.InsertMidList_EveryComponentReadsBackByName, EnabledStates_SurviveBySlotName [VerifiesRule] (a mid-list insert
            shifts every later slot: values and every enabled state read back by name, which an index mapping fails), the appended adds
            (AddSingleVersion_*, AddVersioned_*) prove the absence clause only and verify STAGE-02,
            ArchetypeSchemaValidationTests.ReorderOnly_WithRevisionBump_Migrates [VerifiesRule], RenamedComponent_* [VerifiesRule],
            ParentRevisionOnlyBump_ChildReorder_IsRefused, ParentSetChangeWithBump_ChildMigratesAtItsOwnRevision,
            ParentSetChangeCommittedWhileChildUnopened_ChildMigratesLater (the effective revision), ApplyPolicy_RefusalPrecedesEveryAllocation,
            RefusePolicy_ConsumedArchetypeRefused_IsSkippedAndReported_TheRestOpens,
            ArchetypeSetMigrationCrashTests.CrashOpen_WindowUnderOldSet_SlotAndFenceBlockReplayByName [VerifiesRule] (Slot and FenceBlock records),
            CrashOpen_WindowUnderOldSet_SpawnAndSetEnabledBitsRemapped [VerifiesRule] (Spawn and SetEnabledBits records),
            CrashOpen_WindowUnderOldSet_CollectionDeltaRemapped [VerifiesRule] (CollectionDelta records), CrashOpen_DestroyedEntityChain_DoesNotTripR9,
            CrashOpen_ReplayedSpawns*, CrashOpen_ChainOnlyEntitiesCountForAnAddedUniqueIndex, CrashOpen_SpawnedThenDestroyedInTheWindow_IsNotCounted,
            CrashOpen_DestroyInTheWindow_IsSubtracted (R7 / R12 over the population at the end of the window),
            ArchetypeSetMigrationSpatialTests.Added*Component_* (R12)

### SCHEMA-12: A migration re-places entities in old order and never mixes two homes in one cluster `[fatal][perf]`
  invariant ∀ migrating archetype A with a persisted cluster: its entities are claimed in old (chunk, slot) order, every old cluster walked before the
            first claim
  invariant A non-spatial → densely packed: the new cluster count is ⌈live / N'⌉
  invariant A spatial → homeKey(O) = (O's first valid realm key, per axis the cell of the centre of the AABB of O's in-realm finite entity centres, in
            that realm's grid); a new cluster closes at an old-cluster boundary iff the home key changes, so no new cluster holds entities of two home
            keys; each new cluster carries its groups' realm hint (ClusterHomeHint) and the rebuild files the cluster in that realm when a valid key of
            the cluster names it (else the first-valid-key rule: a crash open's replay can move every entity of a cluster out of its hinted realm). A
            spatial field with no bytes in the old cluster (a Versioned or Transient component) takes the strict form: every old-cluster boundary closes
  invariant entities found only through a Versioned chain head (no slot in the old cluster) are placed after every old cluster, in clusters of their
            own, counted (LastOpenMigrationOrphanChainEntities) and never dropped; a clean open has none. Two heads name no such entity and place
            nothing: a head of a slot the set migration ADDS (a stale chain, R9), and on a crash open a head whose newest committed revision is a
            tombstone — a destroyed entity whose chain the checkpoint wrote before its cleanup released it, its old-cluster slot already free; placed, it
            would be resurrected, since its destroy lies below the checkpoint and the replay does not see it
  invariant the realm hints of a crash open's migration reach the recovery rebuild (`RebuildSpatialLayerAfterRecovery`, D12): a new cluster keeps its
            old cluster's realm across the replay; a cluster beyond the hints takes the first-valid-key rule
  invariant the pre-migration cluster of a migrating archetype is ALWAYS loaded when its row names one and its set is not pure Transient, at the
            geometry the persisted catalog records (ComponentR1 sizes and modes, FieldR1 AllowMultiple count — never the runtime slot list), and
            validated before the first claim: every occupied slot inside the cluster size, its entity id ≠ 0 ∧ routing bits == routing id, and, on every
            open where no torn page is possible (`!TolerateTornSegmentsAtOpen`: a clean open, and the crash-path open after a refused or forced one), the
            slot its entity's pre-migration record names, with every live record met; there a pre-migration EntityMap that cannot be loaded refuses too.
            Gated on CrashRecoveryAtOpen instead, R11 was single-shot: the refused open's failed-open marker sent the next one down the crash path,
            where the walk passed on routing bits alone. A failure refuses the open (R11) and leaves the fresh segments unused
  scope: DatabaseEngine.RebuildClusterFromChains, DatabaseEngine.CollectPreMigrationOrder, DatabaseEngine.PlaceRebuiltEntity,
         DatabaseEngine.CapturePreMigrationCluster, DatabaseEngine.BuildPersistedLayout, DatabaseEngine.CapturePreMigrationEnabledBits,
         DatabaseEngine.CollectChainOnlyEntities, DatabaseEngine.RebuildSpatialLayerAfterRecovery, DatabaseEngine.TolerateTornSegmentsAtOpen,
         ArchetypeClusterState.ClaimSlotForRebuild, ArchetypeClusterState.RebuildSpatialStateFromData, ArchetypeClusterState.MapClusterForRebuild,
         ClusterHomeHint
  on_violation: a re-placement in any other order mixes cells and realms in one cluster; the rebuild files every entity outside its cluster's cell as
                a crossing, and the first tick fence migrates a large part of the archetype (before #1394 the claim ran in HashSet order). A geometry
                reconstructed from the runtime slot list misreads the old cluster whenever the open also changes the index set (#671). A walk that
                checks entity ids alone can read every id correctly while visiting the wrong chunks — the id tail sits at 8 + 8·C whatever the sizes —
                and leave four clusters in five to the chain-only pass with their SingleVersion bytes zeroed (measured)
  verified: MigrationTopologyTests [VerifiesRule], ArchetypeSetMigrationSpatialTests.SwgShaped_FieldMigration_NoForeignSlots [VerifiesRule],
            ArchetypeSetMigrationCrashTests.CrashOpen_ChainOnlyEntities_ArePlacedNotLost [VerifiesRule],
            ArchetypeSetMigrationCrashTests.CrashOpen_SetMigration_RecoveryRebuildKeepsHints [VerifiesRule] (red without the hints forwarded: 84 foreign
            realm slots for 12 strays, measured), CrashOpen_DestroyedEntityChain_DoesNotTripR9 (red with tombstoned heads placed, measured),
            RefusedOpen_TheCrashPathOpenAfterIt_IsRefusedAgain [VerifiesRule] (R11 on the open after a refused one), CleanOpen_PreMigrationMapUnloadable_IsRefused,
            CrashOpen_ReplayMovesAClusterOutOfItsHintedRealm_FiledWhereItsEntitiesAre [VerifiesRule] (a hint no key names is ignored),
            MigrationTopologyTests.Spatial_SetAdd_SameHomeRun_PacksDensely [VerifiesRule] (density on the set path)

### SCHEMA-13: A component's layout migrates only when every persisted archetype holding it is opened `[fatal][silent]`
  invariant ∀ component C in _migratedComponents, ∀ persisted ArchetypeR1 row R with C ∈ resolve(R.ComponentNames): R's archetype is consumed by
            this open — otherwise the open is refused (R10) before any archetype is built, so the migration is never committed
  never a commit that re-lays C's catalog row while a holder's cluster stays at C's old size
  scope: DatabaseEngine.GuardUnopenedHoldersOfMigratedComponents
  on_violation: the unopened archetype's cluster is read at C's new size by the next open that consumes it, with no migration pending any more:
                measured, a SingleVersion holder read every column as zero, with no error
  verified: ArchetypeSchemaValidationTests.FieldMigrationWithAnUnopenedHolder_IsRefused [VerifiesRule] [RuleMutant]

### SCHEMA-14: An exact-schema open opens only with the build that wrote the database, and writes nothing of a difference `[silent]`
  invariant with `SchemaMatch.Exact` (every drill, every restore's settle, #1485): each registered component the catalog holds equals its `ComponentR1`
            row — name, revision, storage mode, size — and every `FieldR1`, by field id, in all it records (name, type, element type, array length,
            offset, size, static and realm-key flags, index flags), and is declared by the assembly whose identity (simple name, version, public-key
            token) its `AssemblyR1` row names
  invariant the archetypes are judged by the open's own passes (SCHEMA-10, SCHEMA-11, #1394), classified as an inspector classifies
            (`ArchetypeSetMigrationPolicy.Refuse`): every archetype of the engine's load context the open would migrate, rewrite or refuse — a set
            change, a revision bump, stale stored names, a per-archetype refusal, and one skipped for a component the build declares and the database
            never stored — is a difference, and so is each archetype it keeps that the catalog lacks, holds under another name, or that another
            assembly than the manifest's declares
  invariant what neither side holds is not compared: a component the loaded assembly declares and the database never stored is not registered (the
            Workbench's SchemaCompatibility); a stored archetype the build declares the same way but cannot wire is skipped, and a replay that needs it
            fails (7012). The manifest's assemblies must all be supplied (the resolver refuses a missing one; a file named for the drill is the build it
            means)
  never an exact open migrates, forks the timeline, creates the database, or adds a component, an engine catalog (a realm), a grid setting or an
        archetype: a difference is refused (`SchemaMismatchException`, 3003) before the fork, the migration or a catalog write, naming what differs
        (the component and field, the archetype and the change, or the assembly and both versions); a refused open never closes clean an image it did
        not recover, so the right build still replays the WAL
  invariant an ordinary open keeps the manifest naming the build that writes the database, once the open completed (a refused open leaves it and the
            timeline as found): the `AssemblyR1` row of an assembly whose version or token the loaded build changed takes the loaded one's, a catalog
            row whose type another assembly now declares names that assembly's row, and a manifest row no catalog row names any more is retired — all
            durably, after a `BuildChange` fork (BKP-11), so a point's image names the build that wrote it and no restore replays one build's records
            under another's manifest
  enforce a schema assembly found by name at another version or token is never loaded in place of the one the manifest names (the Workbench's resolver,
          which `typhon backup drill` and the drill and settle children share): it is reported, and an exact open refuses it
  scope: DatabaseEngine.ThrowIfComponentNotExact, DatabaseEngine.CompareFields, DatabaseEngine.ThrowIfArchetypesNotExact,
         DatabaseEngine.AssemblyMismatch, DatabaseEngine.ApplyPendingDeclaringAssemblies, DatabaseEngine.RecordDeclaringAssembly,
         DatabaseEngine.RecordAssemblyIdentity, DatabaseEngine.RetireUnreferencedAssemblies, BackupDrillRunner.OpenAndCloseRestored
  on_violation: a drill "proves" a point with a build that migrated it on the way, or a restore settles another build's schema over the point, and both
                report success; an inspector that resolves by name alone loads another build and records it in the manifest, so the version check then
                refuses the build that wrote the database
  rationale: a restore is crash recovery with the real code (BKP-05), so the code must be the code that wrote the point. Version numbers are not proof —
             dev builds stay at 1.0.0.0, unsigned assemblies have no token — so the stored schema is compared too; the version is compared as well because a
             build can change behaviour (a migration function, a computed index) without changing a layout. The archetypes reuse the open's own
             classification so that an exact open and an ordinary one never disagree on what a set change is
  verified: ExactSchemaOpenTests [VerifiesRule("SCHEMA-14")] (a layout change, a component and an archetype the database does not hold, an archetype at
            another revision, an assembly at another version and the build-change fork of the ordinary open that records it, a refused ordinary open
            that writes nothing of it, an exact open of no database; nothing written, nothing forked; a refusal on a crashed image leaves its WAL to
            replay), BackupDrillTests (the in-process opener refuses a build that adds a component), DrillWithSchemaAssembliesTests (real builds:
            older, newer, same version with another field, same version with another archetype set, missing, a named file of another build; the
            settle; a session never loads another build), BackupDrillSchemaCommandTests. Source mutants seen red: a name-only resolver match, the
            exact component check skipped, the refused archetype changes ignored
---

## Module: MEMB — The archetype membership channel

An unfiltered `Query<TArchetype>().ToView()` subscribes to a per-archetype channel (`ArchetypeMembershipRegistry`) and is fed spawn/destroy entries from the
commit path, rather than re-running the whole archetype scan on every refresh. Two things make that sound: a publication order, and a promise about what the
entry may be used for. Both are silent when broken, which is why they are rules rather than comments.

### SCHEMA-10: An archetype is its name within its load context, and an engine consumes its context's archetypes `[fatal]`
  invariant archetype identity, and a component's schema-name dedup, are per `AssemblyLoadContext`: two contexts' copies of one schema are two archetypes, with
            separate catalog slots, metadata and component type ids. The registry stays process-wide; the copies do not meet
  invariant an engine iterates `DatabaseEngine.OwnArchetypes()`, the archetypes of its context and their ancestors: its own assembly's context unless the host said
            otherwise with `UseArchetypesFrom` before `InitializeArchetypes`. What it does not iterate it neither adopts by schema name nor pins
  invariant the derived graphs are process-wide and built once; validation is per context (`Freeze`), so one schema's bad declaration refuses the engines that
            consume it and no others
  invariant a collectible context's catalog ids go back when its archetypes are released, by `UnregisterEngineUse` at the last engine's dispose or at the context's
            `Unloading` for what no engine used, so reopening a database does not run the 4095-entry catalog out
  never two copies of an archetype name sharing a slot, or an engine consuming `GetAllArchetypes()`: one definition per name per process is what made a second
        database's open report a false MigrationRequired against the first's metadata (#554), and made a generation throw while a session held the schema (#384)
  invariant within one load context, among the archetypes an engine consumes whose slots all resolve, a durable name is held by one archetype: the
            highest [Archetype(Revision)] is consumed, every lower one is skipped (reason Superseded) and logged once; two at the same revision refuse
            the open (R8). Archetypes are grouped by the persisted row they match (Name, then PreviousName), by name when they match none
  never two consumed archetypes matched to one ArchetypeR1 row
  scope: ArchetypeRegistry.ScopedName, ArchetypeRegistry.GetArchetypesFor, ArchetypeRegistry.ReleaseContext, DatabaseEngine.UseArchetypesFrom, DatabaseEngine.OwnArchetypes,
         DatabaseEngine.ResolveDurableNameDuplicates, DatabaseEngine.LogArchetypeRevisionSuperseded
  on_violation: a session runs on another session's metadata, silently when the shapes agree and with a false schema mismatch when they do not; closing one session
    pulls the slot from under the other
  verified: ArchetypeRegistryLifecycleTests [VerifiesRule] — separate slots, metadata and component ids for two contexts of one schema, a context that no engine used
            released at unload, catalog ids reused over five reloads; EngineLifecycleSideBySideTests — live sessions open alongside each other and a default-context
            generation, one closing under the other, and concurrent opens. Both use one schema twice: two DIFFERENT schemas sharing an archetype name have no fixture
            ArchetypeSchemaValidationTests.DuplicateName_HigherRevisionWins_LowerLoggedOnce, ArchetypeSchemaValidationTests.DuplicateName_EqualRevisions_IsRefused
            [VerifiesRule] — two revisions of one durable name in one context (D3, #1394)

### MEMB-01: The structural epoch is released after the entries it accounts for `[fatal][silent]`
  invariant at every instant a view can observe `StructuralEpoch == view.LastStructuralEpoch`, that view's delta buffer holds no entry it has
            not applied
  never bumping the epoch before appending this commit's membership entries, and never caching the epoch into a local ahead of the appends —
        the second is the first wearing a different hat, exactly as `CLUSTERWALK-02` describes for the active-cluster pair
  enforce `Transaction.PublishMembershipDeltas` appends to every subscribed buffer for every spawned and destroyed entity FIRST, then bumps each
          touched archetype's epoch. `Bump` is `Interlocked.Increment` — a full fence on x64 and arm64 — so the appends cannot sink past it, and
          the reader's `Volatile.Read` of the epoch pairs with that release.
  enforce it runs at the end of `FlushEcsPendingOperations`, which is inside the commit's PUBLISH phase and BEFORE `WaitAndFinalize` publishes the
          TSN. A reader whose snapshot can see the commit can therefore also see the counter move; bump it after the TSN and a view refreshing in
          between reads a visible commit against an unmoved epoch.
  enforce the refresh records the epoch as consumed only after the drain, and only when the buffer is empty. `TryPeek` stops at the first entry
          whose TSN exceeds the reader's snapshot — correct, those commits are not visible yet — and recording the epoch anyway would gate the
          next refresh away from entries that are still sitting there.
  enforce an archetype with no subscriber is skipped entirely — no append, no bump. Nothing can observe the epoch of an archetype nobody
          listens to, and bumping it would not close the registration window either (a commit that read the empty subscriber array before a
          view registered is missed by that view regardless, because its population scan is older than the commit). That window is inherited
          from `ToIncrementalView`, which has the identical one on the field channel.
  enforce the FIRST refresh after subscribing re-queries rather than draining (`EcsView._needsResync`). The seed is taken at the CREATING
          transaction's snapshot and folds in that transaction's uncommitted spawns, so it corresponds to no committed instant: a commit between
          that snapshot and the subscription is in neither the seed nor the buffer, and a creating transaction that rolls back leaves phantom ids
          that no channel entry can ever remove. `RefreshPull` re-executed at the REFRESH TSN every time and so healed both; the channel never
          re-executes, which is what makes an unrepaired seed permanent rather than transient.
  enforce a resync records the epochs it started from only if none moved while it ran, and stays in resync otherwise. A commit landing during the
          re-query is in neither its result nor the drained buffer, so recording the pre-read epochs would gate it away for good; under sustained
          churn the view simply keeps re-querying, which is the behaviour it had before the channel and the correct degradation.
  scope: Transaction.PublishMembershipDeltas, Transaction.FlushEcsPendingOperations, ArchetypeMembershipRegistry.Bump,
         ArchetypeMembershipRegistry.StructuralEpoch, EcsView.RefreshMembership, EcsView.SubscribeToMembership
  on_violation: the view reads "nothing changed", skips the drain, records the epoch as consumed, and NEVER sees those entities. Silent and
                permanent — the system runs every tick over a plausible entity count while the missing entities are committed, durable and
                queryable by everything else. This is #718's failure mode reintroduced through a different door.
  rationale: #790. The gate is what makes a view over a quiet archetype cost a load and a compare instead of a whole-archetype rescan, and a gate
             is only ever as sound as the order in which its counter is published.
  verified: SystemInputViewLivenessTests.EpochIsReleasedOnlyAfterTheEntriesItAccountsFor — CONSTRUCTS the interleaving via
            `QueryPathProbe.MembershipPrePublishBumpHook` rather than racing for it (the argument CLUSTERWALK-02 makes about a two-instruction
            window applies here too) and asserts the rule directly: entries already buffered, epoch not yet moved. MUTATION-CHECKED — moving
            `Bump()` above the appends turns it red and nothing else. The randomised differential
            `MembershipRefresh_AgreesWithTheReQuery_UnderRandomisedChurn` is complementary, not a verifier for this rule: it is sequential, so it
            has no reader between the bump and the appends and stays green against that same mutant.
            `ViewBuiltAfterACommitItsSnapshotPredates_StillConverges` covers the seed clause.

### MEMB-02: A membership refresh never dereferences a cluster chunk `[fatal][silent]`
  invariant the refresh path reads only its own ring buffer and its own entity set — never `ActiveClusterIds`, never a cluster chunk address
  never resolving the entry's `BeforeKey` cluster location to a chunk pointer at refresh time. It is carried as an OPAQUE value, for stage 2's
        per-cluster match bits, and reading it is what would make it dangerous
  enforce `EcsView.ProcessMembershipEntry` takes the entity id from the entry and touches nothing else. Everything the refresh needs was captured
          at commit, where the publishing thread already held it
  scope: EcsView.ProcessMembershipEntry, EcsView.RefreshMembership, Transaction.PublishMembershipEntry
  on_violation: reintroduces `CLUSTERWALK-01` on a path that has none. A cluster drained by a concurrent destroy is freed inline on the committing
                thread and its chunk id is immediately reusable (`ChunkBasedSegment.AllocateChunkInternal` takes the lowest clear bit), so the read
                lands in another archetype's cluster interpreted through this one's layout. No exception, no assert.
  rationale: #790, and it is the whole reason the feature does not wait on #582. The 2026-08-13 occupancy prototype put exactly this walk on the
             refresh path and was rejected for it. Stage 2 keeps the property by a different route — the view supplies match bits, the runtime
             supplies the cluster list it read at dispatch.
  requires CLUSTERWALK-01 (the hazard this rule exists to stay out of)
  verified: NOT COVERED — an absence is hard to assert directly. `MembershipRefresh_OnAQuietArchetype_TakesTheEpochGate` and
            `MembershipRefresh_Destroy_RemovesFromTheView` pin that the refresh takes the channel rather than any scan, which is the observable
            half; the invariant itself is held by review of one small method.
  note the sticky overflow flag is cleared by `ViewDeltaRingBuffer.ClearOverflow`, NOT by `Reset`. Reset also discards entries a producer appended
       for a commit the resyncing reader cannot see yet, which would lose them outright; clearing the flag alone keeps that tail.
       `MembershipRefresh_BurstBeyondTheRingBuffer_FallsBackAndStaysExact` asserts the view returns to the channel afterwards rather than latching
       onto the re-query for the life of the process.

### MEMB-04: A disposed view's delta buffer is retired, never freed under a publisher `[fatal][silent]`
  invariant ∀ append into a view's delta buffer: the pinned block behind it is still MAPPED, whether or not that view has been disposed
  never freeing the block inside `ViewBase.Dispose`. The publisher reads `DeltaBuffer.IsClosed` then writes 24 bytes through raw pointers; those are two
        steps with nothing sequencing them, and `Thread.SpinWait(100)` — ~200 ns — is not a happens-before edge. Reasoning about the DURATION of an
        append against the duration of a spin is not reasoning about ordering
  never nulling the buffer's pointers on the retire path. A null base in unsafe pointer arithmetic is an access violation, not a catchable
        NullReferenceException — leaving them valid is the entire mechanism, not an oversight
  enforce `ViewBase.Dispose` deregisters from every registry FIRST, then calls `ViewDeltaRingBuffer.Retire`, which hands the block to the engine's
          `ViewBufferReclaimer` with a stamp from `EpochManager.BumpEpochForRetire`. A late publisher then writes into a ring nobody will drain, in
          mapped memory that is still owned. Harmless by construction rather than by exclusion
  enforce the stamp is taken AFTER the deregistration. That ordering carries the whole safety argument: a publisher whose registry read preceded the
          deregistration necessarily pinned an epoch below the stamp, and one that pinned above it cannot have read the registration at all
  enforce `ViewBufferReclaimer.Drain` frees only blocks whose stamp is at or below `EpochManager.MinActiveEpoch`
  enforce the Dekker pair this rests on: `EpochThreadRegistry.PinCurrentThread` stores the pin SEQ-CST (`Interlocked.Exchange`) and
          `BumpEpochForRetire` is an `Interlocked.Increment`, with `ComputeMinActiveEpoch` acquire-reading each slot. Release alone is NOT enough —
          the reordering that breaks it is StoreLoad, which x64 also permits, so this is not an arm64-only obligation
  enforce no epoch refresh between reading a view registration and the last append through it. All publish sites satisfy this today; a
          `RefreshPinnedEpoch` inside a publish pass would raise the thread's floor above a stamp it is still exposed to
  scope: ViewBase.Dispose, ViewDeltaRingBuffer.Retire, ViewDeltaRingBuffer.BlockIsLive, ViewBufferReclaimer.Retire, ViewBufferReclaimer.Drain,
         EpochManager.BumpEpochForRetire, EpochThreadRegistry.PinCurrentThread, EpochThreadRegistry.ComputeMinActiveEpoch
  on_violation: `TryAppend` writes 24 bytes through a pointer into freed pinned memory. `PinnedMemoryBlock.Dispose` calls
                `NativeMemory.AlignedFree`, so the bytes are immediately re-issuable to any other allocation in the process. Silent heap corruption
                with no exception and no trace back to the view.
  rationale: #864. #790 did not invent this race — `ViewRegistry`'s field-channel publishers have the same unguarded shape and predate it — but it
             changed WHICH views have a producer: before it a plain `Query<T>().ToView()` registered with nothing, so disposing one was race-free by
             construction, and the race needed the narrower `WhereField` shape. One mechanism now covers both channels.
             An earlier attempt excluded the disposer with a shared/exclusive latch instead. It was withdrawn: it cost the publisher a synchronised
             acquire on a path measured at ~15.6 ns per append, it had to be hoisted out of loops the field-channel sites are buried three deep in,
             and on exclusive-acquire timeout it waited a full `DefaultCommitTimeout` PER ARCHETYPE and then freed the buffer unlatched anyway —
             trading a memory-safety hazard for a liveness hazard while keeping both. Deferral costs the publisher nothing and `Dispose` never waits.
  note the free is deferred, so memory is held for the length of the longest epoch scope live at retire time — the same trade ADR-033 and ADR-035
       already accept. `ViewBufferReclaimer.PendingCount` / `PendingBytes` / `FreedTotal` surface it, because a cost nothing reports is a cost nobody
       can diagnose.
  verified: SystemInputViewLivenessTests.ViewDisposedMidPublish_IsWrittenThroughLiveMemory_AndFreedOnlyAfterTheEpochPasses — disposes the view from
            `QueryPathProbe.PrePublishAppendHook`, i.e. INSIDE the window, and asserts the block is mapped at the append and freed only once nothing
            is pinned below the stamp. Deterministic and single-threaded, which the latch design could not be: disposing from that hook under a
            shared latch was a self-deadlocking upgrade, which is why this rule previously read NOT COVERED.
            .FieldChannelView_DisposedMidPublish_IsAlsoWrittenThroughLiveMemory covers the other channel; .DisposingManyViews_NeverBlocks covers the
            liveness half; Memb04Verifier_RejectsAFreeAtDisposalTime is the mutant.

### MEMB-03: The epoch gate binds membership queries only, never every pull view `[fatal][silent]`
  invariant only a query whose result IS the whole live membership of its archetype set may take the channel or the structural-epoch gate
  never keying either on `ViewBase.IsPullMode`. That is `Evaluators.Length == 0`, which is true for THREE query shapes — archetype-only,
        `.Where(lambda)` and the spatial predicates — and only the first has membership that changes exclusively on spawn and destroy
  enforce the SUBSCRIPTION is gated by `EcsQuery.IsMembershipQuery` — no field predicates, no `_whereFilter`, no `_spatialQueryType`, no
          enabled/disabled constraint. `ViewBase.IsMembershipEligible` is a CONSEQUENCE of having subscribed, set only by
          `EcsView.SubscribeToMembership` alongside the registry array it dispatches on, never a precondition anything else may assert. Setting
          the flag from a second construction path without routing through that method is how the two fall out of step
  enforce a membership refresh falls back to the re-query when the refreshing transaction holds its own uncommitted spawns or destroys
          (`Transaction.HasPendingEcsWork`). The channel carries committed entries only and uncommitted work moves no epoch, so the gate would
          otherwise make the view contradict the transaction that refreshed it — `tx.Destroy(id); view.Refresh(tx);` still showing the entity
  enforce `TyphonRuntime.RefreshSystemInputViewsAtTickStart` keeps using `IsPullMode`, because `BIND-04` obliges it to drive all three shapes
  scope: EcsQuery.IsMembershipQuery, EcsQuery.ToPullView, ViewBase.IsMembershipEligible, ViewBase.IsPullMode, EcsView.RefreshMembership
  on_violation: a `.Where(lambda)` or spatial view is gated on a counter that does not move when its membership changes. An entity whose component
                write flipped the predicate, or which moved out of the query radius, produces no spawn and no destroy — so the view reads "nothing
                happened" and goes quietly stale. Usually right, silently wrong, which is strictly worse than the honest O(N) it replaced.
  rationale: #790 decision D2. The channel reports entities APPEARING and DISAPPEARING; it knows nothing about entities CHANGING. For "all ships"
             that is the complete story and for the other two it is a fraction of it.
  verified: SystemInputViewLivenessTests.WhereLambdaView_IsNotMembershipEligible_AndStillReQueries — asserts a lambda view takes neither the gate
            nor the drain and still re-queries, which is what stops a future "IsPullMode is close enough" simplification.
            MembershipRefresh_AgainstATransactionWithItsOwnPendingWork_SeesTheOverlay covers the second enforce clause.

## Module: CLUSTERWALK — Concurrent cluster enumeration vs structural mutation

Cluster *topology* changes (migration, AABB refresh) and spatial-index updates are **fence-deferred**: `WriteSpatial` only flags, and the post-track parallel
fence drains. Since #582 a cluster's **reclamation** is too: a destroy releases its slot on the committing thread, but a cluster that release empties stays
listed, in its cell and allocated until the fence reclaims it. A concurrent read-walk of an archetype's clusters is therefore structurally safe against every
structural mutation.

### CLUSTERWALK-01: Within a tick the active-cluster list only grows; a walker skips an empty cluster by its occupancy `[fatal][silent]`
  invariant between two fences, no release removes a cluster from `ActiveClusterIds[0 .. ActiveClusterCount)` or frees its chunk: a release that empties a
            cluster records it (`ArchetypeClusterState.RecordClusterDrain`) for the next fence's reclamation (CLUSTERWALK-03). A walker holding a range of
            the list therefore meets every cluster of it exactly once, and a cluster emptied under it reads as empty and is skipped
            (`ClusterEnumerator.MoveNext` tests its occupancy word — minus the walking transaction's own destroys, CLUSTERWALK-04)
  never `RemoveFromActiveList`, a `FreeChunk` of a cluster chunk, or a cluster detach from its cell, reached from a commit, an abort or a cleanup — only
        from the reclamation
  scope: ArchetypeClusterState.ReleaseSlot, ArchetypeClusterState.FinishVacatedSlot, ArchetypeClusterState.RecordClusterDrain,
         Transaction.FlushPendingDestroys, ClusterEnumerator.MoveNext
  on_violation: a walker whose range a removal shifts meets one cluster twice and skips another, and reads the removed cluster's chunk after it is freed and
                possibly reissued — silently double-processed or skipped entities, and a use-after-free. Measured before #582: a destroy committed in the
                first chunk of a dispatch showed the second chunk's walk the list's tail twice, 10 runs in 10 on 4 CPUs
  rationale: #582 face 1. Commits run concurrently with dispatch: a system's side transaction, or the per-chunk transactions the runtime commits from its
             workers, and since D1 structural mutation outside the tick is legal too. The inline finalize assumed a serial caller per archetype that the engine
             never had. A snapshot or epoch protocol over the list was the alternative; deferral costs walkers nothing (the empty-cluster skip already existed)
             and makes the commit-path destroy cheaper (one Interlocked.Increment and one store instead of an O(N) sweep of a list the workers read).
  note: the `StatisticsRebuilder` reader runs on the `Typhon-Statistics` background thread, which no tick bounds, so it can still overlap a fence's
        reclamation. Its blast radius is narrow: the throw is swallowed (`StatisticsWorker`) so the cost is stale statistics, and `EpochGuard` keeps the pages
        mapped so a freed-chunk read cannot fault. A user thread reading the list during a fence is outside the contract (EW-01's readers clause).
  verified: ClusterWalkDestroyTests.ADestroyCommittedDuringADispatch_DoesNotShowTheWalkAClusterTwice [VerifiesRule] — deterministic, one worker, both the
            accessor and the per-chunk-Transaction paths: the walk meets each live cluster once and never the drained one;
            Mutant_ADrainReclaimedInTheTick_ShowsTheWalkAClusterTwice [RuleMutant] — a removal in the middle of the dispatch (the reclamation run there:
            an in-order compaction, where the inline finalize swapped with the last entry — the same class of shift) is rejected by the same assertion

### CLUSTERWALK-03: Only the fence reclaims an emptied cluster, and only one its seal proves empty `[fatal][silent]`
  invariant every release that leaves a cluster with no occupied and no claimed slot records it — a destroy's commit, a migration (`isMove`), an aborted
            spawn (`UnreserveSlot`), the cleanup of a hidden destroy (`ReleaseHiddenSlot`), an orphaned migrant's rollback (`ClearSlotBits`), the crash
            replay — and the drain is decided after the release's claim release, on a fresh occupancy read, so of two concurrent last releases the later one
            records. The open's scan records an allocated cluster it finds empty (a drain pending when the engine stopped). `DrainPendingClusterFinalizations` reclaims
            the records at the tick fence's Finalize head (before the branch-0 return, so a destroy-only tick and a pure-Transient archetype reclaim too), at
            a runtime-less host's `WriteTickFence`, at a clean close before its final checkpoint, and at the end of the open (after the crash replay)
  invariant the reclamation SEALS each recorded cluster before freeing it: a CAS of its in-memory claim word from 0 to the layout's full mask, which every
            claim path (`ClaimFirstFree`, `ClaimExact`, the `TakenBits` pre-checks) reads as full with no change of its own. The CAS loses to any claim —
            a pending spawn, a hidden destroy, a refill since the drain — and the cluster is kept; a slot occupied without a claim (a load, a recovery)
            unseals it. A sealed cluster is evicted in one pass over the list, then detached, retired (which zeroes the claim word) and freed. Only an id
            the pass found listed is freed, so a duplicate or stale record can never free a chunk twice
  invariant the drain list's blocks never move: an append reserves an index by `Interlocked.Increment` and release-stores into a block a grow copies by
            reference only, so no record is lost to a concurrent grow; the reclamation exchanges the count to zero before it reads
  invariant a throw in the middle of a reclamation leaves no cluster sealed: every sealed id it had not retired is unsealed, put back on the list if the
            eviction pass took it off, and recorded again. Only the id the throw interrupted is left alone — a leak, never a double free
  never seal the occupancy word: it is persisted, popcounted by the count fast path and scanned by the open's rebuild; the claim word is in memory only, so
        a seal is never written to a page
  scope: ArchetypeClusterState.RecordClusterDrain, ArchetypeClusterState.DrainPendingClusterFinalizations, ArchetypeClusterState.SealedClaims,
         ArchetypeClusterState.HasPendingClusterFinalizations, ArchetypeClusterState.ReleaseSlot, ArchetypeClusterState.FinishVacatedSlot,
         DatabaseEngine.FinalizeArchetypeFenceHead, DatabaseEngine.ProcessArchetypeFence, DatabaseEngine.DrainAllPendingClusterFinalizations,
         FenceWorkPlan.EmitArchetypeFinalizeItems
  on_violation: a cluster freed under a claim — a spawn's entity written into a chunk the segment reissues; a cluster never reclaimed — its chunk id leaked
                for the engine's life; a chunk freed twice
  rationale: #582. A spawn can claim a slot in a drained cluster between the drain and the fence, because the cluster stays in its cell's claim list and
             claims are lock-free. Forbidding that (a "draining" reservation every claim scan tests) would put a check on the spawn fast path; the seal puts the
             whole cost on the fence. Under EW-01 a seal cannot lose to an in-tick claim — every claim needs an EntityMap or B+Tree write the window refuses —
             so the CAS decides refills made before the fence. It never frees a chunk a claim holds; it does NOT make an EW-01 violation safe: a claimer still
             holding the id from its cell's list after the free can CAS into the reissued chunk, which only the window excludes.
  note: a runtime-less host that never calls `WriteTickFence` never reclaims an emptied cluster (D3): its chunk stays allocated, and the active list keeps it
        until the database is closed or reopened; its drain records accumulate too (four bytes per drain, the same cluster again after each refill). The
        obligation is the host's, as EW-01's host_mode quiescence is.
  verified: ClusterWalkDestroyTests.ConcurrentDestroysThatDrainClusters_LeaveTheActiveListExact [VerifiesRule] — two threads' draining destroys: the list is
            untouched before the fence, every drain recorded exactly once, and the fence leaves exactly the survivors with no chunk freed twice;
            ClusterDeferredReclamationTests [VerifiesRule] — SingleVersion, pure-Transient and Versioned (the cleanup's drain) reclaimed at a runtime-less
            fence and not before; a drain between ticks reclaimed by the runtime's parallel and serial fences; a cluster refilled before the fence kept; a
            claim landing just before the seal keeping the cluster; a claim just after the seal landing in another cluster while the sealed one is freed;
            a mixed persistent + Transient archetype freeing both lockstep chunks; pure-Transient under the runtime's parallel fence; a clean close with a
            drain pending reopening from its summary without the cluster; a crash after the drained page was checkpointed reclaiming the cluster at the next
            open (red before the scan recorded it); the last two releases of 200 clusters on two threads all recorded; a cluster drained twice before one
            fence freed once; a throw mid-reclamation leaving nothing sealed (red without the unseal).
            NOT covered: the unseal of a cluster occupied without a claim (a load or a recovery sets such a slot; no fixture stages one at a fence), and an
            orphaned migrant's rollback emptying its destination

### CLUSTERWALK-02: The active-cluster list is one value, read count-first `[fatal]`
  invariant `(ActiveClusterIds, ActiveClusterCount)` is a PAIR. A reader acquires them in the order
            count → array; a writer releases them in the mirror order array → count. `count <= ids.Length` then holds for
            every reader, always.
  never loading the array before the count. That yields an array SHORTER than the count about to index it, and it needs no
        instruction reordering to fault — a plain interleaving suffices: read the length-16 array, let a concurrent spawn
        resize and bump the count to 17, read 17, index 16.
  never a call site OUTSIDE the fence window reading the pair directly. Every such reader goes through
        `ArchetypeClusterState.ReadActiveClusterList` — `TyphonRuntime.ReadActiveClusterList` now only delegates to it — because the
        sites that already loaded count-first were right by ACCIDENT and nothing stopped the next one from being written either way.
        The exceptions are named rather than implied, because "every one" was false when this clause was first written and a rule that
        overstates its reach gets discounted wholesale:
          reopen / rebuild — `RebuildCellState`, `RebuildSpatialStateFromData`, `RebuildClusterAabbs` and
            `DatabaseEngine.RebuildClusterEntityMapEntries` walk the pair directly and may, because they run at open or on the crash-rebuild
            path, with no concurrent writer in existence
          fence-phase passes — `DormancySweep`, `TransitionWakePendingToActive`, `RecomputeDirtyClusterAabbsSlice`,
            `DatabaseEngine.SyncTransientSegmentToActive` and `DatabaseEngine.BuildLegacyScanChangeList` likewise, because
            EW-01's window excludes user-thread structural mutation for the fence's duration. Note that `RecomputeDirtyClusterAabbsSlice` is a
            PARALLEL slice, not a serial pass: what makes it safe is the window, not single-threadedness, and it clamps its end to the live count anyway
        CORRECTED 2026-09-17: this clause was FALSE when first written, at `EcsQuery.ScanClusterSoa` and `EcsQuery.ScanPerArchetypeBTreeSelective`.
        Both read the pair directly with plain loads, re-reading the count every iteration, on a query path that is neither reopen/rebuild nor
        fence-phase — so neither exception covered them. Count-first is the safe ORDER and x64 does not reorder loads, so they could not fault there;
        on arm64 the two plain loads may be satisfied out of order and reach the (new count, old array) quadrant this rule exists to remove. Both now
        hoist one `ReadActiveClusterList` out of the loop. Three further sites were exempt but UNNAMED, which is the same failure in a quieter form:
        the list above was written from the sites the fixing commit happened to touch, not from an enumeration of every reader. The enumeration is
        mechanical — `grep -rn ActiveClusterIds src/Typhon.Engine` outside `ArchetypeClusterState.cs` must return only comments, this rule's named
        exceptions, and null-guards that never index (`EcsQuery.TryCountViaOccupancy` tests the field for null before calling the reader, which cannot
        tear) — and that is the check, not a reviewer's memory.
  enforce `AddToActiveList` publishes the GROWN ARRAY with `Volatile.Write`, then the count with `Volatile.Write` — TWO
          releases, and the first is not redundant. A reader that acquires the OLD count and loads the NEW array derives no
          ordering from the count release at all, yet it walks entries `Array.Copy` wrote with plain stores; that quadrant is
          reachable and the array release is the only thing ordering it. `Array.Resize` cannot carry it — the `ref` assignment
          inside it is a plain store — so the grow is written out by hand.
          CORRECTED 2026-09-17: this clause said the grown array is stored PLAINLY and that holding it in a local is what must
          not be done. Both were written against `Array.Resize`, where there is no local to hold; under the hand-written grow
          the local is REQUIRED and is safe because it is reassigned to the grown array. What must not be done is narrower
          than the old text claimed: caching the array ACROSS the resize and appending afterwards, which puts the append in the
          copy `Array.Resize` abandoned — the regression `be05c594` fixed, and the reason this shape is spelled out.
  scope: ArchetypeClusterState.AddToActiveList / RemoveFromActiveList (writer), ArchetypeClusterState.ReadActiveClusterList
         (the one reader) and its callers — TyphonRuntime.ReadActiveClusterList, which now only delegates, and through it the
         dormancy promote, the checkerboard promote and the dispatch capture in OnParallelQueryPrepare (the chunk-partition sites
         read that capture, never the pair: CD-02), plus EcsQuery.TryCountViaOccupancy, EcsQuery.ScanClusterSoa and
         EcsQuery.ScanPerArchetypeBTreeSelective (the last two hoist it out of their scan loop), ClusterEnumerator.Create and
         ClusterEnumerator.CreateScoped (reached from the PUBLIC ArchetypeAccessor.GetClusterEnumerator), TierClusterIndex,
         SnapshotWalker.NextCluster (a snapshot walk, once per step) and StatisticsRebuilder — the last two being the readers on a thread no tick phase
         bounds
  on_violation: `IndexOutOfRangeException` out of the parallel-query prepare, on a worker thread. LOUD, which is the only
                good thing about it.
  rationale: #582 face 2. It makes the pair CONSISTENT, not the walk SAFE: what makes the walk safe is CLUSTERWALK-01, which keeps
             every removal out of the tick.
  requires CLUSTERWALK-01 (same pair, the other hazard on it)
  verified: ActiveClusterListPublicationTests [VerifiesRule] — four DETERMINISTIC cases, not a stress loop. Racing for this
            does not work: a 40 000-add spin, about twelve resizes, landed inside the two-instruction window zero times in
            three runs, so a stress test would assert only that a safe order is safe. One case positively demonstrates the
            removed order producing `count > ids.Length` rather than merely asserting the new one does not.
            NOT covered by any of them: that the array publication is a RELEASE rather than a plain store. All four assert
            single-threaded observations after the fact — the element is present, the prior elements survived, the count is
            within the array — and every one of those holds identically whether the array is published by `Volatile.Write`
            or by `Array.Resize`'s plain `ref` assignment. The clause is upheld by the enforce text and by review, not by a
            test, because x64 gives the same answer either way and the quadrant it protects needs a weak model to observe.
            Reverting the hand-written grow to `Array.Resize` would leave all four cases green.

### CLUSTERWALK-04: A cluster walk never yields an entity its own transaction has destroyed, or a committed destroy has removed for its snapshot `[fatal][silent]`
  invariant ∀ transaction t, ∀ e ∈ t's pending destroys (Destroy, DestroyBatch, DestroyBulk, a cascade), ∀ enumerator E created through t
            (ArchetypeAccessor.GetClusterEnumerator, EntityAccessor.GetClusterEnumerator — every overload, TickContext ranges and realms included),
            ∀ cluster c that E.MoveNext reaches after the destroy while e holds slot s of c:
              s ∉ c.OccupancyBits ∧ s ∉ c.ActiveBits(k) ∀k ∧ c.LiveCount = popcount(c.OccupancyBits) ∧ c.IsFull tests the same word,
              and MoveNext yields no cluster whose occupancy minus t's own destroys is 0 (the non-empty guarantee holds on that word)
            in every storage mode — SingleVersion, Transient, Versioned, mixed — as t's point access (IsAlive / Open / OpenMut / TryOpen) and its
            EcsQuery paths (QENABLE-01) already treat e. ClusterRef.Set refuses s, as OpenMut does
  invariant the same holds for a spatial cluster query made through t (`t.ClusterSpatialQuery<T>()`: AABB, Radius, CountRadius, ForEachInRadius): no hit,
            no count for e. The engine form (`dbe.ClusterSpatialQuery<T>()`) is bound to no transaction and sees none's pending work — it returns e
            until the destroy commits, by design, and its documentation names that risk and the transaction form as the alternative
  invariant scope is t's OWN pending destroys: through any other transaction or accessor an uncommitted destroy hides nothing (VIS-09). A walk through t
            yields no entity t spawned and has not published: the raw walk is committed HEAD minus own destroys, not read-your-own-writes (point
            access and EcsQuery see own spawns)
  invariant ANOTHER transaction's destroy past its commit point but not yet published (the slot still occupied: its bit is cleared only when the publish
            releases it, after that commit's components and spawns) is absent from a walk whose accessor's TSN is at or above its stamp — as from that
            accessor's point access, which answers "gone" from the commit point through the owner's card (#1496). The walker reads the cluster's
            pending-death count (raised in PREPARE, lowered after the slot is hidden) by acquire BEFORE the occupancy word; non-zero, each occupied slot is
            confirmed against its EntityMap record (gone, or its died stamp at or below TSN, hides it) and a slot whose id already reads 0 is hidden. A
            destroy prepared after that read has a stamp above any snapshot taken before it: not dead to the walk. Only destroys are judged: a published
            spawn the snapshot predates is still yielded (committed HEAD). An engine walk (no accessor) has no TSN and reads HEAD
  note the occupancy word is taken at MoveNext, the ids are read when the consumer asks: a slot released AFTER MoveNext by a concurrent commit (its destroy
            not yet committed then, so alive to the walk) reads as Entity.Null from GetEntityId / EntityIds — SingleVersion data promises no isolation
            (VIS-09) and the walk does not re-validate per entity. A consumer that may run beside commits skips a null id
  invariant the word is taken per cluster at MoveNext: a ClusterRef's OccupancyBits / ActiveBits / LiveCount / IsFull read the value MoveNext computed. A
            destroy t makes while a cluster is current applies from the next MoveNext of the same walk (the enumerator re-reads t's destroy count per
            cluster — OwnDestroyFilter.Apply, the one check every walker above shares)
  invariant a hidden slot is the slot e holds NOW: every candidate is confirmed by the EntityId the slot holds being one of t's pending destroys (a slot
            another transaction's committed destroy released and a spawn reused is not hidden), and t's located slots are keyed by
            ArchetypeClusterState.SlotMoveEpoch, which DatabaseEngine.ExecuteMigrations — the only path moving a live entity between slots — bumps per
            slice, so a destroy whose entity moved is located again
  enforce cost: t with no pending destroy — a null test and a count compare per cluster, no lookup, nothing per entity; a walk through a non-transaction
          accessor — one null test per cluster. Plus, for any walk with an accessor, one acquire load per cluster of the archetype's pending-death total
          (ArchetypeClusterState.PendingDeathsTotal, a padded line every walk keeps hot; raised before a cluster's count, lowered after it, so zero means
          every cluster count is zero); only while it is non-zero the cluster's own count (three dependent loads into the slot-word blocks), and only
          while a destroy is in flight in that cluster one EntityMap lookup per occupied slot. Otherwise one bit test per cluster (OwnDestroyedSlots' per-cluster filter), a small open-addressed
          table probe only in a cluster holding an own destroy, one HashSet probe per candidate slot — never per yielded entity. Slots are located lazily,
          one EntityMap lookup per destroy per (transaction, archetype, move epoch); Destroy itself adds one list append
  never the engine's in-place bookkeeping reads the masked word: ClusterRef.MarkDirty, ClusterRef.SpatialWriteChangesKeys and
        ClusterEnumerator.MarkCurrentDirty read the raw occupancy — a span write into an own-destroyed slot whose destroy is rolled back must still reach
        the dirty bitmap and the index (IX-07)
  scope: OwnDestroyFilter.Apply, OwnDestroyFilter.ReadOccupancy, EntityAccessor.IsDestroyedAtSnapshot, EntityRecordHeader.IsDeadAt,
         ArchetypeClusterState.PendingDeaths, ArchetypeClusterState.PendingDeathsTotal, ArchetypeClusterState.AddPendingDeath, EntityAccessor.OwnDestroyCount, EntityAccessor.OwnDestroyedSlotsFor, AabbClusterEnumerator.OpenOccupancy,
         ClusterSpatialQueryExtensions.ClusterSpatialQuery, ClusterEnumerator.MoveNext, ClusterEnumerator.Current, ClusterEnumerator.Create, ClusterEnumerator.CreateScoped,
         ClusterRef.OccupancyBits, ClusterRef.ActiveBits, ClusterRef.LiveCount, ClusterRef.IsFull, ClusterRef.Set, ClusterRef.MarkDirty,
         ClusterRef.SpatialWriteChangesKeys, ClusterEnumerator.MarkCurrentDirty, ArchetypeAccessor.GetClusterEnumerator,
         EntityAccessor.GetClusterEnumerator, Transaction.Destroy, Transaction.DestroyBatch, Transaction.DestroyBulk, Transaction.DestroyInternal,
         Transaction.AddPendingDestroy, Transaction.OwnDestroyedSlotsFor, Transaction.CleanupEcsState, OwnDestroyedSlots.Unhidden,
         ArchetypeClusterState.SlotMoveEpoch, DatabaseEngine.ExecuteMigrations, SnapshotWalker.ReadRows, SnapshotWalker.NextGatherBatch
  on_violation: one transaction gives two answers about one entity. OpenMut on what the walk chose throws and aborts the tick (SWG LairLife, tick 137 260,
                #1482); a TryOpen or an in-place ClusterRef write acts silently on a dead entity — a write into a slot about to be released, children
                spawned for a dead parent, a double count
  rationale: VIS-09 clears the bit at PUBLISH, so the raw word cannot carry an uncommitted destroy; the transaction subtracts its own. A per-entity filter
             (EcsQuery's HashSet probe) would put a lookup on every entity of the hottest loop in the engine; a mask maintained at Destroy would add a lookup
             to DestroyBulk and go stale on a fence move or a slot reuse
  requires VIS-09, CLUSTERWALK-01
  verified: ClusterWalkOwnDestroyTests [VerifiesRule] — SingleVersion / Transient / Versioned / mixed: own destroy absent (OccupancyBits, ActiveBits,
            LiveCount), an emptied cluster skipped, DestroyBatch, cascade, a destroy made mid-walk, all 8 entry points, a system's side transaction (the
            crash shape), a destroy moved by the fence before the walk, ClusterRef.Set refused on the slot, MarkDirty still marking it, the transaction's
            spatial query (AABB, Radius, ForEachInRadius, CountRadius, a destroy made mid-query) against the engine's; scope: another
            transaction's walk still yields, commit, rollback, own spawn not yielded, a slot reused after another transaction's destroy still yielded.
            Another transaction's destroy past its commit point (#1496), staged with CommitAfterAppendProbe so the slot is provably still occupied:
            AnotherTransactionsDestroyPastItsCommitPoint_IsAbsentFromAWalkThatCannotOpenIt (all four storages) and
            ..._IsAbsentFromTheTransactionsSpatialQuery (every shape) — all eight red when the pending-death count is not read; and its other side, in the
            same staged windows: AnOlderReader_StillWalksAnotherTransactionsDestroyPastItsCommitPoint (red when the stamp is not judged against the TSN)
            and ADestroyPreparedButNotCommitted_IsStillWalked (CommitBeforeAppendProbe: count raised, no card — red when an owner without a card is
            read as dead); "hide every occupied slot of a counted cluster" reddens both.
            Mutant_AWalkThatIgnoresTheOwnDestroy_IsRejected [RuleMutant]
  note the release zeroes the slot's id on purpose: it is the "released since" signal FkReverseLookup, the index range scan (Transaction.cs, whose key
            re-check would otherwise accept a released slot whose old bytes still match) and the migration geometry check read. Pinned by
            ASlotReleasedAfterMoveNext_ReadsAsNullNotAsAnotherEntity (single-threaded: MoveNext, a committed destroy, then the read).
  NOT covered, and not guaranteed: a migration between a destroy's PREPARE and its publish. The count stays on the cluster PREPARE found (the record
            moves, the count does not), so the destination cluster reads zero while holding a committed-dead entity, and a walk there would yield it. Only
            a spatial archetype migrates, at the fence, and EW-02 confines its writes to systems, whose commits end before the fence — so no compliant
            application reaches it; EcsQuery's snapshot gate has the same dependence
  NOT covered: a fence migration DURING a walk (outside the contract: a walk during the fence window is excluded, CLUSTERWALK-01 note)

### WALK-01: A snapshot walk yields every entity visible at its snapshot exactly once, across any number of tick fences `[fatal][silent]`
  invariant ∀ walk W = Transaction.Walk<TArch>() of transaction T, ∀ entity e of TArch visible at T's snapshot and present for W's whole length, not
            destroyed by T: W yields e exactly once, however many fences run between or during its steps; an entity spawned or destroyed by another
            transaction during W may or may not be yielded on a SingleVersion or Transient archetype, which promise no snapshot, and is decided by the
            snapshot on one with a Versioned component (VIS-08, VIS-09). T's own pending spawns are never yielded, nor its own pending destroys
            (CLUSTERWALK-04)
  invariant on an archetype without a spatial index the walk is in cluster order. The fence never moves its entities between clusters — every
            migration (a cell crossing, a relocation, a repair) is queued against a spatial grid — and only compacts the active list (the reclamation,
            CLUSTERWALK-03) and reissues the chunks it frees. The walk keeps a bitmap of the chunk ids it visited, starts its search over when
            ArchetypeClusterState.ReclaimGeneration moved (the compaction, and RemoveFromActiveList, bump it; appends do not), and passes over a
            visited id: a reissued one holds only entities spawned after the walk began
  invariant on a spatial archetype the walk is in entity-map order (EMAP-02 across fills: RawValuePagedHashMap.FillFrom): an entity keeps its key and
            its bucket wherever the fence moves it. Each batch's columns are gathered from the slots its records name, resolved again when a fence ran
            since the batch's fill
  invariant a step never starts while a fence runs on another thread (ExclusiveWindow.IsOpen, waited out with the scope suspended), and a step a fence
            overlapped is read again (ExclusiveWindow.ReadToken, ReadOverlapped): the reclamation compacts the list in place and frees chunks, and
            a read that straddles it can see half of it
  scope: Transaction.Walk, ArchetypeWalk, WalkBatch, SnapshotWalker, ArchetypeClusterState.ReclaimGeneration, ArchetypeClusterState.RemoveFromActiveList,
         ArchetypeClusterState.DrainPendingClusterFinalizations, ExclusiveWindow.ReadToken, ExclusiveWindow.ReadOverlapped
  on_violation: an off-tick walk — an audit, an export, a migration — spans hundreds of fences on a live server. Kept in cluster order across a
                migration it meets an entity twice (moved into a cluster it had not reached) or never (moved into one it had passed); kept at its list
                position across a reclamation it skips the clusters that slid back under it. Silent: every count is plausible
  rationale: the fence's migrations move live entities, so per-entity knowledge is the only exact answer on a spatial archetype; the entity map has it
             at about foreach's cost per entity. A migration log consumed by live walks would keep the cluster order there too, for fence machinery no
             walk needs yet (decided 2026-11-02, design/Ecs/EntityClusters/13-snapshot-walks.md)
  requires CLUSTERWALK-02, CLUSTERWALK-03, CLUSTERWALK-04, EMAP-02, VIS-08, VIS-09
  verified: TransactionWalkTests.AReclamationBetweenSteps_LosesAndRepeatsNothing [VerifiesRule] — clusters the walk visited and clusters it had not,
            emptied and reclaimed between two steps, their chunk ids reissued: every entity present throughout yielded once;
            Mutant_AWalkThatKeepsItsPositionAcrossAReclamation_IsRejected [RuleMutant]. AMigrationBetweenSteps_LosesAndRepeatsNothing [VerifiesRule]
            — the entities the walk saw and as many it had not moved to a corner cell and migrated by the fence between two steps: each yielded
            once, with its own values; Mutant_ASpatialWalkInClusterOrder_IsRejected [RuleMutant]. AFenceDuringAStep_RedoesIt — a fence run while a
            step reads makes it read again. StreamingFieldForeachTests.AReclamationDuringTheLoop_LosesAndRepeatsNothing [VerifiesRule] — the same
            on a field query's stream, both paths

### WALK-02: A field query's stream yields the matches at its snapshot; a walk filtered to the index's clusters still reads every cluster changed above it `[fatal][silent]`
  invariant ∀ foreach over Query<TArch>().WhereField(p) in transaction T: the entities yielded are Execute()'s for the same query in T — p evaluated
            at T's snapshot, the enabled gate (QENABLE-01), T's own pending spawns that match, T's own destroys hidden — each once (WALK-01). One
            difference, and it is Execute()'s gap: on the selective plan a SingleVersion entity written since the last fence whose new value matches
            while its tree key has not moved yet (QFENCE-01) is yielded when its cluster is read for another candidate, where Execute() misses it
  invariant when the planner picks the index (Path A), the walk reads the clusters the tree's range named (SnapshotWalker.CandidateClusters, read
            when the archetype's walk opens) and, whatever the tree said, every cluster with a pending destroy, a death or an update above the
            snapshot: a change folds its cluster's watermark before it moves or removes the entity's entries (#1347, VIS-12), so an entity matching
            at the snapshot that the tree no longer holds at a matching key is in such a cluster. On the full scan the walk prunes by the zone maps
            at each cluster (SnapshotWalker.ClusterFilter), with the same admission for a cluster changed above the snapshot
  invariant every predicate is evaluated on every row read, the indexed one included: between two batches a fence may reclaim a cluster and
            reissue its chunk id, and the tree's verdict on a slot then names another entity. A row whose Versioned component has no value at the
            snapshot (first supplied after it) never matches
  invariant a spatial archetype's matches are collected whole, as Execute() collects them (its entities change cluster at fences, WALK-01)
  invariant an archetype that carries the predicate's component with no index for it throws before the loop yields anything, as Execute() throws
            before it returns
  scope: EcsQuery.GetFieldEnumerator, EcsQuery.FillFieldBatch, EcsQuery.NextFieldArchetype, EcsQuery.EmitFieldMatches,
         EcsQuery.CollectCandidateClusters, EcsQuery.ZoneMapFilter, SnapshotWalker.CandidateClusters, SnapshotWalker.ClusterFilter,
         SnapshotWalker.ReservedRows
  on_violation: a stream that skips a changed cluster drops, silently, the entities a concurrent update moved out of the range or a destroy removed
                from the tree after the reader's snapshot; one that trusts the tree across a reissued chunk id yields entities that do not match
  requires WALK-01, VIS-12, QENABLE-01
  verified: StreamingFieldForeachTests.AFieldWalk_YieldsTheSnapshotsMatches_ChangedBeforeAndDuringTheLoop [VerifiesRule] — rows moved out of the
            range, destroyed, moved in and spawned after the snapshot, on every path: before the loop (the selective plan's candidates are taken
            after them, the update watermark admits the emptied cluster), and between two batches (after the candidates are taken);
            Mutant_ACandidateWalkThatSkipsChangedClusters_IsRejected [RuleMutant]. AClusterEmptiedByDestroysAfterTheSnapshot_IsStillRead
            [VerifiesRule] — the died watermark alone admits a cluster with no candidate left; Mutant_ACandidateWalkThatSkipsAClusterOfDestroys_
            IsRejected [RuleMutant]. The pending-destroy term is not exercised by a test. AFieldWalk_YieldsWhatExecuteReturns,
            OwnWrites_AndAWhereLambda_MatchExecute, TheEnabledGate_MatchesExecute (its non-exact half too), ASpatialArchetype_MatchesExecute,
            AComponentSuppliedAfterTheSnapshot_DoesNotMatch — the stream against Execute(), the planner's own path included.
            ANarrowRange_ReadsOnlyTheClustersThatCanHoldIt — both plans prune

## Module: CLUSTERVIS — The per-cluster MVCC visibility summary (H1)

A cluster carries two watermarks, `ClusterMaxBorn` and `ClusterMaxDied` — in its in-memory entry beside its claim word and
pending-death count, one 32-byte entry a cluster in fixed blocks (`ArchetypeClusterState.SlotWords`) — and
`IsClusterFullyVisibleAt(c, txTsn)` is
true only when a reader at `txTsn` may skip the per-entity `EntityMap` probe for that whole cluster. It is a conservative
approximation: false is always safe and merely slower. Its consumers differ in what a wrong TRUE costs them — `EcsQuery`'s
SoA and Path-A scans keep a per-entity probe, so a bad grant only loses performance, while `EcsQuery.TryCountViaOccupancy`
popcounts the occupancy word on the strength of the grant alone and has nothing to catch it.

### CLUSTERVIS-01: The watermark is folded before the store that publishes the slot `[fatal][silent]`
  invariant at every instant a slot's occupancy bit is observable as SET, the cluster's summary already bounds the entity
            occupying it
  never publishing the bit before the fold: a reader would see the bit paired with a maximum that predates the entity. The
        claim folds the claimer's TSN; a spawn's publish folds its stamp first (`PublishReservedSlot`); recovery, the open's
        rebuild and a migration publish after the claim's fold (`PublishClaimedSlot`).
  enforce `NoteClusterBorn` runs inside the claim, ahead of every publish of the bit; `NoteClusterDied` runs ahead of
          `ReleaseSlot`'s clear. The reader's half is the mirror — acquire-read the occupancy word, THEN the watermarks.
  enforce a FRESHLY allocated cluster is left at `VisibilityUnknown` by the claim and established by the caller once the
          slot has contents. The two directions need opposite treatment: for an existing cluster the hazard is an OLDER
          reader (fix: raise before publishing), for a fresh one it is a NEWER reader seeing a bit whose EntityId tail and
          EntityMap record do not exist yet (fix: deny until established). Establishing from the sentinel is sound ONLY on a
          fresh cluster, which holds exactly one entity, so the value is exact.
  enforce `ResetClusterVisibility` runs at every site that frees a cluster chunk, before the id can be recycled. Chunk ids
          come from a free list, so without it a "fresh" cluster inherits the previous occupant's watermarks and the clause
          above silently does nothing.
  enforce both folds are `Interlocked` on the word. Concurrent claimants fold into the same cluster (#708: Transient spawns
          commit concurrently). The word lives in a fixed block that never moves, and a new block is release-stored with
          every born watermark at `VisibilityUnknown`; until 2026-10-12 the watermarks were arrays grown by copy, and a fold
          had to re-read the array after its CAS or land in a copy a grower was replacing.
  scope: ArchetypeClusterState.NoteClusterBorn, ArchetypeClusterState.NoteClusterDied, ArchetypeClusterState.ClaimSlot,
         ArchetypeClusterState.ClaimSlotInCell, ArchetypeClusterState.ResetClusterVisibility,
         ArchetypeClusterState.IsClusterFullyVisibleAt, ArchetypeClusterState.WatermarksVisibleAt, ArchetypeClusterState.SlotWords,
         ArchetypeClusterState.PublishClaimedSlot, ArchetypeClusterState.PublishReservedSlot,
         ArchetypeClusterState.FreeClusterHead, ArchetypeClusterState.ClaimSlotHeadReadProbe
  on_violation: `Count()` returns a number no scan agrees with, and the scans emit an entity that does not exist at the
                reader's snapshot. Silent both ways — every value looks plausible.
  rationale: found in review, not by tests. 5 300 tests pass with the fold on either side of the publish, because both
             states are momentary and both settle correct.
  enforce a claim resolves FreeClusterHead ONCE and uses the value it read. Re-resolving it lets a peer that filled the
          cluster store -1 between the two reads, and the loser claims into cluster -1 (#842) — which reaches the fold as a
          negative id, and reached it for weeks as an IndexOutOfRangeException that read as a grow failure (#807).
          NoteClusterBorn rejects a negative id by name so the next occurrence accuses the caller rather than the array.
  verified: ClusterVisibilitySummaryIntegrityTests.ClaimingASlot_BoundsTheClusterBeforeItPublishesTheOccupancyBit
            [VerifiesRule] — calls the claim and reads the summary with NOTHING in between, so the ordering is asserted
            single-threaded instead of raced for. Move the fold back to the caller and it fails every run, together with the
            from-scratch audit in the same fixture. AFoldAfterThePublishingStore_IsRejected [RuleMutant] drives that same
            assertion helper with the state a caller-side fold leaves and requires it to reject — the rule had a verifier and
            no mutant until then, which is the one shape the coverage audit cannot distinguish from real cover.
            APeerEmptyingTheFreeClusterHead_DoesNotMakeTheClaimResolveItTwice pins the single-read clause through
            ClaimSlotHeadReadProbe, which performs the peer's store at the vulnerable instant: raced, the defect reproduced
            about 3 times in 40, a rate at which a green run is not evidence. ANegativeClusterId_IsRejectedByName pins the
            message, since its whole value is naming the cause.

### CLUSTERVIS-02: A tombstone that keeps its occupancy bit must deny the gate outright `[fatal][silent]`
  invariant a cluster holding a slot whose entity is dead while its bit is still set never reports fully-visible
  never folding a real `DiedTSN` at a site that does not clear the bit. The died watermark's entire argument is that a
        reader past the last death is exact BECAUSE occupancy already reflects it; where the bit survives, that is false and
        every reader past that TSN is granted over a tombstone.
  enforce the two sites in that shape — WAL replay (`RecoveryApplier.ApplyDestroyToExisting`, whose cleanup is deferred to
          the orphan sweep) and cluster migration (which sets a dst bit and releases only the src slot) — fold
          `VisibilityUnknown`, restoring the permanent deny the pre-#722 sticky flag gave for free.
  scope: RecoveryApplier.ApplyDestroyToExisting, DatabaseEngine.ExecuteMigrations, ArchetypeClusterState.NoteClusterDied
  on_violation: permanent over-count after any recovery that replays a below-frontier destroy; `Count()` returns N+1 while
                the scan returns N.
  rationale: #722 replaced a sticky "has anything ever died here" bit with a recovering maximum, which is the point — a
             churning archetype used to latch onto the per-entity probe forever. The cost is that "the bit is cleared at
             destroy" became load-bearing for every caller, and two callers never held it.
  requires CLUSTERVIS-01 (same summary, the publication half)

### CLUSTERVIS-03: A clean open establishes the summary of every active cluster, never below a birth on disk `[fatal][silent]`
  invariant after a clean open (the last close persisted the TSN counter, and no recovery is forced), before the first transaction,
            every active cluster's born watermark is established — not `VisibilityUnknown` — at a value no birth on disk exceeds
  never leaving a cleanly reopened cluster unknown until a spawn lands in it: the gate then denies it, and every snapshot
        scan of the session (`ScanClusterSoa`, `tx.Walk`'s cluster path, a broad `WhereField`) probes the EntityMap per
        entity. Measured: `tx.Walk` on Versioned read 3.4× the pages of an unversioned walk after a clean reopen (#1574).
  never seeding after an unclean close: the TSN counter is persisted only by a clean close and a recovery's seal, so an
        unclean close with no WAL to replay — not a crash open — reopens with a counter below the births its checkpoints
        wrote, and a seed from it grants a cluster to snapshots that predate some of its entities: `Count()`'s popcount
        and the scans count them while a point read hides them.
  enforce the crash open's rebuild seeds 0 per cluster as it walks the occupancy (`RebuildClusterEntityMapEntries`), and
          so does the migration's re-placement, since both rewrite every record with `BornTSN = 0`. A clean open walks
          nothing and keeps the records it loaded, so it seeds every active cluster with the TSN counter the close
          persisted (`EstablishVisibilityAfterCleanOpen`, gated on `_cleanShutdownAtOpen && !ForcedCrashRecoveryAtOpen`):
          every birth on disk is at or below it, every snapshot of the new session above it. The died watermark stays 0,
          because no occupancy bit on disk names a dead entity: a destroy clears its bit at publish (VIS-09's hide, or the
          release), and a replayed destroy releases its slot (#1251). Any other open leaves the summary to its own sites.
  scope: ArchetypeClusterState.EstablishVisibilityAfterCleanOpen, DatabaseEngine.RebuildEntityMapsFromPersistedData
  on_violation: left unknown, no wrong result but a Versioned snapshot scan reads the EntityMap for every entity of every
                cluster no spawn has touched since the open; seeded after an unclean close, `Count()` and the scans
                disagree with a point read, silently.
  verified: ClusterVisibilitySummaryIntegrityTests.ACleanReopen_EstablishesEveryActiveCluster_AndStaysExact
            [VerifiesRule] — also shows the grant is exact: two entities destroyed before the close are neither counted
            by the popcount nor emitted by the scan. ACleanOpenLeavingTheSummaryUnknown_IsRejected [RuleMutant].
            AnUncleanReopen_LeavesTheSummaryToItsSites [VerifiesRule] — an unclean close without WAL segments: no cluster
            is seeded.
  requires CLUSTERVIS-01, CLUSTERVIS-02

---

## Module: DIRTY — Dirty bitmaps track published-entity mutations

Two bitmaps drive the tick fence: `ComponentTable.DirtyBitmap`, keyed by content chunk id, and
`ArchetypeClusterState.ClusterDirtyBitmap`, keyed `clusterChunkId * 64 + slotIndex`. Both answer one question — *which
already-published entities did this tick mutate?* — and both feed the same two consumers: WAL emission at the fence, and
change-filtered system dispatch.

A **spawn is not a mutation** for this purpose, and `PublishSpawns` says so where it publishes: *"We do NOT set
ClusterDirtyBitmap here — that bitmap tracks write mutations for change-filtered dispatch, same as per-ComponentTable
DirtyBitmap (which is also not set during PlaceSpawns for non-cluster SV entities)."* A spawn's bytes reach disk by a
different route — page-level dirty marks and the checkpoint under TickFence discipline, its own CM-06 Slot record under
Commit discipline.

### DIRTY-01: A spawn sets no dirty bit, in either bitmap `[fatal]` `[silent]`
  invariant ∀ entity e spawned in transaction T: at commit(T), e contributes no bit to `ComponentTable.DirtyBitmap` nor
            to `ClusterDirtyBitmap` — including when T also WRITES e before committing
  never marking a spawn-staging chunk id dirty. Until `PlaceSpawns` places it in PREPARE, a spawned entity has no cluster slot
        — which is why the write lands on the pre-publish branch in the first place — so there is no correct bit to set,
        not merely an inconvenient one.
  scope: EntityAccessor.WriteEcsComponentData, Transaction.PlaceSpawns, DatabaseEngine.ProcessTableFence
  on_violation: a SingleVersion staging chunk reaches the fence, which reads the entity PK from its overhead and gets 0 —
                the PK is stamped into a staging chunk only for TRANSIENT slots, while `EntityPKOverheadSize` is 8 for
                every non-Versioned component. Routing id 0 is reserved and never assigned, so `GetMetaByRouting` returns
                null and the fence throws. In Release the scheduler swallows it: measured over 55 s with every tick
                poisoned — 6,602 fence exceptions, 6,602 leaked `UnitOfWork` objects (1:1 with poisoned ticks), 321 MB of
                WAL across 5 unrecycled segments, and `CurrentTickNumber` frozen at 0, because the throw escapes before
                the counter's only mutation. Systems keep running and the timer keeps firing; the whole Fence DAG is
                skipped. The engine neither crashes nor blocks — its clock stops while it burns CPU and disk (#837). A
                TRANSIENT staging chunk fails differently and just as hard: its PK IS stamped, so it survives the fence
                and reaches the change-filtered dispatch scan, which calls `ComponentSegment.CreateChunkAccessor()` —
                null on a Transient table, which builds only its transient segments.
  note: this rule constrains PRODUCERS. `ProcessTableFence` now skips a zero-PK chunk rather than dereferencing routing
        id 0 — matching what the cluster walker already did for an unoccupied slot — so a future producer degrades to a
        dropped fence record instead of a frozen clock. That guard is defence in depth, not a substitute: a zero PK in
        that bitmap still means someone violated this rule.
  rationale: nothing is lost by withholding the bit. Under TickFence discipline a spawn's SingleVersion values are
             checkpoint-durable BY DESIGN and were never WAL-logged at the fence anyway; under Commit discipline the
             spawn's own CM-06 Slot record carries them, built from the staging chunk AFTER the in-place write, because
             own-spawns deliberately skip write staging (#713). Index entries are inserted by `PublishSpawns` itself
             from the same final bytes.
  verified: SpawnThenWriteFenceTests.OwnSpawnWrite_LeavesTheTableDirtyBitmapClean [VerifiesRule] — asserts the bitmap
            directly rather than inferring it from the absence of a crash, with
            SpawnThenWrite_EveryTick_LeavesTheRuntimeClockAdvancing covering the symptom that made this expensive: the
            clock, not the exception.

---

## Module: STAGE — Where a spawned entity's bytes live before it is published

A spawned entity has no address until `PlaceSpawns` claims its cluster slot at commit (PREPARE, VIS-08), so its component payloads need
somewhere to sit in the meantime. Which "somewhere" is not a free choice: it decides whether the payload can ever be
reclaimed.

### STAGE-01: A cluster-backed non-Versioned spawn allocates no content chunk `[fatal]` `[silent]`
  invariant ∀ entity e spawned into a cluster-eligible archetype, ∀ slot s of e with StorageMode ∈ {SingleVersion,
            Transient}: the spawn allocates no chunk in `ComponentTable.ComponentSegment` nor in
            `TransientComponentSegment` for s — the payload is staged in the transaction's `SpawnStagingArena` and its
            durable home is the cluster slot
  never a pre-publish location is dereferenced as a content chunk id without first asking the slot's storage mode. The
        two address spaces are both `int` and both use 0 for "none", so a site that skips the question reads an
        unrelated chunk and reports no error.
  never allocating a content chunk whose id no persisted record can hold. The `ClusterEntityRecord` is `19 + 4×V` bytes:
        header, `ClusterChunkId`, `SlotIndex`, and one `CompRevFirstChunkId` per VERSIONED slot. There is no field a
        SingleVersion or Transient content-chunk id could occupy — that is a structural impossibility, not an omission.
  scope: Transaction.SpawnInternal, Transaction.SpawnBatch, Transaction.SpawnBatchAllocate, Transaction.SpawnBatchWriteAll,
         Transaction.PlaceSpawns, Transaction.CleanupEcsState, Transaction.SpawnSlotLocation, Transaction.ResolveEntity,
         EntityAccessor.ResolveSpawnAwarePayload, EntityAccessor.ShadowIndexedFields, EntityRefMut.WriteRef,
         EcsQuery.CollectPendingSpawnsFull, SpawnStagingArena, DeferredCleanupManager.ReleaseCollectionBuffers
  on_violation: the chunk becomes unreachable the instant `PlaceSpawns` copies the payload into the cluster, and
                nothing frees it — every free site is gated on rollback or on Versioned. The file then grows with
                CUMULATIVE spawns rather than live entities. Measured in a demo soak before the fix: 491,930
                `Bullet` chunks against ~1,200 live shots, 900,096 `Pos` chunks against ~20,200 live entities, and a
                282 MB data file holding ~1.8 MB of live entity bytes — a 160× gap that only grew (#839). Silent: every
                read returns correct data, because the authoritative copy is in the cluster the whole time.
  note: VERSIONED is excluded and must stay excluded. There the same chunk becomes `elements[0].ComponentChunkId`, the
        first revision's content, and the cluster slot is a HEAD cache over the chain rather than its owner — an MVCC
        point read at an older TSN walks the chain, so that chunk is live data and is correctly reclaimed with the
        chain. A fix that generalised to Versioned would silently discard history.
  note: the arena's blocks are appended, never reallocated, because a write returns a `ref` into a staged payload and
        spawn-spawn-write is ordinary usage — it is what `SpawnBatch` does. The `_commitStagingBuffer` next door does
        realloc and documents that its refs die on growth; that contract is acceptable there and not here.
  verified: ClusterSpawnChunkTests.SpawnDestroyChurn_DoesNotGrowTheSegments [VerifiesRule] — spawns and destroys a batch
            repeatedly and requires the chunk count to track LIVE entities. Before the fix, four rounds of 32 left 129
            chunks behind with zero entities alive; the count is the defect, so the count is what it asserts.
            ClusterSpawnChunkTests.VersionedSpawn_StillAllocatesItsRevisionContentChunk is the guard on the note above.

### STAGE-02: A Versioned component the spawn does not supply is ABSENT, not zeroed `[fatal]` `[silent]`
  invariant ∀ entity e spawned into a cluster-eligible archetype, ∀ slot s of e with StorageMode = Versioned that the
            spawn does not supply a value for: no content chunk and no revision chain are allocated for (e, s), the
            record's `CompRevFirstChunkId[vi(s)]` stays 0, and e's EnabledBits bit for s stays clear
  invariant absence and disabled are DISTINCT persisted states, both derivable from the record alone:
            (bit set, root ≠ 0) = present; (bit clear, root ≠ 0) = supplied then disabled, value retained;
            (bit clear, root = 0) = never supplied. No fourth field is needed and none may be added.
  never deriving one of those two signals from the other. `enabled ⟺ root ≠ 0` re-enables a component the caller
        disabled; `root = 0 ⟹ defect` warns on every partial spawn.
  never inventing a value for an unsupplied component — neither the previous occupant's bytes nor zero. `Enable(comp)`
        must refuse, because it has no value to enable; `Enable(comp, in value)` is the way to supply one mid-life.
  scope: EntityRefMut.Enable, EntityRef.IsVersionedSlotAbsent, EntityRef.ReadRaw, Transaction.CreateVersionedContentAndWrite,
         Transaction.AllocateVersionedSlotContent, Transaction.PublishNewVersionedChainRoots,
         Transaction.SpawnBatchAllocate, Transaction.SpawnBatchWriteAll, Transaction.PlaceSpawns,
         ArchetypeClusterState.RebuildVersionedHeadFromChain, VersionedHeadRebuildSkips, DatabaseEngine.RebuildClusterFromChains,
         DatabaseEngine.CapturePreMigrationEnabledBits
  on_violation: the slot's storage is a RECYCLED chunk, so enabling an unsupplied component serves whatever a destroyed
                entity last committed there — one live entity reading another's data through the ordinary public API
                (#845). Silent in the worst way: the values are well-formed and plausible, and a fixture that happens to
                get a fresh chunk reads zero and passes, which is why the old contract's own tests asserted
                zero-initialisation and held for the entire period the leak existed.
  note: this REVERSES design decision #14, which specified zero-init for unsupplied components. That decision bought a
        real property — every declared component always readable — but the property was false: the zero it promised was
        never written, so what it actually guaranteed was that the read would not fault, not that the bytes were zero.
        Absence is the state the engine could not previously express; `RebuildClusterFromChains` already assumed it
        (`DatabaseEngine.cs`, "a Versioned slot with no chain head for this entity genuinely carries no component").
  note: the migrating-open rebuild (`RebuildClusterFromChains`) re-places every entity and used to set a Versioned slot's
        bit from `head ≠ 0` — the forbidden derivation, re-enabling every disabled component on each schema migration
        (#846). It now takes presence from the head and the bit from the PRE-MIGRATION RECORD, snapshotted from the old
        EntityMap before the migration replaces it (`CapturePreMigrationEnabledBits`), read at the record size of the
        PERSISTED Versioned slot count. The record is the authority; the old cluster's bits are the fallback.
  note: the migration rebuild loads the pre-migration cluster for EVERY migrating archetype (SCHEMA-12), at the geometry
        the persisted catalog records, and takes each slot's enabled bit from the pre-migration record (#1394). The
        snapshot keeps every entry, so a missing one means unknown, never all-enabled. Residual: when the old EntityMap
        cannot be loaded on an open where a torn page is possible (anywhere else that refuses the open, R11), or an
        entity's entry was lost to a torn page, the rebuild falls back to the old cluster's bits, and for an entity found
        only through a chain head (SCHEMA-12) to `head ≠ 0`.
  note: publication of a chain root created mid-life rides in `FlushPendingEnableDisable`'s existing record round trip.
        That relies on a coupling worth stating: supplying a value REQUIRES enabling, because `Write` is gated by the
        same EnabledBits as `Read`, so a mid-life creation cannot occur without a pending enable to carry its root.
  note: the pending-spawn case must record the allocation in the `SpawnEntry`, not through the live-entity path.
        `PlaceSpawns` writes `CompRevFirstChunkId` unconditionally from `entry.Rev[slot]`, so a root published any
        other way is clobbered by a still-zero entry and the value is lost at commit with no error.
  verified: UnsuppliedComponentPayloadTests.Versioned_EnablingANeverSuppliedComponent_IsRefused [VerifiesRule] — the
            refusal itself, decided from the record's root and the resolved location, so it does not depend on what the
            slot's bytes hold. The RECYCLE (spawn a pattern, destroy, drain, re-spawn omitting the component) is what
            makes the old defect observable, and it is Versioned_EnableWithAValue_SuppliesAndEnables and the
            SingleVersion sibling that actually read through it — a fresh chunk reads zero for uninteresting reasons.
            Siblings cover the neighbouring states:
            Versioned_EnableWithAValue_SuppliesAndEnables (supply mid-life on a live entity),
            Versioned_EnableWithAValue_OnAPendingSpawn_SurvivesTheCommit (the SpawnEntry route),
            Versioned_DisableThenEnable_KeepsTheValue_AndNeedsNoNewOne (the round trip the refusal must NOT catch),
            Versioned_ComponentSuppliedMidLife_IsWritableFromALaterTransaction (the root reached the persisted record,
            not merely the transaction's cache),
            SchemaEvolutionStorageModeTests.Migration_KeepsAVersionedComponentsEnabledState_PresentDisabledAndAbsent
            [VerifiesRule] (all three states across a migrating open, on the record and the cluster copy),
            SchemaEvolutionStorageModeTests.Migration_OfTheVersionedComponentItself_KeepsItsEnabledState_WithoutASingleVersionSlot
            [VerifiesRule] (the same, where no pre-migration cluster is kept and the migrating component is the one under
            test), and
            NonGenericEntityAccessTests.ReadRaw_NeverSuppliedComponent_ReturnsAnEmptySpan (absent ≠ disabled for raw
            consumers).
  note: an absent component is still indexed under its slot's bytes; queries never match it and its first supply moves the entry
        (QENABLE-01)
  note: a component ADDED to a populated archetype by a set migration (SCHEMA-11) is ABSENT on every pre-existing entity, in exactly
        the states of an unsupplied spawn: Versioned root 0 ∧ bit clear (Enable refuses, Enable(comp, value) supplies); SingleVersion
        zero bytes ∧ bit clear (Enable succeeds and reads zero); Transient bit clear. A Versioned add whose chains already carry the
        archetype's routing id is refused (R9), since those chains would read as present. Verified by
        ArchetypeSetMigrationTests.AddSingleVersion_OldValuesIntact_AddedZeroAndDisabled and AddVersioned_AddedAbsent_EnableRefuses
        [VerifiesRule] (#1394)

---

## Module: ENABLE — The two copies of a cluster entity's enabled state

A cluster entity's enabled state is stored twice: the EntityMap record's 16-bit `EnabledBits`, which point reads and
queries resolve (with the MVCC overrides and the transaction's pending overlay), and one bit per component in the
cluster's `EnabledBits[C]` words, which bulk iteration reads raw and the open-time rebuilds treat as durable data. The
second copy is not derived on demand, so every path that changes one copy has to change the other (#847, #998, #846).

### ENABLE-01: The cluster EnabledBits mirror the committed record, and nothing earlier `[fatal]` `[silent]`
  invariant ∀ cluster entity e, ∀ component slot s, once the transaction that changed e's enabled state has published:
            bit(cluster(e).EnabledBits[s], slotIndex(e)) = bit(record(e).EnabledBits, s), where record(e) is the COMMITTED
            EntityMap record
  invariant a change reaches both copies at commit, on every path that commits one: `FlushPendingEnableDisable` for a
            live entity, `PlaceSpawns` for a spawn, `RecoveryApplier` when the WAL is replayed
  invariant every other writer of the words keeps the mirror: a slot's bits are cleared when it is released
            (`ReleaseSlot` → `ClearSlotMetadata`; `ClearSlotBits` for an orphaned migrant's destination), and every CLAIM
            writes the occupant's full mask, clearing as well as setting — `PlaceSpawns`, `ApplySpawnedEntityToCluster`,
            and a cluster migration's transcription to its destination slot (`ExecuteMigrations`, step 6). A freed slot is
            therefore never trusted to be clean. The migration rebuild writes the bits from the pre-migration record
            (`RebuildClusterFromChains`); the crash rebuild goes the other way and copies the cluster bits INTO the record
            (`RebuildClusterEntityMapEntries`), which is why the cluster copy has to be exact: it is the only source a crash open reads
            (#398). Two transactions changing one entity's enabled state, last writer wins, can leave the copies unequal; the rebuild
            then keeps the cluster's value, the other committed writer's, and those commits have no defined order.
  never writing a slot the entity no longer occupies. The record a commit reads can be a TOMBSTONE — another transaction
        destroyed the entity and committed first, releasing the slot at commit — and a spawn may already hold that slot.
        The publish writes only while the slot's occupancy bit is set and its EntityIds tail holds this entity's id.
  never writing the cluster bit at staging. `EntityRefMut.Enable/Disable` stage the change and nothing else; a staged bit
        is visible to every concurrent bulk scan (the words are shared and unversioned) and nothing restores it on
        rollback.
  never a plain read-modify-write of an `EnabledBits` word on a live commit path. One word holds a component's bit for
        every entity of the cluster, so commits on DIFFERENT entities race on it; `Interlocked.Or` / `Interlocked.And`
        only. Plain writes are allowed exactly where no concurrent writer can exist: recovery and the open-time rebuilds
        (single-threaded), and the fence's cluster migration — the tick-fence window excludes every committing
        transaction (EW-01; an enable/disable commit writes the EntityMap), and the Migrate slices are carved on
        destination cell, so no two workers write the same destination cluster.
  scope: EntityRefMut.Enable, EntityRefMut.Disable, Transaction.StageEnableDisable, Transaction.FlushPendingEnableDisable,
         Transaction.PublishClusterEnabledBits, Transaction.PlaceSpawns, RecoveryApplier.ApplySetEnabledBitsToExisting,
         RecoveryApplier.ApplySpawnedEntityToCluster, DatabaseEngine.RebuildClusterFromChains,
         DatabaseEngine.RebuildClusterEntityMapEntries, DatabaseEngine.ExecuteMigrations, ArchetypeClusterState.ClearSlotBits,
         ArchetypeClusterState.ReleaseSlot, ArchetypeClusterState.ClearSlotMetadata, ClusterRef.EnabledBits,
         ClusterRef.ActiveBits
  on_violation: bulk iteration sees a state the record does not hold. An uncommitted change reaches every concurrent
                scan, a rolled-back one stays for good, and a checkpoint persists it. The crash rebuild without an
                enabled-bits snapshot (`RebuildClusterEntityMapEntries`) then copies the cluster value INTO the record,
                and the migration rebuild (`RebuildClusterFromChains`) reads it as the authority for a Versioned slot's
                enabled state. Silent: point reads and queries use the record and look right throughout (#998).
  note: bulk iteration shows COMMITTED enabled state only. A transaction's own staged change is visible to its point
        reads and queries through the pending overlay, not through `ClusterRef` — the same treatment the cluster gives a
        Versioned write, whose HEAD is copied into the slot at commit.
  note: residual — two transactions changing the enabled state of the SAME entity is last-writer-wins on the record,
        with no conflict detection. Per-slot atomics cannot keep the cluster copy equal to the record under that race.
        The tombstone check above is not atomic with its write either. A publish that passes the check while a concurrent
        destroy is clearing the slot (`ClearSlotMetadata` clears the bits before the occupancy bit) can leave a bit on the
        freed slot; that bit is invisible (bulk iteration masks by occupancy) and the next claim overwrites it with the
        new occupant's full mask. What remains is a release, a claim AND the new occupant's spawn commit all landing
        between one publish's check and its write — a few instructions. Closing that needs the slot release serialised
        with the publish.
  verified: EnableDisableTests.RolledBackChange_LeavesTheClusterBitAtTheCommittedState [VerifiesRule] (rollback, both
            directions, explicit and by dispose), EnableDisableTests.StagedChange_ReachesTheClusterBitOnlyAtCommit
            [VerifiesRule] (not before commit, and at commit),
            EnableDisableTests.ACommitAgainstADestroyedEntity_LeavesTheSlotsNextOccupantAlone [VerifiesRule] (the tombstone
            check, with the slot's reuse asserted as a premise), EnableDisableTests.PureTransientArchetype_CommitPublishesTheClusterBit
            [VerifiesRule] (the TransientStore home), and
            LifecycleDurabilityBugTests.Issue847_EnabledChange_RecoveredFromWal_ReachesTheClusterSoA (the replay path).
            EnableDisableTests.ConcurrentCommitsInOneCluster_LoseNoBit guards the atomicity clause but is not counted as
            a verifier: a timing race can be caught, never forced.

### ENABLE-02: A transaction's staged mask is the union of every handle's changes `[fatal]` `[silent]`
  invariant ∀ transaction t, ∀ entity e: t's staged enabled mask for e is e's bits at t's first change, with every
            Enable/Disable t made on e applied in the order made, whichever `EntityRefMut` made it. A handle stages a
            DELTA — the bit it sets or clears — on the mask t already staged for e (on its own bits only when t staged
            none), and adopts the result (`Transaction.StageEnableDisable`)
  invariant an `Enable(comp, value)` whose store is refused stages nothing and leaves the handle's bits as they were: the
            handle and the staged mask agree on every path out of an Enable/Disable
  invariant a Versioned component t first-supplied through one handle exists for every other handle of t whose copy still
            reads it absent, once that handle asks: its adoption of a staged mask holding the bit, its `Enable(comp)` and
            its `Enable(comp, value)` load t's own revision into the handle (`EntityRefMut.TryLoadOwnSupply`,
            `EntityAccessor.TryGetOwnRevision`) — it reads the supplied value, re-enables without a value, and a second
            supply writes that revision: one chain per component. A handle never holds a set bit over a slot it reads absent
  never staging a handle's whole mask: each handle carries its own copy of e's bits, taken at its open, so a whole-mask
        stage from one handle overwrote every change another made — a Disable undone by an unrelated Disable (#1743)
  note a handle sees another handle's changes from its own next Enable/Disable on; until then its IsEnabled answers from
       its copy. A handle opened after the change sees it (the open overlays the staged mask)
  scope: EntityRefMut.Enable, EntityRefMut.Disable, EntityRefMut.AdoptStaged, EntityRefMut.TryLoadOwnSupply,
         Transaction.StageEnableDisable, EntityAccessor.StageEnableDisable, EntityAccessor.TryGetOwnRevision
  on_violation: a committed transaction loses one of its own enable/disable changes, with no error (#1743); a refused
                enable leaves a handle claiming a component the commit will not enable; a stale handle reads content
                chunk 0 behind an adopted bit, refuses a re-enable as never supplied, or allocates a second chain and
                then throws on the transaction's revision cache
  requires: ENABLE-01
  verified: EnableDisableTests.TwoHandles_DisableAndDisable_BothReachTheCommit [VerifiesRule],
            EnableDisableTests.TwoHandles_DisableAndEnable_BothReachTheCommit [VerifiesRule] (both orders each),
            EnableDisableTests.TwoHandles_SameComponent_TheLaterOperationWins [VerifiesRule],
            ComponentCollectionReplaceTests.EnableWithValue_RefusedByTheStore_LeavesTheHandleAndTheStagedMaskDisabled
            [VerifiesRule] (the refused store),
            UnsuppliedComponentPayloadTests.Versioned_SuppliedThroughTwoStaleHandles_CreatesOneChain_AndKeepsTheLaterValue
            [VerifiesRule] (the second supply), and
            UnsuppliedComponentPayloadTests.Versioned_AStaleHandle_SeesAnotherHandlesSupply [VerifiesRule] (adoption, and
            the re-enable without a value)

## Module: ACCESS — Entity handles

An entity is reached by point access through a handle: `EntityRef` (read-only) or `EntityRefMut` (read + write). Which one a
caller holds decides what it may do, and the write paths rely on preconditions only a writable open establishes.

### ACCESS-01: A component write is reachable only from a writable open `[fatal]`
  invariant `EntityRef` has no member that writes, enables or disables: `Write`, `Enable` and `Disable` exist on
            `EntityRefMut` only, and `EntityRefMut` is produced only by `OpenMut` / `TryOpenMut` (on `EntityAccessor` and
            every subclass, `ArchetypeAccessor`, `BulkLoadSession`) — no public constructor, no conversion into it
  invariant ∀ writable open o on accessor A: o runs A's mutation prep BEFORE resolving the entity, found or not, on
            EVERY open — `PrepareOpenMut` (a `Transaction`: `EnsureMutable`, then `InProgress`); `ArchetypeAccessor`
            runs it inside the `PrepareForMutation` span on its first writable open and directly on every later one —
            and resolves the entity's cluster page with `GetChunkAddress(…, dirty: true)`
  invariant `EntityRefMut` is exactly one `EntityRef` field: resolvers reinterpret with `Unsafe.BitCast`, which throws
            on every writable open once the sizes differ (a wrap instead of the cast copies the ~200-byte handle,
            +10 ns per open, measured)
  invariant no defensive copy of a handle: every member of `EntityRef` / `EntityRefMut` other than `Write`, `Enable`,
            `Disable` is `readonly` (the read path's Versioned memo writes through `Unsafe.AsRef(in this)`), and a
            non-`readonly` member called on a read-only receiver is a compile error (analyzer TYPHON012)
  invariant a cluster walk hands out no writable memory over a Versioned component: `ClusterRef.GetSpan` / `Get` refuse it in every build
            (#1652), through `ArchetypeClusterState.HandOutRefusedSlotMask` — one load and one bit test per call, the mask they already tested
            for fence-indexed slots. A store there rewrote the committed head copy in place, under every snapshot, with no revision
  never a runtime access flag. Read-only-ness is the handle's TYPE; the check costs nothing and cannot be switched off.
        The conversion goes one way only: `EntityRefMut` → `EntityRef` (implicit, a copy).
  never a once-per-accessor prep: an `ArchetypeAccessor` taken before its transaction commits and used after would
        write in place into HEAD from a finished transaction.
  scope: EntityRef, EntityRefMut, EntityHandleDefensiveCopyAnalyzer, EntityAccessor.OpenMut, EntityAccessor.TryOpenMut, EntityAccessor.PrepareOpenMut,
         EntityAccessor.PrepareForMutation, Transaction.PrepareOpenMut, Transaction.PrepareForMutation,
         ArchetypeAccessor.OpenMut, ArchetypeAccessor.TryOpenMut, ArchetypeAccessor.PrepareMutation,
         BulkLoadSession.OpenMut, BulkLoadSession.TryOpenMut, ClusterRef.GetSpan, ClusterRef.Get, ClusterRef.ThrowHandOutRefused,
         ArchetypeClusterState.HandOutRefusedSlotMask, ArchetypeClusterState.InitializeWriteMasks
  on_violation: before #997 one `EntityRef` served both kinds of open, told apart by a `_writable` flag checked only
                when `CheckConfig.Enabled` (off by default). With checks off, `Open(id).Write(...)` wrote in place into
                HEAD from a transaction that never ran `EnsureMutable` — a read-only or already finalized one included —
                and never moved to InProgress. Nothing recorded the page before the fence, so an eviction lost the value (#1172); the
                transaction's own contract was broken too.
  note: the prep refuses a transaction only once it is finished; that an empty `Commit()` / `Rollback()` finishes it too
        is the lifecycle's promise, TX-01 in `execution.md`, not this rule's.
  verified: EntityRefMutTests.EntityRef_ExposesNoWriteMember_EntityRefMutDoes [VerifiesRule] (the type split as an
            allowlist, no producer of `EntityRefMut` but the opens, no `_writable` left),
            EntityRefMutTests.EntityRefMut_IsExactlyOneEntityRef [VerifiesRule] (the BitCast layout),
            EntityRefMutTests.EveryNonWritingMember_IsReadonly [VerifiesRule] (no defensive copy on a read-only receiver;
            fails with one `readonly` removed, checked), EntityHandleDefensiveCopyAnalyzerTests (TYPHON012),
            EntityRefMutTests.WritableOpens_RunTheMutationPrep [VerifiesRule] (read-only and finished transactions refuse
            `TryOpenMut` / `OpenMut`, even for a missing id, on `Transaction` and `ArchetypeAccessor`; an
            `ArchetypeAccessor` reused after commit is refused — fails with a once-per-accessor prep, checked; a writable
            open moves the transaction to InProgress).
            TickFenceE2ETests.TickFence_SV_TryOpenMutWrite_SurvivesCheckpointAndReopen covers the end-to-end write but
            does not isolate the dirty resolve: since #1009 the fence records the page too, so it would pass without it.
            FastPathChecksTests.GetSpanAndGet_OnAVersionedComponent_AreRefused [VerifiesRule] (strict mode off: before #1652 the refusal was
            strict-only).

## Module: REAP — Reclaiming what a destroy leaves behind

`Destroy` releases the cluster slot inline, but an entity's `EntityMap` record cannot go with it: a transaction older
than the destroy must still be able to resolve that entity. The record is therefore queued and reclaimed later, once no
live snapshot can reach it — which makes "later" a thing that has to actually happen.

### REAP-01: Every deferred-cleanup queue has a production drain `[fatal]` `[silent]`
  invariant ∀ queue Q that a committed transaction appends to: some code path reachable WITHOUT a test calling it
            removes from Q, and does so for every entry once `minTSN` passes the entry's `DiedTSN`
  invariant the drain's gate names every queue it drains. A gate that asks about one queue and then drains two is a
            drain that never runs for any workload which fills only the other one
  never gate the ECS entity drain on `DeferredCleanupManager.QueueSize`. That queue fills when a VERSIONED component is
        superseded; the ECS queue fills on every destroy in EVERY storage mode. An all-SingleVersion database supersedes
        no revision, so the first is permanently zero and the second is never reached.
  never reclaim below `TransactionChain.ComputeNextMinTSN()` — the destroying transaction can never reclaim its own
        victims, because it is itself the tail until it retires
  scope: DatabaseEngine.EnqueueEcsCleanup, DatabaseEngine.ProcessEcsCleanups, DatabaseEngine.EcsCleanupQueueSize,
         DatabaseEngine.FlushDeferredCleanups, Transaction.ProcessDeferredCleanups,
         DeferredCleanupManager.ProcessDeferredCleanups
  on_violation: the `EntityMap` retains one record per entity ever destroyed, for the life of the engine, and its
                backing segment grows with CUMULATIVE destroys rather than live entities. Measured in a demo
                soak before the fix: 561,796 `EntityMap` chunks against a live population that never exceeded ~13,900,
                holding 8,590 of the file's 9,692 pages — 89% — while every `Component` segment stayed flat at 30. The
                cost is a smooth per-operation regression, not a crash: engine time per unit of simulation work doubled
                (971 → 1,969 ns) over 100,000 ticks while the workload itself FELL (#681). Silent: every read returns
                correct data throughout, because a tombstone resolves to "not alive" exactly as a reclaimed record does.
  note: a drain that writes to a persistent structure must be given the ChangeSet that owns its dirty marks. PS-10 in
        `rules/durability.md` is the binding rule — `ChunkAccessor.MarkSlotDirty` raises ActiveChunkWriters
        unconditionally but reaches `IncrementDirty`, which is what also records the modification, only through a
        non-null ChangeSet. A drain wired up with `CreateChunkAccessor()` would trade a leak for lost writes.
  note: a queue whose only consumer is a test is worse than an absent one, because the suite reports on it. Both tests
        that covered this called `ProcessEcsCleanups` themselves and then asserted the entities were invisible — which
        destroy alone already guarantees — so they measured the call rather than the engine and stayed green for the
        whole period the queue leaked.
  verified: EcsCleanupDrainTests.SingleVersionChurn_LeavesTheEntityMapFlat_AcrossRounds [VerifiesRule] — churns an
            all-SingleVersion archetype in rounds and requires `EntityMap.EntryCount` to stay flat. Before the fix,
            round 1 held 52 records against 26 after round 0, with zero entities alive; a leak is a slope, so the test
            measures rounds rather than a total. EcsCleanupDrainTests.CleanupQueue_DrainsWithoutAnyExplicitCall guards
            the "reachable without a test calling it" clause, and Drain_LeavesNoOutstandingDirtyMarks_AtQuiesce guards
            the ChangeSet note above.

### REAP-02: An entity's Versioned storage is freed exactly once, by its owner `[fatal]` `[silent]`
  invariant a transaction frees only the content chunks it allocated itself (a Created or Updated revision's). The chunk a destroy merely READ is the
            committed revision's, owned by the chain: older snapshots still read it, and the revision GC frees it once the tombstone hides it
            (Transaction.MarkComponentDeleted)
  invariant a destroy that follows a write in the same transaction turns the write's revision into the tombstone — its element's chunk set to 0
            before the chunk is freed (ComponentRevisionManager.MakeOwnRevisionTombstone) — rather than adding a second revision: no committed
            element may name a freed chunk, and the chain must reduce to a lone tombstone
  invariant a commit that resolves a conflict for a tombstone writes a tombstone: a destroy that lost a race to a concurrent write stays a destroy
            and names no chunk (Transaction.DetectAndResolveConflict; the relocation that did the same went with plan 06 step 3.3)
  invariant a rollback frees the chunk it wrote and forgets it (Transaction.RollbackComponent zeroes CurCompContentChunkId); the transaction's reset
            frees a rolled-back spawn's storage only if the rollback has not (Transaction.CleanupEcsState)
  invariant an entity a transaction spawns and destroys never exists past it: its commit frees what the spawn allocated, before PREPARE — each
            Versioned content chunk and chain root, and the collection buffers of its other payloads — and drops its cache entries, so PREPARE
            publishes no revision for it, the log holds nothing of it — spawn, destroy, enabled bits — and a commit that fails after it frees nothing of it
            again (Transaction.ReleaseSpawnsDestroyedHere, #1229). Both commit paths skip such an entity, so nothing else ever freed it
  invariant the revision GC's compaction frees every overflow chunk of the chain it rewrites — the ChainLength - 1 chunks linked from the root,
            exactly that many — once the root names the new chain, deferred with its content frees past every transaction alive: a rollback or a
            conflict resolution may still write through a handle into the old layout (ComponentRevisionManager.CleanUpUnusedEntriesCore). The chain
            it builds is its root alone (#1298): a compaction that would keep more than the root holds is put off, the chain unchanged
            (ComponentRevisionManager.CompactionsDeferred), for a pass the entity's next commit queues — writing the rest into fresh chunks after the
            checkpoint's barrier, a crash that wrote the root and not them recovered an older revision. It skips an entry whose root is no longer allocated or
            names another entity, and never frees a destroyed chain's root (DeferredCleanupManager.CleanupEntityRevisionsBatched,
            ForeignChainsSkipped)
  invariant the compaction is all or nothing up to the root's rewrite (#1308): its walk writes nothing of the live chain and frees nothing — the
            content chunks it drops are freed after the rewrite, the deferral list's room taken before it, so nothing past the rewrite throws. A
            walk that throws (a page fault on an overflow chunk) leaves the chain as it was
  invariant a destroyed entity's revision chain is released whole by the entity cleanup alone, once the entity's DiedTSN is below every live snapshot:
            every chunk of the chain and every content chunk a live element names, freed deferred past every transaction alive at the release
            (DeferredCleanupManager.ReleaseDestroyedEntityChain). A chain not quiescent — a revision cleanup still queued for it, its lock held, an
            element still uncommitted — puts the entity off to a later pass with its record kept; a chain already released is detached from the
            record first, so no retry releases it twice (DatabaseEngine.ProcessEcsCleanups). A root that is not allocated or names another entity
            is never freed and is counted (DestroyedChainsForeign): a bug, never a free of someone else's chunk
  invariant a clean close drains what is queued — revision GC entries, destroyed entities, deferred chunk frees — before its final checkpoint,
            in passes until the queues are empty or four passes have run (DatabaseEngine.DrainCleanupsAtClose): a destroy's frees do not wait for
            a transaction that will never come. A transaction still alive does not hold it off: none outlives the engine's disposal (#1268). A
            drain that throws is logged and the close goes on
  invariant a clean reopen trusts an EntityMap it loaded from its persisted segment, empty or not (ArchetypeEngineState.EntityMapLoaded): only a
            map the open allocated — a migration's, a legacy database's, one whose segment would not load — is rebuilt from the chain heads
            (DatabaseEngine.RebuildEntityMapsFromPersistedData). That rebuild skips a chain whose newest published revision is a tombstone: a destroyed
            entity, not a live one (ComponentRevisionManager.DropTombstonedHeads). The rebuild was gated on the map being empty, which a map emptied by
            destroys is too, and every chain still allocated reopened as a live entity (#1231)
  invariant chunks unlinked from every chain are never left for nothing to find (#1268): a close that leaves chunk frees or destroyed entities
            queued (an entity put off by a chain a live writer still holds), whose drain throws, or a session whose cleanup threw holding frees
            (DeferredCleanupManager.FreesLost) marks the sweep owed (CS-04): the next open recovers, with strict segment loads, and its orphan sweep
            frees them. A cleanup batch that throws still queues the frees of the entities it compacted before
            (DeferredCleanupManager.ProcessDeferredCleanups); the destroyed-entity cleanup queues what the entities before the throw released and
            puts the one that threw back in the queue with those after it (DatabaseEngine.ProcessEcsCleanups)
  invariant a crash open frees every component-collection chunk no buffer that live data names owns (#1307): after the scrub, a buffer is named by
            a handle in an allocated content chunk of a table with a collection field — a Versioned head, a system catalog's row, a flat
            archetype's component — or in any slot of a cluster of an archetype with a SingleVersion collection; it owns its root, the chain
            from it and its free chain. Both sets are supersets of what is live, and every step of a walk is checked, so a stray handle only
            keeps chunks (DatabaseEngine.SweepCollectionOrphans). The schema catalog's table reopens without its collection info (#387): the field
            lists and the archetypes' component names are named from the rows the open read. Only a segment some handle source it reads points into is
            swept; a chunk already held is not freed again. The sweep stands down when a persisted component with a collection field has no table
            loaded, a loaded table declares one it has no info for, or a persisted archetype has no state: their handles would read as none
            (FirstUnloadedCollectionHandleSource)
  scope: Transaction.MarkComponentDeleted, Transaction.DetectAndResolveConflict, Transaction.RollbackComponent,
         Transaction.CleanupEcsState, ComponentRevisionManager.MakeOwnRevisionTombstone, ComponentRevisionManager.CleanUpUnusedEntriesCore,
         DeferredCleanupManager.CleanupEntityRevisionsBatched, DeferredCleanupManager.ReleaseDestroyedEntityChain,
         DeferredCleanupManager.HasPendingRevisionCleanup, DeferredCleanupManager.FreeDeferred, DatabaseEngine.ProcessEcsCleanups,
         DatabaseEngine.DrainCleanupsAtClose, ChunkBasedSegment.FreeChunk, Transaction.ReleaseSpawnsDestroyedHere,
         DatabaseEngine.RebuildEntityMapsFromPersistedData, ComponentRevisionManager.DropTombstonedHeads, DeferredCleanupManager.ProcessDeferredCleanups,
         DatabaseEngine.ProcessEcsCleanupEntry, DatabaseEngine.SweepCollectionOrphans, DatabaseEngine.FirstUnloadedCollectionHandleSource
  on_violation: a chunk freed twice is handed out twice. The first free lets a spawn take it; the second takes it from under that new entity; the next
                spawn gets it as well, and two live entities share one payload — each reads the other's writes, silently. Found by
                MarketHardeningTests' consume-and-craft storm: an item's entity read another item's data within a few thousand operations, and 100
                destroy-then-respawn rounds over 2,000 entities reproduced it single-threaded. With several threads the chain root went the same way —
                the GC and the entity cleanup both freed a lone tombstone's root, a concurrent spawn took it in between, and that spawn's commit found its
                own revision gone (AP-05). A write followed by a destroy left the write's revision isolated, naming its freed chunk; every rollback after
                a Versioned write freed its chunk twice; a compaction freed none of a chain's overflow chunks when the chain started at its first slot.
                The last three leak or corrupt silently: ChunkBasedSegment ignores a second free of a free chunk, so only DoubleFreeCount shows it
  verified: DestroyRespawnSlotReuseTests [VerifiesRule] — destroy-and-respawn in one transaction, after a read, after a write, in two transactions
            and on 8 threads keeps every live id on its own data; after a full cleanup no chunk was freed twice and the revision and content segments
            hold exactly what the survivors need, for a destroy, a write-then-destroy, both with a replacement, five rollback shapes, a rollback that
            threw part-way and was retried by the dispose (no spawn's root freed twice; a real mutation, the root not cleared once freed, fails), a destroy
            committed after a concurrent write, a component enabled then destroyed, a destroyed entity whose chain overflowed, and a live entity's
            overflowed chain compacted; a compacted chain built from reissued chunks ends where its length says; the last entities destroyed before
            a clean close stay dead after the reopen ([RuleMutant]: a chunk freed twice is reported); an entity spawned and destroyed in one
            transaction leaves nothing behind, and a commit that freed it and then failed frees nothing twice; a chain ending in a tombstone is no
            live entity's head; WalIntegrationTests.WAL_SpawnAndDestroyInOneTransaction_StaysDeadAfterReopen — such an entity, its archetype's only
            one, stays dead across a clean reopen, with its storage freed and with it kept (the old leak). Mutations killed: no release, the cache
            entries kept, the rebuild gated on an empty map again, tombstoned chains kept; WalIntegrationTests.WAL_Destroy_SecondaryIndexCleanedAfterReopen and WAL_CascadeDestroy_SurvivesReopen (the same
            shape, found by the gate); RevisionChunkRetentionTests — chunks queued at a close with a transaction alive are drained by it (a clean
            reopen), a cleanup batch that fails midway queues the frees it collected before, a close after lost frees marks the sweep owed and the
            next open sweeps strictly, a destroyed-entity cleanup that fails midway queues what it released and requeues the rest;
            VersionedVoidRaceTests.ACompactionThatThrowsMidway_LeavesTheChainAsItWas — a compaction staged to throw among the entries it drops
            leaves the chain's entries and its content as they were, and a reader at the spawn reads the spawn; ACompactionThatWouldKeepMoreThanTheRoot_IsPutOff
            — kept entries past the root's room: nothing written, allocated or freed, counted, and compacted once the reader is gone. Mutations
            killed: the dropped entries cleared in place again, the put-off removed;
            CollectionDurabilityTests.ACrashOpen_FreesTheCollectionBuffersNothingNames_AndKeepsEveryNamedOne — two durable buffers named by nothing,
            one past its root chunk, freed by a crash open; both storage homes' collections intact, a named buffer's free chain kept, and still
            intact after new collections take the freed chunks; ACrashOpen_ThatDoesNotLoadEveryCollectionComponent_SweepsNothing — an open that
            does not register a collection component keeps the orphan. Mutations killed: no sweep, no stand-down, the clusters or the content
            chunks not read, the free chain or the chain past the root not walked

## Module: VIEWLIFE — What a long-lived view may retain

An `EcsView` outlives the `Transaction` that built it: a caller may construct the view in a scoped setup transaction,
dispose it, and refresh against fresh transactions for the rest of the process. `Transaction` instances are pooled and
reset on `Dispose`, so anything a view keeps past construction has to be something whose lifetime is the database's,
not a lease's. `EcsView` holds its `EcsQuery` BY VALUE, which makes the query's transaction field the one place this is
easy to get wrong — the copy is invisible at the call site and outlives everything the caller can see.

### VIEW-01: A retained view query holds no transaction between operations `[correctness]`
  invariant ∀ view V, at every point where V is not inside one of its own snapshot-dependent operations:
            ¬V.RetainedQueryHoldsATransaction
  invariant ∀ operation that needs an MVCC snapshot: it binds the transaction it was HANDED and releases it before
            returning — `UpdateTransaction(tx)` → work → `DetachTransaction()` in a `finally`
  never reading routing or catalog metadata through the retained query's transaction. `routing id → ArchetypeMetadata →
        archetype id` is a property of the `DatabaseEngine`, not of any snapshot, so the view caches the engine (`_dbe`)
        at construction and the mask test takes it explicitly
  never rebinding at the top of `Refresh` and leaving it bound. That fixes the dereference and keeps the defect: the
        view then retains the most recent refresher instead of the creator, and correctness rests on every future
        `_tx` reader remembering to rebind first
  enforce every `EcsView` constructor calls `EcsQuery.DetachTransaction` on its own copy — the creator's lease ends at
          construction, not at first refresh
  enforce the four snapshot-dependent view paths — `RefreshPull`, `RefreshFull`, `RefreshFullOr`, `PopulateInitialOr` —
          bind and detach as a scoped borrow. The initial population in `ToPullView` / `ToIncrementalView` / `ToOrView`
          runs on the CALLER's query copy, which legitimately holds the creator, and is not covered by this rule
  scope: EcsView, EcsQuery.DetachTransaction, EcsQuery.UpdateTransaction, EcsQuery.HoldsTransaction,
         EcsQuery.MaskTestPublicByRouting, EcsView.RefreshPull, EcsView.RefreshFull, EcsView.RefreshFullOr,
         EcsView.PopulateInitialOr, EcsView.ProcessEntry, EcsView.ProcessEntryOr
  on_violation: the view dereferences a pooled object outside its lease. Observed as a `NullReferenceException` on the
                incremental drain when the creator stayed reset (#862), or as accidental correctness once the pool
                re-issued that object. The blast radius on the routing path was bounded — the pool is owned by the
                `DatabaseEngine`, so a recycled `Transaction` carries the same `DBE` and `GetMetaByRouting` answers the
                same — but bounded is a property of that one lookup, not of the escape. Any future `_tx` read on a view
                path inherits the escape and none of the bound.
  rationale: #862, and ADR-042's statement that a view holds no transaction is what this makes checkable. The benchmark
             `ViewFanOutProfile` had kept its creating transaction open for the whole run as a documented workaround,
             which is how a lifetime defect becomes a house style.
  verified: EcsViewCreatorTransactionLifetimeTests.RetainedQuery_HoldsNoTransaction_AcrossEveryViewShape [VerifiesRule]
            — asserts the invariant itself on all three shapes, after construction AND after a refresh, which is what
            the three regression tests beside it do NOT do: they assert the CONSEQUENCE (a view still refreshes once its
            creator is gone) and would stay green against a fix that merely rebound at the top of `Refresh`.
            Mutant_AQueryStillBoundToItsTransaction_IsReported is the mutant.

---

## Module: VDELTA — How an incremental view folds its delta ring

An incremental view (`WhereField`, a navigation view) keeps its entity set current by draining the index deltas commits append to its ring
(`ViewDeltaRingBuffer`), and re-scans storage when the ring overflowed. Scope: `EcsView`, `NavigationView`, `ViewBase`. Source: #1264, step 1.5 of
`claude/design/Revision/06-mvcc-commit-path-implementation-plan.md`.

### VDELTA-01: A view's membership is its own, and a full refresh loses nothing it did not cover `[fatal]` `[silent]`
  invariant whether an entity WAS in the view is the view's own state — its set (`_entityIds`), or for an OR view the branch's bit, which a
            creation does not reset — never the delta's BeforeKey. Whether it is in now is decided by the delta's AfterKey against EVERY evaluator
            of the field (a range on one field is two), or, for an enable, whose entry carries no key, by reading the entity
            (`EvaluateAllFields`, `EvaluateFullPredicate`, a target's fan-out), committed at its snapshot (`Transaction.TryReadCommitted`, the
            fan-out through `NavigationView.SourcesAt`, VIS-13) — never the refresher's own unpublished write — and an entity the refresh's snapshot does not see
            (spawned and destroyed since) is not in the view, never a throw (`TryOpen`). An entry applied twice is then harmless
  invariant a full refresh never discards the ring: it clears the overflow flag and owes itself (`BeginRefreshFull`), re-scans, diffs, then FOLDS
            the entries at or below its transaction's TSN through the same processing as an incremental refresh, keeps the newer ones, and owes one
            more full refresh when the ring dropped entries before or during it, or still holds entries from before a drop (`EndRefreshFull`,
            `_refreshFullPending`) — as a membership resync stays in resync (MEMB). An entry appended before the latest drop
            (`ViewDeltaRingBuffer.HeadPrecedesDrop`) is consumed unapplied (`ViewBase.FoldsHead`): the ring drops the NEWEST entry, so it can hold
            an entity's older entry and not the one after it, and the re-scan, which ran after the drop, stands for that entity. A builder leaves a
            new view's first refresh a full one (`OweRefreshFull`). A membership resync drains its entries unapplied
            (`DrainBufferAfterRefreshFull`)
  invariant a navigation view's full refresh re-populates its set from the entity maps (`PopulateFromEntityMaps`)
  invariant the ring's consumer publishes its advanced head with a release store, after clearing the slot's written flag (`Advance`)
  never take "was in view" from the BeforeKey: it is the value the publish moved the entity's entries from — the newest published revision's
        since #1263 (AP-06), the writer's read value before — and the view may not have applied the delta that made it so. Read from the writer's
        value, two last-writer-wins writers of one entity both said "was in", and the view kept the wrong side for good
  never discard, at a full refresh, an entry the re-scan may not have covered: a commit's delta reaches the ring (Phase A of its publish, AP-07)
        before its value reaches the cluster slot the re-scan reads (Phase B). Discarded, the change is in neither. (The ring's Reset did that, and
        re-anchored its base TSN under live producers; it is gone)
  scope: EcsView.ProcessEntry, EcsView.ProcessEntryOr, EcsView.RefreshFull, EcsView.RefreshFullOr, EcsView.FoldEntriesAfterRefreshFull,
         NavigationView.ProcessTargetFieldChange,
         NavigationView.ProcessEntry, NavigationView.RefreshFull, ViewBase.BeginRefreshFull, ViewBase.EndRefreshFull, ViewBase.OweRefreshFull,
         ViewBase.ApplyMembership, ViewBase.FoldsHead, ViewDeltaRingBuffer.Advance, ViewDeltaRingBuffer.HeadPrecedesDrop
  status: **RESIDUAL:**
          - an entry drained mid-publish — after its commit's Phase A, before the commit is visible — makes a multi-field, OR or navigation
            view read the other fields' old values (#1266);
          - a navigation view's target-side change decides out-to-out from BeforeKey, which is the newest published value (#1263);
          - a passes→passes change of an entity outside a multi-field or navigation view now reads the entity's other fields (unmeasured; the
            single-field drain measures at parity);
          - the owed re-scan covers a dropped commit, or one whose entry came before a drop, only once its value is published: one still between
            its delta and its value at that re-scan too is lost (both are written in one hold of the chain lock since #1263). The builders' owed
            first refresh has the same limit for a commit straddling the view's registration;
          - a membership resync drains, so a spawn between its delta and its publication at that re-query is not covered
  on_violation: a view silently misses entities whose committed value passes, or keeps ones that fail; an overflowed navigation view empties
  verified: ViewDeltaRingDefectTests — TwoConcurrentWritersOfOneEntity_LeaveTheViewOnTheNewestValue (single-field, multi-field, OR),
            AFullRefreshBetweenACommitsDeltaAndItsValue_IsFollowedByAnother and TheOwedFullRefresh_FoldsACommitBetweenItsDeltaAndItsValue (the
            commit held between its delta and its value by `DatabaseEngine.PublishAfterIndexesProbe` while the view re-scans),
            ARangeOnOneField_IsDecidedByBothBounds, DisableThenEnable_BringsTheEntityBack (with and without a value),
            AnOrViewOverTwoFields_KeepsEveryBranchOfASpawn (either branch left holding), AnOverflowedNavigationView_RebuildsItsSet,
            ASpawnDestroyedBeforeTheRefresh_IsSkipped (single-field, multi-field, OR), AnEntryOlderThanADroppedOne_IsNotFoldedOverTheRescan
            [VerifiesRule].
            Real mutations, each failing its test: the BeforeKey membership restored (single-field, OR), the owed refresh dropped, the fold replaced
            by the drain, the navigation re-population removed, one evaluator per field, the enable not re-read, the OR creation reset, an entry from
            before a drop folded, the refresh not owed while such entries are left, the entity read with `Open`. Not
            covered by a test: `Advance`'s release store (an arm64 reordering), the overflow telemetry no longer emitted for an owed refresh

## Module: QFENCE — What an indexed query answers between a write and its tick fence

A `SingleVersion` write under the default TickFence discipline, and any `Transient` write, lands in place at once, while
the secondary B+Tree indexes and the per-cluster zone maps catch up only at `WriteTickFence`: the index still holds the
entity under its old key, and a zone map may still rule its cluster out for the new value. Writes that reconcile at
commit have no such window — `Versioned` components, `SingleVersion` under the Commit discipline, spawns — except a Commit
write to an entity whose SingleVersion keys a TickFence write already recorded this tick: the tree holds those keys, and the
fence moves the entry, so that write shares the TickFence write's window (#1339, IX-06). A destroy
removes the entity's entries itself, unless the entity was written earlier in the tick: then it leaves them for the
fence, and every query path must drop them by the cleared occupancy bit. A query answers from a structure that lags the data, so it cannot be
both fast and exact inside the window; this rule fixes what it does promise.

### QFENCE-01: An indexed query never returns a row its current value fails `[silent]`
  invariant ∀ query Q with an indexed `WhereField`, run after an in-place write to entity e (the write happens-before Q)
            and before the tick fence that moves e's index entries: Q returns e only if e is live and its CURRENT value
            satisfies Q's condition — on every path the planner may take (the index path, the zone-map scan) and every
            terminal (`Execute`, `Count`, `Any`, `ExecuteOrdered`)
  invariant an entity whose value STARTED satisfying Q since the last fence may be absent from Q's result until the fence;
            once the fence has run, Q is exact
  invariant an ordered result places a written entity that still satisfies Q by its value as of the last fence — its key
            in the tree — and Skip / Take count only the rows returned
  never trusting a tree key for an entity written since the fence: the index path skips re-testing the predicate its
        range enforced (`PrimaryRangeAdmitsOnlyMatches`), and the ordered merge tests no value at all, so both re-test the
        entities whose shadow-bitmap bit is set (`ClusterShadowBitmap`, set before a key-changing in-place write lands; a write that keeps every
        key leaves the tree key exact and sets nothing, IX-07)
  never looking for the new values by checking every entity written since the fence: that costs each query in proportion
        to the tick's writes — measured at +0.9 ms per point lookup with 100 000 entities written — where the index's
        point is a cost independent of them. A caller that needs the new value inside the tick uses the Commit
        discipline, or fences first
  enforce the re-test runs only while the queried component may have stale keys
          (`ArchetypeClusterState.MayHaveFenceStaleKeys`): some entity marked since the fence, AND its slot written, OR a
          slot released this tick (a destroy after a key-changing write leaves this one's entries for the fence), OR
          an empty written-slot union (a path that does not maintain it) — the fence drain's own three-term gate. A tick
          that only writes other components and destroys nothing costs an index query on this one nothing
  scope: EcsQuery.ScanPerArchetypeBTreeSelective, ArchetypeSortedStream, ArchetypeSortedStream.Create,
         ArchetypeClusterState.MayHaveFenceStaleKeys, DirtyBitmap.ReadWord, DirtyBitmap.AnyTestAndSetSinceClear
  on_violation: a row that fails the query's own condition, with nothing raised — and only when the planner happened to
                pick the index path, which it does on an estimate. A unique point lookup on 1 000 000 rows returned an
                entity whose key had moved 100 → 5 000 000 since the fence, while the zone-map scan of the same query
                returned nothing; an ordered query returned it at its old position
  rationale: a missing row is the documented lag of a structure maintained at the fence; a wrong row breaks every caller
             that trusts its WHERE clause. Re-testing costs one bitmap word per cluster the index path's result touches,
             and on the ordered path one per page of keys it reads; a value test runs only for an entity written since
             the fence. Measured over 1 000 000 rows: no measurable cost on point and range lookups, +5–9 % on an
             `AllowMultiple` lookup returning 1 000 rows, +3–5 µs on an ordered page of 1 000
  note: known exceptions, outside this rule's mechanism and tracked: an ordered query ignores a `!=` predicate, with or
        without a write (#1185). An ordered query whose snapshot is
        older than a destroy reads whole the clusters newer deaths touched (VIS-09) and places their rows by their current value: a written
        entity there sits by its new value rather than its fence key. Writable cluster
        memory over a SingleVersion or Transient indexed component is refused, so every write reaches this rule's
        mechanism (IX-07). Reads
        of an index that test no value — `Transaction.EnumerateIndex`, foreign-key navigation — are not queries and are
        not covered
  verified: QueryBetweenWriteAndFenceTests [VerifiesRule] — the old value, a range left and a range still matched, the
            new value before and after the fence (inside and outside the cluster's old bounds), the `AllowMultiple`
            index, a second vectorisable predicate (the SIMD branch), a write followed by a destroy, and a write to
            ANOTHER component followed by a destroy and a spawn (the destroy removes the entries itself, so the spawn takes the freed slot at once;
            after a key move the slot is held until the fence, IX-06), each on the
            planner's path and both forced paths; the ordered query (ascending, descending, Skip / Take, before and after
            the fence, a destroyed entity), which takes the merge whatever path is forced; the gate (a write to another
            component leaves the re-test off, a write to this one turns it on, the fence turns it off); and the
            controls — a Commit-discipline write and a `Versioned` write have no window. Mutants: without the index
            path's re-test, or its SIMD-branch half, the cases that reach it fail; without the stream's, the ordered
            case; without its liveness test, the destroy case; with the gate always off, seven of ten; with the gate
            blind to which component was written, the gate case; with the gate blind to releases, the
            destroy-after-another-write case

## Module: QORD — In what order an ordered query returns its rows

### QORD-01: An ordered query returns its rows in the ordered field's order, whichever fields its predicates name `[correctness]` `[silent]`
  invariant ∀ ordered query Q = WhereField(P).OrderByField(F) (or OrderByFieldDescending) over an indexed field F: ExecuteOrdered returns exactly Q's
            rows sorted by F, ascending or descending, and Skip / Take page that order — whether or not a predicate of P names F, a not-equal included
  invariant the ordered field's key type is the field's own, resolved when OrderByField resolves the field (OrderByField.KeyType); a field no ordered
            tree key encodes (a string, a bool) is refused there, never sorted by entity key
  invariant the merge streams F's tree only when F's home is persistent and F's key range enforces every predicate exactly (KeyRange.AdmitsOnlyMatches); a
            Transient home, a predicate on another field, a not-equal or a bound the range widens goes to the scan-then-sort fallback, which verifies every
            predicate and reads each row's F at the reader's snapshot — its point read, the transaction's own spawns included, then the bytes a hidden slot
            kept (VIS-09). The fallback sorts a written row by its current value, not its fence key
  scope: OrderByField.KeyType, OrderByField.KeyTypeKnown, QueryResolverHelper.TryMapFieldTypeToKeyType, EcsQuery.ResolveOrderBy,
         EcsQuery.MergeOrderedClustered, EcsQuery.ExecuteOrderedViaSortFallback, EcsQuery.TryReadOrderKeyAtSnapshot, EcsQuery.TryReadHiddenOrderKey
  on_violation: a Transient F had no stream and no fallback source: the merge answered nothing, and with a predicate on another field the fallback sorted by
                EntityKey (#1186). The sort fallback took F's key type from a predicate naming F; with none — filtered on one field, ordered by another — it sorted by
                EntityKey: silently unordered rows (found by MarketHardeningTests' query auditor, which orders a player's items by their last trade).
                A not-equal on another field let the merge through untyped, and it answered nothing; one on F was re-checked only on rows written since
                the last fence, so the excluded rows came back. The fallback read F's whole tree — every entry, whatever the result — at the HEAD's keys
  note: the merge orders by F's tree, which holds the committed HEAD's keys; a reader older than an update of F gets that row at the key its snapshot
        holds through VIS-12's side stream (#674, OrderedQueryByAnotherFieldTests...OrdersByTheValueItSees_OnTheMerge)
  verified: OrderedQueryByAnotherFieldTests [VerifiesRule] — filtered on another field, ascending and descending, whole and paged; a unique 64-bit
            sequence other rows' updates and a destroy re-key around; a not-equal on another field, alone or beside a range on F, and on F itself; an
            older reader on the fallback; a string order refused. Mutants: the key type borrowed again (seven cases red), the not-equal let through
            (both not-equal cases), the HEAD's keys read (the older reader), the refusal removed (the string case)

## Module: QCLAUSE — What a query clause may answer

### QCLAUSE-01: A field predicate selects exactly the rows its C# comparison selects, whatever the constant `[correctness]` `[silent]`
  invariant ∀ WhereField predicate (field f) op c: the rows the index and the per-entity evaluator return are exactly the rows for which the C# expression
            `(widened f) op c` is true — the comparison C# itself evaluates, which widens an integral field to a double or float constant's type and a float
            field to double. A constant with no exact image in f's key type (non-integral, out of range, NaN, a double between two floats) rewrites the
            operator, never rounds the constant: `> 3.7` is `>= 4`; a comparison no row satisfies is `> MaxValue`, one every row satisfies is `>= MinValue`.
            Where the widening itself rounds (|c| ≥ 2^53 for double, 2^24 for float) the bounds follow it: `(double)long.MaxValue` is 2^63, so
            `l.L < 9.2233720368547758E18` does not select long.MaxValue
  invariant c is the value C# compares: a cast or promotion on a captured value is applied (`(int)d`, `(float)d`, a char promoted for a ushort field),
            and it is read once, at the WhereField call — the transaction's own pending spawns are filtered by a delegate compiled from the parsed
            constants, so they and the committed rows (filtered through the index) agree even when the captured variable changes before the terminal
  invariant a null constant (an empty nullable) selects nothing for every operator but !=, which selects every row — C#'s lifted comparison; a NaN
            constant on a double field is stated as that range too. A cast on the FIELD that is not an implicit conversion (`(int)l.F > 3`) is refused
            with NotSupportedException at WhereField: it truncates before comparing, which no threshold can express
  invariant an == or != that the widening makes true for several field values at once (`l.I == 16777216f` holds for 16777216 and 16777217) raises
            NotSupportedException at the terminal rather than answer for one of them: one evaluator holds one threshold
  scope: QueryResolverHelper.NormalizeThreshold, QueryResolverHelper.ResolveEvaluators, ExpressionParser.TryConvertNumeric, EcsQuery.CompileParsedPredicate,
         ZoneMapArray.ThresholdToOrdered, OrderedKeyEncoding.Encode
  on_violation: `Convert.ToInt32(3.7)` ran `> 3.7` as `> 4` and dropped `Level == 4`; `== 3.5` matched 4; an out-of-range constant threw an
                OverflowException from Convert; `!= NaN` on a float field answered nothing; the parser dropped `(float)d` and compared F against d itself,
                and the pending filter re-read a captured variable at the terminal. Committed and pending rows disagreed inside one result (#1654)
  note: ushort/uint keys are compared as their zero-extended value by the zone maps and the ordered merge; flipping bit 15/31 of the widened value
        (as both did) sorted 65535 below 0, pruned a cluster holding 0..9 and 65535 for `>= 10`, and put an ordered query out of order
  note: a float field that itself holds NaN is outside the contract — neither saturated range admits it. A negated comparison (`!(f > c)`) is parsed as
        its inverse (`f <= c`), which differs from C# only when c is NaN; committed and pending rows still agree on it
  verified: QueryClauseValidationTests [VerifiesRule] — all six operators on sbyte/byte/short/ushort/int/uint/long/ulong/float/double fields against
            non-integral, out-of-range, ±0, ±infinity, NaN, one-ulp-off and float-inexact constants, as double and as float, over rows that include each
            type's Min and Max, on the planner's path, the forced selective path and the forced cluster scan; large constants under a lossy widening and
            the refused equality; casts on captured values; a field-side cast refused; null constants; a captured variable changed before the terminal;
            unsigned keys across their midpoint, pruned and ordered. Committed and pending rows in one result. Mutants: the constant encoded unnormalised;
            the closed form used past 2^53; the cast replay dropped; the pending filter compiled from the caller's lambda; the field-side cast let
            through; null as 0; the double NaN left as a threshold; the zone-map and the ordered-key bit flips restored — each red

### QCLAUSE-02: A clause that can never match raises at the call `[correctness]`
  invariant With<T>/Enabled<T>/Disabled<T>/Where<T> on an unregistered T throws; Where<T>/WhereField<T> throws when no archetype the query's mask selects
            carries T; WhereField throws on a field T does not have — each at the clause, not at the terminal. A field that is not [Index]ed is refused when
            the terminal or ToView resolves the evaluators, not at the clause: under a spatial clause (before or after WhereField) the predicate is
            evaluated per candidate and a plain field is legal
  invariant the carried test is against the WHOLE mask: a polymorphic query whose subtree carries T on only some archetypes stays legal (IX-03's note)
  scope: EcsQuery.RequireRegistered, EcsQuery.RequireCarriedBySelection, EcsQuery.RequireKnownFields
  on_violation: an empty result for a query the caller wrote wrong — With emptied the mask, Enabled excluded every archetype (strict mode only raised), a
                predicate on a component the selection lacks skipped every archetype (#1654)
  note: Without<T> on an unregistered T stays a no-op: no archetype carries T, so excluding it is exactly right
  verified: QueryClauseValidationTests [VerifiesRule] — one test per clause, plus the polymorphic subtree that must stay legal

### QCLAUSE-03: A predicate or join on an entity reference reads the reference's index `[correctness]`
  invariant an [Index]ed EntityLink<T> or EntityId field is a key like a long — the referenced id's eight bytes (FieldType.Long). WhereField compares it
            with == or != against an EntityLink<T>, an EntityId or an EntityId?, written in any of the forms C# accepts (`i.Owner == link`,
            `i.Owner == id`, `id == i.Owner`, `i.Owner.Id == id`, `(EntityId)i.Owner == id`, `i.Owner == link.Id`): == seeks that index, != is evaluated
            per row as on any field, and the rows are exactly those for which the C# comparison is true, committed and pending alike (QCLAUSE-01). The
            null link is a key like any other
  invariant the parser hands every reference constant on as an EntityId, whatever the spelling: the pending-spawn filter converts the FIELD to the
            constant's type, and an EntityLink<A> field converts to EntityId but never to the EntityLink<B> a caller compared it with (`i.Owner.Id == b`)
  invariant NavigateField names an EntityLink<T> or EntityId FK field as it names a long one (`h => h.Owner` or `h => h.Owner.Id`), and runs the same
            join. An EntityLink<T> is a foreign key to an ARCHETYPE: it needs no [ForeignKey], and the join's target component must be carried by T or an
            archetype derived from it — otherwise NavigateField raises at the call (QCLAUSE-02: it could never match). A long or EntityId FK field still
            names its target with [ForeignKey]
  invariant `i.Owner == id` compiles: EntityLink<T> defines == and != against an EntityId, which the conversions both ways otherwise made ambiguous.
            The price, which no overload set avoids while both conversions are implicit: `link == default` is ambiguous — null is `IsNull` or
            `EntityLink<T>.Null`
  scope: QueryResolverHelper.NormalizeThreshold, ExpressionParser.TryExtractFieldWithParam, ExpressionParser.EvaluateReference, ExpressionParser.ExtractFieldName,
         EcsQuery.NavigateField, NavigationQueryBuilder.RequireLinkCanReachTarget, NavigationQueryBuilder.RequireLinkTargetCarries
  on_violation: WhereField on an EntityLink<T> field threw InvalidCastException from Convert.ToInt64; NavigateField could not name one (its selector took
                a long, and a link has no conversion to long); the documented `i.Owner == bagId` was CS9342. Every engine test of the FK index declared
                the reference as a long, so none of this was seen, and the relationships doc's own example sent callers to Where(Func) — a full scan
  note: a reference has no order — C# defines no < on EntityLink<T> or EntityId, and the ids' bytes sort by key then archetype, which means nothing to a
        caller. Ordering one through its bits (`(long)i.Owner.Id.RawValue > n`) is refused at WhereField: RawValue is not a field of the component
  verified: EntityLinkQueryTests [VerifiesRule] — WhereField on a link in each storage mode (==, !=, the null link), the index seek reported by Explain on
            Versioned and SingleVersion, every spelling against Where(Func), a link of a derived archetype compared with a pending spawn present, a
            nullable EntityId, pending spawns beside committed rows, a unique link, a bare EntityId field, ToView following a re-keyed and a spawned
            referrer and over an OR of links, NavigateField over a link (target and source predicates, `.Id` selector, a target only a derived archetype
            carries, ToView following a target crossing the predicate and a re-keyed source), over a [ForeignKey] EntityId and over one without, and a
            target no linked archetype carries. Mutants: the constant left unencoded; no canonical EntityId; the `.Id` and the link-to-EntityId cast
            left as field-side casts; the `.Id` selector unpeeled; the link branch of the navigation check removed; the subtree check reduced to the
            link's own archetype — each red. IndexedFieldInOpaqueWhereAnalyzerTests: TYPHON017 offers the WhereField fix for a link compared with a
            link or an id (and the fixed lambda parses), and none for a nullable id, `.Id` or a cast

## Module: QENABLE — Which entities a field predicate can match

### QENABLE-01: A field predicate matches only a component that is there, in the enabled state the query asks for `[fatal]` `[silent]`
  invariant ∀ field query Q with a predicate P on component T (`WhereField`), ∀ entity e visible at Q's snapshot:
            e ∈ Q ⟺ present(e, T) ∧ enabled(e, T) = ¬Q.names(Disabled<T>) ∧ P(value(e, T)) ∧ the other components Q names
            `Enabled<U>()` / `Disabled<U>()` are so. present: Versioned ⟺ its chain holds a revision Q's snapshot sees (STAGE-02); SingleVersion
            and Transient always — one the spawn did not supply is zero and disabled, and the record cannot tell it from a disabled
            one. enabled is resolved at the snapshot: the committed bits, then the overrides (`EnabledBitsOverrides`), then the
            transaction's own pending changes
  invariant every path answers the same: the selective B+Tree scan, the SoA scan, the ordered merge, the sort fallback, every
            terminal (`Count`, `Any`, `Execute`, `ExecuteOrdered`), a view's population and full refresh — one gate
            (`EnabledGate`): a cluster is filtered with one AND per named component against its enabled words (ENABLE-01), exact
            while no override is live — re-checked after each cluster's words are read, since a commit registers its override before
            its publish writes them — and the transaction stages no enable or disable; otherwise each candidate is resolved as the
            broad scan resolves it. A reserved slot (VIS-08, VIS-09) is resolved from its record the same way. Presence is probed only
            for `Disabled<T>()` on a Versioned T, and at the snapshot — a chain with a revision the reader sees, as a point read decides it
            (`EnabledGate.IsPresentAtSnapshot`): the record's root is current state, and a first supply committed after the snapshot made
            the component present to an older reader, matching `Disabled<T>()` on bytes it never had
  invariant a transaction's own changes, as its point reads see them: an entity it destroyed is gone from its field queries — and from its raw cluster walks (CLUSTERWALK-04) — uncounted by
            Skip / Take (`EcsQuery.ExecuteTargeted`, `EcsQuery.CollectMergedResults`, `EcsQuery.ExecuteSpatial`); a component it supplied to
            an entity that had none is absent to them until it commits (`Transaction.FirstSuppliedHere`; the spatial field verifier, a point
            read, refuses it too) — the scans read the committed slot, and its own enabled bit alone tested bytes the entity never had; its
            own pending spawns are in every terminal, an ordered one included, placed by their own values (`EcsQuery.OwnSpawnStream`, and the
            sort fallback's key). Its own value writes to committed entities stay unseen by field queries, as before
  invariant the paths that test entities one at a time apply it too: `Where<T>`, the field filter on the transaction's own pending
            spawns, the spatial candidates. Each reads T enabled, or disabled and present when the query names `Disabled<T>()`
            (`EntityRef.TryReadForPredicate`, the names taken when the query runs), and the query's `Enabled<U>()` / `Disabled<U>()` are
            tested against the entity's bits at the snapshot (`EcsQuery.AdmitsT2`, `EcsQuery.CollectPendingSpawnsWithFieldFilter`)
  invariant an incremental view applies the same contract: a spawn announces to views only the components it publishes enabled
            (`Transaction.InsertClusterIndexEntries`), an enable or disable announces itself; a view whose query names
            `Enabled<U>()` / `Disabled<U>()` beside a field predicate is a pull view (`EcsQuery.ToView`), its drain unable to honour them
  invariant an absent Versioned component keeps the index entry its spawn made under the slot's bytes, which no query matches (its
            bit is clear, and presence fails `Disabled<T>`); its first supply moves that entry to the supplied value
            (`Transaction.PublishClusterIndexes`) — added instead, it outlived the supply under a key the entity never had. Enable and
            disable never touch an index
  invariant two supplies of one absent Versioned component end in one chain: a commit claims each (entity, component) it first-supplies
            before PREPARE takes any chain lock, in one global order (`Transaction.ClaimFirstSupplies`, `DatabaseEngine.FirstSupplyClaims`),
            and releases them once its publish set the records' roots, or on any exit of the commit, its own entries only
            (`Transaction.ReleaseFirstSupplyClaims`). A second supply waits for the claim, bounded by the chain-lock timeout, and finds that
            root: its revision joins the chain as an update's (`Transaction.PrepareFirstSupply`, `Transaction.JoinPublishedChain`) — the
            later commit wins, or the conflict handler decides, shown no read value (`ConcurrencyConflictSolver.ReadWasAbsent`); a supply
            the transaction then destroyed joins as its tombstone. The join is built aside and swapped in once it holds, so a failure leaves
            the entry naming its own chain. Each supply creating its own chain left the record on the first one published and the slot and
            index on the other's value: a point read and every query disagreed for good, and the second chain was unreachable
  invariant a spawn that leaves a unique-indexed component unsupplied is refused before its append, Versioned and SingleVersion alike
            (`Transaction.CheckSpawnUniqueKeys`): a SingleVersion one held key 0 against every later spawn that supplied 0. Supplied means the
            bits the spawn publishes with — an `Enable(comp, value)` on the pending spawn counts
  note: reads that test no value — `Transaction.EnumerateIndex`, the FK reverse lookup, the cascade — are presence-based, not
        enabled-based: a disabled foreign key still references its target, and a cascade that skipped it orphaned the child
  rationale: #1259. The targeted paths evaluated the slot's bytes whatever the component's state and ignored `Enabled<T>` /
             `Disabled<T>` once a field predicate was present, while views, `Where<T>`, spatial queries and pending spawns honoured
             the bits: one query answered by path, by terminal, and differently before and after its own commit; a view built after a
             disable held the entity a view refreshed across it had dropped. The docs had always said disabled components are
             skipped by query evaluation (04-data.md, ADR-064)
  scope: EnabledGate.Create, EnabledGate.ClusterMask, EnabledGate.Admits, EnabledGate.AdmitsRecord, EcsQuery.TryCreateEnabledGate,
         EcsQuery.ScanClusterSoa, EcsQuery.ScanPerArchetypeBTreeSelective, EcsQuery.ExecuteOrderedClustered, ArchetypeSortedStream.TryAdmitCurrent,
         EcsQuery.ToView, EcsQuery.Where, EcsQuery.AdmitsT2, EcsQuery.CollectPendingSpawnsWithFieldFilter, EcsQuery.ExecuteSpatial,
         EntityRef.TryReadForPredicate, Transaction.InsertClusterIndexEntries, Transaction.PublishClusterIndexes, Transaction.CheckSpawnUniqueKeys,
         Transaction.ClaimFirstSupplies, Transaction.PrepareFirstSupply, Transaction.JoinPublishedChain, Transaction.ReleaseFirstSupplyClaims
  on_violation: a query returns entities whose component is disabled or was never supplied — under the bytes their slot happened to hold
                — or misses them under `Disabled<T>`, and the same query answers differently depending on the plan the cardinality picks
  verified: QueryEnabledContractTests [VerifiesRule] — absent, disabled, enabled, supplied mid-life, re-enabled; Versioned and SingleVersion;
            on the planner's path and both forced paths; through Count, Any, Execute and ExecuteOrdered; with `Enabled<T>` / `Disabled<T>`
            on the predicate's component and on another; a snapshot before a disable and before an enable (the overrides); the
            transaction's own pending disable; views built before and after a disable; the SingleVersion unique refusal; an absent
            component in a recycled slot; a cluster of mixed states; a reader older than a disable and a destroy (the reserved slot);
            a spawn disabled in its own transaction against an earlier view; a view naming `Disabled<T>`; a unique component supplied
            by `Enable(value)` on the pending spawn; `Where<T>` on a disabled and an absent component; a pending spawn under
            `Enabled<U>` / `Disabled<U>` and its own disable; a spatial query under both, with and without a field predicate. Mutants
            killed: each path's gate removed (SoA, selective, merge), the overrides ignored, presence ignored, a reserved slot read at its
            record's latest bits, a spawn announcing a disabled component to views, a `Disabled<T>` view kept incremental, the unique
            check reading the spawn's supplied mask, the first supply adding, the SingleVersion unique spawn accepted, a predicate read
            ignoring `Disabled<T>`, a predicate reading an absent component, the spatial and pending-spawn T2 tests removed; two
            concurrent first supplies, sequential and staged mid-publish, without a handler and with one, after an aborted one, a waiter on a
            commit that fails before its append, a join that fails, a supply destroyed in its transaction, the claim order; a spatial query
            over the transaction's own destroy; an ordered page past rows the gate refuses — mutants: no claim, no join, the claim released
            before the root is published, the absent read unflagged, the join swapped in first, a destroyed supply joined live, the claims
            unsorted, the claims kept on a failed commit, the spatial check opening a destroyed entity; a reader older than a first supply under
            Disabled<T>, the transaction's own destroy and own first supply. QueryStressOracleTests [VerifiesRule]: writers spawning,
            destroying, enabling, disabling, first-supplying (raced), updating and aborting, readers at random snapshots, every path and
            terminal against the reader's own point reads — mutants: presence at HEAD, own destroys or own first supplies seen, no walk in
            the selective scan, no side stream, no born gate in the merge, no side-stream dedupe. The mid-scan
            re-check of the overrides has no staged test: it needs a commit landing between a cluster's word loads, with no hook there
  note: a second supply waits for a claim before its PREPARE, holding no chain lock; the wait ends at the holder's publish or exit, or at
        the chain-lock timeout, which fails the waiting commit and leaves it retryable

## Module: CASC — Which children a cascade destroy takes

A destroy of an entity whose archetype is a cascade parent (`[Index(OnParentDelete = CascadeAction.Delete)]` on a child's `EntityLink`) destroys its
children with it, in the same commit. Scope: `Transaction.DestroyInternal` and the commit's PREPARE. Source: #1247; design
`claude/design/Ecs/08-entity-relationships.md` § Cascade Delete.

### CASC-01: A cascade destroys the children its parent has at HEAD, when it is called and again at commit `[fatal]` `[silent]`
  invariant ∀ transaction t destroying a cascade parent P: the children of P are looked up in the FK trees at HEAD (`FkReverseLookup.ForEachSource`,
            no snapshot), with t's own spawns read from their payloads and t's own unpublished FK writes overlaid on the trees' answer — a Versioned
            update or first supply from t's `SingleCache`, a SingleVersion write from its commit staging: a child t re-keyed onto P is one, a child t
            re-keyed away is not (`TryReadOwnFk`, `IsOwnFkWrite`); and a child is destroyed when it is alive at HEAD (`IsCommittedAliveAt(HeadTsn)`: a
            committed born whatever its stamp, a pending one once its owner is past its commit point; a pending died is still alive), recursively
  invariant a SingleVersion child re-keyed in place since the last tick fence is found where it was written: the trees still hold its old key
            (QFENCE), so the lookup also reads, at HEAD, the entities the child archetype's shadow bitmap marks (a key-changing write records its old
            keys before it lands, IX-07) — only while that component's keys may be stale (`MayHaveFenceStaleKeys`)
            (`ReadChildrenReKeyedSinceFence`). One re-keyed away is skipped by the lookup's own slot re-check
  invariant the lookup runs at `Destroy()` — t then sees its own destroys — and again at t's commit, before its card or anything staged
            (`ResolveCascadesAtCommit`), for every cascade parent t destroyed, each child that is a parent in turn: a child committed or re-keyed
            onto P since `Destroy()`, by another transaction or by t itself, is destroyed too. A transaction that destroyed no cascade parent pays
            one flag test
  invariant a walk — a top-level `Destroy()`, or the commit's — reads the shadow bitmap and t's own FK writes once per cascade target, by parent
            (`WalkTargetFor`): a walk over k parents costs one scan of the tick's marked entities and of t's writes, not k
  never judge a child by t's snapshot: the trees answer at HEAD, and a child committed after the snapshot was found, then dropped by a liveness
        test at the snapshot — alive under its dead parent (#1247). Never answer the cascade at the snapshot either: a child re-keyed away from P
        after it would be deleted
  scope: Transaction.DestroyInternal, Transaction.CascadeToChildren, Transaction.ResolveCascadesAtCommit, Transaction.FindCascadeChildren,
         Transaction.WalkTargetFor, Transaction.TryReadOwnFk, Transaction.IsOwnFkWrite, Transaction.ReadChildrenReKeyedSinceFence,
         EntityAccessor.IsCommittedAliveAt
  status: **RESIDUAL:**
          - a SingleVersion child re-keyed onto P in place (TickFence discipline) after t's commit-time lookup outlives P: the write is visible when
            made and no commit carries it, so CASC-02 cannot refuse it either. A walk also reads the tick's in-place re-keys once: one made by another
            transaction during the walk is caught only by the commit's walk;
          - a Transient cascade foreign key is not read beyond the trees: its in-place re-keys are not scanned and CASC-02 does not check its writes
  on_violation: a live child references a destroyed parent (an orphan), or a child moved to another parent first is destroyed with this one
  requires: VIS-08, VIS-09, IXS-10, QFENCE-01, CASC-02
  verified: CascadeHeadTests [VerifiesRule] — a child committed after the destroyer's snapshot, and a SingleVersion child and grandchild; a child and
            grandchild committed after Destroy() and before the commit; a unique cascade child likewise; one re-keyed onto the parent after Destroy();
            one re-keyed onto it after the snapshot destroyed and one re-keyed away surviving; a child destroyed meanwhile (not taken) and one whose
            destroy is pending (taken); a DestroyBatch; t's own re-key onto and away, Versioned and staged SingleVersion; t's own spawn, re-key and
            first supply onto the parent after Destroy(); a SingleVersion child re-keyed in place before the fence, before and after Destroy(), with
            the stale keys asserted, and one re-keyed away. [RuleMutant] AChildJudgedAtTheSnapshot_IsOrphaned (the child judged at the snapshot).
            Mutants run by hand, each red: no commit-time pass, its flag never set, own writes onto the parent not added, an own re-key away kept,
            the staged write ignored, a first supply ignored, the in-place re-keys not read

### CASC-02: No commit points a cascade foreign key at a parent another commit destroys, unseen `[fatal]` `[silent]`
  invariant ∀ commit C writing a component that carries a non-null cascade foreign key to parent P — a spawn's, a Versioned update or first supply,
            a staged SingleVersion write; changed or not — at the start of its commit, before its card and anything staged
            (`AnnounceCascadeReferences`): C announces itself on P's stripe (`CascadeReferrerGate.Announce`, an interlocked increment, in the stripe's
            current phase), then requires P not being destroyed by a committing transaction (`IsDying`) and alive at HEAD, or throws
            `ForeignKeyViolationException` (`ParentDying`, transient when P was only dying) with nothing changed: the transaction stays open. Each
            parent once per commit, however many children name it. The announcement holds until C has published (`ReleaseCascadeMarks`, after the
            publish, and in the commit's finally on every other exit)
  invariant an unchanged key is checked too: a write publishes the whole component as C read it, so a key unchanged since C's snapshot is published
            over a newer committed one — onto a parent destroyed meanwhile, whose destroyer found the child under its newer key
  invariant ∀ commit D destroying a committed cascade parent P, in its commit-time walk (CASC-01): D marks P dying (`MarkDying`: registered, then an
            interlocked increment), flips the stripe's phase (`BeginWait`) and waits until the referrers counted in the old phase have withdrawn
            (`IsDrained`, `WaitForCascadeReferrers`), then looks P's children up; the mark holds until D has published. Dekker: each side's interlocked
            store precedes its read of the other's, so either C finds P dying and refuses, or D finds C counted and waits for its children to be
            published — then in the trees D reads. A referrer counted after the flip sees the mark, so D waits only for those counted before it:
            referrers to the stripe's other parents cannot starve it
  invariant no wait cycle: a referrer never waits, it refuses; a commit plays destroyer before it announces anything, so a destroyer waits holding no
            announcement, and before its commit card, chain locks, key claims or supplies. The wait is bounded by the unit of work's deadline, one for
            the whole walk, and refreshes the epoch every millisecond as a commit waiting for a card does (a referrer may need page loads). The dying
            test is exact (`_dyingParents`)
  scope: Transaction.AnnounceCascadeReferences, Transaction.CheckCascadeReference, Transaction.CheckCascadeFks, Transaction.IsOwnFkWrite,
         Transaction.ReleaseCascadeMarks, Transaction.ResolveCascadesAtCommit, Transaction.WaitForCascadeReferrers, CascadeReferrerGate.Announce,
         CascadeReferrerGate.Withdraw, CascadeReferrerGate.IsDying, CascadeReferrerGate.MarkDying, CascadeReferrerGate.UnmarkDying,
         CascadeReferrerGate.BeginWait, CascadeReferrerGate.IsDrained, ArchetypeRegistry.CascadeFkComponentTypes
  status: **RESIDUAL:**
          - an in-place SingleVersion write (TickFence discipline) is not checked: no commit carries it (see CASC-01);
          - two destroyers on one stripe flip its phase back and forth: one may wait for referrers counted after its own flip, bounded by the other's;
          - two commits that each destroy a parent the other points a child at are both refused (transient), and may meet again when retried in step
  on_violation: a child committed under a parent being destroyed, missed by the destroyer's lookup — an orphan; or a destroyer or referrer stuck
                behind an announcement or a mark never given back, until the commit deadline
  requires: CASC-01, VIS-08
  verified: CascadeHeadTests [VerifiesRule] — a spawn under a destroyed parent refused, then fixed and committed in the same transaction; a re-key onto
            a destroyed parent refused, Versioned and staged SingleVersion, the value left where it was; a write keeping the key refused while the
            parent is dying; a write of another field carrying a key its snapshot held, refused once that parent is destroyed; a first supply onto a
            destroyed parent refused; a child held between its check and its publish while a destroy of its parent commits — the destroy waits and
            takes it (staged with `CascadeAfterReferrerCheckProbe` and `CascadeBeforeReferrerWaitProbe`, the wait asserted from the gate's state);
            a spawn and a re-key while the parent's destroy holds its mark refused as dying, then the same transaction refused as destroyed; a
            grandchild under a child being cascaded refused; a destroy failing before staging gives its marks back and commits when retried; two
            destroys of one parent keep it dying until both end; a parent sharing a dying parent's stripe not refused; a destroy waits only for the
            referrers counted before it. Run 8 times. [RuleMutant] ADestroyThatDoesNotWait_OrphansTheChild. Mutants run by hand, each red: no check,
            the referrer blind to dying, the announcements or the marks never given back, Versioned writes not checked, a staged write not checked,
            the per-parent check skipped, one phase only

## Module: EMAP — Where an entity map keeps its buckets

The per-archetype entity map is a linear hash map (`PagedHashMapBase`). Its layout used to hold a directory of bucket chunk ids, counted in 16 bits and
reached through a linked list walked on every lookup: a map stopped at 4 194 240 buckets (6–14M entities, by the archetype's record size) and a lookup
cost 12 µs at 20M entries (#1205).

### EMAP-01: A bucket lives at the chunk its index names `[fatal]` `[silent]`
  invariant ∀ b < BucketCount: bucket b is chunk b + 1 of the map's segment; chunk 0 is the meta; the map keeps no directory. The hash state is
            BucketCount alone — level and split pointer derive from it (BucketCount = N0 · 2^level + next)
  invariant every allocated chunk past BucketCount is an overflow chunk, and one linked into a chain names its owner (header OlcVersion = bucket + 1;
            an overflow chunk is never latched). The segment's allocation floor sits a runway above the frontier (BucketCount + 1), so the allocator
            hands out nothing a split will need soon
  invariant a split claims chunk newBucket + 1 before it takes any latch: free → reserved; held by a linked overflow chunk → moved, under its owner's
            latch, to a chunk reserved before that latch, the owner's version bumped; held and linked to nothing (a writer between reserving and
            linking) → the split is skipped and retried by a later insert, never waited for
  invariant the new bucket is written before the count that names it is published, with release semantics, and every reader resolves its bucket from an
            acquire read of the count: a reader that reaches the new bucket sees what the split wrote, on x64 and on arm64
  invariant past MaxBucketCount (2³⁰) a map stops splitting and inserts go on into longer chains; what refuses at last is the segment, whose allocator
            throws ResourceExhausted when its chunk ids run out (PS-18). Under concurrent inserts the lock holder splits in batches, and an inserter that
            finds the load a third past the threshold waits, bounded, for the lock — the load stays bounded, and with it a lookup's chunk count
  invariant a split runs before the write that triggers it takes effect, in a reservation scope of its own: a fault in it fails a write that changed
            nothing, which its caller can retry — InsertNew has no duplicate check. One that cannot get its chunk or its pages (ResourceExhausted,
            page-cache back-pressure) is skipped and counted instead. A claimed chunk is freed only while the count that would name it is unpublished.
            A frontier chunk held unlinked is remembered, and inserts skip the split until its holder links or frees it
  invariant each count in the meta chunk has one writer: the bucket count the split that published it, under the split lock — or the checkpoint's
            FlushMeta, under that lock, when a split's own persist faulted after it published; the entry count the checkpoint (FlushMeta), on every
            cycle it changed. A writer reading the bucket count outside the lock could store an older one over a newer
  invariant no allocated chunk stays linked to nothing: a reservation frees every chunk it did not hand out even if one free throws, a crash open
            rebuilds every map it opens (ClearForRebuild frees all), and the offline check reports any allocated chunk past the buckets that no chain
            reaches (CHK-MAP-05) — one at the frontier would defer every split for good
  invariant an open tolerates an unusable meta — opening the map as N0 empty buckets — exactly when it is about to rebuild that map, by the same
            predicate as the rebuild gate (WillRebuildEntityMapOnCrash): a crash reopen, or a repair's forced recovery open after a clean close
  invariant a multi-value map (the generic PagedHashMap) keeps its value buffers in a segment of their own: one in the map's segment would sit where a
            split must put a bucket, and could not be moved
  invariant an 8-byte key's hash keeps an aligned run of 256 keys in 256 consecutive buckets (RunPreservingHash64: the run's mixed high part, the
            key's low byte XOR the mix's): consecutive entity keys share pages, while runs, and keys issued unevenly within a run, spread like xxHash32.
            The hash is part of the format: a map written under another (meta format other than "LHA3") is refused, never read
  scope: RawValuePagedHashMap.RunPreservingHash64, PagedHashMapBase.ClaimBucketChunk, PagedHashMapBase.PublishBucketCount, PagedHashMapBase.ReadMeta, PagedHashMapBase.GetBucketChunkId,
         PagedHashMapBase.TagOverflowOwner, PagedHashMapBase.TrySplitIfNeeded, PagedHashMapBase.PersistBucketCount, PagedHashMapBase.FlushMeta,
         PagedHashMapMeta.IsUsable, RawValuePagedHashMap.ExecuteSplit, RawValuePagedHashMap.AppendUnderBucketLock, ChunkBasedSegment.TryReserveChunk,
         ChunkBasedSegment.RaiseAllocationFloor, ChunkReservation.TryTakeReserved, ChunkReservation.End, EntityMapChecks
  on_violation: a hash that scatters consecutive keys makes every batch of spawns dirty one map page per entity: a bulk load rewrote the whole map at
                every checkpoint cycle, 85 % of its writes (MarketHardeningTests); one that keeps the key's low bits as they are overloads the buckets
                partly-issued key blocks use. A split that took the frontier chunk while an overflow chunk sat there would overwrite a live chain —
                entries lost, silently; one that
                waited for a chunk held unlinked could wait on its own reservation; a count published before its bucket would let a reader resolve to
                a chunk not yet written
  verified: EntityMapAddressingTests [VerifiesRule] — every bucket at its position after 30 000 inserts; an overflow chunk on the frontier chunk is
            moved by the next split whether its predecessor is the bucket or another overflow chunk, and when its owner is the bucket being split; a
            frontier chunk held unlinked defers every split until it is freed, one with a stale owner defers until freed, one whose owner is latched
            defers then moves, one in the splitter's own reservation is taken back; a fault in a split fails only a write that took no effect, and
            frees the chunk it claimed — but not after the count that names it was published; each meta count has one writer; at a lowered cap
            the map keeps inserting; the allocator stays above its floor;
            inserters, readers and a remover at once over splits that move overflow chunks. EntityMapChecksTests — every structural fault reported
            exactly, a recovery open rebuilds a map whose meta it cannot use, a despawn-only session persists the count. HashMapTests — a multi-value
            map keeps splitting. EntityMapScaleTests (on demand): 500M entries (4-byte values), 200M (23-byte) and 50M over a 1 GiB cache — every
            sampled entry found before and after a clean reopen. EntityMapHashTests [VerifiesRule] — an aligned run of keys fills one aligned block of
            buckets; sequential, partly-issued blocks, strided, churned and random keys all overflow and fill buckets within a margin of a random hash's
            on the same keys at load 0.75 ([RuleMutant]: the key's own low bits, the naive locality hash, are reported)

### EMAP-02: A walk of a map visits every entry present throughout exactly once, while the map splits `[fatal]` `[silent]`
  invariant ∀ complete walk W of an entity map (ForEachEntry, CountEntries), ∀ entry e present from W's start to its end:
            W visits e exactly once, whatever splits run meanwhile; an entry inserted or removed during W may or may not be visited.
            AnyEntry visits e at least once, which is all an existence check needs
  invariant W runs to the live bucket count. A bucket b created during W from parent p = b − N0·2^floor(log2(b / N0)) is passed over exactly when every entry it
            holds was already visited: p's validated read saw a count ≤ b (b did not exist, so its entries resolved to p), or p was itself passed over.
            Otherwise b existed at p's read, nothing moved from p into b since, and W reads b. The count each read saw is kept only where it changes,
            and nothing is allocated unless the map splits during W
  invariant AnyEntry only runs to the live count, without passing over
  invariant so does a walk resumed between fills (RawValuePagedHashMap.FillFrom, EntryCursor: the streaming foreach, a spatial archetype's snapshot
            walk): the cursor keeps the scan's state, which time passing between two buckets does not disturb, and a fill stops only at a bucket
            boundary
  scope: PagedHashMapBase.BeginScan, PagedHashMapBase.SplitTolerantScan, RawValuePagedHashMap.ForEachEntry, RawValuePagedHashMap.CountEntries,
         RawValuePagedHashMap.AnyEntry, RawValuePagedHashMap.FillFrom, RawValuePagedHashMap.EntryCursor
  on_violation: a walk bounded by the count it read at its start never reached the bucket a split of an unread bucket created, so the entries moved
                there went unvisited: a broad query (Execute, Count, Any, Where<T>, navigation views) missed live entities whenever the archetype grew
                under it, about two scans in three in a churn test past 1 300 entities (#1351). One that ran to the live count without passing over
                would visit twice what a split of an already-read bucket moved
  verified: EntityMapScanTests [VerifiesRule] — splits staged from the walk's own callback: of a bucket not read yet, of one read, past a level,
            of a bucket the walk's splits created, a fivefold growth before the second bucket; ForEachEntry visits and CountEntries counts every entry
            once, AnyEntry finds the one entry a split moved past the start count; inserters and a remover splitting the map while walkers count the
            entries that stay throughout. QueryStressOracleTests' Where<T> check runs over the broad scan. Mutants, run by hand: the start count as the bound, every
            staged miss case and the concurrent test; no passing over, every duplicate case and the concurrent test; a passed-over parent not
            inherited, the images-of-images cases; the count each read saw replaced by the start count, ten of twelve and the concurrent test;
            AnyEntry bounded by the start count, its test. StreamingForeachTests.AMapSplitBetweenFills_LosesAndRepeatsNothing [VerifiesRule] — a foreach
            whose map splits under it between two fills yields exactly its snapshot's entities

## Module: TEXT — `String1024` stored out of line (#1094)

A `String1024` field is a 4-byte handle: the id of a 1 024-byte chunk in a text segment (the database's persistent one, or a
Transient table's own), 0 for no text. The text is out of the component so the archetype's cluster stays dense; the price is
that the engine, not the value, owns the text. These rules are what "owns" means.

### TXT-01: A text chunk has one owner: a live row, or one contiguous run of revisions of one Versioned entity `[fatal]` `[silent]`
  invariant ∀ allocated text chunk c not held by a free quarantine: c is named by exactly one SingleVersion or Transient cluster
            slot, or by the revisions of one Versioned entity — and those revisions are consecutive, since a store that changes a
            text gives it a new chunk and a store that keeps it copies the handle
  invariant ∀ handle h ≠ 0 in a live row or a revision: h names an allocated chunk no free holds back
  never a store reuses in place a chunk a committed value still names: under Versioned, or SingleVersion under the Commit
        discipline, the first store of a transaction takes a fresh chunk the transaction owns until it ends
  never a chunk is freed while a value that is not being dropped names it. Revision cleanup frees a dropped revision's chunk
        only when no kept revision names it; a whole-chain release frees each distinct chunk once; rollback frees only the
        chunks the transaction took (and a spawn's that never lands); a conflict handler that keeps the committed text frees
        the transaction's
  invariant a Commit-discipline publish replaces HEAD's text only when its transaction set or cleared it — then HEAD's chunk is
            freed; an untouched text takes HEAD's handle as it is at the publish, since staging and publish take no
            per-entity lock (CM-03) and another publish may have replaced it since the stage
  note: in that race the WAL carries the stager's view of the untouched text, so a crash recovers the text the stager read —
        a committed value either way, the same last-writer-wins a scalar field of the component gets
  scope: EntityAccessor.StoreText, EntityAccessor.ReleaseOwnedTextChunks, EntityAccessor.ReleaseOwnedTextsIn,
         EntityAccessor.ReleaseSpawnTexts, EntityAccessor.ClearedText, Transaction.ResolveConflictUnderLock,
         ArchetypeClusterState.ReleaseSlotTexts, ComponentRevisionManager.CollectTextFrees,
         DeferredCleanupManager.AddChainTextFrees, Transaction.PublishStagedValue, DatabaseEngine.CheckTextChunks
  on_violation: a dangling handle reads another entity's text once the chunk is re-issued, and the two owners free it
                twice; a lost free leaks a kilobyte per text for the database's lifetime
  verified: TextFieldTests.Versioned_RevisionCleanupFreesEachReplacedTextOnce [VerifiesRule] — text changes interleaved with
            writes that keep it, then cleanup: one live chunk, zero double frees. TextFieldTests.Versioned_OlderSnapshotReadsTheOldText,
            CommitDiscipline_HeadKeepsItsTextUntilCommit_PublishFreesTheReplacedOne, Versioned_RollbackFreesOnlyTheTransactionsChunks,
            IntegrityCheck_FindsNoTextIssueOnAHealthyDatabase_AndBothWhenBroken [VerifiesRule] (the audit reports a dangling
            handle and an orphan when each is staged), CommitDiscipline_TwoPublishesOverOneEntity_KeepHeadOnALiveChunk
            [VerifiesRule] (red with the staged handle copied blindly: HEAD read the old text out of a freed chunk),
            ASpawnThatNeverLands_GivesItsTextsBack, Versioned_AConflictHandlerKeepingTheCommittedText_FreesTheTransactionsOwn [VerifiesRule]
            (red without the release after the handler: the dropped chunk leaked)

### TXT-02: A whole-value store never changes a text `[fatal]` `[silent]`
  invariant a `Set` / `ClusterRef.Set` keeps the handles the stored component holds: an empty one in the value takes the stored
            one, an equal one is kept, any other is refused; a spawn's value carries no handle at all
  invariant writable cluster memory (ClusterRef.GetSpan, and the ref ClusterRef.Get returns) is refused on a component with a text, in every
            build: a store through it bypasses the rule (Get was unchecked until #1652)
  invariant a first supply of a never-supplied Versioned component (EntityRefMut.Enable with a value) is a spawn's value: it carries no handle
            (#1652; it was written raw)
  scope: CollectionHandles.Keep, CollectionHandles.RefuseSpawnedText, Transaction.SpawnInternal, Transaction.SpawnBatch,
         Transaction.WriteSpawnValueKeepingTexts, Transaction.RefuseSpawnedTexts, ClusterRef.GetSpan, ClusterRef.Get, EntityRefMut.Enable,
         EntityRefMut.SetText, EntityRefMut.ClearText
  on_violation: copying a handle from another entity makes two owners of one chunk (TXT-01), each freeing it; an empty
                handle stored over a text orphans it
  verified: TextFieldTests.Set_CarryingAnotherEntitysText_IsRefused [VerifiesRule], TextFieldTests.Spawn_WithATextHandle_IsRefused
            [VerifiesRule], TextFieldTests.SpawnBatch_WithASharedTextHandle_IsRefused [VerifiesRule],
            TextFieldTests.SetText_StaleCopy_IsRefused, TextFieldTests.GetSpan_OnAComponentWithAText_IsRefused,
            FastPathChecksTests.Get_OnAComponentWithAText_IsRefused [VerifiesRule],
            FastPathChecksTests.EnableWithAValue_OfANeverSuppliedVersionedComponent_CarryingAnotherEntitysText_IsRefused [VerifiesRule]

### TXT-03: A crash open takes every named text chunk before the replay and frees every unnamed one after the scrub `[fatal]` `[silent]`
  invariant before the replay allocates: ∀ handle in an allocated content chunk or a cluster slot on disk, its chunk is allocated
            (the bitmap a crash left is not trusted to have it); the replay gives each text it applies a fresh chunk
  invariant until that reservation, the segment allocates only past the capacity it was loaded with: a schema migration of the
            same open writes its texts before the reservation runs
  invariant after the scrub: ∀ allocated text chunk named by no occupied slot and no remaining revision: freed — unless a
            persisted component or archetype this process does not load could name it, where the sweep stands down
  scope: DatabaseEngine.ReserveTextChunksAfterCrash, DatabaseEngine.SweepTextOrphans, DatabaseEngine.CollectNamedTextChunks,
         RecoveryApplier.ApplyTextFold, CollectionContentEmitter.EmitTexts
  on_violation: without the reservation, the replay hands a row's text chunk to another entity and both read one text; without
                the sweep, every chunk a replayed row held before the crash leaks
  verified: TextDurabilityTests.CheckpointedTexts_SurviveAHardCrash_AndAreNotReissued [VerifiesRule] — texts checkpointed, half
            rewritten, crash: every text intact, the rewritten rows' old chunks swept, and new texts after the open collide
            with none. TextDurabilityTests.CommittedTexts_SurviveAHardCrash, TickFenceTexts_SurviveAHardCrash,
            ClearedTexts_StayClearedAcrossAHardCrash

### TXT-04: A schema migration writes its texts before its commit and frees what it unnamed only after `[fatal]` `[silent]`
  invariant a migration into a layout with a `String1024` gives each text it produces (a widened `String64`, a
            `MigrationContext.SetText`) a fresh chunk, never one an old value names, and saves those pages before the flip
            that commits the migration (SCHEMA-09, DC-01)
  invariant the chunks the migration leaves unnamed — a dropped field's, a revision it did not carry — are freed after the
            commit, never before: until then the pre-migration image is the durable one
  scope: TextMigration, MigrationContext, SchemaEvolutionEngine.ApplyWidening, SchemaEvolutionEngine.ConvertValue,
         DatabaseEngine.SaveMigrationTexts, DatabaseEngine.SweepTextOrphansAfterMigration, DatabaseEngine.PrepareSchemaCommit
  on_violation: a text freed before the commit leaves an open that fails before it with rows naming free chunks; a text
                written after the flip leaves a durable row naming a chunk the disk never got
  verified: TextMigrationTests.SingleVersion_WidenString64ToString1024_KeepsEveryValue [VerifiesRule],
            TextMigrationTests.Versioned_WidenString64ToString1024_KeepsEveryValue,
            TextMigrationTests.SingleVersion_MigrationFunction_SetsATextThroughItsContext,
            TextMigrationTests.DroppingAString1024Field_GivesItsTextsBackOnceTheMigrationCommits [VerifiesRule],
            TextDurabilityTests.ACrashOpenThatWidens_ReplaysOldLayoutValuesIntoTexts
