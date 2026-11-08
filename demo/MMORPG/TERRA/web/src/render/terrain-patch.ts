// Terrain and water rendering (D24, chosen by M4 study 1 under D21): ONE shared patch mesh per LOD, thin-instanced over every
// loaded chunk, with each chunk's data read from per-LOD texture atlases in the vertex shader. Draws = one per LOD in use for
// terrain (≤ 5) and for water (≤ 4), whatever the view distance.
//
// Per-LOD atlases (render/patch-tile.ts): a LOD-k tile holds only the posts and cells that LOD draws, so a far chunk costs
// ~2 KB instead of a full-resolution layer. The atlases are allocated up front: ~13 MiB at 64 cells per chunk (since the
// ground colour rows of chunk schema 2), growing with cells² (~170 MB at 256; sizing them by a byte budget is open). A chunk changing LOD gets a tile in the other
// atlas, built on the CPU from the tile it keeps (coarser: always; finer than what it kept: refetch). If an atlas is full the
// chunk is drawn at the next coarser LOD rather than not at all.
//
// The shaders reproduce the M0–M3 per-chunk meshes (dev/reference-mesh.ts) exactly: same diagonal rule (stored bit at LOD 0
// — rendered = collision, D7 — chooseFlip beyond), per-triangle shade, rock tint, per-post ground colour (facet = mean of
// its three posts, schema 2), skirts, and the water block rule. Proven by transform feedback (dev/patch-parity.ts, report.md "M4 study 1").
//
// Terrain patch vertex encoding (position attribute, no geometry in it):
//  - interior: (I, J, code) with code = t·3 + k, t = triangle 0|1 of coarse cell (I, J), k = emitted vertex 0..2;
//  - skirt (every LOD, LOD 0 included since the LOD-border crack fix): (segment, edge 0..3 = N S W E, 6 + t·3 + k).
// Water patch: (I, J, k), k = 0..5 over the block's two triangles; a dry block collapses to a point (no pixels).
// Instance attribute terraChunk = (originX, originZ, tile·8 + lod, cx·1024 + cz), exact in float32. World position = origin
// + local, both multiples of the spacing → exact; meshes sit at the origin with identity instance matrices, so the
// floating-origin offset (D6, applied to the `world` uniform) is the same for every chunk and shared edge posts land on
// bit-identical positions.

import {
  Constants, type AbstractEngine, DirectionalLight, MaterialPluginBase, Mesh, RawTexture, type Scene, type StandardMaterial, type SubMesh, type UniformBuffer,
  Vector3, VertexData,
} from '@babylonjs/core';
import { buildPatchPositions, buildWaterPatchPositions, WATER_MAX_LOD } from './patch-layout';
import { type ChunkTile, downsample, packTile, tileDims } from './patch-tile';
import { terraFlags } from './flags';

/**
 * Tiles per LOD atlas. Sized for the 8 km maximum view with the default rings (LOD k out to 384 m · 2^k, 3D distance):
 * ~15 / 45 / 160 / 600 / 3300 chunks, with room for hysteresis and high cameras.
 */
export const TILE_CAPACITY = [64, 192, 512, 1024, 4096];

interface LodAtlas {
  lod: number;
  capacity: number;
  grid: number; // tiles per atlas row
  heights: RawTexture;
  flags: RawTexture;
  light: RawTexture; // RGBA8 horizons, 2 texels per post (schema 3)
  water: RawTexture | null;
  free: number[];
  mesh: Mesh;
  waterMesh: Mesh | null;
  inst: Float32Array;
  waterInst: Float32Array;
  count: number;
  waterCount: number;
  scratch: { h: Float32Array; w: Float32Array }; // packTile output, reused by every place() at this LOD (uploads copy it)
}

/** Largest atlas texture side accepted (WebGL2 guarantees 2048; desktop GPUs 16384: 8192 keeps a safety margin). */
const MAX_ATLAS_SIDE = 8192;

/**
 * Share of the terrain's light that comes from the sun (the rest is sky/ambient): a facet in the horizon shadow keeps
 * 1 − SUN_SHARE of its light. Tuned on screen against the hemisphere + sun setup of main.ts.
 */
const SUN_SHARE = 0.6;


/**
 * Colour the terrain's light tends to as it darkens (AO, contact and horizon shade): a cool sky ambient, so shade reads as
 * shade, not soot. Driven by the day ramp (render/sky.ts) at every time of day.
 */
const DOWN = new Vector3(0, -1, 0);

export const SHADE_COLOR: [number, number, number] = [0.3, 0.37, 0.5];

class PatchPlugin extends MaterialPluginBase {
  private readonly atlases: LodAtlas[];
  private readonly water: boolean;
  spacing = 4;
  cells = 64;
  seaLevel = 0;
  /** Water shading detail 1–4 (ripple octaves in the normal, finer foam): the editor's Water detail slider. */
  waterDetail = 2;
  private sun: DirectionalLight | undefined;

  constructor(material: StandardMaterial, atlases: LodAtlas[], water: boolean) {
    super(material, water ? 'TerraWaterPatch' : 'TerraPatch', 200, { TERRA_PATCH: false, TERRA_LIGHT: false });
    this.atlases = atlases;
    this.water = water;
    this.registerForExtraEvents = true; // hardBindForSubMesh (per-draw atlas binding) only runs for plugins that ask for it
    this._enable(true);
  }

  override getClassName(): string {
    return 'TerraPatchPlugin';
  }

