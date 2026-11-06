# ASSET — prop curation for TERRA (tags, footprint, scatter hints)

**Date:** 2026-11-06 · **Status:** Frozen 2026-11-06 (ASSET_FORMAT revision 3, catalogue 7), with TERRA's changes below · **Owner:** `mmo-asset`
**Answers:** TERRA's needs (`doc/design/TERRA/README.md` §3.3, §8), items 2–4. Item 1 (C# reader) and 5 (tree LODs) are
separate deliverables.

## What the packs contain (measured)

- **Forest** (1 584 assets = 198 models × 8 colour variants): `tree` 26 models (5 shapes), `tree_bare` 6, `bush` 22,
  `grass` 20, `rock` 67, and a 63-piece **hill/cliff terrain kit** (blocks, sides, corners). No flower, mushroom,
  stump or log anywhere in Forest.
- Tree shapes: `tree_1` round broadleaf, `tree_2` boxy broadleaf, `tree_3` umbrella (acacia-like), `tree_4` stacked
  conifer, `tree_5` pine, `tree_bare` dead. Heights 2.9–10.8 m; 324–2 228 triangles (median 644).
- **Colour variants** of the same model: Color1 green · 2 deep green · 3 light green · 4 teal · 5 yellow · 6 orange ·
  7 red · 8 pink (screenshot `build/forest-variants.jpg` in the browser, `?scale=forest&with=…`).
- **Hex nature** (scaled ×8.9): tree *clusters* sized for a hex tile, hills, mountains, clouds, water plants. Clusters
  and landforms are not single-instance scatter.
- **Resource**: crates, bars, nuggets, logs, planks, sacks: dressing (towns, camps), not nature scatter.
- Elsewhere, few: `flower` 2 (mixed1), `mushroom` 8 (mm5, restaurant), `log` 8 (mm4, mm5, resource).

## Proposed shapes

### Tags (namespaces already reserved in ASSET_FORMAT §7)

| Tag | Values | Rule |
|---|---|---|
| `class:` | `tree`, `bush`, `rock`, `grass`, `flower`, `mushroom`, `log`, `tree_cluster`, `landform` | One per asset. `stump` has no asset in KayKit: not published until one exists |
| `biome:` | `temperate`, `boreal`, `arid`, `alpine`, `swamp` | **Zero or more** per asset (membership). Absent = not offered to biome queries |
| `use:` | `scatter`, `dressing`, `building`, `terrain` | One per asset. `terrain` = the Forest hill/cliff kit and Hex landforms (not used by D1's heightfield; kept out of scatter) |

Biome membership, first proposal (by shape × colour, to be confirmed by TERRA's screenshots):

| Model family | Color1–3 (greens) | Color4 (teal) | Color5–7 (yellow/orange/red) | Color8 (pink) |
|---|---|---|---|---|
| `tree_1`, `tree_2` broadleaf | temperate | swamp | temperate (autumn) | temperate |
| `tree_3` umbrella | arid | — | arid | — |
| `tree_4`, `tree_5` conifer | boreal, alpine, temperate | boreal | boreal (autumn larch) | — |
| `tree_bare` | arid, alpine, swamp | swamp | arid | — |
| `bush`, `grass` | temperate, boreal, swamp | swamp | arid | temperate |
| `rock` | every biome | every biome | arid | — |

### Catalogue entry (additive, so budgeting and placement need no descriptor fetch)

```json
"kk.forest.tree_1_a.color1": { "...": "existing fields",
  "scale": 1.0,
  "footprint_m": 1.62,
  "scatter": { "spacing_m": 3.2, "slope_max_deg": 30, "align_normal": false,
               "yaw_deg": [0, 360], "scale": [0.85, 1.2] } }
```

| Field | On | Meaning |
|---|---|---|
| `scale` | every asset | Curated world-scale factor already baked in the GLB (D15). Absent = 1. Informative: readers never rescale |
| `footprint_m` | every prop | Radius in metres, on the ground plane (XZ), about the asset origin, of the smallest circle holding every LOD0 vertex. Measured, not hand-set |
| `scatter` | `use:scatter` only | Placement hints. `spacing_m`: minimum distance between two instances of this class. `slope_max_deg`: steepest ground it may stand on. `align_normal`: tilt to the ground normal (rocks, grass) or stay vertical (trees). `yaw_deg`: random yaw range. `scale`: random uniform scale range applied by the placer on top of the world scale |

Scatter defaults per class (overridable per asset in `curation/props.json`):

| Class | spacing_m | slope_max_deg | align_normal | yaw_deg | scale |
|---|---|---|---|---|---|
| tree | max(2.5, 2 × trunk-free canopy radius ≈ footprint_m × 1.6) | 30 | no | 0–360 | 0.85–1.2 |
| bush | max(0.8, footprint_m × 2) | 35 | yes | 0–360 | 0.8–1.3 |
| rock | footprint_m × 2.2 | 45 | yes | 0–360 | 0.7–1.4 |
| grass, flower | 0.5 | 35 | yes | 0–360 | 0.8–1.2 |
| mushroom, log | 1.0 | 25 | yes | 0–360 | 0.8–1.2 |

### Source of truth

`ASSET/curation/props.json`: rules by id pattern (`kk.forest.tree_[12]_*` → class, biomes per variant, use) plus
per-asset overrides; the pipeline applies them at publish and `asset validate` checks every `use:scatter` prop has a
class, at least one biome and a scatter block. A change is a reviewed edit + an index run + revisions bumped for the
assets whose catalogue entry or descriptor changes.

## Decisions (mmo-terra via mmo-main, 2026-11-06), applied

1. **Biome = shape only**; colours are the consumer's choice through `variant:colorN`, driven by its climate fields.
   The colour columns of the table above are void. Applied: broadleaf (tree_1/2) temperate, swamp · umbrella (tree_3)
   arid · conifers (tree_4/5) boreal, alpine, temperate · bare arid, alpine, swamp · bush/grass temperate, boreal,
   swamp, arid · rock all five.
2. New namespace `shape:` on trees: `broadleaf_round`, `broadleaf_box`, `umbrella`, `conifer_stacked`, `pine`, `bare`;
   `class:tree` stays on every tree, bare ones included.
3. Hex `tree_cluster` → `use:dressing`, landforms → `use:terrain`, out of scatter.
4. `scatter.spacing_m` is a **floor** a placer may only raise, meaning non-overlap of what blocks (trunk, rock body),
   not of canopies. Published per class until colliders with roles exist; it then moves to the collider radius.
   `footprint_m` stays the full-vertex radius.
5. `scatter.scale` is relative to the published (world-scale) size; the placer computes ground contact.

Result (catalogue 7): `class` on 1 578 assets, `use:scatter` 1 052 (trees 208, bush 176, grass 132, rock 536),
`terrain` 506, `dressing` 149.

## Originally open (now decided above)

1. Biome membership table above (shape × colour).
2. `tree_cluster` / `landform` from Hex: excluded from scatter (`use:dressing` / `terrain`). TERRA may want Hex
   clusters as town dressing.
3. The scatter numbers are defaults sized against the 2.20 m figure; TERRA owns density and may override spacing.
