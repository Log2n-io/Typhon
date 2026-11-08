import { describe, expect, it } from 'vitest';
import type { RemoteSample } from '../src/net/net-client';
import { RemoteTrack } from '../src/sim/remote-track';

const out = (): RemoteSample => ({ x: 0, y: 0, z: 0, vx: 0, vy: 0, vz: 0, heading: 0, mode: 0, mounted: false });
const flat = () => 5;

describe('RemoteTrack (§4.3, #1616)', () => {
  it('evaluates the segment in force at a past tick', () => {
    const t = new RemoteTrack(0.1);
    t.pushSegment(10, 0, 1, 0, 1, 0, 0, false);
    t.pushSegment(20, 5, 1, 0, 0, 0, -2, false);
    const s = out();
    t.sample(15, flat, s);
    expect(s.x).toBeCloseTo(0.5);
    t.sample(25, flat, s);
    expect(s.x).toBe(5);
    expect(s.z).toBeCloseTo(-1);
  });

  it('a grounded segment takes its height from heightAt at the evaluated position', () => {
    const t = new RemoteTrack(0.1);
    t.pushSegment(0, 0, 0, 0, 10, 0, 0, true);
    const s = out();
    t.sample(3, (x) => x * 0.5, s); // x = 3 → slope height 1.5
    expect(s.x).toBeCloseTo(3);
    expect(s.y).toBeCloseTo(1.5);
  });

  it('airborne segments extrapolate y with their own velocity', () => {
    const t = new RemoteTrack(0.1);
    t.pushSegment(0, 0, 10, 0, 0, 2, 0, false);
    const s = out();
    t.sample(5, flat, s);
    expect(s.y).toBeCloseTo(11);
  });

  it('heading lerps along the shortest arc across ±π', () => {
    const t = new RemoteTrack(0.1);
    t.pushHeading(0, Math.PI - 0.1);
    t.pushHeading(10, -Math.PI + 0.1);
    const h = t.headingAt(5);
    expect(Math.abs(Math.abs(h) - Math.PI)).toBeLessThan(1e-9);
  });

  it('heading at a render tick older than the last two updates is found among all held entries (2-tick delay)', () => {
    const t = new RemoteTrack(0.1);
    for (let k = 0; k <= 5; k++) t.pushHeading(100 + k, k * 0.1); // one update per tick
    expect(t.headingAt(102.5)).toBeCloseTo(0.25, 9); // between entries 102 and 103, not clamped to 104
    expect(t.headingAt(90)).toBeCloseTo(0, 9); // older than all: the oldest held
    expect(t.lastHeading).toBeCloseTo(0.5, 9);
  });

  it('holds the oldest segment start before it, and reports no data when empty', () => {
    const t = new RemoteTrack(0.1);
    const s = out();
    expect(t.sample(0, flat, s)).toBe(false);
    t.pushSegment(10, 2, 0, 0, 1, 0, 0, false);
    t.sample(5, flat, s);
    expect(s.x).toBe(2);
  });
});
