/**
 * The character layer (slice 1, CLINT §8): a hero and a crowd of remote characters on RENDR, driven by replicated MOTOR
 * state (position, facing, velocity, mode). Street policy option C (Loïc 2026-11-07): CPU pose core on the near tier,
 * VAT from mid, additive hit slot, shadow LOD 40 m, tier-based reception. Every character is instanced (multi-draw),
 * the hero included: it is pinned to the near tier and updated every frame.
 *
 * - Positions are world doubles. Instances are written relative to a floating origin near the camera (D6), so float32
 *   instance data keeps its precision anywhere on the continent.
 * - No clock: the caller passes `dt` (R9). No allocation per `set` or per `update` in steady state: a model first seen
 *   costs one async template load and one multi-draw rebuild.
 * - One layer per page: the instanced materials share module state (bone rows, VAT texture, character arrays).
 */
import { Vector3, type Camera, type Observer, type Scene, type ShadowGenerator } from '@babylonjs/core';
import type { AssetCatalogue } from '@mmorpg/asset';
import { loadCharacterArrays } from '@mmorpg/asset/babylon';
import { instanceParts } from '@mmorpg/rendr';
import { BoneRows, InstanceBatches, buildTemplate, resetSharedMaterials, setCharacterArrays, vatState, type ModelTemplate } from '../babylon/instanced';
import { AssetLibrary } from '../babylon/library';
import { MultiDraw } from '../babylon/multidraw';
import { RoleClips } from '../babylon/roles';
import { VatAtlas, type VatRole } from '../babylon/vat';
import { JUMP_AIR, JUMP_NONE, JUMP_START, appearanceOf, headingAt, jumpEvent, locomotionAt, MODE_GROUND } from '../core/drive';
import { REACT_MASK, type Mixer } from '../core/mixer';
import { Pose } from '../core/pose';
import { worldMatrices } from '../core/skeleton';
import { DEFAULT_TIERS, selectTierAt, updatesThisFrame, type TierConfig } from '../core/tiers';
import { VatPlayer, type VatSample } from '../core/vat-player';

export interface CharacterLayerOptions {
  /**
   * The catalogue, already loaded by the host (D26: CLINT's AssetStore behind its `fetchBytes`). Every read the layer makes
   * goes through it (descriptors, GLBs, KTX2 arrays); the layer has no fetch of its own. Takes precedence over `assetBase`.
   */
  readonly catalogue?: AssetCatalogue;
  /** Or: ASSET serve base URL, e.g. `/asset-serve/` (the layer loads the catalogue itself; dev pages). */
  readonly assetBase?: string;
  /** With `assetBase`: a pinned catalogue version (the one the server announces); undefined = the current one. */
  readonly catalogueVersion?: number;
  readonly shadows?: ShadowGenerator | null;
  /** Animation tiers (default 15 / 40 / 80 m, k = 1 / 1 / 3 / 6). */
  readonly tiers?: TierConfig;
  /** First tier on VAT playback: 'mid' (default, option C), 'far', or 'off'. */
  readonly vatFrom?: 'mid' | 'far' | 'off';
  /** Shadow LOD: characters beyond this distance (m) cast no shadow; 0 = all cast. Default 40. */
  readonly shadowDist?: number;
  /** Tier-based reception: only the near tier receives shadows. Default true. */
  readonly recvTier?: boolean;
  /** Most characters alive at once, hero included (bone-row texture size). Default 2 048. */
  readonly capacity?: number;
}

export interface CharacterLayerStats {
  /** Characters alive (hero included), and those still waiting for their model. */
  total: number;
  loading: number;
  /** Drawn this frame. */
  drawn: number;
  /** Per tier this frame: near, mid, far, farthest. */
  readonly tiers: [number, number, number, number];
  /** On VAT playback this frame. */
  vat: number;
  /** CPU pose updates this frame. */
  updates: number;
  /** Multi-draw calls of the last rendered frame. */
  draws: number;
}

