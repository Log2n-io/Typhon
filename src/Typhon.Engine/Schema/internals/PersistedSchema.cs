using System;
using System.Collections.Generic;
using System.IO;

namespace Typhon.Engine.Internals;

/// <summary>
/// The component schema a database's data file records, read from the bundle's bytes with no engine: what <see cref="DatabaseSchema"/> reports on (#1820).
/// </summary>
/// <remarks>
/// An engine cannot do this without writing: its open creates a missing data file, clears the clean-shutdown flag and starts a WAL segment, and its close
/// flushes the data file.
/// </remarks>
internal sealed class PersistedSchema
{
    // A read of a database an engine has open can fall in the middle of a change to its catalog. Each attempt reads everything again.
    private const int ReadAttempts = 3;

    /// <summary>One component's catalog row, its field list, and how many entities have it (0 when the counts were not asked for).</summary>
    internal readonly record struct Component(ComponentR1 Row, FieldR1[] Fields, long EntityCount);

    public string DatabaseName { get; private init; }
    public int FormatRevision { get; private init; }
    public int SystemSchemaRevision { get; private init; }
    public int UserSchemaVersion { get; private init; }

    /// <summary>The persisted components by schema name, the engine's own included. Empty for a database with no system schema.</summary>
    public Dictionary<string, Component> Components { get; } = new(StringComparer.Ordinal);

    /// <summary>Reads the schema of the database at <paramref name="path"/>.</summary>
    /// <param name="path">The bundle, the data file in it, or a path with the database's stem.</param>
    /// <param name="countEntities">Whether to fill <see cref="Component.EntityCount"/>.</param>
    /// <exception cref="DirectoryNotFoundException">There is no bundle there.</exception>
    /// <exception cref="FileNotFoundException">The bundle has no data file.</exception>
    /// <exception cref="InvalidDataException">The schema cannot be read whole, or this build does not know its format.</exception>
    public static PersistedSchema Read(string path, bool countEntities)
    {
        var bundle = ResolveBundle(path);
        for (var attempt = 1; ; attempt++)
        {
            if (TryRead(bundle, countEntities, out var schema, out var problems))
            {
                return schema;
            }

            if (attempt == ReadAttempts)
            {
                throw new InvalidDataException(
                    $"The schema of '{bundle}' could not be read whole. If the database crashed, open it once to recover it; if another process is writing "
                    + $"to it, try again. {string.Join(" ", problems)}");
            }
        }
    }

    private static bool TryRead(string bundle, bool countEntities, out PersistedSchema schema, out IReadOnlyList<string> problems)
    {
        // heldByCaller: skips the probe for another holder. Its answer is not needed, and it opens the data file exclusively for an instant, which would fail
        // an engine opening the database at that moment.
        using var source = new OfflineBundlePageSource(bundle, heldByCaller: true);

        var bootstrap = BootstrapReader.Read(source);
        if (!bootstrap.IsUsable)
        {
            schema = null;
            problems = ["Neither copy of its header page is a valid Typhon one."];
            return false;
        }

        if (bootstrap.FormatRevision != PagedMMF.DatabaseFormatRevision)
        {
            throw new InvalidDataException(
                $"Incompatible database format: '{source.BundlePath}' is version {bootstrap.FormatRevision}, this build reads version "
                + $"{PagedMMF.DatabaseFormatRevision}.");
        }

        schema = new PersistedSchema
        {
            DatabaseName = bootstrap.DatabaseName,
            FormatRevision = bootstrap.FormatRevision,
            SystemSchemaRevision = GetInt(bootstrap, DatabaseEngine.BK_SystemSchemaRevision),
            UserSchemaVersion = GetInt(bootstrap, DatabaseEngine.BK_UserSchemaVersion),
        };

        problems = bootstrap.ParseDiagnostics;
        if (problems.Count > 0)
        {
            return false;
        }

        if (schema.SystemSchemaRevision == 0)
        {
            return true;   // no system schema written yet, which the engine's open accepts too
        }

        DatabaseEngine.CheckSystemSchemaRevision(schema.SystemSchemaRevision);

        // The catalog is read verified: a torn page would decode to a plausible, wrong schema. Its directories are not: they are pairs, and the walk checks
        // both slots itself (CK-05).
        var reader = new SchemaCatalogReader(new VerifiedPageSource(source), CollectionSegmentRoots(bootstrap), directorySource: source);
        var rows = reader.ReadPersistedComponents(bootstrap);
        var counts = countEntities ? reader.CountEntities(bootstrap, rows) : null;
        problems = reader.Diagnostics;
        if (problems.Count > 0)
        {
            return false;
        }

        // A migration that committed while the catalog was being read leaves it part old, part new, with every page valid.
        if (!SameSchemaVersion(bootstrap, BootstrapReader.Read(source)))
        {
            problems = ["Its schema changed while it was being read."];
            return false;
        }

        foreach (var (name, component) in rows)
        {
            schema.Components[name] = new Component(component.Row, component.Fields, counts?.GetValueOrDefault(name) ?? 0);
        }

        return true;
    }

