// Dungeon lights (README §3.5): the bundle lists every emitter; Babylon caps lights per material, so the viewer lights
// only the N emitters nearest the camera target with a pool of point lights. N is a parameter (0 = ambient only) — the
// M5 light series sweeps it (off, 0, 4, 8, 16) to measure its frame cost. At walk height the pool is room-aware: lights
// pass through walls (no shadows), so a torch in the next room must not take a slot from one in the room you stand in.

import { Color3, Light, type Material, PointLight, type Scene, SpotLight, Vector3 } from '@babylonjs/core';
import type { Manifest } from '../api';
import { flicker } from './flames';

const COLOURS = [new Color3(1.0, 0.46, 0.14), new Color3(1.0, 0.6, 0.26), new Color3(0.75, 0.85, 1.0)]; // torch, candle, light shaft

export class LightPool {
  private readonly scene: Scene;
  private pool: PointLight[] = [];
  /**
   * Light shafts (colour 2) are not point lights: a point 5.5 m up washes the whole room. The nearest shaft drives one
   * downward spot (cone through the hole, soft edge), outside the point pool, so it never takes a torch's slot.
   */
  private spot: SpotLight | null = null;
  /** Full cone angle of a shaft (a ~2.5 m pool on the floor 5.5 m below the emitter). */
  shaftAngle = 0.84;
  shaftIntensityPerM2 = 6;
  private emitters: { pos: Vector3; radius: number; colour: number; level: number; room: number }[] = [];
  /** Room id per (level, cell), from the manifest's room rows; 0 = no room. */
  private rooms = new Map<number, number>();
  private cellM = 4;
  private origin: readonly number[] = [0, 0, 0];
  /** An emitter outside the walker's room ranks as if this many times farther (walk height only). */
  otherRoomPenalty = 3;
  private frame = 0;
  minLevel = 0;
  /**
   * Intensity per square metre of emitter radius: the kit is glTF PBR, whose point lights fall off as 1/d² (candela), so
   * a fixed intensity lit a 9 m light shaft as weakly as a 5 m candle. I = k·r² gives every emitter the same brightness
   * at the same fraction of its radius (4k at r/2), and the glTF window brings it to zero at r.
   */
  intensityPerM2 = 0.6;


  constructor(scene: Scene) {
    this.scene = scene;
  }

  get count(): number {
    return this.pool.length;
  }

  get emitterCount(): number {
    return this.emitters.length;
  }

  private lit = 2;
  /** Per pool slot: the emitter it lights (−1 = none) and its unflickered intensity. */
  private slotEmitter = new Int32Array(0);
  private slotBase = new Float64Array(0);
  private bestIdx = new Int32Array(0);
  private bestD = new Float64Array(0);

  /** Lights the materials actually accept (the lowest maxSimultaneousLights over the scene's lit materials). */
  get materialCap(): number {
    let cap = Infinity;
    for (const mat of this.scene.materials as Material[]) {
      if ('maxSimultaneousLights' in mat) cap = Math.min(cap, (mat as Material & { maxSimultaneousLights: number }).maxSimultaneousLights);
    }
    return Number.isFinite(cap) ? cap : this.lit;
  }

  setBundle(m: Manifest): void {
    const o = m.frame.origin;
    this.origin = o;
    this.cellM = m.frame.cell_m;
    this.rooms.clear();
    for (const r of m.rooms) {
      for (const row of r.rows) for (let i = row[1]!; i <= row[2]!; i++) this.rooms.set(LightPool.key(r.level, i, row[0]!), r.id);
    }
    this.emitters = (m.lights ?? []).map((l) => ({
      pos: new Vector3(o[0]! + l.position[0]!, o[1]! + l.position[1]!, o[2]! + l.position[2]!),
      radius: l.radius,
      colour: l.colour,
      level: l.level,
      room: this.roomAt(l.level, o[0]! + l.position[0]!, o[2]! + l.position[2]!),
    }));
  }

  private static key(level: number, i: number, j: number): number {
    return (level * 4096 + j) * 4096 + i;
  }

  /** The room containing world (x, z) on `level`; 0 when none. */
  roomAt(level: number, x: number, z: number): number {
    const i = Math.floor((x - this.origin[0]!) / this.cellM);
    const j = Math.floor((z - this.origin[2]!) / this.cellM);
    return this.rooms.get(LightPool.key(level, i, j)) ?? 0;
  }

  /** Resizes the pool; every material is told it may receive the pool, the shaft spot and the two ambient lights. */
  setCount(n: number): void {
    while (this.pool.length > n) this.pool.pop()!.dispose();
    while (this.pool.length < n) {
      const l = new PointLight(`torch${this.pool.length}`, Vector3.Zero(), this.scene);
      l.intensity = 0;
      l.falloffType = Light.FALLOFF_GLTF; // 1/d² windowed to 0 at `range` (KHR_lights_punctual): no hard rim, radius honoured
      this.pool.push(l);
    }
    // Every lit material, not only StandardMaterial: the kit's shared material is the glTF PBRMaterial, whose default of 4
    // capped the M5 light series (8 and 16 lights rendered as 4).
    for (const mat of this.scene.materials as Material[]) {
      if ('maxSimultaneousLights' in mat) (mat as Material & { maxSimultaneousLights: number }).maxSimultaneousLights = n + 3;
    }
    this.lit = n + 3;
    if (n > 0 && !this.spot) {
      this.spot = new SpotLight('shaft', Vector3.Zero(), new Vector3(0, -1, 0), this.shaftAngle, 2, this.scene);
      this.spot.falloffType = Light.FALLOFF_GLTF;
      this.spot.diffuse = COLOURS[2]!;
      this.spot.intensity = 0;
    } else if (n === 0 && this.spot) {
      this.spot.dispose();
      this.spot = null;
    }
  }

