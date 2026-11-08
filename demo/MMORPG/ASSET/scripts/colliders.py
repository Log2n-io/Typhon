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

WALK_THROUGH = {"flower", "grass", "mushroom", "water_plant", "weapon", "effect", "sapling", "ground_cover", "litter", "fern", "pebbles",
                "banner", "tableware", "candle", "key", "chain"}  # banners hang on walls; tableware, candles, keys sit on tables
SMALL_WALK = {"bush", "mushroom", "mine", "torch", "debris"}  # walk-through under SMALL_M, an obstacle box above
SMALL_M = 0.5  # footprint (largest horizontal side) under which a bush/mushroom is walk-through
BOX_CLASSES = {"rock", "bush", "log", "clutter", "signpost", "bench", "lantern", "furniture", "storage", "loot", "debris",
               "shelf", "mine", "torch", "ammo", "emplacement", "gear", "tree_cluster", "landform", "ruin",
               "town_wall", "fence", "vehicle"}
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


COLUMN = 0.25  # m: the floor-plan raster of structure colliders
FLOOR_TOP = 0.3  # m: a solid whose top is at most this above level 0 is walkable floor, not wall
MERGE_TOL = 0.1  # m: neighbouring cells merge into one box when their solid's bottom and top agree within this
PASSAGE = 2.0  # m: a solid starting at least this high is a lintel (the opening below it is passable)
SILL_MAX = 0.5  # m: under an opening, a solid topping out this low is a sill: `floor` (a step), not a wall


def column_solids(tris, x0, z0, nx, nz, ground, column=COLUMN):
    """Per raster cell (column centre), its solid intervals [(bottom, top)] from a vertical ray through the triangles:
    walking down, an up-facing hit starts solid, a down-facing hit ends it; solid still open at the bottom continues to
    `ground` (KayKit meshes have open bottoms: a wall shows only its top face). Vertical faces are ignored."""
    hits = {}
    for a, b, c in tris:
        ny = (b[2] - a[2]) * (c[0] - a[0]) - (b[0] - a[0]) * (c[2] - a[2])  # y of (b - a) x (c - a)
        d = (b[2] - c[2]) * (a[0] - c[0]) + (c[0] - b[0]) * (a[2] - c[2])
        if abs(d) < 1e-9:
            continue
        i0 = max(0, math.ceil((min(a[0], b[0], c[0]) - x0) / column - 0.5))
        i1 = min(nx - 1, math.floor((max(a[0], b[0], c[0]) - x0) / column - 0.5))
        j0 = max(0, math.ceil((min(a[2], b[2], c[2]) - z0) / column - 0.5))
        j1 = min(nz - 1, math.floor((max(a[2], b[2], c[2]) - z0) / column - 0.5))
        for i in range(i0, i1 + 1):
            x = x0 + (i + 0.5) * column
            for j in range(j0, j1 + 1):
                z = z0 + (j + 0.5) * column
                l1 = ((b[2] - c[2]) * (x - c[0]) + (c[0] - b[0]) * (z - c[2])) / d
                l2 = ((c[2] - a[2]) * (x - c[0]) + (a[0] - c[0]) * (z - c[2])) / d
                l3 = 1 - l1 - l2
                if min(l1, l2, l3) >= -1e-9:
                    hits.setdefault((i, j), []).append((l1 * a[1] + l2 * b[1] + l3 * c[1], ny > 0))
    out = {}
    for cell, hs in hits.items():
        hs.sort(key=lambda h: (-h[0], not h[1]))  # same y: up before down, so the pair cancels (any triangle order)
        solids, top = [], None
        for y, up in hs:
            if up and top is None:
                top = y
            elif not up and top is not None:
                if top - y > 0.02:
                    solids.append((y, top))
                top = None
        if top is not None:
            solids.append((ground, top))
        if solids:
            out[cell] = solids
    return out


STAIR_RISE = 2.0  # m: a lane column is a stair when its top rises at least this from its low end to its high end
BELOW_RAMP = 0.3  # m: the stair body under a ramp is capped this far below the ramp surface (no wall top on the walk)
STEP_MIN = 0.2  # m: a rise counts as a step from this height