/** Floating-origin grid (m): the origin moves in whole cells, so the class meshes rarely change position. */
const ORIGIN_CELL = 64;
const VAT_ROLES = ['idle', 'walk', 'run', 'hit', 'death'] as const;
const NO_COLOURS = new Float32Array(12).fill(-1);
const WHITE = new Float32Array([1, 1, 1]);
const K_X = 0;
const K_Y = 1;
const K_Z = 2;
const K_FX = 3;
const K_VX = 5;
const K_ACC = 7;
const K_D = 8;
const K_SPEED = 9;

/** One character's state, pooled by slot (the slot is its bone row). */
class Slot {
  id = 0;
  live = false;
  hero = false;
  model = '';
  tpl: ModelTemplate | null = null;
  mixer: Mixer | null = null;
  pose: Pose | null = null;
  world: Float32Array | null = null;
  colours: Float32Array = NO_COLOURS;
  readonly ownColours = new Float32Array(12);
  /**
   * Doubles: x, y, z, fx, fz, vx, vz, tier accumulator, distance, speed (K_*). One Float64Array, because a double stored in an
   * object field or passed as an argument is boxed per frame and a typed-array element never is (heap profile).
   */
  readonly k = new Float64Array(10);
  mode = MODE_GROUND;
  prevMode = MODE_GROUND;
  flags = 0;
  readonly heading = new Float64Array([1, 0]);
  tier = 0;
  vat: VatPlayer | null = null;
  vatOn = false;
  /** The bone row holds this character's pose (false after spawn or a VAT spell: the next drawn frame updates). */
  rowValid = false;
  readonly vatArr = new Float32Array(12);

  constructor(readonly row: number) {}
}

/** The hero's handle: same driving as a crowd character, pinned to the near tier. */
export class Hero {
  constructor(
    private readonly layer: CharacterLayer,
    private readonly slot: Slot,
  ) {}

  /** Per render frame, interpolated values. `flags` = MOTOR StepFlags edges (Jumped / Landed / LeftGround), one frame only. */
  set(x: number, y: number, z: number, fx: number, fz: number, vx: number, vz: number, mode: number, flags: number): void {
    this.layer.drive(this.slot, x, y, z, fx, fz, vx, vz, mode, flags);
  }

  dispose(): void {
    this.layer.release(this.slot);
  }
}

let liveLayer = false;

export class CharacterLayer {
  private readonly slots: Slot[];
  private readonly free: number[] = [];
  private readonly byId = new Map<number, Slot>();
  private readonly templates = new Map<string, Promise<ModelTemplate>>();
  private readonly ready = new Map<string, ModelTemplate>();
  /** `ready` as an array, refreshed at each rebuild (per-frame loops iterate it without allocating). */
  private readyList: ModelTemplate[] = [];
  /** Per template, the characters drawing it (batch reserve). */
  private readonly perTemplate = new Map<ModelTemplate, number>();
  private readonly batches = new InstanceBatches();
  private multi: MultiDraw | null = null;
  private vatAtlas: VatAtlas | null = null;
  private dirty = false;
  private frame = 0;
  private originX = 0;
  private originY = 0;
  private originZ = 0;
  private originSet = false;
  private readonly bmin = new Vector3();
  private readonly bmax = new Vector3();
  /** This frame's caster box (min xyz, max xyz) and camera position, as doubles that never box. */
  private readonly box = new Float64Array(6);
  /** The box last given to the class meshes (padded, origin-relative), and whether it must be re-sent (rebuild, origin move). */
  private readonly shown = new Float64Array(6);
  private boundsDirty = true;
  private readonly cam = new Float64Array(4); // camera x, y, z, this frame's dt
  private readonly loco = new Float64Array(2);
  private readonly sample: VatSample = { rowA0: 0, rowA1: 0, tA: 0, rowB0: -1, rowB1: -1, tB: 0, wB: 0, rowH0: -1, rowH1: -1, tH: 0, wH: 0 };
  private readonly appearanceColours = new Float32Array(12);
  private readonly tiers: TierConfig;
  private readonly vatFrom: number;
  private readonly shadowDist: number;
  private readonly recvTier: boolean;
  private disposed = false;
  private readonly afterRender: Observer<Scene> | null;
  private readonly st: CharacterLayerStats = { total: 0, loading: 0, drawn: 0, tiers: [0, 0, 0, 0], vat: 0, updates: 0, draws: 0 };

