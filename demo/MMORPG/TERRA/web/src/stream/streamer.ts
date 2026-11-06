// Chunk streaming around the camera (README §5.2): priority by distance, capped concurrency, unload with hysteresis, LOD
// rings with hysteresis (stride 2^k beyond each ring), per-frame upload cap, retry with backoff. Fetch, decode and mesh
// build run in a worker pool (a chunk always goes to the same worker, which keeps a small decoded-chunk cache, so a LOD
// change does not refetch); the main thread only creates Babylon meshes. A LOD change keeps the old mesh until the new
// one is ready (no hole).

import { Mesh, type Scene, type StandardMaterial, VertexData } from '@babylonjs/core';
import { chunkUrl, type WorldManifest } from '../api';
import { getBit } from '../bundle/chunk-codec';
import type { ChunkError, ChunkRequest, ChunkResult } from '../bundle/chunk.worker';
import { cellHeight } from '../render/cell-triangles';

interface Loaded {
  mesh: Mesh;
  water: Mesh | null;
  lod: number;
  gpuBytes: number;
  triangles: number;
  originX: number;
  originZ: number;
  // LOD-0 collision data for the ground sampler; kept only while the chunk is at LOD ≤ 1 (review: JS heap at 8 km).
  heights: Float32Array | null;
  diagonal: Uint8Array | null;
  cells: number;
  spacing: number;
}

interface Pending {
  key: number;
  lod: number;
  t0: number;
  isNew: boolean;
  worker: number;
}

export interface StreamStats {
  loaded: number;
  inFlight: number;
  queued: number;
  gpuBytes: number;
  perLod: { chunks: number; gpuBytes: number; triangles: number }[];
  latenciesMs: number[]; // request → first frame drawn (new chunks only), most recent last
  failures: number;
  lastError: string | null;
}

interface Candidate {
  key: number;
  d: number;
  lod: number;
}

const WORKERS = 4;
const MAX_IN_FLIGHT = 8;
const LATENCY_WINDOW = 256;
const MAX_LOD = 4;
/** Mesh creations (GPU uploads) per frame: spreads a burst of arrivals over frames instead of one long frame (M2). */
const MAX_UPLOADS_PER_FRAME = 3;
/** LOD hysteresis: a chunk keeps its LOD until it is this far past a ring boundary (review: refetch storms on a ring). */
const LOD_HYSTERESIS_M = 32;
const byDistance = (a: Candidate, b: Candidate) => a.d - b.d; // hoisted: no comparator closure per frame

export class ChunkStreamer {
  viewDistanceM = 1500;
  /** Radius of the LOD-0 ring; ring k ends at lod0RadiusM × 2^k. */
  lod0RadiusM = 384;
  /** Called (throttled) when the host no longer knows the bundle (evicted, restarted): the caller re-POSTs /generate. */
  onBundleLost: () => void = () => {};
  readonly stats: StreamStats = {
    loaded: 0, inFlight: 0, queued: 0, gpuBytes: 0, perLod: [], latenciesMs: [], failures: 0, lastError: null,
  };

  private readonly scene: Scene;
  private readonly material: StandardMaterial;
  private readonly waterMaterial: StandardMaterial;
  private readonly arrivals: ChunkResult[] = [];
  // Reused per frame: no per-frame arrays or closures (M2 allocation churn, review).
  private readonly wantedBuf: Candidate[] = [];
  private readonly relodBuf: Candidate[] = [];
  private readonly candidatePool: Candidate[] = [];
  private poolUsed = 0;
  private readonly perLodBuf = Array.from({ length: MAX_LOD + 1 }, () => ({ chunks: 0, gpuBytes: 0, triangles: 0 }));
  private world!: WorldManifest;
  private readonly workers: Worker[] = [];
  private readonly loaded = new Map<number, Loaded>();
  private readonly pending = new Map<number, Pending>(); // request id → request, until the worker answers
  private readonly uploading = new Map<number, Pending>(); // answered, waiting for an upload slot
  private readonly inFlightKeys = new Set<number>();
  private readonly retryAt = new Map<number, { at: number; count: number }>(); // backoff per failing chunk
  private nextRequestId = 1;
  private generation = 0;
  private palette: number[][] = [];
  private lastLostAt = -1e9;
  // Per-frame scratch for the forEach visitors (fields, so the visitors are allocated once).
  private camX = 0;
  private camY = 0;
  private camZ = 0;
  private keepM = 0;
  private chunkSize = 0;
  private side = 0;
  private readonly visitLoaded: (l: Loaded, key: number) => void;
  private readonly countLod: (l: Loaded) => void;

