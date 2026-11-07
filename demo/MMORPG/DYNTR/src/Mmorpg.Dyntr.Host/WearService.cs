using System.Diagnostics;
using Mmorpg.Dyntr.Wear;
using Mmorpg.Terra.Host;
using Mmorpg.Terra.Plan;

namespace Mmorpg.Dyntr.Host;

/// <summary>Live wear settings (DYNTR README, D2): every field is editable from the editor while the simulation runs.</summary>
public sealed record WearSettings
{
    /// <summary>demo | live | custom (custom = the profile overrides below on top of demo).</summary>
    public string Profile { get; init; } = "demo";

    /// <summary>Optional overrides of the selected profile (null = keep).</summary>
    public double? FormS { get; init; }

    public double? FadeS { get; init; }

    public double? RefPassesPerHour { get; init; }

    public double? PathWidthM { get; init; }

    public int? Band { get; init; }

    /// <summary>Null in a request body means the defaults.</summary>
    public WalkerParams Walkers { get; init; } = new();

    /// <summary>Simulated seconds per real second.</summary>
    public double Acceleration { get; init; } = 1;

    /// <summary>Real seconds between replication scans (§3.2: 30–60 s live; short in the accelerated editor).</summary>
    public double ScanRealS { get; init; } = 1;

    public WearProfile ResolveProfile()
    {
        WearProfile p = Profile == "custom" ? WearProfile.Demo with { Name = "custom" } : WearProfile.ByName(Profile);
        p = p with
        {
            FormS = FormS ?? p.FormS,
            FadeS = FadeS ?? p.FadeS,
            RefPassesPerHour = RefPassesPerHour ?? p.RefPassesPerHour,
            PathWidthM = PathWidthM ?? p.PathWidthM,
            Band = Band is null ? p.Band : (byte)Band.Value,
        };
        p.Validate();
        return p;
    }

    public void Validate()
    {
        if (Band is < 1 or > 100)
        {
            throw new ArgumentException("band must be 1…100 u8 units");
        }

        ResolveProfile();
        (Walkers ?? new WalkerParams()).Validate();
        if (!(Acceleration >= 0 && Acceleration <= 100_000) || !(ScanRealS >= 0.05 && ScanRealS <= 600))
        {
            throw new ArgumentException("acceleration must be 0…100 000 and the scan period 0.05…600 s");
        }
    }
}

/// <summary>
/// The wear simulation behind the editor (rnd-dynamic-terrain.md §5.2): one <see cref="WearField"/> + <see cref="WalkerSim"/> for
/// one bundle, advanced on a background thread at the chosen acceleration, scanned on a real-time cadence, and served as
/// revisioned tiles. All access is serialised on one lock: the sim step, the scan and every read.
/// </summary>
public sealed class WearService : IDisposable
{
    public const double CellM = 2; // Loïc 2026-11-07: 2 m wear cells, 128 × 128 per chunk

    private const double TickRealS = 0.05;
    private const double MaxSubStepS = 5;

    private readonly PlanCache _plans;
    private readonly object _gate = new();
    private readonly Thread _thread;
    private readonly CancellationTokenSource _stop = new();
    private readonly Queue<(double RealS, int Revisions)> _scanLog = new();
    private WorldPlan _plan;
    private WearField _field;
    private WalkerSim _sim;
    private WearSettings _settings = new();
    private bool _running;
    private double _sinceScan;
    private double _cpuMsWindow, _windowRealS, _cpuMsPerS;
    private long _depositsAtWindow, _cellWritesAtWindow;
    private double _depositsPerS, _cellWritesPerS, _simAtWindow, _simPerS;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public WearService(PlanCache plans)
    {
        _plans = plans;
        _thread = new Thread(Loop) { IsBackground = true, Name = "dyntr-wear" };
        _thread.Start();
    }