  private constructor(
    private readonly scene: Scene,
    private readonly lib: AssetLibrary,
    private readonly roles: RoleClips,
    private readonly rows: BoneRows,
    private readonly shadows: ShadowGenerator | null,
    /** Medium-rig curated characters, sorted by id (appearance). */
    readonly appearanceModels: readonly string[],
    o: CharacterLayerOptions,
  ) {
    this.slots = Array.from({ length: rows.capacity }, (_, i) => new Slot(i));
    for (let i = rows.capacity - 1; i >= 0; i--) {
      this.free.push(i);
    }
    this.tiers = o.tiers ?? DEFAULT_TIERS;
    this.vatFrom = o.vatFrom === 'off' ? 99 : o.vatFrom === 'far' ? 2 : 1;
    this.shadowDist = o.shadowDist ?? 40;
    this.recvTier = o.recvTier ?? true;
    // RENDR counts draws during the render and resets them before the next one: read them after the render
    this.afterRender = scene.onAfterRenderObservable.add(() => {
      this.st.draws = this.multi?.lastCalls ?? 0;
    });
  }

  static async create(scene: Scene, o: CharacterLayerOptions): Promise<CharacterLayer> {
    if (liveLayer) {
      throw new Error('CharacterLayer: one layer per page (the instanced materials share module state)');
    }
    liveLayer = true;
    try {
      let lib: AssetLibrary;
      if (o.catalogue) {
        lib = await AssetLibrary.of(o.catalogue);
      } else if (o.assetBase !== undefined) {
        lib = await AssetLibrary.open(new URL(o.assetBase, location.href).href, o.catalogueVersion);
      } else {
        throw new Error('CharacterLayer: pass `catalogue` or `assetBase`');
      }
      setCharacterArrays(lib.catalogue, await loadCharacterArrays(scene, lib.catalogue));
      const roles = new RoleClips(lib);
      await roles.preload(scene);
      const rigs = await Promise.all(lib.characters.map(async (id) => ((await lib.descriptor(id)).rig?.name === 'medium' ? id : null)));
      const medium = rigs.filter((id): id is string => id !== null).sort();
      const rows = new BoneRows(scene, Math.max(1, o.capacity ?? 2048));
      return new CharacterLayer(scene, lib, roles, rows, o.shadows ?? null, medium, o);
    } catch (e) {
      liveLayer = false;
      throw e;
    }
  }

  /**
   * Deterministic appearance of a seed: a medium-rig model (catalogue order, sorted ids) and region colours. A catalogue
   * revision that adds or removes characters changes the mapping; both sides pin the same version.
   */
  appearance(seed: number): { model: string; colours: Float32Array } {
    const i = appearanceOf(seed, this.appearanceModels.length, this.appearanceColours);
    return { model: this.appearanceModels[i] ?? '', colours: this.appearanceColours.slice() };
  }

  /** This frame's numbers (the same object every call, for the HUD). */
  stats(): Readonly<CharacterLayerStats> {
    return this.st;
  }

  /** Loads the models' templates and rebuilds the multi-draw once (no hitch when they are spawned later). */
  async preload(models: readonly string[]): Promise<void> {
    await Promise.all(models.map((m) => this.template(m)));
    this.rebuild();
  }

  async createHero(model: string, colours: Float32Array | null): Promise<Hero> {
    const s = this.acquire(model, colours);
    s.hero = true;
    await this.template(model);
    return new Hero(this, s);
  }

  add(id: number, model: string, colours: Float32Array | null): void {
    if (this.byId.has(id)) {
      this.remove(id);
    }
    const s = this.acquire(model, colours);
    s.id = id;
    this.byId.set(id, s);
  }

