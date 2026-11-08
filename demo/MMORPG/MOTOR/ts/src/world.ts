// Twin of Mmorpg.Motor/MotorWorld.cs + TerrainChunkView.cs. Every expression mirrors the C# in order (D4).

import { ColliderRole, ColliderShape, type PlacedCollider } from './colliders';

/** MOTOR's view of one TERRA chunk (README §3.1). Arrays are referenced, not copied. */
export interface TerrainChunkView {
  heights: Float32Array;
  diagonalBits: Uint8Array;
  holeBits: Uint8Array;
  water: Float32Array | null;
  wetBits: Uint8Array | null;
}

/** One terrain triangle; reused scratch object (zero allocation). */
export class Facet {
  hole = false;
  flip = false;
  tri0 = false;
  h00 = 0;
  h10 = 0;
  h01 = 0;
  h11 = 0;
  gu = 0;
  gv = 0;
  wet = false;
  w00 = 0;
  w10 = 0;
  w01 = 0;
  w11 = 0;

  waterAt(u: number, v: number): number {
    if (!this.flip) {
      return this.tri0
        ? this.w00 + (this.w11 - this.w01) * u + (this.w01 - this.w00) * v
        : this.w00 + (this.w10 - this.w00) * u + (this.w11 - this.w10) * v;
    }
    return this.tri0
      ? this.w00 + (this.w10 - this.w00) * u + (this.w01 - this.w00) * v
      : this.w11 + (this.w01 - this.w11) * (1 - u) + (this.w10 - this.w11) * (1 - v);
  }

  heightAt(u: number, v: number): number {
    if (!this.flip) {
      return this.tri0
        ? this.h00 + (this.h11 - this.h01) * u + (this.h01 - this.h00) * v
        : this.h00 + (this.h10 - this.h00) * u + (this.h11 - this.h10) * v;
    }
    return this.tri0
      ? this.h00 + (this.h10 - this.h00) * u + (this.h01 - this.h00) * v
      : this.h11 + (this.h01 - this.h11) * (1 - u) + (this.h10 - this.h11) * (1 - v);
  }
}

/** Unit normal output (reused). */
export interface Vec3Out {
  x: number;
  y: number;
  z: number;
}

/** Ground query output (reused). */
export interface GroundHit {
  y: number;
  nx: number;
  ny: number;
  nz: number;
}

/** See MotorWorld.DiagonalEps (C#). */
export const DIAGONAL_EPS = 1e-9;

export class MotorWorld {
  readonly originX: number;
  readonly originZ: number;
  readonly spacingM: number;
  private readonly cells: number;
  private readonly chunksX: number;
  private readonly chunksZ: number;
  private readonly chunks: (TerrainChunkView | null)[];
  private readonly scratch = new Facet();
  private readonly nrm: Vec3Out = { x: 0, y: 0, z: 0 };
  readonly hasTerrain: boolean;
  private readonly sub: number;
  private readonly subSize: number;
  private readonly colliders: PlacedCollider[] = [];
  private readonly groupStart: number[] = [];
  private readonly groupCount: number[] = [];
  private readonly free: { start: number; count: number }[] = [];
  private readonly order = (x: number, y: number): number => compareColliders(this.colliders[x]!, this.colliders[y]!);
  private readonly blockCells: (number[] | null)[];
  private readonly blockIds: (number[] | null)[];
  private readonly blockStart: (Int32Array | null)[];
  private readonly blockItems: (Int32Array | null)[];
  private readonly range = { gx0: 0, gz0: 0, gx1: 0, gz1: 0 };

