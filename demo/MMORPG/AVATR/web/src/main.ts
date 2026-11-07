/**
 * AVATR lab: N characters (actor 0 = the selected one, the others cycle through the catalogue so a series mixes models),
 * each playing a clip through the pose core with the rotation-only retarget; perf panel; URL state; measurement hooks for
 * tools/perf-trace (`window.__avatr`: `ready`, `probe()`, `setCount(n)`).
 */
import { Camera, Color3, DirectionalLight, EngineInstrumentation, MeshBuilder, Quaternion, StandardMaterial, TransformNode, Vector3, type Mesh } from '@babylonjs/core';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { bindClip, clipTime, sampleClip, type BoundClip } from './core/clip';
import { Pose } from './core/pose';
import { rigRatio, retargetClip, type RestMap } from './core/retarget';
import { Mixer, REACT_MASK, ROLE_CLIPS, type ClipRef } from './core/mixer';
import { SCENARIOS, eventsBetween, lateralAt, loopTime, speedAt, type Scenario, type ScenarioEvent } from './core/scenarios';
import { Aim } from './core/aim';
import type { Clip } from './core/clip';
import { worldMatrices } from './core/skeleton';
import { DirectSkin } from './babylon/direct-skin';
import { BoneRows, InstanceBatches, buildTemplate, resetSharedMaterials, setCharacterArrays, splitParts, vatState, type ModelTemplate } from './babylon/instanced';
import { loadCharacterArrays } from '@mmorpg/asset/babylon';
import { MultiDraw } from './babylon/multidraw';
import { instanceParts, isMultiDrawMesh } from '@mmorpg/rendr';
import { LocoController } from './bench/loco';
import { PLAY_KEYS, PlayController } from './bench/play';
import { VatAtlas, type VatRole } from './babylon/vat';
import { VatPlayer, type VatClip, type VatSample } from './core/vat-player';
import { createLabScene } from './babylon/scene';
import { AssetLibrary, type RigName } from './babylon/library';
import { attachProp, attachPropAt, heldScale, loadCharacter, writePose, type Attachment, type CharacterInstance } from './babylon/character';
import { PerfPanel, type PerfSource } from './lab/perf';
import { validateClips, type ValidateOptions } from './lab/validate-clips';
import { measureFootSlide, measureScenario } from './lab/mix-metrics';
import { analyseClip } from './core/clip-analysis';
import { qmul } from './core/qmath';
import { orthographicLodDistance, pixelsPerMetreAtOneMetre, selectLod } from './core/lod';
import { parseTiers, selectTier, tierHasProcedural, updatesThisFrame, type TierConfig } from './core/tiers';
import { GpuTimer } from '../../../tools/perf-trace/browser/gpu-timer';
import { StateProbe } from '../../../tools/perf-trace/browser/state-probe';
import { parseState, serializeState, type LabState } from './lab/url-state';

registerBuiltInLoaders();

const ASSET_BASE = new URL('/assets/', location.href).href;
const SPACING_M = 3.5;
/** Bench camera elevation above the ground plane (orthographic framing). */
const BENCH_ELEVATION = (35 * Math.PI) / 180;
/** Reference character height for the bench band: Rig_Medium characters are 2.1–3.0 m (bounds). */
const BENCH_REF_HEIGHT_M = 2.3;

interface BenchFrame {
  readonly spacing: number;
  readonly viewHeightM: number;
  readonly fits: boolean;
}

/**
 * Bench framing (Loïc's series rule): an orthographic camera sized so a reference character stands `px` pixels tall
 * wherever it is (projected size cannot drift with N, so the LOD band of the series is fixed), and the grid spacing
 * fitted so all N stand inside the frustum. `fits` is false when N cannot fit at that size without spacing < 0.8 m.
 */
/**
 * Framing and LOD measure pixels at render scale 1 (CSS pixels): `?scale=` changes how many pixels are shaded, never which
 * LOD a character gets or how the bench frames it, so a scale step isolates fill from geometry.
 */
function layoutHeight(): number {
  return lab.engine.getRenderHeight() * lab.engine.getHardwareScalingLevel();
}

function layoutWidth(): number {
  return lab.engine.getRenderWidth() * lab.engine.getHardwareScalingLevel();
}

function benchFrame(n: number, px: number): BenchFrame {
  const H = layoutHeight();
  const W = layoutWidth();
  const cosE = Math.cos(BENCH_ELEVATION);
  const sinE = Math.sin(BENCH_ELEVATION);
  const viewHeightM = (BENCH_REF_HEIGHT_M * cosE * H) / px;
  const viewWidthM = (viewHeightM * W) / H;
  const side = Math.ceil(Math.sqrt(n));
  const rows = Math.ceil(n / side);
  const byWidth = (0.88 * viewWidthM) / side;
  const byDepth = rows > 0 ? (0.88 * viewHeightM - BENCH_REF_HEIGHT_M * 1.3 * cosE) / (rows * sinE) : SPACING_M;
  const spacing = Math.min(SPACING_M, byWidth, byDepth);
  const cam = lab.camera;
  cam.mode = Camera.ORTHOGRAPHIC_CAMERA;
  cam.orthoTop = viewHeightM / 2;
  cam.orthoBottom = -viewHeightM / 2;
  cam.orthoLeft = -viewWidthM / 2;
  cam.orthoRight = viewWidthM / 2;
  cam.target = new Vector3(0, (BENCH_REF_HEIGHT_M * 0.5) - 0.0, 0);
  cam.alpha = Math.PI / 2;
  cam.beta = Math.PI / 2 - BENCH_ELEVATION;
  cam.radius = 80;
  cam.minZ = 1;
  cam.maxZ = 400;
  return { spacing, viewHeightM, fits: spacing >= 0.8 };
}

let bench: BenchFrame | null = null;
/** Clips the background actors cycle through, per rig: locomotion and idles, the bulk of what a crowd plays. */
const CROWD_CLIPS: Readonly<Record<RigName, readonly string[]>> = {
  medium: ['Walking_A', 'Running_A', 'Idle_A', 'Walking_B', 'Running_B', 'Idle_B', 'Walking_C', 'Walking_Backwards'],
  large: ['Walking_A', 'Running_A', 'Idle_A', 'Idle_B'],
};

const canvas = document.getElementById('view') as HTMLCanvasElement;
const panel = document.getElementById('panel') as HTMLElement;
const status = document.getElementById('status') as HTMLElement;

const state: LabState = parseState(location.search);
// `?scale=0.5` renders a quarter of the pixels, `?msaa=0` drops the context's MSAA: the fill vs geometry split (weak GPU)
const lab = createLabScene(canvas, {
  antialias: new URLSearchParams(location.search).get('msaa') !== '0',
  renderScale: Number(new URLSearchParams(location.search).get('scale') ?? 1) || 1,
});
// `?key=1` (image-diff tools): the camera skips sky and ground and clears to pure magenta, so a character's footprint is
// exact. The reflection probe still renders them (its own render list), so lighting is unchanged.
if (new URLSearchParams(location.search).get('key') === '1') {
  for (const name of ['sky', 'ground']) {
    const m = lab.scene.getMeshByName(name);
    if (m) {
      m.layerMask = 0x10000000;
    }
  }
  lab.camera.layerMask = 0x0fffffff;
  lab.scene.clearColor.set(1, 0, 1, 1);
}
const perf: PerfSource = { poseMicros: { actors: 0 }, counts: { actors: 0 }, renderMs: 0 };
const perfPanel = new PerfPanel(lab.engine, lab.scene, document.getElementById('perf') as HTMLElement, perf);
// ONE timer at a time: WebGL allows one active TIME_ELAPSED query, so Babylon's instrumentation and ours cannot run
// together (they did at first and raised INVALID_OPERATION). `?gpu=babylon` selects Babylon's for comparison.
// The GPU timer runs only in perf-trace's vsync-off GPU pass (`perfGpu=1`); the CPU-gating pass runs without it (D17).
const query = new URLSearchParams(location.search);
const gpuMode = query.get('gpu') === 'babylon' ? 'babylon' : query.get('perfGpu') === '1' ? 'own' : 'off';
const gpuTimer = new EngineInstrumentation(lab.engine);
gpuTimer.captureGPUFrameTime = gpuMode === 'babylon';
const gpuOwn = new GpuTimer((lab.engine as unknown as { _gl: WebGL2RenderingContext })._gl); // query after the swap-chain acquire
// The GL state probe (D21) only in perf-trace's state pass: it adds a call per GL call.
const stateProbe = query.get('perfState') === '1' ? new StateProbe((lab.engine as unknown as { _gl: WebGL2RenderingContext })._gl) : null;
if (stateProbe) {
  lab.scene.onBeforeRenderObservable.add(() => stateProbe.beginFrame());
  lab.scene.onAfterRenderObservable.add(() => stateProbe.endFrame());
}
if (gpuMode === 'own') {
  lab.scene.onBeforeRenderObservable.add(() => gpuOwn.begin());
  lab.scene.onAfterRenderObservable.add(() => gpuOwn.end());
}

/** What the pose core needs from a character model: shared by skinned instances and instancing templates. */
interface ActorModel {
  readonly id: string;
  readonly rig: RigName;
  readonly joints: CharacterInstance['joints'];
  readonly topology: CharacterInstance['topology'];
  readonly rest: Pose;
  readonly restMap: CharacterInstance['restMap'];
  readonly height: number;
}

interface Actor {
  readonly model: ActorModel;
  /** Skinned path: the Babylon instance. Instanced path: null. */
  readonly inst: CharacterInstance | null;
  /** Instanced path: the template drawn this frame (its current LOD) and this actor's bone row + placement. */
  tpl: ModelTemplate | null;
  /** Per-instance LOD (`?lodt=`): one template per level, the level's switch distance (m), the current level. */
  tpls: readonly ModelTemplate[] | null;
  /** Part swaps (`?parts=1`): the part templates this character is assembled from (one per slot, donors mixed). */
  partTpls: readonly ModelTemplate[] | null;
  switches: readonly number[];
  lodCur: number;
  /** Animation tier (`?tiers=`): current tier, dt accumulated while skipped, update stagger. */
  tier: number;
  tierAcc: number;
  /** VAT tier (`?vat=`): baked playback state; `vatKey` = the atlas key its clips were baked under. */
  vat: VatPlayer | null;
  vatOn: boolean;
  vatKey: string;
  readonly vatArr: Float32Array;
  readonly row: number;
  readonly x: number;
  readonly z: number;
  readonly scale: number;
  /** Customisation tint (rgb multiplier), instanced path. */
  readonly tint: Float32Array;
  /** Customisation region colours (linear RGB x 4 regions), instanced path; null = keep the atlas colours. */
  readonly colours: Float32Array | null;
  readonly pose: Pose;
  attachments: Attachment[];
  /** M2: the character's mixer when a scenario plays (else the single clip below). */
  mixer: Mixer | null;
  /** Procedural post stage (look-at, point-at) when a scenario plays. */
  aim: Aim | null;
  /** Recording twin: receives the scenario's locomotion and aim, never its events. */
  twin: boolean;
  /** Scenario clock offset, seconds (per character, deterministic). */
  readonly offset: number;
  bound: BoundClip | null;
  clip: string;
  loop: boolean;
  time: number;
  /** Direct mode only: core FK buffer and the skin writer. */
  readonly world: Float32Array;
  skin: DirectSkin | null;
}

let actors: Actor[] = [];
/** Instanced path state: templates are built once per model id and reused across rebuilds. */
const templates = new Map<string, Promise<ModelTemplate>>();
let boneRows: BoneRows | null = null;
const batches = new InstanceBatches();
let instVisible = 0;
// Instanced path defaults (mmo-main, window #7): KTX2 character arrays + multi-draw (merged class meshes, one WEBGL_multi_draw
// call each; babylon/multidraw.ts), per-template draws as the fallback when the extension is missing. `?arrays=0` /
// `?multidraw=0` force the older paths for comparisons.
const USE_ARRAYS = new URLSearchParams(location.search).get('arrays') !== '0';
/**
 * `?parts=1` (M3 part swaps): every character is assembled from randomly chosen donors per slot (head + headwear, body,
 * arms, legs) among the curated Medium characters; lod0, CPU mixer. Design (a) = per-template draws (`multidraw=0`),
 * design (b) = multi-draw (default). The merged-per-combination baseline is reported as 2 draws per distinct combination.
 */
