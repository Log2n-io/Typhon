// Roads as a terrain layer (item 6, D25: roads are terrain texturing, never extra geometry). One world-space field
// (ROAD_RES_M per texel, coarser on big worlds) built from the road and lane polylines: each texel holds the OFFSET from its
// centre to the nearest centreline point (RG, 1/8 m steps around 128) and that line's half width (B). The terrain material
// samples it bilinearly per fragment (TerraRoadPlugin) and takes |offset| − half: the offset to a straight segment is affine
// in position, so bilinear filtering rebuilds it exactly at any texel size. A scalar distance field (the first version) is
// V-shaped across the road and bilinear filtering cannot rebuild the tip: at 8 m texels (worlds > 32 km) a 5 m road broke into
// per-texel blobs (2026-11-07). Overlapping roads merge (the nearest edge wins), roads cost no draw, and the field stays empty
// under a bridge deck. Deviation from D25's wording (a per-cell layer in the patch tiles): one world texture, RGBA8 (A =
// building footprints), 64 MB at 16 km.

import { type Material, MaterialPluginBase, RawTexture, type Scene, type UniformBuffer, Constants } from '@babylonjs/core';
import type { WorldManifest } from '../bundle/manifest';

export const ROAD_RES_M = 4;
/** Metres per encoded step, and the encoding's range (±16 m around the edge). */
export const ROAD_STEP_M = 0.125;
const FAR = 255;

interface Line { points: number[]; half?: number }
interface Deck { x: number; z: number; dx: number; dz: number; half_length: number; half_width: number }

/** Bytes per texel of the road field: offset x, offset z, half width. */
export const ROAD_TEXEL = 3;

/**
 * Pure: the road field, `side` × `side` texels from (origin, origin), row = z, ROAD_TEXEL bytes each: the offset from the texel
 * centre to the nearest point of the line whose EDGE is nearest (byte = clamp(128 + o / ROAD_STEP_M) per axis) and that line's
 * half width (byte = half / ROAD_STEP_M). Texels with no road within reach, or under a bridge deck, hold FAR (offset (255, 255),
 * ~22 m, half 0). Unit-tested.
 */
