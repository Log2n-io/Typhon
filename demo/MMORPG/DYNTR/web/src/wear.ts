// D3 wear view (rnd-dynamic-terrain.md §3.2–3.3), a STOPGAP until TERRA's per-cell surface layer (D25, ask C) draws wear in the
// terrain shader: the wear tiles (u8 per 2 m cell, 128² per chunk — the D25 layer format, unchanged) are fetched by revision
// and drawn as ONE overlay mesh over the visible worn chunks, sampling a 2D texture array, alpha-blended as absolute colours lit by
// the scene's own sun and sky lights on the facet normal (bare earth is the same light tan on any ground; TERRA's baked AO is
// not applied, a stopgap limit). Grass, flowers and bushes thin by wear through TERRA's prop-layer hook (ask B2).

import {
  Constants, type DirectionalLight, Effect, type HemisphericLight, Mesh, RawTexture2DArray, type Scene, ShaderMaterial, VertexData,
} from '@babylonjs/core';
import type { WorldManifest } from '@terra/api';
import type { PropLayer } from '@terra/render/prop-layer';
import { CLASS_NAMES } from '@terra/render/prop-layer-stride';
import type { ChunkStreamer } from '@terra/stream/streamer';

const TILE = 128; // cells per side (2 m)
const LAYER = TILE + 2; // texture layer side: the tile plus a 1-cell apron from its neighbours (the B-spline reads across borders)
const MAX_LAYERS = 64; // worn chunks drawn at once
const GRASS = CLASS_NAMES.indexOf('grass'), FLOWER = CLASS_NAMES.indexOf('flower'), BUSH = CLASS_NAMES.indexOf('bush');

export interface WearStats {
  [k: string]: unknown;
}

Effect.ShadersStore['dyntrWearVertexShader'] = `
precision highp float;
attribute vec3 position;
attribute vec3 uv3; // u, v, layer
uniform mat4 worldViewProjection;
uniform vec3 eye;
varying vec3 vUv;
varying float vDist;
varying vec3 vPos;
void main() {
  vUv = uv3;
  vDist = distance(position, eye);
  vPos = position;
  gl_Position = worldViewProjection * vec4(position, 1.0);
}`;