const PARTS = new URLSearchParams(location.search).get('parts') === '1';
/** `?play=1` (M4 play scene): character 0 driven from the keyboard on the throwaway bench terrain (bench/play.ts). */
const PLAY = new URLSearchParams(location.search).get('play') === '1';
/** `?concurrent=1`: the old concurrent actor build (determinism checks). Read at load, like every URL flag. */
const CONCURRENT_BUILD = new URLSearchParams(location.search).get('concurrent') === '1';
/**
 * `?socketmarks=a,b` (socket check, ASSET catalogue 48): a marker on each named published socket (sphere + local axes,
 * x red, y green, z blue, drawn over the mesh). Skinned path (`inst=0`).
 */
const SOCKET_MARKS = (new URLSearchParams(location.search).get('socketmarks') ?? '').split(',').filter((x) => x.length > 0);
let play: PlayController | null = null;
/** `?loco=1`: locomotion viewer (bench/loco.ts): pad, speed limits, rig switch, floor grid, foot-slide meter. */
const LOCO = new URLSearchParams(location.search).get('loco') === '1';
let loco: LocoController | null = null;
/** Wall time of the last actor build (ms), for the probe. */
let lastBuildMs = 0;
const playLocal: [number, number, number] = [0, 0, 0];
/**
 * On multi-draw, an assembled character is ONE instance record and each part an index entry pointing at it (one record
 * write per character whatever its part count). `?partidx=0` keeps one full instance per part (parity check).
 */
const PART_IDX = new URLSearchParams(location.search).get('partidx') !== '0';
const PART_SLOTS = [['head', 'headwear', 'face', 'neck'], ['body', 'back', 'waist', 'shoulder.l', 'shoulder.r', 'tail'], ['arm.l'], ['arm.r'], ['leg.l'], ['leg.r']] as const;
const partTemplates = new Map<string, Promise<Map<string, ModelTemplate> | null>>();
let partCombos = 0;
/** `?street=L` (M3 perspective street): the crowd spread along a street L metres deep, seen from a gameplay camera. */
const STREET = Math.max(0, Number(new URLSearchParams(location.search).get('street') ?? 0) || 0);
const STREET_CAM_Z = -6;
/** tan of half the horizontal FOV at 16:9 for Babylon's default vertical fov 0.8 rad. */
const STREET_TAN_HALF_H = Math.tan(0.4) * (16 / 9);
const USE_MULTIDRAW = USE_ARRAYS && new URLSearchParams(location.search).get('multidraw') !== '0';
let multi: MultiDraw | null = null;
let arrayInfo = '';
let arrayBytes = 0;
/** `?loddebug=1`: instances tinted by their mesh LOD (lod0 white, lod1 yellow, lod2 red), recordings and checks. */
const LOD_DEBUG = new URLSearchParams(location.search).get('loddebug') === '1';
const LOD_TINTS = [new Float32Array([1, 1, 1]), new Float32Array([1, 0.85, 0.2]), new Float32Array([1, 0.3, 0.25])];
/** Instances drawn per LOD level this frame (per-instance LOD). */
const lodCounts = [0, 0, 0];
/**
 * `?tiers=` (M3 animation tiers, core/tiers.ts): empty value = defaults (15 / 40 / 80 m, k = 1 / 1 / 3 / 6), or
 * `bounds:k`, e.g. `?tiers=15,40,80:1,1,3,6`. Absent = every character updates every frame.
 */
const TIERS: TierConfig | null = new URLSearchParams(location.search).has('tiers') ? parseTiers(new URLSearchParams(location.search).get('tiers') || null) : null;
const tierCounts = [0, 0, 0, 0];
/**
 * `?vat=` (M3 VAT tier, babylon/vat.ts; needs multi-draw): `mid` = mid and beyond, `far` = far + farthest tiers, `farthest` = farthest only,
 * `all` = every instanced character (parity checks). The CPU path keeps the near/mid tiers.
 * Default with tiers on: `mid` (street tier policy option C, Loïc 2026-11-07); `?vat=` (empty) turns VAT off.
 */
const VAT_MODE = new URLSearchParams(location.search).get('vat') ?? (TIERS ? 'mid' : '');
const VAT_FROM_TIER = VAT_MODE === 'mid' ? 1 : VAT_MODE === 'far' ? 2 : VAT_MODE === 'farthest' ? 3 : VAT_MODE === 'all' ? 0 : 99;
let vatAtlas: VatAtlas | null = null;
let vatCount = 0;
const VAT_ROLES = ['idle', 'walk', 'run', 'hit', 'death'] as const;
/**
 * VAT mixing option (b), hits as an additive slot over the base clip (masked like the CPU 'react' layer). Default on (option C =
 * VAT from mid + this slot, Loïc 2026-11-07); `?vathit=0` = option A (crossfade only).
 */
const VAT_HIT = new URLSearchParams(location.search).get('vathit') !== '0';
/** `?shadowd=<m>` (shadow LOD, multi-draw path): characters beyond this LOD distance are drawn but cast no shadow. */
// default 40 m (mmo-main, window #5 candidate); `?shadowd=0` turns shadow LOD off
const SHADOW_DIST = Math.max(0, Number(new URLSearchParams(location.search).get('shadowd') ?? 40) || 0);
/** Tier-based reception (multi-draw path, with tiers): only the near tier receives shadows; mid and beyond do not. */
const RECV_TIER = new URLSearchParams(location.search).get('recvtier') !== '0'; // default on; `?recvtier=0` off
let tierUpdates = 0;
let frameNo = 0;
let uploadMs = 0;
let lib: AssetLibrary | null = null;
let ready = false;
/** Off: the pose core and node writes are skipped (nodes keep their last pose) — isolates their cost. */
let animate = true;
let generation = 0;

