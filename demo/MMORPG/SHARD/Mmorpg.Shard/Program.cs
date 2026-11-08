using System.Net;
using Mmorpg.Gates;
using Mmorpg.Netwk;
using Mmorpg.Shard;
using Typhon.Subscriptions.AspNetCore;

string Arg(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

var mmorpg = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
var options = new ShardOptions
{
    WorldBundle = Arg("--world") ?? Path.Combine(mmorpg, "TERRA/generated/bundles/dev-8k-seed1"),
    AssetsDirectory = Arg("--assets") ?? Path.Combine(mmorpg, "ASSET/build/assets"),
    CatalogueVersion = int.Parse(Arg("--catalogue") ?? "0"),
    Port = int.Parse(Arg("--port") ?? "5400"),

    // Network sweep knobs (SHARD README §3.1): none changes code.
    MotionToleranceM = double.Parse(Arg("--tolerance") ?? "0.5", System.Globalization.CultureInfo.InvariantCulture),
    BandTolerance = (Arg("--band-tol") ?? "on") != "off",
    CheckOverlap = args.Contains("--ac3"),
    SpawnTown = int.Parse(Arg("--spawn-town") ?? "0"),
    TraceNames = Arg("--trace-names")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
    TraceFile = Arg("--trace-file") ?? "position-trace.csv",
    HeadingToleranceDeg = double.Parse(Arg("--heading-tol") ?? "5", System.Globalization.CultureInfo.InvariantCulture),
    DistanceBands = (Arg("--bands") ?? "on") != "off",
    BotRadiusM = double.Parse(Arg("--bot-radius") ?? "64", System.Globalization.CultureInfo.InvariantCulture),
};

// --dump-catalog <path>: build and start the runtime, write the catalog, exit. NETWK's TS codegen runs on it (SHARD README §4).
var dumpAt = Array.IndexOf(args, "--dump-catalog");
if (dumpAt >= 0)
{
    var path = dumpAt + 1 < args.Length ? args[dumpAt + 1] : "catalog.json";
    using var dump = new ShardHost(options);
    dump.Build();
    dump.Start();
    File.WriteAllBytes(path, dump.CatalogJson.ToArray());
    Console.WriteLine($"catalog: {dump.CatalogJson.Length} B -> {Path.GetFullPath(path)}");
    return 0;
}

using var shard = new ShardHost(options);
shard.Build();

// MotorParams as the client steps with them (README §3.1), and their hash as a decode check. Bundle and catalogue: the client loads exactly
// these and refuses the connect otherwise.
var motorJson = System.Text.Json.JsonSerializer.Serialize(shard.MotorParams, new System.Text.Json.JsonSerializerOptions { IncludeFields = true });
var motorHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(motorJson)));

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, options.Port));
builder.Services.AddSingleton(shard.Runtime);
// Browser origins allowed on /ws: CLINT (5351) and the Workbench (5173) by default; --allow-origin <url> (repeatable) adds LAN origins.
var origins = new List<string> { "http://localhost:5351", "http://localhost:5173" };
for (var i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--allow-origin")
    {
        origins.Add(args[i + 1]);
    }
}

builder.Services.AddTyphonSubscriptions(o =>
{
    foreach (var origin in origins)
    {
        o.AllowOrigin(origin);
    }
});
var app = builder.Build();
app.UseWebSockets();
app.MapTyphonSubscriptions("/ws");
app.MapTyphonCatalog("/typhon/catalog.json");

app.MapPost("/auth/login", (LoginRequest req, HttpContext http) =>
{
    var ip = http.Connection.RemoteIpAddress?.ToString() ?? "?";
    if (!shard.Logins.TryTake(ip))
    {
        return Results.StatusCode(429);
    }

    var error = shard.Tickets.TryIssue(req?.Name, isBot: false, out var ticket);
    return error switch
    {
        LoginError.None => Results.Ok(new LoginReply(
            // A path, not an absolute URL: the client dials it on its own origin (CLINT proxies /ws), so LAN browsers work.
            ticket.Token, "/ws", options.TickRateHz, motorJson, motorHash, shard.BundleId, shard.BundleBuild, shard.CatalogueVersion)),
        LoginError.NameTaken => Results.Conflict(error.ToString()),
        _ => Results.BadRequest(error.ToString()),
    };
});

