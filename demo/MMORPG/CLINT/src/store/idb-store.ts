// D26 persistent backend: IndexedDB (choice and comparison: doc/design/CLINT/README.md §3.1).
//
// Two object stores in one database, written in one transaction so data and metadata never disagree:
//   data: key → { len, hash, bytes }      the blob (Chromium keeps large values as files, not in the LevelDB log)
//   meta: { key, size, used }             small records, index `used` for the LRU scan without touching blobs
// Invariants: a record read back invalid is a miss (deleted, counted), never a throw; a store failure never fails a read
// that the network can serve; pinned keys are never evicted.

import { type AssetStore, type FetchBytes, hashBytes, newStats, storeKey } from './asset-store';

const DATA = 'data';
const META = 'meta';
const VERSION = 1;
/** Last-use stamps are batched: one meta transaction per this many ms, not one per hit. */
const TOUCH_FLUSH_MS = 5_000;

interface DataRecord {
  len: number;
  hash: number;
  bytes: ArrayBuffer;
}

interface MetaRecord {
  key: string;
  size: number;
  used: number;
}

export interface IdbStoreOptions {
  /** Database name (one per app; tests use unique names). */
  name: string;
  /** The network read used on a miss. */
  net: FetchBytes;
  /** Page origin, for `storeKey`. */
  origin: string;
  /** Eviction budget in bytes (LRU among unpinned entries once exceeded, down to 90 %). */
  budgetBytes: number;
  /**
   * Immutable keys are served from the store without asking the network (versioned names). Mutable ones go network first
   * and fall back to the stored copy when the network fails (offline start). Default: every key is immutable.
   */
  isImmutable?: (key: string) => boolean;
  /** Clock in ms (R9). */
  now: () => number;
  /** The IndexedDB factory (tests pass fake-indexeddb). */
  idb: IDBFactory;
  /** Open timeout in ms (an upgrade blocked by another tab never settles otherwise). Default 5 000. */
  openTimeoutMs?: number;
}

function req<T>(r: IDBRequest<T>): Promise<T> {
  return new Promise((resolve, reject) => {
    r.onsuccess = () => resolve(r.result);
    r.onerror = () => reject(r.error);
  });
}

function done(tx: IDBTransaction): Promise<void> {
  return new Promise((resolve, reject) => {
    tx.oncomplete = () => resolve();
    tx.onerror = () => reject(tx.error);
    tx.onabort = () => reject(tx.error ?? new Error('transaction aborted'));
  });
}

function valid(r: unknown): r is DataRecord {
  if (r === null || typeof r !== 'object') return false;
  const d = r as Partial<DataRecord>;
  return d.bytes instanceof ArrayBuffer && d.bytes.byteLength === d.len && typeof d.hash === 'number' && hashBytes(d.bytes) === d.hash;
}

export class IdbAssetStore implements AssetStore {
  readonly stats = newStats('idb');
  readonly fetchBytes: FetchBytes;
  private pinned = new Set<string>();
  private readonly sizes = new Map<string, number>();
  private readonly touched = new Map<string, number>();
  private readonly inFlight = new Map<string, Promise<ArrayBuffer>>();
  private touchTimer: ReturnType<typeof setTimeout> | null = null;
  private evicting = false;
  /** Store work in flight (puts, removes, evictions, touch flushes): whenIdle() waits for it. */
  private readonly pending = new Set<Promise<unknown>>();
  /** Bytes stored when the last eviction freed nothing (everything left pinned): no rescan until an unpinned put lands. */
  private evictFloor = -1;

  private constructor(private db: IDBDatabase, private readonly o: IdbStoreOptions) {
    this.fetchBytes = (url) => this.read(url);
  }

