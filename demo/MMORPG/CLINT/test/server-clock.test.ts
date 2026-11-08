import { describe, expect, it } from 'vitest';
import { ServerClock } from '../src/sim/server-clock';

const PERIOD = 1000 / 30;

/** Seeded LCG. */
function rng(seed: number) {
  let s = seed >>> 0;
  return () => ((s = (Math.imul(s, 1664525) + 1013904223) >>> 0) / 2 ** 32);
}

describe('ServerClock (smooth render tick under arrival jitter)', () => {
  it('per-frame advance stays near 0.5 tick at 60 fps with 0–25 ms arrival jitter; never backwards', () => {
    const c = new ServerClock(PERIOD);
    const r = rng(3);
    let nextTick = 0;
    let last = NaN;
    let minD = Infinity;
    let maxD = -Infinity;
    for (let f = 0; f < 60 * 20; f++) {
      const now = f * (1000 / 60);
      // Server ticks at exact 33.3 ms; each arrives 20 ms + up to 25 ms jitter later.
      while (nextTick * PERIOD + 20 + 25 * r() <= now) c.onTick(nextTick++, now);
      const t = c.at(now);
      if (f > 120 && !Number.isNaN(last)) {
        minD = Math.min(minD, t - last);
        maxD = Math.max(maxD, t - last);
      }
      last = t;
    }
    expect(minD).toBeGreaterThan(0.4);
    expect(maxD).toBeLessThan(0.6);
  });

  it('tracks the server: a late model catches up, a pause (> 4 ticks) re-anchors at once', () => {
    const c = new ServerClock(PERIOD);
    c.onTick(100, 0);
    for (let i = 1; i <= 60; i++) c.onTick(100 + i + 1, i * PERIOD); // server 1 tick ahead of our model
    expect(c.at(60 * PERIOD)).toBeGreaterThan(100 + 60 + 0.9);
    c.onTick(500, 61 * PERIOD); // long stall then a jump
    expect(c.at(61 * PERIOD)).toBe(500);
    expect(c.snaps).toBe(1);
  });

  it('is NaN before the first message', () => {
    expect(Number.isNaN(new ServerClock(PERIOD).at(0))).toBe(true);
  });
});
