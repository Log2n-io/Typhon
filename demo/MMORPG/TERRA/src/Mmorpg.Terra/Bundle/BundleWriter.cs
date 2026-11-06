using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mmorpg.Terra.Plan;

namespace Mmorpg.Terra.Bundle;

/// <summary>Result of a full bake.</summary>
public sealed record BakeReport(int Chunks, long Bytes, TimeSpan Elapsed, string Directory);

/// <summary>Writes a whole bundle to disk: <c>world.json</c> + <c>chunks/&lt;cx&gt;_&lt;cz&gt;.bin</c> (README §4).</summary>
public static class BundleWriter
{
    public static string ChunkFileName(int cx, int cz) => $"{cx}_{cz}.bin";

    public static BakeReport WriteAll(WorldPlan plan, string directory, bool parallel = true)
    {
        string chunkDir = Path.Combine(directory, "chunks");
        Directory.CreateDirectory(chunkDir);
        int side = plan.Grid.ChunksPerSide;
        long bytes = 0;
        var index = new ChunkIndexEntry[side * side];
        long t0 = Stopwatch.GetTimestamp();

        void One(int k)
        {
            int cx = k % side;
            int cz = k / side;
            ChunkData chunk = WorldGenerator.BakeChunk(plan, cx, cz);
            byte[] data = ChunkCodec.Encode(chunk);
            float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
            foreach (float h in chunk.Heights)
            {
                lo = Math.Min(lo, h);
                hi = Math.Max(hi, h);
            }

            index[k] = new ChunkIndexEntry(cx, cz, data.Length, lo, hi);
            File.WriteAllBytes(Path.Combine(chunkDir, ChunkFileName(cx, cz)), data);
            Interlocked.Add(ref bytes, data.Length);
        }

        if (parallel)
        {
            Parallel.For(0, side * side, One);
        }
        else
        {
            for (int k = 0; k < side * side; k++)
            {
                One(k);
            }
        }

        TimeSpan elapsed = Stopwatch.GetElapsedTime(t0);
        string mapDir = Path.Combine(directory, "map");
        Directory.CreateDirectory(mapDir);
        foreach (string layer in MapLayers.Names)
        {
            File.WriteAllBytes(Path.Combine(mapDir, layer + ".bin"), MapRaster.Encode(MapLayers.Get(plan, layer)));
        }
        WorldManifest m = WorldManifest.From(plan) with
        {
            Stats = [.. WorldManifest.From(plan).Stats, new StageTiming("bake_all", elapsed.TotalMilliseconds)],
            Chunks = index,
        };
        File.WriteAllText(Path.Combine(directory, "world.json"), JsonSerializer.Serialize(m, WorldManifest.Json));
        return new BakeReport(side * side, bytes, elapsed, directory);
    }
}
