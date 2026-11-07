namespace Mmorpg.Terra.Props;

/// <summary>
/// Scatter classes. The value is the instance's class byte and seeds its hashes, so new classes are APPENDED (existing
/// worlds keep their candidates); footprint priority is <see cref="ScatterClasses.Rank"/>, not the value.
/// </summary>
public enum ScatterClass : byte
{
    Tree = 0,
    Rock = 1,
    Log = 2,
    Bush = 3,
    WaterPlant = 4,
    Flower = 5,
    Mushroom = 6,
    Grass = 7,
    TreeAncient = 8,
    Sapling = 9,

    /// <summary>Pebble patches (catalogue 41, 1–1.6 m, walk-through): ground detail on shores, rock fields and meadows.</summary>
    Pebbles = 10,

    /// <summary>Dressing (layer 8b), not scattered: Hex buildings of towns and fortresses.</summary>
    Building = 11,

    /// <summary>Dressing (layer 8b), not scattered: street clutter and the lair / ruin / camp kits.</summary>
    Dressing = 12,
}

public static class ScatterClasses
{
    /// <summary>Scattered classes (values 0..Count−1); the dressing classes follow them.</summary>
    public const int Count = 11;

    /// <summary>Every class value an instance can carry (scatter + dressing); the instance flags hold it in bits 0–3.</summary>
    public const int AllCount = 13;

    /// <summary>
    /// Footprint priority per class value (README §3.2): a lower rank wins conflicts. Ancient trees first (a giant is never
    /// displaced by an ordinary tree), saplings after bushes (regrowth fills what the canopy leaves).
    /// </summary>
    public static readonly int[] Rank = [1, 2, 3, 4, 6, 7, 8, 9, 0, 5, 10];
}

/// <summary>"Props for class tree, biome temperate" (README §3.3). Biome is a catalogue biome key (temperate, boreal, swamp, arid, alpine).</summary>
public readonly record struct PropQuery(ScatterClass Class, string Biome);

/// <summary>
/// One asset a query may place. <see cref="Model"/> groups colour variants of one shape (TERRA picks the variant, README
/// §3.3); <see cref="Variant"/> is the <c>variant:</c> tag value or "" when the asset has none; <see cref="Hue"/> /
/// <see cref="Lightness"/> are ASSET's measured colour semantics (revision 31: <c>hue:</c>, <c>lightness:</c>), "" when absent.
/// </summary>
public readonly record struct PropChoice(
    string AssetId,
    string Model,
    string Variant,
    double Weight,
    double FootprintRadiusM,
    double HeightM,
    double ScaleMin,
    double ScaleMax,
    string Hue = "",
    string Lightness = "",
    double MinXM = 0,
    double MinZM = 0,
    double MaxXM = 0,
    double MaxZM = 0);

/// <summary>Where scatter props come from. <see cref="Identity"/> enters the bundle id (catalogue version, D15).</summary>
public interface IPropSource
{
    string Identity { get; }

    IReadOnlyList<PropChoice> Query(in PropQuery q);

    /// <summary>
    /// Assets of a dressing role (<see cref="DressingRoles"/>): <c>building:home</c>, <c>street</c>, <c>ruin_wall</c>, …
    /// Empty when the source has none (the layout then leaves that slot empty).
    /// </summary>
    IReadOnlyList<PropChoice> Dressing(string role) => [];
}

/// <summary>The dressing roles TERRA's layouts ask for (layer 8b). The source maps each to its own query.</summary>
public static class DressingRoles
{
    public static readonly string[] Buildings =
    [
        "building:home", "building:tavern", "building:market", "building:townhall", "building:blacksmith", "building:well",
        "building:church", "building:stables", "building:workshop", "building:mill", "building:tower", "building:castle",
        "building:barracks", "building:archery", "building:tent", "building:bridge_road",
    ];

    public static readonly string[] Props =
    [
        "street", "camp", "campfire", "ruin_wall", "ruin_pillar", "ruin_floor", "ruin_debris", "lair_loot", "lair_mine", "lair_rock",
        "lair_tree", "lair_debris", "lantern", "bench", "fence", "fence_post", "gate", "signpost", "stall",
    ];

    public static bool IsBuilding(string role) => role.StartsWith("building:", StringComparison.Ordinal);

