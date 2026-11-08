// Chunk streaming around the camera (README §5.2): priority by distance, capped concurrency, unload with hysteresis, LOD
// rings with hysteresis (stride 2^k beyond each ring), per-frame upload cap, retry with backoff. Fetch and decode run in a
// worker pool. Each loaded chunk keeps ONE source tile (render/patch-tile.ts): LOD 0 while it is within LOD 2, LOD 3 beyond
// (~1 KB). A LOD change uploads a tile derived from it into the target LOD's atlas (D24); only a change to a LOD finer than
// the source refetches the chunk, and the old tile stays drawn until the new one is in (no hole).

import type { Scene } from '@babylonjs/core';
import { bundleChunkUrl, devBundleBase, type WorldManifest } from '../bundle/manifest';
import { getBit } from '../bundle/chunk-codec';
import type { ChunkError, ChunkRequest, ChunkResult } from '../bundle/chunk.worker';
import { cellHeight } from '../render/cell-triangles';
import { patchTriangles } from '../render/patch-layout';
import { type ChunkTile, downsample, tileBytes } from '../render/patch-tile';
import { type PatchSlot, TerrainPatches } from '../render/terrain-patch';
import type { PropChunkSet, PropSourceChunk } from '../render/prop-layer';

interface Loaded {
  slot: PatchSlot; // where and at which LOD it is drawn
  want: number; // the LOD it should be drawn at
  source: ChunkTile; // LOD 0 within SOURCE_KEEP_LOD, coarser beyond
  diagonal: Uint8Array | null; // LOD-0 diagonal bits while source is LOD 0: with source.H, the walk sampler's collision data
  box: Omit<PatchSlot, 'lod' | 'tile' | 'water'>;
  props: Float32Array; // scatter + dressing instances (PROP_STRIDE), grouped by class
  classStart: Uint32Array; // per-class instance offsets into props (packProps)
  cells: number;
  spacing: number;
  stamp: number; // unique per upload: a client layer built from this chunk's data rebuilds when it changes
}

/** What the near-ground layer (README §7.1 item 4b) reads at a point: see ChunkStreamer.groundInfo. */
export interface GroundInfo {
  y: number;
  /** Ground colour, gamma-space 0..1, bilinear between posts. */
  r: number;
  g: number;
  b: number;
  surface: number;
  wet: boolean;
  /** The chunk's upload stamp. */
  stamp: number;
}

interface Pending {
  key: number;
  t0: number;
  worker: number;
  /** A reload (ask B1): replaces the loaded chunk's data at its drawn LOD. */
  reload: boolean;
}

export interface StreamStats {
  loaded: number;
  inFlight: number;
  queued: number;
  gpuBytes: number;
  perLod: { chunks: number; gpuBytes: number; triangles: number }[];
  latenciesMs: number[]; // request → first frame drawn, most recent last
  failures: number;
  lastError: string | null;
  droppedProps: number; // instances of a class this client does not know (a newer C# class), never drawn
}

interface Candidate {
  key: number;
  d: number;
}

const WORKERS = 4;
const MAX_IN_FLIGHT = 8;
/** Timeout of a caller-fetched chunk (fetchBytes): the same as the worker's own fetch (chunk.worker.ts FETCH_TIMEOUT_MS). */
const CHUNK_FETCH_TIMEOUT_MS = 15_000;
const LATENCY_WINDOW = 256;
const MAX_LOD = 4;
/** Arrivals uploaded per frame: spreads a burst over frames instead of one long frame (M2). */
const MAX_UPLOADS_PER_FRAME = 3;
/** LOD changes re-tiled per frame (each a CPU downsample + three small texSubImage2D). */
const MAX_RETILES_PER_FRAME = 48;
/** A chunk keeps its full LOD-0 tile while drawn at this LOD or finer; beyond, only a tile at SOURCE_FAR_LOD (~1 KB). */
const SOURCE_KEEP_LOD = 2;
const SOURCE_FAR_LOD = 3;
/** LOD hysteresis: a chunk keeps its LOD until it is this far past a ring boundary (avoids flicker on a ring). */
const LOD_HYSTERESIS_M = 32;
const byDistance = (a: Candidate, b: Candidate) => a.d - b.d; // hoisted: no comparator closure per frame

