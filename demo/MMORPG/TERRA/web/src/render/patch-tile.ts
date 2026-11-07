// Per-LOD chunk tiles for the patch shaders (D24). A tile at LOD k (stride st = 2^k, r = n / st coarse cells) holds ONLY
// what the LOD-k patches read, so a far chunk costs ~1 KB of GPU memory instead of a full-resolution layer:
//  - H: posts at stride st, (r+1)², world y;
//  - G, A: ground colour (RGB565) and AO (u8) posts at stride st, (r+1)²; stored in the heights atlas as ONE exact float
//    (G + A · 65536: 24 bits, exact in float32);
//  - L: horizon posts at stride st, 8 bytes each (schema 3): the light atlas, RGBA8, two texels per post;
//  - E: skirt depth per edge segment, 4 × r: min of the LOD-0 posts along the segment (N, S, W, E), as the reference
//    mesh computes it;
//  - F: cell flags (surface | wet << 5 | diagonal << 7) of the fine cell at each coarse cell's origin, r² (the shader reads
//    the diagonal bit; colours come from G since schema 2);
//  - W, B (chunks with water): water posts at stride st, (r+1)²; per block a value: the shore level (max over its posts
//    whose water ≠ ground), NO_SHORE when drawn only for wet cells, NOT_DRAWN otherwise.
// Every part composes from a finer tile (pick posts and cells, min the edge segments, max/or the blocks), so a chunk keeps
// one source tile and derives coarser LODs on the CPU without a refetch. Pure TS: the worker, the renderer, the tests and
// the GPU parity tool all use it.

// Exact float32 values: the blocks live in Float32Arrays, and a float64 1e30 never equals its float32 copy.
export const NOT_DRAWN = Math.fround(1e30);
export const NO_SHORE = Math.fround(-1e30);

export interface ChunkTile {
  lod: number;
  n: number; // fine cells per chunk side
  r: number; // coarse cells per side at this LOD
  H: Float32Array;
  G: Uint16Array;
  A: Uint8Array;
  L: Uint8Array;
  E: Float32Array;
  F: Uint8Array;
  W: Float32Array | null;
  B: Float32Array | null;
}

export interface FullChunk {
  cells: number;
  heights: Float32Array;
  ground: Uint16Array;
  ao: Uint8Array;
  horizon: Uint8Array;
  diagonal: Uint8Array;
  surface: Uint8Array;
  wet: Uint8Array | null;
  water: Float32Array | null;
}

const bit = (bits: Uint8Array, k: number) => (bits[k >> 3]! >> (k & 7)) & 1;

/** The LOD-0 tile of a decoded chunk. <paramref>own</paramref>: the caller gives up c's arrays (the worker), no copies. */
export function fullTile(c: FullChunk, own = false): ChunkTile {
  const n = c.cells, pps = n + 1, h = c.heights;
  const F = new Uint8Array(n * n);
  for (let k = 0; k < n * n; k++) F[k] = (c.surface[k]! & 31) | ((c.wet ? bit(c.wet, k) : 0) << 5) | (bit(c.diagonal, k) << 7);
  const E = new Float32Array(4 * n);
  for (let s = 0; s < n; s++) {
    E[s] = Math.min(h[s]!, h[s + 1]!); // north, j = 0
    E[n + s] = Math.min(h[n * pps + s]!, h[n * pps + s + 1]!); // south, j = n
    E[2 * n + s] = Math.min(h[s * pps]!, h[(s + 1) * pps]!); // west, i = 0
    E[3 * n + s] = Math.min(h[s * pps + n]!, h[(s + 1) * pps + n]!); // east, i = n
  }
  let W: Float32Array | null = null, B: Float32Array | null = null;
  if (c.water && c.wet) {
    W = own ? c.water : c.water.slice();
    B = new Float32Array(n * n);
    const w = c.water;
    for (let j = 0; j < n; j++) {
      for (let i = 0; i < n; i++) {
        let level = -Infinity;
        for (const k of [j * pps + i, j * pps + i + 1, (j + 1) * pps + i, (j + 1) * pps + i + 1]) if (w[k] !== h[k]) level = Math.max(level, w[k]!);
        B[j * n + i] = level > -Infinity ? level : bit(c.wet, j * n + i) ? NO_SHORE : NOT_DRAWN;
      }
    }
  }
  return { lod: 0, n, r: n, H: own ? h : h.slice(), G: own ? c.ground : c.ground.slice(), A: own ? c.ao : c.ao.slice(),
    L: own ? c.horizon : c.horizon.slice(), E, F, W, B };
}