  constructor(scene: Scene, material: StandardMaterial, waterMaterial: StandardMaterial, world: WorldManifest) {
    this.scene = scene;
    this.material = material;
    this.waterMaterial = waterMaterial;
    for (let k = 0; k < WORKERS; k++) this.workers.push(this.spawnWorker(k));
    this.visitLoaded = (l, key) => {
      const d = distToChunk(this.camX, this.camZ, key % this.side, Math.floor(key / this.side), this.world.origin_m, this.chunkSize);
      if (d > this.keepM) {
        this.disposeLoaded(l);
        this.loaded.delete(key);
        return;
      }
      const want = this.lodFor(d, l.lod);
      if (want !== l.lod && !this.inFlightKeys.has(key)) this.relodBuf.push(this.candidate(key, d, want));
    };
    this.countLod = (l) => {
      const s = this.perLodBuf[l.lod]!;
      s.chunks++;
      s.gpuBytes += l.gpuBytes;
      s.triangles += l.triangles;
    };
    this.setWorld(world);
  }

  /** Switches to another bundle: everything loaded is dropped, results of the previous bundle are ignored. */
  setWorld(world: WorldManifest): void {
    this.world = world;
    this.generation++;
    this.loaded.forEach((l) => this.disposeLoaded(l));
    this.loaded.clear();
    this.arrivals.length = 0;
    this.pending.clear();
    this.uploading.clear();
    this.inFlightKeys.clear();
    this.retryAt.clear();
    this.stats.gpuBytes = 0;
    this.palette = [];
    for (const s of world.surfaces) this.palette[s.id] = hexToRgb(s.color);
    for (const w of this.workers) w.postMessage({ clear: true }); // drop the workers' decoded-chunk caches
  }

  /**
   * LOD for a distance, with hysteresis around ring boundaries when the chunk already has a LOD. The distance is 3D (eye
   * height counts), so flying high does not keep everything below at LOD 0.
   */
  lodFor(distanceM: number, current = -1): number {
    const raw = this.rawLod(distanceM);
    if (current < 0) return raw;
    const near = this.rawLod(Math.max(0, distanceM - LOD_HYSTERESIS_M));
    const far = this.rawLod(distanceM + LOD_HYSTERESIS_M);
    return current >= near && current <= far ? current : raw;
  }

  private rawLod(distanceM: number): number {
    const d = Math.sqrt(distanceM * distanceM + this.camY * this.camY);
    let lod = 0;
    let r = this.lod0RadiusM;
    while (d > r && lod < MAX_LOD) {
      lod++;
      r *= 2;
    }
    return Math.min(lod, Math.log2(this.world.cells_per_chunk));
  }

  /** Called once per frame with the camera's world position. */
  update(camX: number, camY: number, camZ: number): void {
    const w = this.world;
    this.camX = camX;
    this.camY = Math.max(0, camY - w.sea_level_m);
    this.camZ = camZ;
    this.chunkSize = w.cells_per_chunk * w.spacing_m;
    this.side = w.chunks_per_side;
    this.keepM = this.viewDistanceM + this.chunkSize; // unload hysteresis: one chunk beyond the load radius
    const size = this.chunkSize;
    const side = this.side;

    // Uploads first, capped per frame; arrivals already out of range are dropped instead of uploaded.
    for (let u = 0; u < MAX_UPLOADS_PER_FRAME && this.arrivals.length > 0; ) {
      if (this.upload(this.arrivals.shift()!)) u++;
    }

    // Unload, and collect LOD changes for chunks that stay.
    this.relodBuf.length = 0;
    this.poolUsed = 0;
    this.loaded.forEach(this.visitLoaded);

    // Wanted, nearest first. Chunks in backoff are skipped until their retry time.
    const now = performance.now();
    const r = Math.ceil(this.viewDistanceM / size) + 1;
    const ccx = Math.floor((camX - w.origin_m) / size);
    const ccz = Math.floor((camZ - w.origin_m) / size);
    const wanted = this.wantedBuf;
    wanted.length = 0;
    for (let cz = Math.max(0, ccz - r); cz <= Math.min(side - 1, ccz + r); cz++) {
      for (let cx = Math.max(0, ccx - r); cx <= Math.min(side - 1, ccx + r); cx++) {
        const key = cz * side + cx;
        if (this.loaded.has(key) || this.inFlightKeys.has(key)) continue;
        const retry = this.retryAt.get(key);
        if (retry && retry.at > now) continue;
        const d = distToChunk(camX, camZ, cx, cz, w.origin_m, size);
        if (d <= this.viewDistanceM) wanted.push(this.candidate(key, d, this.lodFor(d)));
      }
    }
    wanted.sort(byDistance);
    this.relodBuf.sort(byDistance);
    const relod = this.relodBuf;
    this.stats.queued = wanted.length + relod.length;

    // New chunks first (holes are worse than coarse LOD), then LOD refinements.
    const total = wanted.length + relod.length;
    for (let q = 0; q < total; q++) {
      if (this.inFlightKeys.size >= MAX_IN_FLIGHT) break;
      const item = q < wanted.length ? wanted[q]! : relod[q - wanted.length]!;
      const id = this.nextRequestId++;
      const worker = item.key % WORKERS; // same chunk → same worker → its decoded-chunk cache serves LOD changes
      this.pending.set(id, { key: item.key, lod: item.lod, t0: now, isNew: !this.loaded.has(item.key), worker });
      this.inFlightKeys.add(item.key);
      const req: ChunkRequest = {
        id,
        url: chunkUrl(w.bundle_id, item.key % side, Math.floor(item.key / side), w.build),
        palette: this.palette,
        lod: item.lod,
        seaLevel: w.sea_level_m,
      };
      this.workers[worker]!.postMessage(req);
    }
    this.stats.inFlight = this.inFlightKeys.size;
    this.stats.loaded = this.loaded.size;
    for (const s of this.perLodBuf) {
      s.chunks = 0;
      s.gpuBytes = 0;
      s.triangles = 0;
    }
    this.loaded.forEach(this.countLod);
    this.stats.perLod = this.perLodBuf;
  }

