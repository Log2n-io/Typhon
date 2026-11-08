// ClientApp: owns everything of one client instance (R5: no global state). Design §2.

import { type Camera, Color3, Color4, Engine, Scene, SceneInstrumentation, TargetCamera, Vector3 } from '@babylonjs/core';
import { AssetCatalogue } from '@mmorpg/asset';
import { CharacterLayer, type Hero } from '@mmorpg/avatr';
import { loadManifest, TerraWorldView, type WorldManifest } from '@mmorpg/terra';
import { createFreeCamera } from './camera/free-camera';
import { OrbitRig, type Vec3 } from './camera/orbit';
import { f, Hud, SampleRing } from './hud/hud';
import { Intent } from './input/intent';
import { OfflineShard } from './net/offline';
import { HeroLoop, spawnAt } from './sim/hero-loop';
import { type AssetStore, type FetchBytes, networkFetch } from './store/asset-store';
import { openAssetStore } from './store/open';
import { buildColliderTable, MotorRing } from './world/motor-ring';

export interface ClientConfig {
  /** Static bundle base (TERRA bake-all layout). Later announced by the server (bundle_id + build). */
  worldBase: string;
  /** Asset serve base (catalogue + GLBs + KTX2). */
  assetBase: string;
  /** `?free=1`: the M1 free camera, no hero. */
  free: boolean;
  /** Free-camera start. Default: town 1 of dev-8k-seed1, looking north. */
  cam: { x: number; y: number; z: number; yaw: number; pitch: number };
  /** Hero spawn (offline mode; the server sends it from M3). Default: town 1 plaza. */
  spawn: { x: number; z: number };
  /** Offline loopback fault injection: one-way latency (ms) and % of inputs one tick late. */
  lagMs: number;
  lossPct: number;
  /** Hero appearance seed (until CHARS exists). */
  look: number;
  viewDistanceM: number;
}

export function readConfig(loc: Location): ClientConfig {
  const q = new URLSearchParams(loc.search);
  const num = (k: string, d: number) => {
    const v = q.get(k);
    return v === null || !Number.isFinite(Number(v)) ? d : Number(v);
  };
  return {
    worldBase: `${loc.origin}/world/${q.get('world') ?? 'dev-8k-seed1'}`,
    assetBase: q.get('assets') ?? `${loc.origin}/asset-serve/`,
    free: q.get('free') === '1',
    cam: { x: num('x', -512), y: num('y', 90), z: num('z', -2380), yaw: num('yaw', 0), pitch: num('pitch', -0.2) },
    spawn: { x: num('sx', -512), z: num('sz', -2496) },
    lagMs: num('lag', 0),
    lossPct: num('loss', 0),
    look: num('look', 3),
    viewDistanceM: num('view', 1500),
  };
}

/** Unversioned names (pointers) are mutable: network first, stored copy when offline. Everything else is immutable (D10). */
function isImmutable(key: string): boolean {
  const path = key.split('?')[0]!;
  return !(path.endsWith('/world.json') || path.endsWith('/catalogue.json'));
}

const decoder = new TextDecoder();

/** The ASSET reader's injected fetch, served from the store. */
function catalogueFetch(get: FetchBytes) {
  return async (url: string) => {
    try {
      const bytes = await get(url);
      return { ok: true, status: 200, json: async () => JSON.parse(decoder.decode(bytes)) as unknown };
    } catch (e) {
      console.warn(`[CLINT] ${url}: ${String(e)}`);
      return { ok: false, status: 0, json: async () => null as unknown };
    }
  };
}

/** The hero side of the app (M2): prediction ring, input, offline shard, AVATR hero, third-person rig. */
interface Game {
  ring: MotorRing;
  rig: OrbitRig;
  intent: Intent;
  layer: CharacterLayer;
  hero: Hero;
  loop: HeroLoop | null; // null until the spawn ring is resident
  shard: OfflineShard | null;
}

export class ClientApp {
  private readonly frameMs = new SampleRing(240);
  private fps = 0;
  private lastMs = NaN;
  private readonly eye: Vec3 = { x: 0, y: 0, z: 0 };
  private readonly pivot = new Vector3();

