// Twin of Mmorpg.Motor/Contact.cs, line for line.

import { ColliderRole, ColliderShape, type PlacedCollider } from './colliders';
import { StepFlags, type MotorParams } from './types';
import type { MotorWorld } from './world';

export const NO_SUPPORT = Number.NEGATIVE_INFINITY;
export const SKIN = 0.001;
export const MAX_SLIDES = 4;
export const DEPENETRATION_PASSES = 4;
/** See Contact.HeadTolerance (C#). */
export const HEAD_TOLERANCE = 0.1;

/** Set by depenetrate: false when the last pass still moved the body (see Contact.Depenetrate). */
export const depen = { resolved: true };

/** Shared outputs (zero allocation). */
export const pos = { x: 0, z: 0 };
export const moved = { x: 0, z: 0 };
export const vel = { x: 0, z: 0 };
const pen = { nx: 0, nz: 0, depth: 0 };
const hit = { t: 0, nx: 0, nz: 0 };

export function isOpen(doorId: number, doorsOpen: Uint32Array): boolean {
  const word = doorId >> 5;
  return word < doorsOpen.length && ((doorsOpen[word]! >>> (doorId & 31)) & 1) !== 0;
}

export function solid(c: PlacedCollider, doorsOpen: Uint32Array): boolean {
  return (c.shape === ColliderShape.Obb || c.shape === ColliderShape.Cylinder) && !(c.role === ColliderRole.Door && isOpen(c.doorId, doorsOpen));
}

/** Pushes `pos` out of every solid it overlaps in the band (up to DEPENETRATION_PASSES passes). Returns the step flags to add. */
export function depenetrate(w: MotorWorld, cand: Int32Array, n: number, doorsOpen: Uint32Array, p: MotorParams, feet: number): number {
  let flags = 0;
  const lo = feet + p.stepUp;
  const hi = feet + p.height - HEAD_TOLERANCE;
  depen.resolved = false;
  for (let pass = 0; pass < DEPENETRATION_PASSES; pass++) {
    let any = false;
    for (let k = 0; k < n; k++) {
      const c = w.collider(cand[k]!);
      if (!solid(c, doorsOpen) || !(c.y1 > lo && c.y0 < hi)) continue;
      if (penetration(c, pos.x, pos.z, p.radius)) {
        const push = pen.depth + SKIN;
        pos.x += pen.nx * push;
        pos.z += pen.nz * push;
        any = true;
        flags |= StepFlags.Depenetrated;
      }
    }
    if (!any) {
      depen.resolved = true;
      break;
    }
  }
  return flags;
}

/** Collide-and-slide from (px, pz) by (dx, dz); `moved` = displacement actually moved (accumulated), `vel` updated in place. */
export function slide(
  w: MotorWorld,
  cand: Int32Array,
  n: number,
  doorsOpen: Uint32Array,
  p: MotorParams,
  px: number,
  pz: number,
  dx: number,
  dz: number,
  feet: number,
): number {
  let flags = 0;
  const lo = feet + p.stepUp;
  const hi = feet + p.height - HEAD_TOLERANCE;
  let mx = 0;
  let mz = 0;
  for (let iter = 0; iter < MAX_SLIDES && (dx !== 0 || dz !== 0); iter++) {
    let bestT = 2;
    let bnx = 0;
    let bnz = 0;
    for (let k = 0; k < n; k++) {
      const c = w.collider(cand[k]!);
      if (!solid(c, doorsOpen) || !(c.y1 > lo && c.y0 < hi)) continue;
      if (sweep(c, px + mx, pz + mz, dx, dz, p.radius) && hit.t < bestT) {
        bestT = hit.t;
        bnx = hit.nx;
        bnz = hit.nz;
      }
    }
    if (bestT > 1) {
      mx += dx;
      mz += dz;
      dx = 0;
      dz = 0;
      break;
    }
    const len = Math.sqrt(dx * dx + dz * dz);
    let tt = bestT - SKIN / len;
    if (tt < 0) tt = 0;
    mx += dx * tt;
    mz += dz * tt;
    const rem = 1 - tt;
    dx *= rem;
    dz *= rem;
    const dot = dx * bnx + dz * bnz;
    if (dot < 0) {
      dx -= dot * bnx;
      dz -= dot * bnz;
    }
    const vd = vel.x * bnx + vel.z * bnz;
    if (vd < 0) {
      vel.x -= vd * bnx;
      vel.z -= vd * bnz;
    }
    flags |= StepFlags.HitWall;
  }
  if (dx !== 0 || dz !== 0) flags |= StepFlags.SlideCap;
  moved.x = mx;
  moved.z = mz;
  return flags;
}

