# ASSET — tree impostors (proposal)

**Date:** 2026-11-06 · **Status:** Proposal to `mmo-main` / `mmo-terra` / RENDR before building · **Owner:** `mmo-asset`
**Why:** [04-lods.md](04-lods.md): 93 % of visible trees are beyond LOD2's 268 m; drawn as meshes they cost ~7 M
triangles for 50 k trees, as 2-triangle impostors ~1.4 M.

## What an impostor is here

A camera-facing quad per tree instance, textured with a pre-rendered view of the tree picked by the direction the
camera sees it from. Far trees are 5–20 px tall (a 5 m tree at 268 m ≈ 17 px), so the views are small.

## Proposed shape

| Choice | Proposal | Why |
|---|---|---|
| Views | **8 yaws × 2 elevations (0°, 40°) + 1 top = 17 views**, blended between the two nearest yaws | Ground view (walking) and TERRA's 300 m flyover; the top view for steep looks down. Full octahedral (64 views) is 4× the texels for little gain at ≤ 20 px |
| View size | **64 × 64 px** (one tree per atlas page cell) | 3× the largest on-screen size at the switch distance; mips cover the rest |
| Channels | **Albedo + alpha** and **normal (view-space XY)**, two atlases | The day-night sky (RENDR) relights them like the meshes; baked lighting would be wrong at dusk |
| Atlas | Per asset, 6 × 3 grid of 64 px = **384 × 192**, KTX2 UASTC (D14) | One file pair per asset; the 8 colour variants differ in texels only |
| Renderer | **Headless Blender** (orthographic camera, emission-only albedo pass + normal pass), a re-runnable script (SWG way) | The pipeline's renderer; deterministic; no GPU-only Babylon dependency in the build |
| Placement | Quad centred on the tree's bounds centre, sized to its bounds; ground anchor kept so it does not float | Matches LOD2's silhouette at the switch |
| Switch | Last entry of `render.lods`: `{node: null, kind: "impostor", error_m}`; `error_m` = the measured silhouette error vs LOD2, so the same pixel rule applies | One selection rule for meshes and impostor (`lodLevels` / `lodIndex`) |

Descriptor addition (curated trees only):

```json
"impostor": { "albedo": "<id>_imp_albedo-<rev>.ktx2", "normal": "<id>_imp_normal-<rev>.ktx2",
              "grid": [6, 3], "view_px": 64, "yaws": 8, "elevations_deg": [0, 40], "top": true,
              "size_m": [w, h], "center": [x, y, z] }
```

Reader: `lodLevels` returns the impostor as its last level, with a ready quad mesh and a `ShaderMaterial` (view pick
+ yaw blend + normal relight) usable with thin instances. The shader is a reference implementation in the reader; RENDR
may replace it.

Cost: 208 trees × 2 atlases × ~15 KB (KTX2) ≈ 6 MB published; per drawn tree 2 triangles, two texture fetches.

## Open for confirmation

1. 17 views (8 yaw × 2 elevations + top) vs full octahedral (64).
2. Relit (albedo + normal) vs baked lighting (one atlas, half the bytes, wrong under day-night).
3. RENDR ownership of the impostor shader: reference in the ASSET reader now, RENDR takes it over.

## Decisions (mmo-main, 2026-11-06)

17 views with yaw blending; relit (albedo + normal); the reference shader lives in the ASSET reader until RENDR owns it.

## Outcome (format revision 5, catalogue 10)

- **Built:** 208 trees by `asset impostors` (headless Blender 5.2, `scripts/imp_render.py`: Workbench flat-texture
  albedo + Cycles camera-space normal override, 17 views × 64 px, grid 8 × 3), 2 min for all, cached by input digest.
  Normal atlas per model (32), verified identical across the 8 colour variants; albedo per asset (208).
- **Alpha mips (requirement 1):** colour dilated into transparent texels, alpha-weighted box filter, alpha scaled per
  view cell to keep level 0's coverage (`scripts/impostor.py`). tree_1_a, view (0,0): coverage 0.20 / 0.20 / 0.20 /
  0.20 / 0.25 / 0.25 over levels 0–5 preserved, versus 0.20 → 0 at level 5 with plain averaging (the tree vanishes).
- **Shadows (requirement 2):** impostors cast **no shadows**: the reference material is not in any shadow generator
  (Babylon would need a dedicated depth shader under its ShadowDepthWrapper rule). For the prototype, tree shadows
  end at the impostor switch distance (~390 m for tree_1_a at 1 px, 1080 p).
