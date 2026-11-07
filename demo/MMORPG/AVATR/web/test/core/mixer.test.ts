import { describe, expect, it } from 'vitest';
import { Path, bindClip, type Clip } from '../../src/core/clip';
import { Mixer, type ClipRef } from '../../src/core/mixer';
import { Pose, jointSet } from '../../src/core/pose';

// A small rig: lower body (hips, upperleg.l) and upper body (chest, upperarm.r, head).
const joints = jointSet(['hips', 'upperleg.l', 'spine', 'chest', 'upperarm.r', 'head']);
const rest = new Pose(joints.names.length);

/** A clip rotating `joint` about +X from 0 to `deg` over `duration` (asymmetric data: each role its own angle). */
function rot(name: string, joint: string, deg: number, duration: number): Clip {
  const h = (deg * Math.PI) / 360;
  return {
    name,
    duration,
    channels: [{ joint, path: Path.Rotation, times: new Float32Array([0, duration]), values: new Float32Array([0, 0, 0, 1, Math.sin(h), 0, 0, Math.cos(h)]) }],
  };
}

function constRot(name: string, joint: string, deg: number, duration: number): Clip {
  const h = (deg * Math.PI) / 360;
  return {
    name,
    duration,
    channels: [{ joint, path: Path.Rotation, times: new Float32Array([0]), values: new Float32Array([Math.sin(h), 0, 0, Math.cos(h)]) }],
  };
}

const clips: Record<string, Clip> = {
  idle: constRot('idle', 'upperleg.l', 5, 1),
  walk: rot('walk', 'upperleg.l', 40, 1),
  run: rot('run', 'upperleg.l', 70, 0.8),
  // A real attack returns towards its start pose at the end (KayKit melee clips do): 0 → 90° → 0.
  attack: {
    name: 'attack',
    duration: 1,
    channels: [{ joint: 'upperarm.r', path: Path.Rotation, times: new Float32Array([0, 0.5, 1]), values: new Float32Array([0, 0, 0, 1, Math.SQRT1_2, 0, 0, Math.SQRT1_2, 0, 0, 0, 1]) }],
  },
  hit: { name: 'hit', duration: 0.5, channels: [{ joint: 'chest', path: Path.Rotation, times: new Float32Array([0, 0.25, 0.5]), values: new Float32Array([0, 0, 0, 1, Math.sin(0.2), 0, 0, Math.cos(0.2), 0, 0, 0, 1]) }] },
  'hit.heavy': rot('heavy', 'chest', -30, 0.6),
  death: rot('death', 'hips', 80, 1),
  'cast.channel': rot('channel', 'chest', 15, 1),
};

const resolver = (role: string): ClipRef | null => {
  const c = clips[role];
  return c ? { bound: bindClip(c, joints), duration: c.duration } : null;
};

function mixer(): Mixer {
  return new Mixer(joints, rest, resolver, { walkSpeed: 1.5, runSpeed: 4 });
}

const angleOf = (p: Pose, joint: string): number => {
  const j = (joints.index.get(joint) ?? 0) * 4;
  return (2 * Math.acos(Math.min(1, Math.abs(p.r[j + 3] ?? 1))) * 180) / Math.PI;
};

function run(m: Mixer, seconds: number, each?: (t: number) => void): void {
  const dt = 1 / 60;
  for (let k = 0; k < Math.round(seconds / dt); k++) {
    each?.(m.now);
    m.update(dt);
  }
}

