import { type AssetStore, type FetchBytes, PassThroughStore } from './asset-store';
import { IdbAssetStore } from './idb-store';

export interface OpenStoreOptions {
  name?: string;
  net: FetchBytes;
  origin: string;
  /** Default: half the browser's quota estimate, capped at 4 GiB; 1 GiB when no estimate. */
  budgetBytes?: number;
  isImmutable?: (key: string) => boolean;
  now: () => number;
}

/** IndexedDB when it opens, the pass-through otherwise (D26: the interface never changes, only the backend). */
export async function openAssetStore(o: OpenStoreOptions): Promise<AssetStore> {
  const storage = typeof navigator !== 'undefined' ? navigator.storage : undefined;
  let budget = o.budgetBytes;
  if (budget === undefined) {
    const est = await storage?.estimate?.().catch(() => undefined);
    budget = est?.quota ? Math.min(est.quota / 2, 4 * 2 ** 30) : 2 ** 30;
  }
  let store: AssetStore;
  try {
    if (typeof indexedDB === 'undefined') throw new Error('no IndexedDB');
    store = await IdbAssetStore.open({
      name: o.name ?? 'clint-assets',
      net: o.net,
      origin: o.origin,
      budgetBytes: budget,
      isImmutable: o.isImmutable,
      now: o.now,
      idb: indexedDB,
    });
  } catch (e) {
    console.warn(`[CLINT] asset store: IndexedDB unavailable (${String(e)}), pass-through`);
    store = new PassThroughStore(o.net, o.origin);
  }
  // Persistent storage: the browser will not evict our store under pressure. Secure contexts only (LAN http: null).
  if (storage?.persist) storage.persist().then((p) => (store.stats.persisted = p), () => (store.stats.persisted = false));
  return store;
}
