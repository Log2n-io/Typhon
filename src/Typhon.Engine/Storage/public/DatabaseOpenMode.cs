using JetBrains.Annotations;

namespace Typhon.Engine;

/// <summary>What opening a database may do when the database exists, and when it does not (<see cref="PagedMMFOptions.OpenMode"/>).</summary>
/// <remarks>
/// Every mode refuses a bundle whose data file is missing while WAL segments or a restore marker remain: that is a damaged database, never a new one.
/// Every mode refuses a database whose creation was interrupted: it holds no data and could not keep any.
/// </remarks>
[PublicAPI]
public enum DatabaseOpenMode
{
    /// <summary>Opens the database, or creates it when there is none. The default.</summary>
    OpenOrCreate = 0,

    /// <summary>
    /// Opens an existing database and never creates one: without a data file the open is refused with <see cref="TyphonErrorCode.DatabaseNotFound"/> and
    /// writes nothing.
    /// </summary>
    OpenExisting = 1,

    /// <summary>
    /// Creates a database and never opens one: an existing data file is refused with <see cref="TyphonErrorCode.DatabaseAlreadyExists"/>, any other content
    /// but lock files with <see cref="TyphonErrorCode.InvalidDatabaseBundle"/>. Of several concurrent creators at most one succeeds.
    /// </summary>
    CreateNew = 2,
}
