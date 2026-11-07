// Fly + walk camera: mouse-drag look (Babylon's FreeCamera mouse input) and our own movement.
//  - fly: WASD/QE, speed scaled by altitude, Shift ×4;
//  - walk (G toggles): moves on the ground plane, eye held at `eyeHeightM` above the collision surface sampled by
//    `groundAt` (the editor's sampler of the chunk triangles, D7). Not MOTOR: no slope limit, no collision.

import { Ray, type Scene, UniversalCamera, Vector3 } from '@babylonjs/core';

export class FlyCamera {
  readonly camera: UniversalCamera;
  walking = false;
  /** Eye height above ground in walk mode; a parameter sized against the KayKit figure (D15, README §8.3). */
  eyeHeightM = 1.9;
  walkSpeed = 6;
  /** World sea level (world.json sea_level_m): the walk camera wades at it, never under it. */
  seaLevelM = 0;
  onModeChange: (walking: boolean) => void = () => {};
  /** Touch controls (editor/mobile.ts): x = right, y = forward (−1…1, analog), up = climb (±1, fly only). */
  readonly touchMove = { x: 0, y: 0, up: 0 };
  private readonly keys = new Set<string>();
  // Reused per frame (no per-frame allocation, M2).
  private readonly ray = new Ray(Vector3.Zero(), Vector3.Forward(), 1);
  private readonly fwd = new Vector3();
  private readonly right = new Vector3();
  private readonly move = new Vector3();
  private readonly groundAt: (x: number, z: number) => number;

  constructor(scene: Scene, canvas: HTMLCanvasElement, pos: Vector3, pitch: number, yaw: number, groundAt: (x: number, z: number) => number) {
    const cam = new UniversalCamera('fly', pos, scene);
    cam.rotation.set(pitch, yaw, 0);
    cam.minZ = 0.25;
    cam.inputs.removeByType('FreeCameraKeyboardMoveInput');
    cam.inputs.removeByType('FreeCameraTouchInput');
    cam.angularSensibility = 1500;
    cam.attachControl(canvas, true);
    this.camera = cam;
    this.groundAt = groundAt;

    window.addEventListener('keydown', (e) => {
      const tg = e.target;
      if (tg instanceof HTMLInputElement || tg instanceof HTMLSelectElement || tg instanceof HTMLTextAreaElement
        || (tg instanceof HTMLElement && tg.isContentEditable)) return;
      if (e.code === 'KeyG' && !e.repeat) {
        this.walking = !this.walking;
        this.onModeChange(this.walking);
        return;
      }
      this.keys.add(e.code);
    });
    window.addEventListener('keyup', (e) => this.keys.delete(e.code));
    window.addEventListener('blur', () => this.keys.clear());

    scene.onBeforeRenderObservable.add(() => this.step(scene.getEngine().getDeltaTime() / 1000));
  }

  get speed(): number {
    const fast = this.keys.has('ShiftLeft') || this.keys.has('ShiftRight');
    if (this.walking) return fast ? this.walkSpeed * 2.5 : this.walkSpeed;
    const base = Math.max(10, Math.abs(this.camera.position.y) * 0.5);
    return fast ? base * 4 : base;
  }

  private step(dt: number): void {
    const t = this.touchMove;
    const touching = t.x !== 0 || t.y !== 0 || t.up !== 0;
    if (this.keys.size === 0 && !touching && !this.walking) return;
    const fwd = this.fwd.copyFrom(this.camera.getForwardRayToRef(this.ray, 1).direction);
    if (this.walking) {
      fwd.y = 0;
      if (fwd.lengthSquared() > 1e-8) fwd.normalize();
    }
    const right = Vector3.CrossToRef(fwd, Vector3.UpReadOnly, this.right).normalize(); // right-handed: forward × up = right
    const move = this.move.setAll(0);
    if (this.keys.has('KeyW')) move.addInPlace(fwd);
    if (this.keys.has('KeyS')) move.subtractInPlace(fwd);
    if (this.keys.has('KeyD')) move.addInPlace(right);
    if (this.keys.has('KeyA')) move.subtractInPlace(right);
    if (!this.walking) {
      if (this.keys.has('KeyE')) move.y += 1;
      if (this.keys.has('KeyQ')) move.y -= 1;
    }
    if (move.lengthSquared() > 0) move.normalize();
    // Touch: analog (the stick's deflection scales the speed), added to the keys.
    if (touching) {
      fwd.scaleAndAddToRef(t.y, move); // no Vector3 per frame (review 2026-11-07)
      right.scaleAndAddToRef(t.x, move);
      if (!this.walking) move.y += t.up;
      const l = move.length();
      if (l > 1) move.scaleInPlace(1 / l);
    }
    if (move.lengthSquared() > 0) this.camera.position.addInPlace(move.scaleInPlace(this.speed * dt));

    if (this.walking) {
      const g = this.groundAt(this.camera.position.x, this.camera.position.z);
      if (Number.isFinite(g)) this.camera.position.y = Math.max(g, this.seaLevelM) + this.eyeHeightM; // wade, never under
    }
  }
}
