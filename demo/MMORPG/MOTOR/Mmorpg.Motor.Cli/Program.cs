// motor — MOTOR M4 tools (doc/design/MOTOR/README.md §5–6):
//   motor soak-terra --bundle <dir> [--movers 2048] [--seconds 3600]
//   motor dungeons   --catalogue <dir> [--count 100] [--movers 20] [--seconds 600]
//   motor perf       --bundle <dir> --catalogue <dir>
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Mmorpg.Asset;
using Mmorpg.Dungn;
using Mmorpg.Dungn.Bundle;
using Mmorpg.Dungn.Params;
using Mmorpg.Dungn.Tiles;
using Mmorpg.Dungn.Walk;
using Mmorpg.Motor;
using Mmorpg.Motor.Cli;
using Mmorpg.Motor.Sources;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var opts = new Dictionary<string, string>();
for (int k = 1; k + 1 < args.Length; k += 2)
{
    opts[args[k]] = args[k + 1];
}
string Opt(string name, string def) => opts.GetValueOrDefault(name, def);
return args.Length == 0 ? Usage()
    : args[0] == "soak-terra" ? SoakTerra()
    : args[0] == "dungeons" ? Dungeons()
    : args[0] == "perf" ? Perf()
    : args[0] == "export-dungeon" ? ExportDungeon()
    : args[0] == "baseline" ? Baseline()
    : args[0] == "probe" ? Probe()
    : Usage();

static int Usage()
{
    Console.WriteLine("motor soak-terra --bundle <dir> [--movers 2048] [--seconds 3600]");
    Console.WriteLine("motor dungeons --catalogue <dir> [--count 100] [--movers 20] [--seconds 600]");
    Console.WriteLine("motor perf --bundle <dir> --catalogue <dir>");
    return 1;
}

int SoakTerra()
{
    var sw = Stopwatch.StartNew();
    MotorWorld world = Worlds.LoadTerra(Opt("--bundle", null), out int colliders);
    Console.WriteLine($"loaded 16 km world: {colliders} prop colliders, {sw.Elapsed.TotalSeconds:F1} s");
    int movers = int.Parse(Opt("--movers", "2048"));
    int steps = (int)(double.Parse(Opt("--seconds", "3600")) * 30);
    // Wanderers start on a jittered grid over the whole continent (avoiding the outer 1 km).
    var starts = new (double X, double Z)[movers];
    var rng = new Random(7);
    for (int m = 0; m < movers; m++)
    {
        starts[m] = (rng.NextDouble() * 14000 - 7000, rng.NextDouble() * 14000 - 7000);
    }
    Soak.Report rep = Soak.Run(world, starts, 300, steps, []);
    rep.Print($"terra soak: {movers} movers × {steps} steps ({steps / 30.0 / 60:F0} min sim), wall {sw.Elapsed.TotalSeconds:F0} s");
    return rep.UnderTerrain == 0 && rep.Inside == 0 ? 0 : 2;
}

int Dungeons()
{
    string catalogue = Opt("--catalogue", null);
    int count = int.Parse(Opt("--count", "100"));
    int movers = int.Parse(Opt("--movers", "20"));
    int steps = (int)(double.Parse(Opt("--seconds", "600")) * 30);
    var tiles = CatalogueTileSource.LoadAsync(new DirectoryAssetSource(catalogue)).GetAwaiter().GetResult();
    AssetCatalogue cat = AssetCatalogue.LoadAsync(new DirectoryAssetSource(catalogue)).GetAwaiter().GetResult();
    var resolver = new TileResolver(cat);
    string[] presets = ["small", "medium", "large"];
    var results = new ConcurrentBag<(int Seed, string Preset, CrossCheck.Result Check, Soak.Report Soak)>();
    var sw = Stopwatch.StartNew();
    Parallel.For(0, count, k =>
    {
        ulong seed = (ulong)(5000 + k);
        string preset = presets[k % 3];
        GenerationResult g = DungeonGenerator.Generate(seed, new DungeonParams { Preset = preset, Tiles = "kit" }, tiles);
        DungeonManifest m = g.Manifest;
        var sources = new List<string>();
        List<PlacedCollider> cols = DungnSource.Colliders(m, g.TilesBin, resolver.Get, 0, out int unmatched, sources);
        if (unmatched > 0) { Console.WriteLine($"seed {seed}: {unmatched} door colliders match no door record"); }
        MotorWorld w = Worlds.Collider(cols);
        WalkGrid walk = WalkCodec.Decode(g.WalkBin);
        CrossCheck.Result check = CrossCheck.Run(w, m, walk, sources);
        // Wanderers start on random walkable cells.
        var cells = check.ReachedSpots; // body-free spots (DUNGN walkable centres can sit within body radius of a wall)
        var r = new Random((int)seed);
        var starts = new (double, double)[movers];
        for (int i = 0; i < movers; i++)
        {
            starts[i] = cells[r.Next(cells.Count)];
        }
        Soak.Report soak = Soak.Run(w, starts, double.Parse(Environment.GetEnvironmentVariable("MOTOR_RADIUS") ?? "20"), steps, Enumerable.Repeat(uint.MaxValue, 64).ToArray(), quiet: true, startY: check.StartYs(starts));
        results.Add(((int)seed, preset, check, soak));
    });
    var all = results.OrderBy(t => t.Seed).ToList();
    long walkable = all.Sum(t => (long)t.Check.Walkable);
    long reached = all.Sum(t => (long)t.Check.Reached);
    long clearance = all.Sum(t => (long)t.Check.MissedClearance);
    long missedReal = all.Sum(t => (long)t.Check.MissedReal);
    long extra = all.Sum(t => (long)t.Check.ExtraReal);
    Console.WriteLine($"{count} dungeons in {sw.Elapsed.TotalSeconds:F0} s (generation + cross-check + soak, parallel)");
    Console.WriteLine($"cross-check: DUNGN walkable {walkable}, MOTOR reached {reached}; walkable not reached: {clearance} within body radius of a wall "
        + $"(expected: DUNGN tests the cell, MOTOR the body centre), {missedReal} other; reached but not walkable: {extra}");
    var extraBy = new Dictionary<string, int>();
    foreach (var t in all)
    {
        foreach (var kv in t.Check.ExtraBy)
        {
            extraBy[kv.Key] = extraBy.GetValueOrDefault(kv.Key) + kv.Value;
        }
    }
    Console.WriteLine($"  reached but not walkable, by DUNGN cell: {string.Join(", ", extraBy.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value}"))}");
    Console.WriteLine($"  dungeons with any 'other' miss: {all.Count(t => t.Check.MissedReal > 0)} / {count}");
    var missedBy = new Dictionary<string, int>();
    var missedAsset = new Dictionary<string, int>();
    foreach (var t in all)
    {
        foreach (var kv in t.Check.MissedBy)
        {
            missedBy[kv.Key] = missedBy.GetValueOrDefault(kv.Key) + kv.Value;
        }
        foreach (var kv in t.Check.MissedAsset)
        {
            missedAsset[kv.Key] = missedAsset.GetValueOrDefault(kv.Key) + kv.Value;
        }
    }
    Console.WriteLine("  other misses by cause:");
    foreach (var kv in missedBy.OrderByDescending(kv => kv.Value).Take(12))
    {
        Console.WriteLine($"    {kv.Value,7}  {kv.Key}");
    }
    var islandBy = new Dictionary<string, int>();
    foreach (var t in all)
    {
        foreach (var kv in t.Check.IslandBy)
        {
            islandBy[kv.Key] = islandBy.GetValueOrDefault(kv.Key) + kv.Value;
        }
    }
    Console.WriteLine("  islands by kind (cells):");
    foreach (var kv in islandBy.OrderByDescending(kv => kv.Value))
    {
        Console.WriteLine($"    {kv.Value,7}  {kv.Key}");
    }
    var islandBlock = new Dictionary<string, int>();
    foreach (var t in all)
    {
        foreach (var kv in t.Check.IslandBlock)
        {
            islandBlock[kv.Key] = islandBlock.GetValueOrDefault(kv.Key) + kv.Value;
        }
    }
    Console.WriteLine($"  island cells a clearance-eroded grid flood reaches from the main region (MOTOR-side suspects): {all.Sum(t => t.Check.IslandsGridReachable)}");
    foreach (string e in all.SelectMany(t => t.Check.Suspects.Select(x => $"seed {t.Seed}: {x}")).Take(14))
    {
        Console.WriteLine($"    SUSPECT {e}");
    }
    Console.WriteLine("  closed islands by what fills the gap to the main region (cells):");
    foreach (var kv in islandBlock.OrderByDescending(kv => kv.Value).Take(14))
    {
        Console.WriteLine($"    {kv.Value,7}  {kv.Key}");
    }
    foreach (string e in all.SelectMany(t => t.Check.IslandExamples.Select(x => $"seed {t.Seed}: {x}")).Take(12))
    {
        Console.WriteLine($"      {e}");
    }
    Console.WriteLine("  frontier blockers by asset:");
    foreach (var kv in missedAsset.OrderByDescending(kv => kv.Value).Take(15))
    {
        Console.WriteLine($"    {kv.Value,7}  {kv.Key}");
    }
    foreach (var t in all.Where(t => t.Check.MissedReal > 0 || t.Check.ExtraReal > 0).Take(8))
    {
        Console.WriteLine($"  seed {t.Seed} {t.Preset}: missed {t.Check.MissedReal}, extra {t.Check.ExtraReal}; e.g. {string.Join("; ", t.Check.Examples.Take(4))}");
    }
    if (opts.TryGetValue("--csv", out string csv))
    {
        var lines = new List<string> { "seed,preset,level,walkX,walkZ,worldX,worldZ,class,pieces" };
        foreach (var t in all)
        {
            lines.AddRange(t.Check.Rows.Select(r => $"{t.Seed},{t.Preset},{r}"));
        }
        File.WriteAllLines(csv, lines);
        Console.WriteLine($"  {lines.Count - 1} disagreement rows -> {csv}");
    }
    var soakAll = Soak.Report.Merge(all.Select(t => t.Soak));
    soakAll.Print($"dungeon soak: {count} dungeons × {movers} movers × {steps} steps");
    return 0;
}

