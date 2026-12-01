using System;

namespace Typhon.Engine.Internals;

/// <summary>
/// Marks the receive thread while it runs an application's off-tick command handler (#1695, design Runtime/17 §6.4, TC-05). A control call made there —
/// <c>Pause</c> above all — must never block: the thread holds its connection's gate, and a drain would stall that client's ingress for up to a tick. The
/// runtime's hold treats a marked thread like an in-tick caller and answers <c>Requested</c>.
/// </summary>
internal static class OffTickHandlerScope
{
    [ThreadStatic]
    private static int _depth;

    /// <summary>True on a thread currently inside an off-tick handler.</summary>
    internal static bool Active => _depth > 0;

    /// <summary>Enters a handler; pair with <see cref="Exit"/> in a <c>finally</c>.</summary>
    internal static void Enter() => _depth++;

    /// <summary>Leaves a handler.</summary>
    internal static void Exit() => _depth--;
}
