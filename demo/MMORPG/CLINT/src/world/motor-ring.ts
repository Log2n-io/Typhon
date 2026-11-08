// MotorRing (design §3): the collision world prediction steps against, centred on the HERO, independent of TERRA's
// camera-driven render streamer. Full chunk data (heights, diagonals, holes, water, wet) through the AssetStore (D26),
// decoded by TERRA's codec; colliders placed by MOTOR's sources (twin of SHARD's TerraSource.ChunkColliders), one
// group per chunk. Groups/chunks change only between ticks (MOTOR S1.1 rule).

import { type LocalCollider, MotorWorld } from '@mmorpg/motor';
import { chunkColliders, toLocal, view } from '@mmorpg/motor/sources';
import { bundleChunkUrl, decodeChunk, type WorldManifest } from '@mmorpg/terra';
import type { FetchBytes } from '../store/asset-store';

export interface MotorRingStats {
  resident: number;
  inFlight: number;
  failures: number;
  colliderGroups: number;
}

export class MotorRing {
  readonly world: MotorWorld;
  readonly stats: MotorRingStats = { resident: 0, inFlight: 0, failures: 0, colliderGroups: 0 };
  private readonly resident = new Set<number>();
  /** chunk key → collider group (chunks without colliders have none). */
  private readonly groups = new Map<number, number>();
  private readonly inFlight = new Set<number>();
  /** key → time before which a failed chunk is not requested again (backoff 0.5 s doubling to 30 s). */
  private readonly retryAt = new Map<number, { at: number; wait: number }>();
  /** Decoded bytes waiting to be applied between ticks. */
  private readonly arrived: { key: number; bytes: ArrayBuffer }[] = [];
  private readonly size: number;
  private readonly n: number;
  private readonly origin: number;

  /**
   * @param need radius in chunks that must be resident to predict (1 → 3 × 3)
   * @param keep radius in chunks loaded ahead and kept (2 → 5 × 5); beyond it chunks are removed
   */
  constructor(
    private readonly m: WorldManifest,
    private readonly base: string,
    private readonly fetchBytes: FetchBytes,
    /** Colliders per world.json asset index (empty = walk-through), from the ASSET catalogue: see buildColliderTable. */
    private readonly table: readonly (readonly LocalCollider[])[],
    private readonly need = 1,
    private readonly keep = 2,
    private readonly now: () => number = () => performance.now(),
  ) {
    this.n = m.chunks_per_side;
    this.size = m.cells_per_chunk * m.spacing_m;
    this.origin = m.origin_m;
    this.world = new MotorWorld(this.origin, this.origin, m.spacing_m, m.cells_per_chunk, this.n, this.n);
  }

  chunkOf(v: number): number {
    return Math.floor((v - this.origin) / this.size);
  }

  /** Requests the keep-ring around (x, z) and drops chunks beyond it. Call between ticks. */
  update(x: number, z: number): void {
    this.apply();
    const cx = this.chunkOf(x);
    const cz = this.chunkOf(z);
    for (let dz = -this.keep; dz <= this.keep; dz++) {
      for (let dx = -this.keep; dx <= this.keep; dx++) {
        const ix = cx + dx;
        const iz = cz + dz;
        if (ix < 0 || iz < 0 || ix >= this.n || iz >= this.n) continue;
        const key = iz * this.n + ix;
        if (this.resident.has(key) || this.inFlight.has(key)) continue;
        const r = this.retryAt.get(key);
        if (r && this.now() < r.at) continue;
        this.request(key, ix, iz);
      }
    }
    for (const key of this.resident) {
      const ix = key % this.n;
      const iz = (key - ix) / this.n;
      if (Math.abs(ix - cx) > this.keep + 1 || Math.abs(iz - cz) > this.keep + 1) {
        this.world.removeTerrainChunk(ix, iz);
        const g = this.groups.get(key);
        if (g !== undefined) {
          this.world.removeColliders(g);
          this.groups.delete(key);
        }
        this.resident.delete(key);
      }
    }
    this.stats.resident = this.resident.size;
    this.stats.inFlight = this.inFlight.size;
    this.stats.colliderGroups = this.groups.size;
  }

  /** True when the need-ring around (x, z) is resident: prediction may step (§3 "no chunk, no prediction"). */
  ready(x: number, z: number): boolean {
    const cx = this.chunkOf(x);
    const cz = this.chunkOf(z);
    for (let dz = -this.need; dz <= this.need; dz++) {
      for (let dx = -this.need; dx <= this.need; dx++) {
        const ix = cx + dx;
        const iz = cz + dz;
        if (ix < 0 || iz < 0 || ix >= this.n || iz >= this.n) continue;
        if (!this.resident.has(iz * this.n + ix)) return false;
      }
    }
    return true;
  }

  /** Ground height at (x, z) from the resident chunks; NaN when unknown (camera collision). */
  groundAt(x: number, z: number): number {
    return this.world.groundAt(x, z, this.hit) ? this.hit.y : NaN;
  }

  private readonly hit = { y: 0, nx: 0, ny: 1, nz: 0 };

  private request(key: number, ix: number, iz: number): void {
    this.inFlight.add(key);
    this.fetchBytes(bundleChunkUrl(this.base, ix, iz, this.m.build)).then(
      (bytes) => {
        this.inFlight.delete(key);
        this.retryAt.delete(key);
        this.arrived.push({ key, bytes });
      },
      () => {
        this.inFlight.delete(key);
        const wait = Math.min(30_000, (this.retryAt.get(key)?.wait ?? 250) * 2);
        this.retryAt.set(key, { at: this.now() + wait, wait });
        this.stats.failures++;
      },
    );
  }

  private apply(): void {
    for (const a of this.arrived) {
      if (this.resident.has(a.key)) continue;
      const c = decodeChunk(a.bytes);
      this.world.addTerrainChunk(c.cx, c.cz, view(c));
      const placed = chunkColliders(c, this.table);
      if (placed.length > 0) this.groups.set(a.key, this.world.addColliders(placed));
      this.resident.add(a.key);
    }
    this.arrived.length = 0;
  }
}

/** Minimal catalogue surface (the ASSET reader): one descriptor per id, `colliders` from revision 29. */
export interface ColliderCatalogue {
  has(id: string): boolean;
  descriptor(id: string): Promise<{ readonly colliders?: readonly unknown[] }>;
}

/**
 * Colliders per world.json asset index, the same table SHARD builds from the same catalogue version. An id missing from
 * the catalogue is walk-through here AND must be on the server too (a mismatch shows as corrections, never a crash).
 */
export async function buildColliderTable(
  m: WorldManifest,
  cat: ColliderCatalogue,
): Promise<LocalCollider[][]> {
  const table: LocalCollider[][] = new Array(m.assets.length);
  await Promise.all(m.assets.map(async (a) => {
    table[a.index] = cat.has(a.id) ? toLocal((await cat.descriptor(a.id)).colliders as Parameters<typeof toLocal>[0]) : [];
  }));
  for (let i = 0; i < table.length; i++) table[i] ??= [];
  return table;
}