int Perf()
{
    MotorWorld terra = Worlds.LoadTerra(Opt("--bundle", null), out _);
    var tiles = CatalogueTileSource.LoadAsync(new DirectoryAssetSource(Opt("--catalogue", null))).GetAwaiter().GetResult();
    AssetCatalogue cat = AssetCatalogue.LoadAsync(new DirectoryAssetSource(Opt("--catalogue", null))).GetAwaiter().GetResult();
    GenerationResult g = DungeonGenerator.Generate(5002, new DungeonParams { Preset = "large", Tiles = "kit" }, tiles);
    MotorWorld dungeon = Worlds.Collider(DungnSource.Colliders(g.Manifest, g.TilesBin, new TileResolver(cat).Get, 1));
    CrossCheck.Result check = CrossCheck.Run(dungeon, g.Manifest, WalkCodec.Decode(g.WalkBin));
    Console.WriteLine("series: movers, open terrain ns/step (p50, p99), dungeon ns/step (p50, p99), bytes allocated per step");
    foreach (int n in new[] { 512 })
    {
        var rng = new Random(n);
        var t = new (double, double)[n];
        for (int i = 0; i < n; i++)
        {
            t[i] = (rng.NextDouble() * 4000 - 2000, rng.NextDouble() * 4000 - 2000);
        }
        var d = new (double, double)[n];
        for (int i = 0; i < n; i++)
        {
            d[i] = check.ReachedSpots[rng.Next(check.ReachedSpots.Count)];
        }
        (double tp50, double tp99, double talloc) = Bench.Run(terra, t, null);
        (double dp50, double dp99, double dalloc) = Bench.Run(dungeon, d, check.StartYs(d));
        Console.WriteLine($"{n,6}  terrain {tp50,7:F0} {tp99,7:F0}   dungeon {dp50,7:F0} {dp99,7:F0}   alloc {talloc:F2} / {dalloc:F2}");
    }
    return 0;
}

// motor export-dungeon --catalogue <dir> --seed <n> --out <file.json>: placed colliders + entrance, for the lab page.
int ExportDungeon()
{
    var tiles = CatalogueTileSource.LoadAsync(new DirectoryAssetSource(Opt("--catalogue", null))).GetAwaiter().GetResult();
    AssetCatalogue cat = AssetCatalogue.LoadAsync(new DirectoryAssetSource(Opt("--catalogue", null))).GetAwaiter().GetResult();
    GenerationResult g = DungeonGenerator.Generate(ulong.Parse(Opt("--seed", "5002")), new DungeonParams { Preset = Opt("--preset", "large"), Tiles = "kit" }, tiles);
    List<PlacedCollider> cols = DungnSource.Colliders(g.Manifest, g.TilesBin, new TileResolver(cat).Get, 1);
    MarkerInfo e = g.Manifest.Markers.First(m => m.Type == "entrance");
    var json = new
    {
        entrance = e.Position,
        colliders = cols.Select(c => new { shape = (int)c.Shape, role = (int)c.Role, doorId = (int)c.DoorId, cx = c.Cx, cz = c.Cz, y0 = c.Y0, y1 = c.Y1, hx = c.Hx, hz = c.Hz, ax = c.Ax, az = c.Az, radius = c.Radius, fx = c.Fx, fy = c.Fy, fz = c.Fz, tx = c.Tx, ty = c.Ty, tz = c.Tz, halfWidth = c.HalfWidth }),
    };
    File.WriteAllText(Opt("--out", "dungeon.json"), JsonSerializer.Serialize(json));
    Console.WriteLine($"{cols.Count} colliders → {Opt("--out", "dungeon.json")}");
    return 0;
}

// motor baseline: the wanderers on flat open ground (no colliders, no slopes): the stuck rate that is walker randomness, not geometry.
int Baseline()
{
    var w = new MotorWorld(-2048, -2048, 4, 64, 16, 16);
    var flat = new TerrainChunkView(new float[65 * 65], new byte[512], new byte[512], null, null);
    for (int cz = 0; cz < 16; cz++)
    {
        for (int cx = 0; cx < 16; cx++)
        {
            w.AddTerrainChunk(cx, cz, flat);
        }
    }
    var rng = new Random(3);
    var starts = new (double, double)[512];
    for (int i = 0; i < starts.Length; i++)
    {
        starts[i] = (rng.NextDouble() * 3000 - 1500, rng.NextDouble() * 3000 - 1500);
    }
    Soak.Run(w, starts, double.Parse(Opt("--radius", "100000")), 18000, []).Print("baseline: 512 wanderers x 10 min on flat open ground");
    return 0;
}

