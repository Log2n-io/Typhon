/**
 * Rig topology and forward kinematics over a {@link Pose}. Pure: no Babylon.
 *
 * Matrices are column-major 4×4 (`m[col * 4 + row]`), column vectors: `world = parentWorld × local`, `local = T × R × S`.
 * Joints outside the skeleton (the glTF root node and the scene above it) are identity: KayKit characters and animsets
 * place the armature at the asset origin (verified in M1 by comparing against Babylon's own world matrices).
 */
import type { JointSet, Pose } from './pose';

export interface Topology {
  readonly joints: JointSet;
  /** Parent joint index, −1 for a root joint. */
  readonly parents: Int16Array;
  /** Evaluation order: every parent before its children. */
  readonly order: Int16Array;
}

export function topology(joints: JointSet, parentName: (joint: string) => string | null): Topology {
  const n = joints.names.length;
  const parents = new Int16Array(n);
  joints.names.forEach((name, i) => {
    const p = parentName(name);
    const pi = p === null ? undefined : joints.index.get(p);
    parents[i] = pi ?? -1;
  });
  const order: number[] = [];
  const state = new Uint8Array(n); // 0 new, 1 visiting, 2 done
  const visit = (i: number): void => {
    if (state[i] === 2) {
      return;
    }
    if (state[i] === 1) {
      throw new Error(`joint cycle at '${joints.names[i] ?? i}'`);
    }
    state[i] = 1;
    const p = parents[i] ?? -1;
    if (p >= 0) {
      visit(p);
    }
    state[i] = 2;
    order.push(i);
  };
  for (let i = 0; i < n; i++) {
    visit(i);
  }
  return { joints, parents, order: Int16Array.from(order) };
}

/** Writes `T × R × S` of joint `j` of `pose` into `out[o..o+15]`. */
export function composeLocal(pose: Pose, j: number, out: Float32Array, o: number): void {
  const t = pose.t;
  const r = pose.r;
  const s = pose.s;
  const x = r[j * 4] ?? 0;
  const y = r[j * 4 + 1] ?? 0;
  const z = r[j * 4 + 2] ?? 0;
  const w = r[j * 4 + 3] ?? 1;
  const sx = s[j * 3] ?? 1;
  const sy = s[j * 3 + 1] ?? 1;
  const sz = s[j * 3 + 2] ?? 1;
  const xx = x * x;
  const yy = y * y;
  const zz = z * z;
  const xy = x * y;
  const xz = x * z;
  const yz = y * z;
  const wx = w * x;
  const wy = w * y;
  const wz = w * z;
  out[o] = (1 - 2 * (yy + zz)) * sx;
  out[o + 1] = 2 * (xy + wz) * sx;
  out[o + 2] = 2 * (xz - wy) * sx;
  out[o + 3] = 0;
  out[o + 4] = 2 * (xy - wz) * sy;
  out[o + 5] = (1 - 2 * (xx + zz)) * sy;
  out[o + 6] = 2 * (yz + wx) * sy;
  out[o + 7] = 0;
  out[o + 8] = 2 * (xz + wy) * sz;
  out[o + 9] = 2 * (yz - wx) * sz;
  out[o + 10] = (1 - 2 * (xx + yy)) * sz;
  out[o + 11] = 0;
  out[o + 12] = t[j * 3] ?? 0;
  out[o + 13] = t[j * 3 + 1] ?? 0;
  out[o + 14] = t[j * 3 + 2] ?? 0;
  out[o + 15] = 1;
}

/** `out[o] = a[ao] × b[bo]` (column-major). `out` must not alias `a` or `b` at those offsets. */
export function mul(a: Float32Array, ao: number, b: Float32Array, bo: number, out: Float32Array, o: number): void {
  for (let c = 0; c < 4; c++) {
    const b0 = b[bo + c * 4] ?? 0;
    const b1 = b[bo + c * 4 + 1] ?? 0;
    const b2 = b[bo + c * 4 + 2] ?? 0;
    const b3 = b[bo + c * 4 + 3] ?? 0;
    for (let r = 0; r < 4; r++) {
      out[o + c * 4 + r] =
        (a[ao + r] ?? 0) * b0 + (a[ao + 4 + r] ?? 0) * b1 + (a[ao + 8 + r] ?? 0) * b2 + (a[ao + 12 + r] ?? 0) * b3;
    }
  }
}

const scratch = new Float32Array(16);

