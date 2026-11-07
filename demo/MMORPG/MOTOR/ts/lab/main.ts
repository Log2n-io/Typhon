// MOTOR lab (R8, M4): walk a fixture world or a DUNGN dungeon with the TS twin, debug draw of the body, contacts and colliders.
// WASD move · mouse drag look · Shift walk · Space jump · M mount · O doors · R respawn. HUD: client step cost per frame.
import { ArcRotateCamera, Color3, Engine, HemisphericLight, Mesh, MeshBuilder, Scene, StandardMaterial, Vector3, VertexData } from '@babylonjs/core';
import { decodeChunk, getBit } from '../../../TERRA/web/src/bundle/chunk-codec';
import { ColliderRole, ColliderShape, type PlacedCollider } from '../src/colliders';
import { MoveButtons, MoveMode, MoverFlags, StepFlags, defaultParams, newResult, newState, step, MotorWorld } from '../src/index';
import { loadFixture, type FixtureJson } from '../sources/terra';

const worldName = new URLSearchParams(location.search).get('world') ?? 'kit';
const canvas = document.getElementById('c') as HTMLCanvasElement;
const hud = document.getElementById('hud')!;
const engine = new Engine(canvas, true);
const scene = new Scene(engine);
scene.useRightHandedSystem = true; // D12
new HemisphericLight('sun', new Vector3(0.3, 1, 0.2), scene);

function mat(name: string, c: Color3, wire = false, alpha = 1): StandardMaterial {
  const m = new StandardMaterial(name, scene);
  m.diffuseColor = c;
  m.wireframe = wire;
  m.alpha = alpha;
  m.backFaceCulling = false;
  return m;
}
const roleMat: Record<number, StandardMaterial> = {
  [ColliderRole.Obstacle]: mat('obstacle', new Color3(0.9, 0.6, 0.2), true),
  [ColliderRole.Wall]: mat('wall', new Color3(0.6, 0.6, 0.7), true),
  [ColliderRole.Floor]: mat('floor', new Color3(0.3, 0.8, 0.4), true),
  [ColliderRole.Door]: mat('door', new Color3(0.9, 0.2, 0.9), true),
};

async function loadWorld(): Promise<{ world: MotorWorld; spawn: [number, number, number] }> {
  if (worldName === 'dungeon') {
    const d = (await (await fetch('/golden/lab/dungeon-5002.json')).json()) as { entrance: number[]; colliders: PlacedCollider[] };
    let x0 = Infinity, z0 = Infinity, x1 = -Infinity, z1 = -Infinity;
    for (const c of d.colliders) {
      const cx = c.shape === ColliderShape.Ramp ? c.fx : c.cx;
      const cz = c.shape === ColliderShape.Ramp ? c.fz : c.cz;
      x0 = Math.min(x0, cx); z0 = Math.min(z0, cz); x1 = Math.max(x1, cx); z1 = Math.max(z1, cz);
    }
    const ox = Math.floor(x0 - 32), oz = Math.floor(z0 - 32);
    const w = new MotorWorld(ox, oz, 4, 64, Math.max(1, Math.ceil((x1 + 32 - ox) / 256)), Math.max(1, Math.ceil((z1 + 32 - oz) / 256)), false);
    w.addColliders(d.colliders);
    return { world: w, spawn: [d.entrance[0]!, d.entrance[1]! + 1, d.entrance[2]!] };
  }
  const base = `/golden/fixtures/${worldName}/`;
  const json = (await (await fetch(base + 'fixture.json')).json()) as FixtureJson;
  const w = await loadFixture(json, async (f) => (await fetch(base + f)).arrayBuffer());
  for (const name of json.chunks) terrainMesh(await (await fetch(base + name + '.bin')).arrayBuffer());
  const cx = json.originX + (json.chunksX * json.cells * json.spacing) / 2;
  const cz = json.originZ + (json.chunksZ * json.cells * json.spacing) / 2;
  const s0 = worldName === 'terra-hills' ? [840, 10] : worldName === 'kit' ? [0, -10] : [cx, cz];
  const hit = { y: 0, nx: 0, ny: 0, nz: 0 };
  return { world: w, spawn: [s0[0]!, (w.groundAt(s0[0]!, s0[1]!, hit) ? hit.y : 0) + 2, s0[1]!] };
}

