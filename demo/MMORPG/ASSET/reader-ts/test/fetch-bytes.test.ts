import { afterEach, describe, expect, it, vi } from 'vitest';
import { NullEngine } from '@babylonjs/core/Engines/nullEngine';
import { Scene } from '@babylonjs/core/scene';
import { AssetCatalogue, type FetchBytes } from '../src/catalogue';
import { createTextureArray } from '../src/arrays';
import { blobUrl } from '../src/babylon';

// Revision 62 (D26, CLINT): every read goes through the injected FetchBytes, never the global fetch.
const RAW = { schema: 1, version: 78, format_revision: 62, assets: {}, textures: {}, sha256: {} };
const enc = (o: unknown) => new TextEncoder().encode(JSON.stringify(o)).buffer as ArrayBuffer;

function store(files: Record<string, ArrayBuffer>) {
  const urls: string[] = [];
  const fetchBytes: FetchBytes = async (url) => {
    urls.push(url);
    const b = files[url];
    if (!b) throw new Error(`404 ${url}`);
    return b;
  };
  return { urls, fetchBytes };
}

afterEach(() => vi.unstubAllGlobals());

describe('FetchBytes (revision 62, D26)', () => {
  it('loads the catalogue through fetchBytes and exposes it; the global fetch is never called', async () => {
    const global = vi.fn();
    vi.stubGlobal('fetch', global);
    const s = store({
      'http://a.test/catalogue.json': enc({ schema: 1, catalogue: 'catalogue-78.json' }),
      'http://a.test/catalogue-78.json': enc(RAW),
    });
    const cat = await AssetCatalogue.load('http://a.test', { fetchBytes: s.fetchBytes });
    expect(cat.version).toBe(78);
    expect(s.urls).toEqual(['http://a.test/catalogue.json', 'http://a.test/catalogue-78.json']);
    expect(cat.fetchBytes).toBe(s.fetchBytes);
    expect(cat.injectedFetchBytes).toBe(true);
    expect(global).not.toHaveBeenCalled();
  });

  it('a catalogue without fetchBytes reads the network (and says so)', () => {
    const cat = AssetCatalogue.fromJson('http://a.test/', RAW);
    expect(cat.injectedFetchBytes).toBe(false);
  });

  it('texture-array layers are read through the catalogue fetchBytes, not fetch', async () => {
    const global = vi.fn();
    vi.stubGlobal('fetch', global);
    const s = store({ 'http://a.test/l.ktx2': new Uint8Array([1]).buffer as ArrayBuffer });
    const cat = AssetCatalogue.fromJson('http://a.test/', RAW, s.fetchBytes);
    const gl = {
      TEXTURE_2D_ARRAY: 1, createTexture: () => ({}), bindTexture() {}, texStorage3D() {}, texParameteri() {},
      texParameterf() {}, compressedTexSubImage3D() {}, texSubImage3D() {}, getExtension: () => null, deleteTexture() {},
    } as unknown as WebGL2RenderingContext;
    const decode = async () => ({ transcodedFormat: 0x8e8c, mipmaps: [{ data: new Uint8Array(16), width: 4, height: 4 }] });
    const a = createTextureArray(new Scene(new NullEngine()), cat, { width: 4, height: 4, capacity: 1, colour: 'linear', name: 't' },
      { gl, decode });
    expect(await a.add('l.ktx2')).toBe(0);
    expect(s.urls).toEqual(['http://a.test/l.ktx2']);
    expect(global).not.toHaveBeenCalled();
  });

  it('blobUrl reads each URL once per byte source and gives one URL for it (a shared texture stays one GPU texture)', async () => {
    let n = 0;
    vi.stubGlobal('URL', Object.assign(Object.create(URL), { createObjectURL: () => `blob:${++n}` }));
    const s = store({ 'http://a.test/t.ktx2': new Uint8Array([1, 2]).buffer as ArrayBuffer });
    const cat = AssetCatalogue.fromJson('http://a.test/', RAW, s.fetchBytes);
    const [u1, u2] = await Promise.all([blobUrl(cat, 'http://a.test/t.ktx2'), blobUrl(cat, 'http://a.test/t.ktx2')]);
    expect(u1).toBe(u2);
    expect(s.urls).toHaveLength(1);
    await expect(blobUrl(cat, 'http://a.test/missing.png')).rejects.toThrow(/404/);
    await expect(blobUrl(cat, 'http://a.test/missing.png')).rejects.toThrow(/404/); // a failure is not memoised
    expect(s.urls.filter((u) => u.endsWith('missing.png'))).toHaveLength(2);
  });
});
