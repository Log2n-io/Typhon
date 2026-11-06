/**
 * AVATR lab: N characters (actor 0 = the selected one, the others cycle through the catalogue so a series mixes models),
 * each playing a clip through the pose core with the rotation-only retarget; perf panel; URL state; measurement hooks for
 * tools/perf-trace (`window.__avatr`: `ready`, `probe()`, `setCount(n)`).
 */
import { Camera, EngineInstrumentation, TransformNode, Vector3 } from '@babylonjs/core';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { bindClip, clipTime, sampleClip, type BoundClip } from './core/clip';
import { Pose } from './core/pose';
import { retargetClip, type RestMap } from './core/retarget';
import { Mixer, ROLE_CLIPS, type ClipRef } from './core/mixer';
import { SCENARIOS, eventsBetween, speedAt } from './core/scenarios';
import type { Clip } from './core/clip';
import { worldMatrices } from './core/skeleton';
import { DirectSkin } from './babylon/direct-skin';
import { BoneRows, InstanceBatches, buildTemplate, type ModelTemplate } from './babylon/instanced';
import { createLabScene } from './babylon/scene';
import { AssetLibrary, type RigName } from './babylon/library';
import { attachProp, loadCharacter, writePose, type Attachment, type CharacterInstance } from './babylon/character';
import { PerfPanel, type PerfSource } from './lab/perf';
import { validateClips, type ValidateOptions } from './lab/validate-clips';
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
function benchFrame(n: number, px: number): BenchFrame {
  const H = lab.engine.getRenderHeight();
  const W = lab.engine.getRenderWidth();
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
const lab = createLabScene(canvas);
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
  /** Instanced path: the template and this actor's bone row + placement. */
  readonly tpl: ModelTemplate | null;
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
      triangles: lab.scene.getActiveIndices() / 3,
      characters: actors.length,
      visible: visibleActors(),
      heroPx: projectedHeightPx(),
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
      (o.models !== undefined && o.models !== state.models);
    state.shadows = o.shadows ?? state.shadows;
    state.merge = o.merge ?? state.merge;
    state.direct = o.direct ?? state.direct;
    state.freeze = o.freeze ?? state.freeze;
    state.inst = o.inst ?? state.inst;
    state.custom = o.custom ?? state.custom;
    state.models = o.models ?? state.models;
    pushUrl();
    return needRebuild ? rebuild() : Promise.resolve();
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
      render: [lab.engine.getRenderWidth(), lab.engine.getRenderHeight()],
      characters: actors.length,
      models: new Set(actors.map((x) => x.model.id)).size,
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
  urlTimer = window.setTimeout(() => history.replaceState(null, '', serializeState(state)), 200);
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
  const scen = SCENARIOS[state.scenario];
  for (const a of actors) {
    const t0 = a.time;
    a.time += dt;
    if (a.mixer && scen) {
      a.mixer.setLocomotion(speedAt(scen, a.time, a.offset));
      for (const e of eventsBetween(scen, t0, a.time, a.offset)) {
        a.mixer.event(e.name, e.params);
      }
      a.pose.copyFrom(a.mixer.update(dt));
    } else {
      a.pose.copyFrom(a.model.rest);
      if (a.bound) {
        sampleClip(a.bound, clipTime(a.time, a.bound.clip.duration, a.loop), a.pose);
      }
    }
    if (a.tpl && boneRows) {
      // Instanced: cull first (a culled character costs no FK, no row write), then FK into its bone row.
      if (batches.add(a.tpl, a.x, 0, a.z, a.scale, a.model.height * 0.75 * a.scale, a.row, a.tint, a.colours ?? undefined)) {
        instVisible++;
        worldMatrices(a.model.topology, a.pose, a.world);
        boneRows.write(a.row, a.world, a.tpl.boneJoint, a.tpl.ibm);
      }
    } else if (a.skin) {
      worldMatrices(a.model.topology, a.pose, a.world);
      a.skin.update(a.world);
    } else if (a.inst) {
      writePose(a.pose, a.inst.nodes);
    }
  }
  if (state.inst && boneRows) {
    batches.endFrame(new Set(actors.map((x) => x.tpl).filter((t): t is ModelTemplate => t !== null)));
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

/** Projected height (px) of a character standing at the camera target: the series' screen-size band (LOD). */
function projectedHeightPx(): number {
  const h = actors[0]?.model.height ?? 2;
  const cam = lab.camera;
  if (cam.mode === Camera.ORTHOGRAPHIC_CAMERA) {
    const span = (cam.orthoTop ?? 1) - (cam.orthoBottom ?? -1);
    return ((h * Math.cos(BENCH_ELEVATION)) / span) * lab.engine.getRenderHeight();
  }
  const dist = Math.max(0.01, cam.radius);
  const viewH = lab.engine.getRenderHeight();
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
const roleClips = new Map<RigName, Map<string, { clip: Clip; rest: RestMap; crossRig: boolean }>>();

async function preloadRoles(l: AssetLibrary): Promise<void> {
  for (const rig of ['medium', 'large'] as const) {
    if (roleClips.has(rig)) {
      continue;
    }
    const map = new Map<string, { clip: Clip; rest: RestMap; crossRig: boolean }>();
    for (const [role, names] of Object.entries(ROLE_CLIPS)) {
      let found = false;
      for (const r of rig === 'large' ? (['large', 'medium'] as const) : (['medium'] as const)) {
        const name = names.find((n) => l.clips.get(r)?.has(n));
        if (name) {
          const { clip, rest } = await l.clip(lab.scene, r, name);
          map.set(role, { clip, rest, crossRig: r !== rig });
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
function makeMixer(model: ActorModel): Mixer {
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
    const ref = src ? { bound: bindClip(retargetClip(src.clip, src.rest, model.restMap), model.joints), duration: src.clip.duration } : null;
    c.set(role, ref);
    return ref;
  };
  // Stopgap natural speeds until the clip analyser (README §4.7): Medium walk 1.5 / run 4.0 m/s, scaled with height.
  const k = model.height / 2.3;
  return new Mixer(model.joints, model.rest, resolve, { walkSpeed: 1.5 * k, runSpeed: 4.0 * k });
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
    boneRows = new BoneRows(lab.scene, Math.max(1, state.count));
    // Templates hold a plugin bound to the old texture: rebuild them with the new one.
    for (const p of templates.values()) {
      void p.then((t) => t.meshes.forEach((m) => m.dispose(false, true)));
    }
    templates.clear();
  }
  const n = state.count;
  // Variety ladder: `models` distinct ids (the selected one first), cycled over the N characters.
  const pool = [state.character, ...l.characters.filter((c) => c !== state.character)];
  const distinct = state.models > 0 ? pool.slice(0, state.models) : pool;
  const ids = Array.from({ length: n }, (_, i) => distinct[i % distinct.length] ?? state.character);
  const side = Math.ceil(Math.sqrt(n));
  // A single character is framed on its own height (gallery: Rig_Large characters are 3.8–4.7 m, the band reference 2.3).
  const soloH = n === 1 ? (() => { const b = l.catalogue.get(state.character).bounds; return b ? b[1][1] - b[0][1] : BENCH_REF_HEIGHT_M; })() : BENCH_REF_HEIGHT_M;
  bench = state.px > 0 ? benchFrame(n, (state.px * BENCH_REF_HEIGHT_M) / Math.max(BENCH_REF_HEIGHT_M, soloH)) : null;
  const spacing = bench?.spacing ?? SPACING_M;
  setStatus(`loading ${String(n)} characters…`);
  const rowsTex = boneRows;
  if (SCENARIOS[state.scenario]) {
    await preloadRoles(l);
  }
  const built = await Promise.all(
    ids.map(async (id, i) => {
      const gx = ((i % side) - (side - 1) / 2) * spacing;
      const gz = (Math.floor(i / side) - (side - 1) / 2) * spacing;
      let a: Actor;
      if (state.inst && rowsTex) {
        let p = templates.get(id);
        if (!p) {
          p = buildTemplate(lab.scene, l, id, rowsTex, state.shadows ? lab.shadows : null);
          templates.set(id, p);
        }
        const tpl = await p;
        const nj = tpl.joints.names.length;
        const custom = customisation(i);
        a = { model: tpl, inst: null, tpl, row: i, x: gx, z: gz, scale: custom.scale, tint: custom.tint, colours: custom.colours, attachments: [], mixer: null, offset: phase(i + 101) * 4, pose: new Pose(nj), bound: null, clip: '', loop: true, time: 0, world: new Float32Array(nj * 16), skin: null };
      } else {
        const inst = await loadCharacter(lab.scene, l, id, { shadows: state.shadows ? lab.shadows : null, merge: state.merge });
        inst.root.position.set(gx, 0, gz);
        if (state.freeze && state.direct) {
          freezeStatic(inst);
        }
        const nj = inst.joints.names.length;
        a = { model: inst, inst, tpl: null, row: -1, x: gx, z: gz, scale: 1, tint: new Float32Array([1, 1, 1]), colours: null, attachments: [], mixer: null, offset: phase(i + 101) * 4, pose: new Pose(nj), bound: null, clip: '', loop: true, time: 0, world: new Float32Array(nj * 16), skin: null };
        if (state.direct) {
          worldMatrices(inst.topology, inst.rest, a.world);
          a.skin = new DirectSkin(inst.skeletons, inst.joints, a.world);
        } else if (state.weapons) {
          for (const [joint, prop] of weaponKit(id, inst.rig)) {
            if (l.catalogue.has(prop)) {
              const att = await attachProp(lab.scene, l, inst, prop, joint, state.shadows ? lab.shadows : null);
              if (att) {
                a.attachments.push(att);
              }
            }
          }
        }
      }
      if (SCENARIOS[state.scenario]) {
        a.mixer = makeMixer(a.model);
        return a;
      }
      const pool = CROWD_CLIPS[a.model.rig];
      const name = i === 0 ? state.clip : (pool[i % pool.length] ?? 'Idle_A');
      await bindActor(a, name);
      a.time = i === 0 ? 0 : phase(i) * (a.bound?.clip.duration ?? 1);
      return a;
    }),
  );
  if (gen !== generation) {
    for (const a of built) {
      a.inst?.dispose();
    }
    return; // superseded
  }
  actors = built;
  if (state.inst) {
    const perTemplate = new Map<ModelTemplate, number>();
    for (const a of actors) {
      if (a.tpl) {
        perTemplate.set(a.tpl, (perTemplate.get(a.tpl) ?? 0) + 1);
      }
    }
    for (const [t, k] of perTemplate) {
      batches.reserve(t, k);
    }
    const half = (side * spacing) / 2 + 3;
    batches.setCrowdBounds(perTemplate.keys(), new Vector3(-half, 0, -half), new Vector3(half, 6, half));
  }
  const hero = actors[0];
  if (hero) {
    buildClipList(hero.model);
    if (!state.cam && !bench) {
      const extent = Math.max(hero.model.height * 2.4, side * SPACING_M * 1.1);
      lab.camera.target = new Vector3(0, hero.model.height * 0.5, 0);
      lab.camera.radius = extent;
    }
    const b = hero.bound;
    const miss = b && b.missing.length ? `, ${String(b.missing.length)} joints absent (${b.missing.join(' ')})` : '';
    setStatus(
      `${hero.model.id} · ${hero.model.rig} · ${hero.clip || 'rest pose'}${b ? ` ${b.clip.duration.toFixed(2)} s · ${String(b.channels.length)} channels` : ''}` +
        `${miss} · ${String(actors.length)} characters · retarget ${state.retarget ? 'on' : 'OFF'} · shadows ${state.shadows ? 'on' : 'off'} · ${state.inst ? `instanced (${String(templates.size)} templates)` : state.merge ? "merged" : "parts"}${state.direct ? ` · direct skin (rest check ${Math.max(0, ...actors.map((x) => x.skin?.restCheckError ?? 0)).toExponential(1)})` : ''}`,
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
  lib = await AssetLibrary.open(ASSET_BASE);
  if (state.cam) {
    const [a, b, r, x, y, z] = state.cam;
    // Target FIRST: ArcRotateCamera's target setter recomputes alpha/beta/radius from the current position.
    lab.camera.target = new Vector3(x, y, z);
    lab.camera.alpha = a;
    lab.camera.beta = b;
    lab.camera.radius = r;
  }
  camRestored = true;
  select('character', lib.characters, state.character, (v) => {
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
