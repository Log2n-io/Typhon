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
    /// <summary>One placed item. <see cref="Fp"/> = footprint radius × scale (the overlap and clearance radius).</summary>
    internal readonly record struct Item(string Role, double X, double Z, double Yaw, ushort Asset, float Scale, double Fp, bool IsBuilding);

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

    private static readonly string[] Teams = ["blue", "green", "red", "yellow"];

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

    /// <summary>The POI's full layout (world coordinates), cached on the plan.</summary>
    internal static Item[] Layout(WorldPlan plan, Poi q)
        => plan.DressingCache.GetOrAdd(q.Id, static (_, a) => new Lazy<Item[]>(() => new Builder(a.plan, a.q).Build()), (plan, q)).Value;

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
        private ulong _h;

        public Builder(WorldPlan plan, Poi q)
        {
            _plan = plan;
            _q = q;
            _props = plan.Props;
            _h = Hash64.Of(plan.Keys.Scatter ^ 0xD5E55UL, (ulong)q.Id);
            _team = Teams[(int)(Next() * Teams.Length)];
            _kitU = Next();
        }

        private double Next()
        {
            _h = Hash64.Mix(_h + 0x9E3779B97F4A7C15UL);
            return Hash64.ToUnit(_h);
        }

        public Item[] Build()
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

            return [.. _items];
        }

        // ---- towns ----------------------------------------------------------------------------------------------------------

        private static readonly (string Role, double W)[] OuterRoles =
        [
            ("building:home", 7), ("building:workshop", 1), ("building:blacksmith", 0.6), ("building:stables", 0.6), ("building:tavern", 0.5),
            ("building:mill", 0.5), ("building:barracks", 0.25), ("building:church", 0.2),
        ];

        private static readonly string[] CivicRoles =
        [
            "building:townhall", "building:market", "building:tavern", "building:church", "building:blacksmith", "building:stables",
            "building:workshop",
        ];

        private void Town()
        {
            double r = _q.RadiusM, plaza = 0.16 * r;
            Try("building:well", _q.X, _q.Z, 0);
            GateTowers();

            // Ring 1: each civic building once, then homes to close the ring.
            double r1 = plaza + 9;
            int civic = 0;
            WalkRing(r1, () => civic < CivicRoles.Length ? CivicRoles[civic++] : "building:home", 0);

            // Outer rings: weighted trades and homes, some yards left empty.
            double ring = r1 + 16;
            while (ring < r - EdgeMargin - 4)
            {
                WalkRing(ring, () => Weighted(OuterRoles), 0.08);
                ring += 14;
            }

            PlazaClutter(plaza);

            StreetClutter();
        }

        /// <summary>Lots around one ring: each pick takes the arc its footprint needs; a lot that does not fit is skipped.</summary>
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
                PropModel m = Model(role);
                if (m == null)
                {
                    theta += 4 / radius;
                    continue;
                }

                double fp = m.FootprintM;
                // Jitter so a ring reads as a street front, not a compass: ±2.5 m radially, ±0.2 rad of facing.
                double a = theta + fp / radius, rr = radius + (Next() - 0.5) * 5;
                double x = _q.X + rr * DetMath.Sin(a), z = _q.Z + rr * DetMath.Cos(a);
                double facing = DetMath.Atan2(_q.X - x, _q.Z - z) + DoorYawOffset + (Next() - 0.5) * 0.4;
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

        /// <summary>Market life on the plaza: carts, crates and barrels around the well.</summary>
        private void PlazaClutter(double plaza)
        {
            Strew("street", 5, plaza + 4, 14, 0.6);
        }

        /// <summary>Barrels, crates and carts in front of doors: 0–2 per building, on the plaza side.</summary>
        private void StreetClutter()
        {
            Item[] buildings = [.. _items];
            foreach (Item b in buildings)
            {
                if (b.Role == "building:well")
                {
                    continue;
                }

                int count = (int)(Next() * 2.4);
                double dx = _q.X - b.X, dz = _q.Z - b.Z, len = Math.Max(1e-9, Math.Sqrt(dx * dx + dz * dz));
                dx /= len;
                dz /= len;
                for (int c = 0; c < count; c++)
                {
                    PropModel m = Model("street");
                    if (m == null)
                    {
                        return;
                    }

                    double along = (Next() - 0.5) * 1.4 * b.Fp, outward = b.Fp + m.FootprintM + 0.8 + Next() * 1.5;
                    double x = b.X + dx * outward - dz * along, z = b.Z + dz * outward + dx * along;
                    Try("street", x, z, Next() * 2 * Math.PI, m, gap: 0.4);
                }
            }
        }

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
            PropModel[] ms = _props.DressingModels(role);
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
                double lim = fp + o.Fp + (o.IsBuilding && building ? Math.Max(gap, Gap) : gap);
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

            if (!OnDryPad(x, z, fp))
            {
                return false;
            }

            _items.Add(new Item(role, x, z, yaw, Variant(m), (float)scale, fp, building));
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
        /// Every post under the footprint (its disk + one spacing) is dry and at the pad height: rivers and lakes carve AFTER
        /// the pad is flattened (a town is sited near water), so a pad is not flat everywhere.
        /// </summary>
        private bool OnDryPad(double x, double z, double fp)
        {
            WorldGrid g = _plan.Grid;
            double s = g.SpacingM, reach = fp + s;
            int i0 = (int)Math.Floor((x - reach - g.OriginM) / s), i1 = (int)Math.Ceiling((x + reach - g.OriginM) / s);
            int j0 = (int)Math.Floor((z - reach - g.OriginM) / s), j1 = (int)Math.Ceiling((z + reach - g.OriginM) / s);
            float pad = (float)_q.PadHeightM;
            for (int j = Math.Max(0, j0); j <= Math.Min(g.CellsPerSide, j1); j++)
            {
                for (int i = Math.Max(0, i0); i <= Math.Min(g.CellsPerSide, i1); i++)
                {
                    double px = g.PostCoord(i) - x, pz = g.PostCoord(j) - z;
                    if (px * px + pz * pz > reach * reach)
                    {
                        continue;
                    }

                    ChunkBaker.PostSample p = ChunkBaker.SamplePost(_plan, i, j);
                    if (p.InWater || Math.Abs(p.Ground - pad) > 1e-3f)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static double Sq(double v) => v * v;
    }
}
