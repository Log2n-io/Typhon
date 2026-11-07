# AVATR — prototype report

**Owner:** `mmo-avatr` — [session](https://claude.ai/code/session_01UCUestHmC75DWuUB3FNKFi), coordinated by `mmo-main`
**Date:** 2026-11-06 → 2026-11-07
**Status:** ⏸️ paused 2026-11-07 (resume list: README) · M0–M4 done · M5 this summary · decided 2026-11-07: street tier policy = option C +
shadow LOD + tier reception (lab default); foot slide accepted, foot IK later (spike ⏸️ later, Loïc); `vskin=skip` default · with Loïc: weak-GPU t.

> Evidence for [README.md](README.md) §10. Every number names how it was measured. Perf numbers taken outside a D22
> window are same-condition comparisons only, labelled as such.

---

## Summary (M5): what fidelity can we reach with KayKit on Babylon.js

**Verdict: good enough to ship the character layer of the game on, with known, bounded gaps.** KayKit's 64 characters (39
curated) assemble, customise and animate correctly on both rigs. The request vocabulary (README §4.3) is implemented end to end
and driven from a keyboard. Mixing meets every pop / return / phase metric. The crowd meets the SWG baseline with margin:
2 048 characters plus a hero within 4 ms CPU and 4 ms GPU, on the orthographic bench and on the worst-case perspective street.
What KayKit cannot give is foot-locked locomotion at arbitrary speeds and directions: its clip set has run-only strafes, no
run-back and an unmeasurable Large run. That is a clip-set limit, and closing it needs foot IK (spike pending Loïc) or
gameplay speed limits per direction.

### Acceptance (prototypes.md §4)

| Acceptance item | Result | Evidence |
|---|---|---|
| Gallery of all characters × variants × weapons | ✅ 64 characters with weapon kits; region remap variants (4 colour regions + scale, 0 extra draws); part swaps across 39 Medium donors; 34 held props, sheaths, sockets | `img/m1-gallery-*.png`, `img/m1-grip-check.png`, `img/m1-sheath-check.png`, `img/m3-part-swaps-100.png`, `img/m4-socket-check.png` |
| Every clip plays on both rigs without broken poses (automated) | ✅ 7 418 bindings, 370 798 poses: 0 NaN / 0 degenerate / 0 bone-length errors; Large head pop 115 mm → 0.00025 mm (translation-delta retarget) | `web/scripts/validate-clips.mjs`, M1 |
| Blend / layer / IK demo scenes recorded, artefacts noted | ✅ 7 mixing scenarios × 1 / 10 characters beside event-free twins; play scene drives the whole vocabulary (real key presses); look-at / point-at; foot IK and 2H hand IK not built (spike pending) | `img/m2-*.webm`, `web/scripts/play-check.mjs`, `img/m4-play.png`, M2, M4 |
| Crowd numbers measured, skinned vs baked, at 60 fps | ✅ baked (VAT) 2 048 at CPU 2.58 / GPU 3.30 ms; skinned near tier 15 µs per character CPU (budget ~15–50 near characters); street with mixed tiers 2 048 at 3.73 / 3.72 ms | windows #8 / #9, `AVATR/generated/gate-m3-*.json` |
| Root motion vs in-place decision | ✅ in-place locomotion with phase-synced rate matching; root motion only for moving one-shots (dodges), from ASSET's published displacement, hips kept over the root | M4, `Mixer.rootMotion` |
| Report: fidelity verdict and gaps | ✅ this section | |

### What made it work (the module's design, measured)

- **One skeleton core, two render paths.** Pure-TS pose core (mixer, FK, retarget, aim). Instanced characters skin from one
  bone-row texture. Far characters sample baked VAT frames with crossfades and an additive hit slot (option (b)).
