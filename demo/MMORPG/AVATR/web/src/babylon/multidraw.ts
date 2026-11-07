/**
 * Multi-draw (M3, the instanced default when WEBGL_multi_draw exists; `?multidraw=0` keeps per-template draws; README §6.4
 * design (b)): every instanced template sharing a class material is concatenated into ONE merged mesh, drawn with ONE
 * `WEBGL_multi_draw` call per pass: one sub-draw per (template mesh × level) with instances this frame. Draws become ∝
 * class materials, not models × levels.
 *
 * WebGL2 has no baseInstance (Chrome exposes WEBGL_multi_draw, not the base_instance variant), so instance data leaves
 * the attributes: slot = base[gl_DrawID] + gl_InstanceID indexes an instance texture (11 texels per slot: placement
 * matrix 4, tint + bone row 1, region colours 3, VAT 3). See DynSkinPlugin's DYNMULTI path.
 *
 * Babylon coupling (pinned to 9.26.2 by test): the merged mesh's `_draw` is replaced so that, once Babylon has bound
 * the effect, uniforms and geometry, the draw itself is `multiDrawElementsInstancedWEBGL`; and every vertex shader using
 * gl_DrawID gets `#extension GL_ANGLE_multi_draw : require` (material path and shadow depth wrapper, patchCreateEffect).
 * Shadows: casters are packed first in each sub-draw, the shadow pass draws that prefix (shadow LOD).
 */
import { BoundingInfo, Mesh, MultiMaterial, PBRMaterial, RawTexture, ShadowDepthWrapper, Texture, VertexBuffer, type AbstractMesh, type Material, type Scene, type ShadowGenerator, type SubMesh, type Vector3 } from '@babylonjs/core';
import { FLAGS_KIND, applyFlagsShading } from '@mmorpg/asset/babylon';
import { DynSkinPlugin, multiDrawTextures, type BoneRows, type FrameData, type InstanceBatches, type ModelTemplate } from './instanced';

const SLOTS_PER_ROW = 128;
const TEXELS_PER_SLOT = 11; // placement 4, tint+row 1, colours 3, VAT 3
const MAX_DRAWS = 1024;
const IDX_TEXELS_PER_ROW = 1024; // 4 indices per texel

interface Range {
  readonly template: ModelTemplate;
  readonly indexStart: number;
  readonly indexCount: number;
}

interface Batch {
  readonly mesh: Mesh;
  readonly ranges: readonly Range[];
  readonly base: Float32Array;
  readonly baseTex: RawTexture;
  counts: Int32Array;
  offsets: Int32Array;
  instances: Int32Array;
  /** Shadow LOD: per sub-draw, how many of its (caster-first) instances the shadow pass draws. */
  shadowInstances: Int32Array;
  draws: number;
  /** Tier-based reception: the twin draws the same geometry without shadow reception (instances whose recv flag is 0). */
  twin: Batch | null;
  /** Which instances this batch takes: 1 = receivers, 0 = non-receivers, -1 = all (no twin). */
  takes: number;
}

interface MultiDrawExt {
  multiDrawElementsInstancedWEBGL(
    mode: number, counts: Int32Array, countsOffset: number, type: number, offsets: Int32Array, offsetsOffset: number,
    instanceCounts: Int32Array, instanceCountsOffset: number, drawcount: number,
  ): void;
}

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

/** Inserts the multi-draw extension in the DYNMULTI vertex variant (a plugin cannot place it before the code). */
function enableDrawId(mat: Material): void {
  const m = mat as Material & { __avatrDrawId?: boolean };
  if (m.__avatrDrawId) {
    return;
  }
  m.__avatrDrawId = true;
  m.customShaderNameResolve = (name, _u, _ub, _s, _d, _a, options) => {
    if (options) {
      options.processFinalCode = (type: string, code: string): string =>
        // defines are prepended by the engine later, so test the code itself: any source using gl_DrawID gets the directive
        type === 'vertex' && code.includes('gl_DrawID') ? withDrawIdExtension(code) : code;
    }
    return name;
  };
}

/**
 * Every effect whose vertex code uses gl_DrawID gets the directive, whoever creates it: the material path sets
 * `processFinalCode` through `customShaderNameResolve`, but the shadow pass's ShadowDepthWrapper builds its depth effect
 * from the material's source with a plain `engine.createEffect` (no hook). Wrapping createEffect once per engine covers
 * both; options-form calls only (the form both paths use, thinEngine.pure.js 9.26.2).
 */
