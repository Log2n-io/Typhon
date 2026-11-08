// Twin of Mmorpg.Motor/Motor.cs, line for line (README §3.4–3.5): doubles throughout, one Math.fround per state field at the
// end. Any change here is made in the C# in the same commit; the golden vectors fail otherwise.

import { MoveButtons, MoveMode, MoverFlags, StepFlags, type MotorParams, type MoveInput, type MoverState, type StepResult } from './types';
import { DIAGONAL_EPS, Facet, type MotorWorld, type Vec3Out } from './world';
import { ceiling, depen, depenetrate, HEAD_TOLERANCE, moved, NO_SUPPORT, pos, SKIN, slide, support, vel } from './contact';

export const MAX_SEGMENTS = 16;

// Module scratch (zero allocation per step; step is not re-entrant, which JS cannot violate).
const f0 = new Facet();
const fs = new Facet();
const fe = new Facet();
const nrm: Vec3Out = { x: 0, y: 0, z: 0 };
const tgt = { x: 0, z: 0 };
const tr = { gu: 0, gv: 0, y: 0, vx: 0, vz: 0, vy: 0, grounded: false, flags: 0, segments: 0 };

export const MAX_CANDIDATES = 1024;
export const SUPPORT_EPS = 0.001;
const cand = new Int32Array(MAX_CANDIDATES);
const NO_DOORS = new Uint32Array(0);

