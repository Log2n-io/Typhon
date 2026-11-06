using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Host;
using Mmorpg.Terra.Params;
using Mmorpg.Asset;
using Mmorpg.Terra.Plan;
using Mmorpg.Terra.Props;

// TERRA dev host (README §5.1). The editor reaches it through Vite's /api proxy, so no CORS is needed. Loopback only.
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:5310");
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 4 << 20); // perf runs and params are small
// Scatter props: the published ASSET catalogue through ASSET's reader, from asset serve (5300) — never C:\media.
// TERRA_PROPS=placeholder forces boxes; an unreachable asset server falls back to boxes with a warning (the bundle id says which).
IPropSource props = PlaceholderPropSource.Instance;
if (Environment.GetEnvironmentVariable("TERRA_PROPS") != "placeholder")
{
    try
    {
        // Not disposed: the catalogue keeps this source for descriptor and file reads (lives as long as the host).
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var assetsUri = new Uri(Environment.GetEnvironmentVariable("TERRA_ASSETS") ?? "http://127.0.0.1:5300/");
        AssetCatalogue catalogue = await AssetCatalogue.LoadAsync(new HttpAssetSource(http, assetsUri));
        props = new CatalogueDrivenPropSource(catalogue);
        Console.WriteLine($"props: {props.Identity} ({catalogue.Count} assets)");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"props: asset server unreachable ({ex.Message}); using placeholder boxes");
    }
}

builder.Services.AddSingleton(new PlanCache(props: props));
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = WorldManifest.Json.PropertyNamingPolicy;
    o.SerializerOptions.DefaultIgnoreCondition = WorldManifest.Json.DefaultIgnoreCondition;
});

var app = builder.Build();

// TERRA/generated/: bundles and perf runs, git-ignored. Anchored on the binary (bin/<cfg>/net10.0 → TERRA), never on the
// working directory, which depends on where the host was launched from (review B5).
string generatedRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "generated"));
var bakeAllGates = new ConcurrentDictionary<string, Lazy<Task<BakeReport>>>();

app.MapGet("/api/params/schema", () => Results.Json(new { defaults = new WorldParams(), fields = ParamSchema.All() }));

app.MapPost("/api/generate", (GenerateRequest req, PlanCache cache) =>
{
    if (req is null || !ulong.TryParse(req.Seed, NumberStyles.None, CultureInfo.InvariantCulture, out ulong seed))
    {
        return Results.BadRequest(new { error = $"seed '{req?.Seed}' is not an unsigned 64-bit decimal" });
    }

    WorldParams p = req.Params ?? new WorldParams();
    try
    {
        p.Validate();
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }

    WorldPlan plan = cache.GetOrCreate(seed, p);
    return Results.Json(WorldManifest.From(plan), WorldManifest.Json);
});

app.MapGet("/api/bundles/{id}/world.json", (string id, PlanCache cache) =>
    cache.TryGet(id, out WorldPlan plan) ? Results.Json(WorldManifest.From(plan), WorldManifest.Json) : Results.NotFound());

app.MapGet("/api/bundles/{id}/map/{layer}.bin", (string id, string layer, PlanCache cache, HttpResponse resp) =>
{
    if (!cache.TryGet(id, out WorldPlan plan))
    {
        return Results.NotFound();
    }

    CoarseGrid grid = MapLayers.Get(plan, layer);
    if (grid is null)
    {
        return Results.NotFound(new { error = $"map layer '{layer}' does not exist; known: {string.Join(", ", MapLayers.Names)}" });
    }

    // The client adds ?b=<build> (WorldManifest.Build): a rebuilt generator gets new URLs, so `immutable` cannot serve
    // stale bytes across a code change that forgot to bump GeneratorVersion (review B7).
    resp.Headers.CacheControl = "public, max-age=31536000, immutable";
    return Results.Bytes(MapRaster.Encode(grid), "application/octet-stream");
});

app.MapGet("/api/bundles/{id}/chunks/{cx:int}_{cz:int}.bin", (string id, int cx, int cz, PlanCache cache, HttpResponse resp) =>
{
    if (!cache.TryGet(id, out WorldPlan plan))
    {
        return Results.NotFound(new { error = $"bundle {id} is not planned on this host; POST /api/generate first" });
    }

    if (!plan.Grid.ContainsChunk(cx, cz))
    {
        return Results.NotFound();
    }

    BakedChunk chunk = cache.GetChunk(id, cx, cz);
    if (chunk is null)
    {
        return Results.NotFound(new { error = $"bundle {id} was evicted; POST /api/generate again" }); // review B2
    }

    resp.Headers["X-Terra-Bake-Ms"] = chunk.BakeMs.ToString("F3", CultureInfo.InvariantCulture);
    resp.Headers.CacheControl = "public, max-age=31536000, immutable"; // see the map endpoint: URLs carry ?b=<build>
    return Results.Bytes(chunk.Bytes, "application/octet-stream");
});

app.MapPost("/api/bundles/{id}/bake-all", async (string id, PlanCache cache) =>
{
    if (!cache.TryGet(id, out WorldPlan plan))
    {
        return Results.NotFound();
    }

    // One bake per id at a time (review B6): concurrent calls share one task instead of writing the same files.
    Lazy<Task<BakeReport>> gate = bakeAllGates.GetOrAdd(id, _ => new Lazy<Task<BakeReport>>(
        () => Task.Run(() => BundleWriter.WriteAll(plan, Path.Combine(generatedRoot, id)))));
    try
    {
        BakeReport r = await gate.Value;
        return Results.Json(new { r.Chunks, r.Bytes, elapsed_ms = r.Elapsed.TotalMilliseconds, r.Directory });
    }
    finally
    {
        bakeAllGates.TryRemove(new KeyValuePair<string, Lazy<Task<BakeReport>>>(id, gate));
    }
});

app.MapPost("/api/perf", async (HttpRequest req) =>
{
    JsonDocument doc;
    try
    {
        doc = await JsonDocument.ParseAsync(req.Body);
    }
    catch (JsonException ex)
    {
        return Results.BadRequest(new { error = $"perf body is not JSON: {ex.Message}" }); // review B8
    }

    using (doc)
    {
        string dir = Path.Combine(generatedRoot, "perf");
        Directory.CreateDirectory(dir);
        string name = $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..8]}.json"; // unique: no overwrite
        await File.WriteAllTextAsync(Path.Combine(dir, name), JsonSerializer.Serialize(doc.RootElement, WorldManifest.Json));
        return Results.Json(new { saved = name });
    }
});

app.Run();

/// <summary>Body of <c>POST /api/generate</c>. The seed is a decimal string: 64 bits do not survive a JS number.</summary>
internal sealed record GenerateRequest(string Seed, WorldParams Params);
