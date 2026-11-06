// TERRA web unit tests (vitest, Node): the logic that does not need a browser. Added by the pre-M3 review.

import { readFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';
import { type ChunkData, decodeChunk, getBit } from '../src/bundle/chunk-codec';
import { clampField, getPath, mergeParams, setPath } from '../src/editor/panel';
import { decodeState, diffParams, encodeState } from '../src/editor/url-state';
import { cellHeight, chooseFlip } from '../src/render/cell-triangles';
import { buildTerrainArrays } from '../src/render/terrain-mesh';
import { distToChunk, sampleGround } from '../src/stream/streamer';

const golden = (name: string) => new URL(`./golden/${name}`, import.meta.url);

describe('chunk codec: C# ↔ TS parity', () => {
  it('decodes the committed golden chunk exactly as the C# encoder wrote it', () => {
    const bin = readFileSync(golden('chunk-c8.bin'));
    const want = JSON.parse(readFileSync(golden('chunk-c8.json'), 'utf8'));
    const c = decodeChunk(bin.buffer.slice(bin.byteOffset, bin.byteOffset + bin.byteLength));
    const b64 = (s: string) => Array.from(Buffer.from(s, 'base64'));
    expect([c.cx, c.cz, c.originX, c.originY, c.originZ, c.spacing, c.cells]).toEqual([want.cx, want.cz, want.originX, want.originY, want.originZ, want.spacing, want.cells]);
    expect(Array.from(c.heights)).toEqual(want.heights);
    expect(Array.from(c.diagonal)).toEqual(b64(want.diagonal));
    expect(Array.from(c.holes)).toEqual(b64(want.holes));
    expect(Array.from(c.surface)).toEqual(b64(want.surface));
    expect(Array.from(c.water!)).toEqual(want.water);
    expect(Array.from(c.wet!)).toEqual(b64(want.wet));
    expect(Array.from(c.assets)).toEqual(want.assets);
    expect(c.instances).toEqual(want.instances);
  });
});

/** A synthetic LOD-0 chunk with random heights and random diagonal bits. */
function syntheticChunk(seed: number, cells = 8): ChunkData {
  let s = seed;
  const rnd = () => ((s = (Math.imul(s, 1664525) + 1013904223) >>> 0) / 4294967296);
  const posts = (cells + 1) ** 2;
  const heights = new Float32Array(posts).map(() => Math.fround(rnd() * 40 - 10));
  const diagonal = new Uint8Array((cells * cells + 7) >> 3).map(() => Math.floor(rnd() * 256));
  return {
    cx: 0, cz: 0, originX: 0, originY: 0, originZ: 0, spacing: 4, cells, heights, diagonal,
    holes: new Uint8Array(diagonal.length), surface: new Uint8Array(cells * cells), water: null, wet: null,
    assets: new Uint16Array(0), instances: [],
  };
}

describe('D7: the walk sampler reads the triangles the mesh draws', () => {
  it('sampleGround equals the height of the LOD-0 mesh triangle containing the point', () => {
    for (let seed = 1; seed <= 5; seed++) {
      const c = syntheticChunk(seed);
      const mesh = buildTerrainArrays(c, [[1, 1, 1]], 0);
      const pos = mesh.positions;
      for (let k = 0; k < 400; k++) {
        const x = ((k * 7919) % 3200) / 100, z = ((k * 104729) % 3200) / 100; // inside the 32 m chunk
        let found = NaN;
        for (let t = 0; t < mesh.triangles && Number.isNaN(found); t++) {
          const o = t * 9;
          const ax = pos[o]!, ay = pos[o + 1]!, az = pos[o + 2]!, bx = pos[o + 3]!, by = pos[o + 4]!, bz = pos[o + 5]!, cx = pos[o + 6]!, cy = pos[o + 7]!, cz = pos[o + 8]!;
          const det = (bz - cz) * (ax - cx) + (cx - bx) * (az - cz);
          const l1 = ((bz - cz) * (x - cx) + (cx - bx) * (z - cz)) / det;
          const l2 = ((cz - az) * (x - cx) + (ax - cx) * (z - cz)) / det;
          const l3 = 1 - l1 - l2;
          if (l1 >= -1e-9 && l2 >= -1e-9 && l3 >= -1e-9) found = l1 * ay + l2 * by + l3 * cy;
        }
        expect(sampleGround(c.heights, c.diagonal, c.cells, c.spacing, x, z)).toBeCloseTo(found, 4);
      }
    }
  });

  it('every LOD-0 terrain triangle has an up-facing normal and is emitted clockwise from above (D12 rule)', () => {
    const c = syntheticChunk(9);
    const m = buildTerrainArrays(c, [[1, 1, 1]], 0);
    for (let t = 0; t < m.triangles; t++) {
      const o = t * 9, p = m.positions;
      // emitted order (a, c, b) of a CCW-from-+Y triangle ⇒ the emitted cross product points DOWN
      const ux = p[o + 3]! - p[o]!, uz = p[o + 5]! - p[o + 2]!, vx = p[o + 6]! - p[o]!, vz = p[o + 8]! - p[o + 2]!;
      expect(uz * vx - ux * vz).toBeLessThan(0);
      expect(m.normals[o + 1]!).toBeGreaterThan(0);
    }
  });

  it('cell triangles reproduce their corner posts and the flip rule matches C# ChooseDiagonal', () => {
    for (const flip of [false, true]) {
      expect(cellHeight(1, 2, 3, 4, flip, 0, 0)).toBeCloseTo(1);
      expect(cellHeight(1, 2, 3, 4, flip, 1, 0)).toBeCloseTo(2);
      expect(cellHeight(1, 2, 3, 4, flip, 0, 1)).toBeCloseTo(3);
      expect(cellHeight(1, 2, 3, 4, flip, 1, 1)).toBeCloseTo(4);
    }
    expect(chooseFlip(0, 0, 0, 0)).toBe(false);
    expect(chooseFlip(0, 5, 3, 0)).toBe(false);
    expect(chooseFlip(5, 0, 0, 1)).toBe(true);
  });

  it('LOD skirts carry up normals and no rock tint', () => {
    const c = syntheticChunk(3);
    const m = buildTerrainArrays(c, [[0.2, 0.8, 0.2]], 1);
    const terrainTris = (c.cells / 2) ** 2 * 2;
    for (let t = terrainTris; t < m.triangles; t++) {
      expect(m.normals[t * 9 + 1]).toBe(1);
      expect(m.colors[t * 12 + 1]).toBeCloseTo(0.8, 5);
    }
    expect(getBit(c.diagonal, 0)).toBeTypeOf('boolean');
  });
});

describe('editor helpers', () => {
  it('param paths get/set nested values and merge deeply', () => {
    const p = { size_m: 16384, continent: { land_fraction: 0.45, ranges: 3 } };
    setPath(p, 'continent.land_fraction', 0.5);
    expect(getPath(p, 'continent.land_fraction')).toBe(0.5);
    expect(getPath(p, 'continent.missing')).toBeUndefined();
    expect(mergeParams(p, { continent: { ranges: 5 } })).toEqual({ size_m: 16384, continent: { land_fraction: 0.5, ranges: 5 } });
  });

  it('number fields reject empty/invalid input and clamp', () => {
    expect(clampField('', 0, 1, false)).toBeNull();
    expect(clampField('abc', 0, 1, false)).toBeNull();
    expect(clampField('7', 0, 5, true)).toBe(5);
    expect(clampField('2.6', 0, 5, true)).toBe(3);
  });

  it('URL state round-trips, keeps foreign keys, and stores only non-default params', () => {
    const defaults = { size_m: 16384, continent: { land_fraction: 0.45, ranges: 3 } };
    const params = { size_m: 16384, continent: { land_fraction: 0.5, ranges: 3 } };
    expect(diffParams(params, defaults)).toEqual({ continent: { land_fraction: 0.5 } });
    const q = encodeState({ seed: '42', params, cam: { x: 1.5, y: 2, z: -3, pitch: -0.2, yaw: 0.7 }, viewDistanceM: 2000 }, defaults, new URLSearchParams('lwr=0&perfGpu=1&seed=9'));
    expect(q.get('lwr')).toBe('0');
    expect(q.get('perfGpu')).toBe('1');
    const s = decodeState(q);
    expect(s.seed).toBe('42');
    expect(mergeParams(defaults, s.params)).toEqual(params);
    expect(s.cam).toEqual({ x: 1.5, y: 2, z: -3, pitch: -0.2, yaw: 0.7 });
    expect(s.viewDistanceM).toBe(2000);
  });

  it('distance to a chunk square is 0 inside and Euclidean outside', () => {
    expect(distToChunk(10, 10, 0, 0, 0, 256)).toBe(0);
    expect(distToChunk(-3, -4, 0, 0, 0, 256)).toBe(5);
    expect(distToChunk(300, 10, 0, 0, 0, 256)).toBe(44);
  });
});
