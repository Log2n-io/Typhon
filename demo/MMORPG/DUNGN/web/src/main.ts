// DUNGN viewer entry (README §6.2). Renders bundles from the dev host; never generates (R3).

import { ArcRotateCamera, Color3, Color4, DirectionalLight, Engine, HemisphericLight, ImageProcessingConfiguration, Scene, Vector3 } from '@babylonjs/core';
import { type DungeonParams, fetchBin, fetchSchema, generate, type GenerateResponse } from './api';
import { decodeTiles, decodeWalk, type GridPiece, type TilesBin, type WalkBin } from './bundle/codec';
import { buildPanel } from './editor/panel';
import { readUrlState, type ViewName, writeUrlState } from './editor/url-state';
import { PerfPanel } from './perf/perf-panel';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { KitLibrary } from './render/kit';
import { ContactShadePlugin, contactField } from './render/contact';
import { FlameField, ShaftField } from './render/flames';
import { LightPool } from './render/lights';
import { PlaceholderRenderer } from './render/placeholders';
import { GraphView } from './views/graph2d';
import { Walker } from './views/walk';
import { MapView } from './views/map2d';
import { GpuTimer } from '../../../tools/perf-trace/browser/gpu-timer';
import { StateProbe } from '../../../tools/perf-trace/browser/state-probe';