- **Draws ∝ class materials.** Texture arrays plus WEBGL_multi_draw (now RENDR's core): 7 class meshes whatever the variety,
  instead of draws per model × level × variant. Part swaps cost +0.3 ms CPU at 500 characters with one record per character.
- **Tiers and LOD.** Per-instance mesh LOD (t = 6 px), animation tiers (near / mid / far / farthest), shadow LOD 40 m, tier-based
  shadow reception, PCF low.
- **Guards that found real bugs.** Parity checks (multi-draw, VAT, part assemblies), byte-identical references (cold and warm),
  grow-check over every gate configuration, the allocation AC per frame (138 kB/frame against 166.7), 66 unit tests plus 14 in
  RENDR. Four latent multi-draw core bugs, a load-order race, wrong-bone part swaps and a death-on-VAT bug were all found by
  them, not by eye.

### Gaps

| Gap | Kind | Consequence / way forward |
|---|---|---|
| Foot slide: Medium forward 20–48 mm p95 near run speed, 60–150 mm below walk speed; sideways 120–180 mm; backwards 0.5–1 m above ~1.2 m/s; Large forward 120–200 mm | clip set (run-only strafes, no run-back, flight-phase Large run) | ✅ accepted by Loïc 2026-11-07, foot IK later (speed limits not adopted; viewer `?loco=1` keeps the toggle) |
| No directional hit clips (Hit_A / B face front) | clip set | procedural hit impulse by direction (done) |
| `emote flex`: no Medium clip | clip set | refused cleanly on Medium; any missing role is refused, never substituted |
| Large rig: head pop at rest (9 characters), Running_A speed unmeasurable (±13 % stride estimate), Mannequin_Large IBMs differ | rig | translation-delta retarget (done); Large part swaps among the 9 only |
| Skin slot order differs per KayKit character | rig / export | part swaps remap every donor to one canonical skin (done) |
| Material state differs by pack (glTF doubleSided, roughness 0.2 / 0.4 / 0.5) | assets | class meshes per (array, roughness, culling) (done) |
| Mixing packs later (non-KayKit) | retargeting | the retarget handles same-joint-name rigs with different rest poses; another skeleton topology needs a name map and its own IBM check (not needed for KayKit) |
| 2H hand IK, foot IK | not built | spike pending Loïc |
| Tier option A vs C | decision | ✅ C + shadow LOD + tier reception, Loïc 2026-11-07 (lab default with `?tiers=`) |
| Weak-GPU t | decision | with Loïc (decision list) |

### What the real module needs (L4 AVATR on RENDR)

The pure core (`core/`) moves as is. The renderer layer keeps the DynSkin plugin and the AVATR layout on RENDR's multi-draw.
The lab and bench stay as the R8 lab page. ASSET inputs: A4 complete (catalogue 49: LODs, regions, part slots, sockets with
`feet` on root, held props, character arrays, clip metadata). The contract toward COMBT / CLINT is the vocabulary table
(README §4.3).

---

## Weak GPU: MacBook Air (Apple M4), 2026-11-07

Remote kit, Edge 156 (ANGLE Metal, GPU timer) and Safari 26.5 (no timer: frame interval only). Backbuffer as measured by the
runner: the CSS size (DPR 1, `Engine` without `adaptToDeviceRatio`), 1282 × 985, 4× MSAA.

**First run** (`weak-gpu`, `remote-results/2026-11-07T04-18-31-786Z` Edge, `…04-25-35-050Z` Safari), frame interval p50:

| N | crowd far | street t = 6 | street t = 16 |
|---|---|---|---|
| 500 | 16.7 / 17 | 16.7 / 17 | 16.7 / 17 |
| 1 000 | 17.0 / 25 | 16.7 / 23 | 16.7 / 21 |
| 2 048 | 50.0 / 47 | 33.4 / 42 | 33.3 / 36 |

**Split run** (`weak-gpu-split`, `…04-58-19-516Z` Edge, `…05-03-07-094Z` Safari; 0 resize warnings), Edge GPU ms p50, street at
N = 2 048, t = 6 (46.0 ms), one change at a time:

| Change | GPU ms | vs default |
|---|---|---|
| default | 46.0 | — |
| `scale=0.5` (a quarter of the pixels, same LOD and framing) | 42.4 | −8 % |
| `msaa=0` | 42.9 | −7 % |
| both | 40.4 | −12 % |
| `sh=0` (no shadow pass) | 42.3 | −8 % |
| t = 16 | 38.0 | −17 % |
| all combined | 30.2 | −34 % |

| Street, t = 6 | N = 750 | 1 000 | 2 048 |
|---|---|---|---|
| Edge GPU ms | 20.0 | 25.5 | 46.0 |
| t = 16 | 14.6 | | 38.0 |

The far crowd at 2 048 (40 px): 57.9 ms, 39.9 with `msaa=0` + `scale=0.5`. Safari agrees: 44 → 32 ms combined; 17 ms at 750, t = 16.

- **The cost scales with character count**: ≈ 20 µs GPU per character on top of a ~5 ms base. Pixels (−8 %), MSAA (−7 %) and
  the shadow pass (−8 %) are minor.
- **The triangle probe was wrong** and hid it. It read Babylon's `getActiveIndices()`, which counts each multi-draw class mesh's
  merged index buffer once: 2.2 M at every N. RENDR now counts what its sub-draws draw (indexCount / 3 × instances, distinct
  vertices × instances, per pass). Street, t = 6: 5.20 M lit triangles / 3.24 M vertices at 750, 6.21 / 4.33 M at 1 000,
  10.29 / 8.77 M at 2 048, plus 0.87 / 1.19 / 2.35 M shadow triangles. That is ≈ 3.9 k triangles and 4.3 k skinned vertices
  per added character: 20 µs ≈ 3.7 ns per skinned vertex on the M4, a vertex-shader cost.
- **Suspect: texel fetches per vertex.** Each vertex reads the 11 instance texels. It then evaluates all 4 bone influences
  unconditionally, at 2 frames × 4 texels each in the VAT tier, plus 8 per crossfade or hit track: 45–110 fetches per vertex.
  KayKit vertices use 1.65 influences on average (the rig mannequin: 49 % one bone, 37 % two, 14 % three, none four).
- **Attribution needs the weak GPU.** Same-binary `?vskin=` modes (`full`, `skip` = zero-weight influences skipped, `one`,
  `off`, `nolerp`) and `multidraw=0`, plan `tools/perf-trace/remote/plans/weak-gpu-attrib.json`. `skip` renders like `full`
  (`scripts/vskin-check.mjs`: 1 pixel over 8/255 of 921 600). Window #10 on this PC (`remote-results/2026-11-07T05-16-30-315Z`,
  Chromium, 1282 × 985) gave street GPU p50 4.6–7.8 ms in every mode: full 4.65 → 5.74 ms from N = 750 to 2 048 (0.8 µs per
  character), `off` 6.67 → 7.79. The modes are not ordered and differences stay under ±1 ms: this desktop GPU is not
  vertex-limited at 2 048, so it cannot attribute a cost that is 25× larger on the M4. The plan runs on the Mac as is.
- **Mac attribution** (`remote-results/2026-11-07T08-55-52-399Z-weak-gpu-attrib.json`, Edge, M4, 1282 × 985, 0 warnings), street t6
  GPU p50 at N = 750 / 2 048: full 20.6 / 46.5 · skip 13.0 / 32.7 · one 12.0 / 21.3 · off 11.8 / 15.4 · nolerp 12.2 / 22.4 ·
  `multidraw=0` (no VAT, 16.2 M tris, CPU 7.2 ms) 13.7 / 22.5; far crowd full 24.2 / 57.6, skip 14.5 / 47.2. Bone work is ~31 of the
  46.5 ms; the VAT frame lerp (+ crossfade / hit tracks) is ~24 of it: nolerp ≈ classic, so each fetch costs the same and the lerp
  doubles them. **`skip` is now the default** (image parity above; `?vskin=full` restores). Fix order: README "Resume here".
- **Fixed on the way**: the per-template path (`multidraw=0`, the fallback without `WEBGL_multi_draw`) failed to compile with
  ASSET's flags buffer, 17 vertex attributes > 16. The bone row now rides in `dynTint.a`; `multidraw-check` unchanged at 0.076 %.
- **Provisional weak-class default**: t = 16, N in view ≈ 750 (14.6 ms GPU, 60 Hz in both browsers), MSAA off optional (−7 %).
  Render scale stays 1 (DPR 1; a quarter of the pixels buys only 8 %).
- **CPU is not the weak-class problem**: Safari 2–4 ms at 2 048 (1 ms timer), the desktop range.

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

**Grip check, catalogue 23** (`img/m1-grip-check.png`, `web/scripts/grip-check.mjs`): all 34 weapon props in their
published hand on `kk.adv.rogue`, each in its family's pose (2H/1H aiming, throw, block, 2H idle, magic raise, idle),
front view. Identity grip holds visually for 26: ranged weapons line up with the aim, melee hang with the hand, shields
and small throwables sit in the hand. It fails for the 8 `kk.platformer.bomb*`: they are about head-sized and hang
below the hand. That is a scale problem, not a grip problem. Limits: one view and one character, so a few-centimetre
offset is below what this check resolves.

**Socket check, catalogue 27** (`img/m1-sheath-check.png`, `web/scripts/sheath-sheet.mjs`, lab `?sheath=1`): all 39
curated characters carry a rifle on `back`, a sword on `hip.r` and a katana on `hip.l`, seen from the back, left and right.
Positions hold, including the pushed-out backs (hoarder, ranger, knight). The published `back` rotation (yaw 180°) leaves
the rifle sticking straight out behind the character. The proposed fix, a −90° pitch about X then a 35° roll about Z
(`img/m1-sheath-back-rot-proposal.png`), lays it diagonally across the back. Sent to ASSET.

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
Regions: ASSET's published `regions` (format revision 14, all 32 curated characters, labelled by AVATR from ASSET's
proposals). Each cell's remap base is its published `base_lum` (revision 15). Debug view
`img/m1-gallery-regions-published.png` (`?regions=debug`), remap `img/m1-gallery-remap-published.png`. The STOPGAP
table it replaces is deleted.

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

### M1 gate (window #2, D22): see the series in `AVATR/generated/gate-m1-*.json`

