"""Unit tests of the asset pipeline: python -m unittest discover -s scripts/tests (from demo/MMORPG/ASSET)."""

import json
import math
import os
import struct
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import asset  # noqa: E402
import gltfio  # noqa: E402

# R7: tests over 0.3 s (real sockets, load) run only with ASSET_SLOW=1 (before publishing), not on every edit.
SLOW = unittest.skipUnless(os.environ.get("ASSET_SLOW"), "slow category: set ASSET_SLOW=1")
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

    def test_batching_groups_kit_classes_and_per_drop_packs_by_texture(self):
        curated = [("kk.mm5.mushroom", "mm5", 1, ["witch.png"], "mushroom"),
                   ("kk.mm5.campfire_logs", "mm5", 1, ["caveman.png"], "clutter"),  # per-drop pack: no pack atlas
                   ("kk.adv.shotgun", "adv", 1, ["engineer.png"], "weapon"),
                   ("kk.adv.chest", "adv", 1, ["adv.png"], "clutter")]  # kit prop on another atlas: fine
        self.assertEqual(asset.check_batchable(curated), [])
        curated.append(("kk.adv.barrel", "adv", 1, ["other.png"], "clutter"))
        self.assertEqual(len(asset.check_batchable(curated)), 1)  # a pack atlas pack still has one texture set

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

    def test_an_unpublished_leftover_is_overwritten_but_any_catalogued_name_is_immutable(self):
        with open(os.path.join(self.tmp.name, "orphan-1.png"), "wb") as f:
            f.write(b"failed run")  # written by an index run that failed its final checks: no catalogue names it
        with open(os.path.join(self.tmp.name, "catalogue-1.json"), "w") as f:
            json.dump({"sha256": {"old-1.glb": asset.sha256(b"v1")}}, f)  # published once, dropped since
        with open(os.path.join(self.tmp.name, "catalogue-2.json"), "w") as f:
            json.dump({"sha256": {}}, f)
        pub = asset.Publisher({"sha256": {}}, asset.published_names())
        pub.put("orphan-1.png", b"good")
        pub.put("old-1.glb", b"v2")
        self.assertEqual(pub.unbumped, ["old-1.glb"])
        with open(os.path.join(self.tmp.name, "orphan-1.png"), "rb") as f:
            self.assertEqual(f.read(), b"good")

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


class CharLodTests(unittest.TestCase):
    """gltfpack drops application attributes: _FLAGS crosses every pass as COLOR_0 (08-characters.md 1.1.1)."""

    def test_flags_travel_as_color0_and_come_back(self):
        import charlod
        doc = {"meshes": [{"primitives": [{"attributes": {"POSITION": 0, "_FLAGS": 3}}, {"attributes": {"POSITION": 1}}]}]}
        charlod.carry_flags(doc, True)
        self.assertEqual(doc["meshes"][0]["primitives"][0]["attributes"], {"POSITION": 0, "COLOR_0": 3})
        self.assertEqual(doc["meshes"][0]["primitives"][1]["attributes"], {"POSITION": 1})
        charlod.carry_flags(doc, False)
        self.assertEqual(doc["meshes"][0]["primitives"][0]["attributes"], {"POSITION": 0, "_FLAGS": 3})

    def test_metallic_flag_is_the_authored_value_and_unset_glow_is_not_metallic(self):
        import charlod
        f = charlod.material_flags
        self.assertEqual(f({"emissiveFactor": [1, 1, 1]}), (255, 0, 0, 255))  # skeleton Glow: unset -> 0
        self.assertEqual(f({"pbrMetallicRoughness": {"baseColorTexture": {"index": 0}}}), (0, 255, 0, 255))  # paladin
        self.assertEqual(f({"emissiveFactor": [1, 0, 0], "pbrMetallicRoughness": {"metallicFactor": 0.5}}), (255, 128, 0, 255))
        self.assertEqual(f({"alphaMode": "BLEND", "pbrMetallicRoughness": {"metallicFactor": 0,
                                                                     "baseColorFactor": [1, 1, 1, 0.2]}}), (0, 0, 0, 51))

    def test_lod0_glow_gets_metallic_0_so_it_matches_the_merged_flags(self):
        import charlod
        doc = {"materials": [{"name": "Glow", "emissiveFactor": [1, 1, 1]},
                             {"name": "paladin_metallic", "pbrMetallicRoughness": {}},
                             {"name": "set", "emissiveFactor": [1, 0, 0], "pbrMetallicRoughness": {"metallicFactor": 0.4}}]}
        self.assertEqual(charlod.author_glow_metallic(doc), ["Glow"])
        self.assertEqual([charlod.material_flags(m)[1] for m in doc["materials"]], [0, 255, 102])
        self.assertNotIn("metallicFactor", doc["materials"][1]["pbrMetallicRoughness"])

    @staticmethod
    def two_levels(lod1_normal=(0.0, 0.0, 1.0), lod1_roughness=0.5):
        import charlod
        doc = {"accessors": [], "bufferViews": [], "materials": [
            {"name": "m", "pbrMetallicRoughness": {"baseColorTexture": {"index": 0}, "metallicFactor": 0,
                                                    "roughnessFactor": 0.5}, "doubleSided": True},
            {"name": "m_merged", "pbrMetallicRoughness": {"baseColorTexture": {"index": 1}, "metallicFactor": 0,
                                                           "roughnessFactor": lod1_roughness}, "doubleSided": True}]}
        binary = bytearray()
        pos = [(0.0, 0.0, 0.0), (1.0, 0.0, 0.0), (0.0, 1.0, 0.0)]
        uv = [(0.1, 0.1), (0.2, 0.1), (0.1, 0.2)]

        def prim(normal, material):
            return {"attributes": {"POSITION": charlod.append_accessor(doc, binary, pos, 5126, "VEC3"),
                                   "NORMAL": charlod.append_accessor(doc, binary, [normal] * 3, 5126, "VEC3"),
                                   "TEXCOORD_0": charlod.append_accessor(doc, binary, uv, 5126, "VEC2")},
                    "material": material}
        doc["meshes"] = [{"primitives": [prim((0.0, 0.0, 1.0), 0)]}, {"primitives": [prim(lod1_normal, 1)]},
                         {"primitives": [prim(lod1_normal, 1)]}]
        doc["nodes"] = [{"name": "a", "mesh": 0}, {"name": "b", "mesh": 1}, {"name": "c", "mesh": 2},
                        {"name": "lod0", "children": [0]}, {"name": "lod1", "children": [1]}, {"name": "lod2", "children": [2]}]
        return doc, bytes(binary)

    def test_merged_levels_validate_against_lod0(self):
        import charlod
        doc, binary = self.two_levels()
        report = charlod.validate_levels(doc, binary)
        self.assertEqual(report["lod1"]["within_5_deg"], 1.0)
        self.assertEqual(report["lod1"]["material_diff"], [])
        with self.assertRaisesRegex(charlod.CharLodError, "normals drift"):
            charlod.validate_levels(*self.two_levels(lod1_normal=(0.0, 1.0, 0.0)))
        with self.assertRaisesRegex(charlod.CharLodError, "roughnessFactor"):
            charlod.validate_levels(*self.two_levels(lod1_roughness=0.9))
        charlod.validate_levels(*self.two_levels(lod1_roughness=0.500000001))  # gltfpack's float printing

    def test_a_source_color0_is_refused_not_mistaken_for_flags(self):
        import charlod
        doc = {"meshes": [{"primitives": [{"attributes": {"POSITION": 0, "COLOR_0": 2, "_FLAGS": 3}}]}]}
        with self.assertRaises(charlod.CharLodError):
            charlod.carry_flags(doc, True)


class RegionTests(unittest.TestCase):
    """Region cells (08-characters.md §2): the swatch grid is fitted, not read off the cuts."""

    @staticmethod
    def atlas(columns, w=256, h=256):
        """columns: [(x0, x1, top_rgb, bottom_rgb)] vertical gradients over the full height."""
        rows = []
        for y in range(h):
            row = bytearray(w * 3)
            for x0, x1, top, bottom in columns:
                c = bytes(round(t + (b - t) * y / (h - 1)) for t, b in zip(top, bottom))
                for x in range(x0, x1):
                    row[x * 3: x * 3 + 3] = c
            rows.append(row)
        import regions
        return regions.Img(w=w, h=h, n=3, rows=rows)

    def test_identical_neighbours_and_highlight_strips_still_give_the_128_grid(self):
        import regions
        grey, red, strip = ((180, 180, 180), (80, 80, 80)), ((240, 60, 60), (120, 0, 40)), ((200, 200, 200), (100, 100, 100))
        blue = ((90, 160, 240), (20, 30, 120))
        # cells: grey | grey + highlight strip | red | blue (a grid is only fitted where distinct swatches show it)
        img = self.atlas([(0, 128, *grey), (128, 236, *grey), (236, 256, *strip), (256, 384, *red), (384, 512, *blue)],
                         w=512)
        leaves = regions.segment(img)
        self.assertIn((0, 0, 236, 256), leaves)  # the cut merged the identical neighbours
        self.assertIn((236, 0, 256, 256), leaves)  # and split the strip off
        units, unit = regions.fit_grid(leaves, (512, 256))
        self.assertEqual(unit, (128, 256))
        self.assertEqual(units, [(0, 0, 128, 256), (128, 0, 256, 256), (256, 0, 384, 256), (384, 0, 512, 256)])
        img2 = self.atlas([(0, 128, *grey), (128, 256, *red)])
        self.assertEqual(regions.fit_grid(regions.segment(img2), (256, 256))[1], (128, 256))

    def test_a_swatch_is_a_vertical_gradient(self):
        import regions
        img = self.atlas([(0, 256, (250, 200, 170), (240, 160, 120))])
        self.assertTrue(regions.uniform(img, (0, 0, 256, 256)))
        img = self.atlas([(0, 100, (0, 0, 0), (0, 0, 0)), (100, 256, (255, 255, 255), (255, 255, 255))])
        self.assertFalse(regions.uniform(img, (0, 0, 256, 256)))
        self.assertTrue(regions.uniform(img, (0, 0, 256, 256), masked=[(0, 0, 100, 256)]))


class RegionLabelTests(unittest.TestCase):
    """Publishing `regions` (revision 14): every sampled cell labelled, painted cells fixed, rects normalised."""
    CELLS = {"size": [256, 256], "grid_px": [128, 256],
             "cells": [{"key": "0,0", "px": [0, 0, 128, 256], "used": 12}, {"key": "128,0", "px": [128, 0, 256, 256], "used": 0}],
             "painted": [{"material": "Glow", "px": [240, 240, 256, 256]}]}

    def test_labelled_cells_and_painted_cells(self):
        import regions
        block, missing = regions.labelled(self.CELLS, {"0,0": "skin"}, has_atlas=True)
        self.assertEqual(missing, [])
        self.assertEqual(block["cells"], [{"rect": [0.0, 0.0, 0.5, 1.0], "region": "skin"},
                                          {"rect": [0.9375, 0.9375, 1.0, 1.0], "region": "fixed", "painted": "Glow"}])
        self.assertEqual(regions.labelled(self.CELLS, {"0,0": "skin"}, has_atlas=False)[0]["cells"],
                         [{"rect": [0.0, 0.0, 0.5, 1.0], "region": "skin"}])

    def test_cells_carry_linear_luminance_and_gradient_ends(self):
        import regions
        rows = [bytearray([255, 255, 255] * 128 + [0, 0, 0] * 128) if y < 128 else bytearray([188, 188, 188] * 128 + [0, 0, 0] * 128)
                for y in range(256)]
        img = regions.Img(w=256, h=256, n=3, rows=rows)
        block, _ = regions.labelled(self.CELLS, {"0,0": "skin"}, has_atlas=False, atlas=img)
        c = block["cells"][0]
        self.assertAlmostEqual(c["base_lum"], (1.0 + regions._linear(188.0)) / 2, places=3)  # ~0.75, not sRGB 0.87
        self.assertEqual(c["top"], [1.0, 1.0, 1.0])
        self.assertEqual(c["bottom"], [round(regions._linear(188.0), 4)] * 3)

    def test_an_unlabelled_sampled_cell_is_reported_and_an_unknown_region_refused(self):
        import regions
        self.assertEqual(regions.labelled(self.CELLS, {"128,0": "hair"}, has_atlas=False)[1], ["0,0"])
        with self.assertRaises(ValueError):
            regions.labelled(self.CELLS, {"0,0": "cape"}, has_atlas=False)

    def test_label_keys_drop_the_published_revision(self):
        with tempfile.TemporaryDirectory() as d:
            os.makedirs(os.path.join(d, "curation"))
            with open(os.path.join(d, "curation", "regions.json"), "w") as f:
                json.dump({"kk.adv.knight_texture-1.png": {"0,0": "skin"}, "kk.x.t": {"0,0": "hair"}}, f)
            old, asset.ROOT = asset.ROOT, d
            try:
                self.assertEqual(asset.load_region_labels(), {"kk.adv.knight_texture": {"0,0": "skin"}, "kk.x.t": {"0,0": "hair"}})
            finally:
                asset.ROOT = old