// Wear thresholds follow the profile's state ladder in u8 units: trampled from ~20, bare earth at 128, packed dirt at 220. The
// 2 m cells are read through a cubic B-spline (4 bilinear taps) for a smooth field, then each state band is cut by a crisp
// threshold shifted by world-space noise. Colours are lit like the terrain's StandardMaterial: hemisphere sky/ground by the facet
// normal's y, plus the sun's Lambert term (flat facets: the normal comes from the screen-space derivatives of the position).
Effect.ShadersStore['dyntrWearFragmentShader'] = `
precision highp float;
precision highp sampler2DArray;
uniform sampler2DArray wear;
uniform vec3 thresholds; // trampled, earth, packed (u8)
uniform float fadeM;
uniform vec3 sunDir; // direction the light travels
uniform vec3 sunColor; // diffuse × intensity
uniform vec3 skyColor;
uniform vec3 groundColor;
varying vec3 vUv;
varying float vDist;
varying vec3 vPos;
// Integer hash of the lattice point (GLSL ES 3): no sin() of world-sized arguments, which loses precision on some GPUs.
float hash(vec2 p) {
  uvec2 q = uvec2(ivec2(p) + 1048576);
  uint h = q.x * 1597334677u ^ q.y * 3812015801u;
  h = (h ^ (h >> 16u)) * 0x45d9f3bu;
  h ^= h >> 16u;
  return float(h) * (1.0 / 4294967295.0);
}
float noise(vec2 p) {
  vec2 i = floor(p), f = fract(p);
  vec2 u = f * f * (3.0 - 2.0 * f);
  return mix(mix(hash(i), hash(i + vec2(1, 0)), u.x), mix(hash(i + vec2(0, 1)), hash(i + vec2(1, 1)), u.x), u.y);
}
// Cubic B-spline from 4 bilinear fetches (GPU Gems 2, ch. 20).
float bspline(vec3 uvl) {
  vec2 size = vec2(textureSize(wear, 0).xy);
  vec2 st = uvl.xy * size - 0.5;
  vec2 i = floor(st), f = st - i;
  vec2 w0 = (1.0 - f) * (1.0 - f) * (1.0 - f) / 6.0;
  vec2 w1 = (4.0 - 6.0 * f * f + 3.0 * f * f * f) / 6.0;
  vec2 w2 = (1.0 + 3.0 * f + 3.0 * f * f - 3.0 * f * f * f) / 6.0;
  vec2 w3 = f * f * f / 6.0;
  vec2 g0 = w0 + w1, g1 = w2 + w3;
  vec2 h0 = (i - 1.0 + w1 / g0 + 0.5) / size, h1 = (i + 1.0 + w3 / g1 + 0.5) / size;
  float a = texture(wear, vec3(h0.x, h0.y, uvl.z)).r, b = texture(wear, vec3(h1.x, h0.y, uvl.z)).r;
  float c = texture(wear, vec3(h0.x, h1.y, uvl.z)).r, d = texture(wear, vec3(h1.x, h1.y, uvl.z)).r;
  return mix(mix(a, b, g1.x / (g0.x + g1.x)), mix(c, d, g1.x / (g0.x + g1.x)), g1.y / (g0.y + g1.y));
}
void main() {
  // A trampled-grass halo, a narrow bare-earth core with a sharp but irregular edge, packed dirt where traffic is heaviest.
  vec2 xz = vPos.xz;
  float w = bspline(vUv) * 255.0;
  float n = (noise(xz * 0.8) - 0.5) * 18.0 + (noise(xz * 3.3) - 0.5) * 9.0;
  float halo = smoothstep(thresholds.x - 4.0, thresholds.x + 10.0, w + n * 0.6);
  // The visible bare-earth core is cut higher than the state threshold (40 % of the way to packed): only a trail's crest is
  // bare, ~1–2 m, the rest of the earth state reads as heavily trampled grass.
  float coreAt = mix(thresholds.y, thresholds.z, 0.4);
  float core = smoothstep(coreAt - 3.0, coreAt + 3.0, w + n);
  float hard = smoothstep(thresholds.z + 10.0, thresholds.z + 18.0, w + n);
  // Trampled: dry, yellowed grass, half transparent (the ground shows through); bare earth: a light, desaturated tan; packed
  // dirt: a little darker and warmer.
  // The trampled halo fades out from the core instead of an even band: strongest next to the bare earth, gone at its edge.
  float trampled = halo * 0.4 * smoothstep(thresholds.x + 10.0, coreAt, w + n * 0.6);
  vec3 albedo = mix(vec3(0.76, 0.72, 0.46), vec3(0.57, 0.50, 0.39), core);
  albedo = mix(albedo, vec3(0.52, 0.44, 0.34), hard);
  float alpha = max(trampled, max(core * 0.9, hard * 0.95));
  vec3 nrm = normalize(cross(dFdx(vPos), dFdy(vPos)));
  if (nrm.y < 0.0) nrm = -nrm;
  vec3 light = mix(groundColor, skyColor, 0.5 + 0.5 * nrm.y) + sunColor * max(0.0, dot(nrm, -sunDir));
  float fade = 1.0 - smoothstep(fadeM * 0.7, fadeM, vDist);
  gl_FragColor = vec4(albedo * light, alpha * fade);
}`;

export class WearView {
  /** Wear tiles drawn and used for thinning within this distance of the camera. */
  rangeM = 700;
  enabled = true;
  thinning = true;
  thresholds: [number, number, number] = [20, 128, 220];
  onStats: (s: WearStats) => void = () => {};

  private readonly tiles = new Map<number, { rev: number; data: Uint8Array }>();
  private readonly fetching = new Set<number>();
  private mesh: Mesh | null = null;
  private readonly material: ShaderMaterial;
  private texture: RawTexture2DArray | null = null;
  private dirty = false;
  /** Tiles changed since the last rebuild: the prop layer must re-thin (a geometry-only rebuild does not). */
  private tilesChanged = false;
  /** Worn chunks with LOD-0 heights at the last rebuild: when that set changes, the overlay covers more or less. */
  private readyKey = '';
  private lastBuild = 0;
  private lastReadyCheck = 0;
  private timer = 0;
  private polling = false;
  /** Bumped on every world switch: answers for an older generation are dropped. */
  private generation = 0;
  private bytesFetched = 0;
  private fetches = 0;

