// TEST ORACLE ONLY (R4: the single runtime twin is MOTOR's; mmo-main, D24): never imported by src/.
// CPU twin of the patch vertex shader (terrain-patch.ts MAIN), line for line, without Babylon: the parity and collision tests
// run it against dev/reference-mesh.ts and the collision sampler, and the GPU check (dev/patch-parity.ts) runs the real GLSL
// against both. Diagonal: at LOD 0 the cell's STORED bit picks the triangle pair (D7: rendered = collision); beyond, the
// coarse cell re-chooses it with chooseFlip from its corner posts, exactly as terrain-mesh.ts does. Nothing is fixed by the
// patch topology: the patch is non-indexed and only encodes (cell, triangle, corner); the shader places every vertex.

import type { ChunkData } from '../src/bundle/chunk-codec';
import { getBit } from '../src/bundle/chunk-codec';
import { chooseFlip } from '../src/render/cell-triangles';

export interface PatchVertex {
  x: number; // chunk-local
  y: number;
  z: number;
  flip: boolean; // interior only: the diagonal used for this cell
}

/** Chunk-local position of one patch vertex (A, B, code) at a LOD: the shader's geometry, in double. */
export function patchVertex(c: ChunkData, lod: number, A: number, B: number, code: number): PatchVertex {
  const n = c.cells, pps = n + 1, st = 1 << lod, sp = c.spacing;
  const H = (i: number, j: number) => c.heights[j * pps + i]!;
  if (code < 6) {
    const i0 = A * st, j0 = B * st, i1 = i0 + st, j1 = j0 + st;
    const h00 = H(i0, j0), h10 = H(i1, j0), h01 = H(i0, j1), h11 = H(i1, j1);
    const flip = lod === 0 ? getBit(c.diagonal, j0 * n + i0) : chooseFlip(h00, h10, h01, h11);
    const t = Math.floor(code / 3), k = code - 3 * t;
    const p00 = [i0 * sp, h00, j0 * sp], p10 = [i1 * sp, h10, j0 * sp], p01 = [i0 * sp, h01, j1 * sp], p11 = [i1 * sp, h11, j1 * sp];
    let a, b, cc;
    if (!flip) [a, b, cc] = t === 0 ? [p00, p01, p11] : [p00, p11, p10];
    else [a, b, cc] = t === 0 ? [p00, p01, p10] : [p10, p01, p11];
    const v = k === 0 ? a : k === 1 ? cc : b; // emitted reversed (a, c, b)
    return { x: v[0]!, y: v[1]!, z: v[2]!, flip };
  }
  const seg = A, edge = B, tk = code - 6, t = Math.floor(tk / 3), k = tk - 3 * t;
  const a = seg * st, b = a + st, side = n * sp;
  let P0: number[], P1: number[], lo = Infinity;
  if (edge === 0) {
    P0 = [b * sp, H(b, 0), 0]; P1 = [a * sp, H(a, 0), 0];
    for (let q = a; q <= b; q++) lo = Math.min(lo, H(q, 0));
  } else if (edge === 1) {
    P0 = [a * sp, H(a, n), side]; P1 = [b * sp, H(b, n), side];
    for (let q = a; q <= b; q++) lo = Math.min(lo, H(q, n));
  } else if (edge === 2) {
    P0 = [0, H(0, a), a * sp]; P1 = [0, H(0, b), b * sp];
    for (let q = a; q <= b; q++) lo = Math.min(lo, H(0, q));
  } else {
    P0 = [side, H(n, b), b * sp]; P1 = [side, H(n, a), a * sp];
    for (let q = a; q <= b; q++) lo = Math.min(lo, H(n, q));
  }
  const bottom = lo - 0.5;
  const a0 = P0, b0 = t === 1 ? [P1[0]!, bottom, P1[2]!] : [P0[0]!, bottom, P0[2]!], c0 = t === 1 ? P1 : [P1[0]!, bottom, P1[2]!];
  const v = k === 0 ? a0 : k === 1 ? c0 : b0;
  return { x: v[0]!, y: v[1]!, z: v[2]!, flip: false };
}

/**
 * Height of the RENDERED LOD-0 surface at chunk-local (x, z): finds the patch triangle covering the point and interpolates
 * its three shader-placed vertices. The collision test compares this with sampleGround.
 */
export function patchSurfaceHeight(c: ChunkData, x: number, z: number): number {
  const n = c.cells, sp = c.spacing;
  const I = Math.min(n - 1, Math.max(0, Math.floor(x / sp))), J = Math.min(n - 1, Math.max(0, Math.floor(z / sp)));
  for (let t = 0; t < 2; t++) {
    const v = [0, 1, 2].map((k) => patchVertex(c, 0, I, J, t * 3 + k));
    const [p, q, r] = v as [PatchVertex, PatchVertex, PatchVertex];
    const d = (q.z - r.z) * (p.x - r.x) + (r.x - q.x) * (p.z - r.z);
    const w0 = ((q.z - r.z) * (x - r.x) + (r.x - q.x) * (z - r.z)) / d;
    const w1 = ((r.z - p.z) * (x - r.x) + (p.x - r.x) * (z - r.z)) / d;
    const w2 = 1 - w0 - w1;
    if (w0 >= -1e-9 && w1 >= -1e-9 && w2 >= -1e-9) return w0 * p.y + w1 * q.y + w2 * r.y;
  }
  return NaN;
}