const hooks = {
  get ready(): boolean {
    return ready;
  },
  /** Per-frame numbers for perf-trace (`cpu` = render wall time, `gpu` = timer query). */
  probe(): Record<string, number> {
    const gpuNs = gpuTimer.gpuFrameTimeCounter.current;
    return {
      cpu: perf.renderMs,
      ...(gpuMode === 'own' && Number.isFinite(gpuOwn.last) ? { gpu: gpuOwn.last } : {}),
      ...(gpuMode === 'babylon' && gpuNs > 0 ? { gpu: gpuNs / 1e6 } : {}),
      poseMs: (perf.poseMicros['actors'] ?? 0) / 1000,
      uploadMs,
      drawCalls: perfPanel.instr.drawCallsCounter.current,
      triangles: drawnTriangles(),
      characters: actors.length,
      visible: visibleActors(),
      vertices: drawnVertices(),
      heroPx: projectedHeightPx(),
      ...(USE_ARRAYS ? { arrayBytes } : {}),
      ...(PARTS ? { partCombos } : {}),
      buildMs: lastBuildMs,
      ...(multi ? { multiCalls: multi.lastCalls, multiSubDraws: multi.lastSubDraws, shadowInstances: multi.lastShadowInstances, multiDropped: multi.lastDropped, shadowTriangles: multi.lastShadowTriangles, shadowVertices: multi.lastShadowVertices } : {}),
      ...(state.lodT > 0 ? { lod0: lodCounts[0] ?? 0, lod1: lodCounts[1] ?? 0, lod2: lodCounts[2] ?? 0 } : {}),
      ...(vatAtlas ? { vatCharacters: vatCount, vatRows: vatAtlas.rowsUsed, vatBytes: vatAtlas.bytes, vatBakeMs: vatAtlas.bakeMs } : {}),
      ...(TIERS ? { tierNear: tierCounts[0] ?? 0, tierMid: tierCounts[1] ?? 0, tierFar: tierCounts[2] ?? 0, tierFarthest: tierCounts[3] ?? 0, poseUpdates: tierUpdates } : {}),
      ...(bench ? { benchPx: state.px, benchSpacingM: bench.spacing, benchFits: bench.fits ? 1 : 0, benchViewHeightM: bench.viewHeightM } : {}),
      ...(stateProbe ? stateProbe.last : {}),
    };
  },
  setCount(n: number): Promise<void> {
    state.count = Math.max(1, Math.floor(n));
    pushUrl();
    return rebuild();
  },
  /** Same-binary toggles for decomposing the per-character cost: shadows, part merge, pose evaluation. */
  setOptions(o: {
    shadows?: boolean;
    merge?: boolean;
    animate?: boolean;
    direct?: boolean;
    freeze?: boolean;
    inst?: boolean;
    custom?: boolean;
    models?: number;
    lod?: number;
  }): Promise<void> {
    if (o.animate !== undefined) {
      animate = o.animate;
    }
    const needRebuild =
      (o.shadows !== undefined && o.shadows !== state.shadows) ||
      (o.merge !== undefined && o.merge !== state.merge) ||
      (o.direct !== undefined && o.direct !== state.direct) ||
      (o.freeze !== undefined && o.freeze !== state.freeze) ||
      (o.inst !== undefined && o.inst !== state.inst) ||
      (o.custom !== undefined && o.custom !== state.custom) ||
      (o.models !== undefined && o.models !== state.models) ||
      (o.lod !== undefined && o.lod !== state.lod);
    state.shadows = o.shadows ?? state.shadows;
    state.merge = o.merge ?? state.merge;
    state.direct = o.direct ?? state.direct;
    state.freeze = o.freeze ?? state.freeze;
    state.inst = o.inst ?? state.inst;
    state.custom = o.custom ?? state.custom;
    state.models = o.models ?? state.models;
    state.lod = o.lod ?? state.lod;
    pushUrl();
    return needRebuild ? rebuild() : Promise.resolve();
  },
  /** M2 metrics: plays a scenario offline on `count` distinct models (README §10); see lab/mix-metrics.ts. */
  async mixMetrics(name: string, count: number, k = 1): Promise<ReturnType<typeof measureScenario>> {
    if (!lib) {
      throw new Error('catalogue not loaded');
    }
    const l = lib;
    await preloadRoles(l);
    const ids = l.characters.slice(0, Math.max(1, count));
    const models: ActorModel[] = [];
    for (let i = 0; i < count; i++) {
      const id = ids[i % ids.length] ?? state.character;
      const inst = await loadCharacter(lab.scene, l, id, { shadows: null, merge: false });
      models.push({ id: inst.id, rig: inst.rig, joints: inst.joints, topology: inst.topology, rest: inst.rest, restMap: inst.restMap, height: inst.height });
      inst.dispose();
    }
    return measureScenario(name, models, (m) => makeMixer(m as ActorModel), k);
  },
  /** M2 foot-slide AC: `count` distinct models × speeds (fraction of run speed) × directions; see lab/mix-metrics.ts. */
  /**
   * Clip analysis table (README §4.7, ASSET curation input `clips.json`): every clip of every rig, analysed on that rig's
   * mannequin (retargeted to it), so speeds are in mannequin metres (height reported).
   */
  async clipTable(): Promise<Record<string, unknown>> {
    if (!lib) {
      throw new Error('catalogue not loaded');
    }
    const l = lib;
    const out: Record<string, unknown> = {};
    for (const [rig, mannequin] of [['medium', 'kk.anim.mannequin_medium'], ['large', 'kk.anim.mannequin_large']] as const) {
      const inst = await loadCharacter(lab.scene, l, mannequin, { shadows: null, merge: false });
      const animsets: Record<string, Record<string, unknown>> = {};
      for (const [name, ref] of l.clips.get(rig) ?? []) {
        const { clip, rest } = await l.clip(lab.scene, rig, name);
        const bound = bindClip(retargetClip(clip, rest, inst.restMap), inst.joints);
        const a = analyseClip(bound, clip.duration, inst.topology, inst.rest);
        const r3 = (x: number): number => Math.round(x * 1000) / 1000;
        (animsets[ref.animset] ??= {})[name] = {
          duration_s: r3(clip.duration),
          loop: a.loop,
          natural_speed_mps: r3(a.naturalSpeed),
          gait: a.gait,
          direction: a.naturalSpeed > 0 ? a.direction.map(r3) : null,
          contacts: a.naturalSpeed > 0 ? { l: a.contacts.l.map((c) => c.map(r3)), r: a.contacts.r.map((c) => c.map(r3)) } : null,
        };
      }
      out[rig] = { measured_on: mannequin, height_m: Math.round(inst.height * 1000) / 1000, animsets };
      inst.dispose();
    }
    return out;
  },
  async footSlide(count: number, speeds: number[], dirs: number[], rig?: RigName): Promise<ReturnType<typeof measureFootSlide>> {
    if (!lib) {
      throw new Error('catalogue not loaded');
    }
    const l = lib;
    await preloadRoles(l);
    const models: ActorModel[] = [];
    for (const id of l.characters) {
      if (models.length >= Math.max(1, count)) {
        break;
      }
      const inst = await loadCharacter(lab.scene, l, id, { shadows: null, merge: false });
      if (rig && inst.rig !== rig) {
        inst.dispose();
        continue;
      }
      models.push({ id: inst.id, rig: inst.rig, joints: inst.joints, topology: inst.topology, rest: inst.rest, restMap: inst.restMap, height: inst.height });
      inst.dispose();
    }
    return measureFootSlide(models, (m) => makeMixer(m as ActorModel), speeds, dirs);
  },
  /** Debug: scene state summary (grow-path vs fresh-load checks). */
  /** Play scene (`?play=1`): mover state, the mixer's active requests per layer and the event log. */
  playState(): unknown {
    const h = actors[0];
    if (!play || !h?.mixer) {
      return null;
    }
    const m = h.mixer;
    const mv = play.mover;
    return {
      x: mv.x, y: mv.y, z: mv.z, yaw: mv.yaw, grounded: mv.grounded, rootTravel: play.rootTravel, stance: m.currentStance, swing: m.swingIndex,
      // hips in the character's frame (model space, from the pose): stays near the root during a dodge with root motion
      hips: ((): number[] | null => {
        const j = h.inst?.joints.index.get('hips');
        const node = j === undefined ? undefined : h.inst?.nodes[j];
        if (!node || !h.inst) {
          return null;
        }
        const p = node.getAbsolutePosition();
        const c = Math.cos(mv.yaw);
        const s = Math.sin(mv.yaw);
        const dx = p.x - mv.x;
        const dz = p.z - mv.z;
        return [dx * c - dz * s, p.y - mv.y, dx * s + dz * c];
      })(),
      layers: { base: m.active('base'), hold: m.active('hold'), action: m.active('action'), react: m.active('react') },
      log: play.log,
    };
  },
  /** Socket check: world position of each marked socket, the character's posed bounds and its head joint (actor 0). */
  socketReport(): unknown {
    const h = actors[0];
    if (!h?.inst) {
      return null;
    }
    let min = [Infinity, Infinity, Infinity];
    let max = [-Infinity, -Infinity, -Infinity];
    for (const m of h.inst.meshes) {
      m.refreshBoundingInfo({ applySkeleton: true });
      const bb = m.getBoundingInfo().boundingBox;
      min = [Math.min(min[0] as number, bb.minimumWorld.x), Math.min(min[1] as number, bb.minimumWorld.y), Math.min(min[2] as number, bb.minimumWorld.z)];
      max = [Math.max(max[0] as number, bb.maximumWorld.x), Math.max(max[1] as number, bb.maximumWorld.y), Math.max(max[2] as number, bb.maximumWorld.z)];
    }
    const sockets: Record<string, number[]> = {};
    for (const at of h.attachments) {
      if (at.id.startsWith('socket:')) {
        const p = at.root.getAbsolutePosition();
        sockets[at.id.slice(7)] = [p.x, p.y, p.z];
      }
    }
    const jp = (n: string): number[] | null => {
      const j = h.inst?.joints.index.get(n);
      const node = j === undefined ? undefined : h.inst?.nodes[j];
      if (!node) {
        return null;
      }
      const p = node.getAbsolutePosition();
      return [p.x, p.y, p.z];
    };
    return { min, max, sockets, head: jp('head'), chest: jp('chest') };
  },
  /** Determinism probe: hashes of the per-load state (actors, clocks, bone rows), and per-actor bone-row hashes. */
  stateHashes(): unknown {
    const fnv = (f: Float32Array, from = 0, to = f.length): number => {
      const u = new Uint32Array(f.buffer, f.byteOffset + from * 4, to - from);
      let h = 2166136261;
      for (let i = 0; i < u.length; i++) {
        h = Math.imul(h ^ (u[i] as number), 16777619);
      }
      return h >>> 0;
    };
    const per = actors.map((a) => `${a.model.id}|r${String(a.row)}|t${a.time.toFixed(6)}|tier${String(a.tier)}|vat${a.vatOn ? 1 : 0}|v7=${String(a.vatArr[7])}|lod${String(a.lodCur)}|${a.clip}|${boneRows && a.row >= 0 ? String(fnv(boneRows.data, a.row * 384, a.row * 384 + 384)) : '-'}`);
    // what the GPU receives per frame: each template's instance buffers (count, placement, VAT words, cast / receive flags)
    const inst: string[] = [];
    for (const t of allTemplates()) {
      const f = batches.frameData(t);
      if (f && f.count > 0) {
        const c = f.count;
        const cr = new Float32Array(c * 2);
        for (let i = 0; i < c; i++) {
          cr[i * 2] = f.casts[i] ?? 0;
          cr[i * 2 + 1] = f.recv[i] ?? 0;
        }
        inst.push(`${t.id}:${t.meshes[0]?.name ?? ''}:${String(c)}:${String(fnv(f.matrices, 0, c * 16))}:${String(fnv(f.vat, 0, c * 12))}:${String(fnv(cr))}`);
      }
    }
    const bakes = vatAtlas ? [...(vatAtlas as unknown as { baked: Map<string, unknown> }).baked.keys()] : [];
    return { rows: boneRows ? fnv(boneRows.data) : 0, per, inst, bakes };
  },
  sceneState(): Record<string, number> {
    const meshes = lab.scene.meshes;
    let visible = 0;
    let thin = 0;
    for (const m of meshes) {
      if (m.isVisible && m.isEnabled()) {
        visible++;
      }
      thin += (m as unknown as { thinInstanceCount?: number }).thinInstanceCount ?? 0;
    }
    return {
      meshes: meshes.length,
      visibleMeshes: visible,
      thinInstances: thin,
      materials: lab.scene.materials.length,
      textures: lab.scene.textures.length,
      shadowCasters: lab.shadows.getShadowMap()?.renderList?.length ?? 0,
      multiMeshes: multi?.meshes.length ?? 0,
    };
  },
  /** Debug: names of the visible, enabled meshes. */
  visibleMeshNames(): string[] {
    return lab.scene.meshes.filter((m) => m.isVisible && m.isEnabled()).map((m) => m.name);
  },
  /** Debug: texture names (leak hunting). */
  textureNames(): string[] {
    return lab.scene.textures.map((t) => t.name);
  },
  /** Debug: names of the meshes whose name starts with `prefix`. */
  meshNames(prefix: string): string[] {
    return lab.scene.meshes.filter((x) => x.name.startsWith(prefix)).map((x) => x.name);
  },
  /** Debug: the compiled defines of the first mesh whose name starts with `prefix` (shader-path checks). */
  effectDefines(prefix: string): string {
    const m = lab.scene.meshes.find((x) => x.name.startsWith(prefix));
    return m?.subMeshes?.[0]?.effect?.defines ?? 'no effect';
  },
  /** Recording aid: orbit camera distance (m), perspective only. */
  setCameraRadius(r: number): void {
    lab.camera.radius = r;
  },
  /** Selects actor 0's character and clip (gallery driver). */
  setCharacter(id: string, clip?: string): Promise<void> {
    state.character = id;
    if (clip) {
      state.clip = clip;
    }
    pushUrl();
    return rebuild();
  },
  setRetarget(on: boolean): Promise<void> {
    state.retarget = on;
    pushUrl();
    return rebuild();
  },
  actors: (): readonly Actor[] => actors,
  /** The bench framing of the current stage, for perf-trace `--record` (Loïc's series rules). */
  bench(): Record<string, unknown> {
    const c = lab.camera;
    return {
      mode: c.mode === Camera.ORTHOGRAPHIC_CAMERA ? 'orthographic' : 'perspective',
      px: state.px,
      spacingM: bench?.spacing ?? SPACING_M,
      fits: bench?.fits ?? null,
      viewHeightM: bench?.viewHeightM ?? null,
      elevationDeg: (BENCH_ELEVATION * 180) / Math.PI,
      alpha: c.alpha,
      beta: c.beta,
      radius: c.radius,
      target: [c.target.x, c.target.y, c.target.z],
      render: [lab.engine.getRenderWidth(), lab.engine.getRenderHeight()], // the backbuffer (`?scale=`)
      characters: actors.length,
      models: new Set(actors.map((x) => x.model.id)).size,
      lod: state.lod,
      instanced: state.inst,
    };
  },
  /** M1 clip validation over the whole catalogue (README §10); run by web/scripts/validate-clips.mjs. */
  validate(options: ValidateOptions): ReturnType<typeof validateClips> {
    if (!lib) {
      throw new Error('catalogue not loaded');
    }
    return validateClips(lab.scene, lib, options);
  },
  lab,
  perf,
  perfPanel,
};
(window as unknown as { __avatr: typeof hooks }).__avatr = hooks;

function setStatus(text: string, error = false): void {
  status.textContent = text;
  status.className = error ? 'error' : '';
}

let urlTimer = 0;
// The camera's view-matrix observable can fire before main() has restored the camera from the URL; recording it then
// would overwrite the shared view with the defaults.
let camRestored = false;
function pushUrl(): void {
  const c = lab.camera;
  if (camRestored) {
    state.cam = [c.alpha, c.beta, c.radius, c.target.x, c.target.y, c.target.z];
  }
  clearTimeout(urlTimer);
  urlTimer = window.setTimeout(() => history.replaceState(null, '', serializeState(state, location.search)), 200);
}
lab.camera.onViewMatrixChangedObservable.add(pushUrl);

// The pose core runs after Babylon's animation step and before skinning (README §4.1).
lab.scene.onAfterAnimationsObservable.add(() => {
  if (!animate) {
    (perf.poseMicros as Record<string, number>)['actors'] = 0;
    return;
  }
  const t0 = performance.now();
  const dt = state.paused ? 0 : (lab.engine.getDeltaTime() / 1000) * state.speed;
  if (state.inst && boneRows) {
    batches.beginFrame(lab.camera.getTransformationMatrix());
  }
  instVisible = 0;
  lodCounts.fill(0);
  tierCounts.fill(0);
  tierUpdates = 0;
  vatCount = 0;
  frameNo++;
  const lodView = state.lodT > 0 || TIERS || SHADOW_DIST > 0 ? lodViewNow() : null;
  const scen = SCENARIOS[state.scenario];
  for (let ai = 0; ai < actors.length; ai++) {
    stepActor(actors[ai] as Actor, dt, scen, lodView);
  }
  if (state.inst && boneRows) {
    vatAtlas?.upload();
    batches.endFrame(allTemplates());
    multi?.update(batches);
    uploadMs = boneRows.upload();
  }
  (perf.poseMicros as Record<string, number>)['actors'] = (performance.now() - t0) * 1000;
  (perf.counts as Record<string, number>)['actors'] = actors.length;
});

/**
 * Near-path cost fix 2: with direct skinning nothing in the instance's node graph moves (the skin matrices carry the
 * pose), so every world matrix is computed once and frozen, bounding info stops re-syncing, materials freeze their
 * defines. Culling keeps the bind-pose bounds (fine for in-place clips; the AABB check bounds clip extents at ≤ 1.6×).
 */
function freezeStatic(inst: CharacterInstance): void {
  inst.root.computeWorldMatrix(true);
  inst.root.freezeWorldMatrix();
  for (const n of inst.root.getDescendants(false)) {
    if (n instanceof TransformNode) {
      n.computeWorldMatrix(true);
      n.freezeWorldMatrix();
    }
  }
  for (const m of inst.meshes) {
    m.doNotSyncBoundingInfo = true;
    m.material?.freeze();
  }
}

