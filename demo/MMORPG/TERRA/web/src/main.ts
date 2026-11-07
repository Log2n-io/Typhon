// TERRA editor entry (README §5.2). Renders bundles from the dev host; never generates (R3).

import { Color3, Color4, DirectionalLight, Engine, HemisphericLight, MeshBuilder, Ray, Scene, StandardMaterial, Vector3 } from '@babylonjs/core';
import { GpuTimer } from '../../../tools/perf-trace/browser/gpu-timer';
import { StateProbe } from '../../../tools/perf-trace/browser/state-probe';
import { fetchSchema, generate, type WorldManifest, type WorldParams } from './api';
import { FlyCamera } from './cameras/fly-camera';
import { fetchMapRaster, Map2D } from './editor/map2d';
import { buildPanel, mergeParams } from './editor/panel';
import { isMobile, setupMobile } from './editor/mobile';
import { readUrlState, writeUrlState } from './editor/url-state';
import { PerfPanel } from './perf/perf-panel';
import { GrassLayer } from './render/grass-layer';
import { PoiMarkers } from './render/poi-markers';
import { PropLayer } from './render/prop-layer';
import { AssetCatalogue } from '@mmorpg/asset';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';

const ASSET_SERVE = new URLSearchParams(location.search).get('assets') ?? `${location.origin}/asset-serve/`; // proxied to 5300 (vite.config)
import { RoadLayer } from './render/road-layer';
import { LanternLights, MAX_LIGHTS } from './render/lantern-lights';
import { Sky } from './render/sky';
import { TerrainPatches } from './render/terrain-patch';
import { ChunkStreamer } from './stream/streamer';

/** Road width from the params actually used (road.width_m), for the ribbons. */
function roadWidth(p: WorldParams): number {
  const r = p['road'];
  const w = r && typeof r === 'object' && !Array.isArray(r) ? (r as { [k: string]: unknown })['width_m'] : undefined;
  return typeof w === 'number' ? w : 5;
}

