"""LOD measurement for curated scatter props (TERRA item 5): triangles and bytes per level, error in metres, switch distance.

    python scripts/measure_lods.py --gltfpack <gltfpack(.exe)> [--classes tree,rock,bush,grass] [--out <json>]

One colour variant per model (color1: the variants share geometry). For each model: LOD0 = the GLB as published, then
gltfpack (meshoptimizer 1.3) with meshopt compression and quantization (`-c`), and simplified levels with
`-si 0 -se E -sp` (as far as an error bound E allows, across UV seams). meshoptimizer's E is relative to the mesh's
largest extent, so error_m = E × max(size x, y, z). Switch distance for a ~1 px error on a 1080 p screen with a 60°
vertical FOV: d = error_m × 935.
"""

import argparse
import json
import os
import statistics
import subprocess
import sys
import tempfile

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import asset  # noqa: E402
import gltfio  # noqa: E402

ERRORS = [0.01, 0.02, 0.05, 0.1, 0.2]
FOCAL_PX = 540 / 0.57735  # 1080 p, 60° vertical FOV: half-height / tan(30°)


def tris(path):
    with open(path, "rb") as f:
        doc, _ = gltfio.read_glb(f.read())
    return gltfio.stats(doc)["triangles"]


def measure(gltfpack, glb, extent, tmp):
    src = os.path.join(asset.OUT, glb)
    out = {"lod0": {"triangles": tris(src), "bytes_raw": os.path.getsize(src)}}
    packed = os.path.join(tmp, "l0.glb")
    subprocess.run([gltfpack, "-i", src, "-o", packed, "-c", "-tr"], check=True, capture_output=True)
    out["lod0"]["bytes_packed"] = os.path.getsize(packed)
    levels = []
    for e in ERRORS:
        dst = os.path.join(tmp, f"l_{e}.glb")
        subprocess.run([gltfpack, "-i", src, "-o", dst, "-c", "-tr", "-si", "0", "-se", str(e), "-sp"], check=True,
                       capture_output=True)
        err_m = e * extent
        levels.append({"E": e, "error_m": round(err_m, 3), "triangles": tris(dst), "bytes": os.path.getsize(dst),
                       "switch_m": round(err_m * FOCAL_PX, 1)})
    out["levels"] = levels
    return out


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--gltfpack", required=True)
    ap.add_argument("--classes", default="tree,rock,bush,grass")
    ap.add_argument("--out", default=os.path.join(asset.ROOT, "build", "lod-measure.json"))
    args = ap.parse_args()
    cat = asset.latest_catalogue()
    results = {}
    for cls in args.classes.split(","):
        ids = [i for i, a in sorted(cat["assets"].items())
               if f"class:{cls}" in a["tags"] and "use:scatter" in a["tags"] and "variant:color1" in a["tags"]]
        for i in ids:
            a = cat["assets"][i]
            b = a["bounds"]
            extent = max(b[1][k] - b[0][k] for k in range(3))
            with tempfile.TemporaryDirectory() as tmp:
                r = measure(args.gltfpack, a["glb"], extent, tmp)
            r.update({"class": cls, "height_m": round(b[1][1] - b[0][1], 2), "extent_m": round(extent, 2),
                      "shape": next((t[6:] for t in a["tags"] if t.startswith("shape:")), None)})
            results[i] = r
        print(f"{cls}: {len(ids)} models", flush=True)
    with open(args.out, "w", encoding="utf-8") as f:
        json.dump(results, f, indent=1)
    for cls in args.classes.split(","):
        rs = [r for r in results.values() if r["class"] == cls]
        if not rs:
            continue
        print(f"\n{cls} ({len(rs)} models): LOD0 tris median {statistics.median(r['lod0']['triangles'] for r in rs)}, "
              f"raw {statistics.median(r['lod0']['bytes_raw'] for r in rs)} B, packed "
              f"{statistics.median(r['lod0']['bytes_packed'] for r in rs)} B")
        for k, e in enumerate(ERRORS):
            print(f"  E={e:<5} error_m med {statistics.median(r['levels'][k]['error_m'] for r in rs):6.3f}  "
                  f"tris med {statistics.median(r['levels'][k]['triangles'] for r in rs):6.0f} "
                  f"(ratio {statistics.median(r['levels'][k]['triangles'] / r['lod0']['triangles'] for r in rs):.2f})  "
                  f"bytes med {statistics.median(r['levels'][k]['bytes'] for r in rs):6.0f}  "
                  f"switch med {statistics.median(r['levels'][k]['switch_m'] for r in rs):6.1f} m")
    print(f"wrote {args.out}")


if __name__ == "__main__":
    main()
