// First- / third-person walk (README §6.2): the viewer's own controller on the bundle's walk grid — not MOTOR.
// The walker stands on walk cells (0.5 m); a non-walkable cell blocks; height follows the cell (ramps climb). Levels
// change only where the geometry joins them: walking off a ramp's top onto the upper landing, or off an upper landing
// into the stair hole above a ramp. Frame: +X east, −Z north; yaw 0 faces −Z (north), positive yaw turns towards +X.

import { ArcRotateCamera, Color3, Mesh, MeshBuilder, type Scene, StandardMaterial, UniversalCamera, Vector3 } from '@babylonjs/core';
import { WalkFlag, type WalkBin } from '../bundle/codec';

const EYE_M = 1.9; // D15: KayKit figure ~2.2 m, eye height ~1.9 m
const SPEED_MPS = 5.0;
const TURN_RAD_PER_PX = 0.003;
const CELL = 0.5;

export class Walker {
  private readonly scene: Scene;
  private readonly fp: UniversalCamera;
  private readonly tp: ArcRotateCamera;
  private readonly body: Mesh;
  private walk: WalkBin | null = null;
  private levelM = 4;
  private origin: number[] = [0, 0, 0];
  private keys = new Set<string>();
  x = 0;
  z = 0;
  level = 0;
  yaw = 0;
  mode: 'fp' | 'tp' = 'fp';

  constructor(scene: Scene, canvas: HTMLCanvasElement) {
    this.scene = scene;
    this.fp = new UniversalCamera('walk-fp', Vector3.Zero(), scene);
    this.fp.minZ = 0.05;
    this.fp.inputs.clear(); // our controller moves it
    this.tp = new ArcRotateCamera('walk-tp', 0, 1.2, 6, Vector3.Zero(), scene);
    this.tp.minZ = 0.05;
    this.tp.inputs.clear();
    this.body = MeshBuilder.CreateCapsule('walker', { radius: 0.4, height: 2.2 }, scene);
    const mat = new StandardMaterial('walker', scene);
    mat.diffuseColor = new Color3(0.9, 0.75, 0.3);
    this.body.material = mat;
    this.body.isPickable = false;
    this.body.setEnabled(false);
    window.addEventListener('keydown', (e) => this.keys.add(e.code));
    window.addEventListener('keyup', (e) => this.keys.delete(e.code));
    canvas.addEventListener('click', () => {
      if (this.active()) canvas.requestPointerLock();
    });
    document.addEventListener('mousemove', (e) => {
      if (this.active() && document.pointerLockElement === canvas) this.yaw += e.movementX * TURN_RAD_PER_PX;
    });
  }

  active(): boolean {
    return this.scene.activeCamera === this.fp || this.scene.activeCamera === this.tp;
  }

  setBundle(walk: WalkBin, levelM: number, origin: number[]): void {
    this.walk = walk;
    this.levelM = levelM;
    this.origin = origin;
  }

  /** Puts the walker on a walkable cell near (x, z) on `level` (the entrance marker when starting). */
  place(x: number, z: number, level: number): void {
    this.x = x;
    this.z = z;
    this.level = level;
  }

  enter(mode: 'fp' | 'tp'): void {
    this.mode = mode;
    this.scene.activeCamera = mode === 'fp' ? this.fp : this.tp;
    this.body.setEnabled(mode === 'tp');
    this.sync();
  }

  /** One step of `dt` seconds: keyboard (WASD / arrows) or a scripted heading (benchmark) when `scripted` is set. */
  update(dt: number, scripted: { forward: number; turn: number } | null = null): void {
    if (!this.walk) return;
    let fwd = 0;
    let side = 0;
    if (scripted) {
      fwd = scripted.forward;
      this.yaw += scripted.turn * dt;
    } else {
      if (this.keys.has('KeyW') || this.keys.has('ArrowUp')) fwd += 1;
      if (this.keys.has('KeyS') || this.keys.has('ArrowDown')) fwd -= 1;
      if (this.keys.has('KeyD')) side += 1;
      if (this.keys.has('KeyA')) side -= 1;
      if (this.keys.has('ArrowLeft')) this.yaw -= 1.8 * dt;
      if (this.keys.has('ArrowRight')) this.yaw += 1.8 * dt;
    }
    // Yaw 0 faces −Z (north); +yaw turns towards +X (east).
    const fx = Math.sin(this.yaw);
    const fz = -Math.cos(this.yaw);
    const dx = (fx * fwd + -fz * side) * SPEED_MPS * dt;
    const dz = (fz * fwd + fx * side) * SPEED_MPS * dt;
    // Axis-separated moves slide along walls instead of sticking.
    this.tryMove(this.x + dx, this.z);
    this.tryMove(this.x, this.z + dz);
    this.sync();
  }

