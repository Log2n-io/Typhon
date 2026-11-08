// Near-camera ground cover (README §7.1 item 4b). Client-side, not baked: dense low-poly grass within ~50 m of the camera,
// tinted from the ground colour so it reads as the ground itself standing up, plus forest-floor accents to ~35 m.
//
//  - Candidates on WORLD-anchored jittered grids (one per cell, a pure function of the cell): stable under camera motion.
//  - Density = the surface's density × a low-frequency clump noise (2–6 m clumps with gaps; strongest on farmland), so a field
//    reads as tufts and bare patches, not one blade per cell.
//  - Height per surface (forest floor shorter than open grassland), varied 0.6–1.2× per instance.
//  - Built per 8 m tile from the chunk's LOD-0 source (height = the walk sampler's triangle, colour = the bilinear ground
//    colour, surface and wet flag of the cell) and cached; a tile rebuilds when its chunk is re-uploaded (stamp).
//  - Thinned by 3D distance through the keep rank; instances near the threshold, and over the last 20 % of the radius, shrink
//    instead of popping.
//  - Accents on a 2.4 m grid, decided by the trees standing in the chunk: leaf litter under autumn-coloured trees only, ferns
//    under any canopy on forest ground (emerald / blue-green variants, darker than the ground green), ground-cover rosettes in
//    the open.
//  - Thin instances, one mesh per model (5 draws), until the RENDR static path replaces them (item 1).

import { type Mesh, type Scene, Vector3 } from '@babylonjs/core';
import { type AssetCatalogue } from '@mmorpg/asset';
import { loadAssetContainer } from '@mmorpg/asset/babylon';
import type { WorldManifest } from '../bundle/manifest';
import type { GroundInfo } from '../stream/streamer';
import { KitDraw, type KitTemplate } from './kit-draw';
import { boxVisible, type PropSourceChunk } from './prop-layer';
import { PROP_STRIDE } from './prop-layer-stride';

/** Grid cell of the grass lattice, metres. */
export const GRID_M = 0.6;
/** Grid cell of the accent lattice, metres. */
export const ACCENT_GRID_M = 2.4;
/** Tile edge, metres (tiles only group candidates; the grids are global). */
const TILE_M = 8;
/** Models: neutral grass of catalogue 56 (tint:ground), accents of catalogues 58 / 60 / 61. */
const NEAR_MODEL = 'mm.forest.grass_2_b_singlesided_neutral.color1';
const FAR_MODEL = 'mm.forest.grass_2_a_singlesided_neutral.color1';
const COVER_MODEL = 'mm.forest.ground_cover_d.color1';
const FERN_MODEL = 'mm.forest.fern_b.color1';
const FERN_VARIANTS = ['mm.forest.fern_b.color2', 'mm.forest.fern_b.color4']; // emerald, blue-green (mmo-main: not color1)
const LITTER_MODEL = 'mm.forest.leaf_litter_a.color1';
/** Height of the grass models at scale 1, metres (catalogue bounds; checked against the loaded mesh). */
const GRASS_MODEL_H = 0.89;
/** Scatter classes whose instances count as canopy (tree, ancient tree: prop-layer-stride CLASS_NAMES). */
const TREE_CLASSES = [0, 8];

/**
 * Per surface id (Surfaces.Table, C#, 19 ids): grass density (0 = none), clump strength (0 = uniform, 1 = tufts and bare
 * patches) and blade height in metres. Dirt, sand, snow, beds and town ground get none; forest floors are sparser and shorter
 * than open grassland (the canopy shades them); farmland is stubble in clumps.
 */
export const SURFACE_DENSITY: readonly number[] = [
  0, 0, 0, // none, seabed, beach
  1, // grassland
  0.6, // steppe
  0.35, // alpine
  0, // snow
  0.85, // temperate forest
  0.65, // boreal forest
  0.7, // swamp
  0.45, // savanna
  0, // desert
  0.25, // tundra
  0, 0, 0, 0, // river bed, lake bed, road, town ground
  0.35, // farmland (clumped stubble, not a lawn)
  0.5, // savanna woodland
];
export const SURFACE_CLUMP: readonly number[] = [0, 0, 0, 0.45, 0.7, 0.6, 0, 0.55, 0.55, 0.4, 0.75, 0, 0.6, 0, 0, 0, 0, 1, 0.65];
export const SURFACE_HEIGHT_M: readonly number[] = [0, 0, 0, 0.6, 0.55, 0.35, 0, 0.42, 0.38, 0.7, 0.75, 0, 0.3, 0, 0, 0, 0, 0.4, 0.6];

