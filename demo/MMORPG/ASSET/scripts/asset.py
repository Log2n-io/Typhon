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
import math
import os
import re
import struct
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import gltfio  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))  # demo/MMORPG/ASSET
OUT = os.environ.get("ASSET_OUT") or os.path.join(ROOT, "build", "assets")  # ASSET_OUT: a preview publish elsewhere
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

# Custom packs (revision 61): models built by our own Blender scripts (custom/<sub>/<name>.py), exported by
# custom/build.py to build/custom/<pack folder>/. Same layout as a KayKit pack; ids `cu.<pack>.<name>`.
CUSTOM_ROOT = os.path.join(ROOT, "build", "custom")
CUSTOM_PACKS = {
    "Custom Steampunk": "steam",
    "Custom Characters": "chars",
}
CUSTOM_COLLECTION = "MMORPG custom models (custom/*.py)"


def src_path(source, rel):
    """Absolute path of a source file: custom packs live under CUSTOM_ROOT, everything else in the KayKit collection."""
    return os.path.join(CUSTOM_ROOT if rel.split("/")[0] in CUSTOM_PACKS else source, rel)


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
    roots = [(source, PACKS)] + ([(CUSTOM_ROOT, CUSTOM_PACKS)] if os.path.isdir(CUSTOM_ROOT) else [])
    for root, packs in roots:
        for pack_dir in sorted(os.listdir(root)):
            full = os.path.join(root, pack_dir)
            if not os.path.isdir(full):
                continue
            if pack_dir not in packs:
                raise IndexError_(f"unknown pack folder '{pack_dir}' in {root}: add it to PACKS / CUSTOM_PACKS in asset.py")
            for dirpath, dirnames, filenames in os.walk(full):
                dirnames[:] = sorted(d for d in dirnames if d.lower() not in SKIP_FOLDERS)
                for fn in sorted(filenames):
                    if fn.lower().endswith((".gltf", ".glb")):
                        rel = os.path.relpath(os.path.join(dirpath, fn), root).replace("\\", "/")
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
    path = src_path(source, rel)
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
    custom = parts[0] in CUSTOM_PACKS
    pack = CUSTOM_PACKS[parts[0]] if custom else PACKS[parts[0]]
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
    asset_id = f"{'cu' if custom else 'kk'}.{pack}.{name}" + (f".{variant}" if variant else "")
    return {"id": asset_id, "pack": pack, "source": rel, "tags": tags}


# ---------------------------------------------------------------- revisions and publish

SCALES = os.path.join(ROOT, "curation", "scale.json")
WORLD_SCALE_NODE = "kk_world_scale"


def load_scales():
    """Curated world-scale factors (D15): {"packs": {pack: f}, "rules": [(regex, f)], "assets": {id: f}}; anything
    unlisted is 1. Precedence: an `assets` entry, else the LAST matching rule (revision 37: object classes inside a pack,
    e.g. Hex props vs Hex buildings), else the pack."""
    if not os.path.exists(SCALES):
        return {"packs": {}, "rules": [], "assets": {}}
    with open(SCALES, encoding="utf-8") as f:
        s = json.load(f)
    unknown = set(s.get("packs", {})) - set(PACKS.values()) - set(CUSTOM_PACKS.values())
    if unknown:
        raise IndexError_(f"curation/scale.json: unknown pack(s) {sorted(unknown)}")
    rules = [(re.compile(r["match"]), float(r["factor"])) for r in s.get("rules", [])]
    return {"packs": s.get("packs", {}), "rules": rules, "assets": s.get("assets", {})}


def scale_of(scales, asset_id, pack):
    """The world-scale factor of one id (load_scales precedence)."""
    if asset_id in scales["assets"]:
        return scales["assets"][asset_id]
    f = scales["packs"].get(pack, 1.0)
    for rx, factor in scales.get("rules", []):
        if rx.search(asset_id):
            f = factor
    return f


PROPS = os.path.join(ROOT, "curation", "props.json")
CURATED_TAG_KEYS = ("class", "shape", "biome", "use", "kit", "building", "style", "season")
KNOWN_VALUES = {
    "class": {"tree", "bush", "rock", "grass", "flower", "mushroom", "log", "tree_cluster", "landform", "building",
              "ruin", "town_wall", "fence", "clutter", "weapon", "ammo", "effect", "emplacement", "gear", "water_plant", "sapling", "ground_cover",
              "pebbles", "gate", "signpost", "bench", "lantern", "litter", "fern", "stall", "vehicle"},
    "shape": {"broadleaf_round", "broadleaf_box", "umbrella", "conifer_stacked", "pine", "bare"},
    "biome": {"temperate", "boreal", "arid", "alpine", "swamp", "shore"},
    "use": {"scatter", "dressing", "building", "terrain", "weapon", "effect"},
    "style": {"fantasy", "modern", "scifi", "toy"},
    "season": {"autumn", "winter", "spring", "dead"},
    "kit": {"lair", "ruin", "street", "camp"},
    "building": {"home", "tavern", "blacksmith", "market", "townhall", "church", "shrine", "barracks", "archery", "stables",
                 "workshop", "mill", "mine", "farm", "well", "tower", "castle", "docks", "bridge", "stage", "tent",
                 "scaffolding"},
}


WEAPON_HANDS = {"main", "off", "both"}
WEAPON_FAMILIES = {"1h", "2h", "dual", "bow", "crossbow", "rifle", "pistol", "shotgun", "heavy", "thrown", "staff", "wand",
                   "shield", "unarmed", "tool"}


def weapon_block(cur, asset_id):
    """The descriptor's `weapon` block (08-characters.md §5): hand and family from curation, grip identity (KayKit
    authors held props around the hand slot) until AVATR verifies it, `for_rig` from the `_large` suffix."""
    w = cur.get("weapon")
    if not w:
        return None
    import slots
    out = {"hand": w["hand"], "family": w["family"], "grip": {"pos": [0, 0, 0], "rot": [0, 0, 0, 1]},
           "grip_verified": w.get("grip_verified", False), "sheath": slots.sheath(w["hand"], w["family"]),
           "for_rig": "large" if asset_id.split(".")[-1].endswith("_large") else "medium"}
    if "hand_scale" in w:  # revision 19: uniform scale applied only while held (platformer bombs, head-sized)
        out["hand_scale"] = w["hand_scale"]
    out["hand_scale_by_rig"] = slots.hand_scale_by_rig(out["for_rig"])  # revision 23: Medium props in Large hands
    return out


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
        if "weapon" in rule:
            w = rule["weapon"]
            if (w.get("hand") not in WEAPON_HANDS or w.get("family") not in WEAPON_FAMILIES
                    or set(w) - {"hand", "family", "grip_verified", "hand_scale"}
                    or not isinstance(w.get("grip_verified", False), bool)
                    or not 0 < w.get("hand_scale", 1) <= 4):
                raise IndexError_(f"curation/props.json: bad weapon block {w} in rule {rule['match']}")
        if "scatter" in rule and rule["scatter"] not in props["scatter_defaults"]:
            raise IndexError_(f"curation/props.json: unknown scatter class '{rule['scatter']}'")
    return props


DERIVED = {}  # derived id -> (source id, rule) (curation/derived.json), filled by derived_entries


def derived_entries(entries):
    """Derived assets (curation/derived.json, revision 32): for every rule and every discovered source id it matches, an
    entry `mm.<pack>.<model>_<suffix>[.<variant>]` reading the same source, with the rule's scale / UV remap / tags /
    curation applied by the index. Registers them in DERIVED for curate()."""
    path = os.path.join(ROOT, "curation", "derived.json")
    if not os.path.exists(path):
        return []
    with open(path, encoding="utf-8") as f:
        rules = json.load(f)["rules"]
    extra = os.environ.get("ASSET_DERIVED_EXTRA")  # candidates for a PREVIEW run only (never set for a real publish)
    if extra:
        with open(extra, encoding="utf-8") as f:
            rules = rules + json.load(f)["rules"]
    DERIVED.clear()  # a second index() in one process starts over
    out = []
    by_id = {e["id"]: e for e in entries}
    for rule in rules:
        if "merge" in rule:
            out += _merged_entries(rule, entries, by_id)
            continue
        if "build" in rule:
            out += _built_entries(rule, entries)
            continue
        rx = re.compile(rule["match"])
        for e in entries:
            if not rx.search(e["id"]):
                continue
            parts = e["id"].split(".")
            model_at = 2
            parts[model_at] = f"{parts[model_at]}_{rule['suffix']}"
            did = ".".join(["mm"] + parts[1:])
            if did in DERIVED:
                raise IndexError_(f"curation/derived.json: {did} derived twice")
            DERIVED[did] = (e["id"], rule)
            out.append({**e, "id": did, "tags": e["tags"] + [t for t in rule.get("tags", []) if t not in e["tags"]],
                        "derived_from": e["id"], "derive": {k: rule[k] for k in ("scale", "uv_remap", "sink", "yaw", "tilt", "drop_uv", "scale_xyz", "tint", "split_x", "hole", "crumble") if k in rule}})
    return out


def _merged_entries(rule, entries, by_id):
    """A `merge` rule (revision 33): one asset `mm.<pack>.<merge>[.<variant>]` built from several KayKit models placed by
    `parts` [{model, pos, yaw, scale}] (a pebble patch from small rocks). One entry per colour variant of the first
    part that every part has; parts must share one atlas (checked when merged)."""
    pack, first = rule["pack"], rule["parts"][0]["model"]
    rx = re.compile(rf"^kk\.{pack}\.{first}(\.(?P<var>[a-z0-9_]+))?$")
    out = []
    for e in entries:
        m = rx.match(e["id"])
        if not m:
            continue
        suffix = f".{m['var']}" if m["var"] else ""
        ids = [f"kk.{pack}.{p['model']}{suffix}" for p in rule["parts"]]
        if any(i not in by_id for i in ids):
            continue
        did = f"mm.{pack}.{rule['merge']}{suffix}"
        if did in DERIVED:
            raise IndexError_(f"curation/derived.json: {did} derived twice")
        DERIVED[did] = (e["id"], rule)
        parts = [{"id": i, "source": by_id[i]["source"], "pos": p.get("pos", [0, 0, 0]), "yaw": p.get("yaw", 0),
                  "scale": p.get("scale", 1.0)} for i, p in zip(ids, rule["parts"])]
        out.append({**e, "id": did, "tags": e["tags"] + [t for t in rule.get("tags", []) if t not in e["tags"]],
                    "duplicates": [], "derived_from": e["id"],
                    "derive": {"merge": parts, **{k: rule[k] for k in ("scale", "sink", "scale_xyz", "yaw", "obb") if k in rule}}})
    return out


def _built_entries(rule, entries):
    """A `build` rule (revision 46, builder assets): one asset `mm.<pack>.<build>[.<variant>]` per colour variant of the
    reference model `ref` (restricted to `variants` when given), its geometry generated by `builders.<builder>(params)`
    on the reference's material and atlas, UVs inside the reference's swatch."""
    pack = rule["pack"]
    rx = re.compile(rf"^kk\.{pack}\.{rule['ref']}(\.(?P<var>[a-z0-9_]+))?$")
    out = []
    for e in entries:
        m = rx.match(e["id"])
        if not m or (rule.get("variants") and m["var"] not in rule["variants"]):
            continue
        did = f"mm.{pack}.{rule['build']}" + (f".{m['var']}" if m["var"] else "")
        if did in DERIVED:
            raise IndexError_(f"curation/derived.json: {did} derived twice")
        DERIVED[did] = (e["id"], rule)
        out.append({**e, "id": did, "tags": e["tags"] + [t for t in rule.get("tags", []) if t not in e["tags"]],
                    "duplicates": [], "derived_from": e["id"],
                    "derive": {"build": {"builder": rule["builder"], "params": rule.get("params", {})},
                               **{k: rule[k] for k in ("hue", "tint") if k in rule}}})
    return out


def build_asset(source, e):
    """The glTF of a builder asset: the reference's material (made double-sided: blades and leaves are one triangle
    thick), textures and images, with one mesh of the builder's flat-shaded triangles. Swatch UVs (s, t) map into the
    reference's UV bounds: u = u0 + s (u1 - u0) + column (u1 - u0 rounded to the atlas column), v = v1 - t (v1 - v0)
    (KayKit swatches are light at the top: t = 1 = light). Returns (doc, binary, images)."""
    import builders
    import charlod
    rdoc, rbin, images = gltfio.load(src_path(source, e["source"]))
    uvs = [uv for m in rdoc["meshes"] for p in m["primitives"] if "TEXCOORD_0" in p["attributes"]
           for uv in gltfio.read_accessor(rdoc, rbin, p["attributes"]["TEXCOORD_0"])]
    u0, u1 = min(u for u, _ in uvs), max(u for u, _ in uvs)
    v0, v1 = min(v for _, v in uvs), max(v for _, v in uvs)
    spec = e["derive"]["build"]
    try:
        tris = builders.build(spec["builder"], spec["params"])
    except ValueError as x:
        raise IndexError_(f"{e['id']}: {x}")
    col_w = spec["params"].get("column_width", 0.125)  # the forest atlas: 8 columns
    row_h = spec["params"].get("row_height", 0.25)  # ... and 4 rows (leaves, trunks, rocks, gradient)
    variant = e["id"].split(".")[3] if e["id"].count(".") == 3 else None  # ("team",) cells are picked per variant
    pos, nrm, tex = [], [], []
    for pts, uv3, column in tris:
        n = builders.face_normal(*pts)
        if builders.face_normal(*pts, up_side=False) != n:  # wind CCW around the sky-side normal: that side is the
            pts, uv3 = (pts[0], pts[2], pts[1]), (uv3[0], uv3[2], uv3[1])  # front face (a back face's normal is flipped)
        for p, (s, t) in zip(pts, uv3):
            pos.append(tuple(p))
            nrm.append(n)
            if isinstance(column, tuple) and column and column[0] in ("cell", "team"):  # an ABSOLUTE atlas cell
                c, r = column[1:] if column[0] == "cell" else spec["params"]["team_cells"][variant]
                tex.append(((c + 0.15 + 0.7 * s) * col_w, (r + 0.1 + 0.8 * (1 - t)) * row_h))  # inset: no bleed
                continue
            col, row = column if isinstance(column, tuple) else (column, 0)  # (column, row) offsets: another swatch row
            tex.append((u0 + s * (u1 - u0) + col * col_w, v1 - t * (v1 - v0) + row * row_h))
    doc = {"asset": rdoc["asset"], "scene": 0, "scenes": [{"nodes": [0]}],
           "nodes": [{"name": e["id"].split(".")[2], "mesh": 0}],
           "materials": [{**rdoc["materials"][0], "doubleSided": spec["params"].get("double_sided", True)}],
           **{k: rdoc[k] for k in ("textures", "images", "samplers") if k in rdoc},
           "buffers": [{"byteLength": 0}]}
    binary = bytearray()
    attrs = {"POSITION": charlod.append_accessor(doc, binary, pos, 5126, "VEC3"),
             "NORMAL": charlod.append_accessor(doc, binary, nrm, 5126, "VEC3"),
             "TEXCOORD_0": charlod.append_accessor(doc, binary, tex, 5126, "VEC2")}
    idx = charlod.append_accessor(doc, binary, list(range(len(pos))), 5125, "SCALAR")
    doc["meshes"] = [{"name": doc["nodes"][0]["name"], "primitives": [{"attributes": attrs, "indices": idx, "material": 0}]}]
    doc["buffers"] = [{"byteLength": len(binary)}]
    return doc, bytes(binary), images


def merge_parts(source, parts):
    """The merged glTF of a `merge` derived asset: each part's scene under a root node carrying its placement
    (translation, yaw about +Y, uniform scale). Returns (doc, binary, images); all parts must reference one atlas."""
    loaded = [gltfio.load(src_path(source, p["source"])) for p in parts]
    uris = {tuple(u for u, _ in imgs.values()) for _, _, imgs in loaded}
    if len(uris) != 1:
        raise IndexError_(f"merge: parts {[p['id'] for p in parts]} use different textures {sorted(uris)}")
    doc, binary = gltfio.merge_as_lods([(d, b) for d, b, _ in loaded], [f"part:{p['id']}" for p in parts])
    for root, p in zip(doc["scenes"][0]["nodes"], parts):
        h = math.radians(p["yaw"]) / 2
        doc["nodes"][root].update(translation=list(p["pos"]), rotation=[0.0, math.sin(h), 0.0, math.cos(h)],
                                  scale=[p["scale"]] * 3)
    images = {i: next(iter(v for k, v in loaded[0][2].items() if v[0] == img["uri"]))
              for i, img in enumerate(doc.get("images", [])) if "uri" in img}
    return doc, binary, images


SPLIT_PARTS = {"kk.dungeon.wall_gated": "wall_gated_portcullis"}
SECRET_DOORS = {"kk.dungeon.wall_cracked"}  # revision 43 (DUNGN stopgap): the whole piece slides down into the floor  # revision 38: moving parts baked into one mesh


