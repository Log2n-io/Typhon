// Scatter rendering (M4, D21): instances over the whole visible set, never per chunk.
//  - KayKit props: drawn by RENDR's multi-draw core (item 1, kit-draw.ts): one draw per texture atlas whatever the models,
//    LOD levels and variants; each (BASE model, LOD level) mesh is a template, loaded lazily through the ASSET reader
//    (@mmorpg/asset: loadAssetContainer + lodLevels). Colour variants collapse onto their base (ASSET revision 24:
//    `variant_of` + `variant_uv_offset`, verified identical geometry): each instance carries its UV offset, applied after
//    the base texture transform by a material plugin (uv = transform(uv) + offset, ASSET's consumer rule).
//  - The far level of curated trees is the impostor, per VARIANT asset (each variant has its own impostor atlas), after
//    the last mesh level: every impostor in one draw per atlas block (item 2, impostor-pool.ts).
//  - Each instance picks its level by distance with the reader's rule: level k from errorM × pixels-per-metre / t, t =
//    `thresholdPx` (D23: per hardware class; 6 px on desktop after the 1/3/6/10 px comparison).
//  - Placeholders: one mesh per scatter class for assets not loaded yet (or without a catalogue), sized from the asset's
//    footprint and height in world.json.
//  - Per-class draw distance (grass ≪ bush < rock < tree) and the density multiplier: an instance is drawn when its keep
//    rank < multiplier × 256 (README §3.2: density sweep without regeneration).
//  - Floating origin (D6): every mesh sits at a group origin (double, near the camera); instance matrices are float32
//    relative to it, and the group is rebased when the camera moves more than REBASE_M away.
//  - Buffers are rebuilt only when the loaded set changes, the camera moved REBUILD_M, a setting changed or an asset
//    finished loading.

import { Color3, type Material, MaterialPluginBase, type Mesh, MeshBuilder, type Plane, type Scene, StandardMaterial, Vector3 } from '@babylonjs/core';
import { type AssetCatalogue } from '@mmorpg/asset';
import { loadAssetContainer, lodLevels, pixelsPerMetreAtOneMetre } from '@mmorpg/asset/babylon';
import { ImpostorPools, type PooledImpostor } from './impostor-pool';
import { KitDraw, type KitTemplate } from './kit-draw';
import type { LanternLights } from './lantern-lights';
import type { WorldManifest } from '../bundle/manifest';
import { CLASSES, CLASS_NAMES, PROP_STRIDE } from './prop-layer-stride';

export interface PropSourceChunk {
  originX: number;
  originZ: number;
  props: Float32Array;
  /** Instances of class k are [classStart[k], classStart[k + 1]) (packProps): a rebuild skips classes out of reach. */
  classStart: Uint32Array;
}

export interface PropChunkSet {
  /** Bumped whenever a chunk with props is added or removed. */
  readonly propsVersion: number;
  forEachProps(cb: (c: PropSourceChunk) => void): void;
}

const COLORS = ['#3f7a3a', '#8a8580', '#7a5a3a', '#5d8c3e', '#4f8a5a', '#d9c34a', '#b8673a', '#7fae4f', '#2f5f2c', '#6fa84a', '#9a958f', '#b08a64',
  '#8c6a4a']; // placeholder colour per class
const REBUILD_M = 24;
/** A rebuild caused only by the loaded set changing (streaming arrivals, finished loads) waits at least this long. */
const DEBOUNCE_MS = 250;
/** Camera rotation that re-culls (the cull keeps a margin, so small turns need nothing). */
const TURN_COS = Math.cos((10 * Math.PI) / 180);
/** Cull margin around a chunk's box, metres: covers the one-frame-old frustum and props overhanging the chunk. */
const CULL_MARGIN_M = 48;
const REBASE_M = 1024;
const MAX_LOADS = 6;
/** A model or impostor load that has not settled after this is failed (warned, slot freed, retried after RETRY_MS). */
const LOAD_TIMEOUT_MS = 30_000;
const RETRY_MS = 30_000;

/** Per-instance colour-variant offset added to the albedo UV after the material's texture transform. */
class VariantUvPlugin extends MaterialPluginBase {
  constructor(material: Material) {
    super(material, 'TerraVariantUv', 210, { TERRA_VARIANT_UV: false });
    this._enable(true);
  }

  override getClassName(): string {
    return 'TerraVariantUvPlugin';
  }

  override prepareDefines(defines: { [k: string]: unknown }): void {
    defines['TERRA_VARIANT_UV'] = true;
  }

  override getAttributes(attributes: string[]): void {
    attributes.push('kitUvOffset');
  }

