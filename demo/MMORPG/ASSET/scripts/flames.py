"""Revision 56: an emissive mask on flames (mmo-dungn via mmo-main, 2026-11-07).

KayKit draws a torch or candle flame in the piece's one mesh with its one material, so it cannot glow. D21 keeps one
material and one draw per curated prop, so the flame stays in the mesh and is MARKED: `_FLAGS` R = 1 on its vertices
(the character merged-level attribute, same layout and reader hook). `split` marks the piece's own flame triangles (the
atlas's saturated warm texels); `graft` gives a flameless piece (an unlit wall torch, the Halloween candles) the flame
island of a donor piece, set on each measured receptacle (the torch head's top, each wick), its UVs shifted onto the
same gradient in the piece's own atlas when the atlases differ (KayKit atlases share the palette strips).
"""
import colorsys

import gltfio

FLAGS_ATTR = "_FLAGS"  # VEC4 u8 normalized: R emissive, G metallic, B layer, A opacity (ASSET_FORMAT §6)


def warm(rgb):
    """A flame texel: saturated orange to yellow, not dark (bone and wood are below 0.6 saturation)."""
    h, l, s = colorsys.rgb_to_hls(*[c / 255 for c in rgb[:3]])
    return s > 0.8 and h < 70 / 360 and l > 0.4


def dark(rgb):
    return colorsys.rgb_to_hls(*[c / 255 for c in rgb[:3]])[1] < 0.4


def texel(png, u, v):
    w, h, n, rows = png
    x, y = min(w - 1, max(0, int(u * w))), min(h - 1, max(0, int(v * h)))
    return tuple(rows[y][x * n:x * n + 3])


def _mesh_node(doc, what):
    node_i = next(i for i, n in enumerate(doc["nodes"]) if "mesh" in n)
    if any(k in doc["nodes"][node_i] for k in ("translation", "rotation", "scale", "matrix")):
        raise ValueError(f"{what}: the mesh node carries a transform (not supported)")
    return node_i


def _verts(doc, binary, p):
    """Per-vertex dicts of the attributes a flame carries (POSITION, NORMAL, TEXCOORD_0) and the index list."""
    names = [a for a in ("POSITION", "NORMAL", "TEXCOORD_0") if a in p["attributes"]]
    data = {a: [tuple(v) for v in gltfio.read_accessor(doc, binary, p["attributes"][a])] for a in names}
    idx = [k[0] for k in gltfio.read_accessor(doc, binary, p["indices"])]
    return [{a: data[a][i] for a in names} for i in range(len(data["POSITION"]))], idx


def classify(doc, binary, png, mesh=None):
    """Per primitive of a mesh (default: the one mesh node's, which must carry no transform): (vertices, flame
    triangle list, other triangle list), triangles as index triples, a triangle being flame when the texel under its
    UV centroid is warm."""
    if mesh is None:
        mesh = doc["nodes"][_mesh_node(doc, "flame")]["mesh"]
    out = []
    for p in doc["meshes"][mesh]["primitives"]:
        vs, idx = _verts(doc, binary, p)
        fl, rest = [], []
        for t in range(0, len(idx), 3):
            tri = idx[t:t + 3]
            u = sum(vs[i]["TEXCOORD_0"][0] for i in tri) / 3
            v = sum(vs[i]["TEXCOORD_0"][1] for i in tri) / 3
            (fl if warm(texel(png, u, v)) else rest).append(tri)
        out.append((p, vs, fl, rest))
    return out


def _islands(vs, tris):
    """Triangle groups connected through shared vertex positions (KayKit splits vertices at UV seams)."""
    parent = {}

    def find(a):
        parent.setdefault(a, a)
        while parent[a] != a:
            parent[a] = parent[parent[a]]
            a = parent[a]
        return a
    key = lambda i: tuple(round(x, 4) for x in vs[i]["POSITION"])  # noqa: E731
    for tri in tris:
        for i in tri[1:]:
            parent[find(key(i))] = find(key(tri[0]))
    groups = {}
    for tri in tris:
        groups.setdefault(find(key(tri[0])), []).append(tri)
    return list(groups.values())


