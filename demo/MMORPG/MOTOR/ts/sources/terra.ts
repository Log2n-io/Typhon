// TERRA chunk → TerrainChunkView, and MOTOR test fixtures. Decoding stays TERRA's (its TS reader, R3); twin of
// Mmorpg.Motor.Sources/TerraSource.cs.
import { decodeChunk, type ChunkData } from '../../../TERRA/web/src/bundle/chunk-codec';
import { place, type LocalCollider, type PlacedCollider } from '../src/colliders';
import { quarterTurn, yawU16 } from '../src/detmath';
import { MotorWorld, type TerrainChunkView } from '../src/world';

export function view(c: ChunkData): TerrainChunkView {
  return { heights: c.heights, diagonalBits: c.diagonal, holeBits: c.holes, water: c.water, wetBits: c.wet };
}

/** Decodes chunk bytes and adds them at their own (cx, cz). */
export function addChunk(world: MotorWorld, bytes: ArrayBuffer): void {
  const c = decodeChunk(bytes);
  world.addTerrainChunk(c.cx, c.cz, view(c));
}

export interface FixturePlacement {
  asset: string;
  x: number;
  y: number;
  z: number;
  q?: number;
  yaw?: number;
  scale?: number;
  door?: number;
}

export interface FixtureJson {
  originX: number;
  originZ: number;
  spacing: number;
  cells: number;
  chunksX: number;
  chunksZ: number;
  terrain?: boolean;
  chunks: string[];
  assets?: Record<string, LocalCollider[]>;
  placements?: FixturePlacement[];
}

/** Builds a world from a fixture manifest and a loader for its chunk files (fs in tests, fetch in the lab). */
export async function loadFixture(json: FixtureJson, load: (name: string) => Promise<ArrayBuffer>): Promise<MotorWorld> {
  const world = new MotorWorld(json.originX, json.originZ, json.spacing, json.cells, json.chunksX, json.chunksZ, json.terrain ?? true);
  for (const name of json.chunks) addChunk(world, await load(name + '.bin'));
  if (json.placements) {
    const placed: PlacedCollider[] = [];
    const cs = { cos: 0, sin: 0 };
    for (const pl of json.placements) {
      if (pl.yaw !== undefined) yawU16(pl.yaw, cs);
      else quarterTurn(pl.q ?? 0, cs);
      const scale = pl.scale ?? 1;
      const door = pl.door ?? 0;
      for (const l of json.assets![pl.asset]!) placed.push(place(l, pl.x, pl.y, pl.z, cs.cos, cs.sin, scale, door));
    }
    world.addColliders(placed);
  }
  return world;
}
