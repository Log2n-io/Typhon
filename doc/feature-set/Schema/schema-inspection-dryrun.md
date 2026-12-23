---
uid: feature-schema-schema-inspection-dryrun
title: 'Offline Schema Inspection & Dry-Run Validation'
description: 'Read a database''s persisted schema, or simulate a code upgrade against it, without opening it for real.'
---

# Offline Schema Inspection & Dry-Run Validation
> Read a database's persisted schema, or simulate a code upgrade against it, without opening it for real.

**Status:** ✅ Implemented · **Visibility:** Public · **Level:** 🟣 Advanced · **Category:** [Schema](./README.md)

## 🎯 What it solves

Two questions come up before you ever touch a production database file: "what schema does this database actually have?" and "will my new build's component structs and migrations succeed against it, or fail?". Answering either by opening the database with your application normally means accepting whatever side effects registration and auto-migration trigger — including a hard failure that leaves you debugging a broken deployment. `DatabaseSchema.Inspect` and `DatabaseSchema.ValidateEvolution` answer both questions from outside the application, without registering any components for real and without writing a single byte to the file.

## ⚙️ How it works (in brief)

Both calls read the bundle's `data` file directly, with no `DatabaseEngine`: no lock is taken, no WAL is replayed, and nothing in the bundle is created or changed. `Inspect` reads persisted component/field/index metadata and per-component entity counts directly, with no component registration at all. `ValidateEvolution` takes a configuration callback (the same shape as your real startup registration code) but captures the registrations into a recorder instead of applying them: it computes a `SchemaDiff` per component against the persisted layout, runs the checks a real registration runs, and reports the outcome — all without allocating storage or migrating any entity.

## 💻 Usage

```csharp
// What's actually in this file?
var report = DatabaseSchema.Inspect("prod/game.typhon");

Console.WriteLine($"{report.DatabaseName} (format R{report.DatabaseFormatRevision})");
foreach (var component in report.Components)
{
    Console.WriteLine($"  {component.Name} R{component.Revision} — {component.EntityCount} entities");
    foreach (var field in component.Fields)
        Console.WriteLine($"    {field.Name} ({field.Type}) FieldId={field.FieldId} Offset={field.Offset}");
}

// Will my next release's schema open cleanly against it?
var result = DatabaseSchema.ValidateEvolution("prod/game.typhon", registrar =>
{
    registrar.RegisterComponent<PlayerV2>();
    registrar.RegisterMigration<PlayerV1, PlayerV2>(MigratePlayer);
});

if (!result.IsValid)
{
    foreach (var error in result.Errors)
        Console.WriteLine($"BLOCKED: {error}");
    // fail the deploy / CI step here
}
```

## ⚠️ Guarantees & limits

- Neither call writes to the bundle: the data file, the WAL and the clean-shutdown flag are left exactly as they were, whether the database was closed cleanly or crashed.
- Both calls report what the data file holds. On a database that crashed, or that another process has open, that is its last checkpoint: commits still only in the WAL are not counted in `EntityCount`, and an archetype whose entity map that checkpoint did not finish writing counts 0. After a clean close the count is exact.
- `EntityCount` is the number of entities in the archetypes that have the component. The engine's own catalogs (`Typhon.Schema.*`) are listed too, with 0.
- Safe to run against a database another process has open. If that process rewrites a schema page during the read, the call can throw `InvalidDataException`; try again.
- A missing bundle throws `DirectoryNotFoundException`, a bundle with no `data` file throws `FileNotFoundException`, and a schema that is damaged or in another format throws `InvalidDataException`. A partial report is never returned.
- `ValidateEvolution` only evaluates the components you register in the callback — it does not flag persisted components your configuration omits.
- `EvolutionValidationResult.IsValid` is `false` when registering a component for real would be refused: a breaking change with no migration path, or one whose types do not fit; a revision older than the stored one; another storage mode; a change of padding alone. Non-breaking (`Compatible`/`CompatibleWidening`) changes are reported as `NeedsMigration` but don't fail validation. Archetypes are not checked.
- A dry run is a prediction, not a guarantee — it doesn't account for runtime conditions at real-registration time (disk space exhaustion mid-migration, a concurrently-open writer, etc.).

## 🧪 Tests

- [DatabaseSchemaReadOnlyTests](https://github.com/Log2n-io/Typhon/blob/main/test/Typhon.Engine.Tests/Data/Schema/DatabaseSchemaReadOnlyTests.cs) — both calls leave clean, crashed, incomplete and open bundles byte-for-byte unchanged
- [OperationalToolingTests](https://github.com/Log2n-io/Typhon/blob/main/test/Typhon.Engine.Tests/Data/Schema/OperationalToolingTests.cs) — `Inspect_ReturnsComponentsAndFields` (offline read of persisted components/fields), `ValidateEvolution_CompatibleChange_IsValid` (dry-run reports `NeedsMigration`/`HasMigrationPath` without mutating)

## 🔗 Related

- Related feature: [Schema Validation on Reopen](./schema-validation.md) (the live-path equivalent these calls simulate)

<!-- Design: claude/design/Schema/05-operational-tooling.md §2 Schema Inspection API -->
<!-- Design: claude/design/Schema/05-operational-tooling.md §3 Dry-Run Validation -->
<!-- Overview: claude/overview/04-data.md — DatabaseSchema.Inspect / ValidateEvolution API summary -->