def split_part(doc, binary, part_name):
    """Revision 38 (DUNGN door layer): moves the mesh islands standing inside the piece's `door` box (the revision-35
    structure collider: the opening under the lintel) into a child node `part_name`, its own mesh with the same
    attributes and material (gltfpack drops the vertices nobody uses). Islands = triangles connected through shared
    vertex POSITIONS (KayKit splits vertices at UV seams). Returns (doc, binary, door box) or raises when nothing moves."""
    import charlod
    import colliders
    tris = colliders.world_triangles(doc, binary)
    door = next((c for c in colliders.structure_colliders(tris, 0.0, "gate") if c["role"] == "door"), None)
    if not door:
        raise IndexError_(f"split {part_name}: no door box (nothing stands in the opening)")
    lo = [door["center"][k] - door["size"][k] / 2 - 0.05 for k in range(3)]
    hi = [door["center"][k] + door["size"][k] / 2 + 0.05 for k in range(3)]
    node_i = next(i for i, n in enumerate(doc["nodes"]) if "mesh" in n)
    if any(k in doc["nodes"][node_i] for k in ("translation", "rotation", "scale", "matrix")):
        raise IndexError_(f"split {part_name}: the mesh node carries a transform (not supported)")
    binary = bytearray(binary)
    mesh = doc["meshes"][doc["nodes"][node_i]["mesh"]]
    moved_prims = []
    for p in mesh["primitives"]:
        pos = gltfio.read_accessor(doc, binary, p["attributes"]["POSITION"])
        idx = [k[0] for k in gltfio.read_accessor(doc, binary, p["indices"])]
        parent = list(range(len(pos)))

        def find(a):
            while parent[a] != a:
                parent[a] = parent[parent[a]]
                a = parent[a]
            return a
        weld = {}
        for v, q in enumerate(pos):
            key = tuple(round(x, 4) for x in q)
            if key in weld:
                parent[find(v)] = find(weld[key])
            else:
                weld[key] = v
        for t in range(0, len(idx), 3):
            for v in idx[t + 1:t + 3]:
                parent[find(v)] = find(idx[t])
        isl = {}
        for v in range(len(pos)):
            r = find(v)
            box = isl.setdefault(r, [list(pos[v]), list(pos[v])])
            for k in range(3):
                box[0][k] = min(box[0][k], pos[v][k])
                box[1][k] = max(box[1][k], pos[v][k])
        inside = {r for r, (blo, bhi) in isl.items() if all(lo[k] <= blo[k] and bhi[k] <= hi[k] for k in range(3))}
        keep, move = [], []
        for t in range(0, len(idx), 3):
            (move if find(idx[t]) in inside else keep).extend(idx[t:t + 3])
        if move:
            p["indices"] = charlod.append_accessor(doc, binary, keep, 5125, "SCALAR")
            moved_prims.append({**p, "indices": charlod.append_accessor(doc, binary, move, 5125, "SCALAR")})
    if not moved_prims:
        raise IndexError_(f"split {part_name}: no mesh island inside the door box {lo}..{hi}")
    doc["meshes"].append({"name": part_name, "primitives": moved_prims})
    doc["nodes"].append({"name": part_name, "mesh": len(doc["meshes"]) - 1})
    doc["nodes"][node_i].setdefault("children", []).append(len(doc["nodes"]) - 1)
    doc["buffers"] = [{**doc["buffers"][0], "byteLength": len(binary)}]
    return doc, bytes(binary), door


def _split_poly(poly, axis, value):
    """Splits a convex polygon (list of {attr: tuple}) by the plane `axis` = value: (below, above), attributes
    interpolated linearly at the crossings."""
    below, above = [], []
    n = len(poly)
    for i in range(n):
        a, b = poly[i], poly[(i + 1) % n]
        da, db = a["POSITION"][axis] - value, b["POSITION"][axis] - value
        (below if da < 0 else above).append(a)
        if (da < 0) != (db < 0) and da != db:
            f = da / (da - db)
            v = {k: tuple(x + (y - x) * f for x, y in zip(a[k], b[k])) for k in a}
            below.append(v)
            above.append(v)
    return (below if len(below) >= 3 else []), (above if len(above) >= 3 else [])


def _cap_samples(segs, step, lo=None, hi=None):
    """(u, back z, front z) every `step` m of u over the slice segments [((u0, z0), (u1, z1))] of a cut, within
    [lo, hi] when given (default: the slice's own extent)."""
    lo = min(u for s in segs for u, _ in s) if lo is None else lo
    hi = max(u for s in segs for u, _ in s) if hi is None else hi
    us = [round(lo + k * step, 6) for k in range(int((hi - lo) / step + 1e-9) + 1)]
    if hi - us[-1] > 1e-6:
        us.append(hi)
    out = []
    for u in us:
        zs = []
        for (u0, z0), (u1, z1) in segs:
            if min(u0, u1) - 1e-6 <= u <= max(u0, u1) + 1e-6:
                zs.append(z0 if abs(u1 - u0) < 1e-9 else z0 + (z1 - z0) * (u - u0) / (u1 - u0))
        if zs:
            out.append((u, min(zs), max(zs)))
    return out


def _slice(pos, idx, axis, value, along):
    """The mesh's slice by the plane `axis` = value: segments [((u, z), (u, z))] with u = the `along` coordinate."""
    segs = []
    for t in range(0, len(idx), 3):
        ps = [pos[i] for i in idx[t:t + 3]]
        pts = []
        for j in range(3):
            a, b = ps[j], ps[(j + 1) % 3]
            if (a[axis] - value) * (b[axis] - value) < 0:
                f = (value - a[axis]) / (b[axis] - a[axis])
                pts.append((a[along] + (b[along] - a[along]) * f, a[2] + (b[2] - a[2]) * f))
        if len(pts) == 2:
            segs.append(pts)
    return segs


def split_x(doc, binary, half, part_name, y_range=None, cap_step=0.1):
    """Revision 51 (DUNGN secret door, B item): cuts the piece's mesh along the rectangle |x| < half, y in `y_range`
    (default: full height); the inside becomes a child node `part_name` (the panel), the rest stays (the frame: the
    jambs, and the plinth under / the cornice over the panel, so the open wall reads as a doorway with a lintel).
    Triangles crossing a cut are clipped (attributes interpolated) and every cut face is capped from the measured
    cross-section (sampled every `cap_step` m: brick relief, plinth), one cap facing the frame and one the panel. Caps
    take the UV of the mesh's most recessed vertex (the mortar). Returns (doc, binary)."""
    import charlod
    node_i = next(i for i, n in enumerate(doc["nodes"]) if "mesh" in n)
    if any(k in doc["nodes"][node_i] for k in ("translation", "rotation", "scale", "matrix")):
        raise IndexError_(f"split_x {part_name}: the mesh node carries a transform (not supported)")
    binary = bytearray(binary)
    mesh = doc["meshes"][doc["nodes"][node_i]["mesh"]]
    frame_prims, panel_prims = [], []
    for p in mesh["primitives"]:
        names = sorted(p["attributes"])
        data = {}
        for a in names:
            data[a] = [tuple(v) if isinstance(v, (list, tuple)) else (v,)
                       for v in gltfio.read_accessor(doc, binary, p["attributes"][a])]
        idx = [k[0] for k in gltfio.read_accessor(doc, binary, p["indices"])]
        pos = data["POSITION"]
        y_lo, y_hi = y_range if y_range else (min(q[1] for q in pos) - 1, max(q[1] for q in pos) + 1)
        frame, panel = [], []
        for t in range(0, len(idx), 3):
            poly = [{a: data[a][i] for a in names} for i in idx[t:t + 3]]
            left, rest = _split_poly(poly, 0, -half)
            mid, right = _split_poly(rest, 0, half) if rest else ([], [])
            under, rest2 = _split_poly(mid, 1, y_lo) if mid else ([], [])
            inside, over = _split_poly(rest2, 1, y_hi) if rest2 else ([], [])
            for part, out in ((left, frame), (right, frame), (under, frame), (over, frame), (inside, panel)):
                for k in range(1, len(part) - 1):
                    out.append((part[0], part[k], part[k + 1]))
        core = min((abs(v[2]), i) for i, v in enumerate(pos))[1]
        cap_attr = {a: data[a][core] for a in names}

        def emit(quad, normal, out):
            vs = []
            for q in quad:
                v = dict(cap_attr)
                v["POSITION"] = q
                if "NORMAL" in names:
                    v["NORMAL"] = normal
                vs.append(v)
            a, b, c = (vs[k]["POSITION"] for k in range(3))
            n = [(b[1] - a[1]) * (c[2] - a[2]) - (b[2] - a[2]) * (c[1] - a[1]),
                 (b[2] - a[2]) * (c[0] - a[0]) - (b[0] - a[0]) * (c[2] - a[2]),
                 (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0])]
            if sum(x * y for x, y in zip(n, normal)) < 0:  # wind counter-clockwise around the cap's normal
                vs = [vs[0], vs[3], vs[2], vs[1]]
            out.append((vs[0], vs[1], vs[2]))
            out.append((vs[0], vs[2], vs[3]))
        for cut in (-half, half):  # the jambs' faces: frame caps face the opening, panel caps the other way
            segs = _slice(pos, idx, 0, cut, 1)
            if not segs:
                raise IndexError_(f"split_x {part_name}: nothing crosses x = {cut}")
            lo = max(y_lo, min(u for s_ in segs for u, _ in s_))
            hi = min(y_hi, max(u for s_ in segs for u, _ in s_))
            samples = _cap_samples(segs, cap_step, lo, hi)
            sgn = 1.0 if cut < 0 else -1.0
            for (ya, ba, fa), (yb, bb, fb) in zip(samples, samples[1:]):
                quad = [(cut, ya, ba), (cut, ya, fa), (cut, yb, fb), (cut, yb, bb)]
                emit(quad, (sgn, 0.0, 0.0), frame)
                emit(quad, (-sgn, 0.0, 0.0), panel)
        if y_range:
            for cut, sgn in ((y_lo, 1.0), (y_hi, -1.0)):  # the sill's top faces up, the lintel's underside down
                segs = _slice(pos, idx, 1, cut, 0)
                if not segs:
                    raise IndexError_(f"split_x {part_name}: nothing crosses y = {cut}")
                samples = _cap_samples(segs, cap_step, -half, half)
                for (xa, ba, fa), (xb, bb, fb) in zip(samples, samples[1:]):
                    quad = [(xa, cut, ba), (xa, cut, fa), (xb, cut, fb), (xb, cut, bb)]
                    emit(quad, (0.0, sgn, 0.0), frame)
                    emit(quad, (0.0, -sgn, 0.0), panel)
        for tris, dst in ((frame, frame_prims), (panel, panel_prims)):
            if not tris:
                continue
            flat = [v for tri in tris for v in tri]
            attrs = {}
            for a in names:
                acc = doc["accessors"][p["attributes"][a]]
                vals = [v[a] if len(v[a]) > 1 else v[a][0] for v in flat]
                attrs[a] = charlod.append_accessor(doc, binary, vals, acc["componentType"], acc["type"],
                                                   acc.get("normalized", False))
            ind = charlod.append_accessor(doc, binary, list(range(len(flat))), 5125, "SCALAR")
            dst.append({**p, "attributes": attrs, "indices": ind})
    if not panel_prims:
        raise IndexError_(f"split_x {part_name}: nothing inside the cut")
    mesh["primitives"] = frame_prims
    doc["meshes"].append({"name": part_name, "primitives": panel_prims})
    doc["nodes"].append({"name": part_name, "mesh": len(doc["meshes"]) - 1})
    doc["nodes"][node_i].setdefault("children", []).append(len(doc["nodes"]) - 1)
    doc["buffers"] = [{**doc["buffers"][0], "byteLength": len(binary)}]
    return doc, bytes(binary)


def _split_line(poly, nx, nz, d):
    """Splits a convex polygon (list of {attr: tuple}) by the vertical plane nx x + nz z = d: (inside: < d, outside)."""
    inside, outside = [], []
    n = len(poly)
    for i in range(n):
        a, b = poly[i], poly[(i + 1) % n]
        da = nx * a["POSITION"][0] + nz * a["POSITION"][2] - d
        db = nx * b["POSITION"][0] + nz * b["POSITION"][2] - d
        (inside if da < 0 else outside).append(a)
        if (da < 0) != (db < 0) and da != db:
            f = da / (da - db)
            v = {k: tuple(x + (y - x) * f for x, y in zip(a[k], b[k])) for k in a}
            inside.append(v)
            outside.append(v)
    return (inside if len(inside) >= 3 else []), (outside if len(outside) >= 3 else [])


def hole_outline(spec):
    """The hole of a `hole` derived op (revision 52, broken ceiling): a star-shaped polygon in x-z around `center`
    [x, z], `points` vertices at uneven angles and radii in `radius_m` [lo, hi] (seeded): ragged, not a regular star."""
    import random
    rng = random.Random(spec.get("seed", 1))
    n, (lo, hi) = spec.get("points", 9), spec["radius_m"]
    cx, cz = spec.get("center", [0.0, 0.0])
    a0 = rng.uniform(0, 2 * math.pi)
    out = []
    for k in range(n):
        a = a0 + 2 * math.pi * (k + rng.uniform(-0.3, 0.3)) / n
        r = rng.uniform(lo, hi)
        out.append((cx + r * math.cos(a), cz + r * math.sin(a)))
    return out


def punch_hole(doc, binary, spec, cap_step=0.1):
    """Revision 52 (DUNGN broken ceiling, B item): removes `hole_outline(spec)` from every primitive and caps the rim.
    The star is cut wedge by wedge from its centre: a triangle overlapping the hole's circle is clipped to each wedge
    (two rays from the centre) and the part beyond the wedge's outline edge kept, so each piece is cut by its own three
    lines only (cutting by every fan triangle's infinite edge lines fragmented a 60-triangle tile into ~1000).
    Triangles clear of the circle stay whole. The rim is capped per `cap_step` stretch of each outline edge, from the
    lowest to the highest point the mesh has under that stretch (the slab, or the slab and a beam), facing into the
    hole, in the UV of the vertex nearest the mesh's mid-height (the slab's edge band). Returns (doc, binary)."""
    import charlod
    outline = hole_outline(spec)
    cx = sum(p[0] for p in outline) / len(outline)
    cz = sum(p[1] for p in outline) / len(outline)
    R = max(math.hypot(x - cx, z - cz) for x, z in outline)
    n = len(outline)
    binary = bytearray(binary)
    removed = 0
    for m in doc["meshes"]:
        for p in m["primitives"]:
            names = sorted(p["attributes"])
            data = {}
            for a in names:
                data[a] = [tuple(v) if isinstance(v, (list, tuple)) else (v,)
                           for v in gltfio.read_accessor(doc, binary, p["attributes"][a])]
            idx = [k[0] for k in gltfio.read_accessor(doc, binary, p["indices"])]
            pos = data["POSITION"]
            kept = []
            for t in range(0, len(idx), 3):
                poly = [{a: data[a][i] for a in names} for i in idx[t:t + 3]]
                xs = [v["POSITION"][0] for v in poly]
                zs = [v["POSITION"][2] for v in poly]
                if min(xs) > cx + R or max(xs) < cx - R or min(zs) > cz + R or max(zs) < cz - R:
                    kept.append(poly)
                    continue
                for k in range(n):
                    (ax, az), (bx, bz) = outline[k], outline[(k + 1) % n]
                    # wedge k: left of the ray c->a, right of the ray c->b (outline counter-clockwise in x-z)
                    w = poly
                    for (px, pz), sgn in (((ax, az), 1.0), ((bx, bz), -1.0)):
                        nx, nz = sgn * (pz - cz), -sgn * (px - cx)  # keep the side where cross(ray, p - c) * sgn >= 0
                        w, _ = _split_line(w, nx, nz, nx * cx + nz * cz) if w else ([], [])
                    if not w:
                        continue
                    ex, ez = bz - az, -(bx - ax)  # outward normal of the outline edge
                    if ex * (cx - ax) + ez * (cz - az) > 0:
                        ex, ez = -ex, -ez
                    inside, outside = _split_line(w, ex, ez, ex * ax + ez * az)
                    if inside:
                        removed += 1
                    if outside:
                        kept.append(outside)
            y0, y1 = min(q[1] for q in pos), max(q[1] for q in pos)
            mid = min((abs(v[1] - (y0 + y1) / 2), i) for i, v in enumerate(pos))[1]
            cap = {a: data[a][mid] for a in names}
            tris = []
            for poly in kept:
                for k in range(1, len(poly) - 1):
                    tris.append((poly[0], poly[k], poly[k + 1]))

            def extent(x, z):  # lowest and highest point of the mesh's faces above/below (x, z)
                ys = []
                for t in range(0, len(idx), 3):
                    a_, b_, c_ = (pos[i] for i in idx[t:t + 3])
                    d = (b_[2] - c_[2]) * (a_[0] - c_[0]) + (c_[0] - b_[0]) * (a_[2] - c_[2])
                    if abs(d) < 1e-12:
                        continue
                    l1 = ((b_[2] - c_[2]) * (x - c_[0]) + (c_[0] - b_[0]) * (z - c_[2])) / d
                    l2 = ((c_[2] - a_[2]) * (x - c_[0]) + (a_[0] - c_[0]) * (z - c_[2])) / d
                    if l1 >= -1e-6 and l2 >= -1e-6 and l1 + l2 <= 1 + 1e-6:
                        ys.append(l1 * a_[1] + l2 * b_[1] + (1 - l1 - l2) * c_[1])
                return (min(ys), max(ys)) if ys else None
            for k in range(n):
                (ax, az), (bx, bz) = outline[k], outline[(k + 1) % n]
                ln = math.hypot(bx - ax, bz - az)
                nrm = ((bz - az) / ln, 0.0, -(bx - ax) / ln)
                if nrm[0] * (cx - ax) + nrm[2] * (cz - az) < 0:
                    nrm = (-nrm[0], 0.0, -nrm[2])
                steps = max(1, int(math.ceil(ln / cap_step)))
                for q in range(steps):
                    f0, f1 = q / steps, (q + 1) / steps
                    p0 = (ax + (bx - ax) * f0, az + (bz - az) * f0)
                    p1 = (ax + (bx - ax) * f1, az + (bz - az) * f1)
                    e = extent((p0[0] + p1[0]) / 2 + nrm[0] * -0.02, (p0[1] + p1[1]) / 2 + nrm[2] * -0.02)
                    if not e or e[1] - e[0] < 1e-4:
                        continue
                    quad = [(p0[0], e[0], p0[1]), (p1[0], e[0], p1[1]), (p1[0], e[1], p1[1]), (p0[0], e[1], p0[1])]
                    vs = []
                    for qq in quad:
                        v = dict(cap)
                        v["POSITION"] = qq
                        if "NORMAL" in names:
                            v["NORMAL"] = nrm
                        vs.append(v)
                    a_, b_, c_ = quad[0], quad[1], quad[2]
                    cr = [(b_[1] - a_[1]) * (c_[2] - a_[2]) - (b_[2] - a_[2]) * (c_[1] - a_[1]),
                          (b_[0] - a_[0]) * (c_[1] - a_[1]) - (b_[1] - a_[1]) * (c_[0] - a_[0])]
                    if cr[0] * nrm[0] + cr[1] * nrm[2] < 0:
                        vs = [vs[0], vs[3], vs[2], vs[1]]
                    tris.append((vs[0], vs[1], vs[2]))
                    tris.append((vs[0], vs[2], vs[3]))
            flat = [v for tri in tris for v in tri]
            attrs = {}
            for a in names:
                acc = doc["accessors"][p["attributes"][a]]
                vals = [v[a] if len(v[a]) > 1 else v[a][0] for v in flat]
                attrs[a] = charlod.append_accessor(doc, binary, vals, acc["componentType"], acc["type"],
                                                   acc.get("normalized", False))
            p["attributes"] = attrs
            p["indices"] = charlod.append_accessor(doc, binary, list(range(len(flat))), 5125, "SCALAR")
    if not removed:
        raise IndexError_(f"hole {spec}: removed nothing (outside the mesh?)")
    doc["buffers"] = [{**doc["buffers"][0], "byteLength": len(binary)}]
    return doc, bytes(binary)