export class ChunkStreamer implements PropChunkSet {
  viewDistanceM = 1500;
  /** Radius of the LOD-0 ring; ring k ends at lod0RadiusM × 2^k. */
  lod0RadiusM = 384;
  /** Called (throttled) when the host no longer knows the bundle (evicted, restarted): the caller re-POSTs /generate. */
  onBundleLost: () => void = () => {};
  readonly stats: StreamStats = {
    loaded: 0, inFlight: 0, queued: 0, gpuBytes: 0, perLod: [], latenciesMs: [], failures: 0, lastError: null, droppedProps: 0,
  };

  private readonly scene: Scene;
  private readonly patches: TerrainPatches;
  private readonly arrivals: ChunkResult[] = [];
  // Reused per frame: no per-frame arrays or closures (M2 allocation churn, review).
  private readonly wantedBuf: Candidate[] = [];
  private readonly refine: Candidate[] = []; // loaded chunks that must be refetched to be drawn finer
  private retiles = 0;
  private propsVer = 0;
  private readonly propView: PropSourceChunk = { originX: 0, originZ: 0, props: new Float32Array(0), classStart: new Uint32Array(1) };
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
  private readonly reloads = new Set<number>(); // loaded chunks to refetch (reload), issued before new chunks
  /**
   * The URL a chunk is fetched from. Overridable (DYNTR, ask B1: revisioned chunk URLs); read at request time, so a change
   * applies to the next request. Default: the dev host's bundle URL (the world view points it at its bundle base).
   */
  chunkUrlFor: (bundleId: string, cx: number, cz: number, build: string) => string =
    (id, cx, cz, build) => bundleChunkUrl(devBundleBase(id), cx, cz, build);
  /**
   * Optional: the caller fetches each chunk's bytes (CLINT D26: every network read through its persistent store). Called on
   * the main thread with the chunkUrlFor URL; null (default): the worker fetches. Timeout and retry/backoff stay here.
   */
  fetchBytes: ((url: string) => Promise<ArrayBuffer>) | null = null;
  private nextRequestId = 1;
  private nextStamp = 1;
  private generation = 0;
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

  constructor(scene: Scene, world: WorldManifest, patches: TerrainPatches) {
    this.scene = scene;
    this.patches = patches;
    for (let k = 0; k < WORKERS; k++) this.workers.push(this.spawnWorker(k));
    this.visitLoaded = (l, key) => {
      const d = distToChunk(this.camX, this.camZ, key % this.side, Math.floor(key / this.side), this.world.origin_m, this.chunkSize);
      if (d > this.keepM) {
        this.patches.release(l.slot);
        this.loaded.delete(key);
        this.propsVer++;
        return;
      }
      l.want = Math.min(this.lodFor(d, l.want), this.patches.maxLod);
      if (l.want === l.slot.lod) return;
      if (l.want < l.source.lod) {
        // Finer than the source: refetch, but only when the wanted atlas can take it (a full atlas would make the arrival
        // fall back, trim again and re-queue every frame: an endless refetch loop, review 2026-11-06).
        if (!this.inFlightKeys.has(key) && this.patches.hasFree(l.want)) this.refine.push(this.candidate(key, d));
      } else if (this.retiles < MAX_RETILES_PER_FRAME) {
        this.retiles++;
        this.retile(l);
      }
    };
    this.countLod = (l) => {
      const s = this.perLodBuf[l.slot.lod]!;
      s.chunks++;
      s.gpuBytes += tileBytes(l.source); // CPU bytes of the source tiles (the field keeps its panel name)
      s.triangles += patchTriangles(l.cells, l.slot.lod);
    };
    this.setWorld(world);
  }

  /** Switches to another bundle: everything loaded is dropped, results of the previous bundle are ignored. */
  setWorld(world: WorldManifest): void {
    // Refuse BEFORE dropping anything: a world this renderer cannot draw leaves the current one intact (review 2026-11-07).
    TerrainPatches.validateWorld(world.cells_per_chunk, Math.min(MAX_LOD, Math.log2(world.cells_per_chunk)), world.chunks_per_side);
    this.world = world;
    this.generation++;
    this.loaded.clear();
    this.propsVer++;
    this.arrivals.length = 0;
    this.pending.clear();
    this.uploading.clear();
    this.inFlightKeys.clear();
    this.retryAt.clear();
    this.reloads.clear();
    this.patches.setWorld(world.cells_per_chunk, world.spacing_m, Math.min(MAX_LOD, Math.log2(world.cells_per_chunk)), world.sea_level_m, world.chunks_per_side);
    this.stats.gpuBytes = this.patches.gpuBytes;
  }

