/**
 * KTX2 trial (01-texture-format.md, check b): what Babylon 9.26.2 does with the UASTC atlases on this browser, and
 * what it costs. Loads the trial set (public/trial, built at the policy sizes) through Babylon's KTX2 path with
 * self-hosted decoders, then the same atlases as PNG from `asset serve`, and reports:
 * caps, the engine format chosen, first-texture latency (worker + decoder wasm), and the time for the whole set.
 * Query: `?rgba=1` forces the no-BC7/ASTC fallback (useRGBAIfASTCBC7NotAvailableWhenUASTC + forceRGBA test).
 */
import { AbstractEngine } from '@babylonjs/core/Engines/abstractEngine';
import { Engine } from '@babylonjs/core/Engines/engine';
import '@babylonjs/core/Materials/Textures/Loaders/ktxTextureLoader';
import { Texture } from '@babylonjs/core/Materials/Textures/texture';
import { KhronosTextureContainer2 } from '@babylonjs/core/Misc/khronosTextureContainer2';
import { Scene } from '@babylonjs/core/scene';

interface Entry { id: string; file: string; bytes: number; size: string; png: string }

const params = new URLSearchParams(location.search);
const out = document.getElementById('out')!;
const root = new URL(`/vendor/babylon-${AbstractEngine.Version}/`, location.href).href;
const ktx = `${root}ktx2Transcoders/1/`;
KhronosTextureContainer2.URLConfig = {
  jsDecoderModule: `${root}babylon.ktx2Decoder.js`,
  wasmUASTCToASTC: `${ktx}uastc_astc.wasm`,
  wasmUASTCToBC7: `${ktx}uastc_bc7.wasm`,
  wasmUASTCToRGBA_UNORM: `${ktx}uastc_rgba8_unorm_v2.wasm`,
  wasmUASTCToRGBA_SRGB: `${ktx}uastc_rgba8_srgb_v2.wasm`,
  wasmUASTCToR8_UNORM: `${ktx}uastc_r8_unorm.wasm`,
  wasmUASTCToRG8_UNORM: `${ktx}uastc_rg8_unorm.wasm`,
  jsMSCTranscoder: `${ktx}msc_basis_transcoder.js`,
  wasmMSCTranscoder: `${ktx}msc_basis_transcoder.wasm`,
  wasmZSTDDecoder: `${root}zstddec.wasm`,
};
if (params.get('rgba')) {
  KhronosTextureContainer2.DefaultDecoderOptions.useRGBAIfASTCBC7NotAvailableWhenUASTC = true;
  KhronosTextureContainer2.DefaultDecoderOptions.forceRGBA = true;
}

const engine = new Engine(document.getElementById('c') as HTMLCanvasElement, false, { alpha: false });
const scene = new Scene(engine);
const caps = engine.getCaps();

const textures: Texture[] = [];

/** Mean RGB of level 0 read back at an explicit size (RGBA textures only: compressed ones cannot be read back). */
async function meanLevel0(tex: Texture, w: number, h: number): Promise<number[]> {
  const px = (await engine._readTexturePixels(tex.getInternalTexture()!, w, h, -1, 0)) as Uint8Array;
  const sum = [0, 0, 0];
  for (let i = 0; i < px.length; i += 4) for (let c = 0; c < 3; c++) sum[c]! += px[i + c]!;
  return sum.map((s) => Math.round(s / (px.length / 4)));
}

function load(url: string): Promise<{ ms: number; format: number; w: number }> {
  const t0 = performance.now();
  return new Promise((resolve, reject) => {
    const tex = new Texture(url, scene, false, false, Texture.TRILINEAR_SAMPLINGMODE,
      () => {
        const it = tex.getInternalTexture()!;
        textures.push(tex);
        resolve({ ms: performance.now() - t0, format: it.format, w: it.width });
      },
      (msg) => reject(new Error(`${url}: ${msg}`)));
  });
}

(async () => {
  const list: Entry[] = await (await fetch('/trial/manifest.json')).json();
  const res: Record<string, unknown> = {
    caps: { astc: !!caps.astc, bptc: !!caps.bptc, etc2: !!caps.etc2, etc1: !!caps.etc1, s3tc: !!caps.s3tc },
    rgbaForced: !!params.get('rgba'),
  };
  const first = await load(`/trial/${list[0]!.file}`);
  res['firstKtx2'] = first;
  if (params.get('rgba')) {
    // The texture reports 1×1 (InternalTexture size left at the last mip). Read level 0 at its real size (256² for the
    // first trial atlas) and compare with the same PNG, downscaled by the canvas, to see whether the DATA is right.
    const ktxMean = await meanLevel0(textures[0]!, 256, 256);
    const img = new Image();
    img.src = `http://127.0.0.1:5300/${list[0]!.png}`;
    img.crossOrigin = 'anonymous';
    await img.decode();
    const c = document.createElement('canvas');
    c.width = c.height = 256;
    const g = c.getContext('2d')!;
    g.drawImage(img, 0, 0, 256, 256);
    const d = g.getImageData(0, 0, 256, 256).data;
    const sum = [0, 0, 0];
    for (let i = 0; i < d.length; i += 4) for (let k = 0; k < 3; k++) sum[k]! += d[i + k]!;
    res['rgbaContent'] = { ktx2Level0Mean: ktxMean, pngMean: sum.map((s) => Math.round(s / (d.length / 4))) };
  }
  const t1 = performance.now();
  const rest = await Promise.all(list.slice(1).map((e) => load(`/trial/${e.file}`)));
  res['restKtx2'] = { count: rest.length, wallMs: Math.round(performance.now() - t1), bytes: list.reduce((s, e) => s + e.bytes, 0) };
  res['formats'] = [...new Set([first, ...rest].map((r) => r.format))];
  res['widths'] = [...new Set([first, ...rest].map((r) => r.w))].sort((a, b) => a - b);
  // PNG baseline: same atlases, as shipped, from asset serve.
  const t2 = performance.now();
  await Promise.all(list.map((e) => load(`http://127.0.0.1:5300/${e.png}`)));
  res['png'] = { count: list.length, wallMs: Math.round(performance.now() - t2) };
  const vendor = performance.getEntriesByType('resource').filter((r) => r.name.includes('/vendor/')) as PerformanceResourceTiming[];
  res['decoderFiles'] = vendor.map((r) => ({ file: r.name.split('/').pop(), bytes: r.encodedBodySize || r.transferSize }));
  (window as unknown as { __trial: unknown }).__trial = res;
  out.textContent = JSON.stringify(res, null, 1);
})().catch((e: unknown) => {
  out.textContent = `failed: ${String(e)}`;
  (window as unknown as { __trial: unknown }).__trial = { error: String(e) };
});
