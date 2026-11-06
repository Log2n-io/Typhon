using System.Globalization;
using System.Text.Json;
using Mmorpg.Asset;
using Mmorpg.Dungn;
using Mmorpg.Dungn.Bundle;
using Mmorpg.Dungn.Params;
using Mmorpg.Dungn.Tiles;

// DUNGN dev host (README §6.1). The viewer reaches it through Vite's /api proxy (same origin, no CORS).
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:5320");
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = DungeonManifest.Json.PropertyNamingPolicy;
    foreach (var c in DungeonManifest.Json.Converters)
    {
        o.SerializerOptions.Converters.Add(c);
    }
});

var app = builder.Build();

// DUNGN/generated/: perf runs, batch reports; git-ignored. Located from the project folder, not the working directory.
string generatedRoot = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, "..", "..", "generated"));
ITileSource placeholders = new PlaceholderTileSource();
// The kit: ASSET's catalogue on asset serve (5300), loaded on first use and kept (a new catalogue = restart the host).
string catalogueUrl = builder.Configuration["Catalogue"] ?? "http://127.0.0.1:5300";
var kit = new Lazy<Task<CatalogueTileSource>>(() => CatalogueTileSource.LoadAsync(new HttpAssetSource(new HttpClient(), new Uri(catalogueUrl))));
var cache = new BundleCache(64);

app.MapGet("/api/params/schema", () => Results.Json(new { defaults = new DungeonParams(), fields = ParamSchema.All() }, DungeonManifest.Json));

app.MapPost("/api/generate", async (GenerateRequest req) =>
{
    if (!ulong.TryParse(req.Seed, NumberStyles.None, CultureInfo.InvariantCulture, out ulong seed))
    {
        return Results.BadRequest(new { error = $"seed '{req.Seed}' is not an unsigned 64-bit decimal" });
    }

    DungeonParams p = req.Params ?? new DungeonParams();
    string requestKey = $"{seed}|{JsonSerializer.Serialize(p, DungeonManifest.Canonical)}";
    if (!cache.TryGetByRequest(requestKey, out GenerationResult r))
    {
        try
        {
            ITileSource tiles = p.Tiles == "kit" ? await kit.Value : placeholders;
            r = DungeonGenerator.Generate(seed, p, tiles);
        }
        catch (Exception ex) when (ex is AssetFormatException or HttpRequestException)
        {
            return Results.Problem($"catalogue at {catalogueUrl}: {ex.Message}", statusCode: 503);
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            // The generator refused its own output (e.g. overlapping rooms): a reportable result, not a crash.
            return Results.UnprocessableEntity(new { error = ex.Message });
        }

        cache.Add(requestKey, r);
    }

    return Results.Json(
        new
        {
            bundle_id = r.Manifest.BundleId,
            manifest = r.Manifest,
            checks = new { issues = r.Issues, gaps = r.Gaps },
            stats = new { total_ms = r.TotalMs, stages = r.Stats, pieces = r.PieceCount, layout = r.Layout },
        },
        DungeonManifest.Json);
});

app.MapGet("/api/bundles/{id}/{file}", (string id, string file) =>
{
    if (!cache.TryGetById(id, out GenerationResult r))
    {
        return Results.NotFound(new { error = $"bundle {id} is not on this host; POST /api/generate first" });
    }

    return file switch
    {
        BundleIo.ManifestFile => Results.Bytes(r.ManifestBytes, "application/json"),
        BundleIo.TilesFile => Results.Bytes(r.TilesBin, "application/octet-stream"),
        BundleIo.WalkFile => Results.Bytes(r.WalkBin, "application/octet-stream"),
        _ => Results.NotFound(),
    };
});

app.MapPost("/api/perf", async (HttpRequest req) =>
{
    string dir = Path.Combine(generatedRoot, "perf");
    Directory.CreateDirectory(dir);
    string path = Path.Combine(dir, $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.json");
    await using (FileStream f = new(path, FileMode.CreateNew))
    {
        await req.Body.CopyToAsync(f);
    }

    return Results.Json(new { saved = path });
});

app.Run();

internal sealed record GenerateRequest(string Seed, DungeonParams Params);

/// <summary>
/// Least-recently-added bundle cache, by request (seed + canonical params) and by bundle id, under one lock: a bundle
/// just generated is never evicted between its POST and its GETs by a concurrent request.
/// </summary>
internal sealed class BundleCache(int capacity)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, GenerationResult> _byRequest = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GenerationResult> _byId = new(StringComparer.Ordinal);
    private readonly Queue<(string Request, string Id)> _order = new();

    public bool TryGetByRequest(string request, out GenerationResult r)
    {
        lock (_lock)
        {
            return _byRequest.TryGetValue(request, out r);
        }
    }

    public bool TryGetById(string id, out GenerationResult r)
    {
        lock (_lock)
        {
            return _byId.TryGetValue(id, out r);
        }
    }

    public void Add(string request, GenerationResult r)
    {
        lock (_lock)
        {
            if (_byRequest.ContainsKey(request))
            {
                return;
            }

            while (_order.Count >= capacity)
            {
                (string oldRequest, string oldId) = _order.Dequeue();
                _byRequest.Remove(oldRequest);
                _byId.Remove(oldId);
            }

            _byRequest[request] = r;
            _byId[r.Manifest.BundleId] = r;
            _order.Enqueue((request, r.Manifest.BundleId));
        }
    }
}