  override prepareDefines(defines: { [k: string]: unknown }): void {
    defines['TERRA_PATCH'] = true;
    defines['TERRA_LIGHT'] = terraFlags.terrainLight;
  }

  override getSamplers(samplers: string[]): void {
    samplers.push('terraHeights', 'terraSurf', 'terraLight');
    if (this.water) samplers.push('terraWater');
  }

  override getAttributes(attributes: string[]): void {
    attributes.push('terraChunk');
  }

  override getUniforms() {
    return {
      ubo: [{ name: 'terraSpacing', size: 1, type: 'float' }, { name: 'terraCells', size: 1, type: 'float' }, { name: 'terraSeaLevel', size: 1, type: 'float' },
        { name: 'terraSun', size: 3, type: 'vec3' }, { name: 'terraSunShare', size: 1, type: 'float' }, { name: 'terraShade', size: 3, type: 'vec3' },
        { name: 'terraTime', size: 1, type: 'float' }, { name: 'terraWaterDetail', size: 1, type: 'float' }],
      fragment: 'uniform vec3 terraShade;\n',
      vertex: 'uniform float terraSpacing;\nuniform float terraCells;\nuniform float terraSeaLevel;\nuniform vec3 terraSun;\nuniform float terraSunShare;\n',
    };
  }

  override bindForSubMesh(ubo: UniformBuffer, scene: Scene): void {
    ubo.updateFloat('terraSpacing', this.spacing);
    ubo.updateFloat('terraCells', this.cells);
    ubo.updateFloat('terraSeaLevel', this.seaLevel);
    // Towards the sun (the light's direction points away from it); the horizon test in the shader compares against it.
    this.sun ??= scene.lights.find((l) => l instanceof DirectionalLight) as DirectionalLight | undefined; // once (review 2026-11-07)
    const sun = this.sun?.isEnabled() ? this.sun : undefined;
    const d = sun ? sun.direction : DOWN, len = Math.hypot(d.x, d.y, d.z) || 1;
    ubo.updateFloat3('terraSun', -d.x / len, -d.y / len, -d.z / len);
    // The horizon shadow takes at most the sun's share of the light: none of it once the sun has faded (dusk, night).
    ubo.updateFloat('terraSunShare', SUN_SHARE * Math.min(1, (sun?.intensity ?? 0) / 0.95));
    ubo.updateFloat3('terraShade', SHADE_COLOR[0], SHADE_COLOR[1], SHADE_COLOR[2]);
    ubo.updateFloat('terraTime', (performance.now() / 1000) % 3600); // float precision; the water pattern jumps once an hour
    ubo.updateFloat('terraWaterDetail', this.waterDetail);
  }

  // Textures depend on the mesh (each patch mesh is one LOD and reads that LOD's atlas), and consecutive draws share the
  // material, so they are bound here: hardBind runs for every draw, bindForSubMesh only when the material changes.
  override hardBindForSubMesh(ubo: UniformBuffer, _scene: Scene, _engine: AbstractEngine, subMesh: SubMesh): void {
    const lod = (subMesh.getMesh().metadata as { terraLod?: number } | null)?.terraLod ?? 0;
    const a = this.atlases[lod];
    if (!a) return;
    ubo.setTexture('terraHeights', a.heights);
    ubo.setTexture('terraSurf', a.flags);
    ubo.setTexture('terraLight', a.light);
    if (this.water) ubo.setTexture('terraWater', a.water);
  }

  override getCustomCode(shaderType: string): { [point: string]: string } | null {
    if (shaderType === 'fragment') {
      // Terrain only: the baked AO (interpolated between posts, so contact shadows stay round) times the horizon shadow
      // (constant per facet, keeping the faceted look) scales the lit colour, tending to the sky's shade colour, not black.
      return this.water
        ? { CUSTOM_FRAGMENT_DEFINITIONS: WATER_FRAGMENT_DEFINITIONS, CUSTOM_FRAGMENT_BEFORE_FOG: WATER_FRAGMENT_MAIN }
        : {
          CUSTOM_FRAGMENT_DEFINITIONS: 'varying float vTerraLight;\n',
          CUSTOM_FRAGMENT_BEFORE_FOG: 'color.rgb *= mix(terraShade, vec3(1.0), vTerraLight);\n',
        };
    }
    if (shaderType !== 'vertex') return null;
    return this.water
      ? { CUSTOM_VERTEX_DEFINITIONS: DEFINITIONS + WATER_DEFINITIONS, CUSTOM_VERTEX_UPDATE_POSITION: WATER_MAIN }
      : { CUSTOM_VERTEX_DEFINITIONS: DEFINITIONS, CUSTOM_VERTEX_UPDATE_POSITION: MAIN };
  }
}

