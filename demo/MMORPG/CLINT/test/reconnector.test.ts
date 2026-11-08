import { describe, expect, it } from 'vitest';
import { Reconnector } from '../src/net/reconnector';

interface FakeClient {
  closed: unknown;
  spawn: unknown;
}

/** Lets the factory's promise settle (two microtask turns), no timer. */
const flush = async () => {
  await Promise.resolve();
  await Promise.resolve();
};

describe('Reconnector', () => {
  it('returns the client once it has its spawn', async () => {
    let t = 0;
    const c: FakeClient = { closed: null, spawn: null };
    const r = new Reconnector(async () => c, () => t);
    expect(r.poll()).toBeNull();
    await flush();
    expect(r.poll()).toBeNull(); // connected, no spawn yet
    c.spawn = {};
    expect(r.poll()).toBe(c);
  });

  it('a client closing before its spawn is dropped and retried (no wedge)', async () => {
    let t = 0;
    const made: FakeClient[] = [];
    const r = new Reconnector(async () => {
      const c = { closed: null as unknown, spawn: null as unknown };
      made.push(c);
      return c;
    }, () => t);
    r.poll();
    await flush();
    made[0]!.closed = { code: 1006 };
    expect(r.poll()).toBeNull();
    t += 10_000; // past the backoff
    r.poll();
    await flush();
    expect(made.length).toBe(2);
    made[1]!.spawn = {};
    expect(r.poll()).toBe(made[1]);
  });

  it('a failed login backs off 0.5 s doubling, capped at 10 s', async () => {
    let t = 0;
    let calls = 0;
    const errs: number[] = [];
    const r = new Reconnector(async () => {
      calls++;
      throw new Error('409');
    }, () => t, (n) => errs.push(n));
    r.poll();
    await flush();
    expect(calls).toBe(1);
    t += 400;
    r.poll();
    await flush();
    expect(calls).toBe(1); // 500 ms backoff not over
    t += 200;
    r.poll();
    await flush();
    expect(calls).toBe(2);
    for (let i = 0; i < 10; i++) {
      t += 10_000;
      r.poll();
      await flush();
    }
    expect(calls).toBe(12);
    expect(errs.length).toBe(12);
  });
});