/** Vertices skinned per frame (D23: vertex throughput binds weak GPUs): active meshes × their (thin) instances. */
/**
 * Triangles drawn in the lit pass last frame (D17: counted = drawn). Babylon's `getActiveIndices()` counts a multi-draw class
 * mesh's whole merged index buffer once, whatever the instance count (it read 2.2 M at N = 750, 1 000 and 2 048 alike on the
 * Mac); the multi-draw meshes' share is replaced by RENDR's own count of what its sub-draws drew.
 */
function drawnTriangles(): number {
  if (!multi) {
    return lab.scene.getActiveIndices() / 3;
  }
  let merged = 0;
  const list = lab.scene.getActiveMeshes();
  for (let i = 0; i < list.length; i++) {
    const m = list.data[i] as Mesh;
    if (isMultiDrawMesh(m)) {
      merged += m.getTotalIndices();
    }
  }
  return (lab.scene.getActiveIndices() - merged) / 3 + multi.lastTriangles;
}

/** Vertices drawn in the lit pass (characters only): thin instances × their mesh, multi-draw meshes by RENDR's count. */
function drawnVertices(): number {
  let v = multi ? multi.lastVertices : 0;
  const list = lab.scene.getActiveMeshes();
  for (let i = 0; i < list.length; i++) {
    const m = list.data[i] as unknown as { getTotalVertices(): number; thinInstanceCount?: number; name: string };
    if (m.name === 'ground' || m.name === 'sky' || isMultiDrawMesh(m as unknown as Mesh)) {
      continue;
    }
    const n = m.thinInstanceCount ?? 0;
    v += m.getTotalVertices() * (n > 0 ? n : 1);
  }
  return v;
}

/** Characters with at least one mesh in Babylon's active list this frame (frustum-culled ones are not). */
function visibleActors(): number {
  const active = new Set<unknown>();
  const list = lab.scene.getActiveMeshes();
  for (let i = 0; i < list.length; i++) {
    active.add(list.data[i]);
  }
  if (state.inst) {
    return instVisible; // our own per-instance culling decides (Babylon sees one box per template mesh)
  }
  let n = 0;
  for (const a of actors) {
    if (a.inst?.meshes.some((m) => active.has(m))) {
      n++;
    }
  }
  return n;
}

/** Neutral region colours (r < 0 = keep the atlas colour), shared. */
const NO_COLOURS = new Float32Array(12).fill(-1);
const vatSample: VatSample = { rowA0: 0, rowA1: 0, tA: 0, rowB0: -1, rowB1: -1, tB: 0, wB: 0, rowH0: -1, rowH1: -1, tH: 0, wH: 0 };

/**
 * One character's frame (pose tiers, VAT, LOD, culling, instance packing). A separate function: the frame loop's
 * closure was too large to stay optimised and its arithmetic allocated heap numbers (26 MB/s at 2 048 characters).
 */
function stepActor(a: Actor, dt: number, scen: Scenario | undefined, lodView: ((a: Actor) => number) | null): void {
  const t0 = a.time;
  a.time += dt;
  // Animation tier: a character skipped this frame keeps its pose and bone row (no mixer, no FK, no row write) and
  // catches up with the accumulated dt on its next update.
  let update = true;
  let adt = dt;
  // Off-screen instanced characters do not animate: their dt accumulates and the next visible frame catches up (the
  // mixer integrates the accumulated dt; events still reach it). Saves the whole pose cost of the culled crowd.
  const offscreen = TIERS !== null && a.tpl !== null && !batches.inFrustum(a.x, 0, a.z, a.model.height * 0.75 * a.scale);
  if (TIERS && lodView) {
    a.tier = selectTier(TIERS, lodView(a), a.tier);
    tierCounts[a.tier] = (tierCounts[a.tier] ?? 0) + 1;
    update = !offscreen && updatesThisFrame(TIERS, a.tier, frameNo, a.row >= 0 ? a.row : 0);
    a.tierAcc += dt;
    if (update) {
      adt = Math.min(a.tierAcc, 1); // a long off-screen spell catches up at most 1 s (phases and springs settle anyway)
      a.tierAcc = 0;
    }
  }
  // VAT tier: promotion / demotion, then baked playback instead of the mixer (no FK, no row write)
  const wantVat = vatAtlas !== null && a.tpl !== null && (VAT_MODE === 'all' || (TIERS !== null && a.tier >= VAT_FROM_TIER));
  const speed = scen ? speedAt(scen, a.time, a.offset) : 0;
  if (wantVat && !a.vatOn) {
    a.vatOn = promoteToVat(a, speed);
  } else if (!wantVat && a.vatOn) {
    a.vatOn = false;
    a.mixer?.syncPhase(a.vat?.phase ?? 0); // the CPU cycle resumes where the baked one was
  }
  if (a.vatOn && a.vat && offscreen) {
    // culled VAT character: clock catch-up only (events still change its state)
    if (scen && !a.twin) {
      const ev1 = eventsBetween(scen, t0, a.time, a.offset); // indexed: for-of allocated an iterator per character per frame
      for (let i1 = 0; i1 < ev1.length; i1++) {
        const e = ev1[i1] as ScenarioEvent;
        a.vat.event(e.name);
      }
    }
    a.vat.update(dt, speed, vatSample);
    vatCount++;
    update = false;
  } else if (a.vatOn && a.vat) {
    vatCount++;
    if (scen && !a.twin) {
      const ev2 = eventsBetween(scen, t0, a.time, a.offset); // indexed: for-of allocated an iterator per character per frame
      for (let i2 = 0; i2 < ev2.length; i2++) {
        const e = ev2[i2] as ScenarioEvent;
        a.vat.event(e.name);
      }
    }
    if (scen) {
      a.vat.update(dt, speed, vatSample);
    } else {
      sampleSingleClip(a, vatSample);
    }
    const v = a.vatArr; // element writes: no per-frame array literal (2 048 characters × 60 fps of garbage)
    v[0] = vatSample.rowA0;
    v[1] = vatSample.rowA1;
    v[2] = vatSample.tA;
    v[3] = vatSample.wB;
    v[4] = vatSample.rowB0;
    v[5] = vatSample.rowB1;
    v[6] = vatSample.tB;
    v[7] = 1;
    v[8] = vatSample.rowH0;
    v[9] = vatSample.rowH1;
    v[10] = vatSample.tH;
    v[11] = vatSample.wH;
    update = false;
  }
  if (update) {
    tierUpdates++;
  }
  if (a.vatOn) {
    // nothing on the CPU: the shader samples the atlas
  } else if (!update) {
    // events still reach the mixer (it applies them on its next update)
    if (a.mixer && scen && !a.twin) {
      const ev3 = eventsBetween(scen, t0, a.time, a.offset); // indexed: for-of allocated an iterator per character per frame
      for (let i3 = 0; i3 < ev3.length; i3++) {
        const e = ev3[i3] as ScenarioEvent;
        a.mixer.event(e.name, e.params);
      }
    }
  } else if (loco && a.mixer && a.inst && a === actors[0]) {
    loco.frame(adt, a.mixer, a.inst.root);
    const p = a.mixer.update(adt);
    loco.measure(p, adt);
    a.pose.copyFrom(p);
  } else if (play && a.mixer && a.inst && a === actors[0]) {
    // play scene: keys → events and locomotion, the mover places the root; then the same mixer + procedural stage
    play.frame(dt, a.mixer, a.inst.root);
    const p = a.mixer.update(adt);
    play.afterUpdate(a.mixer, a.inst.root);
    const t = play.aimTarget();
    if (a.aim) {
      if (t) {
        // world → character frame (root at the mover, turned by yaw about +y)
        const dx = t.x - play.mover.x;
        const dz = t.z - play.mover.z;
        const c = Math.cos(play.mover.yaw);
        const s = Math.sin(play.mover.yaw);
        playLocal[0] = dx * c - dz * s;
        playLocal[1] = t.y - play.mover.y;
        playLocal[2] = dx * s + dz * c;
      }
      a.aim.lookAt(p, t ? playLocal : null, adt);
      if (t) {
        a.aim.pointAt(p, playLocal, 'r');
      }
    }
    a.pose.copyFrom(p);
  } else if (a.mixer && scen) {
    a.mixer.setLocomotion(speedAt(scen, a.time, a.offset), lateralAt(scen, a.time, a.offset));
    if (!a.twin) {
      const ev4 = eventsBetween(scen, t0, a.time, a.offset); // indexed: for-of allocated an iterator per character per frame
      for (let i4 = 0; i4 < ev4.length; i4++) {
        const e = ev4[i4] as ScenarioEvent;
        a.mixer.event(e.name, e.params);
      }
    }
    const p = a.mixer.update(adt);
    if (a.aim && (!TIERS || tierHasProcedural(a.tier))) {
      const lt = loopTime(scen, a.time, a.offset);
      const look = scen.lookAt?.(lt) ?? null;
      a.aim.lookAt(p, look ? [look[0], look[1], look[2]] : null, adt);
      const pa = scen.pointAt?.(lt);
      if (pa) {
        a.aim.pointAt(p, [pa.target[0], pa.target[1], pa.target[2]], pa.side);
      }
    }
    a.pose.copyFrom(p);
  } else {
    a.pose.copyFrom(a.model.rest);
    if (a.bound) {
      sampleClip(a.bound, clipTime(a.time, a.bound.clip.duration, a.loop), a.pose);
    }
  }
  let relink = false;
  if (a.tpls && lodView) {
    const lv = selectLod(a.switches, lodView(a), a.lodCur);
    // a level change re-writes the row even on a skipped frame: each level's skin has its own bone order
    relink = lv !== a.lodCur;
    a.lodCur = lv;
    a.tpl = a.tpls[a.lodCur] ?? a.tpl;
  }
  if (a.tpl && boneRows) {
    // Instanced: cull first (a culled character costs no FK, no row write), then FK into its bone row.
    const tint = LOD_DEBUG && a.tpls ? (LOD_TINTS[a.lodCur] ?? a.tint) : a.tint;
    if (a.vatOn && relink) {
      a.vatOn = promoteToVat(a, scen ? speedAt(scen, a.time, a.offset) : 0, a.vat?.phase ?? 0); // new level: its own bake
    }
    if (!a.vatOn) {
      a.vatArr[7] = 0;
    }
    // monomorphic call: always a colours array, the VAT array (flag 7) and a visibility flag; per-actor values computed once
    const radius = a.model.height * 0.75 * a.scale;
    const visible = TIERS ? !offscreen : batches.inFrustum(a.x, 0, a.z, radius);
    const casts = SHADOW_DIST === 0 || !lodView || lodView(a) <= SHADOW_DIST;
    const receives = !RECV_TIER || !TIERS || a.tier === 0;
    const colours = a.colours ?? NO_COLOURS;
    let kept: boolean;
    if (a.partTpls && multi && PART_IDX) {
      // part swaps on multi-draw: one record, every part an index entry to it
      const rec = visible ? batches.addRecord(a.tpl.assetLocal, a.x, 0, a.z, a.scale, a.row, tint, colours, a.vatArr) : -1;
      kept = rec >= 0;
      if (kept) {
        for (let pi = 0; pi < a.partTpls.length; pi++) {
          batches.addRef(a.partTpls[pi] as ModelTemplate, rec, casts, receives);
        }
      }
    } else {
      // part swaps elsewhere: every part is a full instance sharing the character's bone row and placement
      if (a.partTpls) {
        for (let pi = 1; pi < a.partTpls.length; pi++) {
          batches.add(a.partTpls[pi] as ModelTemplate, a.x, 0, a.z, a.scale, radius, a.row, tint, colours, a.vatArr, visible, casts, receives);
        }
      }
      kept = batches.add(a.tpl, a.x, 0, a.z, a.scale, radius, a.row, tint, colours, a.vatArr, visible, casts, receives);
    }
    if (kept) {
      instVisible++;
      lodCounts[a.lodCur] = (lodCounts[a.lodCur] ?? 0) + 1;
      if ((update || relink) && !a.vatOn) {
        worldMatrices(a.model.topology, a.pose, a.world);
        boneRows.write(a.row, a.world, a.tpl.boneJoint, a.tpl.ibm);
      }
    }
  } else if (a.skin) {
    worldMatrices(a.model.topology, a.pose, a.world);
    a.skin.update(a.world);
  } else if (a.inst) {
    writePose(a.pose, a.inst.nodes);
  }
}
/** Atlas key of a template's skin: levels with the same bone order and IBMs share their bake. */
function vatKeyOf(t: ModelTemplate): string {
  let h = 0;
  for (let i = 0; i < t.boneJoint.length; i++) {
    h = Math.imul(h ^ (t.boneJoint[i] ?? 0), 0x9e3779b1);
  }
  for (let i = 0; i < t.ibm.length; i += 13) {
    h = Math.imul(h ^ Math.round((t.ibm[i] ?? 0) * 1e4), 0x85ebca6b);
  }
  return `${t.id}#${String(h >>> 0)}`;
}

