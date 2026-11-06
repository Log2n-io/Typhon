/**
 * Procedural post stage (README §5): look-at (MUST) and point-at (MUST). Pure: operates on a local pose with the rig
 * topology; targets are in the CHARACTER frame (glTF: +Y up, front +Z, metres from the character origin).
 *
 * World-space corrections are applied to a joint's local rotation as `local' = (P⁻¹ · R · P) · local`, P = the joint's
 * parent world rotation, so the correction is exact whatever the animated pose underneath.
 */
import type { Pose } from './pose';
import { critSpring } from './blend';
import { worldMatrices, type Topology } from './skeleton';
import { newQ, newV, qaxis, qconj, qfromMat, qfromTo, qmul, qnorm, qrot, vcross, vdot, vlen, vnorm, vpos, vset, vsub, type Q, type V } from './qmath';

export interface AimLimits {
  readonly yawDeg: number;
  readonly pitchDeg: number;
  /** Share of the look rotation taken by the chest (the head takes the rest; KayKit has no neck joint). */
  readonly chestShare: number;
  /** Damping frequency (Hz) of the look angles: critically damped. */
  readonly hz: number;
  /** Point-at: the arm direction stays within this cone around the chest's forward (deg). */
  readonly armConeDeg: number;
  /** Look angular speed cap (deg/s): a target re-entering the range on the other side swings, never snaps. */
  readonly maxSpeedDeg: number;
}

export const DEFAULT_AIM: AimLimits = { yawDeg: 70, pitchDeg: 40, chestShare: 0.3, hz: 4, armConeDeg: 100, maxSpeedDeg: 300 };

// Scratch for applyWorldRotation (module-level: the function is called from the mixer's warp too; JS is single-threaded).
const AW_P = newQ();
const AW_L = newQ();
const AW_T = newQ();

/** Applies the world-space rotation `r` to joint `j` of `pose`, given the pose's current world matrices. */
export function applyWorldRotation(pose: Pose, world: Float32Array, topo: Topology, j: number, r: Q): void {
  const p = topo.parents[j] ?? -1;
  if (p >= 0) {
    qfromMat(world, p * 16, AW_P);
  } else {
    AW_P[0] = 0;
    AW_P[1] = 0;
    AW_P[2] = 0;
    AW_P[3] = 1;
  }
  const o = j * 4;
  AW_L[0] = pose.r[o] ?? 0;
  AW_L[1] = pose.r[o + 1] ?? 0;
  AW_L[2] = pose.r[o + 2] ?? 0;
  AW_L[3] = pose.r[o + 3] ?? 1;
  // (P⁻¹ · r · P) · local
  qconj(AW_P, AW_T);
  qmul(AW_T, r, AW_T);
  qmul(AW_T, AW_P, AW_T);
  qmul(AW_T, AW_L, AW_T);
  qnorm(AW_T, AW_T);
  pose.r[o] = AW_T[0];
  pose.r[o + 1] = AW_T[1];
  pose.r[o + 2] = AW_T[2];
  pose.r[o + 3] = AW_T[3];
}

const UP: V = [0, 1, 0];
const FWD: V = [0, 0, 1];

export class Aim {
  /** Reused spring output (no tuple per step). */
  private readonly springOut = new Float64Array(2);
  private readonly world: Float32Array;
  private readonly head: number;
  private readonly chest: number;
  private yaw = 0;
  private pitch = 0;
  private yawV = 0;
  private pitchV = 0;
  /** Look-at weight envelope (0..1), chased like the angles. */
  private weight = 0;
  private weightV = 0;
  // scratch (steady-state allocation-free procedural stage)
  private readonly q0 = newQ();
  private readonly q1 = newQ();
  private readonly q2 = newQ();
  private readonly v0 = newV();
  private readonly v1 = newV();
  private readonly v2 = newV();
  private readonly v3 = newV();
  private readonly vA = newV();
  private readonly vB = newV();
  private readonly vC = newV();
  private readonly vE = newV();
  private readonly vT = newV();
  private readonly vDir = newV();
  private readonly vPerp = newV();

  constructor(
    private readonly topo: Topology,
    private readonly limits: AimLimits = DEFAULT_AIM,
    /** Rest pose: point-at solves the arm from its REST orientation (see pointAt). Null = solve from the animated arm. */
    private readonly rest: Pose | null = null,
  ) {
    this.world = new Float32Array(topo.joints.names.length * 16);
    this.head = topo.joints.index.get('head') ?? -1;
    this.chest = topo.joints.index.get('chest') ?? -1;
  }

