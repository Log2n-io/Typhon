import { describe, expect, it } from 'vitest';
import { VatPlayer, VAT_FADE, type VatClip, type VatSample } from '../../src/core/vat-player';

const clip = (base: number, frames: number, duration: number, loop: boolean): VatClip => ({ base, frames, duration, loop });
const clips = { idle: clip(0, 30, 1, true), walk: clip(30, 30, 1, true), run: clip(60, 24, 0.8, true), hit: clip(84, 15, 0.5, false), death: clip(99, 30, 1, false) };
const s = (): VatSample => ({ rowA0: 0, rowA1: 0, tA: 0, rowB0: 0, rowB1: 0, tB: 0, wB: 0, rowH0: -1, rowH1: -1, tH: 0, wH: 0 });

describe('VatPlayer', () => {
  it('starts at the promoted phase and loops with wrap-around rows', () => {
    const p = new VatPlayer(clips, 1.5, 4);
    p.start(1.5, 0.5);
    const o = s();
    p.update(0, 1.5, o);
    expect(o.rowA0).toBe(30 + 15);
    p.update(0.49, 1.5, o); // phase ≈ 0.99 → last frame blends into the first
    expect(o.rowA0).toBe(30 + 29);
    expect(o.rowA1).toBe(30);
  });

  it('crossfades walk → run, keeping the phase, and drops B after the fade', () => {
    const p = new VatPlayer(clips, 1.5, 4);
    p.start(1.5, 0.25);
    const o = s();
    p.update(0, 4, o); // switch to run
    expect(o.rowA0).toBe(60 + 6); // 0.25 × 24
    expect(o.wB).toBeCloseTo(1, 5);
    expect(o.rowB0).toBeGreaterThanOrEqual(30);
    p.update(VAT_FADE + 0.01, 4, o);
    expect(o.wB).toBe(0);
  });

  it('plays a hit once then returns to locomotion; death holds its last frame', () => {
    const p = new VatPlayer(clips, 1.5, 4);
    p.start(1.5, 0);
    const o = s();
    p.event('hit');
    p.update(0.1, 1.5, o);
    expect(o.rowA0).toBeGreaterThanOrEqual(84);
    p.update(0.5, 1.5, o);
    p.update(0.01, 1.5, o);
    expect(o.rowA0).toBeGreaterThanOrEqual(30);
    expect(o.rowA0).toBeLessThan(60);
    p.event('death'); // not a contract event: ignored
    expect(p.dead).toBe(false);
    p.event('die');
    p.update(5, 1.5, o);
    expect(o.rowA0).toBe(99 + 29);
    expect(o.rowA1).toBe(99 + 29);
    expect(p.dead).toBe(true);
    p.event('hit'); // ignored while dead
    p.update(0.1, 1.5, o);
    expect(o.rowA0).toBe(99 + 29);
    p.event('revive');
    expect(p.dead).toBe(false);
    p.update(VAT_FADE + 0.01, 1.5, o);
    expect(o.rowA0).toBeGreaterThanOrEqual(30); // walking again
    expect(o.rowA0).toBeLessThan(60);
  });

  it('one-shots index frames over n - 1 intervals (frame n - 1 is baked at the end), loops over n', () => {
    const p = new VatPlayer(clips, 1.5, 4);
    p.start(1.5, 0);
    const o = s();
    p.event('hit'); // 15 frames over 0.5 s: t = 0.25 s is frame 7.0 exactly
    p.update(0.25, 1.5, o);
    expect(o.rowA0).toBe(84 + 7);
    expect(o.tA).toBeCloseTo(0, 5);
    p.update(0.24, 1.5, o); // 0.49 s: not yet on the last frame
    expect(o.rowA0).toBe(84 + 13);
  });

  it('option (b): a hit plays additively, the base clip keeps going, with a fade in and out', () => {
    const withAdd = { ...clips, hitAdd: clip(200, 15, 0.5, false) };
    const p = new VatPlayer(withAdd, 1.5, 4, true);
    p.start(1.5, 0);
    const o = s();
    p.update(0.1, 1.5, o);
    const baseRow = o.rowA0;
    p.event('hit');
    p.update(0.025, 1.5, o);
    expect(o.rowA0).toBeGreaterThanOrEqual(30); // still walking
    expect(o.rowA0).toBeLessThan(60);
    expect(o.rowA0).toBeGreaterThanOrEqual(baseRow);
    expect(o.rowH0).toBeGreaterThanOrEqual(200);
    expect(o.wH).toBeGreaterThan(0);
    expect(o.wH).toBeLessThan(1); // fading in
    p.update(0.2, 1.5, o);
    expect(o.wH).toBeCloseTo(1, 5);
    p.update(0.3, 1.5, o); // past the end
    expect(o.wH).toBe(0);
  });
});
