namespace Mmorpg.Dungn.Params;

/// <summary>
/// Generation parameters (README §6.1 <c>/params/schema</c>). Part of the bundle identity: every field changes the
/// bytes.
/// </summary>
public sealed record DungeonParams
{
    public static readonly string[] Presets = ["fixed3", "small", "medium", "large"];

    public static readonly string[] Themes = ["keep", "mine", "quarters", "cave"];

    /// <summary>
    /// A theme's fallback for the slots its own set lacks (catalogue 54's cave set has walls and joints only: floors, openings,
    /// stairs, ceilings, pillars and dressing come from the mine). Never for diagonal walls or pit edges (a stone piece in a
    /// rock cave reads wrong: the feature is skipped instead).
    /// </summary>
    public static string FallbackTheme(string theme) => theme == "cave" ? "mine" : null;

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

    /// <summary>
    /// Chance in [0, 1] that an outer corner of a room (both its outer sides against nothing, no opening there) is chamfered:
    /// a 45° wall across the corner cell, pillars at its two 135° joints. Needs a diagonal wall piece in the theme (catalogue
    /// 68+, <c>use:wall_diagonal</c>); without one, no corner is chamfered.
    /// </summary>
    public double Chamfers { get; init; } = 0.3;

    /// <summary>
    /// Chance in [0, 1] that a room holding a free 4 × 4 block gets a 2 × 2 pit, with a pit room one level down and an open stair
    /// back up (mmo-main option (a)). Needs pit-edge pieces in the theme (catalogue 67+).
    /// </summary>
    public double Pits { get; init; } = 0.25;

    /// <summary>Chance in [0, 1] that a room gets one broken ceiling tile (rubble below; a light shaft or a dark cap above).</summary>
    public double BrokenCeilings { get; init; } = 0.3;

    /// <summary>Colour variant of variant-coloured pieces (the cave rock, catalogue variant:colorN): 0 = chosen by the seed, else N.</summary>
    public int Variant { get; init; }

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

        if (!(Chamfers >= 0 && Chamfers <= 1))
        {
            throw new ArgumentException($"chamfers {Chamfers} outside [0, 1]");
        }

        if (!(Pits >= 0 && Pits <= 1))
        {
            throw new ArgumentException($"pits {Pits} outside [0, 1]");
        }

        if (Variant < 0 || Variant > 16)
        {
            throw new ArgumentException($"variant {Variant} outside [0, 16]");
        }

        if (!(BrokenCeilings >= 0 && BrokenCeilings <= 1))
        {
            throw new ArgumentException($"broken_ceilings {BrokenCeilings} outside [0, 1]");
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
        new("chamfers", "number", "raster", 0.3, [], "Chance that a free outer room corner gets a 45° diagonal wall (needs a diagonal wall piece)", 0, 1, 0.1),
        new("pits", "number", "layout", 0.25, [], "Chance that a room with a free 4 × 4 block gets a pit, with a room below and a stair back up", 0, 1, 0.05),
        new("variant", "number", "tiles", 0, [], "Colour variant of variant-coloured pieces (cave rock): 0 = by seed", 0, 8, 1),
        new("broken_ceilings", "number", "tiles", 0.3, [], "Chance that a room gets one broken ceiling tile (rubble below, light shaft or dark cap)", 0, 1, 0.1),
        new("theme", "enum", "tiles", "keep", DungeonParams.Themes, "Theme tag for tile and dressing queries"),
        new("tiles", "enum", "tiles", "placeholder", DungeonParams.TileSources, "placeholder boxes, or the Dungeon Pack kit (ASSET catalogue)"),
    ];
}
