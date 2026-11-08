using Microsoft.Extensions.DependencyInjection;
using Mmorpg.Gates;
using Mmorpg.Kernl;
using Mmorpg.Netwk;
using Typhon.Engine;
using Typhon.Engine.Internals;
using System.Numerics;
using Mmorpg.Shard.Ecs;
using Mmorpg.Motor;
using Mmorpg.Motor.Ecs;
using Mmorpg.Motor.Sources;
using Mmorpg.Asset;
using Mmorpg.Shard.Systems;

namespace Mmorpg.Shard;

/// <summary>
/// The shard: one Typhon engine + runtime ticking at <see cref="ShardOptions.TickRateHz"/>, its Subscriptions declarations, and the login table.
/// Composition only (R2): gameplay lives in the modules' .Ecs adapters, registered here.
/// </summary>
public sealed class ShardHost : IDisposable, ISimClock
{
    private readonly ShardOptions _options;
    private readonly ServiceProvider _services;
    private readonly IServiceScope _scope;
    private TyphonRuntime _runtime;

    public ShardHost(ShardOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        Tickets = new TicketTable();
        Logins = new TickRateLimiter(this, options.LoginBurst, options.LoginRefillTicks);

        Directory.CreateDirectory(options.DatabaseDirectory);
        var services = new ServiceCollection();
        services
            .AddLogging()
            .AddResourceRegistry()
            .AddMemoryAllocator()
            .AddEpochManager()
            .AddHighResolutionSharedTimer()
            .AddDeadlineWatchdog()
            .AddScopedManagedPagedMemoryMappedFile(o =>
            {
                // One file per port: two shards on one machine (a dev run beside CLINT's private one) never share a database.
                o.DatabaseName = $"mmorpg-shard-{options.Port}";
                o.DatabaseDirectory = options.DatabaseDirectory;
                o.DatabaseCacheSize = options.PageCacheBytes;
            })
            .AddScopedDatabaseEngine(o => o.Wal = new WalWriterOptions());
        _services = services.BuildServiceProvider();

        // Slice 1 persists nothing beyond a run (brief §1): a fresh file every start.
        _services.EnsureFileDeleted<ManagedPagedMMFOptions>();
        _scope = _services.CreateScope();
        Engine = _scope.ServiceProvider.GetRequiredService<DatabaseEngine>();
    }

    public DatabaseEngine Engine { get; }

    public TyphonRuntime Runtime => _runtime;

    public TicketTable Tickets { get; }

    public TickRateLimiter Logins { get; }

    public ShardOptions Options => _options;

    /// <summary>The runtime's tick as KERNL time (R9). Tick 0 before the runtime starts.</summary>
    public SimTime Now => new(_runtime?.CurrentTickNumber ?? 0, 1d / _options.TickRateHz);

    public InputQueues Inputs { get; private set; }

    /// <summary>The static collision world, read-only during ticks (MOTOR M5 threading contract).</summary>
    public MotorWorld World { get; private set; }

    /// <summary>MOTOR's parameters; shipped to clients in the login reply so both sides step with the same values.</summary>
    public MotorParams MotorParams { get; } = MotorParams.Default;

    /// <summary>The loaded world's <c>bundle_id</c> / <c>build</c> (empty for a test fixture).</summary>
    public string BundleId { get; private set; } = "";

    public string BundleBuild { get; private set; } = "";

    /// <summary>The ASSET catalogue version the colliders came from (<c>catalogue-&lt;N&gt;.json</c>); 0 for a fixture world.</summary>
    public int CatalogueVersion { get; private set; }

    public SessionSystem Sessions { get; private set; }

    public MoveSystem Move { get; private set; }

    /// <summary>Per-tick position log of named players (<c>--trace-names</c>), null when off.</summary>
    public PositionTrace Trace { get; private set; }

    private float _spawnX;
    private float _spawnZ;
    private float _spawnRadius;

