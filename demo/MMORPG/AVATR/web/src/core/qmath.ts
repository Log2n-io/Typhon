/**
 * Small quaternion / vector helpers for the procedural stage (look-at, point-at). Pure. Quaternions `[x, y, z, w]`,
 * Hamilton product, column-vector convention (matches core/skeleton.ts: world = parent × local).
 *
 * Every function takes an optional `out`: the per-frame callers pass reusable scratch arrays so the procedural stage
 * allocates nothing in steady state (M3 allocation work); without `out` a fresh array is returned (tests, one-offs).
 * `out` may alias an input: results are computed into locals before they are written.
 */
export type Q = [number, number, number, number];
export type V = [number, number, number];

export const newQ = (): Q => [0, 0, 0, 1];
export const newV = (): V => [0, 0, 0];

export function qmul(a: Q, b: Q, out: Q = newQ()): Q {
  const x = a[3] * b[0] + a[0] * b[3] + a[1] * b[2] - a[2] * b[1];
  const y = a[3] * b[1] - a[0] * b[2] + a[1] * b[3] + a[2] * b[0];
  const z = a[3] * b[2] + a[0] * b[1] - a[1] * b[0] + a[2] * b[3];
  const w = a[3] * b[3] - a[0] * b[0] - a[1] * b[1] - a[2] * b[2];
  out[0] = x;
  out[1] = y;
  out[2] = z;
  out[3] = w;
  return out;
}

export function qconj(a: Q, out: Q = newQ()): Q {
  out[0] = -a[0];
  out[1] = -a[1];
  out[2] = -a[2];
  out[3] = a[3];
  return out;
}

export function qnorm(a: Q, out: Q = newQ()): Q {
  const l = Math.sqrt(a[0] * a[0] + a[1] * a[1] + a[2] * a[2] + a[3] * a[3]) || 1;
  out[0] = a[0] / l;
  out[1] = a[1] / l;
  out[2] = a[2] / l;
  out[3] = a[3] / l;
  return out;
}

export function qaxis(axis: V, angle: number, out: Q = newQ()): Q {
  const l = Math.sqrt(axis[0] * axis[0] + axis[1] * axis[1] + axis[2] * axis[2]) || 1;
  const s = Math.sin(angle / 2) / l;
  const x = axis[0] * s;
  const y = axis[1] * s;
  const z = axis[2] * s;
  out[0] = x;
  out[1] = y;
  out[2] = z;
  out[3] = Math.cos(angle / 2);
  return out;
}

/** Shortest rotation taking unit-ish vector `u` onto `v`. */
export function qfromTo(u: V, v: V, out: Q = newQ()): Q {
  let ul = Math.sqrt(u[0] * u[0] + u[1] * u[1] + u[2] * u[2]) || 1;
  const ax = u[0] / ul;
  const ay = u[1] / ul;
  const az = u[2] / ul;
  ul = Math.sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]) || 1;
  const bx = v[0] / ul;
  const by = v[1] / ul;
  const bz = v[2] / ul;
  const d = ax * bx + ay * by + az * bz;
  if (d > 0.999999) {
    out[0] = 0;
    out[1] = 0;
    out[2] = 0;
    out[3] = 1;
    return out;
  }
  if (d < -0.999999) {
    // 180°: any axis orthogonal to a
    let ox: number;
    let oy: number;
    let oz: number;
    if (Math.abs(ax) < 0.9) {
      ox = 0;
      oy = az;
      oz = -ay; // a × (1, 0, 0)
    } else {
      ox = -az;
      oy = 0;
      oz = ax; // a × (0, 1, 0)
    }
    const ol = Math.sqrt(ox * ox + oy * oy + oz * oz) || 1;
    out[0] = ox / ol;
    out[1] = oy / ol;
    out[2] = oz / ol;
    out[3] = 0;
    return out;
  }
  const cx = ay * bz - az * by;
  const cy = az * bx - ax * bz;
  const cz = ax * by - ay * bx;
  const w = 1 + d;
  const l = Math.sqrt(cx * cx + cy * cy + cz * cz + w * w) || 1;
  out[0] = cx / l;
  out[1] = cy / l;
  out[2] = cz / l;
  out[3] = w / l;
  return out;
}

