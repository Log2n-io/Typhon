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
    /// Version of TERRA's own mapping tables below (class tags, <see cref="Roles"/>, <see cref="FantasyStyle"/>): part of the
    /// identity, so a mapping change gives a new bundle id. Bump it with any change to those tables.
    /// </summary>
    public const int MappingVersion = 12;

    public string Identity => $"catalogue-{_catalogue.Version}-map{MappingVersion}";

    /// <summary>
    /// TERRA's dressing table: role → catalogue tags. D19: RPG/medieval only, so every dressing asset must carry
    /// <c>style:fantasy</c> (<see cref="FantasyStyle"/>; ASSET tags every curated id with one style since catalogue 42).
    /// <c>Id</c> narrows a role inside a kit where ASSET has no finer tag (the campfire, the road bridges).
    /// </summary>
    private static readonly Dictionary<string, (string[] Tags, string[] NotClass, string Id)> Roles = BuildRoles();

    private static Dictionary<string, (string[] Tags, string[] NotClass, string Id)> BuildRoles()
    {
        var r = new Dictionary<string, (string[] Tags, string[] NotClass, string Id)>(StringComparer.Ordinal);
        foreach (string b in DressingRoles.Buildings)
        {
            r[b] = (["class:building", b], [], null);
        }

        // Street clutter only: the street kit's fences, gates, lanterns and benches have roles of their own.
        // Road bridges (catalogue 42): ASSET tags no building role on them; the "_road." in the id names the road pieces.
        r["building:bridge_road"] = (["class:building"], [], "_road.");
        r["street"] = (["kit:street"],
            ["class:building", "class:fence", "class:gate", "class:lantern", "class:bench", "class:signpost", "class:stall"], null);
        r["stall"] = (["kit:street", "class:stall"], [], null); // catalogue 62 market stalls: front +z faces the street (placement pending)
        r["fence"] = (["kit:street", "class:fence"], [], "fence"); // 4 m panels (the ids say "fence"); posts below
        r["fence_post"] = (["kit:street", "class:fence"], [], "pillar");
        r["gate"] = (["kit:street", "class:gate"], [], null);
        r["signpost"] = (["kit:street", "class:signpost"], [], "sign_");
        r["lantern"] = (["kit:street", "class:lantern"], [], null);
        r["bench"] = (["kit:street", "class:bench"], [], null);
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

    /// <summary>D19: dressing is RPG/medieval only. Since catalogue 42 every curated id carries exactly one <c>style:</c> tag.</summary>
    private const string FantasyStyle = "style:fantasy";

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
                    if (a.Bounds is not Aabb b || a.FootprintM <= 0 || !a.Tags.Contains(FantasyStyle) || a.Tags.Any(t => spec.NotClass.Contains(t))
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

    /// <summary>
    /// Pick weights of the derived variety forms (catalogue 51, ASSET revision 42) against 1 for a plain model: dead snags
    /// (<c>form:snag</c>) about 5 % of a stand, leaning trees (<c>form:lean</c>) about 10 %, fallen trunks
    /// (<c>form:fallen</c>) half a plain log. Equal weights would make a third of every forest dead and another third leaning
    /// (7 snags + 7 leans beside 7 plain trees). The <c>form:</c> tags exist since catalogue 53.
    /// </summary>
    internal const double SnagWeight = 0.06, LeanWeight = 0.12, FallenWeight = 0.5;

    internal static double VarietyWeight(CatalogueAsset a) =>
        a.Tags.Contains("form:snag") ? SnagWeight
        : a.Tags.Contains("form:lean") ? LeanWeight
        : a.Tags.Contains("form:fallen") ? FallenWeight
        : 1;

    /// <summary>
    /// Whether the BAKED scatter may place this asset. <c>tint:ground</c> models (catalogue 56: neutral grey, ASSET_FORMAT §7)
    /// only read right multiplied by the ground colour, which the client's near-camera layer does (README §7.1 item 4b) and
    /// the baked scatter does not: placed here they would draw untinted grey.
    /// </summary>
    internal static bool BakedScatterEligible(CatalogueAsset a) => !a.Tags.Contains("tint:ground");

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
        return new PropChoice(a.Id, model, variant, VarietyWeight(a), a.FootprintM, b.SizeY, h?.ScaleMin ?? 1, h?.ScaleMax ?? 1, hue, lightness, b.MinX, b.MinZ,
            b.MaxX, b.MaxZ);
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
                ScatterClass.Pebbles => "class:pebbles",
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

                if (!BakedScatterEligible(a))
                {
                    continue;
                }

                result.Add(Choice(a, b));
            }

            PropChoice[] arr = [.. result];
            _cache[q] = arr;
            return arr;
        }
    }
}