  constructor(originX: number, originZ: number, spacingM: number, cellsPerChunk: number, chunksX: number, chunksZ: number, terrain = true) {
    if (!(spacingM > 0) || cellsPerChunk < 4 || (cellsPerChunk & 3) !== 0 || chunksX < 1 || chunksZ < 1) throw new Error('MotorWorld: invalid grid');
    this.originX = originX;
    this.originZ = originZ;
    this.spacingM = spacingM;
    this.cells = cellsPerChunk;
    this.chunksX = chunksX;
    this.chunksZ = chunksZ;
    this.chunks = new Array<TerrainChunkView | null>(chunksX * chunksZ).fill(null);
    this.hasTerrain = terrain;
    this.sub = cellsPerChunk;
    this.subSize = spacingM;
    const nb = chunksX * chunksZ;
    this.blockCells = new Array<number[] | null>(nb).fill(null);
    this.blockIds = new Array<number[] | null>(nb).fill(null);
    this.blockStart = new Array<Int32Array | null>(nb).fill(null);
    this.blockItems = new Array<Int32Array | null>(nb).fill(null);
  }

  /** Adds world-space colliders; returns their group id (>= 1). */
  addColliders(colliders: readonly PlacedCollider[]): number {
    for (let k = 0; k < colliders.length; k++) {
      const c = colliders[k]!;
      if (c.shape === ColliderShape.None || c.role === ColliderRole.None) throw new Error(`MotorWorld: collider ${k} has no shape or role`);
      for (const f of NUM_FIELDS) if (!Number.isFinite(c[f])) throw new Error(`MotorWorld: collider ${k} has a non-finite field`);
    }
    const start = this.allocate(colliders.length);
    const dirty = new Set<number>();
    const r = { gx0: 0, gz0: 0, gx1: 0, gz1: 0 };
    for (let k = 0; k < colliders.length; k++) {
      const c = normalized(colliders[k]!);
      const id = start + k;
      this.colliders[id] = c;
      const b = bounds(c);
      this.subRange(b[0], b[1], b[2], b[3], r);
      for (let gz = r.gz0; gz <= r.gz1; gz++) {
        for (let gx = r.gx0; gx <= r.gx1; gx++) {
          const blk = Math.floor(gz / this.sub) * this.chunksX + Math.floor(gx / this.sub);
          const cell = (gz % this.sub) * this.sub + (gx % this.sub);
          if (this.blockCells[blk] === null) {
            this.blockCells[blk] = [];
            this.blockIds[blk] = [];
          }
          this.blockCells[blk]!.push(cell);
          this.blockIds[blk]!.push(id);
          dirty.add(blk);
        }
      }
    }
    this.groupStart.push(start);
    this.groupCount.push(colliders.length);
    this.compile(dirty);
    return this.groupStart.length;
  }

  removeColliders(group: number): void {
    if (group < 1 || group > this.groupStart.length || this.groupCount[group - 1]! < 0) throw new RangeError('group');
    const start = this.groupStart[group - 1]!;
    const end = start + this.groupCount[group - 1]!;
    this.groupCount[group - 1] = -1;
    const blocks = new Set<number>();
    const r = { gx0: 0, gz0: 0, gx1: 0, gz1: 0 };
    for (let id = start; id < end; id++) {
      const bb = bounds(this.colliders[id]!);
      this.subRange(bb[0], bb[1], bb[2], bb[3], r);
      for (let bz = Math.floor(r.gz0 / this.sub); bz <= Math.floor(r.gz1 / this.sub); bz++) {
        for (let bx = Math.floor(r.gx0 / this.sub); bx <= Math.floor(r.gx1 / this.sub); bx++) blocks.add(bz * this.chunksX + bx);
      }
    }
    const dirty = new Set<number>();
    for (const b of blocks) {
      const cells = this.blockCells[b];
      const ids = this.blockIds[b];
      if (!cells || !ids) continue;
      let w = 0;
      for (let k = 0; k < ids.length; k++) {
        const id = ids[k]!;
        if (id >= start && id < end) continue;
        cells[w] = cells[k]!;
        ids[w] = id;
        w++;
      }
      if (w !== ids.length) {
        cells.length = w;
        ids.length = w;
        dirty.add(b);
      }
    }
    for (let id = start; id < end; id++) this.colliders[id] = blankCollider();
    if (end > start) this.release(start, end - start);
    this.compile(dirty);
  }