def _f32(x):
    """x rounded to float32 (OBB axes are written once at float32: readers compute with + - x only, D4/D7)."""
    return struct.unpack("<f", struct.pack("<f", x))[0]


def obb_colliders(spec, yaw_deg):
    """Revision 55 (11-obb-colliders.md): the `obb` colliders of a derived piece from its rule's `obb` list
    [{role, center, half}] given in the piece frame BEFORE the derive's turn: centre and local +x turned by `yaw_deg`
    (+Y, glTF: +x toward -z), `axis_x` = [x, z] at float32. The only place an angle is used is here, once."""
    a = math.radians(yaw_deg)
    ax, az = _f32(math.cos(a)), _f32(-math.sin(a))
    out = []
    for o in spec:
        cx, cy, cz = o["center"]
        # world = c.x * axis_x + c.z * axis_z, axis_z = (-az, ax)
        out.append({"role": o["role"], "shape": "obb",
                    "center": [round(cx * ax - cz * az, 4) + 0.0, cy, round(cx * az + cz * ax, 4) + 0.0],
                    "half": list(o["half"]), "axis_x": [ax, az]})
    return out


def obb_local(c, x, z):
    """(u, w): the point (x, z) in an `obb` collider's frame (u along axis_x, w along local +z = [-a_z, a_x])."""
    dx, dz = x - c["center"][0], z - c["center"][2]
    ax, az = c["axis_x"]
    return dx * ax + dz * az, -dx * az + dz * ax


def obb_check(obbs, tris, length):
    """Revision 55 gate: (1) cover: every mesh vertex under the top 1 cm and within `length` / 2 of the centre along
    the run lies inside an OBB inflated by 0.1 m; (2) not oversized: each OBB's half-extents along and across stay
    within 0.05 m of the mesh's own extent in that OBB's frame. Returns the violations."""
    bad = []
    pts = {p for t in tris for p in t}
    top = max(p[1] for p in pts)
    for p in pts:
        if p[1] > top - 0.01:
            continue
        u0, _ = obb_local(obbs[0], p[0], p[2])
        if abs(u0) > length / 2:
            continue  # the butt ends (the pillar covers them)
        if not any(abs(u) <= c["half"][0] + 0.1 and abs(w) <= c["half"][2] + 0.1
                   and abs(p[1] - c["center"][1]) <= c["half"][1] + 0.1
                   for c in obbs for u, w in [obb_local(c, p[0], p[2])]):
            bad.append(f"vertex {tuple(round(v, 2) for v in p)} outside every OBB")
            break
    for c in obbs:
        lu = max(abs(obb_local(c, p[0], p[2])[0]) for p in pts)
        lw = max(abs(obb_local(c, p[0], p[2])[1]) for p in pts)
        if c["half"][0] > lu + 0.05 or c["half"][2] > lw + 0.05:
            bad.append(f"OBB half {c['half']} larger than the mesh ({lu:.2f}, {lw:.2f})")
    return bad


def crumble_line(edge, span=2.0):
    """The broken edge of a `crumble` cut (revision 53, pit edge): a polyline across the piece, `segments` vertices
    evenly along the edge axis from -span to +span, each offset across it by `at_m` + a seeded jitter in `jag_m`."""
    import random
    rng = random.Random(edge.get("seed", 1))
    n = edge.get("segments", 10)
    return [(-span + 2 * span * k / n, edge["at_m"] + rng.uniform(-edge["jag_m"], edge["jag_m"])) for k in range(n + 1)]


def crumble_check(tris, spec, y_top):
    """Revision 53 gate (mmo-main, after the pit-edge sheet): the violations of a crumbled piece. (1) Closed cliff: from
    the pit side, a horizontal ray toward each break at every 0.2 m along it (0.2 m in from its ends) and every 0.25 m
    of depth from 0.1 m under the floor to 0.1 m above the foot must hit a triangle within 0.3 m of the break. (2) Nothing
    stray: every triangle reaching 0.3 m under the floor lies within 0.2 m of a break. (3) No slivers."""
    depth = spec.get("depth_m", 4.0)
    lines = [(e["side"], crumble_line(e)) for e in spec["edges"]]
    bad = []

    def uw(side, x, z):
        return (x, z) if side == "+z" else (z, x)

    def f(line, u):
        for (u0, w0), (u1, w1) in zip(line, line[1:]):
            if u0 - 1e-9 <= u <= u1 + 1e-9:
                return w0 + (w1 - w0) * (u - u0) / (u1 - u0)
        return None

    def removed(x, z, upto):
        for side, line in lines[:upto]:
            u, w = uw(side, x, z)
            fw = f(line, u)
            if fw is not None and w > fw + 1e-6:
                return True
        return False
    for k, (side, line) in enumerate(lines):
        u = -1.8
        while u <= 1.8 + 1e-9:
            fw = f(line, u)
            x, z = (u, fw) if side == "+z" else (fw, u)
            if removed(x - (0 if side == "+z" else 0.05), z - (0.05 if side == "+z" else 0), len(lines)):
                u += 0.2
                continue  # this stretch of the break lies in ground another break removed (the corner)
            y = y_top - 0.1
            while y >= y_top - depth + 0.1:
                hit = False
                for t in tris:  # a ray along -w at (u, y): crosses the triangle within 0.3 m of the break?
                    pts = [uw(side, p[0], p[2]) + (p[1],) for p in t]
                    (u0, w0, y0), (u1, w1, y1), (u2, w2, y2) = pts
                    d = (u1 - u0) * (y2 - y0) - (u2 - u0) * (y1 - y0)
                    if abs(d) < 1e-12:
                        continue
                    a1 = ((u - u0) * (y2 - y0) - (u2 - u0) * (y - y0)) / d
                    a2 = ((u1 - u0) * (y - y0) - (u - u0) * (y1 - y0)) / d
                    if a1 >= -1e-6 and a2 >= -1e-6 and a1 + a2 <= 1 + 1e-6:
                        wh = w0 + a1 * (w1 - w0) + a2 * (w2 - w0)
                        if fw - 0.3 <= wh <= fw + 1e-6:
                            hit = True
                            break
                if not hit:
                    bad.append(f"open cliff: break {k} at u {u:+.1f}, y {y:+.2f}")
                    break
                y -= 0.25
            u += 0.2
    for t in tris:
        if min(p[1] for p in t) >= y_top - 0.3:  # the slab itself is 0.15 m thick
            continue
        near = False
        for p in t:
            for side, line in lines:
                pu, pw = uw(side, p[0], p[2])
                fw = f(line, pu)
                if fw is not None and fw - 0.2 <= pw <= fw + 1e-6:
                    near = True
        if not near:
            bad.append(f"stray triangle below the floor at {tuple(round(v, 2) for v in t[0])}")
            break
    for t in tris:
        u = [t[1][i] - t[0][i] for i in range(3)]
        w = [t[2][i] - t[0][i] for i in range(3)]
        cr = [u[1] * w[2] - u[2] * w[1], u[2] * w[0] - u[0] * w[2], u[0] * w[1] - u[1] * w[0]]
        if sum(x * x for x in cr) <= 1e-10:
            bad.append("sliver triangle")
            break
    return bad


def crumble(doc, binary, spec):
    """Revision 53 (DUNGN pit edge, B item): breaks a floor piece along jagged lines and drops the far side (the pit).
    `spec.edges`: [{side: "+z" | "+x", at_m, jag_m, seed, segments}]: for "+z" the line is z = f(x) and everything with
    z > f(x) goes; "+x" likewise with x > f(z). Each piece is cut strip by strip (the strip between two polyline
    vertices, then the segment's line: convex pieces, no fragmentation). Every edge gets a cliff face one level deep
    (`depth_m`, default 4) facing the pit: an upper band from the floor's top down to `ledge_m` below it, a ledge
    inset by `inset_m`, the lower band to the bottom; a segment of a later edge lying in ground an earlier edge
    removed gets no face. Faces take the UV of the vertex nearest the floor's mid-height (its edge band)."""
    import charlod
    depth, ledge, inset = spec.get("depth_m", 4.0), spec.get("ledge_m", 1.2), spec.get("inset_m", 0.15)
    binary = bytearray(binary)
    for m in doc["meshes"]:
        for p in m["primitives"]:
            names = sorted(p["attributes"])
            data = {}
            for a in names:
                data[a] = [tuple(v) if isinstance(v, (list, tuple)) else (v,)
                           for v in gltfio.read_accessor(doc, binary, p["attributes"][a])]
            idx = [k[0] for k in gltfio.read_accessor(doc, binary, p["indices"])]
            pos = data["POSITION"]
            y_top = max(q[1] for q in pos)
            mid = min((abs(v[1] - (y_top + min(q[1] for q in pos)) / 2), i) for i, v in enumerate(pos))[1]
            cap = {a: data[a][mid] for a in names}
            pieces = [[{a: data[a][i] for a in names} for i in idx[t:t + 3]] for t in range(0, len(idx), 3)]
            done = []  # earlier edges: (to_xz, line) to test "removed already"

            def removed_by(x, z, edges):
                for to_xz, line in edges:
                    u, w = (x, z) if to_xz is None else to_xz(x, z)
                    for (u0, w0), (u1, w1) in zip(line, line[1:]):
                        if u0 <= u <= u1:
                            if w > w0 + (w1 - w0) * (u - u0) / (u1 - u0):
                                return True
                            break
                return False
            faces = []

            def cut(pieces, line, xz):  # keep what lies on the near side of the polyline, strip by strip
                nxt = []
                for poly in pieces:
                    rest = poly
                    for k, ((u0, w0), (u1, w1)) in enumerate(zip(line, line[1:])):
                        if not rest:
                            break
                        if k < len(line) - 2:  # the strip u < u1 (the first and last strips are open-ended)
                            nu = xz(1.0, 0.0)
                            strip, rest = _split_line(rest, nu[0], nu[1], u1)
                        else:
                            strip, rest = rest, []
                        if not strip:
                            continue
                        a_, b_ = xz(u0, w0), xz(u1, w1)
                        nx, nz = b_[1] - a_[1], -(b_[0] - a_[0])  # the segment's normal, toward +w (the pit)
                        far = xz(0.0, 1.0)
                        if nx * far[0] + nz * far[1] < 0:
                            nx, nz = -nx, -nz
                        # + 1e-5: the cliff faces lie ON their own break line; float noise must not drop them
                        keep, _ = _split_line(strip, nx, nz, nx * a_[0] + nz * a_[1] + 1e-5)
                        if keep:
                            nxt.append(keep)
                return nxt
            cuts = []
            for edge in spec["edges"]:
                line = crumble_line(edge)
                if edge["side"] == "+z":
                    xz = lambda u, w: (u, w)
                    to_uw = None
                else:
                    xz = lambda u, w: (w, u)
                    to_uw = lambda x, z: (z, x)
                pieces = cut(pieces, line, xz)
                for (u0, w0), (u1, w1) in zip(line, line[1:]):
                    um, wm = (u0 + u1) / 2, (w0 + w1) / 2
                    if removed_by(*xz(um, wm - 0.01), done):
                        continue
                    a_, b_ = xz(u0, w0), xz(u1, w1)
                    nxw = xz(0.0, 1.0)
                    ia, ib = xz(u0, w0 - inset), xz(u1, w1 - inset)
                    y_l = y_top - ledge
                    faces.append(([(a_[0], y_top, a_[1]), (b_[0], y_top, b_[1]), (b_[0], y_l, b_[1]), (a_[0], y_l, a_[1])],
                                  (nxw[0], 0.0, nxw[1])))
                    faces.append(([(a_[0], y_l, a_[1]), (b_[0], y_l, b_[1]), (ib[0], y_l, ib[1]), (ia[0], y_l, ia[1])],
                                  (0.0, 1.0, 0.0)))
                    faces.append(([(ia[0], y_l, ia[1]), (ib[0], y_l, ib[1]), (ib[0], y_top - depth, ib[1]),
                                   (ia[0], y_top - depth, ia[1])], (nxw[0], 0.0, nxw[1])))
                for quad, nrm in faces:  # into the pieces now, so a later edge clips this edge's cliff too
                    vs = []
                    for q in quad:
                        v = dict(cap)
                        v["POSITION"] = q
                        if "NORMAL" in names:
                            v["NORMAL"] = nrm
                        vs.append(v)
                    a_, b_, c_ = quad[0], quad[1], quad[2]
                    cr = [(b_[1] - a_[1]) * (c_[2] - a_[2]) - (b_[2] - a_[2]) * (c_[1] - a_[1]),
                          (b_[2] - a_[2]) * (c_[0] - a_[0]) - (b_[0] - a_[0]) * (c_[2] - a_[2]),
                          (b_[0] - a_[0]) * (c_[1] - a_[1]) - (b_[1] - a_[1]) * (c_[0] - a_[0])]
                    if sum(x * y for x, y in zip(cr, nrm)) < 0:
                        vs = [vs[0], vs[3], vs[2], vs[1]]
                    pieces.append(vs)
                    back = [dict(v) for v in reversed(vs)]  # the back face: seen from the floor side the cliff is
                    if "NORMAL" in names:  # closed too (single-sided, it showed windows from there)
                        for v in back:
                            v["NORMAL"] = tuple(-x for x in nrm)
                    pieces.append(back)
                faces = []
                done.append((to_uw, line))
                cuts.append((line, xz))
            low = [q for q in pieces if min(v["POSITION"][1] for v in q) < y_top - 0.5]  # the cliffs, not the floor
            high = [q for q in pieces if min(v["POSITION"][1] for v in q) >= y_top - 0.5]
            for line, xz in cuts[:-1]:  # a later edge's cliff, clipped by the earlier edges (the corner)
                low = cut(low, line, xz)
            pieces = high + low
            tris = []
            for poly in pieces:
                for k in range(1, len(poly) - 1):
                    t3 = (poly[0], poly[k], poly[k + 1])
                    a_, b_, c_ = (v["POSITION"] for v in t3)
                    u = [b_[i] - a_[i] for i in range(3)]
                    w = [c_[i] - a_[i] for i in range(3)]
                    cr = [u[1] * w[2] - u[2] * w[1], u[2] * w[0] - u[0] * w[2], u[0] * w[1] - u[1] * w[0]]
                    if sum(x * x for x in cr) > 1e-10:  # no slivers (the clip passes leave zero-area triangles)
                        tris.append(t3)
            flat = [v for tri in tris for v in tri]
            attrs = {}
            for a in names:
                acc = doc["accessors"][p["attributes"][a]]
                vals = [v[a] if len(v[a]) > 1 else v[a][0] for v in flat]
                attrs[a] = charlod.append_accessor(doc, binary, vals, acc["componentType"], acc["type"],
                                                   acc.get("normalized", False))
            p["attributes"] = attrs
            p["indices"] = charlod.append_accessor(doc, binary, list(range(len(flat))), 5125, "SCALAR")
    doc["buffers"] = [{**doc["buffers"][0], "byteLength": len(binary)}]
    return doc, bytes(binary)


