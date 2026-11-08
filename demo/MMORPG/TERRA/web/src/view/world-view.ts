// The TERRA world view (CLINT ask 1, doc/design/CLINT/README.md §3, §8): everything the editor's main.ts composed to draw a
// world — chunk streamer, terrain and water patches, props, grass, roads, sky, sea, lantern lights and their materials —
// behind one object the game client builds on its own Engine and Scene. Editor panels, the 2D map, the fly camera and the
// perf panel stay in the editor.
//
// Rules (R5): no window/DOM listener and no URL read in here; the editor's ?grass= / ?skyfog= / ?ao= switches are options or
// terraFlags (process-wide, set before create). The caller owns the Engine, the Scene and the camera.

import {
  type Camera, Color3, DirectionalLight, type EngineOptions, HemisphericLight, type Mesh, MeshBuilder, type Scene, StandardMaterial, Vector3,
} from '@babylonjs/core';
import { AssetCatalogue } from '@mmorpg/asset';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { bundleChunkUrl, type FetchBytes, type WorldManifest, type WorldParams } from '../bundle/manifest';
import { GrassLayer } from '../render/grass-layer';
import { LanternLights, MAX_LIGHTS } from '../render/lantern-lights';
import { PropLayer } from '../render/prop-layer';
import { RoadLayer } from '../render/road-layer';
import { Sky } from '../render/sky';
import { TerrainPatches } from '../render/terrain-patch';
import { ChunkStreamer } from '../stream/streamer';

export interface WorldViewOptions {
  scene: Scene;
  manifest: WorldManifest;
  /** Bundle base URL: chunks are fetched from `<base>/chunks/<cx>_<cz>.bin`. Dev host: `/api/bundles/<bundle_id>`. */
  chunkBaseUrl: string;
  /** Asset serve base (catalogue + models). Ignored when `catalogue` is given. Null: placeholders only. */
  assetBaseUrl: string | null;
  /**
   * Chunk bytes through the caller (CLINT D26: its persistent store), called on the main thread with the chunk URL (same URLs
   * as without it, `?b=<build>` included); the bytes are transferred to the decode worker. Kept across setWorld. Absent: the
   * worker fetches. The view keeps the timeout and the retry/backoff around either path.
   */
  fetchBytes?: FetchBytes;
  /** An already loaded catalogue, shared with the caller (MOTOR colliders read the same one). */
  catalogue?: AssetCatalogue;
  /** Default 1500 m (M5 verdict: 6 km desktop, 800 m mobile). */
  viewDistanceM?: number;
  /** Hours, 0–24. Default 11. */
  timeOfDay?: number;
  /** Near-camera grass (default true). */
  grass?: boolean;
  /**
   * The view sets the camera's near/far planes each update (near follows the eye's height above the ground: depth precision
   * against a far view distance; far = view distance + 1 km). Default true.
   */
  manageClipPlanes?: boolean;
}

/** Per-frame numbers, one reused object (no allocation per read). */
export interface WorldViewStats {
  chunksLoaded: number;
  chunksInFlight: number;
  chunksQueued: number;
  /** Streaming settled: chunks loaded and none queued or in flight. */
  idle: boolean;
  /** CPU bytes of the resident chunk tiles, MiB. */
  tileMiB: number;
  /** Request → first frame drawn of the latest chunk, ms (0 before the first). */
  chunkLatencyMs: number;
  chunkFailures: number;
  propDraws: number;
  grassDraws: number;
  grassDrawn: number;
  /** Prop model loads in flight, and instances still drawn as placeholders: 0 and 0 = the props around the camera are final. */
  propLoads: number;
  propPlaceholders: number;
}

/** Road width from the params the bundle was generated with (road.width_m), default 5 m. */
function roadWidth(p: WorldParams): number {
  const r = p['road'];
  const w = r && typeof r === 'object' && !Array.isArray(r) ? (r as { [k: string]: unknown })['width_m'] : undefined;
  return typeof w === 'number' ? w : 5;
}

let loadersRegistered = false;

export class TerraWorldView {
  /**
   * Engine options the view is built and measured with: 64-bit CPU matrices + floating origin (D6), an opaque canvas (the
   * impostors write coverage into alpha), no stencil. The scene must be right-handed (`scene.useRightHandedSystem = true`,
   * set before anything is created, D12).
   */
  static readonly preferredEngineOptions: EngineOptions = { useLargeWorldRendering: true, alpha: false, stencil: false };

