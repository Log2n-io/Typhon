using System.Collections.Concurrent;
using System.Text.Json;

namespace Mmorpg.Asset;

/// <summary>
/// Reader of an ASSET catalogue (ASSET_FORMAT.md, format revision 6). Mirrors the TS reader (<c>reader-ts</c>): load once,
/// query by kind and tags, resolve file names, fetch descriptors. Never builds a file name itself (rule 6), never reads a
/// KayKit path (rule 7). Immutable after load; <see cref="DescriptorAsync"/> is safe to call concurrently.
/// </summary>
public sealed class AssetCatalogue
{
    public const int CatalogueSchema = 1;
    public const int DescriptorSchema = 1;

    /// <summary>The highest ASSET_FORMAT.md revision this reader was written against.</summary>
    public const int FormatRevision = 6;

    private readonly IAssetSource _source;
    private readonly Dictionary<string, CatalogueAsset> _assets;
    private readonly string[] _sortedIds;
    private readonly ConcurrentDictionary<string, Lazy<Task<AssetDescriptor>>> _descriptors = new();

    private AssetCatalogue(IAssetSource source, int version, int formatRevision, Dictionary<string, CatalogueAsset> assets,
        IReadOnlyDictionary<string, CatalogueTexture> textures, IReadOnlyDictionary<string, string> sha256)
    {
        _source = source;
        Version = version;
        FormatRevisionOfFile = formatRevision;
        _assets = assets;
        _sortedIds = [.. assets.Keys.Order(StringComparer.Ordinal)];
        Textures = textures;
        Sha256 = sha256;
    }

    public int Version { get; }

    /// <summary>The ASSET_FORMAT revision the loaded catalogue follows.</summary>
    public int FormatRevisionOfFile { get; }

    public IReadOnlyDictionary<string, CatalogueTexture> Textures { get; }
    public IReadOnlyDictionary<string, string> Sha256 { get; }
    public int Count => _assets.Count;

    /// <summary>Ids in ordinal order.</summary>
    public IReadOnlyList<string> Ids => _sortedIds;

    /// <summary>Loads the catalogue: follows <c>catalogue.json</c>, or reads <c>catalogue-&lt;version&gt;.json</c> when pinned.</summary>
    /// <param name="onSkip">Called for each entry skipped by rule 3 (unknown kind); default ignores them.</param>
    public static async Task<AssetCatalogue> LoadAsync(IAssetSource source, int version = 0, Action<string, string> onSkip = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        string file;
        if (version == 0)
        {
            using var pointer = await ReadJsonAsync(source, "catalogue.json", ct).ConfigureAwait(false);
            CheckSchema(pointer.RootElement, CatalogueSchema, "catalogue.json");
            file = Str(pointer.RootElement, "catalogue", "catalogue.json");
        }
        else
        {
            file = $"catalogue-{version}.json"; // the one name ASSET_FORMAT §3 defines for a pinned version
        }

        using var doc = await ReadJsonAsync(source, file, ct).ConfigureAwait(false);
        return FromJson(source, doc.RootElement, onSkip, file);
    }