  /** See MotorWorld.Free (C#): sorted insert, merged with neighbours. */
  private release(start: number, count: number): void {
    let k = 0;
    while (k < this.free.length && this.free[k]!.start < start) k++;
    this.free.splice(k, 0, { start, count });
    const f = this.free;
    if (k + 1 < f.length && f[k]!.start + f[k]!.count === f[k + 1]!.start) {
      f[k] = { start: f[k]!.start, count: f[k]!.count + f[k + 1]!.count };
      f.splice(k + 1, 1);
    }
    if (k > 0 && f[k - 1]!.start + f[k - 1]!.count === f[k]!.start) {
      f[k - 1] = { start: f[k - 1]!.start, count: f[k - 1]!.count + f[k]!.count };
      f.splice(k, 1);
    }
  }

  /** @internal Free slot ranges (sorted, merged); for tests. */
  get freeRanges(): number {
    return this.free.length;
  }

  /** See MotorWorld.Allocate (C#): first free range that fits, else the end. */
  private allocate(n: number): number {
    for (let k = 0; k < this.free.length && n > 0; k++) {
      const f = this.free[k]!;
      if (f.count >= n) {
        const s = f.start;
        if (f.count === n) this.free.splice(k, 1);
        else this.free[k] = { start: s + n, count: f.count - n };
        return s;
      }
    }
    const s = this.colliders.length;
    for (let k = 0; k < n; k++) this.colliders.push(null as unknown as PlacedCollider);
    return s;
  }

  /** @internal */
  /** Slots ever allocated (removed ones read as shape None until reused); for debug draw. */
  get colliderCount(): number {
    return this.colliders.length;
  }

  /** Group ids handed out so far (1..groups). */
  get groups(): number {
    return this.groupStart.length;
  }

  isGroupLive(group: number): boolean {
    return group >= 1 && group <= this.groupStart.length && this.groupCount[group - 1]! >= 0;
  }

  collider(id: number): PlacedCollider {
    return this.colliders[id]!;
  }

  /** @internal See MotorWorld.Gather (C#): same order, duplicates allowed, throws on overflow. */
  gather(minX: number, minZ: number, maxX: number, maxZ: number, buf: Int32Array): number {
    if (this.colliders.length === 0) return 0;
    const r = this.range;
    this.subRange(minX, minZ, maxX, maxZ, r);
    let n = 0;
    for (let gz = r.gz0; gz <= r.gz1; gz++) {
      for (let gx = r.gx0; gx <= r.gx1; gx++) {
        const b = Math.floor(gz / this.sub) * this.chunksX + Math.floor(gx / this.sub);
        const st = this.blockStart[b];
        if (!st) continue;
        const cell = (gz % this.sub) * this.sub + (gx % this.sub);
        const items = this.blockItems[b]!;
        for (let k = st[cell]!; k < st[cell + 1]!; k++) {
          if (n === buf.length) throw new Error('MotorWorld: collider gather overflow');
          buf[n++] = items[k]!;
        }
      }
    }
    return n;
  }

  private subRange(x0: number, z0: number, x1: number, z1: number, r: { gx0: number; gz0: number; gx1: number; gz1: number }): void {
    const nx = this.chunksX * this.sub - 1;
    const nz = this.chunksZ * this.sub - 1;
    r.gx0 = clampCell(Math.floor((x0 - this.originX) / this.subSize), nx);
    r.gz0 = clampCell(Math.floor((z0 - this.originZ) / this.subSize), nz);
    r.gx1 = clampCell(Math.floor((x1 - this.originX) / this.subSize), nx);
    r.gz1 = clampCell(Math.floor((z1 - this.originZ) / this.subSize), nz);
  }