function patchCreateEffect(scene: Scene): void {
  const engine = scene.getEngine() as unknown as { createEffect: (...a: unknown[]) => unknown; __avatrDrawId?: boolean };
  if (engine.__avatrDrawId) {
    return;
  }
  engine.__avatrDrawId = true;
  const original = engine.createEffect.bind(engine);
  engine.createEffect = (baseName: unknown, options: unknown, ...rest: unknown[]) => {
    const o = options as { attributes?: unknown; processFinalCode?: ((t: string, c: string) => string) | null } | null;
    if (o && typeof o === 'object' && o.attributes !== undefined) {
      const prev = o.processFinalCode ?? null;
      o.processFinalCode = (type: string, code: string): string => {
        const c = prev ? prev(type, code) : code;
        return type === 'vertex' && c.includes('gl_DrawID') ? withDrawIdExtension(c) : c;
      };
    }
    return original(baseName, options, ...rest);
  };
}

/** Instance slots one instance of a template takes: one per drawn (mesh × sub-material). */
export function instanceParts(t: ModelTemplate): number {
  let n = 0;
  for (const mesh of t.meshes) {
    const mat = mesh.material;
    if (mat instanceof MultiMaterial) {
      for (const sm of mesh.subMeshes) {
        if (mat.subMaterials[sm.materialIndex]) {
          n++;
        }
      }
    } else if (mat) {
      n++;
    }
  }
  return n;
}

export class MultiDraw {
  private readonly batches: Batch[] = [];
  private readonly ext: MultiDrawExt;
  private readonly gl: WebGL2RenderingContext;
  /** Multi-draw calls issued last frame (one per drawn merged mesh): the state probe does not see raw multi-draw calls. */
  lastCalls = 0;
  lastSubDraws = 0;
  /** Instances drawn into the shadow map last frame (shadow LOD check). */
  lastShadowInstances = 0;
  /** Set while the shadow generator renders its map: the patched draw then uses the caster counts. */
  private inShadowPass = false;
  /** ONE instance texture for every merged mesh (slots run on across meshes): one bind, one upload per frame. */
  private readonly inst: Float32Array;
  private readonly instTex: RawTexture;
  private readonly slots: number;
  /** Index entries (part assemblies): per sub-draw, the record slot each instance reads. */
  private readonly idx: Float32Array;
  private readonly idxTex: RawTexture;
  private readonly idxCap: number;
  private fillIdx = 0;
  /** Instances that found no slot (capacity) or no sub-draw (MAX_DRAWS) last frame: must stay 0 (probe, part check). */
  lastDropped = 0;
  private shadowObservers: { remove(): void }[] = [];
  /** Materials this object created (the untextured class material): disposed with it. */
  private readonly ownMaterials: Material[] = [];