Near path (CPU p50 slope ms/char · GPU-pass slope · draws/char): parts 0.140 · 0.088 · 15.7; merged 0.049 · 0.028 · 2.95;
direct + freeze 0.030 · ≈0.023 · 2.95; **instanced 0.024 · ≈0.019 · draws flat in N (146 at 100 = ∝ distinct models)**.
Variety at N = 100: instanced draws 4 / 22 / 102 / 130 for 1 / 10 / 50 / 100 models, identical with all-different
customisation. Gate revised with `mmo-main`: near tier = 15 characters within 1 ms CPU; SWG's budget binds in M3.

## M2 — mixing

Pure-TS mixer (`web/src/core/mixer.ts`): event → request table, layers base / hold / action / react, named masks,
smoothstep envelopes, capped additive stack, procedural hit impulse, interrupt and lock rules, phase-synced locomotion
with a filtered speed input; look-at and point-at (`core/aim.ts`). 34 unit tests.

**Metrics** (`web/scripts/mix-metrics.mjs`, offline at a fixed 60 Hz clock, 7 scenarios x 1 / 10 / 50 characters x
update every k = 1 / 2 / 4 frames; raw `AVATR/generated/m2-metrics.json`):

| Scenario | Pop ratio (≤ 1.5) | Additive return (≤ 1°) | Phase Δ | µs / char |
|---|---|---|---|---|
| walk / run + hits from 4 directions | 1.00 | 0.000° | 0 | 6–8 |
| run + upper-body attack + hit | 1.00 | 0.000° | 0 | 7–12 |
| attack interrupted by a heavy hit | 1.01 | 0.042° | 0 | 4–9 |
| hit spam 10/s for 3 s | 1.06 | 0.047° | 0 | 7–13 |
| cast while moving + look-at | 1.01 | 0.047° | 0 | 9–12 |
| death interrupting everything | 1.32 | 0.047° | (stops) | 6–9 |
| point-at while walking (aim error 0.0°) | 1.00 | 0.000° | 0 | 15–21 |

Defects the metrics caught and fixed: a restarted hit snapped its clip to frame 0 (4x pop); interrupt fades too abrupt
(1.9x); a speed step jumped the blend weights (75° in one frame); hit additives on the hands stacked on the run's wrists;
semi-implicit springs diverged under decimation (k = 4 saturated the additive cap): now exact critically damped steps;
the elbow flipped on nearly straight arms (stable pole); the walk swing leaked into the aimed arm (solve from rest).

**Recordings** (each scenario, 1 and 10 characters, mixed on the left beside an event-free twin, instanced lod0, LOD labelled on screen; re-recorded after the eyes finding: the first set forced lod1 at close range):
`img/m2-<scenario>-1.webm` and `img/m2-<scenario>-10.webm` for walk-hit-4, run-attack-hit, attack-heavy, hit-spam,
cast-move, death, point-walk (generator `web/scripts/record.mjs`).

### LOD (ASSET rev 11)

No lod1 brightness offset: rogue lod0 → lod1 interior luminance shift +0.09/255 (420 / 150 px), the same on the
instanced and direct paths; differences sit on edges and facets. Switch distances derive from `error_m` with a
per-class pixel threshold. Proposed desktop t = 6 px: lod1 from ~19 m, lod2 from ~56 m (medians), confirmed visually
in `img/m1-lod-bands-rogue.png`. Details in README §6.3.

### Gate window #3 (D22, 10-min cap: `--fast`, 3 steps; 8 m 27 s)

Pre-flight warned GPU busy 12–23 % (another Edge): CPU stands, GPU slopes ±20 %.

| Series | CPU p50 slope · intercept (ms) | GPU-pass slope | Draws (N = 1/10/100) |
|---|---|---|---|
| near-direct lod0 | 0.032 · 0.35 | 0.019 | 4 / 22 / 275 |
| near-inst lod1 | 0.029 · 0.49 | 0.024 | 4 / 22 / 144 |
| near-inst lod2 | 0.024 · 0.60 | 0.017 | 4 / 22 / 144 |
| variety-inst lod1 (N = 100, 1/10/100 models) | 0.021 · 1.02 | n/a | 4 / 22 / 144 |
| variety-inst lod2 | 0.016 · 0.87 | n/a | 4 / 22 / 144 |

Raw: `AVATR/generated/gate-m1-*.json`.

### Faces and LOD (eyes investigation)

Before (catalogue 27, all 64 characters): `img/m1-faces-{1..5}.png`. Pages 4–5 were regenerated from the immutable catalogue-27 files (lab `?catalogue=27`). After
(catalogue 28, rev 22 head budget): `img/m1-faces-rev22-{1..3}.png`, the 39 curated characters. `web/scripts/face-sheet.mjs`: face close-up at
600 px, skinned lod0 | instanced lod0 | lod1 | lod2. The paths agree at lod0. lod1 turns eyes into slits and lod2 erases them on humanoid faces. Rev 22 fixed it: faces hold at lod1 and lod2 on all 39.
Remaining lod1/lod2 defects: proto.dummy helmet eye holes become triangles; witch's glass lenses turn opaque white; paladin_with_helmet
loses its gold metal look (beige); at lod2, white texel patches show on skeleton_rogue's hood, skeleton_mage's collar and skeleton_warrior's horn,
and a dark spot appears on mage's hat brim. ASSET has been told. Under the t = 6 px bands, faces at the switch heights are 1–2 px (lod1) and
sub-pixel (lod2). Eyeless faces showed up only because `?lod=` forces one level at every distance.
Rigid (unskinned, joint-parented) meshes are dropped by the instanced template. That hits only 3 non-D19 characters
(driver, actionfigure, spaceranger_flightmode); no curated character has one.

### Clip analysis and foot slide

`web/src/core/clip-analysis.ts` (3 unit tests) measures natural speed (planted-ankle velocity), direction, contacts and loop per clip;
`web/scripts/clip-table.mjs` writes `AVATR/generated/clips.json` (both rigs, measured on the mannequins) for ASSET. The mixer now
plays walk / run / back / strafe at measured speeds (fallback: the old tuning). Measured, Medium mannequin (2.2 m):

| Clip | m/s | Direction |
|---|---|---|
| Walking_A / B | 0.85 / 0.92 | forward |
| Walking_Backwards | 0.85 | back |
| Running_A | 3.18 | forward |
| Running_Strafe_Left / Right | 3.61 / 3.48 | **60° from forward**, not 90° |
| Sneaking / Crouching | 0.55 / 1.29 | forward |

Large: Walking_A 2.30 m/s on the 4 m mannequin. Running_A on both rigs (except Medium Running_A), Running_B and Running_Holding*
have contacts ≤ 3 % of the cycle (flight-phase runs): unmeasurable this way, so they keep the tuned fallback.
The old tuned speeds (walk 1.5, run 4.0 m/s × height/2.3) were about 2× too fast for walks.

