using System;
using System.Diagnostics.CodeAnalysis;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using JetBrains.Annotations;
using Typhon.Schema.Definition;

namespace Typhon.Engine;

/// <summary>
/// Static entry point for offline schema inspection and dry-run validation.
/// Reads the bundle's bytes directly, with no <see cref="DatabaseEngine"/>: nothing in the bundle is created, written, locked or recovered.
/// </summary>
[PublicAPI]
public static class DatabaseSchema
{
    /// <summary>
    /// Inspects a database and returns a report of its persisted schema state, without writing to its bundle.
    /// </summary>
    /// <remarks>
    /// Reports what the data file holds. On a database that crashed, or that another process has open, that is its last checkpoint: commits still only in
    /// the WAL are not in <see cref="ComponentSchemaReport.EntityCount"/>.
    /// </remarks>
    /// <param name="path">Path to the database (the <c>.typhon</c> bundle directory, or any path whose stem is the database name).</param>
    /// <exception cref="DirectoryNotFoundException">There is no bundle at <paramref name="path"/>.</exception>
    /// <exception cref="FileNotFoundException">The bundle has no data file.</exception>
    /// <exception cref="InvalidDataException">The schema cannot be read: damaged, or written by an incompatible build.</exception>
    /// <returns>A <see cref="DatabaseSchemaReport"/> with all persisted component and field metadata.</returns>
    public static DatabaseSchemaReport Inspect(string path)
    {
        var schema = PersistedSchema.Read(path, countEntities: true);

        var components = new List<ComponentSchemaReport>(schema.Components.Count);
        foreach (var (schemaName, component) in schema.Components)
        {
            var comp = component.Row;
            var fields = new List<FieldSchemaReport>();
            var indexes = new List<IndexSchemaReport>();

            foreach (var f in component.Fields)
            {
                if (f.IsStatic)
                {
                    continue;
                }

                fields.Add(new FieldSchemaReport
                {
                    Name = f.Name.AsString,
                    FieldId = f.FieldId,
                    Type = f.Type,
                    Offset = f.OffsetInComponentStorage,
                    Size = f.SizeInComponentStorage,
                    HasIndex = f.HasIndex,
                    IndexAllowMultiple = f.IndexAllowMultiple,
                    IndexSparse = f.IndexSparse,
                });

                if (f.HasIndex)
                {
                    indexes.Add(new IndexSchemaReport
                    {
                        FieldName = f.Name.AsString,
                        FieldId = f.FieldId,
                        AllowMultiple = f.IndexAllowMultiple,
                    });
                }
            }

            components.Add(new ComponentSchemaReport
            {
                Name = schemaName,
                Revision = comp.SchemaRevision,
                StorageSize = comp.CompSize,
                Overhead = comp.CompOverhead,
                EntityCount = component.EntityCount,
                Fields = fields,
                Indexes = indexes,
            });
        }

        return new DatabaseSchemaReport
        {
            DatabaseName = schema.DatabaseName,
            DatabaseFormatRevision = schema.FormatRevision,
            SystemSchemaRevision = schema.SystemSchemaRevision,
            UserSchemaVersion = schema.UserSchemaVersion,
            Components = components,
        };
    }

