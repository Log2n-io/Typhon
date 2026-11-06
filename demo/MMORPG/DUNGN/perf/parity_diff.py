"""Pixel diff of parity.mjs screenshots: per case, the share of pixels whose largest channel differs by > 8 / > 32,
and the mean absolute difference. usage: python3 perf/parity_diff.py <dir with parity.json>"""
import json
import sys

from PIL import Image, ImageChops

d = sys.argv[1]
rows = json.load(open(f"{d}/parity.json"))
worst = 0.0
for r in rows:
    a = Image.open(r["m0"]["file"]).convert("RGB")
    b = Image.open(r["m1"]["file"]).convert("RGB")
    diff = ImageChops.difference(a, b)
    px = list(diff.getdata())
    n = len(px)
    big8 = sum(1 for p in px if max(p) > 8) / n
    big32 = sum(1 for p in px if max(p) > 32) / n
    mean = sum(sum(p) for p in px) / (3 * n)
    worst = max(worst, big32)
    diff.point(lambda v: min(255, v * 8)).save(r["m0"]["file"].replace("-merge0.png", "-diff.png"))
    print(f'{r["preset"]:6s} {r["view"]:5s}  >8: {big8 * 100:6.3f} %  >32: {big32 * 100:6.3f} %  mean {mean:.3f}')
print(f"worst >32 share: {worst * 100:.3f} %")