  override getCustomCode(shaderType: string): { [point: string]: string } | null {
    if (shaderType !== 'vertex') return null;
    // No // comments in injected GLSL (Babylon splits lines on ';').
    return {
      CUSTOM_VERTEX_DEFINITIONS: 'attribute vec2 kitUvOffset;\n',
      CUSTOM_VERTEX_MAIN_END: `
#ifdef ALBEDO
#if ALBEDODIRECTUV == 0
vAlbedoUV += kitUvOffset;
#elif ALBEDODIRECTUV == 1
vMainUV1 += kitUvOffset;
#endif
#endif
`,
    };
  }
}

const PLUGGED = new WeakSet<Material>();

/** Attaches the variant-UV plugin once per material (twice would add the offset twice). */
function plugVariantUv(m: Material | null): void {
  if (m && !PLUGGED.has(m)) {
    new VariantUvPlugin(m);
    PLUGGED.add(m);
  }
}

/** A growable thin-instance matrix buffer bound to one mesh (placeholders). */
interface Batch {
  mesh: Mesh;
  buf: Float32Array;
  count: number;
}

interface KitLevel {
  errorM: number; // the level's worst-case error, metres (ASSET render.lods)
  templates: KitTemplate[]; // one per mesh of the level (KayKit props: one), drawn by KitDraw
}

interface KitBase {
  state: 'loading' | 'ready' | 'failed';
  levels: KitLevel[];
  errors: number[]; // levels[k].errorM, for selectLevels without a per-instance map
  failedAt: number;
  live: boolean; // every template merged into KitDraw (until then: the placeholder)
  light: { pos: readonly number[]; radius_m: number; color: readonly number[] } | null; // catalogue 75 lanterns (4c)
}

interface KitImpostor {
  state: 'loading' | 'ready' | 'none';
  failedAt: number; // a load error (descriptor or layer upload): retried after RETRY_MS, as the bases (0 = no failure)
  pooled: PooledImpostor | null; // ready when pooled.state is
}

export class PropLayer {
  /** Metres, per class (tree, rock, log, bush, water plant, flower, mushroom, grass, ancient tree, sapling, pebbles, building, dressing). */
  readonly drawDistanceM = [1500, 600, 250, 250, 220, 180, 60, 100, 2000, 350, 120, 3000, 350];
  density = 1;
  /**
   * Per-instance thinning (DYNTR, ask B2: grass and bushes thin on worn ground): a density multiplier at world (wx, wz) for
   * class index k (CLASS_NAMES), asked only for the classes passed to setThinning. An instance is hidden when its keep rank
   * ≥ density × 256 × multiplier. Null (default): no call at all.
   */
  private thinning: ((cls: number, wx: number, wz: number) => number) | null = null;
  private readonly thinClass = new Array<boolean>(CLASSES).fill(false);
  /** LOD switch threshold in pixels of screen-space error (6 px: the 1/3/6/10 px comparison, AVATR's desktop value). */
  thresholdPx = 6;
  readonly drawn = new Array<number>(CLASSES).fill(0);
  private readonly counts = new Array<number>(CLASSES).fill(0);
  private readonly d2 = new Array<number>(CLASSES).fill(0);
  /** Draws issued by kit meshes, impostors and placeholders (one per batch with instances). */
  kitDraws = 0;
  /** Impostor loads that failed (descriptor or layer upload), each retried after RETRY_MS. */
  impostorFailed = 0;
  impostorDraws = 0;
  placeholderDraws = 0;
  /** Rebuild diagnostics: count and the last / max cost in ms (main thread). */
  rebuilds = 0;
  lastRebuildMs = 0;
  maxRebuildMs = 0;
  private readonly scene: Scene;
  private readonly placeholders: Batch[] = [];
  /** Kit meshes (RENDR multi-draw, one draw per atlas). */
  readonly kit: KitDraw;
  /** Lantern lights (4c): the nearest few lanterns get a real point light; set by main. */
  lanterns: LanternLights | null = null;
  private readonly bases = new Map<string, KitBase>();
  /**
   * Keyed by asset id (a colour variant: its own albedo layer in the impostor pool; the family base gives the shape)
   * layer), or by the variant id for assets without one. World-independent: kept across worlds.
   */
  private readonly imps = new Map<string, KitImpostor>();
  /** Every impostor, one draw per atlas block (item 2); created at the first impostor (needs the catalogue). */
  private pools: ImpostorPools | null = null;
  private poolsFailed = false;
  private catalogue: AssetCatalogue | null = null;
  private assetIds: string[] = [];
  /** Base ids already reported missing from the catalogue (warn once each), and the bundle's prop source for the message. */
  private readonly missing = new Set<string>();
  private propSource = '';
  private baseOf: string[] = []; // per asset index: the base model id its mesh levels come from
  private uvOff: Float32Array = new Float32Array(0); // per asset index: du, dv
  private impKey: string[] = []; // per asset index: impostor array base, or the asset id
  private impLayer: Float32Array = new Float32Array(0); // per asset index: layer in that array (0 without one)
  private sizes: Float32Array = new Float32Array(0); // per asset: footprint, height
  private loads = 0;
  /** Model / impostor loads in flight (at most MAX_LOADS). */
  get loadsInFlight(): number {
    return this.loads;
  }

