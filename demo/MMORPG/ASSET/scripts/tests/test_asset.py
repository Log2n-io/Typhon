"""Unit tests of the asset pipeline: python -m unittest discover -s scripts/tests (from demo/MMORPG/ASSET)."""

import json
import os
import struct
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import asset  # noqa: E402
import gltfio  # noqa: E402
import tiles  # noqa: E402


def tiny_gltf(translation=(0.0, 0.0, 0.0), scale=(1.0, 1.0, 1.0)):
    """One triangle, positions (0,0,0) (1,0,0) (0,2,0), under a node with the given transform."""
    positions = struct.pack("<9f", 0, 0, 0, 1, 0, 0, 0, 2, 0)
    doc = {
        "asset": {"version": "2.0"},
        "scene": 0,
        "scenes": [{"nodes": [0]}],
        "nodes": [{"name": "n", "mesh": 0, "translation": list(translation), "scale": list(scale)}],
        "meshes": [{"primitives": [{"attributes": {"POSITION": 0}}]}],
        "accessors": [{"bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3",
                       "min": [0, 0, 0], "max": [1, 2, 0]}],
        "bufferViews": [{"buffer": 0, "byteLength": len(positions)}],
        "buffers": [{"byteLength": len(positions)}],
    }
    return doc, positions


class NamingTests(unittest.TestCase):
    def test_variant_folder_token_is_removed_and_becomes_the_suffix(self):
        e = asset.name_source("KayKit Forest Nature Pack 1.0/Assets/gltf/Color1/Bush_1_A_Color1.gltf")
        self.assertEqual(e["id"], "kk.forest.bush_1_a.color1")
        self.assertIn("variant:color1", e["tags"])

    def test_variant_token_in_the_middle(self):
        e = asset.name_source("KayKit Platformer Pack 1.0/Assets/gltf/blue/banner_blue_accent.gltf")
        self.assertEqual(e["id"], "kk.platformer.banner_accent.blue")

    def test_group_drop_rig_and_size_tags(self):
        e = asset.name_source("KayKit Medieval Hexagon Pack 1.0.1/Assets/gltf/tiles/rivers/waterless/"
                              "hex_river_A_waterless.gltf")
        self.assertEqual(e["id"], "kk.hex.hex_river_a.waterless")
        self.assertIn("group:tiles.rivers", e["tags"])
        e = asset.name_source("KayKit Mystery Monthly Series 4 (1.1)/1 - July 2023 - Orc Raider/character/OrcRaider.glb")
        self.assertEqual(e["id"], "kk.mm4.orcraider")
        self.assertIn("drop:orc_raider", e["tags"])
        e = asset.name_source("KayKit Adventurers 2.0/Assets/gltf/mug_full_Large.gltf")
        self.assertIn("size:large", e["tags"])
        e = asset.name_source("KayKit Character Animations 1.1/Animations/gltf/Rig_Large/Rig_Large_General.glb")
        self.assertEqual(e["id"], "kk.anim.rig_large_general")
        self.assertIn("rig:large", e["tags"])


