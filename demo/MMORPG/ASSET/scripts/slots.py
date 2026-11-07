"""Part slots and sockets of curated characters (08-characters.md §3-4, ASSET_FORMAT §5.2, revision 20).

Pure functions over a character's indexed GLB (float data, bind pose): no Blender, no gltfpack.
- part_slots: every mesh node to a slot by its name's suffix (curation/characters.json `slot_rules`), with
  `replaces` (headwear on a character without a head) and `requires` (a visor needs its helmet).
- rest_rotation_error: the premise every socket frame depends on, joints unrotated at bind pose.
- sockets: hand / back / hip / overhead anchors, as offsets in their joint's bind frame, measured on the character's
  own mesh (the Mannequins give the rig defaults by the same measurement).
"""
import re

import charlod
import gltfio

SLOTS = ("body", "head", "arm.l", "arm.r", "leg.l", "leg.r", "headwear", "face", "neck", "back", "shoulder.l",
         "shoulder.r", "waist", "tail", "extra")
OVERHEAD_M = 0.25  # nameplate / VFX anchor above the head top
BACK_CLEARANCE_M = 0.0  # the back socket sits ON the outermost back surface (cape, backpack): sheaths read over it


def compile_rules(rules):
    """[{suffix: regex, slot, requires?}] → [(compiled, slot, requires)]. The suffix matches the END of the node name."""
    out = []
    for r in rules:
        if r["slot"] not in SLOTS and r["slot"] != "shoulder":
            raise ValueError(f"slot_rules: unknown slot {r['slot']!r}")
        out.append((re.compile(r"(^|_)(" + r["suffix"] + r")$"), r["slot"], r.get("requires", [])))
    return out


def _node_points(doc, binary, node):
    pts = []
    for p in doc["meshes"][node["mesh"]]["primitives"]:
        pts += gltfio.read_accessor(doc, binary, p["attributes"]["POSITION"])
    return pts


def part_slots(doc, binary, rules):
    """([{node, slot, replaces?, requires?}], unmatched node names). Unmatched nodes go to `extra` (the build warns).
    An unsided `shoulder` rule takes its side from the node's bind-pose centroid: +X is the character's left."""
    out, unmatched = [], []
    for n in doc["nodes"]:
        if "mesh" not in n:
            continue
        name = n.get("name", "")
        hit = next(((slot, req) for rx, slot, req in rules if rx.search(name)), None)
        if hit is None:
            unmatched.append(name)
            hit = ("extra", [])
        slot, req = hit
        if slot == "shoulder":
            pts = _node_points(doc, binary, n)
            slot = "shoulder.l" if sum(p[0] for p in pts) / max(1, len(pts)) > 0 else "shoulder.r"
        e = {"node": name, "slot": slot}
        if req:
            e["requires"] = list(req)
        out.append(e)
    if not any(e["slot"] == "head" for e in out):
        for e in out:
            if e["slot"] == "headwear":
                e["replaces"] = ["head"]  # paladin_with_helmet: the helmet is the head
    return out, unmatched


def joint_world(doc, binary):
    """{joint name: 4x4 bind-pose world matrix} from the (single) skin's inverse bind matrices."""
    skin = doc["skins"][0]
    names = [doc["nodes"][j].get("name") for j in skin["joints"]]
    ibm = gltfio.read_accessor(doc, binary, skin["inverseBindMatrices"])
    return {n: charlod._inverse(charlod._from_gltf(m)) for n, m in zip(names, ibm)}


OFFSET_JOINTS = ("chest", "hips", "head")  # the joints sockets are offset from (the hand slots carry zero offsets)


def rest_rotation_error(world, joints=OFFSET_JOINTS):
    """Largest deviation from identity of the bind rotation (3x3 part, scale included) of the joints whose socket
    offsets are stored in world axes. A hand slot may be rotated (its sockets are the joint frame itself)."""
    return max(abs(world[j][r][c] - (1.0 if r == c else 0.0)) for j in joints if j in world for r in range(3) for c in range(3))


def rotated_joints(world, tol=1e-4):
    """Joints rotated at bind pose (informative: the build report lists them)."""
    return sorted(n for n, w in world.items() if any(abs(w[r][c] - (1.0 if r == c else 0.0)) > tol for r in range(3) for c in range(3)))


