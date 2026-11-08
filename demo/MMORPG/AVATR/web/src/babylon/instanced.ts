/**
 * Instanced characters on a shared dynamic bone texture (README §6.4, D21).
 *
 * - One `ModelTemplate` per character model: its parts merged into skeleton-less meshes carrying the skin as custom
 *   vertex attributes (`dynBones`, `dynWeights`), plus the core data to animate it (joints, topology, rest, IBMs).
 * - One `BoneRows` texture (RGBA32F): row r = 24 bone matrices (4 texels each) of the character in slot r, written by
 *   the pose core each frame (`W × IBM`, the same product as the direct path, already verified against Babylon).
 * - Each template mesh is drawn ONCE, thin-instanced: per instance a placement matrix and its bone row (`dynRow`).
 *   Babylon culls a thin-instanced mesh as one box, so culling is ours: per-instance sphere vs frustum, compacted.
 *
 * Draws ∝ distinct (template mesh × material), not characters. Shadows use the same skinning (ShadowDepthWrapper).
 */
import {
  type AbstractMesh,
  BoundingInfo,
  Vector3,
  Frustum,
  type Material,
  MaterialPluginBase,
  Matrix,
  Mesh,
  MultiMaterial,
  type Plane,
  RawTexture,
  type Scene,
  ShadowDepthWrapper,
  type ShadowGenerator,
  type SubMesh,
  Texture,
  type UniformBuffer,
  VertexBuffer,
  type AbstractEngine,
} from '@babylonjs/core';
import { applyFlagsShading, characterLayer, type CharacterArray } from '@mmorpg/asset/babylon';
import type { AssetCatalogue } from '@mmorpg/asset';
import type { BaseTexture, Effect } from '@babylonjs/core';
import { MD_SAMPLERS, MD_VERTEX_DEFINITIONS, MD_VERTEX_MAIN_BEGIN, bindMultiDraw, isMultiDrawMesh, multiDrawDefines } from '@mmorpg/rendr';
import { mul, type Topology } from '../core/skeleton';
import type { Pose, JointSet } from '../core/pose';
import type { RestMap } from '../core/retarget';
import { loadCharacter } from './character';

/** All regions; the first four are remappable, in instance-colour order (README §3). Others keep their colour. */
export const REGIONS = ['skin', 'hair', 'shirt', 'pants', 'accent', 'metal', 'fixed'] as const;

/** A published region cell (ASSET `regions`). */
export interface RegionCell {
  readonly rect: readonly [number, number, number, number];
  readonly region: string;
  /** The cell's published `base_lum` (mean linear luminance): the shader keeps its shading as colour × lum(a) / base. */
  readonly base: number;
}

/** UV transform of the material's base-colour texture (KHR_texture_transform: curated GLBs quantize UVs, gltfpack). */
interface UvTransform {
  readonly uScale: number;
  readonly vScale: number;
  readonly uOffset: number;
  readonly vOffset: number;
}

/**
 * Per-vertex region data for vertices [start, start + count), written into `out`: x = region index (REGIONS; 0..3
 * remapped, -1 = no cell), y = the cell's base luminance. `xf` = that range's material texture transform.
 */
function regionAttribute(
  cells: readonly RegionCell[],
  uvs: Float32Array,
  out: Float32Array,
  start: number,
  count: number,
  xf: UvTransform | null,
): void {
  for (let i = start; i < start + count; i++) {
    // Raw UVs are quantized on curated GLBs; the texture transform dequantizes them (u' = u·scale + offset). Ignoring it
    // put every vertex of a curated character in the atlas's first cell.
    const u = (uvs[i * 2] ?? 0) * (xf?.uScale ?? 1) + (xf?.uOffset ?? 0);
    const v = (uvs[i * 2 + 1] ?? 0) * (xf?.vScale ?? 1) + (xf?.vOffset ?? 0);
    out[i * 2] = -1;
    out[i * 2 + 1] = 1;
    for (const c of cells) {
      const [u0, v0, u1, v1] = c.rect;
      if (u >= u0 && u < u1 && v >= v0 && v < v1) {
        out[i * 2] = (REGIONS as readonly string[]).indexOf(c.region); // -1 for an unknown label: kept, shown grey in debug
        out[i * 2 + 1] = c.base;
        break;
      }
    }
  }
}

/** Texture transform of a material's base-colour texture (PBR albedo or Standard diffuse), null when untextured. */
function uvTransformOf(mat: Material | null | undefined): UvTransform | null {
  const t = mat as unknown as { albedoTexture?: UvTransform | null; diffuseTexture?: UvTransform | null } | null;
  return t?.albedoTexture ?? t?.diffuseTexture ?? null;
}
import type { AssetLibrary, RigName } from './library';

export const BONES_PER_ROW = 24;
const ROW_FLOATS = BONES_PER_ROW * 16;

/** The shared bone texture: one row per live character. */
export class BoneRows {
  readonly data: Float32Array;
  readonly texture: RawTexture;
  /** Region debug view (labelling): flat colour per region instead of the texture. Shared by every template. */
  regionDebug = false;
  /** Rows written since the last upload (min..max inclusive), −1 when clean. */
  private dirtyMin = -1;
  private dirtyMax = -1;

  constructor(scene: Scene, readonly capacity: number) {
    this.data = new Float32Array(capacity * ROW_FLOATS);
    this.texture = RawTexture.CreateRGBATexture(this.data, BONES_PER_ROW * 4, capacity, scene, false, false, Texture.NEAREST_SAMPLINGMODE, 1 /* FLOAT */);
    this.texture.name = 'avatr-bone-rows';
  }

