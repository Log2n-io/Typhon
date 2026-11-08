"""Steampunk hover bike in the KayKit style (custom pack pilot).

Run inside Blender (MCP: exec(open(path).read())). Builds collection `custom.hoverbike` from primitives, every face UV'd
onto one cell of the KayKit RPG Tools palette (tools_bits_texture.png, 8 x 4 cells, vertical gradient light -> dark), so
it shares KayKit's colours and keeps one material (D21). Blender Z up, X forward; 1 unit = 1 m (KayKit mannequin 2.2 m).
"""
import math
import bpy
import bmesh
from mathutils import Vector, Matrix

PALETTE = r"C:/media/The Complete KayKit Collection v8/KayKit RPG Tools Bits 1.0/Assets/gltf/tools_bits_texture.png"
COLL = "custom.hoverbike"

# (column, row) in the 8 x 4 palette, row 0 at the top of the image. `fire` is the one cell flames.warm() takes from top
# to bottom (the glow: `flame: split`); brass's top fifth is warm too, so brass starts below it (WARM_SAFE).
C = {
    "iron": (0, 0), "white": (1, 0), "steel": (2, 0), "gunmetal": (3, 0), "charcoal": (4, 0),
    "copper": (5, 0), "copper_dark": (6, 0), "tan": (7, 0),
    "brass": (2, 1), "rust": (3, 1), "fire": (1, 1), "glass": (5, 1),
    "wood": (0, 2), "wood_dark": (4, 2), "leather": (7, 2), "cream": (5, 2),
}

WARM_SAFE = {"brass": 0.25}


def material():
    m = bpy.data.materials.get("kaykit_tools")
    if m:
        return m
    m = bpy.data.materials.new("kaykit_tools")
    m.use_nodes = True
    nt = m.node_tree
    bsdf = nt.nodes["Principled BSDF"]
    bsdf.inputs["Roughness"].default_value = 0.8
    tex = nt.nodes.new("ShaderNodeTexImage")
    tex.image = bpy.data.images.load(PALETTE, check_existing=True)
    tex.interpolation = "Closest"
    nt.links.new(tex.outputs["Color"], bsdf.inputs["Base Color"])
    return m


def collection():
    c = bpy.data.collections.get(COLL)
    if c:
        for o in list(c.objects):
            bpy.data.objects.remove(o, do_unlink=True)
    else:
        c = bpy.data.collections.new(COLL)
        bpy.context.scene.collection.children.link(c)
    return c


def paint(obj, cell, lo=0.12, hi=0.88):
    """UVs: u = the cell's centre column band, v = the gradient by each vertex's world height inside the object
    (top of the part = light end), squeezed to [lo, hi] of the cell so bilinear filtering never bleeds."""
    col, row = C[cell]
    lo = max(lo, WARM_SAFE.get(cell, 0.0))
    me = obj.data
    mw = obj.matrix_world
    zs = [(mw @ v.co).z for v in me.vertices]
    z0, z1 = min(zs), max(zs)
    span = max(z1 - z0, 1e-6)
    u = (col + 0.5) / 8
    v_top, v_bot = 1 - (row + lo) / 4, 1 - (row + hi) / 4
    uv = me.uv_layers.get("UVMap") or me.uv_layers.new(name="UVMap")
    for loop in me.loops:
        t = (zs[loop.vertex_index] - z0) / span
        uv.data[loop.index].uv = (u, v_bot + (v_top - v_bot) * t)


def finish(obj, cell, bevel=0.0, smooth=True, **kw):
    obj.data.materials.clear()
    obj.data.materials.append(material())
    if bevel:
        mod = obj.modifiers.new("bevel", "BEVEL")
        mod.width = bevel
        mod.segments = 1
        mod.limit_method = "ANGLE"
        bpy.context.view_layer.objects.active = obj
        bpy.ops.object.modifier_apply(modifier=mod.name)
    if smooth:
        bpy.context.view_layer.objects.active = obj
        obj.select_set(True)
        bpy.ops.object.shade_auto_smooth(angle=math.radians(35))
        obj.select_set(False)
    paint(obj, cell, **kw)
    return obj


def link(obj, coll):
    for c in obj.users_collection:
        c.objects.unlink(obj)
    coll.objects.link(obj)
    return obj


def box(coll, name, size, loc, cell, rot=(0, 0, 0), bevel=0.02, **kw):
    bpy.ops.mesh.primitive_cube_add(size=1, location=loc, rotation=rot)
    o = bpy.context.active_object
    o.name = name
    o.scale = size
    bpy.ops.object.transform_apply(location=False, rotation=False, scale=True)
    link(o, coll)
    return finish(o, cell, bevel, **kw)


