import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { InputQueue } from '../src/inputqueue';
import { GOLDEN } from './golden';

interface Rule {
  ticks: number;
  events: { tick: number; push?: number[]; reset?: boolean }[];
  expect: { steps: number[]; depth: number }[];
  totals: { repeats: number; dropped: number };
}

describe('input rule (golden/input-rule.json, written by C# EcsTests)', () => {
  it('TS InputQueue = C# InputQueues tick by tick', () => {
    const g = JSON.parse(readFileSync(join(GOLDEN, 'input-rule.json'), 'utf8')) as Rule;
    const q = new InputQueue();
    let repeats = 0;
    let dropped = 0;
    for (let t = 0; t < g.ticks; t++) {
      for (const e of g.events) {
        if (e.tick !== t) continue;
        if (e.reset) q.reset();
        for (const s of e.push ?? []) if (q.push({ forward: 1, strafe: 0, buttons: 0, fx: s, fz: 0 })) dropped++;
      }
      const steps: number[] = [];
      const n = q.stepsThisTick();
      for (let k = 0; k < n; k++) {
        const { cmd, repeated } = q.pop();
        if (repeated) repeats++;
        steps.push(repeated ? -cmd!.fx : cmd!.fx);
      }
      expect({ steps, depth: q.depth }, `tick ${t}`).toEqual(g.expect[t]);
    }
    expect({ repeats, dropped }).toEqual(g.totals);
  });
});
