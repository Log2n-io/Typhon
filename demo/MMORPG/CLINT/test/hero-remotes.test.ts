// HeroLoop send-then-predict (review M4 #4, #6) and RemoteDriver's dense columns (allocation fix), on fakes.
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { defaultParams, type MotorWorld, type MoveInput, newResult, newState, step } from '@mmorpg/motor';
import { type FixtureJson, loadFixture } from '@mmorpg/motor/sources';
import type { CharacterLayer } from '@mmorpg/avatr';
import { beforeAll, describe, expect, it } from 'vitest';
import { RemoteDriver } from '../src/actors/remotes';
import type { NetClient, RemoteSample } from '../src/net/net-client';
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

/** A NetClient stub: accepts sends while `up`, records what was sent. */
function stubNet() {
  const sent: number[] = [];
  const entered: number[] = [];
  const left: number[] = [];
  const net = {
    up: true,
    sent,
    entered,
    left,
    login: { entityId: 0, serverTick: 0, tickRate: 30, motorParams: defaultParams(), bundleId: '', build: '', catalogue: 0 },
    sendMove: (seq: number) => (net.up ? (sent.push(seq), true) : false),
    onSelf: () => {},
    pump: () => {},
    remotes: {
      entered,
      left,
      info: (id: number) => ({ id, kind: 1, name: '', appearanceSeed: id }),
      sample: (id: number, _t: number, _h: unknown, out: RemoteSample) => {
        out.x = id;
        out.y = 0;
        out.z = 0;
        out.vx = out.vy = out.vz = out.heading = out.mode = 0;
        return true;
      },
      ids: () => [],
    },
    ackChanges: () => {
      entered.length = 0;
      left.length = 0;
    },
    serverTickAt: () => 100,
    renderTickAt: () => 98,
    rttMs: 0,
    stats: { bytesIn: 0, bytesOut: 0, segmentsIn: 0 },
    onCorrection: null,
    close: () => {},
  };
  return net;
}

describe('HeroLoop: send first, predict only what was sent', () => {
  it('a refused / disconnected tick is neither predicted nor numbered; prediction resumes with contiguous seqs', () => {
    const ring = { world: w, update() {}, ready: () => true } as unknown as MotorRing;
    const s0 = newState();
    s0.x = 768;
    const r = newResult();
    for (let i = 0; i < 60; i++) step(w, defaultParams(), s0, { forward: 0, strafe: 0, buttons: 0, fx: 0, fz: -1 }, r);
    const net = stubNet();
    const input = (): MoveInput => ({ forward: 1, strafe: 0, buttons: 0, fx: 0, fz: -1 });
    const loop = new HeroLoop(ring, net as unknown as NetClient, s0, 0, input);
    let now = 0;
    for (let i = 0; i < 30; i++) loop.frame((now += 1000 / 60));
    const before = loop.predictor.seq;
    const z = loop.predictor.state.z;
    net.up = false;
    for (let i = 0; i < 60; i++) loop.frame((now += 1000 / 60));
    expect(loop.predictor.seq).toBe(before); // nothing predicted while down: the hero does not walk on alone
    expect(loop.predictor.state.z).toBe(z);
    expect(loop.stats.pausedTicks).toBeGreaterThan(20);
    net.up = true;
    for (let i = 0; i < 30; i++) loop.frame((now += 1000 / 60));
    expect(net.sent).toEqual(Array.from({ length: net.sent.length }, (_, i) => i + 1)); // contiguous: wire = history
    expect(loop.predictor.seq).toBe(net.sent.length);
  });
});

describe('RemoteDriver dense columns', () => {
  it('enter / leave keep the columns dense (swap-remove); every live remote is driven once per frame', () => {
    const net = stubNet();
    const added: number[] = [];
    const removed: number[] = [];
    const setCalls = new Map<number, number>();
    const layer = {
      appearance: () => ({ model: 'm', colours: null }),
      add: (id: number) => added.push(id),
      remove: (id: number) => removed.push(id),
      set: (id: number, x: number) => setCalls.set(id, x),
    } as unknown as CharacterLayer;
    const d = new RemoteDriver(net as unknown as NetClient, layer, () => 0);
    for (let id = 1; id <= 300; id++) net.entered.push(id); // beyond the initial 256 capacity: grows
    d.sync();
    expect(d.stats.alive).toBe(300);
    net.left.push(1, 150, 300);
    d.sync();
    expect(removed).toEqual([1, 150, 300]);
    expect(d.stats.alive).toBe(297);
    d.frame(0);
    expect(setCalls.size).toBe(297);
    expect(setCalls.has(150)).toBe(false);
    expect(setCalls.get(299)).toBe(299); // the moved entry kept its identity
  });
});
