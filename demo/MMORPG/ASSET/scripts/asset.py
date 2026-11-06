"""`asset`: the MMORPG asset pipeline CLI. Standard library only (Python 3.11+); Windows, Linux, macOS.

    python scripts/asset.py index [--source <KayKit root>]   # v0 catalogue over the raw KayKit glTF (processed: false)
    python scripts/asset.py bump <id|texture id>...          # raise revisions (a texture cascades to its GLBs)
    python scripts/asset.py fetch-decoders                   # pinned Babylon decoders (meshopt, KTX2) into decoders/
    python scripts/asset.py serve [--port 5300]              # serve build/assets/ (+ /_decoders/) to the prototypes

The contract for everything this writes is ../ASSET_FORMAT.md. Revisions come from ../revisions.json and are decided
by the ASSET owner: a new asset starts at 1; a published name never gets new bytes (the publish refuses: "Unbumped").
"""

import argparse
import hashlib
import http.server
import json
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import gltfio  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))  # demo/MMORPG/ASSET
OUT = os.path.join(ROOT, "build", "assets")
REVISIONS = os.path.join(ROOT, "revisions.json")
CATALOGUE_SCHEMA = 1
DESCRIPTOR_SCHEMA = 1
FORMAT_DOC = os.path.join(ROOT, "ASSET_FORMAT.md")


def format_revision():
    """The format revision a publish follows, read from ASSET_FORMAT.md itself (its header), and refused unless the
    changelog already has that revision's entry: the contract is written BEFORE anything is published under it."""
    with open(FORMAT_DOC, encoding="utf-8") as f:
        text = f.read()
    m = re.search(r"^\*\*Format revision (\d+)\*\*", text, re.MULTILINE)
    if not m:
        raise IndexError_("ASSET_FORMAT.md: no '**Format revision N**' header")
    rev = int(m.group(1))
    if not re.search(rf"^### Revision {rev}:", text, re.MULTILINE):
        raise IndexError_(f"ASSET_FORMAT.md: revision {rev} has no changelog entry; write it before publishing")
    return rev
DEFAULT_PORT = 5300
COLLECTION = "The Complete KayKit Collection v8"
FRAME = "glTF: metres, +Y up, right-handed"

# KayKit pack folder -> pack id (the <pack> of kk.<pack>.<name>). Every folder of the collection is listed; an unknown
# one stops the index, so a new collection version is a reviewed edit here, never a silent guess.
PACKS = {
    "KayKit Adventurers 2.0": "adv",
    "KayKit Block Bits 1.0": "block",
    "KayKit Board Game Bits 1.0": "boardgame",
    "KayKit Character Animations 1.1": "anim",
    "KayKit City Builder Bits 1.0": "city",
    "KayKit Dungeon Pack 1.1": "dungeon",
    "KayKit Fantasy Weapons Bits 1.0": "weapons",
    "KayKit Forest Nature Pack 1.0": "forest",
    "KayKit Furniture Bits 1.0": "furniture",
    "KayKit Halloween Bits 1.0": "halloween",
    "KayKit Holiday Bits 1.0": "holiday",
    "KayKit Medieval Hexagon Pack 1.0.1": "hex",
    "KayKit Mixed Bag 1": "mixed1",
    "KayKit Mixed Bag 2": "mixed2",
    "KayKit Mystery Monthly Series 4 (1.1)": "mm4",
    "KayKit Mystery Monthly Series 5 (1.1)": "mm5",
    "KayKit Mystery Monthly Series 6 (1.1)": "mm6",
    "KayKit Platformer Pack 1.0": "platformer",
    "KayKit Prototype Bits 1.1": "proto",
    "KayKit RPG Tools Bits 1.0": "rpgtools",
    "KayKit Resource Bits 1.0": "resource",
    "KayKit Restaurant Bits 1.0": "restaurant",
    "KayKit Skeletons 1.1": "skeletons",
    "KayKit Space Base Bits 1.0": "space",
}

# Folders that hold the same models in another colour (or without water): they become the id's variant.
VARIANT_FOLDERS = {f"color{i}" for i in range(1, 9)} | {"blue", "green", "red", "yellow", "neutral", "waterless"}
# Folders that only say where the files sit in the pack; they add nothing to ids or tags.
NEUTRAL_FOLDERS = {"assets", "gltf", "characters", "character", "animations"}
SKIP_FOLDERS = {"fbx", "obj"}


def snake(text):
    return re.sub(r"[^a-z0-9]+", "_", text.lower()).strip("_")


class IndexError_(Exception):
    pass


# ---------------------------------------------------------------- source walk and naming

def discover(source):
    """Every glTF/GLB of the collection with its id and provenance tags, sorted by relative path."""
    found = []
    for pack_dir in sorted(os.listdir(source)):
        full = os.path.join(source, pack_dir)
        if not os.path.isdir(full):
            continue
        if pack_dir not in PACKS:
            raise IndexError_(f"unknown pack folder '{pack_dir}': add it to PACKS in asset.py")
        for dirpath, dirnames, filenames in os.walk(full):
            dirnames[:] = sorted(d for d in dirnames if d.lower() not in SKIP_FOLDERS)
            for fn in sorted(filenames):
                if fn.lower().endswith((".gltf", ".glb")):
                    rel = os.path.relpath(os.path.join(dirpath, fn), source).replace("\\", "/")
                    found.append(name_source(rel))
    # A file shipped several times with the same content (and the same images) is one asset. The animation GLBs are
    # copied into six packs: the `anim` pack's copy is canonical. Otherwise the first path wins (hex:
    # projectile_catapult sits in buildings/ and units/). Other copies are listed in the descriptor's source.
    by_digest = {}
    for entry in found:
        by_digest.setdefault(source_digest(source, entry["source"]), []).append(entry)
    unique = []
    for group in by_digest.values():
        group.sort(key=lambda e: (e["pack"] != CANONICAL_PACK, e["source"]))
        first = group[0]
        for other in group[1:]:
            first["tags"] += [t for t in other["tags"] if t not in first["tags"] and not t.startswith("pack:")]
            first.setdefault("duplicates", []).append(other["source"])
        unique.append(first)
    unique.sort(key=lambda e: e["source"])
    ids = {}
    for entry in unique:
        if entry["id"] in ids:
            raise IndexError_(f"id collision {entry['id']}: {ids[entry['id']]} and {entry['source']}")
        ids[entry["id"]] = entry["source"]
    return unique


CANONICAL_PACK = "anim"


