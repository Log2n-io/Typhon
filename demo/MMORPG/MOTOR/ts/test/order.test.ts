import { describe, expect, it } from 'vitest';
import { compareColliders, type MotorWorld } from '../src/world';
import { loadFixture, pile, reload } from './golden';

// Twin of OrderTests.cs: candidates come back in collider-content order whatever the load order.
async function build(mode: string): Promise<MotorWorld> {
  const w = await loadFixture('kit');
  w.addColliders(pile(40, 0, 20));
  reload(w, mode);
  return w;
}

describe('canonical collider order', () => {
  for (const mode of ['rev', 'stride', 'readd']) {
    it(`gather: same sequence, load order ${mode}`, async () => {
      const a = await build('fwd');
      const b = await build(mode);
      const ba = new Int32Array(1024);
      const bb = new Int32Array(1024);
      let probes = 0;
      let multi = 0;
      for (let x = -4; x <= 4; x += 0.25) {
        for (let z = 16; z <= 24; z += 0.25) {
          const na = a.gather(x - 0.6, z - 0.6, x + 0.6, z + 0.6, ba);
          const nb = b.gather(x - 0.6, z - 0.6, x + 0.6, z + 0.6, bb);
          expect(nb).toBe(na);
          for (let k = 0; k < na; k++) expect(compareColliders(a.collider(ba[k]!), b.collider(bb[k]!))).toBe(0);
          probes++;
          if (na > 1) multi++;
        }
      }
      expect(multi).toBeGreaterThan(probes / 2);
    });
  }

  it('freed ranges merge, no growth', async () => {
    const w = await loadFixture('kit');
    const p = pile(40, 0, 20);
    const g1 = w.addColliders(p.slice(0, 10));
    const g2 = w.addColliders(p.slice(10, 20));
    const g3 = w.addColliders(p.slice(20, 30));
    const slots = w.colliderCount;
    w.removeColliders(g1);
    w.removeColliders(g3);
    w.removeColliders(g2);
    expect(w.freeRanges).toBe(1);
    w.addColliders(p.slice(0, 30));
    expect(w.colliderCount).toBe(slots);
  });

  it('non-finite field throws', async () => {
    const w = await loadFixture('kit');
    expect(() => w.addColliders([{ ...pile(1, 0, 20)[0]!, cx: Number.NaN }])).toThrow();
  });

  it('remove + re-add reuses slots', async () => {
    expect((await build('readd')).colliderCount).toBe((await build('fwd')).colliderCount);
  });
});
