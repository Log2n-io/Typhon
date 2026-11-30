using System.Threading.Channels;
using Typhon.Workbench.Dtos.Profiler;
using Typhon.Workbench.Sessions;
using WbSession = Typhon.Workbench.Sessions.ISession;

namespace Typhon.Workbench.Streams;

/// <summary>
/// SSE stream of the live engine's control state (ADR-078) at <c>GET /api/sessions/{id}/runtime/stream</c>: <c>control</c> on connect and on every
/// echo, <c>capabilitiesChanged</c> when <see cref="SessionCapability.Control"/> appears or vanishes, <c>heartbeat</c> on 5 s idle.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why not only the profiler stream.</b> The transport sits in the Context Bar, which is always on screen, while the profiler stream is opened by the
/// Profiler panel and carries every tick delta. The transport needs the state whether or not that panel is open, and must not pull a tick stream it
/// never renders to get it. The profiler stream still carries <c>control</c> too (design §7.5).
/// </para>
/// <para>
/// <b>It counts toward the lease.</b> A remote hold's lease is pinged by the server only while some SSE subscriber is connected — of this stream or of
/// the profiler stream. The tab that shows the transport is the tab that keeps the hold; close it and the engine resumes after the lease.
/// </para>
/// <para>Auth as every SSE endpoint here: <c>EventSource</c> cannot send headers, so the URL session id is the boundary (ADR-048).</para>
/// </remarks>
public static class RuntimeControlStream
{
    private const int HeartbeatTimeoutMs = 5000;

    public static async Task HandleAsync(Guid sessionId, HttpContext ctx, SessionManager sessions, CancellationToken ct)
    {
        WbSession session = null;
        if (ctx.Request.Headers.TryGetValue("X-Session-Token", out var rawToken)
            && Guid.TryParse(rawToken, out var token)
            && sessions.TryGet(token, out var s))
        {
            session = s;
        }
        else if (sessions.TryGet(sessionId, out var s2))
        {
            session = s2;
        }

        if (session is not ILiveProfilerHost { LiveRuntime: { } runtime })
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        await SseExtensions.WriteSseHeadersAsync(ctx, ct);
        var (subscriberId, reader) = runtime.SubscribeControl();
        try
        {
            if (runtime.ControlState is { } control)
            {
                await WriteAsync(ctx, new LiveStreamEventDto(Kind: "control", Control: control), ct);
            }
            if (runtime.IsControlAvailable)
            {
                await WriteAsync(ctx, new LiveStreamEventDto(Kind: "capabilitiesChanged"), ct);
            }
            await WriteAsync(ctx, new LiveStreamEventDto(Kind: "heartbeat", Status: runtime.ConnectionStatus), ct);
            await DrainAsync(ctx, reader, runtime, ct);
        }
        catch (OperationCanceledException)
        {
            // Normal client disconnect.
        }
        catch (IOException)
        {
            // Kestrel can surface a forcible disconnect as IOException before ct fires.
        }
        finally
        {
            runtime.UnsubscribeControl(subscriberId);
        }
    }

    private static async Task DrainAsync(HttpContext ctx, ChannelReader<LiveStreamEventDto> reader, AttachSessionRuntime runtime, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            LiveStreamEventDto evt = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(HeartbeatTimeoutMs);
                if (!await reader.WaitToReadAsync(timeout.Token))
                {
                    return;
                }
                reader.TryRead(out evt);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await WriteAsync(ctx, new LiveStreamEventDto(Kind: "heartbeat", Status: runtime.ConnectionStatus), ct);
                continue;
            }

            if (evt != null)
            {
                await WriteAsync(ctx, evt, ct);
            }
        }
    }

    private static Task WriteAsync(HttpContext ctx, LiveStreamEventDto evt, CancellationToken ct) => SseExtensions.WriteEventAsync(ctx, evt.Kind, evt, ct);
}
