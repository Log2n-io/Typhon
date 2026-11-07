import { describe, expect, it } from 'vitest';
import { benchLayout, featureLength, heightAt, type Feature } from '../../src/bench/throwaway-terrain';
import { DEFAULT_MOVER, localVelocity, newMover, stepMover, type MoverEvents, type MoverInput } from '../../src/bench/throwaway-mover';

const layout = benchLayout();
const ground = (x: number, z: number): number => heightAt(layout, x, z);
const ev: MoverEvents = { jumped: false, landed: false, blocked: false };
const lane = (i: number): Feature => layout[i] as Feature;

/** Walks east (+x) along a lane's centre for `seconds`; returns the final mover state. */
function walkEast(z: number, seconds: number, run = false, g = ground, stopX = Infinity) {
  const s = newMover(1, z, g);
  const input: MoverInput = { forward: 1, strafe: 0, run, jump: false, yaw: Math.PI / 2 };
  let blocked = 0;
  for (let i = 0; i < Math.round(seconds * 60) && s.x < stopX; i++) {
    stepMover(s, input, DEFAULT_MOVER, g, ev);
    blocked += ev.blocked ? 1 : 0;
  }
  return { s, blocked };
}

describe('throwaway terrain', () => {
  it('ramps reach their plateau at top / tan(angle); stairs rise per tread; flat elsewhere', () => {
    const r10 = lane(0);
    expect(r10.kind).toBe('ramp');
    const run10 = 2 / Math.tan((10 * Math.PI) / 180);
    expect(ground(4 + run10 / 2, r10.z0 + 2)).toBeCloseTo(1, 5);
    expect(ground(4 + run10 + 1, r10.z0 + 2)).toBeCloseTo(2, 5);
    const st = lane(4);
    expect(st.kind).toBe('stairs');
    expect(ground(4 + 0.1, st.z0 + 2)).toBeCloseTo(0.2, 5);
    expect(ground(4 + 0.5, st.z0 + 2)).toBeCloseTo(0.4, 5);
    expect(ground(-5, -5)).toBe(0);
    expect(ground(4 + featureLength(st) + 0.01, st.z0 + 2)).toBe(0);
  });

  it('the bumpy patch meets the flat ground without a lip', () => {
    const b = lane(layout.length - 1);
    expect(b.kind).toBe('bumps');
    if (b.kind !== 'bumps') return;
    expect(ground(b.x0 + 0.001, b.z0 + 4)).toBeLessThan(0.002);
    let max = 0;
    for (let i = 0; i <= 80; i++) for (let j = 0; j <= 80; j++) max = Math.max(max, ground(b.x0 + i * 0.1, b.z0 + j * 0.1));
    expect(max).toBeGreaterThan(0.05);
    expect(max).toBeLessThanOrEqual(b.amplitude + 1e-9);
  });
});

describe('throwaway mover', () => {
  it('walks up every bench ramp (≤ 40°) and every stair (≤ 0.4 m) to its plateau', () => {
    for (let i = 0; i < 7; i++) {
      const f = lane(i);
      const { s, blocked } = walkEast(f.z0 + 2, 20, false, ground, 4 + featureLength(f) - 1); // stop on the plateau
      expect(blocked, `lane ${i}`).toBe(0);
      expect(s.y, `lane ${i}`).toBeCloseTo(ground(4 + featureLength(f) - 0.5, f.z0 + 2), 5); // 2 m, or 7 × 0.3 m = 2.1 m
      expect(s.grounded).toBe(true);
    }
  });

  it('refuses a ramp steeper than 45° and a wall above the step height', () => {
    const steep: Feature[] = [{ kind: 'ramp', x0: 4, z0: 0, width: 4, angleDeg: 60, top: 2, plateau: 3 }];
    const a = walkEast(2, 4, false, (x, z) => heightAt(steep, x, z));
    expect(a.blocked).toBeGreaterThan(0);
    expect(a.s.y).toBeLessThan(0.3);
    const wall: Feature[] = [{ kind: 'stairs', x0: 4, z0: 0, width: 4, rise: 0.6, tread: 0.4, steps: 3, plateau: 2 }];
    const w = walkEast(2, 4, false, (x, z) => heightAt(wall, x, z));
    expect(w.blocked).toBeGreaterThan(0);
    expect(w.s.y).toBe(0);
  });

  it('walks down stairs grounded (snap ≤ step height), falls off the plateau edge and lands', () => {
    const st = lane(6); // 0.4 m stairs
    const s = newMover(4 + featureLength(st) - 0.5, st.z0 + 2, ground);
    expect(s.y).toBeCloseTo(2, 5);
    const back: MoverInput = { forward: 1, strafe: 0, run: false, jump: false, yaw: -Math.PI / 2 }; // facing -x: down the stairs
    let airborne = 0;
    for (let i = 0; i < 360; i++) {
      stepMover(s, back, DEFAULT_MOVER, ground, ev);
      airborne += s.grounded ? 0 : 1;
    }
    expect(airborne).toBe(0);
    expect(s.y).toBe(0);
    // off the far plateau edge (no stairs there): falls, then lands once
    const p = newMover(4 + featureLength(st) - 0.2, st.z0 + 2, ground);
    const east: MoverInput = { forward: 1, strafe: 0, run: true, jump: false, yaw: Math.PI / 2 };
    let landed = 0;
    for (let i = 0; i < 120; i++) {
      stepMover(p, east, DEFAULT_MOVER, ground, ev);
      landed += ev.landed ? 1 : 0;
    }
    expect(landed).toBe(1);
    expect(p.y).toBe(0);
  });

  it('jumps (one jumped, one landed event) and reports character-local velocity', () => {
    const s = newMover(-10, -10, ground);
    const input: MoverInput = { forward: 1, strafe: 0, run: true, jump: true, yaw: 0 };
    let jumped = 0;
    let landed = 0;
    let peak = 0;
    for (let i = 0; i < 90; i++) {
      stepMover(s, input, DEFAULT_MOVER, ground, ev);
      input.jump = false;
      jumped += ev.jumped ? 1 : 0;
      landed += ev.landed ? 1 : 0;
      peak = Math.max(peak, s.y);
    }
    expect(jumped).toBe(1);
    expect(landed).toBe(1);
    expect(peak).toBeCloseTo((6 * 6) / (2 * 20), 1); // v² / 2g = 0.9 m
    const lv = { forward: 0, lateral: 0 };
    localVelocity(s, lv);
    expect(lv.forward).toBeCloseTo(4, 3); // facing +z, running +z
    expect(Math.abs(lv.lateral)).toBeLessThan(1e-9);
    s.yaw = Math.PI / 2; // now facing +x: +z is the character's RIGHT (right = forward × up), lateral is + left
    localVelocity(s, lv);
    expect(Math.abs(lv.forward)).toBeLessThan(1e-9);
    expect(lv.lateral).toBeCloseTo(-4, 3);
  });

  it('strafe right (+1) moves to the character right and reads as negative lateral (+ = left)', () => {
    const s = newMover(-10, -10, ground); // facing +z: right is −x
    const input: MoverInput = { forward: 0, strafe: 1, run: false, jump: false, yaw: 0 };
    for (let i = 0; i < 60; i++) stepMover(s, input, DEFAULT_MOVER, ground, ev);
    expect(s.x).toBeLessThan(-10.5);
    expect(Math.abs(s.z + 10)).toBeLessThan(1e-9);
    const lv = { forward: 0, lateral: 0 };
    localVelocity(s, lv);
    expect(lv.lateral).toBeCloseTo(-1.5, 3);
  });
});
