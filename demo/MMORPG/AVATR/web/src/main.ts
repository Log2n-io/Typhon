/**
 * AVATR lab: N characters (actor 0 = the selected one, the others cycle through the catalogue so a series mixes models),
 * each playing a clip through the pose core with the rotation-only retarget; perf panel; URL state; measurement hooks for
 * tools/perf-trace (`window.__avatr`: `ready`, `probe()`, `setCount(n)`).
 */
import { EngineInstrumentation, TransformNode, Vector3 } from '@babylonjs/core';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { bindClip, clipTime, sampleClip, type BoundClip } from './core/clip';
import { Pose } from './core/pose';
import { retargetClip } from './core/retarget';
import { worldMatrices } from './core/skeleton';
import { DirectSkin } from './babylon/direct-skin';
import { createLabScene } from './babylon/scene';
import { AssetLibrary, type RigName } from './babylon/library';
import { loadCharacter, writePose, type CharacterInstance } from './babylon/character';
import { PerfPanel, type PerfSource } from './lab/perf';
import { validateClips, type ValidateOptions } from './lab/validate-clips';
import { GpuTimer } from '../../../tools/perf-trace/browser/gpu-timer';
import { StateProbe } from '../../../tools/perf-trace/browser/state-probe';
import { parseState, serializeState, type LabState } from './lab/url-state';

registerBuiltInLoaders();

const ASSET_BASE = new URL('/assets/', location.href).href;
const SPACING_M = 3.5;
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

interface Actor {
  readonly inst: CharacterInstance;
  readonly pose: Pose;
  bound: BoundClip | null;
  clip: string;
  loop: boolean;
  time: number;
  /** Direct mode only: core FK buffer and the skin writer. */
  readonly world: Float32Array;
  skin: DirectSkin | null;
}

