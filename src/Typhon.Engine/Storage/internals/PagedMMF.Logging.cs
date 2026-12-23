using Microsoft.Extensions.Logging;
using System;

namespace Typhon.Engine.Internals;

public partial class PagedMMF
{
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Page cache is {SizeMiB} MiB — below the recommended minimum of {RecommendedMiB} MiB. A small cache risks "
                + "PageCacheBackpressureTimeout when a transaction's working set exceeds it; raise it for production workloads "
                + "(e.g. TyphonOptions.PageCacheSize(...) or ManagedPagedMMFOptions.DatabaseCacheSize).")]
    private static partial void LogSmallPageCache(ILogger logger, ulong sizeMiB, ulong recommendedMiB);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Page cache backpressure: wait#{WaitCount} dirty={DirtyCount} epoch={EpochCount} retry={RetryCount} remaining={RemainingMs}ms")]
    private static partial void LogBackpressure(ILogger logger, int waitCount, int dirtyCount, int epochCount, int retryCount, double remainingMs);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Page cache backpressure during a commit's publish, past its WAL append: still waiting (dirty={DirtyCount} epoch={EpochCount}) "
                + "{WaitedMs}ms into its publish, up to {LimitMs}ms — a give-up there would stop the engine")]
    private static partial void LogPublishBackpressureWaitExtended(ILogger logger, int dirtyCount, int epochCount, double waitedMs, double limitMs);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Page cache overloaded: an allocation still waiting after {WaitedMs}ms (dirty={DirtyCount} epoch={EpochCount}) waits on while pages are "
                + "served — slow, not stuck")]
    private static partial void LogOverloadWaitExtended(ILogger logger, int dirtyCount, int epochCount, double waitedMs);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Storage health {From} -> {To}: the page cache cannot keep up with the work (back-pressure for {PressureMs}ms, last page served "
                + "{SinceServedMs}ms ago, writeback debt {DebtPercent}% of the cache). The engine slows the work down and it goes through; staying "
                + "here means the cache or the disk is too small for the load")]
    private static partial void LogStorageHealthDegraded(ILogger logger, StorageHealthState from, StorageHealthState to, double pressureMs,
        double sinceServedMs, int debtPercent);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Storage admission ({State}): at most {Limit} units of work at once, was {Previous} (0 = no limit), {Running} running — new work waits "
                + "at its start, holding nothing, so the work already running gets the cache")]
    private static partial void LogAdmissionLimitChanged(ILogger logger, StorageHealthState state, int previous, int limit, int running);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Storage health {From} -> {To} after {DurationMs}ms")]
    private static partial void LogStorageHealthChanged(ILogger logger, StorageHealthState from, StorageHealthState to, double durationMs);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "CopyPageWithSeqlock: page {MemPageIndex} has odd ModificationCounter={Counter} but is not Exclusive-latched — "
                + "stale seqlock counter, skipping without wait.")]
    private static partial void LogStaleSeqlockCounterSkip(ILogger logger, int memPageIndex, int counter);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "CopyPageWithSeqlock: skipping page after {ElapsedMs}ms — writer holding odd ModificationCounter={Counter}")]
    private static partial void LogSeqlockWriterHeldSkip(ILogger logger, int elapsedMs, int counter);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Open-time integrity verification is disabled (VerifyOnOpen = None). Damage that occurred while this "
                + "database was closed — bit rot, a truncated copy, a restore from the wrong place — will be served "
                + "silently rather than reported. Intended for benchmarks and in-memory fixtures only.")]
    private static partial void LogOpenVerificationDisabledCore(ILogger logger);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Open-time integrity verification found {Count} non-fatal finding(s) (verdict {Verdict}). The database "
                + "opened. Run `typhon check <bundle> --depth deep` for the full report.")]
    private static partial void LogOpenVerificationFindingsCore(ILogger logger, int count, string verdict);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Stale lock file detected for PID {Pid} (started {StartedAt:u}). Previous process may have crashed. Removing lock file")]
    private static partial void LogStaleLock(ILogger logger, int pid, DateTimeOffset startedAt);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Database is held by PID {Pid}, which advertises it will yield. Requesting release (waiting up to {TimeoutMs} ms)")]
    private static partial void LogReleaseRequested(ILogger logger, int pid, int timeoutMs);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Lock file '{LockFilePath}' was not deleted: it is not the one this instance wrote, or another process has it open")]
    private static partial void LogLockNotReleased(ILogger logger, string lockFilePath);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Open of '{Bundle}' refused: {Reason}")]
    private static partial void LogOpenRefused(ILogger logger, string bundle, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The creation of '{Bundle}' failed: what it had written was removed")]
    private static partial void LogFailedCreationDiscarded(ILogger logger, string bundle);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The creation of '{Bundle}' failed, and what it had written was kept: {Reason}")]
    private static partial void LogFailedCreationKept(ILogger logger, string bundle, string reason);

    private void LogOpenVerificationDisabled() => LogOpenVerificationDisabledCore(Logger);

    private void LogOpenVerificationFindings(int count, string verdict) => LogOpenVerificationFindingsCore(Logger, count, verdict);
}