  /** Instances drawn as placeholders at the last rebuild (their model not loaded yet, or unknown to the catalogue). */
  get placeholdersDrawn(): number {
    let n = 0;
    for (const b of this.placeholders) n += b.count;
    return n;
  }
  private dirty = true;
  private lastVersion = -1;
  private lastX = Infinity;
  private lastZ = Infinity;
  private lastY = Infinity;
  private lastRebuildAt = -1e9;
  private lastFx = 0;
  private lastFy = 0;
  private lastFz = 1;
  // Per rebuild: an asset index's kit entry resolved once (string-keyed map lookups per instance were most of the cost).
  private resolvedStamp = new Int32Array(0);
  private resolvedBase: (KitBase | null)[] = [];
  // Per rebuild: an asset index's impostor resolved once too (GC, CLINT perf window #15: impostorFor ran per far instance
  // and was ~24 % of the client's per-frame allocation). The rebuild only asks beyond the base's last switch distance.
  private resolvedImpStamp = new Int32Array(0);
  private resolvedImp: (PooledImpostor | null)[] = [];
  private stamp = 0;
  private groupX = 0;
  private groupZ = 0;
  private chunkM = 256;

  constructor(scene: Scene) {
    this.scene = scene;
    this.kit = new KitDraw(scene, 'props');
    if (COLORS.length !== CLASSES || this.drawDistanceM.length !== CLASSES) throw new Error('per-class tables disagree with CLASS_NAMES');
    for (let k = 0; k < CLASSES; k++) {
      const m = this.unitMesh(scene, k);
      const mat = new StandardMaterial(`prop_${CLASS_NAMES[k]}`, scene);
      mat.diffuseColor = Color3.FromHexString(COLORS[k]!);
      mat.specularColor = Color3.Black();
      m.material = mat;
      this.placeholders.push(this.batch(m));
    }
  }

  private disposed = false;

  /**
   * Releases the kit meshes, impostor pools and placeholders. Loads still in flight finish into nothing (their containers are
   * disposed on arrival). The layer must not be updated afterwards.
   */
  dispose(): void {
    this.disposed = true;
    this.kit.dispose();
    this.pools?.dispose();
    this.pools = null;
    for (const b of this.placeholders) b.mesh.dispose(false, true);
    this.placeholders.length = 0;
    this.bases.clear();
    this.imps.clear();
    this.lanterns = null;
  }

  /** The published catalogue (asset serve); without one, everything stays a placeholder. */
  setCatalogue(c: AssetCatalogue): void {
    this.catalogue = c;
    this.resolveVariants();
    this.dirty = true;
  }

  setWorld(world: WorldManifest): void {
    // Kit meshes and impostors are keyed by asset id and do not depend on the world: they are kept (no reload, no orphaned
    // in-flight load, no leaked materials on a world switch; review 2026-11-06). Only the index → asset mapping changes.
    this.sizes = new Float32Array(world.assets.length * 2);
    this.assetIds = world.assets.map((a) => a.id);
    this.propSource = world.prop_source;
    for (const a of world.assets) {
      this.sizes[a.index * 2] = Math.max(0.1, a.footprint);
      this.sizes[a.index * 2 + 1] = Math.max(0.1, a.height);
    }
    this.chunkM = world.cells_per_chunk * world.spacing_m;
    this.resolveVariants();
    this.dirty = true;
  }

  /** Sets (or clears, with null) the per-instance thinning and the class indices it applies to; rebuilds on the next update. */
  setThinning(fn: ((cls: number, wx: number, wz: number) => number) | null, classes: readonly number[] = []): void {
    this.thinning = fn;
    this.thinClass.fill(false);
    if (fn) for (const k of classes) if (k >= 0 && k < CLASSES) this.thinClass[k] = true;
    this.dirty = true;
  }

  /** Forces a rebuild on the next update (debounced like a streaming arrival): the thinning's inputs changed. */
  invalidate(): void {
    this.dirty = true;
  }

