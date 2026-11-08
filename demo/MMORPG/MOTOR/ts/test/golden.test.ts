// Golden vectors: byte-identical with the C# suite (D8). C# writes them; this suite only asserts.
import { readdirSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { GOLDEN, loadVectorWorld, readVector, run } from './golden';

const names = readdirSync(join(GOLDEN, 'vectors'))
  .filter((f) => f.endsWith('.json'))
  .map((f) => f.slice(0, -5))
  .sort();

describe('golden vectors (C# = TS)', () => {
  for (const name of names) {
    it(name, async () => {
      const v = readVector(name);
      expect(v.sha256, `${name}: no sha256 (run the C# suite with MOTOR_GOLDEN_WRITE=1)`).toBeTruthy();
      const world = await loadVectorWorld(v);
      const { sha, checkpoints } = run(v, world);
      for (const k of Object.keys(v.checkpoints!).sort((a, b) => Number(a) - Number(b))) {
        expect(checkpoints[k], `${name}: first diverging checkpoint at step ${k}`).toBe(v.checkpoints![k]);
      }
      expect(sha).toBe(v.sha256);
    });
  }
});