class GltfTests(unittest.TestCase):
    def test_glb_round_trip_is_deterministic(self):
        doc, binary = tiny_gltf()
        a = gltfio.write_glb(doc, binary)
        self.assertEqual(a, gltfio.write_glb(doc, binary))
        doc2, bin2 = gltfio.read_glb(a)
        self.assertEqual(doc2, doc)
        self.assertEqual(bin2[: len(binary)], binary)
        self.assertEqual(len(a) % 4, 0)

    def test_stats_apply_node_transform(self):
        doc, _ = tiny_gltf(translation=(10, 0, 0), scale=(2, 2, 2))
        s = gltfio.stats(doc)
        self.assertEqual((s["triangles"], s["vertices"], s["draw_calls"]), (1, 3, 1))
        self.assertEqual(s["bounds"], [[10, 0, 0], [12, 4, 0]])

    def test_skinned_mesh_bounds_ignore_the_node_transform(self):
        doc, _ = tiny_gltf(translation=(10, 0, 0))
        doc["nodes"][0]["skin"] = 0
        doc["skins"] = [{"joints": [0]}]
        self.assertEqual(gltfio.stats(doc)["bounds"], [[0, 0, 0], [1, 2, 0]])

    def test_root_scale_wraps_the_scene_and_scales_bounds(self):
        doc, _ = tiny_gltf(translation=(1, 0, 0))
        scaled = gltfio.with_root_scale(doc, 4.0, "kk_world_scale")
        self.assertEqual(scaled["scenes"][0]["nodes"], [1])
        self.assertEqual(scaled["nodes"][1], {"name": "kk_world_scale", "scale": [4.0, 4.0, 4.0], "children": [0]})
        self.assertEqual(gltfio.stats(scaled)["bounds"], [[4, 0, 0], [8, 8, 0]])
        self.assertEqual(doc["scenes"][0]["nodes"], [0])  # caller's dict untouched

    def test_merge_as_lods_names_levels_and_shares_identical_materials(self):
        def level(tris_scale):
            doc, binary = tiny_gltf(scale=(tris_scale, 1, 1))
            doc["materials"] = [{"name": "forest", "pbrMetallicRoughness": {"baseColorTexture": {"index": 0}}}]
            doc["textures"] = [{"source": 0, "sampler": 0}]
            doc["images"] = [{"uri": "kk.forest.forest_texture-1.png"}]
            doc["samplers"] = [{"magFilter": 9729}]
            doc["meshes"][0]["primitives"][0]["material"] = 0
            return doc, binary
        merged, binary = gltfio.merge_as_lods([level(1), level(2)], ["lod0", "lod1"])
        names = [merged["nodes"][i]["name"] for i in merged["scenes"][0]["nodes"]]
        self.assertEqual(names, ["lod0", "lod1"])
        self.assertEqual((len(merged["materials"]), len(merged["textures"]), len(merged["images"])), (1, 1, 1))
        self.assertEqual(len(merged["meshes"]), 2)
        self.assertEqual(merged["meshes"][1]["primitives"][0]["attributes"]["POSITION"], 1)
        self.assertEqual(merged["bufferViews"][1]["byteOffset"], 48)  # second level's buffer, 16-aligned after 36 B
        lod1 = merged["scenes"][0]["nodes"][1]
        self.assertEqual(gltfio.node_triangles(merged, lod1), 1)

    def test_merge_buffers_rebases_views(self):
        doc = {"bufferViews": [{"buffer": 0, "byteLength": 3}, {"buffer": 1, "byteOffset": 1, "byteLength": 2}],
               "buffers": [{"byteLength": 3}, {"byteLength": 3}]}
        merged, data = gltfio.merge_buffers(doc, [b"abc", b"xyz"])
        self.assertEqual(merged["bufferViews"][1], {"buffer": 0, "byteOffset": 17, "byteLength": 2})
        self.assertEqual(data[17:19], b"yz")
        self.assertEqual(doc["bufferViews"][1]["buffer"], 1)  # caller's dict untouched


class CurationTests(unittest.TestCase):
    PROPS = {
        "scatter_defaults": {"rock": {"spacing_m": 0.3, "spacing_footprint_factor": 2.0, "slope_max_deg": 45,
                                      "align_normal": True, "yaw_deg": [0, 360], "scale": [0.7, 1.4]}},
        "rules": [{"match": r"^kk\.forest\.", "use": "dressing"},
                  {"match": r"^kk\.forest\.rock_", "class": "rock", "biome": ["arid", "alpine"], "use": "scatter",
                   "scatter": "rock"}],
    }

    def setUp(self):
        import re
        for r in self.PROPS["rules"]:
            r["_re"] = re.compile(r["match"])

    def test_later_rules_override_field_by_field(self):
        cur = asset.curate("kk.forest.rock_1_a.color1", self.PROPS)
        self.assertEqual(asset.curated_tags(cur), ["class:rock", "biome:arid", "biome:alpine", "use:scatter"])
        self.assertEqual(asset.curated_tags(asset.curate("kk.forest.tree_1_a.color1", self.PROPS)), ["use:dressing"])
        self.assertEqual(asset.curate("kk.city.x", self.PROPS), {})

    def test_a_drop_rule_uncurates_whatever_matched_before(self):
        import re
        props = {"rules": self.PROPS["rules"] + [{"match": r"^kk\.forest\.rock_1_mesh$", "drop": True}]}
        props["rules"][-1]["_re"] = re.compile(props["rules"][-1]["match"])
        self.assertEqual(asset.curate("kk.forest.rock_1_mesh", props), {})
        self.assertEqual(asset.curate("kk.forest.rock_1_a.color1", props)["class"], "rock")

    def test_batching_invariant_one_material_one_texture_set_per_pack(self):
        ok = [("kk.f.a", "f", 1, ["t-1.png"]), ("kk.f.b", "f", 1, ["t-1.png"]), ("kk.h.a", "h", 1, ["u-1.png"])]
        self.assertEqual(asset.check_batchable(ok), [])
        bad = asset.check_batchable(ok + [("kk.f.c", "f", 0, []), ("kk.h.b", "h", 2, ["u-1.png"])])
        self.assertEqual(len(bad), 3)  # kk.f.c no material, kk.h.b two materials, pack f two texture sets
        self.assertTrue(any(b.startswith("pack f:") and "(2, e.g. kk.f.a)" in b for b in bad))

    def test_spacing_is_the_larger_of_floor_and_footprint_factor(self):
        cur = asset.curate("kk.forest.rock_1_a.color1", self.PROPS)
        self.assertEqual(asset.scatter_hints(cur, self.PROPS, 1.0)["spacing_m"], 2.0)
        self.assertEqual(asset.scatter_hints(cur, self.PROPS, 0.1)["spacing_m"], 0.3)

    def test_footprint_is_the_largest_xz_radius_at_world_scale(self):
        doc, binary = tiny_gltf(translation=(1, 0, 0))
        self.assertEqual(gltfio.footprint(doc, binary), 2.0)  # vertex (1,0,0) moved to x = 2
        self.assertEqual(gltfio.footprint(gltfio.with_root_scale(doc, 3.0, "s"), binary), 6.0)