    /// <summary>Builds a catalogue from an already-parsed <c>catalogue-&lt;N&gt;.json</c>.</summary>
    public static AssetCatalogue FromJson(IAssetSource source, JsonElement root, Action<string, string> onSkip = null,
        string what = "catalogue")
    {
        CheckSchema(root, CatalogueSchema, what);
        var assets = new Dictionary<string, CatalogueAsset>(StringComparer.Ordinal);
        foreach (var p in Obj(root, "assets", what).EnumerateObject())
        {
            var e = p.Value;
            var kindText = Str(e, "kind", p.Name);
            if (!TryKind(kindText, out var kind))
            {
                onSkip?.Invoke(p.Name, $"unknown kind '{kindText}'"); // rule 3: never guess
                continue;
            }

            assets[p.Name] = new CatalogueAsset
            {
                Id = p.Name,
                Rev = Int(e, "rev", p.Name),
                Kind = kind,
                Tags = StrArray(e, "tags"),
                Descriptor = Str(e, "descriptor", p.Name),
                Glb = Str(e, "glb", p.Name),
                Textures = StrArray(e, "textures"),
                Triangles = Int(e, "triangles", p.Name),
                Bytes = e.TryGetProperty("bytes", out var b) ? b.GetInt64() : 0,
                Bounds = ReadAabb(e, "bounds"),
                Scale = e.TryGetProperty("scale", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetDouble() : 1.0,
                FootprintM = e.TryGetProperty("footprint_m", out var f) && f.ValueKind == JsonValueKind.Number ? f.GetDouble() : 0,
                Scatter = ReadScatter(e),
                Tile = e.TryGetProperty("tile", out var ts) && ts.ValueKind == JsonValueKind.Object
                    ? new TileSummary(Str(ts, "slot", p.Name), StrArray(ts, "covers"),
                        ts.TryGetProperty("opening", out var op) && op.ValueKind == JsonValueKind.String ? op.GetString() : null)
                    : null,
                VariantOf = e.TryGetProperty("variant_of", out var vo) && vo.ValueKind == JsonValueKind.String ? vo.GetString() : null,
                Blocking = e.TryGetProperty("blocking", out var blk) ? blk.ValueKind == JsonValueKind.True : null,
                VariantUvOffset = NumArray(e, "variant_uv_offset"),
                Weapon = e.TryGetProperty("weapon", out var ws) && ws.ValueKind == JsonValueKind.Object
                    ? new WeaponSummary(Str(ws, "hand", p.Name), Str(ws, "family", p.Name))
                    : null,
            };
        }

        var textures = new Dictionary<string, CatalogueTexture>(StringComparer.Ordinal);
        if (root.TryGetProperty("textures", out var tex) && tex.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in tex.EnumerateObject())
            {
                var t = p.Value;
                textures[p.Name] = new CatalogueTexture(p.Name, Int(t, "rev", p.Name), Str(t, "file", p.Name),
                    t.TryGetProperty("bytes", out var tb) ? tb.GetInt64() : 0, OptInt(t, "width"), OptInt(t, "height"));
            }
        }

        var sha = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("sha256", out var sh) && sh.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in sh.EnumerateObject())
            {
                sha[p.Name] = p.Value.GetString();
            }
        }

        return new AssetCatalogue(source, Int(root, "version", what), OptInt(root, "format_revision"), assets, textures, sha);
    }

    public bool Has(string id) => _assets.ContainsKey(id);

    public CatalogueAsset Get(string id) => _assets.TryGetValue(id, out var a) ? a : throw new UnknownAssetException(id);

    public bool TryGet(string id, out CatalogueAsset asset) => _assets.TryGetValue(id, out asset);

    /// <summary>Matching assets, in ordinal id order.</summary>
    public List<CatalogueAsset> Query(AssetQuery q)
    {
        ArgumentNullException.ThrowIfNull(q);
        var result = new List<CatalogueAsset>();
        foreach (var id in _sortedIds)
        {
            var a = _assets[id];
            if (q.Kind.HasValue && a.Kind != q.Kind.Value)
            {
                continue;
            }

            if (q.IdPrefix != null && !id.StartsWith(q.IdPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (!AllTags(a, q.Tags) || (q.AnyTags.Count > 0 && !AnyTag(a, q.AnyTags)))
            {
                continue;
            }

            result.Add(a);
        }

        return result;
    }

    /// <summary>Every distinct value of a tag namespace (<c>pack</c>, <c>class</c>, …), ordinal order.</summary>
    public List<string> TagValues(string ns)
    {
        var prefix = ns + ":";
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var a in _assets.Values)
        {
            foreach (var t in a.Tags)
            {
                if (t.StartsWith(prefix, StringComparison.Ordinal))
                {
                    set.Add(t[prefix.Length..]);
                }
            }
        }

        return [.. set];
    }

    /// <summary>
    /// The asset's descriptor, read once and shared by every caller; a failed read is forgotten so a later call retries.
    /// <paramref name="ct"/> stops this caller's wait, not the shared read.
    /// </summary>
    public Task<AssetDescriptor> DescriptorAsync(string id, CancellationToken ct = default)
    {
        var entry = Get(id);
        var lazy = _descriptors.GetOrAdd(id, _ => new Lazy<Task<AssetDescriptor>>(() => LoadOrForgetAsync(entry)));
        return lazy.Value.WaitAsync(ct);
    }

    private async Task<AssetDescriptor> LoadOrForgetAsync(CatalogueAsset entry)
    {
        try
        {
            return await LoadDescriptorAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            _descriptors.TryRemove(entry.Id, out _);
            throw;
        }
    }

    /// <summary>The bytes of any file the catalogue names (GLB, texture), through this catalogue's source.</summary>
    public Task<byte[]> ReadFileAsync(string fileName, CancellationToken ct = default) => _source.ReadAsync(fileName, ct);

    private async Task<AssetDescriptor> LoadDescriptorAsync(CatalogueAsset entry, CancellationToken ct)
    {
        using var doc = await ReadJsonAsync(_source, entry.Descriptor, ct).ConfigureAwait(false);
        var r = doc.RootElement;
        CheckSchema(r, DescriptorSchema, entry.Descriptor);
        var kindText = Str(r, "kind", entry.Descriptor);
        if (!TryKind(kindText, out var kind))
        {
            throw new AssetFormatException($"{entry.Descriptor}: unknown kind '{kindText}'");
        }

        string rigName = null;
        IReadOnlyList<string> joints = [];
        if (r.TryGetProperty("rig", out var rig) && rig.ValueKind == JsonValueKind.Object)
        {
            rigName = rig.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            joints = StrArray(rig, "joints");
        }

        var render = Obj(r, "render", entry.Descriptor);
        var scale = 1.0;
        if (r.TryGetProperty("source", out var src) && src.TryGetProperty("scale", out var sc) && sc.ValueKind == JsonValueKind.Number)
        {
            scale = sc.GetDouble();
        }

        return new AssetDescriptor
        {
            Id = Str(r, "id", entry.Descriptor),
            Rev = Int(r, "rev", entry.Descriptor),
            Kind = kind,
            Pack = Str(r, "pack", entry.Descriptor),
            Processed = r.TryGetProperty("processed", out var pr) && pr.ValueKind == JsonValueKind.True,
            Tags = StrArray(r, "tags"),
            Triangles = Int(render, "triangles", entry.Descriptor),
            Bounds = r.TryGetProperty("bounds", out var bo) ? ReadAabb(bo, "render") : null,
            Scale = scale,
            RigName = rigName,
            RigJoints = joints,
            Tile = r.TryGetProperty("tile", out var tile) && tile.ValueKind == JsonValueKind.Object ? ReadTile(tile, entry.Descriptor) : null,
            Mount = r.TryGetProperty("mount", out var mo) && mo.ValueKind == JsonValueKind.Object
                ? new MountInfo(Str(mo, "anchor", entry.Descriptor), Num(mo, "height_m"), Num(mo, "depth_m"))
                : null,
            Light = r.TryGetProperty("light", out var li) && li.ValueKind == JsonValueKind.Object ? ReadLight(li) : null,
            Weapon = r.TryGetProperty("weapon", out var we) && we.ValueKind == JsonValueKind.Object ? ReadWeapon(we, entry.Descriptor) : null,
            Regions = r.TryGetProperty("regions", out var rg) && rg.ValueKind == JsonValueKind.Object ? ReadRegions(rg, entry.Descriptor) : null,
            PartSlots = ReadPartSlots(r, entry.Descriptor),
            Clips = ReadClips(r, entry.Descriptor),
            Colliders = ReadShapes(r, "colliders", entry.Descriptor),
            CollidersAabb = ReadShapes(r, "colliders_aabb", entry.Descriptor),
            Pick = ReadShapes(r, "pick", entry.Descriptor),
            Blocking = r.TryGetProperty("blocking", out var bl) ? bl.ValueKind == JsonValueKind.True : null,
            Sockets = ReadSockets(r, entry.Descriptor),
            Raw = r.Clone(),
        };
    }

    // ------------------------------------------------------------------ JSON helpers

    private static async Task<JsonDocument> ReadJsonAsync(IAssetSource source, string file, CancellationToken ct)
    {
        var bytes = await source.ReadAsync(file, ct).ConfigureAwait(false);
        try
        {
            return JsonDocument.Parse(bytes);
        }
        catch (JsonException ex)
        {
            throw new AssetFormatException($"{file}: invalid JSON ({ex.Message})", ex);
        }
    }

    private static void CheckSchema(JsonElement e, int expected, string what)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("schema", out var s) || s.ValueKind != JsonValueKind.Number ||
            s.GetInt32() != expected)
        {
            var got = e.ValueKind == JsonValueKind.Object && e.TryGetProperty("schema", out var g) ? g.ToString() : "missing";
            throw new AssetFormatException($"{what}: schema {got} is not {expected} (rule 1: refused)");
        }
    }

    private static bool TryKind(string text, out AssetKind kind)
    {
        switch (text)
        {
            case "prop":
                kind = AssetKind.Prop;
                return true;
            case "character":
                kind = AssetKind.Character;
                return true;
            case "animset":
                kind = AssetKind.Animset;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    private static JsonElement Obj(JsonElement e, string name, string what) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object
            ? v
            : throw new AssetFormatException($"{what}: missing object '{name}'");

    private static string Str(JsonElement e, string name, string what) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : throw new AssetFormatException($"{what}: missing string '{name}'");

    private static int Int(JsonElement e, string name, string what) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt32()
            : throw new AssetFormatException($"{what}: missing number '{name}'");

    private static int OptInt(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    private static string[] StrArray(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array)
        {
            return []; // rule 5: absent and empty are the same
        }

        var a = new string[v.GetArrayLength()];
        var i = 0;
        foreach (var x in v.EnumerateArray())
        {
            a[i++] = x.GetString();
        }

        return a;
    }

    private static Aabb? ReadAabb(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 2)
        {
            return null;
        }

        var lo = v[0];
        var hi = v[1];
        return new Aabb(lo[0].GetDouble(), lo[1].GetDouble(), lo[2].GetDouble(), hi[0].GetDouble(), hi[1].GetDouble(), hi[2].GetDouble());
    }

    private static ScatterHints ReadScatter(JsonElement e)
    {
        if (!e.TryGetProperty("scatter", out var s) || s.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var yaw = s.TryGetProperty("yaw_deg", out var y) && y.ValueKind == JsonValueKind.Array ? y : default;
        var scale = s.TryGetProperty("scale", out var k) && k.ValueKind == JsonValueKind.Array ? k : default;
        return new ScatterHints(
            s.GetProperty("spacing_m").GetDouble(),
            s.GetProperty("slope_max_deg").GetDouble(),
            s.TryGetProperty("align_normal", out var al) && al.ValueKind == JsonValueKind.True,
            yaw.ValueKind == JsonValueKind.Array ? yaw[0].GetDouble() : 0,
            yaw.ValueKind == JsonValueKind.Array ? yaw[1].GetDouble() : 360,
            scale.ValueKind == JsonValueKind.Array ? scale[0].GetDouble() : 1,
            scale.ValueKind == JsonValueKind.Array ? scale[1].GetDouble() : 1);
    }

    private static double Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    private static double[] NumArray(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var a = new double[v.GetArrayLength()];
        var i = 0;
        foreach (var x in v.EnumerateArray())
        {
            a[i++] = x.GetDouble();
        }

        return a;
    }

    private static TileInfo ReadTile(JsonElement t, string what)
    {
        var grid = Obj(t, "grid", what);
        var anchor = Obj(t, "anchor", what);
        var walk = Obj(t, "walk", what);
        var connectors = new List<TileConnector>();
        if (t.TryGetProperty("connectors", out var cs) && cs.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in cs.EnumerateArray())
            {
                connectors.Add(new TileConnector(Str(c, "side", what), (int)Num(c, "index"), (int)Num(c, "level"), Str(c, "type", what)));
            }
        }

        return new TileInfo
        {
            CellM = Num(grid, "cell_m"),
            LevelM = Num(grid, "level_m"),
            Slot = Str(t, "slot", what),
            Footprint = NumArray(t, "footprint"),
            AnchorAt = Str(anchor, "at", what),
            AnchorOffsetM = NumArray(anchor, "offset_m"),
            Covers = StrArray(t, "covers"),
            Opening = t.TryGetProperty("opening", out var op) && op.ValueKind == JsonValueKind.String ? op.GetString() : null,
            Connectors = connectors,
            Symmetry = t.TryGetProperty("symmetry", out var sy) ? sy.GetString() : "none",
            Faces = t.TryGetProperty("faces", out var fa) ? fa.GetString() : "both",
            JointOverlapM = Num(t, "joint_overlap_m"),
            SideOverlapM = Num(t, "side_overlap_m"),
            Walk = new TileWalk(Str(walk, "kind", what), Num(walk, "height_m"),
                walk.TryGetProperty("axis", out var ax) && ax.ValueKind == JsonValueKind.String ? ax.GetString() : null,
                Num(walk, "from_m"), Num(walk, "to_m")),
            OpeningPart = t.TryGetProperty("opening_part", out var opp) && opp.ValueKind == JsonValueKind.Object
                ? new OpeningPart(Str(opp, "node", what), Str(opp, "motion", what), NumArray(opp, "hinge"), NumArray(opp, "axis"),
                    NumArray(opp, "open_deg"), Num(opp, "travel_m"))
                : null,
        };
    }

    private static LightInfo ReadLight(JsonElement l)
    {
        var p = NumArray(l, "pos");
        var c = NumArray(l, "color");
        return new LightInfo(p.Length > 0 ? p[0] : 0, p.Length > 1 ? p[1] : 0, p.Length > 2 ? p[2] : 0, Num(l, "radius_m"),
            c.Length > 0 ? c[0] : 1, c.Length > 1 ? c[1] : 1, c.Length > 2 ? c[2] : 1,
            l.TryGetProperty("estimated", out var es) && es.ValueKind == JsonValueKind.True)
        {
            Emissive = l.TryGetProperty("emissive", out var em) && em.ValueKind == JsonValueKind.String ? em.GetString() : null,
        };
    }

    private static List<ColliderInfo> ReadShapes(JsonElement r, string field, string what)
    {
        var list = new List<ColliderInfo>();
        if (r.TryGetProperty(field, out var cs) && cs.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in cs.EnumerateArray())
            {
                list.Add(new ColliderInfo(c.TryGetProperty("role", out var ro) && ro.ValueKind == JsonValueKind.String ? ro.GetString() : null,
                    Str(c, "shape", what), NumArray(c, "center"), NumArray(c, "size"), Num(c, "radius"), Num(c, "height"))
                {
                    From = NumArray(c, "from"),
                    To = NumArray(c, "to"),
                    Width = Num(c, "width"),
                    Half = NumArray(c, "half"),
                    AxisX = NumArray(c, "axis_x"),
                });
            }
        }

        return list;
    }

    private static List<ClipInfo> ReadClips(JsonElement r, string what)
    {
        var list = new List<ClipInfo>();
        if (!r.TryGetProperty("clips", out var cs) || cs.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var c in cs.EnumerateArray())
        {
            var contacts = new Dictionary<string, IReadOnlyList<IReadOnlyList<double>>>(StringComparer.Ordinal);
            if (c.TryGetProperty("contacts", out var ct) && ct.ValueKind == JsonValueKind.Object)
            {
                foreach (var foot in ct.EnumerateObject())
                {
                    if (foot.Value.ValueKind == JsonValueKind.Array)
                    {
                        contacts[foot.Name] = [.. foot.Value.EnumerateArray().Select(iv => (IReadOnlyList<double>)[.. iv.EnumerateArray().Select(x => x.GetDouble())])];
                    }
                }
            }

            list.Add(new ClipInfo
            {
                Name = Str(c, "name", what),
                DurationS = Num(c, "duration_s"),
                Loop = c.TryGetProperty("loop", out var lp) ? lp.ValueKind == JsonValueKind.True : null,
                Locomotion = c.TryGetProperty("locomotion", out var lo) && lo.ValueKind == JsonValueKind.True,
                NaturalSpeedMps = c.TryGetProperty("natural_speed_mps", out var sp) && sp.ValueKind == JsonValueKind.Number ? sp.GetDouble() : 0,
                Direction = NumArray(c, "direction"),
                SpeedSource = c.TryGetProperty("speed_source", out var ss) && ss.ValueKind == JsonValueKind.String ? ss.GetString() : null,
                Contacts = contacts,
                Category = c.TryGetProperty("category", out var cat) && cat.ValueKind == JsonValueKind.String ? cat.GetString() : null,
                Excluded = c.TryGetProperty("excluded", out var ex) && ex.ValueKind == JsonValueKind.True,
                AdditiveOk = c.TryGetProperty("additive_ok", out var ad) && ad.ValueKind == JsonValueKind.True,
                Displacement = c.TryGetProperty("displacement", out var dp) && dp.ValueKind == JsonValueKind.Array
                    ? [.. dp.EnumerateArray().Select(row => (IReadOnlyList<double>)[.. row.EnumerateArray().Select(x => x.GetDouble())])]
                    : [],
                UpperOk = c.TryGetProperty("upper_ok", out var up) ? up.ValueKind == JsonValueKind.True : null,
                Events = c.TryGetProperty("events", out var evs) && evs.ValueKind == JsonValueKind.Array
                    ? [.. evs.EnumerateArray().Select(ev => new ClipEvent(Str(ev, "type", what), Num(ev, "phase"), Str(ev, "source", what),
                        ev.TryGetProperty("foot", out var f) ? f.GetString() : null,
                        ev.TryGetProperty("joint", out var j) ? j.GetString() : null))]
                    : [],
            });
        }

        return list;
    }

    private static List<PartSlotEntry> ReadPartSlots(JsonElement r, string what)
    {
        var list = new List<PartSlotEntry>();
        if (r.TryGetProperty("part_slots", out var ps) && ps.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in ps.EnumerateArray())
            {
                list.Add(new PartSlotEntry(Str(p, "node", what), Str(p, "slot", what), StrArray(p, "replaces"), StrArray(p, "requires")));
            }
        }

        return list;
    }

    private static Dictionary<string, SocketInfo> ReadSockets(JsonElement r, string what)
    {
        var map = new Dictionary<string, SocketInfo>(StringComparer.Ordinal);
        if (r.TryGetProperty("sockets", out var ss) && ss.ValueKind == JsonValueKind.Object)
        {
            foreach (var s in ss.EnumerateObject())
            {
                map[s.Name] = new SocketInfo(Str(s.Value, "joint", what), NumArray(s.Value, "pos"), NumArray(s.Value, "rot"),
                    s.Value.TryGetProperty("socket_verified", out var v) && v.ValueKind == JsonValueKind.True);
            }
        }

        return map;
    }

    private static RegionsInfo ReadRegions(JsonElement r, string what)
    {
        var cells = new List<RegionCell>();
        if (r.TryGetProperty("cells", out var cs) && cs.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in cs.EnumerateArray())
            {
                cells.Add(new RegionCell(NumArray(c, "rect"), Str(c, "region", what),
                    c.TryGetProperty("painted", out var pa) && pa.ValueKind == JsonValueKind.String ? pa.GetString() : null,
                    c.TryGetProperty("base_lum", out var bl) && bl.ValueKind == JsonValueKind.Number ? bl.GetDouble() : 0,
                    NumArray(c, "top"), NumArray(c, "bottom")));
            }
        }

        int[] grid = null;
        if (r.TryGetProperty("grid_px", out var g) && g.ValueKind == JsonValueKind.Array)
        {
            grid = [.. g.EnumerateArray().Select(x => x.GetInt32())];
        }

        return new RegionsInfo(Str(r, "atlas", what), grid, cells);
    }

    private static WeaponInfo ReadWeapon(JsonElement w, string what)
    {
        var grip = w.TryGetProperty("grip", out var g) && g.ValueKind == JsonValueKind.Object ? g : default;
        var hasGrip = grip.ValueKind == JsonValueKind.Object;
        return new WeaponInfo
        {
            Hand = Str(w, "hand", what),
            Family = Str(w, "family", what),
            GripPos = hasGrip ? NumArray(grip, "pos") : [0, 0, 0],
            GripRot = hasGrip ? NumArray(grip, "rot") : [0, 0, 0, 1],
            GripVerified = w.TryGetProperty("grip_verified", out var v) && v.ValueKind == JsonValueKind.True,
            ForRig = w.TryGetProperty("for_rig", out var fr) && fr.ValueKind == JsonValueKind.String ? fr.GetString() : "medium",
            HandScale = w.TryGetProperty("hand_scale", out var hs) && hs.ValueKind == JsonValueKind.Number ? hs.GetDouble() : 1.0,
            Sheath = w.TryGetProperty("sheath", out var sh) && sh.ValueKind == JsonValueKind.String ? sh.GetString() : null,
            SheathRot = NumArray(w, "sheath_rot"),
            HandScaleByRig = w.TryGetProperty("hand_scale_by_rig", out var hr) && hr.ValueKind == JsonValueKind.Object
                ? hr.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetDouble())
                : new Dictionary<string, double>(),
        };
    }

    private static bool AllTags(CatalogueAsset a, IReadOnlyList<string> tags)
    {
        for (var i = 0; i < tags.Count; i++)
        {
            if (!a.HasTag(tags[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AnyTag(CatalogueAsset a, IReadOnlyList<string> tags)
    {
        for (var i = 0; i < tags.Count; i++)
        {
            if (a.HasTag(tags[i]))
            {
                return true;
            }
        }

        return false;
    }
}