  remove(id: number): void {
    const s = this.byId.get(id);
    if (s) {
      this.byId.delete(id);
      this.release(s);
    }
  }

  /** Per render frame, interpolated values (world doubles). */
  set(id: number, x: number, y: number, z: number, fx: number, fz: number, vx: number, vz: number, mode: number): void {
    const s = this.byId.get(id);
    if (s) {
      this.drive(s, x, y, z, fx, fz, vx, vz, mode, 0);
    }
  }

  /** @internal */
  drive(s: Slot, x: number, y: number, z: number, fx: number, fz: number, vx: number, vz: number, mode: number, flags: number): void {
    const k = s.k;
    k[0] = x;
    k[1] = y;
    k[2] = z;
    k[3] = fx;
    k[4] = fz;
    k[5] = vx;
    k[6] = vz;
    s.mode = mode;
    s.flags |= flags;
  }

  private acquire(model: string, colours: Float32Array | null): Slot {
    const row = this.free.pop();
    if (row === undefined) {
      throw new Error(`CharacterLayer: capacity ${String(this.rows.capacity)} reached`);
    }
    const s = this.slots[row] as Slot;
    s.live = true;
    s.hero = false;
    s.model = model;
    s.tpl = null;
    s.mixer = null;
    s.pose = null;
    s.world = null;
    if (colours) {
      s.ownColours.set(colours.subarray(0, 12));
      s.colours = s.ownColours;
    } else {
      s.colours = NO_COLOURS;
    }
    s.mode = s.prevMode = MODE_GROUND;
    s.flags = 0;
    s.tier = 0;
    s.k.fill(0);
    s.k[4] = 1; // facing +Z until the first set
    s.vat = null;
    s.vatOn = false;
    s.rowValid = false;
    s.heading[0] = 1;
    s.heading[1] = 0;
    void this.template(model).catch((e: unknown) => console.warn(`CharacterLayer: model ${model} failed`, e));
    this.st.total++;
    return s;
  }

  /** @internal */
  release(s: Slot): void {
    if (!s.live) {
      return;
    }
    if (s.tpl) {
      this.perTemplate.set(s.tpl, (this.perTemplate.get(s.tpl) ?? 1) - 1);
    }
    s.live = false;
    s.tpl = null;
    s.mixer = null;
    s.vat = null;
    this.free.push(s.row);
    this.st.total--;
  }

  private template(model: string): Promise<ModelTemplate> {
    let p = this.templates.get(model);
    if (!p) {
      p = buildTemplate(this.scene, this.lib, model, this.rows, this.shadows, 0).then((t) => {
        this.ready.set(model, t);
        this.dirty = true;
        return t;
      });
      this.templates.set(model, p);
    }
    return p;
  }

  /** Binds characters whose template arrived: mixer, pose buffers, batch room. */
  private bind(s: Slot, t: ModelTemplate): void {
    s.tpl = t;
    s.mixer = this.roles.mixer(t);
    s.pose = new Pose(t.joints.names.length);
    s.world = new Float32Array(t.joints.names.length * 16);
    const n = (this.perTemplate.get(t) ?? 0) + 1;
    this.perTemplate.set(t, n);
    const have = this.batches.frameData(t)?.rows.length ?? 0;
    if (n > have) {
      this.batches.reserve(t, Math.max(16, have * 2, n));
    }
  }