/** The chunk's collision triangles as drawn (diagonal bit honoured), flat shaded; water as a translucent sheet. */
function terrainMesh(buf: ArrayBuffer): void {
  const c = decodeChunk(buf);
  const P = c.cells + 1;
  const pos: number[] = [];
  const wpos: number[] = [];
  const tri = (a: number[], b: number[], d: number[], out: number[]) => out.push(...a, ...b, ...d);
  for (let j = 0; j < c.cells; j++) {
    for (let i = 0; i < c.cells; i++) {
      const cell = j * c.cells + i;
      if (getBit(c.holes, cell)) continue;
      const p = (ii: number, jj: number, h: Float32Array) => [c.originX + ii * c.spacing, h[jj * P + ii]!, c.originZ + jj * c.spacing];
      const h = c.heights;
      const q = [p(i, j, h), p(i + 1, j, h), p(i, j + 1, h), p(i + 1, j + 1, h)];
      if (!getBit(c.diagonal, cell)) { tri(q[0]!, q[2]!, q[3]!, pos); tri(q[0]!, q[3]!, q[1]!, pos); } else { tri(q[0]!, q[2]!, q[1]!, pos); tri(q[1]!, q[2]!, q[3]!, pos); }
      if (c.water && c.wet && getBit(c.wet, cell)) {
        const wq = [p(i, j, c.water), p(i + 1, j, c.water), p(i, j + 1, c.water), p(i + 1, j + 1, c.water)];
        tri(wq[0]!, wq[2]!, wq[3]!, wpos); tri(wq[0]!, wq[3]!, wq[1]!, wpos);
      }
    }
  }
  const build = (name: string, positions: number[], m: StandardMaterial) => {
    if (positions.length === 0) return;
    const mesh = new Mesh(name, scene);
    const vd = new VertexData();
    vd.positions = positions;
    vd.indices = positions.map((_, k) => k).slice(0, positions.length / 3);
    const normals: number[] = [];
    VertexData.ComputeNormals(positions, vd.indices, normals);
    vd.normals = normals;
    vd.applyToMesh(mesh);
    mesh.material = m;
  };
  build(`terrain-${c.cx}-${c.cz}`, pos, mat('ground', new Color3(0.45, 0.5, 0.35)));
  build(`water-${c.cx}-${c.cz}`, wpos, mat('water', new Color3(0.2, 0.4, 0.8), false, 0.45));
}

function colliderMeshes(w: MotorWorld): Map<number, Mesh> {
  const doors = new Map<number, Mesh>();
  for (let k = 0; k < w.colliderCount; k++) {
    const c = w.collider(k);
    let m: Mesh;
    if (c.shape === ColliderShape.Obb) {
      m = MeshBuilder.CreateBox('c', { width: 2 * c.hx, height: c.y1 - c.y0, depth: 2 * c.hz }, scene);
      m.position.set(c.cx, (c.y0 + c.y1) / 2, c.cz);
      m.rotation.y = Math.atan2(-c.az, c.ax); // right-handed: rotation.y θ maps local +x to (cos θ, −sin θ); rendering only
    } else if (c.shape === ColliderShape.Cylinder) {
      m = MeshBuilder.CreateCylinder('c', { diameter: 2 * c.radius, height: c.y1 - c.y0, tessellation: 12 }, scene);
      m.position.set(c.cx, (c.y0 + c.y1) / 2, c.cz);
    } else if (c.shape === ColliderShape.Ramp) {
      const dx = c.tx - c.fx, dz = c.tz - c.fz, l = Math.hypot(dx, dz) || 1;
      const sx = (-dz / l) * c.halfWidth, sz = (dx / l) * c.halfWidth;
      m = new Mesh('ramp', scene);
      const vd = new VertexData();
      vd.positions = [c.fx + sx, c.fy, c.fz + sz, c.fx - sx, c.fy, c.fz - sz, c.tx - sx, c.ty, c.tz - sz, c.tx + sx, c.ty, c.tz + sz];
      vd.indices = [0, 1, 2, 0, 2, 3];
      vd.applyToMesh(m);
    } else {
      continue;
    }
    m.material = roleMat[c.role]!;
    m.isPickable = false;
    if (c.role === ColliderRole.Door) doors.set(k, m);
  }
  return doors;
}

