"""Dungeon tile geometry (doc/design/ASSET/06-tiles.md): the parts of the `tile` block measured from the mesh, and the
rotation convention. Standard library only.

Half-edges: `-x`, `+x`, `-z`, `+z` relative to the piece's anchor at rotation 0 (edge pieces lie along local X).
Rotation q = q × 90° yaw about +Y in the glTF right-handed frame: one quarter turn maps +Z → +X and +X → −Z
(ASSET_FORMAT §5.4; test vector: wall_corner [-x,+z] → [+z,+x] → [+x,-z] → [-z,-x]).
"""

import math

import gltfio

HALF_EDGES = ("-x", "+x", "-z", "+z")
_TURN = {"+z": "+x", "+x": "-z", "-z": "-x", "-x": "+z"}  # one quarter turn (+90° about +Y)


def rotate_covers(covers, q):
    """The half-edges a piece covers after q quarter turns (q mod 4)."""
    out = list(covers)
    for _ in range(q % 4):
        out = [_TURN[h] for h in out]
    return out


def triangles(doc, binary):
    """World-space triangles [(a, b, c)] of every mesh instance of the default scene (vec3 tuples)."""
    out = []
    meshes = doc.get("meshes", [])
    for i, world in gltfio.world_matrices(doc).items():
        node = doc["nodes"][i]
        if "mesh" not in node:
            continue
        for prim in meshes[node["mesh"]]["primitives"]:
            if prim.get("mode", 4) != 4:
                continue
            pos = [gltfio._transform(world, p) for p in gltfio.read_accessor(doc, binary, prim["attributes"]["POSITION"])]
            idx = [k[0] for k in gltfio.read_accessor(doc, binary, prim["indices"])] if "indices" in prim \
                else list(range(len(pos)))
            out += [(pos[idx[t]], pos[idx[t + 1]], pos[idx[t + 2]]) for t in range(0, len(idx) - 2, 3)]
    return out


def _normal_area(a, b, c):
    u = [b[k] - a[k] for k in range(3)]
    v = [c[k] - a[k] for k in range(3)]
    n = [u[1] * v[2] - u[2] * v[1], u[2] * v[0] - u[0] * v[2], u[0] * v[1] - u[1] * v[0]]
    ln = math.sqrt(sum(x * x for x in n))
    return ([x / ln for x in n] if ln else [0.0, 0.0, 0.0]), ln / 2


def floor_plan(tris, step=0.25):
    """Set of (i, j) bins of size `step` on the ground plane touched by the piece's triangles (any height)."""
    bins = set()
    for a, b, c in tris:
        xs = [a[0], b[0], c[0]]
        zs = [a[2], b[2], c[2]]
        for i in range(math.floor(min(xs) / step), math.floor(max(xs) / step) + 1):
            for j in range(math.floor(min(zs) / step), math.floor(max(zs) / step) + 1):
                cx, cz = (i + 0.5) * step, (j + 0.5) * step
                if _in_triangle_xz(cx, cz, a, b, c, step / 2):
                    bins.add((i, j))
    return bins


def _in_triangle_xz(x, z, a, b, c, pad):
    """Point (x, z) inside the triangle's XZ projection, or within `pad` of it (vertical walls project to lines)."""
    def d(p, q):  # distance from (x, z) to segment pq in XZ
        px, pz, qx, qz = p[0], p[2], q[0], q[2]
        vx, vz = qx - px, qz - pz
        L = vx * vx + vz * vz
        t = 0.0 if L == 0 else max(0.0, min(1.0, ((x - px) * vx + (z - pz) * vz) / L))
        return math.hypot(x - (px + t * vx), z - (pz + t * vz))
    s1 = (b[0] - a[0]) * (z - a[2]) - (b[2] - a[2]) * (x - a[0])
    s2 = (c[0] - b[0]) * (z - b[2]) - (c[2] - b[2]) * (x - b[0])
    s3 = (a[0] - c[0]) * (z - c[2]) - (a[2] - c[2]) * (x - c[0])
    inside = (s1 >= 0 and s2 >= 0 and s3 >= 0) or (s1 <= 0 and s2 <= 0 and s3 <= 0)
    return inside or min(d(a, b), d(b, c), d(c, a)) <= pad


