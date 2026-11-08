/**
 * Static multi-draw core (RENDR; extracted from AVATR's M3 multi-draw, README). Every template sharing a class material
 * is concatenated into ONE merged mesh, drawn with ONE `WEBGL_multi_draw` call per pass: one sub-draw per (template mesh
 * × sub-material) with instances this frame. Draws become ∝ class materials, not models × levels.
 *
 * Instance data lives in textures (see shader.ts): the caller's `DrawSource.write` fills `texelsPerSlot` texels per
 * instance, placement in texels 0-3 by contract; a material plugin including the shader chunks reads them.
 *
 * Babylon coupling (pinned to 9.26.2 by test): the merged mesh's `_draw` is replaced so that, once Babylon has bound the
 * effect, uniforms and geometry, the draw itself is `multiDrawElementsInstancedWEBGL`; every vertex shader using gl_DrawID
 * gets `#extension GL_ANGLE_multi_draw : require` (material path and shadow depth wrapper: the createEffect wrapper).
 * Shadows: casters are packed first in each sub-draw, the shadow pass draws that prefix (shadow LOD).
 *
 * Pitfalls carried over from AVATR (README): shared materials keep the textures they were built with (reset them on a
 * rebuild that replaces them: the grow-path bug); a merged mesh keeps ONE bounding box (pass `bounds`, or the light fits
 * the shadow frustum to the origin); shadow observers are removed on dispose; overflow is counted, never silent.
 */
import {
  BoundingInfo,
  Mesh,
  MultiMaterial,
  RawTexture,
  ShadowDepthWrapper,
  Texture,
  type AbstractMesh,
  type Effect,
  type Material,
  type Scene,
  type ShadowGenerator,
  type SubMesh,
  type Vector3,
} from '@babylonjs/core';
import { MAX_DRAWS, packBatch, type FrameView, type PackBatch, type PackCursor, type PackRange, type PackTargets } from './pack';
import { IDX_TEXELS_PER_ROW, bindMultiDraw, multiDrawTextures, slotsPerRow, withDrawIdExtension, type InstanceLayout } from './shader';

/** Anything drawn by MultiDraw: a set of template meshes (a kit piece, a LOD level, a character part…). */
export interface DrawTemplate {
  readonly meshes: readonly Mesh[];
}

/** One (template mesh × sub-material) merged into a class mesh. */
export interface Part<T extends DrawTemplate> {
  readonly t: T;
  readonly mesh: Mesh;
  readonly sub: SubMesh | null;
  readonly mat: Material;
}

/** What the caller provides each frame. */
export interface DrawSource<T extends DrawTemplate> {
  /** This frame's instances of `t` (already culled by the caller), or null for none. */
  frame(t: T): FrameView | null;
  /** Writes instance `i` of `t`: texelsPerSlot × 4 floats at dst[o…]. Called after `frame(t)`, for direct entries only. */
  write(t: T, i: number, dst: Float32Array, o: number): void;
  /** Indexed draws: the records the index entries point at (slots [0, count)). */
  readonly records?: { readonly count: number; write(i: number, dst: Float32Array, o: number): void } | null;
}

