import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { defaultParams, MoveButtons, type MotorWorld, type MoveInput, newResult, newState, step } from '@mmorpg/motor';
import { type FixtureJson, loadFixture } from '@mmorpg/motor/sources';
import { beforeAll, describe, expect, it } from 'vitest';
import { OfflineShard } from '../src/net/offline';
import { Predictor } from '../src/sim/predictor';

const FIXTURES = fileURLToPath(new URL('../../MOTOR/golden/fixtures/', import.meta.url));
let w: MotorWorld;
beforeAll(async () => {
  const dir = join(FIXTURES, 'terra-hills');
  const json = JSON.parse(readFileSync(join(dir, 'fixture.json'), 'utf8')) as FixtureJson;
  w = await loadFixture(json, async (f) => {
    const b = readFileSync(join(dir, f));
    return b.buffer.slice(b.byteOffset, b.byteOffset + b.byteLength) as ArrayBuffer;
  });
});

function inputAt(t: number): MoveInput {
  return { forward: 1, strafe: 0, buttons: t % 50 === 0 ? MoveButtons.Jump : 0, fx: 0, fz: -1 };
}

/** Seeded LCG for the loss draw. */
function rng(seed: number) {
  let s = seed >>> 0;
  return () => ((s = (Math.imul(s, 1664525) + 1013904223) >>> 0) / 2 ** 32);
}

describe('OfflineShard + Predictor', () => {
  it.each([[0, 0], [3, 0], [3, 10], [6, 30]])('lag %i ticks, %i%% late: corrections only after server repeats', (lag, loss) => {
    const s0 = newState();
    s0.x = 768;
    const r = newResult();
    for (let i = 0; i < 60; i++) step(w, defaultParams(), s0, { forward: 0, strafe: 0, buttons: 0, fx: 0, fz: -1 }, r);
    const pr = new Predictor(w, defaultParams(), s0);
    pr.reset(s0, 0);
    const sh = new OfflineShard(w, s0, 0, lag, loss, defaultParams(), rng(7));
    for (let t = 1; t <= 600; t++) {
      const inp = inputAt(t);
      sh.send(pr.predict(inp), inp);
      sh.tick();
      sh.receive((m) => pr.reconcile(m.ackSeq, m.state));
    }
    if (loss === 0) expect(pr.stats.corrected).toBe(0); // rule 5: no login correction at any lag
    expect(pr.stats.corrected).toBeLessThanOrEqual(sh.repeats);
    expect(pr.stats.snap).toBe(0);
  });
});
