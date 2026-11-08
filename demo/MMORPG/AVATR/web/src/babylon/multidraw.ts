/**
 * AVATR's skinned layer on RENDR's static multi-draw core (`@mmorpg/rendr`, README §6.4 design (b)). RENDR merges the
 * templates per class material and issues one WEBGL_multi_draw call per class and pass; this file only says what is
 * AVATR's: the class grouping (one mesh per character texture array, plus one untextured group with per-vertex colours),
 * the 11-texel instance layout (placement 4, tint + bone row 1, region colours 3, VAT 3) and how InstanceBatches feeds it.
 * The shader side is DynSkinPlugin (instanced.ts), which includes RENDR's chunks.
 */
import { PBRMaterial, ShadowDepthWrapper, VertexBuffer, type Material, type Mesh, type Scene, type ShadowGenerator, type Vector3 } from '@babylonjs/core';
import { FLAGS_KIND, applyFlagsShading } from '@mmorpg/asset/babylon';
import { MultiDraw as Core, type DrawSource, type InstanceLayout, type Part } from '@mmorpg/rendr';
import { DynSkinPlugin, type BoneRows, type FrameData, type InstanceBatches, type ModelTemplate } from './instanced';

/**
 * `?charrecv=0` (GPU margin experiment): characters cast but do not receive shadows. Read ONCE at load: a read at
 * construction saw the URL after the lab had rewritten it (the grow path measured characters receiving).
 */
const CHAR_RECV = typeof location === 'undefined' || new URLSearchParams(location.search).get('charrecv') !== '0';

/** AVATR's instance layout: placement 4, tint + bone row 1, region colours 3, VAT 3. */
export const AVATR_LAYOUT: InstanceLayout = { texelsPerSlot: 11 };

const KINDS: readonly (readonly [string, number])[] = [
  [VertexBuffer.PositionKind, 3],
  [VertexBuffer.NormalKind, 3],
  [VertexBuffer.UVKind, 2],
  ['dynBones', 4],
  ['dynWeights', 4],
  ['dynRegion', 2],
  ['dynLayer', 1],
  [FLAGS_KIND, 4],
];

type PartInfo = { metallic: number; glow: boolean; colour: { r: number; g: number; b: number } };

function partInfo(mat: Material): PartInfo {
  const pm = mat as unknown as { metallic?: number | null; albedoColor?: { r: number; g: number; b: number }; emissiveColor?: { r: number; g: number; b: number } };
  const em = pm.emissiveColor;
  const glow = !!em && em.r + em.g + em.b > 0.01;
  // an untextured part's colour per vertex: its emissive colour when it glows (flags R = 1 makes albedo × R its emission)
  return { metallic: pm.metallic ?? 0, glow, colour: glow && em ? em : (pm.albedoColor ?? { r: 1, g: 1, b: 1 }) };
}

/** Writes one instance of a FrameData record (AVATR_LAYOUT) at dst[o…]. */
export function writeAvatrInstance(f: FrameData, i: number, dst: Float32Array, o: number): void {
  const m = f.matrices;
  const i16 = i * 16;
  for (let q = 0; q < 16; q++) {
    dst[o + q] = m[i16 + q] as number;
  }
  dst[o + 16] = f.tint[i * 4] as number;
  dst[o + 17] = f.tint[i * 4 + 1] as number;
  dst[o + 18] = f.tint[i * 4 + 2] as number;
  dst[o + 19] = f.rows[i] as number;
  for (let c = 0; c < 3; c++) {
    const col = f.cols[c] as Float32Array;
    for (let q = 0; q < 4; q++) {
      dst[o + 20 + c * 4 + q] = col[i * 4 + q] as number;
    }
  }
  const v = f.vat;
  for (let q = 0; q < 12; q++) {
    dst[o + 32 + q] = v[i * 12 + q] as number;
  }
}

export class MultiDraw {
  private readonly core: Core<ModelTemplate>;
  private readonly source: DrawSource<ModelTemplate> & { batches: InstanceBatches | null };