**Foot slide** (`web/scripts/foot-slide.mjs`, 10 models, 6 speeds × 8 directions, planted-ankle drift per contact; AC ≤ 20 mm): **fails;
accepted by Loïc 2026-11-07, foot IK later.**
Split by rig (`m2-foot-slide-{medium,large}.json`), p95: **Medium forward** 20 mm at 0.8× run speed (at the AC), 28–48 mm at 0.6–1.0×,
60–150 mm below walk speed (rate clamp); **Medium sideways** 120–180 mm (KayKit has only RUN strafes); **backwards** above ~1.2 m/s
0.5–1 m (no run-back clip). **Large**: 120–200 mm forward at every speed: its Running_A is unmeasurable (flight phase), so walk→run
blends against a guessed run speed.
Rate matching cannot reach 2 cm with this clip set: foot locking (IK, M4 spike) or gameplay speed limits per direction.

## M3 — LOD and crowd (in progress)

**Per-instance mesh LOD** (`web/src/core/lod.ts`, 4 unit tests; lab `?lodt=<t px>`). Each instanced character picks its level every frame
from its LOD distance against its model's switch distances `error_m × f / t`, with a 15 % hysteresis band. The LOD distance is the camera
distance in perspective, or the equivalent distance of the pixel density on the orthographic bench. One template per (model, level), all
sharing the character's bone row. Probe: `lod0/lod1/lod2` = instances drawn per level. Functional check, 100 mixed characters, t = 6:
150 px → all lod0; 60 px → 53/47/0; 30 px → 42/36/22 (the 42 are the uncurated models without LODs); perspective r = 60 m → 42/24/34.
Draws follow the active (model × level) templates: 144–165 at 100 characters. Recordings: `img/m3-lod-textured.webm`,
`img/m3-lod-levels.webm` (`?loddebug=1`: lod0 white, lod1 yellow, lod2 red; camera 6 → 120 m).

**Texture arrays** (ASSET revision 27, lab `?arrays=1`). Templates sample one sRGB 2D array per class with a per-vertex layer; UV
transforms are baked into the UVs, and there is one material per (class, metallic, roughness). 39 curated characters at 150 px, state probe:

| | Draws | Program switches | Texture binds |
|---|---|---|---|
| per-character textures | 53 | 35 | 78 |
| arrays | 53 | **10** | **3** |

GPU memory 17.5 MB (char512 22 × 512 + char1024 7 × 1024, BC7 sRGB). Images `img/m3-arrays-{tex,arr}.png` are identical (untextured materials such as the emissive
"Glow" eyes stay out of the shared materials; the key includes emissive). **Draws do not drop**:
thin instances need one geometry per draw, so cutting draws needs multi-draw across templates (design b), the next M3 step.

**Multi-draw spike, step 1: lit pass** (`web/src/babylon/multidraw.ts`, lab `?arrays=1&multidraw=1`, check `web/scripts/multidraw-check.mjs`).
Templates sharing a class material are merged into one mesh. Babylon binds it as usual; its `_draw` issues one
`multiDrawElementsInstancedWEBGL` with a sub-draw per (template mesh × level) that has instances. Instance data comes from a texture
(slot = base[gl_DrawID] + gl_InstanceID: no baseInstance in WebGL2), and `GL_ANGLE_multi_draw` is enabled through
`processFinalCode`. The Babylon coupling (9.26.2, `Mesh._draw`) is pinned by test. 39 curated characters, 150 px, no shadows:

| | Draw calls | Sub-draws | Program switches | Texture binds |
|---|---|---|---|---|
| arrays, per template | 53 | n/a | 10–12 | 5 |
| arrays + multi-draw | **15 multi + 2** | 51 | 8 | 34 (instance and base textures per merged mesh) |

Pixel parity with the per-template path: 371 of 921 600 pixels differ by more than 8/255, mean 0.05/255 (`img/m3-multidraw-{arr,md}.png`).
**Steps 2–3**: the shadow pass is covered by wrapping `engine.createEffect` once, so any vertex code using gl_DrawID gets the directive.
ShadowDepthWrapper builds its depth effect with no hook. Classes collapsed: one merged mesh per texture array, plus ONE shared
untextured mesh (flat colours and Glow eyes as per-vertex colour, glow = flags R). One shared instance texture. If WEBGL_multi_draw is
missing, the per-template path is kept.

| 39 curated, 150 px | per template | multi-draw |
|---|---|---|
| no shadows: draws / program switches / texture binds | 53 / 9 / 5 | **3 multi + 2** / 4 / 8 |
| shadows: draws / program switches / texture binds | 101 / 63 / 29 | **6 multi + 2** / 7 / 18 |

Pixel parity: about 5 900 of 921 600 pixels differ by more than 8/255 (mean 0.3/255). They come from per-material roughness collapsed to
the class's and from flat-colour glow. **Window #7** (D22, clean pre-flight, near-inst-lod1, curated characters, 1/10/100): arrays per template CPU 0.010 ms/char · 0.74 ms,
GPU-pass 0.008 · 0.11; arrays + multi-draw CPU 0.009 · 0.75, **GPU-pass 0.002 · 0.10** (0.90 → 0.30 ms at 100). Multi-draw is a GPU win
and CPU-neutral at these draw counts; CPU per character is pose and bone-row work. **Decision (mmo-main): arrays + multi-draw are the instanced default**, per-template is the fallback, `?arrays=0` / `?multidraw=0` force the older paths.

**`_FLAGS` shading** on merged lod1/lod2 (ASSET reference plugin, both paths): witch's lenses dithered, paladin gold metallic
(`img/m1-faces-rev25-1.png`). Remaining: adv.mage lod2 dark shards on the hat brim.

**Clip speeds** now come from ASSET's published `clips[]` (revision 26), scaled from mannequin to character by the hips ratio; the
local table is deleted. The published Large Running_A (4.52 m/s, stride estimate) cannot be checked by foot slide: that run has no
planted contacts, so the metric is undefined there.

**Prop scale per rig**: held and sheathed props scale by `hand_scale × hand_scale_by_rig[rig]` (Medium props on Rig_Large × 2.41;
`img/m1-sheath-large.png`). Finding: the hip sockets hold swords blade UP (blade above the shoulder); the hip rotation needs a 180°
flip about X (sent to ASSET).

**Hip sheaths** (catalogue 36): hip rot [1,0,0,0] composed with each weapon's `sheath_rot` (lab `sheathKit`). The sword hangs
down and back and the katana lies nearly horizontal behind, both clear of the thighs on all 39 (`img/m1-sheath-check.png`). On the
Large rig the sword tip comes closest to the ground.

**Sockets** (catalogue 34): the back rotation is published and the 7 moved backs are outside wings and capes; `img/m1-sheath-check.png`
shows all 39 with the rifle diagonal on the back.

**Animation tiers** (`web/src/core/tiers.ts`, 5 unit tests; lab `?tiers=` or `?tiers=15,40,80:1,1,3,6`). Near / mid / far / farthest
by LOD distance, with the same hysteresis as the mesh LOD. Far and farthest update every k-th frame (dt × k, staggered by row); a skipped
character keeps its bone row (no mixer, FK or row write) unless its mesh level changes. Look-at and point-at run on near and mid only.
Functional check, same-condition (not a window): 400 characters walking, camera at 40 m: pose CPU 6.0 → 4.2 ms, 251 pose updates of 400
per frame. At ~15 µs per mid-tier character, 2 048 + hero ≤ 4 ms cannot come from decimation alone: the far tiers need the VAT path
(zero CPU per character), the next M3 step.

