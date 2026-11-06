"""Colliders with roles and pick shapes (A2, ASSET_FORMAT §5.6, revision 29; shapes agreed with mmo-main 2026-11-06).

Typed primitives only, asset-local metres, glTF frame (+Y up), measured from the published geometry at world scale:
- `colliders: [{role, shape, center, size | radius + height}]` or a walk ramp `{role: floor, shape: ramp, from, to,
  width}` (revision 35); role ∈ obstacle | wall | floor; shapes at their
  TRUE vertical extent (no blocking band: the consumer decides what blocks a body of its height);
- `pick: [{shape, center, size}]`: the tight visual volume, for selection and raycasts, never for movement;
- `blocking`: true when any collider exists, false when the asset is walk-through (flowers, grass, small mushrooms):
  never absent on a curated asset, so absence is never ambiguous.
This module covers props, trees, gates (revision 34: posts and lintel apart, the opening stays free) and bridges
(revision 34: stepped deck floor slabs, parapet walls, the structure under the deck as walls); dungeon tiles and other
buildings come next.
"""
import math

import gltfio

WALK_THROUGH = {"flower", "grass", "mushroom", "water_plant", "weapon", "effect", "sapling", "ground_cover", "pebbles"}
SMALL_M = 0.5  # footprint (largest horizontal side) under which a bush/mushroom is walk-through
BOX_CLASSES = {"rock", "bush", "log", "clutter", "signpost", "bench", "lantern", "ammo", "emplacement", "gear", "tree_cluster", "landform", "ruin",
               "town_wall", "fence"}
TRUNK_BAND = 0.15  # share of the height, from the bottom, where the trunk radius is measured
TRUNK_SPREAD = 2.0  # a vertex farther than this x the trunk radius from the axis is a branch or the canopy


def world_points(doc, binary):
    """Every mesh vertex in the asset frame (node transforms applied: the world-scale root included)."""
    parent = {c: p for p, n in enumerate(doc["nodes"]) for c in n.get("children", [])}

    def world(i):
        m = gltfio.node_matrix(doc["nodes"][i])
        while i in parent:
            i = parent[i]
            m = gltfio._mul(gltfio.node_matrix(doc["nodes"][i]), m)
        return m
    pts = []
    for i, n in enumerate(doc["nodes"]):
        if "mesh" not in n or "skin" in n:
            continue
        w = world(i)
        for p in doc["meshes"][n["mesh"]]["primitives"]:
            for x, y, z in gltfio.read_accessor(doc, binary, p["attributes"]["POSITION"]):
                pts.append((w[0][0] * x + w[0][1] * y + w[0][2] * z + w[0][3],
                            w[1][0] * x + w[1][1] * y + w[1][2] * z + w[1][3],
                            w[2][0] * x + w[2][1] * y + w[2][2] * z + w[2][3]))
    return pts


def world_triangles(doc, binary):
    """Every mesh triangle in the asset frame, as three (x, y, z) tuples."""
    parent = {c: p for p, n in enumerate(doc["nodes"]) for c in n.get("children", [])}
    out = []
    for i, n in enumerate(doc["nodes"]):
        if "mesh" not in n or "skin" in n:
            continue
        m, j = gltfio.node_matrix(doc["nodes"][i]), i
        while j in parent:
            j = parent[j]
            m = gltfio._mul(gltfio.node_matrix(doc["nodes"][j]), m)
        for p in doc["meshes"][n["mesh"]]["primitives"]:
            pos = [tuple(m[r][0] * x + m[r][1] * y + m[r][2] * z + m[r][3] for r in range(3))
                   for x, y, z in gltfio.read_accessor(doc, binary, p["attributes"]["POSITION"])]
            idx = [k[0] for k in gltfio.read_accessor(doc, binary, p["indices"])] if "indices" in p else list(range(len(pos)))
            out += [(pos[idx[t]], pos[idx[t + 1]], pos[idx[t + 2]]) for t in range(0, len(idx) - 2, 3)]
    return out


