// ClientApp: owns everything of one client instance (R5: no global state). Design §2.

import { type Camera, Color3, Color4, Engine, Scene, SceneInstrumentation, TargetCamera, Vector3 } from '@babylonjs/core';
import { AssetCatalogue } from '@mmorpg/asset';
import { CharacterLayer, type Hero } from '@mmorpg/avatr';
import { loadManifest, TerraWorldView, type WorldManifest } from '@mmorpg/terra';
import { createFreeCamera } from './camera/free-camera';
import { OrbitRig, type Vec3 } from './camera/orbit';
import { f, Hud, SampleRing } from './hud/hud';
import { Intent } from './input/intent';
import { RemoteDriver } from './actors/remotes';
import { FakeNetClient } from './net/fake-net';
import { loginShard, RealNetClient } from './net/real-net';
import { Reconnector } from './net/reconnector';
import { storeKey } from './store/asset-store';
import type { NetClient } from './net/net-client';
import { HeroLoop, spawnAt } from './sim/hero-loop';
import { type AssetStore, networkFetch } from './store/asset-store';
import { openAssetStore } from './store/open';
import { GpuTimer } from '../../tools/perf-trace/browser/gpu-timer';
import { StateProbe } from '../../tools/perf-trace/browser/state-probe';
import { buildColliderTable, MotorRing } from './world/motor-ring';

export interface ClientConfig {
  /** Static bundle base (TERRA bake-all layout). Later announced by the server (bundle_id + build). */
  worldBase: string;
  /** Asset serve base (catalogue + GLBs + KTX2). */
  assetBase: string;
  /** `?free=1`: the M1 free camera, no hero. */
  free: boolean;
  /** `?net=fake` (or `?offline=1`): the local loopback; default: the shard behind /auth and /ws. */
  fake: boolean;
  /** Login name (login stub). */
  name: string;
  /** Free-camera start. Default: town 1 of dev-8k-seed1, looking north. */
  cam: { x: number; y: number; z: number; yaw: number; pitch: number };
  /** Hero spawn (offline mode; the server sends it from M3). Default: town 1 plaza. */
  spawn: { x: number; z: number };
  /** Offline loopback fault injection: one-way latency (ms) and % of inputs one tick late. */
  lagMs: number;
  lossPct: number;
  /** Fake loopback (until mmo-shard's client): bot count and motion tolerance (m). */
  bots: number;
  toleranceM: number;
  /** `?walk=1`: scripted hero walk (perf checkpoint), no keyboard needed. */
  walk: boolean;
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
    fake: q.get('net') === 'fake' || q.get('offline') === '1',
    name: q.get('name') ?? `clint${Math.floor(Math.random() * 1000)}`,
    cam: { x: num('x', -512), y: num('y', 90), z: num('z', -2380), yaw: num('yaw', 0), pitch: num('pitch', -0.2) },
    spawn: { x: num('sx', -512), z: num('sz', -2496) },
    lagMs: num('lag', 0),
    lossPct: num('loss', 0),
    look: num('look', 3),
    walk: q.get('walk') === '1',
    bots: num('bots', 50),
    toleranceM: num('tol', 0.2),
    viewDistanceM: num('view', 1500),
  };
}

/** Unversioned names (pointers) are mutable: network first, stored copy when offline. Everything else is immutable (D10). */
function isImmutable(key: string): boolean {
  const path = key.split('?')[0]!;
  return !(path.endsWith('/world.json') || path.endsWith('/catalogue.json'));
}

