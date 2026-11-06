import { describe, expect, it } from 'vitest';
import { analyseClip } from '../../src/core/clip-analysis';
import { Path, bindClip, type Clip } from '../../src/core/clip';
import { Pose, jointSet } from '../../src/core/pose';
import { topology } from '../../src/core/skeleton';

// Legs only: hips → foot.l / foot.r, feet keyed directly (in-place gait, like KayKit cycles).
const joints = jointSet(['hips', 'foot.l', 'foot.r']);
const topo = topology(joints, (n) => (n === 'hips' ? null : 'hips'));
const rest = new Pose(joints.names.length);
rest.t.set([0, 1, 0], 0);

/**
 * One gait cycle of `period` s: each foot is planted (y = −1, on the ground under hips at y 1) for the first half of its
 * cycle while sliding along `dir` (the body-relative motion of a planted foot = −velocity), then swings back raised.
 * The right foot is half a cycle out of phase.
 */
function gait(speed: number, dir: readonly [number, number], period = 1, lateralStance = 0.2): Clip {
  const keys = 20;
  const stride = (speed * period) / 2; // distance covered while planted
  const foot = (phase0: number, x0: number): Float32Array => {
    const v = new Float32Array((keys + 1) * 3);
    for (let k = 0; k <= keys; k++) {
      const ph = (k / keys + phase0) % 1;
      // planted: s goes +stride/2 → −stride/2 (moving backwards); swing: back to +stride/2, 0.2 m up
      const s = ph < 0.5 ? stride / 2 - (ph / 0.5) * stride : -stride / 2 + ((ph - 0.5) / 0.5) * stride;
      const y = ph < 0.5 ? -1 : -1 + 0.2 * Math.sin(((ph - 0.5) / 0.5) * Math.PI);
      v.set([x0 + s * dir[0], y, s * dir[1]], k * 3);
    }
    return v;
  };
  const times = Float32Array.from({ length: keys + 1 }, (_, k) => (k / keys) * period);
  return {
    name: 'gait',
    duration: period,
    channels: [
      { joint: 'foot.l', path: Path.Translation, times, values: foot(0, lateralStance) },
      { joint: 'foot.r', path: Path.Translation, times, values: foot(0.5, -lateralStance) },
    ],
  };
}

describe('analyseClip', () => {
  it('measures a forward cycle: natural speed, direction +Z, loop, alternating contacts', () => {
    const c = gait(1.5, [0, 1]);
    const a = analyseClip(bindClip(c, joints), c.duration, topo, rest);
    expect(a.naturalSpeed).toBeGreaterThan(1.5 * 0.9);
    expect(a.naturalSpeed).toBeLessThan(1.5 * 1.1);
    expect(a.direction[1]).toBeGreaterThan(0.99);
    expect(a.loop).toBe(true);
    expect(a.contacts.l.length).toBeGreaterThan(0);
    expect(a.contacts.r.length).toBeGreaterThan(0);
    expect(a.contacts.l[0]?.[0]).toBeCloseTo(0, 1); // left plants at phase 0, right half a cycle later
    expect(a.plantedShare).toBeGreaterThan(0.9);
  });

  it('reads a strafe to the left (+X) as direction +X', () => {
    const c = gait(3, [1, 0]);
    const a = analyseClip(bindClip(c, joints), c.duration, topo, rest);
    expect(a.naturalSpeed).toBeGreaterThan(2.7);
    expect(a.direction[0]).toBeGreaterThan(0.99);
  });

  it('reports 0 for a clip without a gait (feet never lift)', () => {
    const idle: Clip = {
      name: 'idle',
      duration: 1,
      channels: [
        { joint: 'foot.l', path: Path.Translation, times: new Float32Array([0, 1]), values: new Float32Array([0.2, -1, 0, 0.2, -1, 0]) },
        { joint: 'foot.r', path: Path.Translation, times: new Float32Array([0, 1]), values: new Float32Array([-0.2, -1, 0, -0.2, -1, 0]) },
      ],
    };
    const a = analyseClip(bindClip(idle, joints), idle.duration, topo, rest);
    expect(a.naturalSpeed).toBe(0);
    expect(a.direction).toEqual([0, 0]);
  });
});
