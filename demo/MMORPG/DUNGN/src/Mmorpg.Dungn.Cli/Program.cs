using System.Diagnostics;
using System.Globalization;
using Mmorpg.Asset;
using Mmorpg.Dungn;
using Mmorpg.Dungn.Bundle;
using Mmorpg.Dungn.Graph;
using Mmorpg.Dungn.Params;
using Mmorpg.Dungn.Tiles;

// `dungn` CLI (README §6): headless generation and the acceptance batches. Exit codes: 0 = every check passes,
// 1 = usage error, 2 = at least one check failed.
return Run(args);

static int Run(string[] args)
{
    const string Usage =
        "dungn generate    --seed <u64> [--preset fixed3|small|medium|large] [--theme keep|mine|quarters] [--compactness 0..1] [--out <dir>]\n" +
        "dungn batch       [--seeds 100] [--preset all|small|medium|large] [--theme keep|mine|quarters] [--compactness 0..1] [--windows 0..1] [--reps 1] [--out <file.json>]\n" +
        "dungn graph-batch [--seeds 1000] [--preset all|small|medium|large]\n" +
        "dungn kit         [--catalogue <dir|url>] [--catalogue-version N]\n" +
        "  generate / batch also take: [--tiles placeholder|kit] [--catalogue <dir|url>] [--catalogue-version N]\n" +
        "  (catalogue default: http://127.0.0.1:5300; 0 = latest)";
    if (args.Length == 0 || args[0] is "-h" or "--help")
    {
        Console.WriteLine(Usage);
        return args.Length == 0 ? 1 : 0;
    }

    string[] known = args[0] switch
    {
        "generate" => ["--seed", "--preset", "--theme", "--compactness", "--out", "--tiles", "--catalogue", "--catalogue-version"],
        "batch" => ["--seeds", "--preset", "--theme", "--compactness", "--windows", "--reps", "--out", "--tiles", "--catalogue", "--catalogue-version"],
        "graph-batch" => ["--seeds", "--preset"],
        "kit" => ["--catalogue", "--catalogue-version"],
        _ => null,
    };
    if (known == null)
    {
        Console.Error.WriteLine($"unknown command '{args[0]}'\n{Usage}");
        return 1;
    }

    // Flags come in pairs; an unknown flag or a flag without a value is an error, never silently ignored.
    var opts = new Dictionary<string, string>(StringComparer.Ordinal);
    for (int k = 1; k < args.Length; k += 2)
    {
        if (Array.IndexOf(known, args[k]) < 0 || k + 1 >= args.Length)
        {
            string what = Array.IndexOf(known, args[k]) < 0 ? "unknown flag" : "missing value for";
            Console.Error.WriteLine($"{args[0]}: {what} '{args[k]}'\n{Usage}");
            return 1;
        }

        opts[args[k]] = args[k + 1];
    }

    try
    {
        switch (args[0])
        {
            case "generate":
                ulong seed = ulong.Parse(opts.GetValueOrDefault("--seed", "1"), NumberStyles.None, CultureInfo.InvariantCulture);
                var p = new DungeonParams
                {
                    Preset = opts.GetValueOrDefault("--preset", "fixed3"),
                    Theme = opts.GetValueOrDefault("--theme", "keep"),
                    Compactness = double.Parse(opts.GetValueOrDefault("--compactness", "0"), CultureInfo.InvariantCulture),
                    Tiles = opts.GetValueOrDefault("--tiles", "placeholder"),
                };
                GenerationResult r = DungeonGenerator.Generate(seed, p, MakeTiles(p.Tiles, opts));
                string dir = opts.GetValueOrDefault("--out", Path.Combine("generated", r.Manifest.BundleId));
                BundleIo.WriteFolder(dir, r);
                Console.WriteLine(
                    $"bundle {r.Manifest.BundleId}: {r.PieceCount} pieces, {r.Issues.Count} issues, {r.Gaps.Count} gaps, " +
                    $"{r.TotalMs:F2} ms → {Path.GetFullPath(dir)}");
                foreach (var issue in r.Issues)
                {
                    Console.WriteLine($"  {issue.Code} L{issue.Level} ({issue.I}, {issue.J}): {issue.Detail}");
                }

                return r.Issues.Count == 0 && r.Gaps.Count == 0 ? 0 : 2;

            case "batch":
                string tilesName = opts.GetValueOrDefault("--tiles", "placeholder");
                return Batch(
                    Positive(opts.GetValueOrDefault("--seeds", "100"), "--seeds"),
                    opts.GetValueOrDefault("--preset", "all"),
                    opts.GetValueOrDefault("--out", null),
                    double.Parse(opts.GetValueOrDefault("--compactness", "0"), CultureInfo.InvariantCulture),
                    opts.GetValueOrDefault("--theme", "keep"),
                    tilesName,
                    MakeTiles(tilesName, opts),
                    Positive(opts.GetValueOrDefault("--reps", "1"), "--reps"),
                    double.Parse(opts.GetValueOrDefault("--windows", "0.5"), CultureInfo.InvariantCulture));

            case "kit":
                var kit = (CatalogueTileSource)MakeTiles("kit", opts);
                Console.WriteLine($"catalogue {kit.CatalogueVersion}: what DUNGN can place, per theme and slot");
                foreach ((string key, IReadOnlyList<TileChoice> choices) in kit.Describe())
                {
                    Console.WriteLine($"  {key,-34} {string.Join(" ", choices.Select(c => c.AssetId[(c.AssetId.LastIndexOf('.') + 1)..]))}");
                }

                foreach (string x in kit.Excluded)
                {
                    Console.WriteLine($"  EXCLUDED {x}");
                }

                foreach (string m in kit.Missing)
                {
                    Console.WriteLine($"  MISSING {m}");
                }

                return kit.Missing.Count == 0 ? 0 : 2;

            default:
                return GraphBatch(Positive(opts.GetValueOrDefault("--seeds", "1000"), "--seeds"), opts.GetValueOrDefault("--preset", "all"));
        }
    }
    catch (Exception e) when (e is AssetFormatException or HttpRequestException or IOException or UnknownAssetException)
    {
        // A bad or unreachable --catalogue is a usage error (1), never an unhandled crash with the CLR's exit code.
        Console.Error.WriteLine($"{args[0]}: catalogue: {e.Message}");
        return 1;
    }
    catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
    {
        Console.Error.WriteLine($"{args[0]}: {e.Message}\n{Usage}");
        return 1;
    }

    static ITileSource MakeTiles(string name, Dictionary<string, string> opts)
    {
        if (name == "placeholder")
        {
            return new PlaceholderTileSource();
        }

        if (name != "kit")
        {
            throw new ArgumentException($"tiles '{name}' unknown; placeholder or kit");
        }

        string where = opts.GetValueOrDefault("--catalogue", "http://127.0.0.1:5300");
        int version = int.Parse(opts.GetValueOrDefault("--catalogue-version", "0"), NumberStyles.None, CultureInfo.InvariantCulture);
        IAssetSource source = where.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? new HttpAssetSource(new HttpClient(), new Uri(where))
            : new DirectoryAssetSource(where);
        return CatalogueTileSource.LoadAsync(source, version).GetAwaiter().GetResult();
    }

    static int Positive(string v, string flag)
    {
        int n = int.Parse(v, NumberStyles.None, CultureInfo.InvariantCulture);
        return n > 0 ? n : throw new ArgumentException($"{flag} must be at least 1");
    }
}

