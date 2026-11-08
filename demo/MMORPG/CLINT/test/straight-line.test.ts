// Straight-line remote (Loïc: "straight, constant-speed walking must be flawless"). End-to-end in miniature: a server body
// walks a straight line at 6 m/s; the shard's emit rule (velocity quantized to 2^-9 m/tick, a segment when the
// extrapolation would err by > 0.5 m, a 5 s heartbeat); network delay 40–65 ms jitter; a 60 Hz client rendering 6 ticks
// behind on RemoteTrack (newest-segment extrapolation) + RemoteBlend. Acceptance: per-frame displacement constant within
// a few mm, and the displayed body never far from the truth.
import { describe, expect, it } from 'vitest';
import type { RemoteSample } from '../src/net/net-client';
import { RemoteBlend } from '../src/sim/remote-blend';
import { RemoteTrack } from '../src/sim/remote-track';

const TICK_S = 1 / 30;
const Q = 2 ** -9; // engine velocity quantum, m per tick

function rng(seed: number) {
  let s = seed >>> 0;
  return () => ((s = (Math.imul(s, 1664525) + 1013904223) >>> 0) / 2 ** 32);
}

function run(speedMps: number, seconds: number) {
  const r = rng(11);
  const vTick = speedMps * TICK_S; // true m per tick (not on the quantum grid: drift happens)
  const truth = (tick: number) => tick * vTick;
  // Server: segments as the shard emits them.
  const arrivals: { at: number; t0: number; p0: number; v: number }[] = [];
  let seg = { t0: 0, p0: 0, v: Math.round(vTick / Q) * Q };
  arrivals.push({ at: 0, ...seg });
  const ticks = seconds * 30;
  for (let t = 1; t <= ticks; t++) {
    const err = Math.abs(seg.p0 + seg.v * (t - seg.t0) - truth(t));
    if (err > 0.5 || t - seg.t0 >= 150) {
      seg = { t0: t, p0: truth(t), v: Math.round(vTick / Q) * Q };
      arrivals.push({ at: t * TICK_S * 1000 + 40 + 25 * r(), ...seg });
    }
  }
  // Client: 60 Hz frames, render tick = server time − 6 ticks.
  const track = new RemoteTrack(TICK_S);
  const blend = new RemoteBlend();
  const s: RemoteSample = { x: 0, y: 0, z: 0, vx: 0, vy: 0, vz: 0, heading: 0, mode: 0, mounted: false };
  let next = 0;
  const steps: number[] = [];
  let maxErr = 0;
  let prev = NaN;
  for (let f = 0; f < seconds * 60; f++) {
    const now = f * (1000 / 60);
    while (next < arrivals.length && arrivals[next]!.at <= now) {
      const a = arrivals[next++]!;
      track.pushSegment(a.t0, a.p0, 0, 0, a.v / TICK_S, 0, 0, false);
    }
    const tick = now / (TICK_S * 1000) - 6;
    if (tick < 1 || !track.sample(tick, () => 0, s)) continue;
    const d = blend.apply(0, s.x, 0, s.z, s.vx, 0, s.vz, 1 / 60);
    if (!Number.isNaN(prev)) steps.push(d.x - prev);
    prev = d.x;
    maxErr = Math.max(maxErr, Math.abs(d.x - truth(tick)));
  }
  return { steps, maxErr, segments: arrivals.length };
}

describe('straight-line remote: flawless constant-speed walking', () => {
  it('per-frame displacement stays within 8 mm of the true 10 cm step; never further than the tolerance from the truth', () => {
    const { steps, maxErr, segments } = run(6, 30);
    expect(segments).toBeGreaterThan(5); // corrections did happen (heartbeats + drift)
    const ideal = 6 / 60;
    let worst = 0;
    for (const s of steps) worst = Math.max(worst, Math.abs(s - ideal));
    expect(worst).toBeLessThan(0.008);
    expect(maxErr).toBeLessThan(0.55);
  });

  it('without the blend, the same stream has visible per-frame jumps (the test catches the defect)', () => {
    const r = rng(11);
    void r;
    const track = new RemoteTrack(TICK_S);
    track.pushSegment(0, 0, 0, 0, 6, 0, 0, false);
    track.pushSegment(150, 150 * 0.2 + 0.15, 0, 0, 6, 0, 0, false); // a 0.15 m heartbeat correction
    const s: RemoteSample = { x: 0, y: 0, z: 0, vx: 0, vy: 0, vz: 0, heading: 0, mode: 0, mounted: false };
    track.sample(149.9, () => 0, s);
    const a = s.x;
    track.sample(150.1, () => 0, s);
    expect(s.x - a - 0.2 * 0.2).toBeGreaterThan(0.1); // raw: a 15 cm jump inside one frame
  });
});