/** The tile at a coarser LOD k ≥ src.lod, derived from src. */
export function downsample(src: ChunkTile, k: number): ChunkTile {
  if (k < src.lod) throw new Error(`cannot refine a LOD-${src.lod} tile to LOD ${k}`);
  if (k === src.lod) return src;
  const f = 1 << (k - src.lod), rs = src.r, r = rs / f, ps = rs + 1;
  const H = new Float32Array((r + 1) * (r + 1));
  const G = new Uint16Array((r + 1) * (r + 1)), A = new Uint8Array((r + 1) * (r + 1)), L = new Uint8Array((r + 1) * (r + 1) * 8);
  for (let J = 0; J <= r; J++) {
    for (let I = 0; I <= r; I++) {
      const d = J * (r + 1) + I, s = J * f * ps + I * f;
      H[d] = src.H[s]!;
      G[d] = src.G[s]!;
      A[d] = src.A[s]!;
      L.set(src.L.subarray(s * 8, s * 8 + 8), d * 8);
    }
  }
  const E = new Float32Array(4 * r);
  for (let e = 0; e < 4; e++) {
    for (let s = 0; s < r; s++) {
      let m = Infinity;
      for (let q = 0; q < f; q++) m = Math.min(m, src.E[e * rs + s * f + q]!);
      E[e * r + s] = m;
    }
  }
  const F = new Uint8Array(r * r);
  for (let J = 0; J < r; J++) for (let I = 0; I < r; I++) F[J * r + I] = src.F[J * f * rs + I * f]!;
  let W: Float32Array | null = null, B: Float32Array | null = null;
  if (src.W && src.B) {
    W = new Float32Array((r + 1) * (r + 1));
    for (let J = 0; J <= r; J++) for (let I = 0; I <= r; I++) W[J * (r + 1) + I] = src.W[J * f * ps + I * f]!;
    B = new Float32Array(r * r);
    for (let J = 0; J < r; J++) {
      for (let I = 0; I < r; I++) {
        let level = -Infinity, drawn = false;
        for (let y = 0; y < f; y++) {
          for (let x = 0; x < f; x++) {
            const v = src.B[(J * f + y) * rs + I * f + x]!;
            if (v === NOT_DRAWN) continue;
            drawn = true;
            if (v !== NO_SHORE) level = Math.max(level, v);
          }
        }
        B[J * r + I] = level > -Infinity ? level : drawn ? NO_SHORE : NOT_DRAWN;
      }
    }
  }
  return { lod: k, n: src.n, r, H, G, A, L, E, F, W, B };
}

/** Atlas tile sizes at LOD k for n cells: heights (posts + 4 edge rows + ground colour/AO posts), light (2 RGBA texels per post), flags (cells), water (posts + block rows). */
export function tileDims(n: number, lod: number) {
  const r = n >> lod;
  return { r, hW: r + 1, hH: 2 * r + 6, lW: 2 * (r + 1), lH: r + 1, fW: r, fH: r, wW: r + 1, wH: 2 * r + 1 };
}

export interface PackedTile {
  h: Float32Array;
  f: Uint8Array;
  w: Float32Array | null;
  l: Uint8Array; // RGBA8, (2 (r+1)) × (r+1): horizons 0–3 then 4–7 of each post (the post's 8 bytes, in order)
}

/**
 * Packs a tile into the three atlas sub-images (row-major, width × height as tileDims). <paramref>out</paramref>: reused
 * buffers of exactly those sizes (the renderer keeps one set per LOD); omitted, fresh ones are allocated.
 */
export function packTile(t: ChunkTile, out?: { h: Float32Array; w: Float32Array }): PackedTile {
  const d = tileDims(t.n, t.lod), r = t.r;
  const h = out ? out.h : new Float32Array(d.hW * d.hH);
  h.set(t.H, 0);
  for (let e = 0; e < 4; e++) h.set(t.E.subarray(e * r, e * r + r), (r + 1 + e) * d.hW);
  for (let k = 0; k < t.G.length; k++) h[(r + 5) * d.hW + k] = t.G[k]! + t.A[k]! * 65536; // 24 bits, exact in float32
  const f = t.F; // the flags tile IS the sub-image (r × r): uploaded as is
  let w: Float32Array | null = null;
  if (t.W && t.B) {
    w = out ? out.w : new Float32Array(d.wW * d.wH);
    w.set(t.W, 0);
    for (let J = 0; J < r; J++) w.set(t.B.subarray(J * r, J * r + r), (r + 1 + J) * d.wW);
  }
  // The post's 8 horizon bytes, in order, ARE its two RGBA texels: the light tile is L itself.
  return { h, f, w, l: t.L };
}

/** Bytes a tile keeps on the CPU (the chunk's source tile). */
export function tileBytes(t: ChunkTile): number {
  return t.H.byteLength + t.G.byteLength + t.A.byteLength + t.L.byteLength + t.E.byteLength + t.F.byteLength + (t.W?.byteLength ?? 0) + (t.B?.byteLength ?? 0);
}
