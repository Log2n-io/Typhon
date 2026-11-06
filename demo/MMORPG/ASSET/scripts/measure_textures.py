"""KTX2 vs PNG measurement for the KayKit atlases (doc/design/ASSET/README.md §8 open point).

    python scripts/measure_textures.py --ktx <path to ktx(.exe)> [--limit N] [--out <json>]

For every shared texture of the latest catalogue, encodes it as KTX2 ETC1S (BasisLZ) and KTX2 UASTC + zstd, with full
mip chains, and as smaller PNG-equivalent sizes (512, 256), then decodes each back and measures:
- bytes on the wire (file size; PNG as shipped),
- GPU bytes with mips (PNG = RGBA8; ETC1S -> BC1 opaque or BC7/ASTC with alpha; UASTC -> BC7/ASTC 4x4),
- error vs the original: max and mean absolute error per channel (0-255) at the vertex UVs of every GLB using the
  texture (at most 65 536), bilinear sampled on both images, so a variant is judged where the models sample it, not
  pixel for pixel.
Standard library only; the ktx tool (KTX-Software 4.4) does the encoding, resizing and decoding.
"""

import argparse
import concurrent.futures
import json
import os
import random
import struct
import subprocess
import sys
import tempfile
import zlib

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import asset  # noqa: E402
import gltfio  # noqa: E402


