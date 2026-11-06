// Faceted terrain mesh from a decoded chunk (README §5.2, first implementation): non-indexed triangles, one face normal
// and one face colour per triangle. The colour is the cell's surface (biome) blended towards rock by the TRIANGLE's own
// slope with a hashed per-triangle dither, so the grass/rock boundary follows facets, never the grid (M2 review).
//  - LOD 0 follows the chunk's stored diagonal bit, so the rendered surface IS the collision surface (D7).
//  - LOD k (stride 2^k) re-chooses each coarse cell's diagonal with the same rule from its corner posts; collision is
//    always LOD 0, so a distant LOD changes nothing but pixels. Skirts hang from the four edges to hide LOD cracks.
// Winding: triangles are listed counter-clockwise seen from +Y and emitted REVERSED (a, c, b), because a Babylon 9
// right-handed scene culls counter-clockwise-from-above triangles. Measured on 2026-11-06 (terrain invisible with culling
// on, visible with it off), recorded in D12. Normals stay +Y-facing: computed from the listed order.

import { type ChunkData, getBit } from '../bundle/chunk-codec';
import { chooseFlip } from './cell-triangles';

export interface TerrainArrays {
  positions: Float32Array; // chunk-local
  normals: Float32Array;
  colors: Float32Array; // RGBA
  triangles: number;
}

/** palette[surfaceId] = [r, g, b] in 0..1. `lod` 0..log2(cells). */
export function buildTerrainArrays(c: ChunkData, palette: number[][], lod: number): TerrainArrays {
  const n = c.cells;
  const pps = n + 1;
  const stride = Math.min(1 << lod, n);
  const m = n / stride; // coarse cells per side
  const s = c.spacing;
  const skirtTris = lod === 0 ? 0 : 4 * m * 2;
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
  for (let J = 0; J < m; J++) {
    for (let I = 0; I < m; I++) {
      const i0 = I * stride, j0 = J * stride, i1 = i0 + stride, j1 = j0 + stride;
      const x0 = i0 * s, x1 = i1 * s, z0 = j0 * s, z1 = j1 * s;
      const h00 = H(i0, j0), h10 = H(i1, j0), h01 = H(i0, j1), h11 = H(i1, j1);
      const cell = j0 * n + i0;
      const rgb = palette[c.surface[cell]!] ?? [1, 0, 1];
      const ha = hash01(c.cx, c.cz, cell * 2), hb = hash01(c.cx, c.cz, cell * 2 + 1);
      const shadeA = 0.94 + 0.06 * ha, shadeB = 0.94 + 0.06 * hb;
      const dA = (hash01(c.cz, c.cx, cell * 2 + 7) - 0.5) * 0.12, dB = (hash01(c.cz, c.cx, cell * 2 + 8) - 0.5) * 0.12;
      const flip = lod === 0 ? getBit(c.diagonal, cell) : chooseFlip(h00, h10, h01, h11);
      // Biome borders per TRIANGLE (M2 visual note 2): at LOD 0 each triangle may take the surface of the neighbour cell
      // across one of its two grid edges, so a border zigzags along facets instead of stepping along cells.
      const sA = lod === 0 ? borderSurface(c, I, J, flip ? WEST_SOUTH : WEST_NORTH, ha) : c.surface[cell]!;
      const sB = lod === 0 ? borderSurface(c, I, J, flip ? NORTH_EAST : EAST_SOUTH, hb) : c.surface[cell]!;
      const rgbA = palette[sA] ?? rgb, rgbB = palette[sB] ?? rgb;
      if (!flip) {
        put(x0, h00, z0, x0, h01, z1, x1, h11, z1, rgbA, shadeA, dA);
        put(x0, h00, z0, x1, h11, z1, x1, h10, z0, rgbB, shadeB, dB);
      } else {
        put(x0, h00, z0, x0, h01, z1, x1, h10, z0, rgbA, shadeA, dA);
        put(x1, h10, z0, x0, h01, z1, x1, h11, z1, rgbB, shadeB, dB);
      }
    }
  }

  if (skirtTris > 0) {
    // Each edge segment gets a vertical quad down to (min of its two posts − depth). Listed so the face points outward.
    // Depth: below the lowest LOD-0 post along the segment (the finer neighbour's surface cannot dip under it), not a
    // stride heuristic (review). Colour: the ground's own, unrocked (dither −1): a crack must read as ground.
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
      const col = (ci: number) => palette[c.surface[ci]!] ?? [1, 0, 1];
      edge(b * s, 0, H(b, 0), a * s, 0, H(a, 0), minAlong(0, a, b, true), col(a)); // north edge (z = 0), facing −Z
      edge(a * s, side, H(a, n), b * s, side, H(b, n), minAlong(n, a, b, true), col((n - 1) * n + a)); // south edge, facing +Z
      edge(0, a * s, H(0, a), 0, b * s, H(0, b), minAlong(0, a, b, false), col(a * n)); // west edge, facing −X
      edge(side, b * s, H(n, b), side, a * s, H(n, a), minAlong(n, a, b, false), col(a * n + n - 1)); // east edge, facing +X
    }
  }
  return { positions, normals, colors, triangles };
}

