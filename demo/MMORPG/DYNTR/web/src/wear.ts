// D3 wear view (rnd-dynamic-terrain.md §3.2–3.3), a STOPGAP until TERRA's per-cell surface layer (D25, ask C) draws wear in the
// terrain shader: the wear tiles (u8 per 2 m cell, 128² per chunk — the D25 layer format, unchanged) are fetched by revision
// and drawn as ONE overlay mesh over the visible worn chunks, sampling a 2D texture array, multiplied onto the lit terrain (so it
// inherits lighting, AO and shade). Grass, flowers and bushes thin by wear through TERRA's prop-layer hook (ask B2).

import {
  Constants, Effect, Mesh, RawTexture2DArray, type Scene, ShaderMaterial, VertexData,
} from '@babylonjs/core';
import type { WorldManifest } from '@terra/api';
import type { PropLayer } from '@terra/render/prop-layer';
import { CLASS_NAMES } from '@terra/render/prop-layer-stride';
import type { ChunkStreamer } from '@terra/stream/streamer';

const TILE = 128; // cells per side (2 m)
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
varying vec2 vWorld;
void main() {
  vUv = uv3;
  vDist = distance(position, eye);
  vWorld = position.xz;
  gl_Position = worldViewProjection * vec4(position, 1.0);
}`;

// Multiplied onto the terrain (ALPHA_MULTIPLY): 1 = unchanged. Wear thresholds follow the profile's state ladder in u8 units:
// trampled from ~20, bare earth at 128, packed dirt at 220. The 2 m cells are read through a cubic B-spline (4 bilinear taps),
// so a 1–2 cell wide path has round edges instead of the bilinear staircase; a world-space value noise breaks the outline.
Effect.ShadersStore['dyntrWearFragmentShader'] = `
precision highp float;
precision highp sampler2DArray;
uniform sampler2DArray wear;
uniform vec3 thresholds; // trampled, earth, packed (u8)
uniform float fadeM;
varying vec3 vUv;
varying float vDist;
varying vec2 vWorld;
float hash(vec2 p) { return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }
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
  float w = bspline(vUv) * 255.0 * 1.25; // the B-spline spreads a thin path: scale back its peak
  w += (noise(vWorld * 0.7) - 0.5) * 22.0 + (noise(vWorld * 2.3) - 0.5) * 10.0;
  vec3 trampled = vec3(0.95, 0.92, 0.84);
  vec3 earth = vec3(0.84, 0.72, 0.60);
  vec3 packed = vec3(0.76, 0.64, 0.54);
  vec3 t = vec3(1.0);
  t = mix(t, trampled, smoothstep(thresholds.x - 10.0, thresholds.x + 15.0, w));
  t = mix(t, earth, smoothstep(thresholds.x + 15.0, thresholds.y + 10.0, w));
  t = mix(t, packed, smoothstep(thresholds.y + 20.0, thresholds.z + 10.0, w));
  float fade = 1.0 - smoothstep(fadeM * 0.7, fadeM, vDist);
  gl_FragColor = vec4(mix(vec3(1.0), t, fade), 1.0);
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
  /** Tiles changed since the last rebuild: the prop layer must re-thin (a periodic geometry rebuild alone does not). */
  private tilesChanged = false;
  private lastBuild = 0;
  private timer = 0;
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
      uniforms: ['worldViewProjection', 'eye', 'thresholds', 'fadeM'],
      samplers: ['wear'],
      needAlphaBlending: true,
    });
    this.material.alphaMode = Constants.ALPHA_MULTIPLY;
    this.material.backFaceCulling = false;
    this.material.zOffset = -3; // wins the coplanar tie against the terrain patch
    this.material.zOffsetUnits = -6;
    this.material.disableDepthWrite = true;
    this.material.onBindObservable.add(() => {
      const e = this.material.getEffect();
      const c = this.camera();
      e.setFloat3('eye', c.x, c.y, c.z);
      e.setFloat3('thresholds', this.thresholds[0], this.thresholds[1], this.thresholds[2]);
      e.setFloat('fadeM', this.rangeM);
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

  /** World switched: drop every tile. */
  reset(): void {
    this.tiles.clear();
    this.dirty = this.tilesChanged = true;
  }

  private async poll(): Promise<void> {
    const w = this.world();
    const r = await fetch(`/api/dyntr/wear/${w.bundle_id}/revisions`).catch(() => null);
    if (!r || !r.ok) return;
    const map = (await r.json()) as { sim_s: number; chunks: [number, number, number][] };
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
          if (!t.ok) return;
          const data = new Uint8Array(await t.arrayBuffer());
          this.bytesFetched += data.byteLength;
          this.fetches++;
          this.tiles.set(key, { rev, data });
          this.dirty = this.tilesChanged = true;
        })
        .finally(() => this.fetching.delete(key));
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
   * Per frame: rebuilds the overlay (≤ 2 per second) when tiles changed, and every 3 s while any is held, so it follows the
   * terrain under it: LOD-0 heights arriving as the camera approaches, and chunks re-baked by stamps.
   */
  update(): void {
    const now = performance.now();
    if (this.tiles.size > 0 && now - this.lastBuild > 3000) this.dirty = true;
    if (!this.dirty || now - this.lastBuild < 500) return;
    this.dirty = false;
    this.lastBuild = now;
    this.rebuild();
    if (this.tilesChanged) {
      this.tilesChanged = false;
      this.props.invalidate();
    }
  }

  private rebuild(): void {
    const w = this.world();
    // Only chunks whose LOD-0 heights are loaded (the walk sampler answers there): the overlay must lie on the collision
    // triangles, and a chunk drawn coarser is beyond the wear's draw range anyway. Others wait for the next rebuild.
    const size0 = w.cells_per_chunk * w.spacing_m;
    const keys = [...this.tiles.keys()].filter((k) => {
      const cx = k % w.chunks_per_side, cz = Math.floor(k / w.chunks_per_side);
      const x0 = w.origin_m + cx * size0, z0 = w.origin_m + cz * size0;
      return !Number.isNaN(this.streamer.groundAt(x0 + 1, z0 + 1)) && !Number.isNaN(this.streamer.groundAt(x0 + size0 - 1, z0 + size0 - 1));
    }).slice(0, MAX_LAYERS);
    this.mesh?.dispose();
    this.mesh = null;
    if (!this.enabled || keys.length === 0) return;

    // Texture array: one 128² R8 layer per worn chunk.
    const layers = new Uint8Array(TILE * TILE * keys.length);
    keys.forEach((k, l) => layers.set(this.tiles.get(k)!.data, l * TILE * TILE));
    this.texture?.dispose();
    this.texture = new RawTexture2DArray(layers, TILE, TILE, keys.length, Constants.TEXTUREFORMAT_R, this.scene, false, false,
      Constants.TEXTURE_BILINEAR_SAMPLINGMODE, Constants.TEXTURETYPE_UNSIGNED_BYTE);
    this.texture.wrapU = this.texture.wrapV = Constants.TEXTURE_CLAMP_ADDRESSMODE;
    this.material.setTexture('wear', this.texture);

    // Geometry: the chunk's posts (4 m) with the collision triangles (diagonal recovered from the walk sampler at the cell
    // centre: it equals the mean of the diagonal's two posts), so the overlay lies exactly on the facets.
    const n = w.cells_per_chunk, s = w.spacing_m, pps = n + 1, size = n * s;
    const pos: number[] = [], uv3: number[] = [], idx: number[] = [];
    keys.forEach((key, layer) => {
      const cx = key % w.chunks_per_side, cz = Math.floor(key / w.chunks_per_side);
      const x0 = w.origin_m + cx * size, z0 = w.origin_m + cz * size;
      const base = pos.length / 3;
      const h = new Float32Array(pps * pps);
      for (let j = 0; j < pps; j++) {
        for (let i = 0; i < pps; i++) {
          const x = x0 + i * s, z = z0 + j * s;
          let y = this.streamer.groundAt(Math.min(x, x0 + size - 1e-3), Math.min(z, z0 + size - 1e-3));
          if (Number.isNaN(y)) y = 0;
          h[j * pps + i] = y;
          pos.push(x, y, z);
          uv3.push((i * s) / size, (j * s) / size, layer);
        }
      }
      for (let j = 0; j < n; j++) {
        for (let i = 0; i < n; i++) {
          const k00 = base + j * pps + i, k10 = k00 + 1, k01 = k00 + pps, k11 = k01 + 1;
          const yc = this.streamer.groundAt(x0 + (i + 0.5) * s, z0 + (j + 0.5) * s);
          const a = h[j * pps + i]!, b = h[j * pps + i + 1]!, c = h[(j + 1) * pps + i]!, d = h[(j + 1) * pps + i + 1]!;
          const flip = Math.abs(yc - (b + c) / 2) < Math.abs(yc - (a + d) / 2);
          if (!flip) idx.push(k00, k01, k11, k00, k11, k10);
          else idx.push(k00, k01, k10, k10, k01, k11);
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
