"""Retargets KayKit Rig_Medium clips onto a Mixamo-named skeleton (Tripo3D auto-rig), in Blender.

World-space delta per mapped bone: dst_world_rot = src_pose_rot * src_rest_rot^-1 * dst_rest_rot, so differing rest
poses and bone rolls cancel once the target rest is swung onto the source rest direction per bone. Hips translation is scaled by the hip-height
ratio. Unmapped bones (Spine1, Neck, shoulders, fingers) stay at rest. Each clip becomes an action on the target with
the KayKit clip name, pushed to an NLA track so the glTF exporter writes them all.
"""
import bpy
from mathutils import Matrix

MAP = {
    "hips": "Hips", "spine": "Spine", "chest": "Spine2", "head": "Head",
    "upperarm.l": "LeftArm", "lowerarm.l": "LeftForeArm", "wrist.l": "LeftHand",
    "upperarm.r": "RightArm", "lowerarm.r": "RightForeArm", "wrist.r": "RightHand",
    "upperleg.l": "LeftUpLeg", "lowerleg.l": "LeftLeg", "foot.l": "LeftFoot", "toes.l": "LeftToeBase",
    "upperleg.r": "RightUpLeg", "lowerleg.r": "RightLeg", "foot.r": "RightFoot", "toes.r": "RightToeBase",
}


def retarget(src, dst, action_name, out_name=None, prefix="mixamorig:"):
    scene = bpy.context.scene
    act = bpy.data.actions[action_name]
    src.animation_data_create()
    src.animation_data.action = act
    dst.animation_data_create()
    out = bpy.data.actions.new(out_name or action_name)
    dst.animation_data.action = out
    pairs = [(s, prefix + d) for s, d in MAP.items() if s in src.pose.bones and prefix + d in dst.pose.bones]
    order = {b.name: len(b.parent_recursive) for b in dst.data.bones}
    pairs.sort(key=lambda p: order[p[1]])  # parents first
    sw, dw, dwi = src.matrix_world, dst.matrix_world, dst.matrix_world.inverted()
    rest_s = {s: (sw @ src.data.bones[s].matrix_local) for s, _ in pairs}
    rest_d = {}
    for s, d in pairs:
        # Align the target's rest onto the source's: swing each target bone so it points where the source bone points at
        # rest (Tripo rests arms down, KayKit in a T-pose); the per-frame delta is then applied to that aligned rest.
        m = dw @ dst.data.bones[d].matrix_local
        ds, dd = rest_s[s].to_3x3().col[1].normalized(), m.to_3x3().col[1].normalized()
        swing = dd.rotation_difference(ds)
        rest_d[d] = Matrix.LocRotScale(m.translation, swing @ m.to_quaternion(), None)
    hs, hd = rest_s["hips"].translation, rest_d[prefix + "Hips"].translation
    ratio = hd.z / max(hs.z, 1e-6)
    for pb in dst.pose.bones:
        pb.rotation_mode = "QUATERNION"
        pb.matrix_basis = Matrix.Identity(4)
    f0, f1 = int(act.frame_range[0]), int(round(act.frame_range[1]))
    for f in range(f0, f1 + 1):
        scene.frame_set(f)
        for s, d in pairs:
            ps = sw @ src.pose.bones[s].matrix
            rot = ps.to_quaternion() @ rest_s[s].to_quaternion().inverted() @ rest_d[d].to_quaternion()
            pb = dst.pose.bones[d]
            if s == "hips":
                loc = hd + (ps.translation - hs) * ratio
            else:
                bpy.context.view_layer.update()
                loc = dw @ pb.matrix.translation
            pb.matrix = dwi @ Matrix.LocRotScale(loc, rot, None)
            pb.keyframe_insert("rotation_quaternion", frame=f)
            if s == "hips":
                pb.keyframe_insert("location", frame=f)
    track = dst.animation_data.nla_tracks.new()
    track.name = out.name
    track.strips.new(out.name, f0, out)
    dst.animation_data.action = None
    return {"clip": out.name, "frames": f1 - f0 + 1, "bones": len(pairs)}