/** The hero side of the app (M2): prediction ring, input, offline shard, AVATR hero, third-person rig. */
interface Game {
  ring: MotorRing;
  rig: OrbitRig;
  intent: Intent;
  layer: CharacterLayer;
  hero: Hero;
  loop: HeroLoop | null; // null until the spawn ring is resident
  net: NetClient | null;
  remotes: RemoteDriver | null;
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
    private readonly manifest: WorldManifest,
    private readonly catalogueVersion: number,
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
    // D26 manifest GC: chunks of this world stored under another build are stale for good (immutable names): drop them.
    const chunkPrefix = storeKey(`${cfg.worldBase}/chunks/`, location.origin);
    void store.retain((k) => !k.startsWith(chunkPrefix) || k.endsWith(`?b=${manifest.build}`));
    // D26: every catalogue read (descriptors, GLB, textures, KTX2 arrays, decoders) goes through the store (ASSET revision 62).
    // Shard mode: log in first, the catalogue must be the version the shard's colliders came from (bit-identity, §5.4).
    const shardLogin = cfg.free || cfg.fake ? null : await loginShard(location.origin, cfg.name);
    const version = shardLogin ? { version: shardLogin.catalogueVersion } : {};
    const catalogue = await AssetCatalogue.load(cfg.assetBase, { fetchBytes: get, ...version }).catch((e: unknown) => {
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
      // Preload every model appearance() can pick (bots and players map seeds onto it): one multi-draw build at login
      // instead of one rebuild per first-seen model mid-session (each a frame hitch that can starve the server queue).
      const models = new Set<string>([look.model]);
      for (let seed = 0; seed < 512; seed++) models.add(layer.appearance(seed).model);
      await layer.preload([...models]);
      const hero = await layer.createHero(look.model, look.colours);
      const table = await buildColliderTable(manifest, catalogue); // descriptors through the store (D26)
      const ring = new MotorRing(manifest, cfg.worldBase, get, table, { invalidate: (u) => store.invalidate(u) });
      const intent = new Intent(canvas, rig);
      intent.scripted = cfg.walk;
      game = { ring, rig, intent, layer, hero, loop: null, net: null, remotes: null };
      if (shardLogin) {
        const g0 = game;
        const ground = (x: number, z: number) => {
          const h = g0.ring.groundAt(x, z);
          return Number.isNaN(h) ? world.groundAt(x, z) : h;
        };
        // Refused on any bundle / catalogue / MotorParams mismatch: prediction would diverge silently otherwise.
        g0.net = await RealNetClient.connect(shardLogin, { bundleId: manifest.bundle_id, build: manifest.build, catalogue: catalogue.version }, ground);
      }
    }
    scene.activeCamera = camera;

    // D17 / D21 perf hooks (tools/perf-trace): GPU time only with perfGpu=1 (a timer query inflates page CPU), GL state
    // counts only with perfState=1 (a call per GL call). Both off in normal play.
    const q = new URLSearchParams(location.search);
    const gl = (engine as unknown as { _gl: WebGL2RenderingContext })._gl;
    const gpuTimer = q.get('perfGpu') === '1' ? new GpuTimer(gl) : null;
    if (gpuTimer) {
      scene.onBeforeRenderObservable.add(() => gpuTimer.begin());
      scene.onAfterRenderObservable.add(() => gpuTimer.end());
    }
    const stateProbe = q.get('perfState') === '1' ? new StateProbe(gl) : null;
    if (stateProbe) {
      scene.onBeforeRenderObservable.add(() => stateProbe.beginFrame());
      scene.onAfterRenderObservable.add(() => stateProbe.endFrame());
    }
    const instr = new SceneInstrumentation(scene);
    instr.captureFrameTime = false;
    const hud = new Hud(hudEl);
    const app = new ClientApp(cfg, engine, scene, store, world, camera, game, manifest, catalogue?.version ?? 0, hud, instr);
    app.gpuTimer = gpuTimer;
    app.stateProbe = stateProbe;
    app.wireHud(manifest);
    app.listen(window, 'keydown', (e) => e.code === 'F3' && (e.preventDefault(), hud.toggle()));
    app.listen(window, 'resize', () => engine.resize());
    // A throwing frame must not kill the loop (Babylon does not reschedule after an exception): log each distinct message
    // once (at most 32 kept, so varying messages cannot grow it), keep going.
    const seen = new Set<string>();
    engine.runRenderLoop(() => {
      try {
        app.frame(performance.now());
      } catch (e) {
        const msg = String(e);
        if (!seen.has(msg) && seen.size < 32) {
          seen.add(msg);
          console.error('[CLINT] frame error (loop continues):', e);
        }
      }
    });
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
    this.lastCpuMs = performance.now() - t0;
    this.frameMs.push(this.lastCpuMs);
    this.fps = this.engine.getFps();
    this.hud.update(nowMs);
  }

  private gameFrame(g: Game, nowMs: number, dtS: number): void {
    if (!g.loop && !this.startHero(g)) return;
    if (g.net instanceof RealNetClient && g.net.session) {
      // The SDK resumed (same body) or opened a new one: restart prediction from its first SELF, rebuild remotes.
      const s = g.net.session;
      g.ring.update(s.spawn.x, s.spawn.z);
      if (!g.ring.ready(s.spawn.x, s.spawn.z)) return;
      g.loop!.rebind(g.net, s.spawn);
      g.remotes!.rebind(g.net);
      g.net.session = null;
      if (s.kind === 'resumed') this.resumes++;
      else this.reconnects++;
    }
    if (g.net instanceof RealNetClient && (g.net.closed || this.reconnect)) {
      this.reconnectFrame(g);
      return; // hero and remotes frozen until the new session's spawn arrives
    }
    const loop = g.loop!;
    loop.frame(nowMs);
    g.remotes!.sync();
    g.remotes!.heroX = loop.render.x;
    g.remotes!.heroZ = loop.render.z;
    g.remotes!.frame(nowMs);
    const r = loop.render;
    const f = g.intent.renderFacing();
    g.hero.set(r.x, r.y, r.z, f ? f.fx : r.fx, f ? f.fz : r.fz, r.vx, r.vz, r.mode, r.flags);
    const eye = g.rig.update(r.x, r.y, r.z, dtS, (this.ringGround ??= (x, z) => g.ring.groundAt(x, z)), this.eye);
    const cam = this.camera as TargetCamera;
    cam.position.set(eye.x, eye.y, eye.z);
    this.pivot.set(r.x, r.y + g.rig.p.pivotY, r.z);
    cam.setTarget(this.pivot);
  }

