using System.Text.Json;

namespace Mmorpg.Dungn.Bundle;

/// <summary>Bundle folder (README §4): <c>dungeon.json</c>, <c>tiles.bin</c>, <c>walk.bin</c>, plus <c>stats.json</c> (not identity).</summary>
public static class BundleIo
{
    public const string ManifestFile = "dungeon.json";
    public const string TilesFile = "tiles.bin";
    public const string WalkFile = "walk.bin";
    public const string StatsFile = "stats.json";

    public static void WriteFolder(string dir, GenerationResult r)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, ManifestFile), r.ManifestBytes);
        File.WriteAllBytes(Path.Combine(dir, TilesFile), r.TilesBin);
        File.WriteAllBytes(Path.Combine(dir, WalkFile), r.WalkBin);
        var stats = new
        {
            bundle_id = r.Manifest.BundleId,
            total_ms = r.TotalMs,
            stages = r.Stats,
            pieces = r.PieceCount,
            issues = r.Issues,
            gaps = r.Gaps,
        };
        File.WriteAllBytes(Path.Combine(dir, StatsFile), JsonSerializer.SerializeToUtf8Bytes(stats, DungeonManifest.Json));
    }
}
