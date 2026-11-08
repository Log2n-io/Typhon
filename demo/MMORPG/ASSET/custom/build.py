"""Builds every custom model and exports it as a glTF source for `asset.py index` (custom packs).

Headless: blender -b --factory-startup -P custom/build.py            (all models)
          blender -b --factory-startup -P custom/build.py -- hoverbike
Inside a running Blender (MCP): exec(open(<this file>).read(), {"__name__": "__main__", "ARGS": ["hoverbike"]})

Each model is a script `custom/<pack folder>/<name>.py` with `build() -> {"object": <bpy object>, ...}`. The output is
`build/custom/<pack folder>/<name>.gltf` (+ .bin + the palette PNG next to it): the same shape as a KayKit pack, so the
pipeline names it `cu.<pack>.<name>` and processes it like any other source. The scripts are the source of truth (git);
the exported files are build output (never committed).
"""
import os
import sys

import bpy

HERE = os.path.dirname(os.path.abspath(globals().get("__file__") or os.path.join(
    os.environ.get("MMORPG_ASSET", r"C:\Dev\github\Typhon\.claude\worktrees\mmorpg\demo\MMORPG\ASSET"), "custom", "build.py")))
OUT = os.path.join(os.path.dirname(HERE), "build", "custom")
# Script folder -> pack folder name (the key of PACKS / CUSTOM_PACKS in asset.py).
PACK_FOLDERS = {"steam": "Custom Steampunk"}


def models(only):
    for sub, folder in PACK_FOLDERS.items():
        d = os.path.join(HERE, sub)
        for fn in sorted(os.listdir(d)):
            name = fn[:-3]
            if fn.endswith(".py") and not fn.startswith("_") and (not only or name in only):
                yield os.path.join(d, fn), folder, name


def export(obj, path):
    bpy.ops.object.select_all(action="DESELECT")
    obj.select_set(True)
    bpy.context.view_layer.objects.active = obj
    bpy.ops.export_scene.gltf(filepath=path, export_format="GLTF_SEPARATE", use_selection=True, export_yup=True,
                              export_apply=True, export_materials="EXPORT", export_image_format="AUTO",
                              export_animations=False, export_extras=False)


def main(only):
    done = []
    for script, folder, name in models(only):
        g = {"__name__": "custom_model", "__file__": script}
        exec(compile(open(script, encoding="utf-8").read(), script, "exec"), g)
        info = g["build"]()
        os.makedirs(os.path.join(OUT, folder), exist_ok=True)
        path = os.path.join(OUT, folder, name + ".gltf")
        export(info["object"], path)
        done.append({"model": name, "path": path, "tris": info["tris"], "dims": info["dims"]})
    return done


if __name__ == "__main__":
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else globals().get("ARGS", [])
    result = {"exported": main(set(argv))}
    print(result)
