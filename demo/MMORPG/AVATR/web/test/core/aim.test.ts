import { describe, expect, it } from 'vitest';
import { Aim, DEFAULT_AIM } from '../../src/core/aim';
import { Pose, jointSet } from '../../src/core/pose';
import { topology, worldMatrices } from '../../src/core/skeleton';
import { vlen, vpos, vsub, type V } from '../../src/core/qmath';

// A small humanoid: hips → spine → chest → head; chest → upperarm.r → lowerarm.r → hand.r (arm hanging along −Y,
// shoulder at −X: the character's right when facing +Z).
const joints = jointSet(['hips', 'spine', 'chest', 'head', 'upperarm.r', 'lowerarm.r', 'hand.r']);
const parent: Record<string, string | null> = { hips: null, spine: 'hips', chest: 'spine', head: 'chest', 'upperarm.r': 'chest', 'lowerarm.r': 'upperarm.r', 'hand.r': 'lowerarm.r' };
const topo = topology(joints, (n) => parent[n] ?? null);

function restPose(): Pose {
  const p = new Pose(joints.names.length);
  const t: Record<string, V> = { hips: [0, 1, 0], spine: [0, 0.2, 0], chest: [0, 0.3, 0], head: [0, 0.3, 0], 'upperarm.r': [-0.2, 0.2, 0], 'lowerarm.r': [0, -0.3, 0], 'hand.r': [0, -0.25, 0] };
  for (const [n, v] of Object.entries(t)) {
    p.t.set(v, (joints.index.get(n) ?? 0) * 3);
  }
  return p;
}

const headForward = (p: Pose): V => {
  const w = new Float32Array(joints.names.length * 16);
  worldMatrices(topo, p, w);
  const h = (joints.index.get('head') ?? 0) * 16;
  return [w[h + 8] ?? 0, w[h + 9] ?? 0, w[h + 10] ?? 0]; // local +Z in world
};

describe('look-at', () => {
  it('turns toward a target on the left (+X) and settles within the yaw limit', () => {
    const aim = new Aim(topo);
    let p = restPose();
    for (let k = 0; k < 120; k++) {
      p = restPose();
      aim.lookAt(p, [2, 1.8, 1], 1 / 60);
    }
    const f = headForward(p);
    const yaw = (Math.atan2(f[0], f[2]) * 180) / Math.PI;
    expect(yaw).toBeGreaterThan(50);
    expect(yaw).toBeLessThanOrEqual(DEFAULT_AIM.yawDeg + 0.5);
  });

  it('never flips over a full 360° target orbit (yaw changes smoothly, clamped behind)', () => {
    const aim = new Aim(topo);
    let prev: number | null = null;
    for (let k = 0; k <= 720; k++) {
      const a = (k / 720) * 2 * Math.PI;
      const p = restPose();
      aim.lookAt(p, [3 * Math.sin(a), 1.6, 3 * Math.cos(a)], 1 / 60);
      const f = headForward(p);
      const yaw = (Math.atan2(f[0], f[2]) * 180) / Math.PI;
      if (prev !== null) {
        expect(Math.abs(yaw - prev)).toBeLessThan(8); // per-frame, damped: no snap from +70 to −70 in one frame
      }
      prev = yaw;
      expect(Math.abs(yaw)).toBeLessThanOrEqual(DEFAULT_AIM.yawDeg + 1);
    }
  });
});

describe('point-at', () => {
  it('puts the hand on a reachable target within 2 cm (asymmetric target)', () => {
    const aim = new Aim(topo);
    const p = restPose();
    const err = aim.pointAt(p, [-0.5, 1.5, 0.3], 'r');
    expect(err).toBeLessThan(0.02);
  });

  it('clamps an unreachable target to full reach along the right direction', () => {
    const aim = new Aim(topo);
    const p = restPose();
    aim.pointAt(p, [-0.2, 1.7, 3], 'r');
    const w = new Float32Array(joints.names.length * 16);
    worldMatrices(topo, p, w);
    const A = vpos(w, joints.index.get('upperarm.r') ?? 0);
    const C = vpos(w, joints.index.get('hand.r') ?? 0);
    expect(vlen(vsub(C, A))).toBeCloseTo(0.55, 2);
    expect(C[2]).toBeGreaterThan(0.5); // pointing forward
  });
});

describe('point-at continuity', () => {
  it('a target sweeping across the front moves the arm smoothly (no elbow flip): < 6° per joint per 60 Hz frame', () => {
    const aim = new Aim(topo);
    let prev: Pose | null = null;
    let worst = 0;
    let worstJoint = '';
    for (let k = 0; k <= 360; k++) {
      const t = k / 60;
      const p = restPose();
      aim.pointAt(p, [-2 + 4 * Math.sin((t / 6) * 2 * Math.PI), 1.6, 2.5], 'r');
      if (prev) {
        for (const n of ['upperarm.r', 'lowerarm.r']) {
          const j = (joints.index.get(n) ?? 0) * 4;
          const dot = Math.abs((p.r[j] ?? 0) * (prev.r[j] ?? 0) + (p.r[j + 1] ?? 0) * (prev.r[j + 1] ?? 0) + (p.r[j + 2] ?? 0) * (prev.r[j + 2] ?? 0) + (p.r[j + 3] ?? 1) * (prev.r[j + 3] ?? 1));
          const d = (2 * Math.acos(Math.min(1, dot)) * 180) / Math.PI;
          if (d > worst) {
            worst = d;
            worstJoint = `${n}@${t.toFixed(2)}`;
          }
        }
      }
      prev = p;
    }
    expect(worst, worstJoint).toBeLessThan(6);
  });
});