**VAT tier** (`web/src/babylon/vat.ts`, `web/src/core/vat-player.ts` with 3 unit tests; lab `?vat=far|farthest|all`, multi-draw only).
Skin matrices (world × IBM, the bone-row format) are baked per (template × role clip × frame) at 30 fps, lazily on tier entry: the same
retarget and IBM as the CPU path, so there is no retarget error. Rows wrap into K columns (MAX_TEXTURE_SIZE asserted). The shader lerps
two frames and crossfades a fading-out clip (mixing option (a): no additives, so hit reactions are full-body clip switches).
Promotion starts the baked locomotion at the mixer's phase; demotion seeds the mixer's phase from the baked playback.
- Parity (`web/scripts/vat-check.mjs`, 39 curated, Walking_A paused, CPU vs `vat=all`): 1 676 of 921 600 pixels differ by more than
  8/255 (mean 0.06/255), from the frame interpolation.
- Bake: 39 characters × 5 roles + clip = 1 624 rows in 8 ms; 1 000-character crowd 5 582 rows in 21 ms. Atlas 96 texels per row,
  RGBA32F = 1.5 KB per frame row (39 × 5 roles × ~30 frames ≈ 9 MB at full roster). Half-float not adopted (not measured yet).
- Off-screen characters on the tiered path no longer animate (dt catches up, capped at 1 s).
- Functional crowd check, same-condition (not a window): 2 048 characters walking, camera at 45 m, 802 visible, multi-draw 6 calls + 2.
  Pose-loop CPU 4.2 ms (default tiers, 1 831 on VAT) and 3.3 ms with every character on VAT (tiers 10/25/50). The floor is now the
  per-character JS loop (tier, LOD, culling, VAT player, instance packing, ~1.6 µs), the next optimisation target.
- Loop work, profiled outside a window (`web/scripts/gate-m3.sh profile|heap`, perf-trace `--cpu-profile` / `--heap`; 2 048 in view, all VAT):
  frame CPU p50 3.59 → 3.22 ms. The changes: thin-instance uploads skipped for templates multi-draw does not draw, no subarray views
  when packing, scenario events with no allocation on empty frames, indexed loops, the per-character body as its own function, and a
  monomorphic instance add. Remaining allocation: 23 MB/s (scavenges, 1.75 GC/s). It comes from doubles returned by non-inlined calls
  (LOD distance, speed, tier) and stays below one scavenge per ~30 frames; a typed-array SoA is the next step if the series shows GC.

### Crowd series, window #8 (D22, clean pre-flight, `web/scripts/gate-m3.sh`, 3 m 42 s)

Orthographic bench, curated mixed models, walk-hit-4, custom colours, tiers + per-instance LOD (t = 6) + VAT, multi-draw, 1920×1080.
`far` = px 40 (≈ 54 m: every character on VAT, mostly lod1); `near` = px 150 (CPU mixer).

| Series | N | CPU p50 (ms) | CPU fit (slope · intercept) | GPU-pass (ms) | Draws |
|---|---|---|---|---|---|
| far, shadows | 1 / 100 / 500 / 1 000 / **2 048** | 0.56 / 1.01 / 1.28 / 1.74 / **2.53** | 0.001 · 0.78 | 0.08 / 0.28 / 0.82 / 1.37 / **3.28** | 2 + 4 multi |
| far, no shadows | same | 0.53 / 0.79 / 0.97 / 1.39 / **2.12** | 0.001 · 0.62 | n/a | 2 + 3 multi |
| near (CPU mixer), shadows | 1 / 10 / 50 / 100 | 0.70 / 0.93 / 1.68 / 2.17 | 0.015 · 0.77 | 0.08 / 0.16 / 0.40 / 0.75 | 2 + 4 multi |

**SWG baseline (2 048 + hero ≤ 4 ms CPU and GPU, ≤ 60 draws + shadows): met** at this distance. CPU 2.53 ms for the whole frame
(+ ~0.02 ms for a near-tier hero); GPU 3.28 ms with shadows; 6 draw calls. Caveats: CPU p95 is 6–8 ms at every N ≥ 10, including
10 characters on the near tier, so it is not per-character work (GC max 9–18 ms on some steps); to investigate. A real street mixes
tiers: the near tier costs 15 µs per character (the 1 ms near budget holds ~15, as gated in M2).

**Perspective street** (lab `?street=150`, `img/m3-street-2048.png`). Gameplay camera 3 m up and 6 m behind the hero, 2 048 curated
characters spread uniformly per area over the visible part of a 24 m wide, 150 m deep street, all in view. Tier mix: 39 near / 385 mid /
601 far / 1 023 farthest. Same-condition functional numbers (not a window), frame CPU:

| Tier policy | On CPU | Frame CPU | Pose loop |
|---|---|---|---|
| default (VAT from far, mid every frame) | 424 | 8.5 ms | 7.5 ms |
| mid decimated k = 2 | 424 | 6.6 ms | 5.6 ms |
| **VAT from mid** (`?vat=mid`) | 39 | **4.75 ms** | 3.7 ms |

A dense street puts ~20 % of the crowd within 40 m, so the mid tier decides the budget: the SWG figure holds only with the mid tier on
VAT, which gives up additive hits and look-at at 15–40 m. That is a design decision for Loïc.

**p95 tail attribution.** The page-reported CPU tail (6–8 ms at every N ≥ 10) is inside our pose loop, not presentation. Sampling
per frame shows the slow frames' pose loop at 9–25 ms on the CPU-mixer path (p95 6.1 ms; plain clip 1.4 ms; VAT 0.6 ms), with matching GC
events in the trace. The cause is GC from per-frame allocation. The live heap is only 232 MB after a forced GC (100 characters × 3
levels); the 600–900 MB the panel shows is uncollected garbage. Fixes:
- `critSpring` writes into a reused pair;
- `Math.hypot` replaced by `sqrt` in core;
- an indexed channel loop and slerp inlined in `sampleClip` (a non-inlined call boxed its double argument per channel per sample);
- Babylon's CPU vertex copies dropped after the multi-draw build.
Then the procedural stage and mixer:
- qmath with out-parameters and an allocation-free `Aim` (scratch quaternions and vectors);
- mixer locomotion closures hoisted to methods, the warp unrolled, layer loops indexed.
Near tier (100 characters): **22 → 7.7 MB/s**, GC 0.75/s (same condition). The rest is spread thin: Babylon internals, the perf panel
and perf-trace's probe are ~40 % of it.
Guard: `web/scripts/alloc-check.mjs` reads perf-trace's `--heap` result and fails over the README budget (10 MB/s).


