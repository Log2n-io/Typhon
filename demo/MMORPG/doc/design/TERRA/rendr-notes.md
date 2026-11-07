# RENDR static multi-draw core — extraction notes (deferred, lighting plan item 1)

mmo-avatr's answers to the extraction proposal (2026-11-07). To apply when the RENDR step starts. AVATR reviews the API
sketch (TS signatures + the layout/writer callback) BEFORE any code is written.

**Scope of the shared core** (from AVATR's `web/src/babylon/multidraw.ts`, static part):

- merged mesh per class material, per-template index ranges, one `multiDrawElementsInstancedWEBGL` per pass (`_draw` override);
- `gl_DrawID` → base[] texture + `gl_InstanceID` → instance texture; the extension directive (`withDrawIdExtension`, createEffect wrapper);
- casters-first packing **and** the non-receiving twin (shadow reception split per instance);
- record + index indirection (`dynIdxTex`, base.g = 1 = indexed sub-draw): one instance record serves N sub-draws (multi-part props);
- the grow path (with AVATR's documented bug and fix) and the Babylon 9.26.2 pin test.

Not in the core: skinning, VAT, region colours (AVATR's specialisation on top).

**Defaults:** MAX_DRAWS 1024, 4 indices per idx texel, 1024 texels per idx row: keep. SLOTS_PER_ROW (128) becomes a
parameter injected as a shader define (the shader hardcodes `% 128` and `* 11` today: texel width must match texels per
slot); row width ≤ 4096 texels. TERRA's layout: 5 texels per slot (placement 4, UV offset + tint 1).

**Babylon 9.26.2 pitfalls:**

- A MaterialPluginBase must declare every define in `super()`, or `toString()` drops it.
- Defines are prepended after `processFinalCode`: test the code for `gl_DrawID`, never for `#define`.
- ShadowDepthWrapper builds its depth effect with a plain `engine.createEffect`: the directive needs the createEffect wrapper.
- Samplers go on the effect (`effect.setTexture`), not the UBO.
- A shared material keeps the textures it was built with: reset it when they are replaced (the grow bug).
- A merged or thin-instanced mesh has one bounding box: give it the whole kit box (`alwaysSelectAsActiveMesh`,
  `doNotSyncBoundingInfo`), or the light fits the shadow frustum to the origin.
- Remove shadow-generator observers on dispose (AVATR leaked one per rebuild).
- Count overflow: never skip silently; keep a `dropped` counter.
- `scene.clearCachedVertexData()` after the build frees ~350 MB of CPU copies, but `getVerticesData` returns null afterwards.
- `RawTexture.update` uploads the whole texture.
- `clone(…, true)` shares geometry; dispose with `dispose(false, false)`.