/** Forest-floor surfaces where ferns grow under a canopy. */
const FERN_SURFACES = new Set([7, 8, 9, 18]);
/** Green surfaces where the (green) ground-cover rosettes belong: not farmland, steppe, savanna, alpine or tundra. */
const COVER_SURFACES = new Set([3, 7, 8, 9, 18]);

export interface GrassCandidate {
  x: number;
  z: number;
  rank: number; // 0..255
  yaw: number;
  vary: number; // 0..1: per-instance height variation
  pick: number; // 0..1: an independent draw (accent choice)
}

/** 32-bit integer hash of a grid cell (pure): the whole candidate derives from it. */
export function cellHash(i: number, j: number): number {
  let h = Math.imul(i, 0x27d4eb2d) ^ Math.imul(j, 0x165667b1) ^ 0x5bd1e995;
  h = Math.imul(h ^ (h >>> 15), 0x2c1b3c6d);
  h = Math.imul(h ^ (h >>> 12), 0x297a2d39);
  return (h ^ (h >>> 15)) >>> 0;
}

/** The candidate of cell (i, j) of a `cell`-metre lattice (salt separates lattices): pure, never moves with the camera. */
export function candidate(i: number, j: number, out: GrassCandidate, cell = GRID_M, salt = 0): GrassCandidate {
  const h = cellHash(i ^ salt, j), h2 = cellHash(h, 0x9e37);
  out.x = (i + 0.1 + 0.8 * ((h & 0xffff) / 0x10000)) * cell;
  out.z = (j + 0.1 + 0.8 * ((h >>> 16) / 0x10000)) * cell;
  out.rank = h2 & 255;
  out.yaw = ((h2 >>> 8) & 1023) * ((2 * Math.PI) / 1024);
  out.vary = ((h2 >>> 18) & 255) / 255;
  out.pick = (cellHash(h2, 0x51ed) & 0xffff) / 0x10000;
  return out;
}

/** Value noise in [0, 1] at (x, z) in lattice units: smooth (cubic fade), pure. */
function valueNoise(x: number, z: number, salt: number): number {
  const i = Math.floor(x), j = Math.floor(z), fx = x - i, fz = z - j;
  const ux = fx * fx * (3 - 2 * fx), uz = fz * fz * (3 - 2 * fz);
  const v = (a: number, b: number) => (cellHash(a ^ salt, b) & 0xffff) / 0xffff;
  const a = v(i, j), b = v(i + 1, j), c = v(i, j + 1), d = v(i + 1, j + 1);
  return a + (b - a) * ux + (c - a) * uz + (a - b - c + d) * ux * uz;
}

/**
 * Clump factor at world (x, z) for a clump strength (0 = 1 everywhere): two octaves of value noise (≈ 6 m and 2.5 m)
 * through a soft threshold, so clumps of 2–6 m alternate with bare gaps. Mean ≈ 1 at strength 1 (densities stay
 * comparable across surfaces). Pure.
 */
export function clump(x: number, z: number, strength: number): number {
  if (strength <= 0) return 1;
  const n = 0.8 * valueNoise(x / 7, z / 7, 0xc1) + 0.2 * valueNoise(x / 2.5, z / 2.5, 0xc2);
  const t = Math.min(1, Math.max(0, (n - 0.5) / 0.16));
  const c = t * t * (3 - 2 * t) * 2.6;
  return 1 + (c - 1) * strength;
}

/**
 * Per-instance tint from the ground colour (gamma 0..1, as baked): to linear first (the PBR albedo is linear), a gain so the
 * grey model reaches the ground's value, and slightly greener than the ground so grass reads against it (4b decision: ~1.4,
 * greener on grassland). Pure.
 */
export function grassTint(r: number, g: number, b: number, out: Float32Array, o: number, gain = GAIN): void {
  out[o] = Math.min(1, Math.pow(r, 2.2) * gain * 0.94);
  out[o + 1] = Math.min(1, Math.pow(g, 2.2) * gain * 1.08);
  out[o + 2] = Math.min(1, Math.pow(b, 2.2) * gain * 0.9);
  out[o + 3] = 1;
}

const GAIN = 1.4;
/** Litter tints (4c): multipliers over the model's pink / red leaves, giving dry browns. */
const LITTER_BROWN_A = [0.92, 0.66, 0.42] as const;
const LITTER_BROWN_B = [0.8, 0.62, 0.4] as const;

/** Model of an instance: index into GrassLayer's batches. */
const enum Kind {
  GrassNear = 0, // swapped to GrassFar beyond nearM at assembly
  GrassFar = 1,
  Cover = 2,
  Fern = 3,
  Litter = 4,
}