async function main(): Promise<void> {
  const canvas = document.getElementById('view') as HTMLCanvasElement;
  const mapCanvas = document.getElementById('map') as HTMLCanvasElement;
  const status = document.getElementById('status')!;

  // D6: 64-bit CPU matrices + floating origin. WebGL2 (Babylon's default when available).
  // ?lwr=0 disables large-world rendering: an A/B switch for the D6 question (thin instances under floating origin).
  const lwr = new URLSearchParams(location.search).get('lwr') !== '0';
  const engine = new Engine(canvas, true, { useLargeWorldRendering: lwr, preserveDrawingBuffer: true, stencil: false });
  const scene = new Scene(engine);
  scene.useRightHandedSystem = true; // D12: before anything is created or loaded
  scene.clearColor = new Color4(0.08, 0.09, 0.1, 1);
  scene.skipPointerMovePicking = true;
  const hemi = new HemisphericLight('sky', new Vector3(0, 1, 0), scene);
  hemi.intensity = 0.6;
  hemi.groundColor = new Color3(0.25, 0.24, 0.22);
  const sun = new DirectionalLight('key', new Vector3(-0.4, -1, -0.25), scene);
  sun.intensity = 0.8;
  // Overview (orbit, map): sky + key light, so the whole layout reads. Walk height (fp, tp): underground, no sun; a dim cool
  // fill keeps unlit stone legible and the torches carry the room (DUNGN V1).
  // ACES at walk height: torch pools roll off to warm highlights instead of clipping the stone to white.
  // Fog at walk height: depth falls off into a dark warm haze (corridors read as long, far rooms soften); off from above.
  const mood = { walkAmbient: 0.4, walkExposure: 1.2, fogDensity: 0.02, fogColor: new Color3(0.045, 0.04, 0.036), walkSky: new Color3(0.66, 0.62, 0.58), walkGround: new Color3(0.16, 0.15, 0.14) };
  scene.imageProcessingConfiguration.toneMappingType = ImageProcessingConfiguration.TONEMAPPING_ACES;
  const setMood = (walk: boolean) => {
    scene.imageProcessingConfiguration.toneMappingEnabled = walk;
    scene.imageProcessingConfiguration.exposure = walk ? mood.walkExposure : 1;
    hemi.intensity = walk ? mood.walkAmbient : 0.6;
    hemi.diffuse = walk ? mood.walkSky : Color3.White();
    hemi.groundColor = walk ? mood.walkGround : new Color3(0.25, 0.24, 0.22);
    sun.setEnabled(!walk);
    scene.fogMode = walk && mood.fogDensity > 0 ? Scene.FOGMODE_EXP2 : Scene.FOGMODE_NONE;
    scene.fogDensity = mood.fogDensity;
    scene.fogColor = mood.fogColor;
    scene.clearColor = walk ? new Color4(mood.fogColor.r, mood.fogColor.g, mood.fogColor.b, 1) : new Color4(0.08, 0.09, 0.1, 1);
    shafts.setWalk(walk);
  };

  const state = readUrlState();
  const schema = await fetchSchema();
  let params: DungeonParams = { ...schema.defaults, ...state.params };
  let seed = state.seed;
  let view: ViewName = state.view;
  let level = state.level;

  // alpha = +π/2 puts the camera on the south side (+Z) looking north (−Z): East (+X) on the right, as on the map.
  const cam = new ArcRotateCamera('orbit', Math.PI / 2, 0.9, 60, Vector3.Zero(), scene);
  cam.attachControl(canvas, true);
  cam.wheelDeltaPercentage = 0.02;
  cam.lowerRadiusLimit = 4;
  cam.upperBetaLimit = Math.PI / 2 - 0.02;
  let camFromUrl = state.cam !== null;
  if (state.cam) {
    cam.alpha = state.cam.alpha;
    cam.beta = state.cam.beta;
    cam.radius = state.cam.radius;
    cam.target.set(state.cam.tx, state.cam.ty, state.cam.tz);
  }

  registerBuiltInLoaders(); // glTF for the kit's GLBs
  const renderer = new PlaceholderRenderer(scene);
  const q = new URLSearchParams(location.search);
  // M5 / D21: static structure merged per level at load is the default (−61 % draws, −28 % GPU); ?merge=0 = thin instances.
  renderer.merge = q.get('merge') !== '0';
  // perf-trace (D17 / D21): GPU timer only in the vsync-off GPU pass, GL state probe only in the state pass.
  const gl = (engine as unknown as { _gl: WebGL2RenderingContext })._gl;
  const gpuTimer = q.get('perfGpu') === '1' ? new GpuTimer(gl) : null;
  const stateProbe = q.get('perfState') === '1' ? new StateProbe(gl) : null;
  if (gpuTimer) {
    scene.onBeforeRenderObservable.add(() => gpuTimer.begin());
    scene.onAfterRenderObservable.add(() => gpuTimer.end());
  }
  if (stateProbe) {
    scene.onBeforeRenderObservable.add(() => stateProbe.beginFrame());
    scene.onAfterRenderObservable.add(() => stateProbe.endFrame());
  }
  const kit = new KitLibrary(scene);
  const walker = new Walker(scene, canvas);
  let walkPlaced = false;
  let walkScript: { forward: number; turn: number } | 'weave' | null = null;
  let walkT = 0;
  const is3d = (v: ViewName) => v === 'orbit' || v === 'fp' || v === 'tp';
  const map = new MapView(mapCanvas);
  map.level = level;
  const graph = new GraphView(mapCanvas);
  const perf = new PerfPanel(document.getElementById('perf')!, engine, scene, () => renderer.stats, () => `${view} · lights ${lights.count}/${lights.emitterCount}`);
  const lights = new LightPool(scene);
  const flames = new FlameField(scene);
  const shafts = new ShaftField(scene);
  lights.setCount(state.lights ?? 8);

  let current: { r: GenerateResponse; pieces: GridPiece[]; free: TilesBin['free']; walk: WalkBin } | null = null;

  const syncUrl = () =>
    writeUrlState({
      seed,
      params,
      view,
      level,
      cam: { alpha: cam.alpha, beta: cam.beta, radius: cam.radius, tx: cam.target.x, ty: cam.target.y, tz: cam.target.z },
      lights: lights.count,
    });

  // Orbit framing: centre on the rooms of the selected level, at that level's floor height (y = −level · level_m).
  const frameLevel = () => {
    if (!current) return;
    const m = current.r.manifest;
    const cell = m.frame.cell_m;
    let i0 = Infinity, i1 = -Infinity, j0 = Infinity, j1 = -Infinity;
    for (const room of m.rooms) {
      if (room.level !== level) continue;
      for (const [j, a, b] of room.rows as [number, number, number][]) {
        i0 = Math.min(i0, a);
        i1 = Math.max(i1, b + 1);
        j0 = Math.min(j0, j);
        j1 = Math.max(j1, j + 1);
      }
    }
    if (!Number.isFinite(i0)) return;
    cam.target.set(m.frame.origin[0]! + ((i0 + i1) / 2) * cell, m.frame.origin[1]! - level * m.frame.level_m, m.frame.origin[2]! + ((j0 + j1) / 2) * cell);
    cam.radius = Math.max(i1 - i0, j1 - j0) * cell * 1.1;
  };

  const draw2d = () => {
    if (!current) return;
    if (view === 'map') map.draw(current.r.manifest, current.pieces, current.r.checks.issues, current.free);
    if (view === 'graph') graph.draw(current.r.manifest, current.r.checks.issues);
  };

  const showView = () => {
    mapCanvas.classList.toggle('hidden', is3d(view));
    canvas.classList.toggle('hidden', !is3d(view));
    panel.setView(view);
    draw2d();
    renderer.setCeilings(view === 'fp' || view === 'tp');
    setMood(view === 'fp' || view === 'tp');
    if (view === 'fp' || view === 'tp') {
      if (!walkPlaced && current) placeWalker();
      cam.detachControl(); // the orbit camera's inputs would accumulate inertia while walking
      walker.enter(view);
    } else if (view === 'orbit') {
      scene.activeCamera = cam;
      cam.attachControl(canvas, true);
    }
    if (is3d(view)) engine.resize();
    syncUrl();
  };

  // The walker starts on the entrance marker (where a player spawns).
  const placeWalker = () => {
    if (!current) return;
    const m = current.r.manifest;
    const e = m.markers.find((x) => x.type === 'entrance');
    if (e) walker.place(m.frame.origin[0]! + e.position[0]!, m.frame.origin[2]! + e.position[2]!, e.level);
    walkPlaced = true;
  };

  // Loads: a newer load supersedes an older one, unless every newer one failed (then the older one still commits).
  // Nothing is committed (walker, lights, current, level…) before the last await, so a superseded or failed load never
  // leaves the scene half on one bundle and half on another.
  let loadSeq = 0;
  let loading = 0;
  const failedSeqs = new Set<number>();
  const superseded = (mine: number) => {
    for (let k = mine + 1; k <= loadSeq; k++) if (!failedSeqs.has(k)) return true;
    return false;
  };
  const load = async (s: string, p: DungeonParams) => {
    const mine = ++loadSeq;
    loading++;
    try {
      const t0 = performance.now();
      const r = await generate(s, p);
      if (superseded(mine)) return;
      const [tilesBuf, walkBuf] = await Promise.all([fetchBin(r.bundle_id, 'tiles.bin'), fetchBin(r.bundle_id, 'walk.bin')]);
      if (superseded(mine)) return;
      const tiles = decodeTiles(tilesBuf);
      const walk = decodeWalk(walkBuf);
      const built = await renderer.setBundle(r.manifest, tiles.grid, tiles.free, p.tiles === 'kit' ? kit : null);
      if (!built || superseded(mine)) return;
      // Commit.
      walker.setBundle(walk, r.manifest.frame.level_m, r.manifest.frame.origin);
      contactField.build(walk, r.manifest.frame.origin, r.manifest.frame.level_m, scene);
      ContactShadePlugin.installAll(scene);
      for (const m of scene.materials) m.markAsDirty(1); // the field's define and texture are new: recompile
      walkPlaced = false;
      walkT = 0; // the scripted walk restarts with the bundle (same path per step of a series)
      level = Math.max(0, Math.min(level, r.manifest.levels.length - 1)); // a level the new bundle does not have
      map.level = level;
      seed = s;
      params = p;
      current = { r, pieces: tiles.grid, free: tiles.free, walk };
      renderer.setLevelCut(level);
      walker.minVisibleLevel = level;
      lights.setBundle(r.manifest);
      lights.minLevel = level;
      flames.set(renderer.flames, (fp) => lights.seedNear(fp));
      flames.setMinLevel(level);
      shafts.set(r.manifest);
      shafts.setMinLevel(level);
      lights.setCount(lights.count); // new materials learn the light budget
      if (!camFromUrl) frameLevel();
      camFromUrl = false;
      panel.setLevels(r.manifest.levels.length, level);
      const issues = r.checks.issues.length;
      const gaps = r.checks.gaps.length;
      const failing = [...new Set(r.checks.issues.map((x) => x.code))].join(', ');
      panel.setChecks(
        `${issues === 0 && gaps === 0 ? '✔' : '✘'} ${issues} check issues${failing ? ` (${failing})` : ''}, ${gaps} gaps
` +
          `${r.manifest.graph.nodes.length} graph nodes · ${r.manifest.rooms.length} rooms · ${r.stats.pieces} pieces · ${tiles.free.length} props
` +
          `${r.manifest.markers.length} markers · ${r.manifest.lights.length} lights · density ${r.stats.layout.density.toFixed(2)} · attempts ${r.stats.layout.attempts}`,
      );
      const stages = r.stats.stages.map((x) => `${x.stage} ${x.ms.toFixed(2)}`).join(' · ');
      status.textContent =
        `bundle ${r.bundle_id} · seed ${r.manifest.seed} · gen ${r.stats.total_ms.toFixed(2)} ms (${stages}) · ` +
        `round trip ${(performance.now() - t0).toFixed(0)} ms · walk ${walk.levels.map((l) => `${l.width}×${l.depth}`).join(', ')} @ ${walk.resolution}/cell`;
      showView();
    } catch (e) {
      failedSeqs.add(mine);
      throw e;
    } finally {
      loading--;
    }
  };

  const panel = buildPanel(document.getElementById('panel')!, schema, seed, params, view, {
    regenerate: (s, p) => {
      load(s, p).catch((e: unknown) => (status.textContent = String(e)));
    },
    view: (v) => {
      view = v;
      showView();
    },
    level: (l) => {
      level = l;
      map.level = l;
      renderer.setLevelCut(l);
      walker.minVisibleLevel = l;
      lights.minLevel = l;
      flames.setMinLevel(l);
      shafts.setMinLevel(l);
      frameLevel();
      showView();
    },
  });

  await load(seed, params);
  setInterval(syncUrl, 1000);

  // Probe for tools/perf-trace (D17): ready flag, per-frame numbers, and the light-count setter for the light series.
  let lastCpu = 0;
  (window as unknown as { __dungn: unknown }).__dungn = {
    /** True once a bundle is committed and no load is in flight (a regenerate never reads as ready half-built). */
    get ready() {
      return current !== null && loading === 0 && is3d(view);
    },
    probe: () => ({
      cpu: lastCpu,
      ...(gpuTimer ? { gpu: gpuTimer.last } : {}),
      ...(stateProbe ? stateProbe.last : {}),
      lights: lights.count,
      emitters: lights.emitterCount,
      lightCap: lights.materialCap, // lights each material really accepts (M5: proves the light count rendered)
      instances: renderer.stats.instances,
      triangles: renderer.stats.triangles,
      meshes: renderer.stats.meshes,
      activeMeshes: scene.getActiveMeshes().length,
    }),
    /** perf-trace --setup: regenerate (seed, params over the current ones); resolves once the bundle is on screen. */
    regenerate: (s: string, p: Partial<DungeonParams> = {}) => load(s, { ...params, ...p }),
    /** Orbit framing of the whole dungeon, every level shown (series that must keep everything in view). */
    frameAll: () => {
      if (!current) return;
      level = 0;
      renderer.setLevelCut(0);
      walker.minVisibleLevel = 0;
      lights.minLevel = 0;
      const m = current.r.manifest;
      map.level = 0;
      panel.setLevels(m.levels.length, 0);
      let i0 = Infinity, i1 = -Infinity, j0 = Infinity, j1 = -Infinity;
      for (const room of m.rooms) {
        for (const [j, a, b] of room.rows as [number, number, number][]) {
          i0 = Math.min(i0, a);
          i1 = Math.max(i1, b + 1);
          j0 = Math.min(j0, j);
          j1 = Math.max(j1, j + 1);
        }
      }
      if (!Number.isFinite(i0)) return; // no rooms: nothing to frame
      const cell = m.frame.cell_m;
      cam.target.set(m.frame.origin[0]! + ((i0 + i1) / 2) * cell, m.frame.origin[1]! - ((m.levels.length - 1) * m.frame.level_m) / 2, m.frame.origin[2]! + ((j0 + j1) / 2) * cell);
      cam.alpha = Math.PI / 2;
      cam.beta = 0.75;
      cam.radius = Math.max(i1 - i0, j1 - j0) * cell * 1.25;
      view = 'orbit';
      showView();
    },
    setLights: (n: number) => lights.setCount(n),
    flames: () => renderer.flames,
    contact: () => ({ a: [...contactField.a], b: [...contactField.b], w: contactField.texture?.getSize(), tex: contactField.texture, stats: contactField.stats }),
    /** Debug / shots: the bundle's free pieces with their asset ids (frame-relative positions). */
    free: () => (current ? current.free.map((f) => ({ id: current!.r.manifest.assets[f.asset]?.id, x: f.x, y: f.y, z: f.z, room: f.room })) : []),
    /** V1 tuning: torch intensity per m² of radius and the walk-height ambient, applied at once. */
    tuneLights: (o: { k?: number; ambient?: number; exposure?: number; shaft?: number; shaftAngle?: number; contact?: number; contactM?: number; fog?: number }) => {
      if (o.shaft !== undefined) lights.shaftIntensityPerM2 = o.shaft;
      if (o.contact !== undefined) contactField.strength = o.contact;
      if (o.contactM !== undefined && current) {
        contactField.falloffM = o.contactM;
        contactField.build(current.walk, current.r.manifest.frame.origin, current.r.manifest.frame.level_m, scene);
      }
      if (o.fog !== undefined) mood.fogDensity = o.fog;
      if (o.shaftAngle !== undefined) lights.shaftAngle = o.shaftAngle;
      if (o.k !== undefined) lights.intensityPerM2 = o.k;
      if (o.exposure !== undefined) mood.walkExposure = o.exposure;
      if (o.ambient !== undefined) mood.walkAmbient = o.ambient;
      setMood(view === 'fp' || view === 'tp');
      lights.update(lightAt.set(walker.x, walker.floorY(), walker.z), true, lights.roomAt(walker.level, walker.x, walker.z), Math.sin(walker.yaw), -Math.cos(walker.yaw));
    },
    /** Debug / checks: put the walker somewhere and drive it with a fixed command (null = keyboard). */
    teleport: (x: number, z: number, level: number, yaw: number, pitch = 0) => {
      walker.place(x, z, level);
      walker.yaw = yaw;
      walker.pitch = pitch;
      walkPlaced = true;
    },
    drive: (cmd: { forward: number; turn: number } | null) => {
      walkScript = cmd;
    },
    manifest: () => current?.r.manifest,
    tpPitch: (beta: number) => {
      walker.tpBeta = beta;
    },
    pos: () => ({ x: walker.x, z: walker.z, level: walker.level, y: walker.floorY(), yaw: walker.yaw }),
    /** Scripted first-person walk for the perf series: forward with a slow weave, sliding along walls. */
    walk: (mode: 'fp' | 'tp' = 'fp') => {
      view = mode;
      walkScript = 'weave';
      walkT = 0;
      showView();
    },
    scene, // debugging and perf probes
  };

  // ?walk=fp|tp: start the scripted walk on load (perf series: the page needs no driving).
  const walkMode = q.get('walk');
  if (walkMode === 'fp' || walkMode === 'tp') (window as unknown as { __dungn: { walk(m: string): void } }).__dungn.walk(walkMode);

  // Scratch objects: the measured bracket allocates nothing per frame (D17 numbers carry no GC bias from the viewer).
  const weave = { forward: 1, turn: 0 };
  const lightAt = new Vector3();
  engine.runRenderLoop(() => {
    if (is3d(view)) {
      const t0 = performance.now();
      if (view !== 'orbit') {
        const dt = engine.getDeltaTime() / 1000;
        walkT += dt;
        weave.turn = Math.sin(walkT * 0.7) * 0.9;
        walker.update(Math.min(dt, 0.1), walkScript === 'weave' ? weave : walkScript);
      }
      // page work: inside the bracket
      if (view === 'orbit') lights.update(cam.target);
      else lights.update(lightAt.set(walker.x, walker.floorY(), walker.z), false, lights.roomAt(walker.level, walker.x, walker.z), Math.sin(walker.yaw), -Math.cos(walker.yaw));
      const tSec = performance.now() / 1000;
      lights.flicker(tSec);
      flames.update(tSec);
      scene.render();
      lastCpu = performance.now() - t0;
      perf.recordCpu(lastCpu); // D17: page CPU per frame, not the frame interval
      perf.tick(true); // the panel's own refresh is not page work: after the bracket
    } else {
      perf.tick(false);
    }
  });
  window.addEventListener('resize', () => {
    engine.resize();
    draw2d();
  });
}

main().catch((e: unknown) => {
  document.getElementById('status')!.textContent = `startup failed: ${String(e)}`;
  console.error(e);
});
