using Mmorpg.Asset;

namespace Mmorpg.Terra.Props;

/// <summary>
/// Scatter props from the published ASSET catalogue, read through ASSET's C# reader (README §3.3, decided: one reader, no
/// stopgap parser). Class/biome map to tag queries in a table TERRA owns:
/// <c>class:&lt;class&gt; biome:&lt;biome&gt; use:scatter</c>, grass restricted to <c>grass_density:field</c> tufts (14–44 tris;
/// clumps of 400+ only sparsely, later). Footprint = <c>footprint_m</c>, height = bounds, scale range = the scatter hints.
/// </summary>
public sealed class CatalogueDrivenPropSource : IPropSource
{
    private readonly AssetCatalogue _catalogue;
    private readonly Dictionary<PropQuery, PropChoice[]> _cache = [];

    public CatalogueDrivenPropSource(AssetCatalogue catalogue)
    {
        ArgumentNullException.ThrowIfNull(catalogue);
        _catalogue = catalogue;
    }

    /// <summary>
    /// Version of TERRA's own mapping tables below (class tags, <see cref="Roles"/>, <see cref="ExcludedTags"/>): part of the
    /// identity, so a mapping change gives a new bundle id. Bump it with any change to those tables.
    /// </summary>
    public const int MappingVersion = 2;

    public string Identity => $"catalogue-{_catalogue.Version}-map{MappingVersion}";

    /// <summary>
    /// TERRA's dressing table: role → catalogue tags. D19: RPG/medieval only, so assets tagged <c>style:modern|scifi|toy</c>
    /// and the City Builder / Furniture packs are excluded. (ASSET's <c>style:fantasy</c> marks 30 assets, nearly all weapons;
    /// the kits carry no style tag, so "fantasy only" is applied as "no other style".) <c>Id</c> narrows a role inside a kit
    /// where ASSET has no finer tag (the campfire).
    /// </summary>
    private static readonly Dictionary<string, (string[] Tags, string[] NotClass, string Id)> Roles = BuildRoles();

    private static Dictionary<string, (string[] Tags, string[] NotClass, string Id)> BuildRoles()
    {
        var r = new Dictionary<string, (string[] Tags, string[] NotClass, string Id)>(StringComparer.Ordinal);
        foreach (string b in DressingRoles.Buildings)
        {
            r[b] = (["class:building", b], [], null);
        }

        r["street"] = (["kit:street"], ["class:building"], null);
        r["camp"] = (["kit:camp"], ["class:building"], null);
        r["campfire"] = (["kit:camp"], [], "campfire");
        r["ruin_wall"] = (["kit:ruin", "class:wall_broken"], [], null);
        r["ruin_pillar"] = (["kit:ruin", "class:pillar"], [], null);
        r["ruin_floor"] = (["kit:ruin", "class:floor_dirt"], [], null);
        r["ruin_debris"] = (["kit:ruin", "class:debris"], [], null);
        r["lair_loot"] = (["kit:lair", "class:loot"], [], null);
        r["lair_mine"] = (["kit:lair", "class:mine"], [], null);
        r["lair_rock"] = (["kit:lair", "class:rock"], [], null);
        r["lair_tree"] = (["kit:lair", "class:tree"], [], null);
        r["lair_debris"] = (["kit:lair", "class:debris"], [], null);
        return r;
    }

    // D19 + ASSET's own exclusions (revision 7: City Builder, Furniture, Space).
    private static readonly string[] ExcludedTags = ["style:modern", "style:scifi", "style:toy", "pack:city", "pack:furniture", "pack:space"];

    private readonly Dictionary<string, PropChoice[]> _dressCache = new(StringComparer.Ordinal);

    public IReadOnlyList<PropChoice> Dressing(string role)
    {
        lock (_dressCache)
        {
            if (_dressCache.TryGetValue(role, out PropChoice[] hit))
            {
                return hit;
            }

            var result = new List<PropChoice>();
            if (Roles.TryGetValue(role, out (string[] Tags, string[] NotClass, string Id) spec))
            {
                foreach (CatalogueAsset a in _catalogue.Query(new AssetQuery { Kind = AssetKind.Prop, Tags = [.. spec.Tags] }))
                {
                    if (a.Bounds is not Aabb b || a.FootprintM <= 0 || a.Tags.Any(t => ExcludedTags.Contains(t) || spec.NotClass.Contains(t))
                        || (spec.Id != null && !a.Id.Contains(spec.Id, StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    result.Add(Choice(a, b));
                }
            }

            PropChoice[] arr = [.. result.OrderBy(c => c.AssetId, StringComparer.Ordinal)];
            _dressCache[role] = arr;
            return arr;
        }
    }

    private static PropChoice Choice(CatalogueAsset a, Aabb b)
    {
        string variant = "", hue = "", lightness = "";
        foreach (string t in a.Tags)
        {
            if (t.StartsWith("variant:", StringComparison.Ordinal))
            {
                variant = t["variant:".Length..];
            }
            else if (t.StartsWith("hue:", StringComparison.Ordinal))
            {
                hue = t["hue:".Length..];
            }
            else if (t.StartsWith("lightness:", StringComparison.Ordinal))
            {
                lightness = t["lightness:".Length..];
            }
        }

        string model = variant.Length > 0 && a.Id.EndsWith("." + variant, StringComparison.Ordinal) ? a.Id[..^(variant.Length + 1)] : a.Id;
        ScatterHints h = a.Scatter;
        return new PropChoice(a.Id, model, variant, 1, a.FootprintM, b.SizeY, h?.ScaleMin ?? 1, h?.ScaleMax ?? 1, hue, lightness);
    }

    public IReadOnlyList<PropChoice> Query(in PropQuery q)
    {
        lock (_cache)
        {
            if (_cache.TryGetValue(q, out PropChoice[] hit))
            {
                return hit;
            }

            string cls = q.Class switch
            {
                ScatterClass.Tree or ScatterClass.TreeAncient => "class:tree",
                ScatterClass.Sapling => "class:sapling",
                ScatterClass.Rock => "class:rock",
                ScatterClass.Bush => "class:bush",
                ScatterClass.Log => "class:log",
                ScatterClass.WaterPlant => "class:water_plant",
                ScatterClass.Flower => "class:flower",
                ScatterClass.Mushroom => "class:mushroom",
                ScatterClass.Grass => "class:grass",
                _ => throw new ArgumentOutOfRangeException(nameof(q), q.Class, "not a scatter class (dressing goes through Dressing(role))"),
            };
            var tags = new List<string> { cls, $"biome:{q.Biome}", "use:scatter" };
            if (q.Class == ScatterClass.Grass)
            {
                tags.Add("grass_density:field");
            }
            else if (q.Class == ScatterClass.TreeAncient)
            {
                tags.Add("size:ancient"); // ASSET revision 32: derived ×2.6 trees, 8–13 m
            }

            var result = new List<PropChoice>();
            foreach (CatalogueAsset a in _catalogue.Query(new AssetQuery { Kind = AssetKind.Prop, Tags = tags }))
            {
                if (a.Bounds is not Aabb b || a.FootprintM <= 0)
                {
                    continue; // no measured extent: cannot be spaced
                }

                if (q.Class == ScatterClass.Tree && a.Tags.Contains("size:ancient"))
                {
                    continue; // giants are their own class (spacing, rarity, priority)
                }

                result.Add(Choice(a, b));
            }

            PropChoice[] arr = [.. result];
            _cache[q] = arr;
            return arr;
        }
    }
}