  /** Writes slot `row`'s bone matrices: for every bone slot s, `world[joint(s)] × ibm[s]`. */
  write(row: number, world: Float32Array, boneJoint: Int16Array, ibm: Float32Array): void {
    const base = row * ROW_FLOATS;
    for (let s = 0; s < boneJoint.length; s++) {
      const j = boneJoint[s] ?? -1;
      if (j >= 0) {
        mul(world, j * 16, ibm, s * 16, this.data, base + s * 16);
      }
    }
    this.dirtyMin = this.dirtyMin < 0 ? row : Math.min(this.dirtyMin, row);
    this.dirtyMax = Math.max(this.dirtyMax, row);
  }

  /** Uploads the dirty rows (whole texture today; a contiguous sub-range upload is the next measured step). */
  upload(): number {
    if (this.dirtyMin < 0) {
      return 0;
    }
    const t0 = performance.now();
    this.texture.update(this.data);
    this.dirtyMin = this.dirtyMax = -1;
    return performance.now() - t0;
  }
}

export const DYN_UNIFORMS = `#ifdef DYNSKIN
uniform float dynRowsHeight;
uniform float dynRegionDebug;
#endif`;

/** Skinning from the shared bone texture by per-instance row (cf. SWG `CrowdSkinPlugin`, same lessons applied). */
/**
 * Character texture arrays (ASSET revision 27, `loadCharacterArrays`): when set, templates sample one sRGB 2D-array
 * texture per class with a per-vertex layer, their UV transforms baked into the UVs, and share ONE material per
 * (class, metallic, roughness): texture binds and program switches drop from per-character to per-class (D21).
 */
let arrayState: { readonly catalogue: AssetCatalogue; readonly arrays: ReadonlyMap<string, CharacterArray> } | null = null;

/** Multi-draw (RENDR core, `babylon/multidraw.ts`): the instance layout DynSkin reads through RENDR's chunks. */
const MD_DEFS = multiDrawDefines({ texelsPerSlot: 11 });
/** The VAT atlas (babylon/vat.ts) sampled by DYNMULTI instances whose VAT flag is set; null = no VAT tier. */
export const vatState: { texture: BaseTexture | null } = { texture: null };
const sharedMaterials = new Map<string, Material>();
/**
 * Drops the shared class materials: each holds a DynSkin plugin bound to the BoneRows it was built with, so every rebuild
 * that replaces the bone-row texture must reset them (the grow path, setCount, kept the first build's materials and
 * skinned from a disposed texture: garbage triangles, 30 ms GPU against 5.6 on a fresh load).
 */
export function resetSharedMaterials(): void {
  for (const m of sharedMaterials.values()) {
    m.dispose();
  }
  sharedMaterials.clear();
}

export function setCharacterArrays(catalogue: AssetCatalogue, arrays: readonly CharacterArray[] | null): void {
  arrayState = arrays ? { catalogue, arrays: new Map(arrays.map((a) => [a.key, a])) } : null;
  for (const m of sharedMaterials.values()) {
    m.dispose();
  }
  sharedMaterials.clear();
}

/**
 * Skinning-cost toggles (`?vskin=`, same binary; weak-GPU attribution, report "Weak GPU"): 0 `full` (4 influences), 1 `skip`
 * (zero-weight influences skipped: the DEFAULT since the M4 attribution run, street 2 048 GPU 46.5 → 32.7 ms), 2 `one` (first
 * influence only), 3 `off` (no bone fetch: bind pose), 4 `nolerp` (VAT: frame A0 only, no frame lerp, crossfade or hit).
 * 2-4 are measurement modes, not shippable looks.
 */
export const VSKIN_MODES = ['full', 'skip', 'one', 'off', 'nolerp'] as const;
const VSKIN: number = (() => {
  const v = typeof location === 'undefined' ? null : new URLSearchParams(location.search).get('vskin');
  const i = VSKIN_MODES.indexOf((v ?? 'skip') as (typeof VSKIN_MODES)[number]);
  return i < 0 ? 1 : i;
})();

export class DynSkinPlugin extends MaterialPluginBase {
  constructor(
    material: Material,
    private readonly rows: BoneRows,
    /** Array mode: the class's 2D-array albedo (the material's own albedo texture is dropped). */
    private readonly array: BaseTexture | null = null,
  ) {
    // every define must be declared here, or toString() drops it (RENDR's MDRAW* included)
    super(material, 'DynSkin', 200, { DYNSKIN: false, DYNARRAY: false, DYNMULTI: false, DYNVSKIN: 0, MDRAW: false, MDRAW_SPR: MD_DEFS.MDRAW_SPR, MDRAW_TPS: MD_DEFS.MDRAW_TPS });
    this._enable(true);
  }

  override getClassName(): string {
    return 'DynSkinPlugin';
  }

  /**
   * Every texture this plugin samples, on `effect`: called by RENDR in the patched draw (lit and shadow passes), because
   * Babylon skips `bindForSubMesh` when material and effect repeat and the units then hold an earlier draw's textures.
   */
  bindTextures(effect: Effect): void {
    effect.setTexture('dynRowsTex', this.rows.texture);
    if (this.array) {
      effect.setTexture('dynArray', this.array);
    }
    effect.setTexture('dynVatTex', vatState.texture ?? this.rows.texture);
  }

  override prepareDefines(defines: Record<string, unknown>, _scene: Scene, mesh: AbstractMesh): void {
    defines['DYNSKIN'] = true;
    defines['DYNVSKIN'] = VSKIN;
    defines['DYNARRAY'] = this.array !== null;
    const md = isMultiDrawMesh(mesh);
    defines['DYNMULTI'] = md;
    defines['MDRAW'] = md;
    defines['MDRAW_SPR'] = MD_DEFS.MDRAW_SPR;
    defines['MDRAW_TPS'] = MD_DEFS.MDRAW_TPS;
  }