// motor probe --catalogue <dir> --seed <n> --preset <p> --x --z --level [--tox --toz]: body at a point (overlaps, exact boxes), then a walk.
int Probe()
{
    var src = new DirectoryAssetSource(Opt("--catalogue", null));
    var tiles = CatalogueTileSource.LoadAsync(src).GetAwaiter().GetResult();
    AssetCatalogue cat = AssetCatalogue.LoadAsync(src).GetAwaiter().GetResult();
    GenerationResult g = DungeonGenerator.Generate(ulong.Parse(Opt("--seed", "5077")), new DungeonParams { Preset = Opt("--preset", "large"), Tiles = "kit" }, tiles);
    var sources = new List<string>();
    List<PlacedCollider> cols = DungnSource.Colliders(g.Manifest, g.TilesBin, new TileResolver(cat).Get, 0, out _, sources);
    MotorWorld w = Worlds.Collider(cols);
    double x = double.Parse(Opt("--x", "0")), z = double.Parse(Opt("--z", "0"));
    double fy = g.Manifest.Frame.Origin[1] - g.Manifest.Frame.LevelM * int.Parse(Opt("--level", "0"));
    MotorParams p = MotorParams.Default;
    uint[] all = Enumerable.Repeat(uint.MaxValue, 64).ToArray();
    Console.WriteLine($"origin ({g.Manifest.Frame.Origin[0]},{g.Manifest.Frame.Origin[1]},{g.Manifest.Frame.Origin[2]}), floor y {fy}");
    int[] buf = new int[Motor.MaxCandidates];
    int n = w.Gather(x - 2, z - 2, x + 2, z + 2, buf);
    var seen = new HashSet<int>();
    for (int k = 0; k < n; k++)
    {
        if (!seen.Add(buf[k])) { continue; }
        ref readonly PlacedCollider c = ref w.Collider(buf[k]);
        if (!Contact.Solid(in c, all) || !(c.Y1 > fy + p.StepUp && c.Y0 < fy + p.Height - Contact.HeadTolerance)) { continue; }
        bool hit = Contact.Penetration(in c, x, z, p.Radius, out _, out _, out double depth);
        double ex = Math.Abs(c.Ax) * c.Hx + Math.Abs(c.Az) * c.Hz, ez = Math.Abs(c.Az) * c.Hx + Math.Abs(c.Ax) * c.Hz;
        double dist = c.Shape == ColliderShape.Cylinder ? Math.Sqrt((x - c.Cx) * (x - c.Cx) + (z - c.Cz) * (z - c.Cz)) - c.Radius : Math.Max(Math.Abs(x - c.Cx) - ex, Math.Abs(z - c.Cz) - ez);
        if (dist < 1.0)
        {
            Console.WriteLine($"  {(hit ? "OVERLAP" : "near   ")} {c.Role} {c.Shape} x {c.Cx - ex:F3}..{c.Cx + ex:F3} z {c.Cz - ez:F3}..{c.Cz + ez:F3} y {c.Y0 - fy:F2}..{c.Y1 - fy:F2} gap {dist:F3}{(hit ? $" depth {depth:F3}" : "")}  {sources[buf[k]]}");
        }
    }
    if (opts.ContainsKey("--tox"))
    {
        double tx = double.Parse(Opt("--tox", "0")), tz = double.Parse(Opt("--toz", "0"));
        foreach (var (sx, sz, ex2, ez2) in new[] { (x, z, tx, tz), (tx, tz, x, z) })
        {
            var s = new MoverState { X = (float)sx, Y = (float)(fy + 0.3), Z = (float)sz, Fz = -1, Mode = MoveMode.Air };
            for (int k = 0; k < 20; k++) { Motor.Step(w, in p, ref s, default, all); }
            StepFlags f = 0;
            for (int k = 0; k < 150; k++)
            {
                var input = new MoveInput { Forward = 1, Fx = (float)(ex2 - s.X), Fz = (float)(ez2 - s.Z) };
                f |= Motor.Step(w, in p, ref s, in input, all).Flags;
                if ((ex2 - s.X) * (ex2 - s.X) + (ez2 - s.Z) * (ez2 - s.Z) < 0.04) { break; }
            }
            Console.WriteLine($"  walk ({sx:F2},{sz:F2}) -> ({ex2:F2},{ez2:F2}): ends ({s.X:F2},{s.Y - fy:F2},{s.Z:F2}) {s.Mode}, flags seen {f}");
        }
    }
    return 0;
}

namespace Mmorpg.Motor.Cli
{
    /// <summary>ASSET descriptor → <see cref="TileColliders"/> (colliders + tile anchor offset), cached.</summary>
    internal sealed class TileResolver(AssetCatalogue cat)
    {
        private readonly ConcurrentDictionary<string, TileColliders> _cache = new();

        public TileColliders Get(string id) => _cache.GetOrAdd(id, i =>
        {
            AssetDescriptor d = cat.DescriptorAsync(i).GetAwaiter().GetResult();
            IReadOnlyList<double> off = d.Tile?.AnchorOffsetM ?? [];
            return new TileColliders(AssetSource.ToLocal(d.Colliders), off.Count > 0 ? off[0] : 0, off.Count > 1 ? off[1] : 0, off.Count > 2 ? off[2] : 0);
        });
    }

    internal static class Worlds
    {
        /// <summary>
        /// The 16 km TERRA bundle. Its props are TERRA placeholders (the CLI bakes without a catalogue): each becomes an obstacle box of
        /// its footprint and height; props under 0.5 m are walk-through.
        /// </summary>
        public static MotorWorld LoadTerra(string dir, out int colliders) => TerraSource.LoadBundle(dir, a =>
        {
            double fp = a.GetProperty("footprint").GetDouble();
            double h = a.GetProperty("height").GetDouble();
            if (h < 0.5 || fp <= 0)
            {
                return null;
            }
            return [new LocalCollider { Shape = ColliderShape.Obb, Role = ColliderRole.Obstacle, Cy = h / 2, Hx = fp / 2, Hy = h / 2, Hz = fp / 2, Ax = 1 }];
        }, out colliders);

        /// <summary>A collider-only realm sized to the colliders (+ 32 m), in 256 m chunks.</summary>
        public static MotorWorld Collider(List<PlacedCollider> cols)
        {
            double x0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, z1 = double.MinValue;
            foreach (PlacedCollider c in cols)
            {
                double cx = c.Shape == ColliderShape.Ramp ? c.Fx : c.Cx;
                double cz = c.Shape == ColliderShape.Ramp ? c.Fz : c.Cz;
                x0 = Math.Min(x0, cx);
                z0 = Math.Min(z0, cz);
                x1 = Math.Max(x1, cx);
                z1 = Math.Max(z1, cz);
            }
            double ox = Math.Floor(x0 - 32);
            double oz = Math.Floor(z0 - 32);
            int nx = (int)Math.Ceiling((x1 + 32 - ox) / 256);
            int nz = (int)Math.Ceiling((z1 + 32 - oz) / 256);
            var w = new MotorWorld(ox, oz, 4, 64, Math.Max(1, nx), Math.Max(1, nz), false);
            w.AddColliders(cols.ToArray());
            return w;
        }
    }

    /// <summary>A wanderer (the golden walker's rules, per mover): new intent every period, steers home beyond a radius, rare jumps.</summary>
    internal sealed class Wanderer(uint seed, double cx, double cz, double radius, int period)
    {
        private static readonly sbyte[] ForwardTable = [-1, 0, 1, 1, 1];
        private static readonly sbyte[] StrafeTable = [-1, 0, 0, 1];
        private uint _rng = seed == 0 ? 1 : seed;
        private sbyte _forward = 1;
        private sbyte _strafe;
        private bool _walk;
        private float _fx;
        private float _fz = -1;

        public bool Forward => _forward == 1;

        public MoveInput Next(int step, in MoverState s)
        {
            if (step % period == 1)
            {
                _forward = ForwardTable[Rand() % 5];
                _strafe = StrafeTable[Rand() % 4];
                _walk = Rand() % 8 == 0;
                _fx = (float)(Rand() / 4294967296.0 * 2 - 1);
                _fz = (float)(Rand() / 4294967296.0 * 2 - 1);
            }
            double dx = cx - s.X;
            double dz = cz - s.Z;
            if (dx * dx + dz * dz > radius * radius)
            {
                _fx = (float)dx;
                _fz = (float)dz;
                _forward = 1;
                _strafe = 0;
            }
            return new MoveInput
            {
                Forward = _forward,
                Strafe = _strafe,
                Buttons = (_walk ? MoveButtons.Walk : 0) | (Rand() % 64 == 0 ? MoveButtons.Jump : 0),
                Fx = _fx,
                Fz = _fz,
            };
        }

