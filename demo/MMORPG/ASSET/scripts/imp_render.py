"""Impostor view renderer (doc/design/ASSET/05-impostors.md). Runs inside HEADLESS Blender only:

    blender -b --factory-startup --python scripts/imp_render.py -- <jobs.json>

jobs.json: {"view_px": 64, "yaws": 8, "elevations_deg": [0, 40], "top": true,
            "jobs": [{"glb": "<uncompressed GLB>", "out": "<output prefix>"}]}

Per job: imports the GLB into an empty scene, frames it with an orthographic camera (square, side = the bounding
sphere's diameter, centred on the bounds centre) and renders each view twice:
- albedo: Workbench, flat lighting, texture colour, transparent film -> sRGB albedo + coverage alpha;
- normal: Cycles with a material override emitting the camera-space normal (x, y, z) * 0.5 + 0.5, Raw view transform.
Writes `<out>_albedo.png` and `<out>_normal.png` (grids of `yaws` columns × (elevations + top) rows, row-major, view
(row r, column c) = elevation r, yaw c × 360/yaws; the top view at (last row, column 0); top row of the image first)
and `<out>.json` {center, radius, cols, rows, view_px, views}. Frame: glTF (+Y up), yaw 0 = looking at the asset's
front (+Z) from +Z, yaw increasing counter-clockwise seen from above. Blender's bundled numpy assembles the grids.
"""

import json
import math
import os
import sys

import bpy
import numpy as np
from mathutils import Vector


def views(cfg):
    out = [(c * 360.0 / cfg["yaws"], elev) for elev in cfg["elevations_deg"] for c in range(cfg["yaws"])]
    if cfg.get("top"):
        out.append((0.0, 90.0))
    return out


def reset_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    scene.render.film_transparent = True
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.render.image_settings.color_mode = "RGBA"
    scene.render.image_settings.color_depth = "8"
    world = bpy.data.worlds.new("w")
    world.color = (0, 0, 0)
    scene.world = world
    return scene


def normal_material():
    mat = bpy.data.materials.new("camera_normal")
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()
    geo = nt.nodes.new("ShaderNodeNewGeometry")
    xf = nt.nodes.new("ShaderNodeVectorTransform")
    xf.vector_type, xf.convert_from, xf.convert_to = "NORMAL", "WORLD", "CAMERA"
    mul = nt.nodes.new("ShaderNodeVectorMath")
    mul.operation = "MULTIPLY_ADD"
    mul.inputs[1].default_value = (0.5, 0.5, -0.5)  # Blender camera space looks down -Z: flip z so +z faces the camera
    mul.inputs[2].default_value = (0.5, 0.5, 0.5)
    em = nt.nodes.new("ShaderNodeEmission")
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    nt.links.new(geo.outputs["Normal"], xf.inputs["Vector"])
    nt.links.new(xf.outputs["Vector"], mul.inputs[0])
    nt.links.new(mul.outputs["Vector"], em.inputs["Color"])
    nt.links.new(em.outputs["Emission"], out.inputs["Surface"])
    return mat


def load_rgba(path):
    """(h, w, 4) float32, top row first."""
    img = bpy.data.images.load(path, check_existing=False)
    img.colorspace_settings.name = "Non-Color"  # raw bytes / 255, no transform
    w, h = img.size
    px = np.empty(w * h * 4, np.float32)
    img.pixels.foreach_get(px)
    bpy.data.images.remove(img)
    return px.reshape(h, w, 4)[::-1]


def save_rgba(arr, path):
    h, w, _ = arr.shape
    img = bpy.data.images.new(os.path.basename(path), w, h, alpha=True, float_buffer=False)
    img.colorspace_settings.name = "Non-Color"
    img.pixels.foreach_set(np.ascontiguousarray(arr[::-1]).ravel())
    img.filepath_raw = path.replace("\\", "/")
    img.file_format = "PNG"
    img.save()
    bpy.data.images.remove(img)


def render_to(scene, path):
    scene.render.filepath = path.replace("\\", "/")
    bpy.ops.render.render(write_still=True)
    return load_rgba(path)


