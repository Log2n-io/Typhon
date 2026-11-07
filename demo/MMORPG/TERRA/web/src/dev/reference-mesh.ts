// REFERENCE ONLY since D24 (never imported by the runtime): the per-chunk mesh builders of M0–M3, kept as the oracle that the
// patch shaders are checked against (unit tests, dev/patch-parity.ts).
//
// Faceted terrain mesh from a decoded chunk (README §5.2, first implementation): non-indexed triangles, one face normal
// and one face colour per triangle. The colour is the mean of the triangle's three ground colour posts (schema 2: a
// continuous field baked in C#, no cell-aligned blocks), blended towards rock by the TRIANGLE's own slope with a hashed
// per-triangle dither, so the grass/rock boundary follows facets, never the grid (M2 review).
//  - LOD 0 follows the chunk's stored diagonal bit, so the rendered surface IS the collision surface (D7).
//  - LOD k (stride 2^k) re-chooses each coarse cell's diagonal with the same rule from its corner posts; collision is
//    always LOD 0, so a distant LOD changes nothing but pixels. Skirts hang from the four edges to hide LOD cracks.
// Winding: triangles are listed counter-clockwise seen from +Y and emitted REVERSED (a, c, b), because a Babylon 9
// right-handed scene culls counter-clockwise-from-above triangles. Measured on 2026-11-06 (terrain invisible with culling
// on, visible with it off), recorded in D12. Normals stay +Y-facing: computed from the listed order.

import { type ChunkData, getBit } from '../bundle/chunk-codec';
import { chooseFlip } from '../render/cell-triangles';

export interface TerrainArrays {
  positions: Float32Array; // chunk-local
  normals: Float32Array;
  colors: Float32Array; // RGBA
  triangles: number;
}

/** RGB565 → [r, g, b] in 0..1, as the patch shader's terraG decodes it. */
export function rgb565(v: number): number[] {
  return [(v >> 11) / 31, ((v >> 5) & 63) / 63, (v & 31) / 31];
}

