"""Stride-derived travel speed of in-place locomotion clips that have no measurable foot contacts (flight-phase runs:
the feet never rest long enough for a contact detector). Revision 26, mmo-main/AVATR request.

Method: sample the clip on its own rig, track each foot joint's forward position (glTF +Z) relative to the hips; the
ground covered per cycle is proportional to the feet's fore-aft excursion. The constant is calibrated on a clip that
has BOTH a contact-measured speed and the same gait (Medium Running_A, 3.18 m/s), so the estimate carries no
hand-picked factor: speed = k * (excursion_l + excursion_r) / duration, k from the calibration clip.
"""
import bisect
import math

import gltfio


def _lerp(a, b, t):
    return [x + (y - x) * t for x, y in zip(a, b)]


def _slerp(a, b, t):
    d = sum(x * y for x, y in zip(a, b))
    if d < 0:
        b, d = [-x for x in b], -d
    if d > 0.9995:
        r = _lerp(a, b, t)
    else:
        th = math.acos(d)
        s = math.sin(th)
        wa, wb = math.sin((1 - t) * th) / s, math.sin(t * th) / s
        r = [wa * x + wb * y for x, y in zip(a, b)]
    n = math.sqrt(sum(x * x for x in r)) or 1
    return [x / n for x in r]


def _sample(times, values, path, t, interp):
    i = bisect.bisect_right(times, t) - 1
    if i < 0:
        return list(values[0])
    if i >= len(times) - 1 or interp == "STEP":
        return list(values[min(i, len(values) - 1)])
    u = (t - times[i]) / (times[i + 1] - times[i]) if times[i + 1] > times[i] else 0
    return _slerp(values[i], values[i + 1], u) if path == "rotation" else _lerp(values[i], values[i + 1], u)


def _matrix(tr, rot, sc):
    x, y, z, w = rot
    m = [[1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w), tr[0]],
         [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w), tr[1]],
         [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y), tr[2]],
         [0, 0, 0, 1]]
    for r in range(3):
        for c in range(3):
            m[r][c] *= sc[c]
    return m


def _mul(a, b):
    return [[sum(a[r][k] * b[k][c] for k in range(4)) for c in range(4)] for r in range(4)]


def joint_tracks(doc, binary, clip, joints, samples=96):
    """{joint: [(x, y, z)] world positions} at `samples` evenly spaced times over the clip (scene roots' transforms
    included), and the clip duration."""
    anim = next(a for a in doc["animations"] if a.get("name") == clip)
    chans = {}
    duration = 0.0
    for ch in anim["channels"]:
        s = anim["samplers"][ch["sampler"]]
        times = [t[0] for t in gltfio.read_accessor(doc, binary, s["input"])]
        vals = gltfio.read_accessor(doc, binary, s["output"])
        duration = max(duration, times[-1])
        chans[(ch["target"]["node"], ch["target"]["path"])] = (times, vals, s.get("interpolation", "LINEAR"))
    parent = {c: p for p, n in enumerate(doc["nodes"]) for c in n.get("children", [])}
    names = {n.get("name"): i for i, n in enumerate(doc["nodes"])}
    out = {j: [] for j in joints}
    for k in range(samples):
        t = duration * k / samples
        cache = {}

        def world(i):
            if i in cache:
                return cache[i]
            n = doc["nodes"][i]
            tr = n.get("translation", [0, 0, 0])
            rot = n.get("rotation", [0, 0, 0, 1])
            sc = n.get("scale", [1, 1, 1])
            for path in ("translation", "rotation", "scale"):
                if (i, path) in chans:
                    times, vals, interp = chans[(i, path)]
                    v = _sample(times, vals, path, t, interp)
                    tr, rot, sc = (v, rot, sc) if path == "translation" else (tr, v, sc) if path == "rotation" else (tr, rot, v)
            m = _matrix(tr, rot, sc)
            if i in parent:
                m = _mul(world(parent[i]), m)
            cache[i] = m
            return m
        for j in joints:
            w = world(names[j])
            out[j].append((w[0][3], w[1][3], w[2][3]))
    return out, duration


def excursion(doc, binary, clip):
    """(fore-aft excursion of foot.l + foot.r relative to the hips, metres; duration, s)."""
    tr, duration = joint_tracks(doc, binary, clip, ["hips", "foot.l", "foot.r"])
    total = 0.0
    for f in ("foot.l", "foot.r"):
        rel = [p[2] - h[2] for p, h in zip(tr[f], tr["hips"])]
        total += max(rel) - min(rel)
    return total, duration


def calibrate(doc, binary, clip, measured_speed):
    """k such that k * excursion / duration = the contact-measured speed of the calibration clip."""
    ex, duration = excursion(doc, binary, clip)
    return measured_speed * duration / ex


def stride_speed(doc, binary, clip, k):
    ex, duration = excursion(doc, binary, clip)
    return k * ex / duration
