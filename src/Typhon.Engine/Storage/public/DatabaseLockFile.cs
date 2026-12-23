using System;
using System.Collections.Generic;
using System.IO;
using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Typhon.Engine;

/// <summary>
/// Owns the on-disk format of a database's cooperative locking protocol: <c>{name}.typhon/db.lock</c> and its companion <c>db.lock.request</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>What the lock actually is.</b> Two layers, and only one is soft. <c>db.lock</c> is purely cooperative — it records <i>who</i> holds the database so a
/// refused open can name them, and stale entries (dead PID) are cleaned up by the next opener. The real, OS-enforced exclusion is the data file's
/// <c>FileShare.Read</c> handle. There is no way to hold a mapped, write-open file "softly", which is why a holder that wants to step aside must actually
/// dispose its engine rather than downgrade a lock mode.
/// </para>
/// <para>
/// <b>The handoff protocol (#621).</b> A holder may advertise itself as <b>yieldable</b> — the Workbench does; every normal engine does not. A claimant that
/// finds a live <i>yieldable</i> lock writes a <see cref="RequestFileName"/> and waits briefly instead of failing. The holder sees the request, releases the
/// database, and the claimant acquires it.
/// The trigger is the <b>holder's advertisement</b>, not the claimant's configuration, so two ordinary application instances contend exactly as they always
/// did: the incumbent wrote <c>yieldable: false</c>, and the claimant throws.
/// </para>
/// <para>
/// <b>Why files rather than a named mutex or pipe.</b> The two parties may be different users or sessions; the bundle directory is the one thing they provably
/// share; the semantics are identical on Windows and Linux; and the state is inspectable after the fact. Windows named mutexes are session-scoped
/// (<c>Local\</c> vs <c>Global\</c>), which breaks service/desktop combinations.
/// </para>
/// <para>
/// <b>Why this type exists.</b> Both the engine (which enforces the lock) and out-of-process observers such as the Workbench (which must decide whether a
/// database is merely busy, and by whom) read and write these files. Left as string literals joined at each call site, the names and their fields drift between
/// assemblies with nothing to catch it — the same failure that silently broke <c>typhon ui --open-latest</c> when captures moved into the bundle, and
/// that let an instant-shaped trace event be decoded as a span.
/// </para>
/// </remarks>
public static class DatabaseLockFile
{
    /// <summary>File name of the advisory lock inside the database bundle.</summary>
    public const string FileName = "db.lock";

    /// <summary>File name of a claim on a <i>yieldable</i> database — "somebody wants this, please release it".</summary>
    public const string RequestFileName = "db.lock.request";

    /// <summary>
    /// How long a claim stays credible before a holder treats it as abandoned.
    /// </summary>
    /// <remarks>
    /// Bounds the case where a claimant dies, or the user cancels a launch, between writing its request and acquiring:
    /// the request file would otherwise pin the holder out of its own database forever. Generous relative to the claimant's own wait, so a slow-but-alive
    /// claimant is never declared dead out from under itself.
    /// </remarks>
    public static readonly TimeSpan RequestTimeToLive = TimeSpan.FromSeconds(60);

