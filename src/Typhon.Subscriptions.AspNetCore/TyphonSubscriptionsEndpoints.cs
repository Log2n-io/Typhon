using JetBrains.Annotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Buffers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Typhon.Engine;
using Typhon.Protocol;

namespace Typhon.Subscriptions.AspNetCore;

/// <summary>
/// The browser's door: <c>AddTyphonSubscriptions</c>, <c>MapTyphonSubscriptions</c>, <c>MapTyphonCatalog</c> — and the operator's,
/// <c>MapTyphonStats</c> and <c>MapTyphonSystemTicks</c>.
/// </summary>
/// <remarks>
/// <para>
/// Steps 1–6 of <c>design/Subscriptions/04-transport.md § 5</c>, in order: a WebSocket request, an allowed origin, the <c>typhon.3</c> subprotocol, an
/// accept with explicit keep-alive, an acceptor that may refuse, and a receive loop bounded by the protocol's caps. <b>Step 7 — capping kernel queueing
/// through <c>TCP_NOTSENT_LOWAT</c> on the upgraded socket — is not built.</b> Without it a send can complete as soon as the bytes reach a kernel buffer,
/// which tells the engine a slow client is keeping up and leaves the acknowledgement-based lag skip reading a backlog bounded by the OS rather than by us.
/// </para>
/// <para>
/// <b>No <c>permessage-deflate</c>.</b> The payloads are quantized and compress 1.1–1.5× at best, zlib state costs about 268 KB per connection, per-connection
/// compression defeats the encode-once path shared frames rest on, and it is a CRIME/BREACH-class risk on a stream that carries session state.
/// </para>
/// </remarks>
[PublicAPI]
public static class TyphonSubscriptionsEndpoints
{
    /// <summary>Set once the transport's refusal has been logged, so a misconfiguration is reported rather than repeated.</summary>
    private static int _startRefusalLogged;

    /// <summary>
    /// Registers the WebSocket transport and its options.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="configure">Configures the options; at least one allowed origin, or <c>AllowAnyOrigin()</c>.</param>
    /// <returns>The services, for chaining.</returns>
    public static IServiceCollection AddTyphonSubscriptions(this IServiceCollection services, Action<TyphonSubscriptionsOptions> configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new TyphonSubscriptionsOptions();
        configure?.Invoke(options);

        services.AddSingleton(options);
        services.AddSingleton<WebSocketSubscriptionTransport>();
        return services;
    }

    /// <summary>
    /// Maps the replication endpoint.
    /// </summary>
    /// <param name="endpoints">The host's endpoint builder.</param>
    /// <param name="pattern">The route, conventionally <c>/ws</c>.</param>
    /// <returns>The endpoint, so auth and rate limiting compose onto it.</returns>
    /// <remarks>
    /// The transport is started against the runtime on the first request rather than at mapping time, because a host maps its endpoints before it starts the
    /// runtime as often as after. Starting it lazily makes the order the operator's business instead of a documented trap.
    /// </remarks>
    public static IEndpointConventionBuilder MapTyphonSubscriptions(this IEndpointRouteBuilder endpoints, string pattern = "/ws")
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var options = endpoints.ServiceProvider.GetRequiredService<TyphonSubscriptionsOptions>();
        options.Validate();

