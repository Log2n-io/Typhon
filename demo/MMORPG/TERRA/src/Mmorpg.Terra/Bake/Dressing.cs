using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Core;
using Mmorpg.Terra.Plan;
using Mmorpg.Terra.Props;

namespace Mmorpg.Terra.Bake;

/// <summary>
/// Layer 8b — dressing of the POI pads (README §3.1 row 8). A POI's layout is a pure function of (plan, POI), computed once
/// and cached on the plan; a chunk emits the items whose centre it owns, so a building on a chunk border is emitted exactly
/// once. Everything stands on the flat pad (y = pad height), inside <c>radius − margin</c>, clear of road ribbons, and no two
/// footprints overlap (rejection against every item already placed).
/// <list type="bullet">
/// <item><b>Town:</b> a well on the plaza, civic buildings on the first ring, homes and trades on the outer rings (lots walked
/// around each ring, a few left empty as yards), doors facing the plaza, gate towers where roads cross the edge, street
/// clutter in front of doors. One team colour per town (Hex buildings come in blue / green / red / yellow).</item>
/// <item><b>Fortress:</b> a castle at the centre, barracks / archery / smithy around it, towers on the rim.</item>
/// <item><b>Lair:</b> a rock den (a ring of large rocks with an opening, loot and ore inside, dead trees outside), or a
/// bandit camp outside forests (tents round a campfire, logs and racks).</item>
/// <item><b>Ruin:</b> a broken square of walls with pillars at the corners, dirt floor patches and rubble inside.</item>
/// </list>
/// Rank 0 on every item: dressing ignores the client's density multiplier.
/// </summary>
internal static class Dressing
{
    /// <summary>
    /// One placed item. <see cref="Fp"/> = footprint radius × scale (the overlap and clearance radius); BoxMinX..BoxMaxZ = the
    /// model's local XZ bounds × scale (all 0 when unknown), rotated by <see cref="Yaw"/> into the world.
    /// </summary>
    internal readonly record struct Item(string Role, double X, double Z, double Yaw, ushort Asset, float Scale, double Fp, bool IsBuilding,
        double BoxMinX = 0, double BoxMinZ = 0, double BoxMaxX = 0, double BoxMaxZ = 0);

    /// <summary>
    /// Added to the facing angle so a building's door faces the plaza (yaw 0 leaves a model as authored). The Hex models'
    /// door side is their +Z: checked on screen 2026-11-07 (with π every door faced away from the plaza).
    /// </summary>
    internal const double DoorYawOffset = 0;

    private const double Gap = 2.5, EdgeMargin = 6;

    /// <summary>Clearance from a road edge beyond the item's footprint.</summary>
    internal const double RoadGap = 1.5;

    /// <summary>The largest scale a layout applies (den rocks ×2–3): sizes the plan's dressing road index reach.</summary>
    internal const double MaxScale = 3;

    /// <summary>Amplitude of the noise on the town dirt edges (streets, plaza, yards), metres.</summary>
    internal const double DirtEdgeWobbleM = 3.0;

    private static readonly string[] Teams = ["blue", "green", "red", "yellow"];

    /// <summary>Distinct street-clutter models one town uses.</summary>
    private const int StreetKitModels = 8;

    /// <summary>No water within this many metres of a footprint (bank setback).</summary>
    internal const double BankSetback = 4;

    /// <summary>A street of a POI: a main street (a road clipped to the pad) or a side lane. Polyline with cumulative length.</summary>
    internal sealed class Street
    {
        private readonly double[] _s;

        public Street(double[] x, double[] z, double half, bool main)
        {
            X = x;
            Z = z;
            Half = half;
            Main = main;
            _s = new double[x.Length];
            for (int k = 1; k < x.Length; k++)
            {
                _s[k] = _s[k - 1] + Math.Sqrt((x[k] - x[k - 1]) * (x[k] - x[k - 1]) + (z[k] - z[k - 1]) * (z[k] - z[k - 1]));
            }
        }

        public double[] X { get; }

        public double[] Z { get; }

        public double Half { get; }

        public bool Main { get; }

        public double Length => _s[^1];

        /// <summary>Point and unit tangent at arc length <paramref name="s"/> (clamped to the polyline).</summary>
        public (double X, double Z, double Tx, double Tz) At(double s)
        {
            s = Math.Clamp(s, 0, Length);
            int k = 1;
            while (k < _s.Length - 1 && _s[k] < s)
            {
                k++;
            }

            double seg = Math.Max(1e-12, _s[k] - _s[k - 1]), t = (s - _s[k - 1]) / seg;
            double tx = (X[k] - X[k - 1]) / seg, tz = (Z[k] - Z[k - 1]) / seg;
            return (X[k - 1] + t * (X[k] - X[k - 1]), Z[k - 1] + t * (Z[k] - Z[k - 1]), tx, tz);
        }

        /// <summary>Segment index and fraction at arc length <paramref name="s"/> (clamped), for per-point data like heights.</summary>
        public (int Seg, double T) Locate(double s)
        {
            s = Math.Clamp(s, 0, Length);
            int k = 1;
            while (k < _s.Length - 1 && _s[k] < s)
            {
                k++;
            }

            return (k - 1, Math.Clamp((s - _s[k - 1]) / Math.Max(1e-12, _s[k] - _s[k - 1]), 0, 1));
        }

        /// <summary>Arc length of the polyline point nearest (x, z).</summary>
        public double ArcOf(double x, double z)
        {
            double best = double.PositiveInfinity, arc = 0;
            for (int k = 0; k + 1 < X.Length; k++)
            {
                double ax = X[k], az = Z[k], dx = X[k + 1] - ax, dz = Z[k + 1] - az, len2 = dx * dx + dz * dz;
                double t = len2 > 0 ? Math.Clamp(((x - ax) * dx + (z - az) * dz) / len2, 0, 1) : 0;
                double ex = ax + t * dx - x, ez = az + t * dz - z, d2 = ex * ex + ez * ez;
                if (d2 < best)
                {
                    best = d2;
                    arc = _s[k] + t * (_s[k + 1] - _s[k]);
                }
            }

            return arc;
        }

        /// <summary>The polyline up to arc length <paramref name="end"/>.</summary>
        public Street Cut(double end)
        {
            (double ex, double ez, _, _) = At(end);
            var xs = new List<double>();
            var zs = new List<double>();
            for (int k = 0; k < X.Length && _s[k] < end; k++)
            {
                xs.Add(X[k]);
                zs.Add(Z[k]);
            }

            xs.Add(ex);
            zs.Add(ez);
            return new Street([.. xs], [.. zs], Half, Main);
        }