  override getAttributes(attributes: string[], _scene: Scene, mesh: AbstractMesh): void {
    attributes.push('dynBones', 'dynWeights', 'dynRegion');
    if (!isMultiDrawMesh(mesh)) {
      // the bone row rides in dynTint.a: a separate `dynRow` attribute made 17 with ASSET's flags buffer (> 16, WebGL2's
      // minimum MAX_VERTEX_ATTRIBS: "Too many attributes (flags)" on the per-template path, `multidraw=0`)
      attributes.push('dynTint', 'dynCol0', 'dynCol1', 'dynCol2');
    }
    if (this.array) {
      attributes.push('dynLayer');
      if (!attributes.includes('uv')) {
        attributes.push('uv');
      }
    }
  }

  override getSamplers(samplers: string[]): void {
    samplers.push('dynRowsTex', 'dynArray', 'dynVatTex', ...MD_SAMPLERS);
  }

  override getUniforms(): { ubo: { name: string; size: number; type: string }[]; vertex: string; fragment: string } {
    // Declared for both paths: some user agents disable UBOs (SWG finding).
    return {
      ubo: [
        { name: 'dynRowsHeight', size: 1, type: 'float' },
        { name: 'dynRegionDebug', size: 1, type: 'float' },
      ],
      vertex: DYN_UNIFORMS,
      fragment: DYN_UNIFORMS,
    };
  }

  override bindForSubMesh(uniformBuffer: UniformBuffer, _scene: Scene, _engine: AbstractEngine, subMesh: SubMesh): void {
    uniformBuffer.updateFloat('dynRowsHeight', this.rows.capacity);
    uniformBuffer.updateFloat('dynRegionDebug', this.rows.regionDebug ? 1 : 0);
    // On the EFFECT: a sampler is not a UBO member (SWG: UBO-only binding left every matrix zero).
    subMesh.effect?.setTexture('dynRowsTex', this.rows.texture);
    if (this.array) {
      subMesh.effect?.setTexture('dynArray', this.array);
    }
    if (bindMultiDraw(subMesh.effect, subMesh.getMesh())) {
      // without a VAT atlas the sampler still needs a float texture bound (never sampled: every VAT flag is 0)
      subMesh.effect?.setTexture('dynVatTex', vatState.texture ?? this.rows.texture);
    }
  }

