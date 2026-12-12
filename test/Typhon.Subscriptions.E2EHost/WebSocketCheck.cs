using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Typhon.Client;
using Typhon.Engine;
using Typhon.Profiler.AspNetCore;
using Typhon.Protocol;
using Typhon.Subscriptions.AspNetCore;

namespace Typhon.Subscriptions.E2EHost;

// Run the actual .NET client and Kestrel in the published binary. A successful handshake alone never exercises
// the client's frame decoder or the server's component projections.
internal static class WebSocketCheck
{
    internal static async Task RunAsync(TyphonRuntime runtime, string kind)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(runtime);
        builder.Services.AddTyphonRequestCorrelation();
        builder.Services.AddTyphonSubscriptions(o => o.AllowedOrigins.Add("http://127.0.0.1"));

        await using var app = builder.Build();
        app.UseWebSockets();
        app.MapTyphonCatalog();
        app.MapTyphonSubscriptions();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await app.StartAsync(timeout.Token);
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var catalog = await http.GetByteArrayAsync("/typhon/catalog.json", timeout.Token);
            if (!catalog.AsSpan().SequenceEqual(runtime.SubscriptionsCatalogJson.Span))
            {
                throw new InvalidOperationException("The HTTP catalog differs from the running world's catalog.");
            }

            const ulong token = (1UL << 60) + 1;
            var collector = new EventCollector();
            var events = new List<ReceivedEvent>();
            var echoed = new TaskCompletionSource<ReceivedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var client = new TyphonClient(new ClientOptions
            {
                Endpoint = new UriBuilder(http.BaseAddress) { Scheme = "ws", Path = "/ws" }.Uri,
                Kind = kind,
                Reconnect = false,
                Events = collector,
            });
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.FrameApplied += store =>
            {
                collector.TakeFrame(events);
                foreach (var message in events)
                {
                    if (message.Name == "E2eEchoed")
                    {
                        echoed.TrySetResult(message);
                    }
                }

                if (store.Frames == 3)
                {
                    received.SetResult();
                }
            };

            await client.ConnectAsync(timeout.Token);
            var values = new RecordValues
            {
                ["Value"] = FieldValue.Of(42),
                ["Code"] = FieldValue.Of(12345),
                ["Token"] = FieldValue.OfUInt64(token),
            };
            await client.SendCommandAsync("E2eEcho", values, timeout.Token);
            await received.Task.WaitAsync(timeout.Token);
            var echo = await echoed.Task.WaitAsync(timeout.Token);
            if (echo.Numbers["Value"][0] != 42 || echo.Numbers["Code"][0] != 12345 || echo.Integers["Token"][0] != token)
            {
                throw new InvalidOperationException("The echoed command changed on the wire.");
            }
            await client.CloseAsync().WaitAsync(timeout.Token);
            Console.WriteLine("WebSocket catalog, frames and command round trip verified.");
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