def opening_part(doc):
    """Revision 38: the moving part of an opening piece, measured from the node tree. A leaf node `<piece>_door`
    swings about +Y at its node origin (KayKit pivots the leaf at its hinge: wall_doorway's x -0.82); a
    `<piece>_portcullis` node (split_part) lifts by the opening height. None when the piece has neither."""
    for i, n in enumerate(doc["nodes"]):
        name = n.get("name", "")
        if name.endswith("_door") and "mesh" in n:
            m = _world_matrix(doc, i)
            return {"node": name, "motion": "swing", "hinge": [round(m[r][3], 3) + 0.0 for r in range(3)],
                    "axis": [0, 1, 0], "open_deg": [-90, 90]}
    return None


def _world_matrix(doc, i):
    parent = {c: p for p, n in enumerate(doc["nodes"]) for c in n.get("children", [])}
    m = gltfio.node_matrix(doc["nodes"][i])
    while i in parent:
        i = parent[i]
        m = gltfio._mul(gltfio.node_matrix(doc["nodes"][i]), m)
    return m


def rest_on_ground(doc, sink, has_root):
    """Derived `sink` (revision 32): translates the scene so its lowest point is `sink` x its height below y = 0 (a fallen
    log whose source origin is its centre would otherwise sit half-buried). Uses the world-scale root node when the
    asset has one (`has_root`), else adds one at scale 1."""
    if not has_root:
        doc = gltfio.with_root_scale(doc, 1.0, WORLD_SCALE_NODE)
    lo, hi = gltfio.stats(doc)["bounds"]
    doc["nodes"][-1]["translation"] = [0.0, -lo[1] - sink * (hi[1] - lo[1]), 0.0]
    return doc


def _apply_uv_remap_faces(doc, binary, remaps):
    """uv_remap with a face filter (revision 41: blossoms, autumn patches): `faces: {normal_min_y, share}` moves only the
    triangles inside `rect` whose face normal points up at least `normal_min_y` and that a deterministic per-face pick
    keeps at `share`; their vertices are duplicated so neighbouring faces keep their colour."""
    import charlod
    binary = bytearray(binary)
    moved = [0] * len(remaps)
    for m in doc.get("meshes", []):
        for p in m["primitives"]:
            if "TEXCOORD_0" not in p["attributes"] or "indices" not in p:
                continue
            names = sorted(p["attributes"])
            data = {a: gltfio.read_accessor(doc, binary, p["attributes"][a]) for a in names}
            idx = [k[0] for k in gltfio.read_accessor(doc, binary, p["indices"])]
            pos, uv = data["POSITION"], data["TEXCOORD_0"]
            new_idx = []
            for t in range(0, len(idx), 3):
                tri = idx[t:t + 3]
                a, b, c = (pos[i] for i in tri)
                n = [(b[1] - a[1]) * (c[2] - a[2]) - (b[2] - a[2]) * (c[1] - a[1]),
                     (b[2] - a[2]) * (c[0] - a[0]) - (b[0] - a[0]) * (c[2] - a[2]),
                     (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0])]
                ln = math.sqrt(sum(x * x for x in n)) or 1.0
                cu = sum(uv[i][0] for i in tri) / 3
                cv = sum(uv[i][1] for i in tri) / 3
                centroid = [sum(q[k] for q in (a, b, c)) / 3 for k in range(3)]
                hit = None
                for k, r in enumerate(remaps):
                    u0, v0, u1, v1 = r["rect"]
                    f = r.get("faces", {})
                    if (u0 <= cu < u1 and v0 <= cv < v1 and n[1] / ln >= f.get("normal_min_y", -1.0)
                            and _face_share(centroid, f.get("share", 1.0))):
                        hit = k
                        break
                if hit is None:
                    new_idx.extend(tri)
                    continue
                moved[hit] += 1
                du, dv = remaps[hit]["offset"]
                for i in tri:  # a private copy of the face's vertices
                    for a_name in names:
                        v = list(data[a_name][i]) if isinstance(data[a_name][i], (list, tuple)) else data[a_name][i]
                        if a_name == "TEXCOORD_0":
                            v = [v[0] + du, v[1] + dv]
                        data[a_name].append(tuple(v) if isinstance(v, list) else v)
                    new_idx.append(len(pos) - 1)
            for a_name in names:
                acc = doc["accessors"][p["attributes"][a_name]]
                p["attributes"][a_name] = charlod.append_accessor(doc, binary, data[a_name], acc["componentType"], acc["type"],
                                                                 acc.get("normalized", False))
            p["indices"] = charlod.append_accessor(doc, binary, new_idx, 5125, "SCALAR")
    for r, n in zip(remaps, moved):
        if not n:
            raise IndexError_(f"uv_remap {r}: no face passes the rect and the face filter")
    doc["buffers"] = [{**doc["buffers"][0], "byteLength": len(binary)}]
    return doc, bytes(binary)


def drop_uv_faces(doc, binary, rects):
    """Revision 41 (TERRA variety: snags): removes every triangle whose UV centroid lies in one of `rects`
    [[u0, v0, u1, v1]] (the forest atlas keeps leaves in its top row: v < 0.25 drops a tree's canopy). Raises when
    nothing or everything is dropped."""
    import charlod
    binary = bytearray(binary)
    dropped = kept = 0
    for m in doc.get("meshes", []):
        for p in m["primitives"]:
            if "TEXCOORD_0" not in p["attributes"] or "indices" not in p:
                continue
            uv = gltfio.read_accessor(doc, binary, p["attributes"]["TEXCOORD_0"])
            idx = [k[0] for k in gltfio.read_accessor(doc, binary, p["indices"])]
            keep = []
            for t in range(0, len(idx), 3):
                u = sum(uv[i][0] for i in idx[t:t + 3]) / 3
                v = sum(uv[i][1] for i in idx[t:t + 3]) / 3
                if any(u0 <= u < u1 and v0 <= v < v1 for u0, v0, u1, v1 in rects):
                    dropped += 1
                else:
                    keep.extend(idx[t:t + 3])
            kept += len(keep) // 3
            p["indices"] = charlod.append_accessor(doc, binary, keep, 5125, "SCALAR")
    if not dropped or not kept:
        raise IndexError_(f"drop_uv {rects}: dropped {dropped}, kept {kept} triangles")
    doc["buffers"] = [{**doc["buffers"][0], "byteLength": len(binary)}]
    return doc, bytes(binary)


def _face_share(c, share):
    """Deterministic pseudo-random pick of a face by its centroid (the same face picks the same way every build)."""
    h = int(hashlib.sha256(("%.4f,%.4f,%.4f" % tuple(c)).encode()).hexdigest()[:8], 16) / 0xFFFFFFFF
    return h < share


def apply_uv_remap(doc, binary, remap):
    """Shifts the TEXCOORD_0 of every vertex inside `rect` [u0, v0, u1, v1] by `offset` (a recolour onto another swatch of
    the same atlas). `remap` is one {rect, offset} or a list of them: a vertex moves by the first rect holding its SOURCE
    UV (so remaps never chain). Returns (doc, binary) with new accessors; vertices outside every rect keep their UVs."""
    import charlod
    remaps = remap if isinstance(remap, list) else [remap]
    if any("faces" in r for r in remaps):
        return _apply_uv_remap_faces(doc, binary, remaps)
    binary = bytearray(binary)
    moved = [0] * len(remaps)
    for m in doc.get("meshes", []):
        for p in m["primitives"]:
            if "TEXCOORD_0" not in p["attributes"]:
                continue
            uv = gltfio.read_accessor(doc, binary, p["attributes"]["TEXCOORD_0"])
            new = []
            for u, v in uv:
                for k, r in enumerate(remaps):
                    u0, v0, u1, v1 = r["rect"]
                    if u0 <= u < u1 and v0 <= v < v1:
                        new.append((u + r["offset"][0], v + r["offset"][1]))
                        moved[k] += 1
                        break
                else:
                    new.append((u, v))
            p["attributes"]["TEXCOORD_0"] = charlod.append_accessor(doc, binary, new, 5126, "VEC2")
    for r, n in zip(remaps, moved):
        if not n:
            raise IndexError_(f"uv_remap {r}: no vertex inside the rect")
    doc["buffers"] = [{**doc["buffers"][0], "byteLength": len(binary)}] if doc.get("buffers") else [{"byteLength": len(binary)}]
    return doc, bytes(binary)


def curate(asset_id, props):
    """Merged curation fields of every rule matching the id (a later rule overrides an earlier one, field by field).
    Assets of an excluded pack (D19) are never curated, whatever the rules say; a matching rule with "drop": true
    uncurates the asset (raw index only)."""
    out = {}
    if asset_id in DERIVED:  # a derived asset: its source's curation, overridden by the rule
        src_id, rule = DERIVED[asset_id]
        if rule.get("prop_curation") is False:  # revision 44: a derived TILE (cave walls): the tile rules curate it
            return {}
        base = curate(src_id, props)
        return {**base, **rule.get("curate", {})} if base else {}  # an excluded / dropped source stays uncurated (D19)
    if asset_id.split(".")[1] in props.get("exclude_packs", []):
        return out
    for rule in props["rules"]:
        if rule["_re"].search(asset_id):
            if rule.get("drop"):
                return {}
            out.update({k: v for k, v in rule.items() if k not in ("match", "_re")})
    return out


def height_check(asset_id, cls, bounds, props):
    """Revision 37: None when the curated prop's height (world scale applied) lies in its class's range, else a message.
    A class without a range is a message too (decide it explicitly)."""
    table = props.get("height_m_by_class", {})
    if cls not in table:
        return f"{asset_id}: class {cls!r} has no height range"
    lo, hi = table[cls]
    h = bounds[1][1] - bounds[0][1]
    return None if lo <= h <= hi else f"{asset_id} ({cls}) {h:.2f} m not in [{lo}, {hi}]"


def asset_style(e, props):
    """Revision 34 (D19 positive filter): the style of a curated asset without a per-id `style` rule: curated characters
    `style_character`, else the pack default `style_by_pack` (a missing pack is a build error: decide it explicitly)."""
    if e["kind"] == "character":
        return props["style_character"]
    pack = e["id"].split(".")[1]
    if pack not in props["style_by_pack"]:
        raise IndexError_(f"curation/props.json: no style_by_pack entry for curated pack '{pack}' ({e['id']})")
    return props["style_by_pack"][pack]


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
    if cur.get("use") not in ("scatter", "building") and cur.get("class") not in ("weapon", "ammo", "emplacement", "gear"):
        return []
    if "lod" in cur:  # revision 46: a rule's own bounds ([] = lod0 only: a 48-triangle builder patch has nothing to drop)
        return cur["lod"]
    return props.get("lod_defaults", {}).get(cur.get("class"), [])


MERGE_TEXTURE_PX = 1024  # held props merged on a character atlas: KayKit's 1024² (merge_materials checks the size)


def merged_level_source(glb, atlas_name, extra_used=()):
    """A multi-material held prop (ballistic shield: texture + transparent visor): the source of its simplified levels
    with ONE material, untextured colours painted into the texture's reserved cell and per-vertex `_FLAGS`, exactly as
    the character merge (08-characters.md §1.1; mmo-main 2026-11-06). Returns (glb, painted atlas bytes or None)."""
    import charlod
    doc, binary = gltfio.read_glb(glb)
    binary = bytearray(binary)
    imgs = {i: open(os.path.join(OUT, im["uri"]), "rb").read() for i, im in enumerate(doc.get("images", []))}
    if extra_used and any(gltfio.png_size(b)[0] != MERGE_TEXTURE_PX for b in imgs.values()):
        raise IndexError_(f"merged held prop on a texture not {MERGE_TEXTURE_PX} px wide: footprints would not line up")
    charlod.author_glow_metallic(doc)
    atlas, _ = charlod.merge_materials(doc, binary, imgs, extra_used)
    if atlas is not None:
        for im in doc["images"]:
            im["uri"] = atlas_name
    return gltfio.write_glb(doc, bytes(binary)), atlas


def build_lods(glb, errors, extent, gltfpack, merge_atlas=None, merge_used=()):
    """The curated GLB: LOD0 + one simplified level per error bound, as sibling nodes lod0..lodN (levels after lod0
    hidden with KHR_node_visibility), meshopt-compressed and quantized by gltfpack. Cached by input digest: an
    unchanged input is never rebuilt (README §Curation). merge_atlas: the painted atlas name when the levels after
    lod0 merge materials (merged_level_source). Returns (glb bytes, render.lods, painted atlas bytes or None)."""
    spec = {"errors": errors, "pipeline": LOD_PIPELINE,
            **({"merge": merge_atlas, "used": sorted(merge_used)} if merge_atlas else {})}
    key = sha256(glb + json.dumps(spec).encode())  # unchanged for unmerged props: their cached builds stay valid
    cached = os.path.join(LOD_CACHE, key)
    if os.path.exists(cached + ".glb"):
        atlas = open(cached + ".png", "rb").read() if os.path.exists(cached + ".png") else None
        with open(cached + ".glb", "rb") as f, open(cached + ".json", encoding="utf-8") as g:
            return f.read(), with_vertices(f.name, json.load(g)), atlas
    if not gltfpack:
        raise IndexError_("curated LODs to build: pass --gltfpack or set GLTFPACK")
    import subprocess
    import tempfile
    import charlod
    atlas = None
    with tempfile.TemporaryDirectory() as tmp:
        src = os.path.join(tmp, "src.glb")
        with open(src, "wb") as f:
            f.write(glb)
        src_levels = src
        if merge_atlas:
            level_glb, atlas = merged_level_source(glb, merge_atlas, merge_used)
            ldoc, lbin = gltfio.read_glb(level_glb)
            charlod.carry_flags(ldoc, True)  # gltfpack drops `_FLAGS`, keeps COLOR_0 (charlod.carry_flags)
            src_levels = os.path.join(tmp, "src_levels.glb")
            with open(src_levels, "wb") as f:
                f.write(gltfio.write_glb(ldoc, lbin))
        levels = []
        for k, e in enumerate([0.0] + list(errors)):
            out = os.path.join(tmp, f"l{k}.glb")
            simplify = ["-si", "0", "-se", str(e)] if e else []
            # -noq: plain buffers, merged below; strict simplification (no -sp): palette UV seams are kept.
            subprocess.run([gltfpack, "-i", src if not k else src_levels, "-o", out, "-noq", "-tr", *simplify],
                           check=True, capture_output=True)
            with open(out, "rb") as f:
                d, b = gltfio.read_glb(f.read())
            charlod.carry_flags(d, False)
            levels.append((d, b))
        names = [f"lod{k}" for k in range(len(levels))]
        merged_doc, merged_bin = gltfio.merge_as_lods(levels, names)
        charlod.carry_flags(merged_doc, True)
        merged = os.path.join(tmp, "merged.glb")
        with open(merged, "wb") as f:
            f.write(gltfio.write_glb(merged_doc, merged_bin))
        final = os.path.join(tmp, "final.glb")
        subprocess.run([gltfpack, "-i", merged, "-o", final, "-c", "-tr", "-kn"], check=True, capture_output=True)
        with open(final, "rb") as f:
            doc, binary = gltfio.read_glb(f.read())
        charlod.carry_flags(doc, False)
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
    if atlas:
        with open(cached + ".png", "wb") as f:
            f.write(atlas)
    return out, with_vertices(cached + ".glb", lods), atlas


def with_vertices(glb_path, lods):
    """render.lods entries with `vertices` (D23: vertex throughput binds first on weaker GPUs), read from the GLB."""
    with open(glb_path, "rb") as f:
        doc, _ = gltfio.read_glb(f.read())
    index_of = {n.get("name"): i for i, n in enumerate(doc["nodes"])}
    return [{"node": lv["node"], "triangles": lv["triangles"], "vertices": gltfio.node_vertices(doc, index_of[lv["node"]]),
             **{k: v for k, v in lv.items() if k not in ("node", "triangles")}} for lv in lods]


IMP_PIPELINE = 2  # bump when the impostor build changes what it produces (2: full dilation at every mip, revision 40)
IMP_CACHE = os.path.join(LOD_CACHE, "impostors")
IMP_PENDING = os.path.join(LOD_CACHE, "impostors-pending")


def impostor_spec(cur, props, height=None):
    """Impostor parameters for a curated asset (05-impostors.md), or None: scatter trees and bushes, and rocks taller
    than their `min_height_m` (TERRA, revision 29). The key of an existing impostor is unchanged (min_height_m is not
    part of the render spec)."""
    if cur.get("use") != "scatter" or cur.get("impostor") is False:  # revision 46: a 48-triangle patch needs none
        return None
    spec = props.get("impostor_defaults", {}).get(cur.get("class"))
    if spec is None:
        return None
    if "min_height_m" in spec:
        if height is None or height < spec["min_height_m"]:
            return None
        spec = {k: v for k, v in spec.items() if k != "min_height_m"}
    return spec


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
            raise IndexError_(f"{name} would get new bytes: re-baked impostors need their texture revision bumped "
                              f"(revisions.json textures.{tex_id}), or colour variants of {model_id(e)} rendered different "
                              "normal atlases")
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


IMPOSTOR_LAYOUT_KEYS = ("grid", "view_px", "yaws", "elevations_deg", "top")