class SlotTests(unittest.TestCase):
    """Part slots, sockets and sheaths (revision 20, 08-characters.md §3-5)."""
    RULES = [{"suffix": "Body|Chest", "slot": "body"}, {"suffix": "Head|Skull|Eyes|Jaw", "slot": "head"},
             {"suffix": "HelmetVisor", "slot": "headwear", "requires": ["headwear"]},
             {"suffix": "Helmet|Hat", "slot": "headwear"}, {"suffix": "Shoulderpad", "slot": "shoulder"}]

    @staticmethod
    def doc(nodes):
        import charlod
        doc, binary = {"accessors": [], "bufferViews": [], "meshes": [], "nodes": []}, bytearray()
        for name, pts in nodes:
            acc = charlod.append_accessor(doc, binary, pts, 5126, "VEC3")
            doc["meshes"].append({"primitives": [{"attributes": {"POSITION": acc}}]})
            doc["nodes"].append({"name": name, "mesh": len(doc["meshes"]) - 1})
        return doc, bytes(binary)

    def test_suffix_rules_replaces_requires_unsided_shoulder_and_fallback(self):
        import slots
        rules = slots.compile_rules(self.RULES)
        doc, b = self.doc([("Ninja_Chest", [(0, 1, 0)]), ("Paladin_Helmet", [(0, 2, 0)]), ("Knight_HelmetVisor", [(0, 2, 0)]),
                           ("OrcBrute_Shoulderpad", [(0.4, 1.5, 0), (0.5, 1.5, 0)]), ("Clanker_Antenna", [(0, 3, 0)])])
        parts, unmatched = slots.part_slots(doc, b, rules)
        self.assertEqual(parts, [{"node": "Ninja_Chest", "slot": "body"},
                                 {"node": "Paladin_Helmet", "slot": "headwear", "replaces": ["head"]},
                                 {"node": "Knight_HelmetVisor", "slot": "headwear", "requires": ["headwear"], "replaces": ["head"]},
                                 {"node": "OrcBrute_Shoulderpad", "slot": "shoulder.l"},  # +X = the character's left
                                 {"node": "Clanker_Antenna", "slot": "extra"}])
        self.assertEqual(unmatched, ["Clanker_Antenna"])
        doc, b = self.doc([("Mage_Skull", [(0, 2, 0)]), ("Mage_Hat", [(0, 3, 0)])])
        self.assertNotIn("replaces", slots.part_slots(doc, b, rules)[0][1])  # a skull is a head: the hat replaces nothing

    def test_rest_rotation_premise_only_on_offset_joints(self):
        import slots
        ident = [[1, 0, 0, 0], [0, 1, 0, 0], [0, 0, 1, 0], [0, 0, 0, 1]]
        flipped = [[-1, 0, 0, 0], [0, 1, 0, 0], [0, 0, -1, 0], [0, 0, 0, 1]]
        world = {"chest": ident, "hips": ident, "head": ident, "handslot.l": flipped}
        self.assertEqual(slots.rest_rotation_error(world), 0)  # a rotated hand slot is fine: its sockets are its own frame
        self.assertEqual(slots.rotated_joints(world), ["handslot.l"])
        world["chest"] = flipped
        self.assertEqual(slots.rest_rotation_error(world), 2)

    def test_head_top_chest_and_feet_sockets(self):
        import charlod
        import slots
        doc = {"nodes": [{"name": "body", "mesh": 0}, {"name": "head", "mesh": 1}], "meshes": [], "accessors": [],
               "bufferViews": [], "buffers": [{"byteLength": 0}]}
        binary = bytearray()
        for lo, hi in (((-0.4, 0.0, -0.3), (0.4, 1.5, 0.25)), ((-0.3, 1.5, -0.3), (0.3, 2.2, 0.3))):
            pts = [(x, y, z) for x in (lo[0], hi[0]) for y in (lo[1], hi[1]) for z in (lo[2], hi[2])]
            doc["meshes"].append({"primitives": [{"attributes": {"POSITION": charlod.append_accessor(doc, binary, pts, 5126, "VEC3")}}]})
        world = {j: [[1, 0, 0, x], [0, 1, 0, y], [0, 0, 1, z], [0, 0, 0, 1]] for j, (x, y, z) in
                 {"root": (0, 0, 0), "chest": (0, 1.2, 0), "hips": (0, 0.8, 0), "head": (0, 1.6, 0), "handslot.r": (-0.5, 1, 0),
                  "handslot.l": (0.5, 1, 0)}.items()}
        sk = slots.sockets(doc, bytes(binary), [{"node": "body", "slot": "body"}, {"node": "head", "slot": "head"}], world)
        self.assertEqual(sk["head_top"], {"joint": "head", "pos": [0, 0.6, 0], "rot": [0, 0, 0, 1]})  # 2.2 - 1.6
        self.assertEqual(sk["chest"]["pos"], [0, 0, 0.25])  # the body's front surface
        self.assertEqual(sk["feet"], {"joint": "root", "pos": [0, 0, 0], "rot": [0, 0, 0, 1]})  # the root never bobs

    def test_root_on_ground_check(self):
        entries = [{"id": aid, "source": "x"} for aid in asset.ROOT_CHECK]
        self.assertEqual(asset.check_root_on_ground("", entries, lambda aid, clip: [0.0, 0.004, -0.003]), [])
        bad = asset.check_root_on_ground("", entries, lambda aid, clip: [0.0, 0.08])
        self.assertEqual(len(bad), 4)

    def test_sheath_by_family_and_hand(self):
        import slots
        self.assertEqual([slots.sheath(h, f) for h, f in [("both", "2h"), ("both", "rifle"), ("main", "crossbow"), ("both", "crossbow"),
                                                           ("off", "shield"), ("main", "1h"), ("off", "1h"), ("main", "wand"), ("main", "thrown")]],
                         ["back", "back", "hip.r", "back", "back", "hip.r", "hip.l", "hip.r", "hip.r"])


class VariantTests(unittest.TestCase):
    """Colour variants collapse onto their base only when nothing but the texture-transform offset moved (revision 24)."""

    @staticmethod
    def glb(offset, extra_bin=b"", scale=1.0):
        doc = {"asset": {"version": "2.0", "generator": "x"}, "buffers": [{"byteLength": 4 + len(extra_bin)}],
               "materials": [{"name": "m", "pbrMetallicRoughness": {"baseColorTexture": {"index": 0, "extensions": {
                   "KHR_texture_transform": {"offset": offset, "scale": [scale, 1.0]}}}}}]}
        return gltfio.write_glb(doc, b"\x01\x02\x03\x04" + extra_bin)

    def test_offset_only_collapses_float_noise_tolerated_anything_else_refused(self):
        base = self.glb([0.0, 0.0])
        self.assertEqual(asset.variant_offset(base, self.glb([0.125, 0.0])), [0.125, 0.0])
        self.assertEqual(asset.variant_offset(base, self.glb([0.5, 0.25], scale=1.0 + 1.5e-5)), [0.5, 0.25])  # gltfpack noise
        self.assertIsNone(asset.variant_offset(base, self.glb([0.125, 0.0], extra_bin=b"\0\0\0\0")))  # geometry differs
        self.assertIsNone(asset.variant_offset(base, self.glb([0.125, 0.0], scale=1.01)))  # a real transform change

    @staticmethod
    def raw(uvs, pos=((0.0, 0.0, 0.0), (1.0, 0.0, 0.0), (0.0, 1.0, 0.0))):
        import charlod
        doc, b = {"asset": {"version": "2.0"}, "accessors": [], "bufferViews": []}, bytearray()
        doc["meshes"] = [{"primitives": [{"attributes": {"POSITION": charlod.append_accessor(doc, b, list(pos), 5126, "VEC3"),
                                                         "TEXCOORD_0": charlod.append_accessor(doc, b, uvs, 5126, "VEC2")}}]}]
        return gltfio.write_glb(doc, bytes(b))

    def test_baked_uv_variants_collapse_only_on_a_constant_shift(self):
        base = self.raw([(0.0625, 0.1), (0.1, 0.1), (0.0625, 0.2)])
        self.assertEqual(asset.variant_offset(base, self.raw([(0.1875, 0.1), (0.225, 0.1), (0.1875, 0.2)])), [0.125, 0.0])
        self.assertIsNone(asset.variant_offset(base, self.raw([(0.1875, 0.1), (0.1, 0.1), (0.0625, 0.2)])))  # partial shift
        self.assertIsNone(asset.variant_offset(base, self.raw([(0.1875, 0.1), (0.225, 0.1), (0.1875, 0.2)],
                                                              pos=((0, 0, 0), (2, 0, 0), (0, 1, 0)))))  # geometry differs


class ClipMetadataTests(unittest.TestCase):
    """Clip metadata (revision 26): speeds on locomotion clips only, an unknown speed absent (never 0)."""

    def test_locomotion_only_drift_dropped_unknown_absent_and_validated(self):
        e = {"id": "kk.anim.rig_medium_x", "source": "none"}
        clips = [{"name": n, "duration_s": 1.0, "channels": 3} for n in ("Walking_A", "Melee_Kick", "Walking_C", "Idle")]
        meta = {"kk.anim.rig_medium_x": {
            "Walking_A": {"duration_s": 1.0, "loop": True, "natural_speed_mps": 0.85, "direction": [0, 1], "gait": "gait",
                          "contacts": {"l": [[0, 0.5]], "r": [[0.5, 1]]}},
            "Melee_Kick": {"duration_s": 1.0, "loop": True, "natural_speed_mps": 0.23, "direction": [0, -1], "gait": "gait", "contacts": None,
                           "events": [{"type": "hit", "phase": 0.4}]},  # AVATR's own events: nothing to measure
            "Walking_C": {"duration_s": 1.0, "loop": False, "natural_speed_mps": 0, "direction": None, "gait": "not a loop", "contacts": None}}}
        from unittest import mock
        import clipstride
        still = ([(0.0, 0.9, 0.0)] * 96, 1.0)  # hips that never move: no displacement
        with mock.patch.object(clipstride, "joint_tracks", lambda *a, **k: ({"hips": still[0]}, 1.0)),                 mock.patch.object(asset.gltfio, "load", lambda path: ({}, b"", {})):
            out = {c["name"]: c for c in asset.clip_metadata(e, clips, meta, "", [])}
        self.assertNotIn("displacement", out["Walking_C"])
        self.assertEqual(out["Walking_A"]["natural_speed_mps"], 0.85)
        self.assertEqual(out["Walking_A"]["speed_source"], "contacts")
        self.assertEqual(out["Walking_A"]["contacts"]["l"], [[0, 0.5]])
        self.assertNotIn("natural_speed_mps", out["Melee_Kick"])  # attack foot shuffle: drift
        self.assertNotIn("locomotion", out["Walking_C"])  # not a loop
        self.assertEqual({k: v for k, v in out["Idle"].items() if k in clips[3]}, clips[3])  # no metadata: untouched...
        self.assertEqual((out["Idle"]["category"], out["Idle"]["category_source"]), ("special", "rule"))  # ...but categorised
        self.assertEqual(out["Melee_Kick"]["events"], [{"type": "hit", "phase": 0.4, "source": "avatr"}])
        self.assertEqual(out["Walking_A"]["category"], "locomotion")
        self.assertEqual([ev["type"] for ev in out["Walking_A"]["events"]], ["footstep", "footstep"])
        meta["kk.anim.rig_medium_x"]["Ghost"] = meta["kk.anim.rig_medium_x"]["Walking_A"]
        with self.assertRaises(asset.IndexError_):
            asset.clip_metadata(e, clips, meta, "", [])

    def test_excluded_additive_and_displacement(self):
        import clipmeta
        moving = [(0.0, 0.9, k * 0.02) for k in range(96)]  # the hips travel 1.9 m forward
        out = clipmeta.annotate({"name": "Dodge_Forward", "loop": False}, None, lambda j: {"hips": moving}, None)
        self.assertEqual(out["displacement"][0], [0.0, 0.0, 0.0])
        self.assertAlmostEqual(out["displacement"][-1][2], 1.9, places=2)
        self.assertFalse(out["excluded"])
        self.assertTrue(clipmeta.annotate({"name": "T-Pose", "loop": True}, None, lambda j: {}, None)["excluded"])
        self.assertTrue(clipmeta.annotate({"name": "Hit_A", "loop": False}, None, lambda j: {"hips": [(0, 0.9, 0)] * 9}, None)["additive_ok"])
        self.assertIsNone(clipmeta.displacement([(0, 0.9, 0.01 * k) for k in range(10)]))  # 9 cm: in place


