"""Colour semantics of colour variants (revision 31, TERRA): `hue:` and `lightness:` tags measured from the atlas.

Per curated colour variant, the dominant colour = the atlas texel cell carrying the most triangle area under the
asset's UVs (KHR_texture_transform applied). Its hue is bucketed; the published `hue` of a colour COLUMN (colorN) is the
majority bucket over every model of the pack and class group (vegetation or rock), so color5 is one meaning across a
pack; `lightness` is the asset's own. Rocks use mineral names (grey, warm_grey, blue_grey, tan, red_brown, sand).
"""
import colorsys
import collections

import gltfio

VEG_BUCKETS = ((15, "red"), (32, "autumn_orange"), (50, "autumn_yellow"), (100, "yellow_green"), (150, "green"),
               (170, "emerald"), (210, "blue_green"), (345, "purple"), (361, "red"))


def dominant_colour(doc, binary, png):
    """(r, g, b) of the 8 px atlas cell with the most triangle area. png = (w, h, n, rows)."""
    w, h, n, rows = png
    area = collections.Counter()
    for m in doc.get("meshes", []):
        for p in m["primitives"]:
            if "TEXCOORD_0" not in p["attributes"]:
                continue
            mat = doc["materials"][p.get("material", 0)] if doc.get("materials") else {}
            tt = mat.get("pbrMetallicRoughness", {}).get("baseColorTexture", {}).get("extensions", {}).get("KHR_texture_transform", {})
            off, sc = tt.get("offset", [0, 0]), tt.get("scale", [1, 1])
            pos = gltfio.read_accessor(doc, binary, p["attributes"]["POSITION"])
            uv = gltfio.read_accessor(doc, binary, p["attributes"]["TEXCOORD_0"])
            idx = [i[0] for i in gltfio.read_accessor(doc, binary, p["indices"])] if "indices" in p else list(range(len(pos)))
            for t in range(0, len(idx) - 2, 3):
                a, b, c = (pos[i] for i in idx[t:t + 3])
                u1 = [b[k] - a[k] for k in range(3)]
                v1 = [c[k] - a[k] for k in range(3)]
                cr = [u1[1] * v1[2] - u1[2] * v1[1], u1[2] * v1[0] - u1[0] * v1[2], u1[0] * v1[1] - u1[1] * v1[0]]
                ar = 0.5 * (cr[0] ** 2 + cr[1] ** 2 + cr[2] ** 2) ** 0.5
                u = sum(uv[i][0] for i in idx[t:t + 3]) / 3 * sc[0] + off[0]
                v = sum(uv[i][1] for i in idx[t:t + 3]) / 3 * sc[1] + off[1]
                x, y = min(w - 1, max(0, int(u * w))), min(h - 1, max(0, int(v * h)))
                area[(x // 8, y // 8)] += ar
    if not area:
        return None
    (cx, cy), _ = area.most_common(1)[0]
    x, y = min(w - 1, cx * 8 + 4), min(h - 1, cy * 8 + 4)
    return tuple(rows[y][x * n:x * n + 3])


def hls(rgb):
    hh, ll, ss = colorsys.rgb_to_hls(*(c / 255 for c in rgb))
    return hh * 360, ll, ss


def bucket(rgb, rock):
    h, l, s = hls(rgb)
    if rock:
        if s < 0.1:
            return "grey"
        if s < 0.3:
            return "blue_grey" if 180 <= h <= 250 else ("sand" if l > 0.55 else "warm_grey")
        return "red_brown" if h < 20 else "tan"
    if s < 0.12:
        return "grey"
    if (h >= 345 or h < 15) and l > 0.62:
        return "pink"
    return next(name for limit, name in VEG_BUCKETS if h < limit)


def lightness(rgb):
    _, l, _ = hls(rgb)
    return "dark" if l < 0.3 else "light" if l > 0.55 else "mid"


def column_semantics(measured):
    """measured: {asset id: (pack, variant, rock?, rgb)} → {asset id: [hue tag, lightness tag]}. Only colorN columns (the
    Hex/Platformer variants are named by colour already). A column's hue = the bucket of its models' circular-mean hue,
    mean saturation and lightness (a majority vote split color5/color6 on the yellow/orange edge)."""
    import math
    cols = collections.defaultdict(list)
    for aid, (pack, var, rock, rgb) in measured.items():
        if var.startswith("color"):
            cols[(pack, var, rock)].append(rgb)
    label = {}
    for k, rgbs in sorted(cols.items()):
        hs = [hls(c) for c in rgbs]
        x = sum(math.cos(math.radians(h)) * s for h, _, s in hs)
        y = sum(math.sin(math.radians(h)) * s for h, _, s in hs)
        h = math.degrees(math.atan2(y, x)) % 360
        l = sum(v[1] for v in hs) / len(hs)
        s_ = sum(v[2] for v in hs) / len(hs)
        r, g, b = colorsys.hls_to_rgb(h / 360, l, s_)
        label[k] = bucket((r * 255, g * 255, b * 255), k[2])
        print(f"colour column {k[0]} {k[1]} {'rock' if k[2] else 'vegetation'}: hue:{label[k]} (mean hue {h:.0f}, L {l:.2f}, S {s_:.2f}, {len(rgbs)} models)")
    return {aid: [f"hue:{label[(pack, var, rock)]}", f"lightness:{lightness(rgb)}"]
            for aid, (pack, var, rock, rgb) in measured.items() if (pack, var, rock) in label}
