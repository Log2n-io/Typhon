"""Character LODs (doc/design/ASSET/08-characters.md §1, AVATR requirements a-e).

lod0 = the parts as authored (hero path, part swaps); lod1 / lod2 = the parts simplified one by one (each against its own
size), then merged into ONE skinned mesh with ONE material (D21 batching). Steps, all on plain glTF (no quantization of
positions: `-vpf` keeps the inverse bind matrices bit-identical, measured on the Knight):

1. `rigidize`: a mesh node without a skin (hat, cape, wing parented under a joint) becomes skinned: weight 1 on its
   nearest joint ancestor J, positions baked as IBM_J^-1 x L x v (L = the node's transform relative to J), so it follows
   J exactly as before. Every primitive then has the same layout (requirement b).
2. `merge_materials`: every primitive moves to the one textured material; what the others carried goes per vertex in
   `FLAGS` (R emissive, G metallic, A opacity) and an untextured material's colour is painted into a reserved 16 px cell
   of the atlas (bottom-right corner, outside every UV footprint), its UVs pointed at the cell centre.
3. gltfpack per level: pass 1 `-kn` + simplification (parts kept apart), pass 2 without `-kn` (parts merged).
4. `merge_lods`: one skeleton, three sibling LOD groups; every level's skin is checked joint by joint against lod0's
   inverse bind matrices (requirement d).
"""

import json
import math
import os
import struct
import subprocess
import tempfile
import zlib

import gltfio

FLAGS_ATTR = "_FLAGS"  # application-specific attribute (glTF 2.0 §3.7.2.1): COLOR_0 would tint standard viewers
CELL = 16
# lod2 is seam-preserving too (revision 23): -sp let simplification cross UV seams and drag UVs into the next palette
# swatch (white blotches on skeleton_rogue's hood); a level that stalls still falls back to -sp (STALL).
LEVELS = (("lod1", ["-si", "0.25", "-se", "0.05"]), ("lod2", ["-si", "0.07", "-se", "0.15"]))
# The face is the most-read feature (Loïc 2026-11-06): the head group (slots head + face: eyes, jaw, glasses, masks) is
# simplified apart, with the first budget of its ladder whose face features keep FEATURE_KEEP of their lod0 area; the
# last step of each ladder leaves the head unsimplified, so a level always passes.
HEAD_LADDER = {
    "lod1": (["-si", "0.5", "-se", "0.01"], ["-si", "0.75", "-se", "0.005"], []),
    "lod2": (["-si", "0.25", "-se", "0.03"], ["-si", "0.5", "-se", "0.01"], ["-si", "0.75", "-se", "0.005"], []),
}
FEATURE_KEEP = 0.8  # each face-feature cell keeps >= 80 % of its lod0 front-projected area
FEATURE_MIN_SHARE = 0.005  # cells under 0.5 % of the head's front area are noise, not features
FEATURE_CELL = (16, 8)  # UV quantisation of a feature cell: 64 x 128 px on a 1024² atlas (finer than any swatch grid)


class CharLodError(Exception):
    pass


# ---------------------------------------------------------------- matrices (row-major 4x4, column vectors)

def _inverse(m):
    """General 4x4 inverse (Gauss-Jordan)."""
    a = [row[:] + [1.0 if r == c else 0.0 for c in range(4)] for r, row in enumerate(m)]
    for col in range(4):
        piv = max(range(col, 4), key=lambda r: abs(a[r][col]))
        if abs(a[piv][col]) < 1e-12:
            raise CharLodError("singular matrix")
        a[col], a[piv] = a[piv], a[col]
        p = a[col][col]
        a[col] = [x / p for x in a[col]]
        for r in range(4):
            if r != col and a[r][col]:
                f = a[r][col]
                a[r] = [x - f * y for x, y in zip(a[r], a[col])]
    return [row[4:] for row in a]


def _from_gltf(cm):
    """glTF column-major 16 floats -> row-major 4x4."""
    return [[cm[c * 4 + r] for c in range(4)] for r in range(4)]


def _apply(m, v, w=1.0):
    return [m[r][0] * v[0] + m[r][1] * v[1] + m[r][2] * v[2] + m[r][3] * w for r in range(3)]


# ---------------------------------------------------------------- buffers

def append_accessor(doc, binary, values, component, kind, normalized=False):
    """Appends `values` (list of tuples, or of numbers for SCALAR) as a new accessor + bufferView; returns its index."""
    fmt = {5126: "f", 5121: "B", 5123: "H", 5125: "I"}[component]
    n = gltfio._TYPE_COUNT[kind]
    flat = [x for v in values for x in (v if isinstance(v, (list, tuple)) else (v,))]
    binary += b"\0" * (-len(binary) % 4)
    offset = len(binary)
    binary += struct.pack(f"<{len(flat)}{fmt}", *flat)
    doc.setdefault("bufferViews", []).append({"buffer": 0, "byteOffset": offset, "byteLength": len(binary) - offset})
    acc = {"bufferView": len(doc["bufferViews"]) - 1, "componentType": component, "count": len(values), "type": kind}
    if normalized:
        acc["normalized"] = True
    if kind == "VEC3" and component == 5126:
        acc["min"] = [min(v[k] for v in values) for k in range(3)]
        acc["max"] = [max(v[k] for v in values) for k in range(3)]
    doc.setdefault("accessors", []).append(acc)
    if doc.get("buffers"):
        doc["buffers"][0]["byteLength"] = len(binary)
    return len(doc["accessors"]) - 1


