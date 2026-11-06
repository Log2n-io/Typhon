/**
 * Pose blending primitives for the mixer (README §4.3–4.4). Pure: no Babylon. Quaternions `[x, y, z, w]`, local space.
 *
 * - override blend: per joint `out = nlerp(a, b, w × mask[j])` (rotation, hemisphere-aligned), lerp for t / s;
 * - additive: a delta `d = ref⁻¹ · clip` per joint (rotation) and `clip − ref` (translation), applied as
 *   `r = r · d^w`, `t += w × dt`; deltas from several sources are summed into an accumulator and the summed rotation
 *   angle is capped per joint before it is applied, so spammed reactions cannot accumulate past a plausible pose.
 */
import type { Pose } from './pose';

/** Per-joint weights in [0, 1], indexed like the pose. `null` = all 1. */
export type Mask = Float32Array | null;

export function blendInto(out: Pose, a: Pose, b: Pose, w: number, mask: Mask): void {
  const n = out.count;
  for (let j = 0; j < n; j++) {
    const k = w * (mask ? (mask[j] ?? 0) : 1);
    const j3 = j * 3;
    const j4 = j * 4;
    if (k <= 0) {
      if (out !== a) {
        out.t[j3] = a.t[j3] ?? 0;
        out.t[j3 + 1] = a.t[j3 + 1] ?? 0;
        out.t[j3 + 2] = a.t[j3 + 2] ?? 0;
        out.r[j4] = a.r[j4] ?? 0;
        out.r[j4 + 1] = a.r[j4 + 1] ?? 0;
        out.r[j4 + 2] = a.r[j4 + 2] ?? 0;
        out.r[j4 + 3] = a.r[j4 + 3] ?? 1;
        out.s[j3] = a.s[j3] ?? 1;
        out.s[j3 + 1] = a.s[j3 + 1] ?? 1;
        out.s[j3 + 2] = a.s[j3 + 2] ?? 1;
      }
      continue;
    }
    for (let i = 0; i < 3; i++) {
      const at = a.t[j3 + i] ?? 0;
      out.t[j3 + i] = at + ((b.t[j3 + i] ?? 0) - at) * k;
      const as = a.s[j3 + i] ?? 1;
      out.s[j3 + i] = as + ((b.s[j3 + i] ?? 1) - as) * k;
    }
    const ax = a.r[j4] ?? 0;
    const ay = a.r[j4 + 1] ?? 0;
    const az = a.r[j4 + 2] ?? 0;
    const aw = a.r[j4 + 3] ?? 1;
    let bx = b.r[j4] ?? 0;
    let by = b.r[j4 + 1] ?? 0;
    let bz = b.r[j4 + 2] ?? 0;
    let bw = b.r[j4 + 3] ?? 1;
    if (ax * bx + ay * by + az * bz + aw * bw < 0) {
      bx = -bx;
      by = -by;
      bz = -bz;
      bw = -bw;
    }
    const x = ax + (bx - ax) * k;
    const y = ay + (by - ay) * k;
    const z = az + (bz - az) * k;
    const qw = aw + (bw - aw) * k;
    const len = Math.sqrt(x * x + y * y + z * z + qw * qw) || 1;
    out.r[j4] = x / len;
    out.r[j4 + 1] = y / len;
    out.r[j4 + 2] = z / len;
    out.r[j4 + 3] = qw / len;
  }
}

/** Additive accumulator: summed rotation vectors (axis × angle) and translations per joint. */
export class AdditiveAccumulator {
  readonly rot: Float32Array;
  readonly trans: Float32Array;

  constructor(readonly count: number) {
    this.rot = new Float32Array(count * 3);
    this.trans = new Float32Array(count * 3);
  }

  clear(): void {
    this.rot.fill(0);
    this.trans.fill(0);
  }

  /** Adds `w × (ref⁻¹ · clip)` per joint, masked. */
  addDelta(clip: Pose, ref: Pose, w: number, mask: Mask): void {
    for (let j = 0; j < this.count; j++) {
      const k = w * (mask ? (mask[j] ?? 0) : 1);
      if (k === 0) {
        continue;
      }
      const j4 = j * 4;
      // d = conj(ref) · clip
      const rx = -(ref.r[j4] ?? 0);
      const ry = -(ref.r[j4 + 1] ?? 0);
      const rz = -(ref.r[j4 + 2] ?? 0);
      const rw = ref.r[j4 + 3] ?? 1;
      const cx = clip.r[j4] ?? 0;
      const cy = clip.r[j4 + 1] ?? 0;
      const cz = clip.r[j4 + 2] ?? 0;
      const cw = clip.r[j4 + 3] ?? 1;
      let dx = rw * cx + rx * cw + ry * cz - rz * cy;
      let dy = rw * cy - rx * cz + ry * cw + rz * cx;
      let dz = rw * cz + rx * cy - ry * cx + rz * cw;
      let dw = rw * cw - rx * cx - ry * cy - rz * cz;
      if (dw < 0) {
        dx = -dx;
        dy = -dy;
        dz = -dz;
        dw = -dw;
      }
      const sin = Math.sqrt(dx * dx + dy * dy + dz * dz);
      const angle = 2 * Math.atan2(sin, dw);
      const s = sin > 1e-9 ? (angle / sin) * k : 0;
      this.rot[j * 3] = (this.rot[j * 3] ?? 0) + dx * s;
      this.rot[j * 3 + 1] = (this.rot[j * 3 + 1] ?? 0) + dy * s;
      this.rot[j * 3 + 2] = (this.rot[j * 3 + 2] ?? 0) + dz * s;
      for (let i = 0; i < 3; i++) {
        this.trans[j * 3 + i] = (this.trans[j * 3 + i] ?? 0) + ((clip.t[j * 3 + i] ?? 0) - (ref.t[j * 3 + i] ?? 0)) * k;
      }
    }
  }

