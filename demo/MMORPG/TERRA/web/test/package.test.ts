// @mmorpg/terra package surface (CLINT ask, 2026-11-07): bundle addressing, manifest loading, the view's preconditions.

import { NullEngine, Scene } from '@babylonjs/core';
import { afterEach, describe, expect, it, vi } from 'vitest';
import * as terra from '../src/index';
import { bundleChunkUrl, devBundleBase, loadManifest } from '../src/bundle/manifest';
import { TerraWorldView } from '../src/view/world-view';

describe('bundle addressing (static bake-all layout = dev host layout)', () => {
  it('chunks live under <base>/chunks with the build as cache key, with or without a trailing slash', () => {
    expect(bundleChunkUrl('/world/dev', 3, 7, 'b1')).toBe('/world/dev/chunks/3_7.bin?b=b1');
    expect(bundleChunkUrl('/world/dev/', 3, 7, 'b1')).toBe('/world/dev/chunks/3_7.bin?b=b1');
    expect(bundleChunkUrl('https://cdn.example/w/abc', 0, 0, 'x')).toBe('https://cdn.example/w/abc/chunks/0_0.bin?b=x');
    expect(bundleChunkUrl(devBundleBase('abc'), 1, 2, 'x')).toBe('/api/bundles/abc/chunks/1_2.bin?b=x');
  });
});

describe('loadManifest', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('fetches <base>/world.json and refuses an unknown schema', async () => {
    const seen: string[] = [];
    vi.stubGlobal('fetch', async (url: string) => {
      seen.push(url);
      return new Response(JSON.stringify({ schema: url.includes('old') ? 99 : 1, bundle_id: 'b' }), { status: 200 });
    });
    expect((await loadManifest('/world/dev/')).bundle_id).toBe('b');
    expect(seen[0]).toBe('/world/dev/world.json');
    await expect(loadManifest('/world/old')).rejects.toThrow(/schema 99/);
  });

  it('reads through the caller fetchBytes when given (CLINT D26), never through fetch', async () => {
    vi.stubGlobal('fetch', async () => {
      throw new Error('fetch must not be called');
    });
    const seen: string[] = [];
    const m = await loadManifest('/world/dev', async (url) => {
      seen.push(url);
      return new TextEncoder().encode(JSON.stringify({ schema: 1, bundle_id: 'store' })).buffer as ArrayBuffer;
    });
    expect(m.bundle_id).toBe('store');
    expect(seen).toEqual(['/world/dev/world.json']);
  });

  it('reports an HTTP failure', async () => {
    vi.stubGlobal('fetch', async () => new Response('', { status: 404 }));
    await expect(loadManifest('/world/none')).rejects.toThrow(/HTTP 404/);
  });
});

describe('package entry', () => {
  it('exports the world view, the manifest loader and the chunk decoder', () => {
    expect(typeof terra.TerraWorldView.create).toBe('function');
    expect(typeof terra.loadManifest).toBe('function');
    expect(typeof terra.decodeChunk).toBe('function');
    expect(typeof terra.sampleGround).toBe('function');
    expect(terra.TerraWorldView.preferredEngineOptions).toMatchObject({ useLargeWorldRendering: true, alpha: false });
  });

  it('refuses a left-handed scene before creating anything', async () => {
    const scene = new Scene(new NullEngine());
    await expect(TerraWorldView.create({
      scene, manifest: {} as terra.WorldManifest, chunkBaseUrl: '/w', assetBaseUrl: null,
    })).rejects.toThrow(/right-handed/);
    expect(scene.meshes.length + scene.lights.length + scene.materials.length).toBe(0);
  });
});