  /** Floor height (world y) under the walker. */
  floorY(): number {
    return this.origin[1]! - this.level * this.levelM + this.heightMm(this.level, this.x, this.z) / 1000;
  }

  private tryMove(nx: number, nz: number): void {
    if (this.walkable(this.level, nx, nz)) {
      this.x = nx;
      this.z = nz;
      return;
    }

    // Level change where the geometry joins levels (the walk link: upper landing strip ↔ ramp's top row). The cell
    // directly ahead is the wall strip below / the hole above, so probe 0.5–1.0 m further along the move.
    const len = Math.hypot(nx - this.x, nz - this.z);
    if (len === 0) return;
    const ux = (nx - this.x) / len;
    const uz = (nz - this.z) / len;
    const onRampTop = (this.flags(this.level, this.x, this.z) & WalkFlag.Stair) !== 0 && this.heightMm(this.level, this.x, this.z) > 2500;
    const atHoleEdge = (this.flags(this.level, this.x, this.z) & WalkFlag.Door) !== 0;
    for (const ahead of [0.5, 1.0]) {
      const px = this.x + ux * ahead;
      const pz = this.z + uz * ahead;
      if (onRampTop && this.walkable(this.level - 1, px, pz)) {
        this.level -= 1; // off the ramp's top onto the upper landing
        this.x = px;
        this.z = pz;
        return;
      }

      if (atHoleEdge && this.walkable(this.level + 1, px, pz) && this.flags(this.level + 1, px, pz) & WalkFlag.Stair) {
        this.level += 1; // from the upper landing down onto the ramp's top
        this.x = px;
        this.z = pz;
        return;
      }
    }
  }

  private sync(): void {
    const y = this.floorY();
    if (this.mode === 'fp') {
      this.fp.position.set(this.x, y + EYE_M, this.z);
      this.fp.setTarget(new Vector3(this.x + Math.sin(this.yaw), y + EYE_M - 0.15, this.z - Math.cos(this.yaw)));
    } else {
      this.body.position.set(this.x, y + 1.1, this.z);
      this.body.rotation.y = -this.yaw;
      this.tp.target.set(this.x, y + 1.6, this.z);
      // Behind the walker: the camera sits opposite the facing direction.
      this.tp.alpha = Math.atan2(Math.cos(this.yaw), -Math.sin(this.yaw)) + Math.PI;
    }
  }

  private cell(level: number, x: number, z: number): { l: number; k: number } | null {
    const w = this.walk;
    if (!w || level < 0 || level >= w.levels.length) return null;
    const lv = w.levels[level]!;
    const cx = Math.floor((x - this.origin[0]!) / CELL) - lv.i0;
    const cz = Math.floor((z - this.origin[2]!) / CELL) - lv.j0;
    if (cx < 0 || cz < 0 || cx >= lv.width || cz >= lv.depth) return null;
    return { l: level, k: cz * lv.width + cx };
  }

  private flags(level: number, x: number, z: number): number {
    const c = this.cell(level, x, z);
    return c ? this.walk!.levels[c.l]!.flags[c.k]! : 0;
  }

  private heightMm(level: number, x: number, z: number): number {
    const c = this.cell(level, x, z);
    return c ? this.walk!.levels[c.l]!.heightMm[c.k]! : 0;
  }

  private walkable(level: number, x: number, z: number): boolean {
    return (this.flags(level, x, z) & WalkFlag.Walkable) !== 0;
  }
}