  /** Exact critically damped step toward `t`, then the speed cap; writes springOut. */
  private spring(x: number, v: number, t: number, w: number, dt: number, cap: number): void {
    const so = critSpring(x, v, t, w, dt, this.springOut);
    const nv = so[1] as number;
    if (Math.abs(nv) > cap) {
      const cv = Math.sign(nv) * cap;
      so[0] = x + cv * dt;
      so[1] = cv;
    }
  }

  /**
   * Look-at: turns chest + head toward `target` (null = release). Damped; yaw/pitch measured against the CHEST's
   * forward so the look follows the animated torso; limits clamp, never flip (atan2 is continuous until ±180°, and a
   * target behind the character is clamped to the yaw limit on its side).
   */
  lookAt(pose: Pose, target: V | null, dt: number): void {
    if (this.head < 0 || this.chest < 0) {
      return;
    }
    worldMatrices(this.topo, pose, this.world);
    const chestRot = qfromMat(this.world, this.chest * 16, this.q0);
    const fwd = qrot(chestRot, FWD, this.v0);
    const flatF = vnorm(vset(this.v1, fwd[0], 0, fwd[2]), this.v1);
    let yawT = 0;
    let pitchT = 0;
    if (target) {
      const d = vsub(target, vpos(this.world, this.head, this.v2), this.v2);
      const flatD = vnorm(vset(this.v3, d[0], 0, d[2]), this.v3);
      const crossY = flatF[2] * flatD[0] - flatF[0] * flatD[2]; // (flatF × flatD) · up
      yawT = Math.atan2(crossY, vdot(flatF, flatD));
      pitchT = Math.atan2(d[1], Math.sqrt(d[0] * d[0] + d[2] * d[2]));
    }
    const ylim = (this.limits.yawDeg * Math.PI) / 180;
    const plim = (this.limits.pitchDeg * Math.PI) / 180;
    // No flip behind: a target crossing the back would swap the clamped side (+limit → −limit) in one frame. While the
    // raw yaw is beyond the limit on the OTHER side of where the look already is, hold the current side (hysteresis).
    if (Math.abs(yawT) > ylim && this.yaw * yawT < 0 && Math.abs(this.yaw) > 0.5 * ylim) {
      yawT = Math.sign(this.yaw) * ylim;
    }
    yawT = Math.max(-ylim, Math.min(ylim, yawT));
    pitchT = Math.max(-plim, Math.min(plim, pitchT));
    const w = 2 * Math.PI * this.limits.hz;
    const vmax = (this.limits.maxSpeedDeg * Math.PI) / 180;
    const so = this.springOut;
    this.spring(this.yaw, this.yawV, yawT, w, dt, vmax);
    this.yaw = so[0] as number;
    this.yawV = so[1] as number;
    this.spring(this.pitch, this.pitchV, pitchT, w, dt, vmax);
    this.pitch = so[0] as number;
    this.pitchV = so[1] as number;
    this.spring(this.weight, this.weightV, target ? 1 : 0, w, dt, Infinity);
    this.weight = so[0] as number;
    this.weightV = so[1] as number;
    const k = Math.max(0, Math.min(1, this.weight));
    if (k < 1e-4) {
      return;
    }
    const right = vcross(UP, flatF, this.v2);
    const share = this.limits.chestShare;
    this.turn(pose, this.chest, share * k, right);
    this.turn(pose, this.head, (1 - share) * k, right);
  }

  private turn(pose: Pose, j: number, f: number, right: V): void {
    const r = qmul(qaxis(UP, this.yaw * f, this.q1), qaxis(right, -this.pitch * f, this.q2), this.q1);
    applyWorldRotation(pose, this.world, this.topo, j, r);
    worldMatrices(this.topo, pose, this.world); // the head's parent (chest) just moved
  }