/** Bakes (once) and starts the VAT playback of an actor at locomotion `phase` (default: its mixer's). */
function promoteToVat(a: Actor, speed: number, phase?: number): boolean {
  const t = a.tpl;
  if (!vatAtlas || !t) {
    return false;
  }
  const resolve = roleResolver(a.model);
  const roles: Record<string, VatRole | null> = {};
  for (const r of VAT_ROLES) {
    const ref = resolve(r);
    roles[r] = ref ? { bound: ref.bound, duration: ref.duration, loop: r !== 'hit' && r !== 'death' } : null;
  }
  if (a.bound) {
    roles['clip'] = { bound: a.bound, duration: a.bound.clip.duration, loop: a.loop }; // single-clip mode (parity checks)
  }
  const hit = resolve('hit');
  if (VAT_HIT && hit) {
    roles['hitAdd'] = { bound: hit.bound, duration: hit.duration, loop: false, additiveMask: reactMaskPerBone(t) };
  }
  const key = vatKeyOf(t) + (a.bound ? `|${a.clip}` : '') + (VAT_HIT ? '|hitAdd' : '');
  const clips = vatAtlas.ensure(key, t, roles);
  if (!clips) {
    return false; // atlas full: the character stays on the CPU path
  }
  const walk = resolve('walk');
  const run = resolve('run');
  const k = a.model.height / 2.3;
  a.vat = new VatPlayer(clips, walk?.naturalSpeed || 1.5 * k, run?.naturalSpeed || 4.0 * k, VAT_HIT);
  a.vat.start(speed, phase ?? a.mixer?.phase ?? 0);
  a.vatKey = key;
  return true;
}

/** The CPU mixer's 'react' mask (torso, head, half shoulders, never the hands) per bone slot of a template. */
function reactMaskPerBone(t: ModelTemplate): Float32Array {
  const w = new Float32Array(t.boneJoint.length);
  for (let s = 0; s < t.boneJoint.length; s++) {
    const j = t.boneJoint[s] ?? -1;
    w[s] = j >= 0 ? (REACT_MASK[t.joints.names[j] ?? ''] ?? 0) : 0;
  }
  return w;
}

/** Single-clip mode on the VAT tier: the baked `clip` at the actor's clock (parity with the CPU path at the same time). */
function sampleSingleClip(a: Actor, out: VatSample): void {
  const c = vatAtlas ? vatClipOf(a.vatKey, 'clip') : null;
  out.wB = 0;
  out.rowB0 = out.rowB1 = -1;
  out.tB = 0;
  if (!c) {
    out.rowA0 = out.rowA1 = 0;
    out.tA = 0;
    return;
  }
  const n = c.frames;
  let x = c.duration > 0 ? (clipTime(a.time, c.duration, c.loop) / c.duration) * (c.loop ? n : n - 1) : 0;
  x = c.loop ? ((x % n) + n) % n : Math.min(Math.max(0, x), n - 1);
  const i = Math.floor(x);
  out.rowA0 = c.base + i;
  out.rowA1 = c.base + (c.loop ? (i + 1) % n : Math.min(i + 1, n - 1));
  out.tA = x - i;
}

function vatClipOf(key: string, role: string): VatClip | null {
  return vatAtlas?.clipsOf(key)?.[role] ?? null;
}

/** Part templates of a donor character (lod0, unmerged, split by ASSET part_slots), built once. */
function donorParts(l: AssetLibrary, rows: BoneRows, id: string): Promise<Map<string, ModelTemplate> | null> {
  let p = partTemplates.get(id);
  if (!p) {
    p = (async () => {
      const d = await l.descriptor(id);
      if (d.rig?.name !== 'medium' || !d.part_slots) {
        return null; // Large rig and slot-less assets do not swap (IBMs differ, §2)
      }
      const t = await buildTemplate(lab.scene, l, id, rows, state.shadows ? lab.shadows : null, 0, false);
      // A part indexes the character's bone row by ITS skin slots, and KayKit characters order their skin slots
      // differently (measured: every donor's order differed from the first one's). Every donor is remapped to ONE
      // canonical skin (the first built): its dynBones rewritten to the reference's slots, its skeleton data replaced by
      // the reference's, after checking the IBMs per joint (1e-3) and the asset-local matrix. Without this the parts of
      // other donors bound the wrong bones.
      const ref = skinReference ?? (skinReference = t);
      const canon = toReferenceSkin(ref, t);
      if (!canon) {
        console.warn(`part swaps: ${id} skips (joints / IBMs / asset-local differ from ${ref.id})`);
        for (const m of t.meshes) {
          m.dispose(false, true);
        }
        return null;
      }
      // parts no assembly uses are never tracked by the batches: hidden from the start (else they drew at the origin)
      for (const m of t.meshes) {
        m.thinInstanceCount = 0;
        m.isVisible = false;
      }
      return splitParts(canon, d.part_slots);
    })();
    partTemplates.set(id, p);
  }
  return p;
}

let skinReference: ModelTemplate | null = null;

/**
 * `t` expressed in the reference's skin: per donor slot s, the reference slot of the same joint (by name); the IBMs must
 * match per joint (1e-3, ASSET's tolerance) and the asset-local matrix too (one placement per assembled character).
 * Rewrites the meshes' `dynBones` in place and returns `t` with the reference's skeleton data; null when they differ.
 */
function toReferenceSkin(ref: ModelTemplate, t: ModelTemplate): ModelTemplate | null {
  if (ref === t) {
    return t;
  }
  for (let i = 0; i < 16; i++) {
    if (Math.abs((ref.assetLocal[i] ?? 0) - (t.assetLocal[i] ?? 0)) > 1e-4) {
      return null;
    }
  }
  const refSlot = new Map<string, number>();
  for (let k = 0; k < ref.boneJoint.length; k++) {
    refSlot.set(ref.joints.names[ref.boneJoint[k] ?? -1] ?? '', k);
  }
  const perm = new Int16Array(t.boneJoint.length);
  for (let s2 = 0; s2 < t.boneJoint.length; s2++) {
    const k = refSlot.get(t.joints.names[t.boneJoint[s2] ?? -1] ?? '');
    if (k === undefined) {
      return null;
    }
    for (let i = 0; i < 16; i++) {
      if (Math.abs((t.ibm[s2 * 16 + i] ?? 0) - (ref.ibm[k * 16 + i] ?? 0)) > 1e-3) {
        return null;
      }
    }
    perm[s2] = k;
  }
  for (const m of t.meshes) {
    const b = m.getVerticesData('dynBones');
    if (!b) {
      return null;
    }
    const out = new Float32Array(b.length);
    for (let i = 0; i < b.length; i++) {
      out[i] = perm[Math.round(b[i] ?? 0)] ?? 0;
    }
    m.setVerticesData('dynBones', out, false, 4);
  }
  return { ...t, rig: ref.rig, joints: ref.joints, topology: ref.topology, rest: ref.rest, restMap: ref.restMap, boneJoint: ref.boneJoint, ibm: ref.ibm };
}

/** One assembled character: per slot group, a seeded random Medium donor (deterministic per actor index). */
async function assembleParts(l: AssetLibrary, rows: BoneRows, i: number): Promise<ModelTemplate[] | null> {
  const donors = (await Promise.all(l.characters.map(async (id) => ((await donorParts(l, rows, id)) ? id : null)))).filter((x): x is string => x !== null);
  if (donors.length === 0) {
    return null;
  }
  const out: ModelTemplate[] = [];
  const key: string[] = [];
  for (let g = 0; g < PART_SLOTS.length; g++) {
    const id = donors[Math.floor(phase(i * 13 + g * 101 + 7) * donors.length)] as string;
    const parts = await donorParts(l, rows, id);
    key.push(id);
    for (const slot of PART_SLOTS[g] as readonly string[]) {
      const t = parts?.get(slot);
      if (t) {
        out.push(t);
      }
    }
  }
  combos.add(key.join('|'));
  partCombos = combos.size;
  return out.length ? out : null;
}
const combos = new Set<string>();

/** Every template the current actors may draw this frame (all levels with per-instance LOD). */
function allTemplates(): Set<ModelTemplate> {
  const s = new Set<ModelTemplate>();
  for (const a of actors) {
    for (const t of a.partTpls ?? a.tpls ?? (a.tpl ? [a.tpl] : [])) {
      s.add(t);
    }
  }
  return s;
}

/** Pixels-per-metre-at-1-m of the current view (the factor the switch distances are built with). */
function lodFactor(): number {
  return pixelsPerMetreAtOneMetre(lab.camera.fov, layoutHeight());
}

/** Level switch distances (m) for a model at the lab's threshold t: `error_m × f / t` (ASSET `render.lods`). */
async function lodSwitches(l: AssetLibrary, id: string): Promise<number[]> {
  const lods = ((await l.descriptor(id)).render.lods ?? []).filter((x) => x.kind !== 'impostor');
  const f = lodFactor();
  return lods.length ? lods.map((x) => (x.error_m * f) / state.lodT) : [0];
}

/**
 * The LOD distance of an actor this frame: the camera distance in perspective, the equivalent distance of the pixel
 * density in orthographic (so the bench's `px` bands select levels like a perspective camera would).
 */
function lodViewNow(): (a: Actor) => number {
  const cam = lab.camera;
  if (cam.mode === Camera.ORTHOGRAPHIC_CAMERA) {
    const span = (cam.orthoTop ?? 1) - (cam.orthoBottom ?? -1);
    const d = orthographicLodDistance(lodFactor(), layoutHeight() / span);
    return () => d;
  }
  const p = cam.globalPosition;
  return (a) => Math.hypot(a.x - p.x, a.model.height * 0.5 - p.y, a.z - p.z);
}

/** Projected height (px) of a character standing at the camera target: the series' screen-size band (LOD). */
function projectedHeightPx(): number {
  const h = actors[0]?.model.height ?? 2;
  const cam = lab.camera;
  if (cam.mode === Camera.ORTHOGRAPHIC_CAMERA) {
    const span = (cam.orthoTop ?? 1) - (cam.orthoBottom ?? -1);
    return ((h * Math.cos(BENCH_ELEVATION)) / span) * layoutHeight();
  }
  const dist = Math.max(0.01, cam.radius);
  const viewH = layoutHeight();
  return (h / (2 * dist * Math.tan(cam.fov / 2))) * viewH;
}

function isLoop(name: string): boolean {
  // M1 guess; the clip analyser (README §4.7) decides from the data in M2.
  return !/_Pose$|^T-Pose$/.test(name) && !/Death|Jump_Start|Jump_Land|_StandUp|_Down$/.test(name);
}

/**
 * Gallery weapon kit per character: the Adventurers' own weapons, Mystery Monthly / Skeletons props where the character
 * has a signature one, a generic sword + shield otherwise; `_large` variants for Rig_Large. Right hand = `handslot.r`.
 */