        /// <summary>Distance from (x, z) to the polyline.</summary>
        public double Distance(double x, double z)
        {
            double best = double.PositiveInfinity;
            for (int k = 0; k + 1 < X.Length; k++)
            {
                double ax = X[k], az = Z[k], dx = X[k + 1] - ax, dz = Z[k + 1] - az, len2 = dx * dx + dz * dz;
                double t = len2 > 0 ? Math.Clamp(((x - ax) * dx + (z - az) * dz) / len2, 0, 1) : 0;
                double ex = ax + t * dx - x, ez = az + t * dz - z;
                best = Math.Min(best, ex * ex + ez * ez);
            }

            return Math.Sqrt(best);
        }
    }

    /// <summary>A POI's layout: its items, its streets (towns), and for towns the dirt cells (<see cref="IsDirt"/>).</summary>
    internal sealed record PoiLayout(Item[] Items, Street[] Streets, bool[] Dirt, int DirtI0, int DirtJ0, int DirtSide, string SizeClass = "");

    /// <summary>
    /// The chunk's dressing instances (chunk-local positions), in POI id then layout order. Every DetMath call above makes the
    /// layout bit-identical across platforms (libm sin/cos are not; review 2026-11-07).
    /// </summary>
    public static PropInstance[] Bake(WorldPlan plan, int gx0, int gz0, int n)
    {
        if (!plan.Params.Scatter.Enabled || plan.Pois.Count == 0)
        {
            return [];
        }

        double s = plan.Grid.SpacingM, x0 = plan.Grid.PostCoord(gx0), z0 = plan.Grid.PostCoord(gz0), size = n * s;
        var result = new List<PropInstance>();
        foreach ((Item it, double y) in Bridges(plan))
        {
            if (it.X >= x0 && it.X < x0 + size && it.Z >= z0 && it.Z < z0 + size)
            {
                ushort yaw = (ushort)((long)Math.Round(Wrap(it.Yaw) / (2 * Math.PI) * 65536) & 0xFFFF);
                result.Add(PropInstances.Local(it.Asset, 0, (byte)ScatterClass.Building, it.X, (float)y, it.Z, x0, z0, size, yaw, it.Scale));
            }
        }

        foreach (Poi q in plan.Pois)
        {
            if (q.X + q.RadiusM < x0 || q.X - q.RadiusM >= x0 + size || q.Z + q.RadiusM < z0 || q.Z - q.RadiusM >= z0 + size)
            {
                continue;
            }

            foreach (Item it in Layout(plan, q))
            {
                if (it.X < x0 || it.X >= x0 + size || it.Z < z0 || it.Z >= z0 + size)
                {
                    continue;
                }

                byte cls = (byte)(it.IsBuilding ? ScatterClass.Building : ScatterClass.Dressing);
                ushort yaw = (ushort)((long)Math.Round(Wrap(it.Yaw) / (2 * Math.PI) * 65536) & 0xFFFF);
                result.Add(PropInstances.Local(it.Asset, 0, cls, it.X, (float)q.PadHeightM, it.Z, x0, z0, size, yaw, it.Scale));
            }
        }

        return [.. result];
    }

    /// <summary>
    /// Wet span of ASSET's road bridge piece (<c>mm.hex.building_bridge_{a,b}_road</c>, catalogue 42: 17.8 m along its z,
    /// 3.4 m deck, piers 8.9 m into the bed). A wet run longer than one span gets a chain of pieces.
    /// </summary>
    internal const double BridgeSpanM = 17.8;

    /// <summary>
    /// Road bridges (mmo-main look notes, 2026-11-07: "the road meets the river with no bridge"). Wetness is measured on the
    /// FINE water along each road (<see cref="RoadPointWet"/> every 2 m), not RoadStage's per-point flags: those mark coarse
    /// river cells on the A* path, and a diagonal step jumps a one-cell river line (seed 1: 0 flags, visible crossings). Each
    /// wet run (runs closer than 6 m merged) gets ceil((length + 2 m) / span) pieces centred on it along the road: one piece
    /// whenever the crossing fits a span, the deck at the higher bank's bed height. Pure function of the plan, cached; the owning chunk emits each piece.
    /// </summary>
    internal static (Item Item, double Y)[] Bridges(WorldPlan plan) => plan.BridgeCache.Value;