/** `lod` 0..log2(cells). */
export function buildTerrainArrays(c: ChunkData, lod: number): TerrainArrays {
  const n = c.cells;
  const pps = n + 1;
  const stride = Math.min(1 << lod, n);
  const m = n / stride; // coarse cells per side
  const s = c.spacing;
  const skirtTris = 4 * m * 2; // every LOD, LOD 0 included (the patch shader's LOD-border crack fix)
  const triangles = m * m * 2 + skirtTris;
  const positions = new Float32Array(triangles * 9);
  const normals = new Float32Array(triangles * 9);
  const colors = new Float32Array(triangles * 12);
  let p = 0;
  let q = 0;

  const put = (ax: number, ay: number, az: number, bx: number, by: number, bz: number, cx: number, cy: number, cz: number, rgb: number[], shade: number, dither = 0) => {
    const ux = bx - ax, uy = by - ay, uz = bz - az;
    const vx = cx - ax, vy = cy - ay, vz = cz - az;
    let nx = uy * vz - uz * vy;
    let ny = uz * vx - ux * vz;
    let nz = ux * vy - uy * vx;
    const len = Math.hypot(nx, ny, nz) || 1;
    nx /= len;
    ny /= len;
    nz /= len;
    positions[p] = ax; positions[p + 1] = ay; positions[p + 2] = az;
    positions[p + 3] = cx; positions[p + 4] = cy; positions[p + 5] = cz; // emitted reversed, see header
    positions[p + 6] = bx; positions[p + 7] = by; positions[p + 8] = bz;
    for (let k = 0; k < 9; k += 3) {
      normals[p + k] = nx;
      normals[p + k + 1] = ny;
      normals[p + k + 2] = nz;
    }
    p += 9;
    // Slope of this facet: 1 − ny (0 flat, 1 vertical). Rock from ~40° on, softened by the per-triangle dither.
    const rock = smooth(0.2, 0.32, 1 - ny + dither);
    const r = (rgb[0]! + (ROCK[0] - rgb[0]!) * rock) * shade;
    const g = (rgb[1]! + (ROCK[1] - rgb[1]!) * rock) * shade;
    const b = (rgb[2]! + (ROCK[2] - rgb[2]!) * rock) * shade;
    for (let k = 0; k < 3; k++) {
      colors[q++] = r;
      colors[q++] = g;
      colors[q++] = b;
      colors[q++] = 1;
    }
  };

  const h = c.heights;
  const H = (i: number, j: number) => h[j * pps + i]!;
  const G = (i: number, j: number) => rgb565(c.ground[j * pps + i]!);
  const mean = (...cs: number[][]) => [0, 1, 2].map((q) => cs.reduce((s, v) => s + v[q]!, 0) / cs.length);
  for (let J = 0; J < m; J++) {
    for (let I = 0; I < m; I++) {
      const i0 = I * stride, j0 = J * stride, i1 = i0 + stride, j1 = j0 + stride;
      const x0 = i0 * s, x1 = i1 * s, z0 = j0 * s, z1 = j1 * s;
      const h00 = H(i0, j0), h10 = H(i1, j0), h01 = H(i0, j1), h11 = H(i1, j1);
      const cell = j0 * n + i0;
      const ha = hash01(c.cx, c.cz, cell * 2), hb = hash01(c.cx, c.cz, cell * 2 + 1);
      const shadeA = 0.94 + 0.06 * ha, shadeB = 0.94 + 0.06 * hb;
      const dA = (hash01(c.cz, c.cx, cell * 2 + 7) - 0.5) * 0.12, dB = (hash01(c.cz, c.cx, cell * 2 + 8) - 0.5) * 0.12;
      const flip = lod === 0 ? getBit(c.diagonal, cell) : chooseFlip(h00, h10, h01, h11);
      const g00 = G(i0, j0), g10 = G(i1, j0), g01 = G(i0, j1), g11 = G(i1, j1);
      if (!flip) {
        put(x0, h00, z0, x0, h01, z1, x1, h11, z1, mean(g00, g01, g11), shadeA, dA);
        put(x0, h00, z0, x1, h11, z1, x1, h10, z0, mean(g00, g11, g10), shadeB, dB);
      } else {
        put(x0, h00, z0, x0, h01, z1, x1, h10, z0, mean(g00, g01, g10), shadeA, dA);
        put(x1, h10, z0, x0, h01, z1, x1, h11, z1, mean(g10, g01, g11), shadeB, dB);
      }
    }
  }

  if (skirtTris > 0) {
    // Each edge segment gets a vertical quad down to (min of its two posts − depth). Listed so the face points outward.
    // Depth: below the lowest LOD-0 post along the segment (the finer neighbour's surface cannot dip under it), not a
    // stride heuristic (review). Colour: the mean of its two ground posts, unrocked (dither −1): a crack reads as ground.
    const edge = (ax: number, az: number, ha: number, bx: number, bz: number, hb: number, lo: number, rgb: number[]) => {
      const bottom = lo - 0.5;
      put(ax, ha, az, ax, bottom, az, bx, bottom, bz, rgb, 1, -1);
      put(ax, ha, az, bx, bottom, bz, bx, hb, bz, rgb, 1, -1);
      // Skirts take an up normal: lit like the ground they patch, so a crack reads as ground, not as a dark seam.
      for (let k = p - 18; k < p; k += 3) {
        normals[k] = 0;
        normals[k + 1] = 1;
        normals[k + 2] = 0;
      }
    };
    const minAlong = (fixed: number, from: number, to: number, alongI: boolean) => {
      let m = Infinity;
      for (let t = from; t <= to; t++) m = Math.min(m, alongI ? H(t, fixed) : H(fixed, t));
      return m;
    };
    const side = n * s;
    for (let k = 0; k < m; k++) {
      const a = k * stride, b = a + stride;
      edge(b * s, 0, H(b, 0), a * s, 0, H(a, 0), minAlong(0, a, b, true), mean(G(a, 0), G(b, 0))); // north edge (z = 0), facing −Z
      edge(a * s, side, H(a, n), b * s, side, H(b, n), minAlong(n, a, b, true), mean(G(a, n), G(b, n))); // south edge, facing +Z
      edge(0, a * s, H(0, a), 0, b * s, H(0, b), minAlong(0, a, b, false), mean(G(0, a), G(0, b))); // west edge, facing −X
      edge(side, b * s, H(n, b), side, a * s, H(n, a), minAlong(n, a, b, false), mean(G(n, a), G(n, b))); // east edge, facing +X
    }
  }
  return { positions, normals, colors, triangles };
}

const ROCK = [0.55, 0.52, 0.48];

function smooth(e0: number, e1: number, v: number): number {
  const t = Math.min(1, Math.max(0, (v - e0) / (e1 - e0)));
  return t * t * (3 - 2 * t);
}

/**
 * Water surface of a chunk: two triangles per wet block (stride 2^lod), at the stored per-post water heights (lakes flat,
 * rivers sloping downstream). Dry posts store their ground height, so shores meet the terrain. Same winding rule.
 */
