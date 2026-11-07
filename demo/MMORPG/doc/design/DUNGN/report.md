# DUNGN — prototype report

**Owner:** `mmo-dungn` — [session](https://claude.ai/code/session_01UCUesvRrAUdaERQwoKWDFo)
**Date:** 2026-11-06
**Status:** M0–M5 done; verdict in §7.

> Question ([prototypes.md §3](../0MAIN/prototypes.md)): can the Dungeon Pack (283 pieces, 4 m grid) be assembled
> procedurally into varied, coherent, walkable dungeons with no visual gaps? Design: [README.md](README.md).
> This report collects the evidence as it lands; the verdict is written at M5.

---

## 1. The kit as DUNGN sees it (catalogue 14–16, A3 tile block)

`dungn kit --catalogue <dir|url>` lists, per theme and slot, every piece DUNGN can place. Summary:

| Slot | keep | mine (extra) | quarters |
|---|---|---|---|
| Cell floor (1 cell) | `floor_tile_large` (+ rocks) | `floor_dirt_large` (+ rocky) | `floor_wood_large` (+ dark) |
| Wall, full / half | `wall`, `wall_half`, `wall_half_endcap` + 11 deco variants (inset, shelves, pillar, closed window) | `wall_scaffold` variants | as keep |
| Door / gate / window / arch | `wall_doorway` / `wall_gated` / 3 windows / `wall_arched` | scaffold doorway, window, open arch | as keep |
| Secret (wall-looking) | `wall_cracked` | | |
| Joints (corner / T / cross) | `wall_corner`, `wall_corner_gated`, `wall_tsplit`, `wall_crossing` | `wall_corner_scaffold` | as keep |
| Free pillar (vertex) | `pillar`, `pillar_decorated` | | |
| Stairs (one cell, one level) | `stairs_narrow` | | |

Choices DUNGN made on top of A3 (all in `CatalogueTileSource`):
- Canonical pieces carry the look (weight 1), variants season it (0.3, broken / decorated 0.1); floor variants 0.08,
  because a variant floor covers a whole 4 m cell and rocks everywhere read as strewn.
- `*_sloped` walls are excluded: their sloped tops do not match the flat-topped kit around them.
- Stairs: only one-cell-wide ramps (`stairs_narrow`). `stairs` / `stairs_long` / `stairs_wide` have rails reaching into
  the side walls (`side_overlap_m` > 0); `stairs_modular_center` is 2 m wide and needs its side pieces (a composite
  DUNGN does not assemble yet).

## 2. Room shapes and the kit

- Templates: rectangle, L, T, cross, pillared hall (a ≥ 5 × 5 rectangle with free-standing pillars on interior
  vertices two cells in). All are polyominoes on the 4 m grid, built from the same edge / vertex pieces, so the kit
  covers them — and the coverage check (every slot has a matching tile, `placement-gap` otherwise) proves it on every
  seed.
- **Octagon / circular rooms: dropped.** Catalogue query (16): the 108 tile pieces use exactly four half-edge
  directions (`±x`, `±z`); no 45° wall exists. The only "diagonal" id, `floor_foundation_diagonal_corner`, is a raised
  floor corner, not a wall. Diagonal walls are a kit gap (§5).
- Room-shape histogram, 1 000 seeds per preset (placeholder run, layout identical with the kit):

| Preset | rect | L | T | cross | hall | corridor | stair | pillars |
|---|---|---|---|---|---|---|---|---|
| small | 5 710 | 542 | 431 | 380 | 539 | 5 161 | — | 2 156 |
| medium | 12 259 | 1 687 | 1 278 | 831 | 524 | 12 454 | 1 020 | 2 096 |
| large | 21 220 | 3 358 | 2 466 | 1 500 | 551 | 22 954 | 2 990 | 2 204 |

  (Corridors include the graph's corridor rooms and the connecting corridors the layout adds.)

## 3. Checks on the real kit (M3)

`dungn batch --tiles kit` (the latest published catalogue at run time, ≥ 18; a bundle pins the version it used),
**1 000 seeds × small / medium / large × keep / mine / quarters = 9 000
dungeons: 0 failing** (after the M3 follow-up below; catalogue 19 pinned). Every check is 0 across all 9 000: layout
failures, connector mismatches, slot overlaps, gaps (half-edges, cells, joints, pillars), placement gaps (unbuildable
slots), walk / door / pocket / marker / link failures, dressing failures, AABB overlaps.

| Preset | rooms | attempts avg | loops dropped | gen p50 / p95 / max (ms, keep) | arch / window per 1 000 |
|---|---|---|---|---|---|
| small | 5–21 | 1.02 | 0.0 % | 3.5 / 10.4 / 52.1 | 959 / 145 |
| medium | 19–42 | 1.29 | 3.7 % | 9.4 / 24.6 / 62.1 | 948 / 561 |
| large | 37–76 | 1.85 | 7.7 % | 19.5 / 38.9 / 70.7 | 1 030 / 1 073 |

(Windows at the default chance 0.5. At 1.0 (keep): 300 / 1 161 / 2 209 windows, also 0 failing. Timings from a machine
shared with other sessions' builds; the clean series is M5's `gen`.)

M3 follow-up (Loïc and `mmo-main`, both approved):
- **Layout retry.** When a layout seed fails all 30 attempts, the next deterministic layout seed (same graph) starts
  over, for up to 4 rounds. Round 0 keeps the historical stream, so every dungeon that laid out before is byte-identical.
  Large seed 558 (the one failure out of 9 000) now lays out on a later layout seed.
- **Arches.** A plain door between a pillared hall and a corridor becomes `wall_arched`.
- **Windows.** Two touching spaces with no opening between them get a window (see-through, not passable). Spaces are
  room–room or room–corridor (Loïc's second call), never corridor–corridor. Stair rooms and secret rooms never take
  windows, since a window would give a secret away. The chance is a generation parameter, `windows` (default 0.5,
  range 0–1, in the viewer's panel); it never changes the placed rooms or the other openings. A window edge needs a
  straight wall through both end vertices, because an opening is a full-edge piece and never part of a joint.
- Checks: the walk grid blocks windows (`IsPassage` excludes them). `door-blocked` now checks passages only, since a
  window is never walked through.
- Tests:
  - a window does not connect two rooms, where a door does;
  - arches and windows follow these rules over 200 large seeds, and both occur, room–corridor windows included (the
    rules are not vacuous);
  - `windows = 0` gives no window, and the chance never changes the rooms or the other openings;
  - seed 558 needs and gets a second layout seed.
- Close-ups: `img/m3-joint-arch.png`, `img/m3-joint-window.png`.

(One run each on the dev box, checks included: not D17 evidence; the series is M5.)

`KitTests` (T2), on the kit read through ASSET's C# reader from `ASSET/build/assets`:
- placeholder covers equal the catalogue's, piece by piece;
- every slot the generator can ask for has a kit piece in every theme, half walls and 2-, 3- and 4-arm joints included;
- 20 seeds × 3 presets on the kit pass every check;
- the AABB check flags a stair whose anchor offset is applied twice.

Whole suite: 89 / 89 green.

What the real geometry taught the checks:
- **AABB overlap (§3.4) needed a layer rule.** One AABB per piece cannot describe an L- or T-shaped joint: its box
  also covers the floor square between the arms, so comparing joints with floors flagged every corner (≈ 1 000 false
  hits per 50 seeds). Decorated walls (`wall_pillar` 1.5 m deep, `wall_shelves` 1.37 m, `wall_cracked` 1.26 m) have
  their bulge mid-edge but an AABB spanning the whole length, which flagged perpendicular junctions. The check now
  compares cells with cells and edge pieces of the same axis; joints and pillars are validated exactly by the
  half-edge / vertex rules. It still catches what it is for: a wrong anchor or offset (a stair off by 2 m overlaps the
  next floor).
- **…and a stair spans two levels.** Its top meets the upper landing, so pairing pieces per level missed exactly the
  overlap a misplaced stair makes (the non-vacuous test caught it). Pieces are now paired per column; the vertical test
  separates levels.
- **Float32 tolerance in the dressing check.** A keg's 2.0 m footprint fills exactly 4 walk cells; float32 positions
  (~4 µm error at 100 m) made the independent check see a spill into a wall cell. Tolerance is now 1 mm.

## 4. Rendering the kit (viewer)

- GLBs load through ASSET's TS reader by catalogue version (pinned to the bundle's). Each asset is merged into one
  template mesh; every template shares ONE material — the pack's atlas (D21: one program, one texture). Measured on
  medium seed 4: 40 draw calls for 619 instances; large seed 7: 18 draw calls (level 0 framed) for 1 047 instances.
  Page CPU p50 ≈ 0.6 ms (single points, not D17 evidence — the series is M5).
- The pack's atlas material is non-metallic (metallic 0, roughness 0.45): no environment probe is needed.
- Two Babylon 9.26 pitfalls found and fixed (reported to `mmo-main` for the other sessions):
  1. A thin-instanced mesh keeps its template's bounding box unless `thinInstanceRefreshBoundingInfo()` is called:
     meshes were culled whenever their template origin was off-screen.
  2. `clone()` shares geometry and `thinInstanceSetBuffer('matrix')` stores the matrices on the geometry: the per-level
     clones of one asset all drew with the last level's buffer (pieces at another level's positions, nothing locally).
     Fix: `makeGeometryUnique()` per clone. Proven by A/B: a plain clone rendered at the spot where its thin-instanced
     twin was invisible, with floating origin, back-face culling and frustum culling ruled out one by one.
- Joint close-ups: `img/m3-joints-sheet.png` — corner, T, cross, half wall, pillar, decorated pillar, door, gate, secret,
  arch, window, stairs. Every junction meets with no visible gap. The stair tile is third person, walker on the ramp,
  with the level above cut away: the ramp runs in a walled shaft with a doorway at each end, so an over-the-shoulder
  view cannot see both ends otherwise. In that cut view the top tread z-fights with the top of the shaft's end wall
  (coplanar at the storey height); uncut, the landing floor (5 cm higher) covers both.
- Doors: `wall_doorway`'s GLB carries its leaf as a separate node (`wall_doorway_door`), closed. Merged as authored,
  every passable door rendered shut; the viewer now swings the leaf 90° open about its hinge (`?doors=closed` keeps
  the GLB look). `wall_gated` is one mesh with a lowered portcullis, which suits locks (closed until the key).
- Walk views (README §6.2): first and third person on the walk grid (0.35 m body), ramps climb, levels change only where
  a stair joins them — driven up and down every stair of large seed 7 by script. The third-person boom stops at walls and
  doorways and stays under the next level's floor (flatter pitch first, then shorter boom).

## 5. Missing pieces (kit gaps) — first list

| Gap | Effect today | Priority | Proposed builder script (`mm.*`) |
|---|---|---|---|
| Gate open state | A lock's portcullis is baked into `wall_gated` (one mesh): it cannot be shown raised once unlocked | Medium | split the portcullis into its own node, as `wall_doorway` does with its leaf |
| Secret door | A plain `wall_cracked` marks the passage | Medium | a wall variant with a pivot panel, same covers as `wall` |
| Diagonal (45°) walls | No octagon / round rooms | Low | 45° wall + 135° joint pieces |
| Cave walls | No cave theme (dirt floors + rocks only) | Medium | rock wall set on the same half-edge grid |
| Crypt furniture (coffin, sarcophagus, altar) | No crypt theme | Medium | prop set, `theme:crypt` |
| Ceiling variants | One `ceiling_tile` | Low | ceiling with beams, broken ceiling |
| Pit / chasm edge | No hazard cells | Low | floor-edge pieces on the cell grid |
| Mine theme lacks banners, beds, bookcases, tables | Mine rooms of those roles get fewer props | Low | tag existing props `theme:mine` where they fit |
| Composite modular stairs | Only `stairs_narrow` is used | Low | DUNGN-side: assemble modular left / centre / right |

### 5.1 Catalogue 44 (rev 35): stair corrections and colliders (2026-11-07)

**Stairs.** Catalogue 44 corrects four stair `walk` blocks:
- `stairs_walled` (0 → 4) still carries `side_overlap_m` 0.5, so it stays excluded.
- `stairs_wood_decorated` is a `free` piece, never a DUNGN slot.
- `stairs_wall_left` / `stairs_wall_right` now climb along ∓x with their connectors on ±x. They passed DUNGN's
  footprint / width filter, so on catalogue 44 they would have been placed a quarter turn wrong.
- The filter now requires `walk.axis = -z` and `from 0 → to level_m`: the convention TilePlacer's stair rotation and
  the walk grid assume.
- No generated dungeon ever used them: catalogues 19–43 select only `stairs_narrow`; every M3 / M5 run pinned 19.
- Regression test `EveryPlaceableStair_ClimbsMinusZ_OneLevel` reads the descriptors of every placeable stair on the
  latest catalogue.
- Re-validated: 1 000 seeds × 3 presets × 3 themes on catalogue 44 give 0 failing, layout and walk reachability
  included. 96 / 96 tests.

**Colliders vs walk grid** (gap study, not MOTOR): `walk.bin` is derived from DUNGN's own layout semantics (cells,
a fixed 0.5 m wall strip, a fixed opening width, linear ramps, prop footprints). It does not read asset colliders. The
study took catalogue-44 colliders of 5 generated dungeons (small 2, medium 4 and 8, large 7 and 3) and rasterised them
on `walk.bin`'s 0.5 m grid with the §5.6 contract:
- a floor surface within 0.2 m of the cell's height (0.35 m on ramps);
- no wall / obstacle box in the body band [floor + 0.25 m step, floor + 2.2 m].

| Finding | Cells | Side | What it means |
|---|---|---|---|
| Agree | 57 371 of 62 725 walkable (91.5 %) | — | — |
| `floor_tile_large_rocks`: rocks are `wall` boxes | 753 | DUNGN | `walk.bin` walks through rocks MOTOR blocks. Treat the rocks variant's colliders as obstacles, or drop it from floors |
| ~~`floor_tile_large_rocks`: no collider at all~~ | ~~2 723~~ | ~~ASSET~~ | **Withdrawn: a DUNGN sampling artefact.** The tile's floor boxes sit on ASSET's 0.25 m raster, so their seams fall exactly on 0.5 m walk-cell centres, and a strict inside test reads every seam as a hole. With an inclusive test: 0 cells |
| Deep decorated walls bulge past the 0.5 m strip | `wall_shelves` 178, `wall_pillar` 86, `wall_cracked` 62 | DUNGN | the strip depth is fixed; it should come from the piece's wall colliders |
| `wall_arched` jambs inside the opening strip | 24 | DUNGN | the arch's clear width is narrower than the fixed 2 m opening |
| Door / portcullis colliders | 1 420 | contract | expected (closed by default). The bundle must map each door collider to its door record (edge slot → door id, lock id) so whoever owns interactables opens it |
| Dressing props have no colliders | 767 props, 2 532 cells | ASSET | `walk.bin` blocks them by footprint; MOTOR would walk through barrels, crates and beds (§5.6: dressing has none yet) |
| Ramp heights off by more than 0.35 m | 108 stair cells | DUNGN | `walk.bin` ramps rise linearly over the cell; the ramp collider runs through the nosings and starts one riser early. Take ramp heights from the ramp collider |

How the walk check consumes colliders like MOTOR (gaps, no MOTOR built):
1. Build a collider-derived walk raster from the placed pieces' `colliders` (§5.6 contract, explicit step and body
   height).