def render_job(cfg, job):
    job = {"glb": os.path.abspath(job["glb"]), "out": os.path.abspath(job["out"])}  # Blender paths are blend-relative
    scene = reset_scene()
    bpy.ops.import_scene.gltf(filepath=job["glb"])
    meshes = [o for o in scene.objects if o.type == "MESH"]
    bpy.context.view_layer.update()
    lo = Vector((math.inf,) * 3)
    hi = Vector((-math.inf,) * 3)
    for o in meshes:
        for c in o.bound_box:
            w = o.matrix_world @ Vector(c)
            lo = Vector(map(min, lo, w))
            hi = Vector(map(max, hi, w))
    center = (lo + hi) / 2
    radius = (hi - lo).length / 2
    px = cfg["view_px"]
    scene.render.resolution_x = scene.render.resolution_y = px
    cam_data = bpy.data.cameras.new("cam")
    cam_data.type = "ORTHO"
    cam_data.ortho_scale = 2 * radius
    cam_data.clip_start = 0.01
    cam_data.clip_end = 4 * radius + 10
    cam = bpy.data.objects.new("cam", cam_data)
    scene.collection.objects.link(cam)
    scene.camera = cam

    vs = views(cfg)
    cols = cfg["yaws"]
    rows = len(cfg["elevations_deg"]) + (1 if cfg.get("top") else 0)
    albedo = np.zeros((rows * px, cols * px, 4), np.float32)
    normal = np.zeros((rows * px, cols * px, 4), np.float32)
    nmat = normal_material()
    tmp = job["out"] + "_view.png"
    for k, (yaw, elev) in enumerate(vs):
        # glTF +Z (front) is Blender -Y, glTF +Y is Blender +Z. Yaw 0 = camera on the front axis looking back at it.
        y, e = math.radians(yaw), math.radians(min(elev, 89.99))
        d = Vector((math.sin(y) * math.cos(e), -math.cos(y) * math.cos(e), math.sin(e)))
        cam.location = center + d * (2 * radius + 1)
        cam.rotation_euler = (-d).to_track_quat("-Z", "Y").to_euler()  # camera: looks down -Z, up is local +Y
        bpy.context.view_layer.update()
        r, c = (k // cols, k % cols) if elev < 90 else (rows - 1, 0)
        sl = (slice(r * px, (r + 1) * px), slice(c * px, (c + 1) * px))

        scene.render.engine = "BLENDER_WORKBENCH"
        scene.display.shading.light = "FLAT"
        scene.display.shading.color_type = "TEXTURE"
        scene.display.render_aa = "16"
        scene.view_settings.view_transform = "Standard"
        scene.view_layers[0].material_override = None
        albedo[sl] = render_to(scene, tmp)

        scene.render.engine = "CYCLES"
        scene.cycles.device = "CPU"
        scene.cycles.samples = 16
        scene.cycles.use_denoising = False
        scene.view_settings.view_transform = "Raw"
        scene.view_layers[0].material_override = nmat
        n = render_to(scene, tmp)
        n[..., 3] = albedo[sl][..., 3]  # one coverage for both atlases
        normal[sl] = n
    os.remove(tmp)
    save_rgba(albedo, job["out"] + "_albedo.png")
    save_rgba(normal, job["out"] + "_normal.png")
    with open(job["out"] + ".json", "w", encoding="utf-8") as f:
        # Blender (x, y, z) -> glTF (x, z, -y)
        json.dump({"center": [round(center.x, 4), round(center.z, 4), round(-center.y, 4)], "radius": round(radius, 4),
                   "cols": cols, "rows": rows, "view_px": px, "views": [[y, e] for y, e in vs]}, f)


def main():
    argv = sys.argv[sys.argv.index("--") + 1:]
    with open(argv[0], encoding="utf-8") as f:
        cfg = json.load(f)
    for job in cfg["jobs"]:
        render_job(cfg, job)
        print(f"impostor: {job['out']}", flush=True)


if __name__ == "__main__":
    main()