def cyl(coll, name, r, depth, loc, cell, rot=(0, 0, 0), verts=12, bevel=0.015, r2=None, **kw):
    if r2 is None:
        bpy.ops.mesh.primitive_cylinder_add(vertices=verts, radius=r, depth=depth, location=loc, rotation=rot)
    else:
        bpy.ops.mesh.primitive_cone_add(vertices=verts, radius1=r, radius2=r2, depth=depth, location=loc, rotation=rot)
    o = bpy.context.active_object
    o.name = name
    link(o, coll)
    return finish(o, cell, bevel, **kw)


def torus(coll, name, R, r, loc, cell, rot=(0, 0, 0), major=14, minor=4, **kw):
    bpy.ops.mesh.primitive_torus_add(major_radius=R, minor_radius=r, major_segments=major, minor_segments=minor,
                                     location=loc, rotation=rot)
    o = bpy.context.active_object
    o.name = name
    link(o, coll)
    return finish(o, cell, 0, **kw)


def gear(coll, name, r, depth, loc, cell, rot, teeth=10):
    """A cog: a disc plus `teeth` boxes, joined."""
    parts = [cyl(coll, name, r, depth, (0, 0, 0), cell, verts=teeth, bevel=0.005)]
    for i in range(teeth):
        a = 2 * math.pi * i / teeth
        parts.append(box(coll, f"{name}_t{i}", (r * 0.28, r * 0.3, depth), (math.cos(a) * r, math.sin(a) * r, 0), cell,
                         rot=(0, 0, a), bevel=0))
    parts.append(cyl(coll, f"{name}_hub", r * 0.35, depth * 1.6, (0, 0, 0), "iron", verts=8, bevel=0.004))
    g = join(parts, name)
    g.rotation_euler = rot
    g.location = loc
    return g


def join(objs, name):
    bpy.ops.object.select_all(action="DESELECT")
    for o in objs:
        o.select_set(True)
    bpy.context.view_layer.objects.active = objs[0]
    bpy.ops.object.join()
    o = bpy.context.active_object
    o.name = name
    return o