def read_png(path):
    """(width, height, channels, rows) of an 8-bit PNG; rows = list of bytearray, RGBA expanded to `channels`."""
    with open(path, "rb") as f:
        data = f.read()
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        raise ValueError(f"{path}: not a PNG")
    pos, idat, palette, trns = 8, b"", None, None
    while pos < len(data):
        n, kind = struct.unpack(">I4s", data[pos: pos + 8])
        body = data[pos + 8: pos + 8 + n]
        if kind == b"IHDR":
            w, h, depth, ctype, _, _, interlace = struct.unpack(">IIBBBBB", body)
            if depth not in (1, 2, 4, 8, 16) or interlace:
                raise ValueError(f"{path}: depth {depth} interlace {interlace} not supported")
        elif kind == b"PLTE":
            palette = body
        elif kind == b"tRNS":
            trns = body
        elif kind == b"IDAT":
            idat += body
        pos += 12 + n
    bpp = max(1, {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}[ctype] * depth // 8)  # filter unit, bytes
    raw = zlib.decompress(idat)
    stride = (w * {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}[ctype] * depth + 7) // 8
    rows, prev, i = [], bytearray(stride), 0
    for _ in range(h):
        filt = raw[i]
        line = bytearray(raw[i + 1: i + 1 + stride])
        i += 1 + stride
        for x in range(stride):
            a = line[x - bpp] if x >= bpp else 0
            b = prev[x]
            c = prev[x - bpp] if x >= bpp else 0
            if filt == 1:
                line[x] = (line[x] + a) & 255
            elif filt == 2:
                line[x] = (line[x] + b) & 255
            elif filt == 3:
                line[x] = (line[x] + ((a + b) >> 1)) & 255
            elif filt == 4:
                p = a + b - c
                pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
                line[x] = (line[x] + (a if pa <= pb and pa <= pc else b if pb <= pc else c)) & 255
        rows.append(line)
        prev = line
    if depth == 16:  # keep the most significant byte of each sample
        rows = [line[0::2] for line in rows]
    elif depth < 8:  # unpack 1/2/4-bit samples (grey or palette index), MSB first
        mask, per = (1 << depth) - 1, 8 // depth
        scale = 255 // mask if ctype == 0 else 1
        rows = [bytearray(((line[x // per] >> (8 - depth * (x % per + 1))) & mask) * scale for x in range(w))
                for line in rows]
    if ctype == 3:  # palette -> RGB(A)
        has_alpha = trns is not None
        out = []
        for line in rows:
            px = bytearray()
            for idx in line:
                px += palette[idx * 3: idx * 3 + 3]
                if has_alpha:
                    px.append(trns[idx] if idx < len(trns) else 255)
            out.append(px)
        return w, h, 4 if has_alpha else 3, out
    if ctype == 0:
        return w, h, 3, [bytearray(v for g in line for v in (g, g, g)) for line in rows]
    if ctype == 4:
        return w, h, 4, [bytearray(v for k in range(0, len(line), 2) for v in (line[k],) * 3 + (line[k + 1],))
                         for line in rows]
    return w, h, bpp, rows


def sample(img, u, v, ch):
    """Bilinear sample (texel centres, clamp) of channel `ch` at UV (u, v), v down as in glTF."""
    w, h, n, rows = img
    x, y = u * w - 0.5, v * h - 0.5
    x0, y0 = max(0, min(w - 1, int(x // 1))), max(0, min(h - 1, int(y // 1)))
    x1, y1 = min(w - 1, x0 + 1), min(h - 1, y0 + 1)
    fx, fy = min(max(x - x0, 0.0), 1.0), min(max(y - y0, 0.0), 1.0)
    p = lambda xx, yy: rows[yy][xx * n + ch]  # noqa: E731
    top = p(x0, y0) * (1 - fx) + p(x1, y0) * fx
    bot = p(x0, y1) * (1 - fx) + p(x1, y1) * fx
    return top * (1 - fy) + bot * fy


def compare(ref, test, points):
    worst, total, count = 0.0, 0.0, 0
    for u, v in points:
        for ch in range(3):
            d = abs(sample(ref, u, v, ch) - sample(test, u, v, ch))
            worst = max(worst, d)
            total += d
            count += 1
    return round(worst, 1), round(total / count, 3)


def run(cmd):
    r = subprocess.run(cmd, capture_output=True, text=True)
    if r.returncode != 0:
        raise RuntimeError(f"{' '.join(cmd)}\n{r.stdout}{r.stderr}")


def mip_bytes(w, h, bytes_per_px, block=1):
    total = 0
    while True:
        bw, bh = (max(1, -(-w // block)) * block, max(1, -(-h // block)) * block) if block > 1 else (w, h)
        total += bw * bh * bytes_per_px
        if w == 1 and h == 1:
            return int(total)
        w, h = max(1, w // 2), max(1, h // 2)


def measure(ktx, png_path, tmp, points):
    ref = read_png(png_path)
    w, h, n, _ = ref
    alpha = n == 4 and any(line[k] != 255 for line in ref[3] for k in range(3, len(line), 4))
    fmt = "R8G8B8A8_SRGB" if n == 4 else "R8G8B8_SRGB"
    out = {"width": w, "height": h, "alpha": alpha, "png_bytes": os.path.getsize(png_path),
           "png_gpu": mip_bytes(w, h, 4)}
    codecs = {
        "rgba8": [],  # what a PNG becomes on the GPU; its wire size is measured as a re-encoded PNG below
        "etc1s": ["--encode", "basis-lz", "--qlevel", "128"],
        "uastc": ["--encode", "uastc", "--uastc-quality", "2", "--zstd", "18"],
    }
    for size in (0, 512, 256, 128):
        if size and w <= size and h <= size:
            continue
        sw, sh = (w, h) if not size else (max(4, 4 * round(w * size / max(w, h) / 4)),
                                          max(4, 4 * round(h * size / max(w, h) / 4)))
        for codec, opts in codecs.items():
            name = f"{codec}_{size or 'full'}"
            k = os.path.join(tmp, f"{name}.ktx2")
            resize = [] if not size else ["--width", str(sw), "--height", str(sh)]
            run([ktx, "create", "--format", fmt, "--generate-mipmap", *resize, *opts, png_path, k])
            back = os.path.join(tmp, f"{name}.png")
            run([ktx, "extract", *(["--transcode", "rgba8"] if opts else []), k, back])
            err = compare(ref, read_png(back), points)
            bpp = {"rgba8": 4, "etc1s": 1 if alpha else 0.5, "uastc": 1}[codec]
            wire = out["png_bytes"] if codec == "rgba8" and not size else (
                png_bytes(read_png(back)) if codec == "rgba8" else os.path.getsize(k))
            out[name] = {"width": sw, "height": sh, "bytes": wire, "gpu": mip_bytes(sw, sh, bpp, 1 if codec == "rgba8" else 4),
                         "max_err": err[0], "mean_err": err[1]}
    return out


def png_bytes(img):
    """Size of a straightforward PNG (filter 0 rows, zlib level 9) of the image: the wire size of a resized PNG."""
    w, h, n, rows = img
    raw = b"".join(b"\0" + bytes(r) for r in rows)
    return 8 + 25 + 12 + len(zlib.compress(raw, 9)) + 12


def uv_points(cat, tex_id, rnd, cap=65536):
    """The distinct vertex UVs of every published GLB naming this texture: where the models really sample it.
    glTF UVs wrap; KayKit's stay in [0, 1], anything outside is clamped (and counted in no result)."""
    file = cat["textures"][tex_id]["file"]
    seen = set()
    for a in cat["assets"].values():
        if file in a["textures"]:
            with open(os.path.join(asset.OUT, a["glb"]), "rb") as f:
                doc, binary = gltfio.read_glb(f.read())
            for u, v in gltfio.texcoords(doc, binary):
                seen.add((round(min(max(u, 0.0), 1.0), 5), round(min(max(v, 0.0), 1.0), 5)))
    pts = sorted(seen)
    return pts if len(pts) <= cap else rnd.sample(pts, cap)


POLICY_MAX_ERR = 4.0  # 01-texture-format.md: smallest size whose worst error at the model UVs is <= 4/255


def policy_size(result, codec="uastc"):
    """The size label ('128' … 'full') the policy picks for one texture's level-0 results."""
    for s in ("128", "256", "512", "full"):
        x = result.get(f"{codec}_{s}")
        if x and x["max_err"] <= POLICY_MAX_ERR:
            return s
    return "full"


def mip_errors(ktx, png_path, tmp, points, size, codec):
    """Error of every mip level of a variant against the ORIGINAL level 0, at the model UVs: what the asset looks like
    at a distance versus its true colour. [{level, width, mean_err, p95_err, max_err}]"""
    ref = read_png(png_path)
    w, h, n, _ = ref
    fmt = "R8G8B8A8_SRGB" if n == 4 else "R8G8B8_SRGB"
    opts = {"rgba8": [], "uastc": ["--encode", "uastc", "--uastc-quality", "2", "--zstd", "18"]}[codec]
    resize = []
    if size != "full":
        s = int(size)
        resize = ["--width", str(max(4, 4 * round(w * s / max(w, h) / 4))),
                  "--height", str(max(4, 4 * round(h * s / max(w, h) / 4)))]
    k = os.path.join(tmp, "m.ktx2")
    run([ktx, "create", "--format", fmt, "--generate-mipmap", *resize, *opts, png_path, k])
    out_dir = os.path.join(tmp, "levels")
    run([ktx, "extract", *(["--transcode", "rgba8"] if opts else []), "--level", "all", k, out_dir])
    levels = []
    for level in range(16):
        f = os.path.join(out_dir, f"output_level{level}.png")
        if not os.path.exists(f):
            break
        img = read_png(f)
        errs = sorted(max(abs(sample(ref, u, v, ch) - sample(img, u, v, ch)) for ch in range(3)) for u, v in points)
        levels.append({"level": level, "width": img[0], "mean_err": round(sum(errs) / len(errs), 2),
                       "p95_err": round(errs[int(0.95 * (len(errs) - 1))], 1), "max_err": round(errs[-1], 1)})
    return levels


def _mips(job):
    ktx, tex_id, path, points, size = job
    try:
        with tempfile.TemporaryDirectory() as tmp:
            return tex_id, {"size": size, "uastc": mip_errors(ktx, path, tmp, points, size, "uastc"),
                            "rgba8_full": mip_errors(ktx, path, tmp, points, "full", "rgba8")}
    except Exception as ex:
        return tex_id, {"error": str(ex)[:500]}


FLAT_TOL = 3  # 0-255: a face whose texels differ by no more than this samples one flat colour


def face_flatness(png_path, glb_paths):
    """How many triangles sample ONE flat colour: the level-0 texture at the 3 vertex UVs and the centroid differs by
    at most FLAT_TOL per channel. A palette atlas (each face inside one flat block) has ~all faces flat; capping its
    mip chain cannot alias, since anywhere in the block is the block colour."""
    img = read_png(png_path)
    faces = flat = 0
    for glb in glb_paths:
        with open(glb, "rb") as f:
            doc, binary = gltfio.read_glb(f.read())
        for mesh in doc.get("meshes", []):
            for prim in mesh["primitives"]:
                if "TEXCOORD_0" not in prim["attributes"] or prim.get("mode", 4) != 4:
                    continue
                uv = gltfio.read_accessor(doc, binary, prim["attributes"]["TEXCOORD_0"])
                idx = [i[0] for i in gltfio.read_accessor(doc, binary, prim["indices"])] if "indices" in prim \
                    else list(range(len(uv)))
                for t in range(0, len(idx) - 2, 3):
                    pts = [uv[idx[t]], uv[idx[t + 1]], uv[idx[t + 2]]]
                    pts.append(tuple(sum(p[k] for p in pts) / 3 for k in range(2)))
                    pts = [(min(max(u, 0.0), 1.0), min(max(v, 0.0), 1.0)) for u, v in pts]
                    cols = [[sample(img, u, v, ch) for ch in range(3)] for u, v in pts]
                    faces += 1
                    if all(max(c[ch] for c in cols) - min(c[ch] for c in cols) <= FLAT_TOL for ch in range(3)):
                        flat += 1
    return faces, flat


def _classes(job):
    tex_id, png, glbs = job
    try:
        faces, flat = face_flatness(png, glbs)
        return tex_id, {"faces": faces, "flat": flat, "flat_ratio": round(flat / faces, 4) if faces else None}
    except Exception as ex:
        return tex_id, {"error": str(ex)[:300]}


def main_classes(args, cat):
    jobs = []
    for tex_id in sorted(cat["textures"])[: args.limit or None]:
        file = cat["textures"][tex_id]["file"]
        glbs = [os.path.join(asset.OUT, a["glb"]) for a in cat["assets"].values() if file in a["textures"]]
        jobs.append((tex_id, os.path.join(asset.OUT, file), glbs))
    results = {}
    with concurrent.futures.ProcessPoolExecutor(max_workers=args.jobs) as pool:
        for n, (tex_id, r) in enumerate(pool.map(_classes, jobs), 1):
            results[tex_id] = r
            print(f"[{n}/{len(jobs)}] {tex_id} {r}", flush=True)
    out = args.out.replace(".json", "-classes.json")
    with open(out, "w", encoding="utf-8") as f:
        json.dump(dict(sorted(results.items())), f, indent=1)
    print(f"wrote {out}")


def _one(job):
    ktx, tex_id, path, points, used_by = job
    try:
        with tempfile.TemporaryDirectory() as tmp:
            r = measure(ktx, path, tmp, points)
    except Exception as ex:  # one bad texture must not lose the other 146 results
        return tex_id, {"error": str(ex)[:500]}
    r["uv_points"] = len(points)
    r["used_by"] = used_by
    return tex_id, r


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--ktx", required=True)
    ap.add_argument("--limit", type=int, default=0)
    ap.add_argument("--jobs", type=int, default=8)
    ap.add_argument("--classes", action="store_true",
                    help="per-texture share of triangles that sample one flat colour (palette vs detailed)")
    ap.add_argument("--mips", action="store_true",
                    help="per-mip-level error of the policy variant (needs the level-0 results in --out first)")
    ap.add_argument("--out", default=os.path.join(asset.ROOT, "build", "texture-measure.json"))
    args = ap.parse_args()
    cat = asset.latest_catalogue()
    rnd = random.Random(1)
    if args.mips:
        return main_mips(args, cat, rnd)
    if args.classes:
        return main_classes(args, cat)
    results = {}
    ids = sorted(cat["textures"])[: args.limit or None]
    jobs = []
    for tex_id in ids:
        file = cat["textures"][tex_id]["file"]
        used_by = sum(1 for a in cat["assets"].values() if file in a["textures"])
        jobs.append((args.ktx, tex_id, os.path.join(asset.OUT, file), uv_points(cat, tex_id, rnd), used_by))
    # Processes, not threads: the error sampling is pure Python.
    with concurrent.futures.ProcessPoolExecutor(max_workers=args.jobs) as pool:
        for n, (tex_id, r) in enumerate(pool.map(_one, jobs), 1):
            results[tex_id] = r
            print(f"[{n}/{len(jobs)}] {tex_id}", flush=True)
    results = dict(sorted(results.items()))
    with open(args.out, "w", encoding="utf-8") as f:
        json.dump(results, f, indent=1)
    print(f"wrote {args.out}")


def main_mips(args, cat, rnd):
    with open(args.out, encoding="utf-8") as f:
        level0 = json.load(f)
    jobs = []
    for tex_id, r in sorted(level0.items())[: args.limit or None]:
        if "error" in r:
            continue
        pts = uv_points(cat, tex_id, rnd, cap=8192)
        jobs.append((args.ktx, tex_id, os.path.join(asset.OUT, cat["textures"][tex_id]["file"]), pts, policy_size(r)))
    results = {}
    with concurrent.futures.ProcessPoolExecutor(max_workers=args.jobs) as pool:
        for n, (tex_id, r) in enumerate(pool.map(_mips, jobs), 1):
            results[tex_id] = r
            print(f"[{n}/{len(jobs)}] {tex_id}", flush=True)
    out = args.out.replace(".json", "-mips.json")
    with open(out, "w", encoding="utf-8") as f:
        json.dump(dict(sorted(results.items())), f, indent=1)
    print(f"wrote {out}")


if __name__ == "__main__":
    main()