2. Make it the source of `walk.bin`'s blocking and heights, with DUNGN's layout raster kept as the independent check
   against it.
3. Keep `door` colliders as their own layer, keyed to door records.

## 6. M5 series

`DUNGN/perf/m5.sh window` runs inside a D22 window, capped at 10 minutes. `DUNGN/perf/m5.sh gen` runs outside
windows, after a calm-CPU check (≤ 15 %, recorded in `gen.machine.json`).
- The browser series run against the production viewer (`vite preview`, 5321) and a Release host pinned to one
  catalogue (`--CatalogueVersion 19`), with results in `DUNGN/generated/m5/`.
- They use perf-trace at 1920×1080, headed, 4 s windows after 2 s warm-up. The GPU pass (vsync off, `perfGpu=1`) runs
  only where GPU cost is the question; the state pass (`perfState=1`) only for merged vs instanced.
- Each step records the bundle, the catalogue and the walker position.

| Series | Varies | Fixed | Passes |
|---|---|---|---|
| gen (CLI, outside windows) | seed (300 × 3 presets, median of 5 runs per seed) | catalogue 19, keep | ms vs rooms / pieces / attempts (`batch --reps --out`) |
| walk-fp | size: small / medium / large, seed 7 | scripted walk from the entrance, 8 lights | gate |
| walk-tp | same sizes | same | gate |
| lights | 0 / 8 / 16 lights | large seed 7, first person standing at the entrance | gate + GPU |
| merge0 / merge1 | thin instances vs structure merged per level | large seed 7, whole dungeon framed (all levels in view) | gate + GPU + state |

