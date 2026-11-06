// Dungeon lights (README §3.5): the bundle lists every emitter; Babylon caps lights per material, so the viewer lights
// only the N emitters nearest the camera target with a pool of point lights. N is a parameter (0 = ambient only) — the
// M5 light series sweeps it (off, 0, 4, 8, 16) to measure its frame cost.

import { Color3, type Material, PointLight, type Scene, StandardMaterial, Vector3 } from '@babylonjs/core';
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
    for (const mat of this.scene.materials as Material[]) {
      if (mat instanceof StandardMaterial) mat.maxSimultaneousLights = n + 2;
    }
  }

  /** Every 10th frame: assign the pool to the emitters nearest `p` on the visible levels. */
  update(p: Vector3): void {
    if (this.pool.length === 0 || this.frame++ % 10 !== 0) return;
    const near = this.emitters
      .filter((e) => e.level >= this.minLevel)
      .map((e) => ({ e, d: Vector3.DistanceSquared(e.pos, p) }))
      .sort((a, b) => a.d - b.d);
    this.pool.forEach((l, k) => {
      const hit = near[k];
      if (!hit) {
        l.intensity = 0;
        return;
      }
      l.position.copyFrom(hit.e.pos);
      l.range = hit.e.radius;
      l.diffuse = COLOURS[hit.e.colour] ?? COLOURS[0]!;
      l.intensity = 1.2;
    });
  }
}