  private compile(dirty: Set<number>): void {
    const cells = this.sub * this.sub;
    for (const b of dirty) {
      const bc = this.blockCells[b];
      const ids = this.blockIds[b];
      if (!bc || !ids || ids.length === 0) {
        this.blockStart[b] = null;
        this.blockItems[b] = null;
        continue;
      }
      const st = new Int32Array(cells + 1);
      for (const c of bc) st[c + 1]!++;
      for (let k = 0; k < cells; k++) st[k + 1]! += st[k]!;
      const items = new Int32Array(ids.length);
      const fill = new Int32Array(cells);
      for (let k = 0; k < ids.length; k++) {
        const c = bc[k]!;
        items[st[c]! + fill[c]!++] = ids[k]!;
      }
      for (let c = 0; c < cells; c++) if (st[c + 1]! - st[c]! > 1) items.subarray(st[c]!, st[c + 1]!).sort(this.order);
      this.blockStart[b] = st;
      this.blockItems[b] = items;
    }
  }

  addTerrainChunk(cx: number, cz: number, chunk: TerrainChunkView): void {
    const k = this.chunkIndex(cx, cz);
    const posts = (this.cells + 1) * (this.cells + 1);
    const bitBytes = (this.cells * this.cells + 7) >> 3;
    if (chunk.heights.length !== posts || chunk.diagonalBits.length < bitBytes || chunk.holeBits.length < bitBytes
      || (chunk.water !== null && chunk.water.length !== posts)
      || (chunk.water !== null && (chunk.wetBits === null || chunk.wetBits.length < bitBytes))) {
      throw new Error(`MotorWorld: chunk ${cx},${cz} arrays do not match ${this.cells} cells`);
    }
    this.chunks[k] = chunk;
  }

  removeTerrainChunk(cx: number, cz: number): void {
    this.chunks[this.chunkIndex(cx, cz)] = null;
  }

  /** Terrain surface under (x, z) into `out`; false over a hole, an unloaded chunk or outside the world. */
  groundAt(x: number, z: number, out: GroundHit): boolean {
    const gu = (x - this.originX) / this.spacingM;
    const gv = (z - this.originZ) / this.spacingM;
    const i = Math.floor(gu);
    const j = Math.floor(gv);
    const f = this.scratch;
    if (!this.tryFacet(i, j, gu - i, gv - j, 0, 0, f) || f.hole) {
      out.y = out.nx = out.ny = out.nz = 0;
      return false;
    }
    out.y = f.heightAt(gu - i, gv - j);
    this.normal(f, this.nrm);
    out.nx = this.nrm.x;
    out.ny = this.nrm.y;
    out.nz = this.nrm.z;
    return true;
  }

  /** @internal Unit normal of a facet. */
  normal(f: Facet, out: Vec3Out): void {
    const ax = f.gu / this.spacingM;
    const az = f.gv / this.spacingM;
    const ny = 1 / Math.sqrt(1 + ax * ax + az * az);
    out.y = ny;
    out.x = -ax * ny;
    out.z = -az * ny;
  }

  /** @internal The facet of global cell (i, j) at cell-local (u, v); (du, dv) picks the triangle on the diagonal. */
  tryFacet(i: number, j: number, u: number, v: number, du: number, dv: number, f: Facet): boolean {
    if (!this.hasTerrain) {
      f.hole = true;
      f.flip = false;
      f.tri0 = false;
      f.h00 = f.h10 = f.h01 = f.h11 = f.gu = f.gv = 0;
      f.wet = false;
      return true;
    }
    if (i < 0 || j < 0) return false;
    const cx = Math.floor(i / this.cells);
    const cz = Math.floor(j / this.cells);
    if (cx >= this.chunksX || cz >= this.chunksZ) return false;
    const c = this.chunks[cz * this.chunksX + cx];
    if (c === null || c === undefined) return false;
    const li = i - cx * this.cells;
    const lj = j - cz * this.cells;
    const cell = lj * this.cells + li;
    const p = lj * (this.cells + 1) + li;
    f.hole = (c.holeBits[cell >> 3]! & (1 << (cell & 7))) !== 0;
    f.flip = (c.diagonalBits[cell >> 3]! & (1 << (cell & 7))) !== 0;
    f.h00 = c.heights[p]!;
    f.h10 = c.heights[p + 1]!;
    f.h01 = c.heights[p + this.cells + 1]!;
    f.h11 = c.heights[p + this.cells + 2]!;
    f.wet = false;
    if (c.water !== null && c.wetBits !== null && (c.wetBits[cell >> 3]! & (1 << (cell & 7))) !== 0) {
      f.wet = true;
      f.w00 = c.water[p]!;
      f.w10 = c.water[p + 1]!;
      f.w01 = c.water[p + this.cells + 1]!;
      f.w11 = c.water[p + this.cells + 2]!;
    }
    if (!f.flip) {
      const d = v - u;
      f.tri0 = d > DIAGONAL_EPS || (d >= -DIAGONAL_EPS && dv - du >= 0);
      f.gu = f.tri0 ? f.h11 - f.h01 : f.h10 - f.h00;
      f.gv = f.tri0 ? f.h01 - f.h00 : f.h11 - f.h10;
    } else {
      const d = 1 - (u + v);
      f.tri0 = d > DIAGONAL_EPS || (d >= -DIAGONAL_EPS && du + dv <= 0);
      f.gu = f.tri0 ? f.h10 - f.h00 : f.h11 - f.h01;
      f.gv = f.tri0 ? f.h01 - f.h00 : f.h11 - f.h10;
    }
    return true;
  }

