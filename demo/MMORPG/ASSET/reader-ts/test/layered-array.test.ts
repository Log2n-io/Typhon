import { describe, expect, it } from 'vitest';
import { NullEngine } from '@babylonjs/core/Engines/nullEngine';
import { Scene } from '@babylonjs/core/scene';
import { AssetCatalogue } from '../src/catalogue';
import { createImpostorAtlases, createTextureArray, linearFormat } from '../src/arrays';

// Revision 57 (TERRA): fixed-capacity arrays filled lazily, every impostor in one draw.
const LAYOUT = { grid: [8, 3], view_px: 64, yaws: 8, elevations_deg: [0, 40], top: true, width: 512, height: 192 };
const RAW = { schema: 1, version: 72, format_revision: 57, assets: {}, textures: {}, sha256: {}, impostor_layout: LAYOUT };
const noFetch = (async () => ({ ok: false, status: 404, json: async () => null })) as never;

function fakeGl() {
  const calls: { fn: string; args: unknown[] }[] = [];
  const rec = (fn: string) => (...args: unknown[]) => { calls.push({ fn, args }); };
  const gl = {
    TEXTURE_2D_ARRAY: 0x8c1a, TEXTURE_MIN_FILTER: 1, TEXTURE_MAG_FILTER: 2, TEXTURE_WRAP_S: 3, TEXTURE_WRAP_T: 4,
    TEXTURE_MAX_LEVEL: 5, LINEAR_MIPMAP_LINEAR: 6, LINEAR: 7, CLAMP_TO_EDGE: 8, RGBA: 0x1908, UNSIGNED_BYTE: 0x1401,
    createTexture: () => ({}), deleteTexture: rec('deleteTexture'), bindTexture: rec('bindTexture'),
    texStorage3D: rec('texStorage3D'), texParameteri: rec('texParameteri'), texParameterf: rec('texParameterf'),
    compressedTexSubImage3D: rec('compressedTexSubImage3D'), texSubImage3D: rec('texSubImage3D'), getExtension: () => null,
  };
  return { gl: gl as unknown as WebGL2RenderingContext, calls };
}

/** A decoded KTX2 stand-in: the first byte of the file picks the transcoded format, the second the width scale. */
function deps(gl: WebGL2RenderingContext, levels = 3) {
  const fetched: string[] = [];
  return {
    fetched,
    deps: {
      gl,
      fetch: async (url: string) => {
        fetched.push(url);
        const bc7 = !url.includes('etc');
        const wide = url.includes('wide') ? 2 : 1;
        return { ok: true, status: 200, arrayBuffer: async () => new Uint8Array([bc7 ? 1 : 2, wide]).buffer };
      },
      decode: async (b: Uint8Array) => ({
        transcodedFormat: b[0] === 1 ? 0x8e8c : 0x9278,
        mipmaps: Array.from({ length: levels }, (_, l) => ({ data: new Uint8Array(16), width: (512 * b[1]!) >> l, height: 192 >> l })),
      }),
    },
  };
}

function setup() {
  const scene = new Scene(new NullEngine());
  const cat = AssetCatalogue.fromJson('http://assets.test/', RAW, noFetch, () => {});
  return { scene, cat };
}