  /** Base model and UV offset per asset index, from the catalogue's revision-24 variant fields. */
  private resolveVariants(): void {
    const n = this.assetIds.length;
    this.baseOf = new Array<string>(n);
    this.uvOff = new Float32Array(n * 2);
    this.impKey = new Array<string>(n);
    this.impLayer = new Float32Array(n);
    for (let a = 0; a < n; a++) {
      const id = this.assetIds[a]!;
      const e = this.catalogue?.has(id) ? this.catalogue.get(id) : null;
      this.baseOf[a] = e?.variant_of ?? id;
      this.impKey[a] = e?.impostor_array ?? id;
      this.impLayer[a] = e?.impostor_layer ?? 0;
      if (e?.variant_uv_offset) {
        this.uvOff[a * 2] = e.variant_uv_offset[0];
        this.uvOff[a * 2 + 1] = e.variant_uv_offset[1];
      }
    }
  }

  private readonly fwd = new Vector3();
  private readonly lastDraw = new Float64Array(CLASSES);
  private lastDensity = NaN;
  private lastThreshold = NaN;
  private lastPf = NaN;

  /** Whether a setting changed since the last rebuild: compared field by field (no string built per frame, review 2026-11-07). */
  private settingsChanged(pf: number): boolean {
    if (this.density !== this.lastDensity || this.thresholdPx !== this.lastThreshold || pf !== this.lastPf) return true;
    for (let k = 0; k < CLASSES; k++) if (this.drawDistanceM[k] !== this.lastDraw[k]) return true;
    return false;
  }

  private saveSettings(pf: number): void {
    this.lastDensity = this.density;
    this.lastThreshold = this.thresholdPx;
    this.lastPf = pf;
    for (let k = 0; k < CLASSES; k++) this.lastDraw[k] = this.drawDistanceM[k]!;
  }

  /** Once per frame, after the streamer. Rebuilds the instance buffers only when something relevant changed. */
  update(set: PropChunkSet, camX: number, camY: number, camZ: number): void {
    // Rebuild triggers: the loaded set, a 3D move of REBUILD_M (a pure climb changes LODs too), a setting, or the pixels
    // factor (resize / FOV) that the LOD switch distances depend on.
    const pf = this.pixelsFactor();
    const dx0 = camX - this.lastX, dy0 = camY - this.lastY, dz0 = camZ - this.lastZ;
    const moved = dx0 * dx0 + dy0 * dy0 + dz0 * dz0 > REBUILD_M * REBUILD_M;
    const settingsChanged = this.settingsChanged(pf);
    const cam = this.scene.activeCamera;
    if (cam) cam.getDirectionToRef(FORWARD, this.fwd);
    const f = cam ? this.fwd : null;
    const turned = f ? f.x * this.lastFx + f.y * this.lastFy + f.z * this.lastFz < TURN_COS : false;
    const setChanged = this.dirty || set.propsVersion !== this.lastVersion;
    if (!setChanged && !moved && !turned && !settingsChanged) return;
    // Streaming arrivals and finished loads alone rebuild at most every DEBOUNCE_MS: during a stream, one rebuild per arrival
    // was 13–18 ms every frame (window #6 attribution, 2026-11-06). A move, a turn or a setting rebuilds at once.
    const now = performance.now();
    if (!moved && !turned && !settingsChanged && now - this.lastRebuildAt < DEBOUNCE_MS) return;
    this.lastRebuildAt = now;
    if (f) {
      this.lastFx = f.x;
      this.lastFy = f.y;
      this.lastFz = f.z;
    }
    this.dirty = false;
    this.lastVersion = set.propsVersion;
    this.lastX = camX;
    this.lastY = camY;
    this.lastZ = camZ;
    this.saveSettings(pf);
    const t0 = performance.now();
    this.rebuild(set, camX, camY, camZ, pf);
    const ms = performance.now() - t0;
    this.rebuilds++;
    this.lastRebuildMs = ms;
    this.maxRebuildMs = Math.max(this.maxRebuildMs, ms);
  }