  /** Adds a rotation vector (axis × angle, radians, local) to joint `j` (procedural sources: hit impulse). */
  addRotation(j: number, x: number, y: number, z: number): void {
    this.rot[j * 3] = (this.rot[j * 3] ?? 0) + x;
    this.rot[j * 3 + 1] = (this.rot[j * 3 + 1] ?? 0) + y;
    this.rot[j * 3 + 2] = (this.rot[j * 3 + 2] ?? 0) + z;
  }

  /** Applies the summed deltas to `pose`, each joint's rotation angle capped at `capRad`. Returns the largest capped angle. */
  applyTo(pose: Pose, capRad: number): number {
    let worst = 0;
    for (let j = 0; j < this.count; j++) {
      let vx = this.rot[j * 3] ?? 0;
      let vy = this.rot[j * 3 + 1] ?? 0;
      let vz = this.rot[j * 3 + 2] ?? 0;
      let angle = Math.sqrt(vx * vx + vy * vy + vz * vz);
      if (angle > capRad) {
        const f = capRad / angle;
        vx *= f;
        vy *= f;
        vz *= f;
        angle = capRad;
      }
      worst = Math.max(worst, angle);
      if (angle > 1e-9) {
        const h = angle / 2;
        const sh = Math.sin(h) / angle;
        const dx = vx * sh;
        const dy = vy * sh;
        const dz = vz * sh;
        const dw = Math.cos(h);
        const j4 = j * 4;
        const px = pose.r[j4] ?? 0;
        const py = pose.r[j4 + 1] ?? 0;
        const pz = pose.r[j4 + 2] ?? 0;
        const pw = pose.r[j4 + 3] ?? 1;
        // r = r · d
        pose.r[j4] = pw * dx + px * dw + py * dz - pz * dy;
        pose.r[j4 + 1] = pw * dy - px * dz + py * dw + pz * dx;
        pose.r[j4 + 2] = pw * dz + px * dy - py * dx + pz * dw;
        pose.r[j4 + 3] = pw * dw - px * dx - py * dy - pz * dz;
      }
      for (let i = 0; i < 3; i++) {
        pose.t[j * 3 + i] = (pose.t[j * 3 + i] ?? 0) + (this.trans[j * 3 + i] ?? 0);
      }
    }
    return worst;
  }
}

/** Smoothstep envelope value for a fade: 0 → 1 over `duration` seconds from `start` (C1 at both ends). */
export function fade(now: number, start: number, duration: number): number {
  if (duration <= 0) {
    return now >= start ? 1 : 0;
  }
  const x = Math.min(1, Math.max(0, (now - start) / duration));
  return x * x * (3 - 2 * x);
}

/** Builds a per-joint mask from joint names → weight (absent joints 0). */
export function maskFrom(names: readonly string[], weights: Readonly<Record<string, number>>): Float32Array {
  return Float32Array.from(names.map((n) => weights[n] ?? 0));
}

/**
 * Exact step of a critically damped spring toward `target` (ω rad/s): stable and accurate for ANY dt. Semi-implicit Euler
 * diverged once 2ωdt > 1, i.e. on the far tier's decimated updates (M2: hits at k = 4 hit the 35° additive cap).
 * x(t) = target + (e0 + (v0 + ω e0) t) e^(−ωt), e0 = x0 − target.
 */
/** Out pair for {@link critSpring} (position, velocity): reuse one per caller, no tuple per step. */
export type SpringOut = Float64Array;

export function critSpring(x: number, v: number, target: number, omega: number, dt: number, out: SpringOut = new Float64Array(2)): SpringOut {
  const e0 = x - target;
  const c = v + omega * e0;
  const decay = Math.exp(-omega * dt);
  out[0] = target + (e0 + c * dt) * decay;
  out[1] = (v - omega * c * dt) * decay;
  return out;
}