def source_digest(source, rel):
    """Digest of a source file with the buffers and images it references."""
    path = os.path.join(source, rel)
    h = hashlib.sha256()
    with open(path, "rb") as f:
        data = f.read()
    h.update(data)
    if rel.lower().endswith(".gltf"):
        doc = json.loads(data.decode("utf-8"))
        for ref in doc.get("buffers", []) + doc.get("images", []):
            if "uri" in ref:
                with open(gltfio._uri_path(os.path.dirname(path), ref["uri"]), "rb") as f:
                    h.update(f.read())
    return h.hexdigest()


def match_rig(rest, rigs):
    """(rig name, joints whose rest translation differs from that rig's) for the rig that `rest` matches on all but
    at most 2 of at least 20 shared joints; (None, []) otherwise. Measured: every Rig_Large character except the
    Mannequin rests its `head` 0.115 m higher than the Rig_Large animation files do."""
    best = (None, [])
    for name, ref in rigs.items():
        shared = [j for j in rest if j in ref]
        off = [j for j in shared if max(abs(a - b) for a, b in zip(rest[j], ref[j])) >= 1e-3]
        if len(shared) >= 20 and len(off) <= 2 and (best[0] is None or len(off) < len(best[1])):
            best = (name, off)
    return best


def name_source(rel):
    """Id and provenance tags of a source file, from its path relative to the collection root."""
    parts = rel.split("/")
    pack = PACKS[parts[0]]
    stem = os.path.splitext(parts[-1])[0]
    tags = [f"pack:{pack}"]
    variant, group = None, []
    for folder in parts[1:-1]:
        low = folder.lower()
        if low in NEUTRAL_FOLDERS:
            continue
        if low in VARIANT_FOLDERS:
            variant = low
        elif m := re.match(r"^\d+ - \w+ \d{4} - (.+)$", folder):  # Mystery Monthly drop folder
            tags.append(f"drop:{snake(m.group(1))}")
        elif low.startswith("rig_"):
            tags.append(f"rig:{low[4:]}")
        else:
            group.append(snake(folder))
    name = snake(stem)
    if variant:
        name = re.sub(rf"(^|_){variant}(_|$)", lambda m: "_" if m.group(1) and m.group(2) else "", name, count=1)
        name = name.strip("_")
        tags.append(f"variant:{variant}")
    if group:
        tags.append(f"group:{'.'.join(group)}")
    if re.search(r"(^|_)large(_|$)", name):
        tags.append("size:large")
    asset_id = f"kk.{pack}.{name}" + (f".{variant}" if variant else "")
    return {"id": asset_id, "pack": pack, "source": rel, "tags": tags}


# ---------------------------------------------------------------- revisions and publish

SCALES = os.path.join(ROOT, "curation", "scale.json")
WORLD_SCALE_NODE = "kk_world_scale"


def load_scales():
    """Curated world-scale factors (D15): {"packs": {pack: f}, "assets": {id: f}}; anything unlisted is 1."""
    if not os.path.exists(SCALES):
        return {"packs": {}, "assets": {}}
    with open(SCALES, encoding="utf-8") as f:
        s = json.load(f)
    unknown = set(s.get("packs", {})) - set(PACKS.values())
    if unknown:
        raise IndexError_(f"curation/scale.json: unknown pack(s) {sorted(unknown)}")
    return {"packs": s.get("packs", {}), "assets": s.get("assets", {})}


PROPS = os.path.join(ROOT, "curation", "props.json")
CURATED_TAG_KEYS = ("class", "shape", "biome", "use", "kit", "building")
KNOWN_VALUES = {
    "class": {"tree", "bush", "rock", "grass", "flower", "mushroom", "log", "tree_cluster", "landform", "building",
              "ruin", "town_wall", "fence", "clutter"},
    "shape": {"broadleaf_round", "broadleaf_box", "umbrella", "conifer_stacked", "pine", "bare"},
    "biome": {"temperate", "boreal", "arid", "alpine", "swamp"},
    "use": {"scatter", "dressing", "building", "terrain"},
    "kit": {"lair", "ruin", "street", "camp"},
    "building": {"home", "tavern", "blacksmith", "market", "townhall", "church", "shrine", "barracks", "archery", "stables",
                 "workshop", "mill", "mine", "farm", "well", "tower", "castle", "docks", "bridge", "stage", "tent",
                 "scaffolding"},
}


def load_props():
    """curation/props.json: ordered regex rules giving class/shape/biome/use/scatter (03-prop-curation.md)."""
    if not os.path.exists(PROPS):
        return {"scatter_defaults": {}, "rules": []}
    with open(PROPS, encoding="utf-8") as f:
        props = json.load(f)
    for rule in props["rules"]:
        rule["_re"] = re.compile(rule["match"])
        for key in CURATED_TAG_KEYS:
            values = rule.get(key, [])
            for v in values if isinstance(values, list) else [values]:
                if v not in KNOWN_VALUES[key]:
                    raise IndexError_(f"curation/props.json: unknown {key} '{v}' in rule {rule['match']}")
        if "scatter" in rule and rule["scatter"] not in props["scatter_defaults"]:
            raise IndexError_(f"curation/props.json: unknown scatter class '{rule['scatter']}'")
    return props


def curate(asset_id, props):
    """Merged curation fields of every rule matching the id (a later rule overrides an earlier one, field by field).
    Assets of an excluded pack (D19) are never curated, whatever the rules say; a matching rule with "drop": true
    uncurates the asset (raw index only)."""
    out = {}
    if asset_id.split(".")[1] in props.get("exclude_packs", []):
        return out
    for rule in props["rules"]:
        if rule["_re"].search(asset_id):
            if rule.get("drop"):
                return {}
            out.update({k: v for k, v in rule.items() if k not in ("match", "_re")})
    return out


def curated_tags(cur):
    tags = []
    for key in CURATED_TAG_KEYS:
        values = cur.get(key, [])
        tags += [f"{key}:{v}" for v in (values if isinstance(values, list) else [values])]
    return tags


def scatter_hints(cur, props, footprint_m):
    d = props["scatter_defaults"][cur["scatter"]]
    spacing = max(d["spacing_m"], d["spacing_footprint_factor"] * footprint_m)
    return {"spacing_m": round(spacing, 2), "slope_max_deg": d["slope_max_deg"], "align_normal": d["align_normal"],
            "yaw_deg": d["yaw_deg"], "scale": d["scale"]}


LOD_CACHE = os.path.join(ROOT, "build", "cache")
LOD_PIPELINE = 2  # bump when build_lods changes what it produces: every cached LOD build is then redone


def lod_spec(cur, props):
    """Simplification error bounds (relative, meshoptimizer's E) for a curated asset, or [] (04-lods.md): scatter
    props by class, and buildings (D20)."""
    if cur.get("use") not in ("scatter", "building"):
        return []
    return props.get("lod_defaults", {}).get(cur.get("class"), [])