/** One step (README §3.4). `doorsOpen`: bitset of open door ids (bit d of word d / 32); omitted = every door closed. */
export function step(world: MotorWorld, p: MotorParams, s: MoverState, input: MoveInput, r: StepResult, doorsOpen: Uint32Array = NO_DOORS): void {
  let flags = 0;
  const dt = p.dt;
  const sp = world.spacingM;
  let px = s.x;
  let pz = s.z;
  const y0 = s.y;
  let vx = s.vx;
  let vy = s.vy;
  let vz = s.vz;
  let fx = s.fx;
  let fz = s.fz;
  let grounded = s.mode === MoveMode.Ground;
  let swimming = s.mode === MoveMode.Swim;
  const mounted = (s.flags & MoverFlags.Mounted) !== 0;
  const slopeCos = mounted ? p.mountSlopeCos : p.slopeCos;

  // 1. Facing.
  const ix = input.fx;
  const iz = input.fz;
  const l2 = ix * ix + iz * iz;
  if (l2 > 0 && l2 < Number.POSITIVE_INFINITY) {
    const l = Math.sqrt(l2);
    fx = ix / l;
    fz = iz / l;
  }
  const a = input.forward > 0 ? 1 : input.forward < 0 ? -1 : 0;
  const b = input.strafe > 0 ? 1 : input.strafe < 0 ? -1 : 0;

  // 2. Colliders near the body, then out of any it overlaps.
  const reach = (Math.sqrt(vx * vx + vz * vz) + p.runForward + (p.groundAccel + p.gravity) * dt) * dt + p.radius + 0.5;
  const n = world.gather(px - reach, pz - reach, px + reach, pz + reach, cand);
  if (n > 0) {
    pos.x = px;
    pos.z = pz;
    flags |= depenetrate(world, cand, n, doorsOpen, p, y0);
    px = pos.x;
    pz = pos.z;
  }

  // 3. What the feet stand on.
  const onCollider = grounded && n > 0 && support(world, cand, n, doorsOpen, px, pz, p, y0 + p.stepUp) >= y0 - SUPPORT_EPS;
  let gu = (px - world.originX) / sp;
  let gv = (pz - world.originZ) / sp;
  let steep = false;
  if (grounded && !onCollider) {
    const i = Math.floor(gu);
    const j = Math.floor(gv);
    if (!world.tryFacet(i, j, gu - i, gv - j, vx, vz, f0)) {
      flags |= StepFlags.Blocked;
    } else if (f0.hole) {
      grounded = false;
      flags |= StepFlags.LeftGround;
    } else {
      world.normal(f0, nrm);
      steep = nrm.y < slopeCos;
    }
  }
  const groundedStart = grounded;
  water(world, gu, gv);
  const w0 = wat.water;
  const wading = grounded && w0 - y0 > p.wadeDepth;

  // 4. Horizontal velocity.
  let sForward = swimming ? p.swimSpeed : mounted ? p.mountForward : p.runForward;
  let sBack = swimming ? p.swimSpeed : mounted ? p.mountBack : p.runBack;
  let sStrafe = swimming ? p.swimSpeed : mounted ? p.mountStrafe : p.runStrafe;
  if (wading) {
    sForward *= p.wadeFactor;
    sBack *= p.wadeFactor;
    sStrafe *= p.wadeFactor;
    flags |= StepFlags.Wading;
  }
  target(p, a, b, (input.buttons & MoveButtons.Walk) !== 0, sForward, sBack, sStrafe, fx, fz);
  const tx = tgt.x;
  const tz = tgt.z;
  if (swimming || (grounded && !steep)) {
    const maxDelta = (tx === 0 && tz === 0 ? p.groundDecel : p.groundAccel) * dt;
    const dx = tx - vx;
    const dz = tz - vz;
    const d2 = dx * dx + dz * dz;
    if (d2 <= maxDelta * maxDelta) {
      vx = tx;
      vz = tz;
    } else {
      const k = maxDelta / Math.sqrt(d2);
      vx += dx * k;
      vz += dz * k;
    }
  } else if (grounded) {
    world.normal(f0, nrm);
    vx += p.gravity * nrm.y * nrm.x * dt;
    vz += p.gravity * nrm.y * nrm.z * dt;
    flags |= StepFlags.SteepSlide;
  } else if (a !== 0 || b !== 0) {
    const maxDelta = p.airAccel * dt;
    const dx = tx - vx;
    const dz = tz - vz;
    const d2 = dx * dx + dz * dz;
    if (d2 <= maxDelta * maxDelta) {
      vx = tx;
      vz = tz;
    } else {
      const k = maxDelta / Math.sqrt(d2);
      vx += dx * k;
      vz += dz * k;
    }
  }

  // 5. Vertical.
  let jumped = false;
  if (grounded && !steep && (input.buttons & MoveButtons.Jump) !== 0) {
    vy = Math.sqrt(2 * p.gravity * p.jumpHeight);
    grounded = false;
    jumped = true;
    flags |= StepFlags.Jumped;
  }
  let dy = 0;
  if (swimming && !(w0 > NO_SUPPORT)) swimming = false;
  if (swimming) {
    const rise = p.swimRise * dt;
    dy = w0 - p.swimDepth - y0;
    if (dy > rise) dy = rise;
    else if (dy < -rise) dy = -rise;
    vy = 0;
  } else if (!grounded) {
    vy -= p.gravity * dt;
    if (vy < -p.terminalSpeed) vy = -p.terminalSpeed;
    dy = vy * dt;
  } else {
    vy = 0;
  }

  // 6. Collide-and-slide, then the terrain.
  let mx = vx * dt;
  let mz = vz * dt;
  const sx = px;
  const sz = pz;
  if (n > 0) {
    vel.x = vx;
    vel.z = vz;
    flags |= slide(world, cand, n, doorsOpen, p, px, pz, vx * dt, vz * dt, y0);
    vx = vel.x;
    vz = vel.z;
    mx = moved.x;
    mz = moved.z;
  }
  tr.gu = gu;
  tr.gv = gv;
  tr.y = y0;
  tr.vx = vx;
  tr.vz = vz;
  tr.vy = vy;
  tr.grounded = grounded && !onCollider;
  tr.flags = flags;
  traverse(world, p, slopeCos, mx / sp, mz / sp, dy);
  gu = tr.gu;
  gv = tr.gv;
  let y = tr.y;
  vx = tr.vx;
  vz = tr.vz;
  vy = tr.vy;
  const onTerrain = tr.grounded;
  flags = tr.flags;
  px = gu * sp + world.originX;
  pz = gv * sp + world.originZ;
  grounded = onTerrain || (grounded && onCollider && !jumped);

  // 7. Collider surfaces, ceilings, end overlap.
  if (n > 0) {
    const wasGrounded = groundedStart && !jumped && !onTerrain;
    const sup = support(world, cand, n, doorsOpen, px, pz, p, (y0 > y ? y0 : y) + p.stepUp);
    grounded = onTerrain;
    if (sup > NO_SUPPORT) {
      if (onTerrain) {
        if (sup > y) y = sup;
      } else if (wasGrounded && sup >= y - p.snapDown) {
        y = sup;
        vy = 0;
        grounded = true;
      } else if (!wasGrounded && y <= sup && y0 >= sup - p.stepUp) {
        y = sup;
        vy = 0;
        grounded = true;
        flags |= StepFlags.Landed;
      }
    }
    if (!grounded && wasGrounded) {
      // Walked off a collider top onto terrain within snapDown: snap to it (see Motor.cs).
      const eu = (px - world.originX) / sp;
      const ev = (pz - world.originZ) / sp;
      const ei = Math.floor(eu);
      const ej = Math.floor(ev);
      if (world.tryFacet(ei, ej, eu - ei, ev - ej, 0, 0, fs) && !fs.hole) {
        const hs = fs.heightAt(eu - ei, ev - ej);
        if (hs <= y && hs >= y - p.snapDown) {
          y = hs;
          vy = 0;
          grounded = true;
        }
      }
    }
    if (!grounded && vy > 0) {
      const head = p.height - HEAD_TOLERANCE;
      const ceil = ceiling(world, cand, n, doorsOpen, p, px, pz, y0 + head, y + head);
      if (ceil < Number.POSITIVE_INFINITY) {
        y = ceil - head - SKIN;
        vy = 0;
        flags |= StepFlags.Ceiling;
      }
    }
    pos.x = px;
    pos.z = pz;
    const qx = px;
    const qz = pz;
    flags |= depenetrate(world, cand, n, doorsOpen, p, y);
    px = pos.x;
    pz = pos.z;
    const wedged = !depen.resolved;
    if (wedged) {
      px = sx;
      pz = sz;
      y = y0;
      vx = 0;
      vz = 0;
      vy = 0;
      grounded = s.mode === MoveMode.Ground;
      flags |= StepFlags.Wedged;
    }
    if (px !== qx || pz !== qz) {
      const eu = (px - world.originX) / sp;
      const ev = (pz - world.originZ) / sp;
      const ei = Math.floor(eu);
      const ej = Math.floor(ev);
      if (world.tryFacet(ei, ej, eu - ei, ev - ej, 0, 0, fe) && !fe.hole) {
        const he = fe.heightAt(eu - ei, ev - ej);
        if (y < he && (wedged || y >= he - p.stepUp)) {
          y = he;
          vy = 0;
          grounded = true;
        }
      }
    }
  }

  // 8. Water at the end point.
  water(world, (px - world.originX) / sp, (pz - world.originZ) / sp);
  const w1 = wat.water;
  const h1 = wat.ground;
  let swimNow = false;
  if (w1 > NO_SUPPORT && w1 - h1 > p.swimDepth) swimNow = swimming || y <= w1 - p.swimDepth;
  if (swimNow) {
    grounded = false;
    vy = 0;
    flags |= StepFlags.Swimming;
  }

  // 9. Fell, flags, one rounding.
  let mflags = s.flags;
  if (y < p.killY) {
    mflags |= MoverFlags.Fell;
    flags |= StepFlags.Fell;
  }
  if (grounded) flags |= StepFlags.Grounded;
  s.x = Math.fround(px);
  s.y = Math.fround(y);
  s.z = Math.fround(pz);
  s.vx = Math.fround(vx);
  s.vy = Math.fround(vy);
  s.vz = Math.fround(vz);
  s.fx = Math.fround(fx);
  s.fz = Math.fround(fz);
  s.mode = swimNow ? MoveMode.Swim : grounded ? MoveMode.Ground : MoveMode.Air;
  s.flags = mflags;
  r.flags = flags;
  r.segments = tr.segments;
}

