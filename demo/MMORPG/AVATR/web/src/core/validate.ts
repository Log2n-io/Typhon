/**
 * Pose sanity checks for the M1 clip validation (README §10). Pure: no Babylon.
 *
 * Given a character's topology, its rest world matrices and a posed set of world matrices:
 * - every matrix finite;
 * - no degenerate joint: |det(3×3)| ≥ `minDet`;
 * - bone lengths (joint ↔ parent distance) equal to rest within `boneTolerance` (relative), bones shorter than 1 mm
 *   skipped (handslots sit on their hand joint).
 * Joints in `skipBoneLength` are exempt from the bone-length test: their translation (or an ancestor's scale) is
 * animated by the clip, so their length legitimately changes (hips bob, hip swing, spawn scaling). The driver derives the
 * set from the clip actually played. Elsewhere bone lengths are exact by construction of the translation-delta retarget,
 * so a clip played verbatim fails the test wherever its rest differs from the character's (the head pop).
 */
import { det3, jointDistance, type Topology } from './skeleton';

export interface PoseIssue {
  readonly kind: 'nan' | 'degenerate' | 'bone-length';
  readonly joint: string;
  readonly value: number;
}

export interface ValidateOptions {
  readonly minDet?: number;
  readonly boneTolerance?: number;
  /** Joint indices whose bone length may change (animated translation / scaled ancestor). */
  readonly skipBoneLength?: ReadonlySet<number>;
  /** Joint indices allowed to be degenerate (a scale animation through 0, e.g. Spawn_Air). */
  readonly skipDegenerate?: ReadonlySet<number>;
}

export function validatePose(topo: Topology, rest: Float32Array, posed: Float32Array, options: ValidateOptions = {}): PoseIssue[] {
  const minDet = options.minDet ?? 1e-4;
  const tol = options.boneTolerance ?? 0.01;
  const issues: PoseIssue[] = [];
  const n = topo.joints.names.length;
  for (let j = 0; j < n; j++) {
    const name = topo.joints.names[j] ?? String(j);
    let finite = true;
    for (let k = 0; k < 16; k++) {
      if (!Number.isFinite(posed[j * 16 + k] ?? Number.NaN)) {
        finite = false;
        break;
      }
    }
    if (!finite) {
      issues.push({ kind: 'nan', joint: name, value: Number.NaN });
      continue;
    }
    const d = det3(posed, j);
    if (Math.abs(d) < minDet && !options.skipDegenerate?.has(j)) {
      issues.push({ kind: 'degenerate', joint: name, value: d });
    }
    const p = topo.parents[j] ?? -1;
    if (p >= 0 && !options.skipBoneLength?.has(j)) {
      const r = jointDistance(rest, j, p);
      if (r >= 1e-3) {
        const err = Math.abs(jointDistance(posed, j, p) - r) / r;
        if (err > tol) {
          issues.push({ kind: 'bone-length', joint: name, value: err });
        }
      }
    }
  }
  return issues;
}

/** Facing in the glTF frame (front = +Z, D16): the character's left side is at +X and its toes ahead of its feet. */
export function facingCheck(topo: Topology, rest: Float32Array): { leftAtPlusX: boolean; toesForward: boolean } {
  const x = (name: string, axis: number): number => {
    const j = topo.joints.index.get(name);
    return j === undefined ? Number.NaN : (rest[j * 16 + 12 + axis] ?? Number.NaN);
  };
  return {
    leftAtPlusX: x('upperarm.l', 0) > 0 && x('upperarm.r', 0) < 0,
    toesForward: x('toes.l', 2) > x('foot.l', 2) && x('toes.r', 2) > x('foot.r', 2),
  };
}