const WEAPON_KITS: Readonly<Record<string, readonly (readonly [string, string])[]>> = {
  'kk.adv.knight': [['handslot.r', 'kk.adv.sword_1handed'], ['handslot.l', 'kk.adv.shield_badge']],
  'kk.adv.barbarian': [['handslot.r', 'kk.adv.axe_2handed']],
  'kk.adv.barbarian_large': [['handslot.r', 'kk.adv.axe_2handed_large'], ['handslot.l', 'kk.adv.shield_round_barbarian_large']],
  'kk.adv.mage': [['handslot.r', 'kk.adv.staff'], ['handslot.l', 'kk.adv.spellbook_open']],
  'kk.adv.druid': [['handslot.r', 'kk.adv.druid_staff']],
  'kk.adv.engineer': [['handslot.r', 'kk.adv.engineer_wrench']],
  'kk.adv.ranger': [['handslot.l', 'kk.adv.bow_withstring']],
  'kk.adv.rogue': [['handslot.r', 'kk.adv.dagger'], ['handslot.l', 'kk.adv.dagger']],
  'kk.adv.rogue_hooded': [['handslot.r', 'kk.adv.crossbow_1handed']],
  'kk.skeletons.skeleton_warrior': [['handslot.r', 'kk.skeletons.skeleton_blade'], ['handslot.l', 'kk.skeletons.skeleton_shield_small_a']],
  'kk.skeletons.skeleton_mage': [['handslot.r', 'kk.skeletons.skeleton_staff']],
  'kk.skeletons.skeleton_rogue': [['handslot.r', 'kk.skeletons.skeleton_dagger'], ['handslot.l', 'kk.skeletons.skeleton_crossbow']],
  'kk.skeletons.skeleton_minion': [['handslot.r', 'kk.skeletons.skeleton_axe']],
  'kk.skeletons.skeleton_golem': [['handslot.r', 'kk.skeletons.skeleton_golem_axe_large']],
  'kk.skeletons.necromancer': [['handslot.r', 'kk.skeletons.skeleton_scythe']],
  'kk.mm4.ninja': [['handslot.r', 'kk.mm4.ninja_katana']],
  'kk.mm4.paladin': [['handslot.r', 'kk.mm4.paladin_hammer'], ['handslot.l', 'kk.mm4.paladin_shield']],
  'kk.mm4.paladin_with_helmet': [['handslot.r', 'kk.mm4.paladin_hammer'], ['handslot.l', 'kk.mm4.paladin_shield']],
  'kk.mm4.clown': [['handslot.r', 'kk.mm4.clown_hammer']],
  'kk.mm4.orcraider': [['handslot.r', 'kk.mm4.orc_axe_gltf']],
  'kk.mm4.spaceranger': [['handslot.r', 'kk.mm4.spaceranger_rifle']],
  'kk.mm5.blackknight': [['handslot.r', 'kk.mm5.blackknight_sword_large'], ['handslot.l', 'kk.mm5.blackknight_shield_large']],
  'kk.mm5.caveman': [['handslot.r', 'kk.mm5.caveman_club']],
  'kk.mm5.frostgolem': [['handslot.r', 'kk.mm5.frostgolem_axe_large']],
  'kk.mm5.tiefling': [['handslot.r', 'kk.mm5.tiefling_sword']],
  'kk.mm5.vampire': [['handslot.r', 'kk.mm5.vampire_sword']],
  'kk.mm5.witch': [['handslot.r', 'kk.mm5.broom']],
  'kk.mm6.4gtn': [['handslot.r', 'kk.mm6.4gtn_katana']],
  'kk.mm6.avianswordsman': [['handslot.r', 'kk.mm6.avianswordsman_sword']],
  'kk.mm6.cleric': [['handslot.r', 'kk.mm6.cleric_mace'], ['handslot.l', 'kk.mm6.cleric_shield']],
  'kk.mm6.hoarder': [['handslot.r', 'kk.mm6.hoarder_sword']],
  'kk.mm6.lorekeeper': [['handslot.r', 'kk.mm6.lorekeeper_staff'], ['handslot.l', 'kk.mm6.lorekeeper_tome']],
  'kk.mm6.magicalgirl': [['handslot.r', 'kk.mm6.magicalgirl_wand']],
  'kk.mm6.marksman': [['handslot.r', 'kk.mm6.marksman_rifle']],
  'kk.mm6.monstrosity': [['handslot.r', 'kk.mm6.monstrosity_pitchfork_large'], ['handslot.l', 'kk.mm6.monstrosity_barndoorshield_large']],
  'kk.mm6.orcbrute': [['handslot.r', 'kk.mm6.orc_axe_large']],
  'kk.mm6.plantwarrior': [['handslot.r', 'kk.mm6.plantwarrior_spear'], ['handslot.l', 'kk.mm6.plantwarrior_shield']],
  'kk.mm6.toysoldier': [['handslot.r', 'kk.mm6.toysoldier_rifle']],
};

function weaponKit(id: string, rig: RigName): readonly (readonly [string, string])[] {
  return WEAPON_KITS[id] ?? (rig === 'large'
    ? [['handslot.r', 'kk.adv.axe_1handed_large']]
    : [['handslot.r', 'kk.weapons.sword_a'], ['handslot.l', 'kk.weapons.shield_a']]);
}

/** Socket check kit: one weapon per sheath socket, each on the character's published socket (scaled like in hand). */
const SHEATH_KIT: readonly string[] = ['kk.proto.gun_rifle', 'kk.mm6.hoarder_sword', 'kk.mm4.ninja_katana'];
async function sheathKit(l: AssetLibrary, inst: CharacterInstance, shadows: typeof lab.shadows | null): Promise<Attachment[]> {
  const sockets = (await l.descriptor(inst.id)).sockets;
  const out: Attachment[] = [];
  const used = new Set<string>();
  for (const prop of SHEATH_KIT) {
    const w = (await l.descriptor(prop)).weapon;
    // the katana goes to the left hip when the sword has taken the right one (both are main-hand 1h: hip.r)
    let name: string = w?.sheath ?? '';
    if (used.has(name) && name === 'hip.r') {
      name = 'hip.l';
    }
    const s = sockets?.[name];
    if (!s || used.has(name)) {
      continue;
    }
    used.add(name);
    // on a hip, the weapon's own sheath rotation (ASSET revision 29: tip above the ground) composes after the socket's
    const rot = name.startsWith('hip') && w?.sheath_rot ? qmul([...s.rot], [...w.sheath_rot]) : s.rot;
    const att = await attachPropAt(lab.scene, l, inst, prop, s.joint, s.pos, rot, heldScale(w, inst.rig), shadows);
    if (att) {
      out.push(att);
    }
  }
  return out;
}

const MARK_COLOURS: Readonly<Record<string, Color3>> = {
  head_top: new Color3(1, 0.85, 0.1),
  chest: new Color3(1, 0.2, 0.8),
  feet: new Color3(0.1, 0.9, 1),
  overhead: new Color3(1, 1, 1),
};

/** Socket markers: a sphere and its local axes at each named socket, parented to the socket's joint (follows the pose). */
async function socketMarks(l: AssetLibrary, inst: CharacterInstance, names: readonly string[]): Promise<Attachment[]> {
  const sockets = (await l.descriptor(inst.id)).sockets;
  const out: Attachment[] = [];
  const unlit = (c: Color3, name: string): StandardMaterial => {
    const m = new StandardMaterial(name, lab.scene);
    m.disableLighting = true;
    m.emissiveColor = c;
    return m;
  };
  for (const name of names) {
    const s = sockets?.[name];
    const j = s ? inst.joints.index.get(s.joint) : undefined;
    const node = j === undefined ? undefined : inst.nodes[j];
    if (!s || !node) {
      console.warn(`socket ${name}: ${s ? `joint ${s.joint} missing` : 'not published'} on ${inst.id}`);
      continue;
    }
    const root = new TransformNode(`socket:${name}@${inst.id}`, lab.scene);
    root.parent = node;
    root.position.set(s.pos[0], s.pos[1], s.pos[2]);
    root.rotationQuaternion = new Quaternion(s.rot[0], s.rot[1], s.rot[2], s.rot[3]);
    const sphere = MeshBuilder.CreateSphere(`${root.name}:s`, { diameter: 0.07 }, lab.scene);
    sphere.material = unlit(MARK_COLOURS[name] ?? new Color3(1, 1, 1), `${root.name}:m`);
    sphere.parent = root;
    const axes: Mesh[] = [sphere];
    for (const [k, c] of [[0, new Color3(1, 0, 0)], [1, new Color3(0, 1, 0)], [2, new Color3(0, 0.3, 1)]] as const) {
      const ax = MeshBuilder.CreateBox(`${root.name}:a${String(k)}`, { width: k === 0 ? 0.14 : 0.012, height: k === 1 ? 0.14 : 0.012, depth: k === 2 ? 0.14 : 0.012 }, lab.scene);
      ax.position.set(k === 0 ? 0.07 : 0, k === 1 ? 0.07 : 0, k === 2 ? 0.07 : 0);
      ax.material = unlit(c, `${root.name}:am${String(k)}`);
      ax.parent = root;
      axes.push(ax);
    }
    for (const m of axes) {
      m.renderingGroupId = 1; // over the character: a chest socket sits at or inside the surface
      m.isPickable = false;
    }
    out.push({
      id: `socket:${name}`,
      joint: s.joint,
      root,
      dispose() {
        root.dispose(false, true);
      },
    });
  }
  return out;
}

/** Grip check (`?weapon=`): the one prop, in the hand its published `weapon` block names (off → left, else right). */
async function gripKit(l: AssetLibrary, prop: string): Promise<readonly (readonly [string, string])[]> {
  const w = (await l.descriptor(prop)).weapon;
  return [[w?.hand === 'off' ? 'handslot.l' : 'handslot.r', prop]];
}

/** Seeded per-character customisation (scale 0.85–1.15, a tint) when `custom` is on; neutral otherwise. */
function customisation(i: number): { scale: number; tint: Float32Array; colours: Float32Array | null } {
  if (!state.custom) {
    return { scale: 1, tint: new Float32Array([1, 1, 1]), colours: null };
  }
  const h = (k: number): number => phase(i * 7 + k);
  const lin = (c: number): number => (c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4);
  // Region colours, sRGB picks converted to linear: skin along a warm ramp, hair / shirt / pants from seeded hues.
  const hue = (t: number, s: number, l: number): number[] => {
    const f = (n: number): number => {
      const k = (n + t * 12) % 12;
      return l - s * Math.min(l, 1 - l) * Math.max(-1, Math.min(k - 3, 9 - k, 1));
    };
    return [f(0), f(8), f(4)];
  };
  const skinT = h(5);
  const skin = [0.98 - 0.55 * skinT, 0.8 - 0.5 * skinT, 0.66 - 0.45 * skinT];
  const cols = [...skin, ...hue(h(6), 0.5, 0.35), ...hue(h(7), 0.65, 0.5), ...hue(h(8), 0.45, 0.4)];
  // The tint stays neutral when regions are remapped: the two would compound. Characters without a region table get
  // only the tint path (whole-body multiplier), so variety still shows on them.
  return {
    scale: 0.85 + 0.3 * h(1),
    tint: new Float32Array([0.8 + 0.2 * h(2), 0.8 + 0.2 * h(3), 0.8 + 0.2 * h(4)]),
    colours: Float32Array.from(cols.map(lin)),
  };
}

/** Deterministic per-actor phase in [0, 1): the series is reproducible. */
function phase(i: number): number {
  let h = (i + 1) * 0x9e3779b1;
  h ^= h >>> 16;
  h = Math.imul(h, 0x85ebca6b);
  h ^= h >>> 13;
  return (h >>> 0) / 2 ** 32;
}

/**
 * Role clips for the mixer, per rig: the first ROLE_CLIPS name the rig has; Rig_Large falls back to the Medium clip
 * through the translation-delta retarget (cross-rig, README §4.5) and records it, so the M2 grade can list them.
 */
const roleClips = new Map<RigName, Map<string, { clip: Clip; rest: RestMap; crossRig: boolean; speed: number; mannequin: RestMap | null; displacement: readonly (readonly [number, number, number])[] | null; cancel: number | undefined }>>();
/** Rest maps of the rigs' mannequins: ASSET publishes clip speeds at mannequin size (scaled to a character by the hips ratio). */
const mannequinRest = new Map<RigName, RestMap>();
const MANNEQUIN: Readonly<Record<RigName, string>> = { medium: 'kk.anim.mannequin_medium', large: 'kk.anim.mannequin_large' };