export function buildWaterPositions(c: ChunkData, lod: number, seaLevel = 0): Float32Array | null {
  if (!c.water || !c.wet) return null;
  const n = c.cells, pps = n + 1, stride = Math.min(1 << lod, n), m = n / stride, s = c.spacing;
  const w = c.water;
  const h = c.heights;
  // Per block: drawn if any fine cell is wet or on a lake shore (a post stores a water value other than its ground). Its
  // level = the highest such water value inside the block. A corner that is dry ground at this stride takes that level,
  // so the flat surface runs under the shore and the terrain's depth test cuts the shoreline along the facets — at every
  // LOD (M3 note: far LODs used the corner's ground height, which slanted the water up the bank in grid steps).
  const blocks: number[] = [];
  for (let J = 0; J < m; J++) {
    for (let I = 0; I < m; I++) {
      let level = -Infinity;
      for (let j = J * stride; j <= (J + 1) * stride; j++) {
        for (let i = I * stride; i <= (I + 1) * stride; i++) {
          const k = j * pps + i;
          if (w[k] !== h[k]) level = Math.max(level, w[k]!);
        }
      }
      let wet = level > -Infinity;
      for (let j = J * stride; j < (J + 1) * stride && !wet; j++) {
        for (let i = I * stride; i < (I + 1) * stride && !wet; i++) wet = getBit(c.wet, j * n + i);
      }
      // Not drawn where the sea plane already is: water at sea level (coplanar transparent surfaces z-fight) or over a
      // block of near-sea-level water (level within 3 m) with any corner on ground under the sea: a river mouth hands over to
      // the sea plane instead of stacking a darker copy on it. A lake standing higher draws even over an under-sea bed (2026-11-07).
      const k00 = J * stride * pps + I * stride, k10 = k00 + stride, k01 = k00 + stride * pps, k11 = k01 + stride;
      const wmax = Math.max(w[k00]!, w[k10]!, w[k01]!, w[k11]!);
      // A sea corner (water at sea level, or dry ground under it): the river hands over to the sea here.
      const seaJunction = [k00, k10, k01, k11].some((k) => (w[k] !== h[k] ? w[k]! <= seaLevel + 0.05 : h[k]! < seaLevel));
      if (wmax <= seaLevel + 0.05 || seaJunction || (Math.min(h[k00]!, h[k10]!, h[k01]!, h[k11]!) <= seaLevel && !(level > seaLevel + 3))) wet = false;
      if (wet) {
        blocks.push(I, J);
      }
    }
  }
  if (blocks.length === 0) return null;
  const out = new Float32Array((blocks.length / 2) * 18);
  let p = 0;
  // A dry corner takes the highest wet level among its neighbouring posts at this stride, the same for every block that
  // shares it, capped at its ground + 0.5 m (no crack, no depth jump along block edges; review 2026-11-07); on a chunk edge only the posts along the edge
  // (shared by both chunks), a corner none: then it sinks 0.3 m under its bank. Same rule as the patch shader.
  const v = (i: number, j: number) => {
    const k = j * pps + i;
    out[p++] = i * s;
    let y = w[k]!;
    if (w[k] === h[k]) {
      let lvl = -Infinity;
      const eI = i === 0 || i === n, eJ = j === 0 || j === n;
      for (let dj = -1; dj <= 1; dj++) {
        for (let di = -1; di <= 1; di++) {
          if ((eI && di !== 0) || (eJ && dj !== 0)) continue;
          const ni = Math.min(n, Math.max(0, i + di * stride)), nj = Math.min(n, Math.max(0, j + dj * stride)), q = nj * pps + ni;
          if (w[q] !== h[q]) lvl = Math.max(lvl, w[q]!);
        }
      }
      // Capped at its own ground + 0.5 m: a corner DOWNHILL of the water (a river's last metres at a coastal drop) would otherwise
      // lift the sheet metres into the air (2026-11-07); a bank above the water keeps the level (flat under the bank).
      y = lvl > -Infinity ? Math.min(lvl, Math.fround(w[k]! + Math.fround(0.5))) : Math.fround(w[k]! - Math.fround(0.3));
    }
    out[p++] = y;
    out[p++] = j * s;
  };
  for (let b = 0; b < blocks.length; b += 2) {
    const i0 = blocks[b]! * stride, j0 = blocks[b + 1]! * stride, i1 = i0 + stride, j1 = j0 + stride;
    // The terrain's diagonal (stored bit at LOD 0, chooseFlip beyond), so the depth crosses zero where the ground does.
    const flip = lod === 0 ? getBit(c.diagonal, j0 * n + i0) : chooseFlip(h[j0 * pps + i0]!, h[j0 * pps + i1]!, h[j1 * pps + i0]!, h[j1 * pps + i1]!);
    if (!flip) {
      v(i0, j0); v(i1, j1); v(i0, j1);
      v(i0, j0); v(i1, j0); v(i1, j1);
    } else {
      v(i0, j0); v(i1, j0); v(i0, j1);
      v(i1, j0); v(i0, j1); v(i1, j1);
    }
  }
  return out;
}

function hash01(a: number, b: number, c: number): number {
  let x = (a * 73856093) ^ (b * 19349663) ^ (c * 83492791);
  x = Math.imul(x ^ (x >>> 16), 0x45d9f3b);
  x = Math.imul(x ^ (x >>> 16), 0x45d9f3b);
  return ((x ^ (x >>> 16)) >>> 0) / 4294967296;
}
