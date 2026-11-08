import { existsSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import type { Collider } from '../../../ASSET/reader-ts/src/catalogue';
import type { ChunkData } from '../../../TERRA/web/src/bundle/chunk-codec';
import { place, type LocalCollider } from '../src/colliders';
import { yawU16 } from '../src/detmath';
import { chunkColliders, toLocal } from '../sources/asset';
import { GOLDEN } from './golden';

const ASSETS = join(GOLDEN, '..', '..', 'ASSET', 'build', 'assets');

describe('TS AssetSource', () => {
  // golden/fixtures/kit holds C# AssetSource.ToLocal output for six real descriptors at pinned revisions.
  it('toLocal = C# AssetSource.ToLocal on the kit descriptors', () => {
    const fx = JSON.parse(readFileSync(join(GOLDEN, 'fixtures', 'kit', 'fixture.json'), 'utf8')) as {
      revisions: Record<string, number>;
      assets: Record<string, LocalCollider[]>;
    };
    let n = 0;
    for (const [id, rev] of Object.entries(fx.revisions)) {
      const path = join(ASSETS, `${id}-${rev}.json`);
      expect(existsSync(path), path).toBe(true);
      const d = JSON.parse(readFileSync(path, 'utf8')) as { colliders?: Collider[] };
      expect(toLocal(d.colliders)).toEqual(fx.assets[id]);
      n += fx.assets[id]!.length;
    }
    expect(n).toBeGreaterThan(6);
  });

  it('unknown shape or role throws', () => {
    expect(() => toLocal([{ role: 'obstacle', shape: 'sphere' } as unknown as Collider])).toThrow();
    expect(() => toLocal([{ role: 'lava', shape: 'box', center: [0, 0, 0], size: [1, 1, 1] } as unknown as Collider])).toThrow();
  });

  it('chunkColliders: origin + offset, yaw u16, scale / 4096, walk-through skipped', () => {
    const box = toLocal([{ role: 'obstacle', shape: 'box', center: [0.5, 0.5, 0], size: [1, 1, 2] }]);
    const c = {
      originX: 64,
      originZ: -128,
      instances: [
        { asset: 0, keepRank: 0, flags: 0, x: 3, y: 1.5, z: 7, yaw: 16384, scale: 6144 },
        { asset: 1, keepRank: 0, flags: 0, x: 1, y: 0, z: 1, yaw: 0, scale: 4096 },
      ],
    } as unknown as ChunkData;
    const cs = { cos: 0, sin: 0 };
    yawU16(16384, cs);
    expect(chunkColliders(c, [box, []])).toEqual([place(box[0]!, 67, 1.5, -121, cs.cos, cs.sin, 1.5, 0)]);
    expect(chunkColliders(c, [box, null])).toHaveLength(1);
    expect(() => chunkColliders(c, [box])).toThrow(); // asset 1 outside the table, as C#
  });
});