const wat = { water: 0, ground: 0 };
const fw = new Facet();

/** Water surface and ground under (gu, gv) into `wat`; both NO_SUPPORT where the cell is not wet. */
function water(w: MotorWorld, gu: number, gv: number): void {
  const i = Math.floor(gu);
  const j = Math.floor(gv);
  if (!w.tryFacet(i, j, gu - i, gv - j, 0, 0, fw) || !fw.wet) {
    wat.water = NO_SUPPORT;
    wat.ground = NO_SUPPORT;
    return;
  }
  wat.water = fw.waterAt(gu - i, gv - j);
  wat.ground = fw.hole ? NO_SUPPORT : fw.heightAt(gu - i, gv - j);
}

function target(p: MotorParams, a: number, b: number, walk: boolean, forward: number, back: number, strafe: number, fx: number, fz: number): void {
  if (a === 0 && b === 0) {
    tgt.x = 0;
    tgt.z = 0;
    return;
  }
  let sf = a > 0 ? forward : back;
  let ss = strafe;
  if (walk) {
    sf *= p.walkFactor;
    ss *= p.walkFactor;
  }
  let fa = a;
  let fb = b;
  if (a !== 0 && b !== 0) {
    const inv = 1 / Math.sqrt(2.0);
    fa = a * inv;
    fb = b * inv;
  }
  const qa = fa / sf;
  const qb = fb / ss;
  const speed = 1 / Math.sqrt(qa * qa + qb * qb);
  const lf = fa * speed;
  const ls = fb * speed;
  tgt.x = lf * fx - ls * fz;
  tgt.z = lf * fz + ls * fx;
}

