/**
 * VAT atlas (M3 far tier, README §6.2): baked SKIN matrices (world × IBM: exactly what the live bone rows hold) per
 * (template × role clip × frame), 30 fps, baked lazily on the CPU the first time a character enters the VAT tier. Same
 * retarget and IBM as the CPU path, so the VAT pose is exact at the baked frames; between frames the shader lerps.
 *
 * Layout: a frame row is 24 bones × 4 texels (96 texels); rows wrap into K columns so the texture stays within
 * MAX_TEXTURE_SIZE (a 39-character roster × 5 clips × ~30 frames ≈ 6 000 rows would exceed WebGL2's guaranteed 2 048
 * in one column). Row r sits at x = (r % K) × 96, y = r / K. RGBA32F (half-float measured before it is considered).
 */
import { RawTexture, Texture, type Scene } from '@babylonjs/core';
import { Pose } from '../core/pose';
import { clipTime, sampleClip, type BoundClip } from '../core/clip';
import { invert4, mul, worldMatrices, type Topology } from '../core/skeleton';
import type { VatClip } from '../core/vat-player';
import { BONES_PER_ROW } from './instanced';

export const VAT_FPS = 30;
const ROW_TEXELS = BONES_PER_ROW * 4;
const ROW_FLOATS = ROW_TEXELS * 4;

export interface VatModel {
  readonly topology: Topology;
  readonly rest: Pose;
  readonly boneJoint: Int16Array;
  readonly ibm: Float32Array;
}

export interface VatRole {
  readonly bound: BoundClip;
  readonly duration: number;
  readonly loop: boolean;
  /**
   * Additive bake (VAT mixing option (b)): rows hold D = S(frame 0)⁻¹ · S(frame), the clip's change from its first frame
   * in each bone's own frame, blended toward identity by the per-bone mask weight. Composed in the shader as
   * S_base · lerp(I, D, w), so a hit plays on top of whatever the base clip is doing.
   */
  readonly additiveMask?: Float32Array;
}

export class VatAtlas {
  readonly columns: number;
  readonly height: number;
  readonly capacity: number;
  readonly data: Float32Array;
  readonly texture: RawTexture;
  private used = 0;
  private dirty = false;
  private readonly baked = new Map<string, Readonly<Record<string, VatClip>>>();
  /** Bake cost so far (ms), for the report. */
  bakeMs = 0;

  constructor(scene: Scene, capacityRows: number) {
    const gl = (scene.getEngine() as unknown as { _gl: WebGL2RenderingContext })._gl;
    const max = gl ? (gl.getParameter(gl.MAX_TEXTURE_SIZE) as number) : 4096;
    this.columns = Math.max(1, Math.floor(Math.min(max, 4096) / ROW_TEXELS));
    this.height = Math.max(1, Math.ceil(capacityRows / this.columns));
    if (this.height > max) {
      throw new Error(`VAT atlas: ${String(capacityRows)} rows need ${String(this.height)} texel rows > MAX_TEXTURE_SIZE ${String(max)}`);
    }
    this.capacity = this.columns * this.height;
    this.data = new Float32Array(this.columns * ROW_FLOATS * this.height);
    this.texture = RawTexture.CreateRGBATexture(this.data, this.columns * ROW_TEXELS, this.height, scene, false, false, Texture.NEAREST_SAMPLINGMODE, 1);
    this.texture.name = 'avatr-vat';
  }

  /** Bytes on the GPU (RGBA32F). */
  get bytes(): number {
    return this.data.byteLength;
  }

  get rowsUsed(): number {
    return this.used;
  }

  /** The baked clips under `key`, or null when not baked. */
  clipsOf(key: string): Readonly<Record<string, VatClip>> | null {
    return this.baked.get(key) ?? null;
  }