    /// <summary>
    /// Plausible rendered height (metres) per dressing role, against the 2.2 m reference mannequin: a
    /// model outside it is dropped from the role, so a mis-scaled asset never reaches a town (mmo-main, 2026-11-07: a street
    /// table at door-lintel height). Buildings are not bounded here.
    /// </summary>
    public static (double Min, double Max) HeightRange(string role) => role switch
    {
        "street" or "camp" => (0.2, 3.4), // a merchant cart with its canopy is 3.3 m (catalogue 46)
        "lantern" => (0.5, 4.5),
        "fence" or "fence_post" => (1.0, 3.0),
        "gate" => (2.0, 5.0),
        "signpost" => (1.5, 3.5),
        "bench" => (0.3, 1.4),
        "stall" => (1.5, 4.0), // catalogue 62 market stalls (awning included)
        "campfire" => (0.1, 1.5),
        "ruin_wall" or "ruin_pillar" => (1.0, 6.0),
        "ruin_floor" => (0.0, 0.6),
        "ruin_debris" or "lair_debris" => (0.1, 4.0),
        "lair_loot" => (0.05, 2.0),
        "lair_mine" => (0.3, 4.0),
        "lair_rock" => (0.3, 6.0),
        "lair_tree" => (2.0, 14.0),
        _ => (0.0, double.PositiveInfinity),
    };
}

/// <summary>Boxes sized per class: what tests and offline runs use, and what M0–M3 ran on. No catalogue needed.</summary>
public sealed class PlaceholderPropSource : IPropSource
{
    public static readonly PlaceholderPropSource Instance = new();

    public string Identity => "placeholder-1";

    public IReadOnlyList<PropChoice> Query(in PropQuery q) => q.Class switch
    {
        ScatterClass.Tree when q.Biome is not ("arid" or "alpine") => Box("tree", 1.9, 5.5, 0.85, 1.2),
        ScatterClass.Tree => [],
        ScatterClass.Rock => Box("rock", 1.1, 1.2, 0.8, 1.3),
        ScatterClass.Bush => Box("bush", 0.8, 0.9, 0.8, 1.3),
        ScatterClass.Log when q.Biome is "temperate" or "boreal" or "swamp" => Box("log", 1.2, 0.5, 0.8, 1.2),
        ScatterClass.WaterPlant when q.Biome is "temperate" or "swamp" => Box("water_plant", 0.5, 0.6, 0.8, 1.2),
        ScatterClass.Flower when q.Biome is "temperate" or "boreal" => Box("flower", 0.15, 0.4, 0.8, 1.3),
        ScatterClass.Mushroom when q.Biome is "temperate" or "boreal" or "swamp" => Box("mushroom", 0.15, 0.2, 0.7, 1.4),
        ScatterClass.TreeAncient when q.Biome is "temperate" or "swamp" => Box("tree_ancient", 5, 11, 0.9, 1.1),
        ScatterClass.Sapling when q.Biome is "temperate" or "boreal" or "swamp" => Box("sapling", 0.7, 1.2, 0.85, 1.15),
        ScatterClass.Log or ScatterClass.WaterPlant or ScatterClass.Flower or ScatterClass.Mushroom or ScatterClass.TreeAncient or ScatterClass.Sapling => [],
        ScatterClass.Grass => Box("grass", 0.2, 0.7, 0.8, 1.2),
        ScatterClass.Pebbles => Box("pebbles", 0.6, 0.2, 0.8, 1.2),
        _ => throw new ArgumentOutOfRangeException(nameof(q), q.Class, "not a scatter class (dressing goes through Dressing(role))"),
    };

    private static PropChoice[] Box(string name, double fp, double h, double smin, double smax)
        => [new("placeholder." + name, "placeholder." + name, "", 1, fp, h, smin, smax)];

    /// <summary>One box per role: buildings 4–6 m radius, the rest prop-sized. Enough for the layout and its tests.</summary>
    public IReadOnlyList<PropChoice> Dressing(string role)
    {
        string id = "placeholder." + role.Replace(':', '_');
        (double fp, double h) = role switch
        {
            "building:well" => (2.5, 4.0),
            "building:home" => (4.0, 7.0),
            "building:tower" => (4.5, 16.0),
            "building:castle" => (9.0, 15.0),
            "building:tent" => (5.5, 6.0),
            _ when DressingRoles.IsBuilding(role) => (6.0, 9.0),
            "ruin_wall" => (2.0, 3.0),
            "ruin_pillar" => (0.8, 4.0),
            "fence" => (2.0, 2.0),
            "fence_post" => (0.35, 2.2),
            "gate" => (2.0, 3.0),
            "signpost" => (1.0, 2.5),
            "stall" => (1.6, 2.8),
            "ruin_floor" => (2.0, 0.1),
            "lair_rock" => (1.2, 1.4),
            "lair_tree" => (1.5, 5.0),
            _ => (0.6, 0.8),
        };
        return [new(id, id, "", 1, fp, h, 1, 1)];
    }
}