function traverse(w: MotorWorld, p: MotorParams, slopeCos: number, du: number, dv: number, dy: number): void {
  let gu = tr.gu;
  let gv = tr.gv;
  let y = tr.y;
  let vx = tr.vx;
  let vz = tr.vz;
  let vy = tr.vy;
  let grounded = tr.grounded;
  let flags = tr.flags;
  const f = fs;
  let seg = 0;
  while (seg < MAX_SEGMENTS && (du !== 0 || dv !== 0)) {
    seg++;
    let i = Math.floor(gu);
    let j = Math.floor(gv);
    if (gu === i && du < 0) i--;
    if (gv === j && dv < 0) j--;
    const u = gu - i;
    const v = gv - j;
    if (!w.tryFacet(i, j, u, v, du, dv, f)) {
      flags |= StepFlags.Blocked;
      vx = 0;
      vz = 0;
      du = 0;
      dv = 0;
      break;
    }
    if (!grounded && !f.hole && y < f.heightAt(u, v) - p.stepUp) {
      flags |= StepFlags.Blocked;
      vx = 0;
      vz = 0;
      du = 0;
      dv = 0;
      break;
    }
    if (grounded && !f.hole) {
      w.normal(f, nrm);
      if (nrm.y < slopeCos) {
        const g2 = f.gu * f.gu + f.gv * f.gv;
        const up = du * f.gu + dv * f.gv;
        if (up > 0) {
          const k = up / g2;
          du -= k * f.gu;
          dv -= k * f.gv;
          flags |= StepFlags.SteepSlide;
        }
        const upv = vx * f.gu + vz * f.gv;
        if (upv > 0) {
          const kv = upv / g2;
          vx -= kv * f.gu;
          vz -= kv * f.gv;
        }
        if (du === 0 && dv === 0) break;
      }
    }

    const cu = du > 0 ? (1 - u) / du : du < 0 ? -u / du : 2;
    const cv = dv > 0 ? (1 - v) / dv : dv < 0 ? -v / dv : 2;
    const s0 = f.flip ? 1 - (u + v) : v - u;
    const ds = f.flip ? -(du + dv) : dv - du;
    const cd = (ds < 0 && s0 > DIAGONAL_EPS) || (ds > 0 && s0 < -DIAGONAL_EPS) ? -s0 / ds : 2;
    let t = 1;
    if (cu < t) t = cu;
    if (cv < t) t = cv;
    if (cd < t) t = cd;

    const rem = 1 - t;
    gu = cu === t ? (du > 0 ? i + 1 : i) : gu + du * t;
    gv = cv === t ? (dv > 0 ? j + 1 : j) : gv + dv * t;
    du *= rem;
    dv *= rem;
    if (f.hole) {
      if (grounded) {
        grounded = false;
        flags |= StepFlags.LeftGround;
      }
      y += dy * t;
      dy *= rem;
    } else if (grounded) {
      y = f.heightAt(gu - i, gv - j);
    } else {
      y += dy * t;
      dy *= rem;
      const h = f.heightAt(gu - i, gv - j);
      if (y < h) {
        y = h;
        grounded = true;
        vy = 0;
        dy = 0;
        flags |= StepFlags.Landed;
      }
    }
  }
  if ((du !== 0 || dv !== 0) && (flags & StepFlags.Blocked) === 0) flags |= StepFlags.IterationCap;
  tr.segments = seg;

  y += dy;
  const fi = Math.floor(gu);
  const fj = Math.floor(gv);
  if (w.tryFacet(fi, fj, gu - fi, gv - fj, 0, 0, f)) {
    if (f.hole) {
      if (grounded) {
        grounded = false;
        flags |= StepFlags.LeftGround;
      }
    } else {
      const h = f.heightAt(gu - fi, gv - fj);
      if (grounded) {
        y = h;
      } else if (y < h && y >= h - p.stepUp) {
        y = h;
        grounded = true;
        vy = 0;
        flags |= StepFlags.Landed;
      }
    }
  }
  tr.gu = gu;
  tr.gv = gv;
  tr.y = y;
  tr.vx = vx;
  tr.vz = vz;
  tr.vy = vy;
  tr.grounded = grounded;
  tr.flags = flags;
}