    /// <summary>Binds the simulation to a bundle (a fresh field) with the current settings.</summary>
    public bool Start(string bundleId)
    {
        if (!_plans.TryGet(bundleId, out WorldPlan plan))
        {
            return false;
        }

        lock (_gate)
        {
            _plan = plan;
            // Revisions continue after the previous field's (and never below this process's base): a restarted simulation must not
            // reuse a revision number for other content, clients cache tile URLs as immutable.
            int first = Math.Max(RevisionBase.ForThisProcess, _field?.LastRevision ?? 0);
            _field = new WearField(plan.Grid.OriginM, plan.Grid.ChunkSizeM, plan.Grid.ChunksPerSide, CellM, _settings.ResolveProfile(),
                firstRevision: first);
            _sim = new WalkerSim(plan, _field, _settings.Walkers ?? new WalkerParams());
            _running = true;
            _sinceScan = 0;
            _scanLog.Clear();
            ResetWindow();
        }

        return true;
    }

    public void Pause(bool paused)
    {
        lock (_gate)
        {
            _running = !paused && _field is not null;
        }
    }

    /// <summary>New settings. A changed walker population re-creates the walkers (the field keeps its wear).</summary>
    public void Apply(WearSettings s)
    {
        s.Validate();
        lock (_gate)
        {
            s = s with { Walkers = s.Walkers ?? new WalkerParams() };
            bool walkersChanged = s.Walkers != _settings.Walkers;
            _settings = s;
            if (_field is not null)
            {
                _field.Profile = s.ResolveProfile();
                if (walkersChanged)
                {
                    _sim = new WalkerSim(_plan, _field, s.Walkers);
                }
            }
        }
    }

    public WearSettings Settings
    {
        get
        {
            lock (_gate)
            {
                return _settings;
            }
        }
    }

    public string BundleId
    {
        get
        {
            lock (_gate)
            {
                return _plan?.BundleId;
            }
        }
    }

    /// <summary>The revision map (§3.2): what a client in range compares against what it holds.</summary>
    public object Revisions(string bundleId)
    {
        lock (_gate)
        {
            if (_plan?.BundleId != bundleId)
            {
                return null;
            }

            return new
            {
                sim_s = _field.Time,
                chunks = _field.Revisions().Select(r => new[] { r.Cx, r.Cz, r.Revision }).ToArray(),
            };
        }
    }

    /// <summary>A tile at a revision: u8 per cell (D25 layer format) or 2-bit states. Null when not that revision any more.</summary>
    public byte[] Tile(string bundleId, int cx, int cz, int revision, bool states)
    {
        lock (_gate)
        {
            if (_plan?.BundleId != bundleId || _field.RevisionOf(cx, cz) != revision)
            {
                return null;
            }

            return states ? _field.EncodeStates(cx, cz) : _field.EncodeU8(cx, cz);
        }
    }

    public object Walkers(string bundleId, int max)
    {
        lock (_gate)
        {
            if (_plan?.BundleId != bundleId)
            {
                return null;
            }

            return _sim.Positions().Take(max).Select(w => new[] { w.X, w.Z, (double)w.Kind, w.Mount ? 1 : 0 }).ToArray();
        }
    }

    /// <summary>
    /// Dev tool: <paramref name="passes"/> walkers walk the straight line (x0, z0) → (x1, z1) right now, then a scan publishes the
    /// result. For screenshots and checks where the simulated walkers do not happen to cross the ground in view.
    /// </summary>
    public bool Walk(string bundleId, double x0, double z0, double x1, double z1, int passes)
    {
        lock (_gate)
        {
            double len = Math.Sqrt((x1 - x0) * (x1 - x0) + (z1 - z0) * (z1 - z0));
            // Bounded work under the lock: ≤ 2 km per segment, ≤ 2 000 km walked per call.
            if (_plan?.BundleId != bundleId || passes < 1 || passes > 10_000 || !double.IsFinite(len) || len > 2000 || len * passes > 2e6)
            {
                return false;
            }

            for (int k = 0; k < passes; k++)
            {
                _field.DepositSegment(x0, z0, x1, z1, len / _field.Profile.WalkSpeedMps);
            }

            _scanLog.Enqueue((_clock.Elapsed.TotalSeconds, _field.Scan().Count));
            return true;
        }
    }

