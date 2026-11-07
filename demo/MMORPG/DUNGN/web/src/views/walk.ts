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
const TP_BOOM_M = 6;
const TP_MIN_M = 0.3; // never past the wall the boom stopped at (the body turns translucent below 2.5 m)
const TP_BETA = 1.2; // default pitch from the vertical
const TP_BETA_FLAT = 1.45; // flattest pitch under a low ceiling
const TP_WALL_TOP_M = 4.3; // kit walls are 4 m tall (+ trim)
const TP_CEIL_M = 3.3; // highest camera point above the storey's floor
const RADIUS_M = 0.35; // body radius: the eye never touches a wall face
const PROBES = [0.5, 1.0, 1.5]; // level-change probes ahead of a blocked move (m)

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
  /** First-person look pitch, radians (+ up); 0 = the default slightly-down gaze. Checks and shots set it. */
  pitch = 0;
  mode: 'fp' | 'tp' = 'fp';
  /** Third-person pitch from the vertical (the boom flattens it under low ceilings). */
  tpBeta = TP_BETA;
  /** Levels above this one are cut away (the viewer's level cut): no ceiling from them. */
  minVisibleLevel = 0;
  private readonly look = new Vector3();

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
    // Keys typed into the panel (seed, fields) never move the walker.
    const typing = (e: KeyboardEvent) => e.target instanceof HTMLInputElement || e.target instanceof HTMLSelectElement || e.target instanceof HTMLTextAreaElement;
    window.addEventListener('keydown', (e) => {
      if (!typing(e)) this.keys.add(e.code);
    });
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
    if (this.fits(this.level, nx, nz)) {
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
    for (const ahead of PROBES) {
      const px = this.x + ux * ahead;
      const pz = this.z + uz * ahead;
      if (onRampTop && this.fits(this.level - 1, px, pz)) {
        this.level -= 1; // off the ramp's top onto the upper landing
        this.x = px;
        this.z = pz;
        return;
      }

      if (atHoleEdge && this.fits(this.level + 1, px, pz) && this.flags(this.level + 1, px, pz) & WalkFlag.Stair) {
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
      if (this.pitch === 0) {
        this.fp.setTarget(this.look.set(this.x + Math.sin(this.yaw), y + EYE_M - 0.15, this.z - Math.cos(this.yaw)));
      } else {
        const cp = Math.cos(this.pitch);
        this.fp.setTarget(this.look.set(this.x + Math.sin(this.yaw) * cp, y + EYE_M + Math.sin(this.pitch), this.z - Math.cos(this.yaw) * cp));
      }
    } else {
      this.body.position.set(this.x, y + 1.1, this.z);
      this.body.rotation.y = -this.yaw;
      this.tp.target.set(this.x, y + 1.6, this.z);
      // Behind the walker: ArcRotate puts the camera at target + r·(cos α sin β, cos β, sin α sin β); behind = (−sin yaw, cos yaw).
      this.tp.alpha = Math.atan2(Math.cos(this.yaw), -Math.sin(this.yaw));
      this.tp.radius = this.boom();
      this.body.visibility = this.tp.radius < 2.5 ? 0.3 : 1; // a short boom: see past the body
    }
  }

  /** Third-person boom length: back along the facing until the walk grid ends (a wall), so the camera never sits inside one. */
  private boom(): number {
    const bx = -Math.sin(this.yaw);
    const bz = Math.cos(this.yaw);
    let r = 0;
    for (let d = 0.25; d <= TP_BOOM_M; d += 0.25) {
      const f = this.flags(this.level, this.x + bx * d, this.z + bz * d);
      if ((f & WalkFlag.Walkable) === 0 || (f & WalkFlag.Door) !== 0) break; // a wall, or a doorway's lintel
      r = d;
    }
    // Under the next level's floor (measured from the storey, not the ramp under the walker): flatten the pitch first,
    // then shorten the boom. Only where the level above has floor over the boom (an open landing has no ceiling).
    let covered = false;
    for (let d = 0; d <= TP_BOOM_M && !covered && this.level - 1 >= this.minVisibleLevel; d += 0.5) {
      covered = this.flags(this.level - 1, this.x + bx * d, this.z + bz * d) !== 0;
    }
    const storeyY = this.origin[1]! - this.level * this.levelM;
    // Nothing overhead and the sight line clears the wall tops (the level-cut views): walls cannot hold the boom. The line
    // from the target must pass above the first wall behind the walker, not only end above it.
    const targetY = this.floorY() + 1.6;
    const wallTop = storeyY + TP_WALL_TOP_M;
    const noWall = r >= TP_BOOM_M * Math.sin(this.tpBeta);
    const clears = noWall || targetY + (r + 0.25) / Math.tan(this.tpBeta) > wallTop;
    if (!covered && clears && targetY + TP_BOOM_M * Math.cos(this.tpBeta) > wallTop) {
      this.tp.beta = this.tpBeta;
      return TP_BOOM_M;
    }
    const headroom = covered ? Math.max(0.1, storeyY + TP_CEIL_M - (this.floorY() + 1.6)) : TP_BOOM_M;
    let len = Math.max(TP_MIN_M, Math.min(TP_BOOM_M, r - 0.3));
    this.tp.beta = Math.max(this.tpBeta, Math.min(TP_BETA_FLAT, Math.acos(Math.min(1, headroom / len))));
    len = Math.min(len, (r - 0.3) / Math.sin(this.tp.beta), headroom / Math.max(0.05, Math.cos(this.tp.beta)));
    return Math.max(TP_MIN_M, len);
  }
  /** Index of the walk cell under (x, z) on `level`, or −1 outside the grid (no allocation: called ~50× per frame). */
  private cell(level: number, x: number, z: number): number {
    const w = this.walk;
    if (!w || level < 0 || level >= w.levels.length) return -1;
    const lv = w.levels[level]!;
    const cx = Math.floor((x - this.origin[0]!) / CELL) - lv.i0;
    const cz = Math.floor((z - this.origin[2]!) / CELL) - lv.j0;
    if (cx < 0 || cz < 0 || cx >= lv.width || cz >= lv.depth) return -1;
    return cz * lv.width + cx;
  }

  private flags(level: number, x: number, z: number): number {
    const k = this.cell(level, x, z);
    return k < 0 ? 0 : this.walk!.levels[level]!.flags[k]!;
  }

  private heightMm(level: number, x: number, z: number): number {
    const k = this.cell(level, x, z);
    return k < 0 ? 0 : this.walk!.levels[level]!.heightMm[k]!;
  }

  /** The body (centre + four points at the radius) stands on walkable cells. */
  private fits(level: number, x: number, z: number): boolean {
    const r = RADIUS_M;
    return (
      this.walkable(level, x, z) &&
      this.walkable(level, x + r, z) &&
      this.walkable(level, x - r, z) &&
      this.walkable(level, x, z + r) &&
      this.walkable(level, x, z - r)
    );
  }

  private walkable(level: number, x: number, z: number): boolean {
    return (this.flags(level, x, z) & WalkFlag.Walkable) !== 0;
  }
}