def build_lods(glb, errors, extent, gltfpack):
    """The curated GLB: LOD0 + one simplified level per error bound, as sibling nodes lod0..lodN (levels after lod0
    hidden with KHR_node_visibility), meshopt-compressed and quantized by gltfpack. Cached by input digest: an
    unchanged input is never rebuilt (README §Curation). Returns (glb bytes, render.lods)."""
    key = sha256(glb + json.dumps({"errors": errors, "pipeline": LOD_PIPELINE}).encode())
    cached = os.path.join(LOD_CACHE, key)
    if os.path.exists(cached + ".glb"):
        with open(cached + ".glb", "rb") as f, open(cached + ".json", encoding="utf-8") as g:
            return f.read(), with_vertices(f.name, json.load(g))
    if not gltfpack:
        raise IndexError_("curated LODs to build: pass --gltfpack or set GLTFPACK")
    import subprocess
    import tempfile
    with tempfile.TemporaryDirectory() as tmp:
        src = os.path.join(tmp, "src.glb")
        with open(src, "wb") as f:
            f.write(glb)
        levels = []
        for k, e in enumerate([0.0] + list(errors)):
            out = os.path.join(tmp, f"l{k}.glb")
            simplify = ["-si", "0", "-se", str(e)] if e else []
            # -noq: plain buffers, merged below; strict simplification (no -sp): palette UV seams are kept.
            subprocess.run([gltfpack, "-i", src, "-o", out, "-noq", "-tr", *simplify], check=True, capture_output=True)
            with open(out, "rb") as f:
                levels.append(gltfio.read_glb(f.read()))
        names = [f"lod{k}" for k in range(len(levels))]
        merged_doc, merged_bin = gltfio.merge_as_lods(levels, names)
        merged = os.path.join(tmp, "merged.glb")
        with open(merged, "wb") as f:
            f.write(gltfio.write_glb(merged_doc, merged_bin))
        final = os.path.join(tmp, "final.glb")
        subprocess.run([gltfpack, "-i", merged, "-o", final, "-c", "-tr", "-kn"], check=True, capture_output=True)
        with open(final, "rb") as f:
            doc, binary = gltfio.read_glb(f.read())
    index_of = {n.get("name"): i for i, n in enumerate(doc["nodes"])}
    lods = []
    for k, name in enumerate(names):
        if name not in index_of:
            raise IndexError_(f"gltfpack dropped LOD node {name}")
        node = doc["nodes"][index_of[name]]
        if k:
            node.setdefault("extensions", {})["KHR_node_visibility"] = {"visible": False}
        e = ([0.0] + list(errors))[k]
        lods.append({"node": name, "triangles": gltfio.node_triangles(doc, index_of[name]),
                     "error_m": round(e * extent, 3)})
    doc["extensionsUsed"] = sorted(set(doc.get("extensionsUsed", [])) | {"KHR_node_visibility"})
    out = gltfio.write_glb(doc, binary)
    os.makedirs(LOD_CACHE, exist_ok=True)
    with open(cached + ".glb", "wb") as f:
        f.write(out)
    with open(cached + ".json", "w", encoding="utf-8") as g:
        json.dump(lods, g)
    return out, with_vertices(cached + ".glb", lods)


def with_vertices(glb_path, lods):
    """render.lods entries with `vertices` (D23: vertex throughput binds first on weaker GPUs), read from the GLB."""
    with open(glb_path, "rb") as f:
        doc, _ = gltfio.read_glb(f.read())
    index_of = {n.get("name"): i for i, n in enumerate(doc["nodes"])}
    return [{"node": lv["node"], "triangles": lv["triangles"], "vertices": gltfio.node_vertices(doc, index_of[lv["node"]]),
             **{k: v for k, v in lv.items() if k not in ("node", "triangles")}} for lv in lods]


IMP_PIPELINE = 1  # bump when the impostor build changes what it produces
IMP_CACHE = os.path.join(LOD_CACHE, "impostors")
IMP_PENDING = os.path.join(LOD_CACHE, "impostors-pending")


def impostor_spec(cur, props):
    """Impostor parameters for a curated asset (05-impostors.md), or None."""
    if cur.get("use") != "scatter":
        return None
    return props.get("impostor_defaults", {}).get(cur.get("class"))


def impostor_key(raw_glb, spec):
    return sha256(raw_glb + json.dumps({"spec": spec, "pipeline": IMP_PIPELINE}, sort_keys=True).encode())


def load_impostor(key):
    d = os.path.join(IMP_CACHE, key)
    if not os.path.exists(os.path.join(d, "frame.json")):
        return None
    with open(os.path.join(d, "albedo.ktx2"), "rb") as a:
        albedo = a.read()
    with open(os.path.join(d, "normal.ktx2"), "rb") as n:
        normal = n.read()
    with open(os.path.join(d, "frame.json"), encoding="utf-8") as f:
        frame = json.load(f)
    return {"albedo": albedo, "normal": normal, "frame": frame}


def queue_impostor(key, raw_glb, texture_paths, spec):
    """Leaves a job for 'asset impostors': the uncompressed GLB, the textures it names, the spec."""
    import shutil
    os.makedirs(IMP_PENDING, exist_ok=True)
    with open(os.path.join(IMP_PENDING, f"{key}.glb"), "wb") as f:
        f.write(raw_glb)
    for t in texture_paths:
        dst = os.path.join(IMP_PENDING, os.path.basename(t))
        if not os.path.exists(dst):
            shutil.copyfile(t, dst)
    with open(os.path.join(IMP_PENDING, f"{key}.json"), "w", encoding="utf-8") as f:
        json.dump(spec, f)


def model_id(e):
    """The asset id without its colour variant: the 8 colour variants share geometry, hence one normal atlas."""
    variant = next((t[8:] for t in e["tags"] if t.startswith("variant:")), None)
    return e["id"][: -len(variant) - 1] if variant and e["id"].endswith("." + variant) else e["id"]


def publish_impostor(e, built, spec, lods, revs, pub, imp_textures):
    """Publishes an asset's impostor atlases (albedo per asset, normal per model) as shared-texture entries and returns
    (descriptor 'impostor' block, its render.lods level)."""
    frame = built["frame"]
    names = {}
    for kind, tex_id in (("albedo", f"{e['id']}.imp_albedo"), ("normal", f"{model_id(e)}.imp_normal")):
        rev = revs["textures"].setdefault(tex_id, 1)
        name = f"{tex_id}-{rev}.ktx2"
        data = built[kind]
        if tex_id in imp_textures and pub.sha.get(name) != sha256(data):
            raise IndexError_(f"{tex_id}: colour variants of {model_id(e)} rendered different normal atlases")
        pub.put(name, data)
        imp_textures[tex_id] = {"rev": rev, "file": name, "bytes": len(data),
                                "width": frame["cols"] * frame["view_px"], "height": frame["rows"] * frame["view_px"]}
        names[kind] = name
    last = lods[-1]["error_m"] if lods else 0.0
    level = {"node": None, "kind": "impostor", "triangles": 2, "vertices": 4,
             "error_m": round(max(last * spec["error_factor_vs_last_lod"], 2 * frame["radius"] / frame["view_px"]), 3)}
    block = {"albedo": names["albedo"], "normal": names["normal"], "grid": [frame["cols"], frame["rows"]],
             "view_px": frame["view_px"], "yaws": spec["yaws"], "elevations_deg": spec["elevations_deg"],
             "top": spec["top"], "center": frame["center"], "radius": frame["radius"]}
    return block, level


