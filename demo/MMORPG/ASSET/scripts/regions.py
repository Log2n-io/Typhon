"""Region cells of the curated characters (08-characters.md §2): the atlas each character's merged levels sample, cut
into uniform vertical-gradient cells, each with its colours, the parts that sample it and a PROPOSED region. AVATR's lab
labels them (`curation/regions.json`); this is the input to that, plus the palette-layout check (does KayKit reuse one
cell layout across characters, so AVATR's reviewed labels transfer?).

    python scripts/regions.py [--source <KayKit root>] [--overlay id ...]
Writes build/regions/region-cells.json (+ build/regions/<id>.png overlays for --overlay ids).
"""
import argparse
import colorsys
import json
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import charlod  # noqa: E402
import gltfio  # noqa: E402
from measure_textures import read_png  # noqa: E402

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
OUT = os.path.join(ROOT, "build", "assets")
DEST = os.path.join(ROOT, "build", "regions")
REGIONS = ("skin", "hair", "shirt", "pants", "accent", "metal", "fixed")
EDGE = 30          # summed |ΔRGB| between neighbours that counts as a colour break
EDGE_SHARE = 0.5   # share of the boundary that must break for a cut
FLAT_TOL = 12      # max per-channel spread within one row of a uniform (vertical-gradient) cell
AVATR_LABELS = os.path.join(ROOT, "..", "AVATR", "web", "src", "STOPGAP-region-masks.json")


class Img:
    def __init__(self, path=None, w=0, h=0, n=3, rows=None):
        if path:
            self.w, self.h, self.n, self.rows = read_png(path)
        else:
            self.w, self.h, self.n, self.rows = w, h, n, rows

    def px(self, x, y):
        r = self.rows[y]
        return tuple(r[x * self.n: x * self.n + 3])


def _break(a, b):
    return sum(abs(p - q) for p, q in zip(a, b)) > EDGE


