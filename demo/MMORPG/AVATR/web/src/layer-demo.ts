/**
 * Character-layer page (`/layer.html`): `@mmorpg/avatr` driven the way CLINT drives it, far from the world origin (D6).
 * A hero walks a circle and jumps every 4 s (MOTOR flags); `n` remotes wander around it with every locomotion case
 * (forward walk/run, strafe, backpedal, idle). Fixed dt (1/60 s), so the frame-F image is reproducible.
 *
 * `?at=x,z` world offset (default 15000,-12000) · `?n=200` remotes · `?frames=F` stop the clock after F frames ·
 * `?vat=mid|far|off` · `?shadows=0` characters cast none · `?seed=` hero appearance seed · `?box=1` a plain Babylon box caster beside the hero (shadow reference) ·
 * `?late=K` K characters with models NOT preloaded spawn mid-session, one every `?lateEvery=` frames (default 5) from frame 30
 * (models arriving through `add` while the crowd renders: async load + multi-draw rebuild).
 */
import { MeshBuilder, Vector3 } from '@babylonjs/core';
import { AssetCatalogue } from '@mmorpg/asset';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { createLabScene } from './babylon/scene';
import { FLAG_JUMPED, FLAG_LANDED, MODE_AIR, MODE_GROUND, hash01 } from './core/drive';
import { CharacterLayer } from './index';

registerBuiltInLoaders();
const q = new URLSearchParams(location.search);
const [AX, AZ] = (q.get('at') ?? '15000,-12000').split(',').map(Number) as [number, number];
const N = Math.max(0, Number(q.get('n') ?? 200) || 0);
const FRAMES = Number(q.get('frames') ?? 0) || Infinity;
const LATE = Math.max(0, Number(q.get('late') ?? 0) || 0);
const LATE_EVERY = Math.max(1, Number(q.get('lateEvery') ?? 5) || 5);
const VAT = (q.get('vat') ?? 'mid') as 'mid' | 'far' | 'off';
const DT = 1 / 60;

const canvas = document.getElementById('view') as HTMLCanvasElement;
const lab = createLabScene(canvas);
const ground = lab.scene.getMeshByName('ground');
if (ground) {
  ground.position.set(AX, 0, AZ);
  ground.scaling.set(6, 1, 6);
}
const sun = lab.scene.getLightByName('sun') as unknown as { position: Vector3 } | null;
if (sun) {
  sun.position = new Vector3(AX + 8, 16, AZ + 12);
}
// the lab's environment probe renders once from where it stands: with the ground it sees, not from the world origin
lab.scene.reflectionProbes?.[0]?.position.set(AX, 2, AZ);
if (q.get('box') === '1') {
  const box = MeshBuilder.CreateBox('refBox', { width: 1, height: 2, depth: 1 }, lab.scene);
  box.position.set(AX + 2, 1, AZ + 3);
  lab.shadows.addShadowCaster(box);
}
const hud = document.getElementById('hud') as HTMLElement;
const status = { ready: false, frame: 0, error: '' };
(window as unknown as { __layer: unknown; __scene: unknown }).__layer = status;
(window as unknown as { __scene: unknown }).__scene = lab.scene; // checks and diagnostics

interface Wanderer {
  id: number;
  cx: number;
  cz: number;
  r: number;
  speed: number;
  /** Facing relative to the velocity (0 forward, ±π/2 strafe, π backpedal). */
  turn: number;
  phase: number;
}