def build_impostors(blender, ktx, jobs=8):
    """Builds every pending impostor: one headless Blender batch for the views, then colour dilation, coverage-
    preserving mips and KTX2 encoding in parallel processes, into the cache that 'index' publishes from."""
    import concurrent.futures
    import shutil
    import subprocess
    if not os.path.isdir(IMP_PENDING):
        print("no impostor to build")
        return 0
    keys = sorted(f[:-5] for f in os.listdir(IMP_PENDING) if f.endswith(".json") and f != "jobs.json")
    if not keys:
        print("no impostor to build")
        return 0
    if not blender or not ktx:
        raise IndexError_("impostors need Blender 5.2 (--blender or env BLENDER) and ktx 4.4 (--ktx or env KTX)")
    by_spec = {}
    for k in keys:
        with open(os.path.join(IMP_PENDING, f"{k}.json"), encoding="utf-8") as f:
            by_spec.setdefault(json.dumps(json.load(f), sort_keys=True), []).append(k)
    for sp_text, ks in by_spec.items():
        job_file = os.path.join(IMP_PENDING, "jobs.json")
        with open(job_file, "w", encoding="utf-8") as f:
            json.dump({**json.loads(sp_text), "jobs": [{"glb": os.path.join(IMP_PENDING, f"{k}.glb"),
                                                        "out": os.path.join(IMP_PENDING, k + "_out")} for k in ks]}, f)
        print(f"rendering {len(ks)} impostor(s) in Blender...", flush=True)
        subprocess.run([blender, "-b", "--factory-startup", "--python",
                        os.path.join(os.path.dirname(os.path.abspath(__file__)), "imp_render.py"), "--", job_file],
                       check=True, capture_output=True)
        with concurrent.futures.ProcessPoolExecutor(max_workers=jobs) as pool:
            for n, k in enumerate(pool.map(_finish_impostor, [(ktx, k) for k in ks]), 1):
                if n % 20 == 0 or n == len(ks):
                    print(f"  {n}/{len(ks)} encoded", flush=True)
    shutil.rmtree(IMP_PENDING)
    print(f"{len(keys)} impostor(s) built into {IMP_CACHE}")
    return 0


def _finish_impostor(job):
    import shutil
    import tempfile
    import impostor
    ktx, key = job
    prefix = os.path.join(IMP_PENDING, key + "_out")
    with open(prefix + ".json", encoding="utf-8") as f:
        frame = json.load(f)
    dst = os.path.join(IMP_CACHE, key)
    os.makedirs(dst, exist_ok=True)
    for kind, srgb in (("albedo", True), ("normal", False)):
        img = impostor.dilate(impostor.read_png_rgba(f"{prefix}_{kind}.png"))
        levels = impostor.mip_chain(img, frame["cols"], frame["rows"], preserve=True)
        with tempfile.TemporaryDirectory() as tmp:
            impostor.encode_ktx2(ktx, levels, os.path.join(dst, f"{kind}.ktx2"), srgb, tmp)
    shutil.copyfile(prefix + ".json", os.path.join(dst, "frame.json"))  # written last: marks the build complete
    return key


TILES = os.path.join(ROOT, "curation", "tiles.json")
TILE_SLOTS = {"cell", "edge", "vertex", "multi", "wall_mount", "free"}
TILE_OPENINGS = {"door", "gate", "window", "arch"}


def load_tiles():
    """curation/tiles.json (06-tiles.md): ordered regex rules for the Dungeon Pack."""
    if not os.path.exists(TILES):
        return {"rules": [], "grid": {}, "shared_covers": []}
    with open(TILES, encoding="utf-8") as f:
        cfg = json.load(f)
    for rule in cfg["rules"]:
        rule["_re"] = re.compile(rule["match"])
        t = rule.get("tile", {})
        if "slot" in t and t["slot"] not in TILE_SLOTS:
            raise IndexError_(f"curation/tiles.json: unknown slot '{t['slot']}' in {rule['match']}")
        if "opening" in t and t["opening"] not in TILE_OPENINGS:
            raise IndexError_(f"curation/tiles.json: unknown opening '{t['opening']}' in {rule['match']}")
    return cfg


def curate_tile(asset_id, cfg):
    """Merged rules for an id: 'tile', 'mount', 'light', 'grid' merged field by field; 'tags' and 'drop_tags' summed."""
    out = {}
    for rule in cfg["rules"]:
        if not rule["_re"].search(asset_id):
            continue
        for key in ("tile", "mount", "light", "grid"):
            if key in rule:
                out.setdefault(key, {}).update(rule[key])
        for key in ("tags", "drop_tags"):
            out.setdefault(key, [])
            out[key] += [t for t in rule.get(key, []) if t not in out[key]]
    return out


def merge_tags(tags, cur, asset_id):
    """Asset tags + the tile curation's tags (minus its drop_tags) + family/state sibling grouping."""
    name = asset_id.split(".", 2)[2]
    m = re.search(r"_(decorated[a-z]?|broken(?:_[ab])?|tablecloth)(?:_.*)?$", name)
    state = "plain" if not m else ("decorated" if m.group(1).startswith("decorated") else
                                   "broken" if m.group(1).startswith("broken") else "tablecloth")
    family = name[: m.start()] if m else name
    extra = [t for t in cur.get("tags", []) if t not in cur.get("drop_tags", [])] + [f"family:{family}", f"state:{state}"]
    return tags + [t for t in extra if t not in tags]


def _snap(v, step=0.5):
    return round(v / step) * step