export interface MultiDrawOptions<T extends DrawTemplate> {
  readonly templates: Iterable<T>;
  readonly layout: InstanceLayout;
  /** Instance slots per frame (records included). Overflow is counted in `lastDropped`. */
  readonly slots: number;
  /** Index entries per frame (0 = no indexed draws). */
  readonly indexCapacity?: number;
  /** Vertex buffers merged into the class meshes, in order. */
  readonly attributes: readonly (readonly [kind: string, size: number])[];
  /** Which parts share a class mesh (one merged mesh per key). */
  groupKey(part: Part<T>): string;
  /** Extra per-group buffers (merged after `attributes`), e.g. a colour per vertex for an untextured group. */
  groupAttributes?(key: string): readonly (readonly [kind: string, size: number])[];
  /** Per-vertex value when a part has no such buffer (default: zeros). */
  fallback?(kind: string, part: Part<T>): readonly number[] | null;
  /** The class mesh's material (default: the group's first part's). One created here is disposed with the MultiDraw. */
  groupMaterial?(key: string, first: Material, parts: readonly Part<T>[]): Material;
  /** Called on each class mesh after its build (e.g. a shading plugin, receiveShadows). */
  onMesh?(mesh: Mesh, key: string): void;
  readonly shadows?: ShadowGenerator | null;
  /** The whole draw box: a merged mesh keeps one bounding box, which the light fits its shadow frustum to. */
  readonly bounds?: readonly [Vector3, Vector3] | null;
  /** Each class gets a non-receiving twin; instances are routed by their recv flag. */
  readonly tierReception?: boolean;
  /**
   * Grow the instance / index textures when a frame needs more than they hold (default true): the frame is counted first,
   * the textures re-created ×1.5 beyond the need, then packed; nothing is dropped. false = fixed capacity, overflow counted
   * in `lastDropped` (the caller may call `ensureCapacity`).
   */
  readonly autoGrow?: boolean;
  /**
   * Binds the material plugin's OWN textures on the effect about to draw, every draw (lit pass and shadow pass). Babylon skips
   * a material's bind when material and effect repeat (scene material cache), so textures bound only in `bindForSubMesh`
   * are whatever an earlier draw left on those units; bind here every texture the plugin samples.
   */
  bindTextures?(effect: Effect, mesh: Mesh): void;
}

interface MultiDrawExt {
  multiDrawElementsInstancedWEBGL(
    mode: number, counts: Int32Array, countsOffset: number, type: number, offsets: Int32Array, offsetsOffset: number,
    instanceCounts: Int32Array, instanceCountsOffset: number, drawcount: number,
  ): void;
}

interface Batch<T> extends PackBatch<T> {
  readonly mesh: Mesh;
  readonly baseTex: RawTexture;
  twin: Batch<T> | null;
  /** Casters packed this frame: 0 = the shadow pass skips this mesh's draw. */
  casters: number;
  /** Distinct vertices each range references, by its byte offset in the index buffer (drawn-vertex counters). */
  readonly vertsAt: ReadonlyMap<number, number>;
}

