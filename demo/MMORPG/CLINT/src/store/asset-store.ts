// D26: every network read of the client goes through one AssetStore: local store first, then the network. The HTTP cache
// is never relied on. Packages (TERRA, ASSET, AVATR) receive only the plain `FetchBytes` function, never this module.
// Design: doc/design/CLINT/README.md §3.1.

/** What packages are handed: the bytes behind a URL. Rejects only when the store has no valid copy AND the network fails. */
export type FetchBytes = (url: string) => Promise<ArrayBuffer>;

export interface AssetStoreStats {
  backend: 'idb' | 'pass-through';
  /** navigator.storage.persist() result; null while unknown or unsupported (insecure context). */
  persisted: boolean | null;
  hits: number;
  misses: number;
  /** Records read back invalid (length or hash mismatch, wrong type): dropped and counted as a miss, never thrown. */
  corrupt: number;
  /** Store operations that failed (quota, aborted transaction): the read still succeeds from the network. */
  storeErrors: number;
  networkBytes: number;
  entries: number;
  storedBytes: number;
  evicted: number;
}

export interface AssetStore {
  readonly fetchBytes: FetchBytes;
  readonly stats: AssetStoreStats;
  /** Keys never evicted under the budget (near-spawn chunks, core assets). Replaces the previous pin set. */
  pin(keys: Iterable<string>): void;
  /** Manifest GC: deletes every stored entry whose key `keep` rejects. Returns the number deleted. */
  retain(keep: (key: string) => boolean): Promise<number>;
  /** Drops the stored copy of a URL that a consumer found unusable (bad bytes the hash could not catch). Never throws. */
  invalidate(url: string): void;
  /** Store key of a URL (also what `pin` and `retain` see). */
  keyOf(url: string): string;
  close(): void;
}

/**
 * Store key: path + query for same-origin URLs, the full URL otherwise. Immutable names (D10 `<id>-<rev>`, TERRA `?b=<build>`)
 * make the key a version, so a stored entry is never stale.
 */
export function storeKey(url: string, origin: string): string {
  const u = new URL(url, origin);
  return u.origin === origin ? u.pathname + u.search : u.href;
}

/** Network read with a timeout: a hung request must not hold a caller for ever. */
export function networkFetch(timeoutMs = 15_000): FetchBytes {
  return async (url) => {
    const r = await fetch(url, { signal: AbortSignal.timeout(timeoutMs) });
    if (!r.ok) throw new Error(`GET ${url}: HTTP ${r.status}`);
    return r.arrayBuffer();
  };
}

export function newStats(backend: AssetStoreStats['backend']): AssetStoreStats {
  return { backend, persisted: null, hits: 0, misses: 0, corrupt: 0, storeErrors: 0, networkBytes: 0, entries: 0, storedBytes: 0, evicted: 0 };
}

/** No local store (IndexedDB unavailable or failed to open): the same interface, every read goes to the network. */
export class PassThroughStore implements AssetStore {
  readonly stats = newStats('pass-through');
  readonly fetchBytes: FetchBytes;

  constructor(private readonly net: FetchBytes, private readonly origin: string) {
    this.fetchBytes = async (url) => {
      this.stats.misses++;
      const b = await this.net(url);
      this.stats.networkBytes += b.byteLength;
      return b;
    };
  }

  pin(): void {}
  invalidate(): void {}
  async retain(): Promise<number> {
    return 0;
  }
  keyOf(url: string): string {
    return storeKey(url, this.origin);
  }
  close(): void {}
}

/** FNV-1a over 32-bit words then the tail bytes: integrity of a stored record (not security). */
export function hashBytes(b: ArrayBuffer): number {
  const words = b.byteLength >>> 2;
  const w = new Uint32Array(b, 0, words);
  let h = 0x811c9dc5;
  for (let i = 0; i < words; i++) h = Math.imul(h ^ w[i]!, 0x01000193);
  const t = new Uint8Array(b, words << 2);
  for (let i = 0; i < t.length; i++) h = Math.imul(h ^ t[i]!, 0x01000193);
  return h >>> 0;
}
