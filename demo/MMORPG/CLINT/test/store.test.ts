import { IDBFactory } from 'fake-indexeddb';
import { describe, expect, it } from 'vitest';
import { hashBytes, storeKey } from '../src/store/asset-store';
import { IdbAssetStore } from '../src/store/idb-store';

const ORIGIN = 'http://clint.test';

function bytes(n: number, seed: number): ArrayBuffer {
  const b = new Uint8Array(n);
  for (let i = 0; i < n; i++) b[i] = (i * 31 + seed) & 0xff;
  return b.buffer;
}

/** A fake network: counts reads, can be switched off, serves deterministic bytes per URL. */
function fakeNet(size = 1000) {
  const n = { calls: 0, offline: false, size };
  const fetch = async (url: string): Promise<ArrayBuffer> => {
    n.calls++;
    if (n.offline) throw new Error('offline');
    return bytes(n.size, url.length);
  };
  return { n, fetch };
}

/** Waits until queued IndexedDB transactions have completed. */
const settle = () => new Promise((r) => setTimeout(r, 20));

async function open(net: ReturnType<typeof fakeNet>, idb: IDBFactory, extra: Partial<Parameters<typeof IdbAssetStore.open>[0]> = {}) {
  let t = 0;
  return IdbAssetStore.open({ name: 'db', net: net.fetch, origin: ORIGIN, budgetBytes: 1e9, now: () => ++t, idb, ...extra });
}

describe('AssetStore (D26)', () => {
  it('keys same-origin URLs by path + query, others by full URL', () => {
    expect(storeKey('/world/a/chunks/1_2.bin?b=x', ORIGIN)).toBe('/world/a/chunks/1_2.bin?b=x');
    expect(storeKey('http://cdn.test/a.glb', ORIGIN)).toBe('http://cdn.test/a.glb');
  });

  it('serves the second read from the store, and still after reopening (persistence)', async () => {
    const idb = new IDBFactory();
    const net = fakeNet();
    const s = await open(net, idb);
    const a = await s.fetchBytes('/x.bin?b=1');
    await settle();
    const b = await s.fetchBytes('/x.bin?b=1');
    expect(net.n.calls).toBe(1);
    expect(new Uint8Array(b)).toEqual(new Uint8Array(a));
    s.close();
    net.n.offline = true;
    const s2 = await open(net, idb);
    expect(s2.stats.entries).toBe(1);
    expect((await s2.fetchBytes('/x.bin?b=1')).byteLength).toBe(1000);
    expect(s2.stats.hits).toBe(1);
  });

  it('lets the caller transfer (detach) the returned buffer without losing the stored copy', async () => {
    const idb = new IDBFactory();
    const net = fakeNet();
    const s = await open(net, idb);
    const a = await s.fetchBytes('/t.bin');
    structuredClone(a, { transfer: [a] }); // detaches a, as a postMessage transfer to a worker does
    expect(a.byteLength).toBe(0);
    await settle();
    expect((await s.fetchBytes('/t.bin')).byteLength).toBe(1000);
    expect(net.n.calls).toBe(1);
  });

  it('treats a corrupt record as a miss: no throw, refetched, counted', async () => {
    const idb = new IDBFactory();
    const net = fakeNet();
    const s = await open(net, idb);
    await s.fetchBytes('/c.bin');
    await settle();
    s.close();
    // Corrupt the stored blob behind the store's back.
    const db = await new Promise<IDBDatabase>((res) => {
      const r = idb.open('db');
      r.onsuccess = () => res(r.result);
    });
    await new Promise<void>((res) => {
      const tx = db.transaction('data', 'readwrite');
      tx.objectStore('data').put({ len: 1000, hash: 1, bytes: bytes(1000, 9) }, '/c.bin');
      tx.oncomplete = () => res();
    });
    db.close();
    const s2 = await open(net, idb);
    expect((await s2.fetchBytes('/c.bin')).byteLength).toBe(1000);
    expect(s2.stats.corrupt).toBe(1);
    expect(net.n.calls).toBe(2);
  });

  it('evicts least recently used unpinned entries under the budget', async () => {
    const idb = new IDBFactory();
    const net = fakeNet(1000);
    const s = await open(net, idb, { budgetBytes: 3500 });
    s.pin(['/a']);
    for (const k of ['/a', '/b', '/c', '/d']) {
      await s.fetchBytes(k);
      await settle();
    }
    await settle();
    // 4 000 > 3 500: down to ≤ 3 150, the oldest unpinned (/b) goes; /a stays although older.
    expect(s.stats.evicted).toBe(1);
    expect(s.keyOf('/a')).toBe('/a');
    net.n.offline = true;
    await expect(s.fetchBytes('/a')).resolves.toBeInstanceOf(ArrayBuffer);
    await expect(s.fetchBytes('/b')).rejects.toThrow('offline');
  });

  it('retain() drops entries absent from the manifest', async () => {
    const idb = new IDBFactory();
    const net = fakeNet();
    const s = await open(net, idb);
    await s.fetchBytes('/w/chunks/0_0.bin?b=old');
    await s.fetchBytes('/w/chunks/0_0.bin?b=new');
    await settle();
    expect(await s.retain((k) => k.endsWith('b=new'))).toBe(1);
    expect(s.stats.entries).toBe(1);
  });

  it('mutable keys go network first and fall back to the stored copy offline', async () => {
    const idb = new IDBFactory();
    const net = fakeNet();
    const s = await open(net, idb, { isImmutable: (k) => !k.endsWith('world.json') });
    await s.fetchBytes('/w/world.json');
    await settle();
    await s.fetchBytes('/w/world.json');
    expect(net.n.calls).toBe(2);
    net.n.offline = true;
    expect((await s.fetchBytes('/w/world.json')).byteLength).toBe(1000);
  });

  it('joins concurrent reads of one key into one network read, each caller with its own buffer', async () => {
    const idb = new IDBFactory();
    const net = fakeNet();
    const s = await open(net, idb);
    const [a, b] = await Promise.all([s.fetchBytes('/j.bin'), s.fetchBytes('/j.bin')]);
    expect(net.n.calls).toBe(1);
    expect(a).not.toBe(b);
  });

  it('hashBytes covers the tail bytes', () => {
    const a = new Uint8Array([1, 2, 3, 4, 5]);
    const b = new Uint8Array([1, 2, 3, 4, 6]);
    expect(hashBytes(a.buffer)).not.toBe(hashBytes(b.buffer));
  });
});
