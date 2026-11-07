import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { decodeChunk, getBit } from '../../../TERRA/web/src/bundle/chunk-codec';
import { cellHeight } from '../../../TERRA/web/src/render/cell-triangles';
import { defaultParams, MoveMode, newResult, newState, step } from '../src/index';
import { fileBuffer, GOLDEN, loadFixture } from './golden';

describe('heading convention (README §2, 3-4-5)', () => {
  const cases = [
    [1, 0, 0.6, -0.8],
    [0, 1, 0.8, 0.6],
    [0, -1, -0.8, -0.6],
  ] as const;
  for (const [fwd, str, ex, ez] of cases) {
    it(`forward ${fwd} strafe ${str}`, async () => {
      const w = await loadFixture('synthetic');
      const hit = { y: 0, nx: 0, ny: 0, nz: 0 };
      w.groundAt(200, 100, hit);
      const s = newState();
      s.x = 200;
      s.y = Math.fround(hit.y);
      s.z = 100;
      s.mode = MoveMode.Ground;
      const r = newResult();
      const input = { forward: fwd, strafe: str, buttons: 0, fx: Math.fround(0.6), fz: Math.fround(-0.8) };
      for (let k = 0; k < 30; k++) step(w, defaultParams(), s, input, r);
      const dx = s.x - 200;
      const dz = s.z - 100;
      const l = Math.hypot(dx, dz);
      expect(Math.abs(dx / l - ex)).toBeLessThan(1e-4);
      expect(Math.abs(dz / l - ez)).toBeLessThan(1e-4);
    });
  }
});

describe('sampler = TERRA collision triangles (M1 AC, <= 1 mm)', () => {
  it('terra-hills: 100 000 points', async () => {
    const dir = join(GOLDEN, 'fixtures', 'terra-hills');
    const w = await loadFixture('terra-hills');
    const chunks = (JSON.parse(readFileSync(join(dir, 'fixture.json'), 'utf8')) as { chunks: string[] }).chunks;
    const hit = { y: 0, nx: 0, ny: 0, nz: 0 };
    let worst = 0;
    let checked = 0;
    let seed = 12345;
    const rnd = (): number => (seed = (Math.imul(seed, 1103515245) + 12345) >>> 0) / 4294967296;
    for (const name of chunks) {
      const c = decodeChunk(fileBuffer(join(dir, name + '.bin')));
      const P = c.cells + 1;
      for (let k = 0; k < 25000; k++) {
        const li = Math.floor(rnd() * c.cells);
        const lj = Math.floor(rnd() * c.cells);
        const u = rnd();
        const v = rnd();
        const p = lj * P + li;
        const ref = cellHeight(c.heights[p]!, c.heights[p + 1]!, c.heights[p + P]!, c.heights[p + P + 1]!, getBit(c.diagonal, lj * c.cells + li), u, v);
        if (!w.groundAt(c.originX + (li + u) * c.spacing, c.originZ + (lj + v) * c.spacing, hit)) continue;
        worst = Math.max(worst, Math.abs(hit.y - ref));
        checked++;
      }
    }
    expect(checked).toBeGreaterThan(99000);
    expect(worst).toBeLessThanOrEqual(0.001);
  });
});