async function main(): Promise<void> {
  const canvas = document.getElementById('view') as HTMLCanvasElement;
  const status = document.getElementById('status')!;

  // D6: 64-bit CPU matrices + floating origin. WebGL2 (Babylon's default when available).
  // `?lwr=0` turns it off: a diagnostic switch for the D6 spike, never the default.
  const lwr = new URLSearchParams(location.search).get('lwr') !== '0';
  // alpha: false: an opaque canvas. The impostor shaders write coverage into alpha (for alpha-to-coverage); with an alpha
  // canvas the page composited those edges over its background, so fully fogged trees showed as light specks in the sky.
  const engine = new Engine(canvas, true, { useLargeWorldRendering: lwr, preserveDrawingBuffer: true, stencil: false, alpha: false });
  const scene = new Scene(engine);
  scene.useRightHandedSystem = true; // D12: before anything is created or loaded
  scene.clearColor = new Color4(0, 0, 0, 1);
  scene.fogColor = new Color3();
  scene.skipPointerMovePicking = true;

  // Item 4: the sky dome, sky-coloured fog and the day ramp drive both lights (render/sky.ts). Before any material.
  const hemi = new HemisphericLight('sky', new Vector3(0, 1, 0), scene);
  const sun = new DirectionalLight('sun', new Vector3(0, -1, 0), scene);
  const sky = new Sky(scene, sun, hemi);
  const state = readUrlState();
  sky.setTime(state.timeOfDay ?? 11);

  // D24: terrain and water are patch meshes whose shaders read the chunk texture arrays (render/terrain-patch.ts).
  const terrainMat = new StandardMaterial('terrain', scene);
  terrainMat.diffuseColor = Color3.White();
  terrainMat.specularColor = Color3.Black();
  terrainMat.maxSimultaneousLights = MAX_LIGHTS; // 4c: sun + hemisphere + the lantern pool

  const schema = await fetchSchema();
  let params: WorldParams = mergeParams(schema.defaults, state.params);
  let seed = state.seed;
  let world: WorldManifest = await generate(seed, params);

  // Lakes and rivers (per-chunk water posts). Unlit + emissive: no normals needed, cheap, reads as water at this stage.
  const waterMat = new StandardMaterial('water', scene);
  waterMat.disableLighting = true;
  waterMat.emissiveColor = new Color3(0.24, 0.48, 0.7);
  waterMat.alpha = 0.8;
  waterMat.backFaceCulling = false;
  // Z-fight fix (2026-11-06): lakes and rivers win near-coplanar ties against the terrain (polygon offset towards the camera).
  waterMat.zOffset = -2;
  waterMat.zOffsetUnits = -4;
  waterMat.forceDepthWrite = true; // hides the sea plane under standing water (see the sea's alphaIndex below)
  sky.dimEmissive(waterMat);

  const patches = new TerrainPatches(scene, terrainMat, waterMat);
  const streamer = new ChunkStreamer(scene, world, patches);
  const markers = new PoiMarkers(scene);
  markers.setWorld(world);
  markers.visible = new URLSearchParams(location.search).get('markers') === '1';
  window.addEventListener('keydown', (e) => {
    if (e.code === 'KeyM' && !(e.target instanceof HTMLInputElement) && !(e.target instanceof HTMLSelectElement)) markers.visible = !markers.visible;
  });
  const props = new PropLayer(scene);
  props.setWorld(world);
  // KayKit props through the ASSET reader, from asset serve (5300; never C:\media). Without it, placeholders stay.
  registerBuiltInLoaders();
  // Item 4b: near-camera grass, tinted from the ground; `?grass=0` turns it off (A/B switch for perf windows).
  // 4c: the nearest lanterns light the ground at night (pool of point lights), all of them glow (kit-draw GlowPlugin).
  const lanterns = new LanternLights(scene);
  props.lanterns = lanterns;
  const grass = new GrassLayer(scene);
  grass.enabled = new URLSearchParams(location.search).get('grass') !== '0';
  grass.setWorld(world, roadWidth(params));
  AssetCatalogue.load(ASSET_SERVE).then((c) => {
    props.setCatalogue(c);
    grass.setCatalogue(c);
  }, (e) => console.warn(`[TERRA] no asset catalogue: ${String(e)}`));
  // Item 6 (D25): roads are a terrain layer (a distance field read by the terrain material), no road geometry.
  const roads = new RoadLayer(scene, terrainMat);
  roads.setWorld(world, roadWidth(params));

  // Right-handed Babylon camera: yaw 0 faces −Z (north, D16); negative pitch looks down (measured, recorded in D12).
  const cam0 = state.cam ?? { x: 0, y: 300, z: 0, pitch: -0.35, yaw: 0 };
  const fly = new FlyCamera(scene, canvas, new Vector3(cam0.x, cam0.y, cam0.z), cam0.pitch, cam0.yaw, (x, z) => streamer.groundAt(x, z));
  fly.seaLevelM = world.sea_level_m;

  // Sea: one plane at sea level following the camera. Per-chunk lake/river water arrives with M2's water posts.
  const sea = MeshBuilder.CreateGround('sea', { width: 1, height: 1 }, scene);
  const seaMat = new StandardMaterial('sea', scene);
  seaMat.diffuseColor = new Color3(0.2, 0.42, 0.62);
  seaMat.specularColor = new Color3(0.15, 0.15, 0.15);
  seaMat.alpha = 0.82;
  // The sea loses ties against flat beaches (offset away from the camera); lakes and rivers never overlap it (shader rule).
  seaMat.zOffset = 2;
  seaMat.zOffsetUnits = 4;
  sea.material = seaMat;
  sea.isPickable = false;
  // Transparent meshes sort by alphaIndex first (default MAX_VALUE): lake and river water (alphaIndex 0, writing depth) draw
  // before the sea, so the sea plane fails the depth test under any water standing above it — a lake whose bed dips under sea
  // level shows only its own water (2026-11-07).
  sea.alphaIndex = 1;

  const setViewDistance = (m: number) => {
    streamer.viewDistanceM = m;
    fly.camera.maxZ = m + 1000;
    scene.fogStart = m * 0.6;
    scene.fogEnd = m;
    sea.scaling.set(m * 2.2, 1, m * 2.2);
  };
  // Mobile: touch layout + controls, and a shorter default view (phone GPUs) unless the URL sets one.
  const mobile = isMobile();
  if (mobile) setupMobile(fly, canvas);
  setViewDistance(state.viewDistanceM ?? (mobile ? 800 : 1500));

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
      const raster = await fetchMapRaster(forWorld.bundle_id, layer, forWorld.build);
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
      streamer.setWorld(world);
      markers.setWorld(world);
      props.setWorld(world);
      roads.setWorld(world, roadWidth(params));
      grass.setWorld(world, roadWidth(params));
      await loadMap();
      showStatus();
      syncUrl();
    } catch (e) {
      if (mySeq === genSeq) status.textContent = String(e);
    }
  };
  // The host lost the bundle (evicted or restarted): plan it again, same id, and carry on streaming.
  streamer.onBundleLost = () => void generate(seed, params).catch((e: unknown) => (status.textContent = String(e)));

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
    streamer.update(c.x, c.y, c.z);
    sea.position.set(c.x, world.sea_level_m, c.z);
    props.update(streamer, c.x, c.y, c.z);
    lanterns.update();
    grass.update(streamer, c.x, c.y, c.z);
    // Depth precision (z-fight fix): a 24-bit depth buffer resolves ~d² / (near · 2²⁴); near = 0.25 m against a 9 km far plane
    // left ~0.24 m at 1 km and ~15 m at 8 km. The near plane follows the eye's height above the ground (walking keeps 0.25 m).
    const gy = streamer.groundAt(c.x, c.z);
    const above = c.y - Math.max(Number.isNaN(gy) ? world.sea_level_m : gy, world.sea_level_m);
    fly.camera.minZ = Math.min(6, Math.max(0.25, above * 0.02));
    sky.update(c.y, world.sea_level_m, streamer.viewDistanceM);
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