/** World matrices of every joint (`out`: 16 floats per joint). */
export function worldMatrices(topo: Topology, pose: Pose, out: Float32Array): void {
  for (const j of topo.order) {
    const p = topo.parents[j] ?? -1;
    if (p < 0) {
      composeLocal(pose, j, out, j * 16);
    } else {
      composeLocal(pose, j, scratch, 0);
      mul(out, p * 16, scratch, 0, out, j * 16);
    }
  }
}

/** Determinant of the upper-left 3×3 of matrix `j`. */
/** General 4×4 inverse of column-major `m` at `mo` into `out` at `o` (identity when singular). */
export function invert4(m: Float32Array, mo: number, out: Float32Array, o: number): void {
  const a = (i: number): number => m[mo + i] ?? 0;
  const a00 = a(0), a01 = a(1), a02 = a(2), a03 = a(3);
  const a10 = a(4), a11 = a(5), a12 = a(6), a13 = a(7);
  const a20 = a(8), a21 = a(9), a22 = a(10), a23 = a(11);
  const a30 = a(12), a31 = a(13), a32 = a(14), a33 = a(15);
  const b00 = a00 * a11 - a01 * a10, b01 = a00 * a12 - a02 * a10, b02 = a00 * a13 - a03 * a10;
  const b03 = a01 * a12 - a02 * a11, b04 = a01 * a13 - a03 * a11, b05 = a02 * a13 - a03 * a12;
  const b06 = a20 * a31 - a21 * a30, b07 = a20 * a32 - a22 * a30, b08 = a20 * a33 - a23 * a30;
  const b09 = a21 * a32 - a22 * a31, b10 = a21 * a33 - a23 * a31, b11 = a22 * a33 - a23 * a32;
  const det = b00 * b11 - b01 * b10 + b02 * b09 + b03 * b08 - b04 * b07 + b05 * b06;
  if (Math.abs(det) < 1e-12) {
    for (let i = 0; i < 16; i++) {
      out[o + i] = i % 5 === 0 ? 1 : 0;
    }
    return;
  }
  const d = 1 / det;
  out[o] = (a11 * b11 - a12 * b10 + a13 * b09) * d;
  out[o + 1] = (a02 * b10 - a01 * b11 - a03 * b09) * d;
  out[o + 2] = (a31 * b05 - a32 * b04 + a33 * b03) * d;
  out[o + 3] = (a22 * b04 - a21 * b05 - a23 * b03) * d;
  out[o + 4] = (a12 * b08 - a10 * b11 - a13 * b07) * d;
  out[o + 5] = (a00 * b11 - a02 * b08 + a03 * b07) * d;
  out[o + 6] = (a32 * b02 - a30 * b05 - a33 * b01) * d;
  out[o + 7] = (a20 * b05 - a22 * b02 + a23 * b01) * d;
  out[o + 8] = (a10 * b10 - a11 * b08 + a13 * b06) * d;
  out[o + 9] = (a01 * b08 - a00 * b10 - a03 * b06) * d;
  out[o + 10] = (a30 * b04 - a31 * b02 + a33 * b00) * d;
  out[o + 11] = (a21 * b02 - a20 * b04 - a23 * b00) * d;
  out[o + 12] = (a11 * b07 - a10 * b09 - a12 * b06) * d;
  out[o + 13] = (a00 * b09 - a01 * b07 + a02 * b06) * d;
  out[o + 14] = (a31 * b01 - a30 * b03 - a32 * b00) * d;
  out[o + 15] = (a20 * b03 - a21 * b01 + a22 * b00) * d;
}

export function det3(m: Float32Array, j: number): number {
  const o = j * 16;
  const a = m[o] ?? 0, b = m[o + 4] ?? 0, c = m[o + 8] ?? 0;
  const d = m[o + 1] ?? 0, e = m[o + 5] ?? 0, f = m[o + 9] ?? 0;
  const g = m[o + 2] ?? 0, h = m[o + 6] ?? 0, i = m[o + 10] ?? 0;
  return a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
}

/** World-space distance between the origins of joints `a` and `b`. */
export function jointDistance(m: Float32Array, a: number, b: number): number {
  return Math.hypot(
    (m[a * 16 + 12] ?? 0) - (m[b * 16 + 12] ?? 0),
    (m[a * 16 + 13] ?? 0) - (m[b * 16 + 13] ?? 0),
    (m[a * 16 + 14] ?? 0) - (m[b * 16 + 14] ?? 0),
  );
}