def sockets(doc, binary, slots, world):
    """{socket: {joint, pos, rot}} measured on this character's bind-pose mesh. pos is in the joint's frame, which
    equals world axes (rest_rotation_error checks it); rot is a quaternion [x, y, z, w].
    - hand.r / hand.l: the hand slot joints, identity (held props' `weapon.grip` is relative to them);
    - back: on `chest`, at the outermost back surface (−Z) of body and back parts within the chest band, facing −Z;
    - hip.r / hip.l: on `hips`, at the side surface (±X) of body and legs within the hip band;
    - overhead: on `head`, OVERHEAD_M above the highest head/headwear point;
    - head_top (revision 39): on `head`, at the top of the HEAD part (headwear excluded: the anchor a hat swap sits on);
    - chest (revision 39): on `chest`, at the body's front surface (+Z) within the chest band (spell origin, hit FX);
    - feet (revision 40, AVATR's check): on `root` at [0, 0, 0]: the rig's root stays on the ground through idle and
      walk clips (revision 39 hung it on `hips`, which bobs with the pelvis: 5-16 cm under the ground walking)."""
    by_slot = {}
    for e in slots:
        node = next(n for n in doc["nodes"] if n.get("name") == e["node"])
        by_slot.setdefault(e["slot"], []).extend(_node_points(doc, binary, node))
    J = {n: (w[0][3], w[1][3], w[2][3]) for n, w in world.items()}
    for need in ("root", "chest", "hips", "head", "handslot.r", "handslot.l"):
        if need not in J:
            raise ValueError(f"rig has no joint {need!r}")
    body = by_slot.get("body", [])
    if not body:
        raise ValueError("no body part to measure sockets on")
    height = max(p[1] for p in body) - min(p[1] for p in body)
    band = max(0.04, 0.08 * height)
    cy, hy = J["chest"][1], J["hips"][1]
    back_pts = [p for p in body + by_slot.get("back", []) if abs(p[1] - cy) < band] or body
    hip_pts = [p for p in body + by_slot.get("leg.l", []) + by_slot.get("leg.r", []) if abs(p[1] - hy) < band] or body
    top = max(p[1] for p in by_slot.get("head", []) + by_slot.get("headwear", []) or body)
    head_top = max(p[1] for p in by_slot.get("head", []) or by_slot.get("headwear", []) or body)
    front_pts = [p for p in body if abs(p[1] - cy) < band] or body
    front_z = max(p[2] for p in front_pts)
    back_z = min(p[2] for p in back_pts) - BACK_CLEARANCE_M
    half = max(abs(p[0]) for p in hip_pts)
    r = lambda v: [round(x, 4) for x in v]  # noqa: E731
    ident = [0, 0, 0, 1]
    # back (AVATR's sheath check, revision 23): -90 deg about X, then 35 deg about Z, in the chest bind frame: the
    # prop's long axis (+Z) runs up-left diagonally across the back (yaw 180 left it sticking out behind like a tail)
    across_back = [-0.6744, -0.2126, 0.2126, 0.6744]
    return {
        "hand.r": {"joint": "handslot.r", "pos": [0, 0, 0], "rot": ident},
        "hand.l": {"joint": "handslot.l", "pos": [0, 0, 0], "rot": ident},
        "back": {"joint": "chest", "pos": r([0 - J["chest"][0], 0, back_z - J["chest"][2]]), "rot": across_back},
        # hips (revision 29): flipped 180 deg about X, so a +Y-authored blade hangs down (identity held it blade up);
        # each held prop's own `weapon.sheath_rot` then tilts it clear of the ground and the thigh
        "hip.r": {"joint": "hips", "pos": r([-half - J["hips"][0], 0, 0]), "rot": [1, 0, 0, 0]},
        "hip.l": {"joint": "hips", "pos": r([half - J["hips"][0], 0, 0]), "rot": [1, 0, 0, 0]},
        "overhead": {"joint": "head", "pos": r([0, top + OVERHEAD_M - J["head"][1], 0]), "rot": ident},
        "head_top": {"joint": "head", "pos": r([0, head_top - J["head"][1], 0]), "rot": ident},
        "chest": {"joint": "chest", "pos": r([0 - J["chest"][0], 0, front_z - J["chest"][2]]), "rot": ident},
        "feet": {"joint": "root", "pos": [0, 0, 0], "rot": ident},
    }