    /// <summary>
    /// Performs a dry-run validation of schema evolution against a persisted database.
    /// Captures user component registrations via <paramref name="configure"/>, computes diffs against the persisted schema, and checks migration paths, without
    /// writing to the database's bundle.
    /// </summary>
    /// <param name="path">Path to the database file.</param>
    /// <param name="configure">Action that registers components and migrations on the registrar.</param>
    /// <exception cref="DirectoryNotFoundException">There is no bundle at <paramref name="path"/>.</exception>
    /// <exception cref="FileNotFoundException">The bundle has no data file.</exception>
    /// <exception cref="InvalidDataException">The schema cannot be read: damaged, or written by an incompatible build.</exception>
    /// <returns>An <see cref="EvolutionValidationResult"/> with per-component diff results.</returns>
    [RequiresUnreferencedCode(
        "Reflects over component types collected at runtime through ISchemaRegistrar to preview a schema diff, so the trimmer cannot know which types' "
        + "fields to preserve. This is an offline tooling/diagnostic API (the `typhon` CLI schema commands); it is not part of opening or running a "
        + "database and is never reached by an embedded engine.")]
    public static EvolutionValidationResult ValidateEvolution(string path, Action<ISchemaRegistrar> configure)
    {
        var schema = PersistedSchema.Read(path, countEntities: false);
        var definitions = new DatabaseDefinitions();

        // Capture user registrations
        var registrar = new DryRunRegistrar();
        configure(registrar);

        var componentResults = new List<EvolutionComponentResult>();
        var errors = new List<string>();

        foreach (var componentType in registrar.ComponentTypes)
        {
            var componentAttr = componentType.GetCustomAttribute<ComponentAttribute>();
            var schemaName = componentAttr?.Name ?? componentType.Name;

            // Component rename hatch (#514 D4): preview against the old-named row when the current name isn't persisted but [Component(PreviousName=...)] is.
            var previousName = componentAttr?.PreviousName;
            var persistedKey = schemaName;
            if (previousName != null && !schema.Components.ContainsKey(schemaName) && schema.Components.ContainsKey(previousName))
            {
                persistedKey = previousName;
            }

            // Build definition with resolver if persisted data exists
            var isPersisted = schema.Components.TryGetValue(persistedKey, out var persisted);
            var resolver = isPersisted && persisted.Row.Fields._bufferId != 0 ? new FieldIdResolver(persisted.Fields) : null;

            var definition = definitions.CreateFromAccessor(componentType, resolver);
            if (definition == null)
            {
                continue;   // registered twice: an open ignores the second
            }

            if (!isPersisted)
            {
                if (Refusal(() => DatabaseEngine.ThrowIfTransientWithCollection(definition)) is { } refusal)
                {
                    errors.Add(refusal);
                }

                componentResults.Add(new EvolutionComponentResult
                {
                    ComponentName = schemaName, Summary = "New component (no persisted data)",
                });
                continue;
            }

            var diff = SchemaValidator.ComputeDiff(
                schemaName, persisted.Fields, persisted.Row, definition, resolver?.Renames ?? (IReadOnlyList<(string, string, int)>)[]);

            var persistedRevision = persisted.Row.SchemaRevision;
            var chain = DatabaseEngine.FindMigrationChain(registrar.Registry, schemaName, persistedRevision, definition.Revision);
            var hasMigrationPath = !diff.HasBreakingChanges || chain != null;
            var needsMigration = diff.HasBreakingChanges
                || (!diff.IsIdentical && SchemaEvolutionEngine.NeedsMigration(
                    diff, persisted.Row.CompSize + persisted.Row.CompOverhead, definition.ComponentStorageTotalSize));

            var error = Refusal(() =>
            {
                DatabaseEngine.ThrowIfTransientWithCollection(definition);
                DatabaseEngine.ThrowIfEvolutionRefused(
                    schemaName, persisted.Row, definition, resolver != null ? diff : null, chain, SchemaValidationMode.Enforce);
            });
            if (error != null)
            {
                errors.Add(hasMigrationPath || persistedRevision > definition.Revision
                    ? error
                    : $"Component '{schemaName}': breaking changes with no migration path (rev {persistedRevision} → {definition.Revision})");
            }

            componentResults.Add(new EvolutionComponentResult
            {
                ComponentName = schemaName,
                Diff = diff,
                NeedsMigration = needsMigration,
                HasMigrationPath = hasMigrationPath,
                Summary = diff.IsIdentical ? "Identical" : diff.Summary,
            });
        }

        return new EvolutionValidationResult
        {
            IsValid = errors.Count == 0,
            Components = componentResults,
            Errors = errors,
        };
    }

    /// <summary>Why an open would refuse what <paramref name="check"/> checks, or null when it would not.</summary>
    private static string Refusal(Action check)
    {
        try
        {
            check();
            return null;
        }
        catch (Exception e) when (e is InvalidOperationException or SchemaValidationException or SchemaDowngradeException)
        {
            return e.Message;
        }
    }

    /// <summary>
    /// Captures component type registrations and migrations without actually performing them.
    /// </summary>
    private sealed class DryRunRegistrar : ISchemaRegistrar
    {
        public List<Type> ComponentTypes { get; } = new();
        public MigrationRegistry Registry { get; } = new();

        public void RegisterComponent<T>() where T : unmanaged => ComponentTypes.Add(typeof(T));

        public void RegisterMigration<TOld, TNew>(MigrationFunc<TOld, TNew> func) where TOld : unmanaged where TNew : unmanaged => Registry.Register(func);

        public void RegisterMigration<TOld, TNew>(ContextMigrationFunc<TOld, TNew> func) where TOld : unmanaged where TNew : unmanaged =>
            Registry.Register(func);

        public void RegisterByteMigration(string name, int fromRev, int toRev, int oldSize, int newSize, ByteMigrationFunc func) =>
            Registry.RegisterByte(name, fromRev, toRev, oldSize, newSize, func);
    }
}