  /**
   * Builds the view. Create it BEFORE adding lights of your own: the terrain uses MAX_LIGHTS (sun + hemisphere + the lantern
   * pool) and the lantern pool refuses a scene that already holds more. Every Standard/PBR material created afterwards gets
   * the sky fog (one fog for the whole frame), unless terraFlags.skyFog was false.
   */
  static async create(o: WorldViewOptions): Promise<TerraWorldView> {
    if (!o.scene.useRightHandedSystem) throw new Error('TerraWorldView: the scene must be right-handed (scene.useRightHandedSystem = true)');
    let catalogue = o.catalogue ?? null;
    if (!catalogue && o.assetBaseUrl) {
      try {
        catalogue = await AssetCatalogue.load(o.assetBaseUrl);
      } catch (e) {
        console.warn(`[TERRA] no asset catalogue at ${o.assetBaseUrl}: placeholders only (${String(e)})`);
      }
    }
    return new TerraWorldView(o, catalogue);
  }

  readonly scene: Scene;
  /** The directional light: the sun by day, the moon at night (use it for the caller's shadows). */
  readonly sun: DirectionalLight;
  readonly hemi: HemisphericLight;
  readonly sky: Sky;
  readonly terrainMaterial: StandardMaterial;
  readonly waterMaterial: StandardMaterial;
  readonly patches: TerrainPatches;
  readonly streamer: ChunkStreamer;
  readonly props: PropLayer;
  readonly lanterns: LanternLights;
  readonly grass: GrassLayer;
  readonly roads: RoadLayer;
  readonly sea: Mesh;
  readonly stats: WorldViewStats = {
    chunksLoaded: 0, chunksInFlight: 0, chunksQueued: 0, idle: false, tileMiB: 0, chunkLatencyMs: 0, chunkFailures: 0,
    propDraws: 0, grassDraws: 0, grassDrawn: 0, propLoads: 0, propPlaceholders: 0,
  };
  manageClipPlanes: boolean;
  private world: WorldManifest;
  private base: string;
  private disposed = false;

  private constructor(o: WorldViewOptions, catalogue: AssetCatalogue | null) {
    const scene = o.scene;
    this.scene = scene;
    this.world = o.manifest;
    this.base = o.chunkBaseUrl;
    this.manageClipPlanes = o.manageClipPlanes ?? true;

    // Item 4: the sky dome, sky-coloured fog and the day ramp drive both lights. Before any material (the fog plugin).
    this.hemi = new HemisphericLight('terra_sky', new Vector3(0, 1, 0), scene);
    this.sun = new DirectionalLight('terra_sun', new Vector3(0, -1, 0), scene);
    this.sky = new Sky(scene, this.sun, this.hemi);
    this.sky.setTime(o.timeOfDay ?? 11);

    // D24: terrain and water are patch meshes whose shaders read the chunk texture arrays.
    const terrain = new StandardMaterial('terra_terrain', scene);
    terrain.diffuseColor = Color3.White();
    terrain.specularColor = Color3.Black();
    terrain.maxSimultaneousLights = MAX_LIGHTS; // 4c: sun + hemisphere + the lantern pool
    this.terrainMaterial = terrain;

    // Lakes and rivers: unlit + emissive (dimmed with the light level by the sky).
    const water = new StandardMaterial('terra_water', scene);
    water.disableLighting = true;
    water.emissiveColor = new Color3(0.24, 0.48, 0.7);
    water.alpha = 0.8;
    water.backFaceCulling = false;
    // Lakes and rivers win near-coplanar ties against the terrain (polygon offset towards the camera).
    water.zOffset = -2;
    water.zOffsetUnits = -4;
    water.forceDepthWrite = true; // hides the sea plane under standing water (the sea's alphaIndex below)
    this.sky.dimEmissive(water);
    this.waterMaterial = water;

    this.patches = new TerrainPatches(scene, terrain, water);
    this.streamer = new ChunkStreamer(scene, this.world, this.patches);
    this.streamer.chunkUrlFor = (_id, cx, cz, build) => bundleChunkUrl(this.base, cx, cz, build);
    this.streamer.fetchBytes = o.fetchBytes ?? null;

    this.props = new PropLayer(scene);
    this.props.setWorld(this.world);
    this.lanterns = new LanternLights(scene);
    this.props.lanterns = this.lanterns;
    this.grass = new GrassLayer(scene);
    this.grass.enabled = o.grass ?? true;
    this.grass.setWorld(this.world, roadWidth(this.world.params));
    if (catalogue) {
      if (!loadersRegistered) {
        registerBuiltInLoaders(); // glTF through the ASSET reader
        loadersRegistered = true;
      }
      this.props.setCatalogue(catalogue);
      this.grass.setCatalogue(catalogue);
    }
    // Item 6 (D25): roads are a terrain layer (a field read by the terrain material), no road geometry.
    this.roads = new RoadLayer(scene, terrain);
    this.roads.setWorld(this.world, roadWidth(this.world.params));

    // Sea: one plane at sea level following the camera.
    const sea = MeshBuilder.CreateGround('terra_sea', { width: 1, height: 1 }, scene);
    const seaMat = new StandardMaterial('terra_sea', scene);
    seaMat.diffuseColor = new Color3(0.2, 0.42, 0.62);
    seaMat.specularColor = new Color3(0.15, 0.15, 0.15);
    seaMat.alpha = 0.82;
    // The sea loses ties against flat beaches (offset away from the camera).
    seaMat.zOffset = 2;
    seaMat.zOffsetUnits = 4;
    sea.material = seaMat;
    sea.isPickable = false;
    // Transparent meshes sort by alphaIndex first: lake and river water (alphaIndex 0, writing depth) draw before the sea,
    // so the sea plane never shows through water standing above it.
    sea.alphaIndex = 1;
    this.sea = sea;

    this.setViewDistance(o.viewDistanceM ?? 1500);
  }