  private rebuild(set: PropChunkSet, camX: number, camY: number, camZ: number, pf: number): void {
    if (Math.hypot(camX - this.groupX, camZ - this.groupZ) > REBASE_M) {
      this.groupX = Math.round(camX);
      this.groupZ = Math.round(camZ);
    }

    for (const b of this.placeholders) b.count = 0;
    this.kit.begin();
    this.lanterns?.begin();
    const counts = this.counts;
    counts.fill(0);
    let maxD = 0;
    for (let k = 0; k < CLASSES; k++) {
      this.d2[k] = this.drawDistanceM[k]! * this.drawDistanceM[k]!;
      maxD = Math.max(maxD, this.drawDistanceM[k]!);
    }
    const d2 = this.d2;
    const rankLimit = this.density * 256;
    const sizes = this.sizes, uvOff = this.uvOff;
    // Level k replaces k−1 from distance errorM × pixels-per-metre / t (reader lodSwitchDistances), re-derived each rebuild.
    const perErr = pf / this.thresholdPx;
    this.pools?.begin(perErr); // no impostor instances yet; the fade band [errorM × perErr, ×1.15] at this threshold
    if (this.resolvedStamp.length !== this.assetIds.length) {
      this.resolvedStamp = new Int32Array(this.assetIds.length);
      this.resolvedBase = new Array<KitBase | null>(this.assetIds.length).fill(null);
      this.resolvedImpStamp = new Int32Array(this.assetIds.length);
      this.resolvedImp = new Array<PooledImpostor | null>(this.assetIds.length).fill(null);
    }
    const stamp = ++this.stamp;
    const planes = this.scene.frustumPlanes;
    const cs = this.chunkM;
    set.forEachProps((c) => {
      const dx = Math.max(c.originX - camX, 0, camX - (c.originX + cs)), dz = Math.max(c.originZ - camZ, 0, camZ - (c.originZ + cs));
      if (dx * dx + dz * dz > maxD * maxD) return;
      // Chunk-level frustum cull with a margin (planes are absolute and one frame old, measured with the floating origin on).
      if (planes && planes.length === 6 && !boxVisible(planes, c.originX - CULL_MARGIN_M, -200, c.originZ - CULL_MARGIN_M,
        cs + 2 * CULL_MARGIN_M, 4000, cs + 2 * CULL_MARGIN_M)) return;
      const p = c.props, starts = c.classStart, chunkD2 = dx * dx + dz * dz;
      for (let k = 0; k < CLASSES; k++) {
        if (chunkD2 > d2[k]!) continue; // the whole class is out of reach of this chunk
        const thin = this.thinClass[k] ? this.thinning : null;
        for (let o = starts[k]! * PROP_STRIDE, end = starts[k + 1]! * PROP_STRIDE; o < end; o += PROP_STRIDE) {
        if (p[o + 6]! >= rankLimit) continue;
        const wx = c.originX + p[o]!, wz = c.originZ + p[o + 2]!, wy = p[o + 1]!;
        const ex = wx - camX, ez = wz - camZ, e2 = ex * ex + ez * ez;
        if (e2 > d2[k]!) continue;
        if (thin !== null && p[o + 6]! >= rankLimit * thin(k, wx, wz)) continue;
        counts[k]!++;
        const a = p[o + 7]!, s = p[o + 4]!;
        const co = p[o + 8]!, sn = p[o + 9]!;
        let base: KitBase | null;
        if (this.resolvedStamp[a] === stamp) {
          base = this.resolvedBase[a]!;
        } else {
          base = this.baseFor(a);
          this.resolvedBase[a] = base;
          this.resolvedStamp[a] = stamp;
        }
        if (base && !base.live && base.state === 'ready') base.live = base.levels.every((l) => l.templates.every((t) => t.live));
        if (!base || base.state !== 'ready' || base.levels.length === 0 || !base.live) {
          this.put(this.placeholders[k]!, wx, wy, wz, co, sn, sizes[a * 2]! * s, sizes[a * 2 + 1]! * s);
          continue;
        }
        const ey = camY - wy;
        const d = Math.sqrt(e2 + ey * ey);
        // selectLevels inlined (no object per instance): both levels inside the impostor's fade band [sw, 1.15 sw]
        // (ASSET 05-impostors; the impostor alone there is stippled and see-through, review 2026-11-06).
        const errs = base.errors;
        const lastSw = errs[errs.length - 1]! * perErr;
        let imp: PooledImpostor | null = null;
        if (d >= lastSw) {
          if (this.resolvedImpStamp[a] === stamp) {
            imp = this.resolvedImp[a]!;
          } else {
            imp = this.impostorFor(a, base, d, perErr);
            this.resolvedImp[a] = imp;
            this.resolvedImpStamp[a] = stamp;
          }
        }
        const sw = imp ? imp.errorM * perErr : Infinity;
        if (d >= sw) this.pools!.put(imp!, wx - this.groupX, wy, wz - this.groupZ, co, sn, s);
        if (d < sw * 1.15) {
          let lv = 0;
          for (let i = 1; i < errs.length; i++) if (errs[i]! * perErr <= d) lv = i;
          for (const t of base.levels[lv]!.templates) {
            this.kit.put(t, wx - this.groupX, wy, wz - this.groupZ, co, sn, s, uvOff[a * 2]!, uvOff[a * 2 + 1]!, p[o + 10]!, p[o + 11]!, p[o + 12]!);
          }
          const lt = base.light;
          if (lt && this.lanterns) {
            // The light's offset in the model frame, scaled and turned like the instance (row-vector S · R_y, as put()).
            const lx = lt.pos[0] * s, ly = lt.pos[1] * s, lz = lt.pos[2] * s;
            this.lanterns.add(wx + lx * co - lz * sn, wy + ly, wz + lx * sn + lz * co, lt.radius_m, lt.color[0], lt.color[1], lt.color[2]);
          }
        }
        }
      }
    });
    let kitDraws = 0, impDraws = 0, phDraws = 0;
    for (const b of this.placeholders) phDraws += this.flush(b);
    kitDraws += this.kit.flush(this.groupX, this.groupZ);
    this.lanterns?.place(camX, camY, camZ);
    if (this.kit.merged) this.dirty = true; // templates just merged: rebuild once more (debounced) to draw them, not placeholders
    if (this.pools) impDraws = this.pools.flush(this.groupX, this.groupZ);
    this.kitDraws = kitDraws;
    this.impostorDraws = impDraws;
    this.placeholderDraws = phDraws;
    for (let k = 0; k < CLASSES; k++) this.drawn[k] = counts[k]!;
  }

