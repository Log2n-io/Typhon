import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { overlap, supportAt, type SupportOut } from '../src/query';
import { defaultParams } from '../src/types';
import type { MotorWorld } from '../src/world';
import { GOLDEN, loadFixture } from './golden';

interface Path {
  fixture: string;
  x0: number;
  z0: number;
  x1: number;
  z1: number;
  hint: number;
  n: number;
  expect: [number, number][];
}

describe('supportAt (golden/support.json, written by C# SupportTests)', () => {
  it('TS = C# bit for bit along every path, hint chained', async () => {
    const g = JSON.parse(readFileSync(join(GOLDEN, 'support.json'), 'utf8')) as { paths: Path[] };
    const p = defaultParams();
    const worlds = new Map<string, MotorWorld>();
    const bits = new DataView(new ArrayBuffer(4));
    for (const q of g.paths) {
      let w = worlds.get(q.fixture);
      if (!w) worlds.set(q.fixture, (w = await loadFixture(q.fixture)));
      const out: SupportOut = { y: Math.fround(q.hint), kind: 0 };
      for (let k = 0; k < q.n; k++) {
        const x = q.x0 + ((q.x1 - q.x0) * k) / (q.n - 1);
        const z = q.z0 + ((q.z1 - q.z0) * k) / (q.n - 1);
        supportAt(w, p, x, z, out.y, out);
        bits.setFloat32(0, out.y, true);
        expect([out.kind, bits.getInt32(0, true)], `${q.fixture} point ${k}`).toEqual(q.expect[k]);
      }
    }
  });

  it('overlap = C# probes (golden/support.json overlap)', async () => {
    const g = JSON.parse(readFileSync(join(GOLDEN, 'support.json'), 'utf8')) as { overlap: [number, number, number, number][] };
    const w = await loadFixture('kit');
    const p = defaultParams();
    for (const [x, y, z, d] of g.overlap) expect(overlap(w, p, x, y, z), `${x},${z}`).toBe(d);
  });
});
