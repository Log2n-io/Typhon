// Lanterns at night (4c, Loïc via mmo-main; ASSET catalogue 75: `light` block + `_FLAGS` R glow on every curated lantern).
//  - Every lantern glows (kit-draw.ts GlowPlugin, driven by skyState.lampGlow: off by day, on after sunset).
//  - The NEAREST few also light the ground and walls: a fixed pool of POOL point lights, always enabled (a stable light count:
//    no shader recompile when lanterns come and go), placed on the nearest candidates at each props rebuild, intensity
//    following the night. Pool + sun + hemisphere must fit every lit material's light limit (MAX_LIGHTS, set on the
//    terrain and kit materials): asserted, so no light is ever dropped silently.

import { Color3, PointLight, type Scene, Vector3 } from '@babylonjs/core';
import { skyState } from './sky';

/** Point lights in the pool. */
export const POOL = 4;
/** Lights every lit material must accept: sun + hemisphere + the pool. */
export const MAX_LIGHTS = 2 + POOL;
/** Floats per candidate: x, y, z, radius, r, g, b. */
const C = 7;

export class LanternLights {
  private readonly lights: PointLight[] = [];
  /** Candidates of the last rebuild: x, y, z, radius, r, g, b per lantern (world; review 2026-11-07: one colour per lantern). */
  private cand = new Float64Array(0);
  private n = 0;
  private readonly best = new Int32Array(POOL);
  private readonly d2 = new Float64Array(POOL);
  /** Lanterns lit by a real light at the last placement (diagnostic). */
  lit = 0;

  constructor(scene: Scene) {
    if (scene.lights.length + POOL > MAX_LIGHTS) {
      throw new Error(`lantern pool: ${scene.lights.length} scene lights + ${POOL} > the materials' limit ${MAX_LIGHTS}`);
    }
    for (let i = 0; i < POOL; i++) {
      const l = new PointLight(`lantern${i}`, new Vector3(0, -10000, 0), scene);
      l.diffuse = new Color3(1, 0.72, 0.4);
      l.specular = Color3.Black();
      l.intensity = 0;
      l.range = 8;
      this.lights.push(l);
    }
  }

  dispose(): void {
    for (const l of this.lights) l.dispose();
    this.lights.length = 0;
    this.n = 0;
  }

  /** Starts a props rebuild (no candidates yet). */
  begin(): void {
    this.n = 0;
  }

  /** A lantern's light at world (x, y, z), reach `radiusM`, colour (linear-ish 0–1). */
  add(x: number, y: number, z: number, radiusM: number, r: number, g: number, b: number): void {
    if (this.cand.length < (this.n + 1) * C) {
      const grown = new Float64Array(Math.max(64 * C, this.cand.length * 2));
      grown.set(this.cand);
      this.cand = grown;
    }
    const o = this.n * C;
    this.cand[o] = x;
    this.cand[o + 1] = y;
    this.cand[o + 2] = z;
    this.cand[o + 3] = radiusM;
    this.cand[o + 4] = r;
    this.cand[o + 5] = g;
    this.cand[o + 6] = b;
    this.n++;
  }

  /** Puts the pool on the POOL candidates nearest the camera; the rest glow only. */
  place(camX: number, camY: number, camZ: number): void {
    const best = this.best, d2 = this.d2;
    let used = 0;
    for (let i = 0; i < this.n; i++) {
      const o = i * C, dx = this.cand[o]! - camX, dy = this.cand[o + 1]! - camY, dz = this.cand[o + 2]! - camZ, d = dx * dx + dy * dy + dz * dz;
      if (used < POOL) {
        best[used] = i;
        d2[used] = d;
        used++;
      } else {
        let w = 0;
        for (let k = 1; k < POOL; k++) if (d2[k]! > d2[w]!) w = k;
        if (d < d2[w]!) {
          best[w] = i;
          d2[w] = d;
        }
      }
    }
    for (let k = 0; k < this.lights.length; k++) { // none once disposed
      const l = this.lights[k]!;
      if (k >= used) {
        l.position.set(0, -10000, 0);
        continue;
      }
      const o = best[k]! * C;
      l.position.set(this.cand[o]!, this.cand[o + 1]!, this.cand[o + 2]!);
      l.range = this.cand[o + 3]! * 1.5;
      l.diffuse.set(this.cand[o + 4]!, this.cand[o + 5]!, this.cand[o + 6]!);
    }
    this.lit = used;
  }

  /** Per frame: intensity follows the night (skyState.lampGlow). */
  update(): void {
    const k = skyState.lampGlow * 1.6;
    for (const l of this.lights) l.intensity = l.position.y < -9000 ? 0 : k;
  }
}
