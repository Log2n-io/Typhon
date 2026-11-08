// Keyboard + mouse → MoveInput (design §5.2 step 1, §7). WASD move, Space jump, Z toggles walk; right button held =
// mouse-look that also turns the hero (WoW style); left button held = free look (camera only); wheel = zoom.
// Facing follows the camera's horizontal forward while moving or right-button looking, else it keeps the last facing.

import { MoveButtons, type MoveInput } from '@mmorpg/motor';
import { facingOf, type OrbitRig } from '../camera/orbit';

export class Intent {
  private readonly keys = new Set<string>();
  private rmb = false;
  private lmb = false;
  private walk = false;
  private jumpLatched = false;
  private readonly facing = { fx: 0, fz: -1 };
  private readonly out: MoveInput = { forward: 0, strafe: 0, buttons: 0, fx: 0, fz: -1 };
  private readonly disposers: (() => void)[] = [];

  constructor(canvas: HTMLCanvasElement, private readonly rig: OrbitRig, private readonly sensitivity = 0.0025) {
    const on = <K extends keyof WindowEventMap>(t: EventTarget, type: K, f: (e: WindowEventMap[K]) => void) => {
      t.addEventListener(type, f as EventListener);
      this.disposers.push(() => t.removeEventListener(type, f as EventListener));
    };
    on(window, 'keydown', (e) => {
      if (e.code === 'KeyZ' && !e.repeat) this.walk = !this.walk;
      if (e.code === 'Space') this.jumpLatched = true; // a tap between two ticks is not lost
      this.keys.add(e.code);
    });
    on(window, 'keyup', (e) => this.keys.delete(e.code));
    on(window, 'blur', () => this.keys.clear());
    on(canvas, 'contextmenu', (e) => e.preventDefault());
    on(canvas, 'mousedown', (e) => {
      if (e.button === 2) this.rmb = true;
      if (e.button === 0) this.lmb = true;
      if (e.button === 0 || e.button === 2) void canvas.requestPointerLock?.();
    });
    on(window, 'mouseup', (e) => {
      if (e.button === 2) this.rmb = false;
      if (e.button === 0) this.lmb = false;
      if (!this.rmb && !this.lmb && document.pointerLockElement === canvas) document.exitPointerLock();
    });
    on(window, 'mousemove', (e) => {
      if (!this.rmb && !this.lmb) return;
      this.rig.rotate(-e.movementX * this.sensitivity, -e.movementY * this.sensitivity);
    });
    on(canvas, 'wheel', (e) => {
      e.preventDefault();
      this.rig.zoom(e.deltaY > 0 ? 1.12 : 1 / 1.12);
    });
  }

  /** One tick's input (reused object; values float32). */
  sample(): MoveInput {
    const k = this.keys;
    const fwd = (k.has('KeyW') || (this.rmb && this.lmb) ? 1 : 0) - (k.has('KeyS') ? 1 : 0);
    const str = (k.has('KeyD') ? 1 : 0) - (k.has('KeyA') ? 1 : 0);
    const o = this.out;
    o.forward = fwd;
    o.strafe = str;
    o.buttons = (this.walk ? MoveButtons.Walk : 0) | (this.jumpLatched || k.has('Space') ? MoveButtons.Jump : 0);
    this.jumpLatched = false;
    if (fwd !== 0 || str !== 0 || this.rmb) facingOf(this.rig.yaw, this.facing);
    o.fx = this.facing.fx;
    o.fz = this.facing.fz;
    return o;
  }

  /** Free look (left button only): the camera orbits without turning the hero. */
  get freeLook(): boolean {
    return this.lmb && !this.rmb;
  }

  dispose(): void {
    for (const d of this.disposers) d();
  }
}