  /** Pending fresh login after a session ended for good (null while connected). */
  private reconnect: Reconnector<RealNetClient> | null = null;
  reconnects = 0;
  resumes = 0;
  /** The camera's ground query, allocated once (not a closure per frame). */
  private ringGround: ((x: number, z: number) => number) | null = null;
  private readonly disposers: (() => void)[] = [];
  private lastCpuMs = 0;
  /** D17 GPU timer (perfGpu=1 only). */
  gpuTimer: GpuTimer | null = null;
  /** D21 GL state counts (perfState=1 only). */
  stateProbe: StateProbe | null = null;
  private readonly probeOut = { cpu: 0, gpu: Number.NaN, draws: 0, remotes: 0, drawnChars: 0, corrections: 0, chunks: 0 };

  /**
   * One frame's numbers for tools/perf-trace (`--probe "window.clint.probe()"`, D17): `cpu` = page CPU of the last frame
   * (hero loop + world + characters + render). Reused object (no allocation per call).
   */
  probe(): Readonly<Record<string, number>> {
    // probeOut is widened by the state counters when perfState=1.
    const o = this.probeOut;
    o.cpu = this.lastCpuMs;
    o.gpu = this.gpuTimer ? this.gpuTimer.last : Number.NaN;
    if (this.stateProbe) Object.assign(o, this.stateProbe.last); // gl* counters for --state-pass
    o.draws = this.instr.drawCallsCounter.current;
    o.remotes = this.game?.remotes?.stats.alive ?? 0;
    o.drawnChars = this.game?.layer.stats().drawn ?? 0;
    o.corrections = this.game?.loop?.predictor.stats.corrected ?? 0;
    o.chunks = this.world.stats.chunksLoaded;
    return o;
  }

  /**
   * True once the hero has predicted 2 s of ticks (`--ready "window.clint?.ready"`). Not streaming-idle: a walking hero
   * keeps streaming, so idle would never hold during a scripted walk.
   */
  get ready(): boolean {
    return (this.game?.loop?.predictor.seq ?? 0) > 60;
  }

  /** Adds a DOM listener removed by dispose(). */
  listen<K extends keyof WindowEventMap>(t: Window, type: K, f: (e: WindowEventMap[K]) => void): void {
    t.addEventListener(type, f as EventListener);
    this.disposers.push(() => t.removeEventListener(type, f as EventListener));
  }

  /** Releases everything this client owns: listeners, input, network, store, engine (and with it scene, cameras, layers). */
  dispose(): void {
    for (const d of this.disposers) d();
    this.disposers.length = 0;
    this.game?.intent.dispose();
    this.game?.net?.close();
    this.store.close();
    this.engine.stopRenderLoop();
    this.engine.dispose();
  }

  /**
   * Session lost (design §5, mmo-shard resume/retire): log in again with a new client, wait for its spawn SELF and the
   * collision ring there, then rebind the hero loop (history reset: the seq restarts) and drop every remote. Backoff
   * 0.5 s doubling to 10 s between failed attempts.
   */
  private reconnectFrame(g: Game): void {
    const loaded = { bundleId: this.manifest.bundle_id, build: this.manifest.build, catalogue: this.catalogueVersion };
    this.reconnect ??= new Reconnector(
      async () => RealNetClient.connect(await loginShard(location.origin, this.cfg.name), loaded, this.heightAt(g)),
      () => performance.now(),
      (n, e) => console.warn(`[CLINT] reconnect ${n} failed: ${String(e)}`),
    );
    const n = this.reconnect.poll();
    if (!n || !n.spawn) return;
    g.ring.update(n.spawn.x, n.spawn.z);
    if (!g.ring.ready(n.spawn.x, n.spawn.z)) return;
    g.net = n;
    g.loop!.rebind(n, n.spawn);
    g.remotes!.rebind(n);
    this.reconnect = null;
    this.reconnects++;
  }