// Full-pipeline acceptance run (M2+): N seeds × preset(s) → every check, layout outcome, generation time; then the D17
// scaling fit of generation time against room count over all runs (fixed overhead = intercept, marginal = slope).
static int Batch(int seeds, string preset, string outPath, double compactness, string theme, string tilesName, ITileSource tiles, int reps, double windows)
{
    string[] presets = preset == "all" ? ["small", "medium", "large"] : [preset];
    var points = new List<(double Rooms, double Ms)>();
    var byAttempts = new List<(int Attempts, int Rooms, double Ms)>();
    var rows = new List<object>();
    var seedRows = new List<object>();
    int failures = 0;

    // Warm-up so the first timed run is not JIT (a one-shot is cold JIT, not the generator).
    for (int w = 0; w < 20; w++)
    {
        DungeonGenerator.Generate((ulong)(1_000_000 + w), new DungeonParams { Preset = "large", Tiles = tilesName }, tiles);
    }

    foreach (string name in presets)
    {
        var times = new List<double>(seeds);
        var codes = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int failed = 0;
        int layoutFailed = 0;
        int dropped = 0;
        int closed = 0;
        int attempts = 0;
        var rooms = new List<int>(seeds);
        var stageMs = new SortedDictionary<string, List<double>>(StringComparer.Ordinal);
        var density = new List<double>(seeds);
        var shapes = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var openings = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int pillarsSum = 0;
        long cellsSum = 0;
        for (int s = 1; s <= seeds; s++)
        {
            GenerationResult r;
            try
            {
                r = DungeonGenerator.Generate((ulong)s, new DungeonParams { Preset = name, Compactness = compactness, Windows = windows, Theme = theme, Tiles = tilesName }, tiles);
            }
            catch (InvalidOperationException e)
            {
                // A throwing seed (e.g. the rasteriser refusing an overlap) is a listed failure, not the end of the run.
                failed++;
                codes["exception"] = codes.GetValueOrDefault("exception") + 1;
                Console.WriteLine($"   seed {s}: exception {e.Message}");
                continue;
            }

            // --reps N: the generator is deterministic, so a seed's time is the median of N identical runs (M5 series).
            double ms = r.TotalMs;
            if (reps > 1)
            {
                var runs = new List<double>(reps) { r.TotalMs };
                for (int k = 1; k < reps; k++)
                {
                    runs.Add(DungeonGenerator.Generate((ulong)s, new DungeonParams { Preset = name, Compactness = compactness, Windows = windows, Theme = theme, Tiles = tilesName }, tiles).TotalMs);
                }

                runs.Sort();
                ms = Pct(runs, 0.5);
            }

            times.Add(ms);
            seedRows.Add(new { preset = name, seed = s, rooms = r.Layout.Rooms, attempts = r.Layout.Attempts, ok = r.Layout.Success, pieces = r.PieceCount, props = r.FreeCount, ms });
            foreach (StageTiming st in r.Stats)
            {
                if (!stageMs.TryGetValue(st.Stage, out List<double> l))
                {
                    stageMs[st.Stage] = l = new List<double>(seeds);
                }

                l.Add(st.Ms);
            }
            rooms.Add(r.Layout.Rooms);
            if (r.Layout.Success)
            {
                points.Add((r.Layout.Rooms, ms)); // failed layouts would skew the per-room slope
                byAttempts.Add((r.Layout.Attempts, r.Layout.Rooms, ms));
            }

            density.Add(r.Layout.Density);
            foreach (RoomInfo room in r.Manifest.Rooms)
            {
                shapes[room.Shape] = shapes.GetValueOrDefault(room.Shape) + 1;
            }

            foreach (DoorInfo door in r.Manifest.Doors)
            {
                openings[door.Kind] = openings.GetValueOrDefault(door.Kind) + 1;
            }

            pillarsSum += r.PillarCount;
            cellsSum += r.Layout.Cells;
            dropped += r.Layout.LoopsDropped;
            closed += r.Layout.LoopsClosed;
            attempts += r.Layout.Attempts;
            layoutFailed += r.Layout.Success ? 0 : 1;
            if (r.Issues.Count + r.Gaps.Count > 0)
            {
                failed++;
                foreach (var issue in r.Issues)
                {
                    codes[issue.Code] = codes.GetValueOrDefault(issue.Code) + 1;
                }

                if (r.Gaps.Count > 0)
                {
                    codes["placement-gap"] = codes.GetValueOrDefault("placement-gap") + r.Gaps.Count;
                }

                if (failed <= 3)
                {
                    Console.WriteLine($"   seed {s}: {string.Join("; ", r.Issues.Take(3).Select(i => $"{i.Code} {i.Detail}"))}");
                }
            }
        }

        failures += failed;
        if (times.Count == 0)
        {
            Console.WriteLine($"{name,-7} {seeds} seeds: every seed threw");
            continue;
        }

        times.Sort();
        rooms.Sort();
        int loops = closed + dropped;
        Console.WriteLine(
            $"{name,-7} {seeds} seeds: {failed} failing · layout failed {layoutFailed} · attempts avg {attempts / (double)times.Count:F2} · " +
            $"loops closed {closed}/{loops} (dropped {(loops == 0 ? 0 : 100.0 * dropped / loops):F1} %) · rooms {rooms[0]}–{rooms[^1]} · " +
            $"gen p50 {Pct(times, 0.5):F2} ms p95 {Pct(times, 0.95):F2} ms max {times[^1]:F2} ms");
        if (codes.Count > 0)
        {
            Console.WriteLine($"   issues: {string.Join(", ", codes.Select(kv => $"{kv.Key}×{kv.Value}"))}");
        }

        Console.WriteLine($"   compactness {compactness:F2}: density mean {density.Average():F3} · cells mean {cellsSum / (double)times.Count:F1}");
        Console.WriteLine($"   room shapes: {string.Join("  ", shapes.Select(kv => $"{kv.Key}:{kv.Value}"))} · pillars {pillarsSum}");
        Console.WriteLine($"   openings: {string.Join("  ", openings.Select(kv => $"{kv.Key}:{kv.Value}"))}");
        Console.WriteLine($"   stage mean ms: {string.Join("  ", stageMs.Select(kv => $"{kv.Key} {kv.Value.Average():F3}"))}");

        rows.Add(new { preset = name, seeds, failed, layout_failed = layoutFailed, loops_closed = closed, loops_dropped = dropped, p50_ms = Pct(times, 0.5), p95_ms = Pct(times, 0.95), max_ms = times[^1] });
    }

    (double slope, double intercept, double r2) = Fit(points);
    Console.WriteLine($"generation time ≈ {intercept:F3} ms + {slope:F4} ms/room (R² {r2:F3}, n = {points.Count}, all runs)");
    var first = byAttempts.Where(x => x.Attempts == 1).Select(x => ((double)x.Rooms, x.Ms)).ToList();
    (double s1, double i1, double r1) = Fit(first);
    Console.WriteLine($"  first-attempt runs only: {i1:F3} ms + {s1:F4} ms/room (R² {r1:F3}, n = {first.Count})");
    Console.WriteLine($"  attempts per seed: {string.Join("  ", byAttempts.GroupBy(x => x.Attempts).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Count()} ({g.Average(x => x.Ms):F2} ms)"))}");
    if (outPath != null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)));
        File.WriteAllText(outPath, System.Text.Json.JsonSerializer.Serialize(new { reps, rows, fit = new { slope_ms_per_room = slope, intercept_ms = intercept, r2 }, first_attempt_fit = new { slope_ms_per_room = s1, intercept_ms = i1, r2 = r1 }, seeds = seedRows }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    return failures == 0 ? 0 : 2;

}

// Nearest-rank percentile: the ceil(q*n)-th smallest (p50 of 100 values = the 50th, not the 51st).
static double Pct(List<double> sorted, double q) => sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Count) - 1, 0, sorted.Count - 1)];