**gen: done** (2026-11-06, outside a window; CPU 8 % before, 19 % after because another session started; Release
build; catalogue 19; median of 5 runs per seed; `generated/m5/gen.json`):

| Preset | rooms | gen p50 / p95 / max (ms) |
|---|---|---|
| small | 7–21 | 1.32 / 3.90 / 14.7 |
| medium | 20–41 | 2.45 / 4.66 / 8.1 |
| large | 41–74 | 5.47 / 10.1 / 20.1 |

- **Fit:** on first-attempt runs (729 of 900), time ≈ 0.49 ms + 82 µs per room (R² 0.55), or 0.20 ms + 5.3 µs per
  structure piece (R² 0.60).
- **Retries** cost more than size does: median 2.4 / 4.5 / 5.7 / 8.6 ms at 1 / 2 / 3 / ≥ 4 attempts. A large dungeon
  averages 1.88 attempts.
- **Scatter:** R² stays near 0.6 even on medians. At a given room count, time varies with the routing work (loop
  corridors via A*, candidate positions), which room count does not capture.
- **Bottom line:** generation costs single-digit milliseconds even for the largest preset, about 1 % of a 2 s
  load-screen budget.

**Browser series: done.** Perf window #4 (2026-11-06), 179 s, perf-trace 0.6.7. Preflight idle on all five runs
(CPU 6–10 %, GPU 1–7 %); 1920×1080 at DPR 1; NVIDIA through ANGLE / D3D11; catalogue 19 on every step. Every GPU step
is reliable. Page CPU is per frame, 240 frames per step; GPU comes from the vsync-off pass.