class TextureBindingTests(unittest.TestCase):
    def test_untextured_material_named_like_a_shipped_png_gets_it(self):
        with tempfile.TemporaryDirectory() as src:
            os.makedirs(os.path.join(src, "Pack", "drop", "character"))
            os.makedirs(os.path.join(src, "Pack", "drop", "textures"))
            os.makedirs(os.path.join(src, "Pack", "other", "textures"))
            for d in ("drop", "other"):
                with open(os.path.join(src, "Pack", d, "textures", "orc_texture_A.png"), "wb") as f:
                    f.write(d.encode())
            doc = {"materials": [{"name": "orc_texture_A", "pbrMetallicRoughness": {"metallicFactor": 0}}]}
            images = {}
            asset._PNG_INDEX.clear()
            bound = asset.bind_named_textures(doc, images, src, "Pack/drop/character/Orc.glb")
            self.assertEqual(bound, ["Pack/drop/textures/orc_texture_A.png"])  # the nearest of the two
            self.assertEqual(images[0], ("orc_texture_A.png", b"drop"))
            self.assertEqual(doc["materials"][0]["pbrMetallicRoughness"]["baseColorTexture"], {"index": 0})
            self.assertEqual(asset.check_textures_resolve("x", "character", doc, images), [])

    def test_unresolved_texture_and_white_character_material_are_reported(self):
        doc = {"images": [{"uri": "missing.png"}], "textures": [{"source": 0}],
               "materials": [{"name": "a", "pbrMetallicRoughness": {"baseColorTexture": {"index": 0}}},
                             {"name": "white", "pbrMetallicRoughness": {}},
                             {"name": "glow", "emissiveFactor": [1, 1, 1]}]}
        bad = asset.check_textures_resolve("x", "character", doc, {})
        self.assertEqual(len(bad), 2)
        self.assertIn("unresolved", bad[0])
        self.assertIn("renders white", bad[1])
        self.assertEqual(len(asset.check_textures_resolve("x", "prop", doc, {})), 1)  # only characters need a colour


class TileTests(unittest.TestCase):
    SHARED = {"wall": ["-x", "+x"], "wall_half": ["+x"], "wall_half_endcap": ["-x"], "wall_corner": ["-x", "+z"],
              "wall_tsplit": ["-x", "+x", "+z"], "wall_crossing": ["-x", "+x", "-z", "+z"], "wall_doorway": ["-x", "+x"],
              "wall_gated": ["-x", "+x"], "wall_pillar": ["-x", "+x"], "pillar": []}

    def test_rotation_test_vector(self):
        self.assertEqual([tiles.rotate_covers(["-x", "+z"], q) for q in range(4)],
                         [["-x", "+z"], ["+z", "+x"], ["+x", "-z"], ["-z", "-x"]])

    def test_covers_of_a_synthetic_wall_along_x(self):
        # a 4 m wall along X through the origin, 1 m thick like the pack's: its top face spans z in [-0.5, 0.5]
        a, b, c, d = (-2, 4, -0.5), (2, 4, -0.5), (2, 4, 0.5), (-2, 4, 0.5)
        bins = tiles.floor_plan([(a, b, c), (a, c, d)])
        self.assertEqual(tiles.derive_covers(bins), ["-x", "+x"])

    def test_shared_covers_measured_on_the_published_pieces(self):
        """The fixed list DUNGN's T2 test compares with (06-tiles.md): measured from the real GLBs."""
        cat = asset.latest_catalogue()
        if not cat or "kk.dungeon.wall" not in cat["assets"]:
            self.skipTest("no published set")
        for name, expected in self.SHARED.items():
            a = cat["assets"][f"kk.dungeon.{name}"]
            with open(os.path.join(asset.OUT, a["glb"]), "rb") as f:
                doc, binary = gltfio.read_glb(f.read())
            self.assertEqual(tiles.derive_covers(tiles.floor_plan(tiles.triangles(doc, binary))), expected, name)