  private constructor(
    readonly cfg: ClientConfig,
    readonly engine: Engine,
    readonly scene: Scene,
    readonly store: AssetStore,
    readonly world: TerraWorldView,
    readonly camera: Camera,
    readonly game: Game | null,
    private readonly hud: Hud,
    private readonly instr: SceneInstrumentation,
  ) {}

  static async start(canvas: HTMLCanvasElement, hudEl: HTMLElement, cfg: ClientConfig): Promise<ClientApp> {
    // §1: D6 large-world rendering, opaque canvas, no stencil; the flags live in one place (TERRA).
    const engine = new Engine(canvas, true, { ...TerraWorldView.preferredEngineOptions, alpha: false });
    const scene = new Scene(engine);
    scene.useRightHandedSystem = true; // D12: before anything is created or loaded
    scene.clearColor = new Color4(0, 0, 0, 1);
    scene.fogColor = new Color3();
    scene.skipPointerMovePicking = true;

    const store = await openAssetStore({ net: networkFetch(), origin: location.origin, isImmutable, now: () => Date.now() });
    const get = store.fetchBytes;
    const manifest = await loadManifest(cfg.worldBase, get);
    const catalogue = await AssetCatalogue.load(cfg.assetBase, { fetch: catalogueFetch(get) }).catch((e: unknown) => {
      console.warn(`[CLINT] no asset catalogue (${String(e)}): placeholders only`);
      return null;
    });

    // TERRA's view first: it owns the sun, the sky and the lantern light pool (integration note 1).
    const world = await TerraWorldView.create({
      scene,
      manifest,
      chunkBaseUrl: cfg.worldBase,
      fetchBytes: get, // D26: chunks through the store
      assetBaseUrl: null,
      ...(catalogue ? { catalogue } : {}),
      viewDistanceM: cfg.viewDistanceM,
    });

    let camera: Camera;
    let game: Game | null = null;
    if (cfg.free || !catalogue) {
      camera = createFreeCamera(scene, canvas, cfg.cam);
    } else {
      const tp = new TargetCamera('third-person', new Vector3(cfg.spawn.x, 20, cfg.spawn.z + 10), scene);
      tp.fov = (60 * Math.PI) / 180;
      camera = tp;
      const rig = new OrbitRig();
      const layer = await CharacterLayer.create(scene, { catalogue, shadows: null });
      const look = layer.appearance(cfg.look);
      await layer.preload([look.model]);
      const hero = await layer.createHero(look.model, look.colours);
      const table = await buildColliderTable(manifest, catalogue); // descriptors through the store (D26)
      const ring = new MotorRing(manifest, cfg.worldBase, get, table);
      game = { ring, rig, intent: new Intent(canvas, rig), layer, hero, loop: null, shard: null };
    }
    scene.activeCamera = camera;

    const instr = new SceneInstrumentation(scene);
    instr.captureFrameTime = false;
    const hud = new Hud(hudEl);
    const app = new ClientApp(cfg, engine, scene, store, world, camera, game, hud, instr);
    app.wireHud(manifest);
    window.addEventListener('keydown', (e) => e.code === 'F3' && (e.preventDefault(), hud.toggle()));
    window.addEventListener('resize', () => engine.resize());
    engine.runRenderLoop(() => app.frame(performance.now()));
    return app;
  }

  /** One frame (§2): hero loop, camera, world, characters, render, HUD. Page CPU = wall time of all of it (D17). */
  frame(nowMs: number): void {
    const t0 = performance.now();
    const dtS = Number.isNaN(this.lastMs) ? 0 : Math.min(0.25, (nowMs - this.lastMs) / 1000);
    this.lastMs = nowMs;
    if (this.game) this.gameFrame(this.game, nowMs, dtS);
    this.world.update(this.camera);
    this.game?.layer.update(this.camera, dtS);
    this.scene.render();
    this.frameMs.push(performance.now() - t0);
    this.fps = this.engine.getFps();
    this.hud.update(nowMs);
  }

