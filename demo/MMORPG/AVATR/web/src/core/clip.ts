/**
 * Clip tracks and their sampler. Pure: no Babylon.
 *
 * A {@link Clip} is extracted once per animset and shared by every character of the rig; it names joints. A
 * {@link BoundClip} is that clip resolved against one {@link JointSet} (channels for absent joints are dropped).
 * KayKit samplers are all LINEAR (measured on catalogue 7: 11 016 of 11 016), with per-channel key times, many channels
 * holding 1–2 keys.
 */
import type { JointSet, Pose } from './pose';

export const Path = { Translation: 0, Rotation: 1, Scale: 2 } as const;
export type Path = (typeof Path)[keyof typeof Path];

export interface Channel {
  readonly joint: string;
  readonly path: Path;
  /** Key times in seconds from the clip start, strictly increasing. */
  readonly times: Float32Array;
  /** 3 floats per key (translation, scale) or 4 (rotation `[x, y, z, w]`). */
  readonly values: Float32Array;
}

export interface Clip {
  readonly name: string;
  readonly duration: number;
  readonly channels: readonly Channel[];
}

export interface BoundChannel {
  readonly joint: number;
  readonly path: Path;
  readonly times: Float32Array;
  readonly values: Float32Array;
}

export interface BoundClip {
  readonly clip: Clip;
  readonly channels: readonly BoundChannel[];
  /** Joint names the clip animates that the target set lacks (e.g. handslots on Mannequin_Medium). */
  readonly missing: readonly string[];
}

export function bindClip(clip: Clip, joints: JointSet): BoundClip {
  const channels: BoundChannel[] = [];
  const missing = new Set<string>();
  for (const c of clip.channels) {
    const j = joints.index.get(c.joint);
    if (j === undefined) {
      missing.add(c.joint);
      continue;
    }
    channels.push({ joint: j, path: c.path, times: c.times, values: c.values });
  }
  return { clip, channels, missing: [...missing].sort() };
}

/** Wraps (loop) or clamps (one-shot) a time into `[0, duration]`. */
export function clipTime(time: number, duration: number, loop: boolean): number {
  if (duration <= 0) {
    return 0;
  }
  if (loop) {
    const t = time % duration;
    return t < 0 ? t + duration : t;
  }
  return time < 0 ? 0 : time > duration ? duration : time;
}

/** Index of the last key with `times[k] <= t`, or -1 before the first key. */
function keyBefore(times: Float32Array, t: number): number {
  let lo = 0;
  let hi = times.length - 1;
  if (t < (times[0] ?? 0)) {
    return -1;
  }
  if (t >= (times[hi] ?? 0)) {
    return hi;
  }
  while (hi - lo > 1) {
    const mid = (lo + hi) >> 1;
    if ((times[mid] ?? 0) <= t) {
      lo = mid;
    } else {
      hi = mid;
    }
  }
  return lo;
}

/**
 * Writes the clip's value at `time` (seconds, already wrapped/clamped) into `pose` for every bound channel. Joints the
 * clip does not animate keep whatever `pose` held.
 */
export function sampleClip(bound: BoundClip, time: number, pose: Pose): void {
  const chans = bound.channels;
  for (let ci = 0; ci < chans.length; ci++) {
    const ch = chans[ci] as BoundChannel;
    const k = keyBefore(ch.times, time);
    const last = ch.times.length - 1;
    const a = k < 0 ? 0 : k;
    const b = k < 0 || k >= last ? a : k + 1;
    const ta = ch.times[a] ?? 0;
    const tb = ch.times[b] ?? 0;
    const u = b === a || tb <= ta ? 0 : (time - ta) / (tb - ta);
    if (ch.path === Path.Rotation) {
      // slerpInto inlined: a non-inlined call boxed `u` into a heap number per channel per sample (allocation profile,
      // M3: sampleClip was 25 % of the near tier's 20 MB/s)
      const src = ch.values;
      const ia = a * 4;
      const ib = b * 4;
      const ax = src[ia] ?? 0;
      const ay = src[ia + 1] ?? 0;
      const az = src[ia + 2] ?? 0;
      const aw = src[ia + 3] ?? 1;
      let bx = src[ib] ?? 0;
      let by = src[ib + 1] ?? 0;
      let bz = src[ib + 2] ?? 0;
      let bw = src[ib + 3] ?? 1;
      let cos = ax * bx + ay * by + az * bz + aw * bw;
      if (cos < 0) {
        cos = -cos;
        bx = -bx;
        by = -by;
        bz = -bz;
        bw = -bw;
      }
      let wa = 1 - u;
      let wb = u;
      if (cos <= 0.9995) {
        const theta = Math.acos(cos);
        const sin = Math.sin(theta);
        wa = Math.sin((1 - u) * theta) / sin;
        wb = Math.sin(u * theta) / sin;
      }
      const x = ax * wa + bx * wb;
      const y = ay * wa + by * wb;
      const z = az * wa + bz * wb;
      const w = aw * wa + bw * wb;
      const len = Math.sqrt(x * x + y * y + z * z + w * w) || 1;
      const r = pose.r;
      const o = ch.joint * 4;
      r[o] = x / len;
      r[o + 1] = y / len;
      r[o + 2] = z / len;
      r[o + 3] = w / len;
    } else {
      const out = ch.path === Path.Translation ? pose.t : pose.s;
      const o = ch.joint * 3;
      const va = a * 3;
      const vb = b * 3;
      for (let i = 0; i < 3; i++) {
        const x = ch.values[va + i] ?? 0;
        out[o + i] = x + ((ch.values[vb + i] ?? 0) - x) * u;
      }
    }
  }
}

/** Shortest-arc slerp of two quaternions stored in `src`, written normalised into `dst[o..o+3]`. */
export function slerpInto(src: Float32Array, ia: number, ib: number, u: number, dst: Float32Array, o: number): void {
  const ax = src[ia] ?? 0;
  const ay = src[ia + 1] ?? 0;
  const az = src[ia + 2] ?? 0;
  const aw = src[ia + 3] ?? 1;
  let bx = src[ib] ?? 0;
  let by = src[ib + 1] ?? 0;
  let bz = src[ib + 2] ?? 0;
  let bw = src[ib + 3] ?? 1;
  let cos = ax * bx + ay * by + az * bz + aw * bw;
  if (cos < 0) {
    cos = -cos;
    bx = -bx;
    by = -by;
    bz = -bz;
    bw = -bw;
  }
  let wa: number;
  let wb: number;
  if (cos > 0.9995) {
    wa = 1 - u;
    wb = u;
  } else {
    const theta = Math.acos(cos);
    const sin = Math.sin(theta);
    wa = Math.sin((1 - u) * theta) / sin;
    wb = Math.sin(u * theta) / sin;
  }
  let x = ax * wa + bx * wb;
  let y = ay * wa + by * wb;
  let z = az * wa + bz * wb;
  let w = aw * wa + bw * wb;
  // Not Math.hypot: it is variadic and allocated per call (heap profile, 2026-11-06: 25 % of the lab's allocations).
  const len = Math.sqrt(x * x + y * y + z * z + w * w) || 1;
  x /= len;
  y /= len;
  z /= len;
  w /= len;
  dst[o] = x;
  dst[o + 1] = y;
  dst[o + 2] = z;
  dst[o + 3] = w;
}
