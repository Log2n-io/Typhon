// Run the guide's systems against the same shard on CoreCLR and Native AOT (#409).
// scripts/aot-compare.ps1 builds both variants and compares their results.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using SwgGuide;
using Typhon.Engine;
using Typhon.Samples.Swg.Shard;
using Typhon.Schema.Definition;

const int ShardSize = 20_000;
const int StartingCredits = 100;

var processStart = Stopwatch.GetTimestamp();
var allocatedAtStart = GC.GetTotalAllocatedBytes(precise: true);
var phases = new List<(string Name, double Ms)>();
var failures = new List<string>();
string jsonPath = ArgValue(args, "--json");
// Short runs include tiered JIT warm-up. Use a longer run to measure sustained throughput.
var tickArgument = ArgValue(args, "--ticks") ?? "300";
if (!int.TryParse(tickArgument, NumberStyles.Integer, CultureInfo.InvariantCulture, out int TickTarget) || TickTarget <= 0)
{
    Console.Error.WriteLine("--ticks requires a positive integer.");
    return 2;
}
var parent = ArgValue(args, "--dir");
var dbDirectory = parent == null ? Directory.CreateTempSubdirectory("typhon-aot-").FullName
    : Path.Combine(parent, $"typhon-aot-{Guid.NewGuid():N}");
Directory.CreateDirectory(dbDirectory);

Console.WriteLine("Typhon Native AOT demo");
Console.WriteLine($"  runtime          : {(RuntimeFeature.IsDynamicCodeSupported ? "JIT (dynamic code supported)" : "NATIVE AOT (no dynamic code)")}");
Console.WriteLine($"  IsDynamicCodeCompiled: {RuntimeFeature.IsDynamicCodeCompiled}");
Console.WriteLine($"  shard            : {ShardSize:N0} entities, {TickTarget} ticks");
Console.WriteLine($"  database dir     : {dbDirectory}");
Console.WriteLine();

EntityId probe = default, mover = default;
long creditsAfterCommit = 0, creditsAfterRollback = 0;
int imperialsBefore = 0, woundedCount = 0, nearCount = 0, pendingMatches = 0;
int survivors = 0, destroyedCount = 0;
double tickP50 = 0, tickP99 = 0;
long ticksRun = 0;
long updates = 0;
double activeMs = 0;
int sampledTicks = 0;

// Open the database after the schema assembly's module initializer has registered the archetypes.
var swOpen = Stopwatch.StartNew();
var dbe = OpenEngine(dbDirectory);
swOpen.Stop();
phases.Add(("open_engine", swOpen.Elapsed.TotalMilliseconds));
// Querying the archetype at all proves the generated [ModuleInitializer] barrier ran and finalized it: an unregistered
// archetype throws here rather than returning an empty result. A fresh database must report exactly zero.
using (var tx = dbe.CreateQuickTransaction())
{
    Check(tx.Query<Character>().Count() == 0, "archetype resolved through the generated registration barrier (fresh database, 0 entities)");
}

// Deploy the shard. Exercises the spawn path, cluster storage, WAL, and the mixed storage modes
// (Versioned Wallet / SingleVersion Transform+Bounds+Ham+Faction / Transient Intent).
var swSpawn = Stopwatch.StartNew();
using (var tx = dbe.CreateQuickTransaction())
{
    for (int i = 0; i < ShardSize; i++)
    {
        var (x, y) = Place(i);
        var e = tx.Spawn<Character>(
            Character.Transform.Set(new Transform { Pos = new Point2F { X = x, Y = y }, Vel = new Point2F { X = 3f + (i % 3), Y = 2f } }),
            Character.Bounds.Set(PointBounds(x, y)),
            Character.Ham.Set(new Ham
            {
                Health = 40 + (i % 50), MaxHealth = 100,
                Action = 40 + (i % 40), MaxAction = 100,
                Mind = 40 + (i % 30), MaxMind = 100,
            }),
            Character.Faction.Set(new Faction { Value = i % 3 }),
            Character.Wallet.Set(new Wallet { Credits = StartingCredits }),
            Character.Intent.Set(new Intent()));
        if (i == 0)
        {
            mover = e;
        }
    }
    probe = tx.Spawn<Character>(
        Character.Transform.Set(new Transform { Pos = new Point2F { X = 10f, Y = 20f }, Vel = new Point2F { X = 0f, Y = 0f } }),
        Character.Bounds.Set(PointBounds(10f, 20f)),
        Character.Ham.Set(new Ham { Health = 100, MaxHealth = 100, Action = 100, MaxAction = 100, Mind = 100, MaxMind = 100 }),
        Character.Faction.Set(new Faction { Value = Factions.Hutt }),
        Character.Wallet.Set(new Wallet { Credits = StartingCredits }),
        Character.Intent.Set(new Intent()));
    tx.Commit();
}
swSpawn.Stop();
phases.Add(("spawn_commit", swSpawn.Elapsed.TotalMilliseconds));