class ReleaseTests(unittest.TestCase):
    """A5: release zip of one catalogue + lock; fetch verifies and never overwrites a published name."""

    def test_release_then_fetch_round_trip(self):
        import release
        with tempfile.TemporaryDirectory() as src, tempfile.TemporaryDirectory() as dst, tempfile.TemporaryDirectory() as rel:
            files = {"a-1.glb": b"glb", "t-1.png": b"png"}
            for n, b in files.items():
                open(os.path.join(src, n), "wb").write(b)
            open(os.path.join(src, "old-1.glb"), "wb").write(b"history")  # an older revision: not in the release
            cat = {"schema": 1, "version": 3, "format_revision": 28, "sha256": {n: release.sha256(b) for n, b in files.items()}}
            json.dump(cat, open(os.path.join(src, "catalogue-3.json"), "w"))
            json.dump({"schema": 1, "version": 3, "catalogue": "catalogue-3.json"}, open(os.path.join(src, "catalogue.json"), "w"))
            lock_path = os.path.join(rel, "assets.lock.json")
            lock = release.make_release(src, rel, lock_path)
            self.assertEqual((lock["catalogue_version"], lock["files"]), (3, 4))
            zip_path = os.path.join(rel, lock["zip"])
            self.assertEqual(release.fetch(dst, lock_path, zip_path), (4, 0))
            self.assertFalse(os.path.exists(os.path.join(dst, "old-1.glb")))
            self.assertEqual(release.fetch(dst, lock_path, zip_path), (0, 4))  # idempotent
            open(os.path.join(dst, "a-1.glb"), "wb").write(b"tampered")
            with self.assertRaises(RuntimeError):
                release.fetch(dst, lock_path, zip_path)  # a published name with other bytes is refused
            json.dump({**lock, "sha256": "0" * 64}, open(lock_path, "w"))
            with self.assertRaises(RuntimeError):
                release.fetch(dst, lock_path, zip_path)  # the zip does not match the lock


class ColliderTests(unittest.TestCase):
    """A2 colliders (revision 29): measured primitives at their true extent, walk-through props explicitly non-blocking."""

    @staticmethod
    def tree(trunk_r=0.2, trunk_h=2.0, canopy_r=1.5):
        pts = [(trunk_r * math.cos(a), y, trunk_r * math.sin(a)) for y in (-0.1, trunk_h) for a in [k * math.pi / 3 for k in range(6)]]
        pts += [(canopy_r * math.cos(a), trunk_h + dy, canopy_r * math.sin(a)) for dy in (0.0, 1.5) for a in [k * math.pi / 4 for k in range(8)]]
        return pts

    def test_tree_trunk_cylinder_to_the_first_branching_canopy_never_collides(self):
        import colliders
        col, pick, blocking = colliders.prop_colliders({"class": "tree", "use": "scatter"}, self.tree())
        self.assertTrue(blocking)
        c = col[0]
        self.assertEqual((c["role"], c["shape"]), ("obstacle", "cylinder"))
        self.assertAlmostEqual(c["radius"], 0.2, places=2)
        self.assertAlmostEqual(c["height"], 2.1, places=2)  # buried base to the canopy, its true height
        self.assertAlmostEqual(pick[0]["size"][0], 3.0, places=2)  # pick = the whole visual volume

    def test_walk_through_props_are_explicitly_non_blocking_and_boxes_keep_their_true_height(self):
        import colliders
        grass = [(0, 0, 0), (0.3, 0.6, 0.2)]
        self.assertEqual(colliders.prop_colliders({"class": "grass"}, grass)[0::2], ([], False))
        self.assertEqual(colliders.prop_colliders({"class": "bush"}, grass)[2], False)  # small bush: walk through
        rock = [(-1, 0, -1), (1, 3.2, 1)]
        col, _, blocking = colliders.prop_colliders({"class": "rock"}, rock)
        self.assertEqual(col[0]["size"], [2, 3.2, 2])
        self.assertTrue(blocking)
        self.assertIsNone(colliders.prop_colliders({"class": "building"}, rock))  # buildings: next phase

    def test_hip_sheath_tilts_long_blades_backwards_until_the_tip_clears_the_ground(self):
        import slots
        w = {"sheath": "hip.r", "for_rig": "medium", "hand_scale_by_rig": {"large": 2.41}}
        _, katana = slots.sheath_pose(dict(w), (0, 1.55, 0))
        _, grenade = slots.sheath_pose(dict(w), (0, 0.38, 0))
        def down_y(q):  # world y of the prop's +Y axis after socket [1, 0, 0, 0] then sheath_rot
            x, y, z, w = slots._qmul([1, 0, 0, 0], q)
            return 2 * (x * y - z * w), 1 - 2 * (x * x + z * z), 2 * (y * z + x * w)
        k, g = down_y(katana), down_y(grenade)
        self.assertLess(k[1], 0)  # blade down
        self.assertLess(k[2], 0)  # and backwards
        self.assertGreater(k[1], g[1])  # the long katana lies flatter than the short grenade
        self.assertEqual(slots.sheath_pose({**w, "sheath": "back"}, (0, 1, 0)), ("back", None))
        self.assertEqual(slots.sheath_pose(dict(w), (0, 5.0, 0))[0], "back")  # nothing up to 80 deg clears: back


def box_points(lo, hi, step=0.1):
    """A filled grid of points in an axis-aligned box (a stand-in for dense_points of a solid)."""
    n = [max(1, round((hi[k] - lo[k]) / step)) for k in range(3)]
    return [tuple(lo[k] + (hi[k] - lo[k]) * (i, j, m)[k] / n[k] for k in range(3))
            for i in range(n[0] + 1) for j in range(n[1] + 1) for m in range(n[2] + 1)]


class TownColliderTests(unittest.TestCase):
    """Revision 34: gates keep their opening; bridges get a stepped deck."""

    def test_open_gate_is_two_posts_and_a_lintel(self):
        import colliders
        pts = box_points((0, 0, 0), (0.4, 3, 0.4)) + box_points((3.6, 0, 0), (4, 3, 0.4)) + box_points((0, 2.6, 0), (4, 3, 0.4))
        out = colliders.gate_colliders(pts)
        self.assertEqual([c["role"] for c in out], ["wall", "wall", "wall"])
        lintel = out[1]
        self.assertAlmostEqual(lintel["center"][1] - lintel["size"][1] / 2, 2.6, places=2)  # walk under it
        self.assertAlmostEqual(out[0]["size"][1], 3.0, places=2)  # posts at true height

    def test_closed_gate_is_one_obstacle(self):
        import colliders
        out = colliders.gate_colliders(box_points((0, 0, 0), (4, 2, 0.3)))
        self.assertEqual([c["role"] for c in out], ["obstacle"])

    def test_bridge_deck_floor_parapets_and_pier(self):
        import colliders
        pts = (box_points((0, 1.7, -2), (10, 2.0, 2), 0.25)  # deck, top at 2.0, width 4
               + box_points((0, 2.0, -2), (10, 2.8, -1.7), 0.25) + box_points((0, 2.0, 1.7), (10, 2.8, 2), 0.25)  # parapets
               + box_points((4, -3, -2), (6, 1.7, 2), 0.25))  # pier
        out = colliders.bridge_colliders(pts)
        floors = [c for c in out if c["role"] == "floor"]
        self.assertEqual(len(floors), 1)  # a flat deck: one slab
        self.assertTrue(all(abs(c["center"][1] + c["size"][1] / 2 - 2.0) < 1e-6 for c in floors))
        self.assertTrue(all(3.0 < c["size"][2] < 3.7 for c in floors))  # between the parapets (0.25 m test grid)
        self.assertAlmostEqual(floors[0]["size"][0], 10.0, places=2)  # the whole span
        walls = [c for c in out if c["role"] == "wall"]
        tops = sorted(round(c["center"][1] + c["size"][1] / 2, 2) for c in walls)
        self.assertEqual(tops[-1], 2.8)  # parapets at true height
        bottoms = [round(c["center"][1] - c["size"][1] / 2, 2) for c in walls]
        self.assertIn(-3.0, bottoms)  # the pier reaches its foot

    def test_humped_deck_is_two_ramps_and_a_slab(self):
        import colliders
        pts = []
        for i in range(101):  # a deck ramping 2 m up over 3 m (34 deg), flat for 4 m, ramping down over 3 m
            x = i * 0.1
            y = min(x, 10 - x, 3) * 2 / 3
            pts += [(x, y, z * 0.1) for z in range(-15, 16)] + [(x, yy * 0.25, 0) for yy in range(-8, int(y * 4))]
        floors = [c for c in colliders.bridge_colliders(pts) if c["role"] == "floor"]
        ramps = [c for c in floors if c["shape"] == "ramp"]
        self.assertEqual((len(ramps), len(floors)), (2, 3))
        up = min(ramps, key=lambda c: c["from"][0])
        self.assertAlmostEqual(up["from"][1], 0.0, delta=0.1)
        self.assertAlmostEqual(up["to"][1], 2.0, delta=0.1)
        slab = next(c for c in floors if c["shape"] == "box")
        self.assertAlmostEqual(slab["center"][1] + slab["size"][1] / 2, 2.0, places=2)
        # joins: a ramp's high end meets the slab top within the 0.2 m step guarantee
        self.assertLessEqual(abs(up["to"][1] - (slab["center"][1] + slab["size"][1] / 2)), 0.2)

    def test_fit_profile_within_residual_and_continuous(self):
        import colliders
        prof = [(i * 0.1, (i * 0.1) ** 2 / 4) for i in range(41)]  # a curve: several segments
        segs = colliders.fit_profile(prof)
        self.assertGreater(len(segs), 1)
        for (a0, a1, h0, h1), (b0, _, g0, _) in zip(segs, segs[1:]):
            self.assertEqual((a1, h1), (b0, g0))  # shared end sample: no step
        for s, h in prof:
            s0, s1, h0, h1 = next(g for g in segs if g[0] <= s <= g[1])
            self.assertLessEqual(abs(h - (h0 + (h1 - h0) * (s - s0) / (s1 - s0))), colliders.RAMP_RESIDUAL + 1e-9)

    def test_skewed_bridge_gets_no_colliders(self):
        import colliders
        import math as m
        c, s_ = m.cos(m.radians(30)), m.sin(m.radians(30))
        straight = box_points((0, 1.7, -2), (10, 2.0, 2), 0.25) + box_points((4, -3, -2), (6, 1.7, 2), 0.25)
        skewed = [(x * c - z * s_, y, x * s_ + z * c) for x, y, z in straight]
        self.assertIsNone(colliders.bridge_colliders(skewed))
        self.assertTrue(colliders.bridge_colliders(straight))

    def test_style_from_pack_default_and_characters(self):
        props = {"style_by_pack": {"hex": "fantasy"}, "style_character": "fantasy"}
        self.assertEqual(asset.asset_style({"id": "kk.hex.fence", "kind": "prop"}, props), "fantasy")
        self.assertEqual(asset.asset_style({"id": "kk.proto.dummy", "kind": "character"}, props), "fantasy")
        with self.assertRaises(asset.IndexError_):
            asset.asset_style({"id": "kk.city.car", "kind": "prop"}, props)


def slab_tris(lo, hi, bottom=False):
    """Horizontal faces of a box as triangles (KayKit-like: no bottom face unless asked): top facing +Y, bottom -Y."""
    (x0, y0, z0), (x1, y1, z1) = lo, hi
    top = [((x0, y1, z0), (x0, y1, z1), (x1, y1, z0)), ((x1, y1, z0), (x0, y1, z1), (x1, y1, z1))]
    bot = [((x0, y0, z0), (x1, y0, z0), (x0, y0, z1)), ((x1, y0, z0), (x1, y0, z1), (x0, y0, z1))]
    return top + (bot if bottom else [])