static (double Slope, double Intercept, double R2) Fit(List<(double X, double Y)> p)
{
    if (p.Count < 2)
    {
        return (double.NaN, double.NaN, double.NaN); // nothing to fit: printed as NaN, never a crash before --out
    }

    double mx = p.Average(v => v.X);
    double my = p.Average(v => v.Y);
    double sxy = p.Sum(v => (v.X - mx) * (v.Y - my));
    double sxx = p.Sum(v => (v.X - mx) * (v.X - mx));
    double slope = sxx == 0 ? 0 : sxy / sxx;
    double intercept = my - slope * mx;
    double ssRes = p.Sum(v => Math.Pow(v.Y - (intercept + slope * v.X), 2));
    double ssTot = p.Sum(v => Math.Pow(v.Y - my, 2));
    return (slope, intercept, ssTot == 0 ? 1 : 1 - ssRes / ssTot);
}

// M1 acceptance run: N seeds × preset(s) → graph checks + count histograms + generation time percentiles.
static int GraphBatch(int seeds, string preset)
{
    GraphPreset[] presets = preset == "all" ? GraphPreset.All : [GraphPreset.ByName(preset)];
    int failures = 0;
    foreach (GraphPreset p in presets)
    {
        var times = new List<double>(seeds);
        var hist = new Dictionary<string, SortedDictionary<int, int>>
        {
            ["rooms"] = [], ["locks"] = [], ["loops"] = [], ["levels"] = [], ["stairs"] = [], ["secret"] = [],
        };
        int failed = 0;
        for (int s = 1; s <= seeds; s++)
        {
            long t0 = Stopwatch.GetTimestamp();
            MissionGraph g = GraphGenerator.Generate((ulong)s, p);
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            times.Add(ms);
            if (GraphChecks.Validate(g).Count != 0)
            {
                failed++;
            }

            Count(hist["rooms"], g.Nodes.Count);
            Count(hist["locks"], g.LockCount);
            Count(hist["loops"], g.LoopCount);
            Count(hist["levels"], g.Levels);
            Count(hist["stairs"], g.Edges.Count(e => e.Stair));
            Count(hist["secret"], g.Nodes.Count(n => n.Role == Mmorpg.Dungn.Layout.RoomRole.Secret));
        }

        times.Sort();
        failures += failed;
        Console.WriteLine(
            $"{p.Name,-7} {seeds} seeds: {failed} failing checks · gen p50 {Pct(times, 0.5):F4} ms  p95 {Pct(times, 0.95):F4} ms  max {times[^1]:F4} ms");
        foreach ((string name, SortedDictionary<int, int> h) in hist)
        {
            Console.WriteLine($"   {name,-7} {string.Join("  ", h.Select(kv => $"{kv.Key}:{kv.Value}"))}");
        }
    }

    return failures == 0 ? 0 : 2;

    static void Count(SortedDictionary<int, int> h, int v) => h[v] = h.GetValueOrDefault(v) + 1;
}