def dense_points(tris, step):
    """Points on every triangle no farther than ~`step` apart (a barycentric grid): binning by position then sees long
    faces (a gate beam, a bridge deck) that a vertex list leaves empty between their corners."""
    pts = []
    for a, b, c in tris:
        e = max(math.dist(a, b), math.dist(b, c), math.dist(c, a))
        n = max(1, math.ceil(e / step))
        for i in range(n + 1):
            for j in range(n + 1 - i):
                u, v = i / n, j / n
                w = 1 - u - v
                pts.append(tuple(w * a[k] + u * b[k] + v * c[k] for k in range(3)))
    return pts


def _span_axis(pts):
    """0 (x) or 2 (z): the longer horizontal extent."""
    ext = [max(p[k] for p in pts) - min(p[k] for p in pts) for k in (0, 2)]
    return 0 if ext[0] >= ext[1] else 2


def _box(lo, hi):
    return {"shape": "box", "center": _r([(lo[k] + hi[k]) / 2 for k in range(3)]), "size": _r([hi[k] - lo[k] for k in range(3)])}


GATE_BIN = 0.25  # m along the gate
GATE_GROUND = 0.3  # a bin whose lowest point is within this of the bottom stands on the ground (post, leaf)
GATE_OPENING = 0.8  # the narrowest passable opening


def gate_colliders(pts):
    """A gate: bins along its long axis; runs of bins standing on the ground are posts (or a closed leaf) -> one wall box
    each at true height; a run of free bins at least GATE_OPENING wide is the opening -> a wall box for the lintel only,
    from its lowest point up (the consumer walks under it). No opening (closed leaf): one obstacle box."""
    ax = _span_axis(pts)
    y0 = min(p[1] for p in pts)
    a0 = min(p[ax] for p in pts)
    nb = max(1, math.ceil((max(p[ax] for p in pts) - a0) / GATE_BIN))
    bins = [[] for _ in range(nb)]
    for p in pts:
        bins[min(nb - 1, int((p[ax] - a0) / GATE_BIN))].append(p)
    ground = [bool(b) and min(p[1] for p in b) <= y0 + GATE_GROUND for b in bins]
    runs, k = [], 0
    while k < nb:
        j = k
        while j + 1 < nb and ground[j + 1] == ground[k]:
            j += 1
        runs.append((ground[k], k, j))
        k = j + 1
    if not any(not g and (j - i + 1) * GATE_BIN >= GATE_OPENING for g, i, j in runs):
        return [{"role": "obstacle", **aabb_box(pts)}]
    out = []
    for g, i, j in runs:
        sel = [p for b in bins[i:j + 1] for p in b]
        if sel:
            out.append({"role": "wall", **aabb_box(sel)})
    return out


BRIDGE_BIN = 1.0  # m along the span: the window measuring the deck strip and the skew
DECK_SAMPLE = 0.1  # m: the deck height is sampled this often along the span
RAMP_RESIDUAL = 0.1  # m: a ramp stays within this of every deck sample it spans
FLAT_RISE = 0.1  # m: a segment rising less than this end to end is a flat `floor` box (top = its highest sample: a join steps <= FLAT_RISE + RAMP_RESIDUAL = 0.2 m)


def fit_profile(samples):
    """Piecewise-linear fit of a walk profile [(s, h)] (sorted by s, gaps already dropped): greedy segments from sample i
    to the farthest j such that the straight line between (s_i, h_i) and (s_j, h_j) stays within RAMP_RESIDUAL of every
    sample between. Consecutive segments share their end sample, so ramp-to-ramp joins never step. Returns
    [(s0, s1, h0, h1)]."""
    out, i, n = [], 0, len(samples)
    while i < n - 1:
        j = i + 1
        while j + 1 < n:
            s0, h0 = samples[i]
            s1, h1 = samples[j + 1]
            if any(abs(h - (h0 + (h1 - h0) * (s - s0) / (s1 - s0))) > RAMP_RESIDUAL for s, h in samples[i + 1:j + 1]):
                break
            j += 1
        out.append((samples[i][0], samples[j][0], samples[i][1], samples[j][1]))
        i = j
    if not out and samples:
        out.append((samples[0][0], samples[0][0] + DECK_SAMPLE, samples[0][1], samples[0][1]))
    return out