describe('layered texture arrays (revision 57)', () => {
  it('maps every transcode target to its linear storage (normals never take the sRGB twin)', () => {
    expect(linearFormat(0x8e8c)).toEqual({ internal: 0x8e8c, name: 'RGBA_BPTC_UNORM', block: 16 });
    expect(linearFormat(0x1908).internal).toBe(0x8058);
    expect(() => linearFormat(0x1234)).toThrow();
  });

  it('allocates once at the first decode, the whole capacity, then uploads each layer in call order', async () => {
    const { scene, cat } = setup();
    const { gl, calls } = fakeGl();
    const d = deps(gl);
    const a = createTextureArray(scene, cat, { width: 512, height: 192, capacity: 4, colour: 'srgb', name: 't' }, d.deps);
    expect(a.texture.isReady()).toBe(false);
    expect(a.gpuBytes).toBe(0);
    const [l0, l1] = await Promise.all([a.add('a.ktx2'), a.add('b.ktx2')]);
    expect([l0, l1]).toEqual([0, 1]);
    const storage = calls.filter((c) => c.fn === 'texStorage3D');
    expect(storage).toHaveLength(1);
    expect(storage[0]!.args).toEqual([0x8c1a, 3, 0x8e8d, 512, 192, 4]); // sRGB BC7, 3 levels, capacity depth
    const ups = calls.filter((c) => c.fn === 'compressedTexSubImage3D');
    expect(ups).toHaveLength(6); // 2 layers x 3 mips
    expect(ups.map((c) => c.args[4]).sort()).toEqual([0, 0, 0, 1, 1, 1]); // the layer argument: 3 mips each
    expect(a.format).toBe('SRGB8_ALPHA8_BPTC');
    expect(a.gpuBytes).toBe((128 * 48 + 64 * 24 + 32 * 12) * 16 * 4);
    expect(a.texture.isReady()).toBe(true);
  });

  it('returns the same layer for the same file, decoding it once', async () => {
    const { scene, cat } = setup();
    const { gl } = fakeGl();
    const d = deps(gl);
    const a = createTextureArray(scene, cat, { width: 512, height: 192, capacity: 2, colour: 'linear', name: 'n' }, d.deps);
    expect(await a.add('x.ktx2')).toBe(0);
    expect(await a.add('x.ktx2')).toBe(0);
    expect(d.fetched).toHaveLength(1);
    expect(a.used).toBe(1);
    expect(a.layerOf('x.ktx2')).toBe(0);
    expect(a.format).toBe('RGBA_BPTC_UNORM');
  });

  it('refuses when full, and on a size or format mismatch with the first layer', async () => {
    const { scene, cat } = setup();
    const { gl } = fakeGl();
    const a = createTextureArray(scene, cat, { width: 512, height: 192, capacity: 3, colour: 'srgb', name: 't' }, deps(gl).deps);
    await a.add('a.ktx2');
    await expect(a.add('wide.ktx2')).rejects.toThrow(/1024x192, the array 512x192/);
    await expect(a.add('etc.ktx2')).rejects.toThrow(/transcoded to 0x9278/);
    await expect(a.add('d.ktx2')).rejects.toThrow(/full \(3 layers\)/); // failed layers stay used
  });

  it("refuses a capacity over the GPU's MAX_ARRAY_TEXTURE_LAYERS", () => {
    const { scene, cat } = setup();
    const { gl } = fakeGl();
    const limited = Object.assign(gl, { MAX_ARRAY_TEXTURE_LAYERS: 0x88ff, getParameter: () => 256 });
    expect(() => createTextureArray(scene, cat, { width: 512, height: 192, capacity: 257, colour: 'srgb', name: 't' }, deps(limited).deps))
      .toThrow(/MAX_ARRAY_TEXTURE_LAYERS 256/);
  });

  it('builds the impostor pair at the catalogue layout, and needs one', () => {
    const { scene, cat } = setup();
    const { gl } = fakeGl();
    const atl = createImpostorAtlases(scene, cat, { albedoLayers: 134, normalLayers: 60 }, deps(gl).deps);
    expect([atl.albedo.width, atl.albedo.height, atl.albedo.capacity]).toEqual([512, 192, 134]);
    expect(atl.normal.capacity).toBe(60);
    const bare = AssetCatalogue.fromJson('http://assets.test/', { ...RAW, impostor_layout: undefined }, noFetch, () => {});
    expect(() => createImpostorAtlases(scene, bare, { albedoLayers: 1, normalLayers: 1 }, deps(gl).deps)).toThrow(/impostor_layout/);
  });
});
