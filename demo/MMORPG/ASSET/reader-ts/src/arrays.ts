/**
 * Character texture arrays (ASSET_FORMAT §4.2, revisions 21 and 27; API agreed with AVATR via mmo-main).
 *
 * `loadCharacterArrays` builds one GPU 2D-array texture per manifest key from the per-layer KTX2 files: each layer is
 * transcoded by Babylon's KTX2 worker pool (the reader's self-hosted decoders, never a CDN) to the best format the GPU
 * supports, uploaded with its full mip chain into a WebGL2 TEXTURE_2D_ARRAY with an sRGB internal format, and the
 * sampler's max LOD is clamped to the manifest's `max_mip` (below it, the whole-image mips blend palette swatches).
 * Trilinear + anisotropy 4. WebGL2 only for now (WebGPU: a clear error).
 *
 * It relies on Babylon's internal `KhronosTextureContainer2._decodeAsync`, which Babylon keeps separate from its 2D
 * upload "so consumers that build their own texture (2D array textures)" can reuse the worker pool; the reader test pins
 * it.
 */
import { BaseTexture } from '@babylonjs/core/Materials/Textures/baseTexture';
import { InternalTexture, InternalTextureSource } from '@babylonjs/core/Materials/Textures/internalTexture';
import type { Material } from '@babylonjs/core/Materials/material';
import { KhronosTextureContainer2 } from '@babylonjs/core/Misc/khronosTextureContainer2';
import type { Scene } from '@babylonjs/core/scene';
import type { AssetCatalogue } from './catalogue';
import { catalogueDecodersUrl, configureDecoders } from './babylon';

export type ArrayKey = 'char512' | 'char1024';

export interface CharacterArray {
  readonly key: string;
  readonly size: number;
  /** Layer files, manifest order = layer index. */
  readonly layers: readonly string[];
  /** The 2D-array texture (sRGB, mipmapped, max LOD clamped). Bind it to a `sampler2DArray`. */
  readonly texture: BaseTexture;
  /** GL internal format name the layers were transcoded to (`SRGB8_ALPHA8_BPTC`, `SRGB8_ALPHA8_ASTC_4x4`, …). */
  readonly format: string;
  /** GPU bytes of the whole array, mips included (D23). */
  readonly gpuBytes: number;
  readonly maxMip: number;
  dispose(): void;
}

interface DecodedMip {
  data: Uint8Array;
  width: number;
  height: number;
}
interface Decoded {
  transcodedFormat: number;
  mipmaps: DecodedMip[];
}
interface Ktx2Internals {
  _decodeAsync(data: ArrayBufferView, options?: unknown): Promise<Decoded>;
}

/** Transcoded (linear) GL format → its sRGB twin, the name, bytes per 4x4 block (0 = uncompressed RGBA8). */
const SRGB: Record<number, { srgb: number; name: string; block: number }> = {
  0x8e8c: { srgb: 0x8e8d, name: 'SRGB8_ALPHA8_BPTC', block: 16 }, // BC7
  0x93b0: { srgb: 0x93d0, name: 'SRGB8_ALPHA8_ASTC_4x4', block: 16 },
  0x9278: { srgb: 0x9279, name: 'SRGB8_ALPHA8_ETC2_EAC', block: 16 },
  0x9274: { srgb: 0x9275, name: 'SRGB8_ETC2', block: 8 },
  0x83f3: { srgb: 0x8c4f, name: 'SRGB_ALPHA_S3TC_DXT5', block: 16 },
  0x83f0: { srgb: 0x8c4c, name: 'SRGB_S3TC_DXT1', block: 8 },
  0x8058: { srgb: 0x8c43, name: 'SRGB8_ALPHA8', block: 0 }, // RGBA8 fallback (01-texture-format: never ETC1S/BC1)
  0x1908: { srgb: 0x8c43, name: 'SRGB8_ALPHA8', block: 0 }, // gl.RGBA as returned by some decoder paths
};

/** The sRGB internal format to store a transcoded format in (exported for tests). */
export function srgbFormat(transcoded: number): { srgb: number; name: string; block: number } {
  const f = SRGB[transcoded];
  if (!f) throw new Error(`character arrays: unsupported transcoded format 0x${transcoded.toString(16)}`);
  return f;
}