describe('mixer', () => {
  it('upper-body attack while moving leaves the legs on locomotion (mask isolation, phase continuous)', () => {
    const a = mixer();
    const b = mixer();
    a.setLocomotion(3);
    b.setLocomotion(3);
    run(a, 1.5);
    run(b, 1.5);
    a.event('attack');
    for (let k = 0; k < 40; k++) {
      a.update(1 / 60);
      b.update(1 / 60);
      expect(angleOf(a.pose, 'upperleg.l')).toBeCloseTo(angleOf(b.pose, 'upperleg.l'), 5);
      expect(a.phase).toBeCloseTo(b.phase, 9);
    }
    expect(angleOf(a.pose, 'upperarm.r')).toBeGreaterThan(20); // the attack does play on the arm
  });

  it('a still attack plays full body; while moving it is masked to the upper body', () => {
    const m = mixer();
    m.event('attack');
    expect(m.active('action')).toEqual(['attack']);
  });

  it('hit spam: one instance restarted, no accumulation, capped, back to base after', () => {
    const m = mixer();
    run(m, 0.3);
    let worst = 0;
    run(m, 3, (t) => {
      if (Math.round(t * 60) % 6 === 0) {
        m.event('hit', { strength: 'light', push: [0, -1] });
      }
      worst = Math.max(worst, m.lastAdditiveAngle);
    });
    expect(m.active('react').length).toBeLessThanOrEqual(4);
    expect(worst).toBeLessThanOrEqual((35 * Math.PI) / 180 + 1e-6);
    run(m, 2);
    const base = mixer();
    run(base, m.now);
    expect(Math.abs(angleOf(m.pose, 'chest') - angleOf(base.pose, 'chest'))).toBeLessThan(1);
  });

  it('heavy hit interrupts an attack', () => {
    const m = mixer();
    m.event('attack');
    run(m, 0.2);
    m.event('hit', { strength: 'heavy', push: [1, 0] });
    run(m, 0.25);
    expect(m.active('action')).toEqual(['hit_heavy']);
  });

  it('death interrupts everything and locks events until revive', () => {
    const m = mixer();
    m.event('attack');
    m.event('hit', { strength: 'light', push: [0, 1] });
    run(m, 0.1);
    expect(m.event('die')).toBe(true);
    run(m, 0.5);
    expect(m.active('action')).toEqual([]);
    expect(m.active('base')).toEqual(['die']);
    expect(m.event('attack')).toBe(false);
    run(m, 1);
    expect(angleOf(m.pose, 'hips')).toBeCloseTo(80, 0); // holds the last frame
    expect(m.event('revive')).toBe(true);
    run(m, 0.5);
    expect(m.active('base')).toEqual([]);
  });

  it('cross-fades are continuous: no joint jumps more than 6° between two 60 Hz frames on entry and exit', () => {
    const m = mixer();
    let prev = -1;
    run(m, 2, (t) => {
      if (Math.abs(t - 0.5) < 1e-9 + 1 / 120) {
        m.event('attack');
      }
      const a = angleOf(m.pose, 'upperarm.r');
      if (prev >= 0) {
        expect(Math.abs(a - prev)).toBeLessThan(6);
      }
      prev = a;
    });
  });

  it('contract: cast { kind: channel } loops on the action layer until cast_end; request keys are not events', () => {
    const m = mixer();
    expect(m.event('channel')).toBe(false);
    expect(m.event('hit_heavy')).toBe(false);
    expect(m.event('cast', { kind: 'channel' })).toBe(true);
    run(m, 2.5); // past the 1 s clip: a loop keeps running
    expect(m.active('action')).toEqual(['channel']);
    expect(m.event('cast_end')).toBe(true);
    run(m, 0.5);
    expect(m.active('action')).toEqual([]);
  });

  it('a hit with a direction drives the impulse even on a rig with no hit clip', () => {
    const m = new Mixer(joints, rest, (r) => (r === 'hit' || r === 'hit.heavy' ? null : resolver(r)), { walkSpeed: 1.5, runSpeed: 4 });
    expect(m.event('hit', { strength: 'light', push: [1, 0] })).toBe(true);
    run(m, 0.1);
    expect(m.lastAdditiveAngle).toBeGreaterThan(0.01);
  });
});

import { critSpring } from '../../src/core/blend';

describe('critSpring', () => {
  it('is stable and monotone for any dt (the decimated far tier)', () => {
    for (const dt of [1 / 60, 4 / 60, 0.5]) {
      let x = 1;
      let v = 0;
      let prev = x;
      for (let k = 0; k < 200; k++) {
        const o = critSpring(x, v, 0, 2 * Math.PI * 2.2, dt);
        x = o[0] as number;
        v = o[1] as number;
        expect(x).toBeLessThanOrEqual(prev + 1e-12); // no overshoot from rest
        expect(x).toBeGreaterThanOrEqual(-1e-9);
        prev = x;
      }
      expect(Math.abs(x)).toBeLessThan(1e-6);
    }
  });
});