def build_tile(e, doc, binary, cur, cfg):
    """The descriptor's 'tile' / 'mount' / 'light' blocks for one Dungeon Pack piece (06-tiles.md), measured where the
    rules say so. Declared covers on the shared list must equal the measured covers."""
    import tiles
    out = {}
    b = e["stats"]["bounds"]
    size = [b[1][k] - b[0][k] for k in range(3)]
    grid = {**cfg.get("grid", {}), **cur.get("grid", {})}
    cell, level = grid.get("cell_m", 4), grid.get("level_m", 4)
    t = cur.get("tile")
    tris = None
    if t:
        tris = tiles.triangles(doc, binary)
        block = {"grid": {"cell_m": cell, "level_m": level}, "slot": t["slot"]}
        anchor = {"at": t.get("anchor_at", "cell_center"), "offset_m": t.get("offset_m", [0, 0, 0])}
        if t["slot"] in ("edge", "vertex", "wall_mount"):
            measured = tiles.derive_covers(tiles.floor_plan(tris), half_edge_m=cell / 2)
            name = e["id"].split(".", 2)[2]
            declared = t.get("covers")
            if name in cfg.get("shared_covers", []) and declared is not None and sorted(declared) != sorted(measured):
                raise IndexError_(f"{e['id']}: declared covers {declared} != measured {measured} (shared list)")
            block["covers"] = sorted(declared if declared is not None else measured, key=tiles.HALF_EDGES.index)
        if "footprint" in t:
            block["footprint"] = t["footprint"]
        elif t["slot"] in ("cell", "multi") and t.get("walk") != "stair":
            block["footprint"] = [max(0.5, _snap(size[0] / cell)), max(0.5, _snap(size[2] / cell)), 1]
        if t.get("walk") == "stair":
            prof = tiles.stair_profile(tris)
            lo, hi = round(prof["from_m"] / level) * level, round(prof["to_m"] / level) * level
            levels = int(round((hi - lo) / level)) + 1
            block["footprint"] = [1, max(1, int(round(size[2] / cell))), levels]
            anchor["offset_m"] = t.get("offset_m", [0, 0, round(-(b[0][2] + b[1][2]) / 2, 3)])
            down = {"+z": "-z", "-z": "+z"}[prof["axis"]]
            block["connectors"] = [{"side": down, "index": 0, "level": 0, "type": "stair_bottom"},
                                   {"side": prof["axis"], "index": 0, "level": levels - 1, "type": "stair_top"}]
            block["walk"] = {"kind": "ramp", "axis": prof["axis"], "from_m": lo, "to_m": hi}
            over = round(max(0.0, (size[0] - cell) / 2), 2)
            if over:
                block["side_overlap_m"] = over
        elif t.get("walk") == "auto":
            block["walk"] = {"kind": "flat", "height_m": tiles.walk_height(tris)}
        elif t.get("walk") == "top":  # grates: the walkable surface is the piece's top, above the pit's faces
            block["walk"] = {"kind": "flat", "height_m": round(b[1][1], 3)}
        elif t.get("walk") == "blocked":
            block["walk"] = {"kind": "blocked"}
        else:
            block["walk"] = {"kind": "none"}
        block["anchor"] = anchor
        for k in ("opening", "faces", "symmetry"):
            if k in t:
                block[k] = t[k]
        block.setdefault("faces", "both")
        block.setdefault("symmetry", "none")
        block["joint_overlap_m"] = 0.5
        out["tile"] = dict(sorted(block.items()))
    if "mount" in cur:
        m = cur["mount"]
        out["mount"] = {"anchor": m["anchor"], "height_m": m["height_m"], "depth_m": round(max(0.0, b[1][2]), 3)}
    if "light" in cur:
        lt = cur["light"]
        pos = [round((b[0][0] + b[1][0]) / 2, 3), round(b[1][1] - 0.1, 3), round((b[0][2] + b[1][2]) / 2, 3)] \
            if lt.get("at", "top") == "top" else lt["offset_m"]
        out["light"] = {"pos": pos, "radius_m": lt["radius_m"], "color": lt["color"], "estimated": lt.get("at") == "top"}
    return out


def load_revisions():
    if not os.path.exists(REVISIONS):
        return {"assets": {}, "textures": {}}
    with open(REVISIONS, encoding="utf-8") as f:
        return json.load(f)


def save_revisions(revs):
    with open(REVISIONS, "w", encoding="utf-8", newline="\n") as f:
        json.dump({k: dict(sorted(revs[k].items())) for k in ("assets", "textures")}, f, indent=1)
        f.write("\n")


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def latest_catalogue():
    pointer = os.path.join(OUT, "catalogue.json")
    if not os.path.exists(pointer):
        return None
    with open(pointer, encoding="utf-8") as f:
        p = json.load(f)
    with open(os.path.join(OUT, p["catalogue"]), encoding="utf-8") as f:
        return json.load(f)


class Publisher:
    """Writes immutable files into build/assets/. A name already published with other bytes is refused (Unbumped)."""

    def __init__(self, previous):
        self.known = dict(previous["sha256"]) if previous else {}
        self.sha = {}
        self.unbumped = []
        self.written = 0

    def put(self, name, data):
        digest = sha256(data)
        before = self.known.get(name)
        path = os.path.join(OUT, name)
        if before is None and os.path.exists(path):
            with open(path, "rb") as f:
                before = sha256(f.read())
        if before is not None and before != digest:
            self.unbumped.append(name)
            return
        if before is None:
            with open(path, "wb") as f:
                f.write(data)
            self.written += 1
        self.sha[name] = digest


def json_bytes(obj, compact=False):
    text = json.dumps(obj, separators=(",", ":"), ensure_ascii=False) if compact else \
        json.dumps(obj, indent=1, ensure_ascii=False)
    return (text + "\n").encode("utf-8")


# ---------------------------------------------------------------- index

def classify(doc, clips):
    if clips:
        return "animset"
    if doc.get("skins"):
        return "character"
    return "prop"


def bind_named_textures(doc, images, source, rel):
    """KayKit ships some GLBs without their texture (Mystery Monthly 4 Orc Raider: material `orc_texture_A`, the PNG in
    the drop's textures/ folder). An untextured material named exactly like a PNG under the same top-level folder gets
    that PNG as its base colour; the nearest one (longest shared path) wins. Returns the bound PNG paths (relative)."""
    pngs = _pack_pngs(source, rel.replace("\\", "/").split("/")[0])
    bound = []
    for m in doc.get("materials", []):
        pbr = m.setdefault("pbrMetallicRoughness", {})
        cands = pngs.get((m.get("name") or "").lower())
        if "baseColorTexture" in pbr or not cands:
            continue
        here = os.path.dirname(rel).replace("\\", "/")
        best = max(cands, key=lambda c: len(os.path.commonprefix([here, os.path.dirname(c)])))
        with open(os.path.join(source, best), "rb") as f:
            data = f.read()
        doc.setdefault("images", []).append({"uri": os.path.basename(best)})
        images[len(doc["images"]) - 1] = (os.path.basename(best), data)
        doc.setdefault("textures", []).append({"source": len(doc["images"]) - 1})
        pbr["baseColorTexture"] = {"index": len(doc["textures"]) - 1}
        bound.append(best)
    return bound


_PNG_INDEX = {}


