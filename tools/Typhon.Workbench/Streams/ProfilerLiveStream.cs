using System.Threading.Channels;
using Typhon.Workbench.Dtos.Profiler;
using Typhon.Workbench.Sessions;
using WbSession = Typhon.Workbench.Sessions.ISession;

namespace Typhon.Workbench.Streams;

/// <summary>
/// SSE stream of growth-deltas for an Attach session (#289 unified pipeline; retyped for #308).
/// Emits a full <c>metadata</c> snapshot on connect / reconnect, then per-tick / per-chunk / 1 Hz
/// metrics deltas as the builder grows the in-memory cache. Each delta ships as a typed SSE event
/// (<c>event: tickSummariesAdded</c> etc.) — clients install one <c>addEventListener</c> per kind for
/// clean TypeScript narrowing instead of switching on a discriminator inside the JSON payload.
/// <c>heartbeat</c> on connection-state changes and on 5 s idle timeouts; <c>shutdown</c> when the
/// engine ends the session; <c>control</c> with the engine's echoed control state (ADR-078). A subscriber here keeps a remote
/// hold's lease alive.
/// </summary>
public static class ProfilerLiveStream
{
    private const int HeartbeatTimeoutMs = 5000;

    public static async Task HandleAsync(
        Guid sessionId,
        HttpContext ctx,
        SessionManager sessions,
        CancellationToken ct)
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

        // Any session that is watching a live engine streams — an Attach session always, a database session while its
        // application holds it. Kind is the wrong question here; #617 moved panel visibility onto capability for exactly
        // this reason and the live stream is the same shape of decision.
        if (session is not ILiveProfilerHost { LiveRuntime: { } liveRuntime })
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        await SseExtensions.WriteSseHeadersAsync(ctx, ct);

        var runtime = liveRuntime;
        // Drain buffered summaries to the existing subscribers BEFORE joining, so this connection does not receive them twice — once in the metadata
        // snapshot written below, once in the next coalesced batch. See FlushPendingSummariesBeforeSubscribe.
        runtime.FlushPendingSummariesBeforeSubscribe();
        var (subscriberId, reader) = runtime.Subscribe();

        try
        {
            // Emit current state on connect so the client doesn't have to wait for the next event cycle. The metadata DTO
            // is a full grown-so-far snapshot — clients use it to seed their store and then apply incoming deltas.
            if (runtime.Metadata != null)
            {
                await WriteEventAsync(ctx, new LiveStreamEventDto(Kind: "metadata", Metadata: runtime.Metadata), ct);
            }
            // Replay accumulated thread-info mappings so the client doesn't depend on chunks loading first to know slot names.
            foreach (var info in runtime.GetThreadInfosSnapshot())
            {
                await WriteEventAsync(ctx, new LiveStreamEventDto(Kind: "threadInfoAdded", ThreadInfo: info), ct);
            }
            // #805: seed the capture state on connect. Without this a client that subscribes between two transitions
            // would render "not recording" through an entire in-flight window, since deltas only fire on change.
            await WriteEventAsync(ctx, new LiveStreamEventDto(Kind: "captureStateChanged", CaptureState: runtime.CaptureState), ct);
            // #1083: and the realm capability, for the same reason one field over — this one learned the hard way.
            //
            // An attach session earns SessionCapability.Realms from its own stream, and the runtime announces it with a
            // single `capabilitiesChanged` delta on the transition. The first per-realm record lands within the first
            // ticks of attaching, which is BEFORE the browser has opened this stream: the delta went to no subscribers,
            // and because it fires exactly once it never came again. The client kept the capability set it was handed at
            // attach, so the Realms view stayed absent from the View menu and the palette over a session the server had
            // already granted it to — observed live, after the same bug had been "fixed" once at the server end.
            //
            // Replaying it here is what makes the announcement independent of arrival order: a late subscriber, a
            // reconnect and a second tab all learn it.
            // The control capability (ADR-078) is granted the same way, mid-stream, after the engine accepts the token — usually before the browser
            // subscribes. Same replay, same reason.
            if (runtime.HasRealmTelemetry || runtime.IsControlAvailable)
            {
                await WriteEventAsync(ctx, new LiveStreamEventDto(Kind: "capabilitiesChanged"), ct);
            }
            // Seed the engine's control state: deltas fire on change and on the engine's ~1 s resend, and the transport must not render "unknown"
            // for that second.
            if (runtime.ControlState is { } control)
            {
                await WriteEventAsync(ctx, new LiveStreamEventDto(Kind: "control", Control: control), ct);
            }
            await WriteEventAsync(ctx, new LiveStreamEventDto(Kind: "heartbeat", Status: runtime.ConnectionStatus), ct);

            await DrainLoopAsync(ctx, reader, runtime, ct);
        }
        catch (OperationCanceledException)
        {
            // Normal client disconnect.
        }
        catch (IOException)
        {
            // Kestrel can surface forcible disconnect as IOException before ct fires.
        }
        finally
        {
            runtime.Unsubscribe(subscriberId);
        }
    }

    private static async Task DrainLoopAsync(
        HttpContext ctx,
        ChannelReader<LiveStreamEventDto> reader,
        AttachSessionRuntime runtime,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            LiveStreamEventDto evt = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(HeartbeatTimeoutMs);

                if (await reader.WaitToReadAsync(timeout.Token))
                {
                    if (!reader.TryRead(out evt))
                    {
                        continue;
                    }
                }
                else
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await WriteEventAsync(
                    ctx,
                    new LiveStreamEventDto(Kind: "heartbeat", Status: runtime.ConnectionStatus),
                    ct);
                continue;
            }

            if (evt != null)
            {
                await WriteEventAsync(ctx, evt, ct);
            }
        }
    }

    /// <summary>
    /// Emits one <see cref="LiveStreamEventDto"/> as a typed SSE event. The <see cref="LiveStreamEventDto.Kind"/>
    /// becomes the <c>event:</c> line; <see cref="JsonIgnoreAttribute"/> on <c>Kind</c> keeps it out of the
    /// payload so the wire stays clean.
    /// </summary>
    private static Task WriteEventAsync(HttpContext ctx, LiveStreamEventDto evt, CancellationToken ct)
        => SseExtensions.WriteEventAsync(ctx, evt.Kind, evt, ct);
}