    /// <summary>Whether a road point stands on water: any of the four posts around it is wet (the test uses the same rule).</summary>
    internal static bool RoadPointWet(WorldPlan plan, double x, double z)
    {
        WorldGrid g = plan.Grid;
        int i = (int)Math.Floor((x - g.OriginM) / g.SpacingM), j = (int)Math.Floor((z - g.OriginM) / g.SpacingM);
        for (int dj = 0; dj <= 1; dj++)
        {
            for (int di = 0; di <= 1; di++)
            {
                int pi = Math.Clamp(i + di, 0, g.CellsPerSide), pj = Math.Clamp(j + dj, 0, g.CellsPerSide);
                if (ChunkBaker.SamplePost(plan, pi, pj).InWater)
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static (Item Item, double Y)[] BuildBridges(WorldPlan plan)
    {
        PropModel[] ms = plan.Props.DressingModels("building:bridge_road");
        var result = new List<(Item, double)>();
        if (ms.Length == 0)
        {
            return [];
        }

        const double step = 2, merge = 6, margin = 1, seat = 3;
        int pick = 0;
        foreach (Road road in plan.Roads.Roads)
        {
            var line = new Street(road.X, road.Z, 0, true);
            // Wet runs along the road, merged across dry gaps shorter than `merge` (an islet does not split a crossing).
            var runs = new List<(double S0, double S1)>();
            for (double s = 0; s <= line.Length; s += step)
            {
                (double x, double z, _, _) = line.At(s);
                if (!RoadPointWet(plan, x, z))
                {
                    continue;
                }

                if (runs.Count > 0 && s - runs[^1].S1 <= merge)
                {
                    runs[^1] = (runs[^1].S0, s);
                }
                else
                {
                    runs.Add((s, s));
                }
            }

            foreach ((double s0, double s1) in runs)
            {
                // One piece when the crossing fits a span (mmo-main: two humps over a 20 m river read as two bridges);
                // a chain only for longer crossings. Centred on the wet run, deck at the higher bank: the ends seat on the
                // banks instead of sinking to the river's bed profile.
                double wet = s1 - s0 + margin * 2;
                int pieces = Math.Max(1, (int)Math.Ceiling(wet / BridgeSpanM));
                double y = Math.Max(HeightAt(road, line, s0 - seat), HeightAt(road, line, s1 + seat));
                PropModel m = ms[pick++ % ms.Length];
                ushort asset = m.Variants.TryGetValue("neutral", out ushort v) ? v : m.Fallback;
                for (int k = 0; k < pieces; k++)
                {
                    double sc = (s0 + s1) / 2 + (k - (pieces - 1) / 2.0) * BridgeSpanM;
                    (double cx, double cz, double tx, double tz) = line.At(sc);
                    result.Add((new Item("building:bridge_road", cx, cz, DetMath.Atan2(tx, tz), asset, 1, m.FootprintM, true), y));
                }
            }
        }

        return [.. result];
    }

    private static double HeightAt(Road road, Street line, double s)
    {
        (int seg, double t) = line.Locate(s);
        return road.H[seg] + t * (road.H[Math.Min(seg + 1, road.H.Length - 1)] - road.H[seg]);
    }

    /// <summary>Contact darkening of the dressing near a chunk (buildings strongest; fence lines and lanterns none).</summary>
    internal static void Contacts(WorldPlan plan, int gx0, int gz0, int n, List<TerrainLight.Contact> contacts)
    {
        double s = plan.Grid.SpacingM, m = plan.ContactMarginM, x0 = plan.Grid.PostCoord(gx0) - m, z0 = plan.Grid.PostCoord(gz0) - m;
        double size = n * s + 2 * m;
        foreach (Poi q in plan.Pois)
        {
            if (q.X + q.RadiusM < x0 || q.X - q.RadiusM >= x0 + size || q.Z + q.RadiusM < z0 || q.Z - q.RadiusM >= z0 + size)
            {
                continue;
            }

            foreach (Item it in Layout(plan, q))
            {
                if (!(it.X >= x0 && it.X < x0 + size && it.Z >= z0 && it.Z < z0 + size))
                {
                    continue;
                }

                TerrainLight.Contact ct;
                if (it.IsBuilding && it.BoxMaxX > it.BoxMinX && it.BoxMaxZ > it.BoxMinZ)
                {
                    // The footprint rectangle, oriented by the yaw (BuiltFloor caps it: a subtle shade around the walls).
                    (double sin, double cos) = DetMath.SinCos(it.Yaw);
                    ct = new TerrainLight.Contact(it.X, it.Z, it.Fp, 1 - TerrainLight.BuiltFloor, true, true, cos, sin, it.BoxMinX, it.BoxMinZ,
                        it.BoxMaxX, it.BoxMaxZ);
                }
                else if (it.IsBuilding)
                {
                    ct = TerrainLight.Contact.Disc(it.X, it.Z, it.Fp, 1 - TerrainLight.BuiltFloor, true);
                }
                else if (it.Role is "fence" or "fence_post" or "gate" or "lantern" or "signpost" or "ruin_floor")
                {
                    continue;
                }
                else
                {
                    ct = TerrainLight.Contact.Disc(it.X, it.Z, it.Fp, 0.12, true); // round blobs for small props only
                }

                if (ct.Reach > m)
                {
                    throw new InvalidOperationException($"contact '{it.Role}' reaches {ct.Reach:F1} m > the contact margin {m:F1} m: chunk seams would break");
                }

                contacts.Add(ct);
            }
        }
    }

    /// <summary>The POI's items (world coordinates).</summary>
    internal static Item[] Layout(WorldPlan plan, Poi q) => Full(plan, q).Items;

    /// <summary>The POI's full layout, computed once and cached on the plan.</summary>
    internal static PoiLayout Full(WorldPlan plan, Poi q)
        => plan.DressingCache.GetOrAdd(q.Id, static (_, a) => new Lazy<PoiLayout>(() => new Builder(a.plan, a.q).Build()), (plan, q)).Value;

    /// <summary>
    /// Whether the town-pad cell centred at (x, z) is packed dirt (street, plaza, yard) rather than the biome's own ground:
    /// a town is not a bare pad (mmo-main look notes, 2026-11-07). Non-town POIs: always dirt.
    /// </summary>
    internal static bool IsDirt(WorldPlan plan, Poi q, double x, double z)
    {
        PoiLayout l = Full(plan, q);
        if (l.Dirt == null)
        {
            return true;
        }

        int i = (int)Math.Floor((x - plan.Grid.OriginM) / plan.Grid.SpacingM) - l.DirtI0;
        int j = (int)Math.Floor((z - plan.Grid.OriginM) / plan.Grid.SpacingM) - l.DirtJ0;
        return i >= 0 && j >= 0 && i < l.DirtSide && j < l.DirtSide && l.Dirt[j * l.DirtSide + i];
    }

    private static double Wrap(double a)
    {
        a %= 2 * Math.PI;
        return a < 0 ? a + 2 * Math.PI : a;
    }

    private sealed class Builder
    {
        private readonly WorldPlan _plan;
        private readonly Poi _q;
        private readonly PropTable _props;
        private readonly List<Item> _items = [];
        private readonly string _team;
        private readonly double _kitU;
        private readonly List<Street> _streets = [];

        /// <summary>The town's size class (hamlet / village / town), or "" for other POIs.</summary>
        public string Class { get; private set; } = "";
        private readonly PropModel[] _streetKit;
        private double _plaza;
        private double _size = 1; // town size class: the fraction of the pad built on (hamlet 0.55, village 0.8, town 1)
        private ulong _h;

        public Builder(WorldPlan plan, Poi q)
        {
            _plan = plan;
            _q = q;
            _props = plan.Props;
            _h = Hash64.Of(plan.Keys.Scatter ^ 0xD5E55UL, (ulong)q.Id);
            _team = Teams[(int)(Next() * Teams.Length)];
            _kitU = Next();
            // A town shows a few clutter models, not the whole street kit: every distinct model costs a draw (budget ≤ 150 at a
            // town view, 2026-11-07). StreetKitModels of them, chosen per POI.
            PropModel[] kit = plan.Props.DressingModels("street");
            _streetKit = [.. kit.Select(m => (m, k: Next())).OrderBy(t => t.k).Take(StreetKitModels).Select(t => t.m)];
        }

        private double Next()
        {
            _h = Hash64.Mix(_h + 0x9E3779B97F4A7C15UL);
            return Hash64.ToUnit(_h);
        }

        public PoiLayout Build()
        {
            switch (_q.Type)
            {
                case PoiType.Town:
                    Town();
                    break;
                case PoiType.Fortress:
                    Fortress();
                    break;
                case PoiType.Lair:
                    if (Camp())
                    {
                        CampLayout();
                    }
                    else
                    {
                        Den();
                    }

                    break;
                default:
                    Ruin();
                    break;
            }

            if (_q.Type == PoiType.Town)
            {
                (bool[] mask, int i0, int j0, int side) = DirtMask();
                return new PoiLayout([.. _items], [.. _streets], mask, i0, j0, side, Class);
            }

            return new PoiLayout([.. _items], [.. _streets], null, 0, 0, 0);
        }

        // ---- towns ----------------------------------------------------------------------------------------------------------

        private static readonly string[] CivicRoles =
        [
            "building:townhall", "building:market", "building:church", "building:tavern",
        ];

        /// <summary>Street front between plot and street edge, metres: a shared setback, so a street reads as a street.</summary>
        private const double Setback = 1.5;

        /// <summary>Half width of a side lane (3.2 m, packed dirt).</summary>
        internal const double LaneHalf = 1.6;

        /// <summary>
        /// Town pass 2 (mmo-main look notes, 2026-11-07: "a field of houses on a parking lot, not a town"): a street graph first
        /// (the roads into town are the main streets; side lanes branch off them), then lots walked along both sides of every
        /// street with their door (+Z) facing it at a shared setback, alleys between; denser at the core, sparser at the edge
        /// (farms and stables), landmarks around the plaza. Dirt only on streets, plaza and yards (<see cref="IsDirt"/>).
        /// </summary>
        private void Town()
        {
            double r = _q.RadiusM;
            // Size classes (mmo-main: some towns must read dense): hamlet 30 %, village 45 %, town 25 %. A hash of the POI alone,
            // not the layout stream: the class must not change with the catalogue (the stream's draws depend on its kit sizes).
            double sz = Hash64.ToUnit(Hash64.Of(_plan.Keys.Scatter ^ 0x512EC1A55UL, (ulong)_q.Id));
            _size = sz < 0.3 ? 0.55 : sz < 0.75 ? 0.8 : 1.0;
            Class = _size < 0.6 ? "hamlet" : _size < 0.9 ? "village" : "town";
            _plaza = (_size < 0.6 ? 0.1 : 0.14) * r;
            MainStreets();
            Try("building:well", _q.X, _q.Z, 0);
            if (_size >= 0.8)
            {
                GateTowers(); // a hamlet has no gate
            }

            Signposts();
            int civic = 0;
            WalkRing(_plaza + 9, () => civic < CivicRoles.Length ? CivicRoles[civic++] : null, 0);
            MarketStalls();
            SideLanes();
            foreach (Street st in _streets.ToArray())
            {
                FrontLots(st);
            }

            TrimLanes();

            Gardens();
            Lanterns();
            Strew("bench", 4, _plaza, 4, 0.5);
            Strew("street", 5, _plaza + 3, 10, 0.6);
            StreetClutter();
        }

        /// <summary>
        /// Lots around one ring, each pick taking the arc its footprint needs (doors facing the centre); a lot that does not fit
        /// is skipped; a null pick ends the ring (the civic ring places each landmark once).
        /// </summary>
        private void WalkRing(double radius, Func<string> pick, double emptyChance)
        {
            double theta0 = Next() * 2 * Math.PI, theta = theta0;
            while (theta < theta0 + 2 * Math.PI)
            {
                if (Next() < emptyChance)
                {
                    theta += 12 / radius; // a yard
                    continue;
                }

                string role = pick();
                if (role == null)
                {
                    return;
                }

                PropModel m = Model(role);
                if (m == null)
                {
                    theta += 4 / radius;
                    continue;
                }

                double fp = m.FootprintM;
                double a = theta + fp / radius, rr = radius + (Next() - 0.5) * 3;
                double x = _q.X + rr * DetMath.Sin(a), z = _q.Z + rr * DetMath.Cos(a);
                double facing = DetMath.Atan2(_q.X - x, _q.Z - z) + DoorYawOffset;
                if (Try(role, x, z, facing, m))
                {
                    theta += (2 * fp + Gap) / radius;
                }
                else
                {
                    theta += 3 / radius;
                }
            }
        }

        /// <summary>The road polylines clipped to the pad (minus the edge margin): roads run to the town centre.</summary>
        private void MainStreets()
        {
            double rin = _q.RadiusM - EdgeMargin, half = _plan.Params.Road.WidthM / 2;
            foreach (Road road in _plan.Roads.Roads)
            {
                var xs = new List<double>();
                var zs = new List<double>();
                for (int k = 0; k + 1 < road.X.Length; k++)
                {
                    if (!ClipToDisk(road.X[k], road.Z[k], road.X[k + 1], road.Z[k + 1], rin, out double t0, out double t1))
                    {
                        Flush(xs, zs, half, true);
                        continue;
                    }

                    double dx = road.X[k + 1] - road.X[k], dz = road.Z[k + 1] - road.Z[k];
                    if (xs.Count == 0 || t0 > 0)
                    {
                        Flush(xs, zs, half, true);
                        xs.Add(road.X[k] + t0 * dx);
                        zs.Add(road.Z[k] + t0 * dz);
                    }

                    xs.Add(road.X[k] + t1 * dx);
                    zs.Add(road.Z[k] + t1 * dz);
                    if (t1 < 1)
                    {
                        Flush(xs, zs, half, true);
                    }
                }

                Flush(xs, zs, half, true);
            }
        }

        private void Flush(List<double> xs, List<double> zs, double half, bool main)
        {
            if (xs.Count >= 2)
            {
                var st = new Street([.. xs], [.. zs], half, main);
                if (st.Length >= 4)
                {
                    _streets.Add(st);
                }
            }

            xs.Clear();
            zs.Clear();
        }

        /// <summary>The parameter interval [t0, t1] ⊂ [0, 1] of segment (a, b) inside the disk; false when it misses.</summary>
        private bool ClipToDisk(double ax, double az, double bx, double bz, double rad, out double t0, out double t1)
        {
            double dx = bx - ax, dz = bz - az, fx = ax - _q.X, fz = az - _q.Z;
            double a = dx * dx + dz * dz, b = 2 * (fx * dx + fz * dz), c = fx * fx + fz * fz - rad * rad;
            t0 = t1 = 0;
            if (a == 0)
            {
                return false;
            }

            double disc = b * b - 4 * a * c;
            if (disc <= 0)
            {
                return false;
            }

            double sq = Math.Sqrt(disc);
            t0 = Math.Max(0, (-b - sq) / (2 * a));
            t1 = Math.Min(1, (-b + sq) / (2 * a));
            return t1 > t0;
        }

        /// <summary>
        /// Side lanes off the main streets every ~22–32 m (either side, 85 %), 35–70 m long with a slight bend, cut short where
        /// they would meet water, the pad edge, another street or a building already placed (civic ring, towers).
        /// </summary>
        private void SideLanes()
        {
            foreach (Street main in _streets.Where(s => s.Main).ToArray())
            {
                bool fromEnd = Dist(main.X[^1], main.Z[^1]) < Dist(main.X[0], main.Z[0]);
                for (double d = _plaza + 22; d < main.Length - 14; d += (_size >= 1 ? 18 : 22) + Next() * 10)
                {
                    (double px, double pz, double tx, double tz) = main.At(fromEnd ? main.Length - d : d);
                    if (Dist(px, pz) > _size * _q.RadiusM - 15)
                    {
                        continue;
                    }

                    foreach (double side in new[] { -1.0, 1.0 })
                    {
                        if (Next() < 0.15)
                        {
                            continue;
                        }

                        (double s1, double c1) = DetMath.SinCos((Next() - 0.5) * 0.4);
                        (double s2, double c2) = DetMath.SinCos((Next() - 0.5) * 0.5);
                        double nx = -tz * side, nz = tx * side;
                        double dx = nx * c1 - nz * s1, dz = nx * s1 + nz * c1; // first leg
                        double ex = dx * c2 - dz * s2, ez = dx * s2 + dz * c2; // second leg, bent
                        double len = (35 + Next() * 35) * (_size < 0.6 ? 0.6 : 1);
                        double sx = px + nx * (main.Half + 0.5), sz = pz + nz * (main.Half + 0.5);
                        var xs = new List<double> { sx };
                        var zs = new List<double> { sz };
                        double cx = sx, cz = sz, walked = 0;
                        while (walked < len)
                        {
                            bool second = walked >= len / 2;
                            double nx2 = cx + (second ? ex : dx) * 3, nz2 = cz + (second ? ez : dz) * 3;
                            if (!LaneFree(nx2, nz2, main, walked))
                            {
                                break;
                            }

                            cx = nx2;
                            cz = nz2;
                            xs.Add(cx);
                            zs.Add(cz);
                            walked += 3;
                        }

                        if (walked >= 14)
                        {
                            _streets.Add(new Street([.. xs], [.. zs], LaneHalf, false));
                        }
                    }
                }
            }
        }

        /// <summary>
        /// A lane may continue to (x, z): inside the pad, dry and flat, clear of other streets and of placed items. The first
        /// 12 m ignore the main streets: roads into one town share their path near it (A* reuses road cells), so a lane
        /// leaving one would otherwise start inside the other's clearance and never be laid (seed 1, 2026-11-07).
        /// </summary>
        private bool LaneFree(double x, double z, Street parent, double walked)
        {
            if (!(Dist(x, z) + LaneHalf <= _q.RadiusM - EdgeMargin))
            {
                return false;
            }

            foreach (Street st in _streets)
            {
                double clear = st == parent || (st.Main && walked < 12) ? 0 : st.Main ? st.Half + 6 : 9;
                if (clear > 0 && st.Distance(x, z) < clear)
                {
                    return false;
                }
            }

            foreach (Item o in _items)
            {
                if (Sq(x - o.X) + Sq(z - o.Z) < Sq(o.Fp + LaneHalf + 1))
                {
                    return false;
                }
            }

            return OnDryPad(x, z, LaneHalf, bank: 2);
        }

        /// <summary>
        /// Lots on both sides of a street: door (+Z) to the street at the setback, a 1.5–4 m alley to the next; empty yards grow
        /// towards the edge (density gradient). The main streets skip the plaza.
        /// </summary>
        private void FrontLots(Street st)
        {
            double r = _q.RadiusM;
            foreach (double side in new[] { -1.0, 1.0 })
            {
                double s = 1;
                while (s < st.Length - 2)
                {
                    (double px, double pz, _, _) = st.At(s);
                    double dc = Dist(px, pz) / r;
                    if (Dist(px, pz) < _plaza + 8)
                    {
                        s += 2;
                        continue;
                    }

                    if (dc > _size || Next() < (_size >= 1 ? 0.02 : 0.03) + 0.35 * Shape.SmoothStep(0.65 * _size, _size, dc))
                    {
                        s += 7; // a yard or a garden
                        continue;
                    }

                    string role = RoleAt(dc, st.Main);
                    PropModel m = Model(role);
                    if (m == null)
                    {
                        s += 3;
                        continue;
                    }

                    double scale = 0.95 + 0.1 * Next(), fp = m.FootprintM * scale;
                    (px, pz, double tx, double tz) = st.At(Math.Min(s + fp, st.Length));
                    double nx = -tz * side, nz = tx * side, off = st.Half + Setback + fp;
                    double x = px + nx * off, z = pz + nz * off;
                    if (Try(role, x, z, DetMath.Atan2(-nx, -nz) + DoorYawOffset, m, scale))
                    {
                        s += 2 * fp + 1.5 + Next() * 2.5; // an alley
                    }
                    else
                    {
                        s += 2;
                    }
                }
            }
        }

        /// <summary>
        /// Lanes end at a lot (mmo-main: "lane stubs end in nothing"): each lane is cut 3 m past the farthest lot fronting it;
        /// a lane with no lot is removed. Runs after the lots, before anything that reads the lanes (gardens, dirt mask).
        /// </summary>
        private void TrimLanes()
        {
            for (int k = _streets.Count - 1; k >= 0; k--)
            {
                Street st = _streets[k];
                if (st.Main)
                {
                    continue;
                }

                double last = -1;
                foreach (Item b in _items)
                {
                    if (!b.IsBuilding || st.Distance(b.X, b.Z) > st.Half + Setback + b.Fp + 1.5)
                    {
                        continue;
                    }

                    last = Math.Max(last, st.ArcOf(b.X, b.Z) + b.Fp);
                }

                if (last < 0)
                {
                    _streets.RemoveAt(k);
                    continue;
                }

                double end = Math.Min(st.Length, last + 3);
                if (end < st.Length - 0.5)
                {
                    _streets[k] = st.Cut(end);
                }
            }
        }

        /// <summary>The lot mix by distance from the centre (fraction of the radius): trades on the core's main streets, homes everywhere, farms at the edge.</summary>
        private string RoleAt(double dc, bool main)
        {
            if (dc < 0.45)
            {
                return main
                    ? Weighted([("building:home", 4), ("building:tavern", 0.8), ("building:blacksmith", 0.8), ("building:workshop", 0.8), ("building:market", 0.3)])
                    : Weighted([("building:home", 6), ("building:workshop", 1)]);
            }

            return dc < 0.75
                ? Weighted([("building:home", 7), ("building:workshop", 0.8), ("building:stables", 0.5), ("building:blacksmith", 0.4), ("building:tavern", 0.3)])
                : Weighted([("building:home", 5), ("building:stables", 1.2), ("building:mill", 0.8), ("building:barracks", 0.1)]);
        }

        /// <summary>
        /// Fenced gardens behind 45 % of the outer half's homes and stables: fence panels on the three far sides (the house
        /// closes the fourth), posts at the corners, a gate on one side.
        /// </summary>
        private void Gardens()
        {
            PropModel panel = Model("fence");
            if (panel == null)
            {
                return;
            }

            foreach (Item b in _items.Where(i => i.Role is "building:home" or "building:stables").ToArray())
            {
                if (Dist(b.X, b.Z) < 0.5 * _size * _q.RadiusM || Next() >= 0.45)
                {
                    continue;
                }

                (double fs, double fc) = DetMath.SinCos(b.Yaw); // front (to the street); the garden is behind
                double bx = -fs, bz = -fc, tx = fc, tz = -fs;
                double len = 2 * panel.FootprintM, near = b.Fp + 0.5, far = near + 2 * len, halfW = len;
                // corners: near-left, far-left, far-right, near-right (in the building's frame: back = depth, tangent = width)
                (double X, double Z) P(double depth, double side) => (b.X + bx * depth + tx * side, b.Z + bz * depth + tz * side);
                (double, double)[] corners = [P(near, -halfW), P(far, -halfW), P(far, halfW), P(near, halfW)];
                int gateSide = (int)(Next() * 3);
                for (int e = 0; e < 3; e++)
                {
                    (double ax, double az) = corners[e];
                    (double cx, double cz) = corners[e + 1];
                    double ex = cx - ax, ez = cz - az, el = Math.Sqrt(ex * ex + ez * ez);
                    int n = Math.Max(1, (int)Math.Round(el / len));
                    for (int k = 0; k < n; k++)
                    {
                        double t = (k + 0.5) / n, px = ax + ex * t, pz = az + ez * t;
                        double yaw = DetMath.Atan2(-ez, ex); // the panel's long axis is its x
                        string role = e == gateSide && k == n / 2 ? "gate" : "fence";
                        Try(role, px, pz, yaw, role == "fence" ? panel : null, gap: -0.2);
                    }
                }

                foreach ((double cx, double cz) in corners)
                {
                    Try("fence_post", cx, cz, b.Yaw, gap: 0);
                }
            }
        }

        /// <summary>A signpost where each main street enters the built area.</summary>
        private void Signposts()
        {
            foreach (Street st in _streets.Where(s => s.Main).ToArray())
            {
                bool fromEnd = Dist(st.X[^1], st.Z[^1]) < Dist(st.X[0], st.Z[0]);
                double d = Math.Min(st.Length - 2, _size * _q.RadiusM - EdgeMargin - 8);
                (double px, double pz, double tx, double tz) = st.At(fromEnd ? st.Length - d : d);
                double nx = -tz, nz = tx, off = st.Half + RoadGap + 1.2;
                Try("signpost", px + nx * off, pz + nz * off, DetMath.Atan2(tx, tz), gap: 0.3);
            }
        }

        /// <summary>Lanterns along the main streets every ~16 m, alternating sides, at the street edge.</summary>
        private void Lanterns()
        {
            PropModel m = Model("lantern");
            if (m == null)
            {
                return;
            }

            foreach (Street st in _streets.Where(s => s.Main).ToArray())
            {
                double side = 1;
                for (double s = 6; s < st.Length - 4; s += 16)
                {
                    (double px, double pz, double tx, double tz) = st.At(s);
                    if (Dist(px, pz) < _plaza)
                    {
                        continue;
                    }

                    double nx = -tz * side, nz = tx * side, off = st.Half + RoadGap + m.FootprintM + 0.1;
                    Try("lantern", px + nx * off, pz + nz * off, DetMath.Atan2(-nx, -nz), m, gap: 0.3);
                    side = -side;
                }
            }
        }

        /// <summary>A tower on each side of every road where it crosses the pad's edge.</summary>
        private void GateTowers()
        {
            double rg = _q.RadiusM - EdgeMargin - 5, half = _plan.Params.Road.WidthM / 2;
            foreach (Road road in _plan.Roads.Roads)
            {
                for (int k = 0; k + 1 < road.X.Length; k++)
                {
                    double d0 = Math.Sqrt(Sq(road.X[k] - _q.X) + Sq(road.Z[k] - _q.Z));
                    double d1 = Math.Sqrt(Sq(road.X[k + 1] - _q.X) + Sq(road.Z[k + 1] - _q.Z));
                    if ((d0 - rg) * (d1 - rg) > 0 || d0 == d1)
                    {
                        continue; // no crossing (d0 == d1: both ends on the circle, t would be 0/0)
                    }

                    double t = (rg - d0) / (d1 - d0);
                    double cx = road.X[k] + t * (road.X[k + 1] - road.X[k]), cz = road.Z[k] + t * (road.Z[k + 1] - road.Z[k]);
                    double phi = DetMath.Atan2(cx - _q.X, cz - _q.Z);
                    PropModel m = Model("building:tower");
                    if (m == null)
                    {
                        return;
                    }

                    double off = (half + RoadGap + m.FootprintM + 0.5) / rg;
                    foreach (double side in new[] { -1.0, 1.0 })
                    {
                        double a = phi + side * off;
                        Try("building:tower", _q.X + rg * DetMath.Sin(a), _q.Z + rg * DetMath.Cos(a), a, m);
                    }
                }
            }
        }

        /// <summary>Barrels, crates and carts beside doors: 0–2 per building, along its street front.</summary>
        private void StreetClutter()
        {
            Item[] buildings = [.. _items.Where(i => i.IsBuilding && i.Role is not ("building:well" or "building:tower"))];
            foreach (Item b in buildings)
            {
                int count = (int)(Next() * 2.4);
                (double fs, double fc) = DetMath.SinCos(b.Yaw);
                for (int c = 0; c < count; c++)
                {
                    PropModel m = Model("street");
                    if (m == null)
                    {
                        return;
                    }

                    double side = Next() < 0.5 ? -1 : 1, along = side * (b.Fp + m.FootprintM + 0.6), front = (Next() - 0.2) * b.Fp * 0.6;
                    double x = b.X + fc * along + fs * front, z = b.Z - fs * along + fc * front;
                    Try("street", x, z, Next() * 2 * Math.PI, m, gap: 0.4);
                }
            }
        }

        /// <summary>Dirt cells of a town pad: streets (+1.5 m), the plaza (+3 m), building yards (+3 m), clutter (+0.5 m).</summary>
        private (bool[] Mask, int I0, int J0, int Side) DirtMask()
        {
            WorldGrid g = _plan.Grid;
            double s = g.SpacingM;
            int i0 = (int)Math.Floor((_q.X - _q.RadiusM - g.OriginM) / s), j0 = (int)Math.Floor((_q.Z - _q.RadiusM - g.OriginM) / s);
            int side = (int)Math.Ceiling(2 * _q.RadiusM / s) + 2;
            var mask = new bool[side * side];
            for (int j = 0; j < side; j++)
            {
                for (int i = 0; i < side; i++)
                {
                    double x = g.PostCoord(i0 + i) + s / 2, z = g.PostCoord(j0 + j) + s / 2;
                    if (Dist(x, z) > _q.RadiusM)
                    {
                        continue;
                    }

                    // Worn edges, not ruled ones: every threshold wobbles ±3 m with a 12 m noise, so a street along a straight bank
                    // does not leave a straight colour edge for hundreds of metres (mmo-main 2026-11-07, m4-ao-after-street). The
                    // amplitude must exceed the 2 m from an edge cell's centre to its border, or the 4 m cells never flip.
                    double wob = DirtEdgeWobbleM * Noise.Fbm(_plan.Keys.Scatter ^ 0xD127EDUL, x / 12, z / 12, 2);
                    bool dirt = Dist(x, z) < _plaza + 3 + wob;
                    foreach (Street st in _streets)
                    {
                        dirt = dirt || st.Distance(x, z) < st.Half + 1.5 + wob;
                    }

                    foreach (Item o in _items)
                    {
                        dirt = dirt || Sq(x - o.X) + Sq(z - o.Z) < Sq(Math.Max(0, o.Fp + (o.IsBuilding ? 3 + wob : 0.5)));
                    }

                    mask[j * side + i] = dirt;
                }
            }

            return (mask, i0, j0, side);
        }

        private double Dist(double x, double z) => Math.Sqrt(Sq(x - _q.X) + Sq(z - _q.Z));

        private static bool FenceLine(string role) => role is "fence" or "fence_post" or "gate";

        // ---- fortress -------------------------------------------------------------------------------------------------------

        private void Fortress()
        {
            double r = _q.RadiusM;
            Try("building:castle", _q.X, _q.Z, Next() * 2 * Math.PI);
            WalkRing(0.5 * r, () => Weighted([("building:barracks", 2), ("building:archery", 1), ("building:blacksmith", 1), ("building:stables", 0.6)]), 0.2);
            int towers = 5 + (int)(Next() * 3);
            double rt = r - EdgeMargin - 5, a0 = Next() * 2 * Math.PI;
            for (int k = 0; k < towers; k++)
            {
                double a = a0 + k * 2 * Math.PI / towers;
                Try("building:tower", _q.X + rt * DetMath.Sin(a), _q.Z + rt * DetMath.Cos(a), a);
            }

            StreetClutter();
        }

        // ---- lairs ----------------------------------------------------------------------------------------------------------

        /// <summary>A camp outside forests, 40 % of those lairs; a den otherwise.</summary>
        private bool Camp()
        {
            CellInfo ci = Scatter.HaloCell(_plan, Cell(_q.X), Cell(_q.Z));
            return ci.Zone != Zone.Forest && Next() < 0.4;
        }

        private int Cell(double v) => Math.Clamp((int)Math.Floor((v - _plan.Grid.OriginM) / _plan.Grid.SpacingM), 0, _plan.Grid.CellsPerSide - 1);

        private void Den()
        {
            double r = _q.RadiusM;
            // The rock ring: large rock models only (no pebbles), ×2–3, an opening of two slots.
            PropModel[] big = [.. _props.DressingModels("lair_rock").Where(m => m.FootprintM >= 1.0)];
            int slots = 16 + (int)(Next() * 5), open = (int)(Next() * slots);
            double rr = 0.55 * r, a0 = Next() * 2 * Math.PI;
            for (int k = 0; k < slots; k++)
            {
                if (k == open || k == (open + 1) % slots)
                {
                    continue;
                }

                double a = a0 + (k + (Next() - 0.5) * 0.4) * 2 * Math.PI / slots, rk = rr + (Next() - 0.5) * 3;
                PropModel m = big.Length > 0 ? big[(int)(Next() * big.Length)] : null;
                Try("lair_rock", _q.X + rk * DetMath.Sin(a), _q.Z + rk * DetMath.Cos(a), Next() * 2 * Math.PI, m, scale: 2 + Next(), gap: 0.1);
            }

            Try("lair_loot", _q.X, _q.Z, Next() * 2 * Math.PI);
            Strew("lair_loot", 0.1 * r, 0.35 * r, 3, 0.3);
            Strew("lair_mine", 0.2 * r, 0.45 * r, 3, 0.5);
            Strew("lair_debris", 0.15 * r, 0.45 * r, 2, 0.5);
            Strew("lair_tree", 0.75 * r, r - EdgeMargin, 3, 1);
        }

        private void CampLayout()
        {
            double r = _q.RadiusM;
            Try("campfire", _q.X, _q.Z, Next() * 2 * Math.PI);
            int tents = 3 + (int)(Next() * 2);
            double a0 = Next() * 2 * Math.PI;
            for (int k = 0; k < tents; k++)
            {
                double a = a0 + (k + (Next() - 0.5) * 0.3) * 2 * Math.PI / tents, rt = 0.55 * r;
                double x = _q.X + rt * DetMath.Sin(a), z = _q.Z + rt * DetMath.Cos(a);
                Try("building:tent", x, z, DetMath.Atan2(_q.X - x, _q.Z - z) + DoorYawOffset);
            }

            Strew("camp", 0.15 * r, 0.4 * r, 6, 0.4);
        }

        // ---- ruins ----------------------------------------------------------------------------------------------------------

        private void Ruin()
        {
            double r = _q.RadiusM, half = 0.42 * r, rot = Next() * Math.PI / 2;
            double c = DetMath.Cos(rot), s = DetMath.Sin(rot);
            (double X, double Z) W(double u, double v) => (_q.X + u * c + v * s, _q.Z - u * s + v * c);
            foreach ((double u, double v) in new[] { (-half, -half), (half, -half), (half, half), (-half, half) })
            {
                (double x, double z) = W(u, v);
                Try("ruin_pillar", x, z, rot);
            }

            PropModel wall = Model("ruin_wall");
            if (wall != null)
            {
                double step = 2 * wall.FootprintM + 0.6;
                for (int e = 0; e < 4; e++)
                {
                    for (double t = -half + step; t < half - step / 2; t += step)
                    {
                        if (Next() < 0.35)
                        {
                            continue; // collapsed
                        }

                        (double u, double v, double yaw) = e switch
                        {
                            0 => (t, -half, 0.0),
                            1 => (half, t, Math.PI / 2),
                            2 => (-t, half, Math.PI),
                            _ => (-half, -t, 3 * Math.PI / 2),
                        };
                        (double x, double z) = W(u, v);
                        Try("ruin_wall", x, z, yaw + rot, wall, gap: 0.3);
                    }
                }
            }

            Strew("ruin_floor", 0, 0.7 * half, 4, 0.2);
            Strew("ruin_debris", 0, 0.8 * half, 4, 0.3);
        }

        // ---- shared ---------------------------------------------------------------------------------------------------------

        /// <summary><paramref name="count"/> attempts of a role at random radii in [r0, r1].</summary>
        /// <summary>
        /// The market (catalogue 62 stalls, role <c>stall</c>): a ring at 70 % of the plaza radius, each stall's front (+z) facing
        /// the plaza centre (the well), 3–8 by the ring's length; a stall that does not fit is skipped.
        /// </summary>
        private void MarketStalls()
        {
            double radius = _plaza * 0.7;
            int count = Math.Clamp((int)(2 * Math.PI * radius / 7), 3, 8);
            double theta0 = Next() * 2 * Math.PI;
            for (int k = 0; k < count; k++)
            {
                double a = theta0 + (2 * Math.PI * k / count);
                double x = _q.X + radius * DetMath.Sin(a), z = _q.Z + radius * DetMath.Cos(a);
                Try("stall", x, z, DetMath.Atan2(_q.X - x, _q.Z - z) + DoorYawOffset, gap: 0.6);
            }
        }

        private void Strew(string role, double r0, double r1, int count, double gap)
        {
            for (int k = 0; k < count; k++)
            {
                double a = Next() * 2 * Math.PI, rr = r0 + (r1 - r0) * Math.Sqrt(Next());
                Try(role, _q.X + rr * DetMath.Sin(a), _q.Z + rr * DetMath.Cos(a), Next() * 2 * Math.PI, gap: gap);
            }
        }

        private string Weighted((string Role, double W)[] table)
        {
            double total = 0;
            foreach ((string _, double w) in table)
            {
                total += w;
            }

            double u = Next() * total;
            foreach ((string role, double w) in table)
            {
                u -= w;
                if (u < 0)
                {
                    return role;
                }
            }

            return table[^1].Role;
        }

        private PropModel Model(string role)
        {
            PropModel[] ms = role == "street" ? _streetKit : _props.DressingModels(role);
            return ms.Length == 0 ? null : ms[(int)(Next() * ms.Length)];
        }

        /// <summary>Places a role at (x, z) if it fits: inside the pad margin, clear of roads, overlapping nothing placed.</summary>
        private bool Try(string role, double x, double z, double yaw, PropModel m = null, double scale = 1, double gap = Gap)
        {
            m ??= Model(role);
            if (m == null)
            {
                return false;
            }

            if (scale > MaxScale)
            {
                throw new InvalidOperationException($"dressing scale {scale} exceeds MaxScale {MaxScale} (the road index reach assumes it)");
            }

            double fp = m.FootprintM * scale;
            // Written as !(a <= b): a NaN coordinate fails every test instead of passing them all.
            if (!(Math.Sqrt(Sq(x - _q.X) + Sq(z - _q.Z)) + fp <= _q.RadiusM - EdgeMargin))
            {
                return false;
            }

            // Cheapest first: overlaps (arithmetic), then roads (index), then the pad (post sampling).
            bool building = DressingRoles.IsBuilding(role);
            foreach (Item o in _items)
            {
                // A negative gap only between fence-line pieces (panels touch; their discs over-state them); never against others.
                double g = gap < 0 && !(FenceLine(role) && FenceLine(o.Role)) ? 0 : gap;
                double lim = Math.Max(0, fp + o.Fp + (o.IsBuilding && building ? Math.Max(g, Gap) : g));
                if (!(Sq(x - o.X) + Sq(z - o.Z) >= lim * lim))
                {
                    return false;
                }
            }

            if (_plan.Roads.Roads.Length > 0 && _plan.DressingRoadIndex.Nearest(x, z, out _, out _, out _, out double dist)
                && dist < _plan.Params.Road.WidthM / 2 + RoadGap + fp)
            {
                return false;
            }

            foreach (Street st in _streets)
            {
                if (!st.Main && !(st.Distance(x, z) >= st.Half + RoadGap + fp))
                {
                    return false; // lanes (the main streets are roads: checked through the index above)
                }
            }

            if (!OnDryPad(x, z, fp))
            {
                return false;
            }

            _items.Add(new Item(role, x, z, yaw, Variant(m), (float)scale, fp, building, m.MinX * scale, m.MinZ * scale, m.MaxX * scale, m.MaxZ * scale));
            return true;
        }

        /// <summary>The town's team colour when the model has it, else its neutral or first variant.</summary>
        private ushort Variant(PropModel m)
        {
            if (m.Variants.TryGetValue(_team, out ushort a) || m.Variants.TryGetValue("neutral", out a))
            {
                return a;
            }

            // One colour per POI for kits without team colours (a den's rocks match each other).
            return m.Variants.Count == 0 ? m.Fallback : m.Variants.Values.OrderBy(v => v).ElementAt((int)(_kitU * m.Variants.Count));
        }

        /// <summary>
        /// Every post under the footprint (its disk + one spacing) is at the pad height, and no post within a further
        /// <paramref name="bank"/> metres is wet: rivers and lakes carve AFTER the pad is flattened (a town is sited near water),
        /// so a pad is not flat everywhere, and houses flush on a bank read wrong (mmo-main look notes, 2026-11-07).
        /// </summary>
        private bool OnDryPad(double x, double z, double fp, double bank = BankSetback)
        {
            WorldGrid g = _plan.Grid;
            double s = g.SpacingM, flat = fp + s, reach = flat + bank;
            int i0 = (int)Math.Floor((x - reach - g.OriginM) / s), i1 = (int)Math.Ceiling((x + reach - g.OriginM) / s);
            int j0 = (int)Math.Floor((z - reach - g.OriginM) / s), j1 = (int)Math.Ceiling((z + reach - g.OriginM) / s);
            float pad = (float)_q.PadHeightM;
            for (int j = Math.Max(0, j0); j <= Math.Min(g.CellsPerSide, j1); j++)
            {
                for (int i = Math.Max(0, i0); i <= Math.Min(g.CellsPerSide, i1); i++)
                {
                    double px = g.PostCoord(i) - x, pz = g.PostCoord(j) - z, d2 = px * px + pz * pz;
                    if (d2 > reach * reach)
                    {
                        continue;
                    }

                    ChunkBaker.PostSample p = ChunkBaker.SamplePost(_plan, i, j);
                    if (p.InWater || (d2 <= flat * flat && Math.Abs(p.Ground - pad) > 1e-3f))
                    {
                        return false; // water within the bank setback, or ground off the pad under the footprint
                    }
                }
            }

            return true;
        }

        private static double Sq(double v) => v * v;
    }
}