def _pack_pngs(source, top):
    """{lower-case stem: [relative paths]} of every PNG under one top-level folder of the collection (cached)."""
    key = (source, top)
    if key not in _PNG_INDEX:
        found = {}
        for root, _, files in os.walk(os.path.join(source, top)):
            for f in files:
                if f.lower().endswith(".png"):
                    rel = os.path.relpath(os.path.join(root, f), source).replace("\\", "/")
                    found.setdefault(os.path.splitext(f)[0].lower(), []).append(rel)
        _PNG_INDEX[key] = found
    return _PNG_INDEX[key]


def check_textures_resolve(asset_id, kind, doc, images):
    """Every material that samples a texture resolves it (an embedded image or a loaded URI), and a character material
    that samples none carries an explicit colour (baseColorFactor or emissive): else it renders flat white (AVATR,
    orcraider). Returns the problems."""
    bad = []
    imgs = doc.get("images", [])
    for m in doc.get("materials", []):
        pbr = m.get("pbrMetallicRoughness", {})
        t = pbr.get("baseColorTexture")
        if t is not None:
            tex = doc.get("textures", [])[t["index"]] if t["index"] < len(doc.get("textures", [])) else {}
            src = tex.get("source")
            if src is None or src >= len(imgs) or not ("bufferView" in imgs[src] or src in images):
                bad.append(f"{asset_id}: material {m.get('name')!r} samples an unresolved texture")
        elif kind == "character" and "baseColorFactor" not in pbr and "emissiveFactor" not in m:
            bad.append(f"{asset_id}: character material {m.get('name')!r} has no texture and no colour (renders white)")
    return bad


def check_batchable(curated):
    """D21: a curated asset is one draw per (asset, LOD level) under thin instancing, so its GLB has exactly one
    material, and every curated GLB of a pack names the same texture set (one atlas per pack). curated: [(id, pack,
    material count, texture files)]. Returns the violations, [] when the invariant holds."""
    bad = [f"{i}: {m} material(s), expected 1" for i, _, m, _ in curated if m != 1]
    by_pack = {}
    for i, pack, _, tex in curated:
        by_pack.setdefault(pack, {}).setdefault(tuple(tex), []).append(i)
    for pack, sets in sorted(by_pack.items()):
        if len(sets) > 1:
            bad.append(f"pack {pack}: curated GLBs name {len(sets)} texture sets: " + "; ".join(
                f"{list(t)} ({len(ids)}, e.g. {ids[0]})" for t, ids in sorted(sets.items(), key=lambda kv: -len(kv[1]))))
    return bad