Data:
- `DUNGN/generated/m5/merge0.json` and `merge1.json` (copies in `window4/`).
- The window's `walk-fp` and `walk-tp` files were overwritten after the window. While testing the review's fix for
  m5.sh's flag validation, a mistyped flag ran the old script's real pass. The numbers below were read from the
  window's files before that.
- The overwriting run's files are kept as `*-offwindow-2026-11-06T2256.json`. They are not evidence.

After the code review, the viewer's measured bracket no longer contains the perf panel's own refresh (4 Hz text update)
or per-frame allocations, and light assignment is allocation-free. That affects any later run (the light re-run), not
these numbers, whose p50 the panel could not move.

| Series | Step | Instances / triangles | CPU p50 / p95 / p99 (ms) | GPU p50 (ms) | Missed vsync |
|---|---|---|---|---|---|
| walk-fp | small / medium / large | 289 / 519 / 1 036 · 110 k / 208 k / 399 k | 0.4/0.7/6.5 · 0.4/0.7/12.6 · 0.5/5.1/7.1 | — | 4 · 1 · 1 |
| walk-tp | small / medium / large | same | 0.5/5.3/10.4 · 0.4/0.7/6.3 · 0.5/1.5/12.1 | — | 2 · 2 · 0 |
| lights | 0 / 8 / 16 (large) | 1 036 · 399 k | 0.6/6.1 · 0.6/5.2 · 0.5/5.6 | 0.13 · 0.33 · 0.33 | 1 · 0 · 0 |
| merge0 (instanced) | large, all in view | 1 036 · 399 k | 0.8 / 6.2 / 11.4 | 0.142 | 1 |
| merge1 (merged) ⚠ | large, all in view | 1 036 · 399 k | ~~0.5 / 5.5 / 9.9~~ | ~~0.102~~ | 0 |