  constructor(
    private readonly scene: Scene,
    private readonly streamer: ChunkStreamer,
    private readonly props: PropLayer,
    private readonly world: () => WorldManifest,
    private readonly camera: () => { x: number; y: number; z: number },
  ) {
    this.material = new ShaderMaterial('dyntrWear', scene, { vertex: 'dyntrWear', fragment: 'dyntrWear' }, {
      attributes: ['position', 'uv3'],
      uniforms: ['worldViewProjection', 'eye', 'thresholds', 'fadeM', 'sunDir', 'sunColor', 'skyColor', 'groundColor'],
      samplers: ['wear'],
      needAlphaBlending: true,
    });
    this.material.alphaMode = Constants.ALPHA_COMBINE;
    this.material.backFaceCulling = false;
    this.material.zOffset = -3; // wins the coplanar tie against the terrain patch
    this.material.zOffsetUnits = -6;
    this.material.disableDepthWrite = true;
    this.material.onBindObservable.add(() => {
      const e = this.material.getEffect();
      // The terrain's own lights (TERRA's Sky drives them through the day): the overlay is lit the same way.
      const sun = scene.getLightByName('sun') as DirectionalLight | null, hemi = scene.getLightByName('sky') as HemisphericLight | null;
      if (sun) {
        const d = sun.direction, len = Math.hypot(d.x, d.y, d.z) || 1;
        e.setFloat3('sunDir', d.x / len, d.y / len, d.z / len);
        e.setFloat3('sunColor', sun.diffuse.r * sun.intensity, sun.diffuse.g * sun.intensity, sun.diffuse.b * sun.intensity);
      } else {
        e.setFloat3('sunColor', 0, 0, 0);
      }
      const hi = hemi?.intensity ?? 1;
      e.setFloat3('skyColor', (hemi?.diffuse.r ?? 1) * hi, (hemi?.diffuse.g ?? 1) * hi, (hemi?.diffuse.b ?? 1) * hi);
      e.setFloat3('groundColor', (hemi?.groundColor.r ?? 0.5) * hi, (hemi?.groundColor.g ?? 0.5) * hi, (hemi?.groundColor.b ?? 0.5) * hi);
      const c = this.camera();
      e.setFloat3('eye', c.x, c.y, c.z);
      e.setFloat3('thresholds', this.thresholds[0], this.thresholds[1], this.thresholds[2]);
      // The fade ends where the fog starts at the latest, so the overlay never covers already-fogged terrain.
      e.setFloat('fadeM', Math.min(this.rangeM, scene.fogStart > 0 ? scene.fogStart : this.rangeM));
    });
    this.applyThinning();
  }

  /** Grass and flowers thin from trampled to bare earth; bushes only on packed paths (§3.3: rank < f(wear)). */
  applyThinning(): void {
    if (!this.thinning) {
      this.props.setThinning(null);
      return;
    }
    const [tr, ea, pa] = this.thresholds;
    const smooth = (a: number, b: number, v: number) => {
      const t = Math.min(1, Math.max(0, (v - a) / (b - a)));
      return t * t * (3 - 2 * t);
    };
    this.props.setThinning((cls, wx, wz) => {
      const w = this.wearAt(wx, wz);
      if (w <= 0) return 1;
      return cls === BUSH ? 1 - 0.9 * smooth(ea, pa, w) : 1 - smooth(tr, ea + 20, w);
    }, [GRASS, FLOWER, BUSH]);
  }

  /** Published wear (u8) at a world point, 0 where no tile is held. */
  wearAt(x: number, z: number): number {
    const w = this.world();
    const size = w.cells_per_chunk * w.spacing_m;
    const cx = Math.floor((x - w.origin_m) / size), cz = Math.floor((z - w.origin_m) / size);
    const t = this.tiles.get(cz * w.chunks_per_side + cx);
    if (!t) return 0;
    const cell = size / TILE;
    const i = Math.min(TILE - 1, Math.floor((x - w.origin_m - cx * size) / cell));
    const j = Math.min(TILE - 1, Math.floor((z - w.origin_m - cz * size) / cell));
    return t.data[j * TILE + i]!;
  }

  /** Starts polling the revision map (§3.2: what replication would push), every second. */
  start(): void {
    clearInterval(this.timer);
    this.timer = window.setInterval(() => void this.poll(), 1000);
  }

  stop(): void {
    clearInterval(this.timer);
  }

  /** World switched (or the overlay was toggled): drop every tile; answers still in flight are ignored. */
  reset(): void {
    this.generation++;
    this.tiles.clear();
    this.fetching.clear();
    this.dirty = this.tilesChanged = true;
  }

  /** The terrain under the overlay changed (chunks re-baked by a stamp): re-drape it on the next update. */
  markGeometryDirty(): void {
    this.dirty = true;
  }

  private async poll(): Promise<void> {
    if (this.polling) return; // one poll at a time: a slow host must not stack them
    this.polling = true;
    try {
      await this.pollOnce();
    } catch {
      // network error: the next poll retries
    } finally {
      this.polling = false;
    }
  }

