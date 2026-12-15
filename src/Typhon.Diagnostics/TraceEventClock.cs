using System.Runtime.CompilerServices;
using Microsoft.Diagnostics.Tracing;

namespace Typhon.Engine.Internals;

internal static class TraceEventClock
{
    // Both providers need the original counter ticks to align samples with Stopwatch timestamps.
    // TimeStampRelativeMSec would lose precision and require a conversion on every callback.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
#pragma warning disable CS0618
    internal static long GetTimestamp(TraceEvent data) => data.TimeStampQPC;
#pragma warning restore CS0618
}
