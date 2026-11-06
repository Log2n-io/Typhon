# Region-cell analyser for the STOPGAP region masks (README §3, §8; agreed with mmo-main: one STOPGAP file, delivered to
# ASSET as a curation input, deleted when ASSET publishes `regions`).
#
# For each character: the embedded atlas is cut into its gradient cells (KayKit: 128 x 256 px cells on a 1024² atlas,
# found by scanning for colour discontinuities, not assumed), each cell gets its top/bottom colour and the mesh parts
# whose UVs sample it (from the GLB's TEXCOORD_0 per primitive), and a proposed region from rules on part names and
# colour. The proposal is reviewed by eye (recolour screenshots) and corrected in OVERRIDES below before writing.
#
# Usage: python3 scripts/region-cells.py kk.adv.knight kk.adv.rogue kk.skeletons.skeleton_warrior
# Writes: src/STOPGAP-region-masks.json  (needs asset serve on 5300; PIL)
import colorsys
import io
import json
import struct
import sys
import urllib.request
from PIL import Image

BASE = "http://127.0.0.1:5300/"
REGIONS = ("skin", "hair", "shirt", "pants", "accent", "metal", "fixed")

# Reviewed corrections, keyed by character then "col,row" of the cell's top-left grid position.
OVERRIDES: dict[str, dict[str, str]] = {
    # reviewed 2026-11-06 against the gallery and recolour screenshots
    "kk.adv.knight": {"1,0": "hair", "2,0": "fixed", "6,0": "pants", "0,1": "shirt", "1,1": "fixed"},
    "kk.adv.rogue": {"0,0": "skin", "1,0": "hair", "2,0": "fixed", "5,0": "accent", "6,0": "accent",
                     "0,1": "shirt", "1,1": "shirt", "7,1": "pants", "3,2": "pants", "7,2": "accent"},
    "kk.skeletons.skeleton_warrior": {"2,0": "fixed", "6,0": "accent", "7,0": "pants", "1,1": "skin",
                                      "2,2": "shirt", "6,2": "metal", "7,4": "fixed"},
}


def get_json(name):
    return json.load(urllib.request.urlopen(BASE + name))


def glb_parts(raw):
    jl = struct.unpack_from("<I", raw, 12)[0]
    j = json.loads(raw[20:20 + jl])
    off = 20 + jl + 8
    def acc(i):
        a = j["accessors"][i]
        bv = j["bufferViews"][a["bufferView"]]
        n = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4}[a["type"]]
        o = off + bv.get("byteOffset", 0) + a.get("byteOffset", 0)
        stride = bv.get("byteStride", 4 * n)
        return [struct.unpack_from("<" + "f" * n, raw, o + k * stride) for k in range(a["count"])]
    image = None
    if j.get("images"):
        bv = j["bufferViews"][j["images"][0]["bufferView"]]
        image = Image.open(io.BytesIO(raw[off + bv.get("byteOffset", 0): off + bv.get("byteOffset", 0) + bv["byteLength"]])).convert("RGB")
    parts = {}
    for node in j["nodes"]:
        if "mesh" not in node:
            continue
        uvs = []
        for prim in j["meshes"][node["mesh"]]["primitives"]:
            if "TEXCOORD_0" in prim["attributes"]:
                uvs += acc(prim["attributes"]["TEXCOORD_0"])
        parts[node.get("name", "?")] = uvs
    return image, parts


def cut_axis(img, axis, n_max):
    """Cell boundaries along one axis: positions where the colour jumps between neighbouring columns/rows."""
    w, h = img.size
    px = img.load()
    length = w if axis == 0 else h
    cuts = [0]
    for i in range(1, length):
        diff = 0
        samples = 32
        for s in range(samples):
            t = int((s + 0.5) * (h if axis == 0 else w) / samples)
            a = px[i - 1, t] if axis == 0 else px[t, i - 1]
            b = px[i, t] if axis == 0 else px[t, i]
            diff += sum(abs(x - y) for x, y in zip(a, b))
        if diff / samples > 24:
            cuts.append(i)
    cuts.append(length)
    # keep boundaries on a coarse grid (cells are >= 64 px): drop jitter
    return [c for k, c in enumerate(cuts) if k == 0 or c - cuts[k - 1] >= 64 or c == length]


def region_for(parts_using, top, bottom):
    names = " ".join(parts_using).lower()
    h, l, s = colorsys.rgb_to_hls(*(c / 255 for c in top))
    if l > 0.93 or l < 0.08 or (abs(top[0] - top[1]) < 8 and abs(top[1] - top[2]) < 8 and l > 0.8):
        return "fixed"  # eyes, outlines, white/black details
    if ("head" in names and len(parts_using) <= 2) and 0.02 < h < 0.12 and s > 0.35:
        return "skin"
    if s < 0.18 and 0.25 < l < 0.85:
        return "metal"
    if any(k in names for k in ("cape", "cloak", "hood", "body", "chest")) and s > 0.35:
        return "shirt"
    if any(k in names for k in ("leg",)):
        return "pants"
    return "accent"


def main(ids):
    cat = get_json(get_json("catalogue.json")["catalogue"])
    out = {"_STOPGAP": "Hand-reviewed region cells for 3 characters, until ASSET publishes `regions` (A4). Delete this file then.",
           "regions": list(REGIONS), "characters": {}}
    for cid in ids:
        raw = urllib.request.urlopen(BASE + cat["assets"][cid]["glb"]).read()
        img, parts = glb_parts(raw)
        w, h = img.size
        xs, ys = cut_axis(img, 0, 16), cut_axis(img, 1, 8)
        px = img.load()
        cells = []
        for yi in range(len(ys) - 1):
            for xi in range(len(xs) - 1):
                x0, x1, y0, y1 = xs[xi], xs[xi + 1], ys[yi], ys[yi + 1]
                top = px[(x0 + x1) // 2, y0 + 2]
                bottom = px[(x0 + x1) // 2, y1 - 3]
                u0, u1, v0, v1 = x0 / w, x1 / w, y0 / h, y1 / h
                using = sorted(p for p, uvs in parts.items() if any(u0 <= u < u1 and v0 <= v < v1 for u, v in uvs))
                key = f"{xi},{yi}"
                region = OVERRIDES.get(cid, {}).get(key) or region_for(using, top, bottom)
                cells.append({"cell": key, "rect": [round(u0, 5), round(v0, 5), round(u1, 5), round(v1, 5)], "region": region,
                              "top": list(top), "bottom": list(bottom), "parts": using})
        out["characters"][cid] = {"atlas": "embedded image 0", "size": [w, h], "cells": cells}
        print(cid, f"{len(xs) - 1}x{len(ys) - 1} grid,", {r: sum(1 for c in cells if c["region"] == r) for r in REGIONS})
        for c in cells:
            if c["parts"]:
                print("  ", c["cell"], c["region"].ljust(6), c["top"], "->", c["bottom"], ",".join(p.split("_", 1)[-1] for p in c["parts"]))
    with open("src/STOPGAP-region-masks.json", "w", encoding="utf-8") as f:
        json.dump(out, f, indent=1)


if __name__ == "__main__":
    main(sys.argv[1:] or ["kk.adv.knight", "kk.adv.rogue", "kk.skeletons.skeleton_warrior"])
