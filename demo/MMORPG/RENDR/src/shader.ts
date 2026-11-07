/**
 * Shader side of the multi-draw core. A material plugin (RENDR's StaticInstancePlugin, AVATR's DynSkin) includes these
 * chunks under its `MDRAW` define; one plugin per material, so no cross-plugin ordering is needed.
 *
 * WebGL2 has no baseInstance (Chrome exposes WEBGL_multi_draw, not the base_instance variant), so instance data lives in
 * textures: slot = base[gl_DrawID] + gl_InstanceID; with base.g = 1 the slot is read through the index list (indexed
 * sub-draw: one record, N parts). Slot s occupies texels [(s % SPR) × TPS, …) of row ⌊s / SPR⌋.
 */
import type { AbstractMesh, BaseTexture, Effect } from '@babylonjs/core';

/** The instance layout: texels per slot (placement = texels 0-3 by contract) and slots per texture row. */
export interface InstanceLayout {
  readonly texelsPerSlot: number;
  /** Default 128; the row is slotsPerRow × texelsPerSlot texels wide and must stay ≤ 4096. */
  readonly slotsPerRow?: number;
}

export const DEFAULT_SLOTS_PER_ROW = 128;
export const IDX_TEXELS_PER_ROW = 1024; // 4 entries per texel

export function slotsPerRow(l: InstanceLayout): number {
  const spr = l.slotsPerRow ?? DEFAULT_SLOTS_PER_ROW;
  if (l.texelsPerSlot < 4) {
    throw new Error(`instance layout: ${String(l.texelsPerSlot)} texels per slot < 4 (placement takes texels 0-3)`);
  }
  if (spr * l.texelsPerSlot > 4096) {
    throw new Error(`instance layout: a row of ${String(spr)} × ${String(l.texelsPerSlot)} texels exceeds 4096`);
  }
  return spr;
}

/** Numeric defines the chunks read (declare them, with these defaults, in the plugin's `super()` defines). */
export function multiDrawDefines(l: InstanceLayout): { MDRAW_SPR: number; MDRAW_TPS: number } {
  return { MDRAW_SPR: slotsPerRow(l), MDRAW_TPS: l.texelsPerSlot };
}

/** Sampler names the chunks use (add them in the plugin's `getSamplers`). */
export const MD_SAMPLERS = ['mdInstTex', 'mdBaseTex', 'mdIdxTex'] as const;

/** Vertex definitions: samplers, `mdSlot`, `mdTexel(k)` (texel k of this instance), `mdPlacement()` (texels 0-3). */
export const MD_VERTEX_DEFINITIONS = `
#ifdef MDRAW
uniform highp sampler2D mdInstTex;
uniform highp sampler2D mdBaseTex;
uniform highp sampler2D mdIdxTex;
int mdSlot;
vec4 mdTexel(int k) {
  return texelFetch(mdInstTex, ivec2((mdSlot % MDRAW_SPR) * MDRAW_TPS + k, mdSlot / MDRAW_SPR), 0);
}
mat4 mdPlacement() {
  return mat4(mdTexel(0), mdTexel(1), mdTexel(2), mdTexel(3));
}
#endif
`;

/** Vertex main, first: resolves `mdSlot` (direct, or through the index list when base.g = 1). */
export const MD_VERTEX_MAIN_BEGIN = `
#ifdef MDRAW
{
  vec4 mdB = texelFetch(mdBaseTex, ivec2(gl_DrawID, 0), 0);
  mdSlot = int(mdB.r) + gl_InstanceID;
  if (mdB.g > 0.5) {
    int e = mdSlot >> 2;
    vec4 ix = texelFetch(mdIdxTex, ivec2(e % ${String(IDX_TEXELS_PER_ROW)}, e / ${String(IDX_TEXELS_PER_ROW)}), 0);
    int c = mdSlot & 3;
    mdSlot = int(c == 0 ? ix.r : c == 1 ? ix.g : c == 2 ? ix.b : ix.a);
  }
}
#endif
`;

/** The textures of one multi-draw mesh (set by MultiDraw, read by the plugins' bind). */
export interface MultiDrawTextures {
  readonly inst: BaseTexture;
  readonly base: BaseTexture;
  readonly idx: BaseTexture;
}

/** Registry: every mesh MultiDraw draws (class meshes and their twins) → its textures. */
export const multiDrawTextures = new WeakMap<AbstractMesh, MultiDrawTextures>();

/** Whether a mesh is drawn by MultiDraw (a plugin's `prepareDefines` sets MDRAW from it). */
export function isMultiDrawMesh(mesh: AbstractMesh): boolean {
  return multiDrawTextures.has(mesh);
}

/** Binds a multi-draw mesh's textures on the effect (samplers go on the EFFECT, not the UBO). */
export function bindMultiDraw(effect: Effect | null | undefined, mesh: AbstractMesh): boolean {
  const md = multiDrawTextures.get(mesh);
  if (!md || !effect) {
    return false;
  }
  effect.setTexture('mdInstTex', md.inst);
  effect.setTexture('mdBaseTex', md.base);
  effect.setTexture('mdIdxTex', md.idx);
  return true;
}

/**
 * The vertex source with `#extension GL_ANGLE_multi_draw : require` as its first directive. Babylon's WebGL2 engine
 * prepends `#version 300 es` AFTER `processFinalCode` runs, so a source without `#version` gets the directive at its very
 * top (it then lands right after the version line); one that has it gets it right after.
 */
export function withDrawIdExtension(code: string): string {
  const ext = '#extension GL_ANGLE_multi_draw : require\n';
  if (code.includes('GL_ANGLE_multi_draw')) {
    return code;
  }
  const m = /^#version[^\n]*\n/.exec(code);
  return m ? m[0] + ext + code.slice(m[0].length) : ext + code;
}