const ROCK = [0.55, 0.52, 0.48];

// The two grid edges of each triangle, as cell offsets (di, dj): "north" = j+1 here is the z1 side of the cell.
const WEST_NORTH: [number, number, number, number] = [-1, 0, 0, 1]; // flip=false, triangle (00, 01, 11)
const EAST_SOUTH: [number, number, number, number] = [1, 0, 0, -1]; // flip=false, triangle (00, 11, 10)
const WEST_SOUTH: [number, number, number, number] = [-1, 0, 0, -1]; // flip=true,  triangle (00, 01, 10)
const NORTH_EAST: [number, number, number, number] = [0, 1, 1, 0]; //  flip=true,  triangle (10, 01, 11)

/** Biome surfaces that blend at their borders (not water beds, roads, town ground or seabed). */
function blends(s: number): boolean {
  return s >= 2 && s <= 12;
}

/** The surface a border triangle shows: its cell's, or (half the time, by hash) a differing neighbour's across one edge. */
function borderSurface(c: ChunkData, i: number, j: number, edges: [number, number, number, number], h: number): number {
  const n = c.cells;
  const own = c.surface[j * n + i]!;
  if (!blends(own) || h < 0.5) return own;
  const pick = h < 0.25 ? 0 : 2;
  const ni = i + edges[pick]!, nj = j + edges[pick + 1]!;
  if (ni < 0 || nj < 0 || ni >= n || nj >= n) return own;
  const other = c.surface[nj * n + ni]!;
  return blends(other) ? other : own;
}

function smooth(e0: number, e1: number, v: number): number {
  const t = Math.min(1, Math.max(0, (v - e0) / (e1 - e0)));
  return t * t * (3 - 2 * t);
}

/**
 * Water surface of a chunk: two triangles per wet block (stride 2^lod), at the stored per-post water heights (lakes flat,
 * rivers sloping downstream). Dry posts store their ground height, so shores meet the terrain. Same winding rule.
 */
export function buildWaterPositions(c: ChunkData, lod: number): Float32Array | null {
  if (!c.water || !c.wet) return null;
  const n = c.cells, pps = n + 1, stride = Math.min(1 << lod, n), m = n / stride, s = c.spacing;
  const w = c.water;
  const h = c.heights;
  // Per block: drawn if any fine cell is wet or on a lake shore (a post stores a water value other than its ground). Its
  // level = the highest such water value inside the block. A corner that is dry ground at this stride takes that level,
  // so the flat surface runs under the shore and the terrain's depth test cuts the shoreline along the facets — at every
  // LOD (M3 note: far LODs used the corner's ground height, which slanted the water up the bank in grid steps).
  const blocks: number[] = [];
  const levels: number[] = [];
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
      if (wet) {
        blocks.push(I, J);
        levels.push(level);
      }
    }
  }
  if (blocks.length === 0) return null;
  const out = new Float32Array((blocks.length / 2) * 18);
  let p = 0;
  let level = 0;
  const v = (i: number, j: number) => {
    const k = j * pps + i;
    out[p++] = i * s;
    out[p++] = w[k] !== h[k] || level === -Infinity ? w[k]! : level;
    out[p++] = j * s;
  };
  for (let b = 0; b < blocks.length; b += 2) {
    const i0 = blocks[b]! * stride, j0 = blocks[b + 1]! * stride, i1 = i0 + stride, j1 = j0 + stride;
    level = levels[b / 2]!;
    // Listed counter-clockwise from +Y, emitted reversed (see header): (00, 11, 01) and (00, 10, 11).
    v(i0, j0); v(i1, j1); v(i0, j1);
    v(i0, j0); v(i1, j0); v(i1, j1);
  }
  return out;
}

function hash01(a: number, b: number, c: number): number {
  let x = (a * 73856093) ^ (b * 19349663) ^ (c * 83492791);
  x = Math.imul(x ^ (x >>> 16), 0x45d9f3b);
  x = Math.imul(x ^ (x >>> 16), 0x45d9f3b);
  return ((x ^ (x >>> 16)) >>> 0) / 4294967296;
}
