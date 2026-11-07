/**
 * THROWAWAY kinematic mover (README §7): AVATR's bench only, so the play scene can drive the animation vocabulary. MOTOR
 * owns the real character controller; nothing outside `src/bench/` may import this.
 *
 * Fixed 60 Hz step; accel / decel toward the input velocity; gravity and jump; ground clamp on a height function;
 * step-up ≤ 0.4 m; slope limit 45° (a move climbing steeper than that is refused); downhill snap ≤ the step height so
 * walking down stairs stays grounded. Speeds come from the clips' measured natural speeds (the caller passes them).
 */

export const MOVER_DT = 1 / 60;
/** Half look-ahead of the slope test, metres. */
const SLOPE_PROBE = 0.15;

export interface MoverConfig {
  readonly walkSpeed: number;
  readonly runSpeed: number;
  readonly accel: number;
  readonly decel: number;
  readonly gravity: number;
  readonly jumpSpeed: number;
  readonly stepUp: number;
  readonly maxSlopeDeg: number;
}

export const DEFAULT_MOVER: MoverConfig = { walkSpeed: 1.5, runSpeed: 4, accel: 12, decel: 16, gravity: 20, jumpSpeed: 6, stepUp: 0.4, maxSlopeDeg: 45 };

export interface MoverInput {
  /** −1…1: back / forward; left / right (+1 = right). Character-local, before normalisation. */
  forward: number;
  strafe: number;
  run: boolean;
  jump: boolean;
  /** Heading, radians about +y (0 = facing +z). */
  yaw: number;
}

export interface MoverState {
  x: number;
  y: number;
  z: number;
  /** World horizontal velocity, m/s. */
  vx: number;
  vz: number;
  vy: number;
  grounded: boolean;
  yaw: number;
}

/** One step's animation-facing events. */
export interface MoverEvents {
  jumped: boolean;
  landed: boolean;
  /** A horizontal move was refused (wall above step height, or slope beyond the limit). */
  blocked: boolean;
}

export function newMover(x: number, z: number, ground: (x: number, z: number) => number): MoverState {
  return { x, y: ground(x, z), z, vx: 0, vz: 0, vy: 0, grounded: true, yaw: 0 };
}

/**
 * Character-local velocity, m/s: forward, and lateral with + = LEFT (the mixer's convention and ASSET's: a character facing
 * +z has its left on local +x; rotation.y = yaw maps local +z to (sin yaw, cos yaw) and local +x to (cos yaw, −sin yaw)).
 */
export function localVelocity(s: MoverState, out: { forward: number; lateral: number }): void {
  const sin = Math.sin(s.yaw);
  const cos = Math.cos(s.yaw);
  out.forward = s.vx * sin + s.vz * cos;
  out.lateral = s.vx * cos - s.vz * sin;
}

/** Advances one fixed step. `ground(x, z)` = terrain height. Writes this step's events into `ev`. */
export function stepMover(s: MoverState, input: MoverInput, cfg: MoverConfig, ground: (x: number, z: number) => number, ev: MoverEvents): void {
  const dt = MOVER_DT;
  ev.jumped = ev.landed = ev.blocked = false;
  s.yaw = input.yaw;
  // input → desired world velocity
  let f = input.forward;
  let r = input.strafe;
  const len = Math.hypot(f, r);
  if (len > 1) {
    f /= len;
    r /= len;
  }
  const speed = input.run ? cfg.runSpeed : cfg.walkSpeed;
  const sin = Math.sin(s.yaw);
  const cos = Math.cos(s.yaw);
  // right = −(local +x): strafing right moves along (−cos yaw, +sin yaw)
  const tx = (f * sin - r * cos) * speed;
  const tz = (f * cos + r * sin) * speed;
  // accel toward the target, decel when the input lets go (rate limited per axis pair)
  const dvx = tx - s.vx;
  const dvz = tz - s.vz;
  const dv = Math.hypot(dvx, dvz);
  const rate = (len > 0.01 ? cfg.accel : cfg.decel) * dt;
  if (dv <= rate) {
    s.vx = tx;
    s.vz = tz;
  } else {
    s.vx += (dvx / dv) * rate;
    s.vz += (dvz / dv) * rate;
  }
  if (input.jump && s.grounded) {
    s.vy = cfg.jumpSpeed;
    s.grounded = false;
    ev.jumped = true;
  }
  // horizontal move, refused against walls and steep slopes
  const nx = s.x + s.vx * dt;
  const nz = s.z + s.vz * dt;
  const hNew = ground(nx, nz);
  const rise = hNew - s.y;
  const run = Math.hypot(nx - s.x, nz - s.z);
  const tooHigh = rise > cfg.stepUp + 1e-6; // stairs of exactly stepUp: 5 × 0.4 is 2.0000000000000004
  // A ramp rises over BOTH halves of a short look-ahead, a step only over one: steep only if each half's gradient
  // exceeds the limit (a stair riser alone is a step, handled by stepUp).
  let steepRamp = false;
  if (s.grounded && run > 1e-6 && rise > 0) {
    const dx = (nx - s.x) / run;
    const dz = (nz - s.z) / run;
    const h0 = ground(s.x, s.z);
    const h1 = ground(s.x + dx * SLOPE_PROBE, s.z + dz * SLOPE_PROBE);
    const h2 = ground(s.x + dx * 2 * SLOPE_PROBE, s.z + dz * 2 * SLOPE_PROBE);
    const lim = Math.tan((cfg.maxSlopeDeg * Math.PI) / 180) * SLOPE_PROBE;
    steepRamp = h1 - h0 > lim && h2 - h1 > lim;
  }
  if (tooHigh || steepRamp) {
    ev.blocked = true;
    s.vx = 0;
    s.vz = 0;
  } else {
    s.x = nx;
    s.z = nz;
  }
  // vertical
  const h = ground(s.x, s.z);
  if (s.grounded) {
    if (h >= s.y - cfg.stepUp - 1e-6) {
      s.y = h; // step up, follow the slope, or snap down a step
    } else {
      s.grounded = false; // walked off a ledge
      s.vy = 0;
    }
  }
  if (!s.grounded) {
    s.vy -= cfg.gravity * dt;
    s.y += s.vy * dt;
    if (s.y <= h) {
      s.y = h;
      s.vy = 0;
      s.grounded = true;
      ev.landed = true;
    }
  }
}

/**
 * Root motion (a dodge's published displacement): moves the character by a world-space horizontal delta with the same
 * refusals as a step (walls above the step height), then re-clamps it to the ground when grounded. Returns false when refused.
 */
export function displaceMover(s: MoverState, wx: number, wz: number, cfg: MoverConfig, ground: (x: number, z: number) => number): boolean {
  if (wx === 0 && wz === 0) {
    return true;
  }
  const nx = s.x + wx;
  const nz = s.z + wz;
  const h = ground(nx, nz);
  if (h - s.y > cfg.stepUp + 1e-6) {
    return false;
  }
  s.x = nx;
  s.z = nz;
  if (s.grounded && h >= s.y - cfg.stepUp - 1e-6) {
    s.y = h;
  }
  return true;
}