function mipBytes(w: number, h: number, block: number): number {
  return block ? Math.ceil(w / 4) * Math.ceil(h / 4) * block : w * h * 4;
}

/** The array and layer of a curated character (its catalogue `texture_array`), or null. */
export function characterLayer(catalogue: AssetCatalogue, id: string): { array: string; layer: number } | null {
  const t = catalogue.get(id).texture_array;
  return t ? { array: t.array, layer: t.layer } : null;
}

/**
 * The KHR_texture_transform Babylon applied to a material's base colour texture: read it per material BEFORE dropping
 * the texture for the array path (curated GLBs quantize UVs through it; paladin lod0 has two materials).
 */
export function textureTransformOf(material: Material): { scale: [number, number]; offset: [number, number] } {
  const m = material as unknown as { albedoTexture?: TexLike; diffuseTexture?: TexLike };
  const t = m.albedoTexture ?? m.diffuseTexture;
  return t ? { scale: [t.uScale, t.vScale], offset: [t.uOffset, t.vOffset] } : { scale: [1, 1], offset: [0, 0] };
}
interface TexLike { uScale: number; vScale: number; uOffset: number; vOffset: number }

interface BuiltArray {
  texture: BaseTexture;
  format: string;
  gpuBytes: number;
  maxMip: number;
  dispose(): void;
}