def index(source, gltfpack=None):
    fmt_rev = format_revision()  # first: nothing is written under a revision the contract does not describe yet
    entries = discover(source)
    revs = load_revisions()
    os.makedirs(OUT, exist_ok=True)
    previous = latest_catalogue()
    pub = Publisher(previous)

    # First pass: read every source, collect textures (deduplicated by content within a pack) and rig joint sets.
    loaded, textures, tex_by_digest = [], {}, {}
    rig_sets = {}
    scales = load_scales()
    props = load_props()
    tile_rules = load_tiles()
    unresolved = []
    for e in entries:
        doc, binary, images = gltfio.load(os.path.join(source, e["source"]))
        e["bound_textures"] = bind_named_textures(doc, images, source, e["source"])
        unresolved += check_textures_resolve(e["id"], classify(doc, gltfio.clips(doc, binary)), doc, images)
        e["scale"] = scales["assets"].get(e["id"], scales["packs"].get(e["pack"], 1.0))
        if e["scale"] != 1.0:
            if e["source"].lower().endswith(".glb"):
                raise IndexError_(f"{e['id']}: world scale on a .glb source is not supported yet")
            doc = gltfio.with_root_scale(doc, e["scale"], WORLD_SCALE_NODE)
        e["clips"] = gltfio.clips(doc, binary)
        e["kind"] = classify(doc, e["clips"])
        e["joints"] = gltfio.joint_names(doc)
        e["rest"] = gltfio.joint_rest(doc)
        e["stats"] = gltfio.stats(doc)
        e["footprint"] = gltfio.footprint(doc, binary) if e["kind"] == "prop" else 0.0
        e["tex"] = {}
        for i, (uri, data) in images.items():
            key = (e["pack"], sha256(data))
            if key not in tex_by_digest:
                stem = snake(os.path.splitext(os.path.basename(uri))[0])
                tex_id = f"kk.{e['pack']}.{stem}"
                n = 2
                while tex_id in textures:  # same file name, other bytes, same pack
                    tex_id, n = f"kk.{e['pack']}.{stem}_{n}", n + 1
                tex_by_digest[key] = tex_id
                textures[tex_id] = {"data": data, "size": gltfio.png_size(data)}
            e["tex"][i] = tex_by_digest[key]
        if e["kind"] == "animset" and e["pack"] == CANONICAL_PACK:
            rig = next((t[4:] for t in e["tags"] if t.startswith("rig:")), None)
            if rig:
                rig_sets.setdefault(rig, e["rest"])
        loaded.append((e, doc, binary))

    if unresolved:
        raise IndexError_(f"{len(unresolved)} unresolved texture(s): " + " | ".join(unresolved[:10]))
    for tex_id in textures:
        revs["textures"].setdefault(tex_id, 1)
    tex_files = {}
    for tex_id, t in textures.items():
        name = f"{tex_id}-{revs['textures'][tex_id]}.png"
        pub.put(name, t["data"])
        tex_files[tex_id] = name

    assets = {}
    pending_impostors = []
    curated = []  # (id, pack, materials, textures) of every curated asset: the D21 batching invariant
    imp_textures = {}  # texture id -> catalogue texture entry (impostor atlases)
    for e, doc, binary in loaded:
        rev = revs["assets"].setdefault(e["id"], 1)
        glb_name, desc_name = f"{e['id']}-{rev}.glb", f"{e['id']}-{rev}.json"
        if e["source"].lower().endswith(".glb") and not e["bound_textures"]:
            with open(os.path.join(source, e["source"]), "rb") as f:
                glb = f.read()
        else:
            for i, tex_id in e["tex"].items():
                img = doc["images"][i]
                img["uri"] = tex_files[tex_id]
                img.pop("bufferView", None)
            glb = gltfio.write_glb(doc, binary)
        cur = curate(e["id"], props)
        raw_glb = glb
        lods = []
        lod_errors = lod_spec(cur, props)
        if lod_errors:
            b = e["stats"]["bounds"]
            extent = max(b[1][k] - b[0][k] for k in range(3))
            glb, lods = build_lods(glb, lod_errors, extent, gltfpack)
            lods = [dict(level) for level in lods]
        pub.put(glb_name, glb)

        impostor = None
        imp = impostor_spec(cur, props)
        if imp:
            key = impostor_key(raw_glb, imp)
            built = load_impostor(key)
            if built is None:
                queue_impostor(key, raw_glb, [os.path.join(OUT, tex_files[t]) for t in e["tex"].values()], imp)
                pending_impostors.append(e["id"])
                continue  # its descriptor waits for the impostor: never publish it twice under one revision
            impostor, level = publish_impostor(e, built, imp, lods, revs, pub, imp_textures)
            lods.append(level)

        rig, rest_off = match_rig(e["rest"], rig_sets) if e["rest"] else (None, [])
        tags = [t for t in e["tags"] if not t.startswith("rig:")]
        if rig:
            tags.append(f"rig:{rig}")
        tags.append(f"kind:{e['kind']}")
        tags += curated_tags(cur)
        if cur.get("class") == "grass":
            field = props.get("grass_density", {}).get("field_max_tris", 44)
            tags.append("grass_density:" + ("field" if e["stats"]["triangles"] <= field else "clump"))
        tile_cur = curate_tile(e["id"], tile_rules)
        tile_extra = build_tile(e, doc, binary, tile_cur, tile_rules) if tile_cur else {}
        if tile_cur:
            tags = merge_tags(tags, tile_cur, e["id"])
        tex_list = sorted(set(e["tex"].values()))
        st = e["stats"]
        desc = {
            "schema": DESCRIPTOR_SCHEMA,
            "id": e["id"],
            "rev": rev,
            "kind": e["kind"],
            "pack": e["pack"],
            "processed": bool(lods),
            "frame": FRAME,
            "tags": tags,
            "source": {"collection": COLLECTION, "file": e["source"], "duplicates": e.get("duplicates", []),
                       "license": "CC0-1.0", **({"scale": e["scale"]} if e["scale"] != 1.0 else {}),
                       **({"bound_textures": e["bound_textures"]} if e["bound_textures"] else {})},
            "render": {
                "glb": glb_name,
                "bytes": len(glb),
                "triangles": st["triangles"],
                "vertices": st["vertices"],
                "draw_calls": st["draw_calls"],
                "textures": [tex_files[t] for t in tex_list],
                "embedded_textures": len(doc.get("images", [])) - len(e["tex"]),
                "lods": lods,
            },
            "bounds": {"render": st["bounds"]},
        }
        if impostor:
            desc["impostor"] = impostor
        desc.update(tile_extra)
        if e["kind"] in ("character", "animset"):
            desc["rig"] = {"name": rig, "joints": e["joints"], "rest_differs": rest_off}
        if e["kind"] == "character":
            desc["parts"] = [n["name"] for n in doc.get("nodes", []) if "mesh" in n]
        if e["kind"] == "animset":
            desc["clips"] = e["clips"]
        pub.put(desc_name, json_bytes(desc))
        assets[e["id"]] = {
            "rev": rev,
            "kind": e["kind"],
            "tags": tags,
            "descriptor": desc_name,
            "glb": glb_name,
            "textures": [tex_files[t] for t in tex_list],
            "triangles": st["triangles"],
            "bytes": len(glb),
            "bounds": st["bounds"],
        }
        if e["scale"] != 1.0:
            assets[e["id"]]["scale"] = e["scale"]
        if e["kind"] == "prop":
            assets[e["id"]]["footprint_m"] = e["footprint"]
        if cur.get("use") == "scatter":
            assets[e["id"]]["scatter"] = scatter_hints(cur, props, e["footprint"])
        if impostor:
            assets[e["id"]]["impostor"] = {"albedo": impostor["albedo"], "normal": impostor["normal"]}
        if "tile" in tile_extra:
            t = tile_extra["tile"]
            assets[e["id"]]["tile"] = {k: t[k] for k in ("slot", "covers", "opening") if k in t}
        if cur or tile_cur:
            curated.append((e["id"], e["pack"], len(doc.get("materials", [])), [tex_files[t] for t in tex_list]))

    bad = check_batchable(curated)
    if bad:
        raise IndexError_(f"D21 batching invariant: {len(bad)} violation(s): " + " | ".join(bad[:10]))

    if pending_impostors:
        print(f"{len(pending_impostors)} impostor(s) to build (first: {pending_impostors[:3]}): run "
              f"'python scripts/asset.py impostors', then index again. Nothing published.", file=sys.stderr)
        return 1
    if pub.unbumped:
        listing = os.path.join(ROOT, "build", "unbumped.txt")
        ids = sorted({n.rsplit("-", 1)[0] for n in pub.unbumped})
        with open(listing, "w", encoding="utf-8", newline="\n") as f:
            f.write("\n".join(ids) + "\n")
        print(f"Unbumped: {len(pub.unbumped)} published name(s) of {len(ids)} id(s) would get new bytes; bump their "
              f"revision in revisions.json (ids listed in {listing}). First: {pub.unbumped[:5]}", file=sys.stderr)
        return 1
    save_revisions(revs)

    tex_table = {
        t: {"rev": revs["textures"][t], "file": tex_files[t], "bytes": len(textures[t]["data"]),
            "width": textures[t]["size"][0] if textures[t]["size"] else None,
            "height": textures[t]["size"][1] if textures[t]["size"] else None}
        for t in sorted(textures)
    }
    tex_table.update(imp_textures)
    tex_table = dict(sorted(tex_table.items()))
    body = {"format_revision": fmt_rev, "assets": dict(sorted(assets.items())), "textures": tex_table,
            "sha256": dict(sorted(pub.sha.items()))}
    if previous and {k: previous.get(k) for k in body} == body:
        print(f"unchanged: catalogue {previous['version']} ({len(assets)} assets, {len(textures)} textures)")
        return 0
    version = previous["version"] + 1 if previous else 1
    cat = {"schema": CATALOGUE_SCHEMA, "version": version, **body}
    with open(os.path.join(OUT, f"catalogue-{version}.json"), "wb") as f:
        f.write(json_bytes(cat, compact=True))
    with open(os.path.join(OUT, "catalogue.json"), "wb") as f:
        f.write(json_bytes({"schema": CATALOGUE_SCHEMA, "version": version, "catalogue": f"catalogue-{version}.json"}))
    kinds = {}
    for a in assets.values():
        kinds[a["kind"]] = kinds.get(a["kind"], 0) + 1
    print(f"catalogue {version}: {len(assets)} assets {kinds}, {len(textures)} textures, {pub.written} files written")
    return 0


# ---------------------------------------------------------------- bump