def catalogue_impostor_layout(layouts):
    """Revision 57 (TERRA: every impostor in one draw): the ONE atlas layout all impostors of a catalogue share,
    `{grid, view_px, yaws, elevations_deg, top, width, height}` (width/height = grid x view_px, the albedo and normal
    atlases alike), or None without impostors. A second layout fails the build: changing it is a format revision.
    layouts: {json of the layout keys: [ids]}."""
    if not layouts:
        return None
    if len(layouts) > 1:
        raise IndexError_("impostor layouts differ (revision 57: one per catalogue): " + "; ".join(
            f"{k} ({len(v)}, e.g. {v[0]})" for k, v in sorted(layouts.items(), key=lambda kv: -len(kv[1]))))
    lay = json.loads(next(iter(layouts)))
    return {**lay, "width": lay["grid"][0] * lay["view_px"], "height": lay["grid"][1] * lay["view_px"]}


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
        shutil.copyfile(f"{prefix}_{kind}.png", os.path.join(dst, f"{kind}_raw.png"))  # revision 40: re-finish without Blender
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
    """Merged rules for an id: 'tile', 'mount', 'light', 'grid' merged field by field; 'tags' and 'drop_tags' in rule
    order, the LATER rule winning per tag (revision 43: a later rule's tag re-adds one an earlier rule dropped, e.g.
    theme:mine on miners' furniture after the furniture rule drops it; they were summed and the drop always won)."""
    out = {}
    for rule in cfg["rules"]:
        if not rule["_re"].search(asset_id):
            continue
        for key in ("tile", "mount", "light", "grid"):
            if key in rule:
                out.setdefault(key, {}).update(rule[key])
        tags, drop = out.setdefault("tags", []), out.setdefault("drop_tags", [])
        for t in rule.get("tags", []):
            if t not in tags:
                tags.append(t)
            if t in drop:
                drop.remove(t)
        for t in rule.get("drop_tags", []):
            if t not in drop:
                drop.append(t)
            if t in tags:
                tags.remove(t)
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
            try:
                prof = tiles.stair_profile(tris)
            except ValueError as err:
                raise IndexError_(f"{e['id']}: {err}") from err
            lo, hi = round(prof["from_m"] / level) * level, round(prof["to_m"] / level) * level
            levels = int(round((hi - lo) / level)) + 1
            along = 0 if prof["axis"][1] == "x" else 2  # revision 35: stairs may climb along X (wall-side stairs)
            block["footprint"] = ([max(1, int(round(size[0] / cell))), 1, levels] if along == 0
                                  else [1, max(1, int(round(size[2] / cell))), levels])
            anchor["offset_m"] = t.get("offset_m", [0, 0, round(-(b[0][2] + b[1][2]) / 2, 3)])
            down = {"+z": "-z", "-z": "+z", "+x": "-x", "-x": "+x"}[prof["axis"]]
            block["connectors"] = [{"side": down, "index": 0, "level": 0, "type": "stair_bottom"},
                                   {"side": prof["axis"], "index": 0, "level": levels - 1, "type": "stair_top"}]
            block["walk"] = {"kind": "ramp", "axis": prof["axis"], "from_m": lo, "to_m": hi}
            over = round(max(0.0, (size[2 if along == 0 else 0] - cell) / 2), 2)  # the width ACROSS the climb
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
        import flames
        lt = cur["light"]
        fb = flames.flame_bounds(doc, binary) if lt.get("flame") else None
        if fb:  # revision 56: at the centre of the flame vertices (`_FLAGS` R; several flames: all of them)
            out["light"] = {"pos": [round((fb[0][k] + fb[1][k]) / 2, 3) for k in range(3)], "radius_m": lt["radius_m"],
                            "color": lt["color"], "estimated": False, "emissive": "flags"}
        else:
            pos = [round((b[0][0] + b[1][0]) / 2, 3), round(b[1][1] - 0.1, 3), round((b[0][2] + b[1][2]) / 2, 3)] \
                if lt.get("at", "top") == "top" else lt["offset_m"]
            out["light"] = {"pos": pos, "radius_m": lt["radius_m"], "color": lt["color"], "estimated": lt.get("at") == "top"}
    return out


def flame_node(e, doc, binary, images, spec, source, entries):
    """Revision 56: `light.flame` = "split" (the piece's own flame triangles) or {"graft": donor id, "anchor": "top" |
    "wicks"} (the donor's flame set on each receptacle). The flame stays in the one mesh and material (D21), marked
    `_FLAGS` R = 1; build_tile then places `light.pos` at its centre."""
    import charlod
    import flames
    (uri, data), = images.values()
    png = charlod._png_rows(data)
    try:
        if spec == "split":
            doc, binary, _ = flames.split(doc, binary, png)
        else:
            donor = next(o for o in entries if o["id"] == spec["graft"])
            ddoc, dbin, dimg = gltfio.load(src_path(source, donor["source"]))
            (duri, ddata), = dimg.values()
            dpng = charlod._png_rows(ddata)
            mode = spec["anchor"]
            flame = flames.donor_flame(ddoc, dbin, dpng, mode)
            doc, binary, _ = flames.graft(doc, binary, png, flame, mode, sha256(ddata) == sha256(data), dpng,
                                          spec.get("drop_box"))
    except ValueError as err:
        raise IndexError_(f"{e['id']}: {err}") from err
    return doc, binary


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


def published_names(out=None):
    """{name: sha256} over EVERY catalogue ever written: a name any catalogue published is immutable forever (clients
    cache it `immutable`), even if a later catalogue dropped it."""
    out = out or OUT
    names = {}
    for f in sorted(os.listdir(out)) if os.path.isdir(out) else []:
        if re.fullmatch(r"catalogue-\d+\.json", f):
            with open(os.path.join(out, f), encoding="utf-8") as g:
                names.update(json.load(g).get("sha256", {}))
    return names


class Publisher:
    """Writes immutable files into build/assets/. A name any catalogue published with other bytes is refused
    (Unbumped). A file on disk that no catalogue names (left by a failed index run: files are written before the run's
    final checks) is not published, so it is overwritten."""

    def __init__(self, previous, known=None):
        self.known = dict(known) if known is not None else (dict(previous["sha256"]) if previous else {})
        self.sha = {}
        self.unbumped = []
        self.written = 0

    def put(self, name, data):
        digest = sha256(data)
        before = self.known.get(name)
        path = os.path.join(OUT, name)
        if before is not None and before != digest:
            self.unbumped.append(name)
            return
        if before is None:
            on_disk = None
            if os.path.exists(path):
                with open(path, "rb") as f:
                    on_disk = sha256(f.read())
            if on_disk != digest:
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
        with open(src_path(source, best), "rb") as f:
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
        for root, _, files in os.walk(src_path(source, top)):
            for f in files:
                if f.lower().endswith(".png"):
                    base = CUSTOM_ROOT if top in CUSTOM_PACKS else source
                    rel = os.path.relpath(os.path.join(root, f), base).replace("\\", "/")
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


CHAR_PIPELINE = 5  # bump when charlod changes what it produces


REGION_PIPELINE = 2  # bump when regions.character_cells changes what it finds


def load_region_labels():
    """curation/regions.json (AVATR's labels, 08-characters.md §2.1): {"<texture id>": {"x0,y0": region}}. Keys may
    carry the published revision (`<id>-<rev>.png`): normalised to the texture id, so a texture's new revision keeps
    its labels while its grid is unchanged (the build re-validates every used cell)."""
    path = os.path.join(ROOT, "curation", "regions.json")
    if not os.path.exists(path):
        return {}
    with open(path, encoding="utf-8") as f:
        raw = json.load(f)
    out = {}
    for k, v in raw.items():
        if k.startswith("_"):
            continue
        out[re.sub(r"-\d+\.png$", "", k)] = v
    return out


def region_cells(texture_file, glb):
    """regions.character_cells, cached by input digest (segmentation is pure Python, ~2 s per atlas)."""
    import regions
    path = os.path.join(OUT, texture_file)
    with open(path, "rb") as f:
        key = sha256(f.read() + glb + f"regions:{REGION_PIPELINE}".encode())
    cached = os.path.join(LOD_CACHE, "regions-" + key + ".json")
    if os.path.exists(cached):
        with open(cached, encoding="utf-8") as f:
            return json.load(f)
    cells = regions.character_cells(path, glb)
    os.makedirs(LOD_CACHE, exist_ok=True)
    with open(cached, "w", encoding="utf-8") as f:
        json.dump(cells, f)
    return cells


def region_block(cells, labels, atlas_png, painted):
    """regions.labelled with per-cell linear colours measured on the sampled atlas, cached by input digest."""
    import charlod
    import regions
    key = sha256(atlas_png + json.dumps([cells, labels, painted, REGION_PIPELINE], sort_keys=True).encode())
    cached = os.path.join(LOD_CACHE, "regionblock-" + key + ".json")
    if os.path.exists(cached):
        with open(cached, encoding="utf-8") as f:
            return tuple(json.load(f))
    w, h, n, rows = charlod._png_rows(atlas_png)
    out = regions.labelled(cells, {k: v for k, v in labels.items() if not k.startswith("_")}, painted,
                           regions.Img(w=w, h=h, n=n, rows=rows), keep=labels.get("_keep_against_metal_rule", []))
    os.makedirs(LOD_CACHE, exist_ok=True)
    with open(cached, "w", encoding="utf-8") as f:
        json.dump(out, f)
    return out


LAST_FACE_GROUP = []  # set by character_slots_and_sockets for the character being built
VERIFIED_SOCKETS = set()  # curation/characters.json `socket_verified` (AVATR's visual checks), loaded by index
REST_ROTATION_TOLERANCE = 1e-4  # sockets are offsets in joint frames that equal world axes only if joints are unrotated


def load_slot_rules():
    import slots
    with open(os.path.join(ROOT, "curation", "characters.json"), encoding="utf-8") as f:
        return slots.compile_rules(json.load(f).get("slot_rules", []))


def character_slots_and_sockets(cid, glb, rules):
    """(part_slots, sockets, unmatched node names) of a curated character's indexed GLB (revision 20)."""
    import charlod
    import slots
    doc, binary = gltfio.read_glb(glb)
    binary = bytearray(binary)
    charlod.rigidize(doc, binary)  # rigid parts (dummy helmet, hats) baked into the bind frame, as in the LODs
    binary = bytes(binary)
    world = slots.joint_world(doc, binary)
    err = slots.rest_rotation_error(world)
    if err > REST_ROTATION_TOLERANCE:
        raise IndexError_(f"{cid}: chest/hips/head rotated at bind pose ({err:.2e}): socket offsets would not be world axes")
    rig = rig_of_world(world)
    if abs(world["hips"][1][3] - slots.HIP_HEIGHT[rig]) > 0.01 * slots.HIP_HEIGHT[rig]:
        raise IndexError_(f"{cid}: hips at {world['hips'][1][3]:.3f} m, not the {rig} rig's {slots.HIP_HEIGHT[rig]} m: "
                          "sheath tilts would not clear the ground")
    got = slots.hand_length(world)
    if abs(got - slots.HAND_LENGTH[rig]) > slots.HAND_LENGTH_TOLERANCE * slots.HAND_LENGTH[rig]:
        raise IndexError_(f"{cid}: hand length {got:.3f} m differs from the {rig} rig's {slots.HAND_LENGTH[rig]} m: "
                          "hand_scale_by_rig would be wrong for it")
    parts, unmatched = slots.part_slots(doc, binary, rules)
    socks = slots.sockets(doc, binary, parts, world)
    global LAST_FACE_GROUP
    LAST_FACE_GROUP = slots.face_group(doc, binary, parts)
    return parts, {k: {**v, "socket_verified": k in VERIFIED_SOCKETS} for k, v in socks.items()}, unmatched


def rig_of_world(world):
    """medium / large from the hand length (the two KayKit rigs differ by 2.4x)."""
    import slots
    got = slots.hand_length(world)
    return min(slots.HAND_LENGTH, key=lambda r: abs(slots.HAND_LENGTH[r] - got))


def load_verified_sockets():
    with open(os.path.join(ROOT, "curation", "characters.json"), encoding="utf-8") as f:
        return set(json.load(f).get("socket_verified", []))


VARIANT_BASES = ("color1", "neutral")  # the base of a colour family, first present
VARIANT_FLOAT_TOL = 1e-4  # gltfpack prints floats with ~9 digits: 1e-8..1.5e-5 noise between identical inputs


def _same_json(a, b, tol=VARIANT_FLOAT_TOL):
    if isinstance(a, (int, float)) and isinstance(b, (int, float)) and not isinstance(a, bool):
        return abs(a - b) <= tol
    if isinstance(a, list) and isinstance(b, list):
        return len(a) == len(b) and all(_same_json(x, y, tol) for x, y in zip(a, b))
    if isinstance(a, dict) and isinstance(b, dict):
        return a.keys() == b.keys() and all(_same_json(a[k], b[k], tol) for k in a)
    return a == b


def _texture_offsets(doc):
    """(doc without names, per-material KHR_texture_transform offsets) or (None, None) when a textured material has
    no transform (the offset could not be carried)."""
    import copy
    d = copy.deepcopy(doc)
    offs = []
    for m in d.get("materials", []):
        m.pop("name", None)
        tt = m.get("pbrMetallicRoughness", {}).get("baseColorTexture", {}).get("extensions", {}).get("KHR_texture_transform")
        if tt is None:
            return None, None
        offs.append(tt.pop("offset", [0.0, 0.0]))
    for key in ("nodes", "meshes"):
        for x in d.get(key, []):
            x.pop("name", None)
    d.pop("asset", None)
    return d, offs


def variant_offset(base_glb, glb):
    """[du, dv] when `glb` is `base_glb` with only its texture-transform offset moved (binary chunk byte-identical,
    JSON equal up to float printing, the same shift on every material), else None."""
    bd, bb = gltfio.read_glb(base_glb)
    vd, vb = gltfio.read_glb(glb)
    if bb != vb:
        return _baked_uv_offset(bd, bb, vd, vb)
    bs, bo = _texture_offsets(bd)
    vs, vo = _texture_offsets(vd)
    if bs is None or vs is None or len(bo) != len(vo) or not _same_json(bs, vs):
        return None
    deltas = [[round(v[0] - b[0], 6), round(v[1] - b[1], 6)] for v, b in zip(vo, bo)]
    return deltas[0] if deltas and all(_same_json(x, deltas[0]) for x in deltas) else None


def _baked_uv_offset(bd, bb, vd, vb):
    """Raw (uncompressed) variants whose UVs are baked per colour (grass, flowers): [du, dv] when every attribute and
    index buffer is equal but TEXCOORD_0, shifted by one constant on every vertex, and the JSON matches up to the
    accessors' own bounds; else None. Meshopt-compressed GLBs cannot be decoded here: None."""
    if "EXT_meshopt_compression" in bd.get("extensionsUsed", []) + vd.get("extensionsUsed", []):
        return None
    if len(bd.get("meshes", [])) != len(vd.get("meshes", [])):
        return None
    delta = None
    for bm, vm in zip(bd.get("meshes", []), vd.get("meshes", [])):
        if len(bm["primitives"]) != len(vm["primitives"]):
            return None
        for bp, vp in zip(bm["primitives"], vm["primitives"]):
            if bp["attributes"].keys() != vp["attributes"].keys() or ("indices" in bp) != ("indices" in vp):
                return None
            if "indices" in bp and gltfio.read_accessor(bd, bb, bp["indices"]) != gltfio.read_accessor(vd, vb, vp["indices"]):
                return None
            for a in bp["attributes"]:
                x, y = gltfio.read_accessor(bd, bb, bp["attributes"][a]), gltfio.read_accessor(vd, vb, vp["attributes"][a])
                if len(x) != len(y):
                    return None
                if a != "TEXCOORD_0":
                    if x != y:
                        return None
                    continue
                for p, q in zip(x, y):
                    d = (round(q[0] - p[0], 5), round(q[1] - p[1], 5))
                    if delta is None:
                        delta = d
                    elif abs(d[0] - delta[0]) > 1e-5 or abs(d[1] - delta[1]) > 1e-5:
                        return None
    return [delta[0], delta[1]] if delta is not None else None


def collapse_variants(variant_glbs, assets):
    """D21 (TERRA): a curated colour variant identical to its family's base but for the texture-transform offset gets
    `variant_of` + `variant_uv_offset` in its catalogue entry (ASSET_FORMAT §4.2, revision 24), so all variants of a
    model draw as one instanced mesh with a per-instance UV offset added after the base's transform. Verified on the
    published GLBs. Prints the share of families that collapse."""
    fams = {}
    for cid in variant_glbs:
        if cid not in assets:
            continue  # waiting for its impostor: not published this run
        var = next(t.split(":", 1)[1] for t in assets[cid]["tags"] if t.startswith("variant:"))
        if cid.endswith("." + var):
            fams.setdefault(cid[: -len(var) - 1], {})[var] = cid
    full = partial = 0
    not_collapsible = []
    for model, vs in sorted(fams.items()):
        if len(vs) < 2:
            continue
        base = next((b for b in VARIANT_BASES if b in vs), sorted(vs)[0])
        offsets = {v: variant_offset(variant_glbs[vs[base]], variant_glbs[cid]) for v, cid in vs.items() if v != base}
        ok = {v: o for v, o in offsets.items() if o is not None}
        for v, o in ok.items():
            assets[vs[v]]["variant_of"] = vs[base]
            assets[vs[v]]["variant_uv_offset"] = o
        if len(ok) == len(offsets):
            full += 1
        else:
            partial += bool(ok)
            not_collapsible.append(model)
    total = full + len(not_collapsible)
    print(f"colour variants: {full}/{total} curated families collapse onto their base (variant_uv_offset)"
          + (f"; not: {not_collapsible[:8]}{' …' if len(not_collapsible) > 8 else ''}" if not_collapsible else ""))