State pass (large, whole dungeon):

| Arm | Draws | Instanced draws / instances | Program switches | VAO binds | Uniform uploads |
|---|---|---|---|---|---|
| instanced | 88 | 88 / 1 036 | 10 | 89 | 88 |
| merged | 34 | 34 / 203 | 6 | 35 | 34 |

**Results:**
- **Size does not move page CPU.** First-person p50 goes 0.4 → 0.5 ms over 3.6× the instances and triangles. The fit is
  0.33 ms + 0.05 ms per size step. Third person is flat at 0.4–0.5 ms.
- **D21 holds.** Draws scale with distinct assets × levels, not instances: 88 draws for 1 036 instances. Merging the
  static structure per level cuts draws by 61 % (88 → 34) and program switches 10 → 6. Both arms are far below budget.
- ⚠ **The merged arm's GPU and CPU numbers are invalid.** The merged meshes had the wrong side orientation: a new
  Mesh defaults to the opposite winding from the glTF templates (CCW in the right-handed scene). So floors were not
  drawn and walls showed their back faces, which made less fragment work and biased GPU and CPU low. Draw and state
  counts are unaffected (the same draws were issued). Found and fixed by the parity check below.
- **Re-measured** (window #6, 2026-11-06, both arms on the same post-review build; idle preflights, CPU 8.4 % / 8.8 %;
  catalogue 19; 8 lights):

  | Arm | Draws | Program switches | GPU p50 / p95 (ms) | CPU p50 / p95 / p99 (ms) | Missed vsync |
  |---|---|---|---|---|---|
  | instanced | 88 | 10 | 0.145 / 0.272 | 0.9 / 6.8 / 12.7 | 4 / 240 |
  | merged | 34 | 6 | 0.121 / 0.143 | 0.6 / 1.0 / 12.9 | 2 / 240 |

  Merged gives −61 % draws, −17 % GPU p50 and −0.3 ms CPU p50, at pixel parity. The invalid run's −28 % GPU was about
  11 points of missing floors. Data: `generated/m5/merge0.json`, `merge1.json` (window #4's files are kept in
  `window4/` for their counts only).
