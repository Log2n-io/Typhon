// Third-person camera maths (design §7), pure (no Babylon). Right-handed world (D12, D16): yaw 0 looks North (−Z), a
// positive yaw turns counter-clockwise seen from above, negative pitch looks down.

export interface Vec3 {
  x: number;
  y: number;
  z: number;
}

/** View direction for (yaw, pitch). yaw 0, pitch 0 → (0, 0, −1). */
export function forwardOf(yaw: number, pitch: number, out: Vec3): Vec3 {
  const cp = Math.cos(pitch);
  out.x = -Math.sin(yaw) * cp;
  out.y = Math.sin(pitch);
  out.z = -Math.cos(yaw) * cp;
  return out;
}

/** MOTOR facing for a yaw (MOTOR README §2): f = (−sin ψ, −cos ψ), float32 (it is sent as is). */
export function facingOf(yaw: number, out: { fx: number; fz: number }): void {
  out.fx = Math.fround(-Math.sin(yaw));
  out.fz = Math.fround(-Math.cos(yaw));
}

export interface OrbitParams {
  /** Pivot height above the feet (D15 head height). */
  pivotY: number;
  minDist: number;
  maxDist: number;
  minPitch: number;
  maxPitch: number;
  /** Kept between the boom and the ground. */
  clearance: number;
  /** Boom march step, metres. */
  marchStep: number;
  /** Shortest boom after a collision pull-in: keeps the eye out of the hero's head (review M4). */
  nearDist: number;
  /** Easing of a zoom back out after a pull-in, 1/s. */
  easeOut: number;
}

export const DEFAULT_ORBIT: OrbitParams = {
  pivotY: 1.7,
  minDist: 2,
  maxDist: 15,
  minPitch: (-80 * Math.PI) / 180,
  maxPitch: (30 * Math.PI) / 180,
  clearance: 0.3,
  marchStep: 0.5,
  nearDist: 0.6,
  easeOut: 4,
};

export class OrbitRig {
  yaw = 0;
  pitch = -0.3;
  /** Wanted boom length (wheel). */
  dist = 6;
  /** Boom length actually used after collision and easing. */
  used = 6;
  private readonly fwd: Vec3 = { x: 0, y: 0, z: -1 };

  constructor(readonly p: OrbitParams = DEFAULT_ORBIT) {}

  rotate(dYaw: number, dPitch: number): void {
    this.yaw += dYaw;
    this.pitch = Math.min(this.p.maxPitch, Math.max(this.p.minPitch, this.pitch + dPitch));
  }

  zoom(factor: number): void {
    this.dist = Math.min(this.p.maxDist, Math.max(this.p.minDist, this.dist * factor));
  }

  /**
   * Camera eye for a hero at (x, y, z): the boom from the pivot backwards along the view direction, pulled in at the first
   * march point closer than `clearance` above `groundAt` (NaN ground = unknown, no collision). Zooming back out is eased.
   */
  update(x: number, y: number, z: number, dtS: number, groundAt: (x: number, z: number) => number, eye: Vec3): Vec3 {
    const f = forwardOf(this.yaw, this.pitch, this.fwd);
    const px = x;
    const py = y + this.p.pivotY;
    const pz = z;
    let allowed = this.dist;
    for (let d = this.p.marchStep; d <= this.dist + 1e-9; d += this.p.marchStep) {
      const g = groundAt(px - f.x * d, pz - f.z * d);
      if (!Number.isNaN(g) && py - f.y * d < g + this.p.clearance) {
        allowed = Math.max(this.p.nearDist, d - this.p.marchStep);
        break;
      }
    }
    if (allowed < this.used) this.used = allowed; // pull in at once
    else this.used = Math.min(allowed, this.used + (allowed - this.used) * Math.min(1, this.p.easeOut * dtS));
    eye.x = px - f.x * this.used;
    eye.y = py - f.y * this.used;
    eye.z = pz - f.z * this.used;
    return eye;
  }
}
