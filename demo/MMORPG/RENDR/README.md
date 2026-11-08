# RENDR — render core (`@mmorpg/rendr`)

**Design page** (purpose, ownership vs TERRA / AVATR, decisions, pitfalls, roadmap and milestones): [`doc/design/RENDR/README.md`](../doc/design/RENDR/README.md). This file is the code-level README.

**Steward:** mmo-avatr (author of the multi-draw core). **Consumers:** AVATR (skinned / VAT / part-assembly layer on top),
TERRA (static kit meshes, after its visual items). Layer L4 (module map): depends on ASSET's TS reader only (here only the
lab does, as a dev dependency).

**Status:** ✅ static multi-draw core extracted from AVATR M3 · ✅ static-instance plugin (TERRA's layout, API agreed with
mmo-terra 2026-11-07) · ✅ AVATR switched, parity green · ⏸️ TERRA integration (after its visual items) · scene shell,
streaming, sky, water: not started (module map).

## What it does

Every template (a kit piece, a LOD level, a character part) that shares a class material is concatenated into ONE merged
mesh, drawn with ONE `WEBGL_multi_draw` call per pass: one sub-draw per (template mesh × sub-material) that has instances
this frame. Draws become ∝ class materials, not models × levels × variants. Instance data lives in textures (WebGL2 has no
baseInstance): `slot = base[gl_DrawID] + gl_InstanceID`, optionally through an index list (one record, N parts).

Measured (lab, `scripts/lab-check.mjs`, 2 000 instances of 4 forest families × 32 colour variants + RGB tints): **8 multi-draw
calls per frame** (4 classes × lit + shadow) whatever the variety, against 950 draws for Babylon's thin instances of the same
templates; pixel parity with that reference **0.001 %** (paused frame, base variants), nothing dropped.

## API

```ts
import { MultiDraw, StaticInstancePlugin, STATIC_LAYOUT, writeStaticYaw, packTint, type DrawSource, type FrameView } from '@mmorpg/rendr';

// 1. your material gets the plugin (static case) — or your own plugin includes MD_VERTEX_DEFINITIONS / MD_VERTEX_MAIN_BEGIN
new StaticInstancePlugin(material, STATIC_LAYOUT);
// 2. one MultiDraw over your templates
const md = new MultiDraw(scene, {
  templates,                                   // { meshes: Mesh[] }, at the origin, not drawn themselves
  layout: STATIC_LAYOUT,                       // texels per slot; placement = texels 0-3 by contract
  slots: 65536,                                // initial capacity; autoGrow (default) grows ×1.5 beyond a frame's need
  attributes: [['position', 3], ['normal', 3], ['uv', 2]],
  groupKey: (p) => String(p.mat.uniqueId),     // which parts share a class mesh
  shadows, bounds,                             // the whole draw box (shadow frustum fitting)
});
// 3. each frame (or once for a static scene): your culled instances
md.update({ frame: (t) => view.get(t) ?? null, write: (t, i, dst, o) => writeStaticYaw(dst, o, x, y, z, yaw, s, uOff, vOff, packTint(r, g, b)) });
```

- **`FrameView`** per template: `count`, `casts` (1 = into the shadow map; casters are packed first, the shadow pass draws that
  prefix; no caster = no shadow draw), `recv` (only with `tierReception`: a non-receiving twin per class), `indexed` + `refs`
  (entries are record ids; `DrawSource.records` writes the records at slots [0, R)).
- **Static layout** (`STATIC_LAYOUT`, 5 texels): placement 4 + texel 4 = (uOffset, vOffset, packed RGB tint, flags). The UV
  offset applies AFTER the material's texture transform, to the albedo UV only (ASSET `variant_uv_offset`). The tint is
  r × 65536 + g × 256 + b (24 bits, exact in float32), decoded with `int(v)` (never `int(v + 0.5)`: above 2^23 it rounds to
  even). Tints above 1: `{ tintMax }` on the plugin and the same value to `packTint` / `writeStatic` (step = tintMax / 255;
  lab-check renders tintMax 2 against 1).
- **ASSET atlases** (TERRA's finding): every ASSET material carries its own KHR_texture_transform into a shared atlas, so grouping
  by material makes one class per asset and saves nothing. Bake the transform into each template's UVs (uv' = M·(u, v, 1)), give
  the templates one shared identity-transform material per atlas, and group by atlas; `variant_uv_offset` still applies after.