  /** The base model's entry, starting its load the first time it is seen (bounded concurrency). */
  private baseFor(a: number): KitBase | null {
    const id = this.baseOf[a];
    if (!id) return null;
    const hit = this.bases.get(id);
    if (hit && !(hit.state === 'failed' && performance.now() - hit.failedAt > RETRY_MS)) return hit;
    const cat = this.catalogue;
    if (cat && !cat.has(id)) {
      // Said once per id: a bundle baked against assets this catalogue lacks stays placeholders (CLINT M1, 2026-11-07: silent).
      if (!this.missing.has(id)) {
        this.missing.add(id);
        console.warn(`[TERRA] prop ${id}: not in catalogue ${cat.version} (bundle props ${this.propSource}); drawn as a placeholder`);
      }
      return null;
    }
    if (!cat || this.loads >= MAX_LOADS) return null;
    const entry: KitBase = { state: 'loading', levels: [], errors: [], failedAt: 0, live: false, light: null };
    this.bases.set(id, entry);
    this.track(this.loadBase(cat, id, entry), () => (entry.state = 'ready'), (e) => {
      entry.state = 'failed';
      entry.failedAt = performance.now(); // retried after RETRY_MS (a transient fetch error must not leave a box for ever)
      console.warn(`[TERRA] prop ${id}: ${String(e)}`);
    });
    return entry;
  }

  /**
   * The variant's impostor, loaded once its base is ready and an instance is beyond the base's last mesh level switch
   * (no point fetching a far atlas for a prop only ever seen close).
   */
  private impostorFor(a: number, base: KitBase, d: number, perErr: number): PooledImpostor | null {
    const cat = this.catalogue, id = this.assetIds[a], key = this.impKey[a];
    if (!id || !key) return null;
    const hit = this.imps.get(id);
    if (hit && hit.pooled?.state === 'none' && hit.failedAt === 0) {
      hit.failedAt = performance.now(); // a layer upload failed in the pool
      this.impostorFailed++;
    }
    if (hit && !(hit.failedAt > 0 && performance.now() - hit.failedAt > RETRY_MS)) return hit.pooled?.state === 'ready' ? hit.pooled : null;
    if (hit) this.imps.delete(id); // retry a failed load
    const last = base.levels[base.levels.length - 1]!;
    if (!cat || d < last.errorM * perErr || this.loads >= MAX_LOADS || this.poolsFailed) return null;
    if (!this.pools) {
      try {
        this.pools = new ImpostorPools(this.scene, cat);
        this.pools.onReady = () => (this.dirty = true);
      } catch (e) {
        this.poolsFailed = true; // e.g. a catalogue without impostor_layout (revision 57): meshes only, said once
        console.error(`[TERRA] impostors off: ${String(e)}`);
        return null;
      }
    }
    const pools = this.pools;
    const entry: KitImpostor = { state: 'loading', pooled: null, failedAt: 0 };
    this.imps.set(id, entry);
    const family = key !== id || cat.impostorArrays.has(key);
    this.track((async () => {
      // The family base's descriptor gives the shape (variants share geometry); the variant's own albedo layer file.
      const desc = await cat.descriptor(family ? key : id);
      const imp = desc.impostor;
      if (this.disposed || !imp || !desc.render.lods.some((l) => l.kind === 'impostor')) {
        entry.state = 'none';
        return;
      }
      const arr = family ? cat.impostorArrays.get(key) : undefined;
      const albedo = arr ? arr.albedo[this.impLayer[a]!] : imp.albedo;
      const normal = arr ? arr.normal : imp.normal;
      if (!albedo || !normal) {
        entry.state = 'none';
        return;
      }
      entry.pooled = pools.load(desc, albedo, normal); // 'ready' (and a rebuild) once both layers are uploaded
    })(), () => {
      if (entry.state === 'loading') entry.state = 'ready';
    }, (e) => {
      entry.state = 'none';
      entry.failedAt = performance.now();
      this.impostorFailed++;
      console.warn(`[TERRA] impostor ${id}: ${String(e)}`);
    });
    return null;
  }