/** Inserts the multi-draw extension in a material's vertex variant (a plugin cannot place it before the code). */
function enableDrawId(mat: Material): void {
  const m = mat as Material & { __rendrDrawId?: boolean };
  if (m.__rendrDrawId) {
    return;
  }
  m.__rendrDrawId = true;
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
export function patchCreateEffect(scene: Scene): void {
  const engine = scene.getEngine() as unknown as { createEffect: (...a: unknown[]) => unknown; __rendrDrawId?: boolean };
  if (engine.__rendrDrawId) {
    return;
  }
  engine.__rendrDrawId = true;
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

/** Whether this engine can multi-draw (else keep a per-template path). */
export function multiDrawSupported(scene: Scene): boolean {
  const gl = (scene.getEngine() as unknown as { _gl?: WebGL2RenderingContext })._gl;
  return !!gl?.getExtension('WEBGL_multi_draw');
}

/** Instance slots one instance of a template takes: one per drawn (mesh × sub-material). */
export function instanceParts(t: DrawTemplate): number {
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

export class MultiDraw<T extends DrawTemplate> {
  private readonly batches: Batch<T>[] = [];
  private readonly ext: MultiDrawExt;
  private readonly gl: WebGL2RenderingContext;
  private readonly tps: number;
  /** Multi-draw calls issued this frame so far (reset before each render; one per drawn class mesh and pass). */
  lastCalls = 0;
  lastSubDraws = 0;
  /** Instances drawn into the shadow map last frame. */
  lastShadowInstances = 0;
  /** Instances that found no slot / index entry / sub-draw last frame: must stay 0. */
  lastDropped = 0;
  /**
   * What the multi-draws drew last frame, per pass: Σ over sub-draws of indexCount / 3 × instances, and of the range's distinct
   * vertices × instances (vertex shader invocations, post-transform cache aside). Babylon's `getActiveIndices()` counts a
   * class mesh's whole merged index buffer once whatever the instance count, so it cannot report this.
   */
  lastTriangles = 0;
  lastVertices = 0;
  lastInstances = 0;
  lastShadowTriangles = 0;
  lastShadowVertices = 0;
  private inShadowPass = false;
  /** ONE instance texture for every class mesh (slots run on across meshes): one bind, one upload per frame. */
  private inst: Float32Array;
  private instTex: RawTexture;
  private idx: Float32Array;
  private idxTex: RawTexture;
  private readonly cursor: PackCursor = { slot: 0, idx: 0, dropped: 0 };
  private targets: PackTargets;
  private readonly scene: Scene;
  private readonly spr: number;
  private readonly autoGrow: boolean;
  /** Every template, with the ranges (slots per instance) it has across the class meshes (indexed: no per-frame iterator). */
  private readonly templateRanges = new Map<T, number>();
  private templateList: T[] = [];
  private rangeCounts = new Int32Array(0);
  /** Per-frame callbacks, built once (a closure per update was garbage). */
  private readonly frameFn = (t: T): FrameView | null => this.source?.frame(t) ?? null;
  private readonly bindFn = (t: T): void => {
    this.writing = t;
  };
  /** Times the textures grew (probe). */
  grows = 0;
  private source: DrawSource<T> | null = null;
  private writing: T | null = null;
  private shadowObservers: { remove(): void }[] = [];
  private frameObserver: { remove(): void } | null = null;
  private readonly ownMaterials: Material[] = [];

  constructor(scene: Scene, o: MultiDrawOptions<T>) {
    this.gl = (scene.getEngine() as unknown as { _gl: WebGL2RenderingContext })._gl;
    const ext = this.gl.getExtension('WEBGL_multi_draw') as MultiDrawExt | null;
    if (!ext) {
      throw new Error('WEBGL_multi_draw not supported: keep a per-template path');
    }
    this.ext = ext;
    patchCreateEffect(scene);
    this.tps = o.layout.texelsPerSlot;
    this.scene = scene;
    this.autoGrow = o.autoGrow ?? true;
    this.bindTexturesHook = o.bindTextures ?? null;
    // per-frame counters (a static scene packs once and never calls update again)
    const fo = scene.onBeforeRenderObservable.add(() => {
      this.lastCalls = 0;
      this.lastSubDraws = 0;
      this.lastShadowInstances = 0;
      this.lastTriangles = 0;
      this.lastVertices = 0;
      this.lastInstances = 0;
      this.lastShadowTriangles = 0;
      this.lastShadowVertices = 0;
    });
    this.frameObserver = { remove: () => scene.onBeforeRenderObservable.remove(fo) };
    const spr = slotsPerRow(o.layout);
    this.spr = spr;
    const groups = new Map<string, { mat: Material; parts: Part<T>[] }>();
    const add = (part: Part<T>): void => {
      const key = o.groupKey(part);
      this.templateRanges.set(part.t, (this.templateRanges.get(part.t) ?? 0) + 1);
      const g = groups.get(key) ?? groups.set(key, { mat: part.mat, parts: [] }).get(key);
      g?.parts.push(part);
    };
    for (const t of o.templates) {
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
    ({ inst: this.inst, tex: this.instTex } = this.makeInst(Math.max(1, o.slots)));
    ({ idx: this.idx, tex: this.idxTex } = this.makeIdx(Math.max(1, o.indexCapacity ?? 0)));
    this.targets = this.makeTargets();
    this.templateList = [...this.templateRanges.keys()];
    this.rangeCounts = Int32Array.from(this.templateList.map((t) => this.templateRanges.get(t) ?? 0));
    for (const [key, { mat: first, parts }] of groups) {
      const kinds = [...o.attributes, ...(o.groupAttributes?.(key) ?? [])];
      // typed-array merge: size everything first, then fill preallocated buffers (number[] pushes per float cost TERRA
      // 11 ms per rebuild of a 183-template, 46k-vertex group)
      let totalV = 0;
      let totalI = 0;
      const idxOf: (Uint32Array | Uint16Array | Int32Array | number[])[] = [];
      for (const part of parts) {
        totalV += part.mesh.getTotalVertices();
        const idx = part.mesh.getIndices() ?? [];
        idxOf.push(idx as Uint32Array | number[]);
        totalI += part.sub ? part.sub.indexCount : idx.length;
      }
      const data = kinds.map(([, size]) => new Float32Array(totalV * size));
      const indices = new Uint32Array(totalI);
      const ranges: PackRange<T>[] = [];
      const vertsAt = new Map<number, number>();
      let vbase = 0;
      let ibase = 0;
      let seen = new Uint8Array(0);
      for (let pi = 0; pi < parts.length; pi++) {
        const part = parts[pi] as Part<T>;
        const { t, mesh, sub } = part;
        const nv = mesh.getTotalVertices();
        for (let ki = 0; ki < kinds.length; ki++) {
          const [k, size] = kinds[ki] as [string, number];
          const dst = data[ki] as Float32Array;
          const src = mesh.getVerticesData(k);
          if (src) {
            const n = nv * size;
            if (src.length >= n) {
              dst.set(src.length === n ? src : ArrayBuffer.isView(src) ? (src as Float32Array).subarray(0, n) : (src as number[]).slice(0, n), vbase * size);
            } else {
              dst.set(src, vbase * size); // short source: the rest stays 0 (as before)
            }
          } else {
            const def = o.fallback?.(k, part);
            if (def) {
              for (let i = 0, d = vbase * size; i < nv; i++, d += size) {
                for (let c = 0; c < size; c++) {
                  dst[d + c] = def[c] ?? 0;
                }
              }
            }
          }
        }
        const idx = idxOf[pi] as ArrayLike<number>;
        const istart = sub ? sub.indexStart : 0;
        const count = sub ? sub.indexCount : idx.length;
        ranges.push({ template: t, indexStart: ibase, indexCount: count });
        if (seen.length < nv) {
          seen = new Uint8Array(nv);
        } else {
          seen.fill(0, 0, nv);
        }
        let distinct = 0;
        for (let i = istart, d = ibase; i < istart + count; i++, d++) {
          const v = idx[i] ?? 0;
          if (seen[v] === 0) {
            seen[v] = 1;
            distinct++;
          }
          indices[d] = v + vbase;
        }
        vertsAt.set(ibase * 4, distinct);
        ibase += count;
        vbase += nv;
      }
      const merged = new Mesh(`multidraw:${key}`, scene);
      for (let ki = 0; ki < kinds.length; ki++) {
        const [k, size] = kinds[ki] as [string, number];
        merged.setVerticesData(k, data[ki] as Float32Array, false, size);
      }
      merged.setIndices(indices);
      // the multi-draw call reads 32-bit indices at byte offsets × 4 (pack.ts)
      if (merged.geometry?.getIndexBuffer()?.is32Bits === false) {
        throw new Error(`multidraw group ${key}: index buffer stored as 16-bit`);
      }
      // winding: a new Mesh does not inherit the glTF meshes' side orientation (RH scenes load them counter-clockwise);
      // without this the class mesh draws inside out. All parts of a group must agree (checked).
      const side = parts[0]?.mesh.sideOrientation;
      if (parts.some((q) => q.mesh.sideOrientation !== side)) {
        throw new Error(`multidraw group ${key}: parts with different side orientations cannot share one mesh`);
      }
      if (side !== undefined && side !== null) {
        merged.sideOrientation = side;
      }
      const mat = o.groupMaterial?.(key, first, parts) ?? first;
      if (mat !== first) {
        this.ownMaterials.push(mat);
      }
      merged.material = mat;
      merged.alwaysSelectAsActiveMesh = true;
      merged.doNotSyncBoundingInfo = true;
      merged.isPickable = false;
      merged.receiveShadows = true;
      if (o.bounds) {
        merged.setBoundingInfo(new BoundingInfo(o.bounds[0], o.bounds[1]));
      }
      const shadows = o.shadows ?? null;
      shadows?.addShadowCaster(merged, false);
      if (shadows && this.shadowObservers.length === 0) {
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
      if (shadows && !mat.shadowDepthWrapper) {
        // the shadow pass must run the material's own vertex code (the placement from the instance texture): without a
        // wrapper Babylon's default depth shader draws every instance untransformed, at the origin
        mat.shadowDepthWrapper = new ShadowDepthWrapper(mat, scene);
      }
      enableDrawId(mat);
      o.onMesh?.(merged, key);
      const mk = (mesh: Mesh, takes: number): Batch<T> => {
        const base = new Float32Array(MAX_DRAWS * 4);
        const baseTex = RawTexture.CreateRGBATexture(base, MAX_DRAWS, 1, scene, false, false, Texture.NEAREST_SAMPLINGMODE, 1);
        multiDrawTextures.set(mesh, { inst: this.instTex, base: baseTex, idx: this.idxTex });
        const b: Batch<T> = {
          mesh, ranges, base, baseTex,
          counts: new Int32Array(ranges.length), offsets: new Int32Array(ranges.length), instances: new Int32Array(ranges.length),
          shadowInstances: new Int32Array(ranges.length), draws: 0, twin: null, takes, casters: 0, vertsAt,
        };
        this.patchDraw(b);
        return b;
      };
      const b = mk(merged, o.tierReception ? 1 : -1);
      if (o.tierReception) {
        // same geometry (clone shares it), no shadow reception, its own sub-draw list: +1 lit draw per class
        const twinMesh = merged.clone(`${merged.name}|norecv`, null, true) as Mesh;
        twinMesh.receiveShadows = false;
        twinMesh.alwaysSelectAsActiveMesh = true;
        twinMesh.doNotSyncBoundingInfo = true;
        if (o.bounds) {
          twinMesh.setBoundingInfo(new BoundingInfo(o.bounds[0], o.bounds[1]));
        }
        shadows?.addShadowCaster(twinMesh, false);
        b.twin = mk(twinMesh, 0);
      }
      this.batches.push(b);
    }
  }

  private makeInst(slots: number): { inst: Float32Array; tex: RawTexture } {
    const rows = Math.max(1, Math.ceil(slots / this.spr));
    const inst = new Float32Array(this.spr * this.tps * 4 * rows);
    const tex = RawTexture.CreateRGBATexture(inst, this.spr * this.tps, rows, this.scene, false, false, Texture.NEAREST_SAMPLINGMODE, 1);
    return { inst, tex };
  }

  private makeIdx(entries: number): { idx: Float32Array; tex: RawTexture } {
    const rows = Math.max(1, Math.ceil(Math.max(1, entries) / (IDX_TEXELS_PER_ROW * 4)));
    const idx = new Float32Array(rows * IDX_TEXELS_PER_ROW * 4);
    const tex = RawTexture.CreateRGBATexture(idx, IDX_TEXELS_PER_ROW, rows, this.scene, false, false, Texture.NEAREST_SAMPLINGMODE, 1);
    return { idx, tex };
  }

  private makeTargets(): PackTargets {
    const tps4 = this.tps * 4;
    const inst = this.inst;
    return {
      slots: inst.length / tps4,
      idxCap: this.idx.length,
      idx: this.idx,
      writeSlot: (slot: number, i: number): void => {
        this.source?.write(this.writing as T, i, inst, slot * tps4);
      },
    };
  }

  /** Instance slots and index entries the textures hold now. */
  get capacity(): { slots: number; indexEntries: number } {
    return { slots: this.targets.slots, indexEntries: this.targets.idxCap };
  }

  /** Grows the textures to hold at least `slots` instances and `indexEntries` index entries (never shrinks). */
  ensureCapacity(slots: number, indexEntries = 0): void {
    let changed = false;
    if (slots > this.targets.slots) {
      this.instTex.dispose();
      ({ inst: this.inst, tex: this.instTex } = this.makeInst(slots));
      changed = true;
    }
    if (indexEntries > this.targets.idxCap) {
      this.idxTex.dispose();
      ({ idx: this.idx, tex: this.idxTex } = this.makeIdx(indexEntries));
      changed = true;
    }
    if (!changed) {
      return;
    }
    this.grows++;
    this.targets = this.makeTargets();
    for (const top of this.batches) {
      for (const b of [top, top.twin]) {
        if (b) {
          multiDrawTextures.set(b.mesh, { inst: this.instTex, base: b.baseTex, idx: this.idxTex });
        }
      }
    }
  }

  /** The class meshes (twins excluded). */
  get meshes(): readonly Mesh[] {
    return this.batches.map((b) => b.mesh);
  }

  /**
   * Floating origin (D6, large-world rendering): every class mesh and twin sits at (x, y, z), and the host writes instance
   * placements relative to it (subtracted in doubles, so float32 instance data keeps its precision far from the world
   * origin). Babylon offsets each mesh's world matrix by the scene's floating origin; the instance data is never offset.
   */
  setOrigin(x: number, y: number, z: number): void {
    for (const top of this.batches) {
      for (const b of [top, top.twin]) {
        if (b) {
          b.mesh.position.set(x, y, z);
          const bi = b.mesh.getBoundingInfo();
          bi.reConstruct(bi.minimum, bi.maximum, b.mesh.computeWorldMatrix(true));
        }
      }
    }
  }

  /** This frame's instance bounds relative to the origin (frustum culling of the class meshes and the shadow fit). */
  setBounds(min: Vector3, max: Vector3): void {
    for (const top of this.batches) {
      for (const b of [top, top.twin]) {
        if (b) {
          b.mesh.getBoundingInfo().reConstruct(min, max, b.mesh.computeWorldMatrix(false));
        }
      }
    }
  }

  private bindTexturesHook: ((effect: Effect, mesh: Mesh) => void) | null = null;

  private patchDraw(b: Batch<T>): void {
    const bindTextures = this.bindTexturesHook;
    const gl = this.gl;
    const ext = this.ext;
    const engine = b.mesh.getScene().getEngine() as unknown as { applyStates(): void; _reportDrawCall(n?: number): void; _currentEffect: Effect | null };
    // Babylon has bound effect, uniforms and geometry when `_draw` runs (mesh.pure.js, 9.26.2): only the call changes.
    (b.mesh as unknown as { _draw: (sm: SubMesh, fill: number, n: number) => Mesh })._draw = () => {
      if (b.draws > 0) {
        // Babylon DEFERS render states (cull face and front face, depth, colour mask, zOffset) until its draw call applies
        // them (engine.drawElementsType → applyStates). Skipping it drew with the PREVIOUS mesh's states: kit meshes
        // (counter-clockwise) after the ground (clockwise) drew inside out (RENDR lab; AVATR's meshes happened to match).
        engine.applyStates();
        engine._reportDrawCall();
        // This mesh's textures on whatever effect is bound (lit pass or shadow depth wrapper). Babylon skips a material's bind
        // when the material and effect equal the previous mesh's (scene material cache): a class mesh and its twin with the
        // same defines (`charrecv=0`: neither receives) then drew the twin with the class mesh's base table, i.e. other
        // instances' slots (garbage characters in the street series, found by grow-check at the gate's flags).
        bindMultiDraw(engine._currentEffect, b.mesh);
        if (bindTextures && engine._currentEffect) {
          bindTextures(engine._currentEffect, b.mesh);
        }
        if (this.inShadowPass && b.casters === 0) {
          return b.mesh; // nothing casts: no shadow draw (the pass still binds; pass `shadows: null` for none at all)
        }
        // shadow pass: each sub-draw's instances are caster-first, so a smaller count draws exactly the casters
        const n = this.inShadowPass ? b.shadowInstances : b.instances;
        ext.multiDrawElementsInstancedWEBGL(gl.TRIANGLES, b.counts, 0, gl.UNSIGNED_INT, b.offsets, 0, n, 0, b.draws);
        let tris = 0;
        let verts = 0;
        let inst = 0;
        for (let i = 0; i < b.draws; i++) {
          const k = n[i] ?? 0;
          inst += k;
          tris += ((b.counts[i] ?? 0) / 3) * k;
          verts += (b.vertsAt.get(b.offsets[i] ?? 0) ?? 0) * k;
        }
        if (this.inShadowPass) {
          this.lastShadowInstances += inst;
          this.lastShadowTriangles += tris;
          this.lastShadowVertices += verts;
        } else {
          this.lastInstances += inst;
          this.lastTriangles += tris;
          this.lastVertices += verts;
        }
        this.lastCalls++;
        this.lastSubDraws += b.draws;
      }
      return b.mesh;
    };
  }

  /** Packs this frame's instances (records first, then each class mesh and twin) and uploads the textures once. */
  update(src: DrawSource<T>): void {
    this.source = src;
    if (this.autoGrow) {
      // count the frame first: direct entries take a slot per range of their template, indexed ones an index entry
      let need = src.records?.count ?? 0;
      let needIdx = 0;
      const list = this.templateList;
      for (let ti = 0; ti < list.length; ti++) {
        const f = src.frame(list[ti] as T);
        if (f && f.count > 0) {
          const ranges = this.rangeCounts[ti] as number;
          if (f.indexed) {
            needIdx += f.count * ranges;
          } else {
            need += f.count * ranges;
          }
        }
      }
      if (need > this.targets.slots || needIdx > this.targets.idxCap) {
        this.ensureCapacity(need > this.targets.slots ? Math.ceil(need * 1.5) : 0, needIdx > this.targets.idxCap ? Math.ceil(needIdx * 1.5) : 0);
      }
    }
    const c = this.cursor;
    c.slot = 0;
    c.idx = 0;
    c.dropped = 0;
    const rec = src.records ?? null;
    const r = rec ? Math.min(rec.count, this.targets.slots) : 0;
    c.dropped += (rec?.count ?? 0) - r;
    const tps4 = this.tps * 4;
    for (let i = 0; i < r; i++) {
      rec?.write(i, this.inst, i * tps4);
    }
    c.slot = r;
    let any = r > 0;
    let anyIdx = false;
    for (let bi = 0; bi < this.batches.length; bi++) {
      const top = this.batches[bi] as Batch<T>;
      for (let tw = 0; tw < 2; tw++) {
        const b = tw === 0 ? top : top.twin;
        if (!b) {
          continue;
        }
        const i0 = c.idx;
        const drew = packBatch(b, this.frameFn, this.bindFn, c, this.targets);
        let casters = 0;
        for (let i = 0; i < b.draws; i++) {
          casters += b.shadowInstances[i] ?? 0;
        }
        b.casters = casters;
        (b.mesh as AbstractMesh).isVisible = drew;
        if (drew) {
          b.baseTex.update(b.base);
          any = true;
        }
        anyIdx ||= c.idx > i0;
      }
    }
    this.lastDropped = c.dropped;
    if (any) {
      this.instTex.update(this.inst);
    }
    if (anyIdx) {
      this.idxTex.update(this.idx);
    }
    this.source = null;
    this.writing = null;
  }

  /**
   * Leaves the scene at once; GPU objects are freed once none of the class meshes' effects is still compiling. Babylon's
   * parallel-compile poll (`Effect._checkIsReady`) tests readiness BEFORE `_isDisposed`, so releasing a compiling effect makes
   * it query a deleted program: one `GL_INVALID_VALUE: glGetProgramiv` per effect (CLINT, models arriving mid-session; AVATR
   * `layer.html?late=8`, cold shader cache: 84 warnings, 0 with this).
   */
  dispose(): void {
    if (this.disposing) {
      return;
    }
    this.disposing = true;
    const meshes: Mesh[] = [];
    for (const top of this.batches) {
      for (const b of [top, top.twin]) {
        if (b) {
          b.mesh.setEnabled(false);
          meshes.push(b.mesh);
        }
      }
    }
    this.frameObserver?.remove();
    this.frameObserver = null;
    // out of every shadow map now: a caster's box counts in the light's auto-extend even while disabled (README pitfall)
    for (const light of this.scene.lights) {
      const list = light.getShadowGenerator()?.getShadowMap()?.renderList;
      if (list) {
        for (const m of meshes) {
          const k = list.indexOf(m);
          if (k >= 0) {
            list.splice(k, 1);
          }
        }
      }
    }
    // Any effect still compiling, engine-wide: ours hide in the class meshes' submeshes, the owned group materials and the
    // shadow depth wrappers' private maps; the engine registry sees them all (it also sees other modules' effects, which only
    // delays the free by their compile time).
    const engine = this.scene.getEngine() as unknown as { _compiledEffects?: Readonly<Record<string, { isReady(): boolean }>> };
    const compiling = (): boolean => {
      const all = engine._compiledEffects ?? {};
      for (const k in all) {
        if (!all[k]?.isReady()) {
          return true;
        }
      }
      return false;
    };
    const t0 = performance.now();
    const attempt = (): void => {
      // 30 s cap: an effect that never compiles (shader error) must not hold the textures forever
      if (compiling() && performance.now() - t0 < 30000) {
        setTimeout(attempt, 16);
        return;
      }
      this.disposeNow();
    };
    attempt();
  }

  private disposing = false;

  private disposeNow(): void {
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
    for (const ob of this.shadowObservers) {
      ob.remove();
    }
    this.shadowObservers = [];
    this.frameObserver?.remove();
    this.frameObserver = null;
    for (const m of this.ownMaterials) {
      m.dispose();
    }
    this.ownMaterials.length = 0;
  }
}