  get triangles(): number {
    let t = 0;
    this.loaded.forEach((l) => (t += l.triangles));
    return t;
  }

  /**
   * Height of the collision surface at world (x, z): the LOD-0 triangle chosen by the cell's diagonal bit (D7), or NaN if
   * that chunk is not loaded with collision data. The editor's own sampler for the walk camera, not MOTOR.
   */
  groundAt(x: number, z: number): number {
    const w = this.world;
    const size = w.cells_per_chunk * w.spacing_m;
    const cx = Math.floor((x - w.origin_m) / size), cz = Math.floor((z - w.origin_m) / size);
    if (cx < 0 || cz < 0 || cx >= w.chunks_per_side || cz >= w.chunks_per_side) return NaN;
    const l = this.loaded.get(cz * w.chunks_per_side + cx);
    if (!l || !l.heights || !l.diagonal) return NaN;
    return sampleGround(l.heights, l.diagonal, l.cells, l.spacing, x - l.originX, z - l.originZ);
  }

  private spawnWorker(index: number): Worker {
    const w = new Worker(new URL('../bundle/chunk.worker.ts', import.meta.url), { type: 'module' });
    w.onmessage = (e: MessageEvent<ChunkResult | ChunkError>) => this.onResult(e.data);
    // A crashed worker must not hold its slots for ever (review): fail its pending requests and replace it.
    w.onerror = (e) => this.onWorkerCrash(index, `worker crashed: ${e.message}`);
    w.onmessageerror = () => this.onWorkerCrash(index, 'worker message could not be deserialised');
    return w;
  }

  private onWorkerCrash(index: number, why: string): void {
    this.pending.forEach((p, id) => {
      if (p.worker === index) this.fail(id, p, why);
    });
    this.workers[index]?.terminate();
    this.workers[index] = this.spawnWorker(index);
  }

  private fail(id: number, p: Pending, why: string): void {
    this.pending.delete(id);
    this.inFlightKeys.delete(p.key);
    const prev = this.retryAt.get(p.key);
    const count = (prev?.count ?? 0) + 1;
    this.retryAt.set(p.key, { at: performance.now() + Math.min(30_000, 500 * 2 ** (count - 1)), count });
    this.stats.failures++;
    this.stats.lastError = why;
    if (/HTTP 404/.test(why) && performance.now() - this.lastLostAt > 2000) {
      this.lastLostAt = performance.now();
      this.onBundleLost();
    }
  }

  private onResult(res: ChunkResult | ChunkError): void {
    const p = this.pending.get(res.id);
    if (!p) return; // a previous bundle's result
    if (!res.ok) {
      this.fail(res.id, p, res.error); // not into `uploading`: that leaked one entry per failure (review)
      return;
    }
    this.pending.delete(res.id);
    this.retryAt.delete(p.key);
    this.uploading.set(res.id, p); // stays "in flight" until uploaded, so it is not requested twice
    this.arrivals.push(res);
  }

  private disposeLoaded(l: Loaded): void {
    l.mesh.dispose();
    l.water?.dispose();
    this.stats.gpuBytes -= l.gpuBytes;
  }

