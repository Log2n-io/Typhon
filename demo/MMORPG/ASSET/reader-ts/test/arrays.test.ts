import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import { KhronosTextureContainer2 } from '@babylonjs/core/Misc/khronosTextureContainer2';
import { AssetCatalogue } from '../src/catalogue';
import { characterLayer, srgbFormat } from '../src/arrays';

const FIXTURES = fileURLToPath(new URL('../../test-fixtures/', import.meta.url));
const CATALOGUE = JSON.parse(readFileSync(FIXTURES + 'catalogue-7.json', 'utf8'));

describe('character texture arrays', () => {
  it('pins the Babylon KTX2 decode entry point the helper relies on (fails loudly on a Babylon upgrade)', () => {
    expect(typeof (KhronosTextureContainer2.prototype as unknown as Record<string, unknown>)._decodeAsync).toBe('function');
  });

  it('stores every transcode target in its sRGB twin (the remap luminance ratio depends on it)', () => {
    expect(srgbFormat(0x8e8c)).toEqual({ srgb: 0x8e8d, name: 'SRGB8_ALPHA8_BPTC', block: 16 }); // BC7
    expect(srgbFormat(0x93b0).srgb).toBe(0x93d0); // ASTC 4x4
    expect(srgbFormat(0x8058).srgb).toBe(0x8c43); // RGBA8 fallback
    expect(() => srgbFormat(0x1234)).toThrow();
  });

  it('reads the manifest and each character layer from the catalogue', () => {
    const cat = AssetCatalogue.fromJson('http://assets.test/', CATALOGUE, (async () => ({ ok: false, status: 404, json: async () => null })) as never, () => {});
    expect(cat.textureArrays.get('char512')).toEqual({ size: 512, layers: ['kk.adv.knight_texture.uastc512-1.ktx2'], max_mip: 4 });
    expect(characterLayer(cat, 'kk.adv.knight')).toEqual({ array: 'char512', layer: 0 });
    expect(characterLayer(cat, 'kk.forest.tree_1_a.color1')).toBeNull();
  });
});