    /// <summary>Who holds a database, and whether they are willing to step aside.</summary>
    /// <param name="Pid">Process id of the holder.</param>
    /// <param name="MachineName">Machine the holder runs on. A different machine cannot be probed for liveness.</param>
    /// <param name="StartedAt">When the holder acquired the database.</param>
    /// <param name="Yieldable">
    /// <c>true</c> only when the holder explicitly advertised it. <b>Absent means false</b>, so a lock written by an
    /// older build — or by any normal engine — is never mistaken for one that will release on request.
    /// </param>
    /// <param name="ProfilerEndpoint">
    /// Where the holder's live profiler can be reached (<c>host:port</c>), or <c>null</c> when it runs without one.
    /// <b>Absent means null</b>, on the same reasoning as <paramref name="Yieldable"/>: a lock from an older build must
    /// never be read as offering something it does not have.
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>Why the profiler endpoint rides here.</b> An observer that has the database — the Workbench opening a bundle
    /// its holder is using — knows <i>who</i> holds it but not <i>where to watch</i> it. The holder knows its own live
    /// port. This file is the one thing they already share, so the link is drawn database → engine, which is the
    /// direction the user arrives from. Putting the database's identity on the profiler's wire instead would answer the
    /// same question backwards, and would cost a wire-format change.
    /// </para>
    /// <para>
    /// It is an advertisement of <i>intent</i>, not a liveness proof: the lock is written when the database opens, which
    /// may precede the listener actually binding. A consumer must treat a refused connect as "not watchable right now"
    /// rather than as a contradiction.
    /// </para>
    /// </remarks>
    public readonly record struct LockInfo(int Pid, string MachineName, DateTimeOffset StartedAt, bool Yieldable, string ProfilerEndpoint);

    /// <summary>A claim in flight on a yieldable database.</summary>
    /// <param name="Pid">Process id of the claimant.</param>
    /// <param name="MachineName">Machine the claimant runs on.</param>
    /// <param name="RequestedAt">When the claim was published, for TTL expiry.</param>
    public readonly record struct ClaimRequest(int Pid, string MachineName, DateTimeOffset RequestedAt);

    /// <summary>The advisory lock path for a database bundle. Does not check for existence.</summary>
    /// <param name="bundleDirectory">The database's <c>{name}.typhon</c> directory.</param>
    public static string PathFor(string bundleDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(bundleDirectory);
        return Path.Combine(bundleDirectory, FileName);
    }

    /// <summary>The claim-request path for a database bundle. Does not check for existence.</summary>
    /// <param name="bundleDirectory">The database's <c>{name}.typhon</c> directory.</param>
    public static string RequestPathFor(string bundleDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(bundleDirectory);
        return Path.Combine(bundleDirectory, RequestFileName);
    }

