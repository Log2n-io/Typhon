import { describe, expect, it } from 'vitest';
import { orthographicLodDistance, pixelsPerMetreAtOneMetre, selectLod } from '../../src/core/lod';

// rogue-like levels at t = 6 px, 1080 p / 60°: error 0 / 0.109 / 0.327 m → switch 0 / 17 / 51 m
const f = pixelsPerMetreAtOneMetre(Math.PI / 3, 1080);
const sw = [0, 0.109, 0.327].map((e) => (e * f) / 6);

describe('selectLod', () => {
  it('picks the level by distance away from the switch bands', () => {
    expect(selectLod(sw, 5, 0)).toBe(0);
    expect(selectLod(sw, 30, 0)).toBe(1);
    expect(selectLod(sw, 200, 0)).toBe(2);
    expect(selectLod(sw, 5, 2)).toBe(0); // jumps several levels at once
  });

  it('holds the current level inside the hysteresis band (no flicker at a switch distance)', () => {
    const s1 = sw[1] as number;
    expect(selectLod(sw, s1, 0)).toBe(0); // at the switch distance, coming from lod0: stays
    expect(selectLod(sw, s1, 1)).toBe(1); // at the switch distance, coming from lod1: stays
    expect(selectLod(sw, s1 * 1.08, 0)).toBe(1); // beyond the upper edge (+7.5 %)
    expect(selectLod(sw, s1 * 0.92, 1)).toBe(0); // inside the lower edge (−7.5 %)
    // a walk back and forth across the switch distance within ±5 % never changes level
    let k = 0;
    for (let i = 0; i < 100; i++) {
      k = selectLod(sw, s1 * (1 + 0.05 * Math.sin(i)), k);
      expect(k).toBe(0);
    }
  });

  it('handles assets without levels', () => {
    expect(selectLod([0], 1000, 0)).toBe(0);
    expect(selectLod([], 1000, 3)).toBe(0);
  });
});

describe('distances', () => {
  it('matches the reader constant and maps orthographic pixel density to a distance', () => {
    expect(f).toBeGreaterThan(934);
    expect(f).toBeLessThan(936);
    // a 2.3 m character drawn 115 px tall in orthographic = 50 px/m ⇒ the same as perspective at f/50 ≈ 18.7 m
    expect(orthographicLodDistance(f, 50)).toBeCloseTo(f / 50, 6);
  });
});