def _cuts(img, x0, y0, x1, y1, axis):
    """Positions inside the rect where the colour breaks along most of the boundary (axis 0: columns)."""
    out = []
    if axis == 0:
        for x in range(x0 + 1, x1):
            ys = range(y0, y1, max(1, (y1 - y0) // 64))
            if sum(_break(img.px(x - 1, y), img.px(x, y)) for y in ys) > EDGE_SHARE * len(ys):
                out.append(x)
    else:
        for y in range(y0 + 1, y1):
            xs = range(x0, x1, max(1, (x1 - x0) // 64))
            if sum(_break(img.px(x, y - 1), img.px(x, y)) for x in xs) > EDGE_SHARE * len(xs):
                out.append(y)
    return out


def segment(img, rect=None, axis=0, depth=0):
    """Recursive guillotine cut into cells: split on every full break along one axis, then the other, until none."""
    x0, y0, x1, y1 = rect or (0, 0, img.w, img.h)
    for ax in (axis, 1 - axis):
        cuts = _cuts(img, x0, y0, x1, y1, ax)
        if cuts and depth < 12:
            bounds = [x0 if ax == 0 else y0] + cuts + [x1 if ax == 0 else y1]
            cells = []
            for a, b in zip(bounds, bounds[1:]):
                sub = (a, y0, b, y1) if ax == 0 else (x0, a, x1, b)
                cells += segment(img, sub, 1 - ax, depth + 1)
            return cells
    return [(x0, y0, x1, y1)]


def _overlap(a, b):
    w = min(a[2], b[2]) - max(a[0], b[0])
    h = min(a[3], b[3]) - max(a[1], b[1])
    return w * h if w > 0 and h > 0 else 0


def fit_grid(leaves, size, share=0.95):
    """The atlas's swatch grid: the coarsest unit (w, h) in which more than half of each unit is ONE segmented swatch,
    for `share` of the units. Identical neighbours merge in the cut and thin highlight strips split off (orc raider),
    so the grid is fitted, not read off the cuts. KayKit: 128 x 256 on 1024² (barbarian 128 x 128, monstrosity 64 x
    256). None when nothing fits (decal sheets). Identical swatches carry no grid evidence: the fit needs distinct
    neighbours (every published atlas has them)."""
    W, H = size
    cands = sorted({(w, h) for w in (256, 128, 64, 32) for h in (512, 256, 128, 64) if W % w == 0 and H % h == 0},
                   key=lambda u: -u[0] * u[1])
    for uw, uh in cands:
        units = [(x, y, x + uw, y + uh) for y in range(0, H, uh) for x in range(0, W, uw)]
        good = sum(1 for u in units if max(_overlap(u, l) for l in leaves) > 0.5 * uw * uh)
        if good >= share * len(units):
            return units, (uw, uh)
    return leaves, None


def uniform(img, c, masked=()):
    """A vertical gradient: every row (sampled) nearly one colour. `masked`: painted reserved cells, ignored."""
    x0, y0, x1, y1 = c
    rows = range(y0, y1, max(1, (y1 - y0) // 32))
    bad = 0
    for y in rows:
        cols = [img.px(x, y) for x in range(x0, x1, max(1, (x1 - x0) // 32))
                if not any(a <= x < b and c0 <= y < d for a, c0, b, d in masked)]
        if not cols:
            continue
        if any(max(p[k] for p in cols) - min(p[k] for p in cols) > FLAT_TOL for k in range(3)):
            bad += 1
    return bad <= 0.05 * len(rows)


def region_rule(parts, top):
    """AVATR's STOPGAP heuristic (AVATR/web/scripts/region-cells.py), unchanged: a proposal, never a label."""
    names = " ".join(parts).lower()
    h, l, s = colorsys.rgb_to_hls(*(c / 255 for c in top))
    if l > 0.93 or l < 0.08 or (abs(top[0] - top[1]) < 8 and abs(top[1] - top[2]) < 8 and l > 0.8):
        return "fixed"
    if ("head" in names and len(parts) <= 2) and 0.02 < h < 0.12 and s > 0.35:
        return "skin"
    if s < 0.18 and 0.25 < l < 0.85:
        return "metal"
    if any(k in names for k in ("cape", "cloak", "hood", "body", "chest")) and s > 0.35:
        return "shirt"
    if "leg" in names:
        return "pants"
    return "accent"


def part_slot(name):
    """Part name without the character prefix (Knight_Head → head), for comparing usage across characters."""
    return name.split("_", 1)[-1].lower() if "_" in name else name.lower()


def source_uvs(doc, binary):
    """{part node name: [(u, v)]} from the source GLB (float TEXCOORD_0)."""
    out = {}
    for n in doc["nodes"]:
        if "mesh" not in n:
            continue
        uvs = []
        for p in doc["meshes"][n["mesh"]]["primitives"]:
            if "TEXCOORD_0" in p["attributes"]:
                uvs += gltfio.read_accessor(doc, binary, p["attributes"]["TEXCOORD_0"])
        out[n.get("name", "?")] = uvs
    return out


def painted_cells(doc, size):
    """The reserved cells merge_materials paints, in its order (untextured materials from the bottom-right)."""
    w, h = size
    cells, k = [], 0
    for m in doc.get("materials", []):
        if "baseColorTexture" in m.get("pbrMetallicRoughness", {}):
            continue
        x0, y0 = w - charlod.CELL * (k + 1), h - charlod.CELL
        cells.append((m.get("name"), (x0, y0, x0 + charlod.CELL, y0 + charlod.CELL)))
        k += 1
    return cells


def analyse(cid, cat, source_root):
    a = cat["assets"][cid]
    desc = json.load(open(os.path.join(OUT, a["descriptor"]), encoding="utf-8"))
    merged = [t for t in a["textures"] if ".merged-" in t]
    atlas = merged[0] if merged else a["textures"][0]
    img = Img(os.path.join(OUT, atlas))
    with open(os.path.join(source_root, desc["source"]["file"]), "rb") as f:
        doc, binary = gltfio.read_glb(f.read())
    uvs = source_uvs(doc, binary)
    painted = painted_cells(doc, (img.w, img.h)) if merged else []
    painted_rects = {r for _, r in painted}
    cells = []
    leaves = [c for c in segment(img) if c not in painted_rects]
    units, unit = fit_grid(leaves, (img.w, img.h))
    for c in units:
        x0, y0, x1, y1 = c
        u0, v0, u1, v1 = x0 / img.w, y0 / img.h, x1 / img.w, y1 / img.h
        using = {p: sum(1 for u, v in pts if u0 <= u < u1 and v0 <= v < v1) for p, pts in uvs.items()}
        using = {p: n for p, n in using.items() if n}
        parts_of = sorted((l for l in leaves if _overlap(c, l)), key=lambda l: -_overlap(c, l))
        main = parts_of[0] if parts_of else c
        mx0, mx1 = max(main[0], x0), min(main[2], x1)  # the dominant swatch, clipped to the unit
        cx = (mx0 + mx1) // 2
        top, bottom = img.px(cx, min(y0 + 2, y1 - 1)), img.px(cx, max(y1 - 3, y0))
        sub = [l for l in parts_of[1:] if _overlap(c, l) >= 0.02 * (x1 - x0) * (y1 - y0)]
        clip = lambda l: (max(l[0], x0), max(l[1], y0), min(l[2], x1), min(l[3], y1))  # noqa: E731
        if uniform(img, c, painted_rects):
            kind = "swatch"
        elif all(uniform(img, clip(l), painted_rects) for l in [main] + sub) and len(sub) <= 3:
            kind = "swatch+strips"  # a main gradient plus thin highlight strips (orc raider, skeletons)
        else:
            kind = "decal"  # emblem, face, text: not a gradient; usually `fixed`
        cells.append({"px": [x0, y0, x1, y1], "rect": [round(u0, 5), round(v0, 5), round(u1, 5), round(v1, 5)],
                      "kind": kind, "uniform": kind == "swatch", "top": list(top), "bottom": list(bottom),
                      "sub": [{"px": [max(l[0], x0), max(l[1], y0), min(l[2], x1), min(l[3], y1)],
                               "top": list(img.px((max(l[0], x0) + min(l[2], x1)) // 2, max(l[1], y0) + 2)),
                               "bottom": list(img.px((max(l[0], x0) + min(l[2], x1)) // 2, min(l[3], y1) - 3))}
                              for l in sub],
                      "parts": sorted(using), "uv_vertices": sum(using.values())})
    for name, (x0, y0, x1, y1) in painted:
        cells.append({"px": [x0, y0, x1, y1], "rect": [x0 / img.w, y0 / img.h, x1 / img.w, y1 / img.h], "uniform": True,
                      "top": list(img.px(x0 + 8, y0 + 8)), "bottom": list(img.px(x0 + 8, y0 + 8)),
                      "parts": [], "uv_vertices": 0, "painted": name})
    return {"atlas": atlas, "source_texture": a["textures"][0] if merged else atlas, "size": [img.w, img.h],
            "grid_px": list(unit) if unit else None, "cells": cells}, img


METALLIC = 0.5  # a material samples as `metal` above this metallic factor (AVATR, 2026-11-06)


def material_uvs(doc, binary):
    """{textured material name: (UVs of its primitives, metallic?)}: untextured materials never sample the texture
    (their colour is painted), so they are left out. Metallic = the AUTHORED factor > 0.5, unset counting as glTF's 1
    unless the material is emissive (charlod.material_flags, revision 12)."""
    out = {}
    for mesh in doc["meshes"]:
        for p in mesh["primitives"]:
            if "material" not in p or "TEXCOORD_0" not in p["attributes"]:
                continue
            m = doc["materials"][p["material"]]
            if "baseColorTexture" not in m.get("pbrMetallicRoughness", {}):
                continue
            metallic = charlod.material_flags(m)[1] / 255 > METALLIC
            pts, _ = out.setdefault(m.get("name", f"material_{p['material']}"), ([], metallic))
            pts += gltfio.read_accessor(doc, binary, p["attributes"]["TEXCOORD_0"])
    return out


def character_cells(texture_path, glb):
    """What the publisher needs for `regions` (ASSET_FORMAT §5.2): the swatch grid of the character's SOURCE texture
    (fitted as in `analyse`), each cell's top-left px key and whether the character's UVs sample it, plus the reserved
    cells its merged levels paint. glb: the character's GLB as indexed (float UVs, URI images)."""
    img = Img(texture_path)
    doc, binary = gltfio.read_glb(glb)
    by_mat = material_uvs(doc, binary)
    painted = painted_cells(doc, (img.w, img.h))
    painted_rects = {r for _, r in painted}
    units, unit = fit_grid([c for c in segment(img) if c not in painted_rects], (img.w, img.h))
    cells = []
    for x0, y0, x1, y1 in units:
        u0, v0, u1, v1 = x0 / img.w, y0 / img.h, x1 / img.w, y1 / img.h
        per = {name: sum(1 for u, v in pts if u0 <= u < u1 and v0 <= v < v1) for name, (pts, _) in by_mat.items()}
        per = {k: n for k, n in per.items() if n}
        metal_only = bool(per) and all(by_mat[k][1] for k in per)
        cells.append({"key": f"{x0},{y0}", "px": [x0, y0, x1, y1], "used": sum(per.values()),
                      "materials": per, "metal_only": metal_only})
    return {"size": [img.w, img.h], "grid_px": list(unit) if unit else None, "cells": cells,
            "painted": [{"material": n, "px": list(r)} for n, r in painted]}


def _linear(c):
    c /= 255.0
    return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4


_LIN = [_linear(float(i)) for i in range(256)]


def cell_stats(img, px):
    """Linear-light colour of one cell of the atlas the merged levels sample (revision 15, AVATR's remap
    denominator): `base_lum` = mean Rec. 709 luminance over the whole cell (highlight strips included: they are
    remapped with it); `top` / `bottom` = mean linear RGB of the first and last rows over the central half of the
    cell (the gradient's ends, strips excluded)."""
    x0, y0, x1, y1 = px
    lum, n = 0.0, 0
    for y in range(y0, y1):
        r = img.rows[y]
        for x in range(x0, x1):
            i = x * img.n
            lum += 0.2126 * _LIN[r[i]] + 0.7152 * _LIN[r[i + 1]] + 0.0722 * _LIN[r[i + 2]]
            n += 1
    qa, qb = x0 + (x1 - x0) // 4, x1 - (x1 - x0) // 4

    def row(y):
        r = img.rows[y]
        k = max(1, qb - qa)
        return [round(sum(_LIN[r[x * img.n + c]] for x in range(qa, qb)) / k, 4) for c in range(3)]
    return {"base_lum": round(lum / n, 4), "top": row(y0), "bottom": row(y1 - 1)}


def labelled(cells, labels, has_atlas, atlas=None, keep=()):
    """(published regions block without `atlas`, used cell keys left unlabelled). Cells: character_cells output;
    labels: {"x0,y0": region} for the source texture. Painted cells are `fixed` (only when an atlas is painted).
    atlas: the sampled atlas as an `Img` (adds `base_lum`, `top`, `bottom` per cell, revision 15) or None.
    Metal rule (AVATR, revision 17): a cell sampled only by metallic material(s) is `metal` when unlabelled; a label
    contradicting it is reported in `missing` as "<key> (metal rule: <label>)" unless its key is in `keep`."""
    w, h = cells["size"]
    out, missing = [], []
    for c in cells["cells"]:
        region = labels.get(c["key"])
        if region is None and c.get("metal_only"):
            region = "metal"
        if region is None:
            if c["used"]:
                missing.append(c["key"])
            continue
        if c.get("metal_only") and region != "metal" and c["key"] not in keep:
            missing.append(f"{c['key']} (metal rule: labelled {region}, sampled only by metallic {sorted(c['materials'])})")
        if region not in REGIONS:
            raise ValueError(f"cell {c['key']}: unknown region {region!r}")
        x0, y0, x1, y1 = c["px"]
        out.append({"rect": [round(x0 / w, 6), round(y0 / h, 6), round(x1 / w, 6), round(y1 / h, 6)], "region": region,
                    **(cell_stats(atlas, c["px"]) if atlas else {})})
    if has_atlas:
        for p in cells["painted"]:
            x0, y0, x1, y1 = p["px"]
            out.append({"rect": [round(x0 / w, 6), round(y0 / h, 6), round(x1 / w, 6), round(y1 / h, 6)],
                        "region": "fixed", "painted": p["material"], **(cell_stats(atlas, p["px"]) if atlas else {})})
    return {"grid_px": cells["grid_px"], "cells": out}, missing


def overlay(img, entry, path):
    """The atlas with cell borders: used cells red, unused grey, non-uniform cells yellow."""
    rows = [bytearray(r) for r in img.rows]
    n = img.n

    def put(x, y, rgb):
        if 0 <= x < img.w and 0 <= y < img.h:
            rows[y][x * n: x * n + 3] = bytes(rgb)
    for c in entry["cells"]:
        x0, y0, x1, y1 = c["px"]
        rgb = (255, 220, 0) if not c["uniform"] else (230, 20, 20) if c["uv_vertices"] or c.get("painted") else (120, 120, 120)
        for x in range(x0, x1):
            put(x, y0, rgb)
            put(x, y1 - 1, rgb)
        for y in range(y0, y1):
            put(x0, y, rgb)
            put(x1 - 1, y, rgb)
    with open(path, "wb") as f:
        f.write(charlod._png_write(img.w, img.h, n, rows))


def same_swatch(a, b, tol=30):
    return all(sum(abs(p - q) for p, q in zip(x, y)) <= tol for x, y in ((a["top"], b["top"]), (a["bottom"], b["bottom"])))


def _key(rect):
    return tuple(round(x, 3) for x in rect)


def propose(chars):
    """Region proposals, then the palette-layout check.
    - reviewed: AVATR already labelled this character's cell (its STOPGAP file);
    - transfer: a reviewed character has the SAME swatch (same grid rect, same top/bottom colours) labelled, and every
      reviewed character having it agrees;
    - rule: AVATR's heuristic otherwise; painted cells: fixed."""
    # donors: the reviewed labels of curation/regions.json (per source texture, "x0,y0" keys), on this run's cells
    try:
        raw = json.load(open(os.path.join(ROOT, "curation", "regions.json"), encoding="utf-8"))
    except OSError:
        raw = {}
    labels = {re.sub(r"-\d+\.png$", "", k): v for k, v in raw.items() if not k.startswith("_")}
    donor = {}
    for cid, e in chars.items():
        tex = re.sub(r"-\d+\.png$", "", e["source_texture"])
        if tex in labels:
            donor[cid] = {_key(c["rect"]): {**c, "region": labels[tex][f"{c['px'][0]},{c['px'][1]}"]}
                          for c in e["cells"] if f"{c['px'][0]},{c['px'][1]}" in labels[tex]}
    for cid, e in chars.items():
        for c in e["cells"]:
            if c.get("painted"):
                c["proposal"], c["proposal_from"] = "fixed", "painted (untextured material)"
                continue
            if not c["uv_vertices"]:
                c["proposal"], c["proposal_from"] = None, "unused"
                continue
            k = _key(c["rect"])
            if cid in donor and k in donor[cid]:
                c["proposal"], c["proposal_from"] = donor[cid][k]["region"], "reviewed (curation/regions.json)"
                continue
            match = {did: d[k]["region"] for did, d in donor.items() if k in d and same_swatch(d[k], c)}
            if match and len(set(match.values())) == 1:
                c["proposal"], c["proposal_from"] = next(iter(match.values())), "transfer:" + ",".join(sorted(match))
            else:
                c["proposal"], c["proposal_from"] = region_rule(c["parts"], c["top"]), "rule" + (
                    " (reviewed swatches disagree)" if match else "")
    # palette-layout check: per grid position, does one swatch recur across the characters on that grid?
    on_1024 = {cid: e for cid, e in chars.items() if e["grid_px"] == [128, 256] and e["size"] == [1024, 1024]}
    # one entry per distinct source texture (characters sharing a texture would count one palette twice)
    seen = {}
    for cid in sorted(on_1024):
        seen.setdefault(on_1024[cid]["source_texture"], cid)
    on_1024 = {cid: on_1024[cid] for cid in seen.values()}
    positions = {}
    for cid, e in on_1024.items():
        for c in e["cells"]:
            if not c.get("painted"):
                positions.setdefault(_key(c["rect"]), []).append((cid, c))
    shared, per_pos = 0, []
    for k, lst in sorted(positions.items()):
        best = max(sum(1 for _, c2 in lst if same_swatch(c, c2)) for _, c in lst)
        used = sum(1 for _, c in lst if c["uv_vertices"])
        per_pos.append({"rect": list(k), "characters": len(lst), "modal_swatch_share": round(best / len(lst), 2),
                        "used_by": used})
        shared += best / len(lst) >= 0.8
    return {"textures_on_128x256_grid": len(on_1024), "grids": sorted({(cid, tuple(e["grid_px"] or ())) for cid, e in chars.items()
                                                                   if e["grid_px"] != [128, 256]}),
            "positions": len(per_pos), "positions_with_one_swatch_in_80pct": shared, "per_position": per_pos}


def main(argv=None):
    ap = argparse.ArgumentParser()
    ap.add_argument("--source", default=os.environ.get("KAYKIT_ROOT"), required=os.environ.get("KAYKIT_ROOT") is None)
    ap.add_argument("--overlay", nargs="*", default=[])
    args = ap.parse_args(argv)
    cat = json.load(open(os.path.join(OUT, json.load(open(os.path.join(OUT, "catalogue.json")))["catalogue"])))
    ids = json.load(open(os.path.join(ROOT, "curation", "characters.json"), encoding="utf-8"))["lods"]
    os.makedirs(DEST, exist_ok=True)
    chars, imgs = {}, {}
    for cid in ids:
        chars[cid], imgs[cid] = analyse(cid, cat, args.source)
    check = propose(chars)
    for cid in args.overlay:
        overlay(imgs[cid], chars[cid], os.path.join(DEST, cid + ".png"))
    for e in chars.values():
        e.pop("layout", None)
    out = {"_doc": "Region-cell proposals for AVATR's labelling (08-characters.md §2). rect = [u0, v0, u1, v1] in the "
                   "atlas the merged levels sample (= the lod0 texture's UV space). Labels come back as "
                   "curation/regions.json.", "catalogue": cat["version"], "regions": list(REGIONS),
           "palette_layout": check, "characters": chars}
    with open(os.path.join(DEST, "region-cells.json"), "w", encoding="utf-8") as f:
        json.dump(out, f, indent=1)
    used = [c for e in chars.values() for c in e["cells"] if c["uv_vertices"] or c.get("painted")]
    nonu = [(cid, c["px"]) for cid, e in chars.items() for c in e["cells"] if c["uv_vertices"] and c.get("kind") == "decal"]
    src = {}
    for c in used:
        src[c["proposal_from"].split(":")[0].split(" ")[0]] = src.get(c["proposal_from"].split(":")[0].split(" ")[0], 0) + 1
    print(f"{len(chars)} characters, {sum(len(e['cells']) for e in chars.values())} cells, {len(used)} used; "
          f"used decal cells: {len(nonu)}; proposals by source: {src}")
    print("palette layout:", {k: v for k, v in check.items() if k != "per_position"})
    print("  modal swatch share per row:", [[p["modal_swatch_share"] for p in check["per_position"] if p["rect"][1] == r]
                                           for r in sorted({p["rect"][1] for p in check["per_position"]})])
    print("used decals:", nonu)
    return 0


if __name__ == "__main__":
    sys.exit(main())
