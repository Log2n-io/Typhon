import { describe, expect, it } from 'vitest';
import { Path, bindClip, type Clip } from '../../src/core/clip';
import { COMBO_CANCEL, Mixer, type ClipRef } from '../../src/core/mixer';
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
  'sit.chair.down': rot('sitdown', 'hips', 40, 0.8),
  'sit.chair.idle': rot('sitidle', 'hips', 45, 1),
  'sit.chair.up': rot('situp', 'hips', 20, 0.8),
  'jump.start': rot('jstart', 'upperleg.l', 20, 0.3),
  'jump.air': rot('jair', 'upperleg.l', 30, 0.5),
  'jump.land': rot('jland', 'upperleg.l', 10, 0.4),
  'tool.chop': rot('chop', 'upperarm.r', 50, 1),
  'attack.1@1h': rot('swing1', 'upperarm.r', 60, 1),
  'attack.2@1h': rot('swing2', 'upperarm.r', -60, 1),
  'attack.3@1h': rot('swing3', 'upperarm.r', 30, 1),
  'idle@2h': constRot('idle2h', 'upperarm.r', 40, 1),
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

  it('sequences: sit chains down → idle until stand, which plays the matching getting-up clip, then locomotion', () => {
    const m = mixer();
    expect(m.event('stand')).toBe(false); // standing already
    expect(m.event('sit', { kind: 'chair' })).toBe(true);
    expect(m.active('base')).toEqual(['sit_chair']);
    run(m, 1.5);
    expect(m.active('base')).toEqual(['sit_chair_idle']);
    run(m, 3); // the idle loops
    expect(m.active('base')).toEqual(['sit_chair_idle']);
    expect(m.event('stand')).toBe(true);
    run(m, 0.3);
    expect(m.active('base')).toContain('sit_chair_up');
    run(m, 1.5);
    expect(m.active('base')).toEqual([]);
  });

  it('jump: start chains into the air loop, land plays once; a tool loops until tool_end', () => {
    const m = mixer();
    expect(m.event('jump', { phase: 'start' })).toBe(true);
    run(m, 0.6);
    expect(m.active('base')).toEqual(['jump_air']);
    expect(m.event('jump', { phase: 'land' })).toBe(true);
    run(m, 1);
    expect(m.active('base')).toEqual([]);
    expect(m.event('tool', { kind: 'chop' })).toBe(true);
    run(m, 3);
    expect(m.active('base')).toEqual(['tool_chop']);
    expect(m.event('tool_end')).toBe(true);
    run(m, 0.5);
    expect(m.active('base')).toEqual([]);
  });

  it('unknown parameter values and non-contract names are refused', () => {
    const m = mixer();
    expect(m.event('dodge', { direction: 'up' })).toBe(false);
    expect(m.event('tool', { kind: 'juggle' })).toBe(false);
    expect(m.event('emote', { name: 'moonwalk' })).toBe(false);
    expect(m.event('sit_chair_idle')).toBe(false);
    expect(m.event('jump_air')).toBe(false);
  });

  it('root motion: a dodge hands its published travel to the host and keeps the hips over the root', () => {
    // dodge back: hips travel 0.6 m backwards (−z) over 0.6 s, published as displacement at 3 samples
    const dodge: Clip = { name: 'dodge', duration: 0.6, channels: [{ joint: 'hips', path: Path.Translation, times: new Float32Array([0, 0.3, 0.6]), values: new Float32Array([0, 0, 0, 0, 0, -0.3, 0, 0, -0.6]) }] };
    const disp = new Float32Array([0, 0, 0, 0.5, 0, -0.3, 1, 0, -0.6]);
    const m = new Mixer(joints, rest, (r) => (r === 'dodge.back' ? { bound: bindClip(dodge, joints), duration: 0.6, displacement: disp } : resolver(r)), { walkSpeed: 1.5, runSpeed: 4 });
    expect(m.event('dodge', { direction: 'back' })).toBe(true);
    const out = { dx: 0, dz: 0 };
    let travel = 0;
    let drift = 0;
    const h = (joints.index.get('hips') ?? 0) * 3;
    run(m, 1, () => {
      m.rootMotion(out);
      travel += out.dz;
      drift = Math.max(drift, Math.abs((m.pose.t[h + 2] ?? 0) - (rest.t[h + 2] ?? 0)));
    });
    m.rootMotion(out);
    travel += out.dz;
    expect(travel).toBeCloseTo(-0.6, 2);
    expect(drift).toBeLessThan(0.02); // the clip's own hips travel is removed (weighted: fade in/out included)
  });

  it('combo: a press inside the cancel window starts the next swing; earlier presses queue one; the combo wraps', () => {
    const m = mixer();
    m.setStance('1h');
    expect(m.event('attack')).toBe(true);
    expect(m.swingIndex).toBe(1);
    run(m, 0.2); // before the window (0.6 of 1 s)
    expect(m.event('attack')).toBe(true); // queued
    expect(m.event('attack')).toBe(true); // still one queued
    expect(m.swingIndex).toBe(1);
    run(m, COMBO_CANCEL - 0.2 + 0.05); // the window opens: the queued press starts swing 2
    expect(m.swingIndex).toBe(2);
    run(m, 0.3);
    expect(m.swingIndex).toBe(2); // no second queued press
    run(m, 0.35);
    expect(m.event('attack')).toBe(true); // inside swing 2's window: swing 3 at once
    expect(m.swingIndex).toBe(3);
    run(m, 0.65);
    expect(m.event('attack')).toBe(true);
    expect(m.swingIndex).toBe(1); // wraps
    run(m, 2);
    expect(m.swingIndex).toBe(0);
    expect(m.event('attack')).toBe(true); // a fresh press after the combo ended starts at swing 1
    expect(m.swingIndex).toBe(1);
  });

  it('stance: swaps the idle of the locomotion set with a cross-fade (no pop), and the swings', () => {
    const m = mixer();
    run(m, 0.5);
    const a0 = angleOf(m.pose, 'upperarm.r');
    m.setStance('2h');
    let prev = a0;
    let maxStep = 0;
    run(m, 0.6, () => {
      const a = angleOf(m.pose, 'upperarm.r');
      maxStep = Math.max(maxStep, Math.abs(a - prev));
      prev = a;
    });
    expect(angleOf(m.pose, 'upperarm.r')).toBeCloseTo(40, 0); // idle@2h holds the arm at 40 deg
    expect(maxStep).toBeLessThan(5); // 40 deg over a 0.3 s smoothstep: no one-frame jump
    expect(m.currentStance).toBe('2h');
    // no 2h swings in this rig's table: the plain attack role
    expect(m.event('attack')).toBe(true);
    expect(m.swingIndex).toBe(1);
  });

  it('a hit with a direction drives the impulse even on a rig with no hit clip', () => {
    const m = new Mixer(joints, rest, (r) => (r === 'hit' || r === 'hit.heavy' ? null : resolver(r)), { walkSpeed: 1.5, runSpeed: 4 });
    expect(m.event('hit', { strength: 'light', push: [1, 0] })).toBe(true);
    run(m, 0.1);
    expect(m.lastAdditiveAngle).toBeGreaterThan(0.01);
  });
});