using (var tx = dbe.CreateQuickTransaction())
{
    Check(tx.Query<Character>().Count() == ShardSize + 1, $"shard holds {ShardSize + 1:N0} characters after commit");
}

dbe.WriteTickFence(1);   // enters the new characters into the spatial grid

// Check commit, rollback and snapshot isolation.
var swTx = Stopwatch.StartNew();
using (var uow = dbe.CreateUnitOfWork(DurabilityMode.GroupCommit))
using (var tx = uow.CreateTransaction())
{
    var entity = tx.OpenMut(probe);
    var wallet = entity.Read(Character.Wallet);
    wallet.Credits += 40;
    entity.Set(Character.Wallet, wallet);
    tx.Commit();
}
creditsAfterCommit = ReadCredits(dbe, probe);

using (var tx = dbe.CreateQuickTransaction())
{
    var entity = tx.OpenMut(probe);
    var wallet = entity.Read(Character.Wallet);
    wallet.Credits += 5000;
    entity.Set(Character.Wallet, wallet);
    tx.Rollback();
}
creditsAfterRollback = ReadCredits(dbe, probe);

bool snapshotHeld;
using (var reader = dbe.CreateReadOnlyTransaction())
{
    long before = reader.Open(probe).Read(Character.Wallet).Credits;
    using (var w = dbe.CreateQuickTransaction())
    {
        var entity = w.OpenMut(probe);
        var wallet = entity.Read(Character.Wallet);
        wallet.Credits += 10;
        entity.Set(Character.Wallet, wallet);
        w.Commit();
    }
    snapshotHeld = reader.Open(probe).Read(Character.Wallet).Credits == before;
}
swTx.Stop();
phases.Add(("transactions", swTx.Elapsed.TotalMilliseconds));

Check(creditsAfterCommit == StartingCredits + 40, $"committed write is visible ({creditsAfterCommit} credits)");
Check(creditsAfterRollback == StartingCredits + 40, $"rolled-back write left no trace ({creditsAfterRollback} credits)");
Check(snapshotHeld, "read-only transaction held its MVCC snapshot across a concurrent commit");

// Exercise indexed, scan and spatial queries on the same committed state.
var swQuery = Stopwatch.StartNew();
using (var tx = dbe.CreateQuickTransaction())
{
    imperialsBefore = tx.Query<Character>().WhereField<Faction>(x => x.Value == Factions.Imperial).Count();
    woundedCount = tx.Query<Character>().Where<Ham>(h => h.Health < h.MaxHealth).Execute().Count;
    nearCount = tx.Query<Character>().WhereNearby<Bounds>(500, 500, 0, 100).Count();
}
swQuery.Stop();
phases.Add(("queries", swQuery.Elapsed.TotalMilliseconds));

Check(imperialsBefore > 0, $"indexed query (WhereField on a SingleVersion component) returned {imperialsBefore:N0} Imperials");
Check(woundedCount > 0, $"scan query returned {woundedCount:N0} wounded characters");
Check(nearCount > 0, $"spatial query (WhereNearby) returned {nearCount:N0} characters near the shard centre");