let actors: Actor[] = [];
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
      drawCalls: perfPanel.instr.drawCallsCounter.current,
      triangles: lab.scene.getActiveIndices() / 3,
      characters: actors.length,
      ...(stateProbe ? stateProbe.last : {}),
    };
  },
  setCount(n: number): Promise<void> {
    state.count = Math.max(1, Math.floor(n));
    pushUrl();
    return rebuild();
  },
  /** Same-binary toggles for decomposing the per-character cost: shadows, part merge, pose evaluation. */
  setOptions(o: { shadows?: boolean; merge?: boolean; animate?: boolean; direct?: boolean; freeze?: boolean }): Promise<void> {
    if (o.animate !== undefined) {
      animate = o.animate;
    }
    const needRebuild =
      (o.shadows !== undefined && o.shadows !== state.shadows) ||
      (o.merge !== undefined && o.merge !== state.merge) ||
      (o.direct !== undefined && o.direct !== state.direct) ||
      (o.freeze !== undefined && o.freeze !== state.freeze);
    state.shadows = o.shadows ?? state.shadows;
    state.merge = o.merge ?? state.merge;
    state.direct = o.direct ?? state.direct;
    state.freeze = o.freeze ?? state.freeze;
    pushUrl();
    return needRebuild ? rebuild() : Promise.resolve();
  },
  setRetarget(on: boolean): Promise<void> {
    state.retarget = on;
    pushUrl();
    return rebuild();
  },
  actors: (): readonly Actor[] => actors,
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
  for (const a of actors) {
    a.time += dt;
    a.pose.copyFrom(a.inst.rest);
    if (a.bound) {
      sampleClip(a.bound, clipTime(a.time, a.bound.clip.duration, a.loop), a.pose);
    }
    if (a.skin) {
      worldMatrices(a.inst.topology, a.pose, a.world);
      a.skin.update(a.world);
    } else {
      writePose(a.pose, a.inst.nodes);
    }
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

function isLoop(name: string): boolean {
  // M1 guess; the clip analyser (README §4.7) decides from the data in M2.
  return !/_Pose$|^T-Pose$/.test(name) && !/Death|Jump_Start|Jump_Land|_StandUp|_Down$/.test(name);
}

/** Deterministic per-actor phase in [0, 1): the series is reproducible. */
function phase(i: number): number {
  let h = (i + 1) * 0x9e3779b1;
  h ^= h >>> 16;
  h = Math.imul(h, 0x85ebca6b);
  h ^= h >>> 13;
  return (h >>> 0) / 2 ** 32;
}

async function bindActor(a: Actor, name: string): Promise<boolean> {
  const l = lib;
  if (!l || !l.clips.get(a.inst.rig)?.has(name)) {
    a.bound = null;
    return false;
  }
  const { clip, rest } = await l.clip(lab.scene, a.inst.rig, name);
  const played = state.retarget ? retargetClip(clip, rest, a.inst.restMap) : clip;
  a.bound = bindClip(played, a.inst.joints);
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
    a.inst.dispose();
  }
  actors = [];
  const n = state.count;
  const others = l.characters.filter((c) => c !== state.character);
  const ids = [state.character, ...Array.from({ length: n - 1 }, (_, i) => others[i % others.length] ?? state.character)];
  const side = Math.ceil(Math.sqrt(n));
  setStatus(`loading ${String(n)} characters…`);
  const built = await Promise.all(
    ids.map(async (id, i) => {
      const inst = await loadCharacter(lab.scene, l, id, { shadows: state.shadows ? lab.shadows : null, merge: state.merge });
      const gx = (i % side) - (side - 1) / 2;
      const gz = Math.floor(i / side) - (side - 1) / 2;
      inst.root.position.set(gx * SPACING_M, 0, gz * SPACING_M);
      if (state.freeze && state.direct) {
        freezeStatic(inst);
      }
      const nj = inst.joints.names.length;
      const a: Actor = { inst, pose: new Pose(nj), bound: null, clip: '', loop: true, time: 0, world: new Float32Array(nj * 16), skin: null };
      if (state.direct) {
        worldMatrices(inst.topology, inst.rest, a.world);
        a.skin = new DirectSkin(inst.skeletons, inst.joints, a.world);
      }
      const pool = CROWD_CLIPS[inst.rig];
      const name = i === 0 ? state.clip : (pool[i % pool.length] ?? 'Idle_A');
      await bindActor(a, name);
      a.time = i === 0 ? 0 : phase(i) * (a.bound?.clip.duration ?? 1);
      return a;
    }),
  );
  if (gen !== generation) {
    for (const a of built) {
      a.inst.dispose();
    }
    return; // superseded
  }
  actors = built;
  const hero = actors[0];
  if (hero) {
    buildClipList(hero.inst);
    if (!state.cam) {
      const extent = Math.max(hero.inst.height * 2.4, side * SPACING_M * 1.1);
      lab.camera.target = new Vector3(0, hero.inst.height * 0.5, 0);
      lab.camera.radius = extent;
    }
    const b = hero.bound;
    const miss = b && b.missing.length ? `, ${String(b.missing.length)} joints absent (${b.missing.join(' ')})` : '';
    setStatus(
      `${hero.inst.id} · ${hero.inst.rig} · ${hero.clip || 'rest pose'}${b ? ` ${b.clip.duration.toFixed(2)} s · ${String(b.channels.length)} channels` : ''}` +
        `${miss} · ${String(actors.length)} characters · retarget ${state.retarget ? 'on' : 'OFF'} · shadows ${state.shadows ? 'on' : 'off'} · ${state.merge ? 'merged' : 'parts'}${state.direct ? ` · direct skin (rest check ${Math.max(0, ...actors.map((x) => x.skin?.restCheckError ?? 0)).toExponential(1)})` : ''}`,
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
    setStatus(`${hero.inst.id} · ${hero.inst.rig} · ${name} · ${String(hero.bound?.channels.length ?? 0)} channels`);
  } else {
    setStatus(`${hero.inst.id} (${hero.inst.rig}): no clip '${name}', rest pose`, true);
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
function buildClipList(c: CharacterInstance): void {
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
