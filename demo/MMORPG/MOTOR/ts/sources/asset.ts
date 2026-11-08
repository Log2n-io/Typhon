// ASSET collider descriptors → LocalCollider, and TERRA chunk instances → PlacedCollider (one group per chunk).
// Twin of Mmorpg.Motor.Sources/AssetSource.cs and TerraSource.ChunkColliders. Parsing stays ASSET's and TERRA's (R3).
import type { Collider } from '../../../ASSET/reader-ts/src/catalogue';
import type { ChunkData } from '../../../TERRA/web/src/bundle/chunk-codec';
import { ColliderRole, ColliderShape, place, type LocalCollider, type PlacedCollider } from '../src/colliders';
import { yawU16 } from '../src/detmath';

/** TERRA instance scale: u16 / 4096 (TERRA README §4.2, ChunkCodec.ScaleOne). */
export const SCALE_ONE = 4096;

/**
 * A descriptor's `colliders` → LocalCollider[] (see AssetSource.ToLocal, C#). `obb` is read natively, so `colliders_aabb` is
 * never needed; an unknown shape or role throws (OBB rule 3: never skip a collider).
 */
export function toLocal(colliders: readonly Collider[] | undefined): LocalCollider[] {
  const result: LocalCollider[] = [];
  for (const c of colliders ?? []) {
    const l: LocalCollider = { shape: 0, role: role(c.role), cx: 0, cy: 0, cz: 0, hx: 0, hy: 0, hz: 0, ax: 0, az: 0, radius: 0, fx: 0, fy: 0, fz: 0, tx: 0, ty: 0, tz: 0, width: 0 };
    switch (c.shape) {
      case 'box':
        l.shape = ColliderShape.Obb;
        [l.cx, l.cy, l.cz] = c.center!;
        l.hx = c.size![0] * 0.5;
        l.hy = c.size![1] * 0.5;
        l.hz = c.size![2] * 0.5;
        l.ax = 1;
        l.az = 0;
        break;
      case 'obb':
        l.shape = ColliderShape.Obb;
        [l.cx, l.cy, l.cz] = c.center!;
        [l.hx, l.hy, l.hz] = c.half!;
        [l.ax, l.az] = c.axis_x!;
        break;
      case 'cylinder':
        l.shape = ColliderShape.Cylinder;
        [l.cx, l.cy, l.cz] = c.center!;
        l.hy = c.height! * 0.5;
        l.radius = c.radius!;
        break;
      case 'ramp':
        l.shape = ColliderShape.Ramp;
        [l.fx, l.fy, l.fz] = c.from!;
        [l.tx, l.ty, l.tz] = c.to!;
        l.width = c.width!;
        break;
      default:
        throw new Error(`MOTOR: collider shape '${(c as Collider).shape}' is unknown`);
    }
    result.push(l);
  }
  return result;
}

function role(r: string): number {
  switch (r) {
    case 'obstacle':
      return ColliderRole.Obstacle;
    case 'wall':
      return ColliderRole.Wall;
    case 'floor':
      return ColliderRole.Floor;
    case 'door':
      return ColliderRole.Door;
    default:
      throw new Error(`MOTOR: collider role '${r}' is unknown`);
  }
}

/**
 * A decoded chunk's prop instances as world colliders (see TerraSource.ChunkColliders, C#): instance yaw u16, scale u16 / 4096,
 * position chunk origin + instance offset. `table[i]` = colliders of the chunk-bundle asset index i (world.json assets[i]); empty or null
 * = walk-through, an index outside the table throws (as C#). Add the result as one group per chunk (`world.addColliders`) and remove it when the chunk unloads; load order
 * does not matter (canonical collider order, MOTOR README §12).
 */
export function chunkColliders(c: ChunkData, table: readonly (readonly LocalCollider[] | null)[]): PlacedCollider[] {
  const placed: PlacedCollider[] = [];
  const cs = { cos: 0, sin: 0 };
  for (const i of c.instances) {
    if (i.asset >= table.length) throw new Error(`MOTOR: chunk ${c.cx},${c.cz} instance asset ${i.asset} is outside the table (${table.length})`);
    const cols = table[i.asset];
    if (!cols || cols.length === 0) continue;
    yawU16(i.yaw, cs);
    const scale = i.scale / SCALE_ONE;
    for (const l of cols) placed.push(place(l, c.originX + i.x, i.y, c.originZ + i.z, cs.cos, cs.sin, scale, 0));
  }
  return placed;
}
