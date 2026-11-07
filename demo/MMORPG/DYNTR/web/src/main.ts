// DYNTR editor entry (DYNTR/README.md). TERRA's renderer, imported read-only through @terra, streaming from the DYNTR host;
// DYNTR adds the stamp tool (D1) and the wear view (D3). Never generates terrain (R3): the host bakes, the client renders.

import { Color3, Color4, DirectionalLight, Engine, HemisphericLight, MeshBuilder, Scene, StandardMaterial, Vector3 } from '@babylonjs/core';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { AssetCatalogue } from '@mmorpg/asset';
import { fetchSchema, generate, type WorldManifest, type WorldParams } from '@terra/api';
import { FlyCamera } from '@terra/cameras/fly-camera';
import { buildPanel, mergeParams } from '@terra/editor/panel';
import { readUrlState, writeUrlState } from '@terra/editor/url-state';
import { PerfPanel } from '@terra/perf/perf-panel';
import { PropLayer } from '@terra/render/prop-layer';
import { RoadRibbons } from '@terra/render/roads';
import { Sky } from '@terra/render/sky';
import { TerrainPatches } from '@terra/render/terrain-patch';
import { ChunkStreamer } from '@terra/stream/streamer';
import '@terra/style.css';
import './dyntr.css';

const query = new URLSearchParams(location.search);
const ASSET_SERVE = query.get('assets') ?? 'http://127.0.0.1:5300/';

function roadWidth(p: WorldParams): number {
  const r = p['road'];
  const w = r && typeof r === 'object' && !Array.isArray(r) ? (r as { [k: string]: unknown })['width_m'] : undefined;
  return typeof w === 'number' ? w : 5;
}

async function main(): Promise<void> {
  const canvas = document.getElementById('view') as HTMLCanvasElement;
  const status = document.getElementById('status')!;

  const engine = new Engine(canvas, true, { useLargeWorldRendering: true, preserveDrawingBuffer: true, stencil: false });
  const scene = new Scene(engine);
  scene.useRightHandedSystem = true; // D12: before anything is created or loaded
  scene.clearColor = new Color4(0, 0, 0, 1);
  scene.fogColor = new Color3();
  scene.skipPointerMovePicking = true;

  const hemi = new HemisphericLight('sky', new Vector3(0, 1, 0), scene);
  const sun = new DirectionalLight('sun', new Vector3(0, -1, 0), scene);
  const sky = new Sky(scene, sun, hemi);
  const state = readUrlState();
  sky.setTime(state.timeOfDay ?? 11);

  const terrainMat = new StandardMaterial('terrain', scene);
  terrainMat.diffuseColor = Color3.White();
  terrainMat.specularColor = Color3.Black();
  const waterMat = new StandardMaterial('water', scene);
  waterMat.disableLighting = true;
  waterMat.emissiveColor = new Color3(0.24, 0.48, 0.7);
  waterMat.alpha = 0.8;
  waterMat.backFaceCulling = false;
  waterMat.zOffset = -2;
  waterMat.zOffsetUnits = -4;
  sky.dimEmissive(waterMat);

  const schema = await fetchSchema();
  let params: WorldParams = mergeParams(schema.defaults, state.params);
  let seed = state.seed;
  let world: WorldManifest = await generate(seed, params);

  const patches = new TerrainPatches(scene, terrainMat, waterMat);
  const streamer = new ChunkStreamer(scene, world, patches);
  const props = new PropLayer(scene);
  props.setWorld(world);
  registerBuiltInLoaders();
  AssetCatalogue.load(ASSET_SERVE).then((c) => props.setCatalogue(c), (e) => console.warn(`[DYNTR] no asset catalogue: ${String(e)}`));
  const roads = new RoadRibbons(scene);
  roads.setWorld(world, roadWidth(params));

  const cam0 = state.cam ?? { x: 0, y: 300, z: 0, pitch: -0.35, yaw: 0 };
  const fly = new FlyCamera(scene, canvas, new Vector3(cam0.x, cam0.y, cam0.z), cam0.pitch, cam0.yaw, (x, z) => streamer.groundAt(x, z));
  fly.seaLevelM = world.sea_level_m;

  const sea = MeshBuilder.CreateGround('sea', { width: 1, height: 1 }, scene);
  const seaMat = new StandardMaterial('sea', scene);
  seaMat.diffuseColor = new Color3(0.2, 0.42, 0.62);
  seaMat.specularColor = new Color3(0.15, 0.15, 0.15);
  seaMat.alpha = 0.82;
  seaMat.zOffset = 2;
  seaMat.zOffsetUnits = 4;
  sea.material = seaMat;
  sea.isPickable = false;

  const setViewDistance = (m: number) => {
    streamer.viewDistanceM = m;
    fly.camera.maxZ = m + 1000;
    scene.fogStart = m * 0.6;
    scene.fogEnd = m;
    sea.scaling.set(m * 2.2, 1, m * 2.2);
  };
  setViewDistance(state.viewDistanceM ?? 1500);

  const perf = new PerfPanel(document.getElementById('perf')!, engine, scene, streamer, () => fly.camera.position);
  perf.props = props;

  const showStatus = () => {
    const mode = fly.walking ? 'WALK' : 'FLY';
    status.textContent = `DYNTR · ${mode} · bundle ${world.bundle_id} · seed ${world.seed} · ${world.size_m / 1000} km · ${world.chunks_per_side}² chunks`;
  };
  fly.onModeChange = showStatus;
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
      props.setWorld(world);
      roads.setWorld(world, roadWidth(params));
      showStatus();
      syncUrl();
    } catch (e) {
      if (mySeq === genSeq) status.textContent = String(e);
    }
  };
  streamer.onBundleLost = () => void generate(seed, params).catch((e: unknown) => (status.textContent = String(e)));

  buildPanel(document.getElementById('panel')!, schema, seed, params, streamer.viewDistanceM, sky.time, {
    regenerate,
    viewDistance: setViewDistance,
    timeOfDay: (h) => sky.setTime(h),
  });

  // Debug/benchmark handle (DevTools, screenshots); not an API.
  (window as unknown as { dyntr: unknown }).dyntr = {
    engine, scene, camera: fly.camera, fly, streamer, props, patches, sky, setViewDistance,
    get world() {
      return world;
    },
    get idle() {
      const s = streamer.stats;
      return s.loaded > 0 && s.queued === 0 && s.inFlight === 0;
    },
  };

  engine.runRenderLoop(() => {
    const t0 = performance.now();
    const c = fly.camera.position;
    streamer.update(c.x, c.y, c.z);
    sea.position.set(c.x, world.sea_level_m, c.z);
    props.update(streamer, c.x, c.y, c.z);
    const gy = streamer.groundAt(c.x, c.z);
    const above = c.y - Math.max(Number.isNaN(gy) ? world.sea_level_m : gy, world.sea_level_m);
    fly.camera.minZ = Math.min(6, Math.max(0.25, above * 0.02));
    sky.update(c.y, world.sea_level_m, streamer.viewDistanceM);
    scene.render();
    perf.recordCpu(performance.now() - t0);
    perf.tick();
  });
  window.addEventListener('resize', () => engine.resize());
}

main().catch((e: unknown) => {
  document.getElementById('status')!.textContent = `startup failed: ${String(e)}`;
  console.error(e);
});