  /** Creates the meshes of an arrival. Returns false when the arrival was dropped (out of range or stale). */
  private upload(res: ChunkResult): boolean {
    const p = this.uploading.get(res.id);
    if (!p) return false;
    this.uploading.delete(res.id);
    this.inFlightKeys.delete(p.key);
    if (distToChunk(this.camX, this.camZ, p.key % this.side, Math.floor(p.key / this.side), this.world.origin_m, this.chunkSize) > this.keepM) {
      return false; // left the view while it was being built: uploading it would only dispose it next frame
    }

    const mesh = new Mesh(`chunk_${res.cx}_${res.cz}`, this.scene);
    const vd = new VertexData();
    vd.positions = res.positions;
    vd.normals = res.normals;
    vd.colors = res.colors;
    vd.applyToMesh(mesh, false);
    mesh.isUnIndexed = true; // non-indexed triangles: without this Babylon issues drawElements with no indices and draws nothing
    mesh.material = this.material;
    // Chunk origin in double; useLargeWorldRendering keeps the world matrix in 64 bits and renders camera-relative (D6).
    mesh.position.set(res.originX, 0, res.originZ);
    mesh.freezeWorldMatrix();
    mesh.isPickable = false;
    mesh.geometry?.clearCachedData(); // drop the CPU copy of the vertex data: bounds are computed, the GPU holds the rest
    let gpuBytes = res.positions.byteLength + res.normals.byteLength + res.colors.byteLength;

    let water: Mesh | null = null;
    if (res.water) {
      water = new Mesh(`water_${res.cx}_${res.cz}`, this.scene);
      const wd = new VertexData();
      wd.positions = res.water;
      wd.applyToMesh(water, false);
      water.isUnIndexed = true;
      water.material = this.waterMaterial;
      water.position.set(res.originX, 0, res.originZ);
      water.freezeWorldMatrix();
      water.isPickable = false;
      water.geometry?.clearCachedData();
      gpuBytes += res.water.byteLength;
    }

    const old = this.loaded.get(p.key);
    if (old) this.disposeLoaded(old);
    this.loaded.set(p.key, {
      mesh, water, lod: res.lod, gpuBytes, triangles: res.triangles, originX: res.originX, originZ: res.originZ,
      heights: res.heights, diagonal: res.diagonal, cells: res.cells, spacing: res.spacing,
    });
    this.stats.gpuBytes += gpuBytes;

    if (p.isNew) {
      const gen = this.generation;
      const t0 = p.t0;
      this.scene.onAfterRenderObservable.addOnce(() => {
        if (gen !== this.generation) return;
        const lat = this.stats.latenciesMs;
        lat.push(performance.now() - t0);
        if (lat.length > LATENCY_WINDOW) lat.shift();
      });
    }
    return true;
  }

  /** A pooled candidate record: reused frame after frame instead of one object per candidate per frame. */
  private candidate(key: number, d: number, lod: number): Candidate {
    let c = this.candidatePool[this.poolUsed];
    if (!c) {
      c = { key: 0, d: 0, lod: 0 };
      this.candidatePool.push(c);
    }
    this.poolUsed++;
    c.key = key;
    c.d = d;
    c.lod = lod;
    return c;
  }
}

/** Collision-surface height at chunk-local (lx, lz) from LOD-0 heights + diagonal bits. Pure: unit-tested against the mesh. */
export function sampleGround(heights: Float32Array, diagonal: Uint8Array, cells: number, spacing: number, lx: number, lz: number): number {
  const n = cells, pps = n + 1;
  const gx = lx / spacing, gz = lz / spacing;
  const i = Math.min(n - 1, Math.max(0, Math.floor(gx))), j = Math.min(n - 1, Math.max(0, Math.floor(gz)));
  const h = heights;
  return cellHeight(h[j * pps + i]!, h[j * pps + i + 1]!, h[(j + 1) * pps + i]!, h[(j + 1) * pps + i + 1]!, getBit(diagonal, j * n + i), gx - i, gz - j);
}

/** 2D distance from the camera to the nearest point of a chunk's square. */
export function distToChunk(x: number, z: number, cx: number, cz: number, origin: number, size: number): number {
  const x0 = origin + cx * size, z0 = origin + cz * size;
  const dx = Math.max(x0 - x, 0, x - (x0 + size));
  const dz = Math.max(z0 - z, 0, z - (z0 + size));
  return Math.sqrt(dx * dx + dz * dz); // not Math.hypot: V8 allocates for its rest arguments (heap profile, M2)
}

function hexToRgb(hex: string): number[] {
  const v = parseInt(hex.replace('#', ''), 16);
  return [((v >> 16) & 255) / 255, ((v >> 8) & 255) / 255, (v & 255) / 255];
}
