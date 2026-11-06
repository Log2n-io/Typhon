# ASSET — LODs for scatter props (trees first)

**Date:** 2026-11-06 · **Status:** Measured; proposal to `mmo-main` / `mmo-terra` · **Owner:** `mmo-asset`
**Reproduce:** `python scripts/measure_lods.py --gltfpack <gltfpack>` → `build/lod-measure.json`; visual check
`viewer/lod-trial.html` ([screenshot](img/lods-strict.jpg): rows tree_1 / tree_4 / rock_1_j; columns raw, E 0.02,
0.05, 0.1).

## Method

One colour variant per model (`variant:color1`; the 8 variants share geometry, they differ by UVs). gltfpack 1.3
(meshoptimizer) with meshopt compression + quantization (`-c`), simplified with `-si 0 -se E`: as far as the error
bound E allows. meshoptimizer's E is relative to the largest extent, so **error_m = E × max(size x, y, z)**. Switch
distance for ≤ 1 px of error on a 1080 p screen, 60° vertical FOV: **d = error_m × 935**.

Permissive mode (`-sp`, simplification across UV seams) was compared: on trees it saves < 5 % triangles; the strict
mode keeps every palette UV seam, so a vertex never slides into a neighbouring colour cell. **The pipeline uses strict
mode.** No colour or silhouette artefact at any level in the screenshot.

## Results (medians per class, one colour per model)

| Class (models) | LOD0 tris | LOD0 bytes raw → packed | E 0.01 | E 0.02 | E 0.05 | E 0.1 | E 0.2 |
|---|---:|---:|---|---|---|---|---|
| tree (26) | 635 | 23.1 KB → 8.8 KB | 472 tris, 0.06 m, 54 m | **346, 0.11 m, 107 m** | **192, 0.29 m, 268 m** | 104, 0.57 m, 535 m | 50, 1.14 m, 1 070 m |
| rock (67) | 168 | 8.1 → 4.8 KB | 168, 19 m | 168, 39 m | 130, 96 m | 72, 193 m | 40, 385 m |
| bush (22) | 182 | 6.0 → 4.0 KB | 181, 15 m | 153, 29 m | 92, 74 m | 51, 147 m | 27, 294 m |
| grass (16) | 132 | 7.5 → 4.5 KB | (no LOD: drawn within ~60 m) | | | | |

(Cells: triangles, error_m, switch distance.)

**Grass: 132 triangles per instance** (median; 44 for the smallest tuft). At grass densities that is the number to
watch, not LODs: 100 k grass instances inside 60 m = 13 M triangles. TERRA should prefer the low-count tufts for dense
fields, or ASSET builds a 1–2-quad grass card set later.

## Budget for 50 000 visible trees

Trees spread evenly to a view distance R = 1 000 m: the share inside radius d is (d/R)². Average triangles per tree:

| Strategy | Average tris / tree | 50 k trees |
|---|---:|---:|
| LOD0 only | 635 | 31.8 M |
| Mesh LODs E 0.01 / 0.02 / 0.05 / 0.1 (switch 54 / 107 / 268 / 535 m) | ~142 | 7.1 M |
| **Mesh LODs to 268 m (E 0.02, 0.05) + impostor beyond** | **~29** | **1.4 M** |

**Published levels, triangles / vertices** (median per class, catalogue 15, format 9; D23: vertices are reported
because vertex throughput binds first on weaker GPUs):

| Class (curated) | lod0 | lod1 | lod2 | impostor |
|---|---|---|---|---|
| tree (208) | 635 / 570 | 352 / 310 | 192 / 208 | 2 / 4 |
| rock (536) | 168 / 178 | 134 / 130 | 76 / 107 | |
| bush (176) | 182 / 114 | 92 / 66 | | |
| building (115) | 2 418 / 3 543 | 1 762 / 2 861 | 1 301 / 2 098 | |

Hard-edged meshes (Hex buildings, rocks) keep more vertices than triangles: flat shading and palette UV seams split
vertices, and strict simplification (no `-sp`) keeps the seams, so their vertex count drops slower (buildings −41 % vs
triangles −46 % at lod2).

Most trees are far (93 % of them beyond 268 m), so the far representation decides the budget. Mesh LODs alone stop at
~100 triangles before silhouettes break.

## Proposal

- **Trees:** LOD0, LOD1 (E 0.02, ~55 %), LOD2 (E 0.05, ~30 %) as meshes, each published with its `error_m`; beyond
  LOD2's distance an **impostor**: per model a small atlas of views (8 yaw directions + top, rendered headless) drawn
  on a camera-facing quad (2 triangles), picked by view angle. Impostors are a new published kind of file (atlas
  texture + parameters in the descriptor): a format revision of their own, after the mesh LODs.
- **Rocks:** LOD1 at E 0.05 (~60 %), LOD2 at E 0.1 (~40 %). Rocks are fewer and bulky; no impostor.
- **Bushes:** LOD1 at E 0.05 (~50 %), then culled by distance (TERRA's density sweep).
- **Grass:** no LOD; distance-culled at ~60 m.
- Switch rule for readers (ASSET_FORMAT §5.1 already): use LODn while `error_m × pixels_per_metre / distance` < ~1 px;
  the 1 px threshold is RENDR's knob (2 px halves the distances).
- LODs live in the same GLB as sibling nodes hidden with `KHR_node_visibility` (SWG convention), so a reader that
  ignores LODs shows LOD0.
- Built only for curated assets, incrementally (README §Curation): the first batch is the 208 trees (all 8 colours of
  the 26 models plus bare trees); rocks and bushes next.

## Outcome (format revision 4, catalogue 9)

- **Published:** the 920 `use:scatter` trees (208), rocks (536) and bushes (176), `processed: true`. LOD levels from
  `curation/props.json` `lod_defaults` (tree E 0.02 / 0.05, rock 0.05 / 0.1, bush 0.05), strict mode, one material
  for all levels. Built by `asset index` with gltfpack, **cached by input digest** in `build/cache/` (a re-index with
  no change rebuilds nothing: 6 s for the whole catalogue).
- **Bytes per GLB with all levels** (medians): tree 23.1 → 17.5 KB, bush 6.0 → 5.7 KB, rock 8.1 → 9.9 KB (meshopt
  compression does not pay for two extra levels on a 168-triangle rock; still under 10 KB).
- **`KHR_node_visibility`: supported by Babylon 9.26.2**, checked in the loader source
  (`@babylonjs/loaders/glTF/2.0/Extensions/KHR_node_visibility.pure.js`: `onReady` sets `isVisible = false` on the
  node and its primitive meshes when `visible: false`; registered by `registerBuiltInGLTFExtensions`, which
  `registerBuiltInLoaders` calls). Listed in `extensionsUsed` only, never required. The reader helper owns switching
  anyway: `applyLods(root, descriptor)` pairs each level's mesh with LOD0's through Babylon's `addLODLevel`.
- **Verified in the browser** (asset browser, `kk.forest.tree_1_a.color1`): one level drawn at a time, 530 → 352 → 199
  triangles as the camera passes the switch distances (122 m and 307 m at the browser's FOV and height); the meshopt
  decoder fetched from `asset serve` (`/_decoders/babylon-9.26.2/meshopt_decoder.js`), nothing from a CDN.
- **Next:** impostors for trees beyond LOD2 (a new file kind and format revision), then KTX2 for curated textures.
