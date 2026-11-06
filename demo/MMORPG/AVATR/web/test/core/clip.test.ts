import { describe, expect, it } from 'vitest';
import { Path, bindClip, clipTime, sampleClip, type Clip } from '../../src/core/clip';
import { Pose, jointSet } from '../../src/core/pose';

const halfTurnY = [0, Math.SQRT1_2, 0, Math.SQRT1_2]; // 90° about +Y

const clip: Clip = {
  name: 'test',
  duration: 2,
  channels: [
    { joint: 'hips', path: Path.Translation, times: new Float32Array([0, 2]), values: new Float32Array([0, 1, 0, 2, 3, 4]) },
    { joint: 'head', path: Path.Rotation, times: new Float32Array([0, 1]), values: new Float32Array([0, 0, 0, 1, ...halfTurnY]) },
    { joint: 'handslot.l', path: Path.Rotation, times: new Float32Array([0]), values: new Float32Array([0, 0, 0, 1]) },
  ],
};

describe('bindClip', () => {
  it('binds by name, not order, and reports absent joints', () => {
    const joints = jointSet(['head', 'root', 'hips']); // order differs from the clip
    const b = bindClip(clip, joints);
    expect(b.channels.map((c) => c.joint)).toEqual([2, 0]);
    expect(b.missing).toEqual(['handslot.l']);
  });
  it('rejects duplicate joint names', () => {
    expect(() => jointSet(['a', 'a'])).toThrow(/duplicate/);
  });
});

describe('clipTime', () => {
  it('wraps a loop, including negative time', () => {
    expect(clipTime(2.5, 2, true)).toBeCloseTo(0.5);
    expect(clipTime(-0.5, 2, true)).toBeCloseTo(1.5);
  });
  it('clamps a one-shot', () => {
    expect(clipTime(3, 2, false)).toBe(2);
    expect(clipTime(-1, 2, false)).toBe(0);
  });
  it('a zero-length pose clip always samples 0', () => {
    expect(clipTime(5, 0, true)).toBe(0);
  });
});

describe('sampleClip', () => {
  const joints = jointSet(['hips', 'head']);
  const b = bindClip(clip, joints);

  it('interpolates translation linearly with asymmetric values', () => {
    const p = new Pose(2);
    sampleClip(b, 0.5, p);
    expect([...p.t.subarray(0, 3)].map((v) => +v.toFixed(5))).toEqual([0.5, 1.5, 1]);
  });

  it('slerps rotation (45° at mid-key) and holds the last key past the end', () => {
    const p = new Pose(2);
    sampleClip(b, 0.5, p);
    const s = Math.sin(Math.PI / 8);
    const c = Math.cos(Math.PI / 8);
    expect(p.r[4]).toBeCloseTo(0);
    expect(p.r[5]).toBeCloseTo(s);
    expect(p.r[7]).toBeCloseTo(c);
    sampleClip(b, 1.7, p);
    expect(p.r[5]).toBeCloseTo(Math.SQRT1_2);
  });

  it('takes the shortest arc when keys are in opposite hemispheres', () => {
    const neg: Clip = {
      name: 'neg',
      duration: 1,
      channels: [{ joint: 'head', path: Path.Rotation, times: new Float32Array([0, 1]), values: new Float32Array([0, 0, 0, 1, 0, 0, 0, -1]) }],
    };
    const p = new Pose(2);
    sampleClip(bindClip(neg, joints), 0.5, p);
    expect(Math.abs(p.r[7] ?? 0)).toBeCloseTo(1); // identity, not a 180° detour through zero
  });

  it('leaves joints the clip does not animate untouched', () => {
    const p = new Pose(2);
    p.s.set([2, 2, 2], 3);
    sampleClip(b, 0.5, p);
    expect([...p.s.subarray(3, 6)]).toEqual([2, 2, 2]);
  });
});