  /**
   * @param shadows the merged meshes cast shadows through it: the shadow pass calls the same patched `_draw` with the
   *   ShadowDepthWrapper effect, whose source is the material's processed vertex code (the drawID directive included).
   * @param bounds the crowd box: a merged mesh keeps one bounding box and the light fits its frustum to it.
   * @param slots instance slots per frame: the most instance parts the actors can draw at once (Σ per actor of
   *   `instanceParts` over the templates it draws together; levels are alternatives, part swaps add up).
   */
  constructor(
    scene: Scene,
    templates: Iterable<ModelTemplate>,
    slots: number,
    rows: BoneRows,
    shadows: ShadowGenerator | null = null,
    bounds: readonly [Vector3, Vector3] | null = null,
    /** Tier-based reception: each class gets a non-receiving twin, instances routed by their recv flag. */
    tierReception = false,
    /** Index entries per frame (Σ parts of the part-assembled actors); 0 = no part assemblies. */
    indexCapacity = 0,
  ) {
    const engine = scene.getEngine() as unknown as { _gl: WebGL2RenderingContext };
    this.gl = engine._gl;
    const ext = this.gl.getExtension('WEBGL_multi_draw') as MultiDrawExt | null;
    if (!ext) {
      throw new Error('WEBGL_multi_draw not supported: keep the per-template path');
    }
    this.ext = ext;
    patchCreateEffect(scene);
    // Group (template mesh, sub-mesh) by class: every array-sampling material of one texture array draws in ONE merged mesh
    // (metallic rides in the per-vertex flags G; KayKit roughness is uniform); untextured materials (the emissive "Glow"
    // eyes) keep their own group.
    type Part = { t: ModelTemplate; mesh: Mesh; sub: SubMesh | null; mat: Material };
    const groups = new Map<string, { mat: Material; parts: Part[] }>();
    const add = (part: Part): void => {
      // untextured materials (flat colours, KayKit's emissive "Glow" eyes) share ONE group: colour per vertex (below)
      const key = part.mat.name.startsWith('characters:') ? (part.mat.name.split('|')[0] ?? part.mat.name) : 'untextured';
      const g = groups.get(key) ?? groups.set(key, { mat: part.mat, parts: [] }).get(key);
      g?.parts.push(part);
    };
    for (const t of templates) {
      for (const mesh of t.meshes) {
        const mat = mesh.material;
        if (mat instanceof MultiMaterial) {
          for (const sm of mesh.subMeshes) {
            const sub = mat.subMaterials[sm.materialIndex];
            if (sub) {
              add({ t, mesh, sub: sm, mat: sub });
            }
          }
        } else if (mat) {
          add({ t, mesh, sub: null, mat });
        }
      }
    }
    this.slots = Math.max(1, slots);
    const texRows = Math.max(1, Math.ceil(this.slots / SLOTS_PER_ROW));
    this.inst = new Float32Array(SLOTS_PER_ROW * TEXELS_PER_SLOT * 4 * texRows);
    this.instTex = RawTexture.CreateRGBATexture(this.inst, SLOTS_PER_ROW * TEXELS_PER_SLOT, texRows, scene, false, false, Texture.NEAREST_SAMPLINGMODE, 1);
    const idxRows = Math.max(1, Math.ceil(Math.max(1, indexCapacity) / (IDX_TEXELS_PER_ROW * 4)));
    this.idxCap = idxRows * IDX_TEXELS_PER_ROW * 4;
    this.idx = new Float32Array(this.idxCap);
    this.idxTex = RawTexture.CreateRGBATexture(this.idx, IDX_TEXELS_PER_ROW, idxRows, scene, false, false, Texture.NEAREST_SAMPLINGMODE, 1);
    for (const [key, { mat: first, parts }] of groups) {
      const flat = key === 'untextured';
      const data = new Map<string, number[]>(KINDS.map(([k]) => [k, []]));
      const colours: number[] = [];
      const indices: number[] = [];
      const ranges: Range[] = [];
      let vbase = 0;
      for (const { t, mesh, sub, mat: partMat } of parts) {
        const nv = mesh.getTotalVertices();
        const pm = partMat as unknown as {
          metallic?: number | null;
          albedoColor?: { r: number; g: number; b: number };
          emissiveColor?: { r: number; g: number; b: number };
        };
        const metallic = pm.metallic ?? 0;
        const em = pm.emissiveColor;
        const glow = !!em && em.r + em.g + em.b > 0.01;
        if (flat) {
          // the part's colour per vertex (its emissive colour when it glows: flags R = 1 makes albedo × R its emission)
          const c = glow && em ? em : (pm.albedoColor ?? { r: 1, g: 1, b: 1 });
          for (let i = 0; i < nv; i++) {
            colours.push(c.r, c.g, c.b, 1);
          }
        }
        for (const [k, size] of KINDS) {
          const src = mesh.getVerticesData(k);
          const dst = data.get(k) as number[];
          if (src) {
            for (let i = 0; i < nv * size; i++) {
              dst.push(src[i] ?? 0);
            }
          } else {
            // absent buffer: neutral value (flags: no glow, the material's metallic, layer 0, opaque)
            const def = k === FLAGS_KIND ? [flat && glow ? 1 : 0, metallic, 0, 1] : k === 'dynRegion' ? [-1, 1] : new Array<number>(size).fill(0);
            for (let i = 0; i < nv; i++) {
              dst.push(...def);
            }
          }
        }
        const idx = mesh.getIndices() ?? [];
        const start = sub ? sub.indexStart : 0;
        const count = sub ? sub.indexCount : idx.length;
        ranges.push({ template: t, indexStart: indices.length, indexCount: count });
        for (let i = start; i < start + count; i++) {
          indices.push((idx[i] ?? 0) + vbase);
        }
        vbase += nv;
      }
      const merged = new Mesh(`multidraw:${key}`, scene);
      for (const [k, size] of KINDS) {
        merged.setVerticesData(k, new Float32Array(data.get(k) as number[]), false, size);
      }
      merged.setIndices(new Uint32Array(indices));
      let mat: Material = first;
      if (flat) {
        merged.setVerticesData(VertexBuffer.ColorKind, new Float32Array(colours), false, 4);
        const pbr = new PBRMaterial('multidraw:untextured', scene);
        pbr.metallic = 0;
        pbr.roughness = (first as unknown as { roughness?: number | null }).roughness ?? 0.5;
        pbr.albedoColor.set(1, 1, 1);
        new DynSkinPlugin(pbr, rows);
        pbr.shadowDepthWrapper = new ShadowDepthWrapper(pbr, scene);
        this.ownMaterials.push(pbr);
        mat = pbr;
      }
      merged.material = mat;
      merged.alwaysSelectAsActiveMesh = true;
      merged.doNotSyncBoundingInfo = true;
      merged.isPickable = false;
      // `?charrecv=0` (GPU margin experiment): characters cast but do not receive shadows (no PCF on character pixels)
      merged.receiveShadows = new URLSearchParams(location.search).get('charrecv') !== '0';
      if (bounds) {
        merged.setBoundingInfo(new BoundingInfo(bounds[0], bounds[1]));
      }
      shadows?.addShadowCaster(merged, false);
      if (shadows && this.shadowObservers.length === 0) {
        // removed in dispose: every rebuild made a MultiDraw and the old ones' observers stayed on the generator
        const before = shadows.onBeforeShadowMapRenderObservable.add(() => {
          this.inShadowPass = true;
        });
        const after = shadows.onAfterShadowMapRenderObservable.add(() => {
          this.inShadowPass = false;
        });
        this.shadowObservers.push(
          { remove: () => shadows.onBeforeShadowMapRenderObservable.remove(before) },
          { remove: () => shadows.onAfterShadowMapRenderObservable.remove(after) },
        );
      }
      enableDrawId(mat);
      // the merged mesh always carries flags (lod0 parts get their material's metallic in G): the flags plugin must be on
      applyFlagsShading([merged]);
      const base = new Float32Array(MAX_DRAWS * 4);
      const baseTex = RawTexture.CreateRGBATexture(base, MAX_DRAWS, 1, scene, false, false, Texture.NEAREST_SAMPLINGMODE, 1);
      multiDrawTextures.set(merged, { inst: this.instTex, base: baseTex, idx: this.idxTex });
      const mk = (mesh: Mesh, baseArr: Float32Array, baseT: RawTexture, takes: number): Batch => ({
        mesh, ranges, base: baseArr, baseTex: baseT,
        counts: new Int32Array(ranges.length), offsets: new Int32Array(ranges.length), instances: new Int32Array(ranges.length),
        shadowInstances: new Int32Array(ranges.length), draws: 0, twin: null, takes,
      });
      const b = mk(merged, base, baseTex, tierReception ? 1 : -1);
      this.patchDraw(b);
      if (tierReception) {
        // same geometry (clone shares it), no shadow reception, its own sub-draw list: +1 lit draw per class
        const twinMesh = merged.clone(`${merged.name}|norecv`, null, true) as Mesh;
        twinMesh.receiveShadows = false;
        twinMesh.alwaysSelectAsActiveMesh = true;
        twinMesh.doNotSyncBoundingInfo = true;
        if (bounds) {
          twinMesh.setBoundingInfo(new BoundingInfo(bounds[0], bounds[1]));
        }
        shadows?.addShadowCaster(twinMesh, false);
        const tBase = new Float32Array(MAX_DRAWS * 4);
        const tBaseTex = RawTexture.CreateRGBATexture(tBase, MAX_DRAWS, 1, scene, false, false, Texture.NEAREST_SAMPLINGMODE, 1);
        multiDrawTextures.set(twinMesh, { inst: this.instTex, base: tBaseTex, idx: this.idxTex });
        const t = mk(twinMesh, tBase, tBaseTex, 0);
        this.patchDraw(t);
        b.twin = t;
      }
      this.batches.push(b);
    }
  }