  private chunkIndex(cx: number, cz: number): number {
    if (cx < 0 || cz < 0 || cx >= this.chunksX || cz >= this.chunksZ) throw new RangeError(`chunk ${cx},${cz} outside ${this.chunksX}×${this.chunksZ}`);
    return cz * this.chunksX + cx;
  }
}

function clampCell(v: number, max: number): number {
  return v < 0 ? 0 : v > max ? max : v;
}

function bounds(c: PlacedCollider): [number, number, number, number] {
  switch (c.shape) {
    case ColliderShape.Obb: {
      const ex = Math.abs(c.ax) * c.hx + Math.abs(c.az) * c.hz;
      const ez = Math.abs(c.az) * c.hx + Math.abs(c.ax) * c.hz;
      return [c.cx - ex, c.cz - ez, c.cx + ex, c.cz + ez];
    }
    case ColliderShape.Cylinder:
      return [c.cx - c.radius, c.cz - c.radius, c.cx + c.radius, c.cz + c.radius];
    default:
      return [
        Math.min(c.fx, c.tx) - c.halfWidth,
        Math.min(c.fz, c.tz) - c.halfWidth,
        Math.max(c.fx, c.tx) + c.halfWidth,
        Math.max(c.fz, c.tz) + c.halfWidth,
      ];
  }
}

/** A removed slot (C# writes default: every field 0). */
function blankCollider(): PlacedCollider {
  return { shape: ColliderShape.None, role: ColliderRole.None, doorId: 0, cx: 0, cz: 0, y0: 0, y1: 0, hx: 0, hz: 0, ax: 0, az: 0, radius: 0, fx: 0, fy: 0, fz: 0, tx: 0, ty: 0, tz: 0, halfWidth: 0 };
}

/** -0 -> +0 in every number field (see MotorWorld.Normalized, C#). */
function normalized(c: PlacedCollider): PlacedCollider {
  const r = { ...c };
  for (const k of NUM_FIELDS) (r as unknown as Record<string, number>)[k] = (c as unknown as Record<string, number>)[k]! + 0;
  return r;
}

const NUM_FIELDS = ['cx', 'cz', 'y0', 'y1', 'hx', 'hz', 'ax', 'az', 'radius', 'fx', 'fy', 'fz', 'tx', 'ty', 'tz', 'halfWidth'] as const;
const ORDER_FIELDS = ['shape', 'role', 'doorId', ...NUM_FIELDS] as const;

/** Total order on collider content; twin of MotorWorld.CompareColliders (C#), same field order. */
export function compareColliders(a: PlacedCollider, b: PlacedCollider): number {
  for (const k of ORDER_FIELDS) {
    const x = (a as unknown as Record<string, number>)[k]!;
    const y = (b as unknown as Record<string, number>)[k]!;
    if (x < y) return -1;
    if (x > y) return 1;
  }
  return 0;
}
