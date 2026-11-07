/**
 * Play scene (README §7, M4; lab `?play=1`): one keyboard-driven character on the THROWAWAY bench terrain, third-person
 * camera. Its purpose is to drive the whole request vocabulary (README §4.3) by hand: the mover and the terrain are
 * throwaway (MOTOR and TERRA own the real ones), the mixer and the vocabulary are AVATR's.
 *
 * Keys (also in `PLAY_KEYS`, shown in the panel):
 *   WASD move · Shift run · Space jump · Q / E or mouse drag turn · Tab cycles the stance (none, unarmed, 1h, 2h, dual, bow, rifle, staff, shield)
 *   1 attack · 2 cast shoot · 3 channel (hold) · 4 block (hold) · 5 raise · 6 summon · B block hit
 *   I J K L light hit from front / left / back / right (Alt + = heavy)
 *   Z X C V dodge left / back / right / front · F interact · U use item · G pick up · T throw
 *   R tool (cycles chop, dig, hammer, fish, saw, pickaxe, lockpick) · Y tool end
 *   N sit chair · M sit floor · , lie · . stand · 7 8 9 wave / cheer / flex · P die · O revive · 0 look-at / point-at target
 */
import { Color3, MeshBuilder, StandardMaterial, Vector3, type ArcRotateCamera, type Mesh, type Scene, type ShadowGenerator, type TransformNode } from '@babylonjs/core';
import { STANCES, type EventParams, type Mixer } from '../core/mixer';
import { benchLayout, heightAt, type Feature } from './throwaway-terrain';
import { buildTerrainMeshes } from './throwaway-terrain-mesh';
import { DEFAULT_MOVER, MOVER_DT, displaceMover, localVelocity, newMover, stepMover, type MoverConfig, type MoverEvents, type MoverInput, type MoverState } from './throwaway-mover';

export const PLAY_KEYS =
  'WASD move · Shift run · Space jump · Q/E turn · Tab stance · 1 attack (combo) · 2 cast · 3 channel (hold) · 4 block (hold) · 5 raise · 6 summon · B block hit · IJKL hit F/L/B/R (Alt heavy) · ZXCV dodge L/B/R/F · F interact · U use · G pick up · T throw · R tool · Y tool end · N/M sit chair/floor · , lie · . stand · 7/8/9 emotes · P die · O revive · 0 look target';

const TOOLS = ['chop', 'dig', 'hammer', 'fish', 'saw', 'pickaxe', 'lockpick'] as const;
const TURN_RATE = 2.5; // rad/s for Q / E

/** Gameplay events this frame, for the probe (the automation check reads which ones the mixer accepted). */
export interface PlayLogEntry {
  readonly t: number;
  readonly event: string;
  readonly params: EventParams;
  readonly accepted: boolean;
}

export class PlayController {
  readonly layout: readonly Feature[] = benchLayout();
  readonly mover: MoverState;
  readonly meshes: Mesh[];
  readonly target: Mesh;
  private readonly cfg: MoverConfig;
  private readonly ground = (x: number, z: number): number => heightAt(this.layout, x, z);
  private readonly input: MoverInput = { forward: 0, strafe: 0, run: false, jump: false, yaw: 0 };
  private readonly ev: MoverEvents = { jumped: false, landed: false, blocked: false };
  private readonly down = new Set<string>();
  private readonly pressed: { code: string; alt: boolean }[] = [];
  private readonly released: string[] = [];
  private acc = 0;
  private tool = 0;
  private dragX: number | null = null;
  private yawDelta = 0;
  private clock = 0;
  /** Look-at / point-at target on (key 0). */
  aimOn = false;
  readonly log: PlayLogEntry[] = [];
  private readonly lv = { forward: 0, lateral: 0 };