/** Transcodes `files` (one KTX2 per layer, all width x height) and uploads them as one sRGB 2D array. */
async function buildArray(
  scene: Scene,
  catalogue: AssetCatalogue,
  files: readonly string[],
  width: number,
  height: number,
  maxMipWanted: number | undefined,
  name: string,
  onLayer?: (i: number, n: number) => void,
): Promise<BuiltArray> {
  const engine = scene.getEngine() as unknown as { _gl?: WebGL2RenderingContext; isWebGPU?: boolean };
  if (engine.isWebGPU || !engine._gl || typeof (engine._gl as WebGL2RenderingContext).texStorage3D !== 'function') {
    throw new Error('texture arrays: WebGL2 only for now');
  }
  const gl = engine._gl;
  configureDecoders(catalogueDecodersUrl(catalogue));
  const ktx = new KhronosTextureContainer2(scene.getEngine()) as unknown as Ktx2Internals;
  if (typeof ktx._decodeAsync !== 'function') {
    throw new Error('texture arrays: Babylon KhronosTextureContainer2._decodeAsync is gone (Babylon upgrade)');
  }
  let done = 0;
  const decoded = await Promise.all(files.map(async (file) => {
    const res = await fetch(catalogue.url(file));
    if (!res.ok) throw new Error(`GET ${file}: HTTP ${res.status}`);
    const d = await ktx._decodeAsync(new Uint8Array(await res.arrayBuffer()));
    onLayer?.(++done, files.length);
    return d;
  }));
  const fmt = srgbFormat(decoded[0]!.transcodedFormat);
  if (decoded.some((d) => d.transcodedFormat !== decoded[0]!.transcodedFormat || d.mipmaps[0]!.width !== width || d.mipmaps[0]!.height !== height)) {
    throw new Error(`${name}: layers decoded to different formats or sizes`);
  }
  const levels = Math.min(...decoded.map((d) => d.mipmaps.length));
  const tex = gl.createTexture()!;
  gl.bindTexture(gl.TEXTURE_2D_ARRAY, tex);
  gl.texStorage3D(gl.TEXTURE_2D_ARRAY, levels, fmt.srgb, width, height, files.length);
  let bytes = 0;
  for (let level = 0; level < levels; level++) {
    for (const [layer, d] of decoded.entries()) {
      const mip = d.mipmaps[level]!;
      if (fmt.block) {
        gl.compressedTexSubImage3D(gl.TEXTURE_2D_ARRAY, level, 0, 0, layer, mip.width, mip.height, 1, fmt.srgb, mip.data);
      } else {
        gl.texSubImage3D(gl.TEXTURE_2D_ARRAY, level, 0, 0, layer, mip.width, mip.height, 1, gl.RGBA, gl.UNSIGNED_BYTE, mip.data);
      }
      bytes += mipBytes(mip.width, mip.height, fmt.block);
    }
  }
  const maxMip = Math.min(maxMipWanted ?? levels - 1, levels - 1);
  gl.texParameteri(gl.TEXTURE_2D_ARRAY, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR);
  gl.texParameteri(gl.TEXTURE_2D_ARRAY, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
  gl.texParameteri(gl.TEXTURE_2D_ARRAY, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
  gl.texParameteri(gl.TEXTURE_2D_ARRAY, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
  gl.texParameteri(gl.TEXTURE_2D_ARRAY, gl.TEXTURE_MAX_LEVEL, maxMip);
  const aniso = gl.getExtension('EXT_texture_filter_anisotropic');
  if (aniso) gl.texParameterf(gl.TEXTURE_2D_ARRAY, aniso.TEXTURE_MAX_ANISOTROPY_EXT, 4);
  gl.bindTexture(gl.TEXTURE_2D_ARRAY, null);

  const internal = new InternalTexture(scene.getEngine(), InternalTextureSource.Unknown);
  const hw = { underlyingResource: tex, setUsage() {}, set() {}, reset() {}, release() { gl.deleteTexture(tex); } };
  (internal as unknown as { _hardwareTexture: unknown })._hardwareTexture = hw;
  internal.is2DArray = true;
  internal.width = internal.baseWidth = width;
  internal.height = internal.baseHeight = height;
  internal.depth = internal.baseDepth = files.length;
  internal.generateMipMaps = levels > 1;
  internal.isReady = true;
  const texture = new BaseTexture(scene, internal);
  texture.name = name;
  return { texture, format: fmt.name, gpuBytes: bytes, maxMip, dispose() { texture.dispose(); internal.dispose(); } };
}

export async function loadCharacterArrays(
  scene: Scene,
  catalogue: AssetCatalogue,
  opts: { keys?: readonly string[]; onLayer?: (key: string, i: number, n: number) => void } = {},
): Promise<readonly CharacterArray[]> {
  const keys = opts.keys ?? [...catalogue.textureArrays.keys()];
  const out: CharacterArray[] = [];
  for (const key of keys) {
    const m = catalogue.textureArrays.get(key);
    if (!m) throw new Error(`loadCharacterArrays: no texture array '${key}' in catalogue ${catalogue.version}`);
    const a = await buildArray(scene, catalogue, m.layers, m.size, m.size, m.max_mip, `characters:${key}`,
      (i, n) => opts.onLayer?.(key, i, n));
    out.push({ key, size: m.size, layers: m.layers, ...a });
  }
  return out;
}

export interface ImpostorArray {
  /** The family's base id (the array's catalogue key). */
  readonly base: string;
  /** Albedo atlases as array layers (sRGB, full mips: the alpha-coverage mips are kept). */
  readonly albedo: BaseTexture;
  /** The shared normal atlas file (linear): load it with the standard KTX2 loader. */
  readonly normal: string;
  /** The array layer of a family member's id. */
  layerOf(id: string): number;
  readonly format: string;
  readonly gpuBytes: number;
  dispose(): void;
}

/**
 * One colour family's impostors as ONE albedo array (ASSET_FORMAT §4.2, revision 30): draw every variant's impostor as one
 * instanced quad with a per-instance layer (catalogue `impostor_layer`). Full mip chain (the impostor alpha mips preserve
 * coverage); the normal atlas is shared and stays a plain texture.
 */
export async function loadImpostorArray(scene: Scene, catalogue: AssetCatalogue, base: string): Promise<ImpostorArray> {
  const m = catalogue.impostorArrays.get(base);
  if (!m) throw new Error(`loadImpostorArray: no impostor array for '${base}' in catalogue ${catalogue.version}`);
  const a = await buildArray(scene, catalogue, m.albedo, m.width, m.height, undefined, `impostors:${base}`);
  return {
    base, albedo: a.texture, normal: m.normal, format: a.format, gpuBytes: a.gpuBytes, dispose: a.dispose,
    layerOf(id: string) {
      const e = catalogue.get(id);
      if (e.impostor_array !== base || e.impostor_layer === undefined) throw new Error(`${id} is not a layer of ${base}'s impostor array`);
      return e.impostor_layer;
    },
  };
}