// Pending spawns have no index entries. Evaluate the parsed predicate against each pending entity.
var swPending = Stopwatch.StartNew();
using (var tx = dbe.CreateQuickTransaction())
{
    for (int i = 0; i < 32; i++)
    {
        var (x, y) = (600f + i, 600f + i);
        tx.Spawn<Character>(
            Character.Transform.Set(new Transform { Pos = new Point2F { X = x, Y = y } }),
            Character.Bounds.Set(PointBounds(x, y)),
            Character.Ham.Set(new Ham { Health = 10, MaxHealth = 100, Action = 10, MaxAction = 100, Mind = 10, MaxMind = 100 }),
            Character.Faction.Set(new Faction { Value = Factions.Hutt }),
            Character.Wallet.Set(new Wallet { Credits = 7 }),
            Character.Intent.Set(new Intent()));
    }
    // The probe is Hutt too, so the expected count is the 32 pending spawns + the 1 committed probe.
    pendingMatches = tx.Query<Character>().WhereField<Faction>(x => x.Value == Factions.Hutt).Count();
    tx.Rollback();
}
swPending.Stop();
phases.Add(("pending_spawn_readback", swPending.Elapsed.TotalMilliseconds));
Check(pendingMatches == 33, $"read-your-own-writes over pending spawns matched {pendingMatches} (expected 33)");

// Run the guide's six systems and collect the retained tick window.
EcsView<Character> characters;
using (var tx = dbe.CreateQuickTransaction())
{
    characters = tx.Query<Character>().ToView();
}
float startX;
using (var tx = dbe.CreateQuickTransaction())
{
    startX = tx.Open(mover).Read(Character.Transform).Pos.X;
}

var swTick = Stopwatch.StartNew();
using (var runtime = TyphonRuntime.Create(dbe, schedule =>
{
    schedule.PublicTrack
        .DeclareDag("Sim")
        .Phases(Phase.Input, Phase.Simulation)
        .Add(new SpawnSystem())
        .Add(new MoveSystem(characters))
        .Add(new BoundsSyncSystem(characters))
        .Add(new RegenSystem(characters))
        .Add(new WanderSystem(characters))
        .Add(new TradeSystem());
}, new RuntimeOptions { BaseTickRate = 60 }))
{
    runtime.Start();
    SpinWait.SpinUntil(() => runtime.CurrentTickNumber >= TickTarget, TimeSpan.FromSeconds(TickTarget / 60.0 + 30));
    runtime.Shutdown();
    ticksRun = runtime.CurrentTickNumber;
    (tickP50, tickP99, updates, activeMs, sampledTicks) = TickCost(runtime);
}
swTick.Stop();
phases.Add(("tick_loop", swTick.Elapsed.TotalMilliseconds));
characters.Dispose();

Check(ticksRun >= TickTarget, $"tick loop reached {ticksRun} ticks (target {TickTarget})");
Check(tickP50 > 0, $"tick telemetry recorded execution time (p50 {tickP50:F3} ms)");

using (var tx = dbe.CreateQuickTransaction())
{
    var moverPos = tx.Open(mover).Read(Character.Transform).Pos;
    Check(Math.Abs(moverPos.X - startX) > 0.001f, $"the simulation actually moved entities ({startX:F1} → {moverPos.X:F1})");
}

// Destroy a faction, close the database and check each storage mode after reopening.
var swDestroy = Stopwatch.StartNew();
using (var tx = dbe.CreateQuickTransaction())
{
    foreach (var id in tx.Query<Character>().WhereField<Faction>(x => x.Value == Factions.Imperial).Execute())
    {
        tx.Destroy(id);
        destroyedCount++;
    }
    tx.Commit();
}
swDestroy.Stop();
phases.Add(("destroy", swDestroy.Elapsed.TotalMilliseconds));
Check(destroyedCount > 0, $"destroyed {destroyedCount:N0} Imperial characters");

long walletBeforeClose = ReadCredits(dbe, probe);
float transformXBeforeClose;
int charactersBeforeClose;
// A non-zero Transient value before closing, so the reset check below proves a reset rather than an intent that was never set.
using (var tx = dbe.CreateQuickTransaction())
{
    tx.OpenMut(probe).Set(Character.Intent, new Intent { Target = new Point2F { X = 7f, Y = 9f } });
    tx.Commit();
}
using (var tx = dbe.CreateQuickTransaction())
{
    transformXBeforeClose = tx.Open(probe).Read(Character.Transform).Pos.X;
    charactersBeforeClose = tx.Query<Character>().Count();
    var intentBeforeClose = tx.Open(probe).Read(Character.Intent);
    Check(intentBeforeClose.Target.X == 7f && intentBeforeClose.Target.Y == 9f, "Transient component held a value before closing");
}