  /**
   * Point-at: two-bone analytic IK of `upperarm.{side}` → `lowerarm.{side}` → `hand.{side}` toward `target` (character
   * frame), elbow kept in its animated plane, reach clamped, direction clamped to a cone around the chest's forward.
   * Returns the remaining hand-to-target distance (metres) after the solve.
   */
  pointAt(pose: Pose, target: V, side: 'l' | 'r', weight = 1): number {
    const ia = this.topo.joints.index.get(side === 'r' ? 'upperarm.r' : 'upperarm.l');
    const ib = this.topo.joints.index.get(side === 'r' ? 'lowerarm.r' : 'lowerarm.l');
    const ic = this.topo.joints.index.get(side === 'r' ? 'hand.r' : 'hand.l');
    if (ia === undefined || ib === undefined || ic === undefined || this.chest < 0) {
      return Number.NaN;
    }
    // Solve from the arm's REST orientation: starting from the animated arm let the walk cycle's swing leak in as a fast
    // twist after re-aiming (M2 point-walk: 30 deg/frame on upperarm). The arm is owned by point-at while it is active.
    if (this.rest) {
      copyRot(this.rest, pose, ia);
      copyRot(this.rest, pose, ib);
      copyRot(this.rest, pose, ic);
    }
    worldMatrices(this.topo, pose, this.world);
    const A = vpos(this.world, ia, this.vA);
    const B = vpos(this.world, ib, this.vB);
    const C = vpos(this.world, ic, this.vC);
    const l1 = vlen(vsub(B, A, this.v0));
    const l2 = vlen(vsub(C, B, this.v0));
    // cone limit around the chest's forward
    const chestRot = qfromMat(this.world, this.chest * 16, this.q0);
    const fwd = vnorm(qrot(chestRot, FWD, this.v1), this.v1);
    let dir = vnorm(vsub(target, A, this.vDir), this.vDir);
    const cone = (this.limits.armConeDeg * Math.PI) / 180;
    const ang = Math.acos(Math.max(-1, Math.min(1, vdot(fwd, dir))));
    if (ang > cone) {
      const axis = vnorm(vcross(fwd, dir, this.v2), this.v2);
      dir = qrot(qaxis(axis, cone, this.q1), fwd, this.vDir);
    }
    const reach = Math.min(vlen(vsub(target, A, this.v0)), (l1 + l2) * 0.999, Math.max(Math.abs(l1 - l2) * 1.001, 1e-4) + (l1 + l2) * 0.999);
    const T = vset(this.vT, A[0] + dir[0] * reach, A[1] + dir[1] * reach, A[2] + dir[2] * reach);
    // Position-based two-bone solve with a STABLE pole (elbow points down, back and outward, in the chest frame). The
    // animated arm plane was used first: on KayKit's nearly straight arms its normal flipped frame to frame, flipping the
    // elbow (M2 point-walk: 69 deg per frame).
    const pole = vnorm(qrot(chestRot, vset(this.v2, side === 'r' ? -0.4 : 0.4, -1, -0.5), this.v2), this.v2);
    const dp = vdot(dir, pole);
    let perp = vset(this.vPerp, pole[0] - dir[0] * dp, pole[1] - dir[1] * dp, pole[2] - dir[2] * dp);
    if (vlen(perp) < 1e-6) {
      perp = vcross(dir, FWD, this.vPerp);
    }
    perp = vnorm(perp, this.vPerp);
    const cosA = Math.max(-1, Math.min(1, (l1 * l1 + reach * reach - l2 * l2) / (2 * l1 * reach)));
    const sinA = Math.sqrt(1 - cosA * cosA);
    const E = vset(
      this.vE,
      A[0] + (dir[0] * cosA + perp[0] * sinA) * l1,
      A[1] + (dir[1] * cosA + perp[1] * sinA) * l1,
      A[2] + (dir[2] * cosA + perp[2] * sinA) * l1,
    );
    // 1. shoulder: swing A→B onto A→E;  2. elbow: swing B→C onto E→T (after the shoulder moved)
    qfromTo(vsub(B, A, this.v0), vsub(E, A, this.v3), this.q1);
    applyWorldRotation(pose, this.world, this.topo, ia, slerpIdentity(this.q1, weight, this.q1));
    worldMatrices(this.topo, pose, this.world);
    const B2 = vpos(this.world, ib, this.vB);
    const C2 = vpos(this.world, ic, this.vC);
    qfromTo(vsub(C2, B2, this.v0), vsub(T, B2, this.v3), this.q1);
    applyWorldRotation(pose, this.world, this.topo, ib, slerpIdentity(this.q1, weight, this.q1));
    worldMatrices(this.topo, pose, this.world);
    return vlen(vsub(vpos(this.world, ic, this.v0), target, this.v0));
  }
}

function copyRot(from: Pose, to: Pose, j: number): void {
  const o = j * 4;
  to.r[o] = from.r[o] ?? 0;
  to.r[o + 1] = from.r[o + 1] ?? 0;
  to.r[o + 2] = from.r[o + 2] ?? 0;
  to.r[o + 3] = from.r[o + 3] ?? 1;
}

const SI_AXIS = newV();

/** The rotation `q` scaled to fraction `t` of its angle (around the same axis). */
function slerpIdentity(q: Q, t: number, out: Q = newQ()): Q {
  const angle = 2 * Math.acos(Math.max(-1, Math.min(1, q[3])));
  const s = Math.sin(angle / 2);
  if (s < 1e-6) {
    out[0] = 0;
    out[1] = 0;
    out[2] = 0;
    out[3] = 1;
    return out;
  }
  return qaxis(vset(SI_AXIS, q[0] / s, q[1] / s, q[2] / s), angle * t, out);
}
