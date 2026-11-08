using System.Collections.Concurrent;
using System.Diagnostics.Tracing;

namespace Mmorpg.Shard;

/// <summary>
/// Diagnostics only (<c>--alloc-probe</c>): samples the runtime's GC AllocationTick events (one per ~100 KB allocated per heap) and sums them by type,
/// so a run says WHAT the steady state allocates without an external profiler. Off by default; the listener itself allocates.
/// </summary>
public sealed class AllocProbe : EventListener
{
    private const EventKeywords GcKeyword = (EventKeywords)0x1;
    private readonly ConcurrentDictionary<string, long> _bytes = new();

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
        {
            EnableEvents(source, EventLevel.Verbose, GcKeyword);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (!e.EventName?.StartsWith("GCAllocationTick", StringComparison.Ordinal) ?? true)
        {
            return;
        }

        string type = null;
        long amount = 0;
        for (var i = 0; i < e.PayloadNames!.Count; i++)
        {
            switch (e.PayloadNames[i])
            {
                case "TypeName":
                    type = e.Payload![i] as string;
                    break;
                case "AllocationAmount64":
                    amount = Convert.ToInt64(e.Payload![i]);
                    break;
                case "AllocationAmount" when amount == 0:
                    amount = Convert.ToInt64(e.Payload![i]);
                    break;
            }
        }

        _bytes.AddOrUpdate(type ?? "?", amount, (_, v) => v + amount);
    }

    /// <summary>The top types by sampled bytes since the last call, then resets.</summary>
    public string TakeTop(int n)
    {
        var snapshot = _bytes.ToArray();
        _bytes.Clear();
        var total = snapshot.Sum(kv => kv.Value);
        var lines = snapshot.OrderByDescending(kv => kv.Value).Take(n)
            .Select(kv => $"  {kv.Value / 1024,8:N0} KB {100d * kv.Value / Math.Max(1, total),5:F1} %  {kv.Key}");
        return $"alloc-probe: {total / 1024:N0} KB sampled\n" + string.Join("\n", lines);
    }
}