  /** Opens (or creates) the database and loads the size index. Rejects if IndexedDB cannot be opened: use the pass-through. */
  static async open(o: IdbStoreOptions): Promise<IdbAssetStore> {
    const open = o.idb.open(o.name, VERSION);
    open.onupgradeneeded = () => {
      const db = open.result;
      if (!db.objectStoreNames.contains(DATA)) db.createObjectStore(DATA);
      if (!db.objectStoreNames.contains(META)) db.createObjectStore(META, { keyPath: 'key' }).createIndex('used', 'used');
    };
    // An upgrade blocked by another tab's open connection never settles: reject (the caller falls back to the pass-through).
    const db = await new Promise<IDBDatabase>((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error('IndexedDB open timed out')), o.openTimeoutMs ?? 5_000);
      open.onblocked = () => {
        clearTimeout(timer);
        reject(new Error('IndexedDB open blocked by another tab'));
      };
      open.onsuccess = () => {
        clearTimeout(timer);
        resolve(open.result);
      };
      open.onerror = () => {
        clearTimeout(timer);
        reject(open.error);
      };
    });
    // A newer version opened elsewhere: let it upgrade (this store then degrades to errors-as-misses, never blocks it).
    db.onversionchange = () => db.close();
    const s = new IdbAssetStore(db, o);
    const metas = await req(db.transaction(META, 'readonly').objectStore(META).getAll() as IDBRequest<MetaRecord[]>);
    for (const m of metas) {
      s.sizes.set(m.key, m.size);
      s.stats.storedBytes += m.size;
    }
    s.stats.entries = s.sizes.size;
    return s;
  }

  keyOf(url: string): string {
    return storeKey(url, this.o.origin);
  }

  /** Resolves once no store work is in flight (tests, and a clean shutdown): no polling, no fixed sleeps. */
  async whenIdle(): Promise<void> {
    while (this.pending.size > 0) await Promise.allSettled([...this.pending]);
  }

  private track<T>(p: Promise<T>): Promise<T> {
    this.pending.add(p);
    void p.then(() => this.pending.delete(p), () => this.pending.delete(p));
    return p;
  }

  pin(keys: Iterable<string>): void {
    this.pinned = new Set(keys);
    this.evictFloor = -1; // what is evictable changed
  }

  async retain(keep: (key: string) => boolean): Promise<number> {
    const drop: string[] = [];
    for (const k of this.sizes.keys()) if (!keep(k)) drop.push(k);
    if (drop.length === 0) return 0;
    try {
      await this.remove(drop);
    } catch {
      this.stats.storeErrors++; // never throws to the caller (D26)
      return 0;
    }
    return drop.length;
  }

  invalidate(url: string): void {
    const key = this.keyOf(url);
    if (this.sizes.has(key)) void this.remove([key]).catch(() => this.stats.storeErrors++);
  }

  close(): void {
    this.flushTouches();
    this.db.close();
  }

  private async read(url: string): Promise<ArrayBuffer> {
    const key = this.keyOf(url);
    const joined = this.inFlight.get(key);
    // A caller may transfer its buffer (to a worker): joiners get their own copy.
    if (joined) return (await joined).slice(0);
    const p = this.readOnce(url, key);
    this.inFlight.set(key, p);
    try {
      return await p;
    } finally {
      this.inFlight.delete(key);
    }
  }

  private async readOnce(url: string, key: string): Promise<ArrayBuffer> {
    const immutable = this.o.isImmutable?.(key) ?? true;
    if (immutable) {
      const local = await this.get(key);
      if (local) return local;
      return this.fromNetwork(url, key);
    }
    try {
      return await this.fromNetwork(url, key);
    } catch (e) {
      const local = await this.get(key); // offline: the last copy of a mutable resource beats nothing
      if (local) return local;
      throw e;
    }
  }

  private async get(key: string): Promise<ArrayBuffer | null> {
    if (!this.sizes.has(key)) return null;
    let r: unknown;
    try {
      r = await req(this.db.transaction(DATA, 'readonly').objectStore(DATA).get(key));
    } catch {
      this.stats.storeErrors++;
      return null;
    }
    if (!valid(r)) {
      this.stats.corrupt++;
      void this.remove([key]).catch(() => this.stats.storeErrors++);
      return null;
    }
    this.stats.hits++;
    this.touch(key);
    return r.bytes;
  }

  private async fromNetwork(url: string, key: string): Promise<ArrayBuffer> {
    this.stats.misses++;
    const bytes = await this.o.net(url);
    this.stats.networkBytes += bytes.byteLength;
    this.put(key, bytes); // put() clones synchronously, so the caller may transfer `bytes` right after
    return bytes;
  }

  private put(key: string, bytes: ArrayBuffer): void {
    const size = bytes.byteLength;
    let tx: IDBTransaction;
    try {
      tx = this.db.transaction([DATA, META], 'readwrite');
      tx.objectStore(DATA).put({ len: size, hash: hashBytes(bytes), bytes } satisfies DataRecord, key);
      tx.objectStore(META).put({ key, size, used: this.o.now() } satisfies MetaRecord);
    } catch {
      this.stats.storeErrors++;
      return;
    }
    this.track(done(tx)).then(() => {
      const old = this.sizes.get(key) ?? 0;
      this.sizes.set(key, size);
      this.stats.storedBytes += size - old;
      this.stats.entries = this.sizes.size;
      if (!this.pinned.has(key)) this.evictFloor = -1; // something evictable arrived
      if (this.stats.storedBytes > this.o.budgetBytes) void this.track(this.evict());
    }, () => this.stats.storeErrors++);
  }

  private touch(key: string): void {
    this.touched.set(key, this.o.now());
    if (this.touchTimer === null) this.touchTimer = setTimeout(() => this.flushTouches(), TOUCH_FLUSH_MS);
  }

  private flushTouches(): void {
    if (this.touchTimer !== null) clearTimeout(this.touchTimer);
    this.touchTimer = null;
    if (this.touched.size === 0) return;
    const batch = [...this.touched];
    this.touched.clear();
    try {
      const tx = this.db.transaction(META, 'readwrite');
      const meta = tx.objectStore(META);
      for (const [key, used] of batch) {
        const size = this.sizes.get(key);
        if (size !== undefined) meta.put({ key, size, used } satisfies MetaRecord);
      }
      this.track(done(tx)).catch(() => this.stats.storeErrors++);
    } catch {
      this.stats.storeErrors++;
    }
  }

  /** LRU among unpinned entries until the store is at 90 % of the budget. */
  private async evict(): Promise<void> {
    if (this.evicting) return;
    // Everything left was pinned at the last scan and nothing evictable arrived since: a rescan would free nothing.
    if (this.evictFloor >= 0) return;
    this.evicting = true;
    try {
      this.flushTouches();
      const target = this.o.budgetBytes * 0.9;
      const drop: string[] = [];
      let bytes = this.stats.storedBytes;
      const tx = this.db.transaction(META, 'readonly');
      const cursorReq = tx.objectStore(META).index('used').openCursor();
      await new Promise<void>((resolve, reject) => {
        cursorReq.onerror = () => reject(cursorReq.error);
        cursorReq.onsuccess = () => {
          const c = cursorReq.result;
          if (!c || bytes <= target) return resolve();
          const m = c.value as MetaRecord;
          if (!this.pinned.has(m.key)) {
            drop.push(m.key);
            bytes -= m.size;
          }
          c.continue();
        };
      });
      if (drop.length > 0) {
        await this.remove(drop);
        this.stats.evicted += drop.length;
      }
      // Nothing evictable found while still over target: only pinned bytes are left, so skip rescans until that changes.
      if (drop.length === 0 && this.stats.storedBytes > target) this.evictFloor = this.stats.storedBytes;
    } catch {
      this.stats.storeErrors++;
    } finally {
      this.evicting = false;
    }
    // Puts that completed during this eviction returned early: check the budget again (review M4).
    if (this.evictFloor < 0 && this.stats.storedBytes > this.o.budgetBytes) void this.track(this.evict());
  }

  /** Deletes keys from both stores in one transaction. Rejects on a store failure; callers catch (never thrown to users). */
  private remove(keys: readonly string[]): Promise<void> {
    return this.track(this.removeNow(keys));
  }

  private async removeNow(keys: readonly string[]): Promise<void> {
    const tx = this.db.transaction([DATA, META], 'readwrite');
    const data = tx.objectStore(DATA);
    const meta = tx.objectStore(META);
    for (const k of keys) {
      data.delete(k);
      meta.delete(k);
    }
    await done(tx);
    for (const k of keys) {
      this.stats.storedBytes -= this.sizes.get(k) ?? 0;
      this.sizes.delete(k);
      this.touched.delete(k);
    }
    this.stats.entries = this.sizes.size;
  }
}
