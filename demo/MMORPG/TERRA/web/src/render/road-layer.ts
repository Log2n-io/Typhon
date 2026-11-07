// Roads as a terrain layer (item 6, D25: roads are terrain texturing, never extra geometry). One world-space distance field
// (R8, ROAD_RES_M per texel) built from the road and lane polylines: each texel holds the distance from its centre to the
// nearest road EDGE (centreline distance − the line's half width), encoded in 1/8 m steps around 128. The terrain material
// samples it bilinearly per fragment (TerraRoadPlugin): edges resolve far finer than the 4 m facets, overlapping roads
// merge (min), and roads cost no draw. Bridge decks keep their props: the field stays empty under a deck.
// Deviation from D25's wording (a per-cell layer in the patch tiles): one world texture, 16 MB at 16 km; DYNTR's wear
// (ask C) can join it as a second channel.

import { type Material, MaterialPluginBase, RawTexture, type Scene, type UniformBuffer, Constants } from '@babylonjs/core';
import type { WorldManifest } from '../api';

export const ROAD_RES_M = 4;
/** Metres per encoded step, and the encoding's range (±16 m around the edge). */
export const ROAD_STEP_M = 0.125;
const FAR = 255;

interface Line { points: number[]; half?: number }
interface Deck { x: number; z: number; dx: number; dz: number; half_length: number; half_width: number }

/**
 * Pure: the field, `side` × `side` texels from (origin, origin), row = z. Distance to the nearest road edge per texel centre,
 * byte = clamp(128 + d / ROAD_STEP_M); texels under a bridge deck stay FAR. Unit-tested.
 */
export function buildRoadField(lines: readonly Line[], halfDefault: number, decks: readonly Deck[], origin: number, side: number,
  res = ROAD_RES_M): Uint8Array {
  const f = new Uint8Array(side * side).fill(FAR);
  const reach = 128 * ROAD_STEP_M; // beyond this the byte saturates
  for (const l of lines) {
    const half = l.half ?? halfDefault, p = l.points;
    for (let k = 0; k + 3 < p.length; k += 2) {
      const ax = p[k]!, az = p[k + 1]!, bx = p[k + 2]!, bz = p[k + 3]!;
      const vx = bx - ax, vz = bz - az, l2 = vx * vx + vz * vz;
      const m = half + reach;
      const i0 = Math.max(0, Math.floor((Math.min(ax, bx) - m - origin) / res)), i1 = Math.min(side - 1, Math.floor((Math.max(ax, bx) + m - origin) / res));
      const j0 = Math.max(0, Math.floor((Math.min(az, bz) - m - origin) / res)), j1 = Math.min(side - 1, Math.floor((Math.max(az, bz) + m - origin) / res));
      for (let j = j0; j <= j1; j++) {
        const z = origin + (j + 0.5) * res;
        for (let i = i0; i <= i1; i++) {
          const x = origin + (i + 0.5) * res;
          const t = l2 > 0 ? Math.min(1, Math.max(0, ((x - ax) * vx + (z - az) * vz) / l2)) : 0;
          const dx = ax + vx * t - x, dz = az + vz * t - z;
          const q = Math.round(128 + (Math.sqrt(dx * dx + dz * dz) - half) / ROAD_STEP_M);
          const v = q < 0 ? 0 : q > 254 ? 254 : q;
          const o = j * side + i;
          if (v < f[o]!) f[o] = v;
        }
      }
    }
  }
  for (const d of decks) {
    const r = Math.hypot(d.half_length, d.half_width) + res;
    const i0 = Math.max(0, Math.floor((d.x - r - origin) / res)), i1 = Math.min(side - 1, Math.floor((d.x + r - origin) / res));
    const j0 = Math.max(0, Math.floor((d.z - r - origin) / res)), j1 = Math.min(side - 1, Math.floor((d.z + r - origin) / res));
    for (let j = j0; j <= j1; j++) {
      for (let i = i0; i <= i1; i++) {
        const ex = origin + (i + 0.5) * res - d.x, ez = origin + (j + 0.5) * res - d.z;
        if (Math.abs(ex * d.dx + ez * d.dz) <= d.half_length && Math.abs(ex * d.dz - ez * d.dx) <= d.half_width) f[j * side + i] = FAR;
      }
    }
  }
  return f;
}

/** Decodes a field byte to metres from the road edge (negative = on the road). Pure. */
export function roadEdgeDistance(b: number): number {
  return (b - 128) * ROAD_STEP_M;
}

/** The terrain material's road pass: replaces the facet colour with packed earth inside the road, noise-broken edge. */
class TerraRoadPlugin extends MaterialPluginBase {
  tex: RawTexture | null = null;
  origin = 0;
  size = 1;