# Hand size per rig: wrist -> hand slot length (metres), identical on every character of a rig (32 Medium, 7 Large).
HAND_LENGTH = {"medium": 0.179, "large": 0.431}
HAND_LENGTH_TOLERANCE = 0.01  # relative; the build checks each character against its rig's length


def hand_length(world):
    w, h = world["wrist.r"], world["handslot.r"]
    return sum((w[k][3] - h[k][3]) ** 2 for k in range(3)) ** 0.5


def hand_scale_by_rig(for_rig):
    """{rig: scale} a prop authored for `for_rig` takes in the other rigs' hands: the ratio of hand lengths
    (Large / Medium = 2.41). Applied with hand_scale (the product), only while held."""
    return {rig: round(HAND_LENGTH[rig] / HAND_LENGTH[for_rig], 2) for rig in HAND_LENGTH if rig != for_rig}


FACE_BAND = (0.4, 0.8)  # eye band: share of the head group's height from its bottom (eyes sit high on chibi heads)
FACE_WIDTH = 0.6  # central share of the head's width
COVER_SHARE = 0.15  # headwear seen first from the front over 15 % of the eye band frames the face (helmets, visors)


def _triangles(doc, binary, node):
    out = []
    for p in doc["meshes"][node["mesh"]]["primitives"]:
        pos = gltfio.read_accessor(doc, binary, p["attributes"]["POSITION"])
        idx = [i[0] for i in gltfio.read_accessor(doc, binary, p["indices"])] if "indices" in p else list(range(len(pos)))
        out += [(pos[idx[t]], pos[idx[t + 1]], pos[idx[t + 2]]) for t in range(0, len(idx) - 2, 3)]
    return out


def _front_z(tris, x, y):
    """Highest z (nearest to a viewer on +Z) of the triangles covering (x, y) in the XY plane, or None."""
    best = None
    for a, b, c in tris:
        d = (b[1] - c[1]) * (a[0] - c[0]) + (c[0] - b[0]) * (a[1] - c[1])
        if abs(d) < 1e-12:
            continue
        l1 = ((b[1] - c[1]) * (x - c[0]) + (c[0] - b[0]) * (y - c[1])) / d
        l2 = ((c[1] - a[1]) * (x - c[0]) + (a[0] - c[0]) * (y - c[1])) / d
        l3 = 1 - l1 - l2
        if min(l1, l2, l3) < 0:
            continue
        z = l1 * a[2] + l2 * b[2] + l3 * c[2]
        best = z if best is None or z > best else best
    return best


def face_group(doc, binary, parts, samples=16):
    """Part nodes the face-preserving LOD budget protects: slots head and face, plus headwear that COVERS the face,
    i.e. is the first surface seen from the front (+Z) over more than COVER_SHARE of the eye band: a helmet framing
    the eyes (proto.dummy's eye holes, knight's visor), unlike a hat whose brim sits above them. Run on the rigidized
    document (rigid hats and helmets in the bind frame)."""
    group = [p["node"] for p in parts if p["slot"] in ("head", "face")]
    nodes = {n.get("name"): n for n in doc["nodes"] if "mesh" in n}
    head_tris = [t for name in group for t in _triangles(doc, binary, nodes[name])]
    if not head_tris:
        return group
    pts = [q for t in head_tris for q in t]
    lo_y, hi_y = min(q[1] for q in pts), max(q[1] for q in pts)
    lo_x, hi_x = min(q[0] for q in pts), max(q[0] for q in pts)
    cx, hw = (lo_x + hi_x) / 2, FACE_WIDTH * (hi_x - lo_x) / 2
    grid = [(cx - hw + 2 * hw * (i + 0.5) / samples,
             lo_y + (FACE_BAND[0] + (FACE_BAND[1] - FACE_BAND[0]) * (j + 0.5) / samples) * (hi_y - lo_y))
            for i in range(samples) for j in range(samples)]
    for p in parts:
        if p["slot"] != "headwear":
            continue
        hw_tris = _triangles(doc, binary, nodes[p["node"]])
        covered = seen = 0
        for x, y in grid:
            zh, zw = _front_z(head_tris, x, y), _front_z(hw_tris, x, y)
            if zh is None and zw is None:
                continue
            seen += 1
            covered += zw is not None and (zh is None or zw > zh)
        if seen and covered / seen > COVER_SHARE:
            group.append(p["node"])
    return group