def anchors(vs, tris, png, mode):
    """Receptacles, (x, y, z) each: `top` = the centre of the mesh's top ring (verts within 6 cm of the top), its top
    height; `wicks` = every small dark island (under 8 cm across) with nothing above it within 3 cm of its axis."""
    pts = [vs[i]["POSITION"] for tri in tris for i in tri]
    if mode == "top":
        top = max(q[1] for q in pts)
        ring = [q for q in pts if q[1] > top - 0.06]
        return [((min(q[0] for q in ring) + max(q[0] for q in ring)) / 2, top,
                 (min(q[2] for q in ring) + max(q[2] for q in ring)) / 2)]
    if mode != "wicks":
        raise ValueError(f"flame anchors: unknown mode {mode!r}")
    found = []
    for isl in _islands(vs, tris):
        if not all(dark(texel(png, *[sum(vs[i]["TEXCOORD_0"][k] for i in tri) / 3 for k in (0, 1)])) for tri in isl):
            continue
        ip = [vs[i]["POSITION"] for tri in isl for i in tri]
        x0, x1 = min(q[0] for q in ip), max(q[0] for q in ip)
        z0, z1 = min(q[2] for q in ip), max(q[2] for q in ip)
        if max(x1 - x0, z1 - z0) > 0.08:
            continue
        cx, cz, top = (x0 + x1) / 2, (z0 + z1) / 2, max(q[1] for q in ip)
        if any(q[1] > top + 1e-4 and (q[0] - cx) ** 2 + (q[2] - cz) ** 2 < 0.0009 for q in pts):
            continue  # something stands over it: not a wick
        found.append((cx, top, cz))
    return sorted(found)