async function main(): Promise<void> {
  // the host loads the catalogue and hands it over, as CLINT does (D26: every read through its store)
  const catalogue = await AssetCatalogue.load(new URL('/assets/', location.href).href);
  const layer = await CharacterLayer.create(lab.scene, { catalogue, shadows: q.get('shadows') === '0' ? null : lab.shadows, vatFrom: VAT });
  const heroLook = layer.appearance(Number(q.get('seed') ?? 0));
  const crowd: Wanderer[] = [];
  const models = new Set<string>([heroLook.model]);
  for (let i = 0; i < N; i++) {
    const h = (k: number): number => hash01(i * 31 + k);
    const d = 3 + 117 * h(1); // homes spread out to 120 m: every tier
    const a = h(2) * Math.PI * 2;
    const kind = Math.floor(h(3) * 5);
    const w: Wanderer = {
      id: 1000 + i,
      cx: AX + Math.cos(a) * d,
      cz: AZ + Math.sin(a) * d,
      r: 2 + 4 * h(4),
      speed: kind === 0 ? 0 : kind === 1 ? 4.5 : 1.5,
      turn: kind === 3 ? Math.PI / 2 : kind === 4 ? Math.PI : 0,
      phase: h(5) * Math.PI * 2,
    };
    crowd.push(w);
    models.add(layer.appearance(w.id).model);
  }
  await layer.preload([...models]);
  // late arrivals: models nobody has loaded yet, spawned one by one while rendering
  const lateModels = layer.appearanceModels.filter((m) => !models.has(m)).slice(0, LATE);
  let lateNext = 0;
  const hero = await layer.createHero(heroLook.model, heroLook.colours);
  for (const w of crowd) {
    const look = layer.appearance(w.id);
    layer.add(w.id, look.model, look.colours);
  }
  lab.camera.target = new Vector3(AX, 1.2, AZ + 3);
  lab.camera.alpha = -Math.PI / 2 - 0.5;
  lab.camera.beta = 1.25;
  lab.camera.radius = 9;
  let t = 0;
  let prevAir = false;
  lab.scene.onBeforeRenderObservable.add(() => {
    const dt = status.frame < FRAMES ? DT : 0;
    if (dt > 0) {
      status.frame++;
    }
    t += dt;
    // hero: 6 m circle at 1.5 m/s, a 0.6 s jump every 4 s (parabola, MOTOR's flags on the edge frames)
    const w = 1.5 / 6;
    const ang = t * w;
    const vx = -Math.sin(ang) * 1.5;
    const vz = Math.cos(ang) * 1.5;
    const jt = t % 4;
    const air = jt > 3 && jt < 3.6;
    const y = air ? 4 * 0.5 * ((jt - 3) / 0.6) * (1 - (jt - 3) / 0.6) : 0;
    const flags = air && !prevAir ? FLAG_JUMPED : !air && prevAir ? FLAG_LANDED : 0;
    prevAir = air;
    hero.set(AX + Math.cos(ang) * 6, y, AZ + 3 + Math.sin(ang) * 6, vx / 1.5, vz / 1.5, vx, vz, air ? MODE_AIR : MODE_GROUND, dt > 0 ? flags : 0);
    for (const c of crowd) {
      const om = c.speed / c.r;
      const a = c.phase + t * om;
      const cvx = -Math.sin(a) * c.speed;
      const cvz = Math.cos(a) * c.speed;
      const fa = Math.atan2(cvx, cvz) + c.turn;
      const fx = c.speed > 0 ? Math.sin(fa) : Math.sin(c.phase);
      const fz = c.speed > 0 ? Math.cos(fa) : Math.cos(c.phase);
      layer.set(c.id, c.cx + Math.cos(a) * c.r, 0, c.cz + Math.sin(a) * c.r, fx, fz, cvx, cvz, MODE_GROUND);
    }
    if (lateNext < lateModels.length && status.frame >= 30 + lateNext * LATE_EVERY) {
      const id = 900 + lateNext;
      const a = (lateNext / Math.max(1, lateModels.length)) * Math.PI * 2;
      layer.add(id, lateModels[lateNext] as string, null);
      crowd.push({ id, cx: AX + Math.cos(a) * 5, cz: AZ + 3 + Math.sin(a) * 5, r: 1.5, speed: 1.5, turn: 0, phase: a });
      lateNext++;
    }
    layer.update(lab.camera, dt);
    if (status.frame % 15 === 0) {
      const s = layer.stats();
      hud.textContent = `frame ${String(status.frame)} · alive ${String(s.total)} (loading ${String(s.loading)}) · drawn ${String(s.drawn)} · tiers ${s.tiers.join('/')} · vat ${String(s.vat)} · cpu poses ${String(s.updates)} · draws ${String(s.draws)} · at ${String(AX)},${String(AZ)}`;
    }
  });
  (window as unknown as { __layerObj: unknown }).__layerObj = layer; // diagnostics (heap / optimisation probes)
  (window as unknown as { __layerStats: () => unknown }).__layerStats = () => ({ ...layer.stats(), tiers: [...layer.stats().tiers] });
  status.ready = true;
}

lab.engine.runRenderLoop(() => lab.scene.render());
main().catch((e: unknown) => {
  status.error = String(e);
  hud.textContent = `error: ${String(e)}`;
  console.error(e);
});