  /** New templates: one multi-draw over all of them, slots for a full layer, a VAT atlas sized for them. */
  private rebuild(): void {
    this.dirty = false;
    const all = [...this.ready.values()];
    this.readyList = all;
    if (all.length === 0) {
      return;
    }
    for (const t of all) {
      if (!this.batches.frameData(t)) {
        this.batches.reserve(t, 16);
      }
    }
    let parts = 1;
    for (const t of all) {
      parts = Math.max(parts, instanceParts(t));
    }
    this.multi?.dispose();
    this.multi = null;
    this.batches.suppressTemplates = false;
    try {
      this.multi = new MultiDraw(this.scene, all, this.rows.capacity * parts, this.rows, this.shadows, null, this.recvTier);
      this.batches.suppressTemplates = true;
      this.originSet = false;
    } catch (e) {
      console.warn('CharacterLayer: multi-draw unavailable, per-template draws kept:', e);
    }
    // Multi-draw draws the merged class meshes: the templates leave the scene and the shadow casters, not just hide. The
    // directional light's auto-extend reads every caster's box (visible, enabled or not), and a template's box sits at the
    // world origin: 15 km out the shadow frustum spanned 19 km and every shadow vanished (measured, layer-check).
    for (const t of all) {
      for (const m of t.meshes) {
        m.setEnabled(this.multi === null);
        if (this.multi) {
          this.shadows?.removeShadowCaster(m, false);
        } else {
          this.shadows?.addShadowCaster(m, false);
        }
      }
    }
    if (this.multi && this.vatFrom < 99) {
      this.vatAtlas?.dispose();
      this.vatAtlas = new VatAtlas(this.scene, all.length * VAT_ROLES.length * 40 + 2048);
      vatState.texture = this.vatAtlas.texture;
      for (const s of this.slots) {
        if (s.live && s.vatOn) {
          s.vatOn = false; // re-baked into the new atlas on the next frame
          s.mixer?.syncPhase(s.vat?.phase ?? 0);
        }
        s.vat = null;
      }
    }
  }

  /** Once per frame, after the sets: tiers, culling, poses / VAT, instance packing, uploads. */
  update(camera: Camera, dt: number): void {
    if (this.disposed) {
      return;
    }
    if (this.dirty) {
      this.rebuild();
    }
    const st = this.st;
    st.drawn = 0;
    st.vat = 0;
    st.updates = 0;
    st.loading = 0;
    st.tiers.fill(0);
    this.frame++;
    const cam = camera.globalPosition;
    const ox = Math.round(cam.x / ORIGIN_CELL) * ORIGIN_CELL;
    const oy = Math.round(cam.y / ORIGIN_CELL) * ORIGIN_CELL;
    const oz = Math.round(cam.z / ORIGIN_CELL) * ORIGIN_CELL;
    if (!this.originSet || ox !== this.originX || oy !== this.originY || oz !== this.originZ) {
      this.originX = ox;
      this.originY = oy;
      this.originZ = oz;
      this.originSet = true;
      this.boundsDirty = true; // origin-relative box
      this.multi?.setOrigin(ox, oy, oz);
      for (const t of this.readyList) {
        for (const m of t.meshes) {
          m.position.set(ox, oy, oz);
        }
      }
    }
    // Doubles live in Float64Arrays: storing one into a Babylon Vector3 field or passing it as an argument boxes it (heap
    // profile: 6 bounds stores + 3 camera arguments per character were most of the layer's per-frame garbage).
    const b = this.box;
    b[0] = b[1] = b[2] = Infinity;
    b[3] = b[4] = b[5] = -Infinity;
    const c = this.cam;
    c[0] = cam.x;
    c[1] = cam.y;
    c[2] = cam.z;
    c[3] = dt;
    this.batches.beginFrame(camera.getTransformationMatrix());
    for (let i = 0; i < this.slots.length; i++) {
      const s = this.slots[i] as Slot;
      if (!s.live) {
        continue;
      }
      if (!s.tpl) {
        const t = this.ready.get(s.model);
        if (!t) {
          st.loading++;
          continue;
        }
        this.bind(s, t);
      }
      this.step(s, dt);
    }
    // The class meshes' box moves only when this frame's casters leave it, or it is twice too large: a padded box, so the
    // per-frame BoundingInfo rebuild (RENDR setBounds, ~0.6 kB/frame) runs rarely; the shadow fit is at most PAD looser.
    const sb = this.shown;
    const PAD = 4;
    const inside = b[0]! >= sb[0]! && b[1]! >= sb[1]! && b[2]! >= sb[2]! && b[3]! <= sb[3]! && b[4]! <= sb[4]! && b[5]! <= sb[5]!;
    const loose = sb[3]! - sb[0]! > 2 * (b[3]! - b[0]!) + 4 * PAD || sb[5]! - sb[2]! > 2 * (b[5]! - b[2]!) + 4 * PAD;
    if (st.drawn > 0 && (!inside || loose || this.boundsDirty)) {
      this.boundsDirty = false;
      for (let q = 0; q < 3; q++) {
        sb[q] = (b[q] as number) - PAD;
        sb[q + 3] = (b[q + 3] as number) + PAD;
      }
      this.bmin.set(sb[0] as number, sb[1] as number, sb[2] as number);
      this.bmax.set(sb[3] as number, sb[4] as number, sb[5] as number);
      const r = this.bmax;
      if (this.multi) {
        this.multi.setBounds(this.bmin, r);
      } else {
        this.batches.setCrowdBounds(this.readyList, this.bmin, r);
      }
    }
    this.vatAtlas?.upload();
    this.batches.endFrame(this.readyList); // an array: Map.values() allocated an iterator and its results per frame
    this.multi?.update(this.batches);
    this.rows.upload();
  }

