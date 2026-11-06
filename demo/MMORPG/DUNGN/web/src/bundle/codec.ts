// Decoders for tiles.bin and walk.bin (README §4.2, §4.3). A reader, not a twin: it decodes, never regenerates (R3).

export const PieceSlot = { Cell: 0, EdgeX: 1, EdgeZ: 2, Vertex: 3 } as const;
export type PieceSlot = (typeof PieceSlot)[keyof typeof PieceSlot];

export interface GridPiece {
  asset: number;
  slot: PieceSlot;
  rot: number;
  i: number;
  j: number;
  level: number;
  flags: number;
}

export interface TilesBin {
  levelCount: number;
  assetCount: number;
  grid: GridPiece[];
  free: { asset: number; flags: number; rot: number; x: number; y: number; z: number; room: number }[];
}

const TILES_SCHEMA = 1;
const WALK_SCHEMA = 1;

function magic(v: DataView, at: number, text: string): boolean {
  for (let k = 0; k < 4; k++) if (v.getUint8(at + k) !== text.charCodeAt(k)) return false;
  return true;
}

export function decodeTiles(buf: ArrayBuffer): TilesBin {
  const v = new DataView(buf);
  if (buf.byteLength < 24 || !magic(v, 0, 'DGTL')) throw new Error('tiles.bin: bad magic');
  const schema = v.getUint16(4, true);
  if (schema !== TILES_SCHEMA) throw new Error(`tiles.bin schema ${schema} unknown`);
  const levelCount = v.getUint16(8, true);
  const assetCount = v.getUint16(10, true);
  const gridCount = v.getUint32(12, true);
  const freeCount = v.getUint32(16, true);
  if (v.getUint16(6, true) !== 0) throw new Error('tiles.bin: unknown header flags');
  if (v.getUint32(20, true) !== buf.byteLength || 24 + gridCount * 10 + freeCount * 20 !== buf.byteLength) throw new Error('tiles.bin: size mismatch');
  const grid: GridPiece[] = new Array(gridCount);
  let o = 24;
  for (let k = 0; k < gridCount; k++, o += 10) {
    grid[k] = {
      asset: v.getUint16(o, true),
      slot: v.getUint8(o + 2) as PieceSlot,
      rot: v.getUint8(o + 3),
      i: v.getInt16(o + 4, true),
      j: v.getInt16(o + 6, true),
      level: v.getInt8(o + 8),
      flags: v.getUint8(o + 9),
    };
  }
  const free: TilesBin['free'] = new Array(freeCount);
  for (let k = 0; k < freeCount; k++, o += 20) {
    free[k] = {
      asset: v.getUint16(o, true),
      flags: v.getUint8(o + 2),
      rot: v.getUint8(o + 3),
      x: v.getFloat32(o + 4, true),
      y: v.getFloat32(o + 8, true),
      z: v.getFloat32(o + 12, true),
      room: v.getUint16(o + 16, true),
    };
  }
  return { levelCount, assetCount, grid, free };
}

export const WalkFlag = { Walkable: 1, Door: 2, Stair: 4, Hazard: 8, Secret: 16 } as const;

export interface WalkLevel {
  level: number;
  i0: number;
  j0: number;
  width: number;
  depth: number;
  flags: Uint8Array;
  heightMm: Int16Array;
}

export interface WalkBin {
  resolution: number;
  levels: WalkLevel[];
}

export function decodeWalk(buf: ArrayBuffer): WalkBin {
  const v = new DataView(buf);
  if (!magic(v, 0, 'DGWK')) throw new Error('walk.bin: bad magic');
  const schema = v.getUint16(4, true);
  if (schema !== WALK_SCHEMA) throw new Error(`walk.bin schema ${schema} unknown`);
  const levelCount = v.getUint16(6, true);
  const resolution = v.getUint16(10, true);
  if (resolution !== 8) throw new Error(`walk.bin resolution ${resolution} unsupported`);
  let o = 12;
  const levels: WalkLevel[] = [];
  for (let k = 0; k < levelCount; k++) {
    const level = v.getInt16(o, true);
    const i0 = v.getInt16(o + 2, true);
    const j0 = v.getInt16(o + 4, true);
    const width = v.getUint16(o + 6, true);
    const depth = v.getUint16(o + 8, true);
    o += 10;
    const n = width * depth;
    const flags = new Uint8Array(buf.slice(o, o + n));
    o += n;
    const heightMm = new Int16Array(n);
    for (let c = 0; c < n; c++, o += 2) heightMm[c] = v.getInt16(o, true);
    const sparse = v.getUint32(o, true);
    o += 4 + sparse * 6;
    levels.push({ level, i0, j0, width, depth, flags, heightMm });
  }
  // Links follow: id u16, kind u8, level a i8, level b i8, cell count u16 (7 B), then count × (level i8, x u16, z u16).
  // Skip them, but insist the file ends right after them.
  const linkCount = v.getUint16(8, true);
  for (let k = 0; k < linkCount; k++) o += 7 + v.getUint16(o + 5, true) * 5;
  if (o !== buf.byteLength) throw new Error('walk.bin: size mismatch');
  return { resolution, levels };
}

/** World position of a grid piece's slot anchor (README §4.2): cell centre, edge midpoint or vertex; y = −level·level_m. */
export function slotAnchor(p: GridPiece, cellM: number, levelM: number, origin: number[]): [number, number, number] {
  let x = p.i * cellM;
  let z = p.j * cellM;
  if (p.slot === PieceSlot.Cell) {
    x += cellM / 2;
    z += cellM / 2;
  } else if (p.slot === PieceSlot.EdgeX) {
    x += cellM / 2;
  } else if (p.slot === PieceSlot.EdgeZ) {
    z += cellM / 2;
  }
  return [origin[0]! + x, origin[1]! - p.level * levelM, origin[2]! + z];
}