  /**
   * Every 10th frame: assign the pool to the emitters nearest `p` on the visible levels. `room` (walk height: the walker's
   * room, 0 = overview) ranks emitters elsewhere `otherRoomPenalty` times farther.
   */
  update(p: Vector3, force = false, room = 0, fx = 0, fz = 0): void {
    if (this.pool.length === 0) return;
    if (this.frame++ % 10 !== 0 && !force) return;
    // The k nearest emitters by insertion into a k-slot list (k = pool size ≤ 16): O(E·k), no allocation, no sort.
    const k = this.pool.length;
    if (this.bestIdx.length !== k) {
      this.bestIdx = new Int32Array(k);
      this.bestD = new Float64Array(k);
    }
    let found = 0;
    let shaft = -1;
    let shaftD = Infinity;
    for (let e = 0; e < this.emitters.length; e++) {
      const em = this.emitters[e]!;
      if (em.level < this.minLevel) continue;
      const pen = room !== 0 && em.room !== room ? this.otherRoomPenalty * this.otherRoomPenalty : 1;
      // Behind the viewer (walk height: facing (fx, fz)) ranks 2× farther: the lights you look at win the budget.
      const behind = (fx !== 0 || fz !== 0) && (em.pos.x - p.x) * fx + (em.pos.z - p.z) * fz < 0 ? 4 : 1;
      const d = Vector3.DistanceSquared(em.pos, p) * pen * behind;
      if (em.colour === 2) {
        if (d < shaftD) {
          shaftD = d;
          shaft = e;
        }
        continue;
      }
      if (found === k && d >= this.bestD[k - 1]!) continue;
      let slot = found < k ? found++ : k - 1;
      while (slot > 0 && this.bestD[slot - 1]! > d) {
        this.bestD[slot] = this.bestD[slot - 1]!;
        this.bestIdx[slot] = this.bestIdx[slot - 1]!;
        slot--;
      }
      this.bestD[slot] = d;
      this.bestIdx[slot] = e;
    }
    if (this.slotEmitter.length !== k) {
      this.slotEmitter = new Int32Array(k);
      this.slotBase = new Float64Array(k);
    }
    for (let s = 0; s < k; s++) {
      const l = this.pool[s]!;
      if (s >= found) {
        l.intensity = 0;
        this.slotEmitter[s] = -1;
        continue;
      }
      this.slotEmitter[s] = this.bestIdx[s]!;
      const hit = this.emitters[this.bestIdx[s]!]!;
      l.position.copyFrom(hit.pos);
      l.range = hit.radius;
      l.diffuse = COLOURS[hit.colour] ?? COLOURS[0]!;
      l.intensity = this.intensityPerM2 * hit.radius * hit.radius;
      this.slotBase[s] = l.intensity;
    }
    if (this.spot) {
      const sh = shaft >= 0 ? this.emitters[shaft]! : null;
      this.spot.intensity = sh ? this.shaftIntensityPerM2 * sh.radius * sh.radius : 0;
      if (sh) {
        this.spot.position.copyFrom(sh.pos);
        this.spot.range = sh.radius;
        this.spot.angle = this.shaftAngle;
      }
    }
  }

  /** The shaft spot's emitter position, or null (tests and shots). */
  get shaftAt(): Vector3 | null {
    return this.spot && this.spot.intensity > 0 ? this.spot.position : null;
  }

  /** Per frame: each lit torch / candle slot's intensity wobbles ±10 % with its emitter's seed (the shaft spot is steady). */
  flicker(t: number): void {
    for (let s = 0; s < this.slotEmitter.length && s < this.pool.length; s++) {
      const e = this.slotEmitter[s]!;
      if (e < 0) continue;
      this.pool[s]!.intensity = this.slotBase[s]! * (1 + 0.1 * flicker(t, e));
    }
  }

  /** The seed of the emitter a flame at `p` feeds: the nearest emitter within 1.5 m (its index), else a position hash. */
  seedNear(p: readonly [number, number, number]): number {
    let best = -1;
    let bd = 1.5 * 1.5;
    for (let e = 0; e < this.emitters.length; e++) {
      const q = this.emitters[e]!.pos;
      const d = (q.x - p[0]) ** 2 + (q.y - p[1]) ** 2 + (q.z - p[2]) ** 2;
      if (d < bd) {
        bd = d;
        best = e;
      }
    }
    return best >= 0 ? best : Math.abs(Math.round(p[0] * 7 + p[2] * 13)) + 0.5;
  }
}