        private uint Rand()
        {
            uint x = _rng;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            return _rng = x;
        }
    }

    internal static class Soak
    {
        public sealed class Report
        {
            public long Steps;
            public long UnderTerrain;
            public long Inside;
            public double WorstUnder;
            public double WorstInside;
            public long Fell;
            public long StuckWindows;
            public long StuckFree;
            public long Windows;
            public ConcurrentDictionary<(int, int), int> StuckAt = new();

            public static Report Merge(IEnumerable<Report> rs)
            {
                var o = new Report();
                foreach (Report r in rs)
                {
                    o.Steps += r.Steps;
                    o.UnderTerrain += r.UnderTerrain;
                    o.Inside += r.Inside;
                    o.WorstUnder = Math.Max(o.WorstUnder, r.WorstUnder);
                    o.WorstInside = Math.Max(o.WorstInside, r.WorstInside);
                    o.Fell += r.Fell;
                    o.StuckWindows += r.StuckWindows;
                    o.StuckFree += r.StuckFree;
                    o.Windows += r.Windows;
                    foreach (var kv in r.StuckAt)
                    {
                        o.StuckAt.AddOrUpdate(kv.Key, kv.Value, (_, v) => v + kv.Value);
                    }
                }
                return o;
            }

            public void Print(string title)
            {
                Console.WriteLine(title);
                Console.WriteLine($"  steps {Steps:N0}; feet > 1 mm under terrain: {UnderTerrain} (worst {WorstUnder * 1000:F3} mm); inside a blocking solid > 1 mm: "
                    + $"{Inside} (worst {WorstInside * 1000:F3} mm); fell {Fell}");
                Console.WriteLine($"  stuck: {StuckWindows} of {Windows} 10 s windows ({StuckFree} with contacts in < half the steps: not pressing a wall or slope) ({100.0 * StuckWindows / Math.Max(1, Windows):F2} %) at {StuckAt.Count} distinct 4 m spots; "
                    + $"top: {string.Join(", ", StuckAt.OrderByDescending(kv => kv.Value).Take(8).Select(kv => $"({kv.Key.Item1 * 4},{kv.Key.Item2 * 4})×{kv.Value}"))}");
            }
        }

