namespace Mmorpg.Dungn.Params;

/// <summary>
/// Generation parameters (README §6.1 <c>/params/schema</c>). Part of the bundle identity: every field changes the
/// bytes.
/// </summary>
public sealed record DungeonParams
{
    public static readonly string[] Presets = ["fixed3", "small", "medium", "large"];

    public static readonly string[] Themes = ["keep", "mine", "quarters"];

    public static readonly string[] TileSources = ["placeholder", "kit"];

    /// <summary>
    /// Size preset: <c>fixed3</c> = the M0 hand-made 3-room layout; <c>small</c> / <c>medium</c> / <c>large</c> = generated
    /// mission graphs (<see cref="Graph.GraphPreset"/>).
    /// </summary>
    public string Preset { get; init; } = "fixed3";

    /// <summary>Theme tag passed to the tile source and the dressing recipes.</summary>
    public string Theme { get; init; } = "keep";

    /// <summary>
    /// Layout compactness in [0, 1]: 0 = the loose M2 layout (first fitting position, corridors 0–3 cells);
    /// 1 = shortest corridors and, among up to 16 fitting positions, the one that grows the bounding box least.
    /// </summary>
    public double Compactness { get; init; }

    /// <summary>
    /// Chance in [0, 1] that two touching spaces with no opening between them get a window (room–room or room–corridor;
    /// never a secret or stair room, never corridor–corridor). See-through, not passable.
    /// </summary>
    public double Windows { get; init; } = 0.5;

    /// <summary>Pieces: <c>placeholder</c> boxes, or the Dungeon Pack <c>kit</c> through the ASSET catalogue (its version joins the bundle identity).</summary>
    public string Tiles { get; init; } = "placeholder";

    public void Validate()
    {
        if (Array.IndexOf(Presets, Preset) < 0)
        {
            throw new ArgumentException($"preset '{Preset}' unknown; one of {string.Join(", ", Presets)}");
        }

        if (Array.IndexOf(Themes, Theme) < 0)
        {
            throw new ArgumentException($"theme '{Theme}' unknown; one of {string.Join(", ", Themes)}");
        }

        if (Array.IndexOf(TileSources, Tiles) < 0)
        {
            throw new ArgumentException($"tiles '{Tiles}' unknown; one of {string.Join(", ", TileSources)}");
        }

        if (!(Compactness >= 0 && Compactness <= 1))
        {
            throw new ArgumentException($"compactness {Compactness} outside [0, 1]");
        }

        if (!(Windows >= 0 && Windows <= 1))
        {
            throw new ArgumentException($"windows {Windows} outside [0, 1]");
        }
    }
}

public sealed record ParamField(string Name, string Type, string Stage, object Default, IReadOnlyList<string> Options, string Help, double Min = 0, double Max = 0, double Step = 0);

public static class ParamSchema
{
    public static IReadOnlyList<ParamField> All() =>
    [
        new("preset", "enum", "graph", "fixed3", DungeonParams.Presets, "Size preset: fixed3 (hand-made layout) or a generated graph size"),
        new("compactness", "number", "layout", 0.0, [], "0 = loose (M2), 1 = tight: shorter corridors, least bounding-box growth", 0, 1, 0.25),
        new("windows", "number", "layout", 0.5, [], "Chance of a window between touching spaces with no opening (room–room, room–corridor)", 0, 1, 0.1),
        new("theme", "enum", "tiles", "keep", DungeonParams.Themes, "Theme tag for tile and dressing queries"),
        new("tiles", "enum", "tiles", "placeholder", DungeonParams.TileSources, "placeholder boxes, or the Dungeon Pack kit (ASSET catalogue)"),
    ];
}
