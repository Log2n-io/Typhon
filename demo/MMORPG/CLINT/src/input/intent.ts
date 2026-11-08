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
    // Pointer events, not mouse events: Babylon calls preventDefault() on pointerdown (scene.preventDefaultOnPointerDown),
    // and per the Pointer Events spec that suppresses the compatibility mousedown/mousemove/mouseup — mouse look never fired.
    // Button state comes from e.buttons (bit 0 left, bit 1 right), so chords (both buttons = run forward) work: a second
    // button pressed while one is held raises pointermove, not pointerdown.
    const buttons = (e: PointerEvent) => {
      this.lmb = (e.buttons & 1) !== 0;
      this.rmb = (e.buttons & 2) !== 0;
    };
    on(canvas, 'pointerdown', (e) => {
      buttons(e);
      if ((this.lmb || this.rmb) && document.pointerLockElement !== canvas) {
        // Pointer lock keeps the cursor from leaving the window mid-drag; refused locks (no user gesture, iframe) are harmless.
        Promise.resolve(canvas.requestPointerLock?.()).catch(() => {});
      }
    });
    on(window, 'pointerup', (e) => {
      buttons(e);
      if (!this.rmb && !this.lmb && document.pointerLockElement === canvas) document.exitPointerLock();
    });
    on(window, 'pointermove', (e) => {
      buttons(e);
      if (!this.rmb && !this.lmb) return;
      this.rig.rotate(-e.movementX * this.sensitivity, -e.movementY * this.sensitivity);
    });
    on(canvas, 'wheel', (e) => {
      e.preventDefault();
      this.rig.zoom(e.deltaY > 0 ? 1.12 : 1 / 1.12);
    });
  }

  /** One tick's input (reused object; values float32). */
  /**
   * Perf checkpoint (`?walk=1`): a scripted walk instead of the keyboard, the same every run. Run forward, turn the camera
   * 0.25 rad/s (a ~24 m circle at run speed through the town), jump every 4 s. `tick` is the input's tick (R9).
   */
  scripted = false;
  private scriptTick = 0;

  sample(): MoveInput {
    if (this.scripted) return this.sampleScripted();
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

  private sampleScripted(): MoveInput {
    const t = this.scriptTick++;
    this.rig.yaw = t * (0.25 / 30);
    facingOf(this.rig.yaw, this.facing);
    const o = this.out;
    o.forward = 1;
    o.strafe = 0;
    o.buttons = t % 120 === 0 ? MoveButtons.Jump : 0;
    o.fx = this.facing.fx;
    o.fz = this.facing.fz;
    return o;
  }

  private readonly live = { fx: 0, fz: -1 };

  /**
   * The hero's facing to RENDER this frame (frame rate), or null to keep the simulated one. While the player steers (right
   * button, a move key, the scripted walk) the facing follows the camera every frame; the simulation consumes the same
   * facing once per tick (sample). Rendering the 30 Hz value under a 60–144 Hz camera made right-drag turns shake.
   */
  renderFacing(): { fx: number; fz: number } | null {
    const k = this.keys;
    const steering = this.scripted || this.rmb || k.has('KeyW') || k.has('KeyS') || k.has('KeyA') || k.has('KeyD');
    if (!steering) return null;
    facingOf(this.rig.yaw, this.live);
    return this.live;
  }

  /** Free look (left button only): the camera orbits without turning the hero. */
  get freeLook(): boolean {
    return this.lmb && !this.rmb;
  }

  dispose(): void {
    for (const d of this.disposers) d();
  }
}