// No // comments inside the GLSL below: Babylon's shader processor splits lines on ';' and a comment's tail becomes code.
// Coordinates inside a tile are COARSE (post / cell units of the tile's LOD); fine indices are only used for the hashes.
export const DEFINITIONS = /* glsl */ `
attribute vec4 terraChunk;
uniform highp sampler2D terraHeights;
uniform highp sampler2D terraSurf;
uniform highp sampler2D terraLight;
varying float vTerraLight;
ivec2 terraOrgH;
ivec2 terraOrgF;
ivec2 terraOrgW;
ivec2 terraOrgL;
int terraR;
void terraTile(int tile, int r) {
  int g = textureSize(terraHeights, 0).x / (r + 1);
  terraR = r;
  terraOrgH = ivec2((tile % g) * (r + 1), (tile / g) * (2 * r + 6));
  terraOrgF = ivec2((tile % g) * r, (tile / g) * r);
  terraOrgW = ivec2((tile % g) * (r + 1), (tile / g) * (2 * r + 1));
  terraOrgL = ivec2((tile % g) * 2 * (r + 1), (tile / g) * (r + 1));
}
float terraH(int i, int j) { return texelFetch(terraHeights, terraOrgH + ivec2(i, j), 0).r; }
float terraE(int edge, int seg) { return texelFetch(terraHeights, terraOrgH + ivec2(seg, terraR + 1 + edge), 0).r; }
vec3 terraG(int i, int j) {
  int v = int(texelFetch(terraHeights, terraOrgH + ivec2(i, terraR + 5 + j), 0).r) & 65535;
  return vec3(float(v >> 11) / 31.0, float((v >> 5) & 63) / 63.0, float(v & 31) / 31.0);
}
float terraAo(int i, int j) {
  int v = int(texelFetch(terraHeights, terraOrgH + ivec2(i, terraR + 5 + j), 0).r);
  return float((v >> 16) & 255) / 255.0;
}
float terraHz(int i, int j, int d) {
  vec4 t = texelFetch(terraLight, terraOrgL + ivec2(2 * i + d / 4, j), 0);
  int c = d - (d / 4) * 4;
  return c == 0 ? t.r : (c == 1 ? t.g : (c == 2 ? t.b : t.a));
}
float terraFacetSun(ivec2 a, ivec2 b, ivec2 c) {
  vec3 sd = normalize(terraSun);
  float az = atan(sd.x, sd.z);
  if (az < 0.0) az += 6.28318530718;
  float o = az / 0.785398163397;
  int d0 = int(floor(o));
  float f = o - float(d0);
  d0 = d0 - (d0 / 8) * 8;
  int d1 = d0 + 1 - ((d0 + 1) / 8) * 8;
  float h0 = (terraHz(a.x, a.y, d0) + terraHz(b.x, b.y, d0) + terraHz(c.x, c.y, d0)) / 3.0;
  float h1 = (terraHz(a.x, a.y, d1) + terraHz(b.x, b.y, d1) + terraHz(c.x, c.y, d1)) / 3.0;
  float h = mix(h0, h1, f);
  float vis = smoothstep(h - 0.04, h + 0.04, sd.y) * step(0.0, sd.y);
  return 1.0 - terraSunShare * (1.0 - vis);
}
int terraS(int i, int j) { return int(texelFetch(terraSurf, terraOrgF + ivec2(i, j), 0).r * 255.0 + 0.5); }
float terraHash(int a, int b, int c) {
  uint x = (uint(a) * 73856093u) ^ (uint(b) * 19349663u) ^ (uint(c) * 83492791u);
  x = (x ^ (x >> 16u)) * 0x45d9f3bu;
  x = (x ^ (x >> 16u)) * 0x45d9f3bu;
  return float(x ^ (x >> 16u)) / 4294967296.0;
}
`;