async function preloadRoles(l: AssetLibrary): Promise<void> {
  for (const rig of ['medium', 'large'] as const) {
    if (roleClips.has(rig)) {
      continue;
    }
    for (const r of ['medium', 'large'] as const) {
      if (!mannequinRest.has(r) && l.catalogue.has(MANNEQUIN[r])) {
        const m = await loadCharacter(lab.scene, l, MANNEQUIN[r], { shadows: null, merge: false });
        mannequinRest.set(r, m.restMap);
        m.dispose();
      }
    }
    const map = new Map<string, { clip: Clip; rest: RestMap; crossRig: boolean; speed: number; mannequin: RestMap | null; displacement: readonly (readonly [number, number, number])[] | null; cancel: number | undefined }>();
    for (const [role, names] of Object.entries(ROLE_CLIPS)) {
      let found = false;
      for (const r of rig === 'large' ? (['large', 'medium'] as const) : (['medium'] as const)) {
        const name = names.find((n) => l.clips.get(r)?.has(n));
        if (name) {
          const { clip, rest } = await l.clip(lab.scene, r, name);
          const speed = l.clips.get(r)?.get(name)?.naturalSpeed ?? 0;
          const displacement = l.clips.get(r)?.get(name)?.displacement ?? null;
          map.set(role, { clip, rest, crossRig: r !== rig, speed, mannequin: mannequinRest.get(r) ?? null, displacement, cancel: l.clips.get(r)?.get(name)?.cancel });
          found = true;
          break;
        }
      }
      if (!found) {
        console.warn(`no clip for role '${role}' on rig ${rig}`);
      }
    }
    roleClips.set(rig, map);
  }
}

/** A mixer for one character: role clips retargeted to its rest (cached per model). */
const resolverCache = new Map<string, Map<string, ClipRef | null>>();
const LOCO_ROLES: ReadonlySet<string> = new Set(['walk', 'run', 'walk_back', 'strafe_l', 'strafe_r']);

function roleResolver(model: ActorModel): (role: string) => ClipRef | null {
  let cache = resolverCache.get(model.id);
  if (!cache) {
    cache = new Map();
    resolverCache.set(model.id, cache);
  }
  const c = cache;
  const resolve = (role: string): ClipRef | null => {
    if (c.has(role)) {
      return c.get(role) ?? null;
    }
    const src = roleClips.get(model.rig)?.get(role);
    let ref: ClipRef | null = null;
    if (src) {
      const bound = bindClip(retargetClip(src.clip, src.rest, model.restMap), model.joints);
      // Cycle roles carry ASSET's published speed (revision 26, AVATR's clip analysis), measured on the source rig's
      // mannequin: scaled to this character by the hips ratio, like the clip's translations (README §4.5).
      const naturalSpeed = LOCO_ROLES.has(role) && src.speed > 0 && src.mannequin ? src.speed * rigRatio(src.mannequin, model.restMap) : 0;
      // moving one-shots: the published hips travel, scaled to this character like the speeds (flat [phase, dx, dz]…)
      let displacement: Float32Array | undefined;
      if (src.displacement && src.mannequin) {
        const k = rigRatio(src.mannequin, model.restMap);
        displacement = new Float32Array(src.displacement.length * 3);
        src.displacement.forEach(([ph, dx, dz], i) => {
          displacement?.set([ph, dx * k, dz * k], i * 3);
        });
      }
      ref = { bound, duration: src.clip.duration, naturalSpeed, ...(displacement ? { displacement } : {}), ...(src.cancel !== undefined ? { cancel: src.cancel } : {}) };
    }
    c.set(role, ref);
    return ref;
  };
  return resolve;
}

function makeMixer(model: ActorModel): Mixer {
  const resolve = roleResolver(model);
  // Fallbacks only, for a rig whose cycle clip has no measurable gait: the measured natural speeds win.
  const k = model.height / 2.3;
  const m = new Mixer(model.joints, model.rest, resolve, { walkSpeed: 1.5 * k, runSpeed: 4.0 * k });
  m.topology = model.topology; // orientation warp
  return m;
}

async function bindActor(a: Actor, name: string): Promise<boolean> {
  const l = lib;
  if (!l || !l.clips.get(a.model.rig)?.has(name)) {
    a.bound = null;
    return false;
  }
  const { clip, rest } = await l.clip(lab.scene, a.model.rig, name);
  const played = state.retarget ? retargetClip(clip, rest, a.model.restMap) : clip;
  a.bound = bindClip(played, a.model.joints);
  a.clip = name;
  a.loop = isLoop(name);
  return true;
}

/** (Re)builds the stage: actor 0 = selected character + clip, then `count − 1` others cycling through the catalogue. */
async function rebuild(): Promise<void> {
  const l = lib;
  if (!l) {
    return;
  }
  const gen = ++generation;
  ready = false;
  (window as unknown as { __perfReady: boolean }).__perfReady = false;
  for (const a of actors) {
    a.attachments.forEach((x) => x.dispose());
    a.inst?.dispose();
  }
  actors = [];
  if (state.inst) {
    boneRows?.texture.dispose();
    boneRows = new BoneRows(lab.scene, Math.max(1, state.count * (state.twin ? 2 : 1)));
    boneRows.regionDebug = state.regions.includes('debug');
    if (state.regions.includes('proposal') && lib && !lib.regionProposals) {
      // scripts/region-proposals.py → public/region-proposals.json (labelling only; ASSET's published regions win)
      const r = await fetch('/region-proposals.json');
      lib.regionProposals = r.ok ? ((await r.json()) as { characters: NonNullable<AssetLibrary['regionProposals']> }).characters : null;
    }
    // Templates hold a plugin bound to the old texture: rebuild them with the new one.
    for (const p of templates.values()) {
      void p.then((t) => t.meshes.forEach((m) => m.dispose(false, true)));
    }
    templates.clear();
    resetSharedMaterials(); // they hold the old BoneRows (see resetSharedMaterials)
    for (const p of partTemplates.values()) {
      void p.then((m) => m?.forEach((t) => t.meshes.forEach((x) => x.dispose(false, true))));
    }
    partTemplates.clear();
    combos.clear();
    skinReference = null;
  }
  const n = state.count;
  // Variety ladder: `models` distinct ids (the selected one first), cycled over the N characters.
  const pool = [state.character, ...l.characters.filter((c) => c !== state.character)];
  const distinct = state.models > 0 ? pool.slice(0, state.models) : pool;
  const base = Array.from({ length: n }, (_, i) => distinct[i % distinct.length] ?? state.character);
  // Twins (recordings): each character's event-free twin stands right beside it, same model and clock.
  const ids = state.twin ? base.flatMap((id) => [id, id]) : base;
  const side = Math.ceil(Math.sqrt(ids.length));
  // A single character is framed on its own height (gallery: Rig_Large characters are 3.8–4.7 m, the band reference 2.3).
  const soloH = n === 1 ? (() => { const b = l.catalogue.get(state.character).bounds; return b ? b[1][1] - b[0][1] : BENCH_REF_HEIGHT_M; })() : BENCH_REF_HEIGHT_M;
  bench = state.px > 0 ? benchFrame(ids.length, (state.px * BENCH_REF_HEIGHT_M) / Math.max(BENCH_REF_HEIGHT_M, soloH)) : null;
  const spacing = bench?.spacing ?? SPACING_M;
  setStatus(`loading ${String(n)} characters…`);
  const rowsTex = boneRows;
  if (SCENARIOS[state.scenario] || PLAY || LOCO) {
    await preloadRoles(l);
  }
  const buildOne = async (id: string, i: number): Promise<Actor> => {
    {
      let gx = ((i % side) - (side - 1) / 2) * spacing;
      let gz = (Math.floor(i / side) - (side - 1) / 2) * spacing;
      if (STREET > 0) {
        // perspective street (M3): character 0 (the hero) 4 m ahead of the camera, the crowd spread evenly in depth up to
        // STREET metres, laterally within 80 % of the view's half-width at that depth (every character in view)
        // uniform density per AREA over the visible part of a 24 m wide street (rejection sampling, deterministic)
        if (i === 0) {
          gz = 4;
          gx = 0;
        } else {
          for (let tr = 0; tr < 64; tr++) {
            gz = 4 + (STREET - 4) * phase(i * 131 + tr * 7 + 17);
            gx = (phase(i * 97 + tr * 11 + 29) * 2 - 1) * 12;
            if (Math.abs(gx) <= (gz - STREET_CAM_Z) * STREET_TAN_HALF_H * 0.8) {
              break;
            }
          }
        }
      }
      let a: Actor;
      let partTpls: ModelTemplate[] | null = null;
      if (PARTS && state.inst && rowsTex) {
        partTpls = await assembleParts(l, rowsTex, i);
      }
      if (state.inst && rowsTex) {
        const levels = state.lodT > 0 ? [0, 1, 2] : [state.lod];
        // part swaps: the assembly replaces the character's own template (built, it would draw unhidden)
        const tpls = partTpls ? [] : await Promise.all(
          levels.map((lv) => {
            const key = `${id}@${String(lv)}${USE_ARRAYS ? '|arrays' : ''}`;
            let p = templates.get(key);
            if (!p) {
              p = buildTemplate(lab.scene, l, id, rowsTex, state.shadows ? lab.shadows : null, lv);
              templates.set(key, p);
            }
            return p;
          }),
        );
        const tpl = partTpls?.[0] ?? (tpls[0] as ModelTemplate);
        const switches = state.lodT > 0 ? await lodSwitches(l, id) : [0];
        const nj = tpl.joints.names.length;
        const custom = customisation(state.twin ? i >> 1 : i);
        a = { model: tpl, inst: null, tpl, tpls: state.lodT > 0 && !partTpls ? tpls : null, switches, lodCur: 0, tier: 0, tierAcc: 0, vat: null, vatOn: false, vatKey: '', vatArr: new Float32Array(12), partTpls, row: i, x: gx, z: gz, scale: custom.scale, tint: custom.tint, colours: custom.colours, attachments: [], mixer: null, aim: null, twin: state.twin && i % 2 === 1, offset: phase((state.twin ? i >> 1 : i) + 101) * 4, pose: new Pose(nj), bound: null, clip: '', loop: true, time: 0, world: new Float32Array(nj * 16), skin: null };
      } else {
        const inst = await loadCharacter(lab.scene, l, id, { shadows: state.shadows ? lab.shadows : null, merge: state.merge, lod: state.lod });
        inst.root.position.set(gx, 0, gz);
        if (state.freeze && state.direct) {
          freezeStatic(inst);
        }
        const nj = inst.joints.names.length;
        a = { model: inst, inst, tpl: null, tpls: null, switches: [0], lodCur: 0, tier: 0, tierAcc: 0, vat: null, vatOn: false, vatKey: '', vatArr: new Float32Array(12), partTpls: null, row: -1, x: gx, z: gz, scale: 1, tint: new Float32Array([1, 1, 1]), colours: null, attachments: [], mixer: null, aim: null, twin: state.twin && i % 2 === 1, offset: phase((state.twin ? i >> 1 : i) + 101) * 4, pose: new Pose(nj), bound: null, clip: '', loop: true, time: 0, world: new Float32Array(nj * 16), skin: null };
        if (state.direct) {
          worldMatrices(inst.topology, inst.rest, a.world);
          a.skin = new DirectSkin(inst.skeletons, inst.joints, a.world);
        } else if (SOCKET_MARKS.length > 0) {
          a.attachments.push(...(await socketMarks(l, inst, SOCKET_MARKS)));
        } else if (state.weapons) {
          if (state.sheath) {
            a.attachments.push(...(await sheathKit(l, inst, state.shadows ? lab.shadows : null)));
          }
          for (const [joint, prop] of state.sheath ? [] : state.weapon ? await gripKit(l, state.weapon) : weaponKit(id, inst.rig)) {
            if (l.catalogue.has(prop)) {
              const att = await attachProp(lab.scene, l, inst, prop, joint, state.shadows ? lab.shadows : null);
              if (att) {
                a.attachments.push(att);
              }
            }
          }
        }
      }
      if (SCENARIOS[state.scenario] || ((PLAY || LOCO) && i === 0)) {
        a.mixer = makeMixer(a.model);
        a.aim = new Aim(a.model.topology, undefined, a.model.rest);
        return a;
      }
      const pool = CROWD_CLIPS[a.model.rig];
      const name = i === 0 ? state.clip : (pool[i % pool.length] ?? 'Idle_A');
      await bindActor(a, name);
      a.time = i === 0 ? 0 : phase(i) * (a.bound?.clip.duration ?? 1);
      return a;
    }
  };
  // Deterministic build: every asset is fetched and parsed concurrently first (network and decode stay parallel), then the
  // actors are built one after another in actor order, so every Babylon object (template meshes, shared class materials)
  // is created in the same order on every load. A concurrent build made the scene depend on which GLB finished first (the
  // flaky reference images: shared-material state and draw order of coplanar parts changed per load).
  // `?concurrent=1` restores the old concurrent build (determinism checks: it must differ only in load time).
  const t0 = performance.now();
  const built: Actor[] = [];
  if (CONCURRENT_BUILD) {
    built.push(...(await Promise.all(ids.map((id, i) => buildOne(id, i)))));
  } else {
    const distinct = [...new Set(ids)];
    await Promise.all(distinct.flatMap((id) => [l.container(lab.scene, id), l.regions(id), l.descriptor(id)]));
    for (let i = 0; i < ids.length; i++) {
      built.push(await buildOne(ids[i] as string, i));
    }
  }
  lastBuildMs = performance.now() - t0;
  if (gen !== generation) {
    for (const a of built) {
      a.inst?.dispose();
    }
    return; // superseded
  }
  actors = built;
  if (state.inst) {
    // every level's template can hold all the instances of its model (an instance may switch level on any frame)
    const perTemplate = new Map<ModelTemplate, number>();
    for (const a of actors) {
      for (const t of a.partTpls ?? a.tpls ?? (a.tpl ? [a.tpl] : [])) {
        perTemplate.set(t, (perTemplate.get(t) ?? 0) + 1);
      }
    }
    for (const [t, k] of perTemplate) {
      batches.reserve(t, k);
    }
    batches.reserveRecords(actors.filter((a) => a.partTpls !== null).length);
    const half = STREET > 0 ? STREET + 6 : (side * spacing) / 2 + 3;
    batches.setCrowdBounds(perTemplate.keys(), new Vector3(-half, 0, -half), new Vector3(half, 6, half));
    multi?.dispose();
    multi = null;
    batches.suppressTemplates = false;
    if (USE_MULTIDRAW) {
      try {
        // slots: per actor, its parts add up (part swaps); its levels are alternatives (one drawn at a time)
        let slots = 0;
        let refs = 0;
        for (const a of actors) {
          if (a.partTpls) {
            for (const t of a.partTpls) {
              slots += instanceParts(t); // per-part instances (`?partidx=0`); covers the one record otherwise
              refs += instanceParts(t);
            }
          } else {
            let most = 0;
            for (const t of a.tpls ?? (a.tpl ? [a.tpl] : [])) {
              most = Math.max(most, instanceParts(t));
            }
            slots += most;
          }
        }
        multi = new MultiDraw(lab.scene, allTemplates(), slots, boneRows as BoneRows, state.shadows ? lab.shadows : null, [new Vector3(-half, 0, -half), new Vector3(half, 6, half)], RECV_TIER && TIERS !== null, refs);
        batches.suppressTemplates = true;
        // Every GPU buffer is built: drop Babylon's CPU copies of the vertex data (templates and merged meshes), which held
        // ~350 MB at 100 characters × 3 levels and made every major GC long (the p95 tail).
        lab.scene.clearCachedVertexData();
        if (VAT_FROM_TIER < 99) {
          vatAtlas?.dispose();
          // rows: every distinct template × the crowd roles × ~40 frames (baked lazily, on tier entry)
          vatAtlas = new VatAtlas(lab.scene, Math.max(1, allTemplates().size) * VAT_ROLES.length * 40 + 2048);
          vatState.texture = vatAtlas.texture;
        }
      } catch (e) {
        // no WEBGL_multi_draw on this GPU: the per-template path stays (README §6.4)
        console.warn('multi-draw unavailable, per-template draws kept:', e);
        multi = null;
      }
    }
  }
  if (PLAY && !play && actors[0]?.inst && actors[0].mixer) {
    const h = actors[0];
    const resolve = roleResolver(h.model);
    const k = h.model.height / 2.3;
    play = new PlayController(lab.scene, lab.camera, state.shadows ? lab.shadows : null, resolve('walk')?.naturalSpeed || 1.5 * k, resolve('run')?.naturalSpeed || 4.0 * k);
    setStatus(PLAY_KEYS);
  }
  if (LOCO && !loco && actors[0]?.inst && actors[0].mixer) {
    const h = actors[0];
    loco = new LocoController(lab.scene, lab.camera, h.model.topology, h.model.height, h.model.rig, actors[0].mixer.clipSpeeds());
  }
  const hero = actors[0];
  if (hero) {
    buildClipList(hero.model);
    if (!state.cam && !bench && STREET === 0 && !LOCO) {
      const extent = Math.max(hero.model.height * 2.4, side * SPACING_M * 1.1);
      lab.camera.target = new Vector3(0, hero.model.height * 0.5, 0);
      lab.camera.radius = extent;
    }
    const b = hero.bound;
    const miss = b && b.missing.length ? `, ${String(b.missing.length)} joints absent (${b.missing.join(' ')})` : '';
    setStatus(
      `${hero.model.id} · ${hero.model.rig} · ${hero.clip || 'rest pose'}${b ? ` ${b.clip.duration.toFixed(2)} s · ${String(b.channels.length)} channels` : ''}` +
        `${miss} · ${String(actors.length)} characters · retarget ${state.retarget ? 'on' : 'OFF'} · shadows ${state.shadows ? 'on' : 'off'} · ${state.inst ? `instanced (${String(templates.size)} templates)` : state.merge ? "merged" : "parts"}${arrayInfo ? ` · arrays ${arrayInfo}` : ''}${state.direct ? ` · direct skin (rest check ${Math.max(0, ...actors.map((x) => x.skin?.restCheckError ?? 0)).toExponential(1)})` : ''}`,
      !b,
    );
  }
  ready = true;
  (window as unknown as { __perfReady: boolean }).__perfReady = true;
}