def _ibms(doc, binary, skin):
    return [_from_gltf(m) for m in gltfio.read_accessor(doc, binary, skin["inverseBindMatrices"])]


# ---------------------------------------------------------------- 1. rigid parts become skinned

def rigidize(doc, binary):
    """Skins every unskinned mesh node to its nearest joint ancestor (weight 1). Returns the converted node names."""
    if len(doc.get("skins", [])) != 1:
        raise CharLodError(f"expected one skin, found {len(doc.get('skins', []))}")
    skin = doc["skins"][0]
    joints = skin["joints"]
    ibm = _ibms(doc, binary, skin)
    parent = {c: p for p, n in enumerate(doc["nodes"]) for c in n.get("children", [])}
    done = []
    for k, node in enumerate(doc["nodes"]):
        if "mesh" not in node or "skin" in node:
            continue
        local, j = gltfio.node_matrix(node), parent.get(k)
        while j is not None and j not in joints:
            local = gltfio._mul(gltfio.node_matrix(doc["nodes"][j]), local)
            j = parent.get(j)
        if j is None:
            raise CharLodError(f"mesh node {node.get('name')!r} has no joint ancestor")
        bake = gltfio._mul(_inverse(ibm[joints.index(j)]), local)
        normal_m = _inverse(bake)  # normals: inverse transpose
        normal_m = [[normal_m[c][r] for c in range(4)] for r in range(4)]
        mesh = json.loads(json.dumps(doc["meshes"][node["mesh"]]))
        for p in mesh["primitives"]:
            at = p["attributes"]
            pos = [_apply(bake, v) for v in gltfio.read_accessor(doc, binary, at["POSITION"])]
            at["POSITION"] = append_accessor(doc, binary, pos, 5126, "VEC3")
            if "NORMAL" in at:
                nrm = []
                for v in gltfio.read_accessor(doc, binary, at["NORMAL"]):
                    x, y, z = _apply(normal_m, v, 0.0)
                    ln = math.sqrt(x * x + y * y + z * z) or 1.0
                    nrm.append((x / ln, y / ln, z / ln))
                at["NORMAL"] = append_accessor(doc, binary, nrm, 5126, "VEC3")
            n = len(pos)
            at["JOINTS_0"] = append_accessor(doc, binary, [(joints.index(j), 0, 0, 0)] * n, 5121, "VEC4")
            at["WEIGHTS_0"] = append_accessor(doc, binary, [(1.0, 0.0, 0.0, 0.0)] * n, 5126, "VEC4")
        doc["meshes"].append(mesh)
        node["mesh"] = len(doc["meshes"]) - 1
        node["skin"] = 0
        done.append(node.get("name"))
    # A skinned mesh node's own transform and place in the hierarchy are ignored by readers (glTF 2.0 §3.7.3.3: only
    # the joints place it), but gltfpack merges mesh nodes only under one parent with no transform (paladin's authored
    # cape hangs elsewhere, with a translation). Clearing both changes no reader's result.
    skinned = [k for k, n in enumerate(doc["nodes"]) if "mesh" in n and "skin" in n]
    scene = doc["scenes"][doc.get("scene", 0)]
    for k in skinned:
        for t in ("translation", "rotation", "scale", "matrix"):
            doc["nodes"][k].pop(t, None)
    for n in doc["nodes"]:
        if "children" in n:
            n["children"] = [c for c in n["children"] if c not in skinned]
            if not n["children"]:
                del n["children"]
    scene["nodes"] = [r for r in scene["nodes"] if r not in skinned] + skinned
    return done


# ---------------------------------------------------------------- 2. one material, FLAGS per vertex

def _srgb(c):
    c = min(max(c, 0.0), 1.0)
    return round(255 * (12.92 * c if c <= 0.0031308 else 1.055 * c ** (1 / 2.4) - 0.055))


def _png_rows(data):
    import measure_textures
    with tempfile.NamedTemporaryFile(suffix=".png", delete=False) as f:
        f.write(data)
    try:
        return measure_textures.read_png(f.name)
    finally:
        os.unlink(f.name)


def _png_write(w, h, n, rows):
    raw = b"".join(b"\0" + bytes(r) for r in rows)
    ct = {3: 2, 4: 6}[n]

    def chunk(t, body):
        return struct.pack(">I", len(body)) + t + body + struct.pack(">I", zlib.crc32(t + body) & 0xFFFFFFFF)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, ct, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b""))


