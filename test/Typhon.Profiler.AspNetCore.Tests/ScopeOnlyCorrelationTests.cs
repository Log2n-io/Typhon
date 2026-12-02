using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;
using Typhon.Engine;

namespace Typhon.Profiler.AspNetCore.Tests;

/// <summary>
/// The registration a host gets with the correlation switch on and the profiler off (#1729): the listener alone, so a request has a trace id that
/// <see cref="CausalScope.Capture"/> carries to the tick, and no recording middleware, since the profiler that would read its records is off.
/// </summary>
/// <remarks>
/// The flags are process-wide and this suite's process turns the profiler on, so the profiler-off branch is driven through
/// <see cref="TyphonRequestCorrelationExtensions.Register"/> with <c>records: false</c>, which is exactly what the public entry point calls then.
/// </remarks>
[TestFixture]
[NonParallelizable] // the activity listener is process-global
public class ScopeOnlyCorrelationTests
{
    [Test]
    public async Task Without_the_profiler_a_request_has_a_capturable_trace_id_and_no_recording_middleware()
    {
        IServiceCollection registered = null;
        CausalId captured = default;
        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s =>
                {
                    s.AddRouting();
                    TyphonRequestCorrelationExtensions.Register(s, records: false);
                    registered = s;
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapGet("/stage", async () =>
                    {
                        // What an application does before staging work into the tick: capture the cause, here after an await.
                        await Task.Yield();
                        captured = CausalScope.Capture();
                        return Results.Text("ok");
                    }));
                }))
            .StartAsync();

        const string traceId = "0af7651916cd43dd8448eb211c80319c";
        using var request = new HttpRequestMessage(HttpMethod.Get, "/stage");
        request.Headers.Add("traceparent", $"00-{traceId}-b7ad6b7169203331-01");
        await host.GetTestClient().SendAsync(request);
        await host.StopAsync();

        Assert.That(captured, Is.EqualTo(CausalId.FromTraceId(System.Diagnostics.ActivityTraceId.CreateFromString(traceId))),
            "the request's trace id is what the handler captures");
        Assert.That(registered.Any(d => d.ImplementationType == typeof(RequestCorrelationStartupFilter)), Is.False,
            "no recording middleware without the profiler");
    }
}