def build_impostor_arrays(assets, tex_entries):
    """TERRA (revision 30): the impostor level collapses like the mesh levels. For each colour family whose variants
    collapse onto their base (variant_of) and all carry an impostor of the same atlas size and normal atlas:
    `impostor_arrays[base] = {width, height, albedo: [files, layer order: base, then variants by id], normal}` and every
    member's catalogue entry gets `impostor_array` (= base) + `impostor_layer`. No new files: the layers are the
    per-variant albedo atlases already published (a consumer builds one GPU array, as for the character arrays)."""
    fams = {}
    for cid, a in assets.items():
        base = a.get("variant_of")
        if base and base in assets:
            fams.setdefault(base, []).append(cid)
    out = {}
    for base, members in sorted(fams.items()):
        ids = [base] + sorted(members)
        imps = [assets[i].get("impostor") for i in ids]
        if not all(imps) or len({i["normal"] for i in imps}) != 1:
            continue
        sizes = set()
        for i in imps:
            t = tex_entries.get(re.sub(r"-\d+\.ktx2$", "", i["albedo"]))
            sizes.add((t["width"], t["height"]) if t else None)
        if len(sizes) != 1 or None in sizes:
            continue
        w, h = sizes.pop()
        out[base] = {"width": w, "height": h, "albedo": [i["albedo"] for i in imps], "normal": imps[0]["normal"]}
        for layer, i in enumerate(ids):
            assets[i]["impostor_array"] = base
            assets[i]["impostor_layer"] = layer
    if out:
        print(f"impostor arrays: {len(out)} families, {sum(len(v['albedo']) for v in out.values())} layers")
    return out


ARRAY_NAMES = {512: "char512", 1024: "char1024"}
MIP_MIN_CELL = 4  # texels: a swatch cell narrower than this at a mip level bleeds into its neighbours


def build_texture_arrays(layer_users, revs, pub, imp_textures, assets, ktx):
    """A4d (ASSET_FORMAT §4.2, revision 21): every texture the curated characters' merged levels sample, as a KTX2
    UASTC layer at its array class size (chartex: 512² unless the error at the users' UVs exceeds the limit), published
    as `<texture id>.uastc<size>-<rev>.ktx2`. Returns the manifest {array: {size, layers: [file]}} (layers sorted by
    file name) and writes `texture_array: {array, layer}` into each user's catalogue entry. Without ktx and without a
    cached encode it publishes nothing and says so."""
    import chartex
    if not layer_users:
        return None
    built = {}
    for file, u in sorted(layer_users.items()):
        points = chartex.uv_points(u["uvs"], sorted(u["painted"]))
        try:
            data, meta = chartex.build_layer(ktx, os.path.join(OUT, file), points, LOD_CACHE) if ktx else                 chartex.cached_layer(os.path.join(OUT, file), points, LOD_CACHE)
        except RuntimeError as x:
            raise IndexError_(f"texture arrays: {x}") from x
        if data is None:
            print("texture arrays: ktx needed (--ktx or env KTX); layers not published this run", file=sys.stderr)
            return None
        base = re.sub(r"-\d+\.png$", "", file)
        layer_id = f"{base}.uastc{meta['size']}"
        rev = revs["textures"].get(layer_id, 1)
        revs["textures"][layer_id] = rev
        name = f"{layer_id}-{rev}.ktx2"
        pub.put(name, data)
        imp_textures[layer_id] = {"rev": rev, "file": name, "bytes": len(data), "width": meta["size"], "height": meta["size"]}
        built[file] = (meta["size"], name, meta)
    manifest = {}
    for size, array in ARRAY_NAMES.items():
        layers = sorted(name for s, name, _ in built.values() if s == size)
        if layers:
            # max_mip (revision 27): the last mip level whose smallest swatch cell is still >= MIP_MIN_CELL texels wide:
            # below it, the whole-image mip chain blends neighbouring swatches (no per-cell padding in KayKit atlases)
            cells = [layer_users[f]["grid"][0] * size / layer_users[f]["grid"][1]
                     for f, (s, _, _) in built.items() if s == size and layer_users[f]["grid"]]
            entry = {"size": size, "layers": layers}
            if cells:
                entry["max_mip"] = max(0, int(math.floor(math.log2(min(cells) / MIP_MIN_CELL))))
            manifest[array] = entry
    for file, (size, name, meta) in built.items():
        for cid in layer_users[file]["ids"]:
            assets[cid]["texture_array"] = {"array": ARRAY_NAMES[size], "layer": manifest[ARRAY_NAMES[size]]["layers"].index(name)}
    worst = max(built.values(), key=lambda b: b[2]["max_err"])
    print(f"texture arrays: " + ", ".join(f"{a} {len(m['layers'])} layers" for a, m in manifest.items())
          + f"; worst level-0 error {worst[2]['max_err']}/255 ({worst[1]})")
    return manifest


LOCOMOTION = re.compile(r"(^|_)(Walk|Walking|Run|Running|Crawl|Crawling|Crouch|Crouching|Sneak|Sneaking|Strafe|Jog|Sprint)(_|$)")
STRIDE_CALIBRATION = ("kk.anim.rig_medium_movementbasic", "Running_A")  # contact-measured run: the stride constant
DURATION_TOL_S = 0.05
_STRIDE_K = {}


def load_clip_metadata():
    """curation/clips.json (AVATR's clip analysis, core/clip-analysis.ts): {rig: {measured_on, height_m, animsets:
    {animset id: {clip: {duration_s, loop, natural_speed_mps, gait, direction, contacts}}}}} → {animset id: {clip: m}}."""
    path = os.path.join(ROOT, "curation", "clips.json")
    if not os.path.exists(path):
        return {}
    with open(path, encoding="utf-8") as f:
        raw = json.load(f)
    out = {}
    for rig in raw.values():
        for aid, clips in rig.get("animsets", {}).items():
            out[aid] = clips
    return out


def _stride_k(source, entries):
    """The stride constant (clipstride), calibrated on STRIDE_CALIBRATION's contact-measured speed."""
    import clipstride
    if "k" not in _STRIDE_K:
        aid, clip = STRIDE_CALIBRATION
        e = next(x for x in entries if x["id"] == aid)
        doc, binary, _ = gltfio.load(src_path(source, e["source"]))
        meta = load_clip_metadata()[aid][clip]
        _STRIDE_K["k"] = clipstride.calibrate(doc, binary, clip, meta["natural_speed_mps"])
    return _STRIDE_K["k"]


def clip_metadata(e, clips, clip_meta, source, entries):
    """animset clips[] with AVATR's measured metadata (ASSET_FORMAT §5.2, revision 26): `loop`, `contacts` (per foot,
    phase intervals), and for LOCOMOTION clips only (looping, name in LOCOMOTION) `natural_speed_mps` + `direction`
    [x left, z forward] + `speed_source`: "contacts" when measured from foot contacts, "stride" when estimated from the
    feet's excursion for flight-phase runs (no measurable contact; constant calibrated on Medium Running_A). Speeds of
    non-locomotion clips (attack foot shuffle: drift) are not published; an unknown speed is absent, never 0, with
    `speed_note`. Fails on a clip the animset does not have or a duration that disagrees."""
    meta = clip_meta.get(e["id"])
    if not meta:
        return clips
    names = {c["name"] for c in clips}
    unknown = sorted(set(meta) - names)
    if unknown:
        raise IndexError_(f"curation/clips.json: {e['id']} has no clip(s) {unknown}")
    out = []
    for c in clips:
        m = meta.get(c["name"])
        if m is None:
            out.append(c)
            continue
        if abs(m["duration_s"] - c["duration_s"]) > DURATION_TOL_S:
            raise IndexError_(f"curation/clips.json: {e['id']} {c['name']}: duration {m['duration_s']} vs {c['duration_s']}")
        c = {**c, "loop": bool(m["loop"])}
        if m.get("contacts"):
            c["contacts"] = m["contacts"]
        if m["loop"] and LOCOMOTION.search(c["name"]):
            c["locomotion"] = True
            if m.get("natural_speed_mps") and m.get("direction"):
                c.update(natural_speed_mps=m["natural_speed_mps"], direction=m["direction"], speed_source="contacts")
            elif re.search(r"(^|_)Run", c["name"]):
                import clipstride
                doc, binary, _ = gltfio.load(src_path(source, e["source"]))
                v = clipstride.stride_speed(doc, binary, c["name"], _stride_k(source, entries))
                c.update(natural_speed_mps=round(v, 2), direction=[0, 1], speed_source="stride",
                         speed_note="no measurable foot contact (flight phase): estimated from the feet's fore-aft "
                                    "excursion, calibrated on Medium Running_A")
            else:
                c["speed_note"] = m.get("gait", "no speed measured")
        out.append(c)
    # revision 37 (AVATR A4 item 1): category, upper_ok, events; measured where possible, rules marked as such,
    # AVATR's own values in curation/clips.json win (clipmeta.py)
    import clipmeta
    import clipstride
    loaded = {}

    def tracks(joints, name):
        if "doc" not in loaded:
            loaded["doc"] = gltfio.load(src_path(source, e["source"]))[:2]
        doc, binary = loaded["doc"]
        return clipstride.joint_tracks(doc, binary, name, joints, 96)[0]
    annotated = []
    for c in out:
        override = meta.get(c["name"]) or {}
        try:
            extra = clipmeta.annotate(c, c.get("contacts"), lambda joints, n=c["name"]: tracks(joints, n),
                                      {k: override[k] for k in ("category", "upper_ok", "events", "excluded", "additive_ok",
                                                                "displacement") if k in override})
        except ValueError as err:
            raise IndexError_(f"curation/clips.json: {e['id']}: {err}") from err
        annotated.append({**c, **extra})
    return annotated


ROOT_CHECK = {"kk.anim.rig_medium_general": "Idle_A", "kk.anim.rig_medium_movementbasic": "Walking_A",
              "kk.anim.rig_large_general": "Idle_A", "kk.anim.rig_large_movementbasic": "Walking_A"}
ROOT_TOL_M = 0.01


def check_root_on_ground(source, entries, tracks=None):
    """Revision 40 (AVATR's feet socket check): the `feet` socket sits on `root`, so `root` must stay on the ground
    (y = 0 +- ROOT_TOL_M) through every rig's idle and walk clip. Returns the violations."""
    import clipstride
    by_id = {e["id"]: e for e in entries}
    bad = []
    for aid, clip in ROOT_CHECK.items():
        if aid not in by_id:
            continue
        if tracks is None:
            doc, binary, _ = gltfio.load(src_path(source, by_id[aid]["source"]))
            ys = [p[1] for p in clipstride.joint_tracks(doc, binary, clip, ["root"], 48)[0]["root"]]
        else:
            ys = tracks(aid, clip)
        worst = max(abs(y) for y in ys)
        if worst > ROOT_TOL_M:
            bad.append(f"{aid} {clip}: root {worst:.3f} m off the ground")
    return bad


def colour_semantics(loaded, props, tex_files):
    """hue/lightness tags of curated colour variants (swatches.py, revision 31), dominant colours cached by input digest."""
    import swatches
    from measure_textures import read_png
    measured, pngs = {}, {}
    cache_path = os.path.join(LOD_CACHE, "swatches.json")
    cache = json.load(open(cache_path, encoding="utf-8")) if os.path.exists(cache_path) else {}
    for e, doc, binary in loaded:
        var = next((t.split(":", 1)[1] for t in e["tags"] if t.startswith("variant:")), None)
        cur = curate(e["id"], props)
        if not var or not cur or not e.get("tex"):
            continue
        tex = tex_files[sorted(set(e["tex"].values()))[0]]
        key = sha256(bytes(binary) + json.dumps([doc.get("materials"), tex]).encode())
        if key not in cache:
            if tex not in pngs:
                pngs[tex] = read_png(os.path.join(OUT, tex))
            rgb = swatches.dominant_colour(doc, binary, pngs[tex])
            cache[key] = list(rgb) if rgb else None
        if cache[key]:
            measured[e["id"]] = (e["pack"], var, cur.get("class") in ("rock", "pebbles"), tuple(cache[key]))
    os.makedirs(LOD_CACHE, exist_ok=True)
    with open(cache_path, "w", encoding="utf-8") as f:
        json.dump(cache, f)
    return swatches.column_semantics(measured)


def load_character_curation():
    """The curated characters; refuses one that D19 dropped (curation/characters.json `dropped`)."""
    with open(os.path.join(ROOT, "curation", "characters.json"), encoding="utf-8") as f:
        d = json.load(f)
    both = set(d["lods"]) & set(d.get("dropped", []))
    if both:
        raise IndexError_(f"curation/characters.json: dropped by D19 but listed in lods: {sorted(both)}")
    return set(d["lods"])


def extract_embedded_images(doc, binary, images):
    """Embedded images of a GLB become URI images (published as shared textures, AVATR requirement e). Returns the count."""
    n = 0
    for i, img in enumerate(doc.get("images", [])):
        if "bufferView" not in img:
            continue
        v = doc["bufferViews"][img["bufferView"]]
        data = bytes(binary[v.get("byteOffset", 0): v.get("byteOffset", 0) + v["byteLength"]])
        images[i] = (snake(img.get("name") or f"texture_{i}") + ".png", data)
        n += 1
    return n


def build_character(e, glb, tex_files, atlas_name, gltfpack, head_nodes=()):
    """A curated character's GLB with lod0 (parts) / lod1 / lod2 (merged), render.lods, and its painted atlas bytes (or
    None). Cached by input digest like prop LODs (08-characters.md §1)."""
    import subprocess
    import charlod
    key = sha256(glb + json.dumps({"pipeline": CHAR_PIPELINE, "levels": charlod.LEVELS, "atlas": atlas_name,
                                   "head": sorted(head_nodes), "ladder": charlod.HEAD_LADDER,
                                   "keep": charlod.FEATURE_KEEP}).encode())
    cached = os.path.join(LOD_CACHE, "char-" + key)
    if os.path.exists(cached + ".glb"):
        with open(cached + ".glb", "rb") as f, open(cached + ".json", encoding="utf-8") as g:
            meta = json.load(g)
        atlas = None
        if meta["atlas"]:
            with open(cached + ".png", "rb") as f2:
                atlas = f2.read()
        with open(cached + ".glb", "rb") as f3:
            return f3.read(), meta["lods"], atlas
    if not gltfpack:
        raise IndexError_("character LODs to build: pass --gltfpack or set GLTFPACK")
    import tempfile
    doc, _ = gltfio.read_glb(glb)
    files = {im["uri"]: open(os.path.join(OUT, im["uri"]), "rb").read() for im in doc.get("images", []) if "uri" in im}
    try:
        out, binary, atlas, report = charlod.build_char_lods(glb, gltfpack, files, head_nodes)
    except charlod.CharLodError as x:
        raise IndexError_(f"{e['id']}: {x}") from x
    for im in out.get("images", []):
        if im.get("uri") == "atlas.png":
            im["uri"] = atlas_name
    with tempfile.TemporaryDirectory() as tmp:
        for uri, data in {**files, **({atlas_name: atlas} if atlas else {})}.items():
            with open(os.path.join(tmp, uri), "wb") as f:
                f.write(data)
        merged, final = os.path.join(tmp, "merged.glb"), os.path.join(tmp, "final.glb")
        charlod.carry_flags(out, True)
        with open(merged, "wb") as f:
            f.write(gltfio.write_glb(out, binary))
        r = subprocess.run([gltfpack, "-i", merged, "-o", final, "-c", "-vpf", "-tr", "-kn"], capture_output=True, text=True)
        if r.returncode:
            raise IndexError_(f"{e['id']}: gltfpack final pass: {r.stderr[-300:]}")
        with open(final, "rb") as f:
            doc, fbin = gltfio.read_glb(f.read())
    charlod.carry_flags(doc, False)
    index_of = {n.get("name"): i for i, n in enumerate(doc["nodes"])}
    b = e["stats"]["bounds"]
    extent = max(b[1][k] - b[0][k] for k in range(3))
    lods = []
    for k, name in enumerate(["lod0"] + [n for n, _ in charlod.LEVELS]):
        if name not in index_of:
            raise IndexError_(f"{e['id']}: gltfpack dropped LOD node {name}")
        if k:
            doc["nodes"][index_of[name]].setdefault("extensions", {})["KHR_node_visibility"] = {"visible": False}
        err = 0.0 if not k else float(dict(zip(charlod.LEVELS[k - 1][1][::2], charlod.LEVELS[k - 1][1][1::2]))["-se"])
        lods.append({"node": name, "triangles": gltfio.node_triangles(doc, index_of[name]),
                     "vertices": gltfio.node_vertices(doc, index_of[name]), "error_m": round(err * extent, 3)})
    for k, name in enumerate(["lod0"] + [n for n, _ in charlod.LEVELS]):  # AVATR 2: flags on every merged primitive
        for p in gltfio.node_primitives(doc, index_of[name]):
            acc = doc["accessors"][p["attributes"][charlod.FLAGS_ATTR]] if charlod.FLAGS_ATTR in p["attributes"] else None
            if bool(k) != (acc is not None):
                raise IndexError_(f"{e['id']}: {name}: {charlod.FLAGS_ATTR} {'missing' if k else 'unexpected'}")
            if acc and (acc["componentType"], acc.get("normalized"), acc["type"]) != (5121, True, "VEC4"):
                raise IndexError_(f"{e['id']}: {name}: {charlod.FLAGS_ATTR} is not normalized u8 VEC4: {acc}")
    doc["extensionsUsed"] = sorted(set(doc.get("extensionsUsed", [])) | {"KHR_node_visibility"})
    data = gltfio.write_glb(doc, fbin)
    os.makedirs(LOD_CACHE, exist_ok=True)
    with open(cached + ".glb", "wb") as f:
        f.write(data)
    if atlas:
        with open(cached + ".png", "wb") as f:
            f.write(atlas)
    with open(cached + ".json", "w", encoding="utf-8") as f:
        json.dump({"lods": lods, "atlas": bool(atlas), "report": report},
                  f, indent=1)
    return data, lods, atlas