  override getCustomCode(shaderType: string): Record<string, string> | null {
    if (shaderType === 'fragment') {
      // Per-instance customisation (README §3): a tint today; the region remap (mask × 4 colours) replaces it once
      // region masks exist. Either way it is instance data: zero extra draws (D21).
      return {
        CUSTOM_FRAGMENT_DEFINITIONS: `
#ifdef DYNSKIN
varying vec4 vDynTint;
varying vec2 vDynRegion;
varying vec3 vDynColour;
#endif
#ifdef DYNARRAY
uniform highp sampler2DArray dynArray;
varying vec2 vDynUV;
varying float vDynLayer;
#endif
`,
        CUSTOM_FRAGMENT_UPDATE_ALBEDO: `
#ifdef DYNARRAY
// sRGB array: the hardware returns linear values (no gamma conversion here)
surfaceAlbedo *= texture(dynArray, vec3(vDynUV, vDynLayer)).rgb;
#endif
#ifdef DYNSKIN
if (vDynRegion.x > -0.5 && vDynRegion.x < 3.5 && vDynColour.r >= 0.0) {
  float lumA = dot(surfaceAlbedo, vec3(0.2126, 0.7152, 0.0722));
  surfaceAlbedo = vDynColour * (lumA / vDynRegion.y);
}
surfaceAlbedo *= vDynTint.rgb;
if (dynRegionDebug > 0.5) {
  int r = int(floor(vDynRegion.x + 0.5)); // floor: int() truncates -1 + 0.5 to 0 (unlabelled showed as skin)
  // skin pink, hair yellow, shirt red, pants blue, accent green, metal grey, fixed black, unlabelled magenta
  surfaceAlbedo = r == 0 ? vec3(1.0, 0.55, 0.55) : r == 1 ? vec3(1.0, 0.85, 0.1) : r == 2 ? vec3(0.85, 0.1, 0.1)
    : r == 3 ? vec3(0.1, 0.25, 0.9) : r == 4 ? vec3(0.1, 0.75, 0.2) : r == 5 ? vec3(0.55, 0.55, 0.6)
    : r == 6 ? vec3(0.03, 0.03, 0.03) : vec3(1.0, 0.0, 1.0);
}
#endif
`,
      };
    }
    if (shaderType !== 'vertex') {
      return null;
    }
    return {
      CUSTOM_VERTEX_MAIN_END: `
#ifdef DYNARRAY
vDynUV = uv;
vDynLayer = dynLayer;
#endif
#ifdef DYNSKIN
vDynTint = dynTint;
vDynRegion = dynRegion;
int slot = int(dynRegion.x + 0.5);
vDynColour = slot == 0 ? dynCol0.rgb : slot == 1 ? vec3(dynCol0.a, dynCol1.rg) : slot == 2 ? vec3(dynCol1.ba, dynCol2.r) : dynCol2.gba;
#endif
`,
      CUSTOM_VERTEX_DEFINITIONS: `
#ifdef DYNARRAY
#ifndef UV1
attribute vec2 uv;
#endif
attribute float dynLayer;
varying vec2 vDynUV;
varying float vDynLayer;
#endif
#ifdef DYNSKIN
uniform highp sampler2D dynRowsTex;
attribute vec4 dynBones;
attribute vec4 dynWeights;
attribute vec2 dynRegion;
${MD_VERTEX_DEFINITIONS}
#ifdef DYNMULTI
float dynRow;
vec4 dynTint;
vec4 dynCol0;
vec4 dynCol1;
vec4 dynCol2;
mat4 dynPlace;
uniform highp sampler2D dynVatTex;
vec4 dynVatA; // rowA0, rowA1, tA, wB
vec4 dynVatB; // rowB0, rowB1, tB, on
vec4 dynVatH; // additive hit (option (b)): rowH0, rowH1, tH, wH
mat4 dynVatRow(float row, float bone) {
  int k = textureSize(dynVatTex, 0).x / 96;
  int r = int(row);
  ivec2 p = ivec2((r % k) * 96 + int(bone) * 4, r / k);
  return mat4(texelFetch(dynVatTex, p, 0), texelFetch(dynVatTex, p + ivec2(1, 0), 0),
              texelFetch(dynVatTex, p + ivec2(2, 0), 0), texelFetch(dynVatTex, p + ivec2(3, 0), 0));
}
#else
attribute vec4 dynTint; // rgb tint, a = bone row
#define dynRow dynTint.a
attribute vec4 dynCol0;
attribute vec4 dynCol1;
attribute vec4 dynCol2;
#endif
varying vec4 vDynTint;
varying vec2 vDynRegion;
varying vec3 vDynColour;
mat4 dynBone(float bone) {
#ifdef DYNMULTI
  if (dynVatB.w > 0.5) {
#if DYNVSKIN == 4
    return dynVatRow(dynVatA.x, bone);
#endif
    // VAT tier: lerp the two baked frames of clip A, then crossfade toward the fading-out clip B
    mat4 a = dynVatRow(dynVatA.x, bone) * (1.0 - dynVatA.z) + dynVatRow(dynVatA.y, bone) * dynVatA.z;
    if (dynVatA.w > 0.0 && dynVatB.x >= 0.0) {
      mat4 b = dynVatRow(dynVatB.x, bone) * (1.0 - dynVatB.z) + dynVatRow(dynVatB.y, bone) * dynVatB.z;
      a = a * (1.0 - dynVatA.w) + b * dynVatA.w;
    }
    if (dynVatH.w > 0.0) {
      // S_base · lerp(I, D, w): the baked hit delta on top of the base clip (rows already masked per bone)
      mat4 d = dynVatRow(dynVatH.x, bone) * (1.0 - dynVatH.z) + dynVatRow(dynVatH.y, bone) * dynVatH.z;
      a = a * (mat4(1.0) * (1.0 - dynVatH.w) + d * dynVatH.w);
    }
    return a;
  }
#endif
  ivec2 p = ivec2(int(bone) * 4, int(dynRow));
  return mat4(texelFetch(dynRowsTex, p, 0), texelFetch(dynRowsTex, p + ivec2(1, 0), 0),
              texelFetch(dynRowsTex, p + ivec2(2, 0), 0), texelFetch(dynRowsTex, p + ivec2(3, 0), 0));
}
#endif
`,
      CUSTOM_VERTEX_MAIN_BEGIN: `${MD_VERTEX_MAIN_BEGIN}
#ifdef DYNMULTI
{
  // RENDR resolved mdSlot (direct or through the index list); AVATR's 11 texels: placement 4, tint + row, colours 3, VAT 3
  dynPlace = mdPlacement();
  vec4 t4 = mdTexel(4);
  dynTint = vec4(t4.rgb, 1.0);
  dynRow = t4.a;
  dynCol0 = mdTexel(5);
  dynCol1 = mdTexel(6);
  dynCol2 = mdTexel(7);
  dynVatA = mdTexel(8);
  dynVatB = mdTexel(9);
  dynVatH = mdTexel(10);
}
#endif
`,
      CUSTOM_VERTEX_UPDATE_POSITION: `
#ifdef DYNSKIN
#if DYNVSKIN == 3
mat4 dynM = mat4(1.0);
#elif DYNVSKIN == 2
mat4 dynM = dynBone(dynBones.x);
#elif DYNVSKIN == 1
mat4 dynM = dynBone(dynBones.x) * dynWeights.x;
if (dynWeights.y > 0.0) { dynM += dynBone(dynBones.y) * dynWeights.y; }
if (dynWeights.z > 0.0) { dynM += dynBone(dynBones.z) * dynWeights.z; }
if (dynWeights.w > 0.0) { dynM += dynBone(dynBones.w) * dynWeights.w; }
#else
mat4 dynM = dynBone(dynBones.x) * dynWeights.x + dynBone(dynBones.y) * dynWeights.y
          + dynBone(dynBones.z) * dynWeights.z + dynBone(dynBones.w) * dynWeights.w;
#endif
#ifdef DYNMULTI
dynM = dynPlace * dynM; // no thin instances: the placement comes from the instance texture
#endif
positionUpdated = (dynM * vec4(positionUpdated, 1.0)).xyz;
#endif
`,
      CUSTOM_VERTEX_UPDATE_NORMAL: `
#if defined(DYNSKIN) && defined(NORMAL)
normalUpdated = normalize(mat3(dynM) * normalUpdated);
#endif
`,
    };
  }
}

/** One character model ready to be instanced. */
export interface ModelTemplate {
  readonly id: string;
  readonly rig: RigName;
  readonly joints: JointSet;
  readonly topology: Topology;
  readonly rest: Pose;
  readonly restMap: RestMap;
  readonly height: number;
  /** Per bone slot (skin order): the core joint index, and the IBM (16 floats per slot). */
  readonly boneJoint: Int16Array;
  readonly ibm: Float32Array;
  readonly meshes: readonly Mesh[];
  /** The parts' asset-local world matrix (glTF parent chain), applied in every instance matrix. */
  readonly assetLocal: Float32Array;
}

/**
 * Part swaps (M3, README §6.4): splits an UNMERGED lod0 template into one template per part slot (ASSET `part_slots`:
 * node → slot). Every part keeps the character's skin data; all Medium characters share IBMs and rig (§2), so a part
 * binds to any Medium character's bone row and parts of different characters combine freely.
 */