# Hip height per rig (hips joint, the hip sockets' height), identical on every character of a rig; build-checked.
HIP_HEIGHT = {"medium": 0.406, "large": 1.041}
SHEATH_TILT = (15, 80)  # degrees from vertical, backwards: the smallest that clears is used; above 80 -> back sheath
GROUND_CLEARANCE_M = 0.05


def _qmul(a, b):
    ax, ay, az, aw = a
    bx, by, bz, bw = b
    return [aw * bx + ax * bw + ay * bz - az * by, aw * by - ax * bz + ay * bw + az * bx,
            aw * bz + ax * by - ay * bx + az * bw, aw * bw - ax * bx - ay * by - az * bz]


def _arc(u, v):
    """Shortest-arc quaternion rotating unit vector u onto unit vector v."""
    d = sum(a * b for a, b in zip(u, v))
    if d < -0.999999:  # opposite: any perpendicular axis
        axis = [1, 0, 0] if abs(u[0]) < 0.9 else [0, 1, 0]
        cx = [u[1] * axis[2] - u[2] * axis[1], u[2] * axis[0] - u[0] * axis[2], u[0] * axis[1] - u[1] * axis[0]]
        n = sum(x * x for x in cx) ** 0.5
        return [cx[0] / n, cx[1] / n, cx[2] / n, 0.0]
    cx = [u[1] * v[2] - u[2] * v[1], u[2] * v[0] - u[0] * v[2], u[0] * v[1] - u[1] * v[0]]
    q = [cx[0], cx[1], cx[2], 1 + d]
    n = sum(x * x for x in q) ** 0.5
    return [x / n for x in q]


def sheath_pose(weapon, tip):
    """(sheath, sheath_rot) of a hip-sheathed prop (revision 29). tip = the prop's farthest point from its grip (prop
    frame). The prop's long axis is turned to point DOWN and BACKWARDS at the smallest tilt from vertical in
    SHEATH_TILT whose tip stays below the hip and above the ground on every rig (the prop at its in-hand scale there);
    `sheath_rot` is that rotation relative to the hip socket frame. A prop no tilt clears sheathes on the back."""
    if weapon["sheath"] == "back":
        return "back", None
    reach = sum(x * x for x in tip) ** 0.5
    if reach < 1e-6:
        return weapon["sheath"], None
    d = [x / reach for x in tip]
    for tilt in range(SHEATH_TILT[0], SHEATH_TILT[1] + 1):
        a = tilt * 3.141592653589793 / 180
        ok = True
        for rig, h in HIP_HEIGHT.items():
            s = 1.0 if rig == weapon["for_rig"] else weapon.get("hand_scale_by_rig", {}).get(rig, 1.0)
            s *= weapon.get("hand_scale", 1.0)
            if h - reach * s * __import__("math").cos(a) < GROUND_CLEARANCE_M:
                ok = False
                break
        if ok:
            world = _arc(d, [0.0, -__import__("math").cos(a), -__import__("math").sin(a)])  # down and backwards
            local = _qmul([-1, 0, 0, 0], world)  # relative to the hip socket's [1, 0, 0, 0] (its inverse is [-1, 0, 0, 0])
            n = sum(x * x for x in local) ** 0.5
            return weapon["sheath"], [round(x / n, 4) for x in local]
    return "back", None


SHEATH_BACK = {"2h", "rifle", "shotgun", "heavy", "staff", "shield", "bow"}


def sheath(hand, family):
    """Where a held prop rests when not in hand (revision 20): back for long or two-handed props and shields; the hip
    on the side of the hand otherwise."""
    if family in SHEATH_BACK or hand == "both":
        return "back"
    return "hip.l" if hand == "off" else "hip.r"
