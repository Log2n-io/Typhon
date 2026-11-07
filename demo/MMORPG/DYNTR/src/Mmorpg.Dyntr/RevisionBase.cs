namespace Mmorpg.Dyntr;

/// <summary>
/// Where a process starts numbering revisions. Revisioned URLs (<c>chunks/&lt;cx&gt;_&lt;cz&gt;@&lt;rev&gt;.bin</c>, wear tiles) are cached as
/// immutable, so a restarted host (or a re-created field) must never hand out a number an earlier one used for other content.
/// The base is the process start in whole seconds (modulo 2 000 000, ~23 days) × 1 000: two processes started at least a second
/// apart get disjoint ranges as long as each issues fewer than 1 000 revisions per second of separation. A prototype measure:
/// in production revisions are persisted with the stamps (Typhon), not derived from a clock.
/// </summary>
public static class RevisionBase
{
    public static int ForThisProcess { get; } = (int)(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond % 2_000_000) * 1000;
}