    /// <summary>Serialises a lock file's contents. The single writer of this format.</summary>
    /// <param name="pid">Process id of the holder.</param>
    /// <param name="startedAt">When the holder acquired the database.</param>
    /// <param name="machineName">Machine the holder runs on.</param>
    /// <param name="yieldable">Whether this holder will release the database on request.</param>
    /// <param name="profilerEndpoint">
    /// <c>host:port</c> of this holder's live profiler, or <c>null</c> when it runs without one. Omitted from the JSON
    /// when null rather than written as <c>null</c>, so a lock from a holder with no profiler is byte-identical to one
    /// written before this field existed.
    /// </param>
    public static string SerializeLock(int pid, DateTimeOffset startedAt, string machineName, bool yieldable, string profilerEndpoint = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("pid", pid);
            writer.WriteString("startedAt", startedAt.ToString("o"));
            writer.WriteString("machineName", machineName);
            writer.WriteBoolean("yieldable", yieldable);
            if (profilerEndpoint != null)
            {
                writer.WriteString("profilerEndpoint", profilerEndpoint);
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Reads the lock file. Returns <c>false</c> for absent, empty, unparseable or truncated files.
    /// </summary>
    /// <remarks>
    /// A lock file is written non-atomically, so a reader can catch it mid-write; the honest answer to "who holds this?"
    /// in that instant is "cannot tell", not a fabricated identity. Callers that must act should re-read rather than treat an unreadable lock as absent.
    /// </remarks>
    /// <param name="bundleDirectory">The database's <c>{name}.typhon</c> directory.</param>
    /// <param name="info">Receives the recorded holder.</param>
    public static bool TryReadLock(string bundleDirectory, out LockInfo info)
    {
        info = default;
        try
        {
            var path = PathFor(bundleDirectory);
            if (!File.Exists(path))
            {
                return false;
            }

            var json = ReadAllTextShared(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var machine = root.TryGetProperty("machineName", out var m) ? m.GetString() ?? "unknown" : "unknown";
            var startedAt = root.TryGetProperty("startedAt", out var ts) && DateTimeOffset.TryParse(ts.GetString(), 
                out var parsed) ? parsed : DateTimeOffset.MinValue;
            // Absent ⇒ false. This default is what keeps every pre-#621 lock file, and every ordinary engine's lock,
            // safe from being treated as willing to yield.
            var yieldable = root.TryGetProperty("yieldable", out var y) && y.ValueKind == JsonValueKind.True;
            // Absent ⇒ null, for the same reason yieldable defaults false: a lock written before this field existed must
            // never be read as advertising a profiler that is not there.
            var profilerEndpoint = root.TryGetProperty("profilerEndpoint", out var pe) && pe.ValueKind == JsonValueKind.String
                ? pe.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(profilerEndpoint))
            {
                profilerEndpoint = null;
            }

            info = new LockInfo(root.GetProperty("pid").GetInt32(), machine, startedAt, yieldable, profilerEndpoint);
            return true;
        }
        catch (Exception ex) when (IsExpectedIoOrFormatFailure(ex))
        {
            return false;
        }
    }

    /// <summary>Reads the lock file's recorded holder, ignoring whether it is yieldable.</summary>
    /// <param name="bundleDirectory">The database's <c>{name}.typhon</c> directory.</param>
    /// <param name="pid">Receives the holder's process id.</param>
    /// <param name="machineName">Receives the holder's machine name.</param>
    /// <param name="startedAt">Receives when the holder acquired the database.</param>
    public static bool TryReadHolder(string bundleDirectory, out int pid, out string machineName, out DateTimeOffset startedAt)
    {
        if (TryReadLock(bundleDirectory, out var info))
        {
            (pid, machineName, startedAt) = (info.Pid, info.MachineName, info.StartedAt);
            return true;
        }
        (pid, machineName, startedAt) = (0, null, DateTimeOffset.MinValue);
        return false;
    }

    /// <summary>Whether a database bundle currently has an advisory lock file present. Says nothing about whether its owner is alive.</summary>
    /// <param name="bundleDirectory">The database's <c>{name}.typhon</c> directory.</param>
    public static bool Exists(string bundleDirectory) =>
        !string.IsNullOrEmpty(bundleDirectory) && File.Exists(Path.Combine(bundleDirectory, FileName));

    /// <summary>
    /// Whether the database is held by a process that is still running — the question "can an open plausibly succeed right now?".
    /// </summary>
    /// <remarks>
    /// <para>Mirrors the engine's own acceptance rule so an observer polling for its turn reaches the same verdict the next open will. Three cases return
    /// <c>false</c>, i.e. "worth trying": no lock file; a lock whose PID has exited (the engine deletes such a lock and proceeds); an unreadable lock (the
    /// engine treats a corrupt lock as removable). A lock from a <i>different machine</i> returns <c>true</c> — its PID means nothing locally, so the engine
    /// treats it as live, and a poller that disagreed would spin forever attempting opens that always fail.</para>
    /// <para>Inherently racy, and safely so: it is a "should I bother?" gate in front of an operation that re-checks under
    /// the real lock. A false positive costs one delayed poll; a false negative costs one failed open.</para>
    /// </remarks>
    /// <param name="bundleDirectory">The database's <c>{name}.typhon</c> directory.</param>
    public static bool IsHeldByLiveProcess(string bundleDirectory) => TryReadLock(bundleDirectory, out var info) && IsOwnerLive(info);

    /// <summary>
    /// Whether another handle holds <paramref name="path"/>, asked of the OS: an exclusive open that fails because of a sharing violation or a held
    /// <c>flock</c>. This is the question <see cref="IsHeldByLiveProcess"/> cannot answer, since <c>db.lock</c> is a record and never held open, and it is the
    /// data file's handle that excludes. A file that does not exist is not held; "cannot tell" reads as held, because the alternative is acting on a database
    /// somebody may be using.
    /// </summary>
    /// <param name="path">The file to probe.</param>
    internal static bool IsFileHeld(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException ex) when (StoreFileSystem.IsSharingViolation(ex))
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Whether the holder a lock records is still running: <see cref="IsOwnerLive(int, string)"/>, and a lock that names this very process but is older than
    /// it is a dead predecessor's. A container restarted after a crash gets the same machine name and the same pid, and could never open its database again.
    /// </summary>
    /// <param name="holder">The recorded holder.</param>
    public static bool IsOwnerLive(in LockInfo holder)
    {
        if (holder.Pid == Environment.ProcessId && string.Equals(holder.MachineName, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            return holder.StartedAt >= ThisProcessStartedAt;
        }

        return IsOwnerLive(holder.Pid, holder.MachineName);
    }

    // Read once, so a clock changed later cannot move it. A second early: the OS derives it from the boot time, which is only that exact.
    private static readonly DateTimeOffset ThisProcessStartedAt = ReadProcessStart();

    private static DateTimeOffset ReadProcessStart()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return new DateTimeOffset(process.StartTime) - TimeSpan.FromSeconds(1);
    }

    /// <summary>Whether the recorded owner of a lock or claim is still running. A different machine is always treated as live.</summary>
    /// <param name="pid">Process id recorded in the file.</param>
    /// <param name="machineName">Machine name recorded in the file.</param>
    public static bool IsOwnerLive(int pid, string machineName)
    {
        if (pid <= 0)
        {
            // Never a real holder: 0 is the System Idle Process on Windows and not a process at all on POSIX. Probing it
            // would reach the "cannot inspect" branch and read as live, letting one corrupt record wedge a database.
            return false;
        }

        if (!string.Equals(machineName, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            return true; // remote PID is unverifiable — the engine treats it as live, so must we
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false; // no such process
        }
        catch (InvalidOperationException)
        {
            return false; // exited between lookup and query
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Exists but cannot be inspected — another user's session, a protected process, or PID 0. "Cannot tell"
            // must read as live, because the alternative is evicting a process that is running.
            return true;
        }
    }

    // ── Acquisition ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Takes the advisory lock for a tool that works on a closed database (an offline backup), atomically: the lock file is created with
    /// <see cref="FileMode.CreateNew"/>, so of two claimants exactly one creates it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An existing lock whose owner is dead, or that is still unreadable after <see cref="UnreadableLockGrace"/>, is taken over. A live owner, including a
    /// different machine's, is never displaced.
    /// </para>
    /// <para>
    /// The engine takes the lock the same way and refuses to open without it. A tool that must also keep out a process that ignores the lock holds the
    /// data file open with <see cref="FileShare.None"/>, the OS-enforced exclusion on Windows and Linux alike.
    /// </para>
    /// </remarks>
    /// <param name="bundleDirectory">The database's <c>{name}.typhon</c> directory.</param>
    /// <param name="yieldable">Whether this holder will release the database on request (#621).</param>
    /// <param name="lockInfo">
    /// On success, what was written: pass it to <see cref="Release"/>. On failure, the live holder, or <c>default</c> when it could not be read.
    /// </param>
    /// <returns><c>true</c> when this call created the lock.</returns>
    public static bool TryAcquire(string bundleDirectory, bool yieldable, out LockInfo lockInfo) =>
        TryAcquireForEngine(bundleDirectory, yieldable, null, out lockInfo);

    /// <summary><see cref="TryAcquire"/> for the engine, which also advertises its live profiler.</summary>
    internal static bool TryAcquireForEngine(string bundleDirectory, bool yieldable, string profilerEndpoint, out LockInfo lockInfo)
    {
        var path = PathFor(bundleDirectory);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var mine = new LockInfo(Environment.ProcessId, Environment.MachineName, DateTimeOffset.UtcNow, yieldable, profilerEndpoint);
            switch (TryCreate(path, mine))
            {
                case Created.Yes:
                    lockInfo = mine;
                    return true;
                case Created.Pending:
                    // Windows: the previous lock is being deleted (delete-pending refuses every open); it is gone in an instant.
                    System.Threading.Thread.Sleep(10);
                    continue;
            }

            switch (Inspect(bundleDirectory, path, out lockInfo))
            {
                case Existing.Absent:
                    continue;
                case Existing.Live:
                case Existing.BeingWritten:
                    return false;
            }

            // A dead owner's lock, or an old unreadable one: taken over by one claimant at a time. Without the takeover lock, two claimants that both
            // read it as stale could each delete it, the second deleting the first's fresh lock, and both believe they hold the database.
            using (var takeover = TryTakeover(path))
            {
                if (takeover == null)
                {
                    lockInfo = default;
                    return false;
                }

                // Asked again: only a lock found stale here is deleted. One that is gone may be replaced by another opener's at any moment.
                switch (Inspect(bundleDirectory, path, out lockInfo))
                {
                    case Existing.Live:
                    case Existing.BeingWritten:
                        return false;
                    case Existing.Stale:
                        BeforeStaleLockDeletedForTest?.Invoke(path);
                        try
                        {
                            File.Delete(path);
                        }
                        catch (Exception ex) when (IsExpectedIoOrFormatFailure(ex))
                        {
                            // Held open by a reader: the next attempt finds it again.
                            continue;
                        }

                        break;
                }

                if (TryCreate(path, mine) == Created.Yes)
                {
                    lockInfo = mine;
                    return true;
                }
            }
        }

        lockInfo = TryReadLock(bundleDirectory, out var last) ? last : default;
        return false;
    }

    /// <summary>Test seam: called under the takeover lock, right before a stale lock is deleted. Null in production.</summary>
    internal static Action<string> BeforeStaleLockDeletedForTest;

    /// <summary>How long an unreadable lock is taken for one being written rather than a corrupt one.</summary>
    internal static readonly TimeSpan UnreadableLockGrace = TimeSpan.FromSeconds(5);

    private enum Existing
    {
        Absent,
        Live,
        BeingWritten,
        Stale,
    }

    private static Existing Inspect(string bundleDirectory, string path, out LockInfo holder)
    {
        if (TryReadLock(bundleDirectory, out holder))
        {
            return IsOwnerLive(holder) ? Existing.Live : Existing.Stale;
        }

        // Unreadable: absent, corrupt, or one a claimant is writing right now. Only an old one is corrupt.
        DateTime written;
        try
        {
            written = File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Existing.BeingWritten;
        }

        if (written == NoFileTime)
        {
            return Existing.Absent;
        }

        // Duration: a timestamp in the future (a clock set back) must not keep a corrupt lock young forever.
        return (DateTime.UtcNow - written).Duration() < UnreadableLockGrace ? Existing.BeingWritten : Existing.Stale;
    }

    /// <summary>What <see cref="File.GetLastWriteTimeUtc(string)"/> returns for a path that does not exist.</summary>
    private static readonly DateTime NoFileTime = DateTime.FromFileTimeUtc(0);

    private enum Created
    {
        Yes,
        Exists,
        Pending,
    }

    private static Created TryCreate(string path, in LockInfo mine)
    {
        FileStream stream;
        try
        {
            // FileShare.Read: with None, .NET on Unix creates the file and then fails to lock it when a reader got there first, leaving a lock nobody owns.
            stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 0);
        }
        catch (IOException) when (File.Exists(path))
        {
            return Created.Exists;
        }
        catch (IOException ex) when (IsAlreadyExists(ex))
        {
            // It existed when the creation was tried and its owner has deleted it since: the name is free again.
            return Created.Pending;
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            return Created.Pending;
        }

        try
        {
            using (stream)
            {
                stream.Write(Encoding.UTF8.GetBytes(SerializeLock(mine.Pid, mine.StartedAt, mine.MachineName, mine.Yieldable, mine.ProfilerEndpoint)));
            }

            return Created.Yes;
        }
        catch
        {
            // Ours and unusable (a full disk): left behind, it would read as another claimant's.
            TryDelete(path);
            throw;
        }
    }

    /// <summary>
    /// Deletes a file, for half a second if need be: on Windows a reader that has it open without <see cref="FileShare.Delete"/> refuses the delete, and a
    /// lock left behind by a live process blocks its database until that process exits.
    /// </summary>
    private static bool TryDelete(string path)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                File.Delete(path);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (clock.ElapsedMilliseconds >= 500)
                {
                    return false;
                }

                System.Threading.Thread.Sleep(5);
            }
        }
    }

    /// <summary>Whether a <see cref="FileMode.CreateNew"/> failed because the name was taken: <c>ERROR_FILE_EXISTS</c> or <c>ERROR_ALREADY_EXISTS</c> on
    /// Windows, <c>EEXIST</c> elsewhere.</summary>
    internal static bool IsAlreadyExists(IOException ex) =>
        OperatingSystem.IsWindows() ? ex.HResult is unchecked((int)0x80070050) or unchecked((int)0x800700B7) : ex.HResult == 17;

    /// <summary>Whether <paramref name="fileName"/> is one of the locking protocol's own files, which say nothing about the bundle holding a database.</summary>
    internal static bool IsLockArtifact(string fileName) => fileName is FileName or RequestFileName or FileName + TakeoverSuffix;

    private const string TakeoverSuffix = ".takeover";

    /// <summary>
    /// The exclusive right to take over a stale lock: <c>db.lock.takeover</c> held with no sharing; <c>null</c> while another claimant holds it. Deleted on
    /// close on Windows only: on Unix a claimant that opened the file before the unlink would lock the unlinked one while the next locks a new one, and
    /// both would hold the takeover. There the empty file stays in the bundle.
    /// </summary>
    private static IDisposable TryTakeover(string path)
    {
        try
        {
            return File.OpenHandle(path + TakeoverSuffix, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None);
        }
        catch (IOException ex) when (StoreFileSystem.IsSharingViolation(ex))
        {
            return null;
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            // The previous holder's takeover file is being deleted.
            return null;
        }
    }

    /// <summary>
    /// Releases a lock taken by <see cref="TryAcquire"/>: deletes the lock file only while it still records exactly <paramref name="acquired"/>,
    /// so a lock another holder wrote since is never removed.
    /// </summary>
    /// <param name="bundleDirectory">The database's <c>{name}.typhon</c> directory.</param>
    /// <param name="acquired">The value <see cref="TryAcquire"/> returned.</param>
    /// <returns><c>true</c> when the file was deleted.</returns>
    public static bool Release(string bundleDirectory, in LockInfo acquired)
    {
        if (!TryReadLock(bundleDirectory, out var current) || current.Pid != acquired.Pid || current.StartedAt != acquired.StartedAt
            || !string.Equals(current.MachineName, acquired.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return TryDelete(PathFor(bundleDirectory));
    }

    // ── Claim requests ───────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Publishes a claim on a yieldable database. Best-effort: a failed write costs the wait, not correctness.</summary>
    /// <param name="bundleDirectory">The database's <c>{name}.typhon</c> directory.</param>
    public static void WriteRequest(string bundleDirectory)
    {
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteNumber("pid", Environment.ProcessId);
                writer.WriteString("machineName", Environment.MachineName);
                writer.WriteString("requestedAt", DateTimeOffset.UtcNow.ToString("o"));
                writer.WriteEndObject();
            }
            File.WriteAllBytes(RequestPathFor(bundleDirectory), buffer.WrittenSpan);
        }
        catch (Exception ex) when (IsExpectedIoOrFormatFailure(ex))
        {
            // The holder will not be asked, so the claimant simply waits out its retry and fails as it would have before.
        }
    }

    /// <summary>Removes a claim. Called by the <b>claimant</b> once it has acquired, and by a holder retiring an orphan.</summary>
    /// <param name="bundleDirectory">The database's <c>{name}.typhon</c> directory.</param>
    public static void DeleteRequest(string bundleDirectory)
    {
        try
        {
            var path = RequestPathFor(bundleDirectory);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (IsExpectedIoOrFormatFailure(ex))
        {
            // Best-effort. A lingering request only delays the holder's resume until the TTL retires it.
        }
    }

    /// <summary>
    /// Whether a claim is in flight, and who by.
    /// </summary>
    /// <remarks>
    /// <b>Fail toward yielding.</b> A request file that exists but cannot be parsed still returns <c>true</c> with a default <paramref name="request"/>: the
    /// file's mere presence is the signal, and reading it is only ever to decide whether the claimant is still alive. Treating a half-written request as
    /// "no request" would let a holder ignore a claim it was about to be asked for — the one outcome this protocol must not produce.
    /// </remarks>
    /// <param name="bundleDirectory">The database's <c>{name}.typhon</c> directory.</param>
    /// <param name="request">
    /// Receives the claimant's identity, or <c>null</c> when the file is present but could not be read. Nullable rather than a sentinel value: any in-band
    /// marker (a zero pid, say) collides with a legitimately-recorded one, and the two cases lead to opposite decisions — an unreadable claim is honoured,
    /// a claim from a dead pid is retired.
    /// </param>
    public static bool TryReadRequest(string bundleDirectory, out ClaimRequest? request)
    {
        request = null;
        string json;
        try
        {
            var path = RequestPathFor(bundleDirectory);
            if (!File.Exists(path))
            {
                return false;
            }
            json = ReadAllTextShared(path);
        }
        catch (Exception ex) when (IsExpectedIoOrFormatFailure(ex))
        {
            return true; // present but unreadable — still a claim
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            request = new ClaimRequest(
                root.GetProperty("pid").GetInt32(),
                root.TryGetProperty("machineName", out var m) ? m.GetString() ?? "unknown" : "unknown",
                root.TryGetProperty("requestedAt", out var ts) && DateTimeOffset.TryParse(ts.GetString(), out var parsed) ? 
                    parsed : DateTimeOffset.MinValue);
            return true;
        }
        catch (Exception ex) when (IsExpectedIoOrFormatFailure(ex))
        {
            return true;
        }
    }

    /// <summary>
    /// Whether a claim exists that a holder must still honour — i.e. one whose claimant is alive and not past its TTL.
    /// </summary>
    /// <remarks>
    /// An orphaned request is <b>deleted</b> here rather than merely reported, because the only party that ever notices one is the holder it is blocking, and
    /// leaving it in place would keep that holder out of its own database.
    /// </remarks>
    /// <param name="bundleDirectory">The database's <c>{name}.typhon</c> directory.</param>
    /// <param name="utcNow">Current time, injectable so TTL expiry is testable without waiting.</param>
    public static bool HasLiveRequest(string bundleDirectory, DateTimeOffset utcNow)
    {
        if (!TryReadRequest(bundleDirectory, out var request))
        {
            return false;
        }

        // Present but unreadable: honoured on presence alone. It has no timestamp to age and no pid to probe, and guessing either way would mean ignoring a
        // claim we advertised we would answer.
        if (request is not { } claim)
        {
            return true;
        }

        var expired = claim.RequestedAt != DateTimeOffset.MinValue && utcNow - claim.RequestedAt > RequestTimeToLive;
        if (!expired && IsOwnerLive(claim.Pid, claim.MachineName))
        {
            return true;
        }

        DeleteRequest(bundleDirectory);
        return false;
    }

    private static string ReadAllTextShared(string path)
    {
        // The writer may still have this path open, and a reader must never be the reason an open, or a release, fails.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static bool IsExpectedIoOrFormatFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException;
}