/** Instances of one tile (grass and accents): world position, ground y, yaw, scale, rank, kind, tint, UV offset. */
interface Tile {
  stamp: number;
  count: number;
  x: Float32Array;
  y: Float32Array;
  z: Float32Array;
  yaw: Float32Array;
  scale: Float32Array;
  rank: Uint8Array;
  kind: Uint8Array;
  tint: Float32Array; // rgba
  uv: Float32Array; // du, dv (fern variants)
  minY: number;
  maxY: number;
  used: number; // last rebuild that drew it (LRU)
}

/** One model: its KitDraw template (RENDR multi-draw, item 1) and draw radius. */
interface Batch {
  t: KitTemplate;
  /** Carries per-instance colour-variant UV offsets (ferns). */
  uv: boolean;
  /** Draw radius, metres. */
  radiusM: number;
}

/** What the layer needs from the streamer. */
export interface GroundSource {
  groundInfo(x: number, z: number, out: GroundInfo): boolean;
  groundStamp(x: number, z: number): number;
  /** The scatter instances of the chunk holding world (x, z), or null. */
  chunkPropsAt(x: number, z: number): PropSourceChunk | null;
}

/** A road polyline as world.json gives it: flat x, z pairs. */
type RoadLine = { points: number[] };

export class GrassLayer {
  enabled = true;
  /** Grass radius, metres: grass beyond fades out by scale over the last 20 %. */
  radiusM = 50;
  /** Accent radius, metres. */
  accentRadiusM = 35;
  /** Under this distance the 42-triangle grass, beyond it the 14-triangle one. */
  nearM = 15;
  /** Global density multiplier. */
  density = 1;
  /** Diagnostics. */
  drawn = 0;
  draws = 0;
  tilesBuilt = 0;
  lastRebuildMs = 0;
  /** This frame's cost in update(), ms (0 on frames without a rebuild). */
  frameMs = 0;
  readonly drawnByKind = [0, 0, 0, 0, 0];
  /**
   * Motion check (off by default): when set, each rebuild records how big instances are when they first appear, as a fraction
   * of their full size. A pop is an instance appearing at a large fraction; the shrink-in keeps new ones small.
   */
  popStats: { rebuilds: number; appeared: number; maxFraction: number; over30: number; prev: Map<number, number> } | null = null;
  private readonly scene: Scene;
  private readonly tiles = new Map<number, Tile>();
  private batches: (Batch | null)[] = [null, null, null, null, null];
  /** The five models on RENDR's multi-draw: one draw per atlas. */
  readonly kit: KitDraw;
  private loading = false;
  /** Road segments (ax, az, bx, bz) bucketed on a ROAD_BUCKET_M grid, built once per world. */
  private roadBuckets = new Map<number, Float64Array[]>();
  private roadHalf = 2.5;
  private side = 0; // tiles per world side
  private origin = 0;
  private rebuildNo = 0;
  private lastX = Infinity;
  private lastY = Infinity;
  private lastZ = Infinity;
  private lastFx = 0;
  private lastFz = 1;
  private dirty = true;
  private groupX = 0;
  private groupZ = 0;
  private assetIds: string[] = [];
  private assetHeight: Float32Array = new Float32Array(0);
  /** Per asset index: 1 = an autumn-coloured tree (season:autumn, or hue autumn_yellow / autumn_orange / red), else 0. */
  private autumn: Uint8Array = new Uint8Array(0);
  private catalogue: AssetCatalogue | null = null;
  private fernUv: number[] = [0, 0, 0, 0];
  private readonly fwd = new Vector3();
  private readonly gi: GroundInfo = { y: 0, r: 0, g: 0, b: 0, surface: 0, wet: false, stamp: 0 };
  private readonly cand: GrassCandidate = { x: 0, z: 0, rank: 0, yaw: 0, vary: 0, pick: 0 };

  constructor(scene: Scene) {
    this.scene = scene;
    this.kit = new KitDraw(scene, 'grass');
  }

  private disposed = false;

  /** Releases the grass meshes (KitDraw); loads in flight finish into nothing. The layer must not be updated afterwards. */
  dispose(): void {
    this.disposed = true;
    this.kit.dispose();
    this.batches = [null, null, null, null, null];
    this.tiles.clear();
  }

