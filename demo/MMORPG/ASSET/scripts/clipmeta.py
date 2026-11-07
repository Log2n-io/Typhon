"""Clip `category`, `upper_ok` and `events` (revision 37, AVATR A4 item 1 through mmo-main: M4 stance sets and combos).

What is measured and what is a rule is explicit on every value, so AVATR can override per clip in its curation file
(`curation/clips.json`: a clip's own `category`, `upper_ok` or `events` there win over everything here):

- `category` (AVATR's vocabulary: locomotion, combat_melee, combat_ranged, magic, react, death, idle, emote, tool,
  sit_lie, special, pose) from the clip NAME by ordered rules (`CATEGORY_RULES`): a rule, `category_source: "rule"`.
- `upper_ok` (playable on the upper body while the legs run the locomotion blend space): a rule on the category and
  name; `upper_ok_source: "rule"`.
- `events`: `[{type, phase, source, ...}]`, phase in [0, 1) of the clip (rate independent, like `contacts`):
  - `footstep` at each foot contact start (`contacts`, AVATR's measurement): source "contacts";
  - `hit` (melee strikes) at the peak speed of the striking end (`handslot.r`; `foot.r` for kicks; the faster hand
    for dual wield): source "peak_speed", measured on the clip's own rig;
  - `release` (shots, spells, throws, bow releases) at the peak speed of the casting hand: source "peak_speed";
  - `cancel` (the combo window opens: the next swing may start) halfway between the hit and the clip's end:
    source "rule", a guess for AVATR to tune.
"""
import re

CATEGORIES = ("locomotion", "combat_melee", "combat_ranged", "magic", "react", "death", "idle", "emote", "tool",
              "sit_lie", "special", "pose")

# Ordered: the first match wins. Names are KayKit clip names (both rigs).
CATEGORY_RULES = (
    (r"(_Pose$|^T-Pose$)", "pose"),
    (r"Death", "death"),
    (r"^Hit_|_Block_Hit$", "react"),
    (r"^EXPERIMENTAL_|^Spawn_|^Skeletons_(Awaken|Spawn|Taunt|Inactive)", "special"),
    (r"^Skeletons_Walking$", "locomotion"),
    (r"^(Idle_|Skeletons_Idle$)", "idle"),
    (r"^Ranged_Magic_", "magic"),
    (r"^Ranged_", "combat_ranged"),
    (r"^Melee_", "combat_melee"),
    (r"^(Walking|Running|Sneaking|Crawling|Crouching|Jump_|Dodge_)", "locomotion"),
    (r"^(Cheering|Waving|Flexing|Push_Ups|Sit_Ups)$", "emote"),  # before sit_lie: Sit_Ups is an exercise
    (r"^(Sit_|Lie_)", "sit_lie"),
    (r"^(Chop|Dig|Fishing|Hammer|Lockpick|Pickax|Saw|Work|Holding)", "tool"),
    (r"^(Interact|PickUp|Throw|Use_Item)$", "special"),
)

STRIKE = re.compile(r"(Attack|Slash|Stab|Chop|Kick|Punch|Smash|Slam|Spin)")
RELEASE = re.compile(r"(_Shoot$|_Shooting$|_Release(_Up)?$|^Ranged_Magic_(Raise|Summon)$|^Throw$)")
# Upper-body-only plays while moving: one-hand / dual strikes, punches, blocks, every shot, reload, aim and spell, hits,
# small interactions and the wave. Not: kicks, jumps, spins, slams and smashes (full-body motion), two-hand strikes
# (KayKit's swing the hips), deaths, sits, tools, dodges.
UPPER_OK = re.compile(r"^(Melee_(1H|Dualwield)_(Attack_)?(Chop|Slice|Slash|Stab)\w*|Melee_Unarmed_(Attack_)?Punch\w*|"
                      r"Melee_Block\w*|Ranged_\w+|Hit_\w+|Interact|PickUp|Use_Item|Throw|Waving|Cheering)$")
NOT_UPPER = re.compile(r"(Jump|Spin|Slam|Smash|Kick)")


EXCLUDED = re.compile(r"^(T-Pose|EXPERIMENTAL_\w+)$")  # rig test poses and KayKit's experimental transforms
DISPLACEMENT_MIN = 0.2  # m: a one-shot whose hips travel at least this far horizontally carries a displacement curve
DISPLACEMENT_SAMPLES = 8