  private async pollOnce(): Promise<void> {
    const gen = this.generation;
    const w = this.world();
    const r = await fetch(`/api/dyntr/wear/${w.bundle_id}/revisions`);
    if (!r.ok || gen !== this.generation) return;
    const map = (await r.json()) as { sim_s: number; chunks: [number, number, number][] };
    if (gen !== this.generation) return;
    const size = w.cells_per_chunk * w.spacing_m, c = this.camera();
    const live = new Set<number>();
    for (const [cx, cz, rev] of map.chunks) {
      const key = cz * w.chunks_per_side + cx;
      const x0 = w.origin_m + cx * size, z0 = w.origin_m + cz * size;
      const dx = Math.max(x0 - c.x, 0, c.x - (x0 + size)), dz = Math.max(z0 - c.z, 0, c.z - (z0 + size));
      if (Math.sqrt(dx * dx + dz * dz) > this.rangeM) continue;
      live.add(key);
      if (this.tiles.get(key)?.rev === rev || this.fetching.has(key)) continue;
      this.fetching.add(key);
      void fetch(`/api/dyntr/wear/${w.bundle_id}/tiles/${cx}_${cz}@${rev}.u8`)
        .then(async (t) => {
          if (!t.ok || gen !== this.generation) return;
          const data = new Uint8Array(await t.arrayBuffer());
          if (gen !== this.generation) return;
          this.bytesFetched += data.byteLength;
          this.fetches++;
          this.tiles.set(key, { rev, data });
          this.dirty = this.tilesChanged = true;
        })
        .catch(() => {})
        .finally(() => {
          if (gen === this.generation) this.fetching.delete(key);
        });
    }
    for (const key of [...this.tiles.keys()]) {
      if (!live.has(key)) {
        this.tiles.delete(key); // back to grass, or out of range
        this.dirty = this.tilesChanged = true;
      }
    }
    this.onStats({ sim_s: map.sim_s, worn_chunks: map.chunks.length, held: this.tiles.size, fetches: this.fetches, kb_fetched: this.bytesFetched / 1024 });
  }

  /**
   * Per frame: rebuilds the overlay (≤ 2 per second) when tiles changed, when the terrain under it was re-baked, or when the set
   * of worn chunks with LOD-0 heights changed (checked twice a second, two sampler calls per held tile). No periodic rebuild.
   */
  update(): void {
    const now = performance.now();
    if (this.tiles.size > 0 && now - this.lastReadyCheck > 500) {
      this.lastReadyCheck = now;
      if (this.readyKeys().join(',') !== this.readyKey) this.dirty = true;
    }
    if (!this.dirty || now - this.lastBuild < 500) return;
    this.dirty = false;
    this.lastBuild = now;
    this.rebuild();
    if (this.tilesChanged) {
      this.tilesChanged = false;
      this.props.invalidate();
    }
  }

  /** Held worn chunks whose LOD-0 heights are loaded (the walk sampler answers there), sorted. */
  private readyKeys(): number[] {
    const w = this.world();
    const size = w.cells_per_chunk * w.spacing_m;
    return [...this.tiles.keys()].filter((k) => {
      const cx = k % w.chunks_per_side, cz = Math.floor(k / w.chunks_per_side);
      const x0 = w.origin_m + cx * size, z0 = w.origin_m + cz * size;
      return !Number.isNaN(this.streamer.groundAt(x0 + 1, z0 + 1)) && !Number.isNaN(this.streamer.groundAt(x0 + size - 1, z0 + size - 1));
    }).sort((a, b) => a - b).slice(0, MAX_LAYERS);
  }

