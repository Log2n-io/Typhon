/**
 * Static instances on the multi-draw core (TERRA's kit meshes, props): placement (texels 0-3) and texel 4 =
 * (uOffset, vOffset, packed RGB tint, flags). The UV offset is added AFTER the material's texture transform, to the albedo
 * UV only (ASSET colour variants: base atlas + `variant_uv_offset`); the tint multiplies the albedo (white = unchanged).
 */
import { MaterialPluginBase, type AbstractEngine, type AbstractMesh, type Material, type Scene, type SubMesh, type UniformBuffer } from '@babylonjs/core';
import { MD_SAMPLERS, MD_VERTEX_DEFINITIONS, MD_VERTEX_MAIN_BEGIN, bindMultiDraw, isMultiDrawMesh, multiDrawDefines, type InstanceLayout } from './shader';

export const STATIC_LAYOUT: InstanceLayout = { texelsPerSlot: 5 };

/**
 * RGB tint (0…tintMax each) packed 8:8:8 into one float: r × 65536 + g × 256 + b, 24 bits, exact in float32. Each channel is
 * q = round(x / tintMax × 255); the plugin built with the same `tintMax` decodes q × tintMax / 255 (default 1: tints ≤ 1,
 * today's encoding byte for byte; TERRA's brightness variation goes to 1.14, so it uses 2). The shader decodes with int(v),
 * never int(v + 0.5): above 2^23, v + 0.5 rounds to even and flips the low bit (TERRA's atlas finding).
 */
export function packTint(r = 1, g = 1, b = 1, tintMax = 1): number {
  const q = (x: number): number => Math.max(0, Math.min(255, Math.round((x / tintMax) * 255)));
  return q(r) * 65536 + q(g) * 256 + q(b);
}

/** White: the tint that leaves the albedo unchanged. */
export const TINT_WHITE = 16777215;

/**
 * Writes one static instance (STATIC_LAYOUT) at dst[o…]: `m` = the placement matrix, 16 floats in Babylon's row-major
 * layout (Matrix.asArray / m.copyToArray); texel 4 = (uOffset, vOffset, packed RGB tint, flags). The UV offset is in
 * post-transform UV space (as ASSET's `variant_uv_offset` and the material's KHR_texture_transform), albedo UV only.
 */
export function writeStatic(dst: Float32Array, o: number, m: ArrayLike<number>, uOffset = 0, vOffset = 0, r = 1, g = 1, b = 1, flags = 0, tintMax = 1): void {
  for (let i = 0; i < 16; i++) {
    dst[o + i] = m[i] ?? 0;
  }
  dst[o + 16] = uOffset;
  dst[o + 17] = vOffset;
  dst[o + 18] = packTint(r, g, b, tintMax);
  dst[o + 19] = flags;
}

/**
 * Writes a placement of uniform scale `s`, rotation `yaw` about +y and translation (x, y, z), then uv offset and a
 * packed tint (packTint; default white): the common case for scattered kit pieces, without building a Matrix.
 */
export function writeStaticYaw(dst: Float32Array, o: number, x: number, y: number, z: number, yaw: number, s: number, uOffset = 0, vOffset = 0, tint = TINT_WHITE, flags = 0): void {
  const c = Math.cos(yaw) * s;
  const n = Math.sin(yaw) * s;
  // Babylon RotationY (row vectors): row0 = (c, 0, −s), row2 = (s, 0, c)
  dst[o] = c; dst[o + 1] = 0; dst[o + 2] = -n; dst[o + 3] = 0;
  dst[o + 4] = 0; dst[o + 5] = s; dst[o + 6] = 0; dst[o + 7] = 0;
  dst[o + 8] = n; dst[o + 9] = 0; dst[o + 10] = c; dst[o + 11] = 0;
  dst[o + 12] = x; dst[o + 13] = y; dst[o + 14] = z; dst[o + 15] = 1;
  dst[o + 16] = uOffset;
  dst[o + 17] = vOffset;
  dst[o + 18] = tint;
  dst[o + 19] = flags;
}

export interface StaticPluginOptions {
  /** Largest tint the packed channels encode (packTint's `tintMax`, same value on both sides); default 1. */
  readonly tintMax?: number;
}

export class StaticInstancePlugin extends MaterialPluginBase {
  private readonly defs: { MDRAW_SPR: number; MDRAW_TPS: number };
  private readonly tintMax: number;