class StructureColliderTests(unittest.TestCase):
    """Revision 35: dungeon grid pieces from column solids."""

    def roles(self, out):
        return sorted(c["role"] if c["shape"] != "ramp" else "ramp" for c in out)

    def test_doorway_frame_walls_and_one_door_box(self):
        import colliders
        tris = (slab_tris((-2, 0, -0.25), (-1, 4, 0.25)) + slab_tris((1, 0, -0.25), (2, 4, 0.25))  # posts
                + slab_tris((-1, 2.5, -0.25), (1, 4, 0.25), bottom=True)  # lintel with its underside
                + slab_tris((-1, 0.4, -0.05), (1, 0.6, 0.05), bottom=True)  # a band of the door leaf
                + slab_tris((-2, 0, -0.5), (2, 0.0001, 0.5)))  # the floor plane, so the ground is 0
        out = colliders.structure_colliders(tris, 0.0, "door")
        doors = [c for c in out if c["role"] == "door"]
        self.assertEqual(len(doors), 1)
        d = doors[0]
        self.assertAlmostEqual(d["size"][0], 2.0, places=2)  # the whole opening, x -1..1
        self.assertAlmostEqual(d["center"][1] + d["size"][1] / 2, 2.5, places=2)  # up to the lintel's underside
        walls = [c for c in out if c["role"] == "wall"]
        self.assertTrue(any(abs(c["size"][1] - 4) < 0.01 for c in walls))  # posts full height
        self.assertTrue(any(abs(c["center"][1] - c["size"][1] / 2 - 2.5) < 0.01 for c in walls))  # lintel from 2.5

    def test_stair_profile_finds_a_stair_climbing_along_x_beside_a_wall(self):
        import tiles
        tris = slab_tris((-2, 0, -0.5), (2, 4, 0))  # the wall the stair runs along: 4 m at both ends
        for k in range(8):  # 0.5 m steps climbing toward -x
            x1 = 2 - 0.5 * k
            tris += slab_tris((x1 - 0.5, 0, 0), (x1, 0.5 * (k + 1), 3.5))
        tris += slab_tris((-2, 0, 3.5), (2, 0.4, 4))  # a low lip on the far side
        self.assertEqual(tiles.stair_profile(tris), {"axis": "-x", "from_m": 0.5, "to_m": 4.0})

    def test_building_shell_is_coarse_and_ignores_the_roof(self):
        import colliders
        tris = slab_tris((-3, 0, -3), (3, 3, 3)) + slab_tris((-4, 5, -4), (4, 8, 4), bottom=True)  # walls + roof above 4.5 m
        tris += slab_tris((-5, 0, -5), (5, 0.0001, 5))
        cur = {"class": "building", "building": "home"}
        col, pick, blocking = colliders.prop_colliders(cur, [p for t in tris for p in t], tris)
        walls = [c for c in col if c["role"] == "wall"]
        self.assertTrue(blocking)
        self.assertTrue(walls and all(c["center"][1] + c["size"][1] / 2 <= 3.0 + 1e-6 for c in walls))  # no roof box
        self.assertEqual(len(walls), 1)  # one shell box (the rest: the test ground plane around it)

    def test_wall_under_a_window_sill_reaches_the_floor(self):
        import colliders
        tris = (slab_tris((-2, 0, -0.25), (-1, 4, 0.25)) + slab_tris((1, 0, -0.25), (2, 4, 0.25))
                + slab_tris((-1, 1.1, -0.25), (1, 1.3, 0.25), bottom=True)  # the sill hides the lower wall's top
                + slab_tris((-1, 2.6, -0.25), (1, 4, 0.25), bottom=True)
                + slab_tris((-2, 0, -0.5), (2, 0.0001, 0.5)))
        out = colliders.structure_colliders(tris, 0.0, "window")
        self.assertNotIn("door", self.roles(out))
        # the window span: one wall from the floor to the top (a 1.3 m gap under a lintel passes no body, revision 39)
        mid = [c for c in out if abs(c["center"][0]) < 0.6 and c["role"] == "wall"]
        self.assertTrue(mid and all(abs(c["center"][1] - c["size"][1] / 2) < 0.01 and abs(c["center"][1] + c["size"][1] / 2 - 4) < 0.01
                                    for c in mid))

    def test_secret_door_cuts_the_middle_two_metres_into_a_door(self):
        import colliders
        wall = {"role": "wall", "shape": "box", "center": [0.0, 2.0, 0.0], "size": [4.0, 4.0, 0.5]}
        out = colliders.secret_door([wall])
        self.assertEqual(sorted((c["role"], c["center"][0], c["size"][0]) for c in out),
                         [("door", 0.0, 2.0), ("wall", -1.5, 1.0), ("wall", 1.5, 1.0)])

    def test_closed_gaps_find_an_unblocked_stretch(self):
        import colliders
        box = lambda role, x0, x1, y0, y1: {"role": role, "shape": "box", "center": [(x0 + x1) / 2, (y0 + y1) / 2, 0.0],
                                            "size": [x1 - x0, y1 - y0, 0.5]}
        closed = [box("wall", -2, -1, 0, 4), box("door", -1, 1, 0.4, 3.2), box("floor", -1, 1, 0, 0.4),
                  box("wall", 1, 2, 0, 4)]
        self.assertEqual(colliders.closed_gaps(closed), [])
        narrow = [box("wall", -2, -1, 0, 4), box("door", -1, 0.3, 0.4, 3.2), box("floor", -1, 1, 0, 0.4),
                  box("wall", 1, 2, 0, 4)]  # what mmo-main feared from the sheet: the right 0.7 m open
        gaps = colliders.closed_gaps(narrow)
        self.assertEqual((gaps[0], gaps[-1]), (0.35, 0.95))

    def test_secret_door_with_a_height_range_keeps_sill_and_lintel(self):
        import colliders
        wall = {"role": "wall", "shape": "box", "center": [0.0, 2.0, 0.0], "size": [4.0, 4.0, 0.5]}
        found = {"role": "door", "shape": "box", "center": [0.0, 1.6, 0.0], "size": [2.0, 3.2, 0.5]}  # the raster's
        out = colliders.secret_door([wall, found], 1.0, (0.4, 3.2))
        mid = sorted((c["role"], c["center"][1], c["size"][1]) for c in out if abs(c["center"][0]) < 1e-9)
        self.assertEqual(mid, [("door", 1.8, 2.8), ("door", 1.8, 2.8), ("floor", 0.2, 0.4), ("floor", 0.2, 0.4),
                               ("wall", 3.6, 0.8)])
        self.assertEqual(sorted(c["role"] for c in out if abs(c["center"][0]) > 1), ["wall", "wall"])

    def test_opening_check_flags_a_filled_opening_and_a_tall_step(self):
        import colliders
        box = lambda role, lo, hi: {"role": role, "shape": "box", "center": [(lo[k] + hi[k]) / 2 for k in range(3)],
                                    "size": [hi[k] - lo[k] for k in range(3)]}
        ok = [box("door", (-1.5, 0, -0.25), (1.5, 2.9, 0.25)), box("floor", (-1.5, 0, 0.25), (1.5, 0.38, 0.5)),
              box("wall", (-1.5, 2.9, -0.25), (1.5, 4, 0.25)), box("wall", (-2, 0, -0.25), (-1.5, 4, 0.25))]
        self.assertEqual(colliders.opening_check(ok, (-0.5, 0.5)), [])
        filled = ok + [box("wall", (-2, 0, 0.25), (2, 4, 0.5))]  # catalogue 49's wall_gated
        self.assertTrue(colliders.opening_check(filled, (-0.5, 0.5)))
        tall = ok[:1] + [box("floor", (-1.5, 0, 0.25), (1.5, 0.48, 0.5))] + ok[2:]  # a 0.48 m sill: over the 0.4 m rule
        self.assertTrue(any("walk steps" in m for m in colliders.opening_check(tall, (-0.5, 0.5))))

    def test_the_plinth_and_cornice_faces_are_not_a_panel(self):
        import colliders
        def quad(x0, x1, y0, y1, z):  # a vertical face at z
            return [((x0, y0, z), (x1, y0, z), (x0, y1, z)), ((x1, y0, z), (x1, y1, z), (x0, y1, z))]
        gate = (slab_tris((-2, 0, -0.25), (-1.5, 4, 0.25)) + slab_tris((1.5, 0, -0.25), (2, 4, 0.25))
                + slab_tris((-1.5, 2.9, -0.25), (1.5, 4, 0.25), bottom=True)
                + slab_tris((-2, 0, 0.25), (2, 0.38, 0.5)) + quad(-2, 2, 0, 0.38, 0.5)  # plinth + its front face
                + slab_tris((-2, 3.3, 0.25), (2, 4, 0.5), bottom=True) + quad(-2, 2, 3.3, 4, 0.5)  # cornice + its face
                + slab_tris((-2, 0, -0.5), (2, 0.0001, 0.5)))
        out = colliders.structure_colliders(gate, 0.0, "gate")
        self.assertEqual(colliders.opening_check(out, (-0.5, 0.5)), [])

    def test_a_blind_arch_panel_has_no_gap_and_a_gate_sill_is_floor(self):
        import colliders
        blind = (slab_tris((-2, 0, -0.25), (2, 0.5, 0.25)) + slab_tris((-2, 2.7, -0.25), (2, 4, 0.25), bottom=True)
                 + slab_tris((-2, 0, -0.5), (2, 0.0001, 0.5)))  # plinth and arch, the panel between is only vertical faces
        out = colliders.structure_colliders(blind, 0.0, None, solid=True)  # a blocked piece without an opening
        self.assertTrue(all(c["center"][1] + c["size"][1] / 2 > 3.9 or c["role"] == "floor" for c in out
                            if abs(c["center"][2]) < 0.3), out)
        gate = (slab_tris((-2, 0, -0.25), (-1.5, 4, 0.25)) + slab_tris((1.5, 0, -0.25), (2, 4, 0.25))
                + slab_tris((-1.5, 3, -0.25), (1.5, 4, 0.25), bottom=True)
                + slab_tris((-2, 0, 0.25), (2, 0.38, 0.5)) + slab_tris((-2, 0, -0.5), (2, 0.0001, 0.5)))
        out = colliders.structure_colliders(gate, 0.0, "gate")
        sill = [c for c in out if c["role"] == "floor" and abs(c["center"][1] + c["size"][1] / 2 - 0.38) < 0.01]
        self.assertTrue(sill and all(abs(c["center"][0]) < 1.6 for c in sill))  # walkable sill under the opening

    def test_stairs_are_one_ramp_on_the_nosings_and_a_landing(self):
        import colliders
        tris = []
        for k in range(8):  # 8 steps of 0.5 m rise / 0.5 m tread climbing toward -z, from z 4 down to z 0.5
            z1 = 4 - 0.5 * k
            tris += slab_tris((-2, 0, z1 - 0.5), (2, 0.5 * (k + 1), z1))
        tris += slab_tris((-2, 0, -0.5), (2, 4, 0))  # landing at the top
        out = colliders.structure_colliders(tris, 0.0, None, "-z")
        ramps = [c for c in out if c["shape"] == "ramp"]
        self.assertEqual(len(ramps), 1)
        r = ramps[0]
        self.assertAlmostEqual(r["from"][1], 0.0, places=2)
        self.assertAlmostEqual(r["to"][1], 4.0, places=2)
        self.assertGreater(r["from"][2], r["to"][2])  # climbs toward -z
        self.assertAlmostEqual(r["from"][2] - r["to"][2], 4.0, delta=0.3)  # 45 degrees: 4 m up over ~4 m
        self.assertTrue(any(c["role"] == "floor" and abs(c["center"][1] + c["size"][1] / 2 - 4.0) < 0.01
                            for c in out if c["shape"] == "box"))  # the landing
        walls = [c for c in out if c["role"] == "wall"]
        for w in walls:  # the stair body stays under the ramp surface
            top = w["center"][1] + w["size"][1] / 2
            z_hi = w["center"][2] + w["size"][2] / 2
            ramp_at = 4.0 * (r["from"][2] - z_hi) / (r["from"][2] - r["to"][2])
            self.assertLessEqual(top, ramp_at + 0.05)


class ReviewRegressionTests(unittest.TestCase):
    """Code review 2026-11-07 (revisions 33-36): one test per verified finding that a fixture can reach."""

    def stair(self, top_wall=None):
        tris = []
        for k in range(8):  # 0.5 m steps climbing toward -z from z 4 to z 0.5, landing at 4 m
            z1 = 4 - 0.5 * k
            tris += slab_tris((-2, 0, z1 - 0.5), (2, 0.5 * (k + 1), z1))
        tris += slab_tris((-2, 0, -0.5), (2, 4, 0))
        if top_wall:
            tris += slab_tris((-2, 0, -1.0), (2, top_wall, -0.5))  # a wall behind the landing
        return tris

    def test_a_wall_behind_the_landing_does_not_take_over_the_stair(self):
        import colliders
        import tiles
        out = colliders.structure_colliders(self.stair(top_wall=6.0), 0.0, None, "-z")
        ramp = next(c for c in out if c["shape"] == "ramp")
        self.assertAlmostEqual(ramp["to"][1], 4.0, places=2)
        floors = [c for c in out if c["role"] == "floor" and c["shape"] == "box"]
        self.assertTrue(any(abs(c["center"][1] + c["size"][1] / 2 - 4.0) < 0.01 for c in floors))  # the landing
        self.assertFalse(any(c["center"][1] + c["size"][1] / 2 > 5 for c in floors))  # the wall is not floor
        self.assertTrue(any(c["role"] == "wall" and abs(c["center"][1] + c["size"][1] / 2 - 6.0) < 0.01 for c in out))
        self.assertEqual(tiles.stair_profile(self.stair(top_wall=6.0))["to_m"], 4.0)

    def test_same_height_up_and_down_faces_cancel_in_any_order(self):
        import colliders
        ridge_top = ((0, 3, 0), (0, 3, 1), (1, 3, 0))  # up-facing
        ridge_bottom = ((0, 3, 0), (1, 3, 0), (0, 3, 1))  # down-facing, same plane
        for tris in ([ridge_top, ridge_bottom], [ridge_bottom, ridge_top]):
            cols = colliders.column_solids(tris, 0, 0, 1, 1, 0.0, 0.25)
            self.assertEqual(cols, {}, tris)

    def test_a_vertical_step_in_a_deck_is_a_wall_not_a_ramp(self):
        import colliders
        pts = []
        for i in range(101):
            x = i * 0.1
            y = 0.0 if x < 5 else 1.0
            pts += [(x, y, z * 0.1) for z in range(-15, 16)] + [(x, yy * 0.25, 0) for yy in range(-8, int(y * 4))]
        out = colliders.bridge_colliders(pts)
        self.assertFalse([c for c in out if c.get("shape") == "ramp"])
        self.assertTrue(any(c["role"] == "wall" and c["center"][1] + c["size"][1] / 2 >= 0.99 for c in out))

    def test_a_floor_under_a_doorway_survives_and_the_door_box_is_the_wall_depth(self):
        import colliders
        tris = (slab_tris((-2, 0, -0.25), (-1, 4, 0.25)) + slab_tris((1, 0, -0.25), (2, 4, 0.25))
                + slab_tris((-1, 2.5, -0.25), (1, 4, 0.25), bottom=True)
                + slab_tris((-2, 3.3, -0.5), (2, 4, -0.25), bottom=True) + slab_tris((-2, 3.3, 0.25), (2, 4, 0.5), bottom=True)
                + slab_tris((-2, 0, -0.5), (2, 0.05, 0.5)))  # cornice rows and a threshold floor
        out = colliders.structure_colliders(tris, 0.0, "door")
        door = next(c for c in out if c["role"] == "door")
        self.assertAlmostEqual(door["size"][2], 0.5, places=2)  # the wall's depth, not the cornice's
        self.assertTrue(any(c["role"] == "floor" and abs(c["center"][0]) < 0.6 for c in out))  # threshold kept

    def test_tread_top_cuts_before_a_jump_taller_than_a_riser(self):
        import colliders
        self.assertEqual(colliders.tread_top([0.5, 1.0, 1.5, 2.0, 2.0, 6.0]), (5, 2.0))
        self.assertEqual(colliders.tread_top([0.5, 1.0, 1.5]), (3, 1.5))

    def test_stair_profile_refuses_a_flat_piece(self):
        import tiles
        with self.assertRaises(ValueError):
            tiles.stair_profile(slab_tris((-2, 0, -2), (2, 0.1, 2)))

    def test_rounding_never_publishes_negative_zero(self):
        import colliders
        self.assertEqual([str(v) for v in colliders._r([-0.0, -0.0001, 1.23456])], ["0.0", "0.0", "1.235"])


