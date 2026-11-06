import { describe, expect, it } from 'vitest';
import { DEFAULT_TIERS, parseTiers, selectTier, tierHasProcedural, updatesThisFrame } from '../../src/core/tiers';

describe('selectTier', () => {
  it('maps distances to near / mid / far / farthest', () => {
    expect(selectTier(DEFAULT_TIERS, 5, 0)).toBe(0);
    expect(selectTier(DEFAULT_TIERS, 25, 0)).toBe(1);
    expect(selectTier(DEFAULT_TIERS, 60, 0)).toBe(2);
    expect(selectTier(DEFAULT_TIERS, 200, 0)).toBe(3);
    expect(selectTier(DEFAULT_TIERS, 5, 3)).toBe(0);
  });
  it('holds the tier inside the hysteresis band', () => {
    expect(selectTier(DEFAULT_TIERS, 15, 0)).toBe(0);
    expect(selectTier(DEFAULT_TIERS, 15, 1)).toBe(1);
    expect(selectTier(DEFAULT_TIERS, 16.2, 0)).toBe(1);
    expect(selectTier(DEFAULT_TIERS, 13.8, 1)).toBe(0);
  });
});

describe('decimation', () => {
  it('updates every k-th frame, staggered so a crowd spreads its updates', () => {
    const per = [0, 1, 2].map((s) => [0, 1, 2, 3, 4, 5].filter((f) => updatesThisFrame(DEFAULT_TIERS, 2, f, s)).length);
    expect(per).toEqual([2, 2, 2]); // k = 3 on the far tier: 2 updates in 6 frames whatever the stagger
    const frame0 = [0, 1, 2].filter((s) => updatesThisFrame(DEFAULT_TIERS, 2, 0, s)).length;
    expect(frame0).toBe(1); // only one of the three staggers updates on a given frame
    expect([0, 1, 2, 3].every((f) => updatesThisFrame(DEFAULT_TIERS, 0, f, 7))).toBe(true);
  });
  it('runs the procedural stage on near and mid only', () => {
    expect([0, 1, 2, 3].map(tierHasProcedural)).toEqual([true, true, false, false]);
  });
});

describe('parseTiers', () => {
  it('reads bounds and k, and falls back on malformed input', () => {
    expect(parseTiers('10,30,60:1,2,4,8')).toEqual({ bounds: [10, 30, 60], k: [1, 2, 4, 8], hysteresis: 0.15 });
    expect(parseTiers('30,10,60:1,0,4,8')).toEqual(DEFAULT_TIERS);
    expect(parseTiers(null)).toBe(DEFAULT_TIERS);
  });
});