  constructor(
    scene: Scene,
    private readonly camera: ArcRotateCamera,
    shadows: ShadowGenerator | null,
    walkSpeed: number,
    runSpeed: number,
  ) {
    this.cfg = { ...DEFAULT_MOVER, walkSpeed, runSpeed };
    this.meshes = buildTerrainMeshes(scene, this.layout, shadows);
    this.mover = newMover(0, 2, this.ground);
    this.input.yaw = Math.PI / 2; // facing +x: the ramps and stairs ahead
    this.mover.yaw = this.input.yaw;
    const t = MeshBuilder.CreateSphere('play:target', { diameter: 0.25 }, scene);
    const tm = new StandardMaterial('play:target', scene);
    tm.emissiveColor = new Color3(1, 0.4, 0.1);
    t.material = tm;
    t.isVisible = false;
    this.target = t;
    const canvas = scene.getEngine().getRenderingCanvas();
    window.addEventListener('keydown', (e) => {
      if ((e.target as HTMLElement | null)?.tagName === 'INPUT') {
        return;
      }
      if (!e.repeat) {
        this.pressed.push({ code: e.code, alt: e.altKey });
      }
      this.down.add(e.code);
      if (e.code === 'Space' || e.code === 'Tab' || e.altKey) {
        e.preventDefault();
      }
    });
    window.addEventListener('keyup', (e) => {
      this.down.delete(e.code);
      this.released.push(e.code);
    });
    window.addEventListener('blur', () => this.down.clear());
    canvas?.addEventListener('pointerdown', (e) => {
      this.dragX = e.clientX;
    });
    window.addEventListener('pointerup', () => {
      this.dragX = null;
    });
    window.addEventListener('pointermove', (e) => {
      if (this.dragX !== null) {
        this.yawDelta += (e.clientX - this.dragX) * 0.006;
        this.dragX = e.clientX;
      }
    });
    camera.inputs.clear(); // the play camera follows the character
  }

  /** Busy postures (sitting, lying, tools, death) ignore movement input. */
  private immobile(m: Mixer): boolean {
    const base = m.active('base');
    for (let i = 0; i < base.length; i++) {
      const n = base[i] as string;
      if (n.startsWith('sit') || n.startsWith('lie') || n.startsWith('tool') || n === 'die') {
        return true;
      }
    }
    return false;
  }

  private send(m: Mixer, event: string, params: EventParams = {}): void {
    const accepted = m.event(event, params);
    this.log.push({ t: this.clock, event, params, accepted });
    if (this.log.length > 200) {
      this.log.shift();
    }
  }