def bump(ids):
    """Raise the revision of each asset or texture id in revisions.json. A texture cascades to every asset of the
    latest catalogue whose GLB names it (the GLB carries the texture's file name, so it must be republished too)."""
    revs = load_revisions()
    cat = latest_catalogue()
    bumped = set()
    for i in ids:
        if i in revs["textures"]:
            revs["textures"][i] += 1
            bumped.add(i)
            if cat is None:
                raise IndexError_("no catalogue: cannot find the assets using this texture")
            old = cat["textures"][i]["file"]
            for asset_id, a in cat["assets"].items():
                if old in a["textures"] and asset_id not in bumped:
                    revs["assets"][asset_id] += 1
                    bumped.add(asset_id)
        elif i in revs["assets"]:
            if i not in bumped:
                revs["assets"][i] += 1
                bumped.add(i)
        else:
            raise IndexError_(f"'{i}' is neither an asset nor a texture in revisions.json")
    save_revisions(revs)
    print(f"bumped {len(bumped)} revision(s); run 'asset index' to publish them")
    return 0


# ---------------------------------------------------------------- serve

DECODERS = os.path.join(ROOT, "decoders")
DECODERS_LOCK = os.path.join(ROOT, "decoders.lock.json")
DECODERS_PREFIX = "/_decoders/"


def fetch_decoders(force=False):
    """Downloads the Babylon decoders pinned in decoders.lock.json into decoders/babylon-<version>/, checking each
    file's SHA-256. A file already present with the right hash is kept."""
    import urllib.request
    with open(DECODERS_LOCK, encoding="utf-8") as f:
        lock = json.load(f)
    root = os.path.join(DECODERS, f"babylon-{lock['babylon']}")
    for rel, digest in lock["sha256"].items():
        dst = os.path.join(root, *rel.split("/"))
        if not force and os.path.exists(dst):
            with open(dst, "rb") as f:
                if sha256(f.read()) == digest:
                    continue
        with urllib.request.urlopen(lock["source"] + rel) as res:
            data = res.read()
        if sha256(data) != digest:
            raise IndexError_(f"{rel}: SHA-256 mismatch against decoders.lock.json")
        os.makedirs(os.path.dirname(dst), exist_ok=True)
        with open(dst, "wb") as f:
            f.write(data)
        print(f"fetched {rel} ({len(data)} B)")
    print(f"decoders ready: {root}")
    return 0


class Handler(http.server.SimpleHTTPRequestHandler):
    extensions_map = {**http.server.SimpleHTTPRequestHandler.extensions_map,
                      ".glb": "model/gltf-binary", ".ktx2": "image/ktx2", ".json": "application/json",
                      ".png": "image/png", ".br": "application/octet-stream", ".wasm": "application/wasm",
                      ".js": "text/javascript"}

    def __init__(self, *args, **kwargs):
        super().__init__(*args, directory=OUT, **kwargs)

    def translate_path(self, path):
        # /_decoders/babylon-<version>/... is served from decoders/ (fetch-decoders), everything else from build/assets.
        clean = path.split("?")[0].split("#")[0]
        if clean.startswith(DECODERS_PREFIX):
            rel = os.path.normpath(clean[len(DECODERS_PREFIX):]).lstrip("\\/")
            if rel.startswith(".."):
                return os.path.join(DECODERS, "__denied__")
            return os.path.join(DECODERS, rel)
        return super().translate_path(path)

    def end_headers(self):
        self.send_header("Access-Control-Allow-Origin", "*")
        name = os.path.basename(self.path.split("?")[0])
        if name == "catalogue.json":
            self.send_header("Cache-Control", "no-cache")
        else:  # every other published name is immutable (ASSET_FORMAT §3)
            self.send_header("Cache-Control", "public, max-age=31536000, immutable")
        super().end_headers()

    def list_directory(self, path):
        self.send_error(404)

    def log_message(self, fmt, *args):
        if os.environ.get("ASSET_SERVE_LOG"):
            super().log_message(fmt, *args)


def serve(host, port):
    if not os.path.exists(os.path.join(OUT, "catalogue.json")):
        print(f"no catalogue in {OUT}: run 'python scripts/asset.py index' first", file=sys.stderr)
        return 2
    server = http.server.ThreadingHTTPServer((host, port), Handler)
    print(f"asset serve: http://{host}:{port}/catalogue.json  ({OUT})")
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    return 0


def main(argv=None):
    ap = argparse.ArgumentParser(prog="asset", description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("index", help="v0 catalogue over the raw KayKit glTF")
    p.add_argument("--gltfpack", default=os.environ.get("GLTFPACK"),
                   help="gltfpack 1.3 executable, for curated LODs (default: env GLTFPACK); cached builds need none")
    p.add_argument("--source", default=os.environ.get("KAYKIT_ROOT"),
                   help="KayKit collection root (default: env KAYKIT_ROOT)")
    p = sub.add_parser("bump", help="raise revisions (a texture cascades to the GLBs using it)")
    p.add_argument("ids", nargs="+")
    p = sub.add_parser("impostors", help="build the pending impostors (headless Blender + ktx), for 'index'")
    p.add_argument("--blender", default=os.environ.get("BLENDER"))
    p.add_argument("--ktx", default=os.environ.get("KTX"))
    p = sub.add_parser("fetch-decoders", help="download the pinned Babylon decoders (decoders.lock.json)")
    p.add_argument("--force", action="store_true")
    p = sub.add_parser("serve", help="serve build/assets/ (and the decoders under /_decoders/)")
    p.add_argument("--host", default="127.0.0.1")
    p.add_argument("--port", type=int, default=DEFAULT_PORT)
    args = ap.parse_args(argv)
    if args.cmd == "index":
        if not args.source or not os.path.isdir(args.source):
            print("KayKit root not found: pass --source or set KAYKIT_ROOT", file=sys.stderr)
            return 2
        try:
            return index(args.source, args.gltfpack)
        except (IndexError_, gltfio.GltfError) as ex:
            print(f"index failed: {ex}", file=sys.stderr)
            return 1
    if args.cmd == "bump":
        ids = []
        for a in args.ids:  # '@file' = one id per line (e.g. build/unbumped.txt)
            if a.startswith("@"):
                with open(a[1:], encoding="utf-8") as f:
                    ids += [line.strip() for line in f if line.strip()]
            else:
                ids.append(a)
        try:
            return bump(ids)
        except IndexError_ as ex:
            print(f"bump failed: {ex}", file=sys.stderr)
            return 1
    if args.cmd == "impostors":
        try:
            return build_impostors(args.blender, args.ktx)
        except IndexError_ as ex:
            print(f"impostors failed: {ex}", file=sys.stderr)
            return 1
    if args.cmd == "fetch-decoders":
        try:
            return fetch_decoders(args.force)
        except IndexError_ as ex:
            print(f"fetch-decoders failed: {ex}", file=sys.stderr)
            return 1
    return serve(args.host, args.port)


if __name__ == "__main__":
    sys.exit(main())