- **Counters** (per frame): `lastCalls`, `lastSubDraws`, `lastShadowInstances`, `lastDropped` (must stay 0), what was drawn per
  pass (`lastTriangles`, `lastVertices`, `lastInstances`, `lastShadowTriangles`, `lastShadowVertices`: Babylon's
  `getActiveIndices()` counts a class mesh's merged index buffer once whatever the instances), `grows`,
  `capacity`; `ensureCapacity(slots, indexEntries)` grows by hand when `autoGrow: false`.
- **Large worlds (D6):** `setOrigin(x, y, z)` puts every class mesh and twin at a floating origin near the camera; write
  placements relative to it (subtracted in doubles). Babylon offsets each mesh's world matrix by the scene's floating origin, never
  the instance data. `setBounds(min, max)` (origin-relative) gives the class meshes this frame's box: culling and the light's
  shadow fit. Keep templates out of the shadow casters: the auto-extend reads every caster's box, hidden or disabled ones too, and
  a template's sits at the world origin (AVATR, 15 km out: frustum 19 km wide, no shadows).
- **Custom layouts** (AVATR: 11 texels): your plugin declares `MDRAW`, `MDRAW_SPR`, `MDRAW_TPS` (`multiDrawDefines(layout)`) in
  `super()`, adds `MD_SAMPLERS`, includes the two chunks and reads `mdTexel(k)` / `mdPlacement()`; `bindMultiDraw(effect, mesh)`
  in `bindForSubMesh`.

## Babylon 9.26.2 coupling and pitfalls (pinned by `test/shader.test.ts`)

- The class mesh's `_draw` is replaced: Babylon has bound effect, uniforms and geometry; the patch must call
  **`engine.applyStates()`** first (Babylon defers cull / depth / colour states until its own draw applies them; skipping it
  drew kit meshes inside out after the ground, found in this lab) and `_reportDrawCall()` (honest draw counters).
- Per-mesh textures are bound **in the patched draw** on `engine._currentEffect`: Babylon skips a material's bind when material
  and effect equal the previous mesh's, so two class meshes with the same effect (a class mesh and its twin when neither
  receives shadows) drew with one base table (AVATR street series, window #8).
- A new Mesh does not inherit the glTF meshes' **side orientation** (RH scenes load them counter-clockwise): copied from the
  group, parts must agree.
- The shadow pass needs a **`ShadowDepthWrapper`** on the class material (else Babylon's default depth shader draws every
  instance untransformed at the origin): added when missing.
- `#extension GL_ANGLE_multi_draw : require` is inserted when the code uses `gl_DrawID` (defines are prepended later), through
  the material's `processFinalCode` and an `engine.createEffect` wrapper (the shadow depth wrapper builds effects without hooks).
- Every define of a `MaterialPluginBase` must be declared in `super()`; samplers go on the effect, not the UBO.
- A merged mesh keeps ONE bounding box: pass `bounds` (the light fits its shadow frustum to it).
- Shared materials keep the textures they were built with (AVATR's grow-path bug): reset them when you rebuild what they bind.
- Overflow is never silent (`lastDropped`); observers and owned materials are released in `dispose`.
- **Never release a compiling effect:** Babylon's `Effect._checkIsReady` tests readiness before `_isDisposed`, so a rebuild that
  disposes the previous MultiDraw while its shaders compile (parallel compile, cold cache) logs `GL_INVALID_VALUE: glGetProgramiv`
  per effect. `dispose()` waits for the engine's compiled-effect registry to be ready (cap 30 s) before freeing.

## Layout

```
RENDR/
  src/pack.ts            per-frame packing (pure, unit-tested): casters first, twin split, indexed entries, overflow
  src/shader.ts          instance layout, GLSL chunks, texture registry, extension directive
  src/multidraw.ts       MultiDraw: merge per class, patched draw, textures, growth, shadows
  src/static-plugin.ts   StaticInstancePlugin + writers (TERRA's layout)
  lab/main.ts            R8 lab page (`npm run dev`, http://127.0.0.1:5351; asset serve on 5300)
  scripts/lab-check.mjs  parity vs thin instances, calls, variants, growth path → img/lab-variants-tints.png
  test/                  vitest: packing, layout, writers, Babylon pin
```

`npm test` (15 tests) · `npm run typecheck` · `npm run dev` then `node scripts/lab-check.mjs`.

## Changelog

- **0.1.4** (2026-11-08): `dispose()` leaves the scene at once (meshes disabled, out of every shadow map) and frees GPU objects only
  when no effect is still compiling. Releasing a compiling effect made Babylon's parallel-compile poll query a deleted program:
  12-84× `GL_INVALID_VALUE: glGetProgramiv` when models arrive mid-session (CLINT; AVATR `layer.html?late=8`, cold shader cache),
  0 with this. Affects every consumer that rebuilds (TERRA's lazy groups too).
- **0.1.3** (2026-11-07): `setOrigin` / `setBounds` (floating origin for large worlds, AVATR's character layer; geometry identical
  15 km out vs the origin, AVATR `layer-check.mjs`). No change to the merge, the packing or the shaders.
- **0.1.2** (2026-11-07): tints above 1 (TERRA: props to 1.14, grass accents 1.10): `new StaticInstancePlugin(mat, layout, { tintMax })` +
  `packTint(r, g, b, tintMax)` / `writeStatic(…, flags, tintMax)`, q = round(x / tintMax × 255), decoded × tintMax / 255; the same
  value on both sides. Default 1 = the 0.1.1 encoding and shader byte for byte.
  Class-mesh merge on typed arrays (sized first, then filled; was number[] pushes per float): 183 templates, 59k vertices,
  NullEngine, median 28 → 9 ms (min 14 → 2.6 ms). TERRA rebuilds a group when a lazily loaded asset arrives: forest group 11 → 1.5 ms per rebuild (TERRA-measured), so no
  incremental `addTemplates`.
- **0.1.1** (2026-11-07): drawn-geometry counters per pass (triangles = indexCount / 3 × instances per sub-draw, vertices = the range's distinct vertices × instances). The weak-GPU analysis found AVATR's probe reporting 2.2 M triangles at every N from `getActiveIndices()`.
- **0.1.0** (2026-11-07): extracted from AVATR M3 (`AVATR/web/src/babylon/multidraw.ts`); fixes found while extracting:
  deferred render states, side orientation, shadow depth wrapper, per-frame counters; static plugin with TERRA's layout;
  autoGrow; no shadow draw without casters; per-mesh textures bound in the draw (scene material cache). AVATR switched: multi-draw images byte-identical, grow-check, partidx-check green.
