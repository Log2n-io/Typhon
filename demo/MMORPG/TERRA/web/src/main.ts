// TERRA editor entry (README §5.2). Renders bundles from the dev host; never generates (R3).

import { Color3, Color4, Engine, Ray, Scene, Vector3 } from '@babylonjs/core';
import { GpuTimer } from '../../../tools/perf-trace/browser/gpu-timer';
import { StateProbe } from '../../../tools/perf-trace/browser/state-probe';
import { fetchSchema, generate, type WorldManifest, type WorldParams } from './api';
import { devBundleBase, loadManifest } from './bundle/manifest';
import { FlyCamera } from './cameras/fly-camera';
import { fetchMapRaster, Map2D } from './editor/map2d';
import { buildPanel, mergeParams } from './editor/panel';
import { isMobile, setupMobile } from './editor/mobile';
import { readUrlState, writeUrlState } from './editor/url-state';
import { PerfPanel } from './perf/perf-panel';
import { terraFlags } from './render/flags';
import { PoiMarkers } from './render/poi-markers';
import { TerraWorldView } from './view/world-view';

const URL_ARGS = new URLSearchParams(location.search);
const ASSET_SERVE = URL_ARGS.get('assets') ?? `${location.origin}/asset-serve/`; // proxied to 5300 (vite.config)

