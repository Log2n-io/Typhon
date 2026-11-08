// Prediction + reconciliation (design §5) against MOTOR's real TS twin on a real TERRA fixture. The "server" here is a
// second MOTOR instance fed the same inputs, as SHARD will be (same bytes ⇒ same states).
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { defaultParams, MoveButtons, type MotorWorld, type MoveInput, type MoverState, newResult, newState, step } from '@mmorpg/motor';
import { type FixtureJson, loadFixture } from '@mmorpg/motor/sources';
import { beforeAll, describe, expect, it } from 'vitest';
import { Predictor, ReconcileKind } from '../src/sim/predictor';
import { ErrorSmoother } from '../src/sim/smoother';

const FIXTURES = fileURLToPath(new URL('../../MOTOR/golden/fixtures/', import.meta.url));

async function world(name: string): Promise<MotorWorld> {
  const dir = join(FIXTURES, name);
  const json = JSON.parse(readFileSync(join(dir, 'fixture.json'), 'utf8')) as FixtureJson;
  return loadFixture(json, async (f) => {
    const b = readFileSync(join(dir, f));
    return b.buffer.slice(b.byteOffset, b.byteOffset + b.byteLength) as ArrayBuffer;
  });
}

/** A deterministic walk: changes direction every 40 ticks, jumps every 97, with float32 facings. */
function inputAt(t: number): MoveInput {
  const phase = Math.floor(t / 40) % 4;
  const a = (t % 360) * (Math.PI / 180) * 3;
  return {
    forward: phase === 3 ? -1 : 1,
    strafe: phase === 1 ? 1 : phase === 2 ? -1 : 0,
    buttons: t % 97 === 0 ? MoveButtons.Jump : 0,
    fx: Math.fround(-Math.sin(a)),
    fz: Math.fround(-Math.cos(a)),
  };
}

function spawn(w: MotorWorld): MoverState {
  const s = newState();
  s.x = 768;
  s.z = 0;
  const p = defaultParams();
  const r = newResult();
  // Let it fall onto the ground so ticks start grounded (both sides do the same).
  for (let i = 0; i < 60; i++) step(w, p, s, { forward: 0, strafe: 0, buttons: 0, fx: 0, fz: -1 }, r);
  return s;
}

/** Fake server: one MOTOR step per input, in seq order (§6 rule), optionally starving (repeats the last input). */
class FakeServer {
  readonly state: MoverState;
  private readonly r = newResult();
  private last: MoveInput = { forward: 0, strafe: 0, buttons: 0, fx: 0, fz: -1 };
  seq: number;
  constructor(private readonly w: MotorWorld, s: MoverState, seq: number) {
    this.state = { ...s };
    this.seq = seq;
  }
  apply(input: MoveInput | null): void {
    if (input) {
      this.last = input;
      this.seq++;
    }
    step(this.w, defaultParams(), this.state, this.last, this.r);
  }
}

let hills: MotorWorld;
beforeAll(async () => {
  hills = await world('terra-hills');
});

describe('Predictor (D8 prediction / reconciliation)', () => {
  it('matches the server bit for bit on a clean link, at any latency (AC 3.2: 0 corrections)', () => {
    for (const lag of [0, 1, 3, 9]) {
      const s0 = spawn(hills);
      const pr = new Predictor(hills, defaultParams(), s0);
      pr.reset(s0, 100);
      const sv = new FakeServer(hills, s0, 100);
      const wire: MoveInput[] = [];
      for (let t = 1; t <= 2000; t++) {
        const inp = inputAt(t);
        pr.predict(inp);
        wire.push(inp);
        if (wire.length > lag) {
          sv.apply(wire.shift()!);
          pr.reconcile(sv.seq, sv.state);
        }
      }
      expect(pr.stats.corrected, `lag ${lag}`).toBe(0);
      expect(pr.stats.snap).toBe(0);
      expect(pr.stats.match).toBe(2000 - lag);
    }
  });

  it('corrects a starved server tick by replay and converges to the server state', () => {
    const s0 = spawn(hills);
    const pr = new Predictor(hills, defaultParams(), s0);
    pr.reset(s0, 0);
    const sv = new FakeServer(hills, s0, 0);
    const wire: MoveInput[] = [];
    const lag = 3;
    for (let t = 1; t <= 600; t++) {
      pr.predict(inputAt(t));
      wire.push(inputAt(t));
      if (t === 300) {
        sv.apply(null); // the input is late: the server repeats the last one (rule 2), an extra step we did not predict
        pr.reconcile(sv.seq, sv.state);
      }
      if (wire.length > lag) {
        sv.apply(wire.shift()!);
        pr.reconcile(sv.seq, sv.state);
      }
    }
    expect(pr.stats.corrected).toBeGreaterThan(0);
    // After the corrections, the prediction for the last acknowledged seq equals the server exactly.
    const out = newState();
    expect(pr.predictedAt(sv.seq, out)).toBe(true);
    expect(out).toEqual(sv.state);
    expect(pr.stats.replayMax).toBeLessThanOrEqual(lag + 1);
  });

  it('snaps (adopts the server state) beyond maxReplay unacknowledged inputs', () => {
    const s0 = spawn(hills);
    const pr = new Predictor(hills, defaultParams(), s0, 128, 8);
    pr.reset(s0, 0);
    for (let t = 1; t <= 20; t++) pr.predict(inputAt(t));
    const server = { ...s0, x: s0.x + 1 };
    const r = pr.reconcile(2, server);
    expect(r.kind).toBe(ReconcileKind.Snap);
    expect(pr.state).toEqual(server);
    expect(pr.seq).toBe(2);
  });

  it('ignores a stale (already handled) ack', () => {
    const s0 = spawn(hills);
    const pr = new Predictor(hills, defaultParams(), s0);
    pr.reset(s0, 0);
    for (let t = 1; t <= 5; t++) pr.predict(inputAt(t));
    const out = newState();
    pr.predictedAt(3, out);
    expect(pr.reconcile(3, out).kind).toBe(ReconcileKind.Match);
    expect(pr.reconcile(2, out).kind).toBe(ReconcileKind.Stale);
  });

  it('a 1-ULP difference in one field is a correction (bitwise compare, not tolerance)', () => {
    const s0 = spawn(hills);
    const pr = new Predictor(hills, defaultParams(), s0);
    pr.reset(s0, 0);
    pr.predict(inputAt(1));
    const out = newState();
    pr.predictedAt(1, out);
    const f = new Float32Array([out.vy]);
    new Uint32Array(f.buffer)[0]! ^= 1;
    out.vy = f[0]!;
    expect(pr.reconcile(1, out).kind).toBe(ReconcileKind.Corrected);
  });
});

describe('ErrorSmoother', () => {
  it('decays a correction and snaps above the threshold', () => {
    const e = new ErrorSmoother(0.1, 2);
    expect(e.add(0.5, 0, 0)).toBe(true);
    e.decay(0.1);
    expect(e.x).toBeCloseTo(0.5 * Math.exp(-1), 6);
    expect(e.add(3, 0, 0)).toBe(false);
    expect(e.x).toBe(0);
  });
});