def tread_top(prof):
    """(cut, top) of a stair profile [h] listed from the low end: the stair ends before the first jump taller than
    max(0.75 m, 1.5 x the median step), so a wall, post or railing at the top end never becomes the landing height;
    `cut` = the index of the first entry beyond the stair (len(prof) when nothing cuts), `top` = the highest entry before
    it (review 2026-11-07)."""
    jumps = sorted(b - a for a, b in zip(prof, prof[1:]) if b - a >= STEP_MIN)
    riser = jumps[len(jumps) // 2] if jumps else 0.0
    limit = max(0.75, 1.5 * riser)
    cut = len(prof)
    for k in range(1, len(prof)):
        if prof[k] - prof[k - 1] > limit:
            cut = k
            break
    return cut, max(prof[:cut])


def _stair_ramp(cols, x0, z0, nx, nz, level, axis, extent):
    """The walk ramp of a stair piece (`walk.axis` points up the stairs): the lane = the widest run of raster lines
    along the axis whose top rises >= STAIR_RISE; the ramp follows the step NOSINGS (front edge of each tread, a line
    through them fitted by least squares), from where that line meets `level` (up to one riser before the piece: a
    ramp through the nosings of a stair needs it to reach the floor without a step) to the landing (the first cell at
    the top height, the profile cut by `tread_top`). `extent` = the mesh's (min, max) along the axis: s is measured from
    the mesh's low end, not the raster's (which overshoots by up to a cell). Returns (ramp collider, lane cells -> ramp
    height at the cell's low edge, landing cells, top) or None."""
    ax = 0 if axis[1] == "x" else 2
    sign = 1 if axis[0] == "+" else -1
    n_along, n_across = (nx, nz) if ax == 0 else (nz, nx)
    cell = (lambda a, c: (a, c)) if ax == 0 else (lambda a, c: (c, a))
    origin_along, origin_across = (x0, z0) if ax == 0 else (z0, x0)

    def top(a, c):
        ss = cols.get(cell(a, c))
        return max(t for _, t in ss) if ss else None
    order = list(range(n_along)) if sign > 0 else list(range(n_along - 1, -1, -1))  # low end first
    stair_c = []
    for c in range(n_across):
        prof = [top(a, c) for a in order]
        prof = [h for h in prof if h is not None]
        if len(prof) >= 4 and prof[-1] - prof[0] >= STAIR_RISE and all(b >= a - 0.05 for a, b in zip(prof, prof[1:])):
            stair_c.append(c)
    if not stair_c:
        return None
    runs, cur = [], [stair_c[0]]
    for c in stair_c[1:]:
        if c == cur[-1] + 1:
            cur.append(c)
        else:
            runs.append(cur)
            cur = [c]
    runs.append(cur)
    lane = max(runs, key=len)
    mid = lane[len(lane) // 2]
    # s = distance up the stairs from the mesh's low end, at each cell's low edge (along the climb)
    amin, amax = extent
    s_of = {a: (origin_along + a * COLUMN - amin) if sign > 0 else (amax - (origin_along + (a + 1) * COLUMN)) for a in order}
    prof = [(s_of[a], top(a, mid)) for a in order if top(a, mid) is not None]
    cut, h_top = tread_top([h for _, h in prof])
    s_cut = prof[cut][0] if cut < len(prof) else float("inf")
    prof = prof[:cut]
    nosings, last = [], None
    for s, h in prof:
        if last is None or h > last + 0.05:
            nosings.append((s, h))
            last = h
    nosings = [p for p in nosings if p[1] > level + 0.05]
    if len(nosings) < 2:
        return None
    n = len(nosings)
    ms, mh = sum(s for s, _ in nosings) / n, sum(h for _, h in nosings) / n
    k = sum((s - ms) * (h - mh) for s, h in nosings) / max(1e-9, sum((s - ms) ** 2 for s, _ in nosings))
    if k <= 0:
        return None
    s_landing = next(s for s, h in prof if h >= h_top - 0.05)
    s_floor = max(-0.75, ms + (level - mh) / k)  # where the nosing line meets the floor (at most ~one riser before)
    s_land = ms + (h_top - mh) / k

    def world(s, across):
        along = amin + s if sign > 0 else amax - s
        p = [0.0, 0.0, 0.0]
        p[ax], p[2 - ax] = along, across
        return p
    across_c = origin_across + (lane[0] + lane[-1] + 1) / 2 * COLUMN
    f, t = world(s_floor, across_c), world(s_land, across_c)
    f[1], t[1] = level, h_top
    ramp = {"role": "floor", "shape": "ramp", "from": _r(f), "to": _r(t), "width": round(len(lane) * COLUMN, 3)}
    lane_cells, landing = {}, set()
    for a in order:
        for c in lane:
            s = s_of[a]
            if s >= s_cut:
                continue  # beyond the stair (a wall at the top end): ordinary structure
            if s >= s_landing:
                landing.add(cell(a, c))
            else:
                lane_cells[cell(a, c)] = level + (h_top - level) * max(0.0, min(1.0, (s - s_floor) / max(1e-9, s_land - s_floor)))
    return ramp, lane_cells, landing, h_top


def vertical_extent(tris, x0, z0, nx, nz, column=COLUMN):
    """Per raster cell, the y INTERVALS covered by the VERTICAL faces crossing it (each face's own y range inside the
    cell, overlapping ranges merged). A vertical ray never sees these faces, so a post whose top face is hidden under a
    beam is invisible to `column_solids`: its side faces show it. Intervals, not one min-max: a plinth face (0-0.38)
    and a cornice face (3.3-4) in the same cell are two faces with the opening between them (revision 41: one min-max
    filled wall_gated's opening solid, DUNGN)."""
    raw = {}
    for a, b, c in tris:
        ny = (b[2] - a[2]) * (c[0] - a[0]) - (b[0] - a[0]) * (c[2] - a[2])
        area2 = math.dist(a, b) * math.dist(a, c)
        if area2 < 1e-12 or abs(ny) > 0.05 * area2:
            continue  # not vertical
        per_cell = {}
        for p in dense_points([(a, b, c)], column / 2):
            i, j = int((p[0] - x0) / column), int((p[2] - z0) / column)
            if 0 <= i < nx and 0 <= j < nz:
                lo, hi = per_cell.get((i, j), (p[1], p[1]))
                per_cell[(i, j)] = (min(lo, p[1]), max(hi, p[1]))
        for cell, iv in per_cell.items():
            raw.setdefault(cell, []).append(iv)
    out = {}
    for cell, ivs in raw.items():
        merged = []
        for lo, hi in sorted(ivs):
            if merged and lo <= merged[-1][1] + column / 2 + 0.01:  # samples are half a cell apart: touching = one face
                merged[-1] = (merged[-1][0], max(merged[-1][1], hi))
            else:
                merged.append((lo, hi))
        out[cell] = merged
    return out


def _covers(intervals, lo, hi, tol=0.05):
    """True when one merged vertical-face interval spans [lo, hi] (tolerance at both ends)."""
    return any(a <= lo + tol and b >= hi - tol for a, b in intervals)


def structure_colliders(tris, level=0.0, opening=None, ramp_axis=None, column=COLUMN, merge_tol=MERGE_TOL, ignore_above=None,
                        solid=False):
    """Structure pieces (dungeon tiles, revision 35; buildings next): the column solids of a 0.25 m floor-plan raster,
    each classified `floor` (top within FLOOR_TOP of `level`) or `wall`, merged greedily into boxes over cells whose
    solids agree within MERGE_TOL. A solid starting at PASSAGE or higher is a lintel: the space under it is free. With an
    `opening` (door, gate; the caller passes it only when a moving part fills the opening: revision 38
    `opening_part`, an open doorway gets None and stays passable), walls standing in the opening's span (the columns under a lintel) are role `door`: a door
    leaf or portcullis the consumer opens or closes: the opening's span = the raster columns along X with a lintel and
    no post (no solid from the floor past PASSAGE); everything under the lintel there becomes ONE `door` box over the
    whole opening (a thin leaf shows only its horizontal bands to a vertical ray, which would leave gaps). A wall solid
    starting below PASSAGE extends down to the floor (a wall under a window sill has no top face of its own: nothing
    lower than a passage is passable). `solid` (a `walk: blocked` piece with no opening: a wall) fills every gap inside a
    column. With `ramp_axis` (stairs, `walk.axis`): one `floor` `ramp` along the step nosings
    (`_stair_ramp`), the stair body under it capped BELOW_RAMP under the ramp, the landing a `floor` at the top."""
    if not tris:
        return []
    xs = [p[0] for t in tris for p in t]
    zs = [p[2] for t in tris for p in t]
    ys = [p[1] for t in tris for p in t]
    x0, z0, ground = min(xs), min(zs), min(ys)
    nx, nz = max(1, math.ceil((max(xs) - x0) / column)), max(1, math.ceil((max(zs) - z0) / column))
    cols = column_solids(tris, x0, z0, nx, nz, ground, column)
    boxes = []
    door_cells = []
    floor_override = {}  # landing cell -> landing height: only the solid topping out there is floor
    if ramp_axis:
        along = xs if ramp_axis[1] == "x" else zs
        sr = _stair_ramp(cols, x0, z0, nx, nz, level, ramp_axis, (min(along), max(along)))
        if sr:
            ramp, lane_cells, landing, h_top = sr
            boxes.append(ramp)
            for c, h_ramp in lane_cells.items():
                cap = h_ramp - BELOW_RAMP
                cols[c] = [(b, min(t, cap)) for b, t in cols.get(c, []) if min(t, cap) > b + 0.05]
            for c in landing:
                floor_override[c] = h_top
    if opening in ("door", "gate"):
        lintel_i = {i for (i, j), ss in cols.items() for b, t in ss if b >= level + PASSAGE}
        post_i = {i for (i, j), ss in cols.items() for b, t in ss if b < level + 0.5 and t > level + PASSAGE}
        span = lintel_i - post_i
        for (i, j), ss in cols.items():  # a sill (base moulding running under the opening) is a walk surface, not a wall
            if i in span:
                for b, t in ss:
                    if FLOOR_TOP < t - level <= SILL_MAX:
                        floor_override[(i, j)] = t
        wall_rows = {j for (i, j), ss in cols.items() if i in post_i for b, t in ss if b < level + 0.5 and t > level + PASSAGE}
        door_cells = [(i, j) for (i, j), ss in cols.items()
                      if i in span and j in wall_rows and any(b >= level + PASSAGE for b, _ in ss)]
        if door_cells:
            under = min(b for c in door_cells for b, _ in cols[c] if b >= level + PASSAGE)
            ii, jj = [c[0] for c in door_cells], [c[1] for c in door_cells]
            boxes.append({"role": "door", **_box((x0 + min(ii) * column, level, z0 + min(jj) * column),
                                                 (x0 + (max(ii) + 1) * column, under, z0 + (max(jj) + 1) * column))})
            for c in door_cells:
                cols[c] = [(b, t) for b, t in cols[c] if b >= level + PASSAGE or t <= level + FLOOR_TOP]
    # posts under beams: a cell whose lowest solid floats, but whose vertical faces run from the floor up to that solid,
    # is a post with its top hidden by the beam: its solid reaches the floor (never in a door opening)
    # ... and any gap INSIDE a column that the cell's vertical faces span is solid too: a thin vertical panel (a blind
    # arch's recessed panel) shows no horizontal face to the ray (revision 39, DUNGN's wall_arched check)
    door_set = set(door_cells) if opening in ("door", "gate") and door_cells else set()
    vert = vertical_extent(tris, x0, z0, nx, nz, column)
    for c, ss in cols.items():
        if c in door_set or not ss:
            continue
        merged = sorted(ss)
        b0, t0 = merged[0]
        if c in vert and b0 > level + FLOOR_TOP and _covers(vert[c], ground + FLOOR_TOP, b0 - 0.1):
            merged[0] = (ground, t0)
        out_ss = [merged[0]]
        for b, t in merged[1:]:
            pb, pt = out_ss[-1]
            panel = c in vert and _covers(vert[c], pt, b)
            if solid or panel or b - pt < PASSAGE:  # no body passes: a blocked piece, a vertical panel, or a low slot
                out_ss[-1] = (pb, max(pt, t))
            else:
                out_ss.append((b, t))
        cols[c] = out_ss
    cells, group_extent = {}, {}
    for (i, j), ss in cols.items():
        for b, t in ss:
            if ignore_above is not None and b > level + ignore_above:
                continue  # above every body (buildings: roofs, upper storeys); the pick shape covers selection
            landing_h = floor_override.get((i, j))
            role = "floor" if t <= level + FLOOR_TOP or (landing_h is not None and abs(t - landing_h) <= FLOOR_TOP) else "wall"
            if role == "floor":
                b = min(b, t - 0.1)
            elif level + FLOOR_TOP < b < level + PASSAGE:
                b = ground
            key = (role, math.floor(round(b, 2) / merge_tol), math.floor(round(t, 2) / merge_tol))  # mm noise never splits
            cells.setdefault(key, set()).add((i, j))
            group_extent.setdefault(key, []).append((b, t))
    for (role, kb, kt), group in sorted(cells.items()):
        lo_y, hi_y = kb * merge_tol, kt * merge_tol
        found = [(b2, t2) for b2, t2 in group_extent.get((role, kb, kt), [])]
        if found:
            lo_y, hi_y = min(b2 for b2, _ in found), max(t2 for _, t2 in found)
        if role == "floor":
            lo_y = min(lo_y, hi_y - 0.1)
        left = set(group)
        while left:
            i, j = min(left)
            w = 1
            while (i + w, j) in left:
                w += 1
            h = 1
            while all((i + k, j + h) in left for k in range(w)):
                h += 1
            for k in range(w):
                for m in range(h):
                    left.discard((i + k, j + m))
            boxes.append({"role": role, **_box((x0 + i * column, lo_y, z0 + j * column),
                                                (x0 + (i + w) * column, hi_y, z0 + (j + h) * column))})
    return boxes


def closed_gaps(colliders, span=1.5, step=0.05, band=(0.85, 1.0)):
    """Revision 51 (mmo-main, after the secret-door collider sheet): the x positions in |x| <= `span` (inside the 0.5 m
    joint overlap of a 4 m edge) where nothing closed stands across the wall line: no `wall`, `door` or `obstacle`
    box reaching below band[0] (a body cannot step over it: the 0.4 m sill rule plus margin) and above band[1] (waist
    height). A piece with an `opening_part` (door leaf, portcullis, secret panel) must have none: closed, it blocks
    its whole length (open doorways without a leaf are passages and are not checked). Returns the open x list."""
    boxes = [c for c in colliders if c.get("shape") == "box" and c["role"] in ("wall", "door", "obstacle")]
    gaps = []
    n = int(round(2 * span / step))
    for k in range(n + 1):
        x = -span + k * step
        if not any(abs(x - c["center"][0]) <= c["size"][0] / 2 + 1e-9
                   and c["center"][1] - c["size"][1] / 2 <= band[0] and c["center"][1] + c["size"][1] / 2 >= band[1]
                   for c in boxes):
            gaps.append(round(x, 3))
    return gaps


def secret_door(boxes, half=1.0, y_range=None):
    """Revision 43 (DUNGN's secret-door stopgap): a plain wall whose middle 2 m opens: every `wall` box crossing x = -half
    or +half is cut there, and the pieces inside |x| < half become `door` (the passage the moving wall frees). With
    `y_range` (revision 51, the hinged panel: plinth and cornice stay), a middle piece is also cut at y_range: the part
    inside becomes `door`, the part under it a `floor` sill (its top <= SILL_MAX, else `wall`), the part over it stays
    `wall` (the lintel)."""
    out = []
    for c in boxes:
        # a `door` the raster found in the opening is cut the same way (its sill part would leave a dip otherwise)
        if c["role"] not in ("wall", "door") or c.get("shape") != "box" or (c["role"] == "door" and not y_range):
            out.append(c)
            continue
        x0, x1 = c["center"][0] - c["size"][0] / 2, c["center"][0] + c["size"][0] / 2
        cuts = sorted({x0, x1} | {x for x in (-half, half) if x0 < x < x1})
        for a, b in zip(cuts, cuts[1:]):
            middle = -half - 1e-9 <= a and b <= half + 1e-9
            piece = {**c, "center": [round((a + b) / 2, 3) + 0.0, c["center"][1], c["center"][2]],
                     "size": [round(b - a, 3), c["size"][1], c["size"][2]]}
            if not middle:
                out.append({**piece, "role": "wall"})
                continue
            if not y_range:
                out.append({**piece, "role": "door"})
                continue
            y0, y1 = c["center"][1] - c["size"][1] / 2, c["center"][1] + c["size"][1] / 2
            ys = sorted({y0, y1} | {y for y in y_range if y0 < y < y1})
            for lo, hi in zip(ys, ys[1:]):
                if hi <= y_range[0] + 1e-9:
                    role = "floor" if hi <= SILL_MAX + 1e-9 else "wall"
                elif lo >= y_range[1] - 1e-9:
                    role = "wall"
                else:
                    role = "door"
                out.append({**piece, "role": role, "center": [piece["center"][0], round((lo + hi) / 2, 3), c["center"][2]],
                            "size": [piece["size"][0], round(hi - lo, 3), c["size"][2]]})
    return out


SILL_STEP = 0.4  # m: the walk contract's sill exception (ASSET_FORMAT §5.6)


def opening_check(colliders, z_range, level=0.0):
    """Revision 41 (mmo-main, after the wall_gated and doorway_sides regressions): on a door / gate / arch piece the
    opening must be passable. Probe lines at x = -0.4, 0, +0.4 crossing the piece along z (KayKit edge pieces centre
    their opening on x = 0): between the walk surface + 0.05 m and PASSAGE no collider but a `door` may stand, and the
    walk height (the highest floor top under 0.5 m, else the level) changes by at most SILL_STEP between samples.
    Returns the violations (empty = passable)."""
    bad = []
    z0, z1 = z_range
    for x in (-0.4, 0.0, 0.4):
        prev = None
        z = z0
        while z <= z1 + 1e-9:
            here = [c for c in colliders if c.get("shape") == "box"
                    and abs(x - c["center"][0]) <= c["size"][0] / 2 and abs(z - c["center"][2]) <= c["size"][2] / 2]
            floors = [c["center"][1] + c["size"][1] / 2 for c in here if c["role"] == "floor"
                      and c["center"][1] + c["size"][1] / 2 <= level + 0.5]
            walk = max(floors + [level])
            for c in here:
                lo, hi = c["center"][1] - c["size"][1] / 2, c["center"][1] + c["size"][1] / 2
                if c["role"] in ("wall", "obstacle") and lo < level + PASSAGE and hi > walk + 0.05:
                    bad.append(f"x {x:+.1f} z {z:+.2f}: {c['role']} {lo:.2f}-{hi:.2f} m in the opening")
                    break
            if prev is not None and abs(walk - prev) > SILL_STEP + 1e-6:
                bad.append(f"x {x:+.1f} z {z:+.2f}: walk steps {abs(walk - prev):.2f} m")
            prev = walk
            z += 0.125
    return bad


BUILDING_COLUMN = 1.0  # m: buildings are exterior dressing: +-0.5 m on the footprint, 10-110 boxes each
BUILDING_MERGE = 2.0  # m: wall tops merge within this (no mover walks on a roof)
BUILDING_IGNORE_ABOVE = 4.5  # m: solids starting higher (roofs, upper storeys) reach no body (Large rig ~4 m)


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
MAX_SLOPE = 1.0  # rise / run: a steeper segment (a vertical step in the deck) is a `wall` riser, never a walk ramp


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
        elif abs(h1 - h0) > MAX_SLOPE * max(1e-9, segs[n_seg][1] - segs[n_seg][0]):
            out.append({"role": "wall", **box(d0, d1, h_lo - DECK_THICK, h)})  # a step, not a slope (review 2026-11-07)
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
    return [round(x, 3) + 0.0 for x in v]  # + 0.0: never publish -0.0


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


STALL_CUT = 2.0  # m: a stall's awning starts above this; under it a body walks to the counter
POST_MAX = 0.3  # m: a triangle this thin horizontally and taller than 1 m belongs to a post


def stall_colliders(tris):
    """Revision 50: a market stall's obstacles: one box around everything under STALL_CUT that is not a post (the
    counter and the goods on it) and one per post (thin vertical parts, clustered by centre), cut at STALL_CUT. The
    awning blocks nothing: the space under it is where a customer stands."""
    posts, low = {}, []
    for t in tris:
        xs, ys, zs = [p[0] for p in t], [p[1] for p in t], [p[2] for p in t]
        if max(xs) - min(xs) <= POST_MAX and max(zs) - min(zs) <= POST_MAX and max(ys) - min(ys) > 1.0:
            key = (round(sum(xs) / 3 * 2) / 2, round(sum(zs) / 3 * 2) / 2)  # a 0.5 m cluster per post
            posts.setdefault(key, []).extend(t)
        elif max(ys) <= STALL_CUT:
            low.extend(t)
    out = []
    for group in [low] + [posts[k] for k in sorted(posts)]:
        if not group:
            continue
        b = aabb_box(group)
        top = min(b["center"][1] + b["size"][1] / 2, STALL_CUT)
        bottom = max(b["center"][1] - b["size"][1] / 2, 0.0)
        out.append({"role": "obstacle", "shape": "box",
                    "center": [b["center"][0], round((top + bottom) / 2, 3), b["center"][2]],
                    "size": [b["size"][0], round(top - bottom, 3), b["size"][2]]})
    return out


def prop_colliders(cur, pts, tris=None):
    """(colliders, pick, blocking) for a curated prop; `tris` (world triangles) is needed for gates, bridges and
    buildings. None only for a skewed bridge (axis-aligned boxes cannot follow it) or a class nobody mapped yet:
    `asset.py` fails the build on the latter (§5.6: never absent on a curated asset)."""
    cls = cur.get("class")
    if not pts:
        return None
    if cls == "building" and cur.get("building") == "bridge" and tris:
        col = bridge_colliders(dense_points(tris, DECK_SAMPLE / 2))
        return (col, [aabb_box(pts)], True) if col else None
    if cls == "building" and tris:  # revision 36: exterior shells (no interiors: D20), coarse raster
        col = structure_colliders(tris, 0.0, None, None, BUILDING_COLUMN, BUILDING_MERGE, BUILDING_IGNORE_ABOVE)
        return (col, [aabb_box(pts)], True) if col else None
    if cls == "building":
        return None
    if cls == "stall" and tris:  # revision 50: market stalls (the scaffold raster read the awning as a roof)
        col = stall_colliders(tris)
        return (col, [aabb_box(pts)], True) if col else None
    if cls == "scaffold" and tris:  # revision 37: dungeon scaffolds: pillars as walls, overhead beams as lintels
        col = structure_colliders(tris)
        return (col, [aabb_box(pts)], True) if col else ([], [aabb_box(pts)], False)
    if cls == "gate" and tris:
        return gate_colliders(dense_points(tris, 0.1)), [aabb_box(pts)], True
    pick = [aabb_box(pts)]
    footprint = max(pick[0]["size"][0], pick[0]["size"][2])
    if cls in WALK_THROUGH or (cls in SMALL_WALK and footprint < SMALL_M):
        return [], pick, False
    if cls == "torch" and cur.get("mount") == "wall_face":  # revision 58 (MOTOR): a wall torch never blocks movement
        return [], pick, False
    if cls == "tree" and cur.get("use") in ("scatter", "dressing"):
        return [{"role": "obstacle", **trunk_cylinder(pts)}], pick, True
    if cls == "log" and pick[0]["size"][1] > footprint:  # upright stump: a cylinder
        c = trunk_cylinder(pts)
        return [{"role": "obstacle", **c, "height": pick[0]["size"][1], "center": [c["center"][0], pick[0]["center"][1], c["center"][2]]}], pick, True
    if cls in BOX_CLASSES or cls is None:
        return [{"role": "obstacle", **aabb_box(pts)}], pick, True
    return None