  private gameFrame(g: Game, nowMs: number, dtS: number): void {
    if (!g.loop) {
      const { x, z } = this.cfg.spawn;
      g.ring.update(x, z);
      if (!g.ring.ready(x, z)) return;
      const spawn = spawnAt(x, z, g.ring.groundAt(x, z));
      const lagTicks = Math.round(this.cfg.lagMs / (1000 / 30));
      g.shard = new OfflineShard(g.ring.world, spawn, 0, lagTicks, this.cfg.lossPct);
      g.loop = new HeroLoop(g.ring, g.shard, spawn, 0, () => g.intent.sample());
    }
    const loop = g.loop;
    loop.frame(nowMs);
    const r = loop.render;
    g.hero.set(r.x, r.y, r.z, r.fx, r.fz, r.vx, r.vz, r.mode, r.flags);
    const eye = g.rig.update(r.x, r.y, r.z, dtS, (x, z) => g.ring.groundAt(x, z), this.eye);
    const cam = this.camera as TargetCamera;
    cam.position.set(eye.x, eye.y, eye.z);
    this.pivot.set(r.x, r.y + g.rig.p.pivotY, r.z);
    cam.setTarget(this.pivot);
  }

  private wireHud(m: WorldManifest): void {
    const w = this.world.stats;
    const s = this.store.stats;
    const c = this.camera.position;
    this.hud.add('frame', () =>
      `${f(this.fps, 0)} fps  cpu p50 ${f(this.frameMs.percentile(0.5), 2)} p99 ${f(this.frameMs.percentile(0.99), 2)} ms`
      + `  draws ${this.instr.drawCallsCounter.current}`);
    const g = this.game;
    if (g) {
      this.hud.add('hero', () => {
        const l = g.loop;
        if (!l) return `waiting for the spawn ring (${g.ring.stats.resident} chunks)`;
        const p = l.predictor.state;
        return `${f(p.x)} ${f(p.y)} ${f(p.z)}  v ${f(Math.hypot(p.vx, p.vz))} m/s  mode ${p.mode}`
          + `  chunk ${g.ring.chunkOf(p.x)},${g.ring.chunkOf(p.z)}`;
      });
      this.hud.add('predict', () => {
        const l = g.loop;
        if (!l) return '–';
        const ps = l.predictor.stats;
        const hs = l.stats;
        return `seq ${l.predictor.seq} unacked ${l.predictor.pending}  match ${ps.match} corr ${ps.corrected}`
          + ` snap ${ps.snap + hs.visibleSnaps}  err p99 ${f(hs.corrections.percentile(0.99), 1)} max ${f(hs.correctionMaxMm, 1)} mm`
          + `  replay≤${ps.replayMax}  paused ${hs.pausedTicks}`;
      });
      this.hud.add('net', () => {
        const l = g.loop;
        if (!l) return '–';
        return `offline lag ${this.cfg.lagMs} ms loss ${this.cfg.lossPct} %  server tick ${l.stats.serverTick}`
          + `  queue ${l.stats.queueDepth}  repeats ${l.stats.repeats}`;
      });
      this.hud.add('ring', () => `${g.ring.stats.resident} chunks +${g.ring.stats.inFlight}  collider groups ${g.ring.stats.colliderGroups}`
        + `  fail ${g.ring.stats.failures}`);
      this.hud.add('chars', () => {
        const st = g.layer.stats();
        return `${st.total} (loading ${st.loading})  drawn ${st.drawn}  draws ${st.draws}`;
      });
    }
    this.hud.add('world', () =>
      `${m.bundle_id} ${m.build}  chunks ${w.chunksLoaded} +${w.chunksInFlight} q${w.chunksQueued}${w.idle ? ' idle' : ''}`
      + `  fail ${w.chunkFailures}  lat ${f(w.chunkLatencyMs, 0)} ms  tiles ${f(w.tileMiB)} MiB`);
    this.hud.add('store', () =>
      `${s.backend}${s.persisted === null ? '' : s.persisted ? ' persisted' : ' NOT persisted'}  hit ${s.hits} miss ${s.misses}`
      + ` bad ${s.corrupt} err ${s.storeErrors}  ${s.entries} / ${f(s.storedBytes / 2 ** 20)} MiB  net ${f(s.networkBytes / 2 ** 20)} MiB`);
    this.hud.add('cam', () => `${f(c.x)} ${f(c.y)} ${f(c.z)}  ground ${f(this.world.groundAt(c.x, c.z))}`);
  }
}
