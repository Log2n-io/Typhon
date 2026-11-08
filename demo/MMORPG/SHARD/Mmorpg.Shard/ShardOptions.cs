namespace Mmorpg.Shard;

/// <summary>Host settings. Every load-bearing value is explicit here; nothing is derived from one client's needs.</summary>
public sealed class ShardOptions
{
    /// <summary>Tick rate. 30 Hz = MOTOR's golden step (D8); changing it regenerates MOTOR's goldens.</summary>
    public int TickRateHz { get; init; } = 30;

    public int WorkerCount { get; init; } = Math.Max(2, Environment.ProcessorCount / 2);

    /// <summary>HTTP port for /auth, /ws and the catalog.</summary>
    public int Port { get; init; } = 5400;

    public int MaxSessions { get; init; } = 4096;

    /// <summary>How long a link-dead session's body waits for its client to resume (engine resume token) before it retires.</summary>
    public int ResumeGraceMs { get; init; } = 60_000;

    /// <summary>Per-session inbound budget; 30 MoveCmd/s are ~600 B/s, so this is a wide margin, not a target.</summary>
    public int IngressBytesPerSecond { get; init; } = 16 * 1024;

    /// <summary>MoveCmd token bucket: above 30/s so a client's burst after a network stall is accepted; the queue absorbs it (SHARD README §3.2).</summary>
    public int MoveRatePerSecond { get; init; } = 40;

    public int MoveBurst { get; init; } = 60;

    public string DatabaseDirectory { get; init; } = Path.Combine(Path.GetTempPath(), "mmorpg-shard");

    public ulong PageCacheBytes { get; init; } = 256UL << 20;

    /// <summary>Logins per IP: burst, then one every this many ticks.</summary>
    public int LoginBurst { get; init; } = 20;

    public long LoginRefillTicks { get; init; } = 3;

    /// <summary>TERRA bundle directory (<c>--world</c>). Its <c>size_m</c> sets the world edge.</summary>
    public string WorldBundle { get; init; }

    /// <summary>ASSET published directory holding <c>catalogue.json</c> / <c>catalogue-&lt;N&gt;.json</c> and the descriptors.</summary>
    public string AssetsDirectory { get; init; }

    /// <summary>Pinned catalogue version; 0 = follow <c>catalogue.json</c> at load (the version found is then pinned for the run).</summary>
    public int CatalogueVersion { get; init; }

    /// <summary>A MOTOR golden fixture directory instead of a bundle (tests); the edge then comes from <see cref="WorldEdgeM"/>.</summary>
    public string WorldFixture { get; init; }

    /// <summary>World edge for a fixture world; a bundle overrides it with its own <c>size_m</c>. Origin at the centre (D16).</summary>
    public double WorldEdgeM { get; init; } = 16384;

    public double SpatialCellM { get; init; } = 64;

    /// <summary>Replication cell; Subscriptions wants it near R/3 of the largest sphere.</summary>
    public double ReplicationCellM { get; init; } = 64;

    public double PlayerRadiusM { get; init; } = 160;

    public double PlayerLeaveM { get; init; } = 176;

    /// <summary>A wanderer needs nothing far; 500 bots × a player-size sphere in one town is cost for no consumer (§3.1). Placeholder.</summary>
    public double BotRadiusM { get; init; } = 64;

    public float SpawnX { get; init; }

    public float SpawnZ { get; init; }

    public float SpawnRadiusM { get; init; } = 60;

    /// <summary>Motion-segment tolerance near (bands multiply it ×2/×4/×8 beyond 30/60/120 m). 0.5 m: Loïc's pick, 2026-11-08 (SHARD README §9.2).</summary>
    public double MotionToleranceM { get; init; } = 0.5;

    /// <summary>Heartbeat bounding velocity-rounding drift (engine default 5 s; never sent for a stationary entity).</summary>
    public double MotionMaxAgeS { get; init; } = 5;

    /// <summary>Heading deadband (8 bits = 1.4° resolution); what the near tier can show sets it.</summary>
    public double HeadingToleranceDeg { get; init; } = 5;

    /// <summary>The engine's distance bands on every Sphere (rate only, see <see cref="ShardReplication"/>).</summary>
    public bool DistanceBands { get; init; } = true;

    /// <summary>Bands also multiply the tolerance (#1615): ×2 / ×4 / ×8 outward. Off = rate-only bands.</summary>
    public bool BandTolerance { get; init; } = true;

    /// <summary>Soak: assert MOTOR's exact overlap after every step (<c>--ac3</c>). Costs a query per step, so off in normal runs.</summary>
    public bool CheckOverlap { get; init; }

    /// <summary>Which town POI the spawn uses (0 = the bundle's first town).</summary>
    public int SpawnTown { get; init; }

    /// <summary>Diagnostics: player names whose true state is logged every tick (<c>--trace-names a,b</c>) to <see cref="TraceFile"/>.</summary>
    public string[] TraceNames { get; init; }

    public string TraceFile { get; init; } = "position-trace.csv";
}