  constructor(material: Material, layout: InstanceLayout = STATIC_LAYOUT, options: StaticPluginOptions = {}) {
    const defs = multiDrawDefines(layout);
    const tintMax = options.tintMax ?? 1;
    if (!(tintMax > 0) || !Number.isFinite(tintMax)) {
      throw new Error(`StaticInstancePlugin: tintMax must be a positive number (got ${String(tintMax)})`);
    }
    // every define must be declared here, or toString() drops it
    super(material, 'RendrStatic', 200, { MDRAW: false, MDRAW_SPR: defs.MDRAW_SPR, MDRAW_TPS: defs.MDRAW_TPS, MDRAW_TINTX: false, MDRAW_TINTMAX: 1 });
    this.defs = defs;
    this.tintMax = tintMax;
    this._enable(true);
  }

  override getClassName(): string {
    return 'StaticInstancePlugin';
  }

  override prepareDefines(defines: Record<string, unknown>, _scene: Scene, mesh: AbstractMesh): void {
    defines['MDRAW'] = isMultiDrawMesh(mesh);
    defines['MDRAW_SPR'] = this.defs.MDRAW_SPR;
    defines['MDRAW_TPS'] = this.defs.MDRAW_TPS;
    // tintMax 1 keeps the exact `/ 255.0` decode (a GLSL #if cannot compare floats: a flag carries the choice)
    defines['MDRAW_TINTX'] = this.tintMax !== 1;
    defines['MDRAW_TINTMAX'] = this.tintMax;
  }

  override getSamplers(samplers: string[]): void {
    samplers.push(...MD_SAMPLERS);
  }

  override bindForSubMesh(_ubo: UniformBuffer, _scene: Scene, _engine: AbstractEngine, subMesh: SubMesh): void {
    bindMultiDraw(subMesh.effect, subMesh.getMesh());
  }

  override getCustomCode(shaderType: string): Record<string, string> | null {
    if (shaderType === 'fragment') {
      return {
        CUSTOM_FRAGMENT_DEFINITIONS: `
#ifdef MDRAW
varying vec3 vMdTint;
#endif
`,
        CUSTOM_FRAGMENT_UPDATE_ALBEDO: `
#ifdef MDRAW
surfaceAlbedo *= vMdTint;
#endif
`,
        // StandardMaterial path
        CUSTOM_FRAGMENT_UPDATE_DIFFUSE: `
#ifdef MDRAW
diffuseColor *= vMdTint;
#endif
`,
      };
    }
    if (shaderType !== 'vertex') {
      return null;
    }
    return {
      CUSTOM_VERTEX_DEFINITIONS: `${MD_VERTEX_DEFINITIONS}
#ifdef MDRAW
mat4 mdPlace;
vec4 mdStatic;
varying vec3 vMdTint;
#endif
`,
      CUSTOM_VERTEX_MAIN_BEGIN: `${MD_VERTEX_MAIN_BEGIN}
#ifdef MDRAW
mdPlace = mdPlacement();
mdStatic = mdTexel(4);
{
  int t = int(mdStatic.z); // int(v), never int(v + 0.5): above 2^23 the + 0.5 rounds to even
  vMdTint = vec3(float((t >> 16) & 255), float((t >> 8) & 255), float(t & 255)) / 255.0;
#ifdef MDRAW_TINTX
  vMdTint *= float(MDRAW_TINTMAX);
#endif
}
#endif
`,
      CUSTOM_VERTEX_UPDATE_POSITION: `
#ifdef MDRAW
positionUpdated = (mdPlace * vec4(positionUpdated, 1.0)).xyz;
#endif
`,
      // the uv offset after the material's texture transform, on the albedo / diffuse UV only
      CUSTOM_VERTEX_MAIN_END: `
#ifdef MDRAW
#if defined(ALBEDO) && ALBEDODIRECTUV == 0
vAlbedoUV += mdStatic.xy;
#elif defined(DIFFUSE) && DIFFUSEDIRECTUV == 0
vDiffuseUV += mdStatic.xy;
#elif defined(MAINUV1)
vMainUV1 += mdStatic.xy;
#endif
#endif
`,
      CUSTOM_VERTEX_UPDATE_NORMAL: `
#if defined(MDRAW) && defined(NORMAL)
normalUpdated = normalize(mat3(mdPlace) * normalUpdated);
#endif
`,
    };
  }
}