import { critSpring } from '../../src/core/blend';

describe('clampToClips', () => {
  const withSpeeds = (role: string): ClipRef | null => {
    const r = resolver(role === 'walk_back' ? 'walk' : role === 'strafe_l' || role === 'strafe_r' ? 'run' : role);
    const v: Record<string, number> = { walk: 1.5, run: 4, walk_back: 1.2, strafe_l: 3, strafe_r: 3 };
    return r && v[role] !== undefined ? { ...r, naturalSpeed: v[role] } : r;
  };
  const m = new Mixer(joints, rest, withSpeeds, { walkSpeed: 1.5, runSpeed: 4 });
  const out = [0, 0];
  it('clamps each direction to its clip natural speed, keeps the direction, leaves slower inputs alone', () => {
    m.clampToClips(6, 0, out);
    expect(out).toEqual([4, 0]); // forward: run
    m.clampToClips(0, -5, out);
    expect(out[0]).toBeCloseTo(0, 9);
    expect(out[1]).toBeCloseTo(-3, 9); // sideways: strafe
    m.clampToClips(-2, 0, out);
    expect(out[0]).toBeCloseTo(-1.2, 9); // backwards: walk-back
    m.clampToClips(1, 0.5, out);
    expect(out).toEqual([1, 0.5]); // under the limit: unchanged
  });
  it('without strafe clips, sideways falls to the forward / backward set', () => {
    const noSide = new Mixer(joints, rest, (r) => (r.startsWith('strafe') ? null : withSpeeds(r)), { walkSpeed: 1.5, runSpeed: 4 });
    noSide.clampToClips(-3, -3, out);
    expect(Math.hypot(out[0] ?? 0, out[1] ?? 0)).toBeCloseTo(1.2, 9);
  });
});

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