  setWorld(world: WorldManifest, roadWidthM: number): void {
    this.tiles.clear();
    if (world.surfaces.length !== SURFACE_DENSITY.length) {
      console.warn(`[TERRA] grass: ${world.surfaces.length} surfaces in the world, ${SURFACE_DENSITY.length} in SURFACE_DENSITY (new ones get no grass)`);
    }
    this.origin = world.origin_m;
    this.side = Math.ceil((world.chunks_per_side * world.cells_per_chunk * world.spacing_m) / TILE_M);
    this.roadHalf = roadWidthM / 2;
    this.roadBuckets = bucketRoads(world.roads, this.roadHalf + 1);
    this.assetIds = world.assets.map((a) => a.id);
    this.assetHeight = new Float32Array(world.assets.length);
    for (const a of world.assets) this.assetHeight[a.index] = a.height;
    this.resolveAutumn();
    this.dirty = true;
  }

  /** The published catalogue: loads the grass and accent models once (accents are optional: older catalogues lack them). */
  setCatalogue(cat: AssetCatalogue): void {
    this.catalogue = cat;
    this.resolveAutumn();
    if (this.loading || this.batches[Kind.GrassNear]) return;
    if (!cat.has(NEAR_MODEL) || !cat.has(FAR_MODEL)) {
      console.warn('[TERRA] grass: the neutral grass models are not in this catalogue (needs catalogue ≥ 56)');
      return;
    }
    for (let k = 0; k < FERN_VARIANTS.length; k++) {
      const e = cat.has(FERN_VARIANTS[k]!) ? cat.get(FERN_VARIANTS[k]!) : null;
      this.fernUv[k * 2] = e?.variant_uv_offset?.[0] ?? 0;
      this.fernUv[k * 2 + 1] = e?.variant_uv_offset?.[1] ?? 0;
    }
    this.loading = true;
    const opt = (id: string, r: number, uv = false) => (cat.has(id) ? this.load(cat, id, r, uv).catch((e: unknown) => {
      console.warn(`[TERRA] grass accent ${id}: ${String(e)}`);
      return null;
    }) : Promise.resolve(null));
    void Promise.all([this.load(cat, NEAR_MODEL, 0), this.load(cat, FAR_MODEL, 0), opt(COVER_MODEL, 1), opt(FERN_MODEL, 1, true), opt(LITTER_MODEL, 1)])
      .then((b) => {
        this.batches = b;
        this.dirty = true;
      }, (e: unknown) => console.warn(`[TERRA] grass models: ${String(e)}`))
      .finally(() => (this.loading = false));
  }

  private resolveAutumn(): void {
    const cat = this.catalogue;
    this.autumn = new Uint8Array(this.assetIds.length);
    if (!cat) return;
    for (let a = 0; a < this.assetIds.length; a++) {
      const id = this.assetIds[a]!;
      const tags = cat.has(id) ? cat.get(id).tags : [];
      if (tags.includes('season:autumn') || tags.includes('hue:autumn_yellow') || tags.includes('hue:autumn_orange') || tags.includes('hue:red')) {
        this.autumn[a] = 1;
      }
    }
    this.tiles.clear(); // accent choices depend on it
  }

  private async load(cat: AssetCatalogue, id: string, radiusFlag: number, withUv = false): Promise<Batch> {
    const container = await loadAssetContainer(this.scene, cat, id);
    if (this.disposed) {
      container.dispose(); // finished after dispose(): nothing of it is kept
      throw new Error('grass layer disposed');
    }
    const src = container.meshes.find((m) => m.getTotalVertices() > 0) as Mesh | undefined;
    if (!src) throw new Error(`${id}: no mesh`);
    src.computeWorldMatrix(true);
    const world = src.getWorldMatrix().clone();
    const own = src.clone(`grass_${id}`, null, true, false)!;
    own.makeGeometryUnique();
    own.parent = null;
    own.position.setAll(0);
    own.rotationQuaternion = null;
    own.rotation.setAll(0);
    own.scaling.setAll(1);
    own.bakeTransformIntoVertices(world);
    for (const m of container.meshes) m.dispose(false, false);
    for (const n of container.transformNodes) n.dispose(false, false);
    return { t: this.kit.add(own), uv: withUv, radiusM: radiusFlag === 0 ? this.radiusM : this.accentRadiusM };
  }

  /** Forces a rebuild of every tile (e.g. after a density or table change). */
  invalidate(): void {
    this.tiles.clear();
    this.dirty = true;
  }

