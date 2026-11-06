"""Labelling aid for characters ASSET has not published `regions` for yet.

Reads ASSET's proposals (ASSET/build/regions/region-cells.json), applies AVATR's corrections (scripts/region-labels.json:
{"<source texture>": {"<x0>,<y0>": "<region>"}}), and writes:
  - public/region-proposals.json: the lab's `?regions=proposal` table (characters without published regions);
  - ../generated/curation-regions-new.json: the hand-back to ASSET (same format as the labels file, every cell).
Usage: python3 scripts/region-proposals.py <character id> ...
"""
import json, os, sys

HERE = os.path.dirname(os.path.abspath(__file__))
SRC = os.path.join(HERE, "..", "..", "..", "ASSET", "build", "regions", "region-cells.json")
LABELS = os.path.join(HERE, "region-labels.json")

def lin(c):
    x = c / 255
    return x / 12.92 if x <= 0.04045 else ((x + 0.055) / 1.055) ** 2.4

def lum(rgb):
    return 0.2126 * lin(rgb[0]) + 0.7152 * lin(rgb[1]) + 0.0722 * lin(rgb[2])

ids = sys.argv[1:]
src = json.load(open(SRC, encoding="utf-8"))["characters"]
labels = json.load(open(LABELS, encoding="utf-8")) if os.path.exists(LABELS) else {}
table, handback = {}, {}
for cid in ids:
    ch = src[cid]
    tex = ch["source_texture"]
    fix = labels.get(tex, {})
    cells = []
    for c in ch["cells"]:
        key = f'{c["px"][0]},{c["px"][1]}'
        region = fix.get(key, c.get("label") or c.get("proposal") or "fixed")
        handback.setdefault(tex, {})[key] = region
        cells.append({"rect": c["rect"], "region": region, "base": max(1e-3, (lum(c["top"]) + lum(c["bottom"])) / 2),
                      "key": key, "uv_vertices": c.get("uv_vertices", 0), "parts": c.get("parts", [])})
    table[cid] = {"cells": cells}
json.dump({"characters": table}, open(os.path.join(HERE, "..", "public", "region-proposals.json"), "w"), indent=1)
json.dump(handback, open(os.path.join(HERE, "..", "..", "generated", "curation-regions-new.json"), "w"), indent=1, sort_keys=True)
for cid, t in table.items():
    print(cid)
    for c in t["cells"]:
        if c["uv_vertices"]:
            print(f'   {c["key"]:>9} {c["region"]:<7} v={c["uv_vertices"]:<5} {",".join(c["parts"])}')