// --bot-tokens <n> <file>: issue n bot tickets and write their tokens, one per line, for BOTRS (HTTP login is rate-limited and cannot feed a
// swarm; SWG lesson). Bots connect over the built-in TCP listener on --bot-port (loopback).
var botAt = Array.IndexOf(args, "--bot-tokens");
if (botAt >= 0)
{
    var n = int.Parse(args[botAt + 1]);
    var lines = new List<string>(n);
    for (var i = 0; i < n; i++)
    {
        if (shard.Tickets.TryIssue($"bot{i:D5}", isBot: true, out var t) == LoginError.None)
        {
            lines.Add(t.Token);
        }
    }

    File.WriteAllLines(args[botAt + 2], lines);
    Console.WriteLine($"bot tokens: {lines.Count} -> {Path.GetFullPath(args[botAt + 2])}");
}

shard.Start();
var botPortAt = Array.IndexOf(args, "--bot-port");
var botPort = botPortAt >= 0 ? int.Parse(args[botPortAt + 1]) : options.Port + 1;
shard.Runtime.StartSubscriptionTransport(new Typhon.Engine.TcpSubscriptionTransport(new Typhon.Engine.TcpSubscriptionOptions { Port = botPort }));
Console.WriteLine($"shard: http://localhost:{options.Port} (ws /ws, /auth/login), bots tcp://127.0.0.1:{botPort}, {options.TickRateHz} Hz, " +
                  $"world {shard.BundleId}/{shard.BundleBuild}, catalogue-{shard.CatalogueVersion}.json, tolerance {options.MotionToleranceM} m, " +
                  $"heading {options.HeadingToleranceDeg}°, bands {(options.DistanceBands ? "on" : "off")}/band-tol {(options.BandTolerance ? "on" : "off")}, radius player {options.PlayerRadiusM} / bot {options.BotRadiusM} m");
// Every 5 s: how often y had to be sent (off terrain = on a collider; airborne) — the network report's y attribution.
// --alloc-probe: sum GC allocation samples by type, printed every 10 s (diagnostics; SHARD README §9.4).
using var allocProbe = args.Contains("--alloc-probe") ? new AllocProbe() : null;
using var probeTimer = allocProbe == null ? null : new Timer(_ => Console.WriteLine(allocProbe.TakeTop(15)), null, 20_000, 10_000);

var lastAlloc = GC.GetTotalAllocatedBytes(precise: true);
var lastTick = 0L;
using var statsTimer = new Timer(_ =>
{
    var m = shard.Move;
    var alloc = GC.GetTotalAllocatedBytes(precise: true);
    var tick = shard.Runtime.CurrentTickNumber;
    var perTick = tick > lastTick ? (alloc - lastAlloc) / (double)(tick - lastTick) : 0;
    (lastAlloc, lastTick) = (alloc, tick);
    Console.WriteLine($"ac3: under-terrain steps {Interlocked.Read(ref m.UnderTerrainSteps)}, overlap>1mm steps {Interlocked.Read(ref m.OverlapSteps)} " +
                      $"(worst {Interlocked.Read(ref m.WorstOverlapMicrometres) / 1000d:F3} mm, wedged {Interlocked.Read(ref m.WedgedSteps)}), depenetrated {Interlocked.Read(ref m.DepenetratedSteps)}, dropped inputs {Interlocked.Read(ref m.DroppedInputs)} | " +
                      $"alloc {perTick:F0} B/tick (process), gen0 {GC.CollectionCount(0)} gen1 {GC.CollectionCount(1)} gen2 {GC.CollectionCount(2)}, tick {tick}");
    var bodies = Math.Max(1, Interlocked.Read(ref m.BodySteps));
    Console.WriteLine($"stats: body-steps {bodies}, grounded off-terrain {100d * Interlocked.Read(ref m.OffTerrainSteps) / bodies:F2} %, " +
                      $"airborne {100d * Interlocked.Read(ref m.AirborneSteps) / bodies:F2} %, swimming {100d * Interlocked.Read(ref m.SwimmingSteps) / bodies:F2} % | " +
                      $"per body-second: wall hits {30d * Interlocked.Read(ref m.HitWallOnsets) / bodies:F3}, steep {30d * Interlocked.Read(ref m.SteepOnsets) / bodies:F3}, " +
                      $"wading in/out {30d * Interlocked.Read(ref m.WadingChanges) / bodies:F3}, facing changes {30d * Interlocked.Read(ref m.FacingChanges) / bodies:F3}");
}, null, 5000, 5000);

app.Run();
return 0;
