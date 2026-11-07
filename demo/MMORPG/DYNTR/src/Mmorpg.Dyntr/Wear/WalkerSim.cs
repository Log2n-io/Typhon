using Mmorpg.Terra.Plan;

namespace Mmorpg.Dyntr.Wear;

/// <summary>Walker population (rnd-dynamic-terrain.md §5.2): how many, which kinds, where.</summary>
public sealed record WalkerParams
{
    public int Count { get; init; } = 20;

    /// <summary>Shares of road followers, POI-to-POI travellers and town wanderers (normalised).</summary>
    public double RoadShare { get; init; } = 0.3;

    public double TripShare { get; init; } = 0.3;

    public double WanderShare { get; init; } = 0.4;

    /// <summary>Fraction of walkers on a mount (heavier deposit, §3.1).</summary>
    public double MountShare { get; init; } = 0.1;

    /// <summary>Longest POI-to-POI trip; road followers walk out up to this far before turning back.</summary>
    public double MaxTripM { get; init; } = 1500;

    /// <summary>Spread of a walker's line around the shared path, metres (1σ), drawn once per trip.</summary>
    public double LateralSigmaM { get; init; } = 0.4;

    /// <summary>Wander spots per town: shared destinations, so desire paths form between them.</summary>
    public int SpotsPerTown { get; init; } = 6;

    /// <summary>Pause at each destination, seconds (uniform).</summary>
    public double PauseMinS { get; init; } = 20;

    public double PauseMaxS { get; init; } = 90;

    /// <summary>Homes only within this radius of the focus point (0 = the whole world).</summary>
    public double FocusX { get; init; }

    public double FocusZ { get; init; }

    public double FocusRadiusM { get; init; }

    public ulong Seed { get; init; } = 1;

    public void Validate()
    {
        if (Count < 0 || Count > 100_000 || RoadShare < 0 || TripShare < 0 || WanderShare < 0 || RoadShare + TripShare + WanderShare <= 0
            || MountShare < 0 || MountShare > 1 || !(MaxTripM > 0) || LateralSigmaM < 0 || SpotsPerTown < 2 || PauseMinS < 0
            || PauseMaxS < PauseMinS || FocusRadiusM < 0)
        {
            throw new ArgumentException("walker parameters out of range");
        }
    }
}

public enum WalkerKind : byte
{
    Road = 0,
    Trip = 1,
    Wander = 2,
}

/// <summary>
/// Walkers over a TERRA world plan, depositing into a <see cref="WearField"/>. Road followers walk out along a road from their
/// home and back; travellers go to another POI within reach and back, on a line shared by everyone on that pair (bent through
/// a hashed midpoint, so pairs differ but each pair has ONE desire path); wanderers go between shared spots in their town.
/// Lines avoid sea and lakes (coarse water raster). Deterministic for one seed and one step sequence.
/// </summary>
public sealed class WalkerSim
{
    // WaterResult.Kind values, as documented on that public field (0 land, 1 sea, 2 lake, 3 river).
    private const byte KindSea = 1, KindLake = 2;

    private readonly WorldPlan _plan;
    private readonly WearField _field;
    private readonly WalkerParams _p;
    private readonly Poi[] _homes;
    private readonly Walker[] _walkers;