**VAT mixing option (b), additive hit slot** (lab `?vathit=1`; `core/vat-player.ts` +1 test; `babylon/vat.ts` additive bake). The
hit clip is baked as delta rows D = S(frame 0)⁻¹ · S(frame), pre-masked per bone with the CPU 'react' mask (torso and head, half
shoulders, never the hands). The shader composes S_base · lerp(I, D, w) with a 0.05 s fade-in and 0.15 s fade-out, so a hit plays on
top of the baked walk instead of switching clips. Frame strip `img/m3-vat-hit-strip.png`: CPU mixer (top) and VAT (b) (bottom) lean
alike. Recordings: `img/m3-vat-hits-{cpu,vat,vathit}.webm` (6 characters, close) and `img/m3-vat-hits-street-{cpu,vat,vathit}.webm`
(300 characters, 40 m street).
Cost, functional, 2 048-character street, VAT from mid: frame CPU 2.98 → 3.39 ms (+0.4 ms: the hit track and 4 more instance floats),
GPU 4.25 → 4.48 ms (+0.22 ms, +5 %), atlas +787 rows. Note: the street's GPU time with shadows is above 4 ms, which makes shadow LOD
(next) necessary.

**Shadow LOD** (lab `?shadowd=<m>`, multi-draw path). Instances are packed casters-first in every sub-draw; the patched draw uses the
caster count while the shadow generator renders its map, so characters beyond the distance are drawn but cast nothing. GPU margin
experiments (`?pcf=low|medium|high`, `?smap=1024`). Functional, street 2 048, VAT from mid with option (b), 1920×1080:

| Variant | GPU (ms) | Shadow-map instances |
|---|---|---|
| every character casts | 6.05 | 2 142 |
| shadowd 60 / 40 / 25 | 5.23 / 5.04 / 4.89 | 766 / 456 / 211 |
| shadowd 40 + PCF low | 4.67 | 456 |
| shadowd 40 + PCF low + map 1024 | 4.67 | 456 |
| no shadows | 3.01 | 0 |
| shadowd 40 + PCF low, t = 10 / 16 | 4.40 / **3.89** | 456 |

Shadow LOD removes most of the caster cost; ~1.7 ms remains fixed: PCF shadow reception over a full-screen ground at 1080p,
independent of the casters. ≤ 4 ms on this very dense street needs either a coarser mesh LOD (t ≈ 16, a per-hardware-class choice per
D23) or cheaper reception (blob or contact shadows for far characters, or a receiver distance). That decision belongs with the window
numbers.

