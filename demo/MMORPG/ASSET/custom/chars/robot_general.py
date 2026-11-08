"""Tripo3D robot character (Loïc, 2026-11-08) with KayKit Rig_Medium clips retargeted onto its Mixamo skeleton.

Source: the `robot_general` armature (+ its skinned mesh) imported into blender/mmorpg.blend from a Tripo3D GLB export
(not in git: asset bytes never are). The KayKit animation GLBs are imported from KAYKIT_ROOT on demand.
"""
import os

import bpy

KAYKIT = os.environ.get("KAYKIT_ROOT", r"C:/media/The Complete KayKit Collection v8")
ANIMS = os.path.join(KAYKIT, "KayKit Character Animations 1.1", "Animations", "gltf", "Rig_Medium")
CLIPS = {
    "Rig_Medium_General.glb": ["Idle_A", "Idle_B", "Interact", "Hit_A", "Death_A"],
    "Rig_Medium_MovementBasic.glb": ["Walking_A", "Running_A", "Jump_Full_Short"],
}
TARGET = "robot_general"
SRC_DIR = os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(globals().get("__file__", ""))))),
                       "build", "custom-src")


def _retarget_module():
    path = os.path.join(os.path.dirname(os.path.abspath(globals().get("__file__", ""))), "_retarget.py")
    g = {"__name__": "retarget"}
    exec(compile(open(path, encoding="utf-8").read(), path, "exec"), g)
    return g["retarget"]


def _import_anims(fn):
    """The armature of one KayKit animation GLB (its mannequin meshes deleted), and the actions it brought."""
    before, acts = set(bpy.data.objects), set(bpy.data.actions)
    bpy.ops.import_scene.gltf(filepath=os.path.join(ANIMS, fn))
    new = [o for o in bpy.data.objects if o not in before]
    rig = next(o for o in new if o.type == "ARMATURE")
    for o in new:
        if o is not rig:
            bpy.data.objects.remove(o, do_unlink=True)
    return rig, {a.name.rsplit(".", 1)[0] if a.name[-4:-3] == "." else a.name: a for a in bpy.data.actions if a not in acts}


def build():
    retarget = _retarget_module()
    dst = bpy.data.objects[TARGET]
    dst.animation_data_create()
    for t in list(dst.animation_data.nla_tracks):
        dst.animation_data.nla_tracks.remove(t)
    for a in [a for a in bpy.data.actions if a.get("mmorpg_target") == TARGET]:
        bpy.data.actions.remove(a)
    done = []
    for fn, names in CLIPS.items():
        rig, acts = _import_anims(fn)
        for n in names:
            info = retarget(rig, dst, acts[n].name, out_name=f"{TARGET}:{n}")
            act = bpy.data.actions[info["clip"]]
            act["mmorpg_target"] = TARGET
            dst.animation_data.nla_tracks[-1].name = n  # the glTF clip name
            done.append(n)
        for a in acts.values():
            bpy.data.actions.remove(a)
        bpy.data.objects.remove(rig, do_unlink=True)
    for pb in dst.pose.bones:
        pb.matrix_basis.identity()
    mesh = [c for c in dst.children if c.type == "MESH"]
    # Readable texture file names (Tripo's are prompt text with '…' and '#'): <target>_<socket>.
    for m in mesh:
        for mat in m.data.materials:
            for link in mat.node_tree.links:
                n = link.from_node
                if n.type == "TEX_IMAGE" and n.image:
                    sock = "normal" if link.to_node.type == "NORMAL_MAP" else link.to_socket.name.lower().replace(" ", "_")
                    img = n.image
                    if os.path.normcase(os.path.dirname(bpy.path.abspath(img.filepath))) == os.path.normcase(SRC_DIR):
                        continue
                    img.name = f"{TARGET}_{sock}"
                    # A PNG copy under build/custom-src (the exporter names files after the image's file; the pipeline
                    # reads PNG): Tripo ships JPEGs named after its prompt.
                    png = os.path.join(SRC_DIR, img.name + ".png")
                    os.makedirs(SRC_DIR, exist_ok=True)
                    img.filepath_raw = png
                    img.file_format = "PNG"
                    img.save()
    return {"object": dst, "clips": done, "tris": sum(len(p.vertices) - 2 for m in mesh for p in m.data.polygons),
            "dims": list(dst.dimensions), "subdir": "rig_robot", "animset": "robot_general_anims"}


if __name__ == "__main__":
    result = {k: v for k, v in build().items() if k != "object"}