  /**
   * Refetches a loaded chunk (its data changed under the same key, e.g. a new revision through chunkUrlFor) and keeps the
   * old tile drawn until the new one is uploaded: no hole, no flicker. The new data is drawn at the chunk's current LOD. A
   * request already in flight completes first, then the reload is issued. No-op when the chunk is not loaded.
   */
  reload(cx: number, cz: number): void {
    const side = this.world.chunks_per_side;
    if (cx < 0 || cz < 0 || cx >= side || cz >= side) return;
    const key = cz * side + cx;
    if (this.loaded.has(key)) this.reloads.add(key);
  }

  private request(key: number, now: number, reload: boolean): void {
    const w = this.world, side = w.chunks_per_side;
    const id = this.nextRequestId++;
    const worker = key % WORKERS;
    this.pending.set(id, { key, t0: now, worker, reload });
    this.inFlightKeys.add(key);
    const url = this.chunkUrlFor(w.bundle_id, key % side, Math.floor(key / side), w.build);
    const fetchBytes = this.fetchBytes;
    if (!fetchBytes) {
      const req: ChunkRequest = { id, url };
      this.workers[worker]!.postMessage(req);
      return;
    }
    // The caller's fetch (CLINT D26: its persistent store) on the main thread; the bytes go to the worker as a transfer and
    // the worker only decodes. Same timeout and backoff as the worker's own fetch: a failure takes the fail() path.
    let timer = 0;
    const timeout = new Promise<never>((_, reject) => {
      timer = setTimeout(() => reject(new Error(`timeout after ${CHUNK_FETCH_TIMEOUT_MS} ms`)), CHUNK_FETCH_TIMEOUT_MS) as unknown as number;
    });
    Promise.race([fetchBytes(url), timeout]).then((bytes) => {
      clearTimeout(timer);
      if (!this.pending.has(id) || this.workers.length === 0) return; // superseded (world switch) or disposed
      const req: ChunkRequest = { id, bytes, fetchMs: performance.now() - now };
      this.workers[worker]!.postMessage(req, [bytes]);
    }, (e: unknown) => {
      clearTimeout(timer);
      const p = this.pending.get(id);
      if (p) this.fail(id, p, String(e));
    });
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
    if (this.workers.length === 0) return; // disposed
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

    // Unload, and move the chunks that stay to their LOD (re-tile, or queue a refetch when finer than their source).
    this.poolUsed = 0;
    this.retiles = 0;
    this.refine.length = 0;
    this.loaded.forEach(this.visitLoaded);

    // Reloads first (a stale chunk is drawn until it arrives), then wanted chunks nearest first. Chunks in backoff wait.
    const now = performance.now();
    for (const key of this.reloads) {
      if (!this.loaded.has(key)) {
        this.reloads.delete(key);
        continue;
      }
      const retry = this.retryAt.get(key);
      if (this.inFlightKeys.has(key) || (retry && retry.at > now) || this.inFlightKeys.size >= MAX_IN_FLIGHT) continue;
      this.reloads.delete(key);
      this.request(key, now, true);
    }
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
        if (d <= this.viewDistanceM) wanted.push(this.candidate(key, d));
      }
    }
    wanted.sort(byDistance);
    this.refine.sort(byDistance);
    this.stats.queued = wanted.length + this.refine.length;

    // New chunks first (holes are worse than coarse LOD), then refinements.
    const total = wanted.length + this.refine.length;
    for (let q = 0; q < total && this.inFlightKeys.size < MAX_IN_FLIGHT; q++) {
      const item = q < wanted.length ? wanted[q]! : this.refine[q - wanted.length]!;
      this.request(item.key, now, false);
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
    this.patches.update(size);
  }

  get propsVersion(): number {
    return this.propsVer;
  }

  /** Visits every loaded chunk's scatter instances (one reused view object: no allocation per chunk). */
  forEachProps(cb: (c: PropSourceChunk) => void): void {
    const v = this.propView;
    this.loaded.forEach((l) => {
      v.originX = l.box.originX;
      v.originZ = l.box.originZ;
      v.props = l.props;
      v.classStart = l.classStart;
      cb(v);
    });
  }

  get triangles(): number {
    let t = 0;
    this.loaded.forEach((l) => (t += patchTriangles(l.cells, l.slot.lod)));
    return t;
  }

  /**
   * Height of the collision surface at world (x, z): the LOD-0 triangle chosen by the cell's diagonal bit (D7), or NaN if
   * that chunk is not loaded. The editor's own sampler for the walk camera, not MOTOR.
   */
  groundAt(x: number, z: number): number {
    const w = this.world;
    const size = w.cells_per_chunk * w.spacing_m;
    const cx = Math.floor((x - w.origin_m) / size), cz = Math.floor((z - w.origin_m) / size);
    if (cx < 0 || cz < 0 || cx >= w.chunks_per_side || cz >= w.chunks_per_side) return NaN;
    const l = this.loaded.get(cz * w.chunks_per_side + cx);
    if (!l || !l.diagonal || l.source.lod !== 0) return NaN;
    return sampleGround(l.source.H, l.diagonal, l.cells, l.spacing, x - l.box.originX, z - l.box.originZ);
  }

  /**
   * Ground at world (x, z) for the near-ground layer: collision height, ground colour, surface and wet flag of the LOD-0
   * source. False when that chunk is not loaded or keeps only a coarse source (beyond SOURCE_KEEP_LOD).
   */
  groundInfo(x: number, z: number, out: GroundInfo): boolean {
    const w = this.world;
    const size = w.cells_per_chunk * w.spacing_m;
    const cx = Math.floor((x - w.origin_m) / size), cz = Math.floor((z - w.origin_m) / size);
    if (cx < 0 || cz < 0 || cx >= w.chunks_per_side || cz >= w.chunks_per_side) return false;
    const l = this.loaded.get(cz * w.chunks_per_side + cx);
    if (!l || !l.diagonal || l.source.lod !== 0) return false;
    const t = l.source, n = l.cells, pps = n + 1;
    const lx = x - l.box.originX, lz = z - l.box.originZ;
    out.y = sampleGround(t.H, l.diagonal, n, l.spacing, lx, lz);
    const gx = lx / l.spacing, gz = lz / l.spacing;
    const i = Math.min(n - 1, Math.max(0, Math.floor(gx))), j = Math.min(n - 1, Math.max(0, Math.floor(gz)));
    const fx = Math.min(1, Math.max(0, gx - i)), fz = Math.min(1, Math.max(0, gz - j));
    const f = t.F[j * n + i]!;
    out.surface = f & 31;
    out.wet = ((f >> 5) & 1) === 1;
    const g = t.G, k = j * pps + i;
    const w00 = (1 - fx) * (1 - fz), w10 = fx * (1 - fz), w01 = (1 - fx) * fz, w11 = fx * fz;
    const c00 = g[k]!, c10 = g[k + 1]!, c01 = g[k + pps]!, c11 = g[k + pps + 1]!;
    out.r = (w00 * (c00 >> 11) + w10 * (c10 >> 11) + w01 * (c01 >> 11) + w11 * (c11 >> 11)) / 31;
    out.g = (w00 * ((c00 >> 5) & 63) + w10 * ((c10 >> 5) & 63) + w01 * ((c01 >> 5) & 63) + w11 * ((c11 >> 5) & 63)) / 63;
    out.b = (w00 * (c00 & 31) + w10 * (c10 & 31) + w01 * (c01 & 31) + w11 * (c11 & 31)) / 31;
    out.stamp = l.stamp;
    return true;
  }

  /** The scatter instances of the chunk holding world (x, z), or null when it is not loaded (one reused view object). */
  chunkPropsAt(x: number, z: number): PropSourceChunk | null {
    const w = this.world;
    const size = w.cells_per_chunk * w.spacing_m;
    const cx = Math.floor((x - w.origin_m) / size), cz = Math.floor((z - w.origin_m) / size);
    if (cx < 0 || cz < 0 || cx >= w.chunks_per_side || cz >= w.chunks_per_side) return null;
    const l = this.loaded.get(cz * w.chunks_per_side + cx);
    if (!l) return null;
    const v = this.propView;
    v.originX = l.box.originX;
    v.originZ = l.box.originZ;
    v.props = l.props;
    v.classStart = l.classStart;
    return v;
  }

  /** The upload stamp of the chunk holding world (x, z) while it has a LOD-0 source, else 0. */
  groundStamp(x: number, z: number): number {
    const w = this.world;
    const size = w.cells_per_chunk * w.spacing_m;
    const cx = Math.floor((x - w.origin_m) / size), cz = Math.floor((z - w.origin_m) / size);
    if (cx < 0 || cz < 0 || cx >= w.chunks_per_side || cz >= w.chunks_per_side) return 0;
    const l = this.loaded.get(cz * w.chunks_per_side + cx);
    return l && l.diagonal && l.source.lod === 0 ? l.stamp : 0;
  }

  /**
   * Stops streaming for good: the workers are terminated and every request and loaded chunk is dropped (late results are
   * ignored: their request is gone). The patches' GPU resources belong to TerrainPatches.dispose.
   */
  dispose(): void {
    for (const w of this.workers) {
      w.onmessage = null;
      w.onerror = null;
      w.onmessageerror = null;
      w.terminate();
    }
    this.workers.length = 0;
    this.loaded.clear();
    this.pending.clear();
    this.uploading.clear();
    this.inFlightKeys.clear();
    this.arrivals.length = 0;
    this.reloads.clear();
    this.retryAt.clear();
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
    if (p.reload && this.loaded.has(p.key)) this.reloads.add(p.key); // retried after the backoff; the old data stays drawn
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

  /** Uploads an arrival (new chunk, or a refetch to draw finer). Returns false when dropped (out of range, stale, atlases full). */
  private upload(res: ChunkResult): boolean {
    const p = this.uploading.get(res.id);
    if (!p) return false;
    this.uploading.delete(res.id);
    this.inFlightKeys.delete(p.key);
    const d = distToChunk(this.camX, this.camZ, p.key % this.side, Math.floor(p.key / this.side), this.world.origin_m, this.chunkSize);
    if (d > this.keepM) return false; // left the view while it was in flight
    const old = this.loaded.get(p.key);
    if (p.reload && !old) return false; // unloaded while the reload was in flight
    const want = Math.min(old ? this.lodFor(d, old.want) : this.lodFor(d), this.patches.maxLod);
    const box = {
      originX: res.originX, originZ: res.originZ, minY: res.minY, maxY: res.maxY, cx: p.key % this.side, cz: Math.floor(p.key / this.side),
    };
    // A refine arrival (old exists) goes to its wanted atlas only, never a fallback; a new chunk may fall back coarser.
    // A reload replaces the data at the drawn LOD; with that atlas full it takes over the old tile (released and re-uploaded
    // before the next render, so nothing is ever missing on screen). The next visit moves it to its wanted LOD as usual.
    const placeLod = p.reload && old ? old.slot.lod : want;
    const inPlace = p.reload && !!old && !this.patches.hasFree(placeLod);
    if (inPlace) this.patches.release(old!.slot);
    const slot = this.patches.place(res.tile, placeLod, box, old && !inPlace ? old.slot : null, !!old);
    if (!slot) {
      if (!old) this.fail(res.id, p, 'terrain atlases full');
      return false;
    }
    const l: Loaded = { slot, want, source: res.tile, diagonal: res.diagonal, box, props: res.props, classStart: res.classStart, cells: res.cells, spacing: res.spacing,
      stamp: this.nextStamp++ };
    this.stats.droppedProps += res.dropped;
    this.propsVer++;
    this.trimSource(l);
    this.loaded.set(p.key, l);
    if (!old) {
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

  /** Draws a loaded chunk at its wanted LOD from its source tile (the old tile stays until the new one is uploaded). */
  private retile(l: Loaded): void {
    // Only when the wanted atlas has room: otherwise place() would fall back coarser, and redo it every frame.
    if (!this.patches.hasFree(l.want)) return;
    const slot = this.patches.place(l.source, l.want, l.box, l.slot);
    if (slot) {
      l.slot = slot;
      this.trimSource(l);
    }
  }

  /**
   * Beyond SOURCE_KEEP_LOD a chunk keeps only a SOURCE_FAR_LOD tile: ~1 KB instead of ~22 KB. Decided on the WANTED LOD,
   * not the drawn one: a chunk drawn coarser because its atlas was full must keep the data to be drawn as wanted later.
   */
  private trimSource(l: Loaded): void {
    if (l.want > SOURCE_KEEP_LOD && l.source.lod < SOURCE_FAR_LOD) {
      l.source = downsample(l.source, SOURCE_FAR_LOD);
      l.diagonal = null;
    }
  }

  /** A pooled candidate record: reused frame after frame instead of one object per candidate per frame. */
  private candidate(key: number, d: number): Candidate {
    let c = this.candidatePool[this.poolUsed];
    if (!c) {
      c = { key: 0, d: 0 };
      this.candidatePool.push(c);
    }
    this.poolUsed++;
    c.key = key;
    c.d = d;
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
