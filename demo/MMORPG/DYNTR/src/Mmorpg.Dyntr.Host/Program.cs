using System.Globalization;
using Mmorpg.Asset;
using Mmorpg.Dyntr.Host;
using Mmorpg.Dyntr.Stamps;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Host;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;
using Mmorpg.Terra.Props;

// DYNTR dev host (DYNTR/README.md). Serves TERRA's API shape (TERRA README §5.1) from TERRA's library and public PlanCache, so
// TERRA's web modules stream from it unchanged, plus DYNTR's own endpoints under /api/dyntr. Loopback only; the web app
// reaches it through Vite's /api proxy.
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:5330");
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 4 << 20);

// Props exactly as TERRA's host picks them (ASSET catalogue from asset serve, placeholder boxes as fallback), so the bundle id and
// the base bytes are the same as TERRA's for the same seed and params. DYNTR_PROPS=placeholder forces boxes.
IPropSource props = PlaceholderPropSource.Instance;
if (Environment.GetEnvironmentVariable("DYNTR_PROPS") != "placeholder")
{
    try
    {
        // Not disposed: the catalogue keeps the source for descriptor reads for the life of the host.
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var assetsUri = new Uri(Environment.GetEnvironmentVariable("DYNTR_ASSETS") ?? "http://127.0.0.1:5300/");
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
builder.Services.AddSingleton<ChunkService>();
builder.Services.AddSingleton<WearService>();
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = WorldManifest.Json.PropertyNamingPolicy;
    o.SerializerOptions.DefaultIgnoreCondition = WorldManifest.Json.DefaultIgnoreCondition;
});

var app = builder.Build();

// --- TERRA's API shape -------------------------------------------------------------------------------------------------------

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

    resp.Headers.CacheControl = "public, max-age=31536000, immutable"; // the client adds ?b=<build>
    return Results.Bytes(MapRaster.Encode(grid), "application/octet-stream");
});

// Base chunks at TERRA's URL (revision 0), and any revision at chunks/<cx>_<cz>@<rev>.bin (rnd-dynamic-terrain.md §2.2).
app.MapGet("/api/bundles/{id}/chunks/{name}", (string id, string name, ChunkService chunks, HttpResponse resp) =>
{
    if (!TryParseChunkName(name, out int cx, out int cz, out int rev))
    {
        return Results.NotFound(new { error = $"'{name}' is not <cx>_<cz>.bin or <cx>_<cz>@<rev>.bin" });
    }

    if (!chunks.Plans.TryGet(id, out WorldPlan plan))
    {
        return Results.NotFound(new { error = $"bundle {id} is not planned on this host; POST /api/generate first" });
    }

    if (!plan.Grid.ContainsChunk(cx, cz))
    {
        return Results.NotFound();
    }

    BakedChunk chunk = chunks.Get(id, cx, cz, rev);
    if (chunk is null)
    {
        return Results.NotFound(new { error = $"chunk {cx}_{cz}@{rev} of bundle {id} is not available" });
    }

    resp.Headers["X-Terra-Bake-Ms"] = chunk.BakeMs.ToString("F3", CultureInfo.InvariantCulture);
    resp.Headers.CacheControl = "public, max-age=31536000, immutable"; // names carry the revision; ?b=<build> the generator
    return Results.Bytes(chunk.Bytes, "application/octet-stream");
});

// --- DYNTR -------------------------------------------------------------------------------------------------------------------

app.MapGet("/api/dyntr/status", (PlanCache cache) => Results.Json(new { host = "dyntr", props = cache.PropSource, plans = cache.PlanCount }));

// Stamps (D1, rnd-dynamic-terrain.md §2, §5.1). Every edit answers with the chunks whose revision changed.
static object EditJson(StampEditResult r, StampWorld w) => new
{
    accepted = r.Accepted,
    reasons = r.Reasons,
    bake_ms = r.BakeMs,
    dirty = r.Dirty.Count,
    changed = r.Changed.Select(c => new[] { c.Cx, c.Cz, c.Revision }).ToArray(),
    max_water_level = double.IsFinite(r.MaxWaterLevel) ? r.MaxWaterLevel : (double?)null,
    rules = w.Rules,
    stamps = w.Stamps,
};

app.MapGet("/api/dyntr/stamps/{id}", (string id, ChunkService chunks) =>
    chunks.Stamps(id) is { } w
        ? Results.Json(new { stamps = w.Stamps, rules = w.Rules, revisions = w.Revisions().Select(r => new[] { r.Cx, r.Cz, r.Revision }).ToArray() })
        : Results.NotFound());

app.MapPost("/api/dyntr/stamps/{id}", (string id, Stamp stamp, ChunkService chunks) =>
{
    if (chunks.Stamps(id) is not { } w)
    {
        return Results.NotFound();
    }

    // Id 0 = a new stamp: the server assigns it (0 always means "no id").
    Stamp s = stamp.Id == 0 ? stamp with { Id = w.NewId() } : stamp;
    return Results.Json(EditJson(w.Place(s), w));
});

