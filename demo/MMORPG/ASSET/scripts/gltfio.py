"""glTF 2.0 reading, GLB writing and geometry statistics. Standard library only.

Used by `asset.py`. Nothing here knows about KayKit or the catalogue: it reads a `.gltf` (with its buffers and images) or a
`.glb`, and answers what the catalogue needs (triangles, vertices, bounds, skins, clips).
"""

import json
import math
import os
import struct
import urllib.parse

GLB_MAGIC = 0x46546C67  # 'glTF'
CHUNK_JSON = 0x4E4F534A
CHUNK_BIN = 0x004E4942

# Byte size of one component, by accessor componentType.
_COMPONENT_SIZE = {5120: 1, 5121: 1, 5122: 2, 5123: 2, 5125: 4, 5126: 4}
_TYPE_COUNT = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4, "MAT2": 4, "MAT3": 9, "MAT4": 16}


class GltfError(Exception):
    pass


def read_glb(data):
    """Return (json dict, bin bytes or b'') of a GLB byte string."""
    if len(data) < 20:
        raise GltfError("GLB too short")
    magic, version, length = struct.unpack_from("<III", data, 0)
    if magic != GLB_MAGIC or version != 2:
        raise GltfError("not a glTF 2.0 binary")
    if length > len(data):
        raise GltfError("GLB truncated")
    offset = 12
    doc, binary = None, b""
    while offset < length:
        chunk_len, chunk_type = struct.unpack_from("<II", data, offset)
        body = data[offset + 8: offset + 8 + chunk_len]
        if chunk_type == CHUNK_JSON:
            doc = json.loads(body.decode("utf-8"))
        elif chunk_type == CHUNK_BIN and not binary:
            binary = bytes(body)
        offset += 8 + chunk_len
    if doc is None:
        raise GltfError("GLB has no JSON chunk")
    return doc, binary


