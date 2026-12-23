using System.IO;
using System.Linq;

namespace Typhon.Engine.Internals;

/// <summary>
/// The WAL files that belong to a database, or may: what the storage layer asks before it creates a data file (OPEN-01) and when it removes a failed creation.
/// It keeps the names and locations of the log out of the storage layer, which persists opaque pages (MinimalWal 08 §7.1).
/// </summary>
/// <param name="externalDirectory">The configured WAL directory when it is not the bundle's own <c>wal/</c>, or <c>null</c>.</param>
/// <param name="backend">The WAL backend the host injected, which knows its own segments; <c>null</c> for the disk.</param>
internal sealed class RecoveryLogFiles(string externalDirectory = null, IWalFileIO backend = null)
{
    /// <summary>Whether a WAL directory outside the bundle holds segments, which may be another database's.</summary>
    public bool HasExternalSegments => FirstExternalSegment() != null;

    /// <summary>Why the segments left without a data file forbid creating one in <paramref name="bundle"/>; <c>null</c> when there are none.</summary>
    public string FindOrphanRefusal(string bundle)
    {
        if (FirstSegmentOnDisk(Path.Combine(bundle, IntegrityConstants.WalDirectoryName)) is { } own)
        {
            return $"'{bundle}' has no data file, but its WAL remains ('{own}'): its data file was lost or left out of a copy, or the bundle was deleted only in "
                   + "part. Put the data file back or restore a backup; to start over with an empty database, delete the whole bundle.";
        }

        if (FirstExternalSegment() is { } external)
        {
            return $"'{bundle}' has no data file, but the WAL directory it is configured with holds segments ('{external}'). They are this database's, whose "
                   + "data file was lost or deleted, or those of another database that uses the same directory. Delete them only if they are this database's; "
                   + "otherwise give each database its own WalDirectory.";
        }

        return null;
    }

    /// <summary>Renames the bundle's own WAL directory, in one step, so that no open takes it for a log. Returns where it now lies, if there was one.</summary>
    public string SetAside(string bundle)
    {
        var wal = Path.Combine(bundle, IntegrityConstants.WalDirectoryName);
        var discarded = wal + ".discarded";
        if (Directory.Exists(wal))
        {
            Directory.Move(wal, discarded);
        }

        return discarded;
    }

    private string FirstExternalSegment()
    {
        if (externalDirectory == null)
        {
            return null;
        }

        if (backend != null)
        {
            var segments = backend.EnumerateSegmentPaths(externalDirectory);
            return segments.Count == 0 ? null : segments[0];
        }

        return FirstSegmentOnDisk(externalDirectory);
    }

    private static string FirstSegmentOnDisk(string directory) =>
        Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.wal").FirstOrDefault() : null;
}
