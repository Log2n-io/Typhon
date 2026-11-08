import { describe, expect, it } from 'vitest';
import { RemoteBlend } from '../src/sim/remote-blend';

const DT = 1 / 60;

describe('RemoteBlend (no micro-teleports at segment breaks)', () => {
  it('a continuous stream passes through untouched', () => {
    const b = new RemoteBlend();
    for (let i = 0; i < 120; i++) {
      const x = i * DT * 6; // 6 m/s
      const o = b.apply(0, x, 0, 0, 6, 0, 0, DT);
      expect(o.x).toBeCloseTo(x, 9);
    }
    expect(b.blended).toBe(0);
  });

  it('a 0.5 m segment break is blended: no frame moves more than a frame of travel + a fraction of the break', () => {
    const b = new RemoteBlend();
    let x = 0;
    let prev = 0;
    let maxStep = 0;
    for (let i = 0; i < 240; i++) {
      x += 6 * DT;
      const raw = i >= 60 ? x + 0.5 : x; // the new segment says the body was 0.5 m further on
      const o = b.apply(0, raw, 0, 0, 6, 0, 0, DT);
      if (i > 0) maxStep = Math.max(maxStep, o.x - prev);
      prev = o.x;
    }
    expect(b.blended).toBe(1);
    expect(maxStep).toBeLessThan(6 * DT + 0.06); // a snap would be 0.1 + 0.5
    expect(prev).toBeCloseTo(x + 0.5, 3); // converged onto the new path
  });

  it('a 5 m far-band correction glides: no frame moves more than ~0.15 m beyond its own travel', () => {
    const b = new RemoteBlend();
    let x = 0;
    let prev = 0;
    let maxStep = 0;
    for (let i = 0; i < 600; i++) {
      x += 6 * DT;
      const o = b.apply(0, i >= 60 ? x + 5 : x, 0, 0, 6, 0, 0, DT);
      if (i > 0) maxStep = Math.max(maxStep, o.x - prev);
      prev = o.x;
    }
    expect(maxStep).toBeLessThan(6 * DT + 0.15);
    expect(prev).toBeCloseTo(x + 5, 2);
  });

  it('a jump beyond 6 m (teleport, respawn) is applied at once', () => {
    const b = new RemoteBlend();
    b.apply(0, 0, 0, 0, 0, 0, 0, DT);
    const o = b.apply(0, 20, 0, 0, 0, 0, 0, DT);
    expect(o.x).toBe(20);
    expect(b.snapped).toBe(1);
  });

  it('reset forgets a reused index; move carries state for swap-remove', () => {
    const b = new RemoteBlend();
    b.apply(3, 0, 0, 0, 0, 0, 0, DT);
    b.apply(3, 1, 0, 0, 0, 0, 0, DT); // 1 m break: offset carried
    b.move(3, 0);
    const o = b.apply(0, 1, 0, 0, 0, 0, 0, DT);
    expect(o.x).toBeLessThan(1); // still blending after the move
    b.reset(0);
    expect(b.apply(0, 50, 0, 0, 0, 0, 0, DT).x).toBe(50);
  });
});
