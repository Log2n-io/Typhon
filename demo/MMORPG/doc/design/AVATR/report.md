# AVATR — prototype report

**Owner:** `mmo-avatr` — [session](https://claude.ai/code/session_01UCUestHmC75DWuUB3FNKFi), coordinated by `mmo-main`
**Date:** 2026-11-06
**Status:** M0 done; M1 functionally done, perf baseline series pending the batched gate window (D22)

> Evidence for [README.md](README.md) §10. Every number names how it was measured. Perf numbers taken outside a D22
> window are same-condition comparisons only, labelled as such.

---

## M0 — skeleton (done)

- Lab on 5331 (Vite 8.3.0, TS 6.0.3, Babylon 9.26.2), `/assets` proxied to `asset serve` (same origin, cross-origin
  isolated for a fine `performance.now()`), right-handed + `useLargeWorldRendering` set before any load.
- Perf panel, URL state (character, clip, counts, options, camera), one character playing a clip through the pose core.
- Single-Knight frame pacing: the 17–19 ms rAF-interval p95 is Chrome presentation pacing
  (`DXGISwapChainImageBacking::Present` stalls with an idle main thread, no GC); page CPU 0.5 ms (p95 1.3). That
  investigation became the D17 method and the shared tool [`tools/perf-trace`](../../../tools/perf-trace/README.md)
  (maintained by AVATR): headed Chrome, two passes (CPU gated with vsync on, GPU from a vsync-off pass), state-change
  pass, machine lock, per-process idle pre-flight, fixed render size, all-N-in-view check.

## M1 — assembly, clip validation, customisation

### Clip validation (AC met)

`web/scripts/validate-clips.mjs`: all 64 characters × every clip of their rig at 30 Hz — 7 418 bindings, 370 798 poses.

| Check | Result |
|---|---|
| NaN / degenerate (\|det\| < 1e-4) / bone length off rest > 1 % | **0 / 0 / 0** (animated-translation joints and the 4 scale-animated clips exempt by rule, listed) |
| Skinned-vertex AABB vs bind (non-scaling clips) | ≤ 1.57× (limit 2×) |
| Core FK vs Babylon world matrices at rest | ≤ 0.0007 mm |
| Facing (+Z: left arm at +X, toes ahead) | 64 / 64 |
| **Head pop**, head–chest distance error on the 9 `rest_differs` Large characters | verbatim **115.0 mm** → retargeted **≤ 0.00025 mm** |

The rotation-only retarget's precondition **failed** (authored translation on hips sockets, shoulders and handslots in
12 animsets); the approved fallback, generalised, is the **translation-delta retarget** (README §4.5): approved by
`mmo-main`. Images: `img/m1-orcbrute-head-pop-before.png` / `-after.png`.

### Gallery and weapons

`img/m1-gallery-Idle_A.png` (generator `web/scripts/gallery.mjs`): 64 characters, weapon kits at **identity grip** in
`handslot.r` / `handslot.l` (Adventurers' own weapons, signature Mystery Monthly / Skeletons props, `_large` variants on
Rig_Large). Identity grip holds visually for every kit used; per-weapon corrections come with ASSET's `weapon` block.
Findings: KayKit metallic PBR materials need an environment texture (the lab bakes its own sky + ground into a
reflection probe); `kk.mm4.orcraider` renders white (no texture published: reported to ASSET).

### Rendering paths, correctness

| Path | What it is | Correctness evidence |
|---|---|---|
| skinned | Babylon skeleton per character, joint nodes written by the core | the validation above |
| direct skin | skin matrices `W × IBM` written by the core into the skeleton buffer, `Skeleton.prepare` bypassed | max diff vs Babylon's own matrices at rest: **3.8e-7** |
| **instanced** (D21) | templates + shared dynamic bone-row texture + one thin-instanced draw per template mesh + own per-instance culling | same paused frame vs direct skin, 10 mixed characters: shadows off **mean pixel diff 0** (7 of 797 k pixels); with shadows 1.4 % of pixels differ, all in shadows (light frustum spans the crowd bounds) |

Bug found on the way, relevant to every thin-instanced caster: a thin-instanced mesh keeps one bounding box (its
template at the origin) and the directional light fits its shadow frustum to it; templates now carry the crowd bounds.

### Variety and customisation (functional, draws counted, N = 100, all in view, 1920×1080)

| Distinct models | direct skin draws | instanced draws | instanced + customisation draws |
|---|---|---|---|
| 1 | 201 | 3 | 3 |
| 10 | 201 | 21 | 21 |
| 50 | 277 | 101 | 101 |
| 64 (catalogue) | 292 | 129 | 129 |

Instanced draws = 2 × distinct models + 1 (lit + shadow per template, + ground): flat in N, bounded by the catalogue.
**Customisation adds zero draws**: per-instance uniform scale (0.85–1.15) and the **region remap** (skin, hair,
shirt, pants; colour × luminance ratio keeps each cell's gradient) are instance data
(`img/m1-remap-rogue.png`, `-knight.png`, `-skeleton-warrior.png`: six looks of one template, 4 draws).
Region cells: STOPGAP table for 3 characters (`web/src/STOPGAP-region-masks.json`, from `web/scripts/region-cells.py`),
handed to ASSET as curation input. KayKit reuses one palette layout across characters, so labels may largely transfer.

Remap vs texture variants: remap = 8 B/vertex + 48 B/instance, no texture memory; a texture variant = one 1024² layer
per colour combination (≈ 1.4 MB BC7) with unbounded combinations. **Recommendation: remap.**

### Near path cost (same-condition comparisons, machine not idle: not gate evidence)

Bench: orthographic camera, 150 px band, all N in view (verified), mixed models, 1920×1080. CPU p50 slope:

| Variant | ms / character | draws / character |
|---|---|---|
| parts, Babylon skinning | 0.145 | 15.6 |
| parts merged | 0.056 | 2.95 |
| + direct skin | 0.037 | 2.95 |
| + freeze static | 0.025 | 2.95 |

The per-character path stays linear in draws and GL state (state probe: 1.26 program switches, 3.8 texture binds per
character), so the hero + 50 near gate needs the instanced path. Gate series: batched D22 window.

## Open for the gate window

M1 baseline series (near and instanced paths, 1/10/50/100, all passes); the variety ladder with timings; then M2.