// Skirts are shaded like the cell they hang from (normal, rock tint, edge-post AO; crack fix, Loïc 2026-11-07): where the
// neighbour dips below the edge a sliver of skirt shows, and an up-facing, unshaded, untinted skirt read as a bright dash.
export const MAIN = /* glsl */ `
{
  int tA = int(position.x + 0.5), tB = int(position.y + 0.5), tCode = int(position.z + 0.5);
  int tPack = int(terraChunk.z + 0.5), tLod = tPack & 7, tTile = tPack >> 3;
  int tCC = int(terraChunk.w + 0.5), tCx = tCC >> 10, tCz = tCC & 1023;
  int n = int(terraCells + 0.5), st = 1 << tLod, r = n >> tLod;
  float sp = terraSpacing, cs = float(st) * sp;
  terraTile(tTile, r);
  vec3 tP; vec3 tN; vec3 tRgb; float tShade = 1.0; float tRock = 0.0;
  if (tCode < 6) {
    int I = tA, J = tB;
    float h00 = terraH(I, J), h10 = terraH(I + 1, J), h01 = terraH(I, J + 1), h11 = terraH(I + 1, J + 1);
    int sv = terraS(I, J), cell = J * st * n + I * st;
    bool flip = tLod == 0 ? (sv & 128) != 0 : abs(h10 - h01) < abs(h00 - h11);
    int t = tCode / 3, k = tCode - 3 * t;
    float x0 = float(I) * cs, x1 = float(I + 1) * cs, z0 = float(J) * cs, z1 = float(J + 1) * cs;
    vec3 p00 = vec3(x0, h00, z0), p10 = vec3(x1, h10, z0), p01 = vec3(x0, h01, z1), p11 = vec3(x1, h11, z1);
    vec3 g00 = terraG(I, J), g10 = terraG(I + 1, J), g01 = terraG(I, J + 1), g11 = terraG(I + 1, J + 1);
    vec3 a, b, c;
    ivec2 q00 = ivec2(I, J), q10 = ivec2(I + 1, J), q01 = ivec2(I, J + 1), q11 = ivec2(I + 1, J + 1);
    ivec2 qa, qb, qc;
    if (!flip) { if (t == 0) { a = p00; b = p01; c = p11; tRgb = g00 + g01 + g11; qa = q00; qb = q01; qc = q11; }
      else { a = p00; b = p11; c = p10; tRgb = g00 + g11 + g10; qa = q00; qb = q11; qc = q10; } }
    else { if (t == 0) { a = p00; b = p01; c = p10; tRgb = g00 + g01 + g10; qa = q00; qb = q01; qc = q10; }
      else { a = p10; b = p01; c = p11; tRgb = g10 + g01 + g11; qa = q10; qb = q01; qc = q11; } }
    ivec2 qk = k == 0 ? qa : (k == 1 ? qc : qb);
#ifdef TERRA_LIGHT
    vTerraLight = terraAo(qk.x, qk.y) * terraFacetSun(qa, qb, qc);
#else
    vTerraLight = 1.0;
#endif
    tRgb *= 1.0 / 3.0;
    float hs = terraHash(tCx, tCz, cell * 2 + t);
    tShade = 0.94 + 0.06 * hs;
    float dither = (terraHash(tCz, tCx, cell * 2 + 7 + t) - 0.5) * 0.12;
    tN = normalize(cross(b - a, c - a));
    tRock = smoothstep(0.2, 0.32, 1.0 - tN.y + dither);
    tP = k == 0 ? a : (k == 1 ? c : b);
  } else {
    int seg = tA, edge = tB, tk = tCode - 6, t = tk / 3, k = tk - 3 * t;
    int a = seg, b = seg + 1;
    float side = float(n) * sp;
    vec3 P0, P1;
    if (edge == 0) {
      P0 = vec3(float(b) * cs, terraH(b, 0), 0.0); P1 = vec3(float(a) * cs, terraH(a, 0), 0.0);
      tRgb = terraG(a, 0) + terraG(b, 0);
    } else if (edge == 1) {
      P0 = vec3(float(a) * cs, terraH(a, r), side); P1 = vec3(float(b) * cs, terraH(b, r), side);
      tRgb = terraG(a, r) + terraG(b, r);
    } else if (edge == 2) {
      P0 = vec3(0.0, terraH(0, a), float(a) * cs); P1 = vec3(0.0, terraH(0, b), float(b) * cs);
      tRgb = terraG(0, a) + terraG(0, b);
    } else {
      P0 = vec3(side, terraH(r, b), float(b) * cs); P1 = vec3(side, terraH(r, a), float(a) * cs);
      tRgb = terraG(r, a) + terraG(r, b);
    }
    float bottom = terraE(edge, seg) - 0.5;
    vec3 a0 = P0, b0 = vec3(P0.x, bottom, P0.z), c0 = vec3(P1.x, bottom, P1.z);
    if (t == 1) { b0 = vec3(P1.x, bottom, P1.z); c0 = P1; }
    tP = k == 0 ? a0 : (k == 1 ? c0 : b0);
    int sI = edge == 2 ? 0 : (edge == 3 ? r - 1 : seg), sJ = edge == 0 ? 0 : (edge == 1 ? r - 1 : seg);
    float s00 = terraH(sI, sJ), s10 = terraH(sI + 1, sJ), s01 = terraH(sI, sJ + 1), s11 = terraH(sI + 1, sJ + 1);
    vec3 sN = normalize(cross(vec3(-cs, s01 - s10, cs), vec3(cs, s11 - s00, cs)));
    if (sN.y < 0.0) sN = -sN;
    tN = sN;
    tRgb *= 0.5;
    tRock = smoothstep(0.2, 0.32, 1.0 - sN.y);
    tShade = 0.97;
#ifdef TERRA_LIGHT
    ivec2 e0 = edge == 0 ? ivec2(a, 0) : (edge == 1 ? ivec2(a, r) : (edge == 2 ? ivec2(0, a) : ivec2(r, a)));
    ivec2 e1 = edge == 0 ? ivec2(b, 0) : (edge == 1 ? ivec2(b, r) : (edge == 2 ? ivec2(0, b) : ivec2(r, b)));
    vTerraLight = 0.5 * (terraAo(e0.x, e0.y) + terraAo(e1.x, e1.y));
#else
    vTerraLight = 1.0;
#endif
  }
  positionUpdated = vec3(terraChunk.x + tP.x, tP.y, terraChunk.y + tP.z);
  normalUpdated = tN;
  colorUpdated = vec4(mix(tRgb, vec3(0.55, 0.52, 0.48), tRock) * tShade, 1.0);
}
`;

export const WATER_DEFINITIONS = /* glsl */ `
uniform highp sampler2D terraWater;
varying float vTerraDepth;
varying float vTerraWY;
varying vec2 vTerraWXZ;
float terraW(int i, int j) { return texelFetch(terraWater, terraOrgW + ivec2(i, j), 0).r; }
`;

/**
 * Water vertex: a block with a SEA corner — a water-carrying post at sea level (the bake puts river water over under-sea ground at
 * sea level) or a dry post on ground under sea level — is where a river hands over to the sea, and is not drawn, even when its
 * other corners carry the river metres higher (a dry corner would otherwise take that level and stretch the sheet over the sea).
 * Lakes never have one: their posts over an under-sea bed are wet at the lake level. Likewise a block whose level is within 3 m of sea level and that has ANY corner on ground under sea level is not drawn:
 * the sea plane covers it (a river mouth hands over to the sea itself, one tint and lighting, instead of a darker, coarse-LOD
 * copy of the sea stacked on it — mmo-main's M5 coast shot, 2026-11-07). A lake standing well above the sea draws even where
 * its bed dips under sea level (seed 1 lake 26, level 21 m over a -40 m bed).
 */