        return endpoints.Map(pattern, static (HttpContext http) => HandleAsync(http)).WithDisplayName("Typhon subscriptions");
    }

    /// <summary>
    /// Maps the catalog endpoint, serving exactly the bytes <c>WELCOME</c> carries.
    /// </summary>
    /// <param name="endpoints">The host's endpoint builder.</param>
    /// <param name="pattern">The route, conventionally <c>/typhon/catalog.json</c>.</param>
    /// <returns>The endpoint.</returns>
    public static IEndpointConventionBuilder MapTyphonCatalog(this IEndpointRouteBuilder endpoints, string pattern = "/typhon/catalog.json")
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        return endpoints.MapGet(pattern, static async (HttpContext http) =>
        {
            var runtime = http.RequestServices.GetService<TyphonRuntime>();
            var catalog = runtime?.SubscriptionsCatalogJson ?? default;
            if (catalog.IsEmpty)
            {
                http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            http.Response.ContentType = "application/json; charset=utf-8";
            await http.Response.Body.WriteAsync(catalog, http.RequestAborted).ConfigureAwait(false);
        }).WithDisplayName("Typhon catalog");
    }

    /// <summary>
    /// Maps the operator stats endpoint: the numbers <c>08-hosting.md § 7</c> specifies — tick p50/p99 against the target, overruns, per-system µs,
    /// entities per archetype, CCU, outbound bytes, and compute versus durability wait.
    /// </summary>
    /// <param name="endpoints">The host's endpoint builder.</param>
    /// <param name="pattern">The route. Defaults to <c>/typhon/stats.json</c>, beside the catalog.</param>
    /// <returns>The endpoint, for chaining conventions.</returns>
    /// <remarks>
    /// <para>
    /// <b>Why an HTTP surface for numbers that already cross the wire.</b> The same figures reach subscribing game clients in the <c>STATS</c> block once a
    /// second — and reached nothing else, because the encoder's values live in a private array whose only exit is a frame. So the answer to "is the tick
    /// overrunning on the box I just deployed?" required writing a subscription client. This is a <c>curl</c>.
    /// </para>
    /// <para>
    /// <b>It answers with replication off.</b> <see cref="TyphonRuntime.ReadStats"/> reads the telemetry ring and the engine directly rather than the
    /// encoder, so an engine with no sessions — or whose application declared no metrics of its own — still reports its tick, its systems and its durability
    /// wait. The session figures are zero there and <c>replication.running</c> says why.
    /// </para>
    /// <para>
    /// <b>No authentication, so do not expose it to the internet unfiltered.</b> It publishes system names, archetype names and entity counts: a useful map
    /// of the running server for anyone who asks. Behind a reverse proxy, restrict it as you restrict an admin route; the design's public deployment puts it
    /// behind a 1 s edge cache and a static page rather than serving it raw.
    /// </para>
    /// <para>
    /// Written straight to the response with a <see cref="Utf8JsonWriter"/>: no DTO graph, no serializer reflection, and nothing for a trimmer or an AOT
    /// publish to lose. <c>503</c> before the runtime is registered, which is the honest answer while the host is still starting.
    /// </para>
    /// </remarks>
    public static IEndpointConventionBuilder MapTyphonStats(this IEndpointRouteBuilder endpoints, string pattern = "/typhon/stats.json")
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        return endpoints.MapGet(pattern, static async (HttpContext http) =>
        {
            var runtime = http.RequestServices.GetService<TyphonRuntime>();
            if (runtime == null)
            {
                http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            var stats = runtime.ReadStats();
            http.Response.ContentType = "application/json; charset=utf-8";
            // No-store rather than a max-age: the point of the endpoint is what the engine is doing NOW, and the design puts the 1 s cache at the edge
            // where it can be reasoned about, not in a header every intermediary interprets its own way.
            http.Response.Headers.CacheControl = "no-store";

            await using var writer = new Utf8JsonWriter(http.Response.Body);
            writer.WriteStartObject();

            writer.WriteNumber("tick"u8, stats.Tick);
            writer.WriteNumber("ticksInWindow"u8, stats.TicksInWindow);

            writer.WriteStartObject("tickMs"u8);
            writer.WriteNumber("target"u8, stats.TargetTickMs);
            writer.WriteNumber("p50"u8, stats.TickP50Ms);
            writer.WriteNumber("p99"u8, stats.TickP99Ms);
            writer.WriteNumber("overruns"u8, stats.Overruns);
            // Beside `overruns` because it is what makes that count readable: the count is measured against `target`, the 1x rate, so while the multiplier is
            // above 1 it includes ticks doing exactly what the overload manager told them to. Rising overruns at multiplier 1 is the engine falling behind;
            // rising overruns with a rising multiplier is load being shed. See RuntimeStatsSnapshot.Overruns.
            writer.WriteNumber("multiplier"u8, stats.TickMultiplier);
            writer.WriteEndObject();

            // Beside the tick, because the pair IS the reading: 12 ms of tick with 9 of it here is a disk problem, and the same 12 with 0.2 here is not.
            writer.WriteStartObject("durabilityMs"u8);
            writer.WriteNumber("waitP99"u8, stats.DurabilityWaitP99Ms);
            writer.WriteEndObject();

            writer.WriteStartObject("replication"u8);
            // A count, not a flag: a subscriptions runtime exists on every started engine, so "running" would be true on a server that replicates nothing.
            writer.WriteNumber("archetypes"u8, stats.ReplicatedArchetypes);
            writer.WriteNumber("sessions"u8, stats.Sessions);
            // Cumulative on purpose: a rate computed server-side would be a rate over a window the caller did not choose. Two reads give the caller theirs.
            writer.WriteNumber("outBytesTotal"u8, stats.NetOutBytesTotal);
            writer.WriteNumber("trackP99Ms"u8, stats.ReplicationTrackP99Ms);
            // <b>Why the server closed sessions, which only the server knows.</b> The client reads an abrupt close as 1006 and cannot tell silence from a
            // backlog from a transport fault; worse, the drain below masks a code the engine DID send once a few thousand sessions are closing at once. These
            // two are cumulative, so two reads bracket a run and say which half of the connection failed.
            writer.WriteNumber("closedSilent"u8, stats.SessionsClosedSilent);
            writer.WriteNumber("closedLagging"u8, stats.SessionsClosedLagging);
            // Beside trackP99Ms and a different quantity: that percentile covers the whole stage, most of which is chunks on worker threads, while this is the
            // part no second core can help with. Cumulative with its own denominator, because the ticks the stage was BUSY are not the ticks the engine ran.
            // Both zero unless the engine was started with phase timing on.
            writer.WriteNumber("prologueMsTotal"u8, stats.ReplicationPrologueMsTotal);
            writer.WriteNumber("prologueTicks"u8, stats.ReplicationPrologueTicks);
            // Realms visited by a serial per-realm stage, cumulative: eight per tick, each adding the realms SERVED. Held against the realms[] rows below, this
            // is what says whether the tick's realm cost follows what is served or what is merely registered (Realms D-7).
            writer.WriteNumber("realmPassSteps"u8, stats.RealmPassSteps);
            // Beside realmPassSteps although it is the realm table's and not replication's: the two are read as a ratio — serial passes against registry
            // walks — and a client computing it should not have to reach into two objects for the pair.
            writer.WriteNumber("realmPolicyEvaluations"u8, stats.RealmPolicyEvaluations);
            // <b>Why the engine sent a RESET nobody asked for</b>, cumulative: an owed set past its cap, an owed entity lost, a gap the push log no longer
            // covers. A client sees only that its store was cleared; these say whether the frame budget, the identity, or the session's own lag did it. And
            // beside them the largest backlog a session carries, a gauge, and the frames denied by cause, cumulative.
            writer.WriteNumber("owedOverflows"u8, stats.OwedOverflows);
            writer.WriteNumber("owedLosts"u8, stats.OwedLosts);
            writer.WriteNumber("logResets"u8, stats.LogResets);
            writer.WriteNumber("owedLargest"u8, stats.OwedLargest);
            writer.WriteStartObject("skipped"u8);
            writer.WriteNumber("gated"u8, stats.FramesSkipped.Gated);
            writer.WriteNumber("lagging"u8, stats.FramesSkipped.Lagging);
            writer.WriteNumber("inFlightFull"u8, stats.FramesSkipped.InFlightFull);
            writer.WriteNumber("oversize"u8, stats.FramesSkipped.Oversize);
            writer.WriteNumber("poolRefused"u8, stats.FramesSkipped.PoolRefused);
            writer.WriteNumber("owedReset"u8, stats.FramesSkipped.OwedReset);
            writer.WriteEndObject();

            // The pool those frames are lent from: what a "poolRefused" climbing with one session connected comes down to (2026-11-05).
            var pool = stats.FramePool;
            writer.WriteStartObject("framePool"u8);
            writer.WriteNumber("budgetBytes"u8, pool.BudgetBytes);
            writer.WriteNumber("committedBytes"u8, pool.CommittedBytes);
            writer.WriteNumber("blocks"u8, pool.Blocks);
            writer.WriteNumber("rented"u8, pool.Rented);
            writer.WriteNumber("budgetSkips"u8, pool.BudgetSkips);
            writer.WriteNumber("slabsReleased"u8, pool.SlabsReleased);
            writer.WriteStartArray("classes"u8);
            for (var c = 0; c < (pool.ClassBlocks?.Length ?? 0); c++)
            {
                writer.WriteStartObject();
                writer.WriteNumber("blocks"u8, pool.ClassBlocks[c]);
                writer.WriteNumber("free"u8, pool.ClassFree[c]);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();

            writer.WriteStartArray("systems"u8);
            foreach (var system in stats.Systems)
            {
                writer.WriteStartObject();
                writer.WriteString("name"u8, system.Name);
                writer.WriteNumber("meanUs"u8, system.MeanUs);

                // The rate, only when it is not "every tick". A divided system's phase is chosen by the schedule rather than declared (DSEL-04), so
                // "why did this system run on tick 7" is otherwise unanswerable from outside the process — and an operator reading a mean cost for a
                // system that ran a tenth as often as its neighbours needs to know that before comparing them.
                if (system.TickDivisor > 1)
                {
                    writer.WriteNumber("tickDivisor"u8, system.TickDivisor);
                    writer.WriteNumber("tickOffset"u8, system.TickOffset);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            writer.WriteStartArray("archetypes"u8);
            foreach (var archetype in stats.Archetypes)
            {
                writer.WriteStartObject();
                writer.WriteString("name"u8, archetype.Name);
                writer.WriteNumber("entities"u8, archetype.Entities);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            // One row per REGISTERED realm, not per served one: at scale most realms are empty, and "served": false is how a reader tells a realm that cost
            // nothing from a realm that is simply not in the list. The work figures are cumulative for the same reason the bytes above are.
            writer.WriteStartArray("realms"u8);
            foreach (var realm in stats.Realms)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id"u8, realm.Realm);
                writer.WriteNumber("generation"u8, realm.Generation);
                writer.WriteString("kind"u8, realm.Kind);
                writer.WriteString("state"u8, realm.State.ToString());
                writer.WriteBoolean("served"u8, realm.Served);
                writer.WriteNumber("divisor"u8, realm.Divisor);
                writer.WriteNumber("sessions"u8, realm.Sessions);
                writer.WriteNumber("enters"u8, realm.Enters);
                writer.WriteNumber("updates"u8, realm.Updates);
                writer.WriteNumber("leaves"u8, realm.Leaves);
                writer.WriteNumber("cellsDelivered"u8, realm.CellsDelivered);
                writer.WriteNumber("resets"u8, realm.Resets);
                writer.WriteNumber("events"u8, realm.Events);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            await writer.FlushAsync(http.RequestAborted).ConfigureAwait(false);
        }).WithDisplayName("Typhon stats");
    }

    /// <summary>
    /// Maps the per-system tick feed: every tick the telemetry ring holds after <c>?after=</c>, each system's CPU, wall time, effective cores and workers
    /// touched, in the binary layout of <see cref="SystemTicksFeed"/> — what a timeline of which system cost what is drawn from. <c>?names=1</c> adds the
    /// systems' names.
    /// </summary>
    /// <param name="endpoints">The host's endpoint builder.</param>
    /// <param name="pattern">The route. Defaults to <c>/typhon/systems/ticks</c>.</param>
    /// <returns>The endpoint, for chaining conventions.</returns>
    /// <remarks>
    /// Binary for the reason <see cref="SystemTicksFeed"/> gives; written from a pooled buffer straight into the response, so a poll allocates nothing of its
    /// own past the framework's. No authentication, like <see cref="MapTyphonStats"/>: it names every system. <c>503</c> before the runtime is registered.
    /// </remarks>
    public static IEndpointConventionBuilder MapTyphonSystemTicks(this IEndpointRouteBuilder endpoints, string pattern = "/typhon/systems/ticks")
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        return endpoints.MapGet(pattern, static async (HttpContext http) =>
        {
            var runtime = http.RequestServices.GetService<TyphonRuntime>();
            if (runtime == null)
            {
                http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            var query = http.Request.Query;
            var after = long.TryParse(query["after"], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var a)
                ? a
                : -1;
            var withNames = query["names"] == "1";
            var scheduler = runtime.Scheduler;
            var ring = runtime.Telemetry;
            var systems = scheduler.AllSystemCount;
            var names = ArrayPool<string>.Shared.Rent(Math.Max(1, systems));
            byte[] buffer = null;
            try
            {
                for (var i = 0; i < systems; i++)
                {
                    names[i] = scheduler.Systems[i]?.Name ?? string.Empty;
                }

                var span = names.AsSpan(0, systems);
                buffer = ArrayPool<byte>.Shared.Rent(SystemTicksFeed.MaxBytes(span, SystemTicksFeed.TicksAfter(ring, after) + 1, withNames));
                var length = SystemTicksFeed.Write(buffer, ring, span, scheduler.WorkerCount, after, withNames);
                http.Response.ContentType = "application/octet-stream";
                http.Response.Headers.CacheControl = "no-store";
                http.Response.ContentLength = length;
                await http.Response.Body.WriteAsync(buffer.AsMemory(0, length)).ConfigureAwait(false);
            }
            finally
            {
                if (buffer != null)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                ArrayPool<string>.Shared.Return(names, clearArray: true);
            }
        }).WithDisplayName("Typhon system ticks");
    }

    private static async Task HandleAsync(HttpContext http)
    {
        var options = http.RequestServices.GetRequiredService<TyphonSubscriptionsOptions>();
        var transport = http.RequestServices.GetRequiredService<WebSocketSubscriptionTransport>();

        // Step 1 — a WebSocket request, and nothing else. A browser that navigated here gets a plain status rather than a socket that closes immediately.
        if (!http.WebSockets.IsWebSocketRequest)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // Step 2 — the origin. A WebSocket is not subject to the same-origin policy, so this is the check that stands in for it.
        if (!options.IsOriginAllowed(http.Request.Headers.Origin))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        // Step 3 — the subprotocol. A major-version mismatch fails here, in HTTP, rather than inside a decoder that cannot assume the framing.
        if (!SupportsOurSubprotocol(http.WebSockets.WebSocketRequestedProtocols))
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var acceptor = Acceptor(http, transport);
        if (acceptor == null)
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        // Step 4 — accept with explicit keep-alive. Both values are set because the framework's defaults are two minutes and infinite, which together mean a
        // dead connection holds its session for as long as the process lives.
        using var socket = await http.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            SubProtocol = ProtocolConstants.WebSocketSubprotocol,
            KeepAliveInterval = options.KeepAliveInterval,
            KeepAliveTimeout = options.KeepAliveTimeout,
        }).ConfigureAwait(false);

        var link = new WebSocketLink(socket);
        transport.BeforeRegisterForTest?.Invoke();
        var served = transport.TryRegister(link);
        try
        {
            if (!served)
            {
                // The transport began stopping during the upgrade: no session for a server going down, and no Accept after StopAsync has swept (#1762).
                link.Close(CloseCodes.GoingAway, "server stopping");
                return;
            }

            // Step 5 — the acceptor may refuse: replication is not running, or the runtime is stopping.
            var connection = acceptor.Accept(link, new LinkInfo
            {
                Remote = RemoteEndPoint(http),
                Transport = "ws",
                SubProtocol = ProtocolConstants.WebSocketSubprotocol,
                User = http.User,
            });

            if (connection == null)
            {
                await socket.CloseOutputAsync((WebSocketCloseStatus)CloseCodes.TryAgainLater, "not accepting", http.RequestAborted).ConfigureAwait(false);
                return;
            }

            // Step 6 — the receive loop.
            await ReceiveLoopAsync(socket, link, connection, options, http.RequestAborted).ConfigureAwait(false);
        }
        finally
        {
            // Before the `using` above disposes the socket. A close frame the engine started is in flight at exactly this moment in the KICK case, and
            // disposing under it turns the code the client needed into an abort it reads as 1006.
            try
            {
                await link.DrainCloseAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                link.Dispose();
            }
            finally
            {
                // Last: the receive loop has exited and reported, so a transport stop waiting on this connection may now complete.
                transport.Unregister(link);
            }
        }
    }

    /// <summary>
    /// Reads whole messages and hands each to the connection, bounded by the protocol's caps.
    /// </summary>
    /// <param name="socket">The accepted socket.</param>
    /// <param name="link">The link, for the engine's own close.</param>
    /// <param name="connection">The engine's connection.</param>
    /// <param name="options">The operator's rails, for the inbound ceiling that applies after the first message.</param>
    /// <param name="requestAborted">The host's shutdown token.</param>
    /// <returns>The loop.</returns>
    /// <remarks>
    /// <para>
    /// <b>The cap is the first message's until the first message has been read.</b> <c>HELLO</c> may be 16 KiB because an authentication token has to fit in
    /// it; everything after it is bounded by the session's <c>clientMessageBytes</c>, which the catalog exports so an SDK batches under it. A message above
    /// the cap is closed 1009 <b>before</b> it is decoded, which is what makes the bound a defence rather than a diagnostic.
    /// </para>
    /// <para>
    /// The buffer is rented once for the connection, not per message: a client sends a few hundred bytes a few times a second, and renting per receive would
    /// put the pool on the receive path for no benefit.
    /// </para>
    /// </remarks>
    private static async Task ReceiveLoopAsync(WebSocket socket, WebSocketLink link, ISubscriptionConnection connection, TyphonSubscriptionsOptions options,
        CancellationToken requestAborted)
    {
        var cap = ProtocolConstants.HelloMaxBytes;
        var buffer = ArrayPool<byte>.Shared.Rent(cap);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, link.Closing);

        // One report, from a finally, whatever the loop does. Every path below used to report for itself, which worked until a path appeared that did not: a
        // connection whose OnMessage throws something other than a WireFormatException — an application's Admit hook, say — escaped the loop with the session
        // still open, and a session nothing ever closes holds its slot, its frames and its ingress ring for the life of the process.
        var closeCode = (ushort)0;

        try
        {
            var length = 0;
            while (socket.State == WebSocketState.Open && !stopping.IsCancellationRequested)
            {
                ValueWebSocketReceiveResult result;
                try
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(length, cap - length), stopping.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (WebSocketException)
                {
                    closeCode = CloseCodes.GoingAway;
                    return;
                }

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    closeCode = CloseCodes.Normal;
                    return;
                }

                if (result.MessageType != WebSocketMessageType.Binary)
                {
                    // Text on a binary protocol is a framing error, and a client that sent one cannot be assumed to parse anything that follows.
                    closeCode = CloseCodes.ProtocolError;
                    link.Close(CloseCodes.ProtocolError, "binary only");
                    return;
                }

                length += result.Count;
                if (!result.EndOfMessage)
                {
                    if (length == cap)
                    {
                        // Refused by its length, before a byte of it is decoded — and the client is TOLD, rather than having its socket disposed under it,
                        // which it would read as a network fault (1006) indistinguishable from a dropped connection.
                        closeCode = CloseCodes.MessageTooBig;
                        link.Close(CloseCodes.MessageTooBig, "message too big");
                        return;
                    }

                    continue;
                }

                connection.OnMessage(buffer.AsSpan(0, length));
                length = 0;

                // The first message is HELLO and may be 16 KiB, because a client must be able to send a token before it has been told any limit. Everything
                // after it is bounded by the transport's own ceiling, under which the session's clientMessageBytes still applies in the engine.
                if (cap != options.MaxInboundMessageBytes)
                {
                    cap = options.MaxInboundMessageBytes;
                    if (cap > buffer.Length)
                    {
                        var grown = ArrayPool<byte>.Shared.Rent(cap);
                        ArrayPool<byte>.Shared.Return(buffer);
                        buffer = grown;
                    }

                    // Rent may hand back more than was asked for, and reading into all of it would quietly raise the ceiling this line exists to set.
                    cap = Math.Min(cap, buffer.Length);
                }
            }

            // The loop ended because the engine closed the session, or the host is stopping.
            closeCode = link.CloseCode == 0 ? CloseCodes.GoingAway : link.CloseCode;
        }
        finally
        {
            try
            {
                connection.OnClosed(closeCode == 0 ? CloseCodes.GoingAway : closeCode, null);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private static bool SupportsOurSubprotocol(System.Collections.Generic.IList<string> requested)
    {
        // A client that requested nothing is accepted: only browsers are obliged to send the header, and the handshake's own version check is what actually
        // decides compatibility. A client that requested something else is refused, because it expects framing this endpoint does not speak.
        if (requested.Count == 0)
        {
            return true;
        }

        for (var i = 0; i < requested.Count; i++)
        {
            if (string.Equals(requested[i], ProtocolConstants.WebSocketSubprotocol, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static ISubscriptionAcceptor Acceptor(HttpContext http, WebSocketSubscriptionTransport transport)
    {
        if (transport.IsStopped)
        {
            return null;
        }

        var acceptor = transport.Acceptor;
        if (acceptor != null)
        {
            return acceptor;
        }

        // First request: bind the transport to the runtime now, so a host that maps its endpoints before starting the runtime works as well as one that maps
        // them after. Two requests racing here both call Start, and the second is harmless — the runtime hands out the same acceptor.
        var runtime = http.RequestServices.GetService<TyphonRuntime>();
        if (runtime == null)
        {
            return null;
        }

        try
        {
            runtime.StartSubscriptionTransport(transport);
        }
        catch (InvalidOperationException error)
        {
            // The runtime has not started, or declares no subscriptions. Both are 503 to the client — it should retry — but to the operator they are a
            // configuration mistake whose diagnosis is in the exception text, and an endpoint that answers 503 forever with nothing in the log is
            // indistinguishable from one that is merely busy. Logged once: this runs on every request until the runtime starts.
            if (Interlocked.Exchange(ref _startRefusalLogged, 1) == 0)
            {
                http.RequestServices.GetService<ILoggerFactory>()
                    ?.CreateLogger(typeof(TyphonSubscriptionsEndpoints))
                    .LogWarning(error, "The Typhon subscriptions endpoint cannot start its transport, and will answer 503 until the runtime is started.");
            }

            return null;
        }

        return transport.Acceptor;
    }

    private static System.Net.EndPoint RemoteEndPoint(HttpContext http)
    {
        var address = http.Connection.RemoteIpAddress;
        return address == null ? null : new System.Net.IPEndPoint(address, http.Connection.RemotePort);
    }
}
