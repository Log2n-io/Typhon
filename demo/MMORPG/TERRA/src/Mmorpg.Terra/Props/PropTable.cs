namespace Mmorpg.Terra.Props;

/// <summary>One shape of a (class, biome) slot and its colour variants as global asset indices.</summary>
/// <remarks>
/// MinX..MaxZ: the model's local XZ bounding box, the union over its variants (metres, unscaled; all 0 when the source has no
/// bounds). Building contact shade follows it, oriented by the instance yaw.
/// </remarks>
internal sealed record PropModel(string Model, double Weight, double FootprintM, double HeightM, double ScaleMin, double ScaleMax,
    IReadOnlyDictionary<string, ushort> Variants, ushort Fallback, double MinX = 0, double MinZ = 0, double MaxX = 0, double MaxZ = 0);

/// <summary>
/// The props a plan can scatter, resolved once from the prop source: the global asset table (world.json <c>assets[]</c>,
/// ordinal id order) and, per (class, catalogue biome), the weighted models. Colour variants are TERRA's choice: a regional
/// palette per biome (<see cref="Palettes"/>), kept in step with TERRA's ground colours.
/// </summary>
internal sealed class PropTable
{
    /// <summary>
    /// TERRA's colour tables, by ASSET's measured hue (revision 31) rather than by colour index: vegetation per catalogue
    /// biome, rocks separately (KayKit rock columns are greys, browns and tans, not leaf colours). A grove takes one DOMINANT
    /// hue from a ~250 m noise; an instance is an ACCENT with probability <c>AccentRate</c> (clumped by the caller), drawn
    /// from the weighted accents. Tuned on screen (mmo-main look notes, 2026-11-06).
    /// </summary>
    internal sealed record Palette(string[] Dominant, (string Hue, double Weight)[] Accents, double AccentRate);

    public static readonly IReadOnlyDictionary<string, Palette> Palettes = new Dictionary<string, Palette>
    {
        ["temperate"] = new(["green", "emerald", "green"],
            [("yellow_green", 0.55), ("autumn_yellow", 0.25), ("autumn_orange", 0.15), ("red", 0.04), ("pink", 0.01)], 0.14),
        ["boreal"] = new(["emerald", "blue_green"], [("green", 0.5), ("autumn_yellow", 0.35), ("autumn_orange", 0.15)], 0.14),
        ["swamp"] = new(["blue_green", "emerald"], [("yellow_green", 0.6), ("green", 0.4)], 0.15),
        ["arid"] = new(["yellow_green", "green"], [("autumn_yellow", 0.5), ("emerald", 0.35), ("autumn_orange", 0.15)], 0.12),
        ["alpine"] = new(["emerald", "blue_green"], [("green", 0.5), ("autumn_yellow", 0.5)], 0.12),
        ["shore"] = new(["yellow_green", "green"], [("autumn_yellow", 0.6), ("emerald", 0.4)], 0.12),
    };

    /// <summary>Rocks: neutral grey matching the terrain's rock tint, warm accents; arid rocks lean warm and sandy.</summary>
    public static readonly IReadOnlyDictionary<string, Palette> RockPalettes = new Dictionary<string, Palette>
    {
        ["temperate"] = new(["grey"], [("warm_grey", 0.5), ("blue_grey", 0.3), ("tan", 0.2)], 0.2),
        ["boreal"] = new(["grey", "blue_grey"], [("warm_grey", 0.6), ("tan", 0.4)], 0.2),
        ["swamp"] = new(["grey"], [("blue_grey", 0.6), ("warm_grey", 0.4)], 0.2),
        ["arid"] = new(["warm_grey", "tan"], [("sand", 0.5), ("grey", 0.3), ("red_brown", 0.2)], 0.25),
        ["alpine"] = new(["grey"], [("blue_grey", 0.6), ("warm_grey", 0.4)], 0.15),
        ["shore"] = new(["sand"], [("warm_grey", 0.6), ("grey", 0.4)], 0.25), // catalogue 41: shore + hue:sand = beach rocks
    };

    private static readonly string[] Biomes = ["temperate", "boreal", "swamp", "arid", "alpine", "shore"];

    private readonly Dictionary<(ScatterClass, string), PropModel[]> _slots = [];