export const WATER_MAIN = /* glsl */ `
{
  int tA = int(position.x + 0.5), tB = int(position.y + 0.5), k = int(position.z + 0.5);
  int tPack = int(terraChunk.z + 0.5), tLod = tPack & 7, tTile = tPack >> 3;
  int n = int(terraCells + 0.5), st = 1 << tLod, r = n >> tLod;
  float cs = float(st) * terraSpacing;
  terraTile(tTile, r);
  float block = terraW(tA, r + 1 + tB);
  float wmax = max(max(terraW(tA, tB), terraW(tA + 1, tB)), max(terraW(tA, tB + 1), terraW(tA + 1, tB + 1)));
  float hmax = max(max(terraH(tA, tB), terraH(tA + 1, tB)), max(terraH(tA, tB + 1), terraH(tA + 1, tB + 1)));
  float wh00 = terraH(tA, tB), wh10 = terraH(tA + 1, tB), wh01 = terraH(tA, tB + 1), wh11 = terraH(tA + 1, tB + 1);
  bool wflip = tLod == 0 ? (terraS(tA, tB) & 128) != 0 : abs(wh10 - wh01) < abs(wh00 - wh11);
  ivec2 c = !wflip
    ? (k == 0 || k == 3 ? ivec2(0, 0) : (k == 1 || k == 5 ? ivec2(1, 1) : (k == 2 ? ivec2(0, 1) : ivec2(1, 0))))
    : (k == 0 ? ivec2(0, 0) : (k == 1 || k == 3 ? ivec2(1, 0) : (k == 2 || k == 4 ? ivec2(0, 1) : ivec2(1, 1))));
  int ci = tA + c.x, cj = tB + c.y;
  float w = terraW(ci, cj);
  float y = w;
  if (w == terraH(ci, cj)) {
    float lvl = -1e30;
    bool eI = ci == 0 || ci == r, eJ = cj == 0 || cj == r;
    for (int dj = -1; dj <= 1; dj++) {
      for (int di = -1; di <= 1; di++) {
        if ((eI && di != 0) || (eJ && dj != 0)) continue;
        int ni = clamp(ci + di, 0, r), nj = clamp(cj + dj, 0, r);
        float nw = terraW(ni, nj);
        if (nw != terraH(ni, nj)) lvl = max(lvl, nw);
      }
    }
    y = lvl > -1e29 ? min(lvl, w + 0.5) : w - 0.3;
  }
  float hmin = min(min(terraH(tA, tB), terraH(tA + 1, tB)), min(terraH(tA, tB + 1), terraH(tA + 1, tB + 1)));
  bool seaJ = false;
  for (int q = 0; q < 4; q++) {
    int qi = tA + (q & 1), qj = tB + (q >> 1);
    float qw = terraW(qi, qj), qh = terraH(qi, qj);
    seaJ = seaJ || (qw != qh ? qw <= terraSeaLevel + 0.05 : qh < terraSeaLevel);
  }
  bool drawn = block < 1e29 && wmax > terraSeaLevel + 0.05 && !seaJ && (hmin > terraSeaLevel || block > terraSeaLevel + 3.0);
  positionUpdated = drawn ? vec3(terraChunk.x + float(ci) * cs, y, terraChunk.y + float(cj) * cs) : vec3(terraChunk.x, -10000.0, terraChunk.y);
  vTerraDepth = y - terraH(ci, cj);
  vTerraWY = y;
  vTerraWXZ = positionUpdated.xz;
}
`;

/**
 * Item 5 water shading (fragment): depth interpolated from the posts (water level − ground, negative at a dry corner), so
 * the shoreline falls inside the cell instead of on its edge; noise at ABSOLUTE world xz (vPositionW is floating-origin relative:
 * sampling it made the ripples and foam follow the camera); shallow → deep tint, an animated foam band under 0.25 m,
 * alpha fading to zero at the shore and as the surface nears sea level, and the colour turning to the sea's lit tone within
 * 3 m above it (river mouths blend into the sea plane instead of reading as a dark wedge stacked on it), the sky reflected with a Fresnel term (terraSky: the dome's and the fog's function).
 * Sea hand-off (2026-11-07): see WATER_MAIN — blocks of near-sea-level water touching ground under sea level are not drawn, so
 * the sea plane itself shows there. Water writes depth and draws before the sea (main.ts), so the sea plane never shows through
 * water standing above it (a lake whose bed dips under sea level).
 */
export const WATER_FRAGMENT_DEFINITIONS = /* glsl */ `
varying float vTerraDepth;
varying float vTerraWY;
varying vec2 vTerraWXZ;
float terraWHash(vec2 p) { p = mod(p, 1024.0); return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }
float terraWNoise(vec2 p) {
  vec2 i = floor(p), f = fract(p);
  f = f * f * (3.0 - 2.0 * f);
  return mix(mix(terraWHash(i), terraWHash(i + vec2(1.0, 0.0)), f.x), mix(terraWHash(i + vec2(0.0, 1.0)), terraWHash(i + vec2(1.0, 1.0)), f.x), f.y);
}
`;