  private step(s: Slot, dt: number): void {
    const cx = this.cam[0] as number;
    const cy = this.cam[1] as number;
    const cz = this.cam[2] as number;
    const t = s.tpl as ModelTemplate;
    const mixer = s.mixer as Mixer;
    const st = this.st;
    const k = s.k;
    headingAt(k, K_FX, s.heading);
    locomotionAt(k, K_VX, K_FX, this.loco);
    const jump = jumpEvent(s.prevMode, s.mode, s.flags);
    s.prevMode = s.mode;
    s.flags = 0;
    const h = t.height;
    const radius = h * 0.75;
    const sx = k[K_X] as number;
    const sy = k[K_Y] as number;
    const sz = k[K_Z] as number;
    const ddx = sx - cx;
    const ddy = sy + h * 0.5 - cy;
    const ddz = sz - cz;
    const d = Math.sqrt(ddx * ddx + ddy * ddy + ddz * ddz); // not Math.hypot: its varargs allocate per call (heap profile)
    k[K_D] = d;
    const at = this.batches.at;
    at[0] = sx;
    at[1] = sy;
    at[2] = sz;
    at[4] = radius;
    const visible = this.batches.inFrustumAt();
    s.tier = s.hero ? 0 : selectTierAt(this.tiers, k, K_D, s.tier);
    st.tiers[s.tier] = (st.tiers[s.tier] ?? 0) + 1;
    k[K_ACC] = (k[K_ACC] as number) + dt;
    let update = s.hero || (visible && (!s.rowValid || updatesThisFrame(this.tiers, s.tier, this.frame, s.row)));
    let adt = dt;
    if (update) {
      adt = Math.min(k[K_ACC] as number, 1); // a long skipped spell catches up at most 1 s
      k[K_ACC] = 0;
    }
    // VAT tier: promotion / demotion, then baked playback instead of the mixer
    const lf = this.loco[0] ?? 0;
    const ll = this.loco[1] ?? 0;
    const speed = Math.sqrt(lf * lf + ll * ll);
    k[K_SPEED] = speed;
    const wantVat = !s.hero && this.vatAtlas !== null && s.tier >= this.vatFrom;
    if (wantVat && !s.vatOn) {
      s.vatOn = this.promote(s, speed);
      if (s.vatOn) {
        s.rowValid = false;
      }
    } else if (!wantVat && s.vatOn) {
      s.vatOn = false;
      mixer.syncPhase(s.vat?.phase ?? 0); // the CPU cycle resumes where the baked one was
    }
    if (jump !== JUMP_NONE) {
      // the VAT tier has no jump clips: airborne characters there keep their locomotion cycle
      mixer.event('jump', { phase: jump === JUMP_START ? 'start' : jump === JUMP_AIR ? 'air' : 'land' });
    }
    if (s.vatOn && s.vat) {
      st.vat++;
      s.vat.updateAt(this.cam, 3, k, K_SPEED, this.sample);
      const v = s.vatArr;
      const q = this.sample;
      v[0] = q.rowA0;
      v[1] = q.rowA1;
      v[2] = q.tA;
      v[3] = q.wB;
      v[4] = q.rowB0;
      v[5] = q.rowB1;
      v[6] = q.tB;
      v[7] = 1;
      v[8] = q.rowH0;
      v[9] = q.rowH1;
      v[10] = q.tH;
      v[11] = q.wH;
      update = false;
    } else {
      s.vatArr[7] = 0;
      if (update) {
        mixer.setLocomotionFrom(this.loco, 0);
        (s.pose as Pose).copyFrom(mixer.update(adt));
        st.updates++;
      }
    }
    if (!visible) {
      return;
    }
    const casts = this.shadowDist === 0 || d <= this.shadowDist;
    const receives = !this.recvTier || s.tier === 0;
    const rx = sx - this.originX;
    const ry = sy - this.originY;
    const rz = sz - this.originZ;
    at[0] = rx;
    at[1] = ry;
    at[2] = rz;
    at[3] = 1;
    at[5] = s.heading[0] as number;
    at[6] = s.heading[1] as number;
    const kept = this.batches.addAt(t, s.row, WHITE, s.colours, s.vatArr, casts, receives);
    if (!kept) {
      return;
    }
    st.drawn++;
    if (casts) {
      const b = this.box;
      b[0] = Math.min(b[0] as number, rx - radius);
      b[1] = Math.min(b[1] as number, ry);
      b[2] = Math.min(b[2] as number, rz - radius);
      b[3] = Math.max(b[3] as number, rx + radius);
      b[4] = Math.max(b[4] as number, ry + h);
      b[5] = Math.max(b[5] as number, rz + radius);
    }
    if (update && !s.vatOn) {
      worldMatrices(t.topology, s.pose as Pose, s.world as Float32Array);
      this.rows.write(s.row, s.world as Float32Array, t.boneJoint, t.ibm);
      s.rowValid = true;
    }
  }