  /** The merged meshes' bounds (directional-light shadow fitting will need the crowd box, as on the template path). */
  get meshes(): readonly Mesh[] {
    return this.batches.map((b) => b.mesh);
  }

  private patchDraw(b: Batch): void {
    const gl = this.gl;
    const ext = this.ext;
    // Babylon has bound effect, uniforms and geometry when `_draw` runs (mesh.pure.js, 9.26.2): only the call changes.
    (b.mesh as unknown as { _draw: (sm: SubMesh, fill: number, n: number) => Mesh })._draw = () => {
      if (b.draws > 0) {
        // shadow pass: each sub-draw's instances are caster-first, so a smaller count draws exactly the casters
        const n = this.inShadowPass ? b.shadowInstances : b.instances;
        ext.multiDrawElementsInstancedWEBGL(gl.TRIANGLES, b.counts, 0, gl.UNSIGNED_INT, b.offsets, 0, n, 0, b.draws);
        if (this.inShadowPass) {
          for (let i = 0; i < b.draws; i++) {
            this.lastShadowInstances += n[i] ?? 0;
          }
        }
        this.lastCalls++;
        this.lastSubDraws += b.draws;
      }
      return b.mesh;
    };
  }

  /** Packs this frame's per-template instances (already culled by InstanceBatches) into each batch's textures. */
  update(batches: InstanceBatches): void {
    this.lastCalls = 0;
    this.lastSubDraws = 0;
    this.lastShadowInstances = 0;
    this.lastDropped = 0;
    // character records first (part assemblies): slots [0, R), their parts' index entries point here
    const rec = batches.records;
    const r = Math.min(rec.count, this.slots);
    this.lastDropped += rec.count - r;
    for (let i = 0; i < r; i++) {
      this.writeSlot(i, rec, i);
    }
    this.fillSlot = r;
    this.fillIdx = 0;
    let any = r > 0;
    let anyIdx = false;
    for (const top of this.batches) {
      for (let tw = 0; tw < 2; tw++) {
        const b = tw === 0 ? top : top.twin;
        if (b) {
          const i0 = this.fillIdx;
          any = this.fill(b, batches) || any;
          anyIdx ||= this.fillIdx > i0;
        }
      }
    }
    if (any) {
      this.instTex.update(this.inst);
    }
    if (anyIdx) {
      this.idxTex.update(this.idx);
    }
  }