    /// <summary>Registers the schema, builds the runtime and declares replication. Separate from <see cref="Start"/> so a catalog dump never serves.</summary>
    public void Build()
    {
        (_spawnX, _spawnZ, _spawnRadius) = (_options.SpawnX, _options.SpawnZ, _options.SpawnRadiusM);
        if (_options.TraceNames is { Length: > 0 })
        {
            Trace = new PositionTrace(_options.TraceNames, _options.TraceFile);
        }

        World = LoadWorld(_options, out var worldEdge);
        var step = new MotorStep(World, MotorParams);

        Engine.RegisterComponentFromAccessor<PlayerPlacement>();
        Engine.RegisterComponentFromAccessor<Mover>();
        Engine.RegisterComponentFromAccessor<InputStats>();
        Engine.RegisterComponentFromAccessor<PlayerLook>();
        Engine.RegisterComponentFromAccessor<PlayerSession>();
        var half = (float)(worldEdge / 2);
        // 3D (ground-clamped motion is 3D only, #1616): ±1 024 m of height covers TERRA's range with margin.
        Engine.ConfigureSpatialGrid(new SpatialGridConfig(new Vector3D(-half, -1024, -half), new Vector3D(half, 1024, half), _options.SpatialCellM));
        Engine.InitializeArchetypes();

        ViewBase players;
        using (var tx = Engine.CreateQuickTransaction())
        {
            players = tx.Query<Player>().ToView();
        }

        Inputs = new InputQueues(_options.MaxSessions);
        var seqs = new SeqRing(_options.MaxSessions);
        Sessions = new SessionSystem(Inputs, seqs, new SpawnPolicy(_spawnX, _spawnZ, _spawnRadius), World, Tickets, MotorParams, Trace);
        Move = new MoveSystem(Inputs, seqs, step, () => players, _options.MaxSessions, MotorParams, _options.CheckOverlap, Trace);

        _runtime = TyphonRuntime.Create(Engine, schedule =>
        {
            var dag = schedule.PublicTrack.DeclareDag("Shard");
            dag.CallbackSystem(SessionSystem.Name, Sessions.Execute);
            dag.Add(Move);
        }, new RuntimeOptions
        {
            BaseTickRate = _options.TickRateHz,
            WorkerCount = _options.WorkerCount,
            SystemExceptionPolicy = SystemExceptionPolicy.AbortTickAndStop,
            Subscriptions = new SubscriptionsOptions
            {
                IngressBytesPerSecond = _options.IngressBytesPerSecond,
                MaxSessions = _options.MaxSessions,
                ResumeGraceMs = _options.ResumeGraceMs,
                ReplicationCellM = _options.ReplicationCellM,

                // A background browser tab throttles timers to ~1 Hz; SWG measured 141 silent closes an evening at the default 4.
                PingHz = 1,
            },
        });

        Declare(_runtime.Subscriptions);
    }

    public void Start() => _runtime.Start();

    /// <summary>The catalog clients negotiate against (and NETWK's TS codegen input). Valid once the runtime has started.</summary>
    public ReadOnlyMemory<byte> CatalogJson => _runtime.SubscriptionsCatalogJson;

    private MotorWorld LoadWorld(ShardOptions o, out double edge)
    {
        if (o.WorldFixture != null)
        {
            // A MOTOR golden fixture (tests): terrain only, no props.
            edge = o.WorldEdgeM;
            return TerraSource.LoadFixture(o.WorldFixture);
        }

        if (o.WorldBundle == null)
        {
            throw new InvalidOperationException("No world: pass --world <TERRA bundle directory>.");
        }

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(o.WorldBundle, "world.json")));
        BundleId = doc.RootElement.GetProperty("bundle_id").GetString();
        BundleBuild = doc.RootElement.GetProperty("build").GetString();
        edge = doc.RootElement.GetProperty("size_m").GetDouble();

        // Spawn at a town (slice brief §1): the bundle's first town POI, inside half its radius, unless the options name a spawn point.
        if (o.SpawnX == 0 && o.SpawnZ == 0)
        {
            // The town POI number SpawnTown (0 = the bundle's first).
            var town = 0;
            foreach (var poi in doc.RootElement.GetProperty("pois").EnumerateArray())
            {
                if (poi.GetProperty("type").GetString() == "town" && town++ == o.SpawnTown)
                {
                    _spawnX = (float)poi.GetProperty("x").GetDouble();
                    _spawnZ = (float)poi.GetProperty("z").GetDouble();
                    _spawnRadius = (float)(poi.GetProperty("radius").GetDouble() / 2);
                    break;
                }
            }
        }

        // Colliders from the pinned ASSET catalogue, the same resolver CLINT uses (TS toLocal): bit-identity needs the same version on both sides,
        // so the version actually loaded is announced at login and a client with another one refuses the connect.
        var catalogue = AssetCatalogue.LoadAsync(new DirectoryAssetSource(o.AssetsDirectory), o.CatalogueVersion).GetAwaiter().GetResult();
        CatalogueVersion = catalogue.Version;
        return TerraSource.LoadBundle(o.WorldBundle, AssetSource.CatalogueResolver(catalogue), out _);
    }

    private void Declare(SubscriptionsRegistry subs)
    {
        subs.Sessions.Kinds(SessionKinds.Player, SessionKinds.Bot);
        var tickets = Tickets;
        subs.Sessions.Admit = (in AdmissionRequest r) =>
            tickets.TryAdmit(r.Token, r.Kind == SessionKinds.Bot, out var t)
                ? Admission.Accept(SessionRole.Player, appData: t)
                : Admission.Reject(4101, "unknown token");

        // Queued, never coalesced: every input the client predicted must be stepped (SHARD README §3.2).
        subs.Command<MoveCmd>(c => c
            .Coalesce(CommandCoalesce.Queued)
            .Rate(_options.MoveRatePerSecond, _options.MoveBurst)
            .Roles(SessionRole.Player));

        ShardReplication.Declare(subs, _options);
    }

    public void Dispose()
    {
        _runtime?.Dispose();
        Trace?.Dispose();
        _scope?.Dispose();
        _services?.Dispose();
    }
}