export function support(w: MotorWorld, cand: Int32Array, n: number, doorsOpen: Uint32Array, px: number, pz: number, p: MotorParams, maxTop: number): number {
  let limit = maxTop;
  let strict = false;
  for (let t = 0; t < 4; t++) {
    const h = highest(w, cand, n, doorsOpen, px, pz, p.radius, limit, strict);
    if (h === NO_SUPPORT || headroom(w, cand, n, doorsOpen, px, pz, p, h)) return h;
    limit = h;
    strict = true;
  }
  return NO_SUPPORT;
}

function headroom(w: MotorWorld, cand: Int32Array, n: number, doorsOpen: Uint32Array, px: number, pz: number, p: MotorParams, h: number): boolean {
  for (let k = 0; k < n; k++) {
    const c = w.collider(cand[k]!);
    if (solid(c, doorsOpen) && c.y0 > h + p.stepUp && c.y0 < h + p.height - HEAD_TOLERANCE && penetration(c, px, pz, p.radius)) return false;
  }
  return true;
}

function highest(w: MotorWorld, cand: Int32Array, n: number, doorsOpen: Uint32Array, px: number, pz: number, rad: number, maxTop: number, strict: boolean): number {
  let best = NO_SUPPORT;
  for (let k = 0; k < n; k++) {
    const c = w.collider(cand[k]!);
    let h: number;
    if (c.shape === ColliderShape.Ramp) {
      const rx = c.tx - c.fx;
      const rz = c.tz - c.fz;
      const l2 = rx * rx + rz * rz;
      if (l2 === 0) continue;
      const qx = px - c.fx;
      const qz = pz - c.fz;
      const s = (qx * rx + qz * rz) / l2;
      if (s < 0 || s > 1) continue;
      const cr = qx * rz - qz * rx;
      if (cr * cr > c.halfWidth * c.halfWidth * l2) continue;
      h = c.fy + s * (c.ty - c.fy);
    } else if (solid(c, doorsOpen) && penetration(c, px, pz, rad)) {
      h = c.y1;
    } else {
      continue;
    }
    if ((strict ? h < maxTop : h <= maxTop) && h > best) best = h;
  }
  return best;
}

export function ceiling(
  w: MotorWorld,
  cand: Int32Array,
  n: number,
  doorsOpen: Uint32Array,
  p: MotorParams,
  px: number,
  pz: number,
  headStart: number,
  headNow: number,
): number {
  let best = Number.POSITIVE_INFINITY;
  for (let k = 0; k < n; k++) {
    const c = w.collider(cand[k]!);
    if (!solid(c, doorsOpen) || c.y0 < headStart || c.y0 >= headNow || c.y0 >= best) continue;
    if (penetration(c, px, pz, p.radius)) best = c.y0;
  }
  return best;
}

/** Overlap of the disc with the footprint; result in the module's `pen` (see penetrationOut). */
export function penetration(c: PlacedCollider, px: number, pz: number, rad: number): boolean {
  const lx = px - c.cx;
  const lz = pz - c.cz;
  if (c.shape === ColliderShape.Cylinder) {
    const rr = rad + c.radius;
    const d2c = lx * lx + lz * lz;
    if (d2c >= rr * rr) {
      pen.nx = pen.nz = pen.depth = 0;
      return false;
    }
    const dc = Math.sqrt(d2c);
    if (dc > 0) {
      pen.nx = lx / dc;
      pen.nz = lz / dc;
    } else {
      pen.nx = 1;
      pen.nz = 0;
    }
    pen.depth = rr - dc;
    return true;
  }
  const u = lx * c.ax + lz * c.az;
  const v = -lx * c.az + lz * c.ax;
  const qu = u < -c.hx ? -c.hx : u > c.hx ? c.hx : u;
  const qv = v < -c.hz ? -c.hz : v > c.hz ? c.hz : v;
  const du = u - qu;
  const dv = v - qv;
  const d2 = du * du + dv * dv;
  if (d2 >= rad * rad) {
    pen.nx = pen.nz = pen.depth = 0;
    return false;
  }
  let nu: number;
  let nv: number;
  if (d2 > 0) {
    const d = Math.sqrt(d2);
    nu = du / d;
    nv = dv / d;
    pen.depth = rad - d;
  } else {
    const pu = c.hx - Math.abs(u);
    const pv = c.hz - Math.abs(v);
    if (pu <= pv) {
      nu = u >= 0 ? 1 : -1;
      nv = 0;
      pen.depth = pu + rad;
    } else {
      nu = 0;
      nv = v >= 0 ? 1 : -1;
      pen.depth = pv + rad;
    }
  }
  pen.nx = nu * c.ax - nv * c.az;
  pen.nz = nu * c.az + nv * c.ax;
  return true;
}