  constructor(material: Material) {
    super(material, 'TerraRoad', 250, { TERRA_ROAD: false });
    this._enable(true);
  }

  override getClassName(): string {
    return 'TerraRoadPlugin';
  }

  override prepareDefines(defines: { [k: string]: unknown }): void {
    defines['TERRA_ROAD'] = this.tex !== null;
  }

  override isReadyForSubMesh(): boolean {
    return !this.tex || this.tex.isReady();
  }

  override getSamplers(samplers: string[]): void {
    samplers.push('terraRoad');
  }

  override getUniforms() {
    return {
      ubo: [{ name: 'terraRoadMap', size: 2, type: 'vec2' }],
      fragment: 'uniform vec2 terraRoadMap;\n',
    };
  }

  override bindForSubMesh(ubo: UniformBuffer): void {
    ubo.updateFloat2('terraRoadMap', this.origin, this.size);
    if (this.tex) ubo.setTexture('terraRoad', this.tex);
  }

  override getCustomCode(shaderType: string): { [point: string]: string } | null {
    // No // comments inside the GLSL (Babylon splits lines on ';').
    if (shaderType === 'vertex') {
      return {
        CUSTOM_VERTEX_DEFINITIONS: '#ifdef TERRA_ROAD\nvarying vec2 vTerraXZ;\n#endif\n',
        CUSTOM_VERTEX_MAIN_END: '#ifdef TERRA_ROAD\nvTerraXZ = positionUpdated.xz;\n#endif\n',
      };
    }
    if (shaderType !== 'fragment') return null;
    return {
      CUSTOM_FRAGMENT_DEFINITIONS: `#ifdef TERRA_ROAD
varying vec2 vTerraXZ;
uniform highp sampler2D terraRoad;
float terraRoadHash(vec2 p) { return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }
float terraRoadNoise(vec2 p) {
  vec2 i = floor(p), f = fract(p);
  f = f * f * (3.0 - 2.0 * f);
  return mix(mix(terraRoadHash(i), terraRoadHash(i + vec2(1.0, 0.0)), f.x), mix(terraRoadHash(i + vec2(0.0, 1.0)), terraRoadHash(i + vec2(1.0, 1.0)), f.x), f.y);
}
#endif
`,
      CUSTOM_FRAGMENT_UPDATE_DIFFUSE: `#ifdef TERRA_ROAD
{
  vec2 ruv = (vTerraXZ - vec2(terraRoadMap.x)) / terraRoadMap.y;
  float rd = (texture(terraRoad, ruv).r * 255.0 - 128.0) * ${ROAD_STEP_M.toFixed(3)};
  float rn = terraRoadNoise(vTerraXZ * 0.7) + 0.5 * terraRoadNoise(vTerraXZ * 2.3);
  float rEdge = rd + (rn - 0.75) * 0.5;
  float rMask = 1.0 - smoothstep(-0.12, 0.12, rEdge);
  float rWear = 0.96 + 0.08 * terraRoadNoise(vTerraXZ * 0.5);
  vec3 rCol = vec3(0.74, 0.63, 0.47) * rWear;
  rCol = mix(rCol * 0.9, rCol, smoothstep(-1.2, -0.1, rEdge));
  baseColor.rgb = mix(baseColor.rgb, rCol, rMask);
}
#endif
`,
    };
  }
}

/** The road layer: builds the field per world and feeds it to the terrain material. */
export class RoadLayer {
  private readonly plugin: TerraRoadPlugin;
  private readonly scene: Scene;
  private tex: RawTexture | null = null;

  constructor(scene: Scene, terrainMat: Material) {
    this.scene = scene;
    this.plugin = new TerraRoadPlugin(terrainMat);
  }

  setWorld(world: WorldManifest, widthM: number): void {
    this.tex?.dispose();
    let res = ROAD_RES_M;
    while (world.size_m / res > 8192) res *= 2; // texture side cap (desktop-safe)
    const side = Math.ceil(world.size_m / res);
    const lines = [...world.roads, ...(world.lanes ?? [])] as Line[];
    const field = buildRoadField(lines, widthM / 2, (world.bridges ?? []) as Deck[], world.origin_m, side, res);
    const tex = new RawTexture(field, side, side, Constants.TEXTUREFORMAT_RED, this.scene, false, false, Constants.TEXTURE_BILINEAR_SAMPLINGMODE,
      Constants.TEXTURETYPE_UNSIGNED_BYTE);
    tex.wrapU = tex.wrapV = Constants.TEXTURE_CLAMP_ADDRESSMODE;
    this.tex = tex;
    this.plugin.tex = tex;
    this.plugin.origin = world.origin_m;
    this.plugin.size = side * res;
    this.plugin.markAllDefinesAsDirty();
  }
}
