# TERRA — prototype report

**Owner:** `mmo-terra`. Evidence for [README §7](README.md#7-milestones), filled in milestone by milestone.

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

**Perf:** no gate series this milestone. mmo-main postponed perf window #2 (GPU back to Loïc, perf-trace preflight being fixed). Same-condition note only: the editor at 2.5 km shows 103 draw calls, i.e. terrain chunks + 1 road ribbon + 4 POI marker meshes (thin instances, flat in POI count). Draws and state changes vs view distance will be measured with `--state-pass` in the next window.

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