class RigTests(unittest.TestCase):
    MEDIUM = {f"j{i}": [0.0, 0.1 * i, 0.0] for i in range(23)}
    LARGE = {f"j{i}": [0.0, 0.2 * i, 0.0] for i in range(23)}

    def test_rig_is_matched_by_rest_pose_not_names(self):
        rigs = {"medium": self.MEDIUM, "large": self.LARGE}
        self.assertEqual(asset.match_rig(dict(self.LARGE), rigs), ("large", []))
        self.assertEqual(asset.match_rig(dict(self.MEDIUM), rigs), ("medium", []))

    def test_one_differing_joint_is_reported(self):
        rest = dict(self.LARGE, j5=[0.0, 9.0, 0.0])
        self.assertEqual(asset.match_rig(rest, {"large": self.LARGE}), ("large", ["j5"]))

    def test_no_match(self):
        rest = {k: [1.0, 1.0, 1.0] for k in self.LARGE}
        self.assertEqual(asset.match_rig(rest, {"large": self.LARGE}), (None, []))


class PublishTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.saved = asset.OUT, asset.REVISIONS
        asset.OUT = self.tmp.name
        asset.REVISIONS = os.path.join(self.tmp.name, "revisions.json")

    def tearDown(self):
        asset.OUT, asset.REVISIONS = self.saved
        self.tmp.cleanup()

    def test_new_bytes_under_a_published_name_are_refused(self):
        pub = asset.Publisher(None)
        pub.put("a-1.glb", b"one")
        self.assertEqual(pub.unbumped, [])
        again = asset.Publisher({"sha256": dict(pub.sha)})
        again.put("a-1.glb", b"one")  # same bytes: fine, nothing rewritten
        again.put("a-1.glb", b"two")
        self.assertEqual(again.unbumped, ["a-1.glb"])
        with open(os.path.join(self.tmp.name, "a-1.glb"), "rb") as f:
            self.assertEqual(f.read(), b"one")

    def test_format_revision_needs_its_changelog_entry_before_publishing(self):
        saved = asset.FORMAT_DOC
        asset.FORMAT_DOC = os.path.join(self.tmp.name, "ASSET_FORMAT.md")
        try:
            with open(asset.FORMAT_DOC, "w", encoding="utf-8") as f:
                f.write("# x\n\n**Format revision 5** (date).\n\n### Revision 4: old\n")
            with self.assertRaises(asset.IndexError_):
                asset.format_revision()
            with open(asset.FORMAT_DOC, "a", encoding="utf-8") as f:
                f.write("### Revision 5: new\n")
            self.assertEqual(asset.format_revision(), 5)
        finally:
            asset.FORMAT_DOC = saved

    def test_texture_bump_cascades_to_the_glbs_naming_it(self):
        asset.save_revisions({"assets": {"a": 1, "b": 3, "c": 1}, "textures": {"t": 1}})
        cat = {"schema": 1, "version": 1, "assets": {
            "a": {"textures": ["t-1.png"]}, "b": {"textures": ["t-1.png"]}, "c": {"textures": []}},
            "textures": {"t": {"file": "t-1.png"}}, "sha256": {}}
        with open(os.path.join(self.tmp.name, "catalogue-1.json"), "w") as f:
            json.dump(cat, f)
        with open(os.path.join(self.tmp.name, "catalogue.json"), "w") as f:
            json.dump({"schema": 1, "version": 1, "catalogue": "catalogue-1.json"}, f)
        asset.bump(["t", "a"])
        self.assertEqual(asset.load_revisions(), {"assets": {"a": 2, "b": 4, "c": 1}, "textures": {"t": 2}})


if __name__ == "__main__":
    unittest.main()