export function splitParts(t: ModelTemplate, partSlots: readonly { readonly node: string; readonly slot: string }[]): Map<string, ModelTemplate> {
  const out = new Map<string, ModelTemplate>();
  for (const m of t.meshes) {
    const base = m.name.replace(/\.tpl$/, '');
    // exact node name first, else the LONGEST node that prefixes it (a merge suffix such as `_primitive0`): the first
    // match could be a shorter node that merely prefixes another node's name
    let e = partSlots.find((p) => base === p.node);
    if (!e) {
      for (const p of partSlots) {
        if (base.startsWith(p.node) && (!e || p.node.length > e.node.length)) {
          e = p;
        }
      }
    }
    const slot = e?.slot ?? 'extra';
    const have = out.get(slot);
    out.set(slot, { ...t, meshes: have ? [...have.meshes, m] : [m] });
  }
  return out;
}

/**
 * Builds a template from one loaded instance: parts merged (grouped by attribute set), the skin moved to custom
 * attributes and the skeleton detached, materials cloned with the DynSkin plugin and a shadow depth wrapper.
 */
export async function buildTemplate(
  scene: Scene,
  lib: AssetLibrary,
  id: string,
  rows: BoneRows,
  shadows: ShadowGenerator | null,
  lod = 0,
  /** false = keep the lod0 parts as separate template meshes (part swaps, see splitParts). */
  merge = true,
): Promise<ModelTemplate> {
  // lod 1/2 are ASSET's merged levels (one primitive); lod 0 parts are merged here unless the caller swaps parts.
  const [inst, cells] = await Promise.all([loadCharacter(scene, lib, id, { shadows: null, merge, lod }), lib.regions(id)]);
  const skeleton = inst.skeletons[0];
  if (!skeleton) {
    throw new Error(`${id}: no skeleton`);
  }
  const n = skeleton.bones.length;
  if (n > BONES_PER_ROW) {
    throw new Error(`${id}: ${String(n)} bones > ${String(BONES_PER_ROW)}`);
  }
  const boneJoint = new Int16Array(n);
  const ibm = new Float32Array(n * 16);
  skeleton.bones.forEach((b, i) => {
    const idx = (b as unknown as { _index: number | null })._index;
    const slot = idx === null || idx === -1 ? i : idx;
    boneJoint[slot] = inst.joints.index.get(b.name) ?? -1;
    b.getAbsoluteInverseBindMatrix().copyToArray(ibm, slot * 16);
  });
  const meshes: Mesh[] = [];
  let assetLocal: Float32Array | null = null;
  for (const m of inst.meshes) {
    if (!(m instanceof Mesh)) {
      continue;
    }
    const bones = m.getVerticesData(VertexBuffer.MatricesIndicesKind);
    const weights = m.getVerticesData(VertexBuffer.MatricesWeightsKind);
    if (!bones || !weights) {
      continue;
    }
    const world = m.computeWorldMatrix(true).clone();
    const tpl = m.clone(`${m.name}.tpl`, null, true, false) as Mesh;
    // Clones share geometry with the cached container: own it before removing the skin attributes.
    tpl.makeGeometryUnique();
    tpl.skeleton = null;
    tpl.removeVerticesData(VertexBuffer.MatricesIndicesKind);
    tpl.removeVerticesData(VertexBuffer.MatricesWeightsKind);
    tpl.setVerticesData('dynBones', Float32Array.from(bones), false, 4);
    tpl.setVerticesData('dynWeights', Float32Array.from(weights), false, 4);
    const nv = tpl.getTotalVertices();
    // Region per vertex. A multi-material merge (lod0 parts with different materials, e.g. the Paladins) has one sub-mesh
    // per material: each vertex range dequantizes its UVs with its own material's texture transform.
    const regions = new Float32Array(nv * 2);
    for (let i = 0; i < nv; i++) {
      regions[i * 2] = -1;
      regions[i * 2 + 1] = 1;
    }
    const uvs = tpl.getVerticesData(VertexBuffer.UVKind) as Float32Array | null;
    if (cells && uvs) {
      if (m.material instanceof MultiMaterial) {
        for (const sm of tpl.subMeshes) {
          const sub = m.material.subMaterials[sm.materialIndex];
          regionAttribute(cells, uvs, regions, sm.verticesStart, sm.verticesCount, uvTransformOf(sub));
        }
      } else {
        regionAttribute(cells, uvs, regions, 0, nv, uvTransformOf(m.material));
      }
    }
    tpl.setVerticesData('dynRegion', regions, false, 2);
    // Array mode: bake each (sub)material's UV transform into the UVs and store the atlas layer per vertex, so the class
    // shares one material whatever the character (README §8, texture arrays).
    const arr = arrayState ? characterLayer(arrayState.catalogue, id) : null;
    const arrTex = arr && arrayState ? (arrayState.arrays.get(arr.array) ?? null) : null;
    if (arr && arrTex && uvs) {
      const baked = new Float32Array(uvs);
      const bake = (start: number, count: number, xf: UvTransform | null): void => {
        for (let i = start; i < start + count; i++) {
          baked[i * 2] = (uvs[i * 2] ?? 0) * (xf?.uScale ?? 1) + (xf?.uOffset ?? 0);
          baked[i * 2 + 1] = (uvs[i * 2 + 1] ?? 0) * (xf?.vScale ?? 1) + (xf?.vOffset ?? 0);
        }
      };
      if (m.material instanceof MultiMaterial) {
        for (const sm of tpl.subMeshes) {
          bake(sm.verticesStart, sm.verticesCount, uvTransformOf(m.material.subMaterials[sm.materialIndex]));
        }
      } else {
        bake(0, nv, uvTransformOf(m.material));
      }
      tpl.setVerticesData(VertexBuffer.UVKind, baked, false, 2);
      tpl.setVerticesData('dynLayer', new Float32Array(nv).fill(arr.layer), false, 1);
    }
    // The template mesh sits at identity; the asset-local transform A (the glTF parent chain) goes into every instance
    // matrix as placement × A. Babylon applies a thin instance's matrix BEFORE the mesh world matrix (SWG pitfall), and
    // skinning happens first, so the vertex path is placement × A × skin(v), as on the skinned path.
    const a = new Float32Array(16);
    world.copyToArray(a);
    if (!assetLocal) {
      assetLocal = a;
    } else if (a.some((v, k) => Math.abs(v - (assetLocal?.[k] ?? 0)) > 1e-6)) {
      throw new Error(`${id}: parts with different asset-local transforms; one instance matrix cannot place them all`);
    }
    tpl.parent = null;
    tpl.position.setAll(0);
    tpl.rotationQuaternion = null;
    tpl.rotation.setAll(0);
    tpl.scaling.setAll(1);
    // Every drawn material gets the plugin: a MultiMaterial is only a list, so its sub-materials carry it (without this
    // the Paladins' multi-material template drew unskinned, in bind pose, with no remap).
    const dyn = (src: Material): Material => {
      // Array mode only for textured materials: an untextured one (KayKit's emissive "Glow" eyes) keeps its own colour.
      if (arr && arrTex && uvTransformOf(src)) {
        // one material per (class, metallic, roughness, emissive): the textures differ only by layer, now per vertex
        const pbr = src as unknown as { metallic?: number | null; roughness?: number | null; emissiveColor?: { toHexString(): string } };
        // culling is in the key: KayKit packs disagree on glTF doubleSided, and the shared material was cloned from whichever
        // character finished loading first, so a whole class culled back faces or not depending on load order (the flaky
        // reference images: back faces at thin parts' silhouettes, ~500 px per load)
        const key = `${arr.array}|${String(pbr.metallic ?? '-')}|${String(pbr.roughness ?? '-')}|${pbr.emissiveColor?.toHexString() ?? '-'}|${src.backFaceCulling ? 'cull' : 'double'}`;
        let shared = sharedMaterials.get(key);
        if (!shared) {
          shared = src.clone(`characters:${key}`) ?? src;
          const t = shared as unknown as { albedoTexture?: unknown; diffuseTexture?: unknown };
          if ('albedoTexture' in t) {
            t.albedoTexture = null;
          }
          if ('diffuseTexture' in t) {
            t.diffuseTexture = null;
          }
          new DynSkinPlugin(shared, rows, arrTex.texture);
          shared.shadowDepthWrapper = new ShadowDepthWrapper(shared, scene);
          sharedMaterials.set(key, shared);
        }
        return shared;
      }
      const mat = src.clone(`${src.name}.dyn`) ?? src;
      new DynSkinPlugin(mat, rows);
      mat.shadowDepthWrapper = new ShadowDepthWrapper(mat, scene);
      return mat;
    };
    if (m.material instanceof MultiMaterial) {
      const multi = new MultiMaterial(`${m.material.name}.dyn`, scene);
      multi.subMaterials = m.material.subMaterials.map((s) => (s ? dyn(s) : null));
      tpl.material = multi;
    } else if (m.material) {
      tpl.material = dyn(m.material);
    }
    // `_FLAGS` shading on the merged levels (ASSET reference plugin, beside DynSkin; inactive without the buffer)
    applyFlagsShading([tpl]);
    tpl.alwaysSelectAsActiveMesh = true; // our own per-instance culling decides what is drawn
    tpl.doNotSyncBoundingInfo = true;
    tpl.thinInstanceSetBuffer('matrix', new Float32Array(16), 16, false);
    tpl.thinInstanceSetBuffer('dynTint', new Float32Array([1, 1, 1, 0]), 4, false); // white, bone row 0
    for (const k of ['dynCol0', 'dynCol1', 'dynCol2']) {
      tpl.thinInstanceSetBuffer(k, new Float32Array([-1, -1, -1, -1]), 4, false);
    }
    tpl.thinInstanceCount = 0;
    tpl.receiveShadows = true;
    shadows?.addShadowCaster(tpl, false);
    tpl.freezeWorldMatrix();
    meshes.push(tpl);
  }
  const template: ModelTemplate = {
    id,
    rig: inst.rig,
    joints: inst.joints,
    topology: inst.topology,
    rest: inst.rest,
    restMap: inst.restMap,
    height: inst.height,
    boneJoint,
    ibm,
    meshes,
    assetLocal: assetLocal ?? Matrix.Identity().asArray().slice() as unknown as Float32Array,
  };
  inst.dispose();
  return template;
}