dbe.Dispose();

var swReopen = Stopwatch.StartNew();
using (var reopened = OpenEngine(dbDirectory))
{
    using var tx = reopened.CreateQuickTransaction();
    survivors = tx.Query<Character>().Count();

    var e = tx.Open(probe);
    var wallet = e.Read(Character.Wallet);
    var transform = e.Read(Character.Transform);
    var intent = e.Read(Character.Intent);

    swReopen.Stop();
    phases.Add(("reopen", swReopen.Elapsed.TotalMilliseconds));

    Check(survivors == charactersBeforeClose && survivors > 0, $"{survivors:N0} characters survived the reopen, exactly as many as before closing ({charactersBeforeClose:N0})");
    Check(wallet.Credits == walletBeforeClose, $"Versioned component came back durable ({wallet.Credits} credits)");
    Check(Math.Abs(transform.Pos.X - transformXBeforeClose) < 0.001f, $"SingleVersion component came back durable (x={transform.Pos.X:F1})");
    Check(intent.Target.X == 0 && intent.Target.Y == 0, "Transient component was reset on reopen, as designed");
}

// Report
var totalMs = Stopwatch.GetElapsedTime(processStart).TotalMilliseconds;
var allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocatedAtStart;
var entitiesPerTick = sampledTicks > 0 ? (double)updates / sampledTicks : 0;
var updatesPerSecond = activeMs > 0 ? updates * 1000.0 / activeMs : 0;
var peakWorkingSetMb = Process.GetCurrentProcess().PeakWorkingSet64 / (1024.0 * 1024.0);

Console.WriteLine();
Console.WriteLine("phase timings");
foreach (var (name, ms) in phases)
{
    Console.WriteLine($"  {name,-24} {ms,10:F2} ms");
}
Console.WriteLine($"  {"TOTAL (in-process)",-24} {totalMs,10:F2} ms");
Console.WriteLine();
Console.WriteLine($"tick cost: p50 {tickP50:F3} ms   p99 {tickP99:F3} ms   entities/tick {entitiesPerTick:N0}");
Console.WriteLine($"active throughput: {updatesPerSecond / 1e6:F2}M entity-updates/sec over {sampledTicks} retained ticks");
Console.WriteLine($"peak working set: {peakWorkingSetMb:F1} MiB");
Console.WriteLine();

if (failures.Count == 0)
{
    Console.WriteLine($"RESULT: PASS — all {phases.Count} phases completed and every assertion held.");
}
else
{
    Console.WriteLine($"RESULT: FAIL — {failures.Count} assertion(s) failed:");
    foreach (var f in failures)
    {
        Console.WriteLine("  - " + f);
    }
}

if (jsonPath != null)
{
    WriteJson(jsonPath);
}

if (parent == null)
{
    Directory.Delete(dbDirectory, recursive: true);
}
return failures.Count == 0 ? 0 : 1;

// ── helpers ──────────────────────────────────────────────────────────────────

void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "  [ok]   " : "  [FAIL] ") + what);
    if (!ok)
    {
        failures.Add(what);
    }
}

