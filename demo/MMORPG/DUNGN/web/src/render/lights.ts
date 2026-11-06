// Dungeon lights (README §3.5): the bundle lists every emitter; Babylon caps lights per material, so the viewer lights
// only the N emitters nearest the camera target with a pool of point lights. N is a parameter (0 = ambient only) — the
// M5 light series sweeps it (off, 0, 4, 8, 16) to measure its frame cost.

import { Color3, type Material, PointLight, type Scene, Vector3 } from '@babylonjs/core';
import type { Manifest } from '../api';

const COLOURS = [new Color3(1.0, 0.62, 0.3), new Color3(1.0, 0.8, 0.5)]; // torch, candle

export class LightPool {
  private readonly scene: Scene;
  private pool: PointLight[] = [];
  private emitters: { pos: Vector3; radius: number; colour: number; level: number }[] = [];
  private frame = 0;
  minLevel = 0;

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
    this.emitters = (m.lights ?? []).map((l) => ({
      pos: new Vector3(o[0]! + l.position[0]!, o[1]! + l.position[1]!, o[2]! + l.position[2]!),
      radius: l.radius,
      colour: l.colour,
      level: l.level,
    }));
  }

  /** Resizes the pool; every material is told it may receive the pool plus the two ambient lights. */
  setCount(n: number): void {
    while (this.pool.length > n) this.pool.pop()!.dispose();
    while (this.pool.length < n) {
      const l = new PointLight(`torch${this.pool.length}`, Vector3.Zero(), this.scene);
      l.intensity = 0;
      this.pool.push(l);
    }
    // Every lit material, not only StandardMaterial: the kit's shared material is the glTF PBRMaterial, whose default of 4
    // capped the M5 light series (8 and 16 lights rendered as 4).
    for (const mat of this.scene.materials as Material[]) {
      if ('maxSimultaneousLights' in mat) (mat as Material & { maxSimultaneousLights: number }).maxSimultaneousLights = n + 2;
    }
    this.lit = n + 2;
  }

  /** Every 10th frame: assign the pool to the emitters nearest `p` on the visible levels. */
  update(p: Vector3): void {
    if (this.pool.length === 0 || this.frame++ % 10 !== 0) return;
    // The k nearest emitters by insertion into a k-slot list (k = pool size ≤ 16): O(E·k), no allocation, no sort.
    const k = this.pool.length;
    if (this.bestIdx.length !== k) {
      this.bestIdx = new Int32Array(k);
      this.bestD = new Float64Array(k);
    }
    let found = 0;
    for (let e = 0; e < this.emitters.length; e++) {
      const em = this.emitters[e]!;
      if (em.level < this.minLevel) continue;
      const d = Vector3.DistanceSquared(em.pos, p);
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
    for (let s = 0; s < k; s++) {
      const l = this.pool[s]!;
      if (s >= found) {
        l.intensity = 0;
        continue;
      }
      const hit = this.emitters[this.bestIdx[s]!]!;
      l.position.copyFrom(hit.pos);
      l.range = hit.radius;
      l.diffuse = COLOURS[hit.colour] ?? COLOURS[0]!;
      l.intensity = 1.2;
    }
  }
}
