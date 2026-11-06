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
import { mul, type Topology } from '../core/skeleton';
import type { Pose, JointSet } from '../core/pose';
import type { RestMap } from '../core/retarget';
import { loadCharacter } from './character';
import stopgapRegions from '../STOPGAP-region-masks.json';

/** Remappable regions, in instance-colour order (README §3). Other cells keep their colour. */
export const REMAP_REGIONS = ['skin', 'hair', 'shirt', 'pants'] as const;

interface RegionCell {
  readonly rect: readonly number[];
  readonly region: string;
  readonly top: readonly number[];
  readonly bottom: readonly number[];
}

const srgbToLinear = (c: number): number => {
  const x = c / 255;
  return x <= 0.04045 ? x / 12.92 : ((x + 0.055) / 1.055) ** 2.4;
};

const cellLum = (rgb: readonly number[]): number =>
  0.2126 * srgbToLinear(rgb[0] ?? 0) + 0.7152 * srgbToLinear(rgb[1] ?? 0) + 0.0722 * srgbToLinear(rgb[2] ?? 0);

/**
 * Per-vertex region data from the STOPGAP region table (ASSET `regions` later): x = remap slot (0..3, -1 = keep),
 * y = linear luminance of the cell's mean colour, so the shader keeps the cell's gradient: out = colour * lum(a) / y.
 */
function regionAttribute(id: string, uvs: Float32Array | null, vertexCount: number): Float32Array | null {
  const table = (stopgapRegions as unknown as { characters: Record<string, { cells: RegionCell[] }> }).characters[id];
  if (!table || !uvs) {
    return null;
  }
  const out = new Float32Array(vertexCount * 2);
  for (let i = 0; i < vertexCount; i++) {
    const u = uvs[i * 2] ?? 0;
    const v = uvs[i * 2 + 1] ?? 0;
    out[i * 2] = -1;
    out[i * 2 + 1] = 1;
    for (const c of table.cells) {
      const [u0 = 0, v0 = 0, u1 = 0, v1 = 0] = c.rect;
      if (u >= u0 && u < u1 && v >= v0 && v < v1) {
        out[i * 2] = (REMAP_REGIONS as readonly string[]).indexOf(c.region);
        out[i * 2 + 1] = Math.max(1e-3, (cellLum(c.top) + cellLum(c.bottom)) / 2);
        break;
      }
    }
  }
  return out;
}
import type { AssetLibrary, RigName } from './library';

export const BONES_PER_ROW = 24;
const ROW_FLOATS = BONES_PER_ROW * 16;

/** The shared bone texture: one row per live character. */
export class BoneRows {
  readonly data: Float32Array;
  readonly texture: RawTexture;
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
#endif`;

/** Skinning from the shared bone texture by per-instance row (cf. SWG `CrowdSkinPlugin`, same lessons applied). */
export class DynSkinPlugin extends MaterialPluginBase {
  constructor(material: Material, private readonly rows: BoneRows) {
    super(material, 'DynSkin', 200, { DYNSKIN: false });
    this._enable(true);
  }

  override getClassName(): string {
    return 'DynSkinPlugin';
  }

  override prepareDefines(defines: Record<string, unknown>): void {
    defines['DYNSKIN'] = true;
  }

  override getAttributes(attributes: string[]): void {
    attributes.push('dynBones', 'dynWeights', 'dynRow', 'dynTint', 'dynRegion', 'dynCol0', 'dynCol1', 'dynCol2');
  }

  override getSamplers(samplers: string[]): void {
    samplers.push('dynRowsTex');
  }

  override getUniforms(): { ubo: { name: string; size: number; type: string }[]; vertex: string } {
    // Declared for both paths: some user agents disable UBOs (SWG finding).
    return { ubo: [{ name: 'dynRowsHeight', size: 1, type: 'float' }], vertex: DYN_UNIFORMS };
  }