def write_glb(doc, binary):
    """GLB bytes of a glTF dict whose only buffer (index 0, no uri) is `binary`. Deterministic for equal inputs."""
    js = json.dumps(doc, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
    js += b" " * (-len(js) % 4)
    chunks = struct.pack("<II", len(js), CHUNK_JSON) + js
    if binary:
        padded = binary + b"\0" * (-len(binary) % 4)
        chunks += struct.pack("<II", len(padded), CHUNK_BIN) + padded
    return struct.pack("<III", GLB_MAGIC, 2, 12 + len(chunks)) + chunks


def _uri_path(base_dir, uri):
    if uri.startswith("data:"):
        raise GltfError("data URIs are not supported")
    return os.path.join(base_dir, urllib.parse.unquote(uri))


def load(path):
    """Read a .gltf or .glb. Returns (doc, binary, images) where `binary` is the single merged buffer and `images` maps
    an image index to (uri, bytes) for images referenced by URI (empty for a GLB with embedded images)."""
    with open(path, "rb") as f:
        data = f.read()
    if path.lower().endswith(".glb"):
        doc, binary = read_glb(data)
        if any("uri" in b for b in doc.get("buffers", [])):
            raise GltfError("GLB with external buffers is not supported")
        return doc, binary, {}
    doc = json.loads(data.decode("utf-8"))
    base = os.path.dirname(path)
    buffers = []
    for b in doc.get("buffers", []):
        if "uri" not in b:
            raise GltfError("a .gltf buffer without uri")
        with open(_uri_path(base, b["uri"]), "rb") as f:
            raw = f.read()
        if len(raw) < b["byteLength"]:
            raise GltfError(f"buffer {b['uri']} shorter than its byteLength")
        buffers.append(raw[: b["byteLength"]])
    images = {}
    for i, img in enumerate(doc.get("images", [])):
        if "uri" in img:
            with open(_uri_path(base, img["uri"]), "rb") as f:
                images[i] = (img["uri"], f.read())
    doc, binary = merge_buffers(doc, buffers)
    return doc, binary, images


def merge_buffers(doc, buffers):
    """Concatenate `buffers` into one (each start aligned to 16 bytes) and rebase every bufferView onto it."""
    starts, merged = [], bytearray()
    for raw in buffers:
        merged += b"\0" * (-len(merged) % 16)
        starts.append(len(merged))
        merged += raw
    doc = json.loads(json.dumps(doc))  # deep copy; never mutate the caller's dict
    for view in doc.get("bufferViews", []):
        view["byteOffset"] = view.get("byteOffset", 0) + starts[view["buffer"]]
        view["buffer"] = 0
    doc["buffers"] = [{"byteLength": len(merged)}] if merged else []
    return doc, bytes(merged)


def merge_as_lods(levels, names):
    """One glTF holding each level's scene under its own named root node, siblings of a single scene.
    `levels` = [(doc, binary)], plain (no compression, no quantization: gltfpack -noq output); geometry, materials,
    textures, images and samplers are appended per level (gltfpack deduplicates identical ones afterwards)."""
    out = {"asset": {"version": "2.0", "generator": "mmorpg asset"}, "scene": 0, "scenes": [{"nodes": []}],
           "nodes": [], "meshes": [], "accessors": [], "bufferViews": [], "materials": [], "textures": [],
           "images": [], "samplers": []}
    used = set()
    binary = bytearray()
    seen = {k: {} for k in ("images", "samplers", "textures", "materials")}

    def add_shared(kind, obj):
        """Append obj to out[kind] unless an identical one exists (levels share their material and texture)."""
        key = json.dumps(obj, sort_keys=True)
        if key not in seen[kind]:
            seen[kind][key] = len(out[kind])
            out[kind].append(obj)
        return seen[kind][key]

    for (doc, data), name in zip(levels, names):
        base = {k: len(out[k]) for k in ("nodes", "meshes", "accessors", "bufferViews")}
        binary += b"\0" * (-len(binary) % 16)
        offset = len(binary)
        binary += data
        for v in doc.get("bufferViews", []):
            out["bufferViews"].append({**v, "buffer": 0, "byteOffset": v.get("byteOffset", 0) + offset})
        for a in doc.get("accessors", []):
            out["accessors"].append({**a, **({"bufferView": a["bufferView"] + base["bufferViews"]}
                                             if "bufferView" in a else {})})
        img_map = [add_shared("images", {**img, **({"bufferView": img["bufferView"] + base["bufferViews"]}
                                                    if "bufferView" in img else {})})
                   for img in doc.get("images", [])]
        smp_map = [add_shared("samplers", smp) for smp in doc.get("samplers", [])]
        tex_map = [add_shared("textures", {**t, **({"source": img_map[t["source"]]} if "source" in t else {}),
                                           **({"sampler": smp_map[t["sampler"]]} if "sampler" in t else {})})
                   for t in doc.get("textures", [])]
        mat_map = []
        for m in doc.get("materials", []):
            m = json.loads(json.dumps(m))
            for slot in _texture_slots(m):
                slot["index"] = tex_map[slot["index"]]
            mat_map.append(add_shared("materials", m))
        for mesh in doc.get("meshes", []):
            mesh = json.loads(json.dumps(mesh))
            for p in mesh["primitives"]:
                p["attributes"] = {k: v + base["accessors"] for k, v in p["attributes"].items()}
                if "indices" in p:
                    p["indices"] += base["accessors"]
                if "material" in p:
                    p["material"] = mat_map[p["material"]]
            out["meshes"].append(mesh)
        for n in doc.get("nodes", []):
            n = json.loads(json.dumps(n))
            if "mesh" in n:
                n["mesh"] += base["meshes"]
            if "children" in n:
                n["children"] = [c + base["nodes"] for c in n["children"]]
            out["nodes"].append(n)
        used |= set(doc.get("extensionsUsed", []))
        roots = doc["scenes"][doc.get("scene", 0)]["nodes"] if doc.get("scenes") else range(len(doc.get("nodes", [])))
        out["nodes"].append({"name": name, "children": [r + base["nodes"] for r in roots]})
        out["scenes"][0]["nodes"].append(len(out["nodes"]) - 1)
    out["buffers"] = [{"byteLength": len(binary)}]
    if used:
        out["extensionsUsed"] = sorted(used)
    return {k: v for k, v in out.items() if v != []}, bytes(binary)


def _texture_slots(material):
    """Every texture-info object of a material (base colour, normal, occlusion, emissive, metallic-roughness)."""
    slots = []
    pbr = material.get("pbrMetallicRoughness", {})
    for key in ("baseColorTexture", "metallicRoughnessTexture"):
        if key in pbr:
            slots.append(pbr[key])
    for key in ("normalTexture", "occlusionTexture", "emissiveTexture"):
        if key in material:
            slots.append(material[key])
    return slots


def node_triangles(doc, node_index):
    """Triangles drawn by a node and its descendants."""
    total, stack = 0, [node_index]
    while stack:
        n = doc["nodes"][stack.pop()]
        if "mesh" in n:
            total += sum(_primitive_triangles(doc, p) for p in doc["meshes"][n["mesh"]]["primitives"])
        stack.extend(n.get("children", []))
    return total


def node_primitives(doc, node_index):
    """Every primitive drawn by a node and its descendants."""
    out, stack = [], [node_index]
    while stack:
        n = doc["nodes"][stack.pop()]
        if "mesh" in n:
            out += doc["meshes"][n["mesh"]]["primitives"]
        stack.extend(n.get("children", []))
    return out


def node_vertices(doc, node_index):
    """Vertices submitted by a node and its descendants: the POSITION count of every primitive (read from the JSON, so
    it works on meshopt-compressed files too)."""
    total, stack = 0, [node_index]
    while stack:
        n = doc["nodes"][stack.pop()]
        if "mesh" in n:
            total += sum(doc["accessors"][p["attributes"]["POSITION"]]["count"]
                         for p in doc["meshes"][n["mesh"]]["primitives"])
        stack.extend(n.get("children", []))
    return total


def with_root_scale(doc, factor, name):
    """A copy of `doc` whose default scene hangs under one new root node scaled uniformly by `factor`. Geometry and
    every other node keep their bytes; the scale is baked into the published GLB, so readers never rescale."""
    doc = json.loads(json.dumps(doc))
    nodes = doc.setdefault("nodes", [])
    scenes = doc.get("scenes") or [{"nodes": list(range(len(nodes)))}]
    doc["scenes"] = scenes
    s = doc.get("scene", 0)
    nodes.append({"name": name, "scale": [factor, factor, factor], "children": scenes[s]["nodes"]})
    scenes[s]["nodes"] = [len(nodes) - 1]
    return doc


# ---------------------------------------------------------------- geometry

def _quat_matrix(q):
    x, y, z, w = q
    return [
        [1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w), 0.0],
        [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w), 0.0],
        [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y), 0.0],
        [0.0, 0.0, 0.0, 1.0],
    ]