  /** Once per frame, after the streamer. */
  update(src: GroundSource, camX: number, camY: number, camZ: number): void {
    this.frameMs = 0;
    if (!this.batches[Kind.GrassNear] || !this.batches[Kind.GrassFar]) return;
    if (!this.enabled) {
      this.kit.begin();
      this.kit.flush(this.groupX, this.groupZ);
      this.drawn = this.draws = 0;
      return;
    }
    const cam = this.scene.activeCamera;
    let fx = 0, fz = 1;
    if (cam) {
      cam.getDirectionToRef(FORWARD, this.fwd);
      const l = Math.hypot(this.fwd.x, this.fwd.z) || 1;
      fx = this.fwd.x / l;
      fz = this.fwd.z / l;
    }
    const dx = camX - this.lastX, dy = camY - this.lastY, dz = camZ - this.lastZ;
    const moved = dx * dx + dy * dy + dz * dz > MOVE_M * MOVE_M;
    const turned = fx * this.lastFx + fz * this.lastFz < TURN_COS;
    if (!this.dirty && !moved && !turned && (this.rebuildNo & 15) !== 0) {
      this.rebuildNo++; // every 16th frame re-checks tile stamps (streaming arrivals) even without motion
      return;
    }
    this.rebuildNo++;
    this.dirty = false;
    this.lastX = camX;
    this.lastY = camY;
    this.lastZ = camZ;
    this.lastFx = fx;
    this.lastFz = fz;
    const t0 = performance.now();
    this.rebuild(src, camX, camY, camZ);
    this.lastRebuildMs = performance.now() - t0;
    this.frameMs = this.lastRebuildMs;
  }

  private rebuild(src: GroundSource, camX: number, camY: number, camZ: number): void {
    const bs = this.batches;
    if (Math.hypot(camX - this.groupX, camZ - this.groupZ) > 512) {
      this.groupX = Math.round(camX);
      this.groupZ = Math.round(camZ);
    }
    this.kit.begin();
    const R = this.radiusM, R2 = R * R, nearM = this.nearM;
    const planes = this.scene.frustumPlanes;
    const t0x = Math.floor((camX - R - this.origin) / TILE_M), t1x = Math.floor((camX + R - this.origin) / TILE_M);
    const t0z = Math.floor((camZ - R - this.origin) / TILE_M), t1z = Math.floor((camZ + R - this.origin) / TILE_M);
    const stampNo = this.rebuildNo;
    let built = 0;
    const seen = this.popStats ? new Map<number, number>() : NO_SEEN; // a Map only for the opt-in motion check
    for (let tz = Math.max(0, t0z); tz <= Math.min(this.side - 1, t1z); tz++) {
      for (let tx = Math.max(0, t0x); tx <= Math.min(this.side - 1, t1x); tx++) {
        const x0 = this.origin + tx * TILE_M, z0 = this.origin + tz * TILE_M;
        const ddx = Math.max(x0 - camX, 0, camX - (x0 + TILE_M)), ddz = Math.max(z0 - camZ, 0, camZ - (z0 + TILE_M));
        if (ddx * ddx + ddz * ddz > R2) continue;
        const key = tz * this.side + tx;
        let tile = this.tiles.get(key);
        const stamp = src.groundStamp(x0 + TILE_M / 2, z0 + TILE_M / 2);
        if (stamp === 0) continue; // chunk not loaded at LOD 0 yet
        if (!tile || tile.stamp !== stamp) {
          if (built >= MAX_TILES_PER_REBUILD) {
            this.dirty = true; // the rest next frame
            continue;
          }
          tile = this.buildTile(src, x0, z0, stamp);
          this.tiles.set(key, tile);
          built++;
        }
        tile.used = stampNo;
        if (tile.count === 0) continue;
        const ty = camY > tile.maxY ? camY - tile.maxY : camY < tile.minY ? tile.minY - camY : 0;
        if (ddx * ddx + ddz * ddz + ty * ty > R2) continue; // 3D: flying high draws none of it
        if (planes && planes.length === 6 && !boxVisible(planes, x0 - 1, tile.minY - 1, z0 - 1, TILE_M + 2, tile.maxY - tile.minY + 3, TILE_M + 2)) continue;
        for (let k = 0; k < tile.count; k++) {
          let kind = tile.kind[k]!;
          let b = bs[kind];
          if (!b) continue; // accent model not in this catalogue
          const ex = tile.x[k]! - camX, ey = tile.y[k]! - camY, ez = tile.z[k]! - camZ, e2 = ex * ex + ey * ey + ez * ez;
          const r = b.radiusM;
          if (e2 > r * r) continue;
          // Distance thinning: the keep threshold falls from full at nearM to a third at the radius; instances within 40 ranks
          // of the threshold, and over the last 30 % of the radius, shrink to nothing instead of popping.
          const d = Math.sqrt(e2);
          const keep = this.density * 256 * (d <= nearM ? 1 : 1 - 0.65 * Math.min(1, (d - nearM) / (r - nearM)));
          const margin = keep - tile.rank[k]!;
          if (margin <= 0) continue;
          let s = tile.scale[k]! * Math.min(1, margin / 40);
          const fadeIn = r * 0.7;
          if (d > fadeIn) s *= 1 - (d - fadeIn) / (r - fadeIn);
          if (s < 0.03) continue;
          if (kind === Kind.GrassNear && d > nearM && bs[Kind.GrassFar]) {
            kind = Kind.GrassFar;
            b = bs[kind]!;
          }
          this.put(b, tile.x[k]!, tile.y[k]!, tile.z[k]!, tile.yaw[k]!, s, tile.tint, tile.uv, k);
          if (this.popStats) seen.set(key * 4096 + k, s / tile.scale[k]!);
        }
      }
    }
    this.tilesBuilt += built;
    const ps = this.popStats;
    if (ps) {
      if (ps.rebuilds > 0) {
        for (const [id, f] of seen) {
          if (ps.prev.has(id)) continue;
          ps.appeared++;
          ps.maxFraction = Math.max(ps.maxFraction, f);
          if (f > 0.3) ps.over30++;
        }
      }
      ps.prev = seen;
      ps.rebuilds++;
    }
    let drawn = 0, draws = 0;
    for (let k = 0; k < bs.length; k++) {
      const b = bs[k];
      this.drawnByKind[k] = b ? b.t.count : 0;
      if (b) drawn += b.t.count;
    }
    draws = this.kit.flush(this.groupX, this.groupZ);
    this.drawn = drawn;
    this.draws = draws;
    // LRU: drop tiles not drawn for a while (memory stays bounded while walking).
    // forEach, not for…of over entries (an array per entry, every rebuild once the cache is full); evicted tiles are recycled.
    if (this.tiles.size > MAX_TILES) {
      this.evictStamp = stampNo;
      this.tiles.forEach(this.evictOld);
    }
  }

