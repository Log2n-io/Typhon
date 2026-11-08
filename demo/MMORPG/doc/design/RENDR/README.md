# RENDR — render core (design)

**Steward:** `mmo-avatr` — [session](https://claude.ai/code/session_01UCUestHmC75DWuUB3FNKFi), until RENDR gets its own session
**Date:** 2026-11-08 · **Version:** `@mmorpg/rendr` 0.1.4
**Status:** R0 ✅ · R1 ✅ · R2 ✅ · R3 ✅ · R4–R7 ⏸️ not started (roadmap, §8)
**Code-level README** (API detail, changelog, layout): [`RENDR/README.md`](../../../RENDR/README.md). This page says what RENDR
is and why; that one says how to call it.

## 1. Purpose

RENDR is the shared Babylon.js draw layer (module map L4, depends on the ASSET TS reader only). Today it does one thing:
**draws ∝ class materials, never ∝ objects × LOD levels × variants** (D21). Every template sharing a class material is merged
into one mesh and drawn with one `WEBGL_multi_draw` call per pass. Per-instance data (placement, tint, variant, module texels)
lives in textures, because WebGL2 has no base instance: `slot = base[gl_DrawID] + gl_InstanceID`, optionally through an index
list (one record, N parts).

Measured: 2 000 kit instances × 32 variants = **8 calls** (4 classes × lit + shadow) vs 950 with Babylon thin instances, parity
0.001 % (RENDR lab). TERRA's kit went from 58–71 to 5–6 draws per view (pixel parity 0.000 %), AVATR's 2 048-character
street to 6 draws.

## 2. Public API (0.1.4)

| Export | Role |
|---|---|
| `MultiDraw(scene, { templates, layout, slots, attributes, groupKey, groupAttributes?, fallback?, groupMaterial?, shadows?, bounds?, tierReception?, indexCapacity?, autoGrow?, bindTextures? })` | Merge per class, patched draw, instance/index textures, growth, shadow pass (casters packed first) |
| `md.update(source: DrawSource)` | Per frame (or once, static): `frame(t) → FrameView` (`count`, `casts`, `recv`, `indexed`, `refs`) + `write(t, i, dst, o)` + optional `records` |
| `md.setOrigin(x, y, z)` / `md.setBounds(min, max)` | Floating origin and per-frame box (D6, 0.1.3) |
| `md.ensureCapacity`, `capacity`, counters `lastCalls` / `lastSubDraws` / `lastShadowInstances` / `lastDropped` / drawn triangles, vertices, instances per pass | Growth and honest numbers (`lastDropped` must stay 0) |
| `StaticInstancePlugin(material, layout, { tintMax? })`, `STATIC_LAYOUT` (5 texels), `writeStatic` / `writeStaticYaw`, `packTint`, `TINT_WHITE` | Static props (TERRA's layout: placement 4 + UV offset, packed RGB tint, flags) |
| GLSL chunks `MD_VERTEX_DEFINITIONS`, `MD_VERTEX_MAIN_BEGIN`, `MD_SAMPLERS` (shader side: `mdTexel(k)`, `mdPlacement()`); `multiDrawDefines(layout)`, `bindMultiDraw(effect, mesh)`, `multiDrawTextures`, `withDrawIdExtension`, `patchCreateEffect`, `instanceParts(t)`, `isMultiDrawMesh`, `multiDrawSupported`; pure `packBatch` | Custom layouts: a module's own plugin reads its texels (AVATR: 11 texels) |

## 3. What RENDR owns, and what it does not

| RENDR owns | Stays in the module |
|---|---|
| Class merge, multi-draw submission, instance/index textures, growth, shadow casters / twin routing, floating origin of class meshes, the Babylon draw patches and their pins | **TERRA:** terrain patch (D24), road/wear field layer (D25), impostor pool (ASSET shader + arrays + A2C), sky, fog, water, lanterns, grass. **AVATR:** skinning, bone rows, VAT atlas, mixer, tiers, part assembly, character layer. Each brings its plugin and layout; RENDR never knows what a texel means beyond the placement |

The module map gives RENDR scene shell, streaming, sky and water too. None of that has moved; it moves only when a second
consumer needs it (rule: extract on the second use, as the multi-draw core was).

## 4. Consumers

| Consumer | Use | Status |
|---|---|---|
| TERRA | Static kit meshes per ASSET atlas (`kit-draw.ts`), `tintMax` 2, lazy template sets (group rebuild 1.5 ms) | ✅ integrated |
| AVATR | Skinned / VAT / part-assembly layer (`babylon/multidraw.ts`, 11 texels), twins for tier reception, index lists for part swaps; `setOrigin` in the S1 character layer | ✅ |
| CLINT | Indirectly, through TERRA's world view and `@mmorpg/avatr` | 🔄 slice 1 |

## 5. Decisions it implements

| Decision | How |
|---|---|
| **D6** large worlds | `setOrigin` / `setBounds`: class meshes at a floating origin, placements written relative to it in doubles. Geometry identical 15 km out vs at the origin (AVATR `layer-check.mjs`) |
| **D21** instancing first | The whole core: draws ∝ class materials, flat as instance count and variety grow; draw and state counters per pass |
| **D24** terrain patch | Not drawn by RENDR (TERRA owns the patch). RENDR's contract with it: props add draws per atlas, never per chunk |
| **D25** road / wear layer | Not drawn by RENDR: a texture layer sampled by TERRA's terrain shader, no geometry. Layer sampling that RENDR does serve is texture-array layers (ASSET character arrays on AVATR, per-instance layer in the texels) |

## 6. Pitfalls learned (Babylon 9.26.2, pinned by `RENDR/test/shader.test.ts` where testable)

**Bind / material-cache / effect-lifetime bugs (5):**
1. **Deferred render states.** Babylon applies cull/depth/colour states inside its own draw; a replaced `_draw` must call
   `engine.applyStates()` first, or kit meshes drew inside out after the ground.
2. **Scene material cache.** Babylon skips a material's bind when material and effect equal the previous mesh's, so two class
   meshes with one effect (a class mesh and its non-receiving twin) drew with one base table. Per-mesh textures are bound in the
   patched draw.
3. **Shadow depth wrapper.** Without a `ShadowDepthWrapper` on the class material, Babylon's default depth shader draws every
   instance untransformed at the origin; added when missing.
4. **Releasing a compiling effect.** Babylon's parallel-compile poll tests readiness before `_isDisposed`: a rebuild disposing the
   previous MultiDraw mid-compile logged `GL_INVALID_VALUE: glGetProgramiv` per effect (CLINT, models arriving mid-session;
   cold shader cache only). `dispose()` hides at once and frees after compilation (0.1.4).
5. **Stale shared materials.** Shared class materials keep the textures they were built with; a rebuild that replaces those
   textures (AVATR's grow path) must reset them, or skinning read a disposed texture (garbage triangles, 30 ms GPU).

**Others:**
- **Shadow casters under large-world rendering + auto-extend.** The directional light's auto-extend reads every caster's box,
  hidden and disabled ones too. A template parked at the world origin stretched the frustum to 19 km at 15 km out: no shadows.
  Templates leave the caster list once merged.
- **`alpha: false` with A2C impostors** (TERRA). An opaque canvas is required: a shader writing coverage or < 1 into alpha
  (alpha-to-coverage impostors) was composited over the page by the browser, halos and specks that `readPixels` never sees.
- **sRGB double decode** (TERRA impostors). On sRGB texture arrays the GPU decodes at sampling; a shader `toLinear` written for
  an encoded texture decodes twice (darker, more saturated, red impostors).
- **Merge per atlas** (TERRA). ASSET gives every material its own `KHR_texture_transform` into a shared atlas, so grouping by
  material saves nothing. Bake the transform into the UVs, one identity material per atlas, group by atlas.
- Side orientation is not inherited by a new Mesh (RH scenes load counter-clockwise); `GL_ANGLE_multi_draw` must be enabled in
  the final code, shadow-wrapper effects included; every plugin define is declared in `super()`; overflow is counted, never silent.

## 7. Tests and lab

- `npm test` (vitest, 15): packing (casters first, twin split, indexed entries, overflow), layout, writers, Babylon pin.
- Lab (R8): `npm run dev` → http://127.0.0.1:5351 (asset serve on 5300); `node scripts/lab-check.mjs` = parity vs thin
  instances, call count, 32 variants on the same calls, growth path, tintMax.
- In consumers: AVATR `multidraw-check`, `vat-check`, `partidx-check`, `street-check`, `layer-check`; TERRA's kit parity.

## 8. Roadmap and milestones

**Status legend:** ✅ done · 🔄 in progress · ⏸️ not started (reason given). Kept current in the same change as the work.

| # | Milestone | Status |
|---|---|---|
| R0 | Static multi-draw core extracted from AVATR M3 (0.1.0), fixes found while extracting | ✅ 2026-11-07 |
| R1 | Static-instance plugin with TERRA's layout; drawn-geometry counters (0.1.1); tints above 1 + typed-array merge (0.1.2); TERRA integrated (kit 58–71 → 5–6 draws) | ✅ 2026-11-07 |
| R2 | AVATR on RENDR: skinned / VAT / part layer, parity green | ✅ 2026-11-07 |
| R3 | Large-world floating origin (0.1.3), for AVATR's S1 character layer; safe dispose under parallel compile (0.1.4) | ✅ 2026-11-07, 0.1.4 2026-11-08 |
| R4 | **Shared light pool:** one budgeted pool of point lights for DUNGN torches and TERRA lanterns (both hit the 8-light material limit separately; DUNGN's big halls read dark) | ⏸️ not started: second consumer identified, waits for a go |
| R5 | **Field streaming:** per-chunk tiles or a camera-centred clipmap for world texture fields (D25's road field must stream before 64 km or the wear channel) | ⏸️ not started: TERRA's single texture holds at 16 km |
| R6 | **Impostor arrays in RENDR:** TERRA's array impostor pool (blocks of layers, one draw per block) as a shared piece | ⏸️ not started: one consumer so far |
| R7 | **WebGPU path** (D21 "later"): base instance and indirect draws remove the texture indirection | ⏸️ later |