DECK_THICK = 0.3


def bridge_colliders(pts):
    """A bridge (revision 35): the deck height on the centre line, sampled every DECK_SAMPLE, fitted piecewise-linear
    (`fit_profile`): each rising segment is a `floor` `ramp` (from / to on the walk surface, deck-strip width), each
    flat one a `floor` box whose top is the segment's highest sample; per segment `wall` boxes for the parapets (points
    beside the deck strip, from the deck up) and a `wall` box for the structure under the deck (arch soffit or pier,
    true extent). The deck strip = the widths whose highest point is within 0.25 m of the deck at mid-span."""
    ax = _span_axis(pts)
    wx = 2 - ax
    a0, a1 = min(p[ax] for p in pts), max(p[ax] for p in pts)
    w0, w1 = min(p[wx] for p in pts), max(p[wx] for p in pts)
    wc = (w0 + w1) / 2
    mid = [p for p in pts if abs(p[ax] - (a0 + a1) / 2) < BRIDGE_BIN / 2]
    h_mid = max(p[1] for p in mid if abs(p[wx] - wc) < 0.1 * (w1 - w0))
    strips = {}
    for p in mid:
        k = round((p[wx] - w0) / 0.1)
        strips[k] = max(strips.get(k, -1e9), p[1])
    deck = [w0 + k * 0.1 for k, y in strips.items() if abs(y - h_mid) < 0.25]
    d0, d1 = min(deck), max(deck)
    out = []
    nb = max(1, math.ceil((a1 - a0) / BRIDGE_BIN))
    # axis-aligned boxes only fit a bridge whose span runs along x or z: a skewed one (Hex bridges cross their tile at
    # 30 deg) drifts sideways bin by bin -> no colliders (None) rather than wrong ones; derive a turned copy instead
    drift = []
    for f in (0.25, 0.75):  # the deck's centre line at a quarter and three quarters of the span (humped ends sit lower)
        s0 = a0 + f * (a1 - a0) - BRIDGE_BIN / 2
        top = [p for p in pts if s0 <= p[ax] <= s0 + BRIDGE_BIN and p[1] > h_mid - 0.5]
        if top:
            drift.append(sum(p[wx] for p in top) / len(top))
    if len(drift) == 2 and abs(drift[1] - drift[0]) > 0.05 * (a1 - a0):
        return None
    ns = max(1, math.ceil((a1 - a0) / DECK_SAMPLE))
    hs = [None] * ns
    for p in pts:
        if d0 + 0.25 * (d1 - d0) <= p[wx] <= d1 - 0.25 * (d1 - d0):
            k = min(ns - 1, int((p[ax] - a0) / DECK_SAMPLE))
            hs[k] = p[1] if hs[k] is None else max(hs[k], p[1])
    samples = [(a0 + (k + 0.5) * DECK_SAMPLE, h) for k, h in enumerate(hs) if h is not None]
    segs = fit_profile(samples)
    for n_seg, (s0, s1, h0, h1) in enumerate(segs):
        # the first and last segments reach the deck's ends (a half sample beyond their end samples)
        s0 = a0 if n_seg == 0 else s0
        s1 = a1 if n_seg == len(segs) - 1 else s1
        b = [p for p in pts if s0 <= p[ax] <= s1]
        inside = [h for s, h in samples if s0 <= s <= s1]
        h = max(inside)
        h_lo = min(inside)

        def box(wlo, whi, ylo, yhi):
            lo, hi = [0.0] * 3, [0.0] * 3
            lo[ax], hi[ax], lo[wx], hi[wx], lo[1], hi[1] = s0, s1, wlo, whi, ylo, yhi
            return _box(lo, hi)
        if abs(h1 - h0) < FLAT_RISE:
            out.append({"role": "floor", **box(d0, d1, h - DECK_THICK, h)})
        else:
            wc_ = (d0 + d1) / 2
            p0, p1 = [0.0] * 3, [0.0] * 3
            p0[ax], p0[wx], p0[1] = s0, wc_, h0 + (h1 - h0) * (s0 - segs[n_seg][0]) / (segs[n_seg][1] - segs[n_seg][0])
            p1[ax], p1[wx], p1[1] = s1, wc_, h0 + (h1 - h0) * (s1 - segs[n_seg][0]) / (segs[n_seg][1] - segs[n_seg][0])
            out.append({"role": "floor", "shape": "ramp", "from": _r(p0), "to": _r(p1), "width": round(d1 - d0, 3)})
        for side in ([p for p in b if p[wx] < d0], [p for p in b if p[wx] > d1]):
            if side and max(p[1] for p in side) > h + 0.1:
                out.append({"role": "wall", **box(min(p[wx] for p in side), max(p[wx] for p in side), h_lo - DECK_THICK,
                                                  max(p[1] for p in side))})
        under = [p for p in b if p[1] < h_lo - DECK_THICK - 0.05]
        if under:
            out.append({"role": "wall", **box(min(p[wx] for p in under), max(p[wx] for p in under), min(p[1] for p in under),
                                              h_lo - DECK_THICK)})
    return out


