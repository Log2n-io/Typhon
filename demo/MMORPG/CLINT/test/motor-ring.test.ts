// MotorRing (design §3, review M4 #2): hero-centred collision chunks through a fake store, on MOTOR's real TERRA fixture
// (terra-hills: chunks 6..7 × 3..4 of an 8 × 8 grid, 4 m posts, 64 cells, origin −1024).
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import type { WorldManifest } from '@mmorpg/terra/bundle';
import { describe, expect, it } from 'vitest';
import { MotorRing } from '../src/world/motor-ring';

const DIR = fileURLToPath(new URL('../../MOTOR/golden/fixtures/terra-hills/', import.meta.url));
const chunk = (name: string): ArrayBuffer => {
  const b = readFileSync(join(DIR, `${name}.bin`));
  return b.buffer.slice(b.byteOffset, b.byteOffset + b.byteLength) as ArrayBuffer;
};
const manifest = { chunks_per_side: 8, cells_per_chunk: 64, spacing_m: 4, origin_m: -1024, build: 'b1' } as unknown as WorldManifest;
const BASE = 'http://t/world/hills';
const flush = () => new Promise((r) => setTimeout(r, 0));
/** Collider table covering every asset index the fixture uses (all walk-through: terrain only). */
const TABLE: never[][] = Array.from({ length: 4096 }, () => []);
/** Centre of chunk (cx, cz). */
const at = (c: number) => -1024 + c * 256 + 128;

function fakeStore(over: (name: string, n: number) => ArrayBuffer | null = () => null) {
  const calls = new Map<string, number>();
  const invalidated: string[] = [];
  const fetchBytes = async (url: string): Promise<ArrayBuffer> => {
    const name = /chunks\/(\d+_\d+)\.bin/.exec(url)![1]!;
    const n = (calls.get(name) ?? 0) + 1;
    calls.set(name, n);
    const o = over(name, n);
    if (o) return o;
    if (!['6_3', '7_3', '6_4', '7_4'].includes(name)) throw new Error('404');
    return chunk(name);
  };
  return { calls, invalidated, fetchBytes, invalidate: (u: string) => invalidated.push(u) };
}

describe('MotorRing', () => {
  it('loads the ring around the hero; ready once the need-ring is resident; colliders-free terrain answers groundAt', async () => {
    const s = fakeStore();
    let t = 0;
    const ring = new MotorRing(manifest, BASE, s.fetchBytes, TABLE, { need: 0, keep: 1, now: () => t });
    expect(ring.ready(at(6), at(3))).toBe(false);
    ring.update(at(6), at(3));
    await flush();
    ring.update(at(6), at(3));
    expect(ring.ready(at(6), at(3))).toBe(true);
    expect(Number.isNaN(ring.groundAt(at(6), at(3)))).toBe(false);
    expect(ring.stats.resident).toBe(4); // the 4 fixture chunks of the 3 × 3 keep-ring; the others 404
  });

  it('a chunk whose bytes do not decode is dropped from the store and retried after backoff — never re-thrown every tick', async () => {
    const s = fakeStore((name, n) => (name === '6_3' && n === 1 ? new Uint8Array(64).buffer : null));
    let t = 0;
    const ring = new MotorRing(manifest, BASE, s.fetchBytes, TABLE, { need: 0, keep: 0, now: () => t, invalidate: s.invalidate });
    ring.update(at(6), at(3));
    await flush();
    ring.update(at(6), at(3)); // applies the garbage: caught
    ring.update(at(6), at(3)); // a second update must not throw or re-apply it
    expect(ring.stats.badChunks).toBe(1);
    expect(s.invalidated).toEqual([`${BASE}/chunks/6_3.bin?b=b1`]);
    expect(ring.ready(at(6), at(3))).toBe(false);
    expect(s.calls.get('6_3')).toBe(1); // backoff: not re-requested yet
    t += 1_000;
    ring.update(at(6), at(3));
    await flush();
    ring.update(at(6), at(3));
    expect(s.calls.get('6_3')).toBe(2);
    expect(ring.ready(at(6), at(3))).toBe(true);
  });

  it('bytes of another chunk behind a key are rejected (chunk coordinates checked against the key)', async () => {
    const s = fakeStore((name, n) => (name === '6_3' && n === 1 ? chunk('7_4') : null));
    const ring = new MotorRing(manifest, BASE, s.fetchBytes, TABLE, { need: 0, keep: 0, now: () => 0 });
    ring.update(at(6), at(3));
    await flush();
    ring.update(at(6), at(3));
    expect(ring.stats.badChunks).toBe(1);
    expect(ring.ready(at(6), at(3))).toBe(false);
  });

  it('a failed fetch backs off (0.5 s doubling), then succeeds', async () => {
    const s = fakeStore((name, n) => {
      if (name === '6_3' && n <= 2) throw new Error('net');
      return null;
    });
    let t = 0;
    const ring = new MotorRing(manifest, BASE, s.fetchBytes, TABLE, { need: 0, keep: 0, now: () => t });
    ring.update(at(6), at(3));
    await flush();
    ring.update(at(6), at(3));
    expect(s.calls.get('6_3')).toBe(1);
    t += 600;
    ring.update(at(6), at(3));
    await flush();
    expect(s.calls.get('6_3')).toBe(2);
    t += 600; // second backoff is 1 s: not yet
    ring.update(at(6), at(3));
    await flush();
    expect(s.calls.get('6_3')).toBe(2);
    t += 600;
    ring.update(at(6), at(3));
    await flush();
    ring.update(at(6), at(3));
    expect(ring.ready(at(6), at(3))).toBe(true);
    expect(ring.stats.failures).toBe(2);
  });

  it('chunks beyond keep + 1 are removed when the hero moves away', async () => {
    const s = fakeStore();
    const ring = new MotorRing(manifest, BASE, s.fetchBytes, TABLE, { need: 0, keep: 0, now: () => 0 });
    ring.update(at(6), at(3));
    await flush();
    ring.update(at(6), at(3));
    expect(ring.stats.resident).toBe(1);
    ring.update(at(1), at(1)); // 5 chunks away
    expect(ring.stats.resident).toBe(0);
    expect(Number.isNaN(ring.groundAt(at(6), at(3)))).toBe(true);
  });

  it('applies at most applyPerUpdate chunks per update (bounded tick spike)', async () => {
    const s = fakeStore();
    const ring = new MotorRing(manifest, BASE, s.fetchBytes, TABLE, { need: 0, keep: 1, applyPerUpdate: 2, now: () => 0 });
    ring.update(at(6), at(3));
    await flush();
    ring.update(at(6), at(3));
    expect(ring.stats.resident).toBe(2);
    ring.update(at(6), at(3));
    expect(ring.stats.resident).toBe(4);
  });

  it('a placement outside the collider table keeps the terrain and is counted (no throw out of update)', async () => {
    const s = fakeStore();
    const ring = new MotorRing(manifest, BASE, s.fetchBytes, [], { need: 0, keep: 0, now: () => 0 });
    ring.update(at(6), at(3));
    await flush();
    expect(() => ring.update(at(6), at(3))).not.toThrow();
    expect(ring.stats.colliderErrors).toBe(1);
    expect(ring.ready(at(6), at(3))).toBe(true);
  });

  it('urlsAround lists the clamped square of chunk URLs (store pins)', () => {
    const ring = new MotorRing(manifest, BASE, fakeStore().fetchBytes, TABLE);
    expect(ring.urlsAround(at(0), at(0), 1).length).toBe(4); // corner: 2 × 2
    expect(ring.urlsAround(at(4), at(4), 2).length).toBe(25);
  });
});