**Window #4 (street) invalid, root-caused.** The gate grows the crowd with setOptions + setCount on a page loaded at n = 1. The shared
class materials (one per texture array) kept the DynSkin plugin bound to the first build's bone-row texture, so the grow path skinned
from a disposed texture: garbage triangles, GPU 30 ms against 5.6 on a fresh load. That is a real bug, reproducible outside the
window (the same window was also contaminated by other sessions' work). Fix: `resetSharedMaterials()` on every bone-row rebuild.
Guards:
- `web/scripts/grow-check.mjs` compares a grow-path scene with a fresh load: drawn state, per-frame counts, a paused-frame pixel diff,
  and GPU within 2×. At 2 048 it now reads ×1.06 and 0.002 % pixels.
- perf-trace 0.6.9 `--fresh-check <param>` reloads every step fresh after the GPU pass and warns on a gap above 2×; the street series
  use it.

**Reception levers** (functional, street 2 048, VAT from mid + (b), shadow LOD 40 m + PCF low, 1080p). Run-to-run GPU noise is about
±0.5 ms on this busy machine, so these are relative:
- characters cast but do not receive shadows (`?charrecv=0`): −0.6 ms (4.9 → 4.3), against 3.8 with no shadows at all in the same run;
- a fixed 60 m shadow frustum (`?sfrust=60`): −0.5 ms alone, nothing on top of `charrecv=0`;
- map 1024: no gain.
What is left of the shadow cost (~0.5 ms) is the ground's PCF reception; blob shadows for far characters would only replace the
casters already removed by shadow LOD.

### Street series, window #5 (`gate-m3.sh street-*`, 1080p, fresh checks ×0.84–1.09)

| Variant | CPU p50 (ms) at 500 / 1 000 / 2 048 | GPU-pass (ms) |
|---|---|---|
| A: VAT from mid | 1.99 / 2.41 / **3.98** | 1.82 / 2.87 / **5.60** |
| C: A + additive hit slot | 1.92 / 2.75 / **3.71** | 1.61 / 3.05 / **5.94** |
| A-slod: + shadow LOD 40 m, PCF low, characters don't receive | 2.00 / 2.59 / **3.20** | 1.42 / 2.31 / **4.50** |
| C-slod | 1.61 / 1.91 / **3.23** | 1.51 / 2.40 / **4.72** |

On a dense perspective street, CPU ≤ 4 ms holds in every variant; GPU ≤ 4 ms does not (best 4.50 ms). The gap goes to a weak-GPU mesh
LOD threshold (Loïc) or the ground's reception (TERRA). Pre-flight warned GPU 21 % busy before street-A.

**Tier-based reception** (lab `?recvtier=1`, multi-draw path). Each class gets a non-receiving twin mesh that shares the geometry
(+1 lit draw per class); instances are routed by tier, with near receiving and mid and beyond not. Functional, street 2 048, (C),
shadow LOD 40 m + PCF low, 1080p, GPU (same run): everyone receives 4.74–4.92 ms; tier-based 4.46 ms; nobody receives 4.28 ms.
Multi-draw calls 6 → 12 (lit + shadow, twins included). Image: `img/m3-street-recvtier.png`.
**Decision (mmo-main): the lab default is now shadow LOD 40 m + tier-based reception + PCF low** (`?shadowd=0`, `?recvtier=0`,
`?pcf=medium|high` restore the old behaviour for comparisons). Earlier M1 and M3 series ran with every character casting and
receiving at PCF high.

**Part swaps** (lab `?parts=1`, README §6.4). Each character is assembled from a seeded random Medium donor per slot group
(head + headwear + face + neck, body + back + waist + shoulders + tail, each arm, each leg), using lod0 unmerged templates split
by ASSET `part_slots`, so every part draws on the character's bone row. Functional run, not a D22 window: dev box, 1280×720,
Walking_A, CPU mixer, shadows on, median of 120 frames, all rows from one session (re-measured after the M3 review).

| N (distinct combinations) | (a) per-part instanced, `multidraw=0` | (b) multi-draw, one record per character | own merged template, multi-draw | merged per combination (baseline, analytic) |
|---|---|---|---|---|
| 10 (10) | 143 draws, 76 program switches, CPU 3.84 ms | 2 GL + 6 multi (142 sub-draws), CPU 1.79 ms | — | 20 draws |
| 100 (100) | 505 draws, 256 switches, CPU 9.98 ms | 2 GL + 6 multi (506 sub-draws), CPU 2.24 ms | 2 GL + 6 multi (102 sub-draws), CPU 1.80 ms | 200 draws |
| 500 (500) | 525 draws, 266 switches, CPU 13.86 ms | 2 GL + 6 multi (526 sub-draws), CPU 4.61 ms | 2 GL + 6 multi, CPU 4.30 ms | 1 000 draws + one merged mesh per combination |

- (a) behaves as designed: draws follow the distinct parts in use (≈ 260 lit + shadow, flat from 100 to 500) and not the
  combinations, but submitting them costs 4–10 ms CPU. It beats the baseline only above ≈ 260 combinations.
- (b) stays at 6 multi-draw calls whatever the variety; only the sub-draw count grows with distinct parts. **(b) is the design.**
- **One record per character** (mmo-main's challenge): an assembled character writes ONE instance record (placement, bone row,
  tint, colours, VAT) and each part an index entry pointing at it; a sub-draw flag in the base texture tells the shader to read
  through the index list (`dynIdxTex`, 4 entries per texel). Same session, n = 500: per-part records 5.84 ms, one record
  4.85 ms CPU. The variety now costs **+0.3 ms at 500 characters** (4.61 vs 4.30 own templates), down from +1.9.
  A runtime flag per sub-draw rather than a define: part and non-part templates share the class meshes, so one effect serves
  both. Parity (`web/scripts/partidx-check.mjs`, paused frame, n = 100): 0.061 % pixels differ, sub-draws and shadow instances
  identical, no instance dropped. `?partidx=0` keeps one full instance per part.
- Bugs found and fixed in the review, both affecting the earlier table:
  - **wrong bones**: KayKit characters order their skin slots differently (all 31 other donors differed from the first), and
    a part indexes the bone row by its own slots, so parts from a donor other than the first part's bound the wrong bones
    (loose limbs in the first image). Every donor is now remapped to one canonical skin (its `dynBones` rewritten after
    checking IBMs per joint, 1e-3, and the asset-local matrix);
  - **dropped parts**: the multi-draw slot table was sized for one part per instance and silently skipped what did not fit
    (242 sub-draws at n = 100 instead of 506). Slots are now counted per part and drops are reported (`multiDropped`, 0 here).
  - The first run also drew the donors' unused parts and the actors' own templates at the origin (+121 draws): unused parts are
    hidden at build and an assembled actor builds no template of its own.
- GPU not measured (no window). Image: `img/m3-part-swaps-100.png`.

**M3 code review** (2026-11-07: VAT, hit slot, shadow LOD, tier reception, multi-draw grow path, allocation work, part swaps).
Findings, all fixed:
- part swaps bound the wrong bones on every donor but the first;
- the multi-draw slot table dropped instances silently;
- VAT one-shots played n/(n−1) fast;
- a fading-out VAT locomotion clip ignored its rate;
- additive VAT rows of unmapped bones were zero;
- the VAT player listened for `death` (the contract says `die`) and ignored `revive`;
- `channel` was an event (the contract has `cast { kind }`);
- shadow observers and a material leaked on rebuild;
- a per-sub-draw object was allocated per frame, and seven map lookups ran per instance add;
- part-slot matching took the first prefix match.
Guards after the fixes: 56 unit tests, grow-check OK, multidraw-check and vat-check unchanged (VAT 0.19 % pixels), partidx parity
0.061 %, allocation **129 kB/frame = 7.7 MB/s at 60 fps** (AC 166.7 kB/frame; the AC is now per frame, so it does not depend on
machine load: 5/236 missed vsyncs during the run, CPU 20 % busy). Not changed: the bone-row texture uploads whole when any row is dirty
(near rows are scattered; a range upload needs row compaction, with no cost seen at 2 048).

## M4 — bench and play scene (in progress)

**Play scene** (lab `?play=1`, `web/src/bench/play.ts`; image `img/m4-play.png`). One keyboard character on the THROWAWAY bench
terrain (`src/bench/throwaway-terrain.ts`: ramps 10/20/30/40° to a 2 m plateau, stairs 0.2/0.3/0.4 m, a bumpy patch) moved by the
THROWAWAY mover (`src/bench/throwaway-mover.ts`: fixed 60 Hz, accel/decel, gravity, jump, step-up 0.4 m, slope limit 45° told
apart from stairs by a two-half gradient probe). Both are imported only by `bench/play.ts`; MOTOR and TERRA own the real ones.
Third-person camera; Tab cycles the stance. **Guard: `web/scripts/play-check.mjs`** sends real key presses and checks every event,
its acceptance by the mixer, the request on its layer, sequences, root motion, stances and combos (green).
- Vocabulary completed in the mixer (README §4.3, all rows ✅): dodge (4 directions), jump start → air loop → land, interact /
  use_item / pick_up / throw, tool (7 kinds; fish = cast → idle loop) + tool_end, sit chair / floor and lie (down chains into idle,
  `stand` plays the matching up clip), block_hit (additive, upper), cast raise / summon, emote names. Request-table keys and unknown
  parameter values are refused. Known rig gap: Flexing has no Medium clip, so `emote flex` is refused on Medium.
- **Root motion** (catalogue 48 `displacement`, scaled to the character like the speeds): the mixer removes the dodge's hips travel
  from the pose (weighted) and hands the travel to the host, which moves the root. Knight: back 0.82 m, front 0.33 m, left / right
  0.69 m, as published; hips stay within 1.6 cm of the root; no snap back at the end (unit test + play-check).
- **Stances** (`Mixer.setStance`, the `locomotion` event's stance): per-stance roles `role@stance` (idle for unarmed / 2h / bow /
  rifle, run for bow / rifle, block for shield, swings for unarmed / 1h / 2h / dual / bow / rifle / staff; shield fights 1h), the
  whole pose cross-fading over 0.3 s (no pop, unit test). Image: `img/m4-stances.png` (none → shield, from behind).
- **Combos**: `attack` while a swing plays starts the next swing from the clip's published `cancel` phase (catalogue 46; 0.6
  without one), one press queued; the combo wraps; a fresh press after it ends starts at swing 1. Mashing 1 in 1h plays swings
  1 → 2 → 3 → 4 (play-check, unit test).
- Bug found and fixed: the mover strafed the wrong way (local +x is the character's LEFT for a character facing +z), and the play
  scene negated the lateral velocity for the mixer; both fixed with a unit test on the convention (+ = left everywhere).

**RENDR extraction** (mmo-main, 2026-11-07): the static multi-draw core moved to `demo/MMORPG/RENDR` (`@mmorpg/rendr`, mmo-avatr
steward, TERRA consumer). AVATR keeps its skinned layer: `web/src/babylon/multidraw.ts` is now an adapter (class grouping, the
11-texel layout, the untextured group), and DynSkinPlugin reads its texels through RENDR's shader chunks (`mdTexel(k)`).
Extracting it found three core bugs, fixed in RENDR:
- The patched draw skipped Babylon's deferred render states (`applyStates`), so a mesh drew with the previous mesh's cull and
  depth state. AVATR got away with it because its merged meshes and the ground share one orientation; kit meshes drew inside out.
- The merged mesh did not inherit the side orientation.
- A material without a `ShadowDepthWrapper` cast shadows untransformed.
Parity after the switch:
- multidraw-check and vat-check: the multi-draw images are **byte-identical** to the pre-switch run. The reference images
  vary run to run: the CPU-skinned VAT reference spans 1 676–2 154 differing pixels over identical code, and the pre-switch
  1 770 lies inside that band.
- grow-check OK; partidx-check OK (0.076 %).
- Allocation guard 138 kB/frame (AC 166.7). The core's per-frame iterators were removed: 151.6 → 138.
- Engine draw counters now include the multi-draw calls (`_reportDrawCall`): 2 → 5 in those checks.

**Deterministic references** (mmo-main: a reference that varies 1 676–2 154 px over identical code is no oracle). Same page:
stable over time; each load: ~500 px different, always at thin parts' silhouettes. CPU state (bone rows, clocks, actor
assignment) hashed identical across loads. `?serial=1` made loads byte-identical, so a load-order race. Two sources:
- **Shared class materials**: cloned from whichever character finished loading first, keyed by metallic, roughness and emissive
  only. KayKit packs disagree on glTF `doubleSided` (adv / mm6 double-sided, mm4 / mm5 / skeletons not), so a whole class
  culled back faces or not, per load. The shared key now includes culling.
