// DUNGN viewer entry (README §6.2). Renders bundles from the dev host; never generates (R3).

import { ArcRotateCamera, Color3, Color4, DirectionalLight, Engine, HemisphericLight, Scene, Vector3 } from '@babylonjs/core';
import { type DungeonParams, fetchBin, fetchSchema, generate, type GenerateResponse } from './api';
import { decodeTiles, decodeWalk, type GridPiece, type TilesBin } from './bundle/codec';
import { buildPanel } from './editor/panel';
import { readUrlState, type ViewName, writeUrlState } from './editor/url-state';
import { PerfPanel } from './perf/perf-panel';
import { LightPool } from './render/lights';
import { PlaceholderRenderer } from './render/placeholders';
import { GraphView } from './views/graph2d';
import { MapView } from './views/map2d';

async function main(): Promise<void> {
  const canvas = document.getElementById('view') as HTMLCanvasElement;
  const mapCanvas = document.getElementById('map') as HTMLCanvasElement;
  const status = document.getElementById('status')!;

  // D6: 64-bit CPU matrices + floating origin. WebGL2 (Babylon's default when available).
  const engine = new Engine(canvas, true, { useLargeWorldRendering: true, preserveDrawingBuffer: true, stencil: false });
  const scene = new Scene(engine);
  scene.useRightHandedSystem = true; // D12: before anything is created or loaded
  scene.clearColor = new Color4(0.08, 0.09, 0.1, 1);
  scene.skipPointerMovePicking = true;
  const hemi = new HemisphericLight('sky', new Vector3(0, 1, 0), scene);
  hemi.intensity = 0.6;
  hemi.groundColor = new Color3(0.25, 0.24, 0.22);
  const sun = new DirectionalLight('key', new Vector3(-0.4, -1, -0.25), scene);
  sun.intensity = 0.8;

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

  const renderer = new PlaceholderRenderer(scene);
  const map = new MapView(mapCanvas);
  map.level = level;
  const graph = new GraphView(mapCanvas);
  const perf = new PerfPanel(document.getElementById('perf')!, engine, scene, () => renderer.stats, () => `${view} · lights ${lights.count}/${lights.emitterCount}`);
  const lights = new LightPool(scene);
  lights.setCount(state.lights ?? 8);

  let current: { r: GenerateResponse; pieces: GridPiece[]; free: TilesBin['free'] } | null = null;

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
    mapCanvas.classList.toggle('hidden', view === 'orbit');
    canvas.classList.toggle('hidden', view !== 'orbit');
    panel.setView(view);
    draw2d();
    if (view === 'orbit') engine.resize();
    syncUrl();
  };

  let loadSeq = 0;
  const load = async (s: string, p: DungeonParams) => {
    const mine = ++loadSeq; // a slower, older request must not overwrite a newer one
    const t0 = performance.now();
    const r = await generate(s, p);
    const [tilesBuf, walkBuf] = await Promise.all([fetchBin(r.bundle_id, 'tiles.bin'), fetchBin(r.bundle_id, 'walk.bin')]);
    if (mine !== loadSeq) return;
    const tiles = decodeTiles(tilesBuf);
    const walk = decodeWalk(walkBuf);
    level = Math.max(0, Math.min(level, r.manifest.levels.length - 1)); // a level the new bundle does not have
    map.level = level;
    seed = s;
    params = p;
    current = { r, pieces: tiles.grid, free: tiles.free };
    renderer.setBundle(r.manifest, tiles.grid, tiles.free);
    renderer.setLevelCut(level);
    lights.setBundle(r.manifest);
    lights.minLevel = level;
    lights.setCount(lights.count); // new materials learn the light budget
    if (!camFromUrl) frameLevel();
    camFromUrl = false;
    panel.setLevels(r.manifest.levels.length, level);
    const issues = r.checks.issues.length;
    const gaps = r.checks.gaps.length;
    const failing = [...new Set(r.checks.issues.map((x) => x.code))].join(', ');
    panel.setChecks(
      `${issues === 0 && gaps === 0 ? '✔' : '✘'} ${issues} check issues${failing ? ` (${failing})` : ''}, ${gaps} gaps\n` +
        `${r.manifest.graph.nodes.length} graph nodes · ${r.manifest.rooms.length} rooms · ${r.stats.pieces} pieces · ${tiles.free.length} props
` +
        `${r.manifest.markers.length} markers · ${r.manifest.lights.length} lights · density ${r.stats.layout.density.toFixed(2)} · attempts ${r.stats.layout.attempts}`,
    );
    const stages = r.stats.stages.map((x) => `${x.stage} ${x.ms.toFixed(2)}`).join(' · ');
    status.textContent =
      `bundle ${r.bundle_id} · seed ${r.manifest.seed} · gen ${r.stats.total_ms.toFixed(2)} ms (${stages}) · ` +
      `round trip ${(performance.now() - t0).toFixed(0)} ms · walk ${walk.levels.map((l) => `${l.width}×${l.depth}`).join(', ')} @ ${walk.resolution}/cell`;
    showView();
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
      lights.minLevel = l;
      frameLevel();
      showView();
    },
  });

  await load(seed, params);
  setInterval(syncUrl, 1000);

  // Probe for tools/perf-trace (D17): ready flag, per-frame numbers, and the light-count setter for the light series.
  let lastCpu = 0;
  (window as unknown as { __dungn: unknown }).__dungn = {
    get ready() {
      return current !== null && view === 'orbit';
    },
    probe: () => ({ cpu: lastCpu, lights: lights.count, emitters: lights.emitterCount, instances: renderer.stats.instances, triangles: renderer.stats.triangles }),
    setLights: (n: number) => lights.setCount(n),
  };

  engine.runRenderLoop(() => {
    if (view === 'orbit') {
      const t0 = performance.now();
      lights.update(cam.target); // page work too: inside the bracket
      scene.render();
      lastCpu = performance.now() - t0;
      perf.recordCpu(lastCpu); // D17: page CPU per frame, not the frame interval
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