  /**
   * Runs one load in a concurrency slot. A load that never settles (a fetch the source never answers) would hold its slot for
   * ever, and once MAX_LOADS slots hang no further asset is ever requested — silently (CLINT M1, 2026-11-07: every building
   * stayed a placeholder). So a load fails after LOAD_TIMEOUT_MS: it warns with its id, frees the slot and is retried later.
   */
  private track(p: Promise<void>, ok: () => void, fail: (e: unknown) => void): void {
    this.loads++;
    let timer = 0;
    const timeout = new Promise<never>((_, reject) => {
      timer = setTimeout(() => reject(new Error(`no answer after ${LOAD_TIMEOUT_MS} ms`)), LOAD_TIMEOUT_MS) as unknown as number;
    });
    Promise.race([p, timeout]).then(ok, fail).finally(() => {
      clearTimeout(timer);
      this.loads--;
      this.dirty = true;
    });
  }

  private async loadBase(cat: AssetCatalogue, id: string, entry: KitBase): Promise<void> {
    const [container, descriptor] = await Promise.all([loadAssetContainer(this.scene, cat, id), cat.descriptor(id)]);
    if (this.disposed || entry.state !== 'loading') {
      container.dispose(); // finished after dispose() or after its timeout (a retry owns the id now): nothing of it is kept
      return;
    }
    const levels = lodLevels(container, descriptor, this.pixelsFactor(), this.thresholdPx);
    entry.light = descriptor.light ?? null;
    const src = levels.length > 0 ? levels
      : [{ node: 'lod0', meshes: container.meshes.filter((m) => m.getTotalVertices() > 0) as Mesh[], errorM: 0, switchM: 0 }];
    entry.levels = src.map((l, k) => ({
      errorM: l.errorM,
      templates: l.meshes.map((m) => {
        // A mesh of its own (never shared geometry: KitDraw bakes the texture transform into its UVs), with its
        // glTF node chain (including KHR_mesh_quantization's dequantisation scale) baked into the vertices, so the
        // instance matrix is the only transform left.
        m.computeWorldMatrix(true);
        const world = m.getWorldMatrix().clone();
        const own = m.clone(`kit_${id}_lod${k}`, null, true, false)!;
        own.makeGeometryUnique();
        own.parent = null;
        own.position.setAll(0);
        own.rotationQuaternion = null;
        own.rotation.setAll(0);
        own.scaling.setAll(1);
        own.bakeTransformIntoVertices(world);
        own.isVisible = true;
        return this.kit.add(own);
      }),
    }));
    entry.errors = entry.levels.map((l) => l.errorM);
    // Drop the container's own meshes and nodes only: container.dispose() would also dispose the materials and textures
    // the copies above still draw with (everything rendered white, 2026-11-06).
    for (const m of container.meshes) m.dispose(false, false);
    for (const n of container.transformNodes) n.dispose(false, false);
  }

  /** Pixels per metre at 1 m for the reader's switch distances, from the camera's FOV and the render height. */
  private pixelsFactor(): number {
    const cam = this.scene.activeCamera;
    const h = this.scene.getEngine().getRenderHeight();
    return pixelsPerMetreAtOneMetre(cam ? cam.fov : 0.8, h);
  }

  private batch(m: Mesh): Batch {
    m.isPickable = false;
    m.alwaysSelectAsActiveMesh = true; // range-limited on the CPU; one box over the whole set would cull nothing useful
    m.doNotSyncBoundingInfo = true;
    const buf = new Float32Array(16 * 64);
    m.thinInstanceSetBuffer('matrix', buf, 16, false);
    m.thinInstanceCount = 0;
    m.setEnabled(false);
    return { mesh: m, buf, count: 0 };
  }

