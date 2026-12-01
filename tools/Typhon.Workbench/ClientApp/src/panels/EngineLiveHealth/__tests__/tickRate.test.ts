import { describe, expect, it } from 'vitest';
import { heldUsInWindow, tickRateHz } from '../tickRate';

describe('tick rate with held time excluded (tick control, AC 3.7)', () => {
  it('30 s held in a 60 s window: the rate is the base rate, not half of it', () => {
    // 60 Hz for 30 s = 1 800 ticks, then a 30 s hold before the tick that ends the window.
    const windowStartUs = 0;
    const windowEndUs = 60_000_000;
    const summaries = [{ startUs: 60_000_000, heldBeforeUs: 30_000_000 }];
    const held = heldUsInWindow(summaries, windowStartUs, windowEndUs);
    expect(held).toBe(30_000_000);
    const rate = tickRateHz(1_800, windowStartUs, windowEndUs, held);
    expect(Math.abs(rate - 60) / 60).toBeLessThan(0.05);
    // Without the exclusion it would read 30 Hz — the regression this guards.
    expect(tickRateHz(1_800, windowStartUs, windowEndUs, 0)).toBeCloseTo(30);
  });

  it('clips a hold that began before the window', () => {
    // Held from 5 s to 20 s; the window starts at 10 s, so only 10 s of it counts.
    expect(heldUsInWindow([{ startUs: '20000000', heldBeforeUs: '15000000' }], 10_000_000, 70_000_000)).toBe(
      10_000_000,
    );
  });

  it('ignores ticks that did not follow a hold and holds outside the window', () => {
    const summaries = [
      { startUs: 1_000, heldBeforeUs: 0 },
      { startUs: 2_000 },
      { startUs: 500_000, heldBeforeUs: 100_000 }, // held 400 000 → 500 000, after the window
    ];
    expect(heldUsInWindow(summaries, 0, 300_000)).toBe(0);
  });

  it('a window spent entirely held reports 0, never a division by zero', () => {
    expect(tickRateHz(0, 0, 1_000_000, 1_000_000)).toBe(0);
  });
});