class ScaleTests(unittest.TestCase):
    """Revision 37: world scale per object class (rules), plausible heights per class on every pack."""

    def test_rules_override_the_pack_and_assets_override_rules(self):
        import re
        scales = {"packs": {"hex": 8.9}, "assets": {"kk.hex.barrel_special": 2.0},
                  "rules": [(re.compile(r"^kk\.hex\.(barrel|crate_)"), 4.73), (re.compile(r"^kk\.hex\.crate_big"), 4.0)]}
        self.assertEqual(asset.scale_of(scales, "kk.hex.building_home_a.blue", "hex"), 8.9)
        self.assertEqual(asset.scale_of(scales, "kk.hex.barrel", "hex"), 4.73)
        self.assertEqual(asset.scale_of(scales, "kk.hex.crate_big", "hex"), 4.0)  # the last matching rule wins
        self.assertEqual(asset.scale_of(scales, "kk.hex.barrel_special", "hex"), 2.0)
        self.assertEqual(asset.scale_of(scales, "kk.forest.tree_1_a.color1", "forest"), 1.0)

    def test_height_check_flags_a_pack_scale_slip_and_unknown_classes(self):
        props = {"height_m_by_class": {"clutter": [0.05, 4.5]}}
        self.assertIsNone(asset.height_check("kk.hex.barrel", "clutter", [[0, 0, 0], [1, 1.0, 1]], props))
        self.assertIn("6.86", asset.height_check("kk.hex.cart", "clutter", [[0, 0, 0], [1, 6.86, 1]], props))
        self.assertIn("no height range", asset.height_check("x", "spaceship", [[0, 0, 0], [1, 1, 1]], props))

    def test_curated_scale_rules_put_hex_props_at_real_size(self):
        scales = asset.load_scales()  # the real curation file
        raw = {"kk.hex.barrel": 0.2112, "kk.hex.cart.neutral": 0.7708, "kk.hex.fence_wood_straight.neutral": 0.5506}
        for aid, h in raw.items():
            self.assertTrue(0.3 < h * asset.scale_of(scales, aid, "hex") < 3.0, aid)
        self.assertEqual(asset.scale_of(scales, "kk.hex.building_home_a.blue", "hex"), 8.9)


def mesh_doc(tris, name="piece"):
    """A one-node glTF whose mesh is `tris` (positions + uint32 indices, one primitive)."""
    import charlod
    pos, idx = [], []
    for t in tris:
        for v in t:
            idx.append(len(pos))
            pos.append(tuple(float(x) for x in v))
    doc = {"asset": {"version": "2.0"}, "scene": 0, "scenes": [{"nodes": [0]}], "nodes": [{"name": name, "mesh": 0}],
           "meshes": [{"primitives": [{"attributes": {}}]}], "accessors": [], "bufferViews": [], "buffers": [{"byteLength": 0}]}
    binary = bytearray()
    doc["meshes"][0]["primitives"][0]["attributes"]["POSITION"] = charlod.append_accessor(doc, binary, pos, 5126, "VEC3")
    doc["meshes"][0]["primitives"][0]["indices"] = charlod.append_accessor(doc, binary, idx, 5125, "SCALAR")
    doc["buffers"] = [{"byteLength": len(binary)}]
    return doc, bytes(binary)


class OpeningPartTests(unittest.TestCase):
    """Revision 38 (DUNGN door layer): moving parts as their own nodes, with their motion."""

    def test_split_part_moves_the_islands_inside_the_door_box(self):
        frame = (slab_tris((-2, 0, -0.25), (-1.5, 4, 0.25)) + slab_tris((1.5, 0, -0.25), (2, 4, 0.25))
                 + slab_tris((-1.5, 3, -0.25), (1.5, 4, 0.25), bottom=True)
                 + [((-1.5, 3, -0.25), (1.5, 3, -0.25), (-1.5, 4, -0.25))]  # a side face: the lintel is ONE island
                 + [((-2, 0, -0.25), (2, 0, -0.25), (-2, 0, 0.25))])  # a floor-level vertex: the ground is 0 (KayKit pieces)
        bars = slab_tris((-1.4, 0.5, -0.12), (1.4, 0.7, 0.12), bottom=True) + slab_tris((-1.4, 2.0, -0.12), (1.4, 2.2, 0.12), bottom=True)
        doc, binary = mesh_doc(frame + bars, "gate")
        doc, binary, door = asset.split_part(doc, binary, "gate_portcullis")
        self.assertEqual([n["name"] for n in doc["nodes"]], ["gate", "gate_portcullis"])
        self.assertEqual(doc["nodes"][0]["children"], [1])
        n_frame = len(gltfio.read_accessor(doc, binary, doc["meshes"][0]["primitives"][0]["indices"]))
        n_part = len(gltfio.read_accessor(doc, binary, doc["meshes"][1]["primitives"][0]["indices"]))
        self.assertEqual((n_frame, n_part), (len(frame) * 3, len(bars) * 3))
        self.assertAlmostEqual(door["size"][1], 3.0, places=2)  # the lift travel = the opening height

    def test_opening_part_swing_hinge_is_the_leaf_node_origin(self):
        doc = {"nodes": [{"name": "wall_doorway_door", "mesh": 0, "translation": [-0.82, 0, 0]},
                         {"name": "wall_doorway", "mesh": 1, "children": [0]}]}
        self.assertEqual(asset.opening_part(doc), {"node": "wall_doorway_door", "motion": "swing", "hinge": [-0.82, 0.0, 0.0],
                                                   "axis": [0, 1, 0], "open_deg": [-90, 90]})
        self.assertIsNone(asset.opening_part({"nodes": [{"name": "wall", "mesh": 0}]}))


class VarietyDeriveTests(unittest.TestCase):
    """Revision 41 (TERRA variety): canopy drop (snags), face-filtered recolour (blossoms), lean."""

    def doc_with_uv(self, tris, uvs):
        import charlod
        doc, binary = mesh_doc(tris)
        binary = bytearray(binary)
        flat = [uv for tri in uvs for uv in tri]
        doc["meshes"][0]["primitives"][0]["attributes"]["TEXCOORD_0"] = charlod.append_accessor(doc, binary, flat, 5126, "VEC2")
        doc["buffers"] = [{"byteLength": len(binary)}]
        return doc, bytes(binary)

    def test_drop_uv_removes_the_canopy_and_keeps_the_trunk(self):
        trunk = [((0, 0, 0), (0.2, 0, 0), (0, 2, 0))]
        leaves = [((0, 2, 0), (1, 2, 0), (0, 3, 0)), ((0, 2, 1), (1, 2, 1), (0, 3, 1))]
        doc, binary = self.doc_with_uv(trunk + leaves, [[(0.05, 0.35)] * 3, [(0.05, 0.1)] * 3, [(0.06, 0.2)] * 3])
        doc, binary = asset.drop_uv_faces(doc, binary, [[0, 0, 1, 0.25]])
        self.assertEqual(len(gltfio.read_accessor(doc, binary, doc["meshes"][0]["primitives"][0]["indices"])), 3)
        with self.assertRaises(asset.IndexError_):
            asset.drop_uv_faces(doc, binary, [[0, 0, 1, 0.25]])  # nothing left to drop

    def test_face_filtered_remap_moves_only_upward_faces(self):
        up = ((0, 1, 0), (0, 1, 1), (1, 1, 0))  # normal +Y
        side = ((0, 0, 0), (1, 0, 0), (0, 1, 0))  # normal +Z
        doc, binary = self.doc_with_uv([up, side], [[(0.05, 0.1)] * 3, [(0.05, 0.1)] * 3])
        doc, binary = asset.apply_uv_remap(doc, binary, {"rect": [0, 0, 0.125, 0.25], "offset": [0.875, 0],
                                                         "faces": {"normal_min_y": 0.6, "share": 1.0}})
        p = doc["meshes"][0]["primitives"][0]
        uv = gltfio.read_accessor(doc, binary, p["attributes"]["TEXCOORD_0"])
        idx = [k[0] for k in gltfio.read_accessor(doc, binary, p["indices"])]
        us = [round(sum(uv[i][0] for i in idx[t:t + 3]) / 3, 3) for t in range(0, 6, 3)]
        self.assertEqual(sorted(us), [0.05, 0.925])  # the up face moved to the pink column, the side face kept green


class ImpostorBakeTests(unittest.TestCase):
    """Revision 40 (TERRA's distant shimmer): no transparent texel keeps black, at any mip level."""

    def test_dilate_fills_every_transparent_texel_and_mips_stay_filled(self):
        import impostor
        img = [[[0.0, 0.0, 0.0, 0.0] for _ in range(16)] for _ in range(8)]  # 2 x 1 cells of 8 px, black transparent
        for y in range(3, 5):
            for x in range(2, 4):
                img[y][x] = [0.2, 0.8, 0.1, 1.0]  # a green leaf in cell 0
            for x in range(11, 13):
                img[y][x] = [0.1, 0.6, 0.3, 1.0]  # another in cell 1
        img = impostor.dilate(img)
        self.assertTrue(all(t[1] > 0.5 for row in img for t in row))  # every texel took a leaf colour
        self.assertTrue(all(t[3] == 0.0 or t[3] == 1.0 for row in img for t in row))  # alpha untouched
        for level in impostor.mip_chain(img, 2, 1):
            self.assertTrue(all(t[1] > 0.5 for row in level for t in row), level)  # never darkened by the box filter


class TileRuleOrderTests(unittest.TestCase):
    """Revision 43: a later tile rule re-adds a tag an earlier rule dropped (theme:mine on miners' furniture)."""

    def test_later_rule_wins_per_tag(self):
        import re
        cfg = {"rules": [{"match": r"^kk\.dungeon\.", "tags": ["theme:keep", "theme:mine", "theme:quarters"]},
                         {"match": r"^kk\.dungeon\.table", "tags": ["class:furniture"], "drop_tags": ["theme:mine"]},
                         {"match": r"^kk\.dungeon\.table(?!.*cloth)", "tags": ["theme:mine"]}]}
        for r in cfg["rules"]:
            r["_re"] = re.compile(r["match"])
        plain = asset.curate_tile("kk.dungeon.table_medium", cfg)
        self.assertIn("theme:mine", asset.merge_tags([], plain, "kk.dungeon.table_medium"))
        cloth = asset.curate_tile("kk.dungeon.table_medium_tablecloth", cfg)
        self.assertNotIn("theme:mine", asset.merge_tags([], cloth, "kk.dungeon.table_medium_tablecloth"))


