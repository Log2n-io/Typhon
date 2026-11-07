using Mmorpg.Dungn.Layout;

namespace Mmorpg.Dungn.Dress;

public enum Placement : byte
{
    /// <summary>Back against a wall, front into the room.</summary>
    Wall,

    /// <summary>Free-standing, with a 0.5 m clearance ring.</summary>
    Centre,
}

/// <summary>One line of a recipe: <see cref="Class"/> is the ASSET <c>class:</c> the tile source resolves.</summary>
public sealed record RecipeItem(string Class, int Min, int Max, Placement Place, bool Loot = false);

/// <summary>
/// Dressing recipes per room role and theme (README §3.5). Data, moved to CODEX later. A theme entry replaces the
/// default recipe of that role; roles without a recipe (corridor, stair, exit) get wall lights only.
/// </summary>
public static class Recipes
{
    private static readonly Dictionary<RoomRole, RecipeItem[]> Default = new()
    {
        [RoomRole.Entrance] = [new("barrel", 1, 2, Placement.Wall), new("crate", 0, 1, Placement.Wall), new("clutter", 1, 2, Placement.Wall)],
        [RoomRole.Guard] = [new("table", 1, 1, Placement.Centre), new("chair", 1, 2, Placement.Centre), new("barrel", 1, 2, Placement.Wall),
            new("crate", 0, 1, Placement.Wall), new("clutter", 1, 2, Placement.Wall)],
        [RoomRole.Storage] = [new("crate", 2, 4, Placement.Wall), new("barrel", 2, 4, Placement.Wall), new("keg", 0, 1, Placement.Wall),
            new("clutter", 1, 3, Placement.Wall)],
        [RoomRole.Quarters] = [new("bed", 2, 3, Placement.Wall), new("trunk", 1, 2, Placement.Wall), new("table", 0, 1, Placement.Centre),
            new("chair", 0, 2, Placement.Centre), new("clutter", 0, 1, Placement.Wall)],
        [RoomRole.Library] = [new("bookcase", 2, 5, Placement.Wall), new("table_long", 0, 1, Placement.Centre), new("candles", 1, 2, Placement.Centre)],
        [RoomRole.Treasure] = [new("chest", 1, 2, Placement.Wall, Loot: true), new("coins", 1, 2, Placement.Centre)],
        [RoomRole.Shrine] = [new("pillar", 2, 2, Placement.Centre), new("candles", 2, 3, Placement.Centre)],
        [RoomRole.Boss] = [new("chest_large", 1, 1, Placement.Wall, Loot: true), new("pillar", 2, 4, Placement.Centre), new("barrel", 0, 2, Placement.Wall),
            new("clutter", 1, 2, Placement.Wall)],
        [RoomRole.Secret] = [new("chest", 1, 1, Placement.Wall, Loot: true), new("coins", 1, 2, Placement.Centre)],
    };

    private static readonly Dictionary<(string Theme, RoomRole Role), RecipeItem[]> Themed = new()
    {
        [("mine", RoomRole.Entrance)] = [new("pickaxes", 1, 1, Placement.Wall), new("crate", 1, 2, Placement.Wall), new("clutter", 1, 2, Placement.Wall)],
        [("mine", RoomRole.Guard)] = [new("rocks_gold", 1, 2, Placement.Centre), new("pickaxes", 0, 1, Placement.Wall), new("barrel", 0, 1, Placement.Wall),
            new("clutter", 1, 2, Placement.Wall)],
        [("mine", RoomRole.Storage)] = [new("crate", 2, 4, Placement.Wall), new("rocks_gold", 1, 2, Placement.Centre), new("clutter", 1, 2, Placement.Wall)],
        [("quarters", RoomRole.Guard)] = [new("table", 1, 1, Placement.Centre), new("chair", 2, 3, Placement.Centre), new("keg", 0, 1, Placement.Wall)],
        [("quarters", RoomRole.Storage)] = [new("keg", 1, 2, Placement.Wall), new("barrel", 2, 3, Placement.Wall)],
    };

    public static IReadOnlyList<RecipeItem> For(string theme, RoomRole role) =>
        Themed.TryGetValue((theme, role), out RecipeItem[] t) ? t : Default.TryGetValue(role, out RecipeItem[] d) ? d : [];

    /// <summary>Wall lights: one torch on roughly every <c>TorchEvery</c>-th wall edge of every room, corridors included.</summary>
    public const int TorchEvery = 3;

    /// <summary>No hashed torch within this distance of another (m): no clusters.</summary>
    public const double TorchMinGapM = 3.0;

    /// <summary>Every wall edge has a torch within this distance (m): long walls never go dark.</summary>
    public const double TorchCoverM = 7.0;

    /// <summary>Roles that get a banner or a shield on a wall.</summary>
    public static bool HasBanners(RoomRole role) => role is RoomRole.Guard or RoomRole.Boss or RoomRole.Entrance;
}