export function buildRoadField(lines: readonly Line[], halfDefault: number, decks: readonly Deck[], origin: number, side: number,
  res = ROAD_RES_M): Uint8Array {
  const n = side * side;
  const f = new Uint8Array(n * ROAD_TEXEL);
  const best = new Float32Array(n).fill(Infinity); // edge distance of the stored line
  for (let o = 0; o < n; o++) {
    f[o * 3] = FAR;
    f[o * 3 + 1] = FAR;
  }
  // Reach: the texels around any road fragment lie within res·√2 of the centreline; 16 m covers it up to 8 m texels with margin.
  const reach = 127 * ROAD_STEP_M;
  for (const l of lines) {
    const half = l.half ?? halfDefault, p = l.points;
    const hb = Math.min(255, Math.round(half / ROAD_STEP_M));
    for (let k = 0; k + 3 < p.length; k += 2) {
      const ax = p[k]!, az = p[k + 1]!, bx = p[k + 2]!, bz = p[k + 3]!;
      const vx = bx - ax, vz = bz - az, l2 = vx * vx + vz * vz;
      const i0 = Math.max(0, Math.floor((Math.min(ax, bx) - reach - origin) / res));
      const i1 = Math.min(side - 1, Math.floor((Math.max(ax, bx) + reach - origin) / res));
      const j0 = Math.max(0, Math.floor((Math.min(az, bz) - reach - origin) / res));
      const j1 = Math.min(side - 1, Math.floor((Math.max(az, bz) + reach - origin) / res));
      for (let j = j0; j <= j1; j++) {
        const z = origin + (j + 0.5) * res;
        for (let i = i0; i <= i1; i++) {
          const x = origin + (i + 0.5) * res;
          const t = l2 > 0 ? Math.min(1, Math.max(0, ((x - ax) * vx + (z - az) * vz) / l2)) : 0;
          const dx = ax + vx * t - x, dz = az + vz * t - z;
          const d = Math.sqrt(dx * dx + dz * dz);
          const o = j * side + i;
          if (d > reach || d - half >= best[o]!) continue;
          best[o] = d - half;
          f[o * 3] = Math.max(0, Math.min(254, Math.round(128 + dx / ROAD_STEP_M)));
          f[o * 3 + 1] = Math.max(0, Math.min(254, Math.round(128 + dz / ROAD_STEP_M)));
          f[o * 3 + 2] = hb;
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
        if (Math.abs(ex * d.dx + ez * d.dz) <= d.half_length && Math.abs(ex * d.dz - ez * d.dx) <= d.half_width) {
          const o = (j * side + i) * 3;
          f[o] = FAR;
          f[o + 1] = FAR;
          f[o + 2] = 0;
        }
      }
    }
  }
  return f;
}

/**
 * Pure: the shader's road read on the CPU — bilinear sample of the field at world (x, z) (texel centres at origin + (i + 0.5)·res,
 * clamped at the border), then |offset| − half: metres from the road edge, negative on the road. Unit-tested.
 */
export function sampleRoadEdge(f: Uint8Array, origin: number, side: number, res: number, x: number, z: number): number {
  const u = (x - origin) / res - 0.5, v = (z - origin) / res - 0.5;
  const i0 = Math.floor(u), j0 = Math.floor(v), tu = u - i0, tv = v - j0;
  const acc = [0, 0, 0];
  for (let q = 0; q < 4; q++) {
    const i = Math.max(0, Math.min(side - 1, i0 + (q & 1))), j = Math.max(0, Math.min(side - 1, j0 + (q >> 1)));
    const w = ((q & 1) ? tu : 1 - tu) * ((q >> 1) ? tv : 1 - tv);
    for (let c = 0; c < 3; c++) acc[c]! += w * f[(j * side + i) * 3 + c]!;
  }
  return Math.hypot((acc[0]! - 128) * ROAD_STEP_M, (acc[1]! - 128) * ROAD_STEP_M) - acc[2]! * ROAD_STEP_M;
}

/** A building footprint (world.json `footprints`): centre, yaw (sin, cos), rectangle in the building's frame. */
export interface Footprint { x: number; z: number; sin: number; cos: number; min_x: number; min_z: number; max_x: number; max_z: number }

/** How far from a wall the footprint field is written, metres (the rim is ~1 m; beyond, the byte stays FAR). */
const FOOTPRINT_REACH_M = 6;

/**
 * Pure: the footprint channel (item 7, wall-base line), same grid and encoding as the road field: signed distance from each
 * texel centre to the nearest footprint rectangle (negative inside), byte = clamp(128 + d / ROAD_STEP_M). Unit-tested.
 */
export function buildFootprintField(fps: readonly Footprint[], origin: number, side: number, res = ROAD_RES_M): Uint8Array {
  const f = new Uint8Array(side * side).fill(FAR);
  for (const p of fps) {
    const hx = Math.max(Math.abs(p.min_x), Math.abs(p.max_x)), hz = Math.max(Math.abs(p.min_z), Math.abs(p.max_z));
    const r = Math.hypot(hx, hz) + FOOTPRINT_REACH_M;
    const i0 = Math.max(0, Math.floor((p.x - r - origin) / res)), i1 = Math.min(side - 1, Math.floor((p.x + r - origin) / res));
    const j0 = Math.max(0, Math.floor((p.z - r - origin) / res)), j1 = Math.min(side - 1, Math.floor((p.z + r - origin) / res));
    for (let j = j0; j <= j1; j++) {
      const dz = origin + (j + 0.5) * res - p.z;
      for (let i = i0; i <= i1; i++) {
        const dx = origin + (i + 0.5) * res - p.x;
        // World → building frame (as the C# contact AO): x' = x cos − z sin, z' = x sin + z cos.
        const lx = dx * p.cos - dz * p.sin, lz = dx * p.sin + dz * p.cos;
        const ox = Math.max(p.min_x - lx, lx - p.max_x), oz = Math.max(p.min_z - lz, lz - p.max_z);
        const d = ox > 0 || oz > 0 ? Math.hypot(Math.max(ox, 0), Math.max(oz, 0)) : Math.max(ox, oz);
        const q = Math.round(128 + d / ROAD_STEP_M);
        const v = q < 0 ? 0 : q > 254 ? 254 : q;
        const o = j * side + i;
        if (v < f[o]!) f[o] = v;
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
float terraRoadHash(vec2 p) { p = mod(p, 1024.0); return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }
float terraRoadNoise(vec2 p) {
  vec2 i = floor(p), f = fract(p);
  f = f * f * (3.0 - 2.0 * f);
  float a = mix(terraRoadHash(i), terraRoadHash(i + vec2(1.0, 0.0)), f.x);
  float b = mix(terraRoadHash(i + vec2(0.0, 1.0)), terraRoadHash(i + vec2(1.0, 1.0)), f.x);
  return mix(a, b, f.y);
}
#endif
`,
      CUSTOM_FRAGMENT_UPDATE_DIFFUSE: `#ifdef TERRA_ROAD
{
  vec2 ruv = (vTerraXZ - vec2(terraRoadMap.x)) / terraRoadMap.y;
  vec4 rTex = texture(terraRoad, ruv) * 255.0;
  float rd = length(rTex.rg - 128.0) * ${ROAD_STEP_M.toFixed(3)} - rTex.b * ${ROAD_STEP_M.toFixed(3)};
  vec2 rField = vec2(rd, (rTex.a - 128.0) * ${ROAD_STEP_M.toFixed(3)});
  float rn = terraRoadNoise(vTerraXZ * 0.7) + 0.5 * terraRoadNoise(vTerraXZ * 2.3);
  float rEdge = rd + (rn - 0.75) * 0.5;
  float rMask = 1.0 - smoothstep(-0.12, 0.12, rEdge);
  float rWear = 0.96 + 0.08 * terraRoadNoise(vTerraXZ * 0.5);
  vec3 rCol = vec3(0.74, 0.63, 0.47) * rWear;
  rCol = mix(rCol * 0.9, rCol, smoothstep(-1.2, -0.1, rEdge));
  baseColor.rgb = mix(baseColor.rgb, rCol, rMask);
  float fd = rField.y + 0.7;
  float rim = (1.0 - smoothstep(0.0, 0.9, fd)) * smoothstep(-0.6, 0.0, fd);
  rim += 0.35 * (1.0 - smoothstep(0.9, 1.4, fd)) * step(0.0, fd);
  rim *= 1.0 - 0.5 * rMask;
  baseColor.rgb *= 1.0 - 0.5 * clamp(rim, 0.0, 1.0);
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

  /** Releases the field texture (the plugin goes with the terrain material). */
  dispose(): void {
    this.tex?.dispose();
    this.tex = null;
    this.plugin.tex = null;
  }

  setWorld(world: WorldManifest, widthM: number): void {
    this.tex?.dispose();
    let res = ROAD_RES_M;
    while (world.size_m / res > 8192) res *= 2; // texture side cap (desktop-safe)
    const side = Math.ceil(world.size_m / res);
    const lines = [...world.roads, ...(world.lanes ?? [])] as Line[];
    const roads = buildRoadField(lines, widthM / 2, (world.bridges ?? []) as Deck[], world.origin_m, side, res);
    // A: building footprints (item 7): a dark rim at the wall base, ~0.9 m, plus a faint falloff to 1.4 m; halved on roads. The
    // footprint is the model's full XZ bounds (eaves, porches): the rim is centred 0.7 m inside it, on the wall line.
    const fps = buildFootprintField(world.footprints ?? [], world.origin_m, side, res);
    const field = new Uint8Array(side * side * 4);
    for (let k = 0; k < side * side; k++) {
      field[k * 4] = roads[k * 3]!;
      field[k * 4 + 1] = roads[k * 3 + 1]!;
      field[k * 4 + 2] = roads[k * 3 + 2]!;
      field[k * 4 + 3] = fps[k]!;
    }
    const tex = new RawTexture(field, side, side, Constants.TEXTUREFORMAT_RGBA, this.scene, false, false, Constants.TEXTURE_BILINEAR_SAMPLINGMODE,
      Constants.TEXTURETYPE_UNSIGNED_BYTE);
    tex.wrapU = tex.wrapV = Constants.TEXTURE_CLAMP_ADDRESSMODE;
    this.tex = tex;
    this.plugin.tex = tex;
    this.plugin.origin = world.origin_m;
    this.plugin.size = side * res;
    this.plugin.markAllDefinesAsDirty();
  }
}