def uv_footprint_cells(doc, binary, material, size, cell=8):
    """Grid cells (cell px) of a size x size atlas touched by the triangles of the material's primitives (bounding boxes)."""
    used = set()
    for mesh in doc["meshes"]:
        for p in mesh["primitives"]:
            if p.get("material", 0) != material or "TEXCOORD_0" not in p["attributes"]:
                continue
            uv = gltfio.read_accessor(doc, binary, p["attributes"]["TEXCOORD_0"])
            idx = ([i[0] for i in gltfio.read_accessor(doc, binary, p["indices"])] if "indices" in p
                   else list(range(len(uv))))
            for t in range(0, len(idx) - 2, 3):
                us = [uv[i][0] * size for i in idx[t:t + 3]]
                vs = [uv[i][1] * size for i in idx[t:t + 3]]
                for gy in range(int(min(vs)) // cell, int(max(vs)) // cell + 1):
                    for gx in range(int(min(us)) // cell, int(max(us)) // cell + 1):
                        used.add((gx, gy))
    return used


def author_glow_metallic(doc):
    """Writes metallicFactor 0 on emissive materials that leave it unset (glTF's default 1 made the skeletons' Glow
    metallic), so lod0 renders what `_FLAGS` G says for the merged levels: the hero and the crowd look the same at the
    switch (mmo-main 2026-11-06). Returns the names changed."""
    changed = []
    for m in doc.get("materials", []):
        pbr = m.setdefault("pbrMetallicRoughness", {})
        if "metallicFactor" not in pbr and any(x > 0 for x in m.get("emissiveFactor", [0, 0, 0])):
            pbr["metallicFactor"] = 0.0
            changed.append(m.get("name"))
    return changed


def material_flags(m):
    """(R emissive, G metallic, B layer, A opacity) as u8 for one source material. G is the AUTHORED metallic factor;
    unset on an emissive part it is 0, not glTF's default 1 (the skeletons' Glow; mmo-main 2026-11-06). Unset on a
    non-emissive part the default stands (paladin_metallic: the only metallic character, metallic by that default)."""
    pbr = m.get("pbrMetallicRoughness", {})
    emissive = any(x > 0 for x in m.get("emissiveFactor", [0, 0, 0]))
    metallic = pbr.get("metallicFactor", 0.0 if emissive else 1.0)
    a = pbr.get("baseColorFactor", [1, 1, 1, 1])[3]
    alpha = round(255 * a) if m.get("alphaMode") == "BLEND" or a < 1 else 255
    return (255 if emissive else 0, round(255 * metallic), 0, alpha)


def free_cell(used, w, h, taken):
    """The first CELL-px square no UV samples (uv_footprint_cells, 8 px grid) and not yet taken, scanning the bottom
    row right to left, then the rows above: the bottom-right corner for every character (their published atlases), the
    next free one when a prop's UVs reach the corner (ballistic shield)."""
    for y0 in range(h - CELL, -1, -CELL):
        for x0 in range(w - CELL, -1, -CELL):
            if (x0, y0) in taken:
                continue
            if not any((gx, gy) in used for gx in range(x0 // 8, (x0 + CELL) // 8) for gy in range(y0 // 8, (y0 + CELL) // 8)):
                return x0, y0
    raise CharLodError("no free reserved cell in the texture")


def merge_materials(doc, binary, image_bytes, extra_used=None):
    """Moves every primitive to the single textured material. Returns (new image bytes or None, report).
    image_bytes: {image index: PNG bytes} of the document's images (embedded or loaded)."""
    mats = doc.get("materials", [])
    textured = [i for i, m in enumerate(mats) if "baseColorTexture" in m.get("pbrMetallicRoughness", {})]
    images = {doc["textures"][mats[i]["pbrMetallicRoughness"]["baseColorTexture"]["index"]]["source"] for i in textured}
    if len(images) != 1:
        raise CharLodError(f"{len(images)} distinct textures: atlas packing needed (08-characters.md §1.1)")
    main = textured[0]
    img = images.pop()
    w, h, n, rows = _png_rows(image_bytes[img])
    used = uv_footprint_cells(doc, binary, main, w) | set(extra_used or ())  # + other users of the same texture
    cells, painted = {}, False
    report = {"cells": [], "flags": {}, "cells_px": []}
    for mi, m in enumerate(mats):
        pbr = m.get("pbrMetallicRoughness", {})
        report["flags"][m.get("name")] = material_flags(m)
        if mi in textured:
            continue
        rgb = tuple(_srgb(c) for c in pbr.get("baseColorFactor", [1, 1, 1, 1])[:3])
        x0, y0 = free_cell(used, w, h, {(c[0], c[1]) for c in report["cells_px"]})
        report["cells_px"].append((x0, y0))
        for yy in range(y0, y0 + CELL):
            for xx in range(x0, x0 + CELL):
                rows[yy][xx * n: xx * n + 3] = bytes(rgb)
                if n == 4:
                    rows[yy][xx * n + 3] = 255
        cells[mi] = ((x0 + CELL / 2) / w, (y0 + CELL / 2) / h)
        report["cells"].append({"material": m.get("name"), "rect": [x0, y0, CELL, CELL], "rgb": rgb})
        painted = True
    for mesh in doc["meshes"]:
        for p in mesh["primitives"]:
            mi = p.get("material", main)
            at = p["attributes"]
            count = doc["accessors"][at["POSITION"]]["count"]
            at[FLAGS_ATTR] = append_accessor(doc, binary, [report["flags"][mats[mi].get("name")]] * count, 5121, "VEC4",
                                             normalized=True)
            if mi in cells:
                at["TEXCOORD_0"] = append_accessor(doc, binary, [cells[mi]] * count, 5126, "VEC2")
            p["material"] = main
    keep = mats[main]
    doc["materials"] = [keep]
    for mesh in doc["meshes"]:
        for p in mesh["primitives"]:
            p["material"] = 0
    return (_png_write(w, h, n, rows) if painted else None), report


# ---------------------------------------------------------------- 3-4. levels and the skin-aware merge

STALL = 0.6  # a simplified level keeping more than this fraction of lod0's triangles is retried permissive


def _drawn_triangles(doc):
    """Triangles drawn by the document's mesh nodes (unreferenced meshes, left behind by rigidize, do not count)."""
    return sum(gltfio._primitive_triangles(doc, p) for n in doc["nodes"] if "mesh" in n
               for p in doc["meshes"][n["mesh"]]["primitives"])


def carry_flags(doc, through_gltfpack):
    """gltfpack drops application attributes (`_FLAGS`, measured) but keeps COLOR_0, re-quantized to 8 bits: exact for
    u8 flags. So around every gltfpack pass the flags travel as COLOR_0 (through_gltfpack=True) and come back as
    `_FLAGS` after (False). The source characters carry no COLOR_0, checked here, so the rename is unambiguous."""
    src, dst = (FLAGS_ATTR, "COLOR_0") if through_gltfpack else ("COLOR_0", FLAGS_ATTR)
    for mesh in doc.get("meshes", []):
        for p in mesh["primitives"]:
            at = p["attributes"]
            if dst in at:
                raise CharLodError(f"{dst} already present: cannot carry the flags as {dst}")
            if src in at:
                at[dst] = at.pop(src)


def _gltfpack(gltfpack, src, dst, *opts):
    r = subprocess.run([gltfpack, "-i", src, "-o", dst, *opts], capture_output=True, text=True)
    if r.returncode:
        raise CharLodError(f"gltfpack {' '.join(opts)}: {r.stderr[-300:]}")


def merge_lods(levels, binaries, names):
    """One skeleton (lod0's nodes), each level's mesh nodes under its own group node `lodN`. Level k > 0 brings only its
    skinned mesh nodes; its skin's joints are remapped by name onto lod0's joint nodes and its inverse bind matrices must
    equal lod0's for every joint name (AVATR d). Returns (doc, binary)."""
    out = json.loads(json.dumps(levels[0]))
    binary = bytearray(binaries[0])
    base_ibm = dict(zip([out["nodes"][j]["name"] for j in out["skins"][0]["joints"]],
                        gltfio.read_accessor(out, binaries[0], out["skins"][0]["inverseBindMatrices"])))
    by_name = {n.get("name"): i for i, n in enumerate(out["nodes"])}
    scene = out["scenes"][out.get("scene", 0)]
    # lod0: every mesh node (all skinned after rigidize) moves under group lod0
    mesh_nodes0 = [i for i, n in enumerate(out["nodes"]) if "mesh" in n]
    for n in out["nodes"]:
        if "children" in n:
            n["children"] = [c for c in n["children"] if c not in mesh_nodes0]
    scene["nodes"] = [r for r in scene["nodes"] if r not in mesh_nodes0]
    out["nodes"].append({"name": names[0], "children": mesh_nodes0})
    scene["nodes"].append(len(out["nodes"]) - 1)
    seen = {}
    for doc, data, name in zip(levels[1:], binaries[1:], names[1:]):
        skin = doc["skins"][0]
        jn = [doc["nodes"][j]["name"] for j in skin["joints"]]
        for jname, m in zip(jn, gltfio.read_accessor(doc, data, skin["inverseBindMatrices"])):
            if jname not in base_ibm or any(abs(a - b) > 1e-6 for a, b in zip(m, base_ibm[jname])):
                raise CharLodError(f"{name}: inverse bind matrix of joint {jname!r} differs from lod0")
        acc_base, view_base = len(out["accessors"]), len(out["bufferViews"])
        binary += b"\0" * (-len(binary) % 16)
        off = len(binary)
        binary += data
        out["bufferViews"] += [{**v, "buffer": 0, "byteOffset": v.get("byteOffset", 0) + off} for v in doc["bufferViews"]]
        out["accessors"] += [{**a, **({"bufferView": a["bufferView"] + view_base} if "bufferView" in a else {})}
                             for a in doc["accessors"]]
        out["skins"].append({"joints": [by_name[j] for j in jn], "inverseBindMatrices":
                             skin["inverseBindMatrices"] + acc_base})
        material = _append_material(out, doc, view_base, seen)
        group = []
        for n in doc["nodes"]:
            if "mesh" not in n:
                continue
            mesh = json.loads(json.dumps(doc["meshes"][n["mesh"]]))
            for p in mesh["primitives"]:
                p["attributes"] = {k: v + acc_base for k, v in p["attributes"].items()}
                if "indices" in p:
                    p["indices"] += acc_base
                p["material"] = material
            out["meshes"].append(mesh)
            out["nodes"].append({"name": f"{name}_{n.get('name', 'mesh')}", "mesh": len(out["meshes"]) - 1,
                                 "skin": len(out["skins"]) - 1})
            group.append(len(out["nodes"]) - 1)
        out["nodes"].append({"name": name, "children": group})
        scene["nodes"].append(len(out["nodes"]) - 1)
    out["buffers"] = [{"byteLength": len(binary)}]
    return out, bytes(binary)


def _append_material(out, doc, view_base, seen):
    """Appends a merged level's single material (with its texture, image, sampler) to `out`, once per identical
    material: lod1 and lod2 share it. Returns its index in `out`."""
    m = json.loads(json.dumps(doc["materials"][0]))
    slot = m.get("pbrMetallicRoughness", {}).get("baseColorTexture")
    if slot is not None:
        t = json.loads(json.dumps(doc["textures"][slot["index"]]))
        im = json.loads(json.dumps(doc["images"][t["source"]]))
        if "bufferView" in im:
            im["bufferView"] += view_base
        key_im = json.dumps(im if "uri" in im else {"uri": "embedded", "n": doc["bufferViews"][im["bufferView"] - view_base]
                                                    ["byteLength"], "name": im.get("name")}, sort_keys=True)
        if key_im not in seen:
            out.setdefault("images", []).append(im)
            seen[key_im] = len(out["images"]) - 1
        t["source"] = seen[key_im]
        if "sampler" in t:
            out.setdefault("samplers", []).append(doc["samplers"][t["sampler"]])
            t["sampler"] = len(out["samplers"]) - 1
        out.setdefault("textures", []).append(t)
        slot["index"] = len(out["textures"]) - 1
        m["pbrMetallicRoughness"]["baseColorTexture"] = slot
    key = "material:" + json.dumps({**m, "pbrMetallicRoughness": {**m.get("pbrMetallicRoughness", {}),
                                                                   "baseColorTexture": None}}, sort_keys=True)
    if key not in seen:
        m["name"] = (m.get("name") or "merged") + "_merged"
        out.setdefault("materials", []).append(m)
        seen[key] = len(out["materials"]) - 1
    return seen[key]


MATERIAL_KEYS = ("metallicFactor", "roughnessFactor", "baseColorFactor")
ANGLE_BINS = (1, 5, 15, 30, 60, 180)
NORMALS_WITHIN_5_DEG = 0.99  # share of merged-level vertices whose normal must match lod0's (AVATR's brightness report)


def _level_meshes(doc, group):
    node = next(i for i, n in enumerate(doc["nodes"]) if n.get("name") == group)
    out, stack = [], [node]
    while stack:
        n = doc["nodes"][stack.pop()]
        if "mesh" in n:
            out.append(doc["meshes"][n["mesh"]])
        stack.extend(n.get("children", []))
    return out


def _same(a, b, tol=1e-6):
    """Equal up to gltfpack's float printing (9 significant digits)."""
    if isinstance(a, (int, float)) and isinstance(b, (int, float)) and not isinstance(a, bool):
        return abs(a - b) <= tol * max(1.0, abs(a), abs(b))
    if isinstance(a, list) and isinstance(b, list):
        return len(a) == len(b) and all(_same(x, y, tol) for x, y in zip(a, b))
    if isinstance(a, dict) and isinstance(b, dict):
        return a.keys() == b.keys() and all(_same(a[k], b[k], tol) for k in a)
    return a == b


def validate_levels(doc, binary):
    """Merged levels must render like lod0 under the same light (AVATR, 2026-11-06): only simplification may differ.
    - Material: the merged material's PBR factors, alphaMode, doubleSided and emissive equal the TEXTURED source
      material's (untextured ones travel as painted cells + _FLAGS, by design).
    - Normals: each merged-level vertex is matched to lod0 by position (and UV where it has the same one) and the angle
      to the closest lod0 normal there is histogrammed; >= 99 % within 5 deg (meshopt keeps vertices, it does not
      move them, so anything else is a bug). Raises CharLodError; returns the report."""
    pbr = lambda m: m.get("pbrMetallicRoughness", {})  # noqa: E731
    lod0 = _level_meshes(doc, "lod0")
    mats = doc["materials"]
    src = [mats[p["material"]] for m in lod0 for p in m["primitives"] if "material" in p
           and "baseColorTexture" in pbr(mats[p["material"]])]
    ref = {}
    for m in lod0:
        for p in m["primitives"]:
            at = p["attributes"]
            pos = gltfio.read_accessor(doc, binary, at["POSITION"])
            nrm = gltfio.read_accessor(doc, binary, at["NORMAL"])
            uv = gltfio.read_accessor(doc, binary, at["TEXCOORD_0"]) if "TEXCOORD_0" in at else [None] * len(pos)
            for x, n, t in zip(pos, nrm, uv):
                ref.setdefault(tuple(round(c, 4) for c in x), []).append((n, t))
    report = {}
    for name, _ in LEVELS:
        diffs, hist, missing = [], [0] * len(ANGLE_BINS), 0
        for m in _level_meshes(doc, name):
            for p in m["primitives"]:
                mm = mats[p["material"]]
                for s0 in src[:1]:
                    for k in MATERIAL_KEYS:
                        if not _same(pbr(mm).get(k), pbr(s0).get(k)):
                            diffs.append(f"{k}: {pbr(mm).get(k)} vs lod0 {pbr(s0).get(k)}")
                    for k in ("alphaMode", "doubleSided", "emissiveFactor", "extensions"):
                        if not _same(mm.get(k), s0.get(k)):
                            diffs.append(f"{k}: {mm.get(k)} vs lod0 {s0.get(k)}")
                at = p["attributes"]
                pos = gltfio.read_accessor(doc, binary, at["POSITION"])
                nrm = gltfio.read_accessor(doc, binary, at["NORMAL"])
                uv = gltfio.read_accessor(doc, binary, at["TEXCOORD_0"])
                for x, n, t in zip(pos, nrm, uv):
                    cands = ref.get(tuple(round(c, 4) for c in x))
                    if not cands:
                        missing += 1
                        continue
                    same_uv = [c for c, ct in cands if ct is not None and all(abs(a - b) < 1e-4 for a, b in zip(ct, t))]
                    best = max(sum(a * b for a, b in zip(c, n)) / (math.sqrt(sum(a * a for a in c) * sum(b * b for b in n)) or 1)
                               for c in (same_uv or [c for c, _ in cands]))
                    angle = math.degrees(math.acos(max(-1.0, min(1.0, best))))
                    hist[next(i for i, e in enumerate(ANGLE_BINS) if angle <= e)] += 1
        total = sum(hist)
        within5 = (hist[0] + hist[1]) / total if total else 1.0
        report[name] = {"material_diff": diffs, "normal_angle_hist_le_deg": dict(zip(map(str, ANGLE_BINS), hist)),
                        "within_5_deg": round(within5, 4), "unmatched_vertices": missing}
        if diffs:
            raise CharLodError(f"{name}: merged material differs from lod0: {diffs}")
        if within5 < NORMALS_WITHIN_5_DEG or missing:
            raise CharLodError(f"{name}: normals drift from lod0 ({within5:.1%} within 5 deg, {missing} unmatched)")
    return report


def _subset(doc, keep):
    """A copy of `doc` whose mesh nodes are only those named in `keep` (others lose mesh and skin)."""
    out = json.loads(json.dumps(doc))
    for n in out["nodes"]:
        if "mesh" in n and n.get("name") not in keep:
            n.pop("mesh")
            n.pop("skin", None)
    return out


def append_head(body, body_bin, head, head_bin):
    """`body` + the mesh nodes of `head` (both pass-1 outputs of the same character): buffers appended, joints of the
    head's primitives remapped by name onto the body's skin, material 0. Returns (doc, binary), ready for the merge
    pass (one skin, one material: gltfpack merges them into one primitive)."""
    out = json.loads(json.dumps(body))
    binary = bytearray(body_bin)
    binary += b"\0" * (-len(binary) % 16)
    off = len(binary)
    binary += head_bin
    view_base, acc_base = len(out["bufferViews"]), len(out["accessors"])
    out["bufferViews"] += [{**v, "buffer": 0, "byteOffset": v.get("byteOffset", 0) + off} for v in head["bufferViews"]]
    out["accessors"] += [{**a, **({"bufferView": a["bufferView"] + view_base} if "bufferView" in a else {})}
                         for a in head["accessors"]]
    body_joints = [out["nodes"][j]["name"] for j in out["skins"][0]["joints"]]
    head_joints = [head["nodes"][j]["name"] for j in head["skins"][0]["joints"]]
    try:
        remap = [body_joints.index(n) for n in head_joints]
    except ValueError as x:
        raise CharLodError(f"head joint missing from the body skin: {x}") from x
    scene = out["scenes"][out.get("scene", 0)]
    for n in head["nodes"]:
        if "mesh" not in n:
            continue
        mesh = json.loads(json.dumps(head["meshes"][n["mesh"]]))
        for p in mesh["primitives"]:
            p["attributes"] = {k: v + acc_base for k, v in p["attributes"].items()}
            if "indices" in p:
                p["indices"] += acc_base
            p["material"] = 0
            if "JOINTS_0" in p["attributes"]:
                joints = gltfio.read_accessor(out, binary, p["attributes"]["JOINTS_0"])
                p["attributes"]["JOINTS_0"] = append_accessor(out, binary, [tuple(remap[j] for j in q) for q in joints],
                                                              5123 if len(body_joints) > 255 else 5121, "VEC4")
        out["meshes"].append(mesh)
        out["nodes"].append({"name": n["name"], "mesh": len(out["meshes"]) - 1, "skin": 0})
        scene["nodes"].append(len(out["nodes"]) - 1)
    out["buffers"] = [{"byteLength": len(binary)}]
    return out, bytes(binary)


def _front_area_by_cell(doc, binary, node_filter, bbox):
    """{feature cell: front-projected area (+Z, the character faces +Z)} of the triangles of the selected mesh nodes whose
    centroid lies inside bbox ((min xyz), (max xyz)); cell = the triangle's UV centroid quantised by FEATURE_CELL."""
    cu, cv = FEATURE_CELL
    out = {}
    for n in doc["nodes"]:
        if "mesh" not in n or not node_filter(n):
            continue
        for p in doc["meshes"][n["mesh"]]["primitives"]:
            at = p["attributes"]
            if "TEXCOORD_0" not in at:
                continue
            pos = gltfio.read_accessor(doc, binary, at["POSITION"])
            uv = gltfio.read_accessor(doc, binary, at["TEXCOORD_0"])
            idx = [i[0] for i in gltfio.read_accessor(doc, binary, p["indices"])] if "indices" in p else list(range(len(pos)))
            for t in range(0, len(idx) - 2, 3):
                a, b, c = (pos[i] for i in idx[t:t + 3])
                cx, cy, cz = ((a[k] + b[k] + c[k]) / 3 for k in range(3))
                if not all(bbox[0][k] <= v <= bbox[1][k] for k, v in enumerate((cx, cy, cz))):
                    continue
                nz = (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0])  # 2 x projected area, signed
                if nz <= 0:
                    continue
                u = sum(uv[i][0] for i in idx[t:t + 3]) / 3
                v = sum(uv[i][1] for i in idx[t:t + 3]) / 3
                key = (min(cu - 1, max(0, int(u * cu))), min(cv - 1, max(0, int(v * cv))))
                out[key] = out.get(key, 0.0) + nz / 2
    return out


def face_features(doc, binary, head_nodes):
    """(bbox, {cell: lod0 front area}) of the head group: the cells its front-facing triangles sample, above
    FEATURE_MIN_SHARE of the head's front area. bbox = the head group's bounds, grown 2 %."""
    pts = [q for n in doc["nodes"] if "mesh" in n and n.get("name") in head_nodes
           for p in doc["meshes"][n["mesh"]]["primitives"] for q in gltfio.read_accessor(doc, binary, p["attributes"]["POSITION"])]
    lo = [min(q[k] for q in pts) for k in range(3)]
    hi = [max(q[k] for q in pts) for k in range(3)]
    pad = [0.02 * (hi[k] - lo[k]) for k in range(3)]
    bbox = ([lo[k] - pad[k] for k in range(3)], [hi[k] + pad[k] for k in range(3)])
    areas = _front_area_by_cell(doc, binary, lambda n: n.get("name") in head_nodes, bbox)
    total = sum(areas.values())
    return bbox, {k: a for k, a in areas.items() if a >= FEATURE_MIN_SHARE * total}


def feature_keep(doc, binary, bbox, features):
    """{cell: kept fraction} of the lod0 face features in a merged level (all its mesh nodes, inside the head bbox)."""
    areas = _front_area_by_cell(doc, binary, lambda n: True, bbox)
    return {k: round(areas.get(k, 0.0) / a, 3) for k, a in features.items()}


def build_char_lods(glb, gltfpack, image_files=None, head_nodes=()):
    """The character GLB with lod0 (parts), lod1, lod2 (merged) and render.lods; plus the painted atlas (or None) and
    a report. glb: plain (uncompressed) GLB bytes, its images embedded or as URIs present in `image_files` {uri: bytes}."""
    doc, binary = gltfio.read_glb(glb)
    binary = bytearray(binary)
    rigid = rigidize(doc, binary)
    unset_glow = author_glow_metallic(doc)
    imgs = {}
    for i, im in enumerate(doc.get("images", [])):
        if "bufferView" in im:
            v = doc["bufferViews"][im["bufferView"]]
            imgs[i] = bytes(binary[v.get("byteOffset", 0): v.get("byteOffset", 0) + v["byteLength"]])
        else:
            imgs[i] = (image_files or {})[im["uri"]]
    lod0_doc = json.loads(json.dumps(doc))
    lod0_bin = bytes(binary)
    merged_doc = json.loads(json.dumps(doc))
    merged_bin = bytearray(binary)
    atlas, report = merge_materials(merged_doc, merged_bin, imgs)
    report["rigidized"] = rigid
    report["glow_metallic_set_0"] = unset_glow
    with tempfile.TemporaryDirectory() as tmp:
        if atlas is not None:  # the merged levels sample the painted atlas
            for im in merged_doc["images"]:
                im.pop("bufferView", None)
                im["uri"] = "atlas.png"
            with open(os.path.join(tmp, "atlas.png"), "wb") as f:
                f.write(atlas)
        else:
            for i, im in enumerate(merged_doc.get("images", [])):
                if "uri" in im:
                    with open(os.path.join(tmp, im["uri"]), "wb") as f:
                        f.write(imgs[i])
        src = os.path.join(tmp, "merged_src.glb")
        carry_flags(merged_doc, True)
        with open(src, "wb") as f:
            f.write(gltfio.write_glb(merged_doc, bytes(merged_bin)))
        levels, bins = [lod0_doc], [lod0_bin]
        tris0 = _drawn_triangles(lod0_doc)
        report["permissive"] = []
        report["head"] = {}
        head = set(head_nodes)
        if head:
            # on the MERGED source: lod0 geometry in the merged levels' UV space (untextured parts, the witch's glasses,
            # sample their painted cell there, not their lod0 UVs)
            bbox, features = face_features(merged_doc, bytes(merged_bin), head)
            body_src, head_src = os.path.join(tmp, "body_src.glb"), os.path.join(tmp, "head_src.glb")
            mbin = bytes(merged_bin)
            with open(body_src, "wb") as f:
                f.write(gltfio.write_glb(_subset(merged_doc, {n.get("name") for n in merged_doc["nodes"]} - head), mbin))
            with open(head_src, "wb") as f:
                f.write(gltfio.write_glb(_subset(merged_doc, head), mbin))
            # the stall test measures the BODY only: a protected head is not a stalled simplification
            body_tris0 = _drawn_triangles(_subset(lod0_doc, {n.get("name") for n in lod0_doc["nodes"]} - head))
        for name, opts in LEVELS:
            a, b = os.path.join(tmp, f"{name}_a.glb"), os.path.join(tmp, f"{name}_b.glb")
            for attempt in (list(opts), list(opts) + ["-sp"]):
                if not head:
                    _gltfpack(gltfpack, src, a, "-noq", "-vpf", "-tr", "-kn", *attempt)
                    _gltfpack(gltfpack, a, b, "-noq", "-vpf", "-tr")
                    with open(b, "rb") as f:
                        d, bb = gltfio.read_glb(f.read())
                else:
                    body_a = os.path.join(tmp, f"{name}_body.glb")
                    _gltfpack(gltfpack, body_src, body_a, "-noq", "-vpf", "-tr", "-kn", *attempt)
                    with open(body_a, "rb") as f:
                        bdoc, bbin = gltfio.read_glb(f.read())
                    for step, hopts in enumerate(HEAD_LADDER[name]):
                        head_a = os.path.join(tmp, f"{name}_head.glb")
                        _gltfpack(gltfpack, head_src, head_a, "-noq", "-vpf", "-tr", "-kn", *hopts)
                        with open(head_a, "rb") as f:
                            hdoc, hbin = gltfio.read_glb(f.read())
                        jdoc, jbin = append_head(bdoc, bbin, hdoc, hbin)
                        with open(a, "wb") as f:
                            f.write(gltfio.write_glb(jdoc, jbin))
                        _gltfpack(gltfpack, a, b, "-noq", "-vpf", "-tr")
                        with open(b, "rb") as f:
                            d, bb = gltfio.read_glb(f.read())
                        keep = feature_keep(d, bb, bbox, features)
                        if min(keep.values(), default=1.0) >= FEATURE_KEEP or step == len(HEAD_LADDER[name]) - 1:
                            report["head"][name] = {"opts": hopts or "unsimplified", "min_keep": min(keep.values(), default=1.0),
                                                    "features": len(features)}
                            break
                # Flat-shaded parts (frostgolem: every edge a normal seam) defeat the seam-preserving simplifier: a
                # level still above STALL of lod0's triangles is redone permissive (-sp, as lod2 always is).
                if "-sp" in attempt or (_drawn_triangles(bdoc) <= STALL * body_tris0 if head
                                          else _drawn_triangles(d) <= STALL * tris0):
                    break
                report["permissive"].append(name)
            if head and report["head"][name]["min_keep"] < FEATURE_KEEP:
                raise CharLodError(f"{name}: face features keep {report['head'][name]['min_keep']:.0%} of lod0 even "
                                   f"with the head unsimplified")
            carry_flags(d, False)
            prims = [p for m in d["meshes"] for p in m["primitives"]]
            if len(prims) != 1:
                nodes = [(n.get("name"), n.get("skin"), [(sorted(p["attributes"]), p.get("mode", 4), p.get("material"))
                          for p in d["meshes"][n["mesh"]]["primitives"]]) for n in d["nodes"] if "mesh" in n]
                raise CharLodError(f"{name}: {len(prims)} primitives after the merge, expected 1: {nodes}")
            if FLAGS_ATTR not in prims[0]["attributes"]:
                raise CharLodError(f"{name}: gltfpack dropped {FLAGS_ATTR}")
            levels.append(d)
            bins.append(bb)
    out, ob = merge_lods(levels, bins, ["lod0"] + [n for n, _ in LEVELS])
    report["validation"] = validate_levels(out, ob)
    return out, ob, atlas, report
