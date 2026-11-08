// Twin of Mmorpg.Motor/MotorQuery.cs (golden/support.json).
import { NO_SUPPORT, support } from './contact';
import { MAX_CANDIDATES } from './motor';
import type { MotorParams } from './types';
import type { GroundHit, MotorWorld } from './world';

export const SupportKind = { None: 0, Terrain: 1, Collider: 2 } as const;

const cand = new Int32Array(MAX_CANDIDATES);
const hit: GroundHit = { y: 0, nx: 0, ny: 0, nz: 0 };
const NO_DOORS = new Uint32Array(0);

/** Output of supportAt (reused by the caller): y is float32-rounded, unchanged when kind = None. */
export interface SupportOut {
  y: number;
  kind: number;
}

/**
 * See MotorQuery.SupportAt (C#): the highest of the terrain under (x, z) and the collider surfaces with top <= yHint + stepUp.
 * yHint = the remote's previous y; up ≤ stepUp per call, down unlimited (a ledge lands on the lower surface).
 */
export function supportAt(world: MotorWorld, p: MotorParams, x: number, z: number, yHint: number, out: SupportOut, doorsOpen: Uint32Array = NO_DOORS): number {
  let best = NO_SUPPORT;
  let kind: number = SupportKind.None;
  if (world.groundAt(x, z, hit)) {
    best = hit.y;
    kind = SupportKind.Terrain;
  }
  const reach = p.radius + 0.5;
  const n = world.gather(x - reach, z - reach, x + reach, z + reach, cand);
  if (n > 0) {
    const c = support(world, cand, n, doorsOpen, x, z, p, yHint + p.stepUp);
    if (c > best) {
      best = c;
      kind = SupportKind.Collider;
    }
  }
  if (kind !== SupportKind.None) out.y = Math.fround(best);
  out.kind = kind;
  return kind;
}
