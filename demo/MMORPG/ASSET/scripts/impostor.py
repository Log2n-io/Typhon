"""Impostor atlas post-processing (doc/design/ASSET/05-impostors.md): colour dilation, alpha-coverage-preserving mips,
KTX2 encoding. Standard library only; images are lists of rows of [r, g, b, a] floats in 0..1.

Mip chain: each level is a 2x2 box filter of the previous one with colour averaged by alpha (premultiplied, so
transparent texels do not darken the edges), then, PER VIEW CELL, alpha is scaled so the share of texels with alpha >=
0.5 stays the share level 0 had in that cell (alpha-coverage preservation): cut-out foliage keeps its density at a
distance instead of thinning out. Levels below one texel per cell mix cells and are plain averages.
"""

import os
import struct
import subprocess
import zlib

CUTOFF = 0.5


def read_png_rgba(path):
    """RGBA float image from an 8-bit RGB/RGBA PNG."""
    import measure_textures  # its PNG reader handles filters and colour types
    w, h, n, rows = measure_textures.read_png(path)
    out = []
    for line in rows:
        px = []
        for x in range(w):
            r, g, b = line[x * n] / 255, line[x * n + 1] / 255, line[x * n + 2] / 255
            a = line[x * n + 3] / 255 if n == 4 else 1.0
            px.append([r, g, b, a])
        out.append(px)
    return out


def write_png_rgba(img, path):
    h, w = len(img), len(img[0])
    raw = bytearray()
    for row in img:
        raw.append(0)
        for r, g, b, a in row:
            raw += bytes((round(min(max(r, 0), 1) * 255), round(min(max(g, 0), 1) * 255),
                          round(min(max(b, 0), 1) * 255), round(min(max(a, 0), 1) * 255)))

    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data) & 0xFFFFFFFF)

    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0))
    png += chunk(b"IDAT", zlib.compress(bytes(raw), 9)) + chunk(b"IEND", b"")
    with open(path, "wb") as f:
        f.write(png)


def dilate(img, passes=None):
    """Give every transparent texel the colour of its nearest opaque ones (alpha untouched): a multi-source flood fill,
    ring by ring, the average of the already-filled 8-neighbours. `passes` limits the rings (None = until every texel is
    filled). Revision 40: the whole image, at EVERY mip level (it was 4 rings at level 0 only: deeper transparent
    texels kept the renderer's black and lower mips pulled it into foliage edges, TERRA's dark speckles at distance)."""
    h, w = len(img), len(img[0])
    filled = [[img[y][x][3] > 0 for x in range(w)] for y in range(h)]
    frontier = [(y, x) for y in range(h) for x in range(w) if not filled[y][x]
                and any(0 <= y + dy < h and 0 <= x + dx < w and filled[y + dy][x + dx]
                        for dy in (-1, 0, 1) for dx in (-1, 0, 1))]
    if not any(filled[y][x] for y in range(h) for x in range(w)):
        return img
    ring = 0
    while frontier and (passes is None or ring < passes):
        updates = []
        for y, x in frontier:
            acc, n = [0.0, 0.0, 0.0], 0
            for dy in (-1, 0, 1):
                for dx in (-1, 0, 1):
                    yy, xx = y + dy, x + dx
                    if 0 <= yy < h and 0 <= xx < w and filled[yy][xx]:
                        for c in range(3):
                            acc[c] += img[yy][xx][c]
                        n += 1
            if n:
                updates.append((y, x, [v / n for v in acc]))
        nxt = set()
        for y, x, rgb in updates:
            img[y][x][:3] = rgb
            filled[y][x] = True
        for y, x, _ in updates:
            for dy in (-1, 0, 1):
                for dx in (-1, 0, 1):
                    yy, xx = y + dy, x + dx
                    if 0 <= yy < h and 0 <= xx < w and not filled[yy][xx]:
                        nxt.add((yy, xx))
        frontier = sorted(nxt)
        ring += 1
    return img


def downsample(img):
    """2x2 box filter, colour weighted by alpha. Odd sizes clamp the last row/column."""
    h, w = len(img), len(img[0])
    nh, nw = max(1, h // 2), max(1, w // 2)
    out = []
    for y in range(nh):
        row = []
        for x in range(nw):
            texels = [img[min(2 * y + dy, h - 1)][min(2 * x + dx, w - 1)] for dy in (0, 1) for dx in (0, 1)]
            a = sum(t[3] for t in texels) / 4
            if a > 0:
                rgb = [sum(t[c] * t[3] for t in texels) / (4 * a) for c in range(3)]
            else:
                rgb = [sum(t[c] for t in texels) / 4 for c in range(3)]
            row.append(rgb + [a])
        out.append(row)
    return out


def coverage(img, y0, y1, x0, x1, scale=1.0):
    n = (y1 - y0) * (x1 - x0)
    return sum(1 for y in range(y0, y1) for x in range(x0, x1) if img[y][x][3] * scale >= CUTOFF) / n if n else 0.0


def preserve_coverage(img, target, y0, y1, x0, x1):
    """Scale alpha in the cell so its coverage (share of texels with alpha >= CUTOFF) is as close as possible to target."""
    lo, hi = 0.0, 8.0
    for _ in range(20):
        mid = (lo + hi) / 2
        if coverage(img, y0, y1, x0, x1, mid) < target:
            lo = mid
        else:
            hi = mid
    s = hi
    for y in range(y0, y1):
        for x in range(x0, x1):
            img[y][x][3] = min(1.0, img[y][x][3] * s)


def mip_chain(img, cols, rows, preserve=True):
    """All levels down to 1x1, alpha coverage preserved per view cell while a cell is at least 1 texel."""
    h, w = len(img), len(img[0])
    targets = [[coverage(img, r * h // rows, (r + 1) * h // rows, c * w // cols, (c + 1) * w // cols)
                for c in range(cols)] for r in range(rows)]
    levels = [img]
    while len(levels[-1]) > 1 or len(levels[-1][0]) > 1:
        nxt = downsample(levels[-1])
        lh, lw = len(nxt), len(nxt[0])
        if preserve and lh >= rows and lw >= cols:
            for r in range(rows):
                for c in range(cols):
                    preserve_coverage(nxt, targets[r][c], r * lh // rows, (r + 1) * lh // rows,
                                      c * lw // cols, (c + 1) * lw // cols)
        levels.append(dilate(nxt))  # revision 40: re-fill the transparent texels the box filter averaged with black
    return levels


def encode_ktx2(ktx, levels, out_path, srgb, tmp):
    """KTX2 UASTC + zstd from explicit mip levels (ktx create, one input file per level)."""
    files = []
    for k, lvl in enumerate(levels):
        f = os.path.join(tmp, f"lvl{k}.png")
        write_png_rgba(lvl, f)
        files.append(f)
    fmt = "R8G8B8A8_SRGB" if srgb else "R8G8B8A8_UNORM"
    tf = [] if srgb else ["--assign-tf", "linear"]
    subprocess.run([ktx, "create", "--format", fmt, *tf, "--levels", str(len(levels)), "--encode", "uastc",
                    "--uastc-quality", "2", "--zstd", "18", *files, out_path], check=True, capture_output=True)
