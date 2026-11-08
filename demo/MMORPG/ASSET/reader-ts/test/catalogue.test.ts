import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import { AssetCatalogue, AssetFormatError, UnknownAssetError, obbContains, obbLocal, obbWorld, rotateCovers } from '../src/catalogue';
import type { Collider } from '../src/catalogue';

const BASE = 'http://assets.test/';

// The fixtures shared with the C# reader's tests (test-fixtures/): one JSON, two readers.
const FIXTURES = fileURLToPath(new URL('../../test-fixtures/', import.meta.url));
const fixture = (name: string): Record<string, unknown> => JSON.parse(readFileSync(FIXTURES + name, 'utf8'));
const CATALOGUE = fixture('catalogue-7.json');

function fakeFetch(files: Record<string, unknown>) {
  const calls: string[] = [];
  const fn = async (url: string) => {
    calls.push(url);
    const name = url.slice(BASE.length);
    const body = files[name];
    if (body === undefined) throw new AssetFormatError(`GET ${url}: HTTP 404`);
    return new TextEncoder().encode(JSON.stringify(body)).buffer as ArrayBuffer;
  };
  return { fn, calls };
}

describe('AssetCatalogue', () => {
  it('follows the pointer and skips unknown kinds (rule 3)', async () => {
    const skipped: string[] = [];
    const { fn } = fakeFetch({ 'catalogue.json': { schema: 1, version: 7, catalogue: 'catalogue-7.json' }, 'catalogue-7.json': CATALOGUE });
    const cat = await AssetCatalogue.load('http://assets.test', { fetchBytes: fn, onSkip: (id) => skipped.push(id) });
    expect(cat.version).toBe(7);
    expect(cat.size).toBe(6);
    expect(skipped).toEqual(['kk.future.thing']);
    expect(cat.has('kk.future.thing')).toBe(false);
  });

  it('loads a pinned version without reading the pointer', async () => {
    const { fn, calls } = fakeFetch({ 'catalogue-7.json': CATALOGUE });
    const cat = await AssetCatalogue.load(BASE, { fetchBytes: fn, version: 7, onSkip: () => {} });
    expect(cat.version).toBe(7);
    expect(calls).toEqual([`${BASE}catalogue-7.json`]);
  });

  it('refuses an unknown schema (rule 1)', async () => {
    const { fn } = fakeFetch({ 'catalogue.json': { schema: 2, version: 1, catalogue: 'catalogue-1.json' } });
    await expect(AssetCatalogue.load(BASE, { fetchBytes: fn })).rejects.toBeInstanceOf(AssetFormatError);
    const { fn: fn2 } = fakeFetch({ 'catalogue-1.json': { ...CATALOGUE, schema: 3 } });
    await expect(AssetCatalogue.load(BASE, { fetchBytes: fn2, version: 1 })).rejects.toBeInstanceOf(AssetFormatError);
  });

  it('queries by kind, all tags, any tag and id prefix, sorted by id', async () => {
    const { fn } = fakeFetch({ 'catalogue-7.json': CATALOGUE });
    const cat = await AssetCatalogue.load(BASE, { fetchBytes: fn, version: 7, onSkip: () => {} });
    expect(cat.query({ kind: 'prop' }).map(([id]) => id)).toEqual(['kk.city.building_a', 'kk.dungeon.wall_corner', 'kk.forest.rock_1_a.color2', 'kk.forest.tree_1_a.color1', 'kk.platformer.bomb_a.red']);
    expect(cat.query({ tags: ['pack:forest', 'variant:color1'] }).map(([id]) => id)).toEqual(['kk.forest.tree_1_a.color1']);
    expect(cat.query({ anyTags: ['rig:medium', 'variant:color2'] }).map(([id]) => id)).toEqual(['kk.adv.knight', 'kk.forest.rock_1_a.color2']);
    expect(cat.query({ idPrefix: 'kk.adv.' }).map(([id]) => id)).toEqual(['kk.adv.knight']);
    expect(cat.tagValues('variant')).toEqual(['color1', 'color2']);
  });

  it('resolves URLs from catalogue names only and throws on an unknown id', async () => {
    const { fn } = fakeFetch({ 'catalogue-7.json': CATALOGUE });
    const cat = await AssetCatalogue.load(BASE, { fetchBytes: fn, version: 7, onSkip: () => {} });
    expect(cat.glbUrl('kk.forest.tree_1_a.color1')).toBe(`${BASE}kk.forest.tree_1_a.color1-1.glb`);
    expect(() => cat.get('kk.nope')).toThrow(UnknownAssetError);
  });

  it('fetches a descriptor once, checks its schema, and retries after a failure', async () => {
    const files: Record<string, unknown> = { 'catalogue-7.json': CATALOGUE };
    const { fn, calls } = fakeFetch(files);
    const cat = await AssetCatalogue.load(BASE, { fetchBytes: fn, version: 7, onSkip: () => {} });
    await expect(cat.descriptor('kk.adv.knight')).rejects.toBeInstanceOf(AssetFormatError); // 404
    files['kk.adv.knight-1.json'] = fixture('kk.adv.knight-1.json');
    const d1 = await cat.descriptor('kk.adv.knight');
    const d2 = await cat.descriptor('kk.adv.knight');
    expect(d1).toBe(d2);
    expect(d1.rig?.name).toBe('medium');
    expect(calls.filter((c) => c.endsWith('kk.adv.knight-1.json'))).toHaveLength(2);
    files['kk.adv.knight-1.json'] = { schema: 9 };
    const fresh = await AssetCatalogue.load(BASE, { fetchBytes: fn, version: 7, onSkip: () => {} });
    await expect(fresh.descriptor('kk.adv.knight')).rejects.toBeInstanceOf(AssetFormatError);
  });

  it('rotates covers by quarter turns, +Z to +X per turn (§5.4 test vector)', () => {
    expect([0, 1, 2, 3].map((q) => rotateCovers(['-x', '+z'], q))).toEqual([['-x', '+z'], ['+z', '+x'], ['+x', '-z'], ['-z', '-x']]);
  });

  it('reads the tile summary from the catalogue', async () => {
    const { fn } = fakeFetch({ 'catalogue-7.json': CATALOGUE, 'kk.platformer.bomb_a.red-3.json': fixture('kk.platformer.bomb_a.red-3.json') });
    const cat = await AssetCatalogue.load(BASE, { fetchBytes: fn, version: 7, onSkip: () => {} });
    expect(cat.get('kk.dungeon.wall_corner').tile).toEqual({ slot: 'vertex', covers: ['-x', '+z'] });
    expect(cat.get('kk.platformer.bomb_a.red').weapon).toEqual({ hand: 'main', family: 'thrown' });
    expect(cat.get('kk.forest.rock_1_a.color2').variant_of).toBe('kk.forest.rock_1_a.color1');
    expect(cat.get('kk.forest.rock_1_a.color2').variant_uv_offset).toEqual([0.125, 0]);
    const bomb = await cat.descriptor('kk.platformer.bomb_a.red');
    expect(bomb.weapon).toEqual({ hand: 'main', family: 'thrown', grip: { pos: [0, 0, 0], rot: [0, 0, 0, 1] }, grip_verified: false, for_rig: 'medium', hand_scale: 0.35, sheath: 'hip.r' });
  });
});

