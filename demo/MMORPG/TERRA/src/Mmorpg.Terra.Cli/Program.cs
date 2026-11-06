using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Mmorpg.Terra;
using Mmorpg.Terra.Bundle;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;

// terra bake   --seed <u64> [--size <m>] [--spacing <m>] [--chunk <cells>] [--out <dir>] [--serial]
// terra verify <bundle dir>   decodes every chunk and checks the seam invariant (D7) on the written files
const string Usage = """
    usage:
      terra bake --seed <u64> [--size 16384] [--spacing 4] [--chunk 64] [--out <dir>] [--serial]
      terra verify <bundle dir>
    """;

try
{
    return args.Length == 0 || args[0] is "-h" or "--help" ? Help()
        : args[0] == "bake" ? Bake(args)
        : args[0] == "verify" ? Verify(args)
        : Fail($"unknown command '{args[0]}'");
}
catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or IOException or InvalidDataException)
{
    return Fail(ex.Message); // a message, not a stack trace (review: CLI error handling)
}

static int Help()
{
    Console.WriteLine(Usage);
    return 0;
}

static int Fail(string message)
{
    Console.Error.WriteLine($"terra: {message}");
    Console.Error.WriteLine(Usage);
    return 2;
}

static int Bake(string[] args)
{
    ulong? seed = null;
    var p = new WorldParams();
    string outDir = null;
    bool serial = false;
    for (int i = 1; i < args.Length; i++)
    {
        string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
        switch (args[i])
        {
            case "--seed": seed = ulong.Parse(Next(), CultureInfo.InvariantCulture); break;
            case "--size": p = p with { SizeM = double.Parse(Next(), CultureInfo.InvariantCulture) }; break;
            case "--spacing": p = p with { SpacingM = double.Parse(Next(), CultureInfo.InvariantCulture) }; break;
            case "--chunk": p = p with { CellsPerChunk = int.Parse(Next(), CultureInfo.InvariantCulture) }; break;
            case "--out": outDir = Next(); break;
            case "--serial": serial = true; break;
            default: throw new ArgumentException($"unknown option '{args[i]}'");
        }
    }

    if (seed is null)
    {
        throw new ArgumentException("--seed is required");
    }

    p.Validate();
    WorldPlan plan = WorldGenerator.Plan(seed.Value, p);
    outDir ??= Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "generated", plan.BundleId);
    outDir = Path.GetFullPath(outDir);
    Console.WriteLine($"bundle {plan.BundleId}: {p.SizeM} m, {p.SpacingM} m facets, {plan.Grid.ChunksPerSide}² chunks → {outDir}");
    BakeReport r = BundleWriter.WriteAll(plan, outDir, parallel: !serial);
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"plan {string.Join(", ", plan.Timings.Select(t => $"{t.Stage} {t.Ms:F0} ms"))}, bake {r.Elapsed.TotalMilliseconds:F0} ms, {r.Chunks} chunks, {r.Bytes / 1048576.0:F1} MiB"));
    return 0;
}

static int Verify(string[] args)
{
    if (args.Length < 2)
    {
        throw new ArgumentException("verify needs a bundle directory");
    }

    string dir = args[1];
    using JsonDocument world = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "world.json")));
    int side = world.RootElement.GetProperty("chunks_per_side").GetInt32();
    int n = world.RootElement.GetProperty("cells_per_chunk").GetInt32();
    int pps = n + 1;
    var chunks = new ChunkData[side, side];
    using var sha = SHA256.Create();
    for (int cz = 0; cz < side; cz++)
    {
        for (int cx = 0; cx < side; cx++)
        {
            byte[] bytes = File.ReadAllBytes(Path.Combine(dir, "chunks", BundleWriter.ChunkFileName(cx, cz)));
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
            chunks[cx, cz] = ChunkCodec.Decode(bytes);
        }
    }

    sha.TransformFinalBlock([], 0, 0);
    long compared = 0, mismatches = 0;
    static float Water(ChunkData c, int k) => c.Water is null ? c.Heights[k] : c.Water[k];
    void Same(float a, float b)
    {
        compared++;
        if (BitConverter.SingleToInt32Bits(a) != BitConverter.SingleToInt32Bits(b))
        {
            mismatches++;
        }
    }

    for (int cz = 0; cz < side; cz++)
    {
        for (int cx = 0; cx < side; cx++)
        {
            ChunkData a = chunks[cx, cz];
            for (int t = 0; t < pps; t++)
            {
                if (cx + 1 < side)
                {
                    ChunkData e = chunks[cx + 1, cz];
                    Same(a.Heights[t * pps + n], e.Heights[t * pps]);
                    Same(Water(a, t * pps + n), Water(e, t * pps));
                }

                if (cz + 1 < side)
                {
                    ChunkData s = chunks[cx, cz + 1];
                    Same(a.Heights[n * pps + t], s.Heights[t]);
                    Same(Water(a, n * pps + t), Water(s, t));
                }
            }
        }
    }

    Console.WriteLine($"{side * side} chunks decoded; seam posts compared (heights + water): {compared}, mismatches: {mismatches}");
    Console.WriteLine($"chunks sha256: {Convert.ToHexStringLower(sha.Hash!)}");
    return mismatches == 0 ? 0 : 1;
}