/** One template's instance buffers for this frame (multi-draw packs them into its instance texture). */
export interface FrameData {
  count: number;
  readonly matrices: Float32Array;
  readonly rows: Float32Array;
  readonly tint: Float32Array;
  readonly cols: readonly Float32Array[];
  /** Multi-draw only: VAT sampling per instance (rowA0, rowA1, tA, wB, rowB0, rowB1, tB, on, rowH0, rowH1, tH, wH). */
  readonly vat: Float32Array;
  /** Multi-draw only: 1 = the instance casts a shadow (shadow LOD: far instances skip the shadow pass). */
  readonly casts: Uint8Array;
  /** Multi-draw only: 1 = the instance receives shadows (tier-based reception: the near tier only). */
  readonly recv: Uint8Array;
  /** Indexed entries (part assemblies on multi-draw): the character record each instance reads. */
  readonly refs: Int32Array;
  /** This frame's entries are refs (addRef) rather than full instances (add). */
  indexed: boolean;
}

/**
 * Per-template instance buffers, rebuilt each frame from the visible actors (compacted). One record per template: one map
 * lookup per add (seven separate maps cost seven lookups per add, × 6–12 adds per part-swapped character).
 */
export class InstanceBatches {
  private readonly bufs = new Map<ModelTemplate, FrameData>();
  /** `bufs` values as an array (refreshed on reserve): per-frame loops iterate it without allocating. */
  private bufList: FrameData[] = [];
  private readonly frustum: Plane[] = Frustum.GetPlanes(Matrix.Identity());
  /** Character records (multi-draw part assemblies): one per visible assembled character, its parts index it. */
  records: FrameData = InstanceBatches.makeFrameData(0);

