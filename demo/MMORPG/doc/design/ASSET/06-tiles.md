# ASSET — dungeon tiles (A3), proposal

**Date:** 2026-11-06 · **Status:** Frozen 2026-11-06 (ASSET_FORMAT revision 6, catalogue 11), confirmed by DUNGN with 7 additions · **Owner:** `mmo-asset`
**Answers:** `doc/design/DUNGN/README.md` §2, §2.1 (half-edge convention), §5.1. The same pieces are TERRA's ruin
dressing: curated once, for both.

## 1. Kind: stay `prop`, add a `tile` block

Dungeon pieces keep `kind: prop` and gain a **`tile` block** in their descriptor (and a summary in the catalogue entry).

- A new kind would make every existing reader skip them (rule 3), TERRA's ruin dressing and the browser included; the
  block is additive (rule 2): readers that do not know tiles keep placing them as props.
- `tile` is present on every piece DUNGN places on the grid (floors, walls, joints, stairs, ceiling, multi-cell,
  structural props: pillars, columns, bars, barriers, scaffold). Dressing (tables, barrels, chests…) has no `tile`
  block, only tags, plus `mount` / `light` where they apply.

## 2. The `tile` block

```json
"tile": {
  "grid": { "cell_m": 4, "level_m": 4 },
  "slot": "edge",
  "footprint": [1, 1, 1],
  "anchor": { "at": "edge_mid", "offset_m": [0, 0, 0] },
  "covers": ["-x", "+x"],
  "opening": "door",
  "connectors": [],
  "symmetry": "half",
  "faces": "both",
  "joint_overlap_m": 0.5,
  "walk": { "kind": "none" }
}
```

| Field | Values | Meaning |
|---|---|---|
| `grid` | `{cell_m, level_m}` | 4 / 4 for the Dungeon Pack; carried per tile so a consumer never hard-codes it |
| `slot` | `cell` · `edge` · `vertex` · `multi` · `wall_mount` · `free` | Which slot space the piece occupies (DUNGN §3.3) |
| `footprint` | `[w, d, levels]` in cells | `[1,1,1]` for cells, `[1,1,2]` / `[1,2,2]` for stairs, `[2,2,1]` for the 8×8 floors, `[2,1,1]` for `wall_doorway_tsplit` |
| `anchor` | `{at, offset_m}`, `at` ∈ `cell_center` · `edge_mid` · `vertex` · `cell_corner` | Where the asset origin sits relative to its slot at rotation 0; `offset_m` when it does not sit exactly there (scaffold pieces: 0.5 m) |
| `covers` | subset of `-x`, `+x`, `-z`, `+z` | **Half-edges** the piece occupies at rotation 0, relative to its anchor (DUNGN §2.1): full wall `[-x,+x]`, `wall_half` `[+x]`, `wall_half_endcap` `[-x]`, corner `[-x,+z]`, T `[-x,+x,+z]`, crossing all four, pillar `[]` (vertex only). For a vertex piece, `covers` IS its incident mask |
| `opening` | absent · `door` · `gate` · `window` · `arch` | Full-edge-only pieces (never part of a joint); its value is the edge's connector type |
| `connectors` | `[{side, index, level, type}]` | Cells, multi-cell and stairs: one per boundary edge of the footprint that is not plain wall. `side` ∈ `-x +x -z +z`, `index` along the side (multi-cell), `level` (0 = bottom), `type` ∈ `wall` · `door` · `gate` · `window` · `arch` · `open` · `stair_top` · `stair_bottom` |
| `symmetry` | `none` · `half` · `quarter` | Distinct quarter turns: `quarter` = 1 (a floor), `half` = 2 (a two-sided wall), `none` = 4 |
| `faces` | `both` · `+z` | One-sided edge pieces (`inset*`, `shelves`, scaffold): the room side is local +Z |
| `joint_overlap_m` | 0.5 | Thickness a piece may overlap a perpendicular wall at a vertex; exempt from the AABB overlap check |
| `walk` | `{kind: none}` · `{kind: flat, height_m}` · `{kind: ramp, axis, from_m, to_m}` · `{kind: blocked}` | Walk surface until colliders with roles exist (floors ≈ 0.05; stairs a ramp along their axis) |

Outside the block, on any piece that needs it (dressing included):

