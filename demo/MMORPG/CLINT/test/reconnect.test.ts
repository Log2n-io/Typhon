// Reconnect (design §5, open item 1): a new session restarts the seq counter; HeroLoop.rebind voids the history and
// prediction is exact again on the new session (fake loopback stands in for the shard, same rules).
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { MoveButtons, type MotorWorld, type MoveInput, newResult, newState, step, defaultParams } from '@mmorpg/motor';
import { type FixtureJson, loadFixture } from '@mmorpg/motor/sources';
import { beforeAll, describe, expect, it } from 'vitest';
import { FakeNetClient } from '../src/net/fake-net';
import { HeroLoop } from '../src/sim/hero-loop';
import type { MotorRing } from '../src/world/motor-ring';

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

function grounded(x: number) {
  const s = newState();
  s.x = x;
  const r = newResult();
  for (let i = 0; i < 60; i++) step(w, defaultParams(), s, { forward: 0, strafe: 0, buttons: 0, fx: 0, fz: -1 }, r);
  return s;
}

describe('HeroLoop.rebind', () => {
  it('voids the history on a new session: exact again, no snap, from seq 0', () => {
    const ring = { world: w, update() {}, ready: () => true, groundAt: () => NaN } as unknown as MotorRing;
    const ground = (x: number, z: number) => {
      const h = { y: 0, nx: 0, ny: 1, nz: 0 };
      return w.groundAt(x, z, h) ? h.y : NaN;
    };
    let t = 0;
    const input = (): MoveInput => ({ forward: 1, strafe: 0, buttons: ++t % 40 === 0 ? MoveButtons.Jump : 0, fx: 0, fz: -1 });
    const a = new FakeNetClient(w, grounded(700), ground, { bots: 0, lagTicks: 2, lossPct: 0, toleranceM: 0.2 });
    const loop = new HeroLoop(ring, a, grounded(700), 0, input);
    let now = 0;
    for (let i = 0; i < 300; i++) loop.frame((now += 1000 / 60));
    const first = { ...loop.predictor.stats };
    expect(first.corrected).toBe(0);
    // Session lost: a new client whose seq restarts at 1 and whose spawn is elsewhere.
    const spawn = grounded(900);
    const b = new FakeNetClient(w, spawn, ground, { bots: 0, lagTicks: 2, lossPct: 0, toleranceM: 0.2 });
    loop.rebind(b, spawn);
    expect(loop.predictor.seq).toBe(0);
    for (let i = 0; i < 300; i++) loop.frame((now += 1000 / 60));
    const s = loop.predictor.stats;
    expect(s.corrected).toBe(first.corrected);
    expect(s.snap).toBe(first.snap);
    expect(s.match).toBeGreaterThan(first.match + 100);
    expect(loop.predictor.state.x).toBeGreaterThan(899); // continues from the new spawn, not the old path
  });
});