  /** Appends one instance: row-major S · R_y · T (Babylon row vectors), translation relative to the group origin. */
  private put(b: Batch, wx: number, wy: number, wz: number, cy: number, sn: number, sxz: number, sy: number): void {
    let buf = b.buf;
    const at = b.count * 16;
    if (at + 16 > buf.length) {
      const grown = new Float32Array(buf.length * 2);
      grown.set(buf);
      buf = b.buf = grown;
      b.mesh.thinInstanceSetBuffer('matrix', buf, 16, false);
    }
    buf[at] = sxz * cy; buf[at + 1] = 0; buf[at + 2] = -sxz * sn; buf[at + 3] = 0;
    buf[at + 4] = 0; buf[at + 5] = sy; buf[at + 6] = 0; buf[at + 7] = 0;
    buf[at + 8] = sxz * sn; buf[at + 9] = 0; buf[at + 10] = sxz * cy; buf[at + 11] = 0;
    buf[at + 12] = wx - this.groupX; buf[at + 13] = wy; buf[at + 14] = wz - this.groupZ; buf[at + 15] = 1;
    b.count++;
  }

  /** Uploads a batch; returns 1 when it draws. */
  private flush(b: Batch): number {
    const m = b.mesh;
    m.position.set(this.groupX, 0, this.groupZ);
    // Count FIRST: thinInstanceBufferUpdated('matrix') uploads only `thinInstanceCount` matrices, so updating before the new
    // count drew the extra instances with stale GPU matrices (review 2026-11-06). The UV buffer is sent partially too.
    m.thinInstanceCount = b.count;
    if (b.count > 0) {
      m.thinInstanceBufferUpdated('matrix');
    }
    m.setEnabled(b.count > 0);
    return b.count > 0 ? 1 : 0;
  }

  /** Unit placeholder per class: base at y = 0, height 1, radius 1 (scaled by footprint and height). */
  private unitMesh(scene: Scene, k: number): Mesh {
    const name = `prop_${CLASS_NAMES[k]}`;
    let m: Mesh;
    const cls = CLASS_NAMES[k];
    if (cls === 'tree' || cls === 'tree_ancient' || cls === 'sapling') {
      m = MeshBuilder.CreateCylinder(name, { height: 1, diameterTop: 0, diameterBottom: 2, tessellation: 6 }, scene);
    } else if (cls === 'rock') {
      m = MeshBuilder.CreatePolyhedron(name, { type: 1, size: 1 }, scene);
      m.scaling.y = 0.5;
    } else if (cls === 'bush' || cls === 'mushroom') {
      m = MeshBuilder.CreateIcoSphere(name, { radius: 1, subdivisions: 1, flat: true }, scene);
    } else if (cls === 'log' || cls === 'building') {
      m = MeshBuilder.CreateBox(name, { width: 2, height: 1, depth: 0.6 }, scene);
    } else if (cls === 'waterplant') {
      m = MeshBuilder.CreateCylinder(name, { height: 0.1, diameter: 2, tessellation: 7 }, scene);
    } else {
      m = MeshBuilder.CreateCylinder(name, { height: 1, diameterTop: 0.2, diameterBottom: 2, tessellation: 3 }, scene);
    }
    // Base at y = 0, baked into the vertices: the thin-instance matrices (relative to the group origin) do the rest.
    m.position.y = cls === 'rock' ? 0.25 : cls === 'waterplant' ? 0.05 : 0.5;
    m.bakeCurrentTransformIntoVertices();
    return m;
  }
}

/**
 * Draws `m` as ONE thin instance (identity matrix) with a colour-variant UV offset, through the same plugin as the layer:
 * the dev variant check renders a variant this way next to its own GLB.
 */
export function applyVariantUv(m: Mesh, du: number, dv: number): void {
  plugVariantUv(m.material);
  const id = new Float32Array(16);
  id[0] = id[5] = id[10] = id[15] = 1;
  m.thinInstanceSetBuffer('matrix', id, 16, true);
  m.thinInstanceSetBuffer('kitUvOffset', new Float32Array([du, dv]), 2, true);
}

const FORWARD = new Vector3(0, 0, 1);

/** AABB (min corner + extents) against 6 planes (normal·p + d ≥ 0 inside). */
export function boxVisible(planes: Plane[], x: number, y: number, z: number, sx: number, sy: number, sz: number): boolean {
  for (let k = 0; k < 6; k++) {
    const pl = planes[k]!;
    const n = pl.normal;
    const px = n.x >= 0 ? x + sx : x, py = n.y >= 0 ? y + sy : y, pz = n.z >= 0 ? z + sz : z;
    if (n.x * px + n.y * py + n.z * pz + pl.d < 0) return false;
  }
  return true;
}