void WriteJson(string path)
{
    var dir = Path.GetDirectoryName(Path.GetFullPath(path));
    if (!string.IsNullOrEmpty(dir))
    {
        Directory.CreateDirectory(dir);
    }
    // Hand-built rather than JsonSerializer: this program is published with PublishAot, and reflection-based
    // serialization is precisely what that forbids. Three primitive types, so a StringBuilder is honest and simple.
    var sb = new StringBuilder(1024);
    var inv = CultureInfo.InvariantCulture;
    sb.Append("{\n");
    sb.Append("  \"mode\": \"").Append(RuntimeFeature.IsDynamicCodeCompiled ? "jit" : "aot").Append("\",\n");
    sb.Append("  \"dynamicCodeSupported\": ").Append(RuntimeFeature.IsDynamicCodeSupported ? "true" : "false").Append(",\n");
    sb.Append("  \"shardSize\": ").Append(ShardSize.ToString(inv)).Append(",\n");
    sb.Append("  \"tickTarget\": ").Append(TickTarget.ToString(inv)).Append(",\n");
    sb.Append("  \"ticksRun\": ").Append(ticksRun.ToString(inv)).Append(",\n");
    sb.Append("  \"tickP50Ms\": ").Append(tickP50.ToString("F4", inv)).Append(",\n");
    sb.Append("  \"tickP99Ms\": ").Append(tickP99.ToString("F4", inv)).Append(",\n");
    sb.Append("  \"sampledTicks\": ").Append(sampledTicks.ToString(inv)).Append(",\n");
    sb.Append("  \"updates\": ").Append(updates.ToString(inv)).Append(",\n");
    sb.Append("  \"activeMs\": ").Append(activeMs.ToString(inv)).Append(",\n");
    sb.Append("  \"entitiesPerTick\": ").Append(entitiesPerTick.ToString(inv)).Append(",\n");
    sb.Append("  \"updatesPerSecond\": ").Append(updatesPerSecond.ToString(inv)).Append(",\n");
    sb.Append("  \"allocatedBytes\": ").Append(allocatedBytes.ToString(inv)).Append(",\n");
    sb.Append("  \"peakWorkingSetMb\": ").Append(peakWorkingSetMb.ToString("F1", inv)).Append(",\n");
    sb.Append("  \"totalMs\": ").Append(totalMs.ToString("F2", inv)).Append(",\n");
    sb.Append("  \"failures\": ").Append(failures.Count.ToString(inv)).Append(",\n");
    sb.Append("  \"phases\": {\n");
    for (int i = 0; i < phases.Count; i++)
    {
        sb.Append("    \"").Append(phases[i].Name).Append("\": ").Append(phases[i].Ms.ToString("F3", inv));
        sb.Append(i == phases.Count - 1 ? "\n" : ",\n");
    }
    sb.Append("  }\n}\n");
    File.WriteAllText(path, sb.ToString());
    Console.WriteLine($"wrote {path}");
}

static string ArgValue(string[] args, string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

static DatabaseEngine OpenEngine(string directory)
{
    var dbe = DatabaseEngine.Open(Path.Combine(directory, "aot-demo.typhon"), o => o
        .Register<Transform>()
        .Register<Bounds>()
        .Register<Ham>()
        .Register<Faction>()
        .Register<Wallet>()
        .Register<Intent>()
        .ConfigureSpatialGrid(SpatialGridConfig.Flat(Vector2.Zero, new Vector2(1000f, 1000f), cellSize: 50f)));
    dbe.SetSpatialBarrierOnly<Character>();
    return dbe;
}

static long ReadCredits(DatabaseEngine dbe, EntityId id)
{
    using var tx = dbe.CreateQuickTransaction();
    return tx.Open(id).Read(Character.Wallet).Credits;
}

static (float x, float y) Place(int i)
{
    const int cols = 141;
    const float spacing = 7f;
    return (5f + (i % cols) * spacing, 5f + (i / cols) * spacing);
}

static Bounds PointBounds(float x, float y)
    => new Bounds { Box = new AABB2F { MinX = x, MaxX = x, MinY = y, MaxY = y } };

// Sum both work and time over the same telemetry window. ActualDurationMs excludes the tick rate limiter.
static (double p50, double p99, long updates, double activeMs, int count) TickCost(TyphonRuntime runtime)
{
    var ring = runtime.Telemetry;
    long oldest = ring.OldestAvailableTick;
    long newest = ring.NewestTick;
    if (newest < oldest)
    {
        return default;
    }

    int count = (int)(newest - oldest + 1);
    var durations = new float[count];
    long entities = 0;
    double duration = 0;
    for (int i = 0; i < count; i++)
    {
        ref readonly var t = ref ring.GetTick(oldest + i);
        durations[i] = t.ActualDurationMs;
        entities += t.TotalEntitiesProcessed;
        duration += t.ActualDurationMs;
    }

    Array.Sort(durations);
    return (durations[count / 2], durations[Math.Min(count - 1, (int)(count * 0.99f))], entities, duration, count);
}