  /** Evicted tiles kept for reuse: a walk rebuilds tiles continuously, and fresh typed arrays per tile fed the GC. */
  private readonly freeTiles: Tile[] = [];
  private evictStamp = 0;
  private readonly evictOld = (t: Tile, k: number): void => {
    if (this.evictStamp - t.used <= 600) return;
    this.tiles.delete(k); // deleting the visited entry during Map.forEach is safe
    if (this.freeTiles.length < 64) this.freeTiles.push(t);
  };

  /** A tile with room for `cap` instances: a recycled one when big enough, else new. Every field is reset. */
  private takeTile(cap: number, stamp: number): Tile {
    for (let i = this.freeTiles.length - 1; i >= 0; i--) {
      const t = this.freeTiles[i]!;
      if (t.x.length < cap) continue;
      this.freeTiles[i] = this.freeTiles[this.freeTiles.length - 1]!;
      this.freeTiles.pop();
      t.stamp = stamp;
      t.count = 0;
      t.minY = Infinity;
      t.maxY = -Infinity;
      t.used = 0;
      t.uv.fill(0); // only ferns write it; a recycled tile must not carry another tile's offsets
      return t;
    }
    const c = cap + 16; // slack: neighbouring tiles differ by a row of candidates
    return {
      stamp, count: 0, x: new Float32Array(c), y: new Float32Array(c), z: new Float32Array(c), yaw: new Float32Array(c),
      scale: new Float32Array(c), rank: new Uint8Array(c), kind: new Uint8Array(c), tint: new Float32Array(c * 4),
      uv: new Float32Array(c * 2), minY: Infinity, maxY: -Infinity, used: 0,
    };
  }