def _r(v):
    return [round(x, 3) for x in v]


def aabb_box(pts):
    lo = [min(p[k] for p in pts) for k in range(3)]
    hi = [max(p[k] for p in pts) for k in range(3)]
    return {"shape": "box", "center": _r([(lo[k] + hi[k]) / 2 for k in range(3)]), "size": _r([hi[k] - lo[k] for k in range(3)])}


def trunk_cylinder(pts):
    """The trunk, from the lowest vertex (buried roots included) up to the first branch or canopy: radius = the widest
    vertex within the lowest TRUNK_BAND of the height around that band's centroid (low-poly trunks have few vertices,
    flared bases count); top = the lowest vertex farther than TRUNK_SPREAD x that radius from the axis."""
    y0, y1 = min(p[1] for p in pts), max(p[1] for p in pts)
    band = [p for p in pts if p[1] <= y0 + TRUNK_BAND * (y1 - y0)]
    cx, cz = sum(p[0] for p in band) / len(band), sum(p[2] for p in band) / len(band)
    r0 = max(math.hypot(p[0] - cx, p[2] - cz) for p in band)
    beyond = [p[1] for p in pts if math.hypot(p[0] - cx, p[2] - cz) > TRUNK_SPREAD * r0]
    top = min(beyond) if beyond else y1
    return {"shape": "cylinder", "center": _r([cx, (y0 + top) / 2, cz]), "radius": round(r0, 3), "height": round(top - y0, 3)}


def prop_colliders(cur, pts, tris=None):
    """(colliders, pick, blocking) for a curated prop, or None when the class is not handled yet (buildings other than
    bridges, tiles). `tris` (world triangles) is needed for gates and bridges."""
    cls = cur.get("class")
    if not pts:
        return None
    if cls == "building" and cur.get("building") == "bridge" and tris:
        col = bridge_colliders(dense_points(tris, DECK_SAMPLE / 2))
        return (col, [aabb_box(pts)], True) if col else None
    if cls == "building":
        return None
    if cls == "gate" and tris:
        return gate_colliders(dense_points(tris, 0.1)), [aabb_box(pts)], True
    pick = [aabb_box(pts)]
    footprint = max(pick[0]["size"][0], pick[0]["size"][2])
    if cls in WALK_THROUGH or (cls in ("bush", "mushroom") and footprint < SMALL_M):
        return [], pick, False
    if cls == "tree" and cur.get("use") in ("scatter", "dressing"):
        return [{"role": "obstacle", **trunk_cylinder(pts)}], pick, True
    if cls == "log" and pick[0]["size"][1] > footprint:  # upright stump: a cylinder
        c = trunk_cylinder(pts)
        return [{"role": "obstacle", **c, "height": pick[0]["size"][1], "center": [c["center"][0], pick[0]["center"][1], c["center"][2]]}], pick, True
    if cls in BOX_CLASSES or cls is None:
        return [{"role": "obstacle", **aabb_box(pts)}], pick, True
    return None