async function showClip(name: string): Promise<void> {
  const hero = actors[0];
  if (!hero) {
    return;
  }
  state.clip = name;
  pushUrl();
  if (await bindActor(hero, name)) {
    hero.time = 0;
    setStatus(`${hero.model.id} · ${hero.model.rig} · ${name} · ${String(hero.bound?.channels.length ?? 0)} channels`);
  } else {
    setStatus(`${hero.model.id} (${hero.model.rig}): no clip '${name}', rest pose`, true);
  }
}

function control(label: string, el: HTMLElement): void {
  const wrap = document.createElement('label');
  wrap.textContent = label;
  wrap.append(el);
  panel.append(wrap);
}

function select(label: string, options: readonly string[], value: string, onChange: (v: string) => void): HTMLSelectElement {
  const s = document.createElement('select');
  for (const o of options) {
    const opt = document.createElement('option');
    opt.value = o;
    opt.textContent = o;
    s.append(opt);
  }
  s.value = value;
  s.addEventListener('change', () => onChange(s.value));
  control(label, s);
  return s;
}

let clipSelect: HTMLSelectElement | null = null;
function buildClipList(c: { readonly rig: RigName }): void {
  const names = [...(lib?.clips.get(c.rig)?.keys() ?? [])].sort();
  clipSelect?.parentElement?.remove();
  clipSelect = select('clip', names, state.clip, (v) => void showClip(v).catch(fail));
}

function fail(e: unknown): void {
  console.error(e);
  setStatus(String(e instanceof Error ? e.message : e), true);
}

async function main(): Promise<void> {
  setStatus('loading catalogue…');
  // `?catalogue=N` pins a published catalogue version (lab-only evidence aid: before/after comparisons on immutable files)
  const pinned = Number(new URLSearchParams(location.search).get('catalogue') ?? '');
  lib = await AssetLibrary.open(ASSET_BASE, Number.isInteger(pinned) && pinned > 0 ? pinned : undefined);
  // `?arrays=1`: instanced templates sample ASSET's KTX2 character arrays (one material per class, README §8)
  if (USE_ARRAYS) {
    const arrays = await loadCharacterArrays(lab.scene, lib.catalogue);
    setCharacterArrays(lib.catalogue, arrays);
    arrayInfo = arrays.map((a) => `${a.key} ${String(a.layers.length)}×${String(a.size)} ${a.format} ${(a.gpuBytes / 1e6).toFixed(1)} MB`).join(', ');
    arrayBytes = arrays.reduce((n, a) => n + a.gpuBytes, 0);
  }
  if (STREET > 0) {
    // the lab ground is 60 m square: stretch it under the whole street
    const ground = lab.scene.getMeshByName('ground');
    if (ground) {
      ground.scaling.set(1, 1, (STREET + 20) / 60);
      ground.position.z = STREET / 2;
    }
    // `?sfrust=<m>` (GPU margin experiment): the sun's shadow frustum fixed to a square of that size centred 20 m down
    // the street instead of auto-fitted to the whole crowd; fragments outside it skip the PCF taps (early out)
    const sfrust = Number(new URLSearchParams(location.search).get('sfrust') ?? 0);
    const sun = lab.scene.getLightByName('sun') as DirectionalLight | null;
    if (sfrust > 0 && sun) {
      sun.autoUpdateExtends = false;
      sun.shadowFrustumSize = sfrust;
      sun.position = new Vector3(8, 16, 12 + 20);
    }
    // gameplay third-person camera: 3 m up, 6 m behind the hero, looking 10 m down the street (perspective, Babylon fov 0.8)
    lab.camera.target = new Vector3(0, 1.4, 10);
    lab.camera.alpha = -Math.PI / 2;
    lab.camera.beta = Math.acos(1.6 / Math.hypot(1.6, 10 - STREET_CAM_Z));
    lab.camera.radius = Math.hypot(1.6, 10 - STREET_CAM_Z);
  } else if (state.cam) {
    const [a, b, r, x, y, z] = state.cam;
    // Target FIRST: ArcRotateCamera's target setter recomputes alpha/beta/radius from the current position.
    lab.camera.target = new Vector3(x, y, z);
    lab.camera.alpha = a;
    lab.camera.beta = b;
    lab.camera.radius = r;
  }
  camRestored = true;
  select('character', lib.allCharacters, state.character, (v) => {
    state.character = v;
    pushUrl();
    void rebuild().catch(fail);
  });
  const count = document.createElement('input');
  count.type = 'number';
  count.min = '1';
  count.max = '4096';
  count.value = String(state.count);
  count.addEventListener('change', () => void hooks.setCount(Number(count.value)).catch(fail));
  control('characters', count);
  const rt = document.createElement('input');
  rt.type = 'checkbox';
  rt.checked = state.retarget;
  rt.addEventListener('change', () => void hooks.setRetarget(rt.checked).catch(fail));
  control('retarget', rt);
  const range = document.createElement('input');
  range.type = 'range';
  range.min = '0';
  range.max = '2';
  range.step = '0.05';
  range.value = String(state.speed);
  range.addEventListener('input', () => {
    state.speed = Number(range.value);
    pushUrl();
  });
  control('speed', range);
  const pause = document.createElement('button');
  pause.textContent = state.paused ? 'play' : 'pause';
  pause.addEventListener('click', () => {
    state.paused = !state.paused;
    pause.textContent = state.paused ? 'play' : 'pause';
    pushUrl();
  });
  panel.append(pause);
  await rebuild();
  lab.engine.runRenderLoop(() => {
    const t0 = performance.now();
    lab.scene.render();
    perf.renderMs = performance.now() - t0;
  });
}

main().catch(fail);