KIT_CLASSES = ("weapon", "ammo", "effect", "emplacement", "gear")  # props drawn with their owner character's atlas
PER_DROP_PACKS = ("mm4", "mm5", "mm6")  # Mystery Monthly: no pack atlas, every drop ships its own textures


def check_batchable(curated):
    """D21: a curated asset is one draw per (asset, LOD level) under thin instancing, so its GLB has exactly one
    material (a merged held prop counts its merged levels' one), and every curated GLB of a pack names the same
    texture set (one atlas per pack). Kit props (KIT_CLASSES: weapons, ammo, effects, emplacements, gear) sample their
    owner character's atlas, a layer of the character texture arrays: they group by texture set, not by pack
    (mmo-main 2026-11-06). curated: [(id, pack, material count, texture files[, class])]. Returns the violations."""
    bad = [f"{c[0]}: {c[2]} material(s), expected 1" for c in curated if c[2] != 1]
    by_pack = {}
    for c in curated:
        if (len(c) > 4 and c[4] in KIT_CLASSES) or c[1] in PER_DROP_PACKS:
            continue  # grouped by texture: kit props and per-drop packs sample character atlases (array layers)
        i, pack, _, tex = c[:4]
        by_pack.setdefault(pack, {}).setdefault(tuple(tex), []).append(i)
    for pack, sets in sorted(by_pack.items()):
        if len(sets) > 1:
            bad.append(f"pack {pack}: curated GLBs name {len(sets)} texture sets: " + "; ".join(
                f"{list(t)} ({len(ids)}, e.g. {ids[0]})" for t, ids in sorted(sets.items(), key=lambda kv: -len(kv[1]))))
    return bad


def kit_extra_textures(curated, character_textures):
    """Kit props whose texture is no curated character's atlas: each brings that atlas as an extra texture outside the
    character arrays (guns of dropped characters: style:modern/scifi, not in default content). {texture: [ids]}."""
    out = {}
    for c in curated:
        if len(c) > 4 and c[4] in KIT_CLASSES:
            for t in c[3]:
                base = re.sub(r"\.merged-\d+\.png$|-\d+\.png$", "", t)
                if base not in character_textures:
                    out.setdefault(base, []).append(c[0])
    return out