def _mul(a, b):
    return [[sum(a[i][k] * b[k][j] for k in range(4)) for j in range(4)] for i in range(4)]


def node_matrix(node):
    """Local 4x4 matrix (row-major, column vectors) of a glTF node."""
    if "matrix" in node:
        m = node["matrix"]  # column-major in glTF
        return [[m[c * 4 + r] for c in range(4)] for r in range(4)]
    t = node.get("translation", [0.0, 0.0, 0.0])
    r = node.get("rotation", [0.0, 0.0, 0.0, 1.0])
    s = node.get("scale", [1.0, 1.0, 1.0])
    m = _quat_matrix(r)
    for row in range(3):
        for col in range(3):
            m[row][col] *= s[col]
        m[row][3] = t[row]
    return m


def _transform(m, p):
    return [m[r][0] * p[0] + m[r][1] * p[1] + m[r][2] * p[2] + m[r][3] for r in range(3)]


def world_matrices(doc):
    """World matrix of every node reachable from the default scene's roots (scene 0 if none named)."""
    nodes = doc.get("nodes", [])
    scenes = doc.get("scenes", [])
    roots = scenes[doc.get("scene", 0)]["nodes"] if scenes else range(len(nodes))
    identity = [[1.0 if r == c else 0.0 for c in range(4)] for r in range(4)]
    out = {}
    stack = [(i, identity) for i in roots]
    while stack:
        i, parent = stack.pop()
        world = _mul(parent, node_matrix(nodes[i]))
        out[i] = world
        stack.extend((c, world) for c in nodes[i].get("children", []))
    return out


def _primitive_triangles(doc, prim):
    mode = prim.get("mode", 4)
    if "indices" in prim:
        count = doc["accessors"][prim["indices"]]["count"]
    else:
        count = doc["accessors"][prim["attributes"]["POSITION"]]["count"]
    if mode == 4:
        return count // 3
    if mode in (5, 6):
        return max(count - 2, 0)
    return 0  # points and lines draw no triangles


def stats(doc):
    """Triangles, vertices, render AABB and draw calls over every mesh instance of the default scene.

    Bounds use POSITION accessor min/max (required by glTF) transformed by the node's world matrix. A skinned mesh is
    measured in its bind pose: glTF ignores the node transform of a skinned mesh, so its accessor bounds are used as is.
    """
    accessors = doc.get("accessors", [])
    meshes = doc.get("meshes", [])
    lo, hi = [math.inf] * 3, [-math.inf] * 3
    tris = verts = draws = 0
    for i, world in world_matrices(doc).items():
        node = doc["nodes"][i]
        if "mesh" not in node:
            continue
        m = world if "skin" not in node else None
        for prim in meshes[node["mesh"]]["primitives"]:
            pos = accessors[prim["attributes"]["POSITION"]]
            tris += _primitive_triangles(doc, prim)
            verts += pos["count"]
            draws += 1
            mn, mx = pos.get("min"), pos.get("max")
            if mn is None or mx is None:
                raise GltfError("POSITION accessor without min/max")
            corners = [[(mn, mx)[(k >> a) & 1][a] for a in range(3)] for k in range(8)]
            for c in corners:
                p = _transform(m, c) if m else c
                for a in range(3):
                    lo[a] = min(lo[a], p[a])
                    hi[a] = max(hi[a], p[a])
    bounds = None if draws == 0 else [[round(v, 4) for v in lo], [round(v, 4) for v in hi]]
    return {"triangles": tris, "vertices": verts, "draw_calls": draws, "bounds": bounds}