def atlas_offset(donor, dpng, png, step=8, max_err=1200.0):
    """(du, dv): the whole-pixel shift (multiples of `step`) that lands the donor flame's texels (every vertex and
    triangle centroid) on the closest colours of `png`, so the flame keeps its gradient and every triangle stays
    inside one band (a per-vertex nearest colour interpolated across unrelated cells: a rainbow flame, first sheet).
    Raises when the best mean squared RGB error exceeds `max_err` (about 20/255 per channel: the Halloween strip is a
    flatter copy of the Dungeon one, 878; a brown or unrelated band is several thousand)."""
    w, h, n, rows = png
    dw, dh = dpng[0], dpng[1]
    uvs = [v["TEXCOORD_0"] for v in donor]
    uvs += [tuple(sum(donor[t + k]["TEXCOORD_0"][j] for k in range(3)) / 3 for j in (0, 1)) for t in range(0, len(donor), 3)]
    samples = sorted({(min(dw - 1, int(u * dw)), min(dh - 1, int(v * dh))) for u, v in uvs})
    ref = [(x, y, texel(dpng, (x + 0.5) / dw, (y + 0.5) / dh)) for x, y in samples]
    xs, ys = [x for x, _, _ in ref], [y for _, y, _ in ref]
    best = None
    for oy in range(-(min(ys) // step) * step, h - max(ys), step):  # multiples of step: the palette cells
        for ox in range(-(min(xs) // step) * step, w - max(xs), step):
            e = 0
            for x, y, c in ref:
                q = rows[y + oy][(x + ox) * n:(x + ox) * n + 3]
                e += (c[0] - q[0]) ** 2 + (c[1] - q[1]) ** 2 + (c[2] - q[2]) ** 2
                if best and e >= best[0]:
                    break
            if not best or e < best[0]:
                best = (e, ox, oy)
    e, ox, oy = best
    if e / len(ref) > max_err:
        raise ValueError(f"flame graft: no matching flame gradient in the atlas (mean sq err {e / len(ref):.0f})")
    return ox / w, oy / h


def _rebuild(doc, binary, p, vs, idx, extra, flame_vertices):
    """The primitive rewritten with `extra` vertices appended (their triangles too) and `_FLAGS` on every vertex:
    R = 1 on `flame_vertices` (indices into vs + extra), G = the material's metallic factor, A = 1."""
    import charlod
    if set(p["attributes"]) - {"POSITION", "NORMAL", "TEXCOORD_0"}:
        raise ValueError(f"flame: unexpected attributes {sorted(p['attributes'])}")
    allv = vs + extra
    attrs = {}
    for a, kind in (("POSITION", "VEC3"), ("NORMAL", "VEC3"), ("TEXCOORD_0", "VEC2")):
        if a in p["attributes"]:
            attrs[a] = charlod.append_accessor(doc, binary, [v[a] for v in allv], 5126, kind)
    mat = doc["materials"][p.get("material", 0)]
    metal = round(255 * mat.get("pbrMetallicRoughness", {}).get("metallicFactor", 1.0))
    attrs[FLAGS_ATTR] = charlod.append_accessor(
        doc, binary, [(255 if i in flame_vertices else 0, metal, 0, 255) for i in range(len(allv))], 5121, "VEC4", True)
    ind = charlod.append_accessor(doc, binary, idx + list(range(len(vs), len(allv))), 5125, "SCALAR")
    return {**p, "attributes": attrs, "indices": ind}


def _set_prims(doc, binary, node_i, prims):
    doc["meshes"][doc["nodes"][node_i]["mesh"]]["primitives"] = prims
    doc["buffers"] = [{**doc["buffers"][0], "byteLength": len(binary)}]


def split(doc, binary, png):
    """Marks the piece's own flame triangles (`_FLAGS` R = 1) in every mesh (revision 60: the post lantern's lantern
    is a child node with a translation; marking moves nothing, so node transforms do not matter). Primitives without a
    flame are left as they are. Returns (doc, binary, flame triangle count)."""
    binary = bytearray(binary)
    n = 0
    for m in sorted({nd["mesh"] for nd in doc["nodes"] if "mesh" in nd}):
        prims = []
        for p, vs, fl, rest in classify(doc, binary, png, m):
            if not fl:
                prims.append(p)
                continue
            fv = {i for t in fl for i in t}
            if fv & {i for t in rest for i in t}:
                raise ValueError("flame split: a flame vertex is shared with the body")
            n += len(fl)
            prims.append(_rebuild(doc, binary, p, vs, [i for t in fl + rest for i in t], [], fv))
        doc["meshes"][m]["primitives"] = prims
    if not n:
        raise ValueError("flame split: no warm triangle (no flame in this piece)")
    doc["buffers"] = [{**doc["buffers"][0], "byteLength": len(binary)}]
    return doc, bytes(binary), n


def donor_flame(doc, binary, png, mode):
    """A donor's flame: its triangles' vertices (3 per triangle) relative to the donor's receptacle."""
    (p, vs, fl, rest), = [c for c in classify(doc, binary, png) if c[2]]
    (ax, ay, az), = anchors(vs, rest, png, mode)[:1] or [None]
    out = []
    for t in fl:
        for i in t:
            v = dict(vs[i])
            x, y, z = v["POSITION"]
            v["POSITION"] = (x - ax, y - ay, z - az)
            out.append(v)
    return out


def graft(doc, binary, png, donor, mode, same_atlas, dpng=None, drop_box=None):
    """`donor` (donor_flame) added on every receptacle of the piece (anchors `mode`) to its one primitive, marked
    `_FLAGS` R = 1. UVs kept when the atlases are the same file, else shifted by atlas_offset. Returns (doc, binary,
    receptacle count). `drop_box` [[x, y, z], [x, y, z]]: body islands lying wholly inside it are removed first (the
    unlit torch head inside torch_mounted's basket cut through the flame, mmo-main)."""
    node_i = _mesh_node(doc, "flame graft")
    binary = bytearray(binary)
    parts = classify(doc, binary, png)
    if len(parts) != 1:
        raise ValueError(f"flame graft: {len(parts)} primitives (one expected)")
    (p, vs, fl, rest), = parts
    if fl:
        raise ValueError("flame graft: the piece already has a flame (use split)")
    where = anchors(vs, rest, png, mode)
    if not where:
        raise ValueError(f"flame graft: no receptacle ({mode})")
    if drop_box:
        lo, hi = drop_box
        gone = [isl for isl in _islands(vs, rest)
                if all(lo[k] <= vs[i]["POSITION"][k] <= hi[k] for t in isl for i in t for k in range(3))]
        if not gone:
            raise ValueError(f"flame graft: nothing inside drop_box {drop_box}")
        drop = {tuple(t) for isl in gone for t in isl}
        rest = [t for t in rest if tuple(t) not in drop]
    du, dv = (0.0, 0.0) if same_atlas else atlas_offset(donor, dpng, png)
    extra = []
    for ax, ay, az in where:
        for v in donor:
            w = dict(v)
            x, y, z = v["POSITION"]
            w["POSITION"] = (x + ax, y + ay, z + az)
            w["TEXCOORD_0"] = (v["TEXCOORD_0"][0] + du, v["TEXCOORD_0"][1] + dv)
            extra.append(w)
    idx = [i for t in rest for i in t]
    flame_v = set(range(len(vs), len(vs) + len(extra)))
    _set_prims(doc, binary, node_i, [_rebuild(doc, binary, p, vs, idx, extra, flame_v)])
    return doc, bytes(binary), len(where)


def flame_bounds(doc, binary):
    """World-space bounds of the vertices marked emissive (`_FLAGS` R > 0, after the world-scale root), or None."""
    W = gltfio.world_matrices(doc)
    pts = []
    for i, n in enumerate(doc["nodes"]):
        if "mesh" not in n:
            continue
        for p in doc["meshes"][n["mesh"]]["primitives"]:
            if FLAGS_ATTR not in p["attributes"]:
                continue
            fl = gltfio.read_accessor(doc, binary, p["attributes"][FLAGS_ATTR])
            pos = gltfio.read_accessor(doc, binary, p["attributes"]["POSITION"])
            pts += [gltfio._transform(W[i], q) for q, f in zip(pos, fl) if f[0] > 0]
    if not pts:
        return None
    return [[min(q[k] for q in pts) for k in range(3)], [max(q[k] for q in pts) for k in range(3)]]