export const WATER_FRAGMENT_MAIN = /* glsl */ `
{
  float d = vTerraDepth;
  if (d <= 0.0) discard;
  float lum = max(vEmissiveColor.r, max(vEmissiveColor.g, vEmissiveColor.b)) / 0.7;
  float dk = 1.0 - exp(-d / 1.8);
  vec3 wc = mix(vec3(0.30, 0.56, 0.60), vec3(0.10, 0.27, 0.45), dk) * lum;
  float seaK = 1.0 - smoothstep(terraSeaLevel + 0.2, terraSeaLevel + 3.0, vTerraWY);
  wc = mix(wc, vec3(0.28, 0.52, 0.76) * lum, seaK);
  vec3 vdir = normalize(vPositionW - vEyePosition.xyz);
  vec2 rip = vec2(0.0);
  float rf = 0.35, ra = 0.08, rs = 1.0;
  for (int o = 0; o < 4; o++) {
    if (float(o) >= terraWaterDetail) break;
    rip.x += (terraWNoise(vTerraWXZ * rf + vec2(terraTime * 0.25, terraTime * 0.17) * rs) - 0.5) * ra;
    rip.y += (terraWNoise(vTerraWXZ.yx * rf * 0.89 - vec2(terraTime * 0.21) * rs + float(o) * 7.3) - 0.5) * ra;
    rf *= 2.1; ra *= 0.6; rs *= 1.4;
  }
  vec3 nrm = normalize(vec3(rip.x, 1.0, rip.y));
  float fres = 0.04 + 0.96 * pow(1.0 - max(dot(-vdir, nrm), 0.0), 5.0);
#ifdef TERRA_SKYFOG
  vec3 refl = reflect(vdir, nrm);
  refl.y = abs(refl.y);
  wc = mix(wc, terraSky(normalize(refl)), clamp(fres, 0.0, 0.85));
#endif
  float foamF = 0.6 * (1.0 + 0.4 * (terraWaterDetail - 1.0));
  float wob = terraWNoise(vTerraWXZ * foamF + vec2(terraTime * 0.08, -terraTime * 0.06)) - 0.5;
  float lap = 0.5 + 0.5 * sin(terraTime * 0.9 + wob * 3.0);
  float edge = 0.09 + 0.03 * wob + 0.025 * lap;
  float foam = 1.0 - smoothstep(edge * 0.55, edge, d);
  wc = mix(wc, vec3(0.92, 0.95, 0.96) * lum, foam * 0.7);
  color.rgb = wc;
  color.a = clamp(max(mix(0.55, 0.92, dk) * smoothstep(0.0, 0.12, d), foam * 0.85 * smoothstep(0.0, 0.03, d)), 0.0, 1.0);
  color.a *= smoothstep(terraSeaLevel + 0.05, terraSeaLevel + 0.8, vTerraWY);
}
`;

export interface PatchSlot {
  originX: number;
  originZ: number;
  minY: number; // over ground and water posts
  maxY: number;
  cx: number;
  cz: number;
  lod: number; // the LOD it is drawn at (its atlas)
  tile: number; // tile index in that LOD's atlas
  water: boolean;
}

/** Per-LOD atlases + one thin-instanced patch mesh per LOD for terrain and water. The streamer owns which chunks are loaded. */
export class TerrainPatches {
  private readonly scene: Scene;
  private readonly terrainMat: StandardMaterial;
  private readonly waterMat: StandardMaterial;
  private readonly atlases: LodAtlas[] = [];
  private readonly plugins: PatchPlugin[];
  private readonly slots = new Set<PatchSlot>();
  private cells = 0;
  /** Chunks drawn coarser than wanted because their atlas was full. */
  fallbacks = 0;

  constructor(scene: Scene, terrainMat: StandardMaterial, waterMat: StandardMaterial) {
    this.scene = scene;
    this.terrainMat = terrainMat;
    this.waterMat = waterMat;
    this.plugins = [new PatchPlugin(terrainMat, this.atlases, false), new PatchPlugin(waterMat, this.atlases, true)];
  }

  /** Water shading detail 1–4 (editor slider). */
  set waterDetail(level: number) {
    for (const p of this.plugins) p.waterDetail = level;
  }

  /**
   * Throws if this renderer cannot draw a world of that shape. The streamer calls it BEFORE dropping anything, so a refused
   * world leaves the current one drawn and intact (review 2026-11-07).
   */
  static validateWorld(cells: number, maxLod: number, chunksPerSide: number): void {
    // terraChunk.w packs cx · 1024 + cz for the facet hashes: beyond 1024 chunks per side they would alias (review).
    if (chunksPerSide > 1024) throw new Error(`${chunksPerSide} chunks per side exceed the patch hash packing (1024)`);
    for (let lod = 0; lod <= maxLod; lod++) {
      const capacity = TILE_CAPACITY[Math.min(lod, TILE_CAPACITY.length - 1)]!;
      const grid = Math.ceil(Math.sqrt(capacity)), rows = Math.ceil(capacity / grid), d = tileDims(cells, lod);
      const w = grid * Math.max(d.hW, d.wW), h = rows * Math.max(d.hH, d.wH);
      if (w > MAX_ATLAS_SIDE || h > MAX_ATLAS_SIDE) throw new Error(`LOD ${lod} atlas ${w}×${h} exceeds ${MAX_ATLAS_SIDE} (cells per chunk ${cells})`);
    }
  }

  private disposeAtlases(): void {
    for (const a of this.atlases) {
      a.heights.dispose();
      a.flags.dispose();
      a.light.dispose();
      a.water?.dispose();
      a.mesh.dispose();
      a.waterMesh?.dispose();
    }
    this.atlases.length = 0;
  }

  /** Releases the atlases and patch meshes (the materials belong to the caller that passed them in). */
  dispose(): void {
    this.disposeAtlases();
    this.slots.clear();
    this.cells = 0;
  }