  /**
   * Creates the hero loop once its spawn is known and the collision ring around it is resident. Shard: the spawn is the
   * first SELF state. Fake: the configured spawn, dropped 1 m above the ground. False while waiting.
   */
  private startHero(g: Game): boolean {
    const ground = this.heightAt(g);
    if (g.net instanceof RealNetClient) {
      const sp = g.net.spawn;
      if (!sp) return false;
      g.ring.update(sp.x, sp.z);
      if (!g.ring.ready(sp.x, sp.z)) return false;
      g.loop = new HeroLoop(g.ring, g.net, sp, 0, () => g.intent.sample(), g.net.login.motorParams);
    } else {
      const { x, z } = this.cfg.spawn;
      g.ring.update(x, z);
      if (!g.ring.ready(x, z)) return false;
      const spawn = spawnAt(x, z, g.ring.groundAt(x, z));
      const net = new FakeNetClient(g.ring.world, spawn, ground, {
        bots: this.cfg.bots,
        lagTicks: Math.round(this.cfg.lagMs / (1000 / 30)),
        lossPct: this.cfg.lossPct,
        toleranceM: this.cfg.toleranceM,
      });
      g.net = net;
      g.loop = new HeroLoop(g.ring, net, spawn, 0, () => g.intent.sample(), net.login.motorParams);
    }
    g.remotes = new RemoteDriver(g.net!, g.layer, ground, 2);
    // D26 pins: the chunks around the spawn and the pointers, never evicted under the budget.
    const p = g.loop.predictor.state;
    const keep = g.ring.urlsAround(p.x, p.z, 2);
    keep.push(`${this.cfg.worldBase}/world.json`);
    this.store.pin(keep.map((u) => this.store.keyOf(u)));
    return true;
  }

  /** Terrain height for grounded remotes (#1616): MOTOR's collision world inside the ring, TERRA's beyond. */
  private heightAt(g: Game) {
    return (x: number, z: number): number => {
      const h = g.ring.groundAt(x, z);
      return Number.isNaN(h) ? this.world.groundAt(x, z) : h;
    };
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
        const n = g.net!.stats;
        const mode = g.net instanceof RealNetClient
          ? `shard${g.net.closed || this.reconnect ? ' RECONNECTING' : ''} resumes ${this.resumes} new sessions ${this.reconnects} seqΔ ${g.net.seqMismatch} refused ${g.net.refused}`
          : `fake lag ${this.cfg.lagMs} ms loss ${this.cfg.lossPct} %`;
        return `${mode}  tick ${l.stats.serverTick}  queue ${l.stats.queueDepth}`
          + `  repeats ${l.stats.repeats}  in ${f(n.bytesIn / 1024, 0)} KiB out ${f(n.bytesOut / 1024, 0)} KiB  segs ${n.segmentsIn}`;
      });
      this.hud.add('ring', () => `${g.ring.stats.resident} chunks +${g.ring.stats.inFlight}  collider groups ${g.ring.stats.colliderGroups}`
        + `  fail ${g.ring.stats.failures}`);
      this.hud.add('remotes', () => {
        const r = g.remotes;
        if (!r) return '–';
        const q = r.stats;
        return `${q.alive} alive  missing ${q.missing}  delay ${q.delayTicks} ticks  tol ${this.cfg.toleranceM} m`
          + `  corr <15 m p50 ${f(q.nearCm.percentile(0.5))} p99 ${f(q.nearCm.percentile(0.99))} cm`
          + `  far p50 ${f(q.farCm.percentile(0.5))} p99 ${f(q.farCm.percentile(0.99))} cm`;
      });
      this.hud.add('chars', () => {
        const st = g.layer.stats();
        return `${st.total} (loading ${st.loading})  drawn ${st.drawn}  draws ${st.draws}`;
      });
    }
    this.hud.add('world', () =>
      `${m.bundle_id} ${m.build}  chunks ${w.chunksLoaded} +${w.chunksInFlight} q${w.chunksQueued}${w.idle ? ' idle' : ''}`
      + `  fail ${w.chunkFailures}  lat ${f(w.chunkLatencyMs, 0)} ms  tiles ${f(w.tileMiB)} MiB`
      + `  props loading ${w.propLoads ?? '–'} stand-ins ${w.propPlaceholders ?? '–'}`);
    this.hud.add('store', () =>
      `${s.backend}${s.persisted === null ? '' : s.persisted ? ' persisted' : ' NOT persisted'}  hit ${s.hits} miss ${s.misses}`
      + ` bad ${s.corrupt} err ${s.storeErrors}  ${s.entries} / ${f(s.storedBytes / 2 ** 20)} MiB  net ${f(s.networkBytes / 2 ** 20)} MiB`);
    this.hud.add('cam', () => `${f(c.x)} ${f(c.y)} ${f(c.z)}  ground ${f(this.world.groundAt(c.x, c.z))}`);
  }
}