        private static bool Overlaps(MotorWorld w, double x, double z, int[] buf, in MotorParams p)
        {
            if (!w.GroundAt(x, z, out double h, out _, out _, out _))
            {
                return false;
            }
            int n = w.Gather(x - 1, z - 1, x + 1, z + 1, buf);
            for (int k = 0; k < n; k++)
            {
                ref readonly PlacedCollider c = ref w.Collider(buf[k]);
                if (Contact.Solid(in c, []) && c.Y1 > h + p.StepUp && c.Y0 < h + 3 && Contact.Penetration(in c, x, z, p.Radius + 0.1, out _, out _, out _))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Wanderers in parallel (one per task), checking every step: feet vs terrain, body vs blocking solids, stuck windows.</summary>
        public static Report Run(MotorWorld w, (double X, double Z)[] starts, double radius, int steps, uint[] doors, bool quiet = false, float[] startY = null)
        {
            var reports = new ConcurrentBag<Report>();
            MotorParams p = MotorParams.Default;
            Parallel.For(0, starts.Length, new ParallelOptions { MaxDegreeOfParallelism = quiet ? 1 : -1 }, m =>
            {
                var rep = new Report();
                if (startY == null)
                {
                    // A spawn is a free spot: shift it until the body overlaps no solid (the placeholder towns pack 6 m boxes edge to edge).
                    int[] probe = new int[Motor.MaxCandidates];
                    for (int tries = 0; tries < 64 && Overlaps(w, starts[m].X, starts[m].Z, probe, p); tries++)
                    {
                        starts[m] = (starts[m].X + 7, starts[m].Z + 3);
                    }
                }
                var wd = new Wanderer((uint)(m * 2654435761u + 1), starts[m].X, starts[m].Z, radius, 31 + m % 29);
                float y0 = startY != null ? startY[m] : (w.GroundAt(starts[m].X, starts[m].Z, out double h, out _, out _, out _) ? (float)(h + 1) : 50);
                var start = new MoverState { X = (float)starts[m].X, Y = y0, Z = (float)starts[m].Z, Fz = -1, Mode = MoveMode.Air };
                MoverState s = start;
                int[] buf = new int[Motor.MaxCandidates];
                double wx = s.X, wz = s.Z;
                int fwd = 0;
                MoverState lastG = s, firstAir = s;
                bool wasAir = false, high = false;
                int contact = 0;
                for (int step = 1; step <= steps; step++)
                {
                    MoveInput input = wd.Next(step, in s);
                    fwd += input.Forward != 0 || input.Strafe != 0 ? 1 : 0;
                    MoverState prev = s;
                    StepResult r = Motor.Step(w, in p, ref s, in input, doors);
                    contact += (r.Flags & (StepFlags.HitWall | StepFlags.SteepSlide | StepFlags.Blocked)) != 0 ? 1 : 0;
                    if (s.Mode == MoveMode.Ground) { lastG = s; wasAir = false; } else if (!wasAir) { firstAir = s; wasAir = true; }
                    if (!high && s.Y > 3.5 && prev.Y <= 3.5 && Environment.GetEnvironmentVariable("MOTOR_DBG") == "1") { high = true; Console.WriteLine($"DBG high m{m} step {step} {prev.X:F2},{prev.Y:F2},{prev.Z:F2} {prev.Mode} -> {s.X:F2},{s.Y:F2},{s.Z:F2} {s.Mode} {r.Flags}"); }
                    rep.Steps++;
                    if (w.GroundAt(s.X, s.Z, out double gh, out _, out _, out _) && !(s.Mode == MoveMode.Air && s.Y < gh - p.StepUp) && gh - s.Y > 0.001)
                    {
                        rep.UnderTerrain++; if (rep.UnderTerrain <= 3 && Environment.GetEnvironmentVariable("MOTOR_DBG") == "1") Console.WriteLine($"DBG under m{m} step {step} pos {s.X},{s.Y},{s.Z} h {gh} mode {s.Mode} flags {r.Flags} v {s.Vx},{s.Vy},{s.Vz}");
                        rep.WorstUnder = Math.Max(rep.WorstUnder, gh - s.Y);
                    }
                    int n = w.Gather(s.X - 1, s.Z - 1, s.X + 1, s.Z + 1, buf);
                    for (int k = 0; k < n; k++)
                    {
                        ref readonly PlacedCollider c = ref w.Collider(buf[k]);
                        if (Contact.Solid(in c, doors) && c.Y1 > s.Y + p.StepUp + 0.001 && c.Y0 < s.Y + p.Height - Contact.HeadTolerance - 0.001
                            && Contact.Penetration(in c, s.X, s.Z, p.Radius, out _, out _, out double depth) && depth > 0.001)
                        {
                            rep.Inside++; if (rep.Inside <= 3 && Environment.GetEnvironmentVariable("MOTOR_DBG") == "1") { Console.WriteLine($"DBG inside m{m} step {step} pos {s.X},{s.Y},{s.Z} mode {s.Mode} flags {r.Flags} col {c.Role} c {c.Cx},{c.Cz} h {c.Hx},{c.Hz} y {c.Y0}..{c.Y1} depth {depth}"); Dbg.Probe(w, p, prev, input, doors, s); }
                            rep.WorstInside = Math.Max(rep.WorstInside, depth);
                            break;
                        }
                    }
                    if ((s.Flags & MoverFlags.Fell) != 0)
                    {
                        rep.Fell++;
                        if (Environment.GetEnvironmentVariable("MOTOR_DBG") == "1") Console.WriteLine($"DBG fell m{m} last ground {lastG.X:F2},{lastG.Y:F2},{lastG.Z:F2} then air at {firstAir.X:F2},{firstAir.Y:F2},{firstAir.Z:F2} v {firstAir.Vx:F2},{firstAir.Vy:F2},{firstAir.Vz:F2}");
                        s = start;
                    }
                    if (step % 300 == 0)
                    {
                        rep.Windows++;
                        double dd = (s.X - wx) * (s.X - wx) + (s.Z - wz) * (s.Z - wz);
                        if (dd < 1 && fwd > 240)
                        {
                            rep.StuckWindows++;
                            if (contact < 150) { rep.StuckFree++; }
                            rep.StuckAt.AddOrUpdate(((int)Math.Floor(s.X / 4), (int)Math.Floor(s.Z / 4)), 1, (_, v) => v + 1);
                        }
                        wx = s.X;
                        wz = s.Z;
                        fwd = 0;
                        contact = 0;
                    }
                }
                reports.Add(rep);
            });
            return Report.Merge(reports);
        }
    }

    /// <summary>
    /// DUNGN walk flood vs MOTOR reach (brief M4): a breadth-first walk of 0.5 m walk cells driven by the real controller (from each
    /// reached cell centre, run toward each neighbour centre; arrival within 0.1 m marks the cell the body ended in). Every door is
    /// open. Disagreements are split: walkable cells whose centre is within body radius of a blocker (DUNGN tests the cell, MOTOR the
    /// body centre: expected) and the rest.
    /// </summary>
    internal static class CrossCheck
    {
        public sealed class Result
        {
            public int Walkable;
            public int Reached;
            public int MissedClearance;
            public int MissedReal;
            public int ExtraReal;
            public List<string> Examples = [];
            public Dictionary<string, int> ExtraBy = [];
            public Dictionary<string, int> MissedBy = [];
            public Dictionary<string, int> MissedAsset = [];
            public Dictionary<string, int> IslandBy = [];
            public List<string> IslandExamples = [];
            public Dictionary<string, int> IslandBlock = [];
            public int IslandsGridReachable;
            public List<string> Suspects = [];
            public List<string> Rows = [];
            public List<(double, double)> WalkableCentres = [];
            public List<(double, double)> ReachedSpots = [];
            public Dictionary<(double, double), float> FloorAt = [];

            public float[] StartYs((double, double)[] starts) => starts.Select(s => FloorAt.TryGetValue(s, out float y) ? y + 0.5f : 1f).ToArray();
        }

        private const double Cell = 0.5;

        public static Result Run(MotorWorld w, DungeonManifest m, WalkGrid walk, List<string> sources = null)
        {
            var res = new Result();
            double ox = m.Frame.Origin[0], oy = m.Frame.Origin[1], oz = m.Frame.Origin[2];
            uint[] doors = Enumerable.Repeat(uint.MaxValue, 64).ToArray();
            MotorParams p = MotorParams.Default;
            var walkable = new HashSet<(int L, int X, int Z)>();
            var floorY = new Dictionary<(int L, int X, int Z), double>();
            var flagsAt = new Dictionary<(int L, int X, int Z), WalkFlags>();
            foreach (WalkLevel lv in walk.Levels)
            {
                for (int z = 0; z < lv.Depth; z++)
                {
                    for (int x = 0; x < lv.Width; x++)
                    {
                        int k = z * lv.Width + x;
                        var key = (lv.Level, lv.I0 + x, lv.J0 + z);
                        double fy = oy - m.Frame.LevelM * lv.Level + lv.HeightMm[k] / 1000.0;
                        floorY[key] = fy;
                        flagsAt[key] = lv.Flags[k];
                        if ((lv.Flags[k] & WalkFlags.Walkable) != 0)
                        {
                            walkable.Add(key);
                            (double, double) c = (ox + (key.Item2 + 0.5) * Cell, oz + (key.Item3 + 0.5) * Cell);
                            res.WalkableCentres.Add(c);
                            res.FloorAt[c] = (float)fy;
                        }
                    }
                }
            }
            res.Walkable = walkable.Count;
            MarkerInfo entrance = m.Markers.First(mk => mk.Type == "entrance");
            var start = new MoverState
            {
                X = (float)entrance.Position[0], Y = (float)(entrance.Position[1] + 0.5), Z = (float)entrance.Position[2], Fz = -1, Mode = MoveMode.Air,
            };
            for (int k = 0; k < 30; k++)
            {
                Motor.Step(w, in p, ref start, default, doors);
            }
            int[] dx = [1, -1, 0, 0];
            int[] dz = [0, 0, 1, -1];
            (int, int, int)? Key(in MoverState s)
            {
                int gx = (int)Math.Floor((s.X - ox) / Cell);
                int gz = (int)Math.Floor((s.Z - oz) / Cell);
                (int, int, int)? best = null;
                double bd = double.MaxValue;
                foreach (WalkLevel lv in walk.Levels)
                {
                    // Walkable cells win (a stair ramp lies under the upper level's non-walkable hole cells; nearest-floor alone filed the ramp
                    // under the upper level and the BFS never went down).
                    double bias = walkable.Contains((lv.Level, gx, gz)) ? 0 : 0.6;
                    if (floorY.TryGetValue((lv.Level, gx, gz), out double fy) && Math.Abs(fy - s.Y) < 0.6 && Math.Abs(fy - s.Y) + bias < bd)
                    {
                        bd = Math.Abs(fy - s.Y) + bias;
                        best = (lv.Level, gx, gz);
                    }
                }
                return best ?? (99, gx, gz);
            }
            // Controller-driven BFS from one body state (cap = node limit).
            Dictionary<(int, int, int), MoverState> Bfs(MoverState origin, int cap)
            {
                var seen = new Dictionary<(int, int, int), MoverState>();
                var queue = new Queue<MoverState>();
                void Visit(MoverState s)
                {
                    if (seen.Count < cap && seen.TryAdd(Key(in s).Value, s))
                    {
                        queue.Enqueue(s);
                    }
                }
                Visit(origin);
                while (queue.Count > 0)
                {
                    MoverState from = queue.Dequeue();
                    if (from.Mode != MoveMode.Ground)
                    {
                        continue;
                    }
                    double cx = ox + (Math.Floor((from.X - ox) / Cell) + 0.5) * Cell;
                    double cz = oz + (Math.Floor((from.Z - oz) / Cell) + 0.5) * Cell;
                    // Moves toward the 4 neighbour centres, and 4 more of one cell from the body's actual position: a gap off the
                    // cell grid (1.06 m between a table face at 45.5 and a trunk at 46.56: both centres within body radius) is only
                    // threaded at the body's own x (seed 5077, mmo-dungn).
                    // ... plus the neighbour centre shifted half a cell sideways (both ways): gaps centred between two cell centres.
                    for (int d = 0; d < 16; d++)
                    {
                        int dd = d & 3;
                        double side = d < 8 ? 0 : (d < 12 ? 0.5 : -0.5) * Cell;
                        double tx = d < 4 || d >= 8 ? cx + dx[dd] * Cell + dz[dd] * side : from.X + dx[dd] * Cell;
                        double tz = d < 4 || d >= 8 ? cz + dz[dd] * Cell + dx[dd] * side : from.Z + dz[dd] * Cell;
                        MoverState s = from;
                        s.Vx = s.Vz = 0;
                        for (int k = 0; k < 12; k++)
                        {
                            var input = new MoveInput { Forward = 1, Fx = (float)(tx - s.X), Fz = (float)(tz - s.Z) };
                            Motor.Step(w, in p, ref s, in input, doors);
                            double ex = tx - s.X, ez = tz - s.Z;
                            if (ex * ex + ez * ez < 0.01)
                            {
                                break;
                            }
                        }
                        // Wherever the body ended (arrived, or slid along a jamb into another cell) is reached: cell centres in an opening
                        // narrower than ~1.2 m are all within body radius of a jamb, so arrival at the centre alone missed whole rooms.
                        for (int settle = 0; settle < 30 && s.Mode != MoveMode.Ground; settle++)
                        {
                            Motor.Step(w, in p, ref s, default, doors);
                        }
                        s.Vx = s.Vz = 0;
                        if (s.Mode == MoveMode.Ground)
                        {
                            Visit(s);
                        }
                    }
                }
                return seen;
            }
            var reached = Bfs(start, int.MaxValue);
            int[] buf0 = new int[Motor.MaxCandidates];
            if (Environment.GetEnvironmentVariable("MOTOR_STAIR") == "1")
            {
                foreach (WalkLink link in walk.Links)
                {
                    var up = link.Cells.Where(c => c.Level == Math.Min(link.LevelA, link.LevelB)).ToList();
                    var down = link.Cells.Where(c => c.Level == Math.Max(link.LevelA, link.LevelB)).ToList();
                    bool upR = up.Any(c => reached.ContainsKey(c));
                    bool downR = down.Any(c => reached.ContainsKey(c));
                    lock (Console.Out)
                    {
                        Console.WriteLine($"STAIR link {link.Id} L{link.LevelA}-L{link.LevelB}: up cells {up.Count} reached {upR}, ramp cells {down.Count} reached {downR}");
                        if (upR && !downR && down.Count > 0)
                        {
                            MoverState st = reached[up.First(c => reached.ContainsKey(c))];
                            var target = down[down.Count / 2];
                            double tx = ox + (target.X + 0.5) * Cell, tz = oz + (target.Z + 0.5) * Cell;
                            Console.WriteLine($"  from ({st.X:F2},{st.Y:F2},{st.Z:F2}) toward ramp cell ({tx:F2},{floorY[target]:F2},{tz:F2})");
                            for (int k = 0; k < 40; k++)
                            {
                                var input = new MoveInput { Forward = 1, Fx = (float)(tx - st.X), Fz = (float)(tz - st.Z) };
                                StepResult sr = Motor.Step(w, in p, ref st, in input, doors);
                                if (k % 4 == 0)
                                {
                                    Console.WriteLine($"    {k,2} ({st.X:F2},{st.Y:F2},{st.Z:F2}) {st.Mode} {sr.Flags}");
                                }
                            }
                            int nb = w.Gather(st.X - 1, st.Z - 1, st.X + 1, st.Z + 1, buf0);
                            for (int k = 0; k < nb; k++)
                            {
                                ref readonly PlacedCollider col = ref w.Collider(buf0[k]);
                                if (Contact.Penetration(in col, st.X, st.Z, p.Radius + 0.1, out _, out _, out _))
                                {
                                    Console.WriteLine($"    near {col.Shape} {col.Role} y {col.Y0:F2}..{col.Y1:F2} door {col.DoorId}: {(sources != null ? sources[buf0[k]] : "?")}");
                                }
                            }
                        }
                    }
                }
            }
            res.Reached = reached.Count;
            foreach (MoverState rs in reached.Values)
            {
                if (rs.Mode == MoveMode.Ground)
                {
                    res.ReachedSpots.Add((rs.X, rs.Z));
                    res.FloorAt[(rs.X, rs.Z)] = rs.Y;
                }
            }
            var clearance = new HashSet<(int, int, int)>();
            var whyAt = new Dictionary<(int, int, int), string>();
            int[] buf = new int[Motor.MaxCandidates];
            foreach ((int L, int X, int Z) c in walkable)
            {
                if (reached.ContainsKey(c))
                {
                    continue;
                }
                double px = ox + (c.X + 0.5) * Cell, pz = oz + (c.Z + 0.5) * Cell, fy = floorY[c];
                bool blocked = false;
                int n = w.Gather(px - 1, pz - 1, px + 1, pz + 1, buf);
                for (int k = 0; k < n && !blocked; k++)
                {
                    ref readonly PlacedCollider col = ref w.Collider(buf[k]);
                    blocked = Contact.Solid(in col, doors) && col.Y1 > fy + p.StepUp && col.Y0 < fy + p.Height
                        && Contact.Penetration(in col, px, pz, p.Radius, out _, out _, out _);
                }
                if (blocked)
                {
                    res.MissedClearance++;
                    clearance.Add(c);
                    res.Rows.Add($"{c.L},{c.X},{c.Z},{ox + (c.X + 0.5) * Cell:F2},{oz + (c.Z + 0.5) * Cell:F2},clearance,");
                }
                else
                {
                    res.MissedReal++;
                    // Frontier diagnosis: from a reached 4-neighbour, replay the move and name what stops it.
                    WalkFlags isl = flagsAt.GetValueOrDefault(c);
                    bool anyLevelReached = reached.Keys.Any(rk => rk.Item1 == c.L);
                    string why = $"island L{c.L}{((isl & WalkFlags.Stair) != 0 ? " stair" : "")}{((isl & WalkFlags.Door) != 0 ? " door" : "")}{(anyLevelReached ? "" : " (level never reached)")}";
                    for (int d = 0; d < 4; d++)
                    {
                        if (!reached.TryGetValue((c.L, c.X - dx[d], c.Z - dz[d]), out MoverState from) || from.Mode != MoveMode.Ground)
                        {
                            continue;
                        }
                        MoverState s = from;
                        s.Vx = s.Vz = 0;
                        StepResult rr = default;
                        for (int k = 0; k < 12; k++)
                        {
                            var input = new MoveInput { Forward = 1, Fx = (float)(px - s.X), Fz = (float)(pz - s.Z) };
                            rr = Motor.Step(w, in p, ref s, in input, doors);
                            if ((px - s.X) * (px - s.X) + (pz - s.Z) * (pz - s.Z) < 0.01)
                            {
                                break;
                            }
                        }
                        double ex = px - s.X, ez = pz - s.Z;
                        if (ex * ex + ez * ez < 0.01)
                        {
                            why = $"arrives but keyed elsewhere: y {s.Y:F2} vs DUNGN floor {fy:F2}, mode {s.Mode}";
                            break;
                        }
                        why = "stopped, no collider in reach";
                        int nb = w.Gather(s.X - 1, s.Z - 1, s.X + 1, s.Z + 1, buf);
                        double bestD = double.MaxValue;
                        for (int k = 0; k < nb; k++)
                        {
                            ref readonly PlacedCollider col = ref w.Collider(buf[k]);
                            if (!Contact.Solid(in col, doors) || !(col.Y1 > s.Y + p.StepUp && col.Y0 < s.Y + p.Height))
                            {
                                continue;
                            }
                            if (Contact.Penetration(in col, s.X, s.Z, p.Radius + 0.05, out _, out _, out double dep) && 1 - dep < bestD)
                            {
                                bestD = 1 - dep;
                                why = $"blocked by {col.Role} y {col.Y0 - fy:F2}..{col.Y1 - fy:F2} over floor: {(sources != null ? sources[buf[k]] : "?")}";
                            }
                        }
                        break;
                    }
                    whyAt[c] = why;
                    res.MissedBy[why.Contains(':') ? why[..why.IndexOf(':')] : why] = res.MissedBy.GetValueOrDefault(why.Contains(':') ? why[..why.IndexOf(':')] : why) + 1;
                    string asset = why.Contains(": ") ? why[(why.IndexOf(": ") + 2)..] : "";
                    if (asset.Length > 0)
                    {
                        string key = asset.Split(' ')[0] + " | " + why[..why.IndexOf(':')];
                        res.MissedAsset[key] = res.MissedAsset.GetValueOrDefault(key) + 1;
                    }
                    if (res.Examples.Count < 6)
                    {
                        res.Examples.Add($"missed L{c.L} ({px:F2},{fy:F2},{pz:F2})");
                    }
                }
            }
            foreach (var kv in reached)
            {
                if (!walkable.Contains(kv.Key))
                {
                    res.ExtraReal++;
                    string why = kv.Key.Item1 == 99 ? "no DUNGN floor within 0.6 m of the feet"
                        : !flagsAt.TryGetValue(kv.Key, out WalkFlags fl) ? "outside the level grid"
                        : (fl & WalkFlags.Door) != 0 ? "door cell" : (fl & WalkFlags.Secret) != 0 ? "secret cell" : "blocked in DUNGN";
                    res.ExtraBy[why] = res.ExtraBy.GetValueOrDefault(why) + 1;
                    res.Rows.Add($"{kv.Key.Item1},{kv.Key.Item2},{kv.Key.Item3},{kv.Value.X:F2},{kv.Value.Z:F2},low-top ({why}),feet y {kv.Value.Y:F2}");
                    if (res.Examples.Count < 12)
                    {
                        res.Examples.Add($"extra L{kv.Key.Item1} ({kv.Value.X:F2},{kv.Value.Y:F2},{kv.Value.Z:F2})");
                    }
                }
            }
            // Islands (unreached walkable cells, not clearance): flood them into components; BFS from inside each. If the body gets
            // out to the main region, the barrier is one-way (entering needs a step the body cannot make); the crossing is named.
            var missedSet = new HashSet<(int, int, int)>(walkable.Where(c => !reached.ContainsKey(c) && !clearance.Contains(c)));
            // Proof for the closed islands: flood from every reached cell over walkable cells minus clearance cells (centre within body
            // radius of a solid), 4-neighbour, plus DUNGN's stair links. Island cells this grid reaches = MOTOR failed where a clear
            // path of cell centres exists (MOTOR-side suspect); the rest are cut off by passages narrower than the body (DUNGN-side).
            var gridReach = new HashSet<(int, int, int)>(reached.Keys.Where(walkable.Contains));
            var gq = new Queue<(int, int, int)>(gridReach);
            while (gq.Count > 0)
            {
                var g0 = gq.Dequeue();
                for (int d = 0; d < 4; d++)
                {
                    var nb = (g0.Item1, g0.Item2 + dx[d], g0.Item3 + dz[d]);
                    if (walkable.Contains(nb) && !clearance.Contains(nb) && gridReach.Add(nb))
                    {
                        gq.Enqueue(nb);
                    }
                }
            }
            res.IslandsGridReachable = missedSet.Count(gridReach.Contains);
            foreach (var sc in missedSet.Where(gridReach.Contains).Take(3))
            {
                res.Suspects.Add($"L{sc.Item1} ({ox + (sc.Item2 + 0.5) * Cell:F2},{floorY[sc]:F2},{oz + (sc.Item3 + 0.5) * Cell:F2}) flags {flagsAt.GetValueOrDefault(sc)}: {whyAt.GetValueOrDefault(sc, "?")}");
            }
            var done = new HashSet<(int, int, int)>();
            foreach ((int L, int X, int Z) seed in missedSet)
            {
                if (!done.Add(seed))
                {
                    continue;
                }
                var comp = new List<(int L, int X, int Z)> { seed };
                for (int q = 0; q < comp.Count; q++)
                {
                    for (int d = 0; d < 4; d++)
                    {
                        var nb = (comp[q].L, comp[q].X + dx[d], comp[q].Z + dz[d]);
                        if (missedSet.Contains(nb) && done.Add(nb))
                        {
                            comp.Add(nb);
                        }
                    }
                }
                if (comp.Count < 4)
                {
                    res.IslandBy["tiny (< 4 cells)"] = res.IslandBy.GetValueOrDefault("tiny (< 4 cells)") + comp.Count;
                    foreach (var tc in comp)
                    {
                        res.Rows.Add($"{tc.L},{tc.X},{tc.Z},{ox + (tc.X + 0.5) * Cell:F2},{oz + (tc.Z + 0.5) * Cell:F2},island tiny,");
                    }
                    continue;
                }
                var c0 = comp[0];
                string lastBlock = "";
                var st = new MoverState
                {
                    X = (float)(ox + (c0.X + 0.5) * Cell), Y = (float)(floorY[c0] + 0.3), Z = (float)(oz + (c0.Z + 0.5) * Cell), Fz = -1, Mode = MoveMode.Air,
                };
                for (int k = 0; k < 30 && st.Mode != MoveMode.Ground; k++)
                {
                    Motor.Step(w, in p, ref st, default, doors);
                }
                var from = Bfs(st, 20000);
                var exit = from.Keys.FirstOrDefault(k => reached.ContainsKey(k));
                string kind;
                if (from.Count <= 1)
                {
                    kind = "cannot stand there (spawned body does not settle/move)";
                }
                else if (exit != default)
                {
                    kind = "one-way: the body walks OUT to the main region but not in";
                    if (res.IslandExamples.Count < 10)
                    {
                        MoverState e = reached[exit];
                        int nb = w.Gather(e.X - 1.2, e.Z - 1.2, e.X + 1.2, e.Z + 1.2, buf);
                        var near = new HashSet<string>();
                        for (int k = 0; k < nb; k++)
                        {
                            if (sources != null && w.Collider(buf[k]).Y1 > e.Y + 0.2 && w.Collider(buf[k]).Y1 < e.Y + 1.2)
                            {
                                near.Add(sources[buf[k]].Split(' ')[0] + $" top {w.Collider(buf[k]).Y1 - e.Y:F2}");
                            }
                        }
                        res.IslandExamples.Add($"{comp.Count} cells, exits at ({e.X:F2},{e.Y:F2},{e.Z:F2}); low tops near the exit: {string.Join(", ", near.Take(4))}");
                    }
                }
                else
                {
                    kind = $"closed: {from.Count} cells reachable inside, no way out";
                    kind = "closed (no way out either)";
                    if (Environment.GetEnvironmentVariable("MOTOR_BORDER") == "1" && comp.Count > 1000)
                    {
                        // Where the bodies from both sides come closest (same level): the real barrier.
                        (double D, MoverState A, MoverState B) best = (double.MaxValue, default, default);
                        foreach (MoverState ia in from.Values)
                        {
                            foreach (var kv in reached)
                            {
                                if (kv.Key.Item1 != c0.L) { continue; }
                                MoverState mb = kv.Value;
                                double dd = (ia.X - mb.X) * (ia.X - mb.X) + (ia.Z - mb.Z) * (ia.Z - mb.Z) + (ia.Y - mb.Y) * (ia.Y - mb.Y);
                                if (dd < best.D) { best = (dd, ia, mb); }
                            }
                        }
                        lock (Console.Out)
                        {
                            Console.WriteLine($"NEAREST island {comp.Count} cells L{c0.L}: inside body ({best.A.X:F2},{best.A.Y:F2},{best.A.Z:F2}) vs main body ({best.B.X:F2},{best.B.Y:F2},{best.B.Z:F2}), {Math.Sqrt(best.D):F2} m apart");
                        }
                    }
                    if (Environment.GetEnvironmentVariable("MOTOR_BORDER") == "2")
                    {
                        // Border of the island: island cells next to a walkable cell outside it (reached, or a clearance cell).
                        var compSet = new HashSet<(int, int, int)>(comp);
                        int shown = 0;
                        foreach (var ic in comp)
                        {
                            for (int d = 0; d < 4 && shown < 6; d++)
                            {
                                var nb = (ic.L, ic.X + dx[d], ic.Z + dz[d]);
                                if (compSet.Contains(nb) || !walkable.Contains(nb))
                                {
                                    continue;
                                }
                                string what = reached.ContainsKey(nb) ? "REACHED" : clearance.Contains(nb) ? "clearance" : "other-unreached";
                                lock (Console.Out)
                                {
                                    Console.WriteLine($"BORDER L{ic.L} island ({ox + (ic.X + 0.5) * Cell:F2},{oz + (ic.Z + 0.5) * Cell:F2}) -> {what} ({ox + (nb.Item2 + 0.5) * Cell:F2},{oz + (nb.Item3 + 0.5) * Cell:F2})");
                                }
                                shown++;
                            }
                        }
                    }
                    {
                        double x0 = comp.Min(c => c.X) * Cell + ox, x1 = (comp.Max(c => c.X) + 1) * Cell + ox;
                        double z0 = comp.Min(c => c.Z) * Cell + oz, z1 = (comp.Max(c => c.Z) + 1) * Cell + oz;
                        var doorsNear = m.Doors.Where(dr => dr.Level == c0.L && dr.I * m.Frame.CellM >= x0 - 6 && dr.I * m.Frame.CellM <= x1 + 6
                            && dr.J * m.Frame.CellM >= z0 - 6 && dr.J * m.Frame.CellM <= z1 + 6).Select(dr => $"{dr.Kind}@({dr.I},{dr.J},{dr.Side})").ToList();
                        foreach (DoorInfo dr in m.Doors.Where(dr => dr.Level == c0.L && dr.I * m.Frame.CellM >= x0 - 6 && dr.I * m.Frame.CellM <= x1 + 6
                            && dr.J * m.Frame.CellM >= z0 - 6 && dr.J * m.Frame.CellM <= z1 + 6).Take(3))
                        {
                            double cm = m.Frame.CellM;
                            double ex = ox + dr.I * cm + (dr.Side == "w" ? 0 : dr.Side == "e" ? cm : cm / 2);
                            double ez = oz + dr.J * cm + (dr.Side == "s" ? 0 : dr.Side == "n" ? cm : cm / 2);
                            double fy0 = m.Frame.Origin[1] - m.Frame.LevelM * dr.Level;
                            int nb2 = w.Gather(ex - 1, ez - 1, ex + 1, ez + 1, buf);
                            var hits = new HashSet<string>();
                            for (int k = 0; k < nb2; k++)
                            {
                                ref readonly PlacedCollider col = ref w.Collider(buf[k]);
                                if (Contact.Solid(in col, doors) && col.Y1 > fy0 + 0.5 && col.Y0 < fy0 + 1.8 && Contact.Penetration(in col, ex, ez, 0.4, out _, out _, out _))
                                {
                                    hits.Add($"{col.Role} {(sources != null ? sources[buf[k]] : "?")}");
                                }
                            }
                            res.IslandExamples.Add($"   {dr.Kind}@({dr.I},{dr.J},{dr.Side}) edge ({ex:F1},{ez:F1}) solids in the opening: {(hits.Count == 0 ? "none" : string.Join("; ", hits.Take(4)))}");
                        }
                        // Closest pair island cell / main-region cell on this level: the gap between them is the barrier.
                        (double D, (int L, int X, int Z) A, (int L, int X, int Z) B) gap = (double.MaxValue, default, default);
                        foreach (var rk in reached.Keys)
                        {
                            if (rk.Item1 != c0.L)
                            {
                                continue;
                            }
                            foreach (var ic in comp)
                            {
                                double dd = (rk.Item2 - ic.X) * (rk.Item2 - ic.X) + (rk.Item3 - ic.Z) * (rk.Item3 - ic.Z);
                                if (dd < gap.D)
                                {
                                    gap = (dd, ic, rk);
                                }
                            }
                        }
                        if (gap.D < double.MaxValue)
                        {
                            double gx = ox + ((gap.A.X + gap.B.X) / 2.0 + 0.5) * Cell, gz = oz + ((gap.A.Z + gap.B.Z) / 2.0 + 0.5) * Cell;
                            double gy = floorY[gap.A];
                            int nb3 = w.Gather(gx - 1.5, gz - 1.5, gx + 1.5, gz + 1.5, buf);
                            var hits3 = new HashSet<string>();
                            for (int k = 0; k < nb3; k++)
                            {
                                ref readonly PlacedCollider col = ref w.Collider(buf[k]);
                                if (Contact.Solid(in col, doors) && col.Y1 > gy + 0.45 && col.Y0 < gy + 1.8 && Contact.Penetration(in col, gx, gz, 0.6, out _, out _, out _))
                                {
                                    hits3.Add($"{col.Role} y+{col.Y0 - gy:F2}..{col.Y1 - gy:F2} {(sources != null ? sources[buf[k]] : "?")}");
                                }
                            }
                            string blk = hits3.Count == 0 ? "no solid in the gap (heights / floor)" : string.Join(" + ", hits3.Select(h => h.Split(' ')[0] + " " + h.Split(' ')[2]).Distinct().OrderBy(x => x).Take(3));
                            res.IslandBlock[blk] = res.IslandBlock.GetValueOrDefault(blk) + comp.Count;
                            lastBlock = blk;
                            res.IslandExamples.Add($"   gap {Math.Sqrt(gap.D) * Cell:F2} m at ({gx:F2},{gy:F2},{gz:F2}): {string.Join("; ", hits3.Take(4))}");
                        }
                        res.IslandExamples.Add($"CLOSED {comp.Count} cells L{c0.L} x {x0:F1}..{x1:F1} z {z0:F1}..{z1:F1}, inside BFS {from.Count}; doors near: {string.Join(" ", doorsNear.Take(6))}");
                    }
                }
                res.IslandBy[kind] = res.IslandBy.GetValueOrDefault(kind) + comp.Count;
                string cls = kind.StartsWith("one-way") ? "one-way" : kind.StartsWith("closed") ? "island closed" : "island other";
                foreach (var tc in comp)
                {
                    res.Rows.Add($"{tc.L},{tc.X},{tc.Z},{ox + (tc.X + 0.5) * Cell:F2},{oz + (tc.Z + 0.5) * Cell:F2},{cls} ({comp.Count} cells),{lastBlock.Replace(',', ';')}");
                }
            }
            return res;
        }
    }

    internal static class Bench
    {
        /// <summary>One thread: all movers stepped once per tick for 300 ticks after a 60-tick warm-up; ns per mover step (p50, p99 over ticks).</summary>
        public static (double P50, double P99, double AllocPerStep) Run(MotorWorld w, (double X, double Z)[] starts, float[] startY)
        {
            MotorParams p = MotorParams.Default;
            int n = starts.Length;
            var s = new MoverState[n];
            var wd = new Wanderer[n];
            for (int m = 0; m < n; m++)
            {
                float y = startY != null ? startY[m] : (w.GroundAt(starts[m].X, starts[m].Z, out double h, out _, out _, out _) ? (float)h : 0);
                s[m] = new MoverState { X = (float)starts[m].X, Y = y, Z = (float)starts[m].Z, Fz = -1, Mode = MoveMode.Air };
                wd[m] = new Wanderer((uint)(m + 1), starts[m].X, starts[m].Z, 50, 37);
            }
            uint[] doors = Enumerable.Repeat(uint.MaxValue, 64).ToArray();
            var inputs = new MoveInput[n];
            var ticks = new List<double>();
            long alloc = 0;
            for (int t = 1; t <= 360; t++)
            {
                for (int m = 0; m < n; m++)
                {
                    inputs[m] = wd[m].Next(t, in s[m]);
                }
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                long t0 = Stopwatch.GetTimestamp();
                for (int m = 0; m < n; m++)
                {
                    Motor.Step(w, in p, ref s[m], in inputs[m], doors);
                }
                long t1 = Stopwatch.GetTimestamp();
                if (t > 60)
                {
                    alloc += GC.GetAllocatedBytesForCurrentThread() - a0;
                    ticks.Add((t1 - t0) * 1e9 / Stopwatch.Frequency / n);
                }
            }
            ticks.Sort();
            return (ticks[ticks.Count / 2], ticks[(int)(ticks.Count * 0.99)], (double)alloc / (300.0 * n));
        }
    }
}
