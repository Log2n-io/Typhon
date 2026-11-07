import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import { ColliderRole, ColliderShape, defaultParams, MoveMode, newResult, newState, place, quarterTurn, step, yawU16 } from '../src/index';
import { GOLDEN, loadFixture } from './golden';

describe('M2', () => {
  it('yaw table = C# (golden/yaw.json, all 65 536 u16 yaws)', () => {
    const buf = new Uint8Array(65536 * 16);
    const dv = new DataView(buf.buffer);
    const cs = { cos: 0, sin: 0 };
    for (let yaw = 0; yaw < 65536; yaw++) {
      yawU16(yaw, cs);
      dv.setFloat64(yaw * 16, cs.cos, true);
      dv.setFloat64(yaw * 16 + 8, cs.sin, true);
    }
    const sha = createHash('sha256').update(buf).digest('hex');
    expect(sha).toBe((JSON.parse(readFileSync(join(GOLDEN, 'yaw.json'), 'utf8')) as { sha256: string }).sha256);
  });

  it('OBB 3-4-5 (ASSET rule 3) and exact quarter turn', () => {
    const l = { shape: ColliderShape.Obb, role: ColliderRole.Wall, cx: 0, cy: 0, cz: 0, hx: 3, hy: 1, hz: 2, ax: 0.6, az: 0.8, radius: 0, fx: 0, fy: 0, fz: 0, tx: 0, ty: 0, tz: 0, width: 0 };
    const c = place(l, 10, 0, 20, 1, 0, 1, 0);
    const wx = 10.4 - c.cx;
    const wz = 22.2 - c.cz;
    expect(wx * c.ax + wz * c.az).toBeCloseTo(2, 12);
    expect(-wx * c.az + wz * c.ax).toBeCloseTo(1, 12);
    const q = { cos: 0, sin: 0 };
    quarterTurn(1, q);
    const r = place(l, 0, 0, 0, q.cos, q.sin, 1, 0);
    expect([r.ax, r.az]).toEqual([0.8, -0.6]);
  });

  for (const open of [false, true]) {
    it(`door ${open ? 'open' : 'closed'} at mount speed`, async () => {
      const w = await loadFixture('kit');
      const p = defaultParams();
      p.runForward = 14;
      const s = newState();
      s.x = 20;
      s.y = 0;
      s.z = -16;
      s.mode = MoveMode.Ground;
      const r = newResult();
      const input = { forward: 1, strafe: 0, buttons: 0, fx: 0, fz: -1 };
      const doors = open ? new Uint32Array([1 << 1]) : new Uint32Array(0);
      for (let k = 0; k < 60; k++) step(w, p, s, input, r, doors);
      expect(s.z < -21).toBe(open);
    });
  }
});
