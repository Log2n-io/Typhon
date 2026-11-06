using System.Text.Json;
using System.Text.Json.Serialization;
using Mmorpg.Terra.Params;
using Mmorpg.Terra.Plan;

namespace Mmorpg.Terra.Bundle;

/// <summary>A surface id's meaning and editor colour.</summary>
public sealed record SurfaceInfo(int Id, string Name, string Color);

/// <summary>A river polyline in world.json: flat <c>[x, z, …]</c> points (double), per-point width and water surface.</summary>
public sealed record RiverInfo(double[] Points, double[] Width, double[] Surface, string End);

/// <summary>A POI in world.json (layer 5).</summary>
public sealed record PoiInfo(int Id, string Type, double X, double Z, double Radius, double PadHeight);

/// <summary>A road in world.json (layer 6): flat [x, z, …] points, bed height and bridge flag per point.</summary>
public sealed record RoadInfo(double[] Points, double[] Height, bool[] Bridge, int From, int To, bool Spur);

/// <summary>A lake in world.json.</summary>
public sealed record LakeInfo(int Id, double Level, int Cells, double MaxDepth);

/// <summary>One chunk of a fully baked bundle (README §4.1): size, and height range for culling before load.</summary>
public sealed record ChunkIndexEntry(int Cx, int Cz, int Bytes, float MinHeight, float MaxHeight);

/// <summary>Per-stage timing, milliseconds.</summary>
public sealed record StageTiming(string Stage, double Ms);

/// <summary>A zone id (layer 7), as chunks never store it: it drives scatter and the ground colour.</summary>
public sealed record ZoneInfo(int Id, string Name);

/// <summary>An entry of the global asset table: instances store its index.</summary>
public sealed record AssetInfo(int Index, string Id, string Class, double Footprint, double Height);

/// <summary><c>world.json</c> (README §4.1). Snake-case on the wire.</summary>
public sealed record WorldManifest
{
    public const int CurrentSchema = 1;

    public int Schema { get; init; } = CurrentSchema;

    public string GeneratorVersion { get; init; } = WorldPlan.GeneratorVersion;

    public string BundleId { get; init; }

    /// <summary>
    /// Identity of the generator BUILD (module version id of Mmorpg.Terra). Clients append it to chunk and map URLs, so an
    /// immutable HTTP cache can never mix bytes from two builds of the generator (review B7). Not part of the bundle id.
    /// </summary>
    public string Build { get; init; } = typeof(WorldManifest).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..12];

    /// <summary>Decimal string: a 64-bit seed does not survive a JS number.</summary>
    public string Seed { get; init; }

    public WorldParams Params { get; init; }

    public double SizeM { get; init; }

    public double SpacingM { get; init; }

    public int CellsPerChunk { get; init; }

    public int ChunksPerSide { get; init; }

    public double OriginM { get; init; }

    public double SeaLevelM { get; init; }

    public SurfaceInfo[] Surfaces { get; init; } = [];

    public ZoneInfo[] Zones { get; init; } = [];

    /// <summary>Prop source identity (<c>placeholder-1</c>, <c>catalogue-23</c>): part of the bundle id.</summary>
    public string PropSource { get; init; }

    /// <summary>Global asset table: index → asset (README §4.1).</summary>
    public AssetInfo[] Assets { get; init; } = [];

    public StageTiming[] Stats { get; init; } = [];

    public RiverInfo[] Rivers { get; init; } = [];

    public LakeInfo[] Lakes { get; init; } = [];

    public PoiInfo[] Pois { get; init; } = [];

    public RoadInfo[] Roads { get; init; } = [];

    public string[] MapLayers { get; init; } = [];

    /// <summary>Only in a fully baked bundle (BundleWriter); absent from the dev host's lazy manifest.</summary>
    public ChunkIndexEntry[] Chunks { get; init; }

    /// <summary>Read-only after construction (R5): a shared mutable options object is a mutable static.</summary>
    public static readonly JsonSerializerOptions Json = CreateJson();

    private static JsonSerializerOptions CreateJson()
    {
        var o = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = true,
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        };
        o.MakeReadOnly();
        return o;
    }

    private static double[] Interleave(double[] x, double[] z)
    {
        var r = new double[x.Length * 2];
        for (int k = 0; k < x.Length; k++)
        {
            r[2 * k] = x[k];
            r[2 * k + 1] = z[k];
        }

        return r;
    }

    public static WorldManifest From(WorldPlan plan) => new()
    {
        BundleId = plan.BundleId,
        Seed = plan.Seed.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Params = plan.Params,
        SizeM = plan.Grid.SizeM,
        SpacingM = plan.Grid.SpacingM,
        CellsPerChunk = plan.Grid.CellsPerChunk,
        ChunksPerSide = plan.Grid.ChunksPerSide,
        OriginM = plan.Grid.OriginM,
        SeaLevelM = 0,
        Surfaces = [.. Bake.Surfaces.Table],
        Zones = [.. Enum.GetValues<Bake.Zone>().Select(z => new ZoneInfo((int)z, z.ToString().ToLowerInvariant()))],
        PropSource = plan.PropSource,
        Assets = [.. plan.AssetInfo().Select((a, k) => new AssetInfo(k, a.Id, a.Class, a.FootprintM, a.HeightM))],
        Stats = [.. plan.Timings.Select(t => new StageTiming(t.Stage, t.Ms))],
        Rivers = [.. plan.Water.Rivers.Select(r => new RiverInfo(Interleave(r.X, r.Z), r.Width, r.S, r.End.ToString().ToLowerInvariant()))],
        Lakes = [.. plan.Water.Lakes.Select(l => new LakeInfo(l.Id, l.LevelM, l.Cells, l.MaxDepthM))],
        Pois = [.. plan.Pois.Select(q => new PoiInfo(q.Id, q.Type.ToString().ToLowerInvariant(), q.X, q.Z, q.RadiusM, q.PadHeightM))],
        Roads = [.. plan.Roads.Roads.Select(r => new RoadInfo(Interleave(r.X, r.Z), r.H, r.Bridge, r.From, r.To, r.Spur))],
        MapLayers = [.. Bundle.MapLayers.Names],
    };
}