/** v rotated by q (q · v · q*), expanded: no temporaries. */
export function qrot(q: Q, v: V, out: V = newV()): V {
  const qx = q[0];
  const qy = q[1];
  const qz = q[2];
  const qw = q[3];
  // t = 2 · (q.xyz × v)
  const tx = 2 * (qy * v[2] - qz * v[1]);
  const ty = 2 * (qz * v[0] - qx * v[2]);
  const tz = 2 * (qx * v[1] - qy * v[0]);
  // v + w·t + q.xyz × t
  const x = v[0] + qw * tx + (qy * tz - qz * ty);
  const y = v[1] + qw * ty + (qz * tx - qx * tz);
  const z = v[2] + qw * tz + (qx * ty - qy * tx);
  out[0] = x;
  out[1] = y;
  out[2] = z;
  return out;
}

/** Rotation part of a column-major 4×4 at `o` (assumes no non-uniform scale). */
export function qfromMat(m: Float32Array, o: number, out: Q = newQ()): Q {
  const m0 = m[o] ?? 0;
  const m1 = m[o + 1] ?? 0;
  const m2 = m[o + 2] ?? 0;
  const m4 = m[o + 4] ?? 0;
  const m5 = m[o + 5] ?? 0;
  const m6 = m[o + 6] ?? 0;
  const m8 = m[o + 8] ?? 0;
  const m9 = m[o + 9] ?? 0;
  const m10 = m[o + 10] ?? 0;
  const sx = Math.sqrt(m0 * m0 + m1 * m1 + m2 * m2) || 1;
  const sy = Math.sqrt(m4 * m4 + m5 * m5 + m6 * m6) || 1;
  const sz = Math.sqrt(m8 * m8 + m9 * m9 + m10 * m10) || 1;
  const r00 = m0 / sx, r10 = m1 / sx, r20 = m2 / sx;
  const r01 = m4 / sy, r11 = m5 / sy, r21 = m6 / sy;
  const r02 = m8 / sz, r12 = m9 / sz, r22 = m10 / sz;
  const tr = r00 + r11 + r22;
  let x: number;
  let y: number;
  let z: number;
  let w: number;
  if (tr > 0) {
    const s = Math.sqrt(tr + 1) * 2;
    x = (r21 - r12) / s;
    y = (r02 - r20) / s;
    z = (r10 - r01) / s;
    w = s / 4;
  } else if (r00 > r11 && r00 > r22) {
    const s = Math.sqrt(1 + r00 - r11 - r22) * 2;
    x = s / 4;
    y = (r01 + r10) / s;
    z = (r02 + r20) / s;
    w = (r21 - r12) / s;
  } else if (r11 > r22) {
    const s = Math.sqrt(1 + r11 - r00 - r22) * 2;
    x = (r01 + r10) / s;
    y = s / 4;
    z = (r12 + r21) / s;
    w = (r02 - r20) / s;
  } else {
    const s = Math.sqrt(1 + r22 - r00 - r11) * 2;
    x = (r02 + r20) / s;
    y = (r12 + r21) / s;
    z = s / 4;
    w = (r10 - r01) / s;
  }
  const l = Math.sqrt(x * x + y * y + z * z + w * w) || 1;
  out[0] = x / l;
  out[1] = y / l;
  out[2] = z / l;
  out[3] = w / l;
  return out;
}

export function vsub(a: V, b: V, out: V = newV()): V {
  out[0] = a[0] - b[0];
  out[1] = a[1] - b[1];
  out[2] = a[2] - b[2];
  return out;
}
export const vdot = (a: V, b: V): number => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
export const vlen = (a: V): number => Math.sqrt(a[0] * a[0] + a[1] * a[1] + a[2] * a[2]);
export function vnorm(a: V, out: V = newV()): V {
  const l = vlen(a) || 1;
  out[0] = a[0] / l;
  out[1] = a[1] / l;
  out[2] = a[2] / l;
  return out;
}
export function vcross(a: V, b: V, out: V = newV()): V {
  const x = a[1] * b[2] - a[2] * b[1];
  const y = a[2] * b[0] - a[0] * b[2];
  const z = a[0] * b[1] - a[1] * b[0];
  out[0] = x;
  out[1] = y;
  out[2] = z;
  return out;
}
export function vpos(m: Float32Array, j: number, out: V = newV()): V {
  out[0] = m[j * 16 + 12] ?? 0;
  out[1] = m[j * 16 + 13] ?? 0;
  out[2] = m[j * 16 + 14] ?? 0;
  return out;
}
export function vset(out: V, x: number, y: number, z: number): V {
  out[0] = x;
  out[1] = y;
  out[2] = z;
  return out;
}
