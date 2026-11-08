import { describe, expect, it } from 'vitest';
import { facingOf, forwardOf, OrbitRig } from '../src/camera/orbit';
import { TickClock } from '../src/sim/clock';

describe('camera maths (D12, D16, MOTOR §2)', () => {
  it('yaw 0 looks North, and the facing matches MOTOR’s convention', () => {
    const f = forwardOf(0, 0, { x: 0, y: 0, z: 0 });
    expect(f.x).toBeCloseTo(0);
    expect(f.z).toBeCloseTo(-1);
    const m = { fx: 0, fz: 0 };
    facingOf(Math.PI / 2, m); // +90° counter-clockwise from North = West
    expect(m.fx).toBeCloseTo(-1);
    expect(m.fz).toBeCloseTo(0);
  });

  it('asymmetric 3-4-5: facing for the yaw of (0.6, −0.8) is (0.6, −0.8)', () => {
    const yaw = Math.atan2(-0.6, 0.8); // f = (−sin ψ, −cos ψ) = (0.6, −0.8)
    const m = { fx: 0, fz: 0 };
    facingOf(yaw, m);
    expect(m.fx).toBeCloseTo(0.6, 6);
    expect(m.fz).toBeCloseTo(-0.8, 6);
  });

  it('negative pitch looks down: the eye sits above and behind the pivot', () => {
    const rig = new OrbitRig();
    rig.yaw = 0;
    rig.pitch = -0.5;
    rig.dist = rig.used = 10;
    const eye = rig.update(0, 0, 0, 1 / 60, () => NaN, { x: 0, y: 0, z: 0 });
    expect(eye.y).toBeGreaterThan(1.7);
    expect(eye.z).toBeGreaterThan(0); // behind a hero looking North
  });

  it('pulls the boom in against rising ground, and eases back out', () => {
    const rig = new OrbitRig();
    rig.pitch = 0;
    rig.dist = rig.used = 10;
    const wall = (_x: number, z: number) => (z > 4 ? 50 : 0); // a cliff 4 m behind the hero
    const eye = rig.update(0, 0, 0, 1 / 60, wall, { x: 0, y: 0, z: 0 });
    expect(eye.z).toBeLessThanOrEqual(4);
    const flat = () => 0;
    rig.update(0, 0, 0, 1 / 60, flat, eye);
    expect(rig.used).toBeLessThan(10); // eased, not popped
    for (let i = 0; i < 300; i++) rig.update(0, 0, 0, 1 / 60, flat, eye);
    expect(rig.used).toBeCloseTo(10, 3);
  });

  it('clamps pitch and zoom', () => {
    const rig = new OrbitRig();
    rig.rotate(0, -10);
    expect(rig.pitch).toBeCloseTo((-80 * Math.PI) / 180);
    rig.zoom(100);
    expect(rig.dist).toBe(15);
  });
});

describe('TickClock', () => {
  it('drains whole ticks, keeps the remainder as alpha, caps a late frame', () => {
    const c = new TickClock(1000 / 30);
    c.reset(10, 0);
    expect(c.advance(50)).toBe(1);
    expect(c.alpha).toBeCloseTo(0.5, 6);
    expect(c.tick).toBe(11);
    expect(c.advance(5050)).toBe(5);
    expect(c.dropped).toBeGreaterThan(100);
  });
});
