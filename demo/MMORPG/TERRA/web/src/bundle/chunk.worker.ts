// Fetch + decode + mesh build off the main thread (README §5.2 streaming). Arrays come back as transferables.
// The streamer routes a chunk to the same worker every time, so a small decoded-chunk cache here serves LOD changes
// without refetching or re-decoding (review).

import { buildTerrainArrays, buildWaterPositions } from '../render/terrain-mesh';
import { type ChunkData, decodeChunk } from './chunk-codec';

export interface ChunkRequest {
  id: number;
  url: string;
  palette: number[][];
  lod: number;
  seaLevel: number;
}

export interface ChunkResult {
  id: number;
  ok: true;
  cx: number;
  cz: number;
  originX: number;
  originZ: number;
  positions: Float32Array;
  normals: Float32Array;
  colors: Float32Array;
  triangles: number;
  lod: number;
  water: Float32Array | null; // chunk-local water surface triangles, or null when dry / too far
  // LOD-0 collision data for the walk camera; only sent for LOD ≤ 1 (the walk camera is never farther out).
  heights: Float32Array | null;
  diagonal: Uint8Array | null;
  cells: number;
  spacing: number;
  bytes: number;
  bakeMs: number;
  fetchMs: number;
  buildMs: number;
}

export interface ChunkError {
  id: number;
  ok: false;
  error: string;
}

const CACHE_CHUNKS = 48;
const FETCH_TIMEOUT_MS = 15_000;
const cache = new Map<string, { chunk: ChunkData; bytes: number; bakeMs: number }>(); // insertion order = LRU order

self.onmessage = async (e: MessageEvent<ChunkRequest | { clear: true }>) => {
  if ('clear' in e.data) {
    cache.clear();
    return;
  }
  const { id, url, palette, lod } = e.data;
  try {
    const t0 = performance.now();
    let entry = cache.get(url);
    if (entry) {
      cache.delete(url); // refresh LRU position
    } else {
      // A hung request must not hold a streaming slot for ever (review): abort after a timeout.
      const r = await fetch(url, { signal: AbortSignal.timeout(FETCH_TIMEOUT_MS) });
      if (!r.ok) throw new Error(`HTTP ${r.status}`);
      const buf = await r.arrayBuffer();
      entry = { chunk: decodeChunk(buf), bytes: buf.byteLength, bakeMs: Number(r.headers.get('X-Terra-Bake-Ms') ?? 'NaN') };
    }
    cache.set(url, entry);
    if (cache.size > CACHE_CHUNKS) cache.delete(cache.keys().next().value!);
    const t1 = performance.now();
    const chunk = entry.chunk;
    const a = buildTerrainArrays(chunk, palette, lod);
    const water = lod <= 3 ? buildWaterPositions(chunk, lod) : null; // lakes stay visible to ~3 km
    // Collision data is copied, not transferred: the cached chunk keeps its own arrays.
    const heights = lod <= 1 ? chunk.heights.slice() : null;
    const diagonal = lod <= 1 ? chunk.diagonal.slice() : null;
    const t2 = performance.now();
    const msg: ChunkResult = {
      id,
      ok: true,
      cx: chunk.cx,
      cz: chunk.cz,
      originX: chunk.originX,
      originZ: chunk.originZ,
      positions: a.positions,
      normals: a.normals,
      colors: a.colors,
      triangles: a.triangles,
      lod,
      water,
      heights,
      diagonal,
      cells: chunk.cells,
      spacing: chunk.spacing,
      bytes: entry.bytes,
      bakeMs: entry.bakeMs,
      fetchMs: t1 - t0,
      buildMs: t2 - t1,
    };
    const transfer: Transferable[] = [a.positions.buffer, a.normals.buffer, a.colors.buffer];
    if (water) transfer.push(water.buffer);
    if (heights) transfer.push(heights.buffer);
    if (diagonal) transfer.push(diagonal.buffer);
    (self as unknown as Worker).postMessage(msg, transfer);
  } catch (err) {
    const msg: ChunkError = { id, ok: false, error: String(err) };
    (self as unknown as Worker).postMessage(msg);
  }
};