- **Draw order of coplanar parts** on the per-template path (eyes on faces): template meshes were created in completion order.
  Assets are now fetched and parsed concurrently, then actors are built serially in actor order (`?concurrent=1` keeps the
  old build). Load time unchanged: 941 vs 941 ms (n = 39), 884–951 vs 863–889 ms (n = 500).

The probe also showed the multi-draw class grouping was wrong for a minority: roughness is not uniform (0.2 / 0.4 / 0.5
measured), and culling differs, yet every character of a class rendered with the first part's values. Class meshes are now
per (texture array, roughness, culling): **7 instead of 3**. Results:
- multi-draw against per-template drops from 5 845 to **696 px (0.076 %)**; VAT against CPU is **0.185 %**;
- grow-check 0.000 %; partidx parity 0.000 %.
- Cost: multi-draw calls 3 → 8 (lit) in the 39-character check; part assemblies 6 → 14 (lit + shadow). The window #8
  crowd numbers predate the split; re-measure in the next window.
The image checks (`scripts/lib/parity.mjs`) now render each mode cold (fresh browser context) and warm. Both frames must be
byte-identical, then the modes must agree within a tolerance: multi-draw 0.1 %, VAT 0.2 %. Both green, both exit non-zero
on failure.

**Window #8 (2026-11-07), after the class split.**
- Crowd far, 2 048 on VAT, shadows: CPU 2.58 ms, GPU 3.30 ms (before the split 2.53 / 3.28). The SWG baseline still holds.
- Street C-slod at 500 / 1 000 / 2 048: CPU 2.01 / 2.50 / 3.95 ms.
- The street's fresh-check flagged the setup path (GPU 3.71 vs fresh 4.88 ms at 2 048). Reproduced off-window by grow-check at
  the gate's exact flags: **both paths drew garbage characters**, because `charrecv=0` makes a class mesh and its non-receiving
  twin use the same effect. Babylon's scene material cache then skipped the second mesh's bind, so it drew with the first one's
  base table (other instances' slots). A fourth latent RENDR core bug: the patched draw now binds the multi-draw textures on the
  current effect itself (RENDR test pins `_currentEffect`).
- The window's street GPU numbers are therefore void. Until a re-measure, the decision list uses the fresh figure, 4.88 ms.
- grow-check now covers exactly the gate's configurations: the street series parsed from `gate-m3.sh`, plus crowd far and near,
  at the gate's N (2 048 / 100). All 6 pass: counts identical, frames 0.000 % (one rerun of street-C-slod: 0.283 %, under the
  1 % bound).
- The crowd series' fresh-check URL now carries the options its setup applies (inst, custom, models, shadows). The 345 ms fresh
  load was a different scene.

**Window #9 (2026-11-07), street C-slod after the bind fix** (`gate-m3.sh street-C-slod`, 1080p, fresh-check on):

| N | CPU p50 | GPU p50 (gpu pass) | fresh check |
|---|---|---|---|
| 500 | 2.00 ms | 1.16 ms | ×1.10 |
| 1 000 | 2.47 ms | 1.98 ms | ×0.94 |
| 2 048 | 3.73 ms | **3.72 ms** | ×1.00 (fresh 3.71 ms) |

The fresh check now agrees. **Worst-case street at 2 048: CPU 3.73 ms, GPU 3.72 ms, both inside the 4 ms character budget.**
Windows #5 and #8 measured the street with the twin-bind bug (4.5–4.88 ms), so their street GPU numbers are superseded.

**Street determinism closed** (the 0.283 % grow-vs-fresh open item). Each path was deterministic on its own; they differed
only with shadows on and `charrecv=0`. A GL trace of one frame (texture bound on every sampler, render state, every uniform,
per draw) showed the class meshes drawing with a **shadow-receiving program** on the grow path. Cause: `setOptions`
rewrites the page URL from the lab state (`pushUrl`), and that serialiser dropped every parameter it did not own. Flags
read after the rewrite (`charrecv`, read at each MultiDraw construction) saw a different page.
- `serializeState` now keeps the parameters it does not own (unit test). A shared URL also reproduces the view again (R5).
- URL flags are read once at load.
- Street C-slod at 2 048 is now **byte-identical cold, warm, fresh and grown**: `web/scripts/street-check.mjs` (exits non-zero),
  using the shared harness's new grow mode.
- grow-check now requires byte-identical frames on all 6 gate configurations (was ≤ 1 %): green.
- On the way, DynSkin's own textures are also bound in the draw (RENDR's `bindTextures` hook). It was not the cause (the GL
  trace showed identical bindings), but it guards the scene material cache.
- Consequence for windows #8 / #9: the street's setup path measured characters **receiving** shadows (`charrecv=0` lost),
  while the fresh checks measured C-slod as specified. The decision figure, 3.72 ms GPU at 2 048, is therefore the receiving
  variant: conservative for C-slod.

**Socket check, catalogue 48** (`head_top`, `chest`, `feet`; `web/scripts/socket-report.mjs` numbers, `web/scripts/socket-sheet.mjs`
→ `img/m4-socket-check.png`; lab `?socketmarks=`). All 39 characters, Idle_A paused, each socket's world position against the
posed bounds and joints:
- `chest` OK on all 39: between the chest and head joints, in front of the chest joint, inside the bounds.
- `head_top` OK on 37: above the head joint, on the head axis, under the hat on hatted characters (0.81–0.94 h). On monstrosity
  and orcbrute it sits 7.5 / 4.5 cm above the posed bounds (minor).
- `feet` is **wrong for ground effects**: published on `hips` (pos 0, −0.41 m Medium / −1.04 m Large). At rest it is exactly on the
  ground; with animation it follows the pelvis. Idle_A: 1.4 cm below ground on Medium, 7–9 cm on the 7 Large characters (soles stay at
  0); Walking_A on barbarian_large: 5–16 cm below ground, bobbing every step. Proposed to ASSET: `feet` on the `root` joint
  (pos 0), which carries the character's placement without the pelvis motion.

## Open for the gate window


M2 CPU series with mixing at 1/10/50 characters; GPU re-measure in a clean window.
