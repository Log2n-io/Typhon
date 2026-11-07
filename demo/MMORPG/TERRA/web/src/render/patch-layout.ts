// Patch layouts and the per-cell flag byte shared by the terrain and water patch shaders (D24). No Babylon here: the worker
// packs flags, the tests and the GPU parity tool build the same patches the renderer draws.

/** Surface id (bits 0–4), wet (bit 5), LOD-0 diagonal (bit 7): one byte per cell, row-major like the chunk's arrays. */
export function packCellFlags(surface: Uint8Array, diagonal: Uint8Array, wet: Uint8Array | null, cells: number): Uint8Array {
  const out = new Uint8Array(cells * cells);
  for (let k = 0; k < out.length; k++) {
    const d = (diagonal[k >> 3]! >> (k & 7)) & 1;
    const w = wet ? (wet[k >> 3]! >> (k & 7)) & 1 : 0;
    out[k] = (surface[k]! & 31) | (w << 5) | (d << 7);
  }
  return out;
}

/** Terrain patch vertex codes for one LOD, in draw order: (I, J, t·3 + k) per cell, then skirts (segment, edge, 6 + t·3 + k). */
export function buildPatchPositions(n: number, lod: number): Float32Array {
  const st = 1 << lod, m = n / st;
  const pos = new Float32Array((m * m * 6 + 4 * m * 6) * 3);
  let p = 0;
  for (let J = 0; J < m; J++) {
    for (let I = 0; I < m; I++) {
      for (let code = 0; code < 6; code++) {
        pos[p++] = I;
        pos[p++] = J;
        pos[p++] = code;
      }
    }
  }
  // Skirts at EVERY LOD, LOD 0 included: at a LOD 0 | LOD 1 border on convex ground the fine edge rises above the coarse one,
  // and only a skirt hanging from the fine edge closes that sliver (dashed cracks on slopes, Loïc 2026-11-07).
  {
    for (let edge = 0; edge < 4; edge++) {
      for (let seg = 0; seg < m; seg++) {
        for (let code = 6; code < 12; code++) {
          pos[p++] = seg;
          pos[p++] = edge;
          pos[p++] = code;
        }
      }
    }
  }
  return pos;
}

/** Water patch vertex codes: (I, J, k) per block, k = 0..5 over the two triangles (00, 11, 01) and (00, 10, 11). */
export function buildWaterPatchPositions(n: number, lod: number): Float32Array {
  const m = n >> lod;
  const pos = new Float32Array(m * m * 6 * 3);
  let p = 0;
  for (let J = 0; J < m; J++) {
    for (let I = 0; I < m; I++) {
      for (let k = 0; k < 6; k++) {
        pos[p++] = I;
        pos[p++] = J;
        pos[p++] = k;
      }
    }
  }
  return pos;
}

/** Triangles of one terrain patch instance at a LOD (cells + skirts), for the stats. */
export function patchTriangles(n: number, lod: number): number {
  const m = n >> lod;
  return m * m * 2 + 8 * m;
}

/** Water is drawn up to this LOD (~3 km with the default rings). */
export const WATER_MAX_LOD = 3;