  /**
   * One frame: keys → events, fixed-step mover, locomotion into the mixer, the character root placed and turned, the
   * camera behind it. The caller then runs `mixer.update(dt)` and writes the pose.
   */
  frame(dt: number, m: Mixer, root: TransformNode): void {
    this.clock += dt;
    for (const { code, alt } of this.pressed) {
      const heavy: EventParams['strength'] = alt ? 'heavy' : 'light';
      switch (code) {
        case 'Digit1': this.send(m, 'attack'); break;
        case 'Digit2': this.send(m, 'cast', { kind: 'shoot' }); break;
        case 'Digit3': this.send(m, 'cast', { kind: 'channel' }); break;
        case 'Digit4': this.send(m, 'block'); break;
        case 'Digit5': this.send(m, 'cast', { kind: 'raise' }); break;
        case 'Digit6': this.send(m, 'cast', { kind: 'summon' }); break;
        case 'KeyB': this.send(m, 'block_hit'); break;
        // the push is the direction the blow drives the body (character-local x = left, z = forward): from the front → back
        case 'KeyI': this.send(m, 'hit', { strength: heavy, push: [0, -1] }); break;
        case 'KeyJ': this.send(m, 'hit', { strength: heavy, push: [-1, 0] }); break;
        case 'KeyK': this.send(m, 'hit', { strength: heavy, push: [0, 1] }); break;
        case 'KeyL': this.send(m, 'hit', { strength: heavy, push: [1, 0] }); break;
        case 'KeyZ': this.send(m, 'dodge', { direction: 'left' }); break;
        case 'KeyX': this.send(m, 'dodge', { direction: 'back' }); break;
        case 'KeyC': this.send(m, 'dodge', { direction: 'right' }); break;
        case 'KeyV': this.send(m, 'dodge', { direction: 'front' }); break;
        case 'KeyF': this.send(m, 'interact'); break;
        case 'KeyU': this.send(m, 'use_item'); break;
        case 'KeyG': this.send(m, 'pick_up'); break;
        case 'KeyT': this.send(m, 'throw'); break;
        case 'KeyR': this.send(m, 'tool', { kind: TOOLS[this.tool] }); this.tool = (this.tool + 1) % TOOLS.length; break;
        case 'KeyY': this.send(m, 'tool_end'); break;
        case 'KeyN': this.send(m, 'sit', { kind: 'chair' }); break;
        case 'KeyM': this.send(m, 'sit', { kind: 'floor' }); break;
        case 'Comma': this.send(m, 'lie'); break;
        case 'Period': this.send(m, 'stand'); break;
        case 'Digit7': this.send(m, 'emote', { name: 'wave' }); break;
        case 'Digit8': this.send(m, 'emote', { name: 'cheer' }); break;
        case 'Digit9': this.send(m, 'emote', { name: 'flex' }); break;
        case 'KeyP': this.send(m, 'die'); break;
        case 'KeyO': this.send(m, 'revive'); break;
        case 'Digit0': this.aimOn = !this.aimOn; break;
        case 'Tab': {
          // the locomotion event's stance: none → each stance → none
          const cur = m.currentStance;
          const i = cur === null ? 0 : STANCES.indexOf(cur) + 1;
          const next = i < STANCES.length ? (STANCES[i] ?? null) : null;
          m.setStance(next);
          this.log.push({ t: this.clock, event: 'locomotion', params: { kind: next ?? 'none' }, accepted: true });
          break;
        }
        default: break;
      }
    }
    this.pressed.length = 0;
    for (const code of this.released) {
      if (code === 'Digit3') {
        this.send(m, 'cast_end', { kind: 'done' });
      } else if (code === 'Digit4') {
        this.send(m, 'block_end');
      }
    }
    this.released.length = 0;
    // movement
    const still = this.immobile(m);
    const k = (c: string): number => (this.down.has(c) ? 1 : 0);
    this.input.forward = still ? 0 : k('KeyW') - k('KeyS');
    this.input.strafe = still ? 0 : k('KeyD') - k('KeyA');
    this.input.run = this.down.has('ShiftLeft') || this.down.has('ShiftRight');
    this.input.yaw += (k('KeyE') - k('KeyQ')) * TURN_RATE * dt + (still ? 0 : this.yawDelta);
    this.yawDelta = 0;
    const wantJump = !still && this.down.has('Space');
    this.acc = Math.min(this.acc + dt, 0.25);
    while (this.acc >= MOVER_DT) {
      this.input.jump = wantJump;
      stepMover(this.mover, this.input, this.cfg, this.ground, this.ev);
      if (this.ev.jumped) {
        this.send(m, 'jump', { phase: 'start' });
      }
      if (this.ev.landed) {
        this.send(m, 'jump', { phase: 'land' });
      }
      this.acc -= MOVER_DT;
    }
    localVelocity(this.mover, this.lv);
    m.setLocomotion(this.lv.forward, this.lv.lateral); // both + left
    root.position.set(this.mover.x, this.mover.y, this.mover.z);
    root.rotationQuaternion = null;
    root.rotation.set(0, this.mover.yaw, 0);
    // camera: behind and above, looking at the chest
    const c = this.camera;
    c.target.set(this.mover.x, this.mover.y + 1.3, this.mover.z);
    c.alpha = Math.atan2(-Math.cos(this.mover.yaw), -Math.sin(this.mover.yaw));
    c.beta = 1.2;
    c.radius = 6;
    // target: 2 m ahead, 1.5 m up, circling slowly
    const a = this.clock * 0.8;
    this.target.isVisible = this.aimOn;
    this.target.position.set(this.mover.x + Math.sin(this.mover.yaw) * 2 + Math.cos(a), this.mover.y + 1.5 + 0.4 * Math.sin(a * 1.3), this.mover.z + Math.cos(this.mover.yaw) * 2 - Math.sin(a));
  }

  private readonly rm = { dx: 0, dz: 0 };
  /** Root motion travelled this session (metres), for the probe. */
  rootTravel = 0;

  /**
   * After the mixer's update: root motion (dodges) moves the mover, the clips' hips travel is removed from the pose, and
   * the root follows. Character frame x left / z forward → world through the yaw.
   */
  afterUpdate(m: Mixer, root: TransformNode): void {
    m.rootMotion(this.rm);
    if (this.rm.dx === 0 && this.rm.dz === 0) {
      return;
    }
    const sin = Math.sin(this.mover.yaw);
    const cos = Math.cos(this.mover.yaw);
    const wx = this.rm.dz * sin + this.rm.dx * cos;
    const wz = this.rm.dz * cos - this.rm.dx * sin;
    if (displaceMover(this.mover, wx, wz, this.cfg, this.ground)) {
      this.rootTravel += Math.hypot(wx, wz);
    }
    root.position.set(this.mover.x, this.mover.y, this.mover.z);
  }

  /** The aim target in world space, or null when off. */
  aimTarget(): Vector3 | null {
    return this.aimOn ? this.target.position : null;
  }
}