  /**
   * @param slots instance slots per frame (Σ per actor of `instanceParts` over the templates it draws together)
   * @param tierReception each class gets a non-receiving twin, instances routed by their recv flag
   * @param indexCapacity index entries per frame (part assemblies), 0 = none
   */
  constructor(
    scene: Scene,
    templates: Iterable<ModelTemplate>,
    slots: number,
    rows: BoneRows,
    shadows: ShadowGenerator | null = null,
    bounds: readonly [Vector3, Vector3] | null = null,
    tierReception = false,
    indexCapacity = 0,
  ) {
    const info = new WeakMap<Material, PartInfo>();
    const infoOf = (m: Material): PartInfo => info.get(m) ?? info.set(m, partInfo(m)).get(m) as PartInfo;
    const charRecv = CHAR_RECV;
    this.core = new Core<ModelTemplate>(scene, {
      templates,
      layout: AVATR_LAYOUT,
      slots,
      indexCapacity,
      attributes: KINDS,
      // array-sampling materials share a class mesh per (texture array, roughness, culling): metallic rides in the per-vertex
      // flags G, but roughness (0.2 / 0.4 / 0.5 measured, not uniform) and back-face culling (glTF doubleSided differs between
      // packs) are material state, so merging them gave every character of a class the first part's (wrong for the minority,
      // and load-order dependent before the shared-material key had culling). Untextured materials share one group.
      groupKey: (p: Part<ModelTemplate>) => {
        if (!p.mat.name.startsWith('characters:')) {
          return 'untextured';
        }
        const f = p.mat.name.split('|'); // characters:<array>|metallic|roughness|emissive|culling
        return `${f[0] ?? ''}|r${f[2] ?? ''}|${f[4] ?? ''}`;
      },
      groupAttributes: (key) => (key === 'untextured' ? [[VertexBuffer.ColorKind, 4]] : []),
      fallback: (kind, p) => {
        const pi = infoOf(p.mat);
        if (kind === VertexBuffer.ColorKind) {
          return [pi.colour.r, pi.colour.g, pi.colour.b, 1];
        }
        if (kind === FLAGS_KIND) {
          // no glow unless an untextured glowing part, the material's metallic, layer 0, opaque
          const flat = !p.mat.name.startsWith('characters:');
          return [flat && pi.glow ? 1 : 0, pi.metallic, 0, 1];
        }
        return kind === 'dynRegion' ? [-1, 1] : null;
      },
      groupMaterial: (key, first) => {
        if (key !== 'untextured') {
          return first;
        }
        const pbr = new PBRMaterial('multidraw:untextured', scene);
        pbr.metallic = 0;
        pbr.roughness = (first as unknown as { roughness?: number | null }).roughness ?? 0.5;
        pbr.albedoColor.set(1, 1, 1);
        new DynSkinPlugin(pbr, rows);
        pbr.shadowDepthWrapper = new ShadowDepthWrapper(pbr, scene);
        return pbr;
      },
      onMesh: (mesh: Mesh) => {
        mesh.receiveShadows = charRecv;
        // the class mesh always carries flags (lod0 parts get their material's metallic in G): the flags plugin must be on
        applyFlagsShading([mesh]);
      },
      shadows,
      bounds,
      tierReception,
      bindTextures: (effect, mesh) => {
        const plugin = (mesh.material as unknown as { pluginManager?: { getPlugin(name: string): unknown } } | null)?.pluginManager?.getPlugin('DynSkin');
        (plugin as DynSkinPlugin | null)?.bindTextures(effect);
      },
    });
    const source = {
      batches: null as InstanceBatches | null,
      frame: (t: ModelTemplate) => source.batches?.frameData(t) ?? null,
      write: (t: ModelTemplate, i: number, dst: Float32Array, o: number) => {
        const f = source.batches?.frameData(t);
        if (f) {
          writeAvatrInstance(f, i, dst, o);
        }
      },
      records: null as { count: number; write(i: number, dst: Float32Array, o: number): void } | null,
    };
    const rec = {
      get count(): number {
        return source.batches?.records.count ?? 0;
      },
      write: (i: number, dst: Float32Array, o: number) => {
        const r = source.batches?.records;
        if (r) {
          writeAvatrInstance(r, i, dst, o);
        }
      },
    };
    source.records = rec;
    this.source = source;
  }

  get lastCalls(): number {
    return this.core.lastCalls;
  }

  get lastSubDraws(): number {
    return this.core.lastSubDraws;
  }

  get lastShadowInstances(): number {
    return this.core.lastShadowInstances;
  }

  get lastDropped(): number {
    return this.core.lastDropped;
  }

  /** Drawn by the multi-draws last frame (RENDR: indexCount / 3 × instances per sub-draw; distinct vertices × instances). */
  get lastTriangles(): number {
    return this.core.lastTriangles;
  }

  get lastVertices(): number {
    return this.core.lastVertices;
  }

  get lastShadowTriangles(): number {
    return this.core.lastShadowTriangles;
  }

  get lastShadowVertices(): number {
    return this.core.lastShadowVertices;
  }

  get meshes(): readonly Mesh[] {
    return this.core.meshes;
  }

  /** Floating origin (RENDR `setOrigin`): instance placements are written relative to it. */
  setOrigin(x: number, y: number, z: number): void {
    this.core.setOrigin(x, y, z);
  }

  /** This frame's instance bounds, relative to the origin. */
  setBounds(min: Vector3, max: Vector3): void {
    this.core.setBounds(min, max);
  }

  /** Packs this frame's instances (already culled by InstanceBatches) and uploads once. */
  update(batches: InstanceBatches): void {
    this.source.batches = batches;
    this.core.update(this.source);
  }

  dispose(): void {
    this.core.dispose();
  }
}