    public WalkerSim(WorldPlan plan, WearField field, WalkerParams p)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(p);
        p.Validate();
        _plan = plan;
        _field = field;
        _p = p;
        _homes = PickHomes(plan, p);
        _walkers = new Walker[_homes.Length == 0 ? 0 : p.Count];
        double total = p.RoadShare + p.TripShare + p.WanderShare;
        for (int i = 0; i < _walkers.Length; i++)
        {
            var rng = new Rng(p.Seed, (ulong)i);
            double u = rng.Next() * total;
            WalkerKind kind = u < p.RoadShare ? WalkerKind.Road : u < p.RoadShare + p.TripShare ? WalkerKind.Trip : WalkerKind.Wander;
            Poi home = _homes[i % _homes.Length];
            Walker w = new() { Kind = kind, Home = home, Mount = rng.Next() < p.MountShare, Rng = rng };
            (w.X, w.Z) = Spot(home, (int)(rng.Next() * p.SpotsPerTown));
            w.Pause = rng.Next() * p.PauseMaxS; // staggered starts
            _walkers[i] = w;
        }
    }

    public int Count => _walkers.Length;

    public int HomeCount => _homes.Length;

    /// <summary>Metres walked since creation, all walkers.</summary>
    public double DistanceM { get; private set; }

    /// <summary>Positions, for the editor's debug overlay.</summary>
    public IEnumerable<(double X, double Z, WalkerKind Kind, bool Mount)> Positions()
    {
        foreach (Walker w in _walkers)
        {
            yield return (w.X, w.Z, w.Kind, w.Mount);
        }
    }

    /// <summary>Advances every walker by <paramref name="dt"/> simulated seconds, depositing along the way. Does not advance the field.</summary>
    public void Step(double dt)
    {
        double speed = _field.Profile.WalkSpeedMps;
        foreach (Walker w in _walkers)
        {
            double left = dt;
            while (left > 1e-9)
            {
                if (w.Pause > 0)
                {
                    double p = Math.Min(w.Pause, left);
                    w.Pause -= p;
                    left -= p;
                    continue;
                }

                if (w.Path is null || w.Seg >= w.Path.Length - 1)
                {
                    PlanTrip(w);
                    if (w.Path is null)
                    {
                        w.Pause = _p.PauseMaxS; // nowhere to go: wait and retry
                        continue;
                    }
                }

                (double tx, double tz) = Offset(w, w.Seg + 1);
                double dx = tx - w.X, dz = tz - w.Z;
                double dist = Math.Sqrt(dx * dx + dz * dz);
                double can = speed * left;
                double weight = w.Mount ? _field.Profile.MountWeight : 1;
                if (can >= dist)
                {
                    double t = dist / speed;
                    Walk(w, tx, tz, dist, speed, weight);
                    DistanceM += dist;
                    (w.X, w.Z) = (tx, tz);
                    left -= t;
                    if (++w.Seg >= w.Path.Length - 1)
                    {
                        w.Pause = _p.PauseMinS + w.Rng.Next() * (_p.PauseMaxS - _p.PauseMinS);
                    }
                }
                else
                {
                    double f = can / dist;
                    double nx = w.X + dx * f, nz = w.Z + dz * f;
                    Walk(w, nx, nz, can, speed, weight);
                    DistanceM += can;
                    (w.X, w.Z) = (nx, nz);
                    left = 0;
                }
            }
        }
    }

    /// <summary>
    /// Deposits along the walker's move from its position to <c>(x, z)</c> (length <paramref name="len"/>): one sample every half
    /// cell of distance walked, carried across steps and segments, each worth the time it takes to walk that spacing. The deposit
    /// therefore depends on the distance walked only, never on the tick rate or the acceleration.
    /// </summary>
    private void Walk(Walker w, double x, double z, double len, double speed, double weight)
    {
        double spacing = _field.CellM / 2, perSample = spacing / speed;
        double d = w.ToSample;
        while (d <= len)
        {
            double t = len > 0 ? d / len : 0;
            _field.Deposit(w.X + (x - w.X) * t, w.Z + (z - w.Z) * t, perSample, weight);
            d += spacing;
        }

        w.ToSample = d - len;
    }

    private void PlanTrip(Walker w)
    {
        w.Seg = 0;
        // A return trip reverses the outbound path (same line, same offset side flipped by the reversal).
        if (w.Outbound is not null)
        {
            w.Path = w.Outbound.Reverse().ToArray();
            w.Outbound = null;
            return;
        }

        w.Path = null;
        w.Lateral = Gaussian(w.Rng) * _p.LateralSigmaM;
        (double X, double Z)[] path = w.Kind switch
        {
            WalkerKind.Road => RoadPath(w),
            WalkerKind.Trip => TripPath(w),
            _ => null,
        };
        path ??= WanderPath(w);
        if (path is null || path.Length < 2)
        {
            return;
        }

        path[0] = (w.X, w.Z); // start where the walker stands
        w.Path = path;
        w.Outbound = w.Kind == WalkerKind.Wander ? null : path;
    }

    private (double, double)[] RoadPath(Walker w)
    {
        Road[] roads = _plan.Roads.Roads;
        var mine = new List<Road>();
        foreach (Road r in roads)
        {
            if (r.From == w.Home.Id || r.To == w.Home.Id)
            {
                mine.Add(r);
            }
        }

        if (mine.Count == 0)
        {
            return null;
        }

        Road road = mine[(int)(w.Rng.Next() * mine.Count)];
        bool forward = road.From == w.Home.Id;
        int n = road.X.Length;
        double limit = 200 + w.Rng.Next() * (_p.MaxTripM - 200);
        var path = new List<(double, double)> { (w.X, w.Z) };
        double walked = 0;
        double px = w.X, pz = w.Z;
        for (int k = 0; k < n; k++)
        {
            int idx = forward ? k : n - 1 - k;
            double x = road.X[idx], z = road.Z[idx];
            walked += Math.Sqrt((x - px) * (x - px) + (z - pz) * (z - pz));
            path.Add((x, z));
            (px, pz) = (x, z);
            if (walked >= limit)
            {
                break;
            }
        }

        return [.. path];
    }

    private (double, double)[] TripPath(Walker w)
    {
        Poi home = w.Home;
        var reach = new List<Poi>();
        foreach (Poi q in _plan.Pois)
        {
            double d = Math.Sqrt((q.X - home.X) * (q.X - home.X) + (q.Z - home.Z) * (q.Z - home.Z));
            if (q.Id != home.Id && d <= _p.MaxTripM)
            {
                reach.Add(q);
            }
        }

        for (int attempt = 0; attempt < 4 && reach.Count > 0; attempt++)
        {
            Poi to = reach[(int)(w.Rng.Next() * reach.Count)];
            // One shared line per unordered pair: midpoint bent sideways by a hash of the pair (±12 % of the length).
            int a = Math.Min(home.Id, to.Id), b = Math.Max(home.Id, to.Id);
            double bend = (new Rng(_p.Seed ^ 0x9E37_79B9UL, ((ulong)(uint)a << 32) | (uint)b).Next() - 0.5) * 0.24;
            double dx = to.X - home.X, dz = to.Z - home.Z;
            double mx = (home.X + to.X) / 2 - dz * bend, mz = (home.Z + to.Z) / 2 + dx * bend;
            (double, double)[] path = [(w.X, w.Z), (home.X, home.Z), (mx, mz), (to.X, to.Z)];
            if (Dry(path))
            {
                return path;
            }
        }

        return null;
    }

    private (double, double)[] WanderPath(Walker w)
    {
        (double x, double z) = Spot(w.Home, (int)(w.Rng.Next() * _p.SpotsPerTown));
        return [(w.X, w.Z), (x, z)];
    }

    /// <summary>A shared wander spot in a POI: hashed position within 1.2 × its radius.</summary>
    private (double X, double Z) Spot(Poi home, int k)
    {
        var r = new Rng(_p.Seed ^ 0x5157_0715UL, ((ulong)(uint)home.Id << 32) | (uint)k);
        double ang = r.Next() * 2 * Math.PI, rad = Math.Sqrt(r.Next()) * home.RadiusM * 1.2;
        return (home.X + Math.Cos(ang) * rad, home.Z + Math.Sin(ang) * rad);
    }

    /// <summary>The walker's position target for path point <paramref name="k"/>, shifted by its lateral offset.</summary>
    private static (double X, double Z) Offset((double X, double Z)[] path, int k, double lateral)
    {
        (double x, double z) = path[k];
        (double ax, double az) = path[Math.Max(0, k - 1)];
        (double bx, double bz) = path[Math.Min(path.Length - 1, k + 1)];
        double dx = bx - ax, dz = bz - az;
        double len = Math.Sqrt(dx * dx + dz * dz);
        return len < 1e-9 ? (x, z) : (x - dz / len * lateral, z + dx / len * lateral);
    }

    private static (double X, double Z) Offset(Walker w, int k) => Offset(w.Path, k, w.Lateral);

    private bool Dry((double X, double Z)[] path)
    {
        CoarseGrid cg = _plan.Water.Height;
        for (int s = 1; s < path.Length; s++)
        {
            (double ax, double az) = path[s - 1];
            (double bx, double bz) = path[s];
            double len = Math.Sqrt((bx - ax) * (bx - ax) + (bz - az) * (bz - az));
            int n = Math.Max(1, (int)(len / (cg.CellM / 2)));
            for (int i = 0; i <= n; i++)
            {
                double t = (double)i / n;
                int ci = Math.Clamp((int)Math.Round((ax + (bx - ax) * t - cg.OriginM) / cg.CellM), 0, cg.Posts - 1);
                int cj = Math.Clamp((int)Math.Round((az + (bz - az) * t - cg.OriginM) / cg.CellM), 0, cg.Posts - 1);
                byte kind = _plan.Water.Kind[cj * cg.Posts + ci];
                if (kind is KindSea or KindLake)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static Poi[] PickHomes(WorldPlan plan, WalkerParams p)
    {
        bool InFocus(Poi q) => p.FocusRadiusM <= 0
            || (q.X - p.FocusX) * (q.X - p.FocusX) + (q.Z - p.FocusZ) * (q.Z - p.FocusZ) <= p.FocusRadiusM * p.FocusRadiusM;
        Poi[] towns = plan.Pois.Where(q => q.Type == PoiType.Town && InFocus(q)).OrderBy(q => q.Id).ToArray();
        return towns.Length > 0 ? towns : plan.Pois.Where(InFocus).OrderBy(q => q.Id).ToArray();
    }

    private static double Gaussian(Rng r)
    {
        double u1 = Math.Max(r.Next(), 1e-12), u2 = r.Next();
        return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }

    private sealed class Walker
    {
        public WalkerKind Kind;
        public Poi Home;
        public bool Mount;
        public Rng Rng;
        public double X, Z, Pause, Lateral;

        /// <summary>Metres to walk before the next deposit sample (carried across steps and segments).</summary>
        public double ToSample;
        public (double X, double Z)[] Path, Outbound;
        public int Seg;
    }

    /// <summary>SplitMix64 stream per (seed, stream id): a walker's draws never depend on another walker's.</summary>
    private sealed class Rng(ulong seed, ulong stream)
    {
        private ulong _s = seed * 0x9E37_79B9_7F4A_7C15UL ^ (stream + 0xD1B5_4A32_D192_ED03UL);

        public double Next()
        {
            ulong z = _s += 0x9E37_79B9_7F4A_7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D0_49BB_1331_11EBUL;
            z ^= z >> 31;
            return (z >> 11) * (1.0 / (1UL << 53));
        }
    }
}