- **Pop at the switch (requirement 3),** LOD2 versus impostor, same camera, elevation 5°, tree_1_a, measured from
  canvas pixels (`viewer/impostor-trial.html`, `__compare`):

| Distance | Silhouette IoU | Height px (mesh / imp) | Mean RGB mesh / impostor |
|---:|---:|---|---|
| 50 m | 0.95 | 122 / 123 | 84/120/53 · 81/120/46 |
| 200 m | 0.93 | 32 / 31 | 82/117/53 · 80/120/46 |
| **389 m (switch)** | **0.86** | 16 / 16 | 79/112/54 · 79/121/46 |
| 600 m | 0.94 | 10 / 10 | 83/115/54 · 77/117/44 |
| 800 m | 0.82 | 8 / 8 | 75/105/54 · 75/117/45 |
| 1 000 m | 0.54 | 6 / 5 | thin: the alpha-tested edge covers ~half of the mesh's anti-aliased pixels |

  Brightness is matched by a gain (0.62, linear) fitted against the glTF PBR meshes under the trial's directional
  (1.6) + hemispheric (0.7) lights; blue stays ~8/255 lower (the meshes' specular). The switch also gets a **dithered
  fade-in** over [switch, 1.15 × switch] (`setFadeBand`); the consumer draws both levels inside the band.
- **Known limits:** colour parity depends on the light rig (RENDR's to unify); the top view's in-plane orientation is
  not yaw-aligned (used only when looking down steeper than 65°); below ~6 px alpha-to-coverage would hold thin
  silhouettes better.
- **Scaling series (D17)**, `tools/perf-trace` (headed Chromium, vsync on, GPU time from `browser/gpu-timer.ts`),
  page `viewer/forest-perf.html`: N trees of 24 varied curated assets (shapes × colours) in a 60° sector 20 m–1 km in
  front of a camera 20 m up, thin-instanced per (asset, level), levels picked per instance by distance. RTX 4070 Ti,
  ANGLE D3D11. Raw JSON: `ASSET/build/perf-forest-{mesh,imp}.json`.

| N trees | Mode | Mesh / impostor instances | Triangles (p50) | Draw calls | Page CPU p50 / p95 ms | GPU p50 / p95 ms | Missed vsync (8 s) |
|---:|---|---|---:|---:|---|---|---:|
| 1 000 | mesh LODs | 1 000 / 0 | 0.30 M | 53 | 1.1 / 17.5 | 0.17 / 3.2 | 6 |
| 1 000 | + impostors | 356 / 644 | 0.13 M | 77 | 1.1 / 5.8 | 0.12 / 2.8 | 3 |
| 10 000 | mesh LODs | 10 000 / 0 | 3.0 M | 71 | 1.2 / 6.2 | 1.74 / 5.5 | 7 |
| 10 000 | + impostors | 3 493 / 6 507 | 1.3 M | 95 | 1.1 / 16.7 | 0.18 / 16.7 | 8 |
| 50 000 | mesh LODs | 50 000 / 0 | 15.1 M | 72 | **15.6** / 18.9 | 4.07 / 20.8 | 15 |
| 50 000 | + impostors | 17 773 / 32 227 | 6.8 M | 96 | **1.2** / 16.5 | **1.27** / 1.66 | 12 |

  - At 50 k trees the impostors cut triangles 2.2× (15.1 → 6.8 M), GPU time p50 3.2× (4.07 → 1.27 ms) and page CPU
    from 15.6 to 1.2 ms (with 15 M triangles the GL submission in `scene.render()` blocks on a full GPU queue).
  - The remaining 6.8 M are the **mesh band inside the switch** (36 % of the trees, within ~390 m): the next lever is
    the switch threshold (2 px instead of 1 px halves the distance, ~4× fewer mesh trees), RENDR's call with screenshots.
  - The tool flagged the GPU series **unreliable** on some steps (p95 spikes, not fitted): other sessions shared the GPU
    during the run, and the p95 columns are pacing noise more than our cost; the p50s are consistent. Re-run on a quiet
    machine before using p95 as a gate.
  - **GPU-pass re-run** (perf-trace v0.4.0 `--gpu-pass`, `perfGpu=1`: GPU work of the render pass alone, no vsync wait).
    **Indicative**: the pre-flight found the GPU 37 % busy before the mesh series and the CPU 20 % busy before the
    impostor series; the 1 k / 10 k impostor steps are flagged unreliable.

| N trees | Mesh LODs GPU pass p50 / p95 ms | + impostors GPU pass p50 / p95 ms |
|---:|---|---|
| 1 000 | 0.05 / 0.12 | 0.05 / 0.23 (unreliable) |
| 10 000 | 0.30 / 0.52 | 0.24 / 0.59 (unreliable) |
| 50 000 | 1.38 / 1.82 | **0.64** / 1.05 |

    The pass itself is cheap: 50 k trees cost 1.4 ms as meshes, 0.6 ms with impostors (2.2×, same ratio as the
    triangles). The earlier 4.07 ms GPU p50 was mostly queue and pacing, not the pass. Re-run on a quiet machine.
  - **In view (Loïc's rule: N counts only if the objects are in the camera view)**: vertical FOV 45.8°, camera 20 m up
    pitched 5.7° down, so the ground nearer than ~37 m is below the frame (~0.1 % of trees, uniform by area); the
    horizontal FOV covers the 60° sector when the aspect is ≥ 1.37 (73° at 1.75). Every instance is submitted
    (`alwaysSelectAsActiveMesh`). `probe()` now reports `visibleInstances` (bounding sphere in the frustum), the FOVs
    and, with `perfState=1`, the GL counts (`glInstances` = submitted). Check at 10 k, aspect 1.75: 10 000 visible,
    10 000 submitted, 86 instanced draws, 2 program switches.
  - **The window size changes the workload**: the LOD and impostor switch distances are in pixels, so the mesh /
    impostor split depends on the render height (10 k trees: 3 493 mesh in the perf-trace window, 7 362 in a taller
    Playwright window). The quiet re-run records the render size and keeps it fixed across series.
- **Perf window #1 (D22), 1920×1080 at DPR 1, perf-trace 0.6.0** (`--size --visible-key --state-pass --gpu-pass`;
  raw `ASSET/build/perf-forest-{mesh-q,mesh-q2,mesh-q3,imp-q}.json`). Every step: visible = submitted = N.
  **Result: the idle runs**, mesh series `mesh-q3` (preflight GPU 8.3 %) and impostor series `imp-q` (9.3 %).
  Note: two earlier mesh runs read not idle (GPU 26 %, 36.8 %), most likely perf-trace sampling its own browser (no
  external load found per process; tool fix pending); their GPU-pass p50s agree with `mesh-q3` within 1.5 %.

| N trees | Mode | Mesh / impostor instances | Triangles | Draws | Program switches / texture binds | GPU pass p50 / p95 ms |
|---:|---|---|---:|---:|---|---|
| 1 000 | mesh LODs | 1 000 / 0 | 0.32 M | 62 | 0 / 0 | 0.07 / 0.14 |
| 1 000 | + impostors | 614 / 386 | 0.23 M | 81 | 2 / 36 | 0.07 / 0.19 |
| 10 000 | mesh LODs | 10 000 / 0 | 3.2 M | 71 | 0 / 0 | 0.35 / 0.50 (p95 flagged unreliable) |
| 10 000 | + impostors | 6 272 / 3 728 | 2.4 M | 90 | 2 / 36 | 0.30 / 0.59 |
| 50 000 | mesh LODs | 50 000 / 0 | 16.1 M | 72 | 0 / 0 | 1.52 / 1.56 |
| 50 000 | + impostors | 31 527 / 18 473 | 12.0 M | 91 | 2 / 36 | **1.12** / 1.35 |

  - At 1080p the 1 px switch keeps **63 % of the trees as meshes** (within ~790 m, uniform by area), so the impostors save 1.35× GPU
    at 50 k (2.2× in the smaller window above). The switch threshold is the lever (RENDR's call); page CPU p50 stays
    ≤ 0.7 ms and the state cost is flat in N (draws, 2 program switches, 36 texture binds).
  - **Strong GPU, fill-bound (D23, Loïc): impostors and LODs stay.** An RTX 4070 Ti at 1080p is limited by fill rate,
    so cutting 4 M triangles buys only 1.35×; on weaker GPUs vertex throughput binds much earlier and the same cut
    weighs more. The switch thresholds must also be tuned for a **low-end target class**, not only this machine.
    Series report **vertices** beside triangles from now on (`probe().vertices`, `render.lods[].vertices` since format
    9); these runs predate it (no new runs until mmo-main says so).
- **Consumption (D21)**: thin instances **per (asset, LOD level)**, levels picked per instance by distance, as the
  series does: 72–96 draw calls at 50 k trees for 24 assets, independent of N. One material per curated GLB and one
  shared texture per pack (validated at publish) keep it at one draw per (asset, level).