async function main(): Promise<void> {
  const canvas = document.getElementById('view') as HTMLCanvasElement;
  const status = document.getElementById('status')!;

  // A/B switches for perf windows (process-wide, before the view builds its shaders): ?skyfog=0, ?ao=0.
  terraFlags.skyFog = URL_ARGS.get('skyfog') !== '0';
  terraFlags.terrainLight = URL_ARGS.get('ao') !== '0';

  // The view's engine options (D6 floating origin, opaque canvas); `?lwr=0` is the D6 spike's diagnostic switch, never the
  // default. preserveDrawingBuffer: the editor's screenshots and perf captures read the canvas back.
  const lwr = URL_ARGS.get('lwr') !== '0';
  const engine = new Engine(canvas, true, { ...TerraWorldView.preferredEngineOptions, useLargeWorldRendering: lwr, preserveDrawingBuffer: true });
  const scene = new Scene(engine);
  scene.useRightHandedSystem = true; // D12: before anything is created or loaded
  scene.clearColor = new Color4(0, 0, 0, 1);
  scene.fogColor = new Color3();
  scene.skipPointerMovePicking = true;
  const state = readUrlState();

  const schema = await fetchSchema();
  let params: WorldParams = mergeParams(schema.defaults, state.params);
  let seed = state.seed;
  // `?bundle=<base>`: a static baked bundle (world.json + chunks/ under base, e.g. /world/dev-4k-seed3) instead of the dev
  // host's /generate — the game client's path. Regenerate goes back to the host.
  const staticBase = URL_ARGS.get('bundle');
  let world: WorldManifest = staticBase ? await loadManifest(staticBase) : await generate(seed, params);
  let base = staticBase ?? devBundleBase(world.bundle_id);

  // Everything that draws the world (streamer, patches, props, grass, roads, sky, sea, lanterns): the package's world view,
  // the same object the game client composes. KayKit props through the ASSET reader from asset serve (5300; never C:\media).
  const mobile = isMobile();
  const view = await TerraWorldView.create({
    scene, manifest: world, chunkBaseUrl: base, assetBaseUrl: ASSET_SERVE,
    viewDistanceM: state.viewDistanceM ?? (mobile ? 800 : 1500), // phone GPUs: a shorter default unless the URL sets one
    timeOfDay: state.timeOfDay ?? 11,
    grass: URL_ARGS.get('grass') !== '0', // A/B switch for perf windows
  });
  const { streamer, patches, props, grass, sky } = view;

  const markers = new PoiMarkers(scene);
  markers.setWorld(world);
  markers.visible = URL_ARGS.get('markers') === '1';
  window.addEventListener('keydown', (e) => {
    if (e.code === 'KeyM' && !(e.target instanceof HTMLInputElement) && !(e.target instanceof HTMLSelectElement)) markers.visible = !markers.visible;
  });

  // Right-handed Babylon camera: yaw 0 faces −Z (north, D16); negative pitch looks down (measured, recorded in D12).
  const cam0 = state.cam ?? { x: 0, y: 300, z: 0, pitch: -0.35, yaw: 0 };
  const fly = new FlyCamera(scene, canvas, new Vector3(cam0.x, cam0.y, cam0.z), cam0.pitch, cam0.yaw, (x, z) => view.groundAt(x, z));
  fly.seaLevelM = world.sea_level_m;

  const setViewDistance = (m: number) => view.setViewDistance(m);
  // Mobile: touch layout + controls (the shorter default view is set at create).
  if (mobile) setupMobile(fly, canvas);

  const perf = new PerfPanel(document.getElementById('perf')!, engine, scene, streamer, () => fly.camera.position);
  perf.props = props;

  const map = new Map2D(document.body);
  map.onTeleport = (x, z) => {
    fly.camera.position.x = x;
    fly.camera.position.z = z;
    if (!fly.walking) fly.camera.position.y = Math.max(fly.camera.position.y, 150);
  };
  // Sequence guard (review): a slow response for an older world or layer must not overwrite a newer one.
  let mapSeq = 0;
  const loadMap = async () => {
    const mySeq = ++mapSeq;
    const forWorld = world, layer = map.layer;
    try {
      const raster = await fetchMapRaster(base, layer, forWorld.build);
      if (mySeq === mapSeq) await map.setRaster(raster, layer, forWorld);
    } catch (e) {
      if (mySeq === mapSeq) status.textContent = String(e);
    }
  };
  map.onLayerChange = () => void loadMap();
  await loadMap();

  const showStatus = () => {
    const t = world.stats.map((s) => `${s.stage} ${s.ms.toFixed(1)} ms`).join(', ');
    const mode = fly.walking ? 'WALK' : 'FLY';
    status.textContent = `${mode} · bundle ${world.bundle_id} · seed ${world.seed} · ${world.size_m / 1000} km · `
      + `${world.spacing_m} m facets · ${world.chunks_per_side}² chunks · ${t}`;
  };
  // Chained, not replaced: the mobile UI (setupMobile, earlier) also listens (review 2026-11-07: its walk/fly button broke).
  const prevMode = fly.onModeChange;
  fly.onModeChange = (w) => {
    prevMode(w);
    showStatus();
  };
  showStatus();

  const syncUrl = () =>
    writeUrlState({
      seed,
      params,
      cam: { x: fly.camera.position.x, y: fly.camera.position.y, z: fly.camera.position.z, pitch: fly.camera.rotation.x, yaw: fly.camera.rotation.y },
      viewDistanceM: streamer.viewDistanceM,
      timeOfDay: sky.time,
    }, schema.defaults);
  setInterval(syncUrl, 1000);

  // Regenerate is serialised by a sequence number: only the latest request may install its world (review).
  let genSeq = 0;
  const regenerate = async (s: string, p: WorldParams) => {
    const mySeq = ++genSeq;
    try {
      const w = await generate(s, p);
      if (mySeq !== genSeq) return;
      world = w;
      seed = s;
      params = p;
      fly.seaLevelM = world.sea_level_m;
      base = devBundleBase(world.bundle_id);
      view.setWorld(world, base);
      markers.setWorld(world);
      await loadMap();
      showStatus();
      syncUrl();
    } catch (e) {
      if (mySeq === genSeq) status.textContent = String(e);
    }
  };
  // The host lost the bundle (evicted or restarted): plan it again, same id, and carry on streaming.
  streamer.onBundleLost = () => {
    if (base !== devBundleBase(world.bundle_id)) return; // a static bundle: nothing to re-plan
    void generate(seed, params).catch((e: unknown) => (status.textContent = String(e)));
  };

  buildPanel(document.getElementById('panel')!, schema, seed, params, streamer.viewDistanceM, sky.time, {
    regenerate,
    viewDistance: setViewDistance,
    timeOfDay: (h) => sky.setTime(h),
    waterDetail: (l) => (patches.waterDetail = l),
  });

  // GPU frame time (D17, perf-trace >= 0.4): OFF unless the URL says perfGpu=1. A timer query inflates page CPU, so the
  // gating pass runs without it and perf-trace's --gpu-pass re-runs vsync-off with perfGpu=1 for GPU time only.
  const gpuTimer = new GpuTimer((engine as unknown as { _gl: WebGL2RenderingContext })._gl);
  if (new URLSearchParams(location.search).get('perfGpu') === '1') {
    scene.onBeforeRenderObservable.add(() => gpuTimer.begin());
    scene.onAfterRenderObservable.add(() => gpuTimer.end());
  }

  // GL state-change counts (D21, perf-trace --state-pass): only when the URL says perfState=1 (it costs a call per GL call).
  const stateProbe = new URLSearchParams(location.search).get('perfState') === '1'
    ? new StateProbe((engine as unknown as { _gl: WebGL2RenderingContext })._gl)
    : null;
  if (stateProbe) {
    scene.onBeforeRenderObservable.add(() => stateProbe.beginFrame());
    scene.onAfterRenderObservable.add(() => stateProbe.endFrame());
  }

  const probe: Record<string, number> = { cpu: 0, gpu: Number.NaN, drawCalls: 0, chunks: 0, gpuMiB: 0 };

  // Debug/benchmark handle (DevTools and tools/perf-trace); not an API.
  (window as unknown as { terra: unknown }).terra = {
    patches,
    props,
    // Dev checks (GPU parity of the patch shaders against the reference meshes), loaded on demand: never on the runtime path.
    dev: async () => {
      const parity = await import('./dev/patch-parity');
      // The parity tools drive WebGL directly: Babylon's state cache is wiped after every call, even a throwing one.
      const wiped = <A extends unknown[], R>(f: (...a: A) => R) => (...a: A): R => {
        try {
          return f(...a);
        } finally {
          engine.wipeCaches(true);
        }
      };
      return { ...parity, patchParity: wiped(parity.patchParity), waterParity: wiped(parity.waterParity), ...(await import('./dev/zfight')),
        ...(await import('./dev/variant-check')), gl: (engine as unknown as { _gl: WebGL2RenderingContext })._gl, world };
    },
    engine, scene, camera: fly.camera, fly, streamer, perf, setViewDistance, sky, grass,
    /** perf-trace --ready: streaming settled. */
    get idle() {
      const s = streamer.stats;
      return s.loaded > 0 && s.queued === 0 && s.inFlight === 0;
    },
    /** perf-trace --probe: one row per frame (cpu = page CPU around update + render, gpu = GPU execution ms). Cheap: no sorting. */
    frameStats() {
      // One reused object (review: the D17 probe itself must not allocate per frame).
      const s = streamer.stats;
      probe.cpu = perf.lastCpuMs;
      probe.gpu = gpuTimer.last;
      probe.drawCalls = perf.drawCalls;
      probe.chunks = s.loaded;
      probe.gpuMiB = s.gpuBytes / 1048576;
      if (stateProbe) Object.assign(probe, stateProbe.last);
      return probe;
    },
    /** perf-trace --setup: a fixed benchmark viewpoint (seed 7 default world) at a view distance. */
    bench(mode: 'ground' | 'air', viewDistanceM: number) {
      setViewDistance(viewDistanceM);
      fly.walking = mode === 'ground';
      fly.camera.position.set(0, mode === 'ground' ? 50 : 300, 2500);
      fly.camera.rotation.set(mode === 'ground' ? -0.05 : -0.3, 0, 0);
    },
  };

  let mapTick = 0;
  const fwdRay = new Ray(Vector3.Zero(), Vector3.Forward(), 1);
  engine.runRenderLoop(() => {
    // Timed window = the page's frame work only (D17). The 2D map and the perf panel's text run AFTER it (review: they
    // put periodic spikes into p95/p99).
    const t0 = performance.now();
    const c = fly.camera.position;
    view.update(fly.camera); // streaming, props, grass, sea, sky, near/far planes
    scene.render();
    perf.recordCpu(performance.now() - t0);
    perf.tick();
    if ((mapTick++ & 7) === 0) {
      fly.camera.getForwardRayToRef(fwdRay, 1);
      map.draw(c.x, c.z, fwdRay.direction.x, fwdRay.direction.z, streamer.viewDistanceM);
    }
  });
  window.addEventListener('resize', () => engine.resize());
}

main().catch((e: unknown) => {
  document.getElementById('status')!.textContent = `startup failed: ${String(e)}`;
  console.error(e);
});