  override bindForSubMesh(uniformBuffer: UniformBuffer, _scene: Scene, _engine: AbstractEngine, subMesh: SubMesh): void {
    uniformBuffer.updateFloat('dynRowsHeight', this.rows.capacity);
    // On the EFFECT: a sampler is not a UBO member (SWG: UBO-only binding left every matrix zero).
    subMesh.effect?.setTexture('dynRowsTex', this.rows.texture);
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
`,
        CUSTOM_FRAGMENT_UPDATE_ALBEDO: `
#ifdef DYNSKIN
if (vDynRegion.x > -0.5 && vDynColour.r >= 0.0) {
  float lumA = dot(surfaceAlbedo, vec3(0.2126, 0.7152, 0.0722));
  surfaceAlbedo = vDynColour * (lumA / vDynRegion.y);
}
surfaceAlbedo *= vDynTint.rgb;
#endif
`,
      };
    }
    if (shaderType !== 'vertex') {
      return null;
    }
    return {
      CUSTOM_VERTEX_MAIN_END: `
#ifdef DYNSKIN
vDynTint = dynTint;
vDynRegion = dynRegion;
int slot = int(dynRegion.x + 0.5);
vDynColour = slot == 0 ? dynCol0.rgb : slot == 1 ? vec3(dynCol0.a, dynCol1.rg) : slot == 2 ? vec3(dynCol1.ba, dynCol2.r) : dynCol2.gba;
#endif
`,
      CUSTOM_VERTEX_DEFINITIONS: `
#ifdef DYNSKIN
uniform highp sampler2D dynRowsTex;
attribute vec4 dynBones;
attribute vec4 dynWeights;
attribute float dynRow;
attribute vec4 dynTint;
attribute vec2 dynRegion;
attribute vec4 dynCol0;
attribute vec4 dynCol1;
attribute vec4 dynCol2;
varying vec4 vDynTint;
varying vec2 vDynRegion;
varying vec3 vDynColour;
mat4 dynBone(float bone) {
  ivec2 p = ivec2(int(bone) * 4, int(dynRow));
  return mat4(texelFetch(dynRowsTex, p, 0), texelFetch(dynRowsTex, p + ivec2(1, 0), 0),
              texelFetch(dynRowsTex, p + ivec2(2, 0), 0), texelFetch(dynRowsTex, p + ivec2(3, 0), 0));
}
#endif
`,
      CUSTOM_VERTEX_UPDATE_POSITION: `
#ifdef DYNSKIN
mat4 dynM = dynBone(dynBones.x) * dynWeights.x + dynBone(dynBones.y) * dynWeights.y
          + dynBone(dynBones.z) * dynWeights.z + dynBone(dynBones.w) * dynWeights.w;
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
 * Builds a template from one loaded instance: parts merged (grouped by attribute set), the skin moved to custom
 * attributes and the skeleton detached, materials cloned with the DynSkin plugin and a shadow depth wrapper.
 */
export async function buildTemplate(
  scene: Scene,
  lib: AssetLibrary,
  id: string,
  rows: BoneRows,
  shadows: ShadowGenerator | null,
): Promise<ModelTemplate> {
  const inst = await loadCharacter(scene, lib, id, { shadows: null, merge: true });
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
    const regions = regionAttribute(id, tpl.getVerticesData(VertexBuffer.UVKind) as Float32Array | null, nv);
    tpl.setVerticesData('dynRegion', regions ?? new Float32Array(nv * 2).fill(-1), false, 2);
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
    const mat = m.material?.clone(`${m.material.name}.dyn`) ?? null;
    if (mat) {
      new DynSkinPlugin(mat, rows);
      mat.shadowDepthWrapper = new ShadowDepthWrapper(mat, scene);
      tpl.material = mat;
    }
    tpl.alwaysSelectAsActiveMesh = true; // our own per-instance culling decides what is drawn
    tpl.doNotSyncBoundingInfo = true;
    tpl.thinInstanceSetBuffer('matrix', new Float32Array(16), 16, false);
    tpl.thinInstanceSetBuffer('dynRow', new Float32Array(1), 1, false);
    tpl.thinInstanceSetBuffer('dynTint', new Float32Array([1, 1, 1, 1]), 4, false);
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

/** Per-template instance buffers, rebuilt each frame from the visible actors (compacted). */
export class InstanceBatches {
  private readonly matrices = new Map<ModelTemplate, Float32Array>();
  private readonly rowsBuf = new Map<ModelTemplate, Float32Array>();
  private readonly tintBuf = new Map<ModelTemplate, Float32Array>();
  private readonly colBuf = new Map<ModelTemplate, Float32Array[]>();
  private readonly counts = new Map<ModelTemplate, number>();
  private readonly frustum: Plane[] = Frustum.GetPlanes(Matrix.Identity());

  reserve(t: ModelTemplate, capacity: number): void {
    const cur = this.matrices.get(t);
    if (!cur || cur.length < capacity * 16) {
      this.matrices.set(t, new Float32Array(capacity * 16));
      this.rowsBuf.set(t, new Float32Array(capacity));
      this.tintBuf.set(t, new Float32Array(capacity * 4).fill(1));
      this.colBuf.set(t, [0, 1, 2].map(() => new Float32Array(capacity * 4).fill(-1)));
      for (const m of t.meshes) {
        m.thinInstanceSetBuffer('matrix', this.matrices.get(t) ?? null, 16, false);
        m.thinInstanceSetBuffer('dynRow', this.rowsBuf.get(t) ?? null, 1, false);
        m.thinInstanceSetBuffer('dynTint', this.tintBuf.get(t) ?? null, 4, false);
        this.colBuf.get(t)?.forEach((b, i) => m.thinInstanceSetBuffer(`dynCol${String(i)}`, b, 4, false));
      }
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
    this.counts.clear();
  }

  /** Adds an instance if its bounding sphere is in the frustum. Returns whether it was kept. */
  /**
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
  ): boolean {
    for (const p of this.frustum) {
      if (p.normal.x * x + p.normal.y * (y + radius * 0.5) + p.normal.z * z + p.d < -radius) {
        return false;
      }
    }
    const k = this.counts.get(t) ?? 0;
    const m = this.matrices.get(t);
    const r = this.rowsBuf.get(t);
    if (!m || !r || (k + 1) * 16 > m.length) {
      return false;
    }
    const o = k * 16;
    // placement (uniform scale, translation) × assetLocal, in Babylon's row-major layout: rows = A's rows scaled, then
    // the translation added to the last row.
    const A = t.assetLocal;
    for (let i = 0; i < 12; i++) {
      m[o + i] = (A[i] ?? 0) * scale;
    }
    m[o + 3] = 0;
    m[o + 7] = 0;
    m[o + 11] = 0;
    m[o + 12] = (A[12] ?? 0) * scale + x;
    m[o + 13] = (A[13] ?? 0) * scale + y;
    m[o + 14] = (A[14] ?? 0) * scale + z;
    m[o + 15] = 1;
    r[k] = row;
    const tb = this.tintBuf.get(t);
    if (tb) {
      tb[k * 4] = tint?.[0] ?? 1;
      tb[k * 4 + 1] = tint?.[1] ?? 1;
      tb[k * 4 + 2] = tint?.[2] ?? 1;
      tb[k * 4 + 3] = 1;
    }
    const cb = this.colBuf.get(t);
    if (cb) {
      for (let i = 0; i < 12; i++) {
        const buf = cb[i >> 2];
        if (buf) {
          buf[k * 4 + (i & 3)] = colours ? (colours[i] ?? -1) : -1;
        }
      }
    }
    this.counts.set(t, k + 1);
    return true;
  }

  /** Pushes this frame's instance counts and buffers to the meshes. */
  endFrame(all: Iterable<ModelTemplate>): void {
    for (const t of all) {
      const k = this.counts.get(t) ?? 0;
      for (const m of t.meshes) {
        m.thinInstanceCount = k;
        if (k > 0) {
          m.thinInstanceBufferUpdated('matrix');
          m.thinInstanceBufferUpdated('dynRow');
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
