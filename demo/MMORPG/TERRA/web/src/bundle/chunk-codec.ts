// Decoder of TERRA chunk files, format of README §4.2 (mirror of Mmorpg.Terra.Bundle.ChunkCodec).
// A reader, not a twin: it decodes bytes, it never regenerates them (R3).

export const CHUNK_MAGIC = 0x48435254; // "TRCH" little-endian
export const CHUNK_SCHEMA = 1;
const HEADER_BYTES = 64;
const INSTANCE_BYTES = 20;
const FLAG_WATER = 1;

export interface PropInstance {
  asset: number;
  keepRank: number;
  flags: number;
  x: number;
  y: number;
  z: number;
  yaw: number;
  scale: number;
}

export interface ChunkData {
  cx: number;
  cz: number;
  originX: number;
  originY: number;
  originZ: number;
  spacing: number;
  cells: number;
  heights: Float32Array; // (cells+1)², world y, row-major z outer
  diagonal: Uint8Array; // bit per cell: set ⇒ (1,0)-(0,1)
  holes: Uint8Array;
  surface: Uint8Array; // u8 per cell
  water: Float32Array | null; // per post, world y
  wet: Uint8Array | null;
  assets: Uint16Array;
  instances: PropInstance[];
}

export function getBit(bits: Uint8Array, i: number): boolean {
  return (bits[i >> 3]! & (1 << (i & 7))) !== 0;
}

export function decodeChunk(buf: ArrayBuffer): ChunkData {
  const v = new DataView(buf);
  if (buf.byteLength < HEADER_BYTES || v.getUint32(0, true) !== CHUNK_MAGIC) throw new Error('not a TERRA chunk (bad magic)');
  const schema = v.getUint16(4, true);
  if (schema !== CHUNK_SCHEMA) throw new Error(`chunk schema ${schema} is unknown (reader knows ${CHUNK_SCHEMA})`);
  const flags = v.getUint16(6, true);
  const cells = v.getUint16(48, true);
  const assetCount = v.getUint16(50, true);
  const instanceCount = v.getUint32(52, true);
  const total = v.getUint32(56, true);
  if (total !== buf.byteLength) throw new Error(`chunk declares ${total} bytes, got ${buf.byteLength}`);

  const posts = (cells + 1) * (cells + 1);
  const cellCount = cells * cells;
  const bitBytes = (cellCount + 7) >> 3;
  let o = HEADER_BYTES;
  // Copies (slice) rather than views: sections are not guaranteed 4-byte aligned for every C, and copies transfer cleanly.
  const f32 = (n: number): Float32Array => {
    const a = new Float32Array(buf.slice(o, o + n * 4));
    o += n * 4;
    return a;
  };
  const u8 = (n: number): Uint8Array => {
    const a = new Uint8Array(buf.slice(o, o + n));
    o += n;
    return a;
  };

  const heights = f32(posts);
  const diagonal = u8(bitBytes);
  const holes = u8(bitBytes);
  const surface = u8(cellCount);
  let water: Float32Array | null = null;
  let wet: Uint8Array | null = null;
  if ((flags & FLAG_WATER) !== 0) {
    water = f32(posts);
    wet = u8(bitBytes);
  }

  const assets = new Uint16Array(buf.slice(o, o + assetCount * 2));
  o = (o + assetCount * 2 + 3) & ~3;
  const instances: PropInstance[] = [];
  for (let k = 0; k < instanceCount; k++, o += INSTANCE_BYTES) {
    instances.push({
      asset: v.getUint16(o, true),
      keepRank: v.getUint8(o + 2),
      flags: v.getUint8(o + 3),
      x: v.getFloat32(o + 4, true),
      y: v.getFloat32(o + 8, true),
      z: v.getFloat32(o + 12, true),
      yaw: v.getUint16(o + 16, true),
      scale: v.getUint16(o + 18, true),
    });
  }
  if (o !== buf.byteLength) throw new Error(`chunk decoder consumed ${o} of ${buf.byteLength} bytes`);

  return {
    cx: v.getInt32(8, true),
    cz: v.getInt32(12, true),
    originX: v.getFloat64(16, true),
    originY: v.getFloat64(24, true),
    originZ: v.getFloat64(32, true),
    spacing: v.getFloat64(40, true),
    cells,
    heights,
    diagonal,
    holes,
    surface,
    water,
    wet,
    assets,
    instances,
  };
}