const { world, spawn } = await loadWorld();
const doorMeshes = colliderMeshes(world);
const p = defaultParams();
const s = newState();
const r = newResult();
const reset = () => {
  s.x = Math.fround(spawn[0]); s.y = Math.fround(spawn[1]); s.z = Math.fround(spawn[2]);
  s.vx = s.vy = s.vz = 0; s.mode = MoveMode.Air; s.flags &= MoverFlags.Mounted;
};
reset();
const hero = MeshBuilder.CreateCylinder('hero', { diameter: 2 * p.radius, height: p.height, tessellation: 16 }, scene);
const heroMat = mat('hero', new Color3(0.2, 0.7, 1));
hero.material = heroMat;
const nose = MeshBuilder.CreateBox('nose', { width: 0.12, height: 0.12, depth: 0.5 }, scene);
nose.material = mat('nose', new Color3(1, 1, 0.2));
const camera = new ArcRotateCamera('cam', Math.PI / 2, 1.1, 9, new Vector3(s.x, s.y + 1.5, s.z), scene);
camera.attachControl(canvas, true);
camera.lowerRadiusLimit = 2;
camera.upperRadiusLimit = 80;

const keys = new Set<string>();
let doorsOpen = new Uint32Array(0);
window.addEventListener('keydown', (e) => {
  keys.add(e.code);
  if (e.code === 'KeyM') s.flags ^= MoverFlags.Mounted;
  if (e.code === 'KeyR') reset();
  if (e.code === 'KeyO') {
    doorsOpen = doorsOpen.length ? new Uint32Array(0) : new Uint32Array([0xffffffff]);
    for (const m of doorMeshes.values()) m.visibility = doorsOpen.length ? 0.15 : 1;
  }
});
window.addEventListener('keyup', (e) => keys.delete(e.code));

const input = { forward: 0, strafe: 0, buttons: 0, fx: 0, fz: -1 };
let acc = 0;
let last = performance.now();
let costAvg = 0;
let stepsAvg = 0;
const flagNames = (f: number) => Object.entries(StepFlags).filter(([, v]) => v !== 0 && (f & v) !== 0).map(([k]) => k).join(' ');
engine.runRenderLoop(() => {
  const now = performance.now();
  acc = Math.min(acc + (now - last) / 1000, 0.25);
  last = now;
  // Facing = the camera's horizontal view direction (target − position).
  const fwd = camera.target.subtract(camera.position);
  input.fx = Math.fround(fwd.x);
  input.fz = Math.fround(fwd.z);
  input.forward = (keys.has('KeyW') ? 1 : 0) - (keys.has('KeyS') ? 1 : 0);
  input.strafe = (keys.has('KeyD') ? 1 : 0) - (keys.has('KeyA') ? 1 : 0);
  input.buttons = (keys.has('ShiftLeft') ? MoveButtons.Walk : 0) | (keys.has('Space') ? MoveButtons.Jump : 0);
  const t0 = performance.now();
  let n = 0;
  while (acc >= p.dt) {
    step(world, p, s, input, r, doorsOpen);
    acc -= p.dt;
    n++;
  }
  const cost = performance.now() - t0;
  costAvg += (cost - costAvg) * 0.05;
  stepsAvg += (n - stepsAvg) * 0.05;
  hero.position.set(s.x, s.y + p.height / 2, s.z);
  nose.position.set(s.x + s.fx * 0.45, s.y + 1.6, s.z + s.fz * 0.45);
  nose.rotation.y = Math.atan2(s.fx, s.fz);
  heroMat.diffuseColor = (r.flags & (StepFlags.HitWall | StepFlags.Depenetrated)) !== 0 ? new Color3(1, 0.3, 0.3) : new Color3(0.2, 0.7, 1);
  camera.target.set(s.x, s.y + 1.5, s.z);
  if ((s.flags & MoverFlags.Fell) !== 0) reset();
  scene.render();
  hud.textContent =
    `world ${worldName}   colliders ${world.colliderCount}\n` +
    `pos ${s.x.toFixed(2)} ${s.y.toFixed(2)} ${s.z.toFixed(2)}   speed ${Math.hypot(s.vx, s.vz).toFixed(2)} m/s   vy ${s.vy.toFixed(2)}\n` +
    `mode ${['Ground', 'Air', 'Swim'][s.mode]}${(s.flags & MoverFlags.Mounted) !== 0 ? ' MOUNTED' : ''}   doors ${doorsOpen.length ? 'open' : 'closed'}\n` +
    `step: ${flagNames(r.flags)}   segments ${r.segments}\n` +
    `client step cost ${costAvg.toFixed(3)} ms/frame (${stepsAvg.toFixed(2)} steps/frame)   ${engine.getFps().toFixed(0)} fps`;
});
window.addEventListener('resize', () => engine.resize());