app.MapDelete("/api/dyntr/stamps/{id}/{stampId:long}", (string id, long stampId, ChunkService chunks) =>
    chunks.Stamps(id) is { } w ? Results.Json(EditJson(w.Remove(stampId), w)) : Results.NotFound());

app.MapPost("/api/dyntr/stamps/{id}/rules", (string id, StampRules rules, ChunkService chunks) =>
{
    if (chunks.Stamps(id) is not { } w)
    {
        return Results.NotFound();
    }

    try
    {
        return Results.Json(EditJson(w.SetRules(rules), w));
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// Wear (D2, rnd-dynamic-terrain.md §3, §5.2).
app.MapGet("/api/dyntr/wear/settings", (WearService wear) => Results.Json(new { settings = wear.Settings, bundle = wear.BundleId }));

app.MapPost("/api/dyntr/wear/settings", (WearSettings s, WearService wear) =>
{
    try
    {
        wear.Apply(s);
        return Results.Json(new { settings = wear.Settings });
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/dyntr/wear/{id}/start", (string id, WearService wear) =>
    wear.Start(id) ? Results.Json(new { started = id }) : Results.NotFound(new { error = $"bundle {id} is not planned on this host" }));

app.MapPost("/api/dyntr/wear/pause/{paused:bool}", (bool paused, WearService wear) =>
{
    wear.Pause(paused);
    return Results.Json(new { paused });
});

app.MapGet("/api/dyntr/wear/stats", (WearService wear) => Results.Json(wear.Stats()));

// Dev tool: walk a straight trail by hand (screenshots, checks). Body: { x0, z0, x1, z1, passes }.
app.MapPost("/api/dyntr/wear/{id}/walk", (string id, WalkRequest r, WearService wear) =>
    wear.Walk(id, r.X0, r.Z0, r.X1, r.Z1, r.Passes)
        ? Results.Json(new { walked = r.Passes })
        : Results.BadRequest(new { error = "wear not started on this bundle, passes outside 1…10 000, or segment over 2 km" }));

// A bundle the simulation is not bound to has no wear: an empty map, not an error (the editor polls before any start).
app.MapGet("/api/dyntr/wear/{id}/revisions", (string id, WearService wear) =>
    Results.Json(wear.Revisions(id) ?? new { sim_s = 0.0, chunks = Array.Empty<int[]>() }));

app.MapGet("/api/dyntr/wear/{id}/walkers", (string id, WearService wear) =>
    wear.Walkers(id, 4096) is { } w ? Results.Json(w) : Results.NotFound());

// Tiles: <cx>_<cz>@<rev>.u8 (u8 per cell, the D25 layer format) or .s2 (2-bit states, §3.2). Only the current revision is held.
app.MapGet("/api/dyntr/wear/{id}/tiles/{name}", (string id, string name, WearService wear, HttpResponse resp) =>
{
    bool states = name.EndsWith(".s2", StringComparison.Ordinal);
    if (!states && !name.EndsWith(".u8", StringComparison.Ordinal))
    {
        return Results.NotFound();
    }

    if (!TryParseChunkName(name[..^3] + ".bin", out int cx, out int cz, out int rev) || rev == 0)
    {
        return Results.NotFound(new { error = $"'{name}' is not <cx>_<cz>@<rev>.u8|.s2" });
    }

    byte[] bytes = wear.Tile(id, cx, cz, rev, states);
    if (bytes is null)
    {
        return Results.NotFound(new { error = $"tile {cx}_{cz}@{rev} is not the current revision" });
    }

    resp.Headers.CacheControl = "public, max-age=31536000, immutable"; // a revision names one content for ever
    return Results.Bytes(bytes, "application/octet-stream");
});

app.Run();

static bool TryParseChunkName(string name, out int cx, out int cz, out int rev)
{
    cx = cz = rev = 0;
    if (!name.EndsWith(".bin", StringComparison.Ordinal))
    {
        return false;
    }

    ReadOnlySpan<char> s = name.AsSpan(0, name.Length - 4);
    int at = s.IndexOf('@');
    if (at >= 0)
    {
        if (!int.TryParse(s[(at + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out rev))
        {
            return false;
        }

        s = s[..at];
    }

    int us = s.IndexOf('_');
    return us > 0
        && int.TryParse(s[..us], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out cx)
        && int.TryParse(s[(us + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out cz);
}

/// <summary>Body of <c>POST /api/dyntr/wear/{id}/walk</c>.</summary>
internal sealed record WalkRequest(double X0, double Z0, double X1, double Z1, int Passes);

/// <summary>Body of <c>POST /api/generate</c> (TERRA's shape). The seed is a decimal string: 64 bits do not survive a JS number.</summary>
internal sealed record GenerateRequest(string Seed, WorldParams Params);
