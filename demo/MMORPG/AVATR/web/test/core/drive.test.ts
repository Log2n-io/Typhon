import { describe, expect, it } from 'vitest';
import { FLAG_JUMPED, FLAG_LANDED, FLAG_LEFT_GROUND, JUMP_AIR, JUMP_LAND, JUMP_NONE, JUMP_START, MODE_AIR, MODE_GROUND, MODE_SWIM, appearanceOf, headingOf, jumpEvent, locomotionOf } from '../../src/core/drive';

/** Babylon RotationY applied to a row vector (x, 0, z): (x c + z s, −x s + z c). */
function rotate(c: number, s: number, x: number, z: number): [number, number] {
  return [x * c + z * s, -x * s + z * c];
}

describe('headingOf', () => {
  it('turns the model forward (+Z) onto the facing, 3-4-5', () => {
    const h = [0, 0];
    headingOf(3, 4, h);
    const [x, z] = rotate(h[0] as number, h[1] as number, 0, 1);
    expect(x).toBeCloseTo(0.6, 12);
    expect(z).toBeCloseTo(0.8, 12);
  });

  it('matches MOTOR: facing North (−Z) is model yaw π', () => {
    const h = [0, 0];
    headingOf(0, -1, h);
    expect(h[0]).toBeCloseTo(Math.cos(Math.PI), 12);
    expect(h[1]).toBeCloseTo(Math.sin(Math.PI), 12);
  });

  it('keeps the previous heading for a zero facing', () => {
    const h = [0.6, 0.8];
    headingOf(0, 0, h);
    expect(h).toEqual([0.6, 0.8]);
  });
});

describe('locomotionOf', () => {
  it('splits velocity into forward and left along the facing, 3-4-5', () => {
    const o = [0, 0];
    // facing (3, 4)/5, velocity 5 m/s along it: all forward
    locomotionOf(3, 4, 3, 4, o);
    expect(o[0]).toBeCloseTo(5, 12);
    expect(o[1]).toBeCloseTo(0, 12);
    // velocity along left = (fz, −fx) = (4, −3)/5 · 5
    locomotionOf(4, -3, 3, 4, o);
    expect(o[0]).toBeCloseTo(0, 12);
    expect(o[1]).toBeCloseTo(5, 12);
    // backwards
    locomotionOf(-3, -4, 3, 4, o);
    expect(o[0]).toBeCloseTo(-5, 12);
  });

  it('left of the facing is the model +X turned by the heading', () => {
    const h = [0, 0];
    headingOf(3, 4, h);
    const [x, z] = rotate(h[0] as number, h[1] as number, 1, 0);
    const o = [0, 0];
    locomotionOf(x, z, 3, 4, o);
    expect(o[1]).toBeCloseTo(1, 12);
  });
});

describe('jumpEvent', () => {
  it('hero flags win, takeoff over the transition it causes', () => {
    expect(jumpEvent(MODE_GROUND, MODE_AIR, FLAG_JUMPED | FLAG_LEFT_GROUND)).toBe(JUMP_START);
    expect(jumpEvent(MODE_AIR, MODE_GROUND, FLAG_LANDED)).toBe(JUMP_LAND);
    expect(jumpEvent(MODE_GROUND, MODE_AIR, FLAG_LEFT_GROUND)).toBe(JUMP_AIR);
  });

  it('remotes (no flags) use mode transitions', () => {
    expect(jumpEvent(MODE_GROUND, MODE_AIR, 0)).toBe(JUMP_AIR);
    expect(jumpEvent(MODE_SWIM, MODE_AIR, 0)).toBe(JUMP_AIR);
    expect(jumpEvent(MODE_AIR, MODE_GROUND, 0)).toBe(JUMP_LAND);
    expect(jumpEvent(MODE_AIR, MODE_SWIM, 0)).toBe(JUMP_LAND);
    expect(jumpEvent(MODE_AIR, MODE_AIR, 0)).toBe(JUMP_NONE);
    expect(jumpEvent(MODE_GROUND, MODE_SWIM, 0)).toBe(JUMP_NONE);
  });
});

describe('appearanceOf', () => {
  it('is deterministic and in range', () => {
    const a = new Float32Array(12);
    const b = new Float32Array(12);
    const seen = new Set<number>();
    for (let seed = 0; seed < 200; seed++) {
      const i = appearanceOf(seed, 7, a);
      expect(appearanceOf(seed, 7, b)).toBe(i);
      expect(Array.from(b)).toEqual(Array.from(a));
      expect(i).toBeGreaterThanOrEqual(0);
      expect(i).toBeLessThan(7);
      for (const c of a) {
        expect(c).toBeGreaterThanOrEqual(0);
        expect(c).toBeLessThanOrEqual(1);
      }
      seen.add(i);
    }
    expect(seen.size).toBe(7);
  });

  it('pins its first values (bots and clients must agree across sessions)', () => {
    const a = new Float32Array(12);
    expect([appearanceOf(0, 31, a), appearanceOf(1, 31, a), appearanceOf(12345, 31, a)]).toMatchSnapshot();
  });
});