class ClipMetaTests(unittest.TestCase):
    """Revision 37: clip category, upper_ok, events (AVATR A4 item 1)."""

    def test_categories_by_rule(self):
        import clipmeta
        cases = {"Melee_1H_Attack_Chop": "combat_melee", "Hit_A": "react", "Melee_Block_Hit": "react",
                 "Death_A_Pose": "pose", "T-Pose": "pose", "Death_B": "death", "Ranged_Magic_Shoot": "magic",
                 "Ranged_Bow_Release": "combat_ranged", "Walking_A": "locomotion", "Dodge_Left": "locomotion",
                 "Sit_Ups": "emote", "Sit_Chair_Idle": "sit_lie", "Pickaxing": "tool", "Fishing_Cast": "tool",
                 "Skeletons_Walking": "locomotion", "Skeletons_Taunt": "special", "Idle_B": "idle", "Throw": "special"}
        self.assertEqual({n: clipmeta.category(n) for n in cases}, cases)

    def test_upper_ok_rules(self):
        import clipmeta
        self.assertTrue(clipmeta.upper_ok("Melee_1H_Attack_Slice_Diagonal"))
        self.assertTrue(clipmeta.upper_ok("Ranged_Magic_Spellcasting"))
        for n in ("Melee_1H_Attack_Jump_Chop", "Melee_Unarmed_Attack_Kick", "Melee_2H_Attack_Spin", "Death_A", "Chopping"):
            self.assertFalse(clipmeta.upper_ok(n), n)

    def test_events_footsteps_hit_and_cancel(self):
        import clipmeta
        track = [(0, 0, k * 0.01) for k in range(10)] + [(0, 0, 0.1 + 0.5)] + [(0, 0, 0.6)] * 9  # peak between 9 and 10
        ev = clipmeta.clip_events("Melee_1H_Attack_Chop", "combat_melee", {"l": [[0.1, 0.4]], "r": [[0.6, 0.9]]},
                                  lambda joints: {j: track for j in joints})
        kinds = [(e["type"], e["phase"], e["source"]) for e in ev]
        self.assertIn(("footstep", 0.1, "contacts"), kinds)
        hit = next(e for e in ev if e["type"] == "hit")
        self.assertAlmostEqual(hit["phase"], 9.5 / 20, places=3)
        cancel = next(e for e in ev if e["type"] == "cancel")
        self.assertEqual(cancel["source"], "rule")
        self.assertAlmostEqual(cancel["phase"], hit["phase"] + (1 - hit["phase"]) / 2, places=3)

    def test_avatr_override_wins_and_is_marked(self):
        import clipmeta
        out = clipmeta.annotate({"name": "Melee_1H_Attack_Chop"}, None, lambda j: {},
                                {"category": "combat_melee", "upper_ok": False, "events": [{"type": "hit", "phase": 0.5}]})
        self.assertEqual((out["upper_ok"], out["upper_ok_source"]), (False, "avatr"))
        self.assertEqual(out["events"], [{"type": "hit", "phase": 0.5, "source": "avatr"}])
        with self.assertRaises(ValueError):
            clipmeta.annotate({"name": "X"}, None, lambda j: {}, {"category": "nope"})


class SwatchTests(unittest.TestCase):
    """Colour semantics (revision 31): one measured hue per colour column, lightness per asset."""

    def test_buckets_and_column_mean(self):
        import swatches
        self.assertEqual(swatches.bucket((20, 117, 56), False), "green")
        self.assertEqual(swatches.bucket((241, 91, 111), False), "pink")
        self.assertEqual(swatches.bucket((99, 107, 112), True), "grey")
        self.assertEqual(swatches.bucket((62, 85, 100), True), "blue_grey")
        measured = {"a.color5": ("forest", "color5", False, (205, 107, 29)),  # hue 27: orange on its own
                    "b.color5": ("forest", "color5", False, (227, 157, 51)),  # hue 36: yellow
                    "c.color5": ("forest", "color5", False, (234, 172, 58)),  # hue 39: yellow
                    "h.blue": ("hex", "blue", False, (90, 90, 90))}  # named variants get no hue tag
        tags = swatches.column_semantics(measured)
        self.assertEqual({t[0] for k, t in tags.items()}, {"hue:autumn_yellow"})  # one meaning per column
        self.assertNotIn("h.blue", tags)
        self.assertEqual(tags["c.color5"][1], "lightness:light")