  private buildTile(src: GroundSource, x0: number, z0: number, stamp: number): Tile {
    const span = (cell: number) => {
      const i0 = Math.ceil(x0 / cell - 1), i1 = Math.floor((x0 + TILE_M) / cell);
      const j0 = Math.ceil(z0 / cell - 1), j1 = Math.floor((z0 + TILE_M) / cell);
      return { i0, i1, j0, j1, n: (i1 - i0 + 1) * (j1 - j0 + 1) };
    };
    const g1 = span(GRID_M), g2 = span(ACCENT_GRID_M);
    const cap = g1.n + g2.n;
    const t = this.takeTile(cap, stamp);
    const roads = this.nearRoads(x0, z0);
    const c = this.cand, g = this.gi;
    const add = (kind: Kind, y: number, scale: number, rank: number) => {
      const k = t.count++;
      t.x[k] = c.x;
      t.y[k] = y;
      t.z[k] = c.z;
      t.yaw[k] = c.yaw;
      t.scale[k] = scale;
      t.rank[k] = rank;
      t.kind[k] = kind;
      t.minY = Math.min(t.minY, y);
      t.maxY = Math.max(t.maxY, y);
      return k;
    };
    for (let j = g1.j0; j <= g1.j1; j++) {
      for (let i = g1.i0; i <= g1.i1; i++) {
        candidate(i, j, c);
        if (c.x < x0 || c.x >= x0 + TILE_M || c.z < z0 || c.z >= z0 + TILE_M) continue; // each candidate in exactly one tile
        if (!src.groundInfo(c.x, c.z, g) || g.wet) continue;
        const sd = (SURFACE_DENSITY[g.surface] ?? 0) * clump(c.x, c.z, SURFACE_CLUMP[g.surface] ?? 0);
        if (c.rank >= sd * 256) continue; // surface density × clumps (distance thinning comes on top, per rebuild)
        if (roads.length > 0 && onRoad(roads, c.x, c.z, this.roadHalf + 0.4)) continue;
        // Rank rescaled within the kept range, so the distance thinning sees ranks spread over 0..255 everywhere.
        const rank = Math.min(255, Math.floor(c.rank / Math.max(Math.min(sd, 1), 1e-3)));
        const h = SURFACE_HEIGHT_M[g.surface] ?? 0.5;
        const k = add(Kind.GrassNear, g.y, (h / GRASS_MODEL_H) * (0.6 + 0.6 * c.vary), rank);
        grassTint(g.r, g.g, g.b, t.tint, k * 4);
      }
    }
    // Accents: decided by the canopy above the point (the chunk's trees, crown radius ≈ 0.35 × tree height).
    const trees = this.treesNear(src, x0, z0);
    for (let j = g2.j0; j <= g2.j1; j++) {
      for (let i = g2.i0; i <= g2.i1; i++) {
        candidate(i, j, c, ACCENT_GRID_M, 0x6ac3);
        if (c.x < x0 || c.x >= x0 + TILE_M || c.z < z0 || c.z >= z0 + TILE_M) continue;
        if (!src.groundInfo(c.x, c.z, g) || g.wet) continue;
        const sd = SURFACE_DENSITY[g.surface] ?? 0;
        if (sd <= 0) continue;
        if (roads.length > 0 && onRoad(roads, c.x, c.z, this.roadHalf + 1)) continue;
        const canopy = underCanopy(trees, c.x, c.z); // 0 open, 1 canopy, 2 autumn canopy
        let kind: Kind | -1 = -1, scale = 1;
        if (canopy === 2 && c.pick < 0.5) {
          kind = Kind.Litter;
          scale = 0.8 + 0.5 * c.vary;
        } else if (canopy > 0 && FERN_SURFACES.has(g.surface) && c.pick < 0.42) {
          kind = Kind.Fern;
          scale = 0.6 + 0.5 * c.vary;
        } else if (canopy === 0 && COVER_SURFACES.has(g.surface) && c.pick < 0.1 + 0.08 * sd) {
          kind = Kind.Cover;
          scale = 0.6 + 0.6 * c.vary;
        }
        if (kind === -1) continue;
        const k = add(kind, g.y, scale, c.rank);
        // Accents keep their own colours; a light ground-tinted value jitter stops identical copies reading as stamps.
        const v = 0.85 + 0.25 * c.vary;
        // 4c: the litter model's pink / red leaves read as confetti: pulled to dry browns (two shades by the pick).
        const lb = kind === Kind.Litter ? (c.pick < 0.5 ? LITTER_BROWN_A : LITTER_BROWN_B) : null;
        t.tint[k * 4] = lb ? v * lb[0] : v;
        t.tint[k * 4 + 1] = lb ? v * lb[1] : v;
        t.tint[k * 4 + 2] = lb ? v * lb[2] : v;
        t.tint[k * 4 + 3] = 1;
        if (kind === Kind.Fern) {
          const f = c.pick < 0.21 ? 0 : 1;
          t.uv[k * 2] = this.fernUv[f * 2]!;
          t.uv[k * 2 + 1] = this.fernUv[f * 2 + 1]!;
        }
      }
    }
    return t;
  }

  /** Trees of the tile's chunk within reach of the tile: x, z, crown radius², autumn flag (flat array of 4). */
  private treesNear(src: GroundSource, x0: number, z0: number): Float64Array {
    const ch = src.chunkPropsAt(x0 + TILE_M / 2, z0 + TILE_M / 2);
    if (!ch) return EMPTY;
    const out: number[] = [];
    const p = ch.props, m = 6;
    for (const cls of TREE_CLASSES) {
      for (let o = ch.classStart[cls]! * PROP_STRIDE, end = ch.classStart[cls + 1]! * PROP_STRIDE; o < end; o += PROP_STRIDE) {
        const x = ch.originX + p[o]!, z = ch.originZ + p[o + 2]!;
        if (x < x0 - m || x > x0 + TILE_M + m || z < z0 - m || z > z0 + TILE_M + m) continue;
        const a = p[o + 7]!;
        const crown = Math.min(5, Math.max(1.5, (this.assetHeight[a] ?? 4) * p[o + 4]! * 0.35));
        out.push(x, z, crown * crown, this.autumn[a] ?? 0);
      }
    }
    return Float64Array.from(out);
  }

