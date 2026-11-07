# TERRA — prototype report

**Owner:** `mmo-terra`. Evidence for [README §7](README.md#7-milestones), filled in milestone by milestone.

---

## M5: measure + verdict (2026-11-07)

**Bakes** (Release, 7950X, seed 1, 4 m posts, 64-cell chunks):

| World | Plan | Bake | Chunks | Bytes |
|---|---|---|---|---|
| 16 km | 0.7 s | 5.4 s | 4 096 | 402 MiB |
| 64 km (headless, D3) | 4.7 s | 83.5 s (90 s wall) | 65 536 | 6.41 GiB |

Bytes scale with area (16× ⇒ 16.3×); bake time 15.5× (parallel, CPU-bound). 64 km outputs deleted after the run.

**Seams / determinism:** 16 km seam test 0 mismatches, determinism pass. No 64 km seam pass (~15 min CPU); the chunk code is
size-independent, so it carries over.

**Perf checkpoint** (window #12, 1920×1080, `perf-trace`, every step at 59.9 fps, vd 1.5 km unless stated):

| View | CPU p50 / p95 ms | Draws | Triangles | Instances | Chunk latency |
|---|---|---|---|---|---|
| vista 300 m | 0.8 / 6.2 | 22 | 430 k | 12.5 k | 39 ms |
| town 110 m | 0.7 / 5.9 | 18 | 170 k | 22.5 k | 59 ms |
| town 150 m | — | 19 | 185 k | 22.8 k | — |
| street | — | 20 | 115 k | 20.4 k | — |
| forest ground | 0.7 / 6.5 | 21 | 115 k | 13.1 k | 51 ms |

- **View distance** 1.5 / 3 / 6 km at the vista: 60 fps; CPU 0.8 / 0.9 / 1.4 ms; chunks 132 / 484 / 1 836; latency 31 / 78 / 51 ms.
- **Density:** multiplier 1 / 2 / 4 identical: the client multiplier saturates at 1 (rank < density × 256, ranks ≤ 255). So
  the measured point is full baked density at 60 fps with ~10× CPU headroom, not a ceiling.
- **Memory:** GPU MiB reads 19.1 everywhere (terrain atlases only; instance buffers not counted).
- **GPU time:** ~0.3 ms readings unvalidated (timer parked).

**Screenshots:** town, forest, road, coast, mountains, lair, vista (m5-screenshot-set).

**Post-review fixes (mmo-main, 2026-11-07):** POI debug pillars are off by default (key M or URL `markers=1` shows them). The river-mouth tint fix (river water taking the sea's tint within 4 m of sea level) was reverted: it painted a light, staircase-edged sheet over low lakes and lagoons. The real fix is below (river mouths and the sea).

**River mouths and the sea (2026-11-07, closes the two water items left after M5):**
- Cause: the river's profile comes from the coarse grid, and where the fine terrain dips under it — the fine coastline running
  inland of the coarse one — the river hung metres above its own bed (8 m at the seed 1 mouth (−4032, 2624)), drawn in coarse
  blocks out over the sea: the dark, blocky patch of the M5 coast shot.
- Bake (generator 0.7.6-m5): the river surface never stands more than one channel depth above the uncarved ground or the sea
  (`RiverIndex.Carve`), and over ground under sea level it is the sea's (`ChunkBaker`; lakes keep their level).
- Renderer: a block with a sea corner (water at sea level, or dry ground under it) is not drawn — the sea plane itself shows,
  one tint and lighting; a dry corner never lifts the sheet more than 0.5 m above its own ground; water writes depth and draws
  before the sea, so the sea plane never shows through standing water (the faint under-sea outline in lake 26 is gone).
  Shader and reference mesh share the rules; three new web tests.

**Lake over an under-sea bed (Loïc, 2026-11-07):** seed 1 lake 26 (level 21 m, bed down to −40 m) showed the sea plane through its middle in a light sheet with staircase edges. Two causes: the water vertex dropped every block whose ground was all under sea level (meant for river mouths on the sea), and the camera-centred transparent sea plane sorted after the lake water and blended over it. Fixes: such a block is dropped only when its water is within 3 m of sea level (shader and reference mesh, plus a test), and the sea draws first (`alphaIndex` 0).

**Roads on worlds > 32 km (Loïc, 2026-11-07):** the road field's texel grows to 8 m there (the texture side stays ≤ 8192), and its scalar edge distance is V-shaped across the road: bilinear filtering cannot rebuild the tip, so a 5 m road broke into one blob per texel. The field now stores, per texel, the offset to the nearest centreline point plus that line's half width (RGBA8, A = footprints); the offset to a straight segment is affine in position, so bilinear filtering rebuilds it exactly at any texel size. Checked on seed 10 at 65 km (continuous road) and seed 1 at 16 km (junctions, lanes, bridge deck unchanged); a test covers 8 m texels, straight and diagonal. Cost: the field doubles, 32 → 64 MB at 16 km.

### Verdict

- **World size:** 16 × 16 km for the game: 5 s bake, 0.4 GiB. 64 km is proven by the format (90 s, 6.4 GiB) but needs road /
  footprint field streaming first (the RGBA8 field is world-sized).
- **Density:** ship the full baked density; draws stay flat (18–22) at 12–23 k instances. A true ceiling needs a bake-side
  density raise, not the client multiplier.
- **View distance:** 1.5 km default, up to 6 km on desktop at 60 fps; 800 m on mobile.

---

## M4 close: items 6, 5, 7, 8, 4c and the item-9 review (2026-11-07)

- **Item 6, roads as a terrain layer (D25):** world RG8 distance field (R roads, G footprints), packed-earth roads per
  fragment, RoadRibbons retired (m4-roads-layer-before-after).
- **Item 5, water:** meandering river courses (longest straight grid-axis run 55 m, was ~300 m), per-post depth shading, foam
  band, Fresnel sky reflection, Water detail slider; seams fixed (m4-water-before-after).
- **Item 7, foundations:** a wall-base rim from the footprint field + tighter contact AO (m4-foundations-before-after).
- **Item 8, shimmer:** closed with no change; TAA impossible without velocity, the canopy cross-fade measured no gain (1.68 →
  1.62 % far-band flips) and was reverted.
- **4c:** day sky and glow, dusk band, stars and moon (dome only), moon key light, narrower fog band, brown litter, lanterns
  glowing at night with a 4-light pool on the nearest (m4-4c-sky-night-lanterns).
- **Item 9, review (3 reviewers):** every finding fixed in the same pass (README §7.1 row 9). The water seam on chunk edges and
  the diverged water oracle were the substantive ones.
- Draws 17–20 at every view (127–143 before item 1). TS 56/56, C# 85/85.

## M4 step 10, item 2: every impostor in one draw (2026-11-07)

`render/impostor-pool.ts` replaces the per-family impostors (one draw per colour family, 56–57 per view after item 1).

- **One layout:** catalogue 72 guarantees one impostor layout (`impostor_layout`, ASSET revision 57): grid 8×3, 8 yaws,
  elevations 0/40 + top, 512×192 atlases; only centre and radius differ. The pool's shader is ASSET's with those as
  constants (TERRA checks the catalogue's layout and throws on a mismatch).
- **Arrays filled on demand** (ASSET reader `createImpostorAtlases`, asked of mmo-asset): seed 1 uses 742 albedo and 112
  normal atlases (~112 MB at once, over WebGL2's guaranteed 256 layers). TERRA opens blocks of 256 albedo / 128 normal
  layers as variants are seen: one draw per block, 48 MB per block; 1 block in a view, 2 after touring two areas.
- **Per instance** the matrix and the albedo layer (17 floats, as the family path). **Per asset**, indexed by its albedo
  layer (one per colour variant), a small table texture: centre, radius, normal layer, impostor error. The fade band is
  [error × perErr, ×1.15], as before.
- **Draws (seed 1, settled):** vista 72 → 17, low hilltop 75 → 20, over town 2 at 110 / 150 m 18 / 19, street 20, over forest
  20. With item 1: 127–143 → 17–20. Item 1's AC (town ≤ 40, forest ≤ 70) holds.
- **Colour fix (visible):** the albedo arrays are sRGB internal formats (the GPU decodes on sampling), and ASSET's shader,
  written for a plain still-encoded Texture, decoded again. Every family impostor has been drawn too dark since TERRA's
  array variant: forced to impostors (200 px threshold), the forest view averaged 79 / 110 / 58 against 86 / 128 / 73 for the
  meshes; now 86 / 129 / 73 (`m4-impostor-colour-before-after.png`). The dark blue-grey far forests and the brightness pop
  at the switch go with it. The single-asset impostors (plain textures before) are unchanged.
- **Alpha-to-coverage for all** (mmo-main's pick; ASSET's revision-40 rebuild cut shimmer 10/9/27 % at 100/300/800 m). The
  family path had alpha test only. Pixel diff vs the family path: 8.2 % (vista) / 1.2 % (low view) of pixels > 8/255, all
  on distant trees: the colour fix plus coverage edges. Cost on the merged path: GPU number at the window.
- **CPU:** props rebuild while moving p50 1.9 / max 7.6 ms (family path 2.1 / 6.0) for ~12–21 k impostor instances.
- **Found while measuring:** the first build accumulated instances across rebuilds (the pool's `begin` was not called:
  762 k instances, a 0 m fade band); fixed before any number above.
- Tests: TS 52/52 (pool shader derived from ASSET's text: per-asset table, arrays, a single sRGB decode, fog; layout check).
  `impostor-array.ts` (the per-family path) is deleted.

## M4 step 10, item 1: kit meshes and grass on RENDR (2026-11-07)

Kit meshes (props, every LOD level) and the grass layer now draw through RENDR's static multi-draw core
(`@mmorpg/rendr` 0.1.2, `render/kit-draw.ts`). Impostors and placeholders keep their own path.

- **One draw per atlas, not per material.** ASSET gives every asset its own KHR_texture_transform into a shared atlas: the
  87 kit materials of the default view resolve to 5 atlases, identical but for that transform (roughness, metallic, colour,
  culling, alpha, plugins checked). MultiDraw groups by material, so KitDraw bakes each template's texture matrix into its
  UVs (`uv' = M·(u, v, 1, 0)`, pinned against Babylon's matrix by test), gives the template one shared material per atlas at
  identity transform, and groups by atlas. Variant offsets still apply after the transform (ASSET's rule). Agreed with
  mmo-avatr as TERRA-side; RENDR's README now notes it.
- **Tints above 1:** props reach 1.144, grass accents 1.10. RENDR 0.1.2 added `tintMax` on mmo-avatr's side; TERRA uses 2.
- **Lazy templates:** a group's MultiDraw is rebuilt when an asset of its atlas arrives. A base draws as its placeholder
  until its templates are merged, and the layer rebuilds once more after a merge. Forest group (183 templates, 46k vertices):
  1.5 ms median per rebuild with RENDR 0.1.2's typed-array merge (11 ms with 0.1.1's, an ask to mmo-avatr).
- **Parity:** paused frames against the thin-instance path, 0.000 % of pixels differ by more than 8/255 at both the vista
  and the low hilltop view, with grass drawn (`m4-rendr-parity-ground.png`). `lastDropped` 0, no placeholders once settled.
- **Draws (seed 1, settled, old thin-instance path → now):**

  | View | Old | Now | Kit batches | Grass | Impostors |
  |---|---|---|---|---|---|
  | vista 300 m | 127 | 72 | 60 → 5 | 0 | 56 |
  | low hilltop (origin) | 133 | 75 | 62 → 5 | 3 → 2 | 56 |
  | over town 2, 110 m / 150 m | 131 / 140 | 74 / 75 | 62 / 71 → 5 / 6 | 0 | 57 |
  | street level near town 2 | 130 | 76 | 58 → 5 | 2 → 1 | 57 |

  Kit draws now follow atlases (5–6), not models. Impostor families (56–57) were ~75 % of what was left: item 2 merges
  them, and the item-1 AC (town ≤ 40) holds with it.
- **CPU:** kit flush 0.1–0.4 ms while moving (packing + one instance-texture upload per atlas); props rebuild ≤ 6.2 ms
  while moving (the instance loop, unchanged). One 20 ms rebuild at cold start (first merges).
- **No fallback** without `WEBGL_multi_draw` (logged as an error; every current target has it).
- Tests: TS 50/50 (UV bake vs Babylon's texture matrix incl. rotation; tint round trip at TINT_MAX).

## M4 step 10, item 4b: near-camera grass and accents (2026-11-07)

- A client layer (render/grass-layer.ts), not baked: one candidate per 0.7 m world grid cell (position, rank, yaw, scale and
  accent all hashed from the cell, so nothing moves with the camera), built per 8 m tile from the chunk's LOD-0 data
  (walk-sampler height, bilinear ground colour, cell surface and wet flag) and cached until the chunk is re-uploaded.
- Thinning: by surface first (grassland 1, swamp 0.7, steppe 0.6, temperate forest 0.55, savanna 0.45, boreal 0.4, alpine
  0.35, tundra 0.25, farmland 0.2; none on dirt, sand, snow, beds, town ground, wet cells and within half a road width),
  then by 3D distance (full to 15 m, a third at 50 m). Instances within 24 ranks of the threshold, and over the last 20 % of
  the radius, shrink instead of popping.
- Models: neutral `grass_2_b` (42 tris) under 15 m, `grass_2_a` (14 tris) beyond, `grass_1_b` as a 6 % accent; tint = the
  ground colour in linear space × 1.4, slightly greener. Thin instances (3 draws) until RENDR's static path (item 1).
- Pass 2 (mmo-main critique): density × a clump noise (two octaves, ~7 m and 2.5 m; strength 1 on farmland leaves about half
  the ground bare between tufts, milder elsewhere); blade height per surface (0.3–0.75 m; the models are 0.89 m at scale 1,
  the first pass reached 1.15 m), varied 0.6–1.2× per instance; grid 0.6 m and denser forest floors to keep coverage.
- Accents (catalogues 58 / 60 / 61), a 2.4 m grid decided by the chunk's trees (crown ≈ 0.35 × tree height): leaf litter
  only under autumn-coloured trees (`season:autumn`, or hue autumn_yellow / autumn_orange / red), ferns under any canopy on
  forest ground in the emerald / blue-green columns (UV-offset variants of one mesh), ground-cover rosettes in the open on
  green surfaces only (they were foreign green blobs on farmland).
- Motion: an opt-in pop metric records how large instances are when they first appear. After widening the shrink-in (40
  ranks) and the edge fade (last 30 %), 0 instances appear above 30 % of their size walking at 7 m/s or flying at 30 m/s
  (max 29 %; it was 51 % before). Frame strip of a 10 m walk shows no pops.
- Cost: 0.079 ms/frame walking at 7 m/s (rebuild p50 0.6, max 1.6 ms; road segments bucketed on a 64 m grid, new tiles capped
  at 6 per rebuild), 0.026 ms idle; 2 600–3 200 instances, 5 draws (grass near/far, cover, fern, litter). `?grass=0` A/B
  switch. GPU number at the next perf window.

| Forest floor, before | after |
|---|---|
| ![](img/m4-grass-forest-before.png) | ![](img/m4-grass-forest-after.png) |

Farmland by a town: ![](img/m4-grass-farmland-after.png)

---

## M4 step 10, lighting item 4: sky, fog, day-night (2026-11-07)

- **One sky function.** `terraSky(dir)` (render/sky.ts): zenith → horizon gradient with zero slope at the horizon (a
  `sqrt` there left a Mach band where the dome clamps below the horizon), a sunset glow hugging the horizon and a tight
  halo. The dome draws it on the far plane (`z = w`, so draw order does not matter); below the horizon it shows the
  horizon's own colour, as fully fogged terrain does.
- **Fog = the sky behind the surface.** Babylon's fog is one flat colour, so its `fogFragment` include is replaced: a
  material carrying the `TerraSkyFog` plugin (registered for every Standard and PBR material) mixes towards
  `terraSky(view direction)`. Aerial perspective (1/4000 per m at sea level, falling by e every 400 m of height) plus
  the 0.6–1.0 view-distance band, so nothing is left unfogged at the far plane. PBR mixes in gamma space like
  StandardMaterial. The impostors (ASSET's shader, derived at runtime) get the same call: they had no fog before and
  showed as dark specks against the sky at the far edge.
- **Day ramp.** 7 keys by sun elevation (−18° … 60°): sky colours, sun colour/intensity, a moon light below the
  horizon, hemisphere colour/intensity/ground, the terrain's `SHADE_COLOR`, and the emissive water. The 30° and 60° keys
  keep the pre-item-4 look (m4-sky-*-day against m4-ao-after-*). The sun rises at 6:00 in the east and sets at 18:00 in
  the west, 62° at noon in the south; default 11:00. Time slider in the panel, `tod` in the URL.
- **Dusk fix.** The terrain's horizon-shadow term now takes at most the sun's share of the light
  (`SUN_SHARE × sun intensity / 0.95`): at 18:00 it had darkened all terrain to mud while props stayed bright.
- **Cost.** +1 draw. GPU indicative only (no perf window; the timer gave 14–15 ms outliers in both arms): vista 1.88 ms
  on vs 1.74–1.77 ms with `?skyfog=0`, i.e. ~+0.1 ms against the +0.2 ms budget. Formal number at the next window.
- **Left for later.** Water still has no sky reflection (item 5); stars at night not done.
- **Bug fixed after acceptance (mmo-main, m4-grass-farmland-after): trees floating in the sky over a fogged crest.** Two
  causes. (1) Assets without a family impostor array (16 families: the lean / snag forms, the halloween pines) drew with the
  reader's own `createImpostor`, which has no fog: TERRA now builds them from the same derived shader as the arrays
  (`createFoggedImpostor`, impostor-array.ts), so every impostor calls `terraFogMix` like the terrain. (2) The impostor
  shaders write their coverage into alpha (for alpha-to-coverage) and the canvas had an alpha channel: the page composited
  those edges over its background, so even fully fogged trees showed as light specks (+5 levels; `readPixels` saw none, the
  screenshot 284 in the crest crop). The engine now makes an opaque canvas (`alpha: false`): 0 specks. The crest smear is
  a different thing (the 0.6–1.0 view-distance fog band across a large slope) and stays in 4c.
  ![](img/m4-fog-props-before-after.png)

| Day (11:00) | Dusk | Night (22:00) |
|---|---|---|
| ![](img/m4-sky-vista-day.png) | ![](img/m4-sky-vista-dusk.png) | ![](img/m4-sky-vista-night.png) |
| ![](img/m4-sky-town-day.png) | ![](img/m4-sky-town-dusk.png) | |

---

## Catalogue 51: vegetation variety (2026-11-07)

- From ASSET revision 42, picked by TERRA: `snag` (dead tree, `season:dead`), `fallen` (snag laid down, `class:log`) and `lean` (12°, rotated by the instance yaw), each for tree_1..7_a. `young` was declined (TERRA's instance scale already does ×0.6). `turning` and `blossom` were declined too: their patches read as camouflage on large faces, so whole-tree hue variants are used instead.
- The pick weights are TERRA's: snag 0.06, lean 0.12, fallen 0.5, against 1 for a plain model. A stand of the 7 shapes is then ~5 % dead and ~10 % leaning; with equal weights it would be a third each. Mapping version 9 (`catalogue-51-map9`). `VarietyWeightTests`.
- Cost: forest-ground draws 221 → 253, one batch per new model until RENDR integration (moved to right after item 4b).

## M4 step 10, lighting item 3: terrain AO + horizon, chunk schema 3 (2026-11-07)

| Before | After |
|---|---|
| ![](img/m4-ao-before-town.png) | ![](img/m4-ao-after-town.png) |
| ![](img/m4-ao-before-vista.png) | ![](img/m4-ao-after-vista.png) |
| ![](img/m4-ao-before-street.png) | ![](img/m4-ao-after-street.png) |

- **Bake (C#, `TerrainLight`).**
  - Per post: 8 horizon bytes (the sine of the max elevation angle per 45° direction, ring of 4 fine posts plus a far
    lattice anchored to world multiples of 8 m, out to 96 m).
  - One AO byte: 1 − 0.85 × mean(horizon sines), times the contact darkening.
  - Contacts come in two channels.
    - Natural (trees, rocks, bushes, logs): discs that multiply, floored at 0.62. This keeps the forest-floor depth of
      the vista.
    - Built (dressing): a post takes the strongest contact, never a product, floored at 0.78. Buildings use their
      model's real XZ bounds (union over variants, × scale) as a rectangle oriented by the yaw, full inside and fading
      over 5 m outside. Small clutter uses discs at 0.12; fences, posts, lanterns and signposts have no contact.
    - First pass (single channel, building 0.45, product floored at 0.62): mmo-main read the town contacts as soot.
      Overlaps stacked into irregular blobs darker than the buildings' own shade. The channels and the shade tint
      below are the fix.
  - Contact margin: from the prop table (largest dressing box reach × MaxScale + falloff, largest disc). A real-catalogue
    stables model reached 17.6 m, past a fixed 17 m guess; gathering asserts every reach fits, since a miss would break
    the seams silently.
  - Schema 3 adds +9 B/post after the ground section.
- **Seams.** `AssertLightSeams`: 0 mismatches (1 km world and 16 km). Border posts read global data only.
- **Shader.**
  - AO is a per-vertex varying. Each triangle has its own vertices, so the value interpolates between posts and stays
    continuous across facets: contact shadows are round, not 4 m stains.
  - Sun visibility is per facet (the horizon angle in the sun's octant, blended with the next octant), so terrain
    self-shadowing keeps the faceted look. `terraSunShare` = 0.6.
  - The lit colour is multiplied by mix(`SHADE_COLOR`, 1, light): shade tends to a cool sky ambient (0.30, 0.37, 0.50),
    not black, so it reads as shade, not dirt. Item 4 will drive the colour from the sky.
  - Light atlas: RGBA8, 2 texels per post; `upload()` picks RGBA or RED from the texture format.
  - Not covered: the thin dark line where walls meet the ground. Posts are 4 m apart, so the bake cannot draw it. It
    goes into the prop shader with item 7 (foundations).
- **Cost, perf window #7 (2026-11-07):** not measurable. A/B in the same build (`?ao=0` compiles the AO and horizon path out of the shader), window #6 views, 180 frames per view.

  | View | GPU p50, AO on | GPU p50, AO off | CPU p50 / p95, AO on |
  |---|---|---|---|
  | town 110 m | 4.72 ms | 4.75 ms | 2.1 / 6.6 ms |
  | vista 300 m | 4.62 ms | 4.74 ms | 1.5 / 7.0 ms |
  | forest ground | 5.22 ms | 5.31 ms | 2.4 / 8.6 ms |

  Town 150 m and street CPU: 2.0 / 7.0 and 1.9 / 7.9 ms. Draws are up since window #6 (town 110 m 156 vs 121, forest 221 vs 181): that is catalogue 49 plus the size classes, not AO. The ≤ 150 town budget is now exceeded; RENDR integration (item 1) is the lever.
- **The street-view "line" (mmo-main):** a straight vertical edge at x ≈ 640 in m4-ao-after-street, light left, dark right. It was already in the before shot.
  - Not a seam or render defect. It is world-fixed; measured by strip averages while moving the camera, and the step follows the world, not the screen.
  - Town 1's creek runs grid-straight along z for ~300 m (z 2108–2400). Two roads (1→7, 1→3) share a corridor beside it at x = 2696.
  - Everything parallel to the creek is therefore a ruler line on the 4 m grid: the dirt band edge (`town_ground` → `farmland` at x = 2700, a 10-step jump in ground brightness) and the bank top (heights 23.6 → 23.4, AO 250 → 231). Facet colour averaging makes each edge a hard step, and the camera sat exactly on x = 2700.
  - Done now: town dirt edges wobble ±3 m on a 12 m noise, so they are worn rather than ruled across towns. That alone cannot break this edge: an edge cell's centre sits 2 m from its border and the noise rarely reaches it.
  - The real fix is the river course. It moves to item 5: meandering courses, not grid-aligned ones.
  - Side finding: roads sharing a corridor draw two overlapping ribbons; worth merging in the road network.
  - Side check while bisecting: terrain lighting does use the facet normals (a sideways normal changes the frame). Forcing them up changes nothing in these views only because the land is within 1–2° of level at 4 m facets.
- **GPU parity caught a packing bug.** The shader read the packed ground float as `int(v + 0.5)`, but above 2^23 float32 has no `.5`, so it rounded to even: one blue step (255/31) wherever AO ≥ 128, and a carry into AO when the colour was 0xFFFF. It now truncates (the value is an exact integer). Test: every AO byte × extreme colours exact, plus a source guard. Parity green: 3 chunks × 4 LODs × 2 atlas modes, real AO and AO = 255.
- `GeneratorVersion` 0.7.3-m4 (0.7.2 contacts, 0.7.3 dirt edge wobble). C# 87/87 (Slow included; `TerrainLightTests`: box orientation against the renderer's rotation, built contacts do not stack, mutation-checked), TS 38/38.

## M4 step 9: catalogue 41–46, town kit, size classes (2026-11-07)

- **Catalogue 46:** ASSET fixed the Hex prop scale (barrel 1.0 m, cart 2.4 m, merchant cart 3.3 m with its canopy). The ×0.5
  interim and its whole `ScaleFix` mechanism are gone (README removal item ✅). The per-role height filter stays as a
  permanent guard; street clutter is now 0.2–3.4 m, so carts and merchant carts are back and the 3.6 m freestanding ladder
  stays out.
- **D19:** dressing now requires `style:fantasy` (every curated id carries one style since catalogue 42); the pack deny
  list is gone.
- **Pebbles (catalogue 41):** a new scatter class (value 10; the dressing classes moved to 11/12), rank last, clustered near
  the rocks; rock fields and shores mostly.
- **Shore:** beaches map to catalogue biome `shore`: sand-hued beach rocks (`RockPalettes["shore"]`), pebbles and driftwood
  only, in clusters (×3 density). Not yet checked on screen.
- **Flowers:** flax colours are separate models, so the model now follows a ~14 m noise: colour patches instead of
  confetti. White flax is the fifth colour.
- **Town kit (catalogue 42/43):**
  - Signposts where main streets enter the built area.
  - Fenced gardens behind 45 % of the outer half's homes and stables: panels on three sides, posts at the corners, a
    gate. Fence pieces may touch each other, never other items.
- **Size classes (mmo-main item 6):**
  - Hamlet 30 % (builds on 55 % of the pad, no gate towers), village 45 % (80 %), town 25 % (all of it, tighter lanes,
    fewer empty yards).
  - The class comes from a POI-only hash. The first version drew it from the layout stream, so the real catalogue's kit
    size changed which towns were hamlets.
  - Seed 1: 3 hamlets (13–19 buildings), 4 villages (26–57), 1 town (35, placeholder sizes).
- **Checks:** C# 84/84, TS 36/36. New tests: `Towns_ComeInSizeClasses_WithSignpostsAndGardens` and
  `DressingRoles_DropImplausibleSizes`; class tables pinned at 13 classes (golden JSON). Town-class view: 122 draws.
- **Images:** `img/m4-town3-town-class.png` (the town class), `img/m4-town3-150m.png` (a hamlet).

## M4 step 8: towns pass 2, bridges, draw budget (2026-11-07)

**Ask (mmo-main on the step 7 shots):** "a field of houses scattered on a parking lot, not a town". Wanted: a street graph,
fronts on streets, dirt only where it is walked, a density gradient, landmarks, variety, bridges, a bank setback, a
toggle for the debug pillar, and the ≤ 150 draw budget.

**Layout (`Bake/Dressing.cs`):**

- **Street graph first.** The roads into a town are its main streets (clipped to the pad; roads already run to the
  centre). Side lanes (3.2 m) branch off them every ~22–32 m, either side (85 %), 35–70 m long with a slight bend. A lane
  stops at water, the pad edge, another street, or a placed building. Lanes are drawn by the road ribbon layer at their
  own width (`world.json lanes`).
- **Lots along streets.** Both sides of every street, door (+Z) facing it at a shared 1.5 m setback, 1.5–4 m alleys. Empty
  yards rise from 3 % to 38 % towards the edge. The mix moves outward: trades on the core's main streets, homes everywhere,
  stables, mills and barracks at the edge. Landmarks (townhall, market, church, tavern) ring the plaza around the well.
  Scale ±5 % per lot; one team colour per town; 8 street-clutter models per town; lanterns every 16 m along the main
  streets; benches and carts on the plaza. Not used: `building_grain`, which is a hex board-game tile on the ground.
- **Ground.** Dirt only within 1.5 m of streets and lanes, on the plaza (+3 m) and in yards (building footprint + 3 m);
  the rest of the pad keeps its biome ground (`Dressing.IsDirt`, a per-town mask computed once).
- **Bank setback.** No water within 4 m of a footprint.
- **Debug pillar.** Key M or `markers=0` (off in every screenshot below).

**Bridges.**

- **Placement.** RoadStage's bridge flags are no longer used for placement. They marked only coarse river cells on the
  A* path, and a diagonal step passes between two cells of a diagonal river line: seed 1 had 0 flags at visible crossings.
  Bridges now follow fine water instead: each wet run along a road (sampled every 2 m), plus 5 m of bank either side,
  gets ceil(length / 17.8 m) road-bridge pieces (catalogue 42, `mm.hex.building_bridge_{a,b}_road`), aligned with the
  road at its bed height.
- **RoadStage fixed at the source (mmo-main: in scope).** A diagonal step that cuts a river corner counts as a crossing,
  for the A* cost and for the flags (`CrossesRiver`). Segments over fine water (inside a channel, or the lake mask) are
  flagged too, because the channel is wider than its coarse centre cells. Wet road metres on a flagged stretch: 91/136
  before, 450/450 after. The count rises because flagged points keep the river channel instead of being filled by the bed.

**Draw budget.**

- **Measurement.** At the town view the 236 prop batches broke down as rocks 66 (28 mesh, 38 impostor), clutter 55,
  trees 57, bushes 24. KayKit has ~67 rock shapes, and every distinct visible model costs a batch.
- **Fixes.** At most 10 models per (class, biome) slot for rocks and bushes (`MaxModels`, an evenly spaced subset), and
  8 clutter models per town.
- **Result.** 98–116 draws at the town views (110 at 150 m, 111 at street level), page CPU p50 1.7–2.1 ms. Within the
  ≤ 150 budget. The draws-vs-models series is still to be run in one perf window.

**Checks (C# 81/81, TS 35/35):**

| Test | What it pins |
|---|---|
| `TownLots_FaceAStreet_OrThePlaza` | every town building except towers and the well has its door facing a street (346) or the plaza (12, the civic ring) |
| `TownPads_AreDirtOnStreetsAndPlaza_GrassBetween` | the plaza is dirt; dirt covers more than 8 % and less than 80 % of each pad (13–23 % measured) |
| `EveryRoadRiverCrossing_HasBridgesSpanningIt` | every metre of road over fine water is under a bridge piece (145 m, 13 pieces) |
| `DiagonalStep_AcrossADiagonalRiver_IsACrossing` | the diagonal-crossing case, on a synthetic grid |
| `EveryWetRoadPoint_LiesOnABridgeFlaggedSegment` | 450/450 wet road metres flagged (seed 1) |
| `Items_StayOnThePad…` (extended) | clear of lanes; no water within the 4 m bank setback |

**Images:** `img/m4-town2-150m.png`, `img/m4-town2-street.png`, `img/m4-town2-bridge.png`.

**Fixes after mmo-main's look notes (items 1–2):**

- **Clutter scale (an ASSET data bug, reported).** The Hex pack's non-building props carry the Hex building scale,
  roughly ×2–2.7 too large: barrel 1.88 m, hammer 1.9 m, shovel 3.6 m, cart 6.9 m, merchant cart 9.5 m. That cart was
  mmo-main's "giant table". TERRA's interim fix: ×0.5 on Hex non-building props (`HexPropScaleFix`, prop source mapping
  v4) and a plausible-height range per dressing role (street clutter 0.2–2.6 m against the 2.2 m mannequin), so the carts
  are dropped. Tests: `DressingRoles_DropImplausibleSizes_AndCarryTheScaleFix`, and
  `EveryDressingItem_HasAPlausibleRenderedHeight` (asset height × instance scale, every item of every POI).
- **Bridges.**
  - Wet runs closer than 6 m are merged.
  - Piece count is ceil((wet + 2 m) / 17.8 m), so a crossing that fits a span gets one piece.
  - The deck sits at the higher bank's bed height, so the ends seat on the banks.
  - The road ribbon stops under each deck (`world.json bridges`; TS test: no quad with an end under a deck).
- C# 83/83, TS 36/36; town views 109–112 draws.

**Draws vs models, perf window #6 (2026-11-07, 180 frames per view, p50):**

| View | Draws | Mesh / impostor batches | Distinct models | Instances | CPU p50 / p95 | GPU p50 |
|---|---|---|---|---|---|---|
| town 110 m | 121 | 64 / 47 | 63 | 17.9 k | 1.7 / 2.8 ms | 4.4 ms |
| town 150 m | 111 | 58 / 47 | 57 | 20.9 k | 1.4 / 2.2 ms | 4.6 ms |
| street | 114 | 57 / 47 | 51 | 14.7 k | 1.5 / 6.8 ms | 4.0 ms |
| vista 300 m | 91 | 35 / 47 | 35 | 30.1 k | 1.2 / 2.1 ms | 4.6 ms |
| forest ground | 181 | 124 / 47 | 82 | 20.4 k | 2.0 / 7.4 ms | 5.1 ms |
| town 110 m, distances ×0.5 / ×1.5 | 118 / 126 | 61 / 69 mesh | 60 / 68 | 7.0 k / 26.1 k | — | 4.0 / 4.8 ms |

Draws follow distinct models: about one mesh batch per model, plus 47 impostor families and about 10 terrain, water and
road draws. They do not follow instances: 3.7× the instances added 8 draws. The ≤ 150 town budget holds (111–121). The
forest view exceeds it (tree models carry several LODs and materials); the levers there are a tree `MaxModels` cap and
merging the impostor families.

**Open:** fences and walls (catalogue 42/43 town kit, next); road/street look (edge blend, packed-earth colour, lane
ends), building contact darkening and the distant-forest shimmer ride with lighting; town size classes (hamlet / village
/ town).

## M4 step 7: dressing (layer 8b), ancient trees and saplings (2026-11-07)

**Scatter additions (ASSET catalogue 39):**

- **Ancient trees** are their own class. ASSET tags them `class:tree` + `size:ancient`, so the tree query was already
  mixing them in at normal density; the tree query now excludes them. One candidate per 28 m cell, deep forest only
  (forest margin ≥ 0.05–0.2), density × grove². They have the top footprint priority.
- **Saplings:** regrowth on grove edges and mid-range detail in the open meadow, in small clumps (mmo-main note: the
  meadow read empty between trees).
- Fallen logs and the flax recolours arrive through the existing `class:log` / `class:flower` queries. The two "ground
  cover" patches are not used (ASSET: they read as reed clumps).
- **Class encoding:** new classes are APPENDED (8, 9), so existing worlds keep every candidate (hashes seed from the
  class value). Footprint priority is now an explicit `ScatterClasses.Rank`. The instance `flags` byte holds the class in
  bits 0–3, bits 4–7 reserved. Two client paths masked it with `& 7`; both are fixed, and a constructor guard now throws
  if a per-class table is shorter than the class list (that bug crashed the client once).
- Over 27 chunks: 15 069 trees, 68 ancient, 769 saplings.

**Dressing (README §3.1 row 8):** `Bake/Dressing.cs`. Each POI's layout is a pure function of (plan, POI), cached on the
plan. A chunk emits the items whose centre it owns.

| POI | Recipe |
|---|---|
| Town (r 140 m) | Well on the plaza; civic ring (townhall, market, tavern, church, smithy, stables, workshop); outer rings of homes and trades every 14 m, ±2.5 m and ±0.2 rad jitter, 8 % yards; doors face the plaza; gate towers where roads cross the edge; carts and crates on the plaza and before doors. One team colour per town |
| Fortress (r 70 m) | Castle at the centre, barracks / archery / smithy ring, 5–7 rim towers |
| Lair (r 40 m) | A den: a ring of 16–20 large rocks (×2–3, one colour per den) with an opening, a chest and coins, ore, rubble, dead trees outside. Outside forests, 40 % are bandit camps instead: tents round a campfire, logs and racks |
| Ruin (r 32 m) | A broken square of walls (35 % collapsed) with corner pillars, dirt floor patches and rubble |

- Items stand at the pad height, inside `radius − 6 m`, clear of road ribbons by half width + 1.5 m + footprint, and
  never overlap.
- **Found by the test:** rivers and lakes carve AFTER the pad is flattened (towns are sited near water), so a pad is not
  flat everywhere. A building stood 0.6 m above a riverbank. Every placement now checks that each post under its
  footprint is dry and at pad height. The test failed before the fix and passes after.
- **Style (D19):** ASSET's `style:fantasy` marks only 30 assets, nearly all weapons, and the kits carry no style tag.
  Dressing therefore applies D19 as "no other style": `style:modern|scifi|toy`, City Builder and Furniture are excluded.
- **Door side:** the Hex models' door is their +Z. The first pass (offset π) turned every door away from the plaza.
- Instances use classes 10 (building) and 11 (dressing) with rank 0, so the density multiplier never drops them. Draw
  distances: 3 km and 350 m.

**Checks:** `DressingTests`: every POI dressed (towns ≥ 25 buildings); items on the pad, clear of roads, no overlaps;
each item emitted by exactly one chunk at pad height on flat posts; the layout is a pure function of the plan. C# 71/71,
TS 33/33. Scene at the town: 234 draws (130 kit, 91 impostor), page CPU p50 3.6 ms.

**Images:** `img/m4-dress-town-110m.png`, `img/m4-dress-town-street.png`, `img/m4-dress-ruin.png`, `img/m4-dress-lair-den.png`.

**Open (look):** no streets inside towns yet, only the roads (the bare pad shows between lots); no town walls or fences;
camps not screenshotted (covered by the tests).

### Code review (high) after steps 6–7

Three reviewers, read-only, one per cluster: bake + dressing, props + codec, web client. Every finding below is fixed
unless marked otherwise.

| # | Finding | Fix |
|---|---|---|
| H1 | Client: a class byte above 11 indexed past every per-class table, so the first class appended in C# would make every rebuild throw | The worker groups instances by class (`packProps`) and drops and counts unknown classes; the constructor checks every table's length |
| H2 | Dressing road index reach hard-coded (`half + 16`); an item wider than 14.5 m would pass as clear of roads. The test asserted through the same index, so it could not catch it | Reach derived from `PropTable.DressingFootprintM × MaxScale`; `Try` refuses scales above `MaxScale`; the test uses brute-force segment distance (mutation-checked: road check disabled ⇒ "building:well on a road") |
| H3 | Dressing used libm `Sin`/`Cos`/`Atan2`, whose bits can differ between Windows and Linux; one ulp flips accept/reject decisions, so whole towns could differ between hosts | `Core/DetMath`: range reduction + series using only `+ − × /`, Floor and Sqrt; tested against libm (< 1e−13) |
| M1 | NaN when a road segment's ends both sit exactly on the gate circle; a NaN item passed every check | Guard on `d0 == d1`; checks written as `!(a <= b)` |
| M2 | Ancient trees were blocked outside forest only for Meadow, not Farmland or RockField | 0 outside Forest, whatever the zone densities |
| M3 | Streamer cleared its state before `setWorld` could throw, leaving the old slots drawn with nothing to release them | `TerrainPatches.validateWorld` runs first; it also guards atlas textures against 8192 px |
| M4 | `Query(Building)` silently returned grass | Throws for non-scatter classes |
| M5 | The prop source identity ignored TERRA's mapping tables | `catalogue-N-mapM`, with `MappingVersion` |
| P1 | `OnDryPad` (13–35 post samples) ran before the cheap overlap test | Overlaps first, then roads, then the pad |
| P2 | Halo cells classified twice per chunk (ground colour, then scatter) | Ground colour returns its halo and the scatter reuses it |
| P3 | Rebuild scanned every prop of every chunk within 3 km (buildings' distance) | Per-class offsets; a chunk skips classes out of reach |
| P4 | Per-frame allocations: a settings string, a direction vector, a forEach closure; `place()` packed into fresh arrays; the worker copied decoded arrays | Field compares, `getDirectionToRef`, hoisted visitor, per-LOD scratch, ownership transfer |
| P5 | One layout could be built by several threads at once; string tests per placed item; surface table re-parsed per chunk | `Lazy` cache entries, `Item.IsBuilding`, a static table |
| T1 | Codec round trip ignored `Ground`; the golden test passed silently when its file was missing | Both fixed |
| T2 | GPU parity always used tile 0, so the atlas origin and stride math was untested; no pass/fail threshold | Parity also runs the tile at index 4 of a 3×3 atlas filled with garbage, with a `pass` flag. 64 chunks × LOD 0–4 × both: 0 failures |
| T3 | Dressing tests: flat check on 4 posts only; the camp branch could be dead; ownership checked on 3 POIs; no dressing-reach or class-table tests | Footprint disc via `SamplePost` (incl. dry); dens and camps both required; one POI of each type + a camp; `ClassTableTests`; the golden JSON carries C#'s class count and TS pins `CLASS_NAMES` to it |
| D1 | Class list repeated in 3 places; instance quantisation duplicated; D19 deny list missed `pack:space`; the TS decoder lacked the C# header checks; 160-column breaches | `ScatterParams.ByClass()`; `PropInstances.Local`; `pack:space` added; checks ported; lines wrapped |
| — | Not fixed (opinion): atlas capacities from a byte budget (n = 256 means ~170 MB up front); Babylon-internals upload adapter | Noted in `terrain-patch.ts`; to revisit if cells > 64 is ever used |

**Incident during the fixes:** a script line `open(p, 'w').write(open(p).read())` truncated `web/src/render/terrain-patch.ts`
(untracked) to 0 bytes. It was rebuilt by replaying the session transcript: the base write plus every later script and
sed. The rebuild was verified line-exact against three windows the session had printed (lines 52–80, 100–260, 262–300,
405–430) and against the line numbers the reviewers cited. GPU parity passes on it.

**Result:** C# 74/74, TS 35/35, typecheck clean, parity 0 failures. Town view: 249 draws (145 mesh, 91 impostor
batches), 17 976 thin instances; the HUD counter now reports them (it was hard-coded to 0).

## M4 step 6: continuous ground colour, chunk schema 2 (2026-11-06)

**Ask (mmo-main look notes):** the ground colour must be a continuous field, with no cell-aligned blocks and flat facets
kept.

**Why baked, not in the shader:** a tile has no neighbour cells, so a blend in the shader would step at every chunk edge.
The blend therefore lives in the bake, where the halo classification (`Scatter.HaloCell`, already proven equal to the
owning chunk's bake) gives every border post the same inputs from both sides.

**What changed:**

- **Chunk schema 2:** a new section after the surface bytes, an RGB565 u16 per post `(C+1)²` (+8.3 KB per chunk at
  C = 64). `GeneratorVersion` is now 0.6.3-m4.
- **Bake (`ChunkBaker.GroundColours`):** each post takes a radial-weighted mean of the surface colours of the cells whose
  centres lie within 2.2 cells, × a ±6 % brightness noise (~36 m). Transitions become ~10 m gradients.
- **Renderer:** the colour posts ride in extra rows of the heights atlas (exact u16 values in R32F), so there is no new
  texture or binding. A facet takes the mean of its three posts and a skirt the mean of its two. The per-triangle shade
  and the slope rock tint are kept.
- **Removed:** the per-triangle border dither (`terraBorder`, `borderSurface`), the palette texture and the FS/FE skirt
  flag rows of the tile.

**Checks:**

| Check | Result |
|---|---|
| Ground seams (new, in `Seams_AreBitIdentical_*`) | 16 km: 524 160 border posts, **0 mismatches**, 521 distinct border colours (non-vacuity) |
| GPU parity, patch shader vs reference mesh | 64 chunks × LOD 0–4, direct and chained tiles: 0 position diffs, colour error ≤ 0.0001 / 255. Sensitivity: one flipped bit on 1/7 posts → 2.7 / 255 |
| Water parity | 12 615 wet blocks, 0 bad |
| Tests | C# 67/67, TS 33/33, typecheck clean. Codec golden vector regenerated (C# writes it, TS decodes it, now with `ground`) |

**Images (same camera as the M4 look pass):**

- 300 m, camera (0, 320, 3200): before `img/m4-look-300m-pass2.png` (farmland and savanna in cell blocks), after
  `img/m4-ground-colour-300m-after.png`.
- Ground, camera (0, 60, 2500): before `img/m4-look-ground.png` (checkerboard), after `img/m4-ground-colour-ground-after.png`.

The before images were taken earlier in M4 at the same cameras. The props differ since then (look pass 2, new classes),
the ground is what to compare.

## M4 step 5: prop rebuild fix, family impostors (2026-11-06)

**Window #6** (ground view, `--fast`, gating + gpu + state passes, 1920×1080; JSON `generated/perf/m4-ground.json`):

- **Preflight:** idle; external GPU 0.9 %, CPU 11.9 %.
- **CPU p50:** 3.6–4.1 ms up to 3 km. **p99:** 18–22 ms.
- **GPU-pass p50:** 1.0–1.6 ms (p95 ≤ 2.6 ms).
- **Draws:** 312–337, flat.
- **8 km:** measured while still streaming, so not steady state.
- **Attribution:** every slow frame was main-thread JS in requestAnimationFrame, with no GC and no GPU-process time.

**Confirmed with a rebuild timer (diagnostic):**

- `PropLayer` rebuilt every instance buffer on every loaded-set change.
- That meant 806 rebuilds while an 8 km view streamed in, 13–18 ms each at 66 000 instances (peaks of 37 ms).
- Settled, it never rebuilds.

**Fix:**

- Rebuilds on loaded-set changes are debounced (250 ms); a move, a turn (> 10°) or a setting rebuilds at once.
- A per-chunk frustum cull with a 48 m margin (absolute planes) leaves about 19 000 instances in view instead of 66 000.
- Per asset index, the kit entry is resolved once per rebuild (per-instance string-map lookups are gone).
- The LOD/band selection is inlined, with no object per instance.
- The worker ships cos/sin and the tint with each instance (`PROP_STRIDE` 13), so the rebuild does no trig.

**Result:**

| View | Rebuilds while streaming | Typical rebuild | Max |
|---|---|---|---|
| 500 m | 60 | 2.0 ms | 12.5 ms |
| 1.5 km | 5 | 3.6 ms | 5.7 ms |
| 3 km | 9 | 3.6 ms | 5.4 ms |
| 8 km | 57 | 3.7 ms | 14.6 ms |

- Before: 13–18 ms on every frame of a stream.
- A full 360° turn takes 17 rebuilds.
- The remaining maxima coincide with asset loads finishing.
- To re-measure in a later window.

**Family impostors** (ASSET revision 30, catalogue 37):

- The reader's reference impostor shader is derived at runtime into an array variant (`render/impostor-array.ts`): a
  per-instance `impLayer` attribute, and the albedo from the family's `sampler2DArray` (the normal stays shared).
- The derivation throws if ASSET's shader text changes, so it can never silently drift.
- 300 m view: **281 → 130 draws** (impostor draws 178 → 89, one per family in view), colours intact
  (`img/m4-impostor-arrays-300m.png`).

---

## M4 step 4: look pass 1 + new nature classes (2026-11-06)

From mmo-main's look notes on `m4-kit-ground.png` (Loïc: "low-poly but not ugly"). Generator 0.6.1-m4, catalogue 35.

**Colour:** TERRA's palette per catalogue biome over the KayKit Forest leaf columns.

- Columns read from the atlas: color1 green, 2 emerald, 3 lime, 4 teal, 5 gold, 6 orange, 7 red, 8 pink.
- A grove takes a dominant tone from a 250 m noise. Each instance may be an accent (12–15 %: lime, autumn gold/orange,
  rare red/pink).
- Accents clump through a 40 m noise, so they read as autumn patches; pass 1 was per-instance confetti.
- Plus a per-instance tone: brightness ±10 % and a warm/cool shift ±4 %, through Babylon's thin-instance colour.

**Distribution:**

- Trees follow a shaped grove field (160 m, smoothstep): dense groves, clear glades, strays only from the low tail.
- Bush thickets gather on the grove outline.
- Logs and mushrooms follow the groves; flowers take the open ground.

**Ground:** savanna groves stand on a darker `savanna_woodland` surface (id 18). AO will add darkening under trees once
the lighting work lands.

**New scatter classes** (ASSET catalogue 35). Priority order: tree > rock > log > bush > water plant > flower > mushroom >
grass.

- **Log** (12 m cell): forest floor.
- **Water plant** (3 m): waterlilies, water plants, cattails. In wet cells with 0.05–1.2 m of water, standing ON the water
  surface (bilinear over the water posts). The climate biome under the bed picks the assets.
- **Flower** (2 m): patches in the open.
- **Mushroom** (3 m): clumps in groves.

Per-class draw distances: log 250 m, water plant 220 m, flower 140 m, mushroom 60 m.

**Checks** (T1 53/53):

- All 8 classes are present in the scatter test blocks (tree 10.9 k, rock 669, log 1.5 k, bush 25.9 k, water plant 117,
  flower 4.7 k, mushroom 5.2 k, grass 25.8 k).
- Water plants: all in wet cells, at the water surface within 1 mm.
- Every other class: off water, with ground contact ≤ 1 mm.
- Overlap, seams, rank and asset lists still hold.

**Images:**

- `img/m4-look-ground.png`: pass 1, colour variety; too autumnal in savanna, since toned down.
- `img/m4-look-300m-pass1.png`: polka-dot groves and confetti accents.
- `img/m4-look-300m-pass2.png`: broader groves, clumped accents.

**Counts:** whole scene 281–310 draws. The rise comes from impostors, which are per colour variant (178 impostor draws at
300 m): the accents multiply them. Page CPU p95 rose to ~22 ms in the 300 m shot, likely the prop rebuild; to attribute in
the next perf window.

**Asked of ASSET:** variant impostors as ONE texture array per model, so the impostor level collapses like the mesh levels
(a per-instance layer instead of a per-variant draw).

---

## M4 step 3: real KayKit vegetation (2026-11-06)

Prop source: ASSET catalogue 31 (format revision 24).

**Rendering:** `render/prop-layer.ts`, D21.

- One thin-instanced mesh per (base model, LOD level) over the whole visible set.
- Loaded lazily through the ASSET reader (`loadAssetContainer`, `lodLevels`).
- Each level mesh is its own geometry with its glTF node chain (incl. dequantisation) baked in.
- **Colour variants:** they collapse onto their base (`variant_of` + `variant_uv_offset`). A material plugin adds the
  per-instance offset to the albedo UV after the texture transform, ASSET's rule.
- **Impostors:** the reader's impostor is the far level, per variant (each variant has its own impostor atlas), loaded only
  when an instance is beyond the last mesh level.

**Bugs found on the way:**

- `container.dispose()` also disposed the materials and textures the mesh copies use: everything rendered white
  (`img/m4-kit-white-bug.png`).
- `clone()` already registers the mesh, so an extra `addMesh` drew everything twice.

**LOD threshold comparison** (D23), ground, 1.5 km view:

| t (px) | Draws | Triangles | Vertices |
|---|---|---|---|
| 1 | 337 | 6.03 M | 6.4 M |
| 3 | 290 | 1.01 M | 1.16 M |
| 6 | 264 | 0.55 M | 0.68 M |
| 10 | 253 | 0.45 M | 0.57 M |

- **Visual:** `img/m4-lod-1px.png` vs `img/m4-lod-6px.png`. 1 px and 6 px look the same; the differing pixels (5 %) are the
  dithered mesh→impostor band around 60 m.
- **Chosen:** t = 6 px for desktop, AVATR's value. Props and characters can share it.

**Draw series** (before the variant collapse, t = 6 px):

- Prop draws: ground 241–251, 300 m 192–199, from 500 m to 3 km.
- Instances over the same range: 35 000 → 86 000.
- Draws are flat in instance count; their level is the number of distinct (asset, level) pairs in view.

**Variant collapse:** ground 2 km, 180 draws (126 mesh + 41 impostor) against 264; 300 m, 151.

**Variant parity:** `dev/variant-check.ts`. A variant rendered from its own GLB next to its base drawn through the
layer's path:

- tree color5 and color8, rock color3, baked-UV grass color4: max difference **0** over 6 000–11 000 px;
- sensitivity: the same comparison with a zero offset differs (max 138 / 94);
- the bush framing produced no pixels; to fix.
- Dev limitation: the check's second Engine resets Babylon's global floating-origin overrides under the editor, so run it
  in a fresh tab.

**Natural look:** generator 0.5.1-m4, Loïc's "low-poly, not ugly".

- **Clustering:** density × a smooth per-class noise (trees 70 m, rocks 40 m, bushes 28 m, grass 14 m) gives groves and
  glades instead of an even sprinkle.
- **Soft forest edges** from the forest field margin: trees thin over the last stretch inside a forest, strays stand in the
  meadow beside it, and bushes gather along the edge (ecotone).
- **Images:** `img/m4-kit-ground.png`, `img/m4-kit-town-300m.png`.
- **Checks:** the scatter checks still pass (T1 50/50); golden SHA updated.

**Cost:** page CPU p50 2.5–3 ms with ~73 000 instances (counts only; timings in a window).

**Code review** (high effort, 3 reviewers: C# generation, web patches/streaming, web props/dev/tests). Findings fixed in
the same pass; generator 0.5.2-m4.

| Finding | Severity | Fix |
|---|---|---|
| Atlas full → endless refetch loop (trim decided on the drawn LOD; refine re-queued every frame; the arrival fell back again) | high | trim on the WANTED LOD; refine only when the wanted atlas has room; a refine arrival is placed exactly, never as a fallback |
| Prop instances drawn with stale GPU matrices (`thinInstanceBufferUpdated` uploads the OLD count) | high | count set before upload; partial uploads |
| Impostor fade band drew the impostor alone (stippled, see-through trees) | high | both the last mesh level and the impostor inside the band (`selectLevels`, tested, mutation-checked) |
| World switch during a prop load orphaned meshes; materials leaked on every switch | medium | kit meshes and impostors kept across worlds (keyed by asset id); no disposal, no orphan |
| Road and pad masks silently passed beyond the shared index reach (shoulder, pad blend) | medium | the scatter has its own pad/road indexes with exactly the reach it needs. Test: shoulder 0.5 m, the clearance still holds |
| Density > 1 broke keep-rank uniformity | medium | density capped at 1; the rank is exact against a density × m bake (cross-class suppression still decided at full density: documented as approximate) |
| PlanCache byte counter drifted up for ever when a plan was evicted mid-bake | medium | per-plan tallies summed (≤ 6 plans) |
| Host disposed the `HttpClient` the catalogue keeps | medium | lives with the host |
| Instance local coordinate could round to exactly 256 m | low | clamped below the chunk size |
| Prop rebuild ignored pure climbs and resolution/FOV changes | low | 3D move; pixels factor in the trigger |
| Failed prop loads never retried | low | retried after 30 s |
| `cx·1024+cz` hash packing unchecked | low | refused above 1024 chunks per side |
| Scatter evaluated a dead ±1 cell ring; global max footprint inflated every cross-class search | perf | ring dropped; per-class footprint reach |
| Patch instance buffers re-sent whole every frame (~120 KB) | perf | partial uploads of the live count |
| Variant check: 0 pixels read as a pass; bush near-clipped | dev | framed on the sphere centre, near plane scaled, < 100 px throws |
| Parity tools left shaders and GL caches dirty | dev | shaders deleted; `engine.wipeCaches` in a `finally` through `terra.dev()` |
| R4 guard blind to multi-line imports, re-exports and static dev imports | test | specifier-based guard; outside `dev/` nothing statically imports `dev/` (mutation-checked) |
| No test of the halo classifier, PropTable variants, LOD/band selection, reference water rules | test | added. Halo: every border cell of 9 chunks == baked (mutation-checked) |

**Correction to step 1c:** a river's water-carrying posts store water ≠ ground, so a river block counts as "shore". Its dry
corners take the block's highest level (flat under the bank), exactly as at lakes. The 0.3 m sink only applies to blocks
that are wet without any water-carrying post. The river-bank z-fight gain therefore came mainly from the depth bias and the
near plane. The tests now pin both rules.

**Left as design notes:**

- Atlas capacities are fixed tile counts. With a 2 m spacing they should derive from the rings and the view distance.
- Scatter memo: dense arrays instead of a tuple dictionary (about 1.3 MB per bake, LOH).
- `PropLayer` has no CPU frustum cull: about 2–3× vertex work at a 60° FOV.
- No LOD hysteresis yet (AVATR: 15 %).
- The z-fight probe is blind to water-on-water ties.

**Tests:** T1 53/53 (3 new), web 33/33 (6 new). Catalogue 35, 8 km view: 2 894 chunks, 0 failures.

**Next:** the new nature classes from ASSET catalogue 35 (flower, mushroom, log, water_plant), then town and lair dressing.

---

## M4 step 2: zones + scatter (2026-11-06)

Generator version `0.5.0-m4`.

**Zones (layer 7), per cell:** `Bake/Zones.cs`.

- **Order:** biome surface first (beds, sea, beach, snow and town ground get no zone), then rock field (slope > 0.75 or
  alpine), farmland (a flat ring up to 360 m around towns), forest (biome affinity + smooth noise, 480 m), meadow.
- **Ground colour:** the zone picks it within the biome family, dark under forest and open in meadows; farmland is a new
  surface, id 17.
- **One classifier:** the bake and the scatter's view of neighbour cells call the same function, so a cell decides
  identically whichever chunk asks.

**Scatter (layer 8a):** `Bake/Scatter.cs`, README §3.2.

- **Grid:** per class, a jittered grid in global coordinates. Tree 7 m, rock 10 m, bush 4 m, grass 2.5 m; jitter 0.6.
- **Simplification of §3.2:**
  - the jitter is bounded, so two candidates of one class are ≥ (1 − jitter) × cell apart;
  - there is therefore no same-class neighbour test;
  - the cross-class rule is kept: farther than the larger footprint from every kept higher-priority candidate.
- **Masks:** zone, wet cell, POI pad + footprint, road half-width + 1.5 m + footprint, triangle slope.
- **Ground contact:** the collision triangle (diagonal bit) interpolated in double.
- **Keep rank:** the density hash as a quantile, so the client's multiplier draws exactly what a scaled bake would keep.

**Props:**

- **Sources:** `IPropSource` has two implementations:
  - `PlaceholderPropSource` (tests);
  - `CatalogueDrivenPropSource`, over ASSET's C# reader (ProjectReference, no parser of TERRA's own).
- **Host:** loads the catalogue from asset serve (5300) at startup; boxes are the fallback.
- **Tags queried:** `class:<c> biome:<b> use:scatter`; grass is restricted to `grass_density:field` tufts.
- **Colour variant:** TERRA's choice, a regional palette per biome over 900 m noise.
- **Bundle id:** the prop source identity (`catalogue-27`) is part of it.
- **Manifest:** `world.json` gains `zones[]`, `prop_source` and `assets[]` (index, id, class, footprint, height).

**Acceptance checks** (`ScatterTests`, T1, 16 km plan, three 3×3 chunk blocks: town, road, densest forest; ~52 000
instances), all pass:

| Check | Result |
|---|---|
| Instances per class (tree, rock, bush, grass) | 18 872 / 557 / 12 531 / 19 992 |
| On water, on a road, on a POI pad | 0 |
| Cross-class footprint overlap, across chunk borders included | 0 |
| Same-class spacing ≥ (1 − jitter) × cell; duplicates at seams | holds; 0 |
| Ground contact \|y − collision surface\| | worst 0.0077 mm (≤ 1 mm asserted) |
| Per-chunk asset list == assets its instances use | yes |
| Keep rank uniform (multiplier 0.25 / 0.5 / 0.75 keeps that fraction ± 3 %) | yes |
| Chunk baked from a fresh plan == same chunk | yes; the bytes-level isolation test also covers instances |
| Mutation: cross-class test disabled | the overlap check fails |

Golden SHA updated (an intentional change). T1: 50/50.

**Host, catalogue 27 (968 scatter assets):** 64 chunks sampled.

- Bytes per chunk: p50 69 KB, max 126 KB; instances p50 2 160, max 4 640. Instances now outweigh the terrain (~30 KB).
- Bake: p50 22 ms, max 39 ms per chunk. Plan: +50 ms for the prop table.

**Rendering, first pass:** `render/prop-layer.ts`.

- One thin-instanced placeholder mesh per class over the whole visible set, sized by each asset's footprint and height.
- Per-class draw distance: tree 1 500 m, rock 600 m, bush 250 m, grass 100 m.
- Density multiplier by keep rank; group origin rebased every 1 km (D6).
- Ground, 2 km view: 86 000 instances (84 000 trees) in 4 extra draws (17 total), page CPU p50 0.5 ms.
- 300 m: 90 500 instances, 16 draws.
- Images: `img/m4-scatter-ground.png`, `img/m4-scatter-town-300m.png`.

**Next:**

- KayKit meshes per (asset, LOD) through `@mmorpg/asset`. The draw count is the open question: about 120 models × palette
  variants × LODs. It will be measured first as a series, then the 1/3/6/10 px threshold comparison.
- Dressing.

---

## M4 step 1c: water z-fighting (2026-11-06)

Loïc reported a lot of z-fighting on the water.

**Probe** (`web/src/dev/zfight.ts`):

- **Method:** at a pose, the camera creeps 16 × 2 cm along its view direction, and every pixel is classed as sky, water or
  ground at each step. A real edge moves one way and toggles at most once, while a depth tie flips back and forth, so a
  pixel toggling twice or more is a hit.
- **Floor:** the same probe with water forced to win every depth test (polygon offset −200 000 units, so no tie is
  possible) counts the anti-aliased corner pixels where two edges cross. The floor is this probe's noise, and the
  **excess** over it is z-fighting.
- **Static camera:** flicker between two consecutive frames is 0 by construction, since rendering is deterministic. The
  creep is what exposes ties.

**Cases found and fixed:**

| Case | Cause | Fix |
|---|---|---|
| Everything far | near = 0.25 m against a 9 km far plane. A 24-bit depth buffer resolves ~d² / (near · 2²⁴): 0.24 m at 1 km, 15 m at 8 km | near follows the eye's height above ground: 0.02 × height, clamped to 0.25–6 m (walking keeps 0.25 m). Reverse depth was rejected: on WebGL2 without float depth and clip control it gains nothing |
| River banks | dry bank posts store water = ground, so the river surface touched the terrain at the bank posts | a dry corner of a river block sinks 0.3 m under its bank, so water and bank cross at an angle. Lake shores keep the lake level |
| River mouth on the sea | river blocks at sea level, or over ground all under the sea, drawn on the sea plane: coplanar or stacked transparent water | such blocks are not drawn (the sea covers them) |
| Residual near-ties | — | water polygon offset −2 / −4 (water wins ties); sea +2 / +4 (beaches win) |

The reference water mesh (`dev/reference-mesh.ts`) follows the same rules. GPU parity, 121 wet chunks × LOD 0–3, 283 K
blocks: 0 mismatches.

**Hits, three probe poses:**

| Pose | Before | After | Floor | Excess after |
|---|---|---|---|---|
| Lake view (Loïc's) | 777 | 16 | 7 | 9 |
| River bank | 51 | 31 | 25 | 6 |
| River mouth / coast | 34 | 32 | 18 | 14 |

**Scripted flight**, 8 stations along the longest river plus 2 lake views. Excess per station: 14, 0, 0, 0, 1, 3, 0, 19,
9, 49 px.

- The 49 are on a river 1–2 px wide at ~3 km, where depth resolution is still ~0.3 m. There are no z-fight bands left at
  shores, banks or lakes.
- Images:
  - `img/m4-zfight-lake-before.png` and `img/m4-zfight-lake-after.png`: hits in red;
  - `img/m4-zfight-mouth-before.png` and `img/m4-zfight-mouth-after.png`: the stacked patch at the river mouth.

**Not fixed here:**

- **Coastline blocks:** blocks that straddle the coastline still stack river water on the sea plane over part of the block.
  The clean fix is to draw the sea through the same water material and patch scheme, which is part of the water rendering
  study.
- **Far, sub-pixel rivers:** the excess at ~3 km would need logarithmic depth on the water material (gl_FragDepth, which
  turns off early-z). To be weighed with the water study's cost counts.

**Babylon pitfall:** the GPU parity tool drives WebGL directly, so `engine.wipeCaches(true)` must follow it, or Babylon
renders black with stale state.

---

## M4 step 1b: per-LOD atlases, the 8 km view (2026-11-06)

**Defect found by Loïc:** at an 8 km view, tiles were missing and the panel showed "terrain texture arrays full".

- **Cause:** the 1024-layer full-resolution arrays could not hold the ~2 900 chunks an 8 km view needs.
  - Far chunks loaded first kept their layers, so chunks that became near as the camera moved could not load.
  - Each failed upload also went into retry backoff, which refetched the chunk again and again (1 766 queued).
  - The study had noted the ~4.3 km cap but the editor allowed 8 km.
- **Fix:** per-LOD atlases (`render/patch-tile.ts`).
  - A LOD-k tile holds only what LOD k draws: posts at stride 2ᵏ, skirt depth per edge segment, cell flags with the
    south and east skirt colours, water posts and water block levels.
  - Every part composes from any finer tile. Each chunk keeps one source tile (LOD 0 within LOD 2, LOD 3 beyond) and
    derives coarser LODs on the CPU. Only going finer than the source refetches.
  - A full atlas draws the chunk one LOD coarser.

| | Before (layers) | After (atlases) |
|---|---|---|
| 8 km view, chunks drawn | ≤ 1024, holes, retry storm | 2 895, 0 failures, 0 fallbacks |
| Draws / buffer binds (8 km) | — | 12 / 46 |
| GPU memory, terrain + water | 24.6 MiB fixed | 9.9 MiB fixed |
| CPU bytes per far chunk | 21.5 KB | ~1.1 KB (2 842 of 2 972 chunks after a 5 km flight) |

- **GPU parity through the atlas path:** 177 chunks (every wet chunk on a 2-chunk grid plus the hillside set), LOD 0–4.
  - Terrain: 2.0 M triangles, 0 differing.
  - Water: 298 K blocks, 0 wrong / extra / missing.
  - The result is the same with tiles built directly (0 → k) or through every intermediate LOD (0 → 1 → … → k).
  - The inverted-diagonal reference still fails 8192 / 8192 triangles.
- **Pixels:** identical to the previous patch render, and within 1/255 of the M3 meshes (the same 24 river pixels).
- **Unit tests:** 8 new, 27/27 pass.
  - Chained = direct for every array.
  - Skirt depth = min of all LOD-0 posts along the segment.
  - Water blocks follow the reference rule.
  - Refining a coarse tile is refused.
  - The water-block test caught a real bug on the way: the NOT_DRAWN / NO_SHORE sentinels were float64 constants
    compared with their float32 copies, so composition never recognised "not drawn". They are now exact float32 values.
- **Babylon pitfall:** a material plugin's `hardBindForSubMesh`, the only hook that runs on every draw (needed to bind
  each LOD's atlas), is called only when the plugin sets `registerForExtraEvents = true`. Without it the terrain renders
  black.

---

## M4 step 1: D24 implemented, terrain and water as patches (2026-11-06)

mmo-main accepted option C as **D24**. Now in place:

- **Water** uses the same scheme: one water patch per LOD (≤ 3), with per-post water levels in a 256-layer R32F array
  and the wet bit in the cell-flag byte (bit 5).
- **The per-chunk meshes are gone.** The worker fetches and decodes only; nothing is built.
- **LOD changes are in place:** no request, no rebuild.
- **The shader twin** (`test/patch-twin.ts`) is a test oracle only, as R4 requires (mmo-main). A guard test fails if any
  `src/` module imports it, or if a runtime module imports the reference meshes. Checked by mutation: adding the import
  to `roads.ts` fails the test.
- **Dev tools:** `main.ts` reaches the GPU parity tool only through a dynamic import. In the production build it is a
  separate `patch-parity` chunk, and the index chunk does not contain it.

Whole-scene counts, `perfState=1`, bench camera, seed 1 (counts, not timings):

| View | Chunks | Water layers | Draws | Buffer binds | Program switches | GPU MiB (terrain + water) |
|---|---|---|---|---|---|---|
| 500 m | 38 | 15 | 11 | 37 | 5 | 24.6 |
| 1 km | 64 | 24 | 11 | 37 | 5 | 24.6 |
| 1.5 km | 132 | 48 | 11 | 37 | 5 | 24.6 |
| 2 km | 220 | 74 | 13 | 49 | 5 | 24.6 |
| 3 km | 476 | 128 | 13 | 49 | 5 | 24.6 |

Ground and 300 m are identical. In M3, the 3 km view took 149 draws and 373 binds. What remains is 4–5 terrain patches,
3–4 water patches, POI markers, roads and the sea. Texture binds went from 0 to 2.

- **Water parity, GPU** (real GLSL through transform feedback vs the M3 water triangles):
  - covers every wet chunk on a 2-chunk sampling grid of the 16 km world: 121 chunks, from full lakes to a chunk wet only
    by one shore post;
  - LOD 0–3: **0 wrong, 0 extra, 0 missing blocks**;
  - sensitivity: a reference with levels +0.25 m flags every drawn block, and a dry reference flags every drawn block as
    extra.
- **Terrain parity** on the same 121 chunks: 0 differing triangles at LOD 0.
- **Pixels** at 300 m, D24 vs the M3 per-chunk meshes, same pose: 99.99 % exact, 24 pixels off by 1/255. All of them are
  on the river, consistent with alpha-blend order (one water draw instead of many sorted ones).
- **No refetch on LOD change:** flying 600 m east and back at 1.5 km view gave 67 LOD changes and 27 requests, all for
  chunks entering the view radius.
- **Collision data:** heights + diagonal are now kept for every loaded chunk, ≤ 18 MB at the layer cap. Before, they
  were kept only at LOD ≤ 1; keeping them all spares a refetch when a chunk comes back near the camera.
- **Tests:** 19/19 web tests and typecheck pass. The production build is clean.

---

## M4 study 1: terrain batching, D21 (2026-11-06)

Question: how to stop terrain draws and buffer binds from growing with the visible chunk count (M3 gate). Three options; the
metric is draws + buffer binds (`perfState=1` counters, one settled frame per point: counts, not timings, so no perf window).

- **A, status quo:** one mesh per chunk (+ one water mesh per wet chunk).
- **B, merged distant rings:** LOD 0–1 chunks stay separate, LOD ≥ 2 chunks merge per 4×4-chunk region (terrain and water).
  *Computed* from the live visible set in mode A (regions of the active LOD ≥ 2 chunk meshes), binds scaled by A's
  binds per draw; not rendered.
- **C, patch + height textures:** `?terrain=patch` (`web/src/render/terrain-patch.ts`). One shared patch mesh per LOD,
  thin-instanced over the loaded chunks (CPU frustum cull per chunk). Heights (R32F, 65²) and surface + diagonal bit (R8,
  64²) live in 1024-layer texture arrays. The vertex shader, a StandardMaterial plugin (lighting and fog unchanged), rebuilds
  each facet as terrain-mesh.ts does: diagonal, shade, rock tint, border dither, skirts. Chunk origins ride in an instance
  attribute; instance matrices are identity, so shared edge posts are bit-identical under the floating origin (D6).

Bench camera (0, 50 | 300, 2500), seed 1, 16 km. Ground and 300 m give the same counts; the rows are ground.

| View | Chunks | A draws | A binds | B draws | B binds | C draws | C binds | C terrain draws | Water draws (A, C) |
|---|---|---|---|---|---|---|---|---|---|
| 500 m | 38 | 29 | 57 | 29 | 57 | 16 | 30 | 3 | 8 |
| 1 km | 64 | 36 | 76 | 29 | 61 | 17 | 31 | 3 | 9 |
| 1.5 km | 132 | 56 | 128 | 31 | 71 | 21 | 35 | 3 | 13 |
| 2 km | 220 | 83 | 195 | 39 | 92 | 29 | 49 | 4 | 20 |
| 3 km | 476 | 149 | 373 | 45 | 113 | 39 | 59 | 4 | 30 |

- **C holds terrain at 3–4 draws at every distance** (one per LOD in use). What still grows in C is water: one mesh per
  wet chunk, the same problem one layer down.
- **B** cuts draws 3× at 3 km but still grows with area, and every region rebuilds when any of its 16 chunks changes LOD.
- **Parity, C vs A:** pixel diff of the 3D view (640×410 crop). From 300 m, 0 pixels differ. On the ground (LOD 0 with the
  border dither), 0 pixels differ when both modes load fresh into the same pose. The first ground diff showed 7 pixels,
  all from different loaded sets (see the D7 check below).
- **GPU memory:** C's texture arrays are a fixed 21.1 MiB for 1024 layers. A's terrain + water buffers take 19.5 MiB at 500 m
  and 34.5 MiB at 3 km, and keep growing. 476 layers are used at 3 km, so the cap allows a view of about 4.3 km.
- **Fixed on the way:** the biome-border dither in terrain-mesh.ts had a dead branch (`h < 0.25` after `h < 0.5` had
  returned), so a border triangle only ever took its second edge's neighbour. It now picks either edge, half the time each,
  and the shader matches.
- **Pitfalls:**
  - Babylon's shader processor splits lines on `;`, so a `//` comment's tail inside the injected GLSL becomes code. The
    injected GLSL has no comments.
  - `scene.frustumPlanes` are absolute, not eye-relative, even with the floating origin on (measured).

**D7 check (mmo-main's condition before dropping A): C honours the stored diagonal.**

The patch is non-indexed and encodes only (cell, triangle, corner). The vertex shader reads the cell's diagonal bit at LOD
0 (`chooseFlip` from the corners beyond, as in A) and places each corner of the chosen triangle pair. Proofs:

| Check | Result |
|---|---|
| GPU: the real injected GLSL through WebGL2 transform feedback (`web/src/dev/patch-parity.ts`) vs A's triangles at the chunk origin. Chunks (42,30) with 52.8 % flipped cells (161 m relief), (34,30) with 63.3 %, (42,22) with 5.3 % (270 m relief). LOD 0–4, skirts included | **0 differing triangles** at every LOD (positions exact). Normal error ≤ 1.2e-7, colour error 0 |
| Sensitivity: same run against A built from the INVERTED diagonal bits | LOD 0: 8192 / 8192 triangles differ. LOD 1: 0 (corner rule), as expected |
| CPU: twin of the shader (`terrain-patch-math.ts`) vs A on a synthetic hillside with exactly 50 % flips, LOD 0–4 | 0 differing triangles |
| CPU: rendered LOD-0 surface (twin, barycentric) vs the collision sampler `sampleGround`, 10 000 random points | worst ≤ 1 mm (test asserts) |
| Mutation: twin with a fixed diagonal | 7 tests fail |
| Pixels, ground, both modes loaded fresh into the same pose | **0 / 262 400 differ** |

The 7 differing pixels of the first ground diff were neither diagonals nor skirts. That patch-mode page came straight from
the 3 km sweep, so it still held 42 far chunks retained by the unload hysteresis (174 loaded vs 132), at other LODs. Two
pixels were at the horizon, five 1–2/255 off in distant fogged terrain.

**Recommendation: C.**

- It is the only option that makes terrain draws flat (D21), and it frees GPU memory instead of adding rebuild churn.
- It also removes the mesh build from the worker. A LOD change only needs a new instance list, so the worker re-request
  on LOD change can go (not done yet: the prototype keeps the streamer flow).
- Next:
  - move water to the same scheme, or merge it into one buffer;
  - drop mode A;
  - drop the LOD re-request.
- Cost: a custom vertex shader to maintain, and a WGSL variant if WebGPU comes.
- Timing evidence (CPU, GPU pass) waits for a scheduled window.

---

## M3: POIs + roads, M2 visual notes (2026-11-06)

| AC (16 km worlds; T2 = 10 seeds, T1 = 1) | Evidence |
|---|---|
| All spacing constraints hold | `Pois_RespectEverySpacingRule_AndStandOnLand`: 320 POIs over 10 seeds (8 towns, 4 fortresses, 14 lairs, 10 ruins each). Same-type and cross-type spacing hold, lairs are ≥ 1.5 km from towns, every POI is on land |
| The town road graph is connected | `TownRoadGraph_IsConnected…`: 85 roads, **0 failed links**, one component per seed |
| No road segment exceeds `MaxGrade` | `Roads_NeverExceedMaxGrade…`: **88 257 segments** ≤ 0.12 (the final profile passes through a grade limiter) |
| No road under water except bridges | The same test: no non-bridge road point on a sea or lake cell; 14 bridge points |
| Road beds continuous across chunk borders | `RoadBeds_AreSeamIdentical…`: heights bit-identical on every edge (T2: whole world), with **108 road posts on chunk edges** (non-vacuity) |
| Town pads flat | `TownPads_AreFlat`: pad posts at exactly the pad height, except where a river crosses the town (its channel and banks win, which is legitimate) |
| Screenshots | [img/m3-town-site.png](img/m3-town-site.png) (town pad, roads entering, flat lake shoreline), [img/m3-lair-site.png](img/m3-lair-site.png) |

**Found and fixed on the way:**
- **8 km worlds hold only ~2 towns** (counts scale with area), so the M3 checks run on 16 km.
- **First version: 1–2 failed links per seed.** The diagnostic showed two causes:
  - some towns sat on plateaus ringed by slopes steeper than 0.12, where no legal road exists at all. Towns are now placed only in the largest road-legal region;
  - other links needed detours wider than the 1.5 km window. The window now grows with the link length, with a whole-world retry.
- **Smoothing and pad pinning pushed one profile to 0.127.** A forward/backward grade limiter now makes `MaxGrade` exact.
- **Cell-based road surface drew as a chain of diamonds** (a 5 m road on 4 m cells). Roads are now **one ribbon mesh** from the polylines (1 draw call, D21), and the cells keep their biome.

**M2 visual notes, folded in:**
1. **Lake shoreline:** dry posts beside a lake store the lake level, so one flat surface runs under the shore and the terrain's depth test cuts the shoreline along the facets (m3-town-site.png). The wet bit, not the water value, still defines water for collision.
2. **Biome borders per triangle:** at LOD 0 each triangle may take the neighbour cell's biome across one of its edges, so borders zigzag along facets.
3. **Snow:** intended, as answered: climate-driven. Caps need a colder north or higher ranges; the parameters are in the panel.
4. **Round continent:** split into two terms. The radial falloff now only shapes the continent, and a square **ocean border** guarantees sea at the world edge. Defaults were picked by numbers, scoring the coastline as perimeter² / (4π·area), where a disc = 1.0, plus land within 3 cells of the edge:

| Setting | Ragged (seeds 1/2/7) | Land at the edge |
|---|---|---|
| old default (falloff 1.1, shape 0.45 @ 14 km) | 1.0 / 1.1 / 0.9 | 0 |
| **new default** (falloff 0.75, shape 0.75 @ 10 km, ocean border from 0.86) | **1.7 / 1.9 / 1.7** | **0** |
| raggeder (falloff 0.5, shape 0.9 @ 8 km) | 3.5 / 3.7 / 2.7 | 0 |
| before the ocean border: falloff 0.7, shape 0.8 | 2.1–2.3 | 232–261 cells (land ran off the map) |

Maps:
- [img/m3-shape-a-round.png](img/m3-shape-a-round.png) (old round);
- [img/m3-shape-b-default.png](img/m3-shape-b-default.png) (new default: peninsula, gulfs);
- [img/m3-shape-c-ragged.png](img/m3-shape-c-ragged.png) (raggeder).

**Plan cost (16 km, seed 7):** continent 75 ms, climate 29 ms, water 173 ms, biomes 2 ms, POIs 75 ms, roads 294 ms (the whole-world retries dominate when they happen). Tests: **56/56** (T1 + T2) in 8 s, Release.

**Perf: gate series, window #2** (`tools/perf-trace` 0.6.1):
- run settings: 1920 × 1080 at DPR 1, vsync on, 8 s per step, `--gpu-pass` (vsync off, GPU only) and `--state-pass` (GL state probe); camera recorded per step; JSON in `generated/perf/m3-vd-{ground,air}.json`.
- **Preflight: NOT idle**, external GPU 18.9 % / 16.2 % from the user's own Edge window + dwm, none of it ours. These are **near-idle numbers, flagged for a re-run in a fully idle window**. The GPU-pass values are the robust part.

| Mode | View (m) | Chunks | CPU p50 / p95 / p99 ms | GPU-pass p50 / p95 ms | Draws | Buffer binds | Program switches | Missed vsync | GC / s |
|---|---|---|---|---|---|---|---|---|---|
| ground | 500 | 18 | 0.3 / 0.4 / 6.2 | 0.052 / 0.058 | 13 | 25 | 4 | 3/478 | 0.75 |
| ground | 1000 | 64 | 0.4 / 5.3 / 6.5 | 0.071 / 0.101 | 34 | 74 | 5 | 3/479 | 0.25 |
| ground | 1500 | 132 | 0.5 / 6.0 / 6.8 | 0.086 / 0.156 | 60 | 132 | 5 | 3/478 | 4.50 |
| ground | 2000 | 220 | 0.7 / 6.2 / 11.8 | 0.104 / 0.234 | 90 | 202 | 5 | 6/477 | 2.50 |
| ground | 3000 | 476 | 1.2 / 6.3 / 11.9 | 0.221 / 0.558 | 162 | 386 | 5 | 9/473 | 1.00 |
| 300 m | 500 | 18 | 0.3 / 0.4 / 5.2 | 0.062 / 0.070 | 13 | 25 | 4 | 1/479 | 0.75 |
| 300 m | 1000 | 64 | 0.3 / 0.5 / 7.4 | 0.092 / 0.119 | 34 | 74 | 5 | 1/480 | 0.25 |
| 300 m | 1500 | 132 | 0.5 / 6.0 / 6.9 | 0.112 / 0.143 | 60 | 132 | 5 | 2/479 | 4.25 |
| 300 m | 2000 | 220 | 0.6 / 6.4 / 11.6 | 0.129 / 0.206 | 89 | 199 | 5 | 6/474 | 2.25 |
| 300 m | 3000 | 476 | 1.3 / 7.2 / 13.9 | 0.247 / 0.568 | 161 | 383 | 5 | 4/478 | 1.00 |

**Reading:**
- **Absolute cost is low:** ≤ 1.3 ms page CPU p50 and ≤ 0.25 ms GPU p50 at 3 km.
- **D21 issue: draws and buffer binds grow linearly with visible chunks** (r² 0.99): ~0.33 draws per loaded chunk after frustum culling, ~2.4 buffer binds per draw, uniform uploads = draws.
- **Flat with content:** program switches (4–5), texture binds (0), UBO binds (6–7), and the 3 instanced draws (POI marker types in view).
- **Decision study (first M4 item):** an instanced patch mesh with heights from a texture, vs merged distant LOD rings, vs the status quo. Metric: draws + buffer binds.

---

## M2: climate, biomes, water (2026-11-06)

| AC (10 seeds, 8 km worlds) | Evidence |
|---|---|
| 100 % of rivers end in the sea or a lake | `EveryRiverCell_DrainsToSeaOrLake`: every river cell's downstream chain ends on a sea or lake cell (31 rivers, 0 failures) |
| River beds never rise downstream | `RiverSurfaceAndBed_NeverRiseDownstream`: surface and bed (surface − depth) non-increasing on every polyline point |
| Lake levels flat and ≤ their rim | `Lakes_AreFlat_AndNotAboveTheirRim`: 195 lakes; every lake cell has its lake's level; every non-lake neighbour is ≥ the level |
| No single-cell biome islands after dithering | `BiomeBorders_HaveAlmostNoSingleCellIslands`: 5 islands in 153 760 cells = **0.003 %** (gate < 0.1 %) |
| Water seams (review change 1) | `WaterPosts_AreBitIdenticalAcrossChunkEdges`: water per post (f32, world y) bit-identical across every chunk edge; 11 276 wet edge posts crossed |
| Screenshots | [img/m2-mountains.png](img/m2-mountains.png) (lake, forest/steppe/alpine, per-facet rock), [img/m2-coast.png](img/m2-coast.png) |

**Layers as built:**
- **Climate:**
  - temperature = latitude (north −2 °C, south 26 °C, D16) − 6.5 °C/km + noise;
  - moisture = a west-wind march (sea pick-up, flat rain-out, orographic rain-out) + box blur, so the east coast lies in a rain shadow (seed 7: desert/grassland on the lee coast).
- **Water:**
  - sea = flood from the edge under sea level;
  - priority-flood (Barnes) from the edge gives spill levels and a drainage tree;
  - depressions ≥ 3 m deep and ≥ 12 cells become lakes at their spill level; shallower ones are filled;
  - rain-weighted flow accumulation; rivers from 2 km² of catchment, traced to sea/lake/junction, Chaikin-smoothed, width and depth ∝ √catchment.
- **Fine tier:**
  - channel carved under the river surface, with bank blends;
  - lake bed held under its level;
  - water f32 per post, wet bit per cell.
- **Biomes:**
  - Whittaker lookup per cell, jittered by smooth noise (160 m) so borders wander without salt-and-pepper;
  - beach only within 64 m of the sea (a height-only rule sprinkled sand over every low plain; fixed).
- **Rendering:**
  - rock is per TRIANGLE (facet slope + hashed dither, review point 1), so rock/grass boundaries follow facets;
  - lake/river surfaces are meshed from the water posts.
- **Plan time (16 km):** continent 112 ms, climate 23 ms, water 158 ms, biomes 2 ms. **Full 16 km bake: 1.54 s**, 94 MiB.

**Scaling series: view distance** (D17, `tools/perf-trace` 0.3, headed, vsync on, 4 m, 8 s per step).

**Measurement protocol, a finding:**
- The shared GPU timer inflates page CPU: at 1 km, p95 17.5 ms with it vs 1.0 ms without (A/B in `generated/perf/m2-timer{1,0}.json`; reported to `mmo-avatr`).
- So CPU comes from timer-off runs (`m2-vd-*-cpu.json`) and GPU from timer-on runs (`m2-vd-*.json`).
- GC/s and allocation come from the timer-off runs with `--heap`.

| Mode | View (m) | Chunks | Draw calls | CPU p50 / p95 / p99 ms | GPU p50 / p95 ms | Missed vsync | GC / s | Alloc MB/s |
|---|---|---|---|---|---|---|---|---|
| ground | 500 | 18 | 9 | 0.4 / 0.7 / 13.5 | 0.043 / 0.047 | 11/470 | 0.88 | 1.21 |
| ground | 1000 | 64 | 25 | 0.5 / 0.8 / 7.2 | 0.054 / 0.062 | 8/475 | 0.12 | 1.25 |
| ground | 1500 | 132 | 49 | 0.7 / 1.4 / 15.0 | 0.061 / 0.073 | 6/478 | 2.38 | 1.68 |
| ground | 2000 | 220 | 67 | 0.9 / 1.3 / 12.9 | 0.062 / 0.070 | 13/473 | 1.12 | 1.71 |
| ground | 3000 | 476 | 122 | 1.7 / 2.2 / 13.5 | 0.067 / (16.5 ⚠) | 12/471 | 1.12 | 2.41 |
| 300 m | 500 | 18 | 9 | 0.3 / 0.5 / 6.3 | 0.048 / 0.053 | 6/476 | 0.38 | 1.28 |
| 300 m | 1000 | 64 | 26 | 0.4 / 0.7 / 6.8 | 0.067 / 0.956 | 14/472 | 0.62 | 1.40 |
| 300 m | 1500 | 132 | 50 | 0.6 / 1.0 / 7.4 | 0.079 / 0.095 | 10/471 | 2.38 | 1.56 |
| 300 m | 2000 | 220 | 68 | 0.7 / 1.0 / 7.6 | 0.080 / 2.146 | 11/474 | 1.12 | 1.58 |
| 300 m | 3000 | 476 | 122 | 1.1 / 6.9 / 13.7 | 0.087 / 0.094 | 8/477 | 1.12 | 2.59 |

**Reading:**
- **CPU p50** ≈ **0.1 ms + ~2 µs per loaded chunk** (r² 0.94–0.99); water meshes add ~2 draw calls per 10 chunks at most.
- **GPU** for terrain + water is **< 0.1 ms** p50 at 3 km on the 4070 Ti. Terrain is not a GPU cost; one 3 km p95 outlier is flagged unreliable by the tool.
- **GC: 37 events per 8 s at 3 km in M1 (4.6/s) → 1.1/s.** The heap profile's top TERRA site, `streamer.update` (25 % of sampled bytes: per-candidate objects, Map iterator entries, `Math.hypot` rest arguments), is gone from the top list after:
  - pooling candidates;
  - `forEach` instead of `for-of`;
  - `sqrt` instead of `hypot`;
  - reused camera vectors and rays;
  - a cheap probe;
  - `clearCachedData()` on uploaded geometry.

  The remaining allocations are Babylon's own render path (`render`, `_bindLight`, `_evaluateActiveMeshes`, ~45 %) and the perf panel's text.
- **Uploads capped at 3 mesh creations per frame.** Chunk latency grows (p50 18 → ~51 ms) in exchange for no burst frames.
- **p99 of 6–15 ms stays flat with content.** These are the presentation stalls already attributed in M1, not page work.

---

## M1: elevation + format freeze (2026-11-06)

| AC | Evidence |
|---|---|
| **Seam test** (16 km, every shared edge post, byte for byte) | `Seams_AreBitIdentical_16km`: **524 160 posts compared, 0 mismatches**. T1 twin on 2 km: 7 280 posts, 0 mismatches |
| **Determinism** (two plans, serial vs parallel) | `Bake_IsDeterministic_…_16km`: SHA-256 of all 4 096 chunks identical serial vs parallel, across two plans |
| **Isolation** (chunk baked alone == chunk from a full bake) | `ChunkBakedAlone_EqualsChunkFromFullBake`: 4 chunks from a fresh plan, byte-identical |
| **Frame** (asymmetric NE peak) | `Frame_NorthEastPeak_…`: an authored peak at (600, −300) is top-right on the map raster and at x > 0, z < 0 in the fine bake; its mirror chunk stays flat |
| Exact land fraction | `Continent_MeetsTheLandFraction`: 0.40 asked, within ±0.03 measured on heights |
| 16 km full bake time | **1.07 s** (Release, 7950X, parallel; the continent plan is 99 ms of it). 86 MiB, 4 096 chunks |
| 64 km headless bake (format proof, D3) | **20.2 s**, 65 536 chunks, 1.38 GiB (continent plan 0.8 s). The format holds; bytes are the cost to watch (M5) |
| Tests | 20 tests (T1 + T2). The full set runs in 2.9 s in Release; the 16 km T2 runs take 0.25 s (seams) and 1 s (determinism) |

**Layer 1 as built:**
- coast = domain-warped fBm minus a radial falloff, thresholded at the exact land-fraction quantile;
- three ridged-noise ranges along seeded polylines;
- hills; authored peaks;
- fine tier = Catmull-Rom of the 32 m raster + facet-detail noise;
- trig-free throughout.

Surfaces are temporary (height/slope bands) until M2's biomes.

**Facet size, for Loïc to pick:** the same camera at 2, 4 and 8 m:
- [img/m1-facets-2m.png](img/m1-facets-2m.png)
- [img/m1-facets-4m.png](img/m1-facets-4m.png)
- [img/m1-facets-8m.png](img/m1-facets-8m.png)

At a 3 km view: 2 m = 1 818 chunks loaded, 119.5 MiB; 4 m = 476 chunks, 34.7 MiB; 8 m = 130 chunks, 11.6 MiB.

**Terrain GPU bytes per chunk per LOD** (4 m facets, 256 m chunks, non-indexed f32 pos + normal + RGBA, with skirts from LOD 1). LOD rings: LOD 0 ≤ 384 m, then the radius doubles per level.

| LOD | Stride | KiB / chunk | Triangles / chunk |
|---|---|---|---|
| 0 | 1 | 960 | 8 192 |
| 1 | 2 | 270 | 2 304 |
| 2 | 4 | 75 | 640 |
| 3 | 8 | 23 | 192 |

That fixes M0's problem: a 3 km view costs **34.9 MiB** (was 124 MiB at 1.5 km without LOD). The indexed path is not needed for terrain.

**Scaling series: view distance** (D17, `tools/perf-trace`):
- headed Chrome on Loïc's machine (RTX 4070 Ti, ANGLE D3D11), vsync on, 8 s per step, 3 s warm-up;
- page CPU = wall time around `streamer.update + scene.render`;
- raw JSON in `TERRA/generated/perf/m1-vd-{ground,air}.json`, not in git.

| Mode | View (m) | Chunks | Draw calls | CPU p50 / p95 / p99 ms | GPU timer p50 / p95 ms ⚠ | Missed vsync | GC in 8 s |
|---|---|---|---|---|---|---|---|
| ground | 500 | 18 | 9 | 0.4 / 0.6 / 6.1 | 0.07 / 1.66 | 6/474 | 10 ev, 4.7 ms |
| ground | 1000 | 64 | 21 | 0.4 / 0.6 / 6.7 | 3.80 / 17.99 | 12/472 | 10 ev, 4.4 ms |
| ground | 1500 | 132 | 37 | 0.6 / 0.9 / 1.4 | 0.11 / 16.59 | 13/470 | 20 ev, 13.2 ms |
| ground | 2000 | 220 | 55 | 0.8 / 1.1 / 5.9 | 16.48 / 16.89 | 15/468 | 14 ev, 5.1 ms |
| ground | 3000 | 476 | 110 | 1.3 / 1.8 / 13.6 | 16.41 / 17.68 | 8/471 | 37 ev, 15.9 ms |
| 300 m | 500 | 18 | 9 | 0.3 / 0.5 / 0.8 | 0.47 / 5.50 | 11/473 | 10 ev, 7.6 ms |
| 300 m | 1000 | 64 | 22 | 0.4 / 0.7 / 7.1 | 1.40 / 16.86 | 10/472 | 12 ev, 4.7 ms |
| 300 m | 1500 | 132 | 38 | 0.6 / 1.0 / 11.0 | 0.42 / 16.69 | 8/470 | 18 ev, 12.3 ms |
| 300 m | 2000 | 220 | 56 | 0.7 / 1.1 / 11.1 | 2.81 / 16.70 | 4/477 | 60 ev, 10.3 ms |
| 300 m | 3000 | 476 | 110 | 1.3 / 4.8 / 14.2 | 0.32 / 16.64 | 8/471 | 38 ev, 8.6 ms |

**Reading:**
- **Page CPU p50** = **~0.35 ms fixed + ~2.0 µs per loaded chunk** (both modes, r² 0.95). Terrain costs ≤ 1.3 ms at 3 km.
- **Missed vsyncs** are flat (4–15 per ~470 frames) and do not scale with content. The slow frames the tool attributes show an idle renderer main thread and `DXGISwapChainImageBacking::Present` 18–43 ms in Chrome's GPU process: presentation, not TERRA (D17's AVATR finding, reproduced).
- **⚠ GPU timer not usable yet.** It is bimodal and not monotonic in content: ground at 2–3 km gives a p50 of 16.4 ms (exactly one vsync period), while 300 m at 3 km, with the same triangle count, gives 0.32 ms. A 4070 Ti does not spend 16 ms on 300 k triangles. The query most likely spans a present wait. This is reported to `mmo-avatr` as a tool/measurement issue; no GPU number here is evidence.
- **p99 tail (6–14 ms) at ≥ 2 km:** frames with GC (3 km: 37–38 events per 8 s, max 6 ms) and streaming mesh uploads. M2 caps uploads per frame and re-measures.

**Format frozen** (schema 1):
- heights f32 per post (world y);
- diagonal bit; hole bit; surface u8;
- water f32 per post + wet bit (section flag, empty when dry);
- asset list;
- 20 B instances.

All of mmo-main's review changes 1–3 are representable without a schema change.

---

## M0: skeleton (2026-11-06)

| AC | Evidence |
|---|---|
| `dotnet build` + `npm run build` clean | `Terra.slnx` builds with 0 warnings; `web` typecheck and Vite build clean. 13 T1 tests pass in 37 ms |
| 16 km of flat chunks streaming around a fly camera | [img/m0-flat-chunks.png](img/m0-flat-chunks.png). Teleport (0, 0) → (6000, −6000): all 132 old chunks unloaded, 137 new ones loaded in **0.47 s** |
| Perf panel shows every field | fps, frame ms p50/p95/p99, draw calls, active meshes, triangles, instances, chunks (loaded/in flight/queued), chunk load p50/p95, GPU bytes, JS heap, view distance, camera |
| A shared URL restores seed, params and camera | `?seed=42&p=…(8 km, 8 m, 32 cells)&cam=1234.5,77,−321,−0.2,0.7&vd=2048` → exact camera, params, panel values and view distance |

**First numbers.** These are flat terrain only, 1 500 m view distance, measured in Playwright Chromium on the dev box. They are not yet Loïc-GPU numbers.

| Measure | Value |
|---|---|
| CLI full bake, 16 km flat (4 096 chunks, parallel) | 1.0 s, 86 MiB |
| Host bake per chunk (flat) | ~2 ms |
| Chunk load latency (request → first frame) | p50 18 ms, p95 24–48 ms |
| Loaded / drawn | 132 chunks loaded, 38 drawn (frustum), 38 draw calls |
| Terrain GPU (non-indexed, f32 pos + normal + RGBA) | **123.8 MiB** for 132 chunks ≈ 0.94 MiB per chunk |

**Findings**
- **Non-indexed GPU memory is too heavy:** 0.94 MiB per LOD0 chunk. M1 adds LOD rings. If the 1.5–3 km view still costs more than ~150 MiB, it switches to the indexed path (posts + derivative normals + cell-colour texture), as README §5.2 planned.
- **D12 winding: a finding for RENDR.** A Babylon 9.26 right-handed scene **culls** triangles listed counter-clockwise seen from their normal side. Hand-built terrain is emitted in reverse order to be visible. This was measured: invisible with culling, visible without. The same check applies to any hand-built geometry.
- **Babylon non-indexed meshes need `mesh.isUnIndexed = true`.** Without it, draw calls are issued but nothing is drawn.
- **Right-handed camera:** yaw 0 faces −Z (north, D16), and negative pitch looks down.