  /** Bakes (once per template) and starts the VAT playback of a character at its mixer's locomotion phase. */
  private promote(s: Slot, speed: number): boolean {
    const t = s.tpl;
    const atlas = this.vatAtlas;
    if (!t || !atlas) {
      return false;
    }
    const resolve = this.roles.resolver(t);
    const roles: Record<string, VatRole | null> = {};
    for (const r of VAT_ROLES) {
      const ref = resolve(r);
      roles[r] = ref ? { bound: ref.bound, duration: ref.duration, loop: r !== 'hit' && r !== 'death' } : null;
    }
    const hit = resolve('hit');
    if (hit) {
      const w = new Float32Array(t.boneJoint.length);
      for (let k = 0; k < t.boneJoint.length; k++) {
        const j = t.boneJoint[k] ?? -1;
        w[k] = j >= 0 ? (REACT_MASK[t.joints.names[j] ?? ''] ?? 0) : 0;
      }
      roles['hitAdd'] = { bound: hit.bound, duration: hit.duration, loop: false, additiveMask: w };
    }
    const clips = atlas.ensure(`${t.id}|hitAdd`, t, roles);
    if (!clips) {
      return false; // atlas full: the character stays on the CPU path
    }
    const k = t.height / 2.3;
    s.vat = new VatPlayer(clips, resolve('walk')?.naturalSpeed || 1.5 * k, resolve('run')?.naturalSpeed || 4.0 * k, hit !== null);
    s.vat.start(speed, s.mixer?.phase ?? 0);
    return true;
  }

  dispose(): void {
    if (this.disposed) {
      return;
    }
    this.disposed = true;
    this.scene.onAfterRenderObservable.remove(this.afterRender);
    this.multi?.dispose();
    this.vatAtlas?.dispose();
    vatState.texture = null;
    for (const t of this.ready.values()) {
      t.meshes.forEach((m) => m.dispose(false, true));
    }
    this.rows.texture.dispose();
    resetSharedMaterials();
    setCharacterArrays(this.lib.catalogue, null);
    liveLayer = false;
  }
}

