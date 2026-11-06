import { describe, expect, it } from 'vitest';
import { lodIndex, lodSwitchDistances, pixelsPerMetreAtOneMetre } from '../src/babylon';

describe('LOD selection', () => {
  const lods = [
    { node: 'lod0', triangles: 530, error_m: 0 },
    { node: 'lod1', triangles: 352, error_m: 0.083 },
    { node: 'lod2', triangles: 199, error_m: 0.208 },
  ];

  it('derives the pixels factor from FOV and height (1080 p, 60° ≈ 935)', () => {
    expect(pixelsPerMetreAtOneMetre(Math.PI / 3, 1080)).toBeCloseTo(935.3, 1);
  });

  it('switches where the level error covers the threshold in pixels', () => {
    const d = lodSwitchDistances(lods, 935, 1);
    expect(d[0]).toBe(0);
    expect(d[1]).toBeCloseTo(77.6, 1);
    expect(lodSwitchDistances(lods, 935, 2)[2]).toBeCloseTo(97.2, 1); // 2 px halves the distances
  });

  it('picks the last level whose switch distance is reached', () => {
    const levels = lodSwitchDistances(lods, 935, 1).map((switchM) => ({ switchM }));
    expect(lodIndex(levels, 10)).toBe(0);
    expect(lodIndex(levels, 77.7)).toBe(1);
    expect(lodIndex(levels, 500)).toBe(2);
    expect(lodIndex([], 500)).toBe(0);
  });
});