    /// <param name="maxModels">Per scatter class value: models kept per (class, biome) slot, 0 = all (null = all).</param>
    public PropTable(IPropSource source, IReadOnlyList<int> maxModels = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        Identity = source.Identity;
        var all = new SortedDictionary<string, PropChoice>(StringComparer.Ordinal);
        var classOf = new Dictionary<string, ScatterClass>(StringComparer.Ordinal);
        var raw = new Dictionary<(ScatterClass, string), IReadOnlyList<PropChoice>>();
        for (int ci = 0; ci < ScatterClasses.Count; ci++)
        {
            var c = (ScatterClass)ci;
            foreach (string b in Biomes)
            {
                IReadOnlyList<PropChoice> q = Subset(source.Query(new PropQuery(c, b)), maxModels != null && ci < maxModels.Count ? maxModels[ci] : 0);
                raw[(c, b)] = q;
                foreach (PropChoice p in q)
                {
                    all.TryAdd(p.AssetId, p);
                    classOf.TryAdd(p.AssetId, c);
                }
            }
        }

        // Dressing roles (layer 8b): their assets join the same global table, classed Building / Dressing. They stay out of
        // the scatter reaches below (a 9 m building must not widen every scatter search).
        var dressRaw = new Dictionary<string, IReadOnlyList<PropChoice>>(StringComparer.Ordinal);
        foreach (string role in DressingRoles.Buildings.Concat(DressingRoles.Props))
        {
            (double hMin, double hMax) = DressingRoles.HeightRange(role);
            IReadOnlyList<PropChoice> q = [.. source.Dressing(role).Where(c => c.HeightM >= hMin && c.HeightM <= hMax)];
            dressRaw[role] = q;
            ScatterClass dc = DressingRoles.IsBuilding(role) ? ScatterClass.Building : ScatterClass.Dressing;
            foreach (PropChoice p in q)
            {
                all.TryAdd(p.AssetId, p);
                classOf.TryAdd(p.AssetId, dc);
            }
        }

        if (all.Count > ushort.MaxValue)
        {
            throw new InvalidOperationException($"{all.Count} scatter assets exceed the u16 asset index");
        }

        AssetIds = [.. all.Keys];
        Assets = [.. all.Values];
        AssetClasses = [.. all.Keys.Select(id => classOf[id])];
        var index = new Dictionary<string, ushort>(StringComparer.Ordinal);
        for (int k = 0; k < AssetIds.Length; k++)
        {
            index[AssetIds[k]] = (ushort)k;
        }

        double maxReach = 0;
        var classReach = new double[ScatterClasses.Count];
        foreach (((ScatterClass c, string b), IReadOnlyList<PropChoice> q) in raw)
        {
            var models = new List<PropModel>();
            foreach (IGrouping<string, PropChoice> g in q.GroupBy(p => p.Model).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                PropChoice[] vs = [.. g.OrderBy(p => p.AssetId, StringComparer.Ordinal)];
                var variants = new Dictionary<string, ushort>(StringComparer.Ordinal);
                // Keyed by ASSET's measured hue (revision 31), so a palette means the same colour for every pack; a hue shared by
                // two variants keeps the mid lightness. Assets without colour semantics are keyed by their variant name.
                foreach (PropChoice v in vs)
                {
                    string key = v.Hue.Length > 0 ? v.Hue : v.Variant;
                    if (!variants.ContainsKey(key) || v.Lightness == "mid")
                    {
                        variants[key] = index[v.AssetId];
                    }
                }

                double fp = vs.Max(v => v.FootprintRadiusM), h = vs.Max(v => v.HeightM);
                double smin = vs.Min(v => v.ScaleMin), smax = vs.Max(v => v.ScaleMax);
                models.Add(new PropModel(g.Key, vs[0].Weight, fp, h, smin, smax, variants, index[vs[0].AssetId], vs.Min(v => v.MinXM), vs.Min(v => v.MinZM),
                    vs.Max(v => v.MaxXM), vs.Max(v => v.MaxZM)));
                maxReach = Math.Max(maxReach, fp * smax);
                classReach[(int)c] = Math.Max(classReach[(int)c], fp * smax);
            }

            _slots[(c, b)] = [.. models];
        }

        MaxFootprintM = maxReach;
        ClassFootprintM = classReach;
        foreach ((string role, IReadOnlyList<PropChoice> q) in dressRaw)
        {
            _dress[role] = [.. Group(q, index)];
            foreach (PropModel m in _dress[role])
            {
                DressingFootprintM = Math.Max(DressingFootprintM, m.FootprintM);
                DressingBoxReachM = Math.Max(DressingBoxReachM, Math.Sqrt(Math.Max(m.MinX * m.MinX, m.MaxX * m.MaxX)
                    + Math.Max(m.MinZ * m.MinZ, m.MaxZ * m.MaxZ)));
            }
        }
    }

    private readonly Dictionary<string, PropModel[]> _dress = new(StringComparer.Ordinal);