  private static makeFrameData(capacity: number): FrameData {
    return {
      count: 0,
      matrices: new Float32Array(capacity * 16),
      rows: new Float32Array(capacity),
      tint: new Float32Array(capacity * 4).fill(1),
      cols: [0, 1, 2].map(() => new Float32Array(capacity * 4).fill(-1)),
      vat: new Float32Array(capacity * 12),
      casts: new Uint8Array(capacity),
      recv: new Uint8Array(capacity),
      refs: new Int32Array(capacity),
      indexed: false,
    };
  }

  reserveRecords(capacity: number): void {
    if (this.records.rows.length < capacity) {
      this.records = InstanceBatches.makeFrameData(capacity);
    }
  }

  reserve(t: ModelTemplate, capacity: number): void {
    const cur = this.bufs.get(t);
    if (cur && cur.rows.length >= capacity) {
      return;
    }
    const f = InstanceBatches.makeFrameData(capacity);
    this.bufs.set(t, f);
    this.bufList = [...this.bufs.values()];
    for (const m of t.meshes) {
      m.thinInstanceSetBuffer('matrix', f.matrices, 16, false);
      m.thinInstanceSetBuffer('dynTint', f.tint, 4, false);
      f.cols.forEach((b, i) => m.thinInstanceSetBuffer(`dynCol${String(i)}`, b, 4, false));
    }
  }

  /**
   * Gives every template mesh the bounds of the whole crowd. A thin-instanced mesh keeps ONE bounding box (its template,
   * bind pose, at the origin); the directional light fits its shadow frustum to the casters' boxes, so without this the
   * shadow map covered only the origin and every other character's shadow was projected wrongly (measured: shadows were
   * the only pixels differing from the direct path).
   */
  setCrowdBounds(all: Iterable<ModelTemplate>, min: Vector3, max: Vector3): void {
    for (const t of all) {
      for (const m of t.meshes) {
        m.setBoundingInfo(new BoundingInfo(min, max));
      }
    }
  }

  beginFrame(viewProjection: Matrix): void {
    Frustum.GetPlanesToRef(viewProjection, this.frustum);
    const list = this.bufList; // an array: Map.values() allocated an iterator per frame
    for (let i = 0; i < list.length; i++) {
      (list[i] as FrameData).count = 0;
    }
    this.records.count = 0;
  }

  /** Whether a bounding sphere (centre at ground x, y, z; radius r) is inside this frame's frustum. */
  /**
   * Per-character doubles for `inFrustumAt` / `addAt` (x, y, z, scale, radius, cos yaw, sin yaw): a double passed to a call
   * that is not inlined is boxed, so a crowd loop passing 7 per character allocated ~100 B each per frame (heap profile).
   */
  readonly at = new Float64Array(7);

  /** `inFrustum` on `at` (x, y, z, radius = at[4]). */
  inFrustumAt(): boolean {
    const a = this.at;
    const x = a[0] as number;
    const y = a[1] as number;
    const z = a[2] as number;
    const radius = a[4] as number;
    const fr = this.frustum;
    for (let i = 0; i < fr.length; i++) {
      const p = fr[i] as Plane;
      if (p.normal.x * x + p.normal.y * (y + radius * 0.5) + p.normal.z * z + p.d < -radius) {
        return false;
      }
    }
    return true;
  }

  /** `add` with placement from `at`, the caller having tested the frustum (visible). */
  addAt(t: ModelTemplate, row: number, tint: Float32Array, colours: Float32Array, vat: Float32Array, casts: boolean, receives: boolean): boolean {
    const f = this.bufs.get(t);
    if (!f || f.count >= f.rows.length) {
      return false;
    }
    f.indexed = false;
    InstanceBatches.write(f, t.assetLocal, this.at, row, tint, colours, vat, casts, receives);
    return true;
  }

  inFrustum(x: number, y: number, z: number, radius: number): boolean {
    const fr = this.frustum;
    for (let i = 0; i < fr.length; i++) {
      const p = fr[i] as Plane;
      if (p.normal.x * x + p.normal.y * (y + radius * 0.5) + p.normal.z * z + p.d < -radius) {
        return false;
      }
    }
    return true;
  }

  /**
   * Adds an instance if its bounding sphere is in the frustum. Returns whether it was kept.
   * @param colours Linear RGB of the 4 remap regions packed as 12 floats (skin, hair, shirt, pants); r < 0 = keep.
   */
  add(
    t: ModelTemplate,
    x: number,
    y: number,
    z: number,
    scale: number,
    radius: number,
    row: number,
    tint?: Float32Array,
    colours?: Float32Array,
    vat?: Float32Array,
    /** The caller already tested the frustum this frame (tiered path): skip the second test. */
    visible?: boolean,
    /** Shadow LOD: false = drawn but not cast into the shadow map (multi-draw path). */
    casts = true,
    /** Tier-based reception: false = drawn without shadow reception (multi-draw path: its twin mesh). */
    receives = true,
    /** Heading about +y as (cos, sin) of the angle (Babylon RotationY convention); default unrotated. */
    cy = 1,
    sy = 0,
  ): boolean {
    if (visible === false) {
      return false;
    }
    if (visible === undefined && !this.inFrustum(x, y, z, radius)) {
      return false;
    }
    const f = this.bufs.get(t);
    if (!f || f.count >= f.rows.length) {
      return false;
    }
    f.indexed = false;
    const a = this.at;
    a[0] = x;
    a[1] = y;
    a[2] = z;
    a[3] = scale;
    a[5] = cy;
    a[6] = sy;
    InstanceBatches.write(f, t.assetLocal, a, row, tint, colours, vat, casts, receives);
    return true;
  }

