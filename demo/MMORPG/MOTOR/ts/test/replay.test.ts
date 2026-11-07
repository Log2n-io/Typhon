// D8 replay (twin of Mmorpg.Motor.Tests/ReplayTests.cs): the same inputs from any snapshot reproduce the same states.
import { describe, expect, it } from 'vitest';
import { step } from '../src/motor';
import { defaultParams, MoverFlags, newResult, type MoverState } from '../src/types';
import { doorBits, loadFixture, readVector, record, start } from './golden';

describe('replay from any snapshot (D8)', () => {
  for (const name of ['walk', 'stair', 'lake', 'mounted-kit', 'hole']) {
    it(name, async () => {
      const v = readVector(name);
      const world = await loadFixture(v.fixture);
      const p = defaultParams();
      if (v.runForward) p.runForward = v.runForward;
      const doors = doorBits(v.doorsOpen);
      const st = start(world, v);
      const { inputs, states } = record(v, world);
      const r = newResult();
      let checked = 0;
      for (let k = 0; k < v.steps; k += 997) {
        const s: MoverState = { ...states[k]! };
        for (let n = k + 1; n <= Math.min(v.steps, k + 2000); n++) {
          step(world, p, s, inputs[n]!, r, doors);
          if ((s.flags & MoverFlags.Fell) !== 0) Object.assign(s, st);
          if (JSON.stringify(s) !== JSON.stringify(states[n])) throw new Error(`${name}: replay from ${k} diverged at ${n}`);
          checked++;
        }
      }
      expect(checked).toBeGreaterThan(10000);
    });
  }
});