    /// <summary>D2 measurements: rates per real second, bytes, revisions per real minute.</summary>
    public object Stats()
    {
        lock (_gate)
        {
            if (_field is null)
            {
                return new { running = false };
            }

            double now = _clock.Elapsed.TotalSeconds;
            while (_scanLog.Count > 0 && now - _scanLog.Peek().RealS > 60)
            {
                _scanLog.Dequeue();
            }

            int revsPerMin = _scanLog.Sum(e => e.Revisions);
            int tile = _field.CellsPerChunk * _field.CellsPerChunk;
            return new
            {
                running = _running,
                bundle = _plan.BundleId,
                profile = _field.Profile.Name,
                walkers = _sim.Count,
                homes = _sim.HomeCount,
                sim_s = _field.Time,
                sim_per_real_s = _simPerS,
                deposits_per_real_s = _depositsPerS,
                cell_writes_per_real_s = _cellWritesPerS,
                cpu_ms_per_real_s = _cpuMsPerS,
                tiles = _field.TileCount,
                held_bytes = _field.HeldBytes,
                tile_bytes_u8 = tile,
                tile_bytes_states = tile / 4,
                revisions_last_min = revsPerMin,
                // Every changed tile in view is one fetch per revision: the client cost ceiling per minute.
                client_bytes_per_min_states = revsPerMin * tile / 4,
                client_bytes_per_min_u8 = revsPerMin * tile,
                rates = _field.Rates,
            };
        }
    }

    private void Loop()
    {
        double last = _clock.Elapsed.TotalSeconds;
        while (!_stop.IsCancellationRequested)
        {
            Thread.Sleep(TimeSpan.FromSeconds(TickRealS));
            // A tick never catches up more than 0.25 s of real time (a GC or debugger pause must not grow the next lock hold).
            double now = _clock.Elapsed.TotalSeconds, real = Math.Min(now - last, 0.25);
            last = now;
            lock (_gate)
            {
                if (!_running)
                {
                    continue;
                }

                long t0 = Stopwatch.GetTimestamp();
                double sim = real * _settings.Acceleration;
                while (sim > 1e-9)
                {
                    double dt = Math.Min(sim, MaxSubStepS);
                    _sim.Step(dt);
                    _field.Advance(dt);
                    sim -= dt;
                }

                _sinceScan += real;
                if (_sinceScan >= _settings.ScanRealS)
                {
                    _sinceScan = 0;
                    _scanLog.Enqueue((now, _field.Scan().Count));
                    while (_scanLog.Count > 0 && now - _scanLog.Peek().RealS > 60)
                    {
                        _scanLog.Dequeue(); // bounded even when nobody polls the stats
                    }
                }

                _cpuMsWindow += Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                _windowRealS += real;
                if (_windowRealS >= 2)
                {
                    _cpuMsPerS = _cpuMsWindow / _windowRealS;
                    _depositsPerS = (_field.Deposits - _depositsAtWindow) / _windowRealS;
                    _cellWritesPerS = (_field.CellWrites - _cellWritesAtWindow) / _windowRealS;
                    _simPerS = (_field.Time - _simAtWindow) / _windowRealS;
                    ResetWindow();
                }
            }
        }
    }

    private void ResetWindow()
    {
        _cpuMsWindow = 0;
        _windowRealS = 0;
        _depositsAtWindow = _field?.Deposits ?? 0;
        _cellWritesAtWindow = _field?.CellWrites ?? 0;
        _simAtWindow = _field?.Time ?? 0;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _thread.Join(TimeSpan.FromSeconds(1));
        _stop.Dispose();
    }
}