class DerivedTests(unittest.TestCase):
    """Revision 32: derived assets (curation/derived.json)."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        os.makedirs(os.path.join(self.tmp.name, "curation"))
        rules = {"rules": [
            {"match": r"^kk\.forest\.tree_1_a\.color\d$", "suffix": "ancient", "scale": 2.6, "tags": ["size:ancient"],
             "curate": {"scatter": "tree_ancient"}},
            {"match": r"^kk\.mixed1\.flax_flower_a$", "suffix": "red", "uv_remap": {"rect": [0.5, 0.5, 1, 1], "offset": [-0.5, 0]},
             "tint": "ground"},
            {"match": r"^kk\.resource\.wood_log_a$", "suffix": "fallen", "scale": 1.6, "sink": 0.15}]}
        with open(os.path.join(self.tmp.name, "curation", "derived.json"), "w", encoding="utf-8") as f:
            json.dump(rules, f)
        self.root, asset.ROOT = asset.ROOT, self.tmp.name
        asset.DERIVED.clear()

    def tearDown(self):
        asset.ROOT = self.root
        asset.DERIVED.clear()
        self.tmp.cleanup()

    def test_ids_tags_and_derive_block(self):
        src = [{"id": "kk.forest.tree_1_a.color2", "pack": "forest", "tags": ["variant:color2"]},
               {"id": "kk.mixed1.flax_flower_a", "pack": "mixed1", "tags": []},
               {"id": "kk.resource.wood_log_a", "pack": "resource", "tags": []},
               {"id": "kk.forest.tree_1_b.color2", "pack": "forest", "tags": []}]
        out = {e["id"]: e for e in asset.derived_entries(src)}
        self.assertEqual(sorted(out), ["mm.forest.tree_1_a_ancient.color2", "mm.mixed1.flax_flower_a_red", "mm.resource.wood_log_a_fallen"])
        tree = out["mm.forest.tree_1_a_ancient.color2"]
        self.assertEqual(tree["derived_from"], "kk.forest.tree_1_a.color2")
        self.assertEqual(tree["derive"], {"scale": 2.6})
        self.assertIn("size:ancient", tree["tags"])
        self.assertEqual(out["mm.resource.wood_log_a_fallen"]["derive"], {"scale": 1.6, "sink": 0.15})
        # revision 45: `tint` reaches the derive block (the index then tags tint:ground instead of the measured hue)
        self.assertEqual(out["mm.mixed1.flax_flower_a_red"]["derive"]["tint"], "ground")
        self.assertNotIn("size:ancient", src[0]["tags"])  # the source entry is not mutated

    def test_derived_entries_twice_in_one_process_and_uncurated_sources(self):
        src = [{"id": "kk.forest.tree_1_a.color1", "pack": "forest", "tags": []}]
        asset.derived_entries(src)
        asset.derived_entries(src)  # a second index() in the same process: no "derived twice"
        props = {"rules": [], "exclude_packs": ["forest"]}
        self.assertEqual(asset.curate("mm.forest.tree_1_a_ancient.color1", props), {})  # source excluded: uncurated

    def test_curation_is_the_sources_overridden_by_the_rule(self):
        asset.derived_entries([{"id": "kk.forest.tree_1_a.color1", "pack": "forest", "tags": []}])
        props = {"rules": [{"match": r"^kk\.forest\.tree_", "class": "tree", "scatter": "tree"}]}
        import re
        props["rules"][0]["_re"] = re.compile(props["rules"][0]["match"])
        self.assertEqual(asset.curate("mm.forest.tree_1_a_ancient.color1", props).get("scatter"), "tree_ancient")
        self.assertEqual(asset.curate("mm.forest.tree_1_a_ancient.color1", props).get("class"), "tree")

    def test_uv_remap_moves_only_vertices_inside_the_rect(self):
        import charlod
        doc, binary = tiny_gltf()
        binary = bytearray(binary)
        doc["meshes"][0]["primitives"][0]["attributes"]["TEXCOORD_0"] = charlod.append_accessor(
            doc, binary, [(0.1, 0.1), (0.6, 0.7), (0.9, 0.99)], 5126, "VEC2")
        doc, binary = asset.apply_uv_remap(doc, bytes(binary), {"rect": [0.5, 0.5, 1, 1], "offset": [-0.5, 0]})
        uv = gltfio.read_accessor(doc, binary, doc["meshes"][0]["primitives"][0]["attributes"]["TEXCOORD_0"])
        self.assertEqual([tuple(round(c, 4) for c in t) for t in uv], [(0.1, 0.1), (0.1, 0.7), (0.4, 0.99)])
        with self.assertRaises(asset.IndexError_):
            asset.apply_uv_remap(doc, binary, {"rect": [0.95, 0.0, 1, 0.05], "offset": [0, 0]})

    def test_uv_remap_list_moves_each_vertex_once_by_its_source_rect(self):
        import charlod
        doc, binary = tiny_gltf()
        binary = bytearray(binary)
        doc["meshes"][0]["primitives"][0]["attributes"]["TEXCOORD_0"] = charlod.append_accessor(
            doc, binary, [(0.8, 0.1), (0.9, 0.1), (0.1, 0.9)], 5126, "VEC2")
        # the first remap lands inside the second's rect: no chaining
        remaps = [{"rect": [0.75, 0, 0.875, 0.25], "offset": [0.125, 0]}, {"rect": [0.875, 0, 1, 0.25], "offset": [-0.75, 0.5]}]
        doc, binary = asset.apply_uv_remap(doc, bytes(binary), remaps)
        uv = gltfio.read_accessor(doc, binary, doc["meshes"][0]["primitives"][0]["attributes"]["TEXCOORD_0"])
        self.assertEqual([tuple(round(c, 4) for c in t) for t in uv], [(0.925, 0.1), (0.15, 0.6), (0.1, 0.9)])

    def test_merge_rule_one_entry_per_variant_every_part_has(self):
        rule = {"merge": "pebbles_a", "pack": "forest", "sink": 0.2,
                "parts": [{"model": "rock_5_a", "pos": [0.1, 0, 0]}, {"model": "rock_2_a", "yaw": 90, "scale": 0.8}]}
        src = [{"id": f"kk.forest.rock_5_a.color{i}", "pack": "forest", "tags": [], "source": f"r5a{i}.gltf"} for i in (1, 2)]
        src += [{"id": "kk.forest.rock_2_a.color1", "pack": "forest", "tags": [], "source": "r2a1.gltf"}]
        out = asset._merged_entries(rule, src, {e["id"]: e for e in src})
        self.assertEqual([e["id"] for e in out], ["mm.forest.pebbles_a.color1"])  # color2 lacks rock_2_a
        parts = out[0]["derive"]["merge"]
        self.assertEqual([(p["id"], p["source"], p["yaw"], p["scale"]) for p in parts],
                         [("kk.forest.rock_5_a.color1", "r5a1.gltf", 0, 1.0), ("kk.forest.rock_2_a.color1", "r2a1.gltf", 90, 0.8)])
        self.assertEqual(out[0]["derive"]["sink"], 0.2)

    def test_merge_parts_places_each_part(self):
        doc, binary = tiny_gltf()
        path = os.path.join(self.tmp.name, "t.glb")
        with open(path, "wb") as f:
            f.write(gltfio.write_glb(doc, binary))
        parts = [{"id": "a", "source": "t.glb", "pos": [0, 0, 0], "yaw": 0, "scale": 1.0},
                 {"id": "b", "source": "t.glb", "pos": [5, 0, 0], "yaw": 90, "scale": 2.0}]
        merged, mbin, images = asset.merge_parts(self.tmp.name, parts)
        self.assertEqual(images, {})
        lo, hi = gltfio.stats(merged)["bounds"]
        # part b: x' = 5 + 2 * (rotated x): yaw +90 maps +x to -z, so the triangle spans x 5..5 and z -2..0, y 0..4
        self.assertAlmostEqual(hi[0], 5.0, places=5)
        self.assertAlmostEqual(hi[1], 4.0, places=5)
        self.assertAlmostEqual(lo[2], -2.0, places=5)

    def test_sink_rests_the_lowest_point_below_ground(self):
        doc, _ = tiny_gltf(translation=(0.0, -1.0, 0.0))  # y spans -1 .. 1 (a centred origin)
        doc = asset.rest_on_ground(doc, 0.25, False)
        lo, hi = gltfio.stats(doc)["bounds"]
        self.assertAlmostEqual(lo[1], -0.5)
        self.assertAlmostEqual(hi[1], 1.5)


class ServeTests(unittest.TestCase):
    """`asset serve` under the parallel load of a 100-character scene: no reset, no refusal (Bad Gateway behind Vite)."""
    N = 64
    IDLE = 0.5  # seconds; production is 120

    def setUp(self):
        import threading
        self.tmp = tempfile.TemporaryDirectory()
        self.files = {}
        for i in range(self.N):
            data = bytes([i]) * (4096 + 997 * i)
            self.files[f"kk.t.a{i}-1.glb"] = data
            with open(os.path.join(self.tmp.name, f"kk.t.a{i}-1.glb"), "wb") as f:
                f.write(data)
        self.server = asset.AssetServer(("127.0.0.1", 0), root=self.tmp.name, idle_timeout=self.IDLE)
        self.port = self.server.server_address[1]
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()
        self.tmp.cleanup()

    def _burst(self, fetch):
        import threading
        results, gate = {}, threading.Barrier(self.N)

        def run(name):
            gate.wait()  # all N connect at the same instant
            try:
                results[name] = fetch(name)
            except Exception as e:  # noqa: BLE001 - the failure IS the assertion
                results[name] = e
        ts = [threading.Thread(target=run, args=(n,)) for n in self.files]
        [t.start() for t in ts]
        [t.join(30) for t in ts]
        bad = {n: r for n, r in results.items() if r != (200, self.files[n])}
        self.assertEqual(len(results), self.N)
        self.assertEqual(bad, {}, f"{len(bad)}/{self.N} failed")

    def _get(self, conn, name):
        conn.request("GET", "/" + name)
        r = conn.getresponse()
        return r.status, r.read()

    @SLOW
    def test_concurrent_gets_one_connection_each(self):
        import http.client
        def fetch(name):
            c = http.client.HTTPConnection("127.0.0.1", self.port, timeout=20)
            try:
                return self._get(c, name)
            finally:
                c.close()
        self._burst(fetch)

    @SLOW
    def test_keep_alive_reuses_connections_under_parallel_load(self):
        import http.client

        def fetch(name):  # 3 requests on one persistent connection, the last one is the checked one
            c = http.client.HTTPConnection("127.0.0.1", self.port, timeout=20)
            self._get(c, name)
            self.assertEqual(self._get(c, "missing.glb")[0], 404)  # an error response must not break keep-alive
            out = self._get(c, name)
            c.close()
            return out
        self._burst(fetch)

    @SLOW
    def test_idle_keep_alive_connections_are_closed_and_their_threads_released(self):
        import http.client
        import threading
        import time
        base = threading.active_count()
        conns = []
        for name in list(self.files)[:16]:
            c = http.client.HTTPConnection("127.0.0.1", self.port, timeout=10)
            self.assertEqual(self._get(c, name), (200, self.files[name]))  # connection stays open (keep-alive)
            conns.append(c)
        self.assertGreaterEqual(threading.active_count(), base + 16)  # one handler thread per idle connection
        deadline = time.monotonic() + 10 * self.IDLE + 5
        while threading.active_count() > base and time.monotonic() < deadline:
            time.sleep(0.05)
        self.assertEqual(threading.active_count(), base, "idle handler threads not released")
        for c in conns:  # the server closed its end: the client sees EOF
            c.sock.settimeout(5)
            self.assertEqual(c.sock.recv(1), b"")
            c.close()


class BuilderTests(unittest.TestCase):
    """Revision 46: builder assets (scripts/builders.py)."""
    MAT = {"seed": 52, "radius_m": 1.0, "height_m": 0.18, "aspect": 0.75, "lobes": [5, 7], "lobe_len": [0.7, 1.15],
           "notch": [0.5, 0.68], "missing_share": 0.12, "heart_offset": 0.25, "mid": 0.5, "lift_share": 0.5,
           "lift_m": [0.05, 0.2], "max_tris": 64}

    def test_ground_mat_is_deterministic_in_budget_and_on_the_ground(self):
        import builders
        a, b = builders.build("ground_mat", self.MAT), builders.build("ground_mat", self.MAT)
        self.assertEqual(a, b)  # a rebuild of an unchanged rule is byte-identical: revisions stay put
        self.assertEqual(len(a) % 9, 0)  # 9 triangles per lobe
        self.assertTrue(45 <= len(a) <= 63)  # 5-7 lobes, under mmo-main's 64
        ys = [p[1] for pts, _, _ in a for p in pts]
        self.assertAlmostEqual(min(ys), -0.02)  # notches tuck just under the ground: no visible seam
        rim = {p for pts, _, _ in a for p in pts if p[1] < 0.18 * 0.6 - 1e-9}  # rim vertices (inner ring is >= 60 % H)
        self.assertTrue(any(0.05 - 0.03 <= p[1] <= 0.2 + 0.03 for p in rim))  # some lobe tips are lifted 5-20 cm
        self.assertLessEqual(max(ys), 0.18 + 0.2 * 0.5 + 0.03 + 1e-9)
        for _, uvs, column in a:
            self.assertTrue(all(0 <= s <= 1 and 0 <= t <= 1 for s, t in uvs))
            self.assertEqual(column, 0)

    def test_leaf_litter_bed_and_leaves(self):
        import builders
        prm = {"seed": 41, "radius_m": 0.8, "leaves": 13, "leaf_m": [0.24, 0.42], "lift_m": 0.025, "fold": 0.12,
               "columns": [4, 5, 6], "bed": {"ring": 12, "size": 0.85, "swatches": [[3, 1], [1, 1]]}, "max_tris": 64}
        tris = builders.build("leaf_litter", prm)
        self.assertEqual(tris, builders.build("leaf_litter", prm))
        self.assertEqual(len(tris), 12 + 13 * 4)  # the bed's fan + four triangles per folded leaf
        self.assertEqual({c for _, _, c in tris[:12]}, {(3, 1), (1, 1)})  # bed facets alternate the two bark swatches
        self.assertTrue({c for _, _, c in tris[12:]} <= {4, 5, 6})  # leaves sample the autumn columns only
        leaf_ys = [p[1] for pts, _, _ in tris[12:] for p in pts]
        self.assertGreater(min(leaf_ys), 0.0)  # every leaf rests above the ground (the bed crown is 0.02 m)

    def test_fern_fronds_arch_and_stay_in_budget(self):
        import builders
        prm = {"seed": 62, "fronds": [7, 8], "length_m": [1.1, 1.45], "width_m": 0.19, "segments": 6, "pinna": 2.2,
               "rise_deg": [58, 75], "droop_deg": [70, 100], "max_tris": 180}
        tris = builders.build("fern", prm)
        self.assertEqual(tris, builders.build("fern", prm))
        per_frond = 2 * 6 + 2 * 5  # the blade strip + a tooth per side at each inner segment boundary
        self.assertEqual(len(tris) % per_frond, 0)
        self.assertIn(len(tris) // per_frond, (7, 8))
        ys = [p[1] for pts, _, _ in tris for p in pts]
        self.assertTrue(0.5 < max(ys) < 1.0)  # a fern stands knee-high
        self.assertGreaterEqual(min(ys), 0.0)

    STALL = {"seed": 71, "width_m": 3.0, "depth_m": 2.0, "front_m": 2.9, "back_m": 2.3, "stripes": 6, "goods": 3,
             "counter_m": 1.0, "cells": {"wood": [2, 1], "dark_wood": [7, 1], "plank": [3, 2], "cloth": [5, 2],
                                         "produce": [[4, 3], [4, 1]]}, "max_tris": 220}

    def test_stall_stripes_take_the_team_cell_and_posts_stay_under_the_awning(self):
        import builders
        tris = builders.build("stall", self.STALL)
        self.assertEqual(tris, builders.build("stall", self.STALL))
        self.assertEqual(sum(1 for _, _, c in tris if c == ("team",)), 3 * 3)  # 3 team stripes: 2 roof tris + 1 flap
        awning = [p for pts, _, c in tris if c in (("team",), ("cell", 5, 2)) for p in pts]
        posts = [p for pts, _, c in tris if c == ("cell", 7, 1) for p in pts]
        for x, z in ((-1.5, 1.0), (1.5, -1.0)):  # every post top sits below the awning above it
            top = max(p[1] for p in posts if abs(p[0] - x) < 0.1 and abs(p[2] - z) < 0.1)
            roof = min(p[1] for p in awning if abs(p[2] - z) < 0.6 and p[1] > 2.0)
            self.assertLess(top, roof + 0.25)

    def test_stall_colliders_leave_the_awning_open(self):
        import builders
        import colliders
        out = colliders.stall_colliders([pts for pts, _, _ in builders.build("stall", self.STALL)])
        self.assertEqual(len(out), 5)  # the counter (with its goods) and four posts
        self.assertTrue(all(c["role"] == "obstacle" and c["center"][1] + c["size"][1] / 2 <= 2.0 + 1e-9 for c in out))
        counter = max(out, key=lambda c: c["size"][0])
        self.assertGreater(counter["center"][2], 0.3)  # at the front: the back half (the vendor's side) stays open

    def test_split_poly_cuts_a_triangle_and_interpolates(self):
        tri = [{"POSITION": (-2.0, 0.0, 0.0), "TEXCOORD_0": (0.0, 0.0)},
               {"POSITION": (2.0, 0.0, 0.0), "TEXCOORD_0": (1.0, 0.0)},
               {"POSITION": (2.0, 4.0, 0.0), "TEXCOORD_0": (1.0, 1.0)}]
        below, above = asset._split_poly(tri, 0, -1.0)
        self.assertEqual(len(below), 3)  # the corner left of x = -1
        self.assertEqual(len(above), 4)  # the rest: a quad
        cut = [v for v in below if abs(v["POSITION"][0] + 1.0) < 1e-9]
        self.assertEqual(len(cut), 2)
        self.assertTrue(any(abs(v["TEXCOORD_0"][0] - 0.25) < 1e-9 for v in cut))  # u interpolated a quarter along
        self.assertEqual(asset._split_poly(tri, 0, -3.0), ([], tri))  # all on one side: unchanged

    def test_cap_samples_follow_the_relief(self):
        segs = [((0.0, -0.5), (0.4, -0.5)), ((0.0, 0.5), (0.4, 0.5)),  # the plinth, 1 m deep, to 0.4 m
                ((0.4, -0.25), (4.0, -0.25)), ((0.4, 0.33), (4.0, 0.33))]  # the wall above, bricks on the front
        samples = asset._cap_samples(segs, 0.1)
        self.assertEqual(samples[0], (0.0, -0.5, 0.5))
        top = samples[-1]
        self.assertAlmostEqual(top[0], 4.0)
        self.assertEqual((top[1], top[2]), (-0.25, 0.33))

    def test_punch_hole_removes_exactly_the_star(self):
        import charlod
        doc = {"asset": {"version": "2.0"}, "buffers": [{"byteLength": 0}], "accessors": [], "bufferViews": [],
               "meshes": [{"primitives": [{"attributes": {}}]}]}
        binary = bytearray()
        quad = [(-2.0, 0.0, -2.0), (2.0, 0.0, -2.0), (2.0, 0.0, 2.0), (-2.0, 0.0, 2.0)]
        prim = doc["meshes"][0]["primitives"][0]
        prim["attributes"]["POSITION"] = charlod.append_accessor(doc, binary, quad, 5126, "VEC3")
        prim["indices"] = charlod.append_accessor(doc, binary, [0, 2, 1, 0, 3, 2], 5125, "SCALAR")
        spec = {"seed": 81, "points": 14, "radius_m": [0.45, 1.25], "center": [0.3, -0.2]}
        doc, out = asset.punch_hole(doc, bytes(binary), spec)
        pos = gltfio.read_accessor(doc, out, prim["attributes"]["POSITION"])
        idx = [k[0] for k in gltfio.read_accessor(doc, out, prim["indices"])]
        flat = [[pos[i] for i in idx[t:t + 3]] for t in range(0, len(idx), 3)]
        top = [t for t in flat if all(abs(v[1]) < 1e-9 for v in t)]  # the slab's face (a flat slab has no rim caps)
        area = sum(abs((b[0] - a[0]) * (c[2] - a[2]) - (b[2] - a[2]) * (c[0] - a[0])) / 2 for a, b, c in top)
        star = asset.hole_outline(spec)
        cx, cz = sum(x for x, _ in star) / len(star), sum(z for _, z in star) / len(star)
        hole = sum(abs((x0 - cx) * (z1 - cz) - (z0 - cz) * (x1 - cx)) / 2
                   for (x0, z0), (x1, z1) in zip(star, star[1:] + star[:1]))
        self.assertAlmostEqual(area, 16.0 - hole, places=6)
        self.assertLess(len(top), 60)  # wedge cuts: no fragmentation across the tile

    def test_crumble_corner_leaves_nothing_beyond_either_break(self):
        import charlod
        import colliders
        doc = {"asset": {"version": "2.0"}, "buffers": [{"byteLength": 0}], "accessors": [], "bufferViews": [],
               "meshes": [{"primitives": [{"attributes": {}}]}], "nodes": [{"mesh": 0}], "scenes": [{"nodes": [0]}]}
        binary = bytearray()
        quad = [(-2.0, 0.05, -2.0), (2.0, 0.05, -2.0), (2.0, 0.05, 2.0), (-2.0, 0.05, 2.0)]
        prim = doc["meshes"][0]["primitives"][0]
        prim["attributes"]["POSITION"] = charlod.append_accessor(doc, binary, quad, 5126, "VEC3")
        prim["indices"] = charlod.append_accessor(doc, binary, [0, 2, 1, 0, 3, 2], 5125, "SCALAR")
        edges = [{"side": "+z", "at_m": 0.6, "jag_m": 0.3, "seed": 92, "segments": 10},
                 {"side": "+x", "at_m": 0.6, "jag_m": 0.3, "seed": 93, "segments": 10}]
        doc, out = asset.crumble(doc, bytes(binary), {"edges": edges})
        lines = [(e["side"], asset.crumble_line(e)) for e in edges]

        def f(line, u):
            for (u0, w0), (u1, w1) in zip(line, line[1:]):
                if u0 - 1e-9 <= u <= u1 + 1e-9:
                    return w0 + (w1 - w0) * (u - u0) / (u1 - u0)
        tris = colliders.world_triangles(doc, out)
        for t in tris:
            for x, _, z in t:
                for side, line in lines:
                    u, w = (x, z) if side == "+z" else (z, x)
                    self.assertLessEqual(w, f(line, u) + 1e-4)  # nothing in the pit, cliffs included (0.1 mm: float32)
        self.assertAlmostEqual(min(p[1] for t in tris for p in t), 0.05 - 4.0)  # the cliff reaches one level down
        self.assertEqual(asset.crumble_check(tris, {"edges": edges}, 0.05), [])  # closed cliffs, nothing stray

    def test_merged_entries_carry_yaw_and_squash(self):
        src = [{"id": "kk.dungeon.wall_half", "pack": "dungeon", "source": "w.gltf", "tags": []}]
        rule = {"merge": "wall_diagonal", "pack": "dungeon", "scale_xyz": [0.9428, 1.0, 1.0], "yaw": 45,
                "parts": [{"model": "wall_half", "pos": [x, 0, 0]} for x in (-3.0, -1.0, 1.0)]}
        asset.DERIVED.clear()
        try:
            out = asset._merged_entries(rule, src, {e["id"]: e for e in src})
            self.assertEqual([e["id"] for e in out], ["mm.dungeon.wall_diagonal"])
            self.assertEqual(out[0]["derive"]["yaw"], 45)
            self.assertEqual(out[0]["derive"]["scale_xyz"], [0.9428, 1.0, 1.0])
            self.assertAlmostEqual(6.0 * 0.9428, 4 * math.sqrt(2), places=3)  # three halves span the cell diagonal
        finally:
            asset.DERIVED.clear()

    def test_obb_colliders_turn_once_and_round_to_float32(self):
        obbs = asset.obb_colliders([{"role": "wall", "center": [1.0, 2.0, 0.0], "half": [2.83, 2.0, 0.25]}], 45)
        c = obbs[0]
        self.assertEqual(c["shape"], "obb")
        self.assertEqual(c["axis_x"], [asset._f32(math.cos(math.pi / 4)), asset._f32(-math.sin(math.pi / 4))])
        self.assertAlmostEqual(c["center"][0], 0.7071, places=4)  # the centre turned with the piece: +x -> (0.707, -0.707)
        self.assertAlmostEqual(c["center"][2], -0.7071, places=4)
        u, w = asset.obb_local(c, c["center"][0] + 0.6, c["center"][2] + 0.8)  # 3-4-5 in reverse: along/across
        self.assertAlmostEqual(u, 0.6 * 0.70710677 - 0.8 * 0.70710677, places=6)
        self.assertAlmostEqual(w, 0.6 * 0.70710677 + 0.8 * 0.70710677, places=6)

    def test_obb_check_flags_an_uncovered_vertex_and_an_oversized_box(self):
        wall = [((-2.8, 0.0, -0.25), (2.8, 0.0, 0.25), (2.8, 3.0, 0.25)), ((-2.8, 0.0, -0.25), (2.8, 3.0, 0.25), (-2.8, 3.0, -0.25))]
        good = asset.obb_colliders([{"role": "wall", "center": [0.0, 1.5, 0.0], "half": [2.83, 1.5, 0.25]}], 0)
        self.assertEqual(asset.obb_check(good, wall, 5.66), [])
        thin = asset.obb_colliders([{"role": "wall", "center": [0.0, 1.5, 0.0], "half": [2.83, 1.5, 0.05]}], 0)
        self.assertTrue(any("outside" in m for m in asset.obb_check(thin, wall, 5.66)))
        fat = asset.obb_colliders([{"role": "wall", "center": [0.0, 1.5, 0.0], "half": [2.83, 1.5, 0.6]}], 0)
        self.assertTrue(any("larger" in m for m in asset.obb_check(fat, wall, 5.66)))

    def test_max_tris_and_unknown_builder_raise(self):
        import builders
        with self.assertRaises(ValueError):
            builders.build("ground_mat", {**self.MAT, "max_tris": 30})
        with self.assertRaises(ValueError):
            builders.build("nope", {})

    def test_face_normal_takes_the_sky_side(self):
        import builders
        cw_from_above = ((0, 0, 0), (1, 0, 0), (0, 0, 1))  # x then z: clockwise seen from +y (right-handed, y up)
        self.assertEqual(builders.face_normal(*cw_from_above, up_side=False), (0.0, -1.0, 0.0))
        self.assertEqual(builders.face_normal(*cw_from_above), (0.0, 1.0, 0.0))

    def test_built_entries_one_per_reference_variant(self):
        src = [{"id": f"kk.forest.grass_1_a_singlesided.color{k}", "pack": "forest", "source": "x.gltf",
                "tags": [f"variant:color{k}"]} for k in (1, 2)] + [{"id": "kk.forest.grass_1_b_singlesided.color1",
                                                                    "pack": "forest", "source": "y.gltf", "tags": []}]
        rule = {"build": "ground_cover_b", "pack": "forest", "ref": "grass_1_a_singlesided", "builder": "ground_mat",
                "params": self.MAT, "tags": ["t:x"]}
        asset.DERIVED.clear()
        try:
            out = asset._built_entries(rule, src)
            self.assertEqual([e["id"] for e in out], ["mm.forest.ground_cover_b.color1", "mm.forest.ground_cover_b.color2"])
            self.assertEqual(out[0]["derived_from"], "kk.forest.grass_1_a_singlesided.color1")
            self.assertEqual(out[0]["derive"]["build"], {"builder": "ground_mat", "params": self.MAT})
            self.assertIn("t:x", out[1]["tags"])
            self.assertEqual(len(asset._built_entries({**rule, "build": "gc_x", "variants": ["color2"]}, src)), 1)
        finally:
            asset.DERIVED.clear()


class FlameTests(unittest.TestCase):
    """Revision 56: flames marked emissive in `_FLAGS` (flames.py)."""
    WARM, BODY, WICK = (250, 165, 58), (200, 200, 205), (90, 80, 70)

    @staticmethod
    def _png(cells):
        """A 4 x 1 px atlas: one colour per texel (u = (i + 0.5) / 4)."""
        return (4, 1, 3, [bytearray(b for c in cells for b in c)])

    @staticmethod
    def _doc(tris):
        """A one-primitive glTF from [(three positions, texel index)]."""
        import charlod
        doc = {"asset": {"version": "2.0"}, "buffers": [{"byteLength": 0}], "materials": [
            {"pbrMetallicRoughness": {"baseColorTexture": {"index": 0}, "metallicFactor": 0}}]}
        binary = bytearray()
        pos = [p for t, _ in tris for p in t]
        uv = [((u + 0.5) / 4, 0.5) for _, u in tris for _ in range(3)]
        prim = {"attributes": {"POSITION": charlod.append_accessor(doc, binary, pos, 5126, "VEC3"),
                               "TEXCOORD_0": charlod.append_accessor(doc, binary, uv, 5126, "VEC2")},
                "indices": charlod.append_accessor(doc, binary, list(range(len(pos))), 5125, "SCALAR"), "material": 0}
        doc["meshes"] = [{"primitives": [prim]}]
        doc["nodes"] = [{"mesh": 0}]
        doc["buffers"] = [{"byteLength": len(binary)}]
        return doc, bytes(binary)

    def test_warm_takes_flame_texels_not_bone_or_wood(self):
        import flames
        self.assertTrue(flames.warm((248, 154, 57)))
        self.assertFalse(flames.warm((232, 206, 181)))  # skull bone, saturation 0.53
        self.assertFalse(flames.warm((172, 106, 78)))  # scaffold wood

    def test_split_marks_only_the_flame_vertices(self):
        import flames
        body = ((0, 0, 0), (1, 0, 0), (0, 1, 0))
        flame = ((0, 1, 0), (0.1, 1.3, 0), (0.05, 1.2, 0.05))
        doc, binary = self._doc([(body, 1), (flame, 0)])
        png = self._png([self.WARM, self.BODY, self.BODY, self.BODY])
        doc, binary, n = flames.split(doc, binary, png)
        self.assertEqual(n, 1)
        p = doc["meshes"][0]["primitives"][0]
        fl = gltfio.read_accessor(doc, binary, p["attributes"]["_FLAGS"])
        pos = gltfio.read_accessor(doc, binary, p["attributes"]["POSITION"])
        lit = {tuple(round(c, 3) for c in q) for q, f in zip(pos, fl) if f[0] > 0.99}
        self.assertEqual(lit, {tuple(round(float(c), 3) for c in v) for v in flame})
        self.assertTrue(all(f[1] < 0.01 and f[3] > 0.99 for f in fl))  # G = metallic 0, A = opaque
        b = flames.flame_bounds(doc, binary)
        self.assertAlmostEqual(b[1][1], 1.3, places=5)
        self.assertEqual(len(doc["materials"]), 1)  # D21: still one material

    def test_split_refuses_a_piece_without_flame(self):
        import flames
        doc, binary = self._doc([(((0, 0, 0), (1, 0, 0), (0, 1, 0)), 1)])
        with self.assertRaises(ValueError):
            flames.split(doc, binary, self._png([self.WARM, self.BODY, self.BODY, self.BODY]))

    def test_wick_anchors_skip_dark_parts_under_something(self):
        import flames
        png = self._png([self.WARM, self.BODY, self.WICK, self.BODY])
        wick = [((0, 1, 0), (0.02, 1, 0), (0.01, 1.05, 0.01))]
        buried = [((1, 0.5, 0), (1.02, 0.5, 0), (1.01, 0.55, 0.01))]  # a dark sliver under a lid
        lid = [((0.99, 0.8, -0.01), (1.03, 0.8, -0.01), (1.01, 0.8, 0.03))]
        doc, binary = self._doc([(t, 2) for t in wick + buried] + [(t, 1) for t in lid])
        (p, vs, fl, rest), = flames.classify(doc, binary, png)
        (x, y, z), = flames.anchors(vs, rest, png, "wicks")
        self.assertAlmostEqual(x, 0.01, places=5)
        self.assertAlmostEqual(y, 1.05, places=5)

    def test_atlas_offset_finds_the_shifted_gradient_or_refuses(self):
        import flames
        grad = [(250, 200 - 10 * i, 60) for i in range(8)]
        dpng = (16, 8, 3, [bytearray(b for x in range(16) for b in (grad[y] if x < 8 else (0, 0, 0))) for y in range(8)])
        tpng = (16, 8, 3, [bytearray(b for x in range(16) for b in (grad[y] if x >= 8 else (10, 10, 10))) for y in range(8)])
        donor = [{"TEXCOORD_0": ((x + 0.5) / 16, (y + 0.5) / 8)} for x, y in ((1, 1), (2, 5), (3, 7))]
        self.assertEqual(flames.atlas_offset(donor, dpng, tpng, step=8), (0.5, 0.0))
        brown = (16, 8, 3, [bytearray([120, 80, 50] * 16) for _ in range(8)])
        with self.assertRaises(ValueError):
            flames.atlas_offset(donor, dpng, brown, step=8)


class ImpostorLayoutTests(unittest.TestCase):
    """Revision 57: one impostor atlas layout per catalogue (TERRA: every impostor in one draw)."""

    def test_one_layout_gives_its_atlas_size_and_a_second_fails_the_build(self):
        lay = {"grid": [8, 3], "view_px": 64, "yaws": 8, "elevations_deg": [0, 40], "top": True}
        out = asset.catalogue_impostor_layout({json.dumps(lay): ["a", "b"]})
        self.assertEqual((out["width"], out["height"]), (512, 192))
        self.assertIsNone(asset.catalogue_impostor_layout({}))
        other = {**lay, "view_px": 128}
        with self.assertRaises(asset.IndexError_):
            asset.catalogue_impostor_layout({json.dumps(lay): ["a"], json.dumps(other): ["c"]})


class MotorSoakColliderTests(unittest.TestCase):
    """Revision 58: findings of MOTOR's dungeon soak."""

    def test_a_wall_torch_never_blocks_a_floor_torch_still_may(self):
        import colliders
        pts = [(-0.275, -0.38, 0.0), (0.275, 0.77, 0.62)]
        self.assertEqual(colliders.prop_colliders({"class": "torch", "mount": "wall_face"}, pts)[0], [])
        self.assertFalse(colliders.prop_colliders({"class": "torch", "mount": "wall_face"}, pts)[2])
        self.assertTrue(colliders.prop_colliders({"class": "torch"}, pts)[2])  # 0.62 m footprint: an obstacle box


class CustomPackTests(unittest.TestCase):
    """Revision 61: our own Blender models as a second source (custom packs)."""

    def test_custom_pack_names_cu_ids_and_resolves_under_custom_root(self):
        e = asset.name_source("Custom Steampunk/hoverbike.gltf")
        self.assertEqual((e["id"], e["pack"], e["tags"]), ("cu.steam.hoverbike", "steam", ["pack:steam"]))
        self.assertEqual(asset.src_path("C:/kaykit", "Custom Steampunk/hoverbike.gltf"),
                         os.path.join(asset.CUSTOM_ROOT, "Custom Steampunk/hoverbike.gltf"))
        self.assertEqual(asset.name_source("KayKit Medieval Hexagon Pack 1.0.1/Assets/gltf/barrel.gltf")["id"], "kk.hex.barrel")
        self.assertEqual(asset.src_path("C:/kaykit", "KayKit Medieval Hexagon Pack 1.0.1/x.gltf"),
                         os.path.join("C:/kaykit", "KayKit Medieval Hexagon Pack 1.0.1/x.gltf"))


if __name__ == "__main__":
    unittest.main()