  /** One instance's 11 texels at `slot`: entry `i` of `f`. */
  private writeSlot(slot: number, f: FrameData, i: number): void {
    const o = slot * TEXELS_PER_SLOT * 4; // rows of SLOTS_PER_ROW slots, packed: (slot % S + ⌊slot / S⌋ × S) = slot
    const dst = this.inst;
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

  private fillSlot = 0;

  /** Packs one batch's sub-draws (instances it takes, casters first); returns whether it draws anything. */
  private fill(b: Batch, batches: InstanceBatches): boolean {
    let slot = this.fillSlot;
    let any = false;
    {
      let d = 0;
      for (const r of b.ranges) {
        const f = batches.frameData(r.template);
        const k = f?.count ?? 0;
        if (!f || k === 0) {
          continue;
        }
        if (d >= MAX_DRAWS || (f.indexed ? this.fillIdx + k > this.idxCap : slot + k > this.slots)) {
          // visible, measured: a silent skip here hid undersized slots with part swaps (each part took a slot)
          this.lastDropped += k;
          continue;
        }
        b.counts[d] = r.indexCount;
        b.offsets[d] = r.indexStart * 4;
        const first = f.indexed ? this.fillIdx : slot;
        b.base[d * 4] = first;
        b.base[d * 4 + 1] = f.indexed ? 1 : 0;
        // casters first, then the rest (two passes over the template's instances): the shadow pass draws a prefix
        let casters = 0;
        for (let pass = 0; pass < 2; pass++) {
        for (let i = 0; i < k; i++) {
          if ((f.casts[i] === 1) !== (pass === 0)) {
            continue;
          }
          if (b.takes >= 0 && f.recv[i] !== b.takes) {
            continue; // the other batch of the pair draws it
          }
          if (pass === 0) {
            casters++;
          }
          if (f.indexed) {
            this.idx[this.fillIdx++] = f.refs[i] as number; // the character record's slot (records sit at [0, R))
          } else {
            this.writeSlot(slot++, f, i);
          }
        }
        }
        const drawn = (f.indexed ? this.fillIdx : slot) - first;
        b.instances[d] = drawn;
        b.shadowInstances[d] = casters;
        if (drawn > 0) {
          d++;
        }
      }
      b.draws = d;
      (b.mesh as AbstractMesh).isVisible = d > 0;
      if (d > 0) {
        b.baseTex.update(b.base);
        any = true;
      }
    }
    this.fillSlot = slot;
    return any;
  }

  dispose(): void {
    for (const top of this.batches) {
      for (const b of [top, top.twin]) {
        if (b) {
          multiDrawTextures.delete(b.mesh);
          b.baseTex.dispose();
          b.mesh.dispose(false, false);
        }
      }
    }
    this.batches.length = 0;
    this.instTex.dispose();
    this.idxTex.dispose();
    for (const o of this.shadowObservers) {
      o.remove();
    }
    this.shadowObservers = [];
    for (const m of this.ownMaterials) {
      m.dispose();
    }
    this.ownMaterials.length = 0;
  }
}