describe('obb colliders (revision 55)', () => {
  // the asymmetric 3-4-5 case (D12): a wrong sign or a swapped axis lands elsewhere
  const c: Collider = { role: 'wall', shape: 'obb', center: [1, 2, -1], half: [2.5, 2, 1.5], axis_x: [0.6, 0.8] };
  it('maps local (2, 1) to world offset (0.4, 2.2) and back', () => {
    const [x, z] = obbWorld(c, 2, 1);
    expect(x - 1).toBeCloseTo(0.4, 12);
    expect(z + 1).toBeCloseTo(2.2, 12);
    const [u, w] = obbLocal(c, x, z);
    expect(u).toBeCloseTo(2, 12);
    expect(w).toBeCloseTo(1, 12);
  });
  it('contains by local extents, not world ones', () => {
    expect(obbContains(c, [1 + 0.4, 2, -1 + 2.2])).toBe(true); // local (2, 1): inside (2.5, 1.5)
    const [x, z] = obbWorld(c, 1, 1.6); // local w 1.6 > 1.5
    expect(obbContains(c, [x, 2, z])).toBe(false);
  });
  it('a quarter turn is a swap and a negation', () => {
    const turned: Collider = { ...c, center: [0, 2, 0], axis_x: [0.8, -0.6] }; // [a, b] -> [b, -a]
    const [x, z] = obbWorld(turned, 2, 1);
    const [x0, z0] = obbWorld({ ...c, center: [0, 2, 0] }, 2, 1);
    expect(x).toBeCloseTo(z0, 12); // +90 deg about +Y (glTF): (x, z) -> (z, -x)
    expect(z).toBeCloseTo(-x0, 12);
  });
});