def index(source, gltfpack=None, ktx=None):
    fmt_rev = format_revision()  # first: nothing is written under a revision the contract does not describe yet
    stale = os.path.join(ROOT, "build", "unbumped.txt")
    if os.path.exists(stale):  # a listing from an earlier run must never be bumped by mistake (revision 40 slip)
        os.remove(stale)
    import charlod
    entries = discover(source)
    entries += derived_entries(entries)
    revs = load_revisions()
    os.makedirs(OUT, exist_ok=True)
    previous = latest_catalogue()
    pub = Publisher(previous, published_names())

    # First pass: read every source, collect textures (deduplicated by content within a pack) and rig joint sets.
    loaded, textures, tex_by_digest = [], {}, {}
    rig_sets = {}
    scales = load_scales()
    props = load_props()
    tile_rules = load_tiles()
    unresolved = []
    char_lods = load_character_curation()
    region_labels = load_region_labels()
    slot_rules = load_slot_rules()
    clip_meta = load_clip_metadata()
    global VERIFIED_SOCKETS
    VERIFIED_SOCKETS = load_verified_sockets()
    variant_glbs = {}  # curated colour variants: id -> published GLB bytes
    layer_users = {}  # sampled texture file -> its curated characters, their UVs, painted cells (A4d)
    slot_unmatched = []
    region_missing = []  # contradictions (metal rule): fail the build
    opening_bad = []  # revision 41: door/gate/arch openings blocked by a collider or a walk step (fail the build)
    height_bad = []  # revision 37: curated props outside their class's plausible height (a scale slip): fail the build
    region_pending = []  # characters published without `regions` until AVATR labels them
    char_textures = set()
    for e in entries:
        if e.get("derive", {}).get("merge"):
            doc, binary, images = merge_parts(source, e["derive"]["merge"])
        elif e.get("derive", {}).get("build"):
            doc, binary, images = build_asset(source, e)
        else:
            doc, binary, images = gltfio.load(src_path(source, e["source"]))
        e["bound_textures"] = bind_named_textures(doc, images, source, e["source"])
        e["extracted"] = extract_embedded_images(doc, binary, images) if e["id"] in char_lods else 0
        cur0 = curate(e["id"], props)
        if cur0.get("weapon") and len(doc.get("materials", [])) > 1:
            # held props merged on a shared texture: the reserved cell must be free for ALL of them (both shields)
            main = next(i for i, m in enumerate(doc["materials"]) if "baseColorTexture" in m.get("pbrMetallicRoughness", {}))
            e["merge_footprint"] = charlod.uv_footprint_cells(doc, binary, main, MERGE_TEXTURE_PX)
        unresolved += check_textures_resolve(e["id"], classify(doc, gltfio.clips(doc, binary)), doc, images)
        if e.get("derive") and e["source"].lower().endswith(".glb"):
            raise IndexError_(f"{e['id']}: derived transforms {sorted(e['derive'])} on a .glb source are not supported "
                              "(it would be published unchanged)")
        if e.get("derive", {}).get("uv_remap"):
            doc, binary = apply_uv_remap(doc, binary, e["derive"]["uv_remap"])
        if e.get("derive", {}).get("drop_uv"):
            doc, binary = drop_uv_faces(doc, binary, e["derive"]["drop_uv"])
        if e["id"] in SPLIT_PARTS:  # revision 38: a moving part baked into the piece's one mesh, split off by islands
            doc, binary, door = split_part(doc, binary, SPLIT_PARTS[e["id"]])
            e["opening_part"] = {"node": SPLIT_PARTS[e["id"]], "motion": "lift", "travel_m": round(door["size"][1], 3)}
        elif e.get("derive", {}).get("crumble"):  # revision 53: the pit edge B item: the floor broken off, a cliff
            import colliders
            y_top = max(p[1] for t in colliders.world_triangles(doc, binary) for p in t)
            doc, binary = crumble(doc, binary, e["derive"]["crumble"])
            bad = crumble_check(colliders.world_triangles(doc, binary), e["derive"]["crumble"], y_top)
            if bad:
                raise IndexError_(f"{e['id']}: crumble check: " + "; ".join(bad[:4]))
        elif e.get("derive", {}).get("hole"):  # revision 52: the broken ceiling B item: a ragged hole punched through
            doc, binary = punch_hole(doc, binary, e["derive"]["hole"])
        elif e.get("derive", {}).get("split_x"):  # revision 51: the secret door B item: a hinged panel cut from the wall
            sx = e["derive"]["split_x"]
            doc, binary = split_x(doc, binary, sx["half_m"], sx["node"], sx.get("y_m"))
            e["opening_part"] = {"node": sx["node"], "motion": "swing", "hinge": sx["hinge"], "axis": [0, 1, 0],
                                 "open_deg": [-90, 90], "secret": True}
        elif e["id"] in SECRET_DOORS:
            node = next(n["name"] for n in doc["nodes"] if "mesh" in n)
            e["opening_part"] = {"node": node, "motion": "slide", "axis": [0, -1, 0], "travel_m": 4.0, "secret": True}
        elif opening_part(doc):
            e["opening_part"] = opening_part(doc)
        flame = curate_tile(e["id"], tile_rules).get("light", {}).get("flame")
        if flame:  # revision 56: the flame marked emissive in `_FLAGS` (flames.py)
            doc, binary = flame_node(e, doc, binary, images, flame, source, entries)
        e["scale"] = (1.0 if e.get("derive", {}).get("build")  # builders emit metres: no pack factor (Hex 8.9 / 3.11)
                      else scale_of(scales, e.get("derived_from", e["id"]), e["pack"]))
        e["scale"] *= e.get("derive", {}).get("scale", 1.0)
        if e["scale"] != 1.0:
            if e["source"].lower().endswith(".glb"):
                raise IndexError_(f"{e['id']}: world scale on a .glb source is not supported yet")
            doc = gltfio.with_root_scale(doc, e["scale"], WORLD_SCALE_NODE)
        if "scale_xyz" in e.get("derive", {}):  # revision 44: a per-axis squash in the piece frame (cave walls: 1 m band)
            if e["scale"] == 1.0:
                doc = gltfio.with_root_scale(doc, 1.0, WORLD_SCALE_NODE)
            doc["nodes"][-1]["scale"] = [e["scale"] * f for f in e["derive"]["scale_xyz"]]
        if "yaw" in e.get("derive", {}):  # revision 34: bake a turn about +Y (a hex bridge spanning at 30 deg -> along z)
            if e["scale"] == 1.0 and "scale_xyz" not in e["derive"]:
                doc = gltfio.with_root_scale(doc, 1.0, WORLD_SCALE_NODE)
            h = math.radians(e["derive"]["yaw"]) / 2
            doc["nodes"][-1]["rotation"] = [0.0, math.sin(h), 0.0, math.cos(h)]
        if "tilt" in e.get("derive", {}):  # revision 41: lean (degrees about +X, after any yaw): windswept trees
            if e["scale"] == 1.0 and "yaw" not in e["derive"] and "scale_xyz" not in e["derive"]:
                doc = gltfio.with_root_scale(doc, 1.0, WORLD_SCALE_NODE)
            h = math.radians(e["derive"]["tilt"]) / 2
            q = doc["nodes"][-1].get("rotation", [0.0, 0.0, 0.0, 1.0])
            t = [math.sin(h), 0.0, 0.0, math.cos(h)]  # q * t: tilt in the asset's frame, then the yaw
            doc["nodes"][-1]["rotation"] = [q[3] * t[0] + q[0] * t[3] + q[1] * t[2] - q[2] * t[1],
                                            q[3] * t[1] - q[0] * t[2] + q[1] * t[3] + q[2] * t[0],
                                            q[3] * t[2] + q[0] * t[1] - q[1] * t[0] + q[2] * t[3],
                                            q[3] * t[3] - q[0] * t[0] - q[1] * t[1] - q[2] * t[2]]
        if "sink" in e.get("derive", {}):
            doc = rest_on_ground(doc, e["derive"]["sink"], e["scale"] != 1.0 or any(k in e["derive"] for k in ("yaw", "tilt", "scale_xyz")))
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
                pre = "cu" if e["pack"] in CUSTOM_PACKS.values() else "kk"
                tex_id = f"{pre}.{e['pack']}.{stem}"
                n = 2
                while tex_id in textures:  # same file name, other bytes, same pack
                    tex_id, n = f"{pre}.{e['pack']}.{stem}_{n}", n + 1
                tex_by_digest[key] = tex_id
                textures[tex_id] = {"data": data, "size": gltfio.png_size(data)}
            e["tex"][i] = tex_by_digest[key]
        # Rigs: KayKit's canonical animsets, and custom animsets (revision 63: a custom character's clips, rig:<name>
        # from its rig_<name>/ folder).
        if e["kind"] == "animset" and (e["pack"] == CANONICAL_PACK or e["pack"] in CUSTOM_PACKS.values()):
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

    hue_tags = colour_semantics(loaded, props, tex_files)
    assets = {}
    impostor_layouts = {}  # revision 57: one atlas layout for every impostor of a catalogue (impostor_layout)
    pending_impostors = []
    curated = []  # (id, pack, materials, textures) of every curated asset: the D21 batching invariant
    imp_textures = {}  # texture id -> catalogue texture entry (impostor atlases)
    for e, doc, binary in loaded:
        rev = revs["assets"].setdefault(e["id"], 1)
        glb_name, desc_name = f"{e['id']}-{rev}.glb", f"{e['id']}-{rev}.json"
        if e["source"].lower().endswith(".glb") and not e["bound_textures"] and not e["extracted"]:
            with open(src_path(source, e["source"]), "rb") as f:
                glb = f.read()
        else:
            for i, tex_id in e["tex"].items():
                img = doc["images"][i]
                img["uri"] = tex_files[tex_id]
                img.pop("bufferView", None)
            glb = gltfio.write_glb(doc, binary)
        cur = curate(e["id"], props)
        raw_glb = glb
        regions_desc = None
        char_parts = char_sockets = None
        lods = []
        extra_tex = []
        lod_errors = lod_spec(cur, props)
        if lod_errors:
            b = e["stats"]["bounds"]
            extent = max(b[1][k] - b[0][k] for k in range(3))
            merge = None
            if cur.get("weapon") and len(doc.get("materials", [])) > 1:  # ballistic shields (mmo-main 2026-11-06)
                src_tex = sorted(set(e["tex"].values()))
                if len(src_tex) != 1:
                    raise IndexError_(f"{e['id']}: {len(src_tex)} textures on a held prop; atlas packing needed")
                merge_id = f"{src_tex[0]}.merged"
                merge = f"{merge_id}-{revs['textures'].get(merge_id, 1)}.png"
            used = set()
            if merge:
                for o in entries:
                    if o.get("merge_footprint") and sorted(set(o["tex"].values())) == src_tex:
                        used |= o["merge_footprint"]
            glb, lods, prop_atlas = build_lods(glb, lod_errors, extent, gltfpack, merge, used)
            lods = [dict(level) for level in lods]
            if prop_atlas:
                revs["textures"][merge_id] = revs["textures"].get(merge_id, 1)
                if merge_id in imp_textures and pub.sha.get(merge) != sha256(prop_atlas):
                    raise IndexError_(f"{merge_id}: users of {src_tex[0]} painted different reserved cells")
                extra_tex.append(merge)
                pub.put(merge, prop_atlas)
                w, h = gltfio.png_size(prop_atlas)
                imp_textures[merge_id] = {"rev": revs["textures"][merge_id], "file": merge, "bytes": len(prop_atlas),
                                          "width": w, "height": h}
        elif e["id"] in char_lods:
            # one painted atlas per source texture (6 skeletons share one): `<texture id>.merged`
            src_tex = sorted(set(e["tex"].values()))
            if len(src_tex) != 1:
                raise IndexError_(f"{e['id']}: {len(src_tex)} textures; atlas packing needed (08-characters.md §1.1)")
            atlas_id = f"{src_tex[0]}.merged"
            atlas_rev = revs["textures"].get(atlas_id, 1)
            atlas_name = f"{atlas_id}-{atlas_rev}.png"
            index_glb = glb
            char_parts, char_sockets, unmatched = character_slots_and_sockets(e["id"], index_glb, slot_rules)
            slot_unmatched += [f"{e['id']}: {n}" for n in unmatched]
            head_nodes = LAST_FACE_GROUP  # head + face slots + face-covering headwear (slots.face_group)
            glb, lods, atlas = build_character(e, glb, tex_files, atlas_name, gltfpack, head_nodes)
            sampled = atlas_name if atlas else tex_files[src_tex[0]]
            idoc, ibin = gltfio.read_glb(index_glb)
            uvs = [uv for m in idoc["meshes"] for p in m["primitives"] if "TEXCOORD_0" in p["attributes"]
                   for uv in gltfio.read_accessor(idoc, ibin, p["attributes"]["TEXCOORD_0"])]
            painted = [c["px"] for c in region_cells(tex_files[src_tex[0]], index_glb)["painted"]] if atlas else []
            layer_users.setdefault(sampled, {"ids": [], "uvs": [], "painted": set(), "grid": None})
            rc = region_cells(tex_files[src_tex[0]], index_glb)
            if rc["grid_px"]:
                layer_users[sampled]["grid"] = (min(rc["grid_px"]), rc["size"][0])  # smallest swatch side, atlas width
            layer_users[sampled]["ids"].append(e["id"])
            layer_users[sampled]["uvs"] += uvs
            layer_users[sampled]["painted"] |= {tuple(px) for px in painted}
            if src_tex[0] in region_labels:
                import regions
                cells = region_cells(tex_files[src_tex[0]], index_glb)
                block, missing = region_block(cells, region_labels[src_tex[0]], atlas or open(
                    os.path.join(OUT, tex_files[src_tex[0]]), "rb").read(), bool(atlas))
                region_missing += [f"{e['id']} ({src_tex[0]}): {k}" for k in missing if "metal rule" in k]
                unlabelled = [k for k in missing if "metal rule" not in k]
                if unlabelled:  # published only when complete: AVATR labels the rest (08-characters.md §2)
                    region_pending.append(f"{e['id']} ({src_tex[0]}): {len(unlabelled)} cell(s) {unlabelled}")
                else:
                    regions_desc = {"atlas": atlas_name if atlas else tex_files[src_tex[0]], **block}
            else:
                region_pending.append(f"{e['id']}: no labels yet for {src_tex[0]}")
            if atlas:
                revs["textures"][atlas_id] = atlas_rev
                if atlas_id in imp_textures and pub.sha.get(atlas_name) != sha256(atlas):
                    raise IndexError_(f"{atlas_id}: characters sharing {src_tex[0]} painted different reserved cells")
                extra_tex.append(atlas_name)
                pub.put(atlas_name, atlas)
                w, h = gltfio.png_size(atlas)
                imp_textures[atlas_id] = {"rev": atlas_rev, "file": atlas_name, "bytes": len(atlas), "width": w, "height": h}
        pub.put(glb_name, glb)
        if cur and any(t.startswith("variant:") for t in e["tags"]):
            variant_glbs[e["id"]] = glb  # D21: colour variants collapsing onto their base (variant_uv_offset)

        impostor = None
        bnd = e["stats"]["bounds"]
        imp = impostor_spec(cur, props, (bnd[1][1] - bnd[0][1]) if bnd else None)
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
        if e.get("derive", {}).get("tint"):  # revision 45: a neutral albedo the consumer tints: no measured hue, a tint tag
            tags += curated_tags(cur) + [f"tint:{e['derive']['tint']}"]
        elif e.get("derive", {}).get("hue"):  # revision 46: a builder asset on other columns (leaf litter): its stated hue
            tags += curated_tags(cur) + [f"hue:{e['derive']['hue']}"] + [t for t in hue_tags.get(e["id"], [])
                                                                        if t.startswith("lightness:")]
        else:
            tags += curated_tags(cur) + hue_tags.get(e["id"], [])
        if cur.get("class") == "grass":
            field = props.get("grass_density", {}).get("field_max_tris", 44)
            tags.append("grass_density:" + ("field" if e["stats"]["triangles"] <= field else "clump"))
        tile_cur = curate_tile(e["id"], tile_rules)
        tile_extra = build_tile(e, doc, binary, tile_cur, tile_rules) if tile_cur else {}
        if e.get("opening_part") and tile_extra.get("tile"):
            tile_extra["tile"]["opening_part"] = e["opening_part"]  # revision 38
        if (cur or tile_cur or e["id"] in char_lods) and not any(t.startswith("style:") for t in tags):
            tags.append("style:" + asset_style(e, props))
        dressing_class = next((t.split(":", 1)[1] for t in (tile_cur or {}).get("tags", []) if t.startswith("class:")),
                              None) if tile_cur and not tile_cur.get("tile") else None
        if (cur.get("class") or dressing_class) and not (tile_cur and tile_cur.get("tile")) and e["kind"] == "prop":
            msg = height_check(e["id"], cur.get("class") or dressing_class, e["stats"]["bounds"], props)
            if msg:
                height_bad.append(msg)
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
            "source": {"collection": CUSTOM_COLLECTION if e["source"].split("/")[0] in CUSTOM_PACKS else COLLECTION, "file": e["source"], "duplicates": e.get("duplicates", []),
                       "license": "CC0-1.0", **({"scale": e["scale"]} if e["scale"] != 1.0 else {}),
                       **({"bound_textures": e["bound_textures"]} if e["bound_textures"] else {}),
                       **({"derived_from": e["derived_from"], "derive": e["derive"]} if e.get("derived_from") else {})},
            "render": {
                "glb": glb_name,
                "bytes": len(glb),
                "triangles": st["triangles"],
                "vertices": st["vertices"],
                "draw_calls": st["draw_calls"],
                "textures": [tex_files[t] for t in tex_list] + extra_tex,
                "embedded_textures": len(doc.get("images", [])) - len(e["tex"]),
                "lods": lods,
            },
            "bounds": {"render": st["bounds"]},
        }
        if impostor:
            desc["impostor"] = impostor
        weapon = weapon_block(cur, e["id"])
        if weapon:
            import colliders
            import slots
            wdoc, wbin = gltfio.read_glb(raw_glb)
            wpts = colliders.world_points(wdoc, wbin)
            tip = max(wpts, key=lambda p: p[0] * p[0] + p[1] * p[1] + p[2] * p[2]) if wpts else (0, 0, 0)
            weapon["sheath"], rot = slots.sheath_pose(weapon, tip)
            if rot:
                weapon["sheath_rot"] = rot
            desc["weapon"] = weapon
        col = None
        # revision 37 (DUNGN/MOTOR): dungeon dressing is curated by the tile rules (class in their tags, no grid block),
        # and grid pieces with walk `none` (wall mounts, free scaffolds) are bodies too: both take the prop class rules
        tile_class = next((t.split(":", 1)[1] for t in (tile_cur or {}).get("tags", []) if t.startswith("class:")), None)
        walk_none = tile_extra.get("tile") and tile_extra["tile"].get("walk", {}).get("kind") == "none"
        if not cur and tile_class == "ceiling" and walk_none:
            # revision 58 (MOTOR soak: bodies chained jumps onto wall tops and walked over the ceiling): one `wall` box
            # over the slab's whole footprint, hole included (a broken ceiling's hole must not be a way up either)
            import colliders
            cdoc, cbin = gltfio.read_glb(raw_glb)
            slab = colliders.aabb_box(colliders.world_points(cdoc, cbin))
            col = ([{"role": "wall", **slab}], [slab], True)
            desc["colliders"], desc["pick"], desc["blocking"] = col
        elif not cur and tile_class and e["kind"] == "prop" and (not tile_extra.get("tile") or (walk_none and tile_class != "ceiling")):
            import colliders
            cdoc, cbin = gltfio.read_glb(raw_glb)
            col = colliders.prop_colliders({"class": tile_class, "mount": (tile_extra.get("mount") or {}).get("anchor")},
                                           colliders.world_points(cdoc, cbin),
                                           colliders.world_triangles(cdoc, cbin) if tile_class == "scaffold" else None)
            if not col:
                raise IndexError_(f"{e['id']}: dungeon class {tile_class!r} has no collider rule (colliders.py); "
                                  "§5.6: never absent on a curated asset")
            desc["colliders"], desc["pick"], desc["blocking"] = col
        elif cur and e["kind"] == "prop" and not tile_extra.get("tile"):
            import colliders
            cdoc, cbin = gltfio.read_glb(raw_glb)
            col = colliders.prop_colliders(cur, colliders.world_points(cdoc, cbin),
                                           colliders.world_triangles(cdoc, cbin) if cur.get("class") in ("gate", "building", "stall") else None)
            if col:
                desc["colliders"], desc["pick"], desc["blocking"] = col
            elif not (cur.get("class") == "building" and cur.get("building") == "bridge"):
                raise IndexError_(f"{e['id']}: curated class {cur.get('class')!r} has no collider rule (colliders.py); "
                                  "§5.6: never absent on a curated asset")
        elif tile_extra.get("tile") and tile_extra["tile"].get("walk", {}).get("kind") in ("flat", "blocked", "ramp"):
            # revision 35: dungeon grid pieces (walk kind none = dressing, ceilings: no colliders yet)
            import colliders
            cdoc, cbin = gltfio.read_glb(raw_glb)
            tris = colliders.world_triangles(cdoc, cbin)
            walk = tile_extra["tile"]["walk"]
            # a `door` box only where a moving part fills the opening (revision 38: `opening_part`); others are free
            boxes = colliders.structure_colliders(tris, 0.0, tile_extra["tile"].get("opening") if e.get("opening_part") else None,
                                                  walk.get("axis") if walk["kind"] == "ramp" else None,
                                                  solid=walk["kind"] == "blocked" and not tile_extra["tile"].get("opening"))
            if boxes and e.get("derive", {}).get("obb"):  # revision 55: oriented boxes, the raster kept as the fallback
                obbs = obb_colliders(e["derive"]["obb"], e["derive"].get("yaw", 0.0))
                bad = obb_check(obbs, tris, 2 * obbs[0]["half"][0])
                if bad:
                    raise IndexError_(f"{e['id']}: OBB check: " + "; ".join(bad[:3]))
                desc["colliders_aabb"] = boxes
                boxes = obbs
            if boxes and (e["id"] in SECRET_DOORS or e.get("derive", {}).get("split_x")):
                sx = e.get("derive", {}).get("split_x", {})
                boxes = colliders.secret_door(boxes, sx.get("half_m", 1.0), sx.get("y_m"))
            if boxes:
                col = (boxes, [colliders.aabb_box(colliders.world_points(cdoc, cbin))], True)
                desc["colliders"], desc["pick"], desc["blocking"] = col
                if tile_extra["tile"].get("opening") in ("door", "gate", "arch"):  # revision 41: openings stay passable
                    zs = [p[2] for t in tris for p in t]
                    opening_bad.extend(f"{e['id']}: {m}" for m in colliders.opening_check(boxes, (min(zs), max(zs)))[:3])
                if e.get("opening_part"):  # revision 51: ... and a piece with a moving part blocks when it is closed
                    gaps = colliders.closed_gaps(boxes)
                    if gaps:
                        opening_bad.append(f"{e['id']}: closed, nothing blocks x {gaps[0]}..{gaps[-1]} ({len(gaps)} samples)")
        desc.update(tile_extra)
        if e["kind"] in ("character", "animset"):
            desc["rig"] = {"name": rig, "joints": e["joints"], "rest_differs": rest_off}
        if e["kind"] == "character":
            desc["parts"] = [n["name"] for n in doc.get("nodes", []) if "mesh" in n]
            if regions_desc:
                desc["regions"] = regions_desc
            if char_parts:
                desc["part_slots"] = char_parts
                desc["sockets"] = char_sockets
        if e["kind"] == "animset":
            desc["clips"] = clip_metadata(e, e["clips"], clip_meta, source, entries)
        pub.put(desc_name, json_bytes(desc))
        assets[e["id"]] = {
            "rev": rev,
            "kind": e["kind"],
            "tags": tags,
            "descriptor": desc_name,
            "glb": glb_name,
            "textures": [tex_files[t] for t in tex_list] + extra_tex,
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
            impostor_layouts.setdefault(json.dumps({k: impostor[k] for k in IMPOSTOR_LAYOUT_KEYS}), []).append(e["id"])
        if "tile" in tile_extra:
            t = tile_extra["tile"]
            assets[e["id"]]["tile"] = {k: t[k] for k in ("slot", "covers", "opening") if k in t}
        if weapon:
            assets[e["id"]]["weapon"] = {"hand": weapon["hand"], "family": weapon["family"]}
        if col:
            assets[e["id"]]["blocking"] = col[2]
        if cur or tile_cur:
            curated.append((e["id"], e["pack"], 1 if (cur.get("weapon") and extra_tex) else len(doc.get("materials", [])),
                            [tex_files[t] for t in tex_list], cur.get("class")))
        if e["id"] in char_lods:
            char_textures |= set(e["tex"].values())

    if opening_bad:
        raise IndexError_(f"{len(opening_bad)} opening violation(s) (colliders.opening_check: only a `door` may stand in "
                          "a door/gate/arch opening, the walk steps at most 0.4 m): " + "; ".join(opening_bad[:12]))
    root_bad = check_root_on_ground(source, entries)
    if root_bad:
        raise IndexError_("feet socket (on root) leaves the ground: " + "; ".join(root_bad))
    if height_bad:
        raise IndexError_(f"{len(height_bad)} curated prop(s) outside their class's plausible height (curation/props.json "
                          "height_m_by_class; a world-scale slip? curation/scale.json): " + "; ".join(height_bad[:12]))
    if region_missing:
        raise IndexError_(f"regions: {len(region_missing)} label(s) contradict the metal rule in curation/regions.json "
                          "(fix the label or list it in `_keep_against_metal_rule`): " + "; ".join(region_missing[:12]))
    if slot_unmatched:
        print(f"part slots: {len(slot_unmatched)} unmatched node(s) published as `extra`: " + "; ".join(slot_unmatched))
    if region_pending:
        print(f"regions pending ({len(region_pending)} character(s), published without `regions`): "
              + "; ".join(region_pending))

    extra = kit_extra_textures(curated, char_textures)
    if extra:
        print(f"kit props on atlases outside the character arrays ({len(extra)}): "
              + "; ".join(f"{t}: {ids}" for t, ids in sorted(extra.items())))
    bad = check_batchable(curated)
    if bad:
        raise IndexError_(f"D21 batching invariant: {len(bad)} violation(s): " + " | ".join(bad[:10]))

    texture_arrays = build_texture_arrays(layer_users, revs, pub, imp_textures, assets, ktx)
    collapse_variants(variant_glbs, assets)
    impostor_arrays = build_impostor_arrays(assets, imp_textures)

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
    impostor_layout = catalogue_impostor_layout(impostor_layouts)
    body = {"format_revision": fmt_rev, "assets": dict(sorted(assets.items())), "textures": tex_table,
            **({"texture_arrays": texture_arrays} if texture_arrays else {}),
            **({"impostor_arrays": impostor_arrays} if impostor_arrays else {}),
            **({"impostor_layout": impostor_layout} if impostor_layout else {}), "sha256": dict(sorted(pub.sha.items()))}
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

    # HTTP/1.1 keep-alive: a 100-character load reuses connections instead of opening dozens. Every response carries
    # Content-Length (files, send_error), so persistent connections are safe. An idle connection is closed after
    # AssetServer.idle_timeout (120 s): long enough that a client reusing it races the close only negligibly (Node's
    # agent, behind Vite's proxy, drops idle sockets after ~5 s), short enough that idle threads are reclaimed.
    protocol_version = "HTTP/1.1"

    def __init__(self, *args, **kwargs):
        super().__init__(*args, directory=getattr(args[2], "root", OUT), **kwargs)

    def setup(self):
        self.timeout = getattr(self.server, "idle_timeout", None)  # StreamRequestHandler applies it to the socket
        super().setup()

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


class AssetServer(http.server.ThreadingHTTPServer):
    """One thread per connection. The listen backlog is what failed under load: socketserver's default of 5 made
    Windows reset (and refuse) the overflow of a burst of parallel GETs, which Vite's proxy reports as Bad Gateway."""
    request_queue_size = 1024  # the OS clamps it to its own maximum
    daemon_threads = True

    def __init__(self, addr, root=OUT, idle_timeout=120.0):
        self.root = root
        self.idle_timeout = idle_timeout
        super().__init__(addr, Handler)

    def handle_error(self, request, client_address):
        if isinstance(sys.exc_info()[1], ConnectionError):  # client went away mid-response: not a server fault
            return
        super().handle_error(request, client_address)


def serve(host, port):
    if not os.path.exists(os.path.join(OUT, "catalogue.json")):
        print(f"no catalogue in {OUT}: run 'python scripts/asset.py index' first", file=sys.stderr)
        return 2
    server = AssetServer((host, port))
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
    p.add_argument("--ktx", default=os.environ.get("KTX"),
                   help="ktx 4.4 executable, for the character texture-array layers (default: env KTX); cached encodes need none")
    p = sub.add_parser("bump", help="raise revisions (a texture cascades to the GLBs using it)")
    p.add_argument("ids", nargs="+")
    p = sub.add_parser("impostors", help="build the pending impostors (headless Blender + ktx), for 'index'")
    p.add_argument("--blender", default=os.environ.get("BLENDER"))
    p.add_argument("--ktx", default=os.environ.get("KTX"))
    p = sub.add_parser("fetch-decoders", help="download the pinned Babylon decoders (decoders.lock.json)")
    p.add_argument("--force", action="store_true")
    p = sub.add_parser("release", help="zip one catalogue version and its files + write assets.lock.json (A5)")
    p.add_argument("--version", type=int, default=None, help="catalogue version (default: the current pointer)")
    p.add_argument("--url", default=None, help="where the zip is uploaded (set after the upload)")
    p = sub.add_parser("fetch", help="download + verify + unpack the release in assets.lock.json into build/assets/")
    p.add_argument("--zip", default=None, help="a local copy of the release zip instead of the lock's url")
    p = sub.add_parser("serve", help="serve build/assets/ (and the decoders under /_decoders/)")
    p.add_argument("--host", default="127.0.0.1")
    p.add_argument("--port", type=int, default=DEFAULT_PORT)
    args = ap.parse_args(argv)
    if args.cmd == "index":
        if not args.source or not os.path.isdir(args.source):
            print("KayKit root not found: pass --source or set KAYKIT_ROOT", file=sys.stderr)
            return 2
        try:
            return index(args.source, args.gltfpack, args.ktx)
        except (IndexError_, gltfio.GltfError) as ex:
            print(f"index failed: {ex}", file=sys.stderr)
            return 1
    if args.cmd == "release":
        import release
        lock = release.make_release(OUT, os.path.join(ROOT, "build", "release"), os.path.join(ROOT, "assets.lock.json"),
                                    args.version, args.url)
        print(f"{lock['zip']}: {lock['files']} files, {lock['bytes'] / 1e6:.1f} MB, sha256 {lock['sha256'][:12]}… "
              f"(catalogue {lock['catalogue_version']}); assets.lock.json written")
        return 0
    if args.cmd == "fetch":
        import release
        w, k = release.fetch(OUT, os.path.join(ROOT, "assets.lock.json"), args.zip)
        print(f"fetched: {w} file(s) written, {k} already present")
        return 0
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