/** Last penetration result (tests, lab). */
export function penetrationOut(): { nx: number; nz: number; depth: number } {
  return pen;
}

function sweep(c: PlacedCollider, px: number, pz: number, dx: number, dz: number, rad: number): boolean {
  hit.t = hit.nx = hit.nz = 0;
  const lx = px - c.cx;
  const lz = pz - c.cz;
  if (c.shape === ColliderShape.Cylinder) {
    const rr = rad + c.radius;
    const a = dx * dx + dz * dz;
    const b = lx * dx + lz * dz;
    if (b >= 0 || a === 0) return false;
    const cc = lx * lx + lz * lz - rr * rr;
    let t = 0;
    if (cc > 0) {
      const disc = b * b - a * cc;
      if (disc < 0) return false;
      t = (-b - Math.sqrt(disc)) / a;
      if (t > 1) return false;
    }
    const hx = lx + dx * t;
    const hz = lz + dz * t;
    const hl = Math.sqrt(hx * hx + hz * hz);
    if (hl === 0) return false;
    hit.t = t;
    hit.nx = hx / hl;
    hit.nz = hz / hl;
    return true;
  }

  const u = lx * c.ax + lz * c.az;
  const v = -lx * c.az + lz * c.ax;
  const du = dx * c.ax + dz * c.az;
  const dv = -dx * c.az + dz * c.ax;
  const ex = c.hx + rad;
  const ez = c.hz + rad;
  let t0 = Number.NEGATIVE_INFINITY;
  let t1 = Number.POSITIVE_INFINITY;
  let axis = 0;
  let sgn = 0;
  if (du !== 0) {
    let a1 = (-ex - u) / du;
    let a2 = (ex - u) / du;
    if (a1 > a2) {
      const tmp = a1;
      a1 = a2;
      a2 = tmp;
    }
    if (a1 > t0) {
      t0 = a1;
      axis = 1;
      sgn = du > 0 ? -1 : 1;
    }
    if (a2 < t1) t1 = a2;
  } else if (u <= -ex || u >= ex) {
    return false;
  }
  if (dv !== 0) {
    let a1 = (-ez - v) / dv;
    let a2 = (ez - v) / dv;
    if (a1 > a2) {
      const tmp = a1;
      a1 = a2;
      a2 = tmp;
    }
    if (a1 > t0) {
      t0 = a1;
      axis = 2;
      sgn = dv > 0 ? -1 : 1;
    }
    if (a2 < t1) t1 = a2;
  } else if (v <= -ez || v >= ez) {
    return false;
  }
  if (axis === 0 || t0 > t1 || t1 <= 0 || t0 > 1) return false;
  const tc = t0 < 0 ? 0 : t0;
  const eu = u + du * tc;
  const ev = v + dv * tc;
  let nu: number;
  let nv: number;
  let t = 0;
  if ((eu >= -c.hx && eu <= c.hx) || (ev >= -c.hz && ev <= c.hz)) {
    if (t0 < 0) {
      const pu = ex - Math.abs(eu);
      const pv = ez - Math.abs(ev);
      axis = pu <= pv ? 1 : 2;
      sgn = axis === 1 ? (eu >= 0 ? 1 : -1) : ev >= 0 ? 1 : -1;
    }
    nu = axis === 1 ? sgn : 0;
    nv = axis === 2 ? sgn : 0;
    if (du * nu + dv * nv >= 0) return false;
    t = tc;
  } else {
    const ccu = eu > 0 ? c.hx : -c.hx;
    const ccv = ev > 0 ? c.hz : -c.hz;
    const mu = u - ccu;
    const mv = v - ccv;
    const a = du * du + dv * dv;
    const b = mu * du + mv * dv;
    if (b >= 0) return false;
    const cc = mu * mu + mv * mv - rad * rad;
    if (cc > 0) {
      const disc = b * b - a * cc;
      if (disc < 0) return false;
      t = (-b - Math.sqrt(disc)) / a;
      if (t > 1) return false;
    }
    const hu = mu + du * t;
    const hv = mv + dv * t;
    const hl = Math.sqrt(hu * hu + hv * hv);
    if (hl === 0) return false;
    nu = hu / hl;
    nv = hv / hl;
  }
  hit.t = t;
  hit.nx = nu * c.ax - nv * c.az;
  hit.nz = nu * c.az + nv * c.ax;
  return true;
}
