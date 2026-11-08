// Fetch + decode off the main thread (README §5.2 streaming). D24: no mesh is built any more; the worker hands back the
// chunk's LOD-0 tile (render/patch-tile.ts) plus the diagonal bits for the walk sampler. The main thread derives coarser
// LOD tiles from it; a chunk is refetched only when it must be drawn finer than the tile it kept.

import { decodeChunk } from './chunk-codec';
import { type ChunkTile, fullTile } from '../render/patch-tile';
import { packProps } from '../render/prop-layer-stride';

/** Either a URL the worker fetches, or bytes the main thread already fetched (ChunkStreamer.fetchBytes, transferred). */
export type ChunkRequest = { id: number; url: string } | { id: number; bytes: ArrayBuffer; fetchMs: number };

export interface ChunkResult {
  id: number;
  ok: true;
  cx: number;
  cz: number;
  originX: number;
  originZ: number;
  tile: ChunkTile; // LOD 0; tile.H (heights) is also the walk sampler's collision data
  diagonal: Uint8Array;
  /** Scatter instances, PROP_STRIDE floats each (prop-layer-stride.ts). */
  props: Float32Array;
  classStart: Uint32Array; // per-class instance offsets into props (packProps)
  dropped: number; // instances of a class this client does not know
  minY: number; // over ground and water posts
  maxY: number;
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

const FETCH_TIMEOUT_MS = 15_000;

self.onmessage = async (e: MessageEvent<ChunkRequest>) => {
  const req = e.data, id = req.id;
  try {
    const t0 = performance.now();
    let buf: ArrayBuffer, bakeMs = Number.NaN, fetchMs = 0;
    if ('bytes' in req) {
      buf = req.bytes; // fetched by the caller (fetchBytes): decode only
      fetchMs = req.fetchMs;
    } else {
      // A hung request must not hold a streaming slot for ever (review): abort after a timeout.
      const r = await fetch(req.url, { signal: AbortSignal.timeout(FETCH_TIMEOUT_MS) });
      if (!r.ok) throw new Error(`HTTP ${r.status}`);
      buf = await r.arrayBuffer();
      bakeMs = Number(r.headers.get('X-Terra-Bake-Ms') ?? 'NaN');
    }
    const chunk = decodeChunk(buf);
    const t1 = performance.now();
    if (!('bytes' in req)) fetchMs = t1 - t0;
    const tile = fullTile(chunk, true); // the decoded chunk is ours: the tile takes its arrays without copying
    let minY = Infinity, maxY = -Infinity;
    for (const v of chunk.heights) {
      if (v < minY) minY = v;
      if (v > maxY) maxY = v;
    }
    if (chunk.water) {
      for (const v of chunk.water) {
        if (v < minY) minY = v;
        if (v > maxY) maxY = v;
      }
    }
    const diagonal = chunk.diagonal.slice(); // own buffer: transferable on its own
    const { props, classStart, dropped } = packProps(chunk.instances);
    const t2 = performance.now();
    const msg: ChunkResult = {
      id, ok: true, cx: chunk.cx, cz: chunk.cz, originX: chunk.originX, originZ: chunk.originZ, tile, diagonal, props, classStart, dropped, minY, maxY,
      cells: chunk.cells, spacing: chunk.spacing, bytes: buf.byteLength, bakeMs, fetchMs, buildMs: t2 - t1,
    };
    const transfer: Transferable[] = [props.buffer, classStart.buffer, diagonal.buffer, tile.H.buffer, tile.G.buffer, tile.E.buffer, tile.F.buffer];
    if (tile.W) transfer.push(tile.W.buffer);
    if (tile.B) transfer.push(tile.B.buffer);
    (self as unknown as Worker).postMessage(msg, transfer);
  } catch (err) {
    const msg: ChunkError = { id, ok: false, error: String(err) };
    (self as unknown as Worker).postMessage(msg);
  }
};