    private static bool SameSchemaVersion(BootstrapView before, BootstrapView after)
    {
        if (GetInt(before, DatabaseEngine.BK_UserSchemaVersion) != GetInt(after, DatabaseEngine.BK_UserSchemaVersion))
        {
            return false;
        }

        var pendingBefore = before.TryGet(DatabaseEngine.BK_SchemaCommit, out var intentBefore);
        var pendingAfter = after.TryGet(DatabaseEngine.BK_SchemaCommit, out var intentAfter);
        return pendingBefore == pendingAfter && (!pendingBefore || intentBefore.GetInt(0) == intentAfter.GetInt(0));
    }

    /// <summary>
    /// The bundle <paramref name="path"/> names: itself when it is one, whatever its extension; else, as an open would resolve it, the stem of its last
    /// segment; else whatever <see cref="OfflineBundlePageSource.ResolveBundleDirectory"/> makes of it.
    /// </summary>
    private static string ResolveBundle(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (File.Exists(Path.Combine(full, IntegrityConstants.DataFileName)))
        {
            return full;
        }

        var bundle = Path.ChangeExtension(full, IntegrityConstants.BundleExtension);
        return Directory.Exists(bundle) ? bundle : OfflineBundlePageSource.ResolveBundleDirectory(full);
    }

    /// <summary>Roots of the segments holding component collections, the field lists among them, from the bootstrap: no sweep of the file is needed.</summary>
    private static HashSet<int> CollectionSegmentRoots(BootstrapView bootstrap)
    {
        var roots = new HashSet<int>();
        var fieldLists = GetInt(bootstrap, DatabaseEngine.BK_CollectionFieldR1);
        if (fieldLists != 0)
        {
            roots.Add(fieldLists);
        }

        var count = GetInt(bootstrap, DatabaseEngine.BK_CollectionCount);
        for (var i = 0; i < count; i++)
        {
            if (bootstrap.TryGet($"collection.{i}", out var entry) && entry.GetInt(1) != 0)
            {
                roots.Add(entry.GetInt(1));
            }
        }

        return roots;
    }

    private static int GetInt(BootstrapView bootstrap, string key) => bootstrap.TryGet(key, out var value) ? value.GetInt(0) : 0;

    /// <summary>
    /// Reads pages through another source, returning only those whose checksum holds. A failing page is read again: a process writing it can be caught halfway.
    /// </summary>
    private sealed class VerifiedPageSource : IPageSource
    {
        private const int Attempts = 3;

        private readonly IPageSource _inner;

        public VerifiedPageSource(IPageSource inner) => _inner = inner;

        public int PageCount => _inner.PageCount;

        public bool TryReadPage(int index, Span<byte> destination)
        {
            for (var attempt = 0; attempt < Attempts; attempt++)
            {
                if (!_inner.TryReadPage(index, destination))
                {
                    return false;
                }

                // A zero checksum is a page never stamped, which an engine's load accepts too.
                var page = destination[..IntegrityConstants.PageSize];
                if (PageImage.VerifyWholePageChecksum(page, out _) || (PageSectorFooter.ReadSectorCount(page) == 0 && PageImage.StoredChecksum(page) == 0))
                {
                    return true;
                }
            }

            return false;
        }

        public string Describe() => _inner.Describe();

        // The inner source belongs to the caller.
        public void Dispose()
        {
        }
    }
}