def displacement(track):
    """[[phase, dx, dz]] of the hips' horizontal travel from the clip's first frame (DISPLACEMENT_SAMPLES + 1 points,
    asset frame: x = the character's left, z = forward), or None when it never reaches DISPLACEMENT_MIN."""
    x0, _, z0 = track[0]
    far = max(((p[0] - x0) ** 2 + (p[2] - z0) ** 2) ** 0.5 for p in track)
    if far < DISPLACEMENT_MIN:
        return None
    n = len(track)
    out = []
    for k in range(DISPLACEMENT_SAMPLES + 1):
        p = track[min(n - 1, round(k * (n - 1) / DISPLACEMENT_SAMPLES))]
        out.append([round(k / DISPLACEMENT_SAMPLES, 3), round(p[0] - x0, 3) + 0.0, round(p[2] - z0, 3) + 0.0])
    return out


def category(name):
    for rx, cat in CATEGORY_RULES:
        if re.search(rx, name):
            return cat
    return "special"


def upper_ok(name):
    return bool(UPPER_OK.match(name)) and not NOT_UPPER.search(name)


def _peak_phase(track):
    """Phase in [0, 1) of the largest frame-to-frame displacement of a sampled world-position track."""
    n = len(track)
    best, at = -1.0, 0
    for k in range(n):
        a, b = track[k], track[(k + 1) % n] if k + 1 < n else track[k]
        d = sum((x - y) ** 2 for x, y in zip(a, b))
        if d > best:
            best, at = d, k
    return round((at + 0.5) / n, 3)


def striking_joint(name):
    if "Kick" in name:
        return ["foot.r"]
    if "Dualwield" in name:
        return ["handslot.r", "handslot.l"]
    return ["handslot.r"]


def clip_events(name, cat, contacts, tracks):
    """`tracks(joints)` -> {joint: [(x, y, z)]} sampled evenly over the clip (lazy: only strike/release clips sample).
    Returns the events list (possibly empty)."""
    events = []
    if contacts:
        for foot in ("l", "r"):
            for start, _ in contacts.get(foot, []):
                events.append({"type": "footstep", "phase": round(start, 3), "foot": foot, "source": "contacts"})
    if cat == "combat_melee" and STRIKE.search(name) and "Block_Hit" not in name:
        joints = striking_joint(name)
        tr = tracks(joints)
        peaks = {j: _peak_phase(tr[j]) for j in joints}
        speed = {j: max(sum((x - y) ** 2 for x, y in zip(a, b)) for a, b in zip(tr[j], tr[j][1:])) for j in joints}
        j = max(joints, key=lambda q: speed[q])
        hit = peaks[j]
        events.append({"type": "hit", "phase": hit, "joint": j, "source": "peak_speed"})
        events.append({"type": "cancel", "phase": round(hit + (1 - hit) / 2, 3), "source": "rule"})
    elif cat in ("combat_ranged", "magic", "special") and RELEASE.search(name):
        j = "handslot.r"
        events.append({"type": "release", "phase": _peak_phase(tracks([j])[j]), "joint": j, "source": "peak_speed"})
    return sorted(events, key=lambda ev: (ev["phase"], ev["type"]))


def annotate(clip, contacts, tracks, override):
    """The revision-37 fields for one published clip dict. `override` = AVATR's curation entry for it (may be None);
    its `category` / `upper_ok` / `events` win, marked source "avatr"."""
    name = clip["name"]
    cat = category(name)
    out = {"category": cat, "category_source": "rule", "upper_ok": upper_ok(name), "upper_ok_source": "rule"}
    if override and "category" in override:
        if override["category"] not in CATEGORIES:
            raise ValueError(f"{name}: category {override['category']!r} not in {CATEGORIES}")
        out.update(category=override["category"], category_source="avatr")
    if override and "upper_ok" in override:
        out.update(upper_ok=bool(override["upper_ok"]), upper_ok_source="avatr")
    # revision 39 (AVATR A4 item 2): excluded (never played), additive_ok (usable as an additive layer: reactions),
    # displacement (moving one-shots: the hips' travel the game applies as root motion, clips play in place)
    out["excluded"] = bool(EXCLUDED.match(name))
    out["additive_ok"] = out["category"] == "react"
    if override and "excluded" in override:
        out["excluded"] = bool(override["excluded"])
    if override and "additive_ok" in override:
        out["additive_ok"] = bool(override["additive_ok"])
    if override and "displacement" in override:
        if override["displacement"]:
            out["displacement"] = override["displacement"]
    elif not clip.get("loop") and not out["excluded"] and out["category"] not in ("pose", "idle"):
        hips = tracks(["hips"]).get("hips")
        d = displacement(hips) if hips else None
        if d:
            out["displacement"] = d
    if override and "events" in override:
        out["events"] = [{**ev, "source": "avatr"} for ev in override["events"]]
    else:
        ev = clip_events(name, out["category"], contacts, tracks)
        if ev:
            out["events"] = ev
    return out