def derive_covers(bins, half_edge_m=2.0, thickness_m=1.0, step=0.25, fill=0.6):
    """Half-edges whose strip (length `half_edge_m` from the anchor, `thickness_m` wide, centred on the axis) is at
    least `fill` covered by the floor plan. The anchor is the origin (edge midpoint or vertex)."""
    out = []
    half_t = thickness_m / 2
    for h in HALF_EDGES:
        axis, sign = h[1], (1 if h[0] == "+" else -1)
        total = hit = 0
        n_len = int(half_edge_m / step)
        n_th = int(thickness_m / step)
        for a in range(n_len):
            for t in range(n_th):
                along = sign * (a + 0.5) * step
                across = -half_t + (t + 0.5) * step
                x, z = (along, across) if axis == "x" else (across, along)
                total += 1
                if (math.floor(x / step), math.floor(z / step)) in bins:
                    hit += 1
        if total and hit / total >= fill:
            out.append(h)
    return out


def up_faces(tris, min_ny=0.9):
    """[(centroid, area)] of the upward-facing triangles (walkable candidates)."""
    out = []
    for a, b, c in tris:
        n, area = _normal_area(a, b, c)
        if n[1] >= min_ny and area > 1e-6:
            out.append(([(a[k] + b[k] + c[k]) / 3 for k in range(3)], area))
    return out


def walk_height(tris):
    """Area-weighted median height of the upward faces: the floor top a body stands on (decorations are a minority)."""
    faces = sorted(up_faces(tris), key=lambda f: f[0][1])
    total = sum(a for _, a in faces)
    acc = 0.0
    for c, a in faces:
        acc += a
        if acc >= total / 2:
            return round(c[1], 3)
    return 0.0


def stair_profile(tris):
    """Rise direction and heights of a stair (revision 35): per 0.25 m floor-plan column, the top of its highest solid
    (colliders.column_solids); for each horizontal axis, every raster line along it rises from its first to its last
    column; the stair axis is the one whose lines take the most steps (jumps >= 0.2 m, up minus down: median over the
    lines), `axis` points up it, and from_m / to_m are the medians of the lowest / highest top of its stair lines (>= 3
    steps). Steps, not end heights: a wall at one end and a lip at the other also differ by 3.6 m. Medians: a decoration near an end
    or side walls running the stair's length (high at both ends) never set the heights, which single faces and averages
    did (walled stairs read 4 -> 4, decorated wooden stairs climbed the wrong way, wall-side stairs climbing along X
    were read along Z). Returns {axis, from_m, to_m}, heights rounded to 0.05 m."""
    import statistics

    import colliders
    xs = [p[0] for t in tris for p in t]
    zs = [p[2] for t in tris for p in t]
    ys = [p[1] for t in tris for p in t]
    x0, z0 = min(xs), min(zs)
    nx = max(1, math.ceil((max(xs) - x0) / colliders.COLUMN))
    nz = max(1, math.ceil((max(zs) - z0) / colliders.COLUMN))
    cols = colliders.column_solids(tris, x0, z0, nx, nz, min(ys))
    top = {c: max(t for _, t in ss) for c, ss in cols.items()}
    best = None
    for name, n_along, n_across, cell in (("x", nx, nz, lambda a, c: (a, c)), ("z", nz, nx, lambda a, c: (c, a))):
        lines = []
        for c in range(n_across):
            prof = [top[cell(a, c)] for a in range(n_along) if cell(a, c) in top]
            if len(prof) >= 4:
                steps = sum(1 for u, v in zip(prof, prof[1:]) if v - u >= 0.2) - sum(1 for u, v in zip(prof, prof[1:]) if u - v >= 0.2)
                climb = prof if steps >= 0 else prof[::-1]
                cut, top_h = colliders.tread_top(climb)  # a wall at the top end never sets to_m
                lines.append((steps, min(climb[:cut]), top_h))
        if not lines:
            continue
        score = statistics.median(st for st, _, _ in lines)
        if best is None or abs(score) > abs(best[1]):
            best = (name, score, lines)
    if best is None or best[1] == 0:
        raise ValueError("stair_profile: no raster line climbs (no steps >= 0.2 m along X or Z)")
    name, score, lines = best
    up = f"+{name}" if score > 0 else f"-{name}"
    stair = [(lo_, hi_) for st, lo_, hi_ in lines if st * score > 0 and abs(st) >= 3] or [(lo_, hi_) for _, lo_, hi_ in lines]
    lo = statistics.median(b for b, _ in stair)
    hi = statistics.median(t for _, t in stair)
    return {"axis": up, "from_m": round(lo / 0.05) * 0.05, "to_m": round(hi / 0.05) * 0.05}