    /// <summary>
    /// The choices of at most <paramref name="max"/> models (0 = all): an evenly spaced pick over the models sorted by name, so
    /// the subset is stable and spans the catalogue's range (sizes, shapes) instead of its first few entries.
    /// </summary>
    private static IReadOnlyList<PropChoice> Subset(IReadOnlyList<PropChoice> q, int max)
    {
        string[] models = [.. q.Select(c => c.Model).Distinct().Order(StringComparer.Ordinal)];
        if (max <= 0 || models.Length <= max)
        {
            return q;
        }

        var keep = new HashSet<string>(StringComparer.Ordinal);
        for (int k = 0; k < max; k++)
        {
            keep.Add(models[(int)((long)k * models.Length / max)]);
        }

        return [.. q.Where(c => keep.Contains(c.Model))];
    }

    /// <summary>Largest dressing footprint at scale 1 (sizes the dressing's road index reach; kept out of the scatter reaches).</summary>
    public double DressingFootprintM { get; }

    /// <summary>Farthest corner of any dressing model's XZ bounds from its origin, at scale 1 (sizes the contact margin).</summary>
    public double DressingBoxReachM { get; }

    /// <summary>Models of a dressing role, variants keyed by the <c>variant:</c> value (blue, green, red, yellow, neutral, …).</summary>
    public PropModel[] DressingModels(string role) => _dress.TryGetValue(role, out PropModel[] m) ? m : [];

    private static IEnumerable<PropModel> Group(IReadOnlyList<PropChoice> q, Dictionary<string, ushort> index)
    {
        foreach (IGrouping<string, PropChoice> g in q.GroupBy(p => p.Model).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            PropChoice[] vs = [.. g.OrderBy(p => p.AssetId, StringComparer.Ordinal)];
            var variants = new Dictionary<string, ushort>(StringComparer.Ordinal);
            foreach (PropChoice v in vs)
            {
                variants.TryAdd(v.Variant, index[v.AssetId]);
            }

            yield return new PropModel(g.Key, vs[0].Weight, vs.Max(v => v.FootprintRadiusM), vs.Max(v => v.HeightM), vs.Min(v => v.ScaleMin),
                vs.Max(v => v.ScaleMax), variants, index[vs[0].AssetId], vs.Min(v => v.MinXM), vs.Min(v => v.MinZM), vs.Max(v => v.MaxXM),
                vs.Max(v => v.MaxZM));
        }
    }

    public string Identity { get; }

    /// <summary>Global asset table, index → id (world.json <c>assets[]</c>).</summary>
    public string[] AssetIds { get; }

    public PropChoice[] Assets { get; }

    /// <summary>
    /// Class of each asset as world.json reports it: the FIRST slot that lists it (scatter classes, then Building, then
    /// Dressing). An asset used by both a scatter slot and a dressing role reports the scatter class; its dressing instances
    /// still carry class 11 in their flags, which is what the client reads.
    /// </summary>
    public ScatterClass[] AssetClasses { get; }

    /// <summary>Largest footprint × max scale over every slot: the reach of a cross-class test.</summary>
    public double MaxFootprintM { get; }

    /// <summary>Per scatter class: largest footprint × max scale (the cross-class search only needs the higher class's own).</summary>
    public double[] ClassFootprintM { get; }

    public PropModel[] Models(ScatterClass c, string biome)
        => biome != null && _slots.TryGetValue((c, biome), out PropModel[] m) ? m : [];

    /// <summary>
    /// The asset of a model for one instance: the grove's dominant tone (<paramref name="groveU"/>), or an accent when
    /// <paramref name="accentU"/> &lt; the biome's accent rate (picked by <paramref name="pickU"/>). Falls back to the model's
    /// first variant when it lacks the colour (or for assets without colour variants).
    /// </summary>
    public static ushort Variant(PropModel m, ScatterClass cls, string biome, double groveU, double accentU, double pickU)
    {
        IReadOnlyDictionary<string, Palette> table = cls == ScatterClass.Rock ? RockPalettes : Palettes;
        if (!table.TryGetValue(biome, out Palette pal))
        {
            return m.Fallback;
        }

        string v = pal.Dominant[Math.Min(pal.Dominant.Length - 1, (int)(groveU * pal.Dominant.Length))];
        if (accentU < pal.AccentRate)
        {
            double total = 0;
            foreach ((string _, double w) in pal.Accents)
            {
                total += w;
            }

            double t = pickU * total;
            foreach ((string av, double w) in pal.Accents)
            {
                v = av;
                t -= w;
                if (t < 0)
                {
                    break;
                }
            }
        }

        return m.Variants.TryGetValue(v, out ushort asset) ? asset : m.Fallback;
    }
}