  /** (Re)creates atlases and patches for a world's chunk size; drops every slot. */
  setWorld(cells: number, spacing: number, maxLod: number, seaLevel: number, chunksPerSide = 0): void {
    TerrainPatches.validateWorld(cells, maxLod, chunksPerSide);
    if (cells !== this.cells || this.atlases.length !== maxLod + 1) {
      this.disposeAtlases();
      for (let lod = 0; lod <= maxLod; lod++) this.atlases.push(this.buildAtlas(cells, lod));
      this.cells = cells;
    }
    for (const p of this.plugins) {
      p.spacing = spacing;
      p.cells = cells;
      p.seaLevel = seaLevel;
    }
    this.slots.clear();
    for (const a of this.atlases) {
      a.free.length = 0;
      for (let t = a.capacity - 1; t >= 0; t--) a.free.push(t);
    }
    this.fallbacks = 0;
  }

  get maxLod(): number {
    return this.atlases.length - 1;
  }

  /**
   * Draws a chunk at `lod` (or the next coarser LOD with a free tile) from its source tile, which must be at `lod` or finer.
   * Replaces `prev` (its old slot) once the new tile is uploaded. Returns the new slot, or null when every atlas from `lod`
   * up is full.
   */
  place(src: ChunkTile, lod: number, box: Omit<PatchSlot, 'lod' | 'tile' | 'water'>, prev: PatchSlot | null, exact = false): PatchSlot | null {
    const last = exact ? lod : this.atlases.length - 1;
    for (let k = lod; k <= last; k++) {
      const a = this.atlases[k]!;
      const tile = a.free.pop();
      if (tile === undefined) continue;
      if (k !== lod) this.fallbacks++;
      const t = downsample(src, k);
      const p = packTile(t, a.scratch);
      const d = tileDims(this.cells, k);
      const tx = tile % a.grid, ty = Math.floor(tile / a.grid);
      this.upload(a.heights, tx * d.hW, ty * d.hH, d.hW, d.hH, p.h);
      this.upload(a.flags, tx * d.fW, ty * d.fH, d.fW, d.fH, p.f);
      this.upload(a.light, tx * d.lW, ty * d.lH, d.lW, d.lH, p.l);
      const water = p.w !== null && a.water !== null;
      if (water) this.upload(a.water!, tx * d.wW, ty * d.wH, d.wW, d.wH, p.w!);
      if (prev) this.release(prev);
      const slot: PatchSlot = { ...box, lod: k, tile, water };
      this.slots.add(slot);
      return slot;
    }
    return null;
  }

  hasFree(lod: number): boolean {
    return (this.atlases[lod]?.free.length ?? 0) > 0;
  }

  release(slot: PatchSlot): void {
    if (!this.slots.delete(slot)) return;
    this.atlases[slot.lod]!.free.push(slot.tile);
  }

  get tilesUsed(): number[] {
    return this.atlases.map((a) => a.capacity - a.free.length);
  }

  get waterTilesUsed(): number {
    let n = 0;
    this.slots.forEach((s) => (n += s.water ? 1 : 0));
    return n;
  }

  /** Fixed GPU bytes of the atlases (allocated whole). */
  get gpuBytes(): number {
    let b = 0;
    for (const a of this.atlases) {
      const d = tileDims(this.cells, a.lod);
      b += a.capacity * (d.hW * d.hH * 4 + d.fW * d.fH + d.lW * d.lH * 4 + (a.water ? d.wW * d.wH * 4 : 0));
    }
    return b;
  }

  /**
   * Rebuilds the per-LOD instance lists: every slot whose box intersects the frustum. Called once per frame before render;
   * the buffers are reused (no allocation). scene.frustumPlanes are absolute (measured with the floating origin on) and one
   * frame old: a chunk entering the view can miss one frame.
   */
  update(size: number): void {
    this.visitPlanes = this.scene.frustumPlanes;
    this.visitSize = size;
    for (const a of this.atlases) a.count = a.waterCount = 0;
    this.slots.forEach(this.visitSlot);
    // Upload only the live instances (thinInstanceBufferUpdated re-sends the whole capacity-sized buffer: ~120 KB per
    // frame for 9 meshes, review 2026-11-06).
    for (const a of this.atlases) {
      a.mesh.thinInstanceCount = a.count;
      if (a.count > 0) a.mesh.thinInstancePartialBufferUpdate('terraChunk', a.inst.subarray(0, a.count * 4), 0);
      a.mesh.setEnabled(a.count > 0);
      if (a.waterMesh) {
        a.waterMesh.thinInstanceCount = a.waterCount;
        if (a.waterCount > 0) a.waterMesh.thinInstancePartialBufferUpdate('terraChunk', a.waterInst.subarray(0, a.waterCount * 4), 0);
        a.waterMesh.setEnabled(a.waterCount > 0);
      }
    }
  }

  private visitPlanes: { normal: { x: number; y: number; z: number }; d: number }[] | null = null;
  private visitSize = 0;

  /** Hoisted, no closure per frame (review 2026-11-07): appends a visible slot to its LOD's instance lists. */
  private readonly visitSlot = (s: PatchSlot): void => {
    const planes = this.visitPlanes, size = this.visitSize;
    if (planes && planes.length === 6 && !boxInFrustum(planes, s.originX, s.minY - 1, s.originZ, size, s.maxY - s.minY + 1, size)) return;
    const a = this.atlases[s.lod]!;
    let o = a.count++ * 4;
    a.inst[o] = s.originX;
    a.inst[o + 1] = s.originZ;
    a.inst[o + 2] = s.tile * 8 + s.lod;
    a.inst[o + 3] = s.cx * 1024 + s.cz;
    if (!s.water || !a.waterMesh) return;
    o = a.waterCount++ * 4;
    a.waterInst[o] = s.originX;
    a.waterInst[o + 1] = s.originZ;
    a.waterInst[o + 2] = s.tile * 8 + s.lod;
    a.waterInst[o + 3] = 0;
  };