def footprint(doc, binary):
    """Radius on the ground plane (XZ) about the asset origin of the smallest origin-centred circle holding every vertex
    of every mesh instance of the default scene, in the scene's units (world scale when a root scale node exists).
    Skinned meshes are taken in bind pose, untransformed (as `stats`)."""
    meshes = doc.get("meshes", [])
    r2 = 0.0
    for i, world in world_matrices(doc).items():
        node = doc["nodes"][i]
        if "mesh" not in node:
            continue
        m = world if "skin" not in node else None
        for prim in meshes[node["mesh"]]["primitives"]:
            for p in read_accessor(doc, binary, prim["attributes"]["POSITION"]):
                x, _, z = _transform(m, p) if m else p
                r2 = max(r2, x * x + z * z)
    return round(math.sqrt(r2), 3)


def joint_names(doc):
    """Joint node names of the first skin, in skin order; [] when unskinned."""
    skins = doc.get("skins", [])
    if not skins:
        return []
    return [doc["nodes"][j].get("name", f"node{j}") for j in skins[0]["joints"]]


def joint_rest(doc):
    """{joint name: rest translation} of the first skin. Names alone do not tell KayKit's Rig_Medium from Rig_Large
    (same 23 names); their rest translations do."""
    skins = doc.get("skins", [])
    if not skins:
        return {}
    nodes = doc["nodes"]
    return {nodes[j].get("name", f"node{j}"): nodes[j].get("translation", [0.0, 0.0, 0.0]) for j in skins[0]["joints"]}


def clips(doc, binary):
    """[{name, duration_s, channels}] of every animation. Duration = the largest sampler input max."""
    out = []
    accessors = doc.get("accessors", [])
    for a in doc.get("animations", []):
        duration = 0.0
        for s in a.get("samplers", []):
            acc = accessors[s["input"]]
            mx = acc.get("max")
            duration = max(duration, mx[0] if mx else _read_scalar_max(doc, binary, acc))
        out.append({"name": a.get("name", ""), "duration_s": round(duration, 4), "channels": len(a.get("channels", []))})
    return out


def _read_scalar_max(doc, binary, acc):
    if acc.get("componentType") != 5126 or "bufferView" not in acc:
        return 0.0
    view = doc["bufferViews"][acc["bufferView"]]
    start = view.get("byteOffset", 0) + acc.get("byteOffset", 0)
    stride = view.get("byteStride", 4)
    return max(struct.unpack_from("<f", binary, start + k * stride)[0] for k in range(acc["count"]))


def read_accessor(doc, binary, index):
    """Values of a float or normalized-integer accessor as tuples (component count per element)."""
    acc = doc["accessors"][index]
    n = _TYPE_COUNT[acc["type"]]
    if "bufferView" not in acc:
        return [(0.0,) * n] * acc["count"]
    view = doc["bufferViews"][acc["bufferView"]]
    ct = acc["componentType"]
    size = _COMPONENT_SIZE[ct]
    fmt = {5126: "f", 5121: "B", 5123: "H", 5120: "b", 5122: "h", 5125: "I"}[ct]
    stride = view.get("byteStride", size * n)
    start = view.get("byteOffset", 0) + acc.get("byteOffset", 0)
    scale = {5121: 255.0, 5123: 65535.0, 5120: 127.0, 5122: 32767.0}.get(ct) if acc.get("normalized") else None
    out = []
    for k in range(acc["count"]):
        vals = struct.unpack_from(f"<{n}{fmt}", binary, start + k * stride)
        out.append(tuple(v / scale for v in vals) if scale else vals)
    return out


def texcoords(doc, binary):
    """Every TEXCOORD_0 value of every primitive."""
    out = []
    for mesh in doc.get("meshes", []):
        for prim in mesh["primitives"]:
            if "TEXCOORD_0" in prim["attributes"]:
                out += read_accessor(doc, binary, prim["attributes"]["TEXCOORD_0"])
    return out


def png_size(data):
    """(width, height) of PNG bytes, or None."""
    if data[:8] != b"\x89PNG\r\n\x1a\n" or data[12:16] != b"IHDR":
        return None
    return struct.unpack(">II", data[16:24])