  /**
   * The baked clips of a model (template), baking them on first use. `key` identifies the skin (a template; levels that
   * share bone order and IBMs may share a key). Returns null when the atlas is full.
   */
  ensure(key: string, model: VatModel, roles: Readonly<Record<string, VatRole | null>>): Readonly<Record<string, VatClip>> | null {
    const have = this.baked.get(key);
    if (have) {
      return have;
    }
    const t0 = performance.now();
    const plan = Object.entries(roles).filter((e): e is [string, VatRole] => e[1] !== null);
    const need = plan.reduce((n, [, r]) => n + frameCount(r.duration), 0);
    if (this.used + need > this.capacity) {
      return null;
    }
    const pose = new Pose(model.rest.count);
    const world = new Float32Array(model.rest.count * 16);
    const refInv = new Float32Array(model.boneJoint.length * 16);
    const skin = new Float32Array(16);
    const delta = new Float32Array(16);
    const out: Record<string, VatClip> = {};
    for (const [name, r] of plan) {
      const n = frameCount(r.duration);
      const base = this.used;
      for (let f = 0; f < n; f++) {
        pose.copyFrom(model.rest);
        // loops: n frames over the period (frame n = frame 0); one-shots: n frames from 0 to the end inclusive
        const t = r.loop ? (f / n) * r.duration : (f / Math.max(1, n - 1)) * r.duration;
        sampleClip(r.bound, clipTime(t, r.duration, r.loop), pose);
        worldMatrices(model.topology, pose, world);
        if (r.additiveMask) {
          this.writeDeltaRow(base + f, f === 0, world, model, r.additiveMask, refInv, skin, delta);
        } else {
          this.writeRow(base + f, world, model.boneJoint, model.ibm);
        }
      }
      this.used += n;
      out[name] = { base, frames: n, duration: r.duration, loop: r.loop };
    }
    this.baked.set(key, out);
    this.dirty = true;
    this.bakeMs += performance.now() - t0;
    return out;
  }

  /** Additive row: per bone D = S0⁻¹ · S, lerped toward identity by the mask weight (frame 0 records S0⁻¹). */
  private writeDeltaRow(
    row: number,
    first: boolean,
    world: Float32Array,
    model: VatModel,
    mask: Float32Array,
    refInv: Float32Array,
    skin: Float32Array,
    delta: Float32Array,
  ): void {
    const x = (row % this.columns) * ROW_FLOATS;
    const y = Math.floor(row / this.columns);
    const base = y * this.columns * ROW_FLOATS + x;
    for (let s = 0; s < model.boneJoint.length; s++) {
      const j = model.boneJoint[s] ?? -1;
      if (j < 0) {
        // unmapped bone: identity delta (a zero row would scale its vertices by 1 − w in S_base · lerp(I, D, w))
        for (let i = 0; i < 16; i++) {
          this.data[base + s * 16 + i] = i % 5 === 0 ? 1 : 0;
        }
        continue;
      }
      mul(world, j * 16, model.ibm, s * 16, skin, 0);
      if (first) {
        invert4(skin, 0, refInv, s * 16);
      }
      mul(refInv, s * 16, skin, 0, delta, 0);
      const w = mask[s] ?? 0;
      for (let i = 0; i < 16; i++) {
        const id = i % 5 === 0 ? 1 : 0;
        this.data[base + s * 16 + i] = id + ((delta[i] ?? id) - id) * w;
      }
    }
  }

  private writeRow(row: number, world: Float32Array, boneJoint: Int16Array, ibm: Float32Array): void {
    const x = (row % this.columns) * ROW_FLOATS;
    const y = Math.floor(row / this.columns);
    const base = y * this.columns * ROW_FLOATS + x;
    for (let s = 0; s < boneJoint.length; s++) {
      const j = boneJoint[s] ?? -1;
      if (j >= 0) {
        mul(world, j * 16, ibm, s * 16, this.data, base + s * 16);
      }
    }
  }

  /** Uploads after new bakes (whole texture: bakes are rare, at tier entry). */
  upload(): void {
    if (this.dirty) {
      this.texture.update(this.data);
      this.dirty = false;
    }
  }

  dispose(): void {
    this.texture.dispose();
  }
}

export function frameCount(duration: number): number {
  return Math.max(2, Math.round(duration * VAT_FPS));
}