- **Parity check** (`DUNGN/perf/parity.mjs` + `parity_diff.py`; data in `generated/parity/`; the same views with
  `?merge=0` and `?merge=1`):
  - small / medium / large × orbit (whole dungeon) / first / third person;
  - triangles and instances identical in every case;
  - at most 0.006 % of pixels differ by more than 8 levels and none by more than 32 (float32 baking vs instance
    matrices);
  - draws 31 → 10, 40 → 21 and 88 → 34 in orbit; 47 → 14 in first person on large.

**Settled points:**
1. **The lights plateau is a measurement bug.** `LightPool.setCount` raised `maxSimultaneousLights` only on
   `StandardMaterial`. The kit's shared material is the glTF `PBRMaterial`, which keeps Babylon's default of 4. So the
   8- and 16-light steps really rendered **4 lights**, hence the identical 0.33 ms. The 0-light step rendered 0 and the
   2 ambients. Fixed: every material that exposes `maxSimultaneousLights` gets the pool size plus the 2 ambients, and
   the probe reports `lightCap`, verified at 18 with 16 lights. What stands: 4 point lights cost about 0.2 ms of GPU
   and no measurable CPU.

   **Re-run** (lights mini-window, 2026-11-06, 53 s, cap fixed and verified per step):
   - Preflight CPU was 17.7 % (`idle: false`, threshold 15 %); GPU 2.9 %.
   - Large dungeon, first person, fixed view; `generated/m5/lights.json`.

   | Lights | Material cap | CPU p50 / p95 / p99 (ms) | GPU p50 / p95 (ms) |
   |---|---|---|---|
   | 0 | 2 | 0.8 / 5.0 / 12.6 | 0.131 / 0.147 |
   | 8 | 10 | 0.7 / 1.2 / 12.2 | 0.335 / 0.350 |
   | 16 | 18 | 2.7 / 8.8 / 14.7 | 0.450 / 0.864 |

   - GPU ≈ 0.146 ms + 0.020 ms per light (R² 0.975).
   - Up to 8 lights is free on CPU. At 16, CPU p50 rises to 2.7 ms (Babylon's per-material light uniforms and blocks),
     a cost the GPU barely shows. The preflight was not idle; not re-run, because the budget is 8 (`mmo-main`, Loïc).
2. **The content-independent tail is not the dungeon.** p95 and p99 of 5–12 ms appear in every series, at every size,
   with 0 or 16 lights, instanced or merged. Attribution:
   - The gating pass's slow frames are not GC (0 of 75 overlap one), and most show no long main-thread or GPU-process
     task.
   - Per-frame probes outside the window (diagnosis, not evidence) show one frame every ~36 frames (~0.6 s) costing
     6–20 ms of page CPU, at the same period on the small and large dungeon.
   - A fixed synthetic JS workload timed in the same frames does not spike (2 of 597), so the thread is not preempted.
   - JS heap drops do not coincide with the spikes (1 of 33), so it is not GC.
   - Splitting the frame: every stage slows together, mostly draw submission (`_renderForCamera` 8.9 vs 0.63 ms). No
     synchronous GL call (`getParameter`, `getError`, `readPixels`, sync objects…) occurs in either kind of frame.
   - That signature is the WebGL command stream stalling on Chrome's GPU process every ~0.6 s: back-pressure from the
     presentation side, the same family as D17's Present finding. It does not scale with content, so it is not counted
     against the dungeon.
   - Because the spikes run at about 2.8 % of frames, p95 flips between ~1 ms and ~5 ms depending on the run. **p50
     and p99 are the stable statistics here, not p95.**

## 7. Verdict

**Yes: the Dungeon Pack assembles procedurally into varied, coherent, walkable dungeons with no visual gaps,** at a
cost that leaves the frame and the load screen almost untouched.
- **Coherent, no gaps.** 9 000 kit dungeons (3 sizes × 3 themes × 1 000 seeds, catalogue 19) pass every independent
  check: connectors, slot overlaps, half-edge, joint and pillar coverage, unbuildable slots, AABB overlap (cross-level),
  dressing clearance. The 12 joint cases are shown close up (`img/m3-joints-sheet.png`).
- **Walkable.** The walk-grid flood from the entrance reaches every room and marker, with keys, through doors, arches,
  gates and stairs. Windows stay non-passable. The first- and third-person walk drives up and down every stair.
- **Varied.** Rectangles, L, T, cross and pillared halls (histogram §2); 3 themes; doors, gates, secrets, arches and
  windows; 5–76 rooms on 1–3 levels; compactness from loose to tight.
- **Cheap.**
  - Generation is 5.5 ms median for the largest preset (§6, `gen`).
  - Rendering costs 0.4–0.8 ms of page CPU p50 and 0.10–0.33 ms of GPU for the largest dungeon, with draws flat in
    instance count.
- **Where the pack runs out:** the kit gaps in §5. Doors open (the leaf exists), but locked gates cannot be shown raised.
  There are no diagonal walls, no cave or crypt sets, and only one stair width is safe without composites.

Decisions this evidence supports:
- **Static structure merged per level (or per chunk) at load, props instanced.** This is now the viewer's default path
  (`?merge=0` for thin instances), pixel-identical to instancing: −61 % draws, −17 % GPU, −0.3 ms CPU p50 (§6).
  Instancing stays the right default for anything that moves or streams.
- **Corridor router: keep A\*.** The whole layout stage, A\* included, is a minor share of generation (0.41 of 3.2 ms
  on small in the M3 batch's stage means; generation is 5.5 ms even on large). It closes 91–100 % of loops (large
  drops 7.7–9 %). A cheaper router buys nothing visible.
- **Lights: budget 8 point lights near the camera.** That costs about 0.2 ms of GPU and no CPU. 16 lights doubles
  nothing on the GPU (0.45 ms), but costs about 2 ms of CPU p50.

Open points:
- The environment tail (point 2 above) belongs to the browser and GPU process. Worth a D17 note: gate on p50 / p99 with
  slow-frame attribution, not on p95 alone.

### 5.2 S2: collider walk raster (catalogue 47, 2026-11-07)

Built: `Walk/ColliderRaster.cs`, following ASSET §5.6:
- floors are box tops or ramps, sampled inclusively at box seams;
- wall / obstacle boxes block inside [floor + 0.25 m step, floor + 2.2 m];
- door colliders and a secret edge's wall form their own openable layer;
- links keep only the cells the geometry leaves walkable;
- props block by their colliders (`blocking: false` = walk-through), falling back to the footprint without data.

Every door / gate / secret record carries its openable boxes. Cross-check: the share of the layout raster's walkable
cells whose walkability differs (`WalkDisagreement`), kit p95 3.2 % / max 3.35 %, placeholders max 0.39 %, tested ≤ 4 %
/ ≤ 1 %. Validation on catalogue 47: 9 000 kit dungeons, 0 failing.

**Why `walk.bin` stays on the layout raster for now** (switch `ColliderWalkIsSource`): with colliders as source, 108 of
120 kit dungeons fail. Every blocked door comes from one of three kit points:

| Point | Doors blocked (120 dungeons) | Status |
|---|---|---|
| `wall_gated`: 0.376 m threshold rail across the opening, above the 0.25 m step | 114 | asked ASSET: rail as `floor`, or a MOTOR step of ~0.4 m |
| `wall_arched`: 0.5 m sill and stepped boxes up to 2 m in the opening; not passable | 31 | asked ASSET whether its `opening: arch` tag is right; otherwise arches revert to doors (or `wall_open_scaffold`, mine) |
| Doorway lintel over a stair's first tread (the ramp starts under the door): ~1.7 m headroom for a 2.2 m body | 11 | DUNGN fix proposed: no door piece at a stair's foot (open edge) |

**Resolved (catalogue 50, generator 0.5.0): `walk.bin` now comes from the collider raster.**
- **Gate sills:** ASSET rev 40–41 classifies them as `floor` steps ≤ 0.4 m (§5.6 exception). Rev 40 briefly filled
  `wall_gated`'s opening; fixed in 41, with a publish gate that probes every opening.
- **`wall_arched`:** a blind arch (solid wall, no `opening`). Arches fall back to doors in themes without an open arch
  piece; the mine keeps `wall_open_scaffold`, which may face either room.
- **Stair feet:** a stair's lower room is the ramp plus a landing cell, and the door sits on the landing's far edge
  (never over the first tread). The layout always fits it or retries, so open-edge fallbacks are 0 by construction.
- **Step rule in the reachability flood** (before, it ignored heights): neighbours connect within 0.25 m, within
  0.4 m at a door / gate sill, or along a ramp surface. A cell standing on a ramp collider is a stair cell, also where
  the ramp reaches past its stair cell (one riser before the piece).
- **Validation:** 9 000 kit + 3 000 placeholder dungeons, 0 failing. Collider-vs-layout disagreement held under 4 %
  (kit) / 1 % (placeholders) by tests.