def build():
    for o in list(bpy.context.scene.objects):
        o.select_set(False)
    coll = collection()
    R90 = math.pi / 2
    parts = []
    H = 0.30  # hover gap: the underside of the discs

    # Hover discs (front + rear): a gunmetal pod, a copper band, a glowing fire core underneath.
    for tag, x in (("front", 0.95), ("rear", -0.95)):
        z = H + 0.12
        parts += [
            cyl(coll, f"disc_{tag}", 0.42, 0.20, (x, 0, z), "gunmetal", verts=16, r2=0.36),
            torus(coll, f"band_{tag}", 0.40, 0.035, (x, 0, z + 0.03), "copper"),
            cyl(coll, f"core_{tag}", 0.26, 0.04, (x, 0, H - 0.005), "fire", verts=16, bevel=0),
            torus(coll, f"glow_{tag}", 0.38, 0.03, (x, 0, H + 0.015), "fire", major=20, minor=4),
            cyl(coll, f"cap_{tag}", 0.16, 0.08, (x, 0, z + 0.13), "brass", verts=12),
        ]
        for i in range(8):  # rivets around the pod
            a = 2 * math.pi * i / 8
            parts.append(cyl(coll, f"rivet_{tag}{i}", 0.025, 0.03,
                             (x + math.cos(a) * 0.34, math.sin(a) * 0.34, z + 0.105), "iron", verts=6, bevel=0))

    # Spine: a copper beam from the rear pod over the boiler to the steering head.
    parts.append(box(coll, "spine", (1.95, 0.22, 0.14), (0.0, 0, 0.88), "copper_dark", rot=(0, math.radians(-5), 0), bevel=0.03))
    parts.append(box(coll, "strut_rear", (0.12, 0.12, 0.42), (-0.95, 0, 0.72), "copper_dark", bevel=0.015))

    # Boiler: horizontal brass drum with iron bands, a fire-box in front, a copper dome on top.
    parts.append(cyl(coll, "boiler", 0.22, 0.85, (0.0, 0, 0.62), "brass", rot=(0, R90, 0), verts=16))
    for i, bx in enumerate((-0.33, 0.0, 0.33)):
        parts.append(cyl(coll, f"boiler_band{i}", 0.235, 0.05, (bx, 0, 0.62), "iron", rot=(0, R90, 0), verts=16, bevel=0))
    for i, bx in enumerate((-0.25, 0.3)):  # brackets hanging the boiler from the spine
        parts.append(box(coll, f"bracket{i}", (0.07, 0.2, 0.16), (bx, 0, 0.82), "copper_dark", bevel=0.01))
    parts.append(cyl(coll, "firebox", 0.21, 0.10, (0.46, 0, 0.62), "charcoal", rot=(0, R90, 0), verts=16))
    parts.append(cyl(coll, "fire_grate", 0.14, 0.04, (0.52, 0, 0.62), "fire", rot=(0, R90, 0), verts=12, bevel=0))
    parts.append(cyl(coll, "dome", 0.12, 0.14, (0.15, 0, 0.98), "copper", verts=12, r2=0.06))
    parts.append(cyl(coll, "whistle", 0.04, 0.12, (0.15, 0, 1.1), "brass", verts=6, bevel=0))
    parts.append(gear(coll, "gear_l", 0.15, 0.04, (-0.25, 0.24, 0.6), "brass", rot=(R90, 0, 0)))
    parts.append(gear(coll, "gear_r", 0.11, 0.04, (-0.05, -0.24, 0.52), "copper", rot=(R90, 0, 0), teeth=8))
    parts.append(cyl(coll, "gauge", 0.07, 0.04, (0.2, 0.2, 0.78), "cream", rot=(R90, 0, 0), verts=12, bevel=0.006))

    # Exhausts: two pipes swept up and back, copper trumpets.
    for side in (1, -1):
        y = 0.19 * side
        parts.append(cyl(coll, f"exhaust_{side}", 0.07, 0.85, (-0.75, y, 0.86), "iron",
                         rot=(0, math.radians(-62), 0), verts=8, bevel=0.005))
        parts.append(cyl(coll, f"trumpet_{side}", 0.13, 0.2, (-1.13, y, 1.07), "copper",
                         rot=(0, math.radians(-62), 0), verts=10, r2=0.075))

    # Seat on leather, wooden side boxes (saddle bags).
    parts.append(box(coll, "seat", (0.62, 0.30, 0.10), (-0.42, 0, 1.0), "leather", bevel=0.04))
    parts.append(box(coll, "seat_back", (0.10, 0.28, 0.16), (-0.75, 0, 1.09), "leather", bevel=0.03))
    for side in (1, -1):
        parts.append(box(coll, f"bag_{side}", (0.42, 0.14, 0.26), (-0.65, 0.27 * side, 0.82), "wood", bevel=0.025))
        parts.append(box(coll, f"bag_strap_{side}", (0.05, 0.15, 0.27), (-0.65, 0.275 * side, 0.82), "iron", bevel=0.005))

    # Steering: a head tube, fork down to the front pod, a curved bar with leather grips, a brass headlamp.
    parts.append(cyl(coll, "head", 0.095, 0.42, (0.86, 0, 0.98), "copper_dark", rot=(0, math.radians(-18), 0), verts=10))
    for side in (1, -1):
        parts.append(cyl(coll, f"fork_{side}", 0.068, 0.42, (0.93, 0.13 * side, 0.68), "steel",
                         rot=(0, math.radians(-12), 0), verts=8, bevel=0.004))
    parts.append(cyl(coll, "bar", 0.05, 0.82, (0.80, 0, 1.22), "steel", rot=(R90, 0, 0), verts=8, bevel=0.004))
    for side in (1, -1):
        parts.append(cyl(coll, f"grip_{side}", 0.068, 0.18, (0.80, 0.38 * side, 1.22), "leather", rot=(R90, 0, 0), verts=8))
    parts.append(cyl(coll, "lamp", 0.11, 0.18, (1.06, 0, 1.06), "brass", rot=(0, R90, 0), verts=12, r2=0.13))
    parts.append(cyl(coll, "lamp_lens", 0.10, 0.03, (1.16, 0, 1.06), "cream", rot=(0, R90, 0), verts=12, bevel=0))

    bike = join(parts, "hoverbike")
    bpy.ops.object.transform_apply(location=True, rotation=False, scale=False)  # origin back to the world origin
    # glTF: +Y up, the model's front along +Z (KayKit convention after export: -Y Blender forward ... keep X, rotate below).
    bike.rotation_euler = (0, 0, R90)  # forward = Blender +Y = glTF -Z
    bpy.ops.object.transform_apply(location=False, rotation=True, scale=False)
    return {"object": bike, "tris": sum(len(p.vertices) - 2 for p in bike.data.polygons), "dims": list(bike.dimensions)}


if __name__ == "__main__":
    result = {k: v for k, v in build().items() if k != "object"}