  /** Road segments that may come within a road width of the tile (its bucket; tiles never straddle a bucket). */
  private nearRoads(x0: number, z0: number): Float64Array[] {
    return this.roadBuckets.get(bucketKey(x0 + TILE_M / 2, z0 + TILE_M / 2)) ?? NO_ROADS;
  }

  private put(b: Batch, wx: number, wy: number, wz: number, yaw: number, s: number, tint: Float32Array, uv: Float32Array, k: number): void {
    const to = k * 4;
    this.kit.put(b.t, wx - this.groupX, wy, wz - this.groupZ, Math.cos(yaw), Math.sin(yaw), s, b.uv ? uv[k * 2]! : 0, b.uv ? uv[k * 2 + 1]! : 0,
      tint[to]!, tint[to + 1]!, tint[to + 2]!);
  }
}

const EMPTY = new Float64Array(0);
const NO_SEEN = new Map<number, number>();
const NO_ROADS: Float64Array[] = [];
/** Road bucket edge, metres: a multiple of TILE_M, so a tile lies in one bucket. */
const ROAD_BUCKET_M = 64;

function bucketKey(x: number, z: number): number {
  return Math.floor(x / ROAD_BUCKET_M) * 65536 + Math.floor(z / ROAD_BUCKET_M);
}

/** Every road segment into each bucket its bounding box (grown by `margin`) touches. */
function bucketRoads(roads: readonly RoadLine[], margin: number): Map<number, Float64Array[]> {
  const out = new Map<number, Float64Array[]>();
  for (const r of roads) {
    const p = r.points;
    for (let k = 0; k + 3 < p.length; k += 2) {
      const seg = Float64Array.of(p[k]!, p[k + 1]!, p[k + 2]!, p[k + 3]!);
      const i0 = Math.floor((Math.min(seg[0]!, seg[2]!) - margin) / ROAD_BUCKET_M), i1 = Math.floor((Math.max(seg[0]!, seg[2]!) + margin) / ROAD_BUCKET_M);
      const j0 = Math.floor((Math.min(seg[1]!, seg[3]!) - margin) / ROAD_BUCKET_M), j1 = Math.floor((Math.max(seg[1]!, seg[3]!) + margin) / ROAD_BUCKET_M);
      for (let i = i0; i <= i1; i++) {
        for (let j = j0; j <= j1; j++) {
          const key = i * 65536 + j;
          let list = out.get(key);
          if (!list) out.set(key, (list = []));
          list.push(seg);
        }
      }
    }
  }
  return out;
}

/** 0 = open sky, 1 = under a tree crown, 2 = under an autumn-coloured crown (`trees`: x, z, r², autumn, …). */
function underCanopy(trees: Float64Array, x: number, z: number): number {
  let r = 0;
  for (let k = 0; k < trees.length; k += 4) {
    const dx = trees[k]! - x, dz = trees[k + 1]! - z;
    if (dx * dx + dz * dz < trees[k + 2]!) {
      if (trees[k + 3]! > 0) return 2;
      r = 1;
    }
  }
  return r;
}

/** Whether (x, z) is within `half` of any segment. */
function onRoad(segs: Float64Array[], x: number, z: number, half: number): boolean {
  const h2 = half * half;
  for (const s of segs) {
    const ax = s[0]!, az = s[1]!, vx = s[2]! - ax, vz = s[3]! - az;
    const l2 = vx * vx + vz * vz;
    const t = l2 > 0 ? Math.min(1, Math.max(0, ((x - ax) * vx + (z - az) * vz) / l2)) : 0;
    const dx = ax + vx * t - x, dz = az + vz * t - z;
    if (dx * dx + dz * dz < h2) return true;
  }
  return false;
}

/** Rebuild after this much camera motion, metres (tiles are cached: a rebuild is the assembly only). */
const MOVE_M = 1.5;
const TURN_COS = Math.cos((12 * Math.PI) / 180);
/** New tiles built per rebuild (each ~130 grass + ~11 accent candidates): spreads a teleport over a few frames. */
const MAX_TILES_PER_REBUILD = 6;
const MAX_TILES = 400;
const FORWARD = new Vector3(0, 0, 1);