  private buildAtlas(n: number, lod: number): LodAtlas {
    const capacity = TILE_CAPACITY[Math.min(lod, TILE_CAPACITY.length - 1)]!;
    const grid = Math.ceil(Math.sqrt(capacity));
    const rows = Math.ceil(capacity / grid);
    const d = tileDims(n, lod);
    const tex = (w: number, h: number, type: number) => new RawTexture(null, w, h, Constants.TEXTUREFORMAT_R, this.scene, false, false,
      Constants.TEXTURE_NEAREST_SAMPLINGMODE, type);
    const hasWater = lod <= WATER_MAX_LOD;
    const inst = new Float32Array(capacity * 4);
    const waterInst = new Float32Array(capacity * 4);
    return {
      lod, capacity, grid,
      heights: tex(grid * d.hW, rows * d.hH, Constants.TEXTURETYPE_FLOAT),
      light: new RawTexture(null, grid * d.lW, rows * d.lH, Constants.TEXTUREFORMAT_RGBA, this.scene, false, false, Constants.TEXTURE_NEAREST_SAMPLINGMODE,
        Constants.TEXTURETYPE_UNSIGNED_BYTE),
      flags: tex(grid * d.fW, rows * d.fH, Constants.TEXTURETYPE_UNSIGNED_BYTE),
      water: hasWater ? tex(grid * d.wW, rows * d.wH, Constants.TEXTURETYPE_FLOAT) : null,
      free: [],
      mesh: this.buildPatch(`terrain_patch_lod${lod}`, lod, buildPatchPositions(n, lod), true, this.terrainMat, inst, capacity),
      waterMesh: hasWater ? this.buildPatch(`water_patch_lod${lod}`, lod, buildWaterPatchPositions(n, lod), false, this.waterMat, waterInst, capacity) : null,
      inst, waterInst, count: 0, waterCount: 0,
      scratch: { h: new Float32Array(d.hW * d.hH), w: new Float32Array(d.wW * d.wH) },
    };
  }

  private upload(tex: RawTexture, x: number, y: number, w: number, h: number, data: ArrayBufferView): void {
    const engine = this.scene.getEngine() as unknown as {
      _gl: WebGL2RenderingContext;
      _bindTextureDirectly(target: number, t: unknown, forUpdate?: boolean): boolean;
      _unpackFlipY(v: boolean): void;
    };
    const gl = engine._gl;
    engine._bindTextureDirectly(gl.TEXTURE_2D, tex.getInternalTexture(), true);
    engine._unpackFlipY(false);
    gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
    gl.texSubImage2D(gl.TEXTURE_2D, 0, x, y, w, h, tex.format === Constants.TEXTUREFORMAT_RGBA ? gl.RGBA : gl.RED, data instanceof Float32Array ? gl.FLOAT : gl.UNSIGNED_BYTE, data);
    gl.pixelStorei(gl.UNPACK_ALIGNMENT, 4);
    engine._bindTextureDirectly(gl.TEXTURE_2D, null);
  }

  private buildPatch(name: string, lod: number, pos: Float32Array, lit: boolean, material: StandardMaterial, inst: Float32Array, capacity: number): Mesh {
    const verts = pos.length / 3;
    const mesh = new Mesh(name, this.scene);
    mesh.metadata = { terraLod: lod }; // the plugin binds this LOD's atlas for this mesh's draw
    const vd = new VertexData();
    vd.positions = pos;
    if (lit) {
      // Placeholders: the shader writes normalUpdated and colorUpdated; the attributes only switch the NORMAL / VERTEXCOLOR paths on.
      vd.normals = new Float32Array(verts * 3);
      vd.colors = new Float32Array(verts * 4).fill(1);
    }
    vd.applyToMesh(mesh, false);
    mesh.isUnIndexed = true;
    mesh.material = material;
    mesh.isPickable = false;
    if (!lit) mesh.alphaIndex = 0; // water draws before the sea (alphaIndex 1, main.ts): see WATER_FRAGMENT_DEFINITIONS' doc
    mesh.alwaysSelectAsActiveMesh = true; // culled per chunk on the CPU in update(), not by Babylon's per-mesh box
    mesh.doNotSyncBoundingInfo = true;
    // Identity matrices (the chunk origin rides in terraChunk, see header) and the per-chunk attribute buffer.
    const mats = new Float32Array(capacity * 16);
    for (let k = 0; k < capacity; k++) mats[k * 16] = mats[k * 16 + 5] = mats[k * 16 + 10] = mats[k * 16 + 15] = 1;
    mesh.thinInstanceSetBuffer('matrix', mats, 16, true);
    mesh.thinInstanceSetBuffer('terraChunk', inst, 4, false);
    mesh.thinInstanceCount = 0;
    mesh.setEnabled(false);
    return mesh;
  }
}

/** AABB (min corner + extents) against 6 planes (normal·p + d ≥ 0 inside). */
function boxInFrustum(planes: { normal: { x: number; y: number; z: number }; d: number }[], x: number, y: number, z: number, sx: number, sy: number, sz: number): boolean {
  for (let k = 0; k < 6; k++) {
    const pl = planes[k]!;
    const nn = pl.normal;
    const px = nn.x >= 0 ? x + sx : x, py = nn.y >= 0 ? y + sy : y, pz = nn.z >= 0 ? z + sz : z;
    if (nn.x * px + nn.y * py + nn.z * pz + pl.d < 0) return false;
  }
  return true;
}