| Field | Meaning |
|---|---|
| `mount` | `{height_m, depth_m}`: wall-mounted pieces (banners, `torch_mounted`, `keyring_hanging`, shelves): mount height above the floor, depth from the wall face |
| `light` | `{pos: [x,y,z], radius_m, color: [r,g,b]}`: emitters of lit pieces (`torch_lit`, `torch_mounted`, `candle_lit`, `candle_thin_lit`, `candle_triple`, `scaffold_*_torch`) |

Catalogue entry summary (query without descriptors): `tile: {slot, covers, opening?}`.

## 3. Tags

| Namespace | Values (first pass) |
|---|---|
| `use:` | `structure` · `floor` · `wall` · `joint` · `stair` · `ceiling` · `dressing_wall` · `dressing_floor` · `dressing_table` · `clutter` · `loot` · `light` (the TERRA values `scatter`/`dressing`/`building`/`terrain` stay; a piece may carry one of each family) |
| `theme:` | `keep` (stone, wood, banners), `mine` (dirt floors, scaffold, gold rocks, pickaxes), `quarters` (beds, bar, kitchen, tables). A piece may have several; generic stone pieces carry all three |
| `class:` | `floor_stone` · `floor_wood` · `floor_dirt` · `floor_grate` · `wall_plain` · `wall_deco` · `wall_broken` · `door` · `gate` · `window` · `arch` · `pillar` · `stairs` · … |
| `family:` + `state:` | Sibling grouping: `family:wall_inset_shelves` with `state:plain` / `decorated` / `broken`; `family:table_long` with `state:plain` / `decorated` / `broken` / `tablecloth`. A variety picker swaps within a family |

## 4. How it is produced and checked

- **Source of truth:** `ASSET/curation/tiles.json`, rules by id pattern like `props.json`, plus per-asset overrides.
- **Derived from geometry, then checked against the declaration** (`asset validate`): `covers` by rasterising each
  piece's floor plan onto the half-edge grid (DUNGN §2.1's method, 0.25 m bins); `footprint` from the bounds; `walk`
  height from the top face of floors and the end heights of stairs. A declared value that disagrees with the geometry
  fails the build.
- The first pass covers the 283 pieces; DUNGN's M3 placement report feeds corrections back (via `mmo-main`).

## 5. Open for confirmation

1. `kind: prop` + `tile` block (proposed) vs a new `tile` kind.
2. `covers` relative to the anchor at rotation 0, with edge pieces lying along local X (DUNGN's measured convention).
3. The theme split above; DUNGN may want finer themes once its recipes exist.
4. Gaps DUNGN listed (door leaf, secret door, cave walls, crypt furniture, pit edge) are builder-script work for later
   (`mm.*` ids), not part of A3.

## 6. Decisions (DUNGN via mmo-main, 2026-11-06) and outcome

Confirmed on all three points (prop + `tile` block; covers relative to the anchor at rotation 0, edges along local X;
themes keep / mine / quarters), with seven additions, all in ASSET_FORMAT §5.4:
1. Rotation convention + test vector (wall_corner [-x,+z] → [+z,+x] → [+x,-z] → [-z,-x]), asserted by the Python, C#
   (`TileInfo.RotateCovers`) and TS (`rotateCovers`) tests.
2. `symmetry` is a duplicate-candidate hint only; every quarter turn is allowed for every grid piece.
3. Stairs: rise direction by connectors (`stair_bottom` level 0 / `stair_top` top level), measured from the mesh (they
   rise towards −z: the top is at the origin edge); `anchor.offset_m` [0,0,−2] (−4 for 8 m stairs); `side_overlap_m`
   0.5 for `stairs` / `stairs_long`, 1.5 for `stairs_wide`; `stairs_narrow` / `stairs_modular_*` are 4 m.
4. `ceiling_tile` `anchor.offset_m` [0, 4, 0].
5. Mount frame: `anchor` wall_face (torch_mounted, shelf_*, keyring_hanging) · edge_mid (banners, shelves) · vertex
   (scaffold corners); local +Z into the room; `depth_m` informative.
6. The C# reader exposes `CatalogueAsset.Tile` (summary) and `AssetDescriptor.Tile` / `Mount` / `Light`.
7. Shared covers measured and published for the fixed list; the Python test `TileTests.test_shared_covers_measured_on_the_published_pieces`
   asserts them on the real GLBs.

Result (catalogue 11): 108 grid pieces: cell 35, edge 32, multi 15, vertex 12, wall_mount 7, free 7; 175 dressing
pieces with tags only (mount / light where they apply). Source: `ASSET/curation/tiles.json`; geometry: `scripts/tiles.py`.