  get manifest(): WorldManifest {
    return this.world;
  }

  get viewDistanceM(): number {
    return this.streamer.viewDistanceM;
  }

  get timeOfDay(): number {
    return this.sky.time;
  }

  /** Streaming radius and the scene's fog with it. */
  setViewDistance(m: number): void {
    this.streamer.viewDistanceM = m;
    this.scene.fogStart = m * 0.6;
    this.scene.fogEnd = m;
    this.sea.scaling.set(m * 2.2, 1, m * 2.2);
  }

  /** Hours, 0–24: sun, moon, sky, fog colour, lantern glow. */
  setTime(hours: number): void {
    this.sky.setTime(hours);
  }

  /** Lake/river shading detail 1–4 (default 2). */
  setWaterDetail(level: number): void {
    this.patches.waterDetail = level;
  }

  /** Switches to another bundle (same view, everything streamed again). */
  setWorld(manifest: WorldManifest, chunkBaseUrl: string): void {
    this.streamer.setWorld(manifest); // throws before dropping anything when the renderer cannot draw it
    this.world = manifest;
    this.base = chunkBaseUrl;
    this.props.setWorld(manifest);
    this.roads.setWorld(manifest, roadWidth(manifest.params));
    this.grass.setWorld(manifest, roadWidth(manifest.params));
  }

  /** LOD-0 render ground height at world (x, z), NaN where not loaded at LOD 0. Cosmetic: prediction uses MOTOR's world. */
  groundAt(x: number, z: number): number {
    return this.streamer.groundAt(x, z);
  }

  /** Once per frame, before scene.render(): streams around the camera, rebuilds props and grass, follows the sky. */
  update(camera: Camera): void {
    if (this.disposed) return;
    const c = camera.position, w = this.world;
    this.streamer.update(c.x, c.y, c.z);
    this.sea.position.set(c.x, w.sea_level_m, c.z);
    this.props.update(this.streamer, c.x, c.y, c.z);
    this.lanterns.update();
    this.grass.update(this.streamer, c.x, c.y, c.z);
    if (this.manageClipPlanes) {
      // Depth precision: a 24-bit buffer resolves ~d² / (near · 2²⁴); the near plane follows the eye's height above the
      // ground (0.25 m when walking, up to 6 m high up).
      const gy = this.streamer.groundAt(c.x, c.z);
      const above = c.y - Math.max(Number.isNaN(gy) ? w.sea_level_m : gy, w.sea_level_m);
      camera.minZ = Math.min(6, Math.max(0.25, above * 0.02));
      camera.maxZ = this.streamer.viewDistanceM + 1000;
    }
    this.sky.update(c.y, w.sea_level_m, this.streamer.viewDistanceM);
    const s = this.streamer.stats, st = this.stats;
    st.chunksLoaded = s.loaded;
    st.chunksInFlight = s.inFlight;
    st.chunksQueued = s.queued;
    st.idle = s.loaded > 0 && s.queued === 0 && s.inFlight === 0;
    st.tileMiB = s.gpuBytes / 1048576;
    st.chunkLatencyMs = s.latenciesMs.length > 0 ? s.latenciesMs[s.latenciesMs.length - 1]! : 0;
    st.chunkFailures = s.failures;
    st.propDraws = this.props.kitDraws + this.props.impostorDraws + this.props.placeholderDraws;
    st.grassDraws = this.grass.draws;
    st.grassDrawn = this.grass.drawn;
    st.propLoads = this.props.loadsInFlight;
    st.propPlaceholders = this.props.placeholdersDrawn;
  }

  /** Releases everything the view created (workers, meshes, textures, materials, lights). Idempotent. */
  dispose(): void {
    if (this.disposed) return;
    this.disposed = true;
    this.streamer.dispose();
    this.props.dispose();
    this.grass.dispose();
    this.roads.dispose();
    this.lanterns.dispose();
    this.patches.dispose();
    this.sea.dispose(false, true);
    this.terrainMaterial.dispose(true, true);
    this.waterMaterial.dispose(true, true);
    this.sky.dispose();
    this.sun.dispose();
    this.hemi.dispose();
  }
}