  /**
   * Part assemblies on multi-draw: the character's ONE record (placement, row, tint, colours, VAT), read by every part
   * through `addRef`. Returns the record index, −1 when out of capacity. `A` = the asset-local matrix (all parts share it:
   * buildTemplate checks).
   */
  addRecord(A: Float32Array, x: number, y: number, z: number, scale: number, row: number, tint: Float32Array, colours: Float32Array, vat: Float32Array, cy = 1, sy = 0): number {
    const f = this.records;
    if (f.count >= f.rows.length) {
      return -1;
    }
    const k = f.count;
    const a = this.at;
    a[0] = x;
    a[1] = y;
    a[2] = z;
    a[3] = scale;
    a[5] = cy;
    a[6] = sy;
    InstanceBatches.write(f, A, a, row, tint, colours, vat, true, true);
    return k;
  }

  /** One part of an assembled character: an index entry pointing at its record (no per-part instance data). */
  addRef(t: ModelTemplate, record: number, casts: boolean, receives: boolean): boolean {
    const f = this.bufs.get(t);
    if (!f || record < 0 || f.count >= f.rows.length) {
      return false;
    }
    const k = f.count;
    f.indexed = true;
    f.refs[k] = record;
    f.casts[k] = casts ? 1 : 0;
    f.recv[k] = receives ? 1 : 0;
    f.count = k + 1;
    return true;
  }

  private static write(
    f: FrameData,
    A: Float32Array,
    /** Placement as `at`: x, y, z, scale, (radius), cos yaw, sin yaw (doubles in an array never box). */
    p: Float64Array,
    row: number,
    tint: Float32Array | undefined,
    colours: Float32Array | undefined,
    vat: Float32Array | undefined,
    casts: boolean,
    receives: boolean,
  ): void {
    const x = p[0] as number;
    const y = p[1] as number;
    const z = p[2] as number;
    const scale = p[3] as number;
    const cy = p[5] as number;
    const sy = p[6] as number;
    const k = f.count;
    const m = f.matrices;
    const o = k * 16;
    // assetLocal × scale × RotationY × translation, in Babylon's row-major layout (row vectors): each of A's rows (a0, a1,
    // a2) becomes (a0·c + a2·s, a1, a2·c − a0·s) scaled, and the translation is added to the last row.
    for (let r = 0; r < 4; r++) {
      const a0 = (A[r * 4] ?? 0) * scale;
      const a1 = (A[r * 4 + 1] ?? 0) * scale;
      const a2 = (A[r * 4 + 2] ?? 0) * scale;
      m[o + r * 4] = a0 * cy + a2 * sy;
      m[o + r * 4 + 1] = a1;
      m[o + r * 4 + 2] = a2 * cy - a0 * sy;
      m[o + r * 4 + 3] = 0;
    }
    m[o + 12] = (m[o + 12] as number) + x;
    m[o + 13] = (m[o + 13] as number) + y;
    m[o + 14] = (m[o + 14] as number) + z;
    m[o + 15] = 1;
    f.rows[k] = row;
    const tb = f.tint;
    tb[k * 4] = tint?.[0] ?? 1;
    tb[k * 4 + 1] = tint?.[1] ?? 1;
    tb[k * 4 + 2] = tint?.[2] ?? 1;
    tb[k * 4 + 3] = row; // the per-template path reads its bone row here (`dynRow` = dynTint.a)
    const o4 = k * 4;
    for (let c = 0; c < 3; c++) {
      const buf = f.cols[c] as Float32Array;
      for (let i = 0; i < 4; i++) {
        buf[o4 + i] = colours ? (colours[c * 4 + i] ?? -1) : -1;
      }
    }
    f.casts[k] = casts ? 1 : 0;
    f.recv[k] = receives ? 1 : 0;
    const vb = f.vat;
    if (vat) {
      const o12 = k * 12;
      for (let i = 0; i < 12; i++) {
        vb[o12 + i] = vat[i] ?? 0;
      }
    } else {
      vb[k * 12 + 7] = 0;
    }
    f.count = k + 1;
  }

  /** This frame's instance data of a template (no allocation: the template's own record). */
  frameData(t: ModelTemplate): FrameData | null {
    return this.bufs.get(t) ?? null;
  }

  /** Multi-draw: the template meshes are not drawn (the merged class meshes are). */
  suppressTemplates = false;

  /** Pushes this frame's instance counts and buffers to the meshes. */
  endFrame(all: Iterable<ModelTemplate>): void {
    if (this.suppressTemplates) {
      // multi-draw draws these instances from its own texture: no thin-instance upload for meshes that are not drawn.
      // Indexed over an array, and only when visible: re-hiding every template with for-of every frame allocated (heap
      // profile, character layer).
      const list = Array.isArray(all) ? (all as readonly ModelTemplate[]) : [...all];
      for (let j = 0; j < list.length; j++) {
        const ms = (list[j] as ModelTemplate).meshes;
        for (let i = 0; i < ms.length; i++) {
          const m = ms[i] as AbstractMesh;
          if (m.isVisible) {
            m.isVisible = false;
          }
        }
      }
      return;
    }
    for (const t of all) {
      const k = this.bufs.get(t)?.count ?? 0;
      for (const m of t.meshes) {
        m.thinInstanceCount = k;
        if (k > 0) {
          m.thinInstanceBufferUpdated('matrix');
          m.thinInstanceBufferUpdated('dynTint');
          m.thinInstanceBufferUpdated('dynCol0');
          m.thinInstanceBufferUpdated('dynCol1');
          m.thinInstanceBufferUpdated('dynCol2');
        }
        (m as AbstractMesh).isVisible = k > 0;
      }
    }
  }
}