  private rebuild(): void {
    const w = this.world();
    // Only chunks with LOD-0 heights: the overlay must lie on the collision triangles; others join when they are refined.
    const keys = this.readyKeys();
    this.readyKey = keys.join(',');
    this.mesh?.dispose();
    this.mesh = null;
    if (!this.enabled || keys.length === 0) {
      this.texture?.dispose();
      this.texture = null;
      return;
    }

    // Texture array: one (128 + 2)² R8 layer per worn chunk, the apron filled from the neighbouring tiles (0 where none is held:
    // no wear), so the B-spline is continuous across chunk borders.
    const side = w.chunks_per_side;
    const layers = new Uint8Array(LAYER * LAYER * keys.length);
    const sample = (cx: number, cz: number, i: number, j: number): number => {
      if (i < 0) {
        cx--;
        i += TILE;
      } else if (i >= TILE) {
        cx++;
        i -= TILE;
      }
      if (j < 0) {
        cz--;
        j += TILE;
      } else if (j >= TILE) {
        cz++;
        j -= TILE;
      }
      const t = cx >= 0 && cz >= 0 && cx < side && cz < side ? this.tiles.get(cz * side + cx) : undefined;
      return t ? t.data[j * TILE + i]! : 0;
    };
    keys.forEach((k, l) => {
      const cx = k % side, cz = Math.floor(k / side), data = this.tiles.get(k)!.data, o = l * LAYER * LAYER;
      for (let j = -1; j <= TILE; j++) {
        for (let i = -1; i <= TILE; i++) {
          const inside = i >= 0 && j >= 0 && i < TILE && j < TILE;
          layers[o + (j + 1) * LAYER + (i + 1)] = inside ? data[j * TILE + i]! : sample(cx, cz, i, j);
        }
      }
    });
    this.texture?.dispose();
    this.texture = new RawTexture2DArray(layers, LAYER, LAYER, keys.length, Constants.TEXTUREFORMAT_R, this.scene, false, false,
      Constants.TEXTURE_BILINEAR_SAMPLINGMODE, Constants.TEXTURETYPE_UNSIGNED_BYTE);
    this.texture.wrapU = this.texture.wrapV = Constants.TEXTURE_CLAMP_ADDRESSMODE;
    this.material.setTexture('wear', this.texture);

    // Geometry: the chunk's posts (4 m) with the collision triangles (diagonal recovered from the walk sampler at the cell
    // centre: it equals the mean of the diagonal's two posts), so the overlay lies exactly on the facets.
    const n = w.cells_per_chunk, s = w.spacing_m, pps = n + 1, size = n * s, cellM = size / TILE;
    const verts = keys.length * pps * pps;
    const pos = new Float32Array(verts * 3), uv3 = new Float32Array(verts * 3);
    const idx = new Uint32Array(keys.length * n * n * 6);
    const h = new Float32Array(pps * pps);
    let v = 0, q = 0;
    keys.forEach((key, layer) => {
      const cx = key % side, cz = Math.floor(key / side);
      const x0 = w.origin_m + cx * size, z0 = w.origin_m + cz * size;
      const base = v;
      for (let j = 0; j < pps; j++) {
        for (let i = 0; i < pps; i++) {
          const x = x0 + i * s, z = z0 + j * s;
          let y = this.streamer.groundAt(Math.min(x, x0 + size - 1e-3), Math.min(z, z0 + size - 1e-3));
          if (Number.isNaN(y)) y = 0;
          h[j * pps + i] = y;
          pos[v * 3] = x;
          pos[v * 3 + 1] = y;
          pos[v * 3 + 2] = z;
          // Texel space: the tile's cells start one texel in (after the apron).
          uv3[v * 3] = (1 + (i * s) / cellM) / LAYER;
          uv3[v * 3 + 1] = (1 + (j * s) / cellM) / LAYER;
          uv3[v * 3 + 2] = layer;
          v++;
        }
      }
      for (let j = 0; j < n; j++) {
        for (let i = 0; i < n; i++) {
          const k00 = base + j * pps + i, k10 = k00 + 1, k01 = k00 + pps, k11 = k01 + 1;
          const yc = this.streamer.groundAt(x0 + (i + 0.5) * s, z0 + (j + 0.5) * s);
          const a = h[j * pps + i]!, b = h[j * pps + i + 1]!, c = h[(j + 1) * pps + i]!, d = h[(j + 1) * pps + i + 1]!;
          if (Math.abs(yc - (b + c) / 2) < Math.abs(yc - (a + d) / 2)) {
            idx[q++] = k00; idx[q++] = k01; idx[q++] = k10; idx[q++] = k10; idx[q++] = k01; idx[q++] = k11;
          } else {
            idx[q++] = k00; idx[q++] = k01; idx[q++] = k11; idx[q++] = k00; idx[q++] = k11; idx[q++] = k10;
          }
        }
      }
    });
    const mesh = new Mesh('dyntrWear', this.scene);
    const vd = new VertexData();
    vd.positions = pos;
    vd.indices = idx;
    vd.applyToMesh(mesh);
    mesh.setVerticesData('uv3', uv3, false, 3);
    mesh.material = this.material;
    mesh.isPickable = false;
    mesh.alwaysSelectAsActiveMesh = true;
    this.mesh = mesh;
  }
}
